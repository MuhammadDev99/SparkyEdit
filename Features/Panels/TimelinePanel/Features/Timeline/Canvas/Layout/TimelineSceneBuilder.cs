namespace SparkyEdit.TimelinePanel.Features;

using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct GpuItemInstance
{
    public Vector4 Bounds;      // x: StartFrame, y: ScreenY, z: EndFrame, w: Height
    public Vector4 BodyColor;   // R, G, B, A
    public Vector4 HeaderColor; // R, G, B, A
    public Vector4 ItemState;   // x: SelectMode, y: EdgeHover + framesPerTile*10, z: ItemType, w: SpeedPct
    public Vector4 Display;     // x: Opacity, y: TitleWidth, z: TitleSlot, w: Flags
    public Vector4 Media;       // thumbnail clip: x = tile aspect (w/h), y = texture array layer of its sheet (exact as a float, so there is no 32-layer ceiling); waveform clip: x = lane mode, y = row, z = first column, w = column count
}

/// <summary>
/// Requests waveform columns for an audio clip. Column j (clip-local physical pixel) covers source time
/// [srcStartSec + j*srcSecPerPixel, +srcSecPerPixel). Returns the texture row, or -1 if unavailable.
/// </summary>
public delegate int WaveformRowResolver(
    string path, double srcStartSec, double srcSecPerPixel, int firstColumn, int columnCount, out int channels,
    Func<int, float>? columnLinearGain = null, int gainHash = 0);

public static class TimelineSceneBuilder
{
    /// <summary>True when the clip's asset is selected, or the clip is a sequence clip whose sequence contains (at any depth) a clip that is.</summary>
    private static bool UsesSelectedAsset(Clip clip, IReadOnlySet<int> selectedIds, Dictionary<SparkyEdit.AssetPanel.SequenceAsset, bool> cache)
    {
        if (clip.Asset == null)
            return false;
        if (selectedIds.Contains(clip.Asset.Id))
            return true;
        if (clip.Asset is not SparkyEdit.AssetPanel.SequenceAsset sequence)
            return false;
        if (cache.TryGetValue(sequence, out bool known))
            return known;

        cache[sequence] = false; // guards against a sequence that (wrongly) contains itself
        bool found = false;
        foreach (Clip inner in sequence.Timeline.Clips)
        {
            if (UsesSelectedAsset(inner, selectedIds, cache))
            {
                found = true;
                break;
            }
        }
        cache[sequence] = found;
        return found;
    }

    /// <summary>Audio clips narrower than this (logical px, visible part only) that need a waveform row of their own get none: unreadable and not worth a row.</summary>
    public const float MinWaveformWidthLogical = 6.0f;

    /// <summary>
    /// Clips that share a source (the pieces left after cutting silences out of one recording) share one waveform row, so a clip costs nothing extra
    /// and may be as narrow as this (logical px) and still show its sound.
    /// </summary>
    public const float MinSharedWaveformWidthLogical = 1.0f;

    /// <summary>Columns of one waveform texture row (the renderer's atlas width).</summary>
    private const int MaxWaveformColumns = 8192;

    private struct WaveCandidate
    {
        public int ClipIndex;
        public float VisibleWidthPx;
        public int Group; // index into the frame's shared waveform rows, -1 = none (clip is not eligible to share, e.g. reversed)
    }

    /// <summary>
    /// One waveform row shared by every visible clip of the same source at the same speed and zoom. Column k holds the peaks of the source
    /// time [T0 + k*Step, +Step); a clip finds its part of it through its source-in (see the clip loop).
    /// </summary>
    private sealed class WaveGroup
    {
        public string Path = string.Empty;
        public double Step;     // source seconds per physical pixel
        public double T0, T1;   // source time range the visible clips cover
        public int Row = -1;    // texture row, -1 = not available (peaks not loaded yet, or the range needs more columns than a row has)
        public int Cols;
        public int Channels = 1;
    }

    // Scratch buffers reused every frame (the scene is built on the render thread only)
    [ThreadStatic] private static WaveCandidate[]? _waveCandidates;
    [ThreadStatic] private static bool[]? _waveAllowed;
    [ThreadStatic] private static int[]? _waveGroupOf;
    [ThreadStatic] private static List<WaveGroup>? _waveGroups;
    [ThreadStatic] private static Dictionary<(string, double), int>? _waveGroupIndex;

    // Widest first; stable tie-break on clip index so near-equal clips don't swap in and out between frames
    private static readonly Comparer<WaveCandidate> WaveWiderFirst = Comparer<WaveCandidate>.Create((a, b) =>
    {
        int byWidth = b.VisibleWidthPx.CompareTo(a.VisibleWidthPx);
        return byWidth != 0 ? byWidth : a.ClipIndex.CompareTo(b.ClipIndex);
    });

    /// <summary>
    /// Where a clip's waveform columns come from: <paramref name="step"/> source seconds per physical pixel, <paramref name="srcIn"/> the source second at the clip's
    /// first pixel, and the clip-local columns [<paramref name="firstCol"/>, <paramref name="lastCol"/>) that are on screen. Same maths as the per-clip path in the clip loop
    /// (forward clips only: a reversed clip reads its row backwards, so it cannot share one).
    /// </summary>
    private static bool TryWaveMap(
        TimelineViewState state, ClipViewState cv, bool usePreview, int clipStart, int clipEnd, float zoom, float dpi, int fps,
        out double step, out double srcIn, out int firstCol, out int lastCol)
    {
        step = 0.0;
        srcIn = 0.0;
        firstCol = 0;
        lastCol = 0;

        Clip c = cv.Model;
        if (c.IsReversed)
            return false;

        double speed = usePreview && cv.SpeedPreview is double previewSpeed ? previewSpeed : c.Speed;
        if (!(speed > 0.0) || double.IsInfinity(speed))
            speed = 1.0;

        // (a sequence's source runs at the nested timeline's rate; a project's like a video's, in THIS timeline's frames)
        double srcFps = c.Asset is SparkyEdit.AssetPanel.SequenceAsset nested and not SparkyEdit.AssetPanel.ProjectAsset
            ? SparkyEdit.PlaybackPipeline.AudioOutput.AudioPlanBuilder.Fps(nested.Timeline)
            : fps;
        if (!(srcFps > 0.0))
            return false;

        step = speed / ((double)zoom * dpi * srcFps);
        if (!(step > 1e-12))
            return false;

        srcIn = (double)(usePreview ? cv.SourceInPreview : c.SourceIn) / srcFps;

        float clipPixelWidth = (clipEnd - clipStart) * zoom * dpi;
        double clipLeftPx = ((double)clipStart * zoom - state.ScrollOffsetX) * dpi;
        double clipWidthPx = Math.Max(1.0, clipPixelWidth);
        double viewportPx = Math.Max(1.0, state.ViewportWidth * dpi);

        firstCol = Math.Max(0, (int)Math.Floor(-clipLeftPx) - 1);
        lastCol = (int)Math.Ceiling(Math.Min(clipWidthPx, viewportPx - clipLeftPx)) + 1;
        lastCol = Math.Min(lastCol, (int)Math.Ceiling(clipWidthPx));
        return lastCol > firstCol;
    }

    public static int BuildScene(
        TimelineViewState state,
        TimelineLayout layout,
        GpuItemInstance[] targetBuffer,
        Func<string?, int>? resolveThumbSlot = null,
        WaveformRowResolver? resolveWaveform = null,
        Func<string?, float>? resolveThumbAspect = null,
        float dpi = 1.0f,
        int waveformBudget = int.MaxValue
    )
    {
        int idx = 0;
        int trackCount = state.Tracks.Count;
        if (trackCount == 0 || targetBuffer.Length == 0)
            return 0;

        float rulerHeightPx = MathF.Floor(TimelineLayout.RulerHeightLogical * dpi);
        float headerHeightPx = MathF.Floor(TimelineLayout.HeaderHeightLogical * dpi);
        float totalTimelineHeightPx = MathF.Floor(layout.TotalHeight * dpi);
        float scrollOffsetYPx = MathF.Floor(state.ScrollOffsetY * dpi);
        int fps = (int)Math.Round(state.Timeline.FrameRate.ToFps());
        if (fps <= 0) fps = 30;

        // Viewport visible frame boundaries (with 100px padding headroom)
        float zoom = Math.Max(0.0001f, state.Zoom);
        float paddingFrames = 100.0f / zoom;
        float minVisibleFrame = MathF.Max(0.0f, (state.ScrollOffsetX / zoom) - paddingFrames);
        float maxVisibleFrame = ((state.ScrollOffsetX + state.ViewportWidth) / zoom) + paddingFrames;

        // Optimized O(1) helpers when not in preview mode
        (int Start, int End) GetClipFrames(Clip clip)
        {
            if (state.IsPreview)
            {
                for (int k = state.Clips.Count - 1; k >= 0; k--)
                {
                    var cv = state.Clips[k];
                    if (cv.Model == clip && cv.IsPreview && !cv.IsDuplicatePreview)
                        return (cv.StartFramePreview, cv.EndFramePreview);
                }
            }
            return (clip.Start, clip.End);
        }

        // previewTrackIndex is set when the clip is being dragged onto a track that does not exist yet
        Track GetAttachedClipTrack(Clip clip, out int previewTrackIndex)
        {
            previewTrackIndex = -1;
            if (state.IsPreview)
            {
                for (int k = state.Clips.Count - 1; k >= 0; k--)
                {
                    var cv = state.Clips[k];
                    if (cv.Model == clip && cv.IsPreview && !cv.IsDuplicatePreview && cv.IsDragging)
                    {
                        if (cv.TrackIndexPreview >= 0 && cv.TrackIndexPreview < state.Timeline.Tracks.Count)
                            return state.Timeline.Tracks[cv.TrackIndexPreview];

                        if (cv.TrackIndexPreview >= state.Timeline.Tracks.Count)
                            previewTrackIndex = cv.TrackIndexPreview;
                    }
                }
            }
            return clip.Track;
        }

        // =========================================================================
        // 1. TRACK LANE BACKGROUNDS (Item 33)
        // =========================================================================
        // Preview-only tracks (a clip drag hovering above the top track) sit on top; the zebra striping runs
        // through them so the lanes look exactly like they will once the Move has really created the tracks.
        int previewTrackCount = layout.PreviewTracks.Count;
        for (int pt = 0; pt < previewTrackCount; pt++)
        {
            if (idx >= targetBuffer.Length) break;
            var pg = layout.PreviewTracks[pt];

            // Lane edges are rounded once, from absolute positions, so a lane's bottom is exactly the next lane's top
            // (no 1px gap / overlap at fractional DPI or scroll) and the divider below lines up with it
            float topPx = MathF.Floor(pg.TopY * dpi) - scrollOffsetYPx;
            float heightPx = MathF.Floor(pg.BottomY * dpi) - scrollOffsetYPx - topPx;

            // Zebra by track number (not by position), so a lane keeps its shade when tracks are added above it
            Vector4 previewColor =
                (pg.Index % 2 == 0)
                    ? TimelinePalette.LaneEven
                    : TimelinePalette.LaneOdd;

            targetBuffer[idx++] = new GpuItemInstance
            {
                Bounds = new Vector4(0, topPx, 0, heightPx),
                BodyColor = previewColor,
                HeaderColor = TimelinePalette.LaneShading,
                ItemState = new Vector4(0.0f, 0.0f, 33.0f, 0.0f),
                Display = new Vector4(1.0f, 0, 0, 0),
            };
        }

        for (int t = 0; t < layout.Tracks.Count; t++)
        {
            if (idx >= targetBuffer.Length) break;
            var geom = layout.Tracks[t];
            var tr = geom.Model;

            float topPx = MathF.Floor(geom.TopY * dpi) - scrollOffsetYPx;
            float heightPx = MathF.Floor(geom.BottomY * dpi) - scrollOffsetYPx - topPx;

            Vector4 baseColor =
                (tr.Index % 2 == 0)
                    ? TimelinePalette.LaneEven
                    : TimelinePalette.LaneOdd;

            targetBuffer[idx++] = new GpuItemInstance
            {
                Bounds = new Vector4(0, topPx, 0, heightPx),
                BodyColor = baseColor,
                HeaderColor = TimelinePalette.LaneShading,
                ItemState = new Vector4(
        tr.IsLocked ? 1.0f : 0.0f,
               !tr.IsEnabled ? 1.0f : 0.0f,
        33.0f,
        0.0f
    ),
                Display = new Vector4(1.0f, 0, 0, 0),
            };
        }

        // =========================================================================
        // 2. GAP OVERLAYS (Item 38)
        // =========================================================================
        for (int g = 0; g < state.GapViewState.Count; g++)
        {
            if (idx >= targetBuffer.Length) break;
            var gap = state.GapViewState[g].Model;
            if (gap.End < minVisibleFrame || gap.Start > maxVisibleFrame)
                continue;

            if (gap.Track != null && layout.TryGetTrackGeometry(gap.Track, out var tGeom))
            {
                float topPx = MathF.Floor(tGeom.TopY * dpi) - scrollOffsetYPx;
                float heightPx = MathF.Floor(tGeom.Height * dpi);

                targetBuffer[idx++] = new GpuItemInstance
                {
                    Bounds = new Vector4(gap.Start, topPx, gap.End, heightPx),
                    BodyColor = new Vector4(0.36f, 0.62f, 1.0f, 0.42f), // selected gap
                    ItemState = new Vector4(0, 0, 38.0f, 0),
                    Display = new Vector4(1.0f, 0, 0, 0),
                };
            }
        }

        // Hovered gap (Gap select type): a click would select it. Already selected gaps keep their selection colour.
        if (state.HoveredGap is { } hoveredGap
            && idx < targetBuffer.Length
            && hoveredGap.End >= minVisibleFrame && hoveredGap.Start <= maxVisibleFrame
            && !TimelineEditor.Gaps.IsSelected(hoveredGap)
            && hoveredGap.Track != null
            && layout.TryGetTrackGeometry(hoveredGap.Track, out var hoverGeom))
        {
            float hTop = MathF.Floor(hoverGeom.TopY * dpi) - scrollOffsetYPx;
            float hHeight = MathF.Floor(hoverGeom.Height * dpi);

            targetBuffer[idx++] = new GpuItemInstance
            {
                Bounds = new Vector4(hoveredGap.Start, hTop, hoveredGap.End, hHeight),
                BodyColor = TimelinePalette.GapHover,
                ItemState = new Vector4(0, 0, 38.0f, 0),
                Display = new Vector4(1.0f, 0, 0, 0),
            };
        }

        // =========================================================================
        // 3. CLIPS
        // =========================================================================
        List<GpuItemInstance>? deferredGhosts = null;

        // ---------------------------------------------------------------------
        // Waveform row allocation. The waveform texture only has `waveformBudget` rows per frame, so decide up front
        // which audio clips get one: clips whose visible part is too narrow to read are skipped, and when more
        // clips remain than rows exist the widest (on screen) win.
        // ---------------------------------------------------------------------
        bool[]? waveAllowed = null;
        int[]? waveGroupOf = null;
        List<WaveGroup>? waveGroups = null;
        Dictionary<SparkyEdit.AssetPanel.SequenceAsset, string?> sequenceWavePaths = _sequenceWavePaths ??= [];
        sequenceWavePaths.Clear();
        if (resolveWaveform != null && waveformBudget > 0)
        {
            int clipCountAll = state.Clips.Count;
            if (_waveCandidates == null || _waveCandidates.Length < clipCountAll)
                _waveCandidates = new WaveCandidate[Math.Max(clipCountAll, 1024)];
            if (_waveAllowed == null || _waveAllowed.Length < clipCountAll)
                _waveAllowed = new bool[Math.Max(clipCountAll, 1024)];
            else
                Array.Clear(_waveAllowed, 0, clipCountAll);
            if (_waveGroupOf == null || _waveGroupOf.Length < clipCountAll)
                _waveGroupOf = new int[Math.Max(clipCountAll, 1024)];
            Array.Fill(_waveGroupOf, -1, 0, clipCountAll);

            waveGroups = _waveGroups ??= [];
            waveGroups.Clear();
            Dictionary<(string, double), int> groupIndex = _waveGroupIndex ??= [];
            groupIndex.Clear();

            var candidates = _waveCandidates;
            waveAllowed = _waveAllowed;
            waveGroupOf = _waveGroupOf;

            float minWavePx = MinWaveformWidthLogical * dpi;
            float minSharedPx = MinSharedWaveformWidthLogical * dpi;
            float viewportPxW = state.ViewportWidth * dpi;
            float viewportPxH = state.ViewportHeight * dpi;
            int candCount = 0;

            for (int i = 0; i < clipCountAll; i++)
            {
                var cv = state.Clips[i];
                var c = cv.Model;
                if (c.Asset is SparkyEdit.AssetPanel.SequenceAsset ? c.Type != ClipType.Audio : (c.Type != ClipType.Audio || string.IsNullOrEmpty(cv.PeakFilePath)))
                    continue;
                if (state.ShowAudioLoudness && ClipEffects.IsAnimated(c.Effects, EffectRegistry.Volume.Ref, "level"))
                    continue; // animated volume bakes per-column gain on the per-clip path

                bool candUsePreview = cv.IsPreview && !cv.IsDuplicatePreview;
                int clipStart = candUsePreview ? cv.StartFramePreview : c.Start;
                int clipEnd = candUsePreview ? cv.EndFramePreview : c.End;
                if (clipEnd <= clipStart)
                    clipEnd = clipStart + 1;
                if (clipEnd < minVisibleFrame || clipStart > maxVisibleFrame)
                    continue;

                // Visible horizontal extent in physical pixels
                float leftPx = (clipStart * zoom - state.ScrollOffsetX) * dpi;
                float rightPx = (clipEnd * zoom - state.ScrollOffsetX) * dpi;
                float visibleWidthPx = MathF.Min(rightPx, viewportPxW) - MathF.Max(leftPx, 0.0f);
                if (visibleWidthPx < minSharedPx)
                    continue;
                string? candWavePath = WavePathOf(cv, sequenceWavePaths);
                if (c.Asset is SparkyEdit.AssetPanel.SequenceAsset && candWavePath == null)
                    continue; // a sequence without audio inside

                // Vertical on-screen test (same geometry as the clip loop below)
                float slotTopY, slotHeight;
                if (cv.IsPreview && !cv.IsDuplicatePreview && cv.IsDragging && cv.TrackIndexPreview >= state.Timeline.Tracks.Count)
                {
                    if (!layout.TryGetPreviewTrack(cv.TrackIndexPreview, out slotTopY, out slotHeight))
                        continue;
                }
                else
                {
                    Track targetTrack = (cv.IsPreview && !cv.IsDuplicatePreview && cv.IsDragging &&
                                         cv.TrackIndexPreview >= 0 &&
                                         cv.TrackIndexPreview < state.Timeline.Tracks.Count)
                        ? state.Timeline.Tracks[cv.TrackIndexPreview]
                        : c.Track;
                    if (!layout.TryGetTrackGeometry(targetTrack, out var tGeom))
                        continue;
                    slotTopY = tGeom.TopY;
                    slotHeight = tGeom.Height;
                }

                float trackTopPx = MathF.Floor(slotTopY * dpi) - scrollOffsetYPx;
                float trackHeightPx = MathF.Floor(slotHeight * dpi);
                float clipHeightPx = MathF.Floor(Math.Clamp(trackHeightPx * 0.88f, headerHeightPx, trackHeightPx));
                float clipTopPx = MathF.Floor(trackTopPx + (trackHeightPx - clipHeightPx) * 0.5f);
                bool onScreen = viewportPxH <= 0.0f
                    || (clipTopPx + clipHeightPx > rulerHeightPx && clipTopPx < viewportPxH);
                if (!onScreen)
                    continue;

                // Clips of the same source, speed and zoom all read the same peaks: collect the source range they cover, so one row can serve them all
                int group = -1;
                if (candWavePath != null
                    && TryWaveMap(state, cv, candUsePreview, clipStart, clipEnd, zoom, dpi, fps, out double mapStep, out double mapSrcIn, out int mapFirst, out int mapLast))
                {
                    double t0 = mapSrcIn + (mapFirst * mapStep);
                    double t1 = mapSrcIn + (mapLast * mapStep);
                    if (!groupIndex.TryGetValue((candWavePath, mapStep), out group))
                    {
                        group = waveGroups.Count;
                        groupIndex[(candWavePath, mapStep)] = group;
                        waveGroups.Add(new WaveGroup { Path = candWavePath, Step = mapStep, T0 = t0, T1 = t1 });
                    }
                    else
                    {
                        WaveGroup known = waveGroups[group];
                        known.T0 = Math.Min(known.T0, t0);
                        known.T1 = Math.Max(known.T1, t1);
                    }
                }

                candidates[candCount++] = new WaveCandidate { ClipIndex = i, VisibleWidthPx = visibleWidthPx, Group = group };
            }

            // One row per group (the peaks of its whole visible source range, once). A group whose range needs more columns than a row has,
            // or whose peaks are not loaded yet, is left out and its clips go through the per-clip rows below like before.
            int rowsUsed = 0;
            foreach (WaveGroup g in waveGroups)
            {
                if (rowsUsed >= waveformBudget)
                    break;
                int cols = (int)Math.Ceiling((g.T1 - g.T0) / g.Step) + 2;
                if (cols < 1 || cols > MaxWaveformColumns)
                    continue;
                int row = resolveWaveform!(g.Path, g.T0, g.Step, 0, cols, out int groupChannels);
                if (row < 0)
                    continue;
                g.Row = row;
                g.Cols = cols;
                g.Channels = groupChannels;
                rowsUsed++;
            }

            // Clips of a resolved group are done. The rest compete for the remaining rows: too narrow to read = none, and when more clips remain than
            // rows exist the widest (on screen) win.
            int perClip = 0;
            for (int k = 0; k < candCount; k++)
            {
                WaveCandidate cand = candidates[k];
                if (cand.Group >= 0 && waveGroups[cand.Group].Row >= 0)
                {
                    waveGroupOf[cand.ClipIndex] = cand.Group;
                    continue;
                }
                if (cand.VisibleWidthPx < minWavePx)
                    continue;
                candidates[perClip++] = cand;
            }
            candCount = perClip;

            int remainingRows = Math.Max(0, waveformBudget - rowsUsed);
            if (candCount > remainingRows)
                Array.Sort(candidates, 0, candCount, WaveWiderFirst);

            int granted = Math.Min(candCount, remainingRows);
            for (int k = 0; k < granted; k++)
                waveAllowed[candidates[k].ClipIndex] = true;
        }

        // Selection borders of fully selected clips: drawn after the transitions (see section 4) so a transition
        // that overlaps a clip's edge never covers the border
        List<GpuItemInstance>? clipBorders = null;

        // Assets selected in the asset panel: a clip is outlined in yellow when it uses one, or when it is a sequence
        // clip whose sequence (at any depth) contains such a clip. The per-build cache keeps the nested lookup cheap.
        // (nothing is outlined while the asset panel's highlight toggle is off)
        var assetContext = SparkyEdit.AssetPanel.AssetPanelContext.Instance;
        System.Collections.Generic.IReadOnlySet<int> selectedAssetIds = assetContext.ShowClipHighlight
            ? assetContext.SelectedAssetIds
            : new HashSet<int>();
        Dictionary<SparkyEdit.AssetPanel.SequenceAsset, bool>? sequenceUsesSelected = null;

        for (int i = 0; i < state.Clips.Count; i++)
        {
            if (idx >= targetBuffer.Length) break;
            var cv = state.Clips[i];
            var c = cv.Model;
            for (int pass = 0; pass < 2; pass++)
            {
            // Pass 1 only exists for an Alt-drag: the clip itself is drawn in place (pass 0), its ghost follows the pointer (pass 1)
            if (pass == 1 && !(cv.IsPreview && cv.IsDuplicatePreview))
                break;
            bool ghostPass = pass == 1;
            bool usePreview = cv.IsPreview && (!cv.IsDuplicatePreview || ghostPass);


            int clipStart = usePreview ? cv.StartFramePreview : c.Start;
            int clipEnd = usePreview ? cv.EndFramePreview : c.End;
            if (clipEnd <= clipStart)
                clipEnd = clipStart + 1;

            // ⚡ Viewport Culling: Skip offscreen clips instantly
            if (clipEnd < minVisibleFrame || clipStart > maxVisibleFrame)
                continue;

            // ⚡ O(1) Track Lookup: cv is already the current item
            float slotTopY;
            float slotHeight;
            bool trackEnabled;
            bool trackLocked;

            if (usePreview && cv.IsDragging && cv.TrackIndexPreview >= state.Timeline.Tracks.Count)
            {
                // Dragged onto a track that does not exist yet: it lives in the preview lanes above the top track
                if (!layout.TryGetPreviewTrack(cv.TrackIndexPreview, out slotTopY, out slotHeight))
                    continue;

                trackEnabled = true;
                trackLocked = false;
            }
            else
            {
                Track targetTrack = (usePreview && cv.IsDragging &&
                                     cv.TrackIndexPreview >= 0 &&
                                     cv.TrackIndexPreview < state.Timeline.Tracks.Count)
                    ? state.Timeline.Tracks[cv.TrackIndexPreview]
                    : c.Track;

                if (!layout.TryGetTrackGeometry(targetTrack, out var tGeom))
                    continue;

                slotTopY = tGeom.TopY;
                slotHeight = tGeom.Height;
                trackEnabled = targetTrack.IsEnabled;
                trackLocked = targetTrack.IsLocked;
            }

            float trackTopPx = MathF.Floor(slotTopY * dpi) - scrollOffsetYPx;
            float trackHeightPx = MathF.Floor(slotHeight * dpi);

            float clipHeightPx = MathF.Floor(
                Math.Clamp(trackHeightPx * 0.88f, headerHeightPx, trackHeightPx)
            );
            float clipTopPx = MathF.Floor(trackTopPx + (trackHeightPx - clipHeightPx) * 0.5f);

            float clipPixelWidth = (clipEnd - clipStart) * zoom * dpi;

            float selectMode = cv.ClipHighlightArea switch
            {
                ClipSelectType.Full => 1.0f,
                ClipSelectType.Head => 2.0f,
                ClipSelectType.Tail => 3.0f,
                ClipSelectType.Edges => 4.0f,
                _ => 0.0f,
            };

            // 1/2 = head/tail edge glow. While resizing, the edge keeps the SAME glow as the hover state (the ghost
            // preview already signals the resize), so it is driven by the resize edge or the hovered edge only,
            // never by the selection (selectMode above already shows the selection).
            float edgeVal = (cv.IsResizing ? cv.ResizeEdge : cv.HoverEdge) switch
            {
                ClipEdge.Head => 1.0f,
                ClipEdge.Tail => 2.0f,
                _ => 0.0f,
            };

            // 5 / 6 = the same edge glow in red: this resize cannot extend the clip any further
            if (cv.IsResizing && cv.ResizeAtLimit && edgeVal > 0.0f)
                edgeVal += 4.0f;

            int flags = 0;
            if (!c.IsEnabled) flags |= 1;
            if (c.LinkId.HasValue) flags |= 2;
            if (c.GroupId.HasValue) flags |= 4;
            if (c.IsReversed) flags |= 8;
            if (!trackEnabled) flags |= 16;
            if (trackLocked) flags |= 32;
            if (!c.FxEnabled) flags |= 64;
            if (SparkyEdit.TimelinePanel.Core.SpeedRamp.TryGetWarp(c, out _)) flags |= 1 << 23; // an adjustment layer with a Speed Ramp (time warp badge)
            if (c.IsViewLocked) flags |= 1 << 22; // (bits 11..21 hold the filmstrip tile and the media slot, added below)

            bool canShowVisuals = clipPixelWidth >= (28.0f * dpi);
            int effectiveSourceIn = usePreview ? cv.SourceInPreview : c.SourceIn;
            // A running rate stretch previews the speed the clip will get (label + waveform follow it)
            double effectiveSpeed = usePreview && cv.SpeedPreview is double previewSpeed ? previewSpeed : c.Speed;

            bool useFilmstripSheet = false;
            string? visualPath = null;
            int tileIndex = 0;

            if (canShowVisuals && cv.FilmstripMode != FilmstripDisplayMode.None)
            {
                if (cv.FilmstripMode == FilmstripDisplayMode.Continuous && cv.Filmstrip != null && cv.Filmstrip.Sheets.Count > 0)
                {
                    useFilmstripSheet = true;
                    double sourceInSec = (double)effectiveSourceIn / fps;
                    var (sheetIdx, tIdx) = cv.Filmstrip.GetLocation(sourceInSec);
                    visualPath = cv.Filmstrip.Sheets[sheetIdx];
                    tileIndex = tIdx;
                }
                else if (cv.FilmstripMode == FilmstripDisplayMode.HeadFrameOnly)
                {
                    if (effectiveSourceIn > 0 && cv.Filmstrip != null && cv.Filmstrip.Sheets.Count > 0)
                    {
                        useFilmstripSheet = true;
                        double sourceInSec = (double)effectiveSourceIn / fps;
                        var (sheetIdx, tIdx) = cv.Filmstrip.GetLocation(sourceInSec);
                        visualPath = cv.Filmstrip.Sheets[sheetIdx];
                        tileIndex = tIdx;
                    }
                    else if (!string.IsNullOrEmpty(cv.PosterPath))
                    {
                        useFilmstripSheet = false;
                        visualPath = cv.PosterPath;
                    }
                    else if (cv.Filmstrip != null && cv.Filmstrip.Sheets.Count > 0)
                    {
                        useFilmstripSheet = true;
                        visualPath = cv.Filmstrip.Sheets[0];
                        tileIndex = cv.Filmstrip.TotalFrames > 1 ? 1 : 0;
                    }
                }
            }

            // Waveform rows are a small per-frame budget (see the renderer). Clips on tracks scrolled out of view
            // (above / below the lane area) are not drawn anyway, so they must not use up rows that on-screen clips need.
            float viewportHeightPx = state.ViewportHeight * dpi;
            bool laneOnScreen = viewportHeightPx <= 0.0f
                || (clipTopPx + clipHeightPx > rulerHeightPx && clipTopPx < viewportHeightPx);

            float tileAspect = 0f; // 0 => shader falls back to 16:9
            // Media.y: the waveform row of an audio clip, or the texture array layer of a thumbnail clip's sheet (a clip is never both)
            float waveRow = 0f, waveFirstCol = 0f, waveCols = 0f;
            bool volAnimated = state.ShowAudioLoudness
                && c.Type is ClipType.Audio or ClipType.Sequence
                && ClipEffects.IsAnimated(c.Effects, EffectRegistry.Volume.Ref, "level");
            float trackGainDb = c.Track != null ? c.Track.AudioGainDb : 0f;
            string? wavePath = c.Type is ClipType.Audio or ClipType.Sequence ? WavePathOf(cv, sequenceWavePaths) : null;
            if (wavePath != null)
            {
                // Shared row: this clip's part of its source's peaks, found through its source-in. Column of clip-local pixel j = j + off, and the shader
                // reads (j - Media.z), so Media.z = -off. Anything that does not fit the group (an Alt-drag ghost that moved elsewhere in the source, say)
                // falls through to the per-clip path.
                bool sharedWave = false;
                if (!volAnimated && resolveWaveform != null && laneOnScreen && waveGroupOf != null && waveGroups != null && waveGroupOf[i] >= 0)
                {
                    WaveGroup shared = waveGroups[waveGroupOf[i]];
                    if (shared.Row >= 0
                        && shared.Path == wavePath
                        && TryWaveMap(state, cv, usePreview, clipStart, clipEnd, zoom, dpi, fps, out double sStep, out double sSrcIn, out int sFirst, out int sLast)
                        && sStep == shared.Step)
                    {
                        long off = (long)Math.Round((sSrcIn - shared.T0) / shared.Step);
                        if (off + sFirst >= 0 && off + sLast <= shared.Cols)
                        {
                            flags |= 256;
                            tileAspect = (shared.Channels == 2 && state.CombineWaveformChannels) ? 3f : shared.Channels;
                            waveRow = shared.Row;
                            waveFirstCol = -off;
                            waveCols = shared.Cols;
                            sharedWave = true;
                        }
                    }
                }

                if (!sharedWave && resolveWaveform != null && laneOnScreen && waveAllowed != null && waveAllowed[i])
                {
                    // Only the on-screen part of the clip is evaluated, one peak pair per physical pixel column,
                    // so detail depends on zoom only - never on how long the audio is.
                    double clipLeftPx = ((double)clipStart * zoom - state.ScrollOffsetX) * dpi;
                    double clipWidthPx = Math.Max(1.0, clipPixelWidth);
                    double viewportPx = Math.Max(1.0, state.ViewportWidth * dpi);

                    int firstCol = Math.Max(0, (int)Math.Floor(-clipLeftPx) - 1);
                    int lastCol = (int)Math.Ceiling(Math.Min(clipWidthPx, viewportPx - clipLeftPx)) + 1;
                    lastCol = Math.Min(lastCol, (int)Math.Ceiling(clipWidthPx));
                    int colCount = lastCol - firstCol;

                    if (colCount > 0)
                    {
                        double speed = effectiveSpeed > 0.0 ? effectiveSpeed : 1.0;
                        // A sequence clip's source is a range of frames of the nested timeline, so its source seconds run at THAT timeline's frame rate
                        double srcFps = c.Asset is SparkyEdit.AssetPanel.SequenceAsset nested and not SparkyEdit.AssetPanel.ProjectAsset
                            ? SparkyEdit.PlaybackPipeline.AudioOutput.AudioPlanBuilder.Fps(nested.Timeline)
                            : fps;
                        double srcSecPerPx = speed / ((double)zoom * dpi * srcFps);
                        double srcInSec = (double)effectiveSourceIn / srcFps;
                        double srcStart = srcInSec;
                        if (c.IsReversed)
                        {
                            srcStart = srcInSec + (clipEnd - clipStart) * speed / fps;
                            srcSecPerPx = -srcSecPerPx;
                        }

                        Func<int, float>? colGain = null;
                        int gainHash = 0;
                        if (volAnimated)
                        {
                            var effects = c.Effects;
                            float tg = trackGainDb;
                            double invScale = 1.0 / Math.Max(1e-6, (double)zoom * dpi);
                            gainHash = HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(effects), tg, zoom, dpi);
                            colGain = col =>
                            {
                                int lf = (int)Math.Round(col * invScale);
                                double db = ClipEffects.Get(effects, EffectRegistry.Volume.Ref, "level", lf).X + tg;
                                return db <= -95.5 ? 0f : MathF.Pow(10f, (float)Math.Clamp(db, -96.0, 24.0) / 20f);
                            };
                        }

                        int row = resolveWaveform(wavePath, srcStart, srcSecPerPx, firstCol, colCount, out int waveChannels, colGain, gainHash);
                        if (row >= 0)
                        {
                            flags |= 256;
                            // Waveform clips reuse Media.x as the lane mode: 1 = mono, 2 = stereo (two lanes), 3 = stereo combined (one lane)
                            tileAspect = (waveChannels == 2 && state.CombineWaveformChannels) ? 3f : waveChannels;
                            waveRow = row;
                            waveFirstCol = firstCol;
                            waveCols = Math.Min(colCount, 8192);
                        }
                    }
                }
            }
            else if (!string.IsNullOrEmpty(visualPath))
            {
                int tSlot = resolveThumbSlot?.Invoke(visualPath) ?? 0;
                if (tSlot >= 0)
                {
                    flags |= 128;
                    if (cv.FilmstripMode == FilmstripDisplayMode.Continuous && useFilmstripSheet)
                        flags |= 512;
                    if (useFilmstripSheet)
                        flags |= 1024;
                    waveRow = tSlot;
                    tileAspect = resolveThumbAspect?.Invoke(visualPath) ?? 0f;
                }
            }

            flags |= ((tileIndex & 63) << 11); // bits 17..21 are free again: the sheet layer travels in Media.y now

            // Pack framesPerTile (IntervalSeconds * fps) into edgeVal (base 10)
            int framesPerTile = (int)Math.Max(1, Math.Round((cv.Filmstrip?.IntervalSeconds ?? 2.0f) * fps));
            float packedEdgeVal = edgeVal + (framesPerTile * 10.0f);

            float speedPct = (float)Math.Round(effectiveSpeed * 100.0);
            // The audio clip of a sequence has the colour of a sequence clip (teal), the one of a project the colour of a project clip (indigo), not the green of other audio
            (Vector4 body, Vector4 head) = ResolveColors(c.Color, c.Type == ClipType.Audio && c.Asset is SparkyEdit.AssetPanel.SequenceAsset audioOwner ? (audioOwner is SparkyEdit.AssetPanel.ProjectAsset ? ClipType.Project : ClipType.Sequence) : c.Type);
            if (c.Type is ClipType.Audio or ClipType.Sequence)
            {
                if (!state.ShowAudioLoudness)
                {
                    body.W = 0f;
                }
                else
                {
                    flags |= 1 << 19; // useLoudnessShading
                    if (volAnimated)
                    {
                        body.W = 0f; // per-column gain is already baked into PeaksTex
                    }
                    else
                    {
                        float clipVolDb = cv.VolumeDbPreview ?? (float)ClipEffects.Get(c.Effects, EffectRegistry.Volume.Ref, "level", 0).X;
                        body.W = Math.Clamp(clipVolDb + trackGainDb, -96f, 24f);
                        if (c.Type == ClipType.Audio)
                        {
                            flags |= 1 << 17; // hasVolumeLine
                            if (cv.IsVolumeLineHot)
                                flags |= 1 << 18; // isVolumeLineHot
                        }
                    }
                }
            }
            float titleSlot = cv.TitleSlot; // the atlas row of the name (set by TextAtlasManager.UpdateDynamicTitles); -1 draws "Unknown"

            // An effect card is being dragged over the timeline: the clips that will get it are tinted green, the clip that cannot take it red
            bool effectDropTarget = state.EffectDropTargets != null && state.EffectDropTargets.Contains(c);
            bool effectDropBlocked = !effectDropTarget && state.EffectDropBlocked != null && ReferenceEquals(state.EffectDropBlocked, c);
            Vector4 effectDropColor = effectDropTarget ? new Vector4(0.20f, 0.85f, 0.45f, 1.0f) : new Vector4(0.90f, 0.25f, 0.25f, 1.0f);
            if (effectDropTarget || effectDropBlocked)
            {
                body = Vector4.Lerp(body, effectDropColor, 0.30f);
                head = Vector4.Lerp(head, effectDropColor, 0.30f);
            }

            if (usePreview && (cv.IsDragging || cv.IsResizing))
            {
                deferredGhosts ??= [];

                // A clip the running resize will delete on release: faded and tinted red
                float ghostAlpha = 0.65f;
                if (cv.IsDeletePreview)
                {
                    var red = new Vector4(0.86f, 0.18f, 0.18f, 1.0f);
                    body = Vector4.Lerp(body, red, 0.6f);
                    head = Vector4.Lerp(head, red, 0.6f);
                    ghostAlpha = 0.35f;
                }

                if (selectMode == 1.0f)
                {
                    clipBorders ??= [];
                    clipBorders.Add(
                        new GpuItemInstance
                        {
                            Bounds = new Vector4(clipStart, clipTopPx, clipEnd, clipHeightPx),
                            ItemState = new Vector4(0, 0, 40.0f, 0),
                            Display = new Vector4(ghostAlpha, 0, 0, trackEnabled ? 0.0f : 16.0f),
                        }
                    );
                }

                deferredGhosts.Add(
                    new GpuItemInstance
                    {
                        Bounds = new Vector4(clipStart, clipTopPx, clipEnd, clipHeightPx),
                        BodyColor = body,
                        HeaderColor = head,
                        ItemState = new Vector4(selectMode, packedEdgeVal, (float)c.Type, speedPct),
                        Display = new Vector4(ghostAlpha, cv.TitleWidth, titleSlot, (float)flags),
                        Media = new Vector4(tileAspect, waveRow, waveFirstCol, waveCols),
                    }
                );
                continue;
            }

            targetBuffer[idx++] = new GpuItemInstance
            {
                Bounds = new Vector4(clipStart, clipTopPx, clipEnd, clipHeightPx),
                BodyColor = body,
                HeaderColor = head,
                ItemState = new Vector4(selectMode, packedEdgeVal, (float)c.Type, speedPct),
                Display = new Vector4(1.0f, cv.TitleWidth, titleSlot, (float)flags),
                Media = new Vector4(tileAspect, waveRow, waveFirstCol, waveCols),
            };

            if (effectDropTarget || effectDropBlocked)
            {
                clipBorders ??= [];
                clipBorders.Add(
                    new GpuItemInstance
                    {
                        Bounds = new Vector4(clipStart, clipTopPx, clipEnd, clipHeightPx),
                        BodyColor = effectDropColor,
                        ItemState = new Vector4(0, 0, 40.0f, 0),
                        Display = new Vector4(1.0f, 0, 0, trackEnabled ? 0.0f : 16.0f),
                    }
                );
            }

            // Razor tool: the cut line where a click would split this clip (same thin-line item as the markers / guides)
            if (cv.RazorCutFrame is int razorFrame && idx < targetBuffer.Length)
            {
                targetBuffer[idx++] = new GpuItemInstance
                {
                    Bounds = new Vector4(razorFrame, clipTopPx, razorFrame, clipHeightPx),
                    BodyColor = new Vector4(1.0f, 1.0f, 1.0f, 0.95f),
                    ItemState = new Vector4(0, 0, 30.0f, 0),
                    Display = new Vector4(1.0f, 0, 0, 0),
                };
            }

            if (selectMode == 1.0f)
            {
                clipBorders ??= [];
                clipBorders.Add(
                    new GpuItemInstance
                    {
                        Bounds = new Vector4(clipStart, clipTopPx, clipEnd, clipHeightPx),
                        ItemState = new Vector4(0, 0, 40.0f, 0),
                        Display = new Vector4(1.0f, 0, 0, trackEnabled ? 0.0f : 16.0f),
                    }
                );
            }
            else if (selectedAssetIds.Count > 0 && UsesSelectedAsset(c, selectedAssetIds, sequenceUsesSelected ??= []))
            {
                // Its asset is selected in the asset panel: the same border as a selected clip, in yellow
                clipBorders ??= [];
                clipBorders.Add(
                    new GpuItemInstance
                    {
                        Bounds = new Vector4(clipStart, clipTopPx, clipEnd, clipHeightPx),
                        BodyColor = new Vector4(1.0f, 0.85f, 0.1f, 1.0f),
                        ItemState = new Vector4(0, 0, 40.0f, 0),
                        Display = new Vector4(1.0f, 0, 0, trackEnabled ? 0.0f : 16.0f),
                    }
                );
            }
            }
        }

        // =========================================================================
        // 4. TRANSITIONS
        // =========================================================================
        // A transition that is being resized / slid is drawn after all the others, so it is always on top of them
        List<GpuItemInstance>? deferredTransitions = null;

        // While clips are being dragged / resized, the transitions are drawn as the engine will leave them on release
        // (durations clamped to the clip, hidden when the clips no longer touch, ...) instead of from the model.
        var previewedTransitions = state.IsPreview ? TransitionPreviewResolver.Resolve(state) : null;

        for (int i = 0; i < state.Transitions.Count; i++)
        {
            if (idx >= targetBuffer.Length) break;
            var tv = state.Transitions[i];
            if (tv.IsHidden)
                continue;
            var tr = tv.Model;

            Clip? attachedClip = tr.Type switch
            {
                TransitionType.Head => tr.ClipRight,
                TransitionType.Tail => tr.ClipLeft,
                _ => tr.ClipLeft ?? tr.ClipRight,
            };

            int transPreviewTrack = -1;
            Track? targetTrack = attachedClip != null ? GetAttachedClipTrack(attachedClip, out transPreviewTrack) : tr.Track;

            float transSlotTopY;
            float transSlotHeight;
            bool transTrackEnabled;
            bool transTrackLocked;

            if (transPreviewTrack >= 0)
            {
                if (!layout.TryGetPreviewTrack(transPreviewTrack, out transSlotTopY, out transSlotHeight))
                    continue;

                transTrackEnabled = true;
                transTrackLocked = false;
            }
            else
            {
                if (targetTrack == null || !layout.TryGetTrackGeometry(targetTrack, out var tGeom))
                    continue;

                transSlotTopY = tGeom.TopY;
                transSlotHeight = tGeom.Height;
                transTrackEnabled = targetTrack.IsEnabled;
                transTrackLocked = targetTrack.IsLocked;
            }

            int leftDur = tv.IsPreview ? tv.LeftDurationPreview : tr.LeftDuration;
            int rightDur = tv.IsPreview ? tv.RightDurationPreview : tr.RightDuration;

            int transStart;
            int transEnd;

            if (
                previewedTransitions != null
                && !tv.IsPreview
                && previewedTransitions.TryGetValue(tr, out var predicted)
            )
            {
                // The engine drops this transition on release (clips no longer adjacent / clip gone): do not draw it
                if (!predicted.Visible)
                    continue;

                leftDur = predicted.LeftDuration;
                rightDur = predicted.RightDuration;
                transStart = predicted.Start;
                transEnd = predicted.End;
            }
            else if (tr.Type == TransitionType.Head)
            {
                var (rStart, _) = tr.ClipRight != null ? GetClipFrames(tr.ClipRight) : (0, 0);
                transStart = rStart - leftDur;
                transEnd = rStart + rightDur;
            }
            else
            {
                var (_, lEnd) = tr.ClipLeft != null ? GetClipFrames(tr.ClipLeft) : (0, 0);
                transStart = lEnd - leftDur;
                transEnd = lEnd + rightDur;
            }

            if (transEnd <= transStart)
                transEnd = transStart + 1;

            // ⚡ Viewport Culling: Skip offscreen transitions
            if (transEnd < minVisibleFrame || transStart > maxVisibleFrame)
                continue;

            float trackTopPx = MathF.Floor(transSlotTopY * dpi) - scrollOffsetYPx;
            float trackHeightPx = MathF.Floor(transSlotHeight * dpi);

            float clipHeightPx = MathF.Floor(
                Math.Clamp(trackHeightPx * 0.88f, headerHeightPx, trackHeightPx)
            );
            float clipTopPx = MathF.Floor(trackTopPx + (trackHeightPx - clipHeightPx) * 0.5f);

            bool fullHeight = trackHeightPx < MathF.Floor(42.0f * dpi);
            float transTopPx = fullHeight ? clipTopPx : clipTopPx + headerHeightPx;
            float transHeightPx = (clipTopPx + clipHeightPx) - transTopPx;

            float cutRatio =
                (leftDur + rightDur) > 0 ? (float)leftDur / (leftDur + rightDur) : 0.5f;

            float edgeVal = tv.Highlight switch
            {
                TransitionHighlight.LeftEdge => 1.0f,
                TransitionHighlight.RightEdge => 2.0f,
                _ => 0.0f,
            };

            float itemType = tr.Type switch
            {
                TransitionType.Head => 21.0f,
                TransitionType.Tail => 22.0f,
                _ => 20.0f,
            };

            float statusVal =
                (tr.IsSelected || tv.IsGhost ? 1.0f : 0.0f)
                + (tv.Highlight == TransitionHighlight.Hotspot ? 2.0f : 0.0f);
            Vector4 bodyColor = tv.IsGhost
                ? new Vector4(0.36f, 0.62f, 1.0f, 0.55f) // drop preview
                : tr.IsSelected
                ? new Vector4(0.078f, 0.137f, 0.235f, 0.765f)
                : (
                    edgeVal > 0 || tv.Highlight == TransitionHighlight.Hotspot
                        ? new Vector4(0.059f, 0.090f, 0.165f, 0.667f)
                        : new Vector4(0.039f, 0.059f, 0.102f, 0.569f)
                );

            float transFlags = 0f;
            if (!transTrackEnabled)
                transFlags += 16f;
            if (transTrackLocked)
                transFlags += 32f;

            // The name of the transition (its .sptrans name) is drawn into the atlas slot it is given here
            string? transName = tr.Asset?.Name;
            int titleIdx = TextAtlasManager.GetTransitionSlot(string.IsNullOrWhiteSpace(transName) ? "Transition" : transName);

            var transInstance = new GpuItemInstance
            {
                Bounds = new Vector4(transStart, transTopPx, transEnd, transHeightPx),
                BodyColor = bodyColor,
                HeaderColor = new Vector4(0.9f, 0.9f, 0.9f, 0.8f),
                ItemState = new Vector4(statusVal, edgeVal, itemType, cutRatio),
                Display = new Vector4(1.0f, fullHeight ? 1.0f : 0.0f, (float)titleIdx, transFlags),
            };

            if (tv.IsGhost || (tv.IsPreview && (tv.IsResizing || tv.IsDragging)))
            {
                deferredTransitions ??= [];
                deferredTransitions.Add(transInstance);
            }
            else
            {
                targetBuffer[idx++] = transInstance;
            }
        }

        if (deferredTransitions != null)
        {
            for (int i = 0; i < deferredTransitions.Count && idx < targetBuffer.Length; i++)
                targetBuffer[idx++] = deferredTransitions[i];
        }

        // Clip selection borders go on top of the transitions
        if (clipBorders != null)
        {
            for (int i = 0; i < clipBorders.Count && idx < targetBuffer.Length; i++)
                targetBuffer[idx++] = clipBorders[i];
        }

        // =========================================================================
        // 4b. CUT MARKS (Item 38): the selected cuts and the hovered cut, a bar across the clip height at the edit
        //     point, drawn over the clips and transitions (a cut has no width of its own, so the bar gets one in pixels)
        // =========================================================================
        float cutHalfFrames = 3.0f / zoom;
        int cutMarkCount = state.CutViewState.Count + 1;
        for (int cm = 0; cm < cutMarkCount; cm++)
        {
            if (idx >= targetBuffer.Length) break;

            Cut? cutMark;
            Vector4 cutColor;
            if (cm < state.CutViewState.Count)
            {
                cutMark = state.CutViewState[cm].Model;
                cutColor = new Vector4(0.36f, 0.62f, 1.0f, 0.95f); // selected cut
            }
            else
            {
                // Hovered cut (Cut select type): a click would select it. Already selected cuts keep their selection colour.
                cutMark = state.HoveredCut;
                cutColor = new Vector4(1.0f, 1.0f, 1.0f, 0.6f);
                if (cutMark != null && TimelineEditor.Cuts.IsSelected(cutMark))
                    cutMark = null;
            }

            if (cutMark == null)
                continue;

            int cutFrame = cutMark.Frame;
            if (cutFrame < minVisibleFrame || cutFrame > maxVisibleFrame)
                continue;

            if (cutMark.Track == null || !layout.TryGetTrackGeometry(cutMark.Track, out var cutGeom))
                continue;

            float cutTrackTopPx = MathF.Floor(cutGeom.TopY * dpi) - scrollOffsetYPx;
            float cutTrackHeightPx = MathF.Floor(cutGeom.Height * dpi);
            float cutHeightPx = MathF.Floor(Math.Clamp(cutTrackHeightPx * 0.88f, headerHeightPx, cutTrackHeightPx));
            float cutTopPx = MathF.Floor(cutTrackTopPx + (cutTrackHeightPx - cutHeightPx) * 0.5f);

            targetBuffer[idx++] = new GpuItemInstance
            {
                Bounds = new Vector4(cutFrame - cutHalfFrames, cutTopPx, cutFrame + cutHalfFrames, cutHeightPx),
                BodyColor = cutColor,
                ItemState = new Vector4(0, 0, 38.0f, 0),
                Display = new Vector4(1.0f, 0, 0, 0),
            };
        }

        // =========================================================================
        // 5. TRACK DIVIDERS (Item 31)
        // =========================================================================
        float divHPx = Math.Max(1.0f, MathF.Floor(1.0f * dpi));
        for (int pt = 0; pt < previewTrackCount; pt++)
        {
            if (idx >= targetBuffer.Length) break;
            float previewSepY = MathF.Floor(layout.PreviewTracks[pt].BottomY * dpi) - scrollOffsetYPx - divHPx;
            targetBuffer[idx++] = new GpuItemInstance
            {
                Bounds = new Vector4(0, previewSepY, 0, divHPx),
                BodyColor = TimelinePalette.LaneDivider,
                ItemState = new Vector4(0, 0, 31.0f, 0),
                Display = new Vector4(1.0f, 0, 0, 0),
            };
        }

        // One divider under EVERY lane (the top lane included, so it is separated from the one below it)
        for (int t = layout.Tracks.Count - 1; t >= 0; t--)
        {
            if (idx >= targetBuffer.Length) break;
            float sepY = MathF.Floor(layout.Tracks[t].BottomY * dpi) - scrollOffsetYPx - divHPx;
            targetBuffer[idx++] = new GpuItemInstance
            {
                Bounds = new Vector4(0, sepY, 0, divHPx),
                BodyColor = TimelinePalette.LaneDivider,
                ItemState = new Vector4(0, 0, 31.0f, 0),
                Display = new Vector4(1.0f, 0, 0, 0),
            };
        }

        if (deferredGhosts != null)
        {
            for (int i = 0; i < deferredGhosts.Count; i++)
            {
                if (idx >= targetBuffer.Length) break;
                targetBuffer[idx++] = deferredGhosts[i];
            }
        }

        // =========================================================================
        // 6. MARQUEE SELECTION (Item 32)
        // =========================================================================
        if (state.ActiveMarquee.HasValue && idx < targetBuffer.Length)
        {
            var m = state.ActiveMarquee.Value;

            // Snap every edge to a whole physical pixel. The border is a fixed whole number of pixels thick, so a
            // fractional quad origin / size would make it flicker between 1 and 2 px as the pointer moves.
            float minXPx = MathF.Round(m.MinX * dpi);
            float maxXPx = MathF.Round(m.MaxX * dpi);
            float minAllowedY = rulerHeightPx;
            float maxAllowedY = totalTimelineHeightPx;

            float minYPx = MathF.Round(Math.Clamp(m.MinY * dpi, minAllowedY, maxAllowedY));
            float maxYPx = MathF.Round(Math.Clamp(m.MaxY * dpi, minAllowedY, maxAllowedY));

            targetBuffer[idx++] = new GpuItemInstance
            {
                Bounds = new Vector4(
                    minXPx,
                    minYPx,
                    MathF.Max(1.0f, maxXPx - minXPx),
                    MathF.Max(1.0f, maxYPx - minYPx)
                ),
                BodyColor = new Vector4(0.15f, 0.45f, 0.85f, 0.25f),
                HeaderColor = new Vector4(0.22f, 0.74f, 0.97f, 0.90f),
                ItemState = new Vector4(0, 0, 32.0f, 0),
                Display = new Vector4(1.0f, 0, 0, 0),
            };
        }

        // =========================================================================
        // 7. RULER (Drawn after tracks: stays pinned at top)
        // =========================================================================
        if (idx < targetBuffer.Length)
        {
            targetBuffer[idx++] = new GpuItemInstance
            {
                Bounds = new Vector4(0, 0, 0, rulerHeightPx),
                BodyColor = TimelinePalette.RulerBack,
                ItemState = new Vector4(0, 0, 34.0f, 0),
                Display = new Vector4(1.0f, 0, 0, 0),
            };
        }

        if (idx < targetBuffer.Length)
        {
            targetBuffer[idx++] = new GpuItemInstance
            {
                Bounds = new Vector4(0, rulerHeightPx - divHPx, 0, divHPx),
                BodyColor = TimelinePalette.RulerDivider,
                ItemState = new Vector4(0, 0, 31.0f, 0),
                Display = new Vector4(1.0f, 0, 0, 0),
            };
        }

        float scroll = state.ScrollOffsetX;
        float viewportW = state.ViewportWidth;

        int firstFrame = Math.Max(0, (int)Math.Floor(scroll / zoom));
        int lastFrame = (int)Math.Ceiling((scroll + viewportW) / zoom);

        // Label geometry (logical px). The frame-0 label is left-aligned just right of its tick, every other
        // label is centered on its tick. For the first centered label to clear the origin label we need:
        //   originInset + labelW (origin label's right edge) + gap + halfLabelW (next label's left half) <= spacing
        const float labelW = 71.0f;
        const float halfLabelW = labelW * 0.5f;
        const float originLabelInset = 2.0f;   // must match the Item 36 shader offset for the origin label
        const float labelGap = 8.0f;
        const float minMajorSpacing = originLabelInset + labelW + labelGap + halfLabelW;

        int step = GetAdaptiveStep(zoom, fps, minMajorSpacing);
        int subDivisions = GetSubdivisions(step, zoom);
        int subStep = Math.Max(1, step / subDivisions);
        int startFrame = (firstFrame / step) * step;

        float majorTickHPx = MathF.Floor(12.0f * dpi);
        float majorTickTopY = rulerHeightPx - majorTickHPx;
        float minorTickHPx = MathF.Floor(6.0f * dpi);
        float minorTickTopY = rulerHeightPx - minorTickHPx;

        // Labels sit a FIXED gap above the major ticks (so the gap never depends on the ruler height); the playhead
        // cap (bottom 14px of the ruler) stays below them.
        float labelHPx = MathF.Floor(16.0f * dpi);
        float labelGapPx = MathF.Floor(LabelToTickGapLogical * dpi);
        float labelTopY = majorTickTopY - labelGapPx - labelHPx;

        for (int f = startFrame; f <= lastFrame; f += subStep)
        {
            if (idx >= targetBuffer.Length - 2) break;
            float tickX = (f * zoom) - scroll;
            bool isMajor = (f % step) == 0;

            if (isMajor)
            {
                if (tickX >= -2.0f && tickX <= viewportW + 2.0f)
                {
                    targetBuffer[idx++] = new GpuItemInstance
                    {
                        Bounds = new Vector4(f, majorTickTopY, f, majorTickHPx),
                        BodyColor = TimelinePalette.RulerMajorTick,
                        ItemState = new Vector4(1.0f, 0, 35.0f, 0),
                        Display = new Vector4(1.0f, 0, 0, 0),
                    };
                }

                bool isOrigin = f == 0;
                float labelLeft = isOrigin ? tickX + originLabelInset : tickX - halfLabelW;
                float labelRight = isOrigin ? tickX + originLabelInset + labelW : tickX + halfLabelW;

                if (labelRight >= 0.0f && labelLeft <= viewportW)
                {
                    targetBuffer[idx++] = new GpuItemInstance
                    {
                        Bounds = new Vector4(f, labelTopY, f, labelHPx),
                        BodyColor = TimelinePalette.RulerLabel,
                        ItemState = new Vector4(f, fps, 36.0f, isOrigin ? 1.0f : 0.0f),
                        Display = new Vector4(1.0f, step, 0, 0), // y = ruler step in frames: decides whether a frame count is shown
                    };
                }
            }
            else
            {
                if (tickX >= -2.0f && tickX <= viewportW + 2.0f)
                {
                    targetBuffer[idx++] = new GpuItemInstance
                    {
                        Bounds = new Vector4(f, minorTickTopY, f, minorTickHPx),
                        BodyColor = TimelinePalette.RulerMinorTick,
                        ItemState = new Vector4(0.0f, 0, 35.0f, 0),
                        Display = new Vector4(1.0f, 0, 0, 0),
                    };
                }
            }
        }

        // =========================================================================
        // 8. PLAYHEAD NEEDLE & CAP BADGE (Items 30 & 37)
        // =========================================================================
        if (idx < targetBuffer.Length - 2)
        {
            // Work area (In / Out points). Drawn before markers, snap guides and the playhead so those stay on top.
            AppendWorkArea(
                state,
                targetBuffer,
                ref idx,
                rulerHeightPx,
                divHPx,
                Math.Max(totalTimelineHeightPx, state.ViewportHeight * dpi),
                dpi,
                minVisibleFrame,
                maxVisibleFrame
            );

            // Markers: a flag at the bottom of the ruler (the playhead-cap pentagon, smaller) in the marker's colour, plus a
            // faint line down through the lanes. Selected markers are lightened and get a stronger line. Drawn before the
            // snap guides and the playhead so those stay on top.
            var sceneMarkers = state.Timeline.Markers;
            float mkFlagH = MathF.Floor(10.0f * dpi);
            float mkFlagTopY = rulerHeightPx - mkFlagH;
            float mkLineH = Math.Max(totalTimelineHeightPx, state.ViewportHeight * dpi) - rulerHeightPx;
            var mkDragSet = state.MarkerDragSet;
            int mkDragDelta = state.MarkerDragDelta;
            for (int mkI = 0; mkI < sceneMarkers.Count && idx < targetBuffer.Length - 6; mkI++)
            {
                Marker mk = sceneMarkers[mkI];
                int mkStart = mk.Start + (mkDragSet != null && mkDragSet.Contains(mk) ? mkDragDelta : 0);
                if (mkStart < minVisibleFrame || mkStart > maxVisibleFrame)
                    continue;

                Vector4 mkColor = ResolveColors(mk.Color, ClipType.Video).Header;
                if (mk.IsSelected)
                    mkColor = Vector4.Lerp(mkColor, Vector4.One, 0.45f);
                else if (ReferenceEquals(state.HoveredMarker, mk))
                    mkColor = Vector4.Lerp(mkColor, Vector4.One, 0.22f);

                targetBuffer[idx++] = new GpuItemInstance
                {
                    Bounds = new Vector4(mkStart, rulerHeightPx, mkStart, mkLineH),
                    BodyColor = new Vector4(mkColor.X, mkColor.Y, mkColor.Z, mk.IsSelected ? 0.55f : 0.30f),
                    ItemState = new Vector4(0, 0, 30.0f, 0),
                    Display = new Vector4(1.0f, 0, 0, 0),
                };

                targetBuffer[idx++] = new GpuItemInstance
                {
                    Bounds = new Vector4(mkStart, mkFlagTopY, mkStart, mkFlagH),
                    BodyColor = new Vector4(mkColor.X, mkColor.Y, mkColor.Z, 1.0f),
                    ItemState = new Vector4(0, 0, 37.0f, 0),
                    Display = new Vector4(1.0f, 0, 0, 0),
                };
            }

            // Snap guide(s): a thin amber line through the ruler and all lanes while a drag is snapped
            var guides = state.SnapGuideFrames;
            float guideCapH = MathF.Floor(14.0f * dpi);
            float guideTopY = MathF.Floor((rulerHeightPx - guideCapH) + guideCapH * 0.50f);
            float guideH = Math.Max(totalTimelineHeightPx, state.ViewportHeight * dpi) - guideTopY;
            for (int g = 0; g < guides.Count && idx < targetBuffer.Length - 3; g++)
            {
                targetBuffer[idx++] = new GpuItemInstance
                {
                    Bounds = new Vector4(guides[g], guideTopY, guides[g], guideH),
                    BodyColor = new Vector4(1.0f, 0.74f, 0.10f, 1.0f),
                    ItemState = new Vector4(0, 0, 30.0f, 0),
                    Display = new Vector4(1.0f, 0, 0, 0),
                };
            }

            int playheadFrame = state.IsScrubbing
                ? state.PlayheadFramePreview
                : state.Timeline.PlayheadPosition;
            // Buzz offset (logical px -> frames); 0 except while Playhead.Buzz() is running
            float playhead = playheadFrame + state.PlayheadOffsetPx / zoom;

            // Normal cyan, blended toward red while Playhead.Buzz() is running
            float alert = Math.Clamp(state.PlayheadAlert, 0.0f, 1.0f);
            var playheadColor = Vector4.Lerp(
                new Vector4(0.04f, 0.71f, 0.83f, 1.0f),
                new Vector4(0.94f, 0.27f, 0.27f, 1.0f),
                alert
            );
            // The cap lives in the bottom of the ruler, below the timecode labels,
            // so it never covers a timestamp. The needle starts where the cap starts to taper (same colour => no seam).
            float capHeight = MathF.Floor(14.0f * dpi);
            float capTopY = rulerHeightPx - capHeight;
            float needleTopY = MathF.Floor(capTopY + capHeight * 0.50f);
            float needleHeight =
                Math.Max(totalTimelineHeightPx, state.ViewportHeight * dpi) - needleTopY;

            targetBuffer[idx++] = new GpuItemInstance
            {
                Bounds = new Vector4(playhead, needleTopY, playhead, needleHeight),
                BodyColor = playheadColor,
                ItemState = new Vector4(0, 0, 30.0f, 0),
                Display = new Vector4(1.0f, 0, 0, 0),
            };

            targetBuffer[idx++] = new GpuItemInstance
            {
                Bounds = new Vector4(playhead, capTopY, playhead, capHeight),
                BodyColor = playheadColor,
                ItemState = new Vector4(0, 0, 37.0f, 0),
                Display = new Vector4(1.0f, 0, 0, 0),
            };
        }

        return idx;
    }

    // Soft blue-white (stronger blue in the light theme): distinct from the cyan playhead, the amber snap guides and every clip / marker label colour.
    private static Vector4 WorkAreaColor => TimelinePalette.WorkArea;

    /// <summary>Fixed distance (logical px) between the bottom of a timecode label and the top of the major tick under it.</summary>
    private const float LabelToTickGapLogical = 4.0f;

    /// <summary>
    /// Draws the work area (In / Out points) :
    ///   * a "[" flag at In and a "]" flag at Out at the bottom of the ruler (serifs point into the area),
    ///   * when both are set: a strip joining the two flags along the bottom of the ruler plus a faint tint over the ruler,
    ///   * a thin line down through the lanes at each point (Out is exclusive: its line sits on the left edge of frame Out).
    /// With only one point set only that flag + line are drawn: the other end is undefined, so no range is implied.
    /// When both are set, everything outside the area (ruler and lanes) is also dimmed slightly.
    /// Instances emitted: up to 8.
    /// </summary>
    private static void AppendWorkArea(
        TimelineViewState state,
        GpuItemInstance[] buffer,
        ref int idx,
        float rulerHeightPx,
        float dividerHeightPx,
        float laneBottomPx,
        float dpi,
        float minVisibleFrame,
        float maxVisibleFrame
    )
    {
        int? wIn = state.Timeline.WorkAreaIn;
        int? wOut = state.Timeline.WorkAreaOut;
        if (wIn == null && wOut == null)
            return;
        if (idx > buffer.Length - 8)
            return;

        // Bottom edge of the ruler's content area (just above the divider line)
        float rulerContentBottomY = rulerHeightPx - dividerHeightPx;
        // Must match "serifT" in the item 39 fragment shader
        float serifPx = Math.Max(1.0f, MathF.Floor(WorkAreaSerifPx * dpi));
        float flagH = Math.Max(2.0f * serifPx + 2.0f, MathF.Floor(14.0f * dpi));
        float flagTopY = rulerContentBottomY - flagH;
        float laneLineH = laneBottomPx - rulerHeightPx;

        // Range strip + ruler tint (only when the area is fully defined)
        if (wIn is int a && wOut is int b && b > a && b >= minVisibleFrame && a <= maxVisibleFrame)
        {
            // Clamp to the visible window so a huge area never becomes a huge quad
            float x0 = MathF.Max(a, minVisibleFrame);
            float x1 = MathF.Min(b, maxVisibleFrame);

            // Dim everything outside the work area (ruler + lanes). Drawn first so the range strip, flags and lines stay crisp.
            if (a > minVisibleFrame)
            {
                buffer[idx++] = new GpuItemInstance
                {
                    Bounds = new Vector4(minVisibleFrame, 0, a, laneBottomPx),
                    BodyColor = new Vector4(0, 0, 0, WorkAreaDimAlpha),
                    ItemState = new Vector4(0, 0, 38.0f, 0),
                    Display = new Vector4(1.0f, 0, 0, 0),
                };
            }
            if (b < maxVisibleFrame)
            {
                buffer[idx++] = new GpuItemInstance
                {
                    Bounds = new Vector4(b, 0, maxVisibleFrame, laneBottomPx),
                    BodyColor = new Vector4(0, 0, 0, WorkAreaDimAlpha),
                    ItemState = new Vector4(0, 0, 38.0f, 0),
                    Display = new Vector4(1.0f, 0, 0, 0),
                };
            }

            buffer[idx++] = new GpuItemInstance
            {
                Bounds = new Vector4(x0, 0, x1, rulerContentBottomY),
                BodyColor = new Vector4(WorkAreaColor.X, WorkAreaColor.Y, WorkAreaColor.Z, 0.10f),
                ItemState = new Vector4(0, 0, 38.0f, 0),
                Display = new Vector4(1.0f, 0, 0, 0),
            };

            buffer[idx++] = new GpuItemInstance
            {
                Bounds = new Vector4(x0, rulerContentBottomY - serifPx, x1, serifPx),
                BodyColor = new Vector4(WorkAreaColor.X, WorkAreaColor.Y, WorkAreaColor.Z, 0.90f),
                ItemState = new Vector4(0, 0, 38.0f, 0),
                Display = new Vector4(1.0f, 0, 0, 0),
            };
        }

        for (int k = 0; k < 2; k++)
        {
            bool isOut = k == 1;
            int? point = isOut ? wOut : wIn;
            if (point is not int frame || frame < minVisibleFrame || frame > maxVisibleFrame)
                continue;

            buffer[idx++] = new GpuItemInstance
            {
                Bounds = new Vector4(frame, rulerHeightPx, frame, laneLineH),
                BodyColor = new Vector4(WorkAreaColor.X, WorkAreaColor.Y, WorkAreaColor.Z, 0.55f),
                ItemState = new Vector4(0, 0, 30.0f, 0),
                Display = new Vector4(1.0f, 0, 0, 0),
            };

            buffer[idx++] = new GpuItemInstance
            {
                Bounds = new Vector4(frame, flagTopY, frame, flagH),
                BodyColor = WorkAreaColor,
                ItemState = new Vector4(0, 0, 39.0f, isOut ? 1.0f : 0.0f),
                Display = new Vector4(1.0f, 0, 0, 0),
            };
        }
    }

    // Thickness (logical px) of the bracket serifs and of the strip joining them
    private const float WorkAreaSerifPx = 3.0f;

    // Black overlay strength for the area outside a fully defined work area
    private const float WorkAreaDimAlpha = 0.28f;

    [ThreadStatic] private static Dictionary<SparkyEdit.AssetPanel.SequenceAsset, string?>? _sequenceWavePaths;

    /// <summary>The peak file behind a clip's waveform: an audio clip's own, or (a sequence clip) the key of the mixed peaks of the audio inside the sequence. Null = no waveform.</summary>
    private static string? WavePathOf(ClipViewState cv, Dictionary<SparkyEdit.AssetPanel.SequenceAsset, string?> sequencePaths)
    {
        Clip c = cv.Model;
        if (c.Type == ClipType.Audio && c.Asset is not SparkyEdit.AssetPanel.SequenceAsset)
            return string.IsNullOrEmpty(cv.PeakFilePath) ? null : cv.PeakFilePath;

        // A sequence clip, or the audio clip that carries a sequence's sound
        if (c.Type is ClipType.Sequence or ClipType.Audio && c.Asset is SparkyEdit.AssetPanel.SequenceAsset sequence)
        {
            // A sequence clip is picture only (silent, linked or not): only the audio clip of a sequence shows a waveform
            if (c.Type == ClipType.Sequence)
                return null;

            if (!sequencePaths.TryGetValue(sequence, out string? path))
                sequencePaths[sequence] = path = SequenceWaveforms.PathFor(sequence);
            return path;
        }
        return null;
    }

    private static int GetAdaptiveStep(float zoom, int fps, float minLabelSpacing)
    {
        int[] steps =
        [
            1, 2, 5, 10, 15,
            fps, fps * 2, fps * 5, fps * 10, fps * 15, fps * 30,
            fps * 60, fps * 120, fps * 300, fps * 600, fps * 900, fps * 1800, fps * 3600,
        ];

        for (int i = 0; i < steps.Length; i++)
        {
            if (steps[i] * zoom >= minLabelSpacing)
                return steps[i];
        }

        int maxStep = steps[^1];
        int mult = (int)MathF.Ceiling(minLabelSpacing / (maxStep * zoom));
        return maxStep * Math.Max(1, mult);
    }

    private static int GetSubdivisions(int step, float zoom)
    {
        float majorSpacing = step * zoom;
        if (majorSpacing >= 200.0f)
            return (step % 10 == 0) ? 10 : ((step % 5 == 0) ? 5 : ((step % 2 == 0) ? 2 : 1));
        if (majorSpacing >= 100.0f)
            return (step % 5 == 0) ? 5 : ((step % 2 == 0) ? 2 : 1);
        if (majorSpacing >= 50.0f && step % 2 == 0)
            return 2;

        return 1;
    }

    private static (Vector4 Body, Vector4 Header) ResolveColors(LabelColor? label, ClipType type)
    {
        LabelColor resolved =
            label
            ?? type switch
            {
                ClipType.Video => LabelColor.Sky,
                ClipType.Audio => LabelColor.Green,
                ClipType.Image => LabelColor.Pink,
                ClipType.Text => LabelColor.Orange,
                ClipType.ThreeD => LabelColor.Purple,
                ClipType.Adjustment => LabelColor.Amber,
                ClipType.Sequence => LabelColor.Teal,
                ClipType.Project => LabelColor.Indigo,
                ClipType.Vector => LabelColor.Lime,
                ClipType.Particles => LabelColor.Emerald,
                ClipType.Custom => LabelColor.Magenta,
                ClipType.Template => LabelColor.Cyan,
                _ => LabelColor.Blue,
            };

        return resolved switch
        {
            LabelColor.Sky => (new(0.06f, 0.22f, 0.35f, 1f), new(0.14f, 0.55f, 0.85f, 1f)),
            LabelColor.Green => (new(0.08f, 0.26f, 0.15f, 1f), new(0.16f, 0.65f, 0.38f, 1f)),
            LabelColor.Pink => (new(0.28f, 0.10f, 0.20f, 1f), new(0.85f, 0.25f, 0.55f, 1f)),
            LabelColor.Orange => (new(0.30f, 0.16f, 0.06f, 1f), new(0.88f, 0.45f, 0.18f, 1f)),
            LabelColor.Purple => (new(0.18f, 0.10f, 0.32f, 1f), new(0.55f, 0.38f, 0.88f, 1f)),
            LabelColor.Yellow => (new(0.28f, 0.22f, 0.05f, 1f), new(0.82f, 0.68f, 0.10f, 1f)),
            LabelColor.Red => (new(0.32f, 0.08f, 0.08f, 1f), new(0.88f, 0.22f, 0.22f, 1f)),
            LabelColor.Amber => (new(0.38f, 0.24f, 0.08f, 1f), new(0.92f, 0.62f, 0.14f, 1f)),
            LabelColor.Lime => (new(0.18f, 0.28f, 0.06f, 1f), new(0.50f, 0.78f, 0.12f, 1f)),
            LabelColor.Emerald => (new(0.06f, 0.26f, 0.18f, 1f), new(0.10f, 0.70f, 0.45f, 1f)),
            LabelColor.Teal => (new(0.06f, 0.24f, 0.24f, 1f), new(0.10f, 0.65f, 0.65f, 1f)),
            LabelColor.Cyan => (new(0.05f, 0.24f, 0.30f, 1f), new(0.10f, 0.68f, 0.82f, 1f)),
            LabelColor.Blue => (new(0.08f, 0.18f, 0.38f, 1f), new(0.22f, 0.48f, 0.90f, 1f)),
            LabelColor.Indigo => (new(0.12f, 0.14f, 0.36f, 1f), new(0.38f, 0.42f, 0.88f, 1f)),
            LabelColor.Magenta => (new(0.28f, 0.08f, 0.28f, 1f), new(0.82f, 0.22f, 0.82f, 1f)),
            LabelColor.Brown => (new(0.24f, 0.15f, 0.06f, 1f), new(0.60f, 0.38f, 0.12f, 1f)),
            _ => (new(0.08f, 0.22f, 0.35f, 1f), new(0.14f, 0.55f, 0.85f, 1f)),
        };
    }
}