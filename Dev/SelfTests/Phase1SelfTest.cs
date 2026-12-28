namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

/// <summary>
/// <c>SparkyEdit --phase1-test</c> checks Phase 1 features without a window or GPU:
/// CrashRecovery sidecars, MediaRelinker matching/applying, ProjectCollector packaging, and ExportFormats multi-GPU args.
/// </summary>
public static class Phase1SelfTest
{
    public const string Flag = "--phase1-test";

    public static int Run(string[] args)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "sparky-phase1-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            TestCrashRecovery(tempRoot);
            TestMediaRelinker(tempRoot);
            TestProjectCollector(tempRoot);
            TestExportFormats();
            Console.WriteLine("Phase1SelfTest: all passed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Phase1SelfTest FAILED: {ex.Message}\n{ex}");
            return 1;
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void Check(string name, bool ok)
    {
        if (!ok)
            throw new InvalidOperationException($"Check failed: {name}");
    }

    private static void TestCrashRecovery(string root)
    {
        string dir = Path.Combine(root, "recovery");
        Directory.CreateDirectory(dir);
        string proj = Path.Combine(dir, "Test.sparky");
        File.WriteAllText(proj, "{}");

        // No autosave -> no pending recovery
        Check("no autosave", !CrashRecovery.HasPendingRecovery(proj, out _));

        // Newer autosave -> pending recovery
        string autosave = CrashRecovery.AutosavePathOf(proj);
        File.WriteAllText(autosave, "{\"autosave\":true}");
        File.SetLastWriteTimeUtc(proj, DateTime.UtcNow.AddMinutes(-5));
        File.SetLastWriteTimeUtc(autosave, DateTime.UtcNow);
        Check("newer autosave triggers recovery", CrashRecovery.HasPendingRecovery(proj, out string outPath) && outPath == autosave);

        // Older autosave + fresh current-PID lock -> no recovery
        File.SetLastWriteTimeUtc(autosave, DateTime.UtcNow.AddMinutes(-10));
        CrashRecovery.AcquireLock(proj);
        Check("current PID lock is not stale", !CrashRecovery.IsLockStale(proj));
        Check("older autosave with live lock does not trigger recovery", !CrashRecovery.HasPendingRecovery(proj, out _));

        // Stale PID lock -> triggers recovery even if autosave timestamp is older
        File.WriteAllText(CrashRecovery.LockPathOf(proj), "99999999\n2020-01-01T00:00:00Z\n");
        Check("dead PID lock is stale", CrashRecovery.IsLockStale(proj));
        Check("stale lock triggers recovery", CrashRecovery.HasPendingRecovery(proj, out _));

        CrashRecovery.ClearAutosave(proj);
        CrashRecovery.ReleaseLock(proj);
        Check("clear autosave removes file", !File.Exists(autosave));
        Check("release lock removes file", !File.Exists(CrashRecovery.LockPathOf(proj)));
    }

    private static void TestMediaRelinker(string root)
    {
        string searchRoot = Path.Combine(root, "moved_media");
        string subA = Path.Combine(searchRoot, "CameraA");
        string subB = Path.Combine(searchRoot, "CameraB");
        Directory.CreateDirectory(subA);
        Directory.CreateDirectory(subB);

        string clipA = Path.Combine(subA, "shot.mp4");
        string clipB = Path.Combine(subB, "shot.mp4");
        string audioFile = Path.Combine(searchRoot, "voice.wav");
        string imgFile = Path.Combine(searchRoot, "logo.png");
        File.WriteAllText(clipA, "a");
        File.WriteAllText(clipB, "b");
        File.WriteAllText(audioFile, "wav");
        File.WriteAllText(imgFile, "png");

        var video = new VideoAsset
        {
            Id = 1,
            Name = "shot.mp4",
            SourcePath = Path.Combine(root, "old", "CameraB", "shot.mp4"),
            Metadata = new VideoMetadata { FilePath = Path.Combine(root, "old", "CameraB", "shot.mp4"), FileName = "shot.mp4", Width = 1920, Height = 1080, FrameRate = 30 },
        };
        var audio = new AudioAsset
        {
            Id = 2,
            Name = "voice.wav",
            SourcePath = Path.Combine(root, "old", "voice.wav"),
            Metadata = new AudioMetadata { FilePath = Path.Combine(root, "old", "voice.wav"), FileName = "voice.wav", SampleRateHz = 48000, Channels = 2 },
        };
        var image = new ImageAsset
        {
            Id = 3,
            Name = "logo.png",
            SourcePath = Path.Combine(root, "old", "logo.png"),
            Metadata = new ImageMetadata { FilePath = Path.Combine(root, "old", "logo.png"), FileName = "logo.png", Width = 100, Height = 100 },
        };

        Dictionary<Asset, string> matches = MediaRelinker.MatchInFolder([video, audio, image], searchRoot);
        Check("matched all 3 assets", matches.Count == 3);
        Check("disambiguated by parent folder CameraB", matches[video] == clipB);
        Check("matched audio", matches[audio] == audioFile);
        Check("matched image", matches[image] == imgFile);

        MediaRelinker.ApplyPaths(matches);
        Check("video SourcePath updated", video.SourcePath == clipB);
        Check("video Metadata.FilePath updated", video.Metadata.FilePath == clipB);
        Check("audio SourcePath updated", audio.SourcePath == audioFile);
        Check("image SourcePath updated", image.SourcePath == imgFile);
    }

    private static void TestProjectCollector(string root)
    {
        string srcA = Path.Combine(root, "srcA");
        string srcB = Path.Combine(root, "srcB");
        Directory.CreateDirectory(srcA);
        Directory.CreateDirectory(srcB);

        string file1 = Path.Combine(srcA, "clip.mp4");
        string file2 = Path.Combine(srcB, "clip.mp4"); // intentional filename collision
        string missing = Path.Combine(srcA, "missing.wav");
        File.WriteAllText(file1, "video1");
        File.WriteAllText(file2, "video2");

        var snapshot = new SparkyFile
        {
            Format = SparkyFormat.Magic,
            FormatVersion = SparkyFormat.CurrentVersion,
            SavedAtUtc = DateTime.UtcNow.ToString("O"),
            WrittenBy = "Phase1SelfTest",
            Project = new ProjectDto { Name = "CollectedProj", ActiveTimelineId = 1 },
            Assets =
            [
                new AssetDto
                {
                    Id = 1,
                    Kind = AssetType.Video,
                    Name = "clip1",
                    InPool = true,
                    Source = new MediaSourceDto { AbsolutePath = file1, SizeBytes = 6 },
                    Video = new VideoMetadata { FilePath = file1, FileName = "clip.mp4", FileSizeBytes = 6, Width = 1920, Height = 1080, FrameRate = 30 },
                },
                new AssetDto
                {
                    Id = 2,
                    Kind = AssetType.Image,
                    Name = "clip2",
                    InPool = true,
                    Source = new MediaSourceDto { AbsolutePath = file2, SizeBytes = 6 },
                    Image = new ImageMetadata { FilePath = file2, FileName = "clip.mp4", FileSizeBytes = 6, Width = 640, Height = 480 },
                },
                new AssetDto
                {
                    Id = 3,
                    Kind = AssetType.Audio,
                    Name = "missing",
                    InPool = true,
                    Source = new MediaSourceDto { AbsolutePath = missing, SizeBytes = 0 },
                },
            ],
            Timelines =
            [
                new TimelineDto { Id = 1, Name = "CollectedProj", Width = 1920, Height = 1080, FrameRate = FrameRate.Fps30 },
            ],
        };

        string dest = Path.Combine(root, "collected_out");
        CollectResult result = ProjectCollector.CollectFromSnapshot(snapshot, dest);

        Check("copied 2 unique files", result.FilesCopied == 2);
        Check("skipped 1 missing file", result.MissingSkipped == 1);
        Check("project file exists", File.Exists(result.ProjectPath));
        Check("Media/clip.mp4 exists", File.Exists(Path.Combine(dest, "Media", "clip.mp4")));
        Check("Media/clip_2.mp4 exists", File.Exists(Path.Combine(dest, "Media", "clip_2.mp4")));

        SparkyFile roundTripped = SparkyIo.Read(result.ProjectPath);
        Check("round-trip asset 1 relative path", roundTripped.Assets[0].Source?.RelativePath == "Media/clip.mp4");
        Check("round-trip asset 2 deduplicated path", roundTripped.Assets[1].Source?.RelativePath == "Media/clip_2.mp4");
    }

    private static void TestExportFormats()
    {
        var s264 = new ExportSettings { OutputPath = "out.mp4", StartFrame = 0, EndFrame = 30, Codec = ExportCodec.H264, Quality = ExportQuality.High };
        var s265 = new ExportSettings { OutputPath = "out.mp4", StartFrame = 0, EndFrame = 30, Codec = ExportCodec.H265, Quality = ExportQuality.Medium };

        List<string> cpu = ExportFormats.Arguments(s264, 1920, 1080, 30, null, "out.mp4", hardware: false);
        Check("CPU H264 uses libx264", cpu.Contains("libx264") && cpu.Contains("+faststart"));

        List<string> nvenc = ExportFormats.Arguments(s264, 1920, 1080, 30, null, "out.mp4", hardware: true, hardwareEncoderOverride: "h264_nvenc");
        Check("NVENC args", nvenc.Contains("h264_nvenc") && nvenc.Contains("-spatial-aq"));

        List<string> amf = ExportFormats.Arguments(s264, 1920, 1080, 30, null, "out.mp4", hardware: true, hardwareEncoderOverride: "h264_amf");
        Check("AMF args", amf.Contains("h264_amf") && amf.Contains("-qp_i"));

        List<string> qsv = ExportFormats.Arguments(s264, 1920, 1080, 30, null, "out.mp4", hardware: true, hardwareEncoderOverride: "h264_qsv");
        Check("QSV args", qsv.Contains("h264_qsv") && qsv.Contains("-global_quality"));

        List<string> vaapi = ExportFormats.Arguments(s265, 1920, 1080, 30, null, "out.mp4", hardware: true, hardwareEncoderOverride: "hevc_vaapi");
        Check("VAAPI args", vaapi.Contains("-vaapi_device") && vaapi.Contains("hevc_vaapi") && vaapi.Contains("hvc1") && vaapi.Any(x => x.Contains("hwupload")));

        // VAAPI uses the render node it was proven on (renderD128 is often an NVIDIA card on PCs with a second AMD / Intel GPU)
        List<string> vaapiNode = ExportFormats.Arguments(s265, 1920, 1080, 30, null, "out.mp4", hardware: true, hardwareEncoderOverride: "hevc_vaapi", vaapiDevice: "/dev/dri/renderD129");
        Check("VAAPI render node is passed on", vaapiNode.Contains("/dev/dri/renderD129") && !vaapiNode.Contains("/dev/dri/renderD128"));

        // GPU encoder choice: the vendors in the PC first, on both platforms
        IReadOnlyList<string> nvAmdLinux = HardwareEncoders.Candidates(ExportCodec.H264, false, GpuVendors.Nvidia | GpuVendors.Amd);
        Check("Linux NVIDIA + AMD: NVENC, then VAAPI", nvAmdLinux[0] == "h264_nvenc" && nvAmdLinux[1] == "h264_vaapi" && nvAmdLinux.Contains("h264_qsv"));
        IReadOnlyList<string> amdWin = HardwareEncoders.Candidates(ExportCodec.H265, true, GpuVendors.Amd);
        Check("Windows AMD: AMF first, NVENC still a fallback", amdWin[0] == "hevc_amf" && amdWin.Contains("hevc_nvenc") && !amdWin.Contains("hevc_vaapi"));
        Check("Linux AMD only: VAAPI first", HardwareEncoders.Candidates(ExportCodec.H264, false, GpuVendors.Amd)[0] == "h264_vaapi");
        Check("PCI vendor ids", HardwareEncoders.VendorFromId("0x10de\n") == GpuVendors.Nvidia && HardwareEncoders.VendorFromId("0x1002") == GpuVendors.Amd && HardwareEncoders.VendorFromId("0x8086") == GpuVendors.Intel);
        Check("Adapter names", HardwareEncoders.VendorFromText("NVIDIA GeForce RTX 3090") == GpuVendors.Nvidia && HardwareEncoders.VendorFromText("AMD Radeon RX 7900 XT") == GpuVendors.Amd);
        Check("GPU encoder size limits", HardwareEncoders.SupportsSize(ExportCodec.H264, 3840, 2160) && !HardwareEncoders.SupportsSize(ExportCodec.H264, 7680, 4320) && HardwareEncoders.SupportsSize(ExportCodec.H265, 7680, 4320));

        string tooNew = HardwareEncoders.Explain("h264_nvenc", "Driver does not support the required nvenc API version. Required: 13.1 Found: 13.0");
        Check("NVENC API too new is explained", tooNew.Contains("newer NVIDIA driver") && tooNew.Contains("13.1") && tooNew.Contains("13.0"));
        Check("NVENC unsupported device is explained", HardwareEncoders.Explain("h264_nvenc", "OpenEncodeSessionEx failed: unsupported device (2)").Contains("unsupported device"));
        Check("VAAPI without a display is explained", HardwareEncoders.Explain("h264_vaapi", "No VA display found for device /dev/dri/renderD129.").Contains("VAAPI"));

        // Raw NV12 GPU conversion path
        Check("CanUseRawNv12 H264 8-bit", ExportFormats.CanUseRawNv12(s264));
        Check("CanUseRawNv12 H265 8-bit", ExportFormats.CanUseRawNv12(s265));
        Check("CanUseRawNv12 H265 10-bit false", !ExportFormats.CanUseRawNv12(s265 with { ColorDepth = ExportColorDepth.Bit10 }));
        Check("CanUseRawNv12 ProRes false", !ExportFormats.CanUseRawNv12(s264 with { Codec = ExportCodec.ProRes }));
        Check("CanUseRawNv12 VP9 false", !ExportFormats.CanUseRawNv12(s264 with { Codec = ExportCodec.VP9 }));
        Check("CanUseRawNv12 PNG false", !ExportFormats.CanUseRawNv12(s264 with { Codec = ExportCodec.PngSequence }));
        Check("CanUseRawNv12 subtitle burn-in false", !ExportFormats.CanUseRawNv12(s264 with { SubtitleBurnInPath = "subs.srt" }));

        var sScaled = s264 with { OutputShortSide = 720 };
        List<string> nvencNv12 = ExportFormats.Arguments(sScaled, 1920, 1080, 60, null, "out.mp4", hardware: true, hardwareEncoderOverride: "h264_nvenc", rawNv12: true);
        Check("NVENC rawNv12 uses nv12 input, scaled size, no -vf scale, nv12 output",
            nvencNv12.Contains("nv12") && nvencNv12.Contains("1280x720") && !nvencNv12.Contains("-vf") && nvencNv12.Contains("-pix_fmt"));
        int pfIdx = nvencNv12.IndexOf("-pix_fmt");
        Check("NVENC rawNv12 output pix_fmt is nv12", pfIdx >= 0 && nvencNv12[pfIdx + 1] == "nv12");

        List<string> vaapiNv12 = ExportFormats.Arguments(s265, 1920, 1080, 60, null, "out.mp4", hardware: true, hardwareEncoderOverride: "hevc_vaapi", rawNv12: true);
        int vfIdx = vaapiNv12.IndexOf("-vf");
        Check("VAAPI rawNv12 uses -vf hwupload only", vfIdx >= 0 && vaapiNv12[vfIdx + 1] == "hwupload");

        // Standalone audio range export formats
        Check("Audio extensions",
            ExportAudioFormats.Extension(ExportAudioFormat.Wav) == ".wav"
            && ExportAudioFormats.Extension(ExportAudioFormat.Wav24) == ".wav"
            && ExportAudioFormats.Extension(ExportAudioFormat.Mp3) == ".mp3"
            && ExportAudioFormats.Extension(ExportAudioFormat.Flac) == ".flac"
            && ExportAudioFormats.Extension(ExportAudioFormat.Aac) == ".m4a");
        Check("Audio HasBitrate",
            ExportAudioFormats.HasBitrate(ExportAudioFormat.Mp3)
            && ExportAudioFormats.HasBitrate(ExportAudioFormat.Aac)
            && !ExportAudioFormats.HasBitrate(ExportAudioFormat.Wav)
            && !ExportAudioFormats.HasBitrate(ExportAudioFormat.Wav24)
            && !ExportAudioFormats.HasBitrate(ExportAudioFormat.Flac));
        Check("Audio NeedsFfmpeg",
            !ExportAudioFormats.NeedsFfmpeg(ExportAudioFormat.Wav)
            && !ExportAudioFormats.NeedsFfmpeg(ExportAudioFormat.Wav24)
            && ExportAudioFormats.NeedsFfmpeg(ExportAudioFormat.Mp3)
            && ExportAudioFormats.NeedsFfmpeg(ExportAudioFormat.Flac)
            && ExportAudioFormats.NeedsFfmpeg(ExportAudioFormat.Aac));
        List<string> mp3Args = ExportAudioFormats.Arguments(ExportAudioFormat.Mp3, "in.wav", "out.mp3", 256);
        Check("Audio MP3 args", mp3Args.Contains("libmp3lame") && mp3Args.Contains("256k") && mp3Args.Contains("-vn") && mp3Args[^1] == "out.mp3");
        List<string> flacArgs = ExportAudioFormats.Arguments(ExportAudioFormat.Flac, "in.wav", "out.flac", 192);
        Check("Audio FLAC args", flacArgs.Contains("flac") && flacArgs.Contains("-vn") && flacArgs[^1] == "out.flac");
        List<string> aacArgs = ExportAudioFormats.Arguments(ExportAudioFormat.Aac, "in.wav", "out.m4a", 192);
        Check("Audio AAC args", aacArgs.Contains("aac") && aacArgs.Contains("192k") && aacArgs.Contains("+faststart") && aacArgs.Contains("-vn") && aacArgs[^1] == "out.m4a");
        Check("Audio EstimateBytes WAV16 1s", ExportAudioFormats.EstimateBytes(ExportAudioFormat.Wav, 30, 30, 192) == 48000L * 4 + 44);
        Check("Audio EstimateBytes WAV24 1s", ExportAudioFormats.EstimateBytes(ExportAudioFormat.Wav24, 30, 30, 192) == 48000L * 6 + 44);
        Check("Audio EstimateBytes MP3 1s", ExportAudioFormats.EstimateBytes(ExportAudioFormat.Mp3, 30, 30, 192) == 24000L);

        List<string> cpuNv12 = ExportFormats.Arguments(s264, 1920, 1080, 60, null, "out.mp4", hardware: false, rawNv12: true);
        Check("CPU rawNv12 omits -vf scale and outputs yuv420p", !cpuNv12.Contains("-vf") && cpuNv12.Contains("yuv420p"));

        // Opaque full-frame occlusion culling
        TestOpaqueFloor();
    }

    private static void TestOpaqueFloor()
    {
        double h = ScenePolicy.CanvasWorldHeight;
        double w = h * 1920.0 / 1080.0;
        Matrix4x4 fullFrame = Matrix4x4.CreateScale((float)w, (float)h, 1f);
        Matrix4x4 halfFrame = Matrix4x4.CreateScale((float)(w * 0.5), (float)(h * 0.5), 1f);
        Matrix4x4 rotated = Matrix4x4.CreateScale((float)w, (float)h, 1f) * Matrix4x4.CreateRotationZ(0.2f);

        var tl = new Timeline { Width = 1920, Height = 1080 };
        var track = tl.EnsureTrackExists(0);
        var assetA = new VideoAsset { Name = "a.mp4", SourcePath = "a.mp4" };
        var assetB = new VideoAsset { Name = "b.mp4", SourcePath = "b.mp4" };
        var clipA = new Clip { Type = ClipType.Video, Track = track, Asset = assetA, Start = 0, Duration = 100 };
        var clipB = new Clip { Type = ClipType.Video, Track = track, Asset = assetB, Start = 0, Duration = 100 };
        var srcA = new ResolvedLayer(clipA, assetA, 0.0, Fps: 60.0);
        var srcB = new ResolvedLayer(clipB, assetB, 0.0, Fps: 60.0);
        var lsA = new LayerSource(null, "a.mp4", 0.0, clipA.Id, "a");
        var lsB = new LayerSource(null, "b.mp4", 0.0, clipB.Id, "b");

        RenderScene MakeScene(RenderLayer top)
        {
            var s = new RenderScene { CanvasWidth = 1920, CanvasHeight = 1080 };
            s.Layers.Add(new RenderLayer(srcA, fullFrame, 1f, 0, 1920, 1080));
            s.Layers.Add(top);
            return s;
        }

        Check("Opaque full-frame video culls below",
            LayerDecoder.ComputeOpaqueFloor(MakeScene(new RenderLayer(srcB, fullFrame, 1f, 1, 1920, 1080)), [lsA, lsB]) == 1);
        Check("Semi-transparent top does NOT cull",
            LayerDecoder.ComputeOpaqueFloor(MakeScene(new RenderLayer(srcB, fullFrame, 0.5f, 1, 1920, 1080)), [lsA, lsB]) == 0);
        Check("Scaled-down top does NOT cull",
            LayerDecoder.ComputeOpaqueFloor(MakeScene(new RenderLayer(srcB, halfFrame, 1f, 1, 1920, 1080)), [lsA, lsB]) == 0);
        Check("Rotated top does NOT cull",
            LayerDecoder.ComputeOpaqueFloor(MakeScene(new RenderLayer(srcB, rotated, 1f, 1, 1920, 1080)), [lsA, lsB]) == 0);
        Check("Blended top does NOT cull",
            LayerDecoder.ComputeOpaqueFloor(MakeScene(new RenderLayer(srcB, fullFrame, 1f, 1, 1920, 1080, BlendMode: 1)), [lsA, lsB]) == 0);
        Check("Matte top prevents culling",
            LayerDecoder.ComputeOpaqueFloor(MakeScene(new RenderLayer(srcB, fullFrame, 1f, 1, 1920, 1080, MatteRole: 0)), [lsA, lsB]) == 0);
    }
}
