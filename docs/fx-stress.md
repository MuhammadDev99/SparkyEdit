# Effect chain stress projects (Stage 0 baseline)

Four small projects that exercise the effect chain in every way that matters for the multi pass plan.
Build each one, play it, and collect the **EffectPerformance** log lines and the PNGs. Do this **before** any
renderer change (the baseline), and again after each stage, so the two can be compared.

## One time setup

Set these environment variables before starting SparkyEdit (a `.bat` file or the system settings):

| Variable | Value | What it does |
|---|---|---|
| `SPARKYEDIT_FX_DUMP` | a folder, e.g. `C:\fxdump\baseline` | saves a PNG of the finished frame next to each EffectPerformance line |
| `SPARKYEDIT_FX_DUMP_EVERY` | `1` (default) | one PNG every n-th log line (a line is written once per second while effect layers are drawn) |
| `SPARKYEDIT_FX_DUMP_MAX` | `60` (default) | stop after this many PNGs, so the folder cannot fill the disk |
| `SPARKYEDIT_SHADOW_DIAG` | `1` (optional) | rebuilds the per layer report every frame instead of every ~30 frames |

Rebuild the renderer once: `python BuildDlls.py --only renderer`, then the normal C# build.

Taking a PNG waits for the GPU once, so the frame it is taken in is a little slower. Leave `SPARKYEDIT_FX_DUMP` unset for normal work.

## How to collect a result (same for every project)

1. Start SparkyEdit with the variables above (use a new folder per run, e.g. `baseline`, `stage2`).
2. Open the project, play the clip for about 15 seconds. Do not scrub.
3. Open the SparkyLogger, filter to group **EffectPerformance**.
4. Send back: the compact lines of 3 consecutive seconds, the whole "EFFECT LAYERS" block, and the PNG folder.

What to look at in the log:

* `GPU frame ... ms` and `effect layers ... ms` (the compact line).
* Per layer: `mode` (PLAIN / PREFIX / FALLBACK), the `why` of a FALLBACK, and the `passes:` line (how many GPU passes, their effects, size and milliseconds).
* `chain textures alive ... MB` (memory held by the prefix textures).

The effect names below are the file names in `Effects/`; the Effects panel may show them with spaces or other capitals.

## Project (a): 64 colour effects on 4K

Purpose: a long chain that never samples neighbours must stay ONE pass and cost the same as today.

* Clip: any 3840x2160 video or image.
* Effects (64 in total): repeat this group of 13 colour effects four times, then add 12 of the same: brightnesscontrast, saturation, hueshift, temperature, tint, vibrance, splittone, sepia, posterize, vignette, filmgrain, invert, blackandwhite.
* Expected today: `mode PLAIN`, `passes: 1`.

## Project (b): Chroma Key + Sharpen + Glow + RGB Split on 4K

Purpose: spatial effects after a keying effect. Today only Glow sees the keyed picture; Sharpen and RGB Split read the original picture.

* Clip: a 3840x2160 green screen clip (or any clip, with the key colour set to something that is in the picture).
* Chain in this order: chromakey (turn **Edge Feather** above 0), sharpen, glow, rgbsplit.
* Expected today: `mode PREFIX` (Chroma Key, Sharpen into a texture, then Glow and RGB Split), or `FALLBACK` with a reason. **Look at the PNG**: does Sharpen and RGB Split show the keyed-out background? (they should not, but today they can).

## Project (c): 30 mixed spatial effects

Purpose: many effects that sample the picture, in one chain.

* Clip: 1920x1080 video.
* Effects: blur, sharpen, emboss, edgedetect, outline, wave, swirl, bulge, pixelate, mirror, zoomblur, rgbsplit, glitch, halftone, crt, dropshadow, longshadow, glow, then colour effects in between (saturation, tint, vignette, filmgrain, hueshift), until there are 30.
* Expected today: `PLAIN` or `PREFIX`/`FALLBACK`; the interesting number is the total GPU ms and whether it explodes.

## Project (d): the awkward cases (build each as its own small timeline)

Each of these is a case the legacy renderer handles with a fallback. Record the `mode` and `why` of each.

| # | Setup | Why it matters |
|---|---|---|
| d1 | chromakey -> glow -> motionblur on a normal clip | `sparky:pad` (Motion Blur and Glow draw on a bigger quad) |
| d2 | chromakey -> glow on a clip that is **inside a transition** (put a transition at its start, park the playhead in the transition) | transitions |
| d3 | chromakey -> glow on an **adjustment layer** over other clips | adjustment layers |
| d4 | chromakey -> glow on a clip, then open the **scene view** (the 3D view) | depth tested pictures |
| d5 | chromakey -> gaussianblur -> glow on a clip | Gaussian Blur is drawn from its own texture |
| d6 | chromakey -> glow -> glow (two Glow effects) | only the first marker effect gets a prefix texture |
| d7 | effects on a 3D object (cube / model): glow after any other effect | mesh draws |

## Reading the numbers

* Colour only chains (project a) are the control: they must not change in later stages.
* A **FALLBACK** line is the thing the plan removes: record its `why` and its ms per frame.
* Compare the baseline PNGs with the later ones by eye first. Colour only chains must match exactly; chains with Sharpen, Blur, RGB Split and similar after another effect are **expected to change** once they see the effects in front of them.
