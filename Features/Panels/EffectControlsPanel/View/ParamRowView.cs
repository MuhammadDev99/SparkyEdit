namespace SparkyEdit.EffectControlsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.Helpers;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>What the rows and sections ask the panel to do. The panel turns it into commands.</summary>
internal interface IParamEditor
{
    void Commit(EffectRef fx, string key, ParamValue value, Components mask);

    /// <summary>Several parameters of one effect as ONE undo step.</summary>
    void CommitMany(EffectRef fx, IReadOnlyList<(string Key, ParamValue Value, Components Mask)> values, string label);

    // A drag: nothing is written until EndScrub(true)
    void BeginScrub(EffectRef fx, string key);
    void Scrub(ParamValue value, Components mask);
    void EndScrub(bool commit);

    // Ctrl + drag on Position: the clips move apart by their track height (Ctrl + Shift: by the size of the elements). Editors without several clips (a shared transform) never spread
    bool CanSpread(EffectRef fx) => false;
    void ScrubSpread(int component, double shared, double step, double? sizeGap = null) { }

    void ResetParam(EffectRef fx, string key);
    void ResetEffect(EffectRef fx);

    /// <summary>Delete the keys (active and dormant) of one parameter, or of the whole effect when key is null. The value shown now stays.</summary>
    void ClearKeyframes(EffectRef fx, string? key);
    void SetSectionEnabled(EffectRef fx, bool enabled);

    /// <summary>Takes an effect of the Effects panel off the selected clips (the trash button of its section). One undo step.</summary>
    void RemoveEffect(EffectRef fx);

    /// <summary>Moves an effect of the Effects panel up (delta &lt; 0: drawn sooner) or down (delta &gt; 0: drawn later) among the effects of the selected clips. One undo step.</summary>
    void MoveEffect(EffectRef fx, int delta);

    /// <summary>The row the keyboard shortcuts act on (last hovered or pressed).</summary>
    void SetActive(EffectRef fx, string key);

    // Keyframes (all at the playhead)
    void SetAnimated(EffectRef fx, string key, bool animated);
    void ToggleKeyframe(EffectRef fx, string key);
    void GoToKeyframe(EffectRef fx, string key, bool forward);
}

/// <summary>
/// One parameter. Top line: [stopwatch] [label] ...... [graph] [prev] [key] [next] [reset]. Single-value editors (number, switch, choice) sit
/// on that same line; vectors get their own full-width line below so X / Y / Z are never squeezed. The graph button opens a value-graph
/// track under the parameter: here only an empty strip with the curves' legend (the lane canvas to the right draws the graph in it).
/// </summary>
internal sealed class ParamRowView : Grid
{
    private readonly ParamDef _def;
    private readonly EffectRef _fx;
    private readonly IParamEditor _editor;

    private readonly TextBlock _label;
    private readonly ResetIconButton _reset;
    private readonly StopwatchButton _stopwatch;
    private readonly KeyNavButton _prev;
    private readonly KeyNavButton _next;
    private readonly KeyframeDiamondButton _diamond;
    private readonly GraphToggleButton? _graph;
    private readonly Border _graphTrack;
    private readonly Border _hover;

    private ScrubNumberField? _number;
    private VectorField? _vector;
    private CheckStateButton? _toggle;
    private Border? _choice;
    private Popup? _choicePopup;
    private TextBlock? _choiceText;
    private ColorField? _color;

    private bool _updating;
    private bool _allAnimated; // every clip that takes part has keyframing on (the stopwatch then switches off, otherwise on)
    private ParamValue _value;

    // Graph track resize drag (grip along the bottom edge of the track)
    private bool _resizing;
    private double _resizeStartY;
    private double _resizeStartHeight;
    private Border? _grip;

    /// <summary>Height of the first line (where the keyframe lane of this row sits).</summary>
    public const double LineHeight = 26;

    /// <summary>Default height of the speed track when it is open (labels, progress curve, speed profile). The user can drag it taller / shorter.</summary>
    public const double GraphHeight = EffectControlsContext.DefaultGraphHeight;

    /// <summary>The strip the lane canvas draws the speed track into (to the right of it). Empty and collapsed while the track is closed.</summary>
    public Control GraphTrack => _graphTrack;

    /// <summary>The graph track is open (only parameters that can be interpolated have one).</summary>
    public bool IsGraphExpanded => _def.IsInterpolable && _def.Animatable && EffectControlsContext.Instance.IsGraphExpanded(_fx, _def.Key);

    /// <summary>Follows <see cref="EffectControlsContext.ExpandedGraphs"/>: shows / hides the track and lights the button.</summary>
    public void ApplyGraph()
    {
        bool open = IsGraphExpanded;
        _graphTrack.IsVisible = open;
        if (!_resizing)
            _graphTrack.Height = EffectControlsContext.Instance.GetGraphHeight(_fx, _def.Key);
        if (_graph != null)
            _graph.IsExpanded = open;
    }

    public ParamDef Def => _def;

    public EffectRef Fx => _fx;

    private readonly Border _accent;
    private bool _isActive;
    private bool _isHovered;

    /// <summary>
    /// The shortcut target (the row last hovered or pressed): stays marked until another row takes over, so it is clear what S / K / J / L
    /// act on even while the pointer is elsewhere. Drawn as an accent bar on the left plus a tinted plate behind the whole row.
    /// </summary>
    public bool IsActiveParam
    {
        get => _isActive;
        set
        {
            if (_isActive == value)
                return;
            _isActive = value;
            UpdatePlate();
        }
    }

    /// <summary>
    /// The pointer is on this row. Set by the panel from the pointer position (not from enter / exit events of this control): a row's
    /// empty areas and the gap between two rows receive no pointer events, which used to leave the highlight on the previous row.
    /// </summary>
    public bool IsHovered
    {
        get => _isHovered;
        set
        {
            if (_isHovered == value)
                return;
            _isHovered = value;
            UpdatePlate();
        }
    }

    // Paint only (no layout change), so calling it from layout callbacks is safe
    private void UpdatePlate()
    {
        _accent.Background = _isActive ? ThemeColors.Primary[8] : Brushes.Transparent;
        _hover.Background = _isActive
            ? new SolidColorBrush(ThemeColors.Primary[8].Color, _isHovered ? 0.22 : 0.14)
            : _isHovered ? ThemeColors.Neutral[3] : Brushes.Transparent;
    }

    /// <summary>Scale only: while on, an edit of any component is written to all three.</summary>
    public bool UniformLock { get; set; }

    private Components _shown = Components.All;

    public ParamRowView(EffectRef fx, ParamDef def, IParamEditor editor)
    {
        _fx = fx;
        _def = def;
        _editor = editor;

        bool vector = def.Kind is ParamKind.Vector2 or ParamKind.Vector3 or ParamKind.Color; // a colour is a row of four fields (R G B A) like a vector
        bool animatable = def.Animatable;
        bool graphable = animatable && def.IsInterpolable;

        // Rows: the first line, (vectors: the X / Y / Z line,) and last the graph track (collapsed unless opened)
        int graphRow = vector ? 2 : 1;
        int rowCount = graphRow + 1;

        Margin = new Thickness(0, 1);
        MinHeight = LineHeight;
        Background = Brushes.Transparent; // the whole row (empty parts too) is part of the hit area
        ColumnDefinitions = new ColumnDefinitions("22,84,*,Auto,Auto,Auto,Auto,Auto");
        RowDefinitions = vector ? new RowDefinitions("Auto,Auto,Auto") : new RowDefinitions("Auto,Auto");

        // Row hover plate behind everything
        _hover = new Border { CornerRadius = new CornerRadius(4), Background = Brushes.Transparent, IsHitTestVisible = false };
        SetColumnSpan(_hover, 8);
        SetRowSpan(_hover, rowCount);
        Children.Add(_hover);

        _accent = new Border
        {
            Width = 3,
            CornerRadius = new CornerRadius(1.5),
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(-5, 2, 0, 2),
            IsHitTestVisible = false,
        };
        SetColumnSpan(_accent, 8);
        SetRowSpan(_accent, rowCount);
        Children.Add(_accent);

        // Hover -> active is decided by the panel from the pointer position; a press anywhere in the row (any child) also takes the active mark
        AddHandler(PointerPressedEvent, (_, _) => _editor.SetActive(_fx, _def.Key), Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);

        _stopwatch = new StopwatchButton(def.Label) { IsVisible = animatable };
        _stopwatch.Click += () => _editor.SetAnimated(_fx, _def.Key, !_allAnimated); // some clips animated, some not: the first click switches ALL on
        SetColumn(_stopwatch, 0);
        Children.Add(_stopwatch);

        _label = new TextBlock
        {
            Text = def.Label,
            FontSize = 11,
            Foreground = ThemeColors.Neutral[12],
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(4, 0, 6, 0),
        };
        SetColumn(_label, 1);
        if (vector)
            SetColumnSpan(_label, 2); // no editor on this line: the label may run on
        Children.Add(_label);

        // Value graph: the toggle sits before the key buttons; the track itself is the last grid row
        if (graphable)
        {
            _graph = new GraphToggleButton(def.Label);
            _graph.Click += () => EffectControlsContext.Instance.SetGraphExpanded(_fx, _def.Key, !EffectControlsContext.Instance.IsGraphExpanded(_fx, _def.Key));
            SetColumn(_graph, 3);
            Children.Add(_graph);
        }

        _prev = new KeyNavButton(forward: false) { IsVisible = animatable };
        _prev.Click += () => _editor.GoToKeyframe(_fx, _def.Key, forward: false);
        SetColumn(_prev, 4);
        Children.Add(_prev);

        _diamond = new KeyframeDiamondButton(def.Label) { IsVisible = animatable };
        _diamond.Click += () => _editor.ToggleKeyframe(_fx, _def.Key);
        SetColumn(_diamond, 5);
        Children.Add(_diamond);

        _next = new KeyNavButton(forward: true) { IsVisible = animatable };
        _next.Click += () => _editor.GoToKeyframe(_fx, _def.Key, forward: true);
        SetColumn(_next, 6);
        Children.Add(_next);

        _reset = new ResetIconButton(
            "Reset " + def.Label + " to its default (hold Shift to delete its keyframes)",
            "Delete the keyframes of " + def.Label + " (the current value stays)"
        );
        _reset.Click += () =>
        {
            if (_reset.DeleteMode)
                _editor.ClearKeyframes(_fx, _def.Key);
            else
                _editor.ResetParam(_fx, _def.Key);
        };
        SetColumn(_reset, 7);
        Children.Add(_reset);

        // The speed track: a short caption on this side; the lane canvas draws the speed curves on the right, level with it
        var legend = new StackPanel { Spacing = 2, Margin = new Thickness(26, 6, 0, 0), VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false };
        legend.Children.Add(new TextBlock { Text = "Speed", FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[11] });
        legend.Children.Add(new TextBlock { Text = "Drag the handles to shape each segment", FontSize = 9.5, Foreground = ThemeColors.Neutral[9], TextWrapping = TextWrapping.Wrap });
        // Grip along the bottom edge: drag down = taller, up = shorter (like the track resize in the timeline). Double-click = back to the default.
        _grip = new Border
        {
            Height = 7,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.SizeNorthSouth),
            Focusable = true,
        };
        ToolTip.SetTip(_grip, "Drag to resize the graph (double-click to reset)");
        _grip.PointerEntered += (_, _) => UpdateGrip(hot: true);
        _grip.PointerExited += (_, _) => UpdateGrip(hot: _resizing);
        _grip.PointerPressed += OnGripPressed;
        _grip.PointerMoved += OnGripMoved;
        _grip.PointerReleased += OnGripReleased;
        _grip.PointerCaptureLost += OnGripCaptureLost;
        _grip.KeyDown += OnGripKeyDown;

        var trackBody = new Grid();
        trackBody.Children.Add(legend);
        trackBody.Children.Add(_grip);

        _graphTrack = new Border
        {
            Height = EffectControlsContext.Instance.GetGraphHeight(fx, def.Key),
            IsVisible = false,
            Background = Brushes.Transparent,
            Child = trackBody,
        };
        SetRow(_graphTrack, graphRow);
        SetColumn(_graphTrack, 0);
        SetColumnSpan(_graphTrack, 8);
        Children.Add(_graphTrack);

        Control body = CreateEditor();
        if (vector)
        {
            body.Margin = new Thickness(22, 1, 2, 3);
            SetRow(body, 1);
            SetColumn(body, 0);
            SetColumnSpan(body, 8);
        }
        else
        {
            body.Margin = new Thickness(0, 0, 6, 0);
            body.HorizontalAlignment = def.Kind == ParamKind.Bool ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
            SetColumn(body, 2);
        }
        Children.Add(body);
    }

    // ---- graph track resize ----

    private void UpdateGrip(bool hot)
    {
        if (_grip != null)
            _grip.Background = hot ? new SolidColorBrush(ThemeColors.Primary[8].Color, 0.35) : Brushes.Transparent;
    }

    private double? PointerY(PointerEventArgs e) =>
        TopLevel.GetTopLevel(this) is { } top ? e.GetPosition(top).Y : null;

    private void OnGripPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_grip == null || !e.GetCurrentPoint(_grip).Properties.IsLeftButtonPressed)
            return;

        if (e.ClickCount >= 2)
        {
            _graphTrack.Height = EffectControlsContext.Instance.SetGraphHeight(_fx, _def.Key, EffectControlsContext.DefaultGraphHeight);
            e.Handled = true;
            return;
        }

        if (PointerY(e) is not { } y)
            return;

        _resizing = true;
        _resizeStartY = y;
        _resizeStartHeight = _graphTrack.Height;
        e.Pointer.Capture(_grip);
        _grip.Focus();
        UpdateGrip(hot: true);
        e.Handled = true;
    }

    private void OnGripMoved(object? sender, PointerEventArgs e)
    {
        if (!_resizing || PointerY(e) is not { } y)
            return;

        _graphTrack.Height = EffectControlsContext.Instance.SetGraphHeight(_fx, _def.Key, _resizeStartHeight + (y - _resizeStartY));
        e.Handled = true;
    }

    private void OnGripReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_resizing)
            return;
        _resizing = false;
        e.Pointer.Capture(null);
        UpdateGrip(hot: _grip?.IsPointerOver == true);
        e.Handled = true;
    }

    // Capture lost without a release (focus change, window deactivated): just end the drag, the height stays where it is
    private void OnGripCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _resizing = false;
        UpdateGrip(hot: false);
    }

    // Escape during the drag: back to the height it had when the drag started
    private void OnGripKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_resizing || e.Key != Key.Escape)
            return;
        _graphTrack.Height = EffectControlsContext.Instance.SetGraphHeight(_fx, _def.Key, _resizeStartHeight);
        _resizing = false;
        UpdateGrip(hot: false);
        e.Handled = true;
    }

    /// <summary>The number fields of this row in tab order.</summary>
    public IEnumerable<ScrubNumberField> Fields
    {
        get
        {
            if (_number != null)
                yield return _number;
            if (_vector != null)
            {
                foreach (ScrubNumberField f in _vector.Fields)
                    yield return f;
            }
            if (_color != null)
            {
                foreach (ScrubNumberField f in _color.Fields)
                    yield return f;
            }
        }
    }

    public void AbortScrub()
    {
        _number?.AbortScrub();
        _vector?.AbortScrub();
        _color?.AbortScrub();
    }

    private Control CreateEditor()
    {
        switch (_def.Kind)
        {
            case ParamKind.Number:
                _number = new ScrubNumberField(_def);
                _number.ScrubStarted += () => _editor.BeginScrub(_fx, _def.Key);
                _number.Scrubbed += v => _editor.Scrub(new ParamValue(v), Components.X);
                _number.ScrubEnded += commit => _editor.EndScrub(commit);
                _number.Committed += v => _editor.Commit(_fx, _def.Key, new ParamValue(v), Components.X);
                return _number;

            case ParamKind.Vector2:
            case ParamKind.Vector3:
                _vector = new VectorField(_def);
                _vector.ScrubStarted += () => _editor.BeginScrub(_fx, _def.Key);
                _vector.Scrubbed += (index, v) =>
                {
                    (ParamValue value, Components mask) = MakeEdit(index, v);
                    _editor.Scrub(value, mask);
                };
                _vector.ScrubEnded += commit => _editor.EndScrub(commit);
                if (_def.Key == "position")
                {
                    _vector.CanSpread = () => _editor.CanSpread(_fx);
                    _vector.SpreadDragged += (index, shared, step, size) => _editor.ScrubSpread(index, shared, step, size);
                }
                _vector.Committed += (index, v) =>
                {
                    (ParamValue value, Components mask) = MakeEdit(index, v);
                    _editor.Commit(_fx, _def.Key, value, mask);
                };
                return _vector;

            case ParamKind.Bool:
                _toggle = new CheckStateButton { HorizontalAlignment = HorizontalAlignment.Left };
                _toggle.StateChanged += state =>
                {
                    if (!_updating)
                        _editor.Commit(_fx, _def.Key, ParamValue.Of(state == ToggleState.On), Components.X);
                };
                return _toggle;

            case ParamKind.Choice:
                _choiceText = new TextBlock
                {
                    FontSize = 11,
                    Foreground = ThemeColors.Neutral[13],
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0),
                };
                _choice = new Border
                {
                    Height = 22,
                    CornerRadius = new CornerRadius(3),
                    Background = ThemeColors.Neutral[3],
                    BorderBrush = ThemeColors.Neutral[5],
                    BorderThickness = new Thickness(1),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = _choiceText,
                };
                _choicePopup = new Popup
                {
                    PlacementTarget = _choice,
                    Placement = PlacementMode.BottomEdgeAlignedLeft,
                    IsLightDismissEnabled = true,
                    WindowManagerAddShadowHint = false,
                };
                // Every choice list is one dropdown: a click opens it (the font list is the same dropdown, drawn in the fonts)
                _choice.PointerPressed += (_, e) =>
                {
                    if (!_choice.IsEffectivelyEnabled || !e.GetCurrentPoint(_choice).Properties.IsLeftButtonPressed)
                        return;
                    e.Handled = true;
                    if (_choicePopup.IsOpen)
                        _choicePopup.IsOpen = false;
                    else
                        OpenChoicePicker();
                };
                // Shift + wheel steps through the choices without opening the dropdown (wheel down = next)
                _choice.PointerWheelChanged += (_, e) =>
                {
                    if (!e.KeyModifiers.HasFlag(KeyModifiers.Shift) || !_choice.IsEffectivelyEnabled)
                        return;
                    e.Handled = true; // never scroll the panel under a shift-wheel over a dropdown
                    if (_choicePopup.IsOpen)
                        return;
                    double delta = Math.Abs(e.Delta.Y) > 0 ? e.Delta.Y : e.Delta.X; // Windows may report a shift-wheel as horizontal
                    if (delta == 0)
                        return;
                    int count = Math.Max(1, _def.Choices?.Count ?? 1);
                    int current = Math.Clamp((int)Math.Round(_value.X), 0, count - 1);
                    int next = Math.Clamp(current + (delta < 0 ? 1 : -1), 0, count - 1);
                    if (next != current)
                        _editor.Commit(_fx, _def.Key, new ParamValue(next), Components.X);
                };
                return new Grid { Children = { _choice, _choicePopup } };

            default: // Color: swatch + R / G / B / A
                _color = new ColorField();
                _color.ScrubStarted += () => _editor.BeginScrub(_fx, _def.Key);
                _color.Scrubbed += (index, v) => _editor.Scrub(default(ParamValue).WithComponent(index, v), ComponentsInfo.FromIndex(index));
                _color.ScrubEnded += commit => _editor.EndScrub(commit);
                _color.Committed += (index, v) => _editor.Commit(_fx, _def.Key, default(ParamValue).WithComponent(index, v), ComponentsInfo.FromIndex(index));
                _color.SwatchClicked += OpenColorPicker;
                return _color;
        }
    }

    private bool _pickerScrubbing;

    /// <summary>The colour selector window. Dragging / typing previews through one scrub (nothing is written until the pick is final), so a pick is one undo step.</summary>
    private void OpenColorPicker()
    {
        byte Ch(double linear) => (byte)Math.Round(ColorField.ToSrgb(linear) * 255.0);
        _pickerScrubbing = false;
        ColorPickerWindow.Show(TopLevel.GetTopLevel(this) as Window, _def.Label, Ch(_value.X), Ch(_value.Y), Ch(_value.Z), (r, g, b, final) =>
        {
            ParamValue linear = new(ColorField.ToLinear(r), ColorField.ToLinear(g), ColorField.ToLinear(b), _value.W);
            const Components rgb = Components.X | Components.Y | Components.Z;
            if (!_pickerScrubbing)
            {
                _editor.BeginScrub(_fx, _def.Key);
                _pickerScrubbing = true;
            }
            _editor.Scrub(linear, rgb);
            if (final)
            {
                _editor.EndScrub(true);
                _pickerScrubbing = false;
            }
        });
    }

    /// <summary>The Font parameter of a text: its entries are font family names, so they can be drawn in those fonts.</summary>
    private bool IsFontChoice => _def.Key == "font";

    private static FontFamily SafeFamily(string? name)
    {
        try
        {
            return string.IsNullOrWhiteSpace(name) ? FontFamily.Default : new FontFamily(name);
        }
        catch (ArgumentException)
        {
            return FontFamily.Default;
        }
    }

    /// <summary>A choice list longer than this (and the fonts) gets a search box in its dropdown.</summary>
    private const int LongChoiceCount = 8;

    /// <summary>The dropdown of a choice parameter: click to choose (a long list and the fonts also get a search box). The choice is committed like any other edit (a hold key while animated).</summary>
    private void OpenChoicePicker()
    {
        if (_choicePopup == null || _choice == null || _def.Choices is not { } choices)
            return;

        var shown = new List<int>(choices.Count); // the choice index of every row of the list
        bool filling = false;

        bool searchable = IsFontChoice || choices.Count > LongChoiceCount;
        var search = searchable ? new TextBox { Watermark = "Search", FontSize = 11, MinHeight = 24, Margin = new Thickness(4) } : null;
        var list = new ListBox { MaxHeight = IsFontChoice ? 340 : 260, FontSize = 11, Background = Brushes.Transparent };

        // The font list shows every name in its own letters, so the look of a font can be judged before choosing it
        if (IsFontChoice)
        {
            list.ItemTemplate = new FuncDataTemplate<string>((name, _) => new TextBlock
            {
                Text = name,
                FontSize = 15,
                FontFamily = SafeFamily(name),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(2, 1),
            });
        }

        void Fill()
        {
            filling = true;
            string filter = search?.Text?.Trim() ?? string.Empty;
            shown.Clear();
            var names = new List<string>();
            int current = (int)Math.Round(_value.X);
            int selected = -1;
            for (int i = 0; i < choices.Count; i++)
            {
                if (filter.Length > 0 && choices[i].IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                if (i == current)
                    selected = names.Count;
                shown.Add(i);
                names.Add(choices[i]);
            }
            list.ItemsSource = names;
            list.SelectedIndex = selected;
            if (selected >= 0)
                list.ScrollIntoView(selected);
            filling = false;
        }

        list.SelectionChanged += (_, _) =>
        {
            if (filling || list.SelectedIndex < 0 || list.SelectedIndex >= shown.Count)
                return;
            _editor.Commit(_fx, _def.Key, new ParamValue(shown[list.SelectedIndex]), Components.X);
            _choicePopup.IsOpen = false;
        };
        if (search != null)
            search.TextChanged += (_, _) => Fill();

        var panel = new StackPanel { MinWidth = Math.Max(searchable ? 200 : 120, _choice.Bounds.Width) };
        if (search != null)
            panel.Children.Add(search);
        panel.Children.Add(list);
        _choicePopup.Child = new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Child = panel,
        };

        Fill();
        _choicePopup.IsOpen = true;
        Dispatcher.UIThread.Post(() => (search ?? (Control)list).Focus());
    }

    /// <summary>
    /// One edited component as (value, mask). Uniform scale keeps the current proportions: the edited axis becomes v and the
    /// others are multiplied by the same factor (X 150 / Y 100, then Y -> 200 gives X 300). Only when the edited axis is 0
    /// (no ratio to keep) do all three take the same number.
    /// </summary>
    private (ParamValue Value, Components Mask) MakeEdit(int index, double v)
    {
        if (UniformLock && _def.Key == "scale")
        {
            double old = _value[index];

            // A 2D element only shows X / Y: its (ignored) Z is left exactly as it is
            Components all = (_shown & Components.Z) != 0 ? Components.X | Components.Y | Components.Z : Components.X | Components.Y;
            double z = (_shown & Components.Z) != 0 ? 1.0 : 0.0;
            if (Math.Abs(old) < 1e-9)
                return (new ParamValue(v, v, v * z), all);

            double k = v / old;
            return (new ParamValue(_value.X * k, _value.Y * k, _value.Z * k * z).WithComponent(index, v), all);
        }

        return (default(ParamValue).WithComponent(index, v), ComponentsInfo.FromIndex(index));
    }

    public void Update(RowModel row)
    {
        _updating = true;
        try
        {
            IsVisible = row.Applies; // a parameter the selected clips do not have (corner pin points of the other kind) is hidden, not just disabled
            _value = row.Value;
            // The panel can give a row another label than the registry's (the Pose effect shows the bone's real name): the row view is built once, so the text is refreshed here
            if (row.Def.Label is { Length: > 0 } label && !string.Equals(_label.Text, label, StringComparison.Ordinal))
            {
                _label.Text = label;
                ToolTip.SetTip(_label, label); // a long bone name is trimmed in the narrow column: the tip shows all of it
            }
            bool readOnly = !row.IsEnabled;

            ToolTip.SetTip(_label, row.Linked != Components.None ? row.Def.Label + ": driven by a Link (the value shown is live)" : row.Def.Label);
            _label.Foreground = readOnly ? ThemeColors.Neutral[8] : row.Linked != Components.None ? ThemeColors.Success[9] : row.Animated ? ThemeColors.Primary[10] : ThemeColors.Neutral[12];
            // Reset sets a key with the default value while animated, otherwise it just resets the value. Shift = delete the keys.
            _reset.CanReset = row.IsOverridden && !readOnly;
            _reset.CanDelete = (row.Animated || row.HasDormantKeys) && !readOnly;

            // Keyframes: the stopwatch is the switch (off = the keys are kept but ignored and dimmed); the diamond adds / removes a key at the playhead
            bool canKey = _def.Animatable && !readOnly;
            bool dormant = row.HasDormantKeys && !row.Animated;
            _stopwatch.IsActive = canKey;
            _allAnimated = row.AllAnimated;
            _stopwatch.IsAnimated = row.Animated;
            _stopwatch.HasDormantKeys = dormant;
            _diamond.IsActive = canKey && !dormant;
            _diamond.SetState(row.Animated, row.KeyHere);
            _prev.IsActive = canKey && row.HasPrev;
            _next.IsActive = canKey && row.HasNext;

            if (_number != null)
            {
                _number.IsReadOnly = readOnly || (row.Linked & Components.X) != 0;
                _number.SetValue(row.Value.X, (row.Mixed & Components.X) != 0);
            }

            if (_vector != null)
            {
                _shown = row.Shown;
                _vector.IsReadOnly = readOnly;
                for (int i = 0; i < _vector.Fields.Count; i++)
                    _vector.Fields[i].IsReadOnly = readOnly || (row.Linked & ComponentsInfo.FromIndex(i)) != 0;
                _vector.SetShown(row.Shown);
                _vector.SetValue(row.Value, row.Mixed);
            }

            if (_toggle != null)
            {
                _toggle.IsEnabled = !readOnly;
                _toggle.State = (row.Mixed & Components.X) != 0 ? ToggleState.Mixed : row.Value.AsBool ? ToggleState.On : ToggleState.Off;
            }

            if (_choice != null && _choiceText != null)
            {
                _choice.IsEnabled = !readOnly;
                int index = (int)Math.Round(row.Value.X);
                IReadOnlyList<string>? choices = _def.Choices;
                _choiceText.Text = (row.Mixed & Components.X) != 0 ? "—" : choices != null && index >= 0 && index < choices.Count ? choices[index] : string.Empty;
                // The shown font name is drawn in that font too (the normal font while the clips differ)
                _choiceText.FontFamily = IsFontChoice && (row.Mixed & Components.X) == 0 && !string.IsNullOrEmpty(_choiceText.Text) ? SafeFamily(_choiceText.Text) : FontFamily.Default;
            }

            if (_color != null)
            {
                _color.IsReadOnly = readOnly;
                _color.SetValue(row.Value, row.Mixed);
            }
        }
        finally
        {
            _updating = false;
        }
    }
}
