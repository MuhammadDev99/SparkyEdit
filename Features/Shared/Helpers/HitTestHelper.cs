namespace SparkyEdit.Helpers;

using Avalonia.Controls;
using System;
using System.Collections.Immutable;

public static class HitTestHelper
{
    /// <summary>
    /// Checks if any visual in the intersecting list is a Control with a Tag of the specified type.
    /// If found, executes the provided action and returns true (consuming the event).
    /// </summary>
    public static bool TryHandleTag<T>(
        ImmutableArray<IntersectingElement> elements,
        Func<T, bool> action) where T : class
    {
        if (elements.IsDefaultOrEmpty) return false;

        foreach (var element in elements)
        {
            // 'Tag' is a property of Control, so we pattern-match against Control first
            if (element.element is Control { Tag: T tag })
            {
                if (action(tag))
                {
                    return true; // Event consumed
                }
            }
        }
        return false;
    }
}