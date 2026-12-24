namespace SparkyEdit.Dev.SelfTests;

using Newtonsoft.Json.Linq;
using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel;
using SparkyEdit.EffectsPanel;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.IO;
using System.Linq;

/// <summary>
/// <c>SparkyEdit --custom-clip-test</c> verifies <see cref="CustomManifest"/>, <see cref="CustomAsset"/>,
/// and <see cref="CustomClipHost"/> (protocol, LRU cache, stateful reset, crash isolation).
/// </summary>
public static class CustomClipSelfTest
{
    public const string Flag = "--custom-clip-test";

    private static int _failures;

    public static int Run(string[] args)
    {
        _ = args;
        TestManifestParsing();
        TestContract();
        TestWorldCamera();
        TestWorldSection();
        TestWorldSeedingAndPlacement();
        TestGeometryOnlyFrames();
        TestHostWithPythonWorker();

        Console.WriteLine(_failures == 0 ? "custom-clip-test: all passed" : $"custom-clip-test: {_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void Check(string what, bool ok)
    {
        if (!ok) _failures++;
        Console.WriteLine((ok ? "  ok   " : "  FAIL ") + what);
    }

    private static void TestManifestParsing()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "sparky-custom-manifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string mPath = Path.Combine(tmpDir, "clip.spcustom");
            File.WriteAllText(mPath, """
            {
              "id": "fluid-test",
              "name": "Fluid Test",
              "command": ["python3", "worker.py"],
              "width": 320,
              "height": 180,
              "fps": 30,
              "duration": 5.0,
              "stateful": true,
              "params": [
                { "key": "speed", "name": "Speed", "type": "slider", "default": 2.5, "min": 0, "max": 10 },
                { "key": "tint", "name": "Tint", "type": "color", "default": [1.0, 0.2, 0.5, 1.0] },
                { "key": "invert", "name": "Invert", "type": "checkbox", "default": true }
              ]
            }
            """);

            CustomManifest m = CustomManifest.Load(mPath);
            Check("manifest: parses id, name, size, stateful",
                m.Id == "fluid-test" && m.Name == "Fluid Test" && m.Width == 320 && m.Height == 180 && m.Stateful);

            EffectDef def = m.ToEffectDef();
            Check("manifest: ToEffectDef produces 3 params for ClipType.Custom",
                def.Id == "custom" && def.Params.Count == 3 && def.AppliesTo.Contains(ClipType.Custom) &&
                def.Params[0].Kind == ParamKind.Number && def.Params[1].Kind == ParamKind.Color && def.Params[2].Kind == ParamKind.Bool);

            // Regression: editing a custom parameter must be stored (the shared "custom" effect has to know the manifest's params)
            Check("registry: 'custom' effect resolves manifest params",
                EffectRegistry.Find("custom")?.FindParam("speed") != null && EffectRegistry.FindParam("custom", "tint") != null);
            ClipEffects? edited = ClipEffects.WithValue(null, def.Ref, "speed", new ParamValue(7.0), Components.X, 0, Interpolation.Hold);
            Check("registry: editing a custom slider stores the value",
                edited != null && Math.Abs(ClipEffects.Get(edited, def.Ref, "speed", 0).X - 7.0) < 1e-9);
            Check("registry: untouched custom slider reads its manifest default",
                Math.Abs(ClipEffects.Get(null, def.Ref, "speed", 0).X - 2.5) < 1e-9);

            CustomAsset asset = CustomAsset.FromFile(mPath);
            Check("asset: CustomAsset.FromFile loads Ready asset",
                asset.Type == AssetType.Custom && asset.Status == AssetStatus.Ready && asset.Manifest != null);
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    // The application camera reaches a world that declared it (and only that world), expressed in the world clip's own space
    /// <summary>
    /// The world section (contract output "geometry"), built here byte by byte from the documented layout (docs/ai/subsystems/custom-clip-contract.md), NOT with the reader's own constants:
    /// a drift between the format and the reader (a wrong header size once made the reader reject every mesh) must fail here.
    /// </summary>
    private static void TestWorldSection()
    {
        static byte[] Section(params byte[][] blocks)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            w.Write(new[] { (byte)'S', (byte)'P', (byte)'W', (byte)'D' });
            w.Write(1u);
            w.Write((uint)blocks.Length);
            foreach (byte[] b in blocks)
                w.Write(b);
            return ms.ToArray();
        }
        static byte[] Block(string type, byte[] payload)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            w.Write(type.ToCharArray());
            w.Write((uint)payload.Length);
            w.Write(payload);
            return ms.ToArray();
        }
        static byte[] Mesh(uint id, float[] verts, uint[] indices, uint flags, float opacity = 1f)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            w.Write(id);
            w.Write((uint)(verts.Length / 8));
            w.Write((uint)indices.Length);
            w.Write(0.9f); w.Write(0.2f); w.Write(0.3f); w.Write(1f);   // colour
            w.Write(opacity);
            w.Write(flags);
            foreach (float f in verts) w.Write(f);
            foreach (uint i in indices) w.Write(i);
            return Block("MESH", ms.ToArray());
        }
        static byte[] Lights(params (uint type, float x, float y, float z, float intensity, float range, uint shadow)[] lights)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            w.Write((uint)lights.Length);
            foreach (var l in lights)
            {
                w.Write(l.type); w.Write(l.x); w.Write(l.y); w.Write(l.z);
                w.Write(1f); w.Write(0.9f); w.Write(0.8f);   // colour
                w.Write(l.intensity); w.Write(l.range); w.Write(l.shadow);
            }
            return Block("LITE", ms.ToArray());
        }

        // one triangle facing +Z: position, normal, uv per vertex
        float[] tri = [0, 0, 0, 0, 0, 1, 0, 0,   1, 0, 0, 0, 0, 1, 1, 0,   0, 1, 0, 0, 0, 1, 0, 1];
        uint[] idx = [0, 1, 2];

        CustomWorldFrame ok = CustomWorldReader.Read(Section(Mesh(7, tri, idx, 0), Lights((1, 0.1f, 0.2f, 0.3f, 4f, 2f, 0)), Block("ZZZZ", [1, 2, 3])));
        Check("world: a hand built section reads without a problem", ok.Problem == null);
        Check("world: the mesh part arrives with its id, vertices, triangles and colour", ok.Meshes.Count == 1 && ok.Meshes[0].Id == 7 && ok.Meshes[0].VertexCount == 3 && ok.Meshes[0].Indices.Length == 3 && Math.Abs(ok.Meshes[0].BaseColor.X - 0.9f) < 1e-6);
        Check("world: the light arrives as a bulb with its position, intensity and range", ok.Lights.Count == 1 && ok.Lights[0].Type == SceneLightType.Point && Math.Abs(ok.Lights[0].Vector.Y - 0.2f) < 1e-6 && Math.Abs(ok.Lights[0].Intensity - 4f) < 1e-6 && Math.Abs(ok.Lights[0].Range - 2f) < 1e-6);
        Check("world: an unknown block is skipped and named, not fatal", ok.UnknownBlocks.SequenceEqual(["ZZZZ"]));

        CustomWorldFrame two = CustomWorldReader.Read(Section(Mesh(1, tri, idx, CustomMeshPart.FlagDoubleSided)));
        Check("world: a double sided part is sent to the renderer as two halves", two.Meshes.Count == 1 && two.Meshes[0].VertexCount == 6 && two.Meshes[0].Indices.Length == 6);
        if (two.Meshes.Count == 1 && two.Meshes[0].VertexCount == 6)
        {
            float[] v = two.Meshes[0].Vertices;
            uint[] i = two.Meshes[0].Indices;
            Check("world: the back half has reversed triangles and negated normals", v[3 * 8 + 5] == -1f && v[5] == 1f && i[3] == 3 && i[4] == 5 && i[5] == 4);
        }

        CustomWorldFrame badIndex = CustomWorldReader.Read(Section(Mesh(1, tri, [0, 1, 9], 0), Mesh(2, tri, idx, 0)));
        Check("world: a part with an index past its vertices is refused, the good one next to it is kept", badIndex.Meshes.Count == 1 && badIndex.Meshes[0].Id == 2 && badIndex.Problem != null);

        byte[] good = Section(Mesh(1, tri, idx, 0), Mesh(2, tri, idx, 0));
        CustomWorldFrame cut = CustomWorldReader.Read(good[..^20]);
        Check("world: a section cut off mid block keeps the blocks before it and says what happened", cut.Meshes.Count == 1 && cut.Meshes[0].Id == 1 && cut.Problem != null);
        Check("world: a section without the SPWD marker is rejected", CustomWorldReader.Read(new byte[40]).Problem != null);
    }

    /// <summary>A clip made from a world that provides geometry starts in the 3D scene; the scene builder gives it a world matrix; a picture-only world is unchanged.</summary>
    private static void TestWorldSeedingAndPlacement()
    {
        CustomAsset Make(string outputs)
        {
            string dir = Path.Combine(Path.GetTempPath(), "sparky-custom-geo-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string p = Path.Combine(dir, "clip.spcustom");
                File.WriteAllText(p, "{ \"id\": \"geo-world\", \"name\": \"GeoWorld\", \"contract\": 1, \"command\": [\"python3\", \"w.py\"], \"params\": [], \"outputs\": " + outputs + " }");
                return CustomAsset.FromFile(p);
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        CustomAsset geo = Make("{ \"color\": \"required\", \"geometry\": \"optional\" }");
        CustomAsset flat = Make("{ \"color\": \"required\" }");
        Check("world: a manifest that declares geometry provides a world, one that does not does not", geo.Manifest!.ProvidesWorld && !flat.Manifest!.ProvidesWorld);

        ClipEffects? seeded = CustomWorldStyling.SeedNew(geo);
        Check("world: a new clip of a geometry world starts with Transform > 3D on", seeded != null && ClipEffects.Get(seeded, EffectRegistry.Transform.Ref, RenderMode.ParamKey, 0).AsBool);
        Check("world: a picture-only world is seeded with nothing (as before)", CustomWorldStyling.SeedNew(flat) == null);

        // The scene builder places a 3D geometry clip (also with no Camera clip: the Scene Viewer builds the plain world) and leaves a picture-only clip without a world matrix
        static RenderScene Build(CustomAsset asset, ClipEffects? effects, bool useCameraClip)
        {
            Timeline tl = new();
            Track t = tl.EnsureTrackExists(0);
            t.Clips.Add(new Clip { Type = ClipType.Custom, Track = t, Asset = asset, Start = 0, Duration = 100, SourceIn = 0, Speed = 1.0, Effects = effects });
            return SceneBuilder.Build(ClipResolver.Resolve(tl, 5), 5, useCameraClip: useCameraClip);
        }
        RenderScene viewer = Build(geo, seeded, useCameraClip: false);
        Check("world: in the Scene Viewer's plain world a 3D geometry clip has a world matrix", viewer.Layers.Count == 1 && viewer.Layers[0].CustomWorld.HasValue);
        RenderScene twoD = Build(geo, null, useCameraClip: false);
        Check("world: switched to 2D it is a flat picture (no world matrix): the fallback", twoD.Layers.Count == 1 && !twoD.Layers[0].CustomWorld.HasValue);
        RenderScene picture = Build(flat, null, useCameraClip: false);
        Check("world: a picture-only clip never gets a world matrix", picture.Layers.Count == 1 && !picture.Layers[0].CustomWorld.HasValue);
    }

    private static void TestWorldCamera()
    {
        CustomAsset Make(string inputs)
        {
            string dir = Path.Combine(Path.GetTempPath(), "sparky-custom-cam-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string p = Path.Combine(dir, "clip.spcustom");
                File.WriteAllText(p, "{ \"id\": \"cam-world\", \"name\": \"CamWorld\", \"contract\": 1, \"command\": [\"python3\", \"w.py\"], \"params\": []" + (inputs.Length > 0 ? ", \"inputs\": " + inputs : "") + " }");
                return CustomAsset.FromFile(p);
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static Clip Add(Timeline tl, int track, ClipType type, Asset asset)
        {
            Track t = tl.EnsureTrackExists(track);
            Clip c = new() { Type = type, Track = t, Asset = asset, Start = 0, Duration = 100, SourceIn = 0, Speed = 1.0 };
            t.Clips.Add(c);
            return c;
        }
        static void Move(Clip c, double x, double y, double z)
            => c.Effects = ClipEffects.WithValue(c.Effects, EffectRegistry.Transform.Ref, "position", new ParamValue(x, y, z), Components.All, 0, Interpolation.Hold);
        static CustomCameraPose? PoseOf(Timeline tl, int frame)
            => ClipResolver.Resolve(tl, frame).Layers.FirstOrDefault(l => l.Custom != null).Custom?.Camera;

        CustomAsset asking = Make("{ \"camera\": \"optional\" }");
        CustomAsset silent = Make("");
        Check("camera: a manifest that declares camera accepts it", asking.Manifest!.AcceptsInput("camera") && !silent.Manifest!.AcceptsInput("camera"));

        // No camera clip on the timeline: nothing is sent, the world keeps its own view
        Timeline none = new();
        Add(none, 0, ClipType.Custom, asking);
        Check("camera: no camera clip, no pose (fallback to the world's own camera)", PoseOf(none, 5) == null);

        // A camera clip at its defaults sits on +Z looking down -Z at the canvas
        Timeline tl = new();
        Clip world = Add(tl, 0, ClipType.Custom, asking);
        Clip cam = Add(tl, 1, ClipType.ThreeD, new PrimitiveAsset { Name = "Camera", Shape = PrimitiveShape.Camera });
        CustomCameraPose? home = PoseOf(tl, 5);
        Check("camera: a camera clip gives the world a pose", home != null);
        if (home != null)
        {
            Check("camera: default camera is on +Z, centred", Math.Abs(home.Position[0]) < 1e-4 && Math.Abs(home.Position[1]) < 1e-4 && home.Position[2] > 0.1);
            Check("camera: default camera looks down -Z with +Y up", Math.Abs(home.Forward[2] + 1) < 1e-4 && Math.Abs(home.Up[1] - 1) < 1e-4);
            Check("camera: pose carries the manifest picture aspect and a sane field of view", Math.Abs(home.Aspect - asking.Width / (double)asking.Height) < 1e-6 && home.FovDegrees > 5 && home.FovDegrees < 170);
            JObject wire = home.ToJson();
            Check("camera: wire shape has position, forward, up, fov, aspect, units", new[] { "position", "forward", "up", "fov", "perspective", "aspect", "units" }.All(k => wire[k] != null));

            // The Camera clip is THE camera: moving it moves the pose; moving the world clip the opposite way moves the pose back
            Move(cam, 10, 0, 0);
            CustomCameraPose? moved = PoseOf(tl, 5);
            Check("camera: moving the Camera clip right moves the camera right", moved != null && moved.Position[0] > home.Position[0] + 0.05);

            Move(cam, 0, 0, 0);
            Move(world, 10, 0, 0);
            CustomCameraPose? worldMoved = PoseOf(tl, 5);
            Check("camera: moving the world clip right puts the camera to its left (the world sits elsewhere)", worldMoved != null && worldMoved.Position[0] < home.Position[0] - 0.05);
            Move(world, 0, 0, 0);
        }

        // A world that did not ask never gets one, even with a camera clip present
        Timeline quiet = new();
        Add(quiet, 0, ClipType.Custom, silent);
        Add(quiet, 1, ClipType.ThreeD, new PrimitiveAsset { Name = "Camera", Shape = PrimitiveShape.Camera });
        Check("camera: a world that did not declare camera is never sent one", PoseOf(quiet, 5) == null);

        // A world that got the camera is one flat full-frame picture: the renderer must not move it by the camera again
        RenderScene scene = SceneBuilder.Build(tl, 5);
        Check("camera: a camera-aware world is drawn (one layer, the camera clip is not a layer)", scene.Layers.Count == 1);
    }

    // Writes a manifest body (the part inside the braces after the required fields) to a temp file and loads it
    private static CustomManifest LoadJson(string extraFields, string paramsJson = "[]")
    {
        string dir = Path.Combine(Path.GetTempPath(), "sparky-custom-contract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string p = Path.Combine(dir, "clip.spcustom");
            File.WriteAllText(p, "{ \"id\": \"c\", \"name\": \"C\", \"command\": [\"python3\", \"w.py\"], \"params\": " + paramsJson + (extraFields.Length > 0 ? ", " + extraFields : "") + " }");
            return CustomManifest.Load(p);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static bool Rejects(string extraFields, string mustMention)
    {
        try
        {
            LoadJson(extraFields);
            return false;
        }
        catch (InvalidDataException ex)
        {
            return ex.Message.Contains(mustMention, StringComparison.Ordinal);
        }
    }

    private static bool Has(CustomManifest m, string code, ContractSeverity sev) =>
        m.Diagnostics.Any(d => d.Code == code && d.Severity == sev);

    private static void TestContract()
    {
        // A manifest with no contract keeps working exactly as before
        CustomManifest legacy = LoadJson("", "[{ \"key\": \"a\", \"type\": \"slider\", \"default\": 0.5, \"min\": 0, \"max\": 1 }]");
        Check("contract: no declaration = legacy (0), loads, only an info note",
            legacy.Contract == 0 && legacy.Params.Count == 1 && Has(legacy, "contract.legacy", ContractSeverity.Info) &&
            legacy.Diagnostics.All(d => d.Severity == ContractSeverity.Info));
        Check("contract: color output is always present",
            legacy.Outputs.TryGetValue("color", out CapabilityLevel c) && c == CapabilityLevel.Required);

        // Declared v1 with optional capabilities this editor does not provide yet: accepted, nothing is sent
        CustomManifest v1 = LoadJson("\"contract\": 1, \"inputs\": { \"camera\": \"optional\", \"lights\": true }, \"outputs\": { \"depth\": \"optional\" }");
        Check("contract: v1 with optional camera/lights/depth loads",
            v1.Contract == 1 && v1.Inputs["camera"] == CapabilityLevel.Optional && v1.Inputs["lights"] == CapabilityLevel.Optional && v1.Outputs["depth"] == CapabilityLevel.Optional);
        Check("contract: unsupported optional input is an info note and is not sent (fallback)",
            Has(v1, "inputs.lights.unsupported", ContractSeverity.Info) && v1.AcceptsInput("camera") && !v1.AcceptsInput("lights"));

        // Required things this editor cannot give are refused loudly
        Check("contract: required lights (not provided yet) is rejected with a clear message", Rejects("\"contract\": 1, \"inputs\": { \"lights\": \"required\" }", "inputs.lights"));
        Check("contract: required camera is accepted (the editor provides it)", !Rejects("\"contract\": 1, \"inputs\": { \"camera\": \"required\" }", "inputs.camera"));
        Check("contract: required unknown input is rejected", Rejects("\"contract\": 1, \"inputs\": { \"teleport\": \"required\" }", "inputs.teleport"));
        Check("contract: invalid contract number is rejected", Rejects("\"contract\": \"one\"", "contract"));
        Check("contract: contract 0 or negative is rejected", Rejects("\"contract\": 0", "contract"));

        // Additive evolution: newer contract and unknown fields/capabilities never break loading
        CustomManifest future = LoadJson("\"contract\": 99, \"futureThing\": { \"x\": 1 }, \"inputs\": { \"hologram\": \"optional\" }");
        Check("contract: newer contract and unknown optional input load with a warning/info",
            Has(future, "contract.newer", ContractSeverity.Warning) && Has(future, "inputs.hologram.unknown", ContractSeverity.Info));
        Check("contract: unknown top-level fields are ignored silently", future.Diagnostics.All(d => !d.Message.Contains("futureThing", StringComparison.Ordinal)));
        Check("contract: wrong section shape is a warning, not a crash", Has(LoadJson("\"inputs\": [1,2]"), "inputs.shape", ContractSeverity.Warning));

        // Every fix-up the loader used to do silently is now reported (and behaves the same as before)
        CustomManifest fixes = LoadJson("\"width\": 99999",
            "[ 7, { \"type\": \"slider\" }, { \"key\": \"d\" }, { \"key\": \"d\" }, { \"key\": \"u\", \"type\": \"banana\" }," +
            " { \"key\": \"r\", \"min\": 5, \"max\": 5 }, { \"key\": \"o\", \"min\": 0, \"max\": 1, \"default\": 9 } ]");
        Check("fix-up: non-object param entry reported", Has(fixes, "params[0].shape", ContractSeverity.Warning));
        Check("fix-up: missing key reported", Has(fixes, "params[1].key", ContractSeverity.Warning) && fixes.Params.Any(p => p.Key == "p1"));
        Check("fix-up: duplicate key reported and ignored", Has(fixes, "params[3].duplicate", ContractSeverity.Warning) && fixes.Params.Count(p => p.Key == "d") == 1);
        Check("fix-up: unknown param type reported", Has(fixes, "params[u].type", ContractSeverity.Warning));
        Check("fix-up: max <= min reported", Has(fixes, "params[r].range", ContractSeverity.Warning));
        Check("fix-up: default out of range reported and clamped", Has(fixes, "params[o].default", ContractSeverity.Warning) && Math.Abs(fixes.Params.First(p => p.Key == "o").Default.X - 1.0) < 1e-9);
        Check("fix-up: width out of range reported and clamped", Has(fixes, "manifest.width", ContractSeverity.Warning) && fixes.Width == 3840);

        // The params wire shape is part of the contract
        CustomManifest shapes = LoadJson("",
            "[ { \"key\": \"n\", \"default\": 2.5, \"min\": 0, \"max\": 10 }, { \"key\": \"c\", \"type\": \"color\", \"default\": [1, 0.5, 0, 1] }," +
            " { \"key\": \"b\", \"type\": \"checkbox\", \"default\": true }, { \"key\": \"v\", \"type\": \"point\", \"default\": [3, 4] }," +
            " { \"key\": \"k\", \"type\": \"dropdown\", \"choices\": [\"a\", \"b\", \"c\"], \"default\": 2 } ]");
        JObject dp = shapes.DefaultParams();
        Check("wire: params use number / [r,g,b,a] / bool / [x,y] / choice index",
            Math.Abs((double)dp["n"]! - 2.5) < 1e-9 && dp["c"] is JArray { Count: 4 } && (bool)dp["b"]! && dp["v"] is JArray { Count: 2 } && (int)dp["k"]! == 2);
    }

    // A geometry-only request skips the flat picture (the editor draws the real 3D content), and its cached answer must never be handed to a request that wants the picture.
    private static void TestGeometryOnlyFrames()
    {
        string manifest = Path.GetFullPath(Path.Combine("CustomElements", "balloon-pop", "clip.spcustom"));
        string balloonExe = OperatingSystem.IsWindows() ? "balloon_pop.exe" : "balloon_pop";
        if (!File.Exists(manifest) || !File.Exists(Path.Combine(Path.GetDirectoryName(manifest)!, balloonExe)))
        {
            Console.WriteLine("  skip geometry-only: the balloon worker is not built (CustomElements/build.sh)");
            return;
        }
        CustomManifest m = CustomManifest.Load(manifest);
        var host = CustomClipHost.Instance;
        var p = m.DefaultParams();
        CustomFrameResult geo = host.RenderFrame(301, m, 70, 70 / 30.0, 30.0, 320, 180, p, geometryOnly: true);
        Check("geometry only: the worker sends a tiny picture and still the world", geo.Error == null && geo.Width == 16 && geo.World is { IsEmpty: false });
        Check("geometry only: the world is found in the cache with the same flag", host.TryGetWorld(m, 70, 320, 180, p, out _, geometryOnly: true));
        Check("geometry only: it is not served to a request that wants the picture", !host.TryGetWorld(m, 70, 320, 180, p, out _));
        CustomFrameResult full = host.RenderFrame(301, m, 70, 70 / 30.0, 30.0, 320, 180, p);
        Check("geometry only: the normal request still gets the full picture", full.Error == null && full.Width == 320 && full.Height == 180);
    }

    private static void TestHostWithPythonWorker()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "sparky-custom-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        string py = OperatingSystem.IsWindows() ? "python" : "python3";
        try
        {
            string workerPath = Path.Combine(tmpDir, "worker.py");
            File.WriteAllText(workerPath, """
import json, struct, sys

state_val = 0
for line in sys.stdin:
    req = json.loads(line)
    if req.get("reset"):
        state_val = 0
    state_val += 1
    p = req.get("params") or {}
    if p.get("crash"):
        sys.exit(1)
    w, h = 16, 16
    b = int(p.get("blue", 40)) & 0xFF
    g = (state_val * 10) & 0xFF
    r = int(req.get("frame", 0)) & 0xFF
    px = bytes([b, g, r, 255]) * (w * h)
    sys.stdout.buffer.write(struct.pack("<4sIII", b"SPCF", w, h, 1) + px)
    sys.stdout.buffer.flush()
""");

            string mPath = Path.Combine(tmpDir, "clip.spcustom");
            File.WriteAllText(mPath, $$"""
            {
              "id": "py-test",
              "name": "Py Test",
              "command": ["{{py}}", "worker.py"],
              "width": 16,
              "height": 16,
              "fps": 30,
              "duration": 2.0,
              "stateful": true,
              "params": [
                { "key": "blue", "name": "Blue", "type": "slider", "default": 40, "min": 0, "max": 255 }
              ]
            }
            """);

            CustomManifest m = CustomManifest.Load(mPath);
            var host = CustomClipHost.Instance;

            CustomFrameResult f0 = host.RenderFrame(101, m, 0, 0.0, 30.0, 16, 16, new JObject { ["blue"] = 77 });
            CustomFrameResult f1 = host.RenderFrame(101, m, 1, 1.0 / 30.0, 30.0, 16, 16, new JObject { ["blue"] = 77 });
            Check("host: renders sequential stateful frames with params",
                f0.Bgra != null && f0.Bgra[0] == 77 && f0.Bgra[1] == 10 && f0.Bgra[2] == 0 &&
                f1.Bgra != null && f1.Bgra[1] == 20 && f1.Bgra[2] == 1);

            // Scrub backward triggers reset=true -> state_val resets to 1 (g=10)
            CustomFrameResult f0Back = host.RenderFrame(101, m, 0, 0.0, 30.0, 16, 16, new JObject { ["blue"] = 99 });
            Check("host: scrub backward + param change resets stateful sim",
                f0Back.Bgra != null && f0Back.Bgra[0] == 99 && f0Back.Bgra[1] == 10);

            // Crash isolation: worker exits 1 -> returns Error without crashing host, and recovers on next valid call
            CustomFrameResult crashed = host.RenderFrame(101, m, 2, 0.1, 30.0, 16, 16, new JObject { ["crash"] = true });
            CustomFrameResult recovered = host.RenderFrame(101, m, 3, 0.1, 30.0, 16, 16, new JObject { ["blue"] = 55 });
            Check("host: isolates worker crash and recovers cleanly",
                crashed.Bgra == null && !string.IsNullOrEmpty(crashed.Error) && recovered.Bgra != null && recovered.Bgra[0] == 55);

            host.Invalidate(mPath);
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }
}
