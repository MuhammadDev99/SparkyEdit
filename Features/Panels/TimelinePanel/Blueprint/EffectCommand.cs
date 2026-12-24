using SparkyEdit.TimelinePanel.Core;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel;

/// <summary>What the Effect Controls panel talks to (the panel never references TimelineEditor).</summary>
public interface IEffectCommands
{
    /// <summary>The selected clips of the ACTIVE timeline (empty when none).</summary>
    IReadOnlyList<Clip> GetTargets();

    int PlayheadFrame { get; }

    /// <summary>
    /// The playhead as CLIP-LOCAL time. Multi-clip keyframing works in local time only: second 2 is second 2 of every selected clip.
    /// Measured against the first selected clip the playhead is inside (else the first selected clip).
    /// </summary>
    int LocalPlayhead(IReadOnlyList<Clip> targets);

    /// <summary>Move the playhead so that the reference clip shows this local time.</summary>
    void SetLocalPlayhead(IReadOnlyList<Clip> targets, int local);

    void SetParam(IReadOnlyList<Clip> targets, EffectRef fx, string key, ParamValue value, Components mask);

    /// <summary>Several parameters of one effect at once (the Chroma Key brushes write the key colour, similarity and the learned ranges together): ONE undo step labelled <paramref name="label"/>.</summary>
    void SetParams(IReadOnlyList<Clip> targets, EffectRef fx, IReadOnlyList<(string Key, ParamValue Value, Components Mask)> values, string label);
    void SetEnabled(IReadOnlyList<Clip> targets, EffectRef fx, bool enabled);

    /// <summary>Takes an effect of the Effects panel off the clips again (the X of its section). One undo step.</summary>
    void RemoveEffect(IReadOnlyList<Clip> targets, EffectRef fx);

    /// <summary>Moves an effect of the Effects panel earlier (delta &lt; 0) or later (delta &gt; 0) in the order the clips draw their effects in. One undo step.</summary>
    void MoveEffect(IReadOnlyList<Clip> targets, EffectRef fx, int delta);

    /// <summary>Snapshots these effects (values, enabled state and keyframes) from the first applicable target clip.</summary>
    IReadOnlyList<EffectInstance> CopyEffects(IReadOnlyList<Clip> targets, IReadOnlyList<EffectRef> effects);

    /// <summary>Pastes copied effect instances onto all selected target clips. One undo step.</summary>
    void PasteEffects(IReadOnlyList<Clip> targets, IReadOnlyList<EffectInstance> effects);

    /// <summary>Removes applied effects or resets built-in effects as a Cut operation. One undo step.</summary>
    void CutEffects(IReadOnlyList<Clip> targets, IReadOnlyList<EffectRef> effects);

    /// <summary>Removes applied effects or resets built-in effects as a Delete operation. One undo step.</summary>
    void DeleteEffects(IReadOnlyList<Clip> targets, IReadOnlyList<EffectRef> effects);

    /// <summary>Assigns (or clears when null) the template clip that the target clips inherit effects from live. One undo step.</summary>
    void SetTemplate(IReadOnlyList<Clip> targets, int? templateClipId);

    /// <summary>Selects a template clip on the active timeline so the user can edit it.</summary>
    void SelectTemplateClip(int clipId);
    void ResetParam(IReadOnlyList<Clip> targets, EffectRef fx, string key);
    void ResetEffect(IReadOnlyList<Clip> targets, EffectRef fx);

    /// <summary>Delete keys (active and dormant): one parameter (fx + key), one effect (fx only) or everything (neither). The current value stays.</summary>
    void ClearKeyframes(IReadOnlyList<Clip> targets, EffectRef? fx, string? key);

    /// <summary>The stopwatch of a parameter, at the playhead.</summary>
    void SetAnimated(IReadOnlyList<Clip> targets, EffectRef fx, string key, bool animated);

    /// <summary>The keyframe diamond at the playhead: every clip long enough to reach that local time has a key -> remove them, otherwise add the missing ones.</summary>
    void ToggleKeyframe(IReadOnlyList<Clip> targets, EffectRef fx, string key);

    /// <summary>Insert a key at the playhead for one parameter (S). Never removes one; switches keyframing on if it is off.</summary>
    void AddKeyframe(IReadOnlyList<Clip> targets, EffectRef fx, string key);

    /// <summary>Insert a key at the playhead for every parameter that has keyframing switched on (W).</summary>
    void AddKeyframesToAnimated(IReadOnlyList<Clip> targets);

    /// <summary>Remove every key at the playhead, on every parameter that has keyframing on (Shift+R).</summary>
    void DeleteKeyframesAtPlayhead(IReadOnlyList<Clip> targets);

    /// <summary>Move the playhead to the previous / next key of the parameter, among the keys the lanes show (see KeyAggregation).</summary>
    void GoToKeyframe(IReadOnlyList<Clip> targets, EffectRef fx, string key, bool forward);

    /// <summary>Move the playhead to the previous / next keyframe of any parameter on <paramref name="targets"/>.</summary>
    void GoToAnyKeyframe(IReadOnlyList<Clip> targets, bool forward);

    /// <summary>Move the playhead (timeline frame).</summary>
    void SetPlayhead(int frame);

    /// <summary>The lane double-click: the diamond rule (all keyed -> remove, else fill the gaps) at a LOCAL time, on all targets.</summary>
    void ToggleKeyframeAt(IReadOnlyList<Clip> targets, EffectRef fx, string key, int localFrame);

    // Direct key editing (the keyframe lanes) on all targets. KeyRef / KeyCopy frames are CLIP-LOCAL times: a key is edited on every
    // clip that has it at that time. One undo step each.
    void MoveKeys(IReadOnlyList<Clip> targets, IReadOnlyList<KeyRef> keys, int delta);
    void DeleteKeys(IReadOnlyList<Clip> targets, IReadOnlyList<KeyRef> keys);
    void SetKeyInterpolation(IReadOnlyList<Clip> targets, IReadOnlyList<KeyRef> keys, Interpolation interpolation);

    /// <summary>
    /// The value graph: drag ONE key. The masked components of its value are set (mask None = value untouched), then the key moves by
    /// `delta` frames. One undo step.
    /// </summary>
    void EditKey(IReadOnlyList<Clip> targets, KeyRef key, ParamValue value, Components mask, int delta);

    /// <summary>The speed curve of the segment after each of these keys (null = constant speed). One undo step.</summary>
    void SetKeySpeedCurve(IReadOnlyList<Clip> targets, IReadOnlyList<KeyRef> keys, SpeedCurve? curve);

    /// <summary>What these keys hold now (for the key clipboard). Frames are local times.</summary>
    IReadOnlyList<KeyCopy> CopyKeys(IReadOnlyList<Clip> targets, IReadOnlyList<KeyRef> keys);

    /// <summary>Alt-drag: every clip gets copies of its own keys, `delta` frames later; the originals stay.</summary>
    void DuplicateKeys(IReadOnlyList<Clip> targets, IReadOnlyList<KeyRef> keys, int delta);

    /// <summary>Paste: the copied keys, each moved by `shift` frames, into every target.</summary>
    void PasteKeys(IReadOnlyList<Clip> targets, IReadOnlyList<KeyCopy> keys, int shift);

    /// <summary>The master switch (Clip.FxEnabled).</summary>
    void SetFxEnabled(IReadOnlyList<Clip> targets, bool enabled);

    // A field drag is a session: nothing is written until EndScrub(true)
    void BeginScrub(IReadOnlyList<Clip> targets, EffectRef fx, string key);
    void UpdateScrub(ParamValue preview, Components mask);

    /// <summary>Like <see cref="UpdateScrub"/>, but every target clip has its own value (clip id -> value). <paramref name="shown"/> is what the Effect Controls panel shows while it runs.</summary>
    /// <param name="companion">A second parameter that changes together with this one (the viewer's Group mode: Position follows Rotation / Scale). Written in the same undo step. Null = none.</param>
    void UpdateScrubPerClip(IReadOnlyDictionary<int, ParamValue> values, ParamValue shown, Components mask, ScrubCompanion? companion = null, IReadOnlyList<ScrubCompanion>? extras = null);

    /// <summary>
    /// The running drag spreads one component over the clips by track height (<see cref="ParamSpread"/>), and (Ctrl + Shift) by the size
    /// of the elements: <paramref name="sizeGap"/> = the gap between neighbouring edges in Position units (0 = touching); null = not by size.
    /// </summary>
    void UpdateScrubSpread(int component, double shared, double step, double? sizeGap = null);
    void EndScrub(bool commit);
}
