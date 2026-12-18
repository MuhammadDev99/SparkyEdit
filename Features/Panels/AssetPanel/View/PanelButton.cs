namespace SparkyEdit.AssetPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Helpers;
using System;

/// <summary>
/// Small flat button used by the asset panel (Import, view mode, sort, type filters). Shows either a text label or an
/// icon (preferred; the tooltip then carries the name). Fires <see cref="Click"/> on release inside the button.
/// <see cref="IsActive"/> lights it up (used by the filter chips and the view-mode toggle).
/// </summary>
public sealed class PanelButton : Border
{
    private const double IconButtonWidth = 28;
    private const double IconSize = 16;

    private readonly TextBlock? _label;
    private readonly IconView? _icon;
    private readonly bool _accent;
    private readonly bool _accentOnHoverOnly;
    private bool _hovered;
    private bool _pressed;
    private bool _active;

    public event Action? Click;

    /// <summary>Text button.</summary>
    public PanelButton(string text, bool accent = false)
    {
        _accent = accent;
        ApplyShape();
        Padding = new Thickness(9, 0);
        MinWidth = 36;

        _label = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = accent ? FontWeight.SemiBold : FontWeight.Normal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Child = _label;
        Restyle();
    }

    /// <summary>Icon button; <paramref name="tooltip"/> names the action.</summary>
    public PanelButton(IconDrawAction icon, string tooltip, bool accent = false)
    {
        _accent = accent;
        ApplyShape();
        Padding = new Thickness(0);
        Width = IconButtonWidth;

        _icon = new IconView(icon, IconSize)
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Child = _icon;
        ToolTip.SetTip(this, tooltip);
        Restyle();
    }

    /// <summary>Icon + text button (e.g. "Import", "+ Add"); <paramref name="tooltip"/> describes the action.</summary>
    public PanelButton(IconDrawAction icon, string text, string tooltip, bool accent = false)
    {
        _accent = accent;
        _accentOnHoverOnly = true;
        ApplyShape();
        Padding = new Thickness(8, 0, 10, 0);
        MinWidth = 36;

        _icon = new IconView(icon, IconSize)
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _label = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = accent ? FontWeight.SemiBold : FontWeight.Normal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(5, 0, 0, 0),
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        row.Children.Add(_icon);
        row.Children.Add(_label);
        Child = row;
        ToolTip.SetTip(this, tooltip);
        Restyle();
    }

    private void ApplyShape()
    {
        Height = 24;
        CornerRadius = new CornerRadius(4);
        BorderThickness = new Thickness(1);
        Cursor = new Cursor(StandardCursorType.Hand);
        VerticalAlignment = VerticalAlignment.Center;
    }

    /// <summary>Label of a text button (empty for an icon button).</summary>
    public string Text
    {
        get => _label?.Text ?? string.Empty;
        set
        {
            if (_label != null)
                _label.Text = value;
        }
    }

    /// <summary>Swaps the icon of an icon button (e.g. the sort direction). Ignored for a text button.</summary>
    public IconDrawAction? Icon
    {
        get => _icon?.IconDraw;
        set
        {
            if (_icon != null)
                _icon.IconDraw = value;
        }
    }

    public bool IsActive
    {
        get => _active;
        set
        {
            if (_active == value) return;
            _active = value;
            Restyle();
        }
    }

    private void Restyle()
    {
        IBrush foreground;
        if (_accent && (_hovered || !_accentOnHoverOnly)) // with accentOnHoverOnly the button is plain like the others until the pointer is over it
        {
            Background = ThemeColors.Primary[9];
            BorderBrush = ThemeColors.Primary[9];
            foreground = ThemeColors.Neutral[15];
        }
        else
        {
            Background = _active ? ThemeColors.Neutral[6] : _hovered ? ThemeColors.Neutral[4] : Brushes.Transparent;
            BorderBrush = _active ? ThemeColors.Neutral[7] : Brushes.Transparent;
            foreground = _active ? ThemeColors.Neutral[15] : ThemeColors.Neutral[11];
        }

        if (_label != null)
            _label.Foreground = foreground;
        if (_icon != null)
            _icon.IconColor = foreground;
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
        Restyle();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        _pressed = true;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_pressed)
            return;

        _pressed = false;
        e.Pointer.Capture(null);
        e.Handled = true;

        if (new Rect(Bounds.Size).Contains(e.GetPosition(this)))
            Click?.Invoke();
    }
}
