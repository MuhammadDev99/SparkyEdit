using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SparkyEdit.TimelinePanel.Features;

public class MarkerCommands : IMarkerCommands, ISingleton<MarkerCommands>
{
    public static MarkerCommands Instance { get; } = new();

    // Marker clipboard: positions are stored relative to the earliest copied marker, so a paste lands at the playhead.
    private readonly record struct ClipboardMarker(int Offset, string Name, LabelColor Color);

    private static readonly List<ClipboardMarker> Clipboard = [];

    /// <summary>True when Paste has something to paste.</summary>
    public static bool HasClipboard => Clipboard.Count > 0;

    // ==========================================
    // CREATION
    // ==========================================

    void IMarkerCommands.Add() =>
        Run("Could not add marker", "Add Marker", () => TimelineEditor.Markers.AddAtPlayhead(new Marker()));

    // ==========================================
    // SELECTION
    // ==========================================

    void IMarkerCommands.SelectAll()
    {
        Run(
            "Could not select markers",
            "Select Markers",
            () =>
            {
                IReadOnlyList<Marker> all = TimelineEditor.Markers.GetAll();
                if (all.Count == 0)
                    return;

                // Markers, clips and transitions are never selected together
                TimelineEditor.Clips.Deselect();
                TimelineEditor.Transitions.Deselect();
                TimelineEditor.Markers.Select(all);
            }
        );
    }

    void IMarkerCommands.Deselect() => Run("Could not deselect markers", "Deselect Markers", TimelineEditor.Markers.Deselect);

    // ==========================================
    // CLIPBOARD
    // ==========================================

    void IMarkerCommands.Copy() => Run("Could not copy markers", "Copy Markers", CopySelected);

    void IMarkerCommands.Cut()
    {
        Run(
            "Could not cut markers",
            "Cut Markers",
            () =>
            {
                IReadOnlyList<Marker> selected = TimelineEditor.Markers.GetSelected();
                if (selected.Count == 0)
                    return;

                CopySelected();
                TimelineEditor.Markers.Delete(selected);
            }
        );
    }

    void IMarkerCommands.Paste()
    {
        if (Clipboard.Count == 0)
            return;

        Run(
            "Could not paste markers",
            "Paste Markers",
            () =>
            {
                int playhead = TimelineEditor.Timeline.GetActive().PlayheadPosition;

                List<Marker> pasted = new(Clipboard.Count);
                for (int i = 0; i < Clipboard.Count; i++)
                {
                    ClipboardMarker item = Clipboard[i];
                    pasted.Add(
                        new Marker
                        {
                            Start = playhead + item.Offset,
                            Name = item.Name,
                            Color = item.Color,
                        }
                    );
                }

                TimelineEditor.Markers.Add(pasted);
                TimelineEditor.Clips.Deselect();
                TimelineEditor.Transitions.Deselect();
                TimelineEditor.Markers.Select(pasted);
            }
        );
    }

    private static void CopySelected()
    {
        IReadOnlyList<Marker> selected = TimelineEditor.Markers.GetSelected();
        if (selected.Count == 0)
            return; // keep whatever is already on the clipboard

        int origin = int.MaxValue;
        for (int i = 0; i < selected.Count; i++)
            origin = Math.Min(origin, selected[i].Start);

        Clipboard.Clear();
        for (int i = 0; i < selected.Count; i++)
            Clipboard.Add(new ClipboardMarker(selected[i].Start - origin, selected[i].Name, selected[i].Color));

        SparkyContext.LastCopied = ClipboardKind.Markers;
    }

    // ==========================================
    // NAVIGATION (stops playback first, like the step commands)
    // ==========================================

    void IMarkerCommands.GoToNext() => Navigate("Could not go to next marker", TimelineEditor.Markers.GoToNext);

    void IMarkerCommands.GoToPrevious() => Navigate("Could not go to previous marker", TimelineEditor.Markers.GoToPrevious);

    void IMarkerCommands.GoToFirst() => Navigate("Could not go to first marker", TimelineEditor.Markers.GoToFirst);

    void IMarkerCommands.GoToLast() => Navigate("Could not go to last marker", TimelineEditor.Markers.GoToLast);

    // ==========================================
    // DELETION
    // ==========================================

    void IMarkerCommands.Delete()
    {
        IReadOnlyList<Marker> selected = TimelineEditor.Markers.GetSelected();
        if (selected.Count == 0)
            return;

        Run("Could not delete markers", "Delete Markers", () => TimelineEditor.Markers.Delete(selected));
    }

    void IMarkerCommands.Clear() => Run("Could not clear markers", "Clear Markers", TimelineEditor.Markers.Clear);

    // ==========================================
    // PROPERTIES (apply to the selected markers)
    // ==========================================

    void IMarkerCommands.SetColor(LabelColor color)
    {
        IReadOnlyList<Marker> selected = TimelineEditor.Markers.GetSelected();
        if (selected.Count == 0)
            return;

        Run("Could not set marker color", "Marker Color", () => TimelineEditor.Markers.SetColor(selected, color));
    }

    void IMarkerCommands.SetName(string name)
    {
        IReadOnlyList<Marker> selected = TimelineEditor.Markers.GetSelected();
        if (selected.Count == 0)
            return;

        var renames = new List<SetNameMarker>(selected.Count);
        for (int i = 0; i < selected.Count; i++)
            renames.Add(new SetNameMarker(selected[i], name));

        Run("Could not rename markers", "Rename Markers", () => TimelineEditor.Markers.SetName(renames));
    }

    // ==========================================
    // OPTIONS WINDOW
    // ==========================================

    void IMarkerCommands.Customize() => _ = CustomizeAsync();

    private static async Task CustomizeAsync()
    {
        IReadOnlyList<Marker> selected = TimelineEditor.Markers.GetSelected();
        if (selected.Count == 0)
            return;

        MarkerOptionsWindowResult? result;
        try
        {
            result = await MarkerOptionsWindow.Instance.Customize(selected);
        }
        catch (Exception ex)
        {
            CommandFailure.Report("Could not open marker options", ex);
            return;
        }

        if (result == null || (result.Name == null && result.Color == null))
            return;

        // Whatever is no longer on the timeline (e.g. undone while the window was open) is skipped
        HashSet<Marker> alive = [.. TimelineContext.Instance.ActiveTimeline!.Markers];
        List<Marker> targets = [];
        for (int i = 0; i < selected.Count; i++)
        {
            if (alive.Contains(selected[i]))
                targets.Add(selected[i]);
        }

        if (targets.Count == 0)
            return;

        // One engine write: name and colour land in the same undo step
        Run(
            "Could not update markers",
            "Marker Options",
            () =>
            {
                if (result.Color is { } color)
                    TimelineEditor.Markers.SetColor(targets, color);

                if (result.Name is { } name)
                {
                    var renames = new List<SetNameMarker>(targets.Count);
                    for (int i = 0; i < targets.Count; i++)
                        renames.Add(new SetNameMarker(targets[i], name));
                    TimelineEditor.Markers.SetName(renames);
                }
            }
        );
    }

    // ==========================================
    // HELPERS
    // ==========================================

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
}
