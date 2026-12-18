namespace SparkyEdit.EffectsPanel;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// The user's own 3D LUTs (the LUT effect, the <c>"lut"</c> custom control): the folder <c>&lt;user texture root&gt;/userluts</c> (see <see cref="EffectImageSets.UserRoot"/>), loaded as ONE "lut" image set.
/// <para>
/// The image set loads the files sorted by name and every LUT of a set must have the same grid, so an imported file is RESAMPLED to a <see cref="Grid"/> grid and saved as <c>NNNN_name.cube</c>, NNNN counting up.
/// The slice of a LUT is therefore its import order and never changes: that slice is what a clip stores (the effect's hidden parameter), so a project keeps its look when more LUTs are imported later.
/// Slice 0 is always <c>0000_none.cube</c>, the identity (nothing changes). Pure files: no editor, no GPU. The renderer reloads the set when <see cref="Import"/> calls <see cref="EffectImageSets.RefreshFolder"/>.
/// </para>
/// </summary>
public static class UserLuts
{
    public const string FolderName = "userluts";

    /// <summary>The grid every imported LUT is stored at (33 is what most grading tools export; a 65 grid is sampled down, a 17 grid up).</summary>
    public const int Grid = 33;

    private const string NoneFile = "0000_none.cube";
    private static readonly Regex Prefix = new(@"^\d{4}_", RegexOptions.Compiled);
    private static readonly object Gate = new();

    /// <summary>Set by the self test so it never writes into the user's real library.</summary>
    internal static string? FolderOverride
    {
        get => s_override;
        set
        {
            lock (Gate)
            {
                s_override = value;
                s_names = null;
            }
        }
    }

    private static string? s_override;

    public static string Folder => FolderOverride ?? Path.Combine(EffectImageSets.UserRoot, FolderName);

    /// <summary>Makes the folder with its identity LUT when it is missing, so the image set always resolves to it and always has a slice 0. Called before the effects are loaded.</summary>
    public static void EnsureFolder()
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Folder);
                string none = Path.Combine(Folder, NoneFile);
                if (!File.Exists(none))
                    File.WriteAllText(none, Write("None", Grid, Identity(Grid)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SparkyLogger.Log("Could not make the LUT folder " + Folder + ": " + ex.Message, "Effects");
        }
    }

    private static IReadOnlyList<string>? s_names;
    private static long s_namesAt;

    /// <summary>The LUTs in slice order (slice i = entry i), as names to show: "None" first. Read from disk at most every two seconds (the Effect Controls ask on every update).</summary>
    public static IReadOnlyList<string> Names()
    {
        lock (Gate)
        {
            if (s_names != null && System.Diagnostics.Stopwatch.GetElapsedTime(s_namesAt).TotalSeconds < 2)
                return s_names;
        }
        EnsureFolder();
        IReadOnlyList<string> names;
        try
        {
            names = Files().Select(DisplayName).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            names = ["None"];
        }
        lock (Gate)
        {
            s_names = names;
            s_namesAt = System.Diagnostics.Stopwatch.GetTimestamp();
        }
        return names;
    }

    private static string[] Files() =>
        Directory.EnumerateFiles(Folder, "*.cube").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray(); // the order EffectImageSets loads them in

    internal static string DisplayName(string file)
    {
        string name = Prefix.Replace(Path.GetFileNameWithoutExtension(file), string.Empty).Replace('_', ' ');
        return name.Length == 0 ? "LUT" : char.ToUpperInvariant(name[0]) + name[1..];
    }

    /// <summary>
    /// Copies a .cube file into the folder (resampled to <see cref="Grid"/>) and tells the renderer to reload the set. Returns the new LUT's slice. Throws InvalidDataException with a message fit for the user
    /// when the file cannot be used (a 1D LUT, a domain other than 0..1, bad numbers).
    /// </summary>
    public static int Import(string path)
    {
        (int size, float[] rgb) = CubeLut.Parse(Clean(File.ReadAllText(path)));
        float[] grid = size == Grid ? rgb : Resample(size, rgb, Grid);
        string title = Path.GetFileNameWithoutExtension(path);

        int slice;
        lock (Gate)
        {
            EnsureFolder();
            string[] files = Files();
            int next = 1;
            foreach (string f in files)
            {
                string stem = Path.GetFileName(f);
                if (stem.Length > 4 && int.TryParse(stem.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out int n))
                    next = Math.Max(next, n + 1);
            }
            if (next > 9999)
                throw new InvalidDataException("the LUT folder is full (9999 LUTs)");
            string target = Path.Combine(Folder, next.ToString("0000", CultureInfo.InvariantCulture) + "_" + Safe(title) + ".cube");
            File.WriteAllText(target, Write(title, Grid, grid));
            slice = Array.IndexOf(Files(), target);
            s_names = null;
        }
        EffectImageSets.RefreshFolder(Folder);
        return slice;
    }

    /// <summary>Lines some tools write that <see cref="CubeLut.Parse"/> does not know but that change nothing for a 0..1 LUT (Resolve's LUT_3D_INPUT_RANGE 0 1). Anything else is left for the parser to judge.</summary>
    internal static string Clean(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (string raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            string[] w = raw.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (w.Length == 3 && w[0].Equals("LUT_3D_INPUT_RANGE", StringComparison.OrdinalIgnoreCase)
                && float.TryParse(w[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float lo) && float.TryParse(w[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float hi)
                && Math.Abs(lo) < 1e-6f && Math.Abs(hi - 1f) < 1e-6f)
                continue;
            sb.Append(raw).Append('\n');
        }
        return sb.ToString();
    }

    private static string Safe(string name)
    {
        var sb = new StringBuilder();
        foreach (char c in name)
            sb.Append(char.IsLetterOrDigit(c) || c == '-' ? c : '_');
        string s = sb.ToString().Trim('_');
        return s.Length == 0 ? "lut" : s.Length > 60 ? s[..60] : s;
    }

    /// <summary>The identity grid: output = input. Red runs fastest, like a .cube file.</summary>
    internal static float[] Identity(int n)
    {
        var v = new float[n * n * n * 3];
        int k = 0;
        for (int b = 0; b < n; b++)
            for (int g = 0; g < n; g++)
                for (int r = 0; r < n; r++)
                {
                    v[k++] = r / (float)(n - 1);
                    v[k++] = g / (float)(n - 1);
                    v[k++] = b / (float)(n - 1);
                }
        return v;
    }

    /// <summary>A grid of side <paramref name="m"/> sampled trilinearly from one of side <paramref name="n"/> (the way the GPU reads a LUT).</summary>
    internal static float[] Resample(int n, float[] src, int m)
    {
        var dst = new float[m * m * m * 3];
        int k = 0;
        for (int b = 0; b < m; b++)
            for (int g = 0; g < m; g++)
                for (int r = 0; r < m; r++)
                {
                    float fr = r * (n - 1) / (float)(m - 1), fg = g * (n - 1) / (float)(m - 1), fb = b * (n - 1) / (float)(m - 1);
                    int r0 = Math.Min((int)fr, n - 2), g0 = Math.Min((int)fg, n - 2), b0 = Math.Min((int)fb, n - 2);
                    float tr = fr - r0, tg = fg - g0, tb = fb - b0;
                    for (int c = 0; c < 3; c++)
                    {
                        float At(int rr, int gg, int bb) => src[((((bb * n) + gg) * n) + rr) * 3 + c];
                        float c00 = At(r0, g0, b0) + ((At(r0 + 1, g0, b0) - At(r0, g0, b0)) * tr);
                        float c10 = At(r0, g0 + 1, b0) + ((At(r0 + 1, g0 + 1, b0) - At(r0, g0 + 1, b0)) * tr);
                        float c01 = At(r0, g0, b0 + 1) + ((At(r0 + 1, g0, b0 + 1) - At(r0, g0, b0 + 1)) * tr);
                        float c11 = At(r0, g0 + 1, b0 + 1) + ((At(r0 + 1, g0 + 1, b0 + 1) - At(r0, g0 + 1, b0 + 1)) * tr);
                        float c0 = c00 + ((c10 - c00) * tg), c1 = c01 + ((c11 - c01) * tg);
                        dst[k + c] = c0 + ((c1 - c0) * tb);
                    }
                    k += 3;
                }
        return dst;
    }

    internal static string Write(string title, int n, float[] rgb)
    {
        var sb = new StringBuilder(n * n * n * 28);
        sb.Append("TITLE \"").Append(title.Replace("\"", "'")).Append("\"\n");
        sb.Append("LUT_3D_SIZE ").Append(n.ToString(CultureInfo.InvariantCulture)).Append('\n');
        for (int i = 0; i < n * n * n; i++)
        {
            sb.Append(rgb[i * 3].ToString("0.000000", CultureInfo.InvariantCulture)).Append(' ')
              .Append(rgb[(i * 3) + 1].ToString("0.000000", CultureInfo.InvariantCulture)).Append(' ')
              .Append(rgb[(i * 3) + 2].ToString("0.000000", CultureInfo.InvariantCulture)).Append('\n');
        }
        return sb.ToString();
    }
}
