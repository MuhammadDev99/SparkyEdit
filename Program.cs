using Avalonia;
using System;
using System.Runtime.InteropServices;

namespace SparkyEdit;

class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // `SparkyEdit.exe --decoder-test video.mp4` checks VideoDecoder.dll (GPU decoding) from the command line, without the editor
        if (OperatingSystem.IsWindows() && Array.IndexOf(args, SparkyEdit.Dev.SelfTests.DecoderSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.DecoderSelfTest.Run(args);

        // `SparkyEdit.exe --preview-test video.mp4` tests clip lookup + decoding on a timeline built in code
        if (OperatingSystem.IsWindows() && Array.IndexOf(args, SparkyEdit.Dev.SelfTests.PreviewSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.PreviewSelfTest.Run(args);

        // `SparkyEdit.exe --scene-test` checks keyframes -> world matrix / opacity maths (no media files, no GPU)
        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.SceneSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.SceneSelfTest.Run(args);

        // Windows ticks timers every 15.6 ms by default, so Avalonia's 60 Hz render timer fires on 15.6 / 31.2 ms steps (~40 Hz average).
        // Asking for 1 ms makes the frame callbacks (and so the viewer) run at the full display rate.
        bool highResTimer = OperatingSystem.IsWindows() && timeBeginPeriod(1) == 0;
        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            if (highResTimer)
                timeEndPeriod(1);

            // The viewer (SceneRenderer) is already gone with its window: now it is safe to close the clips and the GPU decoder
            if (OperatingSystem.IsWindows())
            {
                SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.PrimitiveTextureCache.DisposeIfCreated();
                SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.ImageTextureService.DisposeIfCreated();   // its textures first, then the device owner
                SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.VideoDecoderService.Instance.Dispose();
            }
        }
    }

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint milliseconds);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint milliseconds);

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}