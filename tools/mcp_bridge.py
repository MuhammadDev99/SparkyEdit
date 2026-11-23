#!/usr/bin/env python3
"""
stdio <-> HTTP bridge for SparkyEdit's MCP server, for clients that only speak stdio (Claude Desktop).
Claude Code can talk to the editor directly:  claude mcp add --transport http sparkyedit http://127.0.0.1:47600/mcp

Start SparkyEdit with --mcp first. Settings (environment): SPARKY_MCP_PORT (default 47600), SPARKY_MCP_TOKEN (if the editor was started with one).
Uses only the Python standard library.
"""
import json
import os
import sys
import urllib.error
import urllib.request

PORT = int(os.environ.get("SPARKY_MCP_PORT", "47600"))
URL = f"http://127.0.0.1:{PORT}/mcp"
TOKEN = os.environ.get("SPARKY_MCP_TOKEN")
TIMEOUT = 600  # a slow render must not time out


def post(body: bytes):
    headers = {"Content-Type": "application/json"}
    if TOKEN:
        headers["Authorization"] = "Bearer " + TOKEN
    req = urllib.request.Request(URL, data=body, headers=headers, method="POST")
    with urllib.request.urlopen(req, timeout=TIMEOUT) as resp:
        return resp.status, resp.read()


def error_reply(message, text, code=-32000):
    ids = []
    try:
        parsed = json.loads(message)
        for m in (parsed if isinstance(parsed, list) else [parsed]):
            if isinstance(m, dict) and m.get("id") is not None:
                ids.append(m["id"])
    except ValueError:
        pass
    return [{"jsonrpc": "2.0", "id": i, "error": {"code": code, "message": text}} for i in ids]


def main():
    for line in sys.stdin:
        line = line.strip()
        if not line:
            continue
        try:
            status, data = post(line.encode("utf-8"))
            if status == 202 or not data:
                continue
            sys.stdout.write(data.decode("utf-8") + "\n")
        except urllib.error.URLError as ex:
            for r in error_reply(line, f"SparkyEdit is not reachable at {URL} ({ex.reason}). Start it with --mcp."):
                sys.stdout.write(json.dumps(r) + "\n")
        except Exception as ex:  # keep the bridge alive whatever happens
            for r in error_reply(line, f"Bridge error: {ex}"):
                sys.stdout.write(json.dumps(r) + "\n")
        sys.stdout.flush()


if __name__ == "__main__":
    main()
