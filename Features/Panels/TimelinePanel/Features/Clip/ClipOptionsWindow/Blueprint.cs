using SparkyEdit.TimelinePanel.Core;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SparkyEdit.TimelinePanel.Features;

/// <summary>A colour edit. <see cref="Color"/> null = back to the clip type's default colour.</summary>
public readonly record struct ClipColorChange(LabelColor? Color);

/// <summary>What the user changed. A null field means "leave it alone" (colour has its own wrapper because "default" is a real value).</summary>
/// <remarks>
/// <see cref="Length"/> (frames) is the new length of every clip that can have one; limited clips (video, audio) change speed.
/// <see cref="Gap"/> (frames) is the space between neighbouring selected clips.
/// <see cref="Speed"/> (1 = normal, 2 = twice as fast) is set when the user typed a speed instead of a length: video / audio clips
/// get their own source span divided by it (so the length differs per clip). When it is set, <see cref="Length"/> is null.
/// </remarks>
public sealed record ClipOptionsWindowResult(
    ClipColorChange? Color = null,
    bool? IsEnabled = null,
    bool? FxEnabled = null,
    int? Length = null,
    int? Gap = null,
    double? Speed = null
);

public interface IClipOptionsWindowOperations
{
    // Resolves to null when the user cancels or changes nothing; null fields in the result mean "unchanged".
    Task<ClipOptionsWindowResult?> Customize(IReadOnlyList<Clip> clips);
    void Close();
}
