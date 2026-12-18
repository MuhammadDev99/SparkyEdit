# Dev/DevPanel (generated file list)

## Dev/DevPanel/
- `DevBenchmark.cs` (416) DevCheck, DevReport, DevBenchmark - One pass/fail line of the report: what was measured, what it has to be, and whether it is.
- `DevChart.cs` (204) DevChart : Control - The frame-rate chart of a dev benchmark: frame time per frame (top) and frames per second over 250 ms windows (bottom), with the monitor's refresh interval, 60 Hz and 30 Hz as reference lines.
- `DevGpuSampler.cs` (231) DevGpuSummary, DevGpuSampler : IDisposable - What the GPU did. "Util" is nvidia-smi's utilization.gpu of the whole card: the share of time any engine was busy, whoever's work it was (the desktop compositor included).
- `DevPanel.cs` (418) DevPanel, IDevTest, DevPanelWindow : Window, PanelResizeTest : IDevTest - Dev panel: a window with a live UI frame-rate readout, one row of buttons per debug test and the result of the last benchmark (chart, recording pictures, numbers).
- `DevProbe.cs` (128) DevThreadCpu, DevProbeStat, DevProbe - What one probe measured: how often a piece of code ran and how long each run took.
- `DevRecorder.cs` (371) DevPick, DevRecording, DevRecorder - Which picture (5 s each), 1-based.
- `DevScrubTest.cs` (368) ScrubTest : IDevTest - Goal, and what the report checks: - the Viewer draws 700+ frames a second while scrubbing (counted in PreviewWorker, per frame decoded + drawn + submitted; the POC reaches 705 on this card, see devout/scrub/poc), - the G
