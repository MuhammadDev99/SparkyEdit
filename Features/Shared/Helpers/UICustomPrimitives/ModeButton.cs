namespace SparkyEdit.Helpers;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Themes;
using System;

/// <summary>
/// One pill of a mode switch such as the Visual / Text / Audio row at the top of the Transitions and Effects panels: an icon and a name, lit (accent border, brighter text) while its mode is showing.
/// The host builds a row of these, handles <see cref="Click"/> to switch, and sets <see cref="IsActive"/> on each one to match.
/// </summary>
public sealed class ModeButton : Border
{
    private readonly TextBlock _icon;
    private readonly TextBlock _name;
    private bool _hovered;
    private bool _active;

    public event Action? Click;

    public ModeButton(string icon, string name, string tip)
    {
        Padding = new Thickness(10, 3);
        CornerRadius = new CornerRadius(4);
        BorderThickness = new Thickness(1);
        Cursor = new Cursor(StandardCursorType.Hand);
        _icon = new TextBlock { Text = icon, FontSize = 13, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center };
        _name = new TextBlock { Text = name, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(_icon);
        row.Children.Add(_name);
        Child = row;
        ToolTip.SetTip(this, tip);
        Restyle();
    }

    public bool IsActive
    {
        get => _active;
        set
        {
            _active = value;
            Restyle();
        }
    }

    private void Restyle()
    {
        Background = _active ? ThemeColors.Neutral[1] : _hovered ? ThemeColors.Neutral[4] : ThemeColors.Neutral[3];
        BorderBrush = _active ? ThemeColors.Primary[8] : Brushes.Transparent;
        _icon.Foreground = _active ? ThemeColors.Primary[8] : ThemeColors.Neutral[10];
        _name.Foreground = _active ? ThemeColors.Neutral[15] : ThemeColors.Neutral[10];
        _name.FontWeight = _active ? FontWeight.SemiBold : FontWeight.Normal;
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
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            Click?.Invoke();
            e.Handled = true;
        }
    }
}
