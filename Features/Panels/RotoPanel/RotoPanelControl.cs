namespace SparkyEdit.RotoPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.AiModels;
using SparkyEdit.EffectControlsPanel;
using SparkyEdit.EffectsPanel;
using SparkyEdit.Features;
using SparkyEdit.Helpers;
using SparkyEdit.RecordPanel;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Features;
using SparkyEdit.ViewerPanel;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

/// <summary>
/// The Rotoscoping panel (a tab of <see cref="LeftPanelHost"/>): creates, edits, and keyframes
/// vector/spline alpha cutout masks on the selected visual clip, synchronized with the viewer overlay.
/// </summary>
public sealed class RotoPanelControl : Grid
{
    private readonly RotoSession _session = RotoSession.Instance;

    private readonly AiModelBar _aiBar = new(SamMtClient.Model, "SAM-MT (Smart Brush AI)");
    private readonly EffectCommands _commands = EffectCommands.Instance;

    private readonly TextBlock _clipName = new()
    {
        FontSize = 13,
        Foreground = ThemeColors.Neutral[14],
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    private readonly ActionButton _overlayButton = new(null, "Overlay", ButtonKind.Normal, "Show or hide rotoscope border in the viewer");
    private readonly ActionButton _dimBgButton = new(null, "Dim BG", ButtonKind.Normal, "Dim unselected background while editing (off = preview alpha cutout)");

    private readonly StackPanel _smartBrushSection = new() { Spacing = 8, Margin = new Thickness(0, 10, 0, 0) };
    private readonly ActionButton _brushFgBtn = new(RecordIcons.Plus, "Foreground (+)", ButtonKind.Normal, "Paint over the person/subject to include (hold Ctrl to flip to Background)");
    private readonly ActionButton _brushBgBtn = new(null, "Background (-)", ButtonKind.Normal, "Paint over areas to exclude (hold Ctrl to flip to Foreground, or hold Alt while dragging)");
    private readonly ActionButton _brushEraseBtn = new(null, "Eraser", ButtonKind.Normal, "Drag over brush strokes to remove them (the outline is made again from the strokes that are left). Ctrl + mouse wheel changes the brush size.");
    private readonly Slider _brushSizeSlider = new() { Minimum = 6, Maximum = 160, Value = 28, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _brushSizeLabel = new() { FontSize = 11, Foreground = ThemeColors.Neutral[12], VerticalAlignment = VerticalAlignment.Center, MinWidth = 42, TextAlignment = TextAlignment.Right };
    private readonly ActionButton _clearStrokesBtn = new(RecordIcons.Trash, "Clear Strokes + Matte", ButtonKind.Ghost, "Clear the brush strokes and the matte of the current frame, so you can paint a new selection. (Undo brings them back.)");
    private static readonly string[] RangeNames = ["Full clip", "Full video", "In / Out points", "Around the playhead"];
    private static readonly double[] SpanSeconds = [0, 1, 2, 5, 10, 30, 60, 120, 300, 600];
    private static readonly string[] SpanNames = ["Nothing", "1 s", "2 s", "5 s", "10 s", "30 s", "1 min", "2 min", "5 min", "10 min"];

    private readonly ComboBox _rangeBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
    private readonly ComboBox _beforeBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
    private readonly ComboBox _afterBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
    private readonly Grid _aroundRow = new() { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 8, IsVisible = false };
    private readonly ActionButton _tuningButton = new(null, "Show rotoscoping behavior", ButtonKind.Normal, "Fine control of how the outline is followed from frame to frame. Applies to the next Rotoscope run, and to a paused run when you resume it.");
    private readonly StackPanel _tuningPanel = new() { Spacing = 12, IsVisible = false, Margin = new Thickness(0, 4, 0, 0) };
    private readonly ActionButton _tuningReset = new(null, "Reset to defaults", ButtonKind.Ghost);
    private readonly List<Action> _tuningSync = [];
    private readonly ActionButton _trackBtn = new(null, "Rotoscope", ButtonKind.Accent, "Rotoscope the chosen frames: follow the outline through them, forwards and backwards from the playhead");
    private readonly ActionButton _redoBtn = new(null, "Redo In to Out", ButtonKind.Normal, "Fix a stretch of the clip: follows the outline again from the frame the playhead is on (where you painted the correction), between the timeline's In and Out points only, and writes it into the clip's mask. Does not start a new result.");
    private readonly ActionButton _saveRotoBtn = new(null, "Save as roto effect", ButtonKind.Accent, "Keep the tracked outline, with feather, expansion and opacity, as an effect in the Assets panel. It can be dropped on any clip of the same video.") { IsVisible = false };
    private readonly ActionButton _newResultBtn = new(null, "Start a new result", ButtonKind.Ghost, "Forget the tracked outline, so the next Rotoscope run starts from scratch instead of fixing the frames it follows") { IsVisible = false };
    private readonly TextBlock _rotoNote = new() { FontSize = 11, Foreground = ThemeColors.Neutral[9], TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly ActionButton _propPauseBtn = new(RecordIcons.Pause, "Pause", ButtonKind.Normal, "Pause rotoscoping after the frame it is on. While paused, paint a correction on the frame shown or change the rotoscoping behavior, then Resume.");
    private readonly ActionButton _propCancelBtn = new(null, "Cancel", ButtonKind.Normal, "Cancel rotoscoping and throw away what this run has done (asks first)");
    private readonly Grid _propRunRow = new() { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 6, IsVisible = false };
    private bool _confirmingCancel;
    private readonly ProgressBar _propBar = new() { Minimum = 0, Maximum = 1, Height = 4, IsVisible = false };
    private readonly TextBlock _propTime = new() { FontSize = 11, Foreground = ThemeColors.Neutral[9], IsVisible = false };
    private readonly TextBlock _busyText = new() { FontSize = 11, Foreground = ThemeColors.Neutral[11], TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly ProgressBar _busyBar = new() { IsIndeterminate = true, Height = 4, IsVisible = false };
    private DispatcherTimer? _clockTimer;
    private readonly TextBlock _propStatus = new() { FontSize = 11, Foreground = ThemeColors.Neutral[11], TextTrimming = TextTrimming.CharacterEllipsis, IsVisible = false };

    private readonly ComboBox _maskBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "Paint over subject to create mask" });
    private readonly SparkyToggle _enabledToggle = new(ToggleState.On);
    private readonly ActionButton _removeMaskButton = new(RecordIcons.Trash, null, ButtonKind.Ghost, "Delete the active rotoscope mask");

    private readonly StackPanel _editorHost = new() { Spacing = 0, IsVisible = false };

    private readonly SparkyToggle _smoothToggle = new(ToggleState.On);
    private readonly SparkyToggle _invertToggle = new(ToggleState.Off);

    private readonly TextBlock _hintText = new()
    {
        FontSize = 11,
        Foreground = ThemeColors.Neutral[9],
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 10, 0, 0),
        Text = "Paint over the person in the viewer (green = keep, red = remove; hold Ctrl or Alt to flip the brush, Ctrl + mouse wheel changes its size, the Eraser removes strokes, Ctrl+Z undoes a stroke). Choose a range and click Rotoscope, then save the result as a roto effect. To fix a bad stretch: set In and Out points around it, choose the In / Out range, go to its first bad frame, paint the correction (the red brush removes background) and Rotoscope again: only that stretch is replaced. Then click Update roto effect. While rotoscoping is running you can Pause it: paint a correction on the frame it stopped on (or change the rotoscoping behavior), then Resume and it carries on from your correction; Cancel throws the run away. Feather, expansion, opacity, invert and smooth curve are set in the Effect Controls panel (Rotoscope section) and are saved with the roto effect, which can be dropped on any clip of the same video.",
    };

    private readonly List<EffectInstance> _shownMasks = [];
    private readonly List<Action> _paramSync = [];

    private bool _refreshQueued;
    private bool _syncing;

    private bool? _lastClearEnabled;

    public RotoPanelControl()
    {
        Background = ThemeColors.Neutral[1];
        Focusable = true;
        SparkyLogger.Log("Rotoscoping panel created. Build marker: clear-matte v6 (button reads 'Clear Strokes + Matte')", "Build", "Roto");

        AddHandler(PointerPressedEvent, (_, _) => SparkyContext.FocusedPanel = AppPanel.Roto, RoutingStrategies.Tunnel, handledEventsToo: true);

        var content = new StackPanel { Spacing = 0, Margin = new Thickness(18, 16, 18, 20) };

        // ---- Load / Eject the AI model ----
        _aiBar.Margin = new Thickness(0, 0, 0, 14);
        content.Children.Add(_aiBar);

        // ---- Clip & viewer tools ----
        var headerRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 6 };
        var clipCol = new StackPanel { Spacing = 4 };
        clipCol.Children.Add(Label("Clip"));
        clipCol.Children.Add(_clipName);
        Grid.SetColumn(clipCol, 0);

        _dimBgButton.Height = 28;
        _dimBgButton.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetColumn(_dimBgButton, 1);

        _overlayButton.Height = 28;
        _overlayButton.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetColumn(_overlayButton, 2);

        headerRow.Children.Add(clipCol);
        headerRow.Children.Add(_dimBgButton);
        headerRow.Children.Add(_overlayButton);
        content.Children.Add(headerRow);

        // ---- Smart Brush controls ----
        var brushModeRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*"), ColumnSpacing = 6 };
        _brushFgBtn.Height = 28;
        _brushEraseBtn.Height = 28;
        _brushEraseBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        Grid.SetColumn(_brushEraseBtn, 2);
        brushModeRow.Children.Add(_brushEraseBtn);
        _brushBgBtn.Height = 28;
        _brushFgBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        _brushBgBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        Grid.SetColumn(_brushFgBtn, 0);
        Grid.SetColumn(_brushBgBtn, 1);
        brushModeRow.Children.Add(_brushFgBtn);
        brushModeRow.Children.Add(_brushBgBtn);
        _smartBrushSection.Children.Add(brushModeRow);

        var sizeRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
        sizeRow.Children.Add(new TextBlock { Text = "Brush", FontSize = 12, Foreground = ThemeColors.Neutral[12], VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(_brushSizeSlider, 1);
        Grid.SetColumn(_brushSizeLabel, 2);
        sizeRow.Children.Add(_brushSizeSlider);
        sizeRow.Children.Add(_brushSizeLabel);
        _smartBrushSection.Children.Add(sizeRow);

        // ---- Range and tracking behavior: the same choices as the Track panel ----
        _smartBrushSection.Children.Add(Label("Range"));
        _smartBrushSection.Children.Add(_rangeBox);

        var beforePanel = new StackPanel { Spacing = 4 };
        beforePanel.Children.Add(new TextBlock { Text = "Before the playhead", FontSize = 11, Foreground = ThemeColors.Neutral[10] });
        beforePanel.Children.Add(_beforeBox);
        var afterPanel = new StackPanel { Spacing = 4 };
        afterPanel.Children.Add(new TextBlock { Text = "After the playhead", FontSize = 11, Foreground = ThemeColors.Neutral[10] });
        afterPanel.Children.Add(_afterBox);
        Grid.SetColumn(beforePanel, 0);
        Grid.SetColumn(afterPanel, 1);
        _aroundRow.Children.Add(beforePanel);
        _aroundRow.Children.Add(afterPanel);
        _smartBrushSection.Children.Add(_aroundRow);

        _tuningButton.Height = 28;
        _tuningButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        _smartBrushSection.Children.Add(_tuningButton);

        static string F2(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);
        AddTuningRow("Edge search width", "How wide a band around the previous edge is searched again on every frame. Wider follows fast motion; narrower keeps a tight edge.",
            0.005, 0.05, 0.001, RotoTuning.DefaultEdgeWidth, () => _session.Tuning.EdgeWidth, _session.SetTuneEdge, v => (v * 100).ToString("0.0", CultureInfo.InvariantCulture) + " %");
        AddTuningRow("Adapt to changes", "How much this frame's own colours count against the colours of the key frame. Higher follows changing light and a turning subject; lower stays true to the key frame.",
            0.0, 0.6, 0.01, RotoTuning.DefaultAdapt, () => _session.Tuning.Adapt, _session.SetTuneAdapt, F2);
        AddTuningRow("Shape trust", "How strongly the outline of the previous frame is trusted. Higher keeps the shape stable; lower lets the colours decide.",
            0.5, 5.0, 0.1, RotoTuning.DefaultShapeTrust, () => _session.Tuning.ShapeTrust, _session.SetTuneShape, v => v.ToString("0.0", CultureInfo.InvariantCulture));
        AddTuningRow("Motion smoothness", "Smoothness of the motion worked out between two frames. Higher gives a calmer flow; lower follows small local movement.",
            2.0, 15.0, 0.5, RotoTuning.DefaultSmoothness, () => _session.Tuning.Smoothness, _session.SetTuneSmooth, v => v.ToString("0.0", CultureInfo.InvariantCulture));
        AddTuningRow("Give up after", "How many frames in a row the subject may be lost (the outline then stays where it was) before rotoscoping in that direction ends.",
            0, 30, 1, RotoTuning.DefaultMaxLost, () => _session.Tuning.MaxLost, _session.SetTuneMaxLost, v => ((int)Math.Round(v)).ToString(CultureInfo.InvariantCulture) + " frames");
        _tuningReset.Height = 28;
        _tuningReset.HorizontalAlignment = HorizontalAlignment.Stretch;
        _tuningPanel.Children.Add(_tuningReset);
        _smartBrushSection.Children.Add(_tuningPanel);

        var propRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        _trackBtn.Height = 34;
        _clearStrokesBtn.Height = 34;
        _trackBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        Grid.SetColumn(_trackBtn, 0);
        Grid.SetColumn(_clearStrokesBtn, 1);
        propRow.Children.Add(_trackBtn);
        propRow.Children.Add(_clearStrokesBtn);
        _smartBrushSection.Children.Add(propRow);

        _redoBtn.Height = 30;
        _redoBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        _smartBrushSection.Children.Add(_redoBtn);

        // while a run is going: what it is doing (wraps: a pause says what can be done), its progress, and Pause / Resume + Cancel
        _propStatus.TextWrapping = TextWrapping.Wrap;
        _propStatus.TextTrimming = TextTrimming.None;
        _smartBrushSection.Children.Add(_busyText);
        _smartBrushSection.Children.Add(_busyBar);
        _smartBrushSection.Children.Add(_propStatus);
        _smartBrushSection.Children.Add(_propBar);
        _smartBrushSection.Children.Add(_propTime);

        _propPauseBtn.Height = 30;
        _propPauseBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        _propCancelBtn.Height = 30;
        _propCancelBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        Grid.SetColumn(_propPauseBtn, 0);
        Grid.SetColumn(_propCancelBtn, 1);
        _propRunRow.Children.Add(_propPauseBtn);
        _propRunRow.Children.Add(_propCancelBtn);
        _smartBrushSection.Children.Add(_propRunRow);

        _saveRotoBtn.Height = 34;
        _saveRotoBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        _smartBrushSection.Children.Add(_saveRotoBtn);
        _newResultBtn.Height = 28;
        _newResultBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        _smartBrushSection.Children.Add(_newResultBtn);
        _smartBrushSection.Children.Add(_rotoNote);
        content.Children.Add(_smartBrushSection);

        // ---- Masks list ----
        content.Children.Add(Divider());
        content.Children.Add(Label("Rotoscope Masks"));

        var maskRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 6, Margin = new Thickness(0, 8, 0, 0) };
        Grid.SetColumn(_maskBox, 0);
        Grid.SetColumn(_enabledToggle, 1);
        _removeMaskButton.Height = 32;
        _removeMaskButton.MinWidth = 32;
        Grid.SetColumn(_removeMaskButton, 2);
        maskRow.Children.Add(_maskBox);
        maskRow.Children.Add(_enabledToggle);
        maskRow.Children.Add(_removeMaskButton);
        content.Children.Add(maskRow);

        // The matte (smooth curve, invert, feather, expansion, opacity) is edited in the Effect Controls panel, in the "Rotoscope" section of the clip
        _editorHost.Children.Add(_hintText);

        content.Children.Add(_editorHost);

        Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Content = content,
        });

        WireEvents();
    }

    private void WireEvents()
    {
        _overlayButton.Click += () => _session.OverlayVisible = !_session.OverlayVisible;
        _dimBgButton.Click += () => _session.DimBackgroundWhileEditing = !_session.DimBackgroundWhileEditing;

        _brushFgBtn.Click += () => { _session.BrushEraser = false; _session.BrushAdd = true; };
        _brushBgBtn.Click += () => { _session.BrushEraser = false; _session.BrushAdd = false; };
        _brushEraseBtn.Click += () => _session.BrushEraser = true;
        _brushSizeSlider.ValueChanged += (_, e) =>
        {
            if (_syncing) return;
            _session.BrushSizePx = (float)e.NewValue;
        };
        _clearStrokesBtn.Click += () =>
        {
            SparkyLogger.Log("Clear button clicked", "Clear", "Roto");
            if (TargetClip() is { } c)
            {
                int at = Math.Max(0, _commands.PlayheadFrame - c.Start);
                SparkyLogger.Log($"Clear click, paused={_session.IsPaused}, before: {_session.DescribeFrame(c, at)}", "Clear", "Roto");
                if (_session.IsPaused)
                    _session.ClearPausedEdits(c, at); // back to the outline the run found here, ready for a new selection
                else
                    _session.ClearFrameMatte(c, at); // strokes AND the matte of this frame
                SparkyLogger.Log($"Clear click finished, after: {_session.DescribeFrame(c, at)}", "Clear", "Roto");
            }
            else
                SparkyLogger.Log("Clear click: no single roto clip is selected, nothing done", "Clear", "Roto");
        };
        _trackBtn.Click += StartTrack;
        _redoBtn.Click += StartRedo;
        _propPauseBtn.Click += () =>
        {
            if (_session.IsPaused)
                _session.Resume();
            else
                _session.RequestPause();
        };
        _propCancelBtn.Click += () => _ = ConfirmCancelAsync();
        _saveRotoBtn.Click += OnSaveRoto;
        _newResultBtn.Click += () =>
        {
            if (!_session.IsPropagating)
                _session.ClearResult();
        };

        _rangeBox.ItemsSource = RangeNames;
        _rangeBox.SelectedIndex = (int)_session.Range;
        _rangeBox.SelectionChanged += (_, _) =>
        {
            if (_syncing || _rangeBox.SelectedIndex < 0) return;
            _session.Range = (SparkyEdit.Tracking.TrackRange)_rangeBox.SelectedIndex;
            QueueRefresh();
        };
        _beforeBox.ItemsSource = SpanNames;
        _afterBox.ItemsSource = SpanNames;
        _beforeBox.SelectedIndex = NearestSpan(_session.BeforeSeconds);
        _afterBox.SelectedIndex = NearestSpan(_session.AfterSeconds);
        _beforeBox.SelectionChanged += (_, _) =>
        {
            if (!_syncing && _beforeBox.SelectedIndex >= 0)
                _session.BeforeSeconds = SpanSeconds[_beforeBox.SelectedIndex];
        };
        _afterBox.SelectionChanged += (_, _) =>
        {
            if (!_syncing && _afterBox.SelectedIndex >= 0)
                _session.AfterSeconds = SpanSeconds[_afterBox.SelectedIndex];
        };
        _tuningButton.Click += () =>
        {
            _tuningPanel.IsVisible = !_tuningPanel.IsVisible;
            _tuningButton.IsActive = _tuningPanel.IsVisible;
            _tuningButton.Text = _tuningPanel.IsVisible ? "Hide rotoscoping behavior" : "Show rotoscoping behavior";
        };
        _tuningReset.Click += () =>
        {
            _session.ResetTuning();
            foreach (Action sync in _tuningSync)
                sync();
        };

        _maskBox.SelectionChanged += (_, _) =>
        {
            if (_syncing) return;
            if (TargetClip() is not { } clip || _maskBox.SelectedIndex < 0)
                return;
            if (_maskBox.SelectedIndex < _shownMasks.Count)
                _session.SelectMask(clip, _shownMasks[_maskBox.SelectedIndex].Ref);
            else
                _session.BeginNewMask(clip); // the next brush stroke makes a new mask
        };

        _enabledToggle.StateChanged += state =>
        {
            if (_syncing) return;
            if (ActiveTarget() is { } t)
                _commands.SetEnabled([t.Clip], t.Fx, state == ToggleState.On);
        };

        _removeMaskButton.Click += () =>
        {
            if (ActiveTarget() is { } t)
                _session.RemoveMask(t.Clip, t.Fx);
        };

        _smoothToggle.StateChanged += state =>
        {
            if (_syncing) return;
            if (ActiveTarget() is { } t)
                _commands.SetParam([t.Clip], t.Fx, EffectMask.SmoothKey, ParamValue.Of(state == ToggleState.On), Components.X);
        };

        _invertToggle.StateChanged += state =>
        {
            if (_syncing) return;
            if (ActiveTarget() is { } t)
                _commands.SetParam([t.Clip], t.Fx, EffectMask.Prefix + "invert", ParamValue.Of(state == ToggleState.On), Components.X);
        };
    }

    /// <summary>
    /// Cancel: asks first, because cancelling throws away everything the run has followed. The run goes on (or stays paused) while the question is open;
    /// the answer only cancels the run that was going when it was asked, never one that began after.
    /// </summary>
    private async System.Threading.Tasks.Task ConfirmCancelAsync()
    {
        if (_confirmingCancel || !_session.IsPropagating)
            return;
        _confirmingCancel = true;
        int runId = _session.RunId;
        bool confirmed;
        try
        {
            confirmed = await SparkyDialogs.ConfirmAsync(
                "Cancel rotoscoping?",
                "Everything this run has followed so far will be thrown away, and the outline stays as it was before you started. Your brush strokes are kept.",
                "Cancel rotoscoping",
                danger: true,
                owner: TopLevel.GetTopLevel(this) as Window,
                cancelText: "Keep rotoscoping");
        }
        catch (Exception)
        {
            confirmed = false;
        }
        finally
        {
            _confirmingCancel = false;
        }

        if (confirmed)
            _session.CancelPropagation(runId);
    }

    private void StartTrack()
    {
        if (TargetClip() is not { } clip || _session.IsPropagating)
            return;
        int local = Math.Clamp(_commands.PlayheadFrame - clip.Start, 0, Math.Max(0, clip.Duration - 1));
        _ = CameraViewerWindow.Current?.TrackRotoAsync(clip, local);
    }

    /// <summary>
    /// "Redo In to Out": follows the mask again between the timeline's In and Out points only, from the frame the playhead is on (where the correction was painted), and writes the result into
    /// the clip's own mask for those frames. Never starts a new result. When the mask belongs to a roto effect of the Assets panel, that card is brought up to date with the fix as well.
    /// </summary>
    private async void StartRedo()
    {
        if (TargetClip() is not { } clip || _session.IsPropagating || CameraViewerWindow.Current is not { } viewer)
            return;
        int local = Math.Clamp(_commands.PlayheadFrame - clip.Start, 0, Math.Max(0, clip.Duration - 1));
        await viewer.TrackRotoAsync(clip, local, redoInOut: true);

        // the card keeps the fix too (without putting its outlines back on the clip: the clip already has them)
        if (_session.SavedAssetId != null && !_session.ResultSaved && !_session.IsPropagating)
            SaveRoto(applyToClip: false);
    }

    private void OnSaveRoto() => SaveRoto(applyToClip: true);

    /// <summary>Keeps the tracked outline as a roto effect of the Assets panel, with the matte settings the active mask has now (feather, expansion, opacity, invert, smooth curve).</summary>
    private void SaveRoto(bool applyToClip)
    {
        if (_session.Result == null || _session.ResultSaved || _session.IsPropagating)
            return;

        RotoMatte matte = RotoMatte.Default;
        string baseName = "Roto";
        if (ActiveTarget() is { } t)
        {
            double Read(string key) => ClipEffects.Get(t.Clip.Effects, t.Fx, key, t.LocalFrame).X;
            matte = new RotoMatte(
                Read(EffectMask.Prefix + "feather"),
                Read(EffectMask.Prefix + "expand"),
                Read(EffectMask.Prefix + "opacity"),
                Read(EffectMask.Prefix + "invert") != 0.0,
                Read(EffectMask.SmoothKey) != 0.0);
            if (t.Clip.Asset is { } asset && !string.IsNullOrWhiteSpace(asset.Name))
                baseName = System.IO.Path.GetFileNameWithoutExtension(asset.Name) + " roto";
        }
        bool updating = _session.SavedAssetId != null;
        EffectRef? chosen = ActiveTarget()?.Fx;
        RotoAsset? saved = _session.SaveResult(baseName, matte);

        // A fixed roto effect: put it on the clip being edited right away, so the fix shows in the viewer. It replaces the mask that is selected (one undo step); the clip's other masks stay.
        if (applyToClip && updating && saved != null && TargetClip() is { } target && RotoLinks.CanApply(target, saved))
            RotoLinks.Apply(new[] { target }, saved, chosen);
    }

    private static int NearestSpan(double seconds)
    {
        int best = 0;
        for (int i = 1; i < SpanSeconds.Length; i++)
        {
            if (Math.Abs(SpanSeconds[i] - seconds) < Math.Abs(SpanSeconds[best] - seconds))
                best = i;
        }
        return best;
    }

    /// <summary>One slider of the tracking behavior: name and value on one line, the slider, and a sentence that says what it does. Esc while dragging puts the value back.</summary>
    private void AddTuningRow(string title, string tip, double min, double max, double step, double def, Func<double> get, Action<double> set, Func<double, string> format)
    {
        var slider = new SparkyEdit.TransitionControlsPanel.TransitionSliderField(min, max, step, def);
        var value = new TextBlock { FontSize = 12, Foreground = ThemeColors.Neutral[13], HorizontalAlignment = HorizontalAlignment.Right };
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var name = new TextBlock { Text = title, FontSize = 12, Foreground = ThemeColors.Neutral[11] };
        Grid.SetColumn(value, 1);
        head.Children.Add(name);
        head.Children.Add(value);
        var hint = new TextBlock { Text = tip, FontSize = 11, Foreground = ThemeColors.Neutral[9], TextWrapping = TextWrapping.Wrap };
        var box = new StackPanel { Spacing = 2 };
        box.Children.Add(head);
        box.Children.Add(slider);
        box.Children.Add(hint);

        double atPress = get();
        slider.ScrubStarted += () => atPress = get();
        slider.Scrubbed += v =>
        {
            set(v);
            value.Text = format(get());
        };
        slider.ScrubEnded += commit =>
        {
            if (commit)
                return;
            set(atPress);
            slider.SetValue(get(), false);
            value.Text = format(get());
        };
        void Sync()
        {
            slider.SetValue(get(), false);
            value.Text = format(get());
        }
        _tuningSync.Add(Sync);
        Sync();
        _tuningPanel.Children.Add(box);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SyncManager.Instance.StateChangeApplied += OnStateChange;
        SessionManager.Instance.Updated += OnSessionChanged;
        SessionManager.Instance.Ended += OnSessionChanged;
        SessionManager.Instance.Cancelled += OnSessionChanged;
        TimelineContext.Instance.ActiveTimelineChanged += QueueRefresh;
        SparkyContext.ActiveProjectChanged += QueueRefresh;
        _session.Changed += QueueRefresh;
        _session.Changed += _aiBar.RequestRefresh;
        RotoLibrary.Changed += QueueRefresh;
        _session.IsOpen = IsVisible;
        QueueRefresh();
    }

    /// <summary>While a run is going the elapsed time moves every second, also when one frame takes long (the first one loads the AI).</summary>
    private void UpdateClock(bool running)
    {
        if (!running)
        {
            _clockTimer?.Stop();
            return;
        }
        _clockTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick -= OnClockTick;
        _clockTimer.Tick += OnClockTick;
        if (!_clockTimer.IsEnabled)
            _clockTimer.Start();
    }

    private void OnClockTick(object? sender, EventArgs e)
    {
        if (_session.IsPropagating && !_session.IsPaused)
            _propTime.Text = _session.PropagateTimeText;
        else
            _clockTimer?.Stop();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _clockTimer?.Stop();
        SyncManager.Instance.StateChangeApplied -= OnStateChange;
        SessionManager.Instance.Updated -= OnSessionChanged;
        SessionManager.Instance.Ended -= OnSessionChanged;
        SessionManager.Instance.Cancelled -= OnSessionChanged;
        TimelineContext.Instance.ActiveTimelineChanged -= QueueRefresh;
        SparkyContext.ActiveProjectChanged -= QueueRefresh;
        _session.Changed -= QueueRefresh;
        _session.Changed -= _aiBar.RequestRefresh;
        RotoLibrary.Changed -= QueueRefresh;
        _session.IsOpen = false;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty)
        {
            _session.IsOpen = IsVisible;
            if (IsVisible)
                QueueRefresh();
        }
    }

    private void OnStateChange(StateChange change)
    {
        if (change.UpdatedClips.Count > 0 || change.AddedClips.Count > 0 || change.DeletedClips.Count > 0
            || change.UpdatedTracks.Count > 0 || change.AddedTimelines.Count > 0 || change.DeletedTimelines.Count > 0
            || change.UpdatedTimelines.Count > 0)
            QueueRefresh();
    }

    // A value drag (EffectScrubSession: the viewer's move / scale / rotate, an Effect Controls field) changes no selection: nothing to re-read, and it fires on every mouse move
    private void OnSessionChanged(ISession session)
    {
        if (session is EffectScrubSession)
            return;
        QueueRefresh();
    }

    private void QueueRefresh()
    {
        if (_refreshQueued)
            return;
        _refreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = false;
            using var selectLogRefresh = SelectLog.Begin("Roto.Refresh (posted)");
            Refresh();
        }, DispatcherPriority.Background);
    }

    /// <summary>The ONE selected video or image clip the panel works on. Other selected clips (like the audio linked to a video) are ignored. With no video / image clip, or with several, the panel does nothing.</summary>
    private Clip? TargetClip()
    {
        Clip? clip = RotoSession.SingleRotoClip(_commands.GetTargets());
        _session.TargetClipId = clip?.Id ?? -1;
        return clip;
    }

    private (Clip Clip, EffectRef Fx, EffectInstance Inst, int LocalFrame)? ActiveTarget()
    {
        if (TargetClip() is not { } clip)
            return null;
        if (_session.ResolveActiveMask(clip) is not { } inst)
            return null;
        int local = Math.Max(0, _commands.PlayheadFrame - clip.Start);
        return (clip, inst.Ref, inst, local);
    }

    private void Refresh()
    {
        _syncing = true;
        try
        {
            Clip? clip = TargetClip();
            bool hasClip = clip != null;
            bool editable = clip is { Track.IsLocked: false };

            int pictureCount = RotoSession.RotoSources(_commands.GetTargets()).Count; // only videos and images count: a linked audio clip is not a second subject
            _clipName.Text = clip == null
                ? (pictureCount > 1 ? $"{pictureCount} video / image clips selected: select just one" : "Select a video or image clip")
                : (clip.Asset?.Name ?? clip.Type.ToString()) + (editable ? "" : " (Locked)");

            // The selected clip already has a roto effect: its mask is picked, and when it came from a saved roto effect that effect is opened for fixing
            if (clip != null && !_session.IsPropagating && _session.ResolveActiveMask(clip) is { } picked)
                _session.AutoPick(clip, picked.Ref);

            _overlayButton.IsActive = _session.OverlayVisible;
            _dimBgButton.IsActive = _session.DimBackgroundWhileEditing;
            _dimBgButton.IsEnabled = hasClip;
            _overlayButton.IsEnabled = hasClip;

            _smartBrushSection.IsVisible = hasClip;
            if (_smartBrushSection.IsVisible && clip != null)
            {
                int local = Math.Max(0, _commands.PlayheadFrame - clip.Start);
                bool prop = _session.IsPropagating;
                bool paused = _session.IsPaused;
                bool canPaint = editable && (!prop || paused); // while a run is paused a correction can be painted on the frame it stopped at
                _brushFgBtn.IsActive = !_session.BrushEraser && _session.BrushAdd;
                _brushBgBtn.IsActive = !_session.BrushEraser && !_session.BrushAdd;
                _brushEraseBtn.IsActive = _session.BrushEraser;
                _brushEraseBtn.IsEnabled = canPaint;
                _brushFgBtn.IsEnabled = canPaint;
                _brushBgBtn.IsEnabled = canPaint;
                _brushSizeSlider.Value = _session.BrushSizePx;
                _brushSizeSlider.IsEnabled = canPaint;
                _brushSizeLabel.Text = $"{Math.Round(_session.BrushSizePx)} px";
                _clearStrokesBtn.IsEnabled = canPaint; // always open when painting is possible: it clears the strokes and the matte of this frame
                if (_lastClearEnabled != canPaint)
                {
                    _lastClearEnabled = canPaint;
                    SparkyLogger.Log($"Clear button enabled={canPaint} (editable={editable}, propagating={prop}, paused={paused})", "Clear", "Roto");
                }
                bool hasMask = ActiveTarget() != null;
                _trackBtn.IsEnabled = editable && !prop && hasMask && clip.Type == ClipType.Video;
                var activeTimeline = TimelineContext.Instance.ActiveTimeline;
                bool hasInOut = activeTimeline != null && activeTimeline.WorkAreaIn.HasValue && activeTimeline.WorkAreaOut.HasValue && activeTimeline.WorkAreaOut.Value > activeTimeline.WorkAreaIn.Value;
                _redoBtn.IsEnabled = editable && !prop && hasMask && hasInOut && clip.Type == ClipType.Video;
                _trackBtn.Text = prop ? $"{(paused ? "Paused" : "Rotoscoping")} {Math.Round(_session.PropagateProgress * 100)} %" : _session.Result != null ? "Rotoscope again" : "Rotoscope";
                _rangeBox.IsEnabled = !prop;
                _rangeBox.SelectedIndex = (int)_session.Range;
                _aroundRow.IsVisible = _session.Range == SparkyEdit.Tracking.TrackRange.Around;
                _beforeBox.IsEnabled = !prop;
                _afterBox.IsEnabled = !prop;
                _beforeBox.SelectedIndex = NearestSpan(_session.BeforeSeconds);
                _afterBox.SelectedIndex = NearestSpan(_session.AfterSeconds);

                bool hasResult = _session.Result != null;
                _saveRotoBtn.IsVisible = hasResult;
                _saveRotoBtn.IsEnabled = hasResult && !prop && !_session.ResultSaved;
                _saveRotoBtn.Text = _session.ResultSaved ? "Saved to the Assets panel" : _session.SavedAssetId != null ? "Update roto effect" : "Save as roto effect";
                _newResultBtn.IsVisible = hasResult;
                _newResultBtn.IsEnabled = hasResult && !prop;
                _rotoNote.IsVisible = clip.Type != ClipType.Video;
                _rotoNote.Text = "Paint over the subject to mask this image. Tracking through time only works on video clips.";
                _propRunRow.IsVisible = prop;
                if (paused)
                {
                    _propPauseBtn.Icon = RecordIcons.Play;
                    _propPauseBtn.Text = "Resume";
                }
                else
                {
                    _propPauseBtn.Icon = RecordIcons.Pause;
                    _propPauseBtn.Text = _session.IsPauseRequested ? "Pausing..." : "Pause";
                }
                _propPauseBtn.IsEnabled = prop && !_session.IsPauseRequested;
                _propCancelBtn.IsEnabled = prop;
                _propBar.IsVisible = prop;
                _propBar.Value = _session.PropagateProgress;
                _propStatus.IsVisible = !string.IsNullOrEmpty(_session.PropagateStatus);
                _propStatus.Text = _session.PropagateStatus;
                _propTime.IsVisible = prop;
                _propTime.Text = _session.PropagateTimeText;
                _busyText.IsVisible = _session.IsBusy;
                _busyText.Text = _session.BusyText;
                _busyBar.IsVisible = _session.IsBusy;
                UpdateClock(prop && !paused);
            }

            _shownMasks.Clear();
            var labels = new List<string>();
            int activeIdx = -1;

            if (clip != null)
            {
                List<EffectInstance> masks = RotoSession.GetMasks(clip);
                EffectInstance? active = _session.ResolveActiveMask(clip);
                for (int i = 0; i < masks.Count; i++)
                {
                    EffectInstance m = masks[i];
                    _shownMasks.Add(m);
                    // a mask that was saved as a roto effect carries that card's (unique) name, so the list and the Assets panel agree; a mask not saved yet is "Roto Mask n"
                    string label = $"Roto Mask {i + 1}";
                    if (_session.LinkedAssetOf(clip.Id, m.Ref.Instance) is int linkedId && RotoLibrary.Find(linkedId) is { } card)
                        label = card.Name;
                    labels.Add(label);
                    if (active != null && m.Ref == active.Ref)
                        activeIdx = i;
                }
            }

            // the last entry starts another mask on the same clip (masks cut the picture out together)
            if (clip != null)
            {
                labels.Add("+ New roto mask");
                if (activeIdx < 0)
                    activeIdx = labels.Count - 1;
            }

            _maskBox.ItemsSource = labels;
            _maskBox.SelectedIndex = activeIdx;
            _maskBox.IsEnabled = clip != null && editable && !_session.IsPropagating;

            if (ActiveTarget() is not { } t)
            {
                _enabledToggle.IsEnabled = false;
                _removeMaskButton.IsEnabled = false;
                _editorHost.IsVisible = false;
                return;
            }

            _enabledToggle.IsEnabled = editable;
            _enabledToggle.State = t.Inst.Enabled ? ToggleState.On : ToggleState.Off;
            _removeMaskButton.IsEnabled = editable;
            _editorHost.IsVisible = true;

            bool smooth = ClipEffects.Get(t.Clip.Effects, t.Fx, EffectMask.SmoothKey, t.LocalFrame).X != 0.0;
            _smoothToggle.State = smooth ? ToggleState.On : ToggleState.Off;
            _smoothToggle.IsEnabled = editable;

            bool inv = ClipEffects.Get(t.Clip.Effects, t.Fx, EffectMask.Prefix + "invert", t.LocalFrame).X != 0.0;
            _invertToggle.State = inv ? ToggleState.On : ToggleState.Off;
            _invertToggle.IsEnabled = editable;

            foreach (Action sync in _paramSync)
                sync();
        }
        finally
        {
            _syncing = false;
        }
    }

    private Control BuildParamRow(string key, string label)
    {
        ParamDef def = EffectRegistry.FindParam(RotoMask.DefId, key)
            ?? new ParamDef(key, label, ParamKind.Number, new ParamValue(0), 0, 100);

        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("110,*"),
            ColumnSpacing = 8,
        };

        var text = new TextBlock
        {
            Text = label,
            FontSize = 12,
            Foreground = ThemeColors.Neutral[12],
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(text, 0);
        row.Children.Add(text);

        var field = new ScrubNumberField(def);
        Grid.SetColumn(field, 1);
        row.Children.Add(field);

        WireField(field, key, Components.X, (_, v) => new ParamValue(v), v => v.X);

        _paramSync.Add(() =>
        {
            if (ActiveTarget() is not { } t) return;
            bool editable = t.Clip.Track is { IsLocked: false };
            ParamValue v = ClipEffects.Get(t.Clip.Effects, t.Fx, key, t.LocalFrame);
            field.SetValue(v.X, mixed: false);
            field.IsEnabled = editable;
        });

        return row;
    }

    private void WireField(ScrubNumberField field, string key, Components mask, Func<ParamValue, double, ParamValue> makeValue, Func<ParamValue, double> read)
    {
        field.ScrubStarted += () =>
        {
            if (ActiveTarget() is { } t)
                _commands.BeginScrub([t.Clip], t.Fx, key);
        };
        field.Scrubbed += v =>
        {
            if (ActiveTarget() is not { } t) return;
            ParamValue cur = ClipEffects.Get(t.Clip.Effects, t.Fx, key, t.LocalFrame);
            _commands.UpdateScrub(makeValue(cur, v), mask);
        };
        field.ScrubEnded += commit => _commands.EndScrub(commit);
        field.Committed += v =>
        {
            if (ActiveTarget() is not { } t) return;
            ParamValue cur = ClipEffects.Get(t.Clip.Effects, t.Fx, key, t.LocalFrame);
            _commands.SetParam([t.Clip], t.Fx, key, makeValue(cur, v), mask);
        };
    }

    private static TextBlock Label(string text) => new()
    {
        Text = text.ToUpperInvariant(),
        FontSize = 11,
        FontWeight = FontWeight.SemiBold,
        LetterSpacing = 0.6,
        Foreground = ThemeColors.Neutral[10],
    };

    private static Border Divider() => new()
    {
        Height = 1,
        Background = ThemeColors.Neutral[4],
        Margin = new Thickness(0, 14, 0, 12),
    };
}
