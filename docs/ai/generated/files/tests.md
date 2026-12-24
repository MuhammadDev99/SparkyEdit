# tests (generated file list)

## tests/
- `contentmotion_ref.py` (98) iterations_for, shrink, pyramid, warp_coords, sample, gradients - Line-for-line numpy port of PlaybackPipeline/SceneComposition/ContentMotion.cs (keep the two, and the constants, in step).
- `emulate_cartoon.py` (57) smoothstep, lum, cartoon - CPU emulation of Effects/Stylize/cartoon.hlsl on a test picture (crop a frame, run, look at the sheet).
- `emulate_pad.py` (57) fetch, render, over_sky - CPU emulation of the shader WITH room around the picture (Direction mode): the same maths as motionblur.hlsl + the wrapper's uv remap.
- `emulate_paintedkey.py` (76) luma, vivid, train, matte, check - Numpy copy of the PAINTED mode of chromakey.hlsl and of PaintedKeyTrainer.cs, on a synthetic olive-wall shot (wall and jumpsuit have the SAME hue; they differ in brightness).
- `emulate_shader.py` (47) fetch, blur - CPU emulation of Effects/Blur/motionblur.hlsl (Follow Motion + Zoom + Spin) on a test picture, to look at the result.
- `test_backdrop.py` (130) check, rd, strip, jac, to_canvas, uv_of_px - Static checks for Stage 07 (backdrop access): the layout in both heads, the helper block, the marker plumbing, the capture wiring in the canvas pass, the C# flag, the four showcase effects and the kill switch.
- `test_contentmotion.py` (52) frame - ContentMotion port checked against synthetic footage with a known answer (a big textured picture warped by a known field).
- `test_depth_matte.py` (97) check, rd, strip, depth_normal - Static checks for Stage 05 (depth and matte inputs): the layout in every head, the helper block, the marker plumbing, the C API and its P/Invoke, the showcase effects, the kill switch, and a numeric check of the DepthNor
- `test_depth_mesh.py` (52) rd, check, build - Stage 10 static + numeric checks (no GPU, no compiler): python tests/test_depth_mesh.py
- `test_motion.py` (106) model, H3, ap, measure, pad_of - Mirror of MotionBlurMotion.Measure (same formulas) checked against closed-form answers.
- `test_multipass.py` (117) check, rd, strip, parse - Static checks for Stage 06 (multi pass effects): the planner node, the C API vs the P/Invoke layout, the pass table rules (a Python mirror of EffectPasses.Parse), the generated sub-pass shader pieces, the showcase effect
- `test_pair_transitions.py` (76) check, strip_comments - Static checks for Stage 03 (pair transitions): the content files, the HLSL contract, the native/C# wiring.
- `test_pixel_particles.py` (122) read, check, h2, vnoise, noise, base - Stage 09 (pixel particles): static + emulation checks.
- `test_sparky_std.py` (204) strip_comments, functions, Library, Content - Checks of the Sparky standard shader library (Stage 01 of the VFX unlock plan).
- `test_temporal.py` (148) check, rd, strip, window, src_frame, tstep - Static checks for Stage 08 (temporal access, `sparky:time`): the layout in both heads, the helper block, the marker plumbing, the native copy path and its fences, the C# decode side, the showcase files.
- `test_textures.py` (139) check, strip_comments, png_header - Static checks for Stage 04 (textures everywhere): the built-in pack, the showcase content, the generated texture helpers, the MCP / guide wiring and the kill switch.

## tests/cpp/
- `test_half_float.cpp` (28)  - Checks Native/SceneRenderer/Frame/HalfFloat.h: all 65536 values round trip, ties round to even, specials are right.
