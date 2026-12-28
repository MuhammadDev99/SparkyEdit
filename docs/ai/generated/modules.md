# Modules (generated)

One row per module. `lines` counts code files only (C#, C++, Python, HLSL, AXAML, GLSL). Per-file detail: `files/<module>.md`.

| module | files | lines | languages | namespaces | biggest types (lines) |
|---|---|---|---|---|---|
| `(root)` | 11 | 2491 | C# 7, Python 3, AXAML 1 | `SparkyEdit`, `SparkyEdit.Themes` | MainWindow (519), Program (229), ThemeColors (193), ColorRamp (115), App (67) |
| `Blueprint` | 4 | 225 | C# 4 | `SparkyEdit`, `SparkyEdit.Limits` | ShortcutAction (79), Media (65), IInputListener (13), Modifiers (9), MouseButton (7) |
| `CustomElements` | 8 | 1663 | C++ 7, Python 1 |  |  |
| `Dev` | 6 | 642 | C# 3, C++ 2, Python 1 | `SparkyEdit.Dev`, `SparkyEdit` | CustomClipValidator (139), ViewDebug (56), TimelineCoreTest (3) |
| `Dev/DevPanel` | 7 | 2136 | C# 7 | `SparkyEdit.Dev` | DevBenchmark (351), ScrubTest (337), DevRecorder (322), DevPanelWindow (202), DevChart (189) |
| `Dev/Logger` | 6 | 1691 | C# 6 | `SparkyEdit`, `SparkyEdit.Features` | LoggerWindowView (516), PaperDebug (359), SelectLog (298), LogStore (115), DragDiag (107) |
| `Dev/Perf` | 6 | 2849 | C# 6 | `SparkyEdit.Dev.Perf` | PerfReport (685), RecordingSession (617), PerfTrace (460), PerfRecorder (228), PerfGpuSampler (157) |
| `Dev/Promo` | 34 | 14273 | Python 34 |  |  |
| `Dev/Reference` | 4 | 794 | Python 4 |  |  |
| `Dev/SelfTests` | 34 | 10149 | C# 34 | `SparkyEdit.Dev.SelfTests` | SceneSelfTest (1497), SharedTransformSelfTest (783), TimelineFuzzSelfTest (644), LinkSelfTest (542), SpeedRampSelfTest (492) |
| `Effects` | 724 | 14238 | effect 373, HLSL 351 |  |  |
| `Features/Mcp` | 46 | 20879 | C# 46 | `SparkyEdit.Mcp`, `SparkyEdit.Mcp.Creator`, `SparkyEdit.Mcp.Simple` | ModelBuilder x3 files (2098), McpCreate (1304), McpAudio (1165), ImageBuilder (1137), McpSpeechEdit (970) |
| `Features/Panels/AiModels` | 3 | 765 | C# 3 | `SparkyEdit.AiModels` | AiModelBar (442), AiModelManager (171), AiModelsWindow (62), IAiModel (26), AiModelState (7) |
| `Features/Panels/AssetPanel` | 62 | 17104 | C# 61, AXAML 1 | `SparkyEdit.AssetPanel`, `SparkyEdit` | AssetPanelControl x5 files (5168), Core (984), AssetCard (927), ModelSizeWindow (546), ParticleStyling (495) |
| `Features/Panels/CustomElementsPanel` | 4 | 848 | C# 4 | `SparkyEdit.CustomElementsPanel` | CustomElementsPanelControl (532), CustomElementRunner (123), CustomElementLibrary (69), CustomElementDrag (47) |
| `Features/Panels/DepthPanel` | 6 | 3759 | C# 5, Python 1 | `SparkyEdit.DepthPanel` | DepthPanelControl (1000), DepthRanges (495), DepthStore (402), DepthPro2Client (179), DepthView (150) |
| `Features/Panels/EffectControlsPanel` | 38 | 15218 | C# 32, GLSL 6 | `SparkyEdit.EffectControlsPanel` | KeyframeLaneCanvas x3 files (2077), EffectControlsPanelControl (1990), LinkRow (791), ParamRowView (696), KeyframeSceneBuilder (618) |
| `Features/Panels/EffectsPanel` | 16 | 6949 | C# 16 | `SparkyEdit.EffectsPanel` | EffectsPanelControl (1800), EffectLibrary (822), EffectImageSets (666), EffectPreviewRenderer (529), ShaderEffectDefinition (512) |
| `Features/Panels/FontsPanel` | 5 | 1137 | C# 5 | `SparkyEdit.Features`, `SparkyEdit.FontsPanel` | FontsPanelControl (485), FontsClient (215), FontsInstaller (188), FontsDownloads (117), FontJob (24) |
| `Features/Panels/ImageGenPanel` | 3 | 643 | C# 2, Python 1 | `SparkyEdit.ImageGenPanel` | ImageGenPanelControl (350), Krea2Client (57), ImageGenResponse (26), ImageGenRequest (20) |
| `Features/Panels/MaterialsPanel` | 1 | 834 | C# 1 | `SparkyEdit.MaterialsPanel` | MaterialsPanelControl (806) |
| `Features/Panels/ParticlePanel` | 4 | 1127 | C# 4 | `SparkyEdit.ParticlePanel` | ParticleLibraryView (696), ParticlePanelControl (158), ParticlePreviewRenderer (120), ParticleDrag (55) |
| `Features/Panels/RecordPanel` | 6 | 2527 | C# 6 | `SparkyEdit.RecordPanel` | RecordPanelControl (734), MicRecorder (478), WaveformView (354), WaveformData (195), ActionButton (175) |
| `Features/Panels/RotoPanel` | 14 | 6449 | C# 12, Python 2 | `SparkyEdit.RotoPanel` | RotoSession (1267), RotoSegmenter (929), RotoPanelControl (852), SamMtClient (602), RotoFlow (323) |
| `Features/Panels/SceneViewerPanel` | 24 | 11986 | C# 24 | `SparkyEdit.SceneViewerPanel` | SceneViewerPanelControl x16 files (9009), SceneHud (465), SceneSettingsWindow (439), SceneMath (414), MeshBvh (280) |
| `Features/Panels/ScriptPanel` | 31 | 5803 | C# 31 | `SparkyEdit.ScriptPanel.Api`, `SparkyEdit.ScriptPanel` | EffectHandle x3 files (563), ClipHandle (530), ScriptGuide (448), TimelineApi (385), ScriptPanelControl (356) |
| `Features/Panels/SilencePanel` | 5 | 2485 | C# 4, Python 1 | `SparkyEdit.SilencePanel` | SilencePanelControl (1318), SilenceDetector (461), SilencePreview (215), SileroVadClient (193), SpeechWord (1) |
| `Features/Panels/SlowMoPanel` | 5 | 1826 | C# 4, Python 1 | `SparkyEdit.SlowMoPanel` | SlowMoPanelControl (658), SlowMoStore (249), SlowMoCache (105), RifeClient (76), SlowMoSourceMeta (38) |
| `Features/Panels/TextEffectsPanel` | 4 | 1596 | C# 4 | `SparkyEdit.TextEffectsPanel` | TextEffectsPanelControl (915), TextEffectLibrary (328), MotionTrack (140), TextEffectPreset (67), TextEffectDrag (26) |
| `Features/Panels/TimelinePanel` | 163 | 49975 | C# 159, GLSL 2, AXAML 2 | `SparkyEdit.TimelinePanel.Features`, `SparkyEdit.TimelinePanel.Core`, `SparkyEdit.TimelinePanel` | ClipOperations x18 files (6354), TimelinePanelControl x2 files (1925), TimelineSceneBuilder (1620), TimelineInput (1305), EffectOperations x2 files (1187) |
| `Features/Panels/TrackPanel` | 5 | 1699 | C# 5 | `SparkyEdit.TrackPanel` | TrackPanelControl (614), TrackFootage (306), TrackThumb (223), TrackCard (204), TrackMarkerCommands (160) |
| `Features/Panels/TranscribePanel` | 8 | 4269 | C# 6, Python 2 | `SparkyEdit.TranscribePanel` | TranscribePanelControl (1591), TranscriptStore (1291), CaptionEditorControl (467), StoredTranscript (107), SpeechTranscribeClient (80) |
| `Features/Panels/TransitionControlsPanel` | 5 | 1695 | C# 5 | `SparkyEdit.TransitionControlsPanel` | TransitionControlsPanelControl (1141), TransitionSliderField (172), TransitionModelBuilder (128), TransitionSettingsMath (75), TransitionLivePreview (24) |
| `Features/Panels/TransitionsPanel` | 7 | 2719 | C# 7 | `SparkyEdit.TransitionsPanel` | TransitionsPanelControl (1117), TransitionLibrary (512), TransitionPreviewRenderer (405), TransitionSfx (152), TransitionLimitBar (133) |
| `Features/Panels/TtsPanel` | 3 | 1669 | C# 2, Python 1 | `SparkyEdit.TtsPanel` | TtsPanelControl (785), PythonJsonWorker (369), AiPanelUi (108), IndexTtsClient (94), TtsRequest (32) |
| `Features/Panels/ViewerPanel` | 28 | 16296 | C# 28 | `SparkyEdit.ViewerPanel` | CameraViewerWindow x9 files (7211), VideoSurface (1701), TrackTool (1627), ViewerGizmo (1475), MaskTool (601) |
| `Features/Panels/VocalIsolatorPanel` | 4 | 1765 | C# 3, Python 1 | `SparkyEdit.VocalIsolatorPanel` | VocalIsolatorPanelControl (1029), VocalIsolatorStore (276), VocalIsolatorClient (93), VocalIsolatorMeta (47), VocalIsolatorResponse (26) |
| `Features/Panels/WebImagesPanel` | 4 | 1790 | C# 4 | `SparkyEdit.WebImagesPanel` | WebImagesPanelControl (878), WebImagesClient (754), WebImageDrag (46), WebImageFilter (7), WebImageProvider (6) |
| `Features/Paths` | 9 | 2993 | C# 9 | `SparkyEdit.Paths` | PathOverlay (796), PathPose (573), PathBaker (369), PathOverlay3D (288), PathEditor (277) |
| `Features/Shared` | 88 | 23961 | C# 86, AXAML 1, Python 1 | `SparkyEdit.Features`, `SparkyEdit`, `SparkyEdit.Features.Cursors` | SparkyMapper x2 files (2092), AiInstallService (1796), DockHost (822), DockWorkspaceManager (809), CrashReportService (801) |
| `Features/Tracking` | 16 | 5237 | C# 16 | `SparkyEdit.Tracking` | TrackingSession (1921), TrackOffset (549), PointTrackJob (420), TrackBaker (243), TrackLinks (203) |
| `Features/Windows` | 44 | 18848 | C# 44 | `SparkyEdit.Features` | StartupWindow (2789), SettingsWindow x6 files (2446), ExportWindow x2 files (1813), StartupAiModelsPage (1368), SketchfabView (1232) |
| `Native/AudioIO` | 2 | 364 | C 1, C++ 1 |  |  |
| `Native/AudioRT` | 7 | 2740 | C++ 6, CUDA 1 |  |  |
| `Native/SceneRenderer` | 81 | 32554 | C++ 79, HLSL 2 |  |  |
| `Native/VideoDecoder` | 7 | 4665 | C++ 7 |  |  |
| `Particles` | 28 | 0 | particle 28 |  |  |
| `PlaybackPipeline/AudioOutput` | 23 | 8157 | C# 23 | `SparkyEdit.PlaybackPipeline.AudioOutput` | SpatialLive (977), TransitionSfxSynth (966), AudioPlanBuilder (570), AudioEngine (557), SpatialAudioService (352) |
| `PlaybackPipeline/FrameScheduling` | 7 | 3142 | C# 7 | `SparkyEdit.PlaybackPipeline.FrameScheduling` | LayerDecoder (850), PlaybackEngine (610), ClipResolver (462), TimelinePrewarmer (302), PreviewWorker (186) |
| `PlaybackPipeline/GpuRendering` | 12 | 7568 | C# 12 | `SparkyEdit.PlaybackPipeline.GpuRendering` | DiligentRenderer x8 files (6878), RenderBackend (203), RenderThread (173), IPreviewRenderer (36), OverlayQuad (15) |
| `PlaybackPipeline/Physics` | 3 | 1528 | C# 3 | `SparkyEdit.PlaybackPipeline.Physics` | PhysicsOffset (434), PhysicsSimulation (398), Mesh (159), Mx (144), BodyContacts (141) |
| `PlaybackPipeline/SceneComposition` | 47 | 16567 | C# 47 | `SparkyEdit.PlaybackPipeline.SceneComposition`, `SparkyEdit.SceneTransitions` | TextRasterizer x2 files (2038), SceneBuilder (1838), GltfLoader (1345), LinkResolver (847), ParticleRenderer (708) |
| `PlaybackPipeline/VideoAndImageDecoding` | 9 | 3174 | C# 9 | `SparkyEdit.PlaybackPipeline.VideoAndImageDecoding` | ImageTextureService (630), VideoDecoderService (581), GpuVideoDecoder (383), CustomClipHost (371), ProjectTextureCache (186) |
| `Showcase` | 13 | 3176 | Python 13 |  |  |
| `Transitions` | 56 | 1077 | transition 30, HLSL 21, C# 5 |  |  |
| `tests` | 17 | 1606 | Python 16, C++ 1 |  |  |
| `tools` | 17 | 4906 | Python 16, C 1 |  |  |
