namespace SparkyEdit.TrackPanel;

using Avalonia.Input;
using SparkyEdit.Tracking;
using System;

/// <summary>
/// A track drag from the Track panel to a clip on the timeline. Both ends live in this process, so the track travels through <see cref="Current"/>; the OS drag only needs some payload
/// (a private app format other programs ignore). Same idea as <c>EffectDrag</c> and <c>TransitionDrag</c>.
/// </summary>
public static class TrackDrag
{
    private static readonly DataFormat<string> TrackName = DataFormat.CreateStringApplicationFormat("sparkyedit-track");

    /// <summary>The track being dragged, or null when no track drag is running.</summary>
    public static TrackAsset? Current { get; private set; }

    public static void Begin(TrackAsset asset) => Current = asset;

    /// <summary>Raised when the drag is over (dropped or cancelled).</summary>
    public static event Action? Ended;

    public static void End()
    {
        Current = null;
        Ended?.Invoke();
    }

    /// <summary>The payload handed to the OS drag. The only place that builds an outgoing track data transfer.</summary>
    public static DataTransfer CreateTransfer()
    {
        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(TrackName, Current?.Name ?? string.Empty));
        return transfer;
    }
}
