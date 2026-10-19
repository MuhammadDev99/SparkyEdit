namespace SparkyEdit.PlaybackPipeline.FrameScheduling;

using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.ViewerPanel;

/// <summary>One future timeline frame, fully worked out on the UI thread: what to draw (<see cref="Scene"/>) and what to decode for it.</summary>
public sealed class PlannedFrame
{
    public required int Frame { get; init; }
    public required int Version { get; init; }
    public required RenderScene Scene { get; init; }
    /// <summary><see cref="Sources"/>[i] belongs to <see cref="Scene"/>.Layers[i].</summary>
    public required IReadOnlyList<LayerSource> Sources { get; init; }
}

/// <summary>What the presenter last put on screen (for the viewer's info strip). Built a few times a second, not per frame.</summary>
public sealed class PresentInfo
{
    public int Frame { get; init; }
    public int Layers { get; init; }
    public string? AssetName { get; init; }
    public bool UsedProxy { get; init; }
    /// <summary>Decoding all layers of the frame (GPU decode + colour conversion; nothing is copied to the CPU).</summary>
    public long DecodeMs { get; init; }
    /// <summary>Name of the GPU that decodes.</summary>
    public string? Decoder { get; init; }
    /// <summary>Decode + draw + present of the frame.</summary>
    public double RenderMs { get; init; }
}

/// <summary>
/// Plays the timeline without the UI thread being in the picture path.
///
///   UI thread      looks a few frames ahead (<see cref="Update"/>): works out the scene + decode sources of the next frames from the live
///                  timeline, and hands them over as immutable <see cref="PlannedFrame"/>s. It is the only code that touches the timeline.
///   presenter      one high-priority thread: waits on a high resolution timer until the next frame boundary of the master clock
///   thread         (audio device, else wall clock: <see cref="PlaybackManager.TryGetClockFrame"/>), takes the newest planned frame whose time has
///                  come, decodes its layers on the GPU (<see cref="VideoDecoderService"/>), draws them straight from the decoder's textures
///                  and presents. It owns the swapchain while the engine runs, so a UI hitch cannot delay or skip a picture.
///
/// Decoding happens on the presenter thread, right before drawing, on purpose: the decoder lends out its textures (a ring of
/// <see cref="GpuVideoDecoder.RingSize"/> per clip) and shares one D3D11 device with the renderer, so a picture decoded ahead of time could be
/// overwritten before it is drawn. A frame the clock has already passed is never decoded: the presenter jumps to the newest one that still counts.
///
/// An edit while playing changes the picture signature of the planned frames (or the plan version): everything planned is thrown away and
/// planned again from the current frame. A seek does the same.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PlaybackEngine : IDisposable
{
    /// <summary>How many frames beyond the clock are planned.</summary>
    private const int Ahead = 10;
    /// <summary>The UI thread plans at most this many frames per tick, so a tick stays cheap.</summary>
    private const int MaxPlanPerTick = 6;

    private readonly VideoSurface _surface;
    private readonly object _gate = new();
    private readonly List<PlannedFrame> _queue = new();   // planned, not shown yet (ascending frame)
    private readonly AutoResetEvent _arrived = new(false); // a frame was planned (wakes the presenter early)

    private Thread? _presenter;
    private volatile bool _running;

    // Plan state: UI thread only
    private int _baseVersion;
    private int _replans;
    private int _nextPlan;
    private bool _hasPlan;
    private readonly Dictionary<int, int> _signatures = new();

    // Shared (guarded by _gate)
    private int _version;
    private int _lastPresented = int.MinValue;

    private long _presented;
    private long _dropped;
    private PresentInfo? _info;

    public PlaybackEngine(VideoSurface surface) => _surface = surface;

    public bool Running => _running;

    /// <summary>Pictures put on screen since the engine started.</summary>
    public long PresentedCount => Interlocked.Read(ref _presented);

    public PresentInfo? Info => Volatile.Read(ref _info);

    // ------------------------------------------------------------------ control (UI thread)

    public void Start()
    {
        if (_running)
            return;

        lock (_gate)
        {
            ClearLocked();
            _lastPresented = int.MinValue;
        }
        _hasPlan = false;
        _signatures.Clear();

        _running = true;
        _surface.PresenterOwns = true;

        _presenter = new Thread(PresentLoop) { IsBackground = true, Name = "SparkyEdit presenter", Priority = ThreadPriority.Highest };
        _presenter.Start();
    }

    public void Stop()
    {
        if (!_running)
            return;

        _running = false;
        _arrived.Set();
        _presenter?.Join(3000); // a frame in flight finishes first, so nothing draws after Stop returns
        _presenter = null;

        _surface.PresenterOwns = false;
        lock (_gate)
            ClearLocked();
        _hasPlan = false;
        _signatures.Clear();
    }

    public void Dispose()
    {
        Stop();
        _arrived.Dispose();
    }

    private void ClearLocked()
    {
        _queue.Clear();
    }

    private void Reset(int version, int fromFrame)
    {
        lock (_gate)
        {
            _version = version;
            ClearLocked();
            _lastPresented = int.MinValue;
        }
        _signatures.Clear();
        _nextPlan = fromFrame;
        _hasPlan = true;
    }

    // ------------------------------------------------------------------ planning (UI thread)

    /// <summary>
    /// UI thread, once per display tick while playing: notices edits and seeks, and plans the frames in front of the clock.
    /// Cheap when nothing changed (two signature checks and one or two new frames).
    /// </summary>
    /// <summary>The camera the planned frames are built for (the viewer's projection toggle). A change re-plans the frames already queued.</summary>
    public ViewportProjection Projection { get; set; }

    public void Update(Timeline timeline, bool preferProxy)
    {
        PlaybackManager playback = PlaybackManager.Instance;
        if (!_running || !playback.TryGetClockFrame(out double clock))
            return;

        int cur = (int)Math.Floor(clock + 1e-6);
        int baseVersion = HashCode.Combine(playback.PlanVersion, preferProxy, RuntimeHelpers.GetHashCode(timeline), Projection);

        if (!_hasPlan || baseVersion != _baseVersion)
        {
            _baseVersion = baseVersion;
            Reset(HashCode.Combine(baseVersion, ++_replans), cur);
        }
        else
        {
            // An edit that does not show up as a clip / track change (an effect value, a proxy that finished...) still changes the signature of
            // the frames about to be shown: look at the next one and the farthest one planned.
            if (SignatureChanged(timeline, cur + 1, preferProxy) || SignatureChanged(timeline, _nextPlan - 1, preferProxy))
                Reset(HashCode.Combine(baseVersion, ++_replans), cur);
        }

        int version;
        lock (_gate)
            version = _version;

        int last = cur + Ahead;
        int? end = TimelineEditor.Timeline.GetLastClipFrame();
        if (end.HasValue && end.Value > 0)
            last = Math.Min(last, end.Value);

        int first = Math.Max(_nextPlan, cur);
        long started = Stopwatch.GetTimestamp();
        int planned = 0;
        for (int frame = first; frame <= last && planned < MaxPlanPerTick; frame++)
        {
            ResolveResult resolved = ClipResolver.Resolve(timeline, frame);
            RenderScene scene = SceneBuilder.Build(resolved, frame, timeline.Width, timeline.Height, null, Projection);

            List<LayerSource> sources = new(scene.Layers.Count);
            foreach (RenderLayer layer in scene.Layers)
                sources.Add(LayerSource.From(layer.Source, preferProxy));

            _signatures[frame] = Signature(timeline, frame, resolved, preferProxy);
            _nextPlan = frame + 1;
            planned++;

            lock (_gate)
            {
                if (_version != version)
                    return; // cannot happen on the UI thread, but never queue into a newer plan
                _queue.Add(new PlannedFrame { Frame = frame, Version = version, Scene = scene, Sources = sources });
            }

            if ((Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency > 3.0)
                break; // a tick must stay short: the rest is planned on the next one
        }

        if (planned > 0)
            _arrived.Set(); // the presenter may be waiting for exactly this frame

        if (_signatures.Count > 64)
        {
            List<int> old = new();
            foreach (int key in _signatures.Keys)
            {
                if (key < cur)
                    old.Add(key);
            }
            foreach (int key in old)
                _signatures.Remove(key);
        }
    }

    private bool SignatureChanged(Timeline timeline, int frame, bool preferProxy)
    {
        if (!_signatures.TryGetValue(frame, out int planned))
            return false;
        return Signature(timeline, frame, ClipResolver.Resolve(timeline, frame), preferProxy) != planned;
    }

    /// <summary>Everything that decides the picture of a frame (the same ingredients as the viewer's own signature).</summary>
    private static int Signature(Timeline timeline, int frame, ResolveResult resolved, bool preferProxy)
    {
        HashCode hash = new();
        hash.Add(timeline);
        hash.Add(timeline.Width);
        hash.Add(timeline.Height);
        hash.Add(frame);
        hash.Add(resolved.Unsupported.Count);
        hash.Add(preferProxy);
        resolved.HashLightsInto(ref hash); // a light clip appearing / moving changes the lighting of the frame
        foreach (ResolvedLayer rl in resolved.Layers)
        {
            hash.Add(rl.Clip);
            hash.Add(rl.SourceSeconds);
            hash.Add(rl.Clip.Effects?.ContentHash ?? 0);
            if (rl.Parents != null)
            {
                foreach (ParentClip parent in rl.Parents)
                {
                    hash.Add(parent.Clip);
                    hash.Add(parent.Clip.Effects?.ContentHash ?? 0);
                }
            }
            hash.Add(LayerSource.ProxyPathOf(rl.Asset), StringComparer.OrdinalIgnoreCase);
            if (rl.Asset is SparkyEdit.AssetPanel.ModelAsset model)
                hash.Add(model.TextureFilter); // changing a model's texture filtering must re-plan the frames
        }
        return hash.ToHashCode();
    }

    // ------------------------------------------------------------------ presenter thread

    private void PresentLoop()
    {
        uint mmcssIndex = 0;
        IntPtr mmcss = IntPtr.Zero;
        try
        {
            mmcss = AvSetMmThreadCharacteristicsW("Playback", ref mmcssIndex);
        }
        catch
        {
            // no MMCSS: the thread priority alone has to do
        }

        // High resolution timer (Windows 10 1803+); without it the loop falls back to short waits and spinning
        IntPtr timer = IntPtr.Zero;
        try
        {
            timer = CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        }
        catch
        {
            timer = IntPtr.Zero;
        }

        IntPtr arrived = _arrived.SafeWaitHandle.DangerousGetHandle();
        IntPtr[] both = [timer, arrived];
        IntPtr[] arrivedOnly = [arrived];
        List<RenderItem> items = new(8);
        PlaybackManager playback = PlaybackManager.Instance;
        double lastInfoMs = 0;

        try
        {
            while (_running)
            {
                if (!playback.TryGetClockFrame(out double clock))
                {
                    WaitForMultipleObjects(1, arrivedOnly, false, 4); // not playing (yet): idle
                    continue;
                }

                double fps = Math.Max(1.0, playback.ClockFps);
                int cur = (int)Math.Floor(clock + 1e-6);
                TryPresent(cur, clock, fps, items, ref lastInfoMs);

                // Sleep until the next frame boundary, or until a picture arrives that can be shown now
                double untilNext = ((cur + 1) - clock) / fps;
                WaitFor(timer, both, arrivedOnly, untilNext);
            }
        }
        finally
        {
            if (timer != IntPtr.Zero)
                CloseHandle(timer);
            if (mmcss != IntPtr.Zero)
            {
                try { AvRevertMmThreadCharacteristics(mmcss); } catch { /* thread is ending */ }
            }
        }
    }

    private static readonly Stopwatch s_clock = Stopwatch.StartNew();
    private static double NowMs => s_clock.Elapsed.TotalMilliseconds;

    private void TryPresent(int cur, double clock, double fps, List<RenderItem> items, ref double lastInfoMs)
    {
        PlannedFrame? best = null;
        lock (_gate)
        {
            int bestIndex = -1;
            for (int i = 0; i < _queue.Count; i++)
            {
                if (_queue[i].Frame <= cur && (bestIndex < 0 || _queue[i].Frame > _queue[bestIndex].Frame))
                    bestIndex = i;
            }
            if (bestIndex < 0)
                return; // nothing planned for this moment yet: keep what is on screen

            best = _queue[bestIndex];
            // Everything up to the chosen frame leaves the queue: older planned frames were late and are dropped without being decoded
            for (int i = _queue.Count - 1; i >= 0; i--)
            {
                PlannedFrame planned = _queue[i];
                if (planned.Frame > best.Frame)
                    continue;
                _queue.RemoveAt(i);
                if (!ReferenceEquals(planned, best) && planned.Frame > _lastPresented)
                    Interlocked.Increment(ref _dropped);
            }

            if (best.Frame == _lastPresented)
                return;
        }

        // Decode + draw in one go (VideoSurface holds its render lock for both). If an edit or a seek replanned everything meanwhile the
        // frame is stale and is not drawn.
        PlannedFrame frame = best;
        double start = NowMs;
        bool drawn = _surface.DecodeAndPresent(frame.Scene, frame.Sources, items, () => IsCurrent(frame), out DecodeSummary summary);
        double renderMs = NowMs - start;

        if (!drawn)
            return;

        Interlocked.Increment(ref _presented);
        lock (_gate)
            _lastPresented = frame.Frame;

        if (start - lastInfoMs > 100.0)
        {
            lastInfoMs = start;
            Volatile.Write(ref _info, new PresentInfo
            {
                Frame = frame.Frame,
                Layers = frame.Scene.Layers.Count,
                AssetName = summary.TopAsset,
                UsedProxy = summary.TopUsedProxy,
                DecodeMs = summary.DecodeMs,
                Decoder = _surface.DecoderName,
                RenderMs = renderMs,
            });
        }
    }

    /// <summary>False once a replan (edit / seek) made this planned frame obsolete.</summary>
    private bool IsCurrent(PlannedFrame frame)
    {
        lock (_gate)
            return _running && frame.Version == _version;
    }

    private void WaitFor(IntPtr timer, IntPtr[] both, IntPtr[] arrivedOnly, double seconds)
    {
        if (seconds <= 0.0)
            return;

        if (seconds <= 0.0008)
        {
            // Too short for a kernel wait to be accurate: spin the last bit
            long end = Stopwatch.GetTimestamp() + (long)(seconds * Stopwatch.Frequency);
            while (_running && Stopwatch.GetTimestamp() < end)
                Thread.SpinWait(20);
            return;
        }

        // Wake a little early; the next loop spins the remainder
        double wait = seconds - 0.0005;
        if (timer != IntPtr.Zero)
        {
            long due = -(long)(wait * 10_000_000.0); // negative = relative, in 100 ns units
            if (SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
            {
                WaitForMultipleObjects(2, both, false, 100);
                return;
            }
        }
        WaitForMultipleObjects(1, arrivedOnly, false, (uint)Math.Max(1, (int)(wait * 1000.0)));
    }

    // ------------------------------------------------------------------ Win32

    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
    private const uint TIMER_ALL_ACCESS = 0x1F0003;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, string? name, uint flags, uint desiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(IntPtr timer, ref long dueTime, int period, IntPtr completionRoutine, IntPtr argument, [MarshalAs(UnmanagedType.Bool)] bool resume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForMultipleObjects(uint count, IntPtr[] handles, [MarshalAs(UnmanagedType.Bool)] bool waitAll, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [DllImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);
}
