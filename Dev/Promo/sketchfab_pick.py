#!/usr/bin/env python3
"""Search Sketchfab through the editor's MCP tool (full mode) and print the hits. Usage: sketchfab_pick.py "query" [max_triangles]"""
import json, os, sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import make_17_voice_studio_project as h

q = sys.argv[1]
mt = int(sys.argv[2]) if len(sys.argv) > 2 else 60000
proc = h.launch_app(full=True)
try:
    res = h.mcp_call("sketchfab_search", {"query": q, "max_triangles": mt, "images": 0}, timeout=120)
    print(h.tool_text(res)[:4000])
finally:
    h.stop_app(proc)
