namespace SparkyEdit.Features.Cursors;

using Avalonia.Input;
using System.Collections.Generic;
using Vec2 = System.Numerics.Vector2;

/// <summary>One filled part of a cursor. Colors are 0xAARRGGBB.</summary>
public sealed record CursorLayer(CursorPath Path, uint Color);

/// <summary>
/// The drawing of a cursor: filled layers (bottom to top) on a 32 x 32 design grid, one hotspot, and an outline that
/// is added automatically around everything. Turn it into a real cursor with <see cref="CursorRenderer.Get"/>; the
/// renderer scales it to the screen, so the same shape stays sharp at 100%, 150%, 200%...
///
/// Keep the artwork at least ~2 units away from the edge of the grid, otherwise the outline is clipped.
/// </summary>
/// <param name="Name">Unique name (also the cache key).</param>
/// <param name="Layers">Filled parts, drawn in order.</param>
/// <param name="Hotspot">The point that clicks, in design units.</param>
/// <param name="Fallback">Cursor used if the shape cannot be rendered.</param>
/// <param name="OutlineWidth">Outline thickness in design units (0 = none).</param>
/// <param name="OutlineColor">Outline color, 0xAARRGGBB.</param>
public sealed record CursorShape(
    string Name,
    IReadOnlyList<CursorLayer> Layers,
    Vec2 Hotspot,
    StandardCursorType Fallback = StandardCursorType.Arrow,
    float OutlineWidth = 1.25f,
    uint OutlineColor = 0xFF000000)
{
    /// <summary>Side of the square design grid, in design units (1 unit = 1 pixel at 100% scaling).</summary>
    public const float DesignSize = 32f;
}
