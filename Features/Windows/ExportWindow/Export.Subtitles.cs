namespace SparkyEdit.Features;

using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using AssetCore = SparkyEdit.AssetPanel.Core;

public sealed record SubtitleCue(double StartSec, double EndSec, string Text);

/// <summary>
/// Exports timeline <see cref="TextAsset"/> clips in a range as SubRip (<c>.srt</c>) or WebVTT (<c>.vtt</c>) subtitle files.
/// </summary>
internal static class SubtitleExporter
{
    public static List<SubtitleCue> ExtractFromTimeline(Timeline timeline, int startFrame, int endFrame, Func<int, TextAsset?>? lookup = null)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        lookup ??= id => AssetCore.Instance.GetProjectItems().Texts.FirstOrDefault(t => t.Id == id);

        double fps = timeline.FrameRate.ToFps();
        var cues = new List<SubtitleCue>();

        foreach (Track track in timeline.Tracks)
        {
            if (!track.IsEnabled)
                continue;

            foreach (Clip clip in track.Clips)
            {
                if (!clip.IsEnabled || clip.Type != ClipType.Text || clip.Asset == null)
                    continue;
                if (clip.End <= startFrame || clip.Start >= endFrame)
                    continue;

                TextAsset? text = clip.Asset as TextAsset ?? lookup(clip.Asset.Id);
                if (text == null || string.IsNullOrWhiteSpace(text.Text))
                    continue;

                int cStart = Math.Max(startFrame, clip.Start);
                int cEnd = Math.Min(endFrame, clip.End);
                double s0 = (cStart - startFrame) / fps;
                double s1 = (cEnd - startFrame) / fps;
                if (s1 > s0)
                    cues.Add(new SubtitleCue(s0, s1, text.Text.Trim()));
            }
        }

        cues.Sort((a, b) => a.StartSec.CompareTo(b.StartSec));
        return cues;
    }

    public static string FormatSrt(IReadOnlyList<SubtitleCue> cues)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < cues.Count; i++)
        {
            SubtitleCue c = cues[i];
            sb.Append(i + 1).Append('\n');
            sb.Append(FormatTime(c.StartSec, ',')).Append(" --> ").Append(FormatTime(c.EndSec, ',')).Append('\n');
            sb.Append(c.Text).Append("\n\n");
        }
        return sb.ToString();
    }

    public static string FormatVtt(IReadOnlyList<SubtitleCue> cues)
    {
        var sb = new StringBuilder("WEBVTT\n\n");
        foreach (SubtitleCue c in cues)
        {
            sb.Append(FormatTime(c.StartSec, '.')).Append(" --> ").Append(FormatTime(c.EndSec, '.')).Append('\n');
            sb.Append(c.Text).Append("\n\n");
        }
        return sb.ToString();
    }

    public static void WriteSrt(string path, IReadOnlyList<SubtitleCue> cues)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(path, FormatSrt(cues), new UTF8Encoding(false));
    }

    public static void WriteVtt(string path, IReadOnlyList<SubtitleCue> cues)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(path, FormatVtt(cues), new UTF8Encoding(false));
    }

    private static string FormatTime(double seconds, char msSep)
    {
        long totalMs = Math.Max(0L, (long)Math.Round(seconds * 1000.0));
        long ms = totalMs % 1000;
        long totalSec = totalMs / 1000;
        long sec = totalSec % 60;
        long totalMin = totalSec / 60;
        long min = totalMin % 60;
        long hrs = totalMin / 60;
        return string.Create(CultureInfo.InvariantCulture, $"{hrs:00}:{min:00}:{sec:00}{msSep}{ms:000}");
    }
}
