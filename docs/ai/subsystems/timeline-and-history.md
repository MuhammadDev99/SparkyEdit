# Timeline model, edit operations, undo

**Where:** `Features/Panels/TimelinePanel/` (161 files, 47.7k lines, the largest module).
- `Blueprint/` (UI contracts): `Command.cs` (`IClipCommands`, `ITrackCommands`, ...), `Session.cs` (drag / resize / scrub sessions), `Hover.cs`, `TimelineTool.cs`.
- `Core/Blueprint/` (model contracts): `Timeline.cs`, `Clip.cs`, `Track.cs`, `Transition.cs`, `Marker.cs`, `Effects.cs` (2.4k lines: `ParamDef`, `EffectDef`, `EffectRegistry`, `ClipEffects`), `History.cs`, `KeyAggregation.cs`.
- `Core/`: `Engine.cs` (`TimelineEditor`, `Track(...)` scope), `ChangeTracker.cs`, `History.cs`, `Operations/{Clip,Timeline,...}/` (`ClipOperations` is one partial class split into Add, Move, Resize, Split, RippleEdit, Rolling, Slide, Slip, Nesting, ...).
- `Features/`: UI. `Features/Timeline/` canvas + input + `TimelineSceneBuilder`; `Features/Effect/Effect.Commands.cs`; clip / marker option windows.
- `Managers/`: `PlaybackManager` (play state, playhead; feeds the pipeline), `SyncManager` (refreshes UI from `StateChange`).
- `Timeline.Context.cs`: `TimelineContext.Instance`, the one place the panel's services are reached from.

**Flow:** UI command -> operation in `Core/Operations` inside `TimelineEditor.Track(...)` -> `ChangeTracker` collects Before/After -> one `HistoryEntry` -> `StateChange` -> `SyncManager` refreshes views.

**Adding an edit operation:** declare it on the interface in `Core/Blueprint/*.cs`, implement it in `Core/Operations/<Entity>/`, expose it through the matching `I*Commands` in `Blueprint/Command.cs` and its implementation under `Features/`, then bind input. Wrap model changes in a tracked scope. If it adds saved state, add it to `ClipData` etc. (history snapshots) AND the save DTOs.

**Traps**
- Tracks are index based and pruned automatically; never hold a `Track` across an edit.
- Selection is not history. Do not store it in snapshots.
- Clips: `Id`, `LinkId` (audio-video link), `GroupId`; sequences/nesting have `MakeSequencesUnique`.
- Shared transform (`SharedTransformAsset`, asset panel): ONE movement (Transform effect: position, rotation, scale, anchor = pivot) that clips point at with `Clip.SharedTransform` (at most one; not `GroupId`, which only means "selected together"). Its keys are in frames of the TIMELINE, not clip-local. Edit it only through `SharedTransforms` (`Core/Operations/SharedTransform/Main.cs`: one undo step each; `PreviewParams` / `EndPreview` show a drag without a step); the script API is `Sparky.SharedTransforms`. A save carries it as an asset (file version 12, `sharedEffects`) and each clip stores `sharedTransformId`.
- `ClipEffects` is immutable and compared structurally: replace it, do not mutate.

**Verify:** `--scene-test`, `--easing-test` (maths), `--timeline-fuzz-test`, `--shared-transform-test` (shared transforms: render, drag math, undo, script API, save); `Dev/TimelineCoreTest.cs`; build with `python run.py --no-run`.
