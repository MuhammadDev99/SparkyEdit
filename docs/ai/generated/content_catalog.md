# Content catalog (generated)

Effects, transitions and particle presets are DATA FILES, not code: drop a file in `Effects/`, `Transitions/` or `Particles/` and it appears in the app (see `EffectLibrary`, `TransitionLibrary`, `ParticleLibrary`). Ids below are what scripts and the MCP `get_catalog` use.

## Effects (`.speffect` + `.hlsl`) - 90 files

### Backdrop
- `glasscard` (Glass Card) `Effects/Backdrop/glasscard.speffect` - shader `glasscard.hlsl` [sparky:backdrop sparky:backdrop-reach] - params: Tint, Blur, Tint Amount, Edge Bend, Edge Width, Rim Light, Frost Grain
- `heathaze` (Heat Haze) `Effects/Backdrop/heathaze.speffect` - shader `heathaze.hlsl` [sparky:backdrop sparky:backdrop-reach] - params: Amount, Scale, Speed, Rise, Detail
- `lightwrap` (Light Wrap) `Effects/Backdrop/lightwrap.speffect` - shader `lightwrap.hlsl` [sparky:backdrop sparky:backdrop-reach] - params: Width, Intensity, Softness, Saturation
- `refracttitle` (Refract Title) `Effects/Backdrop/refracttitle.speffect` - shader `refracttitle.hlsl` [sparky:backdrop sparky:backdrop-reach] - params: Tint, Bend, Thickness, Dispersion, Tint Amount, Shine
### Blur
- `automotionblur` (Auto Motion Blur) `Effects/Blur/automotionblur.speffect` - shader `automotionblur.hlsl` [sparky:automotion sparky:object sparky:pad] - params: Motion source, Amount, Shutter angle, Smoothing (frames), Max length, Highlights
- `blur` (Blur) `Effects/Blur/blur.speffect` - shader `blur.hlsl` [sparky:pad] - params: Radius, Repeat Edges
- `gaussianblur` (Gaussian Blur) `Effects/Blur/gaussianblur.speffect` - shader `gaussianblur.hlsl` [sparky:gpu-gaussian] - params: Radius, Repeat Edges
- `lensblur` (Lens Blur) `Effects/Multipass/lensblur.speffect` - shader `lensblur.hlsl` [sparky:depth sparky:multipass] - params: Radius, Highlight Boost, Focus Depth, Focus Range
- `motionblur` (Motion Blur) `Effects/Blur/motionblur.speffect` - shader `motionblur.hlsl` [sparky:motion sparky:object sparky:pad] - params: Mode, Amount, Angle, Shutter angle, Centre, Highlights
### Color
- `blackandwhite` (Black & White) `Effects/Color/blackandwhite.speffect` - shader `blackandwhite.hlsl` - params: Amount
- `brightnesscontrast` (Brightness & Contrast) `Effects/Color/brightnesscontrast.speffect` - shader `brightnesscontrast.hlsl` - params: Brightness, Contrast
- `cinegrade` (Cine Grade) `Effects/Color/cinegrade.speffect` - shader `cinegrade.hlsl` [sparky:linear] - params: Exposure, Contrast, Saturation, Hue Shift, Warmth, Tint, Tonemap
- `hueshift` (Hue Shift) `Effects/Color/hueshift.speffect` - shader `hueshift.hlsl` - params: Hue
- `invert` (Invert) `Effects/Color/invert.speffect` - shader `invert.hlsl` - params: Amount
- `posterize` (Posterize) `Effects/Color/posterize.speffect` - shader `posterize.hlsl` - params: Levels, Mix
- `saturation` (Saturation) `Effects/Color/saturation.speffect` - shader `saturation.hlsl` - params: Saturation
- `sepia` (Sepia) `Effects/Color/sepia.speffect` - shader `sepia.hlsl` - params: Amount
- `solidcolor` (Solid Color) `Effects/Color/solidcolor.speffect` - shader `solidcolor.hlsl` - params: Color
- `splittone` (Split Tone) `Effects/Color/splittone.speffect` - shader `splittone.hlsl` - params: Shadows, Highlights, Balance
- `temperature` (Temperature & Tint) `Effects/Color/temperature.speffect` - shader `temperature.hlsl` - params: Temperature, Tint
- `tint` (Tint) `Effects/Color/tint.speffect` - shader `tint.hlsl` - params: Color
- `vibrance` (Vibrance) `Effects/Color/vibrance.speffect` - shader `vibrance.hlsl` - params: Amount
### Depth
- `depthfog` (Depth Fog) `Effects/Depth/depthfog.speffect` - shader `depthfog.hlsl` [sparky:depth sparky:pointwise] - params: Fog Colour, Density, Start, End, Height
- `depthglitch` (Depth Glitch) `Effects/Depth/depthglitch.speffect` - shader `depthglitch.hlsl` [sparky:depth] - params: Depth, Softness, Amount, Blocks, Speed, Colour Split, Region
- `relight` (Relight) `Effects/Depth/relight.speffect` - shader `relight.hlsl` [sparky:depth sparky:pointwise] - params: Light Colour, Light, Intensity, Ambient, Relief, Height, Wrap, Smooth
- `subjectglow` (Subject Glow) `Effects/Depth/subjectglow.speffect` - shader `subjectglow.hlsl` [sparky:matte] - params: Glow Colour, Radius, Intensity, Falloff
### Distort
- `bulge` (Lens Bulge) `Effects/Distort/bulge.speffect` - shader `bulge.hlsl` [sparky:frame] - params: Amount, Radius, Centre
- `frostedglass` (Frosted Glass) `Effects/Multipass/frostedglass.speffect` - shader `frostedglass.hlsl` [sparky:multipass] - params: Frost, Refraction, Grain Size, Sheen
- `glitch` (Glitch) `Effects/Distort/glitch.speffect` - shader `glitch.hlsl` - params: Intensity, Band size, Speed, Colour tear
- `heatdistort` (Heat Distort) `Effects/Distort/heatdistort.speffect` - shader `heatdistort.hlsl` - params: Amount, Scale, Speed, Rise
- `mirror` (Mirror) `Effects/Distort/mirror.speffect` - shader `mirror.hlsl` [sparky:frame] - params: Side
- `pixelate` (Pixelate) `Effects/Distort/pixelate.speffect` - shader `pixelate.hlsl` - params: Blocks
- `rgbsplit` (RGB Split) `Effects/Distort/rgbsplit.speffect` - shader `rgbsplit.hlsl` - params: Amount, Angle
- `swirl` (Swirl) `Effects/Distort/swirl.speffect` - shader `swirl.hlsl` [sparky:frame] - params: Angle, Radius, Centre
- `wave` (Wave) `Effects/Distort/wave.speffect` - shader `wave.hlsl` - params: Amplitude, Frequency, Speed
- `zoomblur` (Zoom Blur) `Effects/Distort/zoomblur.speffect` - shader `zoomblur.hlsl` [sparky:frame] - params: Amount, Centre, Samples
### Dynamics
- `audio-compressor` (Compressor) `Effects/Audio/compressor.speffect` - params: Threshold, Ratio, Attack, Release, Make-up Gain
### Fun
- `audio-bitcrusher` (Lo-Fi) `Effects/Audio/bitcrusher.speffect` - params: Bit Depth, Sample Rate, Mix
- `audio-distortion` (Distortion) `Effects/Audio/distortion.speffect` - params: Drive, Type, Tone, Output, Mix
- `audio-pitch` (Voice Changer) `Effects/Audio/pitch.speffect` - params: Pitch, Fine Tune, Grain Size, Mix
- `audio-robot` (Robot Voice) `Effects/Audio/robot.speffect` - params: Frequency, Wobble, Mix, Wave
### Generate
- `checkerboard` (Checkerboard) `Effects/Generate/checkerboard.speffect` - shader `checkerboard.hlsl` [sparky:frame] - params: Count, Angle, Offset, Color 1, Color 2, Softness, Scroll
- `dots` (Dots) `Effects/Generate/dots.speffect` - shader `dots.hlsl` [sparky:frame] - params: Count, Size, Angle, Offset, Dot color, Background, Softness, Scroll
- `gradient` (Gradient) `Effects/Generate/gradient.speffect` - shader `gradient.hlsl` [sparky:frame] - params: Angle, Repeat, Offset, Start color, End color, Scroll
- `squares` (Squares) `Effects/Generate/squares.speffect` - shader `squares.hlsl` [sparky:frame] - params: Count, Size, Angle, Offset, Square color, Background, Softness, Scroll
- `stripes` (Stripes) `Effects/Generate/stripes.speffect` - shader `stripes.hlsl` [sparky:frame] - params: Count, Angle, Thickness, Offset, Stripe color, Background, Softness, Scroll
### Keying
- `chromakey` (Chroma Key) `Effects/Keying/chromakey.speffect` - shader `chromakey.hlsl` [sparky:cuts] - params: Key Color, Similarity, Smoothness, Spill Suppression, Edge Shrink, Edge Feather, Show Matte, Paint Luma Range, Paint Color Range
### Light
- `anamorphic` (Anamorphic Streaks) `Effects/Multipass/anamorphic.speffect` - shader `anamorphic.hlsl` [sparky:multipass] - params: Threshold, Streak Length, Intensity, Ghost, Tint
- `bloomhdr` (Bloom HDR) `Effects/Multipass/bloomhdr.speffect` - shader `bloomhdr.hlsl` [sparky:multipass] - params: Threshold, Knee, Intensity, Spread, Tint
### Modulation
- `audio-autowah` (Auto-Wah) `Effects/Audio/autowah.speffect` - params: Mode, Rate, Sensitivity, Depth, Frequency, Resonance (Q), Mix
- `audio-chorus` (Chorus) `Effects/Audio/chorus.speffect` - params: Rate, Depth, Voices, Mix
- `audio-flanger` (Flanger) `Effects/Audio/flanger.speffect` - params: Rate, Depth, Delay, Feedback, Mix
- `audio-phaser` (Phaser) `Effects/Audio/phaser.speffect` - params: Rate, Depth, Stages, Feedback, Center Frequency, Mix
- `audio-tremolo` (Tremolo) `Effects/Audio/tremolo.speffect` - params: Rate, Depth, Shape, Mode
### Motion
- `camerashake` (Camera Shake) `Effects/Motion/camerashake.speffect` - shader `camerashake.hlsl` [sparky:pad] - params: Amount, Frequency, Rotation, Motion blur, Seed, Zoom to hide edges
- `handheld` (Handheld) `Effects/Motion/handheld.speffect` - shader `handheld.hlsl` [sparky:pad] - params: Amount, Speed, Rotation, Tremor, Breathing, Motion blur, Seed, Zoom to hide edges
- `impactshake` (Impact Shake) `Effects/Motion/impactshake.speffect` - shader `impactshake.hlsl` [sparky:pad] - params: Intensity, Interval, Decay, Frequency, Rotation, Zoom punch, Motion blur, Seed, Zoom to hide edges
- `physics` (Physics) `Effects/Motion/physics.speffect` - params: Gravity, Bounce, Friction, Air drag, Floor, Floor level, Start velocity X, Start velocity Y, Start velocity Z, Start spin X, Start spin Y, Start spin Z, Start delay
- `sway` (Sway) `Effects/Motion/sway.speffect` - shader `sway.hlsl` [sparky:pad] - params: Roll, Drift, Bob, Speed, Zoom to hide edges
- `vibrate` (Vibrate) `Effects/Motion/vibrate.speffect` - shader `vibrate.hlsl` [sparky:pad] - params: Amount, Frequency, Direction, Motion blur, Seed, Zoom to hide edges
### Particles
- `dissolvefront` (Dissolve Front) `Effects/Particles/dissolvefront.speffect` - shader `dissolvefront.hlsl` [sparky:frame] - params: Edge, Progress, Mode, Direction, Roughness, Scale, Seed, Softness, Invert, Edge Glow
### Space
- `audio-echo` (Echo) `Effects/Audio/echo.speffect` - params: Time, Feedback, Mix, Mode
- `audio-pan` (Pan & Width) `Effects/Audio/pan.speffect` - params: Pan, Width
- `audio-reverb` (Reverb) `Effects/Audio/reverb.speffect` - params: Room Size, Damping, Width, Mix
- `audio-spatial` (Speaker Acoustics) `Effects/Audio/spatial.speffect` - params: Directional, Gain, Reflections and reverb, Wall absorption, Quality, Keep in sync with the picture
### Stylize
- `cartoon` (Cartoon) `Effects/Stylize/cartoon.speffect` - shader `cartoon.hlsl` [sparky:object] - params: Color Levels, Shade Softness, Flatten Detail, Saturation, Line Color, Line Width, Line Detail, Outline Shape, Darkest Shade, Keep Detail
- `crt` (CRT Monitor) `Effects/Stylize/crt.speffect` - shader `crt.hlsl` - params: Curvature, Scanlines, Mask, Flicker
- `dropshadow` (Drop Shadow) `Effects/Stylize/dropshadow.speffect` - shader `dropshadow.hlsl` [sparky:pad] - params: Color, Direction, Distance, Softness, Shadow Only
- `edgedetect` (Edge Detect) `Effects/Stylize/edgedetect.speffect` - shader `edgedetect.hlsl` - params: Strength, Thickness, Show picture, Invert
- `emboss` (Emboss) `Effects/Stylize/emboss.speffect` - shader `emboss.hlsl` - params: Strength, Angle, Keep colour
- `filmgrain` (Film Grain) `Effects/Stylize/filmgrain.speffect` - shader `filmgrain.hlsl` - params: Amount, Size
- `filmlook` (Film Look) `Effects/Stylize/filmlook.speffect` - shader `filmlook.hlsl` - params: Look, Look Amount, Grain, Grain Size, Dust, Weave, Frame Rate
- `glow` (Glow) `Effects/Stylize/glow.speffect` - shader `glow.hlsl` [sparky:pad sparky:reach] - params: Threshold, Radius, Intensity
- `halftone` (Halftone) `Effects/Stylize/halftone.speffect` - shader `halftone.hlsl` - params: Dot size, Angle, Softness, Colour dots
- `inkbleed` (Ink Bleed) `Effects/Stylize/inkbleed.speffect` - shader `inkbleed.hlsl` [sparky:frame] - params: Amount, Scale, Warp, Speed, Softness, Ink
- `lensdirt` (Lens Dirt) `Effects/Stylize/lensdirt.speffect` - shader `lensdirt.hlsl` - params: Amount, Threshold, Spread, Dirt, Scale, Tint
- `lightleak` (Light Leak) `Effects/Stylize/lightleak.speffect` - shader `lightleak.hlsl` - params: Amount, Speed, Drift, Zoom, Tint, Plate
- `longshadow` (Long Shadow) `Effects/Stylize/longshadow.speffect` - shader `longshadow.hlsl` [sparky:pad] - params: Color, Direction, Length, Fade
- `outline` (Outline) `Effects/Stylize/outline.speffect` - shader `outline.hlsl` [sparky:pad] - params: Color, Width, Position
- `paper` (Paper) `Effects/Stylize/paper.speffect` - shader `paper.hlsl` - params: Seed, Boil (fps), Blend Mode
- `sharpen` (Sharpen) `Effects/Stylize/sharpen.speffect` - shader `sharpen.hlsl` - params: Amount, Radius
- `vignette` (Vignette) `Effects/Stylize/vignette.speffect` - shader `vignette.hlsl` [sparky:frame] - params: Amount, Softness
### Time
- `echo` (Echo) `Effects/Time/echo.speffect` - shader `echo.hlsl` [sparky:time] - params: Tint, Echoes, Spacing, Decay, Tint Amount, Mix
- `motionsmear` (Motion Smear) `Effects/Time/motionsmear.speffect` - shader `motionsmear.hlsl` [sparky:time] - params: Length, Sensitivity, Strength
- `slitscan` (Slit Scan) `Effects/Time/slitscan.speffect` - shader `slitscan.hlsl` [sparky:time] - params: Direction, Depth, Curve, Smooth
- `timedisplace` (Time Displace) `Effects/Time/timedisplace.speffect` - shader `timedisplace.hlsl` [sparky:time] - params: Amount, Scale, Speed, Soften, Mix
### Tone
- `audio-equalizer` (Equalizer) `Effects/Audio/equalizer.speffect` - params: Low, Low Freq, Mid, Mid Freq, Mid Width (Q), High, High Freq
- `audio-filter` (Filter) `Effects/Audio/filter.speffect` - params: Type, Frequency, Resonance (Q), Slope
### Transform
- `crop` (Crop) `Effects/Transform/crop.speffect` - shader `crop.hlsl` [sparky:cuts sparky:frame] - params: Left, Top, Right, Bottom, Feather, Zoom
- `roundcorners` (Round Corners) `Effects/Transform/roundcorners.speffect` - shader `roundcorners.hlsl` [sparky:cuts sparky:frame] - params: Border color, Radius, Feather, Border

## Transitions (`.sptrans` + `.hlsl`) - 31 files

### 3D
- `cube3d` (3D Cube) `Transitions/Scene/cube.sptrans` - params: Direction, Pull Back, Sheen, FOV
- `flythrough3d` (3D Fly-Through) `Transitions/Scene/flythrough.sptrans` - params: Depth, Bank, Side Offset, FOV
- `fold3d` (3D Fold) `Transitions/Scene/fold.sptrans` - params: Panels, Direction, Sheen
- `pagecurl3d` (3D Page Curl) `Transitions/Scene/pagecurl.sptrans` - params: Radius, Angle, Sheen
- `shatter3d` (3D Shatter) `Transitions/Scene/shatter.sptrans` - params: Pieces, Blast, Gravity, Thickness, Spin
### Audio
- `audio-constantgain` (Constant Gain) `Transitions/Audio/constantgain.sptrans` - params: Curve
- `audio-crossfade` (Crossfade) `Transitions/Audio/crossfade.sptrans` - params: Curve
- `audio-dip` (Dip to Silence) `Transitions/Audio/diptosilence.sptrans` - params: Curve, Hold
- `audio-exponential` (Exponential Fade) `Transitions/Audio/exponential.sptrans` - params: Curve
### Basic
- `crossdissolve` (Cross Dissolve) `Transitions/Basic/crossdissolve.sptrans` - shader `crossdissolve.hlsl`
- `slide` (Slide) `Transitions/Basic/slide.sptrans` - shader `slide.hlsl`
- `zoom` (Zoom) `Transitions/Basic/zoom.sptrans` - shader `zoom.hlsl`
### Dissolve
- `diptoblack` (Dip to Black) `Transitions/Dissolve/diptoblack.sptrans` - shader `diptoblack.hlsl` - params: Hold
- `diptowhite` (Dip to White) `Transitions/Dissolve/diptowhite.sptrans` - shader `diptowhite.hlsl` - params: Hold
- `organicdissolve` (Organic Dissolve) `Transitions/Dissolve/organicdissolve.sptrans` - shader `organicdissolve.hlsl` - params: Scale, Edge Width, Glow, Detail
- `pixeldissolve` (Pixel Dissolve) `Transitions/Dissolve/pixeldissolve.sptrans` - shader `pixeldissolve.hlsl` - params: Blocks, Softness
### Distort
- `glitch` (Glitch) `Transitions/glitch.sptrans` - shader `glitch.hlsl` - params: Intensity, Slices, RGB split, Block size
- `glitch` (Glitch) `Transitions/Distort/glitch.sptrans` - shader `glitch.hlsl` - params: Intensity, Slices, RGB split, Block size
- `pixelate` (Pixelate) `Transitions/Distort/pixelate.sptrans` - shader `pixelate.hlsl` - params: Blocks
### Motion
- `spin` (Spin) `Transitions/Motion/spin.sptrans` - shader `spin.hlsl` - params: Rotation, Start scale
- `whippan` (Whip Pan) `Transitions/Motion/whippan.sptrans` - shader `whippan.hlsl` - params: Blur, Direction
### Pair
- `filmburn` (Film Burn) `Transitions/Pair/filmburn.sptrans` - shader `filmburn.hlsl` - params: Edge, Heat, Glow, Char, Plate
- `inkmix` (Ink Mix) `Transitions/Pair/inkmix.sptrans` - shader `inkmix.hlsl` - params: Scale, Warp, Softness, Bleed, Boil
- `leakflash` (Leak Flash) `Transitions/Pair/leakflash.sptrans` - shader `leakflash.hlsl` - params: Intensity, Whiteout, Slide, Plate
- `lightburn` (Light Burn) `Transitions/Pair/lightburn.sptrans` - shader `lightburn.hlsl` - params: Burn, Warmth, Bloom
- `lumamatte` (Luma Matte) `Transitions/Pair/lumamatte.sptrans` - shader `lumamatte.hlsl` - params: Direction, Matte, Softness, Glow
- `refract` (Refract) `Transitions/Pair/refract.sptrans` - shader `refract.hlsl` - params: Strength, Dispersion, Shine
### Wipe
- `barndoors` (Barn Doors) `Transitions/Wipe/barndoors.sptrans` - shader `barndoors.hlsl` - params: Softness, Vertical, Close in
- `iris` (Iris) `Transitions/Wipe/iris.sptrans` - shader `iris.hlsl` - params: Softness, Centre X, Centre Y, Close in
- `radialwipe` (Radial Wipe) `Transitions/Wipe/radialwipe.sptrans` - shader `radialwipe.hlsl` - params: Softness, Start angle, Counter-clockwise
- `wipe` (Wipe) `Transitions/Wipe/wipe.sptrans` - shader `wipe.hlsl` - params: Angle, Softness

## Particle presets (`.spparticle`) - 28 files

### Ambient
- `dust` (Dust) `Particles/Ambient/dust.spparticle` - extends `smoke`; section `dust` - params: 34 settings
- `fireflies` (Fireflies) `Particles/Ambient/fireflies.spparticle` - extends `dust`; section `fireflies` - params: 32 settings
### Base
- `base` (Base) `Particles/Base/base.spparticle` - section `general` - params: 34 settings
### Bursts
- `explosion` (Explosion) `Particles/Burst/explosion.spparticle` - extends `smoke`; section `explosion` - params: 32 settings
- `fireworks` (Fireworks) `Particles/Burst/fireworks.spparticle` - extends `sparks`; section `fireworks` - params: 32 settings
- `ring-blast` (Ring Blast) `Particles/Burst/ring-blast.spparticle` - extends `smoke`; section `blast` - params: 32 settings
- `shockwave` (Shockwave Ring) `Particles/Burst/shockwave.spparticle` - extends `smoke`; section `blast` - params: 27 settings
- `sphere-burst` (Sphere Burst) `Particles/Burst/sphere-burst.spparticle` - extends `smoke`; section `blast` - params: 32 settings
### Fire & Light
- `electric-sparks` (Electric Sparks) `Particles/Fire/electric.spparticle` - extends `sparks`; section `sparks` - params: 31 settings
- `embers` (Embers) `Particles/Fire/embers.spparticle` - extends `smoke`; section `embers` - params: 32 settings
- `fire` (Fire) `Particles/Fire/fire.spparticle` - extends `smoke`; section `fire` - params: 33 settings
- `magic` (Magic) `Particles/Fire/magic.spparticle` - extends `smoke`; section `magic` - params: 31 settings
- `sparks` (Sparks) `Particles/Fire/sparks.spparticle` - extends `smoke`; section `sparks` - params: 32 settings
- `streak-sparks` (Streak Sparks) `Particles/Fire/streak-sparks.spparticle` - extends `sparks`; section `sparks` - params: 8 settings
- `torch` (Torch Cone) `Particles/Fire/torch.spparticle` - extends `fire` - params: 10 settings
### Picture
- `dust-snap` (Dust Snap) `Particles/Picture/dust-snap.spparticle` - extends `smoke` - params: 44 settings
- `ember-burn` (Ember Burn) `Particles/Picture/ember-burn.spparticle` - extends `smoke` - params: 44 settings
- `spark-assemble` (Spark Assemble) `Particles/Picture/spark-assemble.spparticle` - extends `smoke` - params: 44 settings
### Sky & Weather
- `cloud` (Cloud) `Particles/Sky/cloud.spparticle` - extends `smoke`; section `clouds` - params: 34 settings
- `cumulus` (Cumulus) `Particles/Sky/cumulus.spparticle` - extends `cloud` - params: 19 settings
- `fog` (Fog) `Particles/Sky/fog.spparticle` - extends `smoke`; section `fog` - params: 34 settings
- `rain` (Rain) `Particles/Sky/rain.spparticle` - extends `smoke`; section `rain` - params: 34 settings
- `snow` (Snow) `Particles/Sky/snow.spparticle` - extends `smoke`; section `snow` - params: 34 settings
- `storm-clouds` (Storm Clouds) `Particles/Sky/storm-clouds.spparticle` - extends `cloud`; section `storm` - params: 17 settings
### Smoke & Steam
- `dark-smoke` (Dark Smoke) `Particles/Smoke/dark-smoke.spparticle` - extends `smoke` - params: 10 settings
- `gas` (Gas) `Particles/Smoke/gas.spparticle` - extends `smoke`; section `gas` - params: 31 settings
- `smoke` (Smoke) `Particles/Smoke/smoke.spparticle` - section `smoke` - params: 34 settings
- `steam` (Steam) `Particles/Smoke/steam.spparticle` - extends `smoke`; section `steam` - params: 30 settings
