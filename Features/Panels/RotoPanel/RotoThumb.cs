namespace SparkyEdit.RotoPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using SparkyEdit.Tracking;
using SparkyEdit.TrackPanel;
using System;
using System.Numerics;

/// <summary>Icons of the roto effect, drawn on the usual 24 x 24 canvas (see <c>IconView</c>).</summary>
internal static class RotoIcons
{
    private static Pen P(IBrush c, double w = 1.8) => new(c, w, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

    /// <summary>A loose outline around a spot: the cutout.</summary>
    public static void Cutout(DrawingContext g, IBrush c)
    {
        Pen p = P(c);
        Point[] outline = [new(5, 9), new(9, 4.5), new(15.5, 5), new(19.5, 10), new(18, 17), new(12.5, 20), new(6.5, 17.5), new(4.5, 13)];
        for (int i = 0; i < outline.Length; i++)
            g.DrawLine(p, outline[i], outline[(i + 1) % outline.Length]);
        g.DrawEllipse(c, null, new Point(12, 12), 2.2, 2.2);
    }
}

/// <summary>
/// The picture of a saved roto effect on its card: the real video with the cutout outline drawn over it (same look as the outline in the viewer). Move the pointer across the card to
/// slide through the rotoscoped part of the video. Shares the code that finds the video behind a card with <see cref="TrackThumb"/> (see <see cref="TrackFootage"/>).
/// </summary>
internal sealed class RotoThumb : Control, IScrubThumb
{
    private static readonly IBrush Backdrop = new SolidColorBrush(Color.Parse("#151515"));
    private static readonly IBrush Frame = new SolidColorBrush(Color.Parse("#1f1f1f"));
    private static readonly Color Edge = Color.FromArgb(250, 255, 74, 74);
    private static readonly Pen ShadowPen = new(new SolidColorBrush(Color.FromArgb(166, 0, 0, 0)), 3.4, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly Pen EdgePen = new(new SolidColorBrush(Edge), 1.7, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

    private readonly RotoAsset _asset;
    private readonly TrackFootage _footage;
    private int _scrub;

    public RotoThumb(RotoAsset asset)
    {
        _asset = asset;
        _footage = new TrackFootage(asset.ThumbProxy);
    }

    /// <summary>The video behind the card may have arrived or changed (project opened, cache rebuilt, video deleted): look for it again and draw.</summary>
    public void ReloadFootage()
    {
        _footage.Resolve();
        InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        TrackFootage.PictureLoaded += OnPictureLoaded;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        TrackFootage.PictureLoaded -= OnPictureLoaded;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnPictureLoaded() => InvalidateVisual();

    private int Samples => _asset.FirstCovered < 0 ? 1 : _asset.LastCovered - _asset.FirstCovered + 1;

    /// <summary>Puts the outline on the rotoscoped frame at this place of the covered range (0 = its first frame, 1 = its last).</summary>
    public void ScrubTo(double fraction)
    {
        if (_asset.FirstCovered < 0)
            return;
        int wanted = (int)Math.Round(Math.Clamp(fraction, 0, 1) * (Samples - 1));
        int frame = Nearest(_footage.Snap(Nearest(wanted), Samples));
        if (frame != _scrub)
        {
            _scrub = frame;
            InvalidateVisual();
        }
    }

    /// <summary>Back to the first frame (the pointer left the card).</summary>
    public void ResetScrub()
    {
        if (_scrub == 0)
            return;
        _scrub = 0;
        InvalidateVisual();
    }

    private int Nearest(int sample)
    {
        sample = Math.Clamp(sample, 0, Samples - 1);
        if (_asset.FirstCovered < 0)
            return 0;
        for (int d = 0; d < Samples; d++)
        {
            if (sample - d >= 0 && _asset.Contours[_asset.FirstCovered + sample - d] != null)
                return sample - d;
            if (sample + d < Samples && _asset.Contours[_asset.FirstCovered + sample + d] != null)
                return sample + d;
        }
        return 0;
    }

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width, h = Bounds.Height;
        if (w <= 0 || h <= 0)
            return;

        context.DrawRectangle(Backdrop, null, new Rect(0, 0, w, h));

        // the picture, as a frame in the proportions of the rotoscoped video
        double fit = Math.Min(w / _asset.SourceWidth, h / _asset.SourceHeight);
        double rw = _asset.SourceWidth * fit, rh = _asset.SourceHeight * fit;
        var picture = new Rect((w - rw) / 2, (h - rh) / 2, rw, rh);
        context.DrawRectangle(Frame, null, picture);
        _footage.Draw(context, picture, _scrub);

        if (_asset.FirstCovered < 0 || _asset.Contours[_asset.FirstCovered + Math.Clamp(_scrub, 0, Samples - 1)] is not { Length: >= 3 } contour)
            return;

        Point At(Vector2 uv) => new(picture.X + uv.X * picture.Width, picture.Y + uv.Y * picture.Height);

        // draw at most ~64 segments: the card is small
        int step = Math.Max(1, contour.Length / 64);
        for (int pass = 0; pass < 2; pass++)
        {
            Pen pen = pass == 0 ? ShadowPen : EdgePen;
            Point previous = At(contour[0]);
            for (int i = step; i <= contour.Length; i += step)
            {
                Point next = At(contour[i % contour.Length]);
                context.DrawLine(pen, previous, next);
                previous = next;
            }
            if (contour.Length % step != 0)
                context.DrawLine(pen, previous, At(contour[0]));
        }
    }
}

/// <summary>
/// A roto effect drag from the Assets panel to a clip on the timeline. Both ends live in this process, so the effect travels through <see cref="Current"/>; the OS drag only needs some
/// payload (a private app format other programs ignore). Same idea as <see cref="TrackDrag"/>.
/// </summary>
public static class RotoDrag
{
    private static readonly DataFormat<string> RotoName = DataFormat.CreateStringApplicationFormat("sparkyedit-roto");

    /// <summary>The roto effect being dragged, or null when no roto drag is running.</summary>
    public static RotoAsset? Current { get; private set; }

    public static void Begin(RotoAsset asset) => Current = asset;

    /// <summary>Raised when the drag is over (dropped or cancelled).</summary>
    public static event Action? Ended;

    public static void End()
    {
        Current = null;
        Ended?.Invoke();
    }

    /// <summary>The payload handed to the OS drag. The only place that builds an outgoing roto data transfer.</summary>
    public static DataTransfer CreateTransfer()
    {
        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(RotoName, Current?.Name ?? string.Empty));
        return transfer;
    }
}
