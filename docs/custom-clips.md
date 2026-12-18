# SparkyEdit Custom Clips (`.spcustom`)

A **Custom Clip** (`ClipType.Custom`) lets any external program (C++, CUDA, Python, Rust, Node, etc.) act as a **live, parameter-driven, keyframeable clip** inside SparkyEdit.

## 1. Manifest (`clip.spcustom`)
```json
{
  "id": "navier-stokes-fluid",
  "name": "Navier-Stokes Fluid",
  "command": ["./fluid_worker"],
  "width": 1280,
  "height": 720,
  "fps": 30,
  "duration": 10.0,
  "stateful": true,
  "params": [
    { "key": "vorticity", "name": "Vorticity", "type": "slider", "default": 2.4, "min": 0, "max": 8, "step": 0.1 },
    { "key": "colorA",    "name": "Ink A",     "type": "color",  "default": [0.04, 0.55, 1.0, 1.0] }
  ]
}
```

- `type` supports `slider` / `number`, `color` (`[r, g, b, a]` 0..1), `checkbox` / `bool`, `dropdown` / `choice` (`choices: [...]`), and `point` / `vector2` (`[x, y]`).
- `stateful: true` tells SparkyEdit to pass `reset: true` whenever playback scrubs backward or parameters change.

## 2. Wire Protocol (stdin JSON -> stdout binary BGRA8)

1. SparkyEdit writes one JSON line to **stdin**:
   ```json
   {"frame":42,"time":1.4,"fps":30,"width":1280,"height":720,"reset":false,"params":{"vorticity":2.4}}
   ```
2. The worker writes a **16-byte header** + payload to **stdout** (and flushes):
   - Bytes `0..3`: `"SPCF"`
   - Bytes `4..7`: `width` (`uint32` little-endian; or error byte length when `isError` is set)
   - Bytes `8..11`: `height` (`uint32` little-endian)
   - Bytes `12..15`: `flags` (`uint32` little-endian: bit 0 = `hasAlpha`, bit 1 = `isError`)
   - Payload: `width * height * 4` raw **BGRA8** bytes (or UTF-8 error message if `isError`).

## 3. Hot-Reload via MCP
Write or recompile your worker inside `<projectDir>/custom/<name>/` and call `import(path: "custom/<name>/clip.spcustom", place: { track: 1, start: 0 })`. Calling `import` again reloads the manifest, restarts the worker, and clears the frame cache in-place.

> The versioned editor/world agreement (capabilities, diagnostics, `--validate-custom`) is in `docs/ai/subsystems/custom-clip-contract.md`.
