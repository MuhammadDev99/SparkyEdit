namespace SparkyEdit.AssetPanel;

using Avalonia.Input;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// An asset drag from the panel to the timeline. Both ends live in this process, so the assets themselves travel
/// through <see cref="Current"/>; the OS drag only needs some payload (a private app format other programs ignore).
/// Kept apart from the panel so the timeline can read it without knowing anything about cards.
/// </summary>
public static class AssetDrag
{
    private static readonly DataFormat<string> AssetIds = DataFormat.CreateStringApplicationFormat("sparkyedit-assets");

    /// <summary>The assets being dragged, or null when no asset drag is running.</summary>
    public static IReadOnlyList<Asset>? Current { get; private set; }

    public static void Begin(IReadOnlyList<Asset> assets)
    {
        Current = assets;
        // Card tooltips stay off until the pointer really enters a card again (see AssetPanelContext)
        AssetPanelContext.Instance.TooltipsSuppressed = true;
        AssetPanelContext.Instance.IsDraggingAssets = true;
    }

    /// <summary>Raised when the drag is over (dropped or cancelled), so the timeline can drop its preview.</summary>
    public static event System.Action? Ended;

    public static void End()
    {
        Current = null;
        AssetPanelContext.Instance.IsDraggingAssets = false;
        Ended?.Invoke();
    }

    /// <summary>The payload handed to the OS drag. The only place that builds an outgoing Avalonia data transfer.</summary>
    public static DataTransfer CreateTransfer()
    {
        string ids = Current == null ? string.Empty : string.Join(',', Current.Select(a => a.Id));

        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(AssetIds, ids));
        return transfer;
    }
}
