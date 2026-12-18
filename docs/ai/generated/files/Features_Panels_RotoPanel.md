# Features/Panels/RotoPanel (generated file list)

## Features/Panels/RotoPanel/
- `MatAnyoneEClient.cs` (228) MatAnyoneEClient - Out-of-process runner for matanyone_e_worker.py (MatAnyone-E sparse memory video matting).
- `RotoAsset.cs` (427) RotoMatte, RotoAsset, RotoLibrary, RotoApplyResult, RotoLinks, RotoLinkCommands - The matte settings that live inside a saved roto effect and are put on every clip it is applied to.
- `RotoFlow.cs` (351) RotoTuning, RotoFlow - The behaviour of the built-in frame to frame tracker, as the sliders of the Rotoscoping panel set it ("tracking behavior").
- `RotoMask.cs` (247) RotoMask - Built-in rotoscoping cutout effect (DefId = "fx.__roto" ).
- `RotoMatteStore.cs` (134) RotoMatteStore - Persists per-clip soft alpha matte videos produced by MatAnyone-E under LocalApplicationData/SparkyEdit/Cache/RotoMattes/ so the playback pipeline can sample pixel-accurate soft alpha directly on the GPU without modifyin
- `RotoMaxFlow.cs` (257) RotoMaxFlow - Boykov-Kolmogorov max-flow / min-cut for grid style graphs (flat arrays, no pointers).
- `RotoPanelControl.cs` (882) RotoPanelControl : Grid - The Rotoscoping panel (a tab of ToolPanels): creates, edits, and keyframes vector/spline alpha cutout masks on the selected visual clip, synchronized with the viewer overlay.
- `RotoSegmenter.cs` (944) RotoSegmenter - Smart Brush segmentation core (port of the tested C++ prototype roto_new.h).
- `RotoSession.cs` (1328) RotoTrackResult, RotoRunPhase, RotoToolMode, RotoSession - What one Track run produced (not saved by itself): the outline of ONE video for every frame that was followed.
- `RotoThumb.cs` (179) RotoIcons, RotoThumb : Control, IScrubThumb, RotoDrag - Icons of the roto effect, drawn on the usual 24 x 24 canvas (see IconView ).
- `SamMtClient.cs` (620) SamMtClient - Out-of-process GPU client for SAM-MT ( sam_mt_worker.py ).
- `SmartBrushSolver.cs` (306) BrushStroke, FrameRgb, SmartBrushResult, SmartBrushSolver - One brush stroke painted in clip UV space (0..1, y down).
- `matanyone_e_worker.py` (178) read_frames_pyav, main - Out-of-process MatAnyone-E worker for SparkyEdit rotoscoping.
- `sam_mt_worker.py` (368) main
