namespace SparkyEdit.PlaybackPipeline.FrameScheduling;

using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>
/// Everything needed to draw ONE picture of a project clip (an isolated timeline played like a video), copied out of the editor on the UI thread like the rest of
/// <see cref="LayerSource"/>: the inner timeline resolved as its OWN root (so its camera, sky and lights count: that is what makes it a project and not a sequence),
/// its scene at the project's own resolution, and the sources of the inner layers. The draw thread renders it off screen and uses the result as the layer's picture
/// (see <see cref="LayerDecoder"/> and <c>ProjectTextureCache</c>).
/// </summary>
/// <param name="Signature">Hash of everything that decides the picture (the moment, the inner layers and their looks, the camera...). Equal signature = equal picture: the cache key.</param>
/// <param name="Cacheable">False when the inner scene holds something the signature cannot see (a text or a particle emitter being edited): such a picture is drawn again every time.</param>
public sealed record ProjectPlan(int AssetId, int Frame, RenderScene Scene, IReadOnlyList<LayerSource> Sources, int Width, int Height, int Signature, bool Cacheable)
{
    /// <summary>How many projects may sit inside each other (a project in a project in a project ...). Deeper ones are left out of the picture.</summary>
    public const int MaxDepth = 4;

    /// <summary>
    /// UI thread. The plan of <paramref name="project"/> at <paramref name="seconds"/> into it (the layer's SourceSeconds), or null when it cannot be drawn: no size, too deep,
    /// or it would play itself. <paramref name="exact"/>: export / capture (Auto Motion Blur waits for its measurement instead of using the last one).
    /// </summary>
    public static ProjectPlan? Build(SequenceAsset project, double seconds, bool exact, int depth, bool forceSmoothFrames = false, int outerDecoderOwner = 0, bool? preferProxy = null, bool? previewOnly = null)
    {
        bool useProxy = preferProxy ?? !exact;
        bool isPreview = previewOnly ?? !exact;
        Timeline timeline = project.Timeline;
        if (depth >= MaxDepth || timeline.Width <= 0 || timeline.Height <= 0)
            return null;

        // The project's own frame rate decides which of ITS frames is shown (a 24 fps project in a 30 fps timeline shows each of its frames for 1.25 timeline frames)
        double fps = Math.Max(1.0, timeline.FrameRate.ToFps());
        int last = Math.Max(0, project.DurationFrames - 1);
        int frame = Math.Clamp((int)Math.Floor(Math.Max(0.0, seconds) * fps + 1e-6), 0, last);
        double subFrameSec = forceSmoothFrames ? Math.Clamp(seconds - frame / fps, 0.0, 1.0 / fps) : 0.0;

        ResolveResult resolved = ClipResolver.Resolve(timeline, frame);
        RenderScene scene;
        if (exact)
        {
            using (ContentMotionCache.Blocking())
                scene = SceneBuilder.Build(resolved, frame, timeline.Width, timeline.Height, null);
        }
        else
        {
            scene = SceneBuilder.Build(resolved, frame, timeline.Width, timeline.Height, null);
        }

        var sources = new List<LayerSource>(scene.Layers.Count);
        var hash = new HashCode();
        hash.Add(project.Id);
        hash.Add(frame);
        hash.Add(timeline.Width);
        hash.Add(timeline.Height);
        hash.Add(SceneSettings.Version);
        hash.Add(forceSmoothFrames);
        hash.Add(useProxy);
        resolved.HashLightsInto(ref hash);
        bool cacheable = true;

        foreach (RenderLayer layer in scene.Layers)
        {
            LayerSource source = LayerSource.From(layer.Source, preferProxy: useProxy, depth + 1, forceSmoothFrames, subFrameSec, outerDecoderOwner, previewOnly: isPreview);
            sources.Add(source);

            Clip clip = layer.Source.Clip;
            hash.Add(clip.Id);
            hash.Add(clip.Effects?.ContentHash ?? 0);
            hash.Add(clip.TemplateClipId ?? 0);
            if (ClipTemplates.Resolve(clip, frame) is { } tpl)
            {
                hash.Add(tpl.Id);
                hash.Add(tpl.Start);
                hash.Add(tpl.Duration);
                hash.Add(tpl.FxEnabled);
                hash.Add(tpl.Effects?.ContentHash ?? 0);
            }
            hash.Add(SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.SignatureOf(clip)); // a Link follows ANOTHER clip
            hash.Add(source.OriginalPath, StringComparer.OrdinalIgnoreCase);
            hash.Add(source.Seconds);
            hash.Add(layer.Opacity);
            hash.Add(layer.Model);
            hash.Add(layer.BlendMode);
            hash.Add(layer.Source.Asset.Id);
            if (layer.Source.Parents is { } parents)
            {
                foreach (ParentClip parent in parents)
                {
                    hash.Add(parent.Clip.Id);
                    hash.Add(parent.Clip.Effects?.ContentHash ?? 0);
                    hash.Add(SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.SignatureOf(parent.Clip));
                }
            }

            // A text / particle look is made from its asset at this frame: its content is not part of the hash, so it is never reused
            if (layer.Source.Asset is TextAsset || source.ParticleJson != null)
                cacheable = false;
            if (source.Project is { } inner)
            {
                hash.Add(inner.Signature);
                cacheable &= inner.Cacheable;
            }
        }

        // The environment (camera, lights, sky) is part of the picture too
        hash.Add(scene.Environment.Camera?.View ?? default);
        hash.Add(scene.Environment.Camera?.FovDegrees ?? 0.0);
        hash.Add(scene.Environment.Lights.Count);
        hash.Add(scene.Environment.Sky != null);

        return new ProjectPlan(project.Id, frame, scene, sources, timeline.Width, timeline.Height, hash.ToHashCode(), cacheable);
    }
}
