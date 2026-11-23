namespace SparkyEdit.AssetPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Helpers;
using System;
using System.Collections.Generic;

/// <summary>
/// A folder in the Assets panel, drawn as a normal card (same size, corners, name and one-line summary as an <see cref="AssetCard"/>, and a list row in list view).
/// Its picture is a small mosaic of what is inside (up to four assets, with "+N" when there are more), so a folder can be judged at a glance without opening it.
/// The mosaic follows the cards' own pictures: when a thumbnail finishes loading, the folder shows it too.
/// </summary>
public sealed class FolderCard : Border
{
    private const int MaxPreviews = 4;
    private const string FolderShape = "M 1 3 L 6 3 L 8 5 L 15 5 L 15 14 L 1 14 Z";

    private readonly IReadOnlyList<AssetCard> _previews;
    private readonly int _more;
    private readonly string _idleInfo;
    private readonly string _detail;
    private readonly Border _mosaicHost;
    private readonly Grid _thumb;
    private readonly Border _badge;
    private readonly Border _nameHost;
    private readonly TextBlock _name;
    private readonly TextBlock _info;
    private readonly StackPanel _stack;
    private readonly Border _typeCell;
    private readonly TextBlock _detailText;
    private Grid? _row;
    private AssetViewMode _mode = AssetViewMode.Grid;
    private bool _hovered;
    private bool _dropHover;
    private readonly Action _onPreviewChanged;
    private readonly string _path;
    private bool _selected;
    private Point? _dragOrigin;
    private PointerPressedEventArgs? _dragTrigger;
    private const double DragThreshold = 5;

    /// <summary>The folder's path.</summary>
    public string Path => _path;

    /// <summary>A press on the card (the panel decides what it means: select, open on double click, menu).</summary>
    public event Action<FolderCard, PointerPressedEventArgs>? Pressed;

    /// <summary>The pointer was released on the card without dragging.</summary>
    public event Action<FolderCard>? Clicked;

    /// <summary>The pointer moved far enough with the button held: the folder is being dragged (to the timeline).</summary>
    public event Action<FolderCard, PointerPressedEventArgs>? DragStarted;

    public bool IsSelected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            Refresh();
        }
    }

    private bool _cut;

    /// <summary>Marked with Ctrl+X and waiting to be pasted into another folder: drawn see-through, like a cut asset.</summary>
    public bool IsCut
    {
        get => _cut;
        set
        {
            if (_cut == value) return;
            _cut = value;
            Opacity = value ? 0.45 : 1.0;
        }
    }

    /// <summary>How many assets a folder card shows pictures of at most.</summary>
    public static int PreviewCount => MaxPreviews;

    /// <param name="path">The folder's path (its name is the last part).</param>
    /// <param name="previews">Up to <see cref="PreviewCount"/> cards from inside the folder, best pictures first.</param>
    /// <param name="itemCount">How many assets are in the folder and the folders inside it.</param>
    /// <param name="folderCount">How many folders are directly inside it.</param>
    public FolderCard(string path, IReadOnlyList<AssetCard> previews, int itemCount, int folderCount)
    {
        _path = path;
        _previews = previews;
        _more = Math.Max(0, itemCount - previews.Count);

        string items = itemCount == 1 ? "1 item" : $"{itemCount} items";
        string folders = folderCount == 1 ? "1 folder" : $"{folderCount} folders";
        _idleInfo = itemCount == 0 && folderCount == 0 ? "empty" : folderCount > 0 ? $"{items}  ·  {folders}" : items;
        _detail = _idleInfo;

        Width = AssetCard.CardWidth;
        Margin = new Thickness(0, 0, 8, 8);
        CornerRadius = new CornerRadius(4);
        BorderThickness = new Thickness(1);
        Background = ThemeColors.Neutral[3];
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Hand);

        // ClipToBounds alone clips to the plain rectangle: clip to the rounded shape so the pictures follow the corners
        PropertyChanged += (_, e) =>
        {
            if (e.Property != BoundsProperty)
                return;
            var b = Bounds;
            Clip = b.Width > 0 && b.Height > 0 ? new RectangleGeometry(new Rect(0, 0, b.Width, b.Height), CornerRadius.TopLeft, CornerRadius.TopLeft) : null;
        };

        // ---- picture area ----
        _mosaicHost = new Border { IsHitTestVisible = false };
        _badge = new Border
        {
            Background = ThemeColors.Primary[8],
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(3),
            Margin = new Thickness(4),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Child = Glyph(ThemeColors.OnAccent, 12, 10),
        };
        _thumb = new Grid { Height = AssetCard.ThumbHeight, Background = ThemeColors.Neutral[2] };
        _thumb.Children.Add(_mosaicHost);
        _thumb.Children.Add(_badge);

        // ---- text area ----
        _name = new TextBlock
        {
            Text = AssetFolders.NameOf(path),
            FontSize = 11,
            Foreground = ThemeColors.Neutral[13],
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _nameHost = new Border { Height = 20, Margin = new Thickness(6, 3, 6, 0), Child = _name };
        _info = new TextBlock
        {
            FontSize = 10,
            Foreground = ThemeColors.Neutral[9],
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(6, 1, 6, 5),
        };

        // ---- list-mode cells ----
        _typeCell = new Border
        {
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = Glyph(ThemeColors.Primary[8], 16, 14),
        };
        ToolTip.SetTip(_typeCell, "Folder");
        _detailText = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeColors.Neutral[9],
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Text = _detail,
        };

        _stack = new StackPanel { Orientation = Orientation.Vertical };
        _stack.Children.Add(_thumb);
        _stack.Children.Add(_nameHost);
        _stack.Children.Add(_info);
        Child = _stack;

        RebuildMosaic();
        Refresh();

        // follow the cards' pictures while this card is on screen (the card is rebuilt whenever the folders change, so nothing outlives it)
        _onPreviewChanged = RebuildMosaic;
        AttachedToVisualTree += (_, _) =>
        {
            foreach (var card in _previews)
            {
                card.PreviewChanged -= _onPreviewChanged;
                card.PreviewChanged += _onPreviewChanged;
            }
            RebuildMosaic(); // a picture may have arrived between building the card and showing it
        };
        DetachedFromVisualTree += (_, _) =>
        {
            foreach (var card in _previews)
                card.PreviewChanged -= _onPreviewChanged;
        };
    }

    // =========================================================================
    // LOOK
    // =========================================================================

    /// <summary>The folder-shaped glyph (the same outline the folder tiles always used).</summary>
    private static Control Glyph(IBrush fill, double width, double height) => new Avalonia.Controls.Shapes.Path
    {
        Data = Geometry.Parse(FolderShape),
        Fill = fill,
        Width = width,
        Height = height,
        Stretch = Stretch.Uniform,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false,
    };

    /// <summary>Where picture <paramref name="i"/> of <paramref name="n"/> goes in the 3 x 3 grid (the middle row / column is a one pixel gap).</summary>
    private static (int Col, int Row, int ColSpan, int RowSpan) Slot(int n, int i) => n switch
    {
        1 => (0, 0, 3, 3),
        2 => (i == 0 ? 0 : 2, 0, 1, 3),
        3 => i == 0 ? (0, 0, 1, 3) : (2, i == 1 ? 0 : 2, 1, 1),
        _ => (i % 2 == 0 ? 0 : 2, i < 2 ? 0 : 2, 1, 1),
    };

    private void RebuildMosaic()
    {
        bool grid = _mode == AssetViewMode.Grid;
        int n = Math.Min(_previews.Count, MaxPreviews);

        if (n == 0)
        {
            // an empty folder: just the big folder shape
            var empty = new Grid { Background = ThemeColors.Neutral[2] };
            var shape = Glyph(ThemeColors.Primary[8], grid ? 34 : 18, grid ? 30 : 16);
            shape.Opacity = 0.45;
            empty.Children.Add(shape);
            _mosaicHost.Child = empty;
            return;
        }

        var mosaic = new Grid
        {
            Background = ThemeColors.Neutral[3], // shows through the one pixel gaps between the pictures
            ColumnDefinitions = new ColumnDefinitions("*,1,*"),
            RowDefinitions = new RowDefinitions("*,1,*"),
        };

        for (int i = 0; i < n; i++)
        {
            var card = _previews[i];
            var cell = new Grid { Background = ThemeColors.Neutral[2], ClipToBounds = true };

            if (card.PreviewImage is { } picture)
            {
                cell.Children.Add(new Image { Source = picture, Stretch = card.PreviewStretch, IsHitTestVisible = false });
            }
            else
            {
                // no picture (yet, or never: audio, captions, lights ...): its type icon, in the type's colour
                cell.Children.Add(new IconView(card.GlyphIcon, n == 1 ? (grid ? 26 : 16) : (grid ? 15 : 11))
                {
                    IconColor = AssetFormat.TypeBrush(card.Asset.Type),
                    Opacity = 0.8,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }

            // the last picture says how many more are inside
            if (grid && _more > 0 && i == n - 1)
            {
                cell.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(185, 0, 0, 0)),
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(4, 1),
                    Margin = new Thickness(3),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    IsHitTestVisible = false,
                    Child = new TextBlock
                    {
                        Text = $"+{_more:N0}",
                        FontSize = 10,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = ThemeColors.Neutral[14],
                    },
                });
            }

            var (col, row, colSpan, rowSpan) = Slot(n, i);
            Grid.SetColumn(cell, col);
            Grid.SetRow(cell, row);
            Grid.SetColumnSpan(cell, colSpan);
            Grid.SetRowSpan(cell, rowSpan);
            mosaic.Children.Add(cell);
        }

        _mosaicHost.Child = mosaic;
    }

    private void Refresh()
    {
        BorderBrush = _dropHover || _selected ? ThemeColors.Primary[8] : _hovered ? ThemeColors.Neutral[8] : ThemeColors.Neutral[5];
        Background = _dropHover ? ThemeColors.Primary[3] : _selected ? ThemeColors.Neutral[5] : _hovered ? ThemeColors.Neutral[4] : ThemeColors.Neutral[3];
        BoxShadow = _dropHover ? BoxShadows.Parse("0 0 8 0 #804ca3ff") : default;

        _info.Text = _dropHover ? "Drop to move here" : _idleInfo;
        _info.Foreground = _dropHover ? ThemeColors.Primary[11] : ThemeColors.Neutral[9];
        _detailText.Text = _dropHover ? "Drop to move here" : _detail;
        _detailText.Foreground = _dropHover ? ThemeColors.Primary[11] : ThemeColors.Neutral[9];
    }

    /// <summary>Assets are being dragged over the card: it lights up and says what a drop does.</summary>
    public void SetDropHover(bool over)
    {
        if (_dropHover == over)
            return;
        _dropHover = over;
        Refresh();
    }

    private string? _toolTipText;

    /// <summary>Sets the tooltip text; it only shows while <see cref="AssetPanelContext.TooltipsSuppressed"/> is false (same rule as the asset cards).</summary>
    public void SetToolTipText(string text)
    {
        _toolTipText = text;
        ApplyToolTip();
    }

    /// <summary>Shows or hides the tooltip according to <see cref="AssetPanelContext.TooltipsSuppressed"/>.</summary>
    public void ApplyToolTip()
    {
        bool suppressed = AssetPanelContext.Instance.TooltipsSuppressed;
        if (suppressed)
            ToolTip.SetIsOpen(this, false);
        ToolTip.SetTip(this, suppressed ? null : _toolTipText);
    }

    /// <summary>The pointer is no longer over the card (an OS drag swallowed the exit event).</summary>
    public void ClearHover()
    {
        _hovered = false;
        ToolTip.SetIsOpen(this, false);
        Refresh();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        ToolTip.SetIsOpen(this, false);
        Pressed?.Invoke(this, e);
        bool left = e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.ClickCount < 2;
        _dragOrigin = left ? e.GetPosition(this) : null;
        _dragTrigger = left ? e : null;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragOrigin is not { } origin)
            return;

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _dragOrigin = null;
            return;
        }

        var p = e.GetPosition(this);
        if (Math.Abs(p.X - origin.X) < DragThreshold && Math.Abs(p.Y - origin.Y) < DragThreshold)
            return;

        _dragOrigin = null;
        var trigger = _dragTrigger;
        _dragTrigger = null;
        if (trigger != null)
            DragStarted?.Invoke(this, trigger);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        bool click = _dragOrigin != null && e.InitialPressMouseButton == MouseButton.Left;
        _dragOrigin = null;
        _dragTrigger = null;
        if (click)
            Clicked?.Invoke(this);
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        _hovered = true;
        // A real pointer-enter: tooltips may show again (not while our own drag runs)
        if (!AssetPanelContext.Instance.IsDraggingAssets)
            AssetPanelContext.Instance.TooltipsSuppressed = false;
        Refresh();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hovered = false;
        Refresh();
    }

    // =========================================================================
    // VIEW MODE (grid card / list row), the same two layouts as AssetCard
    // =========================================================================

    private static void Detach(Control c)
    {
        if (c.Parent is Panel p)
            p.Children.Remove(c);
    }

    public void SetViewMode(AssetViewMode mode)
    {
        if (_mode == mode && Child != null)
            return;
        _mode = mode;

        Detach(_thumb);
        Detach(_nameHost);
        Detach(_info);
        Detach(_typeCell);
        Detach(_detailText);

        if (mode == AssetViewMode.Grid)
        {
            Width = AssetCard.CardWidth;
            Margin = new Thickness(0, 0, 8, 8);
            Padding = new Thickness(0);
            _thumb.Width = double.NaN;
            _thumb.Height = AssetCard.ThumbHeight;
            _thumb.Margin = new Thickness(0);
            _badge.IsVisible = true;
            _nameHost.Margin = new Thickness(6, 3, 6, 0);
            _nameHost.VerticalAlignment = VerticalAlignment.Top;

            _stack.Children.Clear();
            _stack.Children.Add(_thumb);
            _stack.Children.Add(_nameHost);
            _stack.Children.Add(_info);
            Child = _stack;
        }
        else
        {
            Margin = new Thickness(0, 0, 8, 2);
            Padding = new Thickness(4);
            _thumb.Width = 64;
            _thumb.Height = 36;
            _thumb.Margin = new Thickness(0, 0, 8, 0);
            _badge.IsVisible = false;
            _nameHost.Margin = new Thickness(0, 0, 8, 0);
            _nameHost.VerticalAlignment = VerticalAlignment.Center;

            _row ??= new Grid { ColumnDefinitions = new ColumnDefinitions(AssetCard.ListColumns) };
            _row.Children.Clear();
            _row.Children.Add(_thumb);
            Place(_nameHost, 1);
            Place(_typeCell, 2);
            Place(_detailText, 4);
            Child = _row;
        }

        RebuildMosaic();
        Refresh();
    }

    private void Place(Control c, int column)
    {
        Grid.SetColumn(c, column);
        _row!.Children.Add(c);
    }

    /// <summary>Grid cards and folder cards share one width (the panel works it out), so they line up in columns.</summary>
    public void SetGridWidth(double width)
    {
        if (_mode == AssetViewMode.Grid && width > 0)
            Width = width;
    }

    /// <summary>List rows stretch: the panel tells each row the width to take.</summary>
    public void SetListWidth(double width)
    {
        if (_mode == AssetViewMode.List && width > 0)
            Width = width;
    }
}
