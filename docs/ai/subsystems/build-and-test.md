# Build, run, test

- Target: `net10.0-windows`, Avalonia 12.1.3, unsafe code on (`SparkyEdit.csproj`). Windows only.
- `python run.py` build (Release, incremental), check native DLLs, start. `--no-run`, `--force-build`, `--config Debug`, `--skip-native`. It never starts an exe that was not just built.
- `python BuildDlls.py [--only decoder|renderer|audio] [--reconfigure] [--force]` native DLLs (CMake; needs Native/ThirdParties). Close SparkyEdit first.
- `python tools/build_installer.py [--version X.Y.Z] [--skip-native]` publishes a self-contained `win-x64` GUI build (`dist/publish`) and compiles `dist/SparkyEdit-<version>-Setup-x64.exe` via Inno Setup (`installer/SparkyEdit.iss`).
- Self tests (no editor window): `SparkyEdit.exe --scene-test | --easing-test | --motion-test | --beat-test | --recipes-test | --sfx-test`; with media/GPU: `--decoder-test file`, `--preview-test file`. Full list: `generated/selftests.md`. (`--sky-test` exists too.)
- Python: `python tests/test_motion.py`, `tests/test_contentmotion.py` (need numpy, scipy), `Dev/Reference/test_*.py`, `Dev/blend_test.py`.
- Editor + MCP: `python tools/mcp_smoke_test.py [--edit]`.
- Logging: `SparkyLogger` (Ctrl+Shift+L, window; groups such as `EffectPerformance`, `FrameDiag`, `PaperDebug`); perf tooling in `Dev/Perf`. Env switches: `generated/envvars.md`.
- Docs hygiene: `python tools/gen_ai_index.py --check`.
