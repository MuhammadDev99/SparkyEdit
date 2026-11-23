namespace SparkyEdit.TextEffectsPanel;

using Avalonia.Input;
using System;

/// <summary>
/// A text effect drag from the Text Effects panel (also shown in the Transitions tab, Text mode) to a text clip on the timeline. Both ends live in this process, so the preset travels through
/// <see cref="Current"/>; the OS drag only needs some payload (a private app format other programs ignore). Same idea as <c>EffectDrag</c> and <c>TransitionDrag</c>.
/// </summary>
public static class TextEffectDrag
{
    private static readonly DataFormat<string> PresetName = DataFormat.CreateStringApplicationFormat("sparkyedit-text-effect");

    /// <summary>The preset being dragged, or null when no text effect drag is running.</summary>
    public static TextEffectPreset? Current { get; private set; }

    public static void Begin(TextEffectPreset preset) => Current = preset;

    /// <summary>Raised when the drag is over (dropped or cancelled).</summary>
    public static event Action? Ended;

    public static void End()
    {
        Current = null;
        Ended?.Invoke();
    }

    /// <summary>The payload handed to the OS drag. The only place that builds an outgoing text effect data transfer.</summary>
    public static DataTransfer CreateTransfer()
    {
        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(PresetName, Current?.Id ?? string.Empty));
        return transfer;
    }
}
