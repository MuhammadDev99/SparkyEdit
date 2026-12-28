using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using SparkyEdit.Helpers;

namespace SparkyEdit.Features;

public class ContextMenuPortal : IContextMenuOperations, ISingleton<ContextMenuPortal>
{
    public static ContextMenuPortal Instance { get; } = new();

    public IReadOnlyList<ContextMenuOption> Options { get; private set; } = [];

    public bool IsOpen => Options.Count > 0;

    public event Action<UIPoint, IReadOnlyList<ContextMenuOption>>? Opened;
    public event Action? Closed;

    private ContextMenuPortal() { }

    public void Show(UIPoint position, IReadOnlyList<ContextMenuOption> options)
    {
        options = Normalize(options);
        if (options.Count == 0)
            return;

        // Only one menu at a time: opening a second one replaces the first
        Close();

        Options = options;
        Opened?.Invoke(position, options);
    }

    public void Close()
    {
        if (!IsOpen)
            return;

        Options = [];
        Closed?.Invoke();
    }

    /// <summary>
    /// Called by ContextMenuInput when an option is pressed. Closes first, then runs the option,
    /// so the portal is already in a clean state whatever the action does.
    /// </summary>
    private static string Caller()
    {
        var frames = new StackTrace(2, false).GetFrames();
        return string.Join(" <- ", frames.Take(5).Select(f =>
        {
            var m = f.GetMethod();
            return $"{m?.DeclaringType?.Name}.{m?.Name}";
        }));
    }

    /// <summary>Drops leading, trailing and doubled separators (callers build menus from optional groups).</summary>
    private static IReadOnlyList<ContextMenuOption> Normalize(IReadOnlyList<ContextMenuOption> options)
    {
        List<ContextMenuOption> result = new(options.Count);
        foreach (ContextMenuOption option in options)
        {
            if (option.IsSeparator && (result.Count == 0 || result[^1].IsSeparator))
                continue;
            if (option.HasSubmenu)
            {
                IReadOnlyList<ContextMenuOption> children = Normalize(option.Children!);
                if (children.Count == 0)
                    continue;
                result.Add(new ContextMenuOption
                {
                    Text = option.Text,
                    OnSelected = option.OnSelected,
                    Shortcut = option.Shortcut,
                    IsEnabled = option.IsEnabled,
                    Icon = option.Icon,
                    IconDraw = option.IconDraw,
                    IsDestructive = option.IsDestructive,
                    Children = children,
                });
                continue;
            }
            result.Add(option);
        }

        while (result.Count > 0 && result[^1].IsSeparator)
            result.RemoveAt(result.Count - 1);

        return result;
    }

    internal void Select(ContextMenuOption option)
    {
        if (option.IsSeparator || !option.IsEnabled || option.HasSubmenu)
            return;

        Close();
        option.OnSelected();
    }
}
