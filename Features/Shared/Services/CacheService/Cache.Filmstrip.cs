namespace SparkyEdit.Features;

using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

// Filmstrip sheets (optional) and posters (optional). Failing here only produces a warning.
internal sealed partial class CacheJob
{
    private const int SheetColumns = 8;
    private const int SheetRows = 8;
    private const double IntervalSeconds = 2.0;

    private static string[] SheetFiles(string dir)
    {
        string[] files = Directory.Exists(dir) ? Directory.GetFiles(dir, "s_*.jpg") : Array.Empty<string>();
        Array.Sort(files, StringComparer.Ordinal); // %05d => lexical order == numeric order
        return files;
    }

    private async Task MakeFilmstripAsync()
    {
        long tFilm = Stopwatch.GetTimestamp();
        string sheetsDir = Path.Combine(_cacheRoot, "Thumbnails", "Filmstrips");
        string scratchDir = CacheFiles.PartialDir(sheetsDir, _contentHash);
        _scratch.Add(scratchDir);

        double filmDuration = await FfmpegTools.ProbeDurationAsync(_artifacts.VideoProxy!, _ct);
        if (filmDuration <= 0)
            filmDuration = _totalDuration;

        double interval = filmDuration >= IntervalSeconds ? IntervalSeconds : 1.0;
        int baseFilmPct = (int)((_wVideo + _wAudio) * 100);
        void OnFilmProgress(int stagePct) => Progress("Filmstrip", stagePct, (int)(baseFilmPct + stagePct * _wFilm));

        CacheFiles.Discard(scratchDir);
        Directory.CreateDirectory(scratchDir);
        string pattern = Path.Combine(scratchDir, "s_%05d.jpg");

        bool filmOk = false;
        string filmError = string.Empty;

        // Primary: seek directly to each sampled timestamp on CPU using ffconcat so we only decode the frames we keep
        // instead of decoding 100% of the proxy (which pins NVDEC for minutes on long 60 fps videos).
        if (filmDuration > 0)
        {
            int frameCount = Math.Max(1, (int)(filmDuration / interval + 0.5));
            double maxSeek = Math.Max(0.0, filmDuration - 0.05);
            string escapedProxy = _artifacts.VideoProxy!.Replace("'", "'\\''");
            string concatPath = Path.Combine(scratchDir, "concat.txt");

            var sb = new StringBuilder("ffconcat version 1.0\n");
            for (int i = 0; i < frameCount; i++)
            {
                double t = Math.Min(i * interval, maxSeek);
                sb.Append("file '").Append(escapedProxy).Append("'\n");
                sb.Append(CultureInfo.InvariantCulture, $"inpoint {t:F6}\n");
                sb.Append(CultureInfo.InvariantCulture, $"outpoint {t + 0.000001:F6}\n");
                sb.Append(CultureInfo.InvariantCulture, $"duration {interval:F6}\n");
            }
            await File.WriteAllTextAsync(concatPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), _ct);

            string seekFilter = string.Create(CultureInfo.InvariantCulture,
                $"fps=1/{interval:G}:eof_action=pass,scale={_tileW}:{_tileH},tile={SheetColumns}x{SheetRows}");
            (bool ok, filmError) = await FfmpegTools.RunAsync(
                new[] { "-y", "-f", "concat", "-safe", "0", "-i", concatPath, "-vf", seekFilter, "-start_number", "0", "-q:v", "3", pattern },
                frameCount * interval, OnFilmProgress, _ct);
            if (ok && SheetFiles(scratchDir).Length > 0)
                filmOk = true;
        }

        // Fallback: sequential CPU decode (no -hwaccel cuda) when duration is unknown or ffconcat fails.
        if (!filmOk)
        {
            foreach (string stale in SheetFiles(scratchDir))
                CacheFiles.Discard(stale);

            string filter = string.Create(CultureInfo.InvariantCulture,
                $"fps=1/{interval:G},scale={_tileW}:{_tileH},tile={SheetColumns}x{SheetRows}");
            (bool ok, filmError) = await FfmpegTools.RunAsync(
                new[] { "-y", "-i", _artifacts.VideoProxy!, "-vf", filter, "-start_number", "0", "-q:v", "3", pattern },
                filmDuration > 0 ? filmDuration : _totalDuration, OnFilmProgress, _ct);
            if (ok && SheetFiles(scratchDir).Length > 0)
                filmOk = true;
        }

        if (filmOk)
        {
            string[] newSheets = SheetFiles(scratchDir);
            foreach (string old in Directory.GetFiles(sheetsDir, $"{_contentHash}_*.jpg"))
                CacheFiles.Discard(old);

            var finalSheets = new List<string>();
            for (int i = 0; i < newSheets.Length; i++)
            {
                string dest = Path.Combine(sheetsDir, $"{_contentHash}_{i:D5}.jpg");
                await CacheFiles.CommitAsync(newSheets[i], dest, _ct);
                finalSheets.Add(dest);
            }

            const int framesPerSheet = SheetColumns * SheetRows;
            // ffmpeg's fps filter emits round-half-up(duration / interval) frames, based on the proxy's own duration. Being one
            // too high would show a blank last tile, so stay exact.
            int estFrames = filmDuration > 0 ? Math.Max(1, (int)(filmDuration / interval + 0.5)) : 1;
            int totalFrames = Math.Max((finalSheets.Count - 1) * framesPerSheet + 1, Math.Min(estFrames, finalSheets.Count * framesPerSheet));

            _artifacts.Filmstrip = new JsonObject
            {
                ["TileWidth"] = _tileW,
                ["TileHeight"] = _tileH,
                ["AspectRatio"] = _aspectRatio,
                ["Columns"] = SheetColumns,
                ["Rows"] = SheetRows,
                ["FramesPerSheet"] = framesPerSheet,
                ["SheetWidth"] = SheetColumns * _tileW,
                ["SheetHeight"] = SheetRows * _tileH,
                ["IntervalSeconds"] = interval,
                ["TotalFrames"] = totalFrames,
                ["TotalSheets"] = finalSheets.Count,
                ["Sheets"] = new JsonArray(finalSheets.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
            };
        }
        else
        {
            Warn($"Filmstrip could not be created: {filmError}");
        }

        CacheFiles.Discard(scratchDir);
        SetTiming("Filmstrip", tFilm);
        Progress("Filmstrip", 100, (int)((_wVideo + _wAudio + _wFilm) * 100));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Posters
    // ---------------------------------------------------------------------------------------------------------------

    private async Task MakePostersAsync()
    {
        long tPosters = Stopwatch.GetTimestamp();
        string postersDir = Path.Combine(_cacheRoot, "Thumbnails", "Posters");
        string jpgPoster = Path.Combine(postersDir, _contentHash + ".jpg");

        if (_isVideo && _artifacts.VideoProxy != null)
        {
            double seek = Math.Max(0.0, _totalDuration * 0.10);
            string proxy = _artifacts.VideoProxy;

            _artifacts.Poster = await MakePosterAsync(jpgPoster, async tmp =>
            {
                string error = string.Empty;
                foreach (double ss in new[] { seek, 0.0 }) // second try without seeking, for very short clips
                {
                    var result = await FfmpegTools.RunQuickAsync(new[]
                    {
                        "-y", "-ss", ss.ToString("F2", CultureInfo.InvariantCulture), "-i", proxy,
                        "-frames:v", "1", "-vf", $"scale={_tileW}:{_tileH}", "-q:v", "2", tmp,
                    }, _ct);
                    if (result.Ok && CacheFiles.FileOk(tmp))
                        return (true, string.Empty);
                    error = result.Message;
                }
                return (false, error);
            });
        }
        else if (_isImage)
        {
            _artifacts.Poster = await MakePosterAsync(jpgPoster, tmp => FfmpegTools.RunQuickAsync(new[]
            {
                "-y", "-i", _primary.FullPath, "-frames:v", "1", "-vf", $"scale={_tileW}:{_tileH}", "-q:v", "2", tmp,
            }, _ct));
        }

        for (int idx = 0; idx < _artifacts.AudioTracks.Count; idx++)
        {
            string track = _artifacts.AudioTracks[idx];
            string? poster = await MakePosterAsync(
                Path.Combine(postersDir, $"{_contentHash}_audio_{idx}.jpg"),
                tmp => FfmpegTools.RunQuickAsync(new[]
                {
                    "-y", "-i", track, "-filter_complex",
                    "aformat=channel_layouts=mono,showwavespic=s=960x540:colors=#38BDF8:scale=sqrt",
                    "-frames:v", "1", "-q:v", "2", tmp,
                }, _ct));
            _artifacts.AudioPosters.Add(poster ?? string.Empty); // keep index-aligned with AudioTracks
        }

        if (_isAudio && _artifacts.AudioPosters.Count > 0 && _artifacts.AudioPosters[0].Length > 0)
            _artifacts.Poster = _artifacts.AudioPosters[0];

        SetTiming("Posters", tPosters);
        Progress("Poster", 100, 100);
    }

    private async Task<string?> MakePosterAsync(string outFinal, Func<string, Task<(bool Ok, string Message)>> build)
    {
        string tmp = CacheFiles.PartialPath(outFinal);
        _scratch.Add(tmp);
        var (ok, err) = await build(tmp);
        if (ok && CacheFiles.FileOk(tmp))
        {
            await CacheFiles.CommitAsync(tmp, outFinal, _ct);
            return outFinal;
        }

        CacheFiles.Discard(tmp);
        Warn($"Poster {Path.GetFileName(outFinal)} could not be created: {err}");
        return null;
    }
}
