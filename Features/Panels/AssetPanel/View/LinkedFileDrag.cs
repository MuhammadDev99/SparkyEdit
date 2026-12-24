namespace SparkyEdit.AssetPanel;

using Avalonia.Input;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

/// <summary>
/// A drag of a file card from a linked Library disk folder onto the timeline.
/// Nothing is imported while dragging: <see cref="Ghost"/> provides a lightweight throw-away
/// asset preview, and the file is imported only on drop.
/// </summary>
public static class LinkedFileDrag
{
    private static readonly DataFormat<string> FilePathFormat =
        DataFormat.CreateStringApplicationFormat("sparkyedit-linked-file");

    private static Func<string, int?, int?, Task>? _place;
    private static IReadOnlyList<Asset>? _ghost;

    public static string? CurrentPath { get; private set; }
    public static IReadOnlyList<Asset>? Ghost => _ghost;
    public static event Action? Ended;

    public static void Begin(string filePath, Func<string, int?, int?, Task> place)
    {
        CurrentPath = filePath;
        _place = place;
        _ghost = [MakeGhostAsset(filePath)];
    }

    public static void End()
    {
        CurrentPath = null;
        _place = null;
        _ghost = null;
        Ended?.Invoke();
    }

    public static Task DropAsync(int frame, int track)
    {
        string? path = CurrentPath;
        Func<string, int?, int?, Task>? place = _place;
        return string.IsNullOrEmpty(path) || place == null ? Task.CompletedTask : place(path, frame, track);
    }

    public static DataTransfer CreateTransfer()
    {
        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(FilePathFormat, CurrentPath ?? string.Empty));
        return transfer;
    }

    private static Asset MakeGhostAsset(string filePath)
    {
        string name = Path.GetFileName(filePath);
        string ext = Path.GetExtension(filePath);

        if (Core.AudioExtensions.Contains(ext))
        {
            return new AudioAsset
            {
                Name = name,
                Metadata = new AudioMetadata { Duration = TimeSpan.FromSeconds(2.0), SampleRateHz = 48000, Channels = 2 },
            };
        }

        if (Core.VideoExtensions.Contains(ext))
        {
            return new VideoAsset
            {
                Name = name,
                Metadata = new VideoMetadata { Duration = TimeSpan.FromSeconds(5.0), Width = 1920, Height = 1080, FrameRate = 30.0 },
            };
        }

        return new ImageAsset { Name = name };
    }
}
