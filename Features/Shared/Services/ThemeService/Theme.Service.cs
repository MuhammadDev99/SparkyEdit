namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using SparkyEdit.Themes;
using System;

/// <summary>
/// Applies <see cref="AppSettings.Theme"/> (dark / light / system) to the whole app, at startup and live when the setting or system theme changes.
/// <para>
/// Three things have to follow the theme: (1) the app's own colours, <see cref="ThemeColors"/>, whose brushes are rewritten in place so every
/// control repaints by itself; (2) Avalonia's Fluent controls (text boxes, combo boxes, scroll bars, dialogs...) through
/// <c>RequestedThemeVariant</c>; (3) everything that draws outside Avalonia (the GPU timeline, keyframe and scene viewer canvases) or that copied a colour:
/// those listen to <see cref="ThemeColors.Changed"/> and redraw.
/// </para>
/// Call <see cref="Start"/> once, before the settings are loaded.
/// </summary>
public static class ThemeService
{
    private static bool _started;
    private static bool _platformHooked;
    private static AppThemeMode _mode = AppThemeMode.System;

    /// <summary>The Avalonia theme variant that matches the colours right now. Pass it to every window that must not just inherit it.</summary>
    public static ThemeVariant CurrentVariant => ThemeColors.IsLight ? ThemeVariant.Light : ThemeVariant.Dark;

    /// <summary>Resolves whether <paramref name="mode"/> should currently display the light theme.</summary>
    public static bool ResolveIsLight(AppThemeMode mode) => mode switch
    {
        AppThemeMode.Light => true,
        AppThemeMode.Dark => false,
        AppThemeMode.System => IsSystemLight(),
        _ => false,
    };

    private static bool IsSystemLight()
    {
        try
        {
            return Application.Current?.PlatformSettings?.GetColorValues().ThemeVariant == PlatformThemeVariant.Light;
        }
        catch
        {
            return false;
        }
    }

    private static void EnsurePlatformHook()
    {
        if (_platformHooked || Application.Current?.PlatformSettings is not { } platform)
            return;
        _platformHooked = true;
        platform.ColorValuesChanged += OnPlatformColorValuesChanged;
    }

    private static void OnPlatformColorValuesChanged(object? sender, PlatformColorValues e)
    {
        if (_mode == AppThemeMode.System)
            Apply(AppThemeMode.System);
    }

    /// <summary>Follows the settings from now on. The settings file is read later by <see cref="AppLauncher"/>, which raises <c>Changed</c>; that applies the saved theme.</summary>
    public static void Start()
    {
        if (_started)
            return;
        _started = true;

        EnsurePlatformHook();
        SettingsStore.Instance.Changed += settings => Apply(settings.Theme);
        Apply(SettingsStore.Instance.Current.Theme);
    }

    /// <summary>Switches the whole app to <paramref name="mode"/>. Safe to call from any thread, and when the theme already is that one.</summary>
    public static void Apply(AppThemeMode mode)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Apply(mode));
            return;
        }

        _mode = mode;
        EnsurePlatformHook();
        ThemeColors.Apply(ResolveIsLight(mode)); // raises ThemeColors.Changed when something changed

        ThemeVariant variant = CurrentVariant;
        if (Application.Current is not { } app)
            return;

        app.RequestedThemeVariant = variant;

        // Windows that pinned their own variant when they were created (the dialogs) do not inherit the app's.
        if (app.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            foreach (Window window in desktop.Windows)
                window.RequestedThemeVariant = variant;
        }
    }
}
