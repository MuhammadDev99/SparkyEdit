# PlaybackPipeline/AudioOutput (generated file list)

## PlaybackPipeline/AudioOutput/
- `AudioDeviceTest.cs` (232) TestTone, OutputTest : IDisposable - The sound of the "test" button of Settings > Audio: three short notes, the first only in the LEFT channel, the second only in the RIGHT channel, the third in both, so the person hears at once that this is the device they
- `AudioDucking.cs` (46) SidechainDucker - Deterministic envelope-follower sidechain ducker (e.g.
- `AudioEngine.cs` (576) AudioEngine : IDisposable - The WASAPI stream is opened once and runs all the time (silence while stopped), so starting playback has no device start-up delay.
- `AudioMetering.cs` (180) AudioMeterSnapshot, LoudnessMeter, AudioMeterHub
- `AudioMixdown.cs` (181) AudioMixdown - Renders the timeline's audio of a range into a 16-bit stereo 48 kHz WAV file (for the export).
- `AudioMixer.cs` (225) AudioMixer - The ONE place where an AudioPlan becomes sound: the live engine (playback and scrub grains) and the export both call Mix, so what is heard is what is exported.
- `AudioPlan.cs` (810) AudioTimeMap, AudioSegment, AudioEnvelope, AudioPlan, WavCache, AudioPlanBuilder - Non-linear source-sample lookup table for a clip with an active Speed Ramp.
- `NativeAudioIO.cs` (293) NativeAudioOutput : IDisposable, NativeAudioCapture : IDisposable, AudioDeviceCatalog - Cross-platform audio playback device backed by native libAudioIO.so (miniaudio).
- `ScrubAudio.cs` (126) ScrubAudio - Makes the audio audible while the playhead is moved by hand (dragging the needle, stepping, jumping): each time the playhead lands on a new frame a short burst of the timeline's audio plays from there; dragging backwards
- `TrackMixSignal.cs` (16) TrackMixSignal - Raised (UI thread) when a track's gain, pan, mute or solo was changed by the Audio Mixer panel.
- `WavSource.cs` (240) WavSource : IDisposable - A conformed cache WAV (16-bit PCM, written by the cache generator) mapped into memory.

## PlaybackPipeline/AudioOutput/Effects/
- `AudioFxChain.cs` (402) AudioFxParam, AudioFxStage, AudioFxState, AudioFxChain - Where one parameter of an audio effect gets its value: a plain number, or (when keyframing is on and there are keys) a track read at clip-local time.
- `AudioFxCreative.cs` (653) FxMath, TremoloFx : AudioFxProcessor, ChorusFx : AudioFxProcessor, FlangerFx : AudioFxProcessor, PhaserFx : AudioFxProcessor, DistortionFx : AudioFxProcessor, +4 more - Small helpers the creative effects share: low-frequency oscillators and a delay line read with linear interpolation.
- `AudioFxProcessors.cs` (595) AudioFxModes, AudioFxProcessor, AudioFxFactory, GainFx : AudioFxProcessor, PanFx : AudioFxProcessor, BiquadStereo, +5 more - The audio effects, by the "audioMode" of their .speffect file.

## PlaybackPipeline/AudioOutput/Sfx/
- `TransitionSfxCache.cs` (100) TransitionSfxCache - Turns a synthesized transition sound into a small 16-bit stereo 48 kHz WAV file in the temp folder, so the audio plan can play it through the SAME path as any clip (WavCache maps it, the mixer and the export read it): no
- `TransitionSfxSynth.cs` (985) TransitionSfxSynth - Makes the transition sound effects from nothing but maths.

## PlaybackPipeline/AudioOutput/Spatial/
- `NativeAudioRT.cs` (213) ArtInstanceN, ArtEpochN, ArtKeyframeN, ArtJobN, ArtStreamParamsN, ArtStreamStepN, +2 more - Mirrors of the structs of Native\AudioRT\AudioRT.h (pack 4, only 4 byte fields: they are copied to the GPU library as they are).
- `SpatialAudioService.cs` (371) SpatialAudioService - The OFFLINE side of the 3D speakers (export) and the GPU / mesh bookkeeping the live engine uses.
- `SpatialDebug.cs` (275) SpatialTrace, SpatialDebug - What went into the cache key of one 3D speaker job, split into groups, so two builds of the same clip can be compared.
- `SpatialFx.cs` (121) SpatialFx : AudioFxProcessor - The 3D speaker: an audio clip whose Transform has the "3D" switch on (the stage is made by AudioFxChain , the acoustics come from the optional "Speaker Acoustics" effect).
- `SpatialLive.cs` (1001) SpatialLive - There is NO fallback: a hop that is not ready when the audio thread needs it is silence (counted and logged by SpatialDebug), never a different sound.
- `SpatialPlanner.cs` (311) SpatialPlanner - UI thread. Turns a 3D speaker clip (an audio clip whose Transform has the "3D" switch on) into a SpatialDesc: where the speaker is over time (its Transform, keyframes included), where the listener is (the camera clip, or
- `SpatialTypes.cs` (198) SpatialDesc, SpatialKey, SpatialInstance, SpatialEpoch, SpatialSettings, SpatialBake, +3 more - Everything about a 3D speaker clip that the GPU needs, frozen on the UI thread (read-only afterwards, so any thread may use it).
