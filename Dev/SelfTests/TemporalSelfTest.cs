namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.EffectsPanel;
using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.IO;
using System.Runtime.Versioning;

/// <summary>
/// <c>SparkyEdit.exe --fx-temporal-test [video.mp4]</c> checks VFX Unlock Stage 08 (temporal access, <c>sparky:time</c>). Without a file it runs the PURE parts (no GPU, no editor): the window marker, the source time of an
/// offset for speed 1, speed 2 and a reversed clip (clamped at the ends), and the trim of a window to the 128 MB VRAM cap. With a video it also checks DETERMINISM through the real decoder: the picture at frame F reached
/// by walking forward frame by frame and reached by a direct seek must be the same (the luma of a window, bit identical; a hardware decoder may differ by a level: reported, not hidden), and every offset of a
/// window of a forward clip and of a reversed clip lands on the source frame it should. Exit code 0 = all passed.
/// </summary>
[SupportedOSPlatform("windows")]
public static class TemporalSelfTest
{
    public const string Flag = "--fx-temporal-test";

    private static int _failures;

    private static void Check(string name, bool ok, string detail = "")
    {
        Console.WriteLine((ok ? "ok   " : "FAIL ") + name + (detail.Length > 0 ? "  (" + detail + ")" : ""));
        if (!ok)
            _failures++;
    }

    public static int Run(string[] args)
    {
        int at = Array.IndexOf(args, Flag);
        string? path = at + 1 < args.Length && !args[at + 1].StartsWith("--", StringComparison.Ordinal) ? args[at + 1] : null;

        Window();
        Mapping();
        Trim();
        if (path != null)
            Determinism(path);
        else
            Console.WriteLine("(pass a video to also check determinism and the decoder's frames:  " + Flag + " motion.mp4)");

        Console.WriteLine(_failures == 0 ? "fx-temporal-test: all passed" : $"fx-temporal-test: {_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void Window()
    {
        Check("window -6,0", ShaderEffectDefinition.ParseTimeWindow("// sparky:time(-6, 0)\nfloat4 Effect(){}") == (-6, 0));
        Check("window swapped 3,-2 -> -2..3", ShaderEffectDefinition.ParseTimeWindow("// sparky:time(3,-2)") == (-2, 3));
        Check("window always contains 0: (-8,-3) -> -8..0", ShaderEffectDefinition.ParseTimeWindow("// sparky:time(-8, -3)") == (-8, 0));
        Check("window clamps: (-40, 40) -> 12 wide around 0", ShaderEffectDefinition.ParseTimeWindow("// sparky:time(-40, 40)") == (-6, 6));
        Check("window without numbers = default", ShaderEffectDefinition.ParseTimeWindow("// sparky:time\n") == (ShaderEffectDefinition.DefaultTimeMin, 0));
    }

    private static void Mapping()
    {
        const double fps = 30.0;
        var fwd = new Clip { Type = ClipType.Video, Start = 100, Duration = 90, SourceIn = 60, Speed = 1.0 };
        (double step, double lo, double hi) = ClipResolver.TemporalStep(fwd, fps);
        double now = ClipResolver.SourceFrameAt(fwd, 130) / fps;
        Check("speed 1: offset -1 = one source frame earlier", Math.Abs(ClipResolver.TemporalSeconds(now, -1, step, lo, hi) - 89.0 / fps) < 1e-9);
        Check("speed 1: offset -6 = six frames earlier", Math.Abs(ClipResolver.TemporalSeconds(now, -6, step, lo, hi) - 84.0 / fps) < 1e-9);
        double first = ClipResolver.SourceFrameAt(fwd, 100) / fps;
        Check("speed 1: before the first frame = the edge frame", Math.Abs(ClipResolver.TemporalSeconds(first, -5, step, lo, hi) - 60.0 / fps) < 1e-9);

        var fast = new Clip { Type = ClipType.Video, Start = 0, Duration = 50, SourceIn = 10, Speed = 2.0 };
        (step, lo, hi) = ClipResolver.TemporalStep(fast, fps);
        now = ClipResolver.SourceFrameAt(fast, 20) / fps;
        Check("speed 2: offset -1 = two source frames earlier", Math.Abs(ClipResolver.TemporalSeconds(now, -1, step, lo, hi) - 48.0 / fps) < 1e-9);
        Check("speed 2: offset -3 = six source frames earlier", Math.Abs(ClipResolver.TemporalSeconds(now, -3, step, lo, hi) - 44.0 / fps) < 1e-9);

        var rev = new Clip { Type = ClipType.Video, Start = 0, Duration = 50, SourceIn = 10, Speed = 1.0, IsReversed = true };
        (step, lo, hi) = ClipResolver.TemporalStep(rev, fps);
        now = ClipResolver.SourceFrameAt(rev, 20) / fps;
        Check("reversed: offset -1 = the picture shown one frame earlier = one source frame LATER", Math.Abs(ClipResolver.TemporalSeconds(now, -1, step, lo, hi) - 40.0 / fps) < 1e-9);
        double lastShown = ClipResolver.SourceFrameAt(rev, 49) / fps;
        Check("reversed: offset +3 past the end = the edge frame", Math.Abs(ClipResolver.TemporalSeconds(lastShown, 3, step, lo, hi) - 10.0 / fps) < 1e-9);
    }

    private static void Trim()
    {
        long cap = 128L << 20;
        int a = -12, b = 0;
        Check("trim: 1080p, 13 frames fit the cap", LayerDecoder.TrimTemporalWindow(ref a, ref b, 1920, 1080, cap) && (a, b) == (-12, 0));
        a = -12; b = 0;
        Check("trim: 4K keeps frame 0 and fewer past frames", LayerDecoder.TrimTemporalWindow(ref a, ref b, 3840, 2160, cap) && a < 0 && a > -12 && b == 0 && (b - a + 1) * 3840L * 2160 * 4 <= cap, $"{a}..{b}");
        a = -6; b = 6;
        Check("trim: keeps some future in a symmetric window", LayerDecoder.TrimTemporalWindow(ref a, ref b, 3840, 2160, cap) && b >= 1 && a <= -1, $"{a}..{b}");
        a = -12; b = 0;
        Check("trim: a picture so big not even two frames fit = no window", !LayerDecoder.TrimTemporalWindow(ref a, ref b, 16000, 9000, cap));
    }

    private static void Determinism(string path)
    {
        VideoDecoderService service = VideoDecoderService.Instance;
        if (!service.IsAvailable || !File.Exists(path) || !service.TryProbe(path, out VideoInfo info) || info.Fps <= 0)
        {
            Check("decoder available + file opens", false, service.LastError ?? "no file");
            return;
        }
        double fps = info.Fps;
        int frames = Math.Max(1, info.FrameCount);
        int target = Math.Min(frames - 1, Math.Max(14, frames / 2));
        GpuVideoClip? walker = service.GetClip(path, 910001), seeker = service.GetClip(path, 910002);
        if (walker == null || seeker == null)
        {
            Check("two decoder streams open", false, service.LastError ?? "");
            return;
        }
        const int w = 64, h = 64;
        int x = Math.Max(0, (info.Width - w) / 2), y = Math.Max(0, (info.Height - h) / 2);
        var a = new byte[w * h];
        var b = new byte[w * h];

        double ptsA = 0, ptsB = 0;
        bool okA = true;
        for (int f = Math.Max(0, target - 12); f <= target && okA; f++)
            okA = service.TryReadLuma(walker, (f + 0.5) / fps, x, y, w, h, a, w, out ptsA);
        bool okB = service.TryReadLuma(seeker, (target + 0.5) / fps, x, y, w, h, b, w, out ptsB);
        Check("both routes decode frame " + target, okA && okB);
        int diff = 0, max = 0;
        for (int i = 0; i < a.Length; i++)
        {
            int d = Math.Abs(a[i] - b[i]);
            diff += d > 0 ? 1 : 0;
            max = Math.Max(max, d);
        }
        Check("playback and direct seek: same frame time", Math.Abs(ptsA - ptsB) < 0.25 / fps, $"{ptsA:0.0000} vs {ptsB:0.0000}");
        Check("playback and direct seek: bit identical luma", diff == 0, diff == 0 ? "" : $"{diff} of {a.Length} samples differ, max {max} levels: a hardware decoder path may differ; document it");

        foreach (bool reversed in new[] { false, true })
        {
            var clip = new Clip { Type = ClipType.Video, Start = 0, Duration = Math.Max(2, Math.Min(frames, 60)), SourceIn = 0, Speed = 1.0, IsReversed = reversed };
            (double step, double lo, double hi) = ClipResolver.TemporalStep(clip, fps);
            int shown = clip.Duration / 2;
            double now = ClipResolver.SourceFrameAt(clip, shown) / fps;
            bool all = true;
            string trouble = "";
            for (int off = -6; off <= 0; off++)
            {
                double sec = ClipResolver.TemporalSeconds(now, off, step, lo, hi);
                double expectFrame = Math.Round(sec * fps);
                if (!service.TryReadLuma(seeker, sec + 0.25 / fps, x, y, w, h, b, w, out double pts) || Math.Abs(pts - expectFrame / fps) > 0.51 / fps)
                {
                    all = false;
                    trouble = $"offset {off}: wanted frame {expectFrame}, decoder gave {pts * fps:0.00}";
                    break;
                }
            }
            Check("offset window -6..0 lands on the right source frames (" + (reversed ? "reversed" : "forward") + ")", all, trouble);
        }
        service.Release(path, 910001);
        service.Release(path, 910002);
    }
}
