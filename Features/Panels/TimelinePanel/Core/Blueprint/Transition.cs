namespace SparkyEdit.TimelinePanel.Core;

using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;

public enum TransitionType
{
    Between,
    Head,
    Tail,
}

public class Transition
{
    public static int GenerateNextId() => IdGenerator<Transition>.Next();

    private int _id = IdGenerator<Transition>.Next();
    public int Id
    {
        get => _id;
        init
        {
            _id = value;
            IdGenerator<Transition>.Track(value);
        }
    }

    public required Asset Asset { get; init; }
    public required TransitionType Type { get; init; }

    public Clip? ClipLeft { get; set; }
    public Clip? ClipRight { get; set; }

    public int LeftDuration { get; set; }
    public int RightDuration { get; set; }

    /// <summary>
    /// What the user changed on this very transition (shader parameters, speed curve); null = the look's defaults at constant speed.
    /// Immutable and compared by value, so History / ChangeTracker treat an edit like any other field (see <see cref="TransitionData"/>).
    /// </summary>
    public TransitionSettings? Settings { get; set; }

    /// <summary>
    /// Stage 11: for a <c>"mode": "scene"</c> 3D transition, the baked JSON of its private 3D mini-scene (meshes, keyframes, baked physics, camera, lights).
    /// Stored on the transition and serialized in the project file so the project reopens identically even if the template changes later. Null for layer / pair / audio transitions.
    /// </summary>
    public string? BakedSceneJson { get; set; }

    public bool IsSelected { get; set; }

    public Track? Track => ClipLeft?.Track ?? ClipRight?.Track;
    public int TotalDuration => LeftDuration + RightDuration;
    public int Start => ClipLeft != null ? ClipLeft.End - LeftDuration : (ClipRight?.Start ?? 0);
    public int End => Start + TotalDuration;
}

/// <summary>
/// Per-transition settings of the Transition Controls panel: the values of the look's shader parameters (by position, the order of its .sptrans "params",
/// up to <see cref="MaxParams"/>) and the speed curve of the transition (how its progress runs from the first to the last frame; null = constant speed).
/// IMMUTABLE, equality by value (the curve compares by value too). The values are always the full set, already clamped to the look's ranges by whoever made them
/// (the command layer knows the definition, this model does not).
/// <paramref name="Sound"/> is the sound effect of the transition (see <c>TransitionSfx</c>): null = None (silent, the default), "auto" = the sound that suits the look, otherwise a sound's id.
/// <paramref name="SoundVolume"/> is that sound effect's level in percent. <paramref name="SoundStretch"/> (only read for an audio-asset sound): false = the file plays at its own length from the start of the
/// transition, true = it is stretched (or squeezed) to be exactly as long as the transition. None of them is a shader parameter: the picture ignores them, the audio plan reads them.
/// </summary>
public sealed record TransitionSettings(float P0, float P1, float P2, float P3, SpeedCurve? Curve = null, string? Sound = null, float SoundVolume = TransitionSettings.DefaultSoundVolume, bool SoundStretch = false)
{
    public const int MaxParams = 4;

    /// <summary>The most values any picture transition has (layer, pair, or scene): 128 floats.</summary>
    public const int MaxPairParams = 128;

    // Values 5..128 (indices 4..127) stored compactly and trimmed of trailing zeros (null when all 0) so small transitions allocate nothing extra.
    private float[]? _extra { get; init; }

    /// <summary>Level of the transition's sound effect in percent (100 = as generated; the default, which is stored as nothing). See <c>TransitionSfx.MaxVolume</c> for the top.</summary>
    public const float DefaultSoundVolume = 100f;

    /// <summary>Value of parameter <paramref name="index"/> (0 for an index out of range).</summary>
    public float this[int index] =>
        index switch
        {
            0 => P0,
            1 => P1,
            2 => P2,
            3 => P3,
            >= MaxParams and < MaxPairParams => _extra != null && (index - MaxParams) < _extra.Length ? _extra[index - MaxParams] : 0f,
            _ => 0f,
        };

    public TransitionSettings WithParam(int index, float value)
    {
        if (index < 0 || index >= MaxPairParams)
            return this;
        if (index == 0) return this with { P0 = value };
        if (index == 1) return this with { P1 = value };
        if (index == 2) return this with { P2 = value };
        if (index == 3) return this with { P3 = value };
        if (this[index] == value)
            return this;

        int slot = index - MaxParams;
        int len = Math.Max(_extra?.Length ?? 0, slot + 1);
        var next = new float[len];
        if (_extra != null)
            Array.Copy(_extra, next, _extra.Length);
        next[slot] = value;
        return this with { _extra = TrimExtra(next) };
    }

    public static TransitionSettings From(IReadOnlyList<float> values, SpeedCurve? curve = null)
    {
        float p0 = values.Count > 0 ? values[0] : 0f;
        float p1 = values.Count > 1 ? values[1] : 0f;
        float p2 = values.Count > 2 ? values[2] : 0f;
        float p3 = values.Count > 3 ? values[3] : 0f;
        float[]? extra = null;
        int count = Math.Min(values.Count, MaxPairParams);
        if (count > MaxParams)
        {
            var raw = new float[count - MaxParams];
            for (int i = MaxParams; i < count; i++)
                raw[i - MaxParams] = values[i];
            extra = TrimExtra(raw);
        }
        return new TransitionSettings(p0, p1, p2, p3, curve) { _extra = extra };
    }

    private static float[]? TrimExtra(float[]? arr)
    {
        if (arr == null)
            return null;
        int last = arr.Length - 1;
        while (last >= 0 && arr[last] == 0f)
            last--;
        if (last < 0)
            return null;
        if (last == arr.Length - 1)
            return arr;
        var trimmed = new float[last + 1];
        Array.Copy(arr, trimmed, last + 1);
        return trimmed;
    }

    public bool Equals(TransitionSettings? other)
    {
        if (other is null)
            return false;
        if (ReferenceEquals(this, other))
            return true;
        if (P0 != other.P0 || P1 != other.P1 || P2 != other.P2 || P3 != other.P3
            || !Equals(Curve, other.Curve)
            || !string.Equals(Sound, other.Sound, StringComparison.Ordinal)
            || SoundVolume != other.SoundVolume
            || SoundStretch != other.SoundStretch)
            return false;

        int aLen = _extra?.Length ?? 0;
        int bLen = other._extra?.Length ?? 0;
        if (aLen != bLen)
            return false;
        for (int i = 0; i < aLen; i++)
        {
            if (_extra![i] != other._extra![i])
                return false;
        }
        return true;
    }

    public override int GetHashCode()
    {
        var h = new HashCode();
        h.Add(P0);
        h.Add(P1);
        h.Add(P2);
        h.Add(P3);
        h.Add(Curve);
        h.Add(Sound, StringComparer.Ordinal);
        h.Add(SoundVolume);
        h.Add(SoundStretch);
        if (_extra != null)
        {
            h.Add(_extra.Length);
            for (int i = 0; i < _extra.Length; i++)
                h.Add(_extra[i]);
        }
        return h.ToHashCode();
    }
}

public enum TransitionEdge
{
    Right,
    Left,
}

public interface ITransitionOperations
{
    void Select(IReadOnlyList<Transition> transitions);
    void Deselect();
    void Deselect(IReadOnlyList<Transition> transitions);
    IReadOnlyList<Transition> GetSelected();
    IReadOnlyList<Transition> GetAll();
    void Delete(IReadOnlyList<Transition> transitions);
    /// <summary>
    /// Moves one edge of each transition by <paramref name="delta"/> frames. <paramref name="bothEnds"/>: a Between transition grows / shrinks by the same
    /// amount on both sides of its cut (each side stops at its own limit) instead of only on the dragged edge; Head and Tail transitions have one edge and ignore it.
    /// </summary>
    void Resize(IReadOnlyList<Transition> transitions, TransitionEdge edge, int delta, bool bothEnds = false);
    void Add(IReadOnlyList<Transition> transitions);
    void GoToNext();
    void GoToPrevious();
    void GoToFirst();
    void GoToLast();
    IReadOnlyList<Transition> GetInInterval(IReadOnlyList<Track> tracks, int inFrame, int outFrame);
    void Slide(IReadOnlyList<Transition> transitions, int delta);

    /// <summary>Sets the settings of each transition (one entry per transition, null = defaults). Locked tracks are skipped. One undo step.</summary>
    void SetSettings(IReadOnlyList<Transition> transitions, IReadOnlyList<TransitionSettings?> settings);
}
