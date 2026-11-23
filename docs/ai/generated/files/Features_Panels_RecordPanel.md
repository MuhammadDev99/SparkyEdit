# Features/Panels/RecordPanel (generated file list)

## Features/Panels/RecordPanel/
- `MicRecorder.cs` (467) MicDevice, ChannelMode, ChannelChoice, TakeMixer, MicRecorder : IDisposable - A microphone (capture device) the user can pick.
- `RecordPanelControl.cs` (740) RecordPanelControl : Grid, IPanelShortcutHandler - The Record panel (a tab of the top-left cell, see LeftPanelHost ): record a microphone and add the take to the project's assets.
- `RecordUi.cs` (358) RecordIcons, ButtonKind, ActionButton : Border, RecordStyle - Icons of the Record panel, drawn on the usual 24 x 24 canvas (see IconView).
- `TakePlayer.cs` (214) TakeSource : ISampleProvider, IDisposable, TakePlayback : IDisposable - The take as a stereo sample stream for the preview: reads the raw file, keeps the chosen channel(s) (same TakeMixer as the export), plays only between In and Out and applies the gain.
- `WaveformData.cs` (205) WaveformData - The overview of a recording for drawing: per channel, the lowest and highest sample of every bucket of FramesPerBucket frames.
- `WaveformView.cs` (371) WaveformView : Control - The waveform of a take, one lane per channel under a time ruler.
