# VideoDecoder.dll: GPU video decoding (FFmpeg + D3D11VA) and still-image textures. Plain MSVC + Windows SDK + the FFmpeg shared build.
# The source links d3d11 / dxgi / d3dcompiler / avformat / avcodec / avutil itself (#pragma comment).

if(WIN32)
    # Import libraries: the ones that ship with FFmpeg, otherwise made from the .def files (the shared build may only contain .def files).
    set(IMPLIB_DIR "${CMAKE_CURRENT_BINARY_DIR}/implib")
    file(MAKE_DIRECTORY "${IMPLIB_DIR}")

    set(_lib_exe "${CMAKE_AR}")
    if(NOT _lib_exe OR NOT EXISTS "${_lib_exe}")
        get_filename_component(_cl_dir "${CMAKE_CXX_COMPILER}" DIRECTORY)
        find_program(_lib_exe NAMES lib HINTS "${_cl_dir}")
    endif()

    foreach(_name avcodec avformat avutil)
        if(NOT EXISTS "${FFMPEG_DIR}/lib/${_name}.lib" AND NOT EXISTS "${IMPLIB_DIR}/${_name}.lib")
            file(GLOB _defs "${FFMPEG_DIR}/lib/${_name}-*.def")
            if(NOT _defs)
                message(FATAL_ERROR "Neither ${_name}.lib nor ${_name}-*.def found in ${FFMPEG_DIR}/lib")
            endif()
            if(NOT _lib_exe)
                message(FATAL_ERROR "lib.exe (MSVC librarian) not found: it is needed to make ${_name}.lib from its .def file.")
            endif()
            list(GET _defs 0 _def)
            message(STATUS "Making import library ${_name}.lib from ${_def}")
            execute_process(
                COMMAND "${_lib_exe}" /nologo /machine:x64 "/def:${_def}" "/out:${IMPLIB_DIR}/${_name}.lib"
                RESULT_VARIABLE _result OUTPUT_QUIET)
            if(NOT _result EQUAL 0)
                message(FATAL_ERROR "lib.exe failed for ${_name} (exit code ${_result}).")
            endif()
        endif()
    endforeach()

    add_library(VideoDecoder SHARED
        VideoDecoder.cpp
        VideoDecoder.h
        Tracker.cpp
        Tracker.h
    )

    target_include_directories(VideoDecoder PRIVATE "${FFMPEG_DIR}/include" "${CMAKE_CURRENT_SOURCE_DIR}")
    target_link_directories(VideoDecoder PRIVATE "${FFMPEG_DIR}/lib" "${IMPLIB_DIR}")
    target_compile_features(VideoDecoder PRIVATE cxx_std_17)

    if(MSVC)
        target_compile_options(VideoDecoder PRIVATE /W3 /EHsc)
    endif()

    # Statically linked C runtime (/MT), as the DLL has always been built
    set_target_properties(VideoDecoder PROPERTIES
        MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>"
        FOLDER SparkyEdit
    )
else()
    add_library(VideoDecoder SHARED
        VideoDecoder_Linux.cpp
        NvdecDirect.cpp
        NvdecDirect.h
        VideoDecoder.h
        Tracker.cpp
        Tracker.h
    )
    if(SPARKY_USE_PORTABLE_FFMPEG)
        target_include_directories(VideoDecoder PRIVATE "${FFMPEG_DIR}/include" "${CMAKE_CURRENT_SOURCE_DIR}")
        target_link_directories(VideoDecoder PRIVATE "${FFMPEG_DIR}/lib")
        target_link_libraries(VideoDecoder PRIVATE avformat avcodec swscale swresample avutil)
    else()
        target_include_directories(VideoDecoder PRIVATE "${CMAKE_CURRENT_SOURCE_DIR}")
        target_link_libraries(VideoDecoder PRIVATE PkgConfig::FFMPEG)
    endif()
    # cuda.h (driver API types only; libcuda.so.1 is loaded with dlopen at run time, so machines without NVIDIA still load this library)
    target_include_directories(VideoDecoder PRIVATE "${CMAKE_CURRENT_SOURCE_DIR}/../ThirdParties/cuda-headers")
    # ffnvcodec dynlink headers (MIT): NvdecDirect.cpp loads libcuda / libnvcuvid with dlopen through them
    target_include_directories(VideoDecoder PRIVATE "${CMAKE_CURRENT_SOURCE_DIR}/../ThirdParties/nv-codec-headers/include")
    target_link_libraries(VideoDecoder PRIVATE ${CMAKE_DL_LIBS})
    target_compile_features(VideoDecoder PRIVATE cxx_std_17)
    target_compile_definitions(VideoDecoder PRIVATE VIDEODECODER_EXPORTS)
    target_link_options(VideoDecoder PRIVATE "-Wl,--disable-new-dtags")
    set_target_properties(VideoDecoder PROPERTIES
        CXX_VISIBILITY_PRESET hidden
        VISIBILITY_INLINES_HIDDEN ON
        BUILD_WITH_INSTALL_RPATH ON
        INSTALL_RPATH "$ORIGIN"
    )
endif()
