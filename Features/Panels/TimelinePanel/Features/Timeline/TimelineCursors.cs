namespace SparkyEdit.TimelinePanel.Features;

using SparkyEdit.Features;
using SparkyEdit.Features.Cursors;
using Cursor = SparkyEdit.Features.Cursors.Cursor;

/// <summary>
/// Resolves a <see cref="TimelineCursor"/> to a real cursor, drawn at the current display scaling.
///
/// Usage:
///   CursorService.Instance.Set(TimelineCursors.Get(TimelineCursor.ClipTrimHead));
///   CursorService.Instance.Clear();
/// </summary>
public static class TimelineCursors
{
    public static Cursor Get(TimelineCursor cursor) =>
        CursorRenderer.Get(TimelineCursorShapes.For(cursor), CursorService.Instance.RenderScaling);
}
