namespace SparkyEdit.AssetPanel;

using System;

/// <summary>
/// Which letters the Text Style panel changes: the selection of the typing session while it is on, else the range that was marked when the typing ended
/// (<see cref="TextAsset.HoldStart"/>), so clicking a field of the panel (which takes the keyboard away from the viewer) does not lose the selection.
/// Holding is UI state only: not saved, and cleared when the panel is left or an export starts.
/// </summary>
public static class TextStyleTarget
{
    public static TextAsset? HoldAsset { get; private set; }

    private static bool s_enabled;

    /// <summary>True while the Text Style tab is on screen. Only then is a selection kept marked after the typing ends (otherwise a dimmed highlight would stay on the picture for nothing).</summary>
    public static bool Enabled
    {
        get => s_enabled;
        set
        {
            if (s_enabled == value)
                return;
            s_enabled = value;
            if (!value)
                Clear();
        }
    }

    /// <summary>The target changed (a range was marked or cleared): the panel shows the new header and values.</summary>
    public static event Action? Changed;

    public static void Hold(TextAsset asset, int start, int end)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (!s_enabled)
            end = start = -1;
        if (HoldAsset != null && !ReferenceEquals(HoldAsset, asset))
            HoldAsset.SetHold(-1, -1);

        HoldAsset = end > start ? asset : null;
        asset.SetHold(start, end);
        Changed?.Invoke();
    }

    public static void Clear()
    {
        TextAsset? asset = HoldAsset;
        HoldAsset = null;
        asset?.SetHold(-1, -1);
        if (asset != null)
            Changed?.Invoke();
    }

    /// <summary>
    /// The range to style: <paramref name="start"/> &lt; <paramref name="end"/> when letters are selected. False when only a caret or nothing is there (the panel then styles the whole text).
    /// </summary>
    public static bool TryGetRange(out TextAsset asset, out int start, out int end)
    {
        if (TextEditSession.Asset is { } live && live.Caret >= 0 && live.SelectionAnchor >= 0 && live.SelectionAnchor != live.Caret)
        {
            asset = live;
            start = Math.Min(live.Caret, live.SelectionAnchor);
            end = Math.Max(live.Caret, live.SelectionAnchor);
            return true;
        }

        if (HoldAsset is { } held && held.HoldEnd > held.HoldStart)
        {
            asset = held;
            start = held.HoldStart;
            end = held.HoldEnd;
            return true;
        }

        asset = null!;
        start = end = -1;
        return false;
    }
}
