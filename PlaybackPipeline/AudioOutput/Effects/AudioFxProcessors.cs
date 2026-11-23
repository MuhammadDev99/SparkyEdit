namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using System;

/// <summary>
/// The audio effects, by the "audioMode" of their .speffect file. The ORDER is the order they run in on a clip, whatever order they were applied in
/// (Volume first, like the fixed effects of other editors: the level you set is what the rest of the chain receives).
/// </summary>
internal static class AudioFxModes
{
    public const string Volume = "volume";
    public const string Filter = "filter";
    public const string Equalizer = "equalizer";
    public const string Compressor = "compressor";
    public const string Pan = "pan";
    public const string Echo = "echo";
    public const string Reverb = "reverb";
    public const string Chorus = "chorus";
    public const string Flanger = "flanger";
    public const string Phaser = "phaser";
    public const string Tremolo = "tremolo";
    public const string Distortion = "distortion";
    public const string Bitcrusher = "bitcrusher";
    public const string RingMod = "ringmod";
    public const string Pitch = "pitch";
    public const string AutoWah = "autowah";
    public const string Spatial = "spatial";

    /// <summary>Every audio mode a .speffect file can name (Volume is built in, it has no file).</summary>
    public static readonly string[] FileModes =
    [
        Equalizer, Filter, Compressor, Pan, Echo, Reverb,
        Chorus, Flanger, Phaser, Tremolo, AutoWah,
        Pitch, RingMod, Bitcrusher, Distortion, Spatial,
    ];

    public static bool IsKnown(string? mode) => mode == Volume || (mode != null && Array.IndexOf(FileModes, mode) >= 0);

    /// <summary>
    /// The running order: Volume first, then the effects that change WHAT the sound is (pitch, robot, lo-fi, distortion), then tone (filter, wah, equalizer), the level (compressor),
    /// the movement (chorus, flanger, phaser, tremolo), and last the place (pan, echo, reverb), so a reverb tail is never distorted and a distortion never crunches an EQ boost.
    /// </summary>
    public static int OrderOf(string? mode) => mode switch
    {
        Spatial => -1, // first: it replaces the sound with the rendered 3D sound, everything after it (Volume, EQ ...) works on that
        Volume => 0,
        Pitch => 1,
        RingMod => 2,
        Bitcrusher => 3,
        Distortion => 4,
        Filter => 5,
        AutoWah => 6,
        Equalizer => 7,
        Compressor => 8,
        Chorus => 9,
        Flanger => 10,
        Phaser => 11,
        Tremolo => 12,
        Pan => 13,
        Echo => 14,
        Reverb => 15,
        _ => 99,
    };

    /// <summary>True for the effects with a lot of memory (and a long tail): not run while scrubbing.</summary>
    public static bool IsHeavy(string mode) => mode is Echo or Reverb or Pitch;
}

/// <summary>
/// One effect working on a stretch of stereo audio IN PLACE. Runs on the audio thread: no allocation in <see cref="Process"/>.
/// <paramref name="p"/> holds the parameters in the order of the effect's .speffect file, already evaluated (keyframes) for this stretch.
/// A processor remembers what it needs between calls (filter memory, delay line ...); <see cref="Reset"/> forgets it (after a jump in time).
/// </summary>
internal abstract class AudioFxProcessor
{
    public const int SampleRate = AudioEngine.SampleRate;

    public abstract void Process(float[] l, float[] r, int count, float[] p);

    public abstract void Reset();

    /// <summary>How many samples of the sound BEFORE a jump the effect needs to sound as if it had been running all along (the mixer feeds it that much first).</summary>
    public virtual int TailSamples => 0;

    /// <summary>Kills denormal numbers (they make the CPU crawl when a signal dies away inside a feedback loop).</summary>
    protected static float Flush(float x) => MathF.Abs(x) < 1e-15f ? 0f : x;

    public static float DbToGain(float db) => db <= -95.5f ? 0f : MathF.Pow(10f, MathF.Min(db, 24f) / 20f);

    protected static float Clamp(float v, float lo, float hi) => float.IsFinite(v) ? Math.Clamp(v, lo, hi) : lo;
}

internal static class AudioFxFactory
{
    public static AudioFxProcessor? Create(string mode) => mode switch
    {
        AudioFxModes.Volume => new GainFx(),
        AudioFxModes.Pan => new PanFx(),
        AudioFxModes.Equalizer => new EqualizerFx(),
        AudioFxModes.Filter => new FilterFx(),
        AudioFxModes.Compressor => new CompressorFx(),
        AudioFxModes.Echo => new EchoFx(),
        AudioFxModes.Reverb => new ReverbFx(),
        AudioFxModes.Chorus => new ChorusFx(),
        AudioFxModes.Flanger => new FlangerFx(),
        AudioFxModes.Phaser => new PhaserFx(),
        AudioFxModes.Tremolo => new TremoloFx(),
        AudioFxModes.Distortion => new DistortionFx(),
        AudioFxModes.Bitcrusher => new BitcrusherFx(),
        AudioFxModes.RingMod => new RingModFx(),
        AudioFxModes.Pitch => new PitchShiftFx(),
        AudioFxModes.AutoWah => new AutoWahFx(),
        AudioFxModes.Spatial => new SpatialFx(),
        _ => null,
    };
}

/// <summary>Volume. [0] level in dB. The gain glides from the last value to the new one across each stretch (no zipper noise while a level is keyframed or dragged).</summary>
internal sealed class GainFx : AudioFxProcessor
{
    private float _gain = float.NaN;

    public override void Reset() => _gain = float.NaN;

    public override void Process(float[] l, float[] r, int count, float[] p)
    {
        float target = DbToGain(float.IsFinite(p[0]) ? p[0] : 0f);
        float g = float.IsNaN(_gain) ? target : _gain;
        float step = (target - g) / count;
        for (int i = 0; i < count; i++)
        {
            g += step;
            l[i] *= g;
            r[i] *= g;
        }
        _gain = target;
    }
}

/// <summary>Pan and width. [0] pan -100 (left) .. 100 (right), [1] width 0 (mono) .. 200 (extra wide), 100 = as recorded. Panning turns the far side down (balance), the near side stays as it is.</summary>
internal sealed class PanFx : AudioFxProcessor
{
    private float _gl = float.NaN;
    private float _gr;
    private float _w;

    public override void Reset() => _gl = float.NaN;

    public override void Process(float[] l, float[] r, int count, float[] p)
    {
        float pan = Clamp(p[0] / 100f, -1f, 1f);
        float width = Clamp(p[1] / 100f, 0f, 2f);
        float tl = MathF.Cos(MathF.Max(0f, pan) * MathF.PI / 2f);
        float tr = MathF.Cos(MathF.Max(0f, -pan) * MathF.PI / 2f);

        float gl = _gl, gr = _gr, w = _w;
        if (float.IsNaN(gl))
        {
            gl = tl;
            gr = tr;
            w = width;
        }
        float dl = (tl - gl) / count, dr = (tr - gr) / count, dw = (width - w) / count;
        for (int i = 0; i < count; i++)
        {
            gl += dl;
            gr += dr;
            w += dw;
            float mid = (l[i] + r[i]) * 0.5f;
            float side = (l[i] - r[i]) * 0.5f * w;
            l[i] = (mid + side) * gl;
            r[i] = (mid - side) * gr;
        }
        _gl = tl;
        _gr = tr;
        _w = width;
    }
}

/// <summary>A second order filter (RBJ cookbook) on both channels. Double precision state: low frequencies at 48 kHz need it.</summary>
internal sealed class BiquadStereo
{
    private double _b0 = 1, _b1, _b2, _a1, _a2;
    private double _z1l, _z2l, _z1r, _z2r;

    public void Reset() => _z1l = _z2l = _z1r = _z2r = 0.0;

    private void Set(double b0, double b1, double b2, double a0, double a1, double a2)
    {
        _b0 = b0 / a0;
        _b1 = b1 / a0;
        _b2 = b2 / a0;
        _a1 = a1 / a0;
        _a2 = a2 / a0;
    }

    private static void Basics(double hz, double q, out double cos, out double alpha)
    {
        double f = Math.Clamp(hz, 10.0, AudioFxProcessor.SampleRate * 0.45);
        double w0 = 2.0 * Math.PI * f / AudioFxProcessor.SampleRate;
        cos = Math.Cos(w0);
        alpha = Math.Sin(w0) / (2.0 * Math.Max(0.05, q));
    }

    public void LowPass(double hz, double q)
    {
        Basics(hz, q, out double c, out double a);
        Set((1 - c) / 2, 1 - c, (1 - c) / 2, 1 + a, -2 * c, 1 - a);
    }

    public void HighPass(double hz, double q)
    {
        Basics(hz, q, out double c, out double a);
        Set((1 + c) / 2, -(1 + c), (1 + c) / 2, 1 + a, -2 * c, 1 - a);
    }

    public void BandPass(double hz, double q)
    {
        Basics(hz, q, out double c, out double a);
        Set(a, 0, -a, 1 + a, -2 * c, 1 - a);
    }

    public void Notch(double hz, double q)
    {
        Basics(hz, q, out double c, out double a);
        Set(1, -2 * c, 1, 1 + a, -2 * c, 1 - a);
    }

    public void Peak(double hz, double db, double q)
    {
        Basics(hz, q, out double c, out double a);
        double amp = Math.Pow(10.0, db / 40.0);
        Set(1 + (a * amp), -2 * c, 1 - (a * amp), 1 + (a / amp), -2 * c, 1 - (a / amp));
    }

    public void LowShelf(double hz, double db)
    {
        Basics(hz, Math.Sqrt(0.5), out double c, out double _);
        double f = Math.Clamp(hz, 10.0, AudioFxProcessor.SampleRate * 0.45);
        double sin = Math.Sin(2.0 * Math.PI * f / AudioFxProcessor.SampleRate);
        double amp = Math.Pow(10.0, db / 40.0);
        double t = 2.0 * Math.Sqrt(amp) * (sin / 2.0 * Math.Sqrt(2.0)); // shelf slope 1
        Set(amp * ((amp + 1) - ((amp - 1) * c) + t), 2 * amp * ((amp - 1) - ((amp + 1) * c)), amp * ((amp + 1) - ((amp - 1) * c) - t),
            (amp + 1) + ((amp - 1) * c) + t, -2 * ((amp - 1) + ((amp + 1) * c)), (amp + 1) + ((amp - 1) * c) - t);
    }

    public void HighShelf(double hz, double db)
    {
        Basics(hz, Math.Sqrt(0.5), out double c, out double _);
        double f = Math.Clamp(hz, 10.0, AudioFxProcessor.SampleRate * 0.45);
        double sin = Math.Sin(2.0 * Math.PI * f / AudioFxProcessor.SampleRate);
        double amp = Math.Pow(10.0, db / 40.0);
        double t = 2.0 * Math.Sqrt(amp) * (sin / 2.0 * Math.Sqrt(2.0));
        Set(amp * ((amp + 1) + ((amp - 1) * c) + t), -2 * amp * ((amp - 1) + ((amp + 1) * c)), amp * ((amp + 1) + ((amp - 1) * c) - t),
            (amp + 1) - ((amp - 1) * c) + t, 2 * ((amp - 1) - ((amp + 1) * c)), (amp + 1) - ((amp - 1) * c) - t);
    }

    /// <summary>Transposed direct form II.</summary>
    public void Process(float[] l, float[] r, int count)
    {
        for (int i = 0; i < count; i++)
        {
            double x = l[i];
            double y = (_b0 * x) + _z1l;
            _z1l = (_b1 * x) - (_a1 * y) + _z2l;
            _z2l = (_b2 * x) - (_a2 * y);
            l[i] = (float)y;

            x = r[i];
            y = (_b0 * x) + _z1r;
            _z1r = (_b1 * x) - (_a1 * y) + _z2r;
            _z2r = (_b2 * x) - (_a2 * y);
            r[i] = (float)y;
        }
    }
}

/// <summary>Three band equalizer: low shelf, one bell, high shelf. [0] low dB, [1] low Hz, [2] mid dB, [3] mid Hz, [4] mid Q, [5] high dB, [6] high Hz. A band at 0 dB is not run at all.</summary>
internal sealed class EqualizerFx : AudioFxProcessor
{
    private readonly BiquadStereo _low = new(), _mid = new(), _high = new();
    private bool _lowOn, _midOn, _highOn;

    public override int TailSamples => 9600;

    public override void Reset()
    {
        _low.Reset();
        _mid.Reset();
        _high.Reset();
        _lowOn = _midOn = _highOn = false;
    }

    public override void Process(float[] l, float[] r, int count, float[] p)
    {
        _lowOn = Band(0, _low, _lowOn, p[0], p[1], 0.0, count, l, r);
        _midOn = Band(1, _mid, _midOn, p[2], p[3], p[4], count, l, r);
        _highOn = Band(2, _high, _highOn, p[5], p[6], 0.0, count, l, r);
    }

    /// <summary>kind: 0 low shelf, 1 bell, 2 high shelf. Returns whether the band is in use (a band that was just switched off forgets its memory).</summary>
    private static bool Band(int kind, BiquadStereo filter, bool wasOn, float gainDb, double hz, double q, int count, float[] l, float[] r)
    {
        bool on = float.IsFinite(gainDb) && Math.Abs(gainDb) >= 0.01f;
        if (on)
        {
            double gain = Math.Clamp(gainDb, -36f, 36f);
            if (kind == 0)
                filter.LowShelf(hz, gain);
            else if (kind == 1)
                filter.Peak(hz, gain, q);
            else
                filter.HighShelf(hz, gain);
            filter.Process(l, r, count);
        }
        else if (wasOn)
        {
            filter.Reset();
        }
        return on;
    }
}

/// <summary>Filter. [0] type (0 low-pass, 1 high-pass, 2 band-pass, 3 notch), [1] frequency Hz, [2] resonance Q, [3] slope (0 = 12 dB per octave, 1 = 24: two stages; low / high-pass only).</summary>
internal sealed class FilterFx : AudioFxProcessor
{
    private readonly BiquadStereo _a = new(), _b = new();
    private bool _bOn;

    public override int TailSamples => 4800;

    public override void Reset()
    {
        _a.Reset();
        _b.Reset();
        _bOn = false;
    }

    public override void Process(float[] l, float[] r, int count, float[] p)
    {
        int type = (int)MathF.Round(Clamp(p[0], 0f, 3f));
        double hz = Clamp(p[1], 10f, 20000f);
        double q = Clamp(p[2], 0.1f, 20f);
        bool steep = p[3] >= 0.5f && type <= 1;

        switch (type)
        {
            case 0:
                _a.LowPass(hz, q);
                if (steep)
                    _b.LowPass(hz, q);
                break;
            case 1:
                _a.HighPass(hz, q);
                if (steep)
                    _b.HighPass(hz, q);
                break;
            case 2:
                _a.BandPass(hz, q);
                break;
            default:
                _a.Notch(hz, q);
                break;
        }

        _a.Process(l, r, count);
        if (steep)
            _b.Process(l, r, count);
        else if (_bOn)
            _b.Reset();
        _bOn = steep;
    }
}

/// <summary>
/// Compressor (feed-forward, both channels share one gain so the picture of the stereo field stays put). [0] threshold dB, [1] ratio (n:1), [2] attack ms, [3] release ms, [4] make-up gain dB.
/// A 6 dB soft knee; the level is smoothed in dB.
/// </summary>
internal sealed class CompressorFx : AudioFxProcessor
{
    private const float Knee = 6f;
    private float _reduction; // dB of gain reduction right now (>= 0)

    public override int TailSamples => 9600;

    public override void Reset() => _reduction = 0f;

    public override void Process(float[] l, float[] r, int count, float[] p)
    {
        float threshold = Clamp(p[0], -80f, 0f);
        float ratio = Clamp(p[1], 1f, 100f);
        float attack = MathF.Exp(-1f / (Clamp(p[2], 0.1f, 1000f) * 0.001f * SampleRate));
        float release = MathF.Exp(-1f / (Clamp(p[3], 1f, 5000f) * 0.001f * SampleRate));
        float makeup = Clamp(p[4], 0f, 36f);
        float slope = (1f / ratio) - 1f;

        float env = _reduction;
        for (int i = 0; i < count; i++)
        {
            float peak = MathF.Max(MathF.Abs(l[i]), MathF.Abs(r[i]));
            float level = 20f * MathF.Log10(MathF.Max(peak, 1e-6f));
            float over = level - threshold;

            float target; // wanted gain reduction in dB
            if (2f * over < -Knee)
                target = 0f;
            else if (2f * MathF.Abs(over) <= Knee)
                target = -slope * (over + (Knee / 2f)) * (over + (Knee / 2f)) / (2f * Knee);
            else
                target = -slope * over;

            float coef = target > env ? attack : release;
            env = Flush((coef * env) + ((1f - coef) * target));

            float g = DbToGain(makeup - env);
            l[i] *= g;
            r[i] *= g;
        }
        _reduction = env;
    }
}

/// <summary>
/// Echo. [0] time ms, [1] feedback % (each repeat this much of the one before), [2] mix % (level of the repeats; the original stays as it is),
/// [3] mode (0 = normal, 1 = ping-pong: the repeats jump from one side to the other).
/// </summary>
internal sealed class EchoFx : AudioFxProcessor
{
    private const int Capacity = 65536; // > 1 s at 48 kHz, a power of two
    private const int Mask = Capacity - 1;

    private readonly float[] _bufL = new float[Capacity];
    private readonly float[] _bufR = new float[Capacity];
    private int _w;

    public override int TailSamples => 96000;

    public override void Reset()
    {
        Array.Clear(_bufL);
        Array.Clear(_bufR);
        _w = 0;
    }

    public override void Process(float[] l, float[] r, int count, float[] p)
    {
        int delay = Math.Clamp((int)MathF.Round(Clamp(p[0], 1f, 1000f) * SampleRate / 1000f), 1, Capacity - 1);
        float feedback = Clamp(p[1], 0f, 95f) / 100f;
        float mix = Clamp(p[2], 0f, 100f) / 100f;
        bool pingPong = p[3] >= 0.5f;

        int w = _w;
        for (int i = 0; i < count; i++)
        {
            int rd = (w - delay) & Mask;
            float dl = _bufL[rd];
            float dr = _bufR[rd];
            float xl = l[i];
            float xr = r[i];

            if (pingPong)
            {
                _bufL[w] = Flush((0.5f * (xl + xr)) + (dr * feedback));
                _bufR[w] = Flush(dl * feedback);
            }
            else
            {
                _bufL[w] = Flush(xl + (dl * feedback));
                _bufR[w] = Flush(xr + (dr * feedback));
            }

            l[i] = xl + (dl * mix);
            r[i] = xr + (dr * mix);
            w = (w + 1) & Mask;
        }
        _w = w;
    }
}

/// <summary>
/// Reverb (the classic Freeverb layout: eight damped comb filters and four all-pass filters per side, the right side slightly longer so the two differ).
/// [0] room size %, [1] damping % (how fast the highs die away), [2] width % (stereo spread of the tail), [3] mix % (0 = dry, 100 = only the reverb).
/// </summary>
internal sealed class ReverbFx : AudioFxProcessor
{
    private static readonly int[] CombTuning = [1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617];
    private static readonly int[] AllpassTuning = [556, 441, 341, 225];
    private const int Spread = 23;
    private const float InputGain = 0.015f;
    private const float AllpassFeedback = 0.5f;
    private const float WetLevel = 3f;

    private readonly float[][] _combL = new float[8][], _combR = new float[8][];
    private readonly float[][] _apL = new float[4][], _apR = new float[4][];
    private readonly int[] _ciL = new int[8], _ciR = new int[8], _aiL = new int[4], _aiR = new int[4];
    private readonly float[] _storeL = new float[8], _storeR = new float[8];

    public ReverbFx()
    {
        double k = SampleRate / 44100.0;
        for (int i = 0; i < 8; i++)
        {
            _combL[i] = new float[(int)Math.Round(CombTuning[i] * k)];
            _combR[i] = new float[(int)Math.Round((CombTuning[i] + Spread) * k)];
        }
        for (int i = 0; i < 4; i++)
        {
            _apL[i] = new float[(int)Math.Round(AllpassTuning[i] * k)];
            _apR[i] = new float[(int)Math.Round((AllpassTuning[i] + Spread) * k)];
        }
    }

    public override int TailSamples => 72000;

    public override void Reset()
    {
        for (int i = 0; i < 8; i++)
        {
            Array.Clear(_combL[i]);
            Array.Clear(_combR[i]);
            _ciL[i] = _ciR[i] = 0;
            _storeL[i] = _storeR[i] = 0f;
        }
        for (int i = 0; i < 4; i++)
        {
            Array.Clear(_apL[i]);
            Array.Clear(_apR[i]);
            _aiL[i] = _aiR[i] = 0;
        }
    }

    public override void Process(float[] l, float[] r, int count, float[] p)
    {
        float room = Clamp(p[0], 0f, 100f) / 100f;
        float feedback = 0.7f + (0.28f * room);
        float damp1 = Clamp(p[1], 0f, 100f) / 100f * 0.4f;
        float damp2 = 1f - damp1;
        float width = Clamp(p[2], 0f, 100f) / 100f;
        float mix = Clamp(p[3], 0f, 100f) / 100f;

        // a bigger room rings louder: this evens it out so the reverb is about as loud as the sound at every room size
        float wetScale = WetLevel * MathF.Sqrt(1f - (feedback * feedback)) / 0.7f;
        float wet1 = mix * wetScale * ((width * 0.5f) + 0.5f);
        float wet2 = mix * wetScale * ((1f - width) * 0.5f);
        float dry = 1f - mix;

        for (int n = 0; n < count; n++)
        {
            float xl = l[n];
            float xr = r[n];
            float input = (xl + xr) * InputGain;
            float outL = 0f, outR = 0f;

            for (int c = 0; c < 8; c++)
            {
                float[] bl = _combL[c];
                int il = _ciL[c];
                float leftOut = bl[il];
                _storeL[c] = Flush((leftOut * damp2) + (_storeL[c] * damp1));
                bl[il] = Flush(input + (_storeL[c] * feedback));
                _ciL[c] = ++il >= bl.Length ? 0 : il;
                outL += leftOut;

                float[] br = _combR[c];
                int ir = _ciR[c];
                float rightOut = br[ir];
                _storeR[c] = Flush((rightOut * damp2) + (_storeR[c] * damp1));
                br[ir] = Flush(input + (_storeR[c] * feedback));
                _ciR[c] = ++ir >= br.Length ? 0 : ir;
                outR += rightOut;
            }

            for (int a = 0; a < 4; a++)
            {
                float[] al = _apL[a];
                int jl = _aiL[a];
                float bufL = al[jl];
                al[jl] = Flush(outL + (bufL * AllpassFeedback));
                outL = bufL - outL;
                _aiL[a] = ++jl >= al.Length ? 0 : jl;

                float[] ar = _apR[a];
                int jr = _aiR[a];
                float bufR = ar[jr];
                ar[jr] = Flush(outR + (bufR * AllpassFeedback));
                outR = bufR - outR;
                _aiR[a] = ++jr >= ar.Length ? 0 : jr;
            }

            l[n] = (xl * dry) + (outL * wet1) + (outR * wet2);
            r[n] = (xr * dry) + (outR * wet1) + (outL * wet2);
        }
    }
}
