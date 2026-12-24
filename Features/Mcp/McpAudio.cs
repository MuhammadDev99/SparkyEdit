namespace SparkyEdit.Mcp;

using Newtonsoft.Json.Linq;
using SparkyEdit.AssetPanel;
using SparkyEdit.EffectsPanel;
using SparkyEdit.Features;
using SparkyEdit.PlaybackPipeline.AudioOutput;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Features;
using SparkyEdit.TranscribePanel;
using SparkyEdit.TtsPanel;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AssetCore = global::SparkyEdit.AssetPanel.Core;
using AssetPlacement = global::SparkyEdit.TimelinePanel.Features.AssetPlacement;
using CoreLimits = global::SparkyEdit.TimelinePanel.Core.Limits;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;
using TlTimeline = global::SparkyEdit.TimelinePanel.Core.Timeline;

/// <summary>
/// Audio AI tools for SparkyEdit's MCP server: exposes IndexTTS-2.5 speech generation
/// (<c>list_tts_voices</c>, <c>generate_speech</c>) and Qwen3-ASR + ForcedAligner + MossFormer2
/// transcription into standard <c>TextAsset</c> clips (<c>transcribe_audio</c>).
/// </summary>
internal static class McpAudio
{
    private sealed record CaptionSegment(int Speaker, double StartSec, double EndSec, string Text);

    private static readonly string[] EmotionSliders =
    [
        "Happy", "Angry", "Sad", "Afraid", "Disgusted", "Melancholic", "Surprised", "Calm",
    ];

    private static readonly (string Name, double[] Vec)[] EmotionPresets =
    [
        ("Calm Narrator", [0, 0, 0, 0, 0, 0, 0, 1.0]),
        ("Angry Villain", [0, 0.9, 0, 0, 0, 0, 0.4, 0]),
        ("Sad / Crying", [0, 0, 0.9, 0.2, 0, 0.5, 0, 0]),
        ("Panicked / Terrified", [0, 0, 0.1, 1.0, 0, 0, 0.6, 0]),
        ("Manic Joy", [1.0, 0.3, 0, 0, 0, 0, 0.5, 0]),
        ("Disgusted / Sarcastic", [0, 0.2, 0, 0, 1.0, 0, 0, 0]),
        ("Surprised", [0.2, 0, 0, 0.2, 0, 0, 1.0, 0]),
    ];

    public static string AudioFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SparkyEdit", "MCP Audio");

    public static void Register(McpTools tools)
    {
        tools.AddExternal(
            "list_tts_voices",
            "Lists available IndexTTS-2.5 speaker voice reference WAVs, emotion reference WAVs, built-in emotion presets, and the 8 emotion slider dimensions.",
            """{ "type": "object", "properties": {} }""",
            (_, _) => ListVoicesAsync());

        tools.AddExternal(
            "generate_speech",
            "Generates expressive speech audio using IndexTTS-2.5 on GPU, saves the WAV file into the project's TTS folder (or Documents\\SparkyEdit\\MCP Audio), " +
            "imports it into the Assets panel as an AudioAsset, and optionally places it on the timeline (pass place: { track, start } or place: true for playhead). " +
            "Call list_tts_voices to see available voice prompts and emotion presets.",
            """
            {
              "type": "object",
              "properties": {
                "text": { "type": "string", "description": "Dialogue or narration text to synthesize." },
                "name": { "type": "string", "description": "Optional asset/file name for the generated audio clip." },
                "voice": { "type": "string", "description": "Speaker reference WAV name (e.g. \"voice_01.wav\"), project audio asset name, or full WAV path. Defaults to the first built-in voice." },
                "lang": { "type": "string", "enum": ["EN", "ZH"], "description": "Spoken language (default \"EN\")." },
                "duration_factor": { "type": "number", "description": "Speed/duration multiplier 0.55 to 1.80 (default 1.0)." },
                "emo_mode": { "type": "string", "enum": ["voice", "sliders", "text", "audio"], "description": "Emotion control mode. Auto-selected if emo_text / emo_preset / emo_vector / emo_audio is provided." },
                "emo_preset": { "type": "string", "description": "Emotion preset name: Calm Narrator, Angry Villain, Sad / Crying, Panicked / Terrified, Manic Joy, Disgusted / Sarcastic, or Surprised." },
                "emo_vector": { "type": "array", "items": { "type": "number" }, "description": "8 emotion weights [Happy, Angry, Sad, Afraid, Disgusted, Melancholic, Surprised, Calm] from 0.0 to 1.0." },
                "emo_text": { "type": "string", "description": "Natural-language emotion prompt when emo_mode is \"text\"." },
                "emo_audio": { "type": "string", "description": "Emotion reference WAV name or path when emo_mode is \"audio\"." },
                "emo_alpha": { "type": "number", "description": "Emotion intensity weight 0.0 to 1.0 (default 0.7)." },
                "place": {
                  "description": "Optional: true to place at playhead, or { \"track\": 0, \"start\": 0.0 } to place on the timeline in one undo step.",
                  "oneOf": [
                    { "type": "boolean" },
                    {
                      "type": "object",
                      "properties": {
                        "track": { "type": "integer", "description": "0-based track index (default 0)." },
                        "start": { "type": "number", "description": "Start time in seconds (default: playhead)." }
                      }
                    }
                  ]
                }
              },
              "required": ["text"]
            }
            """,
            (a, ct) => GenerateSpeechAsync(tools, a, ct));

        tools.AddExternal(
            "transcribe_audio",
            "Transcribes audio from a timeline clip, timeline range, or audio file using Qwen3-ASR-1.7B + Qwen3-ForcedAligner-0.6B with word-level timestamps " +
            "and optional MossFormer2 2-speaker overlap separation. When create_text_clips is true, also creates standard TextAsset + ClipType.Text clips on the timeline in a single undo step.",
            """
            {
              "type": "object",
              "properties": {
                "source": { "type": "string", "enum": ["timeline", "in_out", "clip", "file"], "description": "Where to read audio from (default \"timeline\", or auto-inferred from clip_id / file_path)." },
                "clip_id": { "type": "integer", "description": "Timeline clip ID when source is \"clip\" (omit to use the selected clip)." },
                "file_path": { "type": "string", "description": "Full path to an audio file when source is \"file\"." },
                "start": { "type": "number", "description": "Optional start time in seconds on the timeline (or offset in file)." },
                "end": { "type": "number", "description": "Optional end time in seconds on the timeline (or end offset in file)." },
                "language": { "type": "string", "enum": ["auto", "English", "Chinese", "Japanese", "Spanish", "French", "German", "Korean", "Russian"], "description": "Audio language (default \"auto\")." },
                "separate_speakers": { "type": "boolean", "description": "Enable MossFormer2 2-speaker overlap separation (default false)." },
                "grouping": { "type": "string", "enum": ["phrase", "word", "sentence", "full"], "description": "Caption segment grouping (default \"phrase\")." },
                "engine": { "type": "string", "enum": ["qwen", "crisper"], "description": "qwen (default) for captions. crisper keeps ums, stutters and false starts, for editing with cut_ranges (optional install, non-commercial weights)." },
                "format": { "type": "string", "enum": ["json", "words"], "description": "\"words\": compact lines of start, end, word, plus [gap] lines for pauses, for editing with cut_ranges." },
                "create_text_clips": { "type": "boolean", "description": "If true, creates standard TextAsset + ClipType.Text caption clips on the timeline in one undo step (default false)." },
                "font_size": { "type": "number", "description": "Font size in pixels when create_text_clips is true (default 68)." },
                "pos_y": { "type": "number", "description": "Vertical position percentage (-45 to 45) when create_text_clips is true (default 32)." }
              }
            }
            """,
            (a, ct) => TranscribeAudioAsync(a, ct));

        tools.AddExternal(
            "cut_ranges",
            "Removes time ranges (ums, false starts, repeated takes) from ALL tracks and closes the holes, keeping every track in sync. One undo step. " +
            "Workflow: transcribe_audio with format=\"words\", pick what to drop, call with dry_run=true, check, then call for real. Pass every range in one call.",
            """
            {
              "type": "object",
              "properties": {
                "ranges": { "type": "array", "items": { "type": "array", "items": { "type": "number" } }, "description": "[[start, end], ...] in timeline seconds." },
                "dry_run": { "type": "boolean" }
              },
              "required": ["ranges"]
            }
            """,
            (a, ct) => McpCutRanges.RunAsync(a));

        tools.AddExternal(
            "speech_edit",
            "Source-cached boolean-toggle speech editing (no re-transcription on edits). " +
            "action='prepare' transcribes the unedited source asset once, caches word timestamps, and creates <asset>.edit.json with fillers/stutters/repeats pre-marked false. " +
            "action='preview' renders clean/diff/summary text to check coherence. " +
            "action='apply' maps kept/dropped source spans onto the current timeline via SourceIn and cuts all tracks in sync (one undo step).",
            """
            {
              "type": "object",
              "properties": {
                "action": { "type": "string", "enum": ["prepare", "preview", "apply"] },
                "asset": { "type": "string", "description": "For prepare: AudioAsset name or ID (default: longest audio asset on timeline)." },
                "engine": { "type": "string", "enum": ["crisper", "qwen"], "description": "For prepare: crisper (default) keeps ums/stutters." },
                "language": { "type": "string", "description": "For prepare: audio language (default 'auto')." },
                "force": { "type": "boolean", "description": "For prepare: ignore cache and regenerate both files." },
                "path": { "type": "string", "description": "For preview/apply: path to .edit.json (default: latest in <projectDir>/speech_edits/)." },
                "mode": { "type": "string", "enum": ["clean", "diff", "summary"], "description": "For preview (default 'clean')." },
                "segments": { "type": "string", "description": "For preview: optional segment id range like '0:30'." },
                "search": { "type": "string", "description": "For preview: optional case-insensitive filter." },
                "dry_run": { "type": "boolean", "description": "For apply: report cuts without modifying the timeline." }
              },
              "required": ["action"]
            }
            """,
            (a, ct) => McpSpeechEdit.RunAsync(a, ct));

        tools.AddExternal(
            "design_voice",
            "Designs a brand-new, unique speaker voice WAV from a natural-language description using Qwen3-TTS-12Hz-1.7B-VoiceDesign on GPU, " +
            "saves it into the project's TTS folder, and imports it into Assets so generate_speech (IndexTTS-2.5) can clone it via the voice parameter.",
            """
            {
              "type": "object",
              "properties": {
                "instruct": { "type": "string", "description": "Natural-language description of the voice persona (gender, age, pitch, texture, accent, emotion, pacing)." },
                "text": { "type": "string", "description": "Sample sentence (~5-10 seconds) for the designed voice to speak. Defaults to a clean studio reference line." },
                "name": { "type": "string", "description": "Optional asset/file name (default \"designed_voice\")." },
                "language": { "type": "string", "description": "Spoken language (default \"English\")." },
                "seed": { "type": "integer", "description": "Optional random seed (-1 for random)." }
              },
              "required": ["instruct"]
            }
            """,
            (a, ct) => DesignVoiceAsync(a, ct));
    }

    // ------------------------------------------------------------------ list_tts_voices

    private static Task<McpResult> ListVoicesAsync() => McpCreate.OnUiAsync(() =>
    {
        List<TtsVoiceOption> voices = IndexTtsClient.ListVoicePrompts();
        List<TtsVoiceOption> emos = IndexTtsClient.ListEmotionPrompts();

        var root = new JObject
        {
            ["voices"] = new JArray(voices.Select(v => new JObject
            {
                ["label"] = v.Label,
                ["name"] = Path.GetFileName(v.FilePath),
                ["path"] = v.FilePath,
            })),
            ["emotionReferences"] = new JArray(emos.Select(v => new JObject
            {
                ["label"] = v.Label,
                ["name"] = Path.GetFileName(v.FilePath),
                ["path"] = v.FilePath,
            })),
            ["emotionPresets"] = new JArray(EmotionPresets.Select(p => p.Name)),
            ["emotionSliders"] = new JArray(EmotionSliders),
        };

        return Task.FromResult(McpResult.Text(root.ToString(Newtonsoft.Json.Formatting.Indented)));
    });

    // ------------------------------------------------------------------ generate_speech

    private static async Task<McpResult> GenerateSpeechAsync(McpTools tools, JObject a, CancellationToken ct)
    {
        string text = (Args.Str(a, "text") ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(text))
            return McpResult.Error("text is required and cannot be empty.");

        string? voiceQuery = Args.Str(a, "voice");
        string? emoAudioQuery = Args.Str(a, "emo_audio");
        JToken? placeToken = a["place"];
        bool wantsPlace = placeToken != null && placeToken.Type != JTokenType.Null &&
            !(placeToken.Type == JTokenType.Boolean && !(bool)placeToken);

        (bool canRun, string? preErr, string? voicePath, string? emoAudioPath, string destFolder) =
            await McpCreate.OnUiAsync(() =>
            {
                if (TimelineContext.Instance.ActiveTimeline == null)
                    return Task.FromResult<(bool, string?, string?, string?, string)>((false, "No project is open in the editor.", null, null, string.Empty));
                if (wantsPlace && ExportJob.IsRunning)
                    return Task.FromResult<(bool, string?, string?, string?, string)>((false, "An export is running: the project cannot be edited until it finishes.", null, null, string.Empty));

                List<TtsVoiceOption> voices = IndexTtsClient.ListVoicePrompts();
                string? resolvedVoice = ResolveWavOption(voiceQuery, voices, defaultFirst: true);
                if (resolvedVoice == null)
                {
                    string available = voices.Count == 0
                        ? "(none found)"
                        : string.Join(", ", voices.Take(12).Select(v => Path.GetFileName(v.FilePath)));
                    return Task.FromResult<(bool, string?, string?, string?, string)>(
                        (false, $"Voice '{voiceQuery}' could not be found. Available voices: {available}", null, null, string.Empty));
                }

                string? resolvedEmo = null;
                if (!string.IsNullOrWhiteSpace(emoAudioQuery))
                {
                    List<TtsVoiceOption> emos = IndexTtsClient.ListEmotionPrompts();
                    resolvedEmo = ResolveWavOption(emoAudioQuery, emos, defaultFirst: false);
                    if (resolvedEmo == null)
                    {
                        return Task.FromResult<(bool, string?, string?, string?, string)>(
                            (false, $"Emotion reference WAV '{emoAudioQuery}' could not be found. Call list_tts_voices to inspect options.", null, null, string.Empty));
                    }
                }

                string? projectPath = SaveService.Instance.CurrentPath;
                string? projectDir = string.IsNullOrEmpty(projectPath) ? null : Path.GetDirectoryName(projectPath);
                string outDir = !string.IsNullOrEmpty(projectDir) ? Path.Combine(projectDir, "TTS") : AudioFolder;
                return Task.FromResult<(bool, string?, string?, string?, string)>((true, null, resolvedVoice, resolvedEmo, outDir));
            });

        if (!canRun)
            return McpResult.Error(preErr!);

        string rawLang = (Args.Str(a, "lang") ?? "EN").Trim().ToUpperInvariant();
        string lang = rawLang == "ZH" ? "ZH" : "EN";
        double durationFactor = Math.Clamp(Args.Num(a, "duration_factor") ?? 1.0, 0.55, 1.80);
        double emoAlpha = Math.Clamp(Args.Num(a, "emo_alpha") ?? 0.7, 0.0, 1.0);

        string? emoPreset = Args.Str(a, "emo_preset");
        string? emoText = Args.Str(a, "emo_text");
        double[]? emoVector = ParseEmotionVector(a["emo_vector"], emoPreset, out string? vecErr);
        if (vecErr != null)
            return McpResult.Error(vecErr);

        string? explicitMode = Args.Str(a, "emo_mode")?.Trim().ToLowerInvariant();
        string emoMode = explicitMode switch
        {
            "voice" or "sliders" or "text" or "audio" => explicitMode,
            null or "" => !string.IsNullOrWhiteSpace(emoText) ? "text"
                : emoVector != null ? "sliders"
                : emoAudioPath != null ? "audio"
                : "voice",
            _ => string.Empty,
        };
        if (emoMode.Length == 0)
            return McpResult.Error($"Invalid emo_mode '{explicitMode}'. Use voice, sliders, text, or audio.");

        if (emoMode == "text" && string.IsNullOrWhiteSpace(emoText))
            return McpResult.Error("emo_text is required when emo_mode is \"text\".");
        if (emoMode == "audio" && string.IsNullOrEmpty(emoAudioPath))
            return McpResult.Error("emo_audio is required when emo_mode is \"audio\".");
        if (emoMode == "sliders" && emoVector == null)
            return McpResult.Error("Provide emo_preset or an 8-element emo_vector array when emo_mode is \"sliders\".");

        string clipName = (Args.Str(a, "name") ?? string.Empty).Trim();
        if (clipName.Length == 0)
            clipName = SuggestClipName(text);

        string tempWav = Path.Combine(AiPanelUi.WorkTempFolder(), $"mcp_tts_{Guid.NewGuid():N}.wav");
        try
        {
            var req = new TtsRequest
            {
                Text = text,
                VoicePath = voicePath!,
                OutputPath = tempWav,
                Lang = lang,
                DurationFactor = durationFactor,
                EmoMode = emoMode,
                EmoVector = emoMode == "sliders" ? emoVector : null,
                EmoText = emoMode == "text" ? emoText!.Trim() : null,
                EmoAudioPath = emoMode == "audio" ? emoAudioPath : null,
                EmoAlpha = emoAlpha,
            };

            TtsResponse resp = await IndexTtsClient.SynthesizeAsync(req, ct);
            if (!resp.Ok || !File.Exists(tempWav))
                return McpResult.Error(resp.Error ?? "IndexTTS synthesis failed.");

            (AudioAsset? asset, string destWav, string? importErr) = await McpCreate.OnUiAsync(async () =>
            {
                if (TimelineContext.Instance.ActiveTimeline == null)
                    return ((AudioAsset?)null, string.Empty, "Project was closed before the generated speech could be imported.");

                Directory.CreateDirectory(destFolder);
                string finalPath = AiPanelUi.UniqueWavPath(destFolder, clipName);
                File.Copy(tempWav, finalPath, overwrite: false);

                AssetsResult loaded = await AssetCore.Instance.LoadMediaAsync([finalPath]);
                AudioAsset? made = loaded.Audios.FirstOrDefault();
                return made == null
                    ? ((AudioAsset?)null, finalPath, "Speech WAV was saved, but AssetCore could not import it.")
                    : (made, finalPath, null);
            });

            if (asset == null)
                return McpResult.Error(importErr!);

            var resultJson = new JObject
            {
                ["assetId"] = asset.Id,
                ["assetName"] = asset.Name,
                ["path"] = destWav,
                ["durationSeconds"] = Math.Round(resp.DurationSec, 3),
                ["sampleRate"] = resp.SampleRate,
                ["channels"] = resp.Channels,
                ["emoMode"] = emoMode,
            };

            if (wantsPlace)
            {
                string placeSummary = await PlaceGeneratedAudioAsync(tools, asset, placeToken!, ct);
                resultJson["placed"] = true;
                resultJson["placementNote"] = placeSummary;
            }
            else
            {
                resultJson["placed"] = false;
            }

            return McpResult.Text(resultJson.ToString(Newtonsoft.Json.Formatting.Indented));
        }
        finally
        {
            if (File.Exists(tempWav))
            {
                try { File.Delete(tempWav); } catch { }
            }
        }
    }

    // ------------------------------------------------------------------ design_voice

    private static async Task<McpResult> DesignVoiceAsync(JObject a, CancellationToken ct)
    {
        string instruct = (Args.Str(a, "instruct") ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(instruct))
            return McpResult.Error("instruct is required and cannot be empty.");

        string text = (Args.Str(a, "text") ?? string.Empty).Trim();
        if (text.Length == 0)
            text = "Out here in the quiet dark between dying stars, every faint signal carries the memory of a world that refused to be forgotten.";

        string language = (Args.Str(a, "language") ?? "English").Trim();
        if (language.Length == 0)
            language = "English";

        int seed = Args.Int(a, "seed") ?? -1;
        string clipName = (Args.Str(a, "name") ?? string.Empty).Trim();
        if (clipName.Length == 0)
            clipName = "designed_voice";

        (bool canRun, string? preErr, string destFolder) = await McpCreate.OnUiAsync(() =>
        {
            if (TimelineContext.Instance.ActiveTimeline == null)
                return Task.FromResult<(bool, string?, string)>((false, "No project is open in the editor.", string.Empty));

            string? projectPath = SaveService.Instance.CurrentPath;
            string? projectDir = string.IsNullOrEmpty(projectPath) ? null : Path.GetDirectoryName(projectPath);
            string outDir = !string.IsNullOrEmpty(projectDir) ? Path.Combine(projectDir, "TTS") : AudioFolder;
            return Task.FromResult<(bool, string?, string)>((true, null, outDir));
        });

        if (!canRun)
            return McpResult.Error(preErr!);

        string? pythonExe = Environment.GetEnvironmentVariable("SPARKY_QWEN_TTS_PYTHON");
        string? scriptPath = Environment.GetEnvironmentVariable("SPARKY_QWEN_TTS_SCRIPT");

        if (string.IsNullOrWhiteSpace(pythonExe) || !File.Exists(pythonExe))
            return McpResult.Error("Qwen3-TTS Python executable not configured or not found. Set SPARKY_QWEN_TTS_PYTHON.");
        if (string.IsNullOrWhiteSpace(scriptPath) || !File.Exists(scriptPath))
            return McpResult.Error("Qwen3-TTS design script not configured or not found. Set SPARKY_QWEN_TTS_SCRIPT.");

        string tempWav = Path.Combine(AiPanelUi.WorkTempFolder(), $"mcp_voicedesign_{Guid.NewGuid():N}.wav");
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = pythonExe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            GpuCatalog.ApplyAiGpu(psi); // Settings > Graphics > AI GPU
            psi.ArgumentList.Add(scriptPath);
            psi.ArgumentList.Add("--instruct");
            psi.ArgumentList.Add(instruct);
            psi.ArgumentList.Add("--text");
            psi.ArgumentList.Add(text);
            psi.ArgumentList.Add("--language");
            psi.ArgumentList.Add(language);
            psi.ArgumentList.Add("--output");
            psi.ArgumentList.Add(tempWav);
            psi.ArgumentList.Add("--seed");
            psi.ArgumentList.Add(seed.ToString(CultureInfo.InvariantCulture));

            using var proc = new Process { StartInfo = psi };
            proc.Start();
            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            string stdout = await stdoutTask;
            string stderr = await stderrTask;

            if (proc.ExitCode != 0 || !File.Exists(tempWav))
                return McpResult.Error($"Qwen3-TTS VoiceDesign failed (exit {proc.ExitCode}): {stderr}\n{stdout}".Trim());

            (AudioAsset? asset, string destWav, string? importErr) = await McpCreate.OnUiAsync(async () =>
            {
                if (TimelineContext.Instance.ActiveTimeline == null)
                    return ((AudioAsset?)null, string.Empty, "Project was closed before the designed voice could be imported.");

                Directory.CreateDirectory(destFolder);
                string finalPath = AiPanelUi.UniqueWavPath(destFolder, clipName);
                File.Copy(tempWav, finalPath, overwrite: false);

                AssetsResult loaded = await AssetCore.Instance.LoadMediaAsync([finalPath]);
                AudioAsset? made = loaded.Audios.FirstOrDefault();
                return made == null
                    ? ((AudioAsset?)null, finalPath, "Designed voice WAV was saved, but AssetCore could not import it.")
                    : (made, finalPath, null);
            });

            if (asset == null)
                return McpResult.Error(importErr!);

            var resultJson = new JObject
            {
                ["assetId"] = asset.Id,
                ["assetName"] = asset.Name,
                ["path"] = destWav,
                ["instruct"] = instruct,
                ["language"] = language,
            };
            return McpResult.Text(resultJson.ToString(Newtonsoft.Json.Formatting.Indented));
        }
        finally
        {
            if (File.Exists(tempWav))
            {
                try { File.Delete(tempWav); } catch { }
            }
        }
    }

    private static async Task<string> PlaceGeneratedAudioAsync(McpTools tools, AudioAsset asset, JToken placeToken, CancellationToken ct)
    {
        if (placeToken is JObject obj && (obj["track"] != null || obj["start"] != null))
        {
            (int track, double startSec) = await McpCreate.OnUiAsync(() =>
            {
                TlTimeline tl = TimelineEditor.Timeline.GetActive();
                double fps = tl.FrameRate.ToFps();
                if (fps <= 0)
                    fps = 30.0;
                int t = Math.Max(0, Args.Int(obj, "track") ?? 0);
                double s = Args.Num(obj, "start") ?? (tl.PlayheadPosition / fps);
                return Task.FromResult((t, Math.Max(0.0, s)));
            });

            string startStr = startSec.ToString("0.###", CultureInfo.InvariantCulture);
            McpResult res = await tools.RunScriptCodeAsync(
                $"var c = Sparky.Timeline.AddClip(Sparky.Assets.Get({asset.Id})!, track: {track}, start: {startStr}); Log($\"Placed clip #{{c.Id}} on track {{c.Track}} at {{c.Start:0.###}}s\");",
                null,
                ct);
            string text = string.Join("\n", res.ToJson()["content"]?.OfType<JObject>().Select(c => (string?)c["text"]).Where(t => t != null) ?? []);
            if (res.IsError)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(text) ? "Could not place generated speech on timeline." : text);
            return text;
        }

        await McpCreate.OnUiAsync(() =>
        {
            using var _ = ChangeTracker.Track(label: "MCP Place Generated Speech");
            AssetPlacement.PlaceAtPlayhead([asset]);
            return Task.FromResult(true);
        });
        return $"Placed \"{asset.Name}\" at playhead (one undo step).";
    }

    // ------------------------------------------------------------------ transcribe_audio

    private sealed record ResolvedAudio(
        bool Ok,
        string? Error,
        string? DirectAudioPath,
        double SourceStartSec,
        double DurationSec,
        AudioPlan? MixPlan,
        long SampleStart,
        long SampleEnd,
        int BaseStartFrame,
        double Fps)
    {
        public List<SourcePiece>? Pieces { get; init; }
    }

    /// <summary>The stretch of an original audio file one clip plays, and where it starts inside the requested range.</summary>
    private sealed record SourcePiece(string Path, double SourceStartSec, double DurationSec, double OffsetSec, double Speed);

    /// <summary>The audible clips of a frame range as stretches of their files, so no file is ever transcribed again after an edit.</summary>
    private static List<SourcePiece> PiecesOf(TlTimeline tl, IEnumerable<SparkyEdit.TimelinePanel.Core.Clip> clips, int f0, int f1, double fps)
    {
        var pieces = new List<SourcePiece>();
        foreach (var c in clips)
        {
            int a = Math.Max(f0, c.Start), b = Math.Min(f1, c.End);
            if (b <= a || c.IsReversed || c.Asset is not AudioAsset audio || !File.Exists(audio.SourcePath))
                continue;
            double speed = Math.Max(0.01, c.Speed);
            pieces.Add(new SourcePiece(audio.SourcePath!, (c.SourceIn + (a - c.Start) * speed) / fps, (b - a) * speed / fps, (a - f0) / fps, speed));
        }
        return pieces;
    }

    private static async Task<TranscribeResponse> FromSourcesAsync(
        List<SourcePiece> pieces, string language, bool separate, double length,
        Func<TranscribeRequest, CancellationToken, Task<TranscribeResponse>> transcribe, CancellationToken ct)
    {
        var words = new SortedDictionary<int, (string Language, List<TranscribedWord> Words, List<TranscribedGap> Gaps)>();
        foreach (SourcePiece p in pieces)
        {
            TranscribeResponse r = await transcribe(new TranscribeRequest
            {
                AudioPath = p.Path, SourceStartSec = p.SourceStartSec, DurationSec = p.DurationSec, Language = language, SeparateSpeakers = separate,
            }, ct);
            if (!r.Ok)
                return r;
            double At(double t) => p.OffsetSec + t / p.Speed;
            foreach (TranscribedSpeaker s in r.Speakers)
            {
                if (!words.TryGetValue(s.Speaker, out var all))
                    words[s.Speaker] = all = (s.Language, [], []);
                all.Words.AddRange(s.Words.Select(w => new TranscribedWord { Word = w.Word, StartSec = At(w.StartSec), EndSec = At(w.EndSec) }));
                all.Gaps.AddRange(s.Gaps.Select(g => new TranscribedGap { StartSec = At(g.StartSec), EndSec = At(g.EndSec), SoundSec = g.SoundSec / p.Speed }));
            }
        }

        return new TranscribeResponse
        {
            Ok = true,
            DurationSec = length,
            Speakers = [.. words.Select(kv =>
            {
                List<TranscribedWord> w = [.. kv.Value.Words.OrderBy(x => x.StartSec)];
                return new TranscribedSpeaker
                {
                    Speaker = kv.Key, Language = kv.Value.Language, Words = w, Text = string.Join(" ", w.Select(x => x.Word.Trim())),
                    Gaps = [.. kv.Value.Gaps.OrderBy(x => x.StartSec)],
                };
            })],
        };
    }

    private static async Task<McpResult> TranscribeAudioAsync(JObject a, CancellationToken ct)
    {
        string? explicitSource = Args.Str(a, "source")?.Trim().ToLowerInvariant();
        int? clipId = Args.Int(a, "clip_id");
        string? filePathArg = Args.Str(a, "file_path");
        double? startOverride = Args.Num(a, "start");
        double? endOverride = Args.Num(a, "end");
        bool createTextClips = Args.Bool(a, "create_text_clips") ?? false;

        if (startOverride is < 0 || endOverride is < 0)
            return McpResult.Error("start and end must be >= 0 seconds.");
        if (startOverride != null && endOverride != null && endOverride.Value <= startOverride.Value)
            return McpResult.Error("end must be greater than start.");

        string source = explicitSource switch
        {
            "timeline" or "in_out" or "clip" or "file" => explicitSource,
            null or "" => !string.IsNullOrWhiteSpace(filePathArg) ? "file"
                : clipId != null ? "clip"
                : "timeline",
            _ => string.Empty,
        };
        if (source.Length == 0)
            return McpResult.Error($"Invalid source '{explicitSource}'. Use timeline, in_out, clip, or file.");

        ResolvedAudio resolved = await McpCreate.OnUiAsync(() =>
        {
            TlTimeline? tl = TimelineContext.Instance.ActiveTimeline;
            if (createTextClips && tl == null)
                return Task.FromResult(Fail("No project is open in the editor (cannot create text clips without an active timeline)."));
            if (createTextClips && ExportJob.IsRunning)
                return Task.FromResult(Fail("An export is running: the project cannot be edited until it finishes."));

            if (source == "file")
            {
                if (string.IsNullOrWhiteSpace(filePathArg) || !File.Exists(filePathArg))
                    return Task.FromResult(Fail($"Audio file not found: '{filePathArg}'."));

                double fps = tl != null && tl.FrameRate.ToFps() > 0 ? tl.FrameRate.ToFps() : 30.0;
                double srcStart = Math.Max(0.0, startOverride ?? 0.0);
                double srcDur = endOverride != null ? Math.Max(0.01, endOverride.Value - srcStart) : 0.0;
                int baseFrame = (int)Math.Round(srcStart * fps);
                return Task.FromResult(new ResolvedAudio(true, null, Path.GetFullPath(filePathArg), srcStart, srcDur, null, 0, 0, baseFrame, fps));
            }

            if (tl == null)
                return Task.FromResult(Fail("No project is open in the editor."));

            double tlFps = tl.FrameRate.ToFps();
            if (tlFps <= 0)
                tlFps = 30.0;

            if (source == "clip")
            {
                TlClip? clip = FindClipTarget(tl, clipId);
                if (clip == null)
                {
                    return Task.FromResult(Fail(clipId != null
                        ? $"No audio-bearing clip found with id {clipId.Value}."
                        : "No audio clip (or video clip with linked audio) is selected."));
                }

                int f0 = startOverride != null ? Math.Clamp((int)Math.Round(startOverride.Value * tlFps), clip.Start, clip.End) : clip.Start;
                int f1 = endOverride != null ? Math.Clamp((int)Math.Round(endOverride.Value * tlFps), f0 + 1, clip.End) : clip.End;
                if (f1 <= f0)
                    return Task.FromResult(Fail("Selected clip range is empty."));

                List<SourcePiece> own = PiecesOf(tl, [clip], f0, f1, tlFps);
                if (own.Count > 0)
                    return Task.FromResult(new ResolvedAudio(true, null, null, 0.0, (f1 - f0) / tlFps, null, 0, 0, f0, tlFps) { Pieces = own });

                (long n0, long n1) = AudioMixdown.SampleRange(tl, f0, f1);
                AudioPlan? clipPlan = AudioMixdown.PlanForClip(tl, clip, n0, n1);
                if (clipPlan != null)
                    return Task.FromResult(new ResolvedAudio(true, null, null, 0.0, 0.0, clipPlan, n0, n1, f0, tlFps));

                if (clip.Asset is AudioAsset audioAsset && !string.IsNullOrEmpty(audioAsset.SourcePath) && File.Exists(audioAsset.SourcePath))
                {
                    double trimStartSec = (f0 - clip.Start) / tlFps * Math.Max(0.01, clip.Speed);
                    double srcStart = (clip.SourceIn / tlFps) + trimStartSec;
                    double srcDur = ((f1 - f0) / tlFps) * Math.Max(0.01, clip.Speed);
                    return Task.FromResult(new ResolvedAudio(true, null, audioAsset.SourcePath, srcStart, srcDur, null, 0, 0, f0, tlFps));
                }

                return Task.FromResult(Fail("Selected clip has no readable audio."));
            }

            int startFrame;
            int endFrame;
            if (source == "in_out")
            {
                if (tl.WorkAreaIn is not int wIn || tl.WorkAreaOut is not int wOut || wOut <= wIn)
                    return Task.FromResult(Fail("Timeline In / Out points are not set."));
                startFrame = startOverride != null ? Math.Max(0, (int)Math.Round(startOverride.Value * tlFps)) : wIn;
                endFrame = endOverride != null ? Math.Max(startFrame + 1, (int)Math.Round(endOverride.Value * tlFps)) : wOut;
            }
            else
            {
                int lastEnd = 0;
                foreach (TlClip c in tl.Clips)
                    lastEnd = Math.Max(lastEnd, c.End);
                startFrame = startOverride != null ? Math.Max(0, (int)Math.Round(startOverride.Value * tlFps)) : 0;
                endFrame = endOverride != null ? Math.Max(startFrame + 1, (int)Math.Round(endOverride.Value * tlFps)) : lastEnd;
            }

            if (endFrame <= startFrame)
                return Task.FromResult(Fail("Timeline has no clips in that range to transcribe."));

            bool anySolo = tl.Tracks.Any(t => t.IsEnabled && t.IsSolo);
            var audible = tl.Tracks.Where(t => t.IsEnabled && !t.IsMuted && (!anySolo || t.IsSolo))
                .SelectMany(t => t.Clips).Where(c => c.IsEnabled && c.Type == ClipType.Audio);
            List<SourcePiece> pieces = PiecesOf(tl, audible, startFrame, endFrame, tlFps);
            if (pieces.Count > 0)
                return Task.FromResult(new ResolvedAudio(true, null, null, 0.0, (endFrame - startFrame) / tlFps, null, 0, 0, startFrame, tlFps) { Pieces = pieces });

            (long s0, long s1) = AudioMixdown.SampleRange(tl, startFrame, endFrame);
            AudioPlan? tlPlan = AudioMixdown.Plan(tl, s0, s1);
            if (tlPlan == null)
                return Task.FromResult(Fail("No audible audio clips found in that timeline range."));

            return Task.FromResult(new ResolvedAudio(true, null, null, 0.0, 0.0, tlPlan, s0, s1, startFrame, tlFps));

            static ResolvedAudio Fail(string msg) => new(false, msg, null, 0, 0, null, 0, 0, 0, 30.0);
        });

        if (!resolved.Ok)
            return McpResult.Error(resolved.Error!);

        string? tempWav = null;
        try
        {
            string audioPath;
            if (resolved.MixPlan != null)
            {
                tempWav = Path.Combine(AiPanelUi.WorkTempFolder(), $"mcp_stt_{Guid.NewGuid():N}.wav");
                await Task.Run(() => AudioMixdown.WriteWav(resolved.MixPlan, resolved.SampleStart, resolved.SampleEnd, tempWav, null, ct), ct);
                audioPath = tempWav;
            }
            else
            {
                audioPath = resolved.DirectAudioPath ?? string.Empty;
            }

            string language = string.IsNullOrWhiteSpace(Args.Str(a, "language")) ? "auto" : Args.Str(a, "language")!.Trim();
            bool separateSpeakers = Args.Bool(a, "separate_speakers") ?? false;
            int groupingMode = (Args.Str(a, "grouping")?.Trim().ToLowerInvariant()) switch
            {
                "word" => 1,
                "sentence" => 2,
                "full" => 3,
                _ => 0,
            };

            bool verbatim = string.Equals(Args.Str(a, "engine"), "crisper", StringComparison.OrdinalIgnoreCase);
            if (verbatim && separateSpeakers)
                return McpResult.Error("separate_speakers is not supported with engine \"crisper\" yet. Use the default Qwen engine for speaker separation.");
            Func<TranscribeRequest, CancellationToken, Task<TranscribeResponse>> transcribe =
                verbatim ? SpeechTranscribeClient.TranscribeVerbatimAsync : SpeechTranscribeClient.TranscribeAsync;

            TranscribeResponse resp = resolved.Pieces != null
                ? await FromSourcesAsync(resolved.Pieces, language, separateSpeakers, resolved.DurationSec, transcribe, ct)
                : await transcribe(
                new TranscribeRequest
                {
                    AudioPath = audioPath,
                    SourceStartSec = resolved.SourceStartSec,
                    DurationSec = resolved.DurationSec,
                    Language = language,
                    SeparateSpeakers = separateSpeakers,
                },
                ct);

            if (!resp.Ok)
                return McpResult.Error(resp.Error ?? "Transcription failed.");

            double baseStartSec = resolved.BaseStartFrame / resolved.Fps;
            double fallbackDur = Math.Max(0.2, resp.DurationSec);

            var speakerJsonList = new JArray();
            var allSegmentsBySpeaker = new List<(int Speaker, List<CaptionSegment> Segments)>();

            foreach (TranscribedSpeaker spk in resp.Speakers)
            {
                List<CaptionSegment> segments = BuildSegmentsForSpeaker(spk, groupingMode, fallbackDur);
                allSegmentsBySpeaker.Add((spk.Speaker, segments));

                speakerJsonList.Add(new JObject
                {
                    ["speaker"] = spk.Speaker,
                    ["language"] = spk.Language,
                    ["text"] = spk.Text,
                    ["words"] = new JArray(spk.Words.Select(w => new JObject
                    {
                        ["word"] = w.Word,
                        ["start"] = Math.Round(baseStartSec + w.StartSec, 3),
                        ["end"] = Math.Round(baseStartSec + w.EndSec, 3),
                    })),
                    ["segments"] = new JArray(segments.Select(seg => new JObject
                    {
                        ["start"] = Math.Round(baseStartSec + seg.StartSec, 3),
                        ["end"] = Math.Round(baseStartSec + seg.EndSec, 3),
                        ["text"] = seg.Text,
                    })),
                });
            }

            var output = new JObject
            {
                ["source"] = source,
                ["timelineStartSeconds"] = Math.Round(baseStartSec, 3),
                ["durationSeconds"] = Math.Round(resp.DurationSec, 3),
                ["speakers"] = speakerJsonList,
            };

            // A whole clip was transcribed: save its SRT + metadata next to the project, so the clip is recognised as transcribed
            // later (the Transcribe panel loads it without the AI model). Same files the panel writes.
            if (!verbatim && source == "clip" && startOverride == null && endOverride == null)
            {
                string? savedSrt = await McpCreate.OnUiAsync(() =>
                {
                    TlTimeline? activeTl = TimelineContext.Instance.ActiveTimeline;
                    TlClip? srcClip = activeTl == null ? null : FindClipTarget(activeTl, clipId);
                    if (srcClip == null || srcClip.Type != ClipType.Audio)
                        return Task.FromResult<string?>(null);
                    try
                    {
                        return Task.FromResult<string?>(TranscriptStore.SaveForClip(srcClip, resolved.Fps, language, separateSpeakers, resp).SrtPath);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        return Task.FromResult<string?>(null);
                    }
                });
                if (savedSrt != null)
                    output["srtPath"] = savedSrt;
            }

            if (createTextClips)
            {
                double fontSize = Math.Clamp(Args.Num(a, "font_size") ?? 68.0, 16.0, 200.0);
                double posY = Math.Clamp(Args.Num(a, "pos_y") ?? 32.0, -45.0, 45.0);

                (List<int> clipIds, List<int> tracks) = await McpCreate.OnUiAsync(() =>
                {
                    if (ExportJob.IsRunning)
                        throw new InvalidOperationException("An export is running: the project cannot be edited until it finishes.");

                    // A whole audio clip was transcribed: its captions are cropped to the clip (they never run over onto the next one)
                    int? limitEnd = null;
                    if (source == "clip" && startOverride == null && endOverride == null
                        && TimelineContext.Instance.ActiveTimeline is { } limitTl
                        && FindClipTarget(limitTl, clipId) is { Type: ClipType.Audio } limitClip)
                        limitEnd = limitClip.End;

                    List<TlClip> added = CreateStandardTextClips(allSegmentsBySpeaker, resolved.BaseStartFrame, resolved.Fps, fontSize, posY, limitEnd);
                    return Task.FromResult((
                        added.Select(c => c.Id).ToList(),
                        added.Select(c => c.TrackIndex).Distinct().OrderBy(t => t).ToList()));
                });

                output["createdClips"] = new JObject
                {
                    ["count"] = clipIds.Count,
                    ["clipIds"] = new JArray(clipIds),
                    ["trackIndices"] = new JArray(tracks),
                };
            }

            if (string.Equals(Args.Str(a, "format"), "words", StringComparison.OrdinalIgnoreCase))
            {
                var text = new StringBuilder("start end word (timeline seconds). [gap] = no transcribed word; sound=seconds of audible audio in it, possibly a dropped um.");
                foreach (TranscribedSpeaker spk in resp.Speakers)
                {
                    text.AppendLine().Append($"speaker {spk.Speaker}");
                    var lines = spk.Words.Select(w => (w.StartSec, w.EndSec, Label: w.Word))
                        .Concat(spk.Gaps.Select(g => (g.StartSec, g.EndSec, Label: string.Create(CultureInfo.InvariantCulture, $"[gap sound={g.SoundSec:0.00}]"))))
                        .OrderBy(l => l.StartSec);
                    foreach (var l in lines)
                        text.AppendLine().Append(string.Create(CultureInfo.InvariantCulture, $"{baseStartSec + l.StartSec:0.00} {baseStartSec + l.EndSec:0.00} {l.Label}"));
                }
                return McpResult.Text(text.ToString());
            }

            return McpResult.Text(output.ToString(Newtonsoft.Json.Formatting.Indented));
        }
        finally
        {
            if (!string.IsNullOrEmpty(tempWav) && File.Exists(tempWav))
            {
                try { File.Delete(tempWav); } catch { }
            }
        }
    }

    private static List<TlClip> CreateStandardTextClips(
        List<(int Speaker, List<CaptionSegment> Segments)> speakerSegments,
        int baseStartFrame,
        double fps,
        double fontSize,
        double basePosY,
        int? limitEndFrame = null)
    {
        TlTimeline tl = TimelineEditor.Timeline.GetActive();
        int topTrack = 1;
        foreach (TlClip c in tl.Clips)
            topTrack = Math.Max(topTrack, c.TrackIndex + 1);

        int NextUnlockedTrack(int candidate)
        {
            for (int t = Math.Max(1, candidate); t < CoreLimits.TrackCount; t++)
            {
                if (t >= tl.Tracks.Count || !tl.Tracks[t].IsLocked)
                    return t;
            }
            return Math.Clamp(candidate, 1, CoreLimits.TrackCount - 1);
        }

        var createdClips = new List<TlClip>();
        int nextTrackSearch = topTrack;

        using var _ = ChangeTracker.Track(label: "MCP Add Transcription Text Clips");

        foreach ((int speaker, List<CaptionSegment> segments) in speakerSegments)
        {
            if (segments.Count == 0)
                continue;

            int trackIdx = NextUnlockedTrack(nextTrackSearch);
            nextTrackSearch = Math.Min(CoreLimits.TrackCount - 1, trackIdx + 1);
            tl.EnsureTrackExists(trackIdx);

            uint color = speaker % 2 == 1 ? 0xFFFFFFFFu : 0xFFFFD54Fu;
            double posY = speaker == 1 ? basePosY : Math.Clamp(basePosY - 14.0, -45.0, 45.0);

            int prevEndFrame = baseStartFrame;
            foreach (CaptionSegment seg in segments)
            {
                int startFrame = Math.Max(prevEndFrame, baseStartFrame + (int)Math.Round(seg.StartSec * fps));
                if (limitEndFrame is int limit && startFrame >= limit)
                    break; // the rest would start after the clip is over
                int endFrame = Math.Max(startFrame + 1, baseStartFrame + (int)Math.Round(seg.EndSec * fps));
                if (limitEndFrame is int cap)
                    endFrame = Math.Min(endFrame, cap);
                prevEndFrame = endFrame;

                var asset = new TextAsset
                {
                    Name = TextAsset.NameFor(seg.Text),
                    Text = seg.Text,
                    FontSize = fontSize,
                    Bold = true,
                    Align = SparkyEdit.AssetPanel.TextAlign.Center,
                    Color = color,
                    OutlineWidth = 4.0,
                    OutlineColor = 0xFF000000u,
                    Shadow = true,
                };
                AssetCore.Instance.Add(asset);

                ClipEffects? effects = TextStyling.Seed(asset, null);
                effects = ClipEffects.WithValue(
                    effects,
                    EffectRegistry.Transform.Ref,
                    "position",
                    new ParamValue(0.0, posY, 0.0),
                    Components.X | Components.Y | Components.Z,
                    0,
                    Interpolation.Hold);

                createdClips.Add(new TlClip
                {
                    TrackIndex = trackIdx,
                    Type = ClipType.Text,
                    Start = startFrame,
                    Duration = endFrame - startFrame,
                    Asset = asset,
                    Effects = effects,
                });
            }
        }

        if (createdClips.Count > 0)
            TimelineEditor.Clips.Add(createdClips);

        return createdClips;
    }

    // ------------------------------------------------------------------ shared helpers

    internal static TlClip? FindClipTarget(TlTimeline tl, int? clipId)
    {
        if (clipId != null)
        {
            TlClip? byId = tl.Clips.FirstOrDefault(c => c.Id == clipId.Value);
            if (byId == null)
                return null;
            if (byId.Type == ClipType.Audio)
                return byId;
            if (byId.Type is ClipType.Video or ClipType.Project or ClipType.Sequence && byId.LinkId is int lid)
                return tl.Clips.FirstOrDefault(other => other.Type == ClipType.Audio && other.LinkId == lid) ?? byId;
            return byId;
        }

        IReadOnlyList<TlClip> selected = TimelineEditor.Clips.GetSelected();
        foreach (TlClip c in selected)
        {
            if (c.Type == ClipType.Audio)
                return c;
        }
        foreach (TlClip c in selected)
        {
            if (c.Type is ClipType.Video or ClipType.Project or ClipType.Sequence && c.LinkId is int lid)
            {
                TlClip? linked = tl.Clips.FirstOrDefault(other => other.Type == ClipType.Audio && other.LinkId == lid);
                if (linked != null)
                    return linked;
            }
        }
        return selected.FirstOrDefault();
    }

    private static string? ResolveWavOption(string? query, List<TtsVoiceOption> options, bool defaultFirst)
    {
        if (string.IsNullOrWhiteSpace(query))
            return defaultFirst ? options.FirstOrDefault()?.FilePath : null;

        string trimmed = query.Trim();
        if (File.Exists(trimmed))
            return Path.GetFullPath(trimmed);

        foreach (TtsVoiceOption opt in options)
        {
            if (string.Equals(opt.FilePath, trimmed, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFileName(opt.FilePath), trimmed, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFileNameWithoutExtension(opt.FilePath), trimmed, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(opt.Label, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return opt.FilePath;
            }
        }

        foreach (TtsVoiceOption opt in options)
        {
            if (opt.Label.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(opt.FilePath).Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return opt.FilePath;
            }
        }

        return null;
    }

    private static double[]? ParseEmotionVector(JToken? vecToken, string? presetName, out string? error)
    {
        error = null;

        if (vecToken != null && vecToken.Type == JTokenType.String)
        {
            try { vecToken = JToken.Parse((string)vecToken!); }
            catch { }
        }

        if (vecToken is JArray arr)
        {
            if (arr.Count == 0 || arr.Count > 8)
            {
                error = "emo_vector must contain 1 to 8 numbers ([Happy, Angry, Sad, Afraid, Disgusted, Melancholic, Surprised, Calm]).";
                return null;
            }
            var vec = new double[8];
            for (int i = 0; i < arr.Count; i++)
            {
                if (!double.TryParse(arr[i].ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                {
                    error = $"Invalid number in emo_vector at index {i}.";
                    return null;
                }
                vec[i] = Math.Clamp(v, 0.0, 1.0);
            }
            return vec;
        }
        else if (vecToken != null && vecToken.Type != JTokenType.Null)
        {
            error = "emo_vector must be an array of up to 8 numbers.";
            return null;
        }

        if (!string.IsNullOrWhiteSpace(presetName))
        {
            string q = presetName.Trim();
            foreach ((string name, double[] vec) in EmotionPresets)
            {
                if (string.Equals(name, q, StringComparison.OrdinalIgnoreCase))
                    return (double[])vec.Clone();
            }
            foreach ((string name, double[] vec) in EmotionPresets)
            {
                if (name.Contains(q, StringComparison.OrdinalIgnoreCase))
                    return (double[])vec.Clone();
            }
            error = $"Unknown emo_preset '{presetName}'. Valid presets: {string.Join(", ", EmotionPresets.Select(p => p.Name))}.";
        }

        return null;
    }

    private static List<CaptionSegment> BuildSegmentsForSpeaker(TranscribedSpeaker spk, int modeIndex, double fallbackEndSec)
    {
        var segments = new List<CaptionSegment>();
        if (modeIndex == 3 || spk.Words.Count == 0)
        {
            if (string.IsNullOrWhiteSpace(spk.Text))
                return segments;
            double s0 = spk.Words.Count > 0 ? spk.Words[0].StartSec : 0.0;
            double s1 = spk.Words.Count > 0 ? spk.Words[^1].EndSec : fallbackEndSec;
            segments.Add(new CaptionSegment(spk.Speaker, s0, Math.Max(s0 + 0.1, s1), spk.Text.Trim()));
            return segments;
        }

        if (modeIndex == 1)
        {
            foreach (TranscribedWord w in spk.Words)
            {
                if (!string.IsNullOrWhiteSpace(w.Word))
                    segments.Add(new CaptionSegment(spk.Speaker, w.StartSec, Math.Max(w.StartSec + 0.04, w.EndSec), w.Word.Trim()));
            }
            return segments;
        }

        int maxWords = modeIndex == 2 ? 9 : 4;
        var chunk = new List<TranscribedWord>(maxWords);
        foreach (TranscribedWord w in spk.Words)
        {
            if (string.IsNullOrWhiteSpace(w.Word))
                continue;

            if (chunk.Count > 0)
            {
                double gap = w.StartSec - chunk[^1].EndSec;
                char lastChar = chunk[^1].Word[^1];
                bool endsClause = lastChar is '.' or '!' or '?' or ',' or ';' or ':' or '。' or '！' or '？' or '，';
                if (chunk.Count >= maxWords || gap > 0.45 || endsClause)
                {
                    segments.Add(FlushChunk(spk.Speaker, chunk));
                    chunk.Clear();
                }
            }
            chunk.Add(w);
        }

        if (chunk.Count > 0)
            segments.Add(FlushChunk(spk.Speaker, chunk));

        return segments;
    }

    private static CaptionSegment FlushChunk(int speaker, List<TranscribedWord> words)
    {
        double start = words[0].StartSec;
        double end = Math.Max(start + 0.08, words[^1].EndSec);
        return new CaptionSegment(speaker, start, end, JoinWordTokens(words.Select(w => w.Word.Trim())));
    }

    private static string JoinWordTokens(IEnumerable<string> tokens)
    {
        var list = tokens.Where(t => t.Length > 0).ToList();
        if (list.Count == 0)
            return string.Empty;
        var sb = new StringBuilder(list[0]);
        for (int i = 1; i < list.Count; i++)
        {
            string prev = list[i - 1];
            string cur = list[i];
            if (!IsCjk(prev[^1]) && !IsCjk(cur[0]))
                sb.Append(' ');
            sb.Append(cur);
        }
        return sb.ToString();
    }

    private static bool IsCjk(char c) =>
        (c >= '\u4E00' && c <= '\u9FFF') || (c >= '\u3040' && c <= '\u30FF') || (c >= '\uAC00' && c <= '\uD7AF');

    private static string SuggestClipName(string script)
    {
        string cleaned = Regex.Replace(script, @"[^\w\s-]+", " ").Trim();
        string[] words = cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string prefix = words.Length == 0 ? "TTS Voice" : string.Join(' ', words.Take(5));
        return prefix.Length > 40 ? prefix[..40].Trim() : prefix;
    }
}
