namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

/// <summary>
/// Decides how the app starts: straight into the editor (command-line project, or the startup window switched off) or through the
/// <see cref="StartupWindow"/>, then swaps the editor in. See "LAUNCH" and "HAND-OFF" in Startup.Blueprint.cs.
/// Whatever goes wrong before the editor exists, the app still launches as it always did (rule 3).
/// </summary>
public static class AppLauncher
{
    /// <summary>The first argument that ends in ".sparky" is "open this" (Explorer double click, file association, drag onto the exe).</summary>
    internal static string? FindProjectArgument(string[]? args) =>
        args?.FirstOrDefault(a => a.EndsWith(SparkyFormat.Extension, StringComparison.OrdinalIgnoreCase));

    /// <summary>Starts the launcher from <c>OnFrameworkInitializationCompleted</c>, which is synchronous. Never throws.</summary>
    public static async void Start(IClassicDesktopStyleApplicationLifetime desktop)
    {
        try
        {
            await RunAsync(desktop);
        }
        catch (Exception ex)
        {
            // Last line of defence: nothing above may stop the editor from launching.
            Debug.WriteLine($"[Startup] Launcher failed: {ex}");
            EnsureEditor(desktop);
        }
    }

    private static async Task RunAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        StartupChoice? choice = null;
        StartupWindow? startup = null;

        try
        {
            // Settings and the recent list first: the startup window needs ProjectsFolder and ShowStartupWindow before it is shown.
            await SettingsStore.Instance.LoadAsync();
            await ShortcutStore.LoadAsync(); // the user's own keys, before any panel looks a key up
            await RecentProjectsStore.Instance.LoadAsync();
            RecentProjectsStore.Instance.Start(); // before the first project is opened, so that one is remembered too

            string? argument = FindProjectArgument(desktop.Args);
            string? notice = null;

            if (argument != null)
            {
                string full = RecentProjectsStore.NormalizePath(argument);
                if (File.Exists(full))
                    choice = new StartupChoice(StartupAction.OpenProject, Path: full);
                else
                    notice = $"The project '{Path.GetFileName(argument)}' was not found.";
            }

            if (choice == null && (SettingsStore.Instance.Current.ShowStartupWindow || notice != null))
            {
                startup = StartupWindow.Instance;
                desktop.MainWindow = startup.Window; // the lifetime shows it, and the app lives while it is open
                choice = await startup.ShowAsync(StartupPage.Home, notice);
            }
        }
        catch (Exception ex)
        {
            // Rule 3: log it and carry on with a plain editor.
            Debug.WriteLine($"[Startup] Startup path failed, launching the editor directly: {ex}");
            choice = null;
        }

        if (choice is { Action: StartupAction.Quit })
        {
            AiInstallService.Instance.CancelAll();
            SettingsStore.Instance.Flush();
            ShortcutStore.Flush();
            RecentProjectsStore.Instance.Flush();
            desktop.Shutdown();
            return;
        }

        await HandOffAsync(desktop, startup, choice);
    }

    /// <summary>
    /// The editor is created, set as the main window and shown FIRST; only then is the startup window closed (Avalonia shuts the app
    /// down when the last window closes). The project is opened after <c>new MainWindow()</c> because the timeline panel
    /// (TimelineContext.RebindTimeline) only exists once the editor is built.
    /// </summary>
    private static async Task HandOffAsync(IClassicDesktopStyleApplicationLifetime desktop, StartupWindow? startup, StartupChoice? choice)
    {
        Window? old = desktop.MainWindow;
        try
        {
            SettingsWindow.Instance.Close(); // owned by the startup window: it goes with it
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Startup] Could not close the settings window: {ex.Message}");
        }

        var editor = new MainWindow();
        desktop.MainWindow = editor;
        editor.Show();

        if (old != null && !ReferenceEquals(old, editor))
            startup?.CloseWindow();

        if (choice == null)
            return;

        try
        {
            // The editor shows SaveService's own error notification if this fails; the user keeps an empty editor and Ctrl+O.
            switch (choice.Action)
            {
                case StartupAction.OpenProject when choice.Path != null:
                    await SaveService.Instance.OpenAsync(choice.Path);
                    break;
                case StartupAction.NewProject when choice.New != null:
                    await SaveService.Instance.NewProjectAsync(choice.New);
                    break;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Startup] Running the startup choice failed: {ex}");
            NotificationPortal.Instance.Show(
                new Notification
                {
                    Type = NotificationType.Error,
                    Title = "Could not start the project",
                    Content = ex.Message,
                    DurationMs = 6000,
                }
            );
        }
    }

    /// <summary>Makes sure some editor window exists (used only when the launcher itself failed).</summary>
    private static void EnsureEditor(IClassicDesktopStyleApplicationLifetime desktop)
    {
        try
        {
            if (desktop.MainWindow is MainWindow)
                return;

            Window? old = desktop.MainWindow;
            var editor = new MainWindow();
            desktop.MainWindow = editor;
            editor.Show();
            old?.Close();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Startup] Could not create the editor: {ex}");
            Dispatcher.UIThread.Post(() => desktop.Shutdown(1));
        }
    }
}
