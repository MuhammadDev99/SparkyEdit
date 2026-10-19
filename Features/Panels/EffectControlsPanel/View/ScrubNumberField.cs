namespace SparkyEdit.EffectControlsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Globalization;

/// <summary>
/// One number of an effect parameter (a Number parameter, or ONE component of a vector).
///   - Drag horizontally: Step per pixel, Ctrl = fine (x0.1), Shift = coarse (x10), clamped to the hard limits. Reported as
///     ScrubStarted / Scrubbed / ScrubEnded; nothing is written until release (the panel runs it as a session).
///   - Click without moving (&lt; 3 px) turns it into a text box: Enter / blur commits, Esc cancels, Tab moves on.
///   - A component the clips disagree on shows an em dash.
/// </summary>
public sealed class ScrubNumberField : Border
{
    private const double DragThreshold = 3;

    private readonly ParamDef _def;
    private readonly TextBlock _text;
    private readonly Grid _content;

    private double _value;
    private bool _mixed;
    private bool _readOnly;
    private bool _hovered;

    private bool _pressed;
    private bool _moved;
    private bool _scrubbing;
    private double _pressX;
    private double _lastX;
    private double _dragValue;
    private IPointer? _pointer;

    private bool _editing;
    private bool _editDone;

    public event Action? ScrubStarted;
    public event Action<double>? Scrubbed;

    /// <summary>true = commit the last value.</summary>
    public event Action<bool>? ScrubEnded;

    public event Action<double>? Committed;

    /// <summary>Tab / Shift+Tab while typing: true = backwards.</summary>
    public event Action<bool>? TabRequested;

    public ScrubNumberField(ParamDef def, string axisLabel = "", IBrush? axisBrush = null)
    {
        _def = def;

        Height = 22;
        MinWidth = 40;
        CornerRadius = new CornerRadius(3);
        BorderThickness = new Thickness(1);
        Background = ThemeColors.Neutral[3];
        BorderBrush = ThemeColors.Neutral[5];
        Cursor = new Cursor(StandardCursorType.SizeWestEast);
        ClipToBounds = true;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Center;

        _text = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeColors.Neutral[13],
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(3, 0, 4, 0),
        };

        _content = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), IsHitTestVisible = false };
        if (!string.IsNullOrEmpty(axisLabel))
        {
            var axis = new Border
            {
                Width = 14,
                Background = axisBrush ?? ThemeColors.Neutral[6],
                Child = new TextBlock
                {
                    Text = axisLabel,
                    FontSize = 10,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = ThemeColors.Neutral[15],
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            Grid.SetColumn(axis, 0);
            _content.Children.Add(axis);
        }
        Grid.SetColumn(_text, 1);
        _content.Children.Add(_text);
        Child = _content;

        Redraw();
    }

    public bool IsReadOnly
    {
        get => _readOnly;
        set
        {
            if (_readOnly == value)
                return;
            _readOnly = value;
            if (value)
            {
                AbortScrub();
                CancelEdit();
            }
            Cursor = new Cursor(value ? StandardCursorType.Arrow : StandardCursorType.SizeWestEast);
            Redraw();
        }
    }

    /// <summary>Shows a value from the model. Ignored while the user is dragging or typing in this field.</summary>
    public void SetValue(double value, bool mixed)
    {
        if (_pressed || _editing)
            return;
        if (_value == value && _mixed == mixed)
            return;
        _value = value;
        _mixed = mixed;
        Redraw();
    }

    private void Redraw()
    {
        bool showMixed = _mixed && !_scrubbing; // while dragging the field shows the live value, even if the clips disagreed
        _text.Text = showMixed ? "—" : Format(_scrubbing ? _dragValue : _value);
        _text.Foreground = _readOnly ? ThemeColors.Neutral[9] : showMixed ? ThemeColors.Neutral[11] : ThemeColors.Neutral[13];
        BorderBrush = _scrubbing || _editing ? ThemeColors.Primary[8] : _hovered && !_readOnly ? ThemeColors.Neutral[8] : ThemeColors.Neutral[5];
        Background = _readOnly ? ThemeColors.Neutral[2] : _hovered ? ThemeColors.Neutral[4] : ThemeColors.Neutral[3];
    }

    private string Format(double v)
    {
        if (_def.Unit == "dB" && v <= _def.Min)
            return "-inf dB";

        string number = v.ToString("F" + Math.Max(0, _def.Decimals), CultureInfo.InvariantCulture);
        if (number.StartsWith("-0", StringComparison.Ordinal) && double.Parse(number, CultureInfo.InvariantCulture) == 0.0)
            number = number[1..]; // "-0.0" looks like a bug

        if (_def.Unit.Length == 0)
            return number;
        return _def.Unit.Length > 2 ? number + " " + _def.Unit : number + _def.Unit;
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        _hovered = true;
        Redraw();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hovered = false;
        Redraw();
    }

    // ---- drag ----

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_editing || _readOnly || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        _pressed = true;
        _moved = false;
        _pressX = e.GetPosition(this).X;
        _lastX = _pressX;
        _dragValue = _value;
        _pointer = e.Pointer;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_pressed)
            return;

        double x = e.GetPosition(this).X;
        if (!_moved)
        {
            if (Math.Abs(x - _pressX) < DragThreshold)
                return;

            _moved = true;
            _scrubbing = true;
            _lastX = _pressX;
            ScrubStarted?.Invoke();
        }

        double factor = e.KeyModifiers.HasFlag(KeyModifiers.Control) ? 0.1 : e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 10.0 : 1.0;
        _dragValue = Math.Clamp(_dragValue + ((x - _lastX) * _def.Step * factor), _def.Min, _def.Max);
        _lastX = x;

        Redraw();
        Scrubbed?.Invoke(_dragValue);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_pressed)
            return;

        bool moved = _moved;
        double finalValue = _dragValue;
        EndPress();

        if (moved)
        {
            _value = finalValue;
            _mixed = false;
            Redraw();
            ScrubEnded?.Invoke(true);
        }
        else
        {
            BeginEdit();
        }
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);

        // Capture taken away mid-drag (pointer over the native viewer, window lost focus ...): commit what was shown
        if (_scrubbing)
        {
            double finalValue = _dragValue;
            EndPress(releaseCapture: false);
            _value = finalValue;
            _mixed = false;
            Redraw();
            ScrubEnded?.Invoke(true);
        }
        else
        {
            EndPress(releaseCapture: false);
        }
    }

    private void EndPress(bool releaseCapture = true)
    {
        IPointer? pointer = _pointer;
        _pressed = false;
        _moved = false;
        _scrubbing = false;
        _pointer = null;
        if (releaseCapture)
            pointer?.Capture(null);
    }

    /// <summary>Esc (the session was cancelled): forget the drag without reporting anything. The panel re-reads the model.</summary>
    public void AbortScrub()
    {
        if (!_pressed)
            return;
        EndPress();
        Redraw();
    }

    // ---- typing ----

    public void BeginEdit()
    {
        if (_editing || _readOnly)
            return;

        _editing = true;
        _editDone = false;

        TextBox box = SparkyEdit.AssetPanel.PanelTextBox.Create(null, 20);
        box.Padding = new Thickness(4, 0);
        box.Text = _mixed ? string.Empty : _value.ToString("0.######", CultureInfo.InvariantCulture);
        box.KeyDown += (_, e) =>
        {
            switch (e.Key)
            {
                case Key.Enter:
                    EndEdit(box, commit: true, restoreFocus: true);
                    e.Handled = true;
                    break;
                case Key.Escape:
                    EndEdit(box, commit: false, restoreFocus: true);
                    e.Handled = true;
                    break;
                case Key.Tab:
                    EndEdit(box, commit: true, restoreFocus: false);
                    TabRequested?.Invoke(e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                    e.Handled = true;
                    break;
            }
        };
        box.LostFocus += (_, _) => EndEdit(box, commit: true, restoreFocus: false);

        Child = box;
        Redraw();
        box.Focus();
        box.SelectAll();
    }

    private void CancelEdit()
    {
        if (_editing && Child is TextBox box)
            EndEdit(box, commit: false, restoreFocus: false);
    }

    private void EndEdit(TextBox box, bool commit, bool restoreFocus)
    {
        if (_editDone)
            return;
        _editDone = true;
        _editing = false;

        string? text = box.Text;
        Child = _content;

        if (restoreFocus)
            this.FindAncestorOfType<EffectControlsPanelControl>()?.Focus();

        if (commit && TryParse(text, out double typed))
        {
            typed = Math.Clamp(typed, _def.Min, _def.Max);
            if (_mixed || Math.Abs(typed - _value) > 1e-9)
            {
                _value = typed;
                _mixed = false;
                Redraw();
                Committed?.Invoke(typed);
                return;
            }
        }

        Redraw();
    }

    private bool TryParse(string? text, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        string s = text.Trim().Replace(',', '.');
        if (s.StartsWith("-inf", StringComparison.OrdinalIgnoreCase))
        {
            value = _def.Min;
            return double.IsFinite(_def.Min);
        }
        if (_def.Unit.Length > 0 && s.EndsWith(_def.Unit, StringComparison.OrdinalIgnoreCase))
            s = s[..^_def.Unit.Length].Trim();

        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }
}
