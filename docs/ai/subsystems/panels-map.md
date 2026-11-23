# Which panel owns what

Main window (`MainWindow.cs`): left tab host `LeftPanelHost`, viewer on the right, timeline below. Floating windows: Scene Viewer, Export, Settings, Shortcuts, Sketchfab, Startup, Logger (Ctrl+Shift+L), Shortcuts (Ctrl+Shift+K).

| Panel (`Features/Panels/...`) | Purpose |
|---|---|
| `TimelinePanel` | model, edits, undo, timeline UI |
| `AssetPanel` | asset pool (`Core`), media import, text / model / particle assets, asset cards |
| `ViewerPanel` | camera viewer (`CameraViewerWindow.*`), `VideoSurface`, gizmos, mask and track tools |
| `SceneViewerPanel` | 3D scene viewer window |
| `EffectsPanel` / `EffectControlsPanel` | effect library; per clip parameters and keyframe lanes |
| `TransitionsPanel` / `TransitionControlsPanel` | transition library; settings |
| `TextEffectsPanel`, `FontsPanel` | text presets; Google Fonts install |
| `ParticlePanel` | particle presets |
| `ScriptPanel` | `Sparky` API, editor, in-app assistant (`Ai/`) |
| `RotoPanel`, `TrackPanel`, `DepthPanel` | roto, tracking cards, depth |
| `TranscribePanel`, `TtsPanel`, `ImageGenPanel`, `RecordPanel`, `SilencePanel`, `VocalIsolatorPanel` | captions, speech, image gen, mic recording, silence cutting, vocal/noise splitting |
| `AiModels` | one-resident-model manager |
Shared UI and services: `Features/Shared` (InputDispatcher, ContextMenu, Notification, SaveService, CacheService, cursors). Per file detail: `generated/files/Features_Panels_<Name>.md`.
