using Avalonia;
using System;
using System.Runtime.InteropServices;

namespace SparkyEdit;

class Program
{
    [DllImport("libc", EntryPoint = "setenv")]
    private static extern int c_setenv(string name, string value, int overwrite);

    /// <summary>
    /// The native renderer presents the camera viewer with interval 1 (vsync) on Linux and 0 on Windows (Present.cpp, SPARKYEDIT_PRESENT_INTERVAL). That Present runs inside the
    /// renderer's shared lock, so every frame, and every redraw while a panel is dragged, waits for a vblank / compositor callback (under Xwayland that is tens of ms) while the
    /// Scene Viewer, the resize jobs and the decoder wait for the lock. Default to 0 like Windows. Set through libc: native getenv does not see
    /// Environment.SetEnvironmentVariable on Unix. A value the user exported themselves wins (SPARKYEDIT_PRESENT_INTERVAL=1 brings vsync back).
    /// </summary>
    private static void UseNoVsyncPresentByDefault()
    {
        try
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SPARKYEDIT_PRESENT_INTERVAL")))
                c_setenv("SPARKYEDIT_PRESENT_INTERVAL", "0", 0);
        }
        catch (Exception)
        {
            // libc not resolvable: keep the native default
        }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (OperatingSystem.IsLinux())
        {
            RegisterLinuxDllResolvers();
            UseNoVsyncPresentByDefault();
        }

        // `SparkyEdit.exe --decoder-test video.mp4` checks VideoDecoder.dll (GPU decoding) from the command line, without the editor
        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.DecoderSelfTest.Flag) >= 0)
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

        // `SparkyEdit.exe --audio-tone-test` checks the sound of the Settings > Audio test button (left, right, both; quiet; finite): no audio device
        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.AudioTestToneSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.AudioTestToneSelfTest.Run(args);

        // `SparkyEdit.exe --loc-test` checks the interface languages (the Arabic table against the English texts, plural forms, right-to-left flow): no window, no GPU
        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.LocalizationSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.LocalizationSelfTest.Run(args);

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
        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.TextureSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.TextureSelfTest.Run(args);

        // `SparkyEdit.exe --fx-temporal-test [video]` checks VFX Unlock Stage 08 (temporal access: the sparky:time window, the source frame of every offset for speed 2x / reverse, the VRAM trim; with a video also playback vs direct seek)
        if (OperatingSystem.IsWindows() && Array.IndexOf(args, SparkyEdit.Dev.SelfTests.TemporalSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.TemporalSelfTest.Run(args);

        // `SparkyEdit.exe --fx-front-test` checks VFX Unlock Stage 09 (the picture front the Dissolve Front effect and the Picture particle emitter share: C# twin of the SpFront* HLSL, pure maths, no GPU)
        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.FrontSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.FrontSelfTest.Run(args);

        // `SparkyEdit.exe --fx-scene-trans-test` checks VFX Unlock Stage 11 (3D scene transitions: built-in templates, Voronoi shards, sandbox, determinism, JSON round-trip)
        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.SceneTransitionSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.SceneTransitionSelfTest.Run(args);

        // `SparkyEdit.exe --timeline-fuzz-test` checks timeline edits, undo/redo DTO round-trips, and .sparky save/load invariants (no media files, no GPU)
        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.TimelineFuzzSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.TimelineFuzzSelfTest.Run(args);

        // `SparkyEdit --phase1-test` checks crash recovery, media relinking, project collector, and multi-GPU export args (no GUI, no GPU)
        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.Phase1SelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.Phase1SelfTest.Run(args);

        // `SparkyEdit --dock-stress` opens real windows and moves, floats, closes and reopens dummy panels at random (needs a display, no GPU work)
        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.DockStressTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.DockStressTest.Run(args);

        // `SparkyEdit --phase2-test` checks Premiere-style dock tree operations, presets, normalization, and JSON round-trip (no GUI, no GPU)
        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.Phase2SelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.Phase2SelfTest.Run(args);

        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.Phase3SelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.Phase3SelfTest.Run(args);

        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.Phase4SelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.Phase4SelfTest.Run(args);

        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.Phase5SelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.Phase5SelfTest.Run(args);

        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.Phase6SelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.Phase6SelfTest.Run(args);
        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.SharedTransformSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.SharedTransformSelfTest.Run(args);

        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.LinkSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.LinkSelfTest.Run(args);

        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.ExtendedParamsSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.ExtendedParamsSelfTest.Run(args);

        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.ExtendedTransitionsSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.ExtendedTransitionsSelfTest.Run(args);

        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.SpeedRampSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.SpeedRampSelfTest.Run(args);

        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.ReverseSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.ReverseSelfTest.Run(args);

        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.ClipMaskSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.ClipMaskSelfTest.Run(args);

        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.ColorControlsSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.ColorControlsSelfTest.Run(args);

        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.CrashReportSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.CrashReportSelfTest.Run(args);

        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.McpSimpleSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.McpSimpleSelfTest.Run(args);

        if (Array.IndexOf(args, SparkyEdit.Dev.SelfTests.CustomClipSelfTest.Flag) >= 0)
            return SparkyEdit.Dev.SelfTests.CustomClipSelfTest.Run(args);

        if (Array.IndexOf(args, SparkyEdit.Dev.CustomClipValidator.Flag) >= 0)
            return SparkyEdit.Dev.CustomClipValidator.Run(args);

        SparkyEdit.Features.CrashReportService.Instance.InstallGlobalHandlers();

        // Windows ticks timers every 15.6 ms by default, so Avalonia's 60 Hz render timer fires on 15.6 / 31.2 ms steps (~40 Hz average).
        // Asking for 1 ms makes the frame callbacks (and so the viewer) run at the full display rate.
        bool highResTimer = OperatingSystem.IsWindows() && timeBeginPeriod(1) == 0;
        int exitCode = 0;
        try
        {
            exitCode = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            SparkyEdit.Features.CrashReportService.Instance.ReportFatalException(ex, "fatal_crash");
            throw;
        }
        finally
        {
            if (highResTimer)
                timeEndPeriod(1);

            // The viewer (SceneRenderer) is already gone with its window: now it is safe to close the clips and the GPU decoder
            SparkyEdit.TransitionsPanel.TransitionPreviewRenderer.DisposeIfCreated();   // its renderer, window and textures
            SparkyEdit.EffectsPanel.EffectPreviewRenderer.DisposeIfCreated();           // same for the Effects panel's previews
            SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.PrimitiveTextureCache.DisposeIfCreated();
            SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.ParticleTextureCache.DisposeIfCreated();
            SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.ProjectTextureCache.DisposeIfCreated();
            SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.ImageTextureService.DisposeIfCreated();   // its textures first, then the device owner
            SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.VideoDecoderService.Instance.Dispose();
        }
        Environment.Exit(exitCode);
        return exitCode;
    }

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint milliseconds);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint milliseconds);

    private static void RegisterLinuxDllResolvers()
    {
        // Veldrid's Vulkan binding (Vk.dll) P/Invokes "libdl", which on modern Linux (glibc 2.34+) is libdl.so.2 / libc.so.6 without an unversioned libdl.so symlink.
        NativeLibrary.SetDllImportResolver(typeof(Vulkan.VulkanNative).Assembly, (name, _, _) =>
        {
            if (name == "libdl" &&
                (NativeLibrary.TryLoad("libdl.so.2", out IntPtr handle) || NativeLibrary.TryLoad("libc.so.6", out handle)))
            {
                return handle;
            }
            return IntPtr.Zero;
        });
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new X11PlatformOptions
            {
                WmClass = "SparkyEdit",
                // Experiment switch for the 60 fps ceiling: SPARKYEDIT_X11_RENDERING=software|glx|glx-ui (default: Avalonia's own choice)
                RenderingMode = Environment.GetEnvironmentVariable("SPARKYEDIT_X11_RENDERING") switch
                {
                    "software" => new[] { X11RenderingMode.Software },
                    "glx" => new[] { X11RenderingMode.Glx },
                    _ => new[] { X11RenderingMode.Glx, X11RenderingMode.Software },
                },
                ShouldRenderOnUIThread = Environment.GetEnvironmentVariable("SPARKYEDIT_X11_RENDERING") == "glx-ui",
            })
            .AfterSetup(_ => SparkyEdit.Features.LinuxUiFrameRate.Apply())
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}