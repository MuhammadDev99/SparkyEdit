using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Features;

public class TransitionCommands : ITransitionCommands, ISingleton<TransitionCommands>
{
    public static TransitionCommands Instance { get; } = new();

    public void Apply(Asset asset)
    {
        throw new System.NotImplementedException();
    }

    public void ApplyDefault()
    {
        throw new System.NotImplementedException();
    }

    public void Delete()
    {
        IReadOnlyList<Transition> selected = TimelineEditor.Transitions.GetSelected();
        if (selected.Count == 0)
            return;

        Run("Could not delete transitions", "Delete Transitions", () => TimelineEditor.Transitions.Delete(selected));
    }

    public void Deselect()
    {
        Run("Could not deselect transitions", "Deselect Transitions", TimelineEditor.Transitions.Deselect);
    }

    public void GoToFirst() => Navigate("Could not go to first transition", TimelineEditor.Transitions.GoToFirst);

    public void GoToLast() => Navigate("Could not go to last transition", TimelineEditor.Transitions.GoToLast);

    public void GoToNext() => Navigate("Could not go to next transition", TimelineEditor.Transitions.GoToNext);

    public void GoToPrevious() => Navigate("Could not go to previous transition", TimelineEditor.Transitions.GoToPrevious);

    public void SelectAll()
    {
        IReadOnlyList<Transition> all = TimelineEditor.Transitions.GetAll();
        if (all.Count == 0)
            return;

        Run("Could not select transitions", "Select Transitions", () => TimelineEditor.Transitions.Select(all));
    }

    /// <summary>Navigation stops playback first (like the step commands); illegal operations buzz, unexpected failures notify.</summary>
    private static void Navigate(string errorTitle, Action action)
    {
        try
        {
            PlaybackManager.Instance.StopPlayback();
            action();
        }
        catch (Exception ex)
        {
            CommandFailure.Report(errorTitle, ex);
        }
    }

    /// <summary>One engine write per command (one StateChange, one undo step named by <paramref name="historyLabel"/>).</summary>
    private static void Run(string errorTitle, string historyLabel, Action action)
    {
        try
        {
            using var _ = ChangeTracker.Track(label: historyLabel);
            action();
        }
        catch (Exception ex)
        {
            CommandFailure.Report(errorTitle, ex);
        }
    }
}
