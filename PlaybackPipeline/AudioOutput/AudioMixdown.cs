namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.IO;
using System.Threading;

/// <summary>
/// Renders the timeline's audio of a range into a 16-bit stereo 48 kHz WAV file (for the export). It mixes exactly like <see cref="AudioEngine"/> does
/// for playback: the same <see cref="AudioPlan"/> (nested sequences flattened, speed changes and reversed clips applied), the same 2 ms fades at the cuts,
/// the same hard limit at full scale. <see cref="Plan"/> reads the editor's lists, so it runs on the UI thread; <see cref="WriteWav"/> touches only the
/// plan and can run anywhere.
/// </summary>
internal static class AudioMixdown
{
    public enum WavFormat
    {
        Pcm16,
        Pcm24,
        Float32,
    }

    private const int Block = 4800;     // 100 ms

    public const int SampleRate = AudioEngine.SampleRate;

    /// <summary>The first / end (exclusive) output sample of a frame range on the timeline.</summary>
    public static (long N0, long N1) SampleRange(Timeline timeline, int startFrame, int endFrame)
    {
        double fps = timeline.FrameRate.ToFps();
        return ((long)Math.Round(startFrame / fps * SampleRate), (long)Math.Round(endFrame / fps * SampleRate));
    }

    /// <summary>UI thread. The audio of the timeline, or null when no audio reaches into [n0, n1) (a clip, or the sound effect of a transition). <paramref name="transitionSounds"/> false leaves those effects out (music analysis).</summary>
    public static AudioPlan? Plan(Timeline timeline, long n0, long n1, bool transitionSounds = true)
    {
        using IDisposable timelineEars = SceneListener.UseTimelineCamera(); // a file always has what the timeline's camera hears, never the Scene Viewer's
        AudioPlan plan = AudioPlanBuilder.Build(timeline, null, transitionSounds);
        foreach (AudioSegment s in plan.Segments)
        {
            if (s.N0 < n1 && s.N1 > n0)
                return plan;
        }
        return null;
    }

    /// <summary>UI thread. The audio of ONE clip only (its own speed / reverse / fades), or null when the clip makes no sound.</summary>
    public static AudioPlan? PlanForClip(Timeline timeline, Clip clip, long n0, long n1)
    {
        using IDisposable timelineEars = SceneListener.UseTimelineCamera();
        AudioPlan plan = AudioPlanBuilder.Build(timeline, clip);
        foreach (AudioSegment s in plan.Segments)
        {
            if (s.N0 < n1 && s.N1 > n0)
                return plan;
        }
        return null;
    }

    /// <summary>Writes the samples [n0, n1) of the plan to <paramref name="path"/>. <paramref name="progress"/> gets 0..1.</summary>
    public static void WriteWav(AudioPlan plan, long n0, long n1, string path, Action<double>? progress, CancellationToken ct, WavFormat format = WavFormat.Pcm16)
    {
        // 3D speakers: the export waits for the GPU render, so the file never has a missing speaker in it
        SpatialAudioService.RenderBlocking(plan, ct);

        long total = Math.Max(0, n1 - n0);
        using FileStream file = new(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
        WriteHeader(file, total, format);

        int bytesPerSample = format switch
        {
            WavFormat.Pcm24 => 3,
            WavFormat.Float32 => 4,
            _ => 2,
        };
        float[] mix = new float[Block * 2];
        byte[] pcm = new byte[Block * 2 * bytesPerSample];

        for (long pos = n0; pos < n1; pos += Block)
        {
            ct.ThrowIfCancellationRequested();
            int count = (int)Math.Min(Block, n1 - pos);
            Array.Clear(mix, 0, count * 2);
            Mix(plan, mix, pos, count);

            int sampleCount = count * 2;
            switch (format)
            {
                case WavFormat.Pcm24:
                    for (int i = 0; i < sampleCount; i++)
                    {
                        int v = (int)Math.Round(Math.Clamp(mix[i], -1f, 1f) * 8388607f);
                        int o = i * 3;
                        pcm[o] = (byte)(v & 0xFF);
                        pcm[o + 1] = (byte)((v >> 8) & 0xFF);
                        pcm[o + 2] = (byte)((v >> 16) & 0xFF);
                    }
                    break;
                case WavFormat.Float32:
                    Buffer.BlockCopy(mix, 0, pcm, 0, sampleCount * 4);
                    break;
                default:
                    for (int i = 0; i < sampleCount; i++)
                    {
                        short v = (short)Math.Round(Math.Clamp(mix[i], -1f, 1f) * 32767f);
                        pcm[i * 2] = (byte)(v & 0xFF);
                        pcm[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
                    }
                    break;
            }
            file.Write(pcm, 0, sampleCount * bytesPerSample);
            progress?.Invoke(total == 0 ? 1 : (double)(pos - n0 + count) / total);
        }
    }

    /// <summary>
    /// Samples [n0, n1) of the plan as ONE channel in memory, for analysis (beat detection), not for files: both channels averaged, then every
    /// <paramref name="decimate"/> samples averaged into one (rate = <see cref="SampleRate"/> / decimate). Same mixing as <see cref="WriteWav"/>; touches only the plan, so run it off the UI thread.
    /// </summary>
    public static float[] RenderMono(AudioPlan plan, long n0, long n1, int decimate, CancellationToken ct)
    {
        if (decimate < 1 || Block % decimate != 0)
            decimate = 1;
        SpatialAudioService.RenderBlocking(plan, ct);

        long total = Math.Max(0, n1 - n0);
        float[] result = new float[total / decimate];
        float[] mix = new float[Block * 2];
        float scale = 0.5f / decimate;
        long written = 0;

        for (long pos = n0; pos < n1; pos += Block)
        {
            ct.ThrowIfCancellationRequested();
            int count = (int)Math.Min(Block, n1 - pos);
            Array.Clear(mix, 0, count * 2);
            Mix(plan, mix, pos, count);

            for (int i = 0; i + decimate <= count && written < result.Length; i += decimate)
            {
                float sum = 0f;
                for (int k = 0; k < decimate; k++)
                    sum += mix[(i + k) * 2] + mix[(i + k) * 2 + 1];
                result[written++] = Math.Clamp(sum * scale, -1f, 1f);
            }
        }
        return written == result.Length ? result : result.AsSpan(0, (int)written).ToArray();
    }

    /// <summary>The same mixing as the live engine (<see cref="AudioMixer"/>): clip effects, cut fades, transitions.</summary>
    private static void Mix(AudioPlan plan, Span<float> dst, long n0, int frames) => AudioMixer.Mix(plan, dst, n0, frames);

    private static void WriteHeader(Stream s, long frames, WavFormat format)
    {
        ushort bits = format switch
        {
            WavFormat.Pcm24 => 24,
            WavFormat.Float32 => 32,
            _ => 16,
        };
        ushort blockAlign = (ushort)(2 * (bits / 8));
        ushort formatTag = format == WavFormat.Float32 ? (ushort)3 : (ushort)1;
        long dataBytes = frames * blockAlign;
        using BinaryWriter w = new(s, System.Text.Encoding.ASCII, leaveOpen: true);
        w.Write("RIFF"u8);
        w.Write((uint)Math.Min(uint.MaxValue, 36 + dataBytes));
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16u);
        w.Write(formatTag);
        w.Write((ushort)2);          // stereo
        w.Write((uint)SampleRate);
        w.Write((uint)(SampleRate * blockAlign));
        w.Write(blockAlign);
        w.Write(bits);
        w.Write("data"u8);
        w.Write((uint)Math.Min(uint.MaxValue, dataBytes));
    }
}
