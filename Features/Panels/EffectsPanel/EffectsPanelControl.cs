namespace SparkyEdit.EffectsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using SparkyEdit.Features;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Features;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

/// <summary>
/// The Effects panel (a tab of the top-left cell, see <c>LeftPanelHost</c>): one card per effect of the <see cref="EffectLibrary"/> (every <c>*.speffect</c> file), grouped by the <c>"category"</c> of the file:
/// a tab per group (plus "All") above the cards, so a new folder / category of effects gets its tab with no code.
/// Drag a card onto a clip of the timeline, or pick a card, select clips and press Apply (or double-click the card / press Enter). The panel only asks the timeline side to do the editing
/// (<see cref="EffectCommands.Apply(ShaderEffectDefinition)"/>); it never touches a clip itself. The parameters of an applied effect are edited in the Effect Controls panel.
/// Effects run on video, image and text clips (2D or 3D), a clip carries at most <see cref="ShaderEffectDefinition.MaxChain"/> of them: the status line says what the current selection allows and Apply stays off with a reason.
/// Every card shows the REAL effect on a sample picture (see <see cref="EffectPreviewRenderer"/>): still at second 1 of a 5 second window; move the pointer across the card to scrub that window
/// (far left = second 0, far right = second 5), so effects that move over time (wave, grain ...) show it too.
/// A Visual / Text / Audio switch on top (the same one as the Transitions panel) picks what the panel offers: the picture effects above, the text effects (the Text Effects presets that last the whole clip: styles and
/// emphasis, the same panel shown in place of the picture cards; In / Out animations are transitions and are not here), or audio effects (the <c>"kind": "audio"</c> files of the library: equalizer, filter,
/// compressor, pan, echo, reverb, chorus, flanger, phaser, tremolo, auto-wah, voice changer, robot, lo-fi, distortion; they go on audio clips and last the whole clip, and on adjustment layers, where they work on the sound of the lower tracks while the layer lasts, see <see cref="AudioEffectsSide"/>).
/// </summary>
public sealed class EffectsPanelControl : UserControl
{
    private const string AllTab = "All";

    /// <summary>What the panel offers: effects for pictures (video / image clips), for text clips, or for audio clips. One switch picks.</summary>
    private enum Mode
    {
        Visual,
        Text,
        Audio,
    }

    private readonly global::SparkyEdit.TextEffectsPanel.TextEffectsPanelControl _text;
    private readonly Control _visualBody;
    private readonly AudioEffectsSide _audioBody;
    private readonly Dictionary<Mode, global::SparkyEdit.Helpers.ModeButton> _modeButtons = [];
    private readonly global::SparkyEdit.Helpers.SearchToggle _searchToggle = new();
    private readonly global::SparkyEdit.Helpers.LibraryToggle _libraryToggle = new("effects");
    private bool _library;
    private readonly global::SparkyEdit.Helpers.SearchBar _searchBar = new("Search effects\u2026");
    private readonly Border _tabBorder;
    private readonly TextBlock _noMatch = global::SparkyEdit.Helpers.PanelSearch.NoMatchLabel();
    private Mode _mode = Mode.Visual;

    /// <summary>What is typed in the search box; null while the search is off (the category tabs show instead of the box).</summary>
    private string? _query;

    private readonly Dictionary<string, EffectCard> _cards = [];
    private readonly Dictionary<string, CategoryTab> _tabs = new(StringComparer.OrdinalIgnoreCase);
    private readonly FillWrapPanel _wrap;
    private readonly WrapPanel _tabStrip;
    private readonly ScrollViewer _scroll;
    private readonly TextBlock _status;
    private readonly ActionButton _apply;
    private readonly TextBlock _empty;
    private ShaderEffectDefinition? _selected;
    private string _category = AllTab;
    private bool _refreshQueued;
    private bool _canApply;

    public EffectsPanelControl()
    {
        Focusable = true;
        Background = ThemeColors.Neutral[1];

        _wrap = new FillWrapPanel { Margin = new Thickness(8, 0, 8, 8) };
        _tabStrip = new WrapPanel { Orientation = Orientation.Horizontal };
        var tabBorder = new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = _tabStrip,
        };
        _tabBorder = tabBorder;

        _empty = new TextBlock
        {
            Margin = new Thickness(16),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeColors.Neutral[10],
            Text = "No effects found. Put *.speffect files (with their .hlsl) in the Effects folder next to the program or in %AppData%\\SparkyEdit\\Effects.",
            IsVisible = false,
        };

        _status = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeColors.Neutral[10],
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _apply = new ActionButton("Apply to selection");
        _apply.Click += ApplySelected;

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(12, 8) };
        Grid.SetColumn(_status, 0);
        Grid.SetColumn(_apply, 1);
        footer.Children.Add(_status);
        footer.Children.Add(_apply);
        var footerBorder = new Border
        {
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(0, 1, 0, 0),
            Background = ThemeColors.Neutral[2],
            Child = footer,
        };

        var body = new StackPanel();
        body.Children.Add(_empty);
        body.Children.Add(_noMatch);
        body.Children.Add(_wrap);
        _scroll = new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        _scroll.ScrollChanged += (_, _) => QueuePreviewUpdate(); // also fires when the cards are first laid out, the panel is resized or a category / search changes the content

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        Grid.SetRow(tabBorder, 0);
        Grid.SetRow(_scroll, 1);
        Grid.SetRow(footerBorder, 2);
        root.Children.Add(tabBorder);
        root.Children.Add(_scroll);
        root.Children.Add(footerBorder);

        // The text effects are the Text Effects presets that last the whole clip (Styles, Emphasis): the same panel, shown in place of the picture cards while the switch is on Text.
        // What plays at the start or end of a clip (In / Out / Letters) is a transition: it lives in the Transitions panel
        _text = new global::SparkyEdit.TextEffectsPanel.TextEffectsPanelControl(effectsOnly: true) { IsVisible = false };
        _visualBody = root;
        _audioBody = new AudioEffectsSide { IsVisible = false };
        var modeBody = new Grid();
        modeBody.Children.Add(root);
        modeBody.Children.Add(_text);
        modeBody.Children.Add(_audioBody);

        // One toggle per kind, side by side: the one that is on shows its cards
        var modeStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        void AddMode(Mode mode, string icon, string name, string tip)
        {
            var button = new global::SparkyEdit.Helpers.ModeButton(icon, name, tip);
            button.Click += () => SetMode(mode);
            _modeButtons[mode] = button;
            modeStrip.Children.Add(button);
        }
        AddMode(Mode.Visual, "\u25D0", "Visual", "Effects for video and image clips");
        AddMode(Mode.Text, "T", "Text", "Looks and emphasis for text clips (they last the whole clip)");
        AddMode(Mode.Audio, "\u266A", "Audio", "Effects for audio clips");

        // The search toggle at the right end of the row; while it is on, the search box takes the place of the category tabs (of whichever side is showing)
        _searchToggle.Click += () => SetSearch(_query == null);
        _searchBar.QueryChanged += OnQueryChanged;
        _searchBar.CloseRequested += () => SetSearch(false);
        // The library switch sits beside the magnifier: built-in effects <-> the library (the custom effects, kept apart from the built-in ones)
        _libraryToggle.Click += () => SetLibrary(!_library);
        var modeRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        _libraryToggle.Margin = new Thickness(0, 0, 4, 0);
        Grid.SetColumn(modeStrip, 0);
        Grid.SetColumn(_libraryToggle, 1);
        Grid.SetColumn(_searchToggle, 2);
        modeRow.Children.Add(modeStrip);
        modeRow.Children.Add(_libraryToggle);
        modeRow.Children.Add(_searchToggle);
        var modeBar = new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(6, 3),
            Child = modeRow,
        };

        var outer = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*") };
        Grid.SetRow(modeBar, 0);
        Grid.SetRow(_searchBar, 1);
        Grid.SetRow(modeBody, 2);
        outer.Children.Add(modeBar);
        outer.Children.Add(_searchBar);
        outer.Children.Add(modeBody);
        Content = outer;

        SetMode(Mode.Visual);

        Rebuild();

        // The preview renderer is NOT started here any more: a card first looks in the on-disk cache (EffectPreviewCache) and only a card that has no picture yet starts the renderer.
        // Starting it up front cost a GPU device and a hidden window on the UI thread every launch, even when every picture was cached.

        // The selection of the timeline decides what Apply can do: look again after every edit / selection change (queued, so a burst of events costs one look)
        TimelineEditor.OnChange += _ => QueueRefresh();

        // A project can bring an effect this machine does not have: its card appears when it is registered (the event can come from any thread)
        EffectLibrary.Changed += () => Dispatcher.UIThread.Post(QueueRebuild);
    }

    private bool _rebuildQueued;
    private readonly Dictionary<ShaderEffectDefinition, EffectCard> _cardByDefinition = new();

    /// <summary>Many effects can register in a row (a project with embedded effects): one rebuild for the burst, not one per effect.</summary>
    private void QueueRebuild()
    {
        if (_rebuildQueued)
            return;
        _rebuildQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _rebuildQueued = false;
            Rebuild();
        }, DispatcherPriority.Background);
    }

    private bool _previewUpdateQueued;

    /// <summary>Asks for <see cref="UpdatePreviews"/> once the layout is done (a burst of scroll events costs one look).</summary>
    private void QueuePreviewUpdate()
    {
        if (_previewUpdateQueued)
            return;
        _previewUpdateQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _previewUpdateQueued = false;
            UpdatePreviews();
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// Only the cards that are on screen (plus about one row above and below) have a picture made: the rest of the library (a hundred effects, most of them hidden by the category or scrolled out of view)
    /// costs nothing until it is looked at. A card that leaves the view is told to stop (no spinner timer, no queued render).
    /// </summary>
    private void UpdatePreviews()
    {
        double viewHeight = _scroll.Bounds.Height;
        const double Ahead = 160;
        foreach (EffectCard card in _cards.Values)
        {
            bool want = false;
            if (viewHeight > 0 && card.IsVisible && card.IsEffectivelyVisible && card.Bounds.Width > 0)
            {
                Point? at = card.TranslatePoint(default, _scroll);
                if (at is { } p)
                    want = p.Y + card.Bounds.Height > -Ahead && p.Y < viewHeight + Ahead;
            }
            card.SetPreviewWanted(want);
        }
    }

    /// <summary>Switches between picture effects, text effects and audio effects (one control, so the tab does not grow a row of tabs per kind).</summary>
    private void SetMode(Mode mode)
    {
        _mode = mode;
        foreach (KeyValuePair<Mode, global::SparkyEdit.Helpers.ModeButton> pair in _modeButtons)
            pair.Value.IsActive = pair.Key == mode;

        _visualBody.IsVisible = mode == Mode.Visual;
        _text.IsVisible = mode == Mode.Text;
        _audioBody.IsVisible = mode == Mode.Audio;
        _libraryToggle.IsVisible = mode != Mode.Text; // the text looks are presets, they have no library
        QueuePreviewUpdate(); // the picture cards may have just come into view (or gone)

        // Keys (Enter = Apply) go to the side that is showing
        if (mode == Mode.Text)
            _text.Focus();
        else if (mode == Mode.Audio)
            _audioBody.Focus();
        else
            Focus();
    }

    /// <summary>Switches between the built-in effects and the library (the custom effects) on the picture and the audio side.</summary>
    private void SetLibrary(bool on)
    {
        _library = on;
        _libraryToggle.IsActive = on;
        _audioBody.SetLibrary(on);
        Rebuild();
    }

    /// <summary>Turns the search on (the box replaces the category tabs, on every side) or off (the tabs come back, the box is emptied).</summary>
    private void SetSearch(bool on)
    {
        _searchToggle.IsActive = on;
        _searchBar.IsVisible = on;
        _query = on ? _searchBar.Query : null; // before Clear(), so the emptied box does not count as typing
        if (!on)
            _searchBar.Clear();
        _tabBorder.IsVisible = !on;
        _text.SetSearch(_query);
        _audioBody.SetSearch(_query);
        ShowCategory(_category);
        if (on)
            _searchBar.FocusBox();
        else
            Focus();
    }

    private void OnQueryChanged(string text)
    {
        if (_query == null)
            return;

        _query = text;
        _text.SetSearch(text);
        _audioBody.SetSearch(text);
        ShowCategory(_category);
    }

    /// <summary>(Re)creates the tabs and the cards from the library. Keeps the category and the selected effect when they still exist.</summary>
    private void Rebuild()
    {
        IReadOnlyList<ShaderEffectDefinition> all = _library ? (IReadOnlyList<ShaderEffectDefinition>)EffectLibrary.Custom.Where(d => !d.IsAudio).ToList() : EffectLibrary.All;

        _cards.Clear();
        _tabs.Clear();
        _wrap.Children.Clear();
        _tabStrip.Children.Clear();

        foreach (ShaderEffectDefinition definition in all)
        {
            // A card that exists already is kept (with its picture): a rebuild must not make every preview again
            if (!_cardByDefinition.TryGetValue(definition, out EffectCard? card))
            {
                card = new EffectCard(definition);
                EffectCard made = card;
                card.Selected += () => Select(definition);
                card.DragStarted += e => OnCardDragStarted(definition, made, e);
                card.ApplyRequested += () =>
                {
                    Select(definition);
                    ApplySelected();
                };
                _cardByDefinition[definition] = card;
            }
            _cards[definition.Id] = card;
            _wrap.Children.Add(card);
        }
        if (_cardByDefinition.Count != all.Count)
        {
            var current = new HashSet<ShaderEffectDefinition>(all);
            foreach (ShaderEffectDefinition gone in _cardByDefinition.Keys.Where(k => !current.Contains(k)).ToList())
                _cardByDefinition.Remove(gone);
        }

        AddTab(AllTab, all.Count);
        foreach (IGrouping<string, ShaderEffectDefinition> group in all.GroupBy(d => d.Category, StringComparer.OrdinalIgnoreCase))
            AddTab(group.Key, group.Count());

        if (!_tabs.ContainsKey(_category))
            _category = AllTab;
        if (_selected == null || !_cards.ContainsKey(_selected.Id))
            _selected = all.Count > 0 ? all[0] : null;

        _empty.Text = _library
            ? "The library is empty. Make an effect with Sparky.Effects.Create in the Script panel: it is kept in this project and shows up here."
            : "No effects found. Put *.speffect files (with their .hlsl) in the Effects folder next to the program or in %AppData%\\SparkyEdit\\Effects.";
        _empty.IsVisible = all.Count == 0;
        ShowCategory(_category);
        if (_selected != null)
            Select(_selected);
        RefreshState();
        QueuePreviewUpdate();
    }

    private void AddTab(string category, int count)
    {
        var tab = new CategoryTab(category);
        ToolTip.SetTip(tab, count == 1 ? "1 effect" : count + " effects");
        tab.Click += () => ShowCategory(category);
        _tabs[category] = tab;
        _tabStrip.Children.Add(tab);
    }

    private void ShowCategory(string category)
    {
        _category = category;
        bool searching = _query != null;
        bool any = false;
        foreach (EffectCard card in _cards.Values)
        {
            card.IsVisible = searching
                ? global::SparkyEdit.Helpers.PanelSearch.Matches(_query, card.Definition.Name, card.Definition.Category)
                : category == AllTab || string.Equals(card.Definition.Category, category, StringComparison.OrdinalIgnoreCase);
            any |= card.IsVisible;
        }

        _noMatch.IsVisible = searching && !any;
        if (searching && !any)
            _noMatch.Text = global::SparkyEdit.Helpers.PanelSearch.NoMatchText(_query);

        foreach (KeyValuePair<string, CategoryTab> pair in _tabs)
            pair.Value.IsActive = string.Equals(pair.Key, category, StringComparison.OrdinalIgnoreCase);

        _scroll.Offset = default;
        QueuePreviewUpdate();
    }

    private void Select(ShaderEffectDefinition definition)
    {
        _selected = definition;
        EffectImageSets.Prefetch(definition.ImageSets); // a click (then Apply) or the start of a drag: its images are decoded before the renderer needs them
        foreach (KeyValuePair<string, EffectCard> pair in _cards)
            pair.Value.IsSelected = pair.Key == definition.Id;
        RefreshState(); // what Apply can do depends on the effect (a clip may have it already)
        Focus();
    }

    /// <summary>
    /// Dragging a card onto a clip of the timeline applies the effect there (the timeline is the drop target, see <see cref="EffectDrag"/> and
    /// <c>TimelinePanel.OnEffectDrop</c>). The panel itself never edits a clip.
    /// </summary>
    private async void OnCardDragStarted(ShaderEffectDefinition definition, EffectCard card, PointerPressedEventArgs e)
    {
        Select(definition);
        EffectDrag.Begin(definition);
        try
        {
            await DragDrop.DoDragDropAsync(e, EffectDrag.CreateTransfer(), DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            NotificationPortal.Instance.Show(new Notification { Type = NotificationType.Error, Title = "Drag effect", Content = ex.Message, DurationMs = 6000 });
        }
        finally
        {
            EffectDrag.End();
            card.ClearHover();
            // The OS drag swallowed the mouse-up: tell the input dispatcher the button is no longer held
            InputDispatcher.Instance.EndExternalDrag();
            RefreshState();
        }
    }

    private void ApplySelected()
    {
        if (!_canApply || _selected == null)
            return;

        EffectCommands.Instance.Apply(_selected);
        RefreshState();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_mode != Mode.Visual)
            return; // the text effects panel and the audio side handle their own keys
        if (e.Source is TextBox)
            return; // typing in the search box: Enter must not apply an effect

        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
        {
            ApplySelected();
            e.Handled = true;
        }
    }

    private void QueueRefresh()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_refreshQueued)
                return;

            _refreshQueued = true;
            Dispatcher.UIThread.Post(() =>
            {
                _refreshQueued = false;
                RefreshState();
            });
        });
    }

    /// <summary>Counts the selected clips that can take an effect (see <see cref="EffectOperations.CanApply"/>) and updates the status line and the Apply button.</summary>
    private void RefreshState()
    {
        int selected = 0;
        int flat = 0;
        string why = string.Empty;
        bool project = true;
        try
        {
            IReadOnlyList<Clip> clips = TimelineEditor.Clips.GetSelected();
            selected = clips.Count;
            flat = clips.Count(c => EffectOperations.CanApply(c, _selected));
            why = EffectCommands.WhyNotApplicable(clips, _selected);
        }
        catch (Exception)
        {
            project = false; // no timeline open
        }

        string text;
        IBrush color = ThemeColors.Neutral[10];
        if (_selected == null)
            text = "No effect selected.";
        else if (!project)
            text = "Open a project to use effects.";
        else if (selected == 0)
            text = "Select a clip on the timeline.";
        else if (why.Length > 0)
        {
            text = why;
            color = ThemeColors.Warning[8];
        }
        else
        {
            text = flat == 1 ? "1 clip selected." : flat + " clips selected.";
            if (flat < selected)
                text += " The rest cannot have an effect.";
            color = ThemeColors.Neutral[12];
        }

        _status.Text = text;
        _status.Foreground = color;
        ToolTip.SetTip(_status, text);
        _canApply = project && _selected != null && selected > 0 && why.Length == 0;
        _apply.IsEnabledLook = _canApply;
    }

    // ------------------------------------------------------------------ layout

    /// <summary>
    /// Wraps its (visible) children in rows like a WrapPanel, but shares the whole width out between the columns: as many columns as fit at the minimum card width,
    /// each exactly 1/columns of the width, so no strip of empty space is left at the right edge (the same layout as the Transitions panel).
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

    private sealed class EffectCard : Border
    {
        private const double DragThreshold = 5;

        private readonly EffectPreview _preview;
        private readonly TextBlock _name;

        private bool _hovered;
        private bool _isSelected;
        private Point? _dragOrigin;
        private PointerPressedEventArgs? _dragTrigger;

        public event Action? Selected;
        public event Action? ApplyRequested;

        /// <summary>The pointer moved far enough with the button down: the host starts the drag (the event is the press that began it).</summary>
        public event Action<PointerPressedEventArgs>? DragStarted;

        public ShaderEffectDefinition Definition { get; }

        public EffectCard(ShaderEffectDefinition definition)
        {
            Definition = definition;
            Margin = new Thickness(4);
            Padding = new Thickness(6);
            CornerRadius = new CornerRadius(6);
            BorderThickness = new Thickness(1);
            Cursor = new Cursor(StandardCursorType.Hand);
            // No fixed width: FillWrapPanel hands the card its share of the row, and the picture grows with it (16:9)
            _preview = new EffectPreview(definition) { HorizontalAlignment = HorizontalAlignment.Stretch };

            _name = new TextBlock
            {
                Text = definition.Name,
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 6, 0, 0),
            };

            var stack = new StackPanel();
            stack.Children.Add(_preview);
            stack.Children.Add(_name);
            Child = stack;

            ToolTip.SetTip(this, definition.Description.Length > 0 ? definition.Description : definition.Name);
            Restyle();
        }

        /// <summary>The panel says whether this card is on screen: only then does its preview make a picture (see <see cref="EffectsPanelControl.UpdatePreviews"/>).</summary>
        public void SetPreviewWanted(bool wanted) => _preview.SetWanted(wanted);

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

        /// <summary>The pointer's place across the picture is the moment of the 5 second window: far left = second 0, far right = second 5.</summary>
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
    /// The effect on a sample picture with the effect's REAL look: the picture comes from <see cref="EffectPreviewRenderer"/>, which runs the effect's own HLSL on the GPU through the same scene builder and
    /// renderer as the timeline. Still at second <see cref="RestSeconds"/> of the 5 second window; move the pointer across it to scrub that window (a time readout and a marker show where you are).
    /// Until its first picture is ready the card shows a spinner; when the renderer cannot start it says so. There is no stand-in picture: a card never shows something that is not the effect.
    /// </summary>
    private sealed class EffectPreview : Control
    {
        private const double RestSeconds = 1.0;

        /// <summary>The 5 second window is cut into this many pictures per card (made in the background while the pointer is on the card, the nearest to the pointer first), so scrubbing shows a picture at once.</summary>
        private const int ScrubSteps = 20;

        /// <summary>The cards that hold their scrub pictures (about 150 KB each x ScrubSteps): the least recently hovered ones give theirs back.</summary>
        private const int MaxHolders = 12;
        private static readonly List<EffectPreview> s_holders = [];

        private static readonly IBrush Backdrop = new SolidColorBrush(Color.Parse("#151515"));
        private static readonly IBrush Mark = new SolidColorBrush(Color.FromArgb(190, 255, 255, 255));
        private static readonly IBrush LabelBack = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0));

        private readonly ShaderEffectDefinition _definition;
        private bool _scrubbing;
        private double _progress = RestSeconds / EffectPreviewRenderer.Seconds;
        private WriteableBitmap? _bitmap;
        private byte[]? _restPixels;   // the resting picture (second 1): kept, so the pointer leaving the card puts it back without the GPU or the disk
        private byte[]?[]? _frames;    // the scrub pictures (null = not made yet), by step
        private int _shownStep = -1;   // the step of the scrub picture on show (-1 = the resting picture)
        private bool _diskChecked;     // the disk cache was asked for this card's scrub pictures (found or not)
        private bool _diskLoading;     // ...and the answer has not come back yet (no rendering meanwhile)
        private int _frameFailures;    // scrub pictures that could not be made since the pointer came: three and it stops asking
        private bool _inFlight;        // a picture is being made on the render thread: only one request per card at a time
        private bool _again;           // the resting picture was asked for while another was being made
        private bool _attached;
        private bool _wanted;
        private bool _firstDrawQueued;
        private DispatcherTimer? _spinTimer;
        private readonly Stopwatch _spinClock = Stopwatch.StartNew();

        public EffectPreview(ShaderEffectDefinition definition)
        {
            _definition = definition;
            ClipToBounds = true;
        }

        private const double FallbackWidth = 124;
        private const double AspectRatio = 16.0 / 9.0;   // the renderer's picture is 256 x 144

        /// <summary>As wide as the card allows, as high as 16:9 needs: a wider card gets a bigger picture.</summary>
        protected override Size MeasureOverride(Size availableSize)
        {
            double width = double.IsFinite(availableSize.Width) ? availableSize.Width : FallbackWidth;
            return new Size(width, width / AspectRatio);
        }

        /// <summary>True while the pointer is over the card. Leaving puts the still picture (second 1) back.</summary>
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
                    _shownStep = -1;
                    _progress = RestSeconds / EffectPreviewRenderer.Seconds;
                    Draw();
                }
                else
                {
                    _frameFailures = 0;
                    HoldFrames();
                    InvalidateVisual();
                    ShowScrub();
                }
            }
        }

        /// <summary>Shows the effect at <paramref name="progress"/> of the window (0 = second 0, 1 = second 5): at once, from the pictures already made (the nearest one while the exact one is still being made).</summary>
        public void ScrubTo(double progress)
        {
            _progress = Math.Clamp(double.IsFinite(progress) ? progress : 0.0, 0.0, 1.0);
            ShowScrub();
        }

        private int StepOf(double progress) => Math.Clamp((int)Math.Round(progress * (ScrubSteps - 1)), 0, ScrubSteps - 1);

        private void HoldFrames()
        {
            if (_frames == null)
            {
                _frames = new byte[ScrubSteps][];
                _diskChecked = false;
            }
            s_holders.Remove(this);
            s_holders.Add(this);
            while (s_holders.Count > MaxHolders)
                s_holders[0].ReleaseFrames();
        }

        private void ReleaseFrames()
        {
            _frames = null;
            _shownStep = -1;
            _diskChecked = false;
            s_holders.Remove(this);
        }

        /// <summary>
        /// While the pointer is on the card: puts the picture nearest to the pointer on show (nothing slow: a copy of an array that is already there), then asks the render thread for the next missing one.
        /// The pointer never waits for a picture: it sees the nearest one, and the exact one replaces it as soon as it is made.
        /// </summary>
        private void ShowScrub()
        {
            if (!_scrubbing)
                return;

            int want = StepOf(_progress);
            if (_frames is { } frames)
            {
                int best = -1;
                for (int d = 0; d < ScrubSteps && best < 0; d++)
                {
                    if (want - d >= 0 && frames[want - d] != null)
                        best = want - d;
                    else if (want + d < ScrubSteps && frames[want + d] != null)
                        best = want + d;
                }

                if (best >= 0 && best != _shownStep && frames[best] is { } pixels)
                {
                    Show(pixels);
                    _shownStep = best;
                }
            }

            InvalidateVisual(); // the marker follows the pointer
            PumpFrames();
        }

        /// <summary>Asks for the missing scrub picture nearest to the pointer (one at a time per card; the next is asked for when this one is back).</summary>
        private void PumpFrames()
        {
            if (!_scrubbing || _inFlight || _frames is not { } frames || _frameFailures >= 3)
                return;
            // The pictures of an effect that has not changed since they were made come from the disk (a read on a pool thread), without the GPU
            if (!_diskChecked)
            {
                LoadScrubFromDisk(frames);
                return;
            }

            if (!OperatingSystem.IsWindows() || EffectPreviewRenderer.Instance.Failed)
                return;

            int want = StepOf(_progress);
            int step = -1;
            for (int d = 0; d < ScrubSteps && step < 0; d++)
            {
                if (want - d >= 0 && frames[want - d] == null)
                    step = want - d;
                else if (want + d < ScrubSteps && frames[want + d] == null)
                    step = want + d;
            }
            if (step < 0)
                return; // all made

            _inFlight = true;
            int made = step;
            EffectPreviewRenderer.Instance.RenderAsync(_definition, made / (double)(ScrubSteps - 1), null, () => _scrubbing && ReferenceEquals(_frames, frames), pixels => OnFrame(frames, made, pixels));
        }

        private void LoadScrubFromDisk(byte[]?[] frames)
        {
            if (_diskLoading)
                return;

            _diskLoading = true;
            ShaderEffectDefinition definition = _definition;
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                byte[][]? loaded = EffectPreviewCache.TryLoadScrub(definition, ScrubSteps);
                Dispatcher.UIThread.Post(() => OnDiskFrames(frames, loaded), DispatcherPriority.Render);
            });
        }

        /// <summary>The disk answered (UI thread): the pictures are in, or they have to be rendered (and are then kept on the disk when all are made).</summary>
        private void OnDiskFrames(byte[]?[] frames, byte[][]? loaded)
        {
            _diskLoading = false;
            if (!ReferenceEquals(_frames, frames))
                return; // given back meanwhile: asked again at the next hover

            _diskChecked = true;
            if (loaded != null)
            {
                for (int i = 0; i < frames.Length && i < loaded.Length; i++)
                    frames[i] ??= loaded[i];
            }

            if (_scrubbing)
                ShowScrub(); // shows what came and, when the disk had nothing, starts rendering
        }

        /// <summary>A scrub picture is back from the render thread (UI thread).</summary>
        private void OnFrame(byte[]?[] frames, int step, byte[]? pixels)
        {
            _inFlight = false;
            if (pixels != null)
            {
                if (ReferenceEquals(_frames, frames))
                {
                    frames[step] = pixels;
                    if (Array.TrueForAll(frames, static f => f != null))
                        EffectPreviewCache.StoreScrub(_definition, frames); // the last one: keep them all on the disk until the effect is edited
                }
            }
            else if (_scrubbing)
            {
                _frameFailures++;
            }

            if (_scrubbing)
            {
                ShowScrub();
            }
            else if (_again)
            {
                _again = false;
                Draw(); // the pointer left meanwhile and the resting picture was asked for
            }
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            _attached = true;
            if (_wanted)
                BeginFirstPicture();
        }

        /// <summary>
        /// The panel's word that this card is on screen (true) or not (false). Only a wanted card makes its still picture and runs the spinner: a hundred cards that nobody sees used to compile a hundred
        /// pipelines on the UI thread and run a hundred 20 Hz timers, which is what froze the app while the panel loaded.
        /// </summary>
        public void SetWanted(bool wanted)
        {
            if (_wanted == wanted)
                return;
            _wanted = wanted;
            if (wanted)
                BeginFirstPicture();
            else
                StopSpinner();
        }

        private void BeginFirstPicture()
        {
            if (_bitmap != null || !_attached)
                return;
            StartSpinner();

            // The still picture. Queued at a low priority: the cards in view fill in one at a time (the cached ones are nearly free) and never stall the window.
            if (_firstDrawQueued)
                return;
            _firstDrawQueued = true;
            Dispatcher.UIThread.Post(() =>
            {
                _firstDrawQueued = false;
                if (_bitmap == null && !_scrubbing && _attached && _wanted)
                    Draw();
            }, DispatcherPriority.Background);
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            _attached = false;
            StopSpinner();
            Scrubbing = false;
            ReleaseFrames();
        }

        // ---- loading spinner: shown until the first GPU picture is ready (the renderer starts on first use and takes a moment)

        /// <summary>The preview cannot be shown at all (no GPU renderer): the card says so.</summary>
        private static bool Unavailable => !OperatingSystem.IsWindows() || EffectPreviewRenderer.Instance.Failed;

        private bool IsLoading => _bitmap == null && !Unavailable;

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
                int behind = (head - i + dots) % dots;                       // 0 = the leading dot, then fading behind it
                byte alpha = (byte)(255 - (behind * 22));
                var brush = new SolidColorBrush(Color.FromArgb(alpha, 200, 200, 200));
                context.DrawEllipse(brush, null, new Point(rect.Center.X + (Math.Cos(angle) * radius), rect.Center.Y + (Math.Sin(angle) * radius)), dotRadius, dotRadius);
            }
        }

        /// <summary>
        /// Makes the card show its resting picture. NEVER waits for the GPU: it comes from memory or the disk cache, else it is rendered on the render thread
        /// (see <see cref="EffectPreviewRenderer.RenderAsync"/>) and shown when it is back. A card used to render on the UI thread and wait for the GPU thread (shared with the viewers) and for the shader
        /// compile of an effect it had not drawn yet: that is what made clicking and dragging cards wait for seconds.
        /// </summary>
        private void Draw()
        {
            if (_scrubbing)
            {
                ShowScrub();
                return;
            }

            // The resting picture (default values, second 1) is the same every time: memory first, then the disk cache
            if (_restPixels != null)
            {
                Show(_restPixels);
                return;
            }

            byte[]? cached = null;
            if (EffectPreviewCache.TryLoad(_definition, ref cached) && cached != null)
            {
                _restPixels = cached;
                Show(cached);
                return;
            }

            if (!OperatingSystem.IsWindows() || EffectPreviewRenderer.Instance.Failed)
            {
                StopSpinner(); // no renderer: Render says so
                return;
            }

            if (_inFlight)
            {
                _again = true; // asked for again when the picture that is being made is back
                return;
            }

            _inFlight = true;
            EffectPreviewRenderer.Instance.RenderAsync(_definition, RestSeconds / EffectPreviewRenderer.Seconds, null, () => _attached && _wanted, OnRendered);
        }

        /// <summary>The resting picture is back from the render thread (UI thread).</summary>
        private void OnRendered(byte[]? pixels)
        {
            _inFlight = false;
            bool again = _again;
            _again = false;
            if (pixels != null)
            {
                _restPixels = pixels;
                EffectPreviewCache.Store(_definition, pixels);
            }

            if (_scrubbing)
            {
                PumpFrames(); // the pointer came onto the card while this was being made: its pictures were waiting
                InvalidateVisual();
                return;
            }

            if (pixels != null)
            {
                Show(pixels);
                return;
            }

            if (!IsLoading)
                StopSpinner();
            InvalidateVisual();
            if (again && _attached && _wanted)
                Draw();
        }

        /// <summary>Puts the picture on the card (a copy into its bitmap, nothing slow).</summary>
        private void Show(byte[] pixels)
        {
            const int w = EffectPreviewRenderer.Width;
            const int h = EffectPreviewRenderer.Height;
            if (pixels.Length < w * h * 4)
                return;

            _bitmap ??= new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            using (ILockedFramebuffer frame = _bitmap.Lock())
            {
                for (int y = 0; y < h; y++)
                    Marshal.Copy(pixels, y * w * 4, frame.Address + (y * frame.RowBytes), w * 4);
            }

            if (!IsLoading)
                StopSpinner();
            InvalidateVisual();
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

            // No GPU renderer: say so (the reason is in the log, category "Effects")
            var text = new FormattedText("Preview unavailable", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 10, Mark);
            context.DrawText(text, new Point((rect.Width - text.Width) / 2, (rect.Height - text.Height) / 2));
        }

        /// <summary>While scrubbing: a thin marker at the pointer's place and the second it stands for, so a moving effect can be found again.</summary>
        private void DrawScrubMarks(DrawingContext context, Rect rect)
        {
            double x = rect.Width * _progress;
            context.DrawLine(new Pen(Mark, 1), new Point(x, 0), new Point(x, rect.Height));

            var label = new FormattedText((_progress * EffectPreviewRenderer.Seconds).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s",
                System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 9, Brushes.White);
            var box = new Rect(3, rect.Height - label.Height - 5, label.Width + 8, label.Height + 2);
            context.DrawRectangle(LabelBack, null, box, 3, 3);
            context.DrawText(label, new Point(box.X + 4, box.Y + 1));
        }
    }

    // ------------------------------------------------------------------ audio side

    /// <summary>
    /// The Audio side of the panel: one card per AUDIO effect of the library (the <c>"kind": "audio"</c> files), a tab per category, Apply to selection. Same ways to use it as the picture cards (click, double-click, Enter, drag onto
    /// an audio clip) but the card is a small vector picture of the effect (nothing to render: the effect is sound). An audio effect works on the WHOLE clip; a part of it is what an audio transition is for.
    /// The parameters are edited in the Effect Controls panel, like those of every effect.
    /// </summary>
    private sealed class AudioEffectsSide : UserControl
    {
        private readonly Dictionary<string, AudioCard> _cards = [];
        private readonly Dictionary<string, CategoryTab> _tabs = new(StringComparer.OrdinalIgnoreCase);
        private readonly FillWrapPanel _wrap = new() { Margin = new Thickness(8, 0, 8, 8) };
        private readonly WrapPanel _tabStrip = new() { Orientation = Orientation.Horizontal };
        private readonly Border _tabBorder;
        private readonly TextBlock _noMatch = global::SparkyEdit.Helpers.PanelSearch.NoMatchLabel();
        private string? _query;
        private readonly ScrollViewer _scroll;
        private readonly TextBlock _status;
        private readonly TextBlock _empty;
        private readonly ActionButton _apply;
        private ShaderEffectDefinition? _selected;
        private string _category = AllTab;
        private bool _canApply;
        private bool _refreshQueued;
        private bool _library;

        /// <summary>Built-in audio effects (false) or the library's custom ones (true). The host's library switch.</summary>
        public void SetLibrary(bool on)
        {
            _library = on;
            Rebuild();
        }

        public AudioEffectsSide()
        {
            Focusable = true;
            Background = ThemeColors.Neutral[1];

            var tabBorder = new Border
            {
                Background = ThemeColors.Neutral[2],
                BorderBrush = ThemeColors.Neutral[4],
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = _tabStrip,
            };
            _tabBorder = tabBorder;

            _empty = new TextBlock
            {
                Margin = new Thickness(16),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeColors.Neutral[10],
                Text = "No audio effects found. Put *.speffect files with \"kind\": \"audio\" in the Effects folder next to the program or in %AppData%\\SparkyEdit\\Effects.",
                IsVisible = false,
            };

            _status = new TextBlock
            {
                FontSize = 11,
                Foreground = ThemeColors.Neutral[10],
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            _apply = new ActionButton("Apply to selection");
            _apply.Click += ApplySelected;

            var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(12, 8) };
            Grid.SetColumn(_status, 0);
            Grid.SetColumn(_apply, 1);
            footer.Children.Add(_status);
            footer.Children.Add(_apply);
            var footerBorder = new Border
            {
                BorderBrush = ThemeColors.Neutral[4],
                BorderThickness = new Thickness(0, 1, 0, 0),
                Background = ThemeColors.Neutral[2],
                Child = footer,
            };

            var body = new StackPanel();
            body.Children.Add(_empty);
            body.Children.Add(_noMatch);
            body.Children.Add(_wrap);
            _scroll = new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

            var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
            Grid.SetRow(tabBorder, 0);
            Grid.SetRow(_scroll, 1);
            Grid.SetRow(footerBorder, 2);
            root.Children.Add(tabBorder);
            root.Children.Add(_scroll);
            root.Children.Add(footerBorder);
            Content = root;

            Rebuild();

            TimelineEditor.OnChange += _ => QueueRefresh();
            EffectLibrary.Changed += () => Dispatcher.UIThread.Post(Rebuild); // a project can bring an effect this machine does not have
        }

        private void Rebuild()
        {
            IReadOnlyList<ShaderEffectDefinition> all = _library ? (IReadOnlyList<ShaderEffectDefinition>)EffectLibrary.Custom.Where(d => d.IsAudio).ToList() : EffectLibrary.AudioAll;

            _cards.Clear();
            _tabs.Clear();
            _wrap.Children.Clear();
            _tabStrip.Children.Clear();

            foreach (ShaderEffectDefinition definition in all)
            {
                var card = new AudioCard(definition);
                card.Selected += () => Select(definition);
                card.DragStarted += e => OnCardDragStarted(definition, card, e);
                card.ApplyRequested += () =>
                {
                    Select(definition);
                    ApplySelected();
                };
                _cards[definition.Id] = card;
                _wrap.Children.Add(card);
            }

            AddTab(AllTab, all.Count);
            foreach (IGrouping<string, ShaderEffectDefinition> group in all.GroupBy(d => d.Category, StringComparer.OrdinalIgnoreCase))
                AddTab(group.Key, group.Count());

            if (!_tabs.ContainsKey(_category))
                _category = AllTab;
            if (_selected == null || !_cards.ContainsKey(_selected.Id))
                _selected = all.Count > 0 ? all[0] : null;

            _empty.Text = _library
                ? "The library has no audio effects. Make one with Sparky.Effects.Create in the Script panel: it is kept in this project and shows up here."
                : "No audio effects found. Put *.speffect files with \"kind\": \"audio\" in the Effects folder next to the program or in %AppData%\\SparkyEdit\\Effects.";
            _empty.IsVisible = all.Count == 0;
            ShowCategory(_category);
            if (_selected != null)
                Select(_selected);
            RefreshState();
        }

        private void AddTab(string category, int count)
        {
            var tab = new CategoryTab(category);
            ToolTip.SetTip(tab, count == 1 ? "1 effect" : count + " effects");
            tab.Click += () => ShowCategory(category);
            _tabs[category] = tab;
            _tabStrip.Children.Add(tab);
        }

        /// <summary>The search of the host panel: a text filters the cards of every category by name; null turns it off (the tabs show again). The host owns the search box.</summary>
        public void SetSearch(string? query)
        {
            _query = query;
            _tabBorder.IsVisible = query == null;
            ShowCategory(_category);
        }

        private void ShowCategory(string category)
        {
            _category = category;
            bool searching = _query != null;
            bool any = false;
            foreach (AudioCard card in _cards.Values)
            {
                card.IsVisible = searching
                    ? global::SparkyEdit.Helpers.PanelSearch.Matches(_query, card.Definition.Name, card.Definition.Category)
                    : category == AllTab || string.Equals(card.Definition.Category, category, StringComparison.OrdinalIgnoreCase);
                any |= card.IsVisible;
            }

            _noMatch.IsVisible = searching && !any;
            if (searching && !any)
                _noMatch.Text = global::SparkyEdit.Helpers.PanelSearch.NoMatchText(_query);
            foreach (KeyValuePair<string, CategoryTab> pair in _tabs)
                pair.Value.IsActive = string.Equals(pair.Key, category, StringComparison.OrdinalIgnoreCase);
            _scroll.Offset = default;
        }

        private void Select(ShaderEffectDefinition definition)
        {
            _selected = definition;
            foreach (KeyValuePair<string, AudioCard> pair in _cards)
                pair.Value.IsSelected = pair.Key == definition.Id;
            RefreshState();
            Focus();
        }

        private async void OnCardDragStarted(ShaderEffectDefinition definition, AudioCard card, PointerPressedEventArgs e)
        {
            Select(definition);
            EffectDrag.Begin(definition);
            try
            {
                await DragDrop.DoDragDropAsync(e, EffectDrag.CreateTransfer(), DragDropEffects.Copy);
            }
            catch (Exception ex)
            {
                NotificationPortal.Instance.Show(new Notification { Type = NotificationType.Error, Title = "Drag effect", Content = ex.Message, DurationMs = 6000 });
            }
            finally
            {
                EffectDrag.End();
                card.ClearHover();
                InputDispatcher.Instance.EndExternalDrag(); // the OS drag swallowed the mouse-up
                RefreshState();
            }
        }

        private void ApplySelected()
        {
            if (!_canApply || _selected == null)
                return;

            EffectCommands.Instance.Apply(_selected);
            RefreshState();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
            {
                ApplySelected();
                e.Handled = true;
            }
        }

        private void QueueRefresh()
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_refreshQueued)
                    return;

                _refreshQueued = true;
                Dispatcher.UIThread.Post(() =>
                {
                    _refreshQueued = false;
                    RefreshState();
                });
            });
        }

        /// <summary>What the current selection allows: how many selected clips are audio clips, and why Apply is off when it is.</summary>
        private void RefreshState()
        {
            int selected = 0;
            int audio = 0;
            string why = string.Empty;
            bool project = true;
            try
            {
                IReadOnlyList<Clip> clips = TimelineEditor.Clips.GetSelected();
                selected = clips.Count;
                audio = clips.Count(c => EffectOperations.CanApply(c, _selected));
                why = EffectCommands.WhyNotApplicable(clips, _selected);
            }
            catch (Exception)
            {
                project = false; // no timeline open
            }

            string text;
            IBrush color = ThemeColors.Neutral[10];
            if (_selected == null)
                text = "No effect selected.";
            else if (!project)
                text = "Open a project to use effects.";
            else if (selected == 0)
                text = "Select an audio clip on the timeline.";
            else if (why.Length > 0)
            {
                text = why;
                color = ThemeColors.Warning[8];
            }
            else
            {
                text = audio == 1 ? "1 audio clip selected." : audio + " audio clips selected.";
                if (audio < selected)
                    text += " The rest cannot have an audio effect.";
                color = ThemeColors.Neutral[12];
            }

            _status.Text = text;
            _status.Foreground = color;
            ToolTip.SetTip(_status, text);
            _canApply = project && _selected != null && selected > 0 && why.Length == 0;
            _apply.IsEnabledLook = _canApply;
        }
    }

    /// <summary>One audio effect: a small vector picture of it (see <see cref="AudioGlyph"/>) and its name. Click selects, double-click applies, a drag starts the drop onto a clip.</summary>
    private sealed class AudioCard : Border
    {
        private const double DragThreshold = 5;

        private readonly TextBlock _name;
        private bool _hovered;
        private bool _isSelected;
        private Point? _dragOrigin;
        private PointerPressedEventArgs? _dragTrigger;

        public event Action? Selected;
        public event Action? ApplyRequested;
        public event Action<PointerPressedEventArgs>? DragStarted;

        public ShaderEffectDefinition Definition { get; }

        public AudioCard(ShaderEffectDefinition definition)
        {
            Definition = definition;
            Margin = new Thickness(4);
            Padding = new Thickness(6);
            CornerRadius = new CornerRadius(6);
            BorderThickness = new Thickness(1);
            Cursor = new Cursor(StandardCursorType.Hand);

            _name = new TextBlock
            {
                Text = definition.Name,
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 6, 0, 0),
            };

            var stack = new StackPanel();
            stack.Children.Add(new AudioGlyph(definition.AudioMode) { HorizontalAlignment = HorizontalAlignment.Stretch });
            stack.Children.Add(_name);
            Child = stack;

            ToolTip.SetTip(this, definition.Description.Length > 0 ? definition.Description : definition.Name);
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
            if (trigger != null)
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
            Restyle();
        }
    }

    /// <summary>The picture on an audio card: a vector illustration of the effect (see <see cref="AudioEffectIcons"/>: faders for the equalizer, a robot for the robot voice, a jet plane for the flanger ...) on a soft tile.</summary>
    private sealed class AudioGlyph : Control
    {
        private const double FallbackWidth = 124;
        private const double AspectRatio = 16.0 / 9.0;

        private static readonly IBrush Backdrop = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(Color.Parse("#1d2733"), 0), new GradientStop(Color.Parse("#121212"), 1) },
        };

        private readonly string _mode;

        public AudioGlyph(string mode)
        {
            _mode = mode;
            ClipToBounds = true;
        }

        /// <summary>As wide as the card allows, as high as 16:9 needs: a wider card gets a bigger tile.</summary>
        protected override Size MeasureOverride(Size availableSize)
        {
            double width = double.IsFinite(availableSize.Width) ? availableSize.Width : FallbackWidth;
            return new Size(width, width / AspectRatio);
        }

        public override void Render(DrawingContext context)
        {
            double w = Bounds.Width;
            double h = Bounds.Height;
            if (w <= 0 || h <= 0)
                return;

            context.DrawRectangle(Backdrop, null, new Rect(0, 0, w, h), 6, 6);

            // a soft glow of the accent colour behind the picture (three faint discs, so it follows the theme's colour)
            IBrush accent = ThemeColors.Primary[8];
            var centre = new Point(w / 2, h / 2);
            for (int i = 0; i < 3; i++)
            {
                double k = 1.0 - (i * 0.25);
                using (context.PushOpacity(0.05))
                    context.DrawEllipse(accent, null, centre, w * 0.34 * k, h * 0.62 * k);
            }

            double side = Math.Min(w, h) - 14;
            AudioEffectIcons.Draw(context, _mode, new Rect((w - side) / 2, (h - side) / 2, side, side), accent);
        }
    }

    // ------------------------------------------------------------------ category tab

    /// <summary>One tab of the strip above the cards (same look as the tabs of the left panel host).</summary>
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

    // ------------------------------------------------------------------ button

    private sealed class ActionButton : Border
    {
        private readonly TextBlock _label;
        private bool _hovered;
        private bool _enabledLook;

        public event Action? Click;

        public ActionButton(string text)
        {
            Height = 26;
            Padding = new Thickness(12, 0);
            CornerRadius = new CornerRadius(4);
            Cursor = new Cursor(StandardCursorType.Hand);
            _label = new TextBlock { Text = text, FontSize = 11, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            Child = _label;
            Restyle();
        }

        /// <summary>Looks like a button that can be pressed (false: greyed, presses are ignored).</summary>
        public bool IsEnabledLook
        {
            get => _enabledLook;
            set
            {
                _enabledLook = value;
                Cursor = new Cursor(value ? StandardCursorType.Hand : StandardCursorType.Arrow);
                Restyle();
            }
        }

        private void Restyle()
        {
            Background = !_enabledLook ? ThemeColors.Neutral[4] : _hovered ? ThemeColors.Primary[9] : ThemeColors.Primary[7];
            _label.Foreground = _enabledLook ? Brushes.White : ThemeColors.Neutral[9];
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
            if (_enabledLook && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                Click?.Invoke();
                e.Handled = true;
            }
        }
    }
}
