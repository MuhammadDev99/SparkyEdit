namespace SparkyEdit.PlaybackPipeline.GpuRendering;

using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;
using SparkyEdit.PlaybackPipeline.SceneComposition;

/// <summary>
/// One layer's decoded picture, still on the GPU: the RGB texture the VideoDecoder.dll produced (<c>GpuVideoFrame.RgbTexture</c>,
/// an <c>ID3D11Texture2D*</c> on the decoder's device). The pointer is BORROWED: the renderer draws it, it never keeps or releases it
/// beyond the call, and it is only valid until the decoder produced <c>GpuVideoDecoder.RingSize</c> newer pictures of the same clip.
/// </summary>
public readonly record struct LayerPicture(IntPtr Texture, int Width, int Height, bool HasAlpha = false);

/// <summary>
/// A layer to draw: where / how opaque (from the scene) and what it looks like (from the decoder). <paramref name="Mesh"/>: a built-in 3D object drawn as
/// real geometry (the layer's <see cref="RenderLayer.MeshWorld"/>); it has no picture then. <paramref name="Model"/>: an imported glTF model drawn as real,
/// textured geometry (also from <see cref="RenderLayer.MeshWorld"/>, sized like the built-in sphere); no picture either.
/// </summary>
public readonly record struct RenderItem(RenderLayer Layer, LayerPicture Picture, PrimitiveShape? Mesh = null, ModelData? Model = null, ModelTextureFilter ModelFilter = ModelTextureFilter.Smooth);

/// <summary>
/// What the viewer needs from a graphics backend. <see cref="DiligentRenderer"/> (Diligent Engine on Direct3D 11, sharing the decoder's
/// device so decoded pictures are drawn without a copy) is the implementation.
/// Never call it from two threads at once: <see cref="VideoSurface"/> serializes every call with its render lock.
/// </summary>
public interface IPreviewRenderer : IDisposable
{
    /// <summary>Shown in the viewer's info strip, e.g. "Diligent D3D11".</summary>
    string Name { get; }

    bool IsInitialized { get; }

    void Initialize(IntPtr hwnd, uint width, uint height);

    void Resize(uint width, uint height);

    /// <summary>
    /// Draws one frame: the canvas (letterboxed into the window) with <paramref name="items"/> composited bottom to top.
    /// The canvas size and the item order define the picture; nothing else is remembered between calls except what <see cref="Redraw"/> needs.
    /// </summary>
    /// <param name="environment">The camera and the lights for the meshes (null: orthographic, default lighting).</param>
    void Render(int canvasWidth, int canvasHeight, IReadOnlyList<RenderItem> items, SceneEnvironment? environment = null);

    /// <summary>Draws the last frame again (after the window changed size).</summary>
    void Redraw();

    /// <summary>Black.</summary>
    void Clear();

    /// <summary>
    /// The on-screen controls of the viewer: solid quads in WINDOW pixels, drawn over the picture every time the window is presented (so they
    /// survive a resize and playback). Replaces the previous overlay; an empty list removes it. Not part of the canvas: never exported.
    /// </summary>
    void SetOverlay(IReadOnlyList<OverlayQuad> quads);

    /// <summary>Drops the renderer's references to decoder textures (call when clips are released and before the decoder is destroyed).</summary>
    void ReleaseExternalTextures();
}
