namespace SparkyEdit.ScriptPanel.Api;

using SparkyEdit.PlaybackPipeline.AudioOutput;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>
/// Writes audio out of the project. Scripts cannot touch files themselves, so the files always go to one fixed folder
/// (<see cref="Folder"/>); a script only chooses the file names.
/// </summary>
public sealed class ExportApi
{
    internal ExportApi() { }

    /// <summary>The folder the exported files are written to (created when needed): Documents\SparkyEdit\Audio Exports.</summary>
    public string Folder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SparkyEdit", "Audio Exports");

    /// <summary>
    /// Exports each audio clip as its OWN 16-bit stereo 48 kHz WAV file, named <paramref name="name"/>1.wav, <paramref name="name"/>2.wav, ...
    /// in the order the clips start on the timeline. Only that clip's sound is in its file (speed, reverse and fades of the clip are applied).
    /// Existing files with the same names are replaced. Returns the full paths.
    /// </summary>
    public IReadOnlyList<string> AudioClipsToWav(IEnumerable<ClipHandle> clips, string name = "audio")
    {
        if (clips == null)
            throw new ArgumentNullException(nameof(clips));

        string prefix = Clean(name);
        List<ClipHandle> audio = clips.Where(c => c.Type == "Audio").OrderBy(c => c.Start).ThenBy(c => c.Track).ToList();
        if (audio.Count == 0)
            throw new InvalidOperationException("There is no audio clip to export. Pass audio clips (for example Sparky.Timeline.Selected or Sparky.Timeline.ClipsOnTrack(0)).");

        // UI thread: read the editor's lists once and build one plan per clip. Writing the files needs no editor access.
        var jobs = Ui.Run(() =>
        {
            Timeline timeline = TimelineContext.Instance.ActiveTimeline ?? throw new InvalidOperationException("There is no active timeline.");
            var list = new List<(AudioPlan Plan, long N0, long N1, string Name)>();
            int index = 1;
            foreach (ClipHandle handle in audio)
            {
                handle.Alive();
                TlClip clip = handle.Clip;
                (long n0, long n1) = AudioMixdown.SampleRange(timeline, clip.Start, clip.End);
                AudioPlan? plan = AudioMixdown.PlanForClip(timeline, clip, n0, n1)
                    ?? throw new InvalidOperationException($"Clip #{handle.Id} \"{handle.Name}\" has no sound to export (its audio is not ready yet, or the clip or its track is disabled).");
                list.Add((plan, n0, n1, prefix + index + ".wav"));
                index++;
            }
            return list;
        });

        Directory.CreateDirectory(Folder);
        var paths = new List<string>();
        foreach (var job in jobs)
        {
            Ui.Cancel.ThrowIfCancellationRequested();
            string path = Path.Combine(Folder, job.Name);
            AudioMixdown.WriteWav(job.Plan, job.N0, job.N1, path, null, Ui.Cancel);
            paths.Add(path);
        }
        return paths;
    }

    private static string Clean(string? name)
    {
        var sb = new StringBuilder();
        foreach (char ch in name ?? string.Empty)
        {
            if (char.IsLetterOrDigit(ch) || ch is '_' or '-' or ' ')
                sb.Append(ch);
        }
        string s = sb.ToString().Trim();
        return s.Length == 0 ? "audio" : s;
    }
}
