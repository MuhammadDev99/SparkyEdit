namespace SparkyEdit.TimelinePanel.Core;

using System;
using System.Collections.Generic;

public class Track
{
    public static int GenerateNextId() => IdGenerator<Track>.Next();

    private int _id = IdGenerator<Track>.Next();
    public int Id
    {
        get => _id;
        init
        {
            _id = value;
            IdGenerator<Track>.Track(value);
        }
    }

    public required int Index { get; set; }
    public List<Clip> Clips { get; } = [];
    public List<Transition> Transitions { get; } = [];
    public string Label => $"T{Index + 1}";

    /// <summary>
    /// One switch for the whole track: when false the track is dimmed, not rendered and not heard.
    /// (Tracks are unified - they hold video and audio clips - so there is no separate visibility / mute.)
    /// </summary>
    public bool IsEnabled { get; set; } = true;
    public bool IsLocked { get; set; } = false;
    public bool IsTargeted { get; set; } = true;
    public bool IsSyncLocked { get; set; } = true;

    public float AudioGainDb { get; set; } = 0f;
    public float AudioPan { get; set; } = 0f;
    public bool IsMuted { get; set; } = false;
    public bool IsSolo { get; set; } = false;

    public required Timeline Timeline { get; init; }
}

public interface ITrackOperations
{
    void SetEnabled(IReadOnlyList<Track> tracks, bool isEnabled);
    void SetLocked(IReadOnlyList<Track> tracks, bool isLocked);
    void SetTargeted(IReadOnlyList<Track> tracks, bool isTargeted);
    void SetSyncLocked(IReadOnlyList<Track> tracks, bool isSyncLocked);

    void ToggleAllEnabled();
    void ToggleAllTargeted();
    void ToggleAllSyncLocked();
    void ToggleAllLocked();

    ReadOnlySpan<Track> GetAll();
    IReadOnlyList<Track> GetTargeted();
    IReadOnlyList<Track> GetLocked();
    void Clear(IReadOnlyList<Track> tracks);
}
