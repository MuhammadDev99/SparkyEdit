namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>How an imported model's texture is sampled. The numbers are what the native renderer takes (SR_AddModelPartEx) and what is saved in the project.</summary>
public enum ModelTextureFilter
{
    /// <summary>Bilinear when magnified, trilinear when shrunk: soft. Right for photo textures, blurs pixel art (a 16x16 Minecraft texture looks like vaseline).</summary>
    Smooth = 0,

    /// <summary>Nearest texel when magnified (sharp square pixels), mip filtered when shrunk so it does not shimmer. The Minecraft look.</summary>
    Pixelated = 1,

    /// <summary>Nearest texel always, no mips: the hardest look, shimmers on small / distant faces.</summary>
    Nearest = 2,
}

/// <summary>A decoded base colour texture: RGBA8, STRAIGHT alpha, tightly packed, row 0 = top (glTF UV origin is the top left).</summary>
public sealed class ModelTexture
{
    public const int WrapRepeat = 10497;
    public const int WrapClamp = 33071;
    public const int WrapMirror = 33648;

    public required int Width { get; init; }
    public required int Height { get; init; }
    public required byte[] Rgba { get; init; }
    public int WrapS { get; init; } = WrapRepeat;
    public int WrapT { get; init; } = WrapRepeat;
}

/// <summary>The part of a glTF material the preview uses: base colour (factor x texture x vertex colour) and the alpha mode.</summary>
public sealed class ModelMaterial
{
    public static readonly ModelMaterial Default = new();

    public Vector4 BaseColor { get; init; } = Vector4.One;
    public ModelTexture? Texture { get; init; }

    /// <summary>"MASK" and "BLEND" materials are cut out where the alpha is below <see cref="AlphaCutoff"/> by the software renderer (the GPU renderer too, except for the see-through parts, see <see cref="SeeThrough"/>).</summary>
    public bool AlphaTested { get; init; }
    public float AlphaCutoff { get; init; } = 0.5f;

    /// <summary>Not used any more by the GPU renderer (see <see cref="SeeThrough"/>); kept so older code keeps compiling.</summary>
    public bool Blended { get; init; }

    /// <summary>
    /// This part is see-through (water, glass, ice, ...): the GPU renderer draws it after the solid parts of its model, with <see cref="Opacity"/> as the opacity of the draw.
    /// <see cref="GltfLoader"/> sets it per group of triangles (a Minecraft world made of ONE texture atlas has solid, cut-out and see-through triangles in the same material).
    /// This needs nothing from SceneRenderer.dll except what every build has (a per draw opacity), so no DLL rebuild is needed.
    /// The CPU fallback has no blending and draws such a part solid.
    /// </summary>
    public bool SeeThrough { get; init; }

    /// <summary>How much a <see cref="SeeThrough"/> part shows of itself: 1 = solid, 0 = invisible.</summary>
    public float Opacity { get; init; } = 1f;

    /// <summary>The part ignores the lights and shows its plain colour (glTF KHR_materials_unlit): lamp bulbs, screens, anything that glows.</summary>
    public bool Unlit { get; init; }

    /// <summary>The material's name in the file (such as "water"), empty when it has none.</summary>
    public string Name { get; init; } = string.Empty;
}

/// <summary>One glTF primitive made of triangles, already moved into model space by the node transforms it was instanced with.</summary>
public sealed class ModelPart
{
    public required Vector3[] Positions { get; init; }
    public Vector3[]? Normals { get; init; }
    public Vector2[]? Uvs { get; init; }
    public Vector4[]? Colors { get; init; }

    /// <summary>Triangle list: three indices per triangle.</summary>
    public required int[] Indices { get; init; }

    public ModelMaterial Material { get; init; } = ModelMaterial.Default;

    /// <summary>Set for a part a skeleton moves (a rigged model): the rest vertices and joint weights. <see cref="Positions"/> / <see cref="Normals"/> then hold the REST pose, already skinned.</summary>
    public ModelPartSkin? Skin { get; init; }
}

/// <summary>
/// A glTF / GLB file reduced to what the preview needs: static triangle meshes with their base colour. Animations, skins, morph targets and
/// cameras / lights are ignored (the model is drawn in its bind pose). Built by <see cref="GltfLoader"/>, drawn by <see cref="ModelRasterizer"/>.
/// </summary>
public sealed class ModelData
{
    public required IReadOnlyList<ModelPart> Parts { get; init; }

    public Vector3 Min { get; init; }
    public Vector3 Max { get; init; }

    /// <summary>Middle of the bounding box.</summary>
    public Vector3 Center => (Min + Max) * 0.5f;

    /// <summary>Size of the bounding box along X / Y / Z, in the file's own units.</summary>
    public Vector3 Size => Max - Min;

    /// <summary>Distance from <see cref="Center"/> to the farthest vertex: the model fits a sphere of this radius, whatever way it is turned.</summary>
    public float Radius { get; init; }

    public int TriangleCount { get; init; }
    public int VertexCount { get; init; }

    /// <summary>The bones of a rigged model (null for a static one). The Pose effect turns them, <see cref="ModelSkinner"/> moves the vertices of the parts that have a <see cref="ModelPart.Skin"/>.</summary>
    public ModelSkeleton? Skeleton { get; init; }

    /// <summary>Scale that fits the model into a sphere of diameter 1 (what the renderer uploads: (vertex - <see cref="Center"/>) * this).</summary>
    public float UnitScale => Radius > 1e-9f ? 0.5f / Radius : 1f;

    /// <summary>True for geometry that is already where the draw's world matrix expects it (the solid of a 3D text): uploaded as is, not centred and fitted to a sphere of diameter 1.</summary>
    public bool Raw { get; init; }
}
