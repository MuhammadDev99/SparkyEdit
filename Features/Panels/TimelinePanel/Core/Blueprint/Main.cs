using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Core;

public static class Limits
{
    public const int ClipsCount = 65_536; // 2^16
    public const int TransitionsCount = 65_536; // 2^16
    public const int AssetCount = 65_536; // 2^16
    public const int MarkerCount = 65_536; // 2^16
    public const int TrackCount = 512; // 2^9 max tracks
    public const int TimelineCount = 256; // 2^8
    public const int TimelineMaxFrames = 16_777_216; // 2^24
    public const int MaxMediaLength = 16_777_216; // 2^24
    public const int MaxTransitionLength = 65_536; // 2^16
}
public enum LabelColor : byte
{
    Red = 0,
    Orange = 1,
    Amber = 2,
    Yellow = 3,
    Lime = 4,
    Green = 5,
    Emerald = 6,
    Teal = 7,
    Cyan = 8,
    Sky = 9,
    Blue = 10,
    Indigo = 11,
    Purple = 12,
    Magenta = 13,
    Pink = 14,
    Brown = 15,
}


public interface ITimelineEditor
{
    static abstract IClipOperations Clips { get; }
    static abstract IEffectOperations Effects { get; }
    static abstract ITransitionOperations Transitions { get; }
    static abstract IMarkerOperations Markers { get; }
    static abstract ITrackOperations Tracks { get; }
    static abstract ITimelineOperations Timeline { get; }
    static abstract IHistory History { get; }

    static abstract event Action<StateChange>? OnChange;
}

public sealed class StateChange
{
    // Clips
    public IReadOnlyList<Clip> UpdatedClips { get; init; } = [];
    public IReadOnlyList<Clip> DeletedClips { get; init; } = [];
    public IReadOnlyList<Clip> AddedClips { get; init; } = [];

    // Transitions
    public IReadOnlyList<Transition> UpdatedTransitions { get; init; } = [];
    public IReadOnlyList<Transition> DeletedTransitions { get; init; } = [];
    public IReadOnlyList<Transition> AddedTransitions { get; init; } = [];

    // Markers
    public IReadOnlyList<Marker> UpdatedMarkers { get; init; } = [];
    public IReadOnlyList<Marker> DeletedMarkers { get; init; } = [];
    public IReadOnlyList<Marker> AddedMarkers { get; init; } = [];

    // Tracks (Now includes auto-added / auto-pruned tracks)
    public IReadOnlyList<Track> AddedTracks { get; init; } = [];
    public IReadOnlyList<Track> DeletedTracks { get; init; } = [];
    public IReadOnlyList<Track> UpdatedTracks { get; init; } = [];

    // Timelines
    public IReadOnlyList<Timeline> UpdatedTimelines { get; init; } = [];
    public IReadOnlyList<Timeline> DeletedTimelines { get; init; } = [];
    public IReadOnlyList<Timeline> AddedTimelines { get; init; } = [];
}

