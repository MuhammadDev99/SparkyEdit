# Module dependencies (generated)

`A -> B (n)`: code in A refers to namespaces owned by B, n times (`using` lines + fully qualified names). Heuristic: it shows direction and weight, not exact call counts. Modules with a high 'used by' total are the ones where a change ripples. Types in a namespace that several modules share (listed at the bottom, e.g. plain `SparkyEdit`) cannot be attributed and are left out, so some real couplings are missing.

## Most depended-on modules

- `Features/Panels/TimelinePanel`: 888 references
- `Features/Panels/AssetPanel`: 619 references
- `PlaybackPipeline/SceneComposition`: 301 references
- `Features/Panels/EffectsPanel`: 160 references
- `Features/Panels/RotoPanel`: 126 references
- `Features/Tracking`: 88 references
- `PlaybackPipeline/GpuRendering`: 72 references
- `Features/Shared`: 70 references
- `Dev/SelfTests`: 69 references
- `Features/Paths`: 68 references
- `Features/Panels/EffectControlsPanel`: 65 references
- `PlaybackPipeline/AudioOutput`: 65 references
- `PlaybackPipeline/FrameScheduling`: 63 references
- `Features/Panels/ViewerPanel`: 62 references
- `PlaybackPipeline/VideoAndImageDecoding`: 60 references

## Per module: what it uses

- `(root)` -> `Dev/SelfTests` (68), `Features/Panels/EffectControlsPanel` (32), `Features/Panels/TimelinePanel` (12), `PlaybackPipeline/VideoAndImageDecoding` (5), `Features/Panels/AssetPanel` (3), `PlaybackPipeline/SceneComposition` (2), `Features/Panels/TransitionsPanel` (2), `Features/Panels/SceneViewerPanel` (2), `Features/Panels/EffectsPanel` (2), `Features/Panels/WebImagesPanel` (1)
- `Dev` -> `PlaybackPipeline/VideoAndImageDecoding` (2), `Features/Panels/AssetPanel` (2)
- `Dev/DevPanel` -> `Features/Panels/TimelinePanel` (6), `PlaybackPipeline/VideoAndImageDecoding` (3), `Features/Mcp` (2)
- `Dev/Logger` -> `Features/Panels/TimelinePanel` (2), `Features/Panels/EffectsPanel` (2)
- `Dev/SelfTests` -> `Features/Paths` (56), `Features/Panels/TimelinePanel` (50), `Features/Panels/AssetPanel` (38), `PlaybackPipeline/SceneComposition` (37), `Features/Panels/EffectsPanel` (26), `Features/Panels/ScriptPanel` (14), `Features/Mcp` (14), `PlaybackPipeline/FrameScheduling` (12), `PlaybackPipeline/AudioOutput` (10), `PlaybackPipeline/VideoAndImageDecoding` (8)
- `Features/Mcp` -> `Features/Panels/TimelinePanel` (122), `Features/Panels/AssetPanel` (39), `Features/Panels/ScriptPanel` (33), `PlaybackPipeline/SceneComposition` (23), `Features/Panels/EffectsPanel` (14), `Features/Panels/ViewerPanel` (8), `PlaybackPipeline/AudioOutput` (6), `Features/Panels/EffectControlsPanel` (6), `PlaybackPipeline/GpuRendering` (4), `PlaybackPipeline/FrameScheduling` (4)
- `Features/Panels/AiModels` -> `Features/Panels/RecordPanel` (2)
- `Features/Panels/AssetPanel` -> `Features/Panels/TimelinePanel` (89), `Features/Panels/RotoPanel` (19), `PlaybackPipeline/SceneComposition` (18), `Features/Tracking` (9), `Features/Panels/TrackPanel` (9), `Features/Panels/DepthPanel` (9), `Features/Panels/TranscribePanel` (5), `PlaybackPipeline/GpuRendering` (3), `PlaybackPipeline/VideoAndImageDecoding` (2), `PlaybackPipeline/AudioOutput` (2)
- `Features/Panels/CustomElementsPanel` -> `Features/Panels/AssetPanel` (6), `Features/Panels/TimelinePanel` (1)
- `Features/Panels/DepthPanel` -> `Features/Panels/TimelinePanel` (18), `Features/Panels/TtsPanel` (6), `Features/Panels/AssetPanel` (6), `Features/Panels/AiModels` (4), `PlaybackPipeline/FrameScheduling` (2), `Features/Shared` (2), `Features/Panels/RecordPanel` (2)
- `Features/Panels/EffectControlsPanel` -> `Features/Panels/TimelinePanel` (69), `Features/Panels/AssetPanel` (22), `Features/Panels/EffectsPanel` (17), `Features/Shared` (16), `PlaybackPipeline/SceneComposition` (6), `Features/Panels/ViewerPanel` (4)
- `Features/Panels/EffectsPanel` -> `Features/Panels/TimelinePanel` (17), `Features/Shared` (12), `Features/Panels/RotoPanel` (9), `PlaybackPipeline/AudioOutput` (4), `Features/Panels/AssetPanel` (4), `PlaybackPipeline/VideoAndImageDecoding` (2), `PlaybackPipeline/SceneComposition` (2), `PlaybackPipeline/GpuRendering` (2), `Features/Panels/TextEffectsPanel` (2), `Features/Mcp` (2)
- `Features/Panels/FontsPanel` -> `Features/Panels/AssetPanel` (1)
- `Features/Panels/ImageGenPanel` -> `Features/Panels/TtsPanel` (4), `Features/Panels/TimelinePanel` (4), `Features/Panels/AssetPanel` (4), `Features/Panels/AiModels` (4), `Features/Panels/RecordPanel` (2)
- `Features/Panels/MaterialsPanel` -> `Features/Panels/TimelinePanel` (3), `Features/Panels/AssetPanel` (3), `Features/Panels/EffectControlsPanel` (2)
- `Features/Panels/ParticlePanel` -> `PlaybackPipeline/SceneComposition` (8), `Features/Panels/AssetPanel` (8), `Features/Panels/TimelinePanel` (2)
- `Features/Panels/RecordPanel` -> `PlaybackPipeline/AudioOutput` (7), `Features/Panels/TimelinePanel` (4), `Features/Panels/AssetPanel` (4)
- `Features/Panels/RotoPanel` -> `Features/Panels/TimelinePanel` (17), `Features/Tracking` (9), `Features/Panels/EffectsPanel` (8), `Features/Panels/AiModels` (6), `PlaybackPipeline/FrameScheduling` (5), `PlaybackPipeline/VideoAndImageDecoding` (2), `PlaybackPipeline/SceneComposition` (2), `Features/Shared` (2), `Features/Panels/ViewerPanel` (2), `Features/Panels/TrackPanel` (2)
- `Features/Panels/SceneViewerPanel` -> `Features/Panels/TimelinePanel` (45), `PlaybackPipeline/SceneComposition` (26), `Features/Panels/ViewerPanel` (26), `PlaybackPipeline/GpuRendering` (20), `Features/Panels/AssetPanel` (8), `Features/Paths` (6), `PlaybackPipeline/FrameScheduling` (4), `PlaybackPipeline/VideoAndImageDecoding` (2), `Features/Tracking` (2), `Dev/Perf` (1)
- `Features/Panels/ScriptPanel` -> `Features/Panels/TimelinePanel` (57), `Features/Panels/AssetPanel` (23), `PlaybackPipeline/SceneComposition` (9), `Features/Panels/EffectsPanel` (8), `Features/Panels/TransitionsPanel` (6), `Features/Panels/TextEffectsPanel` (6), `Features/Mcp` (6), `Features/Tracking` (4), `PlaybackPipeline/AudioOutput` (2), `Features/Panels/TransitionControlsPanel` (2)
- `Features/Panels/SilencePanel` -> `Features/Panels/TimelinePanel` (14), `PlaybackPipeline/AudioOutput` (4), `Features/Panels/AiModels` (4), `Features/Shared` (2), `Features/Panels/TtsPanel` (2), `Features/Panels/TranscribePanel` (2), `Features/Panels/RecordPanel` (2), `Features/Panels/AssetPanel` (2)
- `Features/Panels/SlowMoPanel` -> `Features/Panels/TimelinePanel` (12), `Features/Panels/TtsPanel` (6), `Features/Panels/DepthPanel` (4), `Features/Panels/AiModels` (4), `Features/Shared` (2), `Features/Panels/RecordPanel` (2)
- `Features/Panels/TextEffectsPanel` -> `Features/Panels/TimelinePanel` (10), `Features/Panels/AssetPanel` (6), `Features/Shared` (3), `Features/Panels/TransitionsPanel` (1)
- `Features/Panels/TimelinePanel` -> `Features/Panels/AssetPanel` (184), `Features/Panels/EffectsPanel` (37), `PlaybackPipeline/SceneComposition` (33), `Features/Shared` (13), `Features/Panels/TextEffectsPanel` (11), `Features/Panels/RotoPanel` (10), `Features/Tracking` (9), `PlaybackPipeline/AudioOutput` (8), `Features/Panels/EffectControlsPanel` (8), `Features/Panels/TransitionsPanel` (6)
- `Features/Panels/TrackPanel` -> `Features/Panels/TimelinePanel` (16), `Features/Tracking` (10), `Features/Panels/RecordPanel` (4), `Features/Panels/AssetPanel` (3), `Features/Panels/TransitionControlsPanel` (2)
- `Features/Panels/TranscribePanel` -> `Features/Panels/TimelinePanel` (20), `Features/Panels/AssetPanel` (11), `Features/Panels/TtsPanel` (10), `Features/Shared` (4), `Features/Panels/RecordPanel` (4), `Features/Panels/AiModels` (4), `PlaybackPipeline/AudioOutput` (2), `Features/Panels/EffectControlsPanel` (2)
- `Features/Panels/TransitionControlsPanel` -> `Features/Panels/TimelinePanel` (10), `Features/Panels/AssetPanel` (8), `Features/Panels/TransitionsPanel` (6), `Features/Shared` (2), `Features/Panels/EffectControlsPanel` (2)
- `Features/Panels/TransitionsPanel` -> `Features/Shared` (10), `Features/Panels/TimelinePanel` (10), `Features/Panels/AssetPanel` (8), `PlaybackPipeline/SceneComposition` (4), `Features/Panels/TextEffectsPanel` (3), `PlaybackPipeline/VideoAndImageDecoding` (2), `PlaybackPipeline/GpuRendering` (2), `PlaybackPipeline/FrameScheduling` (2), `Features/Panels/EffectsPanel` (2), `Features/Mcp` (2)
- `Features/Panels/TtsPanel` -> `Features/Panels/AssetPanel` (8), `Features/Panels/TimelinePanel` (6), `PlaybackPipeline/AudioOutput` (4), `Features/Panels/RecordPanel` (4), `Features/Panels/AiModels` (4), `Features/Panels/TransitionControlsPanel` (2)
- `Features/Panels/ViewerPanel` -> `Features/Panels/TimelinePanel` (58), `Features/Panels/RotoPanel` (56), `Features/Panels/AssetPanel` (41), `PlaybackPipeline/SceneComposition` (34), `PlaybackPipeline/GpuRendering` (20), `Features/Panels/SceneViewerPanel` (15), `Features/Panels/EffectsPanel` (11), `PlaybackPipeline/FrameScheduling` (10), `Features/Tracking` (10), `PlaybackPipeline/VideoAndImageDecoding` (9)
- `Features/Panels/VocalIsolatorPanel` -> `Features/Panels/TimelinePanel` (16), `Features/Panels/TtsPanel` (6), `Features/Panels/AssetPanel` (4), `Features/Panels/AiModels` (4), `PlaybackPipeline/AudioOutput` (2), `Features/Shared` (2), `Features/Panels/RecordPanel` (2)
- `Features/Panels/WebImagesPanel` -> `Features/Panels/AssetPanel` (6), `Features/Panels/TtsPanel` (2), `Features/Panels/TimelinePanel` (2)
- `Features/Paths` -> `Features/Panels/TimelinePanel` (24), `PlaybackPipeline/SceneComposition` (12), `PlaybackPipeline/GpuRendering` (4)
- `Features/Shared` -> `Features/Panels/AssetPanel` (45), `Features/Panels/TimelinePanel` (34), `Features/Tracking` (23), `Features/Panels/TransitionsPanel` (16), `Features/Panels/RotoPanel` (14), `Features/Panels/TransitionControlsPanel` (7), `Features/Panels/EffectsPanel` (6), `Dev/Perf` (4), `PlaybackPipeline/SceneComposition` (3), `Features/Panels/EffectControlsPanel` (3)
- `Features/Tracking` -> `Features/Panels/TimelinePanel` (39), `Features/Panels/AssetPanel` (18), `PlaybackPipeline/SceneComposition` (9), `PlaybackPipeline/FrameScheduling` (8), `PlaybackPipeline/VideoAndImageDecoding` (2)
- `Features/Windows` -> `Features/Panels/TimelinePanel` (40), `Features/Panels/AssetPanel` (34), `PlaybackPipeline/AudioOutput` (10), `Features/Panels/ViewerPanel` (6), `Features/Panels/EffectControlsPanel` (6), `PlaybackPipeline/SceneComposition` (2), `PlaybackPipeline/GpuRendering` (2), `PlaybackPipeline/FrameScheduling` (2), `Features/Panels/RecordPanel` (2)
- `PlaybackPipeline/AudioOutput` -> `PlaybackPipeline/SceneComposition` (17), `Features/Panels/TimelinePanel` (12), `Features/Panels/AssetPanel` (6), `PlaybackPipeline/FrameScheduling` (2), `Features/Panels/TransitionsPanel` (2), `Features/Panels/EffectsPanel` (2)
- `PlaybackPipeline/FrameScheduling` -> `Features/Panels/AssetPanel` (23), `PlaybackPipeline/SceneComposition` (22), `Features/Panels/TimelinePanel` (17), `Features/Panels/DepthPanel` (10), `PlaybackPipeline/VideoAndImageDecoding` (9), `PlaybackPipeline/GpuRendering` (8), `Features/Panels/ViewerPanel` (6), `Features/Panels/TransitionsPanel` (2), `Features/Panels/TransitionControlsPanel` (2), `Features/Panels/SlowMoPanel` (2)
- `PlaybackPipeline/GpuRendering` -> `PlaybackPipeline/SceneComposition` (24), `Features/Panels/AssetPanel` (10), `PlaybackPipeline/VideoAndImageDecoding` (6), `Features/Panels/EffectsPanel` (6), `PlaybackPipeline/FrameScheduling` (4), `Features/Panels/TransitionsPanel` (4), `Features/Mcp` (3), `Features/Panels/TimelinePanel` (2), `Features/Panels/RotoPanel` (1)
- `PlaybackPipeline/Physics` -> `Features/Panels/TimelinePanel` (5), `PlaybackPipeline/SceneComposition` (2), `Features/Panels/EffectsPanel` (2), `Features/Panels/AssetPanel` (2), `Features/Tracking` (1)
- `PlaybackPipeline/SceneComposition` -> `Features/Panels/TimelinePanel` (23), `Features/Panels/AssetPanel` (20), `Features/Panels/EffectsPanel` (14), `Features/Panels/RotoPanel` (12), `Features/Tracking` (9), `PlaybackPipeline/FrameScheduling` (6), `Features/Paths` (4), `PlaybackPipeline/VideoAndImageDecoding` (2), `PlaybackPipeline/Physics` (2), `PlaybackPipeline/AudioOutput` (2)
- `PlaybackPipeline/VideoAndImageDecoding` -> `Features/Panels/AssetPanel` (7), `PlaybackPipeline/SceneComposition` (6), `PlaybackPipeline/GpuRendering` (4), `PlaybackPipeline/FrameScheduling` (2), `Dev/Perf` (2)

## Namespace -> module (namespaces owned by one module)

- `Avalonia.Platform.Storage` -> `Features/Shared`
- `SparkyEdit.AiModels` -> `Features/Panels/AiModels`
- `SparkyEdit.AssetPanel` -> `Features/Panels/AssetPanel`
- `SparkyEdit.CustomElementsPanel` -> `Features/Panels/CustomElementsPanel`
- `SparkyEdit.DepthPanel` -> `Features/Panels/DepthPanel`
- `SparkyEdit.Dev.Perf` -> `Dev/Perf`
- `SparkyEdit.Dev.SelfTests` -> `Dev/SelfTests`
- `SparkyEdit.EffectControlsPanel` -> `Features/Panels/EffectControlsPanel`
- `SparkyEdit.EffectsPanel` -> `Features/Panels/EffectsPanel`
- `SparkyEdit.Features.Cursors` -> `Features/Shared`
- `SparkyEdit.FontsPanel` -> `Features/Panels/FontsPanel`
- `SparkyEdit.Helpers` -> `Features/Shared`
- `SparkyEdit.ImageGenPanel` -> `Features/Panels/ImageGenPanel`
- `SparkyEdit.Limits` -> `Blueprint`
- `SparkyEdit.MaterialsPanel` -> `Features/Panels/MaterialsPanel`
- `SparkyEdit.Mcp` -> `Features/Mcp`
- `SparkyEdit.Mcp.Creator` -> `Features/Mcp`
- `SparkyEdit.Mcp.Simple` -> `Features/Mcp`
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
- `SparkyEdit.SlowMoPanel` -> `Features/Panels/SlowMoPanel`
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
- `SparkyEdit.WebImagesPanel` -> `Features/Panels/WebImagesPanel`

## Shared namespaces (declared by several modules, so NOT a reliable module signal; excluded from the edges above)

- `SparkyEdit`: `(root)` (6), `Features/Shared` (6), `Dev/Logger` (5), `Blueprint` (3), `Features/Panels/TimelinePanel` (2), `Dev` (1)
- `SparkyEdit.Dev`: `Dev/DevPanel` (7), `Dev` (2)
- `SparkyEdit.Features`: `Features/Shared` (67), `Features/Windows` (44), `Features/Panels/FontsPanel` (4), `Dev/Logger` (1)
- `SparkyEdit.Themes`: `(root)` (1), `Features/Shared` (1)
