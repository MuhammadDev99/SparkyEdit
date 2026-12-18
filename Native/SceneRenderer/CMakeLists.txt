# SceneRenderer.dll: a thin flat-C layer over Diligent Engine (D3D11, attaches to the video decoder's device).
# It links the engine as shared libraries; copy_required_dlls puts the engine and shader compiler DLLs next to SceneRenderer.dll.
set(SCENE_RENDERER_SOURCES
    RtCutoutPack.h
    RtShadows.cpp
    RtShadows.h
    SceneMath.h
    SceneRenderer.h
    ShadowPerf.h
    Internal/Common.h
    Internal/CrashLog.h
    Internal/Globals.cpp
    Internal/Globals.h
    Internal/RendererContext.h
    Internal/Types.h
    Shaders/BlendShaders.h
    Shaders/BlurShaders.h
    Shaders/DofShaders.h
    Shaders/SkyShaders.h
    Shaders/LayerShaders.h
    Shaders/MaskShaders.h
    Shaders/MeshShaders.h
    Shaders/MultiPassShaders.h
    Shaders/ParticleShaders.h
    Shaders/RtTraceShaders.h
    Shaders/ScreenShaders.h
    Shaders/SparkyFront.gen.h
    Shaders/SparkyStd.gen.h
    Shaders/SparkyStdTex.gen.h
    Shaders/SparkyStdUse.h
    Shaders/TextShadowShaders.h
    Pipelines/BlitOverlayPipelines.cpp
    Pipelines/BlurPipeline.cpp
    Pipelines/EffectPipeline.cpp
    Pipelines/LayerPipeline.cpp
    Pipelines/TextShadowPipeline.cpp
    Pipelines/MeshPipeline.cpp
    Pipelines/ModelPipeline.cpp
    Pipelines/ParticlePipeline.cpp
    Pipelines/TransitionPipeline.cpp
    Pipelines/ViewPipelines.cpp
    Frame/Backdrop.cpp
    Frame/Temporal.cpp
    Frame/BlendComposite.cpp
    Frame/Canvas.cpp
    Frame/ChainPlanner.cpp
    Frame/HalfFloat.h
    Frame/PassExecutor.cpp
    Frame/InlinePasses.cpp
    Frame/DepthGrid.cpp
    Frame/DepthOfField.cpp
    Frame/DrawMesh.cpp
    Frame/EffectTextures.cpp
    Frame/GaussianBlur.cpp
    Frame/MultiPass.cpp
    Frame/LayerSlots.cpp
    Frame/Lighting.cpp
    Frame/Overlay.cpp
    Frame/PairComposite.cpp
    Frame/Present.cpp
    Frame/SkyWeather.cpp
    Frame/RenderCanvas.cpp
    Frame/TextShadow.cpp
    Shadows/MaskPass.cpp
    Shadows/MaskPipelines.cpp
    Shadows/RtBinding.cpp
    Shadows/RtFrame.cpp
    Shadows/ShadowMap.cpp
    Diagnostics/CrashLog.cpp
    Diagnostics/GpuTiming.cpp
    Api/D3D12Api.cpp
    Api/DevFrames.cpp
    Api/FrameApi.cpp
    Api/Layers.cpp
    Api/Lifecycle.cpp
    Api/Models.cpp
    Api/ReadbackApi.cpp
    Api/SceneSettings.cpp
    Api/ViewApi.cpp
    Api/VkAdapterLookup.cpp
)

add_library(SceneRenderer SHARED ${SCENE_RENDERER_SOURCES})

# Folders in the IDE follow the folders on disk (Internal, Shaders, Pipelines, Frame, Shadows, Diagnostics, Api).
source_group(TREE "${CMAKE_CURRENT_SOURCE_DIR}" FILES ${SCENE_RENDERER_SOURCES})

target_include_directories(SceneRenderer PRIVATE
    "${DILIGENT_CORE_DIR}"
    "${DILIGENT_CORE_DIR}/ThirdParty/Vulkan-Headers/include"
    "${CMAKE_CURRENT_SOURCE_DIR}"
)

set_target_properties(SceneRenderer PROPERTIES
    CXX_STANDARD 17
    CXX_STANDARD_REQUIRED ON
    FOLDER SparkyEdit
)
if(NOT WIN32)
    set_target_properties(SceneRenderer PROPERTIES
        CXX_VISIBILITY_PRESET hidden
        VISIBILITY_INLINES_HIDDEN ON
        BUILD_WITH_INSTALL_RPATH ON
        INSTALL_RPATH "$ORIGIN"
    )
endif()

target_link_libraries(SceneRenderer PRIVATE Diligent-BuildSettings)

if(D3D11_SUPPORTED)
    target_link_libraries(SceneRenderer PRIVATE Diligent-GraphicsEngineD3D11-shared)
endif()
if(D3D12_SUPPORTED)
    target_link_libraries(SceneRenderer PRIVATE Diligent-GraphicsEngineD3D12-shared)
endif()
if(NOT WIN32)
    target_link_libraries(SceneRenderer PRIVATE Diligent-GraphicsEngineVk-shared)
endif()
if(NOT WIN32)
    target_link_libraries(SceneRenderer PRIVATE dl pthread)
endif()

if(WIN32)
    copy_required_dlls(SceneRenderer)
endif()
