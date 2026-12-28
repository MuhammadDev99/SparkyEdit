# Features/Panels/TimelinePanel (generated file list)

## Features/Panels/TimelinePanel/
- `Timeline.Context.cs` (132) TimelineContext : ISingleton<TimelineContext> - The one place every script in the timeline asks "what context am I working in?": the active tool, what a selection picks, whether snapping is on, and which timeline / view state / canvas everything acts on.
- `Timeline.Panel.Blueprint.axaml` (39)
- `Timeline.Panel.Blueprint.axaml.cs` (11) TimelinePanelBlueprint : UserControl
- `TimelinePanel.Tabs.cs` (302) TimelinePanelControl - The tab strip above the timeline.
- `TimelinePanel.cs` (1673) TimelinePanelControl : UserControl

## Features/Panels/TimelinePanel/Blueprint/
- `Command.cs` (211) IClipCommands, ITransitionCommands, IMarkerCommands, ITrackCommands, ITimelineCommands - Clip Commands
- `EffectCommand.cs` (127) IEffectCommands - What the Effect Controls panel talks to (the panel never references TimelineEditor).
- `Hover.cs` (76) ClipHover, TransitionHover, TrackHover, TimelineHover, MarkerHover, GlobalHover - IsPrimary is false when something else (e.g.
- `MarqueeSelectMode.cs` (10) MarqueeSelectMode - What a marquee drag (and a click on empty space) selects: whole clips, the clip edges (head / tail) inside the band, or the gaps between clips.
- `Session.cs` (195) ISession, Session, ScrubCompanion, EffectScrubSession : ISession, ClipDragSession : ISession, ClipResizeSession : ISession, +18 more - ========================================== 1.
- `State.cs` (3) 
- `Sync.cs` (10) IUISyncable
- `TimelineCursor.cs` (58) TimelineCursor - Every cursor the timeline asks for.
- `TimelineSelectType.cs` (15) TimelineSelectType - What the Selection tool picks, for clicks, marquee drags and Select All: whole clips, a clip's edges (head / tail), the gaps between clips, or the cuts between clips that were split from one clip (and can be deleted agai
- `TimelineTool.cs` (16) TimelineTool - The active timeline tool (see SelectedTool).

## Features/Panels/TimelinePanel/Core/
- `ChangeTracker.cs` (1006) TrackerProfileTelemetry, ChangeTracker
- `Engine.cs` (28) TimelineEditor : ITimelineEditor
- `History.cs` (709) History : IHistory, IHistoryRecorder, ISingleton<History> - Linear undo/redo, one stack per timeline.
- `Utils.cs` (19) Utils

## Features/Panels/TimelinePanel/Core/Blueprint/
- `Clip.cs` (287) ClipType, ClipSelectType, Clip, ClipLook, SplitClip, SelectClip, +3 more
- `ClipTemplates.cs` (395) ClipTemplates - Resolves and merges live Template clip inheritance.
- `CornerPin.cs` (83) CornerPin - CORNER PIN: the pin parameters of the Transform effect.
- `Cut.cs` (67) Cut, ICutOperations - An edit point that can be deleted ("uncut"): the touching clips Left and Right are the two halves of one clip that was split and never moved, slipped, stretched or changed since, so joining them gives back exactly the cl
- `Effects.cs` (2629) ParamKind : byte, Components : byte, ComponentsInfo, ParamValue, ParamDependency, ParamDef, +16 more - EFFECTS: MODEL (EffectControls blueprint, section 2) - A parameter is ONE unit: one keyframe track, a key holds the whole value.
- `Gap.cs` (69) Gap, IGapOperations
- `History.cs` (245) HistoryLimits, ClipData, TransitionData, MarkerData, TextSpansChange, TextContentChange, +8 more - ========================================================================================== HISTORY BLUEPRINT Model: state-delta history.
- `KeyAggregation.cs` (240) KeyAggregation - LOCAL TIME ONLY clip-local time exists.
- `Main.cs` (80) Limits, LabelColor : byte, ITimelineEditor, StateChange
- `Marker.cs` (47) Marker, SetNameMarker, IMarkerOperations
- `SpeedLink.cs` (198) SpeedLink - A Speed Ramp whose Speed is driven by a Link effect.
- `SpeedRamp.cs` (620) SpeedRamp - Pure speed-ramp time integration and duration math for the fx.speedramp effect.
- `Timecode.cs` (68) Timecode
- `Timeline.cs` (211) FrameRate, ProjectResolution, ProjectAudio, Timeline, ITimelineOperations, RemoveAttributesOptions
- `Track.cs` (60) Track, ITrackOperations
- `Transition.cs` (222) TransitionType, Transition, TransitionSettings, TransitionEdge, ITransitionOperations

## Features/Panels/TimelinePanel/Core/Dev/
- `Benchmark.cs` (131) Benchmark

## Features/Panels/TimelinePanel/Core/Dev/Tests/
- `AddClip.cs` (310) AddClip : ITest
- `Main.cs` (20) ITest, Test
- `MoveClip.cs` (424) MoveClip : ITest
- `ResizeClip.cs` (309) ResizeClip : ITest
- `Startup.cs` (275) StartupTests : ITest - Tests for the pure parts of the startup window (see section 8 of Startup.Blueprint.cs): PeekHeader, ProjectScanner, NewProjectValidator, the command-line argument rule and the light / dark theme (ThemeColors, AppSettings

## Features/Panels/TimelinePanel/Core/Operations/Clip/
- `Add.cs` (499) AddProfileTelemetry, ClipOperations : IClipOperations
- `Arrange.cs` (430) ClipOperations : IClipOperations
- `Delete.cs` (231) ClipOperations : IClipOperations
- `Editorial.cs` (65) ClipOperations
- `Errors.cs` (120) ClipErrors
- `Excise.cs` (65) ClipOperations : IClipOperations
- `LengthAndGap.cs` (384) ClipGapPair, ClipOperations : IClipOperations - Two neighbouring clips of one track (nothing between them) that are both in the request, and the empty space between them.
- `Main.cs` (648) ClipOperations : IClipOperations
- `Move.cs` (748) MoveProfileTelemetry, ClipOperations : IClipOperations
- `Multicam.cs` (111) MulticamOps - Builds synced multi-angle SequenceAssets and performs live-cut angle switching.
- `Nesting.cs` (920) ClipOperations : IClipOperations - Every clip that plays a sequence shares the same asset (and so the same timeline): copy / paste and duplicate keep sharing it, a change to the sequence shows everywhere.
- `ProjectClips.cs` (153) ClipOperations - Project assets (see ProjectAsset): creating an empty one, linking another project file as one, and reading a linked one again.
- `RateStretch.cs` (325) RateStretchResult, ClipOperations : IClipOperations - What RateStretch leaves a clip looking like: the values the clip will have after a rate stretch.
- `Resize.cs` (516) ResizeProfileTelemetry, ClipOperations : IClipOperations - Added to access VideoAsset, AudioAsset, and their Metadata
- `RippleEdit.cs` (508) ClipOperations : IClipOperations
- `RippleTrim.cs` (299) ClipOperations : IClipOperations
- `Rolling.cs` (176) RollingCut, ClipOperations : IClipOperations - An edit point: the cut between two touching clips on one track (Left.End == Right.Start).
- `Slide.cs` (278) SlideResult, ClipOperations : IClipOperations - What Slide leaves a clip looking like: the values the clip will have after a slide.
- `Slip.cs` (102) ClipOperations : IClipOperations
- `Split.cs` (323) ClipOperations : IClipOperations, SplitIdRemap

## Features/Panels/TimelinePanel/Core/Operations/Cut/
- `Main.cs` (344) CutOperations : ICutOperations, CutErrors

## Features/Panels/TimelinePanel/Core/Operations/Effect/
- `Main.cs` (1030) EffectOperations : IEffectOperations, EffectErrors - Effect edits. Every call is ONE undo step.
- `ReverseEffect.cs` (102) ReverseEffect - The Reverse Playback effect ( "kind": "reverse" , Effects/Time/reverseplayback.speffect ).
- `SpeedRampTimeline.cs` (407) SpeedRampTimeline - Keeps clip Duration, linked audio/video siblings, and downstream track neighbors in sync whenever fx.speedramp is added, edited, toggled, or removed.
- `Spread.cs` (126) ParamSpread - Spreading a value over clips by how high they are on the timeline (Ctrl + drag on Position in the Effect Controls).
- `TextPreset.cs` (191) EffectOperations - Text Effects panel: putting a preset on text clips.

## Features/Panels/TimelinePanel/Core/Operations/Gap/
- `Main.cs` (428) GapOperations : IGapOperations, GapErrors

## Features/Panels/TimelinePanel/Core/Operations/History/
- `Errors.cs` (4) HistoryErrors

## Features/Panels/TimelinePanel/Core/Operations/Marker/
- `Errors.cs` (15) MarkerErrors
- `Main.cs` (268) MarkerOperations : IMarkerOperations

## Features/Panels/TimelinePanel/Core/Operations/SharedTransform/
- `Keys.cs` (141) SharedTransforms - The rest of the group's controls, the ones a clip's effect rows have too: reset a parameter or all of them, delete keys, add or remove a key at the playhead, find the neighbouring keys, move, delete and re-shape keys.
- `Main.cs` (257) SharedTransforms - FRAMES here are frames of the TIMELINE the clips sit in, NOT clip-local frames (unlike EffectOperations): a group's movement is the same for every member at the same moment, so its keys have to be where the playhead is, 

## Features/Panels/TimelinePanel/Core/Operations/Timeline/
- `Clipboard.cs` (561) TimelineClipboard, TimelineOperations
- `Errors.cs` (20) TimelineErrors
- `Main.cs` (330) TimelineOperations : ITimelineOperations

## Features/Panels/TimelinePanel/Core/Operations/Track/
- `Errors.cs` (4) TrackErrors
- `Main.cs` (216) TrackOperations : ITrackOperations

## Features/Panels/TimelinePanel/Core/Operations/Transition/
- `Errors.cs` (16) TransitionErrors
- `Main.cs` (675) TransitionOperations : ITransitionOperations
- `TextTransitions.cs` (346) TextTransitions - Text transitions (the Text tab of the Transitions panel) are ordinary Transition objects: a Head transition on the start of a text clip, a Tail transition on its end, or a Between transition on the cut of two touching te

## Features/Panels/TimelinePanel/Features/Clip/
- `Clip.AssetPlacement.cs` (754) AssetPlacement - Puts assets from the asset panel on the timeline.
- `Clip.AssetUsage.cs` (109) AssetUsage - Finds and removes the clips that use assets, in EVERY timeline of the project (the project's own sequence and all nested sequences), not just the one on screen.
- `Clip.Commands.cs` (752) ClipCommands : IClipCommands, ISingleton<ClipCommands>
- `Clip.ExternalDropPreview.cs` (288) ExternalDropPreview : IDisposable - The ghost clips of a drop from Explorer.
- `Clip.Interactions.cs` (939) ClipInteractions : IInputListener, ISingleton<ClipInteractions> - Dragging above the top track (no scrolling needed, the pointer may even leave the canvas) targets tracks that do not exist yet, each assumed to be Config.DefaultTrackHeight tall.
- `Clip.RateStretch.cs` (477) RateStretchInteractions : IInputListener, ISingleton<RateStretchInteractions> - The pointer is tracked in content space (frame), so wheel scrolling and zooming keep the edge under the cursor.
- `Clip.Razor.cs` (175) RazorInteractions : IInputListener, ISingleton<RazorInteractions> - A click on a locked track, on the very first / last frame of a clip, or outside any clip cuts nothing (the playhead buzzes, see CommandFailure).
- `Clip.Resize.cs` (714) ClipResizeInteractions : IInputListener, ISingleton<ClipResizeInteractions> - Hover : the trim cursor ('[' for the head, ']' for the tail) shows while the pointer is over an edge (see TimelineCursorController).
- `Clip.RippleEdit.cs` (451) RippleEditInteractions : IInputListener, ISingleton<RippleEditInteractions> - The pointer is tracked in content space (frame), so wheel scrolling and zooming keep the edge under the cursor.
- `Clip.RollingEdit.cs` (485) RollingEditInteractions : IInputListener, ISingleton<RollingEditInteractions> - The pointer is tracked in content space (frame), so wheel scrolling and zooming keep the cut under the cursor.
- `Clip.Sessions.cs` (42) ClipSessions : IClipSessions, ISingleton<ClipSessions>
- `Clip.Slide.cs` (384) SlideInteractions : IInputListener, ISingleton<SlideInteractions> - Clips on locked tracks are left alone.
- `Clip.Slip.cs` (385) SlipInteractions : IInputListener, ISingleton<SlipInteractions> - Clips that have no source range to slip (images, text, adjustment layers ...) and clips on locked tracks are left alone.
- `Clip.Sync.cs` (184) ClipSync : IUISyncable<Clip>, ISingleton<ClipSync>, ClipViewFactory - Keeps TimelineViewState.Clips in lockstep with the engine.
- `Clip.TrackSelect.cs` (338) TrackSelectInteractions : IInputListener, ISingleton<TrackSelectInteractions> - Hover : the clips a click would select are highlighted (Shift switches between all tracks and one track).

## Features/Panels/TimelinePanel/Features/Clip/ClipOptionsWindow/
- `AudioGainWindow.cs` (495) AudioGainMode, AudioGainResult, AudioGainWindow : ISingleton<AudioGainWindow>
- `Blueprint.cs` (32) ClipColorChange, ClipOptionsWindowResult, IClipOptionsWindowOperations - A colour edit. Color null = back to the clip type's default colour.
- `Clip.Window.cs` (460) ClipOptionsWindow : IClipOptionsWindowOperations, ISingleton<ClipOptionsWindow> - The clip options dialog: a real window owned by the main window (modal, so the timeline cannot change underneath it).
- `RenameSequenceWindow.cs` (132) RenameSequenceResult, RenameSequenceWindow : ISingleton<RenameSequenceWindow> - What the dialog returns: the typed name and whether several sequences get a numbered suffix.
- `SequenceSettingsWindow.cs` (262) SequenceSettingsResult, SequenceSettingsWindow : ISingleton<SequenceSettingsWindow> - Result of the Sequence Settings dialog.

## Features/Panels/TimelinePanel/Features/Clip/RemoveAttributesWindow/
- `RemoveAttributesWindow.cs` (391) RemoveAttributesWindow : ISingleton<RemoveAttributesWindow> - Selective "Remove Attributes" modal dialog matching ClipOptionsWindow styling.

## Features/Panels/TimelinePanel/Features/Effect/
- `Effect.Commands.cs` (584) EffectCommands : IEffectCommands, ISingleton<EffectCommands>

## Features/Panels/TimelinePanel/Features/Marker/
- `Marker.Commands.cs` (268) MarkerCommands : IMarkerCommands, ISingleton<MarkerCommands>
- `Marker.Interactions.cs` (492) MarkerInteractions : IInputListener, ISingleton<MarkerInteractions> - While dragging only the view state changes (MarkerDragSet + a MarkerDragSession).
- `Marker.Sessions.cs` (17) MarkerSessions : IMarkerSessions, ISingleton<MarkerSessions>
- `Marker.Sync.cs` (70) MarkerSync : IUISyncable<Marker>, ISingleton<MarkerSync> - Keeps TimelineViewState.Markers in lockstep with the engine.

## Features/Panels/TimelinePanel/Features/Marker/MarkerOptionsWindow/
- `Blueprint.cs` (16) MarkerOptionsWindowResult, IMarkerOptionsWindowOperations - What the user changed.
- `Marker.Window.cs` (202) MarkerOptionsWindow : IMarkerOptionsWindowOperations, ISingleton<MarkerOptionsWindow> - The marker options dialog: a real window owned by the main window (modal, so the timeline cannot change underneath it).

## Features/Panels/TimelinePanel/Features/Timeline/
- `CommandFailure.cs` (35) CommandFailure - How a command reports that it failed.
- `Playhead.cs` (79) Playhead - Playhead feedback. Buzz is the "you can't do that" signal: the needle and its cap shake sideways and turn red for a moment.
- `Timeline.Commands.cs` (411) TimelineCommands : ITimelineCommands, ISingleton<TimelineCommands>
- `Timeline.Hover.Debug.cs` (176) TimelineHoverDebugPanel : UserControl - Live read-out of TimelineHoverState.
- `Timeline.Hover.State.cs` (532) TimelineHoverState : IInputListener, ISingleton<TimelineHoverState> - Every GlobalHover slot is filled from the canvas hit (timeline, track, clip, transition); markers have no hit test yet.
- `Timeline.Input.cs` (1317) TimelineInput : IInputListener, ISingleton<TimelineInput>
- `Timeline.Menus.cs` (943) TimelineMenus - Builds every timeline context menu in one place: ruler, empty lane space, marker flag and clip.
- `Timeline.Sessions.cs` (18) TimelineSessions : ITimelineSessions, ISingleton<TimelineSessions>
- `Timeline.Snapping.cs` (430) SnapSession, EdgeSnap - Snap targets : frame 0, playhead, work-area in/out, markers and every edge of every clip that is NOT moving.
- `Timeline.Sync.cs` (27) TimelineSync : IUISyncable<Timeline>, ISingleton<TimelineSync>
- `Timeline.View.cs` (6) TimelineView
- `TimelineCursorController.cs` (152) TimelineCursorController : ISingleton<TimelineCursorController> - Priority 1. a running gesture (trim / transition resize): its cursor stays for the whole drag, wherever the pointer goes 2.
- `TimelineCursorShapes.cs` (252) TimelineCursorShapes - To change a cursor, edit its path data here.
- `TimelineCursors.cs` (19) TimelineCursors - Usage: CursorService.Instance.Set(TimelineCursors.Get(TimelineCursor.ClipTrimHead)); CursorService.Instance.Clear();
- `TimelineNavigatorBar.cs` (237) TimelineNavigatorBar : Control - Premiere-style horizontal navigator: a pill showing the visible part of the timeline with a round handle at each end.
- `TimelineToolbar.cs` (406) TimelineChip : Border, TimelineToolbarItems, ToolIcons - Compact toolbar for the timeline sidebar corner: a flat dropdown chip for the active tool and one for the select type.
- `TimelineVerticalNavigatorBar.cs` (290) TimelineVerticalNavigatorBar : Control - Vertical twin of TimelineNavigatorBar: a pill showing the visible part of the track stack with a round handle at each end.

## Features/Panels/TimelinePanel/Features/Timeline/Canvas/
- `Timeline.Canvas.Contract.cs` (476) CanvasRect, EdgeZone : byte, CanvasHitTargetType : byte, ClipHit, TransitionHit, MarkerHit, +15 more - ========================================================================= 1.
- `Timeline.Canvas.cs` (724) VeldridTimelineCanvas : TimelineCanvas

## Features/Panels/TimelinePanel/Features/Timeline/Canvas/Layout/
- `TextTransitionMarkers.cs` (104) TextTransitionMarkers - A text animation of the Text Effects panel is not a Transition object: it is ordinary keys on the clip's Opacity, Transform and Text effects.
- `TimelineLayout.cs` (548) TimelineLayout
- `TimelinePalette.cs` (44) TimelinePalette - The colours of the timeline's own surfaces (lanes, ruler, dividers, work area), as the GPU wants them (plain RGBA 0..1).
- `TimelineSceneBuilder.cs` (1647) GpuItemInstance, TimelineSceneBuilder
- `TransitionPreviewResolver.cs` (327) TransitionPreviewResolver - It mirrors what the engine does on release (Move / Resize -> ValidateAndUpdateTransition, ResolveDualTransitionOverlaps, IsTransitionStillValid), but on view-state frames only.

## Features/Panels/TimelinePanel/Features/Timeline/Canvas/Rendering/
- `SequenceWaveforms.cs` (167) SequenceWaveforms - The waveform of a sequence clip: the peaks of the audio clips inside the sequence (at any depth), laid out on the sequence's own time and added together.
- `TextAtlasManager.cs` (774) TextAtlasManager : IDisposable
- `TextLayer.cs` (197) TextAlign, TextStyle : IDisposable, TextLayer : IDisposable
- `VeldridTimelineRenderer.cs` (714) QuadVertex, TimelineUniforms, VeldridTimelineRenderer : IDisposable
- `WaveformPyramid.cs` (382) WaveformPyramid, WaveformStore : IDisposable - Per-channel peak amplitude data for one audio file, stored as a multi-resolution pyramid.

## Features/Panels/TimelinePanel/Features/Timeline/Canvas/Shaders/
- `TrackLane.frag` (908)
- `TrackLane.vert` (135)

## Features/Panels/TimelinePanel/Features/Track/
- `Track.Commands.cs` (163) TrackCommands : ITrackCommands, ISingleton<TrackCommands> - Track commands. The parameterless per-track toggles act on the track under the pointer, or on the targeted tracks when the pointer is not over a track; every one of them also has an overload taking the track explicitly, 
- `Track.Interactions.cs` (7) TrackInteractions : IInputListener, ISingleton<TrackInteractions>
- `Track.Resize.cs` (98) TrackResize - The layout is top-anchored, so growing a track would push everything below it down.
- `Track.Sessions.cs` (16) TrackSessions : ITrackSessions, ISingleton<TrackSessions>
- `Track.Sync.cs` (48) TrackSync : IUISyncable<Track>, ISingleton<TrackSync>
- `Track.View.Buttons.cs` (215) IconToggleButton : Control, TargetButton : Border - Fixed-size icon button.
- `Track.View.Header.cs` (241) TrackViewHeader : Border, TrackResizeHandle : Control - Track header. Layout comes from TrackHeaderViewBlueprint (TrackHeaderViewBlueprint.axaml): this class instantiates it, clears the mockup colours and mounts the real controls into the named slots.
- `Track.View.Icons.cs` (74) LockIcon, BarsIcon, EnabledIcon, MagnetIcon - 24x24 icon grids drawn through IconDrawAction (see Helpers/Icons.cs).
- `TrackHeaderViewBlueprint.axaml` (20)
- `TrackHeaderViewBlueprint.axaml.cs` (11) TrackHeaderViewBlueprint : UserControl

## Features/Panels/TimelinePanel/Features/Transition/
- `Transition.Commands.cs` (704) TransitionCommands : ITransitionCommands, ITransitionSettingsCommands, ISingleton<TransitionCommands>
- `Transition.Interactions.cs` (629) TransitionInteractions : IInputListener, ISingleton<TransitionInteractions> - While dragging only the view state changes (preview durations + a Transition*Session).
- `Transition.LengthLimit.cs` (93) TransitionLengthLimit - How long a NEW transition is, set by the boxes in the footer of the Transitions panel.
- `Transition.Sessions.cs` (19) TransitionSessions : ITransitionSessions, ISingleton<TransitionSessions>
- `Transition.Sync.cs` (75) TransitionSync : IUISyncable<Transition>, ISingleton<TransitionSync>

## Features/Panels/TimelinePanel/Helpers/
- `Debouncer.cs` (73) Debouncer - A true debouncer: delays execution until calls stop for the specified duration.
- `Icons.cs` (63) IconUtils, IconView : Control - A lightweight delegate representing a direct GPU drawing command.
- `ScrollBarHelper.cs` (229) ScrollBarStyle, ScrollBarExtensions

## Features/Panels/TimelinePanel/Managers/
- `CommandManager.cs` (6) CommandManager
- `PlaybackManager.cs` (391) PlaybackManager : ISingleton<PlaybackManager>
- `SessionManager.cs` (85) SessionManager
- `ShortcutManager.cs` (235) ShortcutManager
- `SyncManager.cs` (93) SyncManager
