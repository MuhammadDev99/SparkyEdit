namespace SparkyEdit.TimelinePanel.Core;

using System.Collections.Generic;

public enum FrameRate
{
    Fps10,
    Fps12,
    Fps12_5,
    Fps15,
    Fps23_976,
    Fps24,
    Fps25,
    Fps29_95,
    Fps29_97,
    Fps30,
    Fps50,
    Fps59_94,
    Fps60,
    Fps90,
    Fps120,
}

/// <summary>Allowed range and default of a project's frame size (pixels).</summary>
public static class ProjectResolution
{
    public const int Min = 16;
    public const int Max = 8192;
    public const int DefaultWidth = 1920;
    public const int DefaultHeight = 1080;

    public static int Clamp(int value) => System.Math.Clamp(value, Min, Max);

    public static bool IsValid(int width, int height) => width is >= Min and <= Max && height is >= Min and <= Max;
}

/// <summary>Allowed audio sample rates of a project (Hz) and the default.</summary>
public static class ProjectAudio
{
    public const int DefaultSampleRate = 48000;

    public static readonly int[] SampleRates = [22050, 32000, 44100, 48000, 88200, 96000];

    /// <summary>The rate itself when it is one of the allowed ones, otherwise the default (a hand-edited or damaged file).</summary>
    public static int Normalize(int rate) => System.Array.IndexOf(SampleRates, rate) >= 0 ? rate : DefaultSampleRate;

    /// <summary>"48 kHz", "44.1 kHz", "22.05 kHz".</summary>
    public static string Label(int rate) => (rate / 1000.0).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + " kHz";
}

public class Timeline
{
    public const int MinTrackCount = 4;

    public static int GenerateNextId() => IdGenerator<Timeline>.Next();

    private int _id = IdGenerator<Timeline>.Next();
    public int Id
    {
        get => _id;
        init
        {
            _id = value;
            IdGenerator<Timeline>.Track(value);
        }
    }

    public FrameRate FrameRate { get; set; } = FrameRate.Fps30;
    public int Width { get; set; } = ProjectResolution.DefaultWidth;
    public int Height { get; set; } = ProjectResolution.DefaultHeight;
    public int SampleRate { get; set; } = ProjectAudio.DefaultSampleRate;
    public string Name { get; set; } = string.Empty;
    public int PlayheadPosition { get; set; }
    public int? WorkAreaIn { get; set; }
    public int? WorkAreaOut { get; set; }

    public readonly List<Track> Tracks = [];
    public List<Marker> Markers = [];

    public int? WorkAreaDuration =>
        (WorkAreaIn.HasValue && WorkAreaOut.HasValue) ? WorkAreaOut.Value - WorkAreaIn.Value : null;

    public IEnumerable<Clip> Clips
    {
        get
        {
            for (int i = 0; i < Tracks.Count; i++)
            {
                foreach (Clip clip in Tracks[i].Clips)
                    yield return clip;
            }
        }
    }

    public IEnumerable<Transition> Transitions
    {
        get
        {
            for (int i = 0; i < Tracks.Count; i++)
            {
                foreach (Transition transition in Tracks[i].Transitions)
                    yield return transition;
            }
        }
    }

    public int ClipCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < Tracks.Count; i++)
                count += Tracks[i].Clips.Count;
            return count;
        }
    }

    public Timeline()
    {
        for (int i = 0; i < MinTrackCount; i++)
        {
            Tracks.Add(new Track { Index = i, Timeline = this });
        }
    }

    public Track EnsureTrackExists(int targetIndex)
    {
        if (targetIndex < 0 || targetIndex >= Limits.TrackCount)
        {
            throw ClipErrors.TrackIndexOutOfBounds(targetIndex);
        }

        while (Tracks.Count <= targetIndex)
        {
            Tracks.Add(new Track { Index = Tracks.Count, Timeline = this });
        }

        return Tracks[targetIndex];
    }

    public List<Track> PruneTrailingEmptyTracks()
    {
        List<Track> pruned = [];
        while (Tracks.Count > MinTrackCount)
        {
            Track last = Tracks[^1];
            if (last.Clips.Count == 0 && last.Transitions.Count == 0)
            {
                pruned.Add(last);
                Tracks.RemoveAt(Tracks.Count - 1);
            }
            else
            {
                break;
            }
        }
        return pruned;
    }
}

public interface ITimelineOperations
{
    Timeline GetActive();
    void SetActive(Timeline timeline);
    void Add(Timeline timeline);
    void Delete(Timeline timeline);
    void ReplaceAll(IReadOnlyList<Timeline> timelines, Timeline active);
    IReadOnlyList<Timeline> GetAll();
    void SetPlayhead(int frame);
    void StepForward(int frames = 1);
    void StepBackward(int frames = 1);
    void GoToStart();
    void GoToEnd();
    void SetIn(int frame, Timeline? timeline = null);
    void SetOut(int frame, Timeline? timeline = null);
    void SetInAtPlayhead();
    void SetOutAtPlayhead();
    void SetInOutSelectedClips();
    void ClearIn(Timeline? timeline = null);
    void ClearOut(Timeline? timeline = null);
    void ClearInOut(Timeline? timeline = null);
    void Lift();
    void Extract();
    void SetName(string name, Timeline? timeline = null);
    void SetFrameRate(FrameRate frameRate, Timeline? timeline = null);
    void SetSettings(int width, int height, FrameRate frameRate, Timeline? timeline = null);
    int GetDuration(Timeline? timeline = null);
    int? GetLastClipFrame(Timeline? timeline = null);
    void Copy();
    void Paste();
    bool CanPasteAttributes();
    void PasteAttributes();
    bool CanRemoveAttributes();
    void RemoveAttributes(RemoveAttributesOptions? options = null);
    void DuplicateClips(IReadOnlyList<Clip> clips, int trackDelta, int frameDelta);
}

/// <summary>Which attributes <see cref="ITimelineOperations.RemoveAttributes"/> clears on selected clips. A null <see cref="EffectDefIds"/> clears every effect.</summary>
public sealed record RemoveAttributesOptions(
    IReadOnlySet<string>? EffectDefIds = null,
    bool RemoveSharedTransform = true,
    bool RemoveTemplate = true,
    bool ResetColor = true,
    bool ResetFxEnabled = true,
    bool ResetEnabled = true,
    bool ResetViewLock = true
)
{
    public static RemoveAttributesOptions All { get; } = new();
}
