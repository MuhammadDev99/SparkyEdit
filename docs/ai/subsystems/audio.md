# Audio

**Where:** `PlaybackPipeline/AudioOutput/` (8.2k lines), `Native/AudioRT/`, `Features/Panels/RecordPanel`, `SilencePanel`, `TranscribePanel`.
- `AudioPlan.cs`: `AudioPlanBuilder` turns the timeline into an `AudioPlan` of segments at 48 kHz. `AudioMixer.cs`: the ONE place a plan becomes sound; live engine and export both call it.
- `AudioEngine.cs`: continuous output stream (silence when stopped) — WASAPI (`NAudio.Wasapi`) on Windows, or `NativeAudioIO.cs` -> `Native/AudioIO/` (`miniaudio`) on Linux / cross-platform (which also handles mic capture). `ScrubAudio.cs`: short bursts while scrubbing. `AudioMixdown.cs`: export WAV (16/24-bit PCM or 32-bit float, 48 kHz stereo). `WavSource.cs` / `WavCache`: conformed cache WAVs mapped into memory (written by `CacheJob`).
- `AudioMetering.cs` / `AudioDucking.cs`: ITU-R BS.1770 momentary LUFS + True-Peak metering (`AudioMeterHub`) and `SidechainDucker`; track-level `AudioGainDb`, `AudioPan`, `IsMuted`, `IsSolo` are applied in `AudioPlanBuilder` / `AudioMixer` (there is no mixer panel any more; the values live on `Track`).
- `Effects/`: audio effect chain (`AudioFxChain`, `AudioFxProcessors`, `AudioFxCreative`), chosen by the `audioMode` of an effect's `.speffect`.
- `Sfx/`: transition sounds synthesized from maths (`TransitionSfxSynth`), cached as WAVs.
- `Spatial/`: 3D speaker. `SpatialPlanner` (UI thread) freezes a `SpatialDesc`; `SpatialLive` (live, no fallback) and `SpatialAudioService` (export) use `NativeAudioRT` -> `AudioRT.dll` (CUDA). Without CUDA: simple fallback speaker.
- `AudioDeviceTest.cs`: the test buttons of Settings > Audio (`Features/Windows/SettingsWindow/Settings.AudioTest.cs`). `OutputTest` plays `TestTone` (left, right, both) on the chosen output the same way `AudioEngine.EnsureOpen` opens it; the input test opens `MicRecorder.Start(null, record: false)` (the saved microphone) and draws its level. A test never records or writes anything.
**Rule:** what is heard is what is exported: change the mixer, not two paths.
**Verify:** `--sfx-test`, `--beat-test`, `--audio-tone-test` (the test tone, no device).
