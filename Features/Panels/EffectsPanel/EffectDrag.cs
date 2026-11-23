namespace SparkyEdit.EffectsPanel;

using Avalonia.Input;
using SparkyEdit.AssetPanel;
using System;

/// <summary>
/// An effect drag from the Effects panel to a clip on the timeline. Both ends live in this process, so the effect travels through
/// <see cref="Current"/>; the OS drag only needs some payload (a private app format other programs ignore). Same idea as <c>TransitionDrag</c> and <see cref="AssetDrag"/>.
/// </summary>
public static class EffectDrag
{
    private static readonly DataFormat<string> EffectName = DataFormat.CreateStringApplicationFormat("sparkyedit-effect");

    /// <summary>The effect being dragged, or null when no effect drag is running.</summary>
    public static ShaderEffectDefinition? Current { get; private set; }

    public static void Begin(ShaderEffectDefinition definition)
    {
        Current = definition;
        EffectImageSets.Prefetch(definition.ImageSets); // decode its images while the card is on its way to the clip
    }

    /// <summary>Raised when the drag is over (dropped or cancelled).</summary>
    public static event Action? Ended;

    public static void End()
    {
        Current = null;
        Ended?.Invoke();
    }

    /// <summary>The payload handed to the OS drag. The only place that builds an outgoing effect data transfer.</summary>
    public static DataTransfer CreateTransfer()
    {
        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(EffectName, Current?.Id ?? string.Empty));
        return transfer;
    }
}
