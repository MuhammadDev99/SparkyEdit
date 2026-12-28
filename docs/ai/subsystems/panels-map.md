# Which panel owns what

Main window (`MainWindow.cs`): a dock workspace (`DockWorkspaceManager`) under the `TopBar`. Viewer and Timeline are always there; every other panel, including each tool panel (`ToolPanels`, group `DockPresets.ToolsGroup`) and the Scene Viewer, is toggled from the top bar and any number can be open. Windows: Settings, Shortcuts (Ctrl+Shift+K) and Sketchfab toggle too; Export is modal; Startup and Logger (Ctrl+Shift+L) are separate.

| Panel (`Features/Panels/...`) | Purpose |
|---|---|
| `TimelinePanel` | model, edits, undo, timeline UI |
| `AssetPanel` | asset pool (`Core`), media import, text / model / particle assets, asset cards |
| `WebImagesPanel` | Bing, DuckDuckGo & GIPHY GIF search tabs, transparent PNG/type filter, drag onto timeline |
| `ViewerPanel` | camera viewer (`CameraViewerWindow.*`), `VideoSurface`, gizmos, mask and track tools |
| `SceneViewerPanel` | 3D scene viewer window |
| `EffectsPanel` / `EffectControlsPanel` | effect library; per clip parameters and keyframe lanes |
| `TransitionsPanel` / `TransitionControlsPanel` | transition library; settings |
| `TextEffectsPanel`, `FontsPanel` | text presets; Google Fonts install |
| `MaterialsPanel` | PBR material inspector for `MaterialAsset`s (base color, metallic/roughness/normal/AO/emissive/opacity texture maps) |
| `ParticlePanel` | particle presets |
| `CustomElementsPanel` | ready-made animated elements (`balloon-pop`, `code-card`, `time-counter`, `procedural-tree`, `fireworks`): custom clips found in the `CustomElements/` folder, added through the asset import |
| `ScriptPanel` | `Sparky` API, editor, in-app assistant (`Ai/`) |
| `RotoPanel`, `TrackPanel`, `DepthPanel`, `SlowMoPanel` | roto, tracking cards, depth, AI RIFE slow-mo |
| `TranscribePanel`, `TtsPanel`, `ImageGenPanel`, `RecordPanel`, `SilencePanel`, `VocalIsolatorPanel` | captions, speech, image gen, mic recording, silence cutting, vocal/noise splitting |
| `ExportQueue` (`Features/Windows/ExportWindow/Export.Queue.cs`) | background export queue (`ExportQueuePanelControl`) |
| `AiModels` | one-resident-model manager |
Shared UI and services: `Features/Shared` (Docking [`DockWorkspaceManager`, `DockHost`], Interchange [`OtioInterchange`], InputDispatcher, ContextMenu, Notification, SaveService, CacheService, ThemeService, Platform [`LinuxX11`, `VeldridSurfaceTarget`], GpuService [`GpuCatalog`], AiInstaller [`AiInstallService`, `AiHfAuth`], cursors). Per file detail: `generated/files/Features_Panels_<Name>.md`.
