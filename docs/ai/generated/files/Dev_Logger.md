# Dev/Logger (generated file list)

## Dev/Logger/
- `DragDiag.cs` (126) DragDiag - While a drag runs it writes, once a second, one "Drag pulse" line: * ticks : how often the viewer tick ran on the UI thread, its average and worst time (a worst of 100+ ms with a small average = one stall, not a steady c
- `HitchLog.cs` (51) HitchLog - Playback hitch diagnostics: every line goes to SparkyLogger in the group "Hitch" and starts with the playback clock (seconds) and the thread, so a stall can be matched with the timeline.
- `LoggerWindow.cs` (584) LoggerWindow : ISingleton<LoggerWindow>, LoggerWindowView : Window - The log viewer: a non-modal window that lives next to the editor.
- `PaperDebug.cs` (383) PaperDebug - Logger group "PaperDebug": a trail of numbered stages for the Paper effect (black screen hunt), so the first stage that says "!!" is where it goes wrong: 1 definition the .speffect / .hlsl that was loaded (which file, ho
- `SelectLog.cs` (321) SelectLog - Only slow things are written line by line (see ThresholdMs).
- `SparkyLogger.cs` (178) SparkyLogger, LogEntry, LogStore - Application-wide log.
