namespace SparkyEdit.Dev.SelfTests;

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.Versioning;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;

/// <summary>
/// Command line check that VideoDecoder.dll (and the FFmpeg DLLs it needs) work, without opening the editor:
/// <c>SparkyEdit.exe --decoder-test "C:\videos\clip.mp4" [seconds]</c> starts the GPU decoder through <see cref="VideoDecoderService"/>,
/// opens the file, decodes the picture at <c>seconds</c>, then 30 consecutive pictures, and prints the timings. Nothing is drawn or saved:
/// the pictures stay on the GPU.
/// </summary>
[SupportedOSPlatform("windows")]
public static class DecoderSelfTest
{
    public const string Flag = "--decoder-test";

    public static int Run(string[] args)
    {
        int at = Array.IndexOf(args, Flag);
        string? path = at + 1 < args.Length ? args[at + 1] : null;
        double seconds = at + 2 < args.Length && double.TryParse(args[at + 2], NumberStyles.Float, CultureInfo.InvariantCulture, out double s) ? s : 1.0;

        VideoDecoderService service = VideoDecoderService.Instance;
        Stopwatch sw = Stopwatch.StartNew();
        if (!service.IsAvailable)
        {
            Console.WriteLine("VideoDecoder: NOT available - " + service.LastError);
            return 1;
        }
        Console.WriteLine($"VideoDecoder started in {sw.ElapsedMilliseconds} ms on GPU: {service.GpuName}");
        Console.WriteLine($"D3D11 device: 0x{service.D3D11Device.ToInt64():X}");

        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            Console.WriteLine("Pass a video file to also test decoding:  " + Flag + " \"C:\\path\\video.mp4\" [seconds]");
            return string.IsNullOrEmpty(path) ? 0 : 2;
        }

        try
        {
            sw.Restart();
            if (!service.TryProbe(path, out VideoInfo info))
            {
                Console.WriteLine("Could not open the file: " + service.LastError);
                return 3;
            }
            Console.WriteLine($"Opened in {sw.ElapsedMilliseconds} ms: {info.Width}x{info.Height}, {info.Fps:0.###} fps, {info.Duration:0.###} s, {info.FrameCount} frames, all-intra: {info.AllIntra}");

            sw.Restart();
            if (!service.TryGetFrame(path, seconds, out GpuVideoFrame frame))
            {
                Console.WriteLine($"No picture at {seconds:0.###}s: {service.LastError}");
                return 4;
            }
            Console.WriteLine($"Picture at {seconds:0.###}s: frame time {frame.Pts:0.####}s, {frame.Width}x{frame.Height}, decoded in {sw.ElapsedMilliseconds} ms (seek included)");
            Console.WriteLine($"  RGB texture 0x{frame.RgbTexture.ToInt64():X}, DXGI format {frame.RgbDxgiFormat} (87 = B8G8R8A8), display aspect {frame.DisplayAspect:0.###}");
            if (frame.RgbTexture == IntPtr.Zero)
            {
                Console.WriteLine("  The decoder gave no RGB texture: the viewer cannot draw this.");
                return 5;
            }

            double step = info.Fps > 0 ? 1.0 / info.Fps : 1.0 / 30.0;
            sw.Restart();
            int ok = 0;
            for (int i = 0; i < 30; i++)
            {
                if (service.TryGetFrame(path, seconds + i * step, out _))
                    ok++;
            }
            sw.Stop();
            Console.WriteLine($"30 consecutive frames: {ok} ok, {sw.ElapsedMilliseconds} ms total ({sw.ElapsedMilliseconds / 30.0:F1} ms per frame)");
            return ok == 30 ? 0 : 6;
        }
        finally
        {
            service.Dispose();
        }
    }
}
