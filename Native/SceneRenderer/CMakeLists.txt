# SceneRenderer.dll: a thin flat-C layer over Diligent Engine (D3D11, attaches to the video decoder's device).
# It links the engine as shared libraries; copy_required_dlls puts the engine and shader compiler DLLs next to SceneRenderer.dll.
add_library(SceneRenderer SHARED
    SceneRenderer.cpp
    SceneRenderer.h
    SceneMath.h
    ShadowSystem.cpp
    ShadowSystem.h
)

target_include_directories(SceneRenderer PRIVATE "${DILIGENT_CORE_DIR}" "${CMAKE_CURRENT_SOURCE_DIR}")

set_target_properties(SceneRenderer PROPERTIES
    CXX_STANDARD 17
    CXX_STANDARD_REQUIRED ON
    FOLDER SparkyEdit
)

target_link_libraries(SceneRenderer PRIVATE Diligent-BuildSettings)

if(D3D11_SUPPORTED)
    target_link_libraries(SceneRenderer PRIVATE Diligent-GraphicsEngineD3D11-shared)
endif()
if(D3D12_SUPPORTED)
    target_link_libraries(SceneRenderer PRIVATE Diligent-GraphicsEngineD3D12-shared)
endif()

copy_required_dlls(SceneRenderer)
