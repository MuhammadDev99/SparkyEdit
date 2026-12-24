# Native boundary (generated)

C# `[DllImport]` declarations vs. exported functions found in `Native/`. When you add/rename/remove a native export, the matching C# `extern` must change in the same commit; the rebuilt DLL must be copied next to the exe (see BuildDlls.py).

## C# imports of the app's own native DLLs

### `Features/Tracking/NativeTracker.cs`  (8 imported functions)
DLL: `VideoDecoder`

`tk_default_options`:133, `tk_create`:136, `tk_destroy`:139, `tk_init_roi`:142, `tk_init`:145, `tk_next_roi`:148, `tk_track`:151, `tk_correct`:154

### `PlaybackPipeline/AudioOutput/NativeAudioIO.cs`  (14 imported functions)
DLL: `AudioIO`

`aio_list_playback_devices`:103, `aio_play_create`:106, `aio_play_create_ex`:109, `aio_play_start`:112, `aio_play_stop`:115, `aio_play_destroy`:118, `aio_play_played_frames`:121, `aio_last_error`:124, `aio_list_capture_devices`:203, `aio_cap_create`:206, `aio_cap_start`:209, `aio_cap_stop`:212, `aio_cap_destroy`:215, `aio_last_error`:218

### `PlaybackPipeline/AudioOutput/Spatial/NativeAudioRT.cs`  (15 imported functions)
DLL: `AudioRT`

`art_last_error`:84, `art_init`:87, `art_shutdown`:90, `art_set_materials`:93, `art_mesh_create`:96, `art_mesh_destroy`:99, `art_render`:102, `art_mesh_prepare`:105, `art_stream_create`:108, `art_stream_destroy`:111, `art_stream_set_scene`:114, `art_stream_push_source`:117, `art_stream_reset`:120, `art_stream_step`:123, `art_stream_collect`:126

### `PlaybackPipeline/GpuRendering/DiligentRenderer.EffectPerf.cs`  (3 imported functions)
DLL: `SceneRenderer`

`SR_GetEffectChainDiag`:26, `SR_GetEffectClassReport`:29, `SR_GetEffectCompileReport`:32

### `PlaybackPipeline/GpuRendering/DiligentRenderer.Readback.cs`  (7 imported functions)
DLL: `SceneRenderer`

`SR_ReadCanvas`:12, `SR_CopyCanvasToTexture`:15, `SR_ReadCanvasBegin`:18, `SR_ReadCanvasFinish`:21, `SR_ReadCanvasReset`:24, `SR_SetCaptureBackBuffer`:30, `SR_ReadBackBuffer`:33

### `PlaybackPipeline/GpuRendering/DiligentRenderer.SceneTransition.cs`  (4 imported functions)
DLL: `SceneRenderer`

`SR_SetLastDrawSceneRole`:449, `SR_SetLastDrawLiveTex`:452, `SR_BeginSceneBlock`:455, `SR_EndSceneBlock`:458

### `PlaybackPipeline/GpuRendering/DiligentRenderer.ShadowCost.cs`  (5 imported functions)
DLL: `SceneRenderer`

`SR_ShadowPerfCategory`:28, `SR_ShadowPerfReadState`:31, `SR_ShadowPerfReadHist`:34, `SR_SetShadowCostForce`:37, `SR_GetShadowCostState`:40

### `PlaybackPipeline/GpuRendering/DiligentRenderer.cs`  (120 imported functions)
DLL: `SceneRenderer`

`SR_CreateShared`:3875, `SR_CreateD3D12Shared`:3878, `SR_CreateVulkanShared`:3881, `SR_AddLayer`:3884, `SR_AddLayerReuse`:3887, `SR_DevFramesSupported`:3890, `SR_AddLayerDevNv12`:3893, `SR_AddLayerSharedEx`:3958, `SR_Destroy`:3961, `SR_LastError`:3964, `SR_Resize`:3967, `SR_SetOutputSize`:3970, `SR_BeginFrame`:3973, `SR_AddLayerTexture`:3976, `SR_AddLayerTextureAlpha`:3979, `SR_AddLayerTextureEx`:3982, `SR_MeshSupported`:3985, `SR_MeshError`:3988, `SR_ModelSupported`:3991, `SR_ModelPartCreate`:3994, `SR_ModelPartRelease`:3998, `SR_ModelPartUpdate`:4001, `SR_AddModelPart`:4004, `SR_AddModelPartEx`:4007, `SR_SetCamera`:4010, `SR_SetSky`:4013, `SR_SetDepthOfField`:4016, `SR_SetLights`:4019, `SR_SetShadows`:4022, `SR_RayTracedShadowsSupported`:4025, `SR_RayTracedShadowsStatus`:4028, `SR_RayTracedShadowsFrameInfo`:4031, `SR_SetCullDistance`:4034, `SR_SetSurroundColor`:4037, `SR_SetViewPresentInterval`:4040, `SR_SetViewDrawWhilePresenting`:4043, `SR_PresentBusy`:4046, `SR_AsyncPresentDiag`:4049, `SR_SetAsyncPresent`:4052, `SR_SetOffscreen`:4055, `SR_SetFinalQuality`:4058, `SR_SetAsyncPipelines`:4061, `SR_PollPipelines`:4064, `SR_PendingPipelines`:4067, `SR_WaitPresentIdle`:4070, `SR_AsyncPresentStats`:4073, `SR_ShadowPerfCount`:4076, `SR_ShadowPerfName`:4079, `SR_ShadowPerfCpuShadowCount`:4082, `SR_ShadowPerfRead`:4085, `SR_ShadowPerfParent`:4088, `SR_ShadowPerfKind`:4091, `SR_ShadowPerfInCpuSum`:4094, `SR_ShadowPerfDesc`:4097, `SR_ShadowPerfReadMax`:4100, `SR_ShadowPerfTimerCostNs`:4103, `SR_ShadowPerfTopDraws`:4106, `SR_SetFidelity`:4109, `SR_SetLastDrawUnlit`:4112, `SR_CreatePbrTexture`:4115, `SR_DestroyPbrTexture`:4118, `SR_SetLastDrawPbr`:4121, `SR_SetLastDrawCrop`:4124, `SR_SetLastDrawBlend`:4127, `SR_SetLastDrawTrackMatte`:4130, `SR_SetLastDrawDepth`:4133, `SR_RegisterTransitionShader`:4136, `SR_SetLastDrawTransition`:4139, `SR_SetLastDrawPairTransition`:4142, `SR_TransitionFloatLimit`:4145, `SR_SetLastDrawTransitionExtras`:4148, `SR_SetLastDrawAux`:4152, `SR_UploadAuxPixels`:4155, `SR_SetLastDrawTemporal`:4159, `SR_SetLastDrawTemporalRing`:4163, `SR_TemporalRingHas`:4166, `SR_GetTransitionError`:4169, `SR_RegisterEffectShader`:4172, `SR_RegisterEffectPasses`:4176, `SR_SetEffectTextureSet`:4179, `SR_SetEffectTextureSetEx`:4183, `SR_AddAdjustment`:4186, `SR_BeginIsolate`:4189, `SR_EndIsolate`:4192, `SR_SetLastDrawEffects`:4195, `SR_SetLastDrawEffectExtras`:4198, `SR_EffectFloatLimit`:4201, `SR_SetLastDrawEffectMasks`:4204, `SR_GetEffectError`:4207, `SR_ParticlesSupported`:4210, `SR_ParticleStride`:4213, `SR_EmittersSupported`:4216, `SR_AddEmitter`:4219, `SR_EmitterPicturesSupported`:4222, `SR_DepthGridSupported`:4225, `SR_SetLastDrawDepthGrid`:4228, `SR_SetLastEmitterPicture`:4231, `SR_AddParticles`:4235, `SR_AddMesh`:4238, `SR_AddMeshWarped`:4241, `SR_ReleaseExternalTextures`:4244, `SR_EndFrame`:4247, `SR_Redraw`:4250, `SR_Clear`:4253, `SR_SetOverlay`:4256, `SR_SetViewTransform`:4259, `SR_SetViewCamera`:4262, `SR_SetViewGeometry`:4265, `SR_GetFrameStats`:4268, `SR_SetRayTracedShadowsMode`:4271, `SR_SetContactHardeningShadows`:4274, `SR_SetBulbShadows`:4277, `SR_SetShadowTypes`:4280, `SR_RayTracedShadowsBench`:4283, `SR_SetHudImage`:4286, `SR_TextAtlasSize`:4289, `SR_TextAtlasUpload`:4292, `SR_AddLayerText`:4295, `SR_TextShadowSupported`:4299, `SR_SetLastTextShadow`:4302

### `PlaybackPipeline/GpuRendering/RenderBackend.cs`  (7 imported functions)
DLL: `SceneRenderer`

`SR_InitD3D12`:205, `SR_InitVulkan`:208, `SR_ConsumerFenceHandle`:211, `SR_LastConsumerValue`:214, `SR_TextureCreate`:217, `SR_TextureRelease`:220, `SR_LastError`:223

### `PlaybackPipeline/VideoAndImageDecoding/GpuVideoDecoder.cs`  (18 imported functions)
DLL: `VideoDecoder`

`vd_create`:386, `vd_destroy`:389, `vd_d3d11_device`:392, `vd_gpu_name`:395, `vd_shared_fence_handle`:398, `vd_adapter_luid`:401, `vd_set_consumer_fence`:404, `vd_consumer_submitted`:407, `vd_open`:410, `vd_close`:413, `vd_clip_decoder`:417, `vd_get_frame_dev`:493, `vd_device_uuid`:496, `vd_get_frame`:499, `vd_read_luma`:502, `vd_texture_create`:505, `vd_texture_release`:508, `vd_last_error`:511

## System DLL imports (user32, kernel32, gdi32, ...)

- `Dev/Perf/PerfRecorder.cs`: 12 from `kernel32.dll`
- `Dev/Perf/PerfRecorder.cs`: 2 from `libc`
- `Dev/Perf/PerfRecorder.cs`: 4 from `user32.dll`
- `Features/Mcp/McpInput.cs`: 2 from `user32.dll`
- `Features/Mcp/WindowCapture.cs`: 7 from `gdi32.dll`
- `Features/Mcp/WindowCapture.cs`: 12 from `user32.dll`
- `Features/Panels/EffectControlsPanel/View/KeyframeLaneCanvas.Host.cs`: 12 from `user32.dll`
- `Features/Panels/EffectsPanel/EffectPreviewRenderer.cs`: 2 from `user32.dll`
- `Features/Panels/FontsPanel/Fonts.Installer.cs`: 2 from `gdi32.dll`
- `Features/Panels/SceneViewerPanel/DisplayRefresh.cs`: 3 from `user32.dll`
- `Features/Panels/SceneViewerPanel/SceneViewerPanelControl.FlyLoop.cs`: 1 from `dwmapi.dll`
- `Features/Panels/SceneViewerPanel/StallWatch.cs`: 5 from `kernel32.dll`
- `Features/Panels/TimelinePanel/Features/Timeline/Canvas/Timeline.Canvas.cs`: 13 from `user32.dll`
- `Features/Panels/TransitionsPanel/TransitionPreviewRenderer.cs`: 2 from `user32.dll`
- `Features/Panels/ViewerPanel/CameraViewerWindow.CopyFrame.cs`: 4 from `kernel32.dll`
- `Features/Panels/ViewerPanel/CameraViewerWindow.CopyFrame.cs`: 13 from `user32.dll`
- `Features/Panels/ViewerPanel/Surface/VideoSurface.cs`: 1 from `gdi32.dll`
- `Features/Panels/ViewerPanel/Surface/VideoSurface.cs`: 17 from `user32.dll`
- `Features/Shared/Services/CursorService/WindowsCursors.cs`: 3 from `gdi32.dll`
- `Features/Shared/Services/CursorService/WindowsCursors.cs`: 2 from `user32.dll`
- `Features/Shared/Services/GpuService/Gpu.Catalog.cs`: 1 from `dxgi.dll`
- `Features/Shared/Services/GpuService/Gpu.Catalog.cs`: 1 from `libc`
- `Features/Shared/Services/Platform/HeldKeys.cs`: 1 from `user32.dll`
- `Features/Shared/Services/Platform/LinuxRenderChild.cs`: 6 from `libX11.so.6`
- `Features/Shared/Services/Platform/LinuxX11.cs`: 23 from `libX11.so.6`
- `Features/Shared/Services/Platform/LinuxX11.cs`: 7 from `libXrandr.so.2`
- `PlaybackPipeline/FrameScheduling/PlaybackEngine.cs`: 2 from `avrt.dll`
- `PlaybackPipeline/FrameScheduling/PlaybackEngine.cs`: 4 from `kernel32.dll`
- `Program.cs`: 1 from `libc`
- `Program.cs`: 2 from `winmm.dll`

## Integrity check

- C# imports with no matching export found by the scanner (2): `SR_AddLayerDevNv12`, `SR_DevFramesSupported`
  (the scanner only sees `*_API` / `__declspec(dllexport)` declarations: a few misses are normal; check the name in `Native/` with grep)
- Native exports not imported by C# (2): `SR_Create`, `SR_SetRayTracedShadows`

## Native exports by file

### `Native/AudioIO/AudioIO.h` (13)
- `int aio_list_playback_devices(aio_device_cb cb, void* user_data)` :24
- `AioPlay* aio_play_create(int sample_rate, int channels, int latency_ms, aio_render_cb cb, void* user_data)` :25
- `AioPlay* aio_play_create_ex(const char* device_id, int sample_rate, int channels, int latency_ms, aio_render_cb cb, void* user_data)` :26
- `int aio_play_start(AioPlay* s)` :27
- `int aio_play_stop(AioPlay* s)` :28
- `void aio_play_destroy(AioPlay* s)` :29
- `uint64_t aio_play_played_frames(AioPlay* s)` :30
- `int aio_list_capture_devices(aio_device_cb cb, void* user_data)` :32
- `AioCap* aio_cap_create(const char* device_id, int sample_rate, int channels, aio_capture_cb cb, void* user_data, int* out_rate, int* out_channels)` :33
- `int aio_cap_start(AioCap* c)` :34
- `int aio_cap_stop(AioCap* c)` :35
- `void aio_cap_destroy(AioCap* c)` :36
- `const char* aio_last_error(void)` :38

### `Native/AudioRT/AudioRT.h` (15)
- `const char* art_last_error(void)` :128
- `int art_init(int device, char* nameOut, int nameCapacity)` :129
- `void art_shutdown(void)` :130
- `int art_set_materials(const ArtMaterial* materials, int count)` :131
- `int art_mesh_create(const float* positions, int vertexCount, const uint32_t* indices, int indexCount, const uint8_t* triMaterial)` :132
- `void art_mesh_destroy(int mesh)` :133
- `int art_render(const ArtJob* job, const ArtKeyframe* keys, const ArtEpoch* epochs, int epochCount, const float* monoIn, float* outLeft, float* outRight, volatile int* cancel)` :136
- `int art_mesh_prepare(int mesh)` :138
- `int art_stream_create(const ArtStreamParams* params)` :139
- `void art_stream_destroy(int stream)` :140
- `int art_stream_set_scene(int stream, const ArtInstance* instances, int count)` :141
- `int art_stream_push_source(int stream, int64_t absPos, const float* mono, int count)` :142
- `int art_stream_reset(int stream, const ArtStreamStep* first, int prerollHops)` :143
- `int art_stream_step(int stream, const ArtStreamStep* step)` :144
- `int art_stream_collect(int stream, int wait, float* outLeft, float* outRight, ArtStreamResult* result)` :145

### `Native/SceneRenderer/SceneRenderer.h` (145)
- `SRRenderer* SR_Create(void* hwnd, uint32_t width, uint32_t height, int backend)` :18
- `SRRenderer* SR_CreateShared(void* hwnd, uint32_t width, uint32_t height, void* d3d11Device)` :22
- `void SR_Destroy(SRRenderer* r)` :23
- `const char* SR_LastError()` :24
- `int SR_InitD3D12(uint64_t adapterLuid, void* decoderFenceHandle)` :31
- `void* SR_ConsumerFenceHandle()` :32
- `uint64_t SR_LastConsumerValue()` :33
- `SRRenderer* SR_CreateD3D12Shared(void* hwnd, uint32_t width, uint32_t height)` :34
- `int SR_InitVulkan()` :35
- `SRRenderer* SR_CreateVulkanShared(void* display, void* windowHandle, uint32_t width, uint32_t height)` :36
- `int SR_AddLayerSharedEx(SRRenderer* r, int slot, void* sharedHandle, uint64_t sharedId, uint64_t fenceValue, const float* model, float opacity, int flags)` :38
- `void* SR_TextureCreate(int width, int height, int levels, const void* const* pixels, const int* pitches)` :40
- `void SR_TextureRelease(void* texture)` :41
- `void SR_Resize(SRRenderer* r, uint32_t width, uint32_t height)` :43
- `void SR_SetOutputSize(SRRenderer* r, uint32_t width, uint32_t height)` :44
- `void SR_BeginFrame(SRRenderer* r, int canvasWidth, int canvasHeight)` :49
- `int SR_AddLayer(SRRenderer* r, int slot, const void* pixels, int width, int height, int layout, const float* model, float opacity)` :51
- `int SR_AddLayerReuse(SRRenderer* r, int slot, int width, int height, int layout, const float* model, float opacity)` :53
- `int SR_AddLayerTexture(SRRenderer* r, int slot, void* d3d11Texture2D, const float* model, float opacity)` :56
- `int SR_AddLayerTextureAlpha(SRRenderer* r, int slot, void* d3d11Texture2D, const float* model, float opacity)` :58
- `void SR_ReleaseExternalTextures(SRRenderer* r)` :60
- `void SR_EndFrame(SRRenderer* r)` :61
- `int SR_AddAdjustment(SRRenderer* r, float opacity)` :65
- `int SR_BeginIsolate(SRRenderer* r)` :71
- `int SR_EndIsolate(SRRenderer* r)` :72
- `void SR_Redraw(SRRenderer* r)` :75
- `void SR_Clear(SRRenderer* r)` :77
- `int SR_ReadCanvas(SRRenderer* r, uint8_t* dst, int dstPitch, int dstCapacity, int* width, int* height)` :83
- `void* SR_CopyCanvasToTexture(SRRenderer* r, int* width, int* height)` :85
- `int SR_ReadCanvasBegin(SRRenderer* r, int format, int outW, int outH, int* actualW, int* actualH)` :88
- `int SR_ReadCanvasFinish(SRRenderer* r, int slot, uint8_t* dst, int dstCapacity)` :90
- `void SR_ReadCanvasReset(SRRenderer* r)` :92
- `void SR_SetCaptureBackBuffer(SRRenderer* r, int enabled)` :93
- `int SR_ReadBackBuffer(SRRenderer* r, uint8_t* dst, int dstPitch, int dstCapacity, int* width, int* height)` :94
- `void SR_SetOverlay(SRRenderer* r, const float* quads, int count)` :100
- `void SR_SetViewTransform(SRRenderer* r, float zoom, float panX, float panY)` :104
- `int SR_MeshSupported(SRRenderer* r)` :123
- `const char* SR_MeshError(SRRenderer* r)` :124
- `void SR_SetCamera(SRRenderer* r, float perspectiveDistance)` :127
- `void SR_SetDepthOfField(SRRenderer* r, int enabled, float focusDistance, float amount)` :133
- `void SR_SetSky(SRRenderer* r, int enabled, const float* packed, int floatCount)` :138
- `void SR_SetLights(SRRenderer* r, const float* ambientRgb, const SRLight* lights, int count)` :141
- `int SR_RayTracedShadowsSupported(SRRenderer* r)` :153
- `const char* SR_RayTracedShadowsStatus(SRRenderer* r)` :154
- `void SR_SetRayTracedShadowsMode(SRRenderer* r, int mode)` :155
- `const char* SR_RayTracedShadowsBench(SRRenderer* r)` :156
- `const char* SR_RayTracedShadowsFrameInfo(SRRenderer* r)` :157
- `void SR_SetRayTracedShadows(SRRenderer* r, int enabled)` :158
- `void SR_SetShadows(SRRenderer* r, int enabled, float strength)` :159
- `void SR_SetShadowTypes(SRRenderer* r, int sunType, int lightType)` :160
- `void SR_SetContactHardeningShadows(SRRenderer* r, int enabled)` :161
- `void SR_SetBulbShadows(SRRenderer* r, int enabled, int maxBulbs, int highQuality, int foliage, int raysPerPixel)` :162
- `void SR_SetFidelity(SRRenderer* r, float shadowSoftness, float shadowBias, float specular)` :167
- `void SR_SetCullDistance(SRRenderer* r, float distance)` :172
- `void SR_SetSurroundColor(SRRenderer* r, float rVal, float gVal, float bVal)` :174
- `void SR_SetViewPresentInterval(SRRenderer* r, int interval)` :176
- `int SR_PresentBusy(SRRenderer* r)` :178
- `void SR_SetViewDrawWhilePresenting(SRRenderer* r, int on)` :181
- `void SR_AsyncPresentStats(SRRenderer* r, double* sumMs, double* maxMs, int* count)` :182
- `void SR_AsyncPresentDiag(SRRenderer* r, double* v24)` :184
- `void SR_SetAsyncPresent(SRRenderer* r, int on)` :185
- `void SR_SetOffscreen(SRRenderer* r, int on)` :187
- `void SR_SetFinalQuality(SRRenderer* r, int on)` :189
- `int SR_WaitPresentIdle(SRRenderer* r, int ms)` :190
- `int SR_AddMesh(SRRenderer* r, int mesh, const float* world, float opacity)` :193
- `int SR_AddMeshWarped(SRRenderer* r, int mesh, const float* world, float opacity, const float* corners)` :197
- `int SR_AddLayerTextureEx(SRRenderer* r, int slot, void* d3d11Texture2D, const float* model, float opacity, int flags)` :202
- `void SR_SetViewCamera(SRRenderer* r, const float* viewProj, const float* eye, const float* clearRgb)` :213
- `void SR_GetFrameStats(SRRenderer* r, SRFrameStats* out)` :245
- `int SR_ShadowPerfCount()` :251
- `const char* SR_ShadowPerfName(int phase)` :252
- `int SR_ShadowPerfCpuShadowCount()` :253
- `int SR_ShadowPerfRead(SRRenderer* r, uint64_t* ns, uint64_t* calls, int capacity)` :254
- `int SR_ShadowPerfParent(int phase)` :257
- `int SR_ShadowPerfKind(int phase)` :258
- `int SR_ShadowPerfInCpuSum(int phase)` :259
- `const char* SR_ShadowPerfDesc(int phase)` :260
- `int SR_ShadowPerfReadMax(SRRenderer* r, uint64_t* maxNs, int capacity)` :262
- `int SR_ShadowPerfCategory(int phase)` :268
- `int SR_ShadowPerfReadState(SRRenderer* r, int state, uint64_t* ns, uint64_t* calls, uint64_t* maxNs, int capacity)` :269
- `int SR_ShadowPerfReadHist(SRRenderer* r, int state, int phase, uint32_t* buckets, int capacity)` :270
- `void SR_SetShadowCostForce(SRRenderer* r, int state)` :271
- `int SR_GetShadowCostState(SRRenderer* r)` :272
- `double SR_ShadowPerfTimerCostNs()` :274
- `int SR_ShadowPerfTopDraws(SRRenderer* r, int capacity, int* mesh, int* pass, int* cls, uint32_t* tris, uint64_t* ns, uint64_t* calls, uint64_t* maxNs)` :277
- `const char* SR_GetEffectChainDiag(SRRenderer* r)` :280
- `const char* SR_GetEffectClassReport(SRRenderer* r)` :283
- `void SR_SetAsyncPipelines(SRRenderer* r, int on)` :287
- `int SR_PollPipelines(SRRenderer* r)` :289
- `int SR_PendingPipelines(SRRenderer* r)` :291
- `const char* SR_GetEffectCompileReport(SRRenderer* r)` :294
- `void SR_SetViewGeometry(SRRenderer* r, int pass, const float* verts, int count)` :299
- `void SR_SetHudImage(SRRenderer* r, int id, const unsigned char* bgra, int w, int h, int x, int y)` :303
- `int SR_ParticlesSupported(SRRenderer* r)` :319
- `int SR_ParticleStride()` :322
- `int SR_AddParticles(SRRenderer* r, const SRParticle* particles, int count, float softnessExponent, float wispiness, int additive, float opacity)` :326
- `int SR_EmittersSupported(SRRenderer* r)` :348
- `int SR_AddEmitter(SRRenderer* r, const SREmitter* emitter, float softnessExponent, float wispiness, int additive, float opacity)` :351
- `int SR_EmitterPicturesSupported(SRRenderer* r)` :368
- `int SR_DepthGridSupported(SRRenderer* r)` :371
- `int SR_SetLastDrawDepthGrid(SRRenderer* r, int cols, int rows, const float* z, int zCount, const uint32_t* idx, int idxCount)` :372
- `int SR_SetLastEmitterPicture(SRRenderer* r, const SREmitterPicture* pic, void* colorTex, void* colorShared, uint64_t colorSharedId, uint64_t colorFence, void* depthTex, void* depthShared, uint64_t depthSharedId, uint64_t depthFence, void* matteTex, void* matteShared, uint64_t matteSharedId, uint64_t matteFence)` :376
- `int SR_ModelSupported(SRRenderer* r)` :383
- `int SR_ModelPartCreate(SRRenderer* r, const float* verts, int vertexCount, const unsigned int* indices, int indexCount, const unsigned char* rgba, int texW, int texH, const float* baseColor, int cutout, float cutoff)` :386
- `void SR_ModelPartRelease(SRRenderer* r, int part)` :388
- `int SR_ModelPartUpdate(SRRenderer* r, int part, const float* verts, int vertexCount, const unsigned int* indices, int indexCount)` :391
- `int SR_AddModelPart(SRRenderer* r, int part, const float* world, float opacity, const float* corners24)` :392
- `int SR_AddModelPartEx(SRRenderer* r, int part, const float* world, float opacity, const float* corners24, int filter)` :394
- `void SR_SetLastDrawUnlit(SRRenderer* r, int unlit)` :398
- `void SR_SetLastDrawCrop(SRRenderer* r, float left, float top, float right, float bottom)` :399
- `int SR_CreatePbrTexture(SRRenderer* r, int width, int height, const void* rgbaBytes, int srgb)` :400
- `void SR_DestroyPbrTexture(SRRenderer* r, int texHandle)` :401
- `void SR_SetLastDrawPbr(SRRenderer* r, float baseR, float baseG, float baseB, float metallic, float roughness, float normalStrength, float aoStrength, float emissiveR, float emissiveG, float emissiveB, float uvTiling, int albedoTex, int metallicTex, int roughnessTex, int normalTex, int aoTex, int emissiveTex, float opacity, int opacityTex)` :402
- `void SR_SetLastDrawBlend(SRRenderer* r, int mode)` :409
- `void SR_SetLastDrawTrackMatte(SRRenderer* r, int matteRole, int matteMode)` :411
- `void SR_SetLastDrawDepth(SRRenderer* r, float depth)` :413
- `int SR_RegisterTransitionShader(SRRenderer* r, int effect, const char* source)` :416
- `void SR_SetLastDrawTransition(SRRenderer* r, int effect, float progress, int incoming, int partner, float seed, float aspect, const float* params)` :417
- `int SR_GetTransitionError(SRRenderer* r, int effect, char* buffer, int size)` :418
- `void SR_SetLastDrawPairTransition(SRRenderer* r, int effect, int role, int pairId, float progress, float seed, float time, float duration, float aspect, int hasFrom, int hasTo, const float* params16)` :421
- `int SR_TransitionFloatLimit()` :423
- `void SR_SetLastDrawTransitionExtras(SRRenderer* r, int count, const float* values)` :425
- `void SR_SetLastDrawSceneRole(SRRenderer* r, int role)` :430
- `void SR_SetLastDrawLiveTex(SRRenderer* r, int role, float specular, float shininess)` :431
- `int SR_BeginSceneBlock(SRRenderer* r, const float* viewProj16, const float* eye3, int overrideLights, const float* ambientRgb, const SRLight* lights, int lightCount)` :432
- `int SR_EndSceneBlock(SRRenderer* r)` :433
- `int SR_SetLastDrawAux(SRRenderer* r, int flags, void* depthTex, void* depthShared, uint64_t depthSharedId, uint64_t depthFence, void* matteTex, void* matteShared, uint64_t matteSharedId, uint64_t matteFence)` :437
- `void* SR_UploadAuxPixels(SRRenderer* r, const void* pixels, int width, int height, int layout, uint64_t frameId)` :440
- `int SR_SetLastDrawTemporal(SRRenderer* r, int count, int minOffset, void** tex, void** shared, const uint64_t* sharedIds, const uint64_t* fences)` :444
- `int SR_SetLastDrawTemporalRing(SRRenderer* r, int clipId, int count, int minOffset, const int64_t* keys, void** tex, void** shared, const uint64_t* sharedIds, const uint64_t* fences)` :446
- `int SR_TemporalRingHas(SRRenderer* r, int clipId, int64_t key)` :448
- `int SR_RegisterEffectShader(SRRenderer* r, int effect, const char* source)` :452
- `int SR_RegisterEffectPasses(SRRenderer* r, int effect, const SRPassDesc* passes, int count)` :472
- `int SR_SetEffectTextureSet(SRRenderer* r, int set, int width, int height, int layers, int channels, const unsigned char* pixels, int srgb)` :475
- `int SR_SetEffectTextureSetEx(SRRenderer* r, int set, int width, int height, int layers, int channels, int format, const void* pixels, int srgb, int flags)` :478
- `void SR_SetLastDrawEffects(SRRenderer* r, int count, const int* effects, const float* params, float time, float aspect)` :479
- `void SR_SetLastDrawEffectMasks(SRRenderer* r, int count, const float* masks, int pointCount, const float* points)` :482
- `int SR_EffectFloatLimit()` :484
- `void SR_SetLastDrawEffectExtras(SRRenderer* r, int count, const float* extras)` :486
- `int SR_GetEffectError(SRRenderer* r, int effect, char* buffer, int size)` :487
- `int SR_TextAtlasSize(SRRenderer* r)` :500
- `int SR_TextAtlasUpload(SRRenderer* r, int x, int y, int width, int height, const void* bgra, int stride)` :503
- `int SR_AddLayerText(SRRenderer* r, int slot, int width, int height, const SRTextQuad* quads, int count, const float* model, float opacity, int flags)` :508
- `int SR_TextShadowSupported(SRRenderer* r)` :514
- `int SR_SetLastTextShadow(SRRenderer* r, const SRTextQuad* maskQuads, int count, float blur, float spread, float scale)` :515

### `Native/VideoDecoder/Tracker.h` (8)
- `void tk_default_options(TkOptions *o)` :80
- `TkTracker * tk_create(const TkOptions *o)` :83
- `void tk_destroy(TkTracker *t)` :84
- `void tk_init_roi(const TkTracker *t, float x, float y, TkRoi *roi)` :87
- `int tk_init(TkTracker *t, const unsigned char *gray, int pitch, const TkRoi *roi, float x, float y, TkInitInfo *info)` :91
- `void tk_next_roi(const TkTracker *t, TkRoi *roi)` :94
- `int tk_track(TkTracker *t, const unsigned char *gray, int pitch, const TkRoi *roi, TkResult *res)` :98
- `int tk_correct(TkTracker *t, const unsigned char *gray, int pitch, const TkRoi *roi, float x, float y)` :102

### `Native/VideoDecoder/VideoDecoder.h` (18)
- `VdDecoder * vd_create(void *d3d11_device, int gpu_index, unsigned flags)` :139
- `void vd_destroy(VdDecoder *d)` :140
- `void * vd_d3d11_device(VdDecoder *d)` :143
- `const char * vd_gpu_name(VdDecoder *d)` :146
- `void * vd_shared_fence_handle(VdDecoder *d)` :149
- `unsigned long long vd_adapter_luid(VdDecoder *d)` :152
- `int vd_set_consumer_fence(VdDecoder *d, void *shared_fence_handle)` :156
- `void vd_consumer_submitted(VdDecoder *d, unsigned long long fence_value)` :160
- `VdClip * vd_open(VdDecoder *d, const char *path_utf8, VdClipInfo *info)` :163
- `void vd_close(VdClip *c)` :164
- `int vd_get_frame(VdDecoder *d, VdClip *c, double seconds, VdFrame *out)` :169
- `void * vd_texture_create(VdDecoder *d, int width, int height, int levels, const void *const *pixels, const int *row_pitches)` :178
- `void vd_texture_release(void *texture)` :179
- `int vd_read_luma(VdDecoder *d, VdClip *c, double seconds, int x, int y, int w, int h, unsigned char *dst, int dst_pitch, double *pts_out)` :187
- `int vd_get_frame_dev(VdDecoder *d, VdClip *c, double seconds, VdDevFrame *out)` :210
- `int vd_device_uuid(VdDecoder *d, unsigned char *uuid_out)` :212
- `int vd_clip_decoder(VdClip *c, char *reason, int reason_len, int *idle_ms)` :224
- `const char * vd_last_error(void)` :228
