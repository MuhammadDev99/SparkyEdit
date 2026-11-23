namespace SparkyEdit.RecordPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using SparkyEdit.Themes;
using System;
using System.Globalization;

/// <summary>
/// The waveform of a take, one lane per channel under a time ruler.
/// LIVE: the last few seconds scroll by while recording (true level, so it matches the meters).
/// REVIEW: the whole take, every lane scaled to its own peak so a quiet channel is still readable; mouse wheel zooms around the pointer, Shift + wheel (or the middle button)
/// pans, a click in a lane picks that channel and moves the playhead.
/// </summary>
public sealed class WaveformView : Control
{
    public const double RulerHeight = 20;
    private const double LiveSeconds = 8.0;

    private enum Drag
    {
        None,
        Seek,
        Pan,
    }

    private static readonly IBrush SilentTint = new SolidColorBrush(Color.FromArgb(90, 0, 0, 0));
    private static readonly Typeface Face = Typeface.Default;

    private WaveformData? _data;
    private bool _live;
    private double _viewStart;  // seconds, review
    private double _viewSpan = 1.0;
    private Drag _drag = Drag.None;
    private double _panAnchorX;
    private double _panAnchorStart;
    private float[] _mins = [];
    private float[] _maxs = [];
    private string[] _labels = [];
    private float[] _peaks = [];
    private float[] _liveScale = [];

    /// <summary>The play position in frames (-1 = none).</summary>
    public long Playhead { get; set; } = -1;

    /// <summary>Which channels the current choice keeps (drawn bright; the others are dimmed).</summary>
    public bool[] Highlight { get; set; } = [];

    public event Action<int>? LaneClicked;

    public event Action<long>? SeekRequested;

    /// <summary>
    /// Zoom the waveform in: every lane is scaled so its own loudest peak fills it. In review that is the peak of the take, while recording the peak of what is on screen
    /// (it eases in, and jumps back at once when a louder sound comes). Off = the true level.
    /// </summary>
    public bool ZoomIn { get; set; } = true;

    private int Channels => _data?.Channels ?? 1;

    private double LaneHeight => Channels <= 2 ? 72.0 : 50.0;

    public void ShowLive(WaveformData data, string[] labels)
    {
        _data = data;
        _live = true;
        _labels = labels;
        _liveScale = new float[data.Channels];
        Array.Fill(_liveScale, 1f);
        Configure();
    }

    public void ShowReview(WaveformData data, string[] labels)
    {
        _data = data;
        _live = false;
        _labels = labels;
        _peaks = new float[data.Channels];
        for (int c = 0; c < data.Channels; c++)
            _peaks[c] = data.ChannelPeak(c);
        Playhead = -1;
        Configure();
        FitAll();
    }

    public void Clear()
    {
        _data = null;
        InvalidateVisual();
    }

    private void Configure()
    {
        Height = RulerHeight + (LaneHeight * Channels);
        InvalidateVisual();
    }

    public void FitAll()
    {
        if (_data == null)
            return;
        _viewStart = 0;
        _viewSpan = Math.Max(0.05, _data.Seconds);
        InvalidateVisual();
    }

    public void Refresh() => InvalidateVisual();

    // ---- time <-> x ----------------------------------------------------------------------------------------------------------

    private void ViewWindow(out double start, out double span)
    {
        if (_live)
        {
            double end = _data?.Seconds ?? 0.0;
            span = LiveSeconds;
            start = Math.Max(0.0, end - span); // the take starts at the left edge, grows to the right, then scrolls
        }
        else
        {
            start = _viewStart;
            span = _viewSpan;
        }
    }

    private double TimeToX(double seconds)
    {
        ViewWindow(out double start, out double span);
        return (seconds - start) / span * Bounds.Width;
    }

    private double XToTime(double x)
    {
        ViewWindow(out double start, out double span);
        return start + (x / Math.Max(1.0, Bounds.Width) * span);
    }

    private long XToFrame(double x)
    {
        if (_data == null)
            return 0;
        return Math.Clamp((long)Math.Round(XToTime(x) * _data.SampleRate), 0L, _data.TotalFrames);
    }

    // ---- drawing -------------------------------------------------------------------------------------------------------------

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width;
        double h = Bounds.Height;
        using var clip = context.PushClip(new Rect(0, 0, w, h));
        context.DrawRectangle(ThemeColors.Neutral[1], null, new Rect(0, 0, w, h));
        if (_data == null || w < 4)
            return;

        ViewWindow(out double start, out double span);
        DrawRuler(context, w, start, span);

        int channels = _data.Channels;
        int columns = Math.Max(1, (int)w);
        if (_mins.Length < columns)
        {
            _mins = new float[columns];
            _maxs = new float[columns];
        }

        double bucketsPerSec = _data.BucketsPerSecond;
        double startBucket = start * bucketsPerSec;
        double bucketsPerColumn = span * bucketsPerSec / columns;

        for (int c = 0; c < channels; c++)
        {
            double top = RulerHeight + (c * LaneHeight);
            double mid = top + (LaneHeight / 2);
            double half = (LaneHeight / 2) - 4;
            bool kept = c < Highlight.Length && Highlight[c];
            bool silent = !_live && c < _peaks.Length && _peaks[c] < 0.01f;

            context.DrawRectangle(c % 2 == 0 ? ThemeColors.Neutral[1] : ThemeColors.Neutral[2], null, new Rect(0, top, w, LaneHeight));
            context.DrawRectangle(ThemeColors.Neutral[5], null, new Rect(0, mid, w, 1));

            _data.GetColumns(c, startBucket, bucketsPerColumn, columns, _mins, _maxs);

            // zoom: every lane is scaled to its own loudest peak (never for a silent lane in review, that would only show noise)
            float scale = 1f;
            if (ZoomIn)
            {
                if (_live)
                {
                    float seen = 0f;
                    for (int x = 0; x < columns; x++)
                    {
                        if (_maxs[x] >= _mins[x])
                            seen = Math.Max(seen, Math.Max(Math.Abs(_mins[x]), Math.Abs(_maxs[x])));
                    }
                    float target = 1f / Math.Max(seen, 0.05f); // at most 20 x, so room noise is not blown up into a full wave
                    if (c < _liveScale.Length)
                    {
                        _liveScale[c] = target < _liveScale[c] ? target : _liveScale[c] + ((target - _liveScale[c]) * 0.08f);
                        scale = _liveScale[c];
                    }
                }
                else if (!silent && c < _peaks.Length && _peaks[c] > 0.001f)
                {
                    scale = 1f / _peaks[c];
                }
            }

            IBrush wave = _live ? ThemeColors.Success[8] : kept || channels == 1 ? ThemeColors.Primary[8] : ThemeColors.Neutral[8];
            for (int x = 0; x < columns; x++)
            {
                float mn = _mins[x];
                float mx = _maxs[x];
                if (mx < mn)
                    continue;
                double y0 = mid - (Math.Clamp(mx * scale, -1f, 1f) * half);
                double y1 = mid - (Math.Clamp(mn * scale, -1f, 1f) * half);
                context.DrawRectangle(wave, null, new Rect(x, y0, 1, Math.Max(1.0, y1 - y0)));
            }

            if (silent)
                context.DrawRectangle(SilentTint, null, new Rect(0, top, w, LaneHeight));

            DrawLaneLabel(context, c, top, kept, silent);
            if (c < channels - 1)
                context.DrawRectangle(ThemeColors.Neutral[4], null, new Rect(0, top + LaneHeight - 1, w, 1));
            if (!_live && kept && channels > 1)
                context.DrawRectangle(ThemeColors.Primary[8], null, new Rect(0, top, 3, LaneHeight));
        }

        if (!_live && Playhead >= 0)
        {
            double px = TimeToX(Playhead / (double)_data.SampleRate);
            if (px >= 0 && px <= w)
                context.DrawRectangle(ThemeColors.Neutral[15], null, new Rect(Math.Round(px), RulerHeight, 1, h - RulerHeight));
        }
    }

    private void DrawLaneLabel(DrawingContext context, int channel, double top, bool kept, bool silent)
    {
        string text = channel < _labels.Length ? _labels[channel] : "Ch " + (channel + 1);
        if (!_live && channel < _peaks.Length)
        {
            float p = _peaks[channel];
            text += silent ? "  -  no sound" : "  -  " + (20.0 * Math.Log10(Math.Max(p, 1e-6))).ToString("0.0", CultureInfo.InvariantCulture) + " dB";
        }
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, 10, kept || _live ? ThemeColors.Neutral[14] : ThemeColors.Neutral[10]);
        context.DrawText(ft, new Point(9, top + 4));
    }

    private void DrawRuler(DrawingContext context, double w, double start, double span)
    {
        context.DrawRectangle(ThemeColors.Neutral[3], null, new Rect(0, 0, w, RulerHeight));
        context.DrawRectangle(ThemeColors.Neutral[5], null, new Rect(0, RulerHeight - 1, w, 1));
        double[] steps = [0.01, 0.02, 0.05, 0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800, 3600];
        double tick = steps[^1];
        foreach (double s in steps)
        {
            if (s / span * w >= 70)
            {
                tick = s;
                break;
            }
        }

        double first = Math.Ceiling(start / tick) * tick;
        for (double t = first; t <= start + span; t += tick)
        {
            double x = (t - start) / span * w;
            context.DrawRectangle(ThemeColors.Neutral[8], null, new Rect(Math.Round(x), RulerHeight - 6, 1, 5));
            var ft = new FormattedText(FormatTime(t, tick), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, 9, ThemeColors.Neutral[10]);
            context.DrawText(ft, new Point(x + 4, 3));
        }
    }

    public static string FormatTime(double seconds, double resolution = 0.1)
    {
        int m = (int)(seconds / 60);
        double s = seconds - (m * 60);
        if (resolution >= 1.0)
            return $"{m}:{(int)Math.Round(s):00}";
        return resolution >= 0.1 ? $"{m}:{s.ToString("00.0", CultureInfo.InvariantCulture)}" : $"{m}:{s.ToString("00.00", CultureInfo.InvariantCulture)}";
    }

    // ---- mouse ---------------------------------------------------------------------------------------------------------------

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_data == null || _live)
            return;

        PointerPoint pt = e.GetCurrentPoint(this);
        Point p = pt.Position;
        if (pt.Properties.IsMiddleButtonPressed)
        {
            _drag = Drag.Pan;
            _panAnchorX = p.X;
            _panAnchorStart = _viewStart;
            e.Pointer.Capture(this);
            return;
        }
        if (!pt.Properties.IsLeftButtonPressed)
            return;

        _drag = Drag.Seek;
        if (p.Y >= RulerHeight)
        {
            int lane = (int)((p.Y - RulerHeight) / LaneHeight);
            if (lane >= 0 && lane < _data.Channels)
                LaneClicked?.Invoke(lane);
        }
        SeekRequested?.Invoke(XToFrame(p.X));
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_data == null || _live)
            return;

        Point p = e.GetPosition(this);
        switch (_drag)
        {
            case Drag.Seek:
                SeekRequested?.Invoke(XToFrame(p.X));
                break;
            case Drag.Pan:
                double dt = (_panAnchorX - p.X) / Math.Max(1.0, Bounds.Width) * _viewSpan;
                _viewStart = Math.Clamp(_panAnchorStart + dt, 0.0, Math.Max(0.0, _data.Seconds - _viewSpan));
                InvalidateVisual();
                break;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _drag = Drag.None;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_data == null || _live)
            return;

        double total = Math.Max(0.05, _data.Seconds);
        if ((e.KeyModifiers & KeyModifiers.Shift) != 0)
        {
            double step = _viewSpan * 0.15 * -Math.Sign(e.Delta.Y);
            _viewStart = Math.Clamp(_viewStart + step, 0.0, Math.Max(0.0, total - _viewSpan));
        }
        else
        {
            double anchorX = e.GetPosition(this).X;
            double anchorT = XToTime(anchorX);
            double factor = e.Delta.Y > 0 ? 1 / 1.3 : 1.3;
            _viewSpan = Math.Clamp(_viewSpan * factor, Math.Min(0.05, total), total);
            _viewStart = Math.Clamp(anchorT - (anchorX / Math.Max(1.0, Bounds.Width) * _viewSpan), 0.0, Math.Max(0.0, total - _viewSpan));
        }
        InvalidateVisual();
        e.Handled = true;
    }
}
