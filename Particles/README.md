# Particle presets

Every particle preset is one `*.spparticle` file in this folder (any sub folder depth) or in
`%AppData%\SparkyEdit\Particles`. Add a file, press **Reload presets** in the Particles tab, get a button. No code to touch.

```json
{
  "id": "fire",                    // unique; presets are found by id, then by name
  "name": "Fire",
  "description": "Shown as the button's tooltip.",
  "category": "Fire & Light",      // buttons are grouped by this
  "order": 20,                     // optional: sorting (a category sits where its lowest order is)
  "extends": "smoke",              // optional: start from another preset (id or name)
  "section": "fire",               // optional: the family of friendly sliders a clip gets in its own section (see "Template sections")
  "settings": {                    // any member of ParticleSettings, names not case sensitive
    "shape": "Disc",               // Point | Line | Circle (= Disc) | Box | Ring | Sphere | Cone
    "fill": "Inside",              // Inside | Surface (Circle, Box, Sphere, Cone)
    "launch": "Fixed",             // Fixed | Outward | Inward
    "rate": 120,
    "colorStart": "#FFD35A",       // "#RRGGBB" (or a number)
    "additive": true
  }
}
```

A setting that is left out is the default, or the one of the preset it `extends`. Unknown names are logged and ignored.
Units: sizes and positions in frame heights (1 = the height of the picture), speeds in frame heights per second.
`emitDepth` is the depth of a Box emitter when the clip is switched to 3D; a 3D Disc lies flat in the ground plane.

## Emitter shapes: shape, fill and launch are three separate choices

Where particles are born, which part of the shape they are born in, and which way they leave. Each shape shows only the controls that mean something for it in the Effect Controls.

| Shape | Controls | Notes |
|---|---|---|
| Point | none | Every particle is born in one point. |
| Line | Width | A horizontal line. |
| Circle (`Disc`) | Width (= diameter) | Lies in the picture in 2D and flat on the ground in 3D. With `fill: Surface` only its rim. |
| Ring | Width | The same as a Circle with `fill: Surface` (kept so old files play the same). |
| Box | Width, Height, Depth | `Keep Inside Box` and `Density` apply here (Density works with or without Keep Inside Box). |
| Sphere | Width (= diameter) | A ball, seen from the front in 2D. With `fill: Surface` only its skin. |
| Cone | Width (near end), Cone Far Width, Height (= length) | A frustum along `direction`: far width 0 is a point, equal widths a cylinder, a larger far width a fan. |

- **Fill** (`"fill"`, *Born In*): `Inside` is the whole shape (evenly: the same number of particles per volume), `Surface` only its outline / skin. A Ring is always `Surface`; a Point and a Line have no inside; a Box that keeps its particles inside is always `Inside`.
- **Launch** (`"launch"`, *Particles Leave*): `Fixed` is the old behaviour, every particle leaves along `direction` (give or take `spread`). `Outward` sends each one away from the shape (a Ring becomes a shockwave, a Sphere an explosion; on a Cone it follows the lines from a virtual tip, so a cone that opens fans out). `Inward` is the opposite.
  With Outward / Inward, `spread` is the deviation around that axis (360 = anywhere). A Point and a Line have no "away" and always use `direction`.
- In the viewers the Sphere and the Circle are sized by one radius handle; the Cone has three squares: its near width, its far width (Shift pulls it to a point) and its length. The arrow of a Cone sits past its far end.
- 2D and 3D share one sampler (`EmitterShapes.cs`), so a shape cannot look different in the two. The GPU emitter only knows Point, Line, Circle and Box filled and launched along `direction`; everything else is simulated by the host (`NeedsHostSimulation`), in 2D and 3D alike.
- Examples: `Ring Blast` (Circle + Surface + Outward), `Sphere Burst`, `Torch Cone`.

A project stores the settings themselves, so it plays the same on a machine without the file.
**Save selected clip as preset** writes the look of a clip to `%AppData%\SparkyEdit\Particles\User\`.

## A box you control (rain, snow, dust) and the scale

- **Emitter Width / Height / Depth** (with shape **Box**) are the size of the box, **Emitter X / Y** its place; in the Particle tool and in the Scene Viewer the box has handles. Depth only counts in a 3D clip.
- **Keep Inside Box** (`"confineToBox": true`): the particles never leave the box. What falls out of the bottom comes back in at the top (and the same sideways and in depth), fading near the faces, so the rain fills the box evenly and
  shows nowhere else. Off, the box is only where the particles are born and they fly on. In a 3D clip the confined emitter is drawn as real 3D particles (host simulated).
- **Density** (`"density"`; 0 = use Rate): particles alive per cubic frame height of the box. The count follows the box, so resizing it never changes how thick the rain is, it only shows more or less of it. **Max Particles** is ignored while Density is on: the limit follows the box (hard ceiling 100000). 2D and 3D use the same count (a 2D picture has no depth, so a deep box looks denser there).
- **Particle Scale** (`"scale"`, 1 = as set): makes the particles bigger / smaller and faster / slower as one: size, speed, rise, wind and swirl strength all follow it, a streak is exactly that many times longer.
  The box is NOT scaled by it: size the box with Emitter Width / Height / Depth. `scale` 2 = chunky heavy rain, 0.5 = fine drizzle.
- The Rain preset is a 2 x 1.2 x 2 box (a bit larger than the 16:9 picture, 1.78 x 1) with thin streaks. Shrink the box to rain on a window or a doorway, grow it for a whole street.

## Resizing keeps the thickness (Keep Thickness When Resized)

A preset's `rate` is the rate of the emitter *as the preset draws it*. When the emitter is made bigger or smaller afterwards (the handles in the viewers, Emitter Width / Height ...), the rate follows the **amount of emitter**:
the length of a Line, the area of a Circle or a Sphere (seen from the front), the length of the rim of an outline, the side view of a Cone, the volume of a Box. A fire made twice as wide has four times the particles instead of
a quarter of the thickness. `Max Particles` and `Burst Particles` follow too. The switch is **Keep Thickness When Resized** (`"rateFollowsEmitter"`, on by default); a Point has no size and a Box with `density` already does the same.
The library stores the reference itself (`rateReference`, `rateReferenceKind`) when it reads a file; leave them out of `.spparticle` files. If the shape (or Born In) is changed, the two kinds cannot be compared, and the rate is left as set.

To make the *flames* bigger (not only the place they are born in) use **Flame Size** in the Fire Controls (or Particle Scale).

## Template sections: a friendly section of sliders per kind of template

The Effect Controls of a particle clip have, right below Opacity, a short section of its own for the kind of template the clip was made from: **Fire Controls**, **Cloud Controls**, **Rain Controls** ... It holds only sliders that mean
something for that template, named the way you would name them for it. The long list of detailed settings stays in the **Particles** section above it.

The sliders are multipliers (or shifts) on top of the real settings: 1 (0 for the shifts: Wind, Heat, Warmth, Colour Shift, Fluffiness, Darkness, Gravity, Gustiness) = as the template was made, so Reset on a slider brings back the template's
own look. Applying another template from the library resets them. A slider can be keyframed unless it changes how many particles there are or how long they live (Amount, Debris, Intensity and the heights are plain values).

A template names its family in the file, and a preset that `extends` another one inherits it: `"section": "clouds"`.

| `section` | Section | Templates | Sliders |
|---|---|---|---|
| `fire` | Fire Controls | Fire, Torch Cone | Flame Size, Flame Height, Intensity, Flicker, Flame Spread, Heat, Colour Shift, Wind |
| `embers` | Ember Controls | Embers | Amount, Ember Size, Rise Speed, Flutter, Wind, Heat, Glow |
| `sparks` | Spark Controls | Sparks, Streak Sparks, Electric Sparks | Amount, Spark Size, Power, Spread, Gravity, Hang Time, Streak Length, Heat, Colour Shift |
| `magic` | Magic Controls | Magic | Amount, Mote Size, Swirl, Lingering, Glow, Colour Shift, Wind |
| `smoke` | Smoke Controls | Smoke, Dark Smoke | Smoke Size, Amount, Plume Height, Thickness, Lightness, Swirl, Wind |
| `steam` | Steam Controls | Steam | Steam Size, Amount, Plume Height, Thickness, Rise Speed, Swirl, Wind |
| `gas` | Gas Controls | Gas | Cloud Size, Amount, Spread, Thickness, Swirl, Wind, Colour Shift |
| `clouds` | Cloud Controls | Cloud, Cumulus | Cloud Cover, Cloud Size, Thickness, Fluffiness, Brightness, Warmth, Time-lapse, Drift, Billowing |
| `storm` | Storm Cloud Controls | Storm Clouds | Cloud Cover, Cloud Size, Darkness, Thickness, Churn, Time-lapse, Drift |
| `fog` | Fog Controls | Fog | Fog Density, Thickness, Lightness, Drift Speed, Swirl, Wind |
| `rain` | Rain Controls | Rain | Rain Amount, Fall Speed, Drop Size, Streak Length, Wind, Gustiness, Brightness |
| `snow` | Snow Controls | Snow | Snowfall, Fall Speed, Flake Size, Flurry, Wind, Brightness |
| `dust` | Dust Controls | Dust | Amount, Mote Size, Drift Speed, Swirl, Wind, Brightness, Warmth |
| `fireflies` | Firefly Controls | Fireflies | Amount, Glow Size, Wander, Glow, Colour Shift |
| `explosion` | Explosion Controls | Explosion | Blast Size, Power, Debris Amount, Fire Lingering, Heat, Colour Shift |
| `fireworks` | Firework Controls | Fireworks | Power, Sparks per Burst, Streak Length, Hang Time, Gravity, Colour Shift |
| `blast` | Blast Controls | Ring Blast, Shockwave Ring, Sphere Burst | Blast Size, Power, Particle Count, Lingering, Brightness, Colour Shift |
| `general` | Particle Controls | Base, and any template that names no section | Size, Amount, Speed, Wind, Swirl, Brightness, Colour Shift |

A clip remembers its template, so a template whose file is gone shows the general section. **Save selected clip as preset** keeps the section of the template the clip came from.

To give a family one more slider, add a line to its list in `ParticleTemplateSections.All`. To make a new family (say `lava`), add an entry to that list and name it in the template files with `"section": "lava"`: the section appears by itself.
Section ids and slider keys are part of the project file format: never rename, only add. The old quick sliders (and the `"controls"` list of a template file) are gone; old projects keep their look and a `"controls"` entry is ignored.

## Particles are not assets

A particle template put on the timeline makes an emitter that belongs to its clips, so it no longer appears as a white tile in the Assets tab (every click used to add one: Smoke, Smoke 2, Fire ...). Emitters nothing plays any
more are left out when the project is saved, and the tiles of older projects disappear from the panel.

## The Library view

The Particles tab opens on **Library**: one card per preset, a tab per `category` (plus All). Each card is a thumbnail of the preset itself, drawn by the same particle renderer as the timeline, resting at second 2.
Move the pointer across a card to scrub the first 5 seconds of the emitter (far left = 0 s, far right = 5 s). Click picks a card, double click or **Add to timeline** puts it on the timeline at the playhead,
**Give selected clips this look** restyles the selected particle clips. A new `.spparticle` file gets its card (and its category tab) after **Reload presets** in the Quick add view: no code to touch.

## Textures, sprite sheets, bursts (beyond the round puff)

- **Set texture...** (Particles tab, with a particle clip selected) draws the particles with a picture (PNG, JPG, BMP, GIF) instead of the round puff. The picture's alpha is the particle's shape; its colour is multiplied with the particle's colour, so use white for the picture's own colours and a colour to tint.
  A preset file can name one too: `"texture": "smoke_4x4.png"` (relative to the preset file, or a full path).
- A name ending in `_COLSxROWS` (e.g. `explosion_8x8.png`) is read as a **sprite sheet**; the Effect Controls > Particles has Sheet Columns / Rows, Pictures Used and Sheet Playback: *Over Lifetime* (a flipbook), *Loop*, *Random Picture* (confetti, leaves), *First Picture Only*.
- **Stretch** turns fast particles into streaks (draw a streak horizontally, head on the right); **Face Motion** points a sprite where it flies; **Start Rotation**, **Size Curve** (Linear, Ease In, Ease Out, Pop) and a **Middle Color** (fire: yellow > orange > dark red) add more control.
- **Bursts**: *Burst Particles* are born together at *Burst Time*, repeated *Number of Bursts* times every *Burst Every* seconds. Turn off *Emit Continuously* for bursts only. Times count on the emitter's clock, which starts *Already Running* seconds before the clip (use 0 for a burst at the clip's start).
- Emitter shape **Ring** (see "Emitter shapes" above for the Sphere and the Cone).
- In a 3D clip every look above is made of real 3D particles (depth tested, streaks follow the motion, a Ring lies flat in the ground plane). The one exception is a texture (a sprite or sprite sheet): that is still shown as a flat picture placed in the 3D scene.

## Look of the puffs

Puffs that cover what is behind them (not `additive`) and have `wispiness` above about 0.1 are lit like little spheres from the upper left, with a cooler shadow side; `wispiness` also gives them a bumpy rim.
Set the colours for the lit side: the shadow is added by the renderer. 
