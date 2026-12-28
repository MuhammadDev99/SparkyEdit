# Native/AudioRT (generated file list)

## Native/AudioRT/
- `ArtCompat.h` (109) types float2, dim3, cudaDeviceProp, V3 - ArtCompat.h - one set of macros so AudioRT.cu is real CUDA when built by nvcc, and plain C++ when built with -DART_CPU_TEST (Tests\art_cpu_test.cpp runs the very same kernels on the CPU, one "thread" after the other, to 
- `AudioRT.cu` (2127) 15 exports; types Tri, BB, I2, Tap, SceneView - AudioRT.cu - ray traced spatial audio on the GPU.
- `AudioRT.h` (146) 15 exports - AudioRT.h - flat C API of AudioRT.dll: ray traced spatial audio on the GPU (CUDA).

## Native/AudioRT/Tests/
- `art_cpu_test.cpp` (137)  - Runs the kernels of AudioRT.cu on the CPU (ART_CPU_TEST) and checks the acoustics against textbook numbers.
- `door_sweep_test.cpp` (41)  - door sweep: direct sound level (dB) while the listener walks past a doorway, offline path (k_direct) include "../AudioRT.cu" // g++ -O1 -std=c++17 -DART_CPU_TEST door_sweep_test.cpp -o door_sweep && ./door_sweep include
- `live_protocol.cpp` (113) types V, Run - Drives AudioRT's stream API exactly like SpatialLive.cs does (segment-time source, delay carry, AlignDirect reference, reset with preroll after a seek).
- `stream_smoke.cpp` (67)  - CPU smoke run of the live stream (not a test suite): g++ -O2 -std=c++17 -DART_CPU_TEST stream_smoke.cpp -o stream_smoke include "../AudioRT.cu include
