namespace SparkyEdit.TranscribePanel;

using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TtsPanel;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using TlClip = SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>One caption line (a group of words) of one speaker. Times are seconds from the start of the transcribed range.</summary>
internal sealed record TranscriptCue(int Speaker, double StartSec, double EndSec, string Text)
{
    /// <summary>
    /// The words of the cue with their own timing (same seconds as <see cref="StartSec"/>), when the cue was made from the word-level result: what Word Sync follows on the Text clips made from it.
    /// Null for a cue the user wrote or edited by hand. Not part of what makes two cues equal (the text and times already say it).
    /// </summary>
    public IReadOnlyList<TranscribedWord>? Words { get; init; }

    public bool Equals(TranscriptCue? other) =>
        other is not null && Speaker == other.Speaker && StartSec.Equals(other.StartSec) && EndSec.Equals(other.EndSec) && string.Equals(Text, other.Text, StringComparison.Ordinal);

    public override int GetHashCode() => HashCode.Combine(Speaker, StartSec, EndSec, Text);
}

/// <summary>
/// What is saved next to the project for one transcribed audio clip (<c>clip{id}_{name}.transcript.json</c>, beside the
/// <c>clip{id}_{name}.srt</c>). It holds the word-level result of the model, so the captions can be rebuilt (any grouping, new
/// Text clips, a fresh SRT) without loading the AI model, plus enough about the clip to tell later whether it still matches.
/// </summary>
internal sealed class StoredTranscript
{
    [JsonPropertyName("version")]
    public int Version { get; init; } = 1;

    /// <summary>Id of the timeline clip the transcript was made for (0 = a timeline range, not a clip).</summary>
    [JsonPropertyName("clip_id")]
    public int ClipId { get; init; }

    [JsonPropertyName("clip_name")]
    public string ClipName { get; init; } = string.Empty;

    [JsonPropertyName("asset_id")]
    public int? AssetId { get; init; }

    /// <summary>Source file of the audio asset (used to tell that the clip still plays the same audio).</summary>
    [JsonPropertyName("asset_path")]
    public string? AssetPath { get; init; }

    /// <summary>First frame of the media the clip plays, its length in timeline frames and its speed: if one changes the transcript no longer lines up with the clip.</summary>
    [JsonPropertyName("source_in_frame")]
    public int SourceInFrame { get; init; }

    [JsonPropertyName("duration_frames")]
    public int DurationFrames { get; init; }

    [JsonPropertyName("speed")]
    public double Speed { get; init; } = 1.0;

    /// <summary>The clip played its audio backwards when it was transcribed (the words of a reversed clip cannot be cut out for a trimmed clip).</summary>
    [JsonPropertyName("reversed")]
    public bool Reversed { get; init; }

    [JsonPropertyName("fps")]
    public double Fps { get; init; } = 30.0;

    /// <summary>Where the clip started on the timeline when it was transcribed (informational; moving the clip does not invalidate anything).</summary>
    [JsonPropertyName("timeline_start_frame")]
    public int TimelineStartFrame { get; init; }

    [JsonPropertyName("language_requested")]
    public string LanguageRequested { get; init; } = "auto";

    [JsonPropertyName("separate_speakers")]
    public bool SeparateSpeakers { get; init; }

    [JsonPropertyName("transcribed_at_utc")]
    public string TranscribedAtUtc { get; init; } = string.Empty;

    [JsonPropertyName("duration_sec")]
    public double DurationSec { get; init; }

    /// <summary>File name (no folder) of the SRT written with this transcript.</summary>
    [JsonPropertyName("srt_file")]
    public string SrtFile { get; init; } = string.Empty;

    [JsonPropertyName("speakers")]
    public List<TranscribedSpeaker> Speakers { get; init; } = [];

    /// <summary>
    /// Set once the captions were edited by hand: these lines then replace the grouping of the words (SRT, preview and Text clips use them).
    /// Null = the captions are still the plain result of the model.
    /// </summary>
    [JsonPropertyName("edited_cues")]
    public List<StoredCue>? EditedCues { get; set; }

    /// <summary>
    /// The words after the captions were edited by hand: the model's words with the edits applied, one entry per word with its own timing.
    /// <see cref="Speakers"/> stays the untouched result of the model. Null = no edits.
    /// </summary>
    [JsonPropertyName("edited_speakers")]
    public List<TranscribedSpeaker>? EditedSpeakers { get; set; }

    /// <summary>
    /// Only for the transcript of a whole audio FILE (see <see cref="TranscriptStore"/>): the stretches of the file that were really transcribed, in frames.
    /// Null for the transcript of a clip, a timeline range or an older save.
    /// </summary>
    [JsonPropertyName("covered")]
    public List<StoredSpan>? Covered { get; set; }

    /// <summary>
    /// Set on the view of ONE clip cut out of the transcript of its audio file (never saved on its own): the words of the clip, times from the clip's start.
    /// Edits made to it are written back into <see cref="Parent"/>, the one saved transcript of the file.
    /// </summary>
    [JsonIgnore]
    public StoredTranscript? Parent { get; init; }

    /// <summary>Where the view starts in <see cref="Parent"/> and how long it is, in seconds of the audio file.</summary>
    [JsonIgnore]
    public double WindowStartSec { get; init; }

    [JsonIgnore]
    public double WindowLengthSec { get; init; }

    /// <summary>The transcript of a whole audio file (not of a clip, not of a timeline range).</summary>
    [JsonIgnore]
    public bool IsSource => Parent == null && ClipId == 0 && Covered != null && !string.IsNullOrEmpty(AssetPath);

    [JsonIgnore]
    public string? JsonPath { get; set; }

    [JsonIgnore]
    public string? SrtPath { get; set; }

    [JsonIgnore]
    public int WordCount => Speakers.Sum(s => s.Words.Count);
}

/// <summary>A stretch of an audio file, in frames from its start.</summary>
internal sealed class StoredSpan
{
    [JsonPropertyName("start")]
    public int Start { get; init; }

    [JsonPropertyName("end")]
    public int End { get; init; }
}

/// <summary>One caption line as saved in the metadata once the captions were edited (in the caption editor or in the SRT file).</summary>
internal sealed class StoredCue
{
    [JsonPropertyName("speaker")]
    public int Speaker { get; init; } = 1;

    [JsonPropertyName("start_sec")]
    public double StartSec { get; init; }

    [JsonPropertyName("end_sec")]
    public double EndSec { get; init; }

    [JsonPropertyName("text")]
    public string Text { get; init; } = string.Empty;
}

internal enum TranscriptMatch
{
    /// <summary>Nothing saved for this clip.</summary>
    None,

    /// <summary>Saved, and the clip still plays the same audio range at the same speed.</summary>
    Current,

    /// <summary>Saved, but the clip was trimmed / re-timed / re-pointed since (the saved timings would not line up).</summary>
    Stale,
}

internal readonly record struct TranscriptLookup(TranscriptMatch Match, StoredTranscript? Transcript);

/// <summary>
/// Saves and finds transcripts. One SRT + one metadata file per audio clip, in <c>&lt;project folder&gt;/Transcripts</c>
/// (or <c>Documents/SparkyEdit/Transcripts</c> while the project is unsaved). Clip ids are saved with the project, so the
/// file name carries the id and a selected clip finds its transcript without running any model.
/// </summary>
internal static class TranscriptStore
{
    private const string FolderName = "Transcripts";
    private const string JsonSuffix = ".transcript.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // The last parsed file per path, so selecting the same clip again (the panel refreshes on every edit) does not re-read the JSON
    private static readonly ConcurrentDictionary<string, (DateTime Stamp, StoredTranscript Value)> Cache = new(StringComparer.OrdinalIgnoreCase);

    // Saving is also done off the UI thread (reusing a transcript after a cut), so two saves never write the same files at once
    private static readonly object WriteLock = new();

    public static string Folder => AiPanelUi.ProjectSubfolder(FolderName);

    /// <summary>Raised after a transcript was saved, edited or deleted (the Assets panel keeps its SRT cards in step, the Transcribe panel reloads).</summary>
    public static event Action? Changed;

    private static IEnumerable<string> SearchFolders()
    {
        string primary = Folder;
        yield return primary;

        // A project that was transcribed before its first save keeps its transcripts here
        string fallback = Path.Combine(SparkyEdit.Features.SparkyPaths.DefaultProjectsRoot, FolderName);
        if (!string.Equals(Path.GetFullPath(primary), Path.GetFullPath(fallback), StringComparison.OrdinalIgnoreCase))
            yield return fallback;
    }

    // ------------------------------------------------------------------ the clip's identity

    public static string AssetPathOf(TlClip clip) => (clip.Asset as AudioAsset)?.SourcePath ?? clip.Asset?.Name ?? string.Empty;

    private static bool SamePath(string? a, string? b) =>
        string.Equals(a ?? string.Empty, b ?? string.Empty, StringComparison.OrdinalIgnoreCase);

    private static TranscriptMatch Compare(StoredTranscript t, TlClip clip)
    {
        if (!SamePath(t.AssetPath, AssetPathOf(clip)))
            return TranscriptMatch.None; // a clip id from another project / another audio file: not this clip's transcript

        bool same = t.SourceInFrame == clip.SourceIn
            && t.DurationFrames == clip.Duration
            && Math.Abs(t.Speed - clip.Speed) < 1e-6;
        return same ? TranscriptMatch.Current : TranscriptMatch.Stale;
    }

    // ------------------------------------------------------------------ find

    public static TranscriptLookup Find(TlClip clip)
    {
        // The words of a clip come out of the one transcript of its audio file
        if (WindowFor(Snap(clip)) is { } window)
            return new TranscriptLookup(TranscriptMatch.Current, window);

        // Older projects: a transcript of its own for the clip
        foreach (string folder in SearchFolders())
        {
            StoredTranscript? t = ReadForClip(folder, clip.Id);
            if (t == null)
                continue;
            TranscriptMatch m = Compare(t, clip);
            if (m != TranscriptMatch.None)
                return new TranscriptLookup(m, t);
        }
        return new TranscriptLookup(TranscriptMatch.None, null);
    }

    // ------------------------------------------------------------------ one transcript per audio file

    // The captions of an audio FILE are one transcript and one SRT (source_<name>_<hash>), however many pieces of it are on the timeline and however many times it was
    // transcribed: its times are seconds from the start of the file and Covered says which stretches were really transcribed. A clip gets a "window" on it on demand (the words
    // inside the clip, times from the clip's start), so cutting, trimming or splitting a clip needs neither the model nor a new file, and an edit is made once for every piece.

    private static string SourceKey(string assetPath)
    {
        byte[] hash = System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(assetPath.Trim().Replace('\\', '/').ToLowerInvariant()));
        return Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
    }

    private static string SourceStem(string assetPath, string name) =>
        $"source_{SparkyEdit.Features.SparkyPaths.SanitizeName(Path.GetFileNameWithoutExtension(name))}_{SourceKey(assetPath)}";

    /// <summary>The transcript of the whole audio file, or null when none was made.</summary>
    internal static StoredTranscript? FindSource(string? assetPath)
    {
        if (string.IsNullOrWhiteSpace(assetPath))
            return null;
        MigrateLegacy();
        string key = SourceKey(assetPath);
        foreach (string folder in SearchFolders())
        {
            try
            {
                if (!Directory.Exists(folder))
                    continue;
                foreach (string path in Directory.EnumerateFiles(folder, $"source_*_{key}{JsonSuffix}"))
                {
                    StoredTranscript? t = Read(path);
                    if (t != null && t.Covered != null && SamePath(t.AssetPath, assetPath))
                        return t;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return null;
    }

    /// <summary>A clip whose words can be cut out of a transcript of its file: plain speed, not reversed, playing a real file.</summary>
    private static bool Eligible(ClipSnap c) =>
        !string.IsNullOrEmpty(c.AssetPath) && Path.IsPathRooted(c.AssetPath) && !c.Reversed && Math.Abs(c.Speed - 1.0) < 1e-6 && c.Duration > 0;

    private static bool SourceCovers(StoredTranscript source, int fromFrame, int toFrame)
    {
        const double Tolerance = 1.5; // frames: the rounding of a cut
        foreach (StoredSpan span in source.Covered ?? [])
        {
            if (fromFrame >= span.Start - Tolerance && toFrame <= span.End + Tolerance)
                return true;
        }
        return false;
    }

    private static List<StoredSpan> MergeSpans(IEnumerable<StoredSpan> spans)
    {
        var result = new List<StoredSpan>();
        foreach (StoredSpan s in spans.OrderBy(x => x.Start))
        {
            if (result.Count > 0 && s.Start <= result[^1].End + 1)
                result[^1] = new StoredSpan { Start = result[^1].Start, End = Math.Max(result[^1].End, s.End) };
            else
                result.Add(new StoredSpan { Start = s.Start, End = s.End });
        }
        return result;
    }

    /// <summary>The view of one clip on the transcript of its file, or null when the file has no transcript that covers the clip.</summary>
    internal static StoredTranscript? WindowFor(ClipSnap clip)
    {
        if (!Eligible(clip))
            return null;
        StoredTranscript? source = FindSource(clip.AssetPath);
        if (source == null || source.Fps <= 0 || !SourceCovers(source, clip.SourceIn, clip.SourceOut))
            return null;
        return Window(source, clip);
    }

    /// <summary>
    /// A clip was cut / trimmed / split out of audio that is already transcribed: its words come from the transcript of the file (nothing is read, written or run through the model).
    /// Null when no saved transcript covers the clip.
    /// </summary>
    public static StoredTranscript? TryReuse(ClipSnap clip) => WindowFor(clip);

    /// <summary>The view of <paramref name="clip"/> on <paramref name="source"/>: its words with times from the clip's start. The clip's own captions are never a file.</summary>
    internal static StoredTranscript CutFromSource(StoredTranscript source, ClipSnap clip) => Window(source, clip);

    private static StoredTranscript Window(StoredTranscript source, ClipSnap clip)
    {
        double fps = source.Fps > 0 ? source.Fps : 30.0;
        double start = (clip.SourceIn - source.SourceInFrame) / fps;
        double length = clip.Duration / fps;
        return new StoredTranscript
        {
            ClipId = clip.Id,
            ClipName = clip.Name,
            AssetId = clip.AssetId,
            AssetPath = clip.AssetPath,
            SourceInFrame = clip.SourceIn,
            DurationFrames = clip.Duration,
            Speed = 1.0,
            Fps = fps,
            TimelineStartFrame = clip.Start,
            LanguageRequested = source.LanguageRequested,
            SeparateSpeakers = source.SeparateSpeakers,
            TranscribedAtUtc = source.TranscribedAtUtc,
            DurationSec = length,
            SrtFile = source.SrtFile,
            Speakers = CutSpeakers(source.Speakers, start, length),
            Parent = source,
            WindowStartSec = start,
            WindowLengthSec = length,
            JsonPath = source.JsonPath,
            SrtPath = source.SrtPath,
        };
    }

    /// <summary>Tells two open transcripts apart: the views of different clips of one file share the file's paths.</summary>
    internal static string KeyOf(StoredTranscript? t) =>
        t == null ? string.Empty : t.Parent != null ? $"{t.JsonPath}#{t.ClipId}" : t.JsonPath ?? string.Empty;

    private static List<TranscribedSpeaker> CutSpeakers(List<TranscribedSpeaker> speakers, double start, double length)
    {
        var result = new List<TranscribedSpeaker>();
        foreach (TranscribedSpeaker spk in speakers)
        {
            var words = new List<TranscribedWord>();
            foreach (TranscribedWord w in spk.Words)
            {
                double mid = (w.StartSec + w.EndSec) / 2.0;
                if (mid < start || mid >= start + length)
                    continue;
                words.Add(new TranscribedWord
                {
                    Word = w.Word,
                    StartSec = Math.Max(0.0, w.StartSec - start),
                    EndSec = Math.Min(length, w.EndSec - start),
                });
            }

            if (words.Count == 0)
                continue;
            result.Add(new TranscribedSpeaker
            {
                Speaker = spk.Speaker,
                Language = spk.Language,
                Text = words.Count == spk.Words.Count ? spk.Text : string.Join(" ", words.Select(w => w.Word.Trim())),
                Words = words,
            });
        }
        return result;
    }

    private static bool InWindow(TranscriptCue c, double start, double length)
    {
        double mid = (c.StartSec + c.EndSec) / 2.0;
        return mid >= start && mid < start + length;
    }

    private static IReadOnlyList<TranscribedWord>? ShiftWords(IReadOnlyList<TranscribedWord>? words, double by) =>
        words?.Select(w => new TranscribedWord { Word = w.Word, StartSec = Math.Max(0.0, w.StartSec + by), EndSec = Math.Max(0.0, w.EndSec + by) }).ToList();

    /// <summary>The cues inside a stretch, with times from its start.</summary>
    private static List<TranscriptCue> CutCues(List<TranscriptCue> cues, double start, double length)
    {
        var result = new List<TranscriptCue>();
        foreach (TranscriptCue c in cues)
        {
            if (!InWindow(c, start, length))
                continue;
            double s = Math.Max(0.0, c.StartSec - start);
            double e = Math.Min(length, Math.Max(s, c.EndSec - start));
            result.Add(new TranscriptCue(c.Speaker, s, e, c.Text) { Words = ShiftWords(c.Words, -start) });
        }
        return result;
    }

    private static List<TranscriptCue> ShiftCues(IEnumerable<TranscriptCue> cues, double by) =>
        [.. cues.Select(c => new TranscriptCue(c.Speaker, c.StartSec + by, c.EndSec + by, c.Text) { Words = ShiftWords(c.Words, by) })];

    private static bool SameCues(List<TranscriptCue> a, List<TranscriptCue> b)
    {
        if (a.Count != b.Count)
            return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Speaker != b[i].Speaker || Math.Abs(a[i].StartSec - b[i].StartSec) > 0.002 || Math.Abs(a[i].EndSec - b[i].EndSec) > 0.002
                || !string.Equals(a[i].Text.Trim(), b[i].Text.Trim(), StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    /// <summary>New words of a stretch of the file go in; the words that were in that stretch before are replaced. Per speaker, in time order.</summary>
    private static List<TranscribedSpeaker> MergeWords(List<TranscribedSpeaker>? before, List<TranscribedSpeaker> added, double from, double to)
    {
        var result = new List<TranscribedSpeaker>();
        IEnumerable<int> ids = (before ?? []).Select(s => s.Speaker).Union(added.Select(s => s.Speaker)).Distinct().OrderBy(i => i);
        foreach (int id in ids)
        {
            TranscribedSpeaker? old = before?.FirstOrDefault(s => s.Speaker == id);
            TranscribedSpeaker? add = added.FirstOrDefault(s => s.Speaker == id);

            var words = new List<TranscribedWord>();
            if (old != null)
                words.AddRange(old.Words.Where(w => { double mid = (w.StartSec + w.EndSec) / 2.0; return mid < from || mid >= to; }));
            if (add != null)
                words.AddRange(add.Words);
            words.Sort((x, y) => x.StartSec.CompareTo(y.StartSec));

            string text = words.Count > 0 ? string.Join(" ", words.Select(w => w.Word.Trim())) : add?.Text ?? old?.Text ?? string.Empty;
            if (words.Count == 0 && string.IsNullOrWhiteSpace(text))
                continue;
            result.Add(new TranscribedSpeaker
            {
                Speaker = id,
                Language = add?.Language ?? old?.Language ?? string.Empty,
                Text = text,
                Words = words,
            });
        }
        return result;
    }

    /// <summary>
    /// Puts a transcribed stretch of an audio file into the ONE transcript of that file (made when there is none yet): the words of the stretch replace what was there, the
    /// stretch is added to <see cref="StoredTranscript.Covered"/>, hand-made captions elsewhere are kept. Times in <paramref name="resp"/> are seconds from <paramref name="startFrame"/>.
    /// </summary>
    public static StoredTranscript SaveSourceRange(string assetPath, int? assetId, string name, int startFrame, int durationFrames, double fps, string language, bool separateSpeakers, TranscribeResponse resp)
    {
        lock (WriteLock)
        {
            StoredTranscript? old = FindSource(assetPath);
            double from = startFrame / fps;
            double to = (startFrame + durationFrames) / fps;

            // the new words, in seconds from the start of the file
            List<TranscribedSpeaker> fresh = [.. resp.Speakers.Select(spk => new TranscribedSpeaker
            {
                Speaker = spk.Speaker,
                Language = spk.Language,
                Text = spk.Text,
                Words = [.. spk.Words.Select(w => new TranscribedWord { Word = w.Word, StartSec = Math.Round(w.StartSec + from, 3), EndSec = Math.Round(w.EndSec + from, 3) })],
            })];

            List<TranscribedSpeaker> speakers = MergeWords(old?.Speakers, fresh, from, to);

            // Captions the user edited by hand stay; the new stretch gets the plain captions of its words
            List<StoredCue>? editedCues = null;
            List<TranscribedSpeaker>? editedSpeakers = null;
            List<TranscriptCue>? oldEdited = old == null ? null : EffectiveCues(old);
            if (old != null && oldEdited != null)
            {
                List<TranscriptCue> cues = [.. oldEdited.Where(c => !InWindow(c, from, to - from))];
                foreach (TranscribedSpeaker spk in fresh)
                    cues.AddRange(BuildCues(spk, groupingMode: 2, to));
                editedCues = [.. cues.OrderBy(c => c.StartSec).ThenBy(c => c.Speaker).Select(c => new StoredCue { Speaker = c.Speaker, StartSec = Math.Round(c.StartSec, 3), EndSec = Math.Round(c.EndSec, 3), Text = c.Text })];
                editedSpeakers = MergeWords(EffectiveSpeakers(old), fresh, from, to);
            }

            string stem = old != null ? Path.GetFileNameWithoutExtension(old.SrtFile) : SourceStem(assetPath, name);
            string folder = old?.JsonPath != null && Path.GetDirectoryName(old.JsonPath) is { Length: > 0 } dir ? dir : Folder;

            var meta = new StoredTranscript
            {
                ClipId = 0,
                ClipName = old?.ClipName ?? name,
                AssetId = assetId ?? old?.AssetId,
                AssetPath = assetPath,
                SourceInFrame = 0,
                DurationFrames = Math.Max(old?.DurationFrames ?? 0, startFrame + durationFrames),
                Speed = 1.0,
                Fps = fps,
                LanguageRequested = language,
                SeparateSpeakers = separateSpeakers,
                TranscribedAtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                DurationSec = Math.Max(old?.DurationSec ?? 0.0, to),
                SrtFile = stem + ".srt",
                Speakers = speakers,
                Covered = MergeSpans([.. old?.Covered ?? [], new StoredSpan { Start = startFrame, End = startFrame + durationFrames }]),
                EditedCues = editedCues,
                EditedSpeakers = editedSpeakers,
            };

            Write(folder, stem, meta, replaceClipId: null);
            RemoveClipTranscriptsCoveredBy(meta);
            return meta;
        }
    }

    /// <summary>Transcripts of single clips that an older version saved: the file's transcript replaces them (unless the user edited them by hand).</summary>
    private static void RemoveClipTranscriptsCoveredBy(StoredTranscript source)
    {
        bool removed = false;
        foreach (StoredTranscript t in List())
        {
            if (t.ClipId <= 0 || t.JsonPath == null || t.Reversed || Math.Abs(t.Speed - 1.0) > 1e-6 || !SamePath(t.AssetPath, source.AssetPath))
                continue;
            if (EffectiveCues(t) != null || !SourceCovers(source, t.SourceInFrame, t.SourceInFrame + t.DurationFrames))
                continue;
            try
            {
                if (File.Exists(t.JsonPath))
                    File.Delete(t.JsonPath);
                if (t.SrtPath != null && File.Exists(t.SrtPath))
                    File.Delete(t.SrtPath);
                removed = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
            Cache.TryRemove(t.JsonPath, out _);
        }
        if (removed)
            RaiseChanged();
    }

    // ------------------------------------------------------------------ older projects: one transcript per clip

    private static readonly HashSet<string> MigratedFolders = new(StringComparer.OrdinalIgnoreCase);
    private static int _quiet;

    /// <summary>Raises <see cref="Changed"/> unless a bulk change is running (it raises it once when it is done).</summary>
    private static void RaiseChanged()
    {
        if (Volatile.Read(ref _quiet) == 0)
            Changed?.Invoke();
    }

    /// <summary>
    /// Older versions saved one transcript (and one SRT) per clip. The first time a folder is looked at, every such transcript of a clip that plays a real audio file at plain speed is folded
    /// into the one transcript of that file (its words, and the captions the user edited by hand), and its own files are removed. Clips that are reversed or have a speed change keep theirs.
    /// </summary>
    private static void MigrateLegacy()
    {
        var todo = new List<string>();
        lock (MigratedFolders)
        {
            foreach (string folder in SearchFolders())
            {
                if (MigratedFolders.Add(Path.GetFullPath(folder)))
                    todo.Add(folder);
            }
        }

        foreach (string folder in todo)
        {
            try
            {
                MigrateFolder(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }
    }

    private static void MigrateFolder(string folder)
    {
        if (!Directory.Exists(folder))
            return;

        var legacy = new List<StoredTranscript>();
        foreach (string path in Directory.EnumerateFiles(folder, "clip*" + JsonSuffix))
        {
            StoredTranscript? t = Read(path);
            if (t != null && t.ClipId > 0 && t.Covered == null && !t.Reversed && Math.Abs(t.Speed - 1.0) < 1e-6 && t.DurationFrames > 0 && t.Fps > 0
                && !string.IsNullOrEmpty(t.AssetPath) && Path.IsPathRooted(t.AssetPath))
                legacy.Add(t);
        }
        if (legacy.Count == 0)
            return;

        Interlocked.Increment(ref _quiet);
        try
        {
            lock (WriteLock)
            {
                // Plain ones first, hand-edited ones last: where two of them overlap, the hand-made captions win
                foreach (StoredTranscript t in legacy.OrderBy(x => EffectiveCues(x) != null).ThenBy(x => x.TranscribedAtUtc, StringComparer.Ordinal))
                {
                    try
                    {
                        MigrateOne(t);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _quiet);
        }
        Changed?.Invoke();
    }

    private static void MigrateOne(StoredTranscript t)
    {
        if (t.JsonPath == null || !File.Exists(t.JsonPath))
            return; // an earlier one already covered it and removed it

        List<TranscriptCue>? edited = EffectiveCues(t);
        var resp = new TranscribeResponse { Ok = true, DurationSec = t.DurationSec, Speakers = t.Speakers };
        StoredTranscript source = SaveSourceRange(t.AssetPath!, t.AssetId, t.ClipName, t.SourceInFrame, t.DurationFrames, t.Fps, t.LanguageRequested, t.SeparateSpeakers, resp);

        if (edited == null)
            return; // a plain transcript was removed by SaveSourceRange (it is covered now)

        // The captions edited by hand go into the file's transcript at the clip's place; only then are the clip's own files removed
        var snap = new ClipSnap(t.ClipId, t.ClipName, t.AssetId, t.AssetPath!, t.TimelineStartFrame, t.DurationFrames, t.SourceInFrame, t.SourceInFrame + t.DurationFrames, 1.0, false);
        SaveEdited(Window(source, snap), edited);
        try
        {
            if (File.Exists(t.JsonPath))
                File.Delete(t.JsonPath);
            if (t.SrtPath != null && File.Exists(t.SrtPath))
                File.Delete(t.SrtPath);
        }
        finally
        {
            Cache.TryRemove(t.JsonPath, out _);
        }
    }

    private static StoredTranscript? ReadForClip(string folder, int clipId)
    {
        try
        {
            if (!Directory.Exists(folder))
                return null;
            foreach (string path in Directory.EnumerateFiles(folder, $"clip{clipId}_*{JsonSuffix}"))
            {
                StoredTranscript? t = Read(path);
                if (t != null && t.ClipId == clipId)
                    return t;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    private static StoredTranscript? Read(string jsonPath)
    {
        try
        {
            DateTime stamp = File.GetLastWriteTimeUtc(jsonPath);
            if (Cache.TryGetValue(jsonPath, out var hit) && hit.Stamp == stamp)
                return hit.Value;

            StoredTranscript? t = JsonSerializer.Deserialize<StoredTranscript>(File.ReadAllText(jsonPath, Encoding.UTF8), JsonOptions);
            if (t == null)
                return null;

            t.JsonPath = jsonPath;
            string srt = Path.Combine(Path.GetDirectoryName(jsonPath) ?? string.Empty, t.SrtFile);
            t.SrtPath = File.Exists(srt) ? srt : null;
            Cache[jsonPath] = (stamp, t);
            return t;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null; // a damaged file counts as "no transcript": the user can simply transcribe again
        }
    }

    public static TranscribeResponse ToResponse(StoredTranscript t) => new()
    {
        Ok = true,
        DurationSec = t.DurationSec,
        Speakers = EffectiveSpeakers(t),
    };

    // ------------------------------------------------------------------ save

    /// <summary>What a transcript needs to know about a clip. A plain copy, so it can be used off the UI thread while the clip keeps changing.</summary>
    internal readonly record struct ClipSnap(int Id, string Name, int? AssetId, string AssetPath, int Start, int Duration, int SourceIn, int SourceOut, double Speed, bool Reversed);

    public static ClipSnap Snap(TlClip clip) => new(
        clip.Id, clip.Asset?.Name ?? clip.Type.ToString(), clip.Asset?.Id, AssetPathOf(clip),
        clip.Start, clip.Duration, clip.SourceIn, clip.SourceIn + (int)Math.Round(clip.Duration * clip.Speed), clip.Speed, clip.IsReversed);

    /// <summary>Saves the transcript of one clip (SRT + metadata), replacing what was saved for that clip before.</summary>
    public static StoredTranscript SaveForClip(TlClip clip, double fps, string language, bool separateSpeakers, TranscribeResponse resp) =>
        SaveForClip(Snap(clip), fps, language, separateSpeakers, resp);

    private static StoredTranscript SaveForClip(ClipSnap clip, double fps, string language, bool separateSpeakers, TranscribeResponse resp)
    {
        // A clip of a real audio file: its words go into the one transcript of that file (times in resp are from the clip's start)
        if (Eligible(clip))
        {
            StoredTranscript source = SaveSourceRange(clip.AssetPath, clip.AssetId, clip.Name, clip.SourceIn, clip.Duration, fps, language, separateSpeakers, resp);
            return Window(source, clip);
        }

        string name = clip.Name;
        string stem = $"clip{clip.Id}_{SparkyEdit.Features.SparkyPaths.SanitizeName(Path.GetFileNameWithoutExtension(name))}";

        var meta = new StoredTranscript
        {
            ClipId = clip.Id,
            ClipName = name,
            AssetId = clip.AssetId,
            AssetPath = clip.AssetPath,
            SourceInFrame = clip.SourceIn,
            DurationFrames = clip.Duration,
            Speed = clip.Speed,
            Reversed = clip.Reversed,
            Fps = fps,
            TimelineStartFrame = clip.Start,
            LanguageRequested = language,
            SeparateSpeakers = separateSpeakers,
            TranscribedAtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            DurationSec = resp.DurationSec,
            SrtFile = stem + ".srt",
            Speakers = resp.Speakers,
        };

        Write(Folder, stem, meta, replaceClipId: clip.Id);
        return meta;
    }

    /// <summary>Saves the transcript of a timeline range (In / Out or the full timeline): only an SRT and its words, not bound to any clip.</summary>
    public static StoredTranscript SaveForRange(string label, int startFrame, int endFrame, double fps, string language, bool separateSpeakers, TranscribeResponse resp)
    {
        string stem = $"range_{SparkyEdit.Features.SparkyPaths.SanitizeName(label)}_{startFrame}-{endFrame}";
        var meta = new StoredTranscript
        {
            ClipId = 0,
            ClipName = label,
            SourceInFrame = startFrame,
            DurationFrames = endFrame - startFrame,
            Fps = fps,
            TimelineStartFrame = startFrame,
            LanguageRequested = language,
            SeparateSpeakers = separateSpeakers,
            TranscribedAtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            DurationSec = resp.DurationSec,
            SrtFile = stem + ".srt",
            Speakers = resp.Speakers,
        };

        Write(Folder, stem, meta, replaceClipId: null);
        return meta;
    }

    private static void Write(string folder, string stem, StoredTranscript meta, int? replaceClipId)
    {
        lock (WriteLock)
        {
            Directory.CreateDirectory(folder);

            // One transcript per clip: drop the older files (a renamed asset changes the stem)
            if (replaceClipId is int id)
            {
                foreach (string old in Directory.EnumerateFiles(folder, $"clip{id}_*"))
                {
                    if (old.EndsWith(JsonSuffix, StringComparison.OrdinalIgnoreCase) || old.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(old); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    }
                }
            }

            string srtPath = Path.Combine(folder, stem + ".srt");
            string jsonPath = Path.Combine(folder, stem + JsonSuffix);

            // SRT first: the metadata only appears once the SRT it points at is on disk
            WriteAtomic(srtPath, BuildSrt(meta));
            WriteAtomic(jsonPath, JsonSerializer.Serialize(meta, JsonOptions));

            meta.SrtPath = srtPath;
            meta.JsonPath = jsonPath;
            Cache.TryRemove(jsonPath, out _);
        }
        RaiseChanged();
    }

    private static void WriteAtomic(string path, string text)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    // ------------------------------------------------------------------ SRT

    /// <summary>
    /// The SRT of a transcript: sentence-like lines (the "Sentences / lines" grouping), times relative to the start of the clip.
    /// With two separated speakers the lines are merged in time order and tagged <c>[S1]</c> / <c>[S2]</c>.
    /// </summary>
    public static string BuildSrt(StoredTranscript t)
    {
        List<TranscriptCue> cues = t.EditedCues != null ? ToCues(t.EditedCues) : WordCues(t);
        bool multi = cues.Select(c => c.Speaker).Distinct().Count() > 1;
        cues = [.. cues.OrderBy(c => c.StartSec).ThenBy(c => c.Speaker)];

        var sb = new StringBuilder();
        int n = 1;
        foreach (TranscriptCue c in cues)
        {
            if (string.IsNullOrWhiteSpace(c.Text))
                continue;
            double end = Math.Max(c.EndSec, c.StartSec + 0.2);
            sb.Append(n++.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
            sb.Append(SrtTime(c.StartSec)).Append(" --> ").Append(SrtTime(end)).Append("\r\n");
            if (multi)
                sb.Append("[S").Append(c.Speaker.ToString(CultureInfo.InvariantCulture)).Append("] ");
            sb.Append(c.Text.Trim()).Append("\r\n\r\n");
        }
        return sb.ToString();
    }

    /// <summary>The cues the model's words make (sentence-like lines of every speaker), in time order.</summary>
    private static List<TranscriptCue> WordCues(StoredTranscript t)
    {
        double fallbackEnd = Math.Max(0.2, t.DurationSec);
        var cues = new List<TranscriptCue>();
        foreach (TranscribedSpeaker spk in t.Speakers)
            cues.AddRange(BuildCues(spk, groupingMode: 2, fallbackEnd));
        return [.. cues.OrderBy(c => c.StartSec).ThenBy(c => c.Speaker)];
    }

    private static List<TranscriptCue> ToCues(List<StoredCue> list) =>
        [.. list.Select(c => new TranscriptCue(c.Speaker, c.StartSec, c.EndSec, c.Text))];

    // ------------------------------------------------------------------ edited captions

    /// <summary>
    /// The captions the user made by hand, or null while they are still the plain result of the model. An SRT that was changed
    /// outside the app (text editor, subtitle tool) is noticed too: a file newer than the metadata counts as the user's edit.
    /// </summary>
    public static List<TranscriptCue>? EffectiveCues(StoredTranscript t)
    {
        // The view of a clip: the captions of the file that fall inside the clip
        if (t.Parent != null)
        {
            List<TranscriptCue>? whole = EffectiveCues(t.Parent);
            return whole == null ? null : CutCues(whole, t.WindowStartSec, t.WindowLengthSec);
        }

        try
        {
            if (SrtChangedOutside(t))
            {
                List<TranscriptCue> fromFile = ParseSrt(File.ReadAllText(t.SrtPath!, Encoding.UTF8));
                if (fromFile.Count > 0)
                    return fromFile;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return t.EditedCues != null ? ToCues(t.EditedCues) : null;
    }

    /// <summary>The SRT file is newer than the metadata: it was changed outside the app.</summary>
    private static bool SrtChangedOutside(StoredTranscript t)
    {
        try
        {
            return t.SrtPath != null && t.JsonPath != null && File.Exists(t.SrtPath) && File.Exists(t.JsonPath)
                && File.GetLastWriteTimeUtc(t.SrtPath) > File.GetLastWriteTimeUtc(t.JsonPath).AddSeconds(2);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>What the caption editor starts from: the edited captions, else the lines of the SRT the model's words make.</summary>
    public static List<TranscriptCue> CuesForEditing(StoredTranscript t) => EffectiveCues(t) ?? WordCues(t);

    public static bool IsEdited(StoredTranscript t) => EffectiveCues(t) != null;

    /// <summary>Reads the SRT file as it is on disk right now (the editor's "Reload from file").</summary>
    public static List<TranscriptCue>? ReadSrtFile(StoredTranscript t)
    {
        if (t.Parent != null)
        {
            List<TranscriptCue>? whole = ReadSrtFile(t.Parent);
            return whole == null ? null : CutCues(whole, t.WindowStartSec, t.WindowLengthSec);
        }

        try
        {
            if (t.SrtPath != null && File.Exists(t.SrtPath))
                return ParseSrt(File.ReadAllText(t.SrtPath, Encoding.UTF8));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    // ------------------------------------------------------------------ word level of edited captions

    /// <summary>
    /// The words of the transcript as they stand now. While the captions are the plain model result these are the model's words; once the captions
    /// were edited they are the model's words with the edits applied (changed text, moved or re-timed lines), still one entry per word with its own
    /// start / end. The model's own words (<see cref="StoredTranscript.Speakers"/>) are never overwritten, so "Back to AI result" loses nothing.
    /// </summary>
    public static List<TranscribedSpeaker> EffectiveSpeakers(StoredTranscript t)
    {
        if (t.Parent != null)
            return EffectiveCues(t.Parent) == null ? t.Speakers : CutSpeakers(EffectiveSpeakers(t.Parent), t.WindowStartSec, t.WindowLengthSec);

        List<TranscriptCue>? cues = EffectiveCues(t);
        if (cues == null)
            return t.Speakers;
        if (!SrtChangedOutside(t) && t.EditedSpeakers != null)
            return t.EditedSpeakers;
        return AlignWords(t.Speakers, cues);
    }

    /// <summary>Matches the caption lines back onto the model's words: unchanged words keep their own timing, new or changed words share the time around them.</summary>
    private static List<TranscribedSpeaker> AlignWords(List<TranscribedSpeaker> raw, List<TranscriptCue> cues)
    {
        var result = new List<TranscribedSpeaker>();
        var speakers = raw.Select(s => s.Speaker).Union(cues.Select(c => c.Speaker)).Distinct().OrderBy(s => s).ToList();
        foreach (int id in speakers)
        {
            TranscribedSpeaker? model = raw.FirstOrDefault(s => s.Speaker == id);
            List<TranscribedWord> old = model?.Words ?? [];
            List<TranscriptCue> mine = [.. cues.Where(c => c.Speaker == id && !string.IsNullOrWhiteSpace(c.Text)).OrderBy(c => c.StartSec)];

            var words = new List<TranscribedWord>();
            foreach (TranscriptCue cue in mine)
                words.AddRange(AlignCue(old, cue));

            result.Add(new TranscribedSpeaker
            {
                Speaker = id,
                Language = model?.Language ?? string.Empty,
                Text = string.Join(" ", mine.Select(c => c.Text.Trim())),
                Words = words,
            });
        }
        return result;
    }

    private static string WordKey(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char ch in s)
        {
            if (char.IsLetterOrDigit(ch))
                sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    /// <summary>Splits a caption line into words. CJK characters are one word each; punctuation stays with the word before it.</summary>
    private static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var cur = new StringBuilder();

        void Flush()
        {
            if (cur.Length == 0)
                return;
            string tok = cur.ToString();
            cur.Clear();
            if (WordKey(tok).Length == 0 && tokens.Count > 0)
                tokens[^1] += tok; // a lone "-" or "..." belongs to the word before it
            else
                tokens.Add(tok);
        }

        foreach (char ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                Flush();
            }
            else if (IsCjk(ch))
            {
                Flush();
                cur.Append(ch);
                Flush();
            }
            else
            {
                cur.Append(ch);
            }
        }
        Flush();
        return tokens;
    }

    private static List<TranscribedWord> AlignCue(List<TranscribedWord> old, TranscriptCue cue)
    {
        List<string> tokens = Tokenize(cue.Text);
        int n = tokens.Count;
        var output = new List<TranscribedWord>(n);
        if (n == 0)
            return output;

        // The model's words that lie inside this line (by their middle)
        const double Slack = 0.05;
        List<TranscribedWord> cand = [.. old.Where(w => !string.IsNullOrWhiteSpace(w.Word) && (w.StartSec + w.EndSec) / 2 >= cue.StartSec - Slack && (w.StartSec + w.EndSec) / 2 <= cue.EndSec + Slack)];

        // The line was moved or stretched since: map the words' own timing onto the new span so their relative spacing is kept
        double scale = 1.0;
        double shift = 0.0;
        if (cand.Count > 0)
        {
            double oldStart = cand[0].StartSec;
            double oldLen = Math.Max(0.001, cand[^1].EndSec - oldStart);
            double newLen = Math.Max(0.001, cue.EndSec - cue.StartSec);
            if (Math.Abs(oldStart - cue.StartSec) > 0.02 || Math.Abs(oldStart + oldLen - cue.EndSec) > 0.02)
            {
                scale = newLen / oldLen;
                shift = cue.StartSec - oldStart * scale;
            }
        }

        // Longest common run of words (ignoring case and punctuation): those keep the model's timing
        var start = new double?[n];
        var end = new double?[n];
        int m = cand.Count;
        if (m > 0 && (long)n * m <= 4_000_000)
        {
            string[] a = [.. tokens.Select(WordKey)];
            string[] b = [.. cand.Select(w => WordKey(w.Word))];
            var dp = new int[n + 1, m + 1];
            for (int i = n - 1; i >= 0; i--)
            {
                for (int j = m - 1; j >= 0; j--)
                    dp[i, j] = a[i].Length > 0 && a[i] == b[j] ? dp[i + 1, j + 1] + 1 : Math.Max(dp[i + 1, j], dp[i, j + 1]);
            }

            int x = 0;
            int y = 0;
            while (x < n && y < m)
            {
                if (a[x].Length > 0 && a[x] == b[y])
                {
                    start[x] = cand[y].StartSec * scale + shift;
                    end[x] = cand[y].EndSec * scale + shift;
                    x++;
                    y++;
                }
                else if (dp[x + 1, y] >= dp[x, y + 1])
                {
                    x++;
                }
                else
                {
                    y++;
                }
            }
        }

        // New or changed words: share the time between the words around them (or the edges of the line), by length
        int k = 0;
        while (k < n)
        {
            if (start[k] != null)
            {
                k++;
                continue;
            }

            int runEnd = k;
            while (runEnd < n && start[runEnd] == null)
                runEnd++;

            double left = k > 0 ? end[k - 1]!.Value : cue.StartSec;
            double right = runEnd < n ? start[runEnd]!.Value : cue.EndSec;
            if (k > 0 && end[k - 1] == null)
                left = cue.StartSec;
            if (right - left < 0.04 * (runEnd - k))
                right = left + 0.04 * (runEnd - k);

            double total = 0;
            for (int q = k; q < runEnd; q++)
                total += Math.Max(1, tokens[q].Length);

            double at = left;
            for (int q = k; q < runEnd; q++)
            {
                double share = (right - left) * Math.Max(1, tokens[q].Length) / total;
                start[q] = at;
                end[q] = at + share;
                at += share;
            }
            k = runEnd;
        }

        // Words in order, never overlapping, inside the line
        double prevEnd = cue.StartSec;
        for (int i = 0; i < n; i++)
        {
            double s = Math.Max(start[i]!.Value, prevEnd);
            double e = Math.Max(end[i]!.Value, s + 0.02);
            output.Add(new TranscribedWord { Word = tokens[i], StartSec = Math.Round(s, 3), EndSec = Math.Round(e, 3) });
            prevEnd = e;
        }
        return output;
    }

    /// <summary>Saves hand-made captions: the SRT is rewritten and the metadata remembers the lines (the words are saved too, with every word's own timing).</summary>
    public static void SaveEdited(StoredTranscript t, List<TranscriptCue> cues)
    {
        // The captions of one clip: they replace the captions of that stretch in the one transcript of the file
        if (t.Parent is { } file)
        {
            List<TranscriptCue> all = EffectiveCues(file) ?? WordCues(file);
            List<TranscriptCue> merged = [.. all.Where(c => !InWindow(c, t.WindowStartSec, t.WindowLengthSec)), .. ShiftCues(cues, t.WindowStartSec)];
            SaveEdited(file, merged);
            t.EditedCues = [.. cues.Select(c => new StoredCue { Speaker = c.Speaker, StartSec = Math.Round(c.StartSec, 3), EndSec = Math.Round(c.EndSec, 3), Text = c.Text })];
            return;
        }

        t.EditedCues = [.. cues.Select(c => new StoredCue { Speaker = c.Speaker, StartSec = Math.Round(c.StartSec, 3), EndSec = Math.Round(c.EndSec, 3), Text = c.Text })];
        t.EditedSpeakers = AlignWords(t.Speakers, cues);
        Rewrite(t);
    }

    /// <summary>Throws the hand-made captions away: the SRT is made from the model's words again.</summary>
    public static void RevertEdits(StoredTranscript t)
    {
        // One clip: its stretch of the file goes back to the model's words, the rest of the file's captions stay as they are
        if (t.Parent is { } file)
        {
            List<TranscriptCue> ai = WordCues(file);
            List<TranscriptCue> current = EffectiveCues(file) ?? ai;
            List<TranscriptCue> merged = [.. current.Where(c => !InWindow(c, t.WindowStartSec, t.WindowLengthSec)), .. ai.Where(c => InWindow(c, t.WindowStartSec, t.WindowLengthSec))];
            merged = [.. merged.OrderBy(c => c.StartSec).ThenBy(c => c.Speaker)];
            if (SameCues(merged, ai))
                RevertEdits(file);
            else
                SaveEdited(file, merged);
            t.EditedCues = null;
            t.EditedSpeakers = null;
            return;
        }

        t.EditedCues = null;
        t.EditedSpeakers = null;
        Rewrite(t);
    }

    private static void Rewrite(StoredTranscript t)
    {
        string folder = Path.GetDirectoryName(t.JsonPath ?? string.Empty) is { Length: > 0 } dir ? dir : Folder;
        Directory.CreateDirectory(folder);
        string srtPath = t.SrtPath ?? Path.Combine(folder, t.SrtFile);
        string jsonPath = t.JsonPath ?? Path.Combine(folder, Path.GetFileNameWithoutExtension(t.SrtFile) + JsonSuffix);

        // SRT first, then the metadata: the metadata is always the newer file, so our own save is never mistaken for an outside edit
        WriteAtomic(srtPath, BuildSrt(t));
        WriteAtomic(jsonPath, JsonSerializer.Serialize(t, JsonOptions));
        t.SrtPath = srtPath;
        t.JsonPath = jsonPath;
        Cache.TryRemove(jsonPath, out _);
        RaiseChanged();
    }

    /// <summary>Removes the SRT and the metadata of a transcript.</summary>
    public static void DeleteFiles(string jsonPath)
    {
        try
        {
            StoredTranscript? t = Read(jsonPath);
            string? srt = t?.SrtPath;
            if (File.Exists(jsonPath))
                File.Delete(jsonPath);
            if (srt != null && File.Exists(srt))
                File.Delete(srt);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        Cache.TryRemove(jsonPath, out _);
        RaiseChanged();
    }

    /// <summary>Every transcript saved for the project (both folders), oldest first.</summary>
    public static List<StoredTranscript> List()
    {
        MigrateLegacy();
        var result = new List<StoredTranscript>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string folder in SearchFolders())
        {
            try
            {
                if (!Directory.Exists(folder))
                    continue;
                foreach (string path in Directory.EnumerateFiles(folder, "*" + JsonSuffix))
                {
                    if (!seen.Add(Path.GetFullPath(path)))
                        continue;
                    StoredTranscript? t = Read(path);
                    if (t != null)
                        result.Add(t);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return [.. result.OrderBy(t => t.TranscribedAtUtc, StringComparer.Ordinal)];
    }

    public static StoredTranscript? ReadPath(string jsonPath) => Read(jsonPath);

    // ------------------------------------------------------------------ SRT reading + time text

    /// <summary>Reads an SRT. Lines tagged <c>[S2]</c> (the tag this app writes for a second speaker) get that speaker; everything else is speaker 1.</summary>
    public static List<TranscriptCue> ParseSrt(string text)
    {
        var cues = new List<TranscriptCue>();
        string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').TrimStart('\uFEFF').Split('\n');

        int i = 0;
        while (i < lines.Length)
        {
            // Find the next time line ("a --> b"); an index line may be above it
            if (!lines[i].Contains("-->", StringComparison.Ordinal))
            {
                i++;
                continue;
            }

            string[] parts = lines[i].Split("-->", 2, StringSplitOptions.None);
            i++;
            if (!TryParseTime(parts[0], out double start) || !TryParseTime(parts[1].Trim().Split(' ')[0], out double end))
                continue;

            var body = new List<string>();
            while (i < lines.Length && !string.IsNullOrWhiteSpace(lines[i]))
            {
                body.Add(lines[i].TrimEnd());
                i++;
            }

            string joined = string.Join("\n", body).Trim();
            int speaker = 1;
            System.Text.RegularExpressions.Match tag = System.Text.RegularExpressions.Regex.Match(joined, @"^\[S(\d+)\]\s*");
            if (tag.Success)
            {
                speaker = int.Parse(tag.Groups[1].Value, CultureInfo.InvariantCulture);
                joined = joined[tag.Length..];
            }

            if (joined.Length > 0)
                cues.Add(new TranscriptCue(speaker, start, Math.Max(end, start + 0.05), joined));
        }
        return cues;
    }

    /// <summary>Accepts "01:02:03,250", "1:02.5" and "12.5" (seconds), with a comma or a dot before the milliseconds.</summary>
    public static bool TryParseTime(string? text, out double seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        string[] parts = text.Trim().Replace(',', '.').Split(':');
        if (parts.Length > 3)
            return false;

        double total = 0;
        foreach (string part in parts)
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || v < 0)
                return false;
            total = total * 60.0 + v;
        }
        seconds = total;
        return true;
    }

    public static string FormatTime(double sec) => SrtTime(sec);

    private static string SrtTime(double sec)
    {
        long ms = (long)Math.Round(Math.Max(0.0, sec) * 1000.0);
        long h = ms / 3_600_000;
        ms %= 3_600_000;
        long m = ms / 60_000;
        ms %= 60_000;
        long s = ms / 1000;
        ms %= 1000;
        return string.Create(CultureInfo.InvariantCulture, $"{h:00}:{m:00}:{s:00},{ms:000}");
    }

    // ------------------------------------------------------------------ cues (shared by the panel's caption grouping and the SRT)

    /// <summary>0 = short phrases (2-4 words), 1 = word by word, 2 = sentences / lines (up to 9 words), 3 = the whole transcript as one cue.</summary>
    public static List<TranscriptCue> BuildCues(TranscribedSpeaker spk, int groupingMode, double fallbackEndSec)
    {
        var cues = new List<TranscriptCue>();

        if (groupingMode == 3 || spk.Words.Count == 0)
        {
            if (string.IsNullOrWhiteSpace(spk.Text))
                return cues;
            double s0 = spk.Words.Count > 0 ? spk.Words[0].StartSec : 0.0;
            double s1 = spk.Words.Count > 0 ? spk.Words[^1].EndSec : fallbackEndSec;
            cues.Add(new TranscriptCue(spk.Speaker, s0, Math.Max(s0 + 0.1, s1), spk.Text.Trim()));
            return cues;
        }

        if (groupingMode == 1)
        {
            foreach (TranscribedWord w in spk.Words)
            {
                if (!string.IsNullOrWhiteSpace(w.Word))
                    cues.Add(new TranscriptCue(spk.Speaker, w.StartSec, Math.Max(w.StartSec + 0.04, w.EndSec), w.Word.Trim()) { Words = [w] });
            }
            return cues;
        }

        int maxWords = groupingMode == 2 ? 9 : 4;
        var chunk = new List<TranscribedWord>(maxWords);
        foreach (TranscribedWord w in spk.Words)
        {
            if (string.IsNullOrWhiteSpace(w.Word))
                continue;

            if (chunk.Count > 0)
            {
                double gap = w.StartSec - chunk[^1].EndSec;
                if (chunk.Count >= maxWords || gap > 0.45 || EndsSentenceOrPause(chunk[^1].Word))
                {
                    cues.Add(Flush(spk.Speaker, chunk));
                    chunk.Clear();
                }
            }
            chunk.Add(w);
        }

        if (chunk.Count > 0)
            cues.Add(Flush(spk.Speaker, chunk));

        return cues;
    }

    /// <summary>
    /// Text segments of at most <paramref name="maxLetters"/> letters (spaces count). Words are never split: a segment always holds at least one whole word,
    /// so a word longer than the limit gets a segment of its own. A pause longer than <paramref name="maxGapSec"/> between two words also starts a new segment (0 or less = no limit).
    /// </summary>
    public static List<TranscriptCue> BuildCuesByLetters(TranscribedSpeaker spk, int maxLetters, double fallbackEndSec, double maxGapSec = 0.0)
    {
        if (spk.Words.Count == 0)
            return BuildCues(spk, groupingMode: 3, fallbackEndSec);

        var cues = new List<TranscriptCue>();
        var chunk = new List<TranscribedWord>();
        foreach (TranscribedWord w in spk.Words)
        {
            if (string.IsNullOrWhiteSpace(w.Word))
                continue;

            if (chunk.Count > 0)
            {
                string joined = JoinWordTokens(chunk.Select(x => x.Word.Trim()).Append(w.Word.Trim()));
                bool tooFar = maxGapSec > 0.0 && w.StartSec - chunk[^1].EndSec > maxGapSec;
                if (joined.Length > maxLetters || tooFar)
                {
                    cues.Add(Flush(spk.Speaker, chunk));
                    chunk.Clear();
                }
            }
            chunk.Add(w);
        }

        if (chunk.Count > 0)
            cues.Add(Flush(spk.Speaker, chunk));
        return cues;
    }

    private static TranscriptCue Flush(int speaker, List<TranscribedWord> words)
    {
        double start = words[0].StartSec;
        double end = Math.Max(start + 0.08, words[^1].EndSec);
        return new TranscriptCue(speaker, start, end, JoinWordTokens(words.Select(w => w.Word.Trim()))) { Words = [.. words] };
    }

    private static bool EndsSentenceOrPause(string word)
    {
        if (string.IsNullOrEmpty(word))
            return false;
        char c = word[^1];
        return c is '.' or '!' or '?' or ',' or ';' or ':' or '。' or '！' or '？' or '，';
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
}
