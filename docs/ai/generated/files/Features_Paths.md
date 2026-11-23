# Features/Paths (generated file list)

## Features/Paths/
- `MotionPath.cs` (182) PathKnotKind : byte, PathKnot, MotionPath - How a knot gets its handles: Corner keeps the handles it was given (zero = a sharp corner), Smooth gets them computed from its neighbours (AutoSmoothed).
- `PathAttach.cs` (73) PathAttach - Attaching a path to clips: it writes Position keyframes (and Rotation keyframes when the object should face where it goes) onto the Transform effect and nothing else; the clip does not remember the path.
- `PathBaker.cs` (427) PathAttachOptions, BakedPath, PathBaker - How a path becomes keyframes.
- `PathEditor.cs` (306) PathCanvas, PathEditor - Where the canvas sits inside the window (window pixels) and the mapping between a window pixel and a flat Position value (percent of the canvas, Y down, Z = 0).
- `PathOverlay.cs` (839) PathGrabKind, PathGrab, PathEditPreview, PathKnotMove, PathSelection, PathHover, +2 more - What the mouse grabbed in the path edit mode: a key's point, or one of its two bezier handles.
- `PathOverlay3D.cs` (331) Trail3D, PathOverlay3D - The path of ONE clip as the Scene Viewer shows it, in POSITION units (X / Y: percent of the canvas, Y down; Z: scene units), the units of the Transform "Position" parameter.
- `PathPose.cs` (590) PathPose - The Motion Path tool, as keyframes.
- `PathRuns.cs` (78) PathRuns - A PAUSE in a motion path: consecutive Position keys that hold the same position (a clip that waits there).
- `PathSampler.cs` (167) PathSampler - Measures and walks a MotionPath by DISTANCE.
