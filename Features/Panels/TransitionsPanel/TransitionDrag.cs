namespace SparkyEdit.TransitionsPanel;

using Avalonia.Input;
using SparkyEdit.AssetPanel;
using System;

/// <summary>
/// A transition drag from the transitions panel to a clip on the timeline. Both ends live in this process, so the look travels through
/// <see cref="Current"/>; the OS drag only needs some payload (a private app format other programs ignore). Same idea as <see cref="AssetDrag"/>.
/// </summary>
public static class TransitionDrag
{
    private static readonly DataFormat<string> TransitionName = DataFormat.CreateStringApplicationFormat("sparkyedit-transition");

    /// <summary>The look being dragged, or null when no transition drag is running.</summary>
    public static TransitionDefinition? Current { get; private set; }

    public static void Begin(TransitionDefinition definition) => Current = definition;

    /// <summary>Raised when the drag is over (dropped or cancelled).</summary>
    public static event Action? Ended;

    public static void End()
    {
        Current = null;
        Ended?.Invoke();
    }

    /// <summary>The payload handed to the OS drag. The only place that builds an outgoing transition data transfer.</summary>
    public static DataTransfer CreateTransfer()
    {
        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(TransitionName, Current?.Id ?? string.Empty));
        return transfer;
    }
}
