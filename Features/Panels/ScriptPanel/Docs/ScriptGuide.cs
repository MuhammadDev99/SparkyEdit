namespace SparkyEdit.ScriptPanel;

/// <summary>The AI guide (same text as ScriptGuide.md): sent to the model with every request. Keep the two in step.</summary>
public static class ScriptGuide
{
    public const string Text = """""
# SparkyEdit scripting guide (for the AI)

You edit a video project by writing ONE C# script. The script runs inside SparkyEdit against the project that is open right now.
Reply with ONLY the script in one ```csharp code block. No explanation outside the block; use `//` comments inside it.

## Ground rules

- Language: C# script. Top-level statements only (no `class Program`, no `Main`). `System`, `System.Linq`, `System.Collections.Generic` are already imported.
- Everything goes through the global object **`Sparky`**. There is also `Log(object)`, which prints a line to the output panel.
- **Times are SECONDS** (double, from the start of the timeline). Never use frames.
- **Tracks are 0-based integers.** 0 = T1 (the bottom track), higher = drawn on top. A video that has audio puts its audio on the track directly below it, so put such videos on track 1 or higher.
- **Units:** opacity and scale are percent (100 = normal). Rotation is degrees. Volume is dB (0 = normal, -60 = silent). Position is scene units (0,0 = centre).
- **Colours are strings:** `"#RRGGBB"` or `"#RRGGBBAA"`.
- The whole run is ONE undo step. If the script throws, everything it did is rolled back, so an error is safe: fix it and try again.
- Not allowed: files, processes, network, reflection, anything outside `Sparky`. `Sparky.Assets.Import(path)` is how files get in.
- Handles (`ClipHandle`, `AssetHandle`, ...) hold the values they had when you got them. After you move or trim a clip, re-read it with `Sparky.Timeline.Clip(id)` if you need its new values. Methods that change a clip return the same handle, so calls can be chained.
- Do not guess names. If you do not know a name (effect, parameter, transition, text preset, font), call `Log(Sparky.Catalog())` first, or use the catalog that came with the request.

## Look before you edit

```csharp
Log(Sparky.Describe());   // tracks, clips (id, track, start-end, effects), markers, assets, transitions
Log(Sparky.Catalog());    // every effect + parameter, transition, text preset, 3D shape, font
```

## Reading

| What | How |
|---|---|
| Timeline | `Sparky.Timeline.Width`, `.Height`, `.FrameRate`, `.Duration` (s), `.Playhead`, `.TrackCount`, `.Name` |
| All / selected clips | `Sparky.Timeline.Clips`, `Sparky.Timeline.Selected` |
| One clip by id | `Sparky.Timeline.Clip(id)` (null if gone) |
| By track / time | `ClipsOnTrack(track)`, `ClipsAt(seconds)` |
| Clip info | `Id, Track, Type, Name, Start, End, Duration, SourceStart, Speed, Reversed, Enabled, Text, Effects, Linked` |
| Clip `Type` | a string, exactly one of: `"Video"`, `"Audio"`, `"Image"`, `"Text"`, `"ThreeD"` (shapes, lights, camera, models), `"Adjustment"`, `"Sequence"`, `"Vector"`, `"Particles"` |
| Assets | `Sparky.Assets.All`, `.OfType("Video")`, `.Find("name")` (null if none, throws if ambiguous), `.Get(id)` |
| Asset info | `Id, Name, Type, Path, Duration, Width, Height, HasAudio` (`Type` is `"Video"`, `"Audio"`, `"Image"`, `"Text"`, `"Sequence"`, `"Shape"`, `"Model"`, `"Adjustment Layer"` or `"Other"`) |
| More clip info | `AssetId`, `LinkId`, `StartFrame`, `EndFrame`, `DurationFrames` (frame numbers: only for converting, plan in seconds) |
| Tracks | `Sparky.Tracks.Count`, `.IsEnabled(track)`, `.IsLocked(track)` |
| Shared transforms | `Sparky.SharedTransforms.All`, `.Find("name")`, `.Create("name")`; a group has `Id, Name, Members` |
| Frames <-> seconds | `Sparky.Timeline.ToFrames(seconds)`, `Sparky.Timeline.ToSeconds(frames)` |
| Markers / transitions | `Sparky.Markers.All` (each has `Id, Time, Name, Color`), `Sparky.Transitions.All`, `Sparky.Transitions.Of(clip)` |

## Getting media in and adding clips

```csharp
var video = Sparky.Assets.Import(@"D:\clips\intro.mp4");   // waits until ready; the same file twice returns the existing asset
var music = Sparky.Assets.Find("theme");                    // already in the project

var clip  = Sparky.Timeline.AddClip(video, track: 1, start: 0);                         // whole media
var part  = Sparky.Timeline.AddClip(video, 1, start: 10, duration: 4, sourceStart: 30); // play 4 s starting at 30 s of the file
var sound = Sparky.Timeline.AddClip(music, track: 0, start: 0);
```

- `Sparky.Assets.Import(path1, path2, ...)` imports several files at once and returns a list. `Sparky.Assets.Remove(asset)` removes an asset from the project.
- `AddClip` returns the main clip. A video's audio is a separate linked clip: `clip.Linked`.
- New clips overwrite whatever they land on. Check `Sparky.Timeline.ClipsOnTrack(t)` first when that matters.
- Images and 3D shapes default to 5 s; pass `duration` to change that.

### Text and 3D shapes

```csharp
var title = Sparky.Timeline.AddText("Hello world", start: 1, duration: 3,
    size: 120, color: "#ffffff", bold: true, align: "Center", outlineWidth: 4, outlineColor: "#000000", shadow: true);
title.SetPosition(0, -30);       // text starts in the middle of the picture
title.SetText("Hello again");

Sparky.Timeline.AddShape("Cube", start: 0, duration: 5);   // "Cube" "Sphere" "Sun" "Light" "Camera" "Sky"

// A Sky clip = sky + weather for as long as it lasts: procedural sky behind everything, fog / rain / snow over the 3D scene, and it lights the scene (a Sun clip overrides its light).
var sky = Sparky.Timeline.AddShape("Sky", start: 0, duration: 10);
var fx = sky.Effect("sky");                  // Time of Day (hours), Latitude, Haze, Stars, Moon, Cloud Coverage / Density / Speed, Fog Density, Rain, Snow, Wind, Lightning, Light the Scene ... (names: Sparky.Catalog())
fx.Set("cloudCoverage", 60);
fx.Key("timeOfDay", 0, 6).Key("timeOfDay", 10, 20);   // a day passing: sunrise to dusk over the 10 s

// Particles: any preset id or name from the PARTICLE PRESETS line of Sparky.Catalog() (smoke, fire, sparks ...)
var sparks = Sparky.Timeline.AddParticle("sparks", start: 2, duration: 4);   // a Particles clip, on top
sparks.Effect("particles").Set("rate", 120);                                   // then tune it (names: creator guide)

// Adjustment layer: effects on it apply to everything on LOWER tracks (and the 3D scene)
var grade = Sparky.Timeline.AddAdjustment(start: 0, duration: 10);             // on top by default
grade.AddEffect("blur");

// Nest clips into one sequence clip (move / scale / fade / add effects to them as one), and open it again
var group = Sparky.Timeline.Nest(new[] { clipA, clipB });
var parts = Sparky.Timeline.UnNest(group);                                      // re-read Sparky.Timeline.Clips after both

// Part of a text in its own look (characters [start, end)); only what you pass changes
title.StyleText(0, 5, color: "#ffcc00", bold: true, size: 140);
title.ClearTextStyle();
```

Masks (where a SHADER effect shows): every shader effect has mask parameters, set like any other: `fx.Set("mask.mode", "Ellipse")` (Off, Rectangle, Ellipse, Custom), `mask.center` / `mask.size` (picture units 0..1, centre 0.5, 0.5), `mask.rotation`, `mask.feather` / `mask.expand` / `mask.opacity` (%), `mask.invert`, `mask.round` (rectangle corner %). A Custom mask has `mask.count` (3..32) and `mask.p1` .. `mask.p32` (x, y in 0..1), `mask.smooth`. Mode, count and smooth are not animatable; the rest can be keyframed. Built-in effects (transform, opacity ...) have no mask. Not tested by running: check the result with a picture.

`track: -1` (the default for text and shapes) means "on top of everything".

### Posing and animating 3D characters

A rigged glTF/GLB 3D model clip has a built-in `pose` effect (`clip.Pose()`, same as `clip.Effect("pose")`) with one `(x, y, z)` rotation in degrees per bone (up to 128 bones). Rotations apply in each bone's own rest axes. Address bones by bone name (`clip.Bones` lists them in index order) or `"b0"`, `"b1"`, ...

```csharp
var hero = Sparky.Timeline.Clips.First(c => c.Type == "ThreeD" && c.Bones.Count > 0);
Log(string.Join(", ", hero.Bones)); // inspect bone names (or call get_skeleton in MCP)

var pose = hero.Pose();             // same as hero.Effect("pose")
pose.Animate("LeftArm", 0, new[] { 0.0, 0, 0 }, 0.6, new[] { 0.0, 0, -65 }, "inOutSine");
pose.Key("Head", 0.0, 0, 0, 0).Key("Head", 0.5, -10, 20, 0).Key("Head", 1.0, 0, 0, 0);
pose.EaseAll("Head", "inOutSine");
pose.Reset("LeftArm");              // back to rest pose (no keyframes)
```

Limits:
- **Rotations only**: bones cannot be translated or posed with IK from scripts; move/turn the whole character with `clip.Effect("transform")`.
- **Euler interpolation**: bone rotations interpolate as X/Y/Z degrees, so add intermediate keys for large multi-axis swings.
- **No imported glTF animations**: embedded animation clips in `.glb`/`.gltf` files are not imported; all character motion is keyframed via `pose`.

## Changing clips

`withLinked` (default true) applies the change to the linked audio/video partner as well; pass `false` to leave it alone.

```csharp
c.MoveTo(12);                  // start at 12 s, same track
c.MoveTo(12, track: 2);        // also change track
c.Move(seconds: 2, tracks: 1); // relative
c.TrimStart(1.5);              // cut 1.5 s off the head
c.TrimEnd(1);                  // cut 1 s off the tail
c.SetLength(6);                // make it 6 s long (trims or extends the tail)
var right = c.Split(at: 4);    // cut at 4 s on the timeline; returns the RIGHT piece, c stays the left piece
c.SetSpeed(2.0);               // 2x faster (the clip gets shorter); SetSpeed(0.5, reverse: true) = slow and backwards
c.SetEnabled(false);           // hide/mute without deleting
c.Delete();                    // c.Delete(ripple: true) closes the hole
```

`ripple: true` shifts everything after the edit on that track so no gap stays.

More than one clip, or a hole left behind:

```csharp
Sparky.Timeline.Delete(clipsToRemove, ripple: false);   // delete a list of clips in one go
Sparky.Timeline.CloseGaps(1);                           // slide the clips on track 1 left so no empty space remains
```

## Effects and animation

Every clip has built-in effects (`transform`, `opacity`, `volume`, `text`, ...) and can have shader effects from the Effects panel (`blur`, ...). Get one with `clip.Effect("name")` (id or display name; case, spaces and dashes are ignored). A shader effect is added to the clip the first time you set something on it, or explicitly with `clip.AddEffect("blur")` (max 4 shader effects per clip). Audio clips take audio effects the same way (`audio-equalizer`, `audio-filter`, `audio-compressor`, `audio-pan`, `audio-echo`, `audio-reverb`, `audio-chorus`, `audio-flanger`, `audio-phaser`, `audio-tremolo`, `audio-autowah`, `audio-pitch`, `audio-robot`, `audio-bitcrusher`, `audio-distortion`; their parameters are in `Sparky.Catalog()`): they work on the whole clip, count towards the same maximum of 4, and run after `volume`. Echo and reverb tails stop where the clip ends.

Shortcuts (they return the clip):

```csharp
c.SetOpacity(50);        // percent
c.SetVolume(-6);         // dB, audio clips (and sequences)
c.SetPosition(x, y);     // or (x, y, z)
c.SetScale(120);         // uniform percent, or SetScale(xPercent, yPercent)
c.SetRotation(15);       // degrees around the view axis, or SetRotation(x, y, z)
c.FadeIn(1);             // opacity 0->100 (picture) or volume -60->0 dB (audio) over 1 s
c.FadeOut(1);            // ends at the clip's last frame
```

## Tracking a point
`clip.TrackPoint(x, y, time, pin)` follows ONE point of a video clip and pins another clip to it (Position keyframes, one undo step). x, y are pixels of the video picture (0, 0 = top left pixel), `time` is seconds from the start of the clip where the point is at x, y. It follows forward to the end of the clip (`forward: true`) and / or backward (`backward: true`) and stops when the point leaves the picture or is lost. The result says how it went (`Tracked`, `Lost`, `MinConfidence`, `WeakSpot`, `Keys`, `PictureWidth` / `PictureHeight`); pick a corner or a sharp mark, not a flat area.

```csharp
var video = Sparky.Timeline.Clips.First(c => c.Type == "Video");
var sticker = Sparky.Timeline.Clips.First(c => c.Type == "Text");
var r = video.TrackPoint(960, 540, time: 0, pin: sticker);   // the text now follows that spot
Sparky.Log(r.ToString());                                    // "Tracked 148 of 150 frames (2 lost, lowest match 0.91), 12 keys"
```

General form: `clip.Effect(name).Set(param, values...)` and `.Key(param, time, values...)`:

```csharp
c.Effect("blur").Set("radius", 4);                  // plain value
c.Effect("transform").Set("position", 10, -5, 0);   // vectors take one number per component
c.Effect("text").Set("color", "#ff8800");           // colour parameters also accept a hex string
c.Effect("blur").Set("repeatEdges", true);          // switches take bool
```

**Keyframes.** `Key(param, time, value...)`: `time` is seconds from the START OF THE CLIP (0 = first frame of the clip), not the timeline. Without an ease, values move linearly between keys, which looks robotic (see Easing below). Once a parameter has keys, `Set` writes a key at the clip start, so write every key with `Key`.

```csharp
c.Effect("transform").Key("scale", 0, 100, 100, 100).Key("scale", 2, 120, 120, 120);   // slow zoom-in over 2 s
c.Effect("transform").Key("position", 0, -50, 0, 0).Key("position", 1, 0, 0, 0);        // slide in from the left
```

Clip-level effect calls: `clip.RemoveEffect("blur")` takes a shader effect off the clip, `clip.ClearAllKeyframes()` deletes every keyframe of every effect on the clip (values stay at what they are at the clip start).

Other effect calls: `fx.Get(param, time)`, `fx.Reset(param)`, `fx.ClearKeys(param?)`, `fx.Enable(false)`, `fx.Remove()` (shader effects only), `fx.Parameters` (list of keys). Values are clamped to the parameter's range; a wrong number of components throws an error that says how many are needed.

Use the parameter `key` from the catalog (`"scale"`, `"position"`, `"opacity"`). Display names and other capitalisation also work.

## Easing (always use it: linear motion looks robotic)

Unless the motion is meant to be mechanical, every move needs an ease. Times are seconds from the START OF THE CLIP.

```csharp
var tr = title.Effect("transform");
tr.Animate("scale", 0, new[] {0.0, 0, 100}, 0.6, new[] {100.0, 100, 100}, "outBack");  // pops in with a small overshoot
tr.Animate("position", 0, new[] {-50.0, 0, 0}, 0.5, new[] {0.0, 0, 0}, "outCubic");    // slides in from the left and settles
title.Effect("opacity").Animate("opacity", 0, 0, 0.4, 100, "outQuad");                 // a single number works too

// Keys you wrote yourself: the ease belongs to the segment that STARTS at that key
c.Effect("blur").Key("radius", 0, 0).Key("radius", 1, 20).Ease("radius", 0, "inOutSine");
c.Effect("transform").EaseAll("rotation", "inOutCubic");   // the same ease on every segment of the parameter
```

- `Animate(param, t0, from, t1, to, ease)` writes both keys and the ease in one call (keys already between t0 and t1 are replaced). `from` / `to` are one number, or arrays with one number per component (same length).
- Names: `linear`, and `in` / `out` / `inOut` followed by `Sine Quad Cubic Quart Quint Expo Circ` (for example `outCubic`, `inOutExpo`): only the pace changes, no extra keys. Overshooting ones: `inBack outBack inOutBack inElastic outElastic inOutElastic inBounce outBounce inOutBounce`: only with `Animate`, which writes a key every few frames. `outBack:2.5` is a stronger overshoot (default 1.7).
- Choosing: entrances `outCubic`, `outExpo` or `outBack`; exits `inCubic` or `inBack`; moving between two resting places `inOutCubic`; a punch or slam `outBack` or `outExpo`. Interface-style moves take 0.3 to 0.6 s. Stagger related items by 0.05 to 0.15 s.
- Overshoot values are clamped to the parameter's range (opacity cannot go past 100): overshoot scale, position and rotation, not opacity.
- Switches and choices (bold, font, align) jump at their keys: there is nothing to ease.

## Motion moves: `Sparky.Motion` (use these before writing keyframes yourself)

Ready-made moves. Each one writes the keys, the eases and the overshoot, starts from the value the clip has at that moment and comes back to it (the entrances end at the clip's normal size / place), so you only choose WHAT happens and WHEN.

**Times are TIMELINE seconds** (the same as `clip.Start` and the beat times from `Sparky.Audio.Beats()`), NOT seconds from the clip start like `Key` / `Animate`. A move must fit inside its clip: `PunchIn(clip, at: 9.8, duration: 0.3)` on a clip that ends at 10 s throws and says so. Picture clips only (video, image, text, 3D, vector, sequence), not audio.

| Move | What it does | Typical numbers |
|---|---|---|
| `PunchIn(clip, at, amount = 1.15, duration = 0.25, settle = true)` | quick zoom hit, eases back (`settle: false` = stays zoomed) | amount 1.08 subtle, 1.15 clear, 1.4 aggressive |
| `PopIn(clip, at = clip start, duration = 0.4)` | scale 0 to full with a small overshoot, fading up | text, stickers: 0.3 to 0.5 s |
| `SlamIn(clip, at = clip start, from = 1.6, duration = 0.2)` | comes in too big and slams down | titles, drops |
| `SlideIn(clip, from = "left", at = clip start, duration = 0.5, distance = 110, ease)` | slides in from `"left"` `"right"` `"top"` `"bottom"` | 0.3 to 0.6 s, ease outCubic |
| `SlideOut(clip, to = "left", at = end - duration, duration = 0.5, distance = 110, ease)` | slides out to a side | ease inCubic |
| `WhipPan(clip, direction = "left", entering = true, at, duration = 0.3, distance = 110, blur = 40)` | very fast slide with a motion-blur smear: the cut between two shots | out on the last 0.3 s of shot A, in on the first 0.3 s of shot B (B on a higher track) |
| `FlashCut(clip, at, duration = 0.2, color = "#ffffff", peak = 1)` | a flash of colour fading out (Solid Color effect) | on the incoming clip at its start, 0.12 to 0.25 s |
| `ShakeOnBeats(clip, beats, amount = 1.5, duration = 0.2, rotate = 0, seed = 1)` | a shake that lands one frame after each time in `beats` and settles exactly where the clip was; returns how many were written | amount 1.5 clear, 4 violent; `rotate` 1 to 3 degrees |
| `SpeedRamp(clip, at, duration, speed = 0.25, steps = 6)` | cuts a video clip into pieces whose speed glides to `speed` in the middle and back (0.25 slow motion, 2.5 fast burst) | duration 1 to 3 s |
| `Stagger(clips, start, step, (clip, t) => ..., order = "forward")` | runs a move on several clips with a delay; `order` `"forward"` `"reverse"` `"center"` `"edges"` | step 0.05 to 0.12 s |
| `KineticWords(words, times, end, size = 160, color, style = "pop")` | one word at a time in the middle, each popping in on its time; `style` `"pop"` or `"slam"`; returns the text clips | `times` = beats |

`distance` is a percent of the picture: 110 puts a full-frame clip fully off screen; a small text needs less. `amount` of a shake is a percent of the picture.

```csharp
var beats = Sparky.Audio.Beats();
if (!beats.Reliable) throw new Exception("No steady beat: " + beats.Note);
var shot = Sparky.Timeline.Clips.First(c => c.Type == "Video");

// a punch on every 4th beat and a shake on every 2nd, only where they fit inside the clip
foreach (var t in beats.Every(4).Where(t => t >= shot.Start && t + 0.3 <= shot.End))
    Sparky.Motion.PunchIn(shot, t, amount: 1.12, duration: 0.3);
int shakes = Sparky.Motion.ShakeOnBeats(shot, beats.Every(2), amount: 2, rotate: 1);
Log($"{shakes} shakes");

// a title that pops in, with the words of a line one after another
var title = Sparky.Timeline.AddText("NIGHT RUN", start: 1, duration: 3, size: 140, bold: true);
Sparky.Motion.PopIn(title);                                  // at the clip's start

var words = new[] { "FEEL", "THE", "BEAT" };
var times = beats.Every(2).Where(t => t > 8).Take(words.Length).ToList();
Sparky.Motion.KineticWords(words, times, end: times.Last() + 1.5);

// three captions arriving one after another, 0.1 s apart
var captions = Sparky.Timeline.Clips.Where(c => c.Type == "Text").ToList();
Sparky.Motion.Stagger(captions, start: 12, step: 0.1, (c, t) => Sparky.Motion.SlideIn(c, "bottom", t, 0.4, distance: 40));
```

Rules:
- Moves on the SAME parameter must not overlap in time: a later move replaces the keys of an earlier one that lie inside it. `PunchIn` on beats closer together than `duration` is wrong; shorten `duration` or use every 2nd beat. (`ShakeOnBeats` cuts each hit at the next beat by itself.)
- One entrance per clip (`PopIn`, `SlamIn`, `SlideIn`, `WhipPan`); an exit (`SlideOut`, `WhipPan` with `entering: false`) at the end. Do not stack two entrances on one clip.
- Do not use `Set` on a parameter a move has keyed (`SetScale`, `SetPosition` write a key at the clip start once the parameter is animated): finish with `Set`, then add moves.
- `SpeedRamp` changes the clip's length and moves what is behind it: do it first, then place everything else, and take the clips again from `Sparky.Timeline.Clips`. It needs a Video clip and cuts it into pieces (the returned list).
- `FlashCut` and `WhipPan` add shader effects (Solid Color, Motion Blur): a clip holds at most 4.
- A move that does not fit throws an error naming the clip and the times: fix the time or the duration, send the whole script again.

## Music and beats: `Sparky.Audio`

Do not guess where the beats are. Ask:

    var beats = Sparky.Audio.Beats();                      // the whole timeline's audio
    var part  = Sparky.Audio.Beats(start: 12, end: 40);    // a part (seconds, at most 600)

`beats` is a `BeatGrid`. Times are timeline seconds.

| Member | Meaning |
|---|---|
| `Bpm`, `Period`, `Confidence` | tempo, seconds per beat, 0..1 |
| `Reliable` | true when confidence is 0.4 or more and there are at least 4 beats. **Check it before cutting to the beats.** |
| `Count`, `Times`, `Frames` | the beats in seconds / frame numbers |
| `Downbeats` | first beat of each bar (a guess, 4 beats per bar) |
| `Onsets` | strong hits that are not necessarily on the beat |
| `Sections` | big changes in loudness or density (a drop, a breakdown) |
| `Alternatives` | the half / double tempo readings |
| `Every(n, offset = 0)` | every nth beat: `Every(2)` = 1st, 3rd, 5th... |
| `Spans(every = 1, offset = 0, endTime = null)` | `BeatSpan { Index, Start, End, Duration }` between chosen beats; the last one only when `endTime` is given |
| `Nearest(t)`, `Snap(t, maxDistance)` | the closest beat, or `t` moved onto it |
| `Next(t)`, `Previous(t)`, `Between(a, b)` | neighbouring beats (NaN when there is none) |

If the tempo is half or double what you hear (87 instead of 174), pass a range: `Sparky.Audio.Beats(minBpm: 120)`.
If `Reliable` is false (`beats.Note` says why), the music has no steady pulse: cut by hand or by `Onsets`.

Example, a cut on every second beat:

```csharp
var beats = Sparky.Audio.Beats();
if (!beats.Reliable) throw new Exception("No steady beat: " + beats.Note);
var shots = new[] { "shotA", "shotB", "shotC" };
foreach (BeatSpan s in beats.Spans(every: 2, endTime: 30))
    Sparky.Timeline.AddClip(Sparky.Assets.Find(shots[s.Index % shots.Length]), track: 1, start: s.Start, duration: s.Duration);
```

Markers on the beats: `Sparky.Audio.AddBeatMarkers(beats, every: 4, label: "bar")`, or `analyze_audio` with `markers: "beats"`.

## The analyze_audio tool

Call it before editing to music. It returns the tempo, beat and bar times, strong hits, loudness over time (digits 0-9) and section changes. Raise `min_bpm` or lower `max_bpm` to choose between the half and double reading.

## Blend modes (how a clip mixes with what is under it)

Every picture clip has a Blend Mode on its Opacity effect: 2D (video, image, text, vector, sequence, particles) and 3D (shapes, models, 3D pictures). Not audio, not adjustment layers.

```csharp
glow.SetBlendMode("Screen");                        // light leaks, glows, sparks, fire: black disappears
shadowPlate.SetBlendMode("Multiply");               // shadows, textures, grain over footage: white disappears
tint.SetBlendMode("Overlay").SetOpacity(40);        // contrast and colour grade, mixed in by opacity
grain.Effect("opacity").Set("blendMode", "Soft Light");   // the same through the effect
```

- Names (case, spaces and dashes do not matter): Normal; Darken, Multiply, Color Burn, Linear Burn; Lighten, Screen, Color Dodge, Add; Overlay, Soft Light, Hard Light, Linear Light, Vivid Light, Pin Light; Difference, Exclusion, Subtract, Divide; Hue, Saturation, Color, Luminosity.
- Choosing: black background that should vanish: `Screen` or `Add`. White background that should vanish: `Multiply`. Contrast and grading: `Overlay` or `Soft Light`. Compare two shots: `Difference`. Recolour keeping the light: `Color`.
- The mode mixes the clip with everything BELOW it (lower tracks, and the 3D scene under a 2D clip), so put the blended clip on a higher track than what it should affect. Opacity still fades the effect in and out.
- A mode is a choice, not a number: it cannot be eased. To change it mid clip, split the clip and set each piece.
- The Scene Viewer shows Normal; the Camera viewer, `screenshot_frame` and the export show the real mode.

## Text effects

```csharp
Sparky.Effects.ApplyTextPreset(title, "Neon");   // a look or an animation from the Text Effects panel
Sparky.Transitions.TextIn(title, "Fade In");     // arrival animation on the head
Sparky.Transitions.TextOut(title, "Fade In");    // the same preset mirrored on the tail
```

Presets write keyframes over the clip: **set the clip's length first**, then apply presets.

## Transitions

```csharp
Sparky.Transitions.Between(a, b, "crossdissolve", seconds: 1);  // a and b: same track, compatible 2D (or both audio), TOUCHING (a.End == b.Start)
Sparky.Transitions.In(clip, "crossdissolve", 0.5);              // on the head of one clip
Sparky.Transitions.Out(clip, "crossdissolve", 0.5);             // on the tail
var t = Sparky.Transitions.In(clip, "slide", 1); t.Set("Softness", 0.3);
Sparky.Transitions.Remove(clip);
```

Particle recipes (one undo step each; the clip turns into particles that keep its colours, see the creator guide 2h):

```csharp
Sparky.Recipes.Disintegrate(clip, start: 3, seconds: 2, preset: "dust", direction: 0);   // "dust" | "embers" | "sparks"
Sparky.Recipes.Assemble(clip, start: 0, seconds: 2, preset: "sparks");                   // particles fly together, the picture appears
Sparky.Transitions.Disintegrate(a, b, seconds: 1.5, "embers");                            // A blows away, B (a LOWER track, under A's last seconds) shows through
clip.SetDepthMesh(strength: 0.3, resolution: 256, cut: true);   // 2.5D footage: a video / image (with depth from the Depth panel) in 3D on a grid pushed out by its depth
Sparky.Recipes.Parallax(clip, seconds: 4, move: "dollyIn");     // depth mesh + a keyed camera clip: "dollyIn" | "orbit" | "craneUp" (one undo step)
```

Transitions only work on 2D picture and audio clips, not 3D. For `Between`, `seconds` is the total length, half taken from each clip.

## Exporting audio

Scripts cannot choose file paths: files always go to `Sparky.Export.Folder` (Documents\SparkyEdit\Audio Exports). Each audio clip becomes its own 16-bit stereo 48 kHz WAV, numbered in timeline order.

```csharp
var clips = Sparky.Timeline.Selected.Where(c => c.Type == "Audio");   // or Sparky.Timeline.ClipsOnTrack(0)
var files = Sparky.Export.AudioClipsToWav(clips, "audio");            // audio1.wav, audio2.wav, ...
foreach (var f in files) Log(f);
```

## Markers and tracks

```csharp
Sparky.Markers.Add(12.5, "Chorus", "Red");   // time, name, colour name
Sparky.Markers.Delete(m); Sparky.Markers.Clear();
Sparky.Tracks.SetEnabled(2, false); Sparky.Tracks.SetLocked(0, true); Sparky.Tracks.Clear(3);
Sparky.Timeline.SetPlayhead(10);
```

Locked tracks cannot be edited: unlock them first if you must change them.

## Shared transforms (move several clips as one)

A shared transform is ONE movement (position, rotation, scale, pivot) that many clips share. Each clip keeps its own track, blend mode, trim and own animation; the group's movement is applied on top. Use it instead of copying the same keyframes onto every clip. A clip is in at most one group; a second group is a second `Create`.

```csharp
var g = Sparky.SharedTransforms.Create("Frame group");
g.Add(photo, label, arrow);              // throws if a clip is on a locked track or has no Transform (audio, adjustment layer)
g.Animate("position");                   // starts keyframing; the next Set at a time adds the first key
g.SetPosition(-30, 0, 0.0);              // x, y in % of the canvas, at second 0 of the TIMELINE
g.SetPosition(0, 0, 0.6);
g.SetRotation(8).SetPivot(-20, 10);      // degrees; the pivot is the point it turns and scales about
g.Remove(arrow);                         // the arrow goes back to its own movement
```

Units: Position and Pivot are % of the canvas, Rotation is degrees, Scale is % (`SetScale(x, y, t)` or `SetUniformScale(p, t)`). Times are seconds of the TIMELINE, not of a clip: a clip that starts later joins the movement already in progress. A value that is not animated is just set (its time is ignored). Read back with `GetPosition(t)`, `GetRotation(t)`, `GetScale(t)`, `GetPivot(t)`; list with `Sparky.SharedTransforms.All` or `.Find("name")`.

## Patterns

Assemble clips end to end with cross-dissolves:

```csharp
var paths = new[] { @"D:\a.mp4", @"D:\b.mp4", @"D:\c.mp4" };
double t = 0;
ClipHandle? prev = null;
foreach (var p in paths)
{
    var asset = Sparky.Assets.Import(p);
    var clip = Sparky.Timeline.AddClip(asset, track: 1, start: t, duration: Math.Min(asset.Duration, 5));
    if (prev != null) Sparky.Transitions.Between(prev, clip, "crossdissolve", 0.5);
    prev = clip;
    t = clip.End;
}
Log($"Timeline is now {Sparky.Timeline.Duration:0.0} s long");
```

Change every clip that matches:

```csharp
foreach (var c in Sparky.Timeline.Clips.Where(x => x.Type == "Video"))
    c.SetSpeed(1.5);
```

Cut a clip into 10 s pieces (Split returns the RIGHT piece, so keep cutting that one):

```csharp
var c = Sparky.Timeline.Clips.First(x => x.Type == "Video");
double end = c.End;
for (double at = c.Start + 10; at < end; at += 10)
    c = c.Split(at);
```

## Common mistakes

1. Using frames instead of seconds.
2. Measuring keyframe `time` from the timeline instead of the clip start.
3. Putting a video with audio on track 0 (its audio needs the track below).
4. `Between` on clips that do not touch, sit on different tracks or mix audio with non-audio.
5. Applying text presets before setting the final clip length.
6. Inventing names. Unknown names throw errors that list the valid ones: read the message and fix the name.
7. Trusting a stale handle's `Start`/`End` after moving or trimming it.
8. Writing explanations outside the code block. Put comments in the script.
9. Leaving motion linear. Use `Animate` / `Ease` so every move has an ease (see Easing).

## Errors

If the run fails you get the message with the script LINE number (`line 12: ...`). Fix only what the message says and send the complete corrected script again. Nothing from a failed run stays in the project.
""""";
}
