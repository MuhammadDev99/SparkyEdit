namespace SparkyEdit.Features;

using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using SparkyEdit.TimelinePanel.Features;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

/// <summary>How the settings turn into what the timeline draws (the one place that knows the mapping).</summary>
public static class SettingsMapping
{
    /// <summary>Video clips: Poster = head frame only, Filmstrip = frames along the whole clip.</summary>
    public static FilmstripDisplayMode ToDisplayMode(this ClipVideoFilmstripLookPrefrence look) =>
        look == ClipVideoFilmstripLookPrefrence.Filmstrip ? FilmstripDisplayMode.Continuous : FilmstripDisplayMode.HeadFrameOnly;

    /// <summary>Stereo audio: SingleLane = one combined lane, DoubleLanes = left over right.</summary>
    public static bool ToCombineChannels(this ClipAudioWaveformLookPrefrence look) => look == ClipAudioWaveformLookPrefrence.SingleLane;
}

/// <summary>
/// The settings store: single source of truth for <see cref="AppSettings"/>, saved as JSON in
/// <c>%AppData%/SparkyEdit/settings.json</c>. Changes are saved a moment after the last one (debounced) and once more on exit.
/// </summary>
public sealed class SettingsStore : ISettingsOperations, ISingleton<SettingsStore>
{
    public static SettingsStore Instance { get; } = new();

    private const int SaveDelayMs = 400;

    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SparkyEdit", "settings.json");

    private static readonly JsonSerializerSettings Json = new()
    {
        Formatting = Formatting.Indented,
        Converters = { new StringEnumConverter() },
    };

    private readonly object _saveLock = new();
    private AppSettings _current = new();
    private CancellationTokenSource? _pendingSave;

    private SettingsStore() { }

    public AppSettings Current => _current;

    public event Action<AppSettings>? Changed;

    public void Update(Func<AppSettings, AppSettings> change)
    {
        AppSettings next = change(_current);
        if (next == _current)
            return;

        _current = next;
        Changed?.Invoke(next);
        ScheduleSave();
    }

    public void ResetToDefaults() => Update(_ => new AppSettings());

    public async Task LoadAsync()
    {
        try
        {
            if (!File.Exists(FilePath))
                return;

            string text = await File.ReadAllTextAsync(FilePath); // resumes on the caller's (UI) thread, so Changed fires there
            AppSettings? loaded = JsonConvert.DeserializeObject<AppSettings>(text, Json);
            if (loaded == null || loaded == _current)
                return;

            _current = loaded;
            Changed?.Invoke(loaded);
        }
        catch (Exception ex)
        {
            // Missing / unreadable / hand-edited-wrong file: keep the defaults, not an error for the user.
            Debug.WriteLine($"[Settings] Could not load '{FilePath}': {ex.Message}");
        }
    }

    public Task SaveAsync() => Task.Run(WriteFile);

    /// <summary>Writes right now, blocking. Used when the app closes so a change made a split second ago is not lost.</summary>
    public void Flush()
    {
        lock (_saveLock)
        {
            _pendingSave?.Cancel();
            _pendingSave = null;
        }
        WriteFile();
    }

    private void ScheduleSave()
    {
        CancellationTokenSource cts = new();
        lock (_saveLock)
        {
            _pendingSave?.Cancel();
            _pendingSave = cts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(SaveDelayMs, cts.Token).ConfigureAwait(false);
                WriteFile();
            }
            catch (OperationCanceledException) { }
        });
    }

    private void WriteFile()
    {
        try
        {
            string json = JsonConvert.SerializeObject(_current, Json);
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);

            // Write to a temp file first so a crash mid-write never leaves a half-written settings file.
            string temp = FilePath + ".tmp";
            lock (_saveLock)
            {
                File.WriteAllText(temp, json);
                File.Move(temp, FilePath, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Settings] Could not save '{FilePath}': {ex.Message}");
        }
    }
}
