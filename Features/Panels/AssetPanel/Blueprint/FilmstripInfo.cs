namespace SparkyEdit.AssetPanel;

using System.Collections.Generic;

public sealed class FilmstripInfo
{
    public int TileWidth { get; init; }
    public int TileHeight { get; init; }
    public double AspectRatio { get; init; }
    public int Columns { get; init; }
    public int Rows { get; init; }
    public int FramesPerSheet { get; init; }
    public int SheetWidth { get; init; }
    public int SheetHeight { get; init; }
    public double IntervalSeconds { get; init; }
    public int TotalFrames { get; init; }
    public int TotalSheets { get; init; }
    public IReadOnlyList<string> Sheets { get; init; } = [];
}
