# Features/Panels/ViewerPanel (generated file list)

## Features/Panels/ViewerPanel/
- `CameraViewerWindow.CopyFrame.cs` (373) CameraViewerWindow, FrameMenu, ViewerClipboard - Right click on the picture: a small menu with "Copy frame" (the picture on screen, at the project's resolution, as an image on the clipboard) and "Export...".
- `CameraViewerWindow.Eyedropper.cs` (222) CameraViewerWindow - EYEDROPPER for the colour selector window (see ColorPickerWindow ): while it is on, a press on the picture picks the colour under the mouse, a drag keeps picking, and letting go confirms it.
- `CameraViewerWindow.Group.cs` (319) CameraViewerWindow - The pivot switch of the toolbar decides what a turn or a stretch is about: Median Point = the middle of the box, Individual Origins = the group's own pivot (the dot).
- `CameraViewerWindow.KeyBrush.cs` (312) CameraViewerWindow - The Chroma Key BRUSHES (Paint Background / Paint Subject in the effect's section): while one is on, dragging on the picture paints a stroke, and the pixels under it are read from the frame drawn WITHOUT the Effects panel
- `CameraViewerWindow.Roto.cs` (438) CameraViewerWindow - The Track run of the Rotoscoping panel: follows the outline of the active roto mask through the chosen frames (the same Range choices as the Track panel), forwards and backwards from the playhead, and keeps the outlines 
- `CameraViewerWindow.RotoBrush.cs` (232) CameraViewerWindow - The Smart Brush's modifiers and its eraser while the Rotoscoping panel is open: Ctrl flips the brush (Foreground becomes Background and back), Ctrl + wheel changes the brush size, and the Eraser removes the brush strokes
- `CameraViewerWindow.Track.cs` (387) CameraViewerWindow - The Track tool of the viewer (the Track tab of the left panel drives it, see TrackingSession): while it is on, the Add buttons of the panel put a marker at the centre of the picture, a click on an existing marker selects
- `CameraViewerWindow.ViewZoom.cs` (92) CameraViewerWindow - The viewer's zoom and pan: the mouse wheel zooms the picture under the cursor, the middle button drags it, Home (or a double click of the middle button) fits it to the window again.
- `CameraViewerWindow.cs` (5237) CameraViewerWindow : Border - The camera viewer: renders the final video output (what the project's camera sees, letterboxed in the project's resolution) and carries the on-screen controls for the 2D elements (Move / Resize / Rotate / Corner Pin / Pi

## Features/Panels/ViewerPanel/Interaction/
- `GroupDragMath.cs` (105) GroupPose, GroupDragMath - The four values of a shared transform's movement at one frame (see SharedTransformMatrix).
- `MaskTool.cs` (731) MaskTarget, MaskDrag, MaskTool - One mask the Mask tool shows: the mask of ONE effect of ONE selected clip as it is now (a drag in progress included), and the mapping between the clip's picture (u, v in 0..1, y down: the units of the mask's centre, size
- `ParticleEmitterTool.cs` (650) EmitterTarget, EmitterDrag, ParticleEmitterTool - One selected particle clip with the emitter as it is now (a drag in progress included) and the mapping between its picture and the window.
- `ScreenElementControlType.cs` (35) ScreenElementControlType - What a mouse drag on the viewer's on-screen controls (ViewerGizmo) does to the clip.
- `TrackTool.cs` (1650) TrackTarget, TrackTool - One picture the Track tool can work on: a video clip that is selected and shown in the viewer, and the mapping between its picture (u, v in 0..1, from the top left, y down) and the window.
- `TransformPivotPoint.cs` (18) TransformPivotPoint - Where the viewer's Rotate and Resize controls pivot when SEVERAL clips are selected (the "Individual Origins \| Median Point" switch in the viewer strip).
- `TransformSpace.cs` (12) TransformSpace - Which axes the viewer's Move / Rotate controls work along (the "Global \| Local" switch in the viewer strip).
- `ViewerControlSpace.cs` (12) ViewerControlSpace - Which set of on-screen controls the viewer offers (the 2D / 3D toggle in the viewer strip).
- `ViewerCursor.cs` (30) ViewerCursor - The mouse cursor the viewer window shows over the on-screen controls.
- `ViewerGizmo.cs` (1482) GizmoMember, ViewerGizmo - One layer's picture box in window pixels: the clip, its clip-local frame and the four corners (top left, top right, bottom right, bottom left).
- `ViewerGroupMode.cs` (12) ViewerGroupMode - How the viewer's Rotate and Resize controls treat SEVERAL selected clips (the Group toggle in the viewer strip).
- `ViewerHud.cs` (480) ViewerHudButton, ViewerHudState, ViewerHud - The buttons of the viewer's toolbar (top left corner of the picture).
- `ViewerMath.cs` (369) SnapGuide, SnapTargets, GroupBoxMemory, ViewerMath - One thin guide line the snapping draws (window pixels): a vertical line at X = Position or a horizontal one at Y = Position, between From and To.
- `ViewerShortcuts.cs` (127) ViewerShortcutAction, ViewerShortcutManager : IPanelShortcutHandler - What the keyboard can do in the viewport.
- `ViewerSpace.cs` (124) ViewMap, PivotSnap, MemberSpace - How world space (X right, Y up, Z toward the viewer, the canvas centred on the origin) maps onto window pixels for ONE layer.
- `ViewerToggle.cs` (124) ViewerToggle : Border - A small labelled on/off chip for the viewer's info strip.

## Features/Panels/ViewerPanel/Surface/
- `LockProbe.cs` (100) LockProbe - Opt-in (environment variable SPARKYEDIT_LOCKPROBE=1): once per second, one Logger line (group "LockProbe") that says what each thread spends INSIDE the shared render lock while the viewers draw: the camera viewer's worke
- `ScrubTrace.cs` (666) LockWho, SceneOutcome, ScrubHold : IDisposable, ScrubTrace - Who holds the shared render lock ( VideoSurface._renderLock ) right now.
- `VideoSurface.cs` (1666) SurfaceState, SurfacePointer, FrameReadResult, VideoSurface : NativeControlHost - State of the GPU viewer surface.
