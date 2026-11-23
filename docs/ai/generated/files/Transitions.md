# Transitions (generated file list)

## Transitions/
- `glitch.hlsl` (61)  - Glitch transition. Runs once per pixel for EACH clip of the cut (see kPSTransitionHead in Native/SceneRenderer/Shaders/LayerShaders.h): t.incoming = 0 the clip that is leaving t.incoming = 1 the clip that is arriving (dr
- `glitch.sptrans` Glitch

## Transitions/Audio/
- `constantgain.sptrans` Constant Gain
- `crossfade.sptrans` Crossfade
- `diptosilence.sptrans` Dip to Silence
- `exponential.sptrans` Exponential Fade

## Transitions/Basic/
- `crossdissolve.hlsl` (15)  - Cross Dissolve. Runs once per pixel for EACH clip of the cut (contract: kPSTransitionHead in Native/SceneRenderer/Shaders/LayerShaders.h).
- `crossdissolve.sptrans` Cross Dissolve
- `slide.hlsl` (19)  - Slide (push, right to left).
- `slide.sptrans` Slide
- `zoom.hlsl` (20)  - Zoom. The arriving clip grows from 60% to its size while it fades in; the leaving one swells to 140% (and fades out when nothing takes its place).
- `zoom.sptrans` Zoom

## Transitions/Dissolve/
- `diptoblack.hlsl` (37)  - Dip to Black. The leaving clip fades to black, stays black for a moment (Hold), then the arriving clip fades up out of black.
- `diptoblack.sptrans` Dip to Black
- `diptowhite.hlsl` (37)  - Dip to White. The leaving clip fades to white, stays white for a moment (Hold), then the arriving clip fades up out of white.
- `diptowhite.sptrans` Dip to White
- `organicdissolve.hlsl` (41)  - Organic Dissolve: the arriving clip eats the leaving one through fractal noise (SparkyStd: SpCentered, SpFbm, SpRemap, SpSmootherstep, SpPulse, SpBlackbody), and the front of the eating BURNS: a glowing edge in the colou
- `organicdissolve.sptrans` Organic Dissolve
- `pixeldissolve.hlsl` (40)  - Pixel Dissolve: the picture is cut into square blocks, each block switches to the arriving clip at its own random moment.
- `pixeldissolve.sptrans` Pixel Dissolve

## Transitions/Distort/
- `glitch.hlsl` (63)  - Glitch transition. Runs once per pixel for EACH clip of the cut (see kPSTransitionHead in Native/SceneRenderer/Shaders/LayerShaders.h): t.incoming = 0 the clip that is leaving t.incoming = 1 the clip that is arriving (dr
- `glitch.sptrans` Glitch
- `pixelate.hlsl` (37)  - Pixelate: the picture breaks up into bigger and bigger blocks, the clips swap in the middle, and the new picture sharpens up again.
- `pixelate.sptrans` Pixelate

## Transitions/Motion/
- `spin.hlsl` (35)  - Spin: the arriving clip spins in from the middle of the picture, growing as it turns, while it fades over the leaving clip.
- `spin.sptrans` Spin
- `whippan.hlsl` (38)  - Whip Pan: both clips are pushed across the screen fast, with a motion blur that is strongest while they move fastest.
- `whippan.sptrans` Whip Pan

## Transitions/Pair/
- `filmburn.hlsl` (51)  - Film Burn (PAIR transition, image set `burns`): a burn plate of the built-in set (Resources/EffectTextures/burns, 4 plates, 16 bit: R = the time a spot burns 0..1, G = fine detail, B = char) is the map of a fire.
- `filmburn.sptrans` Film Burn
- `inkmix.hlsl` (30)  - Ink Mix (PAIR transition): domain-warped fractal ink blooms carry the arriving clip into the leaving one.
- `inkmix.sptrans` Ink Mix
- `leakflash.hlsl` (40)  - Leak Flash (PAIR transition, image set `leaks`): a plate of the built-in HDR set (Resources/EffectTextures/leaks, 6 plates, 16 bit linear light, "gain": 4) swells over the canvas, the clips are cut inside the flash and t
- `leakflash.sptrans` Leak Flash
- `lightburn.hlsl` (25)  - Light Burn (PAIR transition): both clips are over-exposed toward a warm, blown-out white, the shot changes at the peak (hidden in the flash), and the exposure falls back on the new clip.
- `lightburn.sptrans` Light Burn
- `lumamatte.hlsl` (30)  - Luma Matte (PAIR transition, see docs/pair-transitions.md): the arriving clip appears through the BRIGHTNESS of a clip, like a luma matte in a compositor.
- `lumamatte.sptrans` Luma Matte
- `refract.hlsl` (37)  - Refract (PAIR transition): the leaving clip's EDGES bend the arriving clip like a sheet of glass while it fades in, with a colour split and a bright rim on the edges.
- `refract.sptrans` Refract

## Transitions/Scene/
- `cube.cs` (57)  - Stage 11 Showcase: 3D Cube Rotation with studio lighting & specular sheen 0=Left, 1=Right, 2=Up, 3=Down
- `cube.sptrans` 3D Cube
- `flythrough.cs` (42)  - Stage 11 Showcase: 3D Camera Fly-Through between floating clip planes
- `flythrough.sptrans` 3D Fly-Through
- `fold.cs` (77)  - Stage 11 Showcase: 3D Origami Accordion Fold
- `fold.sptrans` 3D Fold
- `pagecurl.cs` (94)  - Stage 11 Showcase: 3D Cylindrical Page Curl with shaded back side
- `pagecurl.sptrans` 3D Page Curl
- `shatter.cs` (79)  - Stage 11 Showcase: 3D Voronoi Shatter with deterministic baked physics
- `shatter.sptrans` 3D Shatter

## Transitions/Wipe/
- `barndoors.hlsl` (31)  - Barn Doors: the picture opens like a pair of doors from its middle and shows the arriving clip in the gap (or, reversed, the gap closes from the edges).
- `barndoors.sptrans` Barn Doors
- `iris.hlsl` (36)  - Iris: a circle grows from a point of the picture and reveals the arriving clip inside it (or, reversed, closes in on that point).
- `iris.sptrans` Iris
- `radialwipe.hlsl` (33)  - Radial Wipe (clock wipe): an edge turns around the centre of the picture like the hand of a clock and reveals the arriving clip.
- `radialwipe.sptrans` Radial Wipe
- `wipe.hlsl` (33)  - Wipe: a straight edge sweeps over the picture and reveals the arriving clip behind it.
- `wipe.sptrans` Wipe
