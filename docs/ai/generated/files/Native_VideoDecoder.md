# Native/VideoDecoder (generated file list)

## Native/VideoDecoder/
- `NvdecDirect.cpp` (747) types CtxScope, PktInfo, PacketIndex, Clip, FmtGuard - NvdecDirect.cpp - see NvdecDirect.h.
- `NvdecDirect.h` (52) types Clip - NvdecDirect.h - direct NVDEC (cuvid) decoding for the Linux VideoDecoder, the same pipeline as the scrub POC (devout/scrub/poc/scrub_poc_nvdec.cpp).
- `Tracker.cpp` (779) types Window, Patch, SimModel, Level, SmallTemplate - Tracker.cpp - the point tracker of VideoDecoder.dll.
- `Tracker.h` (108) 8 exports - Tracker.h - C API of the point tracker (compiled into VideoDecoder.dll, no dependencies, no GPU, no threads of its own).
- `VideoDecoder.cpp` (1149) types VSOut, VSOut, TexViews, RgbSlot, VdDecoder - VideoDecoder.cpp - GPU video decode (FFmpeg D3D11VA) that hands decoded pictures to the host's renderer.
- `VideoDecoder.h` (234) 18 exports - VideoDecoder.h - C API of VideoDecoder.dll Decodes video on the GPU (FFmpeg + D3D11VA) and hands the decoded pictures to YOUR renderer (Diligent).
- `VideoDecoder_Linux.cpp` (1430) types VdCuApi, CuScope, VdDevSlot, VdRingSlot, VdClip - VideoDecoder_Linux.cpp - FFmpeg backend for VideoDecoder on Linux.
