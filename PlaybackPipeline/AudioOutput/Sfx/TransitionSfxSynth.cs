namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using System;

/// <summary>
/// Makes the transition sound effects from nothing but maths. Pure functions of (sound, length, accent, seed), so playback, scrubbing and export always hear the same samples,
/// and the same transition always sounds the same (the seed comes from the transition's id, so two transitions of one kind differ a little).
/// Output: interleaved stereo float at <see cref="Rate"/>.
/// <para>
/// <b>Quality</b>: pink (not white) noise, band-limited oscillators (PolyBLEP, no aliasing), time-varying state-variable filters that stay stable while they sweep, decorrelated
/// stereo, and a stereo reverb on every sound (<see cref="Master"/>) that gives it room and body, then gentle saturation and a peak normalise.
/// </para>
/// <para>
/// <b>Length</b>: the sound itself (the "meat") is exactly as long as its transition and is stretched over it; the reverb then rings out AFTER the transition for
/// <see cref="TailFrames"/> more frames, so the rendered file is the transition's length plus that tail. <b>Accent</b>: the one moment that matters (the swell of a whoosh, the hit of an impact)
/// sits where <see cref="AccentFraction"/> says, which is the cut of the transition.
/// </para>
/// </summary>
internal static class TransitionSfxSynth
{
    public const int Rate = AudioEngine.SampleRate;

    /// <summary>Bump when a sound's algorithm changes: it is part of the cache file name, so old renders are not reused.</summary>
    public const int Version = 10;

    /// <summary>Overall level of all the effects (their peaks stay well under dialogue and music).</summary>
    private const float MasterGain = 0.85f;

    private const double TwoPi = Math.PI * 2.0;

    /// <summary>The longest sound made (a transition longer than this gets a sound that ends before it does).</summary>
    private const double MaxSeconds = 20.0;

    // =========================================================================
    // SHAPE OF EACH SOUND
    // =========================================================================

    /// <summary>How long the sound itself is for a transition of <paramref name="seconds"/>: exactly as long as the transition. EVERY sound is stretched over that time. The file is <see cref="TailFrames"/> longer (the reverb).</summary>
    public static int LengthFrames(string id, double seconds)
    {
        _ = id;
        double s = double.IsFinite(seconds) ? Math.Min(seconds, MaxSeconds) : 0.0;
        return Math.Max(512, (int)Math.Round(s * Rate));
    }

    /// <summary>
    /// Where the sound's main moment sits in the transition (0..1): the cut. Sweeps swell toward it; an impact builds up to it and rings out after it.
    /// The other sounds ignore it (they start with the transition).
    /// </summary>
    public static double AccentFraction(string id, double cut)
    {
        _ = id;
        return Math.Clamp(double.IsFinite(cut) ? cut : 0.5, 0.0, 1.0);
    }

    private static float Target(string id) =>
        MasterGain
        * (id switch
        {
            "swish" => 0.50f,
            "riser" => 0.55f,
            "impact" => 0.90f,
            "glitch" => 0.45f,
            "zap" => 0.50f,
            "pop" => 0.76f,
            "shimmer" => 0.40f,
            "tapestop" => 0.50f,
            _ => 0.66f,
        });

    /// <summary>(reverb amount, room size 0..1) of each sound: how much space it sits in.</summary>
    private static (float Wet, float Room) Space(string id) =>
        id switch
        {
            "swish" => (0.14f, 0.45f),
            "riser" => (0.28f, 0.70f),
            "impact" => (0.42f, 0.85f),
            "glitch" => (0.08f, 0.30f),
            "zap" => (0.22f, 0.50f),
            "pop" => (0.09f, 0.24f),
            "shimmer" => (0.38f, 0.80f),
            "tapestop" => (0.15f, 0.50f),
            _ => (0.20f, 0.55f), // whoosh
        };

    /// <summary>
    /// How many frames the reverb of a sound rings on after the transition has ended: the bigger the room of the sound, the longer. The file ends with a soft fade, so
    /// the tail dies away instead of being cut.
    /// </summary>
    public static int TailFrames(string id) => (int)Math.Round((0.35 + (1.65 * Space(id).Room)) * Rate);

    /// <summary>The samples of a sound: <paramref name="frames"/> stereo frames of the sound itself followed by <see cref="TailFrames"/> frames of reverb, interleaved L R.</summary>
    /// <param name="accent">The value <see cref="AccentFraction"/> returned for this sound.</param>
    public static float[] Render(string id, int frames, double accent, uint seed)
    {
        frames = Math.Max(64, frames);
        accent = double.IsFinite(accent) ? Math.Clamp(accent, 0.0, 1.0) : 0.5;
        int tail = TailFrames(id);
        float[] b = new float[(frames + tail) * 2]; // the generators fill the first `frames`; the rest stays silent for the reverb to ring in
        var rng = new Rng(seed ^ Fnv(id));

        switch (id)
        {
            case "swish":
                Swish(b, frames, accent, ref rng);
                break;
            case "riser":
                Riser(b, frames, accent, ref rng);
                break;
            case "impact":
                Impact(b, frames, accent, ref rng);
                break;
            case "glitch":
                Glitch(b, frames, accent, ref rng);
                break;
            case "zap":
                Zap(b, frames, ref rng);
                break;
            case "pop":
                Pop(b, frames, ref rng);
                break;
            case "shimmer":
                Shimmer(b, frames, accent, ref rng);
                break;
            case "tapestop":
                TapeStop(b, frames, ref rng);
                break;
            default:
                Whoosh(b, frames, accent, ref rng);
                break;
        }

        (float wet, float room) = Space(id);
        Master(b, frames, tail, wet, room, Target(id));
        return b;
    }

    // =========================================================================
    // THE SOUNDS
    // =========================================================================

    /// <summary>
    /// A silky, cinematic pass-by: raw pink noise swept through non-resonant 2-pole Butterworth passband filters (dynamic HP 155→70 Hz and Doppler-shifted LP 230→~2800 Hz)
    /// with a gentle 5.2 kHz 1-pole silk cap, a broad non-resonant trailing air wake, a tasteful centered low-air cushion, slow wind drift, and peak-anchored stereo motion.
    /// </summary>
    private static void Whoosh(float[] b, int n, double accent, ref Rng rng)
    {
        double dur = n / (double)Rate;
        double peak = Math.Clamp(accent, 0.28, 0.72);
        double speedScale = Math.Clamp(Math.Pow(0.85 / Math.Max(dur, 0.25), 0.20), 0.85, 1.15);
        double pitchJitter = rng.Range(0.93f, 1.07f);
        double panWidth = rng.Range(0.42f, 0.52f);
        const double w = 0.24;

        var pinkL = new Pink();
        var pinkR = new Pink();
        var pinkSub = new Pink();
        var subLp = new Tpt();
        var bodyHpL = new Tpt();
        var bodyHpR = new Tpt();
        var bodyLpL = new Tpt();
        var bodyLpR = new Tpt();
        var wakeL = new Tpt();
        var wakeR = new Tpt();

        // Gentle 5.2 kHz 1-pole silk cap removes brittle upper fizz while leaving 1.2-4 kHz airy and open
        double silkL = 0.0;
        double silkR = 0.0;
        double silkCoef = 1.0 - Math.Exp(-TwoPi * 5200.0 / Rate);

        // Ultra-smooth slow 2-pole wind drift (2.2 Hz, gentle amplitude swell)
        double g1L = 0.0;
        double g2L = 0.0;
        double g1R = 0.0;
        double g2R = 0.0;
        double gustCoef = 1.0 - Math.Exp(-TwoPi * 2.2 / Rate);
        double subPhase = 0.0;

        for (int i = 0; i < n; i++)
        {
            double x = i / (double)n;
            double dx = x - peak;
            double dist = Math.Sqrt((w * w) + (dx * dx));

            double doppler = 1.0 / (1.0 + (0.24 * (dx / dist)));
            double pan = (2.0 / Math.PI) * Math.Atan(dx / (w * 1.25)) * panWidth;

            double off = 0.016 * Math.Sin(Math.PI * x);
            double env = Swell(x, peak, 1.15, 1.40);
            double envL = Swell(Math.Clamp(x + off, 0.0, 1.0), peak, 1.15, 1.40);
            double envR = Swell(Math.Clamp(x - off, 0.0, 1.0), peak, 1.15, 1.40);
            double wakeEnv = Swell(Math.Max(0.0, x - 0.022), peak, 1.15, 1.65);

            double pl = pinkL.Next(rng.Bi());
            double pr = pinkR.Next(rng.Bi());
            double ps = pinkSub.Next(rng.Bi());

            g1L += gustCoef * (rng.Bi() - g1L);
            g2L += gustCoef * (g1L - g2L);
            g1R += gustCoef * (rng.Bi() - g1R);
            g2R += gustCoef * (g1R - g2R);
            double gustL = 1.0 + (Math.Tanh(g2L * 18.0) * 0.06);
            double gustR = 1.0 + (Math.Tanh(g2R * 18.0) * 0.06);

            // Layer 1: Main silky non-resonant swept wind
            double lpBase = 230.0 * pitchJitter * speedScale;
            double lpFcL = lpBase * Math.Pow(12.0, Math.Pow(envL, 0.85)) * doppler;
            double lpFcR = lpBase * Math.Pow(12.0, Math.Pow(envR, 0.85)) * doppler * 1.04;
            double hpFc = 155.0 - (85.0 * env);
            bodyHpL.Process(pl, hpFc, 0.55, out _, out _, out double bhL);
            bodyLpL.Process(bhL, lpFcL, 0.58, out double bl, out _, out _);
            silkL += silkCoef * (bl - silkL);
            bodyHpR.Process(pr, hpFc, 0.55, out _, out _, out double bhR);
            bodyLpR.Process(bhR, lpFcR, 0.58, out double br, out _, out _);
            silkR += silkCoef * (br - silkR);

            // Layer 2: Broad non-resonant trailing air wake
            double wakeFc = 360.0 * pitchJitter * speedScale * Math.Pow(5.5, Math.Pow(wakeEnv, 0.90)) * doppler;
            wakeL.Process(pl, wakeFc, 0.65, out _, out double wlOut, out _);
            wakeR.Process(pr, wakeFc * 1.05, 0.65, out _, out double wrOut, out _);

            // Layer 3: Tasteful centered warm air cushion
            double subFc = 80.0 + (110.0 * env);
            subLp.Process(ps, subFc, 0.58, out double subWind, out _, out _);
            double subFreq = (48.0 + (26.0 * env)) * doppler * (0.95 + (0.05 * pitchJitter));
            subPhase += TwoPi * subFreq / Rate;
            double subTone = Math.Sin(subPhase) * Math.Pow(env, 2.2) * 0.05;
            double sub = (subWind * 0.42 * env) + subTone;

            double sl = ((silkL * 1.15) + (wlOut * 0.42 * wakeEnv)) * envL * gustL;
            double sr = ((silkR * 1.15) + (wrOut * 0.42 * wakeEnv)) * envR * gustR;

            PanGains(pan, out double pgl, out double pgr);
            b[i * 2] = (float)((sub * 0.45) + (sl * pgl * 1.35));
            b[(i * 2) + 1] = (float)((sub * 0.45) + (sr * pgr * 1.35));
        }
    }

    /// <summary>A fast, bright pass: pink noise through two narrow band-passes that rise from ~1.4 kHz to ~8 kHz, with a hiss of air, thrown hard from one side to the other.</summary>
    private static void Swish(float[] b, int n, double accent, ref Rng rng)
    {
        double peak = Math.Clamp(accent, 0.25, 0.70);
        var pinkL = new Pink();
        var pinkR = new Pink();
        var aL = new Tpt();
        var aR = new Tpt();
        var bL = new Tpt();
        var bR = new Tpt();
        var airL = new Tpt();
        var airR = new Tpt();

        for (int i = 0; i < n; i++)
        {
            double x = i / (double)n;
            double env = Swell(x, peak, 0.7, 2.0);
            double wl = rng.Bi();
            double wr = rng.Bi();
            double fc = 1400.0 * Math.Pow(6.0, x);

            aL.Process(pinkL.Next(wl), fc, 2.2, out _, out double a1, out _);
            bL.Process(a1, fc * 1.05, 2.2, out _, out double l2, out _);
            aR.Process(pinkR.Next(wr), fc * 1.02, 2.2, out _, out double a2, out _);
            bR.Process(a2, fc * 1.07, 2.2, out _, out double r2, out _);

            airL.Process(wl, fc * 1.5, 0.7, out _, out _, out double al);
            airR.Process(wr, fc * 1.5, 0.7, out _, out _, out double ar);

            double sl = ((l2 * 5.0) + (al * 0.18)) * env;
            double sr = ((r2 * 5.0) + (ar * 0.18)) * env;

            PanGains(Lerp(-0.9, 0.9, x), out double gl, out double gr);
            b[i * 2] = (float)(sl * gl * 1.414);
            b[(i * 2) + 1] = (float)(sr * gr * 1.414);
        }
    }

    /// <summary>
    /// A tension riser: a stack of detuned band-limited saws (and one an octave down) climbing in pitch through an opening low-pass, a rising noise wash, and a growing
    /// tremolo. It builds to the accent and then dies away over the rest of the transition.
    /// </summary>
    private static void Riser(float[] b, int n, double accent, ref Rng rng)
    {
        double peak = Math.Clamp(accent, 0.30, 1.0);
        double[] ratio = [1.0, 1.0062, 0.9938, 0.5];
        double[] ph = new double[4];
        double[] s = new double[4];
        var lpL = new Tpt();
        var lpR = new Tpt();
        var nbL = new Tpt();
        var nbR = new Tpt();
        var pinkL = new Pink();
        var pinkR = new Pink();
        double lfo = 0.0;

        for (int i = 0; i < n; i++)
        {
            double x = i / (double)n;
            double rise = Math.Min(x / peak, 1.0);
            double env = x <= peak ? Math.Pow(rise, 2.2) : Math.Exp(-((x - peak) / Math.Max(1.0 - peak, 0.05)) * 4.5); // dies away over what is left of the transition

            double f = 110.0 * Math.Pow(2.0, 3.6 * rise);
            for (int k = 0; k < 4; k++)
            {
                double dt = Math.Min(f * ratio[k] / Rate, 0.4);
                ph[k] += dt;
                ph[k] -= Math.Floor(ph[k]);
                s[k] = Saw(ph[k], dt);
            }
            double sl = (s[0] + s[1] + (0.8 * s[3])) * 0.3;
            double sr = (s[0] + s[2] + (0.8 * s[3])) * 0.3;

            double fc = 350.0 + (6500.0 * Math.Pow(rise, 1.6));
            lpL.Process(sl, fc, 0.9, out double l1, out _, out _);
            lpR.Process(sr, fc, 0.9, out double r1, out _, out _);

            double nfc = 600.0 + (7000.0 * Math.Pow(rise, 1.3));
            double ng = 0.9 * Math.Pow(rise, 1.5);
            nbL.Process(pinkL.Next(rng.Bi()), nfc, 1.2, out _, out double nl, out _);
            nbR.Process(pinkR.Next(rng.Bi()), nfc, 1.2, out _, out double nr, out _);

            lfo += TwoPi * (5.0 + (22.0 * rise)) / Rate;
            double trem = 0.82 + (0.18 * Math.Sin(lfo));

            b[i * 2] = (float)((l1 + (nl * ng)) * env * trem);
            b[(i * 2) + 1] = (float)((r1 + (nr * ng)) * env * trem);
        }
    }

    /// <summary>
    /// A cinematic hit: a rising suck-in of noise up to the cut, then a pitch-dropping sub boom, a burst of noise through a closing low-pass, a crack and a rumbling tail.
    /// The boom and its tail are stretched over what is left of the transition.
    /// </summary>
    private static void Impact(float[] b, int n, double accent, ref Rng rng)
    {
        int hit = Math.Clamp((int)(Math.Min(accent, 0.85) * n), 0, n - 1); // leaves at least 15 % of the transition for the ring-out
        double ring = Math.Max(1, n - hit);
        const double NaturalRing = 1.46; // seconds the decays below were designed for; stretched to the ring-out
        var suckL = new Tpt();
        var suckR = new Tpt();
        var pinkL = new Pink();
        var pinkR = new Pink();
        var punchL = new Tpt();
        var punchR = new Tpt();
        var crackL = new Tpt();
        var crackR = new Tpt();
        var rumbleL = new Tpt();
        var rumbleR = new Tpt();
        double phase = 0.0;

        for (int i = 0; i < n; i++)
        {
            double l;
            double r;
            if (i < hit)
            {
                double x = i / (double)hit;
                double env = x * x * x * 0.35;
                double fc = 600.0 + (5000.0 * x);
                suckL.Process(pinkL.Next(rng.Bi()), fc, 0.8, out _, out double a, out _);
                suckR.Process(pinkR.Next(rng.Bi()), fc * 1.03, 0.8, out _, out double c, out _);
                l = a * env * 2.5;
                r = c * env * 2.5;
            }
            else
            {
                double t = (i - hit) / (double)Rate;             // real time: only the crack uses it
                double tn = (i - hit) / ring * NaturalRing;       // time as the decays know it, stretched over the ring-out
                double f = 38.0 + (130.0 * Math.Exp(-tn * 14.0));
                phase += TwoPi * f / Rate;
                double body = Math.Sin(phase) * Math.Exp(-tn * 3.4);

                double wl = rng.Bi();
                double wr = rng.Bi();
                double pfc = 150.0 + (3500.0 * Math.Exp(-tn * 18.0));
                double pe = Math.Exp(-tn * 14.0);
                punchL.Process(wl, pfc, 0.7, out double pl, out _, out _);
                punchR.Process(wr, pfc, 0.7, out double pr, out _, out _);

                double ce = Math.Exp(-t * 700.0) * 0.5;
                crackL.Process(wl, 2500.0, 0.7, out _, out _, out double cl);
                crackR.Process(wr, 2500.0, 0.7, out _, out _, out double cr);

                double te = Math.Exp(-tn * 2.2) * 0.6;
                rumbleL.Process(rng.Bi(), 170.0, 0.8, out _, out double ul, out _);
                rumbleR.Process(rng.Bi(), 170.0, 0.8, out _, out double ur, out _);

                l = body + (pl * pe * 1.3) + (cl * ce) + (ul * te);
                r = body + (pr * pe * 1.3) + (cr * ce) + (ur * te);
            }
            b[i * 2] = (float)l;
            b[(i * 2) + 1] = (float)r;
        }
    }

    /// <summary>Digital stutter: short gated bursts of bit-crushed square / saw / noise at random pitches and positions, denser toward the accent.</summary>
    private static void Glitch(float[] b, int n, double accent, ref Rng rng)
    {
        double peak = Math.Clamp(accent, 0.25, 0.85);
        int segStart = 0;
        int segEnd = 0;
        int kind = 0;
        float freq = 400f;
        int hold = 8;
        int holdCount = 0;
        float held = 0f;
        float level = 1f;
        double phase = 0.0;
        float gl = 1f;
        float gr = 1f;

        for (int i = 0; i < n; i++)
        {
            if (i >= segEnd)
            {
                segStart = i;
                segEnd = i + Math.Max(64, (int)(rng.Range(0.012f, 0.07f) * Rate));
                float dense = Swell(i / (double)n, peak, 1.0, 1.0);
                kind = rng.Next() > 0.25f + (0.65f * dense) ? 0 : 1 + rng.Int(0, 3);
                freq = rng.Range(180f, 2600f);
                hold = rng.Int(3, 28);
                holdCount = 0;
                level = rng.Range(0.5f, 1f);
                phase = 0.0;
                Pan(rng.Bi() * 0.9f, out gl, out gr);
            }

            float o = 0f;
            if (kind != 0)
            {
                phase += freq / Rate;
                phase -= Math.Floor(phase);
                float raw = kind switch
                {
                    1 => phase < 0.5 ? 1f : -1f,
                    2 => rng.Bi(),
                    _ => (float)((2.0 * phase) - 1.0),
                };
                if (holdCount++ % hold == 0)
                    held = raw;
                float crushed = MathF.Round(held * 7f) / 7f;
                float edge = MathF.Min(1f, MathF.Min(i - segStart, segEnd - i) / 48f);
                o = crushed * level * edge * Swell(i / (double)n, peak, 0.6, 1.0);
            }
            b[i * 2] = o * gl * 1.414f;
            b[(i * 2) + 1] = o * gr * 1.414f;
        }
    }

    /// <summary>
    /// A laser: a band-limited saw / square pair (slightly detuned left / right) falling from ~2.7 kHz to ~140 Hz over the whole transition through a resonant, closing low-pass,
    /// with a crackle at the start.
    /// </summary>
    private static void Zap(float[] b, int n, ref Rng rng)
    {
        double phL = 0.0;
        double phR = 0.0;
        var fL = new Tpt();
        var fR = new Tpt();

        for (int i = 0; i < n; i++)
        {
            double t = i / (double)Rate;
            double x = i / (double)n;
            double f = 140.0 + (2600.0 * Math.Exp(-x * 7.0)); // the fall takes the whole transition
            double dtL = Math.Min(f / Rate, 0.4);
            double dtR = Math.Min(f * 1.004 / Rate, 0.4);
            phL += dtL;
            phL -= Math.Floor(phL);
            phR += dtR;
            phR -= Math.Floor(phR);

            double rawL = (0.6 * Saw(phL, dtL)) + (0.4 * Square(phL, dtL));
            double rawR = (0.6 * Saw(phR, dtR)) + (0.4 * Square(phR, dtR));
            double fc = 800.0 + (5200.0 * Math.Exp(-x * 5.0));
            fL.Process(rawL, fc, 2.0, out double l, out _, out _);
            fR.Process(rawR, fc, 2.0, out double r, out _, out _);

            double crackle = rng.Bi() * 0.08 * Math.Exp(-t * 40.0);
            double env = (1.0 - Math.Exp(-t * 900.0)) * Math.Exp(-x * 3.0); // quick attack, then a decay that spans the whole transition
            b[i * 2] = (float)((l + crackle) * env);
            b[(i * 2) + 1] = (float)((r + crackle) * env);
        }
    }

    /// <summary>
    /// A crisp, juicy Helmholtz pop layered in real time:
    /// <list type="bullet">
    /// <item>a tiny pre-pop suction pull right before the burst, clearing the master fade-in;</item>
    /// <item>a snappy upward-chirping resonant cavity body (sweeping rapidly from ~250 Hz to ~850–1000 Hz with fast-decaying warm harmonics and zero sustained tone);</item>
    /// <item>a tight low-frequency pressure thump for tactile weight;</item>
    /// <item>a stereo-decorrelated plosive air snap that gives the consonant bite;</item>
    /// <item>a short puff of air and whisper-quiet warm room settle so the sound sits naturally in space across any transition length.</item>
    /// </list>
    /// </summary>
    private static void Pop(float[] b, int n, ref Rng rng)
    {
        double t0 = Math.Min(0.0045, (n / (double)Rate) * 0.15);
        double fStart = rng.Range(225f, 275f);
        double fEnd = fStart * rng.Range(3.2f, 3.8f);
        double pitchTau = rng.Range(0.0065f, 0.0090f);
        double bodyTau = rng.Range(0.0110f, 0.0145f);
        double snapFc = rng.Range(2000f, 2600f);

        double phase = 0.0;
        double thumpPhase = 0.0;
        var preL = new Tpt();
        var preR = new Tpt();
        var bodyLp = new Tpt();
        var snapL = new Tpt();
        var snapR = new Tpt();
        var crispL = new Tpt();
        var crispR = new Tpt();
        var puffL = new Tpt();
        var puffR = new Tpt();
        var bedL = new Tpt();
        var bedR = new Tpt();
        var pinkL = new Pink();
        var pinkR = new Pink();

        for (int i = 0; i < n; i++)
        {
            double t = i / (double)Rate;
            double x = i / (double)n;
            double wl = rng.Bi();
            double wr = rng.Bi();
            double pl = pinkL.Next(wl);
            double pr = pinkR.Next(wr);

            if (t < t0)
            {
                double p = t / Math.Max(t0, 1e-6);
                double sucEnv = p * p * p * 0.045;
                preL.Process(pl, 650.0, 0.7, out double sl, out _, out _);
                preR.Process(pr, 650.0, 0.7, out double sr, out _, out _);
                b[i * 2] = (float)(sl * sucEnv);
                b[(i * 2) + 1] = (float)(sr * sucEnv);
                continue;
            }

            double u = t - t0;

            // Layer 1: Upward-chirping resonant cavity body (real-time decay, no sustained tone)
            double f = fStart + ((fEnd - fStart) * (1.0 - Math.Exp(-u / pitchTau)));
            phase += TwoPi * f / Rate;
            double rawTone = Math.Sin(phase)
                + (0.18 * Math.Exp(-u / 0.006) * Math.Sin((2.0 * phase) + 0.35))
                + (0.05 * Math.Exp(-u / 0.0035) * Math.Sin(3.0 * phase));
            bodyLp.Process(rawTone, 3200.0, 0.65, out double bodyFilt, out _, out _);
            double body = bodyFilt * (1.0 - Math.Exp(-u / 0.0012)) * Math.Exp(-u / bodyTau);

            // Layer 2: Tight pressure thump
            double tf = 58.0 + (100.0 * Math.Exp(-u / 0.0055));
            thumpPhase += TwoPi * tf / Rate;
            double thump = Math.Sin(thumpPhase) * (1.0 - Math.Exp(-u / 0.0005)) * Math.Exp(-u / 0.0075) * 0.32;

            // Layer 3: Crisp stereo plosive air snap
            snapL.Process(wl, snapFc, 0.95, out _, out double snL, out _);
            snapR.Process(wr, snapFc * 1.12, 0.95, out _, out double snR, out _);
            crispL.Process(wl, snapFc * 2.0, 0.85, out _, out double crL, out _);
            crispR.Process(wr, snapFc * 2.15, 0.85, out _, out double crR, out _);
            double snapEnv = (1.0 - Math.Exp(-u / 0.00022)) * Math.Exp(-u / 0.0026);
            double crispEnv = (1.0 - Math.Exp(-u / 0.00018)) * Math.Exp(-u / 0.0015);
            double plosL = Math.Tanh((snL * snapEnv * 1.25) + (crL * crispEnv * 0.60)) * 0.42;
            double plosR = Math.Tanh((snR * snapEnv * 1.25) + (crR * crispEnv * 0.60)) * 0.42;

            // Layer 4: Short air puff + whisper-quiet warm room settle
            puffL.Process(pl, 1400.0, 0.7, out _, out double pfL, out _);
            puffR.Process(pr, 1500.0, 0.7, out _, out double pfR, out _);
            double puffEnv = (1.0 - Math.Exp(-u / 0.003)) * Math.Exp(-u / 0.022) * 0.045;

            double bedFc = 380.0 - (180.0 * x);
            bedL.Process(pl, bedFc, 0.6, out double bdL, out _, out _);
            bedR.Process(pr, bedFc, 0.6, out double bdR, out _, out _);
            double bedEnv = (1.0 - Math.Exp(-u / 0.015)) * Math.Exp(-x * 0.9) * 0.0050;

            double centre = body + thump;
            b[i * 2] = (float)(centre + plosL + (pfL * puffEnv) + (bdL * bedEnv));
            b[(i * 2) + 1] = (float)(centre + plosR + (pfR * puffEnv) + (bdR * bedEnv));
        }
    }

    private static readonly float[] ShimmerNotes = [1568f, 1760f, 2093f, 2349f, 2637f, 3136f, 3520f, 4186f]; // G A C D E pentatonic, high register

    /// <summary>Sparkle: many bell-like pings (a fundamental and two inharmonic partials) on a pentatonic scale, scattered across the stereo field and clustered around the accent.</summary>
    private static void Shimmer(float[] b, int n, double accent, ref Rng rng)
    {
        double peak = Math.Clamp(accent, 0.2, 0.9);
        double lengthSeconds = n / (double)Rate;
        int pings = Math.Clamp((int)(lengthSeconds * 22.0), 8, 44);
        int ringMax = Rate * 7 / 10;
        double[] ratios = [1.0, 2.76, 5.40];
        double[] amps = [1.0, 0.30, 0.12];
        double[] speeds = [1.0, 1.7, 2.6];

        for (int p = 0; p < pings; p++)
        {
            // Start times follow the swell (rejection sampling, bounded so it always ends)
            float x = rng.Next();
            for (int guard = 0; guard < 16 && rng.Next() > Swell(x, peak, 1.0, 1.0); guard++)
                x = rng.Next();

            int start = (int)(x * n * 0.95f);
            double f = ShimmerNotes[rng.Int(0, ShimmerNotes.Length)] * (rng.Next() < 0.2f ? 0.5 : 1.0);
            double amp = rng.Range(0.35f, 1f);
            double decay = rng.Range(4.5f, 8f);
            Pan(rng.Bi(), out float gl, out float gr);

            int len = Math.Min(ringMax, n - start);
            for (int k = 0; k < len; k++)
            {
                double t = k / (double)Rate;
                double attack = Math.Min(1.0, t / 0.0015);
                double s = 0.0;
                for (int m = 0; m < 3; m++)
                {
                    double pf = f * ratios[m];
                    if (pf < Rate * 0.45)
                        s += amps[m] * Math.Sin(TwoPi * pf * t) * Math.Exp(-t * decay * speeds[m]);
                }
                s *= attack * amp * 0.5;
                b[(start + k) * 2] += (float)(s * gl);
                b[((start + k) * 2) + 1] += (float)(s * gr);
            }
        }
    }

    /// <summary>
    /// A tape machine winding down: a chord of band-limited saws (slightly detuned left / right, with wow) whose pitch and brightness fall away together, over a soft noise bed.
    /// The end of the sound is the stop.
    /// </summary>
    private static void TapeStop(float[] b, int n, ref Rng rng)
    {
        double[] ratio = [1.0, 1.4983, 2.0];
        double[] weight = [1.0, 0.6, 0.5];
        double[] phL = new double[3];
        double[] phR = new double[3];
        var lpL = new Tpt();
        var lpR = new Tpt();
        var nzL = new Tpt();
        var nzR = new Tpt();
        var pinkL = new Pink();
        var pinkR = new Pink();

        for (int i = 0; i < n; i++)
        {
            double t = i / (double)Rate;
            double x = i / (double)n;
            double slow = Math.Pow(1.0 - x, 2.4);
            double wow = 1.0 + (0.012 * Math.Sin(TwoPi * 6.2 * t) * (1.0 - slow));
            double f = (14.0 + (260.0 * slow)) * wow;

            double sl = 0.0;
            double sr = 0.0;
            for (int k = 0; k < 3; k++)
            {
                double dl = Math.Min(f * ratio[k] / Rate, 0.4);
                double dr = Math.Min(f * ratio[k] * 1.005 / Rate, 0.4);
                phL[k] += dl;
                phL[k] -= Math.Floor(phL[k]);
                phR[k] += dr;
                phR[k] -= Math.Floor(phR[k]);
                sl += Saw(phL[k], dl) * weight[k];
                sr += Saw(phR[k], dr) * weight[k];
            }

            double fc = 250.0 + (4500.0 * slow);
            lpL.Process(sl * 0.35, fc, 0.9, out double l1, out _, out _);
            lpR.Process(sr * 0.35, fc, 0.9, out double r1, out _, out _);
            nzL.Process(pinkL.Next(rng.Bi()), 600.0, 0.7, out double n1, out _, out _);
            nzR.Process(pinkR.Next(rng.Bi()), 600.0, 0.7, out double n2, out _, out _);

            double env = Math.Sqrt(1.0 - x);
            b[i * 2] = (float)((l1 + (n1 * 0.8 * (1.0 - x))) * env);
            b[(i * 2) + 1] = (float)((r1 + (n2 * 0.8 * (1.0 - x))) * env);
        }
    }

    // =========================================================================
    // THE FINAL STAGE
    // =========================================================================

    /// <summary>
    /// Every sound goes through the same last steps: the sound itself eases to silence over its last stretch (so it never ends abruptly where the transition ends),
    /// a stereo reverb (room and body) that keeps ringing into the <paramref name="tail"/> after it, a 25 Hz high-pass (no DC, no sub rumble that eats headroom),
    /// gentle saturation (rounds the peaks instead of clipping them), a peak normalise to <paramref name="target"/>, a short fade in and a soft fade out over the end of the tail.
    /// <paramref name="body"/> = frames of the sound itself, <paramref name="tail"/> = frames of reverb after it (the buffer is body + tail long).
    /// </summary>
    private static void Master(float[] b, int body, int tail, float wet, float room, float target)
    {
        int n = body + tail;
        var reverb = new Reverb(room);
        double hpCoef = Math.Exp(-TwoPi * 25.0 / Rate);
        double hpInL = 0.0;
        double hpInR = 0.0;
        double hpOutL = 0.0;
        double hpOutR = 0.0;

        // The dry sound eases out over the last 12 % of the transition (at least 30 ms, at most 0.25 s); the reverb carries on from there
        int dryFade = Math.Clamp((int)(body * 0.12), Math.Min((int)(0.030 * Rate), body / 4), (int)(0.25 * Rate));
        int dryStart = body - dryFade;

        float peak = 0f;
        for (int i = 0; i < n; i++)
        {
            double dryGain = i < dryStart ? 1.0 : i < body ? 0.5 + (0.5 * Math.Cos(Math.PI * (i - dryStart) / dryFade)) : 0.0;
            double dl = Finite(b[i * 2]) * dryGain;
            double dr = Finite(b[(i * 2) + 1]) * dryGain;
            reverb.Process(dl, dr, out double rl, out double rr);
            double l = dl + (wet * rl);
            double r = dr + (wet * rr);

            // one-pole high-pass
            double yl = hpCoef * (hpOutL + l - hpInL);
            double yr = hpCoef * (hpOutR + r - hpInR);
            hpInL = l;
            hpInR = r;
            hpOutL = yl;
            hpOutR = yr;

            b[i * 2] = (float)yl;
            b[(i * 2) + 1] = (float)yr;
            peak = Math.Max(peak, Math.Max(MathF.Abs((float)yl), MathF.Abs((float)yr)));
        }

        // Saturate: scale the loudest point to 0.9, round it off, then normalise to the target level
        if (peak > 1e-6f)
        {
            float pre = 0.9f / peak;
            float norm = 1f / MathF.Tanh(1.4f * 0.9f);
            float post = 0f;
            for (int i = 0; i < b.Length; i++)
            {
                b[i] = MathF.Tanh(1.4f * b[i] * pre) * norm;
                post = Math.Max(post, MathF.Abs(b[i]));
            }
            if (post > 1e-6f)
            {
                float g = target / post;
                for (int i = 0; i < b.Length; i++)
                    b[i] *= g;
            }
        }

        int fadeIn = Math.Min(n / 4, (int)(0.003 * Rate));
        for (int i = 0; i < fadeIn; i++)
        {
            float g = i / (float)fadeIn;
            b[i * 2] *= g;
            b[(i * 2) + 1] *= g;
        }

        // The end of the tail: the last 60 % of it glides to silence on a raised cosine that eases in softly, so the echo dies away instead of being cut
        int fadeOut = Math.Min(tail, Math.Max((int)(0.030 * Rate), (int)(tail * 0.6)));
        for (int i = 0; i < fadeOut; i++)
        {
            float c = 0.5f - (0.5f * MathF.Cos(MathF.PI * i / fadeOut)); // 0 at the very last sample, 1 where the fade starts
            float g = c * (0.35f + (0.65f * c));
            int j = n - 1 - i;
            b[j * 2] *= g;
            b[(j * 2) + 1] *= g;
        }
    }

    private static double Finite(float v) => float.IsFinite(v) ? v : 0.0;

    // =========================================================================
    // TOOLS
    // =========================================================================

    /// <summary>0 at both ends, 1 at <paramref name="peak"/>: a sine-squared rise and a cosine-squared fall, so the level is continuous at the peak. The powers bend each side.</summary>
    private static float Swell(double x, double peak, double attackPower, double releasePower)
    {
        peak = Math.Clamp(peak, 0.05, 0.95);
        x = Math.Clamp(x, 0.0, 1.0);
        if (x < peak)
            return (float)Math.Pow(Math.Sin(x / peak * Math.PI / 2.0), 2.0 * attackPower);
        return (float)Math.Pow(Math.Max(0.0, Math.Cos((x - peak) / (1.0 - peak) * Math.PI / 2.0)), 2.0 * releasePower);
    }

    /// <summary>Equal-power pan: -1 left, 0 centre, 1 right.</summary>
    private static void Pan(float pan, out float left, out float right)
    {
        float a = (Math.Clamp(pan, -1f, 1f) + 1f) * MathF.PI / 4f;
        left = MathF.Cos(a);
        right = MathF.Sin(a);
    }

    private static void PanGains(double pan, out double left, out double right)
    {
        double a = (Math.Clamp(pan, -1.0, 1.0) + 1.0) * Math.PI / 4.0;
        left = Math.Cos(a);
        right = Math.Sin(a);
    }

    private static double Lerp(double a, double b, double t) => a + ((b - a) * t);

    /// <summary>Band-limited saw (PolyBLEP): <paramref name="p"/> is the phase 0..1, <paramref name="dt"/> the phase step per sample. No aliasing, so it stays clean up high.</summary>
    private static double Saw(double p, double dt) => ((2.0 * p) - 1.0) - PolyBlep(p, dt);

    /// <summary>Band-limited square (PolyBLEP), 50 % duty.</summary>
    private static double Square(double p, double dt)
    {
        double q = p + 0.5;
        q -= Math.Floor(q);
        return (p < 0.5 ? 1.0 : -1.0) + PolyBlep(p, dt) - PolyBlep(q, dt);
    }

    private static double PolyBlep(double t, double dt)
    {
        if (dt <= 0.0)
            return 0.0;
        if (t < dt)
        {
            t /= dt;
            return t + t - (t * t) - 1.0;
        }
        if (t > 1.0 - dt)
        {
            t = (t - 1.0) / dt;
            return (t * t) + t + t + 1.0;
        }
        return 0.0;
    }

    /// <summary>A hash of the sound's name that is the same on every run (string.GetHashCode is not).</summary>
    private static uint Fnv(string s)
    {
        uint h = 2166136261u;
        foreach (char c in s)
            h = unchecked((h ^ c) * 16777619u);
        return h;
    }

    /// <summary>A fast xorshift generator: a sound is a pure function of its seed.</summary>
    private struct Rng
    {
        private uint _s;

        public Rng(uint seed) => _s = seed == 0 ? 0x9E3779B9u : seed;

        public uint NextU()
        {
            _s ^= _s << 13;
            _s ^= _s >> 17;
            _s ^= _s << 5;
            return _s;
        }

        /// <summary>[0, 1)</summary>
        public float Next() => (NextU() >> 8) * (1f / 16777216f);

        /// <summary>[-1, 1)</summary>
        public float Bi() => (Next() * 2f) - 1f;

        public float Range(float lo, float hi) => lo + ((hi - lo) * Next());

        /// <summary>[lo, hi)</summary>
        public int Int(int lo, int hi) => lo + (int)(NextU() % (uint)(hi - lo));
    }

    /// <summary>Pink (1/f) noise from white (Paul Kellet's filter): much more natural than white for wind and air, which have most of their energy low down.</summary>
    private struct Pink
    {
        private double _b0;
        private double _b1;
        private double _b2;

        public double Next(double white)
        {
            _b0 = (0.99765 * _b0) + (white * 0.0990460);
            _b1 = (0.96300 * _b1) + (white * 0.2965164);
            _b2 = (0.57000 * _b2) + (white * 1.0526913);
            return (_b0 + _b1 + _b2 + (white * 0.1848)) * 0.35;
        }
    }

    /// <summary>
    /// A topology-preserving (Zavalishin / Cytomic) state-variable filter. Unlike the simple Chamberlin one it is stable at every cutoff up to Nyquist and while the cutoff
    /// moves every sample, which the sweeps here do all the time. <c>q</c> is the resonance (0.5 = no peak, higher = narrower / more ringing).
    /// Outputs: low-pass, band-pass (peak gain 1) and high-pass.
    /// </summary>
    private struct Tpt
    {
        private double _s1;
        private double _s2;

        public void Process(double x, double fc, double q, out double low, out double band, out double high)
        {
            fc = Math.Clamp(fc, 20.0, Rate * 0.45);
            double g = Math.Tan(Math.PI * fc / Rate);
            double k = 1.0 / Math.Max(q, 0.1);
            double a1 = 1.0 / (1.0 + (g * (g + k)));
            double a2 = g * a1;
            double a3 = g * a2;

            double v3 = x - _s2;
            double v1 = (a1 * _s1) + (a2 * v3);
            double v2 = _s2 + (a2 * _s1) + (a3 * v3);
            _s1 = (2.0 * v1) - _s1;
            _s2 = (2.0 * v2) - _s2;

            low = v2;
            band = k * v1;
            high = x - (k * v1) - v2;
        }
    }

    /// <summary>
    /// A stereo room (Freeverb layout: eight damped feedback combs and four all-passes per side, the right side a little longer). <c>room</c> 0..1 sets the decay.
    /// The input is scaled so the reverb's output has about the level of its input, which makes the "wet" amount in <see cref="Master"/> mean what it says.
    /// </summary>
    private sealed class Reverb
    {
        private static readonly int[] CombTune = [1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617];
        private static readonly int[] AllpassTune = [556, 441, 341, 225];
        private const int Spread = 23;
        private const double Damping = 0.4;

        private readonly double[][] _comb = new double[16][];
        private readonly int[] _combPos = new int[16];
        private readonly double[] _combStore = new double[16];
        private readonly double[][] _allpass = new double[8][];
        private readonly int[] _allpassPos = new int[8];
        private readonly double _feedback;
        private readonly double _gain;

        public Reverb(float room)
        {
            double scale = Rate / 44100.0;
            for (int i = 0; i < 8; i++)
            {
                _comb[i] = new double[(int)Math.Round(CombTune[i] * scale)];
                _comb[i + 8] = new double[(int)Math.Round((CombTune[i] + Spread) * scale)];
            }
            for (int i = 0; i < 4; i++)
            {
                _allpass[i] = new double[(int)Math.Round(AllpassTune[i] * scale)];
                _allpass[i + 4] = new double[(int)Math.Round((AllpassTune[i] + Spread) * scale)];
            }
            _feedback = 0.70 + (0.28 * Math.Clamp(room, 0f, 1f));
            _gain = 0.3 * Math.Sqrt(1.0 - (_feedback * _feedback)) / Math.Sqrt(8.0); // 0.3: measured, brings the output to about the level of the input (the all-passes and the combs' sum add ~10 dB)
        }

        public void Process(double inL, double inR, out double outL, out double outR)
        {
            double input = (inL + inR) * 0.5 * _gain;
            double l = 0.0;
            double r = 0.0;
            for (int i = 0; i < 8; i++)
            {
                l += Comb(i, input);
                r += Comb(i + 8, input);
            }
            for (int i = 0; i < 4; i++)
            {
                l = Allpass(i, l);
                r = Allpass(i + 4, r);
            }
            outL = l;
            outR = r;
        }

        private double Comb(int index, double input)
        {
            double[] buf = _comb[index];
            int pos = _combPos[index];
            double y = buf[pos];
            _combStore[index] = (y * (1.0 - Damping)) + (_combStore[index] * Damping);
            buf[pos] = input + (_combStore[index] * _feedback);
            _combPos[index] = pos + 1 >= buf.Length ? 0 : pos + 1;
            return y;
        }

        private double Allpass(int index, double input)
        {
            double[] buf = _allpass[index];
            int pos = _allpassPos[index];
            double held = buf[pos];
            buf[pos] = input + (held * 0.5);
            _allpassPos[index] = pos + 1 >= buf.Length ? 0 : pos + 1;
            return held - input;
        }
    }
}
