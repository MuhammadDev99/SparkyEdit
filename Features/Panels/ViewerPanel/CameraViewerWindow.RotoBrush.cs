namespace SparkyEdit.ViewerPanel;

using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;
using BrushStroke = SparkyEdit.RotoPanel.BrushStroke;
using EffectMask = SparkyEdit.EffectsPanel.EffectMask;
using FrameRgb = SparkyEdit.RotoPanel.FrameRgb;
using RotoSession = SparkyEdit.RotoPanel.RotoSession;
using SmartBrushResult = SparkyEdit.RotoPanel.SmartBrushResult;
using SmartBrushSolver = SparkyEdit.RotoPanel.SmartBrushSolver;

/// <summary>
/// The Smart Brush's modifiers and its eraser while the Rotoscoping panel is open: Ctrl flips the brush (Foreground becomes Background and back), Ctrl + wheel changes the brush size,
/// and the Eraser removes the brush strokes it is dragged over (the outline is solved again from the strokes that are left, ONE undo step that also brings the strokes back).
/// </summary>
public sealed partial class CameraViewerWindow
{
    [DllImport("user32.dll")]
    private static extern short GetKeyState(int virtualKey);

    private bool _rotoBrushEraser; // the drag in progress is an eraser drag

    private static bool CtrlHeld() => (GetKeyState(0x11 /* VK_CONTROL */) & 0x8000) != 0;
    private static bool AltHeld() => (GetKeyState(0x12 /* VK_MENU */) & 0x8000) != 0;

    /// <summary>Foreground (green) or Background (red) for a brush that is used with these modifiers: Alt = background, Ctrl = the other one than the panel says.</summary>
    private static bool BrushIsForeground(bool ctrl, bool alt)
        => !alt && (RotoSession.Instance.BrushAdd != ctrl);

    /// <summary>The colour of the brush circle while the mouse hovers: follows Ctrl / Alt held right now.</summary>
    private bool HoverBrushForeground() => BrushIsForeground(CtrlHeld(), AltHeld());

    /// <summary>Ctrl + wheel over the picture: the brush gets bigger / smaller (a bit more per notch the bigger it is). True when the wheel was used for that.</summary>
    private bool TryBrushWheel(float notches, SparkyEdit.ViewerPanel.SurfacePointer pointer)
    {
        if (!RotoBrushActive || !pointer.Ctrl || notches == 0f)
            return false;
        RotoSession session = RotoSession.Instance;
        float size = session.BrushSizePx;
        float next = size * MathF.Pow(1.12f, notches);
        if (MathF.Abs(next - size) < 1f)
            next = size + (notches > 0f ? 1f : -1f);
        session.BrushSizePx = next; // clamped by the session; the overlay circle follows
        _overlayFingerprint = 0;
        return true;
    }

    private static Vector2[]? ReadMaskContour(Clip clip, EffectRef fx, int localFrame)
    {
        if (clip.Effects == null)
            return null;
        int mode = (int)Math.Round(ClipEffects.Get(clip.Effects, fx, EffectMask.ModeKey, localFrame).X);
        if (mode != EffectMask.ModeCustom)
            return null;
        int count = Math.Clamp((int)Math.Round(ClipEffects.Get(clip.Effects, fx, EffectMask.CountKey, localFrame).X), 3, SparkyEdit.RotoPanel.RotoMask.MaxPoints);
        var pts = new Vector2[count];
        for (int i = 0; i < count; i++)
        {
            ParamValue p = ClipEffects.Get(clip.Effects, fx, EffectMask.PointKey(i), localFrame);
            pts[i] = new Vector2((float)p.X, (float)p.Y);
        }
        return pts;
    }

    /// <summary>
    /// The Eraser: removes every brush stroke of this frame that the dragged path touches. The outline is solved again from the strokes that are left; when none is left it goes back to
    /// the outline the frame had before the first stroke. One undo step (the strokes come back with it).
    /// </summary>
    private async void EraseStrokesAsync(MaskTarget target, List<Vector2> path)
    {
        System.Threading.Interlocked.Increment(ref _rotoSolveBusy);
        RotoSession.Instance.BeginBusy("Processing...");
        try
        {
            await EraseStrokesCoreAsync(target, path);
        }
        finally
        {
            RotoSession.Instance.EndBusy();
            System.Threading.Interlocked.Decrement(ref _rotoSolveBusy);
        }
    }

    private async System.Threading.Tasks.Task EraseStrokesCoreAsync(MaskTarget target, List<Vector2> path)
    {
        Clip clip = target.Clip;
        int localFrame = target.LocalFrame;
        RotoSession session = RotoSession.Instance;
        List<BrushStroke> current = session.GetStrokes(clip.Id, localFrame);
        SparkyLogger.Log($"Eraser dragged: frame {localFrame}, strokes on this frame={current.Count}, path points={path.Count}", "Eraser", "Roto");
        if (current.Count == 0 || path.Count == 0)
        {
            SparkyLogger.Log("Eraser: nothing done - this frame has no brush strokes stored (its outline comes from a Rotoscope run or the mask; use Clear Strokes + Matte)", "Eraser", "Roto");
            return;
        }

        float radius = BrushRadiusUv(target);
        float aspect = target.Aspect > 0.0001f ? target.Aspect : 1f;
        var kept = new List<BrushStroke>(current.Count);
        int removed = 0;
        foreach (BrushStroke stroke in current)
        {
            float reach = radius + (stroke.RadiusUv * 0.5f);
            bool hit = false;
            foreach (Vector2 s in stroke.Uvs)
            {
                foreach (Vector2 p in path)
                {
                    float dx = (s.X - p.X) * aspect, dy = s.Y - p.Y;
                    if ((dx * dx) + (dy * dy) <= reach * reach)
                    {
                        hit = true;
                        break;
                    }
                }
                if (hit)
                    break;
            }
            if (hit)
                removed++;
            else
                kept.Add(stroke);
        }
        if (removed == 0)
        {
            SparkyLogger.Log("Eraser: the drag touched no stroke", "Eraser", "Roto");
            return;
        }
        SparkyLogger.Log($"Eraser: removed {removed} stroke(s), {kept.Count} left", "Eraser", "Roto");

        session.RecordStrokeState(clip, localFrame);
        session.ReplaceStrokes(clip.Id, localFrame, kept);
        _overlayFingerprint = 0;
        _hasSignature = false;
        PumpDrag();

        EffectRef? existing = session.ResolveActiveMask(clip)?.Ref;
        bool animated = existing != null && ClipEffects.IsAnimated(clip.Effects, existing.Value, EffectMask.PointKey(0));

        if (kept.Count == 0)
        {
            // nothing left to build an outline from: the matte of this frame is gone, as with Clear Strokes
            SparkyLogger.Log($"Eraser: no strokes left, paused={session.IsPaused} -> " + (session.IsPaused ? "back to the held outline" : "clearing the matte of the frame"), "Eraser", "Roto");
            if (session.IsPaused)
            {
                session.SetLastResult(clip.Id, localFrame, null);
                if (session.GetBaseContour(clip.Id, localFrame) is { } baseContour && existing != null)
                    session.CommitContour(clip, existing, baseContour, localFrame, animated, "Erase Brush Strokes");
                else
                    session.RecordStrokeState(clip, localFrame);
            }
            else
                session.ClearFrameMatte(clip, localFrame);
            _overlayFingerprint = 0;
            _hasSignature = false;
            return;
        }

        FrameRgb? frameRgb = await EnsureBrushFrameAsync(clip, localFrame);
        if (frameRgb == null)
            return;
        int serial = ++_rotoSolveSerial;
        BrushStroke[] strokes = [.. kept];
        bool heldFresh = session.IsPaused && session.GetBaseContour(clip.Id, localFrame) is { Length: 3 } && session.WasClearedWhilePaused(clip.Id, localFrame);
        float[]? heldPrior = HeldFramePriorForErase(clip, localFrame, frameRgb.Width, frameRgb.Height);
        FrameRgb? fineFrame = heldPrior != null ? await EnsureFineFrameAsync(clip, localFrame) : null;
        int coarseW = frameRgb.Width, coarseH = frameRgb.Height;
        SmartBrushResult? result = await System.Threading.Tasks.Task.Run(() =>
        {
            if (heldPrior == null)
                return SmartBrushSolver.Solve(frameRgb, strokes, null);
            // paused Track: start again from the outline the tracker found and play the strokes that are left back one by one, each as its own edit
            float[]? current = heldFresh ? null : heldPrior; // a cleared frame starts again from nothing: its first stroke is a new selection
            SmartBrushResult? last = null;
            foreach (BrushStroke kept1 in strokes)
            {
                SmartBrushResult? step = current == null
                    ? SmartBrushSolver.Solve(frameRgb, [kept1], null)
                    : (fineFrame != null
                        ? SmartBrushSolver.RefineFine(fineFrame, [kept1], current, coarseW, coarseH) ?? SmartBrushSolver.Refine(frameRgb, [kept1], current)
                        : SmartBrushSolver.Refine(frameRgb, [kept1], current));
                if (step == null)
                    continue;
                last = step;
                current = step.AlphaMask;
            }
            return last;
        });
        if (result == null || serial != _rotoSolveSerial)
            return;

        session.SetLastResult(clip.Id, localFrame, result);
        existing = session.ResolveActiveMask(clip)?.Ref;
        animated = existing != null && ClipEffects.IsAnimated(clip.Effects, existing.Value, EffectMask.PointKey(0));
        session.CommitContour(clip, existing, result.Contour, localFrame, animated, "Erase Brush Strokes");
    }

    /// <summary>While a Track is paused: the outline the tracker had found before the first stroke (what erasing strokes goes back to), on the working grid.</summary>
    private static float[]? HeldFramePriorForErase(Clip clip, int localFrame, int gw, int gh)
    {
        RotoSession session = RotoSession.Instance;
        if (!session.IsPaused)
            return null;
        return session.GetBaseContour(clip.Id, localFrame) is { Length: >= 3 } contour ? RasterizeContourToGrid(contour, gw, gh) : null;
    }

    /// <summary>The working-grid picture of this clip frame (cached), captured off screen when it is not cached yet.</summary>
    private async System.Threading.Tasks.Task<FrameRgb?> EnsureBrushFrameAsync(Clip clip, int localFrame)
    {
        FrameRgb? frameRgb = TryGetOrCaptureBrushFrame(clip, localFrame);
        if (frameRgb != null || _surface is not { } surface || TimelineContext.Instance.ActiveTimeline is not { } timeline)
            return frameRgb;

        var (scene, sources, srcW, srcH, uvToCanvas) = BuildUnmaskedClipScene(timeline, clip, localFrame);
        frameRgb = await System.Threading.Tasks.Task.Run(() =>
        {
            byte[]? buf = null;
            var items = new List<RenderItem>(sources.Count);
            surface.RenderAndRead(scene, sources, items, drawWhileLoading: true, ref buf, out int w, out int h, out _, out _, restoreShownPicture: true);
            return (buf != null && w > 0 && h > 0) ? FrameRgb.FromCanvas(buf, w, h, srcW, srcH, uvToCanvas) : null;
        });
        if (frameRgb != null)
            RotoSession.Instance.SetCachedFrame(clip.Id, localFrame, frameRgb);
        return frameRgb;
    }
}
