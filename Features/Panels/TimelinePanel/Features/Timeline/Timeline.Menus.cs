namespace SparkyEdit.TimelinePanel.Features;

using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.ViewerPanel;
using Avalonia.Platform.Storage;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

/// <summary>
/// Builds every timeline context menu in one place: ruler, empty lane space, marker flag and clip.
/// Items are grouped by separators and submenus, carry their shortcut as a hint, and keep every command
/// reachable without making the menu tall. Only commands that are implemented are offered.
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

    private static ContextMenuOption Submenu(string text, IReadOnlyList<ContextMenuOption> children, bool enabled = true) =>
        new()
        {
            Text = text,
            OnSelected = static () => { },
            IsEnabled = enabled,
            Children = children,
        };

    private static ContextMenuOption Sep => ContextMenuOption.Separator;

    private static void AddSection(List<ContextMenuOption> menu, List<ContextMenuOption> items)
    {
        if (items.Count == 0)
            return;
        if (menu.Count > 0)
            menu.Add(Sep);
        menu.AddRange(items);
    }

    /// <summary>The hint of a timeline action as it is bound right now (the user may have changed it).</summary>
    private static string? H(ShortcutAction action) => ShortcutRegistry.Timeline.HintFor(action);

    private static ContextMenuOption SnappingItem(ITimelineCommands commands) =>
        Item(TimelineContext.Instance.IsSnapping ? "Disable Snapping" : "Enable Snapping", commands.ToggleSnapping, H(ShortcutAction.ToggleSnapping));

    private static ContextMenuOption SelectionFollowsPlayheadItem(ITimelineCommands commands) =>
        Item(TimelineContext.Instance.SelectionFollowsPlayhead ? "Disable Selection Follows Playhead" : "Enable Selection Follows Playhead",
             commands.ToggleSelectionFollowsPlayhead, H(ShortcutAction.ToggleSelectionFollowsPlayhead));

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
            SelectionFollowsPlayheadItem(commands),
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
            Item("Export Timeline (.otio)...", () => _ = ExportOtioAsync()),
            Item("Import Timeline (.otio)...", () => _ = ImportOtioAsync()),
            Sep,
            Item("Zoom to Fit", commands.ZoomToFit, H(ShortcutAction.ZoomToFit)),
            SnappingItem(commands),
            SelectionFollowsPlayheadItem(commands),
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
            SelectionFollowsPlayheadItem(commands),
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
            SelectionFollowsPlayheadItem(commands),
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
        bool anyNonAudio = false;
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i].Type == ClipType.Audio)
                audioCount++;
            else
                anyNonAudio = true;
        }
        bool anyAudio = audioCount > 0;

        Timeline? activeTimeline = TimelineContext.Instance.ActiveTimeline;
        int restorableAudioCount = CountRestorableAudioClips(selected, activeTimeline);

        // "Open Sequence" works on the one selected sequence clip
        SparkyEdit.AssetPanel.SequenceAsset? openable = selected.Count == 1 ? selected[0].Asset as SparkyEdit.AssetPanel.SequenceAsset : null;

        List<ContextMenuOption> options = [];

        // Section 1: Clip
        List<ContextMenuOption> clipSection = [Item("Clip Options...", clips.Customize)];
        if (selected.Count == 1 && selected[0].Asset is SparkyEdit.AssetPanel.TextAsset textAsset)
        {
            clipSection.Add(Item("Edit Text...", () =>
            {
                Avalonia.Controls.Window? owner = (InputDispatcher.Instance.ActiveTopLevel as Avalonia.Controls.Window)
                    ?? (TimelineContext.Instance.ActiveCanvas is Avalonia.Visual v ? Avalonia.Controls.TopLevel.GetTopLevel(v) as Avalonia.Controls.Window : null);
                SparkyEdit.AssetPanel.TextEditWindow.Show(owner, textAsset, null, selected[0]);
            }));
        }
        else if (selected.Count == 1 && selected[0].Type == ClipType.Template && selected[0].Asset is SparkyEdit.AssetPanel.TemplateAsset tplAsset)
        {
            clipSection.Add(Item("Rename Template...", () => ShowRenameTemplateDialog(tplAsset)));
        }
        clipSection.Add(Item("Focus in Scene Viewer", FocusInSceneViewer, null, OperatingSystem.IsWindows()));
        AddSection(options, clipSection);

        // Section 2: Grouped submenus (every option stays reachable in a compact top-level menu)
        List<ContextMenuOption> editMenu =
        [
            Item("Cut", clips.Cut, H(ShortcutAction.Cut)),
            Item("Copy", clips.Copy, H(ShortcutAction.Copy)),
            Item("Paste at Playhead", clips.Paste, H(ShortcutAction.Paste)),
            Item(several ? "Paste Attributes to Clips" : "Paste Attributes", clips.PasteAttributes, null, clips.CanPasteAttributes()),
            Item(several ? "Remove Attributes from Clips..." : "Remove Attributes...", clips.RemoveAttributes, null, clips.CanRemoveAttributes()),
            Item(
                "Duplicate",
                () =>
                {
                    clips.Copy();
                    clips.Paste();
                },
                H(ShortcutAction.Duplicate)
            ),
            Sep,
            Item("Save to Assets", clips.SaveToAssets),
        ];

        List<ContextMenuOption> stateMenu =
        [
            Item(anyEnabled ? (several ? "Disable Clips" : "Disable Clip") : (several ? "Enable Clips" : "Enable Clip"), clips.ToggleEnabled, H(ShortcutAction.ToggleClipEnabled)),
            Item(anyFx ? "Disable Effects" : "Enable Effects", clips.ToggleFx),
            Item(anyViewLocked ? (several ? "Unlock Clips in Viewers" : "Unlock Clip in Viewers") : (several ? "Lock Clips in Viewers" : "Lock Clip in Viewers"), clips.ToggleViewLock),
            Sep,
            Item("Link / Unlink", clips.ToggleLink, H(ShortcutAction.ToggleClipLink), several),
            Item("Group / Ungroup", clips.ToggleGroup, H(ShortcutAction.ToggleClipGroup), several),
            Item(stacked ? "Place Clips Next to Each Other" : "Stack Clips", clips.ToggleStack, null, canArrange),
        ];

        List<ContextMenuOption> sequenceMenu =
        [
            Item(openable is SparkyEdit.AssetPanel.ProjectAsset ? "Open Project" : "Open Sequence", () => TimelineContext.Instance.OpenTimelineTab?.Invoke(openable!.Timeline), null, openable != null),
            Item(several ? "Nest Clips" : "Nest Clip", clips.Nest, H(ShortcutAction.NestClips)),
            Item(several ? "Unnest Sequences" : "Unnest Sequence", clips.UnNest, H(ShortcutAction.UnNestClips), anySequence),
        ];
        if (canMakeUnique)
            sequenceMenu.Add(Item(several ? "Make Sequences Unique" : "Make Sequence Unique", clips.MakeSequenceUnique));
        sequenceMenu.Add(Sep);
        sequenceMenu.Add(Item(several ? "Change Sequence Names..." : "Change Sequence Name...", clips.RenameSequences, null, anySequence || anyProject));
        sequenceMenu.Add(Item("Sequence Settings...", clips.SequenceSettings, null, anySequence || anyProject));

        List<ContextMenuOption> audioMenu =
        [
            Item(restorableAudioCount > 1 ? $"Restore Audio ({restorableAudioCount} Clips)" : "Restore Audio", RestoreSelectedAudio, null, restorableAudioCount > 0),
            Sep,
            Item(anyAudio ? (audioCount > 1 ? $"Audio Gain / Normalize ({audioCount} Clips)..." : "Audio Gain / Normalize...") : "Audio Gain / Normalize...", () => _ = NormalizeSelectedAudioAsync(), null, anyAudio),
            Item(anyAudio ? (audioCount > 1 ? $"Export {audioCount} Audio Clips..." : "Export Audio Clip...") : "Export Audio Clips...", ExportSelectedAudio, null, anyAudio),
        ];

        AddSection(options,
        [
            Submenu("Edit", editMenu),
            Submenu("Clip State & Link", stateMenu),
            Submenu("Sequence", sequenceMenu),
            Submenu("Audio", audioMenu),
        ]);

        // Section 3: Timeline / Playhead
        AddSection(options,
        [
            Item("Split at Playhead", clips.SplitAtPlayhead, H(ShortcutAction.SplitAtPlayhead)),
            Item("Insert Freeze Frame at Playhead", () => _ = InsertFreezeFrameAsync(), null, anyNonAudio),
            Item(several ? "Set In/Out to Selection" : "Set In/Out to Clip", timeline.MarkSelection, H(ShortcutAction.MarkInOutSelectedClips)),
        ]);

        // Section 4: Delete
        AddSection(options,
        [
            Item("Delete", clips.Delete, H(ShortcutAction.Delete)),
            Item("Ripple Delete", clips.RippleDelete, H(ShortcutAction.RippleDelete)),
        ]);

        ContextMenuPortal.Instance.Show(at, options);
    }

    private static List<SparkyEdit.AssetPanel.Asset> MissingAudioAssets(Clip clip, Timeline timeline)
    {
        if (clip.Track == null || clip.Duration < 1)
            return [];

        IReadOnlyList<SparkyEdit.AssetPanel.Asset> expected;
        if (clip.Type == ClipType.Video && clip.Asset is SparkyEdit.AssetPanel.VideoAsset { AudioProjectItems.Count: > 0 } video)
            expected = video.AudioProjectItems;
        else if (clip.Type is ClipType.Sequence or ClipType.Project && clip.Asset is SparkyEdit.AssetPanel.SequenceAsset seq && SequenceWaveforms.HasAudio(seq))
            expected = [seq];
        else
            return [];

        if (clip.LinkId is not int linkId)
            return [.. expected];

        HashSet<SparkyEdit.AssetPanel.Asset> existing = [];
        foreach (Clip other in timeline.Clips)
        {
            if (other.Type == ClipType.Audio && other.LinkId == linkId && other.Asset != null)
                existing.Add(other.Asset);
        }

        List<SparkyEdit.AssetPanel.Asset> missing = [];
        foreach (SparkyEdit.AssetPanel.Asset asset in expected)
        {
            if (!existing.Contains(asset))
                missing.Add(asset);
        }
        return missing;
    }

    private static int CountRestorableAudioClips(IReadOnlyList<Clip> selected, Timeline? timeline)
    {
        if (timeline == null)
            return 0;

        int count = 0;
        for (int i = 0; i < selected.Count; i++)
        {
            if (MissingAudioAssets(selected[i], timeline).Count > 0)
                count++;
        }
        return count;
    }

    private static void RestoreSelectedAudio()
    {
        Timeline? activeTl = TimelineContext.Instance.ActiveTimeline;
        if (activeTl == null)
            return;

        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        if (selected.Count == 0)
            return;

        Dictionary<int, List<(int Start, int End)>> planned = [];
        int nextNewTrack = activeTl.Tracks.Count;

        bool OverlapsPlanned(int trackIdx, int start, int end)
        {
            if (!planned.TryGetValue(trackIdx, out List<(int Start, int End)>? list))
                return false;
            foreach (var r in list)
            {
                if (r.Start < end && r.End > start)
                    return true;
            }
            return false;
        }

        bool IsTrackFree(int trackIdx, int start, int end)
        {
            if (trackIdx < 0 || trackIdx >= Limits.TrackCount)
                return false;
            if (trackIdx < activeTl.Tracks.Count)
            {
                Track tr = activeTl.Tracks[trackIdx];
                if (tr.IsLocked)
                    return false;
                foreach (Clip existing in tr.Clips)
                {
                    if (existing.Start < end && existing.Start + existing.Duration > start)
                        return false;
                }
            }
            return !OverlapsPlanned(trackIdx, start, end);
        }

        int PickAudioTrack(int videoTrack, int start, int end)
        {
            for (int t = videoTrack - 1; t >= 0; t--)
            {
                if (IsTrackFree(t, start, end))
                    return t;
            }
            for (int t = videoTrack + 1; t < activeTl.Tracks.Count; t++)
            {
                if (IsTrackFree(t, start, end))
                    return t;
            }
            while (nextNewTrack < Limits.TrackCount)
            {
                int candidate = nextNewTrack++;
                if (!OverlapsPlanned(candidate, start, end))
                    return candidate;
            }
            return -1;
        }

        List<Clip> restored = [];
        using (ChangeTracker.Track(label: "Restore Audio"))
        {
            foreach (Clip clip in selected)
            {
                List<SparkyEdit.AssetPanel.Asset> missing = MissingAudioAssets(clip, activeTl);
                if (missing.Count == 0)
                    continue;

                int linkId = clip.LinkId ?? Clip.GenerateNextId();
                if (clip.LinkId == null)
                    clip.LinkId = linkId;

                int start = clip.Start;
                int end = clip.Start + clip.Duration;
                foreach (SparkyEdit.AssetPanel.Asset audioAsset in missing)
                {
                    int targetTrack = PickAudioTrack(clip.Track.Index, start, end);
                    if (targetTrack < 0)
                        continue;

                    if (!planned.TryGetValue(targetTrack, out List<(int Start, int End)>? list))
                    {
                        list = [];
                        planned[targetTrack] = list;
                    }
                    list.Add((start, end));

                    restored.Add(new Clip
                    {
                        TrackIndex = targetTrack,
                        Type = ClipType.Audio,
                        Start = clip.Start,
                        Duration = clip.Duration,
                        SourceIn = clip.SourceIn,
                        Speed = clip.Speed,
                        IsReversed = clip.IsReversed,
                        IsEnabled = clip.IsEnabled,
                        LinkId = linkId,
                        GroupId = clip.GroupId,
                        Asset = audioAsset,
                    });
                }
            }

            if (restored.Count > 0)
                TimelineEditor.Clips.Add(restored);
        }
    }

    /// <summary>Opens the export window on its "Audio clips" page: the selected audio clips are exported as Audio1.wav, Audio2.wav ...</summary>
    private static void ExportSelectedAudio()
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            ExportWindow.Instance.ShowAudioClips();
    }

    /// <summary>Measures the selected audio clips' peaks and lets the user normalize them (individually or as a group) or set a fixed dB gain.</summary>
    private static async Task NormalizeSelectedAudioAsync()
    {
        Timeline? activeTl = TimelineContext.Instance.ActiveTimeline;
        if (activeTl == null)
            return;

        List<Clip> audioClips = TimelineEditor.Clips.GetSelected()
            .Where(c => c.Type == ClipType.Audio && c.Track is { IsLocked: false })
            .ToList();
        if (audioClips.Count == 0)
            return;

        double fps = SparkyEdit.PlaybackPipeline.AudioOutput.AudioPlanBuilder.Fps(activeTl);
        if (fps <= 0.0)
            fps = 30.0;

        var pyramids = new Dictionary<string, WaveformPyramid?>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<(Clip Clip, double? RawPeakDb, double CurVolDb)>(audioClips.Count);
        double? maxCurrentPeakDb = null;
        int measuredCount = 0;

        foreach (Clip clip in audioClips)
        {
            double curVolDb = ClipEffects.Get(clip.Effects, EffectRegistry.Volume.Ref, "level", 0).X;
            double? rawPeakDb = null;

            string? peakPath = (clip.Asset as SparkyEdit.AssetPanel.AudioAsset)?.PeaksPath;
            if (!string.IsNullOrWhiteSpace(peakPath))
            {
                string resolved = File.Exists(peakPath)
                    ? peakPath
                    : Path.Combine(SparkyPaths.CacheRoot, "Peaks", Path.GetFileName(peakPath));

                if (!pyramids.TryGetValue(resolved, out WaveformPyramid? pyramid))
                {
                    pyramid = File.Exists(resolved) ? WaveformPyramid.Load(resolved) : null;
                    pyramids[resolved] = pyramid;
                }

                if (pyramid != null)
                {
                    double speed = clip.Speed > 0.0 ? clip.Speed : 1.0;
                    double srcStart = clip.SourceIn / fps;
                    double srcEnd = srcStart + clip.Duration * speed / fps;
                    float peak = pyramid.MaxPeakInRange(srcStart, srcEnd);
                    if (peak > 1e-6f)
                    {
                        rawPeakDb = 20.0 * Math.Log10(peak);
                        measuredCount++;
                        double currentPeakDb = rawPeakDb.Value + curVolDb;
                        if (!maxCurrentPeakDb.HasValue || currentPeakDb > maxCurrentPeakDb.Value)
                            maxCurrentPeakDb = currentPeakDb;
                    }
                }
            }

            entries.Add((clip, rawPeakDb, curVolDb));
        }

        AudioGainResult? res = await AudioGainWindow.Instance.Prompt(audioClips.Count, maxCurrentPeakDb, measuredCount);
        if (res == null)
            return;

        using (ChangeTracker.Track(label: "Audio Gain / Normalize"))
        {
            foreach (var (clip, rawPeakDb, curVolDb) in entries)
            {
                double newDb;
                switch (res.Mode)
                {
                    case AudioGainMode.NormalizeEach:
                        if (!rawPeakDb.HasValue)
                            continue;
                        newDb = res.TargetDb - rawPeakDb.Value;
                        break;
                    case AudioGainMode.NormalizeGroup:
                        if (!maxCurrentPeakDb.HasValue)
                            continue;
                        newDb = curVolDb + (res.TargetDb - maxCurrentPeakDb.Value);
                        break;
                    default:
                        newDb = res.TargetDb;
                        break;
                }

                newDb = Math.Clamp(Math.Round(newDb, 1), -96.0, 15.0);
                TimelineEditor.Effects.SetParam([clip], EffectRegistry.Volume.Ref, "level", new ParamValue(newDb), Components.X, 0);
            }
        }

        TimelineContext.Instance.ActiveCanvas?.Invalidate();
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

    private static Avalonia.Controls.Window? ActiveOwnerWindow() =>
        (InputDispatcher.Instance.ActiveTopLevel as Avalonia.Controls.Window)
        ?? (TimelineContext.Instance.ActiveCanvas is Avalonia.Visual v ? Avalonia.Controls.TopLevel.GetTopLevel(v) as Avalonia.Controls.Window : null);

    private static void MenuToast(NotificationType type, string title, string content) =>
        NotificationPortal.Instance.Show(new Notification { Type = type, Title = title, Content = content, DurationMs = 3500 });

    private static async Task ExportOtioAsync()
    {
        Timeline? timeline = TimelineContext.Instance.ActiveTimeline;
        Avalonia.Controls.Window? owner = ActiveOwnerWindow();
        if (timeline == null || owner == null)
            return;

        IStorageFile? file = await owner.StorageProvider.SaveFilePickerSafeAsync(new FilePickerSaveOptions
        {
            Title = "Export OpenTimelineIO",
            SuggestedFileName = (string.IsNullOrWhiteSpace(timeline.Name) ? "timeline" : timeline.Name) + ".otio",
            DefaultExtension = "otio",
            FileTypeChoices = [new FilePickerFileType("OpenTimelineIO") { Patterns = ["*.otio"] }],
        });
        if (file?.TryGetLocalPath() is not { Length: > 0 } path)
            return;

        try
        {
            string json = OtioInterchange.ExportToOtioJson(timeline);
            await File.WriteAllTextAsync(path, json);
            MenuToast(NotificationType.Information, "OTIO Export", $"Exported {Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            MenuToast(NotificationType.Error, "OTIO Export", $"Failed: {ex.Message}");
        }
    }

    private static async Task ImportOtioAsync()
    {
        Timeline? timeline = TimelineContext.Instance.ActiveTimeline;
        Avalonia.Controls.Window? owner = ActiveOwnerWindow();
        if (timeline == null || owner == null)
            return;

        var files = await owner.StorageProvider.OpenFilePickerSafeAsync(new FilePickerOpenOptions
        {
            Title = "Import OpenTimelineIO",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("OpenTimelineIO") { Patterns = ["*.otio"] }],
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { Length: > 0 } path)
            return;

        try
        {
            string json = await File.ReadAllTextAsync(path);
            OtioImportResult parsed = OtioInterchange.ImportFromOtioJson(json);

            string[] mediaPaths = parsed.Tracks
                .SelectMany(t => t.Clips)
                .Select(c => c.MediaPath)
                .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var byPath = new Dictionary<string, SparkyEdit.AssetPanel.Asset>(StringComparer.OrdinalIgnoreCase);
            void IndexAsset(SparkyEdit.AssetPanel.Asset a)
            {
                if (!string.IsNullOrWhiteSpace(a.SourcePath))
                    byPath[Path.GetFullPath(a.SourcePath)] = a;
            }

            SparkyEdit.AssetPanel.AssetsResult existing = SparkyEdit.AssetPanel.Core.Instance.GetProjectItems();
            foreach (var a in existing.Videos) IndexAsset(a);
            foreach (var a in existing.Audios) IndexAsset(a);
            foreach (var a in existing.Images) IndexAsset(a);

            string[] toLoad = mediaPaths.Where(p => !byPath.ContainsKey(p)).ToArray();
            if (toLoad.Length > 0)
            {
                SparkyEdit.AssetPanel.AssetsResult loaded = await SparkyEdit.AssetPanel.Core.Instance.LoadMediaAsync(toLoad);
                foreach (var a in loaded.Videos) IndexAsset(a);
                foreach (var a in loaded.Audios) IndexAsset(a);
                foreach (var a in loaded.Images) IndexAsset(a);
            }

            double fps = timeline.FrameRate.ToFps();
            int addedClips = 0;
            int addedMarkers = 0;
            using (ChangeTracker.Track(label: "Import OTIO"))
            {
                var clipsToAdd = new List<Clip>();
                for (int ti = 0; ti < parsed.Tracks.Count; ti++)
                {
                    OtioImportedTrack ot = parsed.Tracks[ti];
                    foreach (OtioImportedClip oc in ot.Clips)
                    {
                        if (string.IsNullOrWhiteSpace(oc.MediaPath))
                            continue;
                        string full = Path.GetFullPath(oc.MediaPath);
                        if (!byPath.TryGetValue(full, out var asset))
                            continue;

                        ClipType ctype = asset switch
                        {
                            SparkyEdit.AssetPanel.AudioAsset => ClipType.Audio,
                            SparkyEdit.AssetPanel.VideoAsset => ClipType.Video,
                            SparkyEdit.AssetPanel.ImageAsset => ClipType.Image,
                            _ => string.Equals(ot.Kind, "Audio", StringComparison.OrdinalIgnoreCase) ? ClipType.Audio : ClipType.Video,
                        };
                        clipsToAdd.Add(new Clip
                        {
                            Type = ctype,
                            TrackIndex = ti,
                            Start = Math.Max(0, (int)Math.Round(oc.StartSec * fps)),
                            Duration = Math.Max(1, (int)Math.Round(oc.DurationSec * fps)),
                            SourceIn = Math.Max(0, (int)Math.Round(oc.SourceInSec * fps)),
                            Speed = oc.Speed > 0.0001 ? oc.Speed : 1.0,
                            Asset = asset,
                        });
                    }
                    foreach (OtioImportedMarker om in ot.Markers)
                    {
                        TimelineEditor.Markers.Add([new Marker
                        {
                            Start = Math.Max(0, (int)Math.Round(om.StartSec * fps)),
                            Name = om.Name,
                        }]);
                        addedMarkers++;
                    }
                }
                if (clipsToAdd.Count > 0)
                {
                    TimelineEditor.Clips.Add(clipsToAdd);
                    addedClips = clipsToAdd.Count;
                }
            }

            MenuToast(NotificationType.Information, "OTIO Import", $"Imported {addedClips} clip(s) and {addedMarkers} marker(s).");
        }
        catch (Exception ex)
        {
            MenuToast(NotificationType.Error, "OTIO Import", $"Failed: {ex.Message}");
        }
    }

    private static async Task InsertFreezeFrameAsync()
    {
        Timeline? timeline = TimelineContext.Instance.ActiveTimeline;
        CameraViewerWindow? viewer = CameraViewerWindow.Current;
        if (timeline == null || viewer == null)
        {
            MenuToast(NotificationType.Error, "Freeze Frame", "The timeline or viewer is not ready.");
            return;
        }

        byte[]? bgra = null;
        if (!viewer.TryCopyCurrentFrame(ref bgra, out int width, out int height, out string? err) || bgra == null)
        {
            MenuToast(NotificationType.Error, "Freeze Frame", "Could not capture frame: " + (err ?? "unknown error"));
            return;
        }

        int playhead = timeline.PlayheadPosition;
        double fps = timeline.FrameRate.ToFps();
        int freezeDur = Math.Max(1, (int)Math.Round(fps * 2.0));
        int baseTrack = TimelineEditor.Clips.GetSelected().Select(c => c.TrackIndex).DefaultIfEmpty(0).Max() + 1;

        string? projectPath = SaveService.Instance.CurrentPath;
        string dir = Path.Combine(string.IsNullOrEmpty(projectPath) ? SparkyPaths.DefaultProjectsRoot : Path.GetDirectoryName(projectPath)!, "FreezeFrames");
        Directory.CreateDirectory(dir);
        string pngPath = Path.Combine(dir, $"freeze_f{playhead}_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");

        try
        {
            await Task.Run(() =>
            {
                var info = new SkiaSharp.SKImageInfo(width, height, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Unpremul);
                using var img = SkiaSharp.SKImage.FromPixelCopy(info, bgra);
                using var data = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                using var fs = File.Create(pngPath);
                data.SaveTo(fs);
            });

            SparkyEdit.AssetPanel.AssetsResult loaded = await SparkyEdit.AssetPanel.Core.Instance.LoadMediaAsync([pngPath]);
            SparkyEdit.AssetPanel.ImageAsset? imgAsset = loaded.Images.FirstOrDefault();
            if (imgAsset == null)
            {
                MenuToast(NotificationType.Error, "Freeze Frame", "Saved PNG but failed to import as image asset.");
                return;
            }

            // Pick first track at or above baseTrack with no overlapping clip
            int targetTrack = baseTrack;
            while (targetTrack < timeline.Tracks.Count && timeline.Tracks[targetTrack].Clips.Any(c => c.Start < playhead + freezeDur && c.End > playhead))
                targetTrack++;

            using (ChangeTracker.Track(label: "Insert Freeze Frame"))
            {
                TimelineEditor.Clips.Add([new Clip
                {
                    Type = ClipType.Image,
                    TrackIndex = targetTrack,
                    Start = playhead,
                    Duration = freezeDur,
                    SourceIn = 0,
                    Asset = imgAsset,
                }]);
            }

            MenuToast(NotificationType.Information, "Freeze Frame", $"Inserted 2.0s freeze frame on T{targetTrack + 1}.");
        }
        catch (Exception ex)
        {
            MenuToast(NotificationType.Error, "Freeze Frame", $"Failed: {ex.Message}");
        }
    }
}
