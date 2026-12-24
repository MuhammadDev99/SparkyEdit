namespace SparkyEdit.TranscribePanel;

using SparkyEdit.TtsPanel;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// An audio file is transcribed once per engine: the whole file goes to the model the first time, and every later request
/// (any stretch of it, after any cut, in any project) is sliced out of the saved result.
/// </summary>
internal static class SpeechTranscriptCache
{
    private static readonly SemaphoreSlim Gate = new(1, 1); // two callers never transcribe the same file at once

    public static async Task<TranscribeResponse> GetAsync(
        string engine, TranscribeRequest request,
        Func<TranscribeRequest, CancellationToken, Task<TranscribeResponse>> model, CancellationToken ct)
    {
        var file = new FileInfo(request.AudioPath);
        // Temporary mixdowns are new files every time: nothing to remember
        if (!file.Exists || file.FullName.StartsWith(Path.GetFullPath(AiPanelUi.WorkTempFolder()), StringComparison.Ordinal))
            return await model(request, ct);

        double from = request.SourceStartSec;
        double to = request.DurationSec > 0 ? from + request.DurationSec : double.MaxValue;
        string id = $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{engine}|{request.SeparateSpeakers}";
        string name = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(id)));
        string cache = Path.Combine(SparkyEdit.Features.SparkyPaths.DefaultProjectsRoot, "TranscriptCache", name + ".json");

        await Gate.WaitAsync(ct);
        try
        {
            if (File.Exists(cache) && JsonSerializer.Deserialize<TranscribeResponse>(await File.ReadAllTextAsync(cache, ct)) is { } saved)
                return Slice(saved, from, to);

            // A stretch the app already transcribed and saved with the project is used as it is
            if (engine == "qwen" && !request.SeparateSpeakers && request.DurationSec > 0
                && TranscriptStore.FindSource(request.AudioPath) is { Fps: > 0 } old
                && (old.Covered ?? []).Any(s => s.Start / old.Fps <= from + 0.05 && s.End / old.Fps >= to - 0.05))
                return Slice(TranscriptStore.ToResponse(old), from, to);

            TranscribeResponse whole = await model(new TranscribeRequest
            {
                AudioPath = request.AudioPath,
                Language = request.Language,
                SeparateSpeakers = request.SeparateSpeakers,
            }, ct);
            if (!whole.Ok)
                return whole;

            Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
            await File.WriteAllTextAsync(cache + ".tmp", JsonSerializer.Serialize(whole), ct);
            File.Move(cache + ".tmp", cache, overwrite: true);
            return Slice(whole, from, to);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>The words and pauses between two times of the file, with times counted from <paramref name="from"/>.</summary>
    private static TranscribeResponse Slice(TranscribeResponse whole, double from, double to)
    {
        bool Inside(double a, double b) => (a + b) / 2 >= from && (a + b) / 2 < to;
        var speakers = new List<TranscribedSpeaker>();
        foreach (TranscribedSpeaker spk in whole.Speakers)
        {
            List<TranscribedWord> words = [.. spk.Words.Where(w => Inside(w.StartSec, w.EndSec)).Select(w =>
                new TranscribedWord { Word = w.Word, StartSec = Math.Max(0, w.StartSec - from), EndSec = Math.Min(to, w.EndSec) - from })];
            speakers.Add(new TranscribedSpeaker
            {
                Speaker = spk.Speaker,
                Language = spk.Language,
                Text = string.Join(" ", words.Select(w => w.Word.Trim())),
                Words = words,
                Gaps = [.. spk.Gaps.Where(g => Inside(g.StartSec, g.EndSec)).Select(g =>
                    new TranscribedGap { StartSec = Math.Max(0, g.StartSec - from), EndSec = Math.Min(to, g.EndSec) - from, SoundSec = g.SoundSec })],
            });
        }
        return new TranscribeResponse { Ok = true, DurationSec = Math.Max(0, Math.Min(to, whole.DurationSec) - from), Speakers = speakers };
    }
}
