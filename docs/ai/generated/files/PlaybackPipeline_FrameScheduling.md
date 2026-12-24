# PlaybackPipeline/FrameScheduling (generated file list)

## PlaybackPipeline/FrameScheduling/
- `ClipResolver.cs` (626) TransitionPhase, ResolvedLayer, ParentClip, NestedAdjustment, ResolveResult, ClipResolver - Where a clip is inside a transition at one frame.
- `DepthMeshSource.cs` (167) DepthMeshSource - Stage 10: the depth of a clip's SOURCE as CPU numbers, for the depth mesh grid (see DepthMeshBuilder).
- `LayerDecoder.cs` (1018) CustomClipRequest, LayerSource, DecodeSummary, LayerDecoder, AuxHints
- `PlaybackEngine.cs` (669) PlannedFrame, PresentInfo, PlaybackEngine : IDisposable - One future timeline frame, fully worked out on the UI thread: what to draw (Scene) and what to decode for it.
- `PreviewWorker.cs` (219) PreviewRequest, PreviewOutcome, PreviewWorker : IDisposable - What the viewer wants on screen: every layer of one frame.
- `ProjectPlan.cs` (117) ProjectPlan - Everything needed to draw ONE picture of a project clip (an isolated timeline played like a video), copied out of the editor on the UI thread like the rest of LayerSource: the inner timeline resolved as its OWN root (so 
- `TimelinePrewarmer.cs` (326) TimelinePrewarmer : IDisposable - Background pre-warmer for paused / scrubbing / seeking timeline navigation: 1.
