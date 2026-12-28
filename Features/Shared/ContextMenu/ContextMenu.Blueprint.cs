using System;
using System.Collections.Generic;

namespace SparkyEdit.Features;

public class ContextMenuOption
{
    public required string Text { get; init; }

    /// <summary>
    /// Runs when the option is pressed. The menu is already closed by then, so the action is free to
    /// open another menu, show a notification or change the selection.
    /// </summary>
    public required Action OnSelected { get; init; }

    /// <summary>Optional right-aligned hint, e.g. "Ctrl+C". Display only: the shortcut itself is handled elsewhere.</summary>
    public string? Shortcut { get; init; }

    /// <summary>A disabled row is dimmed and ignores presses (the menu stays open).</summary>
    public bool IsEnabled { get; init; } = true;

    /// <summary>Optional small icon left of the text. When any row of a menu has one, every row reserves the space so the texts stay aligned.</summary>
    public MenuIcon Icon { get; init; } = MenuIcon.None;

    /// <summary>Optional icon drawn on the shared 24 x 24 icon grid (e.g. an <c>AssetIcons</c> member); used instead of <see cref="Icon"/> when set. Drawn 16 x 16.</summary>
    public global::SparkyEdit.TimelinePanel.Helpers.IconDrawAction? IconDraw { get; init; }

    /// <summary>Delete-style row: icon and text are tinted red.</summary>
    public bool IsDestructive { get; init; }

    /// <summary>A thin divider line instead of a row. Never selectable.</summary>
    public bool IsSeparator { get; init; }

    /// <summary>Optional child items shown in a cascading side submenu when hovered or clicked.</summary>
    public IReadOnlyList<ContextMenuOption>? Children { get; init; }

    /// <summary>True when this row opens a side submenu.</summary>
    public bool HasSubmenu => Children is { Count: > 0 };

    public static ContextMenuOption Separator => new() { Text = string.Empty, OnSelected = static () => { }, IsSeparator = true };
}

/// <summary>The icons a menu row can show (drawn with vectors in ContextMenuView).</summary>
public enum MenuIcon
{
    None,
    Diamond, // Linear key
    Square, // Hold key
    Trash, // delete the selected item(s)
    Track, // one keyframe lane
    Lanes, // all lanes of an effect
    Curve, // the speed curve of a keyframe segment
}

public interface IContextMenuOperations
{
    /// <summary>Opens the menu at a window-space position. Does nothing for an empty list.</summary>
    void Show(UIPoint position, IReadOnlyList<ContextMenuOption> options);
    void Close();
}
