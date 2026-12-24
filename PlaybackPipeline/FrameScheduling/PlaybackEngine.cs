namespace SparkyEdit.PlaybackPipeline.FrameScheduling;

using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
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
        HitchLog.Write("Playback", "started: hitch logging is on (group \"Hitch\" in the logger; SPARKY_HITCHLOG=0 turns it off)");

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
    public void Update(Timeline timeline, bool preferProxy)
    {
        PlaybackManager playback = PlaybackManager.Instance;
        if (!_running || !playback.TryGetClockFrame(out double clock))
            return;

        int cur = (int)Math.Floor(clock + 1e-6);
        int baseVersion = HashCode.Combine(playback.PlanVersion, preferProxy, RuntimeHelpers.GetHashCode(timeline));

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
            RenderScene scene = SceneBuilder.Build(resolved, frame, timeline.Width, timeline.Height, null);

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

        PlanWarmup(timeline, cur, preferProxy);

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

    // ------------------------------------------------------------------ warm-up of what the next scene needs

    // A scene change used to hitch for 200-350 ms: the first frame of a clip parsed its .glb (UI/render job), uploaded its vertices + texture + mip chain
    // inside the render lock, and loaded its still pictures. Now the clips that start in the next WarmSeconds are prepared beforehand:
    // models are parsed on the thread pool and uploaded one per frame by the presenter (WarmModel), stills are prefetched (ImageTextureService.Prefetch).
    private static readonly double[] WarmSeconds = [0.0, 0.5, 1.0, 2.0, 3.0, 5.0, 8.0];   // models stay resident for DiligentRenderer.ModelKeepFrames (1800 frames), far longer than this look-ahead
    private const int WarmEveryTicks = 6;
    private int _warmTick;
    private readonly HashSet<string> _warmLoading = new(StringComparer.OrdinalIgnoreCase);   // paths being parsed (UI thread + pool)
    private readonly System.Collections.Concurrent.ConcurrentQueue<ModelData> _warmUploads = new();
    private readonly Dictionary<ModelData, long> _warmedAt = new();                          // presenter thread only: model -> tick of its last upload

    /// <summary>UI thread, cheap: looks 0.4 / 0.8 / 1.2 s ahead for models and still pictures that are not ready yet and starts preparing them.</summary>
    private void PlanWarmup(Timeline timeline, int cur, bool preferProxy)
    {
        if (++_warmTick % WarmEveryTicks != 0 || !DiligentRenderer.ModelSupported)
            return;

        double fps = Math.Max(1.0, PlaybackManager.Instance.ClockFps);
        foreach (double ahead in WarmSeconds)
        {
            ResolveResult resolved = ClipResolver.Resolve(timeline, cur + (int)Math.Round(ahead * fps));
            foreach (ResolvedLayer rl in resolved.Layers)
            {
                if (rl.Asset is SparkyEdit.AssetPanel.ModelAsset model)
                {
                    string path = SparkyEdit.AssetPanel.ModelImporter.ResolvePath(model);
                    if (path.Length == 0)
                        continue;

                    // Already parsed: hand it to the presenter (a no-op there while it is resident). Otherwise parse it on the pool first.
                    if (SparkyEdit.AssetPanel.ModelImporter.TryGetParsed(path) is { } parsed)
                        _warmUploads.Enqueue(parsed);
                    else if (AddLoading(path))
                    {
                        string p = path;
                        System.Threading.Tasks.Task.Run(() =>
                        {
                            try
                            {
                                long t0 = Stopwatch.GetTimestamp();
                                SparkyEdit.AssetPanel.ModelImporter.TryLoad(p, out string? err);
                                HitchLog.Write("Warm-up parse", $"{System.IO.Path.GetFileName(p)} parsed in the background in {HitchLog.Ms(t0):F0} ms{(err != null ? ", FAILED: " + err : "")}");
                            }
                            finally { lock (_warmLoading) _warmLoading.Remove(p); }
                        });
                    }
                }
                else if (rl.Asset is SparkyEdit.AssetPanel.TextAsset textAsset && textAsset.ExtrudeDepth > 0.0)
                {
                    // A 3D text: build its solid off the render thread, then hand its parts to the presenter's sliced upload (see RunWarmUpload)
                    if (AddLoading("text:" + textAsset.MaskKey))
                    {
                        System.Threading.Tasks.Task.Run(() =>
                        {
                            try
                            {
                                TextSolid? solid = TextRasterizer.GetSolid(textAsset);
                                if (solid != null)
                                {
                                    if (solid.Fused != null)
                                        _warmUploads.Enqueue(solid.Fused);
                                    _warmUploads.Enqueue(solid.Glyphs);
                                    _warmUploads.Enqueue(solid.Caps);
                                }
                            }
                            catch (Exception) { }
                            finally { lock (_warmLoading) _warmLoading.Remove("text:" + textAsset.MaskKey); }
                        });
                    }
                }
                else if (rl.Asset is SparkyEdit.AssetPanel.ImageAsset)
                {
                    LayerSource source = LayerSource.From(rl, preferProxy);
                    if (source.IsStill && source.ParticleJson == null)
                    {
                        string? proxy = !string.IsNullOrEmpty(source.ProxyPath) && System.IO.File.Exists(source.ProxyPath) ? source.ProxyPath : null;
                        SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.ImageTextureService.Instance.Prefetch(proxy ?? source.OriginalPath);
                    }
                }
            }
        }
    }

    private bool AddLoading(string path)
    {
        lock (_warmLoading)
            return _warmLoading.Add(path);
    }

    private int _warmInFlight;
    private ModelData? _warmCurrent;   // the model being uploaded in slices (the one at the head of the work)

    /// <summary>Presenter thread, right after a frame was shown: posts ONE ~2 ms slice of the next prepared model (never waits, one slice in flight), so a big texture is spread over several frames.</summary>
    private void RunWarmUpload()
    {
        if (Volatile.Read(ref _warmInFlight) != 0)
            return;

        ModelData? model = _warmCurrent;
        if (model == null)
        {
            if (!_warmUploads.TryDequeue(out model))
                return;
            long now = Environment.TickCount64;
            if (_warmedAt.TryGetValue(model, out long at) && now - at < 300)
                return;   // a duplicate from the three look-ahead samples
            _warmedAt[model] = now;
            if (_warmedAt.Count > 256)
                _warmedAt.Clear();
            _warmCurrent = model;
        }

        if (Interlocked.CompareExchange(ref _warmInFlight, 1, 0) != 0)
            return;

        long posted = Stopwatch.GetTimestamp();
        ModelData target = model;
        _surface.PostWarmModelStep(target, budgetMs: 2.0, done =>
        {
            double ms = HitchLog.Ms(posted);
            if (ms > 12.0)
                HitchLog.Write("Warm-up slice", $"one upload slice took {ms:F1} ms from post to done (queue wait + 2 ms budget + a big part), complete: {done}");
            if (done)
                Interlocked.CompareExchange(ref _warmCurrent, null, target);
            Volatile.Write(ref _warmInFlight, 0);
        });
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
            hash.Add(rl.Phase); // a transition added, resized or switched to another look re-plans / redraws the frame
            hash.Add(rl.Clip.Effects?.ContentHash ?? 0);
            hash.Add(SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.SignatureOf(rl.Clip)); // a Link follows ANOTHER clip: an edit of that clip redraws this one
            hash.Add(rl.Clip.SharedTransform?.Id ?? 0);
            hash.Add((int?)rl.Clip.SharedTransform?.PivotMode ?? 0); // Median Point / Individual Origins changes how the group draws its members
            hash.Add(rl.Clip.SharedTransform?.Effects?.ContentHash ?? 0); // the group's movement is part of how this clip looks: an edit of it (Effect Controls, a drag, undo) redraws the frame
            hash.Add(rl.Clip.TemplateClipId ?? 0);
            if (ClipTemplates.Resolve(rl.Clip, frame) is { } tpl)
            {
                hash.Add(tpl.Id);
                hash.Add(tpl.Start);
                hash.Add(tpl.Duration);
                hash.Add(tpl.FxEnabled);
                hash.Add(tpl.Effects?.ContentHash ?? 0);
            }
            if (AutoMotionBlur.ClipUses(rl.Clip.Effects))
                hash.Add(ContentMotionCache.Instance.Version); // Auto Motion Blur: a frame planned before its movement was measured is drawn again when it has been
            hash.Add(TextTransitions.SignatureOf(rl.Clip)); // a text transition added, resized or switched to another preset redraws the frame
            if (rl.Parents != null)
            {
                foreach (ParentClip parent in rl.Parents)
                {
                    hash.Add(parent.Clip);
                    hash.Add(parent.Phase);
                    hash.Add(parent.Clip.Effects?.ContentHash ?? 0);
                    hash.Add(SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.SignatureOf(parent.Clip));
                }
            }
            if (rl.Adjustments != null)
            {
                foreach (NestedAdjustment adj in rl.Adjustments)
                {
                    hash.Add(adj.Clip);
                    hash.Add(adj.Frame);
                    hash.Add(adj.Clip.Effects?.ContentHash ?? 0);
                    hash.Add(SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.SignatureOf(adj.Clip));
                }
            }
            hash.Add(LayerSource.ProxyPathOf(rl.Asset), StringComparer.OrdinalIgnoreCase);
            if (SparkyEdit.DepthPanel.DepthView.Enabled)
                hash.Add(SparkyEdit.DepthPanel.DepthView.Version); // the depth view switched on, or more depth generated: the frame is another picture
            hash.Add(SparkyEdit.SlowMoPanel.SlowMoCache.Version); // AI Slow-Mo frames generated or cleared: the frame may switch to/from interpolated media
            if (rl.Asset is SparkyEdit.AssetPanel.ModelAsset model)
            {
                hash.Add(model.TextureFilter); // changing a model's texture filtering must re-plan the frames
            }
            if (rl.Asset is SparkyEdit.AssetPanel.TextAsset text)
                hash.Add(text.RenderKey); // an edited text is another picture
            if (rl.Asset is SparkyEdit.AssetPanel.ImageAsset { ParticleJson: not null } particles)
                hash.Add(particles.ParticleJson); // an edited particle emitter is another picture
            hash.Add(SparkyEdit.PlaybackPipeline.SceneComposition.SceneBuilder.PbrMaterialSignature(rl.Clip));
        }
        return hash.ToHashCode();
    }

    // ------------------------------------------------------------------ presenter thread

    private void PresentLoop()
    {
        bool isWindows = OperatingSystem.IsWindows();
        uint mmcssIndex = 0;
        IntPtr mmcss = IntPtr.Zero;
        IntPtr timer = IntPtr.Zero;
        IntPtr[] both = [];
        IntPtr[] arrivedOnly = [];

        if (isWindows)
        {
            try
            {
                mmcss = AvSetMmThreadCharacteristicsW("Playback", ref mmcssIndex);
            }
            catch
            {
                // no MMCSS: the thread priority alone has to do
            }

            // High resolution timer (Windows 10 1803+); without it the loop falls back to short waits and spinning
            try
            {
                timer = CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
            }
            catch
            {
                timer = IntPtr.Zero;
            }

            IntPtr arrived = _arrived.SafeWaitHandle.DangerousGetHandle();
            both = [timer, arrived];
            arrivedOnly = [arrived];
        }

        List<RenderItem> items = new(8);
        PlaybackManager playback = PlaybackManager.Instance;
        double lastInfoMs = 0;

        try
        {
            while (_running)
            {
                if (!playback.TryGetClockFrame(out double clock))
                {
                    if (isWindows)
                        WaitForMultipleObjects(1, arrivedOnly, false, 4); // not playing (yet): idle
                    else
                        _arrived.WaitOne(4);
                    continue;
                }

                double fps = Math.Max(1.0, playback.ClockFps);
                int cur = (int)Math.Floor(clock + 1e-6);
                HitchLog.ClockSeconds = clock / fps;
                TryPresent(cur, clock, fps, items, ref lastInfoMs);
                RunWarmUpload();

                // Sleep until the next frame boundary, or until a picture arrives that can be shown now
                double untilNext = ((cur + 1) - clock) / fps;
                WaitFor(timer, both, arrivedOnly, untilNext);
            }
        }
        finally
        {
            if (isWindows)
            {
                if (timer != IntPtr.Zero)
                    CloseHandle(timer);
                if (mmcss != IntPtr.Zero)
                {
                    try { AvRevertMmThreadCharacteristics(mmcss); } catch { /* thread is ending */ }
                }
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
        {
            HitchLog.Write("Frame not drawn", $"frame {frame.Frame} (clock {cur}) was stale or the viewer was not ready, took {renderMs:F1} ms");
            return;
        }

        int behind = cur - frame.Frame;
        int skipped = _lastPresented == int.MinValue ? 0 : frame.Frame - _lastPresented - 1;
        if (renderMs > 20.0 || behind > 1 || skipped > 1)
            HitchLog.Write("Late frame", $"frame {frame.Frame}, clock at {cur} ({behind} behind), {skipped} frames skipped since the last shown, render job {renderMs:F1} ms, "
                + $"{frame.Scene.Layers.Count} layers [{string.Join(", ", frame.Sources.Select(s => s.AssetName))}], summary decode {summary.DecodeMs} ms, error {summary.FirstError ?? "none"}");

        Interlocked.Increment(ref _presented);
        SparkyEdit.Dev.Perf.PerfRecorder.Frame("TimelinePlayback", renderMs);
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
        if (!OperatingSystem.IsWindows())
        {
            _arrived.WaitOne(Math.Max(1, (int)(wait * 1000.0)));
            return;
        }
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
