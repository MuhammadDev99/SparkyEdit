namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Diagnostics;

/// <summary>
/// Makes the audio audible while the playhead is moved by hand (dragging the needle, stepping, jumping): each time the playhead
/// lands on a new frame a short burst of the timeline's audio plays from there; dragging backwards plays the burst reversed.
/// Driven from <c>CameraViewerWindow.Tick</c>, which already follows the scrub position. UI thread only.
/// Set SPARKYEDIT_NO_SCRUB_AUDIO=1 to turn it off.
/// </summary>
internal sealed class ScrubAudio
{
    public static ScrubAudio Instance { get; } = new();

    private static readonly bool Disabled = Environment.GetEnvironmentVariable("SPARKYEDIT_NO_SCRUB_AUDIO") == "1";
    // One grain per frame the playhead lands on: two frames long (never shorter than 50 ms), so that the grains of neighbouring frames overlap by half
    // and the window of each one (see AudioEngine) blends them without clicks. SPARKYEDIT_SCRUB_MS sets a fixed length instead. Dragging backwards plays forward bursts too (easiest to
    // recognise); SPARKYEDIT_SCRUB_REVERSE=1 plays them reversed, like tape.
    private const double MinBurstMs = 50.0;
    private static readonly double FixedBurstMs = double.TryParse(Environment.GetEnvironmentVariable("SPARKYEDIT_SCRUB_MS"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double ms) ? ms : 0.0;
    private static readonly bool Reverse = Environment.GetEnvironmentVariable("SPARKYEDIT_SCRUB_REVERSE") == "1";
    private const double IdleReleaseMs = 500.0;  // after this long without a move the WAV files are released again
    private const double RetryDeviceMs = 2000.0; // no audio device: do not retry on every move

    private Timeline? _timeline;
    private int _heardFrame;       // the frame the last burst (or the last known position) belongs to
    private long _lastTrigger;
    private long _retryAt;
    private bool _armed;
    private bool _wasPlaying;
    private bool _dirty;
    private AudioPlan? _plan;

    private ScrubAudio()
    {
        TimelineEditor.OnChange += change =>
        {
            if (change.AddedClips.Count + change.UpdatedClips.Count + change.DeletedClips.Count
                + change.AddedTracks.Count + change.UpdatedTracks.Count + change.DeletedTracks.Count
                + change.AddedTransitions.Count + change.UpdatedTransitions.Count + change.DeletedTransitions.Count > 0)
                _dirty = true;
        };
        SceneListener.Changed += () => _dirty = true; // the 3D listener (Scene Viewer camera) moved
        TrackMixSignal.Changed += () => _dirty = true; // a track's gain / pan / mute / solo was changed in the Audio Mixer
    }

    /// <summary>Call every tick with the frame the viewer is showing (the preview frame while the needle is dragged).</summary>
    public void Update(Timeline timeline, int frame)
    {
        if (Disabled)
            return;

        long now = Stopwatch.GetTimestamp();

        if (PlaybackManager.Instance.IsPlaying)
        {
            // Playback has its own plan and clock; just keep track of where the playhead is
            _armed = false;
            _timeline = timeline;
            _heardFrame = frame;
            _wasPlaying = true;
            return;
        }

        if (_wasPlaying)
        {
            // Playback just stopped: the playhead coming to rest on its last frame is not a scrub (it would play a burst right after the stop)
            _wasPlaying = false;
            _heardFrame = frame;
            return;
        }

        if (!ReferenceEquals(timeline, _timeline))
        {
            _timeline = timeline;
            _heardFrame = frame;
            return;
        }

        if (frame != _heardFrame)
        {
            Trigger(timeline, frame, frame > _heardFrame ? 1 : -1, now);
            _heardFrame = frame;
        }
        else if (_armed && Ms(_lastTrigger, now) > IdleReleaseMs && AudioEngine.Instance.ReleaseIfIdle())
        {
            _armed = false;
            _plan = null;
        }
    }

    private void Trigger(Timeline timeline, int frame, int direction, long now)
    {
        if (now < _retryAt)
            return;

        AudioEngine engine = AudioEngine.Instance;
        if (!_armed || _dirty || _plan == null || !ReferenceEquals(engine.CurrentPlan, _plan))
        {
            if (!engine.EnsureOpen())
            {
                _retryAt = now + (long)(RetryDeviceMs * Stopwatch.Frequency / 1000.0);
                return;
            }
            _plan = AudioPlanBuilder.Build(timeline);
            engine.SetPlan(_plan);
            _armed = true;
            _dirty = false;
        }

        double fps = timeline.FrameRate.ToFps();
        if (fps <= 0.0 || double.IsNaN(fps) || double.IsInfinity(fps))
            fps = 30.0;

        double burstMs = FixedBurstMs > 0.0 ? FixedBurstMs : Math.Max(MinBurstMs, 2000.0 / fps);
        engine.Scrub(frame / fps, Reverse ? direction : 1, (int)Math.Round(burstMs * AudioEngine.SampleRate / 1000.0));
        _lastTrigger = now;
    }

    private static double Ms(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;
}
