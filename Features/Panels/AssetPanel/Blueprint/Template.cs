namespace SparkyEdit.AssetPanel;

/// <summary>
/// A non-rendering template clip in the asset panel (see <see cref="SparkyEdit.TimelinePanel.Core.ClipType.Template"/>).
/// Drag it onto the timeline and configure its effects; other timeline clips can inherit from it live.
/// </summary>
public sealed class TemplateAsset : Asset
{
    public override AssetType Type => AssetType.Template;
}
