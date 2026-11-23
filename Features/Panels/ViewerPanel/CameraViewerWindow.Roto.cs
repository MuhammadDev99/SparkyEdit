namespace SparkyEdit.ViewerPanel;

using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Numerics;
using BrushStroke = SparkyEdit.RotoPanel.BrushStroke;
using FrameRgb = SparkyEdit.RotoPanel.FrameRgb;
using RotoFlow = SparkyEdit.RotoPanel.RotoFlow;
using RotoSession = SparkyEdit.RotoPanel.RotoSession;
using RotoTrackResult = SparkyEdit.RotoPanel.RotoTrackResult;
using SmartBrushResult = SparkyEdit.RotoPanel.SmartBrushResult;
using SmartBrushSolver = SparkyEdit.RotoPanel.SmartBrushSolver;

/// <summary>
/// The Track run of the Rotoscoping panel: follows the outline of the active roto mask through the chosen frames (the same Range choices as the Track panel), forwards and backwards from the
/// playhead, and keeps the outlines as a <see cref="RotoTrackResult"/> keyed by moment of the VIDEO FILE (not by clip frame), so the result can be saved as a roto effect that fits every clip of that video.
/// The clip itself is not touched while the run is going (apart from a correction the user paints while the run is paused); when the run finishes, the outlines it followed are written into the clip's own mask keys (see <see cref="ApplyRedoToClip"/>), so they are saved with the project.
/// A run can be paused (it stops after the frame it is on; brush strokes can then be painted on that frame and the tracking behavior changed, and Resume carries on from there)
/// and cancelled (everything the run found is thrown away).
/// </summary>
public sealed partial class CameraViewerWindow
{
    /// <summary>
    /// Follows the active roto mask of <paramref name="clip"/> from clip frame <paramref name="keyLocalFrame"/> through the range the Rotoscoping panel has chosen.
    /// With <paramref name="redoInOut"/> ("Redo In to Out") the range is the timeline's In / Out points, the key frame must lie inside it, and the outlines found are written
    /// straight into the clip's own mask for those frames (one undo step). It never starts a new result: the tracked result is only brought up to date when there already is one.
    /// A normal run writes its outlines into the clip's mask the same way when it finishes.
    /// </summary>
    public async System.Threading.Tasks.Task TrackRotoAsync(Clip clip, int keyLocalFrame, bool redoInOut = false)
    {
        var surface = _surface;
        Timeline? timeline = TimelineContext.Instance.ActiveTimeline;
        RotoSession session = RotoSession.Instance;
        if (surface == null || timeline == null || session.IsPropagating)
            return;
        if (session.ResolveActiveMask(clip)?.Ref is not { } fx || clip.Asset is not SparkyEdit.AssetPanel.VideoAsset video)
        {
            session.EndPropagation("Rotoscoping works on a video clip with a rotoscope mask.");
            return;
        }

        session.NoteTrackedMask(clip.Id, fx);

        double fps = timeline.FrameRate.ToFps();
        if (fps <= 0.0)
            fps = 30.0;
        TimeSpan duration = video.Metadata?.Duration ?? TimeSpan.Zero;
        double maxSeconds = duration > TimeSpan.Zero ? Math.Max(0.0, duration.TotalSeconds - 0.001) : double.MaxValue;
        int count = Math.Max(1, clip.Duration);
        keyLocalFrame = Math.Clamp(keyLocalFrame, 0, count - 1);

        // grid frame n = the moment n / fps seconds of the video file
        int GridOf(int local) => (int)Math.Round(ClipResolver.SourceSecondsAt(clip, clip.Start + local, fps, duration) * fps);
        int keyG = GridOf(keyLocalFrame);

        // ---- which frames
        int firstLocal = 0, lastLocal = count - 1;
        int gFirst, gLast;
        var range = redoInOut ? SparkyEdit.Tracking.TrackRange.WorkArea : session.Range;
        switch (range)
        {
            case SparkyEdit.Tracking.TrackRange.FullVideo when duration > TimeSpan.Zero:
                gFirst = 0;
                gLast = Math.Max(0, (int)Math.Floor(duration.TotalSeconds * fps) - 1);
                break;
            default:
                if (range == SparkyEdit.Tracking.TrackRange.WorkArea)
                {
                    if (timeline.WorkAreaIn is not { } workIn || timeline.WorkAreaOut is not { } workOut || workOut <= workIn)
                    {
                        session.EndPropagation("Set In and Out points on the timeline first.");
                        return;
                    }
                    firstLocal = Math.Max(0, workIn - clip.Start);
                    lastLocal = Math.Min(count - 1, workOut - 1 - clip.Start);
                    if (lastLocal < firstLocal)
                    {
                        session.EndPropagation("The In / Out range does not cover this clip.");
                        return;
                    }
                }
                else if (range == SparkyEdit.Tracking.TrackRange.Around)
                {
                    firstLocal = Math.Max(0, keyLocalFrame - (int)Math.Round(Math.Max(0.0, session.BeforeSeconds) * fps));
                    lastLocal = Math.Min(count - 1, keyLocalFrame + (int)Math.Round(Math.Max(0.0, session.AfterSeconds) * fps));
                }
                int ga = GridOf(firstLocal), gb = GridOf(lastLocal);
                gFirst = Math.Min(ga, gb);
                gLast = Math.Max(ga, gb);
                break;
        }
        if (redoInOut && (keyLocalFrame < firstLocal || keyLocalFrame > lastLocal))
        {
            session.EndPropagation("Put the playhead on the frame you corrected, between the In and Out points, then Redo.");
            return;
        }
        gFirst = Math.Min(gFirst, keyG);
        gLast = Math.Max(gLast, keyG);

        RotoFlow.Active = session.Tuning;
        int maxLost = session.Tuning.MaxLost;
        System.Threading.CancellationToken ct = session.BeginPropagation("Preparing...");
        var contours = new Dictionary<int, Vector2[]>();
        string? failure = null;
        bool cancelled = false;
        int srcW = video.Metadata is { Width: > 0 } m1 ? m1.Width : timeline.Width;
        int srcH = video.Metadata is { Height: > 0 } m2 ? m2.Height : timeline.Height;

        // the viewer follows the run: the playhead goes to the frame being followed and the outline found for it shows (the playhead returns to the key frame at the end)
        var localOfGrid = new Dictionary<int, int>();
        for (int lf = 0; lf < count; lf++)
            localOfGrid.TryAdd(GridOf(lf), lf);
        long lastShown = 0;
        bool TryLocalOfGrid(int g, out int lf)
        {
            for (int d = 0; d <= 2; d++)
            {
                if (localOfGrid.TryGetValue(g + d, out lf) || (d > 0 && localOfGrid.TryGetValue(g - d, out lf)))
                    return true;
            }
            lf = 0;
            return false;
        }
        void ShowTracked(int g, bool force = false)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!force && lastShown != 0 && (now - lastShown) * 1000.0 / System.Diagnostics.Stopwatch.Frequency < 80.0)
                return;
            if (TryLocalOfGrid(g, out int shownLocal))
            {
                lastShown = now;
                TimelineEditor.Timeline.SetPlayhead(clip.Start + shownLocal);
            }
        }
        session.BeginLivePreview(fps);

        // The outline the follower had found on the frame a pause stopped at, put into the session as that frame's result so a brush stroke painted there builds on it.
        // Remembered with what was there before, so it can be put back when the run ends (it belongs to the run, not to the frame).
        var seeded = new List<(int Local, SmartBrushResult? Before, SmartBrushResult Seeded)>();

        try
        {
            // ---- the AI is loaded first (the first run of a session starts it, which takes a while) so the panel can say so
            if (!SparkyEdit.RotoPanel.SamMtClient.IsWorkerRunning)
            {
                session.UpdatePropagation(0, "Loading the AI model (the first run of a session takes a while)...");
                await System.Threading.Tasks.Task.Run(SparkyEdit.RotoPanel.SamMtClient.WarmUp, ct);
                ct.ThrowIfCancellationRequested();
            }
            session.UpdatePropagation(0, "Preparing the first frame...");

            // ---- the key frame: the picture and the outline to follow
            FrameRgb? keyRgb = TryGetOrCaptureBrushFrame(clip, keyLocalFrame);
            if (keyRgb == null)
            {
                keyRgb = await CaptureUnmaskedFrameAsync(surface, timeline, clip, keyLocalFrame, ct);
                if (keyRgb != null)
                    RotoSession.Instance.SetCachedFrame(clip.Id, keyLocalFrame, keyRgb);
            }
            if (keyRgb == null)
                return;

            SmartBrushResult? keyResult = session.GetLastResult(clip.Id, keyLocalFrame);
            if (keyResult == null)
            {
                List<BrushStroke> strokes = session.GetStrokes(clip.Id, keyLocalFrame);
                if (strokes.Count > 0)
                    keyResult = SmartBrushSolver.Solve(keyRgb, strokes);
            }
            if (keyResult == null)
            {
                // a hand drawn outline without brush strokes: its filled shape is the start
                float[] polyMask = RasterizeCurrentRotoToGrid(clip, fx, keyLocalFrame, keyRgb.Width, keyRgb.Height);
                keyResult = SmartBrushSolver.Solve(keyRgb, [], polyMask);
            }
            if (keyResult == null)
            {
                failure = "Draw the outline on this frame first (paint over the subject).";
                return;
            }

            FrameRgb startRgb = keyRgb;
            SmartBrushResult startResult = keyResult;

            contours[keyG] = keyResult.Contour;
            session.PublishLive(keyG, keyResult.Contour);
            int total = Math.Max(1, (gLast - keyG) + (keyG - gFirst));
            int done = 0;

            async System.Threading.Tasks.Task Chain(int step, int stopG)
            {
                if (stopG == keyG)
                    return;

                using var chainCts = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(ct);
                System.Threading.CancellationToken chainCt = chainCts.Token;
                System.Threading.Tasks.Task<FrameRgb?> Capture(int g) =>
                    CaptureUnmaskedFrameAsync(surface, timeline, clip, keyLocalFrame, chainCt, Math.Clamp(g / fps, 0.0, maxSeconds));

                FrameRgb prevRgb = startRgb;
                SmartBrushResult prevResult = startResult;
                int prevG = keyG;                       // the grid frame prevResult is the outline of
                float[] fgHist = startResult.FgHist;    // the colour models this direction follows: the key frame's, or those of a correction painted while paused
                float[] bgHist = startResult.BgHist;
                int lost = 0;
                System.Threading.Tasks.Task<FrameRgb?>? pending = Capture(keyG + step);
                try
                {
                    for (int g = keyG + step; step > 0 ? g <= stopG : g >= stopG; g += step)
                    {
                        ct.ThrowIfCancellationRequested();

                        if (session.IsPauseRequested)
                        {
                            // ---- paused: held on the outline of prevG until Resume (Cancel ends the run: the await below then throws)
                            System.Threading.Tasks.Task held = session.EnterPause(ct);
                            bool onClip = TryLocalOfGrid(prevG, out int heldLocal);
                            if (onClip)
                            {
                                // the playhead goes to the frame the run stopped at
                                ShowTracked(prevG, force: true);
                                SmartBrushResult? previousLast = session.GetLastResult(clip.Id, heldLocal);
                                if (!ReferenceEquals(previousLast, prevResult))
                                {
                                    session.SetLastResult(clip.Id, heldLocal, prevResult);
                                    seeded.Add((heldLocal, previousLast, prevResult));
                                }
                            }
                            session.UpdatePropagation((double)done / total, onClip
                                ? $"Paused at frame {done} / {total}. Paint a correction on this frame or change the rotoscoping behavior, then Resume."
                                : $"Paused at frame {done} / {total}. This frame is outside the clip: change the rotoscoping behavior if you like, then Resume.");
                            await held;

                            // ---- resumed: whatever was changed meanwhile counts from here on
                            RotoFlow.Active = session.Tuning;
                            maxLost = session.Tuning.MaxLost;
                            while (System.Threading.Volatile.Read(ref _rotoSolveBusy) > 0)
                                await System.Threading.Tasks.Task.Delay(25, ct); // a brush stroke is still being worked out
                            if (onClip
                                && session.GetLastResult(clip.Id, heldLocal) is { } corrected
                                && !ReferenceEquals(corrected, prevResult)
                                && session.GetStrokes(clip.Id, heldLocal).Count > 0)
                            {
                                // A correction was painted on the held frame: the outline goes on from IT. It needs a picture object of its own: the SAM follower recognises the frame it saw last
                                // by reference and would otherwise keep following the old outline.
                                FrameRgb? correctedRgb = session.GetCachedFrame(clip.Id, heldLocal);
                                if (correctedRgb == null || ReferenceEquals(correctedRgb, prevRgb))
                                    correctedRgb = await Capture(prevG);
                                if (correctedRgb != null)
                                {
                                    prevRgb = correctedRgb;
                                    prevResult = corrected;
                                    SparkyEdit.RotoPanel.SamMtClient.ForgetFollower(); // the follower goes on from the corrected outline, not from the one it remembers
                                    if (corrected.FgHist.Length > 0 && corrected.BgHist.Length > 0)
                                    {
                                        fgHist = corrected.FgHist;
                                        bgHist = corrected.BgHist;
                                    }
                                    contours[prevG] = corrected.Contour;
                                    session.PublishLive(prevG, corrected.Contour);
                                    if (prevG == keyG)
                                    {
                                        // the key frame itself was corrected: the other direction starts from the correction too
                                        startRgb = correctedRgb;
                                        startResult = corrected;
                                    }
                                }
                            }
                        }

                        done++;
                        session.UpdatePropagation((double)done / total, $"Rotoscoping frame {done} / {total}");

                        FrameRgb? nextRgb = pending != null ? await pending : null;
                        pending = null;
                        if (nextRgb == null)
                            break;
                        int following = g + step;
                        if (step > 0 ? following <= stopG : following >= stopG)
                            pending = Capture(following);

                        FrameRgb pr = prevRgb;
                        float[] pm = prevResult.AlphaMask;
                        float[] fg = fgHist;
                        float[] bg = bgHist;
                        SmartBrushResult? res = await System.Threading.Tasks.Task.Run(() => SmartBrushSolver.PropagateStep(pr, pm, nextRgb, fg, bg), ct);
                        if (res == null)
                        {
                            // lost: the outline stays where it was; too many in a row end this direction
                            if (++lost > maxLost)
                                break;
                            continue;
                        }

                        lost = 0;
                        contours[g] = res.Contour;
                        session.PublishLive(g, res.Contour);
                        ShowTracked(g);
                        prevRgb = nextRgb;
                        prevResult = res;
                        prevG = g;
                    }
                }
                finally
                {
                    chainCts.Cancel();
                    if (pending != null)
                    {
                        try { await pending; }
                        catch { }
                    }
                }
            }

            await Chain(+1, gLast);
            await Chain(-1, gFirst);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        finally
        {
            foreach ((int seedLocal, SmartBrushResult? seedBefore, SmartBrushResult seedResult) in seeded)
            {
                if (ReferenceEquals(session.GetLastResult(clip.Id, seedLocal), seedResult))
                    session.SetLastResult(clip.Id, seedLocal, seedBefore); // untouched by the user: back to what the frame had
            }

            string status = failure ?? string.Empty;
            if (cancelled)
            {
                // Cancel throws the run away: neither the tracked result nor the clip's mask gets any of it
                status = "Rotoscoping cancelled. Nothing from this run was kept.";
            }
            else if (contours.Count > 0)
            {
                int followed = contours.Count;
                if (redoInOut)
                {
                    int written = ApplyRedoToClip(clip, fx, contours, firstLocal, lastLocal, GridOf);
                    if (session.Result is { } current && current.SourceAssetId == video.Id)
                        session.MergeResult(new RotoTrackResult(clip.Id, video.Id, srcW, srcH, fps, contours));
                    status = written > 0 ? $"Redone {written} frames between In and Out." : "Nothing was changed.";
                }
                else
                {
                    session.MergeResult(new RotoTrackResult(clip.Id, video.Id, srcW, srcH, fps, contours));
                    // The followed outline must live in the clip's OWN mask keys: the session (Result / PreviewContour) is not saved, so without this the mask
                    // looked right until the project was closed and then stayed stuck on the frame(s) that were painted. One undo step.
                    ApplyRedoToClip(clip, fx, contours, firstLocal, lastLocal, GridOf);
                    status = session.SavedAssetId != null
                        ? $"{followed} frames rotoscoped and merged into the roto effect. Click Update roto effect to keep the fix."
                        : $"{followed} frames rotoscoped ({session.Result?.Count ?? followed} in total). Save it as a roto effect to use it on other clips.";
                }
            }
            session.EndLivePreview();
            session.EndPropagation(status);
            TimelineEditor.Timeline.SetPlayhead(clip.Start + keyLocalFrame);
            Refresh(); // the viewer draws the playhead frame again (the reads drew other moments of the video into the canvas)
        }
    }

    /// <summary>
    /// "Redo In to Out": writes the outlines the follower found into the clip's own roto mask for the clip frames <paramref name="firstLocal"/> .. <paramref name="lastLocal"/>, one undo step.
    /// A frame the follower lost between two frames it found takes the nearest outline it did find; frames beyond what was followed (a cancelled run) are left alone.
    /// A mask that was not keyframed before gets hold keys on both sides of the range, so the frames outside it keep the shape they had. Returns the number of frames written.
    /// </summary>
    private static int ApplyRedoToClip(Clip clip, EffectRef fx, Dictionary<int, Vector2[]> contours, int firstLocal, int lastLocal, Func<int, int> gridOf)
    {
        if (contours.Count == 0)
            return 0;
        var found = new List<int>(contours.Keys);
        found.Sort();
        int minG = found[0], maxG = found[found.Count - 1];

        var batch = new List<(int LocalFrame, Vector2[] Contour)>();
        for (int lf = firstLocal; lf <= lastLocal; lf++)
        {
            int g = gridOf(lf);
            if (g < minG || g > maxG)
                continue;
            if (!contours.TryGetValue(g, out Vector2[]? contour))
            {
                int nearest = found[0];
                foreach (int k in found)
                {
                    if (Math.Abs(k - g) < Math.Abs(nearest - g))
                        nearest = k;
                }
                contour = contours[nearest];
            }
            batch.Add((lf, contour));
        }
        if (batch.Count == 0)
            return 0;
        int written = batch.Count;

        // every frame needs the same number of points (a point without a key on a frame is blended from its neighbours and bends the outline): shorter outlines get extra points on their longest edges
        int longest = 0;
        foreach (var entry in batch)
            longest = Math.Max(longest, entry.Contour.Length);
        longest = Math.Min(longest, SparkyEdit.RotoPanel.RotoMask.MaxPoints);
        for (int i = 0; i < batch.Count; i++)
        {
            if (batch[i].Contour.Length < longest)
                batch[i] = (batch[i].LocalFrame, SparkyEdit.RotoPanel.RotoMask.PadTo(batch[i].Contour, longest));
        }

        if (clip.Effects != null && !ClipEffects.IsAnimated(clip.Effects, fx, SparkyEdit.EffectsPanel.EffectMask.PointKey(0)))
        {
            // a still mask becomes keyframed: pin the old shape just outside the range, or the new outlines would spread over the whole clip
            int mode = (int)Math.Round(ClipEffects.Get(clip.Effects, fx, SparkyEdit.EffectsPanel.EffectMask.ModeKey, firstLocal).X);
            if (mode == SparkyEdit.EffectsPanel.EffectMask.ModeCustom)
            {
                int count = Math.Clamp((int)Math.Round(ClipEffects.Get(clip.Effects, fx, SparkyEdit.EffectsPanel.EffectMask.CountKey, firstLocal).X), 3, SparkyEdit.RotoPanel.RotoMask.MaxPoints);
                var old = new Vector2[count];
                for (int i = 0; i < count; i++)
                {
                    ParamValue p = ClipEffects.Get(clip.Effects, fx, SparkyEdit.EffectsPanel.EffectMask.PointKey(i), firstLocal);
                    old[i] = new Vector2((float)p.X, (float)p.Y);
                }
                old = SparkyEdit.RotoPanel.RotoMask.PadTo(old, batch[0].Contour.Length);
                if (firstLocal > 0)
                    batch.Add((firstLocal - 1, old));
                if (lastLocal + 1 < Math.Max(1, clip.Duration))
                    batch.Add((lastLocal + 1, old));
            }
        }

        RotoSession.Instance.ApplyContourBatch(clip, fx, batch, ensureAnimated: true, notify: true, label: "Redo Rotoscope (In to Out)");
        return written;
    }
}
