# Features/Panels/SilencePanel (generated file list)

## Features/Panels/SilencePanel/
- `SilenceDetector.cs` (491) SilenceCut, SilenceSettings, SpeechWord, AiSilenceSettings, SilenceDetector - One stretch of silence to remove, in timeline frames: [StartFrame, EndFrame).
- `SilencePanelControl.cs` (1358) SilencePanelControl : Grid - The Silence panel (a tab of ToolPanels ): select audio clips on the timeline, drag the sliders (threshold, shortest silence, padding, shortest sound) and press Trim.
- `SilencePreview.cs` (231) SilencePreview : Control - A strip that shows the selected clips one after the other as a level graph: what stays is grey, what the current settings would remove is red, and the threshold is the amber line.
- `SileroVadClient.cs` (212) SileroVadClient - Runs silero_vad_runner.py (Silero VAD + 1ms waveform RMS tail refinement) on CPU.
- `silero_vad_runner.py` (193) read_wav_slice, to_16k, main - Run Silero VAD + 1ms waveform RMS tail refinement on a WAV slice.
