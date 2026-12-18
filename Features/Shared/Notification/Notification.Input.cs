namespace SparkyEdit.Features;

using SparkyEdit.Helpers;

public class NotificationInput : IInputListener, ISingleton<NotificationInput>
{
    public static NotificationInput Instance { get; } = new();

    public bool Click(InputPhase phase, InputContext ctx)
    {
        bool overClose = HitTestHelper.TryHandleTag<NotificationCloseTag>(
            ctx.IntersectingElementsSnapshot, _ => true);

        if (!overClose) return false;

        if (phase == InputPhase.End)
        {
            HitTestHelper.TryHandleTag<NotificationCloseTag>(
                ctx.IntersectingElementsSnapshot,
                tag => { NotificationPortal.Instance.Close(tag.Notification); return true; });
        }

        return true;
    }
}