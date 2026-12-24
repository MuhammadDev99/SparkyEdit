# Build, run, test

- Target: `net10.0-windows` (Windows, defines `SPARKY_WINDOWS`) / `net10.0` (Linux), Avalonia 12.1.3, unsafe code on (`SparkyEdit.csproj`).
- `python run.py` build (Release, incremental), check native libraries, start. `--no-run`, `--force-build`, `--config Debug`, `--skip-native`. It never starts an exe that was not just built.
- `python BuildDlls.py [--only decoder|renderer|audio|audioio] [--reconfigure] [--force]` native libraries (CMake; needs Native/ThirdParties). Builds into `Native/build` (Windows) or `Native/build-linux` (Linux) and copies `.dll` / `.so` into `lib/`. Close SparkyEdit first on Windows.
- `python tools/build_installer.py [--version X.Y.Z] [--skip-native]` publishes a self-contained `win-x64` GUI build (`dist/publish`) and compiles `dist/SparkyEdit-<version>-Setup-x64.exe` via Inno Setup (`installer/SparkyEdit.iss`).
- `python3 tools/build_linux_appimage.py [--version X.Y.Z] [--skip-native] [--no-appimage]` publishes a self-contained `linux-x64` build (`dist/publish-linux`) and packages an AppImage (`dist/SparkyEdit-*.AppImage`).
- `python3 tools/publish_release.py --version X.Y.Z --notes-file notes.md [--repo-only | --build-only | --skip-build | --dry-run]` pushes code to `origin/main`, builds Linux + Windows (`win11` VM) artifacts, uploads and verifies them on `SparkyEditVPS` (`sparkyedit.com/download`), creates/updates the GitHub Release, and posts human-written notes to Discord `#changelog`.
- Windows Hyper-V VM build/debug helpers live in `tools/vm/` (`tools/vm/README.md`).
- Self tests (no editor window): `SparkyEdit.exe --scene-test | --easing-test | --motion-test | --beat-test | --recipes-test | --sfx-test | --audio-tone-test | --timeline-fuzz-test`; with media/GPU: `--decoder-test file`, `--preview-test file`. Full list: `generated/selftests.md`. (`--sky-test` exists too.)
- Unified test runner: `python tools/run_tests.py [--fast | --media | --e2e | --all] [--no-build] [--filter ...]`.
- Content validator: `python tools/content_sweep.py`; live MCP E2E harness: `python tools/e2e_harness.py`.
- Python: `python tests/test_motion.py`, `tests/test_contentmotion.py` (need numpy, scipy), `Dev/Reference/test_*.py`, `Dev/blend_test.py`.
- Editor + MCP: `python tools/mcp_smoke_test.py [--edit]`.
- Logging: `SparkyLogger` (Ctrl+Shift+L, window; groups such as `EffectPerformance`, `FrameDiag`, `PaperDebug`); perf tooling in `Dev/Perf`. Env switches: `generated/envvars.md`.
- Docs hygiene: `python tools/gen_ai_index.py --check`.
