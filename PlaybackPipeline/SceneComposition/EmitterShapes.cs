namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Numerics;

/// <summary>
/// WHERE a particle is born and which way "away from the shape" points, for every emitter shape: the ONE place that knows what a Point, a Line, a Disc, a Box, a Ring, a Sphere and a Cone are.
/// The flat picture (<see cref="ParticleRenderer"/>) and the 3D scene (<see cref="ParticleSimulation3D"/>) both ask here, so a shape can never look different in 2D and in 3D
/// because two copies of the maths drifted apart. (The GPU emitter, kEmitterVS, knows only Point, Line, Disc, Box and the confined Box (fixed launch, inside); <see cref="ParticleSettings.NeedsHostSimulation"/> sends everything else to the host.)
///
/// Conventions:
///  - The result is an offset from the emitter's centre, in frame heights, with +Y UP (the flat picture, which counts down, flips Y when it uses it) and +Z towards the viewer.
///  - A flat picture (<c>flat</c> = true) shows the 3D shapes from the front: a Sphere is its outline filled evenly in depth, a Cone is seen from the side. A Disc and a Ring lie in the picture there,
///    and flat on the ground (X / Z) in 3D, exactly as they always did.
///  - Every shape draws the same random numbers for the same particle (channels 1, 2, 14 as before; 30 is the new one), so an existing emitter puts its particles exactly where it always did.
/// </summary>
internal static class EmitterShapes
{
    private const int ChannelA = 1;
    private const int ChannelB = 2;
    private const int ChannelDepth = 14;
    private const int ChannelC = 30;

    /// <summary>
    /// Where particle <paramref name="i"/> is born (<paramref name="offset"/>, from the centre of the emitter) and the unit vector pointing away from the shape there
    /// (<paramref name="outward"/>; zero when the shape has no "away": a Point, a Line, the exact middle of a ball).
    /// </summary>
    public static void Sample(ParticleSettings s, int i, bool flat, out Vector3 offset, out Vector3 outward)
    {
        offset = Vector3.Zero;
        outward = Vector3.Zero;

        float ra = ParticleRenderer.Rand(s.Seed, i, ChannelA);
        float rb = ParticleRenderer.Rand(s.Seed, i, ChannelB);
        float w = (float)s.EmitWidth;
        bool shell = s.EffectiveFill == ParticleFill.Surface;

        switch (s.Shape)
        {
            case ParticleEmitterShape.Line:
                offset.X = (ra - 0.5f) * w;
                break;

            case ParticleEmitterShape.Disc:
            case ParticleEmitterShape.Ring:
            {
                // the rim takes its angle from the first number (the Ring always did), the filled disc its radius
                float ang = (shell ? ra : rb) * MathF.Tau;
                float rad = shell ? 0.5f * w : MathF.Sqrt(ra) * 0.5f * w;
                float cos = MathF.Cos(ang), sin = MathF.Sin(ang);
                if (flat)
                {
                    offset = new Vector3(cos * rad, -sin * rad, 0f);   // (the picture counts down: -sin here is +sin there)
                    outward = new Vector3(cos, -sin, 0f);
                }
                else
                {
                    offset = new Vector3(cos * rad, 0f, sin * rad);    // lying flat, like the mouth of a chimney
                    outward = new Vector3(cos, 0f, sin);
                }
                break;
            }

            case ParticleEmitterShape.Box:
            {
                float h = (float)s.EmitHeight;
                float d = (float)s.EmitDepth;
                if (shell)
                {
                    BoxSkin(w, h, d, ra, rb, ParticleRenderer.Rand(s.Seed, i, ChannelC), flat, out offset, out outward);
                    break;
                }
                float y = (rb - 0.5f) * h;
                offset.X = (ra - 0.5f) * w;
                offset.Y = flat ? -y : y;
                if (!flat)
                    offset.Z = (ParticleRenderer.Rand(s.Seed, i, ChannelDepth) - 0.5f) * d;
                outward = Unit(offset);
                break;
            }

            case ParticleEmitterShape.Sphere:
            {
                float cosT = 1f - (2f * rb);                              // even over the ball: the height of a point is even, not its angle
                float sinT = MathF.Sqrt(MathF.Max(0f, 1f - (cosT * cosT)));
                float phi = ParticleRenderer.Rand(s.Seed, i, ChannelC) * MathF.Tau;
                Vector3 dir = new(sinT * MathF.Cos(phi), cosT, sinT * MathF.Sin(phi));
                float rad = 0.5f * w * (shell ? 1f : MathF.Cbrt(ra));      // the cube root keeps the inside as thick in the middle as at the edge
                offset = dir * rad;
                outward = dir;
                break;
            }

            case ParticleEmitterShape.Cone:
                Cone(s, ra, rb, ParticleRenderer.Rand(s.Seed, i, ChannelC), shell, out offset, out outward);
                break;
        }
    }

    /// <summary>
    /// The unit vector a particle is launched along when it leaves along the shape (Outward / Inward), or false when the settings say Fixed or the shape has no "away" there
    /// (the caller then uses the Direction, as before). A flat picture only has the plane, so the depth part is dropped.
    /// </summary>
    public static bool TryLaunchAxis(ParticleSettings s, Vector3 outward, bool flat, out Vector3 axis)
    {
        axis = Vector3.Zero;
        if (!s.LaunchFromShape)
            return false;

        Vector3 v = s.Launch == ParticleLaunch.Inward ? -outward : outward;
        if (flat)
            v.Z = 0f;
        float len2 = v.LengthSquared();
        if (len2 < 1e-8f)
            return false;
        axis = v / MathF.Sqrt(len2);
        return true;
    }

    /// <summary>Two unit vectors that stand at right angles to <paramref name="axis"/> and to each other (for spreading particles round an axis that is not the picture's).</summary>
    public static void Basis(Vector3 axis, out Vector3 u, out Vector3 v)
    {
        Vector3 reference = MathF.Abs(axis.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        u = Vector3.Normalize(Vector3.Cross(reference, axis));
        v = Vector3.Cross(axis, u);
    }

    // ------------------------------------------------------------------ the shapes with a little more to them

    /// <summary>A uniform point on the skin of a box. A flat picture only has the outline (the four sides, by length), a 3D box its six faces (by area).</summary>
    private static void BoxSkin(float w, float h, float d, float ra, float rb, float rc, bool flat, out Vector3 offset, out Vector3 normal)
    {
        offset = Vector3.Zero;
        normal = Vector3.Zero;
        float ua = ra - 0.5f, ub = rb - 0.5f;

        if (flat)
        {
            float perimeter = 2f * (w + h);
            if (perimeter < 1e-9f)
                return;
            float at = rc * perimeter;
            if (at < w)
            {
                offset = new Vector3(ua * w, 0.5f * h, 0f);
                normal = Vector3.UnitY;
            }
            else if (at < 2f * w)
            {
                offset = new Vector3(ua * w, -0.5f * h, 0f);
                normal = -Vector3.UnitY;
            }
            else if (at < (2f * w) + h)
            {
                offset = new Vector3(0.5f * w, ua * h, 0f);
                normal = Vector3.UnitX;
            }
            else
            {
                offset = new Vector3(-0.5f * w, ua * h, 0f);
                normal = -Vector3.UnitX;
            }
            return;
        }

        float ax = h * d, ay = w * d, az = w * h;        // the area of one face across X, across Y, across Z
        float total = 2f * (ax + ay + az);
        if (total < 1e-12f)
            return;
        float pick = rc * total;
        if (pick < 2f * ax)
        {
            float sign = pick < ax ? 1f : -1f;
            offset = new Vector3(sign * 0.5f * w, ua * h, ub * d);
            normal = new Vector3(sign, 0f, 0f);
        }
        else if (pick < 2f * (ax + ay))
        {
            float sign = pick - (2f * ax) < ay ? 1f : -1f;
            offset = new Vector3(ua * w, sign * 0.5f * h, ub * d);
            normal = new Vector3(0f, sign, 0f);
        }
        else
        {
            float sign = pick - (2f * (ax + ay)) < az ? 1f : -1f;
            offset = new Vector3(ua * w, ub * h, sign * 0.5f * d);
            normal = new Vector3(0f, 0f, sign);
        }
    }

    /// <summary>
    /// A uniform point in (or on the wall of) a cone. The near end, a circle of Emitter width, sits on the centre; the far end, a circle of Cone Top Width, lies Emitter height away along the Direction.
    /// "Outward" is the line the particle would be on if the cone were drawn from its tip: along the wall at the skin, straight ahead on the axis, and in between inside.
    /// So a cone that opens up fans the particles out, a cylinder sends them all straight, a funnel closes them in.
    /// </summary>
    private static void Cone(ParticleSettings s, float ra, float rb, float rc, bool shell, out Vector3 offset, out Vector3 outward)
    {
        float r0 = 0.5f * (float)s.EmitWidth, r1 = 0.5f * (float)s.EmitTopWidth, length = (float)s.EmitHeight;
        float dirRad = (float)(s.Direction * Math.PI / 180.0);
        Vector3 axis = new(MathF.Sin(dirRad), MathF.Cos(dirRad), 0f);    // 0 = up, 90 = right, the same axis the particles' Direction is
        Vector3 side = new(MathF.Cos(dirRad), -MathF.Sin(dirRad), 0f);

        float t = AlongCone(r0, r1, ra, shell ? 2 : 3);                   // 0 = near end, 1 = far end
        float radius = r0 + ((r1 - r0) * t);
        float ang = (shell ? rb : rc) * MathF.Tau;
        float rad = shell ? radius : MathF.Sqrt(rb) * radius;
        Vector3 radial = (side * MathF.Cos(ang)) + (Vector3.UnitZ * MathF.Sin(ang));

        offset = (axis * (t * length)) + (radial * rad);

        float slope = Math.Clamp((r1 - r0) / MathF.Max(length, 1e-3f), -8f, 8f);   // how much the wall leans out per unit along the axis (a very short cone stays a sane fan)
        float q = radius > 1e-6f ? rad / radius : 0f;                               // 0 on the axis, 1 on the wall
        outward = Vector3.Normalize(axis + (radial * (q * slope)));                 // (the two parts are at right angles: never zero)
    }

    /// <summary>
    /// How far along a cone (0..1) a particle is for a uniform random number <paramref name="u"/>: the inverse of the volume (<paramref name="power"/> 3) or of the wall area (2) from the near end up to that point,
    /// so equal pieces of the cone hold equal numbers of particles whatever its shape. A cylinder is just even along its length.
    /// </summary>
    private static float AlongCone(float r0, float r1, float u, int power)
    {
        float span = r1 - r0;
        if (MathF.Abs(span) <= (1e-6f * MathF.Max(r0, r1)) + 1e-9f)
            return u;

        float a = power == 3 ? r0 * r0 * r0 : r0 * r0;
        float b = power == 3 ? r1 * r1 * r1 : r1 * r1;
        float m = a + ((b - a) * u);
        float radius = power == 3 ? MathF.Cbrt(m) : MathF.Sqrt(MathF.Max(0f, m));
        return Math.Clamp((radius - r0) / span, 0f, 1f);
    }

    private static Vector3 Unit(Vector3 v)
    {
        float len2 = v.LengthSquared();
        return len2 > 1e-10f ? v / MathF.Sqrt(len2) : Vector3.Zero;
    }
}
