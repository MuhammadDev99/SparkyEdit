namespace SparkyEdit.Features;

using System;
using System.Threading.Tasks;

/// <summary>How a stereo audio clip draws its waveform on the timeline. Mono clips always show one lane.</summary>
public enum ClipAudioWaveformLookPrefrence
{
    /// <summary>Two lanes, left over right.</summary>
    DoubleLanes,

    /// <summary>One lane with the loudest of left / right.</summary>
    SingleLane
}

/// <summary>How a video clip draws its picture on the timeline.</summary>
public enum ClipVideoFilmstripLookPrefrence
{
    /// <summary>One frame at the head of the clip.</summary>
    Poster,

    /// <summary>Frames repeated along the clip.</summary>
    Filmstrip
}

/// <summary>How the asset panel lays out its assets.</summary>
public enum AssetPanelViewPrefrence
{
    Grid,
    List
}

/// <summary>What the asset panel sorts its assets by.</summary>
public enum AssetPanelSortPrefrence
{
    Imported,
    Name,
    Type,
    Duration,
    Size
}

/// <summary>
/// Which kinds of assets the asset panel shows: any combination of the toggles (All = none switched on = no filter).
/// Saved by name ("Video, Text"), so the single values of older settings files (All, Video, Audio, Image) still read as before.
/// </summary>
[System.Flags]
public enum AssetPanelFilterPrefrence
{
    All = 0,
    Video = 1,
    Audio = 2,
    Image = 4,
    Text = 8,
    ThreeD = 16,
    Track = 32,
    Matte = 64,
    Effects = 128,
    Sequence = 256
}

/// <summary>What the startup window sorts projects by. The natural direction is newest / largest / A to Z first.</summary>
public enum StartupSort
{
    /// <summary>When the project was last opened in SparkyEdit (projects never opened here fall back to their edit time).</summary>
    LastOpened,

    /// <summary>When the project file was last written.</summary>
    LastEdited,

    /// <summary>Project name, A to Z.</summary>
    Name,

    /// <summary>File size, largest first.</summary>
    Size
}

/// <summary>
/// The colour theme of the whole app. Saved by name in settings.json, so never rename a member (add new ones instead).
/// Dark is the original look and the factory default.
/// </summary>
public enum AppThemeMode
{
    Dark,
    Light
}

/// <summary>The pages (tabs) of the settings window. Add a value here when a new group of settings appears.</summary>
public enum SettingsPage
{
    General,
    Timeline,
    Viewer,
    Storage,
    Sketchfab
}

/// <summary>
/// Where the settings window was opened from. It decides which settings are offered: anything that could pull files
/// away from a project that is open (deleting the media cache) is only available from the startup window.
/// </summary>
public enum SettingsOrigin
{
    /// <summary>From the editor. A project is open and is using the media cache, so the cache cannot be deleted.</summary>
    Editor,

    /// <summary>From the startup window. No project is open, so nothing is using the media cache.</summary>
    Startup
}

/// <summary>
/// Every user setting, as one immutable value. Change something with <c>with { ... }</c> through
/// <see cref="ISettingsOperations.Update"/>; never mutate a shared instance.
/// Defaults here are the factory defaults that "Reset to defaults" returns to.
/// </summary>
public sealed record AppSettings
{
    // ---- General ----

    /// <summary>Dark or light colours for the whole app. Applied by <see cref="ThemeService"/> at startup and live whenever it changes.</summary>
    public AppThemeMode Theme { get; init; } = AppThemeMode.Dark;

    /// <summary>Show the startup window (new / open / recent projects) when SparkyEdit starts. Off = straight into an empty editor.</summary>
    public bool ShowStartupWindow { get; init; } = true;

    /// <summary>How the startup window orders its project lists (chosen there, remembered here).</summary>
    public StartupSort StartupSort { get; init; } = StartupSort.LastOpened;

    /// <summary>Reverses <see cref="StartupSort"/> (Z to A, oldest first, smallest first).</summary>
    public bool StartupSortReversed { get; init; }

    // ---- Timeline ----

    /// <summary>Drives <c>TimelineViewState.CombineWaveformChannels</c> (SingleLane = true).</summary>
    public ClipAudioWaveformLookPrefrence ClipAudioWaveformLook { get; init; } = ClipAudioWaveformLookPrefrence.DoubleLanes;

    /// <summary>Drives <c>ClipView.FilmstripMode</c> (Poster = HeadFrameOnly, Filmstrip = Continuous).</summary>
    public ClipVideoFilmstripLookPrefrence ClipVideoFilmstripLook { get; init; } = ClipVideoFilmstripLookPrefrence.Poster;

    // ---- Viewer ----

    /// <summary>Draw a small performance read-out (fps, decode / present time, GPU, proxy or original) in the top right corner of the viewport.</summary>
    public bool ShowViewportPerformance { get; init; } = false;

    // ---- Asset panel (chosen in the panel, remembered here) ----

    /// <summary>Grid of cards or list of rows.</summary>
    public AssetPanelViewPrefrence AssetPanelView { get; init; } = AssetPanelViewPrefrence.Grid;

    /// <summary>What the asset panel is sorted by.</summary>
    public AssetPanelSortPrefrence AssetPanelSort { get; init; } = AssetPanelSortPrefrence.Imported;

    /// <summary>Ascending = oldest / A to Z / smallest first.</summary>
    public bool AssetPanelSortAscending { get; init; } = true;

    /// <summary>The type filter toggles that are on (All = none, no filter).</summary>
    public AssetPanelFilterPrefrence AssetPanelFilter { get; init; } = AssetPanelFilterPrefrence.All;

    /// <summary>The asset panel's search bar is shown (in place of the type toggles).</summary>
    public bool AssetPanelSearchOpen { get; init; } = false;

    /// <summary>Outline the timeline clips that use the assets selected in the panel.</summary>
    public bool AssetPanelClipHighlight { get; init; } = true;

    // ---- Storage ----

    /// <summary>
    /// The folder that holds one sub-folder per project (<c>&lt;folder&gt;/&lt;name&gt;/&lt;name&gt;.sparky</c>).
    /// Empty = the default, <c>Documents/SparkyEdit</c>. Always read it through <see cref="SparkyPaths.ProjectsRoot"/>.
    /// </summary>
    public string ProjectsFolder { get; init; } = string.Empty;

    /// <summary>Save the open project in place now and then (only when it has unsaved changes). See <see cref="AutoSaver"/>.</summary>
    public bool AutoSaveEnabled { get; init; } = true;

    /// <summary>Seconds between auto saves, <see cref="AutoSaveLimits.Min"/> to <see cref="AutoSaveLimits.Max"/>. Always read it through <see cref="AutoSaveLimits.Clamp"/>: the file may hold anything.</summary>
    public int AutoSaveIntervalSeconds { get; init; } = AutoSaveLimits.Default;

    /// <summary>Where optional local AI models and their isolated Python runtimes are stored. Empty = default (<see cref="SparkyPaths.DefaultAiModelsRoot"/>). Always read through <see cref="SparkyPaths.AiModelsRoot"/>.</summary>
    public string AiModelsFolder { get; init; } = string.Empty;

    // ---- Sketchfab (the Sketchfab window) ----

    /// <summary>
    /// The user's Sketchfab API token (sketchfab.com -> Settings -> Password &amp; API). Needed to DOWNLOAD, not to search. Stored as plain text in settings.json
    /// like the rest of the settings: it only ever goes to api.sketchfab.com.
    /// </summary>
    public string SketchfabApiToken { get; init; } = string.Empty;

    /// <summary>Where downloaded Sketchfab models are saved. Empty = the default, <see cref="SparkyPaths.DefaultSketchfabRoot"/>. Always read it through <see cref="SketchfabLibrary.Root"/>.</summary>
    public string SketchfabDownloadsFolder { get; init; } = string.Empty;

    /// <summary>Import a model into the asset panel as soon as its download is finished.</summary>
    public bool SketchfabAddAfterDownload { get; init; } = true;
}

/// <summary>
/// The settings store: the single source of truth for <see cref="AppSettings"/>. The window only reads and
/// writes through this, and the rest of the app only reads it and listens to <see cref="Changed"/>.
/// </summary>
public interface ISettingsOperations
{
    /// <summary>The settings right now. Never null (factory defaults until a file is loaded).</summary>
    AppSettings Current { get; }

    /// <summary>Raised after <see cref="Current"/> was replaced, with the new value. Not raised when nothing actually changed.</summary>
    event Action<AppSettings>? Changed;

    /// <summary>Applies a change: builds the new value from the current one, raises <see cref="Changed"/> and schedules a save.</summary>
    void Update(Func<AppSettings, AppSettings> change);

    /// <summary>Back to the factory defaults (raises <see cref="Changed"/> once).</summary>
    void ResetToDefaults();

    /// <summary>Reads the settings file at startup. A missing or unreadable file falls back to defaults and is not an error.</summary>
    Task LoadAsync();

    /// <summary>Writes the settings file now (normally called by the store itself, debounced, after <see cref="Update"/>).</summary>
    Task SaveAsync();
}

/// <summary>
/// The settings window. Unlike the clip / marker option dialogs it is NOT a confirm-or-cancel dialog: settings are
/// not document edits (no undo), so every control applies immediately through <see cref="ISettingsOperations"/>
/// and the user sees the result on the timeline behind the window. It is therefore non-modal and has no result.
/// </summary>
public interface ISettingsWindowOperations
{
    /// <summary>
    /// Opens the window, or brings the already open one to the front. <paramref name="page"/> null = keep / first page.
    /// <paramref name="origin"/> is where it was opened from (see <see cref="SettingsOrigin"/>); an open window that was
    /// opened from somewhere else is rebuilt so it offers the right settings.
    /// </summary>
    void Show(SettingsPage? page = null, SettingsOrigin origin = SettingsOrigin.Editor);

    void Close();
}