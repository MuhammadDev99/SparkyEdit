namespace SparkyEdit.PlaybackPipeline.GpuRendering;

using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;

/// <summary>
/// One layer's decoded picture, still on the GPU: the RGB texture the VideoDecoder.dll produced (<c>GpuVideoFrame.RgbTexture</c>,
/// an <c>ID3D11Texture2D*</c> on the decoder's device). The pointer is BORROWED: the renderer draws it, it never keeps or releases it
/// beyond the call, and it is only valid until the decoder produced <c>GpuVideoDecoder.RingSize</c> newer pictures of the same clip.
/// On the Direct3D 12 renderer a decoder picture is drawn through its NT shared handle (<paramref name="SharedHandle"/>, cached by <paramref name="SharedId"/>)
/// after the renderer's queue waited for <paramref name="FenceValue"/> on the decoder's fence; <paramref name="Texture"/> is then only a "there is a picture" marker.
/// Still images and 3D object pictures (<paramref name="SharedId"/> = 0) are textures of the renderer's own device.
/// </summary>
public readonly record struct LayerPicture(IntPtr Texture, int Width, int Height, bool HasAlpha = false,
                                           IntPtr SharedHandle = default, ulong SharedId = 0, ulong FenceValue = 0, int Layout = 0, DevNv12? Dev = null)
{
    /// <summary>No picture at all (neither a texture / host pixels nor a VRAM picture).</summary>
    public bool IsEmpty => Texture == IntPtr.Zero && Dev is null;
}

/// <summary>
/// Linux zero copy: an NV12 picture that lives in VRAM (the decoder's CUDA allocation, exported as an fd). <see cref="Fd"/> belongs to the decoder: the renderer dup()s it when it imports the allocation
/// (once per <see cref="Id"/>), then copies each picture GPU to GPU. A LayerPicture with <c>Dev</c> has Texture = 0 and SharedId = the picture's id + 1.
/// </summary>
public readonly record struct DevNv12(int Fd, ulong Id, ulong Alloc, uint Pitch, uint UvOffset);

/// <summary>
/// A layer to draw: where / how opaque (from the scene) and what it looks like (from the decoder). <paramref name="Mesh"/>: a built-in 3D object drawn as
/// real geometry (the layer's <see cref="RenderLayer.MeshWorld"/>); it has no picture then. <paramref name="Model"/>: an imported glTF model drawn as real,
/// textured geometry (also from <see cref="RenderLayer.MeshWorld"/>, sized like the built-in sphere); no picture either. <paramref name="Cloud"/>: a 3D particle emitter simulated in
/// 3D and drawn by the GPU as camera facing, depth tested puffs (placed with <see cref="RenderLayer.ParticleWorld"/>); no picture either. <paramref name="Emitter"/>: the same, but the GPU works
/// out every particle itself (<see cref="ParticleEmitterGpu"/>): the host sends only the emitter's numbers, nothing per particle. Preferred over <paramref name="Cloud"/> whenever <see cref="DiligentRenderer.EmittersSupported"/>.
/// </summary>
public readonly record struct RenderItem(RenderLayer Layer, LayerPicture Picture, PrimitiveShape? Mesh = null, ModelData? Model = null, ModelTextureFilter ModelFilter = ModelTextureFilter.Smooth, ParticleCloud? Cloud = null, ParticleEmitter? Emitter = null, LayerPicture? Depth = null, TemporalFrames? Temporal = null, LayerPicture? EmitterPicture = null, LayerPicture? EmitterDepth = null, DepthMeshGrid? DepthGrid = null, CustomWorldFrame? World = null, LayerPicture? Matte = null);
// RenderItem.World: the real 3D content of a custom world clip in the 3D scene (contract output "geometry"): its meshes are drawn from RenderLayer.CustomWorld, there is no picture. Lights in it are merged into the scene by the host.
// RenderItem.DepthGrid (Stage 10): for a picture of the 3D scene whose clip has Depth Mesh on, the displaced grid (z per vertex, the triangles the edge cut kept) the picture is drawn on instead of the flat quad; null = the flat quad.
// RenderItem.EmitterPicture / EmitterDepth (Stage 09): for a Picture emitter (ParticleEmitter.Picture), the SOURCE clip's picture (and its depth picture) the particles are born from; borrowed from the decoder like a layer's picture, used by the renderer for this frame only.
/// <summary>
/// Stage 08: the clip's SOURCE pictures at the frames of the time window of the layer's effects (<c>sparky:time(a, b)</c>): <paramref name="Pictures"/>[k] is the frame <paramref name="MinOffset"/> + k relative to the
/// current one (borrowed from the decoder like a layer's picture, copied by the renderer before it draws, never kept). <paramref name="RingKey"/> = the clip's id: it ties the pictures to their layer.
/// </summary>
public sealed record TemporalFrames(int RingKey, int MinOffset, LayerPicture[] Pictures, long[]? Keys = null);
// TemporalFrames.Keys (persistent ring): Keys[k] names the picture of slot k (file + source time). A slot whose picture has Texture = 0 is NOT decoded again: the renderer already holds it from an earlier frame (DiligentRenderer.TemporalRingHas).
// Null = every picture is handed over (export, capture, the Effects panel thumbnails).
// RenderItem.Depth (Stage 05): the depth picture of the layer's SOURCE (the Depth panel's gray picture, 255 = nearest), decoded at the same source time as the colour, only for a layer whose effects carry sparky:depth.

/// <summary>
/// What the viewer needs from a graphics backend. <see cref="DiligentRenderer"/> (Diligent Engine on Direct3D 12, or Direct3D 11 as a fallback; see
/// <see cref="RenderBackend"/>; decoded pictures are drawn without a copy either way) is the implementation.
/// Never call it from two threads at once: <see cref="VideoSurface"/> serializes every call with its render lock.
/// </summary>
public interface IPreviewRenderer : IDisposable
{
    /// <summary>Shown in the viewer's info strip, e.g. "Diligent D3D12".</summary>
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

    /// <summary>The viewer's zoom (1 = the canvas fits the window, about the centre of the fitted canvas) and pan (window pixels). Drawn with the next frame; <see cref="Redraw"/> shows it at once.</summary>
    void SetViewTransform(double zoom, double panX, double panY);

    /// <summary>Drops the renderer's references to decoder textures (call when clips are released and before the decoder is destroyed).</summary>
    void ReleaseExternalTextures();
}
