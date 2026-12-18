using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.TextEffectsPanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TransitionControlsPanel;
using SparkyEdit.TransitionsPanel;
using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Features;

public class TransitionCommands : ITransitionCommands, ITransitionSettingsCommands, ISingleton<TransitionCommands>
{
    public static TransitionCommands Instance { get; } = new();

    // ------------------------------------------------------------------ script panel (SparkyEdit.ScriptPanel)

    /// <summary>
    /// For the Script panel: the same planning as <see cref="Apply(TransitionDefinition)"/> on the given clips, but errors are thrown to the caller instead of shown as notifications and no undo step is opened
    /// (the script run owns it). <paramref name="headOnly"/>: null = both edges, true = start only, false = end only. <paramref name="frames"/>: total length of the transition (null = one second).
    /// Returns the transitions that were added.
    /// </summary>
    public IReadOnlyList<Transition> ApplyForScript(TransitionDefinition kind, IReadOnlyList<Clip> clips, bool? headOnly, int? frames)
    {
        TransitionPlan plan = Plan(kind, clips, headOnly);
        if (!plan.Any2D)
            throw new InvalidOperationException(kind.IsAudio ? TransitionErrors.AudioOnlyMessage : TransitionErrors.TwoDOnlyMessage);
        if (plan.Targets.Count == 0)
            throw new InvalidOperationException("The track is locked.");
        if (plan.ToAdd.Count == 0)
            return [];

        if (frames is int total)
        {
            foreach (Transition t in plan.ToAdd)
            {
                if (t.Type == TransitionType.Between)
                {
                    t.LeftDuration = Math.Min(Math.Max(1, total / 2), Math.Max(1, t.ClipLeft!.Duration / 2));
                    t.RightDuration = Math.Min(Math.Max(1, total - (total / 2)), Math.Max(1, t.ClipRight!.Duration / 2));
                }
                else if (t.Type == TransitionType.Head)
                {
                    t.RightDuration = Math.Min(Math.Max(1, total), Math.Max(1, t.ClipRight!.Duration / 2));
                }
                else
                {
                    t.LeftDuration = Math.Min(Math.Max(1, total), Math.Max(1, t.ClipLeft!.Duration / 2));
                }
            }
        }

        if (plan.ToReplace.Count > 0)
            TimelineEditor.Transitions.Delete(plan.ToReplace);
        TimelineEditor.Transitions.Add(plan.ToAdd);
        foreach (Track track in plan.Touched)
            ClipOperations.UpdateTransitionsForTrack(track);
        return plan.ToAdd;
    }

    /// <summary>For the Script panel: <see cref="ApplyText(TextEffectPreset)"/> on the given clips, errors thrown to the caller, no undo step of its own. Returns the transitions that were added.</summary>
    public IReadOnlyList<Transition> ApplyTextForScript(TextEffectPreset preset, IReadOnlyList<Clip> clips, bool? headOnly)
    {
        string why = EffectCommands.WhyNotApplicableText(clips);
        if (why.Length > 0)
            throw new InvalidOperationException(why);

        TransitionPlan plan = PlanText(preset, clips, headOnly, out bool blocked);
        if (!plan.Any2D)
            throw new InvalidOperationException(TransitionErrors.TwoDOnlyMessage);
        if (plan.ToAdd.Count == 0)
        {
            if (blocked)
                throw new InvalidOperationException("That edge already has a transition between two clips. Remove it first to put a text transition there.");
            return [];
        }

        if (plan.ToReplace.Count > 0)
            TimelineEditor.Transitions.Delete(plan.ToReplace);
        TimelineEditor.Transitions.Add(plan.ToAdd);
        foreach (Track track in plan.Touched)
            ClipOperations.UpdateTransitionsForTrack(track);
        return plan.ToAdd;
    }

    /// <summary>Applies the look of a transition asset (see <see cref="Apply(TransitionDefinition)"/>).</summary>
    public void Apply(Asset asset)
    {
        if (asset is TransitionAsset transition && (TransitionLibrary.Resolve(transition) ?? TransitionLibrary.DefaultDefinition) is { } definition)
            Apply(definition);
    }

    public void ApplyDefault()
    {
        if (TransitionLibrary.DefaultDefinition is { } definition)
            Apply(definition);
    }

    /// <summary>
    /// Puts a transition of <paramref name="kind"/> on the selected clips, as one undo step: between two compatible neighbours that touch, on the head and tail of a clip
    /// that has no such neighbour (a clip with a Head / Tail edge selected only gets that edge). A transition that is already there takes the new look and keeps its length.
    /// Transitions only play on 2D clips: others in the selection (audio, 3D, ...) are left out, and when no 2D clip is selected nothing happens and the user is told why.
    /// </summary>
    public void Apply(TransitionDefinition kind)
    {
        Run("Could not apply transition", "Add Transition", () => ApplyToSelection(kind));
    }

    /// <summary>
    /// A transition card was dropped on <paramref name="clip"/>. <paramref name="atHead"/>: the pointer was on the clip's first half, so the transition goes on its start
    /// (between it and the clip before it when they touch), otherwise on its end. When the clip is part of a multiple selection the whole selection gets the transition
    /// (like Apply), so "select the clips, drag onto one of them" works too. Same 2D-only rule as Apply.
    /// </summary>
    public void ApplyToClip(TransitionDefinition kind, Clip clip, bool atHead)
    {
        Run("Could not apply transition", "Add Transition", () =>
        {
            IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
            if (clip.SelectType != ClipSelectType.None && selected.Count > 1)
                ApplyToClips(kind, selected, headOnly: null);
            else
                ApplyToClips(kind, [clip], headOnly: atHead);
        });
    }

    // ------------------------------------------------------------------ text transitions (Transitions tab, Text)

    /// <summary>
    /// Puts a text transition (an arrival preset of the Text Effects panel) on the selected text clips, as one undo step: a whole selected clip gets it on both edges, a selected edge only on that edge.
    /// It is a normal Head / Tail <see cref="Transition"/> (the end plays the preset mirrored, see <see cref="TextTransitions"/>), or a Between one on the cut of two touching text clips (the left text leaves, the right text arrives), so it is selected, resized, slid along with its clip and deleted like any other.
    /// </summary>
    public void ApplyText(TextEffectPreset preset)
    {
        Run("Could not apply text transition", "Add Transition", () => ApplyTextToClips(preset, TimelineEditor.Clips.GetSelected(), headOnly: null));
    }

    /// <summary>A text transition card was dropped on <paramref name="clip"/>: same rules as <see cref="ApplyToClip"/> (first half = its start, second half = its end, a multiple selection gets it whole).</summary>
    public void ApplyTextToClip(TextEffectPreset preset, Clip clip, bool atHead)
    {
        Run("Could not apply text transition", "Add Transition", () =>
        {
            IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
            if (clip.SelectType != ClipSelectType.None && selected.Count > 1)
                ApplyTextToClips(preset, selected, headOnly: null);
            else
                ApplyTextToClips(preset, [clip], headOnly: atHead);
        });
    }

    /// <summary>Ghost preview while a text transition card is dragged over a clip: the transitions a drop would create, as unattached models (see <see cref="PreviewForClip"/>).</summary>
    public IReadOnlyList<Transition> PreviewTextForClip(TextEffectPreset preset, Clip clip, bool atHead)
    {
        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        TransitionPlan plan = clip.SelectType != ClipSelectType.None && selected.Count > 1
            ? PlanText(preset, selected, headOnly: null, out _, TransitionLengthLimit.Current)
            : PlanText(preset, [clip], headOnly: atHead, out _, TransitionLengthLimit.Current);
        return plan.ToAdd;
    }

    private static void ApplyTextToClips(TextEffectPreset preset, IReadOnlyList<Clip> selected, bool? headOnly)
    {
        string why = EffectCommands.WhyNotApplicableText(selected);
        if (why.Length > 0)
            throw new InvalidOperationException(why);

        TransitionPlan plan = PlanText(preset, selected, headOnly, out bool blocked, TransitionLengthLimit.Current);

        if (!plan.Any2D)
        {
            NotificationPortal.Instance.Show(
                new Notification
                {
                    Type = NotificationType.Warning,
                    Title = TransitionErrors.TwoDOnlyTitle,
                    Content = TransitionErrors.TwoDOnlyMessage,
                    DurationMs = 6000,
                }
            );
            return;
        }

        if (plan.ToAdd.Count == 0)
        {
            if (blocked)
                throw new InvalidOperationException("That edge already has a transition between two clips. Remove it first to put a text transition there.");
            return;
        }

        if (plan.ToReplace.Count > 0)
            TimelineEditor.Transitions.Delete(plan.ToReplace);

        TimelineEditor.Transitions.Add(plan.ToAdd);

        // Sorts the track's transitions and trims a head and a tail that would meet on one clip
        foreach (Track track in plan.Touched)
            ClipOperations.UpdateTransitionsForTrack(track);
    }

    /// <summary>
    /// Works out which text transitions an apply would add / replace. An edge of a text clip that touches another text clip gets ONE transition between the two (the left text leaves, the right text
    /// arrives, one after the other), like a picture transition on a cut; an edge with no such neighbour gets a Head (start) or a Tail (end). A transition that is already on the edge takes the new preset
    /// and keeps its length; a PICTURE transition between two texts is replaced by the text one (<paramref name="blocked"/> is only set for a picture transition between a text and a clip that is not text). Pure: shared by the real apply and the drag ghost.
    /// </summary>
    private static TransitionPlan PlanText(TextEffectPreset preset, IReadOnlyList<Clip> selected, bool? headOnly, out bool blocked, TransitionLengthLimit? limit = null)
    {
        var result = new TransitionPlan();
        limit ??= TransitionLengthLimit.None; // (the Script panel passes none)
        bool limited = limit.IsActive;
        double fps = limited ? TimelineOperations.ActiveTimeline.FrameRate.ToFps() : 0;
        bool anyBlocked = false; // (an out parameter cannot be used inside the local function below)

        TransitionAsset asset = TransitionLibrary.AssetForText(preset);
        string presetKey = TransitionLibrary.IdOf(asset);
        HashSet<(Clip, Clip)> doneCuts = []; // a cut is reached from both of its clips when both are selected

        foreach (Clip clip in selected)
        {
            // A text switched to 3D still takes a transition on its own edge (Head / Tail); only the one between two texts needs both flat (see TextNeighbour)
            if (!EffectOperations.CanApplyTextPreset(clip) || !TransitionOperations.CanTextTransition(clip))
                continue;

            result.Any2D = true;
            if (clip.Track is not { IsLocked: false } track)
                continue;
            result.Targets.Add(clip);

            bool head = headOnly is { } onlyStart
                ? onlyStart
                : clip.SelectType is ClipSelectType.Full or ClipSelectType.Head or ClipSelectType.Edges or ClipSelectType.None;
            bool tail = headOnly is { } onlyHead
                ? !onlyHead
                : clip.SelectType is ClipSelectType.Full or ClipSelectType.Tail or ClipSelectType.Edges or ClipSelectType.None;

            void Edge(bool atHead)
            {
                // A text clip that touches this edge: one transition between the two instead of a Head and a Tail
                // (a 3D text refuses it: it gets its own Head / Tail instead)
                Clip? neighbour = TransitionOperations.CanVideoTransition(clip) ? TextNeighbour(track, clip, atHead) : null;
                if (neighbour != null)
                {
                    Clip left = atHead ? neighbour : clip;
                    Clip right = atHead ? clip : neighbour;
                    if (!doneCuts.Add((left, right)))
                        return;

                    // Whatever sits on the cut: a Tail of the left clip, a Head of the right clip, or a transition between the two
                    List<Transition> onCut = track.Transitions.FindAll(t =>
                        (ReferenceEquals(t.ClipLeft, left) && t.LeftDuration > 0) || (ReferenceEquals(t.ClipRight, right) && t.RightDuration > 0));

                    // A picture transition (Visual tab) between the two texts is simply replaced by the text transition, exactly like the Visual tab replaces a text one
                    Transition? sameBetween = onCut.Find(t => t.Type == TransitionType.Between && t.Asset is TransitionAsset same && TransitionLibrary.IdOf(same) == presetKey);
                    if (sameBetween != null && !limited)
                        return; // already this one

                    // Only a TEXT transition lends its length; a picture one that gets replaced starts from the preset's own default
                    Transition? tailOfLeft = onCut.Find(t => TextTransitions.IsText(t) && ReferenceEquals(t.ClipLeft, left) && t.LeftDuration > 0);
                    Transition? headOfRight = onCut.Find(t => TextTransitions.IsText(t) && ReferenceEquals(t.ClipRight, right) && t.RightDuration > 0);
                    int leftFrames = Math.Min(tailOfLeft?.LeftDuration ?? TextTransitions.DefaultFrames(preset, left), left.Duration);
                    int rightFrames = Math.Min(headOfRight?.RightDuration ?? TextTransitions.DefaultFrames(preset, right), right.Duration);
                    leftFrames = Math.Min(limit.WithDuration(leftFrames, fps, between: true), left.Duration); // the footer's duration (re-times an existing one too)
                    rightFrames = Math.Min(limit.WithDuration(rightFrames, fps, between: true, rightSide: true), right.Duration);
                    leftFrames = limit.CapSide(leftFrames, left.Duration, fps, between: true); // the footer's max % / seconds (new and existing alike, never longer)
                    rightFrames = limit.CapSide(rightFrames, right.Duration, fps, between: true);
                    if (sameBetween != null && leftFrames == sameBetween.LeftDuration && rightFrames == sameBetween.RightDuration)
                        return; // already this one, and short enough

                    foreach (Transition t in onCut)
                    {
                        if (!result.ToReplace.Contains(t))
                            result.ToReplace.Add(t);
                    }
                    result.ToAdd.Add(
                        new Transition
                        {
                            Asset = asset,
                            Type = TransitionType.Between,
                            ClipLeft = left,
                            ClipRight = right,
                            LeftDuration = leftFrames,
                            RightDuration = rightFrames,
                            Settings = sameBetween?.Settings,
                        }
                    );
                    result.Touched.Add(track);
                    return;
                }

                // Whatever sits on this edge of the clip: its Head / Tail transition, or a transition between it and its neighbour
                Transition? occupant = track.Transitions.Find(t => atHead
                    ? ReferenceEquals(t.ClipRight, clip) && t.RightDuration > 0
                    : ReferenceEquals(t.ClipLeft, clip) && t.LeftDuration > 0);

                if (occupant is { Type: TransitionType.Between })
                {
                    anyBlocked = true;
                    return;
                }
                bool sameKind = occupant is { Asset: TransitionAsset sameAsset } && TransitionLibrary.IdOf(sameAsset) == presetKey;
                if (sameKind && !limited)
                    return; // already this one

                int frames = occupant != null ? (atHead ? occupant.RightDuration : occupant.LeftDuration) : TextTransitions.DefaultFrames(preset, clip);
                frames = Math.Min(limit.WithDuration(frames, fps, between: false), clip.Duration); // the footer's duration (re-times an existing one too)
                frames = limit.CapSide(frames, clip.Duration, fps, between: false); // the footer's max % / seconds
                if (sameKind && frames == (atHead ? occupant!.RightDuration : occupant!.LeftDuration))
                    return; // already this one, and short enough
                if (occupant != null)
                    result.ToReplace.Add(occupant);

                result.ToAdd.Add(
                    new Transition
                    {
                        Asset = asset,
                        Type = atHead ? TransitionType.Head : TransitionType.Tail,
                        ClipLeft = atHead ? null : clip,
                        ClipRight = atHead ? clip : null,
                        LeftDuration = atHead ? 0 : frames,
                        RightDuration = atHead ? frames : 0,
                        Settings = sameKind ? occupant!.Settings : null,
                    }
                );
                result.Touched.Add(track);
            }

            if (head)
                Edge(true);
            if (tail)
                Edge(false);
        }

        blocked = anyBlocked;
        return result;
    }

    /// <summary>
    /// The text clip of the track that touches <paramref name="clip"/> on its start (<paramref name="atHead"/>: the one that ends exactly where it starts) or on its end (the one that starts exactly
    /// where it ends), or null. Only a text clip a text preset can play on, on a flat 2D layer, takes part in a transition between two texts.
    /// </summary>
    private static Clip? TextNeighbour(Track track, Clip clip, bool atHead)
    {
        foreach (Clip candidate in track.Clips)
        {
            if (ReferenceEquals(candidate, clip) || candidate.Type != ClipType.Text || !candidate.IsEnabled)
                continue;
            if ((atHead ? candidate.End == clip.Start : candidate.Start == clip.End) && EffectOperations.CanApplyTextPreset(candidate) && TransitionOperations.CanVideoTransition(candidate))
                return candidate;
        }
        return null;
    }

    private static void ApplyToSelection(TransitionDefinition kind)
    {
        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        if (selected.Count == 0)
            throw new InvalidOperationException("Select a clip, or two neighbouring clips, to apply a transition to.");

        ApplyToClips(kind, selected, headOnly: null);
    }

    private sealed class TransitionPlan
    {
        public bool Any2D;
        public List<Clip> Targets = [];
        public List<Transition> ToAdd = [];
        public List<Transition> ToReplace = [];
        public HashSet<Track> Touched = [];
    }

    /// <summary>
    /// Ghost preview while a transition card is dragged over the timeline: the transitions a drop on <paramref name="clip"/> would create
    /// (same rules as <see cref="ApplyToClip"/>), as unattached models. Nothing is written to the engine.
    /// </summary>
    public IReadOnlyList<Transition> PreviewForClip(TransitionDefinition kind, Clip clip, bool atHead)
    {
        IReadOnlyList<Clip> selected = TimelineEditor.Clips.GetSelected();
        TransitionPlan plan = clip.SelectType != ClipSelectType.None && selected.Count > 1
            ? Plan(kind, selected, headOnly: null, TransitionLengthLimit.Current)
            : Plan(kind, [clip], headOnly: atHead, TransitionLengthLimit.Current);
        return plan.ToAdd;
    }

    /// <summary>
    /// <paramref name="headOnly"/>: null = each clip's own selected edges decide (see <see cref="ClipSelectType"/>); true = only the start of the clip(s); false = only the end.
    /// </summary>
    private static void ApplyToClips(TransitionDefinition kind, IReadOnlyList<Clip> selected, bool? headOnly)
    {
        TransitionPlan plan = Plan(kind, selected, headOnly, TransitionLengthLimit.Current);

        if (!plan.Any2D)
        {
            NotificationPortal.Instance.Show(
                new Notification
                {
                    Type = NotificationType.Warning,
                    Title = kind.IsAudio ? TransitionErrors.AudioOnlyTitle : TransitionErrors.TwoDOnlyTitle,
                    Content = kind.IsAudio ? TransitionErrors.AudioOnlyMessage : TransitionErrors.TwoDOnlyMessage,
                    DurationMs = 6000,
                }
            );
            return;
        }

        if (plan.Targets.Count == 0)
            throw new InvalidOperationException("The track is locked.");

        if (plan.ToAdd.Count == 0)
            return;

        if (plan.ToReplace.Count > 0)
            TimelineEditor.Transitions.Delete(plan.ToReplace);

        TimelineEditor.Transitions.Add(plan.ToAdd);

        // Sorts the track's transitions and trims a head and a tail that would meet on one clip
        foreach (Track track in plan.Touched)
            ClipOperations.UpdateTransitionsForTrack(track);
    }

    /// <summary>Works out which transitions an apply would add / replace. Pure: shared by the real apply and the drag ghost.</summary>
    private static TransitionPlan Plan(TransitionDefinition kind, IReadOnlyList<Clip> selected, bool? headOnly, TransitionLengthLimit? limit = null)
    {
        var result = new TransitionPlan();

        // Clips that fit the transition (2D clips for a picture transition, audio clips for an audio one) on unlocked tracks only.
        // A linked video + audio selection is normal: the clips of the other kind are quietly left out.
        List<Clip> targets = result.Targets;
        foreach (Clip clip in selected)
        {
            if (!TransitionOperations.CanTransition(clip, kind))
                continue;

            result.Any2D = true;
            if (clip.Track is { IsLocked: false })
                targets.Add(clip);
        }

        if (!result.Any2D || targets.Count == 0)
            return result;

        var timeline = TimelineOperations.ActiveTimeline;
        double fps = timeline.FrameRate.ToFps();
        int length = Math.Max(2, (int)Math.Round(fps)); // one second by default
        limit ??= TransitionLengthLimit.None; // (the Script panel passes none: it names its own length)
        length = limit.TotalFrames(length, fps); // the footer's duration replaces it, the footer's "max seconds" cuts it down
        bool limited = limit.IsActive;
        bool timed = limit.DurationSeconds != null; // an exact duration: it also re-times a transition that is already there (longer or shorter)
        TransitionAsset asset = TransitionLibrary.AssetFor(kind);
        string kindId = kind.Id;

        List<Transition> toAdd = result.ToAdd;
        List<Transition> toReplace = result.ToReplace;
        HashSet<Track> touched = result.Touched;
        HashSet<(Clip?, Clip?)> done = [];

        // One cut (left + right), or one outer edge (only one of them)
        void Edge(Clip? left, Clip? right)
        {
            Clip anchor = (left ?? right)!;
            if (!done.Add((left, right)))
                return;

            Track track = anchor.Track;
            TransitionType type = left != null && right != null ? TransitionType.Between
                : left != null ? TransitionType.Tail
                : TransitionType.Head;

            Transition? existing = track.Transitions.Find(t => t.Type == type && ReferenceEquals(t.ClipLeft, left) && ReferenceEquals(t.ClipRight, right));
            bool sameKind = existing is { Asset: TransitionAsset same } && TransitionLibrary.IdOf(same) == kindId;
            if (sameKind && !limited)
                return; // already this one

            // New transitions use at most half of each clip (less with the footer's max %), so a head and a tail on one clip never run into each other
            int leftDuration = 0;
            int rightDuration = 0;
            if (existing != null)
            {
                leftDuration = existing.LeftDuration;
                rightDuration = existing.RightDuration;
                if (limited)
                {
                    // A footer limit also shortens a transition that is already there (never lengthens it), so one Apply with "10 %" fixes the ones put on earlier too.
                    // A footer duration is different: it sets the length, so the existing one is re-timed to it (still within the limits and half a clip)
                    int total = limit.MaxSeconds != null || timed ? length : int.MaxValue;
                    if (timed)
                    {
                        leftDuration = type == TransitionType.Between ? total / 2 : type == TransitionType.Tail ? total : 0;
                        rightDuration = type == TransitionType.Between ? total - total / 2 : type == TransitionType.Head ? total : 0;
                    }
                    if (type == TransitionType.Between)
                    {
                        leftDuration = Math.Min(leftDuration, Math.Min(total / 2, limit.SideFrames(left!.Duration)));
                        rightDuration = Math.Min(rightDuration, Math.Min(total - total / 2, limit.SideFrames(right!.Duration)));
                    }
                    else if (type == TransitionType.Head)
                    {
                        rightDuration = Math.Min(rightDuration, Math.Min(total, limit.SideFrames(right!.Duration)));
                    }
                    else
                    {
                        leftDuration = Math.Min(leftDuration, Math.Min(total, limit.SideFrames(left!.Duration)));
                    }

                    if (sameKind && leftDuration == existing.LeftDuration && rightDuration == existing.RightDuration)
                        return; // already this one, and short enough
                }
            }
            else if (type == TransitionType.Between)
            {
                leftDuration = Math.Min(length / 2, limit.SideFrames(left!.Duration));
                rightDuration = Math.Min(length - length / 2, limit.SideFrames(right!.Duration));
            }
            else if (type == TransitionType.Head)
            {
                rightDuration = Math.Min(length, limit.SideFrames(right!.Duration));
            }
            else
            {
                leftDuration = Math.Min(length, limit.SideFrames(left!.Duration));
            }

            if (existing != null && !toReplace.Contains(existing))
                toReplace.Add(existing);
            if (type == TransitionType.Between)
            {
                foreach (Transition t in track.Transitions)
                {
                    if (((t.Type == TransitionType.Head && ReferenceEquals(t.ClipRight, right))
                        || (t.Type == TransitionType.Tail && ReferenceEquals(t.ClipLeft, left)))
                        && !toReplace.Contains(t))
                    {
                        toReplace.Add(t);
                    }
                }
            }

            toAdd.Add(
                new Transition
                {
                    Asset = asset,
                    Type = type,
                    ClipLeft = left,
                    ClipRight = right,
                    LeftDuration = leftDuration,
                    RightDuration = rightDuration,
                    Settings = sameKind ? existing!.Settings : null, // only the length changed: keep what the user set on it
                }
            );
            touched.Add(track);
        }

        foreach (Clip clip in targets)
        {
            bool head = headOnly is { } onlyStart
                ? onlyStart
                : clip.SelectType is ClipSelectType.Full or ClipSelectType.Head or ClipSelectType.Edges or ClipSelectType.None;
            bool tail = headOnly is { } onlyHead
                ? !onlyHead
                : clip.SelectType is ClipSelectType.Full or ClipSelectType.Tail or ClipSelectType.Edges or ClipSelectType.None;

            if (head)
                Edge(NeighbourEndingAt(clip.Track, clip.Start, kind), clip);
            if (tail)
                Edge(clip, NeighbourStartingAt(clip.Track, clip.End, kind));
        }

        return result;
    }

    /// <summary>
    /// The compatible clip of the track that ends exactly at <paramref name="frame"/> (the one to the left of a cut), or null. Any two compatible 2D visual clips
    /// (video, image, text, vector, sequence...) or two audio clips can share a transition across their cut.
    /// </summary>
    private static Clip? NeighbourEndingAt(Track track, int frame, TransitionDefinition kind)
    {
        foreach (Clip candidate in track.Clips)
        {
            if (candidate.End == frame && TransitionOperations.CanTransition(candidate, kind))
                return candidate;
        }
        return null;
    }

    /// <summary>The compatible clip of the track that starts exactly at <paramref name="frame"/> (the one to the right of a cut), or null. Same compatibility rule as <see cref="NeighbourEndingAt"/>.</summary>
    private static Clip? NeighbourStartingAt(Track track, int frame, TransitionDefinition kind)
    {
        foreach (Clip candidate in track.Clips)
        {
            if (candidate.Start == frame && TransitionOperations.CanTransition(candidate, kind))
                return candidate;
        }
        return null;
    }

    public void Delete()
    {
        IReadOnlyList<Transition> selected = TimelineEditor.Transitions.GetSelected();
        if (selected.Count == 0)
            return;

        Run("Could not delete transitions", "Delete Transitions", () => TimelineEditor.Transitions.Delete(selected));
    }

    public void Deselect()
    {
        Run("Could not deselect transitions", "Deselect Transitions", TimelineEditor.Transitions.Deselect);
    }

    public void GoToFirst() => Navigate("Could not go to first transition", TimelineEditor.Transitions.GoToFirst);

    public void GoToLast() => Navigate("Could not go to last transition", TimelineEditor.Transitions.GoToLast);

    public void GoToNext() => Navigate("Could not go to next transition", TimelineEditor.Transitions.GoToNext);

    public void GoToPrevious() => Navigate("Could not go to previous transition", TimelineEditor.Transitions.GoToPrevious);

    public void SelectAll()
    {
        IReadOnlyList<Transition> all = TimelineEditor.Transitions.GetAll();
        if (all.Count == 0)
            return;

        Run("Could not select transitions", "Select Transitions", () => TimelineEditor.Transitions.Select(all));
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

    // ------------------------------------------------------------------ Transition Controls panel (ITransitionSettingsCommands)

    public IReadOnlyList<Transition> GetTargets() => TimelineContext.Instance.ActiveTimeline == null ? [] : TimelineEditor.Transitions.GetSelected();

    public int PlayheadFrame =>
        TimelineContext.Instance.ActiveState is { IsScrubbing: true } state ? state.PlayheadFramePreview : TimelineContext.Instance.ActiveTimeline?.PlayheadPosition ?? 0; // follows a scrub in progress

    public void SetParam(IReadOnlyList<Transition> targets, int index, double value)
    {
        string name = ParamName(targets, index);
        Run($"Could not change {name}", "Set " + name, () => Write(targets, tr => TransitionSettingsMath.WithParam(TransitionSettingsMath.DefinitionOf(tr), tr.Settings, index, value)));
    }

    public void ResetParam(IReadOnlyList<Transition> targets, int index)
    {
        string name = ParamName(targets, index);
        Run($"Could not reset {name}", "Reset " + name, () => Write(targets, tr => TransitionSettingsMath.ResetParam(TransitionSettingsMath.DefinitionOf(tr), tr.Settings, index)));
    }

    public void SetCurve(IReadOnlyList<Transition> targets, SpeedCurve? curve) =>
        Run("Could not change the speed curve", "Set Transition Speed Curve", () => Write(targets, tr => TransitionSettingsMath.WithCurve(TransitionSettingsMath.DefinitionOf(tr), tr.Settings, curve)));

    public void SetSound(IReadOnlyList<Transition> targets, string? sound) =>
        Run("Could not change the sound effect", "Set Transition Sound", () => Write(targets, tr => TransitionSettingsMath.WithSound(TransitionSettingsMath.DefinitionOf(tr), tr.Settings, sound)));

    public void SetSoundVolume(IReadOnlyList<Transition> targets, double percent) =>
        Run("Could not change the sound effect volume", "Set Transition Sound Volume", () => Write(targets, tr => TransitionSettingsMath.WithSoundVolume(TransitionSettingsMath.DefinitionOf(tr), tr.Settings, percent)));

    public void SetSoundStretch(IReadOnlyList<Transition> targets, bool stretch) =>
        Run("Could not change the sound effect stretch", "Set Transition Sound Stretch", () => Write(targets, tr => TransitionSettingsMath.WithSoundStretch(TransitionSettingsMath.DefinitionOf(tr), tr.Settings, stretch)));

    public void ResetAll(IReadOnlyList<Transition> targets) =>
        Run("Could not reset the transition", "Reset Transition Settings", () => Write(targets, _ => null));

    private static string ParamName(IReadOnlyList<Transition> targets, int index)
    {
        TransitionDefinition? def = targets.Count > 0 ? TransitionSettingsMath.DefinitionOf(targets[0]) : null;
        return def != null && index >= 0 && index < def.Params.Count ? def.Params[index].Name : "Transition Parameter";
    }

    /// <summary>The new settings of every target (one engine write). A target the change does not apply to keeps what it has.</summary>
    private static void Write(IReadOnlyList<Transition> targets, Func<Transition, TransitionSettings?> next)
    {
        if (targets.Count == 0)
            return;
        var settings = new List<TransitionSettings?>(targets.Count);
        foreach (Transition tr in targets)
            settings.Add(next(tr));
        TimelineEditor.Transitions.SetSettings(targets, settings);
    }

    /// <summary>One engine write per command (one StateChange, one undo step named by <paramref name="historyLabel"/>).</summary>
    private static void Run(string errorTitle, string historyLabel, Action action)
    {
        try
        {
            using var _ = ChangeTracker.Track(label: historyLabel);
            action();
        }
        catch (Exception ex)
        {
            CommandFailure.Report(errorTitle, ex);
        }
    }
}
