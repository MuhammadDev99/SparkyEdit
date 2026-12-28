# Features/Windows (generated file list)

## Features/Windows/ExportWindow/
- `Export.AudioBatch.cs` (126) ExportMode, AudioBatchExport - What the export window is set up to export.
- `Export.AudioRange.cs` (140) AudioRangeExport - Exports a range of the timeline as a single mixed audio file (WAV 16-bit, WAV 24-bit, MP3, FLAC, or AAC/M4A).
- `Export.Blueprint.cs` (588) ExportCodec, ExportQuality, ExportAudioCodec, ExportColorDepth, ExportSubtitles, ExportAudioFormat, +7 more - The video codec (and with it the container) of an export.
- `Export.Hardware.cs` (497) GpuVendors, HardwareChoice, HardwareEncoders - The GPU vendors found on this machine (a machine can have several: a laptop's iGPU + dGPU, two cards...).
- `Export.Job.cs` (480) ExportJob - The camera viewer's surface does the drawing, so the viewer shows the export while it runs; IsRunning keeps the viewer's own ticks and the playback away.
- `Export.Queue.cs` (318) ExportJobStatus, ExportQueueItem, ExportQueue : ISingleton<ExportQueue>, ExportQueuePanelControl : UserControl
- `Export.RangeBar.cs` (192) RangeBar : Panel - The range bar of the export window: a track for the whole timeline, the exported part filled in, and two round knobs (In and Out) that can be dragged, nudged with Left / Right (Shift = about one second) or jumped by clic
- `Export.Subtitles.cs` (109) SubtitleCue, SubtitleExporter
- `Export.Window.Controls.cs` (445) ExportWindow - The small building blocks of the export window (labels, sections, the segmented and card choosers) and the parsing / formatting helpers.
- `Export.Window.cs` (1413) ExportWindow : ISingleton<ExportWindow> - The export window: renders the active timeline (or the part between an In and an Out point) to a video file, an audio file, a folder of PNG images, or the audio clips to WAV files.

## Features/Windows/MaterialEditorWindow/
- `AssetImagePickerWindow.cs` (269) AssetImagePickerWindow : Window - Modal thumbnail grid window for picking an ImageAsset from the Assets panel (with search, clear, and Import Image to Assets).
- `MaterialEditorWindow.cs` (575) PbrSphereThumbnail, MaterialEditorWindow : Window - Fast software GGX-shaded sphere preview renderer for MaterialAsset thumbnails and editor preview.
- `MaterialPickerWindow.cs` (273) MaterialPickerWindow : Window - Modal thumbnail grid window for selecting one or more MaterialAssets from the project (mirrors AssetImagePickerWindow).

## Features/Windows/SettingsWindow/
- `Settings.AudioTest.cs` (292) SettingsWindow - The "test" half of Settings > Audio: a sound on the chosen speakers and a live level bar on the chosen microphone, so the person can hear / see that the device they picked is the one they meant.
- `Settings.Blueprint.cs` (357) ClipAudioWaveformLookPrefrence, AudioLoudnessLookPreference, ClipVideoFilmstripLookPrefrence, AssetPanelViewPrefrence, AssetPanelSortPrefrence, AssetPanelFilterPrefrence, +11 more - How a stereo audio clip draws its waveform on the timeline.
- `Settings.Cache.cs` (49) CacheLocation - Changes where the media cache lives.
- `Settings.Gpu.cs` (121) SettingsWindow - The "Graphics" page: which graphics card SparkyEdit decodes / renders on, and which one the local AI tools run on.
- `Settings.Language.cs` (55) SettingsWindow - The language dropdown of Settings > General.
- `Settings.Layouts.cs` (383) SettingsWindow, LayoutNameWindow - The "Saved layouts" setting (Layout page): panel layouts saved by name, each with Load / Rename / Delete.
- `Settings.Look.cs` (87) SettingsWindow - The look of the buttons inside the settings window (only here: the rest of the editor keeps its own buttons).
- `Settings.Sidebar.cs` (197) SettingsSidebarItem, SettingsIcons - One entry of the settings sidebar: an icon, the page name, a small accent bar on the left while selected, and a soft hover fill.
- `Settings.Store.cs` (189) SettingsMapping, SettingsStore : ISettingsOperations, ISingleton<SettingsStore> - How the settings turn into what the timeline draws (the one place that knows the mapping).
- `Settings.Window.cs` (1667) SettingsWindow : ISettingsWindowOperations, ISingleton<SettingsWindow> - The settings window. Non-modal, no OK / Cancel: every control writes straight to SettingsStore and the timeline behind the window updates at once.

## Features/Windows/ShortcutsWindow/
- `Shortcuts.Defaults.cs` (188) ShortcutDefaults - The factory keys of every panel, with the name and group each action has in the shortcuts window.
- `Shortcuts.Icons.cs` (141) ShortcutButtonTone, ShortcutIcons - How a button of the shortcuts window is coloured.
- `Shortcuts.Registry.cs` (579) ShortcutInfo, ShortcutDef : struct, Enum, ShortcutKeys, ShortcutReserved, IShortcutScope, ShortcutScope : IShortcutScope, +2 more - One action a shortcut can trigger, as the shortcuts window lists it.
- `Shortcuts.Window.cs` (707) ShortcutsWindow : ISingleton<ShortcutsWindow>, ShortcutsView - The keyboard shortcuts window.

## Features/Windows/SketchfabWindow/
- `Sketchfab.Blueprint.cs` (205) SketchfabSort, SketchfabModel, SketchfabSearchOptions, SketchfabPage, SketchfabArchive, SketchfabSidecar, +5 more - How the Sketchfab search orders its results.
- `Sketchfab.Client.cs` (327) SketchfabClient : ISingleton<SketchfabClient> - The part of the Sketchfab Data API v3 (https://docs.sketchfab.com/data-api/v3) the editor uses: GET /v3/search?type=models public, no token needed GET /v3/models/{uid} public, license and author GET /v3/models/{uid}/down
- `Sketchfab.Downloads.cs` (195) DownloadState, DownloadJob, SketchfabDownloads : ISingleton<SketchfabDownloads>
- `Sketchfab.Icons.cs` (170) SketchfabIcons - Stroke icons for the Sketchfab window, drawn on the same 24x24 grid as the asset panel's AssetIcons so they can be shown through IconView .
- `Sketchfab.Layout.cs` (99) SketchfabViewStyle, FillWrapPanel : Panel - How the models are shown, in both the Browse and the Downloaded page.
- `Sketchfab.View.cs` (1261) SketchfabView : UserControl - What is inside the Sketchfab window.
- `Sketchfab.Window.cs` (104) SketchfabWindow : ISingleton<SketchfabWindow> - The Sketchfab window: search models on sketchfab.com, download them into the downloads folder (a setting, see Root) and add them to the asset panel.

## Features/Windows/StartupWindow/
- `Startup.AiModels.cs` (1390) StartupAiModelsPage : DockPanel, IDisposable - AI Models management page shared by StartupWindow and the floating in-editor AiModelsWindow .
- `Startup.Blueprint.cs` (419) StartupPage, StartupAction, NewProjectOptions, StartupChoice, IStartupOperations, RecentProject, +7 more - ========================================================================================== STARTUP WINDOW BLUEPRINT (Features/StartupWindow/Startup.Blueprint.cs) The first thing the user sees: a small window to START a p
- `Startup.Delete.cs` (234) SizeText, ProjectDeleter, CacheMaintenance - Short, human text for sizes (shared by the startup window and the settings window).
- `Startup.Edit.cs` (173) ProjectSettings, ProjectEditor - What the Edit page can change about a project that is not open.
- `Startup.Icons.cs` (387) StartupIcons, Spinner : Control - Stroke icons for the startup and settings windows, on the same 24x24 grid as the timeline's and the asset panel's icons so they are shown through IconView.
- `Startup.Launcher.cs` (195) AppLauncher - Decides how the app starts: straight into the editor (command-line project, or the startup window switched off) or through the StartupWindow, then swaps the editor in.
- `Startup.Recent.cs` (296) RecentProjectsStore : IRecentProjectsOperations, ISingleton<RecentProjectsStore> - The recent projects list, saved as JSON in %AppData%/SparkyEdit/recent.json (next to settings.json, same way of writing: debounced, temp file + move, flushed on exit).
- `Startup.Scanner.cs` (64) ProjectScanner : IProjectScanner - Finds the projects in the projects folder: <root>/<Name>/<Name>.sparky , one level deep (the folder-per-project convention of SparkyPaths).
- `Startup.Validate.cs` (76) NewProjectValidator - The checks behind the "New project" page.
- `Startup.Window.cs` (2816) StartupWindow : IStartupOperations, ISingleton<StartupWindow> - The window shown before the editor: start a new project or continue a recent one.
