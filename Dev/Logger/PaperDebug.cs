namespace SparkyEdit;

using SparkyEdit.EffectsPanel;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

/// <summary>
/// Logger group "PaperDebug": a trail of numbered stages for the Paper effect (black screen hunt), so the first stage that says "!!" is where it goes wrong:
///   1 definition   the .speffect / .hlsl that was loaded (which file, how old, is it the current shader, the parameter offsets the shader reads)
///   2 image load   the PNG folder on disk and the PIXELS decoded from it (min / mean / max / sigma per image: black or white images show here)
///   3 upload       the image set reaching the GPU (native return value, time)
///   4 register     the HLSL handed to the native renderer
///   5 compile / native chain / pipelines / classify   what the native renderer made of it (compile errors, PLAIN mode and why, failed pipelines)
///   6 frame        what is asked to draw: picture, opacity, chain, parameter values (named, raw, sanity checked)
///   7 probe        the finished canvas read back and measured (mean brightness, share of black pixels): "black" is a measurement
/// Switches: SPARKY_PAPERDEBUG=0 turns the whole group off, SPARKY_PAPERDEBUG_PROBE=0 only the canvas read back (it waits for the GPU).
/// </summary>
public static class PaperDebug
{
    public const string Group = "PaperDebug";
    public const string EffectId = "paper";
    public const string FolderName = "paper";

    public static bool Enabled { get; set; } = Environment.GetEnvironmentVariable("SPARKY_PAPERDEBUG") != "0";
    public static bool ProbeEnabled { get; set; } = Environment.GetEnvironmentVariable("SPARKY_PAPERDEBUG_PROBE") != "0";

    // the parameter floats paper.hlsl reads: values = 0..2 (Seed, Boil, Blend Mode)
    private static readonly (string Name, int Offset, int Count)[] ExpectedLayout =
    {
        ("Seed", 0, 1), ("Boil (fps)", 1, 1), ("Blend Mode", 2, 1),
    };

    public static bool IsPaper(ShaderEffectDefinition? def) => def != null && string.Equals(def.Id, EffectId, StringComparison.OrdinalIgnoreCase);

    public static bool IsPaperFolder(string? folder) => string.Equals(folder, FolderName, StringComparison.OrdinalIgnoreCase);

    public static void Log(string message, string stage)
    {
        if (Enabled)
            SparkyLogger.Log(message, stage, Group);
    }

    public static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    public static string RawFloats(float[]? v) => v == null ? "(null)" : "[" + string.Join(", ", v.Select(x => F(x))) + "]";

    private static string TexturesRoot => Path.Combine(AppContext.BaseDirectory, "Resources", "EffectTextures");

    // ------------------------------------------------------------------ the shader text

    /// <summary>Length, line count, hash and the markers that tell the shader versions apart.</summary>
    public static string Fingerprint(string? source)
    {
        if (string.IsNullOrEmpty(source))
            return "!! EMPTY";
        string hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(source)))[..8];
        int lines = source.Count(c => c == '\n') + 1;
        return $"{source.Length} chars, {lines} lines, sha1 {hash}"
            + (source.Contains("PpSliceAt", StringComparison.Ordinal) ? ", CURRENT texture shader (PpSliceAt)" : ", !! NOT the current texture shader (no PpSliceAt: an old copy?)")
            + (source.Contains("#define SPARKY_TEX_PAPER", StringComparison.Ordinal) ? ", has the SPARKY_TEX_PAPER define" : ", !! no SPARKY_TEX_PAPER define in front of it");
    }

    // ------------------------------------------------------------------ stage 1

    public static void LogDefinition(ShaderEffectDefinition def, string? speffectPath, string? hlslPath)
    {
        try
        {
            var sb = new StringBuilder(1024);
            sb.Append("DEFINITION loaded: id '").Append(def.Id).Append("', shader index ").Append(def.ShaderIndex).Append(", HasStrength ").Append(def.HasStrength).Append(", HasMask ").Append(def.HasMask);
            sb.Append("\n  .speffect: ").Append(FileInfoText(speffectPath));
            sb.Append("\n  .hlsl:     ").Append(FileInfoText(hlslPath));
            sb.Append("\n  shader (with the define lines in front): ").Append(Fingerprint(def.Shader));
            sb.Append("\n  image sets: ");
            if (def.ImageSets.Count == 0)
                sb.Append("!! NONE listed (the \"textures\" entry of paper.speffect is missing: SPARKY_TEX_PAPER would not exist)");
            foreach (EffectImageSet s in def.ImageSets)
                sb.Append(s.Name).Append(" -> folder '").Append(s.Folder).Append("', ").Append(s.Channels).Append(" channel(s), slot ").Append(s.Slot).Append("  ");
            sb.Append("\n  parameters (name @ first float, count, default, range):");
            foreach (ShaderEffectParam p in def.Params)
                sb.Append("\n    ").Append(p.Name).Append(" @").Append(p.Offset).Append(" x").Append(p.Count).Append("  default ").Append(string.Join("/", p.Default.Select(d => F(d)))).Append("  range ").Append(F(p.Min)).Append("..").Append(F(p.Max));
            foreach (string problem in LayoutProblems(def))
                sb.Append("\n  !! ").Append(problem);
            Log(sb.ToString(), "1 definition");
        }
        catch (Exception ex)
        {
            Log("the definition log failed: " + ex.Message, "1 definition");
        }
    }

    private static IEnumerable<string> LayoutProblems(ShaderEffectDefinition def)
    {
        foreach (var (name, offset, count) in ExpectedLayout)
        {
            ShaderEffectParam? p = def.Params.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (p == null)
                yield return $"parameter '{name}' is missing, paper.hlsl reads it at float {offset}";
            else if (p.Offset != offset || p.Count != count)
                yield return $"parameter '{name}' sits at float {p.Offset} (x{p.Count}) but paper.hlsl reads float {offset} (x{count}): the shader gets the wrong numbers";
        }
    }

    private static string FileInfoText(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return "(no path: embedded / runtime effect)";
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? $"{path} ({fi.Length} bytes, written {fi.LastWriteTime:yyyy-MM-dd HH:mm:ss})" : $"!! {path} DOES NOT EXIST";
        }
        catch (Exception ex)
        {
            return path + " (" + ex.Message + ")";
        }
    }

    /// <summary>Called once the static constructor of the library has read every folder.</summary>
    public static void LogLibraryResult(ShaderEffectDefinition? paper, IEnumerable<string> folders)
    {
        if (!Enabled)
            return;
        try
        {
            var sb = new StringBuilder(512);
            sb.Append(paper == null ? "!! after reading all Effects folders there is NO effect 'paper' in the library (see the 'skipped' lines in the Effects group)" : $"library ready: paper is index {paper.ShaderIndex}, from {paper.SourcePath}");
            sb.Append("\n  folders searched and every paper.* file in them (a second copy = a possible stale one):");
            foreach (string folder in folders)
            {
                sb.Append("\n    ").Append(folder).Append(Directory.Exists(folder) ? "" : "  (does not exist)");
                if (!Directory.Exists(folder))
                    continue;
                foreach (string file in Directory.EnumerateFiles(folder, "paper.*", SearchOption.AllDirectories))
                    sb.Append("\n      ").Append(FileInfoText(file));
            }
            sb.Append("\n  ").Append(DescribeTextureFolder());
            Log(sb.ToString(), "1 definition");
        }
        catch (Exception ex)
        {
            Log("the library log failed: " + ex.Message, "1 definition");
        }
    }

    /// <summary>
    /// The native renderer writes every shader it compiles to SceneRenderer_shaders\\&lt;hash&gt;.hlsl. Only files written SINCE THE APP STARTED are read (reading all of them cost over a second): is the current paper shader among them?
    /// </summary>
    public static string ShaderDumpReport()
    {
        try
        {
            DateTime started = Process.GetCurrentProcess().StartTime;
            var sb = new StringBuilder("compiled-shader dumps written since this app started: ");
            bool any = false;
            foreach (string root in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory }.Select(r => Path.GetFullPath(r).TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string dir = Path.Combine(root, "SceneRenderer_shaders");
                if (!Directory.Exists(dir))
                {
                    sb.Append("\n  ").Append(dir).Append(" (does not exist)");
                    continue;
                }
                any = true;
                var fresh = Directory.EnumerateFiles(dir, "*.hlsl").Select(f => new FileInfo(f)).Where(f => f.LastWriteTime >= started).ToList();
                var hits = fresh.Where(f => { try { return File.ReadAllText(f.FullName).Contains("PpSliceAt", StringComparison.Ordinal); } catch { return false; } }).ToList();
                sb.Append("\n  ").Append(dir).Append(": ").Append(fresh.Count).Append(" new file(s); ").Append(hits.Count).Append(" contain the paper shader");
                foreach (FileInfo f in hits.Take(3))
                    sb.Append("\n    ").Append(f.Name).Append(" (").Append(f.Length).Append(" bytes, written ").Append(f.LastWriteTime.ToString("HH:mm:ss")).Append(')');
                if (hits.Count == 0)
                    sb.Append(" !! paper was never handed to the shader compiler in this session");
            }
            if (!any)
                sb.Append("\n  (no dump folder found)");
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return "shader dump check failed: " + ex.Message;
        }
    }

    private static string s_crashSig = "";

    /// <summary>
    /// The native renderer catches every C++ / native exception inside a frame, writes it to SceneRenderer_crash.log and CARRIES ON with a frame that was never finished (nothing drawn = black).
    /// Reports the exception headers of that file (with the stage the frame was in) and its size / time; null when nothing changed since the last report (unless <paramref name="force"/>).
    /// </summary>
    public static string? CrashLogReport(bool force)
    {
        try
        {
            foreach (string root in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory }.Select(r => Path.GetFullPath(r).TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string path = Path.Combine(root, "SceneRenderer_crash.log");
                if (!File.Exists(path))
                    continue;
                var fi = new FileInfo(path);
                string sig = fi.Length + "|" + fi.LastWriteTimeUtc.Ticks;
                if (!force && sig == s_crashSig)
                    return null;
                s_crashSig = sig;

                string tail;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long take = Math.Min(fs.Length, 200_000);
                    fs.Seek(-take, SeekOrigin.End);
                    using var sr = new StreamReader(fs, Encoding.UTF8);
                    tail = sr.ReadToEnd();
                }
                string[] headers = tail.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Contains("EXCEPTION", StringComparison.Ordinal) || l.Contains("==== NATIVE", StringComparison.Ordinal) || l.Contains("stage '", StringComparison.Ordinal)).ToArray();
                var sb = new StringBuilder();
                sb.Append("SceneRenderer_crash.log: ").Append(path).Append(" (").Append(fi.Length).Append(" bytes, last written ").Append(fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss")).Append(")");
                if (headers.Length == 0)
                    sb.Append("\n  no exception headers in the last 200 KB");
                foreach (string h in headers.Skip(Math.Max(0, headers.Length - 8)))
                    sb.Append("\n  ").Append(h.Length > 300 ? h[..300] : h);
                return sb.ToString();
            }
            return force ? "no SceneRenderer_crash.log found next to the exe / in the working folder" : null;
        }
        catch (Exception ex)
        {
            return force ? "crash log check failed: " + ex.Message : null;
        }
    }

    // ------------------------------------------------------------------ stage 2

    public static string DescribeTextureFolder()
    {
        try
        {
            string root = TexturesRoot;
            string folder = Path.Combine(root, FolderName);
            if (!Directory.Exists(root))
                return $"!! {root} does not exist (the build copies Resources\\EffectTextures next to the exe: is the folder in the project and in the csproj?)";
            if (!Directory.Exists(folder))
                return $"!! {folder} does not exist. Folders there: " + string.Join(", ", Directory.EnumerateDirectories(root).Select(d => Path.GetFileName(d)));
            string[] files = Directory.EnumerateFiles(folder, "*.png").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();
            if (files.Length == 0)
                return $"!! {folder} has no .png files (other files: {string.Join(", ", Directory.EnumerateFiles(folder).Select(f => Path.GetFileName(f)).Take(8))})";
            var sb = new StringBuilder();
            sb.Append(folder).Append(": ").Append(files.Length).Append(" png file(s), first: ");
            sb.Append(string.Join(", ", files.Take(4).Select(f => Path.GetFileName(f) + " " + new FileInfo(f).Length + " B")));
            if (files.Any(f => new FileInfo(f).Length < 64))
                sb.Append("  !! some files are tiny (empty / broken?)");
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return "folder check failed: " + ex.Message;
        }
    }

    /// <summary>Per image statistics of the decoded pixels in 0..1: the shader expects every image centred on 0.5 with a sigma of about 0.12.</summary>
    public static string DescribeImageSet(EffectImagePixels img)
    {
        try
        {
            var sb = new StringBuilder(512);
            long layerBytes = (long)img.Width * img.Height * img.Channels;
            int show = Math.Min(img.Layers, 6);
            int bad = 0;
            double sumMean = 0;
            for (int l = 0; l < img.Layers; l++)
            {
                (double mean, double sigma, double min, double max) = LayerStats(img.Pixels, l * layerBytes, layerBytes, img.Channels);
                sumMean += mean;
                bool suspicious = sigma < 0.01 || mean < 0.2 || mean > 0.8;
                if (suspicious)
                    bad++;
                if (l < show || suspicious && bad <= 3)
                    sb.Append(l > 0 ? "\n  " : "").Append("image ").Append(l).Append(": mean ").Append(F(mean)).Append(" sigma ").Append(F(sigma)).Append(" min ").Append(F(min)).Append(" max ").Append(F(max)).Append(suspicious ? "  !! NOT a relief centred on 0.5 (the shader subtracts 0.5: a black / white / flat image gives a huge shade and a black or white picture)" : "");
            }
            if (img.Layers > show)
                sb.Append("\n  ... ").Append(img.Layers - show).Append(" more image(s), average of the means ").Append(F(sumMean / img.Layers));
            if (bad > 0)
                sb.Append("\n  !! ").Append(bad).Append(" of ").Append(img.Layers).Append(" image(s) look wrong");
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return "image statistics failed: " + ex.Message;
        }
    }

    private static (double Mean, double Sigma, double Min, double Max) LayerStats(byte[] px, long start, long length, int channels)
    {
        long step = Math.Max(1, length / 65536) * channels; // about 64k samples of the first channel
        double sum = 0, sum2 = 0, min = 1, max = 0;
        long n = 0;
        for (long i = start; i < start + length; i += step)
        {
            double v = px[i] / 255.0;
            sum += v;
            sum2 += v * v;
            if (v < min) min = v;
            if (v > max) max = v;
            n++;
        }
        if (n == 0)
            return (0, 0, 0, 0);
        double mean = sum / n;
        return (mean, Math.Sqrt(Math.Max(0, sum2 / n - mean * mean)), min, max);
    }

    // ------------------------------------------------------------------ stage 6

    public static string DescribeValues(ShaderEffectDefinition def, float[] v)
    {
        var parts = new List<string>();
        foreach (ShaderEffectParam p in def.Params)
        {
            if (p.Hidden)
                continue;
            var vals = new List<string>();
            for (int c = 0; c < p.Count && p.Offset + c < v.Length; c++)
                vals.Add(F(v[p.Offset + c]));
            parts.Add(p.Name + "=" + string.Join("/", vals) + (p.Unit ?? ""));
        }
        if (def.HasStrength && v.Length > ShaderEffectDefinition.StrengthSlot)
            parts.Add("Strength=" + F(v[ShaderEffectDefinition.StrengthSlot] * 100) + "%");
        return string.Join(", ", parts);
    }

    public static IEnumerable<string> ValueProblems(ShaderEffectDefinition def, float[] v)
    {
        for (int i = 0; i < v.Length; i++)
            if (float.IsNaN(v[i]) || float.IsInfinity(v[i]))
                yield return $"float {i} is {v[i]} (NaN / Infinity: the shader output can turn black)";
        foreach (string p in LayoutProblems(def))
            yield return p;
        if (v.Length > ShaderEffectDefinition.StrengthSlot)
        {
            float s = v[ShaderEffectDefinition.StrengthSlot];
            if (s <= 0f)
                yield return "Strength is 0: the effect shows nothing (the picture stays as it was)";
        }
        ShaderEffectParam? scale = def.Params.FirstOrDefault(x => x.Name == "Scale");
        if (scale != null && v[scale.Offset] <= 0f)
            yield return "Scale is 0 or less (the shader clamps it to 0.05)";
    }

    // ------------------------------------------------------------------ stage 7

    /// <summary>Measures a BGRA8 canvas read back from the GPU. <paramref name="black"/> = essentially nothing but black.</summary>
    public static string DescribeFrame(byte[] bgra, int w, int h, out bool black)
    {
        long total = (long)w * h;
        long step = Math.Max(1, total / 40000);
        double sumLuma = 0, maxLuma = 0;
        long n = 0, blackPx = 0, whitePx = 0, transparent = 0;
        double sr = 0, sg = 0, sb2 = 0;
        for (long i = 0; i < total; i += step)
        {
            long o = i * 4;
            int b = bgra[o], g = bgra[o + 1], r = bgra[o + 2], a = bgra[o + 3];
            double luma = (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
            sumLuma += luma;
            if (luma > maxLuma) maxLuma = luma;
            sr += r; sg += g; sb2 += b;
            if (r <= 2 && g <= 2 && b <= 2) blackPx++;
            if (r >= 253 && g >= 253 && b >= 253) whitePx++;
            if (a == 0) transparent++;
            n++;
        }
        double mean = n > 0 ? sumLuma / n : 0;
        double blackFrac = n > 0 ? (double)blackPx / n : 1;
        black = mean < 0.01 || blackFrac > 0.98;
        return $"{w}x{h}, mean brightness {F(mean * 100)}%, brightest sample {F(maxLuma * 100)}%, mean RGB {F(sr / Math.Max(1, n))}/{F(sg / Math.Max(1, n))}/{F(sb2 / Math.Max(1, n))}, black pixels {F(blackFrac * 100)}%, white pixels {F(100.0 * whitePx / Math.Max(1, n))}%"
            + (transparent > 0 ? $", alpha 0 pixels {F(100.0 * transparent / n)}%" : "")
            + (black ? "  !! THE FRAME IS BLACK" : "");
    }
}
