# Native layer and P/Invoke

**Native libraries (built from `Native/` by `BuildDlls.py` into `Native/build` on Windows or `Native/build-linux` on Linux, and installed into `lib/`):**
- `SceneRenderer` (`SceneRenderer.dll` / `libSceneRenderer.so`) <- `Native/SceneRenderer` (Diligent engine: D3D12/D3D11 on Windows, Vulkan on Linux; `Api/`, `Frame/`, `Pipelines/`, `Shaders/`, `Shadows/`, `Diagnostics/`; exports `SR_*`). Installed into `lib/diligent/` with `GraphicsEngineD3D11_64r.dll` / `GraphicsEngineD3D12_64r.dll` + `dxcompiler.dll` / `dxil.dll` (Windows) or `libGraphicsEngineVk.so` + `VkLayer_Sparky_device_select.json` (Linux).
- `VideoDecoder` (`VideoDecoder.dll` / `libVideoDecoder.so`) <- `Native/VideoDecoder` (FFmpeg + D3D11VA on Windows; `VideoDecoder_Linux.cpp` with NVDEC -> VAAPI -> CPU on Linux). FFmpeg libraries go to `lib/ffmpeg/`.
- `AudioIO` (`AudioIO.dll` / `libAudioIO.so`) <- `Native/AudioIO` (`AudioIO.c` / `AudioIO.h` wrapping vendored `miniaudio.h`, exports `aio_*` via `AIO_API` for cross-platform playback and capture).
- `AudioRT` (`AudioRT.dll` / `libAudioRT.so`) <- `Native/AudioRT` (CUDA ray traced 3D speaker audio). Built only when the CUDA toolkit (nvcc) is present; otherwise the 3D speaker plays a simple fallback.
- Point tracker: native `Tracker` imported by `Features/Tracking/NativeTracker.cs`.
Third-party sources (`Native/ThirdParties/`) and `Native/build*` are git-ignored and were not in the analysed snapshot.

**Map both sides:** `generated/pinvoke.md` lists, per C# file, every `[DllImport]` into the app's own DLLs, the exports found in `Native/`, and a mismatch check. The scanner only sees `*_API` and `__declspec(dllexport)` declarations, so verify a "missing" entry with grep in `Native/`.

**Adding or changing an export**
1. Change the C++ (`Native/<dll>/...`, header + definition).
2. Change the C# `extern` (same commit).
3. For an optional feature, add an `s_<feature>EntryPoint` flag in `DiligentRenderer` that is cleared when the call throws `EntryPointNotFoundException` (existing pattern: flags at `DiligentRenderer.EffectPerf.cs:35-37`, catch near line 195), so a new C# build still works with an older DLL.
4. `python BuildDlls.py --only renderer|decoder|audio|audioio` (close SparkyEdit first on Windows), then a C# build. `python run.py` does the native check by content hash for you.
5. Mirror structs exactly (`NativeAudioRT.cs`: pack 4, only 4 byte fields).

**Native-only tests:** `Dev/ChainPlannerTest.cpp`, `Dev/sampler_validation.cpp`, `Dev/blend_test.py`.
