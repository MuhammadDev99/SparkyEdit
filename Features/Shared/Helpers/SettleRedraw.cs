namespace SparkyEdit.Features;

using Avalonia.Threading;
using System;

/// <summary>
/// Repairs a native GPU surface (a <c>NativeControlHost</c> child window) that stayed black / stale after it was created or moved.
///
/// A dock operation rebuilds the whole panel tree, so every native surface is destroyed and created again at once. The renderer
/// starts drawing while the X11 window is not yet mapped, moved or sized to its final place, and those first frames are lost:
/// nothing asks for another one, so the panel stays black until something else repaints it (a scrub, a resize). <see cref="Kick"/>
/// asks for a few more redraws over the next half second, which is long enough for the window to settle. A redraw of an
/// already-correct surface is one cheap frame, so this never needs to know whether it was really needed.
/// </summary>
internal sealed class SettleRedraw
{
    /// <summary>Gap before each redraw (ms): quick first, then spreading out (cumulative: 50, 170, 420, 920).</summary>
    private static readonly int[] GapsMs = [50, 120, 250, 500];

    private readonly Action _redraw;
    private DispatcherTimer? _timer;
    private int _step;

    /// <param name="redraw">Asks the surface for a frame (UI thread). Must be cheap and safe to call when the surface is not ready.</param>
    public SettleRedraw(Action redraw) => _redraw = redraw;

    /// <summary>(Re)starts the sequence. Callable from any thread.</summary>
    public void Kick()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Kick);
            return;
        }

        _timer ??= CreateTimer();
        _timer.Stop();
        _step = 0;
        _timer.Interval = TimeSpan.FromMilliseconds(GapsMs[0]);
        _timer.Start();
    }

    /// <summary>Stops the sequence (the surface is going away). Callable from any thread.</summary>
    public void Cancel()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Cancel);
            return;
        }

        _timer?.Stop();
    }

    private DispatcherTimer CreateTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Render);
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _redraw();
            if (++_step < GapsMs.Length)
            {
                timer.Interval = TimeSpan.FromMilliseconds(GapsMs[_step]);
                timer.Start();
            }
        };
        return timer;
    }
}
