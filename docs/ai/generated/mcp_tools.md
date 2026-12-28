# MCP tools (generated)

Every tool the editor's MCP server (`Features/Mcp/`, http://127.0.0.1:47600/mcp) registers. Default `--mcp-mode=simple` registers the generic tools from `SimpleMcpTools.cs`; `--mcp-mode=full` registers the legacy tools (`Add` is called inside `McpTools.cs`, `AddExternal` is the internal wrapper the other `Mcp*.cs` files use to register into the same table). Full schemas are in the registration calls themselves; the AI-facing manuals are `McpGuide.cs`, `Creator/CreatorGuide.cs` and `Features/Panels/ScriptPanel/Docs/ScriptGuide.md`.

## Simple-mode tools (`--mcp-mode=simple`, default) — 14 tools

| tool | registered at | description (first sentence) |
|---|---|---|
| `create_audio` | `Features/Mcp/Simple/SimpleMcpTools.cs:120` | Generate or transcribe audio. |
| `create_visual` | `Features/Mcp/Simple/SimpleMcpTools.cs:80` | Universal visual generator. |
| `cut_ranges` | `Features/Mcp/Simple/SimpleMcpTools.cs:145` | Remove time ranges (ums, fumbles) from all tracks and close the holes, in sync, one undo step. |
| `export` | `Features/Mcp/Simple/SimpleMcpTools.cs:268` | Save the project, render the final video (Documents\SparkyEdit\MCP Exports), or capture an offscreen UI video. |
| `import` | `Features/Mcp/Simple/SimpleMcpTools.cs:45` | Load or hot-reload any file from your project folder (or absolute path) into SparkyEdit. |
| `listen` | `Features/Mcp/Simple/SimpleMcpTools.cs:208` | Hear the timeline audio (or solo clips) as WAV, plus optional tempo/beat analysis. |
| `place` | `Features/Mcp/Simple/SimpleMcpTools.cs:62` | Declarative JSON timeline editor (1 atomic undo step). |
| `preview` | `Features/Mcp/Simple/SimpleMcpTools.cs:181` | Your eyes and sandbox. |
| `roto` | `Features/Mcp/Simple/SimpleMcpTools.cs:240` | Run SparkyEdit's native AI rotoscoping (SAM-MT / Smart Brush) directly on a timeline Video or Image clip, creating a native Rotoscope (fx.__roto) cutout and (for videos) a saved RotoAsset card. |
| `script` | `Features/Mcp/Simple/SimpleMcpTools.cs:226` | Optional C# escape hatch (Sparky API, 1 undo step) or on-demand reference docs via help='script'\|'creator'\|'catalog'. |
| `speech_edit` | `Features/Mcp/Simple/SimpleMcpTools.cs:159` | Source-cached boolean-toggle speech editing (no re-transcription on edits). |
| `state` | `Features/Mcp/Simple/SimpleMcpTools.cs:33` | Inspect the open project in one call: projectDir (your unrestricted workspace folder), canvas size, fps, duration, playhead, tracks, clips, assets, and optional audio beats. |
| `track` | `Features/Mcp/Simple/SimpleMcpTools.cs:245` | Run SparkyEdit's native AI rotoscoping (SAM-MT / Smart Brush) directly on a timeline Video or Image clip, creating a native Rotoscope (fx.__roto) cutout and (for videos) a saved RotoAsset card. |
| `undo` | `Features/Mcp/Simple/SimpleMcpTools.cs:250` | Undo or redo timeline edits (1 call = 1 step). |

## Full-mode tools (`--mcp-mode=full`) — 60 tools found

| tool | registered at | via | description (first sentence) |
|---|---|---|---|
| `analyze_audio` | `Features/Mcp/McpBeats.cs:27` | AddExternal | Listens to the timeline's audio and returns its RHYTHM as numbers: tempo (BPM) with a confidence, every beat time, the first beat of each bar (a guess), strong hits that are not on the beat, the loudness over time (digit |
| `build_scene` | `Features/Mcp/McpScene.cs:40` | AddExternal | Builds a whole 3D scene in one call and puts it on the timeline as ONE undo step (rolled back completely when anything fails). |
| `check_z_fighting` | `Features/Mcp/McpZFighting.cs:29` | AddExternal | Checks a 3D model (by asset name/id or clip_id) for Z-fighting (coplanar or near-depth overlapping triangles from different parts) and returns a multi-angle picture with Z-fighting pixels highlighted in BRIGHT RED over a |
| `create_effect` | `Features/Mcp/McpCreate.cs:51` | AddExternal | Makes a NEW picture effect from HLSL and adds it to the Effects panel (kept for next time, usable on any clip with clip.Effect(" ").Set(...) in run_script). |
| `create_html_image` | `Features/Mcp/McpImage.cs:53` | AddExternal | Draws HTML + CSS to a transparent PNG (same as preview_html), saves it in Documents\SparkyEdit\MCP Images, imports it into the asset panel as a normal image and optionally puts it on the timeline in the same call with "p |
| `create_image` | `Features/Mcp/McpImage.cs:39` | AddExternal | Draws a 2D picture from a JSON description (same as preview_image), saves it as a PNG with transparency in Documents\SparkyEdit\MCP Images, imports it into the asset panel as a normal image and optionally puts it on the  |
| `create_model` | `Features/Mcp/McpCreate.cs:111` | AddExternal | Builds a 3D model from a JSON description and adds it to the project's asset panel as a normal 3D model (a file in Documents\SparkyEdit\MCP Models). |
| `create_particle` | `Features/Mcp/McpCreate.cs:86` | AddExternal | Makes a NEW particle preset (a button in the Particles panel, kept for next time) from a settings object. |
| `create_transition` | `Features/Mcp/McpCreate.cs:65` | AddExternal | Makes a NEW transition between two clips from HLSL and adds it to the Transitions panel (kept for next time). |
| `cut_ranges` | `Features/Mcp/McpAudio.cs:130` | AddExternal | Removes time ranges (ums, false starts, repeated takes) from ALL tracks and closes the holes, keeping every track in sync. |
| `describe_project` | `Features/Mcp/McpTools.cs:219` | Add | A text snapshot of the open project: timeline settings, tracks, every clip (id, track, start-end, effects), markers, assets and transitions. |
| `design_voice` | `Features/Mcp/McpAudio.cs:172` | AddExternal | Designs a brand-new, unique speaker voice WAV from a natural-language description using Qwen3-TTS-12Hz-1.7B-VoiceDesign on GPU, saves it into the project's TTS folder, and imports it into Assets so generate_speech (Index |
| `export_video` | `Features/Mcp/McpTools.cs:347` | Add | Renders the timeline to a video file in Documents\SparkyEdit\MCP Exports (the folder is fixed; you choose the file name). |
| `generate_ai_image` | `Features/Mcp/McpAiImage.cs:32` | AddExternal | Generates a photorealistic or artistic AI image locally on GPU using Krea-2-Turbo (W4A4 Nunchaku), saves it as a PNG in the project's Images folder, imports it into the asset panel, optionally places it on the timeline,  |
| `generate_speech` | `Features/Mcp/McpAudio.cs:65` | AddExternal | Generates expressive speech audio using IndexTTS-2.5 on GPU, saves the WAV file into the project's TTS folder (or Documents\SparkyEdit\MCP Audio), imports it into the Assets panel as an AudioAsset, and optionally places  |
| `get_catalog` | `Features/Mcp/McpTools.cs:224` | Add | Everything that can be used in a script by name: every effect with its parameters, audio effects, transitions, text presets, 3D shapes and fonts. |
| `get_creator_guide` | `Features/Mcp/McpCreate.cs:45` | AddExternal | READ THIS BEFORE create_effect / create_transition / create_particle / create_model / preview_model / create_image / preview_image. |
| `get_script_guide` | `Features/Mcp/McpTools.cs:229` | Add | The guide to the C# editing script API (Sparky.Timeline, Sparky.Assets, clip.Effect(...).Key(...), easing, Sparky.Motion moves, beats, blend modes, transitions, text, tracking, ...) PLUS the production playbook: all tool |
| `get_skeleton` | `Features/Mcp/McpPose.cs:29` | AddExternal | Returns the bone hierarchy of a rigged 3D model (by clip_id or asset name): bone indices, exact bone names, parent links, rest positions, and each bone's local +X/+Y/+Z axes in model space (so you know which axis bends o |
| `get_state` | `Features/Mcp/McpTools.cs:213` | Add | Where things stand: is a project open, its name / path / unsaved changes, timeline size, frame rate, duration, playhead, whether it is playing, undo/redo availability, whether an export is running, and the state of the v |
| `history` | `Features/Mcp/McpTools.cs:249` | Add | Undo or redo editing steps (each run_script is one step). |
| `install_font` | `Features/Mcp/McpFonts.cs:45` | AddExternal | Downloads a Google Fonts family (the complete original TTF files) and installs it for the current Windows user (no administrator rights). |
| `key_press` | `Features/Mcp/McpInput.cs:154` | AddExternal | Presses a key or a combination in an editor window, e.g. |
| `list_effect_textures` | `Features/Mcp/McpCreate.cs:78` | AddExternal | Lists the image sets an effect or transition can read (leaks, burns, dust, grain, lensdirt, bokeh, noise, bluenoise, LUTs ...) with a contact sheet so you can choose with your eyes. |
| `list_text_fonts` | `Features/Mcp/McpFonts.cs:74` | AddExternal | Lists the font families the Text tool can use right now (every font Windows has, loaded when SparkyEdit started), with their index. |
| `list_tts_voices` | `Features/Mcp/McpAudio.cs:59` | AddExternal | Lists available IndexTTS-2.5 speaker voice reference WAVs, emotion reference WAVs, built-in emotion presets, and the 8 emotion slider dimensions. |
| `list_windows` | `Features/Mcp/McpTools.cs:293` | Add | Lists the editor's windows (main editor, Scene Viewer, Export, log, ...) that screenshot_window can capture. |
| `listen` | `Features/Mcp/McpListen.cs:35` | AddExternal | Lets you HEAR the project. |
| `motion_report` | `Features/Mcp/McpMotion.cs:55` | AddExternal | Reads the MOTION of the clips from their keyframes, without rendering: position (percent of the canvas from the centre, Y down, +-50 is the frame edge), scale, rotation and opacity, sampled over time, one line per clip. |
| `mouse_click` | `Features/Mcp/McpInput.cs:50` | AddExternal | Clicks inside an editor window. |
| `mouse_drag` | `Features/Mcp/McpInput.cs:83` | AddExternal | Presses the mouse at (x1, y1), moves to (x2, y2) in steps and releases. |
| `mouse_scroll` | `Features/Mcp/McpInput.cs:124` | AddExternal | Scrolls the mouse wheel at a point inside an editor window (positive clicks = up / zoom in on most panels). |
| `new_project` | `Features/Mcp/McpTools.cs:331` | Add | Creates a new project (saved straight away into the user's SparkyEdit projects folder, in a folder named like the project). |
| `open_project` | `Features/Mcp/McpTools.cs:320` | Add | Opens a .sparky project file. |
| `playback` | `Features/Mcp/McpTools.cs:263` | Add | Controls the playhead and playback. |
| `preview_effect` | `Features/Mcp/McpCreate.cs:58` | AddExternal | Draws an effect from HLSL WITHOUT adding or saving anything (same arguments as create_effect; id and description are optional). |
| `preview_html` | `Features/Mcp/McpImage.cs:46` | AddExternal | Draws HTML + CSS (styled text, flexbox / grid layouts, gradients, box-shadow, filters, clip-path, inline SVG, emoji, installed fonts) with a TRANSPARENT page background and returns it as a picture WITHOUT adding anything |
| `preview_image` | `Features/Mcp/McpImage.cs:32` | AddExternal | Draws a 2D picture (badge, icon, sticker, poster, UI panel, lower third, background, pattern, text card, logo-like shape) from a JSON description and returns it as a picture WITHOUT adding anything to the project. |
| `preview_model` | `Features/Mcp/McpCreate.cs:105` | AddExternal | Builds a 3D model from a JSON description and returns pictures of it from several sides (3/4, front, right, top by default) WITHOUT adding anything to the project. |
| `preview_model_asset` | `Features/Mcp/McpSketchfab.cs:91` | AddExternal | Pictures of a 3D model that is already in the project's Assets panel (downloaded from Sketchfab, imported by the user or made by create_model), from several sides (3/4, front, right, top by default), with its size, trian |
| `preview_pose` | `Features/Mcp/McpPose.cs:47` | AddExternal | Renders a rigged 3D model in a test pose from 4 angles (3/4, front, side, top) without modifying the timeline. |
| `preview_transition` | `Features/Mcp/McpCreate.cs:71` | AddExternal | Draws a transition from HLSL WITHOUT adding or saving anything (same arguments as create_transition; id and description are optional). |
| `remove_font` | `Features/Mcp/McpFonts.cs:60` | AddExternal | Removes a family that was installed through SparkyEdit (only the files SparkyEdit put there itself). |
| `roto` | `Features/Mcp/McpRoto.cs:65` | AddExternal | Run SparkyEdit's native AI rotoscoping (SAM-MT / Smart Brush) directly on a timeline Video or Image clip, creating a native Rotoscope (fx.__roto) cutout and (for videos) a saved RotoAsset card. |
| `run_script` | `Features/Mcp/McpTools.cs:234` | Add | Edits the project by running ONE C# script against the editor's Sparky API (see get_script_guide). |
| `save_project` | `Features/Mcp/McpTools.cs:315` | Add | Saves the open project to its file. |
| `scene_report` | `Features/Mcp/McpScene.cs:63` | AddExternal | Reads the 3D models on the timeline back in metres: name, centre, size, bounding box, rotation, scale. |
| `screenshot_frame` | `Features/Mcp/McpTools.cs:278` | Add | Renders the timeline at a time exactly as an export would (project resolution, no editor controls, nothing else on screen) and returns it as an image. |
| `screenshot_strip` | `Features/Mcp/McpMotion.cs:33` | AddExternal | A FILMSTRIP: renders the timeline at several times (evenly spaced from start to end, or the exact times you list) and returns them as ONE picture, each frame labelled with its time. |
| `screenshot_window` | `Features/Mcp/McpTools.cs:298` | Add | A screenshot of an editor window as the user sees it: panels, the timeline, effect controls, dialogs. |
| `search_fonts` | `Features/Mcp/McpFonts.cs:28` | AddExternal | Searches the Google Fonts families that can be installed (about 1,500; the same list as the Fonts panel). |
| `show_fonts_panel` | `Features/Mcp/McpFonts.cs:89` | AddExternal | Brings the Fonts tab to the front, optionally with a search and a category filled in, so screenshot_window shows it the way a person sees it. |
| `sketchfab_download` | `Features/Mcp/McpSketchfab.cs:71` | AddExternal | Downloads a Sketchfab model, adds it to the project's Assets panel as a normal 3D model and returns pictures of it from several sides (3/4, front, right, top by default), its size, triangle count, LICENSE and the credit  |
| `sketchfab_search` | `Features/Mcp/McpSketchfab.cs:53` | AddExternal | Searches Sketchfab for downloadable 3D models (public search, no token needed) and returns a list with uid, name, author, triangle count and likes, plus the preview picture of the first results so you can SEE what they l |
| `speech_edit` | `Features/Mcp/McpAudio.cs:146` | AddExternal | Source-cached boolean-toggle speech editing (no re-transcription on edits). |
| `track` | `Features/Mcp/McpTrack.cs:66` | AddExternal | Drive SparkyEdit's native 1-point / 2-point motion tracker (TrackingSession + TrackLibrary + TrackLinks). |
| `transcribe_audio` | `Features/Mcp/McpAudio.cs:104` | AddExternal | Transcribes audio from a timeline clip, timeline range, or audio file using Qwen3-ASR-1.7B + Qwen3-ForcedAligner-0.6B with word-level timestamps and optional MossFormer2 2-speaker overlap separation. |
| `type_text` | `Features/Mcp/McpInput.cs:189` | AddExternal | Types text into the focused text box of an editor window (click the box first with mouse_click). |
| `web_image_add` | `Features/Mcp/McpWebImages.cs:70` | AddExternal | Downloads an image or animated GIF (by #index or id from the last web_image_search contact sheet, or by direct url), imports it into the project's Assets panel (static images as ImageAsset; animated .gif files as looping |
| `web_image_search` | `Features/Mcp/McpWebImages.cs:50` | AddExternal | Searches Bing Images, DuckDuckGo Images, or GIFs (GIPHY) and returns numbered 4×4 contact sheets (16 images per sheet) so you can SEE the candidates and pick the exact right one. |
