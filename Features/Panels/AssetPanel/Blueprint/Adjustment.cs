namespace SparkyEdit.AssetPanel;

/// <summary>
/// An adjustment layer in the asset panel. Nothing to import or draw: it is ready the moment it is added (like a <see cref="PrimitiveAsset"/> or a <see cref="TextAsset"/>), and it carries no settings
/// of its own. It plays as a <see cref="SparkyEdit.TimelinePanel.Core.ClipType.Adjustment"/> clip, which has no picture: the shader effects of the Effects panel dropped on that clip are applied to
/// what lies UNDER it. Everything of the 3D scene (objects, models, 3D pictures, whatever their track) lies under it; of the 2D layers, only the clips on lower tracks do, because 2D layers are
/// drawn in track order. The clip's Opacity is how much of the result is mixed in (a master strength for the whole stack of effects).
/// The AUDIO effects of the Effects panel (equalizer, echo, reverb ...) dropped on the clip work the same way on sound: they are applied to the mix of every audio clip on a lower track, for as long as
/// the layer lasts (each effect's own Strength sets how much of it is heard; the Opacity is for the picture only).
/// Saved with the project by id and name only (Kind = AdjustmentLayer).
/// </summary>
public sealed class AdjustmentAsset : Asset
{
    public override AssetType Type => AssetType.AdjustmentLayer;
}
