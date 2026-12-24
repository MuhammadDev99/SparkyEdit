namespace SparkyEdit.AssetPanel;

using Avalonia.Media;
using SparkyEdit.Themes;
using System;

/// <summary>Display helpers for the asset panel: labels, colours and number formatting.</summary>
internal static class AssetFormat
{
    public static string Duration(TimeSpan d) =>
        d.TotalHours >= 1
            ? $"{(int)d.TotalHours}:{d.Minutes:00}:{d.Seconds:00}"
            : $"{(int)d.TotalMinutes}:{d.Seconds:00}";

    public static string Size(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1)
        {
            v /= 1024;
            i++;
        }
        return i == 0 ? $"{bytes} B" : $"{v:0.#} {units[i]}";
    }

    /// <summary>Readable type name, used in tooltips now that the type is shown as an icon.</summary>
    public static string TypeName(AssetType t) => t == AssetType.ThreeD ? "3D" : t == AssetType.AdjustmentLayer ? "Adjustment Layer" : t == AssetType.Template ? "Template" : t == AssetType.Caption ? "Captions (SRT)" : t == AssetType.EditedClip ? "Edited Clip" : t == AssetType.SharedTransform ? "Shared Transform" : t == AssetType.Material ? "PBR Material" : t.ToString();

    public static IBrush TypeBrush(AssetType t) => t switch
    {
        AssetType.Video => ThemeColors.Primary[8],
        AssetType.Audio => ThemeColors.Success[8],
        AssetType.Image => ThemeColors.Warning[8],
        AssetType.Sequence => ThemeColors.Cyan[8],
        AssetType.Project => ThemeColors.GetLabelRamp(SparkyEdit.TimelinePanel.Core.LabelColor.Indigo)[8],
        AssetType.EditedClip => ThemeColors.Primary[6],
        AssetType.Text => ThemeColors.Success[7],
        AssetType.AdjustmentLayer => ThemeColors.GetLabelRamp(SparkyEdit.TimelinePanel.Core.LabelColor.Amber)[8],
        AssetType.Template => ThemeColors.GetLabelRamp(SparkyEdit.TimelinePanel.Core.LabelColor.Cyan)[8],
        AssetType.SharedTransform => ThemeColors.Cyan[7],
        AssetType.Material => ThemeColors.GetLabelRamp(SparkyEdit.TimelinePanel.Core.LabelColor.Amber)[7],
        AssetType.ThreeD => ThemeColors.GetLabelRamp(SparkyEdit.TimelinePanel.Core.LabelColor.Purple)[8],
        AssetType.Track => ThemeColors.GetLabelRamp(SparkyEdit.TimelinePanel.Core.LabelColor.Orange)[8],
        AssetType.Roto => ThemeColors.GetLabelRamp(SparkyEdit.TimelinePanel.Core.LabelColor.Red)[8],
        AssetType.Caption => ThemeColors.Cyan[6],
        AssetType.Depth => ThemeColors.GetLabelRamp(SparkyEdit.TimelinePanel.Core.LabelColor.Purple)[7],
        AssetType.Transition => ThemeColors.GetLabelRamp(SparkyEdit.TimelinePanel.Core.LabelColor.Indigo)[7],
        _ => ThemeColors.Neutral[8],
    };

    public static string StageLabel(ProcessingStage s) => s switch
    {
        ProcessingStage.Queued => "Queued",
        ProcessingStage.VideoProxy => "Video proxy",
        ProcessingStage.AudioConform => "Audio",
        ProcessingStage.AudioPeaks => "Waveform",
        ProcessingStage.ImageProxy => "Image proxy",
        ProcessingStage.Filmstrip => "Filmstrip",
        ProcessingStage.Poster => "Poster",
        ProcessingStage.Completed => "Ready",
        ProcessingStage.Failed => "Failed",
        ProcessingStage.Model => "3D model",
        _ => "Processing",
    };
}
