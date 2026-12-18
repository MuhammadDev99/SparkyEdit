#!/usr/bin/env python3
"""Makes the project the scrub benchmark runs on, so every run measures the same thing.

The video is synthetic and made here with ffmpeg: 1920x1080, 60 fps, H.264 with a one second GOP and B-frames (like camera footage, so a seek has to decode
from the previous key frame, not from an all-intra file), no audio. Every frame is different (a moving test pattern plus the frame number in big digits), so a
frame that is shown twice or skipped can be seen on the recording, and a decoder that returns the wrong frame cannot hide.

The project is one video clip on one track, covering the whole file, the playhead parked at frame 0. Nothing is playing.

    python tools/make_scrub_project.py [OUT_DIR]      (default: devout/_scrub_project)

Writes OUT_DIR/scrub-test.sparky (always, so edits made by the editor never leak into the next run) and OUT_DIR/media/<video>.mp4 (only if missing, so the
editor keeps the caches it made for it). Prints the path of the project file. Needs ffmpeg + ffprobe (PATH, else lib/ffmpeg-tools-linux).

Environment: SPARKYEDIT_SCRUB_VIDEO_SECONDS (default 30), SPARKYEDIT_SCRUB_VIDEO_GOP (default 60 frames).
"""
import json
import os
import shutil
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
WIDTH, HEIGHT = 1920, 1080
FPS = 60
FPS_NAME = "Fps60"
SECONDS = int(os.environ.get("SPARKYEDIT_SCRUB_VIDEO_SECONDS", "30"))
GOP = int(os.environ.get("SPARKYEDIT_SCRUB_VIDEO_GOP", "60"))


def find_tool(name):
    found = shutil.which(name)
    if found:
        return found, None
    bundled = os.path.join(ROOT, "lib", "ffmpeg-tools-linux", name)
    if os.path.isfile(bundled):
        env = dict(os.environ)
        libs = os.path.join(ROOT, "lib", "ffmpeg")
        env["LD_LIBRARY_PATH"] = libs + os.pathsep + env.get("LD_LIBRARY_PATH", "")
        return bundled, env
    raise SystemExit(f"{name} not found (neither on PATH nor in lib/ffmpeg-tools-linux)")


def make_video(path):
    ffmpeg, env = find_tool("ffmpeg")
    tmp = path + ".part.mp4"
    base = [ffmpeg, "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", f"testsrc2=size={WIDTH}x{HEIGHT}:rate={FPS}:duration={SECONDS}"]
    encode = ["-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p",
              "-g", str(GOP), "-keyint_min", str(GOP), "-sc_threshold", "0", "-bf", "2", "-an", "-movflags", "+faststart", tmp]
    # The frame number in big digits; if this ffmpeg has no drawtext / no font, the test pattern alone (it changes every frame too) is enough
    drawtext = ["-vf", "drawtext=text='%{frame_num}':start_number=0:x=(w-tw)/2:y=h-th-60:fontsize=140:fontcolor=white:box=1:boxcolor=black@0.7:boxborderw=18"]
    for filters in (drawtext, []):
        result = subprocess.run(base + filters + encode, env=env, capture_output=True, text=True)
        if result.returncode == 0 and os.path.isfile(tmp):
            os.replace(tmp, path)
            return
        sys.stderr.write(result.stderr[-600:])
    raise SystemExit("ffmpeg could not make the synthetic video")


def probe(path):
    ffprobe, env = find_tool("ffprobe")
    out = subprocess.run([ffprobe, "-v", "error", "-select_streams", "v:0", "-count_frames", "-show_entries",
                          "stream=nb_read_frames,width,height", "-of", "json", path], env=env, capture_output=True, text=True, check=True).stdout
    stream = json.loads(out)["streams"][0]
    return int(stream["width"]), int(stream["height"]), int(stream["nb_read_frames"])


def clip(cid, asset, start, duration, color):
    return {"Id": cid, "Type": "Video", "AssetId": asset, "Start": start, "Duration": duration, "SourceIn": 0, "Speed": 1.0,
            "IsReversed": False, "IsEnabled": True, "IsViewLocked": False, "FxEnabled": True, "Color": color, "LinkId": None, "GroupId": None}


def make_project(out_dir):
    media_dir = os.path.join(out_dir, "media")
    os.makedirs(media_dir, exist_ok=True)
    name = f"scrub_{WIDTH}x{HEIGHT}_{FPS}fps_gop{GOP}_{SECONDS}s.mp4"
    video = os.path.join(media_dir, name)
    if not os.path.isfile(video):
        make_video(video)
    width, height, frames = probe(video)
    size = os.path.getsize(video)

    hours, rest = divmod(SECONDS, 3600)
    minutes, secs = divmod(rest, 60)
    meta = {"MediaType": "Video", "FilePath": video, "FileName": name, "FileSizeBytes": size,
            "Duration": f"{hours:02d}:{minutes:02d}:{secs:02d}",
            "Width": width, "Height": height, "FrameRate": float(FPS), "PixelAspectRatio": 1.0, "Rotation": "Rotate0",
            "Codec": "H264", "BitDepth": 8, "HasAlpha": False, "IsInterlaced": False, "Hdr": "None", "EmbeddedAudio": None}
    asset = {"Id": 1, "Kind": "Video", "Name": name,
             "Source": {"AbsolutePath": video, "RelativePath": f"media/{name}", "SizeBytes": size},
             "Video": meta, "InPool": True, "EmbeddedAudioAssetIds": []}

    tracks = [{"Index": 0, "IsEnabled": True, "IsLocked": False, "IsTargeted": True, "IsSyncLocked": True,
               "Clips": [clip(10, 1, 0, frames, "Blue")], "Transitions": []}]
    timeline = {"Id": 1, "Name": "scrub-test", "FrameRate": FPS_NAME, "Width": WIDTH, "Height": HEIGHT, "SampleRate": 48000,
                "PlayheadPosition": 0, "WorkAreaIn": None, "WorkAreaOut": None, "Tracks": tracks, "Markers": [],
                "View": {"Zoom": 0.5, "ScrollX": 0.0, "ScrollY": 0.0, "TrackHeights": [60.0]}}

    project = {"Format": "sparky", "FormatVersion": 11, "WrittenBy": "make_scrub_project.py", "SavedAtUtc": "2026-01-01T00:00:00Z",
               "Project": {"Name": "scrub-test", "ActiveTimelineId": 1}, "Assets": [asset], "Timelines": [timeline],
               "TrackAssets": [], "RotoAssets": [], "AssetFolders": [], "CustomEffects": [], "CustomTransitions": []}
    path = os.path.join(out_dir, "scrub-test.sparky")
    with open(path, "w", encoding="utf-8") as f:
        json.dump(project, f, indent=2)
    return path


def make_empty_project(out_dir):
    """The same timeline settings (1920x1080, 60 fps, one track) with NO clips and no assets: scrubbing it shows what the editor costs without any video."""
    os.makedirs(out_dir, exist_ok=True)
    tracks = [{"Index": 0, "IsEnabled": True, "IsLocked": False, "IsTargeted": True, "IsSyncLocked": True, "Clips": [], "Transitions": []}]
    timeline = {"Id": 1, "Name": "scrub-empty", "FrameRate": FPS_NAME, "Width": WIDTH, "Height": HEIGHT, "SampleRate": 48000,
                "PlayheadPosition": 0, "WorkAreaIn": None, "WorkAreaOut": None, "Tracks": tracks, "Markers": [],
                "View": {"Zoom": 0.5, "ScrollX": 0.0, "ScrollY": 0.0, "TrackHeights": [60.0]}}
    project = {"Format": "sparky", "FormatVersion": 11, "WrittenBy": "make_scrub_project.py", "SavedAtUtc": "2026-01-01T00:00:00Z",
               "Project": {"Name": "scrub-empty", "ActiveTimelineId": 1}, "Assets": [], "Timelines": [timeline],
               "TrackAssets": [], "RotoAssets": [], "AssetFolders": [], "CustomEffects": [], "CustomTransitions": []}
    path = os.path.join(out_dir, "scrub-empty.sparky")
    with open(path, "w", encoding="utf-8") as f:
        json.dump(project, f, indent=2)
    return path


if __name__ == "__main__":
    args = [a for a in sys.argv[1:] if a != "--empty"]
    if "--empty" in sys.argv[1:]:
        print(make_empty_project(os.path.abspath(args[0] if args else os.path.join(ROOT, "devout", "_scrub_empty_project"))))
    else:
        target = args[0] if args else os.path.join(ROOT, "devout", "_scrub_project")
        print(make_project(os.path.abspath(target)))
