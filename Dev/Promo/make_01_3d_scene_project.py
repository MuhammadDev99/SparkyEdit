#!/usr/bin/env python3
"""Generate the first 10-second promo showcase project: Unified 2D + 3D Scene.

Showcases:
- 3D extruded animated text ("SPARKYEDIT" + "3D IN YOUR TIMELINE")
- Procedural astronomical sky (sunset transition with clouds & stars)
- 3D geometry (stage floor + animated accent sphere and cube)
- Sweeping point light casting real-time shadows
- Animated 3D camera with shallow Depth of Field (DoF)

Usage:
    python3 Dev/Promo/make_01_3d_scene_project.py [OUT_DIR]
    (default OUT_DIR: ~/Documents/SparkyEdit/Promo_01_3D_Scene)
"""

import json
import os
import struct
import sys
import zlib

PROJECT_NAME = "Promo_01_3D_Scene"
DEFAULT_OUT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SparkyEdit", PROJECT_NAME)

WIDTH, HEIGHT = 1920, 1080
FPS_NAME = "Fps60"
DURATION_FRAMES = 600  # 10.0 seconds at 60 fps


def param(key, value, keys=None):
    p = {"Key": key, "Value": list(value)}
    if keys is not None:
        p["Keys"] = keys
    return p


def kf(frame, value, out="Smooth", curve=None):
    k = {"Frame": frame, "Value": list(value), "Out": out}
    if curve is not None:
        k["Curve"] = curve
    return k


def effect(eid, params, instance=0, enabled=True):
    return {
        "Id": eid,
        "Instance": instance,
        "Enabled": enabled,
        "Params": params,
    }


def primitive_asset(aid, name, shape):
    return {
        "Id": aid,
        "Kind": "ThreeD",
        "Name": name,
        "Shape": shape,
        "InPool": True,
        "EmbeddedAudioAssetIds": [],
    }


def material_asset(aid, name, base_color, metallic, roughness, emissive_color=0xFF000000, emissive_strength=0.0, uv_tiling=1.0,
                   normal_strength=1.0, ao_strength=1.0,
                   albedo_map=None, metallic_map=None, roughness_map=None, normal_map=None, ao_map=None, emissive_map=None):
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
            "NormalStrength": float(normal_strength),
            "AoStrength": float(ao_strength),
            "EmissiveColor": emissive_color,
            "EmissiveStrength": float(emissive_strength),
            "UvTiling": float(uv_tiling),
            "AlbedoMapPath": albedo_map,
            "MetallicMapPath": metallic_map,
            "RoughnessMapPath": roughness_map,
            "NormalMapPath": normal_map,
            "AoMapPath": ao_map,
            "EmissiveMapPath": emissive_map,
        },
    }


def _write_png_rgba(path, size, rgba_bytes):
    def chunk(tag, data):
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)

    raw = bytearray()
    stride = size * 4
    for y in range(size):
        raw.append(0)  # filter type 0
        raw.extend(rgba_bytes[y * stride:(y + 1) * stride])
    ihdr = struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0)
    png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", ihdr) + chunk(b"IDAT", zlib.compress(bytes(raw), 6)) + chunk(b"IEND", b"")
    with open(path, "wb") as f:
        f.write(png)


def image_asset(aid, name, file_path, rel_path, width=512, height=512):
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
        },
        "EmbeddedAudioAssetIds": [],
    }


def generate_tile_textures(tex_dir):
    """Generate seamless 512x512 2x2 architectural slate/ceramic tile PBR maps."""
    os.makedirs(tex_dir, exist_ok=True)
    paths = {
        "albedo": os.path.join(tex_dir, "tile_albedo.png"),
        "roughness": os.path.join(tex_dir, "tile_roughness.png"),
        "normal": os.path.join(tex_dir, "tile_normal.png"),
        "ao": os.path.join(tex_dir, "tile_ao.png"),
    }

    size = 512
    half = size // 2
    grout = 6       # half-width of grout seam
    bevel = 14      # bevel width from grout edge into tile
    albedo = bytearray(size * size * 4)
    rough = bytearray(size * size * 4)
    normal = bytearray(size * size * 4)
    ao = bytearray(size * size * 4)

    for y in range(size):
        ty = y // half
        ly = y % half
        dy_min = min(ly, half - 1 - ly)
        ny_sign = -1.0 if ly < half // 2 else 1.0
        for x in range(size):
            tx = x // half
            lx = x % half
            dx_min = min(lx, half - 1 - lx)
            nx_sign = -1.0 if lx < half // 2 else 1.0

            d = min(dx_min, dy_min)
            idx = (y * size + x) * 4

            # Subtle per-tile checker variation + micro grain
            checker = 1.0 if ((tx + ty) & 1) == 0 else 0.90
            grain = (((x * 37 + y * 91) ^ (x * y)) & 7) - 3

            if d < grout:
                # Recessed matte dark grout
                ar, ag, ab = 52, 58, 68
                rv = 230
                ov = 120
                nx, ny, nz = 0.0, 0.0, 1.0
            elif d < grout + bevel:
                # Sloped tile bevel catching directional light
                t = (d - grout) / float(bevel)
                base_r = int((175 * checker) + grain)
                base_g = int((185 * checker) + grain)
                base_b = int((202 * checker) + grain)
                ar = max(0, min(255, int(75 + (base_r - 75) * (0.4 + 0.6 * t))))
                ag = max(0, min(255, int(82 + (base_g - 82) * (0.4 + 0.6 * t))))
                ab = max(0, min(255, int(94 + (base_b - 94) * (0.4 + 0.6 * t))))
                rv = int(170 - 115 * t)
                ov = int(155 + 100 * t)
                slope = 0.55 * (1.0 - t * 0.6)
                vx = nx_sign * slope if dx_min <= dy_min else 0.0
                vy = ny_sign * slope if dy_min <= dx_min else 0.0
                inv = 1.0 / (vx * vx + vy * vy + 1.0) ** 0.5
                nx, ny, nz = vx * inv, vy * inv, 1.0 * inv
            else:
                # Polished architectural slate/ceramic tile face
                ar = max(0, min(255, int(175 * checker + grain)))
                ag = max(0, min(255, int(185 * checker + grain)))
                ab = max(0, min(255, int(202 * checker + grain)))
                rv = 46 if ((tx + ty) & 1) == 0 else 58
                ov = 255
                nx, ny, nz = 0.0, 0.0, 1.0

            albedo[idx:idx + 4] = bytes((ar, ag, ab, 255))
            rough[idx:idx + 4] = bytes((rv, rv, rv, 255))
            normal[idx:idx + 4] = bytes((
                max(0, min(255, int((nx * 0.5 + 0.5) * 255))),
                max(0, min(255, int((ny * 0.5 + 0.5) * 255))),
                max(0, min(255, int((nz * 0.5 + 0.5) * 255))),
                255,
            ))
            ao[idx:idx + 4] = bytes((ov, ov, ov, 255))

    _write_png_rgba(paths["albedo"], size, albedo)
    _write_png_rgba(paths["roughness"], size, rough)
    _write_png_rgba(paths["normal"], size, normal)
    _write_png_rgba(paths["ao"], size, ao)
    return paths


def pbr_material_fx(material_id):
    return effect("material", [
        param("materialAsset", [float(material_id)]),
        param("unlit", [0.0]),
    ])


def text_asset(aid, name, text, font_size, color=0xFFFFFFFF, font_family="Inter"):
    return {
        "Id": aid,
        "Kind": "Text",
        "Name": name,
        "InPool": True,
        "EmbeddedAudioAssetIds": [],
        "Text": {
            "Text": text,
            "FontFamily": font_family,
            "FontSize": float(font_size),
            "Bold": True,
            "Italic": False,
            "Align": 1,
            "LineSpacing": 1.1,
            "Color": color,
            "OutlineWidth": 0.0,
            "OutlineColor": 0xFF000000,
            "Shadow": False,
            "Spans": [],
            "WordTimes": [],
        },
    }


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


def build_project(tex_paths):
    assets = [
        primitive_asset(1, "Sunset Sky", "Sky"),
        primitive_asset(2, "Stage Floor", "Cube"),
        primitive_asset(3, "Accent Sphere", "Sphere"),
        primitive_asset(4, "Accent Cube", "Cube"),
        text_asset(5, "Title 3D", "SPARKYEDIT", 155, color=0xFFFFFFFF),
        text_asset(6, "Subtitle 3D", "3D IN YOUR TIMELINE", 54, color=0xFFE8EEFF),
        primitive_asset(7, "Key Light", "Light"),
        primitive_asset(8, "Main Camera", "Camera"),
        material_asset(
            9, "Tile Floor", 0xFFD2DAE8, 0.14, 0.85, uv_tiling=12.0,
            normal_strength=1.4, ao_strength=0.9,
            albedo_map=tex_paths["albedo"],
            roughness_map=tex_paths["roughness"],
            normal_map=tex_paths["normal"],
            ao_map=tex_paths["ao"],
        ),
        material_asset(10, "Chrome", 0xFFF2F6FF, 1.00, 0.08),
        material_asset(11, "Brushed Gold", 0xFFFFCA45, 1.00, 0.20),
        material_asset(12, "Electric Cobalt Metal", 0xFF2858F0, 0.85, 0.22, 0xFF1A4FFF, 0.25),
        material_asset(13, "Warm Copper Glow", 0xFFF28538, 0.90, 0.24, 0xFFFF6A1A, 0.20),
        image_asset(14, "tile_albedo.png", tex_paths["albedo"], "textures/tile_albedo.png"),
        image_asset(15, "tile_roughness.png", tex_paths["roughness"], "textures/tile_roughness.png"),
        image_asset(16, "tile_normal.png", tex_paths["normal"], "textures/tile_normal.png"),
        image_asset(17, "tile_ao.png", tex_paths["ao"], "textures/tile_ao.png"),
    ]

    # Track 0: Procedural Sky (warm afternoon -> golden sunset -> rich twilight)
    sky_fx = effect("sky", [
        param("timeOfDay", [16.4], keys=[
            kf(0, [16.4], "Smooth"),
            kf(300, [18.0], "Smooth"),
            kf(599, [19.0], "Smooth"),
        ]),
        param("cloudCoverage", [45.0]),
        param("cloudDensity", [60.0]),
        param("cloudSpeed", [220.0]),
        param("haze", [25.0]),
        param("stars", [100.0]),
        param("lightScene", [1.0]),
        param("lightIntensity", [110.0]),
    ])
    t0 = track(0, [clip(101, "ThreeD", 1, 0, DURATION_FRAMES, "Sky", [sky_fx])])

    # Track 1: Stage Floor (below all text, square 1:1 for uniform tile grid)
    floor_fx = effect("transform", [
        param("position", [0.0, 46.0, -20.0]),
        param("scale", [1200.0, 12.0, 1200.0]),
        param("uniformScale", [0.0]),
    ])
    t1 = track(1, [clip(102, "ThreeD", 2, 0, DURATION_FRAMES, "Indigo", [floor_fx, pbr_material_fx(9)])])

    # Track 2: Animated Accent Sphere (far left, no overlap)
    sphere_fx = effect("transform", [
        param("position", [-52.0, -12.0, -55.0], keys=[
            kf(0, [-52.0, -12.0, -55.0], "Smooth"),
            kf(300, [-48.0, 4.0, -45.0], "Smooth"),
            kf(599, [-52.0, -8.0, -55.0], "Smooth"),
        ]),
        param("rotation", [0.0, 0.0, 0.0], keys=[
            kf(0, [0.0, 0.0, 0.0], "Linear"),
            kf(599, [0.0, 180.0, 0.0], "Linear"),
        ]),
        param("scale", [75.0, 75.0, 75.0]),
    ])
    t2 = track(2, [clip(103, "ThreeD", 3, 0, DURATION_FRAMES, "Teal", [sphere_fx, pbr_material_fx(10)])])

    # Track 3: Animated Accent Cube (far right, no overlap)
    cube_fx = effect("transform", [
        param("position", [52.0, 6.0, -55.0], keys=[
            kf(0, [52.0, 6.0, -55.0], "Smooth"),
            kf(300, [48.0, -10.0, -45.0], "Smooth"),
            kf(599, [52.0, 4.0, -55.0], "Smooth"),
        ]),
        param("rotation", [18.0, -30.0, 12.0], keys=[
            kf(0, [18.0, -30.0, 12.0], "Linear"),
            kf(599, [45.0, 160.0, 28.0], "Linear"),
        ]),
        param("scale", [70.0, 70.0, 70.0]),
    ])
    t3 = track(3, [clip(104, "ThreeD", 4, 0, DURATION_FRAMES, "Cyan", [cube_fx, pbr_material_fx(11)])])

    # Track 4: 3D Extruded Main Title
    title_transform = effect("transform", [
        param("mode3d", [1.0]),
        param("position", [0.0, -12.0, 0.0]),
        param("rotation", [0.0, -14.0, 0.0], keys=[
            kf(0, [0.0, -14.0, 0.0], "Smooth"),
            kf(300, [4.0, 0.0, 0.0], "Smooth"),
            kf(599, [0.0, 14.0, 0.0], "Smooth"),
        ]),
    ])
    title_3d = effect("text3d", [
        param("depth", [85.0]),
        param("color", [0.16, 0.38, 0.95, 1.0]),
    ])
    title_text = effect("text", [
        param("letterMode", [5.0]),     # Pop
        param("letterOrder", [2.0]),    # Center Out
        param("letterOverlap", [65.0]),
        param("letterProgress", [100.0], keys=[
            kf(0, [0.0], "Linear", curve=[0.18, 0.72, 0.45, 0.96]),
            kf(75, [100.0], "Linear"),
        ]),
    ])
    t4 = track(4, [clip(105, "Text", 5, 0, DURATION_FRAMES, "Blue", [title_transform, title_3d, title_text, pbr_material_fx(12)])])

    # Track 5: 3D Extruded Subtitle
    sub_transform = effect("transform", [
        param("mode3d", [1.0]),
        param("position", [0.0, 12.0, 8.0]),
        param("rotation", [0.0, -8.0, 0.0], keys=[
            kf(0, [0.0, -8.0, 0.0], "Smooth"),
            kf(255, [0.0, 0.0, 0.0], "Smooth"),
            kf(509, [0.0, 8.0, 0.0], "Smooth"),
        ]),
    ])
    sub_3d = effect("text3d", [
        param("depth", [32.0]),
        param("color", [0.95, 0.45, 0.12, 1.0]),
    ])
    sub_text = effect("text", [
        param("letterMode", [2.0]),     # Fade
        param("letterProgress", [100.0], keys=[
            kf(0, [0.0], "Linear"),
            kf(55, [100.0], "Linear"),
        ]),
    ])
    t5 = track(5, [clip(106, "Text", 6, 45, 510, "Purple", [sub_transform, sub_3d, sub_text, pbr_material_fx(13)])])

    # Track 6: Sweeping Key Light
    light_transform = effect("transform", [
        param("position", [-42.0, -26.0, 40.0], keys=[
            kf(0, [-42.0, -26.0, 40.0], "Smooth"),
            kf(300, [0.0, -30.0, 45.0], "Smooth"),
            kf(599, [42.0, -22.0, 38.0], "Smooth"),
        ]),
    ])
    light_fx = effect("light", [
        param("color", [1.0, 0.86, 0.65, 1.0]),
        param("intensity", [160.0]),
        param("range", [18.0]),
        param("castShadows", [1.0]),
    ])
    t6 = track(6, [clip(107, "ThreeD", 7, 0, DURATION_FRAMES, "Amber", [light_transform, light_fx])])

    # Track 7: Cinematic Camera with Depth of Field
    cam_transform = effect("transform", [
        param("position", [-6.0, -4.0, 16.0], keys=[
            kf(0, [-6.0, -4.0, 16.0], "Smooth"),
            kf(300, [0.0, -2.0, 4.0], "Smooth"),
            kf(599, [6.0, -3.0, -4.0], "Smooth"),
        ]),
        param("rotation", [3.0, -4.0, 0.0], keys=[
            kf(0, [3.0, -4.0, 0.0], "Smooth"),
            kf(300, [2.0, 0.0, 0.0], "Smooth"),
            kf(599, [2.0, 4.0, 0.0], "Smooth"),
        ]),
    ])
    cam_fx = effect("camera", [
        param("fov", [50.0]),
        param("dof", [1.0]),
        param("focusDistance", [5.2]),
        param("blurAmount", [14.0]),
    ])
    t7 = track(7, [clip(108, "ThreeD", 8, 0, DURATION_FRAMES, "Magenta", [cam_transform, cam_fx])])

    markers = [
        {"Id": 1, "Start": 0, "Name": "3D Text Reveal", "Color": "Blue"},
        {"Id": 2, "Start": 210, "Name": "Orbit Scene Viewer", "Color": "Amber"},
        {"Id": 3, "Start": 420, "Name": "Sunset & Light Sweep", "Color": "Magenta"},
    ]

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
        "Tracks": [t0, t1, t2, t3, t4, t5, t6, t7],
        "Markers": markers,
        "View": {
            "Zoom": 1.6,
            "ScrollX": 0.0,
            "ScrollY": 0.0,
            "TrackHeights": [48.0] * 8,
        },
    }

    return {
        "Format": "sparky",
        "FormatVersion": 13,
        "WrittenBy": "make_01_3d_scene_project.py",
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


def main():
    out_dir = os.path.abspath(sys.argv[1]) if len(sys.argv) > 1 else DEFAULT_OUT_DIR
    os.makedirs(out_dir, exist_ok=True)
    tex_paths = generate_tile_textures(os.path.join(out_dir, "textures"))
    out_path = os.path.join(out_dir, f"{PROJECT_NAME}.sparky")
    project = build_project(tex_paths)
    with open(out_path, "w", encoding="utf-8") as f:
        json.dump(project, f, indent=2)
    print(out_path)


if __name__ == "__main__":
    main()
