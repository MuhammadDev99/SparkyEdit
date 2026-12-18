namespace SparkyEdit.Features;

using Avalonia.Threading;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Diagnostics;
using System.Threading.Tasks;

/// <summary>The range of the auto save interval (the settings slider).</summary>
public static class AutoSaveLimits
{
    public const int Min = 30;
    public const int Max = 300;
    public const int Default = 60;
    public const int Step = 30;

    public static int Clamp(int seconds) => Math.Clamp(seconds, Min, Max);

    /// <summary>"30 seconds", "1 minute", "1 minute 30 seconds", "5 minutes".</summary>
    public static string Describe(int seconds)
    {
        seconds = Clamp(seconds);
        if (seconds < 60)
            return Loc.Seconds(seconds);

        int minutes = seconds / 60;
        int rest = seconds % 60;
        string text = Loc.Minutes(minutes);
        return rest == 0 ? text : Loc.JoinParts(text, Loc.Seconds(rest));
    }
}

/// <summary>
/// Writes a recovery autosave sidecar (<c>.sparky.autosave</c>) every N seconds (settings: AutoSaveEnabled / AutoSaveIntervalSeconds)
/// without overwriting the user's manual save checkpoint or clearing <see cref="SaveService.IsDirty"/>.
/// A tick does nothing when: the project was never saved (it has no path, and a file picker must never pop up by itself),
/// nothing changed, another save / open is running, or the user is in the middle of an edit gesture (retried next tick).
/// After a failed auto save it stops until a save succeeds, so a locked or missing folder does not raise an error every interval.
/// </summary>
internal sealed class AutoSaver
{
    public static AutoSaver Instance { get; } = new();

    private readonly DispatcherTimer _timer = new();
    private bool _running;
    private bool _paused;

    private AutoSaver()
    {
        _timer.Tick += async (_, _) => await TickAsync();
    }

    /// <summary>Call once at startup, on the UI thread.</summary>
    public void Start()
    {
        SettingsStore.Instance.Changed += _ => Apply();
        SaveService.Instance.Saved += result =>
        {
            if (result.Outcome == SaveOutcome.Saved)
                _paused = false;
        };
        Apply();
    }

    private void Apply()
    {
        AppSettings settings = SettingsStore.Instance.Current;
        if (!settings.AutoSaveEnabled)
        {
            _timer.Stop();
            return;
        }

        TimeSpan interval = TimeSpan.FromSeconds(AutoSaveLimits.Clamp(settings.AutoSaveIntervalSeconds));
        if (_timer.IsEnabled && _timer.Interval == interval)
            return; // unrelated setting changed: don't restart the countdown

        _timer.Stop();
        _timer.Interval = interval;
        _timer.Start();
    }

    private async Task TickAsync()
    {
        if (_running || _paused)
            return;

        SaveService save = SaveService.Instance;
        if (save.CurrentPath == null || !save.IsDirty || save.IsBusy || SessionManager.Instance.IsActive)
            return;

        _running = true;
        try
        {
            SaveResult result = await save.SaveAutosaveAsync();
            if (result.Outcome == SaveOutcome.Failed)
                _paused = true; // SaveService already told the user why
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AutoSave] {ex.Message}");
            _paused = true;
        }
        finally
        {
            _running = false;
        }
    }
}
