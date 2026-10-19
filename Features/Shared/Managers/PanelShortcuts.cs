namespace SparkyEdit;

using Avalonia.Input;
using System.Collections.Generic;

/// <summary>
/// A panel that owns its own keyboard shortcuts. The ShortcutManager asks the handler of <see cref="SparkyContext.FocusedPanel"/>
/// (and only that one) before it looks at its own timeline map: while the effect controls are focused the timeline's keys are
/// ignored, while the timeline is focused the effect controls' keys are never even looked at.
/// </summary>
public interface IPanelShortcutHandler
{
    AppPanel Panel { get; }

    /// <summary>true = the key was a shortcut of this panel and has been executed (the caller marks the event handled).</summary>
    bool TryHandle(KeyEventArgs e);
}

public static class PanelShortcuts
{
    private static readonly List<IPanelShortcutHandler> Handlers = [];

    public static void Register(IPanelShortcutHandler handler)
    {
        if (!Handlers.Contains(handler))
            Handlers.Add(handler);
    }

    public static void Unregister(IPanelShortcutHandler handler) => Handlers.Remove(handler);

    /// <summary>Offers the key to the handlers of <paramref name="focused"/> only.</summary>
    public static bool TryHandle(AppPanel focused, KeyEventArgs e)
    {
        if (focused == AppPanel.None)
            return false;

        for (int i = 0; i < Handlers.Count; i++)
        {
            if (Handlers[i].Panel == focused && Handlers[i].TryHandle(e))
                return true;
        }
        return false;
    }
}
