# PlaybackPipeline/GpuRendering (generated file list)

## PlaybackPipeline/GpuRendering/
- `DiligentRenderer.EffectDump.cs` (91) DiligentRenderer - SPARKYEDIT_FX_DUMP=<folder>: saves a PNG of the finished frame (the canvas, at the project's resolution, no viewer overlay) next to the EffectPerformance log line of the same second, so a look can be compared before / af
- `DiligentRenderer.EffectPerf.cs` (788) DiligentRenderer - Why it exists: a layer's effect chain is split into PASSES (an effect that samples its input starts a pass, colour effects are fused into the pass in front of them) and the cost of a layer is the sum of its passes.
- `DiligentRenderer.FrameDiag.cs` (88) DiligentRenderer - Temporary diagnostics (Logger group "FrameDiag"): one entry whenever what a renderer is asked to draw CHANGES (not every frame).
- `DiligentRenderer.PaperDebug.cs` (385) DiligentRenderer - The renderer's half of the Logger group "PaperDebug" (see PaperDebug for the whole trail).
- `DiligentRenderer.Readback.cs` (303) DiligentRenderer - CPU readback of the finished canvas (SR_ReadCanvas in SceneRenderer.dll): the picture at the project's resolution, before it is letterboxed into the window, without the viewer's on-screen controls.
- `DiligentRenderer.SceneTransition.cs` (461) DiligentRenderer
- `DiligentRenderer.ShadowCost.cs` (400) DiligentRenderer - How the numbers are made (all GPU numbers are timestamp queries of the native renderer, see ShadowPerf.h): * Every measured frame is filed under the shadow state it was recorded in: Off (nothing shadow related runs), Pre
- `DiligentRenderer.cs` (4487) DiligentRenderer : IPreviewRenderer - Zero copy, Direct3D 12: the decoder stays on D3D11VA and shares its RGB pictures through NT handles.
- `IPreviewRenderer.cs` (91) LayerPicture, DevNv12, RenderItem, TemporalFrames, IPreviewRenderer : IDisposable - One layer's decoded picture, still on the GPU: the RGB texture the VideoDecoder.dll produced ( GpuVideoFrame.RgbTexture , an ID3D11Texture2D* on the decoder's device).
- `OverlayQuad.cs` (25) OverlayQuad - One solid quad of the viewer overlay, in WINDOW PIXELS (origin top left): four corners in perimeter order, then a straight-alpha colour.
- `RenderBackend.cs` (226) RenderBackend - Falls back to Direct3D 11 (the renderer attaches to the decoder's device, as before) when D3D12 cannot be used: an older SceneRenderer.dll / VideoDecoder.dll without the D3D12 entry points, Windows older than 10 1703, no
- `RenderThread.cs` (194) RenderThread - Two ways in: Invoke(Action) runs the work on the render thread and waits for it (decoding + drawing a camera frame, a resize, a read back).
