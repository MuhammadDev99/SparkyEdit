#!/usr/bin/env python3
"""
otio_bridge.py - Convert timelines between .otio, .fcpxml, .edl, .xml, and .aaf.

Uses opentimelineio when installed; falls back to stdlib JSON pass-through for .otio <-> .otio.
Usage: python3 tools/otio_bridge.py <input_path> <output_path>
"""
from __future__ import annotations

import shutil
import sys
from pathlib import Path


def main(argv: list[str]) -> int:
    if len(argv) != 2:
        print("Usage: otio_bridge.py <input_path> <output_path>", file=sys.stderr)
        return 2

    src = Path(argv[0])
    dst = Path(argv[1])
    if not src.is_file():
        print(f"Input file not found: {src}", file=sys.stderr)
        return 1

    try:
        import opentimelineio as otio  # type: ignore

        timeline = otio.adapters.read_from_file(str(src))
        otio.adapters.write_to_file(timeline, str(dst))
        return 0
    except ImportError:
        if src.suffix.lower() == ".otio" and dst.suffix.lower() == ".otio":
            shutil.copyfile(src, dst)
            return 0
        print("opentimelineio is not installed (pip install opentimelineio).", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
