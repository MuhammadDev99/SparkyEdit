namespace SparkyEdit.TransitionControlsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.AssetPanel;
using SparkyEdit.EffectControlsPanel;
using SparkyEdit.Helpers;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TransitionsPanel;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AssetCore = SparkyEdit.AssetPanel.Core;

/// <summary>
/// Shows and edits the settings of the selected timeline transitions: the parameters of their look (the "params" of the .sptrans file, as scrub fields like the
/// effect controls) and the speed curve of the transition (the same curve editor as the keyframe speed curves: how the transition runs from its first to its last frame).
/// The panel never changes the model: every edit goes through <see cref="ITransitionSettingsCommands"/> (one undo step each) and the panel re-reads the transitions when the
/// change comes back through SyncManager. A field drag writes nothing until release; meanwhile <see cref="TransitionLivePreview"/> lets the viewer follow it.
/// It keeps no transition state of its own. Which transitions it shows is decided by the selection on the timeline (a tab, switched by hand like the others).
/// </summary>
public sealed class TransitionControlsPanelControl : Border
{
    private const double CurveHeight = 280;

    private readonly ITransitionSettingsCommands _commands;

    private readonly TextBlock _title;
    private readonly TextBlock _subtitle;
    private readonly TextBlock _emptyTitle;
    private readonly TextBlock _emptyMessage;
    private readonly Border _resetAll;
    private readonly StackPanel _paramHost;
    private readonly TextBlock _paramsHeading;
    private readonly TextBlock _soundHeading;
    private readonly TextBlock _soundHint;
    private readonly StackPanel _soundHost;
    private TransitionParamRowView? _soundRow;
    private TransitionParamRowView? _volumeRow;
    private TransitionParamRowView? _stretchRow;
    private bool _assetPickerPending;
    private bool _assetListOpen;
    private StackPanel? _assetRow;
    private Border? _assetDropdown;
    private TextBlock? _assetDropdownText;
    private Popup? _assetPopup;
    private int? _assetSelectedId;
    private readonly SpeedCurveEditor _curve = new();
    private readonly ScrollViewer _scroll;
    private readonly StackPanel _empty;
    private readonly List<TransitionParamRowView> _rows = [];

    private string _rowsKey = string.Empty;
    private string _targetKey = string.Empty;
    private bool _refreshQueued;
    private bool _dirtyWhileHidden;
    private bool _canResetAll;

    // A field drag in progress (see TransitionLivePreview)
    private IReadOnlyList<Transition>? _scrubTargets;
    private int _scrubIndex;
    private double _scrubValue;
    private bool _scrubMoved;

    public TransitionControlsPanelControl(ITransitionSettingsCommands commands)
    {
        _commands = commands;

        Background = ThemeColors.Neutral[1];
        Focusable = true;
        ClipToBounds = true;

        // A press anywhere in the panel gives it the keyboard: Delete / Ctrl+A must not reach the timeline's clips and transitions
        AddHandler(PointerPressedEvent, (_, _) => SparkyContext.FocusedPanel = AppPanel.TransitionControls, RoutingStrategies.Tunnel, handledEventsToo: true);

        _title = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeColors.Neutral[14],
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _subtitle = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextTrimming = TextTrimming.CharacterEllipsis, IsVisible = false };

        _resetAll = new Border
        {
            Padding = new Thickness(8, 3),
            CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeColors.Neutral[5],
            Background = ThemeColors.Neutral[3],
            Cursor = new Cursor(StandardCursorType.Hand),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = "Reset all", FontSize = 11, Foreground = ThemeColors.Neutral[12] },
        };
        ToolTip.SetTip(_resetAll, "Every parameter back at the transition's default, constant speed");
        _resetAll.PointerPressed += (_, e) =>
        {
            if (!_canResetAll || !e.GetCurrentPoint(_resetAll).Properties.IsLeftButtonPressed)
                return;
            _assetPickerPending = false;
            CloseAssetPicker();
            IReadOnlyList<Transition> targets = _commands.GetTargets();
            if (targets.Count > 0)
                _commands.ResetAll(targets);
            e.Handled = true;
        };

        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(_title);
        titles.Children.Add(_subtitle);

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(10, 8, 10, 8) };
        Grid.SetColumn(titles, 0);
        Grid.SetColumn(_resetAll, 1);
        header.Children.Add(titles);
        header.Children.Add(_resetAll);

        var headerBorder = new Border
        {
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = header,
        };

        _paramsHeading = new TextBlock
        {
            Text = "Parameters",
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeColors.Neutral[11],
            Margin = new Thickness(0, 0, 0, 6),
        };
        _paramHost = new StackPanel { Spacing = 4, Background = Brushes.Transparent };

        // The sound effect of the transition: one dropdown (None / Auto / a sound). Shown for every picture transition, whatever its look.
        _soundHeading = new TextBlock
        {
            Text = "Sound",
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeColors.Neutral[11],
            Margin = new Thickness(0, 14, 0, 6),
            IsVisible = false,
        };
        _soundHint = new TextBlock
        {
            Text = "A sound effect that plays with the transition and is part of the export. Off by default; Auto picks a generated sound, or choose an audio file under 30s from Assets.",
            FontSize = 10,
            Foreground = ThemeColors.Neutral[9],
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6),
            IsVisible = false,
        };
        _soundHost = new StackPanel { Spacing = 4, Background = Brushes.Transparent, IsVisible = false };

        // The speed curve editor of the keyframes, as a card that fills the width (it is only hidden by its own toggle in the effect controls)
        _curve.Width = double.NaN;
        _curve.Height = CurveHeight;
        _curve.HorizontalAlignment = HorizontalAlignment.Stretch;
        _curve.BorderThickness = new Thickness(1);
        _curve.CornerRadius = new CornerRadius(4);
        _curve.Margin = new Thickness(0, 6, 0, 0);
        _curve.IsVisible = true;
        _curve.Committed += curve =>
        {
            IReadOnlyList<Transition> targets = _commands.GetTargets();
            if (targets.Count > 0)
                _commands.SetCurve(targets, curve);
        };

        var curveHeading = new TextBlock
        {
            Text = "Speed",
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeColors.Neutral[11],
            Margin = new Thickness(0, 14, 0, 0),
        };
        var curveHint = new TextBlock
        {
            Text = "How the transition runs from its first to its last frame. Straight line = constant speed.",
            FontSize = 10,
            Foreground = ThemeColors.Neutral[9],
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
        };

        var content = new StackPanel { Margin = new Thickness(10, 10, 10, 14), Background = Brushes.Transparent };
        content.Children.Add(_paramsHeading);
        content.Children.Add(_paramHost);
        content.Children.Add(_soundHeading);
        content.Children.Add(_soundHint);
        content.Children.Add(_soundHost);
        content.Children.Add(curveHeading);
        content.Children.Add(curveHint);
        content.Children.Add(_curve);

        _scroll = new ScrollViewer { HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, Content = content };

        _emptyTitle = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeColors.Neutral[12],
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _emptyMessage = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeColors.Neutral[10],
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _empty = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24),
            IsHitTestVisible = false,
            Children = { _emptyTitle, _emptyMessage },
        };

        var body = new Grid();
        body.Children.Add(_scroll);
        body.Children.Add(_empty);

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Grid.SetRow(headerBorder, 0);
        Grid.SetRow(body, 1);
        root.Children.Add(headerBorder);
        root.Children.Add(body);
        Child = root;

        ApplyModel(TransitionPanelModel.Empty(TransitionPanelMode.NothingSelected), []);
    }

    // =========================================================================
    // LIFETIME
    // =========================================================================

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SyncManager.Instance.StateChangeApplied += OnStateChange;
        SessionManager.Instance.Updated += OnSessionChanged;
        SessionManager.Instance.Ended += OnSessionChanged;
        SessionManager.Instance.Cancelled += OnSessionChanged;
        TimelineContext.Instance.ActiveTimelineChanged += QueueRefresh;
        SparkyContext.ActiveProjectChanged += QueueRefresh;
        AssetCore.Instance.PoolChanged += OnAssetPoolChanged;
        AssetCore.Instance.Progress += OnAssetProgress;
        QueueRefresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        SyncManager.Instance.StateChangeApplied -= OnStateChange;
        SessionManager.Instance.Updated -= OnSessionChanged;
        SessionManager.Instance.Ended -= OnSessionChanged;
        SessionManager.Instance.Cancelled -= OnSessionChanged;
        TimelineContext.Instance.ActiveTimelineChanged -= QueueRefresh;
        SparkyContext.ActiveProjectChanged -= QueueRefresh;
        AssetCore.Instance.PoolChanged -= OnAssetPoolChanged;
        AssetCore.Instance.Progress -= OnAssetProgress;
        AbortScrub();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnAssetPoolChanged() => Dispatcher.UIThread.Post(QueueRefresh);

    private void OnAssetProgress(AssetsProgressUpdate update)
    {
        if (!update.Finished && !update.AssetProgressUpdates.Any(u => u.Asset is AudioAsset && (u.Status == AssetStatus.Ready || u.Usable)))
            return;
        Dispatcher.UIThread.Post(QueueRefresh);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        // The tab was switched away in the middle of a drag: drop the preview. Shown again: catch up with whatever changed meanwhile.
        if (change.Property == IsVisibleProperty && !IsVisible)
            AbortScrub();
        if (change.Property == IsVisibleProperty && IsVisible && _dirtyWhileHidden)
            QueueRefresh();
    }

    /// <summary>The playhead is being scrubbed on the timeline: only the view state moves until release, so the curve's red line follows from here.</summary>
    private void OnSessionChanged(ISession session)
    {
        if (session is TimelineScrubSession)
            QueueRefresh();
    }

    private void OnStateChange(StateChange change)
    {
        // A transition selected / edited / resized / added / deleted (also undo / redo), the playhead moving (the curve shows where it is), a lock change, a timeline switch
        if (change.UpdatedTransitions.Count > 0 || change.AddedTransitions.Count > 0 || change.DeletedTransitions.Count > 0
            || change.UpdatedTracks.Count > 0 || change.AddedTimelines.Count > 0 || change.DeletedTimelines.Count > 0
            || change.UpdatedTimelines.Count > 0)
            QueueRefresh();
    }

    /// <summary>Coalesced: at most one refresh per UI tick, however many changes arrive.</summary>
    private void QueueRefresh()
    {
        if (_refreshQueued)
            return;
        _refreshQueued = true;
        Dispatcher.UIThread.Post(
            () =>
            {
                _refreshQueued = false;
                using var selectLogRefresh = SelectLog.Begin("TransitionControls.Refresh (posted)");
                Refresh();
            },
            DispatcherPriority.Render
        );
    }

    private void Refresh()
    {
        if (!IsVisible || VisualRoot == null)
        {
            _dirtyWhileHidden = true;
            return;
        }
        _dirtyWhileHidden = false;

        bool hasProject = TimelineContext.Instance.ActiveTimeline != null;
        IReadOnlyList<Transition> targets = hasProject ? _commands.GetTargets() : [];
        ApplyModel(TransitionModelBuilder.Build(targets, _commands.PlayheadFrame, hasProject), targets);
    }

    // =========================================================================
    // SHOWING A MODEL
    // =========================================================================

    private void ApplyModel(TransitionPanelModel model, IReadOnlyList<Transition> targets)
    {
        bool ready = model.Mode == TransitionPanelMode.Ready;
        _scroll.IsVisible = ready;
        _empty.IsVisible = !ready;
        _resetAll.IsVisible = ready;

        if (!ready)
        {
            _emptyTitle.Text = model.Mode == TransitionPanelMode.NoProject ? "No project open" : "No transition selected";
            _emptyMessage.Text = model.Mode == TransitionPanelMode.NoProject
                ? "Open or create a project to edit transitions."
                : "Select a transition on the timeline to change its parameters and its speed curve.";
            _title.Text = "Transition Controls";
            _subtitle.IsVisible = false;
            _targetKey = string.Empty;
            _assetPickerPending = false;
            CloseAssetPicker();
            _curve.ShowEmpty();
            return;
        }

        _title.Text = model.Title;
        _subtitle.Text = model.Subtitle;
        _subtitle.IsVisible = !string.IsNullOrEmpty(model.Subtitle);

        _canResetAll = model.HasChanges;
        _resetAll.Opacity = model.HasChanges ? 1.0 : 0.4;
        _resetAll.Cursor = new Cursor(model.HasChanges ? StandardCursorType.Hand : StandardCursorType.Arrow);

        string key = string.Join(",", targets.Select(t => t.Id));
        bool targetChanged = key != _targetKey;
        if (targetChanged)
        {
            _assetPickerPending = false;
            CloseAssetPicker();
        }

        ShowParams(model);
        ShowSound(model);

        // The curve editor: a new selection starts it over (also ends a drag in it); the same selection only follows the model (a drag in progress is left alone)
        if (targetChanged)
        {
            _targetKey = key;
            _curve.Present(model.Curve, model.PlayheadU, model.CurveMixed);
        }
        else
        {
            _curve.Update(model.Curve, model.PlayheadU, model.CurveMixed);
        }
    }

    private void ShowParams(TransitionPanelModel model)
    {
        _paramsHeading.IsVisible = model.Params.Count > 0;

        // Rebuild the rows only when the look changed (other names / ranges); otherwise the fields just take the new values (a field being dragged ignores them)
        string rowsKey = string.Join("|", model.Params.Select(p => FormattableString.Invariant($"{p.Index}:{p.Name}:{p.Kind}:{p.Min}:{p.Max}:{p.Step}:{p.Unit}:{(p.Choices == null ? string.Empty : string.Join(",", p.Choices))}")));
        if (rowsKey != _rowsKey)
        {
            AbortScrub();
            _rowsKey = rowsKey;
            _rows.Clear();
            _paramHost.Children.Clear();
            foreach (TransitionParamRow row in model.Params)
            {
                var view = new TransitionParamRowView(row, this);
                _rows.Add(view);
                _paramHost.Children.Add(view);
            }
        }

        for (int i = 0; i < _rows.Count && i < model.Params.Count; i++)
            _rows[i].Show(model.Params[i]);
    }

    /// <summary>The Sound row exists while the selection is picture transitions only; its row view is made once (the choices never change), then only takes the new value.</summary>
    private void ShowSound(TransitionPanelModel model)
    {
        TransitionParamRow? row = model.Sound;
        _soundHeading.IsVisible = row != null;
        _soundHint.IsVisible = row != null;
        _soundHost.IsVisible = row != null;
        if (row == null)
        {
            _soundRow = null;
            _volumeRow = null;
            _stretchRow = null;
            _assetRow = null;
            _assetDropdown = null;
            _assetDropdownText = null;
            _assetPopup = null;
            _soundHost.Children.Clear();
            return;
        }

        if (_soundRow == null)
        {
            _soundRow = new TransitionParamRowView(row, this);
            _soundHost.Children.Add(_soundRow);
        }

        EnsureAssetRow();

        if (model.SoundVolume is { } volume)
        {
            if (_volumeRow == null)
            {
                _volumeRow = new TransitionParamRowView(volume, this);
                _soundHost.Children.Add(_volumeRow);
            }
            _volumeRow.Show(volume);
        }

        bool modelIsAsset = !row.Mixed && (int)Math.Round(row.Value) == TransitionSfx.ChooseFromAssetsChoice;
        if (modelIsAsset)
            _assetPickerPending = false;
        bool showAssetRow = _assetPickerPending || modelIsAsset;

        // "Stretch with transition length": only for an audio-asset sound (the generated sounds are always made as long as the transition)
        if (model.SoundStretch is { } stretch)
        {
            if (_stretchRow == null)
            {
                _stretchRow = new TransitionParamRowView(stretch, this);
                _soundHost.Children.Add(_stretchRow);
            }
            _stretchRow.IsVisible = modelIsAsset;
            _stretchRow.Show(stretch);
        }

        _soundRow.Show(_assetPickerPending ? row with { Value = TransitionSfx.ChooseFromAssetsChoice, Mixed = false, IsOverridden = true } : row);
        ShowAssetRow(showAssetRow, model);
    }

    /// <summary>One audio file of the picker: what the list needs and nothing else, so thousands of them stay cheap.</summary>
    private sealed record AudioPick(int Id, string Name, TimeSpan Duration);

    private void EnsureAssetRow()
    {
        if (_assetRow != null)
            return;

        _assetDropdownText = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeColors.Neutral[13],
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(6, 0),
        };
        var chevron = new TextBlock
        {
            Text = "\u25BE",
            FontSize = 11,
            Foreground = ThemeColors.Neutral[10],
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        };
        var inner = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(_assetDropdownText, 0);
        Grid.SetColumn(chevron, 1);
        inner.Children.Add(_assetDropdownText);
        inner.Children.Add(chevron);

        _assetDropdown = new Border
        {
            Height = 22,
            CornerRadius = new CornerRadius(3),
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.Hand),
            VerticalAlignment = VerticalAlignment.Center,
            Child = inner,
        };

        // The list floats over the panel (a popup under the dropdown): opening it never moves the rows below it
        _assetPopup = new Popup
        {
            PlacementTarget = _assetDropdown,
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            IsLightDismissEnabled = true,
            WindowManagerAddShadowHint = false,
        };
        _assetPopup.Closed += (_, _) =>
        {
            _assetListOpen = false;
            if (_assetDropdown != null)
                _assetDropdown.BorderBrush = ThemeColors.Neutral[5];
        };

        _assetDropdown.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(_assetDropdown).Properties.IsLeftButtonPressed)
                return;
            e.Handled = true;
            if (_assetPopup.IsOpen)
                CloseAssetPicker();
            else
            {
                _assetListOpen = true;
                OpenAssetPicker();
            }
        };

        var label = new TextBlock
        {
            Text = "Audio asset",
            FontSize = 11,
            Foreground = ThemeColors.Neutral[12],
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        ToolTip.SetTip(label, "Audio asset (< 30s)");

        var top = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("110,*,22"),
            MinHeight = 26,
        };
        Grid.SetColumn(label, 0);
        Grid.SetColumn(_assetDropdown, 1);
        Grid.SetColumn(_assetPopup, 1);
        top.Children.Add(label);
        top.Children.Add(_assetDropdown);
        top.Children.Add(_assetPopup);

        _assetRow = new StackPanel { IsVisible = false };
        _assetRow.Children.Add(top);
        _soundHost.Children.Add(_assetRow);
    }

    private void CloseAssetPicker()
    {
        _assetListOpen = false;
        if (_assetPopup != null)
            _assetPopup.IsOpen = false;
    }

    private void ShowAssetRow(bool visible, TransitionPanelModel model)
    {
        if (_assetRow == null || _assetDropdown == null || _assetDropdownText == null || _assetPopup == null)
            return;

        _assetRow.IsVisible = visible;
        _assetSelectedId = model.SoundAssetMixed ? null : model.SoundAssetId;
        if (!visible)
        {
            _assetPopup.IsOpen = false;
            return;
        }

        _assetDropdown.BorderBrush = _assetListOpen || _assetPopup.IsOpen ? ThemeColors.Primary[8] : ThemeColors.Neutral[5];

        if (model.SoundAssetMixed)
        {
            _assetDropdownText.Text = "\u2014";
            _assetDropdownText.Foreground = ThemeColors.Neutral[13];
            ToolTip.SetTip(_assetDropdown, null);
        }
        else if (model.SoundAssetId is int assetId)
        {
            if (AssetCore.Instance.FindById(assetId) is AudioAsset audio)
            {
                TimeSpan dur = AudioDurationOf(audio);
                _assetDropdownText.Text = audio.Name;
                _assetDropdownText.Foreground = ThemeColors.Neutral[13];
                ToolTip.SetTip(_assetDropdown, dur > TimeSpan.Zero ? $"{audio.Name} ({FormatShortDuration(dur)})" : audio.Name);
            }
            else
            {
                _assetDropdownText.Text = "Missing audio asset";
                _assetDropdownText.Foreground = ThemeColors.Neutral[9];
                ToolTip.SetTip(_assetDropdown, "The selected audio asset is no longer in the project.");
            }
        }
        else
        {
            _assetDropdownText.Text = "Select an audio file...";
            _assetDropdownText.Foreground = ThemeColors.Neutral[9];
            ToolTip.SetTip(_assetDropdown, null);
        }

        // Asked to open (the user picked "Choose from assets", or clicked the dropdown) but not open yet: open it once the row is laid out
        if (_assetListOpen && !_assetPopup.IsOpen)
            Dispatcher.UIThread.Post(OpenAssetPicker);
    }

    /// <summary>
    /// The audio picker: a popup with a search box over a virtualised list, so a project with thousands of audio files stays fast (only the rows on screen are built, and
    /// typing filters the whole list: every word has to be in the name). Enter takes the first match (or the highlighted one), Down moves into the list, Escape closes.
    /// </summary>
    private void OpenAssetPicker()
    {
        if (!_assetListOpen || _assetPopup == null || _assetDropdown == null || _assetPopup.IsOpen)
            return;

        var all = new List<AudioPick>();
        foreach (AudioAsset audio in AssetCore.Instance.GetProjectItems().Audios)
        {
            TimeSpan dur = AudioDurationOf(audio);
            if (TransitionSfx.IsEligibleAssetDuration(dur))
                all.Add(new AudioPick(audio.Id, audio.Name, dur));
        }

        all.Sort((x, y) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(x.Name, y.Name);
            return cmp != 0 ? cmp : x.Id.CompareTo(y.Id);
        });

        int? currentId = _assetSelectedId;
        List<AudioPick> shown = all;
        bool filling = false;
        Popup popup = _assetPopup;

        var search = new TextBox { Watermark = "Search audio assets", FontSize = 11, MinHeight = 24, Margin = new Thickness(4) };
        var list = new ListBox { MaxHeight = 260, FontSize = 11, Background = Brushes.Transparent };
        list.ItemTemplate = new FuncDataTemplate<AudioPick>((pick, _) =>
        {
            // Avalonia builds the template with no item while it clears a recycled row (the list is refilled on every keystroke): nothing to show then
            if (pick == null)
                return new Panel();

            var name = new TextBlock
            {
                Text = pick.Name,
                FontSize = 11,
                Foreground = ThemeColors.Neutral[13],
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var duration = new TextBlock
            {
                Text = FormatShortDuration(pick.Duration),
                FontSize = 10,
                Foreground = ThemeColors.Neutral[9],
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
            };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            Grid.SetColumn(duration, 1);
            row.Children.Add(name);
            row.Children.Add(duration);
            ToolTip.SetTip(row, $"{pick.Name} ({FormatShortDuration(pick.Duration)})");
            return row;
        });

        var message = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[9], TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 4), IsVisible = false };
        var count = new TextBlock { FontSize = 10, Foreground = ThemeColors.Neutral[9], Margin = new Thickness(8, 2, 8, 4) };

        void Fill()
        {
            filling = true;
            string filter = search.Text?.Trim() ?? string.Empty;
            if (filter.Length == 0)
                shown = all;
            else
            {
                shown = new List<AudioPick>();
                foreach (AudioPick pick in all)
                {
                    if (PanelSearch.Matches(filter, pick.Name, string.Empty))
                        shown.Add(pick);
                }
            }

            list.ItemsSource = shown;
            int selected = currentId is int id ? shown.FindIndex(p => p.Id == id) : -1;
            list.SelectedIndex = selected;
            if (selected >= 0)
                list.ScrollIntoView(selected);

            list.IsVisible = shown.Count > 0;
            message.IsVisible = shown.Count == 0;
            message.Text = all.Count == 0 ? "No audio files under 30s in Assets." : PanelSearch.NoMatchText(filter);
            count.IsVisible = all.Count > 0;
            count.Text = shown.Count == all.Count
                ? string.Create(CultureInfo.InvariantCulture, $"{all.Count:N0} audio files under 30s")
                : string.Create(CultureInfo.InvariantCulture, $"{shown.Count:N0} of {all.Count:N0}");
            filling = false;
        }

        void Pick(AudioPick pick)
        {
            _assetPickerPending = false;
            popup.IsOpen = false;
            IReadOnlyList<Transition> targets = _commands.GetTargets();
            if (targets.Count > 0)
                _commands.SetSound(targets, TransitionSfx.AssetSound(pick.Id));
        }

        list.SelectionChanged += (_, _) =>
        {
            if (!filling && list.SelectedItem is AudioPick pick)
                Pick(pick);
        };
        search.TextChanged += (_, _) => Fill();
        search.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                CloseAssetPicker();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                if (shown.Count > 0)
                    Pick(list.SelectedItem as AudioPick ?? shown[0]);
                e.Handled = true;
            }
            else if (e.Key == Key.Down && shown.Count > 0)
            {
                list.Focus();
                e.Handled = true;
            }
        };

        var panel = new StackPanel { Width = Math.Max(260, _assetDropdown.Bounds.Width) };
        panel.Children.Add(search);
        panel.Children.Add(list);
        panel.Children.Add(message);
        panel.Children.Add(count);
        popup.Child = new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Child = panel,
        };

        Fill();
        _assetDropdown.BorderBrush = ThemeColors.Primary[8];
        popup.IsOpen = true;
        Dispatcher.UIThread.Post(() => search.Focus());
    }

    private static TimeSpan AudioDurationOf(AudioAsset audio)
    {
        TimeSpan dur = audio.Metadata?.Duration ?? TimeSpan.Zero;
        if (dur <= TimeSpan.Zero && audio.ProxyMetadata != null)
            dur = audio.ProxyMetadata.Duration;
        return dur;
    }

    private static string FormatShortDuration(TimeSpan duration) =>
        duration.TotalSeconds < 10.0
            ? string.Create(CultureInfo.InvariantCulture, $"{duration.TotalSeconds:0.0}s")
            : string.Create(CultureInfo.InvariantCulture, $"{Math.Round(duration.TotalSeconds):0}s");

    // =========================================================================
    // EDITS (from the rows)
    // =========================================================================

    private void CommitParam(int index, double value)
    {
        IReadOnlyList<Transition> targets = _commands.GetTargets();
        if (targets.Count == 0)
            return;
        if (index == TransitionSfx.RowIndex) // the Sound row is not a shader parameter
        {
            int choice = (int)Math.Round(value);
            if (choice == TransitionSfx.ChooseFromAssetsChoice)
            {
                _assetPickerPending = true;
                _assetListOpen = true;
                Refresh();
                return;
            }
            _assetPickerPending = false;
            CloseAssetPicker();
            _commands.SetSound(targets, TransitionSfx.SoundOfChoice(choice));
        }
        else if (index == TransitionSfx.VolumeRowIndex)
            _commands.SetSoundVolume(targets, value);
        else if (index == TransitionSfx.StretchRowIndex)
            _commands.SetSoundStretch(targets, value >= 0.5);
        else
            _commands.SetParam(targets, index, value);
    }

    private void ResetParam(int index)
    {
        IReadOnlyList<Transition> targets = _commands.GetTargets();
        if (targets.Count == 0)
            return;
        if (index == TransitionSfx.RowIndex)
        {
            _assetPickerPending = false;
            CloseAssetPicker();
            _commands.SetSound(targets, null); // back to None, the default
        }
        else if (index == TransitionSfx.VolumeRowIndex)
            _commands.SetSoundVolume(targets, TransitionSettings.DefaultSoundVolume);
        else if (index == TransitionSfx.StretchRowIndex)
            _commands.SetSoundStretch(targets, false);
        else
            _commands.ResetParam(targets, index);
    }

    private void BeginScrub(int index)
    {
        _scrubTargets = _commands.GetTargets();
        _scrubIndex = index;
        _scrubMoved = false;
    }

    private void Scrub(double value)
    {
        if (_scrubTargets is not { Count: > 0 } targets)
            return;
        _scrubValue = value;
        _scrubMoved = true;

        var ids = new List<int>(targets.Count);
        var settings = new List<TransitionSettings?>(targets.Count);
        foreach (Transition tr in targets)
        {
            ids.Add(tr.Id);
            settings.Add(TransitionSettingsMath.WithParam(TransitionSettingsMath.DefinitionOf(tr), tr.Settings, _scrubIndex, value));
        }
        TransitionLivePreview.Set(ids, settings); // the viewer redraws with it (its frame signature changes)
    }

    private void EndScrub(bool commit)
    {
        IReadOnlyList<Transition>? targets = _scrubTargets;
        _scrubTargets = null;
        if (commit && _scrubMoved && targets is { Count: > 0 })
        {
            if (_scrubIndex == TransitionSfx.VolumeRowIndex)
                _commands.SetSoundVolume(targets, _scrubValue); // one undo step
            else
                _commands.SetParam(targets, _scrubIndex, _scrubValue); // one undo step
        }
        TransitionLivePreview.Clear();
        QueueRefresh();
    }

    /// <summary>Forgets a drag without writing it.</summary>
    private void AbortScrub()
    {
        if (_scrubTargets == null)
            return;
        _scrubTargets = null;
        TransitionLivePreview.Clear();
    }

    // =========================================================================
    // ONE PARAMETER ROW: the control that fits its kind
    //   Slider    [label] [slider ............] [number] [reset]
    //   Number    [label] [number .............] [reset]
    //   Checkbox  [label] [box] .................. [reset]
    //   Dropdown  [label] [current choice  v] .... [reset]   (the list opens INLINE under the row: the native viewer would cover a popup)
    // =========================================================================

    private sealed class TransitionParamRowView : StackPanel
    {
        private readonly int _index;
        private readonly TransitionParamKind _kind;
        private readonly IReadOnlyList<string>? _choices;
        private readonly ResetIconButton _reset;

        private TransitionSliderField? _slider;
        private ScrubNumberField? _number;
        private CheckStateButton? _check;
        private SparkyToggle? _pill;
        private Border? _dropdown;
        private TextBlock? _dropdownText;
        private StackPanel? _list;
        private readonly List<Border> _items = [];

        private bool _updating;
        private bool _open;
        private int _selected = -1;
        private bool _mixed;

        public TransitionParamRowView(TransitionParamRow row, TransitionControlsPanelControl owner)
        {
            _index = row.Index;
            _kind = row.Kind;
            _choices = row.Choices;

            var top = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions(_kind == TransitionParamKind.Slider ? "110,*,58,22" : row.Index == TransitionSfx.StretchRowIndex ? "Auto,*,22" : "110,*,22"),
                MinHeight = 26,
            };

            var label = new TextBlock
            {
                Text = row.Name,
                FontSize = 11,
                Foreground = ThemeColors.Neutral[12],
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            ToolTip.SetTip(label, row.Name);
            Grid.SetColumn(label, 0);
            top.Children.Add(label);

            int resetColumn = _kind == TransitionParamKind.Slider ? 3 : 2;

            switch (_kind)
            {
                case TransitionParamKind.Slider:
                    _slider = new TransitionSliderField(row.Min, row.Max, row.Step, row.Default);
                    _slider.ScrubStarted += () => owner.BeginScrub(_index);
                    _slider.Scrubbed += v =>
                    {
                        _number?.SetValue(v, false);
                        owner.Scrub(v);
                    };
                    _slider.ScrubEnded += owner.EndScrub;
                    Grid.SetColumn(_slider, 1);
                    top.Children.Add(_slider);

                    _number = BuildNumber(row, owner);
                    Grid.SetColumn(_number, 2);
                    _number.Margin = new Thickness(6, 0, 0, 0);
                    top.Children.Add(_number);
                    break;

                case TransitionParamKind.Checkbox when row.Index == TransitionSfx.StretchRowIndex:
                    // The sound's "stretch" switch is the pill toggle (a long label, so its column is as wide as the text)
                    _pill = new SparkyToggle { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(12, 0, 0, 0) };
                    _pill.StateChanged += state =>
                    {
                        if (!_updating)
                            owner.CommitParam(_index, state == ToggleState.On ? 1 : 0);
                    };
                    Grid.SetColumn(_pill, 1);
                    top.Children.Add(_pill);
                    break;

                case TransitionParamKind.Checkbox:
                    _check = new CheckStateButton { HorizontalAlignment = HorizontalAlignment.Left };
                    _check.StateChanged += state =>
                    {
                        if (!_updating)
                            owner.CommitParam(_index, state == ToggleState.On ? 1 : 0);
                    };
                    Grid.SetColumn(_check, 1);
                    top.Children.Add(_check);
                    break;

                case TransitionParamKind.Dropdown:
                    _dropdownText = new TextBlock
                    {
                        FontSize = 11,
                        Foreground = ThemeColors.Neutral[13],
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        Margin = new Thickness(6, 0),
                    };
                    var chevron = new TextBlock
                    {
                        Text = "\u25BE",
                        FontSize = 11,
                        Foreground = ThemeColors.Neutral[10],
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 6, 0),
                    };
                    var inner = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                    Grid.SetColumn(_dropdownText, 0);
                    Grid.SetColumn(chevron, 1);
                    inner.Children.Add(_dropdownText);
                    inner.Children.Add(chevron);
                    _dropdown = new Border
                    {
                        Height = 22,
                        CornerRadius = new CornerRadius(3),
                        Background = ThemeColors.Neutral[3],
                        BorderBrush = ThemeColors.Neutral[5],
                        BorderThickness = new Thickness(1),
                        Cursor = new Cursor(StandardCursorType.Hand),
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = inner,
                    };
                    _dropdown.PointerPressed += (_, e) =>
                    {
                        if (!e.GetCurrentPoint(_dropdown).Properties.IsLeftButtonPressed)
                            return;
                        SetOpen(!_open);
                        e.Handled = true;
                    };
                    Grid.SetColumn(_dropdown, 1);
                    top.Children.Add(_dropdown);

                    BuildList(owner);
                    break;

                default: // Number
                    _number = BuildNumber(row, owner);
                    Grid.SetColumn(_number, 1);
                    top.Children.Add(_number);
                    break;
            }

            _reset = new ResetIconButton("Reset " + row.Name + " to its default", "Reset " + row.Name + " to its default");
            _reset.Click += () => owner.ResetParam(_index);
            Grid.SetColumn(_reset, resetColumn);
            top.Children.Add(_reset);

            Children.Add(top);
            if (_list != null)
                Children.Add(_list);
        }

        private ScrubNumberField BuildNumber(TransitionParamRow row, TransitionControlsPanelControl owner)
        {
            double range = Math.Abs(row.Max - row.Min);
            int decimals = row.Step >= 1 ? 0 : row.Step > 0 ? 2 : range < 10 ? 2 : range < 200 ? 1 : 0;
            var def = new ParamDef(
                "transition" + row.Index,
                row.Name,
                ParamKind.Number,
                new ParamValue(row.Default),
                Min: Math.Min(row.Min, row.Max),
                Max: Math.Max(row.Min, row.Max),
                Step: row.Step > 0 ? row.Step : range > 0 ? range / 300.0 : 0.01,
                Unit: row.Unit,
                Decimals: decimals,
                Animatable: false
            );
            var field = new ScrubNumberField(def);
            field.ScrubStarted += () => owner.BeginScrub(_index);
            field.Scrubbed += v =>
            {
                _slider?.SetValue(v, false);
                owner.Scrub(v);
            };
            field.ScrubEnded += owner.EndScrub;
            field.Committed += v => owner.CommitParam(_index, v);
            return field;
        }

        /// <summary>The choices, one line each, under the row (hidden until the dropdown is clicked).</summary>
        private void BuildList(TransitionControlsPanelControl owner)
        {
            _list = new StackPanel { Margin = new Thickness(110, 2, 22, 4), IsVisible = false, Background = ThemeColors.Neutral[2] };
            for (int i = 0; i < (_choices?.Count ?? 0); i++)
            {
                int choice = i;
                var text = new TextBlock
                {
                    Text = _choices![i],
                    FontSize = 11,
                    Foreground = ThemeColors.Neutral[13],
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0),
                };
                var item = new Border { Height = 22, Cursor = new Cursor(StandardCursorType.Hand), Background = Brushes.Transparent, Child = text };
                item.PointerEntered += (_, _) => item.Background = ThemeColors.Neutral[4];
                item.PointerExited += (_, _) => PaintItem(choice);
                item.PointerPressed += (_, e) =>
                {
                    if (!e.GetCurrentPoint(item).Properties.IsLeftButtonPressed)
                        return;
                    SetOpen(false);
                    owner.CommitParam(_index, choice);
                    e.Handled = true;
                };
                _items.Add(item);
                _list.Children.Add(item);
            }
        }

        private void PaintItem(int i)
        {
            if (i < 0 || i >= _items.Count)
                return;
            bool on = !_mixed && i == _selected;
            _items[i].Background = on ? new SolidColorBrush(ThemeColors.Primary[8].Color, 0.25) : Brushes.Transparent;
        }

        private void SetOpen(bool open)
        {
            _open = open;
            if (_list != null)
                _list.IsVisible = open;
            if (_dropdown != null)
                _dropdown.BorderBrush = open ? ThemeColors.Primary[8] : ThemeColors.Neutral[5];
        }

        public void Show(TransitionParamRow row)
        {
            _mixed = row.Mixed;
            _reset.CanReset = row.IsOverridden || row.Mixed;

            _slider?.SetValue(row.Value, row.Mixed);
            _number?.SetValue(row.Value, row.Mixed);

            if (_check != null)
            {
                _updating = true;
                _check.State = row.Mixed ? ToggleState.Mixed : row.Value >= 0.5 ? ToggleState.On : ToggleState.Off;
                _updating = false;
            }

            if (_pill != null)
            {
                _updating = true;
                _pill.State = row.Mixed ? ToggleState.Mixed : row.Value >= 0.5 ? ToggleState.On : ToggleState.Off;
                _updating = false;
            }

            if (_dropdownText != null)
            {
                _selected = (int)Math.Round(row.Value);
                _dropdownText.Text = row.Mixed ? "\u2014" : _choices != null && _selected >= 0 && _selected < _choices.Count ? _choices[_selected] : string.Empty;
                for (int i = 0; i < _items.Count; i++)
                    PaintItem(i);
            }
        }
    }
}
