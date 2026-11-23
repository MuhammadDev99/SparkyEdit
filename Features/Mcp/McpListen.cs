namespace SparkyEdit.Mcp;

using Newtonsoft.Json.Linq;
using SparkyEdit.PlaybackPipeline.AudioOutput;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;
using TlTimeline = global::SparkyEdit.TimelinePanel.Core.Timeline;

/// <summary>
/// <c>listen</c>: lets an AI client HEAR the project. It renders the timeline's audio (the whole timeline, a range, the In/Out range) or specific clips on their own,
/// through the same mixer as playback and export (<see cref="AudioMixdown"/>: effects, speed, fades, transitions, 3D audio), and returns it as standard MCP
/// <c>audio</c> content blocks (base64 WAV). The full-quality WAV is also saved to disk so the AI can hand the path to other tools (transcribe_audio, ...).
/// </summary>
internal static class McpListen
{
    private const int MaxBlocks = 8;
    private const int SourceRate = AudioMixdown.SampleRate; // 48 kHz stereo 16-bit out of the mixdown
    private const int HeaderBytes = 44;

    /// <summary>One thing to render: the mix of a range, or one clip on its own.</summary>
    private sealed record Target(string Label, int? ClipId, AudioPlan Plan, long N0, long N1, double StartSec, bool Truncated);

    public static string ListenFolder =>
        Path.Combine(McpAudio.AudioFolder, "Listen");

    public static void Register(McpTools tools)
    {
        tools.AddExternal(
            "listen",
            "Lets you HEAR the project. Renders the timeline's audio exactly as playback / export would sound (clip effects, speed, fades, transitions, 3D audio) and returns it as audio. " +
            "Use source \"timeline\" for the whole mix (or a start/end range), \"in_out\" for the work area, or clip_ids to hear specific clips ON THEIR OWN (one audio block per clip). " +
            "Times are timeline seconds. Long ranges are cut at max_seconds: the text result says where it stopped, so ask again from there. " +
            "The full-quality 48 kHz stereo WAV is always saved too (path in the result).",
            """
            {
              "type": "object",
              "properties": {
                "source": { "type": "string", "enum": ["timeline", "in_out", "clips"], "description": "What to hear (default \"timeline\"; \"clips\" is implied when clip_ids is given)." },
                "clip_ids": { "type": "array", "items": { "type": "integer" }, "description": "Hear these clips solo, each as its own audio block (max 8). A video clip plays its linked audio." },
                "start": { "type": "number", "description": "Start in timeline seconds. With clip_ids: only from this time within each clip." },
                "end": { "type": "number", "description": "End in timeline seconds (exclusive)." },
                "max_seconds": { "type": "number", "description": "Cap per audio block (default 60, up to 120; up to 30 when quality is \"full\")." },
                "quality": { "type": "string", "enum": ["speech", "full"], "description": "\"speech\" = 16 kHz mono (small, default). \"full\" = 48 kHz stereo (music, spatial/stereo checks; 10x bigger)." }
              }
            }
            """,
            (a, ct) => ListenAsync(a, ct));
    }

    private static async Task<McpResult> ListenAsync(JObject a, CancellationToken ct)
    {
        bool full = string.Equals(Args.Str(a, "quality")?.Trim(), "full", StringComparison.OrdinalIgnoreCase);
        double maxSec = Math.Clamp(Args.Num(a, "max_seconds") ?? 60.0, 1.0, full ? 30.0 : 120.0);
        double? startArg = Args.Num(a, "start");
        double? endArg = Args.Num(a, "end");
        if (startArg is < 0 || endArg is < 0)
            return McpResult.Error("start and end must be >= 0 seconds.");
        if (startArg != null && endArg != null && endArg.Value <= startArg.Value)
            return McpResult.Error("end must be greater than start.");

        List<int> clipIds = ReadClipIds(a["clip_ids"]);
        string source = (Args.Str(a, "source")?.Trim().ToLowerInvariant()) switch
        {
            "timeline" or "in_out" or "clips" => Args.Str(a, "source")!.Trim().ToLowerInvariant(),
            null or "" => clipIds.Count > 0 ? "clips" : "timeline",
            _ => string.Empty,
        };
        if (source.Length == 0)
            return McpResult.Error("Invalid source. Use timeline, in_out or clips.");
        if (source == "clips" && clipIds.Count == 0)
            return McpResult.Error("source \"clips\" needs clip_ids (see describe_project for clip ids).");
        if (clipIds.Count > MaxBlocks)
            return McpResult.Error($"At most {MaxBlocks} clips per call: ask for the rest in a second call.");

        // ---- UI thread: read the editor's lists and build the plans
        (List<Target> targets, string? error) = await McpCreate.OnUiAsync(() =>
        {
            TlTimeline? tl = TimelineContext.Instance.ActiveTimeline;
            if (tl == null)
                return Task.FromResult<(List<Target>, string?)>(([], "No project is open in the editor."));

            double fps = tl.FrameRate.ToFps();
            if (fps <= 0)
                fps = 30.0;
            int maxFrames = Math.Max(1, (int)Math.Round(maxSec * fps));
            var list = new List<Target>();

            if (source == "clips")
            {
                foreach (int id in clipIds)
                {
                    TlClip? clip = McpAudio.FindClipTarget(tl, id);
                    if (clip == null)
                        return Task.FromResult<(List<Target>, string?)>(([], $"No clip with id {id}."));

                    int f0 = startArg != null ? Math.Clamp((int)Math.Round(startArg.Value * fps), clip.Start, clip.End) : clip.Start;
                    int f1 = endArg != null ? Math.Clamp((int)Math.Round(endArg.Value * fps), f0 + 1, clip.End) : clip.End;
                    bool cut = f1 - f0 > maxFrames;
                    if (cut)
                        f1 = f0 + maxFrames;
                    if (f1 <= f0)
                        return Task.FromResult<(List<Target>, string?)>(([], $"Clip {id}: the requested range is empty."));

                    (long n0, long n1) = AudioMixdown.SampleRange(tl, f0, f1);
                    AudioPlan? plan = AudioMixdown.PlanForClip(tl, clip, n0, n1);
                    if (plan == null)
                        return Task.FromResult<(List<Target>, string?)>(([], $"Clip {id} (\"{clip.Asset?.Name}\") makes no sound in that range (muted, no audio, or silent track)."));

                    list.Add(new Target($"clip {clip.Id} \"{clip.Asset?.Name}\"", clip.Id, plan, n0, n1, f0 / fps, cut));
                }
                return Task.FromResult((list, (string?)null));
            }

            int startFrame, endFrame;
            if (source == "in_out")
            {
                if (tl.WorkAreaIn is not int wIn || tl.WorkAreaOut is not int wOut || wOut <= wIn)
                    return Task.FromResult<(List<Target>, string?)>(([], "Timeline In / Out points are not set."));
                startFrame = startArg != null ? Math.Max(0, (int)Math.Round(startArg.Value * fps)) : wIn;
                endFrame = endArg != null ? Math.Max(startFrame + 1, (int)Math.Round(endArg.Value * fps)) : wOut;
            }
            else
            {
                int lastEnd = 0;
                foreach (TlClip c in tl.Clips)
                    lastEnd = Math.Max(lastEnd, c.End);
                startFrame = startArg != null ? Math.Max(0, (int)Math.Round(startArg.Value * fps)) : 0;
                endFrame = endArg != null ? Math.Max(startFrame + 1, (int)Math.Round(endArg.Value * fps)) : lastEnd;
            }

            if (endFrame <= startFrame)
                return Task.FromResult<(List<Target>, string?)>(([], "The timeline has no clips in that range."));

            bool truncated = endFrame - startFrame > maxFrames;
            if (truncated)
                endFrame = startFrame + maxFrames;

            (long s0, long s1) = AudioMixdown.SampleRange(tl, startFrame, endFrame);
            AudioPlan? mix = AudioMixdown.Plan(tl, s0, s1);
            if (mix == null)
                return Task.FromResult<(List<Target>, string?)>(([], "No audible audio clips in that range."));

            list.Add(new Target("timeline mix", null, mix, s0, s1, startFrame / fps, truncated));
            return Task.FromResult((list, (string?)null));
        });

        if (error != null)
            return McpResult.Error(error);

        // ---- background: render each target, save the full WAV, build the (smaller) wav for the client
        Directory.CreateDirectory(ListenFolder);
        PruneOldFiles(ListenFolder);

        var info = new JArray();
        var audioBlocks = new List<byte[]>();
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        int index = 0;

        foreach (Target t in targets)
        {
            ct.ThrowIfCancellationRequested();
            index++;

            string name = t.ClipId != null ? $"listen_{stamp}_clip{t.ClipId}.wav" : $"listen_{stamp}_{index}.wav";
            string savedPath = Path.Combine(ListenFolder, name);

            await Task.Run(() => AudioMixdown.WriteWav(t.Plan, t.N0, t.N1, savedPath, null, ct), ct);

            byte[] wav = await Task.Run(() => ToClientWav(savedPath, full), ct);
            audioBlocks.Add(wav);

            double durSec = (t.N1 - t.N0) / (double)SourceRate;
            var item = new JObject
            {
                ["what"] = t.Label,
                ["startSeconds"] = Math.Round(t.StartSec, 3),
                ["endSeconds"] = Math.Round(t.StartSec + durSec, 3),
                ["durationSeconds"] = Math.Round(durSec, 3),
                ["format"] = full ? "48 kHz stereo 16-bit WAV" : "16 kHz mono 16-bit WAV",
                ["savedFullQualityWav"] = savedPath,
            };
            if (t.ClipId != null)
                item["clipId"] = t.ClipId.Value;
            if (t.Truncated)
                item["note"] = $"Cut at max_seconds ({maxSec:0.#}s). Call again with start={Math.Round(t.StartSec + durSec, 3)} to hear the rest.";
            info.Add(item);
        }

        var header = new JObject { ["audio"] = info };
        McpResult result = McpResult.Text(header.ToString(Newtonsoft.Json.Formatting.Indented));
        foreach (byte[] wav in audioBlocks)
            result.AddAudio(wav);
        return result;
    }

    // ------------------------------------------------------------------ helpers

    private static List<int> ReadClipIds(JToken? token)
    {
        if (token != null && token.Type == JTokenType.String)
        {
            try { token = JToken.Parse((string)token!); }
            catch { /* a bare "12" or "12,13" falls through below */ }
        }

        var ids = new List<int>();
        if (token is JArray arr)
        {
            foreach (JToken t in arr)
            {
                if (int.TryParse(t.ToString(), out int id))
                    ids.Add(id);
            }
        }
        else if (token != null && token.Type is JTokenType.Integer or JTokenType.Float)
        {
            ids.Add((int)token);
        }
        else if (token != null && token.Type == JTokenType.String)
        {
            foreach (string part in ((string)token!).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (int.TryParse(part, out int id))
                    ids.Add(id);
            }
        }
        return ids.Distinct().ToList();
    }

    /// <summary>The mixdown file as the client gets it: untouched for "full"; for "speech" averaged to mono and decimated 48k -> 16k (3:1, a box filter).</summary>
    private static byte[] ToClientWav(string path, bool full)
    {
        byte[] src = File.ReadAllBytes(path);
        if (full)
            return src;

        int frames = (src.Length - HeaderBytes) / 4;      // 16-bit stereo = 4 bytes per frame
        int outFrames = frames / 3;
        byte[] dst = new byte[HeaderBytes + outFrames * 2];
        WriteMonoHeader(dst, outFrames, 16000);

        for (int i = 0; i < outFrames; i++)
        {
            int sum = 0;
            for (int k = 0; k < 3; k++)
            {
                int o = HeaderBytes + (i * 3 + k) * 4;
                sum += (short)(src[o] | (src[o + 1] << 8));
                sum += (short)(src[o + 2] | (src[o + 3] << 8));
            }
            short v = (short)(sum / 6);
            dst[HeaderBytes + i * 2] = (byte)(v & 0xFF);
            dst[HeaderBytes + i * 2 + 1] = (byte)((v >> 8) & 0xFF);
        }
        return dst;
    }

    private static void WriteMonoHeader(byte[] d, int frames, int rate)
    {
        int dataBytes = frames * 2;
        void Put(int at, string s) { for (int i = 0; i < s.Length; i++) d[at + i] = (byte)s[i]; }
        void U32(int at, uint v) { d[at] = (byte)v; d[at + 1] = (byte)(v >> 8); d[at + 2] = (byte)(v >> 16); d[at + 3] = (byte)(v >> 24); }
        void U16(int at, ushort v) { d[at] = (byte)v; d[at + 1] = (byte)(v >> 8); }

        Put(0, "RIFF"); U32(4, (uint)(36 + dataBytes)); Put(8, "WAVE");
        Put(12, "fmt "); U32(16, 16); U16(20, 1); U16(22, 1);
        U32(24, (uint)rate); U32(28, (uint)(rate * 2)); U16(32, 2); U16(34, 16);
        Put(36, "data"); U32(40, (uint)dataBytes);
    }

    /// <summary>The saved WAVs are scratch copies: keep the folder from growing forever.</summary>
    private static void PruneOldFiles(string folder)
    {
        try
        {
            foreach (string f in Directory.EnumerateFiles(folder, "listen_*.wav"))
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > TimeSpan.FromHours(24))
                    File.Delete(f);
            }
        }
        catch (Exception)
        {
            // not worth failing a listen over
        }
    }
}
