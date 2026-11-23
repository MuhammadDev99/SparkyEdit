# Native/VideoDecoder (generated file list)

## Native/VideoDecoder/
- `Tracker.cpp` (779) types Window, Patch, SimModel, Level, SmallTemplate - Tracker.cpp - the point tracker of VideoDecoder.dll.
- `Tracker.h` (108) 8 exports - Tracker.h - C API of the point tracker (compiled into VideoDecoder.dll, no dependencies, no GPU, no threads of its own).
- `VideoDecoder.cpp` (1149) types VSOut, VSOut, TexViews, RgbSlot, VdDecoder - VideoDecoder.cpp - GPU video decode (FFmpeg D3D11VA) that hands decoded pictures to the host's renderer.
- `VideoDecoder.h` (196) 15 exports - VideoDecoder.h - C API of VideoDecoder.dll Decodes video on the GPU (FFmpeg + D3D11VA) and hands the decoded pictures to YOUR renderer (Diligent).
