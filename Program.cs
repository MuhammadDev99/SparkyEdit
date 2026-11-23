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

        // `SparkyEdit.exe --easing-test` checks the script API's easing (speed curves, baked overshoot, names): no media files, no GPU
        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.EasingSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.EasingSelfTest.Run(args);
        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.SkySelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.SkySelfTest.Run(args);

        // `SparkyEdit.exe --motion-test` checks the filmstrip layout and the motion_report checks (static, hidden, off-screen, overlapping text): no media files, no GPU
        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.MotionSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.MotionSelfTest.Run(args);

        // `SparkyEdit.exe --beat-test` checks analyze_audio's maths (FFT, tempo, beat times, bar starts, sections) on synthetic music, and the BeatGrid helpers: no media files, no GPU
        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.BeatSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.BeatSelfTest.Run(args);

        // `SparkyEdit.exe --recipes-test` checks Sparky.Motion's keyframe planning (punch, pop, slide, whip, shake, flash, speed ramp, stagger, words) and its numbers against the Python reference: no media files, no GPU
        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.MotionRecipesSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.MotionRecipesSelfTest.Run(args);

        // `SparkyEdit.exe --sfx-test` checks the generated transition sound effects (catalog, stored choice, every sound's samples, the WAV the mixer reads): no media files, no GPU
        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.TransitionSfxSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.TransitionSfxSelfTest.Run(args);

        // `SparkyEdit.exe --tex-test` checks the texture features (folder rules, the "textures" argument of the MCP tools, copying, .cube LUTs against reference transforms): no media files, no GPU
        if (OperatingSystem.IsWindows() && Array.IndexOf(args, SparkyEdit.Dev.SelfTests.TextureSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.TextureSelfTest.Run(args);

        // `SparkyEdit.exe --fx-temporal-test [video]` checks VFX Unlock Stage 08 (temporal access: the sparky:time window, the source frame of every offset for speed 2x / reverse, the VRAM trim; with a video also playback vs direct seek)
        if (OperatingSystem.IsWindows() && Array.IndexOf(args, SparkyEdit.Dev.SelfTests.TemporalSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.TemporalSelfTest.Run(args);

        // `SparkyEdit.exe --fx-front-test` checks VFX Unlock Stage 09 (the picture front the Dissolve Front effect and the Picture particle emitter share: C# twin of the SpFront* HLSL, pure maths, no GPU)
        if (OperatingSystem.IsWindows() && Array.IndexOf(args, SparkyEdit.Dev.SelfTests.FrontSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.FrontSelfTest.Run(args);

        // `SparkyEdit.exe --fx-scene-trans-test` checks VFX Unlock Stage 11 (3D scene transitions: built-in templates, Voronoi shards, sandbox, determinism, JSON round-trip)
        if (OperatingSystem.IsWindows() && Array.IndexOf(args, SparkyEdit.Dev.SelfTests.SceneTransitionSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.SceneTransitionSelfTest.Run(args);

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
                SparkyEdit.TransitionsPanel.TransitionPreviewRenderer.DisposeIfCreated();   // its renderer, window and textures
                SparkyEdit.EffectsPanel.EffectPreviewRenderer.DisposeIfCreated();           // same for the Effects panel's previews
                SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.PrimitiveTextureCache.DisposeIfCreated();
                SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.ParticleTextureCache.DisposeIfCreated();
                SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.ProjectTextureCache.DisposeIfCreated();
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