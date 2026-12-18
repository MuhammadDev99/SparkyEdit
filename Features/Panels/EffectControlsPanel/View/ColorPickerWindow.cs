namespace SparkyEdit.EffectControlsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using SparkyEdit.Themes;
using SparkyEdit.ViewerPanel;
using System;
using System.Globalization;

/// <summary>
/// The colour selector window of a colour parameter (Text colour, Outline Color, Shadow Color ...): a saturation / brightness square, a hue bar, a hex box and R / G / B boxes, with the
/// original colour next to the new one. The colours here are the ones seen on screen (sRGB 0..255), like the swatch and the R / G / B fields of the row.
/// <para>
/// The window reports through one callback: <c>changed(r, g, b, final)</c> with <c>final</c> false while the colour is being dragged or typed (a live preview) and true when it is let go / confirmed,
/// so the caller can write one undo step per pick. Not modal: the viewer stays usable behind it, so the colour can be judged on the picture. One window at a time: opening it again replaces the open one.
/// </para>
/// </summary>
public static class ColorPickerWindow
{
    private static Window? s_window;

    public static void Show(Window? owner, string title, byte r, byte g, byte b, Action<byte, byte, byte, bool> changed)
    {
        ArgumentNullException.ThrowIfNull(changed);
        s_window?.Close();

        // An owned window keeps the timeline's single-key shortcuts out of the boxes, so there is always an owner
        owner ??= (Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;

        var picker = new Picker(r, g, b, changed) { Margin = new Thickness(16) };
        var window = new Window
        {
            Title = title,
            SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeColors.Neutral[2],
            RequestedThemeVariant = global::SparkyEdit.Features.ThemeService.CurrentVariant,
            Content = picker,
        };
        picker.CloseRequested += () => window.Close();
        window.Closed += (_, _) =>
        {
            picker.StopEyedropper(); // the viewer must not keep waiting for a click for a window that is gone
            picker.Commit(); // a colour that was typed but not confirmed yet is kept
            if (ReferenceEquals(s_window, window))
                s_window = null;
        };

        s_window = window;
        if (owner != null)
            window.Show(owner);
        else
            window.Show();
    }

    // ------------------------------------------------------------------ colour maths

    public static void RgbToHsv(byte r, byte g, byte b, out double h, out double s, out double v)
    {
        double rf = r / 255.0, gf = g / 255.0, bf = b / 255.0;
        double max = Math.Max(rf, Math.Max(gf, bf));
        double min = Math.Min(rf, Math.Min(gf, bf));
        double d = max - min;
        v = max;
        s = max <= 0.0 ? 0.0 : d / max;
        if (d <= 1e-9)
            h = 0.0;
        else if (max == rf)
            h = 60.0 * (((gf - bf) / d) % 6.0);
        else if (max == gf)
            h = 60.0 * (((bf - rf) / d) + 2.0);
        else
            h = 60.0 * (((rf - gf) / d) + 4.0);
        if (h < 0.0)
            h += 360.0;
    }

    public static (byte R, byte G, byte B) HsvToRgb(double h, double s, double v)
    {
        double c = v * s;
        double hp = Math.Clamp(h, 0.0, 360.0) / 60.0;
        double x = c * (1.0 - Math.Abs((hp % 2.0) - 1.0));
        double m = v - c;
        double r, g, b;
        if (hp < 1.0)
            (r, g, b) = (c, x, 0.0);
        else if (hp < 2.0)
            (r, g, b) = (x, c, 0.0);
        else if (hp < 3.0)
            (r, g, b) = (0.0, c, x);
        else if (hp < 4.0)
            (r, g, b) = (0.0, x, c);
        else if (hp < 5.0)
            (r, g, b) = (x, 0.0, c);
        else
            (r, g, b) = (c, 0.0, x);
        return (ToByte(r + m), ToByte(g + m), ToByte(b + m));
    }

    private static byte ToByte(double v) => (byte)Math.Round(Math.Clamp(v, 0.0, 1.0) * 255.0);

    // ------------------------------------------------------------------ the form

    private sealed class Picker : StackPanel
    {
        private const double SvW = 268, SvH = 160, HueW = 268, HueH = 16;

        private readonly Action<byte, byte, byte, bool> _changed;
        private readonly byte _r0, _g0, _b0;

        private double _h, _s, _v;
        private byte _r, _g, _b;
        private bool _updating;
        private bool _pending; // a change was reported as a preview and not yet as final

        private readonly Border _svHue = new();
        private readonly Ellipse _svMarker;
        private readonly Border _hueMarker;
        private readonly Border _newSwatch;
        private readonly TextBox _hex;
        private readonly TextBox[] _rgb = new TextBox[3];
        private readonly Button _eye;
        private readonly Border _hoverSwatch;
        private readonly TextBlock _hoverText;
        private bool _eyeOn;
        private readonly StackPanel? _hoverRow;

        public event Action? CloseRequested;

        public Picker(byte r, byte g, byte b, Action<byte, byte, byte, bool> changed)
        {
            _changed = changed;
            (_r0, _g0, _b0) = (r, g, b);
            (_r, _g, _b) = (r, g, b);
            RgbToHsv(r, g, b, out _h, out _s, out _v);
            Spacing = 10;

            // ---- saturation (left -> right) and brightness (top -> bottom) square for the current hue
            var sv = new Grid { Width = SvW, Height = SvH, ClipToBounds = true, Cursor = new Cursor(StandardCursorType.Cross), HorizontalAlignment = HorizontalAlignment.Left };
            sv.Children.Add(_svHue);
            sv.Children.Add(new Border
            {
                Background = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
                    GradientStops = { new GradientStop(Colors.White, 0), new GradientStop(Color.FromArgb(0, 255, 255, 255), 1) },
                },
            });
            sv.Children.Add(new Border
            {
                Background = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),
                    GradientStops = { new GradientStop(Color.FromArgb(0, 0, 0, 0), 0), new GradientStop(Colors.Black, 1) },
                },
            });
            _svMarker = new Ellipse { Width = 14, Height = 14, Stroke = Brushes.White, StrokeThickness = 2, Fill = Brushes.Transparent };
            sv.Children.Add(new Canvas { IsHitTestVisible = false, Children = { _svMarker } });
            Track(sv, p =>
            {
                _s = Math.Clamp(p.X / SvW, 0.0, 1.0);
                _v = 1.0 - Math.Clamp(p.Y / SvH, 0.0, 1.0);
                FromHsv(notify: true);
            });
            Children.Add(sv);

            // ---- hue bar
            var hue = new Grid { Width = HueW, Height = HueH, ClipToBounds = false, Cursor = new Cursor(StandardCursorType.Hand), HorizontalAlignment = HorizontalAlignment.Left };
            hue.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(3),
                Background = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
                    GradientStops =
                    {
                        new GradientStop(Color.FromRgb(255, 0, 0), 0.0 / 6.0),
                        new GradientStop(Color.FromRgb(255, 255, 0), 1.0 / 6.0),
                        new GradientStop(Color.FromRgb(0, 255, 0), 2.0 / 6.0),
                        new GradientStop(Color.FromRgb(0, 255, 255), 3.0 / 6.0),
                        new GradientStop(Color.FromRgb(0, 0, 255), 4.0 / 6.0),
                        new GradientStop(Color.FromRgb(255, 0, 255), 5.0 / 6.0),
                        new GradientStop(Color.FromRgb(255, 0, 0), 6.0 / 6.0),
                    },
                },
            });
            _hueMarker = new Border { Width = 6, Height = HueH + 4, Background = Brushes.White, BorderBrush = Brushes.Black, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(2) };
            hue.Children.Add(new Canvas { IsHitTestVisible = false, Children = { _hueMarker } });
            Track(hue, p =>
            {
                _h = Math.Clamp(p.X / HueW, 0.0, 0.99999) * 360.0;
                FromHsv(notify: true);
            });
            Children.Add(hue);

            // ---- hex + original / new swatches
            _hex = MakeBox(width: double.NaN);
            _hex.HorizontalAlignment = HorizontalAlignment.Stretch;
            _hex.MaxLength = 7;
            _hex.TextChanged += (_, _) =>
            {
                if (_updating)
                    return;
                if (TryParseHex(_hex.Text, out byte hr, out byte hg, out byte hb))
                    SetRgb(hr, hg, hb, notify: true);
            };
            Wire(_hex);

            var oldSwatch = new Border
            {
                Width = 36, Height = 28, CornerRadius = new CornerRadius(4, 0, 0, 4), Background = new SolidColorBrush(Color.FromRgb(r, g, b)),
                Cursor = new Cursor(StandardCursorType.Hand),
            };
            ToolTip.SetTip(oldSwatch, "Original colour (click to go back to it)");
            oldSwatch.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(oldSwatch).Properties.IsLeftButtonPressed)
                    return;
                SetRgb(_r0, _g0, _b0, notify: true);
                Commit();
                e.Handled = true;
            };
            _newSwatch = new Border { Width = 36, Height = 28, CornerRadius = new CornerRadius(0, 4, 4, 0), Background = new SolidColorBrush(Color.FromRgb(r, g, b)) };
            var swatches = new StackPanel { Orientation = Orientation.Horizontal, Children = { oldSwatch, _newSwatch } };
            var hexLbl = Label("Hex");
            var hexRow = new Grid
            {
                Width = SvW,
                HorizontalAlignment = HorizontalAlignment.Left,
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                ColumnSpacing = 8,
            };
            Grid.SetColumn(hexLbl, 0);
            Grid.SetColumn(_hex, 1);
            Grid.SetColumn(swatches, 2);
            hexRow.Children.Add(hexLbl);
            hexRow.Children.Add(_hex);
            hexRow.Children.Add(swatches);
            Children.Add(hexRow);

            // ---- R G B
            var rgbRow = new Grid
            {
                Width = SvW,
                HorizontalAlignment = HorizontalAlignment.Left,
                ColumnDefinitions = new ColumnDefinitions("*,8,*,8,*"),
            };
            string[] names = ["R", "G", "B"];
            for (int i = 0; i < 3; i++)
            {
                int index = i;
                TextBox box = MakeBox(width: double.NaN);
                box.HorizontalAlignment = HorizontalAlignment.Stretch;
                box.MaxLength = 3;
                box.TextChanged += (_, _) =>
                {
                    if (_updating)
                        return;
                    if (!int.TryParse(box.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int value))
                        return;
                    byte c = (byte)Math.Clamp(value, 0, 255);
                    SetRgb(index == 0 ? c : _r, index == 1 ? c : _g, index == 2 ? c : _b, notify: true);
                };
                Wire(box);
                _rgb[i] = box;
                var cell = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 5 };
                var lbl = Label(names[i]);
                Grid.SetColumn(lbl, 0);
                Grid.SetColumn(box, 1);
                cell.Children.Add(lbl);
                cell.Children.Add(box);
                Grid.SetColumn(cell, i * 2);
                rgbRow.Children.Add(cell);
            }
            Children.Add(rgbRow);

            _eye = new Button { Content = "Pick from viewer", Foreground = ThemeColors.Neutral[14], HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
            ToolTip.SetTip(_eye, "Click, then click or drag on the picture in the viewer to take the colour under the mouse (read from the footage without effects)");
            _eye.Click += (_, _) => ToggleEyedropper();

            _hoverSwatch = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(4), BorderBrush = ThemeColors.Neutral[7], BorderThickness = new Thickness(1), Background = Brushes.Transparent };
            _hoverText = new TextBlock { FontSize = 12, Foreground = ThemeColors.Neutral[10], VerticalAlignment = VerticalAlignment.Center, Text = "" };
            var hoverRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, MaxWidth = SvW, IsVisible = false, Children = { _hoverSwatch, _hoverText } };
            _hoverRow = hoverRow;
            Children.Add(hoverRow);

            var done = new Button { Content = "Done", Foreground = ThemeColors.Neutral[14], MinWidth = 84, IsCancel = true, HorizontalContentAlignment = HorizontalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Stretch };
            done.Click += (_, _) => CloseRequested?.Invoke();
            var buttons = new Grid
            {
                Width = SvW,
                HorizontalAlignment = HorizontalAlignment.Left,
                ColumnDefinitions = new ColumnDefinitions("*,8,Auto"),
            };
            Grid.SetColumn(_eye, 0);
            Grid.SetColumn(done, 2);
            buttons.Children.Add(_eye);
            buttons.Children.Add(done);
            Children.Add(buttons);

            Refresh();
        }

        // ------------------------------------------------------------------ eyedropper

        private void ToggleEyedropper()
        {
            if (_eyeOn)
            {
                CameraViewerWindow.CancelEyedropper();
                return;
            }

            _eyeOn = CameraViewerWindow.BeginEyedropper(
                (r, g, b, final) =>
                {
                    SetRgb(r, g, b, notify: true);
                    if (final)
                        Commit();
                },
                () =>
                {
                    _eyeOn = false;
                    Commit();
                    _eye.Content = "Pick from viewer";
                    _hoverRow!.IsVisible = false;
                },
                (r, g, b) =>
                {
                    _hoverSwatch.Background = new SolidColorBrush(Color.FromRgb(r, g, b));
                    _hoverText.Text = $"#{r:X2}{g:X2}{b:X2}   R {r}  G {g}  B {b}";
                });
            _eye.Content = _eyeOn ? "Cancel picking" : "The viewer is not ready";
            _hoverText.Text = "Move over the picture, click to pick";
            _hoverSwatch.Background = Brushes.Transparent;
            _hoverRow!.IsVisible = _eyeOn;
        }

        /// <summary>Switches the eyedropper off when this window had it on (the window closes, or a pick was made).</summary>
        public void StopEyedropper()
        {
            if (_eyeOn)
                CameraViewerWindow.CancelEyedropper();
        }

        /// <summary>Reports the colour as final when a preview of it is still pending (a drag ended, a box was left, Enter was pressed, the window closed).</summary>
        public void Commit()
        {
            if (!_pending)
                return;
            _pending = false;
            _changed(_r, _g, _b, true);
        }

        // ------------------------------------------------------------------ state

        private void FromHsv(bool notify)
        {
            (_r, _g, _b) = HsvToRgb(_h, _s, _v);
            Refresh();
            if (notify)
                Notify();
        }

        private void SetRgb(byte r, byte g, byte b, bool notify)
        {
            (_r, _g, _b) = (r, g, b);
            RgbToHsv(r, g, b, out double h, out double s, out double v);
            _s = s;
            _v = v;
            if (s > 1e-6 && v > 1e-6)
                _h = h; // a grey has no hue of its own: the bar keeps where it was
            Refresh();
            if (notify)
                Notify();
        }

        private void Notify()
        {
            _pending = true;
            _changed(_r, _g, _b, false);
        }

        private void Refresh()
        {
            _updating = true;
            try
            {
                (byte hr, byte hg, byte hb) = HsvToRgb(_h, 1.0, 1.0);
                _svHue.Background = new SolidColorBrush(Color.FromRgb(hr, hg, hb));
                _newSwatch.Background = new SolidColorBrush(Color.FromRgb(_r, _g, _b));

                Canvas.SetLeft(_svMarker, (_s * SvW) - 7);
                Canvas.SetTop(_svMarker, ((1.0 - _v) * SvH) - 7);
                Canvas.SetLeft(_hueMarker, (_h / 360.0 * HueW) - 3);
                Canvas.SetTop(_hueMarker, -2);

                string hex = $"#{_r:X2}{_g:X2}{_b:X2}";
                if (!_hex.IsFocused)
                    _hex.Text = hex;
                byte[] values = [_r, _g, _b];
                for (int i = 0; i < 3; i++)
                {
                    if (!_rgb[i].IsFocused)
                        _rgb[i].Text = values[i].ToString(CultureInfo.InvariantCulture);
                }
            }
            finally
            {
                _updating = false;
            }
        }

        // ------------------------------------------------------------------ controls

        /// <summary>Press and drag on <paramref name="target"/>: <paramref name="apply"/> gets the pointer position (in the control) on every move, and the colour is final when the button is let go.</summary>
        private void Track(Control target, Action<Point> apply)
        {
            bool down = false;
            target.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(target).Properties.IsLeftButtonPressed)
                    return;
                down = true;
                e.Pointer.Capture(target);
                apply(e.GetPosition(target));
                e.Handled = true;
            };
            target.PointerMoved += (_, e) =>
            {
                if (down)
                    apply(e.GetPosition(target));
            };
            target.PointerReleased += (_, e) =>
            {
                if (!down)
                    return;
                down = false;
                e.Pointer.Capture(null);
                apply(e.GetPosition(target));
                Commit();
            };
            target.PointerCaptureLost += (_, _) =>
            {
                if (!down)
                    return;
                down = false;
                Commit();
            };
        }

        /// <summary>A box confirms what was typed in it when it is left or Enter is pressed (while typing, the colour is only a preview).</summary>
        private void Wire(TextBox box)
        {
            box.LostFocus += (_, _) =>
            {
                Commit();
                Refresh(); // writes the colour back in a canonical form (#RRGGBB, 0..255)
            };
            box.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    Commit();
                    e.Handled = true;
                }
            };
        }

        private static TextBox MakeBox(double width) => new()
        {
            Width = width,
            Height = 28,
            FontSize = 12,
            Foreground = ThemeColors.Neutral[14],
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[5],
            VerticalContentAlignment = VerticalAlignment.Center,
        };

        private static TextBlock Label(string text) => new()
        {
            Text = text,
            FontSize = 11,
            Foreground = ThemeColors.Neutral[10],
            VerticalAlignment = VerticalAlignment.Center,
        };

        private static bool TryParseHex(string? text, out byte r, out byte g, out byte b)
        {
            r = g = b = 0;
            string t = (text ?? string.Empty).Trim().TrimStart('#');
            if (t.Length == 3)
                t = string.Concat(t[0], t[0], t[1], t[1], t[2], t[2]);
            if (t.Length != 6 || !uint.TryParse(t, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint value))
                return false;
            r = (byte)((value >> 16) & 0xFF);
            g = (byte)((value >> 8) & 0xFF);
            b = (byte)(value & 0xFF);
            return true;
        }
    }
}
