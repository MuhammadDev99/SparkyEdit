namespace SparkyEdit.Mcp.Creator;

using Newtonsoft.Json.Linq;
using SparkyEdit.EffectsPanel;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using System.Threading.Tasks;

/// <summary>
/// The <c>"textures"</c> argument of <c>create_effect</c> / <c>create_transition</c> / <c>preview_*</c> and the <c>list_effect_textures</c> tool (VFX Unlock, Stage 04).
/// <code>
/// "textures": [ { "name": "leak",  "from": "builtin:leaks" }                       a built-in image set (no copy: the plain folder name is written)
///             , { "name": "grade", "from": "builtin:luts/tealorange.cube" }       ONE file of a built-in set (copied; a .cube is a lut)
///             , { "name": "logo",  "from": "asset:Logo" }                          an image asset of the project (copied)
///             , { "name": "gen",   "from": "image:Badge" }                         a picture made by create_image / create_html_image (copied)
///             , { "name": "plate", "from": "file:C:\\pictures\\plate.png" }        a file of the user (copied) ]
/// </code>
/// Everything that is copied lands in <c>&lt;runtime folder&gt;\&lt;id&gt;\&lt;name&gt;\</c> (<c>%AppData%\SparkyEdit\Effects\AI\&lt;id&gt;\</c>, or Transitions\AI) and the saved definition names it as the relative folder
/// <c>./&lt;id&gt;/&lt;name&gt;</c>, so an effect carries its pictures and keeps working after a restart (EffectImageSets.ResolveFolder is the one place that decides what a folder may be).
/// A source may also be given as <c>{ "name", "folder", ... }</c> exactly as in a .speffect (the folder rules of EffectImageSets apply). The pure parts (parsing, the table of built-in looks, the PNG header, the entry that is written)
/// need no editor and are covered by <c>--tex-test</c>.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class EffectTextureSources
{
    // ------------------------------------------------------------------ pure

    internal enum SourceKind
    {
        /// <summary>builtin:&lt;folder&gt; : a whole set that already exists (built-in or in %AppData%\SparkyEdit\EffectTextures). Nothing is copied.</summary>
        Builtin,
        /// <summary>builtin:&lt;folder&gt;/&lt;file&gt; : one file of such a set, copied.</summary>
        BuiltinFile,
        /// <summary>asset:&lt;name&gt; : an image asset of the project, copied.</summary>
        Asset,
        /// <summary>image:&lt;name&gt; : a picture of create_image / create_html_image (Documents\SparkyEdit\MCP Images), else an asset of that name, copied.</summary>
        Image,
        /// <summary>file:&lt;absolute path&gt; : a picture or .cube of the user, copied.</summary>
        File,
        /// <summary>no "from", a "folder" as written in a .speffect: used as it is (EffectImageSets decides if it is allowed).</summary>
        Folder,
    }

    /// <summary>One entry of the argument, checked but not yet resolved.</summary>
    internal sealed record Request(string Name, SourceKind Kind, string Target, JObject Options);

    /// <summary>How a built-in folder is read when the author says nothing (the table of tools/gen_effect_textures.py): kind images / hdr / lut, channels 1 or 4, sRGB, the gain of an hdr set.</summary>
    internal sealed record Look(string Kind, int Channels, bool Srgb, float Gain);

    internal static readonly IReadOnlyDictionary<string, Look> BuiltinLooks = new Dictionary<string, Look>(StringComparer.OrdinalIgnoreCase)
    {
        ["bluenoise"] = new("images", 1, false, 1f),
        ["noise"] = new("images", 4, false, 1f),
        ["grain"] = new("images", 1, false, 1f),
        ["dust"] = new("images", 1, false, 1f),
        ["leaks"] = new("hdr", 4, false, 4f),
        ["burns"] = new("hdr", 4, false, 1f),
        ["lensdirt"] = new("images", 1, false, 1f),
        ["bokeh"] = new("images", 1, false, 1f),
        ["luts"] = new("lut", 4, false, 1f),
        ["paper"] = new("images", 4, false, 1f),
    };

    /// <summary>What a copied picture or file is read as when the author says nothing: an 8 bit RGBA picture in display values.</summary>
    internal static readonly Look PictureLook = new("images", 4, false, 1f);

    /// <summary>The largest picture file a texture may be copied from.</summary>
    internal const long MaxFileBytes = 64L * 1024 * 1024;

    /// <summary>The largest side of a picture a texture may be copied from (the renderer's own limit of a set).</summary>
    internal const int MaxPictureSide = 8192;

    private static readonly string[] PictureExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff"];

    internal static bool IsPicture(string path) => PictureExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    internal static bool IsCube(string path) => string.Equals(Path.GetExtension(path), ".cube", StringComparison.OrdinalIgnoreCase);

    internal static bool ValidName(string name) => name.Length is > 0 and <= 32 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    /// <summary>A single file name: no folders, no '..', no drive, nothing the file system treats specially.</summary>
    internal static bool IsLeaf(string name) =>
        name.Length > 0 && name != "." && name != ".." && name.IndexOfAny(['/', '\\', ':']) < 0 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    /// <summary>The relative folder that is written into the saved definition for a copied source: <c>./id/name</c>.</summary>
    internal static string RelativeFolder(string id, string name) => "./" + id + "/" + name;

    /// <summary>Reads the argument. Returns null and a message fit for the AI when it is wrong; an absent or empty argument is an empty list.</summary>
    internal static IReadOnlyList<Request>? ParseRequests(JToken? token, out string? problem)
    {
        problem = null;
        if (token == null || token.Type == JTokenType.Null)
            return [];
        if (token is not JArray array)
        {
            problem = "\"textures\" has to be an array of { name, from } objects, for example [ { \"name\": \"leak\", \"from\": \"builtin:leaks\" } ].";
            return null;
        }
        if (array.Count > EffectImageSets.MaxPerShader)
        {
            problem = $"an effect or transition may name at most {EffectImageSets.MaxPerShader} textures (\"textures\" has {array.Count}); a built-in set such as leaks holds several images already.";
            return null;
        }

        var list = new List<Request>();
        foreach (JToken item in array)
        {
            if (item is not JObject o)
            {
                problem = "every entry of \"textures\" has to be an object { name, from }.";
                return null;
            }
            string name = ((string?)o["name"] ?? string.Empty).Trim();
            if (!ValidName(name))
            {
                problem = $"texture name '{name}': use 1 to 32 letters, digits or '_' (it becomes SPARKY_TEX_{name.ToUpperInvariant()} in the HLSL).";
                return null;
            }
            if (list.Any(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                problem = $"texture '{name}' is listed twice.";
                return null;
            }

            string? from = o["from"]?.Type == JTokenType.String ? ((string?)o["from"])!.Trim() : null;
            string? folder = o["folder"]?.Type == JTokenType.String ? ((string?)o["folder"])!.Trim() : null;
            if (from == null && folder == null)
            {
                problem = $"texture '{name}' needs a \"from\": builtin:<set>, builtin:<set>/<file>, asset:<name>, image:<name> or file:<absolute path>.";
                return null;
            }
            if (from != null && folder != null)
            {
                problem = $"texture '{name}': give \"from\" or \"folder\", not both.";
                return null;
            }

            if (folder != null)
            {
                list.Add(new Request(name, SourceKind.Folder, folder, o));
                continue;
            }

            int colon = from!.IndexOf(':');
            if (colon <= 0)
            {
                problem = $"texture '{name}': \"from\" has to start with builtin:, asset:, image: or file: (got '{from}').";
                return null;
            }
            string prefix = from[..colon].Trim().ToLowerInvariant();
            string rest = from[(colon + 1)..].Trim();
            if (rest.Length == 0)
            {
                problem = $"texture '{name}': \"from\": '{from}' names nothing after the colon.";
                return null;
            }
            switch (prefix)
            {
                case "builtin":
                    list.Add(new Request(name, rest.Contains('/') ? SourceKind.BuiltinFile : SourceKind.Builtin, rest, o));
                    break;
                case "asset":
                    list.Add(new Request(name, SourceKind.Asset, rest, o));
                    break;
                case "image":
                    list.Add(new Request(name, SourceKind.Image, rest, o));
                    break;
                case "file":
                    list.Add(new Request(name, SourceKind.File, rest, o));
                    break;
                default:
                    problem = $"texture '{name}': unknown source '{prefix}:'. Use builtin:, asset:, image: or file:.";
                    return null;
            }
        }
        return list;
    }

    /// <summary>Splits <c>folder/file</c> of builtin:folder/file. Null when either part is not a plain name (so a path can never leave the set).</summary>
    internal static (string Folder, string File)? SplitBuiltinFile(string target)
    {
        string[] parts = target.Split('/');
        if (parts.Length != 2 || !IsLeaf(parts[0]) || !IsLeaf(parts[1]))
            return null;
        return (parts[0], parts[1]);
    }

    /// <summary>The entry written into the .speffect / .sptrans: the author's own options win over the defaults of the look. Throws InvalidDataException for an option of the wrong type.</summary>
    internal static JObject Entry(string name, string folder, Look look, JObject? options)
    {
        try
        {
            string kind = (options?.Value<string>("kind") ?? look.Kind).Trim().ToLowerInvariant();
            int channels = options?.Value<int?>("channels") ?? look.Channels;
            bool srgb = options?.Value<bool?>("srgb") ?? look.Srgb;
            float gain = options?.Value<float?>("gain") ?? look.Gain;
            int? maxSize = options?.Value<int?>("maxSize");
            string? compress = options?.Value<string>("compress");

            var j = new JObject { ["name"] = name, ["folder"] = folder, ["channels"] = kind == "lut" ? 4 : channels };
            if (kind != "images" && kind != "image")
                j["kind"] = kind;
            if (srgb)
                j["srgb"] = true;
            if (maxSize != null)
                j["maxSize"] = maxSize;
            if (!string.IsNullOrWhiteSpace(compress))
                j["compress"] = compress;
            if (kind == "hdr" && Math.Abs(gain - 1f) > 1e-6f)
                j["gain"] = gain;
            return j;
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or ArgumentException)
        {
            throw new InvalidDataException($"texture '{name}': kind is images, lut or hdr, channels 1 or 4, srgb true or false, gain a number, maxSize a whole number ({ex.Message}).");
        }
    }

    /// <summary>Width, height and bit depth from the header of a PNG file; null when it is not one. Needs only the first 25 bytes.</summary>
    internal static (int Width, int Height, int BitDepth)? PngHeader(ReadOnlySpan<byte> file)
    {
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (file.Length < 25 || !file[..8].SequenceEqual(signature) || file[12] != (byte)'I' || file[13] != (byte)'H' || file[14] != (byte)'D' || file[15] != (byte)'R')
            return null;
        int w = (file[16] << 24) | (file[17] << 16) | (file[18] << 8) | file[19];
        int h = (file[20] << 24) | (file[21] << 16) | (file[22] << 8) | file[23];
        return w > 0 && h > 0 ? (w, h, file[24]) : null;
    }

    /// <summary>True when <paramref name="path"/> is inside <paramref name="root"/> (never the root itself): the guard before anything is created or deleted.</summary>
    internal static bool IsInside(string root, string path)
    {
        string r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string p = Path.GetFullPath(path);
        return p.Length > r.Length && p.StartsWith(r, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The grid size of a .cube from its header lines (LUT_3D_SIZE), 0 when there is none. Reads only the start of the text.</summary>
    internal static int CubeSize(string text)
    {
        foreach (string raw in text.Split('\n').Take(40))
        {
            string line = raw.Trim();
            if (line.StartsWith("LUT_3D_SIZE", StringComparison.OrdinalIgnoreCase))
            {
                string[] words = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (words.Length > 1 && int.TryParse(words[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
                    return n;
            }
        }
        return 0;
    }

    // ------------------------------------------------------------------ folders

    /// <summary>A set folder as list_effect_textures shows it.</summary>
    internal sealed record FolderInfo(string Name, bool BuiltIn, string Path, int Count, int Width, int Height, string Kind, int Channels, float Gain);

    /// <summary>The sets the author can name with <c>builtin:&lt;name&gt;</c>: the built-in ones, then those in %AppData%\SparkyEdit\EffectTextures (a user set of the same name wins, as at run time).</summary>
    internal static List<FolderInfo> ListFolders()
    {
        var result = new List<FolderInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string root, bool builtIn) in new[] { (EffectImageSets.UserRoot, false), (EffectImageSets.Root, true) })
        {
            if (!Directory.Exists(root))
                continue;
            foreach (string dir in Directory.EnumerateDirectories(root).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                string name = Path.GetFileName(dir);
                if (!seen.Add(name))
                    continue;
                FolderInfo? info = Describe(name, builtIn, dir);
                if (info != null)
                    result.Add(info);
            }
        }
        return result.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static FolderInfo? Describe(string name, bool builtIn, string dir)
    {
        try
        {
            string[] pngs = Directory.EnumerateFiles(dir, "*.png").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();
            string[] cubes = Directory.EnumerateFiles(dir, "*.cube").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();
            BuiltinLooks.TryGetValue(name, out Look? look);
            if (cubes.Length > 0 && pngs.Length == 0)
            {
                int n = CubeSize(File.ReadAllText(cubes[0]));
                return new FolderInfo(name, builtIn, dir, cubes.Length, n * n, n, "lut", 4, 1f);
            }
            if (pngs.Length == 0)
                return null;
            byte[] head = new byte[32];
            using (FileStream fs = File.OpenRead(pngs[0]))
                _ = fs.Read(head, 0, head.Length);
            var header = PngHeader(head);
            string kind = look?.Kind ?? (header?.BitDepth == 16 ? "hdr" : "images");
            return new FolderInfo(name, builtIn, dir, pngs.Length, header?.Width ?? 0, header?.Height ?? 0, kind, look?.Channels ?? 4, look?.Gain ?? 1f);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ resolving and copying

    /// <summary>The result of <see cref="MaterializeAsync"/>: the <c>textures</c> array to put into the definition and one line per entry for the reply.</summary>
    internal sealed record Materialized(JArray Textures, IReadOnlyList<string> Notes);

    /// <summary>
    /// Resolves every entry (built-in sets are named, the rest is copied into <c>&lt;runtimeRoot&gt;\&lt;id&gt;\&lt;name&gt;\</c>) and returns the array for the definition. Returns the problem as a message fit for the AI
    /// when something cannot be used (the name of the asset is unknown, the file does not exist, a LUT does not parse ...); then nothing of this call is left on disk.
    /// </summary>
    internal static async Task<(Materialized? Result, string? Problem)> MaterializeAsync(JToken? token, string id, string runtimeRoot)
    {
        IReadOnlyList<Request>? requests = ParseRequests(token, out string? parseProblem);
        if (requests == null)
            return (null, parseProblem);
        if (requests.Count == 0)
            return (new Materialized([], []), null);

        string idFolder = Path.Combine(runtimeRoot, id);
        bool existed = Directory.Exists(idFolder);
        var textures = new JArray();
        var notes = new List<string>();
        try
        {
            foreach (Request r in requests)
            {
                (JObject? entry, string? problem, string note) = await ResolveAsync(r, id, runtimeRoot);
                if (entry == null)
                {
                    if (!existed)
                        DeleteFolder(runtimeRoot, id);
                    return (null, problem);
                }
                textures.Add(entry);
                notes.Add(note);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            if (!existed)
                DeleteFolder(runtimeRoot, id);
            return (null, "textures: " + ex.Message);
        }
        return (new Materialized(textures, notes), null);
    }

    private static async Task<(JObject? Entry, string? Problem, string Note)> ResolveAsync(Request r, string id, string runtimeRoot)
    {
        switch (r.Kind)
        {
            case SourceKind.Folder:
            {
                var copy = (JObject)r.Options.DeepClone();
                copy.Remove("from");
                return (copy, null, $"{r.Name} = folder '{r.Target}' (as written)");
            }

            case SourceKind.Builtin:
            {
                string? full = EffectImageSets.ResolveFolder(r.Target, null, out string error);
                if (full == null)
                    return (null, $"texture '{r.Name}': {error}", string.Empty);
                if (!Directory.Exists(full))
                    return (null, $"texture '{r.Name}': there is no set called '{r.Target}'. Sets: {SetNames()}. list_effect_textures shows them with pictures.", string.Empty);
                Look look = BuiltinLooks.TryGetValue(r.Target, out Look? known) ? known! : (Directory.EnumerateFiles(full, "*.cube").Any() ? new Look("lut", 4, false, 1f) : PictureLook);
                JObject entry = Entry(r.Name, r.Target, look, r.Options);
                int count = Directory.EnumerateFiles(full, look.Kind == "lut" ? "*.cube" : "*.png").Count();
                return (entry, null, $"{r.Name} = built-in set '{r.Target}' ({count} {(look.Kind == "lut" ? "LUTs" : "images")}, {Describe(entry)})");
            }

            case SourceKind.BuiltinFile:
            {
                (string Folder, string File)? parts = SplitBuiltinFile(r.Target);
                if (parts == null)
                    return (null, $"texture '{r.Name}': \"builtin:{r.Target}\" has to be builtin:<set>/<file>, two plain names (for example builtin:luts/tealorange.cube).", string.Empty);
                string? full = EffectImageSets.ResolveFolder(parts.Value.Folder, null, out string error);
                if (full == null)
                    return (null, $"texture '{r.Name}': {error}", string.Empty);
                string file = Path.Combine(full, parts.Value.File);
                if (!File.Exists(file))
                    return (null, $"texture '{r.Name}': the set '{parts.Value.Folder}' has no file '{parts.Value.File}'. Its files: {FileNames(full)}.", string.Empty);
                return await CopyAsync(r, id, runtimeRoot, file, "built-in file " + r.Target);
            }

            case SourceKind.Asset:
            {
                (string? path, string? error) = await PreviewPictures.FindAssetFileAsync(r.Target);
                if (path == null)
                    return (null, $"texture '{r.Name}': {error}", string.Empty);
                return await CopyAsync(r, id, runtimeRoot, path, $"asset '{r.Target}'");
            }

            case SourceKind.Image:
            {
                string fileName = Path.HasExtension(r.Target) ? r.Target : r.Target + ".png";
                if (IsLeaf(fileName))
                {
                    string made = Path.Combine(ImageBuilder.ImageFolder, fileName);
                    if (File.Exists(made))
                        return await CopyAsync(r, id, runtimeRoot, made, $"picture '{fileName}' of create_image");
                }
                (string? path, string? error) = await PreviewPictures.FindAssetFileAsync(r.Target);
                if (path == null)
                    return (null, $"texture '{r.Name}': there is no picture '{r.Target}' in Documents\\SparkyEdit\\MCP Images (made by create_image / create_html_image) and no asset of that name ({error}).", string.Empty);
                return await CopyAsync(r, id, runtimeRoot, path, $"asset '{r.Target}'");
            }

            default: // File
            {
                string path = r.Target;
                if (!Path.IsPathRooted(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
                    return (null, $"texture '{r.Name}': file: needs an absolute path on this computer (for example file:C:\\\\pictures\\\\plate.png), not '{path}'.", string.Empty);
                if (!File.Exists(path))
                    return (null, $"texture '{r.Name}': the file '{path}' does not exist.", string.Empty);
                return await CopyAsync(r, id, runtimeRoot, path, "file " + Path.GetFileName(path));
            }
        }
    }

    private static string Describe(JObject entry)
    {
        string kind = (string?)entry["kind"] ?? "images";
        var sb = new StringBuilder(kind);
        sb.Append(", ").Append((int?)entry["channels"] == 1 ? "gray" : "RGBA");
        if (entry["srgb"] != null)
            sb.Append(", sRGB");
        if (entry["gain"] != null)
            sb.Append(", gain ").Append(((float)entry["gain"]!).ToString("0.###", CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    private static string SetNames() => string.Join(", ", ListFolders().Select(f => f.Name));

    private static string FileNames(string folder)
    {
        try
        {
            return string.Join(", ", Directory.EnumerateFiles(folder).Select(f => Path.GetFileName(f)).Take(24));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "(unreadable)";
        }
    }

    private static Task<(JObject? Entry, string? Problem, string Note)> CopyAsync(Request r, string id, string runtimeRoot, string source, string what) =>
        Task.Run<(JObject? Entry, string? Problem, string Note)>(() =>
        {
            if (IsCube(source))
            {
                string text = File.ReadAllText(source);
                try
                {
                    _ = CubeLut.Parse(text);
                }
                catch (InvalidDataException ex)
                {
                    return (null, $"texture '{r.Name}': {what} is not a usable .cube LUT: {ex.Message}", string.Empty);
                }
                string dir = PrepareFolder(runtimeRoot, id, r.Name);
                File.WriteAllText(Path.Combine(dir, Path.GetFileNameWithoutExtension(source) + ".cube"), text, new UTF8Encoding(false));
                JObject lut = Entry(r.Name, RelativeFolder(id, r.Name), new Look("lut", 4, false, 1f), r.Options);
                return (lut, null, $"{r.Name} = {what}, copied (LUT grid {CubeSize(text)})");
            }

            if (!IsPicture(source))
                return (null, $"texture '{r.Name}': {what} is not a picture (png, jpg, bmp, gif, webp, tif) or a .cube LUT.", string.Empty);
            if (new FileInfo(source).Length > MaxFileBytes)
                return (null, $"texture '{r.Name}': {what} is larger than {MaxFileBytes / 1024 / 1024} MB.", string.Empty);

            string target = PrepareFolder(runtimeRoot, id, r.Name);
            string dest = Path.Combine(target, "00.png");
            int w, h;
            if (string.Equals(Path.GetExtension(source), ".png", StringComparison.OrdinalIgnoreCase))
            {
                // a PNG is copied byte for byte: a 16 bit file keeps its 16 bits (kind hdr)
                byte[] bytes = File.ReadAllBytes(source);
                (int Width, int Height, int BitDepth)? header = PngHeader(bytes);
                if (header == null)
                    return (null, $"texture '{r.Name}': {what} is not a valid PNG file.", string.Empty);
                (w, h, _) = header.Value;
                if (w > MaxPictureSide || h > MaxPictureSide)
                    return (null, $"texture '{r.Name}': {what} is {w}x{h}; the longest side may be {MaxPictureSide}.", string.Empty);
                File.WriteAllBytes(dest, bytes);
            }
            else
            {
                using SkiaSharp.SKBitmap? bitmap = SkiaSharp.SKBitmap.Decode(source);
                if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
                    return (null, $"texture '{r.Name}': {what} is not a picture the editor can read.", string.Empty);
                w = bitmap.Width;
                h = bitmap.Height;
                if (w > MaxPictureSide || h > MaxPictureSide)
                    return (null, $"texture '{r.Name}': {what} is {w}x{h}; the longest side may be {MaxPictureSide}.", string.Empty);
                using SkiaSharp.SKImage image = SkiaSharp.SKImage.FromBitmap(bitmap);
                using SkiaSharp.SKData data = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                File.WriteAllBytes(dest, data.ToArray());
            }

            JObject entry = Entry(r.Name, RelativeFolder(id, r.Name), PictureLook, r.Options);
            return (entry, null, $"{r.Name} = {what}, copied ({w}x{h}, {Describe(entry)})");
        });

    /// <summary>Makes <c>&lt;runtimeRoot&gt;\&lt;id&gt;\&lt;name&gt;</c> empty and returns it. Never touches anything outside the runtime folder.</summary>
    private static string PrepareFolder(string runtimeRoot, string id, string name)
    {
        string dir = Path.Combine(runtimeRoot, id, name);
        if (!IsInside(runtimeRoot, dir))
            throw new InvalidDataException("the texture folder would leave the effects folder");
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Removes <c>&lt;runtimeRoot&gt;\&lt;id&gt;</c> with the copied pictures (a preview leaves nothing behind; a failed create takes its copies back). Best effort.</summary>
    internal static void DeleteFolder(string runtimeRoot, string id)
    {
        try
        {
            string dir = Path.Combine(runtimeRoot, id);
            if (IsInside(runtimeRoot, dir) && Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // a file the renderer still reads: it is removed with the next call
        }
    }

    // ------------------------------------------------------------------ list_effect_textures

    private const int CellW = 192;
    private const int CellH = 108;

    /// <summary>The reply of <c>list_effect_textures</c>: one line per set and a contact sheet so the author can choose with its eyes. With <paramref name="folder"/> the sheet shows every image of that one set, numbered by slice.</summary>
    internal static McpResult ListTextures(string? folder)
    {
        List<FolderInfo> folders = ListFolders();
        var text = new StringBuilder();
        var cells = new List<StripCell>();

        if (!string.IsNullOrWhiteSpace(folder))
        {
            FolderInfo? one = folders.FirstOrDefault(f => string.Equals(f.Name, folder.Trim(), StringComparison.OrdinalIgnoreCase));
            if (one == null)
                return McpResult.Error($"There is no texture set '{folder}'. Sets: {string.Join(", ", folders.Select(f => f.Name))}.");
            text.AppendLine($"Set '{one.Name}': {Line(one)}");
            text.AppendLine($"Use it:  {Snippet(one)}");
            text.AppendLine("The numbers on the picture are the slice of each image (FxTexLod(SPARKY_TEX_" + one.Name.ToUpperInvariant() + ", uv, slice, 0.0)).");
            string pattern = one.Kind == "lut" ? "*.cube" : "*.png";
            string[] files = Directory.EnumerateFiles(one.Path, pattern).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Take(24).ToArray();
            for (int i = 0; i < files.Length; i++)
            {
                StripCell? cell = Thumbnail(files[i], one, i.ToString(CultureInfo.InvariantCulture));
                if (cell != null)
                    cells.Add(cell.Value);
                text.AppendLine($"  {i}: {Path.GetFileName(files[i])}");
            }
        }
        else
        {
            text.AppendLine("Texture sets you can use in an effect or transition (\"textures\": [ { \"name\": \"leak\", \"from\": \"builtin:<set>\" } ]); the HLSL then has SPARKY_TEX_LEAK. Up to 4 per effect.");
            text.AppendLine("The sheet shows the first image of each set, numbered like the list. list_effect_textures with \"folder\": \"<set>\" shows every image of one set.");
            for (int i = 0; i < folders.Count; i++)
            {
                text.AppendLine($"  #{i + 1}  {folders[i].Name}: {Line(folders[i])}");
                string pattern = folders[i].Kind == "lut" ? "*.cube" : "*.png";
                string? first = Directory.EnumerateFiles(folders[i].Path, pattern).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                StripCell? cell = first == null ? null : Thumbnail(first, folders[i], "#" + (i + 1).ToString(CultureInfo.InvariantCulture));
                if (cell != null)
                    cells.Add(cell.Value);
            }
            text.AppendLine("Your own pictures: \"from\": \"asset:<name>\", \"image:<name>\" (made by create_image) or \"file:<absolute path>\"; a single LUT: \"builtin:luts/tealorange.cube\".");
        }

        McpResult result = McpResult.Text(text.ToString().TrimEnd());
        if (cells.Count > 0)
        {
            byte[] rgb = StripComposer.Compose(cells, Math.Min(cells.Count, 4), out int w, out int h);
            result.AddImage(Png.EncodeRgb(rgb, w, h));
        }
        return result;
    }

    private static string Line(FolderInfo f)
    {
        string size = f.Kind == "lut" ? $"grid {(int)Math.Round(Math.Sqrt(f.Width))}" : $"{f.Width}x{f.Height}";
        string how = f.Kind switch
        {
            "lut" => "LUT, use SpLutAt(SPARKY_TEX_<NAME>, slice, rgb, SpLutSize(SPARKY_TEX_<NAME>))",
            "hdr" => $"HDR, 16 bit{(Math.Abs(f.Gain - 1f) > 1e-6f ? $", a file's 1.0 means {f.Gain.ToString("0.###", CultureInfo.InvariantCulture)} x white" : string.Empty)}",
            _ => f.Channels == 1 ? "gray (read .r)" : "RGBA",
        };
        return $"{f.Count} {(f.Kind == "lut" ? "LUTs" : "images")}, {size}, {how}{(f.BuiltIn ? string.Empty : ", yours in %AppData%")}";
    }

    private static string Snippet(FolderInfo f) => $"{{ \"name\": \"{f.Name}\", \"from\": \"builtin:{f.Name}\" }}";

    private static StripCell? Thumbnail(string file, FolderInfo set, string label)
    {
        try
        {
            if (IsCube(file))
                return LutThumbnail(file, label);

            using SkiaSharp.SKBitmap? bitmap = SkiaSharp.SKBitmap.Decode(file);
            if (bitmap == null || bitmap.Width <= 0)
                return null;
            SkiaSharp.SKColor[] pixels = bitmap.Pixels;
            var bgra = new byte[bitmap.Width * bitmap.Height * 4];
            for (int i = 0; i < pixels.Length; i++)
            {
                bgra[i * 4] = pixels[i].Blue;
                bgra[i * 4 + 1] = pixels[i].Green;
                bgra[i * 4 + 2] = pixels[i].Red;
                bgra[i * 4 + 3] = 255; // the alpha of a utility texture is data (curl noise), not see-through
            }
            byte[] fit = PreviewPictures.FitBgra(bgra, bitmap.Width, bitmap.Height, CellW, CellH);
            float exposure = set.Kind == "hdr" ? Math.Max(set.Gain, 1f) : 1f; // a plate that holds 1/4 of its light in the file is shown at full brightness
            var rgb = new byte[CellW * CellH * 3];
            for (int i = 0; i < CellW * CellH; i++)
            {
                rgb[i * 3] = (byte)Math.Min(255, fit[i * 4 + 2] * exposure);
                rgb[i * 3 + 1] = (byte)Math.Min(255, fit[i * 4 + 1] * exposure);
                rgb[i * 3 + 2] = (byte)Math.Min(255, fit[i * 4] * exposure);
            }
            return new StripCell(rgb, CellW, CellH, label);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>A LUT shown as what it does: a hue sweep fading to grey under a grey ramp, graded by the LUT (the lookup the GPU does, on the strip the GPU gets).</summary>
    private static StripCell? LutThumbnail(string file, string label)
    {
        (int size, float[] values) = CubeLut.Parse(File.ReadAllText(file));
        ushort[] strip = CubeLut.ToStrip(size, values);
        var rgb = new byte[CellW * CellH * 3];
        for (int y = 0; y < CellH; y++)
        {
            for (int x = 0; x < CellW; x++)
            {
                float u = (x + 0.5f) / CellW, v = (y + 0.5f) / CellH;
                float r, g, b;
                if (v < 0.75f)
                    (r, g, b) = HsvToRgb(u, 0.85f, 1.0f - 0.85f * (v / 0.75f));
                else
                    r = g = b = u;
                (float R, float G, float B) graded = CubeLut.SampleStrip(size, strip, r, g, b);
                rgb[(y * CellW + x) * 3] = ToByte(graded.R);
                rgb[(y * CellW + x) * 3 + 1] = ToByte(graded.G);
                rgb[(y * CellW + x) * 3 + 2] = ToByte(graded.B);
            }
        }
        return new StripCell(rgb, CellW, CellH, label);
    }

    private static byte ToByte(float v) => (byte)Math.Clamp((int)MathF.Round(v * 255f), 0, 255);

    internal static (float R, float G, float B) HsvToRgb(float h, float s, float v)
    {
        float hh = (h - MathF.Floor(h)) * 6f;
        int i = (int)MathF.Floor(hh);
        float f = hh - i, p = v * (1 - s), q = v * (1 - s * f), t = v * (1 - s * (1 - f));
        return (i % 6) switch
        {
            0 => (v, t, p),
            1 => (q, v, p),
            2 => (p, v, t),
            3 => (p, q, v),
            4 => (t, p, v),
            _ => (v, p, q),
        };
    }
}
