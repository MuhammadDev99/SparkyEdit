using SparkyEdit.TimelinePanel.Core;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SparkyEdit.TimelinePanel.Features;

/// <summary>What the user changed. A null field means "leave it alone" (an empty Name clears the names).</summary>
public sealed record MarkerOptionsWindowResult(LabelColor? Color = null, string? Name = null);

public interface IMarkerOptionsWindowOperations
{
    // Resolves to null when the user cancels; null fields in the result mean "unchanged".
    Task<MarkerOptionsWindowResult?> Customize(IReadOnlyList<Marker> markers);
    void Close();
}
