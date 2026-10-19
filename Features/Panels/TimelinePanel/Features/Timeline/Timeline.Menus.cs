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

    private static ContextMenuOption SnappingItem(ITimelineCommands commands) =>
        Item(TimelineContext.Instance.IsSnapping ? "Disable Snapping" : "Enable Snapping", commands.ToggleSnapping, "Shift+S");

    private static ContextMenuOption SelectTypeItem(ITimelineCommands commands) =>
        Item(TimelineInput.NextSelectType(TimelineContext.Instance.SelectType) switch
        {
            TimelineSelectType.FullClip => "Select Type: Full Clips",
            TimelineSelectType.ClipEdges => "Select Type: Clip Edges",
            TimelineSelectType.Gap => "Select Type: Gaps",
            _ => "Select Type: Cuts",
        }, commands.ToggleSelectType, "T");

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
            Item("Add Marker at Playhead", markers.Add, "M"),
            Item("Paste Markers at Playhead", markers.Paste, "Ctrl+V", MarkerCommands.HasClipboard),
            Item("Select All Markers", markers.SelectAll, "Ctrl+A", anyMarkers),
            Item("Previous Marker", markers.GoToPrevious, null, anyMarkers),
            Item("Next Marker", markers.GoToNext, null, anyMarkers),
            Item("Clear Markers", markers.Clear, null, anyMarkers),
            Sep,
            Item("Set In at Playhead", commands.MarkIn, "I"),
            Item("Set Out at Playhead", commands.MarkOut, "O"),
            Item("Clear In", commands.ClearIn, null, hasIn),
            Item("Clear Out", commands.ClearOut, null, hasOut),
            Item("Clear In and Out", commands.ClearInOut, "Alt+X", hasIn || hasOut),
            Item("Lift", commands.Lift, ";", hasIn && hasOut),
            Item("Extract", commands.Extract, "'", hasIn && hasOut),
            Sep,
            Item("Zoom In", commands.ZoomIn, "A"),
            Item("Zoom Out", commands.ZoomOut, "D"),
            Item("Zoom to Fit", commands.ZoomToFit, "\\"),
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
            Item("Paste at Playhead", clips.Paste, "Ctrl+V"),
            Item("Select All", clips.SelectAll, "Ctrl+A"),
            Sep,
            Item("Add Marker at Playhead", markers.Add, "M"),
            Item("Close All Gaps", commands.CloseAllGaps, null, TimelineEditor.Gaps.GetAll().Count > 0),
            Sep,
            Item("Zoom to Fit", commands.ZoomToFit, "\\"),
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
            Item(several ? "Delete Cuts" : "Delete Cut", commands.DeleteCuts, "Del"),
            Sep,
            Item("Zoom to Fit", commands.ZoomToFit, "\\"),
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
            Item(several ? "Ripple Delete Gaps" : "Ripple Delete Gap", commands.CloseGaps, "Del"),
            Item("Close All Gaps", commands.CloseAllGaps),
            Sep,
            Item("Zoom to Fit", commands.ZoomToFit, "\\"),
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
            Item("Copy", markers.Copy, "Ctrl+C"),
            Item("Cut", markers.Cut, "Ctrl+X"),
            Sep,
            Item("Select All Markers", markers.SelectAll, "Ctrl+A"),
            Sep,
            Item(several ? "Delete Markers" : "Delete Marker", markers.Delete, "Del"),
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
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i].Track.IsLocked)
                continue;
            anyEnabled |= selected[i].IsEnabled;
            anyFx |= selected[i].FxEnabled;
        }

        // Nesting: sequence clips can be unnested; a sequence that several clips play can be made unique for the selected ones
        bool anySequence = false;
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i].Type == ClipType.Sequence && selected[i].Asset is SparkyEdit.AssetPanel.SequenceAsset && !selected[i].Track.IsLocked)
            {
                anySequence = true;
                break;
            }
        }
        bool canMakeUnique = anySequence && clips.CanMakeSequenceUnique();

        // "Open Sequence" works on the one selected sequence clip
        SparkyEdit.AssetPanel.SequenceAsset? openable = selected.Count == 1 ? selected[0].Asset as SparkyEdit.AssetPanel.SequenceAsset : null;

        // Only offered when a selected sequence clip shares its sequence with another clip
        List<ContextMenuOption> makeUniqueItems = [];
        if (canMakeUnique)
            makeUniqueItems.Add(Item(several ? "Make Sequences Unique" : "Make Sequence Unique", clips.MakeSequenceUnique));

        List<ContextMenuOption> options =
        [
            Item("Clip Options...", clips.Customize),
            Item("Focus in Scene Viewer", FocusInSceneViewer),
            Sep,
            Item("Cut", clips.Cut, "Ctrl+X"),
            Item("Copy", clips.Copy, "Ctrl+C"),
            Item("Paste at Playhead", clips.Paste, "Ctrl+V"),
            Item(
                "Duplicate",
                () =>
                {
                    clips.Copy();
                    clips.Paste();
                },
                "Ctrl+D"
            ),
            Sep,
            Item(anyEnabled ? (several ? "Disable Clips" : "Disable Clip") : (several ? "Enable Clips" : "Enable Clip"), clips.ToggleEnabled, "V"),
            Item(anyFx ? "Disable Effects" : "Enable Effects", clips.ToggleFx),
            Item("Link / Unlink", clips.ToggleLink, "Ctrl+L", several),
            Item("Group / Ungroup", clips.ToggleGroup, "Ctrl+Y", several),
            Sep,
            Item("Open Sequence", () => TimelineContext.Instance.OpenTimelineTab?.Invoke(openable!.Timeline), null, openable != null),
            Item(several ? "Nest Clips" : "Nest Clip", clips.Nest, "C"),
            Item(several ? "Unnest Sequences" : "Unnest Sequence", clips.UnNest, "Shift+C", anySequence),
            .. makeUniqueItems,
            Item(several ? "Change Sequence Names..." : "Change Sequence Name...", clips.RenameSequences, null, anySequence),
            Sep,
            Item("Split at Playhead", clips.SplitAtPlayhead, "S"),
            Item(several ? "Set In/Out to Selection" : "Set In/Out to Clip", timeline.MarkSelection, "Y"),
            Sep,
            Item("Delete", clips.Delete, "Del"),
            Item("Ripple Delete", clips.RippleDelete, "Shift+Del"),
        ];

        ContextMenuPortal.Instance.Show(at, options);
    }
}
