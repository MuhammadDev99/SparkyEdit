# Features/Mcp (generated file list)

## Features/Mcp/
- `AudioHooks.cs` (77) MixdownResult, MixdownPlan, AudioHooks - The audible timeline as one mono signal.
- `BeatAnalysis.cs` (620) BeatOptions, BeatOnset, BeatSection, BeatResult, BeatAnalysis, FftPlan - What the caller may tune.
- `FrameCapture.cs` (303) ShotResult, RawShot, CropRect, FrameCapture, Png - A picture for the AI (PNG) with a line of text about it, or the reason there is none.
- `McpAiImage.cs` (250) McpAiImage - AI image generation tool for SparkyEdit's MCP server: exposes local Krea-2-Turbo (W4A4 Nunchaku) as generate_ai_image , importing the generated PNG into Assets and optionally placing it on the timeline.
- `McpAudio.cs` (1199) McpAudio - Audio AI tools for SparkyEdit's MCP server: exposes IndexTTS-2.5 speech generation ( list_tts_voices , generate_speech ) and Qwen3-ASR + ForcedAligner + MossFormer2 transcription into standard TextAsset clips ( transcrib
- `McpBeats.cs` (197) McpBeats - The agent's EARS. analyze_audio mixes what is audible on the timeline, finds the tempo, the beat times, the strong hits, the loudness over time and the big section changes (BeatAnalysis), and answers in plain numbers so 
- `McpCreate.cs` (1339) McpCreate - The "make new things" tools of the MCP server: the AI writes a shader effect, a transition, a particle preset or a 3D model, and it appears in the editor's own panels (Effects, Transitions, Particles, Assets) ready to us
- `McpCutRanges.cs` (93) McpCutRanges - cut_ranges : removes time ranges (ums, fumbles) from EVERY track and closes the holes, as one undo step.
- `McpFonts.cs` (269) McpFonts - Font tools for SparkyEdit's MCP server: the same things the Fonts panel does.
- `McpGuide.cs` (204) McpGuide - The text get_script_guide returns to an AI connected through MCP: an MCP header (the in-app assistant's "reply with ONLY a code block" rule does not apply here), the shared Sparky API reference (ScriptGuide, from "## Gro
- `McpImage.cs` (469) McpImage - The 2D maker: preview_image draws a picture from a JSON description (see ImageBuilder) and sends it back, create_image also saves it as a PNG in Documents\SparkyEdit\MCP Images , imports it into the asset panel and, when
- `McpInput.cs` (426) McpInput - OPTIONAL mouse and keyboard tools (only registered with --mcp-input): for things the scripting API cannot do, such as using a panel the way a person would.
- `McpListen.cs` (295) McpListen - listen : lets an AI client HEAR the project.
- `McpMotion.cs` (339) McpMotion - The agent's eyes for MOTION.
- `McpPose.cs` (335) McpPose - Skeleton inspection and pose preview for rigged 3D models: get_skeleton returns the bone hierarchy, exact names, b0..b127 keys, rest positions and rest-axis directions in model space; preview_pose skins the model with a 
- `McpRoto.cs` (330) McpRoto - Native MCP rotoscoping tool ( roto ): runs SparkyEdit's own SAM-MT / Smart Brush engine directly on a timeline Video or Image clip and attaches native fx.__roto (RotoMask) contours + a saved RotoAsset card in RotoLibrary
- `McpScene.cs` (428) McpScene - Whole scenes in few calls.
- `McpServer.cs` (470) McpMode, McpOptions, McpServer
- `McpSketchfab.cs` (387) McpSketchfab - Lets the AI find, download, look at and use models from Sketchfab, through the same client and download queue as the Sketchfab window: sketchfab_search : the public search, with the preview pictures of the results sent b
- `McpSpeechEdit.cs` (1001) McpSpeechEdit - Source-cached, boolean-toggle speech editing workflow: - prepare : transcribes an unedited source audio asset once, caches exact word timestamps, and writes a clean .edit.json with fillers/stutters/repeats pre-marked fal
- `McpTools.cs` (843) McpResult, McpTool, Args, McpTools - What a tool hands back: text and / or images (the MCP "content" list) and whether it failed.
- `McpTrack.cs` (473) McpTrack - Native MCP point-tracking tool ( track ): drives TrackingSession, TrackLibrary, and TrackLinks directly (inspect, add_marker, move_marker, track/retrack, save, apply) using the exact same non-destructive multi-clip track
- `McpWebImages.cs` (592) McpWebImages - Exposes SparkyEdit's Web Images panel (Bing, DuckDuckGo, and GIPHY GIFs) to MCP: web_image_search : searches Bing / DuckDuckGo / GIFs and returns numbered 4×4 contact sheets (16 images per sheet) so the AI can visually p
- `McpZFighting.cs` (346) McpZFighting - Detects coplanar / near-depth overlapping geometry (Z-fighting) on a 3D model or at a timeline time, highlighting every conflicting pixel in bright red over a neutral grayscale render and listing the conflicting part pai
- `MotionAnalysis.cs` (246) MotionSample, MotionClip, MotionIssue, MotionAnalysis - A clip's Transform and Opacity at one moment.
- `ShaderDiagnostics.cs` (20) ShaderDiagnostics - Where the renderer leaves the reason a shader did not compile, so the MCP tools can hand it to the AI (the renderer otherwise only writes it to the log window).
- `StripComposer.cs` (192) StripCell, BeatOverlay, StripComposer - One frame of a filmstrip: RGB pixels (top row first) and the label drawn above it.
- `UiVideoCapture.cs` (433) UiVideoCapture - Offscreen UI video capture: renders SparkyEdit's MainWindow via Avalonia RenderTargetBitmap and composites the live native VideoSurface and VeldridTimelineCanvas backbuffers at each timeline frame, piping raw BGRA frames
- `WindowCapture.cs` (321) WindowCapture - Screenshots of the editor's own windows (panels, timeline, dialogs) for the AI.

## Features/Mcp/Creator/
- `AudioDspRunner.cs` (162) AudioDspOptions, AudioDspResult, AudioDspRunner
- `CodeClipRunner.cs` (102) CodeClipOptions, CodeClipResult, CodeClipRunner
- `CreatorGuide.cs` (705) CreatorGuide - The text get_creator_guide returns: how to write effects, transitions, particle presets and 3D models for the create_* tools.
- `EffectTextureSources.cs` (690) EffectTextureSources - The "textures" argument of create_effect / create_transition / preview_* and the list_effect_textures tool (VFX Unlock, Stage 04).
- `HtmlAnimator.cs` (364) AudioReactiveSample, AudioReactiveTrack, AnimatedHtmlOptions, AnimatedWebVideo, HtmlAnimator
- `HtmlRasterizer.cs` (775) HtmlRenderException : Exception(message), HtmlRenderOptions, HtmlRendered : IDisposable, HtmlRasterizer - The HTML could not be drawn (no browser, a bad selector, a timeout ...).
- `ImageBuilder.cs` (1196) BuiltImage : IDisposable, ImageBuilder - A finished picture: straight pixels in Bitmap (premultiplied BGRA inside Skia), what the AI should know about it, and a PNG encoder.
- `ModelBuilder.Shapes.cs` (349) ModelBuilder - Soft shapes and variation: sweep (a tube along a path), the deform field (bend, twist, taper, noise) and jitter for repeats.
- `ModelBuilder.Textures.cs` (429) ModelBuilder - Textures of the model builder: a part can carry "texture": { "type": "wood", "colors": [...], "scale": 1, "rotation": 0, "seed": 1 } .
- `ModelBuilder.cs` (1392) ModelSpecException : Exception(message), BuiltModel, ModelBuilder - The problem is in the spec the AI sent: the message says which part and what to change.
- `PreviewAnalysis.cs` (119) PreviewAnalysis - The text the preview tools add under the picture (VFX Unlock, Stage 02): what kind of shader this is, what it costs, and whether it moves.
- `PreviewOptions.cs` (280) PreviewOptions - The optional preview argument of create_effect / create_transition / preview_effect / preview_transition (VFX Unlock, Stage 02).
- `PreviewPictures.cs` (357) PreviewPicture, PreviewPictures - One picture a preview draws: straight-alpha BGRA, top row first, any size (the renderer fits it to its cell).
- `ShadertoyAdapter.cs` (84) ShadertoyAdapter - Translates familiar Shadertoy GLSL or HLSL mainImage shaders into SparkyEdit's native float4 Effect(EffectInput e) HLSL contract while leaving native SparkyEdit shaders untouched.
- `SparkyStdApi.cs` (141) SparkyStdApi - The list of functions of the Sparky standard shader library (SparkyStd, Stage 01 of the VFX unlock plan), read from the library's own source so the creator guide can never drift from the code.

## Features/Mcp/Simple/
- `PlaceExecutor.cs` (425) PlaceExecutor - Translates declarative JSON timeline operations (standard pixels, timeline seconds, CSS easings) into a single atomic Sparky C# script executed inside one undo step.
- `SimpleMcpTools.cs` (812) SimpleMcpTools - The 10-tool "Fearless" MCP surface: generic, familiar verbs that hide SparkyEdit-specific quirks and let AI build freely with HTML/Canvas/WebGL2, Shadertoy-style HLSL, AI media, and declarative timeline ops.
