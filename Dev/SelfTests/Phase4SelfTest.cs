namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.Features;
using SparkyEdit.PlaybackPipeline.AudioOutput;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.IO;
using System.Threading;

/// <summary>
/// <c>SparkyEdit --phase4-test</c> checks Phase 4 audio features without an audio device or GUI:
/// LoudnessMeter (LUFS/peak), SidechainDucker, Track mixer properties + TrackDto round-trip, and 16/24/32f WAV mixdown.
/// </summary>
public static class Phase4SelfTest
{
    public const string Flag = "--phase4-test";

    public static int Run(string[] args)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "sparky-phase4-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            TestLoudnessMeter();
            TestSidechainDucker();
            TestPanOnFxPath(tempRoot);
            TestTrackDtoRoundTrip(tempRoot);
            TestWavFormats(tempRoot);
            Console.WriteLine("Phase4SelfTest: all passed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Phase4SelfTest FAILED: {ex.Message}\n{ex}");
            return 1;
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void Check(string name, bool ok)
    {
        if (!ok)
            throw new InvalidOperationException($"Check failed: {name}");
    }

    private static void TestLoudnessMeter()
    {
        var meter = new LoudnessMeter();
        int frames = 48000 / 2; // 0.5 s @ 48 kHz
        float[] stereo = new float[frames * 2];
        float amp = MathF.Pow(10f, -14f / 20f);
        for (int i = 0; i < frames; i++)
        {
            float s = amp * MathF.Sin(2f * MathF.PI * 1000f * i / 48000f);
            stereo[i * 2] = s;
            stereo[i * 2 + 1] = s;
        }

        AudioMeterSnapshot snap = meter.Process(stereo);
        Check("peak matches amplitude", MathF.Abs(snap.PeakL - amp) < 0.01f);
        Check("LUFS in expected range for -14 dBFS 1kHz sine", snap.MomentaryLufs > -16f && snap.MomentaryLufs < -9f);
    }

    private static void TestSidechainDucker()
    {
        int frames = 24000;
        float[] key = new float[frames * 2];
        float[] target = new float[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            key[i * 2] = key[i * 2 + 1] = 0.5f;    // loud dialogue key
            target[i * 2] = target[i * 2 + 1] = 1f; // full-scale music bed
        }

        SidechainDucker.Apply(key, target, 48000, thresholdDb: -24f, duckDb: -12f);
        float ducked = target[(frames - 1) * 2];
        Check("target ducked near -12 dB (~0.251)", ducked < 0.30f && ducked > 0.20f);
    }

    private static void TestPanOnFxPath(string root)
    {
        const int frames = 480;
        string wav = Path.Combine(root, "pan_test.wav");
        using (var fs = File.Create(wav))
        using (var bw = new BinaryWriter(fs))
        {
            int dataBytes = frames * 2 * 2;
            bw.Write("RIFF"u8);
            bw.Write(36 + dataBytes);
            bw.Write("WAVE"u8);
            bw.Write("fmt "u8);
            bw.Write(16);
            bw.Write((ushort)1); // PCM
            bw.Write((ushort)2); // stereo
            bw.Write(48000);
            bw.Write(48000 * 4);
            bw.Write((ushort)4);
            bw.Write((ushort)16);
            bw.Write("data"u8);
            bw.Write(dataBytes);
            short sample = (short)(short.MaxValue / 2); // ~0.5
            for (int i = 0; i < frames; i++)
            {
                bw.Write(sample);
                bw.Write(sample);
            }
        }

        using WavSource? src = WavSource.Open(wav);
        Check("pan test wav opened", src != null);

        var stage = new AudioFxStage
        {
            Mode = "volume",
            Params = [new AudioFxParam(0.0, null)], // 0 dB = unity gain
            C = 0,
            D = 1,
            Fps = 30,
            ClipStart = 0,
        };
        stage.Freeze();
        AudioFxChain? fx = AudioFxChain.Create([stage], null);
        Check("fx chain created", fx != null);

        foreach (float pan in new[] { -1f, 1f })
        {
            var seg = new AudioSegment
            {
                N0 = 0,
                N1 = frames,
                Source = src!,
                Pos0 = 0,
                Step = 1,
                FadeIn = false,
                FadeOut = false,
                Gain = 1f,
                Pan = pan,
                Fx = fx,
            };
            float[] dst = new float[frames * 2];
            AudioMixer.Mix(new AudioPlan([seg]), dst, 0, frames, scrub: true);
            int mid = (frames / 2) * 2;
            float l = MathF.Abs(dst[mid]);
            float r = MathF.Abs(dst[mid + 1]);
            float active = pan < 0 ? l : r;
            float silent = pan < 0 ? r : l;
            float expected = 0.5f * MathF.Sqrt(2f);
            Check($"fx pan={pan} silent near 0 (got {silent:F4})", silent < 0.01f);
            Check($"fx pan={pan} active near {expected:F3} (got {active:F4})", MathF.Abs(active - expected) < 0.05f);
        }
    }

    private static void TestTrackDtoRoundTrip(string root)
    {
        string proj = Path.Combine(root, "MixerTest.sparky");
        var file = new SparkyFile
        {
            Format = SparkyFormat.Magic,
            FormatVersion = SparkyFormat.CurrentVersion,
            SavedAtUtc = DateTime.UtcNow.ToString("O"),
            WrittenBy = "Phase4SelfTest",
            Project = new ProjectDto { Name = "MixerTest", ActiveTimelineId = 1 },
            Timelines =
            [
                new TimelineDto
                {
                    Id = 1,
                    Name = "MixerTest",
                    Tracks =
                    [
                        new TrackDto { Index = 0, AudioGainDb = -6.5f, AudioPan = -0.5f, IsMuted = true, IsSolo = false },
                        new TrackDto { Index = 1, AudioGainDb = 3.0f, AudioPan = 0.75f, IsMuted = false, IsSolo = true },
                    ],
                },
            ],
        };

        SparkyIo.Write(proj, file);
        SparkyFile read = SparkyIo.Read(proj);
        Check("track 0 gain/pan/mute preserved", MathF.Abs(read.Timelines[0].Tracks[0].AudioGainDb - (-6.5f)) < 0.01f && read.Timelines[0].Tracks[0].IsMuted);
        Check("track 1 solo/pan preserved", read.Timelines[0].Tracks[1].IsSolo && MathF.Abs(read.Timelines[0].Tracks[1].AudioPan - 0.75f) < 0.01f);
    }

    private static void TestWavFormats(string root)
    {
        var plan = new AudioPlan([]);
        foreach (var (fmt, bits, tag) in new[]
        {
            (AudioMixdown.WavFormat.Pcm16, (ushort)16, (ushort)1),
            (AudioMixdown.WavFormat.Pcm24, (ushort)24, (ushort)1),
            (AudioMixdown.WavFormat.Float32, (ushort)32, (ushort)3),
        })
        {
            string path = Path.Combine(root, $"out_{fmt}.wav");
            AudioMixdown.WriteWav(plan, 0, 4800, path, null, CancellationToken.None, fmt);
            byte[] bytes = File.ReadAllBytes(path);
            int expectedData = 4800 * 2 * (bits / 8);
            Check($"WAV {fmt} size", bytes.Length == 44 + expectedData);
            Check($"WAV {fmt} tag", BitConverter.ToUInt16(bytes, 20) == tag);
            Check($"WAV {fmt} bits", BitConverter.ToUInt16(bytes, 34) == bits);
        }
    }
}
