namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using System;

/// <summary>Small helpers the creative effects share: low-frequency oscillators and a delay line read with linear interpolation.</summary>
internal static class FxMath
{
    public const float TwoPi = MathF.PI * 2f;

    public static float Wrap(float phase) => phase - MathF.Floor(phase);

    /// <summary>Sine, phase in cycles (0..1).</summary>
    public static float Sine(float phase) => MathF.Sin(phase * TwoPi);

    /// <summary>Triangle, phase in cycles: starts at +1, reaches -1 half way.</summary>
    public static float Triangle(float phase)
    {
        float ph = Wrap(phase);
        return (4f * MathF.Abs(ph - 0.5f)) - 1f;
    }

    /// <summary>A square with softened edges (a hard square would click).</summary>
    public static float SoftSquare(float phase) => Math.Clamp(Sine(phase) * 6f, -1f, 1f);

    /// <summary>The value written <paramref name="delay"/> samples (at least 1) before slot <paramref name="w"/>. <paramref name="mask"/> is the buffer length minus one (a power of two minus one).</summary>
    public static float ReadLinear(float[] buf, int mask, int w, float delay)
    {
        float pos = w - delay;
        int i0 = (int)MathF.Floor(pos);
        float frac = pos - i0;
        float a = buf[i0 & mask];
        float b = buf[(i0 + 1) & mask];
        return a + ((b - a) * frac);
    }
}

/// <summary>
/// Tremolo. [0] rate Hz, [1] depth %, [2] shape (0 sine, 1 triangle, 2 square), [3] mode (0 = both sides pulse together, 1 = auto-pan: the sound sweeps from side to side).
/// The level moves between full and (1 - depth) of it.
/// </summary>
internal sealed class TremoloFx : AudioFxProcessor
{
    private double _phase;
    private float _depth = float.NaN;

    public override void Reset()
    {
        _phase = 0.0;
        _depth = float.NaN;
    }

    private static float Shape(float phase, int shape) => shape switch
    {
        1 => FxMath.Triangle(phase),
        2 => FxMath.SoftSquare(phase),
        _ => FxMath.Sine(phase),
    };

    public override void Process(float[] l, float[] r, int count, float[] p)
    {
        float rate = Clamp(p[0], 0.05f, 40f);
        float depth = Clamp(p[1], 0f, 100f) / 100f;
        int shape = (int)MathF.Round(Clamp(p[2], 0f, 2f));
        bool autoPan = p[3] >= 0.5f;

        float d = float.IsNaN(_depth) ? depth : _depth;
        float dd = (depth - d) / count;
        double inc = rate / (double)SampleRate;
        double ph = _phase;
        for (int i = 0; i < count; i++)
        {
            d += dd;
            float a = Shape((float)ph, shape);
            float b = autoPan ? Shape(FxMath.Wrap((float)ph + 0.5f), shape) : a;
            l[i] *= 1f - (d * 0.5f * (1f - a));
            r[i] *= 1f - (d * 0.5f * (1f - b));
            ph += inc;
            if (ph >= 1.0)
                ph -= 1.0;
        }
        _phase = ph;
        _depth = depth;
    }
}

/// <summary>
/// Chorus: copies of the sound, a little late and a little out of tune (the delay is swung by a slow oscillator), laid over the original so one voice sounds like several.
/// [0] rate Hz, [1] depth %, [2] voices (1 to 4), [3] mix % (0 = original only).
/// </summary>
internal sealed class ChorusFx : AudioFxProcessor
{
    private const int Capacity = 4096; // 85 ms
    private const int Mask = Capacity - 1;
    private const float MsToSamples = SampleRate / 1000f;

    private readonly float[] _bufL = new float[Capacity];
    private readonly float[] _bufR = new float[Capacity];
    private int _w;
    private double _phase;
    private float _depth = float.NaN;

    public override int TailSamples => 2400;

    public override void Reset()
    {
        Array.Clear(_bufL);
        Array.Clear(_bufR);
        _w = 0;
        _phase = 0.0;
        _depth = float.NaN;
    }

    public override void Process(float[] l, float[] r, int count, float[] p)
    {
        float rate = Clamp(p[0], 0.02f, 10f);
        float depth = Clamp(p[1], 0f, 100f) / 100f;
        int voices = Math.Clamp((int)MathF.Round(Clamp(p[2], 1f, 4f)), 1, 4);
        float mix = Clamp(p[3], 0f, 100f) / 100f;

        float d = float.IsNaN(_depth) ? depth : _depth;
        float dd = (depth - d) / count;
        double inc = rate / (double)SampleRate;
        double ph = _phase;
        float inv = 1f / voices;
        int w = _w;

        for (int i = 0; i < count; i++)
        {
            d += dd;
            float xl = l[i];
            float xr = r[i];
            _bufL[w] = xl;
            _bufR[w] = xr;

            float swing = d * 6f * MsToSamples;
            float wetL = 0f, wetR = 0f;
            for (int v = 0; v < voices; v++)
            {
                float o = v / (float)voices;
                float centre = (16f + (3f * v)) * MsToSamples;
                float mL = FxMath.Sine((float)ph + o);
                float mR = FxMath.Sine((float)ph + o + 0.25f); // the right side runs a quarter turn behind: the voices spread across the speakers
                wetL += FxMath.ReadLinear(_bufL, Mask, w, centre + (swing * mL));
                wetR += FxMath.ReadLinear(_bufR, Mask, w, centre + (swing * mR));
            }

            l[i] = (xl * (1f - mix)) + (wetL * inv * mix);
            r[i] = (xr * (1f - mix)) + (wetR * inv * mix);

            w = (w + 1) & Mask;
            ph += inc;
            if (ph >= 1.0)
                ph -= 1.0;
        }

        _w = w;
        _phase = ph;
        _depth = depth;
    }
}

/// <summary>
/// Flanger: the sound plus a very short, swinging copy of itself (the "jet plane" sweep). [0] rate Hz, [1] depth %, [2] delay ms (where the sweep sits), [3] feedback % (negative = hollow, positive = metallic), [4] mix %.
/// </summary>
internal sealed class FlangerFx : AudioFxProcessor
{
    private const int Capacity = 2048; // 42 ms
    private const int Mask = Capacity - 1;
    private const float MsToSamples = SampleRate / 1000f;

    private readonly float[] _bufL = new float[Capacity];
    private readonly float[] _bufR = new float[Capacity];
    private int _w;
    private double _phase;

    public override int TailSamples => 4800;

    public override void Reset()
    {
        Array.Clear(_bufL);
        Array.Clear(_bufR);
        _w = 0;
        _phase = 0.0;
    }

    public override void Process(float[] l, float[] r, int count, float[] p)
    {
        float rate = Clamp(p[0], 0.02f, 10f);
        float depth = Clamp(p[1], 0f, 100f) / 100f;
        float manual = Clamp(p[2], 0.1f, 10f);
        float feedback = Clamp(p[3], -95f, 95f) / 100f;
        float mix = Clamp(p[4], 0f, 100f) / 100f;

        float wet = 0.5f * mix;
        float dry = 1f - wet;
        double inc = rate / (double)SampleRate;
        double ph = _phase;
        int w = _w;

        for (int i = 0; i < count; i++)
        {
            float lfoL = FxMath.Sine((float)ph);
            float lfoR = FxMath.Sine((float)ph + 0.25f);
            float dl = MathF.Max(1.5f, manual * (1f + (depth * lfoL)) * MsToSamples);
            float dr = MathF.Max(1.5f, manual * (1f + (depth * lfoR)) * MsToSamples);

            float xl = l[i];
            float xr = r[i];
            float yl = FxMath.ReadLinear(_bufL, Mask, w, dl);
            float yr = FxMath.ReadLinear(_bufR, Mask, w, dr);
            _bufL[w] = Flush(xl + (yl * feedback));
            _bufR[w] = Flush(xr + (yr * feedback));

            l[i] = (xl * dry) + (yl * wet);
            r[i] = (xr * dry) + (yr * wet);

            w = (w + 1) & Mask;
            ph += inc;
            if (ph >= 1.0)
                ph -= 1.0;
        }

        _w = w;
        _phase = ph;
    }
}

/// <summary>
/// Phaser: a chain of all-pass filters whose centre frequency is swept by a slow oscillator, added back to the original: moving notches that make the sound "swoosh".
/// [0] rate Hz, [1] depth % (how many octaves the sweep covers), [2] stages (0 = 4, 1 = 6, 2 = 8), [3] feedback %, [4] centre Hz, [5] mix %.
/// </summary>
internal sealed class PhaserFx : AudioFxProcessor
{
    private const int MaxStages = 8;

    private readonly float[] _x1L = new float[MaxStages], _y1L = new float[MaxStages];
    private readonly float[] _x1R = new float[MaxStages], _y1R = new float[MaxStages];
    private float _lastL, _lastR;
    private double _phase;

    public override int TailSamples => 9600;

    public override void Reset()
    {
        Array.Clear(_x1L);
        Array.Clear(_y1L);
        Array.Clear(_x1R);
        Array.Clear(_y1R);
        _lastL = _lastR = 0f;
        _phase = 0.0;
    }

    /// <summary>One first-order all-pass: y = a x + x[-1] - a y[-1].</summary>
    private static float Stage(float x, float a, ref float x1, ref float y1)
    {
        float y = (a * x) + x1 - (a * y1);
        x1 = x;
        y1 = Flush(y);
        return y;
    }

    private static float Coefficient(float hz)
    {
        float t = MathF.Tan(MathF.PI * Math.Clamp(hz, 20f, 16000f) / SampleRate);
        return (t - 1f) / (t + 1f);
    }

    public override void Process(float[] l, float[] r, int count, float[] p)
    {
        float rate = Clamp(p[0], 0.02f, 10f);
        float depth = Clamp(p[1], 0f, 100f) / 100f;
        int stages = 4 + (2 * (int)MathF.Round(Clamp(p[2], 0f, 2f)));
        float feedback = Clamp(p[3], -90f, 90f) / 100f;
        float centre = Clamp(p[4], 60f, 6000f);
        float mix = Clamp(p[5], 0f, 100f) / 100f;

        float wet = 0.5f * mix;
        float dry = 1f - wet;
        double inc = rate / (double)SampleRate;
        double ph = _phase;
        float lastL = _lastL, lastR = _lastR;

        for (int i = 0; i < count; i++)
        {
            float aL = Coefficient(centre * MathF.Pow(2f, 2f * depth * FxMath.Sine((float)ph)));
            float aR = Coefficient(centre * MathF.Pow(2f, 2f * depth * FxMath.Sine((float)ph + 0.25f)));

            float xl = l[i];
            float xr = r[i];
            float vl = xl + (lastL * feedback);
            float vr = xr + (lastR * feedback);
            for (int s = 0; s < stages; s++)
            {
                vl = Stage(vl, aL, ref _x1L[s], ref _y1L[s]);
                vr = Stage(vr, aR, ref _x1R[s], ref _y1R[s]);
            }
            lastL = Flush(vl);
            lastR = Flush(vr);

            l[i] = (xl * dry) + (vl * wet);
            r[i] = (xr * dry) + (vr * wet);

            ph += inc;
            if (ph >= 1.0)
                ph -= 1.0;
        }

        _lastL = lastL;
        _lastR = lastR;
        _phase = ph;
    }
}

/// <summary>
/// Distortion. [0] drive dB, [1] type (0 soft overdrive, 1 hard clip, 2 fuzz, 3 wavefold), [2] tone Hz (a low-pass after the distortion: takes the fizz off), [3] output dB, [4] mix %.
/// The louder the drive the more it is turned down again (1 / sqrt of the drive), so the level stays roughly where it was; Output sets the rest.
/// </summary>
internal sealed class DistortionFx : AudioFxProcessor
{
    private float _drive = float.NaN;
    private float _toneL, _toneR;
    private float _dcxL, _dcyL, _dcxR, _dcyR;

    public override int TailSamples => 4800;

    public override void Reset()
    {
        _drive = float.NaN;
        _toneL = _toneR = 0f;
        _dcxL = _dcyL = _dcxR = _dcyR = 0f;
    }

    private static float Shape(float x, int type)
    {
        switch (type)
        {
            case 1:
                return Math.Clamp(x, -1f, 1f);
            case 2:
                return x >= 0f ? MathF.Tanh(x) : MathF.Tanh(x * 0.55f) * 1.1f; // the two halves are clipped differently: even harmonics, the "fuzzy" part
            case 3:
                return MathF.Sin(x * MathF.PI * 0.5f); // a wave that goes past the top folds back down
            default:
                return MathF.Tanh(x);
        }
    }

    public override void Process(float[] l, float[] r, int count, float[] p)
    {
        float driveDb = Clamp(p[0], 0f, 48f);
        int type = (int)MathF.Round(Clamp(p[1], 0f, 3f));
        float toneHz = Clamp(p[2], 200f, 20000f);
        float outGain = DbToGain(Clamp(p[3], -36f, 12f));
        float mix = Clamp(p[4], 0f, 100f) / 100f;

        float drive = DbToGain(driveDb);
        float g = float.IsNaN(_drive) ? drive : _drive;
        float dg = (drive - g) / count;
        float toneA = 1f - MathF.Exp(-FxMath.TwoPi * MathF.Min(toneHz, SampleRate * 0.45f) / SampleRate);

        float toneL = _toneL, toneR = _toneR;
        float dcxL = _dcxL, dcyL = _dcyL, dcxR = _dcxR, dcyR = _dcyR;
        for (int i = 0; i < count; i++)
        {
            g += dg;
            float comp = 1f / MathF.Sqrt(MathF.Max(1f, g));
            float xl = l[i];
            float xr = r[i];

            float yl = Shape(xl * g, type) * comp;
            float yr = Shape(xr * g, type) * comp;

            // the uneven fuzz leaves a constant offset: a very slow high-pass takes it out
            float hl = yl - dcxL + (0.995f * dcyL);
            dcxL = yl;
            dcyL = Flush(hl);
            float hr = yr - dcxR + (0.995f * dcyR);
            dcxR = yr;
            dcyR = Flush(hr);

            toneL = Flush(toneL + (toneA * (hl - toneL)));
            toneR = Flush(toneR + (toneA * (hr - toneR)));

            l[i] = (xl * (1f - mix)) + (toneL * outGain * mix);
            r[i] = (xr * (1f - mix)) + (toneR * outGain * mix);
        }

        _drive = drive;
        _toneL = toneL;
        _toneR = toneR;
        _dcxL = dcxL;
        _dcyL = dcyL;
        _dcxR = dcxR;
        _dcyR = dcyR;
    }
}

/// <summary>Lo-fi (bit crusher): fewer bits make the sound grainy, a lower sample rate makes it crunchy and old. [0] bits (1 to 16), [1] sample rate Hz, [2] mix %.</summary>
internal sealed class BitcrusherFx : AudioFxProcessor
{
    private float _acc = 1f;
    private float _heldL, _heldR;

    public override int TailSamples => 480;

    public override void Reset()
    {
        _acc = 1f;
        _heldL = _heldR = 0f;
    }

    public override void Process(float[] l, float[] r, int count, float[] p)
    {
        float bits = Clamp(p[0], 1f, 16f);
        float rate = Clamp(p[1], 200f, SampleRate);
        float mix = Clamp(p[2], 0f, 100f) / 100f;

        float levels = MathF.Pow(2f, bits - 1f);
        float ratio = rate / SampleRate;
        float acc = _acc;
        float heldL = _heldL, heldR = _heldR;

        for (int i = 0; i < count; i++)
        {
            float xl = l[i];
            float xr = r[i];
            acc += ratio;
            if (acc >= 1f)
            {
                acc -= 1f;
                heldL = MathF.Round(Math.Clamp(xl, -1f, 1f) * levels) / levels;
                heldR = MathF.Round(Math.Clamp(xr, -1f, 1f) * levels) / levels;
            }

            l[i] = (xl * (1f - mix)) + (heldL * mix);
            r[i] = (xr * (1f - mix)) + (heldR * mix);
        }

        _acc = acc;
        _heldL = heldL;
        _heldR = heldR;
    }
}

/// <summary>Robot voice (a ring modulator): the sound is multiplied by a tone, which turns a voice metallic and robotic. [0] frequency Hz, [1] wobble % (the tone drifts up and down), [2] mix %, [3] carrier (0 sine, 1 triangle, 2 square).</summary>
internal sealed class RingModFx : AudioFxProcessor
{
    private const float WobbleHz = 5f;
    private double _phase, _wobble;

    public override int TailSamples => 480;

    public override void Reset()
    {
        _phase = 0.0;
        _wobble = 0.0;
    }

    public override void Process(float[] l, float[] r, int count, float[] p)
    {
        float freq = Clamp(p[0], 5f, 4000f);
        float wobble = Clamp(p[1], 0f, 100f) / 100f;
        float mix = Clamp(p[2], 0f, 100f) / 100f;
        int carrier = (int)MathF.Round(Clamp(p[3], 0f, 2f));

        double ph = _phase, wob = _wobble;
        double wobInc = WobbleHz / (double)SampleRate;
        for (int i = 0; i < count; i++)
        {
            float f = freq * (1f + (0.5f * wobble * FxMath.Sine((float)wob)));
            float c = carrier switch
            {
                1 => FxMath.Triangle((float)ph + 0.25f),
                2 => FxMath.SoftSquare((float)ph),
                _ => FxMath.Sine((float)ph),
            };

            float xl = l[i];
            float xr = r[i];
            l[i] = (xl * (1f - mix)) + (xl * c * 1.4f * mix);
            r[i] = (xr * (1f - mix)) + (xr * c * 1.4f * mix);

            ph += f / (double)SampleRate;
            if (ph >= 1.0)
                ph -= 1.0;
            wob += wobInc;
            if (wob >= 1.0)
                wob -= 1.0;
        }

        _phase = ph;
        _wobble = wob;
    }
}

/// <summary>
/// Voice changer (pitch shifter): higher for a chipmunk, lower for a giant. The sound is read from a delay line at a different speed by two overlapping taps that fade into each other.
/// [0] semitones (-12 to 12), [1] fine cents, [2] grain size ms (small = tighter, large = smoother), [3] mix % (below 100 the original stays: a harmony).
/// The shifted sound arrives about half a grain later than the original.
/// </summary>
internal sealed class PitchShiftFx : AudioFxProcessor
{
    private const int Capacity = 8192; // 170 ms, a grain is at most 120 ms
    private const int Mask = Capacity - 1;

    private readonly float[] _bufL = new float[Capacity];
    private readonly float[] _bufR = new float[Capacity];
    private int _w;
    private float _phase; // where the first tap is in its grain, 0..1

    public override int TailSamples => 8000;

    public override void Reset()
    {
        Array.Clear(_bufL);
        Array.Clear(_bufR);
        _w = 0;
        _phase = 0f;
    }

    public override void Process(float[] l, float[] r, int count, float[] p)
    {
        float semitones = Clamp(p[0], -24f, 24f) + (Clamp(p[1], -100f, 100f) / 100f);
        float grain = Math.Clamp(Clamp(p[2], 20f, 120f) * SampleRate / 1000f, 960f, 5760f);
        float mix = Clamp(p[3], 0f, 100f) / 100f;

        float speed = MathF.Pow(2f, semitones / 12f);
        float step = (1f - speed) / grain; // the delay shrinks while the pitch goes up, grows while it goes down
        float phase = _phase;
        int w = _w;

        for (int i = 0; i < count; i++)
        {
            float xl = l[i];
            float xr = r[i];
            _bufL[w] = xl;
            _bufR[w] = xr;

            float phase2 = FxMath.Wrap(phase + 0.5f);
            float g1 = 0.5f - (0.5f * MathF.Cos(FxMath.TwoPi * phase)); // Hann: the two taps always add up to 1
            float g2 = 1f - g1;
            float d1 = (phase * grain) + 2f;
            float d2 = (phase2 * grain) + 2f;

            float wetL = (g1 * FxMath.ReadLinear(_bufL, Mask, w, d1)) + (g2 * FxMath.ReadLinear(_bufL, Mask, w, d2));
            float wetR = (g1 * FxMath.ReadLinear(_bufR, Mask, w, d1)) + (g2 * FxMath.ReadLinear(_bufR, Mask, w, d2));

            l[i] = (xl * (1f - mix)) + (wetL * mix);
            r[i] = (xr * (1f - mix)) + (wetR * mix);

            w = (w + 1) & Mask;
            phase = FxMath.Wrap(phase + step);
        }

        _w = w;
        _phase = phase;
    }
}

/// <summary>
/// Auto-wah: a narrow band-pass filter that sweeps up and down, the "wah-wah" of a guitar pedal. [0] mode (0 = a slow oscillator moves it, 1 = touch wah: the louder the sound the higher it goes),
/// [1] rate Hz, [2] sensitivity % (touch mode), [3] depth % (how many octaves it travels), [4] centre Hz, [5] resonance (Q), [6] mix %.
/// </summary>
internal sealed class AutoWahFx : AudioFxProcessor
{
    private double _phase;
    private float _env;
    private float _ic1L, _ic2L, _ic1R, _ic2R;

    public override int TailSamples => 9600;

    public override void Reset()
    {
        _phase = 0.0;
        _env = 0f;
        _ic1L = _ic2L = _ic1R = _ic2R = 0f;
    }

    public override void Process(float[] l, float[] r, int count, float[] p)
    {
        bool touch = p[0] >= 0.5f;
        float rate = Clamp(p[1], 0.05f, 20f);
        float sens = Clamp(p[2], 0f, 100f);
        float depth = Clamp(p[3], 0f, 100f) / 100f;
        float centre = Clamp(p[4], 150f, 4000f);
        float q = Clamp(p[5], 0.7f, 15f);
        float mix = Clamp(p[6], 0f, 100f) / 100f;

        float k = 1f / q;
        float gain = 1f + (sens * 0.2f);
        float attack = MathF.Exp(-1f / (0.005f * SampleRate));
        float release = MathF.Exp(-1f / (0.12f * SampleRate));
        double inc = rate / (double)SampleRate;
        double ph = _phase;
        float env = _env;
        float ic1L = _ic1L, ic2L = _ic2L, ic1R = _ic1R, ic2R = _ic2R;

        for (int i = 0; i < count; i++)
        {
            float xl = l[i];
            float xr = r[i];

            float ctrl;
            if (touch)
            {
                float level = MathF.Max(MathF.Abs(xl), MathF.Abs(xr));
                float coef = level > env ? attack : release;
                env = Flush((coef * env) + ((1f - coef) * level));
                ctrl = 1f - MathF.Exp(-env * gain);
            }
            else
            {
                ctrl = 0.5f + (0.5f * FxMath.Sine((float)ph));
            }

            float hz = Math.Clamp(centre * MathF.Pow(2f, 2f * depth * ((2f * ctrl) - 1f)), 60f, 12000f);
            float g = MathF.Tan(MathF.PI * hz / SampleRate);
            float a1 = 1f / (1f + (g * (g + k)));
            float a2 = g * a1;
            float a3 = g * a2;

            // a state variable filter (trapezoidal): stays stable while the frequency moves
            float v3 = xl - ic2L;
            float v1 = (a1 * ic1L) + (a2 * v3);
            float v2 = ic2L + (a2 * ic1L) + (a3 * v3);
            ic1L = Flush((2f * v1) - ic1L);
            ic2L = Flush((2f * v2) - ic2L);
            float wetL = v1 * k * 3f;

            v3 = xr - ic2R;
            v1 = (a1 * ic1R) + (a2 * v3);
            v2 = ic2R + (a2 * ic1R) + (a3 * v3);
            ic1R = Flush((2f * v1) - ic1R);
            ic2R = Flush((2f * v2) - ic2R);
            float wetR = v1 * k * 3f;

            l[i] = (xl * (1f - mix)) + (wetL * mix);
            r[i] = (xr * (1f - mix)) + (wetR * mix);

            ph += inc;
            if (ph >= 1.0)
                ph -= 1.0;
        }

        _phase = ph;
        _env = env;
        _ic1L = ic1L;
        _ic2L = ic2L;
        _ic1R = ic1R;
        _ic2R = ic2R;
    }
}
