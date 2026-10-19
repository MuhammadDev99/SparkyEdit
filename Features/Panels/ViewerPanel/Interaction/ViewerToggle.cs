namespace SparkyEdit.ViewerPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Themes;
using System;

/// <summary>
/// A small labelled on/off chip for the viewer's info strip. Each one is independent, so several can be on at the same time.
/// Fires <see cref="Toggled"/> after a left click flipped <see cref="IsChecked"/>.
/// </summary>
public sealed class ViewerToggle : Border
{
    private readonly TextBlock? _text;
    private readonly Avalonia.Controls.Shapes.Path? _icon;   // an icon toggle (the snapping magnet) draws this instead of a label
    private bool _isChecked;
    private bool _isHovered;

    public event Action<bool>? Toggled;

    /// <summary>Path data (24 x 24 box) of the magnet icon of the snapping toggle.</summary>
    public const string MagnetPath = "M3,7V13A9,9 0 0,0 12,22A9,9 0 0,0 21,13V7H17V13A5,5 0 0,1 12,18A5,5 0 0,1 7,13V7M17,5H21V2H17M3,5H7V2H3";

    /// <summary>An on/off chip that shows an icon (path data of a 24 x 24 box) instead of a label.</summary>
    public ViewerToggle(string iconPath, string tip, bool icon)
    {
        _icon = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(iconPath),
            Stretch = Stretch.Uniform,
            Width = 13,
            Height = 13,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Child = _icon;
        Padding = new Thickness(7, 3);
        CornerRadius = new CornerRadius(3);
        BorderThickness = new Thickness(1);
        Cursor = new Cursor(StandardCursorType.Hand);
        VerticalAlignment = VerticalAlignment.Center;
        ToolTip.SetTip(this, tip);
        Refresh();
    }

    public ViewerToggle(string label, string tip)
    {
        _text = new TextBlock
        {
            Text = label,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            IsHitTestVisible = false,
        };
        Child = _text;
        Padding = new Thickness(8, 2);
        CornerRadius = new CornerRadius(3);
        BorderThickness = new Thickness(1);
        Cursor = new Cursor(StandardCursorType.Hand);
        VerticalAlignment = VerticalAlignment.Center;
        ToolTip.SetTip(this, tip);
        Refresh();
    }

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value)
                return;
            _isChecked = value;
            Refresh();
        }
    }

    private void Refresh()
    {
        Background = _isChecked ? ThemeColors.Primary[9] : (_isHovered ? ThemeColors.Neutral[4] : ThemeColors.Neutral[3]);
        BorderBrush = _isChecked ? ThemeColors.Primary[9] : ThemeColors.Neutral[5];
        IBrush foreground = _isChecked ? ThemeColors.Neutral[14] : ThemeColors.Neutral[8];
        if (_text != null)
            _text.Foreground = foreground;
        if (_icon != null)
            _icon.Fill = foreground;
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        _isHovered = true;
        Refresh();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _isHovered = false;
        Refresh();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.InitialPressMouseButton != MouseButton.Left)
            return;
        e.Handled = true;
        IsChecked = !IsChecked;
        Toggled?.Invoke(IsChecked);
    }
}
