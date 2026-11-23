namespace SparkyEdit.Tracking;

using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using AssetCore = global::SparkyEdit.AssetPanel.Core;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>Questions about a video that has a solved camera track.</summary>
public static class SolvedScene
{
    /// <summary>True for a video clip that has a solved camera track.</summary>
    public static bool IsSolved(TlClip clip) => clip.Type == ClipType.Video && TrackLibrary.FindCamera(clip.Id) != null;

    /// <summary>True when <paramref name="timeline"/> is the timeline of a sequence (not the project's own timeline).</summary>
    public static bool IsSequenceTimeline(Timeline timeline)
    {
        foreach (SequenceAsset sequence in AssetCore.Instance.GetProjectItems().Sequences)
        {
            if (ReferenceEquals(sequence.Timeline, timeline))
                return true;
        }
        return false;
    }
}
