namespace SparkyEdit.CustomElementsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using AssetCore = SparkyEdit.AssetPanel.Core;
using AssetPlacement = global::SparkyEdit.TimelinePanel.Features.AssetPlacement;

/// <summary>
/// The "Custom Elements" tab: ready-made animated elements (a time counter, a procedural tree, fireworks ...) as a grid of cards, laid out like the Effects and Transitions panels.
/// Every element is a custom clip (<c>.spcustom</c>, see <see cref="CustomElementLibrary"/>). A card shows the element drawn by its own worker; move the pointer across the picture to scrub through the clip.
/// Double click a card to put it on the timeline at the playhead, or drag it to a track (see <see cref="CustomElementDrag"/>). The element is imported into the project (once) when it is placed.
/// The clip is an ordinary custom clip: its settings are in the Effect Controls panel.
/// </summary>
public sealed class CustomElementsPanelControl : Border
{
    private readonly Func<IReadOnlyList<string>, Task> _import;
    private readonly FillWrapPanel _wrap = new() { Margin = new Thickness(8, 0, 8, 8) };
    private readonly TextBlock _status;
    private ElementCard? _selected;
    private bool _adding;

    /// <param name="import">The asset panel's import (a file path in, an asset out): how an element gets into the pool.</param>
    public CustomElementsPanelControl(Func<IReadOnlyList<string>, Task> import)
    {
        _import = import;
        Background = ThemeColors.Neutral[1];

        _status = new TextBlock
        {
            Text = string.Empty,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeColors.Neutral[8],
            VerticalAlignment = VerticalAlignment.Center,
        };
        var refresh = new Button { Content = "Refresh", Height = 24, Padding = new Thickness(10, 0), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        refresh.Click += (_, _) => Reload();
        ToolTip.SetTip(refresh, "Read the CustomElements folder again");

        var bar = new DockPanel { Margin = new Thickness(12, 8, 12, 6), LastChildFill = true };
        DockPanel.SetDock(refresh, Dock.Right);
        bar.Children.Add(refresh);
        bar.Children.Add(_status);

        var scroll = new ScrollViewer { Content = _wrap, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Grid.SetRow(bar, 0);
        Grid.SetRow(scroll, 1);
        grid.Children.Add(bar);
        grid.Children.Add(scroll);
        Child = grid;

        // Taking a field takes the keyboard like the other tool panels
        AddHandler(PointerPressedEvent, (_, _) => global::SparkyEdit.SparkyContext.FocusedPanel = global::SparkyEdit.AppPanel.Effects, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);

        Reload();
    }

    private const string Hint = "Double click or drag a card to the timeline.";

    /// <summary>Reads the folder again (a new element, or a worker that was just built, shows up without a restart).</summary>
    private void Reload()
    {
        _wrap.Children.Clear();
        _selected = null;
        string? folder = CustomElementLibrary.FindFolder();
        if (folder == null)
        {
            _status.Text = $"No CustomElements folder found. Put one beside the SparkyEdit sources, or set {CustomElementLibrary.FolderEnvVar} to its path.";
            return;
        }

        IReadOnlyList<CustomElementLibrary.Element> elements = CustomElementLibrary.Load(folder);
        foreach (CustomElementLibrary.Element element in elements)
        {
            var card = new ElementCard(element);
            card.Selected += () => Select(card);
            card.ApplyRequested += () => _ = AddAsync(element, null, null);
            card.DragStarted += e => OnCardDragStarted(card, e);
            _wrap.Children.Add(card);
        }
        _status.Text = elements.Count == 0 ? $"No elements in {folder}." : Hint;
    }

    private void Select(ElementCard card)
    {
        if (_selected != null && !ReferenceEquals(_selected, card))
            _selected.IsSelected = false;
        _selected = card;
        card.IsSelected = true;
    }

    private static CustomAsset? Find(string manifestPath) =>
        AssetCore.Instance.GetProjectItems().Customs.FirstOrDefault(c => string.Equals(c.SourcePath, manifestPath, StringComparison.OrdinalIgnoreCase));

    /// <summary>Imports the element if the project does not have it yet, and puts a clip of it on the timeline (at the playhead, or where it was dropped).</summary>
    private async Task AddAsync(CustomElementLibrary.Element element, int? frame, int? track)
    {
        if (_adding)
            return;
        _adding = true;
        try
        {
            if (!element.WorkerReady)
            {
                _status.Text = $"{element.Name}: its worker is not built yet. Run CustomElements/build.sh.";
                return;
            }

            string path = Path.GetFullPath(element.ManifestPath);
            CustomAsset? asset = Find(path);
            if (asset == null)
            {
                await _import([path]);
                asset = Find(path);
            }
            if (asset == null)
            {
                _status.Text = $"{element.Name} could not be added to the assets.";
                return;
            }
            if (asset.LoadError != null)
            {
                _status.Text = $"{element.Name} could not be loaded: {asset.LoadError}";
                return;
            }

            AssetPlacement.PlaceAt([asset], frame, track);
            _status.Text = $"{element.Name} is on the timeline. Its settings are in the Effect Controls panel.";
        }
        catch (Exception ex)
        {
            _status.Text = $"{element.Name} could not be added: {ex.Message}";
        }
        finally
        {
            _adding = false;
        }
    }

    /// <summary>
    /// Dragging a card onto the timeline puts the element where it is dropped (the timeline is the drop target, see <see cref="CustomElementDrag"/> and <c>TimelinePanel.OnAssetDrop</c>).
    /// The element is only imported on the drop, so a drag that is cancelled changes nothing.
    /// </summary>
    private async void OnCardDragStarted(ElementCard card, PointerPressedEventArgs e)
    {
        Select(card);
        CustomElementDrag.Begin(card.Element, (element, frame, track) => AddAsync(element, frame, track));
        try
        {
            await DragDrop.DoDragDropAsync(e, CustomElementDrag.CreateTransfer(), DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            _status.Text = "Could not drag the element: " + ex.Message;
        }
        finally
        {
            CustomElementDrag.End();
            card.ClearHover();
            // The OS drag swallowed the mouse-up: tell the input dispatcher the button is no longer held
            InputDispatcher.Instance.EndExternalDrag();
        }
    }

    // ------------------------------------------------------------------ layout

    /// <summary>
    /// Wraps its children in rows like a WrapPanel, but shares the whole width out between the columns: as many columns as fit at the minimum card width,
    /// each exactly 1/columns of the width, so no strip of empty space is left at the right edge (the same layout as the Effects and Transitions panels).
    /// </summary>
    private sealed class FillWrapPanel : Panel
    {
        /// <summary>The narrowest a card (with its margin) may get: 124 picture + 14 padding / border + 2 x 4 margin.</summary>
        private const double MinCellWidth = 146;

        private double _cellWidth = MinCellWidth;
        private int _columns = 1;

        protected override Size MeasureOverride(Size availableSize)
        {
            double width = double.IsFinite(availableSize.Width) ? availableSize.Width : MinCellWidth * 2;
            _columns = Math.Max(1, (int)Math.Floor(width / MinCellWidth));
            _cellWidth = width / _columns;

            double total = 0;
            double rowHeight = 0;
            int column = 0;
            foreach (Control child in Children)
            {
                if (!child.IsVisible)
                    continue;

                child.Measure(new Size(_cellWidth, double.PositiveInfinity));
                rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);
                if (++column == _columns)
                {
                    total += rowHeight;
                    rowHeight = 0;
                    column = 0;
                }
            }

            return new Size(width, total + rowHeight);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            double cell = finalSize.Width / _columns;
            double y = 0;
            double rowHeight = 0;
            int column = 0;
            foreach (Control child in Children)
            {
                if (!child.IsVisible)
                    continue;

                child.Arrange(new Rect(column * cell, y, cell, child.DesiredSize.Height));
                rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);
                if (++column == _columns)
                {
                    y += rowHeight;
                    rowHeight = 0;
                    column = 0;
                }
            }

            return finalSize;
        }
    }

    // ------------------------------------------------------------------ card

    private sealed class ElementCard : Border
    {
        private const double DragThreshold = 5;

        private readonly ElementPreview _preview;
        private readonly TextBlock _name;

        private bool _hovered;
        private bool _isSelected;
        private Point? _dragOrigin;
        private PointerPressedEventArgs? _dragTrigger;

        public event Action? Selected;
        public event Action? ApplyRequested;

        /// <summary>The pointer moved far enough with the button down: the host starts the drag (the event is the press that began it).</summary>
        public event Action<PointerPressedEventArgs>? DragStarted;

        public CustomElementLibrary.Element Element { get; }

        public ElementCard(CustomElementLibrary.Element element)
        {
            Element = element;
            Margin = new Thickness(4);
            Padding = new Thickness(6);
            CornerRadius = new CornerRadius(6);
            BorderThickness = new Thickness(1);
            Cursor = new Cursor(StandardCursorType.Hand);
            // No fixed width: FillWrapPanel hands the card its share of the row, and the picture grows with it (16:9)
            _preview = new ElementPreview(element) { HorizontalAlignment = HorizontalAlignment.Stretch };

            _name = new TextBlock
            {
                Text = element.Name,
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 6, 0, 0),
            };

            var stack = new StackPanel();
            stack.Children.Add(_preview);
            stack.Children.Add(_name);
            Child = stack;

            string tip = element.Description.Length > 0 ? element.Description : element.Name;
            ToolTip.SetTip(this, element.WorkerReady ? tip : tip + "\nIts worker is not built yet: run CustomElements/build.sh.");
            Restyle();
        }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                _isSelected = value;
                Restyle();
            }
        }

        private void Restyle()
        {
            Background = _isSelected ? ThemeColors.Neutral[3] : _hovered ? ThemeColors.Neutral[2] : Brushes.Transparent;
            BorderBrush = _isSelected ? ThemeColors.Primary[8] : Brushes.Transparent;
            _name.Foreground = _isSelected ? ThemeColors.Neutral[15] : ThemeColors.Neutral[12];
            _name.FontWeight = _isSelected ? FontWeight.SemiBold : FontWeight.Normal;
        }

        protected override void OnPointerEntered(PointerEventArgs e)
        {
            base.OnPointerEntered(e);
            _hovered = true;
            _preview.Scrubbing = true;
            ScrubTo(e);
            Restyle();
        }

        protected override void OnPointerExited(PointerEventArgs e)
        {
            base.OnPointerExited(e);
            _hovered = false;
            _preview.Scrubbing = false;
            Restyle();
        }

        /// <summary>The pointer's place across the picture is the moment of the clip: far left = its start, far right = its end.</summary>
        private void ScrubTo(PointerEventArgs e)
        {
            double width = _preview.Bounds.Width;
            if (width > 0)
                _preview.ScrubTo(e.GetPosition(_preview).X / width);
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                return;

            if (e.ClickCount >= 2)
            {
                ApplyRequested?.Invoke();
            }
            else
            {
                Selected?.Invoke();
                _dragOrigin = e.GetPosition(this);
                _dragTrigger = e;
            }
            e.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (_hovered && _dragOrigin == null)
                ScrubTo(e); // (not while the button is down: that is a click or the start of a drag, nobody is looking at the picture)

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

            _preview.Scrubbing = false; // the card is about to be left by the pointer for good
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
            _preview.Scrubbing = false;
            Restyle();
        }
    }

    // ------------------------------------------------------------------ preview

    /// <summary>
    /// The element as its own worker draws it (see <see cref="CustomElementRunner"/>) on a small checkerboard, so the transparency shows. Still at the manifest's preview time;
    /// while the pointer is on the card the picture follows the pointer across the length of the clip (a time readout and a marker show where you are). Never waits: a new moment replaces
    /// one that is still being made, and the picture on show stays until the next one arrives.
    /// </summary>
    private sealed class ElementPreview : Control
    {
        private const double FallbackWidth = 124;
        private const double AspectRatio = 16.0 / 9.0;
        private const int PictureWidth = 320, PictureHeight = 180;

        private readonly CustomElementLibrary.Element _element;
        private WriteableBitmap? _bitmap;
        private bool _scrubbing, _busy, _started, _failed;
        private double? _wanted;
        private double _progress;

        public ElementPreview(CustomElementLibrary.Element element)
        {
            _element = element;
            _progress = element.Duration > 0 ? element.PreviewTime / element.Duration : 0;
        }

        /// <summary>As wide as the card allows, as high as 16:9 needs: a wider card gets a bigger picture.</summary>
        protected override Size MeasureOverride(Size availableSize)
        {
            double width = double.IsFinite(availableSize.Width) ? availableSize.Width : FallbackWidth;
            return new Size(width, width / AspectRatio);
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            if (!_started && _element.WorkerReady)
            {
                _started = true;
                Request(_element.PreviewTime);
            }
        }

        /// <summary>True while the pointer is over the card. Leaving puts the still picture back.</summary>
        public bool Scrubbing
        {
            get => _scrubbing;
            set
            {
                if (_scrubbing == value)
                    return;

                _scrubbing = value;
                if (!value)
                {
                    _progress = _element.Duration > 0 ? _element.PreviewTime / _element.Duration : 0;
                    Request(_element.PreviewTime);
                }
                InvalidateVisual();
            }
        }

        /// <summary>Shows the element at <paramref name="progress"/> of the clip (0 = its start, 1 = its end).</summary>
        public void ScrubTo(double progress)
        {
            _progress = Math.Clamp(double.IsFinite(progress) ? progress : 0.0, 0.0, 1.0);
            Request(_progress * _element.Duration);
            InvalidateVisual();
        }

        private void Request(double time)
        {
            if (!_element.WorkerReady)
                return;
            _wanted = time;
            if (!_busy)
                _ = PumpAsync();
        }

        private async Task PumpAsync()
        {
            _busy = true;
            try
            {
                while (_wanted is double time)
                {
                    _wanted = null;
                    CustomElementRunner.Frame? frame = await CustomElementRunner.For(_element).RenderAsync(time, PictureWidth, PictureHeight);
                    _failed = frame == null;
                    if (frame != null)
                        Show(frame);
                    InvalidateVisual();
                }
            }
            catch (Exception)
            {
                _failed = true;
                InvalidateVisual();
            }
            finally
            {
                _busy = false;
            }
        }

        private void Show(CustomElementRunner.Frame frame)
        {
            if (_bitmap == null || _bitmap.PixelSize.Width != frame.Width || _bitmap.PixelSize.Height != frame.Height)
            {
                _bitmap?.Dispose();
                _bitmap = new WriteableBitmap(new PixelSize(frame.Width, frame.Height), new Vector(96, 96), PixelFormats.Bgra8888, AlphaFormat.Unpremul);
            }

            using ILockedFramebuffer fb = _bitmap.Lock();
            int rowBytes = frame.Width * 4;
            for (int y = 0; y < frame.Height; y++)
                Marshal.Copy(frame.Bgra, y * rowBytes, fb.Address + y * fb.RowBytes, rowBytes);
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            var bounds = new Rect(Bounds.Size);
            using (context.PushClip(new RoundedRect(bounds, 4)))
            {
                context.DrawRectangle(ThemeColors.Neutral[1], null, bounds);
                // a small checkerboard: the element is transparent, so this is what it will lie on
                const double Cell = 8;
                IBrush light = ThemeColors.Neutral[2];
                for (int row = 0; row * Cell < bounds.Height; row++)
                    for (int col = (row & 1); col * Cell < bounds.Width; col += 2)
                        context.DrawRectangle(light, null, new Rect(col * Cell, row * Cell, Cell, Cell));

                if (_bitmap != null)
                    context.DrawImage(_bitmap, new Rect(0, 0, _bitmap.PixelSize.Width, _bitmap.PixelSize.Height), bounds);

                if (_scrubbing)
                {
                    double x = _progress * bounds.Width;
                    context.DrawLine(new Pen(ThemeColors.Primary[8], 1.5), new Point(x, 0), new Point(x, bounds.Height));
                    var text = new FormattedText(CustomElementLibrary.FormatTime(_progress * _element.Duration), System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 10, ThemeColors.Neutral[15]);
                    double tx = x + 4 + text.Width > bounds.Width - 2 ? x - 4 - text.Width : x + 4;
                    context.DrawRectangle(new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)), null, new Rect(tx - 2, bounds.Height - text.Height - 4, text.Width + 4, text.Height + 2), 2, 2);
                    context.DrawText(text, new Point(tx, bounds.Height - text.Height - 3));
                }

                if (!_element.WorkerReady || (_failed && _bitmap == null))
                {
                    var text = new FormattedText(_element.WorkerReady ? "Preview unavailable" : "Not built yet", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 10, ThemeColors.Neutral[8]);
                    context.DrawText(text, new Point((bounds.Width - text.Width) / 2, (bounds.Height - text.Height) / 2));
                }
            }
        }
    }
}
