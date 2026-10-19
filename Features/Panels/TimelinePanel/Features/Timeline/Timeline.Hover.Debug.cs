namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using System.Collections.Generic;
using System.Text;

/// <summary>
/// Live read-out of <see cref="TimelineHoverState"/>. Pure observer: it only reads the state and never writes it.
/// Hosted in its own window (the timeline canvas is a native control, so nothing can be drawn on top of it).
/// </summary>
public sealed class TimelineHoverDebugPanel : UserControl
{
    private const int HistorySize = 8;

    private readonly TextBlock _live;
    private readonly TextBlock _history;
    private readonly Queue<string> _log = new();
    private string _lastTarget = "";

    public TimelineHoverDebugPanel()
    {
        var mono = new FontFamily("Cascadia Mono, Consolas, monospace");
        IBrush fg = new SolidColorBrush(Color.Parse("#D8D8D8"));
        IBrush dim = new SolidColorBrush(Color.Parse("#8A8A8A"));

        _live = new TextBlock { FontFamily = mono, FontSize = 12, Foreground = fg };
        _history = new TextBlock { FontFamily = mono, FontSize = 11, Foreground = dim };

        Content = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                new TextBlock
                {
                    Text = "TIMELINE HOVER",
                    FontFamily = mono,
                    FontSize = 11,
                    FontWeight = FontWeight.Bold,
                    Foreground = dim,
                },
                _live,
                new TextBlock { Text = "RECENT CHANGES", FontFamily = mono, FontSize = 11, FontWeight = FontWeight.Bold, Foreground = dim },
                _history,
            },
        };

        VerticalAlignment = VerticalAlignment.Top;
        Render();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        TimelineHoverState.Instance.Updated += Render;
        Render();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        TimelineHoverState.Instance.Updated -= Render;
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>Logs a history line whenever the combined hover target changes (any hover kind, not just clips).</summary>
    private void RecordChange(GlobalHover hover)
    {
        string target = Describe(hover);
        if (target == _lastTarget)
            return;

        _lastTarget = target;
        _log.Enqueue($"v{TimelineHoverState.Instance.Version,-4} {target}");
        while (_log.Count > HistorySize)
            _log.Dequeue();

        var lines = _log.ToArray();
        System.Array.Reverse(lines);
        _history.Text = string.Join('\n', lines);
    }

    /// <summary>One-line summary of EVERY hover that is active (a pointer can hover a clip, a track, a timeline ... at once).</summary>
    private static string Describe(GlobalHover hover)
    {
        var parts = new List<string>(5);

        if (hover.Clip is { } c)
            parts.Add($"clip#{c.Clip.Id}{(c.Hit.Edge is { } e ? $" edge={e}" : " body")}{(c.IsPrimary ? "" : "(covered)")}");
        if (hover.Transition is { } t)
            parts.Add($"transition#{t.Transition.Id}{(t.Hit.Edge is { } te ? $" edge={te}" : t.Hit.IsOverHotspot ? " hotspot" : " body")}{(t.IsPrimary ? "" : "(click-through)")}");
        if (hover.Marker is { } m)
            parts.Add($"marker#{m.Hit.Marker.Id}");
        if (hover.Track is { } tr)
            parts.Add($"track {(tr.Track?.Label ?? "?")}{(tr.IsResizeHandle ? " resize-handle" : "")}");
        if (hover.Timeline != null)
            parts.Add("timeline");

        return parts.Count == 0 ? "none" : string.Join(" + ", parts);
    }

    private void Render()
    {
        var s = TimelineHoverState.Instance;
        var hit = s.Hit;
        var sb = new StringBuilder();
        RecordChange(s.Current);

        sb.AppendLine($"state     {(s.IsSuppressed ? "SUPPRESSED (gesture)" : "tracking")}  [{s.Reason}]");
        var g = s.Current;

        // Every slot of GlobalHover is always listed ("-" = null), so all simultaneous hovers are visible.
        sb.AppendLine("hover");

        if (g.Timeline is { } tl)
            sb.AppendLine($"  Timeline    {(tl.TimelineCanvasHit?.TargetType.ToString() ?? "-")}");
        else
            sb.AppendLine("  Timeline    -");

        if (g.Track is { } tk)
            sb.AppendLine($"  Track       {(tk.Track?.Label ?? "?")}  lane {(tk.LaneHit != null)}  header {(tk.TrackViewHeader != null)}  resize-handle {tk.IsResizeHandle}");
        else
            sb.AppendLine("  Track       -");

        if (g.Clip is { } c)
        {
            var clip = c.Clip;
            sb.AppendLine($"  Clip        #{clip.Id}  {clip.Type}  track {clip.Track?.Index.ToString() ?? "?"}  {clip.Start}..{clip.End} ({clip.End - clip.Start}f)");
            sb.AppendLine($"              edge {(c.Hit.Edge?.ToString() ?? "-")}  zone {(c.Hit.EdgeZone?.ToString() ?? "-")}  locked {clip.Track?.IsLocked}  {(c.IsPrimary ? "primary" : "covered")}");
        }
        else
            sb.AppendLine("  Clip        -");

        if (g.Transition is { } tn)
        {
            var tr = tn.Transition;
            sb.AppendLine($"  Transition  #{tr.Id}  {tr.Start}..{tr.End}");
            sb.AppendLine($"              edge {(tn.Hit.Edge?.ToString() ?? "-")}  zone {(tn.Hit.EdgeZone?.ToString() ?? "-")}  hotspot {tn.Hit.IsOverHotspot}  {(tn.IsPrimary ? "primary" : "click-through")}");
        }
        else
            sb.AppendLine("  Transition  -");

        if (g.Marker is { } mk)
            sb.AppendLine($"  Marker      #{mk.Hit.Marker.Id}  frame {mk.Hit.Marker.Start}  \"{mk.Hit.Marker.Name}\"");
        else
            sb.AppendLine("  Marker      -");

        // The raw TimelineCanvasHit: every sub-hit found under the pointer, not just the winning one
        sb.AppendLine($"canvas hit  primary {hit.TargetType}");
        sb.AppendLine($"  ClipHit        {(hit.ClipHit is { } ch ? $"#{ch.Clip.Id} edge {(ch.Edge?.ToString() ?? "-")} zone {(ch.EdgeZone?.ToString() ?? "-")}" : "-")}");
        sb.AppendLine($"  TransitionHit  {(hit.TransitionHit is { } th ? $"#{th.Transition.Id} edge {(th.Edge?.ToString() ?? "-")} zone {(th.EdgeZone?.ToString() ?? "-")} hotspot {th.IsOverHotspot}" : "-")}");
        sb.AppendLine($"  MarkerHit      {(hit.MarkerHit is { } mh ? $"#{mh.Marker.Id}" : "-")}");
        sb.AppendLine($"  TrackLaneHit   {(hit.TrackLaneHit is { } lh ? lh.Track.Label : "-")}");
        sb.AppendLine($"  Gap            {(hit.Gap is { } gp ? $"#{gp.Id} {gp.Start}..{gp.End}" : "-")}");
        sb.AppendLine($"pointer   {(s.Pointer is { } p ? $"{p.X:F0}, {p.Y:F0}" : "outside canvas")}");
        sb.AppendLine($"frame     {(s.Pointer.HasValue ? hit.Frame.ToString() : "-")}");
        sb.AppendLine($"version   {s.Version}");

        var views = TimelineContext.Instance.ActiveState?.Clips;
        if (views != null)
        {
            var lit = new List<string>();
            foreach (var v in views)
            {
                if (v.HoverEdge != null || v.IsResizing)
                    lit.Add($"#{v.Model.Id}:{(v.IsResizing ? "resize " + v.ResizeEdge : "hover " + v.HoverEdge)}");
            }
            sb.Append($"lit       {(lit.Count == 0 ? "-" : string.Join(", ", lit))}");
        }

        _live.Text = sb.ToString();
    }
}
