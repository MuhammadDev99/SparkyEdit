namespace SparkyEdit.Features.Cursors;

using Avalonia.Input;

/// <summary>General purpose cursors that any panel can use with <see cref="CursorService"/>.</summary>
public static class StandardCursors
{
    // ==========================================
    // STANDARD WORKFLOW CURSORS
    // ==========================================

    public static Cursor Arrow { get; } =
        new(StandardCursorType.Arrow, nameof(Arrow));

    public static Cursor Default { get; } = Arrow;

    public static Cursor Hand { get; } =
        new(StandardCursorType.Hand, nameof(Hand));

    public static Cursor Crosshair { get; } =
        new(StandardCursorType.Cross, nameof(Crosshair));

    public static Cursor Ibeam { get; } =
        new(StandardCursorType.Ibeam, nameof(Ibeam));

    public static Cursor Wait { get; } =
        new(StandardCursorType.Wait, nameof(Wait));

    public static Cursor NotAllowed { get; } =
        new(StandardCursorType.No, nameof(NotAllowed));

    public static Cursor DragMove { get; } =
        new(StandardCursorType.DragMove, nameof(DragMove));

    public static Cursor DragCopy { get; } =
        new(StandardCursorType.DragCopy, nameof(DragCopy));
}
