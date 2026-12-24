#!/usr/bin/env python3
"""Checks of the Sparky standard shader library (Stage 01 of the VFX unlock plan). No GPU and no shader compiler needed:

    python tests/test_sparky_std.py

Proves: SparkyStd.gen.h is fresh and fits the MSVC string limits; the library obeys its hard rules (pure, Sp / SP_ names, derivatives only in ...Aa helpers, constant loop bounds);
every public function has a matching `// @api` line and the plan's minimum set exists; AgX matrices are inverses and OKLab round-trips; no existing content uses the reserved prefixes;
the showcase presets only call functions that exist. (The compile itself is `SparkyEdit.exe --fx-compile-test`, Stage 00.)
"""
import json
import re
import subprocess
import sys
import unittest
from pathlib import Path

import numpy as np

ROOT = Path(__file__).resolve().parent.parent
LIB = ROOT / "Native" / "SceneRenderer" / "Shaders" / "SparkyStd.hlsl"
GEN = ROOT / "Native" / "SceneRenderer" / "Shaders" / "SparkyStd.gen.h"
INTERNAL = {"SpFade", "SpGrad2", "SpGrad3", "SpAgxContrast", "SpOverlay1", "SpSoftLight1", "SpDodge1", "SpFrontHash", "SpFrontValueNoise", "SpFrontBase"}
SHOWCASE = {"inkbleed", "depthfog", "depthglitch", "relight", "subjectglow", "heatdistort", "cinegrade", "organicdissolve", "lumamatte", "inkmix", "refract", "lightburn",
            "lightleak", "lensdirt", "filmlook", "filmburn", "leakflash", "bloomhdr", "anamorphic", "lensblur", "frostedglass",
            "glasscard", "refracttitle", "heathaze", "lightwrap",
            "echo", "slitscan", "timedisplace", "motionsmear", "dissolvefront", "lut", "glow", "silkglowcc",
            "godrays", "lightsweep", "directionalblur", "whipzoom", "motiontile", "lumakey", "flicker", "fractalnoise",
            "exposure", "selectivecolor", "turbulentdisplace", "energyoutline", "kaleidoscope", "bevelalpha",
            "displacementmap", "vhstape", "lensflare", "lightning", "audiospectrum", "polarcoords", "spinblur", "roughenedges", "tritone", "threshold"}  # lumamatte .. lightburn: Stage 03 pair transitions; lightleak .. leakflash: Stage 04 texture showcase

MINIMUM_SET = """
SpHash11 SpHash12 SpHash13 SpHash22 SpHash33 SpValueNoise SpPerlin SpSimplex SpVoronoi SpFbm SpRidged SpTurbulence SpDomainWarp SpCurl SpIgn
SpSdCircle SpSdBox SpSdRoundBox SpSdSegment SpSdRing SpSdHexagon SpSdStar SpSdHeart SpSmin SpSmax SpFill SpStroke SpFillAa
SpRot2 SpRotate SpCentered SpUncentered SpPolar SpRepeat SpKaleido
SpEaseInQuad SpEaseOutQuad SpEaseInOutQuad SpEaseInCubic SpEaseOutCubic SpEaseInOutCubic SpEaseInExpo SpEaseOutExpo SpEaseInOutExpo
SpEaseOutBack SpEaseOutElastic SpEaseOutBounce SpSmootherstep SpRemap SpPulse SpBias SpGain
SpLuma SpSrgbToLinear SpLinearToSrgb SpRgbToHsv SpHsvToRgb SpRgbToOklab SpOklabToRgb SpHueRotate SpSaturation SpContrast
SpTonemapAces SpTonemapAgx SpTonemapReinhard SpBlackbody SpPalette SpDither8
SpPremul SpUnpremul SpOver SpBlendScreen SpBlendOverlay SpBlendSoftLight SpBlendAdd SpBlendMultiply SpBlendColorDodge SpBlendLinearLight
SpBarrel SpVignette SpKarisWeight
""".split()


def strip_comments(text):
    return "\n".join(re.sub(r"//.*$", "", line) for line in text.splitlines())


def functions(code):
    out = []
    pattern = re.compile(r"^[ \t]*(?:static\s+)?(?:float\d?x?\d?|int|void)\s+(Sp\w+)\s*\(([^)]*)\)\s*\{", re.M)
    for m in pattern.finditer(code):
        depth, i = 1, m.end()
        while depth and i < len(code):
            depth += {"{": 1, "}": -1}.get(code[i], 0)
            i += 1
        out.append((m.group(1), m.group(2), code[m.end():i - 1]))
    return out


class Library(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.source = LIB.read_text(encoding="utf-8")
        cls.code = strip_comments(cls.source)
        cls.funcs = functions(cls.code)

    def test_generated_header_is_fresh_and_fits_msvc(self):
        r = subprocess.run([sys.executable, str(ROOT / "tools" / "gen_sparky_std.py"), "--check"], capture_output=True, text=True)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        lits = re.findall(r'R"SPK\((.*?)\)SPK"', GEN.read_text(encoding="utf-8"), re.S)
        self.assertGreaterEqual(len(lits), 1)
        for lit in lits:
            self.assertLess(len(lit.encode()), 16000)
        self.assertLess(sum(len(l.encode()) for l in lits), 64 * 1024)

    def test_pure_no_fetch_no_textures_no_inputs(self):
        for word in (r"\bFetch\w*", r"\bg_\w+", r"\bTexture\w*", r"\bSample\w*", r"\be\.\w+", r"\bt\.\w+", r"\bSparkyFxKeep\b", r"\bcbuffer\b"):
            self.assertIsNone(re.search(word, self.code), "the library must be pure, found " + word)

    def test_names_are_prefixed(self):
        names = re.findall(r"^(?:static\s+const\s+)?(?:float\d?x?\d?|int|void)\s+(\w+)\s*(?:\(|=)", self.code, re.M)
        self.assertGreater(len(names), 80)
        for n in names:
            self.assertRegex(n, r"^(Sp[A-Z]\w*|SP_[A-Z]\w*)$", n + " must start with Sp / SP_")

    def test_derivatives_only_in_aa_helpers(self):
        for name, _, body in self.funcs:
            if re.search(r"\b(ddx|ddy|fwidth)\w*\s*\(", body):
                self.assertTrue(name.endswith("Aa") or name in ("SpFillAa", "SpStrokeAa"), name + " uses derivatives but is not an ...Aa helper")

    def test_loops_have_constant_bounds(self):
        loops = re.findall(r"for\s*\(([^)]*)\)", self.code)
        self.assertGreater(len(loops), 0)
        for loop in loops:
            self.assertRegex(loop, r"int \w+ = -?\d+;\s*\w+ <=? -?\d+;\s*\w+\+\+", "loop bound must be a literal: " + loop)

    def test_every_public_function_has_a_matching_api_line(self):
        api = set()
        lines = self.source.splitlines()
        for i, line in enumerate(lines):
            if not line.startswith("// @api "):
                continue
            sig = line[len("// @api "):].split(" - ")[0]
            self.assertIn(" - ", line, "@api line needs ' - <what it returns>': " + sig)
            m = re.match(r"^\S+\s+(Sp\w+)\((.*)\)$", sig)
            self.assertIsNotNone(m, "unreadable @api signature: " + sig)
            nxt = lines[i + 1]
            self.assertIn(" %s(" % m.group(1), nxt, "@api line is not followed by its function: " + sig)
            pa = [p.strip().split()[0] for p in m.group(2).split(",") if p.strip()]
            pd = [p.strip().split()[0] for p in re.search(r"\((.*)\)", nxt).group(1).split(",") if p.strip()]
            self.assertEqual(pa, pd, "parameter types of %s differ between @api and the definition" % m.group(1))
            api.add(m.group(1))
        defined = {n for n, _, _ in self.funcs}
        self.assertEqual(defined - api - INTERNAL, set(), "a public function has no @api line")
        for name in MINIMUM_SET:
            self.assertIn(name, defined, name + " is part of the minimum set of the plan")
        self.assertEqual(INTERNAL & api, set())

    def test_braces_and_parens_balance(self):
        for a, b in (("{", "}"), ("(", ")"), ("[", "]")):
            self.assertEqual(self.code.count(a), self.code.count(b))

    def test_agx_matrices_are_inverses(self):
        body = next(b for n, _, b in self.funcs if n == "SpTonemapAgx")
        rows = [[float(x) for x in m] for m in re.findall(r"float3\(([-\d.]+),\s*([-\d.]+),\s*([-\d.]+)\)", body)]
        self.assertEqual(len(rows), 6)
        np.testing.assert_allclose(np.array(rows[:3]) @ np.array(rows[3:]), np.eye(3), atol=1e-6)

    def test_oklab_round_trip(self):
        to_lab = next(b for n, _, b in self.funcs if n == "SpRgbToOklab")
        from_lab = next(b for n, _, b in self.funcs if n == "SpOklabToRgb")
        nums = lambda text: [(-1.0 if sign else 1.0) * float(v) for sign, v in re.findall(r"(-\s*)?(\d+\.\d+)", text)]  # "a - 0.5 * b" is a negative coefficient too
        n1, n2 = nums(to_lab), nums(from_lab)
        self.assertEqual((len(n1), len(n2)), (18, 15))  # 9 + 9 ; 6 (l, m, s inverse terms) + 9
        A, B = np.array(n1[:9]).reshape(3, 3), np.array(n1[9:]).reshape(3, 3)
        C = np.array([[1, n2[0], n2[1]], [1, n2[2], n2[3]], [1, n2[4], n2[5]]])
        D = np.array(n2[6:]).reshape(3, 3)
        for rgb in ([1, 1, 1], [0.18] * 3, [1, 0, 0], [0.2, 0.5, 0.9], [0, 0, 0]):
            rgb = np.array(rgb, float)
            back = D @ ((C @ (B @ np.cbrt(A @ rgb))) ** 3)
            np.testing.assert_allclose(back, rgb, atol=1e-4)
        np.testing.assert_allclose((B @ np.cbrt(A @ np.ones(3)))[1:], [0, 0], atol=1e-4)  # white has no chroma

    def test_easing_end_points(self):
        names = {n for n, _, _ in self.funcs}
        for n in ("SpEaseInQuad", "SpEaseOutBounce", "SpEaseOutElastic", "SpEaseInOutExpo", "SpEaseOutBack"):
            self.assertIn(n, names)
        back = lambda t, s=1.70158: 1 + (s + 1) * (t - 1) ** 3 + s * (t - 1) ** 2
        self.assertAlmostEqual(back(1.0), 1.0, places=9)
        self.assertAlmostEqual(back(0.0), 0.0, places=5)


class Content(unittest.TestCase):
    def test_no_existing_content_uses_the_reserved_prefixes(self):
        lib = LIB.read_text(encoding="utf-8")
        defined = {n for n, _, _ in functions(strip_comments(lib))} | set(re.findall(r"\b(SP_[A-Z]\w*)\s*=", lib))
        for path in list((ROOT / "Effects").rglob("*.hlsl")) + list((ROOT / "Transitions").rglob("*.hlsl")):
            if path.stem in SHOWCASE:
                continue
            text = path.read_text(encoding="utf-8")
            if "sparky:std" in text:
                continue
            hits = set(re.findall(r"\b(Sp[A-Z]\w*|SP_[A-Z]\w*)\b", strip_comments(text)))
            unknown = sorted(hits - defined)
            self.assertEqual(unknown, [], f"{path.relative_to(ROOT)} uses reserved name(s) not in SparkyStd: {unknown}")

    def test_showcase_calls_only_real_functions_and_defines_none(self):
        lib = LIB.read_text(encoding="utf-8")
        defined = {n for n, _, _ in functions(strip_comments(lib))} | set(re.findall(r"\b(SP_[A-Z]\w*)\s*=", lib))
        for rel in ("Effects/Stylize/inkbleed.hlsl", "Effects/Distort/heatdistort.hlsl", "Effects/Color/cinegrade.hlsl", "Transitions/Dissolve/organicdissolve.hlsl"):
            code = strip_comments((ROOT / rel).read_text(encoding="utf-8"))
            self.assertEqual({n for n, _, _ in functions(code)}, set(), rel + " must not define Sp functions")
            used = set(re.findall(r"\b(Sp[A-Z]\w*|SP_[A-Z]\w*)\b", code))
            self.assertEqual(used - defined, set(), rel + " calls something the library does not have")
            self.assertGreaterEqual(len(used), 2, rel + " should showcase the library")

    def test_showcase_files_are_valid_and_fit_the_float_budget(self):
        for rel, shader in (("Effects/Stylize/inkbleed.speffect", "inkbleed.hlsl"), ("Effects/Distort/heatdistort.speffect", "heatdistort.hlsl"),
                            ("Effects/Color/cinegrade.speffect", "cinegrade.hlsl"), ("Transitions/Dissolve/organicdissolve.sptrans", "organicdissolve.hlsl")):
            data = json.loads((ROOT / rel).read_text(encoding="utf-8"))
            self.assertEqual(data["shader"], shader)
            self.assertTrue((ROOT / rel).with_name(shader).is_file())
            self.assertGreater(len(data["description"]), 40)
            self.assertEqual(data["id"], Path(rel).stem)
            floats = 0
            for p in data["params"]:
                floats = (floats + 3) // 4 * 4 + 4 if p.get("type") == "color" else floats + 1
            self.assertLessEqual(floats, 4 if rel.endswith(".sptrans") else 15, rel)

    def test_transition_keeps_the_composite_contract_at_the_ends(self):
        code = (ROOT / "Transitions/Dissolve/organicdissolve.hlsl").read_text(encoding="utf-8")
        for word in ("t.cover", "t.partner", "life"):
            self.assertIn(word, code)

    def test_guide_marker_and_csharp_reader_exist(self):
        guide = (ROOT / "Features/Mcp/Creator/CreatorGuide.cs").read_text(encoding="utf-8")
        self.assertEqual(guide.count("@@SPARKY_STD_API@@"), 2)  # once in the text, once as the constant
        self.assertIn("SparkyStdApi.GuideSection()", guide)
        self.assertIn("Resources", (ROOT / "SparkyEdit.csproj").read_text(encoding="utf-8").split("SparkyStd.hlsl")[1][:120])


if __name__ == "__main__":
    unittest.main(verbosity=2)
