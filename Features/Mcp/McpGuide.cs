namespace SparkyEdit.Mcp;

using System;

/// <summary>
/// The text get_script_guide returns to an AI connected through MCP: an MCP header (the in-app assistant's "reply with ONLY a code block" rule does not apply here),
/// the shared Sparky API reference (ScriptGuide, from "## Ground rules" on) and the production playbook (the tool map, the order of work, how to check it, the pitfalls, recipes).
/// The in-app assistant keeps using ScriptGuide.Text unchanged.
/// </summary>
internal static class McpGuide
{
    public static string Text
    {
        get
        {
            string body = SparkyEdit.ScriptPanel.ScriptGuide.Text;
            int at = body.IndexOf("## Ground rules", StringComparison.Ordinal);
            if (at > 0)
                body = body[at..];
            return Header + body + "\n\n" + Playbook;
        }
    }

    private const string Header = """""
# SparkyEdit guide for an AI connected through MCP

You are connected to the video editor SparkyEdit through MCP tools. You edit the open project by calling the `run_script` tool with ONE C# script in its `code` argument.
The API reference below was written for the editor's built-in assistant: where it says "Reply with ONLY the script in a code block" or mentions "the catalog that came with the request",
do this instead: call `run_script` for the script and `get_catalog` for the catalog. With MCP you may (and should) talk to the user normally: say what you plan, what you did and what you saw.
Everything about units, tracks, handles and errors below applies unchanged. The last part of this guide ("Making a good video") is the production playbook: read all of it before you start a video.

Before your first edit, call in this order: `get_state` (is a project open?), `describe_project`, `get_catalog` (every effect / parameter / transition / text preset / font NAME you may use), `get_creator_guide` (only if you will create effects, transitions, particles, 3D models or pictures).


""""";

    private const string Playbook = """""
# Making a good video (the playbook)

## 1. Every tool, grouped (50)

| Group | Tools | Use them for |
|---|---|---|
| Look | `get_state`, `describe_project`, `get_catalog`, `get_script_guide`, `get_creator_guide`, `list_windows`, `screenshot_window` | what is open, what exists, what a panel looks like. `get_catalog` is the only source of valid names |
| Edit | `run_script`, `history` (undo / redo), `playback` (play, pause, seek, step) | all changes to the timeline are `run_script`. One script = one undo step; a failed script changes nothing |
| Check the picture | `screenshot_frame` (one frame, export-exact), `screenshot_strip` (up to 16 labelled frames in one picture: `start` / `end` / `n` or exact `times`), `motion_report` (numbers from keyframes: flags STATIC, INVISIBLE, OFFSCREEN, CLIPPED, TEXT_OVERLAP; no rendering) | after EVERY edit |
| Check the sound | `listen` (hear the mix, a range or single clips: `source` timeline / in_out / clips, `clip_ids`, `start`, `end`, `quality` speech / full), `analyze_audio` (tempo, beats, bars, loudness, sections) | before cutting to music, and after placing narration or music |
| Make pictures | `preview_image` / `create_image` (JSON shapes, text, gradients, shadows, glow, blur), `preview_html` / `create_html_image` (HTML + CSS to a transparent PNG), `generate_ai_image` (photographic or artistic image from a prompt, local GPU, about 10 s) | backgrounds, lower thirds, logos, icons, labels, textures, illustrations. `preview_*` shows without adding; `create_*` imports (and `place` puts it on the timeline in the same call) |
| Make 3D | `preview_model` / `create_model`, `build_scene`, `scene_report`, `get_skeleton`, `preview_pose`, `check_z_fighting` | models described in JSON, placed in metres, checked for floating / sunken / overlapping; inspect rigged character bones and preview poses; highlight Z-fighting in red |
| Make looks | `preview_effect` / `create_effect` (HLSL), `preview_transition` / `create_transition` (HLSL), `create_particle` (preset) | something the catalog does not have. Read `get_creator_guide` first. Preview 3 directions (motion, real footage, `compare` with built-ins), then create the best |
| Make sound | `list_tts_voices`, `generate_speech` (narration with emotion), `design_voice` (invent a new voice from a description, then pass it as `voice` to `generate_speech`), `transcribe_audio` (words with timestamps; `create_text_clips: true` makes caption clips) | narration, dialogue, automatic captions |
| Fonts | `search_fonts`, `install_font`, `remove_font`, `list_text_fonts`, `show_fonts_panel` | a new family. IMPORTANT: the Text tool lists fonts only at start, so a font installed now can NOT be used in text until the user restarts SparkyEdit. Use `list_text_fonts` and pick from what is already usable |
| Project and output | `save_project`, `open_project`, `new_project`, `export_video` (start / status / cancel) | `new_project` and `open_project` are refused while there are unsaved changes: `save_project` first. A never-saved project cannot be saved from here |
| Hands | `mouse_click`, `mouse_drag`, `mouse_scroll`, `key_press`, `type_text` (only when the user has not disabled them) | only for what scripts cannot do (see section 9) |

## 2. The order of work (do not skip steps)

1. **Brief.** Know: topic, length, shape (16:9 1920x1080, vertical 1080x1920, square 1080x1080), mood, whether there is narration / music / footage. Ask the user ONE short question only if something essential is missing; otherwise state your assumptions in one line and go. New project: `new_project` (frame_rate 30 and 1920x1080 by default; vertical: width 1080, height 1920).
2. **Plan on paper first.** Write a shot list in your reply: for each shot the time range, what is on screen, what is said, the motion. Typical pacing: a shot or beat every 2 to 5 s, a full-screen text card 2 to 4 s (about 3 words per second of reading time plus 0.5 s), narration about 2.5 words per second. A plan with times is what lets you place everything in a few scripts.
3. **Make the sound first when there is narration or music.** Narration sets the timing of everything else. `generate_speech` one paragraph per call with `place: { track: 0, start: <t> }`, read each asset's `Duration` (`Sparky.Assets.Find(name).Duration`) and start the next line at the previous end plus 0.3 to 0.5 s. Music: `analyze_audio` before choosing cut points.
4. **Make the pictures.** Backgrounds, titles-as-pictures, icons, lower thirds (`create_image` / `create_html_image`), photos (`generate_ai_image`, imported footage). Give every asset a clear `name` so scripts can `Sparky.Assets.Find("name")`.
5. **Assemble (script 1): structure only.** Every clip on the right track at the right time and length, text content, audio levels. NO animation yet. `describe_project`, then `screenshot_strip` over the whole video.
6. **Animate (script 2): motion.** Entrances, exits, camera moves, beats, transitions. See section 4.
7. **Polish (script 3).** Fades at the very start and end, music ducking under narration, grain / vignette / colour, blend modes, small fixes found in the checks.
8. **Check (section 5), fix, check again.** Only then `save_project` and `export_video`.

Use SEPARATE scripts for separate concerns: an error then names one small thing, each step can be undone alone (`history`), and a later fix never disturbs earlier work. Re-read clips with `Sparky.Timeline.Clips` at the top of each script: ids and times may have changed.

## 3. Tracks, time and layout (decide once, keep it)

- Tracks are 0-based and 0 is the BOTTOM. A video clip that has its own sound puts that sound on the track directly below, and new clips overwrite what they land on. A layout that works for graphics-led videos: tracks 0 to 2 for sound (0 narration, 1 music, 2 effects), tracks 3 and up for picture (3 background, 4 main footage / images, 5 overlays and particles, 6 text on top). If footage with sound is used, keep the track below it free.
- Everything is SECONDS. Keyframe `time` inside `Key` / `Animate` / `Ease` is seconds from the START OF THE CLIP; `Sparky.Motion` and `place` / `start` values are TIMELINE seconds. Mixing these two up is the most common error.
- Calibrate position ONCE: put a test text at `SetPosition(0, 0)` and at one other value, `screenshot_frame`, and see where it lands. Then always verify with pictures and `motion_report`; never assume how far a unit is.
- Keep text inside a safe zone (about 8 % in from every edge) and keep the same left edge or the same centre line for related text.

## 4. Motion that looks professional

1. **Every move has an ease.** Entrances `outCubic` / `outExpo` / `outBack`, exits `inCubic`, resting-to-resting `inOutCubic`. Never leave motion linear (except spinners and tickers). Use `Sparky.Motion` moves first (`PopIn`, `SlamIn`, `SlideIn`, `SlideOut`, `PunchIn`, `WhipPan`, `FlashCut`, `ShakeOnBeats`, `SpeedRamp`, `Stagger`, `KineticWords`) and `Animate` for anything else.
2. **Nothing is ever perfectly still.** A still image gets a slow push or drift for its whole length (scale 100 to 108-115 % with `inOutSine`). A held title gets a tiny scale drift (100 to 103 %). Use `motion_report`: STATIC on something that is meant to be seen for more than 2 s is a defect (a plain backdrop may stay static).
3. **Hierarchy and rhythm.** One thing moves at a time as the main event. Related items stagger by 0.05 to 0.12 s (`Stagger`). Pick two or three durations for the whole video (for example 0.3 s hits, 0.5 s slides, 0.8 s fades) and reuse them: consistent timing reads as design.
4. **Enter, hold, leave.** Text and graphics: enter 0.3 to 0.5 s, stay long enough to read, leave 0.2 to 0.4 s or cut on a transition. A hold with no change longer than about 3 s needs something else to move (drift, particles, a background shift).
5. **Depth.** Layer background (slow, blurred or darker), middle (the subject), foreground (text, particles). Move the layers at different speeds (parallax: the background moves a third as much as the subject). Add a subtle vignette and film grain on top (`Sparky.Catalog()` lists `vignette`, `filmgrain`) for cohesion; keep them low.
6. **Colour and type.** One palette of 3 to 4 colours (a dark base, one accent, white / off-white text) used everywhere. At most two font families (one for headings, one for body); heading 90 to 160 px, subtitles 56 to 80 px, captions 56 to 72 px at 1080p. Text over busy pictures needs an outline, shadow or a darkening layer under it (`outlineWidth`, `shadow: true`, or a semi-transparent plate image).
7. **Glow and light.** Light leaks, sparks, fire and glows: blend mode `Screen` or `Add`. Shadows and texture: `Multiply`. Grade and contrast: `Overlay` / `Soft Light` on a higher track at 20 to 50 % opacity.
8. **Cuts and transitions.** Cut on action or on a beat; use a transition only when it means something (time passing: `crossdissolve`; energy: `WhipPan` / `FlashCut`). Prefer a cut over a flashy transition. The same transition style throughout.
9. **Sound is half the video.** Music at about -12 to -18 dB under narration (duck it, recipe below), narration around -3 to -6 dB, fade music in and out (`FadeIn(1)`, `FadeOut(2)`), sound effects on the hits (a whoosh with each slide, a hit with each punch). Cut to the beat when music drives the edit (`analyze_audio`, `Sparky.Audio.Beats()`, check `Reliable`).
10. **Start and end.** The first frame should already show something (no black), the last second fades out (picture and sound). Total length is what the plan said; trim dead air.
11. **Things that move as one.** A photo, its label and an arrow that slide, turn or scale together: put them in a shared transform (`Sparky.SharedTransforms.Create("name").Add(photo, label, arrow)`, then `SetPosition` / `SetRotation` / `SetScale` / `SetPivot` with times) instead of copying the same keys onto each clip. Each clip keeps its own track, blend mode, trim and own motion; the group's motion is the same for all of them at the same moment. Times are timeline seconds, and a clip can be in one group only.

## 5. Checking: what to do after every script (this is what makes the result good)

1. `run_script` result: read the logged output and the error text; an error names the line. Fix and send the whole script again.
2. `describe_project`: the clips, tracks and times are what you intended (no clip on the wrong track, no gap, nothing overwritten).
3. `screenshot_strip` with `n: 8` to `12` over the part you changed (and over the whole video before export): look for empty frames, wrong order, text cut off, text unreadable, things overlapping, ugly crops, flashes.
4. `motion_report`: fix every STATIC (if unintended), INVISIBLE, OFFSCREEN, CLIPPED and TEXT_OVERLAP it lists. (Text sizes in the report are estimates: confirm with a screenshot.)
5. Look at single frames that matter: the first frame, the last frame, the middle of each transition, the peak of each overshoot (`screenshot_frame` with `time`).
6. `listen` to the narration and the mix (`quality: "speech"` is enough for levels; `"full"` for music). Confirm that speech is clearly above music, nothing is cut, and the end fades.
7. `analyze_audio` again if you moved music.
8. If something is wrong, fix it in a NEW script (or `history` undo and redo it); do not pile compensating tweaks on top.
A video is finished only when step 3 to 6 show nothing to fix.

## 6. Export

`save_project`, then `export_video` with `action: "start"`, a `filename` and the default codec h264 / quality high; poll `action: "status"` until done; tell the user the folder (Documents\SparkyEdit\MCP Exports). The project cannot be edited while an export runs. Check short sections first with `start` / `end` if you only changed a part.

## 7. Limits that bite

- A clip holds at most 4 shader effects (`FlashCut`, `WhipPan`, blurs, grain all count). Moves on the same parameter must not overlap in time. One entrance per clip.
- `Set` on an animated parameter writes a key at the clip start: finish with `Set`, then add moves.
- `SpeedRamp` changes lengths: do it first, then place the rest.
- Transitions: only 2D picture and audio clips, clips must touch. Text presets write keyframes over the whole clip: set the length first.
- Scene Viewer shows blend modes as Normal; `screenshot_frame` and the export show the real thing.
- Locked or disabled tracks reject edits (`Sparky.Tracks.IsLocked`).
- A particle or HLSL / HTML creation can fail with a clear error; read it and retry with a smaller change. HTML pictures need Edge or Chrome installed.
- A 3D object or 3D particle cloud with picture effects and a blend mode runs the effects and is drawn Normal (the blend mode is dropped); without effects the blend mode works.

## 8. Recipes (all use only the API above; adapt names and times)

**Title card with subtitle**

```csharp
var title = Sparky.Timeline.AddText("THE LONG NIGHT", start: 0.5, duration: 4, size: 140, bold: true, color: "#ffffff", shadow: true);
Sparky.Motion.PopIn(title, at: 0.5, duration: 0.45);
var sub = Sparky.Timeline.AddText("a short film", start: 1.0, duration: 3.5, size: 60, color: "#cccccc");
Sparky.Motion.SlideIn(sub, "bottom", at: 1.0, duration: 0.5, distance: 20);
title.FadeOut(0.5);
sub.FadeOut(0.5);
```

**Slideshow of images with a slow push, alternating direction, cross-dissolves**

```csharp
var photos = Sparky.Assets.OfType("Image").ToList();
double t = 0, shot = 5;
ClipHandle? prev = null;
for (int i = 0; i < photos.Count; i++)
{
    var c = Sparky.Timeline.AddClip(photos[i], track: 4, start: t, duration: shot);
    bool zoomIn = i % 2 == 0;
    double s0 = zoomIn ? 100 : 110, s1 = zoomIn ? 110 : 100;
    var tr = c.Effect("transform");
    tr.Animate("scale", 0, new[] { s0, s0, s0 }, shot, new[] { s1, s1, s1 }, "inOutSine");
    if (prev != null) Sparky.Transitions.Between(prev, c, "crossdissolve", 0.8);
    prev = c;
    t = c.End;
}
Log($"{photos.Count} shots, {t:0.0} s");
```

**Narration with captions** (tools, then one script)
1. `generate_speech` for each paragraph, `place: { track: 0, start: t }` (read each `Duration`, add a 0.3 to 0.5 s breath).
2. `transcribe_audio` with `source: "timeline"`, `create_text_clips: true`, `grouping: "phrase"`, `font_size: 68`, `pos_y: 32`.
3. A script to give the captions life:

```csharp
foreach (var c in Sparky.Timeline.Clips.Where(x => x.Type == "Text" && x.Start >= 0))
    Sparky.Motion.PopIn(c, at: c.Start, duration: Math.Min(0.2, c.Duration * 0.4));
```

**Duck the music under the narration**

```csharp
var music = Sparky.Timeline.ClipsOnTrack(1).First(c => c.Type == "Audio");
var voices = Sparky.Timeline.ClipsOnTrack(0).Where(c => c.Type == "Audio").ToList();
var vol = music.Effect("volume");
music.SetVolume(-8);
foreach (var v in voices)
{
    double a = Math.Max(0, v.Start - 0.4 - music.Start);
    double b = Math.Max(a + 0.3, v.Start - music.Start);
    double c0 = Math.Min(music.Duration - 1.0, v.End - music.Start);
    double c1 = Math.Min(music.Duration, c0 + 0.6);
    if (c0 <= b || c1 <= c0) continue;
    vol.Animate("level", a, -8, b, -18, "inOutSine");
    vol.Animate("level", c0, -18, c1, -8, "inOutSine");
}
music.FadeOut(2);
```

**Cuts and hits on the beat**: see "Music and beats" above (`beats.Reliable` first), and `Sparky.Motion.PunchIn` / `ShakeOnBeats` on every 2nd or 4th beat.

**Posing and animating a rigged 3D character**
1. Call `get_skeleton` (with `clip_id` or `asset`) to get exact bone names, parent hierarchy, and each bone's `+X/+Y/+Z` rest axes in model space.
2. Call `preview_pose` with `{ "clip_id": <id>, "pose": { "LeftArm": [0, 0, -65] } }` to visually verify joint directions before writing keyframes.
3. Animate in `run_script` using `clip.Pose()` (addressing bones by name) and verify the motion with `screenshot_strip`:

```csharp
var hero = Sparky.Timeline.Clips.First(c => c.Type == "ThreeD" && c.Bones.Count > 0);
var pose = hero.Pose();
pose.Animate("LeftArm", 0, new[] { 0.0, 0, 0 }, 0.6, new[] { 0.0, 0, -65 }, "inOutSine");
pose.Animate("Head", 0, new[] { 0.0, 0, 0 }, 0.6, new[] { -8.0, 15, 0 }, "inOutSine");
```

## 9. Things scripts cannot do (and what to do instead)

- **Panel-only features** (no script call, no tool): the Record panel (microphone), the speed-curve editor (use `SetSpeed` and `SpeedRamp`), masks on built-in effects (shader effects do have `mask.*` parameters), and IK bone dragging in Scene Viewer Pose mode (per-bone rotations ARE scriptable via `clip.Pose()`, and inspectable via `get_skeleton` / `preview_pose`). For rotoscoping, use the `roto` MCP tool directly with `clip_id`, `fg_points`, and `bg_points`. Either do panel-only items with the hands tools (`screenshot_window` + `mouse_click` / `mouse_drag` / `key_press` / `type_text`, then check with a picture) or tell the user it must be done by hand. Never pretend it was done: verify with `screenshot_frame`.
- Particles, adjustment layers, nesting and part-of-text styling ARE scriptable: `AddParticle`, `AddAdjustment`, `Nest` / `UnNest`, `clip.StyleText` (see the API reference). Particle clips are tuned with `clip.Effect("particles")`; only motion and look parameters can be keyframed, emitter, rate, lifetime, seed and quality are plain values.
- **Choose export paths or read arbitrary files.** Folders are fixed; use `Sparky.Assets.Import(path)` for files the user names.
- **Use a font installed during this session** (needs a restart, see Fonts above).
- If you are unsure whether the API can do something, search `get_catalog` and this guide; if it is not there, say so instead of guessing a name.
"""""
;
}
