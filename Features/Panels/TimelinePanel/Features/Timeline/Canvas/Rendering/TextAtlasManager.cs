namespace SparkyEdit.TimelinePanel.Features;

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.Versioning;
using System.Text;
using Veldrid;

[SupportedOSPlatform("windows")]
public sealed class TextAtlasManager : IDisposable
{
    private Texture? _atlasTex;
    private TextureView? _atlasView;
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

        int atlasW = (int)MathF.Round(1024.0f * dpi);
        int rowH = (int)MathF.Round(32.0f * dpi);
        float headerH = MathF.Round(18.0f * dpi);

        int blockH = Math.Min(names.Length, TransitionRowsPerColumn) * rowH;
        using var layer = new TextLayer(atlasW, blockH);
        using (var font = new TextStyle(10.5f * dpi))
        {
            for (int t = 0; t < names.Length; t++)
            {
                int yOffset = (t % TransitionRowsPerColumn) * rowH;
                float xBase = MathF.Floor(TransitionColumnWidth * dpi) * (t / TransitionRowsPerColumn);
                string title = names[t];
                // Four copies for the four widths the shader picks from (TrackLane.frag: 92 / 73 / 51 / 35 px). Each rect is exactly
                // as wide as the shader's slot and the text is centred in it, so the name is centred on the transition.
                layer.Draw(title, font, new RectangleF(xBase, yOffset, MathF.Floor(92.0f * dpi), headerH), TextAlign.CenterEllipsis);
                layer.Draw(title, font, new RectangleF(xBase + MathF.Floor(150.0f * dpi), yOffset, MathF.Floor(73.0f * dpi), headerH), TextAlign.CenterEllipsis);
                layer.Draw(title, font, new RectangleF(xBase + MathF.Floor(235.0f * dpi), yOffset, MathF.Floor(51.0f * dpi), headerH), TextAlign.CenterEllipsis);
                layer.Draw(title, font, new RectangleF(xBase + MathF.Floor(295.0f * dpi), yOffset, MathF.Floor(35.0f * dpi), headerH), TextAlign.CenterEllipsis);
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
        _atlasTex = CreateCrispSegoeUiAtlas(gd, factory, dpi);
        _atlasView = factory.CreateTextureView(_atlasTex);
    }

    /// <summary>How many clip names the atlas holds at once (rows 24..151). Must match the shader's titleSlot range.</summary>
    public const int ClipTitleSlotCount = 128;

    private readonly List<ClipViewState> _titled = [];

    /// <summary>
    /// Gives every clip that has to show its name a row of the atlas (<see cref="ClipViewState.TitleSlot"/>); the others get -1.
    /// Up to <see cref="ClipTitleSlotCount"/> clips every clip keeps the row of its index (nothing moves while scrolling). With more clips than rows the
    /// rows go to the clips that are on screen (plus the one being dragged), so a clip further along the timeline still shows its name.
    /// </summary>
    private void AssignTitleSlots(TimelineViewState state)
    {
        _titled.Clear();
        int count = state.Clips.Count;

        if (count <= ClipTitleSlotCount)
        {
            for (int i = 0; i < count; i++)
            {
                state.Clips[i].TitleSlot = i;
                _titled.Add(state.Clips[i]);
            }
            return;
        }

        float zoom = Math.Max(0.0001f, state.Zoom);
        float pad = 100.0f / zoom;
        float minFrame = (state.ScrollOffsetX / zoom) - pad;
        float maxFrame = ((state.ScrollOffsetX + state.ViewportWidth) / zoom) + pad;

        for (int i = 0; i < count; i++)
        {
            ClipViewState cv = state.Clips[i];
            cv.TitleSlot = -1;
            if (_titled.Count >= ClipTitleSlotCount)
                continue;

            int start = cv.IsPreview ? cv.StartFramePreview : cv.Model.Start;
            int end = cv.IsPreview ? cv.EndFramePreview : cv.Model.End;
            if (cv.IsPreview || (end >= minFrame && start <= maxFrame))
            {
                cv.TitleSlot = _titled.Count;
                _titled.Add(cv);
            }
        }
    }

    public void UpdateDynamicTitles(GraphicsDevice gd, TimelineViewState state, float dpi)
    {
        if (_atlasTex == null)
            return;

        UpdateTransitionTitles(gd, dpi);

        int atlasW = (int)MathF.Round(1024.0f * dpi);
        int rowH = (int)MathF.Round(32.0f * dpi);
        float headerH = MathF.Round(18.0f * dpi);

        AssignTitleSlots(state);

        // Populate cached TitleWidth on all clips
        for (int i = 0; i < state.Clips.Count; i++)
        {
            var cv = state.Clips[i];
            string t = cv.Title;
            if (string.IsNullOrWhiteSpace(t))
                t = ClipViewFactory.ResolveTitle(cv.Model);

            if (_titleWidthCache.TryGetValue(t, out float cachedW))
                cv.TitleWidth = cachedW;
        }

        // Avoid re-rendering if title set (and the row each one sits in) hasn't changed
        var sb = new StringBuilder();
        for (int k = 0; k < _titled.Count; k++)
        {
            sb.Append(k).Append(':').Append(_titled[k].Title).Append(';');
        }
        string key = sb.ToString();
        if (key == _cachedTitlesKey)
            return;
        _cachedTitlesKey = key;

        int titleCount = _titled.Count;
        if (titleCount == 0)
            return;

        int blockH = titleCount * rowH;
        using var layer = new TextLayer(atlasW, blockH);
        using (var font = new TextStyle(10.5f * dpi))
        {
            for (int k = 0; k < titleCount; k++)
            {
                var cv = _titled[k];
                string title = cv.Title;
                if (string.IsNullOrWhiteSpace(title))
                    title = ClipViewFactory.ResolveTitle(cv.Model);

                layer.Draw(title, font, new RectangleF(0, k * rowH, atlasW, headerH), TextAlign.Left);
                float measuredW = font.Measure(title);
                _titleWidthCache[title] = measuredW;
                cv.TitleWidth = measuredW;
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

    private static unsafe Texture CreateCrispSegoeUiAtlas(
        GraphicsDevice gd,
        ResourceFactory factory,
        float dpi
    )
    {
        int rowH = (int)MathF.Round(32.0f * dpi);
        int atlasW = (int)MathF.Round(1024.0f * dpi);
        int atlasH = (TransitionRowStart + TransitionRowsPerColumn) * rowH;
        float headerH = MathF.Round(18.0f * dpi);

        using var textLayer = new TextLayer(atlasW, atlasH);
        using var bmp = new Bitmap(
            atlasW,
            atlasH,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb
        );
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Black);
            g.PixelOffsetMode = PixelOffsetMode.Default;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;

            using var font = new TextStyle(10.5f * dpi);
            using var whiteBrush = new SolidBrush(Color.White);
            using var redBrush = new SolidBrush(Color.FromArgb(240, 70, 70));
            using var blackBrush = new SolidBrush(Color.Black);
            using var iconPen = new Pen(Color.White, Math.Max(1.0f, MathF.Round(1.35f * dpi)))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round,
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
                        var bodyPath = new GraphicsPath();
                        float bx = iconX + MathF.Round(1.0f * dpi),
                            by = iconY + MathF.Round(2.0f * dpi),
                            bw = 8.5f * dpi,
                            bh = 8.0f * dpi,
                            r = 1.6f * dpi;
                        bodyPath.AddArc(bx, by, r * 2, r * 2, 180, 90);
                        bodyPath.AddArc(bx + bw - (r * 2), by, r * 2, r * 2, 270, 90);
                        bodyPath.AddArc(bx + bw - (r * 2), by + bh - (r * 2), r * 2, r * 2, 0, 90);
                        bodyPath.AddArc(bx, by + bh - (r * 2), r * 2, r * 2, 90, 90);
                        bodyPath.CloseFigure();
                        g.FillPath(whiteBrush, bodyPath);

                        PointF[] lens =
                        [
                            new(iconX + (10.0f * dpi), iconY + (3.8f * dpi)),
                        new(iconX + (14.0f * dpi), iconY + (1.2f * dpi)),
                        new(iconX + (14.0f * dpi), iconY + (10.8f * dpi)),
                        new(iconX + (10.0f * dpi), iconY + (8.2f * dpi)),
                    ];
                        g.FillPolygon(whiteBrush, lens);
                        g.FillEllipse(
                            redBrush,
                            iconX + (2.5f * dpi),
                            iconY + (3.5f * dpi),
                            2.2f * dpi,
                            2.2f * dpi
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

                            var barPath = new GraphicsPath();
                            float br = barW * 0.5f;
                            barPath.AddArc(bx, by, barW, barW, 180, 180);
                            barPath.AddLine(bx + barW, by + br, bx + barW, by + bh - br);
                            barPath.AddArc(bx, by + bh - barW, barW, barW, 0, 180);

                            barPath.CloseFigure();
                            g.FillPath(whiteBrush, barPath);
                        }
                    }
                    else if (type == 2) // Image
                    {
                        g.DrawRectangle(
                            iconPen,
                            iconX + (0.8f * dpi),
                            iconY + (1.2f * dpi),
                            12.0f * dpi,
                            9.2f * dpi
                        );
                        g.FillEllipse(
                            whiteBrush,
                            iconX + (8.5f * dpi),
                            iconY + (2.6f * dpi),
                            2.2f * dpi,
                            2.2f * dpi
                        );

                        PointF[] m1 =
                        [
                            new(iconX + (2.0f * dpi), iconY + (9.4f * dpi)),
                        new(iconX + (5.5f * dpi), iconY + (4.8f * dpi)),
                        new(iconX + (8.8f * dpi), iconY + (9.4f * dpi)),
                    ];
                        g.FillPolygon(whiteBrush, m1);

                        PointF[] m2 =
                        [
                            new(iconX + (7.4f * dpi), iconY + (9.4f * dpi)),
                        new(iconX + (10.0f * dpi), iconY + (6.0f * dpi)),
                        new(iconX + (11.8f * dpi), iconY + (9.4f * dpi)),
                    ];
                        g.FillPolygon(whiteBrush, m2);
                    }
                    else if (type == 3) // Text
                    {
                        g.FillRectangle(
                            whiteBrush,
                            iconX + (2.0f * dpi),
                            iconY + (1.2f * dpi),
                            11.5f * dpi,
                            2.5f * dpi
                        );
                        g.FillRectangle(
                            whiteBrush,
                            iconX + (6.4f * dpi),
                            iconY + (3.4f * dpi),
                            2.8f * dpi,
                            7.8f * dpi
                        );
                        g.FillRectangle(
                            whiteBrush,
                            iconX + (4.8f * dpi),
                            iconY + (9.8f * dpi),
                            6.0f * dpi,
                            1.5f * dpi
                        );
                    }
                    else if (type == 4) // 3D
                    {
                        float cx = iconX + (7.5f * dpi);
                        float cy = iconY + (6.0f * dpi);
                        PointF c = new(cx, cy),
                            top = new(cx, cy - (4.8f * dpi)),
                            left = new(cx - (4.8f * dpi), cy - (2.4f * dpi)),
                            right = new(cx + (4.8f * dpi), cy - (2.4f * dpi));
                        PointF bottom = new(cx, cy + (4.8f * dpi)),
                            bLeft = new(cx - (4.8f * dpi), cy + (2.4f * dpi)),
                            bRight = new(cx + (4.8f * dpi), cy + (2.4f * dpi));

                        g.DrawPolygon(iconPen, [top, right, bRight, bottom, bLeft, left]);
                        g.DrawLine(iconPen, c, bottom);
                        g.DrawLine(iconPen, c, left);
                        g.DrawLine(iconPen, c, right);
                    }
                    else if (type == 5) // Adjustment
                    {
                        g.DrawEllipse(
                            iconPen,
                            iconX + (2.0f * dpi),
                            iconY + (1.0f * dpi),
                            10.5f * dpi,
                            10.5f * dpi
                        );
                        g.FillPie(
                            whiteBrush,
                            iconX + (2.0f * dpi),
                            iconY + (1.0f * dpi),
                            10.5f * dpi,
                            10.5f * dpi,
                            90,
                            180
                        );
                        g.DrawLine(
                            iconPen,
                            iconX + (7.25f * dpi),
                            iconY + (1.0f * dpi),
                            iconX + (7.25f * dpi),
                            iconY + (11.5f * dpi)
                        );
                    }
                    else if (type == 6) // Sequence
                    {
                        g.DrawRectangle(
                            iconPen,
                            iconX + (0.8f * dpi),
                            iconY + (1.2f * dpi),
                            12.0f * dpi,
                            9.2f * dpi
                        );
                        g.FillRectangle(
                            whiteBrush,
                            iconX + (2.2f * dpi),
                            iconY + (2.8f * dpi),
                            5.4f * dpi,
                            2.4f * dpi
                        );
                        g.FillRectangle(
                            whiteBrush,
                            iconX + (8.2f * dpi),
                            iconY + (2.8f * dpi),
                            3.2f * dpi,
                            2.4f * dpi
                        );
                        g.FillRectangle(
                            whiteBrush,
                            iconX + (2.2f * dpi),
                            iconY + (6.0f * dpi),
                            3.4f * dpi,
                            2.4f * dpi
                        );
                        g.FillRectangle(
                            whiteBrush,
                            iconX + (6.2f * dpi),
                            iconY + (6.0f * dpi),
                            5.2f * dpi,
                            2.4f * dpi
                        );
                    }
                    else if (type == 8) // Particles: three soft puffs rising
                    {
                        g.FillEllipse(whiteBrush, iconX + (1.0f * dpi), iconY + (5.6f * dpi), 6.4f * dpi, 6.4f * dpi);
                        g.FillEllipse(whiteBrush, iconX + (6.2f * dpi), iconY + (3.6f * dpi), 5.0f * dpi, 5.0f * dpi);
                        g.FillEllipse(whiteBrush, iconX + (8.6f * dpi), iconY + (8.0f * dpi), 4.0f * dpi, 4.0f * dpi);
                        g.FillEllipse(whiteBrush, iconX + (4.0f * dpi), iconY + (0.6f * dpi), 3.0f * dpi, 3.0f * dpi);
                    }
                    else // Vector
                    {
                        float cx = iconX + (7.5f * dpi);
                        float cy = yOffset + (headerH * 0.5f);
                        float s = (12.5f / 20.0f) * dpi;
                        PointF P(float px, float py) =>
                            new(cx + ((px - 12.0f) * s), cy + ((py - 12.0f) * s));

                        g.FillPolygon(
                            whiteBrush,
                            [P(2f, 2f), P(16.5f, 5.5f), P(18f, 13f), P(13f, 18f), P(5.5f, 16.5f)]
                        );
                        g.FillPolygon(
                            whiteBrush,
                            [P(13.8f, 18.8f), P(18.8f, 13.8f), P(21.4f, 16.4f), P(16.4f, 21.4f)]
                        );
                        using var slitPen = new Pen(Color.Black, Math.Max(1.0f, 1.25f * dpi));
                        g.DrawLine(slitPen, P(2.2f, 2.2f), P(10.2f, 10.2f));
                        float holeR = 1.15f * s;
                        PointF hc = P(11.0f, 11.0f);
                        g.FillEllipse(blackBrush, hc.X - holeR, hc.Y - holeR, holeR * 2, holeR * 2);
                    }
                }

            // ROW 20: Tabular digits & glyphs (the old "Clip #" label at x = 92 is gone: see ROW 19)
            int digitRowY = 20 * rowH;
            float charW = MathF.Round(7.0f * dpi);

            for (int d = 0; d < 10; d++)
                textLayer.Draw(d.ToString(), font, new RectangleF(d * charW, digitRowY, charW, headerH), TextAlign.Center);

            textLayer.Draw("%", font, new RectangleF(
                    MathF.Round(70.0f * dpi),
                    digitRowY,
                    MathF.Round(8.5f * dpi),
                    headerH
                ), TextAlign.Center);
            textLayer.Draw("(", font, new RectangleF(
                    MathF.Round(79.0f * dpi),
                    digitRowY,
                    MathF.Round(5.0f * dpi),
                    headerH
                ), TextAlign.Center);
            textLayer.Draw(")", font, new RectangleF(
                    MathF.Round(84.0f * dpi),
                    digitRowY,
                    MathF.Round(5.0f * dpi),
                    headerH
                ), TextAlign.Center);
            // ROW 19: the label of a clip that has no name row (shader: UnknownTitleW wide, from x = 0)
            textLayer.Draw("Unknown", font, new RectangleF(
                    0,
                    19 * rowH,
                    MathF.Round(56.0f * dpi),
                    headerH
                ), TextAlign.Left);
            textLayer.Draw(":", font, new RectangleF(
                    MathF.Round(130.0f * dpi),
                    digitRowY,
                    MathF.Round(5.0f * dpi),
                    headerH
                ), TextAlign.Center);
            // Ruler unit glyphs ("5s", "12f"): x offsets must match TrackLane.frag (item 36)
            textLayer.Draw("s", font, new RectangleF(
                    MathF.Round(136.0f * dpi),
                    digitRowY,
                    MathF.Round(6.0f * dpi),
                    headerH
                ), TextAlign.Center);
            textLayer.Draw("f", font, new RectangleF(
                    MathF.Round(143.0f * dpi),
                    digitRowY,
                    MathF.Round(5.0f * dpi),
                    headerH
                ), TextAlign.Center);

            // ROW 21: Status badge icons
            int badgeRowY = 21 * rowH;
            float badgeCenterY = badgeRowY + (headerH * 0.5f);

            // 1. Linked badge (Restored original AddSvgArc)
            {
                float cx = MathF.Round(8.0f * dpi);
                float s = (15.5f / 24.0f) * dpi;
                float r = 5.0f * s;

                PointF T(float x, float y) =>
                    new(cx + ((x - 12.0f) * s), badgeCenterY + ((y - 12.0f) * s));

                using (var topRight = new GraphicsPath())
                {
                    PointF p0 = T(10.0f, 13.0f);
                    PointF p1 = T(17.5f, 13.5f);
                    PointF p2 = T(20.5f, 10.5f);
                    PointF p3 = T(13.5f, 3.5f);
                    PointF p4 = T(11.5f, 5.5f);

                    AddSvgArc(topRight, p0, p1, r);
                    topRight.AddLine(p1, p2);
                    AddSvgArc(topRight, p2, p3, r);
                    topRight.AddLine(p3, p4);

                    g.DrawPath(iconPen, topRight);
                }

                using (var bottomLeft = new GraphicsPath())
                {
                    PointF q0 = T(14.0f, 11.0f);
                    PointF q1 = T(6.5f, 10.5f);
                    PointF q2 = T(3.5f, 13.5f);
                    PointF q3 = T(10.5f, 20.5f);
                    PointF q4 = T(12.5f, 18.5f);

                    AddSvgArc(bottomLeft, q0, q1, r);
                    bottomLeft.AddLine(q1, q2);
                    AddSvgArc(bottomLeft, q2, q3, r);
                    bottomLeft.AddLine(q3, q4);

                    g.DrawPath(iconPen, bottomLeft);
                }
            }

            // 2. Grouped badge
            {
                float gx = MathF.Round(18.0f * dpi);
                float gy = badgeRowY + MathF.Round((headerH - (10.5f * dpi)) * 0.5f);
                float sqSize = 7.0f * dpi;
                float sqR = 1.6f * dpi;

                var backSq = CreateRoundedRectPath(gx, gy, sqSize, sqSize, sqR);
                g.DrawPath(iconPen, backSq);

                var frontSq = CreateRoundedRectPath(
                    gx + (3.0f * dpi),
                    gy + (3.0f * dpi),
                    sqSize,
                    sqSize,
                    sqR
                );
                g.FillPath(blackBrush, frontSq);
                g.DrawPath(iconPen, frontSq);
            }

            // 3. Reversed badge
            {
                float rx = MathF.Round(34.5f * dpi);
                float ry = badgeCenterY;
                PointF[] c1 =
                [
                    new(rx + (4.5f * dpi), ry - (3.8f * dpi)),
                    new(rx + (1.2f * dpi), ry),
                    new(rx + (4.5f * dpi), ry + (3.8f * dpi)),
                ];
                PointF[] c2 =
                [
                    new(rx + (9.5f * dpi), ry - (3.8f * dpi)),
                    new(rx + (6.2f * dpi), ry),
                    new(rx + (9.5f * dpi), ry + (3.8f * dpi)),
                ];
                g.DrawLines(iconPen, c1);
                g.DrawLines(iconPen, c2);
            }

            // 4. FX Disabled badge
            {
                float fxSlotX = MathF.Round(48.0f * dpi);
                float boxW = 15.0f * dpi;
                float boxH = 14.0f * dpi;
                float boxX = fxSlotX + MathF.Round((16.0f * dpi - boxW) * 0.5f);
                float boxY = badgeRowY + MathF.Round((headerH - boxH) * 0.5f);

                using var fxFont = new TextStyle(Math.Max(10.0f, 11.0f * dpi), italic: true);
                textLayer.Draw("fx", fxFont, new RectangleF(boxX, boxY, boxW, boxH), TextAlign.Center);
                using var slashPen = new Pen(Color.White, Math.Max(1.25f, MathF.Round(1.5f * dpi)));
                g.DrawLine(
                    slashPen,
                    boxX + (1.0f * dpi),
                    boxY + (1.5f * dpi),
                    boxX + boxW - (1.0f * dpi),
                    boxY + boxH - (1.5f * dpi)
                );
            }

            // 5. Locked-in-the-viewers badge: a padlock (slot 4, after the fx badge; TrackLane.frag reads it at 4 * icon width)
            {
                float lockCx = MathF.Round(64.0f * dpi) + (8.0f * dpi);
                float bodyW = 9.0f * dpi;
                float bodyH = 6.5f * dpi;
                float bodyX = lockCx - (bodyW * 0.5f);
                float bodyY = badgeCenterY - (0.2f * dpi);
                g.FillPath(whiteBrush, CreateRoundedRectPath(bodyX, bodyY, bodyW, bodyH, 1.2f * dpi));

                float shackleW = 5.8f * dpi;
                float shackleTop = bodyY - (4.8f * dpi);
                float shackleArcH = shackleW; // a half circle on top of two short legs
                g.DrawArc(iconPen, lockCx - (shackleW * 0.5f), shackleTop, shackleW, shackleArcH, 180, 180);
                float legTop = shackleTop + (shackleArcH * 0.5f);
                g.DrawLine(iconPen, lockCx - (shackleW * 0.5f), legTop, lockCx - (shackleW * 0.5f), bodyY);
                g.DrawLine(iconPen, lockCx + (shackleW * 0.5f), legTop, lockCx + (shackleW * 0.5f), bodyY);
            }
        }

        var bmpData = bmp.LockBits(
            new Rectangle(0, 0, atlasW, atlasH),
            System.Drawing.Imaging.ImageLockMode.ReadWrite,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb
        );

        byte* ptr = (byte*)bmpData.Scan0;
        int totalBytes = atlasW * atlasH * 4;
        byte* textMask = textLayer.Mask;
        for (int i = 0, px = 0; i < totalBytes; i += 4, px++)
        {
            // icons come from the GDI+ bitmap, text from the Skia coverage mask
            byte lum = (byte)Math.Max(textMask[px], Math.Max(ptr[i], Math.Max(ptr[i + 1], ptr[i + 2])));
            ptr[i] = 255;
            ptr[i + 1] = 255;
            ptr[i + 2] = 255;
            ptr[i + 3] = lum;
        }

        try
        {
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
        finally
        {
            bmp.UnlockBits(bmpData);
        }
    }

    private static GraphicsPath CreateRoundedRectPath(float x, float y, float w, float h, float r)
    {
        var path = new GraphicsPath();
        float d = r * 2;
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static void AddSvgArc(GraphicsPath path, PointF start, PointF end, float r)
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
        PointF[] pts = new PointF[steps];
        for (int i = 1; i <= steps; i++)
        {
            double t = theta1 + (dtheta * i / steps);
            pts[i - 1] = new PointF((float)(cx + r * Math.Cos(t)), (float)(cy + r * Math.Sin(t)));
        }
        path.AddLines(pts);
    }

    public void Dispose()
    {
        _atlasView?.Dispose();
        _atlasTex?.Dispose();
        _atlasView = null;
        _atlasTex = null;
        _cachedTitlesKey = string.Empty;
    }
}