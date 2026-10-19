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
    public bool IsEnabled { get; set; } = true;

    public int End => Start + Duration;
    public int SourceDuration => (int)Math.Round(Duration * Speed);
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
            Color = source.Color,
            SelectType = source.SelectType,
            LinkId = source.LinkId,
            GroupId = source.GroupId,
            IsEnabled = source.IsEnabled,
            FxEnabled = source.FxEnabled,
            Effects = source.Effects,
        };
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
    IReadOnlyList<Clip> GetSelected();

    IReadOnlyList<Clip> GetAll(Timeline? timeline = null);
    IReadOnlyList<Clip> GetInInterval(IReadOnlyList<Track> tracks, int inFrame, int outFrame);
    IReadOnlyList<Clip> GetResizableClips(IReadOnlyList<Clip> clips, ClipEdge edge);

    void SetEnabled(IReadOnlyList<Clip> clips, bool isEnabled);
    void SetFxEnabled(IReadOnlyList<Clip> clips, bool isEnabled);
    void ToggleEnableSelected(IReadOnlyList<Clip> clips);
    void SetSpeed(IReadOnlyList<SpeedClip> speeds);

    /// <summary>
    /// Sets the length (frames) of the clips and / or the gap (frames) between neighbouring clips of the request; null = leave it.
    /// Video / audio clips change speed to fill the new length, other clips are just resized. Everything behind a change ripples (one undo step).
    /// </summary>
    void SetLengthAndGap(IReadOnlyList<Clip> clips, int? length, int? gap);
    void ToggleLink(IReadOnlyList<Clip> clips);
    void ToggleGroup(IReadOnlyList<Clip> clips);

    /// <summary>
    /// Replaces the clips by ONE sequence clip: the clips move into a new sequence (a new timeline) that is stored as a
    /// sequence asset in the asset panel. The sequence clip sits on the lowest track where it fits, from the first start
    /// to the last end of the clips. Returns the new sequence clip.
    /// </summary>
    Clip Nest(IReadOnlyList<Clip> clips);

    /// <summary>
    /// Replaces each sequence clip by the clips of its sequence (the part it shows). The clips inflate upward from the
    /// sequence clip's track; clips that are in the way are pushed up to the next free track. The sequence asset stays.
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
    void SetColor(IReadOnlyList<Clip> clips, LabelColor? color);

    void GoToNext();
    void GoToPrevious();
}
