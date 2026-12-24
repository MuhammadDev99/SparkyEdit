# Features/Panels/EffectControlsPanel (generated file list)

## Features/Panels/EffectControlsPanel/
- `EffectControlsContext.cs` (451) PanelMode, RowModel, SectionModel, PanelModel, EffectControlsContext : ISingleton<EffectControlsContext>, ModelBuilder - EFFECT CONTROLS PANEL: what the view shows.
- `EffectShortcutManager.cs` (370) EffectShortcutAction, IEffectLaneActions, EffectShortcutManager : IPanelShortcutHandler - What the keyboard can do in the Effect Controls panel.
- `LinkSourceDrag.cs` (43) LinkSourceRequest, LinkSourceDrag - What a "Clip Source" drag of a Link carries: the clip the Link sits on, a check that says whether a clip of the timeline may become its source (null = yes, else the reason it may not), and what to do when it is dropped t

## Features/Panels/EffectControlsPanel/View/
- `ChromaKeyPaintRow.cs` (262) ChromaKeyPaintRow : StackPanel - The painted mode of the Chroma Key effect: [Paint Background] [Paint Subject] [Clear].
- `ColorField.cs` (131) ColorField : Grid - A colour parameter: a swatch and four number fields R / G / B / A (0..255).
- `ColorPickerWindow.cs` (514) ColorPickerWindow - The colour selector window of a colour parameter (Text colour, Outline Color, Shadow Color ...): a saturation / brightness square, a hue bar, a hex box and R / G / B boxes, with the original colour next to the new one.
- `ColorWheelsRow.cs` (501) ColorWheelsRow : StackPanel, IControlRow - Interactive Lift / Gamma / Gain color wheels + Master luminance bars rendered directly inside the Color Wheels effect card.
- `CurveRow.cs` (557) CurveRow : StackPanel, IKeyframableControlRow - The widget of a "curve" custom control (see EffectControl): channel tabs, a square graph and a Reset button.
- `EffectControlsPanelControl.cs` (2008) EffectControlsPanelControl : Border, IParamEditor, IEffectLaneActions - Shows and edits the effect parameters of the selected timeline clips.
- `EffectSectionView.cs` (515) EffectSectionView : Border, ChevronIcon : Control - One effect of the selected clips: header (chevron collapses, switch = the effect's own enable, reset = all defaults) and one row per parameter.
- `GraphPalette.cs` (34) GraphPalette - Colors and names of the curves in a value-graph track: one curve per component (X / Y / Z, or R / G / B / A).
- `KeyframeButtons.cs` (460) IconButtonBase : Control, GraphToggleButton : IconButtonBase, StopwatchButton : IconButtonBase, KeyframeDiamondButton : IconButtonBase, KeyNavButton : IconButtonBase, MoveIconButton : IconButtonBase, +2 more - Small flat icon button drawn with vector primitives (no font glyphs).
- `KeyframeLaneCanvas.Graph.cs` (456) KeyframeLaneCanvas - SPEED GRAPH TRACKS A parameter whose graph toggle is on has a strip under its row (LaneRow.GraphY / GraphHeight).
- `KeyframeLaneCanvas.Host.cs` (629) KeyframeLaneCanvas - NATIVE HOST The lanes are a Win32 child window with a Veldrid swapchain (like the timeline canvas).
- `KeyframeLaneCanvas.cs` (1087) LaneSection, LaneRow, KeyframeLaneCanvas : NativeControlHost - Where one card (effect section) sits in the lane canvas, in the canvas' own coordinates.
- `LinkRow.cs` (1411) LinkRow : StackPanel, ClipSourceField : Grid, WhipIcon : Control, PickerField : Grid, PinButton : Control, LinkGraph : Control - The top of the Link effect's section, three steps: [Target Property] (a dropdown of this clip's parameters), [Clip Source] (a handle you drag onto a clip of the timeline, tinted like an effect drop; the clip itself by de
- `LutRow.cs` (333) IControlRow, IKeyframableControlRow : IControlRow, ControlRows, LutRow : StackPanel, IKeyframableControlRow - A custom control widget of an effect section (see EffectControl): built once, refreshed whenever the panel updates.
- `MaterialRow.cs` (172) MaterialRow : StackPanel - PBR Material picker + "+ New" / "Edit…" actions + inline Metallic/Roughness/Emissive quick sliders inside the Material effect card.
- `MatteSourceRow.cs` (121) MatteSourceRow : Grid - Draggable Matte Source row inside the Opacity effect card, using the same ClipSourceField pickwhip handle as LinkRow so the user can drag onto any visual clip on the timeline (or Reset back to Track Above).
- `ParamRowView.cs` (757) IParamEditor, ParamRowView : Grid - What the rows and sections ask the panel to do.
- `ParticleTexturePickerWindow.cs` (227) ParticleTexturePickerWindow - The window where the picture of a particle emitter is chosen: every image of the project as a thumbnail card in a scrolling grid (type in the box to filter by name).
- `ScrubNumberField.cs` (428) ScrubNumberField : Border - One number of an effect parameter (a Number parameter, or ONE component of a vector).
- `SharedTransformSection.cs` (271) SharedTransformSection : IParamEditor - The "Shared transform" section of Effect Controls: the movement of the group a selected clip belongs to, built from the SAME section and row views as any effect (stopwatch, previous / next key, diamond, reset, graph, col
- `SpeedCurveEditor.cs` (623) SpeedCurveEditor : Border, CurveIcon : Control, CurveToggleIcon : Control, SpeedCurveGraph : Control - The speed curve panel: docked on the right of the keyframe canvas and shown with a toggle.
- `StateButtons.cs` (304) StateButtonBase : Control, FxStateButton : StateButtonBase, PowerStateButton : StateButtonBase, CheckStateButton : StateButtonBase - An on / off / mixed control of the Effect Controls panel, drawn with vector primitives like the other icon buttons.
- `ToolPanels.cs` (96) LeftPanelTab, ToolPanels - The tool panels of the top bar (Assets, Effects, Transitions, ...).
- `VectorField.cs` (116) VectorField : Grid - N number fields in a row labelled X / Y / Z.

## Features/Panels/EffectControlsPanel/View/Canvas/
- `KeyframeScene.cs` (211) RectPrim, LinePrim, MarkerShape : byte, MarkerPrim, MeshVertex, SceneTextAlign : byte, +5 more - Filled and / or outlined rectangle: backgrounds, cards, bands, tints, marquee box.
- `KeyframeSceneBuilder.cs` (636) KeyframeSceneBuilder - All the drawing LOGIC of the keyframe lanes: it reads the view state (data, zoom, scroll, selection, hover, drags) and writes a KeyframeScene of ready-made primitives.
- `KeyframeTextAtlas.cs` (221) GpuGlyph, KeyframeTextAtlas : IDisposable - One glyph quad on screen: position / size in physical pixels (integer aligned), texture rectangle, colour.
- `KeyframeViewState.cs` (414) KeyframeDrag, KeyframeViewState
- `VeldridKeyframeRenderer.cs` (433) GpuPrim, KeyframeUniforms, VeldridKeyframeRenderer : IKeyframeRenderer - Shader-side layout of a rect / line / marker, all in physical pixels.

## Features/Panels/EffectControlsPanel/View/Canvas/Shaders/
- `KeyframeMesh.frag` (8)
- `KeyframeMesh.vert` (17)
- `KeyframePrim.frag` (61)
- `KeyframePrim.vert` (58)
- `KeyframeText.frag` (17)
- `KeyframeText.vert` (22)
