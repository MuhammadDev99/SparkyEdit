using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using System;

namespace SparkyEdit;

public class ViewDebug
{
    private static readonly Lazy<ViewDebug> _instance = new(() => new ViewDebug());
    public static ViewDebug Instance => _instance.Value;

    private ViewDebug() { }

    /// <summary>
    /// Spawns a floating debug window containing the specified view.
    /// </summary>
    /// <param name="view">The Avalonia control to display.</param>
    /// <param name="width">Desired content width in pixels.</param>
    /// <param name="height">Desired content height in pixels.</param>
    /// <param name="gap">Margin around the view (default 20px).</param>
    /// <param name="title">Optional window title (defaults to control name).</param>
    /// <returns>The created Window instance.</returns>
    public Window SpawnWindow(
        Control view,
        double width,
        double height,
        double gap = 20,
        string? title = null)
    {
        // Ensure UI calls run on the Avalonia UI Thread
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return Dispatcher.UIThread.Invoke(() => SpawnWindow(view, width, height, gap, title));
        }

        // Allow the inner element to fill the available space inside the gap
        view.HorizontalAlignment = HorizontalAlignment.Stretch;
        view.VerticalAlignment = VerticalAlignment.Stretch;

        var window = new Window
        {
            Title = title ?? $"[Debug] {view.GetType().Name}",

            // Total window size = content size + 20px gap on each side
            Width = width + (gap * 2),
            Height = height + (gap * 2),

            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Background = new SolidColorBrush(Color.Parse("#121212")),

            // 20px gap wrapping the element
            Content = new Border
            {
                Padding = new Thickness(gap),
                Child = view
            }
        };

        window.Show();
        return window;
    }
}