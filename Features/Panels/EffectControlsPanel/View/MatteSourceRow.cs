namespace SparkyEdit.EffectControlsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>
/// Draggable Matte Source row inside the Opacity effect card, using the same <see cref="ClipSourceField"/> pickwhip handle
/// as <see cref="LinkRow"/> so the user can drag onto any visual clip on the timeline (or Reset back to Track Above).
/// </summary>
internal sealed class MatteSourceRow : Grid
{
    private readonly EffectRef _fx;
    private readonly IParamEditor _editor;
    private readonly ClipSourceField _field = new();

    public MatteSourceRow(EffectRef fx, IParamEditor editor)
    {
        _fx = fx;
        _editor = editor;
        ColumnDefinitions = new ColumnDefinitions("118,*");
        Margin = new Thickness(0, 2, 0, 2);

        var label = new TextBlock
        {
            Text = "Matte Source",
            FontSize = 12,
            Foreground = ThemeColors.Neutral[13],
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(22, 0, 0, 0),
        };
        SetColumn(_field, 1);
        Children.Add(label);
        Children.Add(_field);

        _field.BeginDrag = MakeDragRequest;
        _field.ResetRequested += OnReset;
    }

    private static TlClip? ClipOf()
    {
        foreach (TlClip clip in TimelineEditor.Clips.GetSelected())
        {
            if (clip.Type != ClipType.Adjustment)
                return clip;
        }
        return null;
    }

    public void Refresh()
    {
        TlClip? clip = ClipOf();
        IsVisible = clip != null;
        if (clip == null)
            return;

        int matteMode = (int)Math.Round(ClipEffects.Get(clip.Effects, _fx, "trackMatte", 0).X);
        int matteClipId = (int)Math.Round(ClipEffects.Get(clip.Effects, _fx, "matteClip", 0).X);
        TlClip? src = matteClipId > 0 ? LinkResolver.ResolveSource(clip, matteClipId) : null;

        string text = matteClipId <= 0
            ? "None (drag onto clip)"
            : src == null
                ? "(clip is gone)"
                : src.Asset?.Name ?? $"Clip {src.Id}";
        bool dim = matteClipId <= 0 || matteMode <= 0 || src == null;
        _field.Set(text, dim, canReset: matteClipId > 0);
    }

    private static string? CheckMatteClip(TlClip owner, TlClip dropped)
    {
        if (ReferenceEquals(owner, dropped))
            return "A clip cannot matte itself.";
        if (dropped.Type is not (ClipType.Video or ClipType.Image or ClipType.Text or ClipType.Sequence or ClipType.Particles or ClipType.Custom or ClipType.Project))
            return "Matte Source must be a visual clip (Video, Image, Text, Sequence, or Particles).";
        return null;
    }

    private LinkSourceRequest? MakeDragRequest()
    {
        TlClip? owner = ClipOf();
        return owner == null ? null : new LinkSourceRequest(owner, d => CheckMatteClip(owner, d), OnDropped);
    }

    private void OnDropped(TlClip dropped)
    {
        TlClip? owner = ClipOf();
        if (owner == null || CheckMatteClip(owner, dropped) != null)
            return;

        int matteMode = (int)Math.Round(ClipEffects.Get(owner.Effects, _fx, "trackMatte", 0).X);
        if (matteMode <= 0)
        {
            _editor.CommitMany(_fx,
            [
                ("matteClip", new ParamValue(dropped.Id), Components.X),
                ("trackMatte", new ParamValue(1), Components.X),
            ], "Track Matte: choose source clip");
        }
        else
        {
            _editor.Commit(_fx, "matteClip", new ParamValue(dropped.Id), Components.X);
        }
    }

    private void OnReset()
    {
        _editor.CommitMany(_fx,
        [
            ("matteClip", new ParamValue(0), Components.X),
            ("trackMatte", new ParamValue(0), Components.X),
        ], "Track Matte: clear");
    }
}
