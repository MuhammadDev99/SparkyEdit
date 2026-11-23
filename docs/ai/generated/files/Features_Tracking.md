# Features/Tracking (generated file list)

## Features/Tracking/
- `CameraPath.cs` (248) CameraPath, CameraLinks - The solved camera of a video, kept inside a TrackAsset (a "camera track"): one camera per CLIP-LOCAL frame of the tracked clip, as the camera solver gave it (see CameraSolution: Xcamera = R * Xworld + t , camera x right,
- `CameraSolution.cs` (44) CameraSolution - The camera of every frame of a clip.
- `CameraTrackBuilder.cs` (185) CameraBuildResult, CameraTrackBuilder - What making the camera clip did.
- `GroundTexture.cs` (70) GroundTexture - What the GROUND of a solved video looks like, seen from above: a grid of cells on the plane Y = 0 of the solved world (metres), each holding the brightness of the real ground there.
- `NativeTracker.cs` (157) TkOptions, TkRoi, TkInitInfo, TkResult, NativeTracker : IDisposable - Options of the point tracker (see Tracker.h).
- `PointTrack.cs` (135) SampleState : byte, PointTrack
- `PointTrackJob.cs` (599) PointTrackRequest, PointTrackJob - Everything the analysis needs, copied out of the editor model so it can run on any thread while the user keeps editing.
- `SolvedScene.cs` (30) SolvedScene - Questions about a video that has a solved camera track.
- `TrackAsset.cs` (202) TrackFootageInfo, TrackAsset - Where the pictures behind a track come from: the video asset the point was tracked on, and which moment of that video each sample belongs to (moment of sample n = StartSeconds + n * SecondsPerFrame; a reversed or sped up
- `TrackBaker.cs` (280) BakeOptions, BakeResult, TransformSample, TrackBaker
- `TrackLibrary.cs` (132) TrackLibrary - The tracks of the project, shown as cards in the Track panel and saved with the project.
- `TrackLinkCommands.cs` (52) TrackLinkCommands - What the UI does with a track: drop it on a clip, or apply it to the selection.
- `TrackLinks.cs` (308) TrackApplyResult, TrackLinks, TrackLinkSync - What dropping a track on clips did.
- `TrackOffset.cs` (331) TrackOffset - Additive tracking: how far the tracked point has moved since the clip's first tracked frame, in Position units (percent of the canvas), ADDED to the clip's own Position whenever the clip is drawn (Param).
- `TrackSpace.cs` (138) TrackSpace - Moments of a video FILE (source seconds) against frames of a CLIP that shows it.
- `TrackingSession.cs` (1577) TrackRange, TrackingSession, TrackPoint - Which frames Track follows the marker through.
