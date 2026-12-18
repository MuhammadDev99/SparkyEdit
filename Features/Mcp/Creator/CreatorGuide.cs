namespace SparkyEdit.Mcp.Creator;

using System;

/// <summary>The text get_creator_guide returns: how to write effects, transitions, particle presets and 3D models for the create_* tools.</summary>
internal static class CreatorGuide
{
    private const string Base = """
SPARKYEDIT CREATOR GUIDE
========================
Six things can be made on the fly (and effects / transitions can be tried first without keeping anything). Each tool checks its work and answers with a picture (or the exact error), so the loop is: make, look, fix, repeat.
  create_effect      HLSL picture effect      -> Effects panel      -> clip.Effect("<id>").Set("<param>", value) in run_script
  create_transition  HLSL transition          -> Transitions panel  -> Sparky.Transitions.Between(a, b, "<id>", seconds: 1) in run_script
  preview_effect / preview_transition   the same HLSL, drawn but NOT kept: try 3 directions, look at motion, then create_* the best
  list_effect_textures   the image sets (light leaks, film burns, dust, grain, lens dirt, bokeh, LUTs ...) an effect or transition can read, with pictures; use them with "textures" (section 2c)
  create_particle    particle preset (JSON)   -> Particles panel
  preview_model / create_model   3D model (JSON) -> Assets panel as a normal 3D model -> Sparky.Timeline.AddClip(asset, ...)
  preview_image / create_image   2D picture (JSON: shapes, text, gradients, shadows) -> PNG with transparency -> Assets panel -> optionally placed on the timeline in the same call
  preview_html / create_html_image   HTML + CSS -> transparent PNG (drawn by headless Edge / Chrome) -> Assets panel -> optionally placed on the timeline in the same call
  build_scene        many models placed in METRES in one call (one undo step)      scene_report   reads the placed models back, flags floating / sunken / overlapping ones
The create_* tools do not edit the timeline (use run_script for that, then screenshot_frame to check). build_scene does: it adds one 3D clip per item.


1a. ITERATE LIKE A VFX ARTIST (preview_effect, preview_transition, and the "preview" argument)
----------------------------------------------------------------------------------------------
The first idea is rarely the good one. The tools let you look at motion, at real footage and at a built-in look side by side, so use them:
  1. Name the reference look in one line before writing code (a film or ad technique: "clean light leak", "practical film burn", "anime impact frame"). Do not start from a wipe, a dissolve or a glitch unless asked.
  2. Try 3 genuinely different directions with preview_effect / preview_transition (nothing is added or saved). Pick one, then call create_effect / create_transition with the same arguments.
  3. Judge the MOTION: ask for 12 moments (the default of a preview). The reply says whether the picture visibly animates; "does NOT visibly animate" for an effect that reads e.time means the time term changes nothing you can see.
  4. Check it on other pictures: "portrait" and "city" (test media), "alpha" (a cut-out on transparency: edges, premultiplied blur, halos), or a real one ("asset:<name>", "clip:<clip id>" = the user's own footage).
  5. Check it is not a copy: "compare": ["glitch", "wave"] draws those built-ins under yours at the same moments. If it looks like one of them, change the idea, not the parameters.
  6. Layer the look: one trick reads as cheap; a base move plus texture, light and grain reads as made. Shape timing with SpEase* (anticipation, overshoot, settle).
The "preview" object (all optional; without it you get the fixed pictures of old):
  { "source": "sample"|"portrait"|"city"|"alpha"|"clip:<id>"|"asset:<name>", "sourceB": (transitions: the arriving picture), "frames": 3..24, "times": [..] (effect: seconds 0..5; transition: progress 0..1),
    "params": { "amount": 80 }  (effects: the keys the reply lists, or "strength"; transitions: the parameter name or p0..p3), "size": "small"|"medium", "layout": "grid"|"strip" }
  Example: preview_effect { "hlsl": "...", "params": [...], "preview": { "source": "alpha", "frames": 8, "params": { "amount": 100 } }, "compare": ["blur"] }
The text under the picture gives: the kind of shader (an ESTIMATE from your source: "pointwise" can be fused with neighbouring effects, "pass head" runs as a pass of its own), the markers it found, a cost hint (Fetch calls
and loop sizes: a Fetch in a 32-step loop is slow at 4K), the measured time of the preview call (an upper bound: it includes the read-back) and the animation check. With a clip as source the picture is the viewer's
frame of the project at the matching times (other layers show too). The test pictures "portrait" and "city" need the test media of the harness stage; if they are missing the reply says so.


1. PICTURE EFFECTS (create_effect)
----------------------------------
Your HLSL must define:   float4 Effect(EffectInput e)
You may add helper functions above it. Do not redefine EffectInput, Fetch or Effect twice. The host adds the master "Strength" slider and the mask for you.

  struct EffectInput {
      float2 uv;       // 0..1 over the picture, y DOWN
      float4 color;    // the layer at uv so far (straight alpha): the input of a colour effect
      float  time;     // seconds since the clip's first frame
      float  aspect;   // picture width / height
      float4 values;   // parameters: floats 0..3 (x y z w)
      float4 values2;  // floats 4..7
      float4 values3;  // floats 8..11
      float4 values4;  // floats 12..14 (15 is the host's strength: never use values4.w)
  };
  float4 Fetch(float2 uv);   // the clip's ORIGINAL picture at any uv (clamped). Use it to displace, blur, split channels.

Rules of thumb
  * Colour effect: start from e.color, change rgb, return float4(rgb, e.color.a).
  * Distortion / blur / glitch: compute a new uv and return Fetch(newUv). (In a chain, only colour effects see the effects before them.)
  * The returned alpha is multiplied by the clip's opacity. Return straight (not premultiplied) colour.
  * Use e.aspect so circles stay round:  float2 p = (e.uv - 0.5) * float2(e.aspect, 1.0);
  * Animate with e.time (sin(e.time * speed)). A preview shows the start, middle and end of 5 seconds.
  * Pure HLSL (Shader Model 5 style). Pictures to read (leaks, dirt, grain, LUTs, your own images) are declared with "textures" (section 2c), no loops with a huge or runtime count (keep them under ~32 iterations).
  * Do NOT write your own hash, noise, easing, SDF or colour-space code: the standard library (section 2b) has vetted, sine-free, anti-aliased versions. Names starting with Sp / SP_ are reserved for it.

PARAMETERS  ("params": [...], in the order the shader reads them)
  { "name": "Amount", "type": "slider", "default": 50, "min": 0, "max": 100, "unit": "%", "step": 1 }
  type: slider (default) | number | checkbox | dropdown (needs "choices": ["A","B"]) | color | point
  Floats are handed out in order: slider/number/checkbox/dropdown = 1 float, point = 2 (x,y), color = 4 (linear r,g,b,a; starts on a float4 boundary).
  An effect has room for 127 floats in total. Parameters at float position 0..14 are e.values .. e.values4 (position 15 is the host's strength and is skipped); from position 16 on they live outside the struct: read ANY parameter with
  SparkyParam(e, position) (float), SparkyParam2(e, position) (a point) or SparkyParam4(e, position) (a colour), position = the running float count above (a colour / point never straddles a float4, so the next one may start a few floats later).
  An effect with 15 floats or fewer costs nothing extra. The key used by run_script is the name in lower case with only letters and digits ("Edge Width" -> "edgewidth"). Pass a "key" to choose another.
  The shader sees the value as a plain float: a checkbox is 0 or 1, a dropdown is the index.

Example (a pulsing vignette with a colour):
  id: "pulse-vignette"   name: "Pulse Vignette"   category: "Custom"
  params: [ {"name":"Amount","default":60,"min":0,"max":100,"unit":"%"},
            {"name":"Speed","default":2,"min":0,"max":10},
            {"name":"Tint","type":"color","default":[0.9,0.1,0.2,1]} ]      // Amount = values.x, Speed = values.y, Tint = values2.xyzw
  hlsl:
    float4 Effect(EffectInput e)
    {
        float2 p = (e.uv - 0.5) * 2.0;
        float d = length(p) * 0.7071;
        float pulse = 0.75 + 0.25 * sin(e.time * e.values.y * 6.2831);
        float v = smoothstep(0.4, 1.0, d) * saturate(e.values.x / 100.0) * pulse;
        return float4(lerp(e.color.rgb, e.values2.rgb, v), e.color.a);
    }
Note the colour parameter starts at values2 because the two sliders used floats 0 and 1 and a colour must begin on a new float4.

Using it:   clip.Effect("pulse-vignette").Set("amount", 80).Set("speed", 3);     // keyframes: see get_script_guide (.Key)
Calling create_effect again with the same id REPLACES your own effect (use it to iterate). Ids of built-in effects cannot be replaced.
If the shader does not compile you get the compiler message and nothing is added.


2. TRANSITIONS (create_transition)
----------------------------------
Your HLSL must define:   float4 Transition(TransitionInput t)      (this is the simple "layer" mode; for anything that mixes the two clips use PAIR mode, section 2a)
It runs once per pixel for EACH clip of the cut: the leaving clip (t.incoming = 0) and the arriving clip (t.incoming = 1, drawn over it).

  struct TransitionInput {
      float2 uv;        // 0..1 over this clip's own picture, y down
      float  progress;  // 0 = just started, 1 = done
      float  incoming;  // 1 = arriving clip, 0 = leaving clip
      float  partner;   // 1 = both clips of a cut are drawn, 0 = a clip alone (fade at its start / end)
      float  seed;      // 0..1, the same for both clips: for random patterns
      float  aspect;    // clip picture width / height
      float4 values;    // parameters 0..3: x y z w (for 5..128 parameters, read any index 0..127 with SparkyParam(t, i))
      float2 screen;       // 0..1 over the whole CANVAS (same point for both clips, whatever their size)
      float  screenAspect; // canvas width / height
      float  cover;        // 1 = the arriving clip hides the leaving one completely
  };
  float4 Fetch(float2 uv);   // this clip's picture at any uv

Return the clip's colour with its alpha changed. The proven pattern (from the built-in Wipe):

    float4 Composite(TransitionInput t, float4 c, float reveal)
    {
        float leaving = t.partner > 0.5 ? lerp(1.0 - reveal, 1.0, t.cover) : 1.0 - reveal;
        c.a *= t.incoming > 0.5 ? reveal : leaving;
        return c;
    }
    float4 Transition(TransitionInput t)
    {
        float p = saturate(t.progress);
        float s = t.screen.x;                                  // sweep left to right across the canvas
        float soft = max(t.values.x, 0.0005);
        float pos = lerp(-soft, 1.0 + soft, p);
        float reveal = 1.0 - smoothstep(pos - soft, pos + soft, s);
        return Composite(t, Fetch(t.uv), reveal);
    }
  params: [ {"name":"Softness","default":0.05,"min":0,"max":0.5} ]

Ideas: iris / circle from t.screen and t.screenAspect, blocks via floor(t.screen * n) and a hash with t.seed, displacement by returning Fetch(t.uv + offset), glitch by splitting channels.
Always keep the Composite() logic (or an equivalent) so the leaving clip does not disappear early. Preview shows 0, 25, 50, 75 and 100 %.
The standard library (section 2b) is available in transitions too. Do not define functions or constants whose names start with Sp / SP_ in a transition: they clash with the library (a compile error). In effects your own definition is renamed by the host and wins.


2a. PAIR TRANSITIONS (create_transition with mode "pair"): both clips in ONE shader
------------------------------------------------------------------------------------
USE PAIR MODE UNLESS YOU ONLY NEED A SIMPLE PER-CLIP ALPHA (wipes, iris, fades). A layer transition (section 2) sees one clip at a time and can only change that clip's alpha, so every such transition looks like a
cross dissolve with a different mask. A pair transition runs ONCE per canvas pixel, sees BOTH clips and returns the final pixel: luma mattes, ink and liquid mixes, one clip refracting the other, light leaks, burn-through.
Pass  "mode": "pair"  to create_transition. Your HLSL must define   float4 Transition(PairInput t)   (not TransitionInput). Up to 128 params (for layer, pair, and scene; audio stays at 4).

  struct PairInput {
      float2 uv;        // 0..1 over the CANVAS, y down: the same point for both clips
      float  aspect;    // canvas width / height
      float  progress;  // 0 = just started, 1 = done
      float  seed;      // 0..1, stable per transition instance
      float  time;      // seconds since the transition began (animate noise with it)
      float  duration;  // transition length in seconds
      float  hasFrom;   // 1 = the leaving clip exists (0 at a Head transition)
      float  hasTo;     // 1 = the arriving clip exists (0 at a Tail transition)
      float4 values, values2, values3, values4;   // params 0-15 (for 17..128 params, read any index 0..127 with SparkyParam(t, i))
  };
  float4 FetchFrom(float2 uv);   // the leaving clip as it appears on the canvas (its transform, effects and opacity applied), STRAIGHT alpha, transparent outside the clip
  float4 FetchTo(float2 uv);     // the arriving clip, same rules
  float4 Transition(PairInput t);   // return the FINAL pixel, straight alpha

Both fetches take canvas uv, so clips of different size or position just work, and they may be called any number of times at any uv (the cost is the pass). Nothing composites for you: YOU decide how the clips mix.
Rules that keep it correct:  (1) at progress 0 return exactly the leaving clip and at progress 1 exactly the arriving clip (the preview shows 0, 25, 50, 75, 100 %: check the first and last frame);
(2) mix in PREMULTIPLIED form, SpUnpremul(SpPremul(a) * (1 - r) + SpPremul(b) * r), so a clip that does not cover the canvas fades instead of leaving a dark fringe;  (3) any extra effect (glow, bleed, flash) must be
multiplied by something that is 0 at progress 0 and 1;  (4) FetchFrom / FetchTo are transparent where the clip is not, and at a Head / Tail transition the missing side is transparent (hasFrom / hasTo say so).
Pair transitions are for 2D canvas clips. A clip switched to 3D keeps its picture and cross dissolves (logged legacy=pair transitions are 2D only). A pair shader that fails to compile plays as a cross dissolve
and create_transition returns the compiler message.

Example, a luma matte (the arriving clip appears through the leaving clip's brightness). params: [ {"name":"Softness","default":0.15,"min":0.01,"max":0.6} ]
    float4 Transition(PairInput t)
    {
        float p = saturate(t.progress);
        float soft = clamp(t.values.x, 0.01, 0.6);
        float4 a = FetchFrom(t.uv);
        float4 b = FetchTo(t.uv);
        float luma = saturate(SpLuma(a.rgb));                          // dark areas switch first
        float x = (p * (1.0 + soft) - luma) / soft;                    // <0 not reached, >1 revealed: exactly 0 and 1 at the ends
        float reveal = SpSmootherstep(0.0, 1.0, x);
        return SpUnpremul(SpPremul(a) * (1.0 - reveal) + SpPremul(b) * reveal);
    }
Built-in pair transitions to look at and extend: lumamatte, inkmix, refract, lightburn (category Pair). Compare against Cross Dissolve / Wipe with the preview "compare" option: a pair transition has to look clearly different.


2a2. SCENE TRANSITIONS (create_transition with mode "scene"): true 3D mini-scenes
----------------------------------------------------------------------------------
Pass  "mode": "scene"  and  "template": "<C# code>"  (up to 128 params) to build a true 3D transition powered by SparkyEdit's MSAA 3D mesh renderer, studio lighting rig (key + rim + fill), specular sheen, and deterministic baked physics.
The template runs ONCE when created, edited, or trimmed (never per frame) in a strict sandbox with only: ctx (SceneTransitionContext), Mesh, SceneEase, System.Numerics, and System.Linq. No file/network/process access.

Context API (ctx):
  ctx.From / ctx.To / ctx.Solid        // live GPU textures of the leaving / arriving clips (with their full effect chains applied, zero CPU readback)
  ctx.WorldWidth, ctx.WorldHeight      // canvas world size (WorldHeight = 10, WorldWidth = 10 * CanvasAspect)
  ctx.FitCameraDistance(fovDegrees)    // Z distance where a plane at Z=0 fills the frame exactly
  ctx.Duration, ctx.Seed, ctx.Param(i, fallback)
  ctx.AddPlane(source, w, h, cols, rows) -> SceneObjectBuilder (.Material(spec, shiny, unlit, blend), .Color(r,g,b,a), .Key(t, pos, rotDeg, scale, opacity, ease))
  ctx.AddMesh(meshData, source)        // Mesh.Plane, Mesh.Grid(w, h, cols, rows, deform, doubleSided), Mesh.CubeFaces(w, h, d), Mesh.VoronoiShards(w, h, count, seed, thickness)
  ctx.AddAnimatedMesh(steps, t => Mesh.Grid(...), source)  // vertex-animated mesh (page curl, origami fold)
  ctx.Camera().Key(t, pos, target, fov, up, ease)
  ctx.AddLight(type /*0 dir, 1 point*/, vec, color, intensity, range) / ctx.SetAmbient(r, g, b)
  ctx.BakePhysics(bodies, gravity, linearDrag, angularDrag, floorY, bounce) // ALWAYS bake physics: deterministic on scrub & export!
  ctx.EnableMotionBlur(strength)

Built-in 3D scene transitions to inspect: cube3d, pagecurl3d, shatter3d, flythrough3d, fold3d (category 3D, Transitions/Scene/).
Rules: at t=0 From should fill the frame at Z=0 (camera at FitCameraDistance); at t=1 To should fill the frame. Kill switch: SPARKYEDIT_FX_SCENE=off.


2b. STANDARD LIBRARY (SparkyStd): noise, shapes, easing, colour, lens
--------------------------------------------------------------------
Every effect AND transition can call these functions without declaring anything. They are pure maths (no Fetch, no textures), so they cost only the ALU of the pixel that calls them.
Use them instead of writing your own: the hashes are sine-free (no banding or repeating on GPUs), the noise is smooth, the shapes have clean distances, the colour code is correct.
  * Noise looks organic when layered: SpFbm for clouds / smoke / paper, SpDomainWarp then SpFbm for ink and marble, SpCurl as a uv offset for smoke and heat haze, SpVoronoi (F2 - F1) for cracks and cells, SpRidged for lightning.
  * Colour: do the maths in linear light (SpSrgbToLinear ... SpLinearToSrgb), grade in OKLab (SpRgbToOklab / SpHueRotate), roll highlights off with SpTonemapAgx, tint fire with SpBlackbody, then SpDither8 on the final value so gradients never band.
  * Shapes: build a distance (SpSdCircle, SpSdStar ...), combine with min / max / SpSmin, turn it into coverage with SpFill (soft edge in uv units) or SpFillAa (exactly one pixel, call it outside branches).
  * Timing: shape the progress with SpEase* (OutBack overshoots, OutElastic springs, OutExpo snaps) so motion has anticipation, overshoot and settle; a linear progress for everything looks cheap.
  * Cost: SpFbm(float3, ...) with 6+ octaves on a full 4K picture is expensive: 3-4 octaves is almost always enough. Derivative helpers (names ending Aa) must be called outside if / loops.
  * HDR: `// sparky:linear` anywhere in the file makes Fetch() give unclamped values from earlier passes, so light above 1.0 survives (glow, flashes); tonemap and SpDither8 at the end.
  * Inside an effect SpUvToPixel(e.uv, e.aspect, 1080.0) gives the pixel position that SpIgn / SpDither8 want. Colours the host gives you in parameters are LINEAR.

@@SPARKY_STD_API@@

Example, an effect: ink that bleeds over the picture (domain-warped noise, soft edge, animated). params: [ {"name":"Amount","default":50,"min":0,"max":100,"unit":"%"} ]
    float4 Effect(EffectInput e)
    {
        float2 p = SpCentered(e.uv, e.aspect) * 3.0;
        float2 w = SpDomainWarp(p, 0.8, e.time * 0.2);              // the position is pushed around by noise
        float n = SpFbm(w, 4);                                       // 0..1, organic blobs
        float ink = SpFill((1.0 - e.values.x / 100.0) - n, 0.03);    // 1 where n is above the threshold, soft edge
        return float4(lerp(e.color.rgb, float3(0.02, 0.02, 0.05), ink), e.color.a);
    }

Example, a transition: a star that opens and reveals the next clip (uses the Composite() of section 2). params: none
    float4 Transition(TransitionInput t)
    {
        float p = saturate(t.progress);
        float2 s = SpCentered(t.screen, t.screenAspect);
        float d = SpSdStar(float2(s.x, -s.y), lerp(0.001, 1.2, SpEaseInOutCubic(p)), 5, 0.6);   // y flipped: a tip points up
        float reveal = SpFill(d, 0.01);                                                          // 1 inside the star
        return Composite(t, Fetch(t.uv), reveal);
    }


2c. TEXTURES (the "textures" argument of create_effect / create_transition / preview_*)
----------------------------------------------------------------------------------------
A texture is a creative ingredient, not a technical one: real-looking light leaks, film burns, dust and scratches, lens dirt, bokeh shapes, a 3D LUT grade, a logo, a picture made with create_image. Look at what exists with list_effect_textures
(a contact sheet of every set; "folder": "<set>" shows all images of one set), then declare what you use:
  "textures": [ { "name": "leak", "from": "builtin:leaks" },                        a whole built-in set (nothing is copied)
                { "name": "grade", "from": "builtin:luts/tealorange.cube" },        ONE file of a built-in set (a .cube is a LUT)
                { "name": "logo", "from": "asset:Logo" },                           an image asset of the project
                { "name": "gen", "from": "image:Badge" },                           a picture made by create_image / create_html_image
                { "name": "plate", "from": "file:C:\\pictures\\plate.png" } ]          a picture of the user (absolute path)
Up to 4 textures per effect or transition. Pictures that are not built in are COPIED next to the saved effect (Effects\AI\<id>\<name>\), so the effect keeps working after a restart. Effects AND transitions (layer and pair mode) can use textures.
Optional per entry: "kind": "images" | "lut" | "hdr" (the built-in sets already know theirs), "channels": 1 | 4, "srgb": true, "gain": number (hdr: what a file's 1.0 means), "maxSize": number.
In the HLSL every texture is a Texture2DArray with the macro SPARKY_TEX_<NAME> (the name in upper case): "leak" is SPARKY_TEX_LEAK. A set is a stack of same-sized images ("slices").
  float4 FxTexLod(Texture2DArray t, float2 uv, int slice, float lod)   the image `slice` at uv (0..1, mirrored outside), mip level lod (0.0 = sharp). Legal inside if / loops.
  float  FxTexAutoLod(Texture2DArray t, float2 imageUv)                the mip level that shows the image 1:1; call it ONCE at the top of Effect, before any if, then pass it to FxTexLod.
  float2 FxTexSize(Texture2DArray t)  /  int FxTexLayers(Texture2DArray t)   size in texels / number of slices (a set that failed to load is 1 x 1: test FxTexSize(t).x < 2.0 and do nothing)
The helpers below take the macro too. Plates keep their own shape: fit them to the picture yourself (cover fit: scale uv around 0.5 by the ratio of the plate's aspect and e.aspect) so they are not stretched.
@@SPARKY_TEX_API@@
Built-in sets (list_effect_textures shows them):
  leaks      6 HDR light leak plates, 512x288, RGBA 16 bit LINEAR light, a file's 1.0 means 4 x white (the set already says gain 4): expose them with  1 - (1 - picture) * exp(-light)  instead of adding
  burns      4 HDR film burn plates, 512x288: R = the time a spot burns 0..1 (threshold it against progress), G = fine detail, B = char
  dust       6 plates 1024x1024 of specks, hairs and scratches (gray, bright on black): screen them over the picture, a different plate / flip / offset every film frame
  grain      8 tileable 35 mm grain plates 1024x1024 (gray, centred on 0.5): one per frame, SpTexWrap with a random offset
  lensdirt   3 plates 1024x576 (gray): smudges, specks, a fingerprint; they only show where a highlight lights them
  bokeh      6 aperture shapes 128x128 (circle, hexagon, octagon, cat-eye, star, oval): gather blur or sprinkle highlights
  noise      4 tileable 512x512: perlin, worley, fbm, curl (R, G = vector, B = length)
  bluenoise  4 slices 128x128 blue noise: SpBlueNoise(t, pixel, frame) for dither and stochastic sampling without clumps
  luts       6 33-grid .cube looks (bleachbypass, coldnight, fadedprint, monocontrast, tealorange, warmfilm, in this order): SpLutAt(SPARKY_TEX_X, slice, rgb, SpLutSize(SPARKY_TEX_X))
  paper      crumpled paper plates (used by the Paper effect)
Rules: an effect that reads a texture but not Fetch stays pointwise (it fuses into the pass before it); Fetch makes it a pass head as always. Keep texture reads out of 32+ iteration loops. For a transition, textures are read the same way in layer and pair mode.
Work in linear light for HDR plates (SpSrgbToLinear, then SpLinearToSrgb and SpDither8 at the end). A texture is never a reason to skip the compare / preview loop: look at it on a portrait and a city.

Example, an effect: a film light leak (set "leaks"; params: Amount slider 0..200 %, Speed slider; both plates cross-fade):
  "textures": [ { "name": "leaks", "from": "builtin:leaks" } ]
    float4 Effect(EffectInput e)
    {
        int count = max((int)SpTexSlices(SPARKY_TEX_LEAKS), 1);
        float phase = e.time * e.values.y;
        int a = (int)floor(phase) % count;
        int b = (a + 1) % count;
        float3 la = FxTexLod(SPARKY_TEX_LEAKS, e.uv, a, 0.0).rgb;
        float3 lb = FxTexLod(SPARKY_TEX_LEAKS, e.uv, b, 0.0).rgb;
        float3 light = lerp(la, lb, SpSmootherstep(0.0, 1.0, frac(phase))) * (e.values.x / 100.0);   // linear light
        float3 lin = SpSrgbToLinear(saturate(e.color.rgb));
        float3 rgb = SpLinearToSrgb(1.0 - (1.0 - lin) * exp(-light));                                // exposed, never clipped flat
        return float4(SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0)), e.color.a);
    }


2d. DEPTH AND MATTE (markers in the effect's HLSL, effects only)
Footage with depth generated in the Depth panel can be fogged, relit and split into near and far. Put one marker in a comment anywhere in the .hlsl and the host adds the functions and hands the effect the clip's own data:
  // sparky:depth    FetchDepth(uv)  0 = near ... 1 = far (the Depth panel's picture, turned round; outside the picture = 1)      DepthNormal(uv) / DepthNormal(uv, relief)  the surface normal (x right, y UP, z toward the viewer; relief 0.15 = gentle, 0.5 = deep)
  // sparky:matte    FetchMatte(uv)  1 = subject, 0 = background: the ALPHA of this effect's input picture (a Rotoscope cut-out, keyed footage, a PNG cut-out)
  HasDepth() / HasMatte() say whether real data exists (1) or not (0). Without depth FetchDepth is a constant 0.5: ALWAYS start with  if (HasDepth() < 0.5) return e.color;  so the effect does nothing (and Effect Controls shows "Generate depth in the Depth panel") instead of something wrong.
  uv is the same space as Fetch (picture units), so it stays aligned after a Glow or another effect that adds room around the picture. Only cached depth is used: the Depth Pro 2 model is never run while playing.
  FetchMatte reads the effect's input, so an effect that calls it starts its own pass (like one that calls Fetch). FetchDepth and DepthNormal are pointwise.
  Depth is an 8 bit picture today (256 steps): DepthNormal smooths over a few taps; keep Relief moderate, and do not use a tiny threshold band.
  Not in transitions: layer transitions never get depth (use a pair transition). Pair transitions with depth are not available yet.
Example (depth fog: the far background sinks into haze):
    // sparky:depth
    float4 Effect(EffectInput e)
    {
        if (HasDepth() < 0.5) return e.color;
        float f = SpSmootherstep(e.values2.y / 100.0, e.values2.z / 100.0, FetchDepth(e.uv)) * e.values.w;
        return float4(lerp(e.color.rgb, e.values.rgb, f), e.color.a);   // params: Fog Colour (colour), Density, Start, End
    }
Shipped examples to read: Effects/Depth/depthfog, relight, depthglitch (depth) and subjectglow (matte).

2e. MULTI PASS EFFECTS ("passes" argument of create_effect / preview_effect; effects only)
One pixel function in one pass cannot make real bloom, anamorphic streaks, glass or a lens blur. Give the effect several PASSES: each runs one HLSL function into a texture of its own, at a size you choose, and later passes read the earlier ones.
  "passes": [ { "name": "bright", "entry": "Bright", "scale": 0.5, "input": "source" },
              { "name": "down",   "entry": "Down",   "scale": 0.25, "input": "bright", "format": "r11g11b10f" },
              { "name": "final",  "entry": "Final",  "scale": 1.0, "input": "source", "extra": ["down"] } ]
  name    letters, digits, _ (a pass is named SPARKY_PASS_<NAME> in HLSL, upper case)     entry   the HLSL function, float4 Entry(EffectInput e) (several passes may share one function)
  scale   size of the pass's texture, 0.0625 .. 1, relative to the effect's own size (at least 16 px). Downsample early: most of the beauty of a glow happens at 1/4 size and costs almost nothing.
  input   "source" (the picture the effect receives) or an EARLIER pass: Fetch(uv) inside the pass reads it         extra   up to 3 earlier passes the pass can ALSO read, with FetchPass(SPARKY_PASS_NAME, uv)
  format  "rgba16f" (default) or "r11g11b10f" for opaque sub-passes (blur pyramids): half the memory traffic. The LAST pass is always rgba16f.
  The hlsl has NO Effect function: one float4 Entry(EffectInput e) per pass. The LAST pass is the effect's output; the host mixes Strength and the mask into it, so let the last pass read "source" (e.color = the original picture).
  Inside a pass:  Fetch(uv) the input (straight alpha, values above 1.0 are KEPT: sub-passes are HDR)   FetchPremul(uv) the same, premultiplied (average THIS in blurs and downsamples)
                  FetchPass(SPARKY_PASS_X, uv) an extra (a pass that is not an extra of the running one reads transparent black)   PassTexel() one texel of the pass's own texture (kernel offsets)   PassSize()
  Rules: work in LINEAR light for glows (SpSrgbToLinear in, SpLinearToSrgb + SpDither8 out in the last pass); weigh the taps of the FIRST downsample with SpKarisWeight so a single bright pixel never flickers;
         fixed loops only, mark them [unroll]. Supports sparky:pad (floats 7, 8 = room per side). Up to 8 passes. Cost = the sum of the passes: a few passes at 1/4 size are cheap, several at full size are not.
  Not cached while paused (the effect re-runs its passes), and nothing is fused into or behind it: the plan line shows it as  <id>#<pass>|<id>#<pass>.
Example (soft glow in three passes):
    float4 Bright(EffectInput e) { float3 c = FetchPremul(e.uv).rgb; return float4(c * smoothstep(0.7, 1.0, max(c.r, max(c.g, c.b))), 1.0); }
    float4 Down(EffectInput e)   { float2 o = PassTexel() * 0.5; float3 s = Fetch(e.uv + float2(-o.x,-o.y)).rgb + Fetch(e.uv + float2(o.x,-o.y)).rgb + Fetch(e.uv + float2(-o.x,o.y)).rgb + Fetch(e.uv + float2(o.x,o.y)).rgb; return float4(s * 0.25, 1.0); }
    float4 Final(EffectInput e)  { return float4(e.color.rgb + FetchPass(SPARKY_PASS_DOWN, e.uv).rgb * e.values.x, e.color.a); }   // param: Intensity
Shipped examples to read: Effects/Multipass/bloomhdr (7 passes, dual Kawase), anamorphic (streaks), lensblur (bokeh disc, optional depth), frostedglass.

2f. BACKDROP (marker in the effect's HLSL, effects only): read what is UNDER the layer
Frosted glass, titles that bend the footage behind them, heat haze, light wrap: the effect needs the picture under its layer. Put the marker in a comment anywhere in the .hlsl:
  // sparky:backdrop                 (optional)  // sparky:backdrop-reach 12   how far beyond the layer's quad the effect looks, in % of the layer's longer side (default 10, at most 100): blur radius and bend count
  HasBackdrop()                      1 when a backdrop exists. ALWAYS start with  if (HasBackdrop() < 0.5) return e.color;  (see "Where it exists")
  FetchBackdrop(uv)                  the canvas under the layer at the picture uv (the same uv space as Fetch), straight alpha, sharp. A uv far outside the layer repeats the edge of the copy.
  FetchBackdropBlur(uv, radius)      the same blurred, radius in CANVAS HEIGHTS (0.02 = 2 % of the frame height): five taps of the mip chain, cheap at any radius, smooth. Stay inside the declared reach.
  PictureToCanvas(uv)                where a picture uv lands on the canvas (0..1, y down), for your own offsets.
  The mapping is exact for move, scale and rotate and locally right in perspective: the glass stays aligned when the layer moves. The backdrop is the canvas as it is when the layer's turn comes: the 3D scene and every layer below it.
Where it exists: ONLY in the layer's LAST pass (the one drawn onto the canvas), so put the effect LAST in the effect list (an effect behind it that samples its input would make it an earlier pass: the plan line shows it, the "B" line of the
  EffectPerformance log says why). Not on an adjustment layer (its picture already is the canvas: use Fetch), not inside a transition, not on a 3D object, not with a blend mode, not in the scene view, not inside the passes of a multi
  pass effect: there HasBackdrop() = 0 and FetchBackdrop is transparent black. The canvas is 8 bit: the backdrop has no values above 1.0. SPARKYEDIT_FX_BACKDROP=off turns it off everywhere.
The shape of the layer is the shape of the effect: a Solid Color, a text or a PNG is the pane. Return the layer's own alpha (e.color.a) as alpha. Read the alpha around the pixel with Fetch(e.uv + offset).a to find edges (that makes the effect
  a pass head, which is fine for a last pass).
Cost: one rectangle copy of the canvas with mips per backdrop layer (layers right behind each other whose rectangles do not overlap share one copy), plus your own pass. A few taps; never put FetchBackdrop in a 16+ iteration loop.
Example (frosted panel in about 12 lines; params: Tint (colour), Blur, Tint Amount):
    // sparky:backdrop
    // sparky:backdrop-reach 12
    float4 Effect(EffectInput e)
    {
        if (HasBackdrop() < 0.5) return e.color;
        float3 glass = FetchBackdropBlur(e.uv, e.values2.x / 100.0).rgb;
        glass = lerp(glass, e.values.rgb * SpLuma(glass) * 1.15, e.values2.y / 100.0);
        return float4(glass, e.color.a);   // the layer's own alpha is the pane
    }
preview_effect puts a backdrop effect on a rounded panel over the preview picture: judge the picture inside the panel against the picture around it.
Shipped examples to read: Effects/Backdrop/glasscard (frosted glass with an edge bend and a rim), refracttitle (a lens from the shape's outline, with dispersion), heathaze (curl noise bending the backdrop) and lightwrap (the plate's light on a subject's edge).

2g. TIME (marker in the effect's HLSL, effects only): read the clip at OTHER frames
Echo and ghost trails, motion smear, slit-scan, time displacement, stutter: the effect needs the same clip at other moments. Put the marker in a comment anywhere in the .hlsl:
  // sparky:time(-6, 0)              the window of frames the effect may read, relative to the current one (|offset| at most 12, at most 12 wide; it always contains 0). Without numbers: -4..0.
  HasTemporal()                      1 when the frames exist. ALWAYS start with  if (HasTemporal() < 0.5) return e.color;  (a still image, a project clip, a frame that could not be decoded)
  FetchAt(uv, int frameOffset)       the clip's picture frameOffset frames away (0 = now, -1 = one frame ago, +1 = the next), at the picture uv (the same uv space as Fetch), straight alpha. An offset outside the window repeats its edge frame.
  FetchAtLerp(uv, float frameOffset) between the two nearest frames (a fraction is allowed).
  TimeWindowMin() / TimeWindowMax()  the window that is really bound (smaller than declared when the VRAM cap trimmed it).
SCOPE, READ THIS: FetchAt returns the clip's decoded SOURCE picture at that frame, NOT the result of the effects before yours at that time (re-running the chain for every frame would multiply the cost). An effect that needs earlier
  effects at other times goes FIRST in the effect list; effects after it see its result as usual. The frames are 8 bit display pictures.
Offsets are in frames of the clip AS PLAYED: at speed 2 every step is two source frames, in a reversed clip -1 is still "the picture the viewer saw one frame earlier" (a later frame of the file). Past the clip's first or last source frame you get the edge frame.
It is deterministic: playback, scrubbing and export read the same source frames (no feedback buffer, no history), so a frame always looks the same.
Cost: every frame of the window is decoded (one decoder stream per offset; playing forward each stream just walks on by one picture) and copied into a GPU texture array (about 8 MB per frame at 1080p). Keep the window small: -6..0 is cheap, -12..0 is heavy.
  A layer's window is the union of its effects' windows. One layer may use at most 128 MB of window (SPARKYEDIT_FX_TEMPORAL_CAP_MB): a 4K clip gets a shorter window (past frames first), reported in the "T" line of the EffectPerformance log.
  Positive offsets (the future) are decoded the same way and work, but scrubbing backwards over them costs a seek each; prefer past frames. SPARKYEDIT_FX_TEMPORAL=off turns it off everywhere (FetchAt then returns the effect's input).
  The effect is a plain read of the source: it may be fused with its neighbours like a pointwise effect, but its result is never kept while paused (it depends on other frames).
Example (a four ghost trail; params: Echoes, Decay):
    // sparky:time(-4, 0)
    float4 Effect(EffectInput e)
    {
        if (HasTemporal() < 0.5) return e.color;
        float3 c = e.color.rgb; float w = 1.0;
        [unroll] for (int i = 1; i <= 4; i++)
        {
            w *= e.values.y / 100.0;
            c = max(c, FetchAt(e.uv, -i).rgb * w * (i <= (int)e.values.x ? 1.0 : 0.0));
        }
        return float4(c, e.color.a);
    }
preview_effect shows a time effect on a moving test picture (a disc and a bar crossing the frame), so trails and smears have something to show.
Shipped examples to read: Effects/Time/echo (ghost trail with tint and decay), slitscan (rows / columns / rings / luma bend time), timedisplace (noise decides the moment), motionsmear (smears only what moves).

2h. DISINTEGRATE / ASSEMBLE (picture particles, run_script)
A clip that turns into coloured dust, embers or sparks, or particles that fly together into a clip. Do NOT build it by hand: one recipe does all the steps in ONE undo step.
    var logo = Sparky.Timeline.AddClip(asset, start: 0, duration: 6);
    Sparky.Recipes.Disintegrate(logo, start: 3, seconds: 2, preset: "dust", direction: 0);    // preset: "dust" | "embers" | "sparks"; direction in degrees (0 = the line moves right, 90 = down, 180 = left, 270 = up)
    Sparky.Recipes.Assemble(logo, start: 0, seconds: 2, preset: "sparks");                    // the same backwards: particles converge, the picture appears behind the line
    Sparky.Transitions.Disintegrate(a, b, seconds: 1.5, "embers");                            // A blows away and shows B: B on a LOWER track, covering the last seconds of A
The recipe puts a Dissolve Front effect (id dissolvefront) on the clip and a Picture particle clip above it. Both read ONE moving line (the front), so the picture is gone exactly where particles are born: no gap, no double image.
It switches both clips to 3D and adds a camera clip if the timeline has none. It works on video, image and text clips. Returns the particle clip.
Tune afterwards: the Dissolve Front parameters (Mode 1 sweep / 2 organic / 3 radial, Direction, Roughness, Scale, Seed, Softness, Invert, Progress keyframed 0 to 100 over the same seconds) and the Particles clip (colour is taken from the picture; size, speed, wind, lifetime as in 3).
The particle presets dust-snap, ember-burn and spark-assemble (Particles/Picture/) have shape "Picture": they need a source clip, so make them through the recipe, not with AddParticle alone.
In an effect of your own, the front is in the standard library: SpFrontMask(uv, aspect, mode, angle, rough, scale, seed, progress, soft) is 0 where the picture is still here and 1 where the line has passed (SpFrontBand is the glowing line itself).
Up to 200k particles per second and 500k alive are allowed for a Picture emitter (the presets use 40k to 60k per second). SPARKYEDIT_FX_PICTURE_PARTICLES=off draws a Picture emitter as a plain box.

3. PARTICLE PRESETS (create_particle)
-------------------------------------
{ "id": "my-sparks", "name": "My Sparks", "category": "Custom", "extends": "sparks", "settings": { ... } }
"extends" starts from an existing preset (ids such as fire, smoke, sparks, embers, snow, rain, explosion, fireworks, magic, electric, dust, fog, cloud). Only put what differs in "settings".
Setting names are not case sensitive. Unknown names are reported back and ignored. Enums are written as words ("Ring", "Outward"), colours as "#RRGGBB", switches as true / false.
Units: sizes and positions in FRAME HEIGHTS (1 = the whole height of the picture; the picture is 16 x 9), speeds in frame heights per second, forces in frame heights per second squared, times in seconds, angles in degrees (direction 0 = up, 90 = right).
Look at an existing preset by extending it and change one or two things at a time; make the preset, put it on the timeline (see below), screenshot_strip, adjust, repeat.

ALL SETTINGS (default in brackets)
  Emitter (where particles are born)
    shape [Disc]        Point | Line | Disc (= Circle) | Box | Ring | Sphere | Cone
    fill [Inside]       Inside | Surface (outline / skin only; Disc, Box, Sphere, Cone; a Ring is always Surface)
    launch [Fixed]      Fixed (along direction) | Outward (away from the shape) | Inward (towards it). Point and Line always use direction
    emitX, emitY [0.5, 0.85]   centre of the emitter, 0..1 of the picture (y 0 = top, 1 = bottom)
    emitWidth [0.15], emitHeight [0.05], emitDepth [0.05], emitTopWidth [0.3]   emitter size (Disc / Ring / Sphere: width = diameter; Box: width x height x depth (depth only in 3D); Cone: width = near end, emitTopWidth = far end (0 = point), height = length)
    confineToBox [false]  Box only: particles never leave the box (rain / snow / dust that fills a volume evenly)
    density [0]         confined Box: particles alive per cubic frame height (0 = use rate); the count follows the box size
    rate [28]           particles per second (0.1..20000)
    rateFollowsEmitter [true]   a resized emitter keeps its thickness (rate follows the area); false = rate is plain particles per second
    maxParticles [900]  hard limit of living particles
    prewarm [6]         seconds the emitter has already run when the clip starts (0 = starts empty: use for explosions / bursts)
    seed [1]            different seed = different random pattern
    scale [1]           makes size, speed, rise, wind and swirl bigger / smaller together (rain twice as big and fast = 2)
    continuous [true]   false = only bursts make particles
    burstCount [0], burstTime [0], burstInterval [1], burstRepeats [1]   a burst of burstCount particles at once, first at burstTime (seconds on the emitter clock, which starts prewarm seconds before the clip: for a burst at the start of the clip use prewarm 0), repeated burstRepeats times every burstInterval seconds
  Life and motion
    lifetime [5], lifetimeVariation [0.3]   seconds a particle lives, 0..0.95 random variation
    direction [0], spread [20]   direction in degrees; spread = how wide (360 = everywhere)
    speed [0.12], speedVariation [0.4]
    buoyancy [0.22]     upward push (negative = sinks)
    wind [0.04]         sideways air speed (negative = left)
    drag [0.9]          how fast particles lose their own speed and follow the air
    turbulence [0.09], turbulenceScale [2.6], turbulenceSpeed [0.35]   swirling air: how far it moves a particle, swirl size, swirl change speed
  Look
    sizeStart [0.05], sizeEnd [0.3], sizeVariation [0.3]   size at birth / at the end of life, in frame heights
    sizeCurve [Linear]  Linear | EaseIn | EaseOut | Pop (grows then shrinks: sparks, confetti)
    opacity [0.22]      0..1 at the most visible moment
    fadeIn [0.1], fadeOut [0.7]   fraction of the life spent fading in / out
    colorStart [#3C3C3C], colorEnd [#B0B0B0]   colour at birth and at the end
    useColorMid [false], colorMid [#FFFFFF], colorMidPosition [0.5]   a third colour on the way (fire: yellow, orange, dark red); position 0..1 of the life
    softness [0.6]      0 hard-edged puffs .. 1 very soft
    wispiness [0.8]     0 smooth discs .. 1 cloudy detail
    additive [false]    light adds up where particles overlap (fire, glow, magic)
    spin [20]           degrees per second
    startRotation [0], startRotationVariation [360], alignToMotion [false]   alignToMotion = the sprite points the way it moves (spin is then ignored)
    stretch [0]         above 0 fast particles become streaks (rain, sparks); length = 1 + stretch x speed
    quality [1]         0 draft 640x360, 1 normal 960x540, 2 high 1280x720 (use 2 for the final export)
  Pictures instead of puffs (sprites)
    texture [none]      path of a PNG / JPG / GIF used for every particle (its alpha is the shape, its colour is multiplied with the particle colour; white = its own colours)
    sheetColumns [1], sheetRows [1], sheetFrames [0 = all], sheetMode [OverLifetime] (Still | OverLifetime | Loop | Random), sheetCycles [1], sheetFps [12]   a texture cut into a sheet: flipbook smoke / fire (OverLifetime), looping animation (Loop), confetti / leaves / debris (Random)

Recipes (settings only; start from "extends")
  Rain (fills the frame):  extends rain; shape Box, emitWidth 1.8, emitHeight 1.1, confineToBox true, density 300, direction 190, speed 1.4, stretch 6, opacity 0.5, additive false
  Embers rising:           extends embers; rate 40, lifetime 4, buoyancy 0.3, colorStart #FFD35A, colorEnd #FF3A00, useColorMid true, colorMid #FF8A1F, additive true, sizeStart 0.012, sizeEnd 0.004
  Shockwave / ring blast:  shape Ring, launch Outward, continuous false, burstCount 160, prewarm 0, lifetime 1, speed 0.6, drag 3, stretch 3, colorStart #FFFFFF, colorEnd #66CCFF, additive true
  Confetti:                shape Line, emitWidth 1.2, emitY 0.05, launch Fixed, direction 180, spread 50, buoyancy -0.25, sizeCurve Pop, softness 0, wispiness 0, additive false, spin 240, burstCount 250, continuous false, prewarm 0
  Dust in a sunbeam:       extends dust; shape Box, confineToBox true, density 40, speed 0.01, turbulence 0.12, sizeStart 0.004, sizeEnd 0.006, opacity 0.5, additive true
  (These are starting points: always look at the result and adjust.)

PUTTING A PRESET ON THE TIMELINE: create_particle only makes a preset (a button in the Particles tab). To place one, run_script: var c = Sparky.Timeline.AddParticle("<preset id or name>", start: 2, duration: 4); then tune it: c.Effect("particles").Set("rate", 80). (create_particle presets show up in the PARTICLE PRESETS line of get_catalog.)
Effect parameter names are the same as the settings above, EXCEPT: opacity is "alpha", rateFollowsEmitter is "rateFollows", colorMidPosition is a PERCENT 2..98 (not 0..1), and enums are Choices (write the choice name or index). Motion and look parameters (speed, wind, size, colour, opacity, spin, stretch ...) can be keyframed; emitter, rate, lifetime, seed, quality, sheets and bursts are plain values (changing them mid-clip would make the plume jump).
Everything a picture clip has works on a Particles clip too: transform, opacity, blend mode (Screen / Add for glows), shader effects, transitions. 3D particle clouds ignore blend modes; a sprite (texture) emitter is drawn flat even in a 3D scene.


4. 3D MODELS (preview_model, create_model)
------------------------------------------
You describe an object as a list of PARTS; the tool bakes it into a .glb and imports it. Use preview_model first (pictures from 4 sides, nothing is added), then create_model with the same spec.
Axes: Y is up, the FRONT of the object faces +Z (toward the viewer), X is to the right. Units are yours; the editor scales a model by its bounding sphere, so only proportions matter.
Only base colour and opacity are drawn (no metal / roughness / glow). Lighting comes from the editor, so use clearly different colours to separate parts.

SPEC
  { "name": "Keyboard", "parts": [ part, part, ... ] }

PART (every field optional except type)
  type       box | sphere | cylinder | cone | capsule | torus | plane | extrude | lathe | sweep | mesh | group
  size       [x, y, z]  (or one number)       the box's extents / the sphere's diameters / a cylinder's [width, HEIGHT, depth]
  position   [x, y, z]  where the part's centre goes            rotation  [x, y, z] degrees       scale  [x, y, z]
  color      "#RRGGBB" | "#RRGGBBAA" | [r,g,b] (0..1) | "red" "black" "white" ...        opacity  0..1 (glass, water)
  pivot      "center" (default) | "bottom" | "top": which point of the part sits at its position (so "bottom" stands a cylinder ON the ground at its position)
  children   [ parts ]  they move, turn and scale with this part and inherit its colour (a group is just a part without geometry)
  repeat     { "count": [nx, ny, nz], "spacing": [dx, dy, dz], "center": true }   a grid of copies (87 keys = one part)
  instances  [ {"position":[..], "color":".."}, ... ]   copies of this part with some fields replaced (labelled keys, different colours)
  mirror     "x" | "y" | "z" | "xz"   the same part reflected through the plane x=0 (etc.) of its parent: do one wheel, get two
  name       free text, used in error messages
  texture    see TEXTURES          deform   see SOFT SHAPES          use   a component (see COMPONENTS)        unlit   true = ignores the lights (glow)

SHAPES
  box        size; "bevel": r rounds all edges; "topScale": [sx, sz] shrinks the top (key caps, trapezoids)
  sphere     size = diameters (an ellipsoid when they differ); "segments"
  cylinder   size = [width, height, depth]; "topScale" for a frustum; "openEnded": true for a tube without caps; "segments"
  cone       a cylinder that ends in a point
  capsule    "radius" and "length" (the whole height); a pill / limb
  torus      "radius" (ring centre to tube centre) and "tube" (tube radius), lies flat in the XZ plane
  plane      a flat sheet in XZ, size = [x, ., z]
  extrude    "points": [[x,z],[x,z],...] the outline seen from above (one closed shape, no holes, may be concave), "height": h
  lathe      "profile": [[radius, height], ...] revolved around Y: vases, bottles, wheels, glasses, chess pieces. "smooth": true (default)
  sweep      a tube along a path: "path": [[x,y,z],...] (smoothed), "radius" or "radii" (one per point), "caps": true, "segments": 12 (vines, cables, wire, legs, tails, stems)
  mesh       "positions": [x,y,z,x,y,z,...] (or [[x,y,z],...]), "indices": triangles (three per face), optional "normals", "flat": true for hard edges

TEXTURES   "texture": { "type": "wood", "colors": ["#8a5a33","#6b3f20"], "scale": 1, "rotation": 0, "seed": 1 }
  types: wood (planks + grain), stripes, checker, noise, diamond (rug), bricks, dots, image. "colors": 2 or 3 colours (defaults exist). "scale" = how often the picture repeats (2 = twice).
  "count": [nx, ny] sets stripes / checks / planks / bricks per picture. "uvMode": "world" with "tile": 2 keeps the pattern size constant in metres across parts (a floor made of several planes).
  image: { "type": "image", "file": "poster1.png" } reads a PNG / JPG from Documents\SparkyEdit\MCP Images (no folders, no ".."). Put it on a plane or a thin box (a plane faces UP: rotate it [90,0,0] to stand it on the wall, front toward +Z).
  A texture is inherited by children. A part with a texture and no colour shows the picture as it is; a colour multiplies the picture. "texture": "none" switches an inherited one off.
  Parts with the same texture share one picture. Total texture memory is capped at 32 MB.

SOFT SHAPES
  deform   on any shape: { "bend": degrees, "bendAxis": "x|y|z" (default y), "bendDir": "x|-z|...", "twist": degrees, "taper": [a, b], "noise": 0.05, "noiseScale": 3, "seed": 1 }
           cushions (a box with bevel + a little noise), blankets (a thin box with bend / noise), leaves (a plane bent), crumpled cloth. Normals follow the deformation.
  sweep    vines and cables: { "type": "sweep", "path": [[0,1,0],[0.2,0.6,0.1],[0.1,0.2,0]], "radius": 0.02 }, tapering: "radii": [0.03, 0.02, 0.005]
  blobs    cats, bears and toys: overlap spheres / capsules of different sizes (body, head, ears, tail as a sweep). Parts of one colour merge visually. "smoothNormals" is not supported.
  jitter   in "repeat": { "count": [12,1,1], "spacing": [0.06,0,0], "jitter": { "position": [0,0.01,0.01], "rotation": [0,0,3], "scale": 0.08, "colorVariation": 0.1, "seed": 7 } }
           every number is the largest change in either direction; the same seed gives the same result. Books on a shelf, leaves, clothes.

COMPONENTS (reusable parts)
  { "name": "Shelf", "components": { "book": { "type": "box", "size": [0.05,0.22,0.16], "pivot": "bottom", "bevel": 0.004 } },
    "parts": [ { "use": "book", "position": [0,0,0], "color": "#c0392b" }, { "use": "book", "position": [0.06,0,0], "color": "#2e86c1" } ] }
  A part with "use" is the component with the part's own fields laid over it. A component may use another one. "use" also works with "repeat" and "instances".

ANCHORS AND SURFACES
  preview_model / create_model print the size, the upward facing surfaces (heights where things can be put down: table top, shelf, seat) and anchors: top, bottom, center, front, back, left, right
  (middle of that side of the bounding box) plus your own: "anchors": { "mouse spot": [0.4, 0.75, 0.1] } at the top of the spec, in the model's own coordinates.

GLOW
  "unlit": true on a part (or a group, children inherit it) draws it with its plain colour / texture and no lighting or shadow: lamp bulbs, screens, string-light beads, neon.
  Put it on small parts. Combine with a bright colour; add a Light clip (see LIGHT AND CAMERA) at the same place for the light it throws.

Limits: 20,000 parts and 1.5 million triangles in total. "segments" 3..128 (default 24). Unknown field names are listed as warnings (check spelling).

HOW TO DESIGN WELL
  * Build big to small: body first, then details. Look at the 4 views; the front view shows +Z, the "right" view shows the +X side, "top" looks down.
  * Give parts different colours while designing; merge them later.
  * Rotate by degrees: a cylinder lying along X needs "rotation": [0, 0, 90].
  * Use repeat for rows and grids, instances for the odd ones out, mirror for symmetry. Never write the same part twice by hand.
  * Everything is baked per colour, so 100 keys cost almost nothing to draw.

EXAMPLE: a keyboard (case, plate, 5 rows of keys with a gap, a space bar, a cable)
{
  "name": "Keyboard",
  "parts": [
    { "name": "case",  "type": "box", "size": [16, 0.9, 6.2], "bevel": 0.25, "color": "#2b2d33", "position": [0, 0.45, 0] },
    { "name": "plate", "type": "box", "size": [15.2, 0.2, 5.4], "bevel": 0.05, "color": "#16171b", "position": [0, 0.95, 0] },
    { "name": "key rows", "type": "group", "position": [0, 1.05, -1.1],
      "repeat": { "count": [1, 1, 4], "spacing": [0, 0, 1.1] },
      "children": [
        { "name": "key", "type": "box", "size": [0.95, 0.45, 0.95], "bevel": 0.12, "topScale": [0.85, 0.85], "pivot": "bottom",
          "color": "#e9e9ee", "repeat": { "count": [14, 1, 1], "spacing": [1.05, 0, 0], "center": true } }
      ] },
    { "name": "space bar", "type": "box", "size": [6.2, 0.45, 0.95], "bevel": 0.12, "topScale": [0.9, 0.85], "color": "#e9e9ee", "position": [-1.5, 1.05, 2.2], "pivot": "bottom" },
    { "name": "accent keys", "type": "box", "size": [0.95, 0.45, 0.95], "bevel": 0.12, "color": "#e4572e", "pivot": "bottom",
      "instances": [ { "position": [7.0, 1.05, -1.1] }, { "position": [7.0, 1.05, 0.0] } ] },
    { "name": "cable", "type": "cylinder", "size": [0.3, 3, 0.3], "color": "#111", "rotation": [90, 0, 0], "position": [0, 0.5, -4.6] }
  ]
}
Note "repeat" on a group copies the whole group (all its children): here the row of 14 keys is copied into 4 rows.

EXAMPLE: a wine glass (lathe)
{ "name": "Glass", "parts": [ { "type": "lathe", "color": "#cfe8ff", "opacity": 0.45,
  "profile": [[0,0],[1.2,0],[1.2,0.1],[0.1,0.2],[0.1,2.2],[0.9,2.6],[1.1,3.6],[1.0,3.6],[0.8,2.7],[0,2.4]] } ] }

AFTER create_model
  var m = Sparky.Assets.Find("Keyboard");   var clip = Sparky.Timeline.AddClip(m, track: 1, start: 0);   // stills and 3D default to 5 s
  then clip.SetPosition / SetScale / SetRotation, and screenshot_frame to check. A model asset can be used on many clips.
  Calling create_model again with the same name replaces it when no clip uses it; otherwise the new one gets a number after its name.
  For more than a couple of models use build_scene instead (next section): it places things in metres.


5. SCENES (build_scene, scene_report)
-------------------------------------
UNITS. One unit of a model is ONE METRE. The frame is 5 metres tall at the middle (z = 0); a model at scale 1 keeps its natural size. Design objects at real size: a desk 1.4 wide, 0.75 high.
Scene coordinates: x right, y UP, z toward the viewer, in metres; 0,0,0 is the middle of the frame. Put the floor at y = 0 and things stand on it ("anchor": "bottom").
(Inside the editor the clip's Position is in percent of the canvas and y points down; build_scene converts, run_script users see those raw numbers. scene_report converts back to metres.)

build_scene
  { "name": "Desk scene",
    "models": { "book": { "name": "Book", "parts": [ { "type": "box", "size": [0.05,0.22,0.16], "pivot": "bottom", "color": "#c0392b" } ] } },
    "items": [
      { "name": "desk",  "model": { <spec of the desk> }, "position": [0, 0, 0] },
      { "name": "book1", "model": "book", "position": [-0.5, 0.75, 0.1], "rotation": [0, 20, 0] },
      { "name": "lamp",  "model": "Lamp",  "position": [0.6, 0.75, -0.1], "scale": 1.2 } ] }
  "model": a spec object, the name of a model asset that already exists, or a key of the top level "models" (built once, reused). Same spec twice = built once.
  "position": where the model's "anchor" goes (default "bottom": the middle of its underside). "rotation": degrees [x, y, z]. "scale": 1 = natural size, or [x, y, z].
  "track" (default: each item gets its own track), "start", "duration" (default 0 and 10 seconds; set both at top level to change the default).
  The whole call is ONE undo step and is rolled back when a clip cannot be placed. (Model files stay in the asset panel.)
  Sit one thing on another: use the surface height from the first model's report (desk top at y = 0.75) as the y of the object, with "anchor": "bottom".
  A scene needs a Camera clip: there is no default camera, so without one the 3D models, the Sky and everything 3D are not in the picture (only 2D clips are). Add the camera (next section) first.

scene_report  ({ "floor_y": 0, "tolerance": 0.02 })
  Lists every model clip with centre, size, y range, rotation and scale in metres, then FLOATING (bottom above the floor with nothing under it; wall items and hanging lamps are expected), SUNK (below the floor)
  and OVERLAP (boxes that interpenetrate; a book standing in a shelf will show, a book lying on a desk must not). Fix by changing the item's position and calling build_scene again (undo first, or delete the clips).


6. LIGHT AND CAMERA (run_script)
--------------------------------
Camera (required for anything 3D: it is what captures the scene): add a Camera clip, e.g. switch it to orthographic and turn it for an isometric view:
  var cam = Sparky.Timeline.AddShape("Camera", start: 0, duration: 10);
  cam.Effect("camera").Set("projection", "Orthographic");
  Depth of field (perspective camera): cam.Effect("camera").Set("dof", true).Set("focusDistance", 5).Set("blurAmount", 40);  // focusDistance in metres from the camera, blurAmount 0..100 (the blur of what is out of focus; near objects blur too). Keyframe focusDistance for a rack focus.
  cam.Effect("transform").Set("rotation", 35.264, -45, 0);      // looks down 35 degrees, turned 45 degrees (true isometric); try 30 and 45 for a softer look
  cam.Effect("transform").Set("position", 0, 0, 0);               // X / Y in percent of the canvas move the view; Z moves it away (+) or into the scene (-)
  The Camera clip sits where the default camera is and turns around the middle of the frame (0,0,0 = the scene's floor centre at y = 0 lies slightly below the middle: move Position Y to centre the room).
  Check the sign of the turn with one screenshot_frame; if the room is mirrored, use +45. Scale the whole room with its models' "scale", or build it smaller.
Sun (window light):  var sun = Sparky.Timeline.AddShape("Sun", start: 0, duration: 10);  sun.Effect("light").Set("color", "#ffd9a0").Set("intensity", 120);  sun.SetRotation(40, -30, 0);
Lamp / string lights: var l = Sparky.Timeline.AddShape("Light", 0, 10);  l.SetPosition(x, y, z);  l.Effect("light").Set("color", "#ffb060").Set("intensity", 150).Set("range", 3);
  (a Light's Position is in the clip's own units: percent / z units, see the units note above; place it on the lamp with the numbers scene_report shows after converting, or by trial with screenshot_frame.)
  Shadows are ray traced: the first Sun with "castShadows" on and each Light with it on cast them; many Lights cost time, give string lights "castShadows" false.
Mood: a create_effect colour grade (warm tint, lifted blacks, vignette) on an adjustment layer over everything, plus particles "dust" / "fireflies" for the sunbeam.
Background: a dark solid / gradient layer on track 0, or an open-box room shell: a floor box, two wall boxes (thin, with bevel) and a skirting, all built with build_scene.

7. 2D PICTURES (preview_image, create_image)
--------------------------------------------
You describe a picture as LAYERS drawn from the first to the last (the last is on top). preview_image shows it (nothing is added), create_image saves a PNG (with transparency) in Documents\SparkyEdit\MCP Images,
imports it into the Assets panel and, with "place", puts it on the timeline. The saved file can also be a 3D texture: "texture": { "type": "image", "file": "Badge.png" }.
Same description = same picture. Loop: preview_image, look, fix, repeat; then create_image with the same spec.

{ "name": "Badge", "width": 512, "height": 512, "background": "transparent",
  "defs": { "dot": { "type": "circle", "r": 6, "fill": "#ffffff" } },
  "layers": [ ...layers... ] }
  width / height 8..4096 (default 1024). background: a colour, a gradient or "transparent" (default). defs: named layers you reuse with { "use": "dot", "x": 100, "y": 80 } (your own settings win).

COORDINATES: pixels, (0,0) = top left, x right, y DOWN. A shape sits with its CENTRE at x / y (default: the middle of the picture). rotation = degrees clockwise (around the centre), scale = 1 or [sx, sy].
line / polygon with "points" / polyline / path use ABSOLUTE pixel points (x / y, when given, move them as a whole). So a nicely centred layout is: centre things on 256,256 in a 512 picture and use symmetric numbers.

COLOURS: "#RGB", "#RRGGBB", "#RRGGBBAA" (alpha LAST, like CSS), "rgba(255,120,0,0.5)", [r,g,b] / [r,g,b,a] with 0-255, or a basic name (white, black, red, green, blue, yellow, orange, purple, pink, gray, brown, cyan, teal, gold, navy, lime, transparent).

LAYER TYPES (all take: x, y, rotation, scale, opacity, blend, blur, shadow, glow, name, visible, repeat, use)
  rect       w, h (or size), corner: radius of the rounded corners
  circle     r        ellipse   rx, ry (or w, h)
  ring       r (outer), thickness (or inner)       a donut / outline circle; fill it
  arc        r, start (degrees, 0 = straight up, clockwise), sweep (degrees), thickness (a thick band: fill it) or none (a line: use stroke with round ends = progress ring), pie: true (a pie slice)
  polygon    sides (3 = triangle, 6 = hexagon ...), r      or   points: [[x, y], ...]
  star       points, r (outer), innerRatio (0.45) or inner (px)           corner rounds the points of polygon / star / path / arrow
  heart      w                arrow   w (length), h (head height), thickness, head (head length); points right, turn it with rotation
  line       x1, y1, x2, y2, width (default 4), color (strokes only, round ends)
  polyline   points, closed (false), smooth: true makes a smooth curve through the points (hills, waves, leaves, blobs: use "polygon" + smooth for a closed blob)
  path       d: "M10 80 C 40 10, 65 10, 95 80 S 150 150, 180 80"   (SVG path data) or points
  text       text ("\n" = new line), size (px), font (default Segoe UI), bold, italic, weight (100-900), align (left / center / right; x is the left / middle / right edge), valign (top / middle / bottom; y likewise),
             lineHeight (1.2), letterSpacing (px), maxWidth (wraps at spaces), color / fill (a colour or gradient), stroke (an outline: it grows OUTWARD by strokeWidth px)
  image      file: "name.png" from the MCP Images folder, w and / or h (aspect kept), fit: contain / cover / stretch, corner, tint
  group      children: [ layers ]. The group's x, y, rotation, scale, opacity, blur, shadow, blend act on all children together; children use the group's centre as (0,0).

FILL, STROKE
  "fill": "#ff5a36"  or a gradient or a pattern. "fill": "none" or leaving it out when there is a "stroke" gives an outline.
  gradients are measured on the layer's own box:
    { "type": "linear", "angle": 90, "colors": ["#ffd35a", "#e8890c"] }      angle 0 = left to right, 90 = top to bottom, 45 = down-right. Or "stops": [[0, "#fff"], [0.6, "#6cf"], [1, "#136"]]
    { "type": "radial", "center": [0.5, 0.35], "radius": 0.6, "colors": ["#fff", "#4af", "#013"] }
    { "type": "sweep", "colors": ["#f00", "#ff0", "#0f0", "#0ff", "#00f", "#f0f", "#f00"] }
    { "type": "stripes" | "dots" | "checker" | "grid", "color": "#ffffff33", "color2": "#00000000", "size": 16, "angle": 45 }   patterns tile over the layer
  "stroke": "#ffffff", "strokeWidth": 6  (centred on the edge)  or  "stroke": { "color": "#fff", "width": 6, "dash": [12, 8], "cap": "round", "join": "round" }  (the colour may be a gradient too)

EFFECTS (any layer or group)
  "shadow": { "x": 0, "y": 10, "blur": 24, "color": "#00000080" }  (or a list of them for layered shadows)       "glow": { "color": "#66ccff", "blur": 30, "strength": 2 }
  "blur": 8 (px, blurs the whole layer, e.g. a soft light spot, a frosted look when over something)    "opacity": 0.5 (or 50)
  "blend": normal, multiply, screen, overlay, add, darken, lighten, softlight, hardlight, colordodge, colorburn, difference, exclusion, erase (cuts a hole through everything below inside the group it is in)
  Tip: to cut a hole or mask, put the layers in a group and add an "erase" layer on top of them inside the same group.

REPEAT: { "repeat": { "count": 8, "dx": 60, "dy": 0, "rotate": 0, "scale": 1, "opacity": 1 } } draws the layer count times; each copy is moved by dx, dy, turned by rotate degrees, scaled and faded by the factors, compounding.
  Around a circle: "repeat": { "count": 12, "radius": 180, "start": 0, "arc": 360, "face": true }  (copies placed on a circle around the layer's x, y; face: true turns each one outward, like clock ticks or sunrays).
  A grid: "repeat": { "cols": 6, "rows": 4, "dx": 80, "dy": 80 }.

RECIPES
  Badge:     circle r 200 with a radial gradient + a ring r 200 thickness 14 in a darker colour + a star + text with "stroke" + "shadow": { "y": 12, "blur": 24 } on the circle.
  Lower third (video title bar, 1920 x 300): rect w 1500 h 120 corner 12 with a linear gradient and "shadow"; a thin accent rect on its left; text align "left" x at the bar's left + 40 (name, bold 56) and a smaller line under it.
  Soft background: rect covering the picture with a linear gradient, then 3 big circles with "blur": 120 and low opacity in other colours, plus "dots" pattern rect at opacity 0.08 for texture.
  Sunburst: { "type": "group", "repeat": { "count": 24, "rotate": 15 }, "children": [ { "type": "line", "x1": 0, "y1": 0, "x2": 0, "y2": -250, "width": 6, "color": "#ffffff55" } ] }  (a group turns around its x, y = the picture's middle by default).
  Icon: a rounded rect "corner": 112 in a gradient + one white shape on top (path "d" or star / heart / arrow) with a soft shadow.
  Always check in preview_image that nothing is cut off at the edges, text is readable (contrast!) and shadows are soft (blur 16-40, alpha 0.2-0.5).

AFTER create_image
  "place": { "x": 50, "y": 50, "width": 30, "track": 1, "start": 0, "duration": 5 } puts it on the timeline in the same call (x, y = the picture's centre in percent of the frame from the top left; width / height = size in percent of the frame;
  "rotation": degrees, "opacity": 0-100). It is ONE undo step. For several pictures call create_image several times (each with its own place), then screenshot_frame to check.
  The same name again replaces the picture when no clip uses it; otherwise the new one gets a number after its name.
  Animate afterwards with run_script like any clip (keyframes on position, scale, rotation, opacity, FadeIn / FadeOut).
  For big pictures (above 1536 px) the preview is smaller than the saved file; the text says so.

8. HTML -> TRANSPARENT PICTURE (preview_html, create_html_image)
---------------------------------------------------------------
Write ordinary HTML + CSS; a headless Edge / Chrome draws it on a TRANSPARENT page and the result is a PNG, imported like create_image (same "place", same asset panel, same replace-or-number rule for the name).
Use it when CSS is easier than the layer language of section 7: styled and wrapped text, flexbox / grid layouts, UI cards, lower thirds, badges, chat bubbles, tables, emoji, installed fonts (install_font first, then font-family: 'Name'),
gradients (linear, radial, conic), border-radius, box-shadow, text-shadow, filter: blur() / drop-shadow(), backdrop shapes, clip-path, mask-image, mix-blend-mode, inline <svg>.
preview_html shows it on a checker board and adds nothing; create_html_image saves it. Loop: preview_html, look, fix, repeat; then create_html_image with the same arguments plus "name" (and "place").

  { "html": "<style>.badge{display:inline-flex;align-items:center;gap:12px;padding:18px 36px;border-radius:999px;background:linear-gradient(135deg,#ff7a45,#e8350c);color:#fff;font:800 56px 'Segoe UI';box-shadow:0 12px 32px #0008}</style><div class='badge'>🔥 LIVE</div>",
    "padding": 24, "scale": 2, "name": "Live badge", "place": { "x": 85, "y": 10, "width": 14 } }

THE PAGE: the margin is 0 and the background is transparent: do NOT paint html / body unless you want an opaque picture. "html" may be a fragment (a <style> block + elements) or a whole document.
SIZE: "width" (default 1024) is the layout width, i.e. what 100% and vw mean; the height follows the content (or pass "height" when you use vh / height: 100%). Then the picture is CROPPED to what is drawn (trim: true, the default),
  shadows and glows included, so a badge comes out as exactly a badge. "padding" adds a transparent margin. Use "trim": false for a full canvas, e.g. a 1920 x 1080 overlay with things at fixed positions (width 1920, height 1080, position: absolute).
  "selector": "#card" crops to that element's box instead (shadows outside the box are cut: add "padding"). "scale": 2 gives twice the pixels; use it when the picture will be shown large (the result is up to 4096 px per side).
ANIMATION: scripts never run, but CSS animations / transitions do exist: "freeze_at": 0.5 pauses all of them at 0.5 s. To get frames, call create_html_image once per time with a different name.
PICTURES: no network. Embed pictures as data: URIs, or use mcp-image:Name.png (a file in Documents\\SparkyEdit\\MCP Images, e.g. made by create_image / create_html_image; spaces as %20), anywhere a URL is allowed:
  <img src="mcp-image:Badge.png"> or background: url(mcp-image:Badge.png). Fonts: only installed families (search_fonts / install_font / list_text_fonts); @font-face with url() and @import are blocked.
NOT AVAILABLE: <script>, iframes, fetch, external stylesheets / fonts / images, links to files. The tool says what was blocked in a Warning line.
CHECK in preview_html: the content is not cut off (a Warning says when it is wider / taller than the layout), text is readable, shadows are soft, and nothing is drawn in a colour the same as the video behind it.
TIPS: display: inline-flex / width: fit-content keeps a box as wide as its content; text-wrap: balance for titles; -webkit-text-stroke: 2px #000 for outlined text; background-clip: text with color: transparent for gradient text;
  box-shadow with several comma-separated layers for soft, realistic shadows; filter: drop-shadow follows transparent shapes (use it on PNG-like shapes, clip-path and svg), box-shadow follows the box.
""";

    /// <summary>Where the generated list of the standard library goes (section 2b).</summary>
    private const string StdMarker = "@@SPARKY_STD_API@@";
    private const string TexMarker = "@@SPARKY_TEX_API@@";

    /// <summary>The guide: the text above with the STANDARD LIBRARY list (section 2b) filled in from SparkyStd.hlsl (<see cref="SparkyStdApi"/>), so the list can never drift from the code. Built once.</summary>
    public static string Text { get; } = Base.Replace(StdMarker, SparkyStdApi.GuideSection(), StringComparison.Ordinal).Replace(TexMarker, SparkyStdApi.TexGuideSection(), StringComparison.Ordinal);
}
