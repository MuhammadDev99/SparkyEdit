namespace SparkyEdit.TimelinePanel.Features;

using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Text;
using Veldrid;

public sealed class TextAtlasManager : IDisposable
{
    private Texture? _atlasTex;
    private TextureView? _atlasView;
    private float _dpi = 1.0f;
    private string _cachedTitlesKey = string.Empty;
    private readonly Dictionary<string, float> _titleWidthCache = new();

    /// <summary>First atlas row of the transition names (after the 24 fixed rows and the 128 clip title rows).</summary>
    public const int TransitionRowStart = 24 + 128;

    /// <summary>Rows the transition names use. They are laid out in columns of this height, so the atlas stays as tall as the GPU's max texture size allows.</summary>
    public const int TransitionRowsPerColumn = 16;

    /// <summary>Columns of transition names (each <see cref="TransitionColumnWidth"/> px wide, see TrackLane.frag).</summary>
    public const int TransitionColumns = 3;

    /// <summary>Width of one column of names, in logical px (the four slot widths of a name fit in 331).</summary>
    public const float TransitionColumnWidth = 340.0f;

    /// <summary>How many different transition names the atlas can show at once.</summary>
    public const int TransitionSlotCount = TransitionRowsPerColumn * TransitionColumns;

    private static readonly object _transLock = new();
    private static readonly Dictionary<string, int> _transSlots = new(StringComparer.Ordinal);
    private static readonly List<string> _transNames = [];
    private int _drawnTransitionNames;

    /// <summary>
    /// The atlas slot of a transition's name (0..<see cref="TransitionSlotCount"/>-1), given out on first use; the name is drawn into the atlas by
    /// <see cref="UpdateDynamicTitles"/>. When more names are in use than there are slots, the last slot is shared.
    /// </summary>
    public static int GetTransitionSlot(string name)
    {
        lock (_transLock)
        {
            if (_transSlots.TryGetValue(name, out int slot))
                return slot;

            slot = Math.Min(_transNames.Count, TransitionSlotCount - 1);
            if (_transNames.Count < TransitionSlotCount)
            {
                _transNames.Add(name);
                _transSlots[name] = slot;
            }
            return slot;
        }
    }

    private void UpdateTransitionTitles(GraphicsDevice gd, float dpi)
    {
        string[] names;
        lock (_transLock)
        {
            if (_transNames.Count == _drawnTransitionNames)
                return;
            names = [.. _transNames];
        }

        float atlasDpi = _dpi;
        int atlasW = (int)MathF.Round(1024.0f * atlasDpi);
        int rowH = (int)MathF.Floor(32.0f * atlasDpi);
        float headerH = MathF.Floor(18.0f * atlasDpi);

        int blockH = Math.Min(names.Length, TransitionRowsPerColumn) * rowH;
        using var layer = new TextLayer(atlasW, blockH);
        using (var font = new TextStyle(10.5f * atlasDpi))
        {
            for (int t = 0; t < names.Length; t++)
            {
                int yOffset = (t % TransitionRowsPerColumn) * rowH;
                float xBase = MathF.Floor(TransitionColumnWidth * atlasDpi) * (t / TransitionRowsPerColumn);
                string title = names[t];
                // Four copies for the four widths the shader picks from (TrackLane.frag: 92 / 73 / 51 / 35 px). Each rect is exactly
                // as wide as the shader's slot and the text is centred in it, so the name is centred on the transition.
                layer.Draw(title, font, SKRect.Create(xBase, yOffset, MathF.Floor(92.0f * atlasDpi), headerH), TextAlign.CenterEllipsis);
                layer.Draw(title, font, SKRect.Create(xBase + MathF.Floor(150.0f * atlasDpi), yOffset, MathF.Floor(73.0f * atlasDpi), headerH), TextAlign.CenterEllipsis);
                layer.Draw(title, font, SKRect.Create(xBase + MathF.Floor(235.0f * atlasDpi), yOffset, MathF.Floor(51.0f * atlasDpi), headerH), TextAlign.CenterEllipsis);
                layer.Draw(title, font, SKRect.Create(xBase + MathF.Floor(295.0f * atlasDpi), yOffset, MathF.Floor(35.0f * atlasDpi), headerH), TextAlign.CenterEllipsis);
            }
        }

        int totalBytes = atlasW * blockH * 4;
        byte[] pixels = new byte[totalBytes];
        unsafe
        {
            byte* mask = layer.Mask;
            for (int i = 0, px = 0; i < totalBytes; i += 4, px++)
            {
                pixels[i] = 255;
                pixels[i + 1] = 255;
                pixels[i + 2] = 255;
                pixels[i + 3] = mask[px];
            }

            fixed (byte* ptr = pixels)
            {
                gd.UpdateTexture(_atlasTex!, (IntPtr)ptr, (uint)totalBytes, 0, (uint)(TransitionRowStart * rowH), 0, (uint)atlasW, (uint)blockH, 1, 0, 0);
            }
        }

        _drawnTransitionNames = names.Length;
    }

    public Texture? AtlasTexture => _atlasTex;
    public TextureView? AtlasView => _atlasView;

    public void Initialize(GraphicsDevice gd, ResourceFactory factory, float dpi)
    {
        Dispose();
        _dpi = dpi;
        _atlasTex = CreateCrispSegoeUiAtlas(gd, factory, dpi);
        _atlasView = factory.CreateTextureView(_atlasTex);
    }

    /// <summary>How many unique clip names the atlas holds at once (rows 24..151). Must match the shader's titleSlot range.</summary>
    public const int ClipTitleSlotCount = 128;

    private readonly List<string> _slotTitles = [];
    private readonly Dictionary<string, int> _slotByTitle = new(StringComparer.Ordinal);

    private static string ResolveClipTitle(ClipViewState cv)
    {
        string t = cv.Title;
        return string.IsNullOrWhiteSpace(t) ? ClipViewFactory.ResolveTitle(cv.Model) : t;
    }

    /// <summary>
    /// Gives every clip a row of the atlas (<see cref="ClipViewState.TitleSlot"/>), deduplicated by unique title string; any clip that does not fit gets -1.
    /// Up to <see cref="ClipTitleSlotCount"/> distinct titles every clip gets its title's row. With more distinct titles than rows the rows go to the
    /// clips that are on screen (plus any preview/dragged clip), and remaining clips reuse a slot if their title is already present.
    /// </summary>
    private void AssignTitleSlots(TimelineViewState state)
    {
        _slotTitles.Clear();
        _slotByTitle.Clear();
        int count = state.Clips.Count;
        bool overflow = false;

        for (int i = 0; i < count; i++)
        {
            ClipViewState cv = state.Clips[i];
            string title = ResolveClipTitle(cv);
            if (_slotByTitle.TryGetValue(title, out int existing))
            {
                cv.TitleSlot = existing;
            }
            else if (_slotTitles.Count < ClipTitleSlotCount)
            {
                int slot = _slotTitles.Count;
                _slotTitles.Add(title);
                _slotByTitle[title] = slot;
                cv.TitleSlot = slot;
            }
            else
            {
                cv.TitleSlot = -1;
                overflow = true;
            }
        }

        if (!overflow)
            return;

        // More than ClipTitleSlotCount distinct titles: prioritize on-screen and preview clips.
        _slotTitles.Clear();
        _slotByTitle.Clear();

        float zoom = Math.Max(0.0001f, state.Zoom);
        float pad = 100.0f / zoom;
        float minFrame = (state.ScrollOffsetX / zoom) - pad;
        float maxFrame = ((state.ScrollOffsetX + state.ViewportWidth) / zoom) + pad;

        for (int i = 0; i < count; i++)
        {
            ClipViewState cv = state.Clips[i];
            cv.TitleSlot = -1;

            int start = cv.IsPreview ? cv.StartFramePreview : cv.Model.Start;
            int end = cv.IsPreview ? cv.EndFramePreview : cv.Model.End;
            if (!cv.IsPreview && (end < minFrame || start > maxFrame))
                continue;

            string title = ResolveClipTitle(cv);
            if (_slotByTitle.TryGetValue(title, out int existing))
            {
                cv.TitleSlot = existing;
            }
            else if (_slotTitles.Count < ClipTitleSlotCount)
            {
                int slot = _slotTitles.Count;
                _slotTitles.Add(title);
                _slotByTitle[title] = slot;
                cv.TitleSlot = slot;
            }
        }

        // Second pass: let any remaining off-screen clip reuse a slot if its title is already in the atlas.
        for (int i = 0; i < count; i++)
        {
            ClipViewState cv = state.Clips[i];
            if (cv.TitleSlot >= 0)
                continue;

            string title = ResolveClipTitle(cv);
            if (_slotByTitle.TryGetValue(title, out int existing))
                cv.TitleSlot = existing;
        }
    }

    public void UpdateDynamicTitles(GraphicsDevice gd, TimelineViewState state, float dpi)
    {
        if (_atlasTex == null)
            return;

        UpdateTransitionTitles(gd, _dpi);

        int atlasW = (int)MathF.Round(1024.0f * _dpi);
        int rowH = (int)MathF.Floor(32.0f * _dpi);
        float headerH = MathF.Floor(18.0f * _dpi);

        AssignTitleSlots(state);

        // Avoid re-rendering if the deduplicated title set (and row order) hasn't changed
        var sb = new StringBuilder();
        for (int k = 0; k < _slotTitles.Count; k++)
        {
            sb.Append(k).Append('\0').Append(_slotTitles[k]).Append('\0');
        }
        string key = sb.ToString();
        if (key != _cachedTitlesKey)
        {
            _cachedTitlesKey = key;

            int titleCount = _slotTitles.Count;
            if (titleCount > 0)
            {
                int blockH = titleCount * rowH;
                using var layer = new TextLayer(atlasW, blockH);
                using (var font = new TextStyle(10.5f * _dpi))
                {
                    for (int k = 0; k < titleCount; k++)
                    {
                        string title = _slotTitles[k];
                        layer.Draw(title, font, SKRect.Create(0, k * rowH, atlasW, headerH), TextAlign.Left);
                        _titleWidthCache[title] = font.Measure(title);
                    }
                }

                // White RGB + text coverage as alpha (the shader tints/blends it)
                int totalBytes = atlasW * blockH * 4;
                byte[] pixels = new byte[totalBytes];
                unsafe
                {
                    byte* mask = layer.Mask;
                    for (int i = 0, px = 0; i < totalBytes; i += 4, px++)
                    {
                        pixels[i] = 255;
                        pixels[i + 1] = 255;
                        pixels[i + 2] = 255;
                        pixels[i + 3] = mask[px];
                    }

                    fixed (byte* ptr = pixels)
                    {
                        gd.UpdateTexture(
                            _atlasTex,
                            (IntPtr)ptr,
                            (uint)totalBytes,
                            0,
                            (uint)(24 * rowH),
                            0,
                            (uint)atlasW,
                            (uint)blockH,
                            1,
                            0,
                            0
                        );
                    }
                }
            }
        }

        // Populate cached TitleWidth on all clips after updating the atlas/cache so new titles get their width on the first frame
        for (int i = 0; i < state.Clips.Count; i++)
        {
            var cv = state.Clips[i];
            string t = ResolveClipTitle(cv);
            if (_titleWidthCache.TryGetValue(t, out float cachedW))
                cv.TitleWidth = cachedW;
        }
    }

    private static unsafe Texture CreateCrispSegoeUiAtlas(
        GraphicsDevice gd,
        ResourceFactory factory,
        float dpi
    )
    {
        int rowH = (int)MathF.Floor(32.0f * dpi);
        int atlasW = (int)MathF.Round(1024.0f * dpi);
        int atlasH = (TransitionRowStart + TransitionRowsPerColumn) * rowH;
        float headerH = MathF.Floor(18.0f * dpi);

        using var textLayer = new TextLayer(atlasW, atlasH);
        using var bmp = new SKBitmap(new SKImageInfo(atlasW, atlasH, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var g = new SKCanvas(bmp))
        {
            g.Clear(SKColors.Black);

            using var font = new TextStyle(10.5f * dpi);
            using var whiteBrush = new SKPaint { Color = SKColors.White, IsAntialias = true, Style = SKPaintStyle.Fill };
            using var redBrush = new SKPaint { Color = new SKColor(240, 70, 70), IsAntialias = true, Style = SKPaintStyle.Fill };
            using var blackBrush = new SKPaint { Color = SKColors.Black, IsAntialias = true, Style = SKPaintStyle.Fill };
            using var iconPen = new SKPaint
            {
                Color = SKColors.White,
                StrokeWidth = Math.Max(1.0f, MathF.Round(1.35f * dpi)),
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeCap = SKStrokeCap.Round,
                StrokeJoin = SKStrokeJoin.Round,
            };

            // ROWS 0..17: Clip type icons (two rows per type; type 8 = Particles sits in rows 16 / 17, which nothing else uses)
            for (int type = 0; type < 9; type++)
                for (int var = 0; var < 2; var++)
                {
                    int row = (type * 2) + var;
                    int yOffset = row * rowH;
                    float iconX = MathF.Round(1.0f * dpi);
                    float iconY = yOffset + MathF.Round((headerH - (12.0f * dpi)) * 0.5f);

                    if (type == 0) // Video
                    {
                        using var bodyPath = new SKPath();
                        float bx = iconX + MathF.Round(1.0f * dpi),
                            by = iconY + MathF.Round(2.0f * dpi),
                            bw = 8.5f * dpi,
                            bh = 8.0f * dpi,
                            r = 1.6f * dpi;
                        bodyPath.AddRoundRect(SKRect.Create(bx, by, bw, bh), r, r);
                        g.DrawPath(bodyPath, whiteBrush);

                        using var lensPath = new SKPath();
                        lensPath.AddPoly([
                            new SKPoint(iconX + (10.0f * dpi), iconY + (3.8f * dpi)),
                            new SKPoint(iconX + (14.0f * dpi), iconY + (1.2f * dpi)),
                            new SKPoint(iconX + (14.0f * dpi), iconY + (10.8f * dpi)),
                            new SKPoint(iconX + (10.0f * dpi), iconY + (8.2f * dpi)),
                        ], close: true);
                        g.DrawPath(lensPath, whiteBrush);
                        g.DrawOval(
                            SKRect.Create(iconX + (2.5f * dpi), iconY + (3.5f * dpi), 2.2f * dpi, 2.2f * dpi),
                            redBrush
                        );
                    }
                    else if (type == 1) // Audio
                    {
                        float[] barHeights = [4.5f, 9.0f, 12.0f, 8.0f, 5.0f];
                        float barW = MathF.Round(1.5f * dpi);
                        float gap = 2.4f * dpi;
                        float startWaveX = iconX + (1.8f * dpi);
                        float centerY = iconY + (6.0f * dpi);

                        for (int b = 0; b < 5; b++)
                        {
                            float bh = barHeights[b] * dpi;
                            float bx = startWaveX + (b * gap);
                            float by = centerY - (bh * 0.5f);

                            using var barPath = new SKPath();
                            barPath.AddRoundRect(SKRect.Create(bx, by, barW, bh), barW * 0.5f, barW * 0.5f);
                            g.DrawPath(barPath, whiteBrush);
                        }
                    }
                    else if (type == 2) // Image
                    {
                        g.DrawRect(
                            SKRect.Create(iconX + (0.8f * dpi), iconY + (1.2f * dpi), 12.0f * dpi, 9.2f * dpi),
                            iconPen
                        );
                        g.DrawOval(
                            SKRect.Create(iconX + (8.5f * dpi), iconY + (2.6f * dpi), 2.2f * dpi, 2.2f * dpi),
                            whiteBrush
                        );

                        using var m1 = new SKPath();
                        m1.AddPoly([
                            new SKPoint(iconX + (2.0f * dpi), iconY + (9.4f * dpi)),
                            new SKPoint(iconX + (5.5f * dpi), iconY + (4.8f * dpi)),
                            new SKPoint(iconX + (8.8f * dpi), iconY + (9.4f * dpi)),
                        ], close: true);
                        g.DrawPath(m1, whiteBrush);

                        using var m2 = new SKPath();
                        m2.AddPoly([
                            new SKPoint(iconX + (7.4f * dpi), iconY + (9.4f * dpi)),
                            new SKPoint(iconX + (10.0f * dpi), iconY + (6.0f * dpi)),
                            new SKPoint(iconX + (11.8f * dpi), iconY + (9.4f * dpi)),
                        ], close: true);
                        g.DrawPath(m2, whiteBrush);
                    }
                    else if (type == 3) // Text
                    {
                        g.DrawRect(SKRect.Create(iconX + (2.0f * dpi), iconY + (1.2f * dpi), 11.5f * dpi, 2.5f * dpi), whiteBrush);
                        g.DrawRect(SKRect.Create(iconX + (6.4f * dpi), iconY + (3.4f * dpi), 2.8f * dpi, 7.8f * dpi), whiteBrush);
                        g.DrawRect(SKRect.Create(iconX + (4.8f * dpi), iconY + (9.8f * dpi), 6.0f * dpi, 1.5f * dpi), whiteBrush);
                    }
                    else if (type == 4) // 3D
                    {
                        float cx = iconX + (7.5f * dpi);
                        float cy = iconY + (6.0f * dpi);
                        SKPoint c = new(cx, cy),
                            top = new(cx, cy - (4.8f * dpi)),
                            left = new(cx - (4.8f * dpi), cy - (2.4f * dpi)),
                            right = new(cx + (4.8f * dpi), cy - (2.4f * dpi));
                        SKPoint bottom = new(cx, cy + (4.8f * dpi)),
                            bLeft = new(cx - (4.8f * dpi), cy + (2.4f * dpi)),
                            bRight = new(cx + (4.8f * dpi), cy + (2.4f * dpi));

                        using var hex = new SKPath();
                        hex.AddPoly([top, right, bRight, bottom, bLeft, left], close: true);
                        g.DrawPath(hex, iconPen);
                        g.DrawLine(c, bottom, iconPen);
                        g.DrawLine(c, left, iconPen);
                        g.DrawLine(c, right, iconPen);
                    }
                    else if (type == 5) // Adjustment
                    {
                        var adjRect = SKRect.Create(iconX + (2.0f * dpi), iconY + (1.0f * dpi), 10.5f * dpi, 10.5f * dpi);
                        g.DrawOval(adjRect, iconPen);
                        using var pie = new SKPath();
                        pie.MoveTo(adjRect.MidX, adjRect.MidY);
                        pie.ArcTo(adjRect, 90, 180, false);
                        pie.Close();
                        g.DrawPath(pie, whiteBrush);
                        g.DrawLine(iconX + (7.25f * dpi), iconY + (1.0f * dpi), iconX + (7.25f * dpi), iconY + (11.5f * dpi), iconPen);
                    }
                    else if (type == 6) // Sequence
                    {
                        g.DrawRect(SKRect.Create(iconX + (0.8f * dpi), iconY + (1.2f * dpi), 12.0f * dpi, 9.2f * dpi), iconPen);
                        g.DrawRect(SKRect.Create(iconX + (2.2f * dpi), iconY + (2.8f * dpi), 5.4f * dpi, 2.4f * dpi), whiteBrush);
                        g.DrawRect(SKRect.Create(iconX + (8.2f * dpi), iconY + (2.8f * dpi), 3.2f * dpi, 2.4f * dpi), whiteBrush);
                        g.DrawRect(SKRect.Create(iconX + (2.2f * dpi), iconY + (6.0f * dpi), 3.4f * dpi, 2.4f * dpi), whiteBrush);
                        g.DrawRect(SKRect.Create(iconX + (6.2f * dpi), iconY + (6.0f * dpi), 5.2f * dpi, 2.4f * dpi), whiteBrush);
                    }
                    else if (type == 8) // Particles: three soft puffs rising
                    {
                        g.DrawOval(SKRect.Create(iconX + (1.0f * dpi), iconY + (5.6f * dpi), 6.4f * dpi, 6.4f * dpi), whiteBrush);
                        g.DrawOval(SKRect.Create(iconX + (6.2f * dpi), iconY + (3.6f * dpi), 5.0f * dpi, 5.0f * dpi), whiteBrush);
                        g.DrawOval(SKRect.Create(iconX + (8.6f * dpi), iconY + (8.0f * dpi), 4.0f * dpi, 4.0f * dpi), whiteBrush);
                        g.DrawOval(SKRect.Create(iconX + (4.0f * dpi), iconY + (0.6f * dpi), 3.0f * dpi, 3.0f * dpi), whiteBrush);
                    }
                    else // Vector
                    {
                        float cx = iconX + (7.5f * dpi);
                        float cy = yOffset + (headerH * 0.5f);
                        float s = (12.5f / 20.0f) * dpi;
                        SKPoint P(float px, float py) =>
                            new(cx + ((px - 12.0f) * s), cy + ((py - 12.0f) * s));

                        using var nib = new SKPath();
                        nib.AddPoly([P(2f, 2f), P(16.5f, 5.5f), P(18f, 13f), P(13f, 18f), P(5.5f, 16.5f)], close: true);
                        g.DrawPath(nib, whiteBrush);

                        using var collar = new SKPath();
                        collar.AddPoly([P(13.8f, 18.8f), P(18.8f, 13.8f), P(21.4f, 16.4f), P(16.4f, 21.4f)], close: true);
                        g.DrawPath(collar, whiteBrush);

                        using var slitPen = new SKPaint
                        {
                            Color = SKColors.Black,
                            StrokeWidth = Math.Max(1.0f, 1.25f * dpi),
                            IsAntialias = true,
                            Style = SKPaintStyle.Stroke,
                        };
                        g.DrawLine(P(2.2f, 2.2f), P(10.2f, 10.2f), slitPen);
                        float holeR = 1.15f * s;
                        SKPoint hc = P(11.0f, 11.0f);
                        g.DrawOval(SKRect.Create(hc.X - holeR, hc.Y - holeR, holeR * 2, holeR * 2), blackBrush);
                    }
                }

            // ROW 20: Tabular digits & glyphs (the old "Clip #" label at x = 92 is gone: see ROW 19)
            int digitRowY = 20 * rowH;
            float charW = MathF.Floor(7.0f * dpi);

            for (int d = 0; d < 10; d++)
                textLayer.Draw(d.ToString(), font, SKRect.Create(d * charW, digitRowY, charW, headerH), TextAlign.Center);

            textLayer.Draw("%", font, SKRect.Create(MathF.Floor(70.0f * dpi), digitRowY, MathF.Floor(8.5f * dpi), headerH), TextAlign.Center);
            textLayer.Draw("(", font, SKRect.Create(MathF.Floor(79.0f * dpi), digitRowY, MathF.Floor(5.0f * dpi), headerH), TextAlign.Center);
            textLayer.Draw(")", font, SKRect.Create(MathF.Floor(84.0f * dpi), digitRowY, MathF.Floor(5.0f * dpi), headerH), TextAlign.Center);
            // ROW 19: the label of a clip that has no name row (shader: UnknownTitleW wide, from x = 0)
            textLayer.Draw("Unknown", font, SKRect.Create(0, 19 * rowH, MathF.Floor(56.0f * dpi), headerH), TextAlign.Left);
            textLayer.Draw(":", font, SKRect.Create(MathF.Floor(130.0f * dpi), digitRowY, MathF.Floor(5.0f * dpi), headerH), TextAlign.Center);
            // Ruler unit glyphs ("5s", "12f"): x offsets must match TrackLane.frag (item 36)
            textLayer.Draw("s", font, SKRect.Create(MathF.Floor(136.0f * dpi), digitRowY, MathF.Floor(6.0f * dpi), headerH), TextAlign.Center);
            textLayer.Draw("f", font, SKRect.Create(MathF.Floor(143.0f * dpi), digitRowY, MathF.Floor(5.0f * dpi), headerH), TextAlign.Center);

            // ROW 21: Status badge icons
            int badgeRowY = 21 * rowH;
            float badgeCenterY = badgeRowY + (headerH * 0.5f);

            // 1. Linked badge (Restored original AddSvgArc)
            {
                float cx = MathF.Floor(16.0f * dpi) * 0.5f; // centre of badge slot 0 (slot width = floor(16 * dpi), as in TrackLane.frag)
                float s = (15.5f / 24.0f) * dpi;
                float r = 5.0f * s;

                SKPoint T(float x, float y) =>
                    new(cx + ((x - 12.0f) * s), badgeCenterY + ((y - 12.0f) * s));

                using (var topRight = new SKPath())
                {
                    SKPoint p0 = T(10.0f, 13.0f);
                    SKPoint p1 = T(17.5f, 13.5f);
                    SKPoint p2 = T(20.5f, 10.5f);
                    SKPoint p3 = T(13.5f, 3.5f);
                    SKPoint p4 = T(11.5f, 5.5f);

                    topRight.MoveTo(p0);
                    AddSvgArc(topRight, p0, p1, r);
                    topRight.LineTo(p2);
                    AddSvgArc(topRight, p2, p3, r);
                    topRight.LineTo(p4);

                    g.DrawPath(topRight, iconPen);
                }

                using (var bottomLeft = new SKPath())
                {
                    SKPoint q0 = T(14.0f, 11.0f);
                    SKPoint q1 = T(6.5f, 10.5f);
                    SKPoint q2 = T(3.5f, 13.5f);
                    SKPoint q3 = T(10.5f, 20.5f);
                    SKPoint q4 = T(12.5f, 18.5f);

                    bottomLeft.MoveTo(q0);
                    AddSvgArc(bottomLeft, q0, q1, r);
                    bottomLeft.LineTo(q2);
                    AddSvgArc(bottomLeft, q2, q3, r);
                    bottomLeft.LineTo(q4);

                    g.DrawPath(bottomLeft, iconPen);
                }
            }

            // 2. Grouped badge
            {
                float gx = MathF.Floor(16.0f * dpi) + MathF.Round(2.0f * dpi); // slot 1
                float gy = badgeRowY + MathF.Round((headerH - (10.5f * dpi)) * 0.5f);
                float sqSize = 7.0f * dpi;
                float sqR = 1.6f * dpi;

                using var backSq = CreateRoundedRectPath(gx, gy, sqSize, sqSize, sqR);
                g.DrawPath(backSq, iconPen);

                using var frontSq = CreateRoundedRectPath(gx + (3.0f * dpi), gy + (3.0f * dpi), sqSize, sqSize, sqR);
                g.DrawPath(frontSq, blackBrush);
                g.DrawPath(frontSq, iconPen);
            }

            // 3. Reversed badge
            {
                float rx = (2.0f * MathF.Floor(16.0f * dpi)) + MathF.Round(2.5f * dpi); // slot 2
                float ry = badgeCenterY;
                using var c1 = new SKPath();
                c1.MoveTo(rx + (4.5f * dpi), ry - (3.8f * dpi));
                c1.LineTo(rx + (1.2f * dpi), ry);
                c1.LineTo(rx + (4.5f * dpi), ry + (3.8f * dpi));
                g.DrawPath(c1, iconPen);

                using var c2 = new SKPath();
                c2.MoveTo(rx + (9.5f * dpi), ry - (3.8f * dpi));
                c2.LineTo(rx + (6.2f * dpi), ry);
                c2.LineTo(rx + (9.5f * dpi), ry + (3.8f * dpi));
                g.DrawPath(c2, iconPen);
            }

            // 4. FX Disabled badge
            {
                float fxSlotX = 3.0f * MathF.Floor(16.0f * dpi); // slot 3
                float boxW = 15.0f * dpi;
                float boxH = 14.0f * dpi;
                float boxX = fxSlotX + MathF.Round((MathF.Floor(16.0f * dpi) - boxW) * 0.5f);
                float boxY = badgeRowY + MathF.Round((headerH - boxH) * 0.5f);

                using var fxFont = new TextStyle(Math.Max(10.0f, 11.0f * dpi), italic: true);
                textLayer.Draw("fx", fxFont, SKRect.Create(boxX, boxY, boxW, boxH), TextAlign.Center);
                using var slashPen = new SKPaint
                {
                    Color = SKColors.White,
                    StrokeWidth = Math.Max(1.25f, MathF.Round(1.5f * dpi)),
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                };
                g.DrawLine(
                    boxX + (1.0f * dpi),
                    boxY + (1.5f * dpi),
                    boxX + boxW - (1.0f * dpi),
                    boxY + boxH - (1.5f * dpi),
                    slashPen
                );
            }

            // 5. Locked-in-the-viewers badge: a padlock (slot 4, after the fx badge; TrackLane.frag reads it at 4 * icon width)
            {
                float lockCx = (4.0f * MathF.Floor(16.0f * dpi)) + (MathF.Floor(16.0f * dpi) * 0.5f); // slot 4
                float bodyW = 9.0f * dpi;
                float bodyH = 6.5f * dpi;
                float bodyX = lockCx - (bodyW * 0.5f);
                float bodyY = badgeCenterY - (0.2f * dpi);
                using var lockBody = CreateRoundedRectPath(bodyX, bodyY, bodyW, bodyH, 1.2f * dpi);
                g.DrawPath(lockBody, whiteBrush);

                float shackleW = 5.8f * dpi;
                float shackleTop = bodyY - (4.8f * dpi);
                float shackleArcH = shackleW; // a half circle on top of two short legs
                using var shackle = new SKPath();
                shackle.AddArc(SKRect.Create(lockCx - (shackleW * 0.5f), shackleTop, shackleW, shackleArcH), 180, 180);
                g.DrawPath(shackle, iconPen);
                float legTop = shackleTop + (shackleArcH * 0.5f);
                g.DrawLine(lockCx - (shackleW * 0.5f), legTop, lockCx - (shackleW * 0.5f), bodyY, iconPen);
                g.DrawLine(lockCx + (shackleW * 0.5f), legTop, lockCx + (shackleW * 0.5f), bodyY, iconPen);
            }

            // 6. Speed Ramp time-warp badge (slot 5, after the lock; TrackLane.frag reads it at 5 * icon width): a speed curve, slow then fast then slow
            {
                float wx = (5.0f * MathF.Floor(16.0f * dpi)) + MathF.Round(2.5f * dpi);
                float wy = badgeCenterY;
                using var curve = new SKPath();
                curve.MoveTo(wx + (0.8f * dpi), wy + (3.8f * dpi));
                curve.CubicTo(wx + (6.0f * dpi), wy + (3.8f * dpi), wx + (4.8f * dpi), wy - (3.8f * dpi), wx + (10.0f * dpi), wy - (3.8f * dpi));
                g.DrawPath(curve, iconPen);
            }

            // ROW 22: Custom clip icon (< / >)
            {
                int customRowY = 22 * rowH;
                float iconX = MathF.Round(1.0f * dpi);
                float iconY = customRowY + MathF.Round((headerH - (12.0f * dpi)) * 0.5f);

                using var leftChev = new SKPath();
                leftChev.MoveTo(iconX + (5.2f * dpi), iconY + (2.2f * dpi));
                leftChev.LineTo(iconX + (1.6f * dpi), iconY + (6.0f * dpi));
                leftChev.LineTo(iconX + (5.2f * dpi), iconY + (9.8f * dpi));
                g.DrawPath(leftChev, iconPen);

                using var rightChev = new SKPath();
                rightChev.MoveTo(iconX + (9.8f * dpi), iconY + (2.2f * dpi));
                rightChev.LineTo(iconX + (13.4f * dpi), iconY + (6.0f * dpi));
                rightChev.LineTo(iconX + (9.8f * dpi), iconY + (9.8f * dpi));
                g.DrawPath(rightChev, iconPen);

                g.DrawLine(iconX + (8.6f * dpi), iconY + (1.8f * dpi), iconX + (6.4f * dpi), iconY + (10.2f * dpi), iconPen);
            }

            // ROW 23: Template layout icon (rounded frame divided into 3 panes)
            {
                int templateRowY = 23 * rowH;
                float iconX = MathF.Round(1.0f * dpi);
                float iconY = templateRowY + MathF.Round((headerH - (12.0f * dpi)) * 0.5f);

                using var frame = CreateRoundedRectPath(iconX + (1.5f * dpi), iconY + (1.0f * dpi), 12.0f * dpi, 10.0f * dpi, 1.6f * dpi);
                g.DrawPath(frame, iconPen);
                g.DrawLine(iconX + (6.0f * dpi), iconY + (1.0f * dpi), iconX + (6.0f * dpi), iconY + (11.0f * dpi), iconPen);
                g.DrawLine(iconX + (6.0f * dpi), iconY + (6.0f * dpi), iconX + (13.5f * dpi), iconY + (6.0f * dpi), iconPen);
            }
        }

        byte* ptr = (byte*)bmp.GetPixels();
        int totalBytes = atlasW * atlasH * 4;
        byte* textMask = textLayer.Mask;
        for (int i = 0, px = 0; i < totalBytes; i += 4, px++)
        {
            // icons come from the Skia bitmap, text from the Skia coverage mask
            byte lum = (byte)Math.Max(textMask[px], Math.Max(ptr[i], Math.Max(ptr[i + 1], ptr[i + 2])));
            ptr[i] = 255;
            ptr[i + 1] = 255;
            ptr[i + 2] = 255;
            ptr[i + 3] = lum;
        }

        Texture tex = factory.CreateTexture(
            new TextureDescription(
                (uint)atlasW,
                (uint)atlasH,
                1,
                1,
                1,
                PixelFormat.B8_G8_R8_A8_UNorm,
                TextureUsage.Sampled,
                TextureType.Texture2D
            )
        );

        gd.UpdateTexture(
            tex,
            (IntPtr)ptr,
            (uint)totalBytes,
            0,
            0,
            0,
            (uint)atlasW,
            (uint)atlasH,
            1,
            0,
            0
        );
        return tex;
    }

    private static SKPath CreateRoundedRectPath(float x, float y, float w, float h, float r)
    {
        var path = new SKPath();
        path.AddRoundRect(SKRect.Create(x, y, w, h), r, r);
        return path;
    }

    private static void AddSvgArc(SKPath path, SKPoint start, SKPoint end, float r)
    {
        double dx2 = (start.X - end.X) / 2.0;
        double dy2 = (start.Y - end.Y) / 2.0;
        double dSq = dx2 * dx2 + dy2 * dy2;
        double rSq = r * r;

        if (dSq > rSq)
        {
            r = (float)Math.Sqrt(dSq);
            rSq = r * r;
        }

        double coef = -Math.Sqrt(Math.Max(0.0, (rSq - dSq) / dSq));
        double cxp = coef * dy2;
        double cyp = coef * -dx2;

        double cx = cxp + (start.X + end.X) / 2.0;
        double cy = cyp + (start.Y + end.Y) / 2.0;

        double theta1 = Math.Atan2(start.Y - cy, start.X - cx);
        double dtheta = Math.Atan2(end.Y - cy, end.X - cx) - theta1;

        if (dtheta > 0)
            dtheta -= 2 * Math.PI;

        const int steps = 12;
        for (int i = 1; i <= steps; i++)
        {
            double t = theta1 + (dtheta * i / steps);
            path.LineTo((float)(cx + r * Math.Cos(t)), (float)(cy + r * Math.Sin(t)));
        }
    }

    public void Dispose()
    {
        _atlasView?.Dispose();
        _atlasTex?.Dispose();
        _atlasView = null;
        _atlasTex = null;
        _cachedTitlesKey = string.Empty;
        _drawnTransitionNames = 0;
        _titleWidthCache.Clear();
    }
}