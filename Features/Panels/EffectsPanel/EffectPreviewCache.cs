namespace SparkyEdit.EffectsPanel;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

/// <summary>
/// The still picture of every Effects panel card (the effect at its resting moment, default values) kept on disk, so a card shows its picture without the GPU: no hidden window, no pipeline compile,
/// no read back. Rendering a card costs a synchronous shader compile on the UI thread, which is what made the panel (and the viewer behind it) stall while it filled in.
/// <para>
/// The file name carries a hash of everything that decides what the picture looks like: the effect's id, the HLSL the renderer compiles (wrapper included), the parameters' defaults, the size of the
/// picture and the write time of SceneRenderer.dll. An edited effect, a rebuilt renderer or a changed default therefore gets a new picture; the old file of that effect is deleted.
/// Everything is best effort: a missing, damaged or unwritable cache just means the card is rendered as before.
/// </para>
/// </summary>
internal static class EffectPreviewCache
{
    private const string FormatVersion = "1";

    private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SparkyEdit", "EffectPreviewCache");
    private static readonly Dictionary<string, string> s_names = new(StringComparer.Ordinal);
    private static string? s_salt;

    private static string Salt()
    {
        if (s_salt != null)
            return s_salt;
        string dll = "0";
        try
        {
            string libName = OperatingSystem.IsWindows() ? "SceneRenderer.dll" : "libSceneRenderer.so";
            string path = Path.Combine(AppContext.BaseDirectory, libName);
            if (File.Exists(path))
                dll = File.GetLastWriteTimeUtc(path).Ticks.ToString();
        }
        catch
        {
            // no DLL next to the program: the salt is just 0
        }
        return s_salt = FormatVersion + "|" + EffectPreviewRenderer.Width + "x" + EffectPreviewRenderer.Height + "|" + dll;
    }

    private static string Prefix(ShaderEffectDefinition d) => string.Concat(d.DefId.Select(static c => char.IsLetterOrDigit(c) ? c : '_')) + "-";

    private static string FileName(ShaderEffectDefinition d)
    {
        lock (s_names)
        {
            if (s_names.TryGetValue(d.DefId, out string? known))
                return known;

            var text = new StringBuilder(Salt()).Append('|').Append(d.DefId).Append('|').Append(d.IsPhysics ? "physics" : d.GpuShader);
            foreach (ShaderEffectParam p in d.Params)
            {
                text.Append('|').Append(p.Key).Append(':');
                foreach (double x in p.Default)
                    text.Append(x.ToString("R", System.Globalization.CultureInfo.InvariantCulture)).Append(',');
            }
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..16];
            return s_names[d.DefId] = Prefix(d) + hash + ".bgra.z";
        }
    }

    /// <summary>Fills <paramref name="bgra"/> (made when null or too small) with the cached still of the effect. False when there is none.</summary>
    public static bool TryLoad(ShaderEffectDefinition definition, ref byte[]? bgra)
    {
        try
        {
            string path = Path.Combine(Folder, FileName(definition));
            if (!File.Exists(path))
                return false;

            int size = EffectPreviewRenderer.Width * EffectPreviewRenderer.Height * 4;
            if (bgra == null || bgra.Length < size)
                bgra = new byte[size];
            using FileStream file = File.OpenRead(path);
            using var inflate = new ZLibStream(file, CompressionMode.Decompress);
            inflate.ReadExactly(bgra, 0, size);
            return true;
        }
        catch
        {
            return false; // damaged: it is rendered again and the file is replaced
        }
    }

    private const string StillSuffix = ".bgra.z";

    // The scrub pictures of an effect (its 5 second window cut into <steps> stills) live in ONE file next to the resting still, with the same hash in its name:
    // an edited effect / rebuilt renderer / changed default gives a new name, so they are made again only then (not once per session).
    private static string ScrubFileName(ShaderEffectDefinition d, int steps) => FileName(d)[..^StillSuffix.Length] + ".scrub" + steps + ".z";

    /// <summary>The cached scrub pictures of the effect (all <paramref name="steps"/> of them), or null when there is no file. Reads the disk: call it from a pool thread.</summary>
    public static byte[][]? TryLoadScrub(ShaderEffectDefinition definition, int steps)
    {
        try
        {
            string path = Path.Combine(Folder, ScrubFileName(definition, steps));
            if (!File.Exists(path))
                return null;

            int size = EffectPreviewRenderer.Width * EffectPreviewRenderer.Height * 4;
            var frames = new byte[steps][];
            using FileStream file = File.OpenRead(path);
            using var inflate = new ZLibStream(file, CompressionMode.Decompress);
            for (int i = 0; i < steps; i++)
            {
                frames[i] = new byte[size];
                inflate.ReadExactly(frames[i], 0, size);
            }
            return frames;
        }
        catch
        {
            return null; // damaged or half written: they are rendered again and the file is replaced
        }
    }

    /// <summary>Keeps the scrub pictures of the effect (only when every one is made). Written on a pool thread; the pictures are never changed after they are made, so they are not copied.</summary>
    public static void StoreScrub(ShaderEffectDefinition definition, byte[]?[] frames)
    {
        int size = EffectPreviewRenderer.Width * EffectPreviewRenderer.Height * 4;
        foreach (byte[]? f in frames)
        {
            if (f == null || f.Length < size)
                return;
        }

        int steps = frames.Length;
        string name = ScrubFileName(definition, steps);
        string prefix = Prefix(definition);
        byte[][] held = [.. frames!];

        _ = Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(Folder);
                string path = Path.Combine(Folder, name);
                string temp = path + "." + Environment.CurrentManagedThreadId + ".tmp";
                using (FileStream file = File.Create(temp))
                using (var deflate = new ZLibStream(file, CompressionLevel.Fastest))
                {
                    foreach (byte[] f in held)
                        deflate.Write(f, 0, size);
                }
                File.Move(temp, path, true);

                foreach (string old in Directory.EnumerateFiles(Folder, prefix + "*.scrub*.z")) // the scrub pictures this effect had before it was edited
                {
                    if (!string.Equals(Path.GetFileName(old), name, StringComparison.Ordinal))
                        File.Delete(old);
                }
            }
            catch
            {
                // read only disk, a second instance writing the same file ...: no cache, nothing else is lost
            }
        });
    }

    /// <summary>Keeps the still of the effect (written on a pool thread, so the UI never waits for the disk).</summary>
    public static void Store(ShaderEffectDefinition definition, byte[] bgra)
    {
        int size = EffectPreviewRenderer.Width * EffectPreviewRenderer.Height * 4;
        if (bgra.Length < size)
            return;

        string name = FileName(definition);
        string prefix = Prefix(definition);
        byte[] copy = new byte[size];
        Buffer.BlockCopy(bgra, 0, copy, 0, size);

        _ = Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(Folder);
                string path = Path.Combine(Folder, name);
                string temp = path + "." + Environment.CurrentManagedThreadId + ".tmp";
                using (FileStream file = File.Create(temp))
                using (var deflate = new ZLibStream(file, CompressionLevel.Fastest))
                    deflate.Write(copy, 0, size);
                File.Move(temp, path, true);

                foreach (string old in Directory.EnumerateFiles(Folder, prefix + "*.bgra.z")) // the stills this effect had before it was edited
                {
                    if (!string.Equals(Path.GetFileName(old), name, StringComparison.Ordinal))
                        File.Delete(old);
                }
            }
            catch
            {
                // read only disk, a second instance writing the same file ...: no cache, nothing else is lost
            }
        });
    }
}
