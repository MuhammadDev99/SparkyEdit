# Design contracts (generated)

The codebase states its own architecture in two places. **Read the relevant one before changing the area it covers.**

## 1. Blueprint / contract files

Interfaces, data shapes and the rules an implementation must keep. Convention: a panel's `Blueprint/` folder (or a `*.Blueprint.cs` / `*.Contract.cs` file) is the contract; `Core/` implements it, `Features/` is UI and input on top of it. Format: `path (lines) types`.

- `Blueprint/Generic.cs` (9) EdgeZone
- `Blueprint/Input.cs` (136) ShortcutAction, Modifiers, MouseButton, UIPoint, IntersectingElement, InputContext, InputPhase, IInputListener
- `Blueprint/Limits.cs` (71) Media
- `Blueprint/Singleton.cs` (6) ISingleton
- `Features/Panels/AssetPanel/Blueprint/Adjustment.cs` (16) AdjustmentAsset
- `Features/Panels/AssetPanel/Blueprint/CaptionItem.cs` (55) CaptionItemAsset
- `Features/Panels/AssetPanel/Blueprint/Core.cs` (45) ICoreOperations, AssetsResult
- `Features/Panels/AssetPanel/Blueprint/DepthItem.cs` (65) DepthItemAsset
- `Features/Panels/AssetPanel/Blueprint/FilmstripInfo.cs` (20) FilmstripInfo
- `Features/Panels/AssetPanel/Blueprint/Main.cs` (321) AssetStatus, AssetType, ProcessingStage, AssetProgressUpdate, AssetsProgressUpdate, Asset, VideoAsset, AudioAsset, +9
- `Features/Panels/AssetPanel/Blueprint/MediaMetadata.cs` (130) MediaMetadata, VideoMetadata, AudioMetadata, ImageMetadata, AudioStreamInfo, MediaType, VideoCodec, AudioCodec, +4
- `Features/Panels/AssetPanel/Blueprint/Model.cs` (47) ModelAsset
- `Features/Panels/AssetPanel/Blueprint/ParticleStyling.cs` (515) ParticleStyling
- `Features/Panels/AssetPanel/Blueprint/RotoItem.cs` (33) RotoItemAsset
- `Features/Panels/AssetPanel/Blueprint/Text.cs` (380) TextAlign, TextAsset
- `Features/Panels/AssetPanel/Blueprint/TextFonts.cs` (68) TextFonts
- `Features/Panels/AssetPanel/Blueprint/TextLetters.cs` (461) LetterMode, LetterOrder, LetterAnimation, LetterMotion
- `Features/Panels/AssetPanel/Blueprint/TextSpans.cs` (213) TextSpanStyle, TextSpan, TextSpans
- `Features/Panels/AssetPanel/Blueprint/TextStyling.cs` (254) TextStyling
- `Features/Panels/AssetPanel/Blueprint/TextWords.cs` (172) WordSyncMode, WordTime, WordSyncState, TextWords
- `Features/Panels/AssetPanel/Blueprint/TrackItem.cs` (39) TrackItemAsset
- `Features/Panels/AssetPanel/Blueprint/Usage.cs` (7) AssetUsageInfo
- `Features/Panels/FontsPanel/Fonts.Blueprint.cs` (26) FontEntry, FontFileInfo, FontsException, FontsLibrary
- `Features/Panels/TimelinePanel/Blueprint/Command.cs` (199) IClipCommands, ITransitionCommands, IMarkerCommands, ITrackCommands, ITimelineCommands
- `Features/Panels/TimelinePanel/Blueprint/EffectCommand.cs` (100) IEffectCommands
- `Features/Panels/TimelinePanel/Blueprint/Hover.cs` (76) ClipHover, TransitionHover, TrackHover, TimelineHover, MarkerHover, GlobalHover
- `Features/Panels/TimelinePanel/Blueprint/MarqueeSelectMode.cs` (10) MarqueeSelectMode
- `Features/Panels/TimelinePanel/Blueprint/Session.cs` (195) ISession, Session, ScrubCompanion, EffectScrubSession, ClipDragSession, ClipResizeSession, ClipSelectForwardSession, ClipSelectBackwardSession, +16
- `Features/Panels/TimelinePanel/Blueprint/State.cs` (3) 
- `Features/Panels/TimelinePanel/Blueprint/Sync.cs` (10) IUISyncable
- `Features/Panels/TimelinePanel/Blueprint/TimelineCursor.cs` (58) TimelineCursor
- `Features/Panels/TimelinePanel/Blueprint/TimelineSelectType.cs` (15) TimelineSelectType
- `Features/Panels/TimelinePanel/Blueprint/TimelineTool.cs` (16) TimelineTool
- `Features/Panels/TimelinePanel/Core/Blueprint/Clip.cs` (218) ClipType, ClipSelectType, Clip, SplitClip, SelectClip, SpeedClip, ClipEdge, IClipOperations
- `Features/Panels/TimelinePanel/Core/Blueprint/CornerPin.cs` (83) CornerPin
- `Features/Panels/TimelinePanel/Core/Blueprint/Cut.cs` (67) Cut, ICutOperations
- `Features/Panels/TimelinePanel/Core/Blueprint/Effects.cs` (2468) ParamKind, Components, ComponentsInfo, ParamValue, ParamDependency, ParamDef, EffectDef, EffectRegistry, +14
- `Features/Panels/TimelinePanel/Core/Blueprint/Gap.cs` (69) Gap, IGapOperations
- `Features/Panels/TimelinePanel/Core/Blueprint/History.cs` (236) HistoryLimits, ClipData, TransitionData, MarkerData, TextSpansChange, TextContentChange, TrackData, TimelineData, +5
- `Features/Panels/TimelinePanel/Core/Blueprint/KeyAggregation.cs` (227) KeyAggregation
- `Features/Panels/TimelinePanel/Core/Blueprint/Main.cs` (80) Limits, LabelColor, ITimelineEditor, StateChange
- `Features/Panels/TimelinePanel/Core/Blueprint/Marker.cs` (47) Marker, SetNameMarker, IMarkerOperations
- `Features/Panels/TimelinePanel/Core/Blueprint/Timecode.cs` (68) Timecode
- `Features/Panels/TimelinePanel/Core/Blueprint/Timeline.cs` (194) FrameRate, ProjectResolution, ProjectAudio, Timeline, ITimelineOperations
- `Features/Panels/TimelinePanel/Core/Blueprint/Track.cs` (55) Track, ITrackOperations
- `Features/Panels/TimelinePanel/Core/Blueprint/Transition.cs` (172) TransitionType, Transition, TransitionSettings, TransitionEdge, ITransitionOperations
- `Features/Panels/TimelinePanel/Features/Clip/ClipOptionsWindow/Blueprint.cs` (29) ClipColorChange, ClipOptionsWindowResult, IClipOptionsWindowOperations
- `Features/Panels/TimelinePanel/Features/Marker/MarkerOptionsWindow/Blueprint.cs` (16) MarkerOptionsWindowResult, IMarkerOptionsWindowOperations
- `Features/Panels/TimelinePanel/Features/Timeline/Canvas/Timeline.Canvas.Contract.cs` (441) CanvasRect, EdgeZone, CanvasHitTargetType, ClipHit, TransitionHit, MarkerHit, TrackLaneHit, TimelineCanvasHit, +12
- `Features/Shared/ContextMenu/ContextMenu.Blueprint.cs` (55) ContextMenuOption, MenuIcon, IContextMenuOperations
- `Features/Shared/Notification/Notification.Blueprint.cs` (29) NotificationType, Notification, INotificationOperations, NotificationCloseTag
- `Features/Shared/Services/AiInstaller/AiInstaller.Blueprint.cs` (115) AiPackageId, AiComputeProfile, AiHardwareStatus, AiPackageState, AiCompatLevel, AiHardwareInfo, AiCompatInfo, AiWeightTarget, +3
- `Features/Shared/Services/SaveService/Save.Blueprint.cs` (940) SparkyFormat, SparkyFile, AssetFolderDto, RotoAssetDto, TrackAssetDto, ProjectDto, AssetDto, TextDto, +36
- `Features/Windows/ExportWindow/Export.Blueprint.cs` (186) ExportCodec, ExportQuality, ExportSettings, ExportProgress, ExportOutcome, ExportResult, ExportFormats
- `Features/Windows/SettingsWindow/Settings.Blueprint.cs` (237) ClipAudioWaveformLookPrefrence, ClipVideoFilmstripLookPrefrence, AssetPanelViewPrefrence, AssetPanelSortPrefrence, AssetPanelFilterPrefrence, StartupSort, AppThemeMode, SettingsPage, +4
- `Features/Windows/SketchfabWindow/Sketchfab.Blueprint.cs` (205) SketchfabSort, SketchfabModel, SketchfabSearchOptions, SketchfabPage, SketchfabArchive, SketchfabSidecar, SketchfabModelInfo, SketchfabDetails, +3
- `Features/Windows/StartupWindow/Startup.Blueprint.cs` (419) StartupPage, StartupAction, NewProjectOptions, StartupChoice, IStartupOperations, RecentProject, RecentLimits, IRecentProjectsOperations, +5

## 2. Long banner comments (`// ======` blocks of 8+ lines)

A banner at the top of a file states the model, the numbered rules it relies on, or the file format. Format: `path:line (length) title`.

- `Features/Panels/EffectControlsPanel/View/Canvas/KeyframeScene.cs:7` (18) PROPOSAL: the only thing the Veldrid keyframe renderer ever receives.
- `Features/Panels/TimelinePanel/Core/Blueprint/History.cs:7` (19) HISTORY BLUEPRINT
- `Features/Panels/TimelinePanel/Features/Timeline/Timeline.Input.cs:281` (8) PLAYHEAD SCRUB
- `Features/Shared/Services/SaveService/Save.Blueprint.cs:10` (38) SAVE SERVICE BLUEPRINT  (Features/SaveService/Save.Blueprint.cs)
- `Features/Windows/StartupWindow/Startup.Blueprint.cs:9` (37) STARTUP WINDOW BLUEPRINT  (Features/StartupWindow/Startup.Blueprint.cs)
