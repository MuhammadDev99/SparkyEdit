namespace SparkyEdit.Mcp;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.TranscribePanel;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AssetCore = global::SparkyEdit.AssetPanel.Core;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;
using TlTimeline = global::SparkyEdit.TimelinePanel.Core.Timeline;

/// <summary>
/// Source-cached, boolean-toggle speech editing workflow:
///   - <c>prepare</c>: transcribes an unedited source audio asset once, caches exact word timestamps,
///     and writes a clean <c>.edit.json</c> with fillers/stutters/repeats pre-marked <c>false</c>.
///   - <c>preview</c>: renders <c>clean</c>, <c>diff</c>, or <c>summary</c> text from <c>.edit.json</c>.
///   - <c>apply</c>: maps kept/dropped source word intervals onto the current timeline via <c>SourceIn</c>
///     and cuts all tracks in sync as a single undo step (zero re-transcription).
/// </summary>
internal static class McpSpeechEdit
{
    private const double PauseSplitSec = 0.65;
    private const double MinWordSpanSec = 0.08;
    private const double MinCutOverlapSec = 0.02;

    private static readonly HashSet<string> RemoveBrackets = new(StringComparer.OrdinalIgnoreCase)
    {
        "[uh]", "[um]", "[lipsmack]", "[breath]", "[throatclearing]",
    };

    private static readonly Regex FillerWordRegex = new(
        @"^\[?(uh+|um+|umm+|erm+|hmm+|ah+|eh+|mm+)\]?[.,!?]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static async Task<McpResult> RunAsync(JObject a, CancellationToken ct)
    {
        string action = (Args.Str(a, "action") ?? string.Empty).Trim().ToLowerInvariant();
        return action switch
        {
            "prepare" => await PrepareAsync(a, ct),
            "preview" => await PreviewAsync(a),
            "apply" => await ApplyAsync(a),
            _ => McpResult.Error("action is required and must be one of: \"prepare\", \"preview\", \"apply\"."),
        };
    }

    // ------------------------------------------------------------------ prepare

    private static async Task<McpResult> PrepareAsync(JObject a, CancellationToken ct)
    {
        string engine = (Args.Str(a, "engine") ?? "crisper").Trim().ToLowerInvariant();
        if (engine != "crisper" && engine != "qwen")
            return McpResult.Error("engine must be \"crisper\" (default) or \"qwen\".");
        string language = (Args.Str(a, "language") ?? "auto").Trim();
        bool force = a.Value<bool?>("force") ?? false;
        string? assetArg = Args.Str(a, "asset");

        (AudioAsset? asset, string? resolveErr) = await McpCreate.OnUiAsync(() =>
        {
            TlTimeline? tl = TimelineContext.Instance.ActiveTimeline;
            if (tl == null)
                return Task.FromResult<(AudioAsset?, string?)>((null, "No project is open in the editor."));
            AudioAsset? found = ResolveAudioAsset(tl, assetArg);
            if (found == null)
                return Task.FromResult<(AudioAsset?, string?)>((null,
                    string.IsNullOrWhiteSpace(assetArg)
                        ? "No AudioAsset found on the active timeline."
                        : $"AudioAsset \"{assetArg}\" not found in the project."));
            if (string.IsNullOrEmpty(found.SourcePath) || !File.Exists(found.SourcePath))
                return Task.FromResult<(AudioAsset?, string?)>((null, $"Source file not found: {found.SourcePath}"));
            return Task.FromResult<(AudioAsset?, string?)>((found, null));
        });

        if (resolveErr != null || asset == null)
            return McpResult.Error(resolveErr ?? "Could not resolve audio asset.");

        string editDir = GetSpeechEditsDirectory();
        Directory.CreateDirectory(editDir);

        string safeName = SanitizeFileName(string.IsNullOrWhiteSpace(asset.Name) ? Path.GetFileName(asset.SourcePath) : asset.Name);
        string cacheFileName = $"{safeName}.{engine}.cache.json";
        string cachePath = Path.Combine(editDir, cacheFileName);
        string editPath = Path.Combine(editDir, $"{safeName}.edit.json");

        var fi = new FileInfo(asset.SourcePath);
        bool cacheHit = false;
        JObject? cacheObj = null;

        if (!force && File.Exists(cachePath))
        {
            try
            {
                JObject existing = JObject.Parse(await File.ReadAllTextAsync(cachePath, ct));
                long cachedSize = existing.Value<long?>("fileSize") ?? -1;
                long cachedTicks = existing.Value<long?>("mtimeUtcTicks") ?? -1;
                string? cachedEngine = existing.Value<string>("engine");
                if (cachedSize == fi.Length
                    && cachedTicks == fi.LastWriteTimeUtc.Ticks
                    && string.Equals(cachedEngine, engine, StringComparison.OrdinalIgnoreCase)
                    && existing["words"] is JArray { Count: > 0 })
                {
                    cacheObj = existing;
                    cacheHit = true;
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                // Re-transcribe if cache is unreadable
            }
        }

        if (cacheObj == null)
        {
            Func<TranscribeRequest, CancellationToken, Task<TranscribeResponse>> transcribe =
                engine == "crisper" ? SpeechTranscribeClient.TranscribeVerbatimAsync : SpeechTranscribeClient.TranscribeAsync;

            TranscribeResponse resp = await transcribe(
                new TranscribeRequest
                {
                    AudioPath = asset.SourcePath,
                    SourceStartSec = 0,
                    DurationSec = 0,
                    Language = language,
                    SeparateSpeakers = false,
                },
                ct);

            if (!resp.Ok)
                return McpResult.Error(resp.Error ?? "Transcription failed.");

            var flatWords = new List<(string Word, double Start, double End)>();
            foreach (TranscribedSpeaker spk in resp.Speakers)
            {
                foreach (TranscribedWord w in spk.Words)
                {
                    string tok = w.Word.Trim();
                    if (tok.Length == 0)
                        continue;
                    flatWords.Add((tok, w.StartSec, Math.Max(w.EndSec, w.StartSec)));
                }
            }
            flatWords.Sort((x, y) => x.Start.CompareTo(y.Start));

            var wordsArr = new JArray();
            for (int i = 0; i < flatWords.Count; i++)
            {
                wordsArr.Add(new JObject
                {
                    ["id"] = i,
                    ["word"] = flatWords[i].Word,
                    ["start"] = Math.Round(flatWords[i].Start, 3),
                    ["end"] = Math.Round(flatWords[i].End, 3),
                });
            }

            double dur = resp.DurationSec > 0 ? resp.DurationSec : (flatWords.Count > 0 ? flatWords[^1].End : 0);
            cacheObj = new JObject
            {
                ["asset"] = asset.Name,
                ["sourcePath"] = asset.SourcePath,
                ["fileSize"] = fi.Length,
                ["mtimeUtcTicks"] = fi.LastWriteTimeUtc.Ticks,
                ["engine"] = engine,
                ["duration"] = Math.Round(dur, 3),
                ["words"] = wordsArr,
            };

            await File.WriteAllTextAsync(cachePath, cacheObj.ToString(Formatting.Indented), Encoding.UTF8, ct);
        }

        var cachedWords = (JArray)cacheObj["words"]!;
        bool editCreated = false;
        if (force || !File.Exists(editPath))
        {
            string editJson = BuildEditJsonText(asset.Name, cacheFileName, cachedWords);
            await File.WriteAllTextAsync(editPath, editJson, Encoding.UTF8, ct);
            editCreated = true;
        }

        JObject editObj = JObject.Parse(await File.ReadAllTextAsync(editPath, ct));
        var (keptSegs, totalSegs, keptWords, totalWords) = CountEditStats(editObj);

        var result = new JObject
        {
            ["cacheHit"] = cacheHit,
            ["editCreated"] = editCreated,
            ["asset"] = asset.Name,
            ["assetId"] = asset.Id,
            ["engine"] = engine,
            ["durationSeconds"] = Math.Round(cacheObj.Value<double?>("duration") ?? 0, 3),
            ["cachePath"] = cachePath,
            ["editPath"] = editPath,
            ["segmentsKept"] = keptSegs,
            ["segmentsTotal"] = totalSegs,
            ["wordsKept"] = keptWords,
            ["wordsTotal"] = totalWords,
            ["preMarkedFalse"] = totalWords - keptWords,
            ["nextStep"] = "Flip true/false on segments or words in editPath, inspect with speech_edit action='preview', then call action='apply'.",
        };
        return McpResult.Text(result.ToString(Formatting.Indented));
    }

    // ------------------------------------------------------------------ preview

    private static async Task<McpResult> PreviewAsync(JObject a)
    {
        string? pathArg = Args.Str(a, "path");
        string mode = (Args.Str(a, "mode") ?? "clean").Trim().ToLowerInvariant();
        if (mode != "clean" && mode != "diff" && mode != "summary")
            return McpResult.Error("mode must be \"clean\", \"diff\", or \"summary\".");

        string? editPath = ResolveEditPath(pathArg);
        if (editPath == null || !File.Exists(editPath))
            return McpResult.Error("No .edit.json file found. Call speech_edit with action=\"prepare\" first, or pass path.");

        JObject editObj = JObject.Parse(await File.ReadAllTextAsync(editPath));
        JObject? cacheObj = LoadPairedCache(editPath, editObj);

        var (keptSegs, totalSegs, keptWords, totalWords) = CountEditStats(editObj);
        int droppedWords = totalWords - keptWords;
        double? rawDur = cacheObj?.Value<double?>("duration");
        double? estDur = cacheObj != null ? EstimateKeptDuration(editObj, cacheObj) : null;

        var sb = new StringBuilder();
        sb.Append($"Summary ({editObj.Value<string>("asset") ?? "?"}): {keptSegs}/{totalSegs} segments kept, {keptWords}/{totalWords} words kept ({droppedWords} dropped)");
        if (estDur.HasValue)
        {
            if (rawDur.HasValue && rawDur.Value > 0)
            {
                double saved = Math.Max(0, rawDur.Value - estDur.Value);
                double pct = saved / rawDur.Value * 100.0;
                sb.Append($" | est. duration: {FmtMmss(estDur.Value)} / {FmtMmss(rawDur.Value)} (saved {FmtMmss(saved)}, {pct:0.0}%)");
            }
            else
            {
                sb.Append($" | est. duration: {FmtMmss(estDur.Value)}");
            }
        }

        if (mode == "summary")
            return McpResult.Text(sb.ToString());

        (int? lo, int? hi) = ParseSlice(Args.Str(a, "segments"));
        string? needle = Args.Str(a, "search")?.Trim();
        if (string.IsNullOrEmpty(needle)) needle = null;

        sb.AppendLine().AppendLine();
        double? prevEnd = null;
        foreach (JObject seg in (editObj["segments"] as JArray ?? []).OfType<JObject>())
        {
            int sid = seg.Value<int>("id");
            if (lo.HasValue && sid < lo.Value) continue;
            if (hi.HasValue && sid >= hi.Value) continue;

            JArray wordsArr = seg["words"] as JArray ?? [];
            string allText = string.Join(" ", wordsArr.OfType<JArray>().Where(w => w.Count >= 2).Select(w => w[1].ToString()));
            if (needle != null && !allText.Contains(needle, StringComparison.OrdinalIgnoreCase))
                continue;

            JArray tArr = seg["t"] as JArray ?? [];
            double t0 = tArr.Count >= 1 ? (double)tArr[0] : 0;
            double t1 = tArr.Count >= 2 ? (double)tArr[1] : t0;
            bool segKeep = seg.Value<bool?>("keep") ?? true;

            if (mode == "clean")
            {
                if (!segKeep) continue;
                var keptToks = wordsArr.OfType<JArray>()
                    .Where(w => w.Count >= 3 && (bool)w[2])
                    .Select(w => w[1].ToString())
                    .ToList();
                if (keptToks.Count == 0) continue;
                if (prevEnd.HasValue && (t0 - prevEnd.Value) >= 1.5)
                    sb.AppendLine($"  ... ({t0 - prevEnd.Value:0.0}s gap)");
                sb.AppendLine($"[S{sid,-3} {FmtMmss(t0)}] {string.Join(" ", keptToks)}");
                prevEnd = t1;
            }
            else
            {
                if (!segKeep)
                {
                    sb.AppendLine($"[S{sid,-3} {FmtMmss(t0)}] [DROPPED SEGMENT] ~~{allText}~~");
                }
                else
                {
                    var parts = wordsArr.OfType<JArray>()
                        .Where(w => w.Count >= 3)
                        .Select(w => (bool)w[2] ? w[1].ToString() : $"~~{w[1]}~~");
                    sb.AppendLine($"[S{sid,-3} {FmtMmss(t0)}] {string.Join(" ", parts)}");
                }
            }
        }

        return McpResult.Text(sb.ToString().TrimEnd());
    }

    // ------------------------------------------------------------------ apply

    private static async Task<McpResult> ApplyAsync(JObject a)
    {
        string? pathArg = Args.Str(a, "path");
        bool dryRun = a.Value<bool?>("dry_run") ?? false;

        string? editPath = ResolveEditPath(pathArg);
        if (editPath == null || !File.Exists(editPath))
            return McpResult.Error("No .edit.json file found. Call speech_edit with action=\"prepare\" first, or pass path.");

        JObject editObj = JObject.Parse(await File.ReadAllTextAsync(editPath));
        JObject? cacheObj = LoadPairedCache(editPath, editObj);
        if (cacheObj == null)
            return McpResult.Error("Paired .cache.json file not found next to editPath. Re-run action=\"prepare\".");

        JArray cacheWords = cacheObj["words"] as JArray ?? [];
        if (cacheWords.Count == 0)
            return McpResult.Error("Cached transcript has no words.");

        double sourceDuration = cacheObj.Value<double?>("duration") ?? 0;
        if (sourceDuration <= 0)
            sourceDuration = cacheWords[^1].Value<double>("end");

        string assetName = editObj.Value<string>("asset") ?? cacheObj.Value<string>("asset") ?? "";
        string sourcePath = cacheObj.Value<string>("sourcePath") ?? "";

        // Build word keep map from edit.json (default false if omitted)
        var wordKeep = new bool[cacheWords.Count];
        foreach (JObject seg in (editObj["segments"] as JArray ?? []).OfType<JObject>())
        {
            bool segKeep = seg.Value<bool?>("keep") ?? true;
            foreach (JArray wt in (seg["words"] as JArray ?? []).OfType<JArray>())
            {
                if (wt.Count < 3) continue;
                int wid = (int)wt[0];
                if (wid < 0 || wid >= cacheWords.Count)
                    return McpResult.Error($"Invalid word id {wid} in {Path.GetFileName(editPath)} (cache has {cacheWords.Count} words).");
                wordKeep[wid] = segKeep && (bool)wt[2];
            }
        }

        // Compute kept source spans with waveform silence-valley snapping + anti-bleed padding
        WavRmsEnvelope? env = WavRmsEnvelope.TryLoad(sourcePath);
        List<(double Start, double End)> keptSpans = ComputeKeptSourceSpans(editObj, cacheWords, wordKeep, sourceDuration, env);
        List<(double Start, double End)> droppedSourceSpans = InvertSpans(keptSpans, sourceDuration);

        if (droppedSourceSpans.Count == 0)
            return McpResult.Text("No cuts needed — all speech is already kept.");

        return await McpCreate.OnUiAsync(() =>
        {
            TlTimeline? tl = TimelineContext.Instance.ActiveTimeline;
            if (tl == null)
                return Task.FromResult(McpResult.Error("No project is open in the editor."));
            if (ExportJob.IsRunning)
                return Task.FromResult(McpResult.Error("An export is running: the project cannot be edited until it finishes."));

            double fps = tl.FrameRate.ToFps();
            if (fps <= 0) fps = 30.0;

            // Find all clips referencing this audio asset (prefer exact SourcePath match, fallback to name)
            List<TlClip> matchingClips = tl.Clips
                .Where(c => c.Type == ClipType.Audio
                    && !c.IsReversed
                    && Math.Abs(c.Speed - 1.0) < 0.001
                    && c.Asset is AudioAsset aa
                    && ((!string.IsNullOrEmpty(sourcePath) && string.Equals(aa.SourcePath, sourcePath, StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrEmpty(assetName) && string.Equals(aa.Name, assetName, StringComparison.OrdinalIgnoreCase))))
                .ToList();

            if (matchingClips.Count == 0)
                return Task.FromResult(McpResult.Error($"No Audio clips matching \"{assetName}\" found on the active timeline."));

            var rawFrames = new List<(int Start, int End)>();
            foreach (TlClip clip in matchingClips)
            {
                double cs0 = clip.SourceIn / fps;
                double cs1 = (clip.SourceIn + clip.Duration) / fps;
                double tl0 = clip.Start / fps;

                foreach (var (ds, de) in droppedSourceSpans)
                {
                    double ov0 = Math.Max(ds, cs0);
                    double ov1 = Math.Min(de, cs1);
                    if (ov1 - ov0 <= MinCutOverlapSec) continue;

                    double cutTl0 = tl0 + (ov0 - cs0);
                    double cutTl1 = tl0 + (ov1 - cs0);
                    int fs = Math.Max(clip.Start, (int)Math.Round(cutTl0 * fps));
                    int fe = Math.Min(clip.End, (int)Math.Round(cutTl1 * fps));
                    if (fe > fs)
                        rawFrames.Add((fs, fe));
                }
            }

            if (rawFrames.Count == 0)
                return Task.FromResult(McpResult.Text("No remaining cuts intersect the current timeline."));

            var ranges = new List<(int Start, int End)>();
            foreach (var (s, e) in rawFrames.OrderBy(r => r.Start))
            {
                if (ranges.Count > 0 && s <= ranges[^1].End)
                    ranges[^1] = (ranges[^1].Start, Math.Max(ranges[^1].End, e));
                else
                    ranges.Add((s, e));
            }

            if (tl.Tracks.Any(t => t.IsLocked && t.Clips.Any(c => c.End > ranges[0].Start)))
                return Task.FromResult(McpResult.Error("A locked track has content after the first cut. Unlock it, or the tracks would go out of sync."));

            double removedSec = ranges.Sum(r => r.End - r.Start) / fps;
            double oldDurSec = tl.Clips.Any() ? tl.Clips.Max(c => c.End) / fps : 0;
            double newDurSec = Math.Max(0, oldDurSec - removedSec);

            string summary = $"{ranges.Count} cuts, {removedSec:0.00}s removed from all tracks ({FmtMmss(oldDurSec)} -> {FmtMmss(newDurSec)}).";
            if (dryRun)
                return Task.FromResult(McpResult.Text("DRY RUN, nothing changed. " + summary));

            using var scope = ChangeTracker.Track(tl, "Speech Edit");

            foreach (int frame in ranges.SelectMany(r => new[] { r.Start, r.End }).Distinct().OrderByDescending(f => f))
            {
                List<SplitClip> splits = [.. tl.Clips.Where(c => c.Start < frame && c.End > frame).Select(c => new SplitClip(c, frame))];
                if (splits.Count > 0)
                    TimelineEditor.Clips.Split(splits);
            }

            List<TlClip> doomed = [.. tl.Clips.Where(c => ranges.Any(r => c.Start >= r.Start && c.End <= r.End))];
            if (doomed.Count > 0)
                TimelineEditor.Clips.Delete(doomed, false);

            foreach (var track in tl.Tracks)
            {
                if (track.IsLocked) continue;
                foreach (TlClip clip in track.Clips)
                    clip.Start -= ranges.Where(r => r.End <= clip.Start).Sum(r => r.End - r.Start);
                ClipOperations.UpdateTransitionsForTrack(track);
            }

            return Task.FromResult(McpResult.Text(summary + " One undo step: Speech Edit."));
        });
    }

    // ------------------------------------------------------------------ helpers

    private static string GetSpeechEditsDirectory()
    {
        string? projectPath = SaveService.Instance.CurrentPath;
        if (!string.IsNullOrEmpty(projectPath))
        {
            string? dir = Path.GetDirectoryName(projectPath);
            if (!string.IsNullOrEmpty(dir))
                return Path.Combine(dir, "speech_edits");
        }
        return Path.Combine(Path.GetTempPath(), "SparkyEdit", "speech_edits");
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(invalid.Contains(c) ? '_' : c);
        string cleaned = sb.ToString().Trim();
        return cleaned.Length > 0 ? cleaned : "audio";
    }

    private static AudioAsset? ResolveAudioAsset(TlTimeline tl, string? assetArg)
    {
        if (!string.IsNullOrWhiteSpace(assetArg))
        {
            string trimmed = assetArg.Trim();
            if (int.TryParse(trimmed, out int id))
                return AssetCore.Instance.FindById(id) as AudioAsset;
            return AssetLibrary.Assets.OfType<AudioAsset>()
                .FirstOrDefault(a => string.Equals(a.Name, trimmed, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Path.GetFileName(a.SourcePath), trimmed, StringComparison.OrdinalIgnoreCase));
        }

        // Default: AudioAsset with the most total duration on the active timeline
        return tl.Clips
            .Where(c => c.Type == ClipType.Audio && c.Asset is AudioAsset)
            .GroupBy(c => (AudioAsset)c.Asset!)
            .OrderByDescending(g => g.Sum(c => (long)c.Duration))
            .Select(g => g.Key)
            .FirstOrDefault()
            ?? AssetLibrary.Assets.OfType<AudioAsset>().FirstOrDefault();
    }

    private static string? ResolveEditPath(string? pathArg)
    {
        string dir = GetSpeechEditsDirectory();
        if (string.IsNullOrWhiteSpace(pathArg))
        {
            if (!Directory.Exists(dir)) return null;
            return Directory.GetFiles(dir, "*.edit.json").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        }
        if (Path.IsPathRooted(pathArg)) return pathArg;

        string? projectPath = SaveService.Instance.CurrentPath;
        if (!string.IsNullOrEmpty(projectPath))
        {
            string? projDir = Path.GetDirectoryName(projectPath);
            if (!string.IsNullOrEmpty(projDir))
            {
                string p1 = Path.Combine(projDir, pathArg);
                if (File.Exists(p1)) return p1;
            }
        }
        string p2 = Path.Combine(dir, pathArg);
        return File.Exists(p2) ? p2 : pathArg;
    }

    private static JObject? LoadPairedCache(string editPath, JObject editObj)
    {
        string? cacheRel = editObj.Value<string>("cache");
        if (string.IsNullOrEmpty(cacheRel)) return null;
        string cachePath = Path.IsPathRooted(cacheRel)
            ? cacheRel
            : Path.Combine(Path.GetDirectoryName(editPath) ?? "", cacheRel);
        if (!File.Exists(cachePath)) return null;
        return JObject.Parse(File.ReadAllText(cachePath));
    }

    private static string CleanWordText(string tok) =>
        tok.Trim().ToLowerInvariant().Trim('.', ',', '!', '?', ';', ':', '"', '\'');

    private static bool IsFillerOrStutter(string tok)
    {
        string t = tok.Trim();
        if (RemoveBrackets.Contains(t) || FillerWordRegex.IsMatch(t)) return true;
        if (t.EndsWith('-') && t.Length > 1) return true;
        return false;
    }

    private static string BuildEditJsonText(string assetName, string cacheFileName, JArray words)
    {
        var keep = new bool[words.Count];
        for (int i = 0; i < words.Count; i++)
            keep[i] = !IsFillerOrStutter(words[i].Value<string>("word") ?? "");
        // Do NOT auto-drop duplicate words: repeated words are often intentional emphasis
        // ("extremely, extremely", "super super"). Let the LLM decide in .edit.json.

        // Split into segments on pauses >= PauseSplitSec
        var segments = new List<(int Id, double Start, double End, bool Keep, List<(int Id, string Word, bool Keep)> Words)>();
        var segWords = new List<(int Id, string Word, bool Keep)>();
        double segStart = 0;
        double prevEnd = 0;

        for (int i = 0; i < words.Count; i++)
        {
            double ws = words[i].Value<double>("start");
            double we = Math.Max(words[i].Value<double>("end"), ws);
            string tok = (words[i].Value<string>("word") ?? "").Trim();

            if (segWords.Count > 0 && (ws - prevEnd) >= PauseSplitSec)
            {
                segments.Add((segments.Count, segStart, prevEnd, segWords.Any(w => w.Keep), segWords));
                segWords = [];
            }
            if (segWords.Count == 0) segStart = ws;
            segWords.Add((i, tok, keep[i]));
            prevEnd = we;
        }
        if (segWords.Count > 0)
            segments.Add((segments.Count, segStart, prevEnd, segWords.Any(w => w.Keep), segWords));

        var sb = new StringBuilder();
        sb.AppendLine("{");
        sb.AppendLine($"  \"asset\": {JsonConvert.ToString(assetName)},");
        sb.AppendLine($"  \"cache\": {JsonConvert.ToString(cacheFileName)},");
        sb.AppendLine("  \"settings\": {");
        sb.AppendLine("    \"max_pause\": 0.75,");
        sb.AppendLine("    \"keep_pause\": 0.28,");
        sb.AppendLine("    \"pad_ms\": [40, 50],");
        sb.AppendLine("    \"snap_to_silence\": true");
        sb.AppendLine("  },");
        sb.AppendLine("  \"segments\": [");
        for (int si = 0; si < segments.Count; si++)
        {
            var seg = segments[si];
            sb.AppendLine("    {");
            sb.AppendLine($"      \"id\": {seg.Id},");
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "      \"t\": [{0:0.00}, {1:0.00}],", seg.Start, seg.End));
            sb.AppendLine($"      \"keep\": {(seg.Keep ? "true" : "false")},");
            sb.AppendLine("      \"words\": [");
            for (int wi = 0; wi < seg.Words.Count; wi++)
            {
                var w = seg.Words[wi];
                string comma = wi < seg.Words.Count - 1 ? "," : "";
                sb.AppendLine($"        [{w.Id}, {JsonConvert.ToString(w.Word)}, {(w.Keep ? "true" : "false")}]{comma}");
            }
            sb.AppendLine("      ]");
            sb.AppendLine(si < segments.Count - 1 ? "    }," : "    }");
        }
        sb.AppendLine("  ]");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static (int KeptSegs, int TotalSegs, int KeptWords, int TotalWords) CountEditStats(JObject editObj)
    {
        var segs = (editObj["segments"] as JArray ?? []).OfType<JObject>().ToList();
        int keptSegs = 0, totalWords = 0, keptWords = 0;
        foreach (JObject seg in segs)
        {
            bool segKeep = seg.Value<bool?>("keep") ?? true;
            if (segKeep) keptSegs++;
            foreach (JArray w in (seg["words"] as JArray ?? []).OfType<JArray>())
            {
                if (w.Count < 3) continue;
                totalWords++;
                if (segKeep && (bool)w[2]) keptWords++;
            }
        }
        return (keptSegs, segs.Count, keptWords, totalWords);
    }

    private static List<(double Start, double End)> ComputeKeptSourceSpans(
        JObject editObj, JArray cacheWords, bool[] wordKeep, double sourceDuration, WavRmsEnvelope? env = null)
    {
        JObject? settings = editObj["settings"] as JObject;
        double maxPause = settings?.Value<double?>("max_pause") ?? 0.75;
        double keepPause = settings?.Value<double?>("keep_pause") ?? 0.28;
        bool snapToSilence = settings?.Value<bool?>("snap_to_silence") ?? true;
        JArray? padArr = settings?["pad_ms"] as JArray;
        double padBefore = (padArr != null && padArr.Count >= 1 ? (double)padArr[0] : 40.0) / 1000.0;
        double padAfter = (padArr != null && padArr.Count >= 2 ? (double)padArr[1] : 50.0) / 1000.0;

        // 1. Group contiguous kept words into speech runs (merge if no dropped word between and gap <= maxPause)
        var runs = new List<(int FirstIdx, int LastIdx, double RawStart, double RawEnd)>();
        int rFirst = -1, rLast = -1;
        double rStart = 0, rEnd = 0;

        for (int i = 0; i < cacheWords.Count; i++)
        {
            if (!wordKeep[i]) continue;
            double ws = cacheWords[i].Value<double>("start");
            double we = Math.Max(cacheWords[i].Value<double>("end"), ws + MinWordSpanSec);

            if (rFirst < 0)
            {
                rFirst = rLast = i;
                rStart = ws;
                rEnd = we;
                continue;
            }

            bool hasDroppedBetween = false;
            for (int m = rLast + 1; m < i; m++)
            {
                if (!wordKeep[m]) { hasDroppedBetween = true; break; }
            }

            if (!hasDroppedBetween && (ws - rEnd) <= maxPause)
            {
                rLast = i;
                rEnd = Math.Max(rEnd, we);
            }
            else
            {
                runs.Add((rFirst, rLast, rStart, rEnd));
                rFirst = rLast = i;
                rStart = ws;
                rEnd = we;
            }
        }
        if (rFirst >= 0)
            runs.Add((rFirst, rLast, rStart, rEnd));

        if (runs.Count == 0) return [];

        // 2. Snap each run's start/end into real silence (or deepest RMS valley) bounded by neighbors
        bool useSnap = snapToSilence && env != null;
        double extraMargin = Math.Max(0, (keepPause - (padBefore + padAfter)) * 0.5);
        var snapped = new List<(double Start, double End)>(runs.Count);

        for (int r = 0; r < runs.Count; r++)
        {
            var run = runs[r];
            bool droppedBefore = run.FirstIdx > 0 && !wordKeep[run.FirstIdx - 1];
            bool droppedAfter = run.LastIdx + 1 < cacheWords.Count && !wordKeep[run.LastIdx + 1];

            double safeLeft = 0;
            if (droppedBefore)
            {
                double pStart = cacheWords[run.FirstIdx - 1].Value<double>("start");
                double pEnd = Math.Max(cacheWords[run.FirstIdx - 1].Value<double>("end"), pStart + MinWordSpanSec);
                safeLeft = Math.Max(0, Math.Max(pEnd - 0.02, (pStart + pEnd) * 0.5));
            }
            else if (r > 0)
            {
                safeLeft = runs[r - 1].RawEnd;
            }

            double safeRight = sourceDuration;
            if (droppedAfter)
            {
                double nStart = cacheWords[run.LastIdx + 1].Value<double>("start");
                double nEnd = Math.Max(cacheWords[run.LastIdx + 1].Value<double>("end"), nStart + MinWordSpanSec);
                safeRight = Math.Min(sourceDuration, Math.Min(nStart + 0.02, (nStart + nEnd) * 0.5));
            }
            else if (r + 1 < runs.Count)
            {
                safeRight = runs[r + 1].RawStart;
            }

            double s, e;
            if (useSnap)
            {
                s = env!.SnapStart(run.RawStart, safeLeft);
                e = env.SnapEnd(run.RawEnd, safeRight);
                if (!droppedBefore && extraMargin > 0)
                    s = Math.Max(safeLeft, Math.Min(s, run.RawStart - extraMargin));
                if (!droppedAfter && extraMargin > 0)
                    e = Math.Min(safeRight, Math.Max(e, run.RawEnd + extraMargin));
            }
            else
            {
                s = Math.Max(safeLeft, run.RawStart - padBefore - (droppedBefore ? 0 : extraMargin));
                e = Math.Min(safeRight, run.RawEnd + padAfter + (droppedAfter ? 0 : extraMargin));
            }

            if (e <= s)
            {
                s = Math.Max(0, run.RawStart);
                e = Math.Min(sourceDuration, Math.Max(run.RawStart + 0.02, run.RawEnd));
            }
            snapped.Add((s, e));
        }

        // 3. Coalesce touching spans and eliminate awkward micro-cuts (gap < 0.14s)
        const double MinCutGapSec = 0.14;
        var finalSpans = new List<(double Start, double End)>();
        foreach (var (s, e) in snapped.OrderBy(x => x.Start))
        {
            if (e <= s) continue;
            if (finalSpans.Count > 0 && s <= finalSpans[^1].End + MinCutGapSec)
                finalSpans[^1] = (finalSpans[^1].Start, Math.Max(finalSpans[^1].End, e));
            else
                finalSpans.Add((s, e));
        }
        return finalSpans;
    }

    private sealed class WavRmsEnvelope
    {
        private const double HopSec = 0.010;
        private const double WinSec = 0.020;

        private readonly float[] _rms;
        private readonly double _silenceThreshold;

        private WavRmsEnvelope(float[] rms, double silenceThreshold)
        {
            _rms = rms;
            _silenceThreshold = silenceThreshold;
        }

        public double SnapEnd(double t, double maxRight)
        {
            double limit = Math.Min(t + 1.0, maxRight);
            if (limit <= t) return Math.Max(0, maxRight);

            int i0 = Math.Clamp((int)Math.Round(t / HopSec), 0, _rms.Length - 1);
            int i1 = Math.Clamp((int)Math.Round(limit / HopSec), i0, _rms.Length - 1);

            for (int i = i0; i <= i1 - 2; i++)
            {
                if (_rms[i] <= _silenceThreshold && _rms[i + 1] <= _silenceThreshold && _rms[i + 2] <= _silenceThreshold)
                    return Math.Min(maxRight, i * HopSec + 0.04);
            }

            // No sustained silence found: snap to the deepest RMS valley in range
            int minIdx = i0;
            float minVal = _rms[i0];
            for (int i = i0 + 1; i <= i1; i++)
            {
                if (_rms[i] < minVal) { minVal = _rms[i]; minIdx = i; }
            }
            return Math.Min(maxRight, minIdx * HopSec);
        }

        public double SnapStart(double t, double minLeft)
        {
            double limit = Math.Max(t - 0.35, minLeft);
            if (limit >= t) return Math.Max(0, minLeft);

            int i1 = Math.Clamp((int)Math.Round(t / HopSec), 0, _rms.Length - 1);
            int i0 = Math.Clamp((int)Math.Round(limit / HopSec), 0, i1);

            for (int i = i1; i >= i0 + 2; i--)
            {
                if (_rms[i] <= _silenceThreshold && _rms[i - 1] <= _silenceThreshold && _rms[i - 2] <= _silenceThreshold)
                    return Math.Max(minLeft, i * HopSec - 0.04);
            }

            int minIdx = i1;
            float minVal = _rms[i1];
            for (int i = i1 - 1; i >= i0; i--)
            {
                if (_rms[i] < minVal) { minVal = _rms[i]; minIdx = i; }
            }
            return Math.Max(minLeft, minIdx * HopSec);
        }

        public static WavRmsEnvelope? TryLoad(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || !path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
                return null;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var br = new BinaryReader(fs);
                if (fs.Length < 44) return null;
                if (new string(br.ReadChars(4)) != "RIFF") return null;
                br.ReadUInt32(); // file size
                if (new string(br.ReadChars(4)) != "WAVE") return null;

                ushort audioFormat = 0, channels = 0, bitsPerSample = 0;
                uint sampleRate = 0;
                long dataOffset = -1, dataSize = 0;

                while (fs.Position + 8 <= fs.Length)
                {
                    string chunkId = new(br.ReadChars(4));
                    uint chunkSize = br.ReadUInt32();
                    long nextPos = fs.Position + chunkSize + (chunkSize & 1);
                    if (chunkId == "fmt " && chunkSize >= 16)
                    {
                        audioFormat = br.ReadUInt16();
                        channels = br.ReadUInt16();
                        sampleRate = br.ReadUInt32();
                        br.ReadUInt32(); // byteRate
                        br.ReadUInt16(); // blockAlign
                        bitsPerSample = br.ReadUInt16();
                    }
                    else if (chunkId == "data")
                    {
                        dataOffset = fs.Position;
                        dataSize = Math.Min(chunkSize, fs.Length - fs.Position);
                    }
                    if (nextPos > fs.Length || nextPos <= fs.Position) break;
                    fs.Position = nextPos;
                }

                if (dataOffset < 0 || channels == 0 || sampleRate == 0) return null;
                bool isPcm = audioFormat == 1 && (bitsPerSample == 16 || bitsPerSample == 24 || bitsPerSample == 32);
                bool isFloat = audioFormat == 3 && bitsPerSample == 32;
                if (!isPcm && !isFloat) return null;

                int bytesPerSample = bitsPerSample / 8;
                int frameBytes = bytesPerSample * channels;
                int totalFrames = (int)(dataSize / frameBytes);
                int hopFrames = Math.Max(1, (int)Math.Round(sampleRate * HopSec));
                int winFrames = Math.Max(hopFrames, (int)Math.Round(sampleRate * WinSec));
                int hopCount = Math.Max(1, (totalFrames + hopFrames - 1) / hopFrames);

                // Accumulate sum-of-squares per hop bucket, then combine adjacent buckets for 20ms window
                var hopSq = new double[hopCount];
                var hopN = new int[hopCount];
                fs.Position = dataOffset;

                const int ChunkFrames = 65536;
                byte[] buf = new byte[ChunkFrames * frameBytes];
                int frameIdx = 0;

                while (frameIdx < totalFrames)
                {
                    int toRead = Math.Min(ChunkFrames, totalFrames - frameIdx);
                    int bytesRead = fs.Read(buf, 0, toRead * frameBytes);
                    int framesRead = bytesRead / frameBytes;
                    if (framesRead == 0) break;

                    for (int f = 0; f < framesRead; f++)
                    {
                        int baseOff = f * frameBytes;
                        double mono = 0;
                        for (int c = 0; c < channels; c++)
                        {
                            int o = baseOff + c * bytesPerSample;
                            double s;
                            if (isFloat)
                                s = BitConverter.ToSingle(buf, o);
                            else if (bitsPerSample == 16)
                                s = BitConverter.ToInt16(buf, o) / 32768.0;
                            else if (bitsPerSample == 24)
                            {
                                int v = buf[o] | (buf[o + 1] << 8) | (buf[o + 2] << 16);
                                if (v >= 0x800000) v -= 0x1000000;
                                s = v / 8388608.0;
                            }
                            else
                                s = BitConverter.ToInt32(buf, o) / 2147483648.0;
                            mono += s;
                        }
                        mono /= channels;
                        int h = (frameIdx + f) / hopFrames;
                        if (h < hopCount)
                        {
                            hopSq[h] += mono * mono;
                            hopN[h]++;
                        }
                    }
                    frameIdx += framesRead;
                }

                var rms = new float[hopCount];
                for (int h = 0; h < hopCount; h++)
                {
                    double sq = hopSq[h];
                    int cnt = hopN[h];
                    if (h + 1 < hopCount && winFrames > hopFrames)
                    {
                        sq += hopSq[h + 1];
                        cnt += hopN[h + 1];
                    }
                    rms[h] = cnt > 0 ? (float)Math.Sqrt(sq / cnt) : 0f;
                }

                float[] sorted = (float[])rms.Clone();
                Array.Sort(sorted);
                float p10 = sorted[(int)(sorted.Length * 0.10)];
                float p90 = sorted[(int)(sorted.Length * 0.90)];
                double threshold = Math.Clamp(Math.Max(p10 * 3.0, p90 * 0.08), 0.003, 0.025);
                return new WavRmsEnvelope(rms, threshold);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    private static List<(double Start, double End)> InvertSpans(List<(double Start, double End)> kept, double duration)
    {
        var dropped = new List<(double Start, double End)>();
        double cursor = 0;
        foreach (var (s, e) in kept)
        {
            if (s > cursor + 0.001)
                dropped.Add((cursor, s));
            cursor = Math.Max(cursor, e);
        }
        if (duration > cursor + 0.001)
            dropped.Add((cursor, duration));
        return dropped;
    }

    private static double EstimateKeptDuration(JObject editObj, JObject cacheObj)
    {
        JArray cacheWords = cacheObj["words"] as JArray ?? [];
        if (cacheWords.Count == 0) return 0;
        double sourceDuration = cacheObj.Value<double?>("duration") ?? cacheWords[^1].Value<double>("end");
        var wordKeep = new bool[cacheWords.Count];
        foreach (JObject seg in (editObj["segments"] as JArray ?? []).OfType<JObject>())
        {
            bool segKeep = seg.Value<bool?>("keep") ?? true;
            foreach (JArray wt in (seg["words"] as JArray ?? []).OfType<JArray>())
            {
                if (wt.Count < 3) continue;
                int wid = (int)wt[0];
                if (wid >= 0 && wid < cacheWords.Count)
                    wordKeep[wid] = segKeep && (bool)wt[2];
            }
        }
        return ComputeKeptSourceSpans(editObj, cacheWords, wordKeep, sourceDuration, WavRmsEnvelope.TryLoad(cacheObj.Value<string>("sourcePath") ?? "")).Sum(x => x.End - x.Start);
    }

    private static (int? Lo, int? Hi) ParseSlice(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return (null, null);
        string[] parts = spec.Split(':', 2);
        if (parts.Length == 1)
        {
            if (int.TryParse(parts[0].Trim(), out int single))
                return (single, single + 1);
            return (null, null);
        }
        int? lo = int.TryParse(parts[0].Trim(), out int l) ? l : null;
        int? hi = int.TryParse(parts[1].Trim(), out int h) ? h : null;
        return (lo, hi);
    }

    private static string FmtMmss(double sec)
    {
        sec = Math.Max(0, sec);
        int m = (int)(sec / 60.0);
        double s = sec - m * 60.0;
        return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00.0}", m, s);
    }
}
