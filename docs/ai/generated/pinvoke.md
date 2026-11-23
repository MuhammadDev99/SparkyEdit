# Native boundary (generated)

C# `[DllImport]` declarations vs. exported functions found in `Native/`. When you add/rename/remove a native export, the matching C# `extern` must change in the same commit; the rebuilt DLL must be copied next to the exe (see BuildDlls.py).

## C# imports of the app's own native DLLs

### `Features/Tracking/NativeTracker.cs`  (8 imported functions)
DLL: `VideoDecoder`

`tk_default_options`:133, `tk_create`:136, `tk_destroy`:139, `tk_init_roi`:142, `tk_init`:145, `tk_next_roi`:148, `tk_track`:151, `tk_correct`:154

### `PlaybackPipeline/AudioOutput/Spatial/NativeAudioRT.cs`  (15 imported functions)
DLL: `AudioRT`

`art_last_error`:84, `art_init`:87, `art_shutdown`:90, `art_set_materials`:93, `art_mesh_create`:96, `art_mesh_destroy`:99, `art_render`:102, `art_mesh_prepare`:105, `art_stream_create`:108, `art_stream_destroy`:111, `art_stream_set_scene`:114, `art_stream_push_source`:117, `art_stream_reset`:120, `art_stream_step`:123, `art_stream_collect`:126

### `PlaybackPipeline/GpuRendering/DiligentRenderer.EffectPerf.cs`  (3 imported functions)
DLL: `SceneRenderer`

`SR_GetEffectChainDiag`:26, `SR_GetEffectClassReport`:29, `SR_GetEffectCompileReport`:32

### `PlaybackPipeline/GpuRendering/DiligentRenderer.Readback.cs`  (1 imported function)
DLL: `SceneRenderer`

`SR_ReadCanvas`:12

### `PlaybackPipeline/GpuRendering/DiligentRenderer.SceneTransition.cs`  (4 imported functions)
DLL: `SceneRenderer`

`SR_SetLastDrawSceneRole`:449, `SR_SetLastDrawLiveTex`:452, `SR_BeginSceneBlock`:455, `SR_EndSceneBlock`:458

### `PlaybackPipeline/GpuRendering/DiligentRenderer.ShadowCost.cs`  (5 imported functions)
DLL: `SceneRenderer`

`SR_ShadowPerfCategory`:28, `SR_ShadowPerfReadState`:31, `SR_ShadowPerfReadHist`:34, `SR_SetShadowCostForce`:37, `SR_GetShadowCostState`:40

### `PlaybackPipeline/GpuRendering/DiligentRenderer.cs`  (103 imported functions)
DLL: `SceneRenderer`

`SR_CreateShared`:3282, `SR_CreateD3D12Shared`:3285, `SR_AddLayerSharedEx`:3295, `SR_Destroy`:3298, `SR_LastError`:3301, `SR_Resize`:3304, `SR_BeginFrame`:3307, `SR_AddLayerTexture`:3310, `SR_AddLayerTextureAlpha`:3313, `SR_AddLayerTextureEx`:3316, `SR_MeshSupported`:3319, `SR_MeshError`:3322, `SR_ModelSupported`:3325, `SR_ModelPartCreate`:3328, `SR_ModelPartRelease`:3332, `SR_ModelPartUpdate`:3335, `SR_AddModelPart`:3338, `SR_AddModelPartEx`:3341, `SR_SetCamera`:3344, `SR_SetSky`:3347, `SR_SetDepthOfField`:3350, `SR_SetLights`:3353, `SR_SetShadows`:3356, `SR_RayTracedShadowsSupported`:3359, `SR_RayTracedShadowsStatus`:3362, `SR_RayTracedShadowsFrameInfo`:3365, `SR_SetCullDistance`:3368, `SR_SetViewPresentInterval`:3371, `SR_SetViewDrawWhilePresenting`:3374, `SR_PresentBusy`:3377, `SR_AsyncPresentDiag`:3380, `SR_SetAsyncPresent`:3383, `SR_SetOffscreen`:3386, `SR_SetFinalQuality`:3389, `SR_SetAsyncPipelines`:3392, `SR_PollPipelines`:3395, `SR_PendingPipelines`:3398, `SR_WaitPresentIdle`:3401, `SR_AsyncPresentStats`:3404, `SR_ShadowPerfCount`:3407, `SR_ShadowPerfName`:3410, `SR_ShadowPerfCpuShadowCount`:3413, `SR_ShadowPerfRead`:3416, `SR_ShadowPerfParent`:3419, `SR_ShadowPerfKind`:3422, `SR_ShadowPerfInCpuSum`:3425, `SR_ShadowPerfDesc`:3428, `SR_ShadowPerfReadMax`:3431, `SR_ShadowPerfTimerCostNs`:3434, `SR_ShadowPerfTopDraws`:3437, `SR_SetFidelity`:3440, `SR_SetLastDrawUnlit`:3443, `SR_SetLastDrawCrop`:3446, `SR_SetLastDrawBlend`:3449, `SR_SetLastDrawDepth`:3452, `SR_RegisterTransitionShader`:3455, `SR_SetLastDrawTransition`:3458, `SR_SetLastDrawPairTransition`:3461, `SR_SetLastDrawAux`:3465, `SR_SetLastDrawTemporal`:3469, `SR_SetLastDrawTemporalRing`:3473, `SR_TemporalRingHas`:3476, `SR_GetTransitionError`:3479, `SR_RegisterEffectShader`:3482, `SR_RegisterEffectPasses`:3486, `SR_SetEffectTextureSet`:3489, `SR_SetEffectTextureSetEx`:3493, `SR_AddAdjustment`:3496, `SR_BeginIsolate`:3499, `SR_EndIsolate`:3502, `SR_SetLastDrawEffects`:3505, `SR_SetLastDrawEffectMasks`:3508, `SR_GetEffectError`:3511, `SR_ParticlesSupported`:3514, `SR_ParticleStride`:3517, `SR_EmittersSupported`:3520, `SR_AddEmitter`:3523, `SR_EmitterPicturesSupported`:3526, `SR_DepthGridSupported`:3529, `SR_SetLastDrawDepthGrid`:3532, `SR_SetLastEmitterPicture`:3535, `SR_AddParticles`:3539, `SR_AddMesh`:3542, `SR_AddMeshWarped`:3545, `SR_ReleaseExternalTextures`:3548, `SR_EndFrame`:3551, `SR_Redraw`:3554, `SR_Clear`:3557, `SR_SetOverlay`:3560, `SR_SetViewTransform`:3563, `SR_SetViewCamera`:3566, `SR_SetViewGeometry`:3569, `SR_GetFrameStats`:3572, `SR_SetRayTracedShadowsMode`:3575, `SR_SetContactHardeningShadows`:3578, `SR_SetBulbShadows`:3581, `SR_RayTracedShadowsBench`:3584, `SR_SetHudImage`:3587, `SR_TextAtlasSize`:3590, `SR_TextAtlasUpload`:3593, `SR_AddLayerText`:3596, `SR_TextShadowSupported`:3600, `SR_SetLastTextShadow`:3603

### `PlaybackPipeline/GpuRendering/RenderBackend.cs`  (6 imported functions)
DLL: `SceneRenderer`

`SR_InitD3D12`:168, `SR_ConsumerFenceHandle`:171, `SR_LastConsumerValue`:174, `SR_TextureCreate`:177, `SR_TextureRelease`:180, `SR_LastError`:183

### `PlaybackPipeline/VideoAndImageDecoding/GpuVideoDecoder.cs`  (15 imported functions)
DLL: `VideoDecoder`

`vd_create`:320, `vd_destroy`:323, `vd_d3d11_device`:326, `vd_gpu_name`:329, `vd_shared_fence_handle`:332, `vd_adapter_luid`:335, `vd_set_consumer_fence`:338, `vd_consumer_submitted`:341, `vd_open`:344, `vd_close`:347, `vd_get_frame`:350, `vd_read_luma`:353, `vd_texture_create`:356, `vd_texture_release`:359, `vd_last_error`:362

## System DLL imports (user32, kernel32, gdi32, ...)

- `Dev/Perf/PerfRecorder.cs`: 12 from `kernel32.dll`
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
- `Features/Panels/ViewerPanel/CameraViewerWindow.RotoBrush.cs`: 1 from `user32.dll`
- `Features/Panels/ViewerPanel/Surface/VideoSurface.cs`: 1 from `gdi32.dll`
- `Features/Panels/ViewerPanel/Surface/VideoSurface.cs`: 17 from `user32.dll`
- `Features/Shared/Services/CursorService/WindowsCursors.cs`: 3 from `gdi32.dll`
- `Features/Shared/Services/CursorService/WindowsCursors.cs`: 2 from `user32.dll`
- `PlaybackPipeline/FrameScheduling/PlaybackEngine.cs`: 2 from `avrt.dll`
- `PlaybackPipeline/FrameScheduling/PlaybackEngine.cs`: 4 from `kernel32.dll`
- `Program.cs`: 2 from `winmm.dll`

## Integrity check

- C# imports with no matching export found by the scanner (0): none
  (the scanner only sees `*_API` / `__declspec(dllexport)` declarations: a few misses are normal; check the name in `Native/` with grep)
- Native exports not imported by C# (4): `SR_AddLayer`, `SR_AddLayerReuse`, `SR_Create`, `SR_SetRayTracedShadows`

## Native exports by file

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

### `Native/SceneRenderer/SceneRenderer.h` (125)
- `SRRenderer* SR_Create(void* hwnd, uint32_t width, uint32_t height, int backend)` :18
- `SRRenderer* SR_CreateShared(void* hwnd, uint32_t width, uint32_t height, void* d3d11Device)` :22
- `void SR_Destroy(SRRenderer* r)` :23
- `const char* SR_LastError()` :24
- `int SR_InitD3D12(uint64_t adapterLuid, void* decoderFenceHandle)` :31
- `void* SR_ConsumerFenceHandle()` :32
- `uint64_t SR_LastConsumerValue()` :33
- `SRRenderer* SR_CreateD3D12Shared(void* hwnd, uint32_t width, uint32_t height)` :34
- `int SR_AddLayerSharedEx(SRRenderer* r, int slot, void* sharedHandle, uint64_t sharedId, uint64_t fenceValue, const float* model, float opacity, int flags)` :36
- `void* SR_TextureCreate(int width, int height, int levels, const void* const* pixels, const int* pitches)` :38
- `void SR_TextureRelease(void* texture)` :39
- `void SR_Resize(SRRenderer* r, uint32_t width, uint32_t height)` :41
- `void SR_BeginFrame(SRRenderer* r, int canvasWidth, int canvasHeight)` :46
- `int SR_AddLayer(SRRenderer* r, int slot, const void* pixels, int width, int height, int layout, const float* model, float opacity)` :48
- `int SR_AddLayerReuse(SRRenderer* r, int slot, int width, int height, int layout, const float* model, float opacity)` :50
- `int SR_AddLayerTexture(SRRenderer* r, int slot, void* d3d11Texture2D, const float* model, float opacity)` :53
- `int SR_AddLayerTextureAlpha(SRRenderer* r, int slot, void* d3d11Texture2D, const float* model, float opacity)` :55
- `void SR_ReleaseExternalTextures(SRRenderer* r)` :57
- `void SR_EndFrame(SRRenderer* r)` :58
- `int SR_AddAdjustment(SRRenderer* r, float opacity)` :62
- `int SR_BeginIsolate(SRRenderer* r)` :68
- `int SR_EndIsolate(SRRenderer* r)` :69
- `void SR_Redraw(SRRenderer* r)` :72
- `void SR_Clear(SRRenderer* r)` :74
- `int SR_ReadCanvas(SRRenderer* r, uint8_t* dst, int dstPitch, int dstCapacity, int* width, int* height)` :80
- `void SR_SetOverlay(SRRenderer* r, const float* quads, int count)` :86
- `void SR_SetViewTransform(SRRenderer* r, float zoom, float panX, float panY)` :90
- `int SR_MeshSupported(SRRenderer* r)` :109
- `const char* SR_MeshError(SRRenderer* r)` :110
- `void SR_SetCamera(SRRenderer* r, float perspectiveDistance)` :113
- `void SR_SetDepthOfField(SRRenderer* r, int enabled, float focusDistance, float amount)` :119
- `void SR_SetSky(SRRenderer* r, int enabled, const float* packed, int floatCount)` :124
- `void SR_SetLights(SRRenderer* r, const float* ambientRgb, const SRLight* lights, int count)` :127
- `int SR_RayTracedShadowsSupported(SRRenderer* r)` :139
- `const char* SR_RayTracedShadowsStatus(SRRenderer* r)` :140
- `void SR_SetRayTracedShadowsMode(SRRenderer* r, int mode)` :141
- `const char* SR_RayTracedShadowsBench(SRRenderer* r)` :142
- `const char* SR_RayTracedShadowsFrameInfo(SRRenderer* r)` :143
- `void SR_SetRayTracedShadows(SRRenderer* r, int enabled)` :144
- `void SR_SetShadows(SRRenderer* r, int enabled, float strength)` :145
- `void SR_SetContactHardeningShadows(SRRenderer* r, int enabled)` :146
- `void SR_SetBulbShadows(SRRenderer* r, int enabled, int maxBulbs, int highQuality, int foliage, int raysPerPixel)` :147
- `void SR_SetFidelity(SRRenderer* r, float shadowSoftness, float shadowBias, float specular)` :152
- `void SR_SetCullDistance(SRRenderer* r, float distance)` :157
- `void SR_SetViewPresentInterval(SRRenderer* r, int interval)` :159
- `int SR_PresentBusy(SRRenderer* r)` :161
- `void SR_SetViewDrawWhilePresenting(SRRenderer* r, int on)` :164
- `void SR_AsyncPresentStats(SRRenderer* r, double* sumMs, double* maxMs, int* count)` :165
- `void SR_AsyncPresentDiag(SRRenderer* r, double* v24)` :167
- `void SR_SetAsyncPresent(SRRenderer* r, int on)` :168
- `void SR_SetOffscreen(SRRenderer* r, int on)` :170
- `void SR_SetFinalQuality(SRRenderer* r, int on)` :172
- `int SR_WaitPresentIdle(SRRenderer* r, int ms)` :173
- `int SR_AddMesh(SRRenderer* r, int mesh, const float* world, float opacity)` :176
- `int SR_AddMeshWarped(SRRenderer* r, int mesh, const float* world, float opacity, const float* corners)` :180
- `int SR_AddLayerTextureEx(SRRenderer* r, int slot, void* d3d11Texture2D, const float* model, float opacity, int flags)` :185
- `void SR_SetViewCamera(SRRenderer* r, const float* viewProj, const float* eye, const float* clearRgb)` :196
- `void SR_GetFrameStats(SRRenderer* r, SRFrameStats* out)` :228
- `int SR_ShadowPerfCount()` :234
- `const char* SR_ShadowPerfName(int phase)` :235
- `int SR_ShadowPerfCpuShadowCount()` :236
- `int SR_ShadowPerfRead(SRRenderer* r, uint64_t* ns, uint64_t* calls, int capacity)` :237
- `int SR_ShadowPerfParent(int phase)` :240
- `int SR_ShadowPerfKind(int phase)` :241
- `int SR_ShadowPerfInCpuSum(int phase)` :242
- `const char* SR_ShadowPerfDesc(int phase)` :243
- `int SR_ShadowPerfReadMax(SRRenderer* r, uint64_t* maxNs, int capacity)` :245
- `int SR_ShadowPerfCategory(int phase)` :251
- `int SR_ShadowPerfReadState(SRRenderer* r, int state, uint64_t* ns, uint64_t* calls, uint64_t* maxNs, int capacity)` :252
- `int SR_ShadowPerfReadHist(SRRenderer* r, int state, int phase, uint32_t* buckets, int capacity)` :253
- `void SR_SetShadowCostForce(SRRenderer* r, int state)` :254
- `int SR_GetShadowCostState(SRRenderer* r)` :255
- `double SR_ShadowPerfTimerCostNs()` :257
- `int SR_ShadowPerfTopDraws(SRRenderer* r, int capacity, int* mesh, int* pass, int* cls, uint32_t* tris, uint64_t* ns, uint64_t* calls, uint64_t* maxNs)` :260
- `const char* SR_GetEffectChainDiag(SRRenderer* r)` :263
- `const char* SR_GetEffectClassReport(SRRenderer* r)` :266
- `void SR_SetAsyncPipelines(SRRenderer* r, int on)` :270
- `int SR_PollPipelines(SRRenderer* r)` :272
- `int SR_PendingPipelines(SRRenderer* r)` :274
- `const char* SR_GetEffectCompileReport(SRRenderer* r)` :277
- `void SR_SetViewGeometry(SRRenderer* r, int pass, const float* verts, int count)` :282
- `void SR_SetHudImage(SRRenderer* r, int id, const unsigned char* bgra, int w, int h, int x, int y)` :286
- `int SR_ParticlesSupported(SRRenderer* r)` :302
- `int SR_ParticleStride()` :305
- `int SR_AddParticles(SRRenderer* r, const SRParticle* particles, int count, float softnessExponent, float wispiness, int additive, float opacity)` :309
- `int SR_EmittersSupported(SRRenderer* r)` :331
- `int SR_AddEmitter(SRRenderer* r, const SREmitter* emitter, float softnessExponent, float wispiness, int additive, float opacity)` :334
- `int SR_EmitterPicturesSupported(SRRenderer* r)` :351
- `int SR_DepthGridSupported(SRRenderer* r)` :354
- `int SR_SetLastDrawDepthGrid(SRRenderer* r, int cols, int rows, const float* z, int zCount, const uint32_t* idx, int idxCount)` :355
- `int SR_SetLastEmitterPicture(SRRenderer* r, const SREmitterPicture* pic, void* colorTex, void* colorShared, uint64_t colorSharedId, uint64_t colorFence, void* depthTex, void* depthShared, uint64_t depthSharedId, uint64_t depthFence, void* matteTex, void* matteShared, uint64_t matteSharedId, uint64_t matteFence)` :359
- `int SR_ModelSupported(SRRenderer* r)` :366
- `int SR_ModelPartCreate(SRRenderer* r, const float* verts, int vertexCount, const unsigned int* indices, int indexCount, const unsigned char* rgba, int texW, int texH, const float* baseColor, int cutout, float cutoff)` :369
- `void SR_ModelPartRelease(SRRenderer* r, int part)` :371
- `int SR_ModelPartUpdate(SRRenderer* r, int part, const float* verts, int vertexCount, const unsigned int* indices, int indexCount)` :374
- `int SR_AddModelPart(SRRenderer* r, int part, const float* world, float opacity, const float* corners24)` :375
- `int SR_AddModelPartEx(SRRenderer* r, int part, const float* world, float opacity, const float* corners24, int filter)` :377
- `void SR_SetLastDrawUnlit(SRRenderer* r, int unlit)` :381
- `void SR_SetLastDrawCrop(SRRenderer* r, float left, float top, float right, float bottom)` :382
- `void SR_SetLastDrawBlend(SRRenderer* r, int mode)` :389
- `void SR_SetLastDrawDepth(SRRenderer* r, float depth)` :391
- `int SR_RegisterTransitionShader(SRRenderer* r, int effect, const char* source)` :394
- `void SR_SetLastDrawTransition(SRRenderer* r, int effect, float progress, int incoming, int partner, float seed, float aspect, const float* params)` :395
- `int SR_GetTransitionError(SRRenderer* r, int effect, char* buffer, int size)` :396
- `void SR_SetLastDrawPairTransition(SRRenderer* r, int effect, int role, int pairId, float progress, float seed, float time, float duration, float aspect, int hasFrom, int hasTo, const float* params16)` :399
- `void SR_SetLastDrawSceneRole(SRRenderer* r, int role)` :404
- `void SR_SetLastDrawLiveTex(SRRenderer* r, int role, float specular, float shininess)` :405
- `int SR_BeginSceneBlock(SRRenderer* r, const float* viewProj16, const float* eye3, int overrideLights, const float* ambientRgb, const SRLight* lights, int lightCount)` :406
- `int SR_EndSceneBlock(SRRenderer* r)` :407
- `int SR_SetLastDrawAux(SRRenderer* r, int flags, void* depthTex, void* depthShared, uint64_t depthSharedId, uint64_t depthFence, void* matteTex, void* matteShared, uint64_t matteSharedId, uint64_t matteFence)` :411
- `int SR_SetLastDrawTemporal(SRRenderer* r, int count, int minOffset, void** tex, void** shared, const uint64_t* sharedIds, const uint64_t* fences)` :415
- `int SR_SetLastDrawTemporalRing(SRRenderer* r, int clipId, int count, int minOffset, const int64_t* keys, void** tex, void** shared, const uint64_t* sharedIds, const uint64_t* fences)` :417
- `int SR_TemporalRingHas(SRRenderer* r, int clipId, int64_t key)` :419
- `int SR_RegisterEffectShader(SRRenderer* r, int effect, const char* source)` :423
- `int SR_RegisterEffectPasses(SRRenderer* r, int effect, const SRPassDesc* passes, int count)` :443
- `int SR_SetEffectTextureSet(SRRenderer* r, int set, int width, int height, int layers, int channels, const unsigned char* pixels, int srgb)` :446
- `int SR_SetEffectTextureSetEx(SRRenderer* r, int set, int width, int height, int layers, int channels, int format, const void* pixels, int srgb, int flags)` :449
- `void SR_SetLastDrawEffects(SRRenderer* r, int count, const int* effects, const float* params, float time, float aspect)` :450
- `void SR_SetLastDrawEffectMasks(SRRenderer* r, int count, const float* masks, int pointCount, const float* points)` :453
- `int SR_GetEffectError(SRRenderer* r, int effect, char* buffer, int size)` :454
- `int SR_TextAtlasSize(SRRenderer* r)` :467
- `int SR_TextAtlasUpload(SRRenderer* r, int x, int y, int width, int height, const void* bgra, int stride)` :470
- `int SR_AddLayerText(SRRenderer* r, int slot, int width, int height, const SRTextQuad* quads, int count, const float* model, float opacity, int flags)` :475
- `int SR_TextShadowSupported(SRRenderer* r)` :481
- `int SR_SetLastTextShadow(SRRenderer* r, const SRTextQuad* maskQuads, int count, float blur, float spread, float scale)` :482

### `Native/VideoDecoder/Tracker.h` (8)
- `void tk_default_options(TkOptions *o)` :80
- `TkTracker * tk_create(const TkOptions *o)` :83
- `void tk_destroy(TkTracker *t)` :84
- `void tk_init_roi(const TkTracker *t, float x, float y, TkRoi *roi)` :87
- `int tk_init(TkTracker *t, const unsigned char *gray, int pitch, const TkRoi *roi, float x, float y, TkInitInfo *info)` :91
- `void tk_next_roi(const TkTracker *t, TkRoi *roi)` :94
- `int tk_track(TkTracker *t, const unsigned char *gray, int pitch, const TkRoi *roi, TkResult *res)` :98
- `int tk_correct(TkTracker *t, const unsigned char *gray, int pitch, const TkRoi *roi, float x, float y)` :102

### `Native/VideoDecoder/VideoDecoder.h` (15)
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
- `const char * vd_last_error(void)` :190
