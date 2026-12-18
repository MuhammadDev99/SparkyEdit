# Features/Panels/CustomElementsPanel (generated file list)

## Features/Panels/CustomElementsPanel/
- `CustomElementDrag.cs` (64) CustomElementDrag - A drag of an element card from the Custom Elements panel to the timeline.
- `CustomElementLibrary.cs` (84) CustomElementLibrary - The Custom Elements on disk: every sub folder of a CustomElements folder that holds a clip.spcustom is one element (a small stateless custom-clip worker: a time counter, a tree, fireworks ...).
- `CustomElementRunner.cs` (140) CustomElementRunner - Draws the pictures of the cards: starts an element's worker (the same process and wire protocol the editor uses for a custom clip, see docs/ai/subsystems/custom-clip-contract.md), sends it a one line request with the def
- `CustomElementsPanelControl.cs` (560) CustomElementsPanelControl : Border - The "Custom Elements" tab: ready-made animated elements (a time counter, a procedural tree, fireworks ...) as a grid of cards, laid out like the Effects and Transitions panels.
