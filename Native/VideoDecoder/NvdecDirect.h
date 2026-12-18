// NvdecDirect.h - direct NVDEC (cuvid) decoding for the Linux VideoDecoder, the same pipeline as the scrub POC (devout/scrub/poc/scrub_poc_nvdec.cpp).
//
// No libavcodec in the decode loop: libavformat reads the packet table ONCE when the clip opens, the packets are then fed from an mmap of the file straight into the
// NVDEC parser, and only the picture that was asked for is copied (device to device) into the caller's CUDA allocation. Pictures that are decoded on the way to it
// (a seek into the middle of a GOP) are never mapped or copied.
//
// Scope: H.264 / HEVC, 8 bit 4:2:0, in an MP4 / MOV container (packet offsets are exact there). Anything else makes Open() fail and the caller keeps its FFmpeg path.
// libcuda.so.1 and libnvcuvid.so.1 are loaded with dlopen (ffnvcodec dynlink), so a machine without an NVIDIA driver still loads the library.
//
// This file must not include cuda.h: the dynlink headers in NvdecDirect.cpp define their own CUDA types.
#pragma once

#include <cstdint>
#include <memory>
#include <string>

namespace vdnv
{

class Clip
{
public:
    ~Clip();

    // cuCtx = the CUcontext the caller's device allocations live in (FFmpeg's CUDA device context). On failure returns nullptr and `err` says why.
    static std::unique_ptr<Clip> Open(void* cuCtx, const char* path, std::string& err);

    int    width() const;
    int    height() const;
    int    frameCount() const;
    double fps() const;

    // Display time in seconds (relative to the stream start) of the picture with display index `rank`.
    double ptsOf(int rank) const;

    // Display index of the picture shown at `seconds`: the last picture whose time is <= seconds + slack (0 when none).
    int rankFor(double seconds, double slack) const;

    // Decodes display picture `rank` and writes it as NV12 into the CUDA allocation at `dst` (device address): Y plane at dst, interleaved UV plane at dst + uvOffset,
    // both with rows `pitch` bytes apart. Returns false on failure (error()); the clip must not be used for decoding afterwards.
    bool decode(int rank, uint64_t dst, int pitch, int uvOffset);

    const std::string& error() const;

private:
    Clip();
    struct Impl;
    std::unique_ptr<Impl> p_;
};

} // namespace vdnv
