# PlaybackPipeline/VideoAndImageDecoding (generated file list)

## PlaybackPipeline/VideoAndImageDecoding/
- `GpuVideoDecoder.cs` (365) GpuVideoException : Exception(message), GpuDecoderFlags : uint, GpuYuvFormat, Float4, GpuFrameColor, GpuVideoFrame, +2 more - Thrown when VideoDecoder.dll could not start or open a file.
- `ImageTextureService.cs` (673) ImageState, ImageTexture, ImageTextureService : IDisposable
- `ParticleTextureCache.cs` (171) ParticleTextureCache : IDisposable - GPU pictures of the particle emitters (ParticleRenderer output uploaded as a texture on the decoder's device, so the renderer draws it through the same zero-copy path as a still image).
- `PrimitiveTextureCache.cs` (185) PrimitiveTextureCache : IDisposable - GPU pictures of the built-in 3D objects and imported glTF models (PrimitiveRasterizer / ModelRasterizer output uploaded as a texture on the decoder's device, so the renderer draws them through the same zero-copy path as 
- `ProjectTextureCache.cs` (195) ProjectTextureCache : IDisposable - GPU pictures of project clips: the isolated timeline of a project drawn off screen at its own resolution (RenderProjectPicture), read back and uploaded as a texture, so the renderer draws it through the same path as a st
- `VideoDecoderService.cs` (497) VideoDecoderService : IDisposable, VideoInfo - if (VideoDecoderService.Instance.TryGetFrame(path, sourceSeconds, out GpuVideoFrame f, owner: clip.Id)) DrawOnQuad(f.RgbTexture); // zero copy: still on the GPU Behaviour: - Nothing touches the GPU until the first call t
