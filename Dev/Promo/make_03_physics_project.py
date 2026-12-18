#!/usr/bin/env python3
"""Generate and render the third 10-second 60 fps promo showcase: Rigid-Body 3D Physics.

Showcases:
- Real-time 3D rigid-body physics (gravity, bounce/restitution, friction, initial spin & velocity)
- 6 staggered PBR metallic spheres and cubes cascading off tilted architectural ramps onto a tiled slate floor
- Sweeping point light, astronomical sunset sky, and smooth 3D camera arc
- Both 60 fps Application UI video and 60 fps Video-only export

Usage:
    python3 Dev/Promo/make_03_physics_project.py
"""

import json
import os
import shutil
import subprocess
import sys
import time
import urllib.request

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
EXE = os.path.join(ROOT, "bin", "Release", "net10.0", "SparkyEdit")
PROJECT_NAME = "Promo_03_Physics"
OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)
PROJECT_PATH = os.path.join(OUT_DIR, f"{PROJECT_NAME}.sparky")
CAPTURES_DIR = os.path.join(ROOT, "devout", "promo", "captures")
UI_OUT = os.path.join(CAPTURES_DIR, "Promo_03_Physics_UI_60fps.mp4")
VID_OUT = os.path.join(CAPTURES_DIR, "Promo_03_Physics_VideoOnly_60fps.mp4")
SRC_TILE_ALBEDO = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", "Promo_01_3D_Scene", "textures", "floor_tile_albedo.png")
MCP_PORT = 47609
MCP_URL = f"http://127.0.0.1:{MCP_PORT}/mcp"

WIDTH, HEIGHT = 1920, 1080
FPS_NAME = "Fps60"
DURATION_FRAMES = 600


def param(key, value, keys=None):
    p = {"Key": key, "Value": list(value)}
    if keys is not None:
        p["Keys"] = keys
    return p


def kf(frame, value, out="Smooth"):
    return {"Frame": frame, "Value": list(value), "Out": out}


def effect(eid, params, instance=0, enabled=True):
    return {"Id": eid, "Instance": instance, "Enabled": enabled, "Params": params}


def primitive_asset(aid, name, shape):
    return {
        "Id": aid,
        "Kind": "ThreeD",
        "Name": name,
        "Shape": shape,
        "InPool": True,
        "EmbeddedAudioAssetIds": [],
    }


def material_asset(aid, name, base_color, metallic, roughness, uv_tiling=1.0, albedo_map=None):
    return {
        "Id": aid,
        "Kind": "Material",
        "Name": name,
        "InPool": True,
        "EmbeddedAudioAssetIds": [],
        "Material": {
            "BaseColor": base_color,
            "Metallic": float(metallic),
            "Roughness": float(roughness),
            "Opacity": 1.0,
            "NormalStrength": 1.0,
            "AoStrength": 1.0,
            "EmissiveColor": 0xFF000000,
            "EmissiveStrength": 0.0,
            "UvTiling": float(uv_tiling),
            "AlbedoMapPath": albedo_map,
            "MetallicMapPath": None,
            "RoughnessMapPath": None,
            "OpacityMapPath": None,
            "NormalMapPath": None,
            "AoMapPath": None,
            "EmissiveMapPath": None,
        },
    }


def image_asset(aid, name, file_path, rel_path, width=1024, height=1024):
    size_bytes = os.path.getsize(file_path)
    return {
        "Id": aid,
        "Kind": "Image",
        "Name": name,
        "InPool": True,
        "Source": {
            "AbsolutePath": file_path,
            "RelativePath": rel_path,
            "SizeBytes": size_bytes,
        },
        "Image": {
            "MediaType": "Image",
            "Width": width,
            "Height": height,
            "Format": "Png",
            "HasAlpha": False,
            "BitDepth": 8,
            "FilePath": file_path,
            "FileName": os.path.basename(file_path),
            "FileSizeBytes": size_bytes,
        },
        "EmbeddedAudioAssetIds": [],
    }


def text_asset(aid, name, text, font_size, color=0xFFFFFFFF, font="Ubuntu Sans", bold=True, shadow=True):
    return {
        "Id": aid,
        "Kind": "Text",
        "Name": name,
        "InPool": True,
        "EmbeddedAudioAssetIds": [],
        "Text": {
            "Text": text,
            "FontFamily": font,
            "FontSize": float(font_size),
            "Bold": bold,
            "Italic": False,
            "Align": 1,
            "LineSpacing": 1.1,
            "Color": color,
            "OutlineWidth": 0.0,
            "OutlineColor": 0xFF000000,
            "Shadow": shadow,
            "Spans": [],
            "WordTimes": [],
        },
    }


def pbr_material_fx(mat_asset_id):
    return effect("material", [param("materialAsset", [float(mat_asset_id)])])


def physics_fx(gravity=12.0, bounce=0.65, friction=0.30, drag=0.04, ground=1.0, groundlevel=44.0,
               vx=0.0, vy=0.0, vz=0.0, spinx=0.0, spiny=0.0, spinz=0.0, delay=0.0):
    return effect("fx.physics", [
        param("gravity", [float(gravity)]),
        param("bounce", [float(bounce)]),
        param("friction", [float(friction)]),
        param("drag", [float(drag)]),
        param("ground", [float(ground)]),
        param("groundlevel", [float(groundlevel)]),
        param("vx", [float(vx)]),
        param("vy", [float(vy)]),
        param("vz", [float(vz)]),
        param("spinx", [float(spinx)]),
        param("spiny", [float(spiny)]),
        param("spinz", [float(spinz)]),
        param("delay", [float(delay)]),
    ])


def clip(cid, ctype, asset_id, start, duration, color, effects):
    return {
        "Id": cid,
        "Type": ctype,
        "AssetId": asset_id,
        "Start": start,
        "Duration": duration,
        "SourceIn": 0,
        "Speed": 1.0,
        "IsReversed": False,
        "IsEnabled": True,
        "IsViewLocked": False,
        "FxEnabled": True,
        "Color": color,
        "LinkId": None,
        "GroupId": None,
        "Effects": effects,
    }


def track(index, clips):
    return {
        "Index": index,
        "IsEnabled": True,
        "IsLocked": False,
        "IsTargeted": True,
        "IsSyncLocked": True,
        "Clips": clips,
        "Transitions": [],
    }


def build_project(tile_albedo_path):
    assets = [
        primitive_asset(1, "Sunset Sky", "Sky"),
        primitive_asset(2, "Stage Floor", "Cube"),
        primitive_asset(3, "Left Ramp", "Cube"),
        primitive_asset(4, "Right Ramp", "Cube"),
        primitive_asset(5, "Chrome Sphere", "Sphere"),
        primitive_asset(6, "Gold Cube", "Cube"),
        primitive_asset(7, "Cobalt Sphere", "Sphere"),
        primitive_asset(8, "Copper Cube", "Cube"),
        primitive_asset(9, "Gold Sphere", "Sphere"),
        primitive_asset(10, "Cobalt Cube", "Cube"),
        primitive_asset(11, "Key Light", "Light"),
        primitive_asset(12, "Main Camera", "Camera"),
        text_asset(13, "Title", "RIGID-BODY 3D PHYSICS", 76, color=0xFFFFFFFF),
        text_asset(14, "Subtitle", "REAL-TIME COLLISIONS · GRAVITY · RESTITUTION", 28, color=0xFF8CE0FF),
        material_asset(15, "Dark Slate Floor", 0xFFFFFFFF, 0.15, 0.25, uv_tiling=10.0, albedo_map=tile_albedo_path),
        material_asset(16, "Architectural Ramp", 0xFF2C3545, 0.30, 0.35),
        material_asset(17, "Chrome", 0xFFF2F6FF, 1.00, 0.06),
        material_asset(18, "Brushed Gold", 0xFFFFD055, 1.00, 0.18),
        material_asset(19, "Electric Cobalt", 0xFF2B82F6, 0.85, 0.18),
        material_asset(20, "Warm Copper", 0xFFE87A48, 0.90, 0.20),
        image_asset(21, "Floor Tile Albedo", tile_albedo_path, "textures/floor_tile_albedo.png"),
    ]

    sky_fx = effect("sky", [
        param("timeOfDay", [17.5], keys=[kf(0, [17.5]), kf(599, [18.6])]),
        param("cloudCoverage", [40.0]),
        param("cloudDensity", [55.0]),
        param("cloudSpeed", [180.0]),
        param("haze", [22.0]),
        param("stars", [80.0]),
        param("lightScene", [1.0]),
        param("lightIntensity", [115.0]),
    ])
    t0 = track(0, [clip(101, "ThreeD", 1, 0, DURATION_FRAMES, "Sky", [sky_fx])])

    floor_fx = effect("transform", [
        param("position", [0.0, 44.0, -25.0]),
        param("scale", [2600.0, 14.0, 1800.0]),
        param("uniformScale", [0.0]),
    ])
    t1 = track(1, [clip(102, "ThreeD", 2, 0, DURATION_FRAMES, "Indigo", [floor_fx, pbr_material_fx(15)])])

    lramp_fx = effect("transform", [
        param("position", [-34.0, 14.0, -25.0]),
        param("rotation", [0.0, 0.0, 22.0]),
        param("scale", [520.0, 18.0, 280.0]),
        param("uniformScale", [0.0]),
    ])
    t2 = track(2, [clip(103, "ThreeD", 3, 0, DURATION_FRAMES, "Blue", [lramp_fx, pbr_material_fx(16)])])

    rramp_fx = effect("transform", [
        param("position", [34.0, 24.0, -25.0]),
        param("rotation", [0.0, 0.0, -18.0]),
        param("scale", [460.0, 18.0, 280.0]),
        param("uniformScale", [0.0]),
    ])
    t3 = track(3, [clip(104, "ThreeD", 4, 0, DURATION_FRAMES, "Blue", [rramp_fx, pbr_material_fx(16)])])

    bodies = [
        (4, 105, 5, "Teal",   0,   (-44.0, -36.0, -25.0), 68.0, 17, physics_fx(12.0, 0.72, 0.25, 0.04, 0.0, 44.0, 0.0, 0.0, 0.0,   0.0,   0.0,   0.0, 0.0)),
        (5, 106, 6, "Amber",  36,  (-32.0, -40.0, -22.0), 62.0, 18, physics_fx(12.0, 0.52, 0.40, 0.04, 0.0, 44.0, 0.0, 0.0, 0.0, 140.0,  95.0, -110.0, 0.0)),
        (6, 107, 7, "Blue",   72,  ( 42.0, -38.0, -25.0), 68.0, 19, physics_fx(12.0, 0.76, 0.22, 0.04, 0.0, 44.0,-2.0, 0.0, 0.0,   0.0,   0.0,   0.0, 0.0)),
        (7, 108, 8, "Orange", 114, (-24.0, -42.0, -28.0), 60.0, 20, physics_fx(12.0, 0.50, 0.42, 0.04, 0.0, 44.0, 0.0, 0.0, 0.0,-170.0, 110.0,  130.0, 0.0)),
        (8, 109, 9, "Amber",  156, ( 28.0, -42.0, -20.0), 64.0, 18, physics_fx(12.0, 0.78, 0.20, 0.04, 0.0, 44.0,-2.5, 0.0, 0.0,   0.0,   0.0,   0.0, 0.0)),
        (9, 110,10, "Cyan",   198, (  0.0, -45.0, -25.0), 66.0, 19, physics_fx(12.0, 0.58, 0.35, 0.04, 0.0, 44.0, 0.0, 0.0, 0.0, 120.0,-160.0,   90.0, 0.0)),
    ]
    body_tracks = []
    for tidx, cid, aid, col, start_f, pos, sc, mat_id, pfx in bodies:
        tfx = effect("transform", [
            param("position", list(pos)),
            param("scale", [sc, sc, sc]),
        ])
        body_tracks.append(track(tidx, [clip(cid, "ThreeD", aid, start_f, DURATION_FRAMES - start_f, col, [tfx, pbr_material_fx(mat_id), pfx])]))

    light_fx = effect("transform", [
        param("position", [-90.0, -75.0, 150.0], keys=[kf(0, [-90.0, -75.0, 150.0]), kf(599, [90.0, -70.0, 150.0])]),
    ])
    light_p = effect("light", [param("color", [1.0, 0.94, 0.86, 1.0]), param("intensity", [3.2])])
    t10 = track(10, [clip(111, "ThreeD", 11, 0, DURATION_FRAMES, "Amber", [light_fx, light_p])])

    cam_tfx = effect("transform", [
        param("position", [-14.0, 2.0, 175.0], keys=[
            kf(0, [-14.0, 2.0, 175.0]),
            kf(300, [0.0, 4.0, 160.0]),
            kf(599, [16.0, 2.0, 175.0]),
        ]),
        param("rotation", [7.0, -9.0, 0.0], keys=[
            kf(0, [7.0, -9.0, 0.0]),
            kf(300, [6.0, 0.0, 0.0]),
            kf(599, [7.0, 9.0, 0.0]),
        ]),
    ])
    cam_fx = effect("camera", [param("fov", [50.0]), param("dof", [1.0]), param("focusDistance", [1.9]), param("blurAmount", [5.0])])
    t11 = track(11, [clip(112, "ThreeD", 12, 0, DURATION_FRAMES, "Magenta", [cam_tfx, cam_fx])])

    title_tfx = effect("transform", [param("mode3d", [0.0]), param("position", [0.0, -36.0, 0.0])])
    title_op = effect("opacity", [param("opacity", [100.0], keys=[kf(0, [0.0]), kf(30, [100.0]), kf(560, [100.0]), kf(599, [0.0])])])
    t12 = track(12, [clip(113, "Text", 13, 0, DURATION_FRAMES, "Purple", [title_tfx, title_op])])

    sub_tfx = effect("transform", [param("mode3d", [0.0]), param("position", [0.0, -27.0, 0.0])])
    sub_op = effect("opacity", [param("opacity", [100.0], keys=[kf(0, [0.0]), kf(42, [100.0]), kf(560, [100.0]), kf(599, [0.0])])])
    t13 = track(13, [clip(114, "Text", 14, 0, DURATION_FRAMES, "Blue", [sub_tfx, sub_op])])

    markers = [
        {"Id": 1, "Start": 0, "Name": "First Drop", "Color": "Blue"},
        {"Id": 2, "Start": 150, "Name": "Ramp Cascade", "Color": "Amber"},
        {"Id": 3, "Start": 360, "Name": "Multi-Body Bounce", "Color": "Magenta"},
    ]

    all_tracks = [t0, t1, t2, t3] + body_tracks + [t10, t11, t12, t13]
    timeline = {
        "Id": 1,
        "Name": PROJECT_NAME,
        "FrameRate": FPS_NAME,
        "Width": WIDTH,
        "Height": HEIGHT,
        "SampleRate": 48000,
        "PlayheadPosition": 0,
        "WorkAreaIn": 0,
        "WorkAreaOut": DURATION_FRAMES,
        "Tracks": all_tracks,
        "Markers": markers,
        "View": {"Zoom": 1.6, "ScrollX": 0.0, "ScrollY": 0.0, "TrackHeights": [42.0] * len(all_tracks)},
    }

    return {
        "Format": "sparky",
        "FormatVersion": 13,
        "WrittenBy": "make_03_physics_project.py",
        "SavedAtUtc": "2026-12-13T00:00:00Z",
        "Project": {"Name": PROJECT_NAME, "ActiveTimelineId": 1},
        "Assets": assets,
        "Timelines": [timeline],
        "TrackAssets": [],
        "RotoAssets": [],
        "AssetFolders": [],
        "CustomEffects": [],
        "CustomTransitions": [],
    }


def mcp_call(name, arguments, timeout=240):
    req = urllib.request.Request(
        MCP_URL,
        data=json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": name, "arguments": arguments}}).encode("utf-8"),
        headers={"Content-Type": "application/json"},
    )
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8"))


def main():
    os.makedirs(OUT_DIR, exist_ok=True)
    os.makedirs(CAPTURES_DIR, exist_ok=True)
    tex_dir = os.path.join(OUT_DIR, "textures")
    os.makedirs(tex_dir, exist_ok=True)
    dst_tile = os.path.join(tex_dir, "floor_tile_albedo.png")
    shutil.copy2(SRC_TILE_ALBEDO, dst_tile)

    with open(PROJECT_PATH, "w", encoding="utf-8") as f:
        json.dump(build_project(dst_tile), f, indent=2)
    print("Wrote:", PROJECT_PATH, flush=True)

    lock = PROJECT_PATH + ".lock"
    if os.path.isfile(lock):
        os.remove(lock)

    proc = subprocess.Popen(
        [EXE, PROJECT_PATH, f"--mcp-port={MCP_PORT}"],
        cwd=ROOT,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )

    try:
        ready = False
        deadline = time.monotonic() + 30.0
        while time.monotonic() < deadline:
            if proc.poll() is not None:
                raise RuntimeError(f"SparkyEdit exited early with code {proc.returncode}")
            try:
                res = mcp_call("state", {}, timeout=3)
                txt = res.get("result", {}).get("content", [{}])[0].get("text", "")
                st = json.loads(txt.split("\n\nTIMELINE")[0])
                if st.get("editorReady") and st.get("projectOpen"):
                    ready = True
                    break
            except Exception:
                pass
            time.sleep(0.5)

        if not ready:
            raise RuntimeError("SparkyEdit did not reach editorReady/projectOpen within 30s")

        time.sleep(2.5)

        print("=== Rendering 60fps UI video ===", flush=True)
        ui_res = mcp_call("export", {
            "action": "ui_video",
            "start": 0.0,
            "end": 10.0,
            "fps": 60,
            "out_path": UI_OUT,
        }, timeout=240)
        print(json.dumps(ui_res, indent=2), flush=True)
        if ui_res.get("result", {}).get("isError"):
            raise RuntimeError("UI video export failed")

        print("=== Rendering 60fps video-only export ===", flush=True)
        vid_res = mcp_call("export", {
            "action": "start",
            "filename": "Promo_03_Physics_VideoOnly_60fps.mp4",
            "start": 0.0,
            "end": 10.0,
            "codec": "h264",
            "quality": "high",
            "include_audio": False,
        }, timeout=30)
        print(json.dumps(vid_res, indent=2), flush=True)

        exported_src = os.path.expanduser("~/Documents/SparkyEdit/MCP Exports/Promo_03_Physics_VideoOnly_60fps.mp4")
        exp_deadline = time.monotonic() + 180.0
        while time.monotonic() < exp_deadline:
            time.sleep(1.0)
            state_res = mcp_call("state", {}, timeout=15)
            state_txt = state_res.get("result", {}).get("content", [{}])[0].get("text", "")
            st_obj = json.loads(state_txt.split("\n\nTIMELINE")[0])
            if not st_obj.get("exportRunning", True) and os.path.isfile(exported_src) and os.path.getsize(exported_src) > 0:
                print("Export finished:", exported_src, flush=True)
                break
        else:
            raise RuntimeError("Video-only export timed out after 180s")

        shutil.copy2(exported_src, VID_OUT)
        print("Saved:", UI_OUT, "and", VID_OUT, flush=True)
    finally:
        if proc.poll() is None:
            proc.terminate()
            try:
                proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait()
        if os.path.isfile(lock):
            try:
                os.remove(lock)
            except OSError:
                pass


if __name__ == "__main__":
    main()
