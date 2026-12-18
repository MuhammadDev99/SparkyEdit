#!/usr/bin/env python3
"""Download a Sketchfab model via the editor's MCP tool, then print its license and skeleton. Usage: sketchfab_get.py <uid>"""
import json, os, sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import make_17_voice_studio_project as h

uid = sys.argv[1]
proc = h.launch_app(full=True)
try:
    res = h.mcp_call("sketchfab_download", {"uid": uid, "views": [[20, 30, 0]], "cell": 200}, timeout=600)
    print(h.tool_text(res)[:2500])
    res = h.mcp_call("get_skeleton", {"asset": sys.argv[2] if len(sys.argv) > 2 else uid}, timeout=60)
    print("---- SKELETON ----")
    print(h.tool_text(res)[:3000])
finally:
    h.stop_app(proc)
