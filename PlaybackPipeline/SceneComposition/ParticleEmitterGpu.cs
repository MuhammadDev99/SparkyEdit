namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Numerics;

/// <summary>
/// A 3D particle emitter at one moment, as the GPU needs it: a few dozen numbers and NO particles. The vertex shader (SceneRenderer.dll, Shaders/ParticleShaders.h, kEmitterVS) works out every particle
/// from its number in closed form, so the CPU neither simulates, sorts nor uploads a single particle. The groups are the native SREmitter's (see SceneRenderer.h) minus the matrix, which the renderer adds.
/// </summary>
public sealed record ParticleEmitter
{
    /// <summary>Stage 09: set for a Picture emitter (shape code 8): where the picture is in emitter space and the front the particles are born on. Null for every other emitter.</summary>
    public PictureEmitter? Picture { get; init; }

    /// <summary>Number of the first particle that can be alive and how many numbers to try (the shader skips the unborn and the dead).</summary>
    public required uint First { get; init; }
    public required uint Count { get; init; }
    public required uint Seed { get; init; }
    public required uint Shape { get; init; }

    public required Vector4 Time { get; init; }     // seconds since the emitter started (prewarm included), 1 / rate, lifetime, lifetime variation
    public required Vector4 Emit { get; init; }     // xyz: centre (emitter space), w: width
    public required Vector4 Emit2 { get; init; }    // height, depth, drag, turbulence
    public required Vector4 Air { get; init; }      // xyz: terminal velocity, w: turbulence scale
    public required Vector4 Axis { get; init; }     // xyz: launch axis, w: cos of the cone's half angle
    public required Vector4 Side { get; init; }     // xyz: across the axis, w: turbulence time
    public required Vector4 Motion { get; init; }   // speed, speed variation, size at birth, size at death
    public required Vector4 Look { get; init; }     // size variation, opacity, fade in, fade out
    public required Vector4 Col0 { get; init; }     // rgb at birth, w: spin (radians per second)
    public required Vector4 Col1 { get; init; }     // rgb at death, w: mean scale of the world matrix (the renderer fills it in)

    public required float SoftnessExponent { get; init; }
    public required float Wispiness { get; init; }
    public required bool Additive { get; init; }
}

/// <summary>
/// Stage 09: what a Picture emitter adds to the emitter's numbers (the native SREmitterPicture minus the picture size, which the renderer fills in). <see cref="Origin"/>.W = weight, <see cref="AxisU"/>.W = flags,
/// <see cref="AxisV"/>.W = depth range in emitter units, <see cref="Front"/> = mode / angle / roughness / scale, <see cref="Front2"/> = softness / seed / reveal start / 1 over reveal seconds (see SceneRenderer.h).
/// </summary>
public sealed record PictureEmitter(Vector4 Origin, Vector4 AxisU, Vector4 AxisV, Vector4 Front, Vector4 Front2, bool WantsDepth);

/// <summary>
/// Builds the <see cref="ParticleEmitter"/> of a clip: the same closed formulas as <see cref="ParticleSimulation3D"/> minus the per particle loop (the loop now runs in the vertex shader, one
/// instance per particle). Keep the two in step: every constant here is read by kEmitterVS in the same way <c>ParticleSimulation3D (Maker.TryMake)</c> reads it.
/// </summary>
public static class ParticleEmitterGpu
{
    /// <summary>The shape code kEmitterVS reads for a Box with Keep Inside Box (the other codes are <see cref="ParticleEmitterShape"/>'s).</summary>
    public const uint ConfinedBoxShape = 7;

    /// <summary>The shape code kEmitterPictureVSAdd reads for a Picture emitter (Stage 09). Without a picture the renderer draws it as a box (3) over the picture's rectangle (Emit.w, Emit2.x).</summary>
    public const uint PictureShape = 8;

    public const int FlagColor = 1, FlagAssemble = 2, FlagDepth = 4, FlagMatte = 8, FlagMatteIsAlpha = 16;

    /// <summary>
    /// Stage 09: the emitter of a Picture clip. <paramref name="sourceModel"/> = the source layer's quad matrix (unit quad -0.5..0.5, +Y up, to world, <see cref="RenderLayer.Model"/>), <paramref name="particleWorld"/> = the particle
    /// layer's <see cref="RenderLayer.ParticleWorld"/>: the picture's corners are carried into emitter space with them, so the particles are born exactly where the picture is drawn. <paramref name="depth"/> true = the source's depth
    /// picture is bound (and Picture Depth is above 0). Null when no particle can be alive or the matrices cannot be inverted.
    /// </summary>
    public static ParticleEmitter? BuildPicture(ParticleSettings s, double seconds, Matrix4x4 sourceModel, Matrix4x4 particleWorld, bool depth)
    {
        ParticleEmitter? basic = Build(s, seconds);
        if (basic == null || !Matrix4x4.Invert(particleWorld, out Matrix4x4 inverse))
            return null;

        Matrix4x4 m = sourceModel * inverse;   // row vectors: quad -> world -> emitter space
        Vector3 origin = Vector3.Transform(new Vector3(-0.5f, 0.5f, 0f), m);      // picture uv (0, 0): the top left corner
        Vector3 axisU = Vector3.Transform(new Vector3(0.5f, 0.5f, 0f), m) - origin;
        Vector3 axisV = Vector3.Transform(new Vector3(-0.5f, -0.5f, 0f), m) - origin;

        // born a little IN FRONT of the picture's plane (toward the camera, +Z of the quad): a particle on the plane itself would be hidden by the picture where it is still there (depth test)
        Vector3 toward = Vector3.TransformNormal(Vector3.UnitZ, m);
        if (toward.LengthSquared() > 1e-12f)
            origin += Vector3.Normalize(toward) * (0.02f * axisV.Length());

        int flags = (s.PictureColor ? FlagColor : 0) | (s.PictureAssemble ? FlagAssemble : 0) | (depth && s.PictureDepth > 0 ? FlagDepth : 0);
        if (s.PictureWeight == ParticlePictureWeight.Matte)
            flags |= FlagMatteIsAlpha;   // no separate matte picture exists yet: the matte IS the picture's alpha

        ParticlePictureReveal reveal = s.PictureReveal;
        int mode = (int)reveal;
        float rough = reveal == ParticlePictureReveal.Sweep ? 0f : (float)s.RevealRoughness;
        float angle = (float)(s.RevealDirection * Math.PI / 180.0);
        float start = (float)(s.RevealStart + s.Prewarm);
        float inv = (float)(1.0 / Math.Max(s.RevealSeconds, 0.05));

        Vector3 centre = origin + (axisU + axisV) * 0.5f;
        float depthRange = depth ? (float)(s.PictureDepth * 0.5) : 0f;   // half a frame height of Z over the depth picture's range at Picture Depth 1

        PictureEmitter picture = new(
            new Vector4(origin, (float)s.PictureWeight),
            new Vector4(axisU, flags),
            new Vector4(axisV, depthRange),
            new Vector4(mode, angle, rough, (float)s.RevealScale),
            new Vector4((float)s.RevealSoftness, (float)s.RevealSeed, start, inv),
            depth && s.PictureDepth > 0);

        return basic with
        {
            Shape = PictureShape,
            // the box the renderer falls back to: the picture's rectangle (width, height) around its centre
            Emit = new Vector4(centre, axisU.Length()),
            Emit2 = new Vector4(axisV.Length(), basic.Emit2.Y, basic.Emit2.Z, basic.Emit2.W),
            Picture = picture,
        };
    }

    /// <summary>The emitter <paramref name="seconds"/> after the clip starts. Null when no particle can be alive.</summary>
    public static ParticleEmitter? Build(ParticleSettings s, double seconds)
    {
        s = s.Scaled();
        double t = Math.Max(0.0, seconds) + s.Prewarm;
        double maxLife = s.Lifetime * (1.0 + s.LifetimeVariation);

        // particles born between (t - maxLife) and t can be alive
        long last = (long)Math.Floor(t * s.Rate);
        long first = Math.Max(0, (long)Math.Floor((t - maxLife) * s.Rate));
        if (last < first)
            return null;
        if (last - first + 1 > s.MaxParticles)
            first = last - s.MaxParticles + 1;

        double aspect = ParticleSettings.Aspect;
        float k = (float)Math.Max(s.Drag, 0.001);
        float dirRad = (float)(s.Direction * Math.PI / 180.0);
        float cosHalf = MathF.Cos((float)(s.Spread * 0.5 * Math.PI / 180.0));

        Vector3 c0 = new(((s.ColorStart >> 16) & 255) / 255f, ((s.ColorStart >> 8) & 255) / 255f, (s.ColorStart & 255) / 255f);
        Vector3 c1 = new(((s.ColorEnd >> 16) & 255) / 255f, ((s.ColorEnd >> 8) & 255) / 255f, (s.ColorEnd & 255) / 255f);

        return new ParticleEmitter
        {
            First = (uint)(first & 0x7FFFFFFF),
            Count = (uint)(last - first + 1),
            Seed = unchecked((uint)s.Seed),
            Shape = s.IsConfined ? ConfinedBoxShape : (uint)s.Shape,    // (a box that keeps its particles inside is its own shape code for the shader)
            Time = new Vector4((float)t, (float)(1.0 / s.Rate), (float)s.Lifetime, (float)s.LifetimeVariation),
            // +Y is UP here (the flat picture counts down), the emitter centre is EmitX / EmitY of the picture
            Emit = new Vector4((float)((s.EmitX - 0.5) * aspect), (float)(0.5 - s.EmitY), 0f, (float)s.EmitWidth),
            Emit2 = new Vector4((float)s.EmitHeight, (float)s.EmitDepth, k, (float)s.Turbulence),
            Air = new Vector4((float)s.Wind, (float)s.Buoyancy / k, 0f, (float)s.TurbulenceScale),
            Axis = new Vector4(MathF.Sin(dirRad), MathF.Cos(dirRad), 0f, cosHalf),                 // 0 = up, 90 = right
            Side = new Vector4(MathF.Cos(dirRad), -MathF.Sin(dirRad), 0f, (float)(t * s.TurbulenceSpeed)),
            Motion = new Vector4((float)s.Speed, (float)s.SpeedVariation, (float)s.SizeStart, (float)s.SizeEnd),
            Look = new Vector4((float)s.SizeVariation, (float)s.Opacity, (float)s.FadeIn, (float)s.FadeOut),
            Col0 = new Vector4(c0, (float)(s.Spin * Math.PI / 180.0)),
            Col1 = new Vector4(c1, 1f),
            SoftnessExponent = 0.45f + (float)s.Softness * 2.6f,
            Wispiness = (float)s.Wispiness,
            Additive = s.Additive,
        };
    }
}
