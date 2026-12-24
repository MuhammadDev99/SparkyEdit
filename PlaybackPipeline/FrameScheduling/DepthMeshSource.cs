namespace SparkyEdit.PlaybackPipeline.FrameScheduling;

using SkiaSharp;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;
using System;
using System.Collections.Generic;
using System.IO;

/// <summary>
/// Stage 10: the depth of a clip's SOURCE as CPU numbers, for the depth mesh grid (see <see cref="DepthMeshBuilder"/>). Only CACHED depth is used (Depth panel: <c>DepthView.TryGetDepthMedia</c>); the model is never
/// loaded here. Stills: the depth image is decoded once (Skia, gray) and kept. Video: the depth video's luma at the clip's source time, through the decoder service's luma reader (an owner id of its own, so it never fights the
/// colour or the Stage 05 depth stream); Depth Smoothing averages the frames before it. The last grid is kept (a paused frame, a dragged value that does not change the grid, costs nothing). Called on the decode thread.
/// Without depth (none generated, frame not covered, decode failed) the result is null: the clip is drawn as the flat quad, and the Effect Controls hint ("Generate depth in the Depth panel") is raised.
/// </summary>
internal static class DepthMeshSource
{
    private sealed record Still(byte[] Gray, int W, int H);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Still> Stills = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<int, (string Key, DepthMeshGrid Grid)> Last = [];
    private static readonly Dictionary<int, long> Logged = [];

    public static DepthMeshGrid? TryBuild(LayerSource source, RenderLayer layer)
    {
        DepthMeshSettings? s = layer.DepthMesh;
        if (s == null || !DepthMeshSettings.Enabled || !DiligentRenderer.DepthGridSupported)
            return null;
        int clipId = layer.Source.Clip.Id;
        string? sourcePath = SparkyEdit.DepthPanel.DepthRanges.SourcePathOf(layer.Source.Asset);
        if (!SparkyEdit.DepthPanel.DepthView.TryGetDepthMedia(sourcePath, source.Seconds, out string media, out bool isImage))
        {
            AuxHints.Note(clipId, missingDepth: true);
            Log(clipId, "no depth for this frame (generate it in the Depth panel): the clip is drawn flat");
            return null;
        }

        double lw = s.LayerW, lh = s.LayerH;
        (int cols, int rows) = DepthMeshBuilder.GridSize(lw, lh, s.Resolution, s.Half);
        string key = $"{media}|{(isImage ? 0.0 : source.Seconds):F5}|{lh:F4}|{s}|{cols}x{rows}";
        lock (Gate)
        {
            if (Last.TryGetValue(clipId, out var hit) && hit.Key == key)
            {
                AuxHints.Note(clipId, missingDepth: false);
                return hit.Grid;
            }
        }

        DepthMeshGrid? grid = isImage ? FromImage(media, lh, s, cols, rows) : FromVideo(media, source, clipId, lh, s, cols, rows);
        if (grid == null)
        {
            AuxHints.Note(clipId, missingDepth: true);
            return null;
        }
        AuxHints.Note(clipId, missingDepth: false);
        lock (Gate)
            Last[clipId] = (key, grid);
        return grid;
    }

    private static DepthMeshGrid? FromImage(string media, double lh, DepthMeshSettings s, int cols, int rows)
    {
        Still? still;
        lock (Gate)
            Stills.TryGetValue(media, out still);
        if (still == null)
        {
            try
            {
                using SKBitmap? src = SKBitmap.Decode(media);
                if (src == null || src.Width < 2 || src.Height < 2)
                    return null;
                using SKBitmap gray = new(new SKImageInfo(src.Width, src.Height, SKColorType.Gray8, SKAlphaType.Opaque));
                if (!src.CopyTo(gray, SKColorType.Gray8))
                    return null;
                byte[] px = new byte[gray.Width * gray.Height];
                for (int y = 0; y < gray.Height; y++)
                    System.Runtime.InteropServices.Marshal.Copy(gray.GetPixels() + y * gray.RowBytes, px, y * gray.Width, gray.Width);
                still = new Still(px, gray.Width, gray.Height);
                lock (Gate)
                {
                    if (Stills.Count > 8)
                        Stills.Clear();
                    Stills[media] = still;
                }
            }
            catch (Exception ex)
            {
                SparkyLogger.Log("Depth mesh: the depth image could not be decoded: " + ex.Message, "info", "EffectPerformance");
                return null;
            }
        }
        return DepthMeshBuilder.Build(still.Gray, still.W, still.H, lh, s, cols, rows);
    }

    private static DepthMeshGrid? FromVideo(string media, LayerSource source, int clipId, double lh, DepthMeshSettings s, int cols, int rows)
    {
        int owner = HashCode.Combine(source.DecoderOwner, 0x444D5348);
        GpuVideoClip? clip = VideoDecoderService.Instance.GetClip(media, owner);
        if (clip == null || clip.Width < 2 || clip.Height < 2)
            return null;
        double fps = clip.Fps > 0 ? clip.Fps : 25.0;
        int frames = 1 + Math.Clamp(s.Smooth, 0, DepthMeshSettings.MaxSmooth);
        int vw = cols + 1, vh = rows + 1;
        var acc = new float[vw * vh];
        int got = 0;
        byte[] gray = new byte[clip.Width * clip.Height];
        for (int f = 0; f < frames; f++)
        {
            double t = Math.Max(0.0, source.Seconds - f / fps);
            if (!ReadLuma(clip, t, gray))
            {
                if (f == 0)
                    return null; // the frame of the picture itself must be there
                continue;
            }
            for (int y = 0; y < vh; y++)
            {
                for (int x = 0; x < vw; x++)
                    acc[y * vw + x] += DepthMeshBuilder.Sample(gray, clip.Width, clip.Height, (double)x / cols, (double)y / rows);
            }
            got++;
        }
        if (got == 0)
            return null;
        for (int i = 0; i < acc.Length; i++)
            acc[i] /= got;
        return DepthMeshBuilder.FromDepth(acc, lh, s, cols, rows);
    }

    // the whole luma plane (tiles of at most 2048, the reader's limit), limited range (16..235) stretched to 0..255 like the shaders do
    private static bool ReadLuma(GpuVideoClip clip, double seconds, byte[] dst)
    {
        int w = clip.Width, h = clip.Height;
        for (int y0 = 0; y0 < h; y0 += 2048)
        {
            for (int x0 = 0; x0 < w; x0 += 2048)
            {
                int tw = Math.Min(2048, w - x0), th = Math.Min(2048, h - y0);
                byte[] tile = new byte[tw * th];
                if (!VideoDecoderService.Instance.TryReadLuma(clip, seconds, x0, y0, tw, th, tile, tw, out _))
                    return false;
                for (int y = 0; y < th; y++)
                    Buffer.BlockCopy(tile, y * tw, dst, (y0 + y) * w + x0, tw);
            }
        }
        for (int i = 0; i < dst.Length; i++)
            dst[i] = (byte)Math.Clamp((dst[i] - 16) * 255 / 219, 0, 255);
        return true;
    }

    private static void Log(int clipId, string text)
    {
        long now = Environment.TickCount64;
        lock (Gate)
        {
            if (Logged.TryGetValue(clipId, out long last) && now - last < 5000)
                return;
            Logged[clipId] = now;
        }
        SparkyLogger.Log("Depth mesh: " + text, "info", "EffectPerformance");
    }
}
