using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Core;

internal static class TimelineClipboard
{
    internal readonly record struct ClipEntry(
        int TrackIndex,
        int Offset,
        int Duration,
        ClipType Type,
        Asset? Asset,
        double Speed,
        bool IsReversed,
        int SourceIn,
        int? LinkId,
        int? GroupId,
        ClipLook Look // colour, on/off switches, effects AND the shared transform: one value, so a copy can never forget one of them (see ClipLook)
    );

    internal readonly record struct TransitionEntry(
        TransitionType Type,
        Asset Asset,
        int LeftIndex,
        int RightIndex,
        int LeftDuration,
        int RightDuration,
        TransitionSettings? Settings
    );

    internal sealed record Snapshot(ClipEntry[] Clips, TransitionEntry[] Transitions);

    internal static Snapshot? Current;
}

public partial class TimelineOperations
{
    public void Copy()
    {
        TimelineClipboard.Snapshot? snapshot = BuildSnapshot(TimelineEditor.Clips.GetSelected(), out _);
        if (snapshot != null)
            TimelineClipboard.Current = snapshot;
    }

    /// <summary>
    /// Alt-drag: copies <paramref name="clips"/> (with their effects and the transitions between them) to
    /// (track + trackDelta, start + frameDelta) as one undo step, and selects the copies. The originals stay untouched.
    /// Does not touch the clipboard or the playhead.
    /// </summary>
    public void DuplicateClips(IReadOnlyList<Clip> clips, int trackDelta, int frameDelta)
    {
        TimelineClipboard.Snapshot? snapshot = BuildSnapshot(clips, out int anchor);
        if (snapshot == null)
            return;

        PasteSnapshot(snapshot, anchor + frameDelta, trackDelta, "Duplicate Clips", movePlayhead: false);
    }

    private static TimelineClipboard.Snapshot? BuildSnapshot(IReadOnlyList<Clip> selected, out int anchor)
    {
        anchor = int.MaxValue;
        if (selected.Count == 0)
            return null;

        anchor = int.MaxValue;
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i].Start < anchor)
                anchor = selected[i].Start;
        }

        var clipEntries = new TimelineClipboard.ClipEntry[selected.Count];
        var indexOf = new Dictionary<Clip, int>(selected.Count);
        var tracks = new HashSet<Track>();

        for (int i = 0; i < selected.Count; i++)
        {
            Clip c = selected[i];
            clipEntries[i] = new TimelineClipboard.ClipEntry(
                c.Track.Index,
                c.Start - anchor,
                c.Duration,
                c.Type,
                c.Asset,
                c.Speed,
                c.IsReversed,
                c.SourceIn,
                c.LinkId,
                c.GroupId,
                c.Look
            );

            indexOf[c] = i;
            tracks.Add(c.Track);
        }

        var transitionEntries = new List<TimelineClipboard.TransitionEntry>();
        foreach (Track track in tracks)
        {
            foreach (Transition tr in track.Transitions)
            {
                int left = -1,
                    right = -1;

                bool leftOk = tr.ClipLeft == null || indexOf.TryGetValue(tr.ClipLeft, out left);
                bool rightOk = tr.ClipRight == null || indexOf.TryGetValue(tr.ClipRight, out right);
                if (!leftOk || !rightOk)
                    continue;

                if (tr.ClipLeft == null)
                    left = -1;
                if (tr.ClipRight == null)
                    right = -1;

                transitionEntries.Add(
                    new TimelineClipboard.TransitionEntry(
                        tr.Type,
                        tr.Asset,
                        left,
                        right,
                        tr.LeftDuration,
                        tr.RightDuration,
                        tr.Settings
                    )
                );
            }
        }

        return new TimelineClipboard.Snapshot(clipEntries, [.. transitionEntries]);
    }

    public void Paste()
    {
        var snapshot = TimelineClipboard.Current;
        if (snapshot == null || snapshot.Clips.Length == 0)
            return;

        PasteSnapshot(snapshot, ActiveTimeline.PlayheadPosition, 0, "Paste", movePlayhead: true);
    }

    /// <summary>True when the clipboard holds at least one copied clip whose attributes can be pasted onto other clips.</summary>
    public bool CanPasteAttributes() => TimelineClipboard.Current != null && TimelineClipboard.Current.Clips.Length > 0;

    /// <summary>
    /// "Paste Attributes": gives every selected clip the attributes of the copied clip (the clipboard is NOT consumed and no clip is created or moved).
    /// What is taken over: ALL effect values and keyframes (Transform, Opacity, Volume, the Effects-panel effects and their order, the text look ...),
    /// the Effects on/off switch, the clip on/off switch, the label colour, the viewer lock and the shared transform (when the target can join one).
    /// What stays: position, length, track, source media, speed, links and groups (they define WHICH media plays WHEN, not how it looks).
    /// With several copied clips the first one of the same type as the target is the source (the first copied clip when none matches).
    /// A source of another type gives only what the target can have (an effect that does not apply to its type is left out). One undo step.
    /// </summary>
    public void PasteAttributes()
    {
        TimelineClipboard.Snapshot? snapshot = TimelineClipboard.Current;
        if (snapshot == null || snapshot.Clips.Length == 0)
            return;

        IReadOnlyList<Clip> targets = TimelineEditor.Clips.GetSelected();
        if (targets.Count == 0)
            return;

        using var _ = ChangeTracker.Track(label: "Paste Attributes");
        for (int i = 0; i < targets.Count; i++)
        {
            Clip clip = targets[i];
            if (clip.Track == null || clip.Track.IsLocked)
                continue;

            TimelineClipboard.ClipEntry source = PickAttributeSource(snapshot.Clips, clip.Type);

            ClipEffects? effects = AttributeEffects(source, clip);
            if (!Equals(effects, clip.Effects))
                clip.Effects = effects;

            clip.FxEnabled = source.Look.FxEnabled;
            clip.IsEnabled = source.Look.IsEnabled;
            clip.Color = source.Look.Color;
            clip.IsViewLocked = source.Look.IsViewLocked;

            // The group the copied clip moves with comes along when the target can join one (audio and adjustment layers cannot). A copied clip WITHOUT a group never pulls the target out of its own.
            if (source.Look.SharedTransform is { } group && SharedTransforms.CanJoin(clip) && !ReferenceEquals(clip.SharedTransform, group))
                clip.SharedTransform = group;

            if (source.Look.TemplateClipId is int tplId && ClipTemplates.CanUseTemplate(clip) && clip.Id != tplId)
                clip.TemplateClipId = tplId;
        }
    }

    private static TimelineClipboard.ClipEntry PickAttributeSource(TimelineClipboard.ClipEntry[] entries, ClipType targetType)
    {
        for (int i = 0; i < entries.Length; i++)
        {
            if (entries[i].Type == targetType)
                return entries[i];
        }
        return entries[0];
    }

    /// <summary>The effects the target gets from the source entry: all of them for a clip of the same type, otherwise only the ones that apply to the target.</summary>
    private static ClipEffects? AttributeEffects(TimelineClipboard.ClipEntry source, Clip target)
    {
        ClipEffects? effects = source.Look.Effects;

        // A text made before the Text effect existed carries its look in the asset: seed it, so the look travels with the effects (the words themselves stay with the target's asset)
        if (source.Type == ClipType.Text && target.Type == ClipType.Text && source.Asset is TextAsset textAsset)
            effects = TextStyling.Seed(textAsset, effects);

        if (effects == null || source.Type == target.Type)
            return effects;

        List<EffectInstance> kept = new(effects.Items.Count);
        foreach (EffectInstance inst in effects.Items)
        {
            EffectDef? def = EffectRegistry.Find(inst.Ref.DefId);
            if (def == null || !def.AppliesToClip(target))
                continue;
            if (def.IsApplied && !EffectOperations.CanApply(target, SparkyEdit.EffectsPanel.EffectLibrary.Find(inst.Ref.DefId)))
                continue;

            List<ParamEntry> entries = new(inst.Entries.Count);
            foreach (ParamEntry entry in inst.Entries)
            {
                if (EffectRegistry.FindParam(inst.Ref.DefId, entry.Key)?.AppliesToClip(target) == false)
                    continue;
                entries.Add(entry);
            }
            kept.Add(inst with { Entries = entries });
        }
        return ClipEffects.Create(kept);
    }

    /// <summary>True when the clip carries any effect or non-default look attribute that can be removed.</summary>
    public static bool HasRemovableAttributes(Clip clip) =>
        (clip.Effects != null && clip.Effects.Items.Count > 0)
        || clip.SharedTransform != null
        || clip.TemplateClipId != null
        || clip.Color != null
        || !clip.FxEnabled
        || !clip.IsEnabled
        || clip.IsViewLocked;

    /// <summary>True when at least one selected unlocked clip has a removable attribute.</summary>
    public bool CanRemoveAttributes()
    {
        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        for (int i = 0; i < selected.Count; i++)
        {
            Clip clip = selected[i];
            if (clip.Track is { IsLocked: false } && HasRemovableAttributes(clip))
                return true;
        }
        return false;
    }

    /// <summary>
    /// "Remove Attributes": removes the chosen effects and resets the chosen look switches on every selected unlocked clip.
    /// Position, length, track, source media, speed, links and groups are left untouched. One undo step.
    /// </summary>
    public void RemoveAttributes(RemoveAttributesOptions? options = null)
    {
        options ??= RemoveAttributesOptions.All;

        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        if (selected.Count == 0)
            return;

        List<Clip> editable = new(selected.Count);
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i].Track is { IsLocked: false })
                editable.Add(selected[i]);
        }
        if (editable.Count == 0)
            return;

        bool anyChange = false;
        for (int i = 0; i < editable.Count && !anyChange; i++)
        {
            Clip clip = editable[i];
            if (clip.Effects is { Items.Count: > 0 } effects)
            {
                if (options.EffectDefIds == null)
                {
                    anyChange = true;
                }
                else if (options.EffectDefIds.Count > 0)
                {
                    foreach (EffectInstance inst in effects.Items)
                    {
                        if (options.EffectDefIds.Contains(inst.Ref.DefId))
                        {
                            anyChange = true;
                            break;
                        }
                    }
                }
            }
            if (!anyChange && (
                (options.RemoveSharedTransform && clip.SharedTransform != null)
                || (options.RemoveTemplate && clip.TemplateClipId != null)
                || (options.ResetColor && clip.Color != null)
                || (options.ResetFxEnabled && !clip.FxEnabled)
                || (options.ResetEnabled && !clip.IsEnabled)
                || (options.ResetViewLock && clip.IsViewLocked)))
            {
                anyChange = true;
            }
        }
        if (!anyChange)
            return;

        using var _ = ChangeTracker.Track(label: "Remove Attributes");
        var rampSpans = SpeedRampTimeline.CaptureSpans(editable);
        EffectRef? removedRamp = null;
        EffectRef? removedReverse = null;
        bool touchedTransform = false;

        for (int i = 0; i < editable.Count; i++)
        {
            Clip clip = editable[i];
            if (clip.Effects is { Items.Count: > 0 } effects)
            {
                if (options.EffectDefIds == null)
                {
                    foreach (EffectInstance inst in effects.Items)
                    {
                        if (inst.Ref.DefId == SpeedRamp.DefId)
                            removedRamp = inst.Ref;
                        if (inst.Ref.DefId == ReverseEffect.DefId)
                            removedReverse = inst.Ref;
                        if (inst.Ref.DefId == EffectRegistry.Transform.Id)
                            touchedTransform = true;
                    }
                    clip.Effects = null;
                }
                else if (options.EffectDefIds.Count > 0)
                {
                    List<EffectInstance> kept = new(effects.Items.Count);
                    foreach (EffectInstance inst in effects.Items)
                    {
                        if (options.EffectDefIds.Contains(inst.Ref.DefId))
                        {
                            if (inst.Ref.DefId == SpeedRamp.DefId)
                                removedRamp = inst.Ref;
                            if (inst.Ref.DefId == ReverseEffect.DefId)
                                removedReverse = inst.Ref;
                            if (inst.Ref.DefId == EffectRegistry.Transform.Id)
                                touchedTransform = true;
                        }
                        else
                        {
                            kept.Add(inst);
                        }
                    }
                    if (kept.Count != effects.Items.Count)
                        clip.Effects = kept.Count == 0 ? null : ClipEffects.Create(kept);
                }
            }

            if (options.RemoveSharedTransform && clip.SharedTransform != null)
                clip.SharedTransform = null;
            if (options.RemoveTemplate && clip.TemplateClipId != null)
                clip.TemplateClipId = null;
            if (options.ResetColor && clip.Color != null)
                clip.Color = null;
            if (options.ResetFxEnabled && !clip.FxEnabled)
                clip.FxEnabled = true;
            if (options.ResetEnabled && !clip.IsEnabled)
                clip.IsEnabled = true;
            if (options.ResetViewLock && clip.IsViewLocked)
                clip.IsViewLocked = false;
        }

        if (removedRamp is { } rampFx)
            SpeedRampTimeline.OnRemoved(editable, rampSpans, rampFx);
        else if (rampSpans != null)
            SpeedRampTimeline.MirrorAndSync(editable, rampSpans);
        if (removedReverse is { } revFx)
            ReverseEffect.Sync(editable, revFx, mirror: true);
        if (touchedTransform)
            TransitionOperations.RemoveBetweenOn3D(editable);
    }

    private void PasteSnapshot(
        TimelineClipboard.Snapshot snapshot,
        int origin,
        int trackDelta,
        string label,
        bool movePlayhead
    )
    {
        TimelineClipboard.ClipEntry[] entries = snapshot.Clips;
        Timeline timeline = ActiveTimeline;

        Dictionary<int, int> linkMap = [];
        Dictionary<int, int> groupMap = [];

        List<Clip> clips = new(entries.Length);
        List<int> optionToEntry = new(entries.Length);
        HashSet<Asset>? usedTemplateAssets = null;
        int pasteEnd = origin;

        for (int i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            int trackIndex = e.TrackIndex + trackDelta;
            if (trackIndex < 0 || trackIndex >= Limits.TrackCount)
                continue;

            // The track must NOT be created here: this runs before the tracker scope below opens, so the tracker's "before" snapshot would
            // already contain the new track, report no AddedTracks, and the UI would never learn about it (the pasted / duplicated clips
            // on it would not show up). ClipOperations.Add creates it inside the scope. A track that does not exist yet cannot be locked.
            if (trackIndex < timeline.Tracks.Count && timeline.Tracks[trackIndex].IsLocked)
                continue;

            int start = origin + e.Offset;
            int end = start + e.Duration;
            if (end > Limits.TimelineMaxFrames)
                continue;

            Asset? clipAsset = e.Asset;
            if (e.Type == ClipType.Template && clipAsset is TemplateAsset tplAsset)
            {
                usedTemplateAssets ??= [];
                if (ClipTemplates.IsAssetInTimeline(timeline, tplAsset) || !usedTemplateAssets.Add(tplAsset))
                {
                    clipAsset = ClipTemplates.CreateUniqueCopy(tplAsset);
                    usedTemplateAssets.Add(clipAsset);
                }
            }

            clips.Add(
                new Clip
                {
                    TrackIndex = trackIndex,
                    Type = e.Type,
                    Start = start,
                    Duration = e.Duration,
                    Asset = clipAsset,
                    Speed = e.Speed,
                    IsReversed = e.IsReversed,
                    SourceIn = e.SourceIn,
                    LinkId = Remap(linkMap, e.LinkId),
                    GroupId = Remap(groupMap, e.GroupId),
                    Look = e.Look, // includes the shared transform: a pasted / duplicated clip stays in its group
                }
            );
            optionToEntry.Add(i);

            if (end > pasteEnd)
                pasteEnd = end;
        }

        if (clips.Count == 0)
            throw ClipErrors.NothingPasted();

        using var _ = ChangeTracker.Track(label: label);

        TimelineEditor.Clips.Deselect();
        TimelineEditor.Clips.Add(clips);
        IReadOnlyList<Clip> created = clips;

        Clip?[] byEntry = new Clip?[entries.Length];
        List<SelectClip> selects = new(created.Count);
        for (int k = 0; k < created.Count; k++)
        {
            if (!ClipOperations.IsClipAlive(created[k]))
                continue;
            byEntry[optionToEntry[k]] = created[k];
            selects.Add(new SelectClip(created[k], ClipSelectType.Full));
        }
        TimelineEditor.Clips.Select(selects);

        PasteTransitions(snapshot.Transitions, byEntry);

        if (movePlayhead)
            timeline.PlayheadPosition = pasteEnd;
    }

    private static void PasteTransitions(
        TimelineClipboard.TransitionEntry[] entries,
        Clip?[] byEntry
    )
    {
        if (entries.Length == 0)
            return;

        List<Transition> toCreate = new(entries.Length);
        HashSet<Track> touched = [];

        for (int i = 0; i < entries.Length; i++)
        {
            var e = entries[i];

            Clip? left = e.LeftIndex >= 0 ? byEntry[e.LeftIndex] : null;
            Clip? right = e.RightIndex >= 0 ? byEntry[e.RightIndex] : null;

            if (e.LeftIndex >= 0 && left == null)
                continue;
            if (e.RightIndex >= 0 && right == null)
                continue;

            if (e.Type == TransitionType.Between)
            {
                if (left == null || right == null)
                    continue;
                if (left.Track != right.Track || left.End != right.Start)
                    continue;
            }

            int ld = left != null ? Math.Min(e.LeftDuration, left.Duration) : 0;
            int rd = right != null ? Math.Min(e.RightDuration, right.Duration) : 0;
            if (ld + rd <= 0)
                continue;
            if (e.Type == TransitionType.Head && rd <= 0)
                continue;
            if (e.Type == TransitionType.Tail && ld <= 0)
                continue;

            toCreate.Add(
                new Transition
                {
                    Asset = e.Asset,
                    Type = e.Type,
                    ClipLeft = left,
                    ClipRight = right,
                    LeftDuration = ld,
                    RightDuration = rd,
                    Settings = e.Settings,
                }
            );

            touched.Add((left ?? right)!.Track);
        }

        if (toCreate.Count == 0)
            return;

        TimelineEditor.Transitions.Add(toCreate);

        foreach (Track track in touched)
        {
            ClipOperations.UpdateTransitionsForTrack(track);
        }
    }

    private static int? Remap(Dictionary<int, int> map, int? oldId)
    {
        if (!oldId.HasValue)
            return null;
        if (!map.TryGetValue(oldId.Value, out int newId))
        {
            newId = Clip.GenerateNextId();
            map[oldId.Value] = newId;
        }
        return newId;
    }
}
