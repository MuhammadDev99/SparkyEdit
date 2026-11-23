namespace SparkyEdit.Helpers;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Themes;
using System;

/// <summary>
/// The search of the Transitions and Effects panels. <see cref="SearchToggle"/> sits at the right end of the Visual / Text / Audio row; while it is on, <see cref="SearchBar"/> takes the place of the category tabs
/// and the cards of the side that is showing are filtered by what is typed (all categories at once). The two helpers here do the matching and the "nothing found" line, so every side behaves the same.
/// </summary>
public static class PanelSearch
{
    /// <summary>True when every word of the query is found in the name or the category (case-insensitive). An empty query matches everything.</summary>
    public static bool Matches(string? query, string name, string category)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;

        foreach (string word in query.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (name.Contains(word, StringComparison.OrdinalIgnoreCase) || category.Contains(word, StringComparison.OrdinalIgnoreCase))
                continue;
            return false;
        }

        return true;
    }

    /// <summary>The line shown above an empty card list while a search finds nothing (the caller toggles <c>IsVisible</c>).</summary>
    public static TextBlock NoMatchLabel() => new()
    {
        Margin = new Thickness(16),
        FontSize = 11,
        TextWrapping = TextWrapping.Wrap,
        Foreground = ThemeColors.Neutral[10],
        IsVisible = false,
    };

    public static string NoMatchText(string? query) => "Nothing found for “" + (query ?? string.Empty).Trim() + "”.";
}

/// <summary>The magnifier pill at the right end of the mode row: lit (accent border) while the search is on. Same look as <see cref="ModeButton"/>.</summary>
public sealed class SearchToggle : Border
{
    private readonly Path _icon;
    private bool _hovered;
    private bool _active;

    public event Action? Click;

    public SearchToggle()
    {
        Padding = new Thickness(8, 3);
        CornerRadius = new CornerRadius(4);
        BorderThickness = new Thickness(1);
        Cursor = new Cursor(StandardCursorType.Hand);
        _icon = new Path
        {
            Data = Geometry.Parse("M5.5,1 A4.5,4.5 0 1 1 5.5,10 A4.5,4.5 0 1 1 5.5,1 Z M8.8,8.8 L12.5,12.5"),
            StrokeThickness = 1.6,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            Width = 14,
            Height = 14,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Child = _icon;
        ToolTip.SetTip(this, "Search (replaces the category tabs)");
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
        _icon.Stroke = _active ? ThemeColors.Primary[8] : ThemeColors.Neutral[10];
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

/// <summary>
/// The library switch beside the magnifier in the Effects and Transitions panels: off = the built-in ones, on (accent border) = the library, where your custom ones live (made with the Script panel, saved in the project).
/// </summary>
public sealed class LibraryToggle : Border
{
    private readonly Path _icon;
    private readonly string _noun;
    private bool _hovered;
    private bool _active;

    public event Action? Click;

    public LibraryToggle(string noun)
    {
        _noun = noun;
        Padding = new Thickness(8, 3);
        CornerRadius = new CornerRadius(4);
        BorderThickness = new Thickness(1);
        Cursor = new Cursor(StandardCursorType.Hand);
        _icon = new Path
        {
            // three books standing on a shelf
            Data = Geometry.Parse("M2.5,2 L2.5,11 M6,2 L6,11 M9.2,2.8 L11.8,10.4 M1,12.5 L13,12.5"),
            StrokeThickness = 1.6,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            Width = 14,
            Height = 14,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Child = _icon;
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
        _icon.Stroke = _active ? ThemeColors.Primary[8] : ThemeColors.Neutral[10];
        ToolTip.SetTip(this, _active
            ? $"Showing the library: your custom {_noun}. Click to go back to the built-in {_noun}."
            : $"Show the library: your custom {_noun} (made in the Script panel, saved with the project).");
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

/// <summary>The search row: a text box in the strip the tabs normally use (same height, so nothing jumps when it is switched). Escape closes it, Enter is swallowed so it cannot apply the selected card.</summary>
public sealed class SearchBar : Border
{
    private readonly TextBox _box;

    /// <summary>The text changed (the new text, not trimmed).</summary>
    public event Action<string>? QueryChanged;

    /// <summary>Escape was pressed in the box: the host turns the search off.</summary>
    public event Action? CloseRequested;

    public SearchBar(string placeholder)
    {
        Background = ThemeColors.Neutral[2];
        BorderBrush = ThemeColors.Neutral[4];
        BorderThickness = new Thickness(0, 0, 0, 1);
        Padding = new Thickness(6, 2);
        _box = global::SparkyEdit.AssetPanel.PanelTextBox.Create(placeholder);
        _box.TextChanged += (_, _) => QueryChanged?.Invoke(_box.Text ?? string.Empty);
        _box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                CloseRequested?.Invoke();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                e.Handled = true;
            }
        };
        Child = _box;
        IsVisible = false;
    }

    public string Query => _box.Text ?? string.Empty;

    /// <summary>Empties the box (without telling the host again when it was empty already).</summary>
    public void Clear() => _box.Text = string.Empty;

    public void FocusBox() => _box.Focus();
}
