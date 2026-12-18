using SparkyEdit.TimelinePanel.Core;

namespace SparkyEdit.AssetPanel;

/// <summary>
/// A shared transform in the asset panel: ONE movement (position, rotation, scale and a pivot) that any number of clips can share. A clip that has it
/// (<see cref="Clip.SharedTransform"/>) is drawn with its own transform FIRST and this one on top, so the clips keep their own layer height, blend mode,
/// trim and animation, and move together. Editing it edits it for every clip that uses it. A second group is a second asset. A clip has at most one.
///
/// The movement is stored like a clip's Transform effect (<see cref="Effects"/> holds the Transform effect of <see cref="EffectRegistry.Transform"/>), with two differences:
///   - its keyframes are measured in frames of the TIMELINE the clips sit in (not clip-local), so every member gets exactly the same movement at the same moment,
///     whenever the member starts;
///   - Anchor is the pivot of the whole group and does NOT move the members: Position is how far the group has moved from where it started. With everything at its
///     default the group does nothing.
/// Position and Anchor are percentages of the canvas (as a clip's Position is), so a pivot is placed where a clip's anchor would be put on the canvas.
///
/// Nothing to import or draw: it is ready the moment it is added (like an <see cref="AdjustmentAsset"/>). Saved with the project by id, name and its Transform parameters (Kind = SharedTransform).
/// </summary>
/// <summary>Where the members of a shared transform turn and scale from.</summary>
public enum SharedPivotMode
{
    /// <summary>One shared point (the group's Pivot): the members swing around it together, like pictures glued to one board. The default.</summary>
    Median = 0,

    /// <summary>Each member turns and scales around its OWN centre while still moving together (the group's Position is shared). The Pivot is not used.</summary>
    Individual = 1,
}

public sealed class SharedTransformAsset : Asset
{
    /// <summary>Where the members turn and scale from (the dropdown of the Shared Transform section). Edit through <see cref="SharedTransforms"/> so the change is undoable.</summary>
    public SharedPivotMode PivotMode { get; set; }

    public override AssetType Type => AssetType.SharedTransform;

    /// <summary>The Transform effect parameters (immutable, swapped on every edit; null = the group does nothing). Edit through <see cref="SharedTransforms"/> so the change is undoable.</summary>
    public ClipEffects? Effects { get; set; }
}
