namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;
using SparkyEdit.AssetPanel;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Direct GPU text layout and glyph atlas manager for <see cref="TextAsset"/> layers.
///
/// - Layout and hit-testing (<see cref="SizeOf"/>, <see cref="IndexAt"/>) use cached <see cref="SKFont"/> metrics directly in memory (microseconds, no bitmaps or files).
/// - Each unique glyph <c>(FontFamily, Bold, Italic, Size, OutlineWidth, GlyphId)</c> is rasterized once into a small padded coverage cell
///   (R = fill coverage, G = outline coverage; drop shadows are separate, smaller cells with B = shadow coverage) and uploaded into <c>SceneRenderer.dll</c>'s GPU glyph atlas texture.
/// - Every frame draws the text layer on the GPU as batched quads (selection highlight, shadow pass, outline pass, fill pass, caret bar) via <c>SR_AddLayerText</c>.
/// </summary>
public static partial class TextRasterizer
{
    /// <summary>Supersampling factor for glyph metrics and on-screen hit-testing (2 = 2x subpixel resolution).</summary>
    public const int Supersample = 2;

    /// <summary>Side length in pixels of the square GPU glyph atlas texture in <c>SceneRenderer.dll</c>.</summary>
    public const int AtlasSize = 4096;

    /// <summary>Maximum supersampled pixel height of a single glyph in the atlas so even huge font sizes pack cleanly.</summary>
    private const float MaxAtlasGlyphPx = 320f;

    // Draw order of a text layer's quads. The renderer offsets each pass a hair in depth so coplanar passes never z-fight in the 3D scene viewer.
    private const int PassBackground = 0 << 8;
    private const int PassSelection = 1 << 8;
    private const int PassShadow = 2 << 8;
    private const int PassOutline = 3 << 8;
    private const int PassFill = 4 << 8;
    private const int PassCaret = 5 << 8;

    /// <summary>Matches <c>SRTextQuad</c> in <c>Native/SceneRenderer/SceneRenderer.h</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct GpuTextQuad
    {
        public float DstU0, DstV0, DstU1, DstV1;
        public float SrcU0, SrcV0, SrcU1, SrcV1;
        public float R, G, B, A;
        public int Channel; // low byte: 0 = solid colour, 1 = fill (R), 2 = outline (G), 3 = shadow (B), 4 = the GPU shadow picture of the layer; bits 8..15: draw pass (see PassSelection..PassCaret)
    }

    /// <summary>Precomputed GPU quad batch for a <see cref="TextAsset"/> at a specific <see cref="TextAsset.RenderKey"/>.</summary>
    public sealed record GpuTextLayout(int Width, int Height, GpuTextQuad[] Quads, bool HasOverlap, int AtlasGeneration)
    {
        /// <summary>GPU drop shadow: the glyph quads whose union is the shadow's shape (with the shadow offset in them). The layer's own quads hold one Channel 4 quad that draws the finished shadow.</summary>
        public GpuTextQuad[]? ShadowMask { get; init; }

        /// <summary>Gaussian sigma and grow radius of the GPU shadow, in layer pixels (the unit of <see cref="Width"/> / <see cref="Height"/>).</summary>
        public float ShadowBlur { get; init; }

        public float ShadowSpread { get; init; }

        /// <summary>Pixels of the shadow picture per layer pixel.</summary>
        public float ShadowScale { get; init; } = Supersample;

        /// <summary>True when the shadow is made on the GPU (<see cref="ShadowMask"/>), false when it is baked glyph by glyph into the atlas.</summary>
        public bool GpuShadow { get; init; }
    }

    private static volatile bool s_gpuShadows;

    /// <summary>
    /// True when the renderer draws drop shadows itself on the GPU (SR_SetLastTextShadow): exact spread, a blur that is smooth to the last pixel, no CPU work while a value is dragged.
    /// Set by the renderer once it has asked its DLL. Off = the old way, a blurred picture per glyph in the atlas. Changing it forgets every layout.
    /// </summary>
    public static bool GpuShadows
    {
        get => s_gpuShadows;
        set
        {
            if (s_gpuShadows == value)
                return;
            s_gpuShadows = value;
            s_layouts.Clear();
            s_shown.Clear();
        }
    }

    // TypefaceId: the font the glyph comes from (see TextShaping): the text's own family or a system fallback font (Arabic, CJK ...); it already tells bold and italic apart
    private readonly record struct GlyphKey(int TypefaceId, int SizeTenths, int OutlineTenths, ushort GlyphId);

    // The drop shadow of a glyph is a picture of its own (blur and spread are part of its key), so changing the shadow never redraws the letters.
    // A blurred shape is smooth: it is drawn at 1 / Scale of the resolution and the GPU's linear filter stretches it back, which keeps the cell (and the CPU work) small however soft the shadow is.
    private readonly record struct ShadowKey(int TypefaceId, int SizeTenths, int OutlineTenths, int BlurTenths, int SpreadTenths, ushort GlyphId);

    internal sealed class GlyphEntry
    {
        public bool IsWhitespace;
        public int AtlasX, AtlasY;
        public int PadW, PadH;
        public int InnerX, InnerY;
        public int Width, Height;
        public float RelLeft, RelTop, RelRight, RelBottom;
        public byte[]? Pixels; // PadW * PadH * 4 (BGRA8: B = shadow, G = outline, R = fill, A = 255)
    }

    private static readonly object s_atlasLock = new();
    private static readonly Dictionary<GlyphKey, GlyphEntry> s_glyphMap = new();
    private static readonly Dictionary<ShadowKey, GlyphEntry> s_shadowMap = new();
    private static readonly Dictionary<(int Radius, int SigmaTenths), GlyphEntry> s_bgMap = new(); // the corner cells of the text background (see BackgroundPlan)
    private static readonly List<GlyphEntry> s_glyphList = [];
    private static int s_shelfX;
    private static int s_shelfY;
    private static int s_shelfH;
    private static int s_atlasGen = 1;

    private static readonly ConcurrentDictionary<string, (int W, int H)> s_sizes = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, GpuTextLayout> s_layouts = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<(string Family, bool Bold, bool Italic), SKTypeface> s_typefaces = new();

    /// <summary>Kept for compatibility with older callers.</summary>
    public static volatile bool GpuColour = true;

    /// <summary>Why the last operation failed, if any.</summary>
    public static string? LastError { get; private set; }

    private static SKTypeface TypefaceOf(string family, bool bold, bool italic)
    {
        return s_typefaces.GetOrAdd((family, bold, italic), static key =>
            SKTypeface.FromFamilyName(
                key.Family,
                key.Bold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal,
                SKFontStyleWidth.Normal,
                key.Italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright) ?? SKTypeface.Default);
    }

    private static float LineStartX(TextAsset asset, float x, float lineWidth) => asset.Align switch
    {
        TextAlign.Left => x,
        TextAlign.Right => x - lineWidth,
        _ => x - (lineWidth / 2f),
    };

    private static string[] SplitLines(string? text) => (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    private static ShapedLine ShapeLine(TextAsset asset, SKTypeface typeface, string line, float px) =>
        TextShaping.Shape(line, asset.FontFamily, asset.Bold, asset.Italic, px, typeface);

    /// <summary>Extra room around the text while its letters travel (Rise, Drop, Zoom, Slide ...): they leave their place by up to a multiple of the font size, and must not be cut off by the picture.</summary>
    private static float LetterRoom(TextAsset asset, float px) => MathF.Ceiling(px * MathF.Max(asset.Letters.IsOn ? LetterMotion.RoomFactor(asset.Letters.Mode) : 0f, asset.WordSync.IsOn ? LetterMotion.RoomFactor(asset.WordSync.Mode) : 0f));

    /// <summary>The room the drop shadow needs around the text, in the unit of <paramref name="scale"/> (pixels of the canvas times it): how far it is moved, how much it grows and the reach of its blur (about 3 sigma). 0 while the shadow is off.</summary>
    private static float ShadowReach(TextAsset asset, float scale)
    {
        if (!asset.Shadow)
            return 0f;
        double reach = Math.Max(Math.Abs(asset.ShadowOffsetX), Math.Abs(asset.ShadowOffsetY)) + asset.ShadowSpread + (asset.ShadowBlur * 3.0);
        return (float)(reach * scale);
    }

    /// <summary>The room the background box needs around the text (supersampled pixels): how far it reaches beyond the letters plus its soft edge (3 sigma). 0 while the background is off.</summary>
    private static float BackgroundReach(TextAsset asset)
    {
        if (!asset.Background)
            return 0f;
        return (float)Math.Ceiling((asset.BackgroundExpand + (asset.BackgroundSmoothness * 3.0)) * Supersample) + 2f;
    }

    /// <summary>The rectangle of a glyph (supersampled pixels) after its letter motion; <paramref name="shiftX"/> / <paramref name="shiftY"/> are the drop shadow's offset.</summary>
    private static (float X0, float Y0, float X1, float Y1) GlyphRect(GlyphEntry e, float ox, float oy, LetterMotion.State f, float shiftX, float shiftY, float inv)
    {
        // (the entry knows its rectangle in the pixels of the atlas; inv = layout pixels per atlas pixel)
        float x0 = ox + (e.RelLeft * inv), y0 = oy + (e.RelTop * inv), x1 = ox + (e.RelRight * inv), y1 = oy + (e.RelBottom * inv);
        if (f.IsIdentity)
            return (x0 + shiftX, y0 + shiftY, x1 + shiftX, y1 + shiftY);

        float cx = (x0 + x1) * 0.5f, cy = (y0 + y1) * 0.5f;
        float hw = (x1 - x0) * 0.5f * f.Sx, hh = (y1 - y0) * 0.5f * f.Sy;
        return (cx - hw + f.Dx + shiftX, cy - hh + f.Dy + shiftY, cx + hw + f.Dx + shiftX, cy + hh + f.Dy + shiftY);
    }

    /// <summary>Offset of a line's left edge from its alignment reference point.</summary>
    private static float LineOffset(TextAsset asset, float lineWidth) => asset.Align switch
    {
        TextAlign.Left => 0f,
        TextAlign.Right => -lineWidth,
        _ => -lineWidth / 2f,
    };

    /// <summary>Fonts at one pixel size, one per typeface a text uses (the text's family plus any fallback fonts), disposed together.</summary>
    private sealed class GlyphFontSet(float px) : IDisposable
    {
        private readonly Dictionary<int, SKFont> _fonts = new();

        public SKFont Get(int typefaceId)
        {
            if (!_fonts.TryGetValue(typefaceId, out SKFont? f))
            {
                f = new SKFont(TextShaping.TypefaceOf(typefaceId), px) { Edging = SKFontEdging.Antialias, Subpixel = true };
                _fonts[typefaceId] = f;
            }
            return f;
        }

        public void Dispose()
        {
            foreach (SKFont f in _fonts.Values)
                f.Dispose();
            _fonts.Clear();
        }
    }

    /// <summary>
    /// Computes the logical pixel size <c>(W, H)</c> of <paramref name="asset"/> directly from font metrics without allocating any bitmap or touching disk.
    /// </summary>
    public static (int W, int H) SizeOf(TextAsset asset)
    {
        if (asset == null)
            return (0, 0);

        string key = asset.MaskKey;
        if (s_sizes.TryGetValue(key, out (int W, int H) cached))
            return cached;

        LayoutMetrics m = MeasureText(asset);
        (int W, int H) result = (Math.Max(1, m.W / Supersample), Math.Max(1, m.H / Supersample));
        if (s_sizes.Count > 2048)
            s_sizes.Clear();
        s_sizes[key] = result;
        return result;
    }

    /// <summary>
    /// The character index nearest to a point of the text's picture, for clicking and dragging in the text on the viewer.
    /// <paramref name="x"/> and <paramref name="y"/> are in supersampled pixels (<see cref="Supersample"/> times <see cref="SizeOf"/>).
    /// </summary>
    public static int IndexAt(TextAsset asset, double x, double y)
    {
        LayoutMetrics m = MeasureText(asset);
        int row = 0;
        for (int i = 0; i < m.Lines.Length; i++)
        {
            if (y - m.Pad >= m.Top[i])
                row = i;
        }

        ShapedLine shaped = m.Shaped[row];
        float startX = LineStartX(asset, m.RefX, shaped.Width);
        return m.LineStart[row] + shaped.NearestIndex((float)(x - startX));
    }

    // ------------------------------------------------------------------ the looks of single letters (the spans of a text) and the layout measured from them

    /// <summary>What one character looks like once the spans of the text are laid over the text's own look. Sizes are in supersampled pixels.</summary>
    private readonly record struct Look(string Family, bool Bold, bool Italic, float Px, float Outline, uint Color, uint OutlineColor);

    private static Look BaseLook(TextAsset asset) =>
        new(asset.FontFamily, asset.Bold, asset.Italic, (float)(asset.FontSize * Supersample), (float)(asset.OutlineWidth * Supersample), asset.Color, asset.OutlineColor);

    private static Look[] LooksOf(TextAsset asset, int length, Look baseLook)
    {
        Look[] looks = new Look[length];
        Array.Fill(looks, baseLook);
        foreach (TextSpan s in asset.Spans)
        {
            TextSpanStyle t = s.Style;
            Look l = new(
                string.IsNullOrWhiteSpace(t.FontFamily) ? baseLook.Family : t.FontFamily,
                t.Bold ?? baseLook.Bold,
                t.Italic ?? baseLook.Italic,
                t.Size is double size && double.IsFinite(size) ? (float)(Math.Clamp(size, 4.0, 1000.0) * Supersample) : baseLook.Px,
                t.OutlineWidth is double ow && double.IsFinite(ow) ? (float)(Math.Max(0.0, ow) * Supersample) : baseLook.Outline,
                t.Color ?? baseLook.Color,
                t.OutlineColor ?? baseLook.OutlineColor);
            for (int k = Math.Max(0, s.Start); k < Math.Min(length, s.End); k++)
                looks[k] = l;
        }
        return looks;
    }

    /// <summary>Where everything of a text sits (supersampled pixels): its lines (each as tall as its biggest letters), their shapes, the padding and the size of the picture. One place for the size, the layout and the hit-test.</summary>
    private sealed class LayoutMetrics
    {
        public string[] Lines = [];
        public int[] LineStart = [];
        public Look[] Looks = [];
        public ShapedLine[] Shaped = [];
        public float[] Width = [], Ascent = [], Descent = [], Top = [], LinePx = [];
        public float MaxPx, MaxAscent, Pad, RefX;
        public bool AnyOutline;
        public int W, H;
    }

    private static LayoutMetrics MeasureText(TextAsset asset)
    {
        string text = TextSpans.NormalizeText(asset.Text);
        string[] lines = text.Split('\n');
        int n = lines.Length;
        Look baseLook = BaseLook(asset);
        Look[] looks = LooksOf(asset, text.Length, baseLook);

        var m = new LayoutMetrics
        {
            Lines = lines,
            Looks = looks,
            LineStart = new int[n],
            Shaped = new ShapedLine[n],
            Width = new float[n],
            Ascent = new float[n],
            Descent = new float[n],
            Top = new float[n],
            LinePx = new float[n],
        };

        Dictionary<(string, bool, bool, float), (SKTypeface Face, float Asc, float Desc, float Lead)> faces = new();
        (SKTypeface Face, float Asc, float Desc, float Lead) FaceOf(Look l)
        {
            var key = (l.Family, l.Bold, l.Italic, l.Px);
            if (!faces.TryGetValue(key, out var found))
            {
                SKTypeface face = TypefaceOf(l.Family, l.Bold, l.Italic);
                using var font = new SKFont(face, l.Px) { Edging = SKFontEdging.Antialias, Subpixel = true };
                SKFontMetrics fm = font.Metrics;
                found = (face, -fm.Ascent, fm.Descent, fm.Leading);
                faces[key] = found;
            }
            return found;
        }

        static bool SameFace(Look a, Look b) => a.Px == b.Px && a.Bold == b.Bold && a.Italic == b.Italic && a.Family == b.Family;

        float maxPx = 0f, maxOutline = 0f;
        foreach (Look l in looks)
        {
            maxPx = Math.Max(maxPx, l.Px);
            maxOutline = Math.Max(maxOutline, l.Outline);
        }
        if (looks.Length == 0)
        {
            maxPx = baseLook.Px;
            maxOutline = baseLook.Outline;
        }

        float widest = 0f, y = 0f, maxAscent = 0f;
        int start = 0;
        for (int i = 0; i < n; i++)
        {
            string line = lines[i];
            m.LineStart[i] = start;
            float asc, desc, lead, linePx;

            if (line.Length == 0)
            {
                Look l = start < looks.Length ? looks[start] : baseLook; // an empty line is as tall as its line break
                var f = FaceOf(l);
                asc = f.Asc;
                desc = f.Desc;
                lead = f.Lead;
                linePx = l.Px;
                m.Shaped[i] = TextShaping.Shape(line, l.Family, l.Bold, l.Italic, l.Px, f.Face);
            }
            else
            {
                List<ShapeRun> runs = new(2);
                asc = desc = lead = linePx = 0f;
                Look cur = looks[start];
                int runStart = 0;
                for (int k = 1; k <= line.Length; k++)
                {
                    if (k < line.Length && SameFace(looks[start + k], cur))
                        continue;
                    var f = FaceOf(cur);
                    runs.Add(new ShapeRun(runStart, k, cur.Family, cur.Bold, cur.Italic, cur.Px, f.Face));
                    asc = Math.Max(asc, f.Asc);
                    desc = Math.Max(desc, f.Desc);
                    lead = Math.Max(lead, f.Lead);
                    linePx = Math.Max(linePx, cur.Px);
                    runStart = k;
                    if (k < line.Length)
                        cur = looks[start + k];
                }
                m.Shaped[i] = runs.Count == 1
                    ? TextShaping.Shape(line, runs[0].Family, runs[0].Bold, runs[0].Italic, runs[0].Px, runs[0].Typeface)
                    : TextShaping.Shape(line, runs.ToArray());
            }

            m.Width[i] = m.Shaped[i].Width;
            widest = Math.Max(widest, m.Width[i]);
            m.Ascent[i] = asc;
            m.Descent[i] = desc;
            m.LinePx[i] = linePx;
            maxAscent = Math.Max(maxAscent, asc);
            m.Top[i] = y;
            y += (asc + desc + lead) * (float)asset.LineSpacing;
            start += line.Length + 1;
        }

        m.MaxPx = maxPx;
        m.MaxAscent = maxAscent;
        m.AnyOutline = maxOutline > 0f;
        m.Pad = Math.Max((float)Math.Ceiling(maxOutline + ShadowReach(asset, Supersample) + (maxPx * 0.1f) + 2f + LetterRoom(asset, maxPx)), BackgroundReach(asset));
        m.W = Math.Max(2, (int)Math.Ceiling(widest + (2 * m.Pad)));
        m.H = Math.Max(2, (int)Math.Ceiling(m.Top[n - 1] + m.Ascent[n - 1] + m.Descent[n - 1] + (2 * m.Pad)));
        m.RefX = asset.Align switch
        {
            TextAlign.Left => m.Pad,
            TextAlign.Right => m.W - m.Pad,
            _ => m.W / 2f,
        };
        return m;
    }

    /// <summary>
    /// The size glyphs are baked at, from a ladder with 12% steps: a letter of any size in between is drawn from the next bigger picture, scaled down by at most 12% on the GPU.
    /// Dragging a size therefore asks for a new picture only when it crosses a step, and every step is kept: a size change is live, not a rasterizer run.
    /// </summary>
    private static float LadderUp(float px)
    {
        if (px <= 4f)
            return 4f;
        double k = Math.Ceiling((Math.Log2(px / 4.0) * 6.0) - 1e-6);
        return (float)Math.Round(4.0 * Math.Pow(2.0, k / 6.0), 1);
    }

    private static float LadderDown(float px)
    {
        if (px <= 4f)
            return 4f;
        double k = Math.Floor((Math.Log2(px / 4.0) * 6.0) + 1e-6);
        return (float)Math.Round(4.0 * Math.Pow(2.0, k / 6.0), 1);
    }

    /// <summary>How one look is drawn: the size its glyph pictures have in the atlas and the colours of its quads.</summary>
    private sealed class Slot
    {
        public float Scale, Inv, GlyphPx, GlyphOutline, ShadowSigma, ShadowSpread, Outline;
        public int SizeTenths, OutlineTenths, BlurTenths, SpreadTenths;
        public float FillR, FillG, FillB, FillA, OutR, OutG, OutB, OutA;
    }

    // ------------------------------------------------------------------ layouts: cached, and built in the background while the preview shows the previous look

    [ThreadStatic] private static bool t_allowStale;

    /// <summary>
    /// Set by the preview thread only. While on, a layout that needs new glyph pictures (a font, size, outline, shadow blur or spread being dragged) is NOT drawn on the spot:
    /// the picture of the previous look stays on screen, the new one is made on a background thread and <see cref="LayoutReady"/> says when to draw again.
    /// Playback and export leave it off: their frames are always exact.
    /// </summary>
    public static bool AllowStaleOnThisThread { get => t_allowStale; set => t_allowStale = value; }

    /// <summary>Raised (on a background thread) when a layout the preview was waiting for is ready: the viewer draws its current frame again.</summary>
    public static event Action? LayoutReady;

    private static readonly ConcurrentDictionary<int, GpuTextLayout> s_shown = new(); // owner (clip id) -> the layout it was last drawn with
    private static readonly Dictionary<int, TextAsset> s_jobs = new();                 // owner -> the look to build (only the newest per owner is kept)
    private static readonly object s_jobLock = new();
    private static readonly AutoResetEvent s_jobSignal = new(false);
    private static Thread? s_worker;
    private static readonly int s_bakeThreads = Math.Max(1, Environment.ProcessorCount - 2);

    private static bool TryCached(string key, out GpuTextLayout? layout)
    {
        if (s_layouts.TryGetValue(key, out GpuTextLayout? existing) && existing.AtlasGeneration == Volatile.Read(ref s_atlasGen))
        {
            layout = existing;
            return true;
        }
        layout = null;
        return false;
    }

    private static void Store(string key, GpuTextLayout built)
    {
        if (s_layouts.Count > 512)
            s_layouts.Clear();
        s_layouts[key] = built;
    }

    private static void Show(int owner, GpuTextLayout layout)
    {
        if (s_shown.Count > 4096)
            s_shown.Clear();
        s_shown[owner] = layout;
    }

    /// <summary>
    /// Builds (or returns the cached) GPU quad batch for <paramref name="asset"/> and ensures all its glyphs exist in the glyph atlas. Always exact: waits for the glyph pictures it needs.
    /// </summary>
    public static GpuTextLayout BuildGpuLayout(TextAsset asset)
    {
        string key = asset.RenderKey;
        if (TryCached(key, out GpuTextLayout? hit))
            return hit!;

        GpuTextLayout built = BuildLayoutCore(asset, 0, allowRaster: true)!;
        Store(key, built);
        return built;
    }

    /// <summary>
    /// The layout the renderer draws for a text clip (<paramref name="owner"/> = the clip id). Cached looks, and looks whose glyph pictures all exist, are built on the spot (microseconds).
    /// A look that needs new pictures is built on the spot too, except on a thread with <see cref="AllowStaleOnThisThread"/> that has something to show already:
    /// there the previous layout is returned and the new one is made in the background, so dragging a value never makes a frame wait for the CPU.
    /// </summary>
    public static GpuTextLayout GetGpuLayout(TextAsset asset, int owner)
    {
        string key = asset.RenderKey;
        if (TryCached(key, out GpuTextLayout? hit))
        {
            Show(owner, hit!);
            return hit!;
        }

        GpuTextLayout? stale = null;
        bool canWait = t_allowStale && s_shown.TryGetValue(owner, out stale) && stale!.AtlasGeneration == Volatile.Read(ref s_atlasGen);
        GpuTextLayout? built = BuildLayoutCore(asset, 0, allowRaster: !canWait);
        if (built != null)
        {
            Store(key, built);
            Show(owner, built);
            return built;
        }

        Enqueue(owner, asset);
        return stale!;
    }

    private static void Enqueue(int owner, TextAsset asset)
    {
        lock (s_jobLock)
        {
            s_jobs[owner] = asset;
            if (s_worker == null)
            {
                s_worker = new Thread(WorkerLoop) { IsBackground = true, Name = "SparkyEdit text glyphs", Priority = ThreadPriority.BelowNormal };
                s_worker.Start();
            }
        }
        s_jobSignal.Set();
    }

    private static void WorkerLoop()
    {
        while (true)
        {
            s_jobSignal.WaitOne();
            while (true)
            {
                int owner = 0;
                TextAsset? asset = null;
                lock (s_jobLock)
                {
                    foreach (KeyValuePair<int, TextAsset> job in s_jobs)
                    {
                        owner = job.Key;
                        asset = job.Value;
                        break;
                    }
                    if (asset != null)
                        s_jobs.Remove(owner);
                }
                if (asset == null)
                    break;

                try
                {
                    string key = asset.RenderKey;
                    GpuTextLayout? built = TryCached(key, out GpuTextLayout? done) ? done : BuildLayoutCore(asset, 0, allowRaster: true);
                    if (built != null)
                    {
                        Store(key, built);
                        Show(owner, built);
                        LayoutReady?.Invoke();
                    }
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                }
            }
        }
    }

    /// <summary>Uploads any newly rasterized glyphs into a native <c>SRRenderer</c>'s GPU glyph atlas.</summary>
    public static unsafe void SyncAtlas(
        IntPtr renderer,
        delegate*<IntPtr, int, int, int, int, byte*, int, int> upload,
        ref int generation,
        ref int uploadedCount)
    {
        lock (s_atlasLock)
        {
            if (generation != s_atlasGen)
            {
                generation = s_atlasGen;
                uploadedCount = 0;
            }

            int total = s_glyphList.Count;
            for (int i = uploadedCount; i < total; i++)
            {
                GlyphEntry e = s_glyphList[i];
                if (e.Pixels is { Length: > 0 } px)
                {
                    fixed (byte* ptr = px)
                        upload(renderer, e.AtlasX, e.AtlasY, e.PadW, e.PadH, ptr, e.PadW * 4);
                }
            }
            uploadedCount = total;
        }
    }

    /// <summary>Largest shadow blur (canvas pixels) and the atlas-pixel sigma it may bake (the Text blueprint clamps the blur to 40).</summary>
    private const double MaxShadowBlur = 40.0;
    private const float MaxShadowSigmaAtlas = 80f;

    /// <summary>The blur rounded to steps (0.5 px up to 8, then 1 px): a drag asks for a bounded set of shadow pictures that are reused on the way back.</summary>
    private static double QuantizeBlur(double blur)
    {
        blur = Math.Clamp(blur, 0.0, MaxShadowBlur);
        return blur < 8.0 ? Math.Round(blur * 2.0) / 2.0 : Math.Round(blur);
    }

    /// <summary>How much smaller than the text a shadow of this softness is drawn: the blur still spans about 4 pixels of its own picture per sigma, so the GPU's linear stretch shows no kinks or blocks (2 per sigma did).</summary>
    private static int ShadowScale(float sigma) => 1; // full resolution: identical to the original look. Only BakeShadow raises it, and only when a cell would not fit the atlas at all

    /// <summary>
    /// Makes the layout of <paramref name="asset"/>. Without <paramref name="allowRaster"/> it returns null instead of drawing a glyph picture that is missing (the caller builds it in the background).
    /// <paramref name="attempt"/>: 0 = normal. Each time the glyph atlas wraps around while the layout is being made it restarts on the fresh atlas (attempt + 1);
    /// a layout too big for a whole atlas used to restart for ever (stack overflow), so attempt 2 draws the shadow hard and without spread, attempt 3 gives up with an empty layout.
    /// </summary>
    private static GpuTextLayout? BuildLayoutCore(TextAsset asset, int attempt, bool allowRaster)
    {
        LayoutMetrics m = MeasureText(asset);
        string[] lines = m.Lines;
        float pad = m.Pad;
        float refX = m.RefX;
        float px = m.MaxPx;
        int w = m.W;
        int h = m.H;
        int logicalW = Math.Max(1, w / Supersample);
        int logicalH = Math.Max(1, h / Supersample);
        float invW = 1f / w;
        float invH = 1f / h;
        Look baseLook = BaseLook(asset);
        BackgroundPlan? bg = PlanBackground(asset, m);
        GlyphEntry? bgCell = null;

        bool shadowOn = asset.Shadow;
        bool gpuShadow = shadowOn && GpuShadows; // drawn by the renderer from the glyph shapes: no shadow pictures in the atlas
        bool cpuShadow = shadowOn && !gpuShadow;
        bool safeShadow = attempt >= 2;

        // How each distinct look is drawn: its glyphs are baked at a size from the ladder (so a size drag is live) and the quads are scaled to the exact size;
        // colours are only numbers of the quads, never part of a glyph picture
        Dictionary<Look, Slot> slots = new();
        Slot SlotOf(Look l)
        {
            if (slots.TryGetValue(l, out Slot? found))
                return found;

            float up = LadderUp(l.Px);
            float limit = MaxAtlasGlyphPx * l.Px / (l.Px + (2f * l.Outline)); // so even huge sizes with a thick outline fit the atlas
            float glyphPx = Math.Max(4f, up <= limit ? up : LadderDown(limit));
            float scale = glyphPx / l.Px;
            float glyphOutline = l.Outline * scale;
            float sigma = cpuShadow && !safeShadow ? Math.Min((float)(QuantizeBlur(asset.ShadowBlur) * Supersample * scale), MaxShadowSigmaAtlas) : 0f;
            float spread = cpuShadow && !safeShadow ? (float)(Math.Round(asset.ShadowSpread * 2.0) / 2.0 * Supersample * scale) : 0f;
            Slot s = new()
            {
                Scale = scale,
                Inv = 1f / scale,
                GlyphPx = glyphPx,
                GlyphOutline = glyphOutline,
                Outline = l.Outline,
                ShadowSigma = sigma,
                ShadowSpread = spread,
                SizeTenths = (int)Math.Round(glyphPx * 10f),
                OutlineTenths = (int)Math.Round(glyphOutline * 10f),
                BlurTenths = (int)Math.Round(sigma * 10f),
                SpreadTenths = (int)Math.Round(spread * 10f),
                FillR = ((l.Color >> 16) & 0xFF) / 255f,
                FillG = ((l.Color >> 8) & 0xFF) / 255f,
                FillB = (l.Color & 0xFF) / 255f,
                FillA = ((l.Color >> 24) & 0xFF) / 255f,
                OutR = ((l.OutlineColor >> 16) & 0xFF) / 255f,
                OutG = ((l.OutlineColor >> 8) & 0xFF) / 255f,
                OutB = (l.OutlineColor & 0xFF) / 255f,
                OutA = ((l.OutlineColor >> 24) & 0xFF) / 255f,
            };
            slots[l] = s;
            return s;
        }

        ShadowKey ShadowOf(GlyphKey k, Slot s) => new(k.TypefaceId, k.SizeTenths, k.OutlineTenths, s.BlurTenths, s.SpreadTenths, k.GlyphId);

        // ---- which glyph pictures this layout needs, and which of them exist already
        GlyphKey[][] keys = new GlyphKey[lines.Length][];
        Slot[][] slotOf = new Slot[lines.Length][];
        GlyphEntry?[][] entries = new GlyphEntry?[lines.Length][];
        GlyphEntry?[][] shadowEntries = new GlyphEntry?[lines.Length][];
        for (int i = 0; i < lines.Length; i++)
        {
            int n = lines[i].Length == 0 ? 0 : m.Shaped[i].Glyphs.Length;
            keys[i] = new GlyphKey[n];
            slotOf[i] = new Slot[n];
            entries[i] = new GlyphEntry?[n];
            shadowEntries[i] = new GlyphEntry?[n];
            for (int gi = 0; gi < n; gi++)
            {
                ShapedGlyph sg = m.Shaped[i].Glyphs[gi];
                int at = Math.Clamp(m.LineStart[i] + sg.Source, 0, Math.Max(0, m.Looks.Length - 1));
                Slot slot = SlotOf(m.Looks.Length == 0 ? baseLook : m.Looks[at]);
                slotOf[i][gi] = slot;
                keys[i][gi] = new GlyphKey(sg.TypefaceId, slot.SizeTenths, slot.OutlineTenths, sg.GlyphId);
            }
        }

        List<(GlyphKey Key, Slot Slot)> missingFill = new();
        List<(ShadowKey Key, Slot Slot)> missingShadow = new();
        int startGen;
        bool needBg = false;
        lock (s_atlasLock)
        {
            startGen = s_atlasGen;
            if (bg != null && !s_bgMap.TryGetValue(bg.Key, out bgCell))
                needBg = true;
            HashSet<GlyphKey> seenFill = new();
            HashSet<ShadowKey> seenShadow = new();
            for (int i = 0; i < lines.Length; i++)
            {
                for (int gi = 0; gi < keys[i].Length; gi++)
                {
                    GlyphKey k = keys[i][gi];
                    if (s_glyphMap.TryGetValue(k, out GlyphEntry? fe))
                        entries[i][gi] = fe;
                    else if (seenFill.Add(k))
                        missingFill.Add((k, slotOf[i][gi]));

                    if (cpuShadow)
                    {
                        ShadowKey sk = ShadowOf(k, slotOf[i][gi]);
                        if (s_shadowMap.TryGetValue(sk, out GlyphEntry? se))
                            shadowEntries[i][gi] = se;
                        else if (seenShadow.Add(sk))
                            missingShadow.Add((sk, slotOf[i][gi]));
                    }
                }
            }
        }

        // ---- draw the missing pictures (on several cores, outside the lock: nobody is held up by it), then place them in the atlas
        if (missingFill.Count + missingShadow.Count > 0 || needBg)
        {
            if (!allowRaster)
                return null;

            int nf = missingFill.Count;
            Baked[] bakedFill = new Baked[nf];
            Baked[] bakedShadow = new Baked[missingShadow.Count];
            Parallel.For(0, nf + missingShadow.Count, new ParallelOptions { MaxDegreeOfParallelism = s_bakeThreads }, n =>
            {
                if (n < nf)
                    bakedFill[n] = BakeGlyph(missingFill[n].Key, missingFill[n].Slot.GlyphPx, missingFill[n].Slot.GlyphOutline);
                else
                {
                    (ShadowKey key, Slot slot) = missingShadow[n - nf];
                    bakedShadow[n - nf] = BakeShadow(key, slot.GlyphPx, slot.GlyphOutline, slot.ShadowSpread, slot.ShadowSigma);
                }
            });

            Baked? bakedBg = needBg && bg != null ? BakeBackground(bg) : null;

            bool wrapped;
            lock (s_atlasLock)
            {
                if (bakedBg != null && bg != null && !s_bgMap.ContainsKey(bg.Key))
                    s_bgMap[bg.Key] = PlaceLocked(bakedBg, 1f);
                for (int n = 0; n < nf; n++)
                {
                    if (!s_glyphMap.ContainsKey(missingFill[n].Key))
                        s_glyphMap[missingFill[n].Key] = PlaceLocked(bakedFill[n], 1f);
                }
                for (int n = 0; n < missingShadow.Count; n++)
                {
                    if (!s_shadowMap.ContainsKey(missingShadow[n].Key))
                        s_shadowMap[missingShadow[n].Key] = PlaceLocked(bakedShadow[n], 1f);
                }

                wrapped = s_atlasGen != startGen;
                if (!wrapped && bg != null && !s_bgMap.TryGetValue(bg.Key, out bgCell))
                    wrapped = true;
                for (int i = 0; i < lines.Length && !wrapped; i++)
                {
                    for (int gi = 0; gi < keys[i].Length; gi++)
                    {
                        if (entries[i][gi] == null && !s_glyphMap.TryGetValue(keys[i][gi], out entries[i][gi]))
                            wrapped = true;
                        if (cpuShadow && shadowEntries[i][gi] == null && !s_shadowMap.TryGetValue(ShadowOf(keys[i][gi], slotOf[i][gi]), out shadowEntries[i][gi]))
                            wrapped = true;
                    }
                }
            }

            if (wrapped)
            {
                // The atlas filled up and was cleared while this layout was being made: start again on the fresh atlas
                return attempt >= 3
                    ? new GpuTextLayout(logicalW, logicalH, [], false, Volatile.Read(ref s_atlasGen))
                    : BuildLayoutCore(asset, attempt + 1, allowRaster);
            }
        }

        // Collect positioned glyph instances across all lines
        List<(GlyphEntry Entry, float OriginX, float OriginY, Slot Slot)> instances = new(Math.Max(16, (asset.Text?.Length ?? 0)));
        List<GlyphEntry?> instanceShadows = new(instances.Capacity); // per instance: its drop shadow picture
        List<int> places = new(instances.Capacity); // per instance: its place in reading order (spaces count), for the letter animation
        int placeBase = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.Length == 0)
                continue;

            float startX = LineStartX(asset, refX, m.Width[i]);
            float baseline = pad + m.Top[i] + m.Ascent[i];

            ShapedLine shaped = m.Shaped[i];
            int glyphCount = shaped.Glyphs.Length;
            for (int gi = 0; gi < glyphCount; gi++)
            {
                ShapedGlyph sg = shaped.Glyphs[gi];
                GlyphEntry entry = entries[i][gi]!;
                if (!entry.IsWhitespace)
                {
                    instances.Add((entry, startX + sg.X, baseline + sg.Y, slotOf[i][gi]));
                    instanceShadows.Add(cpuShadow ? shadowEntries[i][gi] : null);
                    places.Add(placeBase + (shaped.Rtl ? glyphCount - 1 - gi : gi)); // glyphs are in screen order; a right-to-left line is read from its right
                }
            }
            placeBase += glyphCount;
        }

        // Letter animation: what each letter does at this moment (identity for all when it is off)
        LetterMotion.State[] letterStates = asset.Letters.IsOn || asset.WordSync.IsOn ? LetterMotion.ComputeFor(asset, Math.Max(1, placeBase), px, m.MaxAscent, LetterMotion.WordsOf(asset)) : Array.Empty<LetterMotion.State>();
        LetterMotion.State StateOf(int instance) => letterStates.Length == 0 ? LetterMotion.State.Identity : letterStates[places[instance]];

        List<GpuTextQuad> quads = new(instances.Count * 3 + 4);

        // 0. Background box (behind everything, the selection highlight included)
        if (bg != null && bgCell != null)
            AddBackgroundQuads(quads, bg, bgCell, invW, invH);

        // 1. Selection highlight bars (under the letters)
        int selA = -1, selB = -1;
        float selAlpha = 150f / 255f;
        if (asset.Caret >= 0 && asset.SelectionAnchor >= 0 && asset.SelectionAnchor != asset.Caret)
        {
            selA = Math.Min(asset.Caret, asset.SelectionAnchor);
            selB = Math.Max(asset.Caret, asset.SelectionAnchor);
        }
        else if (asset.Caret < 0 && asset.HoldEnd > asset.HoldStart)
        {
            selA = asset.HoldStart; // the letters the Text Style panel works on, dimmed because the typing is over
            selB = asset.HoldEnd;
            selAlpha = 70f / 255f;
        }
        if (selB > selA)
        {
            int a = selA;
            int b = selB;
            int lineStart = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                int lineEnd = lineStart + line.Length;
                int from = Math.Max(a, lineStart);
                int to = Math.Min(b, lineEnd);
                bool breakSelected = i < lines.Length - 1 && a <= lineEnd && b > lineEnd;
                if (to > from || (breakSelected && from <= lineEnd))
                {
                    ShapedLine shaped = m.Shaped[i];
                    float startX = LineStartX(asset, refX, m.Width[i]);
                    List<(float X0, float X1)> spans = to > from
                        ? shaped.SelectionSpans(Math.Clamp(from - lineStart, 0, line.Length), Math.Clamp(to - lineStart, 0, line.Length))
                        : new List<(float X0, float X1)>();
                    if (breakSelected)
                    {
                        float lineEndX = shaped.CaretX(line.Length);
                        float quarter = m.LinePx[i] * 0.25f;
                        spans.Add(shaped.Rtl ? (lineEndX - quarter, lineEndX) : (lineEndX, lineEndX + quarter));
                    }
                    float y0 = pad + m.Top[i];
                    float y1 = y0 + m.Ascent[i] + m.Descent[i];
                    foreach ((float sx0, float sx1) in spans)
                    {
                        float x0 = startX + sx0;
                        float x1 = Math.Max(x0 + 1f, startX + sx1);
                        quads.Add(new GpuTextQuad
                        {
                            DstU0 = x0 * invW,
                            DstV0 = y0 * invH,
                            DstU1 = x1 * invW,
                            DstV1 = y1 * invH,
                            R = 0x33 / 255f,
                            G = 0x90 / 255f,
                            B = 0xFF / 255f,
                            A = selAlpha,
                            Channel = 0 | PassSelection,
                        });
                    }
                }
                lineStart = lineEnd + 1;
            }
        }

        float invAtlas = 1f / AtlasSize;

        // 2. Drop shadow pass (behind all outlines and fills)
        GpuTextQuad[]? gpuMask = null;
        float minScale = 1f; // the smallest resolution of any glyph picture, for the GPU shadow's own resolution
        foreach (Slot s in slots.Values)
            minScale = Math.Min(minScale, s.Scale);
        if (asset.Shadow)
        {
            float shadowR = ((asset.ShadowColor >> 16) & 0xFF) / 255f;
            float shadowG = ((asset.ShadowColor >> 8) & 0xFF) / 255f;
            float shadowB = (asset.ShadowColor & 0xFF) / 255f;
            float shadowColorA = ((asset.ShadowColor >> 24) & 0xFF) / 255f;
            float strength = 0f; // the strongest letter decides how strong the shadow is
            foreach (Slot s in slots.Values)
                strength = Math.Max(strength, Math.Max(s.FillA, s.Outline > 0f ? s.OutA : 0f));
            float shadowAlpha = shadowColorA * (float)asset.ShadowOpacity * strength;
            if (shadowAlpha > 0.002f)
            {
                float shadowOffX = (float)(asset.ShadowOffsetX * Supersample);
                float shadowOffY = (float)(asset.ShadowOffsetY * Supersample);
                if (gpuShadow)
                {
                    // The renderer makes the shadow from the glyph shapes themselves: the mask is every letter's fill U outline at the shadow's place (a letter's own animation alpha is its strength),
                    // the renderer grows it by the spread and blurs it. The layer only carries one quad that draws the result over the whole layer.
                    List<GpuTextQuad> mask = new(instances.Count);
                    for (int i = 0; i < instances.Count; i++)
                    {
                        (GlyphEntry me, float ox, float oy, Slot slot) = instances[i];
                        LetterMotion.State f = StateOf(i);
                        if (f.Alpha <= 0.002f)
                            continue;
                        (float x0, float y0, float x1, float y1) = GlyphRect(me, ox, oy, f, shadowOffX, shadowOffY, slot.Inv);
                        mask.Add(new GpuTextQuad
                        {
                            DstU0 = x0 * invW,
                            DstV0 = y0 * invH,
                            DstU1 = x1 * invW,
                            DstV1 = y1 * invH,
                            SrcU0 = me.InnerX * invAtlas,
                            SrcV0 = me.InnerY * invAtlas,
                            SrcU1 = (me.InnerX + me.Width) * invAtlas,
                            SrcV1 = (me.InnerY + me.Height) * invAtlas,
                            A = f.Alpha,
                            Channel = 1 | PassShadow,
                        });
                    }

                    if (mask.Count > 0)
                    {
                        gpuMask = mask.ToArray();
                        quads.Add(new GpuTextQuad
                        {
                            DstU0 = 0f,
                            DstV0 = 0f,
                            DstU1 = 1f,
                            DstV1 = 1f,
                            SrcU0 = 0f, // the shader samples the shadow picture with the Src UV: 0..1 over the whole picture
                            SrcV0 = 0f,
                            SrcU1 = 1f,
                            SrcV1 = 1f,
                            R = shadowR,
                            G = shadowG,
                            B = shadowB,
                            A = shadowAlpha,
                            Channel = 4 | PassShadow, // the finished GPU shadow picture
                        });
                    }
                }
                else
                for (int i = 0; i < instances.Count; i++)
                {
                    (_, float ox, float oy, Slot slot) = instances[i];
                    GlyphEntry? se = instanceShadows[i];
                    if (se == null || se.IsWhitespace)
                        continue;
                    LetterMotion.State f = StateOf(i);
                    if (f.Alpha <= 0.002f)
                        continue;
                    (float x0, float y0, float x1, float y1) = GlyphRect(se, ox, oy, f, shadowOffX, shadowOffY, slot.Inv);
                    quads.Add(new GpuTextQuad
                    {
                        DstU0 = x0 * invW,
                        DstV0 = y0 * invH,
                        DstU1 = x1 * invW,
                        DstV1 = y1 * invH,
                        SrcU0 = se.InnerX * invAtlas,
                        SrcV0 = se.InnerY * invAtlas,
                        SrcU1 = (se.InnerX + se.Width) * invAtlas,
                        SrcV1 = (se.InnerY + se.Height) * invAtlas,
                        R = shadowR,
                        G = shadowG,
                        B = shadowB,
                        A = shadowAlpha * f.Alpha,
                        Channel = 3 | PassShadow, // the shadow picture keeps its coverage in the B channel
                    });
                }
            }
        }

        // 3. Outline pass (behind all fills): each letter with the outline of its own look
        for (int i = 0; i < instances.Count; i++)
        {
            (GlyphEntry e, float ox, float oy, Slot slot) = instances[i];
            if (slot.Outline <= 0f || slot.OutA <= 0.002f)
                continue;
            LetterMotion.State f = StateOf(i);
            if (f.Alpha <= 0.002f)
                continue;
            (float x0, float y0, float x1, float y1) = GlyphRect(e, ox, oy, f, 0f, 0f, slot.Inv);
            quads.Add(new GpuTextQuad
            {
                DstU0 = x0 * invW,
                DstV0 = y0 * invH,
                DstU1 = x1 * invW,
                DstV1 = y1 * invH,
                SrcU0 = e.InnerX * invAtlas,
                SrcV0 = e.InnerY * invAtlas,
                SrcU1 = (e.InnerX + e.Width) * invAtlas,
                SrcV1 = (e.InnerY + e.Height) * invAtlas,
                R = slot.OutR,
                G = slot.OutG,
                B = slot.OutB,
                A = slot.OutA * f.Alpha,
                Channel = 2 | PassOutline,
            });
        }

        // 4. Fill pass (on top of outlines): each letter in the colour of its own look
        for (int i = 0; i < instances.Count; i++)
        {
            (GlyphEntry e, float ox, float oy, Slot slot) = instances[i];
            if (slot.FillA <= 0.002f)
                continue;
            LetterMotion.State f = StateOf(i);
            if (f.Alpha <= 0.002f)
                continue;
            (float x0, float y0, float x1, float y1) = GlyphRect(e, ox, oy, f, 0f, 0f, slot.Inv);
            quads.Add(new GpuTextQuad
            {
                DstU0 = x0 * invW,
                DstV0 = y0 * invH,
                DstU1 = x1 * invW,
                DstV1 = y1 * invH,
                SrcU0 = e.InnerX * invAtlas,
                SrcV0 = e.InnerY * invAtlas,
                SrcU1 = (e.InnerX + e.Width) * invAtlas,
                SrcV1 = (e.InnerY + e.Height) * invAtlas,
                R = slot.FillR,
                G = slot.FillG,
                B = slot.FillB,
                A = slot.FillA * f.Alpha,
                Channel = 1 | PassFill,
            });
        }

        // 5. Typing caret bar (on top of everything)
        if (asset.Caret >= 0)
        {
            string whole = TextSpans.NormalizeText(asset.Text);
            int index = Math.Clamp(asset.Caret, 0, whole.Length);
            int caretLine = 0, lineStart = 0;
            for (int i = 0; i < index; i++)
            {
                if (whole[i] == '\n')
                {
                    caretLine++;
                    lineStart = i + 1;
                }
            }
            caretLine = Math.Min(caretLine, lines.Length - 1);
            string current = lines[caretLine];
            int column = Math.Clamp(index - lineStart, 0, current.Length);
            float startX = LineStartX(asset, refX, m.Width[caretLine]);
            float caretX = startX + m.Shaped[caretLine].CaretX(column);
            float barWidth = Math.Max(2f, m.LinePx[caretLine] * 0.05f);
            float top = pad + m.Top[caretLine];
            float bottom = top + m.Ascent[caretLine] + m.Descent[caretLine];

            Slot caretSlot = SlotOf(m.Looks.Length == 0 ? baseLook : m.Looks[Math.Clamp(index > 0 ? index - 1 : 0, 0, m.Looks.Length - 1)]);
            quads.Add(new GpuTextQuad
            {
                DstU0 = (caretX - (barWidth / 2f)) * invW,
                DstV0 = top * invH,
                DstU1 = (caretX + (barWidth / 2f)) * invW,
                DstV1 = bottom * invH,
                R = caretSlot.FillR,
                G = caretSlot.FillG,
                B = caretSlot.FillB,
                A = Math.Max(0.85f, caretSlot.FillA),
                Channel = 0 | PassCaret,
            });
        }

        bool hasOverlap = asset.Shadow || bg != null || m.AnyOutline || asset.Caret >= 0 || asset.HoldEnd > asset.HoldStart || asset.Letters.IsOn || asset.WordSync.IsOn; // travelling letters can overlap each other
        return new GpuTextLayout(logicalW, logicalH, quads.ToArray(), hasOverlap, startGen)
        {
            ShadowMask = gpuMask,
            GpuShadow = gpuMask != null,
            ShadowBlur = gpuMask != null ? (float)Math.Clamp(asset.ShadowBlur, 0.0, MaxShadowBlur) : 0f,
            ShadowSpread = gpuMask != null ? (float)Math.Max(0.0, asset.ShadowSpread) : 0f,
            ShadowScale = Math.Clamp(Supersample * minScale, 0.5f, Supersample),
        };
    }

    /// <summary>
    /// The background box of a text: where it is in the layout (supersampled pixels) and the corner cell that draws it. The cell is a small picture of one rounded, softened corner with a 2 pixel straight
    /// middle, cut into 9 pieces when drawn (corners 1:1, edges and centre stretched from the middle), so a box of any size costs a cell the size of its corner, not of the whole box.
    /// </summary>
    private sealed record BackgroundPlan(float Left, float Top, float Right, float Bottom, int Radius, float Sigma, int Reach, int Cell, float R, float G, float B, float A)
    {
        public (int Radius, int SigmaTenths) Key => (Radius, (int)Math.Round(Sigma * 10f));

        /// <summary>Pixels of the cell from its edge to where its straight middle starts.</summary>
        public int Corner => Radius + (2 * Reach);
    }

    private static BackgroundPlan? PlanBackground(TextAsset asset, LayoutMetrics m)
    {
        if (!asset.Background)
            return null;

        float a = (((asset.BackgroundColor >> 24) & 0xFF) / 255f) * (float)asset.BackgroundOpacity;
        if (a <= 0.002f)
            return null;

        int n = m.Lines.Length;
        float left = float.MaxValue, right = float.MinValue;
        for (int i = 0; i < n; i++)
        {
            float startX = LineStartX(asset, m.RefX, m.Width[i]);
            left = Math.Min(left, startX);
            right = Math.Max(right, startX + m.Width[i]);
        }
        if (right < left)
            return null;

        float expand = (float)(asset.BackgroundExpand * Supersample);
        float top = m.Pad + m.Top[0] - expand;
        float bottom = m.Pad + m.Top[n - 1] + m.Ascent[n - 1] + m.Descent[n - 1] + expand;
        left -= expand;
        right += expand;
        if (right - left < 1f || bottom - top < 1f)
            return null;

        float sigma = (float)Math.Round(asset.BackgroundSmoothness * Supersample * 2.0) / 2f; // half pixel steps: dragging asks for a bounded set of cells
        int reach = Math.Max(1, (int)Math.Ceiling(sigma * 3f));
        int radius = (int)Math.Round(Math.Min(asset.BackgroundRadius * Supersample, Math.Min(right - left, bottom - top) * 0.5f));
        radius = Math.Max(0, radius);
        int cell = (2 * (radius + (2 * reach))) + 2;
        if (cell > AtlasSize - 8)
        {
            // a huge corner with a huge soft edge: keep the cell inside the atlas by softening less
            reach = Math.Max(1, ((AtlasSize - 10) / 2 - radius) / 2);
            sigma = Math.Min(sigma, reach / 3f);
            cell = (2 * (radius + (2 * reach))) + 2;
            if (cell > AtlasSize - 8)
            {
                radius = Math.Max(0, ((AtlasSize - 10) / 2) - (2 * reach));
                cell = (2 * (radius + (2 * reach))) + 2;
            }
        }

        return new BackgroundPlan(left, top, right, bottom, radius, sigma, reach, cell,
            ((asset.BackgroundColor >> 16) & 0xFF) / 255f, ((asset.BackgroundColor >> 8) & 0xFF) / 255f, (asset.BackgroundColor & 0xFF) / 255f, a);
    }

    /// <summary>The corner cell of a background: a rounded square (the coverage goes into the R channel like a letter's fill), blurred by the soft edge. Pure CPU work, no shared state.</summary>
    private static unsafe Baked BakeBackground(BackgroundPlan plan)
    {
        int n = plan.Cell;
        byte[] cov = new byte[n * n];
        fixed (byte* ptr = cov)
        {
            using SKSurface? surface = SKSurface.Create(new SKImageInfo(n, n, SKColorType.Alpha8, SKAlphaType.Premul), (IntPtr)ptr, n);
            if (surface != null)
            {
                SKCanvas canvas = surface.Canvas;
                canvas.Clear(SKColors.Transparent);
                using var paint = new SKPaint { IsAntialias = true, Color = SKColors.Black, Style = SKPaintStyle.Fill };
                using SKMaskFilter? blur = plan.Sigma > 0f ? SKMaskFilter.CreateBlur(SKBlurStyle.Normal, plan.Sigma) : null;
                paint.MaskFilter = blur;
                var rect = new SKRect(plan.Reach, plan.Reach, n - plan.Reach, n - plan.Reach);
                if (plan.Radius > 0)
                    canvas.DrawRoundRect(rect, plan.Radius, plan.Radius, paint);
                else
                    canvas.DrawRect(rect, paint);
                canvas.Flush();
            }
        }
        return new Baked { Left = 0, Top = 0, W = n, H = n, Bgra = PackCell(cov, [], [], n, n) };
    }

    /// <summary>Adds the quads of the background box: 3 x 3 pieces of its corner cell (or 2 x 2 when the box is too small for a middle), under everything else.</summary>
    private static void AddBackgroundQuads(List<GpuTextQuad> quads, BackgroundPlan plan, GlyphEntry cell, float invW, float invH)
    {
        float invAtlas = 1f / AtlasSize;
        int n = plan.Cell;
        int c = plan.Corner;
        float dl = plan.Left - plan.Reach, dr = plan.Right + plan.Reach;
        float dt = plan.Top - plan.Reach, db = plan.Bottom + plan.Reach;

        // (destination from, destination to, source from, source to) along one axis, in layout / cell pixels
        static List<(float D0, float D1, float S0, float S1)> Axis(float d0, float d1, int cellSize, int corner)
        {
            float total = d1 - d0;
            if (total >= 2 * corner)
            {
                return
                [
                    (d0, d0 + corner, 0f, corner),
                    (d0 + corner, d1 - corner, corner, corner + 2f),
                    (d1 - corner, d1, cellSize - corner, cellSize),
                ];
            }

            float half = total * 0.5f; // too small for a straight middle: each half shows its own side of the cell
            return
            [
                (d0, d0 + half, 0f, half),
                (d0 + half, d1, cellSize - (total - half), cellSize),
            ];
        }

        var xs = Axis(dl, dr, n, c);
        var ys = Axis(dt, db, n, c);
        foreach (var y in ys)
        {
            foreach (var x in xs)
            {
                if (x.D1 <= x.D0 || y.D1 <= y.D0)
                    continue;
                quads.Add(new GpuTextQuad
                {
                    DstU0 = x.D0 * invW,
                    DstV0 = y.D0 * invH,
                    DstU1 = x.D1 * invW,
                    DstV1 = y.D1 * invH,
                    SrcU0 = (cell.InnerX + x.S0) * invAtlas,
                    SrcV0 = (cell.InnerY + y.S0) * invAtlas,
                    SrcU1 = (cell.InnerX + x.S1) * invAtlas,
                    SrcV1 = (cell.InnerY + y.S1) * invAtlas,
                    R = plan.R,
                    G = plan.G,
                    B = plan.B,
                    A = plan.A,
                    Channel = 1 | PassBackground,
                });
            }
        }
    }

    /// <summary>A glyph picture drawn but not placed in the atlas yet: made on any thread without a lock, placed by <see cref="PlaceLocked"/>.</summary>
    private sealed class Baked
    {
        public bool IsWhitespace;
        public int Left, Top;   // top left of the picture in the glyph's own space (atlas-resolution pixels)
        public int W, H;        // size of the picture in its own pixels
        public int Scale = 1;   // how many glyph pixels one pixel of the picture covers (1 for letters, more for soft shadows)
        public byte[] Bgra = [];
    }

    private static bool GlyphBounds(SKFont font, ushort glyphId, out SKRect bounds)
    {
        ushort[] single = [glyphId];
        SKRect[] all = new SKRect[1];
        font.GetGlyphWidths(single, null, all);
        bounds = all[0];
        return bounds.Width > 0f && bounds.Height > 0f;
    }

    /// <summary>Packs coverage planes into a BGRA cell with a 1px transparent border (so linear sampling never bleeds). Empty planes stay 0.</summary>
    private static byte[] PackCell(byte[] r, byte[] g, byte[] b, int w, int h)
    {
        int padW = w + 2;
        int padH = h + 2;
        byte[] bgra = new byte[padW * padH * 4];
        for (int y = 0; y < h; y++)
        {
            int srcRow = y * w;
            int dstRow = ((y + 1) * padW + 1) * 4;
            for (int x = 0; x < w; x++)
            {
                int si = srcRow + x;
                int di = dstRow + (x * 4);
                bgra[di + 0] = b.Length > 0 ? b[si] : (byte)0; // B = shadow coverage
                bgra[di + 1] = g.Length > 0 ? g[si] : (byte)0; // G = outline coverage
                bgra[di + 2] = r.Length > 0 ? r[si] : (byte)0; // R = fill coverage
                bgra[di + 3] = 255;
            }
        }
        return bgra;
    }

    /// <summary>The letter itself: fill coverage (R) and outline coverage (G) at full resolution. Pure CPU work, no shared state.</summary>
    private static unsafe Baked BakeGlyph(GlyphKey key, float glyphPx, float glyphOutline)
    {
        using var font = new SKFont(TextShaping.TypefaceOf(key.TypefaceId), glyphPx) { Edging = SKFontEdging.Antialias, Subpixel = true };
        if (!GlyphBounds(font, key.GlyphId, out SKRect b))
            return new Baked { IsWhitespace = true };

        float margin = (float)Math.Ceiling(glyphOutline + 3f);
        int left = (int)Math.Floor(b.Left - margin);
        int top = (int)Math.Floor(b.Top - margin);
        int right = (int)Math.Ceiling(b.Right + margin);
        int bottom = (int)Math.Ceiling(b.Bottom + margin);
        int gw = Math.Clamp(right - left, 1, AtlasSize - 4);
        int gh = Math.Clamp(bottom - top, 1, AtlasSize - 4);

        ushort gid = key.GlyphId;
        using SKTextBlob? blob = SKTextBlob.Create((IntPtr)(&gid), sizeof(ushort), SKTextEncoding.GlyphId, font);
        byte[] fillCov = DrawGlyphChannel(gw, gh, blob, -left, -top, stroke: false, fillAndStroke: false, blurSigma: 0f, glyphOutline);
        byte[] outCov = glyphOutline > 0f
            ? DrawGlyphChannel(gw, gh, blob, -left, -top, stroke: true, fillAndStroke: false, blurSigma: 0f, glyphOutline)
            : [];
        return new Baked { Left = left, Top = top, W = gw, H = gh, Bgra = PackCell(fillCov, outCov, [], gw, gh) };
    }

    /// <summary>
    /// The drop shadow of a letter: the letter (with its outline) grown by the spread and blurred, drawn at 1 / Scale of the resolution. A soft shadow is smooth, so a small picture is enough
    /// (the GPU stretches it with linear filtering) and a bigger blur makes the picture cheaper, not dearer. Pure CPU work, no shared state.
    /// </summary>
    private static unsafe Baked BakeShadow(ShadowKey key, float glyphPx, float glyphOutline, float spread, float sigma)
    {
        using var font = new SKFont(TextShaping.TypefaceOf(key.TypefaceId), glyphPx) { Edging = SKFontEdging.Antialias, Subpixel = true };
        if (!GlyphBounds(font, key.GlyphId, out SKRect b))
            return new Baked { IsWhitespace = true };

        float stroke = glyphOutline + spread;
        float margin = (float)Math.Ceiling(stroke + (sigma * 3f) + 3f);
        int scale = ShadowScale(sigma);
        int left, top, gw, gh;
        while (true)
        {
            // The picture's grid is aligned to multiples of scale, so one picture pixel covers exactly scale x scale glyph pixels
            left = (int)Math.Floor((b.Left - margin) / scale) * scale;
            top = (int)Math.Floor((b.Top - margin) / scale) * scale;
            int right = (int)Math.Ceiling((b.Right + margin) / scale) * scale;
            int bottom = (int)Math.Ceiling((b.Bottom + margin) / scale) * scale;
            gw = Math.Max(1, (right - left) / scale);
            gh = Math.Max(1, (bottom - top) / scale);
            if ((gw <= AtlasSize - 4 && gh <= AtlasSize - 4) || scale >= 128)
                break;
            scale *= 2;
        }
        gw = Math.Min(gw, AtlasSize - 4);
        gh = Math.Min(gh, AtlasSize - 4);

        ushort gid = key.GlyphId;
        using SKTextBlob? blob = SKTextBlob.Create((IntPtr)(&gid), sizeof(ushort), SKTextEncoding.GlyphId, font);
        byte[] cov = DrawGlyphChannel(gw, gh, blob, -left, -top, stroke: false, fillAndStroke: stroke > 0f, blurSigma: sigma, stroke, scale);
        return new Baked { Left = left, Top = top, W = gw, H = gh, Scale = scale, Bgra = PackCell([], [], cov, gw, gh) };
    }

    /// <summary>Gives a baked picture its place in the atlas. Call with <c>s_atlasLock</c> held. When the atlas is full it is cleared and a new generation starts (callers notice by <c>s_atlasGen</c> changing).</summary>
    private static GlyphEntry PlaceLocked(Baked baked, float atlasScale)
    {
        if (baked.IsWhitespace)
            return new GlyphEntry { IsWhitespace = true };

        int padW = baked.W + 2;
        int padH = baked.H + 2;

        // Shelf pack into the 4096x4096 atlas
        if (s_shelfX + padW > AtlasSize)
        {
            s_shelfX = 0;
            s_shelfY += s_shelfH;
            s_shelfH = 0;
        }
        if (s_shelfY + padH > AtlasSize)
        {
            // Atlas is full: reset and start a new generation
            s_glyphMap.Clear();
            s_shadowMap.Clear();
            s_bgMap.Clear();
            s_glyphList.Clear();
            s_layouts.Clear();
            s_shelfX = 0;
            s_shelfY = 0;
            s_shelfH = 0;
            s_atlasGen++;
        }

        int atlasX = s_shelfX;
        int atlasY = s_shelfY;
        s_shelfX += padW;
        s_shelfH = Math.Max(s_shelfH, padH);

        float invScale = 1f / atlasScale;
        var entry = new GlyphEntry
        {
            IsWhitespace = false,
            AtlasX = atlasX,
            AtlasY = atlasY,
            PadW = padW,
            PadH = padH,
            InnerX = atlasX + 1,
            InnerY = atlasY + 1,
            Width = baked.W,
            Height = baked.H,
            RelLeft = baked.Left * invScale,
            RelTop = baked.Top * invScale,
            RelRight = (baked.Left + (baked.W * baked.Scale)) * invScale,
            RelBottom = (baked.Top + (baked.H * baked.Scale)) * invScale,
            Pixels = baked.Bgra,
        };
        s_glyphList.Add(entry);
        return entry;
    }

    /// <param name="scale">1 = the picture has the resolution of the glyph; more: the picture is 1 / scale of it. Origin, outline and blur are still given at the glyph's resolution (the canvas scale carries them over).</param>
    private static unsafe byte[] DrawGlyphChannel(int w, int h, SKTextBlob? blob, float originX, float originY, bool stroke, bool fillAndStroke, float blurSigma, float outline, int scale = 1)
    {
        byte[] result = new byte[w * h];
        if (blob == null)
            return result;

        fixed (byte* ptr = result)
        {
            using SKSurface? surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Alpha8, SKAlphaType.Premul), (IntPtr)ptr, w);
            if (surface == null)
                return result;

            SKCanvas canvas = surface.Canvas;
            canvas.Clear(SKColors.Transparent);
            if (scale != 1)
                canvas.Scale(1f / scale); // the blur sigma follows the canvas scale (CreateBlur respects the CTM)

            using var paint = new SKPaint
            {
                IsAntialias = true,
                Color = SKColors.Black,
                Style = fillAndStroke ? SKPaintStyle.StrokeAndFill : (stroke ? SKPaintStyle.Stroke : SKPaintStyle.Fill),
                StrokeWidth = (stroke || fillAndStroke) ? outline * 2f : 0f,
                StrokeJoin = SKStrokeJoin.Round,
                StrokeCap = SKStrokeCap.Round,
            };
            using SKMaskFilter? blur = blurSigma > 0f ? SKMaskFilter.CreateBlur(SKBlurStyle.Normal, blurSigma) : null;
            paint.MaskFilter = blur;

            canvas.DrawText(blob, originX, originY, paint);
            canvas.Flush();
        }
        return result;
    }

    private static (string[] Lines, int Row, int LineStart) Locate(TextAsset asset, int caret)
    {
        string[] lines = SplitLines(asset.Text);
        int index = Math.Clamp(caret, 0, lines.Sum(l => l.Length + 1) - 1);
        int row = 0, start = 0;
        while (row < lines.Length - 1 && index > start + lines[row].Length)
        {
            start += lines[row].Length + 1;
            row++;
        }
        return (lines, row, start);
    }

    /// <summary>
    /// The caret index after one step to the visual left (<paramref name="direction"/> = -1) or right (+1): in right-to-left and mixed lines the arrow keys follow the screen, not the order of the characters.
    /// At the end of a line it goes on to the neighbouring line.
    /// </summary>
    public static int MoveHorizontal(TextAsset asset, int caret, int direction)
    {
        (string[] lines, int row, int lineStart) = Locate(asset, caret);
        ShapedLine shaped = MeasureText(asset).Shaped[row]; // (shaped with the sizes of the parts of the text)

        int local = Math.Clamp(caret - lineStart, 0, lines[row].Length);
        int[] stops = shaped.VisualStops();
        int pos = Array.IndexOf(stops, local);
        if (pos < 0)
            pos = Array.IndexOf(stops, shaped.NearestIndex(shaped.CaretX(local)));

        int next = pos + (direction < 0 ? -1 : 1);
        if (next >= 0 && next < stops.Length)
            return lineStart + stops[next];

        if (direction < 0)
            return row > 0 ? lineStart - 1 : caret;
        return row < lines.Length - 1 ? lineStart + lines[row].Length + 1 : caret;
    }

    /// <summary>The caret index one line up (<paramref name="direction"/> = -1) or down (+1), as close as possible to the caret's x on the picture.</summary>
    public static int MoveVertical(TextAsset asset, int caret, int direction)
    {
        (string[] lines, int row, int lineStart) = Locate(asset, caret);
        int total = lines.Sum(l => l.Length + 1) - 1;
        int target = row + (direction < 0 ? -1 : 1);
        if (target < 0)
            return 0;
        if (target >= lines.Length)
            return total;

        LayoutMetrics m = MeasureText(asset);
        ShapedLine here = m.Shaped[row];
        ShapedLine there = m.Shaped[target];

        float x = LineOffset(asset, here.Width) + here.CaretX(Math.Clamp(caret - lineStart, 0, lines[row].Length));
        int targetStart = 0;
        for (int i = 0; i < target; i++)
            targetStart += lines[i].Length + 1;
        return targetStart + there.NearestIndex(x - LineOffset(asset, there.Width));
    }

    /// <summary>
    /// Renders a small in-memory thumbnail bitmap for the Asset Panel card (no disk IO, capped to <paramref name="maxWidth"/> x <paramref name="maxHeight"/>).
    /// </summary>
    public static unsafe WriteableBitmap? RenderThumbnail(TextAsset asset, int maxWidth = 240, int maxHeight = 135)
    {
        try
        {
            (int rawW, int rawH) = SizeOf(asset);
            if (rawW <= 0 || rawH <= 0)
                return null;

            double scale = Math.Min(1.0, Math.Min((double)maxWidth / rawW, (double)maxHeight / rawH));
            int w = Math.Max(2, (int)Math.Round(rawW * scale));
            int h = Math.Max(2, (int)Math.Round(rawH * scale));

            SKTypeface typeface = TypefaceOf(asset.FontFamily, asset.Bold, asset.Italic);
            float px = Math.Max(2f, (float)(asset.FontSize * scale));
            using var font = new SKFont(typeface, px) { Edging = SKFontEdging.Antialias, Subpixel = true };

            SKFontMetrics metrics = font.Metrics;
            float ascent = -metrics.Ascent;
            float lineHeight = (ascent + metrics.Descent + metrics.Leading) * (float)asset.LineSpacing;
            string[] lines = (asset.Text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            float outline = (float)(asset.OutlineWidth * scale);
            float pad = (float)Math.Ceiling(outline + ShadowReach(asset, (float)scale) + (px * 0.1f) + 1f);

            var wb = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
            using ILockedFramebuffer fb = wb.Lock();
            using SKSurface? surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul), fb.Address, fb.RowBytes);
            if (surface == null)
                return null;

            SKCanvas canvas = surface.Canvas;
            canvas.Clear(SKColors.Transparent);

            float x = asset.Align switch
            {
                TextAlign.Left => pad,
                TextAlign.Right => w - pad,
                _ => w / 2f,
            };

            using var fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = new SKColor(asset.Color) };
            using SKPaint? stroke = outline > 0f
                ? new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = outline * 2f, StrokeJoin = SKStrokeJoin.Round, Color = new SKColor(asset.OutlineColor) }
                : null;

            using var fonts = new GlyphFontSet(px);
            for (int i = 0; i < lines.Length; i++)
            {
                ShapedLine shaped = ShapeLine(asset, typeface, lines[i], px);
                float startX = LineStartX(asset, x, shaped.Width);
                float baseline = pad + ascent + (i * lineHeight);
                for (int pass = stroke != null ? 0 : 1; pass < 2; pass++)
                {
                    SKPaint paint = pass == 0 ? stroke! : fill;
                    foreach (ShapedGlyph sg in shaped.Glyphs)
                    {
                        ushort gid = sg.GlyphId;
                        using SKTextBlob? blob = SKTextBlob.Create((IntPtr)(&gid), sizeof(ushort), SKTextEncoding.GlyphId, fonts.Get(sg.TypefaceId));
                        if (blob != null)
                            canvas.DrawText(blob, startX + sg.X, baseline + sg.Y, paint);
                    }
                }
            }
            canvas.Flush();
            return wb;
        }
        catch
        {
            return null;
        }
    }
}
