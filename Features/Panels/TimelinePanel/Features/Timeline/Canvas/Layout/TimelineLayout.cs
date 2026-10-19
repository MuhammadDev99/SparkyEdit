namespace SparkyEdit.TimelinePanel.Features;

using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

public sealed class TimelineLayout
{
    /// <summary>
    /// Ruler height: timecode labels (y 6..22), playhead cap (y 24..40) and ticks (bottom 12) are laid out for a 40px ruler (the bottom 40 of it); keep in sync with the sidebar rows.
    /// Must equal the blueprint sidebar's playhead-time row + ruler row (25 + 25) so the lanes line up with the track headers.
    /// </summary>
    public const float RulerHeightLogical = 50.0f;

    /// <summary>
    /// Empty strip between the ruler and the top track (one default track tall). It scrolls with the tracks and is
    /// plain empty lane space: a marquee can start in it, so a clip that fills the top track no longer blocks that.
    /// Keep in sync with the headers column (<c>TimelinePanel</c> offsets its header stacks by the same amount).
    /// </summary>
    public static float TopPaddingLogical => (float)Config.DefaultTrackHeight;

    // Marker flag hit zone (logical px): the drawn flag is 11 wide x 10 tall at the bottom of the ruler; a little slack makes it easy to grab.
    private const float MarkerFlagHitHeight = 12.0f;
    private const float MarkerFlagHitHalfWidth = 6.0f;
    public const float HeaderHeightLogical = 18.0f;

    public struct TrackGeometry
    {
        public Track Model;
        public float TopY;
        public float Height;
        public float BottomY => TopY + Height;
    }

    /// <summary>A track that only exists while a clip drag hovers over it (the Move creates it on release).</summary>
    public struct PreviewTrackGeometry
    {
        public int Index;
        public float TopY;
        public float Height;
        public float BottomY => TopY + Height;
    }

    private readonly List<TrackGeometry> _tracks = [];
    private readonly List<PreviewTrackGeometry> _previewTracks = [];
    private readonly Dictionary<Track, int> _trackIndexMap = new();

    public float TotalHeight { get; private set; } = RulerHeightLogical;
    public IReadOnlyList<TrackGeometry> Tracks => _tracks;

    /// <summary>Preview-only tracks, top (highest index) first. They sit above <see cref="Tracks"/>.</summary>
    public IReadOnlyList<PreviewTrackGeometry> PreviewTracks => _previewTracks;

    /// <summary>
    /// Total height of the preview-only tracks. Every real track in <see cref="Tracks"/> is shifted down by this
    /// much while a drag hovers above the top track.
    /// </summary>
    public float PreviewHeight { get; private set; }

    public void Recompute(TimelineViewState state)
    {
        _tracks.Clear();
        _previewTracks.Clear();
        _trackIndexMap.Clear();
        PreviewHeight = 0f;

        int count = state.Tracks.Count;
        if (count == 0)
        {
            TotalHeight = RulerHeightLogical + TopPaddingLogical;
            return;
        }

        float trackAreaTop = RulerHeightLogical + TopPaddingLogical;
        float currentY = trackAreaTop;

        // Preview-only tracks stack above the real ones (highest index first), at the default height
        int extra = Math.Clamp(state.PreviewExtraTracks, 0, Math.Max(0, Core.Limits.TrackCount - count));
        float previewTrackHeight = (float)Config.DefaultTrackHeight;
        for (int k = 0; k < extra; k++)
        {
            _previewTracks.Add(
                new PreviewTrackGeometry
                {
                    Index = count + extra - 1 - k,
                    TopY = currentY,
                    Height = previewTrackHeight,
                }
            );
            currentY += previewTrackHeight;
        }

        PreviewHeight = currentY - trackAreaTop;

        // Tracks stack top-to-bottom from highest index (TN) down to T1
        for (int i = count - 1; i >= 0; i--)
        {
            var tv = state.Tracks[i];
            float h = (float)tv.Height;

            _tracks.Add(
                new TrackGeometry
                {
                    Model = tv.Model,
                    TopY = currentY,
                    Height = h,
                }
            );

            _trackIndexMap[tv.Model] = _tracks.Count - 1;
            currentY += h;
        }

        TotalHeight = currentY;
    }

    public int GetTrackIndex(Track track) =>
        _trackIndexMap.TryGetValue(track, out int idx) ? idx : -1;

    public bool TryGetTrackGeometry(Track track, out TrackGeometry geometry)
    {
        int idx = GetTrackIndex(track);
        if (idx >= 0 && idx < _tracks.Count)
        {
            geometry = _tracks[idx];
            return true;
        }

        geometry = default;
        return false;
    }

    /// <summary>Geometry of a preview-only track by track index (an index past the last real track).</summary>
    public bool TryGetPreviewTrack(int trackIndex, out float topY, out float height)
    {
        for (int i = 0; i < _previewTracks.Count; i++)
        {
            if (_previewTracks[i].Index == trackIndex)
            {
                topY = _previewTracks[i].TopY;
                height = _previewTracks[i].Height;
                return true;
            }
        }

        topY = 0f;
        height = 0f;
        return false;
    }

    public float TrackIndexToLocalY(int trackIndex)
    {
        if (TryGetPreviewTrack(trackIndex, out float previewTop, out _))
            return previewTop;

        for (int i = 0; i < _tracks.Count; i++)
        {
            if (_tracks[i].Model.Index == trackIndex)
                return _tracks[i].TopY;
        }

        if (trackIndex >= 0 && trackIndex < _tracks.Count)
            return _tracks[trackIndex].TopY;

        return RulerHeightLogical;
    }

    /// <summary>
    /// Track under a content-space Y. The Y is interpreted in the layout WITHOUT preview-only tracks (the pointer
    /// maths of a clip drag must not depend on the tracks that drag itself is adding, or it would feed back).
    /// </summary>
    public int LocalYToTrackIndex(float localY)
    {
        // The real tracks are currently shifted down by the preview tracks; undo that
        localY += PreviewHeight;

        if (localY < RulerHeightLogical)
            return -1;

        // The empty strip above the top track counts as the top track
        if (_tracks.Count > 0 && localY < _tracks[0].TopY)
            return _tracks[0].Model.Index;

        for (int i = 0; i < _tracks.Count; i++)
        {
            var g = _tracks[i];
            if (localY >= g.TopY && localY < g.BottomY)
                return g.Model.Index;
        }

        return _tracks.Count > 0 ? _tracks[^1].Model.Index : -1;
    }

    public TimelineCanvasHit HitTest(float localX, float localY, TimelineViewState state)
    {
        float frameFloat = state.Zoom > 0.0f ? (localX + state.ScrollOffsetX) / state.Zoom : 0.0f;
        int frame = Math.Max(0, (int)Math.Round(frameFloat));

        // 0. Marker flags (bottom of the ruler) win over the playhead scrub. Only the flag is grabbable, not the lane line.
        if (localY < RulerHeightLogical && localY >= RulerHeightLogical - MarkerFlagHitHeight)
        {
            Marker? best = null;
            float bestDx = MarkerFlagHitHalfWidth;
            List<Marker> markers = state.Timeline.Markers;
            for (int i = 0; i < markers.Count; i++)
            {
                float dx = MathF.Abs(localX - (markers[i].Start * state.Zoom - state.ScrollOffsetX));
                if (dx <= bestDx)
                {
                    best = markers[i]; // ties go to the later one (the one drawn on top)
                    bestDx = dx;
                }
            }

            if (best != null)
            {
                return new TimelineCanvasHit
                {
                    TargetType = CanvasHitTargetType.Marker,
                    Frame = frame,
                    LocalX = localX,
                    LocalY = localY,
                    MarkerHit = new MarkerHit(best),
                };
            }
        }

        // 1. Ruler Hit (Pinned at top, unaffected by vertical scrolling)
        if (localY < RulerHeightLogical)
        {
            return new TimelineCanvasHit
            {
                TargetType = CanvasHitTargetType.Ruler,
                Frame = frame,
                LocalX = localX,
                LocalY = localY,
            };
        }

        // Apply vertical scroll offset to reach track coordinates
        float scrolledTrackY = localY + state.ScrollOffsetY;

        // 2. Resolve Track under cursor
        int geomIdx = -1;
        for (int i = 0; i < _tracks.Count; i++)
        {
            var g = _tracks[i];
            if (scrolledTrackY >= g.TopY && scrolledTrackY < g.BottomY)
            {
                geomIdx = i;
                break;
            }
        }

        if (geomIdx < 0)
        {
            return new TimelineCanvasHit
            {
                TargetType = CanvasHitTargetType.None,
                Frame = frame,
                LocalX = localX,
                LocalY = localY,
            };
        }

        var trackGeom = _tracks[geomIdx];
        var track = trackGeom.Model;

        Track GetEffectiveClipTrack(Clip clip)
        {
            for (int k = state.Clips.Count - 1; k >= 0; k--)
            {
                var cv = state.Clips[k];
                if (cv.Model == clip && cv.IsPreview && !cv.IsDuplicatePreview && cv.IsDragging)
                {
                    if (
                        cv.TrackIndexPreview >= 0
                        && cv.TrackIndexPreview < state.Timeline.Tracks.Count
                    )
                    {
                        return state.Timeline.Tracks[cv.TrackIndexPreview];
                    }
                }
            }
            return clip.Track;
        }

        (int Start, int End) GetClipFrames(Clip clip)
        {
            for (int k = state.Clips.Count - 1; k >= 0; k--)
            {
                var cv = state.Clips[k];
                if (cv.Model == clip && cv.IsPreview && !cv.IsDuplicatePreview)
                    return (cv.StartFramePreview, cv.EndFramePreview);
            }
            return (clip.Start, clip.End);
        }

        // 3-5. Everything under the pointer is resolved independently, so the result carries ALL hits at once.
        //      TargetType is the single "primary" one that a press / drag acts on:
        //        transition edge or hotspot > clip > gap > track lane.
        //      A transition BODY is click-through: it is still reported in TransitionHit (debug / hover), but it never
        //      wins, so clips underneath can be hovered, selected, moved and trimmed through it.
        var transitionResult = ProbeTransition();
        var clipResult = ProbeClip();

        Gap? gap = clipResult == null ? TimelineEditor.Gaps.GetAt(track, frame) : null;

        bool transitionIsPrimary = transitionResult is { } tp && tp.Type != CanvasHitTargetType.TransitionBody;

        CanvasHitTargetType primary =
            transitionIsPrimary ? transitionResult!.Value.Type
            : clipResult?.Type
            ?? (gap != null ? CanvasHitTargetType.Gap : CanvasHitTargetType.TrackLane);

        return new TimelineCanvasHit
        {
            TargetType = primary,
            Frame = frame,
            LocalX = localX,
            LocalY = localY,
            ClipHit = clipResult?.Hit,
            TransitionHit = transitionResult?.Hit,
            TrackLaneHit = new TrackLaneHit(track),
            Gap = gap,
        };

        // ---------------------------------------------------------------------
        // Transition under the pointer (body / hotspot / left or right edge)
        // ---------------------------------------------------------------------
        (CanvasHitTargetType Type, TransitionHit Hit)? ProbeTransition()
        {
            for (int i = 0; i < state.Transitions.Count; i++)
            {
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

                Track? trTrack = attachedClip != null ? GetEffectiveClipTrack(attachedClip) : tr.Track;

                if (trTrack != track)
                    continue;

                int leftDur = tv.IsPreview ? tv.LeftDurationPreview : tr.LeftDuration;
                int rightDur = tv.IsPreview ? tv.RightDurationPreview : tr.RightDuration;

                int startF;
                int endF;

                if (tr.Type == TransitionType.Head)
                {
                    var (rStart, _) = tr.ClipRight != null ? GetClipFrames(tr.ClipRight) : (0, 0);
                    startF = rStart - leftDur;
                    endF = rStart + rightDur;
                }
                else
                {
                    var (_, lEnd) = tr.ClipLeft != null ? GetClipFrames(tr.ClipLeft) : (0, 0);
                    startF = lEnd - leftDur;
                    endF = lEnd + rightDur;
                }

                if (frameFloat >= startF && frameFloat <= endF)
                {
                    float clipH = Math.Clamp(
                        trackGeom.Height * 0.88f,
                        HeaderHeightLogical,
                        trackGeom.Height
                    );
                    float clipTop = trackGeom.TopY + (trackGeom.Height - clipH) * 0.5f;
                    bool fullH = trackGeom.Height < 42.0f;

                    float transTop = fullH ? clipTop : clipTop + HeaderHeightLogical;
                    float transBottom = clipTop + clipH;
                    float transH = transBottom - transTop;

                    if (scrolledTrackY < transTop || scrolledTrackY > transBottom)
                        continue;

                    float dur = Math.Max(1, endF - startF);
                    float transW = dur * state.Zoom;
                    float edgeThreshold =
                        Math.Min(16.0f, transW * 0.40f) / Math.Max(0.0001f, state.Zoom);

                    if (
                        tr.Type is TransitionType.Tail or TransitionType.Between
                        && MathF.Abs(frameFloat - startF) <= edgeThreshold
                    )
                    {
                        return (
                            CanvasHitTargetType.TransitionLeftEdge,
                            new TransitionHit
                            {
                                Transition = tr,
                                Edge = TransitionEdge.Left,
                                EdgeZone = frameFloat < startF ? EdgeZone.Left : EdgeZone.Right,
                            }
                        );
                    }

                    if (
                        tr.Type is TransitionType.Head or TransitionType.Between
                        && MathF.Abs(frameFloat - endF) <= edgeThreshold
                    )
                    {
                        return (
                            CanvasHitTargetType.TransitionRightEdge,
                            new TransitionHit
                            {
                                Transition = tr,
                                Edge = TransitionEdge.Right,
                                EdgeZone = frameFloat < endF ? EdgeZone.Left : EdgeZone.Right,
                            }
                        );
                    }

                    float normY = transH > 0 ? (scrolledTrackY - transTop) / transH : 0.5f;
                    float normX = dur > 0 ? (frameFloat - startF) / dur : 0.5f;

                    bool inHotspotY = normY >= (5.0f / 18.0f) && normY <= (13.0f / 18.0f);
                    float hsMinX = tr.Type == TransitionType.Head ? (4.0f / 12.0f) : 0.0f;
                    float hsMaxX = tr.Type == TransitionType.Tail ? (8.0f / 12.0f) : 1.0f;
                    bool inHotspotX = normX >= hsMinX && normX <= hsMaxX;

                    return (
                        (inHotspotY && inHotspotX)
                            ? CanvasHitTargetType.TransitionHotspot
                            : CanvasHitTargetType.TransitionBody,
                        new TransitionHit
                        {
                            Transition = tr,
                            IsOverHotspot = inHotspotY && inHotspotX,
                        }
                    );
                }
            }

            return null;
        }

        // ---------------------------------------------------------------------
        // Clip under the pointer (body / head edge / tail edge), regardless of a transition on top of it
        // ---------------------------------------------------------------------
        (CanvasHitTargetType Type, ClipHit Hit)? ProbeClip()
        {
            var clips = track.Clips;
            int low = 0,
                high = clips.Count - 1;
            int clipIdx = -1;

            while (low <= high)
            {
                int mid = (low + high) / 2;
                var c = clips[mid];
                if (frameFloat >= c.Start && frameFloat <= c.End)
                {
                    clipIdx = mid;
                    break;
                }
                if (frameFloat < c.Start)
                    high = mid - 1;
                else
                    low = mid + 1;
            }

            if (clipIdx < 0)
                return null;

            var clip = clips[clipIdx];
            // 8 px wide grab zone per edge, but never more than 10% of the clip's width: on a small clip the two zones
            // would otherwise eat the body and the clip could no longer be dragged
            float edgeThreshold = Math.Min(
                8.0f / Math.Max(0.0001f, state.Zoom),
                clip.Duration * MaxClipEdgeFraction
            );

            ClipEdge? edge = null;
            EdgeZone? zone = null;
            CanvasHitTargetType targetType = CanvasHitTargetType.ClipBody;

            if (!track.IsLocked)
            {
                if (frameFloat <= clip.Start + edgeThreshold)
                {
                    edge = ClipEdge.Head;
                    zone = frameFloat < clip.Start ? EdgeZone.Left : EdgeZone.Right;
                    targetType = CanvasHitTargetType.ClipHeadEdge;
                }
                else if (frameFloat >= clip.End - edgeThreshold)
                {
                    edge = ClipEdge.Tail;
                    zone = frameFloat < clip.End ? EdgeZone.Left : EdgeZone.Right;
                    targetType = CanvasHitTargetType.ClipTailEdge;
                }
            }

            return (targetType, new ClipHit { Clip = clip, Edge = edge, EdgeZone = zone });
        }
    }

    private const float MaxClipEdgeFraction = 0.10f; // max share of a clip's width used by each edge grab zone

    public void GetClipsInRect(CanvasRect rect, List<Clip> results, TimelineViewState state)
    {
        results.Clear();

        float minX = rect.MinX;
        float maxX = rect.MaxX;

        // The rect is canvas-local, but its Y range is NOT clamped to the visible lane area: after a vertical
        // scroll the anchor of a marquee can sit above / below the viewport, and the part of the band that has
        // scrolled out of view still covers those tracks. Clamping here would silently drop them (the pointer end is
        // already clamped by the caller), which made the selection depend on how far the view had scrolled.
        float minY = rect.MinY + state.ScrollOffsetY;
        float maxY = rect.MaxY + state.ScrollOffsetY;

        float minFrame = state.Zoom > 0.0f ? (minX + state.ScrollOffsetX) / state.Zoom : 0.0f;
        float maxFrame = state.Zoom > 0.0f ? (maxX + state.ScrollOffsetX) / state.Zoom : 0.0f;

        for (int i = 0; i < _tracks.Count; i++)
        {
            var g = _tracks[i];
            if (g.Model.IsLocked)
                continue;

            if (g.TopY >= maxY || g.BottomY <= minY)
                continue;

            var clips = g.Model.Clips;
            for (int c = 0; c < clips.Count; c++)
            {
                var clip = clips[c];
                if (clip.End >= minFrame && clip.Start <= maxFrame)
                {
                    results.Add(clip);
                }
            }
        }
    }
}