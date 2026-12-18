namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.PlaybackPipeline.AudioOutput;
using System;

/// <summary>
/// <c>SparkyEdit.exe --audio-tone-test</c> checks the sound of the test button in Settings > Audio without any audio device: the first note is only in the left channel,
/// the second only in the right, the third in both, nothing is louder than the quiet level, the tone ends, and it is silent after its end. Exit code 0 = all passed.
/// </summary>
public static class AudioTestToneSelfTest
{
    public const string Flag = "--audio-tone-test";

    private static int _failures;

    public static int Run(string[] args)
    {
        _ = args;

        foreach (int rate in new[] { 44100, 48000, 96000 })
        {
            var tone = new TestTone(rate);
            int total = (int)Math.Round(tone.Seconds * rate);
            float[] buf = new float[total * 2 + 2000];

            // read it in odd sized blocks, the way a device asks for it
            int done = 0;
            int block = 997;
            while (done < total + 500)
            {
                int want = Math.Min(block, (buf.Length / 2) - done);
                if (want <= 0)
                    break;
                int wrote = tone.Fill(buf.AsSpan(done * 2, want * 2), want);
                done += want;
                if (wrote == 0)
                    break;
            }

            // Energy per note: notes are 0.45 s, a slot (note + gap) is 0.6 s
            int slot = (int)(rate * 0.6);
            int noteLen = (int)(rate * 0.45);
            double[] left = new double[3];
            double[] right = new double[3];
            float peak = 0f;
            for (int n = 0; n < 3; n++)
            {
                for (int f = 0; f < noteLen; f++)
                {
                    int i = ((n * slot) + f) * 2;
                    left[n] += Math.Abs(buf[i]);
                    right[n] += Math.Abs(buf[i + 1]);
                }
            }
            for (int i = 0; i < total * 2; i++)
                peak = MathF.Max(peak, MathF.Abs(buf[i]));

            Check($"{rate} Hz: note 1 is left only", left[0] > 100 && right[0] == 0);
            Check($"{rate} Hz: note 2 is right only", right[1] > 100 && left[1] == 0);
            Check($"{rate} Hz: note 3 is in both", left[2] > 100 && right[2] > 100);
            Check($"{rate} Hz: quiet (peak {peak:0.000} <= 0.3) but audible (> 0.1)", peak <= 0.3f && peak > 0.1f);
            Check($"{rate} Hz: the tone finishes", tone.Finished);

            // the gap between two notes and everything after the end is silence
            bool silent = true;
            for (int f = noteLen + 10; f < slot - 10; f++)
                silent &= buf[f * 2] == 0f && buf[(f * 2) + 1] == 0f;
            for (int i = total * 2; i < buf.Length; i++)
                silent &= buf[i] == 0f;
            Check($"{rate} Hz: silent in the gaps and after the end", silent);

            float[] after = new float[20];
            Check($"{rate} Hz: Fill after the end writes 0 frames of tone", tone.Fill(after, 10) == 0);

            // a note starts and ends softly (a click-free fade)
            Check($"{rate} Hz: soft start and end", MathF.Abs(buf[0]) < 0.05f && MathF.Abs(buf[((noteLen - 1) * 2)]) < 0.05f);
        }

        Console.WriteLine(_failures == 0 ? "audio tone test: all passed" : $"audio tone test: {_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void Check(string name, bool ok)
    {
        if (!ok)
            _failures++;
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}");
    }
}
