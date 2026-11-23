# Features/Panels/SilencePanel (generated file list)

## Features/Panels/SilencePanel/
- `SilenceDetector.cs` (170) SilenceCut, SilenceSettings, SilenceDetector - One stretch of silence to remove, in timeline frames: [StartFrame, EndFrame).
- `SilencePanelControl.cs` (870) SilencePanelControl : Grid - The Silence panel (a tab of LeftPanelHost ): select audio clips on the timeline, drag the sliders (threshold, shortest silence, padding, shortest sound) and press Trim.
- `SilencePreview.cs` (226) SilencePreview : Control - A strip that shows the selected clips one after the other as a level graph: what stays is grey, what the current settings would remove is red, and the threshold is the amber line.
