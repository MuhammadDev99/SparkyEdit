# Features/Windows (generated file list)

## Features/Windows/ExportWindow/
- `Export.AudioBatch.cs` (123) ExportMode, AudioBatchExport - What the export window is set up to export.
- `Export.Blueprint.cs` (186) ExportCodec, ExportQuality, ExportSettings, ExportProgress, ExportOutcome, ExportResult, +1 more - The video codec (and with it the container) of an export.
- `Export.Job.cs` (298) ExportJob - The camera viewer's surface does the drawing, so the viewer shows the export while it runs; IsRunning keeps the viewer's own ticks and the playback away.
- `Export.Window.cs` (754) ExportWindow : ISingleton<ExportWindow> - The export window: renders the active timeline (or the part between an In and an Out point) to a video file.

## Features/Windows/SettingsWindow/
- `Settings.Blueprint.cs` (237) ClipAudioWaveformLookPrefrence, ClipVideoFilmstripLookPrefrence, AssetPanelViewPrefrence, AssetPanelSortPrefrence, AssetPanelFilterPrefrence, StartupSort, +6 more - How a stereo audio clip draws its waveform on the timeline.
- `Settings.Cache.cs` (49) CacheLocation - Changes where the media cache lives.
- `Settings.Store.cs` (141) SettingsMapping, SettingsStore : ISettingsOperations, ISingleton<SettingsStore> - How the settings turn into what the timeline draws (the one place that knows the mapping).
- `Settings.Window.cs` (857) SettingsWindow : ISettingsWindowOperations, ISingleton<SettingsWindow> - The settings window. Non-modal, no OK / Cancel: every control writes straight to SettingsStore and the timeline behind the window updates at once.

## Features/Windows/ShortcutsWindow/
- `Shortcuts.Defaults.cs` (185) ShortcutDefaults - The factory keys of every panel, with the name and group each action has in the shortcuts window.
- `Shortcuts.Icons.cs` (141) ShortcutButtonTone, ShortcutIcons - How a button of the shortcuts window is coloured.
- `Shortcuts.Registry.cs` (579) ShortcutInfo, ShortcutDef : struct, Enum, ShortcutKeys, ShortcutReserved, IShortcutScope, ShortcutScope : IShortcutScope, +2 more - One action a shortcut can trigger, as the shortcuts window lists it.
- `Shortcuts.Window.cs` (691) ShortcutsWindow : ISingleton<ShortcutsWindow>, ShortcutsView - The keyboard shortcuts window.

## Features/Windows/SketchfabWindow/
- `Sketchfab.Blueprint.cs` (205) SketchfabSort, SketchfabModel, SketchfabSearchOptions, SketchfabPage, SketchfabArchive, SketchfabSidecar, +5 more - How the Sketchfab search orders its results.
- `Sketchfab.Client.cs` (327) SketchfabClient : ISingleton<SketchfabClient> - The part of the Sketchfab Data API v3 (https://docs.sketchfab.com/data-api/v3) the editor uses: GET /v3/search?type=models public, no token needed GET /v3/models/{uid} public, license and author GET /v3/models/{uid}/down
- `Sketchfab.Downloads.cs` (195) DownloadState, DownloadJob, SketchfabDownloads : ISingleton<SketchfabDownloads>
- `Sketchfab.Icons.cs` (170) SketchfabIcons - Stroke icons for the Sketchfab window, drawn on the same 24x24 grid as the asset panel's AssetIcons so they can be shown through IconView .
- `Sketchfab.Layout.cs` (99) SketchfabViewStyle, FillWrapPanel : Panel - How the models are shown, in both the Browse and the Downloaded page.
- `Sketchfab.View.cs` (1261) SketchfabView : UserControl - What is inside the Sketchfab window.
- `Sketchfab.Window.cs` (88) SketchfabWindow : ISingleton<SketchfabWindow> - The Sketchfab window: search models on sketchfab.com, download them into the downloads folder (a setting, see Root) and add them to the asset panel.

## Features/Windows/StartupWindow/
- `Startup.AiModels.cs` (1330) StartupAiModelsPage : DockPanel, IDisposable - AI Models management page shared by StartupWindow and the floating in-editor AiModelsWindow .
- `Startup.Blueprint.cs` (419) StartupPage, StartupAction, NewProjectOptions, StartupChoice, IStartupOperations, RecentProject, +7 more - ========================================================================================== STARTUP WINDOW BLUEPRINT (Features/StartupWindow/Startup.Blueprint.cs) The first thing the user sees: a small window to START a p
- `Startup.Delete.cs` (234) SizeText, ProjectDeleter, CacheMaintenance - Short, human text for sizes (shared by the startup window and the settings window).
- `Startup.Edit.cs` (173) ProjectSettings, ProjectEditor - What the Edit page can change about a project that is not open.
- `Startup.Icons.cs` (387) StartupIcons, Spinner : Control - Stroke icons for the startup and settings windows, on the same 24x24 grid as the timeline's and the asset panel's icons so they are shown through IconView.
- `Startup.Launcher.cs` (167) AppLauncher - Decides how the app starts: straight into the editor (command-line project, or the startup window switched off) or through the StartupWindow, then swaps the editor in.
- `Startup.Recent.cs` (296) RecentProjectsStore : IRecentProjectsOperations, ISingleton<RecentProjectsStore> - The recent projects list, saved as JSON in %AppData%/SparkyEdit/recent.json (next to settings.json, same way of writing: debounced, temp file + move, flushed on exit).
- `Startup.Scanner.cs` (64) ProjectScanner : IProjectScanner - Finds the projects in the projects folder: <root>/<Name>/<Name>.sparky , one level deep (the folder-per-project convention of SparkyPaths).
- `Startup.Validate.cs` (76) NewProjectValidator - The checks behind the "New project" page.
- `Startup.Window.cs` (2807) StartupWindow : IStartupOperations, ISingleton<StartupWindow> - The window shown before the editor: start a new project or continue a recent one.
