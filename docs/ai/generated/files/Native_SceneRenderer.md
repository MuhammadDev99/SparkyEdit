# Native/SceneRenderer (generated file list)

## Native/SceneRenderer/
- `RtCutoutPack.h` (242) types WordAllocator - RtCutoutPack: the plain C++ half of alpha tested ray traced shadows (no Diligent, no Windows: unit tested on its own, see Tests/CutoutPackTest.cpp).
- `RtShadows.cpp` (1001)  - RtShadows.cpp: see RtShadows.h.
- `RtShadows.h` (217) types Instance, DirtyBox, Stats, CutoutPool, Slot - RtShadows: the acceleration structures behind the RAY TRACED SUN SHADOW.
- `SceneMath.h` (135) types Mat4 - SceneMath.h: tiny row-major 4x4 helpers shared by the SceneRenderer modules and RtShadows.h (System.Numerics convention, row vectors).
- `SceneRenderer.h` (519) 146 exports; types SRLight, SRFrameStats, SRParticle, SREmitter, SREmitterPicture - SceneRenderer: a thin flat-C layer over Diligent Engine, called from C# through P/Invoke.
- `ShadowPerf.h` (581) types DrawStat, DrawTable, Accum, Bind, Scoped - ShadowPerf.h: nanosecond time of every phase of the shadow work (and of the frame around it), summed since the renderer was made.

## Native/SceneRenderer/Api/
- `D3D12Api.cpp` (307) 8 exports - Api/D3D12Api.cpp: the process wide D3D12 device, still image textures, the decoder fences (SR_InitD3D12 ...).
- `DevFrames.cpp` (298) 4 exports; types DevImport, VkFns, RendererVk - Api/DevFrames.cpp: Linux zero-copy video layers.
- `FrameApi.cpp` (265) 25 exports - Api/FrameApi.cpp: frame control and statistics (SR_BeginFrame, SR_EndFrame, SR_Redraw, SR_Clear, SR_GetFrameStats, shadow perf).
- `Layers.cpp` (1372) 47 exports - Api/Layers.cpp: queueing flat layers: pictures, zero copy decoder textures (SR_AddLayer*).
- `Lifecycle.cpp` (265) 7 exports - Api/Lifecycle.cpp: creating, resizing and destroying renderers (SR_Create*, SR_Destroy, SR_Resize, SR_LastError).
- `Models.cpp` (545) 16 exports - Api/Models.cpp: queueing built-in meshes and imported model parts (SR_AddMesh*, SR_Model*).
- `ReadbackApi.cpp` (638) 7 exports; types PSIn, PSIn - Api/ReadbackApi.cpp: CPU readback of the finished canvas texture (the picture at the project's resolution, BEFORE the letterboxed blit into the window: no surround, no viewer overlay).
- `SceneSettings.cpp` (262) 29 exports - Api/SceneSettings.cpp: scene settings: camera, lights, shadows, fidelity, culling, bulb settings.
- `ViewApi.cpp` (149) 6 exports - Api/ViewApi.cpp: the overlay and the scene view: camera, geometry, HUD pictures.
- `VkAdapterLookup.cpp` (545) types PciSlot, XProbe, Info - Api/VkAdapterLookup.cpp: selects the configured Vulkan GPU by PCI slot (SPARKYEDIT_VK_PCI_SLOT) for Diligent and exports a lightweight Vulkan instance layer (VK_LAYER_SPARKY_device_select) that rotates the chosen GPU to 

## Native/SceneRenderer/Diagnostics/
- `CrashLog.cpp` (699) types CompileEvent, ThreadSnap - CrashLog.cpp: crash diagnostics: the vectored exception handler, the crash log and DRED.
- `GpuTiming.cpp` (209)  - Diagnostics/GpuTiming.cpp: GPU timestamp queries and their read back.

## Native/SceneRenderer/Frame/
- `Backdrop.cpp` (188)  - Frame/Backdrop.cpp: Stage 07 of the VFX unlock plan, the BACKDROP of an effect (marker `sparky:backdrop`, FetchBackdrop in Shaders/LayerShaders.h kPSBackdropDecl).
- `BlendComposite.cpp` (132)  - Frame/BlendComposite.cpp: blend modes (Opacity > Blend Mode).
- `Canvas.cpp` (595) types IsoMergeState, VSOut - Frame/Canvas.cpp: the offscreen canvas texture and the black background quad.
- `ChainPlanner.cpp` (274)  - Frame/ChainPlanner.cpp: see ChainPlanner.h.
- `ChainPlanner.h` (93) types FxClass, EffectSourceInfo, PlanInput, PlanPass, PassPlan - Frame/ChainPlanner.h: the effect chain planner (docs/writing-effects.md).
- `DepthGrid.cpp` (147)  - Frame/DepthGrid.cpp: the DEPTH MESH of the 3D scene (Stage 10 of the VFX unlock plan, docs/vfx-unlock/stage-10-depth-mesh.md).
- `DepthOfField.cpp` (306)  - Frame/DepthOfField.cpp: the camera's Depth of Field (SR_SetDepthOfField).
- `DrawMesh.cpp` (213)  - Frame/DrawMesh.cpp: drawing one mesh / model part.
- `EffectTextures.cpp` (454) 2 exports; types Mip, Mip16 - Frame/EffectTextures.cpp: the IMAGE SETS of shader effects (the "textures" of a .speffect).
- `GaussianBlur.cpp` (415)  - Frame/GaussianBlur.cpp: the GPU Gaussian blur of the "Gaussian Blur" effect (Effects/Blur/gaussianblur.*).
- `HalfFloat.h` (48)  - Frame/HalfFloat.h: IEEE 754 binary16 <-> binary32, no dependencies (builds the mip chain of an RGBA16F image set, Frame/EffectTextures.cpp).
- `InlinePasses.cpp` (488) types StageRestore - Frame/InlinePasses.cpp: the effect passes of adjustment layers and isolated 3D objects.
- `LayerSlots.cpp` (143)  - Frame/LayerSlots.cpp: the per layer slots: constant buffers, textures and bindings.
- `Lighting.cpp` (100)  - Frame/Lighting.cpp: uploading the scene lights and ray traced shadow settings to the light constant buffer.
- `MultiPass.cpp` (413)  - Frame/MultiPass.cpp: Stage 06 of the VFX unlock plan, MULTI PASS EFFECTS (`"passes"` in a .speffect, docs/vfx-unlock/stage-06-multipass-effects.md).
- `Overlay.cpp` (265)  - Frame/Overlay.cpp: the viewer overlay, the scene view geometry and the HUD pictures.
- `PairComposite.cpp` (78)  - Frame/PairComposite.cpp: Stage 03 pair transitions.
- `PassExecutor.cpp` (1393) types LayerSource, Cand, Fnv, StageRestore, PassRes - Frame/PassExecutor.cpp: the effect passes.
- `Present.cpp` (694)  - Frame/Present.cpp: pass 2: canvas -> window blit and present, the device lost check, and the Draw entry point.
- `RenderCanvas.cpp` (1986) types PairLive, IsoRange - Frame/RenderCanvas.cpp: pass 1: compositing every queued draw into the canvas texture.
- `SkyWeather.cpp` (329)  - Frame/SkyWeather.cpp: the Sky clip (SR_SetSky).
- `Temporal.cpp` (260)  - Frame/Temporal.cpp: Stage 08 of the VFX unlock plan, TEMPORAL ACCESS for effects (marker `sparky:time(min, max)`, FetchAt in Shaders/LayerShaders.h kPSTimeDecl).
- `TextShadow.cpp` (271)  - Frame/TextShadow.cpp: the GPU drop shadow of text layers.

## Native/SceneRenderer/Internal/
- `Common.h` (139)  - Common.h: platform macros, third party includes and the few constants / helpers every module uses.
- `CrashLog.h` (114) types CtxLock, NativeScope - CrashLog.h: crash diagnostics and the guards around every native entry point.
- `Globals.cpp` (33)  - Globals.cpp: definitions of the process wide state declared in Globals.h.
- `Globals.h` (58) types D12Global - Globals.h: the few pieces of process wide state (shared by every renderer window).
- `RendererContext.h` (1071) types SRRenderer, OutputDesc, AuxExtTex, TmpArray, TmpRingEntry - pragma once SceneRenderer.dll: composites decoded video layers (BGRA / NV12 / I420) and real 3D meshes (cube, sphere) on Diligent Engine (D3D11 or D3D12).
- `Types.h` (804) types HudConsts, ViewVertex, TextConsts, TsConsts, TextVertex - Types.h: the plain data structs the renderer passes around: shader constant blocks, draw commands, slots, mesh data.

## Native/SceneRenderer/Pipelines/
- `BlitOverlayPipelines.cpp` (175)  - Pipelines/BlitOverlayPipelines.cpp: the canvas -> window blit pipelines and the viewer overlay pipeline.
- `BlurPipeline.cpp` (98)  - Pipelines/BlurPipeline.cpp: the four pipelines of the GPU Gaussian blur (convert, reduce from the layer, reduce, blur; shaders in Shaders/BlurShaders.h).
- `EffectPipeline.cpp` (752) types Tok - Pipelines/EffectPipeline.cpp: the pipelines of the shader effects (the Effects panel).
- `LayerPipeline.cpp` (486)  - Pipelines/LayerPipeline.cpp: the flat layer pipeline (video / image quads) and the MSAA sample count pick.
- `MeshPipeline.cpp` (398) types Face - Pipelines/MeshPipeline.cpp: the built-in mesh pipeline and the cube / sphere geometry.
- `ModelPipeline.cpp` (342)  - Pipelines/ModelPipeline.cpp: the pipelines for imported glTF model parts.
- `ParticlePipeline.cpp` (473)  - Pipelines/ParticlePipeline.cpp: the GPU particle pass (SR_AddParticles).
- `TextShadowPipeline.cpp` (158)  - Pipelines/TextShadowPipeline.cpp: the pipelines of the GPU drop shadow of text layers (mask, jump flood, dilate, downsample, blur).
- `TransitionPipeline.cpp` (216)  - Pipelines/TransitionPipeline.cpp: the shader transitions' pipelines.
- `ViewPipelines.cpp` (127)  - Pipelines/ViewPipelines.cpp: the scene view pipelines (host geometry and HUD pictures).

## Native/SceneRenderer/Shaders/
- `BlendShaders.h` (137) types PSIn - BlendShaders.h: the HLSL of the blend mode composite (kBlendPS).
- `BlurShaders.h` (152)  - BlurShaders.h: HLSL for the GPU Gaussian blur of the "Gaussian Blur" effect (see Frame/GaussianBlur.cpp).
- `DepthMeshUse.h` (20)  - Shaders/DepthMeshUse.h: the kill switch of the depth mesh (Stage 10 of the VFX unlock plan).
- `DofShaders.h` (125)  - DofShaders.h: HLSL for the camera's Depth of Field (see Frame/DepthOfField.cpp).
- `LayerShaders.h` (1144) types VSOut, VSOut, PSIn, PSIn, TransitionInput - LayerShaders.h: HLSL source strings (kVS, kPS).
- `MaskShaders.h` (1382)  - MaskShaders.h: HLSL source strings (kMaskCommonCS, kMaskResolveCS, kMaskNearestCS, kMaskTraceCS, kMaskTraceMainCS + kMaskTraceMain2CS, kMaskUpCS, kMaskBlurCS).
- `MeshShaders.h` (615) types VSIn, VSOut, PSIn, PSIn, VSIn - MeshShaders.h: HLSL source strings (kMeshCommon, kMeshVS, kMeshPS, kMeshSampleBase, kMeshPS2, kMeshDepthPS).
- `MultiPassShaders.h` (71)  - Shaders/MultiPassShaders.h: the HLSL a pass of a MULTI PASS effect (Stage 06 of the VFX unlock plan, `"passes"` in a .speffect) gets on top of the usual effect declarations.
- `ParticleShaders.h` (654) types VSIn, PSIn, PSIn, PSIn - ParticleShaders.h: HLSL of the GPU particle pass (SR_AddParticles).
- `RtTraceShaders.h` (386)  - RtTraceShaders.h: HLSL source strings (kRtTraceCore, kMeshPSRt).
- `ScreenShaders.h` (177) types VSOut, PSIn, VSOut, PSIn, PSIn - ScreenShaders.h: HLSL source strings (kBlitVS, kBlitPS, kOverlayVS, kOverlayPS, kGeoVS, kGeoPS, kHudVS, kHudPS).
- `SkyShaders.h` (559)  - SkyShaders.h: HLSL for the Sky clip (see Frame/SkyWeather.cpp).
- `SparkyFront.gen.h` (121)  - GENERATED by tools/gen_sparky_std.py from SparkyStd.hlsl.
- `SparkyStd.gen.h` (880)  - GENERATED by tools/gen_sparky_std.py from SparkyStd.hlsl.
- `SparkyStd.hlsl` (1002)  - SparkyStd.hlsl: the Sparky standard shader library.
- `SparkyStdTex.gen.h` (76)  - GENERATED by tools/gen_sparky_std.py from SparkyStdTex.hlsl.
- `SparkyStdTex.hlsl` (81)  - SparkyStdTex.hlsl: the texture helpers of the Sparky standard shader library (Stage 04).
- `SparkyStdUse.h` (175)  - Shaders/SparkyStdUse.h: how the renderer puts the Sparky standard shader library (Stage 01 of the VFX unlock plan) into a shader.
- `TextShadowShaders.h` (183) types PSIn, PSIn - TextShadowShaders.h: HLSL for the GPU drop shadow of a text layer (mask -> spread by jump flooding -> downsample -> separable Gaussian).

## Native/SceneRenderer/Shadows/
- `MaskPass.cpp` (430)  - Shadows/MaskPass.cpp: the shadow mask pass (trace, filter up, denoise) and its governor.
- `MaskPipelines.cpp` (313)  - Shadows/MaskPipelines.cpp: the shadow mask compute pipelines and textures.
- `RtBinding.cpp` (123)  - Shadows/RtBinding.cpp: ray query shader probing and binding the TLAS into the receiver pipelines.
- `RtFrame.cpp` (265)  - Shadows/RtFrame.cpp: per frame ray traced shadow setup: gathering casters and the TLAS update.
- `ShadowMap.cpp` (505)  - Shadows/ShadowMap.cpp: Normal (non-raytraced) cascaded directional shadow map for the Sun.
