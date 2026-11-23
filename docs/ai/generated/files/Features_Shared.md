# Features/Shared (generated file list)

## Features/Shared/ContextMenu/
- `ContextMenu.Blueprint.cs` (55) ContextMenuOption, MenuIcon, IContextMenuOperations
- `ContextMenu.Input.cs` (60) ContextMenuInput : IInputListener, ISingleton<ContextMenuInput>
- `ContextMenu.Portal.cs` (84) ContextMenuPortal : IContextMenuOperations, ISingleton<ContextMenuPortal>
- `ContextMenu.View.cs` (310) ContextMenuView : Canvas, MenuIconView : Control - Input needs no extra wiring: InputDispatcher hooks every TopLevel (a popup root is one), so presses on the items reach ContextMenuInput with the items' Tag-ed option in the hit-test snapshot, exactly as before.

## Features/Shared/Helpers/
- `ColumnSplitter.cs` (79) ColumnSplitter : Border - The draggable bar between the left panel column and the viewer.
- `HitTestHelper.cs` (32) HitTestHelper
- `IdGenerator.cs` (25) IdGenerator
- `Theme.cs` (43) ThemeExtension : MarkupExtension
- `VectorIcons.cs` (87) VectorIcons - Small icons drawn with strokes (no font glyphs), shared by the icon buttons and the context menu.

## Features/Shared/Helpers/UICustomPrimitives/
- `ModeButton.cs` (83) ModeButton : Border - One pill of a mode switch such as the Visual / Text / Audio row at the top of the Transitions and Effects panels: an icon and a name, lit (accent border, brighter text) while its mode is showing.
- `PanelSearch.cs` (240) PanelSearch, SearchToggle : Border, LibraryToggle : Border, SearchBar : Border - The search of the Transitions and Effects panels.
- `SparkyToggle.cs` (278) ToggleState, SparkyToggle : Control - The three positions of a SparkyToggle.

## Features/Shared/Managers/
- `FocusIndicator.cs` (59) FocusIndicator : Control - A very subtle sign of which panel owns the keyboard (FocusedPanel): a thin line in the theme's primary colour along the top edge of that panel.
- `InputDispatcher.cs` (639) InputDispatcher
- `PanelShortcuts.cs` (45) IPanelShortcutHandler, PanelShortcuts - A panel that owns its own keyboard shortcuts.
- `SparkyContext.cs` (79) AppPanel, ClipboardKind, SparkyContext - Application areas that can own keyboard focus / shortcuts.

## Features/Shared/Notification/
- `Notification.Blueprint.cs` (29) NotificationType, Notification, INotificationOperations, NotificationCloseTag
- `Notification.Input.cs` (25) NotificationInput : IInputListener, ISingleton<NotificationInput>
- `Notification.Portal.cs` (99) NotificationPortal : INotificationOperations, ISingleton<NotificationPortal>
- `Notification.View.cs` (481) NotificationView : Canvas - The toasts live in a Popup, i.e.
- `NotificationViewBlueprint.axaml` (15)
- `NotificationViewBlueprint.axaml.cs` (11) NotificationViewBlueprint : UserControl

## Features/Shared/Services/AiInstaller/
- `AiInstaller.Blueprint.cs` (115) AiPackageId, AiComputeProfile, AiHardwareStatus, AiPackageState, AiCompatLevel, AiHardwareInfo, +5 more - Stable package IDs matching SparkyEdit's 6 optional local AI workers.
- `AiInstaller.Catalog.cs` (295) AiPackageCatalog - Pinned, self-contained package specifications for SparkyEdit's 6 optional local AI workers.
- `AiInstaller.Hardware.cs` (198) AiHardwareProbe - Detects local NVIDIA GPU capabilities, driver version, and VC++ runtime presence in pure C#, and maps each AiPackageSpec to a PyTorch wheel index and compatibility badge.
- `AiInstaller.Service.cs` (1649) AiInstallService : ISingleton<AiInstallService> - Manages SparkyEdit's isolated local AI tool installations under AiModelsRoot.
- `AiInstaller.Tray.cs` (467) AiCloseDownloadChoice, AiDownloadCloseDialog, AiDownloadCancelDialog, AiDownloadTrayController
- `ai_fetch_weights.py` (305) _NullStream, emit, _ProgressTracker, make_hf_tqdm_class, download_http_file, fetch_targets - Weight downloader (resumable HF + HTTP) and post-install smoke tester for SparkyEdit AI packages.

## Features/Shared/Services/CacheService/
- `Cache.Audio.cs` (119) CacheJob - Conformed WAV (48 kHz stereo s16) and waveform peaks, one pair per audio track.
- `Cache.Config.cs` (140) CacheConfig - Where the media cache lives: "CacheRoot" in %LOCALAPPDATA%/SparkyEdit/config.json, otherwise %LOCALAPPDATA%/SparkyEdit/.SparkyEditCache.
- `Cache.Events.cs` (70) CacheEventType, CacheEvent, CacheOptions, CacheJobException : System.Exception - What the cache generator reports while it works (one stream of these per RunAsync call).
- `Cache.Ffmpeg.cs` (364) FfmpegTools - Runs the ffmpeg / ffprobe executables.
- `Cache.Files.cs` (269) CacheFiles - File helpers of the cache.
- `Cache.Filmstrip.cs` (191) CacheJob - Filmstrip sheets (optional) and posters (optional).
- `Cache.Generator.cs` (249) CacheGenerator - Makes the media cache (video proxies, conformed audio, waveform peaks, image proxies, filmstrips, posters, metadata) in-process.
- `Cache.Hash.cs` (155) CacheHash - The two ids a cached file has.
- `Cache.Job.cs` (245) CacheTarget, CacheJob - One file as the generator knows it.
- `Cache.Metadata.cs` (139) CacheArtifacts, CacheMetadata - Everything made for one media file.
- `Cache.Peaks.cs` (216) CachePeaks - Waveform peak files (read by the editor's WaveformCache).
- `Cache.Probe.cs` (162) CacheProbe - Reads what the editor needs out of ffprobe's JSON: duration, rotation, display size, filmstrip tile size.
- `Cache.Service.cs` (70) CacheService - Questions about the shared media cache that the UI asks before it offers something (see CacheMaintenance for measuring and emptying it).
- `Cache.Video.cs` (223) CacheJob - Video proxy (HEVC NVENC, falling back to x264) and image proxy.

## Features/Shared/Services/CursorService/
- `Cursor.cs` (43) Cursor : Avalonia.Input.Cursor
- `CursorPath.cs` (242) CursorPath - Subpaths are filled with the even-odd rule, so a subpath inside another one cuts a hole (see Circle used twice for a ring).
- `CursorRenderer.cs` (262) CursorRenderer - Software rasterizer (no GPU / drawing context needed): every layer is filled with the even-odd rule on a 4x supersampled grid for smooth edges, an outline is grown around all layers, and everything is composited into a p
- `CursorService.cs` (123) CursorService : ISingleton<CursorService> - Panel-specific cursors (e.g.
- `CursorShape.cs` (34) CursorLayer, CursorShape - One filled part of a cursor.
- `StandardCursors.cs` (38) StandardCursors - General purpose cursors that any panel can use with CursorService.
- `WindowsCursors.cs` (129) WindowsCursors - Real Windows cursor handles (HCURSOR) for our cursors.

## Features/Shared/Services/SaveService/
- `Save.AutoSave.cs` (111) AutoSaveLimits, AutoSaver - The range of the auto save interval (the settings slider).
- `Save.Blueprint.cs` (940) SparkyFormat, SparkyFile, AssetFolderDto, RotoAssetDto, TrackAssetDto, ProjectDto, +38 more - ========================================================================================== SAVE SERVICE BLUEPRINT (Features/SaveService/Save.Blueprint.cs) Saves and loads a PROJECT as a single ".sparky" file.
- `Save.CachePaths.cs` (106) SaveCachePaths - Copies of asset metadata with their CACHE paths rewritten (proxies, thumbnails, filmstrip sheets).
- `Save.Dialogs.cs` (299) SaveChoice, SparkyDialogs - What the user chose in the "unsaved changes" prompt.
- `Save.Io.cs` (339) SparkyIo - Reading and writing the file.
- `Save.Library.cs` (453) LibraryIds, LibraryImport, SparkyMapper - Where new ids come from when assets / timelines are copied (the library has counters of its own, a project uses the live generators).
- `Save.Mapper.cs` (1574) SparkyMapper, LinkedWrite - Live model <-> DTOs: the only place that knows both sides.
- `Save.Paths.cs` (308) SparkyPaths - See "DEFAULT LOCATION" and "CACHE PATHS" in Save.Blueprint.cs.
- `Save.Service.cs` (571) SaveService : ISaveOperations, ISingleton<SaveService> - Saves and loads a project (.sparky).
- `Save.Thumbnail.cs` (134) ProjectThumbnail - The picture the startup window shows for a project: the frame under the playhead at the moment of the last save, stored as Name.sparky.thumb.png next to the project file (same idea as the .bak / .autosave sidecars; see S
- `Save.Validate.cs` (45) SparkyValidator - Structural checks on a parsed file, run BEFORE anything is built so a hostile or runaway file cannot allocate a huge object graph.

## Features/Shared/Services/ThemeService/
- `Theme.Service.cs` (64) ThemeService - Applies Theme (light / dark) to the whole app, at startup and live when the setting changes.

## Features/Shared/Views/
- `TopBar.cs` (253) TopBar : Border - The strip above the whole top area: one icon per panel of the left cell (grouped: media \| effects \| text and audio \| tools), then the windows (Export, Sketchfab, Scene, Settings) on the right.
