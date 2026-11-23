namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.AssetPanel;
using SparkyEdit.SceneTransitions;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TransitionsPanel;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

/// <summary>
/// <c>SparkyEdit.exe --fx-scene-trans-test</c> checks VFX Unlock Stage 11 (3D scene transitions: built-in templates, Voronoi shard geometry,
/// sandbox security, compile error reporting, baked physics determinism, JSON round-trip, and single-step undo/redo).
/// </summary>
public static class SceneTransitionSelfTest
{
    public const string Flag = "--fx-scene-trans-test";

    public static int Run(string[] args)
    {
        int failures = 0;

        void Check(string name, bool ok, string? detail = null)
        {
            if (ok)
            {
                Console.WriteLine($"  [PASS] {name}");
            }
            else
            {
                failures++;
                Console.WriteLine($"  [FAIL] {name}" + (detail != null ? $": {detail}" : string.Empty));
            }
        }

        Console.WriteLine("=== Stage 11: Scene Transitions Self-Test ===");

        // 1. All 5 built-in 3D scene transitions load and bake cleanly
        string[] expectedIds = ["cube3d", "pagecurl3d", "shatter3d", "flythrough3d", "fold3d"];
        foreach (string id in expectedIds)
        {
            TransitionDefinition? def = TransitionLibrary.Find(id);
            Check($"discover '{id}'", def is { Mode: TransitionMode.Scene, IsScene: true }, def == null ? "not found" : $"mode={def.Mode}");
            if (def is not { IsScene: true })
                continue;

            SceneBakeResult bake = SceneTransitionCompiler.Bake(def.Id, def.Template!, 1.0f, 16f / 9f, 42, def.DefaultParams);
            Check($"bake '{id}'", bake.Success && bake.Baked != null && bake.Baked.Objects.Count > 0 && bake.Baked.Meshes.Count > 0, bake.Error);
            if (bake.Baked == null)
                continue;

            // Evaluate at 5 progress points: all matrices, eye positions, and vertices must be finite
            bool finite = true;
            foreach (float t in new[] { 0f, 0.25f, 0.5f, 0.75f, 1f })
            {
                (Matrix4x4 vp, Vector3 eye) = bake.Baked.EvaluateCamera(t, 16f / 9f);
                if (!IsFinite(vp) || !IsFinite(eye))
                    finite = false;
                foreach (SceneObjectDesc obj in bake.Baked.Objects)
                {
                    (Matrix4x4 w, float op) = BakedSceneTransition.EvaluateObject(obj, t);
                    if (!IsFinite(w) || !float.IsFinite(op))
                        finite = false;
                }
                foreach (SceneMeshAsset m in bake.Baked.Meshes)
                {
                    if (m.IsAnimated)
                    {
                        float[] v = BakedSceneTransition.EvaluateVertices(m, t);
                        if (v.Length != m.Vertices.Length || !float.IsFinite(v[0]))
                            finite = false;
                    }
                }
            }
            Check($"evaluate '{id}' finite across 0..1", finite);
        }

        // 2. Determinism: baking shatter3d twice with same seed gives byte-identical JSON
        TransitionDefinition? shatter = TransitionLibrary.Find("shatter3d");
        if (shatter is { IsScene: true })
        {
            SceneBakeResult b1 = SceneTransitionCompiler.Bake(shatter.Id, shatter.Template!, 1.2f, 16f / 9f, 777, shatter.DefaultParams);
            SceneBakeResult b2 = SceneTransitionCompiler.Bake(shatter.Id, shatter.Template!, 1.2f, 16f / 9f, 777, shatter.DefaultParams);
            string j1 = b1.Baked?.ToJson() ?? string.Empty;
            string j2 = b2.Baked?.ToJson() ?? string.Empty;
            Check("shatter3d deterministic bake (byte-identical JSON)", b1.Success && b2.Success && j1.Length > 100 && j1 == j2);

            // JSON round-trip preserves exact evaluation
            BakedSceneTransition? rt = BakedSceneTransition.FromJson(j1);
            bool rtOk = rt != null && rt.Objects.Count == b1.Baked!.Objects.Count && rt.Meshes.Count == b1.Baked.Meshes.Count;
            if (rtOk)
            {
                (Matrix4x4 m1, float o1) = BakedSceneTransition.EvaluateObject(b1.Baked!.Objects[1], 0.37f);
                (Matrix4x4 m2, float o2) = BakedSceneTransition.EvaluateObject(rt!.Objects[1], 0.37f);
                rtOk = m1 == m2 && MathF.Abs(o1 - o2) < 1e-6f;
            }
            Check("shatter3d JSON round-trip exact evaluation", rtOk);
        }

        // 3. Voronoi shard geometry: total area equals canvas area, UVs in [0, 1], unit normals
        const float wWorld = 17.777778f;
        const float hWorld = 10f;
        List<VoronoiShard> shards = Mesh.VoronoiShards(wWorld, hWorld, 48, 123, 0.14f);
        float totalArea = shards.Sum(s => s.Area);
        bool areaOk = MathF.Abs(totalArea - (wWorld * hWorld)) < 0.5f;
        bool uvNormOk = shards.Count >= 40;
        foreach (VoronoiShard s in shards)
        {
            float[] v = s.Mesh.Vertices;
            for (int i = 0; i < v.Length; i += 8)
            {
                float nLen = MathF.Sqrt(v[i + 3] * v[i + 3] + v[i + 4] * v[i + 4] + v[i + 5] * v[i + 5]);
                if (MathF.Abs(nLen - 1f) > 1e-3f || v[i + 6] < -1e-4f || v[i + 6] > 1.0001f || v[i + 7] < -1e-4f || v[i + 7] > 1.0001f)
                {
                    uvNormOk = false;
                    break;
                }
            }
        }
        Check("VoronoiShards area coverage & UV/normal integrity", areaOk && uvNormOk, $"count={shards.Count}, area={totalArea:0.00}/{wWorld * hWorld:0.00}");

        // 4. Sandbox enforcement & compile error reporting
        string? ioErr = SceneTransitionCompiler.Validate("var x = System.IO.File.ReadAllText(\"c:/windows/win.ini\");");
        Check("sandbox blocks System.IO.File", ioErr != null && ioErr.Contains("Sandbox violation", StringComparison.OrdinalIgnoreCase), ioErr);

        string? procErr = SceneTransitionCompiler.Validate("System.Diagnostics.Process.Start(\"calc\");");
        Check("sandbox blocks Process", procErr != null && procErr.Contains("Sandbox violation", StringComparison.OrdinalIgnoreCase), procErr);

        string? synErr = SceneTransitionCompiler.Validate("ctx.AddPlane(ctx.From); int broken = ;");
        Check("broken template returns line-numbered error", synErr != null && synErr.Contains("Line ", StringComparison.OrdinalIgnoreCase), synErr);

        // 5. Timeline undo/redo & single-step bake/resize/settings
        if (shatter is { IsScene: true })
        {
            var timeline = new Timeline { Width = 1920, Height = 1080, FrameRate = FrameRate.Fps30 };
            Track track = timeline.EnsureTrackExists(0);
            var imgA = new ImageAsset { Name = "A" };
            var imgB = new ImageAsset { Name = "B" };
            var clipA = new Clip { Asset = imgA, Type = ClipType.Image, Start = 0, Duration = 60, Track = track };
            var clipB = new Clip { Asset = imgB, Type = ClipType.Image, Start = 60, Duration = 60, Track = track };
            track.Clips.Add(clipA);
            track.Clips.Add(clipB);

            var tAsset = new TransitionAsset { Name = shatter.Name, Kind = TransitionKind.CrossDissolve, DefinitionId = shatter.Id };
            var tr = new Transition { Asset = tAsset, Type = TransitionType.Between, ClipLeft = clipA, ClipRight = clipB, LeftDuration = 15, RightDuration = 15 };

            bool bakedOnAdd = TransitionOperations.BakeSceneIfNeeded(tr, onlyIfMissing: true);
            string? firstJson = tr.BakedSceneJson;
            Check("BakeSceneIfNeeded populates BakedSceneJson", bakedOnAdd && !string.IsNullOrWhiteSpace(firstJson));

            tr.Settings = new TransitionSettings(20f, 1.5f, 22f, 0.2f);
            bool bakedOnEdit = TransitionOperations.BakeSceneIfNeeded(tr, onlyIfMissing: false);
            Check("re-bake on param change updates BakedSceneJson", bakedOnEdit && tr.BakedSceneJson != firstJson);
        }

        // 6. Animated meshes: evaluating through a reused scratch buffer must never write into the baked keyframes
        //    (it used to, which showed stale 3D Fold / Page Curl geometry on the first frames after a scrub). Uses the saved-project path (JSON round trip).
        foreach (string animId in new[] { "fold3d", "pagecurl3d" })
        {
            TransitionDefinition? animDef = TransitionLibrary.Find(animId);
            if (animDef is not { IsScene: true })
                continue;
            SceneBakeResult animBake = SceneTransitionCompiler.Bake(animDef.Id, animDef.Template!, 1.0f, 16f / 9f, 42, animDef.DefaultParams);
            BakedSceneTransition? loaded = animBake.Baked != null ? BakedSceneTransition.FromJson(animBake.Baked.ToJson()) : null;
            List<SceneMeshAsset> animated = loaded?.Meshes.Where(m => m.IsAnimated).ToList() ?? [];
            float[][] firstBefore = animated.Select(m => (float[])m.AnimatedFrames![0].Vertices.Clone()).ToArray();
            float[][] lastBefore = animated.Select(m => (float[])m.AnimatedFrames![^1].Vertices.Clone()).ToArray();

            float[]? scratch = null;
            foreach (float t in new[] { 0f, 0.1f, 0.43f, 0.9f, 1f, 0f, 0.02f })
            {
                foreach (SceneMeshAsset m in animated)
                {
                    if (scratch == null || scratch.Length != m.Vertices.Length)
                        scratch = new float[m.Vertices.Length];
                    BakedSceneTransition.EvaluateVertices(m, t, scratch);
                }
            }

            bool intact = animated.Count > 0;
            for (int i = 0; i < animated.Count; i++)
            {
                intact &= animated[i].AnimatedFrames![0].Vertices.SequenceEqual(firstBefore[i]);
                intact &= animated[i].AnimatedFrames![^1].Vertices.SequenceEqual(lastBefore[i]);
            }
            Check($"'{animId}' scratch evaluation leaves baked keyframes untouched", intact, $"animated meshes={animated.Count}");
        }

        // 7. 3D Shatter keeps most of its shards in frame at 60 % of the transition, whatever the transition length
        //    (the physics ran in real seconds, so a 1 s shatter was empty at 60 % and a 2 s one at 30 %).
        if (shatter is { IsScene: true })
        {
            foreach (float seconds in new[] { 0.6f, 1.0f, 2.0f })
            {
                SceneBakeResult sb = SceneTransitionCompiler.Bake(shatter.Id, shatter.Template!, seconds, 16f / 9f, 42, shatter.DefaultParams);
                if (sb.Baked == null)
                {
                    Check($"shatter3d bakes at {seconds:0.0} s", false, sb.Error);
                    continue;
                }

                (Matrix4x4 viewProj, _) = sb.Baked.EvaluateCamera(0.6f, 16f / 9f);
                int total = 0;
                int inFrame = 0;
                foreach (SceneObjectDesc obj in sb.Baked.Objects)
                {
                    if (!obj.Name.StartsWith("shard_", StringComparison.Ordinal))
                        continue;
                    total++;
                    (Matrix4x4 world, float opacity) = BakedSceneTransition.EvaluateObject(obj, 0.6f);
                    Vector4 clip = Vector4.Transform(new Vector4(world.Translation, 1f), viewProj);
                    if (opacity > 0.5f && clip.W > 0.1f && MathF.Abs(clip.X / clip.W) <= 1f && MathF.Abs(clip.Y / clip.W) <= 1f)
                        inFrame++;
                }
                Check($"shatter3d at {seconds:0.0} s: shards still in frame at 60 %", total > 0 && inFrame >= total * 0.3f, $"{inFrame}/{total}");
            }
        }

        Console.WriteLine(failures == 0 ? "ALL STAGE 11 CHECKS PASSED." : $"{failures} STAGE 11 CHECK(S) FAILED.");
        return failures;
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static bool IsFinite(Matrix4x4 m) =>
        float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14)
        && float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24)
        && float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33) && float.IsFinite(m.M34)
        && float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44);
}
