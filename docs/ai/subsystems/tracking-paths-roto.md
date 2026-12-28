# Tracking, motion paths, rotoscoping

- **Tracking** (`Features/Tracking/`, panel `Features/Panels/TrackPanel`): `TrackingSession` follows a marker through a `TrackRange`; `PointTrackJob` copies what it needs from the model so it runs on any thread; `NativeTracker` -> native tracker. Results are `TrackAsset`s in `TrackLibrary` (saved with the project). `TrackBaker` / `TrackOffset` turn tracks into additive Position offsets; `TrackLinks` applies to clips; camera solving: `CameraPath`, `CameraSolution`, `CameraTrackBuilder`, `GroundTexture`, `SolvedScene`.
- **Motion paths** (`Features/Paths/`): `MotionPath` (knots with bezier handles), `PathSampler` (by distance), `PathBaker` / `PathAttach` write Position (and Rotation) keyframes on the Transform effect; the clip does not remember the path. Editing UI: `PathEditor`, `PathOverlay`, `PathOverlay3D`.
- **Roto** (`Features/Panels/RotoPanel/`): built-in cutout effect `RotoMask` (DefId `fx.__roto`), `RotoSession` (tracking runs), `RotoFlow`, `RotoSegmenter` / `SmartBrushSolver` (smart brush), `SamMtClient` + `sam_mt_worker.py` (SAM-MT), `MatAnyoneEClient` + `matanyone_e_worker.py` + `RotoMatteStore` (soft alpha video matting).
Units: Position values are percent of the canvas, Y down, Z in scene units.
Python references and tests: `tests/test_contentmotion.py`, `tests/test_motion.py`, `Dev/Reference/`.
