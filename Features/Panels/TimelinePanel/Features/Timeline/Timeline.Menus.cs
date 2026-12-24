namespace SparkyEdit.TimelinePanel.Features;

using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>
/// Builds every timeline context menu in one place: ruler, empty lane space, marker flag and clip.
/// Items are grouped by separators, carry their shortcut as a hint, and are disabled (not hidden) when they do not
/// apply, so the layout stays stable. Only commands that are implemented are offered.
/// </summary>
internal static class TimelineMenus
{
    private static ContextMenuOption Item(string text, Action action, string? shortcut = null, bool enabled = true) =>
        new()
        {
            Text = text,
            OnSelected = action,
            Shortcut = shortcut,
            IsEnabled = enabled,
        };

    private static ContextMenuOption Sep => ContextMenuOption.Separator;

    /// <summary>The hint of a timeline action as it is bound right now (the user may have changed it).</summary>
    private static string? H(ShortcutAction action) => ShortcutRegistry.Timeline.HintFor(action);

    private static ContextMenuOption SnappingItem(ITimelineCommands commands) =>
        Item(TimelineContext.Instance.IsSnapping ? "Disable Snapping" : "Enable Snapping", commands.ToggleSnapping, H(ShortcutAction.ToggleSnapping));

    private static ContextMenuOption SelectTypeItem(ITimelineCommands commands) =>
        Item(TimelineInput.NextSelectType(TimelineContext.Instance.SelectType) switch
        {
            TimelineSelectType.FullClip => "Select Type: Full Clips",
            TimelineSelectType.ClipEdges => "Select Type: Clip Edges",
            TimelineSelectType.Gap => "Select Type: Gaps",
            _ => "Select Type: Cuts",
        }, commands.ToggleSelectType, H(ShortcutAction.ToggleSelectType));

    // =====================================================================
    // Ruler
    // =====================================================================

    public static void ShowRuler(UIPoint at)
    {
        Timeline timeline = TimelineContext.Instance.ActiveTimeline!;
        ITimelineCommands commands = TimelineCommands.Instance;
        IMarkerCommands markers = MarkerCommands.Instance;

        bool hasIn = timeline.WorkAreaIn != null;
        bool hasOut = timeline.WorkAreaOut != null;
        bool anyMarkers = timeline.Markers.Count > 0;

        List<ContextMenuOption> options =
        [
            Item("Add Marker at Playhead", markers.Add, H(ShortcutAction.AddMarker)),
            Item("Paste Markers at Playhead", markers.Paste, H(ShortcutAction.Paste), MarkerCommands.HasClipboard),
            Item("Select All Markers", markers.SelectAll, H(ShortcutAction.SelectAll), anyMarkers),
            Item("Previous Marker", markers.GoToPrevious, null, anyMarkers),
            Item("Next Marker", markers.GoToNext, null, anyMarkers),
            Item("Clear Markers", markers.Clear, null, anyMarkers),
            Sep,
            Item("Set In at Playhead", commands.MarkIn, H(ShortcutAction.MarkIn)),
            Item("Set Out at Playhead", commands.MarkOut, H(ShortcutAction.MarkOut)),
            Item("Clear In", commands.ClearIn, null, hasIn),
            Item("Clear Out", commands.ClearOut, null, hasOut),
            Item("Clear In and Out", commands.ClearInOut, H(ShortcutAction.ClearInOut), hasIn || hasOut),
            Item("Lift", commands.Lift, H(ShortcutAction.Lift), hasIn && hasOut),
            Item("Extract", commands.Extract, H(ShortcutAction.Extract), hasIn && hasOut),
            Sep,
            Item("Zoom In", commands.ZoomIn, H(ShortcutAction.ZoomIn)),
            Item("Zoom Out", commands.ZoomOut, H(ShortcutAction.ZoomOut)),
            Item("Zoom to Fit", commands.ZoomToFit, H(ShortcutAction.ZoomToFit)),
            SnappingItem(commands),
            SelectTypeItem(commands),
        ];

        ContextMenuPortal.Instance.Show(at, options);
    }

    // =====================================================================
    // Empty lane space / gap
    // =====================================================================

    public static void ShowCanvas(UIPoint at)
    {
        Timeline timeline = TimelineContext.Instance.ActiveTimeline!;
        ITimelineCommands commands = TimelineCommands.Instance;
        IClipCommands clips = ClipCommands.Instance;
        IMarkerCommands markers = MarkerCommands.Instance;

        List<ContextMenuOption> options =
        [
            Item("Paste at Playhead", clips.Paste, H(ShortcutAction.Paste)),
            Item("Select All", clips.SelectAll, H(ShortcutAction.SelectAll)),
            Sep,
            Item("Add Marker at Playhead", markers.Add, H(ShortcutAction.AddMarker)),
            Item("Close All Gaps", commands.CloseAllGaps, null, TimelineEditor.Gaps.GetAll().Count > 0),
            Sep,
            Item("Sequence Settings...", commands.SequenceSettings),
            Sep,
            Item("Zoom to Fit", commands.ZoomToFit, H(ShortcutAction.ZoomToFit)),
            SnappingItem(commands),
            SelectTypeItem(commands),
        ];

        ContextMenuPortal.Instance.Show(at, options);
    }

    // =====================================================================
    // Cut
    // =====================================================================

    public static void ShowCut(UIPoint at)
    {
        ITimelineCommands commands = TimelineCommands.Instance;
        bool several = TimelineEditor.Cuts.GetSelected().Count > 1;

        List<ContextMenuOption> options =
        [
            Item(several ? "Delete Cuts" : "Delete Cut", commands.DeleteCuts, H(ShortcutAction.Delete)),
            Sep,
            Item("Zoom to Fit", commands.ZoomToFit, H(ShortcutAction.ZoomToFit)),
            SnappingItem(commands),
            SelectTypeItem(commands),
        ];

        ContextMenuPortal.Instance.Show(at, options);
    }

    // =====================================================================
    // Gap
    // =====================================================================

    public static void ShowGap(UIPoint at)
    {
        ITimelineCommands commands = TimelineCommands.Instance;
        bool several = TimelineEditor.Gaps.GetSelected().Count > 1;

        List<ContextMenuOption> options =
        [
            Item(several ? "Ripple Delete Gaps" : "Ripple Delete Gap", commands.CloseGaps, H(ShortcutAction.Delete)),
            Item("Close All Gaps", commands.CloseAllGaps),
            Sep,
            Item("Zoom to Fit", commands.ZoomToFit, H(ShortcutAction.ZoomToFit)),
            SnappingItem(commands),
            SelectTypeItem(commands),
        ];

        ContextMenuPortal.Instance.Show(at, options);
    }

    // =====================================================================
    // Marker flag
    // =====================================================================

    public static void ShowMarker(UIPoint at, Marker clicked)
    {
        IMarkerCommands markers = MarkerCommands.Instance;
        bool several = TimelineEditor.Markers.GetSelected().Count > 1;

        List<ContextMenuOption> options =
        [
            Item("Marker Options...", markers.Customize),
            Item("Move Playhead to Marker", () => ((ITimelineCommands)TimelineCommands.Instance).SetPlayhead(clicked.Start)),
            Sep,
            Item("Copy", markers.Copy, H(ShortcutAction.Copy)),
            Item("Cut", markers.Cut, H(ShortcutAction.Cut)),
            Sep,
            Item("Select All Markers", markers.SelectAll, H(ShortcutAction.SelectAll)),
            Sep,
            Item(several ? "Delete Markers" : "Delete Marker", markers.Delete, H(ShortcutAction.Delete)),
        ];

        ContextMenuPortal.Instance.Show(at, options);
    }

    // =====================================================================
    // Clip
    // =====================================================================

    /// <summary>Opens the Scene Viewer (when it is closed) and frames the selected clips in it.</summary>
    private static void FocusInSceneViewer()
    {
        if (OperatingSystem.IsWindows())
            SparkyEdit.SceneViewerPanel.SceneViewerWindow.Instance.FocusSelection();
    }

    public static void ShowClip(UIPoint at)
    {
        IClipCommands clips = ClipCommands.Instance;
        ITimelineCommands timeline = TimelineCommands.Instance;

        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        bool several = selected.Count > 1;

        // Same rule as the toggle commands: if any editable clip is on, the action turns everything off
        bool anyEnabled = false;
        bool anyFx = false;
        bool anyViewLocked = false;
        for (int i = 0; i < selected.Count; i++)
        {
            anyViewLocked |= selected[i].IsViewLocked;
            if (selected[i].Track.IsLocked)
                continue;
            anyEnabled |= selected[i].IsEnabled;
            anyFx |= selected[i].FxEnabled;
        }

        // Stacked clips are offered the way back (next to each other); anything else, also a mixed layout, is stacked
        bool canArrange = several && TimelineEditor.Clips.CanArrange(selected);
        bool stacked = canArrange && TimelineEditor.Clips.AreStacked(selected);

        // Nesting: sequence clips can be unnested; a sequence that several clips play can be made unique for the selected ones
        bool anySequence = false;
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i].Type is ClipType.Sequence or ClipType.Audio && selected[i].Asset is SparkyEdit.AssetPanel.SequenceAsset and not SparkyEdit.AssetPanel.ProjectAsset && !selected[i].Track.IsLocked) // the sound of a sequence clip is an audio clip of the sequence
            {
                anySequence = true;
                break;
            }
        }
        bool canMakeUnique = anySequence && clips.CanMakeSequenceUnique();

        // A project (picture or sound) can be opened and renamed like a sequence, but it is never unnested: it stays its own world
        bool anyProject = false;
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i].Type is ClipType.Project or ClipType.Audio && selected[i].Asset is SparkyEdit.AssetPanel.ProjectAsset && !selected[i].Track.IsLocked)
            {
                anyProject = true;
                break;
            }
        }

        int audioCount = 0;
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i].Type == ClipType.Audio)
                audioCount++;
        }
        bool anyAudio = audioCount > 0;

        // "Open Sequence" works on the one selected sequence clip
        SparkyEdit.AssetPanel.SequenceAsset? openable = selected.Count == 1 ? selected[0].Asset as SparkyEdit.AssetPanel.SequenceAsset : null;

        // Only offered when a selected sequence clip shares its sequence with another clip
        List<ContextMenuOption> makeUniqueItems = [];
        if (canMakeUnique)
            makeUniqueItems.Add(Item(several ? "Make Sequences Unique" : "Make Sequence Unique", clips.MakeSequenceUnique));

        // "Edit Text..." works on the one selected text clip (the text, font and colours belong to its asset)
        List<ContextMenuOption> editTextItems = [];
        if (selected.Count == 1 && selected[0].Asset is SparkyEdit.AssetPanel.TextAsset textAsset)
        {
            editTextItems.Add(Item("Edit Text...", () =>
            {
                Avalonia.Controls.Window? owner = (InputDispatcher.Instance.ActiveTopLevel as Avalonia.Controls.Window)
                    ?? (TimelineContext.Instance.ActiveCanvas is Avalonia.Visual v ? Avalonia.Controls.TopLevel.GetTopLevel(v) as Avalonia.Controls.Window : null);
                SparkyEdit.AssetPanel.TextEditWindow.Show(owner, textAsset, null, selected[0]);
            }));
        }
        else if (selected.Count == 1 && selected[0].Type == ClipType.Template && selected[0].Asset is SparkyEdit.AssetPanel.TemplateAsset tplAsset)
        {
            editTextItems.Add(Item("Rename Template...", () => ShowRenameTemplateDialog(tplAsset)));
        }

        List<ContextMenuOption> options =
        [
            Item("Clip Options...", clips.Customize),
            .. editTextItems,
            Item("Focus in Scene Viewer", FocusInSceneViewer),
            Sep,
            Item("Cut", clips.Cut, H(ShortcutAction.Cut)),
            Item("Copy", clips.Copy, H(ShortcutAction.Copy)),
            Item("Paste at Playhead", clips.Paste, H(ShortcutAction.Paste)),
            Item(several ? "Paste Attributes to Clips" : "Paste Attributes", clips.PasteAttributes, null, clips.CanPasteAttributes()),
            Item(
                "Duplicate",
                () =>
                {
                    clips.Copy();
                    clips.Paste();
                },
                H(ShortcutAction.Duplicate)
            ),
            Item("Save to Assets", clips.SaveToAssets),
            Sep,
            Item(anyEnabled ? (several ? "Disable Clips" : "Disable Clip") : (several ? "Enable Clips" : "Enable Clip"), clips.ToggleEnabled, H(ShortcutAction.ToggleClipEnabled)),
            Item(anyFx ? "Disable Effects" : "Enable Effects", clips.ToggleFx),
            Item(anyViewLocked ? (several ? "Unlock Clips in Viewers" : "Unlock Clip in Viewers") : (several ? "Lock Clips in Viewers" : "Lock Clip in Viewers"), clips.ToggleViewLock),
            Item("Link / Unlink", clips.ToggleLink, H(ShortcutAction.ToggleClipLink), several),
            Item("Group / Ungroup", clips.ToggleGroup, H(ShortcutAction.ToggleClipGroup), several),
            Item(stacked ? "Place Clips Next to Each Other" : "Stack Clips", clips.ToggleStack, null, canArrange),
            Sep,
            Item(openable is SparkyEdit.AssetPanel.ProjectAsset ? "Open Project" : "Open Sequence", () => TimelineContext.Instance.OpenTimelineTab?.Invoke(openable!.Timeline), null, openable != null),
            Item(several ? "Nest Clips" : "Nest Clip", clips.Nest, H(ShortcutAction.NestClips)),
            Item(several ? "Unnest Sequences" : "Unnest Sequence", clips.UnNest, H(ShortcutAction.UnNestClips), anySequence),
            .. makeUniqueItems,
            Item(several ? "Change Sequence Names..." : "Change Sequence Name...", clips.RenameSequences, null, anySequence || anyProject),
            Item("Sequence Settings...", clips.SequenceSettings, null, anySequence || anyProject),
            Sep,
            Item("Split at Playhead", clips.SplitAtPlayhead, H(ShortcutAction.SplitAtPlayhead)),
            Item(several ? "Set In/Out to Selection" : "Set In/Out to Clip", timeline.MarkSelection, H(ShortcutAction.MarkInOutSelectedClips)),
            Sep,
            Item(anyAudio ? (audioCount > 1 ? $"Export {audioCount} Audio Clips..." : "Export Audio Clip...") : "Export Audio Clips...", ExportSelectedAudio, null, anyAudio),
            Sep,
            Item("Delete", clips.Delete, H(ShortcutAction.Delete)),
            Item("Ripple Delete", clips.RippleDelete, H(ShortcutAction.RippleDelete)),
        ];

        ContextMenuPortal.Instance.Show(at, options);
    }

    /// <summary>Opens the export window on its "Audio clips" page: the selected audio clips are exported as Audio1.wav, Audio2.wav ...</summary>
    private static void ExportSelectedAudio()
    {
        if (OperatingSystem.IsWindows())
            ExportWindow.Instance.ShowAudioClips();
    }

    private static void ShowRenameTemplateDialog(SparkyEdit.AssetPanel.TemplateAsset asset)
    {
        Avalonia.Controls.Window? owner = (InputDispatcher.Instance.ActiveTopLevel as Avalonia.Controls.Window)
            ?? (TimelineContext.Instance.ActiveCanvas is Avalonia.Visual v ? Avalonia.Controls.TopLevel.GetTopLevel(v) as Avalonia.Controls.Window : null);

        var nameBox = new Avalonia.Controls.TextBox
        {
            Text = asset.Name,
            Watermark = "Template name…",
        };
        var cancelBtn = new Avalonia.Controls.Button { Content = "Cancel" };
        var okBtn = new Avalonia.Controls.Button { Content = "Rename" };

        var dialog = new Avalonia.Controls.Window
        {
            Title = "Rename Template",
            Width = 320,
            SizeToContent = Avalonia.Controls.SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = owner != null ? Avalonia.Controls.WindowStartupLocation.CenterOwner : Avalonia.Controls.WindowStartupLocation.CenterScreen,
            Content = new Avalonia.Controls.StackPanel
            {
                Margin = new Avalonia.Thickness(16),
                Spacing = 12,
                Children =
                {
                    nameBox,
                    new Avalonia.Controls.StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancelBtn, okBtn },
                    },
                },
            },
        };

        void Commit()
        {
            string trimmed = nameBox.Text?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(trimmed) && trimmed != asset.Name)
            {
                asset.Name = trimmed;
                SparkyEdit.AssetPanel.Core.Instance.NotifyRenamed(asset);
                ClipSync.Instance.RefreshTitles();
                TimelineContext.Instance.ActiveCanvas?.Invalidate();
            }
            dialog.Close();
        }

        cancelBtn.Click += (_, _) => dialog.Close();
        okBtn.Click += (_, _) => Commit();
        nameBox.KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter)
            {
                Commit();
                e.Handled = true;
            }
            else if (e.Key == Avalonia.Input.Key.Escape)
            {
                dialog.Close();
                e.Handled = true;
            }
        };
        dialog.Opened += (_, _) =>
        {
            nameBox.Focus();
            nameBox.SelectAll();
        };

        if (owner != null)
            _ = dialog.ShowDialog(owner);
        else
            dialog.Show();
    }
}
