namespace SparkyEdit.Dev.SelfTests;

using Newtonsoft.Json.Linq;
using SparkyEdit.EffectsPanel;
using SparkyEdit.Mcp;
using SparkyEdit.Mcp.Creator;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;

/// <summary>
/// <c>SparkyEdit.exe --tex-test</c> checks the texture features of VFX Unlock Stage 04 without a GPU or the editor: the folder rules of image sets (a path can never leave the effect's folder), the "textures" argument of the MCP
/// tools (parsing, the entry that is written, the PNG header, copying into a temporary effects folder and taking it back), and the .cube LUT path (parser, the strip the GPU gets, the lookup SpLutAt does) against reference
/// transforms on a test ramp (within 1/255). Exit code 0 = all passed.
/// </summary>
[SupportedOSPlatform("windows")]
public static class TextureSelfTest
{
    public const string Flag = "--tex-test";

    private static int _failures;

    public static int Run(string[] args)
    {
        _ = args;
        PathRules();
        Requests();
        Entries();
        PngAndCube();
        Lut();
        Copying();
        BuiltInPack();
        Console.WriteLine(_failures == 0 ? "tex-test: all passed" : $"tex-test: {_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- folder rules (EffectImageSets.ResolveFolder)

    private static void PathRules()
    {
        string root = Path.Combine(Path.GetTempPath(), "sparky_tex_test_rules");
        string baseFolder = Path.Combine(root, "AI");
        string user = Path.Combine(root, "user"), built = Path.Combine(root, "built");

        string? Resolve(string f, out string error) => EffectImageSets.ResolveFolder(f, baseFolder, user, built, out error);

        Check("folder: plain name goes to the built-in root", Resolve("leaks", out _) == Path.Combine(built, "leaks"));
        Check("folder: ./sub next to the effect", Resolve("./fx/leak", out _) == Path.GetFullPath(Path.Combine(baseFolder, "fx", "leak")));
        Check("folder: .. is refused", Resolve("../x", out string e1) == null && e1.Contains("..", StringComparison.Ordinal));
        Check("folder: ./../x is refused", Resolve("./../x", out _) == null);
        Check("folder: ./a/../../x is refused", Resolve("./a/../../x", out _) == null);
        Check("folder: absolute path is refused", Resolve(@"C:\Windows", out string e2) == null && e2.Length > 0);
        Check("folder: drive letter is refused", Resolve("C:foo", out _) == null);
        Check("folder: back slash is refused", Resolve(@"a\b", out _) == null);
        Check("folder: leading slash is refused", Resolve("/etc", out _) == null);
        Check("folder: empty is refused", Resolve("  ", out _) == null);
        Check("folder: ./ alone names nothing", Resolve("./", out _) == null);
        Check("folder: a/b (two plain parts) is refused", Resolve("a/b", out _) == null);
        Check("folder: ./ without a base folder is refused", EffectImageSets.ResolveFolder("./x", null, user, built, out _) == null);

        Check("IsInside: a child", EffectTextureSources.IsInside(baseFolder, Path.Combine(baseFolder, "id", "name")));
        Check("IsInside: the root itself is not inside", !EffectTextureSources.IsInside(baseFolder, baseFolder));
        Check("IsInside: a sibling with the same prefix is not inside", !EffectTextureSources.IsInside(baseFolder, baseFolder + "2"));
        Check("IsInside: .. leaves", !EffectTextureSources.IsInside(baseFolder, Path.Combine(baseFolder, "..", "x")));

        Check("IsLeaf: a file name", EffectTextureSources.IsLeaf("tealorange.cube"));
        Check("IsLeaf: refuses .. / slash / colon", !EffectTextureSources.IsLeaf("..") && !EffectTextureSources.IsLeaf("a/b") && !EffectTextureSources.IsLeaf(@"a\b") && !EffectTextureSources.IsLeaf("c:x"));
        Check("SplitBuiltinFile: luts/a.cube", EffectTextureSources.SplitBuiltinFile("luts/a.cube") is ("luts", "a.cube"));
        Check("SplitBuiltinFile: a path cannot leave the set", EffectTextureSources.SplitBuiltinFile("luts/../x") == null && EffectTextureSources.SplitBuiltinFile("../luts/a") == null && EffectTextureSources.SplitBuiltinFile("a/b/c") == null);
        Check("RelativeFolder", EffectTextureSources.RelativeFolder("my-fx", "leak") == "./my-fx/leak");
    }

    // ---------------------------------------------------------------- the argument

    private static void Requests()
    {
        var ok = EffectTextureSources.ParseRequests(JArray.Parse("""
            [ { "name": "leak", "from": "builtin:leaks" }, { "name": "grade", "from": "builtin:luts/tealorange.cube" }, { "name": "logo", "from": "asset:Logo" },
              { "name": "gen", "from": "image:Badge" } ]
            """), out string? p);
        Check("parse: four sources", ok is { Count: 4 } && p == null);
        Check("parse: kinds", ok != null && ok[0].Kind == EffectTextureSources.SourceKind.Builtin && ok[1].Kind == EffectTextureSources.SourceKind.BuiltinFile
            && ok[2].Kind == EffectTextureSources.SourceKind.Asset && ok[3].Kind == EffectTextureSources.SourceKind.Image);
        var file = EffectTextureSources.ParseRequests(JArray.Parse("""[ { "name": "plate", "from": "file:C:\\pics\\plate.png" } ]"""), out _);
        Check("parse: file keeps its whole path (a colon inside)", file != null && file[0].Kind == EffectTextureSources.SourceKind.File && file[0].Target == @"C:\pics\plate.png");
        var folder = EffectTextureSources.ParseRequests(JArray.Parse("""[ { "name": "x", "folder": "./x" } ]"""), out _);
        Check("parse: a folder entry is used as written", folder != null && folder[0].Kind == EffectTextureSources.SourceKind.Folder);
        Check("parse: nothing is an empty list", EffectTextureSources.ParseRequests(null, out _) is { Count: 0 });

        Check("parse: not an array", EffectTextureSources.ParseRequests(JObject.Parse("{}"), out string? p1) == null && p1 != null);
        Check("parse: a bad name", EffectTextureSources.ParseRequests(JArray.Parse("""[ { "name": "my leak", "from": "builtin:leaks" } ]"""), out string? p2) == null && p2!.Contains("my leak", StringComparison.Ordinal));
        Check("parse: a duplicate name", EffectTextureSources.ParseRequests(JArray.Parse("""[ { "name": "a", "from": "builtin:leaks" }, { "name": "A", "from": "builtin:dust" } ]"""), out _) == null);
        Check("parse: no from", EffectTextureSources.ParseRequests(JArray.Parse("""[ { "name": "a" } ]"""), out _) == null);
        Check("parse: from and folder", EffectTextureSources.ParseRequests(JArray.Parse("""[ { "name": "a", "from": "builtin:x", "folder": "x" } ]"""), out _) == null);
        Check("parse: unknown prefix", EffectTextureSources.ParseRequests(JArray.Parse("""[ { "name": "a", "from": "http:x" } ]"""), out string? p3) == null && p3!.Contains("http", StringComparison.Ordinal));
        Check("parse: nothing after the colon", EffectTextureSources.ParseRequests(JArray.Parse("""[ { "name": "a", "from": "asset:" } ]"""), out _) == null);
        Check("parse: no colon", EffectTextureSources.ParseRequests(JArray.Parse("""[ { "name": "a", "from": "leaks" } ]"""), out _) == null);
        var five = new JArray(Enumerable.Range(0, EffectImageSets.MaxPerShader + 1).Select(i => new JObject { ["name"] = "t" + i, ["from"] = "builtin:leaks" }));
        Check("parse: more than the slots", EffectTextureSources.ParseRequests(five, out _) == null);
    }

    private static void Entries()
    {
        JObject plain = EffectTextureSources.Entry("grain", "grain", EffectTextureSources.BuiltinLooks["grain"], null);
        Check("entry: images, gray, nothing else written", (string?)plain["folder"] == "grain" && (int?)plain["channels"] == 1 && plain["kind"] == null && plain["srgb"] == null && plain["gain"] == null);
        JObject hdr = EffectTextureSources.Entry("leak", "leaks", EffectTextureSources.BuiltinLooks["leaks"], null);
        Check("entry: leaks is hdr with gain 4", (string?)hdr["kind"] == "hdr" && (float?)hdr["gain"] == 4f);
        JObject lut = EffectTextureSources.Entry("g", "./id/g", new EffectTextureSources.Look("images", 1, false, 1f), JObject.Parse("""{ "kind": "lut" }"""));
        Check("entry: a lut is always RGBA", (string?)lut["kind"] == "lut" && (int?)lut["channels"] == 4);
        JObject own = EffectTextureSources.Entry("leak", "leaks", EffectTextureSources.BuiltinLooks["leaks"], JObject.Parse("""{ "gain": 2, "maxSize": 256, "srgb": true, "compress": "none" }"""));
        Check("entry: the author's options win", (float?)own["gain"] == 2f && (int?)own["maxSize"] == 256 && (bool?)own["srgb"] == true && (string?)own["compress"] == "none");
        bool threw = false;
        try
        {
            _ = EffectTextureSources.Entry("x", "x", EffectTextureSources.PictureLook, JObject.Parse("""{ "channels": "many" }"""));
        }
        catch (InvalidDataException)
        {
            threw = true;
        }
        Check("entry: an option of the wrong type is an InvalidDataException", threw);
        // what is written has to be readable by the real parser
        IReadOnlyList<EffectImageSet> sets = EffectImageSets.Parse(new JArray(hdr, plain), null);
        Check("entry: EffectImageSets.Parse reads what is written", sets.Count == 2 && sets[0].Name == "leak");
        EffectImageSets.Release(sets);
    }

    // ---------------------------------------------------------------- files

    private static void PngAndCube()
    {
        byte[] png = Png.EncodeRgb(new byte[7 * 5 * 3], 7, 5);
        var header = EffectTextureSources.PngHeader(png);
        Check("png header: size and depth of our own writer", header is (7, 5, 8));
        Check("png header: too short", EffectTextureSources.PngHeader(new byte[10]) == null);
        Check("png header: not a png", EffectTextureSources.PngHeader(Encoding.ASCII.GetBytes("GIF89a 12345678901234567890")) == null);
        Check("cube size: LUT_3D_SIZE", EffectTextureSources.CubeSize("# c\nTITLE \"x\"\nLUT_3D_SIZE 17\n0 0 0") == 17);
        Check("cube size: none is 0", EffectTextureSources.CubeSize("0 0 0\n1 1 1") == 0);
        Check("IsPicture / IsCube", EffectTextureSources.IsPicture("a.JPG") && EffectTextureSources.IsCube("a.CUBE") && !EffectTextureSources.IsPicture("a.exe") && !EffectTextureSources.IsPicture("a.cube"));
        Check("ValidName", EffectTextureSources.ValidName("leak_2") && !EffectTextureSources.ValidName("") && !EffectTextureSources.ValidName("a-b") && !EffectTextureSources.ValidName(new string('a', 33)));
    }

    private static string CubeText(int n, Func<float, float, float, (float, float, float)> f)
    {
        var sb = new StringBuilder();
        sb.Append("TITLE \"test\"\nLUT_3D_SIZE ").Append(n).Append("\nDOMAIN_MIN 0 0 0\nDOMAIN_MAX 1 1 1\n");
        for (int b = 0; b < n; b++)
            for (int g = 0; g < n; g++)
                for (int r = 0; r < n; r++)
                {
                    (float R, float G, float B) = f(r / (float)(n - 1), g / (float)(n - 1), b / (float)(n - 1));
                    sb.Append(R.ToString("0.000000", CultureInfo.InvariantCulture)).Append(' ').Append(G.ToString("0.000000", CultureInfo.InvariantCulture)).Append(' ').Append(B.ToString("0.000000", CultureInfo.InvariantCulture)).Append('\n');
                }
        return sb.ToString();
    }

    /// <summary>The ramp the acceptance check names: greys, the six pure colour sweeps and a diagonal through the cube, 1/255 apart where it is cheap.</summary>
    private static (float, float, float)[] Ramp()
    {
        var list = new System.Collections.Generic.List<(float, float, float)>();
        for (int i = 0; i <= 255; i++)
        {
            float v = i / 255f;
            list.Add((v, v, v));
            list.Add((v, 0f, 0f));
            list.Add((0f, v, 0f));
            list.Add((0f, 0f, v));
            list.Add((v, 1f - v, 0.5f));
            list.Add((v, v * 0.5f, 1f - v));
        }
        return list.ToArray();
    }

    private static void Lut()
    {
        // 1) identity, and the file order (red fastest) really is the order of the strip
        (int size, float[] rgb) = CubeLut.Parse(CubeText(17, (r, g, b) => (r, g, b)));
        ushort[] strip = CubeLut.ToStrip(size, rgb);
        Check("lut: 17 grid parsed", size == 17 && rgb.Length == 17 * 17 * 17 * 3);
        Check("lut: the strip is N*N x N texels RGBA", strip.Length == 17 * 17 * 17 * 4);
        double worst = Worst(strip, size, (r, g, b) => (r, g, b));
        Check($"lut: identity within 1/255 on the ramp (worst {worst * 255:0.000}/255)", worst <= 1.0 / 255.0);

        // 2) a transform that is linear in the colour (exact under trilinear interpolation): a channel mix with a lift
        Func<float, float, float, (float, float, float)> mix = (r, g, b) => (0.83f * r + 0.10f * g + 0.05f * b + 0.02f, 0.05f * r + 0.90f * g + 0.05f * b, 0.10f * r + 0.10f * g + 0.75f * b + 0.05f);
        (int n33, float[] v33) = CubeLut.Parse(CubeText(33, mix));
        ushort[] strip33 = CubeLut.ToStrip(n33, v33);
        worst = Worst(strip33, n33, mix);
        Check($"lut: a channel mix, 33 grid, within 1/255 (worst {worst * 255:0.000}/255)", worst <= 1.0 / 255.0);

        // 3) a swap proves red / blue are not mixed up in the layout
        Func<float, float, float, (float, float, float)> swap = (r, g, b) => (b, g, r);
        (int n17, float[] vs) = CubeLut.Parse(CubeText(17, swap));
        worst = Worst(CubeLut.ToStrip(n17, vs), n17, swap);
        Check($"lut: red / blue swap, within 1/255 (worst {worst * 255:0.000}/255)", worst <= 1.0 / 255.0);

        // 4) a smooth curve: the grid interpolation error stays small
        Func<float, float, float, (float, float, float)> curve = (r, g, b) => (MathF.Pow(r, 0.9f), MathF.Pow(g, 0.95f), 0.1f + 0.9f * b * b);
        (int nc, float[] vc) = CubeLut.Parse(CubeText(33, curve));
        worst = Worst(CubeLut.ToStrip(nc, vc), nc, curve);
        Check($"lut: a smooth curve, 33 grid, within 2/255 (worst {worst * 255:0.000}/255)", worst <= 2.0 / 255.0);

        // 5) the parser refuses what it cannot use, with a line number
        Check("cube: 1D LUT refused", Throws(() => CubeLut.Parse("LUT_1D_SIZE 16\n")));
        Check("cube: missing size refused", Throws(() => CubeLut.Parse("0 0 0\n")));
        Check("cube: wrong count refused", Throws(() => CubeLut.Parse("LUT_3D_SIZE 2\n0 0 0\n1 1 1\n")));
        Check("cube: a domain other than 0..1 refused", Throws(() => CubeLut.Parse("LUT_3D_SIZE 2\nDOMAIN_MAX 2 2 2\n")));
        Check("cube: a size above the limit refused", Throws(() => CubeLut.Parse("LUT_3D_SIZE " + (CubeLut.MaxSize + 1) + "\n")));
        Check("cube: text in an entry refused", Throws(() => CubeLut.Parse("LUT_3D_SIZE 2\n0 0 x\n")));
    }

    private static double Worst(ushort[] strip, int size, Func<float, float, float, (float, float, float)> f)
    {
        double worst = 0;
        foreach ((float r, float g, float b) in Ramp())
        {
            (float er, float eg, float eb) = f(r, g, b);
            (float R, float G, float B) = CubeLut.SampleStrip(size, strip, r, g, b);
            // the strip is half float: that, and the interpolation, is the whole error
            worst = Math.Max(worst, Math.Max(Math.Abs(R - Math.Clamp(er, 0f, 1f)), Math.Max(Math.Abs(G - Math.Clamp(eg, 0f, 1f)), Math.Abs(B - Math.Clamp(eb, 0f, 1f)))));
        }
        return worst;
    }

    private static bool Throws(Action a)
    {
        try
        {
            a();
        }
        catch (InvalidDataException)
        {
            return true;
        }
        return false;
    }

    // ---------------------------------------------------------------- copying into an effects folder

    private static void Copying()
    {
        string work = Path.Combine(Path.GetTempPath(), "sparky_tex_test_" + Environment.ProcessId);
        string runtime = Path.Combine(work, "AI");
        Directory.CreateDirectory(work);
        try
        {
            string png = Path.Combine(work, "plate.png");
            File.WriteAllBytes(png, Png.EncodeRgb(new byte[16 * 8 * 3], 16, 8));
            string cube = Path.Combine(work, "grade.cube");
            File.WriteAllText(cube, CubeText(5, (r, g, b) => (r, g, b)));
            string bad = Path.Combine(work, "bad.cube");
            File.WriteAllText(bad, "LUT_3D_SIZE 3\n0 0 0\n");
            string text = Path.Combine(work, "notes.txt");
            File.WriteAllText(text, "hello");

            var arg = new JArray(
                new JObject { ["name"] = "plate", ["from"] = "file:" + png },
                new JObject { ["name"] = "grade", ["from"] = "file:" + cube });
            var (done, problem) = EffectTextureSources.MaterializeAsync(arg, "my-fx", runtime).GetAwaiter().GetResult();
            Check("copy: a picture and a LUT are copied", done != null && problem == null && done.Textures.Count == 2);
            if (done != null)
            {
                Check("copy: the definition names the relative folders", (string?)done.Textures[0]["folder"] == "./my-fx/plate" && (string?)done.Textures[1]["folder"] == "./my-fx/grade");
                Check("copy: the LUT entry says lut", (string?)done.Textures[1]["kind"] == "lut");
                Check("copy: the picture is 00.png in the effect's folder", File.Exists(Path.Combine(runtime, "my-fx", "plate", "00.png")));
                Check("copy: the LUT keeps its name", File.Exists(Path.Combine(runtime, "my-fx", "grade", "grade.cube")));
                // and the REAL resolver finds them from the folder of the saved effect
                string? full = EffectImageSets.ResolveFolder((string)done.Textures[0]["folder"]!, runtime, out _);
                Check("copy: ResolveFolder finds the copy from the AI folder", full != null && Directory.Exists(full));
                IReadOnlyList<EffectImageSet> sets = EffectImageSets.Parse(done.Textures, runtime);
                Check("copy: EffectImageSets.Parse accepts what the tool wrote", sets.Count == 2);
                EffectImageSets.Release(sets);
            }
            EffectTextureSources.DeleteFolder(runtime, "my-fx");
            Check("delete: the id folder is gone", !Directory.Exists(Path.Combine(runtime, "my-fx")));
            Check("delete: the runtime root stays", Directory.Exists(runtime));

            // a failing entry takes the copies of the entries before it back
            var mixed = new JArray(
                new JObject { ["name"] = "plate", ["from"] = "file:" + png },
                new JObject { ["name"] = "grade", ["from"] = "file:" + bad });
            var (none, why) = EffectTextureSources.MaterializeAsync(mixed, "other-fx", runtime).GetAwaiter().GetResult();
            Check("copy: a LUT that does not parse is refused with its reason", none == null && why != null && why.Contains("grade", StringComparison.Ordinal));
            Check("copy: a failed call leaves nothing behind", !Directory.Exists(Path.Combine(runtime, "other-fx")));

            string[] refused =
            [
                "file:relative/plate.png", "file:" + Path.Combine(work, "missing.png"), "file:" + text, @"file:\\server\share\x.png", "file://x/y.png",
                "builtin:../leaks", "builtin:luts/../../x.cube",
            ];
            foreach (string from in refused)
            {
                var (r, why2) = EffectTextureSources.MaterializeAsync(new JArray(new JObject { ["name"] = "t", ["from"] = from }), "x-fx", runtime).GetAwaiter().GetResult();
                Check($"refused: {from.Replace(work, "<tmp>", StringComparison.Ordinal)}", r == null && !string.IsNullOrEmpty(why2) && !Directory.Exists(Path.Combine(runtime, "x-fx")));
            }

            // a name that would leave the folder cannot even be written
            var (evil, _) = EffectTextureSources.MaterializeAsync(new JArray(new JObject { ["name"] = "..", ["from"] = "file:" + png }), "x-fx", runtime).GetAwaiter().GetResult();
            Check("refused: texture name '..'", evil == null);
        }
        finally
        {
            try
            {
                Directory.Delete(work, recursive: true);
            }
            catch (IOException)
            {
                // best effort
            }
        }
    }

    // ---------------------------------------------------------------- the shipped pack

    private static void BuiltInPack()
    {
        string root = EffectImageSets.Root;
        if (!Directory.Exists(root))
        {
            Console.WriteLine($"skip built-in pack: {root} is not next to the exe");
            return;
        }
        var folders = EffectTextureSources.ListFolders();
        foreach (string name in EffectTextureSources.BuiltinLooks.Keys.Where(k => k != "paper"))
            Check($"pack: set '{name}' is listed", folders.Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)));

        string luts = Path.Combine(root, "luts");
        if (Directory.Exists(luts))
        {
            foreach (string file in Directory.EnumerateFiles(luts, "*.cube"))
            {
                (int n, float[] v) = CubeLut.Parse(File.ReadAllText(file));
                ushort[] s = CubeLut.ToStrip(n, v);
                // a grid point comes back as the file says (the layout), to the half float precision
                (float R, float G, float B) = CubeLut.SampleStrip(n, s, 3f / (n - 1), 5f / (n - 1), 7f / (n - 1));
                int i = (3 + n * (5 + n * 7)) * 3;
                bool same = Math.Abs(R - Math.Clamp(v[i], 0f, 1f)) < 1e-3 && Math.Abs(G - Math.Clamp(v[i + 1], 0f, 1f)) < 1e-3 && Math.Abs(B - Math.Clamp(v[i + 2], 0f, 1f)) < 1e-3;
                Check($"pack: {Path.GetFileName(file)} is a {n} grid and its grid points read back", n == 33 && same);
            }
        }
        foreach (string leaks in new[] { "leaks", "burns" })
        {
            string first = Directory.Exists(Path.Combine(root, leaks)) ? Directory.EnumerateFiles(Path.Combine(root, leaks), "*.png").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault() ?? string.Empty : string.Empty;
            if (first.Length == 0)
                continue;
            byte[] head = new byte[32];
            using (FileStream fs = File.OpenRead(first))
                _ = fs.Read(head, 0, head.Length);
            Check($"pack: {leaks} plates are 16 bit", EffectTextureSources.PngHeader(head) is { BitDepth: 16 });
        }
    }

    private static void Check(string name, bool ok)
    {
        if (!ok)
            _failures++;
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}");
    }
}
