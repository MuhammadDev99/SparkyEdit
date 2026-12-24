# Features/Panels/AssetPanel (generated file list)

## Features/Panels/AssetPanel/
- `Asset.Panel.View.Blueprint.axaml` (15)
- `Asset.Panel.View.Blueprint.axaml.cs` (11) AssetPanelViewBlueprint : UserControl
- `AssetPanel.cs` (8) AssetPanel : ISingleton<AssetPanel>
- `AssetPanelContext.cs` (91) AssetPanelContext : ISingleton<AssetPanelContext> - The one place every script in the asset panel asks "what is the panel doing right now?": whether an asset drag to the timeline is running and whether card tooltips may show.

## Features/Panels/AssetPanel/Blueprint/
- `Adjustment.cs` (16) AdjustmentAsset : Asset - An adjustment layer in the asset panel.
- `CaptionItem.cs` (55) CaptionItemAsset : Asset - A saved SRT (the captions of one transcribed audio file; every clip cut from the file reads its captions from it) as an entry of the asset panel, same idea as TrackItemAsset and RotoItemAsset: cards, selection, sorting a
- `Core.cs` (49) ICoreOperations, AssetsResult
- `Custom.cs` (370) CustomParamSpec, CustomManifest, CustomAsset : Asset - One parameter declared in a .spcustom manifest, mapped to a native SparkyEdit ParamDef.
- `CustomContract.cs` (172) ContractSeverity, ContractDiagnostic, CapabilityLevel, CustomContract, CustomCameraPose
- `CustomWorldStyling.cs` (24) CustomWorldStyling - The starting look of a clip made from a custom world that hands the editor real 3D content (contract output geometry ).
- `DepthItem.cs` (65) DepthItemAsset : Asset - The depth of ONE video or image source as an entry of the asset panel, same idea as CaptionItemAsset: it is only a view of the depth files in the project's Depth folder (the one depth media kept per source plus its metad
- `FilmstripInfo.cs` (20) FilmstripInfo
- `Main.cs` (333) AssetStatus, AssetType, ProcessingStage, AssetProgressUpdate, AssetsProgressUpdate, Asset, +11 more
- `Material.cs` (84) MaterialAsset : Asset, PbrMaterialPreset, PbrMaterialPresets - A reusable PBR (Cook-Torrance GGX) surface material in the asset panel.
- `MediaMetadata.cs` (145) InputColorSpace, MediaMetadata, VideoMetadata : MediaMetadata, AudioMetadata : MediaMetadata, ImageMetadata : MediaMetadata, AudioStreamInfo, +7 more
- `Model.cs` (47) ModelAsset : Asset - An imported 3D model (glTF / GLB, loose or inside a zip) in the asset panel.
- `ParticleStyling.cs` (515) ParticleStyling - How a particle clip looks at one frame.
- `RotoItem.cs` (33) RotoItemAsset : Asset - A saved roto effect as an entry of the asset panel (same idea as TrackItemAsset): cards, selection, sorting, search and inline rename all work on Assets.
- `SharedTransform.cs` (39) SharedPivotMode, SharedTransformAsset : Asset - Nothing to import or draw: it is ready the moment it is added (like an AdjustmentAsset).
- `Template.cs` (11) TemplateAsset : Asset - A non-rendering template clip in the asset panel (see Template).
- `Text.cs` (380) TextAlign, TextAsset : Asset - Horizontal alignment of the lines of a TextAsset inside its own box.
- `TextFonts.cs` (68) TextFonts - The installed font families, as the list the Font parameter of a text clip chooses from.
- `TextLetters.cs` (461) LetterMode, LetterOrder, LetterAnimation, LetterMotion - How the letters of a text arrive (progress going 0 -> 100%) or leave (100 -> 0%).
- `TextSpans.cs` (213) TextSpanStyle, TextSpan, TextSpans - The look of one part of a text.
- `TextStyling.cs` (254) TextStyling - How a text clip looks at one frame.
- `TextWords.cs` (172) WordSyncMode, WordTime, WordSyncState, TextWords - How a text reacts to the moment each of its words is SPOKEN (Word Sync).
- `TrackItem.cs` (39) TrackItemAsset : Asset - A saved track as an entry of the asset panel.
- `Usage.cs` (7) AssetUsageInfo - Where assets are used: how many clips play them and the names of the timelines / sequences those clips sit in (nested ones included).

## Features/Panels/AssetPanel/Core/
- `AssetFolders.cs` (290) AssetFolders - The folders of the Assets panel.
- `AssetLibrary.cs` (481) AssetLibrary - The asset LIBRARY: assets (and folders of them) kept for every project, next to the project's own pool.
- `CaptionFolders.cs` (78) CaptionFolders - Keeps the Text assets that a transcription makes out of the top of the Assets panel: every caption goes into "Captions/<name of the audio it was transcribed from>" (a folder is only a place in the panel, nothing on disk 
- `Core.cs` (999) Core : ICoreOperations, ISingleton<Core>
- `FolderScan.cs` (141) FolderScan - Looks through folders the user dropped on the Assets panel and counts what would be imported, BEFORE anything is imported (a whole drive or the Desktop can be dropped by accident).
- `LinkedFoldersStore.cs` (137) LinkedFoldersStore - Persists disk folders linked into the Assets panel's Library view (e.g.

## Features/Panels/AssetPanel/Helpers/
- `GifMedia.cs` (19) GifMedia - GIF support in one place.
- `MediaMetadataParser.cs` (393) MediaMetadataParser
- `ModelImporter.cs` (401) ModelImporter - Turns a glTF zip (or a loose .gltf / .glb) into a ModelAsset and gives the renderers the parsed ModelData.
- `QuadCarrier.cs` (142) QuadCarrier - The "white image" behind a Quad.
- `SparkyCacheLoader.cs` (274) CachedMediaResult, SparkyCacheLoader

## Features/Panels/AssetPanel/View/
- `AssetCard.cs` (949) AssetViewMode, AssetCard : Border
- `AssetDrag.cs` (47) AssetDrag - An asset drag from the panel to the timeline.
- `AssetFormat.cs` (68) AssetFormat - Display helpers for the asset panel: labels, colours and number formatting.
- `AssetIcons.cs` (353) AssetIcons - Stroke icons for the asset panel, drawn on the same 24x24 grid as the timeline's ToolIcons so they can be shown through IconView.
- `AssetPanelControl.DragDrop.cs` (215) AssetPanelControl - Dropping files (or folders) from Explorer onto the panel imports them.
- `AssetPanelControl.Folders.cs` (737) AssetPanelControl - Folders in the Assets panel: a bar above the cards shows where you are (Project / Shots / Day 1) with a button for a new folder, and the folders inside the open one as cards with a preview of their content (click = open 
- `AssetPanelControl.Library.cs` (1068) AssetPanelControl - The LIBRARY side of the Assets panel.
- `AssetPanelControl.LinkedFolders.cs` (793) AssetPanelControl - Linked disk folders inside the Assets panel's Library view: browse real OS folders (e.g.
- `AssetPanelControl.cs` (2473) AssetPanelControl : UserControl - Phase 1: import through a file picker, grid of cards with live processing progress, search, type filter.
- `AssetThumbnails.cs` (47) AssetThumbnails - Decodes poster / image files into small bitmaps off the UI thread and keeps them, so scrolling, filtering and rebuilding cards never decode the same file twice.
- `FolderCard.cs` (493) FolderCard : Border - A folder in the Assets panel, drawn as a normal card (same size, corners, name and one-line summary as an AssetCard, and a list row in list view).
- `LinkedAudioPreview.cs` (268)  - Lightweight click-to-preview audio player for SFX/audio files in linked Library folders.
- `LinkedFileDrag.cs` (81) LinkedFileDrag - A drag of a file card from a linked Library disk folder onto the timeline.
- `ModelOptionsWindow.cs` (235) ModelOptionsWindow - The "3D Options" window of imported 3D models (asset card -> right click -> 3D Options...).
- `ModelSizeWindow.cs` (575) ModelSizeWindow - The "Model Size..." window of an imported 3D model (asset card -> right click).
- `PanelButton.cs` (203) PanelButton : Border - Small flat button used by the asset panel (Import, view mode, sort, type filters).
- `PanelTextBox.cs` (37) PanelTextBox - Dark, compact text box shared by the search bar and the inline rename.
- `ProgressRing.cs` (105) ProgressRing : Control - Circular progress indicator: a faint full ring with the finished part drawn on top, clockwise from 12 o'clock.
- `TextEditSession.cs` (436) TextEditSession - Typing a text directly on the picture of the viewer.
- `TextEditWindow.cs` (76) TextEditWindow - The "Edit Text" window of a TextAsset (Add Text in the asset panel, or asset card -> right click -> Edit Text...): the same controls as the Text card of the Effect Controls panel (TextPropertiesPanel) in a window of thei
- `TextPropertiesPanel.cs` (238) TextPropertiesPanel : StackPanel - The text box of a TextAsset: only the words.
- `TextStylePanelControl.cs` (473) TextStylePanelControl : Border - Letters selected in the viewer (Text mode): the panel changes exactly those letters (a "span": size, colour, font, bold, italic, outline of that part only; whatever is not touched keeps following the rest of the text).
- `TextStyleTarget.cs` (81) TextStyleTarget - Which letters the Text Style panel changes: the selection of the typing session while it is on, else the range that was marked when the typing ended (HoldStart), so clicking a field of the panel (which takes the keyboard
