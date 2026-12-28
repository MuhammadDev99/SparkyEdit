using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace SparkyEdit;

public class App : Application
{
    public override void Initialize()
    {
        Name = "SparkyEdit";

        // Never "follow Windows": the app's own theme setting decides (dark until the settings are loaded, see ThemeService).
        RequestedThemeVariant = ThemeVariant.Dark;

        // The SparkyEdit icon on every window (the .exe's own icon is ApplicationIcon in the .csproj); before the first window is created
        AppIcon.ApplyToAllWindows();
        // The interface scale of the settings, for every window and popup (they are wrapped when their content is set)
        SparkyEdit.Features.UiScale.Install();
        Styles.Add(new FluentTheme());
        // Rounded, accent-coloured CheckBox and ComboBox (dropdown) everywhere in the app
        SparkyEdit.Features.ModernControlStyles.Apply(this);
        // Every button (also the ones in dialogs and the editor) shows the pointing hand, except a disabled one.
        Styles.Add(new Style(x => x.Is<Button>())
        {
            Setters = { new Setter(InputElement.CursorProperty, new Cursor(StandardCursorType.Hand)) },
        });
        Styles.Add(new Style(x => x.Is<Button>().Class(":disabled"))
        {
            Setters = { new Setter(InputElement.CursorProperty, new Cursor(StandardCursorType.Arrow)) },
        });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        SparkyEdit.Features.CrashReportService.Instance.InstallUiHandlers();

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

        SparkyEdit.Dev.Perf.PerfRecorder.InstallHotkey(); // F7: start / stop the performance recording (Dev/Perf)

        // Light / dark theme: follows the settings from here on (the saved choice is applied when AppLauncher loads the settings file)
        SparkyEdit.Features.ThemeService.Start();

        // Interface language (English / Arabic): follows the settings from here on (the saved choice is applied when AppLauncher loads the settings file)
        SparkyEdit.Features.Loc.Start();

        // Auto Motion Blur: what was measured of the footage belongs to the project that was open
        SparkyContext.ActiveProjectChanged += SparkyEdit.PlaybackPipeline.SceneComposition.ContentMotionCache.Instance.Clear;

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // MCP server (enabled by default unless --no-mcp / SPARKY_MCP=0 is given): lets an AI client edit the project and take screenshots. Never throws.
            SparkyEdit.Mcp.McpServer.StartIfRequested(desktop.Args);

            // The startup window (new / open / recent) or the editor directly: AppLauncher decides, and never lets a failure stop the editor
            SparkyEdit.Features.AppLauncher.Start(desktop);
        }

        base.OnFrameworkInitializationCompleted();
    }
}