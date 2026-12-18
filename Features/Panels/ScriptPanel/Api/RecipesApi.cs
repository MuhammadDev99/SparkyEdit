namespace SparkyEdit.ScriptPanel.Api;

using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Linq;
using AssetCore = global::SparkyEdit.AssetPanel.Core;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>
/// Stage 09: ready-made looks that need several steps, each ONE undo step. <c>Sparky.Recipes.Disintegrate(clip, start, seconds, "dust")</c>: the clip turns into particles, <c>Assemble</c>: particles fly together into the clip.
/// Both put a Dissolve Front effect on the clip and a Picture particle emitter above it that is born ON the same line (same direction, seed, softness and timing), switch both to 3D and add a camera clip when the timeline has none.
/// </summary>
public sealed class RecipesApi
{
    private readonly TimelineApi _timeline;

    internal RecipesApi(TimelineApi timeline) => _timeline = timeline;

    // script name -> preset id (Particles/Picture/*.spparticle)
    private static string PresetOf(string preset) => (preset ?? "dust").Trim().ToLowerInvariant() switch
    {
        "dust" or "dust-snap" => "dust-snap",
        "embers" or "ember" or "ember-burn" => "ember-burn",
        "sparks" or "spark" or "spark-assemble" => "spark-assemble",
        _ => throw new ArgumentException($"preset must be \"dust\", \"embers\" or \"sparks\" (got '{preset}')."),
    };

    /// <summary>
    /// The clip dissolves into particles. <paramref name="start"/> (timeline seconds, inside the clip) is when the front starts, <paramref name="seconds"/> how long it takes to cross the picture, <paramref name="preset"/> "dust" (fine grey-brown ash that
    /// takes the picture's colours), "embers" (glowing, rising) or "sparks" (fast and bright), <paramref name="direction"/> degrees (0 = the front moves right, 90 = down, 180 = left, 270 = up).
    /// Adds the Dissolve Front effect to the clip (keyframed), a Picture particle clip on top and, if the timeline has no camera clip, a camera clip. Both clips are switched to 3D (look the same as before). One undo step. Returns the particle clip.
    /// </summary>
    public ClipHandle Disintegrate(ClipHandle clip, double start, double seconds = 2.0, string preset = "dust", double direction = 0)
        => Build(clip, start, seconds, preset, direction, assemble: false);

    /// <summary>The same backwards: particles fly in from where they were and the clip appears behind the front as they arrive (the front crosses the picture between <paramref name="start"/> and start + <paramref name="seconds"/>). One undo step. Returns the particle clip.</summary>
    public ClipHandle Assemble(ClipHandle clip, double start, double seconds = 2.0, string preset = "sparks", double direction = 0)
        => Build(clip, start, seconds, preset, direction, assemble: true);

    private ClipHandle Build(ClipHandle clip, double start, double seconds, string preset, double direction, bool assemble)
    {
        if (clip == null)
            throw new ArgumentNullException(nameof(clip));
        if (!(seconds > 0) || !double.IsFinite(seconds))
            throw new ArgumentOutOfRangeException(nameof(seconds), "seconds must be greater than 0.");
        string id = PresetOf(preset);
        string verb = assemble ? "Assemble" : "Disintegrate";

        var prep = Ui.Run(() =>
        {
            clip.Alive();
            TlClip source = clip.Clip;
            if (source.Type is not (ClipType.Video or ClipType.Image or ClipType.Text))
                throw new InvalidOperationException($"{verb} works on video, image and text clips (this is a {source.Type} clip).");
            if (start < clip.Start - 1e-6 || start > clip.End + 1e-6)
                throw new ArgumentOutOfRangeException(nameof(start), $"start {start:0.###}s is outside the clip ({clip.Start:0.###}s to {clip.End:0.###}s).");

            ParticlePreset found = ParticleLibrary.Find(id) ?? throw new InvalidOperationException($"The particle preset '{id}' is missing (Particles/Picture/{id}.spparticle).");
            ParticleSettings basis = found.Settings;
            double life = basis.Lifetime * (1.0 + basis.LifetimeVariation);
            double particleSeconds = seconds + life;
            return (source, basis, particleSeconds);
        });

        ClipHandle particles = _timeline.AddParticle(id, start, prep.particleSeconds);

        return Ui.Run(() =>
        {
            TlClip source = prep.source;
            ParticleSettings basis = prep.basis;
            double particleSeconds = prep.particleSeconds;

            using var scope = ChangeTracker.Track(label: verb);   // one undo step for everything below (inner scopes join this one)

            // both clips in the 3D scene (a flat clip is drawn over the 3D scene, it would hide the particles); a camera clip captures the 3D scene
            clip.Effect("transform").Set("mode3d", true);
            EnsureCamera(Math.Min(clip.Start, start), start + particleSeconds);
            ParticleSettings settings = basis with
            {
                PictureSource = "clip:" + source.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                PictureReveal = basis.PictureReveal == ParticlePictureReveal.None ? ParticlePictureReveal.Noise : basis.PictureReveal,
                RevealDirection = direction,
                RevealStart = 0,
                RevealSeconds = seconds,
                PictureAssemble = assemble,
                Prewarm = assemble ? basis.Lifetime : 0,   // assemble: the particles that arrive when the front starts were born one life earlier
                Shape = ParticleEmitterShape.Picture,
            };
            ImageAsset asset = (ImageAsset)particles.Clip.Asset!;
            asset.ParticleJson = settings.ToJson();
            AssetCore.Instance.NotifyParticlesChanged(asset);
            particles.Effect("transform").Set("mode3d", true);

            // the picture disappears (appears) where the front is: the same numbers as the emitter's, the progress keyed over the same seconds
            double local = start - clip.Start;
            EffectHandle front = clip.Effect("dissolvefront");
            front.Set("mode", (int)settings.PictureReveal)
                 .Set("direction", direction)
                 .Set("roughness", settings.PictureReveal == ParticlePictureReveal.Sweep ? 0 : settings.RevealRoughness * 100)
                 .Set("scale", settings.RevealScale)
                 .Set("seed", settings.RevealSeed)
                 .Set("softness", settings.RevealSoftness * 100)
                 .Set("invert", assemble);
            front.Key("progress", local, 0.0);
            front.Key("progress", local + seconds, 100.0);
            return particles;
        });
    }

    /// <summary>
    /// Stage 10: a 2.5D camera move over a still or video with generated depth. Switches <paramref name="clip"/> to a depth mesh (see <see cref="ClipHandle.SetDepthMesh"/>), adds a camera clip over the clip's whole length and
    /// keys it: <paramref name="move"/> "dollyIn" (the camera pushes in past the subject), "orbit" (a slow swing round it) or "craneUp" (rises and tilts down). One undo step. Returns the camera clip.
    /// </summary>
    public ClipHandle Parallax(ClipHandle clip, double seconds = 0, string move = "dollyIn", double strength = 0.3)
    {
        if (clip == null)
            throw new ArgumentNullException(nameof(clip));
        string kind = (move ?? "dollyIn").Trim().ToLowerInvariant();
        if (kind is not ("dollyin" or "orbit" or "craneup"))
            throw new ArgumentException("move must be \"dollyIn\", \"orbit\" or \"craneUp\".");
        return Ui.Run(() =>
        {
            clip.Alive();
            using var scope = ChangeTracker.Track(label: "Parallax");
            double length = seconds > 0 ? Math.Min(seconds, clip.End - clip.Start) : clip.End - clip.Start;
            clip.SetDepthMesh(strength);
            ClipHandle camera = _timeline.AddShape("Camera", clip.Start, Math.Max(0.1, length));
            EffectHandle t = camera.Effect("transform");
            double end = Math.Max(0.1, length);
            switch (kind)
            {
                case "dollyin":
                    t.Key("position", 0, 0, 0, 0).Key("position", end, 0, 0, -25);
                    break;
                case "orbit":
                    t.Key("rotation", 0, 0, -10, 0).Key("rotation", end, 0, 10, 0).Key("position", 0, -6, 0, 0).Key("position", end, 6, 0, 0);
                    break;
                default:
                    t.Key("position", 0, 0, -6, 0).Key("position", end, 0, 6, 0).Key("rotation", 0, 6, 0, 0).Key("rotation", end, -6, 0, 0);
                    break;
            }
            return camera;
        });
    }

    // the clip placed on top: a camera clip when the timeline has none (a 3D clip is not in the picture without one)
    private void EnsureCamera(double from, double to)
    {
        bool has = TimelineEditor.Clips.GetAll().Any(c => c.Asset is PrimitiveAsset { Shape: PrimitiveShape.Camera });
        if (!has)
            _timeline.AddShape("Camera", from, Math.Max(0.1, to - from));
    }

}
