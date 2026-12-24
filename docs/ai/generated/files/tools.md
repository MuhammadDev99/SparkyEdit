# tools (generated file list)

## tools/
- `build_installer.py` (244) say, fail, read_csproj_version, run, check_pe_gui_subsystem, validate_publish - build_installer.py - Publish SparkyEdit as a self-contained win-x64 GUI app and build the Inno Setup installer.
- `build_linux_appimage.py` (309) say, fail, read_csproj_version, run, download_file, ensure_portable_ffmpeg - build_linux_appimage.py - Publish SparkyEdit as a self-contained linux-x64 app and package an x86_64 AppImage.
- `content_sweep.py` (150) check_params, validate_shader_path, main - Static content validator for SparkyEdit Effects, Transitions, and Particles.
- `e2e_harness.py` (386) find_exe, pick_free_port, McpClient, write_minimal_project, cleanup_recent_projects, main - End-to-end live-app harness for SparkyEdit via MCP.
- `gen_ai_index.py` (1059) rel, discover, read_text, module_of, scan_cs_text, strip_attrs - gen_ai_index.py - builds the machine-generated half of SparkyEdit's AI documentation.
- `gen_effect_textures.py` (611) write_gray8, write_rgba8, _chunk, write_png16, fade, perlin - Generates the built-in utility texture pack Resources/EffectTextures/ (Stage 04 of the VFX unlock plan).
- `gen_sparky_std.py` (134) condense, chunks_of, region_of, build, main - Generates Native/SceneRenderer/Shaders/SparkyStd.gen.h from SparkyStd.hlsl (Stage 01 of the VFX unlock plan) and SparkyStdTex.gen.h from SparkyStdTex.hlsl (Stage 04: the texture helpers).
- `make_paper_frames.py` (87) probe, decode, shape, pick, main - Makes the image frames of the Paper effect: literal frames of a video of crumpled paper, in colour, untouched.
- `make_resize_project.py` (106) make_picture, clip, make_project - Makes the project the resize benchmark runs on, so every run measures the same thing.
- `make_scrub_project.py` (133) find_tool, make_video, probe, clip, make_project, make_empty_project - Makes the project the scrub benchmark runs on, so every run measures the same thing.
- `mcp_bridge.py` (63) post, error_reply, main - stdio <-> HTTP bridge for SparkyEdit's MCP server, for clients that only speak stdio (Claude Desktop).
- `mcp_smoke_test.py` (146) rpc, call, check - Smoke test for SparkyEdit's MCP server (start SparkyEdit with --mcp and open a project first).
- `otio_bridge.py` (42) main - otio_bridge.py - Convert timelines between .otio, .fcpxml, .edl, .xml, and .aaf.
- `publish_release.py` (613) Artifact, log, run, compute_sha256, load_env_file, get_secret - publish_release.py - Human-in-the-loop release pipeline for SparkyEdit.
- `run_tests.py` (251) find_exe, run_cmd, build_project, generate_media_fixtures, main - Unified test runner for SparkyEdit.

## tools/only_gpu/
- `only_gpu.c` (99)  - only_gpu.c - LD_PRELOAD shim: make the NVIDIA user-space stack see ONLY the GPU(s) we can actually use.

## tools/vm/
- `vm_debug.py` (434) say, fail, ensure_ssh_tools, load_config, encode_ps, ssh_ps - vm_debug.py - Host-side SSH/SCP helper to deploy, test, and debug SparkyEdit inside a Windows 11 VM.
