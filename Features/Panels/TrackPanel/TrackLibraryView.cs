namespace SparkyEdit.TrackPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.RecordPanel;
using SparkyEdit.Themes;
using SparkyEdit.Tracking;
using System;
using System.Collections.Generic;
using System.Globalization;

/// <summary>A card picture that follows the pointer across the card (a track, a roto effect): the Assets panel card drives it.</summary>
internal interface IScrubThumb
{
    void ScrubTo(double fraction);
    void ResetScrub();
    void ReloadFootage();
}

/// <summary>
/// The picture of a saved track on its card: the same look the viewer gives a track (orange path with a dark outline, a crosshair with the patch box on the point, red dots where the point was lost),
/// drawn over a frame in the proportions of the tracked picture. Move the pointer across it to slide the crosshair along the path.
/// </summary>
internal sealed class TrackThumb : Control, IScrubThumb
{
    private const int MaxSegments = 60;
    private const int MaxLostDots = 12;

    private static readonly IBrush Backdrop = new SolidColorBrush(Color.Parse("#151515"));
    private static readonly IBrush Frame = new SolidColorBrush(Color.Parse("#1f1f1f"));
    private static readonly Pen FrameEdge = new(new SolidColorBrush(Color.Parse("#343434")), 1);
    private static readonly Color Orange = Color.FromArgb(250, 255, 158, 20);
    private static readonly Color Shadow = Color.FromArgb(166, 0, 0, 0);
    private static readonly Color Lost = Color.FromArgb(242, 255, 64, 64);
    private static readonly Pen ShadowPath = new(new SolidColorBrush(Shadow), 3.6, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly Pen OrangePath = new(new SolidColorBrush(Orange), 1.8, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly Pen ShadowArm = new(new SolidColorBrush(Shadow), 3.4, lineCap: PenLineCap.Round);
    private static readonly Pen OrangeArm = new(new SolidColorBrush(Orange), 1.7, lineCap: PenLineCap.Round);
    private static readonly Pen BoxPen = new(new SolidColorBrush(Color.FromArgb(235, 255, 158, 20)), 1.2);
    private static readonly IBrush LostBrush = new SolidColorBrush(Lost);
    private static readonly IBrush ShadowBrush = new SolidColorBrush(Shadow);
    private static readonly IBrush OrangeBrush = new SolidColorBrush(Orange);

    // the second point of a pair is blue, as in the viewer
    private static readonly Color BlueColor = Color.FromArgb(250, 64, 170, 255);
    private static readonly Pen BluePath = new(new SolidColorBrush(BlueColor), 1.8, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly Pen BlueArm = new(new SolidColorBrush(BlueColor), 1.7, lineCap: PenLineCap.Round);
    private static readonly Pen BlueBoxPen = new(new SolidColorBrush(Color.FromArgb(235, 64, 170, 255)), 1.2);
    private static readonly Pen LinkPen = new(new SolidColorBrush(Color.FromArgb(235, 255, 255, 255)), 1.2, lineCap: PenLineCap.Round);
    private static readonly IBrush BlueBrush = new SolidColorBrush(BlueColor);

    private readonly TrackAsset _asset;
    private readonly TrackFootage _footage;
    private readonly double _pad;
    private readonly double _radius;
    private int _scrubFrame;

    /// <param name="pad">Space between the edge and the picture (the Track panel's card); 0 = the picture fills the whole control (the Assets panel's card).</param>
    /// <param name="radius">Corner radius of the backdrop (0 when the host already clips to its own shape).</param>
    public TrackThumb(TrackAsset asset, double pad = 7, double radius = 6)
    {
        _asset = asset;
        _pad = Math.Max(0, pad);
        _radius = Math.Max(0, radius);
        _footage = new TrackFootage(asset);
        _scrubFrame = Math.Max(0, asset.FirstGood);
    }

    /// <summary>The video behind the track may have arrived or changed (project opened, cache rebuilt, video deleted): look for it again and draw.</summary>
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

    /// <summary>Puts the crosshair on the found sample nearest to this place along the track (0 = the first found frame, 1 = the last).</summary>
    public void ScrubTo(double fraction)
    {
        if (_asset.FirstGood < 0)
            return;
        double f = _asset.FirstGood + Math.Clamp(fraction, 0, 1) * (_asset.LastGood - _asset.FirstGood);
        // with the real video behind the path, stay on the moments the video has a picture for, so the crosshair is always on what the picture shows
        int frame = NearestGood(_footage.Snap(NearestGood((int)Math.Round(f)), _asset.FrameCount));
        if (frame != _scrubFrame)
        {
            _scrubFrame = frame;
            InvalidateVisual();
        }
    }

    /// <summary>Back to the first frame of the track (the pointer left the card).</summary>
    public void ResetScrub()
    {
        int frame = Math.Max(0, _asset.FirstGood);
        if (frame == _scrubFrame)
            return;
        _scrubFrame = frame;
        InvalidateVisual();
    }

    private int NearestGood(int frame)
    {
        frame = Math.Clamp(frame, 0, _asset.FrameCount - 1);
        for (int d = 0; d < _asset.FrameCount; d++)
        {
            if (frame - d >= 0 && _asset.State[frame - d] == SampleState.Good)
                return frame - d;
            if (frame + d < _asset.FrameCount && _asset.State[frame + d] == SampleState.Good)
                return frame + d;
        }
        return Math.Max(0, _asset.FirstGood);
    }

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width, h = Bounds.Height;
        if (w <= 0 || h <= 0)
            return;

        context.DrawRectangle(Backdrop, null, new Rect(0, 0, w, h), _radius, _radius);

        // the picture, as a frame in the proportions of the tracked video
        double pad = _pad;
        double aw = Math.Max(1, w - pad * 2), ah = Math.Max(1, h - pad * 2);
        double fit = Math.Min(aw / _asset.SourceWidth, ah / _asset.SourceHeight);
        double rw = _asset.SourceWidth * fit, rh = _asset.SourceHeight * fit;
        var picture = new Rect((w - rw) / 2, (h - rh) / 2, rw, rh);
        context.DrawRectangle(Frame, _pad > 0 ? FrameEdge : null, picture, _pad > 0 ? 2 : 0, _pad > 0 ? 2 : 0);

        // the real video at the moment of the shown sample (when its picture is there; otherwise the plain frame stays)
        _footage.Draw(context, picture, _scrubFrame);

        Point At(float[] xs, float[] ys, int f) => new(picture.X + (xs[f] + 0.5) / _asset.SourceWidth * picture.Width, picture.Y + (ys[f] + 0.5) / _asset.SourceHeight * picture.Height);

        if (_asset.GoodFrames == 0)
            return;

        bool pair = _asset.IsPair;

        // ---- a path, thinned to about MaxSegments segments; a lost stretch cuts the line. (A pair's frame is Good only when BOTH points were found.)
        void DrawPath(float[] xs, float[] ys, Pen shadowPen, Pen mainPen)
        {
            int step = Math.Max(1, (int)Math.Ceiling(_asset.GoodFrames / (double)MaxSegments));
            var segments = new List<(Point A, Point B)>();
            Point? previous = null;
            int since = 0;
            for (int f = 0; f < _asset.FrameCount; f++)
            {
                if (_asset.State[f] != SampleState.Good)
                {
                    previous = null;
                    since = 0;
                    continue;
                }

                Point p = At(xs, ys, f);
                if (previous == null)
                {
                    previous = p;
                    since = 0;
                    continue;
                }

                since++;
                bool lastOfRun = f + 1 >= _asset.FrameCount || _asset.State[f + 1] != SampleState.Good;
                if (since >= step || lastOfRun)
                {
                    segments.Add((previous.Value, p));
                    previous = p;
                    since = 0;
                }
            }
            foreach ((Point a, Point b) in segments)
                context.DrawLine(shadowPen, a, b);
            foreach ((Point a, Point b) in segments)
                context.DrawLine(mainPen, a, b);
        }

        DrawPath(_asset.X, _asset.Y, ShadowPath, OrangePath);
        if (pair)
            DrawPath(_asset.X2!, _asset.Y2!, ShadowPath, BluePath);

        // ---- where the point was lost
        int lostTotal = 0;
        for (int f = 0; f < _asset.FrameCount; f++)
        {
            if (_asset.State[f] == SampleState.Lost)
                lostTotal++;
        }
        int lostStep = Math.Max(1, lostTotal / MaxLostDots);
        int lostIndex = 0, lostShown = 0;
        for (int f = 0; f < _asset.FrameCount && lostShown < MaxLostDots; f++)
        {
            if (_asset.State[f] != SampleState.Lost || lostIndex++ % lostStep != 0)
                continue;
            Point p = At(_asset.X, _asset.Y, f);
            context.DrawEllipse(ShadowBrush, null, p, 2.8, 2.8);
            context.DrawEllipse(LostBrush, null, p, 1.8, 1.8);
            lostShown++;
        }

        // ---- the crosshair and the patch box on the point (on both points of a pair, joined by a line)
        if (_asset.State[_scrubFrame] != SampleState.Good)
            return;
        double bw = Math.Clamp(_asset.PatchSize / (double)_asset.SourceWidth * picture.Width, 5, picture.Width);
        double bh = Math.Clamp(_asset.PatchSize / (double)_asset.SourceHeight * picture.Height, 5, picture.Height);

        void DrawCross(Point c, Pen boxPen, Pen armPen, IBrush dot)
        {
            context.DrawRectangle(null, boxPen, new Rect(c.X - bw / 2, c.Y - bh / 2, bw, bh));
            const double gap = 2.2, arm = 6.5;
            foreach ((double dx, double dy) in new[] { (1.0, 0.0), (-1.0, 0.0), (0.0, 1.0), (0.0, -1.0) })
            {
                var from = new Point(c.X + dx * gap, c.Y + dy * gap);
                var to = new Point(c.X + dx * arm, c.Y + dy * arm);
                context.DrawLine(ShadowArm, from, to);
                context.DrawLine(armPen, from, to);
            }
            context.DrawEllipse(dot, null, c, 1.1, 1.1);
        }

        Point c1 = At(_asset.X, _asset.Y, _scrubFrame);
        if (pair)
        {
            Point c2 = At(_asset.X2!, _asset.Y2!, _scrubFrame);
            context.DrawLine(ShadowPath, c1, c2);
            context.DrawLine(LinkPen, c1, c2);
            DrawCross(c2, BlueBoxPen, BlueArm, BlueBrush);
        }
        DrawCross(c1, BoxPen, OrangeArm, OrangeBrush);
    }
}

/// <summary>
/// One saved track in the library: its picture and name. Drag it onto a clip of the timeline (or double click it to put it on the selected clips). Right click: apply, rename, delete.
/// Same behaviour as the cards of the Effects panel (drag threshold, hover look).
/// </summary>
internal sealed class TrackCard : Border
{
    private const double PreviewWidth = 124;
    private const double PreviewHeight = 70;
    private const double DragThreshold = 5;

    private readonly TrackThumb _thumb;
    private readonly TextBlock _name;
    private readonly TextBlock _detail;
    private readonly TextBox _edit = RecordStyle.Text(new TextBox());
    private readonly StackPanel _stack = new();

    private bool _hovered;
    private bool _editing;
    private Point? _dragOrigin;
    private PointerPressedEventArgs? _dragTrigger;

    public TrackAsset Asset { get; }

    /// <summary>The pointer moved far enough with the button down: the host starts the drag (the event is the press that began it).</summary>
    public event Action<PointerPressedEventArgs>? DragStarted;

    public event Action? ApplyRequested;
    public event Action? DeleteRequested;
    public event Action<string>? Renamed;

    public TrackCard(TrackAsset asset)
    {
        Asset = asset;
        Margin = new Thickness(4);
        Padding = new Thickness(6);
        CornerRadius = new CornerRadius(6);
        BorderThickness = new Thickness(1);
        BorderBrush = Brushes.Transparent;
        Cursor = new Cursor(StandardCursorType.Hand);
        Width = PreviewWidth + 14;

        _thumb = new TrackThumb(asset) { Width = PreviewWidth, Height = PreviewHeight };
        _name = new TextBlock
        {
            Text = asset.Name,
            FontSize = 11,
            Foreground = ThemeColors.Neutral[12],
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 6, 0, 0),
        };
        _detail = new TextBlock
        {
            Text = string.Create(CultureInfo.InvariantCulture, $"{asset.GoodFrames} of {asset.FrameCount} frames"),
            FontSize = 10,
            Foreground = ThemeColors.Neutral[9],
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _edit.IsVisible = false;
        _edit.MinHeight = 24;
        _edit.Padding = new Thickness(6, 2);
        _edit.Margin = new Thickness(0, 4, 0, 0);

        _stack.Children.Add(_thumb);
        _stack.Children.Add(_name);
        _stack.Children.Add(_edit);
        _stack.Children.Add(_detail);
        Child = _stack;

        ToolTip.SetTip(this, "Drag onto a clip to make it follow this track. Double click puts it on the selected clips. Right click for more.");

        _edit.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                EndRename(commit: true);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                EndRename(commit: false);
                e.Handled = true;
            }
        };
        _edit.LostFocus += (_, _) => EndRename(commit: true);

        var apply = new MenuItem { Header = "Apply to selected clips" };
        apply.Click += (_, _) => ApplyRequested?.Invoke();
        var rename = new MenuItem { Header = "Rename" };
        rename.Click += (_, _) => BeginRename();
        var delete = new MenuItem { Header = "Delete track" };
        delete.Click += (_, _) => DeleteRequested?.Invoke();
        ContextMenu = new ContextMenu { ItemsSource = new Control[] { apply, rename, new Separator(), delete } };

        Restyle();
    }

    private void Restyle()
    {
        Background = _hovered ? ThemeColors.Neutral[2] : Brushes.Transparent;
        BorderBrush = _hovered ? ThemeColors.Neutral[5] : Brushes.Transparent;
    }

    private void BeginRename()
    {
        _editing = true;
        _name.IsVisible = false;
        _edit.Text = Asset.Name;
        _edit.IsVisible = true;
        _edit.Focus();
        _edit.SelectAll();
    }

    private void EndRename(bool commit)
    {
        if (!_editing)
            return;
        _editing = false;
        _edit.IsVisible = false;
        _name.IsVisible = true;
        string text = (_edit.Text ?? string.Empty).Trim();
        if (commit && text.Length > 0 && !string.Equals(text, Asset.Name, StringComparison.Ordinal))
            Renamed?.Invoke(text);
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        _hovered = true;
        Restyle();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hovered = false;
        _thumb.ResetScrub();
        Restyle();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_editing || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        if (e.ClickCount >= 2)
        {
            ApplyRequested?.Invoke();
        }
        else
        {
            _dragOrigin = e.GetPosition(this);
            _dragTrigger = e;
        }
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_hovered && !_editing)
        {
            double width = _thumb.Bounds.Width;
            if (width > 0)
                _thumb.ScrubTo(e.GetPosition(_thumb).X / width);
        }

        if (_dragOrigin is not { } origin)
            return;

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _dragOrigin = null;
            _dragTrigger = null;
            return;
        }

        Point p = e.GetPosition(this);
        if (Math.Abs(p.X - origin.X) < DragThreshold && Math.Abs(p.Y - origin.Y) < DragThreshold)
            return;

        PointerPressedEventArgs? trigger = _dragTrigger;
        _dragOrigin = null;
        _dragTrigger = null;
        if (trigger == null)
            return;

        _thumb.ResetScrub();
        DragStarted?.Invoke(trigger);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _dragOrigin = null;
        _dragTrigger = null;
    }

    /// <summary>After a drag the pointer may never "exit" the card: drop the hover look by hand.</summary>
    public void ClearHover()
    {
        _hovered = false;
        _thumb.ResetScrub();
        Restyle();
    }
}
