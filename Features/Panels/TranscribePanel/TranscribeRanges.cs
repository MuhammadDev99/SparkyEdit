namespace SparkyEdit.TranscribePanel;

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Plans which stretches of an audio FILE are sent to the model when several clips (usually silence-cut pieces of one recording) are transcribed.
/// Transcribing every piece on its own costs a model call each and gives the model no pauses or sentence context, so pieces of the same file that were
/// cut apart by less than the merge gap are read as ONE range of the original file (silences included); the words of each clip are cut out of that range afterwards.
/// A clip far from the others stays a range of its own, with some real audio around it (the padding).
/// </summary>
internal static class TranscribeRanges
{
    /// <summary>A merged range never goes past this many seconds (a longer clip is a range of its own).</summary>
    public const double MaxRangeSec = 300.0;

    /// <summary>One clip that can be read straight from its source file. Times are seconds of the source file.</summary>
    internal sealed record RangeClip(int Index, string AssetPath, string Name, double StartSec, double EndSec, double AssetDurationSec);

    /// <summary>One call to the model: a stretch of one source file and the clips (by <see cref="RangeClip.Index"/>) whose words come out of it.</summary>
    internal sealed record RangeJob(string AssetPath, string Name, double StartSec, double EndSec, List<int> ClipIndexes, bool Whole)
    {
        public double LengthSec => EndSec - StartSec;
    }

    public static List<RangeJob> Plan(IEnumerable<RangeClip> clips, double fps, double mergeGapSec, double padSec, bool wholeSource)
    {
        var jobs = new List<RangeJob>();
        foreach (IGrouping<string, RangeClip> group in clips.GroupBy(c => c.AssetPath, StringComparer.OrdinalIgnoreCase))
        {
            List<RangeClip> sorted = [.. group.OrderBy(c => c.StartSec).ThenBy(c => c.EndSec)];
            double assetLength = sorted.Max(c => c.AssetDurationSec);
            string path = sorted[0].AssetPath;
            string name = sorted[0].Name;

            if (wholeSource)
            {
                double end = assetLength > 0 ? assetLength : sorted.Max(c => c.EndSec) + padSec;
                jobs.Add(OnFrames(path, name, 0.0, end, assetLength, fps, [.. sorted.Select(c => c.Index)], whole: true));
                continue;
            }

            int i = 0;
            while (i < sorted.Count)
            {
                double groupStart = sorted[i].StartSec;
                double groupEnd = sorted[i].EndSec;
                List<int> indexes = [sorted[i].Index];

                int j = i + 1;
                for (; j < sorted.Count; j++)
                {
                    RangeClip next = sorted[j];
                    double newEnd = Math.Max(groupEnd, next.EndSec);
                    bool farApart = next.StartSec - groupEnd > mergeGapSec; // the silence between the two (negative = they overlap in the source)
                    bool tooLong = newEnd - groupStart + 2.0 * padSec > MaxRangeSec;
                    if (farApart || tooLong)
                        break;
                    groupEnd = newEnd;
                    indexes.Add(next.Index);
                }

                jobs.Add(OnFrames(path, name, groupStart - padSec, groupEnd + padSec, assetLength, fps, indexes, whole: false));
                i = j;
            }
        }
        return jobs;
    }

    // The range starts and ends on whole frames (a transcript is saved in frames), inside the file
    private static RangeJob OnFrames(string path, string name, double start, double end, double assetLength, double fps, List<int> indexes, bool whole)
    {
        double s = Math.Max(0.0, Math.Floor(start * fps) / fps);
        double e = Math.Ceiling(end * fps) / fps;
        if (assetLength > 0)
            e = Math.Min(e, assetLength);
        if (e <= s)
            e = s + 1.0 / fps;
        return new RangeJob(path, name, s, e, indexes, whole);
    }
}
