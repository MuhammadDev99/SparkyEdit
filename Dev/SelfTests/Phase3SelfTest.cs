namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.Features;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// <c>SparkyEdit --phase3-test</c> checks Phase 3 export features without a window or GPU:
/// Alpha / 10-bit / custom CRF & audio codec args, SRT/VTT subtitle formatting, and ExportQueue execution/cancellation.
/// </summary>
public static class Phase3SelfTest
{
    public const string Flag = "--phase3-test";

    public static int Run(string[] args)
    {
        try
        {
            TestExportFormats();
            TestSubtitles();
            TestExportQueue().GetAwaiter().GetResult();
            Console.WriteLine("Phase3SelfTest: all passed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Phase3SelfTest FAILED: {ex.Message}\n{ex}");
            return 1;
        }
    }

    private static void Check(string name, bool ok)
    {
        if (!ok)
            throw new InvalidOperationException($"Check failed: {name}");
    }

    private static void TestExportFormats()
    {
        var prores4444 = new ExportSettings { OutputPath = "out.mov", StartFrame = 0, EndFrame = 30, Codec = ExportCodec.ProRes4444, AudioCodec = ExportAudioCodec.Pcm24 };
        List<string> a4444 = ExportFormats.Arguments(prores4444, 1920, 1080, 30, "a.wav", "out.mov", hardware: false);
        Check("ProRes4444 profile 4 + yuva444p10le + pcm_s24le", a4444.Contains("4") && a4444.Contains("yuva444p10le") && a4444.Contains("pcm_s24le"));

        var png = new ExportSettings { OutputPath = "out_%05d.png", StartFrame = 0, EndFrame = 10, Codec = ExportCodec.PngSequence };
        List<string> apng = ExportFormats.Arguments(png, 1280, 720, 24, "a.wav", "out_%05d.png", hardware: false);
        Check("PngSequence uses png + rgba and drops audio", apng.Contains("png") && apng.Contains("rgba") && !apng.Contains("1:a:0"));

        var vp9Alpha = new ExportSettings { OutputPath = "out.webm", StartFrame = 0, EndFrame = 30, Codec = ExportCodec.VP9, PreserveAlpha = true };
        List<string> avp9 = ExportFormats.Arguments(vp9Alpha, 1280, 720, 30, "a.wav", "out.webm", hardware: false);
        Check("VP9 alpha uses yuva420p", avp9.Contains("yuva420p"));

        var hevc10 = new ExportSettings
        {
            OutputPath = "out.mp4",
            StartFrame = 0,
            EndFrame = 30,
            Codec = ExportCodec.H265,
            ColorDepth = ExportColorDepth.Bit10,
            CustomCrf = 17,
            AudioCodec = ExportAudioCodec.Flac,
            SubtitleBurnInPath = "/tmp/sub.srt",
        };
        List<string> a10 = ExportFormats.Arguments(hevc10, 1920, 1080, 30, "a.wav", "out.mp4", hardware: false);
        Check("H265 10-bit uses yuv420p10le, custom CRF 17, flac, and subtitles filter",
            a10.Contains("yuv420p10le") && a10.Contains("17") && a10.Contains("flac") && a10.Any(x => x.Contains("subtitles=")));
    }

    private static void TestSubtitles()
    {
        var cues = new List<SubtitleCue>
        {
            new(0.0, 1.5, "Hello world"),
            new(2.25, 4.0, "Second line"),
        };

        string srt = SubtitleExporter.FormatSrt(cues);
        Check("SRT format", srt.Contains("00:00:00,000 --> 00:00:01,500") && srt.Contains("Hello world"));

        string vtt = SubtitleExporter.FormatVtt(cues);
        Check("VTT format", vtt.StartsWith("WEBVTT", StringComparison.Ordinal) && vtt.Contains("00:00:02.250 --> 00:00:04.000"));
    }

    private static async Task TestExportQueue()
    {
        var s = new ExportSettings { OutputPath = "q.mp4", StartFrame = 0, EndFrame = 10 };
        var tcs = new TaskCompletionSource<bool>();

        ExportQueueItem item1 = ExportQueue.Instance.Enqueue("Job1", s, async (_, progress, ct) =>
        {
            progress(new ExportProgress(5, 10, TimeSpan.FromMilliseconds(10), "Encoding"));
            await Task.Delay(10, ct);
            tcs.TrySetResult(true);
            return new ExportResult(ExportOutcome.Done, "Finished", "q.mp4");
        });

        ExportQueueItem item2 = ExportQueue.Instance.Enqueue("Job2", s, (_, _, _) =>
            Task.FromResult(new ExportResult(ExportOutcome.Done, "Finished", "q2.mp4")));
        ExportQueue.Instance.Cancel(item2.Id);

        await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        Check("Job1 completed", item1.Status == ExportJobStatus.Done);
        Check("Job2 cancelled", item2.Status == ExportJobStatus.Cancelled);
        ExportQueue.Instance.ClearCompleted();
    }
}
