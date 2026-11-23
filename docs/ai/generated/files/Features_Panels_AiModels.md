# Features/Panels/AiModels (generated file list)

## Features/Panels/AiModels/
- `AiModelBar.cs` (461) AiModelBar : Border - The status & action card at the top of every AI panel: shows GPU residency ("Load model" / "Eject model") when installed, "Not available" + inline "Download" button when missing, and live progress + Pause/Resume/Cancel w
- `AiModelManager.cs` (228) IAiModel, AiModelState, AiModelManager - One GPU-resident AI model.
- `AiModelsWindow.cs` (76) AiModelsWindow : ISingleton<AiModelsWindow> - Non-modal floating window hosting StartupAiModelsPage from inside the editor (opened by AiModelBar when a user clicks "Install model...").
