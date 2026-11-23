namespace SparkyEdit.ParticlePanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

/// <summary>
/// The ready-to-use particles: one card per preset of the <see cref="ParticleLibrary"/> (every <c>*.spparticle</c> file), a tab per category (plus "All") above the cards, so a new file or folder of presets
/// gets its card and its tab with no code. Same way of working as the Effects panel:
/// <list type="bullet">
/// <item>Every card shows the preset itself, drawn by the real particle renderer (see <see cref="ParticlePreviewRenderer"/>), resting at second <see cref="ParticlePreviewRenderer.Rest"/>.</item>
/// <item>Move the pointer across a card to scrub the <see cref="ParticlePreviewRenderer.Seconds"/> second window of the emitter (far left = second 0, far right = the end); a marker and a time readout say where you are.</item>
/// <item>Click picks a card, a double click (or "Add to timeline") puts the particles on the timeline at the playhead, dragging a card onto the timeline puts them where it is dropped (see <see cref="ParticleDrag"/>), "Give selected clips this look" restyles the particle clips that are selected.</item>
/// </list>
/// The view only shows and picks: adding and restyling are done by the host (<see cref="ParticlePanelControl"/>), which reports what happened through <see cref="Status"/>.
/// </summary>
public sealed class ParticleLibraryView : UserControl
{
    private const string AllTab = "All";

    private readonly Func<ParticlePreset, Task> _add;
    private readonly Action<ParticlePreset> _apply;
    private readonly Func<ParticlePreset, int?, int?, Task> _place;

    private readonly Dictionary<string, ParticleCard> _cards = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CategoryTab> _tabs = new(StringComparer.OrdinalIgnoreCase);
    private readonly WrapPanel _wrap;
    private readonly WrapPanel _tabStrip;
    private readonly ScrollViewer _scroll;
    private readonly TextBlock _status;
    private readonly TextBlock _empty;
    private string _category = AllTab;
    private string? _selectedId;
    private IReadOnlyList<ParticlePreset>? _built;   // the library the cards were made from

    /// <param name="add">Puts the preset's particles on the timeline at the playhead.</param>
    /// <param name="apply">Gives the selected particle clips the preset's look.</param>
    /// <param name="place">Puts the preset's particles on the timeline where a drag of its card was dropped (start frame and track; null = the playhead / the default track).</param>
    public ParticleLibraryView(Func<ParticlePreset, Task> add, Action<ParticlePreset> apply, Func<ParticlePreset, int?, int?, Task> place)
    {
        _add = add;
        _apply = apply;
        _place = place;
        Background = ThemeColors.Neutral[1];

        _tabStrip = new WrapPanel { Orientation = Orientation.Horizontal };
        var tabBorder = new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = _tabStrip,
        };

        _empty = new TextBlock
        {
            Margin = new Thickness(16),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeColors.Neutral[10],
            Text = "No particle presets found. Put *.spparticle files in the Particles folder next to the program or in %AppData%\\SparkyEdit\\Particles.",
            IsVisible = false,
        };

        _wrap = new WrapPanel { Margin = new Thickness(8, 4, 8, 8) };
        var body = new StackPanel();
        body.Children.Add(_empty);
        body.Children.Add(_wrap);
        _scroll = new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

        _status = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeColors.Neutral[10],
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Text = "Move over a card to scrub it. Drag it onto the timeline, or double click to add it at the playhead.",
        };
        var look = new PanelButton("Give selected clips this look") { Margin = new Thickness(0, 0, 6, 0) };
        look.Click += () => Run(p => _apply(p));
        var addButton = new PanelButton("Add to timeline", accent: true);
        addButton.Click += () => Run(p => _ = _add(p));
        ToolTip.SetTip(look, "Restyles the particle clips that are selected on the timeline (position and seed stay).");
        ToolTip.SetTip(addButton, "Puts a clip of the picked particles on the timeline at the playhead.");

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        buttons.Children.Add(look);
        buttons.Children.Add(addButton);

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(12, 6) };
        Grid.SetColumn(_status, 0);
        Grid.SetColumn(buttons, 1);
        footer.Children.Add(_status);
        footer.Children.Add(buttons);
        var footerBorder = new Border
        {
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(0, 1, 0, 0),
            Background = ThemeColors.Neutral[2],
            Child = footer,
        };

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        Grid.SetRow(tabBorder, 0);
        Grid.SetRow(_scroll, 1);
        Grid.SetRow(footerBorder, 2);
        root.Children.Add(tabBorder);
        root.Children.Add(_scroll);
        root.Children.Add(footerBorder);
        Content = root;

        Rebuild();
    }

    /// <summary>The line at the bottom (what the last action did).</summary>
    public string Status
    {
        get => _status.Text ?? string.Empty;
        set
        {
            _status.Text = value;
            ToolTip.SetTip(_status, value);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ParticleLibrary.Changed += OnLibraryChanged;
        if (!ReferenceEquals(_built, ParticleLibrary.All))   // read again while this view was not listening
            Rebuild();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ParticleLibrary.Changed -= OnLibraryChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnLibraryChanged() => Dispatcher.UIThread.Post(() =>
    {
        ParticlePreviewRenderer.ClearStills();   // a file may have been edited
        Rebuild();
    });

    private void Run(Action<ParticlePreset> action)
    {
        ParticlePreset? preset = _selectedId == null ? null : ParticleLibrary.Find(_selectedId);
        if (preset == null)
        {
            Status = "Pick a particle card first.";
            return;
        }
        action(preset);
    }

    // ------------------------------------------------------------------ cards and tabs

    /// <summary>(Re)creates the tabs and the cards from the library. Keeps the category and the picked card when they still exist.</summary>
    private void Rebuild()
    {
        IReadOnlyList<ParticlePreset> all = ParticleLibrary.All;
        _built = all;

        foreach (ParticleCard old in _cards.Values)
            old.Dispose();
        _cards.Clear();
        _tabs.Clear();
        _wrap.Children.Clear();
        _tabStrip.Children.Clear();

        foreach (ParticlePreset preset in all)
        {
            ParticlePreset p = preset;
            var card = new ParticleCard(p);
            card.Selected += () => Select(p.Id);
            card.DragStarted += e => OnCardDragStarted(card, e);
            card.AddRequested += () =>
            {
                Select(p.Id);
                _ = _add(p);
            };
            _cards[p.Id] = card;
            _wrap.Children.Add(card);
        }

        AddTab(AllTab, all.Count);
        foreach (IGrouping<string, ParticlePreset> group in all.GroupBy(p => p.Category, StringComparer.OrdinalIgnoreCase))
            AddTab(group.Key, group.Count());

        if (!_tabs.ContainsKey(_category))
            _category = AllTab;
        if (_selectedId == null || !_cards.ContainsKey(_selectedId))
            _selectedId = all.Count > 0 ? all[0].Id : null;

        _empty.IsVisible = all.Count == 0;
        ShowCategory(_category);
        Select(_selectedId);
    }

    private void AddTab(string category, int count)
    {
        var tab = new CategoryTab(category);
        ToolTip.SetTip(tab, count == 1 ? "1 preset" : count + " presets");
        tab.Click += () => ShowCategory(category);
        _tabs[category] = tab;
        _tabStrip.Children.Add(tab);
    }

    private void ShowCategory(string category)
    {
        _category = category;
        foreach (ParticleCard card in _cards.Values)
            card.IsVisible = category == AllTab || string.Equals(card.Preset.Category, category, StringComparison.OrdinalIgnoreCase);

        foreach (KeyValuePair<string, CategoryTab> pair in _tabs)
            pair.Value.IsActive = string.Equals(pair.Key, category, StringComparison.OrdinalIgnoreCase);

        _scroll.Offset = default;
    }

    private void Select(string? id)
    {
        _selectedId = id;
        foreach (KeyValuePair<string, ParticleCard> pair in _cards)
            pair.Value.IsSelected = string.Equals(pair.Key, id, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ drag to the timeline

    /// <summary>
    /// Dragging a card onto the timeline puts the particles where it is dropped (the timeline is the drop target, see <see cref="ParticleDrag"/> and <c>TimelinePanel.OnAssetDrop</c>).
    /// The emitter is only made on the drop, so a drag that is cancelled changes nothing.
    /// </summary>
    private async void OnCardDragStarted(ParticleCard card, PointerPressedEventArgs e)
    {
        Select(card.Preset.Id);
        ParticleDrag.Begin(card.Preset, _place);
        try
        {
            await DragDrop.DoDragDropAsync(e, ParticleDrag.CreateTransfer(), DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            Status = "Could not drag the particles: " + ex.Message;
            SparkyLogger.Log("Dragging a particle card failed (" + card.Preset.Name + "): " + ex.Message, "Particles");
        }
        finally
        {
            ParticleDrag.End();
            card.ClearHover();
            // The OS drag swallowed the mouse-up: tell the input dispatcher the button is no longer held
            InputDispatcher.Instance.EndExternalDrag();
        }
    }

    // ------------------------------------------------------------------ card

    private sealed class ParticleCard : Border, IDisposable
    {
        private const double PreviewWidth = 124;
        private const double PreviewHeight = PreviewWidth * 9.0 / 16.0;
        private const double DragThreshold = 5;

        private readonly ParticleCardPreview _preview;
        private readonly TextBlock _name;
        private bool _hovered;
        private bool _isSelected;
        private Point? _dragOrigin;
        private PointerPressedEventArgs? _dragTrigger;

        public event Action? Selected;
        public event Action? AddRequested;

        /// <summary>The pointer moved far enough with the button down: the host starts the drag (the event is the press that began it).</summary>
        public event Action<PointerPressedEventArgs>? DragStarted;

        public ParticlePreset Preset { get; }

        public ParticleCard(ParticlePreset preset)
        {
            Preset = preset;
            Margin = new Thickness(4);
            Padding = new Thickness(6);
            CornerRadius = new CornerRadius(6);
            BorderThickness = new Thickness(1);
            Cursor = new Cursor(StandardCursorType.Hand);
            Width = PreviewWidth + 14;

            _preview = new ParticleCardPreview(preset) { Width = PreviewWidth, Height = PreviewHeight };
            _name = new TextBlock
            {
                Text = preset.Name,
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 6, 0, 0),
            };

            var stack = new StackPanel();
            stack.Children.Add(_preview);
            stack.Children.Add(_name);
            Child = stack;

            ToolTip.SetTip(this, preset.Description.Length > 0 ? preset.Name + ": " + preset.Description : preset.Name);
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

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (_hovered)
                ScrubTo(e);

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

            _preview.Scrubbing = false;   // the card is about to be left by the pointer for good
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

        /// <summary>The pointer's place across the picture is the moment of the window: far left = second 0, far right = the end.</summary>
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
                AddRequested?.Invoke();
            }
            else
            {
                Selected?.Invoke();
                _dragOrigin = e.GetPosition(this);   // moving away with the button down is a drag (see OnPointerMoved)
                _dragTrigger = e;
            }
            e.Handled = true;
        }

        public void Dispose() => _preview.Retire();
    }

    // ------------------------------------------------------------------ preview

    /// <summary>
    /// The picture of a card: the preset drawn by <see cref="ParticlePreviewRenderer"/> on a worker thread. It rests at second <see cref="ParticlePreviewRenderer.Rest"/>; while the pointer is on the card it follows the
    /// pointer through the window. Pointer moves arrive faster than pictures: only the newest wanted moment is drawn (the pictures in between are skipped, never queued), and the picture shown stays until the next one
    /// is ready, so the card never flickers empty. Until its first picture there is a spinner.
    /// </summary>
    private sealed class ParticleCardPreview : Control
    {
        private static readonly IBrush Backdrop = new SolidColorBrush(Color.Parse("#151515"));
        private static readonly IBrush Mark = new SolidColorBrush(Color.FromArgb(190, 255, 255, 255));
        private static readonly IBrush LabelBack = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0));

        private readonly ParticlePreset _preset;
        private readonly Stopwatch _spinClock = Stopwatch.StartNew();
        private WriteableBitmap? _bitmap;
        private DispatcherTimer? _spinTimer;
        private double _progress = ParticlePreviewRenderer.Rest / ParticlePreviewRenderer.Seconds;
        private double _pending = double.NaN;    // the moment to draw next (NaN: none)
        private double _wanted = double.NaN;     // the moment asked for last
        private bool _busy;
        private bool _scrubbing;
        private bool _attached;
        private bool _failed;
        private bool _retired;

        public ParticleCardPreview(ParticlePreset preset)
        {
            _preset = preset;
            ClipToBounds = true;
        }

        /// <summary>True while the pointer is over the card. Leaving puts the resting picture back.</summary>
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
                    _progress = ParticlePreviewRenderer.Rest / ParticlePreviewRenderer.Seconds;
                    Want(ParticlePreviewRenderer.Rest);
                }
                InvalidateVisual();
            }
        }

        /// <summary>Shows the particles at <paramref name="progress"/> of the window (0 = its start, 1 = its end).</summary>
        public void ScrubTo(double progress)
        {
            _progress = Math.Clamp(double.IsFinite(progress) ? progress : 0.0, 0.0, 1.0);
            Want(ParticlePreviewRenderer.SecondsAt(_progress));
            InvalidateVisual();   // the marker moves at once, the picture follows when it is drawn
        }

        /// <summary>The card is gone (the list was rebuilt): nothing more is drawn for it.</summary>
        public void Retire()
        {
            _retired = true;
            _pending = double.NaN;
            StopSpinner();
        }

        // ---- drawing the pictures

        private void Want(double seconds)
        {
            if (_retired || _failed)
                return;
            if (seconds.Equals(_wanted))
                return;

            _wanted = seconds;
            _pending = seconds;
            if (_busy)
                return;

            _busy = true;
            _ = PumpAsync();
        }

        private async Task PumpAsync()
        {
            try
            {
                while (!double.IsNaN(_pending) && !_retired)
                {
                    double seconds = _pending;
                    _pending = double.NaN;

                    byte[] pixels = await ParticlePreviewRenderer.RenderAsync(_preset, seconds);   // back on the UI thread afterwards
                    if (_retired)
                        break;
                    Show(pixels);
                }
            }
            catch (Exception ex)
            {
                _failed = true;
                SparkyLogger.Log("A particle preview could not be drawn (" + _preset.Name + "): " + ex.Message, "Particles");
            }
            finally
            {
                _busy = false;
                StopSpinner();
            }
        }

        private void Show(byte[] pixels)
        {
            const int w = ParticlePreviewRenderer.Width;
            const int h = ParticlePreviewRenderer.Height;

            _bitmap ??= new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            using (ILockedFramebuffer frame = _bitmap.Lock())
            {
                for (int y = 0; y < h; y++)
                    Marshal.Copy(pixels, y * w * 4, frame.Address + (y * frame.RowBytes), w * 4);
            }
            InvalidateVisual();
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            _attached = true;
            StartSpinner();

            // The resting picture. Queued at a low priority: a panel with many cards fills them in one after the other and never stalls the window.
            if (_bitmap == null)
                Dispatcher.UIThread.Post(() =>
                {
                    if (_attached && _bitmap == null && !_scrubbing)
                        Want(ParticlePreviewRenderer.Rest);
                }, DispatcherPriority.Background);
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            _attached = false;
            StopSpinner();
            Scrubbing = false;
        }

        // ---- loading spinner: shown until the first picture is ready

        private bool IsLoading => _bitmap == null && !_failed && !_retired;

        private void StartSpinner()
        {
            if (!IsLoading)
                return;

            _spinTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Render, (_, _) =>
            {
                if (IsLoading)
                    InvalidateVisual();
                else
                    StopSpinner();
            });
            _spinTimer.Start();
        }

        private void StopSpinner()
        {
            _spinTimer?.Stop();
            InvalidateVisual();
        }

        private void DrawSpinner(DrawingContext context, Rect rect)
        {
            const int dots = 10;
            double radius = Math.Min(rect.Width, rect.Height) * 0.17;
            double dotRadius = radius * 0.22;
            int head = (int)(_spinClock.Elapsed.TotalSeconds * 12.0) % dots;

            for (int i = 0; i < dots; i++)
            {
                double angle = (i * 2.0 * Math.PI / dots) - (Math.PI / 2.0);
                int behind = (head - i + dots) % dots;
                byte alpha = (byte)(255 - (behind * 22));
                var brush = new SolidColorBrush(Color.FromArgb(alpha, 200, 200, 200));
                context.DrawEllipse(brush, null, new Point(rect.Center.X + (Math.Cos(angle) * radius), rect.Center.Y + (Math.Sin(angle) * radius)), dotRadius, dotRadius);
            }
        }

        public override void Render(DrawingContext context)
        {
            var rect = new Rect(Bounds.Size);
            context.DrawRectangle(Backdrop, null, rect);

            if (_bitmap != null)
            {
                context.DrawImage(_bitmap, new Rect(0, 0, _bitmap.PixelSize.Width, _bitmap.PixelSize.Height), rect);
                if (_scrubbing)
                    DrawScrubMarks(context, rect);
                return;
            }

            if (IsLoading)
            {
                DrawSpinner(context, rect);
                return;
            }

            var text = new FormattedText("Preview unavailable", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 10, Mark);
            context.DrawText(text, new Point((rect.Width - text.Width) / 2, (rect.Height - text.Height) / 2));
        }

        /// <summary>While scrubbing: a thin marker at the pointer's place and the second it stands for, so a moving emitter can be found again.</summary>
        private void DrawScrubMarks(DrawingContext context, Rect rect)
        {
            double x = rect.Width * _progress;
            context.DrawLine(new Pen(Mark, 1), new Point(x, 0), new Point(x, rect.Height));

            double seconds = ParticlePreviewRenderer.SecondsAt(_progress);
            var label = new FormattedText(seconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s",
                System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 9, Brushes.White);
            var box = new Rect(3, rect.Height - label.Height - 5, label.Width + 8, label.Height + 2);
            context.DrawRectangle(LabelBack, null, box, 3, 3);
            context.DrawText(label, new Point(box.X + 4, box.Y + 1));
        }
    }

    // ------------------------------------------------------------------ category tab

    /// <summary>One tab of the strip above the cards (same look as the tabs of the Effects panel).</summary>
    private sealed class CategoryTab : Border
    {
        private readonly TextBlock _label;
        private bool _active;
        private bool _hovered;

        public event Action? Click;

        public CategoryTab(string text)
        {
            Height = 28;
            Padding = new Thickness(12, 0);
            Cursor = new Cursor(StandardCursorType.Hand);
            BorderThickness = new Thickness(0, 0, 0, 2);
            _label = new TextBlock { Text = text, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            Child = _label;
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
            Background = _active ? ThemeColors.Neutral[1] : _hovered ? ThemeColors.Neutral[3] : Brushes.Transparent;
            BorderBrush = _active ? ThemeColors.Primary[8] : Brushes.Transparent;
            _label.Foreground = _active ? ThemeColors.Neutral[15] : ThemeColors.Neutral[10];
            _label.FontWeight = _active ? FontWeight.SemiBold : FontWeight.Normal;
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
}
