namespace SparkyEdit.SceneViewerPanel;

using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.ViewerPanel;
using System;
using System.Collections.Generic;
using System.Threading;

/// <summary>
/// The hand-off between the UI thread (which works out the scene, the lines and the HUD) and the render thread (which owns the GPU and draws). The UI thread never waits for
/// a frame: it posts a <see cref="SceneFramePacket"/> and goes on. At most ONE packet waits for the render thread; a newer one is merged into it, so a slow moment of the GPU
/// (a long decode of the camera viewer, a Present that waits for the display) costs older frames, never the newest camera, and never a rebuilt scene.
/// </summary>
public sealed partial class SceneViewerPanelControl
{
    private readonly object _slotLock = new();
    private SceneFramePacket? _pendingFrame;     // under _slotLock: the packet that waits for the render thread
    private bool _frameJobQueued;                // under _slotLock: a render thread job to draw it is queued
    private SceneFrameResult _frameResult;       // under _slotLock: what the render thread measured for the last frame
    private long _resultSeen;                    // UI thread: the serial of the last result taken over
    private long _frameSerial;                   // render thread
    private int _resync;                         // set (any thread) when a packet was dropped because there was no renderer: the next frame sends everything again
    private volatile bool _timelineDirty;        // the timeline changed (an edit, a selection): the next frame resolves the scene again

    private void OnTimelineChanged(StateChange change) => _timelineDirty = true;

    /// <summary>UI thread: queues <paramref name="packet"/> for the render thread (merged into the one that is still waiting, if any).</summary>
    private void PostFrame(SceneFramePacket packet)
    {
        bool post;
        lock (_slotLock)
        {
            if (_pendingFrame != null)
                packet.MergeFrom(_pendingFrame);
            _pendingFrame = packet;
            post = !_frameJobQueued;
            _frameJobQueued = true;
        }
        if (post)
            _surface.PostToRenderer(DrawPendingFrame, OnFrameSkipped);
    }

    /// <summary>Render thread: there is no renderer (yet / any more): the waiting packet cannot be drawn, so the next frame must carry everything again.</summary>
    private void OnFrameSkipped()
    {
        lock (_slotLock)
        {
            _pendingFrame?.ReturnGeometry();
            _pendingFrame = null;
            _frameJobQueued = false;
        }
        Volatile.Write(ref _resync, 1);
        _frameDone.Set();
    }

    /// <summary>Render thread: draws the newest packet.</summary>
    private void DrawPendingFrame(DiligentRenderer r)
    {
        SceneFramePacket? p;
        lock (_slotLock)
        {
            p = _pendingFrame;
            _pendingFrame = null;
            _frameJobQueued = false;
        }
        if (p == null)
            return;

        r.SetViewDrawWhilePresenting(p.Uncapped); // uncapped: keep drawing while the last Present runs (only the blit + Present are skipped)
        if (!p.Uncapped && r.PresentBusy())
        {
            // The last Present is still running on the renderer's presenter thread: give it a moment (an event wait, no polling), then draw the NEWEST packet
            r.WaitPresentIdle(4);
            if (r.PresentBusy())
            {
                RequeueFrame(p);
                return;
            }
        }

        if (LockProbe.On)
        {
            r.TakeAsyncPresentStats(out double pSum, out double pMax, out int pCount);
            LockProbe.Presenter(pSum, pMax, pCount);
        }

        double inside = _clock.Elapsed.TotalSeconds;
        r.SetViewCamera(p.ViewProj, p.Eye, p.ClearColor);
        r.SetCullDistance(p.CullDistance);
        // ALWAYS Present(0), also with "Cap frame rate" on: the display callback (OnAnimationFrame) and the fly pacer already run this viewer at the refresh rate,
        // and a vsync'd Present would hold the render thread (and so the camera viewer) for a whole refresh.
        r.SetViewPresentInterval(0);
        if (p.UploadGeo)
        {
            r.SetViewGeometry(0, p.Geo0!, p.Geo0Count);
            r.SetViewGeometry(1, p.Geo1!, p.Geo1Count);
            p.ReturnGeometry();
        }
        p.Toolbar.Apply(r, HudToolbar);
        p.More.Apply(r, HudMore);
        p.Snap.Apply(r, HudSnap);
        p.Stats.Apply(r, HudStats);
        p.Tip.Apply(r, HudTip); // last: the tooltip is drawn over the other pictures

        if (p.Full)
            r.RenderWorld(p.Items!, p.Environment);
        else
            r.Redraw(); // same pictures, another camera / other lines: the renderer draws its queue again

        double drawn = _clock.Elapsed.TotalSeconds;
        DiligentRenderer.FrameStats native = r.TryGetFrameStats(out DiligentRenderer.FrameStats got) ? got : default;
        SceneFrameResult result = new()
        {
            Serial = ++_frameSerial,
            DrawSeconds = drawn - inside,
            DrawnAt = drawn,
            Native = native,
            HasNative = native.TotalMs > 0 || native.Draws > 0,
            CountForStats = p.CountForStats,
        };
        lock (_slotLock)
            _frameResult = result;
        if (LockProbe.On)
            LockProbe.Scene(0, result.DrawSeconds * 1000.0, result.HasNative ? native.PresentMs : 0);
        _frameDone.Set(); // the uncapped fly loop may build the next frame now
    }

    // Render thread: the packet could not be drawn yet (Present still busy): it waits again, merged under a newer one when there is one
    private void RequeueFrame(SceneFramePacket p)
    {
        bool post;
        lock (_slotLock)
        {
            if (_pendingFrame != null)
                _pendingFrame.MergeFrom(p);
            else
                _pendingFrame = p;
            post = !_frameJobQueued;
            _frameJobQueued = true;
        }
        if (post)
            _surface.PostToRenderer(DrawPendingFrame, OnFrameSkipped);
    }

    /// <summary>UI thread, start of a frame: takes over what the render thread measured for the last frame it drew, and resends everything when a frame was dropped.</summary>
    private void ConsumeFrameResult()
    {
        if (Interlocked.Exchange(ref _resync, 0) != 0)
            OnSurfaceStateChanged();

        SceneFrameResult result;
        lock (_slotLock)
            result = _frameResult;
        if (result.Serial == _resultSeen)
            return;
        _resultSeen = result.Serial;

        _statRender = result.DrawSeconds;
        _navNative = result.Native;
        _navHasNative = result.HasNative;
        _holdEma = _holdEma <= 0 ? _statRender : _holdEma * 0.7 + _statRender * 0.3;
        if (result.CountForStats)
            StatsRecordDraw(result.DrawnAt, result.Native, result.HasNative); // (a draw that only refreshed the counters themselves is not counted, or they would keep each other going)
    }
}
