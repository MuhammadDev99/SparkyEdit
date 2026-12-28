namespace SparkyEdit.Features;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

/// <summary>How a stereo audio clip draws its waveform on the timeline. Mono clips always show one lane.</summary>
public enum ClipAudioWaveformLookPrefrence
{
    /// <summary>Two lanes, left over right.</summary>
    DoubleLanes,

    /// <summary>One lane with the loudest of left / right.</summary>
    SingleLane
}

/// <summary>Whether timeline audio waveforms reflect clip/track loudness with a draggable volume line.</summary>
public enum AudioLoudnessLookPreference
{
    /// <summary>Raw source peaks with the original waveform shading.</summary>
    Classic,

    /// <summary>Gain-accurate height and single-color loudness shading with a draggable volume line.</summary>
    Loudness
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
/// System is the factory default (follows the OS colour scheme); Dark and Light override it.
/// </summary>
public enum AppThemeMode
{
    Dark,
    Light,
    System
}

/// <summary>
/// How the toolbars in the corner of the viewers show while the mouse is not over them. Saved by name in settings.json, so never rename a member (add new ones instead).
/// </summary>
public enum ViewerToolbarVisibility
{
    Normal,
    Faded,
    Hidden
}

/// <summary>
/// The language of the user interface. Saved by name in settings.json, so never rename a member (add new ones instead).
/// English is the source language and the factory default. Arabic is written right to left (see <see cref="Loc"/>).
/// </summary>
public enum AppLanguage
{
    English,
    Arabic
}

/// <summary>The pages (tabs) of the settings window. Add a value here when a new group of settings appears.</summary>
public enum SettingsPage
{
    General,
    Layout,
    Timeline,
    Viewer,
    Audio,
    Graphics,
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

    /// <summary>Dark, light, or system-matched colours for the whole app. Applied by <see cref="ThemeService"/> at startup and live whenever it changes.</summary>
    public AppThemeMode Theme { get; init; } = AppThemeMode.System;

    /// <summary>Size of the editor interface in percent (text, icons, buttons and spacing together), 75 to 200. Applied live by <see cref="UiScale"/>; the settings and startup windows stay at 100 %.</summary>
    public int UiScalePercent { get; init; } = UiScaleLimits.Default;

    /// <summary>The language of the interface (English or Arabic). Applied by <see cref="Loc"/> at startup and live whenever it changes; Arabic also flips the layout of the translated windows to right to left.</summary>
    public AppLanguage Language { get; init; } = AppLanguage.English;

    /// <summary>Show the startup window (new / open / recent projects) when SparkyEdit starts. Off = straight into an empty editor.</summary>
    public bool ShowStartupWindow { get; init; } = true;

    /// <summary>How the startup window orders its project lists (chosen there, remembered here).</summary>
    public StartupSort StartupSort { get; init; } = StartupSort.LastOpened;

    /// <summary>Reverses <see cref="StartupSort"/> (Z to A, oldest first, smallest first).</summary>
    public bool StartupSortReversed { get; init; }

    /// <summary>Automatically send anonymous crash reports and error diagnostics to sparkyedit.com to help improve SparkyEdit.</summary>
    public bool SendCrashReports { get; init; } = true;

    /// <summary>Automatically check sparkyedit.com for new SparkyEdit releases on startup.</summary>
    public bool CheckForUpdates { get; init; } = true;

    /// <summary>Version string the user chose to skip automatic update notifications for.</summary>
    public string SkippedUpdateVersion { get; init; } = string.Empty;

    // ---- Timeline ----

    /// <summary>Drives <c>TimelineViewState.CombineWaveformChannels</c> (SingleLane = true).</summary>
    public ClipAudioWaveformLookPrefrence ClipAudioWaveformLook { get; init; } = ClipAudioWaveformLookPrefrence.DoubleLanes;

    /// <summary>Reflect clip/track volume in waveform height and brightness, with a draggable volume line.</summary>
    public AudioLoudnessLookPreference AudioLoudnessLook { get; init; } = AudioLoudnessLookPreference.Loudness;

    /// <summary>Drives <c>ClipView.FilmstripMode</c> (Poster = HeadFrameOnly, Filmstrip = Continuous).</summary>
    public ClipVideoFilmstripLookPrefrence ClipVideoFilmstripLook { get; init; } = ClipVideoFilmstripLookPrefrence.Filmstrip;

    /// <summary>Automatically select the clip under the playhead as you scrub, step, or pause playback.</summary>
    public bool SelectionFollowsPlayhead { get; init; } = false;

    // ---- Viewer ----

    /// <summary>Draw a small performance read-out (fps, decode / present time, GPU, proxy or original) in the top right corner of the viewport.</summary>
    public bool ShowViewportPerformance { get; init; } = false;

    /// <summary>The toolbars in the corner of the Viewer and the Scene Viewer: always drawn (Normal), slightly transparent until the mouse is over them (Faded), or invisible until the mouse is over them (Hidden).</summary>
    public ViewerToolbarVisibility ViewerToolbar { get; init; } = ViewerToolbarVisibility.Faded;

    // ---- Graphics ----

    /// <summary>
    /// The graphics card SparkyEdit decodes and renders on: the adapter name as Windows reports it ("name#2" for a second identical card).
    /// Empty = automatic (the first hardware GPU, as before). Read at startup, so a change needs a restart. Resolve it through <see cref="GpuCatalog"/>.
    /// </summary>
    public string RenderGpu { get; init; } = string.Empty;

    /// <summary>
    /// The NVIDIA GPU (its UUID, "GPU-...") the local AI tools run on. Empty = automatic (each tool's own default).
    /// Applied when an AI worker process starts. Resolve it through <see cref="GpuCatalog"/>.
    /// </summary>
    public string AiGpu { get; init; } = string.Empty;

    // ---- Audio ----

    /// <summary>Preferred audio output device name (empty = system default).</summary>
    public string AudioOutputDevice { get; init; } = string.Empty;

    /// <summary>Preferred audio input (microphone) device name (empty = system default).</summary>
    public string AudioInputDevice { get; init; } = string.Empty;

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

    // ---- Export (chosen in the export window, remembered here) ----

    /// <summary>The export window's last choices (format, quality, size, audio, folders). Saved by <see cref="ExportWindow"/>.</summary>
    public ExportPrefs Export { get; init; } = new();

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

    // ---- Workspaces (Docking) ----

    /// <summary>Name of the active workspace preset ("Editing", "3D / VFX", "Compact", "Dual Monitor").</summary>
    public string ActiveWorkspace { get; init; } = "Editing";

    /// <summary>Serialized <see cref="WorkspaceLayout"/> JSON. Empty = use the active preset.</summary>
    public string WorkspaceLayoutJson { get; init; } = string.Empty;

    /// <summary>The layouts the user saved by name in Settings > Layout (at most <see cref="SavedWorkspaceLayouts.MaxCount"/>), in slot order. Kept by "Reset to defaults".</summary>
    public IReadOnlyList<SavedWorkspaceLayout> SavedLayouts { get; init; } = [];

    /// <summary>Where the editor window was when it closed: "x,y,width,height,maximized" (pixels, 1 = maximized). Empty = let the system place it. Kept by "Reset to defaults".</summary>
    public string MainWindowPlace { get; init; } = string.Empty;
}

/// <summary>One layout saved by name: the name the user typed and the serialized <see cref="WorkspaceLayout"/> (main window tree and floating windows) it holds. Part of the settings file.</summary>
public sealed record SavedWorkspaceLayout(string Name, string Json);

/// <summary>Rules for the saved layouts list, so the settings page and the store agree on them.</summary>
public static class SavedWorkspaceLayouts
{
    /// <summary>How many layouts can be saved.</summary>
    public const int MaxCount = 16;

    /// <summary>Longest name a layout can have.</summary>
    public const int MaxNameLength = 40;

    /// <summary>A name as it is stored: trimmed, cut to <see cref="MaxNameLength"/>. Empty when there is nothing left.</summary>
    public static string CleanName(string? name)
    {
        string text = (name ?? string.Empty).Trim();
        return text.Length > MaxNameLength ? text[..MaxNameLength].TrimEnd() : text;
    }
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