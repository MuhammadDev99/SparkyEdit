# Custom clip contract (`.spcustom`)

A custom clip is an out-of-process world (C++, Python, Rust, ...) that the editor drives frame by frame. The **contract** is the small, versioned agreement between the editor and that world. Goal: SparkyEdit is a helper, never an obstacle. A world should be able to ignore everything it does not need, and the editor should never break a world that predates a feature.

Code: `Features/Panels/AssetPanel/Blueprint/CustomContract.cs` (vocabulary + parsing), `Custom.cs` (`CustomManifest`), host `PlaybackPipeline/VideoAndImageDecoding/CustomClipHost.cs`, request building `PlaybackPipeline/FrameScheduling/ClipResolver.cs`.

## The five rules
1. **Additive only.** A field or capability may be added, never changed in meaning or removed. A contract version bump means "more is possible", not "different".
2. **Unknown is ignored.** Unknown manifest fields and unknown *optional* capabilities never fail loading.
3. **Declare, then receive.** The editor sends a world only what its manifest asked for (`inputs`), and consumes only what it declared (`outputs`). Nothing is sent "just in case".
4. **Every capability has a fallback.** If a world cannot take an optional input, or the editor cannot provide it, the clip still renders (for example as a flat picture). Only `"required"` capabilities can block loading.
5. **Bad data is loud.** Anything the loader fixes or rejects is reported as a diagnostic (and shown by `--validate-custom`). Nothing is silently dropped. Errors reject the manifest and surface as the asset's load error.

A manifest without `"contract"` is **legacy** (contract 0). It loads exactly as it always did, with one info note.

## Manifest
```json
{
  "contract": 1,
  "id": "voxel-world-10s",
  "name": "Voxel World",
  "command": ["./game_worker"],
  "width": 1280, "height": 720, "fps": 30, "duration": 10.0,
  "stateful": true,
  "inputs":  { "camera": "optional" },
  "outputs": { "color": "required", "depth": "optional" },
  "params": [ { "key": "fov", "name": "Field of View", "type": "slider", "default": 75, "min": 40, "max": 110, "step": 1 } ]
}
```
- `contract`: whole number >= 1. Absent = legacy. Newer than the editor understands = warning, still loads.
- `inputs` / `outputs`: name to `"required"` | `"optional"` | `"off"` (or `true` = optional, `false` = off).
- Parameter `key`s are the saved-file format (`.sparky` stores values by key). Never rename one without a migration.

## Capability vocabulary (v1)
| Name | Direction | Provided / consumed by this editor build | Meaning |
|---|---|---|---|
| `color` | output | yes (always, cannot be turned off) | BGRA8 frame |
| `camera` | input | **yes** | The application camera (the Camera clip) sent with each request; the world renders what that camera sees (see "Camera input") |
| `geometry` | output | **yes** | Real 3D content (triangle meshes, lights) the editor draws in the 3D scene, lit, shadowed and depth-tested, from any camera including the Scene Viewer's orbit camera (see "Geometry output") |
| `lights` | input | **not yet** | Editor scene light (direction, color) |
| `depth` | output | **not yet** | Per-pixel depth for correct occlusion with other 3D layers |
| `anchors` | output | **not yet** | Named 3D points the world publishes for editor objects to attach to |

"Not yet" capabilities are part of the contract so worlds can declare them early. Declaring one optional is accepted (info note, nothing is sent). Declaring one `"required"` is rejected with a clear error until the editor provides it. `CustomContract.Inputs` / `Outputs` hold the "provided" flags: flip a flag to `true` in the same change that implements the capability.

## Wire protocol (unchanged from before the contract)
- Editor to worker, one JSON line on stdin: `frame`, `time`, `fps`, `width`, `height`, `reset` (stateful worlds: restart the simulation), `params`.
- `params` is keyed by parameter key. Wire shapes: number = number, color = `[r,g,b,a]` (0..1), vector2 = `[x,y]`, bool = bool, choice = integer index.
- Worker to editor on stdout: 16-byte header `"SPCF"`, int32 width, int32 height, uint32 flags (bit 0 = has alpha, bit 1 = error), then `width*height*4` BGRA8 bytes. With the error flag, the `width` field is the byte length of a UTF-8 error message that follows.
- Limits: 16..3840 x 16..2160, 5 s preview timeout per frame, a crashed worker is isolated and restarted.

New capabilities extend the request JSON (new optional fields) and the response (new optional trailing blocks, flagged in the header), and only for worlds that declared them. Old workers keep seeing exactly the request above.

## Geometry output (real 3D)
A world that declares `"outputs": { "geometry": "optional" }` may send real 3D content after its picture. Header flag value 4 says a world section follows the BGRA bytes; the editor ignores the flag unless the manifest declared `geometry`. The picture stays mandatory: it is the card thumbnail and the fallback.
- Section: `"SPWD"`, u32 version (1), u32 blockCount, then blocks of `{ char[4] type, u32 byteLength, payload }`. Little endian.
- `MESH` block: u32 id, u32 vertexCount, u32 indexCount, f32 r g b a, f32 opacity, u32 flags (1 unlit, 2 see-through, 4 double sided), then `vertexCount * 8` floats (position, normal, uv) and `indexCount` u32 indices. The `id` must stay stable between frames so the GPU copy is updated in place instead of recreated.
- `LITE` block: u32 count, then per light (40 bytes) u32 type (0 sun, 1 bulb), f32 xyz (sun: direction toward the light; bulb: position), f32 rgb, f32 intensity, f32 range, u32 castShadow. Lights are merged into the scene's lights.
- Unknown block types are skipped and reported (a newer world on an older editor); a damaged block keeps the good blocks before it and reports `Problem`. Never silent, never fatal. Limits are the `Max*` constants in `CustomWorldReader`.
- Space: the same as the camera input (canvas heights, +X right, +Y up, +Z toward the viewer, origin at the clip centre). The clip's Transform places it in the scene.
- Presentation: the geometry is drawn only when the clip is a **3D layer**. In 2D mode (the Transform 3D switch off) the clip is the flat picture, which is the fallback. A new clip of a geometry world is seeded with Transform > 3D on (`CustomWorldStyling.SeedNew`).
- Code: reader `PlaybackPipeline/VideoAndImageDecoding/CustomWorldReader.cs`, host `CustomClipHost.TryGetWorld`, placement `SceneBuilder` (`RenderLayer.CustomWorld`), drawing `DiligentRenderer.AddCustomWorld`. C++ helper for workers: `CustomElements/common/world.h`; example element: `CustomElements/balloon-pop`.
- Known limits: the Scene Viewer's click-to-select gizmo may not pick the geometry; no custom shaders, volumes or GPU point sprites yet (new block types extend this list without breaking old worlds).

## Camera input (`"inputs": { "camera": "optional" }`)
The camera is never part of a world: it is the Camera clip on the timeline, the one camera of the application. Every world that declares `camera` (a Voxel World, a balloons clip, ...) receives the same camera, so worlds line up. Worlds that do not declare it, and timelines with no Camera clip, behave exactly as before (the world keeps its own view).

Request gets one more optional field, `camera`, built by `SceneBuilder.WorldCameraOf` and attached in `ClipResolver.AttachWorldCameras`:
```json
"camera": { "position": [x, y, z], "forward": [x, y, z], "up": [x, y, z], "fov": 50.0, "perspective": true, "aspect": 1.7778, "units": "canvas-heights" }
```
- Space: **the world clip's own space.** The camera is carried back through the world clip's Transform, so the clip's Position / Rotation / Scale (Z counts, even in 2D mode) place the world in the scene and moving the world clip moves the world under the camera.
- Axes are the editor's: +X right, +Y up, +Z toward the viewer; the default camera sits on +Z looking down -Z. A world that is left-handed or uses another axis convention converts on its side (the Voxel worker flips Z).
- Unit: canvas heights (1 = the canvas height). `fov` is the vertical field of view in degrees; `aspect` is the width / height of the picture the world renders (its manifest size).
- `perspective` is false for an orthographic Camera clip; a world that cannot do that may ignore it.
- Presentation: a world that received a camera is drawn as one **flat, full-frame picture** that is not moved by the camera again and ignores its own Transform (the Transform already placed the world inside the picture). The 2D / 3D switch has no effect on it. A solved camera track also counts as the camera.
- Frame cache: the pose is part of the cache key, so a moved camera never shows a stale frame.

Known limits: the pose ignores a Camera value being dragged in Effect Controls until the drag ends; only worlds directly on the timeline get a camera (not inside nested sequences); a world that sends only a picture is flat over the scene (it cannot yet be in front of or behind a 3D object, that needs the `depth` output) and the Scene Viewer's free orbit camera is not used for it. A world that sends `geometry` and is a 3D layer does not have these limits (see "Geometry output").

## Diagnostics
`ContractDiagnostic(Severity, Code, Message)`; read from `CustomManifest.Diagnostics` / `CustomAsset.Diagnostics`.
| Code | Severity | Meaning |
|---|---|---|
| `contract.legacy` | info | no `"contract"` declared |
| `contract.version` | error | `"contract"` is not a whole number >= 1 |
| `contract.newer` | warning | newer than this editor understands |
| `inputs.<n>.unsupported` / `outputs.<n>.unsupported` | info (optional) / error (required) | defined by the contract, not provided by this build yet |
| `inputs.<n>.unknown` / `outputs.<n>.unknown` | info (optional) / error (required) | not in the contract at all |
| `inputs.shape`, `<section>.<n>.level` | warning | wrong JSON shape; ignored |
| `outputs.color.off` | warning | color cannot be turned off |
| `params[i].shape`, `params[i].key`, `params[i].duplicate`, `params[k].type`, `params[k].range`, `params[k].default`, `manifest.<field>` | warning | a value the loader had to fix or skip |

## Check a clip
```
SparkyEdit --validate-custom path/to/clip.spcustom            # manifest + two real worker frames
SparkyEdit --validate-custom path/to/clip.spcustom --manifest-only
```
Prints the contract, declared inputs/outputs, every diagnostic, frame timings and returned size, and warns about a wrong-size or flat-color frame. Exit code 0 = conforms. No window or GPU needed. Contract rules are covered by `--custom-clip-test`.

## Roadmap (each step is optional for worlds and ships behind a flag flip)
1. ~~`camera` input~~ done (see "Camera input"). Next for it: use the Scene Viewer's own camera, and live camera drags.
1b. ~~`geometry` output~~ done (meshes and lights). Next block types: GPU points, volumes, per-part shaders.
2. `depth` output: composite other 3D layers (text, particles) with occlusion, for picture-only worlds.
3. `lights` input and `anchors` output.
4. Optional runtime handshake (`hello` / `ready`) for worlds that want to confirm what they will receive. It will be opt-in per manifest, because existing workers do not expect extra input lines.

Known limit: custom parameter definitions live in one registry keyed by parameter key (`EffectRegistry.RegisterCustomParams`). Two clips declaring the same key with different ranges collide (last loaded wins). Scoping the registry per clip is planned.
