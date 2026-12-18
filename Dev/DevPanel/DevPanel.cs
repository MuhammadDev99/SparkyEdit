namespace SparkyEdit.Dev;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using SparkyEdit.Features;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

/// <summary>
/// Dev panel: a window with a live UI frame-rate readout, one row of buttons per debug test and the result of the last benchmark (chart, recording pictures, numbers).
/// It exists only when SPARKYEDIT_DEV=1, which run.py sets; the shipped binary does not set it, so the button and this window never appear there.
/// The same benchmark can run by itself: <c>python run.py --autotest resize</c> starts the app on a project, runs it, writes devout/resize/ and exits.
/// To add a test: write an <see cref="IDevTest"/> and add it to <see cref="Tests"/>.
/// UI thread only.
/// </summary>
internal static class DevPanel
{
    private static DevPanelWindow? _window;

    public static bool IsEnabled { get; } = Environment.GetEnvironmentVariable("SPARKYEDIT_DEV") == "1";

    /// <summary>The last benchmark of this run (the panel shows it again when it is reopened).</summary>
    public static DevReport? LastReport { get; private set; }

    /// <summary>All tests, in button order.</summary>
    internal static IEnumerable<IDevTest> Tests()
    {
        yield return new PanelResizeTest();
        yield return new ScrubTest();
    }

    public static void Toggle(Window main)
    {
        if (!IsEnabled)
            return;
        if (_window != null)
        {
            _window.Close();
            return;
        }
        _window = new DevPanelWindow(main, Tests().ToList());
        _window.Closed += (_, _) => _window = null;
        _window.Show(main);
    }

    internal static void SetLast(DevReport report) => LastReport = report;

    private static void SavePanelShot(string folder)
    {
        try
        {
            IntPtr xid = _window?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (OperatingSystem.IsLinux() && LinuxX11.TryCaptureWindow(xid, out byte[] bgra, out int w, out int h))
            {
                byte[] rgb = Mcp.FrameCapture.BgraToRgb(bgra, w, h, Math.Min(w, 1500), out int rw, out int rh);
                File.WriteAllBytes(Path.Combine(folder, "panel.jpg"), DevBenchmark.Jpeg(rgb, rw, rh, 80));
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[dev] could not photograph the panel: " + ex.Message);
        }
    }

    /// <summary>
    /// SPARKYEDIT_DEV_AUTORUN=&lt;test key&gt;: once the editor is open (SPARKYEDIT_DEV_AUTORUN_DELAY seconds, default 8, for the project and the viewer to come up),
    /// runs that test's benchmark, prints where the files are and ends the process. Exit code 0 = report written, 2 = it failed.
    /// </summary>
    private static bool _autoRunStarted;

    public static async void AutoRunIfRequested(Window main)
    {
        string? key = Environment.GetEnvironmentVariable("SPARKYEDIT_DEV_AUTORUN");
        if (!IsEnabled || string.IsNullOrWhiteSpace(key) || _autoRunStarted)
            return;
        _autoRunStarted = true; // Opened can fire more than once; two runs at the same time would spoil each other's numbers

        int code = 0;
        try
        {
            double delay = double.TryParse(Environment.GetEnvironmentVariable("SPARKYEDIT_DEV_AUTORUN_DELAY"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d) ? d : 8;
            await Task.Delay(TimeSpan.FromSeconds(delay));
            IDevTest? test = Tests().FirstOrDefault(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase));
            if (test == null)
                throw new InvalidOperationException($"No dev test with the key '{key}'. Keys: {string.Join(", ", Tests().Select(t => t.Key))}");

            Console.Error.WriteLine($"[dev] autorun '{test.Key}' ...");
            DevReport report = await DevBenchmark.RunAsync(main, test, null);
            LastReport = report;

            // Opens the panel with this result and photographs it (panel.jpg): proves that what the harness read is what the developer sees
            Toggle(main);
            await Task.Delay(2500);
            SavePanelShot(report.Folder);
            Console.Error.WriteLine("[dev] done: " + report.Folder);
            Console.Error.WriteLine(report.Text);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[dev] autorun failed: " + ex);
            code = 2;
        }
        // Ends the process without the normal shutdown: it saves nothing (the harness must never touch the project or the settings) and
        // skips the native renderer's teardown, which aborts on exit. The report is already on disk; run.py goes by that, not by the exit code.
        Console.Error.Flush();
        Process.GetCurrentProcess().Kill();
    }
}

/// <summary>One debug test, started and stopped from the dev panel. <see cref="OnFrame"/> runs once per UI frame while the test is on.</summary>
internal interface IDevTest
{
    /// <summary>Short id for the command line and the output folder (devout/&lt;key&gt;/).</summary>
    string Key { get; }
    string Name { get; }
    string Description { get; }
    void Start(Window main);
    void OnFrame(Window main, TimeSpan time);
    void Stop(Window main);

    // ---- optional: a test that measures something other than panel resizing overrides these ----

    /// <summary>Seconds between Start and the measure phase (the picture settles, decoders open). A test that wants an idle baseline first makes this longer.</summary>
    double SettleSeconds => DevBenchmark.SettleSeconds;

    /// <summary>UI thread: the measure phase just began (the probes are on). Start a sampler here.</summary>
    void MeasureStarted(Window main) { }

    /// <summary>UI thread: the measure phase just ended. Stop the sampler here.</summary>
    void MeasureEnded(Window main) { }

    /// <summary>The pass/fail list of this test. Null = the default list (the panel resize checks).</summary>
    List<DevCheck>? Checks(DevReport report) => null;

    /// <summary>Extra lines for report.txt, printed under the RESULT list (what the checks were computed from).</summary>
    IEnumerable<string> ReportLines(DevReport report) => Array.Empty<string>();

    /// <summary>What report.txt says when every check passes.</summary>
    string PassHeadline => "resizing is smooth";
}

internal sealed class DevPanelWindow : Window
{
    private readonly Window _main;
    private readonly TextBlock _fps = new() { FontFamily = new FontFamily("monospace"), FontSize = 13, Foreground = ThemeColors.Neutral[15] };
    private readonly TextBlock _status = new() { FontSize = 11.5, Foreground = ThemeColors.Neutral[11], TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _results = new() { Spacing = 8 };
    private readonly List<Button> _buttons = new();
    private IDevTest? _live;
    private Button? _liveButton;
    private bool _benchmarking;
    private bool _running = true;

    // Frame statistics, reset every second
    private TimeSpan _last = TimeSpan.MinValue;
    private TimeSpan _windowStart = TimeSpan.MinValue;
    private int _frames;
    private double _worstMs;
    private double _sumMs;

    public DevPanelWindow(Window main, List<IDevTest> tests)
    {
        _main = main;
        Title = "SparkyEdit dev panel";
        Width = 760;
        MaxHeight = Math.Max(500, main.Bounds.Height - 80);
        SizeToContent = SizeToContent.Height;
        CanResize = true;
        ShowInTaskbar = false;
        Background = ThemeColors.Neutral[2];
        WindowStartupLocation = WindowStartupLocation.Manual;
        double scale = main.RenderScaling;
        Position = new PixelPoint(main.Position.X + (int)(main.Bounds.Width * scale) - (int)(Width * scale) - 24, main.Position.Y + (int)(56 * scale));

        var stack = new StackPanel { Margin = new Thickness(14), Spacing = 8 };
        stack.Children.Add(new TextBlock { Text = "UI frame rate (live)", FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[15] });
        stack.Children.Add(_fps);
        stack.Children.Add(Divider());
        stack.Children.Add(new TextBlock { Text = "Tests", FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[15] });
        foreach (IDevTest test in tests)
            stack.Children.Add(TestRow(test));
        stack.Children.Add(_status);
        stack.Children.Add(Divider());
        stack.Children.Add(new TextBlock { Text = "Last benchmark", FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[15] });
        stack.Children.Add(_results);
        Content = new ScrollViewer { Content = stack, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };

        _fps.Text = "measuring...";
        _status.Text = "No test running.";
        ShowReport(DevPanel.LastReport);
        Closed += (_, _) =>
        {
            _running = false;
            StopLive();
        };
        _main.RequestAnimationFrame(Frame);
    }

    private static Border Divider() => new() { Height = 1, Background = ThemeColors.Neutral[5], Margin = new Thickness(0, 4) };

    private Control TestRow(IDevTest test)
    {
        var live = new Button { Content = "▶ " + test.Name, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        ToolTip.SetTip(live, test.Description);
        live.Click += (_, _) => ToggleLive(test, live);

        var bench = new Button { Content = "● Benchmark + recording", HorizontalContentAlignment = HorizontalAlignment.Left };
        ToolTip.SetTip(bench, "Measures every UI frame for 6 s, then records the whole window (native viewer included) at 60 fps. Each 5 s become one picture of 16 cells, " +
            "every cell the most different frame of its 312.5 ms. Writes chart.png, recording_N.jpg, frames/, report.txt to devout/" + test.Key + "/ in the project folder.");
        bench.Click += async (_, _) => await Benchmark(test);

        _buttons.Add(live);
        _buttons.Add(bench);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        Grid.SetColumn(bench, 1);
        row.Children.Add(live);
        row.Children.Add(bench);
        return row;
    }

    private void ToggleLive(IDevTest test, Button button)
    {
        if (_benchmarking)
            return;
        bool wasThis = ReferenceEquals(_live, test);
        StopLive();
        if (wasThis)
            return;
        _live = test;
        _liveButton = button;
        button.Content = "■ Stop: " + test.Name;
        _status.Text = test.Description;
        test.Start(_main);
    }

    private void StopLive()
    {
        if (_live == null)
            return;
        try { _live.Stop(_main); } catch { }
        if (_liveButton != null)
            _liveButton.Content = "▶ " + _live.Name;
        _live = null;
        _liveButton = null;
        _status.Text = "No test running.";
    }

    private async Task Benchmark(IDevTest test)
    {
        if (_benchmarking)
            return;
        StopLive();
        _benchmarking = true;
        foreach (Button b in _buttons)
            b.IsEnabled = false;
        try
        {
            DevReport report = await DevBenchmark.RunAsync(_main, test, s => _status.Text = s);
            DevPanel.SetLast(report);
            ShowReport(report);
            _status.Text = "Done. Files: " + report.Folder;
        }
        catch (Exception ex)
        {
            _status.Text = "Benchmark failed: " + ex.Message;
        }
        finally
        {
            _benchmarking = false;
            foreach (Button b in _buttons)
                b.IsEnabled = true;
        }
    }

    private void ShowReport(DevReport? report)
    {
        _results.Children.Clear();
        if (report == null)
        {
            _results.Children.Add(new TextBlock { Text = "Nothing yet. Press \"Benchmark + recording\".", Foreground = ThemeColors.Neutral[11] });
            return;
        }

        _results.Children.Add(new TextBlock { Text = report.Text, FontFamily = new FontFamily("monospace"), FontSize = 11.5, Foreground = ThemeColors.Neutral[13], TextWrapping = TextWrapping.Wrap });
        if (report.ChartBitmap != null)
            _results.Children.Add(new Image { Source = report.ChartBitmap, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly });
        if (report.Recording != null)
        {
            foreach (string image in report.Recording.Images)
            {
                if (!File.Exists(image))
                    continue;
                try
                {
                    _results.Children.Add(new TextBlock { Text = Path.GetFileName(image) + ": 16 cells = 5 s, each the most different frame of its 312.5 ms, left to right, top to bottom", Foreground = ThemeColors.Neutral[11], FontSize = 11.5 });
                    _results.Children.Add(new Image { Source = new Bitmap(image), Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly });
                }
                catch { }
            }
        }

        var open = new Button { Content = "Open output folder" };
        string folder = report.Folder;
        open.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("xdg-open", folder) { UseShellExecute = false }); } catch { }
        };
        _results.Children.Add(open);
    }

    // Runs once per UI frame of the main window (the same clock that lays out and draws the panels during a splitter drag)
    private void Frame(TimeSpan time)
    {
        if (!_running)
            return;

        if (_last != TimeSpan.MinValue)
        {
            double ms = (time - _last).TotalMilliseconds;
            _frames++;
            _sumMs += ms;
            _worstMs = Math.Max(_worstMs, ms);
        }
        _last = time;
        if (_windowStart == TimeSpan.MinValue)
            _windowStart = time;

        _live?.OnFrame(_main, time);

        double span = (time - _windowStart).TotalSeconds;
        if (span >= 1.0)
        {
            double fps = _frames / span;
            double avg = _frames > 0 ? _sumMs / _frames : 0;
            _fps.Text = $"{fps,6:0.0} fps   avg {avg:0.0} ms   worst {_worstMs:0.0} ms";
            _frames = 0;
            _sumMs = 0;
            _worstMs = 0;
            _windowStart = time;
        }
        _main.RequestAnimationFrame(Frame);
    }
}

/// <summary>
/// Moves every dock splitter back and forth on its own, one step per UI frame, through the same code a mouse drag uses (DockSplitter.SetRatio).
/// Panels, native viewers and the timeline all get the resizes a real drag would give them, so the fps shows how well they keep up.
/// The layout is restored when the test stops and is never saved by it.
/// </summary>
internal sealed class PanelResizeTest : IDevTest
{
    private const double Amplitude = 0.12; // fraction of the split, each way
    private const double PeriodSeconds = 2.5;

    private readonly Dictionary<DockSplitter, double> _home = new();
    private List<DockSplitter> _splitters = new();
    private TimeSpan _t0;
    private bool _first;
    private int _frame;

    public string Key => "resize";
    public string Name => "Resize panels (endless)";
    public string Description => "Splitters move on their own, forever. Watch the fps above, the viewer and the black bars. Click again to stop.";

    public void Start(Window main)
    {
        _home.Clear();
        _first = true;
        _frame = 0;
    }

    public void OnFrame(Window main, TimeSpan time)
    {
        if (_first)
        {
            _t0 = time;
            _first = false;
        }
        double t = (time - _t0).TotalSeconds;

        // The visual tree walk is not free and would show up in the measured fps, so the splitters are looked up twice a second (a layout change rebuilds them)
        if (_frame++ % 30 == 0)
            _splitters = main.GetVisualDescendants().OfType<DockSplitter>().ToList();

        int index = 0;
        foreach (DockSplitter splitter in _splitters)
        {
            if (splitter.GetRatio == null || splitter.SetRatio == null)
                continue;
            if (!_home.TryGetValue(splitter, out double home))
            {
                home = splitter.GetRatio();
                _home[splitter] = home;
            }
            // Each splitter has its own phase, so the layout never moves in lockstep
            double ratio = home + Amplitude * Math.Sin(2 * Math.PI * t / PeriodSeconds + index * 1.3);
            splitter.SetRatio(ratio);
            index++;
        }
    }

    public void Stop(Window main)
    {
        foreach (KeyValuePair<DockSplitter, double> pair in _home)
            pair.Key.SetRatio?.Invoke(pair.Value);
        _home.Clear();
    }
}
