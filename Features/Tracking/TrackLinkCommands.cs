namespace SparkyEdit.Tracking;

using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>
/// What the UI does with a track: drop it on a clip, or apply it to the selection. Same shape as the effect commands: one undo step, and a reason the user can read when nothing happened.
/// The "Match Source Video" switch of a new link starts as the Track panel has it (<see cref="TrackingSession.MatchSource"/>); the clip's Tracking effect then owns it.
/// </summary>
public static class TrackLinkCommands
{
    /// <summary>A track card was dropped on <paramref name="clip"/>. When the clip is part of a multiple selection the whole selection gets it (select the clips, drag onto one of them).</summary>
    public static void ApplyToClip(TrackAsset asset, TlClip clip)
    {
        IReadOnlyList<TlClip> selected = TimelineEditor.Clips.GetSelected();
        IReadOnlyList<TlClip> targets = clip.SelectType != ClipSelectType.None && selected.Count > 1 ? selected : new List<TlClip> { clip };
        Run(asset, targets);
    }

    /// <summary>Puts the track on the selected clips (double click on a card).</summary>
    public static void ApplyToSelection(TrackAsset asset)
    {
        IReadOnlyList<TlClip> selected = TimelineEditor.Clips.GetSelected();
        if (selected.Count == 0)
        {
            Warn("Select the clip that should follow the track (a sticker, a title ...), or drag the track onto it.");
            return;
        }
        Run(asset, selected);
    }

    private static void Run(TrackAsset asset, IReadOnlyList<TlClip> targets)
    {
        try
        {
            TrackApplyResult result = TrackLinks.Apply(targets, asset, TrackingSession.Instance.MatchSource);
            if (result.Problem != null)
                Warn(result.Problem);
        }
        catch (Exception ex)
        {
            NotificationPortal.Instance.Show(new Notification { Type = NotificationType.Error, Title = "Could not apply the track", Content = ex.Message, DurationMs = 6000 });
        }
    }

    private static void Warn(string message)
        => NotificationPortal.Instance.Show(new Notification { Type = NotificationType.Warning, Title = "Tracking", Content = message, DurationMs = 6000 });
}
