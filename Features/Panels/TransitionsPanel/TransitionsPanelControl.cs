namespace SparkyEdit.TransitionsPanel;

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
using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.PlaybackPipeline.SceneComposition;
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
/// The transitions panel (a tab of the top-left cell, see <c>LeftPanelHost</c>): one card per transition file of the Transitions folder (<see cref="TransitionLibrary"/>), each with a small
/// live preview that you scrub by moving the pointer across it, with the REAL transition (see <see cref="TransitionPreviewRenderer"/>).
/// Drag a card onto a clip of the timeline, or pick a card, select clips and press Apply (or double-click the card / press Enter). The panel only asks the timeline side to do the editing
/// (<see cref="TransitionCommands.Apply(TransitionDefinition)"/>); it never touches a clip itself.
/// Transitions only play on 2D clips: the status line says what the current selection allows and Apply stays off when it has no 2D clip in it.
/// The cards are grouped by the <c>"category"</c> of their .sptrans file: a tab per group (plus "All") above the cards, so a new folder / category of transitions gets its tab with no code.
/// </summary>
public sealed class TransitionsPanelControl : UserControl
{
    private const string AllTab = "All";

    /// <summary>Audio transitions (crossfades, fades) have a group of their own: they are not in "All" and not mixed into the picture categories.</summary>
    private const string AudioTab = "Audio";

    /// <summary>What the panel offers: picture transitions between clips, letter-by-letter animations of text clips (the Text Effects presets), or audio transitions. One button switches.</summary>
    private enum Mode
    {
        Visual,
        Text,
        Audio,
    }

    private readonly Dictionary<string, TransitionCard> _cards = [];
    private readonly global::SparkyEdit.TextEffectsPanel.TextEffectsPanelControl _text;
    private readonly Grid _pictureBody;
    private readonly Border _tabBorder;
    private Border? _audioDivider;
    private readonly global::SparkyEdit.Helpers.LibraryToggle _libraryToggle = new("transitions");
    private readonly TextBlock _emptyLibrary = global::SparkyEdit.Helpers.PanelSearch.NoMatchLabel();

    /// <summary>False = the built-in transitions, true = the library (the custom ones, kept apart from the built-in ones).</summary>
    private bool _library;
    private readonly Dictionary<Mode, global::SparkyEdit.Helpers.ModeButton> _modeButtons = [];
    private readonly global::SparkyEdit.Helpers.SearchToggle _searchToggle = new();
    private readonly global::SparkyEdit.Helpers.SearchBar _searchBar = new("Search transitions\u2026");
    private readonly TextBlock _noMatch = global::SparkyEdit.Helpers.PanelSearch.NoMatchLabel();
    private Mode _mode = Mode.Visual;

    /// <summary>What is typed in the search box; null while the search is off (the category tabs show instead of the box).</summary>
    private string? _query;
    private readonly Dictionary<string, CategoryTab> _tabs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ScrollViewer _scroll;
    private readonly TextBlock _status;
    private readonly ActionButton _apply;
    private TransitionDefinition? _selected = TransitionLibrary.DefaultDefinition;
    private bool _refreshQueued;
    private bool _canApply;

    public TransitionsPanelControl()
    {
        Focusable = true;
        Background = ThemeColors.Neutral[1];

        var wrap = new FillWrapPanel { Margin = new Thickness(8, 0, 8, 8) };
        _wrap = wrap;
        // A card for every transition there is (built-in and custom); the library switch decides which of them show
        foreach (TransitionDefinition definition in TransitionLibrary.Every)
            wrap.Children.Add(MakeCard(definition));

        // One tab per category of the set being shown (the library lists Basic first), after "All"
        var tabStrip = new WrapPanel { Orientation = Orientation.Horizontal };
        _tabStrip = tabStrip;
        int audioCount = TransitionLibrary.Every.Count(d => d.IsAudio);
        _tabBorder = new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = tabStrip,
        };
        RebuildTabs();

        _status = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeColors.Neutral[10],
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _apply = new ActionButton("Apply to selection");
        _apply.Click += ApplySelected;

        // Max length of a new transition: a share of each clip and / or a fixed time (empty = no limit), so one Apply can serve hundreds of clips of very different lengths
        var limits = new TransitionLimitBar();

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), Margin = new Thickness(12, 8) };
        Grid.SetColumn(_status, 0);
        Grid.SetColumn(limits, 1);
        Grid.SetColumn(_apply, 2);
        footer.Children.Add(_status);
        footer.Children.Add(limits);
        footer.Children.Add(_apply);
        var footerBorder = new Border
        {
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(0, 1, 0, 0),
            Background = ThemeColors.Neutral[2],
            Child = footer,
        };

        var scrollBody = new StackPanel();
        scrollBody.Children.Add(_noMatch);
        scrollBody.Children.Add(_emptyLibrary);
        scrollBody.Children.Add(wrap);
        _scroll = new ScrollViewer { Content = scrollBody, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        Grid.SetRow(_tabBorder, 0);
        Grid.SetRow(_scroll, 1);
        Grid.SetRow(footerBorder, 2);
        root.Children.Add(_tabBorder);
        root.Children.Add(_scroll);
        root.Children.Add(footerBorder);

        // The text animations are the Text Effects presets: the very same panel, shown in place of the picture cards while the switch is on Text
        _text = new global::SparkyEdit.TextEffectsPanel.TextEffectsPanelControl(transitionsOnly: true) { IsVisible = false };
        _pictureBody = root;
        var body = new Grid();
        body.Children.Add(root);
        body.Children.Add(_text);

        // One toggle per kind, side by side: the one that is on shows its cards
        var modeStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        void AddMode(Mode mode, string icon, string name, string tip)
        {
            var button = new global::SparkyEdit.Helpers.ModeButton(icon, name, tip);
            button.Click += () => SetMode(mode);
            _modeButtons[mode] = button;
            modeStrip.Children.Add(button);
        }
        AddMode(Mode.Visual, "\u25D0", "Visual", "Visual transitions between clips");
        AddMode(Mode.Text, "T", "Text", "Letter-by-letter animations of text clips");
        if (audioCount > 0)
            AddMode(Mode.Audio, "\u266A", "Audio", "Audio transitions (crossfades, fades)");

        // The search toggle at the right end of the row; while it is on, the search box takes the place of the category tabs
        _searchToggle.Click += () => SetSearch(_query == null);
        _searchBar.QueryChanged += OnQueryChanged;
        _searchBar.CloseRequested += () => SetSearch(false);
        // The library switch sits beside the magnifier: built-in transitions <-> the library (the custom transitions)
        _libraryToggle.Click += () => SetLibrary(!_library);
        _libraryToggle.Margin = new Thickness(0, 0, 4, 0);
        var modeRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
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
        Grid.SetRow(body, 2);
        outer.Children.Add(modeBar);
        outer.Children.Add(_searchBar);
        outer.Children.Add(body);
        Content = outer;

        SetMode(Mode.Visual);

        if (_selected != null)
            Select(_selected);
        RefreshState();

        // Start the preview renderer now (it takes a moment): by the time the panel is looked at, the cards have their pictures
        if (OperatingSystem.IsWindows())
            Dispatcher.UIThread.Post(() => TransitionPreviewRenderer.Instance.Warm(), DispatcherPriority.Background);

        // The selection of the timeline decides what Apply can do: look again after every edit / selection change (queued, so a burst of events costs one look)
        TimelineEditor.OnChange += _ => QueueRefresh();

        // A transition made while the program runs (the MCP server) or brought by a project: its card appears (the event can come from any thread)
        TransitionLibrary.Changed += () => Dispatcher.UIThread.Post(OnLibraryChanged);
    }

    private FillWrapPanel? _wrap;
    private Panel? _tabStrip;

    private TransitionCard MakeCard(TransitionDefinition definition)
    {
        var card = new TransitionCard(definition);
        card.Selected += () => Select(definition);
        card.DragStarted += e => OnCardDragStarted(definition, card, e);
        card.ApplyRequested += () =>
        {
            Select(definition);
            ApplySelected();
        };
        _cards[definition.Id] = card;
        return card;
    }

    /// <summary>The library gained or replaced a transition: give it a card (and a tab for a new category), keep everything else as it is.</summary>
    private void OnLibraryChanged()
    {
        if (_wrap == null || _tabStrip == null)
            return;

        bool changed = false;
        IReadOnlyList<TransitionDefinition> every = TransitionLibrary.Every;

        // A transition that is gone (the project that brought it was closed, or it was removed): its card goes too
        var ids = new HashSet<string>(every.Select(d => d.Id), StringComparer.Ordinal);
        foreach (string gone in _cards.Keys.Where(k => !ids.Contains(k)).ToList())
        {
            _wrap.Children.Remove(_cards[gone]);
            _cards.Remove(gone);
            changed = true;
        }
        if (_selected != null && !_cards.ContainsKey(_selected.Id))
            _selected = null; // ShowCategory picks another one of the set being shown

        foreach (TransitionDefinition d in every)
        {
            if (_cards.TryGetValue(d.Id, out TransitionCard? old))
            {
                if (ReferenceEquals(old.Definition, d))
                    continue;
                int at = _wrap.Children.IndexOf(old);
                TransitionCard replacement = MakeCard(d);
                if (at >= 0)
                    _wrap.Children[at] = replacement;
                else
                    _wrap.Children.Add(replacement);
                if (_selected?.Id == d.Id)
                    _selected = d;
            }
            else
            {
                _wrap.Children.Add(MakeCard(d));
            }

            changed = true;
        }

        if (!changed)
            return;

        string showing = _tabs.FirstOrDefault(p => p.Value.IsActive && p.Key != AudioTab).Key ?? AllTab;
        RebuildTabs(); // new categories get their tab, the counts in the tooltips are right again
        ShowCategory(_mode == Mode.Audio ? AudioTab : _tabs.ContainsKey(showing) ? showing : AllTab);
        if (_selected != null)
            Select(_selected);
    }

    /// <summary>Switches between the built-in transitions and the library (the custom ones). The tabs are the categories of the set being shown.</summary>
    private void SetLibrary(bool on)
    {
        _library = on;
        _libraryToggle.IsActive = on;
        RebuildTabs();
        ShowCategory(_mode == Mode.Audio ? AudioTab : AllTab);
        RefreshState();
    }

    /// <summary>The transitions of the set being shown: the built-in ones, or the custom ones (the library).</summary>
    private IReadOnlyList<TransitionDefinition> Shown() => _library ? TransitionLibrary.Custom : TransitionLibrary.All;

    /// <summary>(Re)creates the tabs from the set being shown: "All" and the picture categories, then (hidden here, the Audio button of the mode row shows them) the audio group.</summary>
    private void RebuildTabs()
    {
        if (_tabStrip == null)
            return;

        _tabs.Clear();
        _tabStrip.Children.Clear();
        _audioDivider = null;

        IReadOnlyList<TransitionDefinition> shown = Shown();
        IEnumerable<TransitionDefinition> pictures = shown.Where(d => !d.IsAudio);
        int audioCount = shown.Count(d => d.IsAudio);
        AddTab(_tabStrip, AllTab, pictures.Count());
        foreach (IGrouping<string, TransitionDefinition> group in pictures.GroupBy(d => d.Category, StringComparer.OrdinalIgnoreCase))
            AddTab(_tabStrip, group.Key, group.Count());
        if (audioCount > 0)
        {
            _audioDivider = new Border { Width = 1, Height = 16, Margin = new Thickness(6, 6), Background = ThemeColors.Neutral[5], IsVisible = false };
            _tabStrip.Children.Add(_audioDivider);
            AddTab(_tabStrip, AudioTab, audioCount);
            _tabs[AudioTab].IsVisible = false;
        }
    }

    /// <summary>Switches between picture transitions, text animations and audio transitions (one control, so the tab does not grow a row of tabs per kind).</summary>
    private void SetMode(Mode mode)
    {
        _mode = mode;
        foreach (KeyValuePair<Mode, global::SparkyEdit.Helpers.ModeButton> pair in _modeButtons)
            pair.Value.IsActive = pair.Key == mode;

        bool text = mode == Mode.Text;
        _text.IsVisible = text;
        _pictureBody.IsVisible = !text;
        _libraryToggle.IsVisible = !text; // the text animations are presets, they have no library
        if (text)
        {
            _text.Focus();
            return;
        }

        // Audio shows only its cards; the picture tabs (and the old Audio tab) are for the Visual side
        bool audio = mode == Mode.Audio;
        _tabBorder.IsVisible = !audio && _query == null;
        if (_audioDivider != null)
            _audioDivider.IsVisible = false;
        if (_tabs.TryGetValue(AudioTab, out CategoryTab? audioTab))
            audioTab.IsVisible = false;
        ShowCategory(audio ? AudioTab : AllTab);
        RefreshState();
    }

    /// <summary>Turns the search on (the box replaces the category tabs, on every side) or off (the tabs come back, the box is emptied).</summary>
    private void SetSearch(bool on)
    {
        _searchToggle.IsActive = on;
        _searchBar.IsVisible = on;
        _query = on ? _searchBar.Query : null; // before Clear(), so the emptied box does not count as typing
        if (!on)
            _searchBar.Clear();
        _tabBorder.IsVisible = _mode == Mode.Visual && !on;
        _text.SetSearch(_query);
        ShowCategory(CurrentCategory());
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
        ShowCategory(CurrentCategory());
    }

    /// <summary>The tab being looked at (what the cards fall back to when the search is off).</summary>
    private string CurrentCategory() =>
        _mode == Mode.Audio ? AudioTab : _tabs.FirstOrDefault(p => p.Value.IsActive && p.Key != AudioTab).Key ?? AllTab;

    private void AddTab(Panel strip, string category, int count)
    {
        var tab = new CategoryTab(category);
        ToolTip.SetTip(tab, count == 1 ? "1 transition" : count + " transitions");
        tab.Click += () => ShowCategory(category);
        _tabs[category] = tab;
        strip.Children.Add(tab);
    }

    /// <summary>Shows the cards of one category ("All" = every card). The selected transition stays selected, also when its tab is not the one showing.</summary>
    private void ShowCategory(string category)
    {
        bool audioGroup = category == AudioTab;
        bool searching = _query != null;
        bool any = false;
        foreach (TransitionCard card in _cards.Values)
        {
            TransitionDefinition d = card.Definition;
            // Searching looks through every category of the kind being shown (picture or audio)
            bool kind = (audioGroup ? d.IsAudio : !d.IsAudio) && d.IsCustom == _library; // and only of the set being shown (built-in or library)
            card.IsVisible = kind && (searching
                ? global::SparkyEdit.Helpers.PanelSearch.Matches(_query, d.Name, d.Category)
                : audioGroup || category == AllTab || string.Equals(d.Category, category, StringComparison.OrdinalIgnoreCase));
            any |= card.IsVisible;
        }

        _noMatch.IsVisible = searching && !any;
        if (searching && !any)
            _noMatch.Text = global::SparkyEdit.Helpers.PanelSearch.NoMatchText(_query);

        // An empty library says how to fill it
        _emptyLibrary.IsVisible = _library && !searching && !any;
        if (_emptyLibrary.IsVisible)
            _emptyLibrary.Text = audioGroup
                ? "The library has no audio transitions. Make one with Sparky.Transitions.Create in the Script panel: it is kept in this project and shows up here."
                : "The library is empty. Make a transition with Sparky.Transitions.Create in the Script panel: it is kept in this project and shows up here.";

        // The selected card should be one of the kind and the set being looked at: Apply and the status line follow it
        if (_status != null && (_selected == null || _selected.IsAudio != audioGroup || _selected.IsCustom != _library))
        {
            IReadOnlyList<TransitionDefinition> shown = Shown();
            TransitionDefinition? pick = audioGroup
                ? shown.FirstOrDefault(d => d.IsAudio)
                : TransitionLibrary.DefaultDefinition is { IsAudio: false } def && def.IsCustom == _library ? def : shown.FirstOrDefault(d => !d.IsAudio);
            if (pick != null)
                Select(pick);
            else
            {
                _selected = null; // nothing in this set to apply (an empty library)
                foreach (TransitionCard card in _cards.Values)
                    card.IsSelected = false;
                RefreshState();
            }
        }

        foreach (KeyValuePair<string, CategoryTab> pair in _tabs)
            pair.Value.IsActive = string.Equals(pair.Key, category, StringComparison.OrdinalIgnoreCase);

        _scroll.Offset = default;
    }

    private void Select(TransitionDefinition definition)
    {
        _selected = definition;
        foreach (KeyValuePair<string, TransitionCard> pair in _cards)
            pair.Value.IsSelected = pair.Key == definition.Id;
        if (_status != null)
            RefreshState(); // which clips fit depends on the kind (picture or audio)
        Focus();
    }

    /// <summary>
    /// Dragging a card onto a clip of the timeline applies the transition there (the timeline is the drop target, see <see cref="TransitionDrag"/> and
    /// <c>TimelinePanel.OnTransitionDrop</c>). The panel itself never edits a clip.
    /// </summary>
    private async void OnCardDragStarted(TransitionDefinition definition, TransitionCard card, PointerPressedEventArgs e)
    {
        Select(definition);
        TransitionDrag.Begin(definition);
        try
        {
            await DragDrop.DoDragDropAsync(e, TransitionDrag.CreateTransfer(), DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            NotificationPortal.Instance.Show(new Notification { Type = NotificationType.Error, Title = "Drag transition", Content = ex.Message, DurationMs = 6000 });
        }
        finally
        {
            TransitionDrag.End();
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

        TransitionCommands.Instance.Apply(_selected);
        RefreshState();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_mode == Mode.Text)
            return; // the text animations panel handles its own keys
        if (e.Source is TextBox)
            return; // typing a limit: Enter must not apply a transition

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

    /// <summary>Counts the selected clips that can have a transition (see <see cref="TransitionOperations.CanTransition"/>) and updates the status line and the Apply button.</summary>
    private void RefreshState()
    {
        int selected = 0;
        int flat = 0;
        bool project = true;
        bool audio = _selected is { IsAudio: true };
        try
        {
            foreach (Clip clip in TimelineEditor.Clips.GetSelected())
            {
                selected++;
                if (_selected != null ? TransitionOperations.CanTransition(clip, _selected) : TransitionOperations.CanTransition(clip))
                    flat++;
            }
        }
        catch (Exception)
        {
            project = false; // no timeline open
        }

        string text;
        IBrush color = ThemeColors.Neutral[10];
        if (!project)
            text = "Open a project to use transitions.";
        else if (selected == 0)
            text = "Select a clip on the timeline.";
        else if (flat == 0)
        {
            text = audio ? "Audio transitions need an audio clip. Nothing selected can have one." : "Transitions need a 2D clip. Nothing selected can have one.";
            color = ThemeColors.Warning[8];
        }
        else
        {
            string noun = audio ? "audio clip" : "2D clip";
            text = flat == 1 ? "1 " + noun + " selected." : flat + " " + noun + "s selected.";
            if (flat < selected)
                text += " The rest cannot have a transition.";
            color = ThemeColors.Neutral[12];
        }

        _status.Text = text;
        _status.Foreground = color;
        _canApply = project && flat > 0;
        _apply.IsEnabledLook = _canApply;
    }

    // ------------------------------------------------------------------ layout

    /// <summary>
    /// Wraps its (visible) children in rows like a WrapPanel, but shares the whole width out between the columns: as many columns as fit at the minimum card width,
    /// each exactly 1/columns of the width, so no strip of empty space is left at the right edge.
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

    private sealed class TransitionCard : Border
    {
        private readonly TransitionPreview _preview;
        private readonly TextBlock _name;
        private const double DragThreshold = 5;

        private bool _hovered;
        private bool _isSelected;
        private Point? _dragOrigin;
        private PointerPressedEventArgs? _dragTrigger;

        public event Action? Selected;
        public event Action? ApplyRequested;

        /// <summary>The pointer moved far enough with the button down: the host starts the drag (the event is the press that began it).</summary>
        public event Action<PointerPressedEventArgs>? DragStarted;

        public TransitionDefinition Definition { get; }

        public TransitionCard(TransitionDefinition definition)
        {
            Definition = definition;
            Margin = new Thickness(4);
            Padding = new Thickness(6);
            CornerRadius = new CornerRadius(6);
            BorderThickness = new Thickness(1);
            Cursor = new Cursor(StandardCursorType.Hand);
            // No fixed width: FillWrapPanel hands the card its share of the row, and the picture grows with it (16:9)
            _preview = new TransitionPreview(definition) { HorizontalAlignment = HorizontalAlignment.Stretch };
            _name = new TextBlock
            {
                Text = definition.Name,
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 6, 0, 0),
            };

            var stack = new StackPanel();
            stack.Children.Add(_preview);
            stack.Children.Add(_name);
            Child = stack;

            ToolTip.SetTip(this, definition.Description);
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

        /// <summary>The pointer's place across the card is the transition's progress: far left = clip A alone, far right = clip B alone.</summary>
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
    /// A clip "A" (blue) turning into a clip "B" (orange) with the transition's REAL look: the picture comes from <see cref="TransitionPreviewRenderer"/>, which runs the
    /// transition's own HLSL on the GPU through the same scene builder and renderer as the timeline. Still at the middle of the transition; move the pointer across it to scrub: far left is clip A, far right is clip B.
    /// Until its first picture is ready the card shows a spinner; when the renderer cannot start it says so. There is no stand-in animation: a card never shows something that is not the transition.
    /// </summary>
    private sealed class TransitionPreview : Control
    {
        private static readonly IBrush Backdrop = new SolidColorBrush(Color.Parse("#151515"));
        private static readonly IBrush Mark = new SolidColorBrush(Color.FromArgb(190, 255, 255, 255));

        private readonly TransitionDefinition _definition;
        private bool _scrubbing;
        private bool _drawQueued;
        private double _progress = 0.5;
        private WriteableBitmap? _bitmap;
        private byte[]? _pixels;
        private bool _attached;
        private DispatcherTimer? _spinTimer;
        private readonly Stopwatch _spinClock = Stopwatch.StartNew();

        public TransitionPreview(TransitionDefinition definition)
        {
            _definition = definition;
            ClipToBounds = true;
        }

        /// <summary>True while the pointer is over the card. Leaving puts the still picture (the middle of the transition) back.</summary>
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
                    _progress = 0.5;
                    Draw();
                }
            }
        }

        /// <summary>Shows the transition at <paramref name="progress"/> (0 = clip A, 1 = clip B). Many pointer moves arrive per frame: they are drawn at most once per frame.</summary>
        public void ScrubTo(double progress)
        {
            _progress = Math.Clamp(double.IsFinite(progress) ? progress : 0.5, 0.0, 1.0);
            if (_drawQueued)
                return;

            _drawQueued = true;
            Dispatcher.UIThread.Post(() =>
            {
                _drawQueued = false;
                if (_scrubbing)
                    Draw();
            }, DispatcherPriority.Render);
        }

        private const double FallbackWidth = 124;
        private const double AspectRatio = 16.0 / 9.0;   // the renderer's picture is 256 x 144

        /// <summary>As wide as the card allows, as high as 16:9 needs: a wider card gets a bigger picture.</summary>
        protected override Size MeasureOverride(Size availableSize)
        {
            double width = double.IsFinite(availableSize.Width) ? availableSize.Width : FallbackWidth;
            return new Size(width, width / AspectRatio);
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            _attached = true;
            StartSpinner();

            // The still picture (the middle of the transition). Queued at a low priority: a panel with many cards fills in one card at a time and never stalls the window.
            if (_bitmap == null)
                Dispatcher.UIThread.Post(() =>
                {
                    if (_bitmap == null && !_scrubbing && _attached)
                        Draw();
                }, DispatcherPriority.Background);
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            _attached = false;
            StopSpinner();
            Scrubbing = false;
        }

        // ---- loading spinner: shown until the first GPU picture is ready (the renderer starts on first use and takes a moment)

        /// <summary>The preview cannot be shown at all (no GPU renderer): the card says so.</summary>
        private static bool Unavailable => !OperatingSystem.IsWindows() || TransitionPreviewRenderer.Instance.Failed;

        private bool IsAudio => _definition.IsAudio;

        private bool IsLoading => !IsAudio && _bitmap == null && !Unavailable;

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
                double angle = i * 2.0 * Math.PI / dots - Math.PI / 2.0;
                int behind = (head - i + dots) % dots;                       // 0 = the leading dot, then fading behind it
                byte alpha = (byte)(255 - behind * 22);
                var brush = new SolidColorBrush(Color.FromArgb(alpha, 200, 200, 200));
                context.DrawEllipse(brush, null, new Point(rect.Center.X + Math.Cos(angle) * radius, rect.Center.Y + Math.Sin(angle) * radius), dotRadius, dotRadius);
            }
        }

        /// <summary>Renders the transition at the current progress through the GPU and shows it (nothing changes when the renderer is not available: Render then says so).</summary>
        private void Draw()
        {
            if (IsAudio)
            {
                InvalidateVisual(); // an audio transition is drawn as its two gain curves, no GPU picture
                return;
            }

            if (OperatingSystem.IsWindows() && !TransitionPreviewRenderer.Instance.Failed
                && TransitionPreviewRenderer.Instance.TryRender(_definition, _progress, ref _pixels) && _pixels != null)
            {
                const int w = TransitionPreviewRenderer.Width;
                const int h = TransitionPreviewRenderer.Height;
                _bitmap ??= new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
                using (ILockedFramebuffer frame = _bitmap.Lock())
                {
                    for (int y = 0; y < h; y++)
                        Marshal.Copy(_pixels, y * w * 4, frame.Address + y * frame.RowBytes, w * 4);
                }
            }

            if (!IsLoading)
                StopSpinner();
            InvalidateVisual();
        }

        private static readonly IBrush LeavingBrush = new SolidColorBrush(Color.Parse("#4DA3FF"));
        private static readonly IBrush ArrivingBrush = new SolidColorBrush(Color.Parse("#FF9A3D"));

        /// <summary>The gain of the clip that ends (blue) and of the one that starts (orange) over the length of the transition; the white line is the progress.</summary>
        private void DrawAudio(DrawingContext context, Rect rect)
        {
            Rect area = rect.Deflate(10);
            var axis = new Pen(new SolidColorBrush(Color.FromArgb(55, 255, 255, 255)), 1);
            context.DrawLine(axis, new Point(area.Left, area.Bottom), new Point(area.Right, area.Bottom));
            context.DrawLine(axis, new Point(area.Left, area.Top), new Point(area.Right, area.Top));

            float curve = _definition.DefaultParams[0];
            float hold = _definition.DefaultParams[1];
            DrawGain(context, area, curve, hold, leaving: true, LeavingBrush);
            DrawGain(context, area, curve, hold, leaving: false, ArrivingBrush);

            double x = area.Left + (_progress * area.Width);
            context.DrawLine(new Pen(Mark, 1), new Point(x, area.Top), new Point(x, area.Bottom));
        }

        private void DrawGain(DrawingContext context, Rect area, float curve, float hold, bool leaving, IBrush brush)
        {
            const int steps = 48;
            var geometry = new StreamGeometry();
            using (StreamGeometryContext g = geometry.Open())
            {
                for (int i = 0; i <= steps; i++)
                {
                    double p = i / (double)steps;
                    AudioTransitionMath.Gains(_definition.AudioMode, curve, hold, p, out float l, out float a);
                    var point = new Point(area.Left + (p * area.Width), area.Bottom - ((leaving ? l : a) * area.Height));
                    if (i == 0)
                        g.BeginFigure(point, false);
                    else
                        g.LineTo(point);
                }
                g.EndFigure(false);
            }
            context.DrawGeometry(null, new Pen(brush, 2, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), geometry);
        }

        public override void Render(DrawingContext context)
        {
            var rect = new Rect(Bounds.Size);
            context.DrawRectangle(Backdrop, null, rect);

            if (IsAudio)
            {
                DrawAudio(context, rect);
                return;
            }

            if (_bitmap != null)
            {
                context.DrawImage(_bitmap, new Rect(0, 0, _bitmap.PixelSize.Width, _bitmap.PixelSize.Height), rect);
                return;
            }

            if (IsLoading)
            {
                DrawSpinner(context, rect);
                return;
            }

            // No GPU renderer: say so (the reason is in the log, category "Transitions")
            var text = new FormattedText("Preview unavailable", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 10, Mark);
            context.DrawText(text, new Point((rect.Width - text.Width) / 2, (rect.Height - text.Height) / 2));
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
