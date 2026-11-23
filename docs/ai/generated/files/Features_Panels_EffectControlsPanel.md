# Features/Panels/EffectControlsPanel (generated file list)

## Features/Panels/EffectControlsPanel/
- `EffectControlsContext.cs` (364) PanelMode, RowModel, SectionModel, PanelModel, EffectControlsContext : ISingleton<EffectControlsContext>, ModelBuilder - EFFECT CONTROLS PANEL: what the view shows.
- `EffectShortcutManager.cs` (294) EffectShortcutAction, IEffectLaneActions, EffectShortcutManager : IPanelShortcutHandler - What the keyboard can do in the Effect Controls panel.

## Features/Panels/EffectControlsPanel/View/
- `ChromaKeyPaintRow.cs` (262) ChromaKeyPaintRow : StackPanel - The painted mode of the Chroma Key effect: [Paint Background] [Paint Subject] [Clear].
- `ColorField.cs` (131) ColorField : Grid - A colour parameter: a swatch and four number fields R / G / B / A (0..255).
- `ColorPickerWindow.cs` (490) ColorPickerWindow - The colour selector window of a colour parameter (Text colour, Outline Color, Shadow Color ...): a saturation / brightness square, a hue bar, a hex box and R / G / B boxes, with the original colour next to the new one.
- `EffectControlsPanelControl.cs` (1223) EffectControlsPanelControl : Border, IParamEditor, IEffectLaneActions - Shows and edits the effect parameters of the selected timeline clips.
- `EffectSectionView.cs` (408) EffectSectionView : Border, ChevronIcon : Control - One effect of the selected clips: header (chevron collapses, switch = the effect's own enable, reset = all defaults) and one row per parameter.
- `GraphPalette.cs` (34) GraphPalette - Colors and names of the curves in a value-graph track: one curve per component (X / Y / Z, or R / G / B / A).
- `KeyframeButtons.cs` (460) IconButtonBase : Control, GraphToggleButton : IconButtonBase, StopwatchButton : IconButtonBase, KeyframeDiamondButton : IconButtonBase, KeyNavButton : IconButtonBase, MoveIconButton : IconButtonBase, +2 more - Small flat icon button drawn with vector primitives (no font glyphs).
- `KeyframeLaneCanvas.Graph.cs` (456) KeyframeLaneCanvas - SPEED GRAPH TRACKS A parameter whose graph toggle is on has a strip under its row (LaneRow.GraphY / GraphHeight).
- `KeyframeLaneCanvas.Host.cs` (427) KeyframeLaneCanvas - NATIVE HOST The lanes are a Win32 child window with a Veldrid swapchain (like the timeline canvas).
- `KeyframeLaneCanvas.cs` (1087) LaneSection, LaneRow, KeyframeLaneCanvas : NativeControlHost - Where one card (effect section) sits in the lane canvas, in the canvas' own coordinates.
- `LeftPanelHost.cs` (78) LeftPanelTab, LeftPanelHost : Grid - The panels that can sit in the top-left cell.
- `ParamRowView.cs` (745) IParamEditor, ParamRowView : Grid - What the rows and sections ask the panel to do.
- `ParticleTexturePickerWindow.cs` (227) ParticleTexturePickerWindow - The window where the picture of a particle emitter is chosen: every image of the project as a thumbnail card in a scrolling grid (type in the box to filter by name).
- `ScrubNumberField.cs` (377) ScrubNumberField : Border - One number of an effect parameter (a Number parameter, or ONE component of a vector).
- `SpeedCurveEditor.cs` (623) SpeedCurveEditor : Border, CurveIcon : Control, CurveToggleIcon : Control, SpeedCurveGraph : Control - The speed curve panel: docked on the right of the keyframe canvas and shown with a toggle.
- `StateButtons.cs` (304) StateButtonBase : Control, FxStateButton : StateButtonBase, PowerStateButton : StateButtonBase, CheckStateButton : StateButtonBase - An on / off / mixed control of the Effect Controls panel, drawn with vector primitives like the other icon buttons.
- `VectorField.cs` (103) VectorField : Grid - N number fields in a row labelled X / Y / Z.

## Features/Panels/EffectControlsPanel/View/Canvas/
- `KeyframeScene.cs` (211) RectPrim, LinePrim, MarkerShape : byte, MarkerPrim, MeshVertex, SceneTextAlign : byte, +5 more - Filled and / or outlined rectangle: backgrounds, cards, bands, tints, marquee box.
- `KeyframeSceneBuilder.cs` (636) KeyframeSceneBuilder - All the drawing LOGIC of the keyframe lanes: it reads the view state (data, zoom, scroll, selection, hover, drags) and writes a KeyframeScene of ready-made primitives.
- `KeyframeTextAtlas.cs` (222) GpuGlyph, KeyframeTextAtlas : IDisposable - One glyph quad on screen: position / size in physical pixels (integer aligned), texture rectangle, colour.
- `KeyframeViewState.cs` (414) KeyframeDrag, KeyframeViewState
- `VeldridKeyframeRenderer.cs` (439) GpuPrim, KeyframeUniforms, VeldridKeyframeRenderer : IKeyframeRenderer - Shader-side layout of a rect / line / marker, all in physical pixels.

## Features/Panels/EffectControlsPanel/View/Canvas/Shaders/
- `KeyframeMesh.frag` (8)
- `KeyframeMesh.vert` (17)
- `KeyframePrim.frag` (61)
- `KeyframePrim.vert` (58)
- `KeyframeText.frag` (17)
- `KeyframeText.vert` (22)
