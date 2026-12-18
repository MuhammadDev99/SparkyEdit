#!/usr/bin/env python3
"""
Static content validator for SparkyEdit Effects, Transitions, and Particles.

Checks:
  - Every .speffect, .sptrans, and .spparticle parses as valid UTF-8 JSON.
  - Required non-empty 'id' and 'name' fields, with unique 'id' per category.
  - Referenced shader / multi-pass shader / scene template files exist and are non-empty.
  - Numeric 'params' with min/max/default satisfy min <= default <= max.
  - Particle 'extends' references an existing particle preset id.

Standard library only. Exit code 0 = all passed.
"""
import glob
import json
import os
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def check_params(rel: str, params: object, failures: list[str]) -> None:
    if not isinstance(params, list):
        failures.append(f"{rel}: 'params' is not a list")
        return
    for idx, p in enumerate(params):
        if not isinstance(p, dict):
            failures.append(f"{rel}: params[{idx}] is not an object")
            continue
        pname = p.get("name", f"#{idx}")
        pmin = p.get("min")
        pmax = p.get("max")
        pdef = p.get("default")
        if isinstance(pmin, (int, float)) and isinstance(pmax, (int, float)):
            if pmin > pmax + 1e-5:
                failures.append(f"{rel}: param '{pname}' has min ({pmin}) > max ({pmax})")
            if isinstance(pdef, (int, float)) and not isinstance(pdef, bool):
                if pdef < pmin - 1e-5 or pdef > pmax + 1e-5:
                    failures.append(f"{rel}: param '{pname}' default ({pdef}) outside [{pmin}, {pmax}]")


def validate_shader_path(rel: str, base_dir: str, shader_rel: object, label: str, failures: list[str]) -> None:
    if not isinstance(shader_rel, str) or not shader_rel.strip():
        failures.append(f"{rel}: empty {label} path")
        return
    full = os.path.normpath(os.path.join(base_dir, shader_rel))
    if not os.path.isfile(full) or os.path.getsize(full) == 0:
        failures.append(f"{rel}: missing or empty {label} '{shader_rel}'")


def main() -> int:
    failures: list[str] = []

    effect_files = sorted(glob.glob(os.path.join(ROOT, "Effects", "**", "*.speffect"), recursive=True))
    trans_files = sorted(glob.glob(os.path.join(ROOT, "Transitions", "**", "*.sptrans"), recursive=True))
    particle_files = sorted(glob.glob(os.path.join(ROOT, "Particles", "**", "*.spparticle"), recursive=True))

    # Effects & Transitions
    for category, files in [("Effects", effect_files), ("Transitions", trans_files)]:
        seen_ids: dict[str, str] = {}
        for path in files:
            rel = os.path.relpath(path, ROOT).replace("\\", "/")
            base_dir = os.path.dirname(path)
            try:
                with open(path, "r", encoding="utf-8") as f:
                    data = json.load(f)
            except Exception as ex:
                failures.append(f"{rel}: invalid JSON ({ex})")
                continue
            if not isinstance(data, dict):
                failures.append(f"{rel}: root must be a JSON object")
                continue

            cid = data.get("id")
            cname = data.get("name")
            if not isinstance(cid, str) or not cid.strip():
                failures.append(f"{rel}: missing/empty 'id'")
            elif cid in seen_ids:
                failures.append(f"{rel}: duplicate {category} id '{cid}' (also in {seen_ids[cid]})")
            else:
                seen_ids[cid] = rel

            if not isinstance(cname, str) or not cname.strip():
                failures.append(f"{rel}: missing/empty 'name'")

            if "shader" in data and data["shader"] is not None:
                validate_shader_path(rel, base_dir, data["shader"], "shader", failures)

            if "passes" in data and data["passes"] is not None:
                if not isinstance(data["passes"], list):
                    failures.append(f"{rel}: 'passes' must be a list")
                else:
                    for pi, p in enumerate(data["passes"]):
                        if isinstance(p, dict) and p.get("shader"):
                            validate_shader_path(rel, base_dir, p["shader"], f"passes[{pi}].shader", failures)

            if "template" in data and data["template"] is not None:
                validate_shader_path(rel, base_dir, data["template"], "template", failures)

            if "params" in data and data["params"] is not None:
                check_params(rel, data["params"], failures)

    # Particles (two-pass so 'extends' can reference any preset id)
    particle_docs: list[tuple[str, dict]] = []
    particle_ids: dict[str, str] = {}
    for path in particle_files:
        rel = os.path.relpath(path, ROOT).replace("\\", "/")
        try:
            with open(path, "r", encoding="utf-8") as f:
                data = json.load(f)
        except Exception as ex:
            failures.append(f"{rel}: invalid JSON ({ex})")
            continue
        if not isinstance(data, dict):
            failures.append(f"{rel}: root must be a JSON object")
            continue
        pid = data.get("id")
        pname = data.get("name")
        if not isinstance(pid, str) or not pid.strip():
            failures.append(f"{rel}: missing/empty 'id'")
        elif pid in particle_ids:
            failures.append(f"{rel}: duplicate Particles id '{pid}' (also in {particle_ids[pid]})")
        else:
            particle_ids[pid] = rel
        if not isinstance(pname, str) or not pname.strip():
            failures.append(f"{rel}: missing/empty 'name'")
        particle_docs.append((rel, data))

    for rel, data in particle_docs:
        ext = data.get("extends")
        if ext is not None:
            if not isinstance(ext, str) or ext not in particle_ids:
                failures.append(f"{rel}: 'extends' references unknown particle id '{ext}'")

    print(
        f"content_sweep: checked {len(effect_files)} effects, {len(trans_files)} transitions, {len(particle_files)} particles"
    )
    if failures:
        for msg in failures:
            print(f"FAIL  {msg}")
        print(f"content_sweep: {len(failures)} FAILED")
        return 1

    print("content_sweep: all passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
