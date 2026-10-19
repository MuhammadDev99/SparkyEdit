using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace SparkyEdit;

public class App : Application
{
    public override void Initialize()
    {
        // The editor is dark-only: without this, text boxes / combo boxes / dialogs follow the Windows light / dark setting.
        RequestedThemeVariant = ThemeVariant.Dark;
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted()
    {
#if DEBUG
        // First of all: the log window, so everything after this (settings, startup window, project loading) shows up in it
        try
        {
            SparkyLogger.Log("SparkyEdit starting", "Startup", "App");
            SparkyEdit.Features.LoggerWindow.Instance.Show();
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Logger] Could not open the log window: {ex}");
        }
#endif

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // The startup window (new / open / recent) or the editor directly: AppLauncher decides, and never lets a failure stop the editor
            SparkyEdit.Features.AppLauncher.Start(desktop);
        }

        base.OnFrameworkInitializationCompleted();
    }
}