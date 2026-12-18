namespace SparkyEdit.EffectControlsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SparkyEdit.EffectsPanel;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>
/// Interactive Lift / Gamma / Gain color wheels + Master luminance bars rendered directly inside the Color Wheels effect card.
/// Every wheel edits the underlying keyframeable <c>liftr..gainmaster</c> parameters via <see cref="IParamEditor"/>.
/// </summary>
internal sealed class ColorWheelsRow : StackPanel, IControlRow
{
    private readonly EffectRef _fx;
    private readonly IParamEditor _editor;
    private readonly WheelCell[] _wheels;
    private readonly Button _resetBtn;
    private bool _readOnly;

    public ColorWheelsRow(EffectRef fx, IParamEditor editor, EffectControl control)
    {
        _fx = fx;
        _editor = editor;
        Orientation = Orientation.Vertical;
        Spacing = 6;
        Margin = new Thickness(0, 4, 0, 4);

        var header = new DockPanel { LastChildFill = true };
        _resetBtn = new Button
        {
            Content = "Reset All",
            FontSize = 11,
            Padding = new Thickness(8, 2),
            Background = ThemeColors.Neutral[3],
            Foreground = ThemeColors.Neutral[11],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        _resetBtn.Click += (_, _) =>
        {
            if (!_readOnly)
                _editor.ResetEffect(_fx);
        };
        DockPanel.SetDock(_resetBtn, Dock.Right);
        header.Children.Add(_resetBtn);
        header.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(control.Label) ? "Color Wheels" : control.Label,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeColors.Neutral[10],
            VerticalAlignment = VerticalAlignment.Center,
        });
        Children.Add(header);

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*"),
            ColumnSpacing = 8,
        };

        _wheels =
        [
            new WheelCell(this, "Lift",  "liftr",  "liftg",  "liftb",  "liftmaster"),
            new WheelCell(this, "Gamma", "gammar", "gammag", "gammab", "gammamaster"),
            new WheelCell(this, "Gain",  "gainr",  "gaing",  "gainb",  "gainmaster"),
        ];

        for (int i = 0; i < _wheels.Length; i++)
        {
            Grid.SetColumn(_wheels[i], i);
            grid.Children.Add(_wheels[i]);
        }
        Children.Add(grid);
    }

    public void Refresh() { }

    public void Update(SectionModel section, int localFrame, bool readOnly)
    {
        _readOnly = readOnly;
        _resetBtn.IsEnabled = !readOnly && section.IsModified;

        var map = new Dictionary<string, double>(section.Rows.Count, StringComparer.Ordinal);
        foreach (RowModel row in section.Rows)
            map[row.Def.Key] = row.Value.X;

        foreach (WheelCell w in _wheels)
        {
            double r = map.GetValueOrDefault(w.RKey, 0.0);
            double g = map.GetValueOrDefault(w.GKey, 0.0);
            double b = map.GetValueOrDefault(w.BKey, 0.0);
            double m = map.GetValueOrDefault(w.MasterKey, 0.0);
            w.SetValues(r, g, b, m, readOnly);
        }
    }

    public void AbortScrub()
    {
        foreach (WheelCell w in _wheels)
            w.AbortScrub();
    }

    private void CommitWheel(WheelCell w, double r, double g, double b)
    {
        _editor.CommitMany(_fx,
        [
            (w.RKey, new ParamValue(Math.Round(r)), Components.X),
            (w.GKey, new ParamValue(Math.Round(g)), Components.X),
            (w.BKey, new ParamValue(Math.Round(b)), Components.X),
        ], w.Title + " Wheel");
    }

    private void ResetWheel(WheelCell w)
    {
        _editor.CommitMany(_fx,
        [
            (w.RKey, new ParamValue(0.0), Components.X),
            (w.GKey, new ParamValue(0.0), Components.X),
            (w.BKey, new ParamValue(0.0), Components.X),
            (w.MasterKey, new ParamValue(0.0), Components.X),
        ], "Reset " + w.Title);
    }

    private sealed class WheelCell : StackPanel
    {
        private readonly ColorWheelsRow _owner;
        private readonly WheelDisc _disc;
        private readonly MasterBar _master;
        private readonly TextBlock _valText;

        public string Title { get; }
        public string RKey { get; }
        public string GKey { get; }
        public string BKey { get; }
        public string MasterKey { get; }

        public WheelCell(ColorWheelsRow owner, string title, string rKey, string gKey, string bKey, string masterKey)
        {
            _owner = owner;
            Title = title;
            RKey = rKey;
            GKey = gKey;
            BKey = bKey;
            MasterKey = masterKey;

            Orientation = Orientation.Vertical;
            Spacing = 4;
            HorizontalAlignment = HorizontalAlignment.Center;

            Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = ThemeColors.Neutral[11],
                HorizontalAlignment = HorizontalAlignment.Center,
            });

            _disc = new WheelDisc(this);
            Children.Add(_disc);

            _master = new MasterBar(this);
            Children.Add(_master);

            _valText = new TextBlock
            {
                Text = "0, 0, 0 | 0",
                FontSize = 10,
                Foreground = ThemeColors.Neutral[8],
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            Children.Add(_valText);
        }

        public void SetValues(double r, double g, double b, double master, bool readOnly)
        {
            _disc.SetRgb(r, g, b, readOnly);
            _master.SetMaster(master, readOnly);
            _valText.Text = $"{Math.Round(r):0}, {Math.Round(g):0}, {Math.Round(b):0} | {Math.Round(master):0}";
        }

        public void AbortScrub() => _master.Abort();

        internal void OnDiscChanged(double r, double g, double b, bool commit)
        {
            _valText.Text = $"{Math.Round(r):0}, {Math.Round(g):0}, {Math.Round(b):0} | {Math.Round(_master.Value):0}";
            if (commit)
                _owner.CommitWheel(this, r, g, b);
        }

        internal void OnDiscReset() => _owner.ResetWheel(this);

        internal void BeginMasterScrub() => _owner._editor.BeginScrub(_owner._fx, MasterKey);
        internal void ScrubMaster(double v)
        {
            _valText.Text = $"{Math.Round(_disc.R):0}, {Math.Round(_disc.G):0}, {Math.Round(_disc.B):0} | {Math.Round(v):0}";
            _owner._editor.Scrub(new ParamValue(Math.Round(v)), Components.X);
        }
        internal void EndMasterScrub(bool commit) => _owner._editor.EndScrub(commit);
    }

    private sealed class WheelDisc : Control
    {
        private const int DiscSize = 86;
        private static readonly Lazy<WriteableBitmap> s_wheelBmp = new(BuildWheelBitmap);

        private readonly WheelCell _cell;
        private bool _readOnly;
        private bool _dragging;
        private double _px;
        private double _py;

        public double R { get; private set; }
        public double G { get; private set; }
        public double B { get; private set; }

        public WheelDisc(WheelCell cell)
        {
            _cell = cell;
            Width = DiscSize;
            Height = DiscSize;
            Cursor = new Cursor(StandardCursorType.Hand);
        }

        public void SetRgb(double r, double g, double b, bool readOnly)
        {
            _readOnly = readOnly;
            if (_dragging)
                return;
            R = r;
            G = g;
            B = b;
            _px = Math.Clamp((2.0 * r - g - b) / 300.0, -1.0, 1.0);
            _py = Math.Clamp((g - b) / 173.20508, -1.0, 1.0);
            double len = double.Hypot(_px, _py);
            if (len > 1.0)
            {
                _px /= len;
                _py /= len;
            }
            InvalidateVisual();
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (_readOnly)
                return;
            if (e.ClickCount == 2)
            {
                _cell.OnDiscReset();
                e.Handled = true;
                return;
            }
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                return;
            _dragging = true;
            e.Pointer.Capture(this);
            UpdateFromPoint(e.GetPosition(this), commit: false);
            e.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (_dragging)
                UpdateFromPoint(e.GetPosition(this), commit: false);
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (!_dragging)
                return;
            _dragging = false;
            e.Pointer.Capture(null);
            UpdateFromPoint(e.GetPosition(this), commit: true);
            e.Handled = true;
        }

        private void UpdateFromPoint(Point pt, bool commit)
        {
            double half = DiscSize * 0.5;
            double radius = half - 4.0;
            double nx = (pt.X - half) / radius;
            double ny = (half - pt.Y) / radius;
            double len = double.Hypot(nx, ny);
            if (len > 1.0)
            {
                nx /= len;
                ny /= len;
                len = 1.0;
            }
            _px = nx;
            _py = ny;

            double theta = Math.Atan2(ny, nx);
            double mag = len * 100.0;
            R = Math.Cos(theta) * mag;
            G = Math.Cos(theta - 2.0 * Math.PI / 3.0) * mag;
            B = Math.Cos(theta + 2.0 * Math.PI / 3.0) * mag;
            InvalidateVisual();
            _cell.OnDiscChanged(R, G, B, commit);
        }

        public override void Render(DrawingContext ctx)
        {
            double half = DiscSize * 0.5;
            double radius = half - 4.0;
            ctx.DrawImage(s_wheelBmp.Value, new Rect(0, 0, DiscSize, DiscSize));
            ctx.DrawEllipse(null, new Pen(ThemeColors.Neutral[5], 1.2), new Point(half, half), radius, radius);
            var crossPen = new Pen(new SolidColorBrush(Color.FromArgb(36, 255, 255, 255)), 1);
            ctx.DrawLine(crossPen, new Point(half - radius, half), new Point(half + radius, half));
            ctx.DrawLine(crossPen, new Point(half, half - radius), new Point(half, half + radius));

            double cx = half + _px * radius;
            double cy = half - _py * radius;
            ctx.DrawEllipse(Brushes.White, new Pen(Brushes.Black, 1.5), new Point(cx, cy), 4.5, 4.5);
        }

        private static WriteableBitmap BuildWheelBitmap()
        {
            var bmp = new WriteableBitmap(new PixelSize(DiscSize, DiscSize), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            using ILockedFramebuffer fb = bmp.Lock();
            unsafe
            {
                byte* ptr = (byte*)fb.Address;
                double half = DiscSize * 0.5;
                double radius = half - 4.0;
                for (int y = 0; y < DiscSize; y++)
                {
                    for (int x = 0; x < DiscSize; x++)
                    {
                        double dx = (x + 0.5 - half) / radius;
                        double dy = (half - (y + 0.5)) / radius;
                        double dist = double.Hypot(dx, dy);
                        int idx = y * fb.RowBytes + x * 4;
                        if (dist > 1.0)
                        {
                            ptr[idx + 0] = 0;
                            ptr[idx + 1] = 0;
                            ptr[idx + 2] = 0;
                            ptr[idx + 3] = 0;
                            continue;
                        }
                        double ang = Math.Atan2(dy, dx);
                        if (ang < 0) ang += 2.0 * Math.PI;
                        double hue = ang / (2.0 * Math.PI) * 6.0;
                        double sat = Math.Clamp(dist, 0.0, 1.0) * 0.85;
                        double val = 0.24 + 0.62 * sat;
                        HsvToRgb(hue, sat, val, out byte rr, out byte gg, out byte bb);
                        byte aa = dist > 0.96 ? (byte)Math.Clamp((1.0 - dist) / 0.04 * 255.0, 0.0, 255.0) : (byte)255;
                        ptr[idx + 0] = (byte)(bb * aa / 255);
                        ptr[idx + 1] = (byte)(gg * aa / 255);
                        ptr[idx + 2] = (byte)(rr * aa / 255);
                        ptr[idx + 3] = aa;
                    }
                }
            }
            return bmp;
        }

        private static void HsvToRgb(double h6, double s, double v, out byte r, out byte g, out byte b)
        {
            int i = (int)Math.Floor(h6) % 6;
            double f = h6 - Math.Floor(h6);
            double p = v * (1.0 - s);
            double q = v * (1.0 - f * s);
            double t = v * (1.0 - (1.0 - f) * s);
            (double rr, double gg, double bb) = i switch
            {
                0 => (v, t, p),
                1 => (q, v, p),
                2 => (p, v, t),
                3 => (p, q, v),
                4 => (t, p, v),
                _ => (v, p, q),
            };
            r = (byte)Math.Clamp(rr * 255.0, 0.0, 255.0);
            g = (byte)Math.Clamp(gg * 255.0, 0.0, 255.0);
            b = (byte)Math.Clamp(bb * 255.0, 0.0, 255.0);
        }
    }

    private sealed class MasterBar : Control
    {
        private readonly WheelCell _cell;
        private bool _readOnly;
        private bool _scrubbing;

        public double Value { get; private set; }

        public MasterBar(WheelCell cell)
        {
            _cell = cell;
            Width = 86;
            Height = 14;
            Cursor = new Cursor(StandardCursorType.SizeWestEast);
        }

        public void SetMaster(double value, bool readOnly)
        {
            _readOnly = readOnly;
            if (!_scrubbing)
            {
                Value = Math.Clamp(value, -100.0, 100.0);
                InvalidateVisual();
            }
        }

        public void Abort()
        {
            if (!_scrubbing)
                return;
            _scrubbing = false;
            _cell.EndMasterScrub(false);
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (_readOnly)
                return;
            if (e.ClickCount == 2)
            {
                _cell.BeginMasterScrub();
                Value = 0.0;
                _cell.ScrubMaster(0.0);
                _cell.EndMasterScrub(true);
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                return;
            _scrubbing = true;
            e.Pointer.Capture(this);
            _cell.BeginMasterScrub();
            UpdateFromX(e.GetPosition(this).X);
            e.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (_scrubbing)
                UpdateFromX(e.GetPosition(this).X);
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (!_scrubbing)
                return;
            _scrubbing = false;
            e.Pointer.Capture(null);
            UpdateFromX(e.GetPosition(this).X);
            _cell.EndMasterScrub(true);
            e.Handled = true;
        }

        private void UpdateFromX(double x)
        {
            double t = Math.Clamp(x / Math.Max(1.0, Bounds.Width), 0.0, 1.0);
            Value = t * 200.0 - 100.0;
            InvalidateVisual();
            _cell.ScrubMaster(Value);
        }

        public override void Render(DrawingContext ctx)
        {
            double w = Bounds.Width, h = Bounds.Height;
            var bg = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromRgb(20, 22, 28), 0),
                    new GradientStop(Color.FromRgb(95, 102, 118), 0.5),
                    new GradientStop(Color.FromRgb(230, 234, 242), 1),
                },
            };
            ctx.DrawRectangle(bg, new Pen(ThemeColors.Neutral[5], 1), new Rect(0, 2, w, h - 4), 4, 4);
            double kx = ((Value + 100.0) / 200.0) * w;
            ctx.DrawRectangle(Brushes.White, new Pen(Brushes.Black, 1), new Rect(Math.Clamp(kx - 2.5, 0, w - 5), 0, 5, h), 2, 2);
        }
    }
}
