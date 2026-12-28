#!/usr/bin/env python3
"""
gen_ai_index.py - builds the machine-generated half of SparkyEdit's AI documentation.

    python tools/gen_ai_index.py            # (re)write docs/ai/generated/*
    python tools/gen_ai_index.py --check    # exit 1 if the generated files are out of date (CI / pre-commit)
    python tools/gen_ai_index.py --stats    # print sizes only, write nothing

Pure standard library, no network, no .NET needed. Output is deterministic (no timestamps), so
`git diff docs/ai/generated` shows exactly what changed in the code's structure.

What it produces (all under docs/ai/generated/):
    README.md            how to use these files (the agent reads this one, nothing else here by default)
    modules.md           every module: files, lines, languages, namespaces, biggest types
    files/<module>.md    one page per module: every file with its line count, namespace, types and one-line summary
    symbols.tsv          one line per type / method / property: GREP THIS, do not read it
    pinvoke.md           C# [DllImport] declarations <-> native exports (SceneRenderer, VideoDecoder, AudioRT, AudioIO, Tracker)
    mcp_tools.md         every MCP tool the editor exposes: name, file:line, first sentence of its description
    content_catalog.md   every .speffect / .sptrans / .spparticle: id, category, shader, parameters
    deps.md              which module uses which (from `using` lines and qualified names)
    selftests.md         the `SparkyEdit.exe --xxx-test` command-line self tests
    shader_dumps.md      what the hash-named files in SceneRenderer_shaders/ are
    envvars.md           every SPARKY_* / SPARKYEDIT_* environment variable the code reads
    design_notes.md      files that open with a '// ====' design-contract banner (read these before editing an area)

The C# reader is a tolerant line/brace scanner, not a compiler: it can miss an exotic declaration, but it never
needs the project to build. The hand-written docs (CLAUDE.md, docs/ai/*.md) explain what these files cannot.
"""
from __future__ import annotations

import json
import os
import re
import sys
from collections import Counter, defaultdict
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
OUT_DIR = ROOT / "docs" / "ai" / "generated"

SKIP_DIRS = {".git", ".vs", ".idea", "bin", "obj", "node_modules", "__pycache__", "build", "out", "dist",
             "third_party", "thirdparty", "thirdparties", "external", "lib", "packages", "devout", "scenerenderer_shaders"}
SKIP_FILES = {"miniaudio.h"}
SKIP_PATH_PARTS = {("docs", "ai", "generated")}
CODE_EXT = {".cs", ".cpp", ".h", ".hpp", ".c", ".cu", ".py", ".hlsl", ".axaml", ".vert", ".frag"}
CONTENT_EXT = {".speffect", ".sptrans", ".spparticle"}


# --------------------------------------------------------------------------------------------------
# file discovery
# --------------------------------------------------------------------------------------------------
def rel(p: Path) -> str:
    return p.relative_to(ROOT).as_posix()


def discover() -> list[Path]:
    found: list[Path] = []
    for dirpath, dirnames, filenames in os.walk(ROOT):
        dp = Path(dirpath)
        parts = dp.relative_to(ROOT).parts
        dirnames[:] = sorted(d for d in dirnames if d.lower() not in SKIP_DIRS and not d.startswith(("cmake-build", "build-")))
        if any(parts[: len(s)] == s for s in SKIP_PATH_PARTS):
            continue
        for fn in sorted(filenames):
            if fn.lower() in SKIP_FILES:
                continue
            found.append(dp / fn)
    return found


def read_text(p: Path) -> str:
    try:
        return p.read_text(encoding="utf-8-sig", errors="replace").replace("\r\n", "\n").replace("\r", "\n")
    except OSError:
        return ""


def module_of(path: str) -> str:
    """A module is the unit an agent navigates by: one panel, one pipeline stage, one native DLL..."""
    parts = path.split("/")
    if len(parts) == 1:
        return "(root)"
    if parts[0] == "Features" and len(parts) >= 3 and parts[1] == "Panels":
        return f"Features/Panels/{parts[2]}" if len(parts) > 3 else "Features/Panels"
    if parts[0] in ("Features", "PlaybackPipeline", "Dev", "Native", "Blueprint") and len(parts) > 2:
        return f"{parts[0]}/{parts[1]}"
    if parts[0] in ("Effects", "Transitions", "Particles") and len(parts) > 2:
        return parts[0]
    return parts[0]


# --------------------------------------------------------------------------------------------------
# C# scanner
# --------------------------------------------------------------------------------------------------
def scan_cs_text(text: str) -> tuple[list[str], list[str]]:
    """Returns (code_lines, comment_lines): same line count as the file. In code_lines, comments are removed and
    string/char literal contents are replaced by "" so braces and semicolons inside them cannot confuse the scanner.
    Interpolation holes are dropped entirely."""
    code: list[str] = []
    com: list[str] = []
    cur_code: list[str] = []
    cur_com: list[str] = []
    i, n = 0, len(text)
    # stack frames: ("code",) top level, ("str", verbatim, interp, raw_quotes), ("hole", depth)
    stack: list[list] = [["code"]]
    in_block = False

    def newline():
        code.append("".join(cur_code))
        com.append("".join(cur_com).strip())
        cur_code.clear()
        cur_com.clear()

    while i < n:
        c = text[i]
        top = stack[-1]
        if in_block:
            if c == "*" and i + 1 < n and text[i + 1] == "/":
                in_block = False
                i += 2
                continue
            if c == "\n":
                newline()
            else:
                cur_com.append(c)
            i += 1
            continue
        kind = top[0]
        if kind == "str":
            _, verbatim, interp, raw = top
            if c == "\n":
                newline()
                i += 1
                continue
            if raw:
                if c == '"' and text.startswith('"' * raw, i):
                    stack.pop()
                    cur_code.append('""')
                    i += raw
                    continue
                if interp and c == "{":
                    stack.append(["hole", 0])
                i += 1
                continue
            if c == "\\" and not verbatim:
                i += 2
                continue
            if c == '"':
                if verbatim and i + 1 < n and text[i + 1] == '"':
                    i += 2
                    continue
                stack.pop()
                cur_code.append('""')
                i += 1
                continue
            if interp and c == "{":
                if i + 1 < n and text[i + 1] == "{":
                    i += 2
                    continue
                stack.append(["hole", 0])
            i += 1
            continue
        # code or hole
        emit = kind == "code"
        if c == "\n":
            newline()
            i += 1
            continue
        if c == "/" and i + 1 < n and text[i + 1] == "/":
            j = text.find("\n", i)
            j = n if j < 0 else j
            cur_com.append(text[i + 2 : j].lstrip("/"))
            i = j
            continue
        if c == "/" and i + 1 < n and text[i + 1] == "*":
            in_block = True
            i += 2
            continue
        if c == "'":
            j = i + 1
            while j < n and text[j] != "'" and text[j] != "\n":
                j += 2 if text[j] == "\\" else 1
            if emit:
                cur_code.append("''")
            i = j + 1
            continue
        if c == '"':
            prev = text[max(0, i - 2) : i]
            verbatim = "@" in prev
            interp = "$" in prev
            q = 1
            while i + q < n and text[i + q] == '"':
                q += 1
            if q >= 3:
                stack.append(["str", False, interp, q])
                i += q
                continue
            if q == 2 and not (i + 2 < n and text[i + 2] == '"'):
                if emit:
                    cur_code.append('""')
                i += 2
                continue
            stack.append(["str", verbatim, interp, 0])
            i += 1
            continue
        if kind == "hole":
            if c == "{":
                top[1] += 1
            elif c == "}":
                if top[1] == 0:
                    stack.pop()
                else:
                    top[1] -= 1
            i += 1
            continue
        cur_code.append(c)
        i += 1
    newline()
    return code, com


MODS = {"public", "internal", "private", "protected", "static", "sealed", "abstract", "partial", "unsafe", "readonly",
        "ref", "file", "new", "virtual", "override", "extern", "async", "const", "volatile", "required", "fixed",
        "implicit", "explicit", "event", "delegate"}
TYPE_RE = re.compile(
    r"^(?:(?:public|internal|private|protected|static|sealed|abstract|partial|unsafe|readonly|ref|file|new)\s+)*"
    r"(?P<kind>record\s+struct|record\s+class|record|class|struct|interface|enum)\s+(?P<name>[A-Za-z_]\w*)(?P<rest>.*)$", re.S)
NS_RE = re.compile(r"^namespace\s+([\w\.]+)")
ATTR_RE = re.compile(r"^\s*\[[^\[\]]*(?:\[[^\[\]]*\][^\[\]]*)*\]\s*")
NOT_MEMBER_KEYWORDS = {"if", "for", "foreach", "while", "switch", "using", "lock", "return", "else", "do", "try", "catch",
                       "finally", "get", "set", "init", "add", "remove", "fixed", "checked", "unchecked"}


def strip_attrs(h: str) -> str:
    prev = None
    while prev != h:
        prev = h
        h = ATTR_RE.sub("", h, count=1)
    return h.strip()


def access_of(mods: list[str], default: str) -> str:
    a = [m for m in mods if m in ("public", "internal", "private", "protected")]
    return " ".join(a) if a else default


def split_bases(rest: str) -> list[str]:
    # rest: optional <T>, optional (params), optional ": A, B<C,D>", optional where-clauses
    s = rest
    depth = 0
    out = ""
    for ch in s:
        if ch in "<(":
            depth += 1
        elif ch in ">)":
            depth -= 1
        if depth == 0 and ch == ":" and not out.endswith(":"):
            tail = s[len(out) + 1 :]
            break
        out += ch
    else:
        return []
    tail = re.split(r"\swhere\s", tail)[0]
    bases, buf, d = [], "", 0
    for ch in tail:
        if ch in "<(":
            d += 1
        elif ch in ">)":
            d -= 1
        if ch == "," and d == 0:
            bases.append(buf.strip())
            buf = ""
        else:
            buf += ch
    if buf.strip():
        bases.append(buf.strip())
    return [re.sub(r"\s+", " ", b) for b in bases]


def doc_above(com: list[str], code: list[str], line_idx: int) -> str:
    """The comment block directly above a declaration (attribute-only lines are skipped). 0-based index."""
    k = line_idx - 1
    while k >= 0 and code[k].strip().startswith("[") and not com[k]:
        k -= 1
    block: list[str] = []
    while k >= 0 and not code[k].strip() and com[k]:
        block.append(com[k])
        k -= 1
    if not block:
        return ""
    return clean_comment(" ".join(reversed(block)))


def clean_comment(s: str) -> str:
    s = re.sub(r'<(?:see|seealso|paramref|typeparamref)\s+(?:cref|name)="([^"]+)"\s*/>', lambda m: m.group(1).split(".")[-1].split(":")[-1], s)
    s = re.sub(r"</?\w+[^>]*>", " ", s)
    s = s.replace("&lt;", "<").replace("&gt;", ">").replace("&amp;", "&")
    s = re.sub(r"\s+", " ", s).strip(" -*/")
    m = re.match(r"(.{20,}?[\.\!\?])(\s|$)", s)
    if m and len(m.group(1)) <= 220:
        s = m.group(1)
    return s[:220]


class CsFile:
    def __init__(self, path: str, text: str):
        self.path = path
        self.lines = text.count("\n") + 1
        self.namespace = ""
        self.types: list[dict] = []      # {name, kind, line, end, bases, access, summary, container}
        self.members: list[dict] = []    # {container, name, kind, line, access, sig}
        self.summary = ""
        self.usings: list[str] = []
        self.warn = ""
        self._parse(text)

    def _parse(self, text: str) -> None:
        code, com = scan_cs_text(text)
        self.code_lines = code
        for ln in code:
            m = re.match(r"\s*(?:global\s+)?using\s+(?:static\s+)?(?:\w+\s*=\s*)?([\w\.]+)\s*;", ln)
            if m:
                self.usings.append(m.group(1))
        frames: list[dict] = []  # {kind: ns|type|other, type: dict|None}
        buf: list[str] = []
        buf_line = -1
        for idx, ln in enumerate(code):
            for ch in ln:
                if ch in "{};":
                    header = re.sub(r"\s+", " ", "".join(buf)).strip()
                    hl = buf_line if buf_line >= 0 else idx
                    buf, buf_line = [], -1
                    inner = frames[-1] if frames else None
                    if ch == "}":
                        if frames:
                            f = frames.pop()
                            if f["kind"] == "type":
                                f["type"]["end"] = idx + 1
                        continue
                    opened = None
                    h = strip_attrs(header)
                    if h:
                        opened = self._classify(h, hl, idx, ch, inner, com, code)
                    if ch == "{":
                        frames.append(opened or {"kind": "other", "type": None})
                    continue
                if buf_line < 0 and not ch.isspace():
                    buf_line = idx
                buf.append(ch)
            buf.append(" ")
        if frames:
            self.warn = f"unbalanced braces (depth {len(frames)} at end)"
        first = next((t for t in self.types if not t.get("container")), None)
        if first and first["summary"]:
            self.summary = first["summary"]
        else:
            # leading comment block of the file (before the first declaration)
            lead: list[str] = []
            limit = first["line"] - 1 if first else min(len(code), 40)
            for k in range(min(limit, len(code))):
                if com[k]:
                    lead.append(com[k])
                elif code[k].strip() and not code[k].strip().startswith(("using", "namespace", "[", "#")):
                    break
            self.summary = clean_comment(" ".join(lead)) if lead else ""

    def _classify(self, h: str, hl: int, idx: int, ch: str, inner, com, code):
        m = NS_RE.match(h)
        if m:
            if ch == ";" or not self.namespace:
                self.namespace = m.group(1) if not self.namespace else self.namespace
            return {"kind": "ns", "type": None}
        m = TYPE_RE.match(h)
        if m:
            container = inner["type"]["name"] if inner and inner.get("type") else ""
            t = {
                "name": m.group("name"),
                "kind": re.sub(r"\s+", " ", m.group("kind")),
                "line": hl + 1,
                "end": hl + 1,
                "bases": split_bases(m.group("rest")),
                "access": access_of(h.split(m.group("kind"))[0].split(), "internal" if not container else "private"),
                "summary": doc_above(com, code, hl),
                "container": container,
            }
            self.types.append(t)
            return {"kind": "type", "type": t}
        if inner and inner["kind"] == "type":
            if inner["type"]["kind"] == "enum":
                return None
            self._member(h, hl, ch, inner["type"], com, code)
        return None

    def _member(self, h: str, hl: int, ch: str, owner: dict, com, code) -> None:
        words = h.split("(")[0]
        toks = re.findall(r"[\w\.<>\[\],\?\*\(\)]+|operator\s*\S+", words.split("=")[0] if "=" in words and "=>" not in words.split("(")[0] else words)
        first = h.split()[0] if h.split() else ""
        if first in NOT_MEMBER_KEYWORDS and "(" in h:
            return
        mods = [t for t in re.findall(r"\w+", h.split("(")[0].split("=")[0]) if t in MODS]
        iface = owner["kind"] == "interface"
        access = access_of(mods, "public" if iface else "private")
        kind, name = None, None
        pre = h
        paren = h.find("(")
        eq = h.find("=")
        arrow = h.find("=>")
        brace_prop = ch == "{" and paren < 0
        if re.match(r"^(?:\w+\s+)*delegate\s", h):
            m = re.search(r"(\w+)\s*(?:<[^>]*>)?\s*\(", h)
            kind, name = "delegate", m.group(1) if m else None
        elif re.match(r"^(?:\w+\s+)*event\s", h):
            m = re.search(r"(\w+)\s*(?:[;=]|$)", h)
            kind, name = "event", m.group(1) if m else None
        elif paren >= 0 and (eq < 0 or eq > paren or (arrow >= 0 and arrow == eq and eq > paren)):
            before = h[:paren].strip()
            m = re.search(r"((?:operator\s*\S+)|(?:~?[A-Za-z_]\w*))\s*(?:<[^>]*>)?$", before)
            if not m:
                return
            name = m.group(1)
            if name in NOT_MEMBER_KEYWORDS or name in ("new", "this") and not before.endswith(name):
                return
            kind = "ctor" if name == owner["name"] else "method"
            if name == "this":
                kind = "indexer"
        elif brace_prop or arrow >= 0:
            lead = h[:arrow] if arrow >= 0 else h
            lead = lead.split("=")[0]
            m = re.search(r"([A-Za-z_]\w*|this)\s*(?:\[[^\]]*\])?\s*$", lead.strip())
            if not m:
                return
            name, kind = m.group(1), "property"
        else:
            lead = h.split("=")[0].strip()
            m = re.search(r"([A-Za-z_]\w*)$", lead)
            if not m:
                return
            name = m.group(1)
            if "const" in mods:
                kind = "const"
            else:
                kind = "field"
            if access == "private" and kind == "field":
                return
        if not name:
            return
        sig = h if len(h) <= 150 else h[:147] + "..."
        self.members.append({"container": owner["name"], "name": name, "kind": kind, "line": hl + 1,
                             "access": access, "sig": sig})


# --------------------------------------------------------------------------------------------------
# C++ / Python / HLSL (lighter)
# --------------------------------------------------------------------------------------------------
def head_comment(text: str, comment_prefix=("//", "#", "/*", "*")) -> str:
    out = []
    for ln in text.split("\n")[:25]:
        s = ln.strip()
        if not s:
            if out:
                break
            continue
        if s.startswith(comment_prefix) or s.startswith('"""'):
            out.append(s.strip("/#*\"' ").strip())
        elif s.startswith(("#include", "#pragma", "using", "import", "from")):
            continue
        else:
            break
    return clean_comment(" ".join(x for x in out if x))


EXPORT_RE = re.compile(r"\b(SR_API|ART_API|TK_API|VD_API|[A-Z]{2,4}_API)\s+([\w\s\*&:<>,]+?)\s*\b(\w+)\s*\(([^)]*)\)\s*[;{]")
CPP_TYPE_RE = re.compile(r"^\s*(?:class|struct)\s+(?:\w+_API\s+)?([A-Za-z_]\w*)\s*(?::[^;{]+)?\{", re.M)
CPP_FUNC_RE = re.compile(r"^(?:static\s+|inline\s+)*[\w:<>,\*&\s]+?\s+\**&?((?:\w+::)?[A-Za-z_]\w*)\s*\([^;{}]*\)\s*(?:const\s*)?(?:noexcept\s*)?\{", re.M)


def scan_cpp(path: str, text: str) -> dict:
    exports = []
    for m in EXPORT_RE.finditer(text):
        line = text.count("\n", 0, m.start()) + 1
        exports.append({"name": m.group(3), "ret": re.sub(r"\s+", " ", m.group(2)).strip(), "args": re.sub(r"\s+", " ", m.group(4)).strip(), "line": line})
    types = [{"name": m.group(1), "line": text.count("\n", 0, m.start()) + 1} for m in CPP_TYPE_RE.finditer(text)]
    funcs = []
    if path.endswith((".cpp", ".cu", ".c")):
        for m in CPP_FUNC_RE.finditer(text):
            name = m.group(1)
            if name in ("if", "for", "while", "switch", "catch", "return"):
                continue
            funcs.append({"name": name, "line": text.count("\n", 0, m.start()) + 1})
    # exports defined inline in .cpp: `extern "C" ... __declspec(dllexport) T Name(` or inside extern "C" blocks
    for m in re.finditer(r"__declspec\(dllexport\)\s+([\w\s\*&]+?)\s*\b(\w+)\s*\(([^)]*)\)", text):
        line = text.count("\n", 0, m.start()) + 1
        exports.append({"name": m.group(2), "ret": re.sub(r"\s+", " ", m.group(1)).strip(), "args": re.sub(r"\s+", " ", m.group(3)).strip(), "line": line})
    return {"exports": exports, "types": types, "funcs": funcs, "summary": head_comment(text)}


def scan_py(path: str, text: str) -> dict:
    defs = []
    for i, ln in enumerate(text.split("\n"), 1):
        m = re.match(r"^(class|def|async def)\s+(\w+)", ln)
        if m:
            defs.append({"name": m.group(2), "kind": "class" if m.group(1) == "class" else "def", "line": i, "container": ""})
            continue
        m = re.match(r"^    (def|async def)\s+(\w+)", ln)
        if m and defs:
            cls = next((d["name"] for d in reversed(defs) if d["kind"] == "class"), "")
            defs.append({"name": m.group(2), "kind": "method", "line": i, "container": cls})
    summary = head_comment(text)
    m = re.match(r'\s*(?:#[^\n]*\n)*\s*(?:r|u)?("""|\'\'\')(.*?)(\1)', text, re.S)
    if m:
        summary = clean_comment(m.group(2))
    return {"defs": defs, "summary": summary}


def scan_hlsl(path: str, text: str) -> dict:
    markers = sorted(set(re.findall(r"//\s*(sparky:[\w\-]+)", text)))
    entry = re.search(r"\bfloat4\s+(Effect|Transition|Main|main|PSMain)\s*\(", text)
    return {"markers": markers, "entry": entry.group(1) if entry else "", "summary": head_comment(text)}


# --------------------------------------------------------------------------------------------------
# collectors
# --------------------------------------------------------------------------------------------------
class Repo:
    def __init__(self):
        self.files = discover()
        self.cs: dict[str, CsFile] = {}
        self.cpp: dict[str, dict] = {}
        self.py: dict[str, dict] = {}
        self.hlsl: dict[str, dict] = {}
        self.other: dict[str, dict] = {}
        self.content: dict[str, dict] = {}
        self.lines: dict[str, int] = {}
        self.texts: dict[str, str] = {}
        for p in self.files:
            r = rel(p)
            ext = p.suffix.lower()
            if r.startswith("SceneRenderer_shaders/"):
                continue
            if ext in CODE_EXT or ext in CONTENT_EXT:
                t = read_text(p)
                self.lines[r] = t.count("\n") + 1
                if ext == ".cs":
                    self.texts[r] = t
                    self.cs[r] = CsFile(r, t)
                elif ext in (".cpp", ".h", ".hpp", ".c", ".cu"):
                    self.cpp[r] = scan_cpp(r, t)
                    self.texts[r] = t
                elif ext == ".py":
                    self.py[r] = scan_py(r, t)
                elif ext == ".hlsl":
                    self.hlsl[r] = scan_hlsl(r, t)
                elif ext in CONTENT_EXT:
                    try:
                        self.content[r] = json.loads(t)
                    except Exception as e:  # keep going: report in the catalog
                        self.content[r] = {"_error": str(e)[:80]}
                else:
                    self.other[r] = {"summary": head_comment(t)}


def md_escape(s: str) -> str:
    return s.replace("|", "\\|").replace("\n", " ")


# --------------------------------------------------------------------------------------------------
# outputs
# --------------------------------------------------------------------------------------------------
def out_symbols(repo: Repo) -> str:
    rows = ["# kind\tname\tcontainer\tpath:line\taccess\tsignature-or-summary"]
    for path, f in sorted(repo.cs.items()):
        for t in f.types:
            rows.append(f"{t['kind'].split()[-1] if t['kind'].startswith('record') else t['kind']}\t{t['name']}\t{t['container'] or f.namespace}\t{path}:{t['line']}\t{t['access']}\t{t['summary']}")
        for m in f.members:
            rows.append(f"{m['kind']}\t{m['name']}\t{m['container']}\t{path}:{m['line']}\t{m['access']}\t{m['sig']}")
    for path, f in sorted(repo.cpp.items()):
        for e in f["exports"]:
            rows.append(f"export\t{e['name']}\t\t{path}:{e['line']}\tpublic\t{e['ret']} {e['name']}({e['args']})")
        for t in f["types"]:
            rows.append(f"cpp-type\t{t['name']}\t\t{path}:{t['line']}\t\t")
        for fn in f["funcs"]:
            rows.append(f"cpp-func\t{fn['name']}\t\t{path}:{fn['line']}\t\t")
    for path, f in sorted(repo.py.items()):
        for d in f["defs"]:
            rows.append(f"py-{d['kind']}\t{d['name']}\t{d['container']}\t{path}:{d['line']}\t\t")
    # dedupe exact duplicates (header + definition both declare an export)
    seen, out = set(), []
    for r in rows:
        if r not in seen:
            seen.add(r)
            out.append(r)
    return "\n".join(out) + "\n"


def module_files(repo: Repo) -> dict[str, list[str]]:
    mods: dict[str, list[str]] = defaultdict(list)
    for r in sorted(set(repo.lines) | set(repo.content)):
        mods[module_of(r)].append(r)
    return mods


def lang_of(path: str) -> str:
    return {".cs": "C#", ".cpp": "C++", ".h": "C++", ".hpp": "C++", ".c": "C", ".cu": "CUDA", ".py": "Python", ".hlsl": "HLSL",
            ".axaml": "AXAML", ".vert": "GLSL", ".frag": "GLSL", ".speffect": "effect", ".sptrans": "transition", ".spparticle": "particle"}.get(Path(path).suffix.lower(), "other")


def out_modules(repo: Repo, mods) -> str:
    o = ["# Modules (generated)", "",
         "One row per module. `lines` counts code files only (C#, C++, Python, HLSL, AXAML, GLSL). Per-file detail: `files/<module>.md`.", "",
         "| module | files | lines | languages | namespaces | biggest types (lines) |", "|---|---|---|---|---|---|"]
    for mod in sorted(mods):
        fl = mods[mod]
        code_lines = sum(repo.lines.get(f, 0) for f in fl if Path(f).suffix.lower() in CODE_EXT)
        langs = Counter(lang_of(f) for f in fl)
        ns = Counter(repo.cs[f].namespace for f in fl if f in repo.cs and repo.cs[f].namespace)
        agg: Counter = Counter()
        parts: Counter = Counter()
        for f in fl:
            if f in repo.cs:
                for t in repo.cs[f].types:
                    if not t["container"]:
                        agg[t["name"]] += t["end"] - t["line"] + 1
                        parts[t["name"]] += 1
        types = sorted(((v, k + (f" x{parts[k]} files" if parts[k] > 1 else "")) for k, v in agg.items()), reverse=True)
        o.append("| `{}` | {} | {} | {} | {} | {} |".format(
            mod, len(fl), code_lines, ", ".join(f"{k} {v}" for k, v in langs.most_common()),
            ", ".join(f"`{k}`" for k, _ in ns.most_common(3)),
            ", ".join(f"{n} ({s})" for s, n in types[:5])))
    return "\n".join(o) + "\n"


def out_module_page(repo: Repo, mod: str, files: list[str]) -> str:
    o = [f"# {mod} (generated file list)", ""]
    bydir: dict[str, list[str]] = defaultdict(list)
    for f in files:
        bydir[str(Path(f).parent.as_posix())].append(f)
    for d in sorted(bydir):
        o.append(f"## {d}/")
        for f in bydir[d]:
            name = Path(f).name
            n = repo.lines.get(f, 0)
            if f in repo.cs:
                c = repo.cs[f]
                tops = [t for t in c.types if not t["container"]]
                tdesc = ", ".join(f"{t['name']}" + (f" : {', '.join(t['bases'][:3])}" if t["bases"] else "") for t in tops[:6])
                if len(tops) > 6:
                    tdesc += f", +{len(tops) - 6} more"
                s = f"- `{name}` ({n}) {tdesc}"
                if c.summary:
                    s += f" - {md_escape(c.summary)}"
                if c.warn:
                    s += f"  [scan warning: {c.warn}]"
                o.append(s)
            elif f in repo.cpp:
                c = repo.cpp[f]
                bits = []
                if c["exports"]:
                    bits.append(f"{len(c['exports'])} exports")
                if c["types"]:
                    bits.append("types " + ", ".join(t["name"] for t in c["types"][:5]))
                o.append(f"- `{name}` ({n}) " + "; ".join(bits) + (f" - {md_escape(c['summary'])}" if c["summary"] else ""))
            elif f in repo.py:
                c = repo.py[f]
                top = [d["name"] for d in c["defs"] if d["kind"] in ("class", "def")][:6]
                o.append(f"- `{name}` ({n}) " + ", ".join(top) + (f" - {md_escape(c['summary'])}" if c["summary"] else ""))
            elif f in repo.hlsl:
                c = repo.hlsl[f]
                o.append(f"- `{name}` ({n}) {' '.join(c['markers'])}" + (f" - {md_escape(c['summary'])}" if c["summary"] else ""))
            elif f in repo.content:
                j = repo.content[f]
                o.append(f"- `{name}` {j.get('name', '')}".rstrip())
            else:
                o.append(f"- `{name}` ({n})")
        o.append("")
    return "\n".join(o)


def out_pinvoke(repo: Repo) -> str:
    # C# side
    imports: dict[str, list[tuple[str, str, int]]] = defaultdict(list)  # file -> [(dll, fn, line)]
    consts = {}
    for path, t in repo.texts.items():
        if not path.endswith(".cs"):
            continue
        for m in re.finditer(r'const\s+string\s+(\w+)\s*=\s*"([^"]+)"', t):
            consts[(path, m.group(1))] = m.group(2)
    own_dlls = {"SceneRenderer", "VideoDecoder", "AudioRT", "AudioIO", "Tracker"}
    def is_own(d: str) -> bool:
        return Path(d).stem.lower() in {x.lower() for x in own_dlls}
    for path, t in repo.texts.items():
        if not path.endswith(".cs") or "DllImport" not in t:
            continue
        for m in re.finditer(r'\[DllImport\(\s*([^,\)]+)[^\]]*\]\s*(?:\[[^\]]*\]\s*)*(?:public|internal|private)?\s*(?:static\s+)?(?:unsafe\s+)?(?:static\s+)?extern\s+[\w\<\>\[\]\?\*\.\s]+?\s(\w+)\s*\(', t, re.S):
            arg = m.group(1).strip()
            dll = arg.strip('"') if arg.startswith('"') else None
            if dll is None:
                # same file first, then a sibling file in the same folder (partial classes share one `Dll` constant), then anywhere
                pdir = str(Path(path).parent)
                dll = (consts.get((path, arg))
                       or next((v for (p, k), v in sorted(consts.items()) if k == arg and str(Path(p).parent) == pdir), None)
                       or next((v for (p, k), v in sorted(consts.items()) if k == arg), arg))
            line = t.count("\n", 0, m.start()) + 1
            imports[path].append((dll, m.group(2), line))
    # native side
    exports: dict[str, dict] = {}
    for path, c in repo.cpp.items():
        for e in c["exports"]:
            exports.setdefault(e["name"], {**e, "file": path})
    o = ["# Native boundary (generated)", "",
         "C# `[DllImport]` declarations vs. exported functions found in `Native/`. When you add/rename/remove a native export,"
         " the matching C# `extern` must change in the same commit; the rebuilt DLL must be copied next to the exe (see BuildDlls.py).", "",
         "## C# imports of the app's own native DLLs", ""]
    for path in sorted(imports):
        own = [(d, f, l) for (d, f, l) in imports[path] if is_own(d)]
        if not own:
            continue
        o.append(f"### `{path}`  ({len(own)} imported function{'s' if len(own) != 1 else ''})")
        dlls = sorted({d for d, _, _ in own})
        o.append("DLL: " + ", ".join(f"`{d}`" for d in dlls))
        o.append("")
        o.append(", ".join(f"`{f}`:{l}" for (_, f, l) in own))
        o.append("")
    o.append("## System DLL imports (user32, kernel32, gdi32, ...)")
    o.append("")
    sysc = Counter()
    for path, lst in imports.items():
        for d, f, l in lst:
            if not is_own(d):
                sysc[(path, d)] += 1
    for (path, d), n in sorted(sysc.items()):
        o.append(f"- `{path}`: {n} from `{d}`")
    o.append("")
    own_imported = {f for lst in imports.values() for (d, f, l) in lst if is_own(d)}
    o.append("## Integrity check")
    o.append("")
    missing = sorted(own_imported - set(exports))
    unused = sorted(set(exports) - own_imported)
    o.append(f"- C# imports with no matching export found by the scanner ({len(missing)}): " + (", ".join(f"`{m}`" for m in missing) if missing else "none"))
    o.append("  (the scanner only sees `*_API` / `__declspec(dllexport)` declarations: a few misses are normal; check the name in `Native/` with grep)")
    o.append(f"- Native exports not imported by C# ({len(unused)}): " + (", ".join(f"`{m}`" for m in unused[:80]) + (" ..." if len(unused) > 80 else "") if unused else "none"))
    o.append("")
    o.append("## Native exports by file")
    o.append("")
    byfile: dict[str, list[dict]] = defaultdict(list)
    for e in exports.values():
        byfile[e["file"]].append(e)
    for path in sorted(byfile):
        o.append(f"### `{path}` ({len(byfile[path])})")
        for e in sorted(byfile[path], key=lambda x: x["line"]):
            o.append(f"- `{e['ret']} {e['name']}({md_escape(e['args'])})` :{e['line']}")
        o.append("")
    return "\n".join(o)


def out_mcp(repo: Repo) -> str:
    str_consts: dict[tuple[str, str], str] = {}
    str_consts_by_name: dict[str, str] = {}
    def decode_lits(expr: str) -> str:
        val = "".join(re.findall(r'"((?:[^"\\]|\\.)*)"', expr))
        val = val.replace("\\n", " ").replace('\\"', '"').replace("\\\\", "\\")
        return clean_comment(val)

    for path, t in repo.texts.items():
        if not path.startswith("Features/Mcp/") or not path.endswith(".cs"):
            continue
        for m in re.finditer(r'\bconst\s+string\s+(\w+)\s*=\s*((?:@?\$?"(?:[^"\\]|\\.)*"\s*\+?\s*)+)\s*;', t):
            val = decode_lits(m.group(2))
            str_consts[(path, m.group(1))] = val
            str_consts_by_name.setdefault(m.group(1), val)

    def resolve_const(path: str, ref: str) -> str:
        name = ref.split(".")[-1]
        return str_consts.get((path, name)) or str_consts_by_name.get(name, "")

    rows = []
    simple_rows = []
    for path, t in repo.texts.items():
        if not path.startswith("Features/Mcp/") or not path.endswith(".cs"):
            continue
        for m in re.finditer(r'(?<![\w\.])(?:\w+\.)?(AddExternal|Add)\(\s*"([a-z][a-z0-9_]+)"\s*,\s*((?:@?\$?"(?:[^"\\]|\\.)*"\s*\+?\s*)+)', t):
            line = t.count("\n", 0, m.start()) + 1
            desc = decode_lits(m.group(3))
            if len(desc) < 25 and m.group(1) == "Add":
                continue  # a plain collection .Add("a", "b"), not a tool registration
            rows.append((m.group(2), path, line, m.group(1), desc))
        for m in re.finditer(r'(?<![\w\.])(?:\w+\.)?(AddExternal)\(\s*"([a-z][a-z0-9_]+)"\s*,\s*([A-Za-z_][\w\.]*)', t):
            line = t.count("\n", 0, m.start()) + 1
            desc = resolve_const(path, m.group(3))
            if desc:
                rows.append((m.group(2), path, line, m.group(1), desc))
        if path == "Features/Mcp/Simple/SimpleMcpTools.cs":
            for m in re.finditer(r'\badd\(\s*"([a-z][a-z0-9_]+)"\s*,\s*((?:@?\$?"(?:[^"\\]|\\.)*"\s*\+?\s*)+)', t):
                line = t.count("\n", 0, m.start()) + 1
                simple_rows.append((m.group(1), path, line, decode_lits(m.group(2))))
            for m in re.finditer(r'\badd\(\s*"([a-z][a-z0-9_]+)"\s*,\s*([A-Za-z_][\w\.]*)', t):
                line = t.count("\n", 0, m.start()) + 1
                desc = resolve_const(path, m.group(2))
                if desc:
                    simple_rows.append((m.group(1), path, line, desc))
    rows.sort()
    simple_rows.sort()
    o = ["# MCP tools (generated)", "",
         "Every tool the editor's MCP server (`Features/Mcp/`, http://127.0.0.1:47600/mcp) registers. "
         "Default `--mcp-mode=simple` registers the generic tools from `SimpleMcpTools.cs`; `--mcp-mode=full` registers the legacy tools (`Add` is called inside `McpTools.cs`, `AddExternal` is the internal wrapper the other `Mcp*.cs` files use to register into the same table). "
         "Full schemas are in the registration calls themselves; the AI-facing manuals are `McpGuide.cs`, `Creator/CreatorGuide.cs` and `Features/Panels/ScriptPanel/Docs/ScriptGuide.md`.", "",
         f"## Simple-mode tools (`--mcp-mode=simple`, default) — {len(simple_rows)} tools", "",
         "| tool | registered at | description (first sentence) |", "|---|---|---|"]
    for name, path, line, desc in simple_rows:
        o.append(f"| `{name}` | `{path}:{line}` | {md_escape(desc)} |")
    o += ["", f"## Full-mode tools (`--mcp-mode=full`) — {len(rows)} tools found", "",
          "| tool | registered at | via | description (first sentence) |", "|---|---|---|---|"]
    for name, path, line, kind, desc in rows:
        o.append(f"| `{name}` | `{path}:{line}` | {kind} | {md_escape(desc)} |")
    return "\n".join(o) + "\n"


def out_content(repo: Repo) -> str:
    groups: dict[str, list[tuple[str, dict]]] = defaultdict(list)
    for p, j in repo.content.items():
        groups[Path(p).suffix.lower()].append((p, j))
    o = ["# Content catalog (generated)", "",
         "Effects, transitions and particle presets are DATA FILES, not code: drop a file in `Effects/`, `Transitions/` or `Particles/` and it appears in the app "
         "(see `EffectLibrary`, `TransitionLibrary`, `ParticleLibrary`). Ids below are what scripts and the MCP `get_catalog` use.", ""]
    titles = {".speffect": "Effects (`.speffect` + `.hlsl`)", ".sptrans": "Transitions (`.sptrans` + `.hlsl`)", ".spparticle": "Particle presets (`.spparticle`)"}
    for ext in (".speffect", ".sptrans", ".spparticle"):
        items = sorted(groups.get(ext, []), key=lambda x: (str(x[1].get("category", "")), str(x[1].get("id", x[0]))))
        o.append(f"## {titles[ext]} - {len(items)} files")
        o.append("")
        cat = None
        for p, j in items:
            if j.get("_error"):
                o.append(f"- `{p}`: INVALID JSON ({j['_error']})")
                continue
            c = j.get("category", "?")
            if c != cat:
                cat = c
                o.append(f"### {c}")
            params = j.get("params") or []
            pn = ", ".join(str(x.get("name")) for x in params if isinstance(x, dict))
            extra = []
            if j.get("shader"):
                sp = (Path(p).parent / j["shader"]).as_posix()
                h = repo.hlsl.get(sp)
                extra.append(f"shader `{j['shader']}`" + (f" [{' '.join(h['markers'])}]" if h and h["markers"] else ""))
            if j.get("extends"):
                extra.append(f"extends `{j['extends']}`")
            if j.get("section"):
                extra.append(f"section `{j['section']}`")
            if ext == ".spparticle":
                pn = pn or f"{len(j.get('settings') or {})} settings"
            o.append(f"- `{j.get('id', Path(p).stem)}` ({md_escape(str(j.get('name', '')))}) `{p}`" + (" - " + "; ".join(extra) if extra else "") + (f" - params: {pn}" if pn else ""))
        o.append("")
    return "\n".join(o)


def build_namespace_map(repo: Repo) -> tuple[dict[str, str], dict[str, Counter]]:
    """namespace -> owning module, for namespaces that (almost) one module declares; the rest are 'shared' and not used for edges"""
    votes: dict[str, Counter] = defaultdict(Counter)
    for path, f in repo.cs.items():
        if f.namespace:
            votes[f.namespace][module_of(path)] += 1
    owned, shared = {}, {}
    for ns, c in votes.items():
        top, n = c.most_common(1)[0]
        if n / sum(c.values()) >= 0.8:
            owned[ns] = top
        else:
            shared[ns] = c
    return owned, shared


def out_deps(repo: Repo) -> str:
    nsmap, shared = build_namespace_map(repo)
    keys = sorted(nsmap, key=len, reverse=True)

    def resolve(name: str) -> str | None:
        for k in keys:
            if name == k or name.startswith(k + "."):
                return nsmap[k]
        return None

    edges: Counter = Counter()
    for path, f in repo.cs.items():
        me = module_of(path)
        for u in f.usings:
            if u.startswith("SparkyEdit"):
                tgt = resolve(u)
                if tgt and tgt != me:
                    edges[(me, tgt)] += 1
        for m in re.finditer(r"\bSparkyEdit(?:\.\w+)+", repo.texts[path]):
            tgt = resolve(m.group(0))
            if tgt and tgt != me:
                edges[(me, tgt)] += 1
    out_deg: dict[str, list] = defaultdict(list)
    in_deg: Counter = Counter()
    for (a, b), n in edges.items():
        out_deg[a].append((n, b))
        in_deg[b] += n
    o = ["# Module dependencies (generated)", "",
         "`A -> B (n)`: code in A refers to namespaces owned by B, n times (`using` lines + fully qualified names). "
         "Heuristic: it shows direction and weight, not exact call counts. Modules with a high 'used by' total are the ones where a change ripples. "
         "Types in a namespace that several modules share (listed at the bottom, e.g. plain `SparkyEdit`) cannot be attributed and are left out, so some real couplings are missing.", "",
         "## Most depended-on modules", ""]
    for b, n in in_deg.most_common(15):
        o.append(f"- `{b}`: {n} references")
    o += ["", "## Per module: what it uses", ""]
    for a in sorted(out_deg):
        lst = sorted(out_deg[a], reverse=True)[:10]
        o.append(f"- `{a}` -> " + ", ".join(f"`{b}` ({n})" for n, b in lst))
    o += ["", "## Namespace -> module (namespaces owned by one module)", ""]
    for ns in sorted(nsmap):
        o.append(f"- `{ns}` -> `{nsmap[ns]}`")
    o += ["", "## Shared namespaces (declared by several modules, so NOT a reliable module signal; excluded from the edges above)", ""]
    for ns in sorted(shared):
        o.append(f"- `{ns}`: " + ", ".join(f"`{m}` ({n})" for m, n in shared[ns].most_common(6)))
    return "\n".join(o) + "\n"


def out_selftests(repo: Repo) -> str:
    o = ["# Command-line self tests (generated)", "",
         "`SparkyEdit <flag> [args]` (or `SparkyEdit.exe <flag> [args]` on Windows) runs a test without opening the editor (wired in `Program.cs`). Most need no media files and no GPU.", "",
         "| flag | class | file | Python reference compared against | what it checks (class summary) |", "|---|---|---|---|---|"]
    for path, t in sorted(repo.texts.items()):
        if not path.startswith("Dev/SelfTests/"):
            continue
        for m in re.finditer(r'const\s+string\s+Flag\s*=\s*"(--[\w\-]+)"', t):
            cls = next((x for x in repo.cs[path].types if x["line"] <= t.count("\n", 0, m.start()) + 1 <= x["end"]), None)
            ref = sorted(set(re.findall(r"Dev/Reference/\w+\.py|tests/\w+\.py", t)))
            o.append(f"| `{m.group(1)}` | `{cls['name'] if cls else '?'}` | `{path}` | {', '.join(f'`{r}`' for r in ref) or '-'} | {md_escape(cls['summary'] if cls else '')} |")
    o += ["", "Python-side tests and references live in `tests/` and `Dev/Reference/` (the C# motion code is checked against a Python reference). "
          "Native: `Dev/ChainPlannerTest.cpp`, `Dev/sampler_validation.cpp`, `Dev/TimelineCoreTest.cs`, `Dev/blend_test.py`."]
    return "\n".join(o) + "\n"


def out_shader_dumps(repo: Repo) -> str:
    return "\n".join([
        "# SceneRenderer_shaders/ (generated)",
        "",
        "These hash-named files are **compiler input dumps** written by the native renderer (first line `// shader '<name>' (<compiler>), thread <id>`), "
        "named by a hash of the final source. They are a gitignored debugging artefact, NOT source: do not edit them and do not read them to learn how effects work "
        "(read `Native/SceneRenderer/Shaders/` and `Effects/`, `Transitions/` instead). Safe to delete; the renderer rewrites them.",
        "",
    ])


def out_design_notes(repo: Repo) -> str:
    """The codebase's own design contracts: `Blueprint` files (interfaces, data shapes, rules) and long '// ====' banners. Short 3-line banners are just section dividers and are ignored."""
    banners = []
    for path, t in sorted(repo.texts.items()):
        if not path.endswith(".cs"):
            continue
        lines = t.split("\n")
        for i, l in enumerate(lines[:600]):
            if not re.match(r"\s*//\s*={10,}", l):
                continue
            j, title, end = i + 1, "", None
            while j < min(len(lines), i + 150):
                m = lines[j].strip()
                if re.match(r"//\s*={10,}", m):
                    end = j
                    break
                if not m.startswith("//"):
                    break
                body = m.lstrip("/").strip(" -")
                if body and not title and not re.match(r"-{5,}", body):
                    title = body
                j += 1
            if end is not None and end - i + 1 >= 8:
                banners.append((path, i + 1, end - i + 1, title))
            break
    blue = sorted(p for p in repo.cs if re.search(r"(^|/)Blueprint/|Blueprint\.cs$|\.Blueprint\.cs$|Contract\.cs$", p))
    o = ["# Design contracts (generated)", "",
         "The codebase states its own architecture in two places. **Read the relevant one before changing the area it covers.**", "",
         "## 1. Blueprint / contract files", "",
         "Interfaces, data shapes and the rules an implementation must keep. Convention: a panel's `Blueprint/` folder (or a `*.Blueprint.cs` / `*.Contract.cs` file) is the contract; "
         "`Core/` implements it, `Features/` is UI and input on top of it. Format: `path (lines) types`.", ""]
    for path in blue:
        c = repo.cs[path]
        tops = [t["name"] for t in c.types if not t["container"]]
        o.append(f"- `{path}` ({c.lines}) " + ", ".join(tops[:8]) + (f", +{len(tops) - 8}" if len(tops) > 8 else ""))
    o += ["", "## 2. Long banner comments (`// ======` blocks of 8+ lines)", "",
          "A banner at the top of a file states the model, the numbered rules it relies on, or the file format. Format: `path:line (length) title`.", ""]
    for path, line, n, title in banners:
        o.append(f"- `{path}:{line}` ({n}) {md_escape(title[:170])}")
    return "\n".join(o) + "\n"


def out_envvars(repo: Repo) -> str:
    """Every SPARKY_* / SPARKYEDIT_* environment variable the code reads, where, and the comment next to it."""
    found: dict[str, list[tuple[str, int, str]]] = defaultdict(list)
    for path in sorted(set(repo.texts) | set(repo.py)):
        t = repo.texts.get(path) or read_text(ROOT / path)
        lines = t.split("\n")
        for i, ln in enumerate(lines):
            for m in re.finditer(r'["\'](SPARKY(?:EDIT)?_[A-Z0-9_]+)["\']', ln):
                note = ""
                cm = re.search(r"(?://|#)\s*(.+)$", ln)
                if cm and m.start() < cm.start():
                    note = cm.group(1)
                elif i > 0 and re.match(r"\s*(//|#)", lines[i - 1]):
                    note = lines[i - 1].strip().lstrip("/# ")
                found[m.group(1)].append((path, i + 1, note))
    o = ["# Environment variables (generated)", "",
         "Switches the code reads (`SPARKYEDIT_*` mostly renderer / diagnostics, `SPARKY_*` MCP, AI workers, logging). "
         "Set them before starting SparkyEdit / SparkyEdit.exe. Format: name - first use, count; comment found next to it (if any).", ""]
    for name in sorted(found):
        uses = found[name]
        note = next((n for (_, _, n) in uses if n), "")
        o.append(f"- `{name}` - `{uses[0][0]}:{uses[0][1]}`" + (f" (+{len(uses) - 1} more)" if len(uses) > 1 else "") + (f" - {md_escape(clean_comment(note))}" if note else ""))
    return "\n".join(o) + "\n"


README = """# Generated index - how to use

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
- all types that derive from X: `grep -P '^(class|struct)\\t' symbols.tsv | grep ': X'` is not available (bases are in files/*.md); use `grep -rn ': X' docs/ai/generated/files/`
- everything in one file: `grep -F 'Features/Mcp/McpServer.cs:' symbols.tsv`
- all public members of a type: `awk -F'\\t' '$3=="TypeName" && $5 ~ /public/' symbols.tsv`
"""


def build_all(repo: Repo) -> dict[str, str]:
    out: dict[str, str] = {}
    out["README.md"] = README
    mods = module_files(repo)
    out["modules.md"] = out_modules(repo, mods)
    for mod, files in sorted(mods.items()):
        out["files/" + mod.replace("/", "_").replace("(", "").replace(")", "") + ".md"] = out_module_page(repo, mod, files)
    out["symbols.tsv"] = out_symbols(repo)
    out["pinvoke.md"] = out_pinvoke(repo)
    out["mcp_tools.md"] = out_mcp(repo)
    out["content_catalog.md"] = out_content(repo)
    out["deps.md"] = out_deps(repo)
    out["selftests.md"] = out_selftests(repo)
    out["shader_dumps.md"] = out_shader_dumps(repo)
    out["design_notes.md"] = out_design_notes(repo)
    out["envvars.md"] = out_envvars(repo)
    return out


def main(argv: list[str]) -> int:
    repo = Repo()
    out = build_all(repo)
    if "--stats" in argv:
        for k in sorted(out):
            print(f"{len(out[k]) // 1024:6d} KB  {k}")
        print(f"{sum(len(v) for v in out.values()) // 1024:6d} KB  TOTAL ({len(out)} files)")
        return 0
    if "--check" in argv:
        stale = []
        for k, v in out.items():
            p = OUT_DIR / k
            if not p.exists() or read_text(p) != v:
                stale.append(k)
        existing = {rel(p)[len(rel(OUT_DIR)) + 1:] for p in OUT_DIR.rglob("*") if p.is_file()} if OUT_DIR.exists() else set()
        stale += sorted(existing - set(out))
        if stale:
            print("docs/ai/generated is out of date: " + ", ".join(stale[:10]) + (" ..." if len(stale) > 10 else ""))
            print("run: python tools/gen_ai_index.py")
            return 1
        print("docs/ai/generated is up to date")
        return 0
    if OUT_DIR.exists():
        for p in sorted(OUT_DIR.rglob("*"), reverse=True):
            if p.is_file():
                p.unlink()
    for k, v in out.items():
        p = OUT_DIR / k
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(v, encoding="utf-8", newline="\n")
    warns = [(p, f.warn) for p, f in repo.cs.items() if f.warn]
    ncs = len(repo.cs)
    print(f"wrote {len(out)} files to {rel(OUT_DIR)}  ({ncs} C# files, {sum(len(f.types) for f in repo.cs.values())} types, "
          f"{sum(len(f.members) for f in repo.cs.values())} members)")
    for p, w in warns[:20]:
        print(f"  scan warning: {p}: {w}")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
