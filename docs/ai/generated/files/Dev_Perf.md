# Dev/Perf (generated file list)

## Dev/Perf/
- `PerfAttribution.cs` (113) Rank, PerfAttribution, ThreadProfile - What one key (a frame, a stack) got: samples that had it, and how many of them could have been / must have been on a core.
- `PerfGpuSampler.cs` (186) GpuProcSample, GpuSample, PerfGpuSampler : IDisposable
- `PerfIndicator.cs` (124) PerfIndicator - The "recording is on" badge: a small always-on-top window in the top right corner of the main screen (red + running clock while recording, amber while the report is made, green with the file name when it is saved, then i
- `PerfRecorder.cs` (1196) PerfRecorder, PerfSpan : IDisposable, PerfNative, PerfTimer : IDisposable, FrameSeries, SpanStat, +6 more - OPTIONAL labels (one line each, never required, no cost while not recording): PerfRecorder.Frame("MyViewer", workMs); // "one frame of source X was produced" -> fps, frame pacing and work time per source using (PerfRecor
- `PerfReport.cs` (703) PerfReport - Turns a finished RecordingSession into ONE plain text file written for an AI to read: findings first, evidence after.
- `PerfTrace.cs` (527) Sample, StackInfo, DetailThread, TraceResult, PerfTrace - One profiler sample of one thread: the CPU window of that thread it fell into (-1 = none known) and the stack (index into Stacks).
