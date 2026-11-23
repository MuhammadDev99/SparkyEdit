# Project file, settings, caches, export

**Where:** `Features/Shared/Services/SaveService/`, `Features/Windows/{SettingsWindow,ExportWindow,StartupWindow}`, `Features/Shared/Services/CacheService/`.
- `Save.Blueprint.cs` (932 lines): DTOs (`SparkyFile`, `ProjectDto`, `AssetDto`, ...) + the 7 rules (see INVARIANTS). `Save.Service.cs` (`SaveService`), `Save.Mapper.cs` / `Save.Library.cs` (`SparkyMapper`: the only place that knows live model and DTOs), `Save.AutoSave.cs` (`AutoSaver`).
- Settings: `Settings.Blueprint.cs`, `Settings.Store.cs` (`SettingsStore`, atomic write, `SaveAsync`).
- Light / dark theme (`AppSettings.Theme`, enum `AppThemeMode`, saved by name: never rename a member). `ThemeService` (`Features/Shared/Services/ThemeService/`) applies it at startup and live:
  - `ThemeColors.Apply(light)` (`Theme.cs`) rewrites the colours of the SAME ramp brushes in place, so every control repaints by itself. Never copy a `ThemeColors.X[n].Color` into a long-lived field: use the brush, or listen to `ThemeColors.Changed` (as the startup preview gradient does).
  - Index roles stay the same in both themes: `Neutral[0..3]` surfaces, `[13..15]` primary text. Text ON a bright accent fill is `ThemeColors.OnAccent` (dark in both themes) or `OnStrong` (white), never `Neutral[0]` / `Neutral[15]`.
  - A window that pins its own variant must use `ThemeService.CurrentVariant`, not `ThemeVariant.Dark` (`ThemeService` also re-applies it to every open window).
  - The GPU canvases cannot use brushes: the timeline takes its lane / ruler colours from `TimelinePalette` (and `TrackLane.frag` item 33 reads the light-theme flag from `HeaderColor.a`), the keyframe lanes from `ThemeColors` plus a few `IsLight` tints in `KeyframeSceneBuilder`. Both redraw on `ThemeColors.Changed`.
  - Deliberately NOT themed: clip / label colours, thumbnails and their label scrims, the viewer HUDs (they sit on the video). Tests: `StartupTests.ThemeTests`.
- Export: `Export.Blueprint.cs` (settings, codecs), `Export.Job.cs` (`ExportJob`); audio from `AudioMixdown`.
- Caches: `CacheJob` (audio / filmstrip / video proxies), hashing in `Cache.Hash.cs`, paths in `Cache.Files.cs`.
- Startup: `Startup.Blueprint.cs`, `Startup.Launcher.cs` (`AppLauncher`), recent projects.

**Adding saved state:** add the field to the model, to the history snapshot if it is edit state, to the DTO, and to `SparkyMapper` both ways, with a default so old files load. Never rename enum members or ids. Enum values are written as names.
**Do not save:** selection, hover, tool, snapping, undo history.
