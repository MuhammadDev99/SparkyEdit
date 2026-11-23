# tools (generated file list)

## tools/
- `build_installer.py` (235) say, fail, read_csproj_version, run, check_pe_gui_subsystem, validate_publish - build_installer.py - Publish SparkyEdit as a self-contained win-x64 GUI app and build the Inno Setup installer.
- `gen_ai_index.py` (1068) rel, discover, read_text, module_of, scan_cs_text, strip_attrs - gen_ai_index.py - builds the machine-generated half of SparkyEdit's AI documentation.
- `gen_effect_textures.py` (611) write_gray8, write_rgba8, _chunk, write_png16, fade, perlin - Generates the built-in utility texture pack Resources/EffectTextures/ (Stage 04 of the VFX unlock plan).
- `gen_sparky_std.py` (133) condense, chunks_of, region_of, build, main - Generates Native/SceneRenderer/Shaders/SparkyStd.gen.h from SparkyStd.hlsl (Stage 01 of the VFX unlock plan) and SparkyStdTex.gen.h from SparkyStdTex.hlsl (Stage 04: the texture helpers).
- `make_paper_frames.py` (87) probe, decode, shape, pick, main - Makes the image frames of the Paper effect: literal frames of a video of crumpled paper, in colour, untouched.
- `mcp_bridge.py` (63) post, error_reply, main - stdio <-> HTTP bridge for SparkyEdit's MCP server, for clients that only speak stdio (Claude Desktop).
- `mcp_smoke_test.py` (127) rpc, call, check - Smoke test for SparkyEdit's MCP server (start SparkyEdit with --mcp and open a project first).
