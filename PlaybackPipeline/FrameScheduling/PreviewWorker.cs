namespace SparkyEdit.PlaybackPipeline.FrameScheduling;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Threading;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;
using SparkyEdit.ViewerPanel;

/// <summary>What the viewer wants on screen: every layer of one frame. <see cref="Sources"/>[i] belongs to <see cref="Scene"/>.Layers[i].</summary>
/// <param name="RetryFailed">Forget which files failed to open before this one (e.g. after the proxy files were rebuilt).</param>
/// <param name="Overlay">The on-screen controls to draw with this picture (null: leave the overlay as it is). The worker hands them to the renderer
/// itself, right before drawing, so the UI thread never has to wait for a frame that is being drawn just to move the box.</param>
public sealed record PreviewRequest(int Serial, int Frame, RenderScene Scene, IReadOnlyList<LayerSource> Sources, bool RetryFailed, IReadOnlyList<OverlayQuad>? Overlay = null);

/// <summary>What the worker put on screen (or why it could not), reported to the viewer for its info strip.</summary>
/// <param name="Layers">Layers in the scene.</param>
/// <param name="ShowMs">Decode + draw + present of the frame.</param>
/// <param name="HasSky">The frame has a Sky clip. A Sky paints the picture by itself with no layer to decode, so a frame of only a Sky is a drawn picture even though <see cref="DecodeSummary.Decoded"/> is 0.</param>
public sealed record PreviewOutcome(int Serial, int Frame, DecodeSummary Summary, int Layers, double ShowMs, bool HasSky = false);

/// <summary>
/// Decodes and draws on its own thread while the viewer is NOT playing (scrubbing, stepping, a paused edit), so a slow seek never freezes
/// the editor. The viewer hands in the picture it wants (<see cref="Request"/>): only the newest request counts, so while the user scrubs or a
/// seek is slow, frames are skipped instead of piling up. Each request is decoded on the GPU (<see cref="VideoDecoderService"/>) and drawn
/// straight from the decoder's textures (<see cref="VideoSurface.DecodeAndPresent"/>). Finished frames are announced through the callback
/// (on the worker thread).
/// While the playback engine plays, the worker is idle: the viewer calls <see cref="Cancel"/> first, which also waits for a frame in flight.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PreviewWorker : IDisposable
{
    private readonly object _gate = new();
    private readonly object _run = new();        // held for the whole of one decode + draw; Cancel() waits on it
    private readonly AutoResetEvent _signal = new(false);
    private readonly Thread _thread;
    private readonly VideoSurface _surface;
    private readonly Action<PreviewOutcome> _onShown;
    private readonly Action? _onStarted;         // worker thread, right before a frame is decoded: the viewer can have the NEXT request ready by the time this frame is done

    private PreviewRequest? _pending;
    private int _epoch;                          // bumped by Cancel(): a job that started before it must not draw
    private bool _disposed;

    public PreviewWorker(VideoSurface surface, Action<PreviewOutcome> onShown, Action? onStarted = null)
    {
        _surface = surface;
        _onShown = onShown;
        _onStarted = onStarted;
        _thread = new Thread(Run) { IsBackground = true, Name = "SparkyEdit preview decoder" };
        _thread.Start();
    }

    /// <summary>Asks for a picture. Replaces a request that was not started yet.</summary>
    public void Request(PreviewRequest request)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _pending = request;
        }
        _signal.Set();
    }

    /// <summary>
    /// Forgets the waiting request and waits for a frame that is being decoded right now. When this returns nothing more is drawn until the next
    /// <see cref="Request"/> (the viewer shows something else now, or the playback engine owns the screen).
    /// </summary>
    public void Cancel()
    {
        lock (_gate)
        {
            _pending = null;
            _epoch++;
        }
        lock (_run)
        {
            // The job that was running has finished (and, seeing the new epoch, did not draw)
        }
    }

    // Linux scrub cap: the monitor's refresh rate by default. SPARKYEDIT_SCRUB_MAX_FPS=n sets another cap, "0" / "off" / "none" removes it (the benchmark and
    // --autotest scrub do that to measure the raw draw rate), "monitor" is the default.
    private static readonly string? s_scrubCapEnv = OperatingSystem.IsLinux() ? Environment.GetEnvironmentVariable("SPARKYEDIT_SCRUB_MAX_FPS") : null;

    /// <summary>The scrub frame interval in ms, 0 = no cap.</summary>
    private double ScrubIntervalMs()
    {
        if (!OperatingSystem.IsLinux())
            return 0.0;
        if (!string.IsNullOrEmpty(s_scrubCapEnv) && !string.Equals(s_scrubCapEnv, "monitor", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(s_scrubCapEnv, "off", StringComparison.OrdinalIgnoreCase) || string.Equals(s_scrubCapEnv, "none", StringComparison.OrdinalIgnoreCase))
                return 0.0;
            if (int.TryParse(s_scrubCapEnv, out int fps))
                return fps > 0 ? 1000.0 / fps : 0.0;
        }
        double hz = _surface.RefreshRate;
        return hz > 1 ? 1000.0 / hz : 0.0;
    }

    /// <summary>Waits until <paramref name="intervalMs"/> has passed since <paramref name="sinceTicks"/>: sleeps most of it, then yields for the last stretch (Thread.Sleep alone is only ms-exact and would draw a little early).</summary>
    private static void WaitForInterval(long sinceTicks, double intervalMs)
    {
        double remainingMs = intervalMs - Stopwatch.GetElapsedTime(sinceTicks).TotalMilliseconds;
        if (remainingMs > 2.0)
            Thread.Sleep((int)(remainingMs - 1.0));
        while (intervalMs - Stopwatch.GetElapsedTime(sinceTicks).TotalMilliseconds > 0.0)
            Thread.Yield();
    }

    private void Run()
    {
        List<RenderItem> items = new(8);
        TextRasterizer.AllowStaleOnThisThread = true; // scrubbing / editing: a text look that needs new glyph pictures is built in the background, the frame never waits for it
        long lastDrawnTicks = 0;
        long lastStartTicks = 0;   // start of the last drawn frame: the scrub cap counts from here, so the cap is the frame rate (not decode time + interval)

        while (true)
        {
            long devIdle = SparkyEdit.Dev.DevProbe.Begin();
            _signal.WaitOne();
            SparkyEdit.Dev.DevProbe.End("viewer.scrub-gap.0 slept until a request came (queue was empty)", devIdle); // dev benchmark only

            while (true)
            {
                // The previous frame was presented on the renderer's presenter thread (asyncPresent below). Wait for that Present HERE, before the render lock is asked for: the wait for the
                // display then happens with the lock free, and the request taken just after is the newest one.
                long devWait = SparkyEdit.Dev.DevProbe.Begin();
                _surface.WaitPresentIdle();
                SparkyEdit.Dev.DevProbe.End("viewer.scrub-gap.1 WaitPresentIdle", devWait); // dev benchmark only

                double minIntervalMs = ScrubIntervalMs();
                if (minIntervalMs > 0.0 && lastStartTicks != 0)
                    WaitForInterval(lastStartTicks, minIntervalMs);

                PreviewRequest? request;
                int epoch;
                lock (_gate)
                {
                    if (_disposed)
                        return;
                    request = _pending;
                    _pending = null;
                    epoch = _epoch;
                }

                if (request == null)
                    break;

                PreviewOutcome? outcome = null;
                lock (_run)
                {
                    if (epoch == Volatile.Read(ref _epoch))
                    {
                        if (request.RetryFailed)
                            VideoDecoderService.Instance.ForgetFailures();

                        try
                        {
                            _onStarted?.Invoke(); // cheap and non-blocking (the viewer only posts a message): the next picture is planned on the UI thread while this one is decoded
                        }
                        catch
                        {
                            // the viewer is gone
                        }

                        long start = Stopwatch.GetTimestamp();
                        if (lastDrawnTicks != 0)
                            SparkyEdit.Dev.DevProbe.End("viewer.scrub-gap (worker idle between two frames)", lastDrawnTicks); // dev benchmark only
                        long devProbe = SparkyEdit.Dev.DevProbe.Begin(); // dev benchmark only (a volatile read otherwise): counts the frames the viewer really draws while scrubbing
                        bool drawn = _surface.DecodeAndPresent(request.Scene, request.Sources, items, () => epoch == Volatile.Read(ref _epoch), out DecodeSummary summary, request.Overlay, asyncPresent: true);
                        double showMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;

                        // Not drawn: the surface went away / failed (the viewer asks again when its state changes) or a Cancel came in meanwhile
                        if (drawn)
                        {
                            SparkyEdit.Dev.DevProbe.End("viewer.scrub-frame (decode + draw + submit)", devProbe);
                            lastDrawnTicks = Stopwatch.GetTimestamp();
                            lastStartTicks = start;
                            outcome = new PreviewOutcome(request.Serial, request.Frame, summary, request.Scene.Layers.Count, showMs, request.Scene.Environment.Sky != null);
                        }
                    }
                }

                if (outcome != null)
                {
                    long devShown = SparkyEdit.Dev.DevProbe.Begin();
                    try
                    {
                        _onShown(outcome);
                    }
                    catch
                    {
                        // the viewer is gone
                    }
                    SparkyEdit.Dev.DevProbe.End("viewer.scrub-gap.2 onShown callback", devShown);
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _pending = null;
            _epoch++;
        }
        _signal.Set();
        _thread.Join(3000);
    }
}
