using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace SparkyEdit.TimelinePanel.Features;

public class ClipCommands : IClipCommands, ISingleton<ClipCommands>
{
    public static ClipCommands Instance { get; } = new();

    void IClipCommands.Copy()
    {
        // Read-only: no transaction needed.
        TimelineEditor.Timeline.Copy();
        SparkyContext.LastCopied = ClipboardKind.Clips;
    }

    void IClipCommands.Cut()
    {
        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        if (selected.Count == 0)
            return;

        TimelineEditor.Timeline.Copy();
        SparkyContext.LastCopied = ClipboardKind.Clips;
        Run("Could not cut clips", "Cut", () => TimelineEditor.Clips.Delete(selected));
    }

    void IClipCommands.Delete()
    {
        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        if (selected.Count == 0)
            return;

        Run("Could not delete clips", "Delete Clips", () => TimelineEditor.Clips.Delete(selected));
    }

    void IClipCommands.Deselect()
    {
        Run("Could not deselect clips", "Deselect All", TimelineEditor.Clips.Deselect);
    }

    /// <summary>Moves the playhead to the start of the earliest clip.</summary>
    void IClipCommands.GoToFirst()
    {
        Navigate(
            "Could not go to first clip",
            () =>
            {
                IReadOnlyList<Clip> all = TimelineEditor.Clips.GetAll();
                if (all.Count == 0)
                    return;

                int first = all[0].Start;
                for (int i = 1; i < all.Count; i++)
                    first = Math.Min(first, all[i].Start);

                TimelineEditor.Timeline.SetPlayhead(first);
            }
        );
    }

    /// <summary>Moves the playhead to the start of the clip that starts last.</summary>
    void IClipCommands.GoToLast()
    {
        Navigate(
            "Could not go to last clip",
            () =>
            {
                IReadOnlyList<Clip> all = TimelineEditor.Clips.GetAll();
                if (all.Count == 0)
                    return;

                int last = all[0].Start;
                for (int i = 1; i < all.Count; i++)
                    last = Math.Max(last, all[i].Start);

                TimelineEditor.Timeline.SetPlayhead(last);
            }
        );
    }

    void IClipCommands.GoToNext()
    {
        Navigate("Could not go to next edit", TimelineEditor.Clips.GoToNext);
    }

    void IClipCommands.GoToPrevious()
    {
        Navigate("Could not go to previous edit", TimelineEditor.Clips.GoToPrevious);
    }

    /// <summary>Track indices grow upwards (the top lane is the highest index), so "up" is +1.</summary>
    bool IClipCommands.MoveUp(bool overwrite) => MoveSelectedTracks(+1, overwrite);

    bool IClipCommands.MoveDown(bool overwrite) => MoveSelectedTracks(-1, overwrite);

    private static bool MoveSelectedTracks(int direction, bool overwrite)
    {
        // Only whole clips move: with an edge selection (trim edges) the arrow keys keep their navigation meaning
        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        HashSet<Clip> moving = [];
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i].SelectType == ClipSelectType.Full)
                moving.Add(selected[i]);
        }

        if (moving.Count == 0)
            return false;

        // Linked clips (e.g. the audio of a video clip) travel with their partners, like when dragging
        HashSet<int> linkIds = [];
        foreach (Clip c in moving)
        {
            if (c.LinkId is int id)
                linkIds.Add(id);
        }

        if (linkIds.Count > 0)
        {
            IReadOnlyList<Clip> all = TimelineEditor.Clips.GetAll();
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i].LinkId is int id && linkIds.Contains(id))
                    moving.Add(all[i]);
            }
        }

        moving.RemoveWhere(c => c.Track == null || c.Track.IsLocked);
        if (moving.Count == 0)
        {
            Playhead.Buzz();
            return true; // handled: the selection is just not movable
        }

        List<Clip> clips = [.. moving];

        // Without Shift the clips hop over tracks they don't fit on (nothing is overwritten); with Shift: exactly one track
        int trackDelta = direction;
        if (!overwrite && !TryFindFreeTrackDelta(clips, moving, direction, out trackDelta))
        {
            Playhead.Buzz();
            return true; // handled: there is simply no room in that direction
        }

        string label = direction > 0 ? "Move Clips Up" : "Move Clips Down";

        // A move past the top track creates the track; one past the bottom / onto a locked track throws and buzzes
        Run("Could not move clips", label, () => TimelineEditor.Clips.Move(clips, trackDelta, 0));

        // Keep the destination lane in view once the view has caught up with the engine change
        Dispatcher.UIThread.Post(() => RevealTrackOf(clips, trackDelta));
        return true;
    }

    /// <summary>
    /// The smallest track offset in the given direction at which every moving clip lands on an unlocked track with no
    /// clip of its own in the way (the moving clips themselves don't count, they leave their old spot). Tracks past the
    /// top one don't exist yet, so they are always free (the move creates them).
    /// </summary>
    private static bool TryFindFreeTrackDelta(List<Clip> clips, HashSet<Clip> moving, int direction, out int delta)
    {
        delta = 0;
        Timeline timeline = TimelineEditor.Timeline.GetActive();

        for (int step = 1; ; step++)
        {
            int d = direction * step;
            bool outOfRange = false;
            bool fits = true;

            for (int i = 0; i < clips.Count && fits && !outOfRange; i++)
            {
                Clip clip = clips[i];
                int target = clip.Track.Index + d;
                if (target < 0 || target >= Core.Limits.TrackCount)
                {
                    outOfRange = true;
                    break;
                }

                if (target >= timeline.Tracks.Count)
                    continue; // does not exist yet: empty

                Track track = timeline.Tracks[target];
                if (track.IsLocked)
                {
                    fits = false;
                    break;
                }

                List<Clip> existing = track.Clips;
                for (int j = 0; j < existing.Count; j++)
                {
                    Clip other = existing[j];
                    if (moving.Contains(other))
                        continue;
                    if (other.Start < clip.End && clip.Start < other.End)
                    {
                        fits = false;
                        break;
                    }
                }
            }

            if (outOfRange)
                return false;

            if (fits)
            {
                delta = d;
                return true;
            }
        }
    }

    /// <summary>Scrolls vertically, only as far as needed, so the lane the clips moved to is fully visible.</summary>
    private static void RevealTrackOf(List<Clip> clips, int trackDelta)
    {
        if (TimelineContext.Instance.ActiveCanvas is not { } canvas || clips.Count == 0)
            return;

        // The lane the group moved towards: the highest one when going up, the lowest when going down
        Track? lead = null;
        for (int i = 0; i < clips.Count; i++)
        {
            Track? t = clips[i].Track;
            if (t == null)
                continue;
            if (lead == null || (trackDelta > 0 ? t.Index > lead.Index : t.Index < lead.Index))
                lead = t;
        }

        if (lead == null)
            return;

        var state = canvas.State;
        float height = 0f;
        for (int i = 0; i < state.Tracks.Count; i++)
        {
            if (ReferenceEquals(state.Tracks[i].Model, lead))
            {
                height = (float)state.Tracks[i].Height;
                break;
            }
        }

        if (height <= 0f)
            return;

        // Content space (see the marquee: local = content - ScrollOffsetY, lanes live below the ruler)
        float top = canvas.TrackIndexToLocalY(lead.Index);
        float bottom = top + height;
        float visibleTop = state.ScrollOffsetY + TimelineLayout.RulerHeightLogical;
        float visibleBottom = state.ScrollOffsetY + canvas.ViewportHeight;

        if (top < visibleTop)
            TimelineCommands.Instance.ScrollVertical(top - visibleTop);
        else if (bottom > visibleBottom)
            TimelineCommands.Instance.ScrollVertical(bottom - visibleBottom);
    }

    void IClipCommands.Nest()
    {
        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        if (selected.Count == 0)
            return;

        Run("Could not nest clips", "Nest Clips", () => TimelineEditor.Clips.Nest(selected));
    }

    void IClipCommands.SaveToAssets()
    {
        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        if (selected.Count == 0)
            return;

        Run("Could not save to assets", "Save to Assets", () =>
        {
            SparkyEdit.AssetPanel.EditedClipAsset saved = TimelineEditor.Clips.SaveToAssets(selected);
            NotificationPortal.Instance.Show(new Notification
            {
                Type = NotificationType.Information,
                Title = "Saved to Assets",
                Content = $"{saved.Name} was added to the Assets panel.",
                DurationMs = 2500,
            });
        });
    }

    void IClipCommands.Paste()
    {
        if (SparkyEdit.EffectControlsPanel.EffectShortcutManager.TryPasteCopiedToSelected())
            return;

        if (AssetPlacement.TryPasteCopied()) // assets copied (Ctrl+C) in the asset panel: laid at the playhead like Enter there
            return;

        int playheadBefore = TimelineEditor.Timeline.GetActive().PlayheadPosition;

        Run("Could not paste clips", "Paste", TimelineEditor.Timeline.Paste);

        // A successful paste moves the playhead to the end of the pasted clips (and selects exactly those clips).
        // Nothing pasted (empty clipboard, failure) leaves the playhead where it was: leave the view alone too.
        int playheadAfter = TimelineEditor.Timeline.GetActive().PlayheadPosition;
        if (playheadAfter == playheadBefore)
            return;

        int start = playheadBefore;
        int end = playheadAfter;
        IReadOnlyList<Clip> pasted = TimelineEditor.Clips.GetSelected();
        if (pasted.Count > 0)
        {
            start = int.MaxValue;
            for (int i = 0; i < pasted.Count; i++)
            {
                start = Math.Min(start, pasted[i].Start);
                end = Math.Max(end, pasted[i].End);
            }
        }

        TimelineCommands.Instance.RevealFrames(start, end);
    }

    bool IClipCommands.CanPasteAttributes() => TimelineEditor.Timeline.CanPasteAttributes();

    void IClipCommands.PasteAttributes()
    {
        if (TimelineEditor.Clips.GetSelected().Count == 0)
            return;

        Run("Could not paste attributes", "Paste Attributes", TimelineEditor.Timeline.PasteAttributes);
    }

    bool IClipCommands.CanRemoveAttributes() => TimelineEditor.Timeline.CanRemoveAttributes();

    async void IClipCommands.RemoveAttributes()
    {
        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        if (selected.Count == 0 || !TimelineEditor.Timeline.CanRemoveAttributes())
        {
            Playhead.Buzz();
            return;
        }

        RemoveAttributesOptions? options;
        try
        {
            options = await RemoveAttributesWindow.Instance.Choose(selected);
        }
        catch (Exception ex)
        {
            CommandFailure.Report("Could not open remove attributes", ex);
            return;
        }

        if (options == null)
            return;

        Run("Could not remove attributes", "Remove Attributes", () => TimelineEditor.Timeline.RemoveAttributes(options));
    }

    void IClipCommands.Relink()
    {
        throw new System.NotImplementedException();
    }

    void IClipCommands.RippleDelete()
    {
        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        if (selected.Count == 0)
            return;

        Run("Could not ripple delete clips", "Ripple Delete", () => TimelineEditor.Clips.Delete(selected, ripple: true));
    }

    void IClipCommands.RippleTrimNext()
    {
        Run("Could not ripple trim to next edit", "Ripple Trim Next", TimelineEditor.Clips.RippleTrimNext);
    }

    void IClipCommands.RippleTrimPrevious()
    {
        Run("Could not ripple trim to previous edit", "Ripple Trim Previous", TimelineEditor.Clips.RippleTrimPrevious);
    }

    /// <summary>
    /// One engine write per command (a single StateChange and a single undo step, named by
    /// <paramref name="historyLabel"/>); illegal operations buzz the playhead, unexpected failures surface as a notification.
    /// </summary>
    private static void Run(string errorTitle, string historyLabel, Action action)
    {
        try
        {
            // The outermost scope wins the label, so operations called inside keep this command's name.
            using var _ = ChangeTracker.Track(label: historyLabel);
            action();
        }
        catch (Exception ex)
        {
            CommandFailure.Report(errorTitle, ex);
        }
    }

    /// <summary>Navigation stops playback first (like the step commands); illegal operations buzz, unexpected failures notify.</summary>
    private static void Navigate(string errorTitle, Action action)
    {
        try
        {
            PlaybackManager.Instance.StopPlayback();
            action();
        }
        catch (Exception ex)
        {
            CommandFailure.Report(errorTitle, ex);
        }
    }

    void IClipCommands.Customize() => _ = CustomizeAsync();

    private static async Task CustomizeAsync()
    {
        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        if (selected.Count == 0)
            return;

        // Nothing here can be edited: every selected clip sits on a locked track
        bool anyEditable = false;
        for (int i = 0; i < selected.Count; i++)
        {
            if (!selected[i].Track.IsLocked)
            {
                anyEditable = true;
                break;
            }
        }
        if (!anyEditable)
        {
            Playhead.Buzz();
            return;
        }

        ClipOptionsWindowResult? result;
        try
        {
            result = await ClipOptionsWindow.Instance.Customize(selected);
        }
        catch (Exception ex)
        {
            CommandFailure.Report("Could not open clip options", ex);
            return;
        }

        if (result == null)
            return;

        // Skip whatever was deleted / locked in the meantime
        HashSet<Clip> alive = [.. TimelineEditor.Clips.GetAll()];
        List<Clip> targets = [];
        for (int i = 0; i < selected.Count; i++)
        {
            if (alive.Contains(selected[i]) && !selected[i].Track.IsLocked)
                targets.Add(selected[i]);
        }
        if (targets.Count == 0)
            return;

        // One engine write: every change lands in the same undo step
        Run(
            "Could not update clips",
            "Clip Options",
            () =>
            {
                if (result.Color is { } color)
                    TimelineEditor.Clips.SetColor(targets, color.Color);
                if (result.IsEnabled is { } enabled)
                    TimelineEditor.Clips.SetEnabled(targets, enabled);
                if (result.FxEnabled is { } fx)
                    TimelineEditor.Clips.SetFxEnabled(targets, fx);
                if (result.Length != null || result.Gap != null || result.Speed != null)
                    TimelineEditor.Clips.SetLengthAndGap(targets, result.Length, result.Gap, result.Speed);
            }
        );
    }

    /// <summary>Selects everything of the current select type: all clips, all clip edges, all gaps, or all cuts.</summary>
    void IClipCommands.SelectAll()
    {
        if (TimelineContext.Instance.SelectType == TimelineSelectType.Cut)
        {
            var cuts = TimelineEditor.Cuts.GetAll();
            if (cuts.Count == 0)
                return;

            // Cuts and clips are never selected together
            if (TimelineEditor.Clips.GetSelected().Count > 0)
                Run("Could not deselect clips", "Deselect All", TimelineEditor.Clips.Deselect);
            TimelineEditor.Gaps.Deselect();
            TimelineEditor.Cuts.Select(cuts);
            return;
        }

        if (TimelineContext.Instance.SelectType == TimelineSelectType.Gap)
        {
            List<Gap> gaps = [];
            foreach (Gap gap in TimelineEditor.Gaps.GetAll())
            {
                if (!gap.Track.IsLocked)
                    gaps.Add(gap);
            }

            if (gaps.Count == 0)
                return;

            // Gaps and clips are never selected together
            if (TimelineEditor.Clips.GetSelected().Count > 0)
                Run("Could not deselect clips", "Deselect All", TimelineEditor.Clips.Deselect);
            TimelineEditor.Gaps.Select(gaps);
            return;
        }

        var all = TimelineEditor.Clips.GetAll();
        if (all.Count == 0)
            return;

        ClipSelectType type = TimelineContext.Instance.SelectType == TimelineSelectType.ClipEdges ? ClipSelectType.Edges : ClipSelectType.Full;
        var selects = new List<SelectClip>(all.Count);
        for (int i = 0; i < all.Count; i++)
            selects.Add(new SelectClip(all[i], type)); // Select skips locked tracks

        Run("Could not select clips", "Select All", () => TimelineEditor.Clips.Select(selects));
    }

    void IClipCommands.SetColor(LabelColor color)
    {
        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        if (selected.Count == 0)
            return;

        Run("Could not set clip color", "Label Color", () => TimelineEditor.Clips.SetColor(selected, color));
    }

    void IClipCommands.SetSpeed(double speed, bool isReversed)
    {
        throw new System.NotImplementedException();
    }

    /// <summary>Cuts the selected clips under the playhead in two (with none selected: the clips on the targeted tracks).</summary>
    void IClipCommands.SplitAtPlayhead()
    {
        Run("Could not split clips", "Split", TimelineEditor.Clips.SplitAtPlayhead);
    }

    void IClipCommands.ToggleEnabled()
    {
        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        if (selected.Count == 0)
            return;

        Run("Could not toggle clips", "Enable Clips", () => TimelineEditor.Clips.ToggleEnableSelected(selected));
    }

    void IClipCommands.ToggleViewLock()
    {
        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        if (selected.Count == 0)
            return;

        Run("Could not lock clips", "Lock Clips in Viewers", () => TimelineEditor.Clips.ToggleViewLockSelected(selected));
    }

    void IClipCommands.ToggleFx()
    {
        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        if (selected.Count == 0)
            return;

        // Same rule as ToggleEnableSelected: if any editable clip has effects on, turn all off; else all on.
        bool anyOn = false;
        for (int i = 0; i < selected.Count; i++)
        {
            if (!selected[i].Track.IsLocked && selected[i].FxEnabled)
            {
                anyOn = true;
                break;
            }
        }

        Run("Could not toggle effects", "Toggle Effects", () => TimelineEditor.Clips.SetFxEnabled(selected, !anyOn));
    }

    void IClipCommands.ToggleGroup()
    {
        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        if (selected.Count < 2)
            return;

        Run("Could not group clips", "Group Clips", () => TimelineEditor.Clips.ToggleGroup(selected));
    }

    void IClipCommands.ToggleStack()
    {
        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        if (selected.Count < 2)
            return;

        string label = TimelineEditor.Clips.AreStacked(selected) ? "Place Clips Next to Each Other" : "Stack Clips";
        Run("Could not arrange clips", label, () => TimelineEditor.Clips.ToggleStack(selected));
    }

    void IClipCommands.ToggleLink()
    {
        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        if (selected.Count < 2)
            return;

        Run("Could not link clips", "Link Clips", () => TimelineEditor.Clips.ToggleLink(selected));
    }

    void IClipCommands.UnNest()
    {
        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        if (selected.Count == 0)
            return;

        Run("Could not unnest clips", "Unnest Sequence", () => TimelineEditor.Clips.UnNest(selected));
    }

    void IClipCommands.MakeSequenceUnique()
    {
        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        if (selected.Count == 0)
            return;

        Run("Could not make the sequence unique", "Make Sequence Unique", () => TimelineEditor.Clips.MakeSequencesUnique(selected));
    }

    void IClipCommands.RenameSequences() => _ = RenameSequencesAsync();

    private static async Task RenameSequencesAsync()
    {
        // The distinct sequences of the selected sequence clips, in selection order (clips sharing a sequence count once)
        List<SparkyEdit.AssetPanel.SequenceAsset> sequences = [];
        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i].Type is ClipType.Sequence or ClipType.Project && selected[i].Asset is SparkyEdit.AssetPanel.SequenceAsset seq && !sequences.Contains(seq))
                sequences.Add(seq);
        }

        if (sequences.Count == 0)
            return;

        RenameSequenceResult? result;
        try
        {
            result = await RenameSequenceWindow.Instance.Prompt(sequences.Count, sequences[0].Name);
        }
        catch (Exception ex)
        {
            CommandFailure.Report("Could not open the rename dialog", ex);
            return;
        }

        string? name = result?.Name.Trim();
        if (string.IsNullOrEmpty(name))
            return;
        bool increment = result!.Increment;

        try
        {
            // Increment on: several sequences get "Name", "Name 2", "Name 3" ...; off: all get the same name
            for (int i = 0; i < sequences.Count; i++)
            {
                string newName = i == 0 || !increment ? name : $"{name} {i + 1}";
                SparkyEdit.AssetPanel.SequenceAsset seq = sequences[i];
                if (seq.Name == newName && seq.Timeline.Name == newName)
                    continue;

                // A sequence and its timeline share one name (the timeline tab shows it)
                seq.Name = newName;
                seq.Timeline.Name = newName;
                SparkyEdit.AssetPanel.Core.Instance.NotifyRenamed(seq);
            }

            TimelineContext.Instance.RefreshTabs?.Invoke();

            // Clip titles are cached in the view state: re-read them and redraw so the clips show the new name
            ClipSync.Instance.RefreshTitles();
            TimelineContext.Instance.ActiveCanvas?.Invalidate();
        }
        catch (Exception ex)
        {
            CommandFailure.Report("Could not rename the sequence", ex);
        }
    }

    bool IClipCommands.CanMakeSequenceUnique() => TimelineEditor.Clips.CanMakeSequencesUnique(TimelineEditor.Clips.GetSelected());

    void IClipCommands.SequenceSettings() => _ = SequenceSettingsAsync();

    private static async Task SequenceSettingsAsync()
    {
        List<SparkyEdit.AssetPanel.SequenceAsset> sequences = [];
        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i].Type is ClipType.Sequence or ClipType.Project && selected[i].Asset is SparkyEdit.AssetPanel.SequenceAsset seq && !sequences.Contains(seq))
                sequences.Add(seq);
        }

        if (sequences.Count == 0)
            return;

        Timeline firstTl = sequences[0].Timeline;
        SequenceSettingsResult? result;
        try
        {
            result = await SequenceSettingsWindow.Instance.Prompt(
                sequences.Count,
                sequences[0].Name,
                firstTl.Width,
                firstTl.Height,
                firstTl.FrameRate);
        }
        catch (Exception ex)
        {
            CommandFailure.Report("Could not open sequence settings", ex);
            return;
        }

        if (result == null)
            return;

        try
        {
            for (int i = 0; i < sequences.Count; i++)
                TimelineEditor.Timeline.SetSettings(result.Width, result.Height, result.FrameRate, sequences[i].Timeline);

            TimelineContext.Instance.RefreshTabs?.Invoke();
            TimelineContext.Instance.ActiveCanvas?.Invalidate();
        }
        catch (Exception ex)
        {
            CommandFailure.Report("Could not update sequence settings", ex);
        }
    }
}