# Features/Panels/TransitionControlsPanel (generated file list)

## Features/Panels/TransitionControlsPanel/
- `TransitionControlsContext.cs` (210) TransitionPanelMode, TransitionParamRow, TransitionPanelModel, ITransitionSettingsCommands, TransitionModelBuilder - TRANSITION CONTROLS PANEL: what the view shows, and what it may ask for.
- `TransitionControlsPanelControl.cs` (1173) TransitionControlsPanelControl : Border - Shows and edits the settings of the selected timeline transitions: the parameters of their look (the "params" of the .sptrans file, as scrub fields like the effect controls) and the speed curve of the transition (the sam
- `TransitionLivePreview.cs` (36) TransitionLivePreview - The settings a transition shows WHILE ONE OF ITS FIELDS IS BEING DRAGGED in the Transition Controls panel: nothing is written to the project until release (one undo step), but the viewer has to follow the drag.
- `TransitionSettingsMath.cs` (92) TransitionSettingsMath - The pure rules for the settings of ONE transition, shared by the commands, the live preview of a field being dragged and the project loader: what a transition without settings means (the look's defaults at constant speed
- `TransitionSliderField.cs` (188) TransitionSliderField : Control - A horizontal slider: track, filled part, a tick at the default value, a round thumb.
