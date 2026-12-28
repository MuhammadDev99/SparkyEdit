namespace SparkyEdit.TrackPanel;

using Avalonia.Input;
using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Features;
using SparkyEdit.Tracking;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>
/// What the user does to the SELECTED markers: select all, copy, cut, paste, delete. The Track panel and the viewer both get the keys (whichever has the keyboard) and both end up here,
/// so the two behave the same. All state lives in <see cref="TrackingSession"/>.
/// </summary>
internal static class TrackMarkerCommands
{
    private static bool _confirming;

    /// <summary>A question is on screen (only one at a time).</summary>
    public static bool Confirming => _confirming;

    /// <summary>The selected video clip under the playhead when several are selected, else the first selected video clip, or null.</summary>
    public static TlClip? SelectedVideo()
    {
        int playhead = EffectCommands.Instance.PlayheadFrame;
        TlClip? first = null;
        foreach (TlClip c in EffectCommands.Instance.GetTargets())
        {
            if (c.Type != ClipType.Video)
                continue;
            first ??= c;
            if (c.Start <= playhead && playhead < c.Start + c.Duration)
                return c;
        }
        return first;
    }

    /// <summary>All selected video clips that play the same video asset as <paramref name="primary"/>.</summary>
    public static List<TlClip> SelectedVideosOfSameSource(TlClip primary)
    {
        var result = new List<TlClip>();
        if (primary.Asset == null)
        {
            result.Add(primary);
            return result;
        }
        int id = primary.Asset.Id;
        foreach (TlClip c in EffectCommands.Instance.GetTargets())
        {
            if (c.Type != ClipType.Video || c.Asset == null)
                continue;
            if (ReferenceEquals(c.Asset, primary.Asset) || (id > 0 && c.Asset.Id == id))
                result.Add(c);
        }
        if (result.Count == 0)
            result.Add(primary);
        return result;
    }

    /// <summary>
    /// Ctrl + A / Ctrl + Shift + A select / deselect the markers, Ctrl + C / X / V copy, cut and paste them, Delete (or Backspace) removes them.
    /// False when the key is none of these, or there is nothing for it to act on (then the key keeps its usual meaning).
    /// </summary>
    public static bool TryHandleKey(KeyEventArgs e)
    {
        TrackingSession session = TrackingSession.Instance;
        if (!session.PanelOpen || session.IsRunning)
            return false;

        bool ctrl = (e.KeyModifiers & KeyModifiers.Control) != 0;
        bool shift = (e.KeyModifiers & KeyModifiers.Shift) != 0;
        bool alt = (e.KeyModifiers & KeyModifiers.Alt) != 0;
        if (alt)
            return false;

        if (ctrl && e.Key == Key.A)
        {
            if (session.Points.Count == 0)
                return false;
            if (shift)
                session.Deselect();
            else
                session.SelectAllMarkers();
            return true;
        }

        if (ctrl && !shift && e.Key == Key.C)
            return session.SelectedCount > 0 && session.CopySelected() > 0;

        if (ctrl && !shift && e.Key == Key.X)
        {
            if (session.SelectedCount == 0 || session.CopySelected() == 0)
                return false;
            DeleteSelected(cut: true);
            return true;
        }

        if (ctrl && !shift && e.Key == Key.V)
            return Paste();

        if (!ctrl && !shift && e.Key is Key.Delete or Key.Back)
        {
            if (session.SelectedCount == 0)
                return false;
            DeleteSelected(cut: false);
            return true;
        }
        return false;
    }

    /// <summary>Puts the copied markers on the selected video clip (or the clip the markers are on), on the frame under the playhead.</summary>
    public static bool Paste()
    {
        TrackingSession session = TrackingSession.Instance;
        if (session.ClipboardCount == 0)
            return false;
        TlClip? clip = SelectedVideo() ?? session.Source;
        if (clip == null)
            return false;
        int frame = Math.Clamp(EffectCommands.Instance.PlayheadFrame - clip.Start, 0, Math.Max(0, clip.Duration - 1));
        session.SetPicking(true);
        return session.PasteMarkers(clip, frame) > 0;
    }

    /// <summary>Removes the selected markers. Markers that were tracked ask first (their paths are lost). <paramref name="cut"/> only changes the question's wording: the copy was made by the caller.</summary>
    public static async void DeleteSelected(bool cut)
    {
        TrackingSession session = TrackingSession.Instance;
        List<TrackPoint> doomed = session.SelectedMarkers();
        if (doomed.Count == 0 || session.IsRunning)
            return;

        int tracked = 0;
        foreach (TrackPoint m in doomed)
        {
            if (TrackingSession.IsTracked(m))
                tracked++;
        }

        if (tracked > 0)
        {
            string what = doomed.Count == 1 ? "marker" : "markers";
            string title = (cut ? "Cut " : "Delete ") + what + "?";
            string message = tracked == 1 && doomed.Count == 1
                ? "This marker has been tracked. " + (cut ? "Cutting" : "Deleting") + " it also discards its tracking result."
                : $"{tracked} of the {doomed.Count} selected markers have been tracked. " + (cut ? "Cutting" : "Deleting") + " them also discards their tracking results.";
            if (!await AskAsync(title, message, cut ? "Cut" : "Delete"))
                return;
        }

        if (!session.IsRunning)
            session.RemoveSelected();
    }

    /// <summary>Asks the question; false when it was declined, closed or could not be shown. One dialog at a time.</summary>
    public static async Task<bool> AskAsync(string title, string message, string confirmText)
    {
        if (_confirming)
            return false;
        _confirming = true;
        try
        {
            return await SparkyDialogs.ConfirmAsync(title, message, confirmText, danger: true);
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            _confirming = false;
        }
    }
}
