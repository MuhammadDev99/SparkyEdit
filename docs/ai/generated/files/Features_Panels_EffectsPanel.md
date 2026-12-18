# Features/Panels/EffectsPanel (generated file list)

## Features/Panels/EffectsPanel/
- `AudioEffectIcons.cs` (210) AudioEffectIcons - The pictures on the cards of the Audio side of the Effects panel: one small VECTOR illustration per effect (an equalizer is a set of faders, a robot voice is a robot, a flanger is a jet plane ...).
- `ClipMask.cs` (141) ClipMask - The MASK effect (Effects/Utility/clipmask.speffect): cuts the clip itself to a shape.
- `CubeLut.cs` (126) CubeLut - Reads a .cube 3D LUT (Adobe / Resolve text format) and lays it out as the 2D STRIP an image set uploads (Stage 04): N * N texels wide and N high, RGBA16F.
- `EffectData.cs` (509) EffectControlChannel, EffectControl, EffectData, CurveMath - One CHANNEL of a custom control: a list of 2D points the control edits (the red curve of a Curves control).
- `EffectDrag.cs` (41) EffectDrag - An effect drag from the Effects panel to a clip on the timeline.
- `EffectImageSets.cs` (794) EffectImageKind, EffectImageSet, EffectImagePixels, EffectImageSets, ImageResample - What an image set holds and how the renderer stores it (Stage 04).
- `EffectLibrary.cs` (1387) ShaderParamKind, ShaderEffectParam, ShaderEffectDefinition, EffectLibrary - How the Effect Controls panel shows a parameter of a shader effect.
- `EffectMask.cs` (174) EffectMask - The MASK every picture effect of the Effects panel has: where in the picture the effect shows.
- `EffectPasses.cs` (144) EffectPass, EffectPasses - One pass of a MULTI PASS effect (Stage 06 of the VFX unlock plan, "passes" in a .speffect).
- `EffectPresets.cs` (274) EffectPresetKey, EffectPresetParam, EffectPresetEntry, EffectPresetLibrary
- `EffectPreviewCache.cs` (204) EffectPreviewCache - The still picture of every Effects panel card (the effect at its resting moment, default values) kept on disk, so a card shows its picture without the GPU: no hidden window, no pipeline compile, no read back.
- `EffectPreviewRenderer.cs` (561) EffectPreviewRenderer : IDisposable - Plays an effect for the panel's cards with the REAL effect: its HLSL, run by the same renderer, through the same scene builder as the timeline.
- `EffectsPanelControl.cs` (1834) EffectsPanelControl : UserControl - The Effects panel (a tab of the top-left cell, see ToolPanels ): one card per effect of the EffectLibrary (every *.speffect file), grouped by the "category" of the file: a tab per group (plus "All") above the cards, so a
- `PaintedKeyTrainer.cs` (144) PaintedKeyModel, PaintedKeyTrainer - What the Chroma Key brushes learned: the numbers that go into the effect (Key Color is sRGB 0..1 here, the caller converts it to the linear value the picker stores).
- `PngDecoder.cs` (150) PngDecoder - A small PNG reader for the HDR image sets of Stage 04 ( "kind": "hdr" ): GDI+ turns a 16 bit PNG into 8 bit, which would put back the banding the plate was made 16 bit to avoid.
- `UserLuts.cs` (220) UserLuts - The user's own 3D LUTs (the LUT effect, the "lut" custom control): the folder <user texture root>/userluts (see UserRoot), loaded as ONE "lut" image set.
