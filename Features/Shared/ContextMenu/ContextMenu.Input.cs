namespace SparkyEdit.Features;

using SparkyEdit.Helpers;

public class ContextMenuInput : IInputListener, ISingleton<ContextMenuInput>
{
    public static ContextMenuInput Instance { get; } = new();

    /// <summary>
    /// True while a menu is open and the pointer event belongs to it. The menu is a popup window, so the primary test is
    /// "did this event come from the menu's window" (it holds for every pixel of it, padding and border included); the
    /// tag lookup stays as a fallback for a menu hosted inside the main window.
    /// </summary>
    public static bool IsOverMenu(InputContext ctx) =>
        ContextMenuPortal.Instance.IsOpen
        && (ContextMenuView.IsMenuWindow(InputDispatcher.Instance.ActiveTopLevel)
            || HitTestHelper.TryHandleTag<ContextMenuOption>(ctx.IntersectingElementsSnapshot, _ => true));

    public bool Click(InputPhase phase, InputContext ctx)
    {
        var portal = ContextMenuPortal.Instance;
        if (!portal.IsOpen) return false;

        if (!IsOverMenu(ctx))
        {
            // A press anywhere else dismisses the menu; the press itself carries on to whatever is underneath
            if (phase == InputPhase.Begin)
                portal.Close();
            return false;
        }

        // Every press and release on the menu is consumed here, so nothing underneath ever sees it.
        // Picking an option is done by the menu's items themselves (see ContextMenuView.BuildItem).
        return true;
    }

    public void Drag(InputPhase phase, InputContext ctx)
    {
        // Click only claims the click. Without this, a press on the menu would also begin a scrub, marquee
        // or clip drag in the timeline underneath it. Capturing stops the dispatcher broadcasting the drag on.
        if (phase == InputPhase.Begin && IsOverMenu(ctx))
            InputDispatcher.Instance.CaptureDrag(this);
    }

    // The menu is anchored to the window, so it must not stay put while the timeline scrolls or zooms underneath it
    public void Wheel(double delta, InputContext ctx) => ContextMenuPortal.Instance.Close();

    public bool Shortcut(ShortcutAction action)
    {
        if (action is not (ShortcutAction.CancelInteraction or ShortcutAction.CancelDrag))
            return false;

        if (!ContextMenuPortal.Instance.IsOpen)
            return false;

        ContextMenuPortal.Instance.Close();
        return true;
    }
}
