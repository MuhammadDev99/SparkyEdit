namespace SparkyEdit.ScriptPanel.Api;

using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel.Core;
using System;

/// <summary>
/// A media file, text, 3D shape or sequence in the project's asset pool (the asset panel). Get one with <c>Sparky.Assets.Import(path)</c> or <c>Sparky.Assets.Find(name)</c>,
/// then put it on the timeline with <c>Sparky.Timeline.AddClip(asset, track, start)</c>.
/// </summary>
public sealed class AssetHandle
{
    internal AssetHandle(Asset asset) => Asset = asset;

    internal Asset Asset { get; }

    public int Id => Asset.Id;

    public string Name => Asset.Name;

    /// <summary>"Video", "Audio", "Image", "Text", "Sequence", "Shape" (cube, sphere, light, camera), "Model" (imported 3D) or "Other".</summary>
    public string Type => Kind(Asset);

    /// <summary>The file the asset was imported from (empty for text, shapes and sequences).</summary>
    public string Path => Asset.SourcePath;

    /// <summary>Length in seconds for video, audio and sequences; 0 for stills, text and shapes (they can be any length).</summary>
    public double Duration =>
        Asset switch
        {
            VideoAsset v => v.Metadata?.Duration.TotalSeconds ?? 0,
            AudioAsset a => a.Metadata?.Duration.TotalSeconds ?? 0,
            CustomAsset c => c.Manifest?.Duration ?? 0,
            SequenceAsset s => Ui.Run(() => s.DurationFrames / Math.Max(1.0, s.Timeline.FrameRate.ToFps())),
            _ => 0,
        };

    /// <summary>Picture width in pixels (video and images), else 0.</summary>
    public int Width =>
        Asset switch
        {
            VideoAsset v => v.Metadata?.Width ?? 0,
            ImageAsset i => i.Metadata?.Width ?? 0,
            CustomAsset c => c.Manifest?.Width ?? 0,
            _ => 0,
        };

    public int Height =>
        Asset switch
        {
            VideoAsset v => v.Metadata?.Height ?? 0,
            ImageAsset i => i.Metadata?.Height ?? 0,
            CustomAsset c => c.Manifest?.Height ?? 0,
            _ => 0,
        };

    /// <summary>True for a video that has a sound track (it is added to the timeline together with its audio).</summary>
    public bool HasAudio => Asset is VideoAsset v && v.AudioProjectItems.Count > 0;

    public override string ToString() => $"Asset #{Id} {Type} \"{Name}\"" + (Duration > 0 ? $" {Duration:0.##}s" : string.Empty);

    internal static string Kind(Asset asset) =>
        asset switch
        {
            VideoAsset => "Video",
            AudioAsset => "Audio",
            ImageAsset => "Image",
            TextAsset => "Text",
            EditedClipAsset => "EditedClip",
            SequenceAsset => "Sequence",
            PrimitiveAsset => "Shape",
            AdjustmentAsset => "Adjustment Layer",
            TemplateAsset => "Template",
            ModelAsset => "Model",
            CustomAsset => "Custom",
            _ => "Other",
        };
}
