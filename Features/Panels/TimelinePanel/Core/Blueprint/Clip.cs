using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Core;

public enum ClipType
{
    Video,
    Audio,
    Image,
    Text,
    ThreeD,
    Adjustment,
    Sequence,
    Vector,

    /// <summary>A particle emitter (smoke, clouds, gas, steam, fog): drawn per frame from the clip's Particles effect. Values are saved in project files: only ever add at the end.</summary>
    Particles,

    /// <summary>A project played like a video: an isolated timeline (its own camera, sky, lights, resolution and frame rate) drawn to a flat picture (see <see cref="ProjectAsset"/>). Values are saved in project files: only ever add at the end.</summary>
    Project,

    /// <summary>A live parameter-driven custom clip backed by an external worker (.spcustom). Values are saved in project files: only ever add at the end.</summary>
    Custom,

    /// <summary>A non-rendering template clip whose effects other timeline clips can inherit live. Values are saved in project files: only ever add at the end.</summary>
    Template,
}

public enum ClipSelectType
{
    None,
    Full,
    Head,
    Tail,
    Edges,
}

public class Clip
{
    public static int GenerateNextId() => IdGenerator<Clip>.Next();

    private int _id = IdGenerator<Clip>.Next();
    public int Id
    {
        get => _id;
        init
        {
            _id = value;
            IdGenerator<Clip>.Track(value);
        }
    }

    public required ClipType Type { get; init; }
    /// <summary>
    /// Set at construction with <see cref="TrackIndex"/>; the editor resolves it to the real
    /// Track (creating it if needed) when the clip is added.
    /// </summary>
    public Track Track { get; set; } = null!;

    private int _trackIndex;
    public int TrackIndex
    {
        get => Track?.Index ?? _trackIndex;
        set => _trackIndex = value;
    }
    public int Start { get; set; }
    public int Duration { get; set; }
    public bool FxEnabled { get; set; } = true;

    /// <summary>Effect parameters (Transform, Opacity, Volume ...). Immutable object, swapped on every edit; null = everything at its default.</summary>
    public ClipEffects? Effects { get; set; }
    public Asset? Asset { get; set; }
    public double Speed { get; set; } = 1.0;
    public bool IsReversed { get; set; }
    public int SourceIn { get; set; }
    public LabelColor? Color { get; set; }
    public ClipSelectType SelectType { get; set; }
    public int? LinkId { get; set; }
    public int? GroupId { get; set; }

    /// <summary>The shared transform this clip moves with (see <see cref="SharedTransformAsset"/>), or null. At most one; it is drawn on top of the clip's own Transform. Not the same thing as <see cref="GroupId"/> (clips selected together).</summary>
    public SharedTransformAsset? SharedTransform { get; set; }

    /// <summary>The id of a <see cref="ClipType.Template"/> clip on the same timeline whose effects this clip inherits live, or null.</summary>
    public int? TemplateClipId { get; set; }
    public bool IsEnabled { get; set; } = true;

    /// <summary>
    /// The clip cannot be picked in the viewers (Viewport and Scene Viewer: click, marquee, Select All) and has no controls there. Not the track lock: the clip stays fully
    /// editable in the timeline and in the panels. Saved with the project and part of undo / redo.
    /// </summary>
    public bool IsViewLocked { get; set; }

    public int End => Start + Duration;
    public int SourceDuration => SpeedRamp.TryGetSourceSpan(this, out int span) ? span : (int)Math.Round(Duration * Speed);
    public int SourceOut => SourceIn + SourceDuration;

    public static Clip CloneWith(
        Clip source,
        int start,
        int duration,
        int sourceIn,
        int? newId = null
    )
    {
        return new Clip
        {
            Id = newId ?? IdGenerator<Clip>.Next(),
            Type = source.Type,
            Track = source.Track,
            Asset = source.Asset,
            Start = start,
            Duration = duration,
            SourceIn = sourceIn,
            Speed = source.Speed,
            IsReversed = source.IsReversed,
            SelectType = source.SelectType,
            LinkId = source.LinkId,
            GroupId = source.GroupId,
            Look = source.Look,
        };
    }

    /// <summary>
    /// HOW this clip looks and behaves on screen, as one value (see <see cref="ClipLook"/>). Reading it takes a snapshot; assigning it puts all of it on the clip.
    /// Every place that makes a copy of a clip (paste, duplicate, split, nest, ...) goes through this, so a new per-clip attribute has ONE place to be added.
    /// </summary>
    public ClipLook Look
    {
        get => ClipLook.Of(this);
        set => value.ApplyTo(this);
    }
}

/// <summary>
/// Everything a COPY of a clip takes along that is not identity (Id, Type, Track), timing (Start, Duration, Speed, SourceIn, IsReversed), media (Asset) or relations (LinkId, GroupId):
/// the label colour, the on/off switches, the effect values (<see cref="Clip.Effects"/>) and the shared transform the clip moves with (<see cref="Clip.SharedTransform"/>).
///
/// WHY THIS EXISTS: the shared transform is not an entry of <see cref="Clip.Effects"/> (it is a reference to an asset, so one edit moves every member), which means no effect-copying
/// code picks it up by itself. Every copier used to list the clip's attributes by hand, and the ones that did not know about the shared transform silently dropped it (copy / paste,
/// Alt-drag duplicate, assets placed from an edited clip, duplicating a sequence). Copiers now use <see cref="Of"/> / <see cref="ApplyTo"/> and never list these attributes themselves.
/// Adding a per-clip attribute: add it HERE (and to <c>ClipData</c> in History for undo, and to the save DTO). SharedTransformSelfTest fails when a public property of
/// <see cref="Clip"/> is neither part of this record nor on its explicit "not part of the look" list.
/// </summary>
public readonly record struct ClipLook(
    LabelColor? Color,
    bool IsEnabled,
    bool IsViewLocked,
    bool FxEnabled,
    ClipEffects? Effects,
    SharedTransformAsset? SharedTransform,
    int? TemplateClipId = null
)
{
    public static ClipLook Of(Clip clip) =>
        new(clip.Color, clip.IsEnabled, clip.IsViewLocked, clip.FxEnabled, clip.Effects, clip.SharedTransform, clip.TemplateClipId);

    public void ApplyTo(Clip clip)
    {
        clip.Color = Color;
        clip.IsEnabled = IsEnabled;
        clip.IsViewLocked = IsViewLocked;
        clip.FxEnabled = FxEnabled;
        clip.Effects = Effects;
        clip.SharedTransform = SharedTransform;
        clip.TemplateClipId = TemplateClipId;
    }
}

public record SplitClip(Clip Clip, int Frame);

public record SelectClip(Clip Clip, ClipSelectType SelectType);

public record SpeedClip(Clip Clip, double Speed, bool IsReveresed);

public enum ClipEdge
{
    Head,
    Tail,
}

public interface IClipOperations
{
    void Add(IReadOnlyList<Clip> addedClips);
    void Insert(IReadOnlyList<Clip> clips, int frame);
    void Delete(IReadOnlyList<Clip> clips, bool ripple = false);

    void Move(IReadOnlyList<Clip> clips, int trackDelta, int frameDelta);
    void Resize(IReadOnlyList<Clip> clips, ClipEdge edge, int delta, bool ripple);
    void Slip(IReadOnlyList<Clip> clips, int delta);
    void Slide(IReadOnlyList<Clip> clips, int delta);
    void RollingEdit(IReadOnlyList<Clip> clips, ClipEdge edge, int delta);
    void RippleEdit(IReadOnlyList<Clip> clips, ClipEdge edge, int delta);
    void RateStretch(IReadOnlyList<Clip> clips, ClipEdge edge, int delta, bool ripple = false);

    void Split(IReadOnlyList<SplitClip> splits);
    void SplitAtPlayhead();
    void RippleTrimNext();
    void RippleTrimPrevious();

    void Select(IReadOnlyList<SelectClip> selects);
    void Deselect();
    bool SelectAtPlayhead(int? frame = null);
    IReadOnlyList<Clip> GetSelected();

    IReadOnlyList<Clip> GetAll(Timeline? timeline = null);
    IReadOnlyList<Clip> GetInInterval(IReadOnlyList<Track> tracks, int inFrame, int outFrame);
    IReadOnlyList<Clip> GetResizableClips(IReadOnlyList<Clip> clips, ClipEdge edge);

    void SetEnabled(IReadOnlyList<Clip> clips, bool isEnabled);
    void SetFxEnabled(IReadOnlyList<Clip> clips, bool isEnabled);
    void ToggleEnableSelected(IReadOnlyList<Clip> clips);

    /// <summary>Locks the clips against being picked in the viewers; if any is locked already they are all unlocked. Works on clips of locked tracks too (it is not an edit of the clip).</summary>
    void ToggleViewLockSelected(IReadOnlyList<Clip> clips);
    void SetSpeed(IReadOnlyList<SpeedClip> speeds);

    /// <summary>
    /// Sets the length (frames) of the clips and / or the gap (frames) between neighbouring clips of the request; null = leave it.
    /// Video / audio clips change speed to fill the new length, other clips are just resized. Everything behind a change ripples (one undo step).
    /// <paramref name="speed"/> (1 = normal, 2 = twice as fast) is the other way to give video / audio clips a length: each one gets
    /// its own source span divided by the speed, so clips of different lengths all end up at the same speed. Clips without a
    /// source range ignore it. If both <paramref name="length"/> and <paramref name="speed"/> are given, speed wins for the clips that have a source range.
    /// </summary>
    void SetLengthAndGap(IReadOnlyList<Clip> clips, int? length, int? gap, double? speed = null);

    /// <summary>True when there are at least two things to arrange (linked clips count as one, locked ones not at all).</summary>
    bool CanArrange(IReadOnlyList<Clip> clips);

    /// <summary>True when the clips all start on the same frame, so <see cref="ToggleStack"/> lays them next to each other.</summary>
    bool AreStacked(IReadOnlyList<Clip> clips);

    /// <summary>
    /// Stacked clips are laid next to each other on one track; any other layout (also a mixed one) is stacked on separate tracks.
    /// Clips in the way are never overwritten: stacking moves them up a track, side by side moves them later (one undo step).
    /// </summary>
    void ToggleStack(IReadOnlyList<Clip> clips);
    void ToggleLink(IReadOnlyList<Clip> clips);
    void ToggleGroup(IReadOnlyList<Clip> clips);

    /// <summary>
    /// Replaces the clips by a sequence: the clips move into a new sequence (a new timeline) that is stored as a
    /// sequence asset in the asset panel. A sequence with picture and sound is nested as two linked clips, a sequence clip
    /// (picture) with an audio clip of the same sequence directly under it (sound); a sequence with only one of them gets
    /// just that clip. They sit on the lowest tracks where they fit, from the first start to the last end of the clips.
    /// Returns the new sequence clip (the audio clip when the sequence has no picture).
    /// </summary>
    Clip Nest(IReadOnlyList<Clip> clips);

    /// <summary>
    /// Saves a copy of the clips (cuts, speed, effects, transitions, links, groups ... as they are now) as a NEW edited clip asset in the asset panel,
    /// so the edited result can be reused: placing it puts the same clips back on the timeline (it is not nested as a sequence). Nothing on the timeline changes:
    /// the clips stay, are not replaced and the selection is kept. Every call makes another new asset; an earlier one is never overwritten.
    /// Clips on locked tracks are included (they are only read). Returns the new edited clip asset.
    /// </summary>
    EditedClipAsset SaveToAssets(IReadOnlyList<Clip> clips);

    /// <summary>
    /// Replaces each sequence clip by the clips of its sequence (the part it shows); the audio clip that carries its sound
    /// is replaced with it, and either clip of the pair can be passed in. The clips inflate upward from the sequence clip's
    /// track (the lower track of the pair); clips that are in the way are pushed up to the next free track. The sequence asset stays.
    /// Returns the clips that were created.
    /// </summary>
    IReadOnlyList<Clip> UnNest(IReadOnlyList<Clip> clips);

    /// <summary>True when at least one of the clips is a sequence clip whose sequence is used by more than one clip.</summary>
    bool CanMakeSequencesUnique(IReadOnlyList<Clip> clips);

    /// <summary>
    /// Gives sequence clips that share a sequence asset their own copy of it (a new asset with a copy of the sequence), so
    /// editing one no longer changes the others. Clips whose sequence is used by only one clip are left alone.
    /// </summary>
    void MakeSequencesUnique(IReadOnlyList<Clip> clips);

    /// <summary>
    /// Gives <paramref name="clip"/> its own copy of its text asset when another clip plays the same one (a duplicated text shares its asset), so typing in one no longer changes the others.
    /// The other clips keep the original. Returns true when a copy was made (the clip's Asset is now the copy); false when the clip's text was not shared (or the clip is not a text / is locked).
    /// </summary>
    bool MakeTextUnique(Clip clip);
    void SetColor(IReadOnlyList<Clip> clips, LabelColor? color);

    void GoToNext();
    void GoToPrevious();
}
