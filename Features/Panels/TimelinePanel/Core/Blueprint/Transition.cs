namespace SparkyEdit.TimelinePanel.Core;

using SparkyEdit.AssetPanel;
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

    /// <summary>The most values any transition has: a pair transition (<c>"mode": "pair"</c>, Stage 03) has up to this many; a layer transition keeps <see cref="MaxParams"/>.</summary>
    public const int MaxPairParams = 15;

    // Values 5..15 (indices 4..14) of a pair transition. Init-only members of the record (not positional), so every existing constructor call still compiles, equality by value includes them, and a
    // layer transition simply leaves them at 0.
    public float P4 { get; init; }
    public float P5 { get; init; }
    public float P6 { get; init; }
    public float P7 { get; init; }
    public float P8 { get; init; }
    public float P9 { get; init; }
    public float P10 { get; init; }
    public float P11 { get; init; }
    public float P12 { get; init; }
    public float P13 { get; init; }
    public float P14 { get; init; }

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
            4 => P4,
            5 => P5,
            6 => P6,
            7 => P7,
            8 => P8,
            9 => P9,
            10 => P10,
            11 => P11,
            12 => P12,
            13 => P13,
            14 => P14,
            _ => 0f,
        };

    public TransitionSettings WithParam(int index, float value) =>
        index switch
        {
            0 => this with { P0 = value },
            1 => this with { P1 = value },
            2 => this with { P2 = value },
            3 => this with { P3 = value },
            4 => this with { P4 = value },
            5 => this with { P5 = value },
            6 => this with { P6 = value },
            7 => this with { P7 = value },
            8 => this with { P8 = value },
            9 => this with { P9 = value },
            10 => this with { P10 = value },
            11 => this with { P11 = value },
            12 => this with { P12 = value },
            13 => this with { P13 = value },
            14 => this with { P14 = value },
            _ => this,
        };

    public static TransitionSettings From(IReadOnlyList<float> values, SpeedCurve? curve = null)
    {
        var settings = new TransitionSettings(values.Count > 0 ? values[0] : 0f, values.Count > 1 ? values[1] : 0f, values.Count > 2 ? values[2] : 0f, values.Count > 3 ? values[3] : 0f, curve);
        for (int i = MaxParams; i < MaxPairParams && i < values.Count; i++)
            settings = settings.WithParam(i, values[i]);
        return settings;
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
