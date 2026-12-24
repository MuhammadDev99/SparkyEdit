namespace SparkyEdit.PlaybackPipeline.FrameScheduling;

using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TransitionControlsPanel;
using SparkyEdit.TransitionsPanel;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Where a clip is inside a transition at one frame. <paramref name="Progress"/> runs 0..1 over the transition. <paramref name="Incoming"/>: the clip is the one
/// arriving (the right clip of a Between transition, or the clip of a Head transition); false = the one leaving. <paramref name="HasPartner"/>: the clip on the other side
/// of a Between transition takes part too, so this one is not faded against the background (a transition shader reads <c>t.partner</c> for that).
/// </summary>
/// <remarks>
/// <paramref name="Seconds"/> / <paramref name="DurationSeconds"/> (Stage 03, pair transitions): seconds since the transition began and its whole length in seconds, at the timeline's frame rate (0 when unknown).
/// A pair shader sees them as <c>t.time</c> / <c>t.duration</c>.
/// </remarks>
public readonly record struct TransitionPhase(TransitionKind Kind, double Progress, bool Incoming, bool HasPartner, TransitionDefinition? Shader = null, int TransitionId = 0, TransitionSettings? Settings = null, double Seconds = 0.0, double DurationSeconds = 0.0, string? BakedSceneJson = null);

/// <summary>A clip that is visible at a timeline frame: a video clip (moment of the file to show) or an image clip (SourceSeconds = 0).</summary>
/// <remarks>
/// <paramref name="Parents"/> lists the sequence clips this layer is nested in, outermost first, each with the frame of ITS timeline at which it was
/// evaluated (needed to read the sequence clip's own keyframes). Null for a clip directly on the timeline being resolved.
/// <paramref name="Phase"/>: the transition this clip is in at this frame (null = none). A clip that is only here to be the other half of a transition
/// (the partner, shown from media beyond its own edge) is a layer too, and has a phase.
/// </remarks>
public readonly record struct ResolvedLayer(Clip Clip, Asset Asset, double SourceSeconds, IReadOnlyList<ParentClip>? Parents = null, TransitionPhase? Phase = null, double Fps = 0.0)
{
    public CustomClipRequest? Custom { get; init; }
    public IReadOnlyList<NestedAdjustment>? Adjustments { get; init; }

    /// <summary>A Speed Ramp adjustment layer above this layer re-times its media at this frame (see <see cref="ClipResolver.MediaTime"/>).</summary>
    public bool TimeWarped { get; init; }

    /// <summary>How many frames of media this layer advances per timeline frame because of the Speed Ramp adjustment layers above it (1 = real time). Scales what a temporal effect sees as "one frame earlier / later".</summary>
    public double TimeRate { get; init; } = 1.0;

    /// <summary>An adjustment layer above this layer carries an active Smooth Frames effect: the layer samples the AI-interpolated media like a clip with the effect on it would.</summary>
    public bool SmoothFramesFromAdjustment { get; init; }
}

/// <summary>
/// A sequence clip that contains a resolved layer, and the frame (in the timeline that holds the sequence clip) it was evaluated at.
/// <paramref name="Phase"/>: the transition of the sequence clip itself at that frame (null = none); it moves and fades everything inside the sequence together.
/// </summary>
public readonly record struct ParentClip(Clip Clip, int Frame, TransitionPhase? Phase = null);

/// <summary>An adjustment layer on a higher track inside a nested sequence that covers a resolved layer below it, with the sequence frame it was evaluated at.</summary>
public readonly record struct NestedAdjustment(Clip Clip, int Frame);

/// <summary>What the resolver found at one frame.</summary>
public sealed class ResolveResult
{
    /// <summary>Frames per second of the timeline that was resolved (30 when unknown): turns a frame into the seconds a shader effect sees.</summary>
    public double Fps { get; init; } = 30.0;

    /// <summary>Visible video / image clips, topmost first (a higher track number is on top). Clips inside nested sequences are included, at the place of their sequence clip.</summary>
    public List<ResolvedLayer> Layers { get; } = [];

    /// <summary>Visible clips that cannot be shown yet (vector...), topmost first.</summary>
    public List<Clip> Unsupported { get; } = [];

    /// <summary>
    /// Visible light clips (a Sun or Light asset on the timeline). They are not layers (nothing is drawn for them, so no decoder / picture belongs to them):
    /// <see cref="SparkyEdit.PlaybackPipeline.SceneComposition.SceneBuilder"/> turns them into the lights of the scene.
    /// </summary>
    public List<ResolvedLayer> Lights { get; } = [];

    /// <summary>
    /// Visible camera clips (a Camera asset on the timeline being resolved, nested sequences are ignored), topmost first. They are not layers either: nothing is drawn for them.
    /// <see cref="ActiveCamera"/> is the one that frames the scene.
    /// </summary>
    public List<ResolvedLayer> Cameras { get; } = [];

    /// <summary>Visible Sky clips (a Sky asset on the timeline being resolved; nested sequences are ignored). Not layers: <see cref="ActiveSky"/> is the one that paints the backdrop and the weather.</summary>
    public List<ResolvedLayer> Skies { get; } = [];

    /// <summary>The sky of this frame: the Sky clip on the HIGHEST track (a later start decides a tie), or null (a plain clear colour, no weather).</summary>
    public ResolvedLayer? ActiveSky
    {
        get
        {
            ResolvedLayer? best = null;
            foreach (ResolvedLayer sky in Skies)
            {
                if (best == null
                    || sky.Clip.TrackIndex > best.Value.Clip.TrackIndex
                    || (sky.Clip.TrackIndex == best.Value.Clip.TrackIndex && sky.Clip.Start > best.Value.Clip.Start))
                {
                    best = sky;
                }
            }
            return best;
        }
    }

    /// <summary>
    /// The camera that looks at the scene at this frame: the camera clip on the HIGHEST track (same rule as everything else on the timeline: higher is on top). Two camera clips
    /// that share a track and overlap (should not happen) are decided by the later start. Null = no camera clip: there is no default camera, so the 3D scene is not captured at all.
    /// </summary>
    public ResolvedLayer? ActiveCamera
    {
        get
        {
            ResolvedLayer? best = null;
            foreach (ResolvedLayer camera in Cameras)
            {
                if (best == null
                    || camera.Clip.TrackIndex > best.Value.Clip.TrackIndex
                    || (camera.Clip.TrackIndex == best.Value.Clip.TrackIndex && camera.Clip.Start > best.Value.Clip.Start))
                {
                    best = camera;
                }
            }
            return best;
        }
    }

    /// <summary>Adds what decides the lighting and the camera (which light / camera clips, their effects) to a signature hash.</summary>
    public void HashLightsInto(ref HashCode hash)
    {
        hash.Add(Cameras.Count);
        foreach (ResolvedLayer camera in Cameras)
        {
            hash.Add(camera.Clip);
            hash.Add(camera.Clip.Effects?.ContentHash ?? 0);
        }

        hash.Add(Skies.Count);
        foreach (ResolvedLayer sky in Skies)
        {
            hash.Add(sky.Clip);
            hash.Add(sky.Clip.Effects?.ContentHash ?? 0);
        }

        hash.Add(Lights.Count);
        hash.Add(SparkyEdit.PlaybackPipeline.SceneComposition.SceneSettings.Version); // the lighting options of the Scene Settings window
        foreach (ResolvedLayer light in Lights)
        {
            hash.Add(light.Clip);
            hash.Add(light.Clip.Effects?.ContentHash ?? 0);
            if (light.Parents != null)
            {
                foreach (ParentClip parent in light.Parents)
                {
                    hash.Add(parent.Clip);
                    hash.Add(parent.Clip.Effects?.ContentHash ?? 0);
                }
            }
        }
    }

    public ResolvedLayer? Top => Layers.Count > 0 ? Layers[0] : null;
}

/// <summary>
/// Works out which clips are visible at the playhead and which moment of the source file each one shows.
/// Pure logic (no decoder, no UI), so it is cheap to call on every scrub. Must run on the UI thread (it reads the editor's lists).
/// </summary>
public static class ClipResolver
{
    private const int MaxNesting = 8;

    /// <summary>
    /// Position inside the source, in timeline frames, that <paramref name="clip"/> shows at <paramref name="frame"/>.
    /// Speed and SourceIn are stored in timeline frames (SourceDuration = Duration * Speed), so no frame rate conversion happens here.
    /// A reversed clip plays the range SourceIn..SourceOut backwards: its first frame shows the last source frame.
    /// For a sequence clip the "source" is the nested timeline, so this is a frame of that timeline.
    /// A frame outside the clip shows its first / last picture (see <see cref="SourceFrameBeyond"/> for the media past the edge).
    /// </summary>
    public static double SourceFrameAt(Clip clip, int frame)
    {
        return SourceFrameOfOffset(clip, Math.Clamp(frame - clip.Start, 0, Math.Max(0, clip.Duration - 1)));
    }

    /// <summary>
    /// <see cref="SourceFrameAt"/> for a moment that can fall between two frames (a Speed Ramp adjustment layer above the clip reads it at warped times).
    /// <paramref name="extend"/>: a moment outside the clip keeps counting past its edges (the media beyond SourceIn / SourceOut) instead of showing the first / last picture.
    /// </summary>
    public static double SourceFrameAtTime(Clip clip, double frame, bool extend = false)
    {
        double offset = frame - clip.Start;
        return SourceFrameOfOffset(clip, extend ? offset : Math.Clamp(offset, 0.0, Math.Max(0, clip.Duration - 1)));
    }

    /// <summary>
    /// Same as <see cref="SourceFrameAt"/> but a frame outside the clip keeps counting: before the clip it reaches back past SourceIn, after it past SourceOut.
    /// That is the media a transition shows of the clip on the other side of the cut (the "handle"). Inside the clip both give the same value.
    /// </summary>
    public static double SourceFrameBeyond(Clip clip, int frame)
    {
        return SourceFrameOfOffset(clip, frame - clip.Start);
    }

    private static double SourceFrameOfOffset(Clip clip, double offset)
    {
        if (SpeedRamp.TryGetActive(clip, out EffectInstance rampInst))
        {
            double consumed = SpeedRamp.SourceOffsetAt(clip, rampInst, offset);
            return clip.IsReversed
                ? clip.SourceIn + Math.Max(0, clip.SourceDuration - 1) - consumed
                : clip.SourceIn + consumed;
        }

        double speed = clip.Speed > 0.0 ? clip.Speed : 1.0;

        return clip.IsReversed
            ? clip.SourceIn + (clip.Duration - 1 - offset) * speed
            : clip.SourceIn + offset * speed;
    }

    /// <summary>
    /// Same as <see cref="SourceFrameAt"/> but in seconds of the media file, kept inside the file when its length is known.
    /// <paramref name="beyond"/>: the frame may lie outside the clip (the partner of a transition), see <see cref="SourceFrameBeyond"/>.
    /// </summary>
    public static double SourceSecondsAt(Clip clip, int frame, double timelineFps, TimeSpan assetDuration, bool beyond = false)
        => SourceSecondsAtTime(clip, frame, timelineFps, assetDuration, beyond);

    /// <summary>
    /// <see cref="SourceSecondsAt"/> for a moment that can fall between two frames. <paramref name="extend"/>: read past the clip's edges like <paramref name="beyond"/> does (media beyond SourceIn / SourceOut),
    /// but the clip's own Posterize Time still applies. Used when a Speed Ramp adjustment layer above the clip makes the clip play faster than its length has room for.
    /// </summary>
    public static double SourceSecondsAtTime(Clip clip, double frame, double timelineFps, TimeSpan assetDuration, bool beyond = false, bool extend = false)
    {
        if (timelineFps <= 0.0)
            timelineFps = 30.0;

        if (!beyond && ClipEffects.TryGetPosterizeTime(clip, Math.Max(0, (int)Math.Floor(frame) - clip.Start), out double targetFps, out int phase) && targetFps > 0.0 && targetFps < timelineFps)
        {
            int step = Math.Max(1, (int)Math.Round(timelineFps / targetFps));
            frame = clip.Start + (Math.Floor((frame - clip.Start - phase) / step) * step) + phase;
        }

        double sourceFrame = SourceFrameAtTime(clip, frame, extend: beyond || extend);
        double seconds = Math.Max(0.0, sourceFrame / timelineFps);

        if (assetDuration > TimeSpan.Zero)
        {
            // A GIF clip longer than the GIF plays it again and again (every caller: preview, export, tracking, roto)
            if (GifMedia.IsGif(clip.Asset))
                seconds %= assetDuration.TotalSeconds;

            seconds = Math.Min(seconds, Math.Max(0.0, assetDuration.TotalSeconds - 0.001));
        }

        return seconds;
    }

    /// <summary>
    /// Stage 08 (temporal effects): what a clip's source plays per timeline frame, in SOURCE SECONDS and with its sign (a reversed clip walks the file backwards), and the range of source seconds the clip covers.
    /// Offset k of FetchAt is the picture the clip shows k frames away AS PLAYED: source second (current + k * step), clamped to [lo, hi] (the edge frame past the ends). Speed and SourceIn are in timeline frames,
    /// like <see cref="SourceFrameAt"/>. Pure: no editor, no GPU (the self test --fx-temporal-test and tests/test_temporal.py mirror it).
    /// </summary>
    public static (double Step, double Lo, double Hi) TemporalStep(Clip clip, double timelineFps)
    {
        if (timelineFps <= 0.0)
            timelineFps = 30.0;
        if (SpeedRamp.TryGetActive(clip, out _))
        {
            double firstRamp = clip.SourceIn;
            double lastRamp = clip.SourceIn + Math.Max(0, clip.SourceDuration - 1);
            double avgSpeed = clip.Duration > 0 ? (double)clip.SourceDuration / clip.Duration : 1.0;
            return ((clip.IsReversed ? -avgSpeed : avgSpeed) / timelineFps, firstRamp / timelineFps, lastRamp / timelineFps);
        }
        double speed = clip.Speed > 0.0 ? clip.Speed : 1.0;
        double first = clip.SourceIn;
        double last = clip.SourceIn + Math.Max(0, clip.Duration - 1) * speed;
        return ((clip.IsReversed ? -speed : speed) / timelineFps, first / timelineFps, last / timelineFps);
    }

    /// <summary>The source second that offset <paramref name="offset"/> (frames, may be negative) reads when the current frame shows <paramref name="seconds"/>.</summary>
    public static double TemporalSeconds(double seconds, int offset, double step, double lo, double hi)
        => Math.Clamp(seconds + offset * step, Math.Min(lo, hi), Math.Max(lo, hi));

    public static bool IsVisibleAt(Clip clip, int frame)
    {
        return clip.IsEnabled && frame >= clip.Start && frame < clip.End;
    }

    public static ResolveResult Resolve(Timeline timeline, int frame)
    {
        ResolveResult result = new() { Fps = timeline.FrameRate.ToFps() };
        ResolveInto(result, timeline, frame, 0, null);
        AttachWorldCameras(result, timeline, frame);
        return result;
    }

    /// <summary>
    /// Hands the application camera to every custom world that declared the "camera" input (see docs/ai/subsystems/custom-clip-contract.md). Only worlds directly on the timeline
    /// get it (a nested sequence has no camera of its own); a world without a camera clip, or one that did not ask, keeps rendering exactly as before.
    /// </summary>
    private static void AttachWorldCameras(ResolveResult result, Timeline timeline, int frame)
    {
        for (int i = 0; i < result.Layers.Count; i++)
        {
            ResolvedLayer layer = result.Layers[i];
            if (layer.Custom is not { } req || !req.Manifest.AcceptsInput("camera") || layer.Parents is { Count: > 0 })
                continue;

            CustomCameraPose? pose = SceneBuilder.WorldCameraOf(result, layer.Clip, layer.Asset, frame, timeline.Width, timeline.Height, req.Width, req.Height);
            if (pose != null)
                result.Layers[i] = layer with { Custom = req with { Camera = pose } };
        }
    }

    private static void ResolveInto(ResolveResult result, Timeline timeline, int frame, int depth, List<ParentClip>? parents, List<NestedAdjustment>? outerAdjustments = null, List<Clip>? outerTimeFx = null)
    {
        double fps = timeline.FrameRate.ToFps();
        List<NestedAdjustment>? adjustments = outerAdjustments;
        // Adjustment layers (higher tracks, met first) with a Posterize Time / Smooth Frames effect: they change WHEN the layers below them look at their media
        List<Clip>? timeFx = outerTimeFx;

        // Top track first: the first clip found is what the viewer shows
        for (int t = timeline.Tracks.Count - 1; t >= 0; t--)
        {
            Track track = timeline.Tracks[t];
            if (!track.IsEnabled)
                continue;

            foreach (Clip clip in track.Clips)
            {
                if (!IsVisibleAt(clip, frame))
                    continue;

                if (clip.Type == ClipType.Audio)
                    continue; // nothing to see

                // Inside a transition the clip on the other side of the cut takes part as well (shown from media beyond its own edge). Topmost first:
                // the incoming picture is listed before the outgoing one, so the renderer draws it over the outgoing one.
                if (TryGetTransition(track, clip, frame, fps, out TransitionPhase phase, out Clip? partner, out TransitionPhase partnerPhase))
                {
                    if (phase.Incoming)
                    {
                        Emit(result, timeline, fps, clip, frame, depth, parents, phase, ghost: false, ref adjustments, ref timeFx);
                        if (partner != null)
                            Emit(result, timeline, fps, partner, frame, depth, parents, partnerPhase, ghost: true, ref adjustments, ref timeFx);
                    }
                    else
                    {
                        if (partner != null)
                            Emit(result, timeline, fps, partner, frame, depth, parents, partnerPhase, ghost: true, ref adjustments, ref timeFx);
                        Emit(result, timeline, fps, clip, frame, depth, parents, phase, ghost: false, ref adjustments, ref timeFx);
                    }
                    continue;
                }

                Emit(result, timeline, fps, clip, frame, depth, parents, null, ghost: false, ref adjustments, ref timeFx);
            }
        }
    }

    /// <summary>
    /// Where <paramref name="clip"/> (visible at <paramref name="frame"/>) is inside a transition of its track, and the clip on the other side of the cut when
    /// that one takes part too (a Between transition whose other clip is a 2D clip as well). False when the clip is in no transition at this frame, or is not a
    /// 2D clip (see <see cref="TransitionOperations.CanTransition"/>: a clip switched to 3D keeps its transition in the project but plays none).
    /// </summary>
    private static bool TryGetTransition(Track track, Clip clip, int frame, double fps, out TransitionPhase phase, out Clip? partner, out TransitionPhase partnerPhase)
    {
        phase = default;
        partner = null;
        partnerPhase = default;

        List<Transition> transitions = track.Transitions;
        if (transitions.Count == 0 || !TransitionOperations.CanVideoTransition(clip))
            return false;

        for (int i = 0; i < transitions.Count; i++)
        {
            Transition tr = transitions[i];
            int total = tr.TotalDuration;
            if (tr.Asset is not TransitionAsset asset || total <= 0 || frame < tr.Start || frame >= tr.End)
                continue;

            // A text transition is no picture effect (nothing dissolves or slides over the cut): it is played by the text clip itself (see TextTransitions)
            if (asset.TextPresetId != null)
                continue;

            // The visible clip is the one of the transition that is on screen at this frame: the left one before the cut (it is leaving), the right one after it (arriving)
            bool leaving = ReferenceEquals(tr.ClipLeft, clip);
            bool arriving = ReferenceEquals(tr.ClipRight, clip);
            if (!leaving && !arriving)
                continue;

            Clip? other = leaving ? tr.ClipRight : tr.ClipLeft;
            bool hasPartner = tr.Type == TransitionType.Between && other != null && other.IsEnabled && TransitionOperations.CanVideoTransition(other);
            double progress = (frame - tr.Start) / (double)total;

            // What the user set on this transition (Transition Controls panel); while one of its fields is dragged, the value being dragged. The speed curve reshapes the progress.
            bool dragging = TransitionLivePreview.TryGet(tr.Id, out TransitionSettings? live);
            TransitionSettings? settings = dragging ? live : tr.Settings;
            // A scene transition (3D Shatter...) carries its baked mini-scene, made from the COMMITTED settings. While a field is dragged that bake is stale, and the renderer
            // would keep drawing it (it keys on the baked JSON, not on the parameters), so the drag would only show on release: leave it out and the renderer bakes from the
            // template with the values being dragged (same seed / duration / aspect as the commit bake, so the release does not change the picture).
            string? bakedScene = dragging ? null : tr.BakedSceneJson;
            if (settings?.Curve is { } curve)
                progress = curve.Ease(progress);

            // A shader or 3D scene transition (a .sptrans file) is drawn by the GPU: the phase carries it to the renderer
            TransitionDefinition? shader = TransitionLibrary.ShaderFor(asset);
            double seconds = fps > 0.0 ? (frame - tr.Start) / fps : 0.0;
            double durationSeconds = fps > 0.0 ? total / fps : 0.0;
            phase = new TransitionPhase(asset.Kind, progress, arriving, hasPartner, shader, tr.Id, settings, seconds, durationSeconds, bakedScene);
            if (hasPartner)
            {
                partner = other;
                partnerPhase = new TransitionPhase(asset.Kind, progress, !arriving, true, shader, tr.Id, settings, seconds, durationSeconds, bakedScene);
            }
            return true;
        }

        return false;
    }

    /// <summary>
    /// Adds what <paramref name="clip"/> contributes at <paramref name="frame"/> to the result. <paramref name="ghost"/>: the clip is not on the timeline at this frame, it is
    /// only the other half of a transition, so it is drawn from the media beyond its edge and never reported as unsupported.
    /// </summary>
    /// <summary>
    /// The (possibly fractional) timeline frame a layer reads its media at, once the time effects of the adjustment layers above it are applied, topmost layer first. Only the media moves in time:
    /// the layer's own start, length, transform and effects keep running on the real frame.
    /// <para>Posterize Time: the frame is held for whole steps counted from the start of the adjustment layer, the same rule as a Posterize Time on the clip itself (see <see cref="SourceSecondsAtTime"/>).</para>
    /// <para>Speed Ramp: the frame is replaced by <c>layer.Start + warp(frame - layer.Start)</c> (see <see cref="SpeedRamp.WarpLocalFrame"/>). Non-destructive: nothing on the clips below is changed, and with the layer gone the frame is untouched.</para>
    /// </summary>
    private static double MediaTime(List<Clip>? timeFx, int frame, double timelineFps)
    {
        double time = frame;
        if (timeFx == null || timelineFps <= 0.0)
            return time;

        for (int i = 0; i < timeFx.Count; i++)
        {
            Clip adj = timeFx[i];
            if (ClipEffects.TryGetPosterizeTime(adj, Math.Max(0, (int)Math.Floor(time) - adj.Start), out double targetFps, out int phase) && targetFps > 0.0 && targetFps < timelineFps)
            {
                int step = Math.Max(1, (int)Math.Round(timelineFps / targetFps));
                time = adj.Start + (Math.Floor((time - adj.Start - phase) / step) * step) + phase;
            }

            if (SpeedRamp.TryGetWarp(adj, out EffectInstance ramp))
                time = adj.Start + SpeedRamp.WarpLocalFrame(adj, ramp, time - adj.Start);
        }

        return time;
    }

    private static bool AnyWarp(List<Clip>? timeFx)
    {
        if (timeFx == null)
            return false;
        for (int i = 0; i < timeFx.Count; i++)
        {
            if (SpeedRamp.TryGetWarp(timeFx[i], out _))
                return true;
        }
        return false;
    }

    private static bool AnySmoothFrames(List<Clip>? timeFx)
    {
        if (timeFx == null)
            return false;
        for (int i = 0; i < timeFx.Count; i++)
        {
            if (ClipEffects.HasActiveSmoothFrames(timeFx[i]))
                return true;
        }
        return false;
    }

    private static void Emit(ResolveResult result, Timeline timeline, double fps, Clip clip, int frame, int depth, List<ParentClip>? parents, TransitionPhase? phase, bool ghost, ref List<NestedAdjustment>? adjustments, ref List<Clip>? timeFx)
    {
        // The media of a layer under a Posterize Time / Smooth Frames adjustment layer (a transition partner is shown from beyond its edge and is left alone, like with the clip's own Posterize Time)
        double mediaTime = ghost ? frame : MediaTime(timeFx, frame, fps);
        // A Speed Ramp adjustment layer above can make a clip play faster than its length has room for: it then reads the media past its edges (the handles) instead of freezing
        bool ramped = !ghost && AnyWarp(timeFx);
        bool smoothFromAdjustment = !ghost && AnySmoothFrames(timeFx);

        if (clip.Type == ClipType.Video && clip.Asset is VideoAsset video)
        {
            TimeSpan duration = video.Metadata?.Duration ?? TimeSpan.Zero;
            result.Layers.Add(new ResolvedLayer(clip, video, SourceSecondsAtTime(clip, mediaTime, fps, duration, beyond: ghost, extend: ramped), parents, phase, fps) { SmoothFramesFromAdjustment = smoothFromAdjustment, TimeWarped = ramped, TimeRate = ramped ? MediaTime(timeFx, frame + 1, fps) - mediaTime : 1.0 });
            if (adjustments != null)
                result.Layers[^1] = result.Layers[^1] with { Adjustments = adjustments };
        }
        else if (clip.Type == ClipType.Image && clip.Asset is ImageAsset image)
        {
            result.Layers.Add(new ResolvedLayer(clip, image, 0.0, parents, phase) { Adjustments = adjustments });
        }
        else if (clip.Type == ClipType.Particles && clip.Asset is ImageAsset { ParticleJson: not null } emitter)
        {
            // A particle emitter lives in time: it is drawn for the moment of the clip it is at. Its look is the clip's Particles effect (keyframable): a copy of the
            // emitter asset with those values, or the asset itself when they are the ones it carries
            double seconds = SourceSecondsAtTime(clip, mediaTime, fps, TimeSpan.Zero, beyond: ghost, extend: ramped);
            result.Layers.Add(new ResolvedLayer(clip, ParticleStyling.Resolve(emitter, clip, frame - clip.Start), seconds, parents, phase) { Adjustments = adjustments });
        }
        else if (clip.Type == ClipType.Custom && clip.Asset is CustomAsset custom && custom.Manifest != null)
        {
            double seconds = SourceSecondsAtTime(clip, mediaTime, fps, TimeSpan.Zero, beyond: ghost, extend: ramped);
            int localFrame = Math.Max(0, (int)Math.Round(seconds * custom.Manifest.Fps));
            var paramsObj = new Newtonsoft.Json.Linq.JObject();
            EffectDef def = custom.Manifest.ToEffectDef();
            int localTimelineFrame = Math.Max(0, frame - clip.Start);
            // A drag in Effect Controls writes nothing to the clip until it ends: show its live value so the picture follows the mouse
            EffectScrubSession? scrub = SessionManager.Instance.Current is EffectScrubSession es && es.Mask != Components.None && es.Effect == def.Ref && es.Clips.Any(c => c.Id == clip.Id) ? es : null;
            foreach (ParamDef p in def.Params)
            {
                ParamValue v = ClipEffects.Get(clip.Effects, def.Ref, p.Key, localTimelineFrame, p.Default);
                if (scrub != null && scrub.ParamKey == p.Key)
                {
                    ParamValue live = scrub.Preview;
                    if (scrub.PerClip == null || scrub.PerClip.TryGetValue(clip.Id, out live))
                        v = p.Clamp(v.With(live, scrub.Mask));
                }
                paramsObj[p.Key] = p.Kind switch
                {
                    ParamKind.Color => new Newtonsoft.Json.Linq.JArray(v.X, v.Y, v.Z, v.W),
                    ParamKind.Vector2 => new Newtonsoft.Json.Linq.JArray(v.X, v.Y),
                    ParamKind.Bool => v.AsBool,
                    ParamKind.Choice => (int)Math.Round(v.X),
                    _ => v.X,
                };
            }
            var req = new CustomClipRequest(custom.Manifest, localFrame, seconds, custom.Manifest.Fps, custom.Manifest.Width, custom.Manifest.Height, paramsObj);
            result.Layers.Add(new ResolvedLayer(clip, custom, seconds, parents, phase, fps) { Adjustments = adjustments, Custom = req });
        }
        else if (clip.Type == ClipType.Text && clip.Asset is TextAsset text)
        {
            // Text is a still picture (see TextRasterizer): a layer like an image, with nothing to decode over time
            // The look of the text at this frame (its Text effect, keyframable): a copy of the asset with those values, or the asset itself when the clip has no Text effect
            result.Layers.Add(new ResolvedLayer(clip, TextStyling.Resolve(text, clip, frame - clip.Start), 0.0, parents, phase) { Adjustments = adjustments });
        }
        else if (clip.Type == ClipType.Project && clip.Asset is ProjectAsset project)
        {
            // A project plays like a video: one flat picture of an isolated timeline (its own camera, sky and lights; see ProjectPlan). The moment of it to show is
            // worked out like a video's: Speed / SourceIn are in timeline frames, so the seconds are frames over THIS timeline's rate, and the project turns them into its own frames.
            // A project that would play itself (directly or through what is inside it) shows nothing and is reported as unsupported.
            if (project.Contains(timeline))
            {
                if (!ghost)
                    result.Unsupported.Add(clip);
                return;
            }

            TimeSpan length = project.Duration;
            result.Layers.Add(new ResolvedLayer(clip, project, SourceSecondsAtTime(clip, mediaTime, fps, length, beyond: ghost, extend: ramped), parents, phase) { Adjustments = adjustments, SmoothFramesFromAdjustment = smoothFromAdjustment });
        }
        else if (clip.Type == ClipType.Adjustment && clip.Asset is AdjustmentAsset adjustment)
        {
            // An adjustment layer has no picture: its effects are applied to everything drawn under it (see AdjustmentAsset). On the root timeline the renderer
            // meets it in track order among the 2D layers (SR_AddAdjustment). Inside a nested sequence it is scoped to the layers below it within that sequence.
            if (!ghost)
            {
                if (parents == null)
                    result.Layers.Add(new ResolvedLayer(clip, adjustment, 0.0, null, null));
                else
                    adjustments = adjustments == null ? [new NestedAdjustment(clip, frame)] : [.. adjustments, new NestedAdjustment(clip, frame)];

                // Posterize Time / Smooth Frames / Speed Ramp on the layer change the time of everything below it (the layers met after this one)
                if (clip.FxEnabled && clip.Effects != null && (ClipEffects.TryGetPosterizeTime(clip, Math.Max(0, frame - clip.Start), out _, out _) || ClipEffects.HasActiveSmoothFrames(clip) || SpeedRamp.TryGetWarp(clip, out _)))
                    timeFx = timeFx == null ? [clip] : [.. timeFx, clip];
            }
        }
        else if (clip.Type == ClipType.Template)
        {
            // Template clips never render pixels on their own; other clips inherit their effects live.
            return;
        }
        else if (ghost && clip.Type != ClipType.Sequence)
        {
            // A partner that cannot be drawn (vector: not rendered yet) just does not show
            return;
        }
        else if (clip.Type == ClipType.ThreeD && clip.Asset is PrimitiveAsset { Shape: PrimitiveShape.Camera })
        {
            // Only a camera on the timeline that is being resolved frames the scene. One inside a nested sequence has no scene of its own to frame
            // (its layers are flattened into the outer one), so it is skipped (not "unsupported": it is a fine clip, it just does nothing there).
            if (parents == null)
                result.Cameras.Add(new ResolvedLayer(clip, clip.Asset, 0.0, parents));
        }
        else if (clip.Type == ClipType.ThreeD && clip.Asset is PrimitiveAsset { Shape: PrimitiveShape.Sky })
        {
            // Like a camera: only on the timeline being resolved (a nested sequence has no scene of its own to put a sky behind)
            if (parents == null)
                result.Skies.Add(new ResolvedLayer(clip, clip.Asset, 0.0, parents));
        }
        else if (clip.Type == ClipType.ThreeD && clip.Asset is PrimitiveAsset { Shape: PrimitiveShape.Sun or PrimitiveShape.Light })
        {
            result.Lights.Add(new ResolvedLayer(clip, clip.Asset, 0.0, parents));
        }
        else if (clip.Type == ClipType.ThreeD && clip.Asset is PrimitiveAsset or ModelAsset)
        {
            result.Layers.Add(new ResolvedLayer(clip, clip.Asset, 0.0, parents) { Adjustments = adjustments });
        }
        else if (clip.Type == ClipType.Sequence && clip.Asset is SequenceAsset sequence)
        {
            if (depth >= MaxNesting || sequence.Contains(timeline))
            {
                if (!ghost)
                    result.Unsupported.Add(clip);
                return;
            }

            if (!RenderMode.IsThreeD(clip, Math.Max(0, frame - clip.Start)))
            {
                TimeSpan length = sequence.Duration;
                result.Layers.Add(new ResolvedLayer(clip, sequence, SourceSecondsAtTime(clip, mediaTime, fps, length, beyond: ghost, extend: ramped), parents, phase) { Adjustments = adjustments, SmoothFramesFromAdjustment = smoothFromAdjustment });
                return;
            }

            // 3D Sequence: flattened into the outer 3D scene so its Transform moves inner 2D/3D clips in depth (no transitions).
            int innerFrame = Math.Max(0, (int)Math.Floor(SourceFrameBeyond(clip, frame) + 1e-6));
            List<ParentClip> chain = parents == null ? [] : [.. parents];
            chain.Add(new ParentClip(clip, frame, null));
            ResolveInto(result, sequence.Timeline, innerFrame, depth + 1, chain, adjustments, timeFx);
        }
        else
        {
            result.Unsupported.Add(clip);
        }
    }
}
