namespace SparkyEdit.Mcp.Creator;

using Newtonsoft.Json.Linq;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

/// <summary>A finished picture: straight pixels in <see cref="Bitmap"/> (premultiplied BGRA inside Skia), what the AI should know about it, and a PNG encoder.</summary>
internal sealed class BuiltImage : IDisposable
{
    public required SKBitmap Bitmap { get; init; }
    public required string Name { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public int Layers { get; init; }
    public bool Transparent { get; init; }
    public List<string> Warnings { get; } = [];

    public byte[] EncodePng()
    {
        using SKImage image = SKImage.FromBitmap(Bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>The picture on a light / dark checker board (so transparent parts can be seen), as a PNG.</summary>
    public byte[] EncodePreviewPng(bool checker)
    {
        if (!checker)
            return EncodePng();
        using var surface = SKSurface.Create(new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        SKCanvas canvas = surface.Canvas;
        int cell = Math.Max(6, Math.Min(Width, Height) / 32);
        using var light = new SKPaint { Color = new SKColor(0xC8, 0xC8, 0xC8), Style = SKPaintStyle.Fill };
        using var dark = new SKPaint { Color = new SKColor(0x9C, 0x9C, 0x9C), Style = SKPaintStyle.Fill };
        for (int y = 0; y * cell < Height; y++)
        {
            for (int x = 0; x * cell < Width; x++)
                canvas.DrawRect(new SKRect(x * cell, y * cell, (x + 1) * cell, (y + 1) * cell), ((x + y) & 1) == 0 ? light : dark);
        }
        canvas.DrawBitmap(Bitmap, 0, 0);
        using SKImage image = surface.Snapshot();
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    public void Dispose() => Bitmap.Dispose();
}

/// <summary>
/// The 2D picture maker of the MCP: a JSON description (canvas, background, layers of shapes, text, pictures and groups, with gradients, strokes, shadows, glow, blur, blend modes,
/// reusable "defs" and "repeat") is drawn by SkiaSharp into a transparent-capable PNG. Same description = same picture, so the AI can iterate: describe, look, fix, repeat.
/// <para>Coordinates are PIXELS of the picture, x right and y DOWN, (0,0) = top left. Shapes sit with their CENTRE at x / y (default: the middle of the picture); polygon / path / line
/// points are absolute pixels (moved by x / y when given). Rotation is degrees clockwise. Colours: "#RGB", "#RRGGBB", "#RRGGBBAA", "rgba(r,g,b,a)", a few names, "transparent".</para>
/// </summary>
internal static class ImageBuilder
{
    public const int MaxSide = 4096;
    private const long MaxPixels = 4096L * 4096L;
    private const int MaxLayers = 3000;
    private const int MaxDepth = 8;

    internal static string ImageFolder => ModelBuilder.ImageFolder;

    public static readonly string[] ShapeTypes = ["rect", "ellipse", "circle", "line", "polygon", "star", "ring", "arc", "path", "polyline", "heart", "arrow", "text", "image", "group"];

    private static readonly HashSet<string> Keys = new(StringComparer.OrdinalIgnoreCase)
    {
        "type", "use", "name", "comment", "visible", "x", "y", "w", "h", "width", "height", "size", "r", "rx", "ry", "corner", "rotation", "scale", "opacity", "blend", "blur",
        "fill", "color", "stroke", "strokeWidth", "strokeColor", "dash", "cap", "join", "shadow", "glow", "origin",
        "x1", "y1", "x2", "y2", "points", "closed", "smooth", "d", "sides", "inner", "innerRatio", "thickness", "start", "sweep", "pie", "head",
        "text", "font", "bold", "italic", "weight", "align", "valign", "lineHeight", "letterSpacing", "maxWidth",
        "file", "fit", "children", "repeat", "clip", "tint",
    };

    private static readonly HashSet<string> TopKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "name", "width", "height", "background", "layers", "defs", "comment", "size",
    };

    // ------------------------------------------------------------------ entry

    /// <summary>Draws the description. <paramref name="scale"/> below 1 draws a smaller copy (previews of big pictures).</summary>
    public static BuiltImage Build(JObject spec, float scale = 1f)
    {
        var ctx = new Ctx();
        foreach (JProperty p in spec.Properties())
        {
            if (!TopKeys.Contains(p.Name))
                ctx.Warnings.Add($"Unknown top level setting \"{p.Name}\" ignored. Known: {string.Join(", ", TopKeys.Where(k => k != "comment"))}.");
        }

        int w = 1024, h = 1024;
        if (spec["size"] is JArray { Count: 2 } sz && IsNum(sz[0]) && IsNum(sz[1]))
        {
            w = (int)Math.Round((double)sz[0]);
            h = (int)Math.Round((double)sz[1]);
        }
        if (Number(spec["width"]) is { } sw)
            w = (int)Math.Round(sw);
        if (Number(spec["height"]) is { } sh)
            h = (int)Math.Round(sh);
        if (w < 8 || h < 8 || w > MaxSide || h > MaxSide)
            throw new ModelSpecException($"width and height have to be between 8 and {MaxSide} pixels (got {w} x {h}).");
        if ((long)w * h > MaxPixels)
            throw new ModelSpecException($"The picture has too many pixels ({w} x {h}). At most {MaxPixels / 1_000_000} million.");

        ctx.W = w;
        ctx.H = h;
        scale = Math.Clamp(scale, 0.05f, 1f);
        int pw = Math.Max(8, (int)Math.Round(w * scale)), ph = Math.Max(8, (int)Math.Round(h * scale));

        if (spec["defs"] is JObject defs)
        {
            foreach (JProperty d in defs.Properties())
            {
                if (d.Value is JObject o)
                    ctx.Defs[d.Name] = o;
                else
                    ctx.Warnings.Add($"defs.{d.Name} has to be a layer object; ignored.");
            }
        }

        var bitmap = new SKBitmap(new SKImageInfo(pw, ph, SKColorType.Rgba8888, SKAlphaType.Premul));
        try
        {
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.Transparent);
            canvas.Scale(pw / (float)w, ph / (float)h);

            bool transparent = true;
            JToken? bg = spec["background"];
            if (bg != null && bg.Type != JTokenType.Null)
            {
                using var paint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
                var rect = new SKRect(0, 0, w, h);
                if (ApplyFill(paint, bg, rect, ctx, "background"))
                {
                    canvas.DrawRect(rect, paint);
                    transparent = IsClear(bg);
                }
            }

            JToken? layers = spec["layers"];
            if (layers is JArray arr)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is JObject layer)
                        DrawLayer(canvas, layer, ctx, $"layer {i}", 0);
                    else
                        ctx.Warnings.Add($"layer {i} is not an object; ignored.");
                }
            }
            else if (layers != null)
            {
                throw new ModelSpecException("\"layers\" has to be a list of layer objects.");
            }
            if (ctx.Count == 0)
                ctx.Warnings.Add("The picture has no layers.");

            string name = spec["name"]?.Type == JTokenType.String ? (string)spec["name"]! : "AI image";
            var built = new BuiltImage { Bitmap = bitmap, Name = name, Width = pw, Height = ph, Layers = ctx.Count, Transparent = transparent };
            built.Warnings.AddRange(ctx.Warnings.Distinct().Take(30));
            return built;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
        finally
        {
            foreach (SKBitmap? picture in ctx.Pictures.Values)
                picture?.Dispose();
        }
    }

    private static bool IsClear(JToken bg) => bg.Type == JTokenType.String && TryColor(bg, out SKColor c) && c.Alpha < 255;

    private sealed class Ctx
    {
        public int W, H;
        public int Count;
        public readonly Dictionary<string, JObject> Defs = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Warnings = [];
        public readonly Dictionary<string, SKBitmap?> Pictures = new(StringComparer.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ small readers

    private static bool IsNum(JToken? t) => t is { Type: JTokenType.Integer or JTokenType.Float };

    private static double? Number(JToken? t)
    {
        if (t == null)
            return null;
        if (IsNum(t))
            return (double)t;
        if (t.Type == JTokenType.String && double.TryParse((string?)t, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
            return d;
        return null;
    }

    private static float F(JObject o, string key, float fallback) => Number(o[key]) is { } d ? (float)d : fallback;

    private static string? S(JObject o, string key) => o[key]?.Type == JTokenType.String ? (string?)o[key] : null;

    private static bool B(JObject o, string key, bool fallback)
    {
        JToken? t = o[key];
        if (t?.Type == JTokenType.Boolean)
            return (bool)t;
        if (t?.Type == JTokenType.String && bool.TryParse((string?)t, out bool b))
            return b;
        return fallback;
    }

    private static (float X, float Y) Pair(JToken? t, float fx, float fy)
    {
        if (t is JArray { Count: >= 2 } a && IsNum(a[0]) && IsNum(a[1]))
            return ((float)a[0], (float)a[1]);
        if (IsNum(t))
            return ((float)t!, (float)t!);
        return (fx, fy);
    }

    // ------------------------------------------------------------------ colours

    private static readonly Dictionary<string, SKColor> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["transparent"] = SKColors.Transparent, ["black"] = SKColors.Black, ["white"] = SKColors.White, ["red"] = new SKColor(0xE5, 0x39, 0x35),
        ["green"] = new SKColor(0x43, 0xA0, 0x47), ["blue"] = new SKColor(0x1E, 0x88, 0xE5), ["yellow"] = new SKColor(0xFD, 0xD8, 0x35), ["orange"] = new SKColor(0xFB, 0x8C, 0x00),
        ["purple"] = new SKColor(0x8E, 0x24, 0xAA), ["pink"] = new SKColor(0xEC, 0x40, 0x7A), ["gray"] = new SKColor(0x9E, 0x9E, 0x9E), ["grey"] = new SKColor(0x9E, 0x9E, 0x9E),
        ["brown"] = new SKColor(0x6D, 0x4C, 0x41), ["cyan"] = new SKColor(0x00, 0xBC, 0xD4), ["teal"] = new SKColor(0x00, 0x89, 0x7B), ["gold"] = new SKColor(0xFF, 0xC1, 0x07),
        ["navy"] = new SKColor(0x1A, 0x23, 0x7E), ["lime"] = new SKColor(0xC0, 0xCA, 0x33),
    };

    /// <summary>"#RGB", "#RGBA", "#RRGGBB", "#RRGGBBAA" (CSS order: alpha LAST), "rgb(...)", "rgba(r,g,b,a)" (a 0..1), a name, or [r,g,b(,a)] with 0..255.</summary>
    private static bool TryColor(JToken? t, out SKColor color)
    {
        color = SKColors.Transparent;
        if (t == null)
            return false;
        if (t is JArray { Count: >= 3 } arr && arr.All(IsNum))
        {
            byte c(int i) => (byte)Math.Clamp((int)Math.Round((double)arr[i]), 0, 255);
            color = new SKColor(c(0), c(1), c(2), arr.Count > 3 ? c(3) : (byte)255);
            return true;
        }
        if (t.Type != JTokenType.String)
            return false;
        string s = ((string)t!).Trim();
        if (Named.TryGetValue(s, out color))
            return true;
        if (s.StartsWith('#'))
        {
            string hex = s[1..];
            if (hex.Length is 3 or 4)
                hex = string.Concat(hex.Select(ch => new string(ch, 2)));
            if (hex.Length is 6 or 8 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v))
            {
                byte a = 255;
                if (hex.Length == 8)
                {
                    a = (byte)(v & 0xFF);
                    v >>= 8;
                }
                color = new SKColor((byte)((v >> 16) & 0xFF), (byte)((v >> 8) & 0xFF), (byte)(v & 0xFF), a);
                return true;
            }
            return false;
        }
        int open = s.IndexOf('(');
        if (open > 0 && s.EndsWith(')') && s[..open].Trim().ToLowerInvariant() is "rgb" or "rgba")
        {
            string[] parts = s[(open + 1)..^1].Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length is 3 or 4 && parts.Take(3).All(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out _)))
            {
                byte c(int i) => (byte)Math.Clamp((int)Math.Round(double.Parse(parts[i], CultureInfo.InvariantCulture)), 0, 255);
                double a = parts.Length == 4 && double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double av) ? av : 1.0;
                color = new SKColor(c(0), c(1), c(2), (byte)Math.Clamp((int)Math.Round(a * 255), 0, 255));
                return true;
            }
        }
        return false;
    }

    private static SKColor Color(JToken? t, SKColor fallback, Ctx ctx, string where)
    {
        if (t == null || t.Type == JTokenType.Null)
            return fallback;
        if (TryColor(t, out SKColor c))
            return c;
        ctx.Warnings.Add($"{where}: the colour {t.ToString(Newtonsoft.Json.Formatting.None)} is not understood (use \"#RRGGBB\", \"#RRGGBBAA\", \"rgba(r,g,b,a)\" or a basic name).");
        return fallback;
    }

    private static SKColor WithAlpha(SKColor c, float opacity) => c.WithAlpha((byte)Math.Clamp((int)Math.Round(c.Alpha * opacity), 0, 255));

    // ------------------------------------------------------------------ fills

    /// <summary>
    /// Sets the paint's colour or shader from a fill description: a colour, or { "type": "linear" | "radial" | "sweep" | "stripes" | "dots" | "checker" | "grid", ... }.
    /// Gradients are measured on the layer's own box, so the same fill works at any size. Returns false for "none".
    /// </summary>
    private static bool ApplyFill(SKPaint paint, JToken? fill, SKRect box, Ctx ctx, string where)
    {
        if (fill == null || fill.Type == JTokenType.Null)
            return false;
        if (fill is JObject o)
        {
            string type = (S(o, "type") ?? "linear").ToLowerInvariant();
            float bw = Math.Max(1f, box.Width), bh = Math.Max(1f, box.Height);
            switch (type)
            {
                case "none":
                    return false;
                case "linear":
                {
                    (SKColor[] colors, float[] pos) = Stops(o, ctx, where);
                    float angle = F(o, "angle", 90f) * MathF.PI / 180f;
                    float dx = MathF.Cos(angle), dy = MathF.Sin(angle);
                    float len = MathF.Abs(bw * dx) + MathF.Abs(bh * dy);
                    var c = new SKPoint(box.MidX, box.MidY);
                    paint.Shader = SKShader.CreateLinearGradient(new SKPoint(c.X - dx * len / 2, c.Y - dy * len / 2), new SKPoint(c.X + dx * len / 2, c.Y + dy * len / 2), colors, pos, SKShaderTileMode.Clamp);
                    return true;
                }
                case "radial":
                {
                    (SKColor[] colors, float[] pos) = Stops(o, ctx, where);
                    (float cx, float cy) = Pair(o["center"], 0.5f, 0.5f);
                    float radius = Math.Max(0.5f, F(o, "radius", 0.5f) * Math.Max(bw, bh));
                    paint.Shader = SKShader.CreateRadialGradient(new SKPoint(box.Left + cx * bw, box.Top + cy * bh), radius, colors, pos, SKShaderTileMode.Clamp);
                    return true;
                }
                case "sweep":
                {
                    (SKColor[] colors, float[] pos) = Stops(o, ctx, where);
                    (float cx, float cy) = Pair(o["center"], 0.5f, 0.5f);
                    paint.Shader = SKShader.CreateSweepGradient(new SKPoint(box.Left + cx * bw, box.Top + cy * bh), colors, pos);
                    return true;
                }
                case "stripes":
                case "dots":
                case "checker":
                case "grid":
                    return ApplyPattern(paint, o, type, ctx, where);
                default:
                    ctx.Warnings.Add($"{where}: unknown fill type \"{type}\" (linear, radial, sweep, stripes, dots, checker, grid, none).");
                    return false;
            }
        }
        if (fill.Type == JTokenType.String && string.Equals((string?)fill, "none", StringComparison.OrdinalIgnoreCase))
            return false;
        paint.Color = Color(fill, SKColors.Magenta, ctx, where);
        return true;
    }

    private static (SKColor[] Colors, float[] Pos) Stops(JObject o, Ctx ctx, string where)
    {
        var colors = new List<SKColor>();
        var pos = new List<float>();
        JToken? list = o["stops"] ?? o["colors"] ?? o["colours"];
        if (list is JArray arr)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i] is JArray { Count: 2 } pair && IsNum(pair[0]))
                {
                    pos.Add(Math.Clamp((float)pair[0], 0f, 1f));
                    colors.Add(Color(pair[1], SKColors.Magenta, ctx, where));
                }
                else if (arr[i] is JObject so && Number(so["at"] ?? so["pos"] ?? so["offset"]) is { } at)
                {
                    pos.Add(Math.Clamp((float)at, 0f, 1f));
                    colors.Add(Color(so["color"], SKColors.Magenta, ctx, where));
                }
                else
                {
                    pos.Add(-1f);
                    colors.Add(Color(arr[i], SKColors.Magenta, ctx, where));
                }
            }
        }
        if (colors.Count == 0)
        {
            ctx.Warnings.Add($"{where}: a gradient needs \"colors\": [\"#fff\", \"#000\"] or \"stops\": [[0, \"#fff\"], [1, \"#000\"]].");
            colors.AddRange([SKColors.White, SKColors.Black]);
            pos.AddRange([0f, 1f]);
        }
        if (colors.Count == 1)
        {
            colors.Add(colors[0]);
            pos.Add(-1f);
        }
        // evenly spaced where no position was given; positions must not go backwards
        int n = colors.Count;
        for (int i = 0; i < n; i++)
        {
            if (pos[i] < 0)
                pos[i] = i / (float)(n - 1);
            if (i > 0 && pos[i] < pos[i - 1])
                pos[i] = pos[i - 1];
        }
        return (colors.ToArray(), pos.ToArray());
    }

    private static bool ApplyPattern(SKPaint paint, JObject o, string type, Ctx ctx, string where)
    {
        SKColor a = Color(o["color"] ?? o["color1"], new SKColor(0x30, 0x30, 0x30), ctx, where);
        SKColor b = Color(o["color2"] ?? o["background"], SKColors.Transparent, ctx, where);
        float size = Math.Clamp(F(o, "size", 16f), 2f, 400f);
        float angle = F(o, "angle", type == "stripes" ? 45f : 0f);
        int cell = Math.Max(2, (int)Math.Round(size * 2));
        int tile = cell;
        using var bmp = new SKBitmap(new SKImageInfo(tile, tile, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var cv = new SKCanvas(bmp))
        {
            cv.Clear(b);
            using var p = new SKPaint { IsAntialias = true, Color = a, Style = SKPaintStyle.Fill };
            switch (type)
            {
                case "stripes":
                    cv.DrawRect(new SKRect(0, 0, tile, tile / 2f), p);
                    break;
                case "checker":
                    cv.DrawRect(new SKRect(0, 0, tile / 2f, tile / 2f), p);
                    cv.DrawRect(new SKRect(tile / 2f, tile / 2f, tile, tile), p);
                    break;
                case "dots":
                    cv.DrawCircle(tile / 2f, tile / 2f, tile * 0.25f * Math.Clamp(F(o, "dot", 1f), 0.1f, 1.9f), p);
                    break;
                default: // grid
                    float line = Math.Max(1f, tile * 0.08f * Math.Clamp(F(o, "line", 1f), 0.2f, 6f));
                    cv.DrawRect(new SKRect(0, 0, tile, line), p);
                    cv.DrawRect(new SKRect(0, 0, line, tile), p);
                    break;
            }
        }
        paint.Shader = SKShader.CreateBitmap(bmp.Copy(), SKShaderTileMode.Repeat, SKShaderTileMode.Repeat, SKMatrix.CreateRotationDegrees(angle));
        return true;
    }

    // ------------------------------------------------------------------ layers

    private static readonly Dictionary<string, SKBlendMode> Blends = new(StringComparer.OrdinalIgnoreCase)
    {
        ["normal"] = SKBlendMode.SrcOver, ["multiply"] = SKBlendMode.Multiply, ["screen"] = SKBlendMode.Screen, ["overlay"] = SKBlendMode.Overlay, ["add"] = SKBlendMode.Plus,
        ["plus"] = SKBlendMode.Plus, ["darken"] = SKBlendMode.Darken, ["lighten"] = SKBlendMode.Lighten, ["softlight"] = SKBlendMode.SoftLight, ["hardlight"] = SKBlendMode.HardLight,
        ["colordodge"] = SKBlendMode.ColorDodge, ["colorburn"] = SKBlendMode.ColorBurn, ["difference"] = SKBlendMode.Difference, ["exclusion"] = SKBlendMode.Exclusion,
        ["erase"] = SKBlendMode.DstOut, ["mask"] = SKBlendMode.DstIn,
    };

    /// <summary>"use": "name" takes a layer from "defs" and lets the layer's own settings win.</summary>
    private static JObject Resolve(JObject layer, Ctx ctx, string where, int depth)
    {
        if (S(layer, "use") is not { } use)
            return layer;
        if (depth > MaxDepth || !ctx.Defs.TryGetValue(use, out JObject? def))
        {
            ctx.Warnings.Add(depth > MaxDepth ? $"{where}: \"use\" nests too deep." : $"{where}: there is no def called \"{use}\" (defs: {string.Join(", ", ctx.Defs.Keys.Take(20))}).");
            return layer;
        }
        var merged = (JObject)def.DeepClone();
        foreach (JProperty p in layer.Properties())
        {
            if (p.Name != "use")
                merged[p.Name] = p.Value.DeepClone();
        }
        return Resolve(merged, ctx, where, depth + 1);
    }

    private static void DrawLayer(SKCanvas canvas, JObject raw, Ctx ctx, string where, int depth)
    {
        if (depth > MaxDepth)
        {
            ctx.Warnings.Add($"{where}: groups nest too deep (at most {MaxDepth}).");
            return;
        }
        JObject layer = Resolve(raw, ctx, where, 0);
        if (!B(layer, "visible", true))
            return;

        string label = S(layer, "name") is { Length: > 0 } nm ? $"{where} \"{nm}\"" : where;
        string type = (S(layer, "type") ?? string.Empty).ToLowerInvariant();
        if (type.Length == 0)
        {
            ctx.Warnings.Add($"{label}: no \"type\". Types: {string.Join(", ", ShapeTypes)}.");
            return;
        }
        if (Array.IndexOf(ShapeTypes, type) < 0)
        {
            ctx.Warnings.Add($"{label}: unknown type \"{type}\". Types: {string.Join(", ", ShapeTypes)}.");
            return;
        }
        foreach (JProperty p in layer.Properties())
        {
            if (!Keys.Contains(p.Name))
                ctx.Warnings.Add($"{label} ({type}): unknown setting \"{p.Name}\" ignored.");
        }

        // repeat: the same layer several times, each step moved / turned / scaled from the one before
        if (layer["repeat"] is JObject repeat)
        {
            DrawRepeated(canvas, layer, repeat, ctx, label, depth);
            return;
        }

        DrawOne(canvas, layer, type, ctx, label, depth, 0f, 0f, 0f, 1f, 1f);
    }

    private static void DrawRepeated(SKCanvas canvas, JObject layer, JObject rep, Ctx ctx, string label, int depth)
    {
        int cols = Math.Clamp((int)F(rep, "cols", 0), 0, 200), rows = Math.Clamp((int)F(rep, "rows", 1), 1, 200);
        int count = cols > 0 ? cols * rows : Math.Clamp((int)F(rep, "count", 1), 1, 1000);
        if (F(rep, "count", 1) > 1000)
            ctx.Warnings.Add($"{label}: repeat count limited to 1000.");
        float dx = F(rep, "dx", 0), dy = F(rep, "dy", 0), turn = F(rep, "rotate", 0), grow = F(rep, "scale", 1f), fade = F(rep, "opacity", 1f);
        float radius = F(rep, "radius", 0), start = F(rep, "start", 0), arc = F(rep, "arc", 360f);
        bool face = B(rep, "face", true);
        var clone = (JObject)layer.DeepClone();
        clone.Remove("repeat");

        float s = 1f, o = 1f;
        for (int i = 0; i < count; i++)
        {
            float ox = 0, oy = 0, rot = 0;
            if (radius > 0)
            {
                float step = arc >= 360f ? arc / count : arc / Math.Max(1, count - 1);
                float a = start + i * step;                                   // 0 = straight up, clockwise
                float rad = a * MathF.PI / 180f;
                ox = MathF.Sin(rad) * radius;
                oy = -MathF.Cos(rad) * radius;
                rot = face ? a : 0f;
            }
            else if (cols > 0)
            {
                ox = (i % cols) * dx;
                oy = (i / cols) * (rep["dy"] != null ? dy : dx);
            }
            else
            {
                ox = dx * i;
                oy = dy * i;
            }
            rot += turn * i;
            DrawOne(canvas, clone, ((S(clone, "type") ?? "group")).ToLowerInvariant(), ctx, label + $" #{i}", depth, ox, oy, rot, s, o);
            s *= grow;
            o *= fade;
        }
    }

    private static void DrawOne(SKCanvas canvas, JObject layer, string type, Ctx ctx, string label, int depth, float offX, float offY, float offRot, float repScale, float repOpacity)
    {
        if (++ctx.Count > MaxLayers)
        {
            if (ctx.Count == MaxLayers + 1)
                ctx.Warnings.Add($"More than {MaxLayers} layers: the rest is not drawn.");
            return;
        }

        float opacity = Math.Clamp(F(layer, "opacity", 1f) * repOpacity, 0f, 1f);
        if (layer["opacity"] != null && F(layer, "opacity", 1f) > 1f)
            opacity = Math.Clamp(F(layer, "opacity", 1f) / 100f * repOpacity, 0f, 1f);          // "opacity": 50 means 50 percent
        float blur = Math.Max(0f, F(layer, "blur", 0f));
        SKBlendMode blend = SKBlendMode.SrcOver;
        if (S(layer, "blend") is { } bm && !Blends.TryGetValue(bm, out blend))
        {
            ctx.Warnings.Add($"{label}: unknown blend \"{bm}\" (normal, multiply, screen, overlay, add, darken, lighten, softlight, hardlight, colordodge, colorburn, difference, exclusion, erase).");
            blend = SKBlendMode.SrcOver;
        }

        SKImageFilter? filter = null;
        if (blur > 0)
            filter = SKImageFilter.CreateBlur(blur / 2f, blur / 2f);
        List<JObject> shadows = Shadows(layer["shadow"]);
        if (layer["glow"] is JObject glow)
        {
            var g = (JObject)glow.DeepClone();
            g["x"] = 0;
            g["y"] = 0;
            if (g["color"] == null)
                g["color"] = "#FFFFFF99";
            if (g["blur"] == null)
                g["blur"] = 24;
            for (int i = 0, n = Math.Clamp((int)F(glow, "strength", 1f), 1, 4); i < n; i++)
                shadows.Add(g);
        }
        foreach (JObject sh in shadows)
        {
            SKColor c = Color(sh["color"], new SKColor(0, 0, 0, 100), ctx, label + " shadow");
            float sigma = Math.Max(0f, F(sh, "blur", 12f)) / 2f;
            filter = SKImageFilter.CreateDropShadow(F(sh, "x", 0f), F(sh, "y", 6f), sigma, sigma, c, filter);
        }

        bool needsLayer = opacity < 0.999f || filter != null || blend != SKBlendMode.SrcOver;
        int saved = canvas.Save();
        SKPaint? layerPaint = null;
        try
        {
            if (needsLayer)
            {
                layerPaint = new SKPaint { Color = new SKColor(255, 255, 255, (byte)Math.Round(opacity * 255)), BlendMode = blend, ImageFilter = filter };
                canvas.SaveLayer(layerPaint);
            }

            bool primitive = type is "rect" or "ellipse" or "circle" or "ring" or "arc" or "heart" or "arrow" or "star" or "text" or "image" or "group" || (type == "polygon" && layer["points"] == null);
            float x = F(layer, "x", primitive ? ctx.W / 2f : 0f) + offX;
            float y = F(layer, "y", primitive ? ctx.H / 2f : 0f) + offY;
            (float sx, float sy) = Pair(layer["scale"], 1f, 1f);
            canvas.Translate(x, y);
            float rotation = F(layer, "rotation", 0f) + offRot;
            if (rotation != 0f)
                canvas.RotateDegrees(rotation);
            if (sx * repScale != 1f || sy * repScale != 1f)
                canvas.Scale(sx * repScale, sy * repScale);

            switch (type)
            {
                case "group":
                    if (layer["children"] is JArray kids)
                    {
                        for (int i = 0; i < kids.Count; i++)
                        {
                            if (kids[i] is JObject k)
                                DrawLayer(canvas, k, ctx, $"{label} > child {i}", depth + 1);
                        }
                    }
                    else
                    {
                        ctx.Warnings.Add($"{label}: a group needs \"children\": [ ... ].");
                    }
                    break;
                case "text":
                    DrawText(canvas, layer, ctx, label);
                    break;
                case "image":
                    DrawPicture(canvas, layer, ctx, label);
                    break;
                default:
                    DrawShape(canvas, layer, type, ctx, label);
                    break;
            }
        }
        finally
        {
            canvas.RestoreToCount(saved);
            layerPaint?.Dispose();
            filter?.Dispose();
        }
    }

    private static List<JObject> Shadows(JToken? t) => t switch
    {
        JObject o => [o],
        JArray a => a.OfType<JObject>().ToList(),
        _ => [],
    };

    // ------------------------------------------------------------------ shapes

    private static void DrawShape(SKCanvas canvas, JObject layer, string type, Ctx ctx, string label)
    {
        using SKPath? path = BuildPath(layer, type, ctx, label, out bool openPath);
        if (path == null)
            return;
        SKRect box = path.Bounds;

        float corner = Math.Max(0f, F(layer, "corner", 0f));
        SKPathEffect? round = corner > 0 && type is "polygon" or "star" or "path" or "polyline" or "arrow" ? SKPathEffect.CreateCorner(corner) : null;

        // open shapes (line, polyline, plain arc) are strokes: "color" is the stroke colour unless a "stroke" is given
        JToken? fill = layer["fill"] ?? (openPath ? null : layer["color"]);
        JToken? stroke = layer["stroke"];
        float strokeWidth = F(layer, "strokeWidth", stroke is JObject so ? F(so, "width", type == "line" ? F(layer, "width", 4f) : 4f) : (type == "line" ? F(layer, "width", 4f) : 4f));
        bool hasStroke = stroke != null && stroke.Type != JTokenType.Null && !(stroke.Type == JTokenType.String && string.Equals((string?)stroke, "none", StringComparison.OrdinalIgnoreCase));
        if (openPath && !hasStroke)
        {
            stroke = layer["color"] ?? "#FFFFFF";
            hasStroke = true;
        }
        else if (fill == null && !hasStroke)
        {
            fill = "#9AA0A6";
        }
        if (type is "line" || (type == "arc" && openPath))
            fill = null;

        if (fill != null)
        {
            using var paint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, PathEffect = round };
            if (ApplyFill(paint, fill, box, ctx, label + " fill"))
                canvas.DrawPath(path, paint);
        }

        if (hasStroke)
        {
            using var paint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = Math.Max(0.1f, strokeWidth),
                StrokeCap = type is "line" or "polyline" or "arc" ? SKStrokeCap.Round : SKStrokeCap.Butt,
                StrokeJoin = SKStrokeJoin.Round,
            };
            JToken? colorToken = stroke is JObject sobj ? (sobj["color"] ?? sobj["fill"]) : stroke;
            if (stroke is JObject s2)
            {
                paint.StrokeCap = (S(s2, "cap") ?? string.Empty).ToLowerInvariant() switch { "round" => SKStrokeCap.Round, "square" => SKStrokeCap.Square, "butt" => SKStrokeCap.Butt, _ => paint.StrokeCap };
                paint.StrokeJoin = (S(s2, "join") ?? string.Empty).ToLowerInvariant() switch { "miter" => SKStrokeJoin.Miter, "bevel" => SKStrokeJoin.Bevel, _ => SKStrokeJoin.Round };
            }
            if (S(layer, "cap") is { } capName)
                paint.StrokeCap = capName.ToLowerInvariant() switch { "round" => SKStrokeCap.Round, "square" => SKStrokeCap.Square, _ => SKStrokeCap.Butt };
            if (S(layer, "join") is { } joinName)
                paint.StrokeJoin = joinName.ToLowerInvariant() switch { "miter" => SKStrokeJoin.Miter, "bevel" => SKStrokeJoin.Bevel, _ => SKStrokeJoin.Round };

            SKPathEffect? dash = null;
            JToken? dashToken = layer["dash"] ?? (stroke as JObject)?["dash"];
            if (dashToken is JArray { Count: >= 2 } d && d.All(IsNum))
            {
                float[] on = d.Select(v => Math.Max(0.1f, (float)v)).ToArray();
                if (on.Length % 2 == 1)
                    on = on.Concat(on).ToArray();
                dash = SKPathEffect.CreateDash(on, 0f);
            }
            paint.PathEffect = dash != null && round != null ? SKPathEffect.CreateCompose(dash, round) : dash ?? round;

            colorToken ??= layer["strokeColor"] ?? "#FFFFFF";
            if (ApplyFill(paint, colorToken, box, ctx, label + " stroke"))
                canvas.DrawPath(path, paint);
            dash?.Dispose();
        }
        round?.Dispose();
    }

    private static SKPath? BuildPath(JObject layer, string type, Ctx ctx, string label, out bool open)
    {
        open = false;
        var path = new SKPath();
        float size = F(layer, "size", 0f);
        float w = F(layer, "w", F(layer, "width", size));
        float h = F(layer, "h", F(layer, "height", size));
        float r = F(layer, "r", 0f);

        switch (type)
        {
            case "rect":
            {
                if (w <= 0 || h <= 0)
                {
                    ctx.Warnings.Add($"{label}: a rect needs w and h (or size) above 0.");
                    path.Dispose();
                    return null;
                }
                var rect = new SKRect(-w / 2, -h / 2, w / 2, h / 2);
                float c = Math.Clamp(F(layer, "corner", 0f), 0f, Math.Min(w, h) / 2f);
                if (c > 0)
                    path.AddRoundRect(rect, c, c);
                else
                    path.AddRect(rect);
                return path;
            }
            case "ellipse":
            case "circle":
            {
                float rx = F(layer, "rx", r > 0 ? r : w / 2f), ry = F(layer, "ry", r > 0 ? r : (type == "circle" ? rx : h / 2f));
                if (type == "circle" && layer["rx"] == null && r <= 0 && w > 0)
                    ry = rx;
                if (rx <= 0 || ry <= 0)
                {
                    ctx.Warnings.Add($"{label}: a {type} needs r (or w and h) above 0.");
                    path.Dispose();
                    return null;
                }
                path.AddOval(new SKRect(-rx, -ry, rx, ry));
                return path;
            }
            case "ring":
            {
                float outer = r > 0 ? r : w / 2f;
                float inner = F(layer, "inner", outer - F(layer, "thickness", outer * 0.25f));
                if (outer <= 0)
                {
                    ctx.Warnings.Add($"{label}: a ring needs r above 0 (and thickness or inner).");
                    path.Dispose();
                    return null;
                }
                inner = Math.Clamp(inner, 0f, outer);
                path.FillType = SKPathFillType.EvenOdd;
                path.AddOval(new SKRect(-outer, -outer, outer, outer));
                if (inner > 0)
                    path.AddOval(new SKRect(-inner, -inner, inner, inner));
                return path;
            }
            case "arc":
            {
                float outer = r > 0 ? r : w / 2f;
                if (outer <= 0)
                {
                    ctx.Warnings.Add($"{label}: an arc needs r above 0.");
                    path.Dispose();
                    return null;
                }
                float start = F(layer, "start", 0f) - 90f;                  // 0 = straight up, clockwise
                float sweep = Math.Clamp(F(layer, "sweep", 90f), -360f, 360f);
                var oval = new SKRect(-outer, -outer, outer, outer);
                if (layer["thickness"] != null || layer["inner"] != null)
                {
                    float inner = Math.Clamp(F(layer, "inner", outer - F(layer, "thickness", outer * 0.25f)), 0f, outer);
                    path.ArcTo(oval, start, sweep, true);
                    path.ArcTo(new SKRect(-inner, -inner, inner, inner), start + sweep, -sweep, false);
                    path.Close();
                }
                else if (B(layer, "pie", false))
                {
                    path.MoveTo(0, 0);
                    path.ArcTo(oval, start, sweep, false);
                    path.Close();
                }
                else
                {
                    path.ArcTo(oval, start, sweep, true);
                    open = true;
                }
                return path;
            }
            case "line":
            {
                if (layer["x1"] == null || layer["y1"] == null || layer["x2"] == null || layer["y2"] == null)
                {
                    ctx.Warnings.Add($"{label}: a line needs x1, y1, x2, y2.");
                    path.Dispose();
                    return null;
                }
                path.MoveTo(F(layer, "x1", 0), F(layer, "y1", 0));
                path.LineTo(F(layer, "x2", 0), F(layer, "y2", 0));
                open = true;
                return path;
            }
            case "polygon" when layer["points"] == null:
            {
                int sides = Math.Clamp((int)F(layer, "sides", 3), 3, 64);
                float rad = r > 0 ? r : (w > 0 ? w / 2f : 0f);
                if (rad <= 0)
                {
                    ctx.Warnings.Add($"{label}: a regular polygon needs sides and r (or give \"points\").");
                    path.Dispose();
                    return null;
                }
                for (int i = 0; i < sides; i++)
                {
                    float a = (-90f + i * 360f / sides) * MathF.PI / 180f;
                    var pt = new SKPoint(MathF.Cos(a) * rad, MathF.Sin(a) * rad);
                    if (i == 0)
                        path.MoveTo(pt);
                    else
                        path.LineTo(pt);
                }
                path.Close();
                return path;
            }
            case "star":
            {
                int points = Math.Clamp((int)F(layer, "points", 5), 3, 64);
                float outer = r > 0 ? r : (w > 0 ? w / 2f : 0f);
                if (outer <= 0)
                {
                    ctx.Warnings.Add($"{label}: a star needs r above 0 (and points, inner or innerRatio).");
                    path.Dispose();
                    return null;
                }
                float inner = F(layer, "inner", outer * Math.Clamp(F(layer, "innerRatio", 0.45f), 0.05f, 0.98f));
                for (int i = 0; i < points * 2; i++)
                {
                    float a = (-90f + i * 180f / points) * MathF.PI / 180f;
                    float rr = (i & 1) == 0 ? outer : inner;
                    var pt = new SKPoint(MathF.Cos(a) * rr, MathF.Sin(a) * rr);
                    if (i == 0)
                        path.MoveTo(pt);
                    else
                        path.LineTo(pt);
                }
                path.Close();
                return path;
            }
            case "heart":
            {
                float s = (w > 0 ? w : (r > 0 ? r * 2 : 0f)) / 2f;
                if (s <= 0)
                {
                    ctx.Warnings.Add($"{label}: a heart needs w (or size, or r) above 0.");
                    path.Dispose();
                    return null;
                }
                path.MoveTo(0, s * 0.9f);
                path.CubicTo(-s * 1.3f, s * 0.1f, -s * 0.7f, -s * 0.95f, 0, -s * 0.35f);
                path.CubicTo(s * 0.7f, -s * 0.95f, s * 1.3f, s * 0.1f, 0, s * 0.9f);
                path.Close();
                return path;
            }
            case "arrow":
            {
                if (w <= 0 || h <= 0)
                {
                    ctx.Warnings.Add($"{label}: an arrow needs w (length) and h (head height). It points right; turn it with rotation.");
                    path.Dispose();
                    return null;
                }
                float shaft = Math.Clamp(F(layer, "thickness", h * 0.4f), 1f, h);
                float head = Math.Clamp(F(layer, "head", w * 0.4f), 1f, w);
                path.MoveTo(-w / 2, -shaft / 2);
                path.LineTo(w / 2 - head, -shaft / 2);
                path.LineTo(w / 2 - head, -h / 2);
                path.LineTo(w / 2, 0);
                path.LineTo(w / 2 - head, h / 2);
                path.LineTo(w / 2 - head, shaft / 2);
                path.LineTo(-w / 2, shaft / 2);
                path.Close();
                return path;
            }
            case "polygon":
            case "polyline":
            case "path":
            {
                if (S(layer, "d") is { Length: > 0 } svg)
                {
                    SKPath? parsed = SKPath.ParseSvgPathData(svg);
                    path.Dispose();
                    if (parsed == null)
                    {
                        ctx.Warnings.Add($"{label}: the SVG path data in \"d\" could not be read.");
                        return null;
                    }
                    open = false;
                    return parsed;
                }
                if (layer["points"] is not JArray pts || pts.Count < 2)
                {
                    ctx.Warnings.Add($"{label}: a {type} needs \"points\": [[x, y], ...] (at least 2) or SVG path data in \"d\".");
                    path.Dispose();
                    return null;
                }
                var list = new List<SKPoint>();
                foreach (JToken t in pts)
                {
                    if (t is JArray { Count: >= 2 } pr && IsNum(pr[0]) && IsNum(pr[1]))
                        list.Add(new SKPoint((float)pr[0], (float)pr[1]));
                    else if (t is JObject po && Number(po["x"]) is { } px && Number(po["y"]) is { } py)
                        list.Add(new SKPoint((float)px, (float)py));
                }
                if (list.Count < 2)
                {
                    ctx.Warnings.Add($"{label}: the points have to be [x, y] pairs.");
                    path.Dispose();
                    return null;
                }
                bool closed = B(layer, "closed", type != "polyline");
                if (B(layer, "smooth", false) && list.Count >= 3)
                    SmoothThrough(path, list, closed);
                else
                {
                    path.MoveTo(list[0]);
                    for (int i = 1; i < list.Count; i++)
                        path.LineTo(list[i]);
                    if (closed)
                        path.Close();
                }
                open = !closed;
                return path;
            }
        }
        path.Dispose();
        return null;
    }

    /// <summary>A smooth curve through the points (Catmull-Rom turned into cubic curves): the way to draw hills, clouds, leaves, blobs.</summary>
    private static void SmoothThrough(SKPath path, List<SKPoint> p, bool closed)
    {
        int n = p.Count;
        SKPoint At(int i) => closed ? p[((i % n) + n) % n] : p[Math.Clamp(i, 0, n - 1)];
        path.MoveTo(p[0]);
        int segments = closed ? n : n - 1;
        for (int i = 0; i < segments; i++)
        {
            SKPoint p0 = At(i - 1), p1 = At(i), p2 = At(i + 1), p3 = At(i + 2);
            path.CubicTo(
                p1.X + (p2.X - p0.X) / 6f, p1.Y + (p2.Y - p0.Y) / 6f,
                p2.X - (p3.X - p1.X) / 6f, p2.Y - (p3.Y - p1.Y) / 6f,
                p2.X, p2.Y);
        }
        if (closed)
            path.Close();
    }

    // ------------------------------------------------------------------ text

    private static void DrawText(SKCanvas canvas, JObject layer, Ctx ctx, string label)
    {
        string text = S(layer, "text") ?? string.Empty;
        if (text.Length == 0)
        {
            ctx.Warnings.Add($"{label}: a text layer needs \"text\".");
            return;
        }

        float size = Math.Clamp(F(layer, "size", 48f), 4f, 1500f);
        bool bold = B(layer, "bold", false), italic = B(layer, "italic", false);
        int weight = (int)Math.Clamp(F(layer, "weight", bold ? 700f : 400f), 100f, 900f);
        string family = S(layer, "font") ?? "Segoe UI";
        SKTypeface typeface = SKTypeface.FromFamilyName(family, (SKFontStyleWeight)weight, SKFontStyleWidth.Normal, italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright) ?? SKTypeface.Default;
        using SKFont font = new(typeface, size) { Edging = SKFontEdging.Antialias, Subpixel = true };

        float spacing = F(layer, "letterSpacing", 0f);
        float lineHeight = size * Math.Clamp(F(layer, "lineHeight", 1.2f), 0.5f, 4f);
        float maxWidth = F(layer, "maxWidth", 0f);
        string align = (S(layer, "align") ?? "center").ToLowerInvariant();
        string valign = (S(layer, "valign") ?? "middle").ToLowerInvariant();

        float Measure(string s) => spacing == 0f ? font.MeasureText(s) : s.Sum(ch => font.MeasureText(ch.ToString()) + spacing) - spacing;

        var lines = new List<string>();
        foreach (string paragraph in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (maxWidth <= 0 || Measure(paragraph) <= maxWidth)
            {
                lines.Add(paragraph);
                continue;
            }
            string current = string.Empty;
            foreach (string word in paragraph.Split(' '))
            {
                string trial = current.Length == 0 ? word : current + " " + word;
                if (current.Length > 0 && Measure(trial) > maxWidth)
                {
                    lines.Add(current);
                    current = word;
                }
                else
                {
                    current = trial;
                }
            }
            lines.Add(current);
        }
        if (lines.Count > 200)
            lines = lines.Take(200).ToList();

        float blockW = lines.Max(Measure);
        float blockH = lines.Count * lineHeight;
        float top = valign switch { "top" => 0f, "bottom" => -blockH, _ => -blockH / 2f };
        SKFontMetrics m = font.Metrics;
        float firstBase = top + (lineHeight - (m.Descent - m.Ascent)) / 2f - m.Ascent;
        // the box the fill (gradient) is measured on
        float boxLeft = align switch { "left" => 0f, "right" => -blockW, _ => -blockW / 2f };
        var box = new SKRect(boxLeft, top, boxLeft + blockW, top + blockH);

        void Draw(SKPaint paint)
        {
            for (int i = 0; i < lines.Count; i++)
            {
                float lw = Measure(lines[i]);
                float lx = align switch { "left" => 0f, "right" => -lw, _ => -lw / 2f };
                float by = firstBase + i * lineHeight;
                if (spacing == 0f)
                {
                    canvas.DrawText(lines[i], lx, by, font, paint);
                }
                else
                {
                    float cx = lx;
                    foreach (char ch in lines[i])
                    {
                        string s = ch.ToString();
                        canvas.DrawText(s, cx, by, font, paint);
                        cx += font.MeasureText(s) + spacing;
                    }
                }
            }
        }

        JToken? stroke = layer["stroke"];
        if (stroke != null && stroke.Type != JTokenType.Null)
        {
            // an outline: drawn under the fill, so only the outer half (width pixels) shows
            float width = Math.Max(0.5f, F(layer, "strokeWidth", stroke is JObject so ? F(so, "width", 3f) : 3f));
            using var sp = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = width * 2f, StrokeJoin = SKStrokeJoin.Round };
            JToken? sc = stroke is JObject so2 ? so2["color"] : stroke;
            if (ApplyFill(sp, sc ?? "#000000", box, ctx, label + " stroke"))
                Draw(sp);
        }

        using var fp = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        if (ApplyFill(fp, layer["fill"] ?? layer["color"] ?? "#FFFFFF", box, ctx, label + " fill"))
            Draw(fp);
    }

    // ------------------------------------------------------------------ pictures

    private static void DrawPicture(SKCanvas canvas, JObject layer, Ctx ctx, string label)
    {
        string? file = S(layer, "file");
        if (string.IsNullOrWhiteSpace(file))
        {
            ctx.Warnings.Add($"{label}: an image layer needs \"file\": \"name.png\" (a picture in Documents\\SparkyEdit\\MCP Images).");
            return;
        }
        if (!ctx.Pictures.TryGetValue(file, out SKBitmap? bmp))
        {
            bmp = null;
            if (!string.Equals(Path.GetFileName(file), file, StringComparison.Ordinal) || file.Contains(".."))
                ctx.Warnings.Add($"{label}: \"file\" is a plain file name in the MCP Images folder (no folders).");
            else
            {
                string path = Path.Combine(ImageFolder, file);
                if (!File.Exists(path))
                    ctx.Warnings.Add($"{label}: there is no picture \"{file}\" in {ImageFolder}.");
                else
                {
                    try
                    {
                        bmp = SKBitmap.Decode(path);
                        if (bmp == null)
                            ctx.Warnings.Add($"{label}: \"{file}\" could not be read as a picture.");
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        ctx.Warnings.Add($"{label}: \"{file}\" could not be opened: {ex.Message}");
                    }
                }
            }
            ctx.Pictures[file] = bmp;
        }
        if (bmp == null)
            return;

        float w = F(layer, "w", F(layer, "width", 0f)), h = F(layer, "h", F(layer, "height", 0f));
        float aspect = bmp.Width / (float)bmp.Height;
        if (w <= 0 && h <= 0)
        {
            w = bmp.Width;
            h = bmp.Height;
        }
        else if (w <= 0)
        {
            w = h * aspect;
        }
        else if (h <= 0)
        {
            h = w / aspect;
        }

        string fit = (S(layer, "fit") ?? "contain").ToLowerInvariant();
        var dest = new SKRect(-w / 2, -h / 2, w / 2, h / 2);
        SKRect src = new(0, 0, bmp.Width, bmp.Height);
        if (fit == "cover")
        {
            float boxAspect = w / h;
            if (aspect > boxAspect)
            {
                float sw = bmp.Height * boxAspect;
                src = new SKRect((bmp.Width - sw) / 2, 0, (bmp.Width + sw) / 2, bmp.Height);
            }
            else
            {
                float sh = bmp.Width / boxAspect;
                src = new SKRect(0, (bmp.Height - sh) / 2, bmp.Width, (bmp.Height + sh) / 2);
            }
        }
        else if (fit == "contain")
        {
            float scale = Math.Min(w / bmp.Width, h / bmp.Height);
            float dw = bmp.Width * scale, dh = bmp.Height * scale;
            dest = new SKRect(-dw / 2, -dh / 2, dw / 2, dh / 2);
        }

        int saved = canvas.Save();
        float corner = Math.Max(0f, F(layer, "corner", 0f));
        if (corner > 0)
        {
            using var clip = new SKPath();
            clip.AddRoundRect(dest, corner, corner);
            canvas.ClipPath(clip, SKClipOperation.Intersect, true);
        }
        using var paint = new SKPaint { IsAntialias = true };
        if (layer["tint"] != null && TryColor(layer["tint"], out SKColor tint))
            paint.ColorFilter = SKColorFilter.CreateBlendMode(tint, SKBlendMode.SrcATop);
        canvas.DrawBitmap(bmp, src, dest, paint);
        canvas.RestoreToCount(saved);
    }
}
