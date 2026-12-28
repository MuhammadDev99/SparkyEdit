namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using System;

/// <summary>
/// The ONE place where an <see cref="AudioPlan"/> becomes sound: the live engine (playback and scrub grains) and the export both call <see cref="Mix"/>, so what is heard is what is exported.
/// Per segment: the source, then the clip's audio EFFECTS (the whole clip long) and those of the adjustment layers above it (only where each layer sits), then the 2 ms fades at the cuts and the audio TRANSITIONS (crossfades, fades: only where they sit).
/// </summary>
internal static class AudioMixer
{
    /// <summary>2 ms at a cut, so clip edges do not click.</summary>
    public const int FadeFrames = 96;

    /// <summary>The effects work in stretches of this many samples (10 ms): the size of their buffers and how often an animated parameter is read.</summary>
    public const int Chunk = 480;

    /// <summary>Adds the plan's audio for the samples [n0, n0 + frames) to <paramref name="dst"/> (interleaved stereo, index 0 = sample n0).</summary>
    /// <param name="scrub">A scrub grain: effects use their scrub memory and the heavy ones (echo, reverb) are skipped.</param>
    public static void Mix(AudioPlan plan, Span<float> dst, long n0, int frames, bool scrub = false)
    {
        long n1 = n0 + frames;
        foreach (AudioSegment s in plan.Segments)
        {
            if (s.N0 >= n1)
                break; // sorted by start
            if (s.N1 <= n0)
                continue;

            long a = Math.Max(s.N0, n0);
            long b = Math.Min(s.N1, n1);
            if (s.Fx != null)
            {
                MixWithEffects(s, dst, n0, a, b, scrub);
                continue;
            }

            PanGains(s.Pan, out float panL, out float panR);

            float pkL = 0f, pkR = 0f;
            for (long n = a; n < b; n++)
            {
                double pos, step;
                if (s.TimeMap != null)
                    s.TimeMap.SampleAt(n, out pos, out step);
                else
                {
                    pos = s.Pos0 + (s.Step * (n - s.N0));
                    step = s.Step;
                }
                s.Source.ReadBandLimited(pos, step, out float l, out float r);
                float g = GainAt(s, n);
                int i = (int)(n - n0) * 2;
                float oL = l * g * panL;
                float oR = r * g * panR;
                dst[i] += oL;
                dst[i + 1] += oR;
                float aL = MathF.Abs(oL), aR = MathF.Abs(oR);
                if (aL > pkL) pkL = aL;
                if (aR > pkR) pkR = aR;
            }
            if (!scrub)
                AudioMeterHub.AccumulateTrack(s.TrackIndex, pkL, pkR);
        }

        if (!scrub && frames > 0 && dst.Length >= frames * 2)
        {
            AudioMeterHub.ReportMaster(dst.Slice(0, frames * 2));
            AudioMeterHub.CommitTracks();
        }
    }

    private static void PanGains(float pan, out float panL, out float panR)
    {
        panL = 1f;
        panR = 1f;
        if (MathF.Abs(pan) > 0.001f)
        {
            float angle = (Math.Clamp(pan, -1f, 1f) + 1f) * (MathF.PI * 0.25f);
            const float sqrt2 = 1.41421356f;
            panL = MathF.Cos(angle) * sqrt2;
            panR = MathF.Sin(angle) * sqrt2;
        }
    }

    /// <summary>The level the cut fades and the transitions give sample <paramref name="n"/> of the segment.</summary>
    private static float GainAt(AudioSegment s, long n)
    {
        float g = 1f;
        long fromStart = n - s.N0;
        long fromEnd = s.N1 - 1 - n;
        if (s.FadeIn && fromStart < FadeFrames)
            g = (fromStart + 1) / (float)(FadeFrames + 1);
        if (s.FadeOut && fromEnd < FadeFrames)
            g = Math.Min(g, (fromEnd + 1) / (float)(FadeFrames + 1));
        if (s.Envelopes != null)
            g *= s.EnvelopeGain(n); // an audio transition (crossfade / fade in / fade out)
        return g * s.Gain;
    }

    private static void MixWithEffects(AudioSegment s, Span<float> dst, long n0, long a, long b, bool scrub)
    {
        AudioFxChain chain = s.Fx!;
        AudioFxState? state = scrub ? s.ScrubState : s.PlayState;
        if (state == null)
        {
            state = chain.CreateState(scrub); // normally made earlier (AudioPlan.PrepareStates); here only when it was missed
            if (scrub)
                s.ScrubState = state;
            else
                s.PlayState = state;
        }

        // Not where the last call stopped (first call, a seek, a scrub grain, a new plan): forget, then run the sound just BEFORE this spot through the effects
        // (output thrown away) so that a filter, a delay line or a reverb tail sounds as if it had been running all along. Two halves of a razor cut
        // join without a fade: the sound before the join belongs to this clip's effects as well, so the warm-up may start before the segment.
        if (state.Next != a)
        {
            state.Reset();
            long earliest = s.FadeIn ? s.N0 : 0;
            long pre = Math.Min(state.Tail, a - earliest);
            if (pre > 0)
                Run(s, chain, state, default, false, n0, a - pre, a);
        }

        Run(s, chain, state, dst, true, n0, a, b);
        state.Next = b;
    }

    private static void Run(AudioSegment s, AudioFxChain chain, AudioFxState state, Span<float> dst, bool write, long n0, long from, long to)
    {
        float[] l = state.L;
        float[] r = state.R;
        float[] p = state.P;
        AudioFxStage[] stages = chain.Stages;

        for (long start = from; start < to; start += Chunk)
        {
            int count = (int)Math.Min(Chunk, to - start);
            for (int i = 0; i < count; i++)
            {
                long n = start + i;
                double pos, step;
                if (s.TimeMap != null)
                    s.TimeMap.SampleAt(n, out pos, out step);
                else
                {
                    pos = s.Pos0 + (s.Step * (n - s.N0));
                    step = s.Step;
                }
                s.Source.ReadBandLimited(pos, step, out float sl, out float sr);
                l[i] = sl;
                r[i] = sr;
            }

            long middle = start + (count / 2);
            for (int k = 0; k < stages.Length; k++)
            {
                AudioFxProcessor? proc = state.Procs[k];
                if (proc == null)
                    continue;
                AudioFxStage stage = stages[k];

                // An adjustment layer's effect only acts where its layer sits: outside, the sound passes untouched (and the effect forgets everything, so it starts clean when the layer begins)
                if (!stage.Touches(start, start + count))
                {
                    state.Active[k] = false;
                    continue;
                }
                if (stage.Ranged && !state.Active[k])
                {
                    proc.Reset();
                    state.Active[k] = true;
                }

                stage.Fill(p, middle);
                if (proc is SpatialFx spatial)
                    spatial.Locate(s, start - s.N0, scrub: ReferenceEquals(state, s.ScrubState), write: write);

                // Master strength: less than 100 % = the dry sound mixed back in (the processor still runs, so its memory stays in step)
                float share = stage.MasterAt(middle);
                if (share >= 0.9999f && stage.FullyInside(start, start + count))
                {
                    proc.Process(l, r, count, p);
                    continue;
                }

                Array.Copy(l, state.DryL, count);
                Array.Copy(r, state.DryR, count);
                proc.Process(l, r, count, p);
                if (!stage.Ranged)
                {
                    for (int i = 0; i < count; i++)
                    {
                        l[i] = state.DryL[i] + ((l[i] - state.DryL[i]) * share);
                        r[i] = state.DryR[i] + ((r[i] - state.DryR[i]) * share);
                    }
                    continue;
                }

                // At the edge of the layer: the share follows the layer's fade in / out sample by sample
                for (int i = 0; i < count; i++)
                {
                    float w = share * stage.RangeShareAt(start + i);
                    l[i] = state.DryL[i] + ((l[i] - state.DryL[i]) * w);
                    r[i] = state.DryR[i] + ((r[i] - state.DryR[i]) * w);
                }
            }

            if (!write)
                continue;

            PanGains(s.Pan, out float panL, out float panR);
            float pkL = 0f, pkR = 0f;
            for (int i = 0; i < count; i++)
            {
                long n = start + i;
                float g = GainAt(s, n);
                int o = (int)(n - n0) * 2;
                float oL = l[i] * g * panL;
                float oR = r[i] * g * panR;
                dst[o] += oL;
                dst[o + 1] += oR;
                float aL = MathF.Abs(oL), aR = MathF.Abs(oR);
                if (aL > pkL) pkL = aL;
                if (aR > pkR) pkR = aR;
            }
            if (!ReferenceEquals(state, s.ScrubState))
                AudioMeterHub.AccumulateTrack(s.TrackIndex, pkL, pkR);
        }
    }
}
