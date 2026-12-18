# Features/Panels/ScriptPanel (generated file list)

## Features/Panels/ScriptPanel/Ai/
- `AiAssistant.cs` (81) AiAssistant - The "describe an edit, get a script" loop.
- `AiClient.cs` (119) AiMessage, AiClient
- `AiSettings.cs` (70) AiProvider, AiSettings

## Features/Panels/ScriptPanel/Api/
- `AssetHandle.cs` (78) AssetHandle - A media file, text, 3D shape or sequence in the project's asset pool (the asset panel).
- `AssetsApi.cs` (120) AssetsApi - The project's asset pool (the asset panel).
- `AudioBeatsApi.cs` (61) AudioBeatsApi - Sparky.Audio.Beats(...) : the beats of the timeline's audio for scripts.
- `BeatGrid.cs` (197) BeatSpan, BeatGrid - One stretch between two chosen beats: what a cut-on-the-beat montage places a clip into.
- `ClipHandle.cs` (548) ClipHandle - One clip on the timeline.
- `Describer.cs` (301) Describer - Text for the AI: Project is "what is in the project right now", Catalog is "what exists that I can use".
- `Easing.cs` (188) EaseSpec, Easing - One named easing: a function from time progress (0..1) to value progress, and whether it can be a plain SpeedCurve or has to be BAKED into extra keyframes.
- `EffectHandle.Easing.cs` (189) EffectHandle - Easing for scripts: Animate (two keys and an ease in one call), Ease (the ease of a segment that is already keyed), EaseAll (every segment of a parameter).
- `EffectHandle.Keys.cs` (63) EffectHandle - Stage 4: writing a whole polyline of keys in ONE trip to the UI thread (a shake is 5 to 30 keys; one Key call each would be 5 to 30 trips).
- `EffectHandle.cs` (357) EffectHandle - One effect on one clip ("transform", "opacity", "volume", "text", or a shader effect such as "blur").
- `EffectsApi.cs` (70) EffectsApi - Things that are not a single parameter of a single effect.
- `ExportApi.cs` (82) ExportApi - Writes audio out of the project.
- `MarkersApi.cs` (62) MarkerHandle, MarkersApi - A marker on the timeline ruler.
- `MotionApi.cs` (314) MotionApi - Sparky.Motion : ready-made animation moves.
- `MotionMath.cs` (365) MotionMove, MotionSet, MotionRun, MotionPlan, MotionException : ArgumentException(message), MotionMath - An eased move of one parameter, written with EffectHandle.Animate .
- `RecipesApi.cs` (157) RecipesApi - Stage 09: ready-made looks that need several steps, each ONE undo step.
- `SharedTransformsApi.cs` (179) SharedTransformsApi, SharedTransformHandle - Shared transforms (the asset panel's "Shared Transform"): ONE movement (position, rotation, scale, pivot) that any number of clips share, while each clip keeps its own layer height, blend mode, trim and own animation.
- `SparkyApi.cs` (163) SparkyApi, ScriptGlobals, ApiUtil - The object a script talks to: Sparky.Timeline , Sparky.Assets , Sparky.Effects , Sparky.Transitions , Sparky.Markers , Sparky.Tracks , Sparky.Motion , Sparky.Audio .
- `TimelineApi.cs` (403) TimelineApi - The active timeline: read it, add clips, cut, delete.
- `TrackSummary.cs` (61) TrackSummary - What clip.TrackPoint(...) found: how many frames the point was followed, where it was lost, and what was written to the pinned clip.
- `TracksApi.cs` (38) TracksApi - Track switches. Tracks are numbered from 0 (T1, the bottom) upward; a track exists once a clip needs it.
- `TransitionHandle.cs` (73) TransitionHandle - A transition on the timeline: "Between" two touching clips, or a "Head" (start of a clip) / "Tail" (end of a clip).
- `TransitionsApi.cs` (192) TransitionsApi - Transitions: Between two touching clips, or fade a single clip in/out with In / Out .
- `Ui.cs` (67) Ui - Scripts run on a background thread; the editor model (TimelineEditor, the asset pool, ChangeTracker) must only be touched on the UI thread.

## Features/Panels/ScriptPanel/Docs/
- `ScriptGuide.cs` (452) ScriptGuide - The AI guide (same text as ScriptGuide.md): sent to the model with every request.

## Features/Panels/ScriptPanel/Host/
- `ScriptGuard.cs` (109) ScriptGuard - A guard rail, NOT a sandbox: after compiling, every name the script uses is resolved and checked against a deny list (file system, processes, network, reflection, native interop) and against the editor's own internals (o
- `ScriptHost.cs` (267) ScriptRunResult, ScriptHost - What one script run did.

## Features/Panels/ScriptPanel/View/
- `ScriptPanelControl.cs` (376) ScriptPanelControl : Grid - The Script tab: a request box (the AI writes the script), the script editor, the output and the buttons.
