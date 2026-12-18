namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.Themes;
using System;

/// <summary>
/// Borderless, click-through transparent top-level window used during tab drags so Premiere-style
/// drop-zone highlights render cleanly on top of native GPU surfaces (Diligent / Veldrid).
/// </summary>
internal sealed class DockDropOverlay : IDisposable
{
    /// <summary>How long a mid-drag <see cref="Hide"/> waits before the window is really hidden. Moving the pointer from one panel to the next hides the
    /// zone and shows the next one a moment later; without the wait each of those would unmap and map a real window, and the window manager (GNOME)
    /// announces every map of a window that does not take focus with a "... is ready" notification.</summary>
    private const int HideDelayMs = 150;

    private Window? _window;
    private DispatcherTimer? _hideTimer;

    public void ShowZone(PixelRect screenRect, Window owner)
    {
        if (screenRect.Width <= 4 || screenRect.Height <= 4)
        {
            Hide();
            return;
        }

        CancelPendingHide();
        Window win = EnsureWindow();
        double scale = win.RenderScaling > 0 ? win.RenderScaling : 1.0;
        win.Position = new PixelPoint(screenRect.X, screenRect.Y);
        win.Width = Math.Max(4, screenRect.Width / scale);
        win.Height = Math.Max(4, screenRect.Height / scale);
        if (win.IsVisible)
            return;

        // Owned by the main window: the window manager treats it as part of that window, so it neither takes focus nor posts a "window is ready" notification.
        // On X11 the owner and the drag-overlay window type are also set on the X window before the map (Avalonia sets them only while it maps),
        // and once more after it, because Avalonia writes the window type again while mapping.
        IntPtr ownerXid = OperatingSystem.IsLinux() ? owner.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero : IntPtr.Zero;
        PrepareNative(win, ownerXid);
        win.Show(owner);
        PrepareNative(win, ownerXid);
    }

    /// <summary>Hides the zone after a short wait, unless <see cref="ShowZone"/> is called again first (the pointer only moved to the next zone).</summary>
    public void Hide()
    {
        if (_window is not { IsVisible: true })
        {
            CancelPendingHide();
            return;
        }
        if (_hideTimer != null)
            return;

        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(HideDelayMs) };
        _hideTimer.Tick += (_, _) =>
        {
            CancelPendingHide();
            HideNow();
        };
        _hideTimer.Start();
    }

    /// <summary>Hides the zone at once: the drag ended (dropped or cancelled).</summary>
    public void HideNow()
    {
        CancelPendingHide();
        if (_window is { IsVisible: true })
            _window.Hide();
    }

    public void Dispose()
    {
        CancelPendingHide();
        Window? w = _window;
        _window = null;
        if (w != null)
        {
            try { w.Close(); } catch { }
        }
    }

    private void CancelPendingHide()
    {
        _hideTimer?.Stop();
        _hideTimer = null;
    }

    private static void PrepareNative(Window win, IntPtr ownerXid)
    {
        if (!OperatingSystem.IsLinux())
            return;
        try
        {
            if (win.TryGetPlatformHandle()?.Handle is { } xid && xid != IntPtr.Zero)
                LinuxX11.PrepareOverlayWindow(xid, ownerXid);
        }
        catch
        {
            // cosmetic only (the notification may show); the overlay itself works without it
        }
    }

    private Window EnsureWindow()
    {
        if (_window != null)
            return _window;

        Color accent = ThemeColors.Primary[9].Color;
        var fill = new SolidColorBrush(Color.FromArgb(72, accent.R, accent.G, accent.B));
        var stroke = new SolidColorBrush(Color.FromArgb(220, accent.R, accent.G, accent.B));

        _window = new Window
        {
            Title = "SparkyEdit drop zone",
            WindowDecorations = WindowDecorations.None,
            CanResize = false,
            ShowInTaskbar = false,
            Topmost = true,
            IsHitTestVisible = false,
            Focusable = false,
            ShowActivated = false, // it must never take focus from the window the drag started in
            Background = Brushes.Transparent,
            TransparencyLevelHint = [WindowTransparencyLevel.Transparent],
            Content = new Border
            {
                Background = fill,
                BorderBrush = stroke,
                BorderThickness = new Thickness(2),
                CornerRadius = new CornerRadius(4),
                IsHitTestVisible = false,
            },
        };
        return _window;
    }
}
