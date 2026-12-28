namespace SparkyEdit.Features;

using SparkyEdit.PlaybackPipeline.AudioOutput;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>What the export window is set up to export.</summary>
public enum ExportMode
{
    /// <summary>The timeline (or its work area) as one video file.</summary>
    Video,

    /// <summary>Every chosen audio clip as its own WAV file: Audio1.wav, Audio2.wav, ...</summary>
    AudioClips,

    /// <summary>The timeline's mixed audio (or its work area) as one audio file.</summary>
    Audio,
}

/// <summary>
/// Batch export of audio clips: each clip becomes its own 16-bit stereo 48 kHz WAV (base name + 1, 2, 3 ... + ".wav"), numbered in the order the clips
/// start on the timeline, so the names can never collide with each other. Only the clip's own sound is in its file (speed, reverse, fades and audio
/// transitions applied), the same rendering the script API's <c>Export.AudioClipsToWav</c> does.
/// <see cref="Prepare"/> reads the editor (UI thread); <see cref="RunAsync"/> only writes files.
/// </summary>
internal static class AudioBatchExport
{
    public const string DefaultBaseName = "Audio";

    /// <summary>One file to write.</summary>
    public sealed record Job(Clip Clip, AudioPlan Plan, long N0, long N1, string FileName);

    /// <summary>The audio clips of a list, in the order they start on the timeline (then by track).</summary>
    public static List<Clip> OnlyAudio(Timeline timeline, IEnumerable<Clip> clips) =>
        clips.Where(c => c.Type == ClipType.Audio).OrderBy(c => c.Start).ThenBy(c => timeline.Tracks.IndexOf(c.Track)).ToList();

    /// <summary>The base name without characters a file name cannot hold; "Audio" when nothing is left.</summary>
    public static string CleanBaseName(string? name)
    {
        string s = name ?? string.Empty;
        foreach (char c in Path.GetInvalidFileNameChars())
            s = s.Replace(c.ToString(), string.Empty);
        s = s.Trim().TrimEnd('.');
        return s.Length == 0 ? DefaultBaseName : s;
    }

    public static string FileName(string baseName, int number) => baseName + number + ".wav";

    /// <summary>UI thread. Builds one job per clip (already ordered). Returns null and sets <paramref name="error"/> when a clip makes no sound.</summary>
    public static List<Job>? Prepare(Timeline timeline, IReadOnlyList<Clip> clips, string baseName, out string? error)
    {
        error = null;
        List<Job> jobs = [];
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            (long n0, long n1) = AudioMixdown.SampleRange(timeline, clip.Start, clip.End);
            AudioPlan? plan = AudioMixdown.PlanForClip(timeline, clip, n0, n1);
            if (plan == null)
            {
                error = "A clip has no sound to export (its audio is not ready yet, or the clip or its track is disabled).";
                return null;
            }
            jobs.Add(new Job(clip, plan, n0, n1, FileName(baseName, i + 1)));
        }
        return jobs;
    }

    /// <summary>The files of <paramref name="jobs"/> that already exist in <paramref name="folder"/>.</summary>
    public static List<string> Existing(IEnumerable<Job> jobs, string folder) =>
        jobs.Select(j => j.FileName).Where(n => File.Exists(Path.Combine(folder, n))).ToList();

    /// <summary>Writes every file. <paramref name="progress"/> gets (files finished, files total, 0..1 overall) and may be called from any thread. A cancelled file is deleted.</summary>
    public static Task<ExportResult> RunAsync(IReadOnlyList<Job> jobs, string folder, Action<int, int, double> progress, CancellationToken ct) =>
        Task.Run(() =>
        {
            string? current = null;
            try
            {
                Directory.CreateDirectory(folder);
                for (int i = 0; i < jobs.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    Job job = jobs[i];
                    int index = i;
                    current = Path.Combine(folder, job.FileName);
                    progress(index, jobs.Count, (double)index / jobs.Count);
                    AudioMixdown.WriteWav(job.Plan, job.N0, job.N1, current, f => progress(index, jobs.Count, (index + f) / jobs.Count), ct);
                    current = null;
                }
                progress(jobs.Count, jobs.Count, 1);
                string message = jobs.Count == 1 ? "Exported " + jobs[0].FileName : $"Exported {jobs.Count} files ({jobs[0].FileName} ... {jobs[^1].FileName}).";
                return new ExportResult(ExportOutcome.Done, message, folder);
            }
            catch (OperationCanceledException)
            {
                TryDelete(current);
                return new ExportResult(ExportOutcome.Cancelled, "Export cancelled.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                TryDelete(current);
                return new ExportResult(ExportOutcome.Failed, "Could not write the audio files: " + ex.Message);
            }
        }, CancellationToken.None);

    private static void TryDelete(string? path)
    {
        if (path == null)
            return;
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // leave it
        }
    }
}
