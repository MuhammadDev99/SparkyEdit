namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Diagnostics;
using System.IO;
using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;

/// <summary>
/// <c>SparkyEdit.exe --preview-test "C:\videos\clip.mp4"</c> builds a small timeline in code (three clips with speed / reverse / source-in),
/// prints which clip and source time are found at several frames, then decodes some of them on the GPU (VideoDecoder.dll) and prints the timings.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public static class PreviewSelfTest
{
    public const string Flag = "--preview-test";

    public static int Run(string[] args)
    {
        int flagIndex = Array.IndexOf(args, Flag);
        string? path = flagIndex + 1 < args.Length ? args[flagIndex + 1] : null;
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            Console.WriteLine("Usage: SparkyEdit.exe --preview-test \"C:\\path\\video.mp4\"");
            return 2;
        }

        VideoAsset asset = new()
        {
            Name = Path.GetFileName(path),
            SourcePath = path,
            Metadata = new VideoMetadata { FilePath = path, FileName = Path.GetFileName(path) }, // duration unknown: no clamping
        };

        Timeline timeline = new() { FrameRate = FrameRate.Fps30 };
        Clip a = Add(timeline, asset, track: 0, start: 0, duration: 300, sourceIn: 0, speed: 1.0, reversed: false);
        Clip b = Add(timeline, asset, track: 1, start: 100, duration: 100, sourceIn: 60, speed: 2.0, reversed: false);
        Clip c = Add(timeline, asset, track: 0, start: 400, duration: 60, sourceIn: 30, speed: 1.0, reversed: true);
        Console.WriteLine("A = track 1, frames 0-299, plain");
        Console.WriteLine("B = track 2, frames 100-199, speed 2, source-in 60 (on top of A)");
        Console.WriteLine("C = track 1, frames 400-459, reversed, source-in 30");
        Console.WriteLine();

        foreach (int frame in new[] { 0, 99, 100, 150, 199, 200, 299, 300, 400, 459, 460 })
        {
            ResolveResult r = ClipResolver.Resolve(timeline, frame);
            string who = r.Top is ResolvedLayer l
                ? $"{(ReferenceEquals(l.Clip, a) ? "A" : ReferenceEquals(l.Clip, b) ? "B" : "C")} -> source {l.SourceSeconds:F3}s"
                : "nothing (black)";
            Console.WriteLine($"frame {frame,4}: {who}");
        }

        Console.WriteLine();
        if (!VideoDecoderService.Instance.IsAvailable)
        {
            Console.WriteLine("VideoDecoder: NOT available - " + VideoDecoderService.Instance.LastError);
            return 1;
        }
        Console.WriteLine("GPU decoder: " + VideoDecoderService.Instance.GpuName);

        foreach (int frame in new[] { 0, 150, 420 })
        {
            Stopwatch sw = Stopwatch.StartNew();
            bool ok1 = TryDecode(timeline, frame, out GpuVideoFrame decoded, out string? message);
            sw.Stop();

            Console.WriteLine($"decode frame {frame}: {(ok1 ? "Frame" : "Failed")} in {sw.ElapsedMilliseconds} ms" + (message != null ? " - " + message : ""));
            if (ok1)
                Console.WriteLine($"  {decoded.Width}x{decoded.Height}, frame time {decoded.Pts:F3}s, RGB texture 0x{decoded.RgbTexture.ToInt64():X}");
        }

        // Playing forward: 30 consecutive frames of clip A
        Stopwatch play = Stopwatch.StartNew();
        int ok = 0;
        for (int frame = 0; frame < 30; frame++)
            if (TryDecode(timeline, frame, out _, out _))
                ok++;
        play.Stop();
        Console.WriteLine($"30 consecutive frames: {ok} ok, {play.ElapsedMilliseconds} ms total ({play.ElapsedMilliseconds / 30.0:F1} ms per frame)");
        VideoDecoderService.Instance.Dispose();
        return 0;
    }

    /// <summary>Decodes the topmost layer at the frame from the original file (no proxies in this test).</summary>
    private static bool TryDecode(Timeline timeline, int frame, out GpuVideoFrame decoded, out string? message)
    {
        decoded = default;
        message = null;
        ResolveResult resolved = ClipResolver.Resolve(timeline, frame);
        if (resolved.Top is not ResolvedLayer layer)
        {
            message = resolved.Unsupported.Count > 0 ? $"{resolved.Unsupported[0].Type} clips cannot be previewed yet." : "nothing visible (black)";
            return false;
        }

        bool ok = LayerDecoder.TryDecode(LayerSource.From(layer, preferProxy: false), out decoded, out _, out message);
        return ok;
    }

    private static Clip Add(Timeline timeline, VideoAsset asset, int track, int start, int duration, int sourceIn, double speed, bool reversed)
    {
        Track t = timeline.EnsureTrackExists(track);
        Clip clip = new()
        {
            Type = ClipType.Video,
            Track = t,
            Asset = asset,
            Start = start,
            Duration = duration,
            SourceIn = sourceIn,
            Speed = speed,
            IsReversed = reversed,
        };
        t.Clips.Add(clip);
        return clip;
    }
}
