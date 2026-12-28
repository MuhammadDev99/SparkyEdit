# Design contracts (generated)

The codebase states its own architecture in two places. **Read the relevant one before changing the area it covers.**

## 1. Blueprint / contract files

Interfaces, data shapes and the rules an implementation must keep. Convention: a panel's `Blueprint/` folder (or a `*.Blueprint.cs` / `*.Contract.cs` file) is the contract; `Core/` implements it, `Features/` is UI and input on top of it. Format: `path (lines) types`.

- `Blueprint/Generic.cs` (9) EdgeZone
- `Blueprint/Input.cs` (139) ShortcutAction, Modifiers, MouseButton, UIPoint, IntersectingElement, InputContext, InputPhase, IInputListener
- `Blueprint/Limits.cs` (71) Media
- `Blueprint/Singleton.cs` (6) ISingleton
- `Features/Panels/AssetPanel/Blueprint/Adjustment.cs` (16) AdjustmentAsset
- `Features/Panels/AssetPanel/Blueprint/CaptionItem.cs` (55) CaptionItemAsset
- `Features/Panels/AssetPanel/Blueprint/Core.cs` (49) ICoreOperations, AssetsResult
- `Features/Panels/AssetPanel/Blueprint/Custom.cs` (370) CustomParamSpec, CustomManifest, CustomAsset
- `Features/Panels/AssetPanel/Blueprint/CustomContract.cs` (172) ContractSeverity, ContractDiagnostic, CapabilityLevel, CustomContract, CustomCameraPose
- `Features/Panels/AssetPanel/Blueprint/CustomWorldStyling.cs` (24) CustomWorldStyling
- `Features/Panels/AssetPanel/Blueprint/DepthItem.cs` (65) DepthItemAsset
- `Features/Panels/AssetPanel/Blueprint/FilmstripInfo.cs` (20) FilmstripInfo
- `Features/Panels/AssetPanel/Blueprint/Main.cs` (333) AssetStatus, AssetType, ProcessingStage, AssetProgressUpdate, AssetsProgressUpdate, Asset, VideoAsset, AudioAsset, +9
- `Features/Panels/AssetPanel/Blueprint/Material.cs` (84) MaterialAsset, PbrMaterialPreset, PbrMaterialPresets
- `Features/Panels/AssetPanel/Blueprint/MediaMetadata.cs` (145) InputColorSpace, MediaMetadata, VideoMetadata, AudioMetadata, ImageMetadata, AudioStreamInfo, MediaType, VideoCodec, +5
- `Features/Panels/AssetPanel/Blueprint/Model.cs` (47) ModelAsset
- `Features/Panels/AssetPanel/Blueprint/ParticleStyling.cs` (515) ParticleStyling
- `Features/Panels/AssetPanel/Blueprint/RotoItem.cs` (33) RotoItemAsset
- `Features/Panels/AssetPanel/Blueprint/SharedTransform.cs` (39) SharedPivotMode, SharedTransformAsset
- `Features/Panels/AssetPanel/Blueprint/Template.cs` (11) TemplateAsset
- `Features/Panels/AssetPanel/Blueprint/Text.cs` (380) TextAlign, TextAsset
- `Features/Panels/AssetPanel/Blueprint/TextFonts.cs` (68) TextFonts
- `Features/Panels/AssetPanel/Blueprint/TextLetters.cs` (461) LetterMode, LetterOrder, LetterAnimation, LetterMotion
- `Features/Panels/AssetPanel/Blueprint/TextSpans.cs` (213) TextSpanStyle, TextSpan, TextSpans
- `Features/Panels/AssetPanel/Blueprint/TextStyling.cs` (254) TextStyling
- `Features/Panels/AssetPanel/Blueprint/TextWords.cs` (172) WordSyncMode, WordTime, WordSyncState, TextWords
- `Features/Panels/AssetPanel/Blueprint/TrackItem.cs` (39) TrackItemAsset
- `Features/Panels/AssetPanel/Blueprint/Usage.cs` (7) AssetUsageInfo
- `Features/Panels/FontsPanel/Fonts.Blueprint.cs` (26) FontEntry, FontFileInfo, FontsException, FontsLibrary
- `Features/Panels/TimelinePanel/Blueprint/Command.cs` (211) IClipCommands, ITransitionCommands, IMarkerCommands, ITrackCommands, ITimelineCommands
- `Features/Panels/TimelinePanel/Blueprint/EffectCommand.cs` (127) IEffectCommands
- `Features/Panels/TimelinePanel/Blueprint/Hover.cs` (76) ClipHover, TransitionHover, TrackHover, TimelineHover, MarkerHover, GlobalHover
- `Features/Panels/TimelinePanel/Blueprint/MarqueeSelectMode.cs` (10) MarqueeSelectMode
- `Features/Panels/TimelinePanel/Blueprint/Session.cs` (195) ISession, Session, ScrubCompanion, EffectScrubSession, ClipDragSession, ClipResizeSession, ClipSelectForwardSession, ClipSelectBackwardSession, +16
- `Features/Panels/TimelinePanel/Blueprint/State.cs` (3) 
- `Features/Panels/TimelinePanel/Blueprint/Sync.cs` (10) IUISyncable
- `Features/Panels/TimelinePanel/Blueprint/TimelineCursor.cs` (58) TimelineCursor
- `Features/Panels/TimelinePanel/Blueprint/TimelineSelectType.cs` (15) TimelineSelectType
- `Features/Panels/TimelinePanel/Blueprint/TimelineTool.cs` (16) TimelineTool
- `Features/Panels/TimelinePanel/Core/Blueprint/Clip.cs` (287) ClipType, ClipSelectType, Clip, ClipLook, SplitClip, SelectClip, SpeedClip, ClipEdge, +1
- `Features/Panels/TimelinePanel/Core/Blueprint/ClipTemplates.cs` (395) ClipTemplates
- `Features/Panels/TimelinePanel/Core/Blueprint/CornerPin.cs` (83) CornerPin
- `Features/Panels/TimelinePanel/Core/Blueprint/Cut.cs` (67) Cut, ICutOperations
- `Features/Panels/TimelinePanel/Core/Blueprint/Effects.cs` (2629) ParamKind, Components, ComponentsInfo, ParamValue, ParamDependency, ParamDef, EffectDef, EffectRegistry, +14
- `Features/Panels/TimelinePanel/Core/Blueprint/Gap.cs` (69) Gap, IGapOperations
- `Features/Panels/TimelinePanel/Core/Blueprint/History.cs` (245) HistoryLimits, ClipData, TransitionData, MarkerData, TextSpansChange, TextContentChange, SharedTransformChange, TrackData, +6
- `Features/Panels/TimelinePanel/Core/Blueprint/KeyAggregation.cs` (240) KeyAggregation
- `Features/Panels/TimelinePanel/Core/Blueprint/Main.cs` (80) Limits, LabelColor, ITimelineEditor, StateChange
- `Features/Panels/TimelinePanel/Core/Blueprint/Marker.cs` (47) Marker, SetNameMarker, IMarkerOperations
- `Features/Panels/TimelinePanel/Core/Blueprint/SpeedLink.cs` (198) SpeedLink
- `Features/Panels/TimelinePanel/Core/Blueprint/SpeedRamp.cs` (620) SpeedRamp
- `Features/Panels/TimelinePanel/Core/Blueprint/Timecode.cs` (68) Timecode
- `Features/Panels/TimelinePanel/Core/Blueprint/Timeline.cs` (211) FrameRate, ProjectResolution, ProjectAudio, Timeline, ITimelineOperations, RemoveAttributesOptions
- `Features/Panels/TimelinePanel/Core/Blueprint/Track.cs` (60) Track, ITrackOperations
- `Features/Panels/TimelinePanel/Core/Blueprint/Transition.cs` (222) TransitionType, Transition, TransitionSettings, TransitionEdge, ITransitionOperations
- `Features/Panels/TimelinePanel/Features/Clip/ClipOptionsWindow/Blueprint.cs` (32) ClipColorChange, ClipOptionsWindowResult, IClipOptionsWindowOperations
- `Features/Panels/TimelinePanel/Features/Marker/MarkerOptionsWindow/Blueprint.cs` (16) MarkerOptionsWindowResult, IMarkerOptionsWindowOperations
- `Features/Panels/TimelinePanel/Features/Timeline/Canvas/Timeline.Canvas.Contract.cs` (476) CanvasRect, EdgeZone, CanvasHitTargetType, ClipHit, TransitionHit, MarkerHit, TrackLaneHit, TimelineCanvasHit, +13
- `Features/Panels/WebImagesPanel/WebImages.Blueprint.cs` (46) WebImageProvider, WebImageFilter, WebImageResult, AnimatedGifData, WebImagePage
- `Features/Shared/ContextMenu/ContextMenu.Blueprint.cs` (61) ContextMenuOption, MenuIcon, IContextMenuOperations
- `Features/Shared/Docking/Dock.Blueprint.cs` (645) DockSplitOrientation, DockDropZone, DockPanelDescriptor, DockNode, FloatingDockDto, WorkspaceLayout, DockPlacement, DockTreeOps, +1
- `Features/Shared/Notification/Notification.Blueprint.cs` (29) NotificationType, Notification, INotificationOperations, NotificationCloseTag
- `Features/Shared/Services/AiInstaller/AiInstaller.Blueprint.cs` (118) AiPackageId, AiComputeProfile, AiHardwareStatus, AiPackageState, AiCompatLevel, AiHardwareInfo, AiCompatInfo, AiWeightTarget, +3
- `Features/Shared/Services/SaveService/Save.Blueprint.cs` (1017) SparkyFormat, SparkyFile, AssetFolderDto, RotoAssetDto, TrackAssetDto, ProjectDto, AssetDto, MaterialDto, +40
- `Features/Windows/ExportWindow/Export.Blueprint.cs` (588) ExportCodec, ExportQuality, ExportAudioCodec, ExportColorDepth, ExportSubtitles, ExportAudioFormat, ExportPrefs, ExportSettings, +5
- `Features/Windows/SettingsWindow/Settings.Blueprint.cs` (357) ClipAudioWaveformLookPrefrence, AudioLoudnessLookPreference, ClipVideoFilmstripLookPrefrence, AssetPanelViewPrefrence, AssetPanelSortPrefrence, AssetPanelFilterPrefrence, StartupSort, AppThemeMode, +9
- `Features/Windows/SketchfabWindow/Sketchfab.Blueprint.cs` (205) SketchfabSort, SketchfabModel, SketchfabSearchOptions, SketchfabPage, SketchfabArchive, SketchfabSidecar, SketchfabModelInfo, SketchfabDetails, +3
- `Features/Windows/StartupWindow/Startup.Blueprint.cs` (419) StartupPage, StartupAction, NewProjectOptions, StartupChoice, IStartupOperations, RecentProject, RecentLimits, IRecentProjectsOperations, +5

## 2. Long banner comments (`// ======` blocks of 8+ lines)

A banner at the top of a file states the model, the numbered rules it relies on, or the file format. Format: `path:line (length) title`.

- `Features/Panels/EffectControlsPanel/View/Canvas/KeyframeScene.cs:7` (18) PROPOSAL: the only thing the Veldrid keyframe renderer ever receives.
- `Features/Panels/TimelinePanel/Core/Blueprint/History.cs:7` (19) HISTORY BLUEPRINT
- `Features/Panels/TimelinePanel/Features/Timeline/Timeline.Input.cs:281` (8) PLAYHEAD SCRUB
- `Features/Shared/Services/SaveService/Save.Blueprint.cs:10` (38) SAVE SERVICE BLUEPRINT  (Features/SaveService/Save.Blueprint.cs)
- `Features/Windows/StartupWindow/Startup.Blueprint.cs:9` (37) STARTUP WINDOW BLUEPRINT  (Features/StartupWindow/Startup.Blueprint.cs)
