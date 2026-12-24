# PlaybackPipeline/VideoAndImageDecoding (generated file list)

## PlaybackPipeline/VideoAndImageDecoding/
- `CustomClipHost.cs` (394) CustomFrameResult, CustomClipHost : IDisposable - The real 3D content the world sent besides its picture (contract output geometry , see CustomWorldReader).
- `CustomTextureCache.cs` (188) CustomTextureCache : IDisposable - GPU texture cache for CustomAsset frames rendered by CustomClipHost.
- `CustomWorldReader.cs` (232) CustomMeshPart, CustomWorldFrame, CustomWorldReader - One piece of real 3D geometry a custom world hands the editor for one frame (contract output geometry ).
- `GpuVideoDecoder.cs` (514) ClipDecoderKind, ClipDecoderInfo, GpuVideoException : Exception(message), GpuDecoderFlags : uint, GpuYuvFormat, Float4, +4 more - What one open video decodes with, right now (Linux; mirrors VD_DEC_* in VideoDecoder.h).
- `ImageTextureService.cs` (673) ImageState, ImageTexture, ImageTextureService : IDisposable
- `ParticleTextureCache.cs` (171) ParticleTextureCache : IDisposable - GPU pictures of the particle emitters (ParticleRenderer output uploaded as a texture on the decoder's device, so the renderer draws it through the same zero-copy path as a still image).
- `PrimitiveTextureCache.cs` (185) PrimitiveTextureCache : IDisposable - GPU pictures of the built-in 3D objects and imported glTF models (PrimitiveRasterizer / ModelRasterizer output uploaded as a texture on the decoder's device, so the renderer draws them through the same zero-copy path as 
- `ProjectTextureCache.cs` (203) ProjectTextureCache : IDisposable - GPU pictures of project clips: the isolated timeline of a project drawn off screen at its own resolution (RenderProjectPicture), read back and uploaded as a texture, so the renderer draws it through the same path as a st
- `VideoDecoderService.cs` (614) VideoDecoderService : IDisposable, VideoInfo - if (VideoDecoderService.Instance.TryGetFrame(path, sourceSeconds, out GpuVideoFrame f, owner: clip.Id)) DrawOnQuad(f.RgbTexture); // zero copy: still on the GPU Behaviour: - Nothing touches the GPU until the first call t
