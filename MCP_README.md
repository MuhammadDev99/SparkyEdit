# SparkyEdit MCP server

Lets an AI client edit the open project and look at the result. Enabled by default.

## Install
Copy the contents of this zip over your source tree (it adds `Features/Mcp/`, `tools/`, and a 3-line change to `App.cs`), then build.
Nothing else changes: it uses Newtonsoft.Json and `System.Net.HttpListener`, both already available.

## Run
    SparkyEdit.exe                       MCP server + input tools enabled by default on http://127.0.0.1:47600/mcp (Simple 10-tool mode)
    SparkyEdit.exe --mcp-mode=full       expose all 54 legacy granular tools (or SPARKY_MCP_MODE=full)
    SparkyEdit.exe --mcp-allow-code      enable opt-in Python/Node clip scripts (or SPARKY_MCP_ALLOW_CODE=1)
    SparkyEdit.exe --no-mcp              disable the MCP server
    SparkyEdit.exe --no-mcp-input        disable mouse / keyboard tools
    --mcp-port=N                         another port
    SPARKY_MCP_TOKEN=secret              (environment) require "Authorization: Bearer secret"

### Simple Mode (default — 10 generic tools)
By default SparkyEdit exposes 11 generic, file-first tools (`state`, `import`, `place`, `preview`, `listen`, `create_visual`, `create_audio`, `script`, `roto`, `undo`, `export`). AI agents get `projectDir` from `state`, write real C++/Python/Rust/Node/HLSL/GLSL/FFmpeg generators directly into `<projectDir>/gen/` or `<projectDir>/fx/`, and use `import` to load or hot-reload media and shaders in-place. Pass `--mcp-mode=full` to expose every granular tool below.

Environment variables work too: SPARKY_MCP=0, SPARKY_MCP_PORT, SPARKY_MCP_INPUT=0.
A project must be open in the editor (the startup window has to be passed first).

## Connect
Claude Code (talks to the editor directly):

    claude mcp add --transport http sparkyedit http://127.0.0.1:47600/mcp

Claude Desktop (stdio, through the bridge; Python 3, standard library only), in claude_desktop_config.json:

    { "mcpServers": { "sparkyedit": { "command": "python", "args": ["C:\\path\\to\\tools\\mcp_bridge.py"] } } }

Check it: `python tools/mcp_smoke_test.py` (add `--edit` to also run a script, screenshot it and undo it).

## Tools
| Tool | What it does |
|---|---|
| get_state | project open?, name, unsaved changes, size, fps, duration, playhead, undo/redo, export running |
| describe_project / get_catalog / get_script_guide | what is in the project / what can be used by name / the scripting API guide AND the production playbook (all tools grouped, order of work, motion and sound quality rules, how to check every edit, recipes, what scripts cannot do). The AI should read all of it before starting a video |
| run_script | **the editing tool**: one C# script against the editor's own `Sparky` API. One undo step, rolled back whole on any error, errors name the line. Optional `preview_at` returns a picture of the result |
| history | undo / redo |
| playback | play, pause, seek, step, go to start / end |
| screenshot_frame | the video at a time, rendered like an export (project resolution, no editor UI). Does not move the playhead |
| screenshot_strip | several frames in ONE picture, each labelled with its time (`start` / `end` / `n`, or exact `times`; up to 16). Check an animation, a cut or a transition in one call |
| motion_report | position, scale, rotation and opacity of every visual clip over time, read from the keyframes (no rendering). Flags STATIC, INVISIBLE, OFFSCREEN / CLIPPED clips and TEXT_OVERLAP. Text sizes are estimated |
| blend modes | no separate tool: `run_script` with `clip.SetBlendMode("Screen")` (23 modes, 2D and 3D clips), the same value is `Opacity > Blend Mode` in the Effect Controls; `get_catalog` lists the modes; `create_image` / `create_html_image` / AI image `place` accept `"blend_mode": "Multiply"` |
| analyze_audio | tempo, every beat time, bar starts, strong hits, loudness over time and section changes of the timeline's audio (`start`, `end`, `min_bpm`, `max_bpm`, `beats_per_bar`, `markers: beats / bars`). Confidence under 0.4 means no steady beat. Also on scripts as `Sparky.Audio.Beats()` |
| listen | HEAR the project: the timeline mix, a range, the work area, or single clips solo (`source`, `clip_ids` up to 8, `start`, `end`, `max_seconds`, `quality` speech / full). Returns audio plus the saved 48 kHz WAV path |
| screenshot_window / list_windows | the editor's panels and dialogs as a person sees them (PrintWindow, falls back to a screen copy when the video area is black) |
| save_project / open_project / new_project | refused while there are unsaved changes or a dialog would appear (nobody could answer it) |
| export_video | start / status / cancel; files go to `Documents\SparkyEdit\MCP Exports` |
| mouse_click, mouse_drag, mouse_scroll, key_press, type_text | only with `--mcp-input`; coordinates are pixels inside an editor window |

## Safety
- Loopback only; requests with a non-loopback Host or Origin are refused (DNS rebinding), and the body must be `application/json`, so a web page cannot drive it. Optional bearer token.
- Scripts keep the existing guard rail (no files, processes, network or editor internals). Export file names are sanitised and the folder is fixed.
- Input tools only act after the editor really has the focus; Alt+F4 is refused; they never touch other programs' windows.

## What an AI cannot do through MCP (and the documented workaround)
- Roto / smart brush, the Record panel, the speed-curve editor, masks on built-in effects: panel-only, no script call. The guides tell the AI to use the hands tools or to tell the user, and never to pretend. (Particles, adjustment layers, nesting, part-of-text styling, masks on shader effects and shared transforms are scriptable: `AddParticle`, `AddAdjustment`, `Nest`/`UnNest`, `StyleText`, `mask.*`, `Sparky.SharedTransforms`; the viewer's "Edit group" handle is panel-only.)
- Use a font installed in the same session (the Text tool lists fonts at start; restart SparkyEdit).
- Choose export folders or read arbitrary files (fixed folders; `Sparky.Assets.Import(path)` for user files).
If you add a script API or tool for any of these, add it to `Features/Panels/ScriptPanel/Docs/ScriptGuide.md` (and `ScriptGuide.cs`, same text) and to `Features/Mcp/McpGuide.cs`.

## Where the AI's documentation lives (edit these, not only this file)
| What the AI reads | Source file |
|---|---|
| server `Instructions` (the map of tool groups and the work loop) | `Features/Mcp/McpServer.cs` |
| every tool's description and schema | `Features/Mcp/Mcp*.cs` (the `Add` / `AddExternal` calls) |
| `get_script_guide` = MCP header + API reference + playbook | `Features/Mcp/McpGuide.cs` + `Features/Panels/ScriptPanel/Docs/ScriptGuide.md` / `.cs` (the in-app assistant uses ScriptGuide alone; keep .md and .cs identical) |
| `get_creator_guide` | `Features/Mcp/Creator/CreatorGuide.cs` |
| `get_catalog` | generated from the code (`Describer.cs`), always current |
This README is for people; the AI never sees it. When you add a tool, also add it to the tool map in `McpServer.Instructions` and the table in `McpGuide.cs`.

## Not verified yet
This was written without a .NET toolchain, so **it has not been compiled or run against the editor**. The Python tools were tested against a protocol stub. Expect to fix a few compile errors on the first build, and please check:
1. `screenshot_frame` while the timeline is playing (it shares the render thread with playback).
2. `run_script` while the Script panel's own run is active: both use the global undo transaction, so don't run both at once.
3. `screenshot_window` on the viewer area (the D3D surface may need `method: "screen"`).

## Creator tools (make new things on the fly)
| Tool | What it does |
|---|---|
| get_creator_guide | the manual: HLSL contract for effects and transitions, particle settings, the 3D model description language with a keyboard example. Read it first |
| create_effect | HLSL -> a new card in the Effects panel (saved in `%AppData%\SparkyEdit\Effects\AI`), compiled by the real renderer, returns a 3-frame preview or the compile error |
| create_transition | the same for transitions (`%AppData%\SparkyEdit\Transitions\AI`), 5-frame preview |
| preview_effect / preview_transition | the same HLSL drawn but NOT kept: up to 24 moments, on a portrait / city / cut-out / image asset / clip of the project, with your own parameter values, optional `compare` rows of built-in looks; the reply adds the shader kind, a cost hint and an animation check. `create_*` accept the same `preview` argument |
| list_effect_textures | the image sets an effect or transition can read (light leaks, film burns, dust, grain, lens dirt, bokeh, noise, blue noise, LUTs) with a contact sheet; `folder` shows every image of one set. Use them with the `textures` argument of `create_effect` / `create_transition` / `preview_*` (`builtin:<set>`, `asset:<name>`, `image:<name>`, `file:<absolute path>`; copies live in `%AppData%\SparkyEdit\Effects\AI\<id>`) |
| create_particle | a preset file in `%AppData%\SparkyEdit\Particles\AI`, optionally `extends` an existing one |
| preview_model | JSON description -> pictures from 4 sides, nothing is added |
| create_model | the same description -> a .glb in `Documents\SparkyEdit\MCP Models`, imported into the Assets panel as a normal 3D model |
| build_scene | many models (specs, existing assets or a `models` library) placed in metres in one call, one undo step, rolled back on error |
| scene_report | the 3D clips read back in metres; flags floating, sunken and overlapping models |
| get_skeleton | bone hierarchy, exact bone names, `b0..b127` keys, rest positions and rest-axis directions of a rigged 3D model (`clip_id` or `asset`) |
| preview_pose | renders a rigged 3D model in a test pose (or a clip's pose at `time`) from 4 angles without modifying the timeline |
| check_z_fighting | checks a 3D model (`clip_id` or `asset`) for coplanar/overlapping Z-fighting triangles and returns a multi-angle image with Z-fighting highlighted in red |
| preview_image | JSON description of a 2D picture (shapes, text, gradients, patterns, strokes, shadows, glow, blur, blend modes, defs, repeat) -> the picture, nothing is added |
| create_image | the same description -> a transparent PNG in `Documents\SparkyEdit\MCP Images`, imported as an image asset, optionally placed on the timeline in the same call (`place`: position / size in percent of the frame). The PNG can also be a 3D texture |
| preview_html | HTML + CSS -> the picture on a transparent page (drawn by headless Edge / Chrome; no scripts, no network; cropped to what is drawn by default), nothing is added |
| create_html_image | the same -> a transparent PNG in `Documents\SparkyEdit\MCP Images`, imported as an image asset, optionally placed on the timeline in the same call (`place`). Earlier pictures can be used inside the HTML as `mcp-image:Name.png` |
| sketchfab_search | search Sketchfab for downloadable 3D models (public, no token). Returns uid, name, author, triangles, likes and the preview pictures of the first results, so the AI can see them. `more: true` = next page |
| sketchfab_download | downloads one model by uid (needs the user's Sketchfab API token in Settings; the AI never sees it), imports it into the Assets panel as a normal 3D model, and returns pictures from 4 sides, size, triangles, **license** and a credit line. Refuses models over `max_triangles` (default 200k) unless `allow_heavy` |
| web_image_search | searches Bing Images, DuckDuckGo Images, or GIFs (GIPHY) with optional `filter` (`all`/`transparent`/`photo`/`clipart`) and returns numbered **4×4 contact sheets** (16 images per sheet) so the AI can visually pick the right one. `more: true` = next page |
| web_image_add | downloads an image or animated GIF by `#index` / `id` from `web_image_search` (or direct `url`), imports it into Assets (`.gif` as looping `VideoAsset`), and optionally places it on the timeline (`place: { track, start, duration, x, y, scale, ... }`) |
| preview_model_asset | pictures (3/4, front, right, top, or your own angles) of any 3D model already in the Assets panel |
| list_tts_voices | lists built-in IndexTTS-2.5 speaker reference WAVs, emotion reference WAVs, emotion presets, and slider dimensions |
| generate_speech | synthesizes expressive speech via IndexTTS-2.5 on GPU (`voice`, `lang`, `duration_factor`, `emo_mode` / `emo_preset` / `emo_vector` / `emo_text` / `emo_audio`), imports into Assets, optionally places on the timeline (`place`) |
| design_voice | invents a NEW speaker voice from a natural-language description (Qwen3-TTS VoiceDesign, GPU), saves a WAV into the TTS folder and imports it into Assets; pass it as `voice` to `generate_speech` |
| generate_ai_image | photographic / artistic image from a prompt (Krea-2-Turbo, local GPU, 256-1536 px, 2-8 steps, about 10 s), imported into Assets, optionally placed on the timeline (`place`: track, start, duration, x, y, width, blend_mode) |
| transcribe_audio | transcribes timeline clips, ranges (`timeline`, `in_out`, `clip`), or audio files (`file`) via Qwen3-ASR + ForcedAligner (+ optional MossFormer2 2-speaker overlap separation) with word timestamps and optional `create_text_clips` creating standard `TextAsset` + `ClipType.Text` clips |

Like the rest of the server this has **not been compiled** (no .NET toolchain was available): expect a few compile errors on the first build.

## Font tools (the Fonts tab)
| Tool | What it does |
|---|---|
| search_fonts | the Google Fonts families that can be installed (id, family, category, variable, `installed`, `inTextTool`), filtered by `query`, `category`, `installed_only` |
| install_font | downloads the complete TTF files from the Google Fonts repository and installs the family for the current Windows user (no admin rights); waits until done. The Text tool lists fonts at start, so restart SparkyEdit before choosing it there |
| remove_font | removes a family installed through SparkyEdit (only the files it put there itself) |
| list_text_fonts | the families the Text tool can use now, with the index a text clip's Font parameter holds |
| show_fonts_panel | brings the Fonts tab to the front (optionally with a search), so `screenshot_window` shows it |

No API key is needed: the list comes from Fontsource, the files from github.com/google/fonts (about 60 anonymous requests per hour). Not compiled either.

## HTML pictures (preview_html, create_html_image)
Needs Microsoft Edge (part of Windows 10 / 11) or Google Chrome; set `SPARKY_BROWSER` to the full path of `msedge.exe` / `chrome.exe` to use another one. No NuGet package and no window: a throw-away headless browser is started per call (about a second), driven over its DevTools WebSocket on loopback, and killed afterwards.
The AI's HTML is treated as untrusted: it runs with no scripts (Content-Security-Policy), every request goes to a dead proxy loopback included (the MCP server is on loopback), a DevTools request filter fails everything except `data:`, and the page is injected into `about:blank`, so it cannot navigate to `file://`. Pictures come in as `data:` URIs or `mcp-image:Name.png` (only files from the MCP Images folder).
Not compiled or run, like the rest of this server: expect to fix a few compile errors, and check `--headless=new` on your Edge version.
