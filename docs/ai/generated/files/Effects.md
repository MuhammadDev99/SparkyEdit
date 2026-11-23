# Effects (generated file list)

## Effects/Audio/
- `autowah.speffect` Auto-Wah
- `bitcrusher.speffect` Lo-Fi
- `chorus.speffect` Chorus
- `compressor.speffect` Compressor
- `distortion.speffect` Distortion
- `echo.speffect` Echo
- `equalizer.speffect` Equalizer
- `filter.speffect` Filter
- `flanger.speffect` Flanger
- `pan.speffect` Pan & Width
- `phaser.speffect` Phaser
- `pitch.speffect` Voice Changer
- `reverb.speffect` Reverb
- `robot.speffect` Robot Voice
- `spatial.speffect` Speaker Acoustics
- `tremolo.speffect` Tremolo

## Effects/Backdrop/
- `glasscard.hlsl` (47) sparky:backdrop sparky:backdrop-reach - Glass Card: the layer becomes a pane of frosted glass over what is UNDER it.
- `glasscard.speffect` Glass Card
- `heathaze.hlsl` (28) sparky:backdrop sparky:backdrop-reach - Heat Haze: curl noise bends the picture UNDER the layer wherever the layer is opaque.
- `heathaze.speffect` Heat Haze
- `lightwrap.hlsl` (33) sparky:backdrop sparky:backdrop-reach - Light Wrap: the blurred picture UNDER the layer is added just inside the layer's edge, so a cut-out subject picks up the light of its background.
- `lightwrap.speffect` Light Wrap
- `refracttitle.hlsl` (50) sparky:backdrop sparky:backdrop-reach - Refract Title: the layer's shape (text, logo, PNG) is a lens over what is UNDER it.
- `refracttitle.speffect` Refract Title

## Effects/Blur/
- `automotionblur.hlsl` (73) sparky:automotion sparky:object sparky:pad - Auto Motion Blur: a camera-shutter smear along the movement the host MEASURES (no angle to set).
- `automotionblur.speffect` Auto Motion Blur
- `blur.hlsl` (39) sparky:pad - Blur: spiral sampling of its input picture.
- `blur.speffect` Blur
- `gaussianblur.hlsl` (14) sparky:gpu-gaussian - Gaussian Blur: a true Gaussian, rendered entirely on the GPU.
- `gaussianblur.speffect` Gaussian Blur
- `motionblur.hlsl` (107) sparky:motion sparky:object sparky:pad - Motion Blur: a camera-shutter smear.
- `motionblur.speffect` Motion Blur

## Effects/Color/
- `blackandwhite.hlsl` (10)  - Black & White: Rec.709 luma, blended by Amount.
- `blackandwhite.speffect` Black & White
- `brightnesscontrast.hlsl` (11)  - Brightness & Contrast: contrast pivots around mid grey, brightness is added after.
- `brightnesscontrast.speffect` Brightness & Contrast
- `cinegrade.hlsl` (35) sparky:linear - sparky:linear <- Fetch() hands out earlier passes unclamped, so HDR light (glow, flashes) reaches this grade and the tonemap rolls it off instead of clipping it Cine Grade: a cinematic grade in three steps (SparkyStd).
- `cinegrade.speffect` Cine Grade
- `hueshift.hlsl` (19)  - Hue Shift: rotation in the YIQ colour space (luma stays, the chroma plane turns).
- `hueshift.speffect` Hue Shift
- `invert.hlsl` (10)  - Invert: blends the colour towards its negative.
- `invert.speffect` Invert
- `posterize.hlsl` (10)  - Posterize: quantises each channel to N levels.
- `posterize.speffect` Posterize
- `saturation.hlsl` (10)  - Saturation: 0 = grey, 100 = unchanged, above = more vivid.
- `saturation.speffect` Saturation
- `sepia.hlsl` (13)  - Sepia: the classic tone matrix, blended by Amount.
- `sepia.speffect` Sepia
- `solidcolor.hlsl` (9)  - Solid Color: every pixel that is not transparent gets the colour (a silhouette); the alpha of the picture is kept, so soft edges stay soft.
- `solidcolor.speffect` Solid Color
- `splittone.hlsl` (16)  - Split Tone: shadows and highlights each get a colour (alpha = strength); Balance moves the split point.
- `splittone.speffect` Split Tone
- `temperature.hlsl` (15)  - Temperature & Tint: shifts the channels the way a white balance slider does (warm = more red, less blue; tint = green / magenta).
- `temperature.speffect` Temperature & Tint
- `tint.hlsl` (11)  - Tint: duotone-style wash; the colour's alpha is the strength.
- `tint.speffect` Tint
- `vibrance.hlsl` (17)  - Vibrance: a saturation boost that weighs by how muted each pixel is, so skin tones and strong colours do not clip.
- `vibrance.speffect` Vibrance

## Effects/Depth/
- `depthfog.hlsl` (25) sparky:depth sparky:pointwise - Depth Fog: atmospheric haze that grows with distance, so the far background sinks into fog and the subject stays clear.
- `depthfog.speffect` Depth Fog
- `depthglitch.hlsl` (40) sparky:depth - Depth Glitch: the picture tears, shifts and splits its colours only beyond a depth (or only in front of it), so the background glitches while the subject stays clean.
- `depthglitch.speffect` Depth Glitch
- `relight.hlsl` (41) sparky:depth sparky:pointwise - Relight: a light you can move across the picture, shading it with the surface normals made from the clip's depth (a face turns toward the light, a wall behind it stays darker).
- `relight.speffect` Relight
- `subjectglow.hlsl` (39) sparky:matte - Subject Glow: a soft rim of light around the subject, found from the matte (the picture's own alpha: a Rotoscope cut-out, keyed footage or a PNG cut-out), glowing outward into the background.
- `subjectglow.speffect` Subject Glow

## Effects/Distort/
- `bulge.hlsl` (18) sparky:frame - sparky:frame <- marker: on a 3D object / 3D particles this effect sees the object's on-screen bounding rectangle as its picture (uv 0..1), not the whole canvas Lens Bulge: pixels inside the radius are pushed away from (b
- `bulge.speffect` Lens Bulge
- `glitch.hlsl` (32)  - Glitch: the picture is cut into horizontal bands that re-roll a few times a second; some bands slide sideways and tear their red / blue channels apart.
- `glitch.speffect` Glitch
- `heatdistort.hlsl` (21)  - Heat Distort: the picture shimmers like air above hot tarmac or an engine.
- `heatdistort.speffect` Heat Distort
- `mirror.hlsl` (15) sparky:frame - sparky:frame <- marker: on a 3D object / 3D particles this effect sees the object's on-screen bounding rectangle as its picture (uv 0..1), not the whole canvas Mirror: folds the picture along its centre line.
- `mirror.speffect` Mirror
- `pixelate.hlsl` (12)  - Pixelate: blocks across the picture, aspect-corrected.
- `pixelate.speffect` Pixelate
- `rgbsplit.hlsl` (14)  - RGB Split: samples its input picture three times.
- `rgbsplit.speffect` RGB Split
- `swirl.hlsl` (19) sparky:frame - sparky:frame <- marker: on a 3D object / 3D particles this effect sees the object's on-screen bounding rectangle as its picture (uv 0..1), not the whole canvas Swirl: rotates each pixel around the centre by an angle that
- `swirl.speffect` Swirl
- `wave.hlsl` (10)  - Wave: horizontal sine displacement, animated by e.time.
- `wave.speffect` Wave
- `zoomblur.hlsl` (24) sparky:frame - sparky:frame <- marker: on a 3D object / 3D particles this effect sees the object's on-screen bounding rectangle as its picture (uv 0..1), not the whole canvas Zoom Blur: averages taps along the line from each pixel to t
- `zoomblur.speffect` Zoom Blur

## Effects/Generate/
- `checkerboard.hlsl` (34) sparky:frame - sparky:frame <- marker: on a 3D object / 3D particles this effect sees the object's on-screen bounding rectangle as its picture (uv 0..1), not the whole canvas Checkerboard.
- `checkerboard.speffect` Checkerboard
- `dots.hlsl` (28) sparky:frame - sparky:frame <- marker: on a 3D object / 3D particles this effect sees the object's on-screen bounding rectangle as its picture (uv 0..1), not the whole canvas Dots.
- `dots.speffect` Dots
- `gradient.hlsl` (30) sparky:frame - sparky:frame <- marker: on a 3D object / 3D particles this effect sees the object's on-screen bounding rectangle as its picture (uv 0..1), not the whole canvas Gradient.
- `gradient.speffect` Gradient
- `squares.hlsl` (28) sparky:frame - sparky:frame <- marker: on a 3D object / 3D particles this effect sees the object's on-screen bounding rectangle as its picture (uv 0..1), not the whole canvas Squares.
- `squares.speffect` Squares
- `stripes.hlsl` (32) sparky:frame - sparky:frame <- marker: on a 3D object / 3D particles this effect sees the object's on-screen bounding rectangle as its picture (uv 0..1), not the whole canvas Stripes.
- `stripes.speffect` Stripes

## Effects/Keying/
- `chromakey.hlsl` (119) sparky:cuts - sparky:cuts <- marker: this effect turns parts of the picture transparent; on a 3D object its depth must not stay in the scene where the picture was cut away (see isoOwnDepthWanted in Native/SceneRenderer/Frame/RenderCan
- `chromakey.speffect` Chroma Key

## Effects/Motion/
- `camerashake.hlsl` (78) sparky:pad - Camera Shake: the whole picture is jolted around by smooth random noise (sideways, up / down and a little roll), with optional motion blur.
- `camerashake.speffect` Camera Shake
- `handheld.hlsl` (81) sparky:pad - Handheld: the picture drifts like a camera held in the hands: slow wandering, a fine fast tremor, a little roll and a gentle breathing zoom.
- `handheld.speffect` Handheld
- `impactshake.hlsl` (81) sparky:pad - Impact Shake: a hit every Interval seconds: the picture is slammed in a random direction, rattles and settles (exponential decay), with an optional zoom punch.
- `impactshake.speffect` Impact Shake
- `physics.speffect` Physics
- `sway.hlsl` (43) sparky:pad - Sway: a slow rolling and drifting, like a boat on the water or a floating camera.
- `sway.speffect` Sway
- `vibrate.hlsl` (68) sparky:pad - Vibrate: a fast, tight buzz, like a camera on a running engine.
- `vibrate.speffect` Vibrate

## Effects/Multipass/
- `anamorphic.hlsl` (53) sparky:multipass - Anamorphic Streaks: horizontal blue streaks that run out of the bright spots, like the flare of an anamorphic cinema lens.
- `anamorphic.speffect` Anamorphic Streaks
- `bloomhdr.hlsl` (77) sparky:multipass - Bloom HDR: glow that behaves like light.
- `bloomhdr.speffect` Bloom HDR
- `frostedglass.hlsl` (39) sparky:multipass - Frosted Glass: the picture seen through a sheet of frosted glass: a soft multi scale blur, bent by a fine noise normal (refraction) with a faint light sheen.
- `frostedglass.speffect` Frosted Glass
- `lensblur.hlsl` (39) sparky:depth sparky:multipass - Lens Blur: a disc shaped (bokeh) blur where bright spots turn into round discs, not a Gaussian smear.
- `lensblur.speffect` Lens Blur

## Effects/Particles/
- `dissolvefront.hlsl` (28) sparky:frame - Dissolve Front: a moving line sweeps over the picture and everything behind it is GONE (Invert: everything behind it is there, in front of it gone).
- `dissolvefront.speffect` Dissolve Front

## Effects/Stylize/
- `cartoon.hlsl` (96) sparky:object - Cartoon: flatten fine detail, quantise the brightness into a few cel-shaded bands (colours stay vivid), then draw ink lines on top.
- `cartoon.speffect` Cartoon
- `crt.hlsl` (27)  - CRT: barrel distortion, scanlines, an RGB phosphor triad and a slight flicker; outside the curved glass it is black.
- `crt.speffect` CRT Monitor
- `dropshadow.hlsl` (49) sparky:pad - Drop Shadow: the picture's alpha, shifted and blurred, painted behind the picture.
- `dropshadow.speffect` Drop Shadow
- `edgedetect.hlsl` (19)  - Edge Detect: Sobel filter on the luminance of its input picture.
- `edgedetect.speffect` Edge Detect
- `emboss.hlsl` (15)  - Emboss: the difference of two taps on opposite sides, along the light direction, added to mid grey.
- `emboss.speffect` Emboss
- `filmgrain.hlsl` (18)  - Film Grain: hashed per-cell noise that re-rolls 24 times a second.
- `filmgrain.speffect` Film Grain
- `filmlook.hlsl` (56)  - Film Look (Stage 04, image sets): three built-in sets in ONE effect.
- `filmlook.speffect` Film Look
- `glow.hlsl` (46) sparky:pad sparky:reach - Glow: the bright part of the picture (above the threshold) is blurred with a golden-angle spiral and added back.
- `glow.speffect` Glow
- `halftone.hlsl` (25)  - Halftone: a rotated grid of dots; the dot radius grows with the darkness of the picture under its centre.
- `halftone.speffect` Halftone
- `inkbleed.hlsl` (30) sparky:frame - sparky:frame <- on a 3D object the noise pattern follows the object's own rectangle Ink Bleed: ink spreads over the picture in organic, slowly moving blots.
- `inkbleed.speffect` Ink Bleed
- `lensdirt.hlsl` (60)  - Lens Dirt (Stage 04, image sets): the plates of the built-in set `lensdirt` (Resources/EffectTextures/lensdirt, 3 gray plates: smudges, specks, a fingerprint; bright where the glass is dirty) are lit by the BLURRED HIGHL
- `lensdirt.speffect` Lens Dirt
- `lightleak.hlsl` (51)  - Light Leak (Stage 04, image sets): film light leaks from the built-in HDR plate set `leaks` (Resources/EffectTextures/leaks: 6 plates, 16 bit, linear light, a file's 1.0 is 4 times white: "gain": 4 in the .speffect).
- `lightleak.speffect` Light Leak
- `longshadow.hlsl` (41) sparky:pad - Long Shadow: every visible pixel casts a flat shadow along a direction.
- `longshadow.speffect` Long Shadow
- `outline.hlsl` (87) sparky:pad - Outline: a ring of the chosen colour around the edge of the visible pixels, outside of it, inside of it, or half and half.
- `outline.speffect` Outline
- `paper.hlsl` (167)  - Paper: a literal frame of a video of crumpled paper laid over the picture with a blend mode (default Linear Burn: picture + frame - 1), exactly as if that video sat on top of the picture with that Blend Mode.
- `paper.speffect` Paper
- `sharpen.hlsl` (16)  - Sharpen: original + amount * (original - blurred), the blur being a small ring of taps on its input picture.
- `sharpen.speffect` Sharpen
- `vignette.hlsl` (13) sparky:frame - sparky:frame <- marker: on a 3D object / 3D particles this effect sees the object's on-screen bounding rectangle as its picture (uv 0..1), not the whole canvas Vignette: radial darkening towards the corners.
- `vignette.speffect` Vignette

## Effects/Time/
- `echo.hlsl` (34) sparky:time - Echo: ghost copies of the clip from the frames before this one, fading behind it (motion trails).
- `echo.speffect` Echo
- `motionsmear.hlsl` (28) sparky:time - Motion Smear: an average of the clip's previous frames, each weighted by how different it is from the current picture, so only what moves is smeared.
- `motionsmear.speffect` Motion Smear
- `slitscan.hlsl` (27) sparky:time - Slit Scan: every row / column / ring / brightness level reads the clip at a different earlier frame, so moving things are bent along time.
- `slitscan.speffect` Slit Scan
- `timedisplace.hlsl` (25) sparky:time - Time Displace: each part of the picture shows a different earlier moment, chosen by a drifting noise field.
- `timedisplace.speffect` Time Displace

## Effects/Transform/
- `crop.hlsl` (34) sparky:cuts sparky:frame - sparky:cuts <- marker: this effect turns parts of the picture transparent; on a 3D object its depth must not stay in the scene where the picture was cut away (see isoOwnDepthWanted in Native/SceneRenderer/Frame/RenderCan
- `crop.speffect` Crop
- `roundcorners.hlsl` (89) sparky:cuts sparky:frame - sparky:cuts <- marker: this effect turns parts of the picture transparent; on a 3D object its depth must not stay in the scene where the picture was cut away (see isoOwnDepthWanted in Native/SceneRenderer/Frame/RenderCan
- `roundcorners.speffect` Round Corners
