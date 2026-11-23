namespace SparkyEdit.TextEffectsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Features;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

/// <summary>
/// The Text Effects panel (a tab of the top-left cell, see <c>LeftPanelHost</c>): one card per preset of the <see cref="TextEffectLibrary"/>, a tab per category above the cards
/// (Styles, 3D, Word Sync, Letters In / Out / In &amp; Out, In, Out, In &amp; Out, Emphasis, plus "All"). Word Sync cards make a text react to each word at the moment it is spoken (see <see cref="WordSetup"/>). A style gives the selected text clips a look (colour, outline, shadow, font ...); an animation keys Opacity, Transform or
/// the letter colour over the clip, counted from its start or end. Letters presets work letter by letter (typewriter, letters rising one after the other ...). Pick a card, select text clips on the timeline and press Apply (or double-click the card / press Enter).
/// The panel only asks the timeline side to do the editing (<see cref="EffectCommands.ApplyTextPreset"/>); it never touches a clip itself, and what a preset leaves behind are ordinary
/// effect values and keys that are tuned in the Effect Controls panel. Every card shows the preset on a sample word; an animation card plays: move the pointer across it to scrub a 3 second clip.
/// </summary>
public sealed class TextEffectsPanelControl : UserControl
{
    private const string AllTab = "All";

    private readonly Dictionary<string, PresetCard> _cards = [];
    private readonly Dictionary<string, CategoryTab> _tabs = new(StringComparer.OrdinalIgnoreCase);
    private readonly FillWrapPanel _wrap;
    private readonly WrapPanel _tabStrip;
    private readonly Border _tabBorder;
    private readonly TextBlock _noMatch = global::SparkyEdit.Helpers.PanelSearch.NoMatchLabel();
    private readonly ScrollViewer _scroll;
    private readonly TextBlock _status;
    private readonly ActionButton _apply;
    private TextEffectPreset? _selected;
    private string _category = AllTab;

    /// <summary>What the host's search box holds; null while the search is off (see <see cref="SetSearch"/>).</summary>
    private string? _query;
    private bool _refreshQueued;
    private bool _canApply;

    private readonly bool _transitionsOnly;
    private readonly bool _effectsOnly;

    /// <param name="transitionsOnly">Offer only what plays at the start or end of a clip (the Transitions tab): no looks, no emphasis.</param>
    /// <param name="effectsOnly">Offer only what lasts the whole clip (the Effects tab): the looks (Styles) and the Emphasis loops, nothing that plays at an edge (those are transitions).</param>
    public TextEffectsPanelControl(bool transitionsOnly = false, bool effectsOnly = false)
    {
        _transitionsOnly = transitionsOnly;
        _effectsOnly = effectsOnly && !transitionsOnly;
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

        _status = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeColors.Neutral[10],
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _apply = new ActionButton("Apply to selection");
        _apply.Click += ApplySelected;

        // The Transitions tab limits the length of a new text transition too (the same two boxes as the Visual tab: a share of each clip and / or seconds)
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions(_transitionsOnly ? "*,Auto,Auto" : "*,Auto"), Margin = new Thickness(12, 8) };
        Grid.SetColumn(_status, 0);
        footer.Children.Add(_status);
        if (_transitionsOnly)
        {
            var limits = new global::SparkyEdit.TransitionsPanel.TransitionLimitBar();
            Grid.SetColumn(limits, 1);
            footer.Children.Add(limits);
        }
        Grid.SetColumn(_apply, _transitionsOnly ? 2 : 1);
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
        scrollBody.Children.Add(_wrap);
        _scroll = new ScrollViewer { Content = scrollBody, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        Grid.SetRow(tabBorder, 0);
        Grid.SetRow(_scroll, 1);
        Grid.SetRow(footerBorder, 2);
        root.Children.Add(tabBorder);
        root.Children.Add(_scroll);
        root.Children.Add(footerBorder);
        Content = root;

        // The Transitions tab lists the transitions as ONE flat list (no In / Out / Letters sections): a transition has no direction, the edge it is dropped on decides
        if (_transitionsOnly)
            tabBorder.IsVisible = false;

        Build();

        // The selection of the timeline decides what Apply can do: look again after every edit / selection change (queued, so a burst of events costs one look)
        TimelineEditor.OnChange += _ => QueueRefresh();
    }

    private void Build()
    {
        IReadOnlyList<string> categories = _transitionsOnly ? Array.Empty<string>() : _effectsOnly ? TextEffectLibrary.EffectCategories : TextEffectLibrary.Categories;
        IReadOnlyList<TextEffectPreset> all = _transitionsOnly
            ? TextEffectLibrary.All.Where(p => p.IsTransition).ToList()
            : _effectsOnly
                ? TextEffectLibrary.All.Where(p => TextEffectLibrary.EffectCategories.Contains(p.Category, StringComparer.OrdinalIgnoreCase)).ToList()
                : TextEffectLibrary.All;

        foreach (TextEffectPreset preset in all)
        {
            var card = new PresetCard(preset, _transitionsOnly && preset.IsTransition);
            card.Selected += () => Select(preset);
            card.DragStarted += e => OnCardDragStarted(preset, card, e);
            card.ApplyRequested += () =>
            {
                Select(preset);
                ApplySelected();
            };
            _cards[preset.Id] = card;
            _wrap.Children.Add(card);
        }

        if (!_transitionsOnly)
            AddTab(AllTab, all.Count);
        foreach (string category in categories)
            AddTab(category, all.Count(p => string.Equals(p.Category, category, StringComparison.OrdinalIgnoreCase)));

        _selected = all.Count > 0 ? all[0] : null;
        ShowCategory(AllTab);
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

    /// <summary>
    /// The search of the host panel (Transitions / Effects): a text filters the cards of every category by name; null turns it off (the category tabs show again). The host owns the search box, this side
    /// only hides its own tab strip while a search is on.
    /// </summary>
    public void SetSearch(string? query)
    {
        _query = query;
        _tabBorder.IsVisible = query == null && !_transitionsOnly;
        ShowCategory(_category);
    }

    private void ShowCategory(string category)
    {
        _category = category;
        bool searching = _query != null;
        bool any = false;
        foreach (PresetCard card in _cards.Values)
        {
            card.IsVisible = searching
                ? global::SparkyEdit.Helpers.PanelSearch.Matches(_query, card.Preset.Name, card.Preset.Category)
                : category == AllTab || string.Equals(card.Preset.Category, category, StringComparison.OrdinalIgnoreCase);
            any |= card.IsVisible;
        }

        _noMatch.IsVisible = searching && !any;
        if (searching && !any)
            _noMatch.Text = global::SparkyEdit.Helpers.PanelSearch.NoMatchText(_query);

        foreach (KeyValuePair<string, CategoryTab> pair in _tabs)
            pair.Value.IsActive = string.Equals(pair.Key, category, StringComparison.OrdinalIgnoreCase);

        _scroll.Offset = default;
    }

    private void Select(TextEffectPreset preset)
    {
        _selected = preset;
        foreach (KeyValuePair<string, PresetCard> pair in _cards)
            pair.Value.IsSelected = pair.Key == preset.Id;
        RefreshState();
        Focus();
    }

    /// <summary>
    /// Dragging a card onto a text clip of the timeline applies the preset there (the timeline is the drop target, see <see cref="TextEffectDrag"/> and
    /// <c>TimelinePanel.OnTextEffectDrop</c>). The panel itself never edits a clip.
    /// </summary>
    private async void OnCardDragStarted(TextEffectPreset preset, PresetCard card, PointerPressedEventArgs e)
    {
        Select(preset);
        TextEffectDrag.Begin(preset);
        try
        {
            await DragDrop.DoDragDropAsync(e, TextEffectDrag.CreateTransfer(), DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            NotificationPortal.Instance.Show(new Notification { Type = NotificationType.Error, Title = "Drag text effect", Content = ex.Message, DurationMs = 6000 });
        }
        finally
        {
            TextEffectDrag.End();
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

        if (_transitionsOnly && _selected.IsTransition)
            TransitionCommands.Instance.ApplyText(_selected); // a real transition, like a picture one: the selected clip's edges decide where it goes
        else
            EffectCommands.Instance.ApplyTextPreset(_selected);
        RefreshState();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Source is TextBox)
            return; // typing in a limit box: Enter must not apply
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

    /// <summary>Counts the selected text clips and updates the status line and the Apply button.</summary>
    private void RefreshState()
    {
        int selected = 0;
        int text = 0;
        string why = string.Empty;
        bool project = true;
        try
        {
            IReadOnlyList<Clip> clips = TimelineEditor.Clips.GetSelected();
            selected = clips.Count;
            text = clips.Count(EffectOperations.CanApplyTextPreset);
            why = EffectCommands.WhyNotApplicableText(clips);
        }
        catch (Exception)
        {
            project = false; // no timeline open
        }

        string line;
        IBrush color = ThemeColors.Neutral[10];
        if (_selected == null)
        {
            line = "No text effect selected.";
        }
        else if (!project)
        {
            line = "Open a project to use text effects.";
        }
        else if (why.Length > 0)
        {
            line = why;
            color = selected == 0 ? ThemeColors.Neutral[10] : ThemeColors.Warning[8];
        }
        else
        {
            line = text == 1 ? "1 text clip selected." : text + " text clips selected.";
            if (text < selected)
                line += " The rest are left alone.";
            color = ThemeColors.Neutral[12];
        }

        _status.Text = line;
        _status.Foreground = color;
        ToolTip.SetTip(_status, line);
        _canApply = project && _selected != null && why.Length == 0;
        _apply.IsEnabledLook = _canApply;
    }

    // ------------------------------------------------------------------ card

    private sealed class PresetCard : Border
    {
        private const double DragThreshold = 5;

        private readonly PresetPreview _preview;
        private bool _hovered;
        private bool _isSelected;
        private Point? _dragOrigin;
        private PointerPressedEventArgs? _dragTrigger;

        public event Action? Selected;
        public event Action? ApplyRequested;

        /// <summary>The pointer moved far enough with the button down: the host starts the drag (the event is the press that began it).</summary>
        public event Action<PointerPressedEventArgs>? DragStarted;

        public TextEffectPreset Preset { get; }

        public PresetCard(TextEffectPreset preset, bool asTransition)
        {
            Preset = preset;
            Margin = new Thickness(4);
            Padding = new Thickness(6);
            CornerRadius = new CornerRadius(6);
            BorderThickness = new Thickness(1);
            Cursor = new Cursor(StandardCursorType.Hand);

            _preview = new PresetPreview(preset) { HorizontalAlignment = HorizontalAlignment.Stretch };
            var name = new TextBlock
            {
                Text = asTransition ? preset.TransitionName : preset.Name,
                FontSize = 11,
                Margin = new Thickness(2, 6, 2, 0),
                Foreground = ThemeColors.Neutral[13],
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var stack = new StackPanel();
            stack.Children.Add(_preview);
            stack.Children.Add(name);
            Child = stack;

            string shown = asTransition ? preset.TransitionName : preset.Name;
            ToolTip.SetTip(this, preset.Description.Length > 0 ? shown + ": " + preset.Description : shown);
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
            Background = _isSelected ? ThemeColors.Neutral[4] : _hovered ? ThemeColors.Neutral[3] : ThemeColors.Neutral[2];
            BorderBrush = _isSelected ? ThemeColors.Primary[8] : Brushes.Transparent;
        }

        protected override void OnPointerEntered(PointerEventArgs e)
        {
            base.OnPointerEntered(e);
            _hovered = true;
            _preview.Scrubbing = true;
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
                _preview.ScrubTo(e.GetPosition(_preview).X / Math.Max(1.0, _preview.Bounds.Width));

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
    }

    // ------------------------------------------------------------------ preview

    /// <summary>
    /// The preset on a sample word. A style shows its look; an animation is played from its own keys (the very keys applying it would write, see <see cref="MotionTrack.Build"/>) on a
    /// <see cref="Seconds"/> second clip: still at second <see cref="RestSeconds"/>, and the pointer scrubs the whole clip while it is over the card.
    /// </summary>
    private sealed class PresetPreview : Control
    {
        private const double FallbackWidth = 124;
        private const double AspectRatio = 16.0 / 9.0;
        private const double Seconds = 3.0;
        private const double RestSeconds = 1.2;
        private const double Fps = 30.0;
        private const double ReferenceSize = 96.0; // a text clip's default size: outline widths are measured against it
        private const string PlainSample = "Sample";
        private const string WordsSample = "Go big now";
        private const string SpokenSample = "Say it loud";
        private const double SpokenFirst = 0.2, SpokenEach = 0.8; // the sample's three words are "said" one after the other, from 0.2 s on, 0.8 s each
        private readonly string SampleWord;

        /// <summary>A letter reveal on a card plays this many times slower than on a real clip (the sample word is short, so its reveal would only fill the first fifth of the card the pointer scrubs): the card is easier to scrub, the preset itself is unchanged.</summary>
        private const int LetterPreviewStretch = 3;

        private static readonly IBrush Backdrop = new SolidColorBrush(Color.Parse("#5C6370"));
        private static readonly IBrush Mark = new SolidColorBrush(Color.FromArgb(190, 255, 255, 255));
        private static readonly IBrush LabelBack = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0));

        private readonly TextEffectPreset _preset;
        private readonly Dictionary<(string Effect, string Param), KeyframeTrack> _tracks = [];
        private readonly Typeface _typeface;
        private readonly double _fontSize;
        private bool _scrubbing;
        private double _restSeconds = RestSeconds;
        private double _progress = RestSeconds / Seconds;

        public PresetPreview(TextEffectPreset preset)
        {
            _preset = preset;
            SampleWord = preset.IsWordSync ? SpokenSample : preset.Letters is { } words && LetterMotion.IsWordOrder(words.Order) ? WordsSample : PlainSample;
            ClipToBounds = true;
            IsHitTestVisible = false;

            // The look only decides how the sample is drawn; a pure animation is drawn plain white
            TextLook? look = preset.Look;
            string family = string.Empty;
            if (look?.Fonts != null)
            {
                foreach (string name in look.Fonts)
                {
                    if (TextFonts.IndexOf(name) >= 0)
                    {
                        family = name;
                        break;
                    }
                }
            }
            _typeface = new Typeface(family.Length > 0 ? new FontFamily(family) : FontFamily.Default,
                look?.Italic == true ? FontStyle.Italic : FontStyle.Normal,
                look?.Bold == false ? FontWeight.Normal : FontWeight.Bold);
            _fontSize = preset.IsWordSync ? 20 : preset.IsAnimation ? 22 : look?.Size is { } size ? Math.Clamp(size * 0.34, 18, 30) : 26;

            foreach (MotionTrack track in preset.Motion)
            {
                var keys = new List<Keyframe>();
                foreach (MotionKey key in track.Build(Seconds, preset.IsLetters ? SampleWord.Length * LetterPreviewStretch : SampleWord.Length))
                    keys.Add(new Keyframe((int)Math.Round(key.Seconds * Fps), key.Value, key.Out, key.Curve));
                keys.Sort(static (a, b) => a.Frame.CompareTo(b.Frame));
                if (keys.Count > 0)
                    _tracks[(track.EffectId, track.Param)] = new KeyframeTrack(keys);
            }

            // A letter animation at rest would show either nothing or the finished text: rest where about 60% of the letters are through, so the card shows what it does
            if (preset.IsLetters && _tracks.TryGetValue((TextEffectIds.Text, TextEffectIds.LetterProgress), out KeyframeTrack? reveal))
            {
                for (int frame = 0; frame <= (int)(Seconds * Fps); frame++)
                {
                    double v = reveal.Evaluate(frame).X;
                    if (v >= 45 && v <= 75)
                    {
                        _restSeconds = frame / Fps;
                        break;
                    }
                }
                _progress = _restSeconds / Seconds;
            }
        }

        /// <summary>As wide as the card allows, as high as 16:9 needs: a wider card gets a bigger preview.</summary>
        protected override Size MeasureOverride(Size availableSize)
        {
            double width = double.IsFinite(availableSize.Width) ? availableSize.Width : FallbackWidth;
            return new Size(width, width / AspectRatio);
        }

        private static int[] WordIds(string text)
        {
            var ids = new int[text.Length];
            int word = -1;
            bool inWord = false;
            for (int i = 0; i < text.Length; i++)
            {
                bool space = char.IsWhiteSpace(text[i]);
                if (!space && !inWord)
                    word++;
                inWord = !space;
                ids[i] = Math.Max(0, word);
            }
            return ids;
        }

        public bool Scrubbing
        {
            get => _scrubbing;
            set
            {
                if (_scrubbing == value)
                    return;
                _scrubbing = value;
                if (!value)
                    _progress = _restSeconds / Seconds;
                InvalidateVisual();
            }
        }

        public void ScrubTo(double progress)
        {
            _progress = Math.Clamp(double.IsFinite(progress) ? progress : 0.0, 0.0, 1.0);
            InvalidateVisual();
        }

        private ParamValue ValueAt(string effect, string param, ParamValue fallback) =>
            _tracks.TryGetValue((effect, param), out KeyframeTrack? track) ? track.Evaluate((int)Math.Round(_progress * Seconds * Fps)) : fallback;

        /// <summary>One piece of text with the preset's shadow and outline under the fill.</summary>
        private void DrawLetters(DrawingContext context, FormattedText text, Point origin, TextLook? look)
        {
            Geometry? outline = text.BuildGeometry(origin);

            // 3D text: the card cannot show the real solid, so it stacks copies of the letters toward the lower right (the renderer draws the true geometry)
            if (look?.ExtrudeDepth is > 0 && outline != null)
            {
                double reach = Math.Clamp(look.ExtrudeDepth.Value * _fontSize / ReferenceSize * 0.8, 2.0, 12.0);
                var side = new SolidColorBrush(Color.FromUInt32(look.ExtrudeColor ?? 0xFF3C4468));
                const int steps = 10;
                for (int k = steps; k >= 1; k--)
                {
                    double d = reach * k / steps;
                    using (context.PushTransform(Matrix.CreateTranslation(d * 0.8, d * 0.6)))
                        context.DrawGeometry(side, null, outline);
                }
            }

            if (look?.Shadow == true && outline != null)
            {
                using (context.PushTransform(Matrix.CreateTranslation(1.5, 2.0)))
                    context.DrawGeometry(new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)), null, outline);
            }

            double width = look?.OutlineWidth ?? 0;
            if (width > 0 && outline != null)
            {
                var pen = new Pen(new SolidColorBrush(Color.FromUInt32(look?.OutlineColor ?? 0xFF000000)), Math.Max(1.0, width * 2.0 * _fontSize / ReferenceSize), lineJoin: PenLineJoin.Round);
                context.DrawGeometry(null, pen, outline);
            }
            context.DrawText(text, origin);
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            var bounds = new Rect(Bounds.Size);
            context.DrawRectangle(Backdrop, null, bounds, 4, 4);

            TextLook? look = _preset.Look;
            uint fillArgb = look?.Color ?? 0xFFFFFFFF;
            IBrush fill = new SolidColorBrush(Color.FromUInt32(fillArgb));
            ParamValue animated = ValueAt("text", "color", default);
            if (_tracks.ContainsKey(("text", "color")))
                fill = new SolidColorBrush(Color.FromUInt32(TextStyling.ToSrgb(animated)));

            double opacity = ValueAt("opacity", "opacity", new ParamValue(100)).X;
            ParamValue position = ValueAt("transform", "position", default);
            ParamValue scale = ValueAt("transform", "scale", new ParamValue(100, 100, 100));
            ParamValue rotation = ValueAt("transform", "rotation", default);

            // Turning about X / Y (3D presets) is shown as foreshortening: a card is flat, but a turntable still visibly turns. A look that tilts the text starts from its tilt.
            double tiltX = _tracks.ContainsKey(("transform", "rotation")) ? rotation.X : look?.TiltX ?? 0.0;
            double tiltY = _tracks.ContainsKey(("transform", "rotation")) ? rotation.Y : look?.TiltY ?? 0.0;
            double squeezeX = Math.Max(0.04, Math.Abs(Math.Cos(tiltY * Math.PI / 180.0)));
            double squeezeY = Math.Max(0.04, Math.Abs(Math.Cos(tiltX * Math.PI / 180.0)));

            double cx = bounds.Width / 2, cy = bounds.Height / 2;
            double fit = bounds.Width > 0 ? bounds.Width / FallbackWidth : 1.0;
            Matrix matrix = Matrix.CreateTranslation(-cx, -cy)
                * Matrix.CreateScale((scale.X / 100.0) * squeezeX * fit, (scale.Y / 100.0) * squeezeY * fit)
                * Matrix.CreateRotation(rotation.Z * Math.PI / 180.0)
                * Matrix.CreateTranslation(cx + (position.X / 100.0 * bounds.Width), cy + (position.Y / 100.0 * bounds.Height));

            using (context.PushClip(bounds))
            using (context.PushOpacity(Math.Clamp(opacity, 0, 100) / 100.0))
            using (context.PushTransform(matrix))
            {
                if (_preset.Letters is not null || _preset.Words is not null)
                {
                    LetterMotion.State[] states;
                    int[]? tinted = null; // the word each letter belongs to, when Word Sync gives some of them the highlight colour
                    IBrush highlight = fill;
                    int firstTinted = 0, lastTinted = -1;
                    if (_preset.Letters is { } setup)
                    {
                        // Letter by letter, with the very motion the renderer gives the letters (LetterMotion)
                        double reveal = ValueAt(TextEffectIds.Text, TextEffectIds.LetterProgress, new ParamValue(100)).X / 100.0;
                        states = LetterMotion.Compute(LetterAnimation.Create(setup.Mode, reveal, setup.Order, setup.Overlap), SampleWord.Length, (float)_fontSize, (float)(_fontSize * 0.9), LetterMotion.IsWordOrder(setup.Order) ? WordIds(SampleWord) : null);
                    }
                    else
                    {
                        // Word Sync: the sample's words are "said" one after the other, and the letters do what the renderer makes them do for the word being said (LetterMotion.ComputeWords)
                        WordSetup words = _preset.Words!;
                        double now = _progress * Seconds;
                        int wordCount = WordIds(SampleWord)[^1] + 1;
                        int current = -1;
                        for (int w = 0; w < wordCount; w++)
                        {
                            if (now >= SpokenFirst + (w * SpokenEach))
                                current = w;
                        }
                        double age = current < 0 ? 1.0 : Math.Clamp((now - (SpokenFirst + (current * SpokenEach))) / SpokenEach, 0.0, 1.0);
                        WordSyncState sync = WordSyncState.Create(words.Mode, current, age, words.Color, words.Strength);
                        tinted = WordIds(SampleWord);
                        states = LetterMotion.ComputeWords(sync, SampleWord.Length, (float)(_fontSize * 0.9), tinted);
                        if (sync.IsOn && sync.Tints && current >= 0)
                        {
                            highlight = new SolidColorBrush(Color.FromUInt32(words.Color));
                            firstTinted = words.Mode == WordSyncMode.Karaoke ? 0 : current;
                            lastTinted = current;
                        }
                    }
                    var letters = new FormattedText[SampleWord.Length];
                    double total = 0;
                    for (int i = 0; i < letters.Length; i++)
                    {
                        bool lit = tinted != null && tinted[i] >= firstTinted && tinted[i] <= lastTinted && !char.IsWhiteSpace(SampleWord[i]);
                        letters[i] = new FormattedText(SampleWord[i].ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _typeface, _fontSize, lit ? highlight : fill);
                        total += letters[i].WidthIncludingTrailingWhitespace;
                    }

                    double x = cx - (total / 2);
                    for (int i = 0; i < letters.Length; i++)
                    {
                        FormattedText letter = letters[i];
                        LetterMotion.State f = states[i];
                        var at = new Point(x, cy - (letter.Height / 2));
                        x += letter.WidthIncludingTrailingWhitespace;
                        if (f.Alpha <= 0.002f)
                            continue;

                        double mx = at.X + (letter.Width / 2), my = at.Y + (letter.Height / 2);
                        Matrix own = Matrix.CreateTranslation(-mx, -my) * Matrix.CreateScale(f.Sx, f.Sy) * Matrix.CreateTranslation(mx + f.Dx, my + f.Dy);
                        using (context.PushOpacity(f.Alpha))
                        using (context.PushTransform(own))
                            DrawLetters(context, letter, at, look);
                    }
                }
                else
                {
                    var sample = new FormattedText(SampleWord, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _typeface, _fontSize, fill);
                    DrawLetters(context, sample, new Point(cx - (sample.Width / 2), cy - (sample.Height / 2)), look);
                }
            }

            if ((_preset.IsAnimation || _preset.IsWordSync) && _scrubbing)
            {
                var label = new FormattedText((_progress * Seconds).ToString("0.0", CultureInfo.InvariantCulture) + " s", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 9, Mark);
                context.DrawRectangle(LabelBack, null, new Rect(4, 4, label.Width + 8, label.Height + 2), 3, 3);
                context.DrawText(label, new Point(8, 5));
                double x = _progress * bounds.Width;
                context.DrawLine(new Pen(Mark, 1), new Point(x, bounds.Height - 6), new Point(x, bounds.Height));
            }
        }
    }

    // ------------------------------------------------------------------ tab and button (same look as the Effects panel)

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

    /// <summary>
    /// Wraps its (visible) children in rows like a WrapPanel, sharing the full width across columns
    /// so no empty gap is left along the right edge (matching EffectsPanelControl.FillWrapPanel).
    /// </summary>
    private sealed class FillWrapPanel : Panel
    {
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
}
