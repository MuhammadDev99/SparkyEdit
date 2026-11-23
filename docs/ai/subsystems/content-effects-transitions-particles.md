# Effects, transitions, particles (data driven)

Adding a file adds the feature; no C# change. `SparkyEdit.csproj` copies `Effects\**`, `Transitions\**`, `Particles\**` next to the exe; libraries scan them recursively and also `%AppData%\SparkyEdit\<Effects|Transitions|Particles>` (AI made ones in `...\AI`).

| Kind | Files | Loader | Reference |
|---|---|---|---|
| Effect | `Effects/<Category>/name.speffect` (JSON) + `name.hlsl` defining `float4 Effect(EffectInput e)` | `Features/Panels/EffectsPanel/EffectLibrary.cs` (`ShaderEffectDefinition`) | `docs/writing-effects.md`, doc comment on `EffectLibrary` |
| Transition | `Transitions/<Category>/name.sptrans` + `.hlsl` | `Features/Panels/TransitionsPanel/TransitionLibrary.cs` | `docs/stage7-transitions.md` |
| Particle preset | `Particles/<Category>/name.spparticle` (settings, may `extends` another) | `PlaybackPipeline/SceneComposition/ParticleLibrary.cs` | `ParticleSettings.cs` |
| Audio effect | an effect with an `audioMode` | `PlaybackPipeline/AudioOutput/Effects/AudioFxProcessors.cs` (`AudioFxFactory`) | |

`.speffect` shape: `id`, `name`, `description`, `category`, `shader` (relative path) or `shaderSource`, `params[]` (`name`, `key` optional, `default`, `min`, `max`, `unit`, `step`, `decimals`, `type` e.g. `checkbox`). Example: `Effects/Motion/handheld.speffect`. Ids and param keys are saved in projects: do not rename.

**All presets with params:** `generated/content_catalog.md`. Panels: `EffectsPanel`, `TransitionsPanel`, `ParticlePanel`, `TextEffectsPanel`; controls: `EffectControlsPanel`, `TransitionControlsPanel`.

**Rules of thumb:** pointwise vs pass head, `sparky:pad / reach / frame / cuts / pointwise / gpu-gaussian` markers: see `docs/writing-effects.md`. Transitions: effects first, the transition last in the chain. After adding a shader, read the `EffectPerformance` log lines (`plan=`, `mode=`, `why=`) to confirm how it was classified.

**Standard library:** effects and transitions can call `Sp*` functions (noise, SDF, easing, colour, lens) without declaring anything: source `Native/SceneRenderer/Shaders/SparkyStd.hlsl`, generated header `SparkyStd.gen.h`, list in `get_creator_guide`; marker `// sparky:linear` = unclamped HDR `Fetch`; switch `SPARKYEDIT_FX_STD=off`. See "Standard library" in `docs/writing-effects.md`. Do not define names starting with `Sp` / `SP_` in content.


## Pair transitions (Stage 03)
`"mode": "pair"` in a `.sptrans` = one shader per canvas pixel that sees both clips (`PairInput`, `FetchFrom`, `FetchTo`), up to 15 params. Library: `TransitionDefinition.Mode`, `ParamLimit`. Renderer:
`DiligentRenderer.MarkPairTransition` / `PairDrawOrder` -> `SR_SetLastDrawPairTransition` -> role targets in `Frame/RenderCanvas.cpp` -> `Frame/PairComposite.cpp`. Showcase: `Transitions/Pair/`.
Kill switch `SPARKYEDIT_FX_PAIR=off`. Design: `docs/pair-transitions.md`.


## Textures (Stage 04)
`"textures"` in a `.speffect` / `.sptrans` (max 4, same parser for both: `EffectImageSets.Parse`) gives the HLSL `SPARKY_TEX_<NAME>` texture arrays. Folders: a plain name (AppData `EffectTextures`, then built-in `Resources/EffectTextures`) or `./sub` next to the file;
`EffectImageSets.ResolveFolder` is the only place that decides what a folder may be. `kind` images / lut (`.cube` -> strip, `CubeLut`) / hdr (16 bit, `gain`). Helpers: `Shaders/SparkyStdTex.hlsl` (only added to shaders that use a set). Upload: `DiligentRenderer.RegisterEffect` / `RegisterTransition` -> `UploadImageSet` -> `Frame/EffectTextures.cpp`.
Pack: `tools/gen_effect_textures.py` -> `Resources/EffectTextures/` (CC0, `LICENSES.md`). MCP: `Features/Mcp/Creator/EffectTextureSources.cs` (the `textures` argument, copies into `Effects|Transitions/AI/<id>/<name>`, `list_effect_textures`).
Kill switch `SPARKYEDIT_FX_TEX=off`. Tests: `python tests/test_textures.py`, `SparkyEdit.exe --tex-test`. Showcase: `lightleak`, `lensdirt`, `filmlook`, `Transitions/Pair/filmburn`, `leakflash`.

## Picture particles (Stage 09)
Particle shape `Picture` (`ParticleEmitterShape.Picture`, shape code 8): a particle is born at a pixel of another clip's picture and takes its colour (settings `PictureSource`, `PictureWeight`, `PictureColor`, `PictureDepth`, `PictureReveal` + `Reveal*`, `PictureAssemble`; all optional). Born on the GPU in the emitter's vertex shader (`kEmitterPictureVSAdd`, `Pipelines/ParticlePipeline.cpp`, `SR_SetLastEmitterPicture`): no readback, every number a function of the particle number. The moving line the particles are born on (the "front") is the `SpFront*` region of `SparkyStd.hlsl` (also in `SparkyFront.gen.h`), the same text the `dissolvefront` effect uses, with `PictureFront.cs` as the C# twin. Recipes: `Sparky.Recipes.Disintegrate / Assemble`, `Sparky.Transitions.Disintegrate` (`RecipesApi.cs`, one undo step). Caps for a Picture emitter: 200k per second, 500k alive. Kill switch `SPARKYEDIT_FX_PICTURE_PARTICLES=off`. Tests: `python tests/test_pixel_particles.py`, `SparkyEdit.exe --fx-front-test`. Showcase: `dissolvefront`, `dust-snap`, `ember-burn`, `spark-assemble`.
