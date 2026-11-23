namespace SparkyEdit.AiModels;

using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia;
using SparkyEdit.Features;
using SparkyEdit.Themes;

/// <summary>
/// Non-modal floating window hosting <see cref="StartupAiModelsPage"/> from inside the editor
/// (opened by <see cref="AiModelBar"/> when a user clicks "Install model...").
/// </summary>
internal sealed class AiModelsWindow : ISingleton<AiModelsWindow>
{
    public static AiModelsWindow Instance { get; } = new();

    private Window? _window;

    private AiModelsWindow() { }

    public void Show(Window? owner = null)
    {
        if (_window != null)
        {
            _window.Activate();
            return;
        }

        var page = new StartupAiModelsPage(showBackButton: false);
        var window = new Window
        {
            Title = "AI Models",
            Width = 900,
            Height = 580,
            MinWidth = 760,
            MinHeight = 480,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeColors.Neutral[0],
            Content = page,
        };

        window.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                window.Close();
                e.Handled = true;
            }
        };

        window.Closed += (_, _) =>
        {
            page.Dispose();
            if (ReferenceEquals(_window, window))
                _window = null;
        };

        _window = window;
        page.OnShown();

        owner ??= (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner != null)
            window.Show(owner);
        else
            window.Show();
    }

    public void Close()
    {
        Window? window = _window;
        _window = null;
        window?.Close();
    }
}
