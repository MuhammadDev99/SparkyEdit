# SparkyEdit native code: builds VideoDecoder.dll and SceneRenderer.dll (and AudioRT.dll when the CUDA toolkit is installed).
# Do not run CMake by hand: run  python BuildDlls.py  in the SparkyEdit folder (it configures, builds and copies the DLLs into lib\).
#
#   Native\
#     SceneRenderer\   SceneRenderer.dll  - composites the layers with Diligent Engine (D3D11, shares the decoder's device)
#     VideoDecoder\    VideoDecoder.dll   - GPU video decoding (FFmpeg + D3D11VA) and still-image textures
#     AudioRT\         AudioRT.dll        - ray traced 3D speaker audio on the GPU (CUDA, NVIDIA). Optional: skipped when nvcc is not found
#     ThirdParties\    DiligentEngine\ (only DiligentCore is built), ffmpeg-*-shared\ (headers, .def/.lib; the DLLs are shipped from here too)
cmake_minimum_required(VERSION 3.16)

project(SparkyEditNative CXX)

set_property(GLOBAL PROPERTY USE_FOLDERS ON)

set(THIRD_PARTIES "${CMAKE_CURRENT_SOURCE_DIR}/ThirdParties")

# ---- Diligent: only the engine core (tools, FX and samples are not needed, and the checkout stays untouched)
set(DILIGENT_CORE_DIR "${THIRD_PARTIES}/DiligentEngine/DiligentCore")
if(NOT EXISTS "${DILIGENT_CORE_DIR}/CMakeLists.txt")
    message(FATAL_ERROR "DiligentCore not found: ${DILIGENT_CORE_DIR}\nPut the DiligentEngine checkout in Native\\ThirdParties\\DiligentEngine.")
endif()

# ---- FFmpeg: the shared build (headers + import libraries or .def files). Newest ffmpeg-* folder, unless -DFFMPEG_DIR=... is given.
set(FFMPEG_DIR "" CACHE PATH "FFmpeg shared build (default: the newest Native/ThirdParties/ffmpeg-* folder)")
if(NOT FFMPEG_DIR)
    file(GLOB _ffmpeg_candidates LIST_DIRECTORIES true "${THIRD_PARTIES}/ffmpeg-*")
    list(SORT _ffmpeg_candidates)
    list(REVERSE _ffmpeg_candidates)
    foreach(_dir IN LISTS _ffmpeg_candidates)
        if(EXISTS "${_dir}/include/libavcodec/avcodec.h")
            set(FFMPEG_DIR "${_dir}" CACHE PATH "FFmpeg shared build" FORCE)
            break()
        endif()
    endforeach()
endif()
if(NOT EXISTS "${FFMPEG_DIR}/include/libavcodec/avcodec.h")
    message(FATAL_ERROR "FFmpeg headers not found.\nPut the FFmpeg 'full_build-shared' folder in Native\\ThirdParties (or pass -DFFMPEG_DIR=...).")
endif()
message(STATUS "FFmpeg: ${FFMPEG_DIR}")

add_subdirectory("${DILIGENT_CORE_DIR}" DiligentCore)
add_subdirectory(SceneRenderer)
add_subdirectory(VideoDecoder)

# ---- AudioRT: only with the CUDA toolkit (nvcc). Without it everything else builds as before and the 3D speaker plays its simple fallback.
include(CheckLanguage)
check_language(CUDA)
if(CMAKE_CUDA_COMPILER)
    enable_language(CUDA)
    message(STATUS "CUDA: ${CMAKE_CUDA_COMPILER} - AudioRT.dll will be built")
    add_subdirectory(AudioRT)
else()
    message(STATUS "CUDA toolkit not found - AudioRT.dll (ray traced 3D audio) is skipped")
endif()
