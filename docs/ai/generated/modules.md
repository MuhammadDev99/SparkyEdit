# Modules (generated)

One row per module. `lines` counts code files only (C#, C++, Python, HLSL, AXAML, GLSL). Per-file detail: `files/<module>.md`.

| module | files | lines | languages | namespaces | biggest types (lines) |
|---|---|---|---|---|---|
| `(root)` | 11 | 1939 | C# 7, Python 3, AXAML 1 | `SparkyEdit`, `SparkyEdit.Themes` | MainWindow (422), ThemeColors (193), ColorRamp (115), Program (96), AppIcon (61) |
| `Blueprint` | 4 | 222 | C# 4 | `SparkyEdit`, `SparkyEdit.Limits` | ShortcutAction (76), Media (65), IInputListener (13), Modifiers (9), MouseButton (7) |
| `Dev` | 5 | 488 | C++ 2, C# 2, Python 1 | `SparkyEdit.Dev`, `SparkyEdit` | ViewDebug (56), TimelineCoreTest (3) |
| `Dev/Logger` | 6 | 1643 | C# 6 | `SparkyEdit`, `SparkyEdit.Features` | LoggerWindowView (516), PaperDebug (359), SelectLog (298), DragDiag (107), LogStore (98) |
| `Dev/Perf` | 5 | 2389 | C# 5 | `SparkyEdit.Dev.Perf` | PerfReport (599), RecordingSession (556), PerfTrace (460), PerfRecorder (213), PerfIndicator (109) |
| `Dev/Reference` | 4 | 794 | Python 4 |  |  |
| `Dev/SelfTests` | 13 | 3658 | C# 13 | `SparkyEdit.Dev.SelfTests` | SceneSelfTest (1329), TextureSelfTest (345), TransitionSfxSelfTest (261), BeatSelfTest (255), MotionRecipesSelfTest (219) |
| `Effects` | 163 | 2798 | effect 90, HLSL 73 |  |  |
| `Features/Mcp` | 34 | 15680 | C# 34 | `SparkyEdit.Mcp`, `SparkyEdit.Mcp.Creator` | ModelBuilder x3 files (2098), McpCreate (1303), ImageBuilder (1137), McpAudio (1028), McpTools (708) |
| `Features/Panels/AiModels` | 3 | 765 | C# 3 | `SparkyEdit.AiModels` | AiModelBar (442), AiModelManager (171), AiModelsWindow (62), IAiModel (26), AiModelState (7) |
| `Features/Panels/AssetPanel` | 52 | 14746 | C# 51, AXAML 1 | `SparkyEdit.AssetPanel`, `SparkyEdit` | AssetPanelControl x4 files (4160), Core (922), AssetCard (906), ModelSizeWindow (546), ParticleStyling (495) |
| `Features/Panels/DepthPanel` | 6 | 3770 | C# 5, Python 1 | `SparkyEdit.DepthPanel` | DepthPanelControl (1000), DepthRanges (494), DepthStore (402), DepthPro2Client (191), DepthView (150) |
| `Features/Panels/EffectControlsPanel` | 30 | 10198 | C# 24, GLSL 6 | `SparkyEdit.EffectControlsPanel` | KeyframeLaneCanvas x3 files (1868), EffectControlsPanelControl (1197), ParamRowView (688), KeyframeSceneBuilder (618), ColorPickerWindow (467) |
| `Features/Panels/EffectsPanel` | 12 | 5562 | C# 12 | `SparkyEdit.EffectsPanel` | EffectsPanelControl (1800), EffectLibrary (735), EffectImageSets (648), EffectPreviewRenderer (504), ShaderEffectDefinition (395) |
| `Features/Panels/FontsPanel` | 5 | 1105 | C# 5 | `SparkyEdit.Features`, `SparkyEdit.FontsPanel` | FontsPanelControl (485), FontsClient (215), FontsInstaller (158), FontsDownloads (117), FontJob (24) |
| `Features/Panels/ImageGenPanel` | 3 | 643 | C# 2, Python 1 | `SparkyEdit.ImageGenPanel` | ImageGenPanelControl (350), Krea2Client (57), ImageGenResponse (26), ImageGenRequest (20) |
| `Features/Panels/ParticlePanel` | 4 | 1127 | C# 4 | `SparkyEdit.ParticlePanel` | ParticleLibraryView (696), ParticlePanelControl (158), ParticlePreviewRenderer (120), ParticleDrag (55) |
| `Features/Panels/RecordPanel` | 6 | 2355 | C# 6 | `SparkyEdit.RecordPanel` | RecordPanelControl (714), MicRecorder (382), WaveformView (354), WaveformData (195), ActionButton (175) |
| `Features/Panels/RotoPanel` | 11 | 5874 | C# 10, Python 1 | `SparkyEdit.RotoPanel` | RotoSession (1267), RotoSegmenter (929), RotoPanelControl (852), SamMtClient (602), RotoFlow (323) |
| `Features/Panels/SceneViewerPanel` | 24 | 11619 | C# 24 | `SparkyEdit.SceneViewerPanel` | SceneViewerPanelControl x16 files (8807), SceneHud (430), SceneMath (414), SceneSettingsWindow (383), MeshBvh (280) |
| `Features/Panels/ScriptPanel` | 30 | 5564 | C# 30 | `SparkyEdit.ScriptPanel.Api`, `SparkyEdit.ScriptPanel` | EffectHandle x3 files (561), ClipHandle (530), ScriptGuide (431), TimelineApi (384), ScriptPanelControl (356) |
| `Features/Panels/SilencePanel` | 3 | 1266 | C# 3 | `SparkyEdit.SilencePanel` | SilencePanelControl (835), SilencePreview (210), SilenceDetector (148), SilenceSettings (1), SilenceCut (1) |
| `Features/Panels/TextEffectsPanel` | 4 | 1596 | C# 4 | `SparkyEdit.TextEffectsPanel` | TextEffectsPanelControl (915), TextEffectLibrary (328), MotionTrack (140), TextEffectPreset (67), TextEffectDrag (26) |
| `Features/Panels/TimelinePanel` | 150 | 42457 | C# 146, GLSL 2, AXAML 2 | `SparkyEdit.TimelinePanel.Features`, `SparkyEdit.TimelinePanel.Core`, `SparkyEdit.TimelinePanel` | ClipOperations x16 files (5733), TimelineSceneBuilder (1570), TimelinePanelControl x2 files (1541), TimelineInput (1279), ClipEffects (998) |
| `Features/Panels/TrackPanel` | 5 | 1610 | C# 5 | `SparkyEdit.TrackPanel` | TrackPanelControl (562), TrackFootage (306), TrackThumb (223), TrackCard (204), TrackMarkerCommands (133) |
| `Features/Panels/TranscribePanel` | 6 | 4025 | C# 5, Python 1 | `SparkyEdit.TranscribePanel` | TranscribePanelControl (1591), TranscriptStore (1291), CaptionEditorControl (467), StoredTranscript (107), TranscribeRanges (70) |
| `Features/Panels/TransitionControlsPanel` | 5 | 1699 | C# 5 | `SparkyEdit.TransitionControlsPanel` | TransitionControlsPanelControl (1141), TransitionSliderField (172), TransitionModelBuilder (128), TransitionSettingsMath (79), TransitionLivePreview (24) |
| `Features/Panels/TransitionsPanel` | 7 | 2714 | C# 7 | `SparkyEdit.TransitionsPanel` | TransitionsPanelControl (1118), TransitionLibrary (512), TransitionPreviewRenderer (401), TransitionSfx (152), TransitionLimitBar (133) |
| `Features/Panels/TtsPanel` | 3 | 1606 | C# 2, Python 1 | `SparkyEdit.TtsPanel` | TtsPanelControl (728), PythonJsonWorker (363), AiPanelUi (108), IndexTtsClient (94), TtsRequest (32) |
| `Features/Panels/ViewerPanel` | 26 | 14738 | C# 26 | `SparkyEdit.ViewerPanel` | CameraViewerWindow x8 files (6600), TrackTool (1588), ViewerGizmo (1335), VideoSurface (1136), MaskTool (601) |
| `Features/Panels/VocalIsolatorPanel` | 4 | 1779 | C# 3, Python 1 | `SparkyEdit.VocalIsolatorPanel` | VocalIsolatorPanelControl (1037), VocalIsolatorStore (276), VocalIsolatorClient (99), VocalIsolatorMeta (47), VocalIsolatorResponse (26) |
| `Features/Paths` | 9 | 2993 | C# 9 | `SparkyEdit.Paths` | PathOverlay (796), PathPose (573), PathBaker (369), PathOverlay3D (288), PathEditor (277) |
| `Features/Shared` | 62 | 14567 | C# 60, AXAML 1, Python 1 | `SparkyEdit.Features`, `SparkyEdit`, `SparkyEdit.Features.Cursors` | SparkyMapper x2 files (1953), AiInstallService (1626), CacheJob x4 files (711), InputDispatcher (627), SaveService (551) |
| `Features/Tracking` | 16 | 4488 | C# 16 | `SparkyEdit.Tracking` | TrackingSession (1474), PointTrackJob (395), TrackOffset (311), TrackBaker (243), PointTrackRequest (186) |
| `Features/Windows` | 29 | 12539 | C# 29 | `SparkyEdit.Features` | StartupWindow (2780), StartupAiModelsPage (1308), SketchfabView (1232), SettingsWindow (838), ExportWindow (726) |
| `Native/AudioRT` | 7 | 2740 | C++ 6, CUDA 1 |  |  |
| `Native/SceneRenderer` | 78 | 28856 | C++ 76, HLSL 2 |  |  |
| `Native/VideoDecoder` | 4 | 2232 | C++ 4 |  |  |
| `Particles` | 28 | 0 | particle 28 |  |  |
| `PlaybackPipeline/AudioOutput` | 18 | 7099 | C# 18 | `SparkyEdit.PlaybackPipeline.AudioOutput` | SpatialLive (977), TransitionSfxSynth (966), AudioPlanBuilder (523), AudioEngine (465), SpatialAudioService (352) |
| `PlaybackPipeline/FrameScheduling` | 7 | 2548 | C# 7 | `SparkyEdit.PlaybackPipeline.FrameScheduling` | LayerDecoder (633), PlaybackEngine (565), TimelinePrewarmer (302), ClipResolver (292), DepthMeshSource (150) |
| `PlaybackPipeline/GpuRendering` | 12 | 6586 | C# 12 | `SparkyEdit.PlaybackPipeline.GpuRendering` | DiligentRenderer x8 files (5949), RenderThread (173), RenderBackend (163), IPreviewRenderer (36), OverlayQuad (15) |
| `PlaybackPipeline/Physics` | 3 | 1528 | C# 3 | `SparkyEdit.PlaybackPipeline.Physics` | PhysicsOffset (434), PhysicsSimulation (398), Mesh (159), Mx (144), BodyContacts (141) |
| `PlaybackPipeline/SceneComposition` | 44 | 14886 | C# 44 | `SparkyEdit.PlaybackPipeline.SceneComposition`, `SparkyEdit.SceneTransitions` | TextRasterizer x2 files (2038), SceneBuilder (1419), GltfLoader (1345), ParticleRenderer (708), ContentMotionCache (530) |
| `PlaybackPipeline/VideoAndImageDecoding` | 6 | 2086 | C# 6 | `SparkyEdit.PlaybackPipeline.VideoAndImageDecoding` | ImageTextureService (630), VideoDecoderService (464), GpuVideoDecoder (251), ProjectTextureCache (178), PrimitiveTextureCache (167) |
| `Transitions` | 58 | 1138 | transition 31, HLSL 22, C# 5 |  |  |
| `tests` | 17 | 1597 | Python 16, C++ 1 |  |  |
| `tools` | 7 | 2324 | Python 7 |  |  |
