// ArtCompat.h - one set of macros so AudioRT.cu is real CUDA when built by nvcc, and plain C++ when built with -DART_CPU_TEST
// (Tests\art_cpu_test.cpp runs the very same kernels on the CPU, one "thread" after the other, to check the maths without a GPU).
// Kernels never use __syncthreads / shared memory: every thread works alone, communication is through global memory + atomics only.
#pragma once

#include <cstdint>
#include <cmath>
#include <cstring>
#include <cstdlib>
#include <algorithm>
#include <vector>

#ifdef ART_CPU_TEST

#define ART_HD
#define ART_DEV
#define __global__
#define __device__
#define __host__
#define __threadfence()

struct float2 { float x, y; };
struct dim3 { unsigned x, y, z; dim3(unsigned a = 1, unsigned b = 1, unsigned c = 1) : x(a), y(b), z(c) {} };
inline dim3 threadIdx, blockIdx, blockDim, gridDim;

enum cudaError_t { cudaSuccess = 0, cudaErrorMemoryAllocation = 2, cudaErrorNotReady = 600, cudaErrorUnknown = 999 };
enum cudaMemcpyKind { cudaMemcpyHostToDevice, cudaMemcpyDeviceToHost, cudaMemcpyDeviceToDevice };
struct cudaDeviceProp { char name[256]; int major; int minor; size_t totalGlobalMem; };

inline cudaError_t cudaMalloc(void** p, size_t n) { *p = std::malloc(n ? n : 1); return *p ? cudaSuccess : cudaErrorMemoryAllocation; }
inline cudaError_t cudaFree(void* p) { std::free(p); return cudaSuccess; }
inline cudaError_t cudaMemcpy(void* d, const void* s, size_t n, cudaMemcpyKind) { std::memcpy(d, s, n); return cudaSuccess; }
inline cudaError_t cudaMemset(void* d, int v, size_t n) { std::memset(d, v, n); return cudaSuccess; }
inline cudaError_t cudaMemcpyAsync(void* d, const void* s, size_t n, cudaMemcpyKind, void*) { std::memcpy(d, s, n); return cudaSuccess; }
inline cudaError_t cudaDeviceSynchronize() { return cudaSuccess; }

// streams / events / pinned memory: the CPU emulation runs everything at once and in order, so these do nothing
typedef void* cudaStream_t;
typedef void* cudaEvent_t;
enum { cudaStreamNonBlocking = 1, cudaEventDefault = 0, cudaEventBlockingSync = 1, cudaDeviceScheduleBlockingSync = 4 };
inline cudaError_t cudaSetDeviceFlags(unsigned) { return cudaSuccess; }
inline cudaError_t cudaStreamCreateWithFlags(cudaStream_t* s, unsigned) { *s = (void*)1; return cudaSuccess; }
inline cudaError_t cudaStreamDestroy(cudaStream_t) { return cudaSuccess; }
inline cudaError_t cudaStreamSynchronize(cudaStream_t) { return cudaSuccess; }
inline cudaError_t cudaEventCreateWithFlags(cudaEvent_t* e, unsigned) { *e = (void*)1; return cudaSuccess; }
inline cudaError_t cudaEventDestroy(cudaEvent_t) { return cudaSuccess; }
inline cudaError_t cudaEventRecord(cudaEvent_t, cudaStream_t) { return cudaSuccess; }
inline cudaError_t cudaEventSynchronize(cudaEvent_t) { return cudaSuccess; }
inline cudaError_t cudaEventQuery(cudaEvent_t) { return cudaSuccess; }
inline cudaError_t cudaEventElapsedTime(float* ms, cudaEvent_t, cudaEvent_t) { *ms = 0.0f; return cudaSuccess; }
inline cudaError_t cudaMallocHost(void** p, size_t n) { *p = std::malloc(n ? n : 1); return *p ? cudaSuccess : cudaErrorMemoryAllocation; }
inline cudaError_t cudaFreeHost(void* p) { std::free(p); return cudaSuccess; }
inline cudaError_t cudaMemsetAsync(void* d, int v, size_t n, cudaStream_t) { std::memset(d, v, n); return cudaSuccess; }
inline cudaError_t cudaGetLastError() { return cudaSuccess; }
inline const char* cudaGetErrorString(cudaError_t) { return "cpu test error"; }
inline cudaError_t cudaGetDeviceCount(int* n) { *n = 1; return cudaSuccess; }
inline cudaError_t cudaSetDevice(int) { return cudaSuccess; }
inline cudaError_t cudaGetDeviceProperties(cudaDeviceProp* p, int) { std::strcpy(p->name, "CPU emulation"); p->major = 9; p->minor = 0; p->totalGlobalMem = 1ull << 33; return cudaSuccess; }

inline float atomicAdd(float* a, float v) { float o = *a; *a += v; return o; }
inline int atomicAdd(int* a, int v) { int o = *a; *a += v; return o; }

template <class F> void art_launch(dim3 grid, dim3 block, F f)
{
    gridDim = grid;
    blockDim = block;
    for (unsigned bx = 0; bx < grid.x; bx++)
        for (unsigned tx = 0; tx < block.x; tx++)
        {
            blockIdx = dim3(bx, 0, 0);
            threadIdx = dim3(tx, 0, 0);
            f();
        }
}
#define ART_LAUNCH(kernel, grid, block, ...) art_launch(dim3(grid), dim3(block), [&] { kernel(__VA_ARGS__); })
#define ART_LAUNCHS(kernel, grid, block, stream, ...) art_launch(dim3(grid), dim3(block), [&] { kernel(__VA_ARGS__); })

inline void art_sort_u64(uint64_t* keys, int n) { std::sort(keys, keys + n); }
inline int art_clz64(uint64_t x) { if (x == 0) return 64; int n = 0; while (!(x & (1ull << 63))) { x <<= 1; n++; } return n; }

#else

#include <cuda_runtime.h>
#include <thrust/device_ptr.h>
#include <thrust/sort.h>

#define ART_HD __host__ __device__
#define ART_DEV __device__
#define ART_LAUNCH(kernel, grid, block, ...) kernel<<<(grid), (block)>>>(__VA_ARGS__)
#define ART_LAUNCHS(kernel, grid, block, stream, ...) kernel<<<(grid), (block), 0, (stream)>>>(__VA_ARGS__)

inline void art_sort_u64(uint64_t* keys, int n) { thrust::sort(thrust::device_ptr<uint64_t>(keys), thrust::device_ptr<uint64_t>(keys) + n); }
__device__ __forceinline__ int art_clz64(uint64_t x) { return __clzll((long long)x); }

#endif

#define ART_TID() ((long long)blockIdx.x * (long long)blockDim.x + (long long)threadIdx.x)

// ---- a tiny float3 ------------------------------------------------------------------------------------------------------------------------
struct V3 { float x, y, z; };
ART_HD inline V3 v3(float x, float y, float z) { V3 r; r.x = x; r.y = y; r.z = z; return r; }
ART_HD inline V3 operator+(V3 a, V3 b) { return v3(a.x + b.x, a.y + b.y, a.z + b.z); }
ART_HD inline V3 operator-(V3 a, V3 b) { return v3(a.x - b.x, a.y - b.y, a.z - b.z); }
ART_HD inline V3 operator*(V3 a, float s) { return v3(a.x * s, a.y * s, a.z * s); }
ART_HD inline float dot(V3 a, V3 b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
ART_HD inline V3 cross(V3 a, V3 b) { return v3(a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x); }
ART_HD inline float length(V3 a) { return sqrtf(dot(a, a)); }
ART_HD inline V3 normalize(V3 a) { float l = length(a); return l > 1e-20f ? a * (1.0f / l) : v3(0.0f, 0.0f, 1.0f); }
