# SparkyEdit Capabilities Dictionary

> **Purpose:** Code-verified inventory of what SparkyEdit can and cannot do, unwired/partial features already in the repository, and a strategic comparison against Adobe Premiere Pro and After Effects.
> **Scale:** ~370k lines of code (excluding `devout/`): C# (Avalonia 12, .NET 10), C++/CUDA (`SceneRenderer`, `VideoDecoder`, `AudioIO`, `AudioRT`, `CustomElements`), Python (8 `uv`-isolated AI packages / 9 Python workers + CPU Silero VAD, tests, tools), and HLSL/GLSL shaders.
> **Platforms:** Windows (`net10.0-windows`: D3D12 / D3D11, D3D11VA zero-copy, WASAPI) and Linux (`net10.0`: Vulkan, Direct NVDEC CUDA-to-Vulkan zero-copy / VAAPI / CPU, miniaudio). No macOS support.
> **Data-driven catalogs (see generated files for full item lists):**
> - Effects, transitions & particles: [`docs/ai/generated/content_catalog.md`](generated/content_catalog.md) (360 `.speffect` / 338 `.hlsl`, 30 `.sptrans` + `.hlsl`, 28 `.spparticle`)
> - MCP tools: [`docs/ai/generated/mcp_tools.md`](generated/mcp_tools.md) (59 `full` tools / 13 `simple` tools)
> - CLI self-tests: [`docs/ai/generated/selftests.md`](generated/selftests.md) (34 CLI self-tests)

---

## 1. Timeline, Editorial & Assets

### Timeline & Editorial (`Features/Panels/TimelinePanel/`)
- **Track-based unified timeline** (`Core/Blueprint/Timeline.cs`, `Track.cs`, `Clip.cs`): 4 to 512 unified tracks (`T1`..`T512` — any track can hold video, audio, text, 3D, adjustment, etc.) with auto-expand and trailing empty-track pruning. Scale limits: 65,536 clips/transitions/markers/assets, 256 timelines, `2^24` frames.
- **Project settings**: Resolution 16×16 to 8192×8192 (default 1920×1080); FPS: `10, 12, 12.5, 15, 23.976, 24, 25, 29.95, 29.97, 30, 50, 59.94, 60, 90, 120`; Audio sample rates: `22050, 32000, 44100, 48000, 88200, 96000` Hz.
- **12 Clip Types (`ClipType`)**: `Video`, `Audio`, `Image`, `Text`, `ThreeD`, `Adjustment`, `Sequence`, `Vector`, `Particles`, `Project`, `Custom`, `Template`.
- **9 Timeline Tools (`Blueprint/TimelineTool.cs`)**: `Selection`, `Slip`, `Slide`, `Razor`, `RippleEdit`, `RollingEdit`, `RateStretch`, `TrackSelectForward`, `TrackSelectBackward`.
- **Marquee Select Modes (`T`)**: Cycles `Clips -> Clip Edges -> Gaps -> Cuts`.
- **Snapping (`SnapSession`, `EdgeSnap`)**: Magnetic snapping to frame 0, playhead, work area In/Out, markers, and clip edges with amber guides (`Ctrl` temporarily bypasses).
- **Edit Operations (`Core/Operations/Clip/`, `Timeline/`, `Track/`, `Gap/`, `Cut/`, `Marker/`, `Transition/`, `SharedTransform/`)**:
  - 3-point `InsertAt` and `OverwriteAt` (`Editorial.cs`), `Add`, `Move` / `MoveUp` / `MoveDown` (overwrite or jump), `DuplicateClips` (Alt-drag), `Delete` & ripple delete, `Resize` (Head/Tail + ripple), `Split` / `SplitAtPlayhead`, `RippleTrimPrevious` / `RippleTrimNext`.
  - Advanced trims: `Slip`, `Slide`, `RollingEdit`, `RippleEdit`, `RateStretch`.
  - Work Area In/Out: `Lift` (leaves gap) and `Extract` (ripple-removes across targeted + sync-locked tracks) (`Excise.cs`).
  - `Copy`, `Paste`, `PasteAttributes`, `RemoveAttributes` (`Clipboard.cs` — effects, keyframes, FxEnabled, IsEnabled, Color, IsViewLocked, SharedTransform, TemplateClipId).
  - Speed & timing: constant scalar `Speed` + `IsReversed` (`SetSpeed`), `SetLengthAndGap`, **Insert Freeze Frame at Playhead** (clip context menu -> captures current canvas frame to PNG and inserts 2 s `Image` clip), **Speed Ramp** (`Effects/Utility/speedramp.speffect`, keyframable 1%–10000% speed remapping on clips with auto-length/ripple and synced audio, or non-destructive re-timing on adjustment layers), **Smooth Frames** (`Effects/Utility/smoothframes.speffect`, sampling RIFE AI interpolated frames), and **Posterize Time** (`Effects/Time/posterizetime.speffect`).
  - Relations & look: `ToggleStack`, `ToggleLink` (audio/video `LinkId`), `ToggleGroup` (`GroupId`), `SetEnabled`, `SetFxEnabled`, `ToggleViewLockSelected`, 16 `LabelColor`s, `MakeTextUnique`, `Relink`.
  - **Nesting & Sub-projects (`Nesting.cs`, `ProjectClips.cs`)**: `Nest` (`SequenceAsset`), `UnNest`, `MakeSequencesUnique`, `SaveToAssets` (`EditedClipAsset` reusable multi-clip snapshot), `ProjectAsset` (embedded or externally linked `.sparky` sub-project with reload).
  - **Adjustment Layers (`ClipType.Adjustment`)**: Applies shader picture effects and audio effects to all lower tracks, blended via Opacity.
  - **Shared Transforms (`SharedTransformAsset`, `Core/Operations/SharedTransform/`)**: Timeline-frame-relative animated transform (`position`, `rotation`, `scale`, `anchor`) shared across multiple clips (`Median` vs `Individual` pivot).
  - **Gaps & Through-Edits (`Gap/Main.cs`, `Cut/Main.cs`)**: Selectable gaps (ripple delete / close all gaps per track) and selectable through-edit cuts (join back continuous identical clips).
  - **Markers (`Marker/Main.cs`)**: Timeline-level point markers with `Start`, `Name`, and 16 `LabelColor`s (add, move, copy/cut/paste, next/prev navigation).
  - **Transitions (`Transition/Main.cs`, `TextTransitions.cs`)**: `Head`, `Tail`, and `Between` on 2D clips and audio clips, text animation transitions, and 3D baked-scene transitions, with per-transition `SpeedCurve` and optional transition SFX.
- **Verified Gaps**:
  - No Source Monitor / Dual-Monitor (Source + Program) workflow (`"Dual Monitor"` in `Dock.Blueprint.cs` is only a workspace docking preset).
  - No Magnetic Timeline (strictly track-based with ripple/sync-lock).
  - Markers are timeline-level point markers only (no per-clip markers or duration/range markers).
  - `MulticamOps` (`Core/Operations/Clip/Multicam.cs`) exists in model code only and is unwired.

### Asset Pool & Interchange (`Features/Panels/AssetPanel/`, `Features/Shared/Services/Interchange/`)
- **20 `AssetType`s**: `Folder`, `Video`, `Audio`, `Image`, `Text`, `AdjustmentLayer`, `Sequence`, `Vector`, `ThreeD` (`PrimitiveAsset`, `ModelAsset`), `Transition`, `Track`, `Roto`, `Caption`, `Project`, `EditedClip`, `Depth`, `Custom`, `SharedTransform`, `Material`, `Template`.
- **Organization & Search**: Hierarchical virtual slash-delimited folders (`AssetFolders.cs`), **Linked Folders**, **Clip Templates** (`AssetType.Template`), **`WebImagesPanel`** (Bing, DuckDuckGo & GIPHY GIF search with transparent PNG filter), cross-project persistent Global Asset Library (`%AppData%/SparkyEdit/Library/library.sparky`, `AssetLibrary.cs`), live search, multi-toggle `TypeFilter` chips, sort by `Imported/Name/Type/Duration/Size`, Grid/List views, timeline usage highlight, offline/relink indicators.
- **Metadata & Background Cache (`MediaMetadata.cs`, `CacheService/`)**: Automatic async generation of `VideoProxy` (max 1080p all-intra), `AudioConform` (48 kHz WAV), `AudioPeaks` (waveform peaks), `ImageProxy`, `Filmstrip` (8×8 sprite sheets), `Poster` thumbnails, and `Model` cache. Original media is used immediately until caches finish and always used for export.
- **Interchange (`OtioInterchange.cs`)**: Bidirectional OpenTimelineIO (`.otio`) JSON serializer/parser for tracks, cuts, gaps, `LinearTimeWarp` speed, media references, and markers — wired via Timeline canvas context menu (`Export Timeline (.otio)...` / `Import Timeline (.otio)...`).
- **Verified Gaps**: No Smart Bins (rule-based dynamic folders), no custom user metadata tags/ratings, no FCPXML / Premiere XML / AAF / CMX 3600 EDL.

---

## 2. Keyframing, Easing & Parameter Linking

### Keyframe Engine & UI (`Features/Panels/EffectControlsPanel/`, `Core/Blueprint/Effects.cs`)
- **6 `ParamKind`s**: `Number`, `Vector2`, `Vector3`, `Color` (linear RGBA), `Bool`, `Choice`.
- **Interpolation (`Interpolation`)**: `Hold` (step), `Linear`, and `Smooth` (cubic Hermite / Catmull-Rom spatial interpolation with optional manual Bezier `Handle` and Shift-broken `HandleIn` for motion paths).
- **Temporal Easing (`SpeedCurve`)**: Per-segment monotone cubic (Fritsch-Carlson / PCHIP) progress-over-time curve from `(0,0)` to `(1,1)` with up to 32 interior handles and 6 built-in presets (`Linear`, `Ease in`, `Ease out`, `Ease in-out`, `Fast-slow-fast`, `Pause in middle`). Auto-refits on segment split.
- **GPU Keyframe Lane Canvas (`VeldridKeyframeRenderer.cs`, `KeyframeLaneCanvas*.cs`)**: Zoom/scroll ruler, marquee select, snap-drag (`Ctrl` bypass), `Alt`-drag duplicate, multi-clip `KeyAggregation`, `Ctrl+C/X/V` keyframe copy/cut/paste, inline **Speed Graph** tracks, and docked **`SpeedCurveEditor`** (188 px side card).
- **Custom Parameter Widgets**: `CurveRow` (multi-channel spline curve UI), `LutRow` (`.cube` LUT picker/importer), `ColorWheelsRow` (Lift/Gamma/Gain color wheels for `colorwheels.speffect`), `ChromaKeyPaintRow`, `LinkRow` (live 3-second source-vs-result graph).
- **Parameter Linking (`Effects/Utility/link.speffect`, `LinkResolver.cs`)**: No-code cross-clip or same-clip parameter driver (any scalar/vector component or procedural 2-sine `Wobble` LFO) with `Delay` (0–5 s), `Smooth` (0–2 s), power `Curve` (0.2–5), `Source min/max`, `Output min/max`, `Invert`, and cycle prevention (`WouldLoop`, max depth 8). Sources: a parameter (or its speed with "Source speed"), Wobble, seeded Noise, timeline Markers (pulse with a decay), and audio (Peak, Beat Pulse, Energy, Gate, plus Bass / Mid / High read from the sound by FFT, `AudioBands.cs`). Shaping, in this order: Attack / Release (replace Smooth when set), Threshold, Quantize steps, a five point Response curve, Curve, Invert.
- **Verified Gaps**:
  - No general **Value Graph** editor (no per-component value-vs-time Bezier curves with overshoot in UI; overshoot easings like `Back`/`Elastic`/`Bounce` exist in the `Sparky` scripting API via keyframe sampling).
  - No text-based per-parameter **Expression** engine (JS/C# expressions on parameters).

---

## 3. 2D/3D Rendering, Compositing, Lighting, Shadows & Sky

### Renderer & Compositing (`PlaybackPipeline/SceneComposition/`, `GpuRendering/`, `Native/SceneRenderer/`)
- **Diligent Engine Backends**: D3D12 (Windows primary, zero-copy D3D11VA sharing via NT handles), D3D11 fallback, and Vulkan on Linux (`SR_InitVulkan`, `VkAdapterLookup.cpp`). Offscreen project-resolution canvas (up to 8192×8192) with MSAA + `D32_FLOAT` depth.
- **Unified 2D + 3D Scene (`RenderMode.cs`, `SceneBuilder.cs`)**: Per-clip keyframable `mode3d` switch (`Video`, `Image`, `Text`, `Project`, `Sequence`, `Particles`, `Custom`; 3D primitives/models always 3D; 3D audio clips become ray-traced speakers) + `trackOrder` switch to draw under the 3D scene. 3D sequences propagate transforms into the outer 3D scene.
- **23 Blend Modes (`BlendModes.cs`, `BlendShaders.h`)**: `Normal`, `Darken`, `Multiply`, `Color Burn`, `Linear Burn`, `Lighten`, `Screen`, `Color Dodge`, `Add`, `Overlay`, `Soft Light`, `Hard Light`, `Linear Light`, `Vivid Light`, `Pin Light`, `Difference`, `Exclusion`, `Subtract`, `Divide`, `Hue`, `Saturation`, `Color`, `Luminosity` (on 2D layers, 3D pictures, and isolated 3D meshes; not on 3D particle clouds or Scene Viewer).
- **Adjustment Layers (`SR_AddAdjustment`)**: Captures prior 3D + 2D canvas, runs shader effect chain, blends back by opacity (also works inside nested sequences).
- **3D Depth Mesh (`DepthMeshBuilder.cs`, `DepthGrid.cpp`)**: Vertex-displaces 3D video/image quads (`64..512` grid) from AI depth maps with `Focus` plane, `Strength`, `EdgeCut` discontinuity dropping, and `Smooth` (0–5 frames).
- **3D Corner Pin & Geometry Crop**: Trilinear 8-corner warp deformation (`SR_AddMeshWarped`) and hardware `SV_ClipDistance0` 3D plane clipping (`SR_SetLastDrawCrop`).
- **3D Scene Transitions (`cube3d`, `flythrough3d`, `fold3d`, `pagecurl3d`, `shatter3d`)**: Zero-readback From/To role textures mapped onto static or vertex-keyframed 3D meshes with dedicated transition camera and lighting.

### 3D Camera, Lighting, Shadows, Sky & Geometry
- **Camera & DoF (`SceneCamera.cs`, `DepthOfField.cpp`)**: Perspective (FOV) or Orthographic timeline cameras + 3-pass GPU bokeh Depth of Field (CoC -> RGBA16F 4×4 gather 24–64 taps -> 5×5 filter; perspective only; 2D layers stay sharp).
- **Lights & Dual Shadow System (`SceneEnvironment.cs`, `ShadowMap.cpp`, `RtFrame.cpp`)**:
  - Up to 8 simultaneous lights (`Sun` directional + `Bulb` point lights + Ambient).
  - **DXR 1.1 Inline Ray-Traced Shadows (D3D12 only)**: Sun + up to 7 point lights, 4 quality tiers + **True Raytraced Shadows** (full res, 16 rays/px, 32-candidate bilinear cutout alpha, no denoiser shortcuts), Contact-Hardening (PCSS), alpha-cutout foliage.
  - **Cascaded Shadow Maps (`NormalShadows`)**: 3-cascade directional Sun shadow map (`D32_FLOAT` `Texture2DArray`) across D3D12, D3D11, and Vulkan. *(No shadow-map fallback for point lights.)*
- **Procedural Astronomical Sky & Weather (`SceneSky.cs`, `SkyWeather.cpp`)**: Time-of-day/latitude/season sun & moon, stars, clouds, depth fog, 3D world-space rain & snow, procedural lightning, automatic sun/moon lighting.
- **glTF 2.0 / GLB & Rigging (`GltfLoader.cs`, `ModelSkeleton.cs`)**: Up to 12M triangles, 2048 px textures, `alphaMode` (`OPAQUE`/`MASK`/`BLEND`), `KHR_materials_unlit`, `KHR_materials_transmission`, Blinn-Phong shading, up to 128 posable bones with CPU skinning + dynamic TLAS updates.
- **PBR Materials (`MaterialAsset`, `MaterialsPanelControl`, `SR_SetLastDrawPbr`)**: Per-material base color, metallic, roughness, normal, AO, emissive, and opacity texture maps with UV tiling and live inspector preview.

### Shader Effect Pipeline, Motion Blur & Color
- **Multi-Pass Effect Chain (`ChainPlanner.cpp`, `MultiPass.cpp`, `EffectPipeline.cpp`)**: Max 4 shader effects per layer (`kMaxFx`). Pointwise effects fuse; spatial effects split into `RGBA16F` / `R11G11B10F` passes. Custom `.speffect` graphs support up to 8 sub-passes (`sparky:multipass`), async PSO compilation (`SR_SetAsyncPipelines`), backdrop refraction (`FetchBackdrop` / `FetchBackdropBlur`), and deterministic 2–13 frame temporal rings (`sparky:time`).
- **Auto Motion Blur (`AutoMotionBlur.cs`, `ContentMotion.cs`)**: Combines transform/camera velocity with 5-level pyramidal affine Lucas-Kanade (Tukey IRLS) footage motion estimation, 24-tap jittered blur, and automatic quad padding (`sparky:pad`).
- **Color & LUTs**: 8-bit display-space `BGRA8_UNORM` canvas/backdrop (`RGBA16F` intermediates), `.cube` 3D LUTs (`LutRow.cs`), 16-bit PNG HDR plates.
- **Verified Gaps**:
  - No IBL cubemap reflections.
  - No glTF embedded animations, morph targets, or Draco/meshopt compression.
  - No OCIO / ACES / linear working color space / HDR monitor output.
  - No video scopes (Waveform, Vectorscope, RGB Parade, Histogram).
  - No node-based compositing and no separate track-to-track matte routing.

---

## 4. Viewports & Interactive Tools

- **2D Camera Viewer (`Features/Panels/ViewerPanel/`)**: Move, Resize, Rotate, 4-Corner Pin, Pivot, On-Canvas Text, Motion Path (Bezier handles), Particle Emitter, Mask, and Track tools; Eyedropper (5×5 pre-FX), Painted Chroma Key brush, Roto Smart Brush, dynamic magenta alignment Snap Guides, `0.05x–64x` cursor-centered zoom, Copy Frame.
- **3D Scene Viewer (`Features/Panels/SceneViewerPanel/`)**: Dedicated 3D viewport with orbit/pan/zoom + DWM-paced WASD fly-through; 3D Move/Rotate/Scale gizmos + Blender-style modal `G`/`S`/`R` + `X`/`Y`/`Z` (`Shift+axis`) locks; 3D Corner Pin, 3D Motion Path, 3D Particle Emitter, 3D Bone Posing, 3D Text editing; floor grid, canvas frame, camera frustum & light/speaker icons, GPU/shadow profiling HUD.
- **Masking (`EffectMask.cs`, `MaskTool.cs`)**: On any shader effect or `ClipMask` (`Off`, `Rectangle` with corner radius, `Ellipse`, `Custom` polygon up to 32 vertices with optional global `Smooth Curve`, plus keyframable `Invert`, `Feather`, `Expansion`, `Opacity`).
- **Verified Gaps**: No Title/Action Safe margins, no persistent user rulers/guides, no 2D pixel grid, no Dual/Source Monitor or A/B split-screen compare, and effect masks lack per-vertex independent cubic Bezier handles.

---

## 5. Text, Typography & Fonts

- **Rendering & Shaping (`TextRasterizer*.cs`, `TextShaping.cs`, `TextBidi.cs`)**: 2× supersampled SkiaSharp glyphs packed into a `4096×4096` BGRA8 GPU atlas; `HarfBuzzSharp` shaping (ligatures, kerning, cluster hit-testing, automatic fallback fonts); UAX #9 Unicode Bidi/RTL + bracket mirroring.
- **Styling & 3D Extrusion (`Text.cs`, `TextRasterizer.Extrude.cs`, `GlyphTriangulator.cs`)**: Per-character rich-text `Spans`, outline stroke, CPU or GPU JFA+Gaussian drop shadow, rounded background box, and real **3D extruded text** (triangulated side walls + back face, lit, cast RT/CSM shadows, animated per letter).
- **Animation & Fonts (`TextEffectsPanel/`, `FontsPanel/`)**: 17 `LetterAnimation` modes × 6 orderings (`Forward`, `Backward`, `Random`, `CenterOut`, `Words`, `WordsRandom`), 6 `WordSyncState` caption modes (`Highlight`, `Karaoke`, `Pop`, `Bounce`, `Focus`, `Reveal`), built-in preset library, and zero-API-key Google Fonts browser/installer (~1,500 families).
- **Verified Gaps**: No built-in text gradient fill, no text-on-path, no 3D bevel profiles, and only one `LetterAnimation` + one `WordSync` mode per clip (not arbitrary multi-animator stacks).

---

## 6. Particles, Rigid-Body Physics & `.spcustom` Live 3D Worlds

- **Stateless Deterministic Particles (`Particles/`, `ParticleRenderer.cs`, `ParticleEmitterGpu.cs`, `ParticleCloud3D.cs`)**: Closed-form analytic simulation (100% deterministic scrubbing/reverse/export, up to 100,000 particles, 28 `.spparticle` presets):
  - **GPU Vertex Emitter**: Zero-CPU procedural puffs (Point, Line, Disc, Box, Confined Box, **Picture**).
  - **Host-Sim 3D GPU Cloud**: Bursts, velocity streaks, 3-color gradients, size curves, Ring/Sphere/Cone emitters.
  - **CPU 2D Rasterizer**: Custom image textures & animated sprite sheets (`Still`, `OverLifetime`, `Loop`, `Random`).
  - **Picture-to-Particle Dissolve & Assemble (`PictureFront.cs`)**: Spawns particles from another clip's pixels (with optional AI depth Z-displacement) and `Sweep`/`Noise`/`Radial` reveal fronts.
  - *Gaps*: Custom sprite textures are CPU flat-layer only; no particle-mesh collisions, sub-emitters, or particle-emitted dynamic lights.
- **Rigid-Body Physics (`PlaybackPipeline/Physics/`)**: Sub-stepped 3D and 2D-planar rigid-body solver with speculative contacts, friction, restitution, drag, gravity, and sleeping against real triangle meshes of other timeline clips. Applied as non-destructive additive Position/Rotation offsets.
  - *Gaps*: Body primitives are Box or Sphere only; one-way body-to-body interaction only (no mutual stacking); scale/anchor read at frame 0; no joints, soft bodies, cloth, or fluids.
- **Custom Clips (`.spcustom` v1) (`CustomElements/`, `CustomClipHost.cs`, `CustomWorldReader.cs`)**: Out-of-process worker executables (C++, Python, Rust, etc.) exchanging JSON lines + binary `SPCF` (BGRA8) and `SPWD` (live 3D `MESH` + `LITE` blocks) over pipes, with keyframable custom parameters, `inputs.camera`, `--validate-custom`, and bundled worlds (`balloon-pop`, `code-card`, `fireworks`, `procedural-tree`, `time-counter`).
  - *Planned/not yet in v1*: `inputs.lights`, `outputs.depth`, `outputs.anchors`.

---

## 7. VFX: Tracking, Camera Solving, Motion Paths, Rotoscoping, Depth & Keying

- **2D Point Tracking (`Features/Tracking/`, `Native/VideoDecoder/Tracker.cpp`)**: Pure C++17 CPU tracker reading 8-bit luma ROIs; 1-point (Position) & 2-point (Position + unwrapped Rotation + Scale); 3-level pyramid ZNCC + sub-pixel inverse-compositional Lucas-Kanade + 4-DOF similarity dual-template drift guard + occlusion recovery + bidirectional tracking + spot quality probe. Supports live non-destructive additive `TrackLinks` (with Smoothing/Strength/Delay/Offset) and RDP-simplified `TrackBaker` keyframe baking.
- **3D Camera Solving (`CameraSolution.cs`, `CameraPath.cs`, `CameraTrackBuilder.cs`, `GroundTexture.cs`)**: Data model, live 3D scene camera playback (`CameraLinks`), camera-clip conversion, and Scene Viewer point-cloud/ground visualization exist, **but no active SfM/SLAM 3D camera solver is wired or implemented**.
- **Motion Paths (`Features/Paths/`)**: Live 2D/3D Transform Position keyframe path overlays (`PathOverlay`, `PathOverlay3D`) with cubic Bezier spatial handles (`PathPose`) + explicit `MotionPath` spline baker (`PathSampler` arc-length parameterization, `OrientToPath` auto-orientation, loops, ping-pong; bake-only, not live-linked).
- **Rotoscoping (`Features/Panels/RotoPanel/`)**: Built-in `RotoMask` (`fx.__roto`, ≤128-vertex smoothed polygon with hole bridges, feather, choke/expand, invert, opacity). Dual backend: **SAM-MT** AI segmentation/propagation (`sam2.1_hiera_b+`) + **Boykov-Kolmogorov Graph Cut & 5-level Horn-Schunck optical flow** CPU fallback; pause/correct/resume, redo In-to-Out, and reusable `RotoAsset`s. Also includes **MatAnyone-E** (`MatAnyoneEClient`, `matanyone_e_worker.py`, `RotoMatteStore`) sparse-memory soft 0..255 alpha video matting.
- **AI Slow-Mo (`Features/Panels/SlowMoPanel/`)**: RIFE v4.6 (`RifeClient`, `rife_worker.py`) optical-flow frame interpolation with disk caching.
- **Depth (`Features/Panels/DepthPanel/`, `Effects/Depth/`, `Effects/Multipass/lensblur.*`)**: **Depth Pro 2** (`S` 24M / `B` 97M) temporally stabilized sliding-window monocular depth estimation (up to 1920 px), driving `Depth Fog`, `Depth Glitch`, `Relight` (2.5D normal lighting), `Lens Blur` (rack-focus bokeh), and **3D Depth Mesh** parallax displacement.
- **Keying (`Effects/Keying/chromakey.*`, `PaintedKeyTrainer.cs`)**: Chroma-per-brightness `chromakey` with interactive **Painted Key** FG/BG brush trainer, hue-gated spill suppression, edge shrink/feather, and `Show Matte`.
- **Verified Gaps**: No active 3D camera solver, no planar / 4-point corner-pin tracker, no paint / clone stamp / inpainting / content-aware fill, and no secondary keyers (luma/difference).

---

## 8. Audio, 3D Raytraced Spatial Audio & Speech

- **Unified Mixer & I/O (`PlaybackPipeline/AudioOutput/`, `Native/AudioIO/`)**: 48 kHz 32-bit float stereo live + export mixer (`AudioPlan` + `AudioMixer`), WASAPI (Windows) / miniaudio (Linux), continuous stream, automatic 2 ms cut fades, scrub audio grains, arbitrary speed/reverse resampling.
- **Audio FX, Transitions, SFX & Beats**:
  - **17 Built-in Audio FX**: Spatial Acoustics, Volume, Pitch Shift, Robot/Ring Mod, Bitcrusher, Distortion, Filter, Auto-Wah, 3-band EQ, Compressor, Chorus, Flanger, Phaser, Tremolo/Auto-Pan, Pan & Width, Echo, Freeverb Reverb.
  - **4 Audio Transitions** (`Crossfade`, `Constant Gain`, `Exponential Fade`, `Dip to Silence`) + **9 Procedural Transition SFX Synths** (`whoosh`, `swish`, `riser`, `impact`, `glitch`, `zap`, `pop`, `shimmer`, `tapestop`).
  - **Beat/Tempo/Onset/Section Detector (`BeatAnalysis.cs`)**: Pure C# STFT spectral flux + Ellis DP beat tracker + downbeat/onset/novelty detection.
- **3D Raytraced CUDA Spatial Audio (`Native/AudioRT/AudioRT.cu`, `SpatialLive.cs`, `SpatialAudioService.cs`)**:
  - Live 2-level BVH streaming with **real-time Doppler shift** + offline export up to 300k rays / 64 bounces / 2.5 s tail; 8 octave bands, Fresnel-zone diffraction/wall transmission, 8 acoustic materials (`Concrete`, `Wood`, `Glass`, `Carpet`, `Plasterboard`, `Metal`, `Soft`, `Tile`), speaker directivity, analytic ITD + 8-band head-shadow ILD. *Requires NVIDIA CUDA (no CPU fallback; no SOFA/KEMAR measured HRTF).*
- **Audio & Speech Panels**:
  - **Mic Recorder (`RecordPanel`)**: Multi-channel capture, live meters/waveform, review playback, channel routing, gain slider (`±12 dB`) and `-1 dB` normalize toggle, imports to Assets (no live monitoring or timeline punch-in).
  - **Silence Auto-Trim (`SilencePanel`)**: Cached 10 ms RMS envelope, **Silero VAD** (`SileroVadClient`, `silero_vad_runner.py`, CPU-only with 1 ms RMS tail refinement), live preview graph, Auto Threshold, 1-undo-step split + ripple cut.
  - **Transcribe (`TranscribePanel`)**: `Qwen3-ASR-1.7B` + `Qwen3-ForcedAligner-0.6B` + `MossFormer2_SS_16K` 2-speaker overlap separation, plus **CrisperWhisper** (`crisper_worker.py`, `verbatim` package) for verbatim filler/stutter transcription; word-level timestamps, full SRT cue editor, places Word-Sync `TextAsset` captions (SRT only; no text-based timeline editing).
  - **Vocal Isolator (`VocalIsolatorPanel`)**: `Inworld Voice Isolator` 2-stem speech/noise separation with disk caching.
  - **TTS (`TtsPanel`)**: `IndexTTS-2.5` voice cloning + 8-dimension emotion sliders/presets/text/audio prompts; `Qwen3-TTS-12Hz-1.7B-VoiceDesign` available via MCP `design_voice`.
- **Verified Gaps**: No VST/VST3/AU/CLAP plugins, no audio buses/submixes/aux sends/master bus FX, stereo only (no 5.1/7.1/Atmos), no Audio Mixer UI panel (track gain/pan/mute/solo & `AudioMeterHub` LUFS/peak have no UI), `SidechainDucker` is unwired.

---

## 9. Local AI Platform, C# Scripting & MCP Server

- **Local AI Platform (`AiModels/`, `AiInstaller/`, `ImageGenPanel/`)**:
  - **8 `uv`-isolated local AI packages**: `roto` (SAM-MT + MatAnyone-E, ~2.4 GB), `vocal-isolator` (Inworld Voice Isolator, ~1.6 GB), `depth` (Depth Pro 2, ~3.8 GB), `tts` (IndexTTS-2.5, ~6.5 GB), `transcribe` (Qwen3-ASR + ForcedAligner + MossFormer2, ~5.8 GB), `image-gen` (Krea-2-Turbo W4A4, ~8.4 GB, NVIDIA RTX >= CC 7.5 only), `slow-mo` (RIFE v4.6), and `verbatim` (CrisperWhisper), plus CPU-only **Silero VAD** (`silero_vad_runner.py`).
  - `AiModelManager` enforces **at most 1 AI model resident in VRAM** at a time. Built-in Hugging Face auth dialog, resumable downloads, hardware probe, and per-GPU `CUDA_VISIBLE_DEVICES` routing (NVIDIA CUDA only; no ROCm/XPU).
- **C# Scripting (`ScriptPanel/`)**: Roslyn top-level C# (`Sparky` API) with AST `ScriptGuard`, single-undo-step atomic rollback, `Sparky.Motion` choreography (`PunchIn`, `ShakeOnBeats`, `KineticWords`, `SpeedRamp`), `Sparky.Recipes` (`Disintegrate`, `Assemble`, `Parallax`), `Sparky.Audio.Beats()`, and an in-app AI Assistant (Anthropic / OpenAI / Ollama / LM Studio) with automatic error-feedback self-repair.
- **MCP Server & Creator Suite (`Features/Mcp/`)**: Loopback Streamable HTTP (`127.0.0.1:47600/mcp`) with `simple` (13 tools) and `full` (59 tools) modes, plus Creator tools: live HLSL effect/transition compilation with side-by-side compare, `ShadertoyAdapter`, procedural 3D `ModelBuilder` (JSON -> `.glb`), 2D `ImageBuilder` (SkiaSharp JSON -> PNG), headless Edge/Chrome `HtmlRasterizer` & audio-reactive `HtmlAnimator`, JS `AudioDspRunner`, opt-in `CodeClipRunner`, Sketchfab search/download, and visual/audio/motion feedback (`screenshot_frame`, `screenshot_strip`, `listen`, `motion_report`, `check_z_fighting`).

---

## 10. Decode, Export, Platform & Workspace

- **Hardware Video Decode (`Native/VideoDecoder/`, `VideoAndImageDecoding/`)**: Windows D3D11VA zero-copy (8-bit NV12 & 10-bit P010 to D3D12); Linux Direct NVDEC CUDA-to-Vulkan FD zero-copy, FFmpeg CUDA, VAAPI, CPU. Handles BT.709/601/2020 limited/full range.
- **Export (`ExportWindow/`, `Export.Queue.cs`)**: H.264 & H.265 (NVENC/AMF/QSV/VAAPI + CPU fallback), ProRes 422 HQ & ProRes 4444 alpha (10-bit CPU `prores_ks`), VP9 (with optional `PreserveAlpha` `yuva420p`), PNG sequence, SRT/VTT sidecar, standalone range audio export (WAV 16/24-bit, MP3, FLAC, AAC/M4A), batch audio clip WAV, **Add to Queue** background export, optional `CustomCrf` (0–51) override, and `AudioCodec` selector (`Auto`/`AAC`/`PCM 24`/`FLAC`/`Opus`). 8-bit BT.709 SDR pipeline (no HDR output, no AV1/DNxHR/EXR/GIF).
- **Workspace & App (`Features/Shared/`, `Features/Windows/`)**: Premiere-style binary-tree docking + floating windows + workspace presets, Dark/Light/System live theming, UI scale, English + Arabic (full RTL mirroring), customizable shortcut registry, Sketchfab browser, sanitized crash reporter, 34 CLI self-tests.
- **Verified Gaps**: No macOS, no OFX/VST plugin SDK, no cloud sync/collaboration, no EXR / Camera RAW (`.dng`/`.braw`/`.r3d`) / standalone `.svg` asset import.

---

## 11. Built-in-Code but Unwired / Partial Capabilities

| Capability | What Exists in Code | What Is Missing / Unwired | Location |
|---|---|---|---|
| **Multicam** | `CreateMulticamSequence` & `SwitchAngle` (splits + toggles `IsEnabled`) | Zero callers in UI, commands, scripts, or MCP | `Features/Panels/TimelinePanel/Core/Operations/Clip/Multicam.cs` |
| **Track Audio Mix & LUFS Meters** | `Track.AudioGainDb`/`AudioPan`/`IsMuted`/`IsSolo`, `AudioMeterHub` (LUFS/peak) | No Audio Mixer UI panel | `PlaybackPipeline/AudioOutput/AudioMetering.cs`, `AudioMixer.cs` |
| **Sidechain Ducking** | `SidechainDucker.Apply` peak envelope ducker | Only called in `Phase4SelfTest`; not wired to `AudioMixer` | `PlaybackPipeline/AudioOutput/AudioDucking.cs` |
| **3D Camera Solving** | `CameraSolution`, `CameraPath`, `CameraLinks`, `GroundTexture`, Scene Viewer cloud | No active SfM/SLAM solver creates `CameraSolution`s | `Features/Tracking/CameraSolution.cs`, `CameraPath.cs` |
| **Qwen3-TTS Voice Design** | `DesignVoiceAsync` (`Qwen3-TTS-12Hz-1.7B-VoiceDesign`) | Exposed via MCP `design_voice` only; no UI in `TtsPanel` | `Features/Mcp/McpAudio.cs` |

---

## 12. Comparison vs. Premiere Pro & After Effects

### A. Where SparkyEdit Already Surpasses Both
1. **AI-Native Creation & Control (MCP + Roslyn Scripting + Feedback Loop)**: 59-tool MCP server + C# `Sparky` API where an AI can inspect state, write live multipass HLSL shaders, generate 3D `.glb` models, render HTML/CSS/Canvas/WebGL2 graphics, synthesize JS audio, choreograph beat-synced motion, and verify its own work via `screenshot_frame`, `screenshot_strip`, `listen`, and `motion_report`. Neither Premiere nor AE has anything comparable natively.
2. **True Unified 3D Scene + Ray-Traced Shadows + Astronomical Sky in an NLE**: Real 3D glTF/GLB models, 128-bone posing, 3D extruded per-letter animated text, DXR 1.1 ray-traced shadows + CSM fallback, bokeh DoF, and procedural sun/moon/clouds/rain/snow/lightning directly on the NLE timeline — without round-tripping to a separate compositing app or Cinema 4D Lite.
3. **3D Ray-Traced CUDA Spatial Audio (`AudioRT`)**: Physical 8-band acoustic raytracing with Doppler shift, Fresnel wall diffraction, and 8 acoustic materials tied to 3D scene geometry — a capability neither Premiere nor AE has at all.
4. **Local-First Multi-Modal AI Suite**: 8 `uv`-isolated local AI packages (SAM-MT roto + MatAnyone-E matting, Depth Pro 2 + 3D depth mesh/relight/fog/lens-blur, Inworld vocal isolation, IndexTTS-2.5 emotion-controlled voice cloning + Qwen3-TTS voice design, Qwen3-ASR word-sync captions + MossFormer2 overlap separation, CrisperWhisper verbatim transcription, RIFE v4.6 slow-mo, Krea-2-Turbo image gen) plus CPU Silero VAD with zero cloud fees.
5. **Live `.spcustom` C++ Worlds & Picture-to-Particle Dissolve/Assemble**: Out-of-process custom 3D geometry/light generators and GPU-driven pixel-to-particle dissolve/assemble with depth displacement.
6. **Zero-Copy Decode + Cross-Platform (Windows + Linux)**: D3D11VA->D3D12 NT-handle zero-copy on Windows and Direct NVDEC CUDA->Vulkan zero-copy on Linux.

### B. Parity / Strong Coverage
- Core track-based NLE editing (Insert/Overwrite, Ripple/Rolling/Slip/Slide/RateStretch, Lift/Extract, Nesting, Adjustment Layers, Snapping, Proxies).
- Chroma keying with painted brush trainer & spill suppression, 23 blend modes, GPU keyframe lanes, `.cube` LUTs, 360 shader effects, 30 transitions, 28 particle presets.
- Silence auto-cutting, word-sync captions, and hardware-accelerated H.264/H.265/ProRes export.

### C. Key Gaps vs. Premiere Pro
- **Source Monitor & 3-Point Dual-Viewer Workflow** (no Source/Program split).
- **Audio Mixing & Routing**: No Audio Track Mixer UI, no buses/submixes/sends, no VST3/AU plugins, no surround 5.1/7.1, no live mic monitoring/punch-in, no active sidechain ducking UI.
- **Editorial Polish**: No wired Multicam UI, no text-based video editing.
- **Color & Scopes**: No Waveform/Vectorscope/Parade/Histogram scopes, no OCIO/ACES/HDR output.
- **Interchange & Codecs**: No FCPXML/AAF/EDL, no Camera RAW/EXR, no AV1/DNxHR export.

### D. Key Gaps vs. After Effects
- **Animation & Expressions**: No Value Graph editor (no Bezier overshoot curves in UI), no JS/text expression engine on parameters, no pre-comp collapse-transformations/3D camera rig parity for nested sequences.
- **Masking & Paint**: Effect masks are 32-pt polygons with global smooth (no per-vertex cubic Bezier pen handles); no Clone Stamp / Paint / Content-Aware Fill.
- **Tracking & 3D**: No active 3D Camera Solver (despite data/viewer readiness), no planar / 4-point corner-pin tracker, no IBL cubemap reflections, no glTF embedded animation playback, no track-to-track mattes, no node/OFX plugin ecosystem, max 4 shader effects per layer.
