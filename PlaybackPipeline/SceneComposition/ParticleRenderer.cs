namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Threading.Tasks;

/// <summary>
/// Draws a particle emitter (see <see cref="ParticleSettings"/>) at any moment in time, on the CPU, as a BGRA picture with straight alpha (the same kind of picture the 3D object rasterizers make).
///
/// There is no stored state: particle number i is born at i / Rate and its position at any age is a closed formula (a launch speed that drag turns into the air's speed, plus a swirl offset read from a
/// smooth noise field). That is why the picture of a frame is always the same, whatever order the frames are asked in: scrubbing, playing backwards and exporting all agree, and nothing has to be
/// "simulated up to" the playhead.
///
/// A particle is either the procedural round puff or, when <see cref="ParticleSettings.Texture"/> is set, a sprite (a picture, or one tile of a sprite sheet) drawn as a turned, optionally stretched quad.
/// Bursts are particles born together at fixed times, numbered apart from the continuous ones, so they follow the same closed formula.
/// </summary>
public static class ParticleRenderer
{
    // The puff every particle is drawn with: soft cloudy detail, 0..1
    private const int PuffSize = 256;

    // Light on the puffs that cover (smoke, cloud, fog; not additive ones): every puff is a little sphere lit from the upper left in front. The same numbers are in the pixel shader of the GPU cloud
    // (Native/SceneRenderer/Shaders/ParticleShaders.h, kParticlePS): keep both in step.
    private const float LightX = -0.3522f, LightY = 0.7547f, LightZ = 0.5535f;
    /// <summary>How much of the colour the shaded side loses (red, green, blue): the shadow is cooler than the light.</summary>
    private const float ShadeR = 0.45f, ShadeG = 0.38f, ShadeB = 0.20f;
    private static readonly float[] Puff = BuildPuff();

    /// <summary>The most burst particles drawn at once (a burst every 0.05 s of 1000 particles would otherwise be a million).</summary>
    private const int MaxBurstSprites = 5000;

    [ThreadStatic] private static float[]? t_accum;
    [ThreadStatic] private static byte[]? t_pixels;
    [ThreadStatic] private static byte[]? t_stage;

    private struct Sprite
    {
        public float X, Y, Radius, Cos, Sin, Alpha, R, G, B, TexX, TexY;
        /// <summary>1 / half size along the particle's own X axis (its motion when stretched) and across it, in pixels.</summary>
        public float InvU, InvV;
        /// <summary>The sheet tile this particle shows (0..1 of the texture) and the mip level to read it at. Sprites only.</summary>
        public float U0, V0, U1, V1;
        public int Lod;
    }

    /// <summary>
    /// The picture of the emitter <paramref name="seconds"/> after its clip starts. The returned array is reused by the next call on the same thread: use (upload) it before rendering again.
    /// </summary>
    public static byte[] Render(ParticleSettings settings, double seconds, out int width, out int height)
    {
        width = settings.PixelWidth;
        height = settings.PixelHeight;
        return Render(settings, seconds, width, height);
    }

    /// <summary>
    /// Same picture at an explicit size (the look is in frame heights, so any 16:9 size shows the same emitter: the library's thumbnails use a small one). The returned array is reused by the next call
    /// of the same size on the same thread.
    /// </summary>
    public static byte[] Render(ParticleSettings settings, double seconds, int width, int height)
    {
        ParticleSettings s = settings;
        int w = Math.Max(16, width), h = Math.Max(9, height);
        float pxPerUnit = h;   // 1 unit = 1 frame height

        int count = w * h;
        if (t_accum == null || t_accum.Length != count * 4)
            t_accum = new float[count * 4];
        if (t_pixels == null || t_pixels.Length != count * 4)
            t_pixels = new byte[count * 4];
        float[] accum = t_accum;
        byte[] pixels = t_pixels;
        Array.Clear(accum);

        ParticleSprite? image = ParticleSprites.Get(s.Texture);   // null: every particle is the procedural puff
        Sprite[] sprites = BuildSprites(s, Math.Max(0.0, seconds), pxPerUnit, w, h, image, out int n);

        if (n > 0)
        {
            // Softness -> falloff table over r^2 (0 = the middle, 1 = the rim)
            float[] falloff = new float[257];
            float exponent = 0.45f + (float)s.Softness * 2.6f;
            for (int i = 0; i <= 256; i++)
                falloff[i] = MathF.Pow(MathF.Max(0f, 1f - i / 256f), exponent);

            float wisp = (float)s.Wispiness;
            bool additive = s.Additive;
            // Puffs with cloudy detail that cover what is behind them are lit; glowing (additive) ones and plain discs are not
            float lit = additive ? 0f : SmoothStep(0.1f, 0.45f, wisp);
            const int Band = 24;
            int bands = (h + Band - 1) / Band;

            // Rows are split between threads, never particles, so overlapping particles are blended in the same order (oldest first) in every band
            Parallel.For(0, bands, band =>
            {
                int y0 = band * Band;
                int y1 = Math.Min(h, y0 + Band);
                for (int i = 0; i < n; i++)
                {
                    ref Sprite sp = ref sprites[i];
                    int top = Math.Max(y0, (int)MathF.Floor(sp.Y - sp.Radius));
                    int bottom = Math.Min(y1 - 1, (int)MathF.Ceiling(sp.Y + sp.Radius));
                    if (bottom < top)
                        continue;
                    int left = Math.Max(0, (int)MathF.Floor(sp.X - sp.Radius));
                    int right = Math.Min(w - 1, (int)MathF.Ceiling(sp.X + sp.Radius));
                    if (right < left)
                        continue;

                    for (int y = top; y <= bottom; y++)
                    {
                        float dy = y + 0.5f - sp.Y;
                        int row = y * w;
                        for (int x = left; x <= right; x++)
                        {
                            float dx = x + 0.5f - sp.X;
                            float u = (dx * sp.Cos + dy * sp.Sin) * sp.InvU;
                            float v = (-dx * sp.Sin + dy * sp.Cos) * sp.InvV;

                            if (image != null)
                            {
                                // A sprite: the quad's own coordinates (-1..1) pick the texel of its tile
                                if (u <= -1f || u >= 1f || v <= -1f || v >= 1f)
                                    continue;

                                image.Sample(sp.Lod, sp.U0 + ((u * 0.5f) + 0.5f) * (sp.U1 - sp.U0), sp.V0 + ((v * 0.5f) + 0.5f) * (sp.V1 - sp.V0),
                                    sp.U0, sp.V0, sp.U1, sp.V1, out float tr, out float tg, out float tb, out float ta);
                                float sa = ta * sp.Alpha;
                                if (sa <= 0.0005f)
                                    continue;

                                // the texel is premultiplied: its colour times the particle's colour is already weighted by its alpha
                                float pr = tr * sp.R * sp.Alpha, pg = tg * sp.G * sp.Alpha, pb = tb * sp.B * sp.Alpha;
                                int so = (row + x) * 4;
                                if (additive)
                                {
                                    accum[so] += pr;
                                    accum[so + 1] += pg;
                                    accum[so + 2] += pb;
                                    accum[so + 3] += sa * (1f - accum[so + 3]);
                                }
                                else
                                {
                                    float k = 1f - sa;
                                    accum[so] = pr + accum[so] * k;
                                    accum[so + 1] = pg + accum[so + 1] * k;
                                    accum[so + 2] = pb + accum[so + 2] * k;
                                    accum[so + 3] = sa + accum[so + 3] * k;
                                }
                                continue;
                            }

                            float r2 = u * u + v * v;
                            if (r2 >= 1f)
                                continue;

                            // The cloudy detail eats into the rim where it is thin, so the outline is a ring of bumps instead of a perfect circle (it only ever removes)
                            float tex = 0.5f;
                            float re = r2;
                            if (wisp > 0f)
                            {
                                tex = SamplePuff(u * 0.5f + 0.5f + sp.TexX, v * 0.5f + 0.5f + sp.TexY);
                                re += wisp * 0.5f * MathF.Max(0f, 0.6f - tex);
                                if (re >= 1f)
                                    continue;
                            }

                            float a = falloff[(int)(re * 256f)];
                            if (wisp > 0f)
                                a *= 1f - wisp + wisp * tex * 1.6f;
                            a *= sp.Alpha;
                            if (a <= 0.0005f)
                                continue;
                            if (a > 1f)
                                a = 1f;

                            float cr = sp.R, cg = sp.G, cb = sp.B;
                            if (lit > 0f)
                            {
                                // a little sphere (the puff's own screen-aligned coordinates, y up) lit from a fixed direction on screen; the lumps of the noise catch the light
                                float nx = dx * sp.InvV, ny = -dy * sp.InvV;
                                float nz = MathF.Sqrt(MathF.Max(0f, 1f - (nx * nx) - (ny * ny)));
                                float d = Math.Clamp((((nx * LightX) + (ny * LightY) + (nz * LightZ)) * 0.5f) + 0.5f + ((tex - 0.5f) * 0.35f), 0f, 1f);
                                float dark = (1f - d) * lit;
                                cr *= 1f - (ShadeR * dark);
                                cg *= 1f - (ShadeG * dark);
                                cb *= 1f - (ShadeB * dark);
                            }

                            int o = (row + x) * 4;
                            if (additive)
                            {
                                accum[o] += cr * a;
                                accum[o + 1] += cg * a;
                                accum[o + 2] += cb * a;
                                accum[o + 3] += a * (1f - accum[o + 3]);
                            }
                            else
                            {
                                float k = 1f - a;
                                accum[o] = cr * a + accum[o] * k;
                                accum[o + 1] = cg * a + accum[o + 1] * k;
                                accum[o + 2] = cb * a + accum[o + 2] * k;
                                accum[o + 3] = a + accum[o + 3] * k;
                            }
                        }
                    }
                }
            });
        }

        // premultiplied float -> straight alpha BGRA
        if (t_stage == null || t_stage.Length != count)
            t_stage = new byte[count];
        byte[] stage = t_stage;
        double sumR = 0, sumG = 0, sumB = 0, sumA = 0;
        for (int i = 0; i < count; i++)
        {
            int o = i * 4;
            float a = accum[o + 3];
            if (a <= 0.002f)
            {
                pixels[o] = pixels[o + 1] = pixels[o + 2] = pixels[o + 3] = 0;
                stage[i] = 0;   // no colour yet: BleedColour gives it the colour of its neighbours
                continue;
            }
            stage[i] = 1;
            sumR += accum[o]; sumG += accum[o + 1]; sumB += accum[o + 2]; sumA += Math.Min(1f, a);
            if (a > 1f)
                a = 1f;
            float inv = 1f / a;
            pixels[o] = ToByte(accum[o + 2] * inv);
            pixels[o + 1] = ToByte(accum[o + 1] * inv);
            pixels[o + 2] = ToByte(accum[o] * inv);
            pixels[o + 3] = ToByte(a);
        }

        if (sumA > 0)
            BleedColour(pixels, stage, w, h, (byte)Math.Clamp((sumB / sumA) * 255.0 + 0.5, 0, 255), (byte)Math.Clamp((sumG / sumA) * 255.0 + 0.5, 0, 255), (byte)Math.Clamp((sumR / sumA) * 255.0 + 0.5, 0, 255));

        return pixels;
    }

    /// <summary>
    /// Gives the fully transparent pixels a colour (their alpha stays 0): the average of the coloured pixels around them, spread a few pixels outwards, and the picture's average colour further away.
    /// A texture with straight alpha is filtered by the GPU (bilinear, mips, in a 3D scene): transparent pixels that are black would darken every soft edge into a black border.
    /// </summary>
    private static void BleedColour(byte[] pixels, byte[] stage, int w, int h, byte avgB, byte avgG, byte avgR)
    {
        const int Passes = 5;
        for (int pass = 2; pass < 2 + Passes; pass++)
        {
            byte p = (byte)pass;
            Parallel.For(0, h, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w) + x;
                    if (stage[i] != 0)
                        continue;
                    int sb = 0, sg = 0, sr = 0, n = 0;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int yy = y + dy;
                        if ((uint)yy >= (uint)h)
                            continue;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int xx = x + dx;
                            if ((uint)xx >= (uint)w)
                                continue;
                            int j = (yy * w) + xx;
                            byte st = stage[j];
                            if (st == 0 || st >= p)
                                continue;   // not coloured yet, or coloured during this very pass
                            sb += pixels[j * 4]; sg += pixels[(j * 4) + 1]; sr += pixels[(j * 4) + 2]; n++;
                        }
                    }
                    if (n > 0)
                    {
                        pixels[i * 4] = (byte)(sb / n);
                        pixels[(i * 4) + 1] = (byte)(sg / n);
                        pixels[(i * 4) + 2] = (byte)(sr / n);
                        stage[i] = p;
                    }
                }
            });
        }

        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w) + x;
                if (stage[i] != 0)
                    continue;
                pixels[i * 4] = avgB;
                pixels[(i * 4) + 1] = avgG;
                pixels[(i * 4) + 2] = avgR;
            }
        });
    }

    private static byte ToByte(float v) => v <= 0f ? (byte)0 : v >= 1f ? (byte)255 : (byte)(v * 255f + 0.5f);

    // ------------------------------------------------------------------ the particles at one moment

    private static Sprite[] BuildSprites(ParticleSettings s, double seconds, float pxPerUnit, int w, int h, ParticleSprite? image, out int n)
    {
        n = 0;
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

        // bursts: burst b happens at BurstTime + b x BurstInterval; the ones that can still have living particles
        int burstFirst = 0, burstLast = -1;
        if (s.BurstCount > 0 && t >= s.BurstTime)
        {
            long bl = Math.Min(s.BurstRepeats - 1, (long)Math.Floor((t - s.BurstTime) / s.BurstInterval));
            long bf = Math.Max(0, (long)Math.Ceiling((t - maxLife - s.BurstTime) / s.BurstInterval));
            if (bl >= bf)
            {
                burstFirst = (int)bf;
                burstLast = (int)bl;
                int fit = Math.Max(1, MaxBurstSprites / s.BurstCount);   // the newest bursts are kept
                if (burstLast - burstFirst + 1 > fit)
                    burstFirst = burstLast - fit + 1;
            }
        }
        int bursts = burstLast >= burstFirst ? burstLast - burstFirst + 1 : 0;

        if (continuous + (bursts * s.BurstCount) == 0)
            return [];

        Sprite[] sprites = new Sprite[continuous + (bursts * s.BurstCount)];
        Maker make = new(s, t, pxPerUnit, w, h, image);

        for (long idx = first; idx <= last; idx++)
        {
            if (make.TryMake((int)(idx & 0x7FFFFFFF), idx / s.Rate, out Sprite sprite))
                sprites[n++] = sprite;
        }

        for (int b = burstFirst; b <= burstLast; b++)
        {
            double birth = s.BurstTime + (b * s.BurstInterval);
            for (int j = 0; j < s.BurstCount; j++)
            {
                // numbered apart from the continuous particles (bit 30), so a burst never repeats a continuous one
                int id = 0x40000000 | (((b * s.BurstCount) + j) & 0x3FFFFFFF);
                if (make.TryMake(id, birth, out Sprite sprite))
                    sprites[n++] = sprite;
            }
        }

        return sprites;
    }

    /// <summary>Everything about the emitter that does not change from one particle to the next, worked out once, and the closed formula of a single particle.</summary>
    private sealed class Maker
    {
        private readonly ParticleSettings _s;
        private readonly double _t;
        private readonly float _pxPerUnit;
        private readonly int _w, _h;
        private readonly ParticleSprite? _image;

        private readonly float _k, _vtx, _vty, _dirRad, _turb, _turbScale, _turbTime, _spinRad, _startRad, _turnRange;
        private readonly float _cr0, _cg0, _cb0, _crm, _cgm, _cbm, _cr1, _cg1, _cb1;
        private readonly bool _align;
        private readonly int _frames, _cols, _rows;

        public Maker(ParticleSettings s, double t, float pxPerUnit, int w, int h, ParticleSprite? image)
        {
            _s = s;
            _t = t;
            _pxPerUnit = pxPerUnit;
            _w = w;
            _h = h;
            _image = image;

            _k = (float)Math.Max(s.Drag, 0.001);
            float gy = -(float)s.Buoyancy;
            _vtx = (float)s.Wind;               // g.x is 0
            _vty = gy / _k;
            _dirRad = (float)(s.Direction * Math.PI / 180.0);
            _turb = (float)s.Turbulence;
            _turbScale = (float)s.TurbulenceScale;
            _turbTime = (float)(t * s.TurbulenceSpeed);
            _spinRad = (float)(s.Spin * Math.PI / 180.0);
            _startRad = (float)(s.StartRotation * Math.PI / 180.0);
            _turnRange = s.StartRotationVariation >= 360.0 ? MathF.PI * 2f : (float)(s.StartRotationVariation * Math.PI / 180.0);
            _align = s.AlignToMotion || s.Stretch > 0.0;

            _cr0 = ((s.ColorStart >> 16) & 255) / 255f; _cg0 = ((s.ColorStart >> 8) & 255) / 255f; _cb0 = (s.ColorStart & 255) / 255f;
            _crm = ((s.ColorMid >> 16) & 255) / 255f; _cgm = ((s.ColorMid >> 8) & 255) / 255f; _cbm = (s.ColorMid & 255) / 255f;
            _cr1 = ((s.ColorEnd >> 16) & 255) / 255f; _cg1 = ((s.ColorEnd >> 8) & 255) / 255f; _cb1 = (s.ColorEnd & 255) / 255f;

            _cols = s.SheetColumns;
            _rows = s.SheetRows;
            _frames = s.SheetFrames > 0 ? Math.Min(s.SheetFrames, _cols * _rows) : _cols * _rows;
        }

        /// <summary>Particle <paramref name="i"/>, born at <paramref name="birth"/> (seconds on the emitter's clock), as it is at the moment of this picture. False when it is not alive or cannot be seen.</summary>
        public bool TryMake(int i, double birth, out Sprite sprite)
        {
            sprite = default;
            ParticleSettings s = _s;

            float age = (float)(_t - birth);
            if (age < 0f)
                return false;
            float life = (float)Math.Max(0.05, s.Lifetime * (1.0 + s.LifetimeVariation * (Rand(s.Seed, i, 0) * 2.0 - 1.0)));
            if (age >= life)
                return false;

            // where it is born
            float ex = (float)(s.EmitX * ParticleSettings.Aspect), ey = (float)s.EmitY;
            float cx = ex, cy = ey;   // the emitter's centre (the box a confined emitter keeps its particles in)
            EmitterShapes.Sample(s, i, true, out System.Numerics.Vector3 spot, out System.Numerics.Vector3 outward);
            ex += spot.X;
            ey -= spot.Y;             // (the sampler counts up, the picture counts down)

            // launch velocity, then drag turns it into the air's velocity: x(t) = x0 + vT t + (v0 - vT)(1 - e^-kt)/k
            // (the Direction everywhere, or away from / towards the shape: then the spread is round that way instead)
            float baseAngle = EmitterShapes.TryLaunchAxis(s, outward, true, out System.Numerics.Vector3 launch) ? MathF.Atan2(launch.X, launch.Y) : _dirRad;
            float angle = baseAngle + (Rand(s.Seed, i, 3) - 0.5f) * (float)(s.Spread * Math.PI / 180.0);
            float speed = (float)(s.Speed * (1.0 + s.SpeedVariation * (Rand(s.Seed, i, 4) * 2.0 - 1.0)));
            float v0x = MathF.Sin(angle) * speed, v0y = -MathF.Cos(angle) * speed;
            float decay = MathF.Exp(-_k * age);
            float travel = (1f - decay) / _k;
            float px = ex + _vtx * age + (v0x - _vtx) * travel;
            float py = ey + _vty * age + (v0y - _vty) * travel;

            // the swirling air: a smooth field read at the particle's own place, so neighbours move alike
            if (_turb > 0f)
            {
                float ramp = 1f - MathF.Exp(-age * 3f);
                float sx = px * _turbScale, sy = py * _turbScale;
                px += Noise(sx, sy, _turbTime, 11) * _turb * ramp;
                py += Noise(sx + 31.7f, sy - 17.3f, _turbTime, 23) * _turb * ramp;
            }

            // a confined box emitter: what leaves one face comes back through the opposite one, fading near the faces
            float boxFade = 1f;
            if (s.IsConfined)
            {
                px = WrapIntoBox(px, cx, (float)s.EmitWidth, out float fadeX);
                py = WrapIntoBox(py, cy, (float)s.EmitHeight, out float fadeY);
                boxFade = fadeX * fadeY;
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
            float size = (float)(Lerp(s.SizeStart, s.SizeEnd, sizeT) * (1.0 + s.SizeVariation * (Rand(s.Seed, i, 5) * 2.0 - 1.0)));
            float radius = size * _pxPerUnit;
            if (radius < 0.75f)
                return false;

            // the way it is moving (the air's speed plus what is left of the launch): for turning the sprite along it and stretching it
            float lenScale = 1f;
            float vx = 0f, vy = 0f;
            if (_align)
            {
                vx = _vtx + (v0x - _vtx) * decay;
                vy = _vty + (v0y - _vty) * decay;
                if (s.Stretch > 0.0)
                    lenScale = 1f + (float)s.Stretch * MathF.Sqrt((vx * vx) + (vy * vy));
            }
            float bound = radius * MathF.Max(1f, lenScale);   // the circle that holds the (stretched) sprite

            float sxPx = px * _pxPerUnit, syPx = py * _pxPerUnit;
            if (sxPx + bound < 0 || sxPx - bound > _w || syPx + bound < 0 || syPx - bound > _h)
                return false;

            float fadeIn = s.FadeIn > 0.0001 ? SmoothStep(0f, (float)s.FadeIn, f) : 1f;
            float fadeOut = s.FadeOut > 0.0001 ? 1f - SmoothStep(1f - (float)s.FadeOut, 1f, f) : 1f;
            float alpha = (float)s.Opacity * fadeIn * fadeOut * boxFade;
            if (alpha <= 0.0005f)
                return false;

            float turn;
            if (_align && (vx * vx) + (vy * vy) > 1e-10f)
                turn = MathF.Atan2(vy, vx);   // the sprite's right edge leads
            else if (_align)
                turn = _startRad + (Rand(s.Seed, i, 6) * _turnRange);   // standing still: no direction to face
            else
                turn = _startRad + (Rand(s.Seed, i, 6) * _turnRange) + _spinRad * age * (0.5f + Rand(s.Seed, i, 7));
            float shade = 0.94f + 0.12f * Rand(s.Seed, i, 8);

            float cr, cg, cb;
            if (s.UseColorMid)
            {
                float mp = (float)s.ColorMidPosition;
                if (f < mp)
                {
                    float q = f / mp;
                    cr = _cr0 + ((_crm - _cr0) * q); cg = _cg0 + ((_cgm - _cg0) * q); cb = _cb0 + ((_cbm - _cb0) * q);
                }
                else
                {
                    float q = (f - mp) / (1f - mp);
                    cr = _crm + ((_cr1 - _crm) * q); cg = _cgm + ((_cg1 - _cgm) * q); cb = _cbm + ((_cb1 - _cbm) * q);
                }
            }
            else
            {
                cr = _cr0 + (_cr1 - _cr0) * f;
                cg = _cg0 + (_cg1 - _cg0) * f;
                cb = _cb0 + (_cb1 - _cb0) * f;
            }

            sprite = new Sprite
            {
                X = sxPx,
                Y = syPx,
                Radius = bound,
                Cos = MathF.Cos(turn),
                Sin = MathF.Sin(turn),
                Alpha = alpha,
                R = Math.Min(1f, cr * shade),
                G = Math.Min(1f, cg * shade),
                B = Math.Min(1f, cb * shade),
                TexX = Rand(s.Seed, i, 9),
                TexY = Rand(s.Seed, i, 10),
                InvU = 1f / (radius * lenScale),
                InvV = 1f / radius,
            };

            if (_image != null)
            {
                // which picture of the sheet
                int frame = 0;
                if (_frames > 1)
                {
                    switch (s.SheetMode)
                    {
                        case ParticleSheetMode.OverLifetime:
                            frame = (int)MathF.Floor(f * _frames * (float)s.SheetCycles);
                            break;
                        case ParticleSheetMode.Loop:
                            frame = (int)MathF.Floor((age * (float)s.SheetFps) + (Rand(s.Seed, i, 21) * _frames));
                            break;
                        case ParticleSheetMode.Random:
                            frame = (int)MathF.Floor(Rand(s.Seed, i, 20) * _frames);
                            break;
                    }
                    frame = ((frame % _frames) + _frames) % _frames;
                }
                int col = frame % _cols, row = frame / _cols;
                sprite.U0 = col / (float)_cols;
                sprite.U1 = (col + 1) / (float)_cols;
                sprite.V0 = row / (float)_rows;
                sprite.V1 = (row + 1) / (float)_rows;

                // the mip level whose texels are about the size of the screen pixels the sprite covers
                float texelsAcross = (_image.Width / (float)_cols) / (2f * radius * lenScale);
                float texelsDown = (_image.Height / (float)_rows) / (2f * radius);
                float ratio = MathF.Max(texelsAcross, texelsDown);
                sprite.Lod = ratio <= 1f ? 0 : Math.Min(_image.Levels - 1, (int)MathF.Floor(MathF.Log2(ratio) + 0.5f));
            }
            return true;
        }
    }

    internal static double Lerp(double a, double b, double t) => a + (b - a) * t;

    /// <summary>Fraction of a box's size over which a confined particle fades out towards each face (see <see cref="ParticleSettings.ConfineToBox"/>).</summary>
    private const float BoxEdgeFade = 0.12f;

    /// <summary>
    /// One axis of keeping a particle inside its emitter box: <paramref name="v"/> wrapped into the box (centre <paramref name="c"/>, full length <paramref name="size"/>), so what leaves one face comes back through the
    /// opposite one. <paramref name="fade"/> is 1 inside and falls to 0 at the faces (a particle never pops in or out at a face). An axis with no length is left alone.
    /// </summary>
    internal static float WrapIntoBox(float v, float c, float size, out float fade)
    {
        fade = 1f;
        if (size <= 1e-5f)
            return v;
        float rel = v - c;
        rel -= size * MathF.Floor((rel / size) + 0.5f);          // into [-size / 2, size / 2)
        float inside = 0.5f - (MathF.Abs(rel) / size);           // 0 at a face, 0.5 in the middle
        fade = SmoothStep(0f, BoxEdgeFade, inside);
        return c + rel;
    }

    internal static float SmoothStep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / MathF.Max(1e-6f, e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    // ------------------------------------------------------------------ noise

    internal static uint Hash(uint x)
    {
        unchecked
        {
            x ^= x >> 16;
            x *= 0x7feb352du;
            x ^= x >> 15;
            x *= 0x846ca68bu;
            x ^= x >> 16;
            return x;
        }
    }

    /// <summary>A repeatable random number 0..1 for (seed, particle, channel).</summary>
    internal static float Rand(int seed, int i, int channel)
    {
        unchecked
        {
            uint h = Hash((uint)seed * 0x9E3779B1u ^ Hash((uint)i * 0x85EBCA6Bu + (uint)channel * 0xC2B2AE35u));
            return (h >> 8) * (1f / 16777216f);
        }
    }

    internal static float Lattice(int x, int y, int z, int salt)
    {
        unchecked
        {
            uint h = Hash((uint)(x * 73856093) ^ (uint)(y * 19349663) ^ (uint)(z * 83492791) ^ (uint)(salt * 2654435761u));
            return (h >> 8) * (2f / 16777216f) - 1f;
        }
    }

    /// <summary>Smooth value noise in -1..1 (x, y: place, z: time).</summary>
    private static float Noise(float x, float y, float z, int salt)
    {
        int ix = (int)MathF.Floor(x), iy = (int)MathF.Floor(y), iz = (int)MathF.Floor(z);
        float fx = x - ix, fy = y - iy, fz = z - iz;
        float ux = fx * fx * (3f - 2f * fx), uy = fy * fy * (3f - 2f * fy), uz = fz * fz * (3f - 2f * fz);

        float c000 = Lattice(ix, iy, iz, salt), c100 = Lattice(ix + 1, iy, iz, salt);
        float c010 = Lattice(ix, iy + 1, iz, salt), c110 = Lattice(ix + 1, iy + 1, iz, salt);
        float c001 = Lattice(ix, iy, iz + 1, salt), c101 = Lattice(ix + 1, iy, iz + 1, salt);
        float c011 = Lattice(ix, iy + 1, iz + 1, salt), c111 = Lattice(ix + 1, iy + 1, iz + 1, salt);

        float x00 = c000 + (c100 - c000) * ux, x10 = c010 + (c110 - c010) * ux;
        float x01 = c001 + (c101 - c001) * ux, x11 = c011 + (c111 - c011) * ux;
        float y0 = x00 + (x10 - x00) * uy, y1 = x01 + (x11 - x01) * uy;
        return y0 + (y1 - y0) * uz;
    }

    // ------------------------------------------------------------------ the puff

    private static float[] BuildPuff()
    {
        // Five octaves of tileable value noise (so the sample position can wrap around freely), each looked up through a slow swirl: the bumps curl and billow instead of sitting on a grid.
        // The swirl is applied in CELLS of the octave, so every octave is bent by the same fraction of its own size (a bend in tile units would smear the fine octaves into streaks).
        float[] tex = new float[PuffSize * PuffSize];
        float min = float.MaxValue, max = float.MinValue;
        for (int y = 0; y < PuffSize; y++)
        {
            for (int x = 0; x < PuffSize; x++)
            {
                float u = x / (float)PuffSize, v = y / (float)PuffSize;
                float w1 = TileNoise(u * 3f, v * 3f, 3, 31) * 0.6f;
                float w2 = TileNoise((u * 3f) + 5.2f, (v * 3f) + 1.3f, 3, 37) * 0.6f;
                float sum = 0, amp = 1, norm = 0;
                int cells = 4;
                for (int o = 0; o < 5; o++)
                {
                    sum += TileNoise((u * cells) + w1, (v * cells) + w2, cells, o + 5) * amp;
                    norm += amp;
                    amp *= 0.5f;
                    cells *= 2;
                }
                float val = sum / norm;
                tex[y * PuffSize + x] = val;
                min = MathF.Min(min, val);
                max = MathF.Max(max, val);
            }
        }
        float range = MathF.Max(1e-5f, max - min);
        for (int i = 0; i < tex.Length; i++)
            tex[i] = (tex[i] - min) / range;
        return tex;
    }

    private static float TileNoise(float x, float y, int period, int salt)
    {
        int ix = (int)MathF.Floor(x), iy = (int)MathF.Floor(y);
        float fx = x - ix, fy = y - iy;
        float ux = fx * fx * (3f - 2f * fx), uy = fy * fy * (3f - 2f * fy);
        int x0 = ((ix % period) + period) % period, x1 = (x0 + 1) % period;
        int y0 = ((iy % period) + period) % period, y1 = (y0 + 1) % period;
        float a = Lattice(x0, y0, 0, salt), b = Lattice(x1, y0, 0, salt), c = Lattice(x0, y1, 0, salt), d = Lattice(x1, y1, 0, salt);
        return (a + (b - a) * ux) + ((c + (d - c) * ux) - (a + (b - a) * ux)) * uy;
    }

    /// <summary>Bilinear read of the puff; wraps around.</summary>
    private static float SamplePuff(float u, float v)
    {
        float fx = (u - MathF.Floor(u)) * PuffSize, fy = (v - MathF.Floor(v)) * PuffSize;
        int x0 = (int)fx, y0 = (int)fy;
        float tx = fx - x0, ty = fy - y0;
        int x1 = (x0 + 1) & (PuffSize - 1), y1 = (y0 + 1) & (PuffSize - 1);
        x0 &= PuffSize - 1;
        y0 &= PuffSize - 1;
        float a = Puff[y0 * PuffSize + x0], b = Puff[y0 * PuffSize + x1];
        float c = Puff[y1 * PuffSize + x0], d = Puff[y1 * PuffSize + x1];
        return (a + (b - a) * tx) + ((c + (d - c) * tx) - (a + (b - a) * tx)) * ty;
    }
}
