// AudioRT.h - flat C API of AudioRT.dll: ray traced spatial audio on the GPU (CUDA).
//
// One call (art_render) takes a mono sound plus where the speaker and the listener's head are over time (and the triangles of the room around them)
// and returns the sound as the listener hears it, in stereo: the direct sound (muffled by walls in between), early reflections and a ray traced
// reverb tail. Everything heavy (BVH build, ray tracing, impulse response synthesis, FFT convolution) runs on the GPU.
//
// Units: metres, seconds, samples. Matrices are System.Numerics.Matrix4x4 memory (16 floats, row-major, row vectors: p' = p * M).
// Eight octave bands: 63, 125, 250, 500, 1k, 2k, 4k, 8k Hz.
#pragma once

#include <stdint.h>

#ifdef _WIN32
#define ART_API extern "C" __declspec(dllexport)
#else
#define ART_API extern "C" __attribute__((visibility("default")))
#endif

#define ART_BANDS 8

#pragma pack(push, 4)

// Acoustic surface. absorb: share of the energy that is NOT reflected. scatter: share of the reflection that is diffuse (the rest is mirror like).
// transmit: share of the energy that passes THROUGH the wall (only the direct sound uses it).
typedef struct ArtMaterial
{
    float absorb[ART_BANDS];
    float scatter;
    float transmit[ART_BANDS];
} ArtMaterial;

typedef struct ArtInstance
{
    int32_t mesh;      // id from art_mesh_create
    float world[16];   // mesh space -> world (metres)
} ArtInstance;

typedef struct ArtEpoch   // the solid things of the scene during one stretch of time
{
    const ArtInstance* instances;
    int32_t count;
} ArtEpoch;

typedef struct ArtKeyframe   // speaker + head at one moment (key k = the start of block k)
{
    float emitterPos[3];
    float emitterFwd[3];   // unit vector: where the speaker's front points
    float headPos[3];      // middle of the head
    float headRight[3];    // unit vector: from the left ear to the right ear
    int32_t epoch;         // index into the epochs of the job
    int32_t pad;
} ArtKeyframe;

typedef struct ArtJob
{
    int32_t sampleRate;
    int32_t inFrames;        // frames of the mono input
    int32_t keyCount;        // 1 = nothing moves (one filter for the whole sound); otherwise ceil(inFrames / blockFrames) + 1 keyframes
    int32_t blockFrames;     // hop of the time variant convolution (windows are 2 x this long, Hann)
    int32_t irFrames;        // longest filter (reverb tail), in samples. The output has inFrames + irFrames frames
    int32_t raysPerKey;
    int32_t maxBounces;
    int32_t raytrace;        // 0 = direct sound only (free field + walls in between), 1 = reflections and reverb as well
    int32_t alignDirect;     // 1 = the direct sound is not delayed by the distance (stays in sync with the picture); 0 = physical delay
    float directivity;       // 0 = omnidirectional speaker .. 1 = very directional
    float absorptionScale;   // multiplies the materials' absorption
    float scatterScale;      // multiplies the materials' diffuse share
    float transmissionScale; // exponent applied to the materials' transmission: 1 = as is, 0 = walls are transparent, 2 = thicker walls
    float airScale;
    float speedOfSound;
    float earSpacing;        // metres between the ears
    float earlySeconds;      // reflections within this time after the direct sound are kept as separate echoes
    uint32_t seed;
} ArtJob;


// ---- live streaming (art_stream_*) ------------------------------------------------------------------------------------------------------------------
// One stream = one 3D speaker rendered hop by hop WHILE it plays, entirely on the GPU in a private CUDA stream. Nothing here waits for the GPU except
// art_stream_collect(wait = 1), which sleeps in an OS wait (blocking-sync events), never spins.
//   hop m covers the output samples [m * hop, (m + 1) * hop) of the stream's own timeline (a stream starts at the hop given to art_stream_reset).
//   The direct sound is the source read with a moving delay (Doppler); the filter (room: direct level, early echoes, ray traced reverb) is relative to it.
//   The room is a two level BVH (one tree per mesh, built once; a small tree over the instances), so a moving car costs no rebuild.
typedef struct ArtStreamParams
{
    int32_t sampleRate;
    int32_t hop;               // frames per hop: power of two 256..4096 (1024 = 21 ms at 48 kHz). Latency = 2 hops + whatever the caller keeps queued
    int32_t irFrames;          // longest filter (reverb tail); rounded up to whole hops
    int32_t maxBounces;
    int32_t raytrace;          // 0 = direct sound only (walls in between still count)
    int32_t maxInstances;      // capacity of the instance tree (0 = 4096)
    int32_t maxTaps;           // separate early echoes per update (0 = 2048)
    int32_t sourceRing;        // frames of the source ring on the GPU, power of two (0 = 524288)
    float directivity;
    float absorptionScale;
    float scatterScale;
    float transmissionScale;
    float airScale;
    float speedOfSound;
    float earSpacing;
    float earlySeconds;        // echoes within this time after the direct sound are kept separate
    uint32_t seed;
} ArtStreamParams;

typedef struct ArtStreamStep
{
    int64_t hop;               // must be the next hop in order (art_stream_reset gives the first)
    double srcPos0;            // source sample that plays at the start of the hop if nothing were delayed (source position of output sample hop * hopFrames)
    double delay0;             // delay of the direct sound in samples at the start of the hop (may be negative: a source approaching faster than it was heard before)
    double delay1;             // ... and at its end (= delay0 of the next hop): the change over the hop is the Doppler shift
    int32_t flags;             // 0 = keep the filter, 1 = trace again (pose changed) and rebuild the filter, 2 = rebuild the filter only (head turned)
    int32_t rays;              // rays for a trace (>= 256)
    ArtKeyframe key;           // speaker + head now (epoch is ignored: the scene comes from art_stream_set_scene)
    float gain0;               // input gain at the start / end of the hop (linear ramp between them; <= 0 = 1). The caller uses it to keep the DIRECT level exact at every hop (distance change since the
    float gain1;               // last trace) while the filter itself is only rebuilt a few times a second. Must continue: gain0 of a hop = gain1 of the one before.
} ArtStreamStep;

typedef struct ArtStreamResult
{
    int64_t hop;
    float traceMs;             // GPU time of the tracing + filter synthesis of this hop (0 when the filter was kept)
    float totalMs;             // GPU time of the whole hop
    int32_t flags;
    int32_t tapCount;          // early echoes of the last trace (== maxTaps: some went into the diffuse part)
} ArtStreamResult;

#pragma pack(pop)

ART_API const char* art_last_error(void);
ART_API int art_init(int device, char* nameOut, int nameCapacity);   // 0 = ok
ART_API void art_shutdown(void);
ART_API int art_set_materials(const ArtMaterial* materials, int count);
ART_API int art_mesh_create(const float* positions, int vertexCount, const uint32_t* indices, int indexCount, const uint8_t* triMaterial);   // >= 0: id
ART_API void art_mesh_destroy(int mesh);

// outLeft / outRight: inFrames + irFrames floats each. *cancel: set to non-zero from another thread to stop early (may be null). Returns 0 = ok.
ART_API int art_render(const ArtJob* job, const ArtKeyframe* keys, const ArtEpoch* epochs, int epochCount, const float* monoIn, float* outLeft, float* outRight, volatile int* cancel);

ART_API int art_mesh_prepare(int mesh);   // builds the mesh's tree for the streams now (otherwise on first use); 0 = ok
ART_API int art_stream_create(const ArtStreamParams* params);   // >= 0: handle, -1 = error
ART_API void art_stream_destroy(int stream);
ART_API int art_stream_set_scene(int stream, const ArtInstance* instances, int count);   // the solid things of the room NOW (call whenever a matrix changed); takes effect for the hops queued after it
ART_API int art_stream_push_source(int stream, int64_t absPos, const float* mono, int count);   // source samples absPos .. absPos + count - 1 (mono, the file's own sample positions)
ART_API int art_stream_reset(int stream, const ArtStreamStep* first, int prerollHops);   // (re)start at first->hop: traces the first filter and primes the history with prerollHops hops of the source (it must be pushed)
ART_API int art_stream_step(int stream, const ArtStreamStep* step);   // queues one hop, returns at once
ART_API int art_stream_collect(int stream, int wait, float* outLeft, float* outRight, ArtStreamResult* result);   // oldest queued hop: 1 = returned (hop floats per ear), 0 = not ready / none queued, < 0 = error
