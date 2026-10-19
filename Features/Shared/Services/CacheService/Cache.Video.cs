namespace SparkyEdit.Features;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

// Video proxy (HEVC NVENC, falling back to x264) and image proxy.
internal sealed partial class CacheJob
{
    /// <summary>NVIDIA hardware decoders by source codec. Only used when the picture needs no CPU filters.</summary>
    private static readonly Dictionary<string, string> CuvidDecoders = new()
    {
        ["av1"] = "av1_cuvid",
        ["h264"] = "h264_cuvid",
        ["hevc"] = "hevc_cuvid",
        ["vp9"] = "vp9_cuvid",
        ["vp8"] = "vp8_cuvid",
        ["mpeg4"] = "mpeg4_cuvid",
        ["mjpeg"] = "mjpeg_cuvid",
    };

    private static string[] Join(params string[][] parts) => parts.SelectMany(p => p).ToArray();

    private async Task MakeVideoProxyAsync(JsonObject videoInfo)
    {
        long tStage = Stopwatch.GetTimestamp();
        string source = _primary.FullPath;
        string vOut = Path.Combine(_cacheRoot, "Video", _contentHash + ".mp4");
        string codec = CacheProbe.Str(videoInfo["codec_name"]) ?? string.Empty;

        if (await IsVideoReusableAsync(vOut))
        {
            Progress("VideoProxy", 100, (int)(_wVideo * 100));
        }
        else
        {
            double scale = Math.Min(1.0, Math.Sqrt(1920.0 * 1080.0 / Math.Max(1L, (long)_dispW * _dispH)));
            int targetW = Math.Max(2, (int)Math.Round(_dispW * scale) / 2 * 2);
            int targetH = Math.Max(2, (int)Math.Round(_dispH * scale) / 2 * 2);

            string vTmp = CacheFiles.PartialPath(vOut);
            _scratch.Add(vTmp);

            void OnProgress(int stagePct) => Progress("VideoProxy", stagePct, (int)(stagePct * _wVideo));

            string[] nvenc =
            {
                "-an", "-c:v", "hevc_nvenc", "-preset", "p4", "-tune", "hq", "-g", "0", "-bf", "0",
                "-rc", "constqp", "-qp", "25", "-tag:v", "hvc1", "-movflags", "+faststart",
            };
            string cpuFilter = $"scale={targetW}:{targetH}:flags=lanczos,setsar=1,format=yuv420p";
            string map = "0:" + (CacheProbe.Str(videoInfo["index"]) ?? "0");

            var attempts = new List<string[]>();
            if (CuvidDecoders.TryGetValue(codec, out string? cuvid) && !_special) // rotated / anamorphic sources need CPU filters
            {
                attempts.Add(Join(
                    new[] { "-y", "-hwaccel", "cuda", "-hwaccel_output_format", "cuda", "-c:v", cuvid, "-i", source,
                            "-vf", $"scale_cuda={targetW}:{targetH}:interp_algo=lanczos:format=yuv420p" },
                    nvenc, new[] { vTmp }));
            }
            attempts.Add(Join(new[] { "-y", "-i", source, "-map", map, "-vf", cpuFilter }, nvenc, new[] { vTmp }));
            attempts.Add(Join(new[]
            {
                "-y", "-i", source, "-map", map, "-vf", cpuFilter, "-an", "-c:v", "libx264", "-preset", "ultrafast",
                "-crf", "22", "-g", "1", "-movflags", "+faststart", vTmp,
            }));

            string lastError = string.Empty;
            bool success = false;
            foreach (string[] args in attempts)
            {
                CacheFiles.Discard(vTmp);
                (bool ok, lastError) = await FfmpegTools.RunAsync(args, _totalDuration, OnProgress, _ct);
                if (ok && CacheFiles.FileOk(vTmp))
                {
                    success = true;
                    break;
                }
            }
            if (!success)
                throw new CacheJobException($"Video proxy could not be created. {lastError}");

            await CacheFiles.CommitAsync(vTmp, vOut, _ct);
        }

        _artifacts.VideoProxy = vOut;
        SetTiming("VideoProxy", tStage);
        Progress("VideoProxy", 100, (int)(_wVideo * 100));
    }

    /// <summary>
    /// Reuse an existing proxy only if it is complete: right length AND its tail really decodes. (The duration lives in the header
    /// with +faststart, so a truncated file still claims the full length.)
    /// </summary>
    private async Task<bool> IsVideoReusableAsync(string path)
    {
        if (_force || _totalDuration <= 0 || !CacheFiles.FileOk(path))
            return false;

        double d = await FfmpegTools.ProbeDurationAsync(path, _ct);
        if (d <= 0 || Math.Abs(d - _totalDuration) > Math.Max(1.0, 0.01 * _totalDuration))
            return false;

        var (ok, err) = await FfmpegTools.RunQuickAsync(new[] { "-sseof", "-1", "-i", path, "-f", "null", "-" }, _ct, 120);
        return ok && err.Length == 0;
    }

    private async Task MakeImageProxyAsync()
    {
        long tImg = Stopwatch.GetTimestamp();
        string imgOut = Path.Combine(_cacheRoot, "Image", _contentHash + ".png");
        string imgTmp = CacheFiles.PartialPath(imgOut);
        _scratch.Add(imgTmp);

        Progress("ImageProxy", 50, 40);
        var (ok, err) = await FfmpegTools.RunQuickAsync(new[]
        {
            "-y", "-i", _primary.FullPath, "-frames:v", "1",
            "-vf", "scale='min(1920,iw)':-2:flags=lanczos,format=rgba",
            "-c:v", "png", "-compression_level", "3", imgTmp,
        }, _ct);
        if (!(ok && CacheFiles.FileOk(imgTmp)))
            throw new CacheJobException($"Image could not be converted. {err}");

        await CacheFiles.CommitAsync(imgTmp, imgOut, _ct);
        _artifacts.ImageProxy = imgOut;
        SetTiming("ImageProxy", tImg);
        Progress("ImageProxy", 100, 80);
    }
}
