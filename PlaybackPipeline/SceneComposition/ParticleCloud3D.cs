namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Numerics;

/// <summary>
/// One particle of a 3D cloud, in the emitter's LOCAL space (1 unit = one frame height, origin = the centre of the emitter's picture, +X right, +Y up, +Z towards the viewer).
/// The renderer moves it into the world with the layer's <see cref="RenderLayer.ParticleWorld"/> when it queues the cloud, so the same cloud is right for the camera viewer and for the Scene
/// Viewer's free camera. Colour is straight (not premultiplied); <see cref="Alpha"/> already includes the fade in / out. <see cref="Velocity"/> (emitter space) and <see cref="StreakLength"/> (the puff's length along it as a multiple of its radius, 1 = round) make a stretched streak: rain, fast sparks.
/// </summary>
public readonly record struct CloudParticle(Vector3 Position, float Radius, float Turn, float Alpha, float TexU, float TexV, Vector3 Color, Vector3 Velocity = default, float StreakLength = 1f);

/// <summary>
/// The particles of an emitter at one moment, simulated in 3D (see <see cref="ParticleSimulation3D"/>), and how they are drawn. The GPU (SceneRenderer.dll, SR_AddParticles) draws every particle as a
/// camera facing, depth tested puff made by a pixel shader: nothing is rasterized on the CPU.
/// </summary>
public sealed class ParticleCloud
{
    public required CloudParticle[] Particles { get; init; }
    public required int Count { get; init; }
    /// <summary>Falloff of a puff from its middle (see <c>SR_AddParticles</c>): the same curve the flat picture uses for Softness.</summary>
    public required float SoftnessExponent { get; init; }
    public required float Wispiness { get; init; }
    public required bool Additive { get; init; }
}

/// <summary>
/// The 3D version of <see cref="ParticleRenderer"/>'s simulation. Same idea, same closed formula (no stored state: particle i is born at i / Rate, its place at any age is computed directly, so scrubbing,
/// playing backwards and exporting agree), but in three dimensions: the emitter is a point / line / horizontal disc / box with depth, the launch direction is a cone around <see cref="ParticleSettings.Direction"/>
/// (Spread is the cone's full angle), and the swirling air is a 3D field.
/// </summary>
public static class ParticleSimulation3D
{
    /// <summary>The cloud <paramref name="seconds"/> after the clip starts.</summary>
    public static ParticleCloud Build(ParticleSettings s, double seconds)
    {
        seconds = Math.Max(0.0, seconds);
        s = s.Scaled();
        double t = seconds + s.Prewarm;
        double maxLife = s.Lifetime * (1.0 + s.LifetimeVariation);

        // continuous particles born between (t - maxLife) and t can be alive
        long first = 0, last = -1;
        if (s.Continuous)
        {
            last = (long)Math.Floor(t * s.Rate);
            first = Math.Max(0, (long)Math.Floor((t - maxLife) * s.Rate));
            if (last >= first && last - first + 1 > s.MaxParticles)
                first = last - s.MaxParticles + 1;
        }
        int continuous = last >= first ? (int)(last - first + 1) : 0;

        // bursts: burst b happens at BurstTime + b x BurstInterval; the ones that can still have living particles (the newest are kept when there would be too many)
        int burstFirst = 0, burstLast = -1;
        if (s.BurstCount > 0 && t >= s.BurstTime)
        {
            long bl = Math.Min(s.BurstRepeats - 1, (long)Math.Floor((t - s.BurstTime) / s.BurstInterval));
            long bf = Math.Max(0, (long)Math.Ceiling((t - maxLife - s.BurstTime) / s.BurstInterval));
            if (bl >= bf)
            {
                burstFirst = (int)bf;
                burstLast = (int)bl;
                int fit = Math.Max(1, MaxBurstParticles / s.BurstCount);
                if (burstLast - burstFirst + 1 > fit)
                    burstFirst = burstLast - fit + 1;
            }
        }
        int bursts = burstLast >= burstFirst ? burstLast - burstFirst + 1 : 0;

        CloudParticle[] list = continuous + (bursts * s.BurstCount) > 0 ? new CloudParticle[continuous + (bursts * s.BurstCount)] : [];
        int n = 0;
        if (list.Length > 0)
        {
            Maker make = new(s, t);
            for (long idx = first; idx <= last; idx++)
            {
                if (make.TryMake((int)(idx & 0x7FFFFFFF), idx / s.Rate, out CloudParticle p))
                    list[n++] = p;
            }

            for (int b = burstFirst; b <= burstLast; b++)
            {
                double birth = s.BurstTime + (b * s.BurstInterval);
                for (int j = 0; j < s.BurstCount; j++)
                {
                    // numbered apart from the continuous particles (bit 30), so a burst never repeats a continuous one (the same numbering the flat picture uses)
                    int id = 0x40000000 | (((b * s.BurstCount) + j) & 0x3FFFFFFF);
                    if (make.TryMake(id, birth, out CloudParticle p))
                        list[n++] = p;
                }
            }
        }

        return new ParticleCloud
        {
            Particles = list,
            Count = n,
            SoftnessExponent = 0.45f + (float)s.Softness * 2.6f,
            Wispiness = (float)s.Wispiness,
            Additive = s.Additive,
        };
    }

    /// <summary>The most burst particles alive at once (a burst every 0.05 s of 1000 particles would otherwise be a million): the same limit the flat picture has.</summary>
    private const int MaxBurstParticles = 5000;

    /// <summary>Everything about the emitter that does not change from one particle to the next, worked out once, and the closed formula of a single particle (the twin of the flat picture's, in 3D).</summary>
    private sealed class Maker
    {
        private readonly ParticleSettings _s;
        private readonly double _t;
        private readonly float _k, _dirCos, _turb, _turbScale, _turbTime, _spinRad, _startRad, _turnRange, _cosHalf;
        private readonly Vector3 _terminal, _axis, _side, _c0, _cm, _c1;
        private readonly bool _align;

        public Maker(ParticleSettings s, double t)
        {
            _s = s;
            _t = t;
            _k = (float)Math.Max(s.Drag, 0.001);
            // +Y is UP here (the flat picture counts down): rise = +Y, wind blows along +X
            _terminal = new Vector3((float)s.Wind, (float)s.Buoyancy / _k, 0f);
            float dirRad = (float)(s.Direction * Math.PI / 180.0);
            _axis = new Vector3(MathF.Sin(dirRad), MathF.Cos(dirRad), 0f);   // 0 = up, 90 = right
            _side = new Vector3(MathF.Cos(dirRad), -MathF.Sin(dirRad), 0f);  // across the axis, in the picture plane
            _cosHalf = MathF.Cos((float)(s.Spread * 0.5 * Math.PI / 180.0));
            _turb = (float)s.Turbulence;
            _turbScale = (float)s.TurbulenceScale;
            _turbTime = (float)(t * s.TurbulenceSpeed);
            _spinRad = (float)(s.Spin * Math.PI / 180.0);
            _startRad = (float)(s.StartRotation * Math.PI / 180.0);
            _turnRange = s.StartRotationVariation >= 360.0 ? MathF.PI * 2f : (float)(s.StartRotationVariation * Math.PI / 180.0);
            _align = s.AlignToMotion || s.Stretch > 0.0;
            _c0 = new Vector3(((s.ColorStart >> 16) & 255) / 255f, ((s.ColorStart >> 8) & 255) / 255f, (s.ColorStart & 255) / 255f);
            _cm = new Vector3(((s.ColorMid >> 16) & 255) / 255f, ((s.ColorMid >> 8) & 255) / 255f, (s.ColorMid & 255) / 255f);
            _c1 = new Vector3(((s.ColorEnd >> 16) & 255) / 255f, ((s.ColorEnd >> 8) & 255) / 255f, (s.ColorEnd & 255) / 255f);
        }

        /// <summary>Particle <paramref name="i"/>, born at <paramref name="birth"/> (seconds on the emitter's clock). False when it is not alive or cannot be seen.</summary>
        public bool TryMake(int i, double birth, out CloudParticle particle)
        {
            particle = default;
            ParticleSettings s = _s;

            float age = (float)(_t - birth);
            if (age < 0f)
                return false;
            float life = (float)Math.Max(0.05, s.Lifetime * (1.0 + s.LifetimeVariation * (ParticleRenderer.Rand(s.Seed, i, 0) * 2.0 - 1.0)));
            if (age >= life)
                return false;

            // where it is born (emitter centre: EmitX / EmitY of the picture, in the picture's plane)
            double aspect = ParticleSettings.Aspect;
            Vector3 e = new((float)((s.EmitX - 0.5) * aspect), (float)(0.5 - s.EmitY), 0f);
            Vector3 centre = e;   // the emitter's centre (the box a confined emitter keeps its particles in)
            EmitterShapes.Sample(s, i, false, out Vector3 spot, out Vector3 outward);
            e += spot;

            // launch direction: a uniform point of the cone's cap, then speed
            // (the cap sits round the Direction, or round the way away from / towards the shape)
            float cosT = 1f - ParticleRenderer.Rand(s.Seed, i, 3) * (1f - _cosHalf);
            float sinT = MathF.Sqrt(MathF.Max(0f, 1f - cosT * cosT));
            float phi = ParticleRenderer.Rand(s.Seed, i, 11) * MathF.PI * 2f;
            Vector3 dir;
            if (EmitterShapes.TryLaunchAxis(s, outward, false, out Vector3 launch))
            {
                EmitterShapes.Basis(launch, out Vector3 across, out Vector3 along);
                dir = launch * cosT + (across * MathF.Cos(phi) + along * MathF.Sin(phi)) * sinT;
            }
            else
                dir = _axis * cosT + (_side * MathF.Cos(phi) + Vector3.UnitZ * MathF.Sin(phi)) * sinT;
            float speed = (float)(s.Speed * (1.0 + s.SpeedVariation * (ParticleRenderer.Rand(s.Seed, i, 4) * 2.0 - 1.0)));
            Vector3 v0 = dir * speed;

            // drag turns the launch velocity into the air's: x(t) = x0 + vT t + (v0 - vT)(1 - e^-kt)/k
            float decay = MathF.Exp(-_k * age);
            float travel = (1f - decay) / _k;
            Vector3 p = e + _terminal * age + (v0 - _terminal) * travel;

            // the swirling air: a smooth 3D field read at the particle's own place
            if (_turb > 0f)
            {
                float ramp = 1f - MathF.Exp(-age * 3f);
                float sx = p.X * _turbScale, sy = p.Y * _turbScale, sz = p.Z * _turbScale;
                p.X += Noise4(sx, sy, sz, _turbTime, 11) * _turb * ramp;
                p.Y += Noise4(sx + 31.7f, sy - 17.3f, sz + 7.9f, _turbTime, 23) * _turb * ramp;
                p.Z += Noise4(sx - 13.1f, sy + 5.3f, sz - 29.4f, _turbTime, 37) * _turb * ramp;
            }

            // a confined box emitter: what leaves one face comes back through the opposite one, fading near the faces
            float boxFade = 1f;
            if (s.IsConfined)
            {
                p.X = ParticleRenderer.WrapIntoBox(p.X, centre.X, (float)s.EmitWidth, out float fadeX);
                p.Y = ParticleRenderer.WrapIntoBox(p.Y, centre.Y, (float)s.EmitHeight, out float fadeY);
                p.Z = ParticleRenderer.WrapIntoBox(p.Z, centre.Z, (float)s.EmitDepth, out float fadeZ);
                boxFade = fadeX * fadeY * fadeZ;
                if (boxFade <= 0.0005f)
                    return false;
            }

            float f = age / life;
            float sizeT = s.SizeCurve switch
            {
                ParticleSizeCurve.EaseIn => f * f,
                ParticleSizeCurve.EaseOut => 1f - ((1f - f) * (1f - f)),
                ParticleSizeCurve.Pop => MathF.Sin(MathF.PI * f),
                _ => f,
            };
            float radius = (float)(ParticleRenderer.Lerp(s.SizeStart, s.SizeEnd, sizeT) * (1.0 + s.SizeVariation * (ParticleRenderer.Rand(s.Seed, i, 5) * 2.0 - 1.0)));
            if (radius <= 1e-4f)
                return false;

            float fadeIn = s.FadeIn > 0.0001 ? ParticleRenderer.SmoothStep(0f, (float)s.FadeIn, f) : 1f;
            float fadeOut = s.FadeOut > 0.0001 ? 1f - ParticleRenderer.SmoothStep(1f - (float)s.FadeOut, 1f, f) : 1f;
            float alpha = (float)s.Opacity * fadeIn * fadeOut * boxFade;
            if (alpha <= 0.0005f)
                return false;

            // the way it is moving (the air's speed plus what is left of the launch): the streak of a stretched particle lies along it
            Vector3 velocity = _terminal + (v0 - _terminal) * decay;
            float streak = 1f;
            if (s.Stretch > 0.0)
                streak = 1f + (float)s.Stretch * velocity.Length();

            float turn = _startRad + (ParticleRenderer.Rand(s.Seed, i, 6) * _turnRange) + (_align ? 0f : _spinRad * age * (0.5f + ParticleRenderer.Rand(s.Seed, i, 7)));
            float shade = 0.94f + 0.12f * ParticleRenderer.Rand(s.Seed, i, 8);

            Vector3 colour;
            if (s.UseColorMid)
            {
                float mp = (float)s.ColorMidPosition;
                colour = f < mp ? Vector3.Lerp(_c0, _cm, f / mp) : Vector3.Lerp(_cm, _c1, (f - mp) / (1f - mp));
            }
            else
            {
                colour = Vector3.Lerp(_c0, _c1, f);
            }
            colour = Vector3.Min(Vector3.One, colour * shade);

            particle = new CloudParticle(p, radius, turn, alpha, ParticleRenderer.Rand(s.Seed, i, 9), ParticleRenderer.Rand(s.Seed, i, 10), colour, velocity, streak);
            return true;
        }
    }

    // ------------------------------------------------------------------ 4D value noise (x, y, z: place, w: time)

    private static float Noise4(float x, float y, float z, float w, int salt)
    {
        int iw = (int)MathF.Floor(w);
        float fw = w - iw;
        float uw = fw * fw * (3f - 2f * fw);
        float a = Noise3(x, y, z, salt * 131 + iw);
        float b = Noise3(x, y, z, salt * 131 + iw + 1);
        return a + (b - a) * uw;
    }

    /// <summary>Smooth value noise in -1..1.</summary>
    private static float Noise3(float x, float y, float z, int salt)
    {
        int ix = (int)MathF.Floor(x), iy = (int)MathF.Floor(y), iz = (int)MathF.Floor(z);
        float fx = x - ix, fy = y - iy, fz = z - iz;
        float ux = fx * fx * (3f - 2f * fx), uy = fy * fy * (3f - 2f * fy), uz = fz * fz * (3f - 2f * fz);

        float c000 = ParticleRenderer.Lattice(ix, iy, iz, salt), c100 = ParticleRenderer.Lattice(ix + 1, iy, iz, salt);
        float c010 = ParticleRenderer.Lattice(ix, iy + 1, iz, salt), c110 = ParticleRenderer.Lattice(ix + 1, iy + 1, iz, salt);
        float c001 = ParticleRenderer.Lattice(ix, iy, iz + 1, salt), c101 = ParticleRenderer.Lattice(ix + 1, iy, iz + 1, salt);
        float c011 = ParticleRenderer.Lattice(ix, iy + 1, iz + 1, salt), c111 = ParticleRenderer.Lattice(ix + 1, iy + 1, iz + 1, salt);

        float x00 = c000 + (c100 - c000) * ux, x10 = c010 + (c110 - c010) * ux;
        float x01 = c001 + (c101 - c001) * ux, x11 = c011 + (c111 - c011) * ux;
        float y0 = x00 + (x10 - x00) * uy, y1 = x01 + (x11 - x01) * uy;
        return y0 + (y1 - y0) * uz;
    }
}
