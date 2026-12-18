# Generated index - how to use

Produced by `python tools/gen_ai_index.py` from the source tree. **Never edit by hand** (the next run overwrites it); fix the generator or the source comment instead.
Run `python tools/gen_ai_index.py --check` to see whether it is stale.

| I want to know... | open / run |
|---|---|
| where is class/method X? | `grep -w X docs/ai/generated/symbols.tsv` (columns: kind, name, container, path:line, access, signature-or-summary) |
| everything inside one module | `docs/ai/generated/files/<module with / replaced by _>.md` |
| how big is each part, which module owns which namespace | `modules.md`, `deps.md` |
| a native call (`SR_*`, VideoDecoder, AudioRT, AudioIO) from either side | `pinvoke.md` |
| which MCP tool does X | `mcp_tools.md` |
| which effect / transition / particle preset exists, its parameters | `content_catalog.md` |
| how to test something without the GUI | `selftests.md` |
| what are the hash-named .hlsl files | `shader_dumps.md` |
| which files carry the codebase's own design contracts / rules | `design_notes.md` |
| an environment switch (renderer, MCP, AI workers, logging) | `envvars.md` |

symbols.tsv is large: **grep it, do not read it.** Useful greps:
- all types that derive from X: `grep -P '^(class|struct)\t' symbols.tsv | grep ': X'` is not available (bases are in files/*.md); use `grep -rn ': X' docs/ai/generated/files/`
- everything in one file: `grep -F 'Features/Mcp/McpServer.cs:' symbols.tsv`
- all public members of a type: `awk -F'\t' '$3=="TypeName" && $5 ~ /public/' symbols.tsv`
