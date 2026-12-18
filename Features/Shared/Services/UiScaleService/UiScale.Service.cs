namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using System;
using System.Collections.Generic;

/// <summary>The range of the interface scale (the settings slider), in percent.</summary>
public static class UiScaleLimits
{
    public const int Min = 75;
    public const int Max = 200;
    public const int Default = 100;
    public const int Step = 5;

    public static int Clamp(int percent) => Math.Clamp(percent, Min, Max);
}

/// <summary>
/// The interface scale of the whole application (settings: <see cref="AppSettings.UiScalePercent"/>). Every window's content (editor, floating panels, settings,
/// startup, dialogs) and every popup (dropdown lists, menus, tool tips) is laid out through a <see cref="LayoutTransformControl"/>, so text, icons, buttons
/// and spacing all grow or shrink together and the layout re-flows to the new size (it is not a blurry zoom). Fixed-size windows (settings, startup, dialogs)
/// also grow or shrink with it. It follows the setting live.
/// <para>
/// Call <see cref="Install"/> once at startup: it wraps windows and popups by itself when their content is set, so no window needs to know about it.
/// </para>
/// <para>
/// The native surfaces (viewer, timeline, keyframe lanes) draw in device pixels themselves, so they must multiply their DPI scale by <see cref="Of"/>:
/// a control's layout size is in unscaled units, the pixels it covers on screen are layout size x window scaling x this factor.
/// </para>
/// </summary>
public static class UiScale
{
    /// <summary>
    /// The built-in scale every window and popup gets on top of the slider, so the slider at 100 % already reads "a bit bigger than raw". The one place to tune the default size.
    /// The startup and settings windows already lay their content out at 1.15 themselves (<see cref="UiLook.StartWindowScale"/>), so they do not get it a second time.
    /// </summary>
    public const double BaseScale = 1.15;

    /// <summary>The wrapper that applies the scale. Also the marker that tells "already wrapped".</summary>
    private sealed class Host : LayoutTransformControl
    {
        /// <summary>The built-in part of this wrapper's scale (<see cref="BaseScale"/>, or 1.0 when the content scales itself).</summary>
        public double Base { get; init; } = 1.0;
    }

    /// <summary>Set on every window whose content is wrapped.</summary>
    public static readonly AttachedProperty<bool> IsScaledProperty = AvaloniaProperty.RegisterAttached<Window, Window, bool>("IsScaled");

    /// <summary>The built-in part of a wrapped window's scale (see <see cref="BaseScale"/>).</summary>
    private static readonly AttachedProperty<double> BaseProperty = AvaloniaProperty.RegisterAttached<Window, Window, double>("Base", 1.0);

    /// <summary>The factor a window's size was last adjusted to (see <see cref="FollowsWithSize"/>).</summary>
    private static readonly AttachedProperty<double> SizedForProperty = AvaloniaProperty.RegisterAttached<Window, Window, double>("SizedFor", 1.0);

    private static readonly List<WeakReference<Host>> s_hosts = [];
    private static readonly List<WeakReference<Window>> s_sizedWindows = [];
    private static int s_appliedPercent = UiScaleLimits.Default;
    private static bool s_installed;

    /// <summary>The factor now chosen with the slider in the settings (1.0 = 100 %), without the built-in <see cref="BaseScale"/>.</summary>
    public static double Factor => UiScaleLimits.Clamp(SettingsStore.Instance.Current.UiScalePercent) / 100.0;

    /// <summary>Raised on the UI thread after the factor changed and every wrapper follows it.</summary>
    public static event Action? Changed;

    /// <summary>
    /// The extra scale of everything inside <paramref name="visual"/>'s window: the slider factor times the window's built-in scale when its content is wrapped, else 1.0.
    /// Cheap (no tree walk), safe to call every frame.
    /// </summary>
    public static double Of(Visual? visual) =>
        visual != null && TopLevel.GetTopLevel(visual) is Window window && window.GetValue(IsScaledProperty) ? Factor * window.GetValue(BaseProperty) : 1.0;

    /// <summary>Starts wrapping windows and popups. Call once from App.Initialize, before the first window exists.</summary>
    public static void Install()
    {
        if (s_installed)
            return;
        s_installed = true;

        s_appliedPercent = UiScaleLimits.Clamp(SettingsStore.Instance.Current.UiScalePercent);
        SettingsStore.Instance.Changed += OnSettingsChanged;
        ContentControl.ContentProperty.Changed.AddClassHandler<Window>(OnWindowContentChanged);
        Popup.ChildProperty.Changed.AddClassHandler<Popup>(OnPopupChildChanged);
    }

    /// <summary>Wraps <paramref name="content"/> so it follows the interface scale and marks <paramref name="window"/> as scaled.</summary>
    public static Control Wrap(Window window, Control content) => Wrap(window, content, BaseScale);

    private static Control Wrap(Window window, Control content, double baseScale)
    {
        if (content is Host)
            return content;
        window.SetValue(IsScaledProperty, true);
        window.SetValue(BaseProperty, baseScale);
        return MakeHost(content, baseScale);
    }

    private static Host MakeHost(Control content, double baseScale)
    {
        var host = new Host { Base = baseScale, LayoutTransform = Transform(Factor * baseScale), Child = content };
        s_hosts.Add(new WeakReference<Host>(host));
        return host;
    }

    /// <summary>True when the content already lays itself out at the built-in scale (the startup and settings windows), so it must not get <see cref="BaseScale"/> again.</summary>
    private static bool ScalesItself(Control content) =>
        content is LayoutTransformControl { LayoutTransform: ScaleTransform { ScaleX: > 1.0 } own } && Math.Abs(own.ScaleX - BaseScale) < 0.0001;

    private static ScaleTransform Transform(double factor) => new(factor, factor);

    // ---- windows ----

    private static void OnWindowContentChanged(Window window, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.NewValue is not Control content || content is Host || IsOverlay(window))
            return;

        // This runs after the window already took the content as its own child: let go of it first, or the wrapper cannot adopt it
        // ("The Control already has a parent"). The nested sets come back here with null / the wrapper, which return at the top.
        double baseScale = ScalesItself(content) ? 1.0 : BaseScale;
        window.Content = null;
        window.Content = Wrap(window, content, baseScale);

        if (FollowsWithSize(window))
        {
            double scale = Factor * baseScale;
            window.SetValue(SizedForProperty, 1.0);
            s_sizedWindows.Add(new WeakReference<Window>(window));
            ResizeBy(window, scale);
            window.SetValue(SizedForProperty, scale);
        }
    }

    /// <summary>Windows that are not part of the interface: the transparent drop-zone overlay of the docking, the small recording indicator.</summary>
    private static bool IsOverlay(Window window) => window.WindowDecorations == WindowDecorations.None || !window.ShowActivated;

    /// <summary>
    /// A window with a fixed design size (settings, startup, dialogs) grows with the scale. The editor and the floating panel windows are sized by the user
    /// (or by the workspace layout), so they keep their size and only their content scales.
    /// </summary>
    private static bool FollowsWithSize(Window window) => window is not MainWindow && window is not DockWindow;

    /// <summary>Multiplies the explicit size of a window (not one that sizes to its content, not a maximized one), keeping it on the screen.</summary>
    private static void ResizeBy(Window window, double ratio)
    {
        if (Math.Abs(ratio - 1.0) < 0.0001)
            return;

        window.MinWidth *= ratio;
        window.MinHeight *= ratio;

        if (window.SizeToContent != SizeToContent.Manual || window.WindowState != WindowState.Normal)
            return;

        double maxW = double.PositiveInfinity, maxH = double.PositiveInfinity;
        if (window.IsVisible && (window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary) is { } screen)
        {
            double scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;
            maxW = screen.WorkingArea.Width / scaling * 0.98;
            maxH = screen.WorkingArea.Height / scaling * 0.98;
        }

        if (!double.IsNaN(window.Width))
            window.Width = Math.Min(window.Width * ratio, maxW);
        if (!double.IsNaN(window.Height))
            window.Height = Math.Min(window.Height * ratio, maxH);
    }

    // ---- popups (dropdown lists, menus, tool tips) ----

    private static void OnPopupChildChanged(Popup popup, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.NewValue is not Control child || child is Host)
            return;

        // Same as for windows: the popup already adopted the child, so detach it before the wrapper takes it
        popup.Child = null;
        popup.Child = MakeHost(child, BaseScale);
    }

    // ---- following the setting ----

    private static void OnSettingsChanged(AppSettings settings)
    {
        int percent = UiScaleLimits.Clamp(settings.UiScalePercent);
        if (percent == s_appliedPercent)
            return;
        s_appliedPercent = percent;

        double factor = percent / 100.0;
        for (int i = s_hosts.Count - 1; i >= 0; i--)
        {
            if (s_hosts[i].TryGetTarget(out Host? host))
                host.LayoutTransform = Transform(factor * host.Base);
            else
                s_hosts.RemoveAt(i);
        }

        for (int i = s_sizedWindows.Count - 1; i >= 0; i--)
        {
            if (s_sizedWindows[i].TryGetTarget(out Window? window))
            {
                double scale = factor * window.GetValue(BaseProperty);
                ResizeBy(window, scale / window.GetValue(SizedForProperty));
                window.SetValue(SizedForProperty, scale);
            }
            else
                s_sizedWindows.RemoveAt(i);
        }

        Changed?.Invoke();
    }
}
