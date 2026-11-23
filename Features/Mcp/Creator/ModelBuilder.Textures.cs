namespace SparkyEdit.Mcp.Creator;

using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;

/// <summary>
/// Textures of the model builder: a part can carry <c>"texture": { "type": "wood", "colors": [...], "scale": 1, "rotation": 0, "seed": 1 }</c>.
/// Built-in types are drawn here in C# (seamless, fixed seed, so the same spec always gives the same picture); <c>"type": "image", "file": "poster1.png"</c>
/// loads a picture from ONE fixed folder (<see cref="ImageFolder"/>, no sub folders, no "..") so the AI never gets to read arbitrary files.
/// </summary>
internal sealed partial class ModelBuilder
{
    /// <summary>The only folder pictures for <c>"type": "image"</c> are read from.</summary>
    internal static string ImageFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SparkyEdit", "MCP Images");

    private const long MaxTextureBytes = 32L * 1024 * 1024;
    private const long WarnTextureBytes = 16L * 1024 * 1024;
    private const int MaxImageSide = 1024;

    internal static readonly string[] TextureTypes = ["wood", "stripes", "checker", "noise", "diamond", "bricks", "dots", "image"];

    private static readonly HashSet<string> TextureKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "type", "colors", "colours", "scale", "rotation", "seed", "file", "uvMode", "tile", "count", "comment",
    };

    /// <summary>What the AI asked for on one part. Same <see cref="Key"/> = same picture (shared in the .glb).</summary>
    private sealed class TextureSpec
    {
        public string Type = "noise";
        public List<Vector3> Colors = [];
        public Vector2 Scale = Vector2.One;
        public float Rotation;
        public int Seed = 1;
        public string? File;
        public bool World;
        public float Tile = 1f;
        public Vector2 Count;               // 0 = the type's own default
        public string Key = string.Empty;   // what makes the PICTURE (not how it is laid on the part)
    }

    /// <summary>A finished picture: straight RGBA, row 0 on top.</summary>
    private sealed class TextureImage
    {
        public required string Key { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required byte[] Rgba { get; init; }
        public required bool HasAlpha { get; init; }
        public int GltfIndex { get; set; } = -1;
    }

    private readonly Dictionary<string, TextureImage> _textureImages = [];
    private long _textureBytes;

    // ------------------------------------------------------------------ reading the spec

    /// <summary>null = "no texture" (also for the string "none" or JSON null, which switches an inherited texture off).</summary>
    private TextureSpec? ParseTexture(JToken token, string part)
    {
        if (token.Type == JTokenType.Null)
            return null;

        JObject o;
        if (token is JObject given)
        {
            o = given;
        }
        else if (Str(token) is { } word)
        {
            if (word.Trim().Equals("none", StringComparison.OrdinalIgnoreCase) || word.Trim().Length == 0)
                return null;
            o = new JObject { ["type"] = word };
        }
        else
        {
            throw new ModelSpecException($"Part '{part}': \"texture\" has to be an object like {{\"type\":\"wood\",\"colors\":[\"#8a5a33\",\"#6b3f20\"]}} (types: {string.Join(", ", TextureTypes)}).");
        }

        foreach (JProperty p in o.Properties())
        {
            if (!TextureKeys.Contains(p.Name) && _warnedKeys.Add("texture." + p.Name))
                _warnings.Add($"Part '{part}': texture field \"{p.Name}\" is not known and is ignored (fields: type, colors, scale, rotation, seed, file, uvMode, tile, count).");
        }

        string type = (Str(o["type"]) ?? "noise").Trim().ToLowerInvariant();
        if (!TextureTypes.Contains(type))
            throw new ModelSpecException($"Part '{part}': unknown texture type '{type}'. Types: {string.Join(", ", TextureTypes)}.");

        var spec = new TextureSpec { Type = type };

        JToken? colors = o["colors"] ?? o["colours"];
        if (colors is JArray list)
        {
            foreach (JToken c in list.Take(6))
            {
                Vector4 rgba = ParseColor(c, part);
                spec.Colors.Add(new Vector3(rgba.X, rgba.Y, rgba.Z));
            }
        }
        else if (colors != null && colors.Type != JTokenType.Null)
        {
            throw new ModelSpecException($"Part '{part}': texture \"colors\" has to be a list like [\"#8a5a33\", \"#6b3f20\"].");
        }

        _ctx = part;
        spec.Scale = Vec2(o["scale"], Vector2.One, "texture.scale");
        if (spec.Scale.X <= 0f || spec.Scale.Y <= 0f)
            throw new ModelSpecException($"Part '{part}': texture \"scale\" has to be above zero (it is how many times the picture repeats; 2 = twice as often).");
        spec.Rotation = Num(o["rotation"], 0f);
        spec.Seed = (int)MathF.Round(Num(o["seed"], 1f));
        spec.Count = Vec2(o["count"], Vector2.Zero, "texture.count");
        spec.Tile = MathF.Max(1e-4f, Num(o["tile"], 1f));
        string mode = (Str(o["uvMode"]) ?? "part").Trim().ToLowerInvariant();
        if (mode is not ("part" or "world"))
            throw new ModelSpecException($"Part '{part}': texture \"uvMode\" is \"part\" (the picture is laid over each part) or \"world\" (one picture tile is \"tile\" units wide everywhere, so planks keep their size across parts).");
        spec.World = mode == "world";

        if (type == "image")
        {
            string file = (Str(o["file"]) ?? string.Empty).Trim();
            if (file.Length == 0)
                throw new ModelSpecException($"Part '{part}': an image texture needs \"file\": \"name.png\" (a PNG or JPG in {ImageFolder}).");
            spec.File = file;
        }

        var key = new StringBuilder();
        key.Append(type).Append('|').Append(spec.Seed).Append('|').Append(spec.Count.X.ToString("0.###", CultureInfo.InvariantCulture)).Append(',').Append(spec.Count.Y.ToString("0.###", CultureInfo.InvariantCulture)).Append('|');
        foreach (Vector3 c in spec.Colors)
            key.Append(((int)MathF.Round(c.X * 255f)).ToString("X2", CultureInfo.InvariantCulture)).Append(((int)MathF.Round(c.Y * 255f)).ToString("X2", CultureInfo.InvariantCulture)).Append(((int)MathF.Round(c.Z * 255f)).ToString("X2", CultureInfo.InvariantCulture)).Append(',');
        key.Append('|').Append(spec.File?.ToLowerInvariant());
        spec.Key = key.ToString();
        return spec;
    }

    // ------------------------------------------------------------------ getting the picture

    private TextureImage ImageFor(TextureSpec spec, string part)
    {
        if (_textureImages.TryGetValue(spec.Key, out TextureImage? known))
            return known;

        TextureImage made = spec.Type == "image" ? LoadImage(spec, part) : Generate(spec);
        _textureBytes += (long)made.Width * made.Height * 4;
        if (_textureBytes > MaxTextureBytes)
            throw new ModelSpecException($"The textures of this model need more than {MaxTextureBytes / (1024 * 1024)} MB of memory. Use fewer different textures (parts with the same texture spec share one picture).");
        if (_textureBytes > WarnTextureBytes && _warnedKeys.Add("texture.memory"))
            _warnings.Add($"The textures use {_textureBytes / (1024 * 1024)} MB of memory; the limit is {MaxTextureBytes / (1024 * 1024)} MB.");

        _textureImages[spec.Key] = made;
        return made;
    }

    private TextureImage LoadImage(TextureSpec spec, string part)
    {
        string file = spec.File ?? string.Empty;
        if (file.Contains('/') || file.Contains('\\') || file.Contains("..", StringComparison.Ordinal) || file.Contains(':') || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ModelSpecException($"Part '{part}': texture file '{file}' is not allowed. Give only a file name (no folders, no ..); pictures are read from {ImageFolder} only.");

        string ext = Path.GetExtension(file).ToLowerInvariant();
        if (ext is not (".png" or ".jpg" or ".jpeg"))
            throw new ModelSpecException($"Part '{part}': texture file '{file}' has to be a .png, .jpg or .jpeg.");

        string folder = Path.GetFullPath(ImageFolder);
        string full = Path.GetFullPath(Path.Combine(folder, file));
        if (!full.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ModelSpecException($"Part '{part}': texture file '{file}' is outside {folder}.");

        if (!System.IO.File.Exists(full))
        {
            string available = Directory.Exists(folder)
                ? string.Join(", ", Directory.EnumerateFiles(folder).Select(f => Path.GetFileName(f)).Where(n => n != null && (n.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))).Take(30))
                : string.Empty;
            throw new ModelSpecException($"Part '{part}': there is no file '{file}' in {folder}. " + (available.Length > 0 ? "Files there: " + available + "." : "The folder is empty or does not exist: ask the user to put the picture there."));
        }

        byte[] encoded;
        try
        {
            encoded = System.IO.File.ReadAllBytes(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ModelSpecException($"Part '{part}': '{file}' could not be read: {ex.Message}");
        }

        using SkiaSharp.SKBitmap? bitmap = SkiaSharp.SKBitmap.Decode(encoded);
        if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
            throw new ModelSpecException($"Part '{part}': '{file}' is not a picture the editor can read.");

        int width = bitmap.Width, height = bitmap.Height;
        SkiaSharp.SKColor[] pixels = bitmap.Pixels;
        byte[] rgba = new byte[width * height * 4];
        bool alpha = false;
        for (int i = 0; i < pixels.Length && i * 4 + 3 < rgba.Length; i++)
        {
            rgba[i * 4] = pixels[i].Red;
            rgba[i * 4 + 1] = pixels[i].Green;
            rgba[i * 4 + 2] = pixels[i].Blue;
            rgba[i * 4 + 3] = pixels[i].Alpha;
            if (pixels[i].Alpha < 250)
                alpha = true;
        }

        while (width > MaxImageSide || height > MaxImageSide)
            rgba = Halve(rgba, width, height, out width, out height);

        return new TextureImage { Key = spec.Key, Width = width, Height = height, Rgba = rgba, HasAlpha = alpha };
    }

    private static byte[] Halve(byte[] source, int width, int height, out int newWidth, out int newHeight)
    {
        newWidth = Math.Max(1, width / 2);
        newHeight = Math.Max(1, height / 2);
        byte[] result = new byte[newWidth * newHeight * 4];
        for (int y = 0; y < newHeight; y++)
        {
            for (int x = 0; x < newWidth; x++)
            {
                for (int c = 0; c < 4; c++)
                {
                    int sum = 0;
                    for (int dy = 0; dy < 2; dy++)
                    {
                        int sy = Math.Min(height - 1, y * 2 + dy);
                        for (int dx = 0; dx < 2; dx++)
                        {
                            int sx = Math.Min(width - 1, x * 2 + dx);
                            sum += source[(sy * width + sx) * 4 + c];
                        }
                    }
                    result[(y * newWidth + x) * 4 + c] = (byte)(sum / 4);
                }
            }
        }
        return result;
    }

    // ------------------------------------------------------------------ the built-in pictures (all seamless: noise is periodic, counts are whole numbers)

    private static Vector3 DefaultColor(string type, int index) => (type, index) switch
    {
        ("wood", 0) => new Vector3(0.78f, 0.58f, 0.36f),
        ("wood", _) => new Vector3(0.54f, 0.35f, 0.19f),
        ("stripes", 0) => new Vector3(0.95f, 0.95f, 0.95f),
        ("stripes", _) => new Vector3(0.25f, 0.35f, 0.60f),
        ("checker", 0) => new Vector3(0.95f, 0.95f, 0.95f),
        ("checker", _) => new Vector3(0.15f, 0.15f, 0.18f),
        ("noise", 0) => new Vector3(0.75f, 0.75f, 0.75f),
        ("noise", _) => new Vector3(0.45f, 0.45f, 0.48f),
        ("diamond", 0) => new Vector3(0.55f, 0.20f, 0.20f),
        ("diamond", 1) => new Vector3(0.90f, 0.75f, 0.45f),
        ("diamond", _) => new Vector3(0.20f, 0.30f, 0.45f),
        ("bricks", 0) => new Vector3(0.62f, 0.30f, 0.22f),
        ("bricks", _) => new Vector3(0.80f, 0.78f, 0.72f),
        ("dots", 0) => new Vector3(0.95f, 0.90f, 0.85f),
        ("dots", _) => new Vector3(0.85f, 0.30f, 0.35f),
        _ => new Vector3(0.8f),
    };

    private static TextureImage Generate(TextureSpec spec)
    {
        string type = spec.Type;
        Vector3 c0 = spec.Colors.Count > 0 ? spec.Colors[0] : DefaultColor(type, 0);
        Vector3 c1 = spec.Colors.Count > 1 ? spec.Colors[1] : DefaultColor(type, 1);
        Vector3 c2 = spec.Colors.Count > 2 ? spec.Colors[2] : DefaultColor(type, 2);
        int size = type == "wood" ? 512 : 256;
        int seed = spec.Seed;
        int cx = spec.Count.X >= 1f ? (int)MathF.Round(spec.Count.X) : 0;
        int cy = spec.Count.Y >= 1f ? (int)MathF.Round(spec.Count.Y) : 0;

        byte[] rgba = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        {
            float v = (y + 0.5f) / size;
            for (int x = 0; x < size; x++)
            {
                float u = (x + 0.5f) / size;
                Vector3 c = type switch
                {
                    "wood" => WoodPixel(u, v, cy > 0 ? cy : 4, seed, c0, c1, size),
                    "stripes" => (int)MathF.Floor(u * (cx > 0 ? cx : 6) * 2f) % 2 == 0 ? c0 : c1,
                    "checker" => ((int)MathF.Floor(u * (cx > 0 ? cx : 8)) + (int)MathF.Floor(v * (cy > 0 ? cy : (cx > 0 ? cx : 8)))) % 2 == 0 ? c0 : c1,
                    "noise" => Vector3.Lerp(c0, c1, Fbm(u, v, 8, 8, 5, seed)) * (0.94f + 0.06f * Rand01(x, y, seed + 5)),
                    "diamond" => DiamondPixel(u, v, cx > 0 ? cx : 4, cy > 0 ? cy : (cx > 0 ? cx : 4), x, y, seed, c0, c1, c2),
                    "bricks" => BrickPixel(u, v, cx > 0 ? cx : 4, cy > 0 ? cy : 8, seed, c0, c1),
                    "dots" => DotPixel(u, v, cx > 0 ? cx : 6, cy > 0 ? cy : (cx > 0 ? cx : 6), c0, c1),
                    _ => c0,
                };
                int o = (y * size + x) * 4;
                rgba[o] = ToByte(c.X);
                rgba[o + 1] = ToByte(c.Y);
                rgba[o + 2] = ToByte(c.Z);
                rgba[o + 3] = 255;
            }
        }

        return new TextureImage { Key = spec.Key, Width = size, Height = size, Rgba = rgba, HasAlpha = false };
    }

    private static byte ToByte(float f) => (byte)Math.Clamp((int)MathF.Round(f * 255f), 0, 255);

    /// <summary>Planks laid along U: every plank has its own tone and grain, a dark gap between planks and one butt joint at a random place.</summary>
    private static Vector3 WoodPixel(float u, float v, int rows, int seed, Vector3 light, Vector3 dark, int size)
    {
        int row = Math.Clamp((int)MathF.Floor(v * rows), 0, rows - 1);
        float lv = v * rows - row;
        float joint = Rand01(row, 7, seed);
        int segment = u >= joint ? 1 : 0;
        int grainSeed = seed + row * 31 + segment * 17;

        float tone = Rand01(row, segment, seed + 3);
        Vector3 baseColor = Vector3.Lerp(light, dark, 0.15f + 0.55f * tone);

        float g = Fbm(u, lv, 3, 12, 3, grainSeed);                     // periodic along U: the picture tiles
        float rings = 0.5f + 0.5f * MathF.Sin((lv * 22f + g * 7f) * MathF.PI);
        float fine = Fbm(u, lv, 6, 96, 2, grainSeed + 9);
        float shade = 1f - 0.16f * rings - 0.10f * fine + 0.04f;
        Vector3 c = baseColor * shade;

        float gap = MathF.Min(lv, 1f - lv) * (size / (float)rows);   // distance to the plank edge in pixels
        if (gap < 2.0f)
            c *= 0.55f;
        float dj = MathF.Abs(u - joint);
        dj = MathF.Min(dj, 1f - dj) * size;
        if (dj < 1.5f)
            c *= 0.6f;
        return c;
    }

    private static Vector3 DiamondPixel(float u, float v, int nx, int ny, int px, int py, int seed, Vector3 bg, Vector3 body, Vector3 accent)
    {
        float fu = u * nx - MathF.Floor(u * nx) - 0.5f;
        float fv = v * ny - MathF.Floor(v * ny) - 0.5f;
        float d = (MathF.Abs(fu) + MathF.Abs(fv)) * 2f;           // 0 in the middle of a diamond, 1 at its tips
        Vector3 c = bg;
        if (d < 0.26f)
            c = accent;
        else if (d < 0.62f)
            c = body;
        else if (d < 0.74f)
            c = accent;
        return c * (0.92f + 0.08f * Rand01(px, py, seed + 11));    // a little fabric grain
    }

    private static Vector3 BrickPixel(float u, float v, int cols, int rows, int seed, Vector3 brick, Vector3 mortar)
    {
        int r = Math.Clamp((int)MathF.Floor(v * rows), 0, rows - 1);
        float lv = v * rows - r;
        float bu = u * cols + (r & 1) * 0.5f;
        int bi = (int)MathF.Floor(bu);
        float fu = bu - bi;
        if (fu < 0.04f || fu > 0.96f || lv < 0.10f || lv > 0.90f)
            return mortar;
        float tone = 0.82f + 0.30f * Rand01(Mod(bi, cols), r, seed);
        return brick * tone;
    }

    private static Vector3 DotPixel(float u, float v, int nx, int ny, Vector3 bg, Vector3 dot)
    {
        float fu = u * nx - MathF.Floor(u * nx) - 0.5f;
        float fv = v * ny - MathF.Floor(v * ny) - 0.5f;
        return fu * fu + fv * fv < 0.28f * 0.28f ? dot : bg;
    }

    // ------------------------------------------------------------------ noise (hash based, so the result never depends on the machine)

    private static int Mod(int a, int m) => ((a % m) + m) % m;

    private static uint HashU(int x, int y, int seed)
    {
        unchecked
        {
            uint h = (uint)(x * 374761393 + y * 668265263 + seed * 1442695041);
            h = (h ^ (h >> 13)) * 1274126177u;
            return h ^ (h >> 16);
        }
    }

    private static float Rand01(int x, int y, int seed) => (HashU(x, y, seed) & 0xFFFFFF) / (float)0x1000000;

    /// <summary>Value noise on a lattice that repeats every <paramref name="px"/> / <paramref name="py"/> cells, so a picture built from it tiles.</summary>
    private static float PeriodicNoise(float x, float y, int px, int py, int seed)
    {
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
        float fx = x - x0, fy = y - y0;
        float sx = fx * fx * (3f - 2f * fx), sy = fy * fy * (3f - 2f * fy);
        int xa = Mod(x0, px), xb = Mod(x0 + 1, px), ya = Mod(y0, py), yb = Mod(y0 + 1, py);
        float a = Rand01(xa, ya, seed), b = Rand01(xb, ya, seed), c = Rand01(xa, yb, seed), d = Rand01(xb, yb, seed);
        float top = a + (b - a) * sx, bottom = c + (d - c) * sx;
        return top + (bottom - top) * sy;
    }

    /// <summary>Fractal noise 0..1 over u, v in 0..1 that tiles (cells x, y at the first octave, every octave doubles them).</summary>
    private static float Fbm(float u, float v, int cellsX, int cellsY, int octaves, int seed)
    {
        float sum = 0f, amp = 0.5f, norm = 0f;
        for (int o = 0; o < octaves; o++)
        {
            int cx = Math.Max(1, cellsX << o), cy = Math.Max(1, cellsY << o);
            sum += amp * PeriodicNoise(u * cx, v * cy, cx, cy, seed + o * 101);
            norm += amp;
            amp *= 0.5f;
        }
        return norm > 0f ? sum / norm : 0f;
    }

    /// <summary>Smooth 3D value noise in -1..1 (not periodic): used by the "noise" deformation.</summary>
    private static float Noise3(float x, float y, float z, int seed)
    {
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y), z0 = (int)MathF.Floor(z);
        float fx = x - x0, fy = y - y0, fz = z - z0;
        float sx = fx * fx * (3f - 2f * fx), sy = fy * fy * (3f - 2f * fy), sz = fz * fz * (3f - 2f * fz);
        float Corner(int dx, int dy, int dz) => Rand01(x0 + dx, (y0 + dy) * 7919 + (z0 + dz) * 104729, seed);
        float x00 = Corner(0, 0, 0) + (Corner(1, 0, 0) - Corner(0, 0, 0)) * sx;
        float x10 = Corner(0, 1, 0) + (Corner(1, 1, 0) - Corner(0, 1, 0)) * sx;
        float x01 = Corner(0, 0, 1) + (Corner(1, 0, 1) - Corner(0, 0, 1)) * sx;
        float x11 = Corner(0, 1, 1) + (Corner(1, 1, 1) - Corner(0, 1, 1)) * sx;
        float y0v = x00 + (x10 - x00) * sy, y1v = x01 + (x11 - x01) * sy;
        return (y0v + (y1v - y0v) * sz) * 2f - 1f;
    }
}
