namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

/// <summary>
/// The Sketchfab window: search models on sketchfab.com, download them into the downloads folder (a setting, see <see cref="SketchfabLibrary.Root"/>)
/// and add them to the asset panel. Non-modal, one at a time, owned by the editor window. The window only SHOWS things: the downloads run in
/// <see cref="SketchfabDownloads"/>, the settings live in <see cref="SettingsStore"/>.
/// </summary>
public sealed class SketchfabWindow : ISingleton<SketchfabWindow>
{
    public static SketchfabWindow Instance { get; } = new();

    private Window? _window;

    private SketchfabWindow() { }

    public bool IsOpen => _window != null;

    /// <summary>Raised when the window opens or closes (the top bar button follows it to show whether the window is on).</summary>
    public event Action? OpenChanged;

    /// <summary>
    /// Set by the editor window: hands file paths to the asset panel's import (see <c>AssetPanelControl.ImportAsync</c>).
    /// Null until the editor exists; <see cref="ImportAsync"/> then tells the user instead of failing silently.
    /// </summary>
    public Func<IReadOnlyList<string>, Task>? ImportHandler { get; set; }

    public void Show()
    {
        if (_window != null)
        {
            _window.Activate();
            return;
        }

        var view = new SketchfabView();
        Window window = new()
        {
            Title = "Sketchfab",
            Width = 1040,
            Height = 740,
            MinWidth = 640,
            MinHeight = 420,
            Background = ThemeColors.Neutral[0],
            Content = view,
        };

        _window = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_window, window))
            {
                _window = null;
                OpenChanged?.Invoke();
            }
        };

        Window? owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is { IsVisible: true })
            window.Show(owner);
        else
            window.Show();
        OpenChanged?.Invoke();
    }

    public void Close() => _window?.Close();

    /// <summary>Opens the window, or closes it when it is open (the top bar button and Ctrl+Shift+M).</summary>
    public void Toggle()
    {
        if (_window != null)
            Close();
        else
            Show();
    }

    /// <summary>Adds a downloaded file to the asset panel (it handles duplicates, unpacking and progress itself).</summary>
    public async Task ImportAsync(string path)
    {
        if (ImportHandler == null)
        {
            SketchfabDownloads.Notify(NotificationType.Warning, "Sketchfab", "The asset panel is not ready yet. The file is saved in: " + Path.GetDirectoryName(path));
            return;
        }

        try
        {
            await ImportHandler([path]);
        }
        catch (Exception ex)
        {
            SketchfabDownloads.Notify(NotificationType.Error, "Sketchfab", "Could not add the model to the assets: " + ex.Message);
        }
    }
}
