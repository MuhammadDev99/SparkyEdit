# Module dependencies (generated)

`A -> B (n)`: code in A refers to namespaces owned by B, n times (`using` lines + fully qualified names). Heuristic: it shows direction and weight, not exact call counts. Modules with a high 'used by' total are the ones where a change ripples. Types in a namespace that several modules share (listed at the bottom, e.g. plain `SparkyEdit`) cannot be attributed and are left out, so some real couplings are missing.

## Most depended-on modules

- `Features/Panels/TimelinePanel`: 690 references
- `Features/Panels/AssetPanel`: 444 references
- `PlaybackPipeline/SceneComposition`: 234 references
- `Features/Panels/EffectsPanel`: 117 references
- `Features/Panels/RotoPanel`: 114 references
- `Features/Tracking`: 82 references
- `PlaybackPipeline/GpuRendering`: 68 references
- `Features/Paths`: 66 references
- `Features/Shared`: 64 references
- `Features/Panels/TransitionsPanel`: 55 references
- `Features/Panels/ViewerPanel`: 54 references
- `PlaybackPipeline/FrameScheduling`: 51 references
- `PlaybackPipeline/VideoAndImageDecoding`: 43 references
- `PlaybackPipeline/AudioOutput`: 36 references
- `Features/Panels/ScriptPanel`: 35 references

## Per module: what it uses

- `(root)` -> `Dev/SelfTests` (26), `Features/Panels/TimelinePanel` (12), `PlaybackPipeline/VideoAndImageDecoding` (5), `Features/Panels/EffectControlsPanel` (3), `PlaybackPipeline/SceneComposition` (2), `Features/Panels/TransitionsPanel` (2), `Features/Panels/EffectsPanel` (2), `Features/Panels/AssetPanel` (2), `Features/Panels/VocalIsolatorPanel` (1), `Features/Panels/ViewerPanel` (1)
- `Dev/Logger` -> `Features/Panels/TimelinePanel` (2), `Features/Panels/EffectsPanel` (2)
- `Dev/SelfTests` -> `Features/Paths` (56), `Features/Panels/TimelinePanel` (14), `Features/Panels/EffectsPanel` (11), `Features/Panels/AssetPanel` (10), `PlaybackPipeline/SceneComposition` (8), `Features/Mcp` (8), `PlaybackPipeline/VideoAndImageDecoding` (6), `PlaybackPipeline/FrameScheduling` (6), `Features/Panels/TransitionsPanel` (6), `Features/Panels/ScriptPanel` (6)
- `Features/Mcp` -> `Features/Panels/TimelinePanel` (77), `Features/Panels/AssetPanel` (28), `Features/Panels/ScriptPanel` (27), `PlaybackPipeline/SceneComposition` (17), `Features/Panels/EffectsPanel` (12), `PlaybackPipeline/AudioOutput` (6), `Features/Panels/ViewerPanel` (4), `Features/Panels/TtsPanel` (4), `PlaybackPipeline/GpuRendering` (2), `PlaybackPipeline/FrameScheduling` (2)
- `Features/Panels/AiModels` -> `Features/Panels/RecordPanel` (2)
- `Features/Panels/AssetPanel` -> `Features/Panels/TimelinePanel` (72), `Features/Panels/RotoPanel` (19), `PlaybackPipeline/SceneComposition` (16), `Features/Tracking` (9), `Features/Panels/TrackPanel` (9), `Features/Panels/DepthPanel` (9), `Features/Panels/TranscribePanel` (5), `PlaybackPipeline/GpuRendering` (3), `PlaybackPipeline/VideoAndImageDecoding` (2), `Features/Panels/ViewerPanel` (2)
- `Features/Panels/DepthPanel` -> `Features/Panels/TimelinePanel` (18), `Features/Panels/TtsPanel` (6), `Features/Panels/AssetPanel` (6), `Features/Panels/AiModels` (4), `PlaybackPipeline/FrameScheduling` (2), `Features/Shared` (2), `Features/Panels/RecordPanel` (2)
- `Features/Panels/EffectControlsPanel` -> `Features/Panels/TimelinePanel` (38), `Features/Shared` (14), `Features/Panels/AssetPanel` (13), `Features/Panels/EffectsPanel` (7), `Features/Panels/ViewerPanel` (4), `PlaybackPipeline/SceneComposition` (2)
- `Features/Panels/EffectsPanel` -> `Features/Shared` (12), `Features/Panels/TimelinePanel` (10), `Features/Panels/RotoPanel` (8), `PlaybackPipeline/AudioOutput` (4), `Features/Panels/AssetPanel` (4), `PlaybackPipeline/VideoAndImageDecoding` (2), `PlaybackPipeline/SceneComposition` (2), `PlaybackPipeline/GpuRendering` (2), `Features/Panels/TextEffectsPanel` (2), `Features/Mcp` (2)
- `Features/Panels/FontsPanel` -> `Features/Panels/AssetPanel` (1)
- `Features/Panels/ImageGenPanel` -> `Features/Panels/TtsPanel` (4), `Features/Panels/TimelinePanel` (4), `Features/Panels/AssetPanel` (4), `Features/Panels/AiModels` (4), `Features/Panels/RecordPanel` (2)
- `Features/Panels/ParticlePanel` -> `PlaybackPipeline/SceneComposition` (8), `Features/Panels/AssetPanel` (8), `Features/Panels/TimelinePanel` (2)
- `Features/Panels/RecordPanel` -> `Features/Panels/TimelinePanel` (4), `Features/Panels/AssetPanel` (4)
- `Features/Panels/RotoPanel` -> `Features/Panels/TimelinePanel` (17), `Features/Tracking` (9), `Features/Panels/EffectsPanel` (8), `Features/Panels/AiModels` (4), `PlaybackPipeline/FrameScheduling` (3), `PlaybackPipeline/SceneComposition` (2), `Features/Shared` (2), `Features/Panels/ViewerPanel` (2), `Features/Panels/TrackPanel` (2), `Features/Panels/RecordPanel` (2)
- `Features/Panels/SceneViewerPanel` -> `Features/Panels/TimelinePanel` (45), `PlaybackPipeline/SceneComposition` (26), `Features/Panels/ViewerPanel` (26), `PlaybackPipeline/GpuRendering` (20), `Features/Panels/AssetPanel` (8), `Features/Paths` (6), `PlaybackPipeline/FrameScheduling` (4), `Features/Tracking` (2), `Dev/Perf` (1)
- `Features/Panels/ScriptPanel` -> `Features/Panels/TimelinePanel` (54), `Features/Panels/AssetPanel` (20), `PlaybackPipeline/SceneComposition` (9), `Features/Panels/EffectsPanel` (8), `Features/Panels/TransitionsPanel` (6), `Features/Panels/TextEffectsPanel` (6), `Features/Mcp` (6), `Features/Tracking` (4), `PlaybackPipeline/AudioOutput` (2), `Features/Panels/TransitionControlsPanel` (2)
- `Features/Panels/SilencePanel` -> `Features/Panels/TimelinePanel` (14), `PlaybackPipeline/AudioOutput` (4), `Features/Shared` (2), `Features/Panels/TtsPanel` (2), `Features/Panels/RecordPanel` (2), `Features/Panels/AssetPanel` (2)
- `Features/Panels/TextEffectsPanel` -> `Features/Panels/TimelinePanel` (10), `Features/Panels/AssetPanel` (6), `Features/Shared` (3), `Features/Panels/TransitionsPanel` (1)
- `Features/Panels/TimelinePanel` -> `Features/Panels/AssetPanel` (118), `PlaybackPipeline/SceneComposition` (25), `Features/Panels/EffectsPanel` (21), `Features/Shared` (11), `Features/Panels/TextEffectsPanel` (11), `Features/Tracking` (8), `Features/Panels/RotoPanel` (8), `PlaybackPipeline/AudioOutput` (6), `Features/Panels/TransitionsPanel` (6), `Features/Panels/TransitionControlsPanel` (4)
- `Features/Panels/TrackPanel` -> `Features/Panels/TimelinePanel` (16), `Features/Tracking` (10), `Features/Panels/RecordPanel` (4), `Features/Panels/AssetPanel` (3), `Features/Panels/TransitionControlsPanel` (2)
- `Features/Panels/TranscribePanel` -> `Features/Panels/TimelinePanel` (20), `Features/Panels/AssetPanel` (11), `Features/Panels/TtsPanel` (8), `Features/Shared` (4), `Features/Panels/RecordPanel` (4), `Features/Panels/AiModels` (4), `PlaybackPipeline/AudioOutput` (2), `Features/Panels/EffectControlsPanel` (2)
- `Features/Panels/TransitionControlsPanel` -> `Features/Panels/TimelinePanel` (10), `Features/Panels/AssetPanel` (8), `Features/Panels/TransitionsPanel` (6), `Features/Shared` (2), `Features/Panels/EffectControlsPanel` (2)
- `Features/Panels/TransitionsPanel` -> `Features/Shared` (10), `Features/Panels/TimelinePanel` (10), `Features/Panels/AssetPanel` (8), `PlaybackPipeline/SceneComposition` (4), `Features/Panels/TextEffectsPanel` (3), `PlaybackPipeline/VideoAndImageDecoding` (2), `PlaybackPipeline/GpuRendering` (2), `PlaybackPipeline/FrameScheduling` (2), `Features/Panels/EffectsPanel` (2), `Features/Mcp` (2)
- `Features/Panels/TtsPanel` -> `Features/Panels/AssetPanel` (8), `Features/Panels/TimelinePanel` (6), `Features/Panels/RecordPanel` (4), `Features/Panels/AiModels` (4), `Features/Panels/TransitionControlsPanel` (2)
- `Features/Panels/ViewerPanel` -> `Features/Panels/RotoPanel` (56), `Features/Panels/TimelinePanel` (50), `Features/Panels/AssetPanel` (36), `PlaybackPipeline/SceneComposition` (26), `PlaybackPipeline/GpuRendering` (20), `Features/Panels/EffectsPanel` (11), `PlaybackPipeline/FrameScheduling` (10), `Features/Tracking` (10), `Features/Panels/SceneViewerPanel` (10), `PlaybackPipeline/VideoAndImageDecoding` (8)
- `Features/Panels/VocalIsolatorPanel` -> `Features/Panels/TimelinePanel` (16), `Features/Panels/TtsPanel` (6), `Features/Panels/AssetPanel` (4), `Features/Panels/AiModels` (4), `PlaybackPipeline/AudioOutput` (2), `Features/Shared` (2), `Features/Panels/RecordPanel` (2)
- `Features/Paths` -> `Features/Panels/TimelinePanel` (24), `PlaybackPipeline/SceneComposition` (12), `PlaybackPipeline/GpuRendering` (4)
- `Features/Shared` -> `Features/Panels/AssetPanel` (36), `Features/Panels/TimelinePanel` (30), `Features/Tracking` (23), `Features/Panels/TransitionsPanel` (16), `Features/Panels/RotoPanel` (14), `Features/Panels/TransitionControlsPanel` (7), `Features/Panels/EffectsPanel` (6), `PlaybackPipeline/SceneComposition` (3), `Features/Panels/EffectControlsPanel` (3), `Features/Mcp` (2)
- `Features/Tracking` -> `Features/Panels/TimelinePanel` (39), `Features/Panels/AssetPanel` (15), `PlaybackPipeline/SceneComposition` (9), `PlaybackPipeline/FrameScheduling` (8), `PlaybackPipeline/VideoAndImageDecoding` (2)
- `Features/Windows` -> `Features/Panels/TimelinePanel` (30), `Features/Panels/AssetPanel` (22), `Features/Panels/ViewerPanel` (6), `PlaybackPipeline/AudioOutput` (4), `Features/Panels/EffectControlsPanel` (4), `PlaybackPipeline/SceneComposition` (2), `PlaybackPipeline/GpuRendering` (2), `PlaybackPipeline/FrameScheduling` (2)
- `PlaybackPipeline/AudioOutput` -> `PlaybackPipeline/SceneComposition` (17), `Features/Panels/TimelinePanel` (12), `Features/Panels/AssetPanel` (6), `PlaybackPipeline/FrameScheduling` (2), `Features/Panels/TransitionsPanel` (2), `Features/Panels/EffectsPanel` (2)
- `PlaybackPipeline/FrameScheduling` -> `Features/Panels/AssetPanel` (23), `PlaybackPipeline/SceneComposition` (14), `Features/Panels/TimelinePanel` (13), `PlaybackPipeline/VideoAndImageDecoding` (9), `PlaybackPipeline/GpuRendering` (8), `Features/Panels/DepthPanel` (8), `Features/Panels/ViewerPanel` (6), `Features/Panels/TransitionsPanel` (2), `Features/Panels/TransitionControlsPanel` (2), `Features/Panels/EffectsPanel` (1)
- `PlaybackPipeline/GpuRendering` -> `PlaybackPipeline/SceneComposition` (24), `Features/Panels/AssetPanel` (10), `Features/Panels/EffectsPanel` (6), `PlaybackPipeline/VideoAndImageDecoding` (4), `PlaybackPipeline/FrameScheduling` (4), `Features/Panels/TransitionsPanel` (4), `Features/Mcp` (3), `Features/Panels/TimelinePanel` (2), `Features/Panels/RotoPanel` (1)
- `PlaybackPipeline/Physics` -> `Features/Panels/TimelinePanel` (5), `PlaybackPipeline/SceneComposition` (2), `Features/Panels/EffectsPanel` (2), `Features/Panels/AssetPanel` (2), `Features/Tracking` (1)
- `PlaybackPipeline/SceneComposition` -> `Features/Panels/TimelinePanel` (14), `Features/Panels/EffectsPanel` (14), `Features/Panels/AssetPanel` (13), `Features/Panels/RotoPanel` (7), `Features/Tracking` (6), `PlaybackPipeline/FrameScheduling` (4), `PlaybackPipeline/VideoAndImageDecoding` (2), `PlaybackPipeline/Physics` (2), `Features/Paths` (2)
- `PlaybackPipeline/VideoAndImageDecoding` -> `PlaybackPipeline/SceneComposition` (4), `PlaybackPipeline/GpuRendering` (4), `Features/Panels/AssetPanel` (3), `PlaybackPipeline/FrameScheduling` (2)

## Namespace -> module (namespaces owned by one module)

- `SparkyEdit.AiModels` -> `Features/Panels/AiModels`
- `SparkyEdit.AssetPanel` -> `Features/Panels/AssetPanel`
- `SparkyEdit.DepthPanel` -> `Features/Panels/DepthPanel`
- `SparkyEdit.Dev` -> `Dev`
- `SparkyEdit.Dev.Perf` -> `Dev/Perf`
- `SparkyEdit.Dev.SelfTests` -> `Dev/SelfTests`
- `SparkyEdit.EffectControlsPanel` -> `Features/Panels/EffectControlsPanel`
- `SparkyEdit.EffectsPanel` -> `Features/Panels/EffectsPanel`
- `SparkyEdit.Features.Cursors` -> `Features/Shared`
- `SparkyEdit.FontsPanel` -> `Features/Panels/FontsPanel`
- `SparkyEdit.Helpers` -> `Features/Shared`
- `SparkyEdit.ImageGenPanel` -> `Features/Panels/ImageGenPanel`
- `SparkyEdit.Limits` -> `Blueprint`
- `SparkyEdit.Mcp` -> `Features/Mcp`
- `SparkyEdit.Mcp.Creator` -> `Features/Mcp`
- `SparkyEdit.ParticlePanel` -> `Features/Panels/ParticlePanel`
- `SparkyEdit.Paths` -> `Features/Paths`
- `SparkyEdit.PlaybackPipeline.AudioOutput` -> `PlaybackPipeline/AudioOutput`
- `SparkyEdit.PlaybackPipeline.FrameScheduling` -> `PlaybackPipeline/FrameScheduling`
- `SparkyEdit.PlaybackPipeline.GpuRendering` -> `PlaybackPipeline/GpuRendering`
- `SparkyEdit.PlaybackPipeline.Physics` -> `PlaybackPipeline/Physics`
- `SparkyEdit.PlaybackPipeline.SceneComposition` -> `PlaybackPipeline/SceneComposition`
- `SparkyEdit.PlaybackPipeline.VideoAndImageDecoding` -> `PlaybackPipeline/VideoAndImageDecoding`
- `SparkyEdit.RecordPanel` -> `Features/Panels/RecordPanel`
- `SparkyEdit.RotoPanel` -> `Features/Panels/RotoPanel`
- `SparkyEdit.SceneTransitions` -> `PlaybackPipeline/SceneComposition`
- `SparkyEdit.SceneViewerPanel` -> `Features/Panels/SceneViewerPanel`
- `SparkyEdit.ScriptPanel` -> `Features/Panels/ScriptPanel`
- `SparkyEdit.ScriptPanel.Api` -> `Features/Panels/ScriptPanel`
- `SparkyEdit.SilencePanel` -> `Features/Panels/SilencePanel`
- `SparkyEdit.TextEffectsPanel` -> `Features/Panels/TextEffectsPanel`
- `SparkyEdit.TimelinePanel` -> `Features/Panels/TimelinePanel`
- `SparkyEdit.TimelinePanel.Core` -> `Features/Panels/TimelinePanel`
- `SparkyEdit.TimelinePanel.Core.Dev` -> `Features/Panels/TimelinePanel`
- `SparkyEdit.TimelinePanel.Features` -> `Features/Panels/TimelinePanel`
- `SparkyEdit.TimelinePanel.Helpers` -> `Features/Panels/TimelinePanel`
- `SparkyEdit.TrackPanel` -> `Features/Panels/TrackPanel`
- `SparkyEdit.Tracking` -> `Features/Tracking`
- `SparkyEdit.TranscribePanel` -> `Features/Panels/TranscribePanel`
- `SparkyEdit.TransitionControlsPanel` -> `Features/Panels/TransitionControlsPanel`
- `SparkyEdit.TransitionsPanel` -> `Features/Panels/TransitionsPanel`
- `SparkyEdit.TtsPanel` -> `Features/Panels/TtsPanel`
- `SparkyEdit.ViewerPanel` -> `Features/Panels/ViewerPanel`
- `SparkyEdit.VocalIsolatorPanel` -> `Features/Panels/VocalIsolatorPanel`

## Shared namespaces (declared by several modules, so NOT a reliable module signal; excluded from the edges above)

- `SparkyEdit`: `(root)` (6), `Features/Shared` (6), `Dev/Logger` (5), `Blueprint` (3), `Features/Panels/TimelinePanel` (2), `Dev` (1)
- `SparkyEdit.Features`: `Features/Shared` (42), `Features/Windows` (29), `Features/Panels/FontsPanel` (4), `Dev/Logger` (1)
- `SparkyEdit.Themes`: `(root)` (1), `Features/Shared` (1)
