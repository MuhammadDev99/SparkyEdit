namespace SparkyEdit.Features;

using Avalonia;
using System;
using System.Globalization;
using System.Reflection;

/// <summary>
/// Avalonia's X11 backend ticks its UI frame clock at a fixed 60 Hz whatever the monitor does, so layout, animation and everything that follows
/// (panel drags, the timeline, the viewers' redraw requests) is capped at 60 frames a second. This replaces that clock with one that runs at the monitor's
/// refresh rate. SPARKYEDIT_UI_FPS overrides it (a number, or 0 to keep Avalonia's own 60 Hz clock). Linux only; call from AfterSetup, before the first window.
/// </summary>
internal static class LinuxUiFrameRate
{
    public static int Applied { get; private set; }

    public static void Apply()
    {
        if (!OperatingSystem.IsLinux())
            return;

        int fps = 0;
        string? env = Environment.GetEnvironmentVariable("SPARKYEDIT_UI_FPS");
        if (!string.IsNullOrWhiteSpace(env) && double.TryParse(env, NumberStyles.Float, CultureInfo.InvariantCulture, out double forced))
            fps = (int)Math.Round(forced);
        else if (LinuxX11.TryGetMonitorRefreshRate(IntPtr.Zero, out double hz) && hz > 1)
            fps = (int)Math.Ceiling(hz);
        else
            fps = 60;

        if (fps <= 0)
            return; // 0 = leave Avalonia's clock alone
        fps = Math.Clamp(fps, 30, 480);
        SetAnimationTimer(fps);
        try
        {
            // The compositor, its loop and the timer are not in Avalonia's reference assembly (private API), so they are reached by name.
            // Avalonia.X11 builds the timer with a fixed 60 and nothing public changes it afterwards; the timer's DesiredFps is read every tick.
            Assembly asm = typeof(AvaloniaObject).Assembly;
            const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
            Type compositorType = asm.GetType("Avalonia.Rendering.Composition.Compositor", throwOnError: true)!;
            object? compositor = compositorType.GetMethod("TryGetDefaultCompositor", all)!.Invoke(null, null);
            object? loop = compositor == null ? null : compositorType.GetProperty("Loop", all)!.GetValue(compositor);
            object? timer = loop?.GetType().GetProperty("Timer", all)?.GetValue(loop);
            PropertyInfo? desired = timer?.GetType().GetProperty("DesiredFps", all);
            if (timer == null || desired == null)
            {
                Console.Error.WriteLine($"[UI] frame clock not changed: compositor={(compositor != null)}, loop={loop?.GetType().Name ?? "none"}, timer={timer?.GetType().Name ?? "none"}");
                return;
            }
            int before = (int)desired.GetValue(timer)!;
            desired.SetValue(timer, fps);
            Applied = fps;
            Console.WriteLine($"[UI] frame clock: {before} -> {fps} Hz ({timer.GetType().Name})");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[UI] could not change Avalonia's 60 Hz frame clock: " + (ex.InnerException ?? ex).Message);
        }
    }

    /// <summary>
    /// Avalonia 12.1.3 (Media/MediaContext.cs) drives every TopLevel.RequestAnimationFrame callback from a DispatcherTimer with a hard-coded 16 ms interval
    /// whenever the previous frame did not wait for a composition batch, i.e. whenever nothing in the Avalonia tree changed (the timeline and the viewers are
    /// native child windows, so on an idle or scrubbing editor this is the common case). That is a fixed ~62.5 Hz beat, whatever the render timer or the
    /// monitor does. The interval is set to one frame at the target rate instead.
    /// </summary>
    private static void SetAnimationTimer(int fps)
    {
        try
        {
            Assembly asm = typeof(AvaloniaObject).Assembly;
            const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
            Type? type = asm.GetType("Avalonia.Media.MediaContext");
            object? context = type?.GetProperty("Instance", all)?.GetValue(null);
            object? timer = type?.GetField("_animationsTimer", all)?.GetValue(context);
            PropertyInfo? interval = timer?.GetType().GetProperty("Interval", all);
            if (timer == null || interval == null)
            {
                Console.Error.WriteLine($"[UI] animation timer not changed: MediaContext={(type != null)}, instance={(context != null)}, timer={(timer != null)}");
                return;
            }
            TimeSpan before = (TimeSpan)interval.GetValue(timer)!;
            TimeSpan wanted = TimeSpan.FromSeconds(1.0 / fps);
            interval.SetValue(timer, wanted);
            Console.WriteLine($"[UI] animation timer: {before.TotalMilliseconds:0.0} ms -> {wanted.TotalMilliseconds:0.0} ms");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[UI] could not change Avalonia's 16 ms animation timer: " + (ex.InnerException ?? ex).Message);
        }
    }
}
