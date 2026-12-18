namespace SparkyEdit.TimelinePanel;

using Avalonia.Threading;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Diagnostics;
using System.Threading;
using SparkyEdit.PlaybackPipeline.AudioOutput;
using SparkyEdit.PlaybackPipeline.SceneComposition;

public sealed class PlaybackManager : ISingleton<PlaybackManager>
{
    public static PlaybackManager Instance { get; } = new();

    private DispatcherTimer? _playbackTimer;
    private double _fps = 30.0;

    /// <summary>
    /// Where the playback clock started and which source drives it. Immutable: the UI thread publishes a new one on start / seek / audio stall,
    /// and any thread (the presenter) reads the current one, so the clock needs no lock and never waits for the UI thread.
    /// </summary>
    private sealed class ClockState
    {
        public required int StartFrame { get; init; }
        public required double StartSeconds { get; init; }
        public required double Fps { get; init; }
        public required double Speed { get; init; }     // playback speed (1 = normal); anything else runs on the wall clock, without sound
        public required bool Audio { get; init; }       // audio is the master clock: the playhead follows what is being heard
        public required long StartTimestamp { get; init; } // Stopwatch timestamp of the start (wall clock, used when there is no audio or it stalls)
    }

    private ClockState? _state;
    private double _lastClockFrame;   // newest clock reading (any thread), used to carry on without a jump when the audio device stalls
    private int _epoch;               // +1 on every start / seek: a picture planned before it belongs to another position
    private int _editVersion;         // +1 on every clip / track edit
    private bool _planDirty;

    public bool IsPlaying => _playbackTimer?.IsEnabled ?? false;

    /// <summary>Changes on every start and seek, and on every clip / track edit. A plan made for another value is out of date. Any thread.</summary>
    public int PlanVersion => HashCode.Combine(Volatile.Read(ref _epoch), Volatile.Read(ref _editVersion));

    /// <summary>Frames per second of the timeline being played. Any thread.</summary>
    public double ClockFps => _state?.Fps ?? _fps;

    /// <summary>
    /// ANY THREAD. The timeline position (in frames, fractional) that should be on screen right now: the audio device while it runs, otherwise the
    /// wall clock. False when nothing is playing. The picture presenter reads this on its own thread.
    /// </summary>
    public bool TryGetClockFrame(out double frame)
    {
        frame = 0.0;
        ClockState? state = Volatile.Read(ref _state);
        if (state == null)
            return false;

        double elapsedSeconds;
        if (state.Audio && state.Speed == 1.0 && AudioEngine.Instance.TryGetClock(out double heard))
        {
            elapsedSeconds = Math.Max(0.0, heard - state.StartSeconds);
        }
        else
        {
            if (state.Audio)
            {
                // The audio device stalled or disappeared: carry on from the last position on the wall clock (whichever thread notices first wins)
                double last = Volatile.Read(ref _lastClockFrame);
                ClockState wall = new()
                {
                    StartFrame = (int)Math.Floor(last),
                    StartSeconds = 0.0,
                    Fps = state.Fps,
                    Speed = state.Speed,
                    Audio = false,
                    StartTimestamp = Stopwatch.GetTimestamp(),
                };
                if (Interlocked.CompareExchange(ref _state, wall, state) == state)
                    Interlocked.Increment(ref _epoch);
                state = Volatile.Read(ref _state);
                if (state == null)
                    return false;
            }
            elapsedSeconds = (Stopwatch.GetTimestamp() - state.StartTimestamp) / (double)Stopwatch.Frequency;
        }

        frame = state.StartFrame + elapsedSeconds * state.Fps * state.Speed;
        Volatile.Write(ref _lastClockFrame, frame);
        return true;
    }

    /// <summary>
    /// Fired when playback starts (true) or stops (false) to update UI transport controls.
    /// </summary>
    public event Action<bool>? PlaybackStateChanged;

    private PlaybackManager()
    {
        // Edits while playing (undo, trim, speed...) change what must be heard: rebuild the audio plan on the next tick
        // (clips / tracks only: the playhead moving every tick also raises OnChange and must not rebuild the plan)
        TimelineEditor.OnChange += change =>
        {
            if (change.AddedClips.Count + change.UpdatedClips.Count + change.DeletedClips.Count
                + change.AddedTracks.Count + change.UpdatedTracks.Count + change.DeletedTracks.Count
                + change.AddedTransitions.Count + change.UpdatedTransitions.Count + change.DeletedTransitions.Count > 0)
            {
                _planDirty = true;
                Interlocked.Increment(ref _editVersion);
            }
        };

        // The 3D listener moved (Scene Viewer camera, with Settings > "Listener follows the Scene Viewer camera"): the speakers are heard from elsewhere.
        // Only the audio plan is outdated, not the pictures, so _editVersion (the video frame cache key) stays.
        SceneListener.Changed += () => _planDirty = true;
        // The Audio Mixer panel edited a track's gain / pan / mute / solo directly (no StateChange): only the audio plan is outdated.
        SparkyEdit.PlaybackPipeline.AudioOutput.TrackMixSignal.Changed += () => _planDirty = true;
    }

    /// <summary>
    /// The media behind clips changed without the clips being edited: a proxy or the conformed audio was made after the clips were placed
    /// (they played the original until then). The audio plan is built again on the next tick and the picture plan is outdated too.
    /// </summary>
    public void NotifyMediaChanged()
    {
        _planDirty = true;
        Interlocked.Increment(ref _editVersion);
    }

    // ---- playback speed ----

    /// <summary>The speeds the faster / slower keys step through.</summary>
    private static readonly double[] SpeedSteps = [0.25, 0.5, 1.0, 2.0, 4.0, 8.0];

    private SparkyEdit.Features.Notification? _speedToast;

    /// <summary>How fast playback runs (1 = normal). Kept while stopped and used by the next start. Above or below 1x there is no sound.</summary>
    public double PlaybackSpeed { get; private set; } = 1.0;

    /// <summary>Fired when the playback speed changed.</summary>
    public event Action<double>? PlaybackSpeedChanged;

    public void FasterPlayback()
    {
        foreach (double step in SpeedSteps)
        {
            if (step > PlaybackSpeed + 1e-6)
            {
                SetPlaybackSpeed(step);
                return;
            }
        }
        SetPlaybackSpeed(SpeedSteps[^1]);
    }

    public void SlowerPlayback()
    {
        for (int i = SpeedSteps.Length - 1; i >= 0; i--)
        {
            if (SpeedSteps[i] < PlaybackSpeed - 1e-6)
            {
                SetPlaybackSpeed(SpeedSteps[i]);
                return;
            }
        }
        SetPlaybackSpeed(SpeedSteps[0]);
    }

    public void SetPlaybackSpeed(double speed)
    {
        speed = Math.Clamp(speed, SpeedSteps[0], SpeedSteps[^1]);
        bool changed = Math.Abs(speed - PlaybackSpeed) > 1e-9;
        if (changed)
        {
            // While playing, carry on from where the picture is NOW with the new speed (and the sound back on at 1x)
            if (IsPlaying && TryGetClockFrame(out double now))
            {
                int frame = (int)Math.Floor(now);
                PlaybackSpeed = speed;
                double startSeconds = frame / _fps;
                bool audioClock = false;
                if (speed == 1.0)
                {
                    AudioEngine audio = AudioEngine.Instance;
                    if (audio.EnsureOpen())
                    {
                        audio.SetPlan(AudioPlanBuilder.Build(TimelineEditor.Timeline.GetActive()!));
                        _planDirty = false;
                        audioClock = audio.Start(startSeconds);
                    }
                }
                else
                {
                    AudioEngine.Instance.Stop();
                }
                PublishClock(frame, startSeconds, audioClock);
            }
            else
            {
                PlaybackSpeed = speed;
            }
            PlaybackSpeedChanged?.Invoke(speed);
        }

        ShowSpeed();
    }

    /// <summary>A short notice with the current speed; the one of the last key press is replaced, not stacked.</summary>
    private void ShowSpeed()
    {
        if (_speedToast != null)
            SparkyEdit.Features.NotificationPortal.Instance.Close(_speedToast);

        string text = PlaybackSpeed == 1.0 ? "Normal speed" : $"{PlaybackSpeed:0.##}x" + (PlaybackSpeed > 1.0 ? " faster" : " slower") + " (no sound)";
        _speedToast = new SparkyEdit.Features.Notification
        {
            Type = SparkyEdit.Features.NotificationType.Information,
            Title = "Playback speed",
            Content = text,
            DurationMs = 1200,
        };
        SparkyEdit.Features.NotificationPortal.Instance.Show(_speedToast);
    }

    public void TogglePlayPause()
    {
        if (IsPlaying)
        {
            StopPlayback();
        }
        else
        {
            StartPlayback();
        }
    }

    public void StartPlayback()
    {
        if (IsPlaying) return;

        var timeline = TimelineEditor.Timeline.GetActive();
        if (timeline == null) return;

        int? lastFrame = TimelineEditor.Timeline.GetLastClipFrame();

        // If starting playback at or past the end of the timeline, wrap to start
        if (lastFrame.HasValue && lastFrame.Value > 0 && timeline.PlayheadPosition >= lastFrame.Value)
        {
            TimelineEditor.Timeline.GoToStart();
        }

        double fps = timeline.FrameRate.ToFps();
        _fps = (fps <= 0.0 || double.IsNaN(fps) || double.IsInfinity(fps)) ? 30.0 : fps;

        int startFrame = timeline.PlayheadPosition;
        bool audioClock = false;
        double startSeconds = startFrame / _fps;
        AudioEngine audio = AudioEngine.Instance;
        if (PlaybackSpeed == 1.0 && audio.EnsureOpen())
        {
            audio.SetPlan(AudioPlanBuilder.Build(timeline));
            _planDirty = false;
            audioClock = audio.Start(startSeconds);
        }

        PublishClock(startFrame, startSeconds, audioClock);

        if (_playbackTimer == null)
        {
            _playbackTimer = new DispatcherTimer(DispatcherPriority.Render);
            _playbackTimer.Tick += OnPlaybackTick;
        }

        // Target high-frequency timer ticks; wall-clock math guarantees exact frame pacing
        _playbackTimer.Interval = TimeSpan.FromMilliseconds(1000.0 / Math.Max(_fps, 60.0));
        _playbackTimer.Start();

        PlaybackStateChanged?.Invoke(true);
    }

    public void StopPlayback()
    {
        if (!IsPlaying) return;

        Volatile.Write(ref _state, null);
        AudioEngine.Instance.Stop();
        if (_playbackTimer != null && _playbackTimer.IsEnabled)
        {
            _playbackTimer.Stop();
        }

        PlaybackStateChanged?.Invoke(false);
    }

    /// <summary>
    /// Called by the viewer on every display frame while playing: moves the playhead to where the clock says it should be NOW.
    /// The DispatcherTimer alone fires unevenly (~40 times a second for a 60 fps timeline), so the viewer would skip frames;
    /// this keeps the playhead in step with the display. Harmless to call in addition to the timer (it is clock based).
    /// </summary>
    public void PumpFrame()
    {
        if (IsPlaying)
            OnPlaybackTick(null, EventArgs.Empty);
    }

    private void OnPlaybackTick(object? sender, EventArgs e)
    {
        var timeline = TimelineEditor.Timeline.GetActive();
        if (timeline == null)
        {
            StopPlayback();
            return;
        }

        if (_state?.Audio == true && _planDirty)
        {
            AudioEngine.Instance.SetPlan(AudioPlanBuilder.Build(timeline));
            _planDirty = false;
        }

        // The audio device is the clock (what is heard NOW), so the picture can never drift from the sound. The video decoder
        // may skip frames when it is slow; the clock does not care. Without audio, the wall clock takes over (no drift either).
        if (!TryGetClockFrame(out double clockFrame))
            return;
        int targetFrame = (int)Math.Floor(clockFrame + 1e-6);

        int? lastFrame = TimelineEditor.Timeline.GetLastClipFrame();
        if (lastFrame.HasValue && lastFrame.Value > 0 && targetFrame >= lastFrame.Value)
        {
            TimelineEditor.Timeline.SetPlayhead(lastFrame.Value);
            StopPlayback();
            return;
        }

        if (targetFrame != timeline.PlayheadPosition)
        {
            TimelineEditor.Timeline.SetPlayhead(targetFrame);
        }
    }

    public void StepForward(int frames = 1)
    {
        StopPlayback();
        TimelineEditor.Timeline.StepForward(frames);
    }

    public void StepBackward(int frames = 1)
    {
        StopPlayback();
        TimelineEditor.Timeline.StepBackward(frames);
    }

    public void GoToStart()
    {
        StopPlayback();
        TimelineEditor.Timeline.GoToStart();
    }

    public void GoToEnd()
    {
        StopPlayback();
        TimelineEditor.Timeline.GoToEnd();
    }

    public void SetPlayheadFrame(int frame)
    {
        if (IsPlaying)
        {
            double startSeconds = frame / _fps;
            bool audioClock = _state?.Audio == true && PlaybackSpeed == 1.0 && AudioEngine.Instance.Start(startSeconds);
            PublishClock(frame, startSeconds, audioClock);
        }

        TimelineEditor.Timeline.SetPlayhead(frame);
    }

    /// <summary>UI thread: anchors the clock at a frame (start of playback, or a seek while playing) and tells planners the old plan is void.</summary>
    private void PublishClock(int startFrame, double startSeconds, bool audio)
    {
        Volatile.Write(ref _lastClockFrame, startFrame);
        Volatile.Write(ref _state, new ClockState
        {
            StartFrame = startFrame,
            StartSeconds = startSeconds,
            Fps = _fps,
            Speed = PlaybackSpeed,
            Audio = audio,
            StartTimestamp = Stopwatch.GetTimestamp(),
        });
        Interlocked.Increment(ref _epoch);
    }
}
