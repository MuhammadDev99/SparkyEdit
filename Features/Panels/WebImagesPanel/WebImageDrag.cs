namespace SparkyEdit.WebImagesPanel;

using Avalonia.Input;
using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

/// <summary>
/// A drag of a web image card from the Web Images panel to the timeline.
/// The image is only downloaded and imported when the card is DROPPED (a cancelled drag leaves nothing in the project).
/// While dragging over the timeline, <see cref="Ghost"/> provides a throw-away <see cref="ImageAsset"/> preview.
/// </summary>
public static class WebImageDrag
{
    private static readonly DataFormat<string> ImageId = DataFormat.CreateStringApplicationFormat("sparkyedit-web-image");

    private static Func<WebImageResult, int?, int?, Task>? _place;
    private static IReadOnlyList<Asset>? _ghost;

    /// <summary>The web image currently being dragged, or null when no web image drag is active.</summary>
    public static WebImageResult? Current { get; private set; }

    /// <summary>The stand-in asset list used by the timeline to draw a drag ghost.</summary>
    public static IReadOnlyList<Asset>? Ghost => _ghost;

    /// <summary>Raised when the drag ends (dropped or cancelled), so the timeline can clear its preview.</summary>
    public static event Action? Ended;

    public static void Begin(WebImageResult item, Func<WebImageResult, int?, int?, Task> place)
    {
        Current = item;
        _place = place;
        _ghost = [new ImageAsset { Name = string.IsNullOrWhiteSpace(item.Title) ? "Web Image" : item.Title }];
    }

    public static void End()
    {
        Current = null;
        _place = null;
        _ghost = null;
        Ended?.Invoke();
    }

    /// <summary>Called by the timeline when dropped at <paramref name="frame"/> / <paramref name="track"/>.</summary>
    public static Task DropAsync(int frame, int track)
    {
        WebImageResult? item = Current;
        Func<WebImageResult, int?, int?, Task>? place = _place;
        return item == null || place == null ? Task.CompletedTask : place(item, frame, track);
    }

    public static DataTransfer CreateTransfer()
    {
        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(ImageId, Current?.Id ?? string.Empty));
        return transfer;
    }
}
