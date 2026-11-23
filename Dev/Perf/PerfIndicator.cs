namespace SparkyEdit.Dev.Perf;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using System;
using System.Diagnostics;

/// <summary>
/// The "recording is on" badge: a small always-on-top window in the top right corner of the main screen (red + running clock while recording,
/// amber while the report is made, green with the file name when it is saved, then it closes itself). It never takes the focus.
/// UI thread only.
/// </summary>
internal sealed class PerfIndicator
{
    private Window? _window;
    private TextBlock? _text;
    private DispatcherTimer? _timer;
    private long _t0;

    public void ShowRecording(string stopKey)
    {
        _t0 = Stopwatch.GetTimestamp();
        Ensure();
        Set("#C62828", () => $"● REC  {Elapsed()}   ({stopKey} to stop)");
        _timer?.Stop();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => _text!.Text = $"● REC  {Elapsed()}   ({stopKey} to stop)";
        _timer.Start();
    }

    public void ShowAnalysing()
    {
        _timer?.Stop();
        Ensure();
        Set("#B26A00", () => "Analysing the recording...");
    }

    public void ShowDone(string path)
    {
        _timer?.Stop();
        Ensure();
        Set("#2E7D32", () => "Saved: " + path);
        CloseAfter(12);
    }

    public void ShowFailed(string message)
    {
        _timer?.Stop();
        Ensure();
        Set("#6A1B9A", () => "Recording report failed: " + message);
        CloseAfter(12);
    }

    public void Close()
    {
        _timer?.Stop();
        try { _window?.Close(); } catch { }
        _window = null;
    }

    private string Elapsed()
    {
        double s = (Stopwatch.GetTimestamp() - _t0) / (double)Stopwatch.Frequency;
        return $"{(int)s / 60:00}:{(int)s % 60:00}";
    }

    private void Set(string background, Func<string> text)
    {
        _window!.Background = new SolidColorBrush(Color.Parse(background));
        _text!.Text = text();
    }

    private void CloseAfter(int seconds)
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        Window? mine = _window;
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (ReferenceEquals(_window, mine)) // a newer recording may already use the window
                Close();
        };
        t.Start();
    }

    private void Ensure()
    {
        if (_window != null)
            return;
        _text = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Margin = new Thickness(14, 6),
        };
        _window = new Window
        {
            Title = "Performance recording",
            Width = 420,
            Height = 64,
            CanResize = false,
            ShowInTaskbar = false,
            ShowActivated = false, // the editor / viewer keeps the focus
            Topmost = true,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Content = _text,
        };
        try
        {
            if (_window.Screens.Primary is { } screen)
                _window.Position = new PixelPoint(screen.WorkingArea.Right - 440, screen.WorkingArea.Y + 8);
        }
        catch
        {
        }
        _window.Show();
    }
}
