namespace SparkyEdit.EffectControlsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using SparkyEdit.EffectsPanel;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.IO;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>A custom control widget of an effect section (see <see cref="EffectControl"/>): built once, refreshed whenever the panel updates.</summary>
internal interface IControlRow
{
    void Refresh();
    void Update(SectionModel section, int localFrame, bool readOnly) => Refresh();
    void SetActiveParam(EffectRef fx, string key) { }
    void AbortScrub() { }
}

/// <summary>A custom control widget that exposes a Line-0 keyframe header and participates in keyframe lanes and hover/active selection.</summary>
internal interface IKeyframableControlRow : IControlRow
{
    EffectRef Fx { get; }
    string AnchorKey { get; }
    RowModel? RowModel { get; }
    bool IsInterpolable { get; }
    bool IsHovered { get; set; }
}

internal static class ControlRows
{
    /// <summary>The widget of one declared control.</summary>
    public static Control Create(EffectRef fx, IParamEditor editor, EffectControl control) => control.Type switch
    {
        EffectControl.Lut => new LutRow(fx, editor, control),
        EffectControl.ColorWheels => new ColorWheelsRow(fx, editor, control),
        _ => new CurveRow(fx, editor, control),
    };
}

/// <summary>
/// The widget of a <c>"lut"</c> custom control: a searchable list of the user's LUTs (<see cref="UserLuts"/>, "None" first) and an Import button for .cube files. Picking writes the LUT's slice into the control's
/// parameter as ONE undo step; importing copies the file into the LUT folder (the renderer reloads the set) and then picks it.
/// </summary>
internal sealed class LutRow : StackPanel, IKeyframableControlRow
{
    private readonly EffectRef _fx;
    private readonly IParamEditor _editor;
    private readonly EffectControl _control;
    private readonly PickerField _picker = new("Choose the LUT this effect applies");
    private readonly TextBlock _status;
    private readonly StopwatchButton _stopwatch;
    private readonly TextBlock _label;
    private readonly KeyNavButton _prev;
    private readonly KeyframeDiamondButton _diamond;
    private readonly KeyNavButton _next;
    private readonly ResetIconButton _reset;
    private readonly Border _hover;
    private readonly Border _accent;
    private IReadOnlyList<string> _names = [];
    private int _localFrame;
    private bool _readOnly;
    private bool _allAnimated;
    private bool _isActive;
    private bool _isHovered;
    private RowModel? _rowModel;

    public LutRow(EffectRef fx, IParamEditor editor, EffectControl control)
    {
        _fx = fx;
        _editor = editor;
        _control = control;
        Spacing = 4;
        Margin = new Thickness(0, 1, 0, 6);
        Background = Brushes.Transparent;

        AddHandler(PointerPressedEvent, (_, _) => _editor.SetActive(_fx, AnchorKey), Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);

        // Line 0: [stopwatch] [label] ...... [prev] [key] [next] [reset] — aligned with the keyframe lane
        var header = new Grid
        {
            MinHeight = ParamRowView.LineHeight,
            Background = Brushes.Transparent,
            ColumnDefinitions = new ColumnDefinitions("22,*,Auto,Auto,Auto,Auto"),
        };

        _hover = new Border { CornerRadius = new CornerRadius(4), Background = Brushes.Transparent, IsHitTestVisible = false };
        Grid.SetColumnSpan(_hover, 6);
        header.Children.Add(_hover);

        _accent = new Border
        {
            Width = 3,
            CornerRadius = new CornerRadius(1.5),
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(-5, 2, 0, 2),
            IsHitTestVisible = false,
        };
        Grid.SetColumnSpan(_accent, 6);
        header.Children.Add(_accent);

        _stopwatch = new StopwatchButton(control.Label);
        _stopwatch.Click += () => _editor.SetAnimated(_fx, AnchorKey, !_allAnimated);
        Grid.SetColumn(_stopwatch, 0);
        header.Children.Add(_stopwatch);

        _label = new TextBlock
        {
            Text = control.Label,
            FontSize = 11,
            Foreground = ThemeColors.Neutral[12],
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(4, 0, 6, 0),
        };
        Grid.SetColumn(_label, 1);
        header.Children.Add(_label);

        _prev = new KeyNavButton(forward: false);
        _prev.Click += () => _editor.GoToKeyframe(_fx, AnchorKey, forward: false);
        Grid.SetColumn(_prev, 2);
        header.Children.Add(_prev);

        _diamond = new KeyframeDiamondButton(control.Label);
        _diamond.Click += () => _editor.ToggleKeyframe(_fx, AnchorKey);
        Grid.SetColumn(_diamond, 3);
        header.Children.Add(_diamond);

        _next = new KeyNavButton(forward: true);
        _next.Click += () => _editor.GoToKeyframe(_fx, AnchorKey, forward: true);
        Grid.SetColumn(_next, 4);
        header.Children.Add(_next);

        _reset = new ResetIconButton(
            "Reset " + control.Label + " to its default (hold Shift to delete its keyframes)",
            "Delete the keyframes of " + control.Label + " (the current LUT stays)"
        );
        _reset.Click += () =>
        {
            if (_reset.DeleteMode)
                _editor.ClearKeyframes(_fx, AnchorKey);
            else
                _editor.ResetParam(_fx, AnchorKey);
        };
        Grid.SetColumn(_reset, 5);
        header.Children.Add(_reset);
        Children.Add(header);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(22, 0, 0, 0) };
        Grid.SetColumn(_picker, 0);
        grid.Children.Add(_picker);

        var import = new Border
        {
            Height = 22,
            Margin = new Thickness(6, 0, 0, 0),
            CornerRadius = new CornerRadius(3),
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 0),
            Cursor = new Cursor(StandardCursorType.Hand),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = "Import .cube", FontSize = 11, Foreground = ThemeColors.Neutral[13], VerticalAlignment = VerticalAlignment.Center },
        };
        ToolTip.SetTip(import, "Add a 3D LUT (.cube) to your LUT library and use it here");
        import.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(import).Properties.IsLeftButtonPressed)
                _ = ImportAsync();
        };
        Grid.SetColumn(import, 1);
        grid.Children.Add(import);
        Children.Add(grid);

        _status = new TextBlock
        {
            FontSize = 10,
            Foreground = ThemeColors.Neutral[10],
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Margin = new Thickness(22, 0, 0, 0),
            Text = control.Hint.Length > 0 ? control.Hint : "Your LUTs are kept in " + UserLuts.Folder + ".",
        };
        Children.Add(_status);

        _picker.Picked += index => Pick(index);
    }

    public EffectRef Fx => _fx;

    public string AnchorKey => _control.Param;

    public RowModel? RowModel => _rowModel;

    public bool IsInterpolable => false;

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

    private void UpdatePlate()
    {
        _accent.Background = _isActive ? ThemeColors.Primary[8] : Brushes.Transparent;
        _hover.Background = _isActive
            ? new SolidColorBrush(ThemeColors.Primary[8].Color, _isHovered ? 0.22 : 0.14)
            : _isHovered ? ThemeColors.Neutral[3] : Brushes.Transparent;
    }

    private TlClip? ClipOf()
    {
        foreach (TlClip clip in TimelineEditor.Clips.GetSelected())
        {
            if (ClipEffects.HasEffect(clip.Effects, _fx.DefId))
                return clip;
        }
        return null;
    }

    private void Pick(int slice)
    {
        if (_readOnly)
            return;
        _editor.Commit(_fx, _control.Param, new ParamValue(slice), Components.X);
    }

    public void Update(SectionModel section, int localFrame, bool readOnly)
    {
        _localFrame = localFrame;
        RowModel? row = null;
        if (section.ControlRows != null)
        {
            foreach (RowModel r in section.ControlRows)
            {
                if (string.Equals(r.Def.Key, AnchorKey, StringComparison.Ordinal))
                {
                    row = r;
                    break;
                }
            }
        }
        _rowModel = row;

        bool ro = readOnly || !(row?.IsEnabled ?? true);
        _readOnly = ro;
        bool animated = row?.Animated ?? false;
        bool dormant = (row?.HasDormantKeys ?? false) && !animated;
        bool canKey = !ro;

        _label.Foreground = ro ? ThemeColors.Neutral[8] : animated ? ThemeColors.Primary[10] : ThemeColors.Neutral[12];
        _reset.CanReset = (row?.IsOverridden ?? false) && !ro;
        _reset.CanDelete = (animated || (row?.HasDormantKeys ?? false)) && !ro;

        _stopwatch.IsActive = canKey;
        _allAnimated = row?.AllAnimated ?? false;
        _stopwatch.IsAnimated = animated;
        _stopwatch.HasDormantKeys = dormant;
        _diamond.IsActive = canKey && !dormant;
        _diamond.SetState(animated, row?.KeyHere ?? false);
        _prev.IsActive = canKey && (row?.HasPrev ?? false);
        _next.IsActive = canKey && (row?.HasNext ?? false);

        Refresh();
    }

    public void SetActiveParam(EffectRef fx, string key) =>
        IsActiveParam = _fx == fx && string.Equals(key, AnchorKey, StringComparison.Ordinal);

    public void Refresh()
    {
        _names = UserLuts.Names();
        _picker.SetItems(_names);
        TlClip? clip = ClipOf();
        int frame = clip == null ? 0 : Math.Clamp(_localFrame, 0, Math.Max(0, SpeedRamp.KeyDurationOf(clip) - 1));
        int slice = clip == null ? 0 : (int)Math.Round(ClipEffects.Get(clip.Effects, _fx, _control.Param, frame).X);
        bool known = slice >= 0 && slice < _names.Count;
        _picker.Text = known ? _names[slice] : "Missing LUT (" + slice + ")";
        _picker.Dim = !known || slice == 0;
    }

    private async System.Threading.Tasks.Task ImportAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } provider)
            return;
        var files = await provider.OpenFilePickerSafeAsync(new FilePickerOpenOptions
        {
            Title = "Import a 3D LUT (.cube)",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("3D LUT") { Patterns = ["*.cube", "*.CUBE"] }],
        });
        if (files is not { Count: > 0 } || files[0].TryGetLocalPath() is not { } path)
            return;
        try
        {
            int slice = UserLuts.Import(path);
            _status.Text = "Imported " + Path.GetFileName(path) + ".";
            Pick(slice);
            Refresh();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _status.Text = "Could not import " + Path.GetFileName(path) + ": " + ex.Message;
        }
    }
}
