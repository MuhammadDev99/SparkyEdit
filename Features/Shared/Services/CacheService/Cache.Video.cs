namespace SparkyEdit.Features;

using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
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
            // A GIF's proxy is also the file the export reads (LayerDecoder.OriginalPathOf), so it keeps the GIF's size (4K at most)
            bool gif = GifMedia.IsGifPath(source);
            double maxPixels = gif ? 3840.0 * 2160.0 : 1920.0 * 1080.0;
            double scale = Math.Min(1.0, Math.Sqrt(maxPixels / Math.Max(1L, (long)_dispW * _dispH)));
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
            if (gif)
            {
                // Constant frame rate that keeps the GIF's timing with as few pictures as possible (see GifFrameRateAsync), transparency flattened onto
                // black (NV12 has no alpha), no hardware decoder exists for GIF. Near lossless: 256 colours, tiny files, and this file is the "original" of the asset.
                string rate = await GifFrameRateAsync(source, videoInfo);
                string scaleStep = targetW == _dispW && targetH == _dispH ? "" : $"scale={targetW}:{targetH}:flags=lanczos,";
                string graph = $"[0:v:0]fps={rate},{scaleStep}format=rgba[g];"
                             + $"color=c=black:s={targetW}x{targetH}:r={rate}[bg];"
                             + "[bg][g]overlay=shortest=1:format=auto,setsar=1,format=yuv420p[v]";
                string[] head = { "-y", "-i", source, "-filter_complex", graph, "-map", "[v]" };
                string[] nvencGif =
                {
                    "-an", "-c:v", "hevc_nvenc", "-preset", "p4", "-tune", "hq", "-g", "0", "-bf", "0",
                    "-rc", "constqp", "-qp", "18", "-tag:v", "hvc1", "-movflags", "+faststart",
                };
                // x264 ultrafast first: a GIF is small, it finishes in a fraction of a second, whereas starting an NVENC session alone takes longer
                attempts.Add(Join(head, new[]
                {
                    "-an", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "16", "-g", "1", "-movflags", "+faststart", vTmp,
                }));
                attempts.Add(Join(head, nvencGif, new[] { vTmp }));
            }
            else
            {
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
            }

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
    /// The frame rate a GIF is conformed to, as ffmpeg writes it ("25", "100/4"). ffprobe's own frame rate for a GIF is unreliable (it can say 50 or 100
    /// for a 20 fps GIF), so the real delay of every frame is read (packets only: nothing is decoded). The GIF's delays are in 1/100 s:
    /// the greatest common divisor of them is the lowest constant rate that shows every frame at exactly its time. If that rate would need
    /// more than twice the GIF's own number of pictures (or more than 60 a second), the GIF's average rate is used instead: about one
    /// picture per GIF frame, a frame only ever off by a few hundredths of a second.
    /// </summary>
    private async Task<string> GifFrameRateAsync(string source, JsonObject videoInfo)
    {
        string? text = await FfmpegTools.ProbeRawAsync(
            new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "packet=duration_time", "-of", "csv=p=0", source }, _ct);

        var delays = new List<long>();
        foreach (string line in (text ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (double.TryParse(line.TrimEnd(','), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) && seconds > 0.0)
                delays.Add(Math.Max(1L, (long)Math.Round(seconds * 100.0)));
        }

        if (delays.Count > 0)
        {
            long total = delays.Sum();
            long g = delays.Aggregate(Gcd);
            double average = delays.Count * 100.0 / total;
            double exact = 100.0 / g;

            if (exact <= 60.0 && exact <= average * 2.0)
                return g == 1 ? "100" : $"100/{g}";

            if (average >= 60.0)
                return "60";
            return average < 1.0 ? "1" : $"{delays.Count * 100L}/{total}";
        }

        // No frame list: ffprobe's own rates, never more than 30 (a GIF is not shown faster)
        foreach (string key in new[] { "avg_frame_rate", "r_frame_rate" })
        {
            string[] parts = (CacheProbe.Str(videoInfo[key]) ?? string.Empty).Split('/');
            if (parts.Length == 2 && long.TryParse(parts[0], out long num) && long.TryParse(parts[1], out long den) && num > 0 && den > 0)
            {
                double fps = (double)num / den;
                if (fps > 30.0)
                    return "30";
                if (fps >= 1.0)
                    return $"{num}/{den}";
            }
        }
        return "25";
    }

    private static long Gcd(long a, long b)
    {
        while (b != 0)
            (a, b) = (b, a % b);
        return a;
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
