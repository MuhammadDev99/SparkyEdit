# AudioRT.dll: ray traced spatial audio on the GPU (CUDA, NVIDIA only). Built only when the CUDA toolkit is found (see ../CMakeLists.txt).
# The CUDA runtime is linked statically: no cudart DLL has to ship next to the exe (the NVIDIA driver is all the user needs).
add_library(AudioRT SHARED
    AudioRT.cu
    AudioRT.h
    ArtCompat.h
)

set_target_properties(AudioRT PROPERTIES
    CUDA_STANDARD 17
    CUDA_STANDARD_REQUIRED ON
    CUDA_RUNTIME_LIBRARY Static
    CUDA_SEPARABLE_COMPILATION OFF
    POSITION_INDEPENDENT_CODE ON
)

# One binary for the common NVIDIA generations (Turing 75, Ampere 80 / 86, Ada 89, Hopper 90, Blackwell 120), with PTX for newer cards.
if(NOT DEFINED AUDIORT_CUDA_ARCHITECTURES)
    set(AUDIORT_CUDA_ARCHITECTURES "75;80;86;89;90")
endif()
set_target_properties(AudioRT PROPERTIES CUDA_ARCHITECTURES "${AUDIORT_CUDA_ARCHITECTURES}")

target_compile_options(AudioRT PRIVATE $<$<COMPILE_LANGUAGE:CUDA>:--use_fast_math -lineinfo --expt-relaxed-constexpr>)

# cuFFT for the live streams (static when the toolkit has it, so no cufft64 DLL has to ship; the hand written kernels remain as the fallback if a plan cannot be created)
find_package(CUDAToolkit REQUIRED)
if(TARGET CUDA::cufft_static)
    target_link_libraries(AudioRT PRIVATE CUDA::cufft_static)
else()
    target_link_libraries(AudioRT PRIVATE CUDA::cufft)
endif()
