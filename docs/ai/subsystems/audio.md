# Audio

**Where:** `PlaybackPipeline/AudioOutput/` (7k lines), `Native/AudioRT/`, `Features/Panels/RecordPanel`, `SilencePanel`, `TranscribePanel`.
- `AudioPlan.cs`: `AudioPlanBuilder` turns the timeline into an `AudioPlan` of segments at 48 kHz. `AudioMixer.cs`: the ONE place a plan becomes sound; live engine and export both call it.
- `AudioEngine.cs`: WASAPI stream opened once, runs continuously (silence when stopped). `ScrubAudio.cs`: short bursts while scrubbing. `AudioMixdown.cs`: export WAV (16-bit stereo 48 kHz). `WavSource.cs` / `WavCache`: conformed cache WAVs mapped into memory (written by `CacheJob`).
- `Effects/`: audio effect chain (`AudioFxChain`, `AudioFxProcessors`, `AudioFxCreative`), chosen by the `audioMode` of an effect's `.speffect`.
- `Sfx/`: transition sounds synthesized from maths (`TransitionSfxSynth`), cached as WAVs.
- `Spatial/`: 3D speaker. `SpatialPlanner` (UI thread) freezes a `SpatialDesc`; `SpatialLive` (live, no fallback) and `SpatialAudioService` (export) use `NativeAudioRT` -> `AudioRT.dll` (CUDA). Without CUDA: simple fallback speaker.
**Rule:** what is heard is what is exported: change the mixer, not two paths.
**Verify:** `--sfx-test`, `--beat-test`.
