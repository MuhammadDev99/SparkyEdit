using System;

namespace SparkyEdit.TimelinePanel.Features;

/// <summary>
/// How long a NEW transition is, set by the boxes in the footer of the Transitions panel. Each box can be off (null); when both limits are set the stricter one wins.
///   - <see cref="MaxPercent"/>: each clip gives at most this share of its own length to the transition (so 10 means 10 % of the left clip and 10 % of the right clip on a cut), which keeps
///     long and short clips in proportion when a transition goes onto hundreds of them at once.
///   - <see cref="MaxSeconds"/>: the whole transition is at most this long (the one-second default is cut down to it).
///   - <see cref="DurationSeconds"/>: the whole transition is EXACTLY this long (instead of the default, and also instead of the length of a transition that is already there: Apply re-times it).
///     It is still cut down by the two limits above and never goes over half of a clip, so a value larger than the clip is harmless.
/// The two limits only ever shorten a transition: the usual rules (the default length, never more than half of a clip) still apply, so a value larger than the clip is harmless.
/// Only the panel's Apply, drop and drag ghost read it (<see cref="TransitionCommands"/>); the Script panel names its own length.
/// </summary>
public sealed record TransitionLengthLimit(double? MaxPercent, double? MaxSeconds, double? DurationSeconds = null)
{
    public static TransitionLengthLimit None { get; } = new(null, null);

    /// <summary>What the footer boxes currently say. Set by the Transitions panel.</summary>
    public static TransitionLengthLimit Current
    {
        get => _current;
        set
        {
            if (_current == value)
                return;
            _current = value;
            Changed?.Invoke();
        }
    }

    private static TransitionLengthLimit _current = None;

    /// <summary>Raised when <see cref="Current"/> changes (the Visual and the Text tab each show the boxes: they follow each other).</summary>
    public static event Action? Changed;

    /// <summary>true when a percent limit, a seconds limit and / or a duration is set.</summary>
    public bool IsActive => MaxPercent != null || MaxSeconds != null || DurationSeconds != null;

    /// <summary>The whole transition in frames when a duration is set (never below 2), else null.</summary>
    private int? DurationFrames(double fps) => DurationSeconds is double d && d > 0 ? Math.Max(2, (int)Math.Round(d * fps)) : null;

    /// <summary>
    /// A text transition's length on ONE side: the duration when one is set (shared by the two sides of a cut, the right one gets the odd frame), else <paramref name="frames"/> unchanged.
    /// Call it before <see cref="CapSide"/>, which then applies the limits.
    /// </summary>
    public int WithDuration(int frames, double fps, bool between, bool rightSide = false)
    {
        if (DurationFrames(fps) is not int total)
            return frames;
        if (!between)
            return total;
        return rightSide ? total - total / 2 : total / 2;
    }

    /// <summary>
    /// Cuts <paramref name="frames"/> (a text transition's length on one clip of <paramref name="clipFrames"/> frames) down to the limits; unchanged when none is set. For a transition between two
    /// clips (<paramref name="between"/>) the seconds limit is shared by the two sides. At least 1 frame.
    /// </summary>
    public int CapSide(int frames, int clipFrames, double fps, bool between)
    {
        if (!IsActive)
            return frames;
        int cap = frames;
        if (MaxPercent is double percent && percent > 0)
            cap = Math.Min(cap, (int)Math.Floor(clipFrames * percent / 100.0));
        if (MaxSeconds is double seconds && seconds > 0)
        {
            int total = (int)Math.Round(seconds * fps);
            cap = Math.Min(cap, between ? total / 2 : total);
        }
        return Math.Max(1, cap);
    }

    /// <summary>The whole transition in frames: <paramref name="length"/> (the default), or <see cref="DurationSeconds"/> when one is set, cut down to <see cref="MaxSeconds"/>, never below 2 frames.</summary>
    public int TotalFrames(int length, double fps)
    {
        length = DurationFrames(fps) ?? length;
        if (MaxSeconds is not double seconds || seconds <= 0)
            return length;
        return Math.Max(2, Math.Min(length, (int)Math.Round(seconds * fps)));
    }

    /// <summary>The most one clip of <paramref name="clipFrames"/> frames gives to a transition: half of it, or less when <see cref="MaxPercent"/> says so. At least 1 frame.</summary>
    public int SideFrames(int clipFrames)
    {
        int cap = Math.Max(1, clipFrames / 2);
        if (MaxPercent is double percent && percent > 0)
            cap = Math.Min(cap, Math.Max(1, (int)Math.Floor(clipFrames * percent / 100.0)));
        return cap;
    }
}
