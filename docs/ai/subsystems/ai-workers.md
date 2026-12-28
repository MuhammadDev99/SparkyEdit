# Local AI models (Python workers)

| Feature | Panel / client class | Worker |
|---|---|---|
| Text to speech (IndexTTS, voice design) | `Features/Panels/TtsPanel` (`IndexTtsClient` in `IndexTtsClient.cs`; also defines `PythonJsonWorker`) | `tts_worker.py` |
| Depth (Depth Pro 2) | `Features/Panels/DepthPanel` (`DepthPro2Client`) | `depth_worker.py` |
| Smart roto (SAM-MT) | `Features/Panels/RotoPanel` (`SamMtClient`) | `sam_mt_worker.py` |
| Soft alpha video matting (MatAnyone-E, `roto` package) | `Features/Panels/RotoPanel` (`MatAnyoneEClient`) | `matanyone_e_worker.py` |
| Transcription (ASR + alignment) | `Features/Panels/TranscribePanel` (`SpeechTranscribeClient.cs`) | `transcribe_worker.py` |
| Verbatim transcription (CrisperWhisper, `verbatim` package) | `Features/Panels/TranscribePanel` (`SpeechTranscribeClient.cs`) | `crisper_worker.py` |
| Image generation | `Features/Panels/ImageGenPanel` (`Krea2Client`) | `image_gen_worker.py` |
| Vocal isolation (Inworld Voice Isolator) | `Features/Panels/VocalIsolatorPanel` (`VocalIsolatorClient`) | `vocal_isolator_worker.py` |
| AI Slow-Mo (RIFE v4.6) | `Features/Panels/SlowMoPanel` (`RifeClient`) | `rife_worker.py` |
| Voice activity detection (Silero VAD, CPU-only, zero VRAM) | `Features/Panels/SilencePanel` (`SileroVadClient`) | `silero_vad_runner.py` |

**Protocol:** `PythonJsonWorker` (in `TtsPanel/IndexTtsClient.cs`) starts the worker process; it prints a 4 byte ASCII handshake on stdout, then length prefixed UTF-8 JSON packets both ways. The worker being up = the checkpoint is loaded; ending the process ejects it.
**Residency:** `AiModelManager` (`Features/Panels/AiModels/`) keeps at most one model up (VRAM). Workers implement `IAiModel`; UI: `AiModelBar`. Lock order: `SwitchGate` then the worker's gate.
**Installer & isolation:** `AiInstallService` (`Features/Shared/Services/AiInstaller/`) installs each model under `SparkyPaths.AiModelsRoot` (configurable in Settings -> Storage and the AI Models page, default `%LOCALAPPDATA%\SparkyEdit\AI` on Windows) into its own isolated portable Python `.venv` via `uv` (`--python-preference only-managed`, shared hardlink wheel cache, resumable weight fetching via `ai_fetch_weights.py`, and post-install smoke tests). `AiHfAuth` (`AiInstaller.HfAuth.cs`) handles Hugging Face token storage (`<AiModelsRoot>/cache/hf/token` or `HF_TOKEN`) and gated-repo checks. UI lives in `StartupAiModelsPage` (`StartupWindow` top bar) and floating `AiModelsWindow` (opened from `AiModelBar` when a model is not installed). `AiModelManager` wires `BeforeUninstallAsync` so uninstalling ejects any resident worker first.
**Adding a model:** a `*_worker.py` beside its panel, a client implementing `IAiModel` (reuse `PythonJsonWorker` with `packageId` and `AiInstallService.ApplyCleanPythonEnv`), register with `AiModelManager` and `AiPackageCatalog`, expose in the panel (and an MCP tool if useful).
**Traps:** do not block the UI thread waiting on a worker; a request activates the model before taking its own lock. Always call `AiInstallService.ApplyCleanPythonEnv` on worker `ProcessStartInfo` so user `PYTHONPATH` / `%APPDATA%\Python` packages cannot leak into managed venvs.
