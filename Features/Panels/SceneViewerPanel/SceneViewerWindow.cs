namespace SparkyEdit.SceneViewerPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using System;

/// <summary>
/// The window that holds the Scene Viewer. It is a separate window because the editor's own window has no room for it: the panel fills it completely
/// (like the Scene window of Unity). One at a time; owned by the editor window, so it closes with it. Closing it only closes the view.
/// </summary>
public sealed class SceneViewerWindow : ISingleton<SceneViewerWindow>
{
    public static SceneViewerWindow Instance { get; } = new();

    private Window? _window;
    private SceneViewerPanelControl? _panel;

    private SceneViewerWindow() { }

    public bool IsOpen => _window != null;

    /// <summary>The window, for dialogs that belong to it (Scene Settings).</summary>
    internal Window? Handle => _window;

    public void Show()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            return;
        if (_window != null)
        {
            _window.Activate();
            return;
        }

        SceneViewerPanelControl panel = new();
        _panel = panel;
        Window window = new()
        {
            Title = "Scene Viewer",
            Width = 1280,
            Height = 800,
            MinWidth = 480,
            MinHeight = 320,
            Background = global::SparkyEdit.Themes.ThemeColors.Neutral[0],
            RequestedThemeVariant = global::SparkyEdit.Features.ThemeService.CurrentVariant,
            Content = panel,
        };

        _window = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_window, window))
            {
                _window = null;
                _panel = null;
            }
        };

        Window? owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is { IsVisible: true })
            window.Show(owner);
        else
            window.Show();
    }

    /// <summary>Opens the viewer (or brings it to the front) and frames the clips selected in the timeline.</summary>
    public void FocusSelection()
    {
        Show();
        _panel?.RequestFocusOnSelection();
    }

    public void Close()
    {
        _window?.Close();
    }
}
