namespace SparkyEdit.AssetPanel;

/// <summary>
/// An imported 3D model (glTF / GLB, loose or inside a zip) in the asset panel. Shows as a "3D" asset like the built-in cube and sphere and plays as a
/// <see cref="SparkyEdit.TimelinePanel.Core.ClipType.ThreeD"/> clip; the clip's Transform (position, scale, rotation) moves and turns it.
/// <see cref="Asset.SourcePath"/> is the file the user imported (the zip, .gltf or .glb): it is what the project stores and relinks, like the media of a video.
/// The model itself is read from <see cref="ModelPath"/>, see <c>ModelImporter</c>.
/// </summary>
public sealed class ModelAsset : Asset
{
    public override AssetType Type => AssetType.ThreeD;

    /// <summary>
    /// The .gltf / .glb that is really read. Imported straight from a .gltf / .glb: the source file itself. Imported from a zip: the file inside the
    /// extracted copy in the cache folder (a .gltf needs its .bin and images next to it, so the zip is unpacked once). Empty / missing after a project
    /// was opened or the cache was cleared: <c>ModelImporter.ResolvePath</c> makes it again from <see cref="Asset.SourcePath"/>.
    /// </summary>
    public string ModelPath { get; set; } = string.Empty;

    /// <summary>Where the model is inside the zip (forward slashes), or null when the source is a .gltf / .glb file itself. Saved with the project.</summary>
    public string? Entry { get; set; }

    /// <summary>Number of triangles, for the asset panel's detail column. Saved with the project so the card does not need the model loaded.</summary>
    public int TriangleCount { get; set; }

    /// <summary>
    /// Diameter of the model's bounding sphere in the file's own units, the size it keeps in the scene (see <c>ScenePolicy.ModelUnitWorld</c>). Not saved: read from the model
    /// when first needed (<c>ModelImporter.DiameterOf</c>). 0 = not known yet.
    /// </summary>
    public float Diameter { get; set; }

    /// <summary>
    /// Multiplies the model's size from its file. glTF says 1 unit = 1 metre but many exporters use centimetres or anything else, so the size a file claims is often wrong:
    /// 0.01 turns centimetres into metres. 1 = the file's own size. Applies to every clip of the model. Saved with the project; change it through <c>AssetCore.NotifyModelChanged</c>.
    /// </summary>
    public double SizeMultiplier { get; set; } = 1.0;

    /// <summary>Size of the source file in bytes (the zip, .gltf or .glb).</summary>
    public long FileSizeBytes { get; set; }

    /// <summary>
    /// How the model's textures are sampled everywhere it is drawn (viewer, scene view, thumbnail). A setting of the asset, not of a clip: every clip of the model
    /// looks the same. Saved with the project. Change it through <c>AssetCore.NotifyModelChanged</c> so the project is marked unsaved and the pictures redraw.
    /// </summary>
    public SparkyEdit.PlaybackPipeline.SceneComposition.ModelTextureFilter TextureFilter { get; set; } = SparkyEdit.PlaybackPipeline.SceneComposition.ModelTextureFilter.Smooth;
}
