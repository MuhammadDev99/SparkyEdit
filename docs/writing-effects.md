# Writing an effect

An effect is one `.hlsl` file that defines `float4 Effect(EffectInput e)` (plus helpers). The contract is in `Native/SceneRenderer/Shaders/LayerShaders.h`.

## The one rule
`Fetch(uv)` is **this effect's input picture**: the result of every effect before it, at any `uv`. `e.color` is the same picture at `e.uv`.

## Pass head or pointwise
* An effect that calls `Fetch(...)` (comments are ignored) is a **pass head**: the host needs its input as a texture, so it starts a new pass. Cost: one pass over the picture.
* An effect that only uses `e.color` is **pointwise**: it is fused into the pass in front of it. Cost: a few ALU ops inside an existing pass. 20 pointwise effects in a row are still ONE pass.
* If you only call `Fetch(e.uv)` (never another position) add `// sparky:pointwise` to be fused. The log warns if the file also calls `Fetch` with anything else.
* `// sparky:pad` (the quad is drawn bigger, `e.uv` is outside 0..1 in the room), `// sparky:reach`, `// sparky:gpu-gaussian` (a host node, not a shader) as documented in their effect files.
* Nothing ever runs another effect, so what you pay for is: your pass, once per pixel, however many times you call `Fetch`.

## Reading the log (group EffectPerformance)
```
L 0 draw=2 slot=1 src=1920x1080 cover=... mode=MULTI why= fx=...
P draw=2 passes=3 tex=2 skipped=0 pad=1 plan=2|5+1
M draw=2 state=multi passes=3 ran=2 ... why=
      passes: 3 | P0 [Chroma Key] -> texture ..., 0.31 ms | P1 [Glow + Vignette]...
```
* `plan=` passes separated by `|`, effects of one pass joined by `+`, `B<id>` = Gaussian Blur node, `T` = the layer's transition (effects first, the transition last), `-` = present pass.
* Each pass has its GPU time; a layer costs the sum. A slow effect is the pass that shows a big number.
* `mode=PLAIN` / `state=plain` = the effects did not run this frame; `why=` says why. This is never silent.
* `K` lines: static result cache (`hit` = the passes before the last one were not run). `pipelines:` lines: compile times (async = the clip showed without the effect meanwhile).
* `SPARKYEDIT_FX_CLASSIFY_ALL=1` prints every effect's classification once (`samples=1` = pass head).

## Not confined to the picture (effects that move or spread pixels)
An effect that pushes pixels past the picture's own rectangle (shake, sway, handheld, glow, blur, shadows...) needs **room**: the host draws the layer's quad bigger and every pass texture covers picture + room.
Three things, all of them required:
1. `// sparky:pad` in the .hlsl (somewhere, a comment is enough). The host then writes the room into **floats 7 and 8** of the effect, so the library starts any parameter that would land there at float 9 instead (`EffectLibrary.Parse`).
2. Say how much room it needs: either `// sparky:reach` (float 1 = reach in % of the width, Glow) or, for an effect that moves the picture, an entry in `EffectReach.s_movers` keyed by the effect id (Handheld, Camera Shake, Impact Shake, Sway, Vibrate).
3. The shader must not clamp to the picture when it has room: under `#ifdef SPARKY_MULTIPASS` use `Fetch(room ? uv : saturate(uv))` (the host returns transparent black outside the input), otherwise `Fetch(saturate(uv))` and zero the taps outside 0..1 when `room` is true. See `MoveTap` in `Effects/Motion/handheld.hlsl`.
`room = e.values2.w > 0.0 || e.values3.x > 0.0`. No room (adjustment layer, 3D object) = the plain clamped fetch as before.

## 2D and 3D
Every picture effect works on flat 2D clips, on clips switched to 3D, and on cubes, spheres, imported models and 3D particles. For an object the renderer draws it alone into a transparent canvas sized picture (`SR_BeginIsolate`) and runs the chain on that: `e.uv` is then the CANVAS (0..1 = the whole frame) and alpha is 0 where the object is not. The old `// sparky:object` marker is no longer needed. Keep alpha derived from `e.color.a` (as the shipped effects do) so the effect stays on the object.

### Effects that work relative to the picture's rectangle
Put `// sparky:frame` in the .hlsl (Round Corners, Vignette, Crop, Mirror, the generators, Swirl, Bulge, Zoom Blur have it). On a 3D object / 3D particles the scene builder (`SceneBuilder.FrameObjectEffects`) puts each run of such effects between two internal passes (`EffectLibrary.ObjectFrame` / `ObjectUnframe`), so `e.uv` 0..1 is the object's on-screen bounding rectangle (turned with the object: its sides follow the screen direction of the object's own axes, so a rolled object keeps its corners), and `e.aspect` is that rectangle's aspect when every effect of the chain is framed (otherwise the canvas' aspect). An imported model's rectangle is its fitted cube's. Cost: two extra passes, and the framed picture is canvas sized, so a small object is stretched (a little soft).

`// sparky:cuts` marks an effect that turns parts of the picture transparent (Crop, Round Corners, Chroma Key). On a 3D object with depth of field the renderer then stamps a depth only where the finished picture is visible, so what the effect cut away shows the scene behind the object. Effects without it leave the object's real depth alone.

## Standard library (SparkyStd)
Every effect AND transition can call the Sparky standard library: hashes, noise (Perlin, simplex, Voronoi, fBm, ridged, turbulence, domain warp, curl), 2D SDF shapes, easing, colour (OKLab, HSV, ACES / AgX tonemaps, blackbody, cosine palettes, dither), blend and alpha helpers, lens helpers. Nothing to declare or include.
* **Where the list lives:** `Native/SceneRenderer/Shaders/SparkyStd.hlsl` (readable source, one `// @api <signature> - <what it returns>` line per function). `tools/gen_sparky_std.py` turns it into `SparkyStd.gen.h` (committed; `BuildDlls.py` regenerates it; `python tools/gen_sparky_std.py --check` fails when it is stale). `get_creator_guide` builds its "STANDARD LIBRARY" list from the same file (`Features/Mcp/Creator/SparkyStdApi.cs`), so the guide cannot drift.
* **Rule 1, pure:** library code has no `Fetch`, no textures and no `e.` / `t.` inputs, so the pass planner (which classifies an effect from its own source only) is unaffected. Calling a library function never turns a pointwise effect into a pass head.
* **Rule 2, names:** every function starts with `Sp`, every constant with `SP_`. Do not define such names yourself. In an effect your own definition is renamed by `Wrap()` and wins; in a transition it is a compile error.
* Loop bounds are constants (`SpFbm(p, octaves)` runs 8 iterations at most). Derivative helpers are named `...Aa` (`SpFillAa`, `SpStrokeAa`): call them outside `if` / loops.
* The library is inserted once per shader, after the declarations and before your code, in the effect passes (`EffectPipeline.cpp`: `MultipassPreamble`, `PlainPreamble`) and the plain / last-pass transition (`TransitionPipeline.cpp`). Blur, DOF, sky and the other internal shaders do not get it.
* `SPARKYEDIT_FX_STD=off` leaves the library out (bisecting compile time or behaviour). Shaders that use it then fail to compile and play without the effect, as any broken effect does.

## Textures (image sets, Stage 04)
Effects AND transitions (layer and pair mode) can read pictures: utility textures (blue noise, tileable noise, grain), film and lens plates (light leaks, burns, dust, lens dirt, bokeh), 3D LUT grades, and the user's or the AI's own pictures.
* **Declare:** `"textures": [ { "name": "leak", "folder": "leaks" } ]` in the `.speffect` / `.sptrans` (max 4). The host defines `SPARKY_TEX_LEAK` (a `Texture2DArray`, one slice per image) in front of the HLSL. `"folder"` is a plain name (looked up in `%AppData%\SparkyEdit\EffectTextures`, then `Resources\EffectTextures` next to the exe) or `./sub/folder` next to the effect's own file; `..`, absolute paths, drive letters and back slashes are refused (`EffectImageSets.ResolveFolder`). Optional per entry: `kind` (`images` default | `lut` | `hdr`), `channels` (1 | 4), `srgb`, `gain` (hdr: what a file's 1.0 means), `maxSize` (default 2048), `compress`.
* **Read:** `FxTexLod(t, uv, slice, lod)` (any uv, mirrored; `SampleLevel`, legal in branches and loops), `FxTexAutoLod(t, imageUv)` (call once at the top of `Effect`, it uses derivatives), `FxTexSize`, `FxTexLayers`, and the standard library helpers that take a texture: `SpLutAt` / `SpLut` / `SpLutSize` (3D LUT), `SpBlueNoise`, `SpTexWrap` (wrapping bilinear for tileable plates), `SpTexSlices`. They live in `Native/SceneRenderer/Shaders/SparkyStdTex.hlsl` (generated header `SparkyStdTex.gen.h`) and are added to a shader ONLY when its source contains `SPARKY_TEX_`; a shader without textures is byte for byte what it was. Library code that takes a texture does not break rule 1: the pass planner only looks for `Fetch(` in the effect's own source.
* **A set that is not loaded is a 1 x 1 array** (the helpers return neutral values: a LUT gives the colour back, blue noise falls back to `SpIgn`, `SpTexWrap` gives 0.5 gray). Test `FxTexSize(t).x < 2.0` when the look would be wrong without the plate.
* **HDR plates** (`leaks`, `burns`) are 16 bit linear light PNGs read as RGBA16F, so there is no banding; `"gain": 4` on `leaks` because a file's 1.0 means four times white. Expose them onto the picture with `1 - (1 - rgb) * exp(-light)` and finish with `SpDither8`.
* **Built-in pack:** `Resources/EffectTextures/` is GENERATED by `tools/gen_effect_textures.py` (numpy + Pillow, fixed seeds, CC0, see `LICENSES.md`): `bluenoise`, `noise`, `grain`, `dust`, `leaks`, `burns`, `lensdirt`, `bokeh`, `luts`. `paper` is the old, separate footage set.
* **Memory:** sets are loaded once per slot when first used, kept in a GPU texture array with a mip chain, and the slots of unused sets are given back under a cap (`SPARKYEDIT_FX_TEX_MB`, see `generated/envvars.md`). Kill switch `SPARKYEDIT_FX_TEX=off`: transitions with textures, `lut` / `hdr` sets and `./` folders then see an empty 1 x 1 set; the old form (plain folder, `images`: `paper`) never changes.
* **From the MCP:** `create_effect` / `create_transition` / `preview_*` take `"textures": [ { "name", "from" } ]` with `builtin:<set>`, `builtin:<set>/<file>`, `asset:<name>`, `image:<name>` (made by `create_image` / `create_html_image`) or `file:<absolute path>`. Everything that is not built in is COPIED to `%AppData%\SparkyEdit\Effects\AI\<id>\<name>\` (transitions: `Transitions\AI`) and the saved definition names `./<id>/<name>`, so the effect keeps its pictures after a restart. `list_effect_textures` shows the sets with a contact sheet. Code: `Features/Mcp/Creator/EffectTextureSources.cs`.
* **Showcase:** effects `lightleak`, `lensdirt`, `filmlook` (LUT + grain + dust + gate weave); pair transitions `filmburn`, `leakflash`.

### `// sparky:linear` (HDR between passes)
Put `// sparky:linear` anywhere in the .hlsl. `Fetch()` then returns the pass textures (RGBA16F, premultiplied) **without** the `saturate()` it applies otherwise, so values above 1.0 (glow, flashes, light) survive from one pass to the next. The marker is read like `sparky:pad` (a substring search of the source); without it nothing changes and existing content renders bit-identically. Typical use: `SpSrgbToLinear` -> work in HDR -> `SpTonemapAgx` -> `SpLinearToSrgb` -> `SpDither8`. The plain 8-bit / YUV input path always stays clamped (it cannot hold more).


## Depth and matte (Stage 05)
`// sparky:depth` or `// sparky:matte` in the .hlsl (a substring search, like `sparky:pad`) adds `HasDepth()`, `HasMatte()`, `FetchDepth(uv)` (0 = near, 1 = far; 1 outside the picture), `FetchMatte(uv)` (1 = subject) and `DepthNormal(uv[, relief])` (view space, y up) to the pass shader (`kPSAuxDecl` in `LayerShaders.h`). Without a marker nothing is added and the shader is byte identical to before.
* **Where the data comes from.** Depth: the Depth panel's media for the clip's source (`DepthView.TryGetDepthMedia`), decoded by `LayerDecoder.TryDecodeDepth` as a second stream at the SAME source seconds as the colour (owner id = clip id + 1e9, so the read positions never fight); only cached depth, the model never loads while playing. Matte: the alpha of the effect's input picture when the picture has its own alpha or the clip carries a Rotoscope effect (`FetchMatte` reads `Fetch(uv).a`, so it makes the effect a sampling effect); matte pictures from SAM caches do not exist yet (the `g_AuxMatte` slot and flag 4 are in place).
* **Space.** The aux pictures are in PICTURE space, the same uv the effect gets, so a pass in padded space (after Glow) needs no transform. Outside 0..1: depth 1, matte 0.
* **Layout (INVARIANTS).** `g_AuxDepth` / `g_AuxMatte` (`Texture2D`) sit in every head that shares the layer layout (next to `g_FxTex0..7`), are kept alive by `SparkyFxKeep()`, and are DYNAMIC variables bound per draw (`BindDrawAux`, cleared after the draw). The host tells the shader what exists through `g_TParams.xy` (a transition's inputs, unused in effect passes): `x` = 1 depth bound, `y` = 1 matte is the input alpha, 2 a matte picture is bound (`FillAuxConsts`).
* **Always degrade.** `if (HasDepth() < 0.5) return e.color;` first. Effect Controls shows a "uses depth" badge; a clip that wants depth and has none is listed in `AuxHints.MissingDepth`.
* **Kill switch** `SPARKYEDIT_FX_AUX=off`: nothing is bound, `HasDepth()` / `HasMatte()` are 0 everywhere.
* **Not yet:** pair transitions (`FetchDepthFrom/To`), 3D isolate depth, 16 bit depth and the bilateral upsample, per-source normalisation bounds, SAM matte caches. See `docs/vfx-unlock/reports/stage-05.md`.

## Multi pass effects (Stage 06)
An effect whose `.speffect` lists `"passes"` is a **node** of the chain, like the Gaussian Blur: it reads the picture before it and runs its own sub-passes into textures of its own (`Frame/MultiPass.cpp`). The `.hlsl` has no `Effect`; every pass names an entry (`float4 Name(EffectInput e)`).
```json
"passes": [ { "name": "bright", "entry": "Bright", "scale": 0.5, "input": "source" },
            { "name": "down1", "entry": "Down", "scale": 0.25, "input": "bright", "format": "r11g11b10f" },
            { "name": "final", "entry": "Final", "scale": 1.0, "input": "source", "extra": ["down1"] } ]
```
* `scale` is relative to the node's input size (0.0625 .. 1, at least 16 px); `input` is `"source"` or an EARLIER pass; `extra` = up to 3 earlier passes read with `FetchPass(SPARKY_PASS_<NAME>, uv)` (2 when the effect has `sparky:matte`); `format` `rgba16f` (default) or `r11g11b10f` (opaque pyramids). At most 8 passes. Supports `sparky:pad` (floats 7, 8 = room per side).
* Inside a pass: `Fetch(uv)` = its input (HDR kept), `FetchPremul(uv)`, `FetchPass`, `PassTexel()`, `PassSize()`. The LAST pass is the effect's output; the host's generated main mixes Strength and the mask into it (original = what the last pass reads as its input: let it read `source`).
* Planner: the node is never fused with a neighbour; the plan line spells it out (`P ... plan=1|9#bright|9#down1|9#final|3`), the `M` line carries `multi=<nodes> multiSub=<sub-passes>`. A node ends a chain with a present pass, like a blur. It is all or nothing: while any sub-pass pipeline compiles (or failed) the picture goes on unchanged (`skipped` in the `M` line).
* Memory: textures live in `SRRenderer::MultiWorks` (one per node of a frame, kept while the size is the same, freed after ~300 frames unused), counted in the pool budget and in `poolKB`. The static result cache (Stage 9) does not keep a layer that has a node.
* Kill switch `SPARKYEDIT_FX_MULTIPASS_EFFECTS=off`: only the final pass runs, every extra bound to the node's own input.
* C#: `EffectPasses.Parse` checks the table and names the offending pass; `RegisterEffectPasses` calls `SR_RegisterEffectPasses` right after `SR_RegisterEffectShader` (an old DLL lacks it: the effect fails visibly). `create_effect` / `preview_effect` accept `"passes"`.

## Backdrop (Stage 07)
An effect that carries `// sparky:backdrop` can read **the canvas under its layer** (the 3D scene and every layer below it in draw order): frosted glass, titles that bend the footage, heat haze, light wrap.
```hlsl
// sparky:backdrop
// sparky:backdrop-reach 12      (optional: how far beyond the layer's quad the effect looks, % of the quad's longer side; default 10, max 100)
float4 Effect(EffectInput e)
{
    if (HasBackdrop() < 0.5) return e.color;
    float3 glass = FetchBackdropBlur(e.uv, e.values2.x / 100.0).rgb;       // radius in canvas heights
    return float4(glass, e.color.a);                                       // the layer's own alpha is the pane
}
```
* **API** (`kPSBackdropDecl`, only added to a pass whose effects carry the marker): `HasBackdrop()`, `FetchBackdrop(uv)` (sharp), `FetchBackdropBlur(uv, radius)` (five taps of the mip chain), `PictureToCanvas(uv)`. `uv` is in picture units, like `Fetch`.
* **Where it exists.** Only in the layer's LAST pass (the draw onto the canvas): earlier passes run before the canvas has anything under the layer. Put the effect last. Not on adjustment layers (their picture is the canvas: use `Fetch`),
  not inside transitions, on 3D objects (isolate), with a blend mode, in the scene view, or inside a multi pass effect's sub-passes: `HasBackdrop() = 0`, `FetchBackdrop` = transparent black. The `B` line of the effect report says why.
* **Mapping.** The canvas point of the shaded pixel is `SV_POSITION` (exact for any transform, perspective included); other picture uvs use the local Jacobian of picture uv -> canvas pixels (`SparkyBackdropInit`, called at the top of the generated main).
* **Host** (`Frame/Backdrop.cpp`): right before the last pass is drawn, the layer's screen rectangle (padded quad + reach) is copied from the canvas (MSAA resolved first) into `BackdropTex` (canvas format, full mips) and bound as `g_AuxBackdrop`
  (a DYNAMIC variable of the layer layout, 1x1 placeholder otherwise, put back after the draw). Consecutive backdrop layers whose rectangles do not overlap share ONE copy (the `B` line says `copy` / `shared`).
  Constants of that draw: `g_TIn` = the copied rectangle (canvas pixels), `g_Trans.zw` = the canvas size, `g_TParams.z` = 1.
* **Limits.** The canvas is 8 bit, so the backdrop has no HDR; the mip blur is approximate near the rectangle's edge (the lookup is clamped inside the copy).
* **Kill switch** `SPARKYEDIT_FX_BACKDROP=off`: nothing is copied, `HasBackdrop()` = 0 everywhere. C#: `ShaderEffectDefinition.NeedsBackdrop`, Effect Controls shows a "uses backdrop" badge.
* **Showcase** `Effects/Backdrop/`: `glasscard`, `refracttitle`, `heathaze`, `lightwrap`. `preview_effect` previews them on a rounded panel over the preview picture.

## Time (Stage 08)
An effect that carries `// sparky:time(min, max)` can read **the same clip at other frames**: `FetchAt(uv, int frameOffset)`, `FetchAtLerp(uv, float frameOffset)`, `HasTemporal()`, `TimeWindowMin()`, `TimeWindowMax()`
(`kPSTimeDecl`, added with the aux block to a pass whose effects carry the marker).
```hlsl
// sparky:time(-4, 0)
float4 Effect(EffectInput e)
{
    if (HasTemporal() < 0.5) return e.color;
    return float4(max(e.color.rgb, FetchAt(e.uv, -2).rgb * 0.6), e.color.a);
}
```
* **Scope.** `FetchAt` is the clip's decoded SOURCE picture at that frame, not the result of the effects before it at that time: such an effect goes first in the chain.
* **Offsets** are in frames of the clip as played (speed 2 steps two source frames, a reversed clip walks the file backwards), clamped to the clip's source range. The window (|offset| <= 12, span <= 12, always contains 0) is the union over the layer's effects.
* **Deterministic.** The host (`LayerDecoder.TryDecodeTemporal`) decodes every offset at the source time of the current frame + offset x step (one decoder stream per offset), so playback, scrubbing and export agree. No history.
* **Native** (`Frame/Temporal.cpp`, `SR_SetLastDrawTemporal`): the pictures are copied by the GPU into one `Texture2DArray` per layer (`g_AuxTime`, a DYNAMIC variable, bound/cleared with the aux pictures; `g_TParams.w` = 112 + first offset, 0 = none). Cap 128 MB per layer (`SPARKYEDIT_FX_TEMPORAL_CAP_MB`): the host trims the window, the renderer refuses a bigger one. Report line `T`.
* **Not done:** NV12 / half resolution ring storage (the decoder hands over RGB pictures), a persistent ring across frames, the preview scrub quality mode (stride 2): see `docs/vfx-unlock/reports/stage-08.md`.
* **Kill switch** `SPARKYEDIT_FX_TEMPORAL=off`. C#: `ShaderEffectDefinition.NeedsTime` / `TimeWindow`; Effect Controls shows a "uses frames -6...0" badge. Self test: `SparkyEdit.exe --fx-temporal-test [video.mp4]`.
* **Showcase** `Effects/Time/`: `echo`, `slitscan`, `timedisplace`, `motionsmear`.

## Picture particles and the Dissolve Front (Stage 09)
A Particles clip can be BORN from a clip's pixels (`"shape": "Picture"` in the particle settings): `pictureSource` (`"clip:<id>"`), `pictureWeight` (`Alpha` | `Luma` | `Matte` | `Edge`), `pictureColor`, `pictureDepth` (0..1), `pictureReveal` (`None` | `Sweep` | `Noise` | `Radial`) with `revealDirection`, `revealSoftness`, `revealRoughness`, `revealScale`, `revealSeed`, `revealStart`, `revealSeconds`, and `pictureAssemble` (reversed). All are optional; a file without them loads unchanged.
* **The front.** A moving line over the picture. `SpFront*` in `SparkyStd.hlsl` (the region `@front-begin` .. `@front-end`, self contained, Fetch-free) is compiled BOTH into the `dissolvefront` effect (hides the picture behind the line) and into the picture emitter's vertex shader (particles are born ON the line, `SpFrontPoint`), so effect and emitter agree to the pixel. `PlaybackPipeline/SceneComposition/PictureFront.cs` is the C# twin (same hash, constants, formulas); `tests/test_pixel_particles.py` compares the texts and `SparkyEdit.exe --fx-front-test` checks the maths. Keep the three in step.
* **Emission is on the GPU.** Positions and colours are computed in the emitter's vertex shader from the clip's picture (`SR_SetLastEmitterPicture`, optional depth and matte): no CPU readback, deterministic seeds (scrubbing and export give the same particles). A Picture emitter may use up to 200k particles per second and 500k alive (every other emitter keeps its old caps).
* **Recipes.** `Sparky.Recipes.Disintegrate / Assemble` and `Sparky.Transitions.Disintegrate` (`Features/Panels/ScriptPanel/Api/RecipesApi.cs`): one `ChangeTracker.Track` scope = one undo step.
* **Kill switch** `SPARKYEDIT_FX_PICTURE_PARTICLES=off`: no picture emitter pipeline, `SR_EmitterPicturesSupported` = 0, a Picture emitter is drawn as a box (older DLL / new exe behaves the same).
* **Showcase** `Effects/Particles/dissolvefront`, `Particles/Picture/`: `dust-snap`, `ember-burn`, `spark-assemble`.

## Pair transitions (`"mode": "pair"`)
A transition normally runs once per clip and can only change that clip's alpha. With `"mode": "pair"` in the `.sptrans` the shader runs once per canvas pixel, sees both clips (`FetchFrom(uv)` / `FetchTo(uv)`,
canvas uv, straight alpha) and returns the final pixel: `float4 Transition(PairInput t)`. Up to 128 parameters (`t.values`..`values4` for 0..15, `SparkyParam(t, i)` for 0..127). At progress 0 return the leaving
clip, at 1 the arriving clip. Use `SpUnpremul(SpPremul(a) * (1 - r) + SpPremul(b) * r)` to mix. 2D clips only (3D clips cross dissolve). Full design: `docs/pair-transitions.md`. Kill switch: `SPARKYEDIT_FX_PAIR=off`.
Built-ins: `Transitions/Pair/` (lumamatte, inkmix, refract, lightburn).


## Depth mesh (Stage 10): 2.5D footage

Not an effect: a **Transform** option of a video / image clip. Turn on `3D`, then `Depth Mesh` (needs depth from the Depth panel and a camera clip). The picture is drawn on a grid pushed out by its depth, so camera moves show parallax; DOF and the 3D draw order see the displaced picture.

| Parameter | Meaning |
|---|---|
| `depthMesh` | switch |
| `depthStrength` | how far the nearest point stands in front of the farthest, % of the picture height |
| `depthFocus` | the depth (0 far .. 100 near) that stays on the clip's plane |
| `meshResolution` | cells along the long side (64..512); half while an Effect Controls value is dragged |
| `edgeFill` / `edgeCut` | `Cut` drops triangles over a depth jump larger than `edgeCut` % of the depth range; `Stretch` keeps them |
| `depthSmoothing` | video: frames of depth averaged (0..5) against wobble |

Effects on the clip run on the flat picture first, then the grid is drawn. No depth = the normal flat 3D clip plus the "Generate depth" hint. Scripts: `clip.SetDepthMesh(...)`, `Sparky.Recipes.Parallax(clip, seconds, move)`. Kill switch `SPARKYEDIT_FX_DEPTHMESH=off`. Not done: per-vertex edge feather, 16 bit depth.
