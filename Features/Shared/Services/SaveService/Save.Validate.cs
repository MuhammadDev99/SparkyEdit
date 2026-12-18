namespace SparkyEdit.Features;

using System.Linq;
using CoreLimits = SparkyEdit.TimelinePanel.Core.Limits; // plain "Limits" is the SparkyEdit.Limits namespace from here

/// <summary>
/// Structural checks on a parsed file, run BEFORE anything is built so a hostile or runaway file cannot allocate
/// a huge object graph. Anything that fails here fails the whole load (<see cref="SparkyFileException"/>).
/// Repairable problems (dangling references, overlaps ...) are handled while building, see <see cref="SparkyMapper.Build"/>.
/// </summary>
internal static class SparkyValidator
{
    public static void Preflight(SparkyFile file)
    {
        if (file.Assets.Count > CoreLimits.AssetCount)
            throw TooLarge("assets", file.Assets.Count, CoreLimits.AssetCount);

        if (file.Timelines.Count > CoreLimits.TimelineCount)
            throw TooLarge("timelines", file.Timelines.Count, CoreLimits.TimelineCount);

        foreach (TimelineDto timeline in file.Timelines)
        {
            if (timeline.Tracks.Count > CoreLimits.TrackCount)
                throw TooLarge($"tracks in timeline '{timeline.Name}'", timeline.Tracks.Count, CoreLimits.TrackCount);

            int clips = timeline.Tracks.Sum(t => t.Clips.Count);
            if (clips > CoreLimits.ClipsCount)
                throw TooLarge($"clips in timeline '{timeline.Name}'", clips, CoreLimits.ClipsCount);

            int transitions = timeline.Tracks.Sum(t => t.Transitions.Count);
            if (transitions > CoreLimits.TransitionsCount)
                throw TooLarge($"transitions in timeline '{timeline.Name}'", transitions, CoreLimits.TransitionsCount);

            if (timeline.Markers.Count > CoreLimits.MarkerCount)
                throw TooLarge($"markers in timeline '{timeline.Name}'", timeline.Markers.Count, CoreLimits.MarkerCount);
        }
    }

    private static SparkyFileException TooLarge(string what, int count, int max) =>
        new(
            SparkyFileErrorCode.TooLarge,
            $"This project has too many {what} ({count:N0}; the limit is {max:N0}). The file may be damaged."
        );
}
