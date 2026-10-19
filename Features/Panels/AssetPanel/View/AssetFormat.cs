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
    public static string TypeName(AssetType t) => t == AssetType.ThreeD ? "3D" : t.ToString();

    public static IBrush TypeBrush(AssetType t) => t switch
    {
        AssetType.Video => ThemeColors.Primary[8],
        AssetType.Audio => ThemeColors.Success[8],
        AssetType.Image => ThemeColors.Warning[8],
        AssetType.Sequence => ThemeColors.Cyan[8],
        AssetType.ThreeD => ThemeColors.GetLabelRamp(SparkyEdit.TimelinePanel.Core.LabelColor.Purple)[8],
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
