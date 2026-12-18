namespace SparkyEdit.EffectsPanel;

using Newtonsoft.Json.Linq;
using SkiaSharp;
using System;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

/// <summary>What an image set holds and how the renderer stores it (Stage 04).</summary>
public enum EffectImageKind
{
    /// <summary>PNG files, 8 bit per channel (the original kind): gray (R8) or RGBA (RGBA8, optionally sRGB).</summary>
    Images,
    /// <summary><c>.cube</c> 3D LUTs, one slice each, stored as an RGBA16F strip (never block compressed, no mip chain). Sampled with <c>SpLutAt</c>.</summary>
    Lut,
    /// <summary>PNG files (16 bit or 8 bit) stored as 16 bit float: HDR plates and smooth gradients without banding. <see cref="EffectImageSet.Gain"/> scales 1.0 of the file to light values above 1.</summary>
    Hdr,
}

/// <summary>
/// One IMAGE SET an effect or a transition asks for: the <c>"textures"</c> entry of its .speffect / .sptrans, e.g. <c>{ "name": "paper", "folder": "paper", "channels": 1 }</c>.
/// The images are the files of a folder (see <see cref="EffectImageSets.ResolveFolder"/> for where it is looked for), sorted by name. The renderer decodes them ONCE and keeps them as one GPU
/// texture array; the HLSL reaches the array through the macro <c>SPARKY_TEX_&lt;NAME&gt;</c> (see "Effect image sets" in Native/SceneRenderer/Shaders/LayerShaders.h).
/// </summary>
/// <param name="Name">The name in the HLSL: the macro is SPARKY_TEX_ plus this in capitals.</param>
/// <param name="Folder">The folder as the author wrote it: a plain name (AppData\SparkyEdit\EffectTextures, then Resources\EffectTextures) or <c>./sub/folder</c> next to the .speffect / .sptrans.</param>
/// <param name="Channels">1 = gray (the HLSL reads .r), 4 = RGBA (a lut is always 4).</param>
/// <param name="Srgb">8 bit RGBA only: the colours are sRGB (the GPU converts while sampling).</param>
/// <param name="Slot">Which of the renderer's g_FxTex0..7 holds the set. Sets with the same folder and options share one slot.</param>
public sealed record EffectImageSet(string Name, string Folder, int Channels, bool Srgb, int Slot)
{
    /// <summary>images (default), lut or hdr.</summary>
    public EffectImageKind Kind { get; init; } = EffectImageKind.Images;

    /// <summary>The folder <see cref="Folder"/> resolved to (absolute). Empty only for a record made by hand.</summary>
    public string FullPath { get; init; } = string.Empty;

    /// <summary>Images larger than this (longest side) are scaled down when they are loaded.</summary>
    public int MaxSize { get; init; } = EffectImageSets.LegacyMaxSize;

    /// <summary>"auto" (default) or "none". GPU block compression (BC7 / BC4 / BC6H) is NOT implemented: both load uncompressed (see docs/vfx-unlock/reports/stage-04.md). Accepted so files written for it keep working.</summary>
    public string Compress { get; init; } = "auto";

    /// <summary>hdr kind: the file's 1.0 means this much light (a 16 bit PNG cannot hold values above 1). Default 1.</summary>
    public float Gain { get; init; } = 1f;

    /// <summary>What identifies the content: entries with the same key share one GPU array and one slot.</summary>
    public string Key => string.Join("|", FullPath.ToLowerInvariant(), Kind, Channels, Srgb ? 1 : 0, MaxSize, Gain.ToString("R", CultureInfo.InvariantCulture));
}

/// <summary>The decoded pixels of an image set: <see cref="Layers"/> images of <see cref="Width"/> x <see cref="Height"/>, one after the other, rows top to bottom, <see cref="Channels"/> values per pixel.
/// <see cref="Format"/> 0: one byte per value. <see cref="Format"/> 1: IEEE half floats (two bytes per value, little endian), unclamped.</summary>
public sealed class EffectImagePixels
{
    public int Width { get; init; }
    public int Height { get; init; }
    public int Layers { get; init; }
    public int Channels { get; init; }
    public required byte[] Pixels { get; init; }

    /// <summary>0 = 8 bit, 1 = 16 bit float.</summary>
    public int Format { get; init; }

    /// <summary>True for a LUT strip: the renderer builds no mip chain.</summary>
    public bool NoMips { get; init; }

    /// <summary>Things the loader did on its own (an image resized to the first one, a plate scaled down to maxSize). Logged by the renderer.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>Bytes per value: 1 or 2.</summary>
    public int BytesPerValue => Format == 1 ? 2 : 1;

    /// <summary>An estimate of the GPU memory of the set (with the mip chain unless <see cref="NoMips"/>).</summary>
    public long GpuBytes => (long)(Width * (double)Height * Layers * Channels * BytesPerValue * (NoMips ? 1.0 : 4.0 / 3.0));
}

public static class EffectImageSets
{
    /// <summary>How many image sets the renderer holds at once (g_FxTex0..7). Sets with the same folder and options share one.</summary>
    public const int MaxSlots = 8;

    /// <summary>The most sets ONE effect or transition may name.</summary>
    public const int MaxPerShader = 4;

    /// <summary>The "maxSize" of a new style entry (kind lut / hdr, or a ./ folder) when the file does not say.</summary>
    public const int DefaultMaxSize = 2048;

    /// <summary>The "maxSize" of an entry in the OLD form (kind images, a plain folder name): the most the renderer accepts, so nothing is ever scaled down and old content (paper) renders bit for bit as before.</summary>
    public const int LegacyMaxSize = 8192;

    /// <summary>The old form of an entry: kind images and a plain folder name (not ./relative).</summary>
    internal static bool IsLegacyEntry(string kindText, string folder) => (kindText is "images" or "image") && !folder.StartsWith("./", StringComparison.Ordinal);

    private static int DefaultMaxSizeFor(EffectImageSet s) => IsLegacyEntry(s.Kind.ToString().ToLowerInvariant(), s.Folder) ? LegacyMaxSize : DefaultMaxSize;

    /// <summary>
    /// The kill switch of Stage 04: <c>SPARKYEDIT_FX_TEX=off</c> (or 0 / false) turns the NEW image set features off at run time: transitions with textures, LUT and HDR sets and <c>./</c> folders then see an empty 1x1 set
    /// (the shader's helpers return neutral values) and log one line. Effects in the old form (kind images, a plain folder name: <c>paper</c>) are never affected, so they render bit for bit as before.
    /// </summary>
    public static bool NewFeaturesEnabled { get; } = ReadSwitch();

    private static bool ReadSwitch()
    {
        string? v = Environment.GetEnvironmentVariable("SPARKYEDIT_FX_TEX");
        return !(string.Equals(v, "off", StringComparison.OrdinalIgnoreCase) || v == "0" || string.Equals(v, "false", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True when the kill switch holds this set back: it uses a Stage 04 feature (any transition, a kind other than images, a ./ folder).</summary>
    public static bool IsHeldBackBySwitch(EffectImageSet set, bool ownerIsTransition) =>
        !NewFeaturesEnabled && (ownerIsTransition || set.Kind != EffectImageKind.Images || set.Folder.StartsWith("./", StringComparison.Ordinal));

    private static readonly object Gate = new();

    private sealed class SlotInfo
    {
        public string Key = string.Empty;
        public int Refs;
        public int Generation;
        public string Stamp = string.Empty;
    }

    private static readonly SlotInfo[] Slots = Enumerable.Range(0, MaxSlots).Select(_ => new SlotInfo()).ToArray();

    /// <summary>Where the built-in folders live: <c>Resources\EffectTextures</c> next to the exe.</summary>
    public static string Root => Path.Combine(AppContext.BaseDirectory, "Resources", "EffectTextures");

    /// <summary>The user-wide folders: <c>%AppData%\SparkyEdit\EffectTextures</c>.</summary>
    public static string UserRoot
    {
        get
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(string.IsNullOrEmpty(appData) ? AppContext.BaseDirectory : appData, "SparkyEdit", "EffectTextures");
        }
    }

    // ------------------------------------------------------------------ path rules (pure: tested)

    /// <summary>
    /// Where the folder of a texture entry is. <paramref name="folder"/> is either a plain folder name (looked up in <paramref name="userRoot"/>, then <paramref name="builtInRoot"/>: the first that exists, else the built-in
    /// path so the error names it) or <c>./relative/path</c> next to the .speffect / .sptrans (<paramref name="baseFolder"/>; it may never leave that folder). Anything else is refused: <c>..</c>, absolute paths, drive letters,
    /// back slashes, an empty name. Returns the absolute path, or null with <paramref name="error"/> set (a message fit for the author).
    /// </summary>
    public static string? ResolveFolder(string folder, string? baseFolder, string userRoot, string builtInRoot, out string error)
    {
        error = string.Empty;
        string f = folder.Trim();
        if (f.Length == 0)
        {
            error = "\"folder\" is empty";
            return null;
        }
        if (f.Contains('\\') || f.Contains(':') || f.StartsWith('/') || Path.IsPathRooted(f))
        {
            error = $"\"folder\": \"{folder}\" is an absolute path or uses a back slash. Use a single folder name (looked up in the texture folders) or ./sub/folder next to the effect";
            return null;
        }
        string[] parts = f.Split('/');
        if (parts.Any(p => p == ".."))
        {
            error = $"\"folder\": \"{folder}\" contains '..': a folder may not leave the effect's own folder";
            return null;
        }

        if (f.StartsWith("./", StringComparison.Ordinal))
        {
            if (baseFolder == null)
            {
                error = $"\"folder\": \"{folder}\" is relative to the effect's file, but this definition has no file. Use a plain folder name, or make the effect with create_effect / create_transition";
                return null;
            }
            string[] rel = parts.Skip(1).Where(p => p.Length > 0 && p != ".").ToArray();
            if (rel.Length == 0)
            {
                error = $"\"folder\": \"{folder}\" names no folder";
                return null;
            }
            string baseFull = Path.GetFullPath(baseFolder);
            string full = Path.GetFullPath(Path.Combine(new[] { baseFull }.Concat(rel).ToArray()));
            string prefix = baseFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                error = $"\"folder\": \"{folder}\" leaves the effect's own folder";
                return null;
            }
            return full;
        }

        if (parts.Length != 1 || f == "." || f.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            error = $"\"folder\": \"{folder}\" has to be a single folder name (or ./sub/folder next to the effect)";
            return null;
        }
        string user = Path.Combine(userRoot, f);
        if (Directory.Exists(user))
            return user;
        return Path.Combine(builtInRoot, f);
    }

    public static string? ResolveFolder(string folder, string? baseFolder, out string error) => ResolveFolder(folder, baseFolder, UserRoot, Root, out error);

    // ------------------------------------------------------------------ parsing

    /// <summary>
    /// Reads the <c>"textures"</c> array of a .speffect / .sptrans. <paramref name="baseFolder"/> = the folder of that file (for <c>./</c> folders). Throws InvalidDataException with a message fit for the author when it is wrong.
    /// Claims a slot for every set; call <see cref="Release"/> when the definition goes away for good.
    /// </summary>
    public static IReadOnlyList<EffectImageSet> Parse(JToken? textures, string? baseFolder = null)
    {
        if (textures is not JArray arr || arr.Count == 0)
            return [];
        if (arr.Count > MaxPerShader)
            throw new InvalidDataException($"an effect or transition may name at most {MaxPerShader} image sets (\"textures\" has {arr.Count})");

        var parsed = new List<EffectImageSet>();
        foreach (JToken t in arr)
        {
            string name = ((string?)t["name"] ?? string.Empty).Trim();
            string folder = ((string?)t["folder"] ?? name).Trim();
            string kindText = ((string?)t["kind"] ?? "images").Trim().ToLowerInvariant();
            int channels = (int?)t["channels"] ?? 1;
            bool srgb = (bool?)t["srgb"] ?? false;
            int maxSize = (int?)t["maxSize"] ?? (IsLegacyEntry(kindText, folder) ? LegacyMaxSize : DefaultMaxSize);
            string compress = ((string?)t["compress"] ?? "auto").Trim().ToLowerInvariant();
            float gain = (float?)t["gain"] ?? 1f;

            if (name.Length == 0 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                throw new InvalidDataException("a texture needs a \"name\" of letters, digits and '_' (it becomes SPARKY_TEX_NAME in the HLSL)");
            EffectImageKind kind = kindText switch
            {
                "images" or "image" => EffectImageKind.Images,
                "lut" => EffectImageKind.Lut,
                "hdr" => EffectImageKind.Hdr,
                _ => throw new InvalidDataException($"texture '{name}': \"kind\" is images, lut or hdr"),
            };
            if (kind == EffectImageKind.Lut)
                channels = 4;
            if (channels is not (1 or 4))
                throw new InvalidDataException($"texture '{name}': \"channels\" is 1 (gray) or 4 (RGBA)");
            if (maxSize is < 16 or > 8192)
                throw new InvalidDataException($"texture '{name}': \"maxSize\" is from 16 to 8192");
            if (compress is not ("auto" or "none"))
                throw new InvalidDataException($"texture '{name}': \"compress\" is auto or none");
            if (float.IsNaN(gain) || gain <= 0f || gain > 1000f)
                throw new InvalidDataException($"texture '{name}': \"gain\" is above 0 and at most 1000");
            if (parsed.Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"texture '{name}' is listed twice");

            string? full = ResolveFolder(folder, baseFolder, out string error);
            if (full == null)
                throw new InvalidDataException($"texture '{name}': {error}");

            parsed.Add(new EffectImageSet(name, folder, channels, srgb && channels == 4 && kind == EffectImageKind.Images, -1)
            {
                Kind = kind,
                FullPath = full,
                MaxSize = maxSize,
                Compress = compress,
                Gain = kind == EffectImageKind.Hdr ? gain : 1f,
            });
        }

        // slots last, so a definition that fails above claims nothing. Two entries of one definition with the same key share a slot.
        var claimed = new List<int>();
        var list = new List<EffectImageSet>();
        try
        {
            foreach (EffectImageSet s in parsed)
            {
                int slot = Claim(s.Key, FolderStamp(s));
                claimed.Add(slot);
                list.Add(s with { Slot = slot });
            }
        }
        catch
        {
            foreach (int c in claimed)
                ReleaseSlot(c);
            throw;
        }
        return list;
    }

    private static string FolderStamp(EffectImageSet s)
    {
        try
        {
            if (!Directory.Exists(s.FullPath))
                return "missing";
            long ticks = 0;
            int n = 0;
            foreach (string f in Directory.EnumerateFiles(s.FullPath))
            {
                n++;
                ticks = Math.Max(ticks, File.GetLastWriteTimeUtc(f).Ticks);
            }
            return n + ":" + ticks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "unreadable";
        }
    }

    private static int Claim(string key, string stamp)
    {
        lock (Gate)
        {
            for (int i = 0; i < Slots.Length; i++)
            {
                if (Slots[i].Refs > 0 && Slots[i].Key == key)
                {
                    Slots[i].Refs++;
                    if (Slots[i].Stamp != stamp)
                    {
                        Slots[i].Stamp = stamp; // the files changed on disk while the set was alive: the renderer loads it again
                        Slots[i].Generation++;
                    }
                    return i;
                }
            }
            for (int i = 0; i < Slots.Length; i++)
            {
                if (Slots[i].Refs == 0)
                {
                    Slots[i].Key = key;
                    Slots[i].Refs = 1;
                    Slots[i].Stamp = stamp;
                    Slots[i].Generation++; // new content for this slot: whatever the GPU holds there is stale
                    return i;
                }
            }
        }
        throw new InvalidDataException($"too many different image sets: the renderer holds {MaxSlots} at once (effects and transitions that use the same folder and options share one)");
    }

    private static void ReleaseSlot(int slot)
    {
        lock (Gate)
        {
            if (slot >= 0 && slot < Slots.Length && Slots[slot].Refs > 0)
                Slots[slot].Refs--;
        }
    }

    /// <summary>Gives the slots of a definition back (a preview that is taken out again, an effect that was replaced). A slot nobody holds can be reused, and its GPU memory is freed when room is needed.</summary>
    public static void Release(IReadOnlyList<EffectImageSet>? sets)
    {
        if (sets == null)
            return;
        foreach (EffectImageSet s in sets)
            ReleaseSlot(s.Slot);
    }

    /// <summary>Takes the slots of a definition again (an effect that comes back after <see cref="Release"/>, see EffectLibrary.RevertRuntime). A slot that went to something else meanwhile is logged, never silently shared.</summary>
    public static void Retain(IReadOnlyList<EffectImageSet>? sets)
    {
        if (sets == null)
            return;
        foreach (EffectImageSet s in sets)
        {
            lock (Gate)
            {
                if (s.Slot >= 0 && s.Slot < Slots.Length && (Slots[s.Slot].Refs == 0 || Slots[s.Slot].Key == s.Key))
                {
                    if (Slots[s.Slot].Refs == 0)
                    {
                        Slots[s.Slot].Key = s.Key;
                        Slots[s.Slot].Generation++;
                    }
                    Slots[s.Slot].Refs++;
                    continue;
                }
            }
            SparkyLogger.Log($"The image set '{s.Name}' lost its slot {s.Slot} to another set while its effect was out; it may show the wrong images until the effect is made again.", "Effects");
        }
    }

    /// <summary>
    /// The files of a folder changed while sets on it are alive (a LUT was imported into <see cref="UserLuts.Folder"/>): every slot loaded from that folder gets a new generation, so the renderer loads it again
    /// on its next frame. The slots and the definitions that hold them stay as they are.
    /// </summary>
    public static void RefreshFolder(string fullPath)
    {
        string prefix = Path.GetFullPath(fullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant() + "|";
        lock (Gate)
        {
            for (int i = 0; i < Slots.Length; i++)
            {
                if (Slots[i].Refs > 0 && Slots[i].Key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    Slots[i].Stamp = "refreshed:" + DateTime.UtcNow.Ticks;
                    Slots[i].Generation++;
                }
            }
        }
        lock (s_prefetched)
            s_prefetched.Clear(); // a decode made before the change would bring the old files back
    }

    /// <summary>Changes every time the content of the slot changes (a new set, or its files changed on disk). The renderer uploads again when its copy has another number.</summary>
    public static int Generation(int slot)
    {
        lock (Gate)
            return slot >= 0 && slot < Slots.Length ? Slots[slot].Generation : 0;
    }

    /// <summary>True when no definition holds the slot: its GPU copy may be dropped.</summary>
    public static bool IsFree(int slot)
    {
        lock (Gate)
            return slot < 0 || slot >= Slots.Length || Slots[slot].Refs == 0;
    }

    /// <summary>The <c>textures</c> array as it is written to a .speffect / .sptrans / project file (every field the author wrote that is not a default).</summary>
    public static JArray ToJson(IReadOnlyList<EffectImageSet> sets) => new(sets.Select(t =>
    {
        var j = new JObject { ["name"] = t.Name, ["folder"] = t.Folder, ["channels"] = t.Channels };
        if (t.Srgb)
            j["srgb"] = true;
        if (t.Kind != EffectImageKind.Images)
            j["kind"] = t.Kind.ToString().ToLowerInvariant();
        if (t.MaxSize != DefaultMaxSizeFor(t))
            j["maxSize"] = t.MaxSize;
        if (t.Compress != "auto")
            j["compress"] = t.Compress;
        if (t.Kind == EffectImageKind.Hdr && t.Gain != 1f)
            j["gain"] = t.Gain;
        return j;
    }));

    /// <summary>The <c>#define SPARKY_TEX_NAME g_FxTexN</c> lines put in front of the shader's HLSL.</summary>
    public static string Prelude(IReadOnlyList<EffectImageSet> sets)
    {
        var sb = new StringBuilder();
        foreach (EffectImageSet s in sets)
            sb.Append("#define SPARKY_TEX_").Append(s.Name.ToUpperInvariant()).Append(" g_FxTex").Append(s.Slot).Append('\n');
        return sb.ToString();
    }

    // ------------------------------------------------------------------ loading

    // Decoded images handed over to the first Load of the same set (one shot, so the pixels are not kept once they are on the GPU); an entry nobody took within a minute is dropped.
    private static readonly Dictionary<string, (Task<EffectImagePixels> Task, long At)> s_prefetched = new(StringComparer.Ordinal);

    private static string PrefetchKey(EffectImageSet set) => set.Key;

    /// <summary>
    /// Starts decoding the images of these sets on a pool thread. Called when an effect card is clicked or dragged, so that by the time the effect lands on a clip the images are decoded: the renderer's first draw
    /// of the effect (on the render thread, which the UI waits for while it draws a frame) then only uploads them.
    /// </summary>
    public static void Prefetch(IReadOnlyList<EffectImageSet> sets)
    {
        if (sets.Count == 0)
            return;

        lock (s_prefetched)
        {
            foreach (string stale in s_prefetched.Where(p => Stopwatch.GetElapsedTime(p.Value.At).TotalSeconds > 60).Select(p => p.Key).ToList())
                s_prefetched.Remove(stale);

            foreach (EffectImageSet set in sets)
            {
                if (!s_prefetched.ContainsKey(PrefetchKey(set)))
                    s_prefetched[PrefetchKey(set)] = (Task.Run(() => LoadCore(set)), Stopwatch.GetTimestamp());
            }
        }
    }

    /// <summary>
    /// Decodes every file of the set's folder (sorted by name) into one byte array. Throws when the folder is missing or empty: the effect has to be told loudly, there is no silent fallback.
    /// Images of another size than the first are resized to it (a warning in <see cref="EffectImagePixels.Warnings"/>), and nothing is larger than the set's maxSize.
    /// </summary>
    public static EffectImagePixels Load(EffectImageSet set)
    {
        if (!PaperDebug.Enabled || !PaperDebug.IsPaperFolder(set.Folder))
        {
            Task<EffectImagePixels>? ready = null;
            lock (s_prefetched)
            {
                if (s_prefetched.Remove(PrefetchKey(set), out var entry))
                    ready = entry.Task;
            }
            if (ready != null)
            {
                try
                {
                    return ready.GetAwaiter().GetResult();
                }
                catch
                {
                    // the prefetch failed: decode again here, which reports the real error the usual way
                }
            }
            return LoadCore(set);
        }

        // Logger group "PaperDebug", stage 2: what is on disk, whether it decodes, and what the pixels hold
        long start = Stopwatch.GetTimestamp();
        PaperDebug.Log($"LOADING the image set '{set.Name}' (slot {set.Slot}, {set.Channels} channel(s)) from {FolderOf(set)}\n  {PaperDebug.DescribeTextureFolder()}", "2 image load");
        try
        {
            EffectImagePixels img = LoadCore(set);
            double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            PaperDebug.Log($"decoded {img.Layers} image(s) of {img.Width}x{img.Height}, {img.Channels} channel(s), {img.Pixels.Length / 1024.0 / 1024.0:0.0} MB in {ms:0.0} ms\n  {PaperDebug.DescribeImageSet(img)}", "2 image load");
            return img;
        }
        catch (Exception ex)
        {
            double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            PaperDebug.Log($"!! the image set could not be decoded after {ms:0.0} ms: {ex.GetType().Name}: {ex.Message}", "2 image load");
            throw;
        }
    }

    private static string FolderOf(EffectImageSet set) => set.FullPath.Length > 0 ? set.FullPath : Path.Combine(Root, set.Folder);

    private static EffectImagePixels LoadCore(EffectImageSet set)
    {
        string folder = FolderOf(set);
        if (!Directory.Exists(folder))
            throw new DirectoryNotFoundException($"the folder '{folder}' does not exist (a plain \"folder\" is looked up in %AppData%\\SparkyEdit\\EffectTextures, then in Resources\\EffectTextures next to the exe)");

        string pattern = set.Kind == EffectImageKind.Lut ? "*.cube" : "*.png";
        string[] files = Directory.EnumerateFiles(folder, pattern).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();
        if (files.Length == 0)
            throw new FileNotFoundException($"the folder '{folder}' has no {pattern} files");
        if (files.Length > 2048)
            throw new InvalidDataException($"the folder '{folder}' has {files.Length} images, the most an image set holds is 2048");

        return set.Kind switch
        {
            EffectImageKind.Lut => LoadLuts(files),
            EffectImageKind.Hdr => LoadHdr(set, files),
            _ => LoadImages(set, files),
        };
    }

    /// <summary>The size a set is stored at: the first image's, scaled down (same aspect) so its longest side is at most maxSize.</summary>
    internal static (int W, int H) TargetSize(int firstW, int firstH, int maxSize)
    {
        int longest = Math.Max(firstW, firstH);
        if (longest <= maxSize)
            return (firstW, firstH);
        double k = (double)maxSize / longest;
        return (Math.Max(1, (int)Math.Round(firstW * k)), Math.Max(1, (int)Math.Round(firstH * k)));
    }

    private static EffectImagePixels LoadImages(EffectImageSet set, string[] files)
    {
        int ch = set.Channels;
        int w = 0, h = 0;
        byte[]? all = null;
        var warnings = new List<string>();
        for (int i = 0; i < files.Length; i++)
        {
            using SKCodec codec = SKCodec.Create(files[i]) ?? throw new InvalidDataException($"Could not decode image '{files[i]}'.");
            int srcW = codec.Info.Width, srcH = codec.Info.Height;
            var srcInfo = new SKImageInfo(srcW, srcH, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            using var loaded = new SKBitmap(srcInfo);
            SKCodecResult res = codec.GetPixels(srcInfo, loaded.GetPixels());
            if (res != SKCodecResult.Success && res != SKCodecResult.IncompleteInput)
                throw new InvalidDataException($"Could not decode image '{files[i]}' ({res}).");

            if (i == 0)
            {
                (w, h) = TargetSize(loaded.Width, loaded.Height, set.MaxSize);
                long total = (long)w * h * ch * files.Length;
                if (total > int.MaxValue)
                    throw new InvalidDataException($"image set '{set.Folder}' is too big ({files.Length} images of {w}x{h}): more than 2 GB (lower \"maxSize\")");
                all = new byte[total];
                if (w != loaded.Width || h != loaded.Height)
                    warnings.Add($"'{Path.GetFileName(files[i])}' is {loaded.Width}x{loaded.Height}: the set is stored at {w}x{h} (maxSize {set.MaxSize})");
            }
            else if (loaded.Width != w || loaded.Height != h)
            {
                warnings.Add($"'{Path.GetFileName(files[i])}' is {loaded.Width}x{loaded.Height}, resized to {w}x{h} like the first image");
            }

            SKBitmap? resized = loaded.Width != w || loaded.Height != h ? Resize(loaded, w, h) : null;
            SKBitmap bmp = resized ?? loaded;
            try
            {
                ReadOnlySpan<byte> px = bmp.GetPixelSpan();
                int stride = bmp.RowBytes;
                long layerBase = (long)i * w * h * ch;
                for (int y = 0; y < h; y++)
                {
                    ReadOnlySpan<byte> row = px.Slice(y * stride, w * 4);
                    long o = layerBase + ((long)y * w * ch);
                    if (ch == 1)
                    {
                        for (int x = 0; x < w; x++)
                            all![o + x] = row[x * 4 + 1]; // gray: R = G = B, take G
                    }
                    else
                    {
                        for (int x = 0; x < w; x++)
                        {
                            all![o + (x * 4) + 0] = row[x * 4 + 2]; // R
                            all[o + (x * 4) + 1] = row[x * 4 + 1];  // G
                            all[o + (x * 4) + 2] = row[x * 4 + 0];  // B
                            all[o + (x * 4) + 3] = row[x * 4 + 3];  // A
                        }
                    }
                }
            }
            finally
            {
                resized?.Dispose();
            }
        }

        return new EffectImagePixels { Width = w, Height = h, Layers = files.Length, Channels = ch, Pixels = all!, Format = 0, Warnings = warnings };
    }

    private static SKBitmap Resize(SKBitmap src, int w, int h)
    {
        var dst = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using var canvas = new SKCanvas(dst);
        canvas.Clear(SKColors.Transparent);
        using var srcImg = SKImage.FromBitmap(src);
        using var paint = new SKPaint { BlendMode = SKBlendMode.Src };
        canvas.DrawImage(srcImg, new SKRect(0, 0, src.Width, src.Height), new SKRect(0, 0, w, h), new SKSamplingOptions(SKCubicResampler.CatmullRom), paint);
        return dst;
    }

    private static EffectImagePixels LoadHdr(EffectImageSet set, string[] files)
    {
        int ch = set.Channels;
        int w = 0, h = 0;
        byte[]? all = null;
        var warnings = new List<string>();
        for (int i = 0; i < files.Length; i++)
        {
            PngDecoder.Image img = PngDecoder.Decode(File.ReadAllBytes(files[i]));
            float[] rgba = ToRgbaFloat(img, set.Gain);
            int iw = img.Width, ih = img.Height;
            if (i == 0)
            {
                (w, h) = TargetSize(iw, ih, set.MaxSize);
                long total = (long)w * h * ch * 2 * files.Length;
                if (total > int.MaxValue)
                    throw new InvalidDataException($"image set '{set.Folder}' is too big ({files.Length} images of {w}x{h}): more than 2 GB (lower \"maxSize\")");
                all = new byte[total];
                if (w != iw || h != ih)
                    warnings.Add($"'{Path.GetFileName(files[i])}' is {iw}x{ih}: the set is stored at {w}x{h} (maxSize {set.MaxSize})");
            }
            else if (iw != w || ih != h)
            {
                warnings.Add($"'{Path.GetFileName(files[i])}' is {iw}x{ih}, resized to {w}x{h} like the first image");
            }
            if (iw != w || ih != h)
                rgba = ImageResample.Resize(rgba, iw, ih, w, h);

            long layerBase = (long)i * w * h * ch * 2;
            for (int p = 0; p < w * h; p++)
            {
                for (int c = 0; c < ch; c++)
                {
                    // gray set: the red channel (a gray PNG has R = G = B); RGBA set: all four
                    ushort bits = BitConverter.HalfToUInt16Bits((Half)rgba[p * 4 + c]);
                    long o = layerBase + (((long)p * ch) + c) * 2;
                    all![o] = (byte)(bits & 0xFF);
                    all[o + 1] = (byte)(bits >> 8);
                }
            }
        }
        return new EffectImagePixels { Width = w, Height = h, Layers = files.Length, Channels = ch, Pixels = all!, Format = 1, Warnings = warnings };
    }

    /// <summary>A decoded PNG as straight RGBA floats (value / max * gain; the alpha is not multiplied by the gain). Gray repeats into rgb, no alpha = 1.</summary>
    internal static float[] ToRgbaFloat(PngDecoder.Image img, float gain)
    {
        var o = new float[img.Width * img.Height * 4];
        float inv = 1f / img.MaxValue;
        int n = img.Channels;
        for (int p = 0; p < img.Width * img.Height; p++)
        {
            float r, g, b, a;
            switch (n)
            {
                case 1:
                    r = g = b = img.Samples[p] * inv;
                    a = 1f;
                    break;
                case 2:
                    r = g = b = img.Samples[p * 2] * inv;
                    a = img.Samples[p * 2 + 1] * inv;
                    break;
                case 3:
                    r = img.Samples[p * 3] * inv;
                    g = img.Samples[p * 3 + 1] * inv;
                    b = img.Samples[p * 3 + 2] * inv;
                    a = 1f;
                    break;
                default:
                    r = img.Samples[p * 4] * inv;
                    g = img.Samples[p * 4 + 1] * inv;
                    b = img.Samples[p * 4 + 2] * inv;
                    a = img.Samples[p * 4 + 3] * inv;
                    break;
            }
            o[p * 4] = r * gain;
            o[p * 4 + 1] = g * gain;
            o[p * 4 + 2] = b * gain;
            o[p * 4 + 3] = a;
        }
        return o;
    }

    private static EffectImagePixels LoadLuts(string[] files)
    {
        int size = 0;
        byte[]? all = null;
        for (int i = 0; i < files.Length; i++)
        {
            (int n, float[] rgb) parsed;
            try
            {
                parsed = CubeLut.Parse(File.ReadAllText(files[i]));
            }
            catch (InvalidDataException ex)
            {
                throw new InvalidDataException($"'{Path.GetFileName(files[i])}': {ex.Message}");
            }
            if (i == 0)
            {
                size = parsed.n;
                all = new byte[(long)size * size * size * 4 * 2 * files.Length];
            }
            else if (parsed.n != size)
            {
                throw new InvalidDataException($"'{Path.GetFileName(files[i])}' is a {parsed.n} grid, the first LUT is {size}: every LUT of a set has the same size");
            }

            ushort[] strip = CubeLut.ToStrip(size, parsed.rgb);
            Buffer.BlockCopy(strip, 0, all!, i * strip.Length * 2, strip.Length * 2);
        }
        return new EffectImagePixels { Width = size * size, Height = size, Layers = files.Length, Channels = 4, Pixels = all!, Format = 1, NoMips = true };
    }
}

/// <summary>Resampling of straight RGBA float images (the HDR sets): halve with a 2x2 box while the source is at least twice the target, then bilinear. Pure code.</summary>
internal static class ImageResample
{
    public static float[] Resize(float[] src, int sw, int sh, int dw, int dh)
    {
        while (sw >= dw * 2 && sh >= dh * 2)
        {
            int nw = sw / 2, nh = sh / 2;
            var half = new float[nw * nh * 4];
            for (int y = 0; y < nh; y++)
                for (int x = 0; x < nw; x++)
                    for (int c = 0; c < 4; c++)
                    {
                        float s = src[((2 * y) * sw + 2 * x) * 4 + c] + src[((2 * y) * sw + 2 * x + 1) * 4 + c] + src[((2 * y + 1) * sw + 2 * x) * 4 + c] + src[((2 * y + 1) * sw + 2 * x + 1) * 4 + c];
                        half[(y * nw + x) * 4 + c] = s * 0.25f;
                    }
            src = half;
            sw = nw;
            sh = nh;
        }
        if (sw == dw && sh == dh)
            return src;

        var dst = new float[dw * dh * 4];
        for (int y = 0; y < dh; y++)
        {
            float fy = Math.Clamp((y + 0.5f) * sh / dh - 0.5f, 0f, sh - 1);
            int y0 = (int)fy, y1 = Math.Min(sh - 1, y0 + 1);
            float ty = fy - y0;
            for (int x = 0; x < dw; x++)
            {
                float fx = Math.Clamp((x + 0.5f) * sw / dw - 0.5f, 0f, sw - 1);
                int x0 = (int)fx, x1 = Math.Min(sw - 1, x0 + 1);
                float tx = fx - x0;
                for (int c = 0; c < 4; c++)
                {
                    float top = src[(y0 * sw + x0) * 4 + c] * (1 - tx) + src[(y0 * sw + x1) * 4 + c] * tx;
                    float bottom = src[(y1 * sw + x0) * 4 + c] * (1 - tx) + src[(y1 * sw + x1) * 4 + c] * tx;
                    dst[(y * dw + x) * 4 + c] = top * (1 - ty) + bottom * ty;
                }
            }
        }
        return dst;
    }
}
