namespace SparkyEdit.EffectControlsPanel;

using SparkyEdit.AssetPanel;
using SparkyEdit.EffectsPanel;
using SparkyEdit.Helpers;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using SparkyEdit.PlaybackPipeline.SceneComposition;

// EFFECT CONTROLS PANEL: what the view shows.
//   EffectControlsContext  only HOLDS values (like AssetPanelContext).
//   ModelBuilder           pure function (targets, playhead, scrub?) -> PanelModel. No Avalonia, no engine calls: unit-testable.
//   MULTI-SELECTION: parameters are AGGREGATED. A section is shown when ANY target supports it (audio + video shows both Volume and
//   Transform); the clips that do not support it simply do not take part in it. "Mixed" is tracked PER COMPONENT.
//   KEYS of several clips follow the rules in KeyAggregation: LOCAL time only (second 2 = second 2 of every clip), lanes as long as the
//   longest clip, a key is shown only without conflict, locked clips do not vote.
//   Clips on locked tracks are listed but cannot be edited; a section whose clips are ALL locked is read-only, and so is the panel when every target is.

public enum PanelMode
{
    NoProject,
    NothingSelected,
    Unsupported,
    Ready,
}

public sealed record RowModel(
    ParamDef Def,
    ParamValue Value, // value of the first target
    Components Mixed, // components where the targets disagree
    bool IsOverridden, // differs from the default in at least one target
    bool IsEnabled, // false: EnabledWhen not met, or read-only
    bool Animated = false, // at least one target animates this parameter (keyframing on, has keys)
    bool KeyHere = false, // every clip long enough to reach the local playhead time has a key exactly there
    bool HasPrev = false, // a shown key exists before the playhead
    bool HasNext = false, // a shown key exists after the playhead
    IReadOnlyList<Keyframe>? Keys = null, // the keys the lanes show and edit: aggregated over the targets (KeyAggregation), frames are clip-local times
    bool HasDormantKeys = false, // at least one target keeps keys that are switched off (ignored, shown dimmed)
    bool AllAnimated = false, // EVERY clip that takes part has keyframing on (Animated is true when ANY has): the stopwatch switches all off, else all on
    bool Applies = true, // at least one clip that takes part has this parameter (the corner pin has 4 points on flat clips, 8 on clips with depth); false: the row is hidden
    Components Shown = Components.All, // the components of the row that are shown and editable: a 2D clip's Transform is 2D (position / anchor / scale X Y, rotation Z); the Z data stays stored
    Components Linked = Components.None // components a Link drives: Value shows the linked value and their fields are read-only
);

public sealed record SectionModel(EffectDef Def, EffectRef Ref, ToggleState Enabled, bool IsModified, IReadOnlyList<RowModel> Rows, bool HasKeys = false, IReadOnlyList<RowModel>? ControlRows = null); // HasKeys: any target stores keys (active or dormant) in this effect

public sealed record PanelModel(
    PanelMode Mode,
    string Title,
    string? Subtitle,
    ToggleState FxMaster,
    bool IsReadOnly,
    IReadOnlyList<SectionModel> Sections,
    int LaneDuration = 0, // length of the LONGEST target in frames (the lanes' time range)
    int LanePlayhead = 0, // the playhead as local time, measured against the reference clip (may lie outside 0..LaneDuration-1)
    int LaneStart = 0 // timeline frame of local time 0 on the reference clip (what the ruler's global-time display needs)
);

public sealed class EffectControlsContext : ISingleton<EffectControlsContext>
{
    public static EffectControlsContext Instance { get; } = new();

    private EffectControlsContext() { }

    public event Action? Changed;

    /// <summary>Sections the user collapsed (by EffectDef.Id). UI state only: never saved, never in History.</summary>
    public HashSet<string> CollapsedSections { get; } = [];

    /// <summary>Parameters whose value-graph track is open (see <see cref="GraphKey"/>). UI state only: never saved, never in History.</summary>
    public HashSet<string> ExpandedGraphs { get; } = [];

    public static string GraphKey(EffectRef fx, string paramKey) => fx.DefId + "#" + fx.Instance + ":" + paramKey;

    public bool IsGraphExpanded(EffectRef fx, string paramKey) => ExpandedGraphs.Contains(GraphKey(fx, paramKey));

    /// <summary>Height of an open value-graph track when the user has not resized it.</summary>
    public const double DefaultGraphHeight = 140;

    public const double MinGraphHeight = 90;
    public const double MaxGraphHeight = 480;

    /// <summary>Heights the user dragged value-graph tracks to (see <see cref="GraphKey"/>). UI state only: never saved, never in History.</summary>
    public Dictionary<string, double> GraphHeights { get; } = [];

    /// <summary>When false (default), Effect Controls keeps the base clip duration and maps playhead clicks to base frames.</summary>
    public bool FollowRampLength { get; set; }

    public double GetGraphHeight(EffectRef fx, string paramKey) =>
        GraphHeights.TryGetValue(GraphKey(fx, paramKey), out double h) ? h : DefaultGraphHeight;

    /// <summary>Stores the height (clamped). Does not raise <see cref="Changed"/>: the row applies it to its own layout, and the lane canvas follows from the layout pass.</summary>
    public double SetGraphHeight(EffectRef fx, string paramKey, double height)
    {
        height = Math.Clamp(Math.Round(height), MinGraphHeight, MaxGraphHeight);
        string key = GraphKey(fx, paramKey);
        if (Math.Abs(height - DefaultGraphHeight) < 0.5)
            GraphHeights.Remove(key);
        else
            GraphHeights[key] = height;
        return height;
    }

    public void SetGraphExpanded(EffectRef fx, string paramKey, bool expanded)
    {
        string key = GraphKey(fx, paramKey);
        bool changed = expanded ? ExpandedGraphs.Add(key) : ExpandedGraphs.Remove(key);
        if (changed)
            Changed?.Invoke();
    }

    public void SetCollapsed(string effectId, bool collapsed)
    {
        bool changed = collapsed ? CollapsedSections.Add(effectId) : CollapsedSections.Remove(effectId);
        if (changed)
            Changed?.Invoke();
    }
}

public static class ModelBuilder
{
    public static PanelModel Build(IReadOnlyList<Clip> targets, int playhead, EffectScrubSession? scrub, bool hasProject, bool followRampLength = false)
    {
        if (!hasProject)
            return Empty(PanelMode.NoProject, "No project open");
        if (targets.Count == 0)
            return Empty(PanelMode.NothingSelected, "Select a clip to edit its effects");

        int editable = 0;
        int fxOn = 0;
        for (int i = 0; i < targets.Count; i++)
        {
            if (targets[i].Track is { IsLocked: false })
                editable++;
            if (targets[i].FxEnabled)
                fxOn++;
        }
        bool readOnly = editable == 0;

        string title = targets.Count == 1 ? NameOf(targets[0]) : $"{targets.Count} clips selected";
        string? subtitle = SubtitleOf(targets, readOnly);
        ToggleState master = fxOn == targets.Count ? ToggleState.On : fxOn == 0 ? ToggleState.Off : ToggleState.Mixed;

        var defs = new List<EffectDef>();
        foreach (EffectDef def in EffectRegistry.All)
        {
            bool any = false;
            for (int i = 0; i < targets.Count && !any; i++)
                any = def.AppliesToClip(targets[i]);
            if (any)
            {
                if (ReferenceEquals(def, EffectRegistry.Custom))
                {
                    CustomAsset? ca = targets.Select(c => c.Asset as CustomAsset).FirstOrDefault(a => a?.Manifest != null);
                    defs.Add(ca?.Manifest != null ? ca.Manifest.ToEffectDef() : def);
                }
                else
                {
                    defs.Add(def);
                }
            }
        }

        // The effects of the Effects panel the clips carry (after the built-in ones, in the library's order)
        defs.AddRange(SparkyEdit.EffectsPanel.EffectLibrary.AppliedTo(targets));

        if (defs.Count == 0)
            return new PanelModel(PanelMode.Unsupported, title, "These clips have no effects", master, readOnly, []);

        HashSet<Clip>? scrubbed = scrub != null && scrub.Mask != Components.None ? new HashSet<Clip>(scrub.Clips) : null;

        // ONE local time for everything: the playhead measured against the reference clip
        Clip reference = KeyAggregation.Reference(targets, playhead)!;
        int t = playhead - reference.Start;
        int baseT = SpeedRamp.ResolvedBaseFrameAt(reference, t);
        int laneT = followRampLength ? t : baseT;

        var sections = new List<SectionModel>(defs.Count);
        foreach (EffectDef def in defs)
        {
            EffectRef fx = def.Ref;
            bool isRamp = string.Equals(fx.DefId, SpeedRamp.DefId, StringComparison.Ordinal);
            int fxT = isRamp ? baseT : t;
            Clip? rampRef = isRamp && SpeedRamp.TryGetActive(reference, out _) ? reference : null;
            int? rampTimelinePlayhead = rampRef != null ? t : null;
            Clip? projectClip = followRampLength ? rampRef : null;

            // Only the clips that support the effect take part in the section (the others are neither counted nor in conflict)
            List<Clip> voters = KeyAggregation.Voters(targets, fx, out bool canEdit);

            int on = 0;
            bool modified = false;
            bool hasKeys = false;
            foreach (Clip clip in voters)
            {
                if (ClipEffects.IsEnabled(clip.Effects, fx))
                    on++;
                modified |= ClipEffects.IsEffectModified(clip.Effects, fx);
                hasKeys |= ClipEffects.HasAnyKeys(clip.Effects, fx);
            }
            ToggleState enabled = on == voters.Count ? ToggleState.On : on == 0 ? ToggleState.Off : ToggleState.Mixed;

            var rows = new List<RowModel>(def.Params.Count);
            // The Pose effect has one row per bone of the model: the row shows the bone's real name (the first clip's model decides when several are selected)
            string[]? boneNames = ReferenceEquals(def, EffectRegistry.Pose) && voters.Count > 0 ? EffectRegistry.SkeletonOf(voters[0])?.Names : null;
            for (int p = 0; p < def.Params.Count; p++)
            {
                ParamDef param = def.Params[p];
                if (param.PanelHidden)
                    continue;
                if (boneNames != null && p < boneNames.Length && !string.IsNullOrWhiteSpace(boneNames[p]))
                    param = param with { Label = boneNames[p] };
                rows.Add(BuildRow(param, fx, voters, canEdit && !readOnly, fxT, scrub, scrubbed, projectClip, rampRef, rampTimelinePlayhead));
            }

            List<RowModel>? controlRows = null;
            if (def.Library is { Controls.Count: > 0 } lib)
            {
                foreach (EffectControl control in lib.Controls)
                {
                    if (control.IsCurve)
                    {
                        if (def.FindParam(EffectData.ControlKey(control)) is not { } anchorParam)
                            continue;
                        RowModel rm = BuildRow(anchorParam with { Label = control.Label }, fx, voters, canEdit && !readOnly, fxT, scrub, scrubbed, projectClip, rampRef, rampTimelinePlayhead);
                        bool anyOverridden = rm.IsOverridden;
                        if (!anyOverridden)
                        {
                            IReadOnlyList<string> allKeys = EffectData.AllKeys(control);
                            foreach (Clip clip in voters)
                            {
                                for (int k = 0; k < allKeys.Count && !anyOverridden; k++)
                                    anyOverridden |= ClipEffects.IsOverridden(clip.Effects, fx, allKeys[k]);
                            }
                        }
                        controlRows ??= new List<RowModel>(lib.Controls.Count);
                        controlRows.Add(rm with { IsOverridden = anyOverridden });
                    }
                    else if (control.Type == EffectControl.Lut && control.Param.Length > 0 && def.FindParam(control.Param) is { } lutParam)
                    {
                        RowModel rm = BuildRow(lutParam with { Label = control.Label }, fx, voters, canEdit && !readOnly, fxT, scrub, scrubbed, projectClip, rampRef, rampTimelinePlayhead);
                        controlRows ??= new List<RowModel>(lib.Controls.Count);
                        controlRows.Add(rm);
                    }
                }
            }

            sections.Add(new SectionModel(def, fx, enabled, modified, rows, hasKeys, controlRows));
        }

        return new PanelModel(PanelMode.Ready, title, subtitle, master, readOnly, sections, Math.Max(1, KeyAggregation.LongestDuration(targets, followRampLength)), laneT, reference.Start);
    }

    private static RowModel BuildRow(
        ParamDef param,
        EffectRef fx,
        IReadOnlyList<Clip> voters,
        bool editable,
        int playhead, // LOCAL time
        EffectScrubSession? scrub,
        HashSet<Clip>? scrubbed,
        Clip? projectRampClip = null,
        Clip? rampRef = null,
        int? rampTimelinePlayhead = null
    )
    {
        Components used = ComponentsInfo.MaskOf(param.Kind);
        bool scrubsThisRow = scrub != null && scrubbed != null && scrub.Effect == fx && string.Equals(scrub.ParamKey, param.Key, StringComparison.Ordinal);

        bool overridden = false;
        bool anyAnimated = false;
        bool allAnimated = voters.Count > 0;
        bool dormant = false;
        var readers = new List<Clip>(voters.Count);

        foreach (Clip clip in voters)
        {
            overridden |= ClipEffects.IsOverridden(clip.Effects, fx, param.Key);
            dormant |= ClipEffects.HasDormantKeys(clip.Effects, fx, param.Key);

            bool animated = ClipEffects.IsAnimated(clip.Effects, fx, param.Key);
            anyAnimated |= animated;
            allAnimated &= animated;

            // The value readout: an animated clip the playhead is outside of has no value "here", so it stays out of the comparison
            if (!animated || KeyAggregation.Covers(clip, playhead))
                readers.Add(clip);
        }
        if (readers.Count == 0)
            readers.AddRange(voters); // the playhead is outside every animated clip: show their edge values

        ParamValue first = default;
        Components mixed = Components.None;
        Components linked = Components.None;
        for (int i = 0; i < readers.Count; i++)
        {
            Clip clip = readers[i];
            ParamValue v = ClipEffects.Get(clip.Effects, fx, param.Key, LocalFrame(clip, playhead));
            if (scrubsThisRow && scrubbed!.Contains(clip))
                v = param.Clamp(v.With(scrub!.Preview, scrub.Mask));
            if (clip.Effects is { HasLinks: true })
            {
                // a Link reads in timeline time (the ramp's rows are otherwise on its base frames)
                int linkFrame = LocalFrame(clip, rampTimelinePlayhead ?? playhead);
                Components here = LinkResolver.LinkedComponents(clip, fx, param.Key, linkFrame, scrub);
                if (here != Components.None)
                {
                    linked |= here;
                    v = LinkResolver.Apply(clip, fx, param.Key, linkFrame, v, scrub);
                }
            }

            if (i == 0)
            {
                first = v;
                continue;
            }
            for (int c = 0; c < 4; c++)
            {
                Components flag = ComponentsInfo.FromIndex(c);
                if ((used & flag) != 0 && v[c] != first[c])
                    mixed |= flag;
            }
        }
        if (readers.Count == 0)
            first = param.Default;

        if (scrubsThisRow)
            overridden |= mixed != Components.None || !first.Equals(param.Default);

        // Keys: what the lanes show, the diamond and J / L navigate (one function: KeyAggregation)
        IReadOnlyList<Keyframe> keys = anyAnimated ? KeyAggregation.Aggregate(voters, fx, param.Key)
            : dormant ? KeyAggregation.DormantKeys(voters, fx, param.Key)
            : [];
        bool keyHere = anyAnimated && KeyAggregation.KeyHere(voters, fx, param.Key, playhead);
        bool hasPrev = false;
        bool hasNext = false;
        if (anyAnimated)
        {
            foreach (Keyframe k in keys)
            {
                if (rampRef != null && rampTimelinePlayhead is { } tlPlayhead)
                {
                    int tf = (int)Math.Round(SpeedRamp.BaseToTimelineFrame(rampRef, k.Frame));
                    hasPrev |= tf < tlPlayhead;
                    hasNext |= tf > tlPlayhead;
                }
                else
                {
                    hasPrev |= k.Frame < playhead;
                    hasNext |= k.Frame > playhead;
                }
            }
        }
        if (projectRampClip != null && keys.Count > 0)
        {
            var projected = new Keyframe[keys.Count];
            for (int i = 0; i < keys.Count; i++)
                projected[i] = keys[i] with { Frame = (int)Math.Round(SpeedRamp.BaseToTimelineFrame(projectRampClip, keys[i].Frame)) };
            keys = projected;
        }

        bool rowEnabled = editable;
        if (rowEnabled && param.EnabledWhen is { } dependency && voters.Count > 0)
        {
            ParamValue dep = ClipEffects.Get(voters[0].Effects, fx, dependency.Key, LocalFrame(voters[0], playhead));
            rowEnabled = dep.AsBool == dependency.Value;
        }
        if (rowEnabled && IsIdleSpeakerRow(param, fx, voters, playhead))
            rowEnabled = false;

        bool applies = voters.Count == 0;
        foreach (Clip clip in voters)
            applies |= param.AppliesToClip(clip) && param.IsShownFor(clip, LocalFrame(clip, playhead)) && SpeedRamp.ParamAppliesTo(fx, param.Key, clip);

        return new RowModel(param, first, mixed, overridden, rowEnabled, anyAnimated, keyHere, hasPrev, hasNext, keys, dormant, allAnimated, applies, ShownComponents(param, fx, voters, used), linked);
    }

    /// <summary>
    /// True for the Position / Rotation rows when every selected clip is a SOUND whose "3D" switch is off: a plain 2D sound has no place to stand, so the rows are shown but dimmed
    /// (tick 3D and they come alive). A selection with any picture clip in it keeps them enabled: they mean something to that clip.
    /// </summary>
    private static bool IsIdleSpeakerRow(ParamDef param, EffectRef fx, IReadOnlyList<Clip> voters, int playhead)
    {
        if (fx != EffectRegistry.Transform.Ref || voters.Count == 0 || param.Key is not ("position" or "rotation"))
            return false;

        foreach (Clip clip in voters)
        {
            if (clip.Type != ClipType.Audio || ClipEffects.Get(clip.Effects, fx, RenderMode.ParamKey, LocalFrame(clip, playhead)).AsBool)
                return false;
        }
        return true;
    }

    /// <summary>
    /// 2D elements have 2D controls, always: while NO selected clip is part of the 3D scene (see <see cref="RenderMode"/>) the Transform shows only what a flat
    /// layer uses: X / Y of position, anchor and scale, and the Z (roll) of rotation. The hidden values are not removed from the clips, only not shown.
    /// One 3D clip in the selection brings the full 3D controls back (the 2D clips in it just ignore the extra values).
    /// </summary>
    private static Components ShownComponents(ParamDef param, EffectRef fx, IReadOnlyList<Clip> voters, Components used)
    {
        if (fx != EffectRegistry.Transform.Ref || voters.Count == 0)
            return used;

        bool allSound = true;
        foreach (Clip clip in voters)
        {
            if (RenderMode.IsThreeD(clip))
                return used;
            allSound &= clip.Type == ClipType.Audio;
        }

        // A speaker (audio clip) has the full 3D controls: it stands somewhere in 3D space (X / Y / Z) and is turned about all three axes
        if (allSound)
            return used;

        return param.Key switch
        {
            "position" or "anchor" or "scale" => Components.X | Components.Y,
            "rotation" => Components.Z,
            _ => used,
        };
    }

    /// <summary>Local time t, held inside the clip (a clip shorter than t shows its last frame).</summary>
    private static int LocalFrame(Clip clip, int t) => Math.Clamp(t, 0, Math.Max(0, SpeedRamp.KeyDurationOf(clip) - 1));

    private static PanelModel Empty(PanelMode mode, string message) => new(mode, string.Empty, message, ToggleState.On, true, []);

    private static string NameOf(Clip clip)
    {
        string? name = clip.Asset?.Name;
        return string.IsNullOrWhiteSpace(name) ? clip.Type.ToString() : name;
    }

    private static string? SubtitleOf(IReadOnlyList<Clip> targets, bool readOnly)
    {
        ClipType type = targets[0].Type;
        bool sameType = true;
        for (int i = 1; i < targets.Count && sameType; i++)
            sameType = targets[i].Type == type;

        string text = sameType ? type.ToString() : "Mixed types";
        return readOnly ? text + " - locked track" : text;
    }
}
