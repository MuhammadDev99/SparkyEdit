namespace SparkyEdit.Mcp.Creator;

using Avalonia.Threading;
using SparkyEdit.AssetPanel;
using SparkyEdit.ScriptPanel.Api;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>One picture a preview draws: straight-alpha BGRA, top row first, any size (the renderer fits it to its cell).</summary>
internal sealed record PreviewPicture(byte[] Bgra, int Width, int Height);

/// <summary>
/// The pictures a preview can run on (VFX Unlock, Stage 02): the built-in sample (null = the renderer's own), a procedural cut-out with alpha,
/// the test media next to the exe (<c>Resources/FxTestMedia/</c>, Stage 00), an image asset, or a clip of the user's project.
/// The pure parts (fitting, the cut-out, the animation score) need no editor and no GPU.
/// </summary>
internal static class PreviewPictures
{
    /// <summary>Folder of the test media (portrait.png, city.png ...) next to the exe.</summary>
    public static string TestMediaFolder => Path.Combine(AppContext.BaseDirectory, "Resources", "FxTestMedia");

    // ------------------------------------------------------------------ pure

    /// <summary>Scales <paramref name="src"/> to <paramref name="w"/> x <paramref name="h"/> so it covers the cell (centre crop, bilinear). Straight alpha stays straight.</summary>
    public static byte[] FitBgra(byte[] src, int sw, int sh, int w, int h)
    {
        var dst = new byte[w * h * 4];
        if (sw <= 0 || sh <= 0 || src.Length < sw * sh * 4)
            return dst;

        double scale = Math.Max((double)w / sw, (double)h / sh);
        double cropX = (sw * scale - w) / 2.0, cropY = (sh * scale - h) / 2.0;
        for (int y = 0; y < h; y++)
        {
            double fy = Math.Clamp((y + 0.5 + cropY) / scale - 0.5, 0, sh - 1);
            int y0 = (int)fy, y1 = Math.Min(sh - 1, y0 + 1);
            double ty = fy - y0;
            for (int x = 0; x < w; x++)
            {
                double fx = Math.Clamp((x + 0.5 + cropX) / scale - 0.5, 0, sw - 1);
                int x0 = (int)fx, x1 = Math.Min(sw - 1, x0 + 1);
                double tx = fx - x0;
                int d = (y * w + x) * 4;
                for (int c = 0; c < 4; c++)
                {
                    double top = src[(y0 * sw + x0) * 4 + c] * (1 - tx) + src[(y0 * sw + x1) * 4 + c] * tx;
                    double bottom = src[(y1 * sw + x0) * 4 + c] * (1 - tx) + src[(y1 * sw + x1) * 4 + c] * tx;
                    dst[d + c] = (byte)Math.Clamp(Math.Round(top * (1 - ty) + bottom * ty), 0, 255);
                }
            }
        }
        return dst;
    }

    /// <summary>
    /// A cut-out for checking alpha handling: a soft ring and a solid disc with a gradient, a bar and a small star, on a fully transparent background
    /// (the sheet draws a checker under it). No random state: the same bytes every time.
    /// </summary>
    public static PreviewPicture AlphaCutOut(int w, int h)
    {
        var px = new byte[w * h * 4];
        double minSide = Math.Min(w, h);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double u = (x + 0.5 - w / 2.0) / minSide, v = (y + 0.5 - h / 2.0) / minSide;
                double r = Math.Sqrt(u * u + v * v);
                double a = 0, cr = 0, cg = 0, cb = 0;

                // soft ring (alpha falls off towards both edges)
                double ring = Smooth(0.34, 0.30, r) * (1.0 - Smooth(0.40, 0.46, r));
                if (ring > 0)
                {
                    a = ring * 0.85;
                    cr = 255; cg = 190; cb = 60;
                }

                // solid disc with a diagonal gradient
                double disc = 1.0 - Smooth(0.20, 0.215, r);
                if (disc > 0)
                {
                    double g = Math.Clamp((u + v) / 0.4 * 0.5 + 0.5, 0, 1);
                    a = Math.Max(a, disc);
                    cr = 40 + 200 * g; cg = 120 + 60 * (1 - g); cb = 255 - 140 * g;
                }

                // a horizontal bar below, half see-through
                double bar = (1.0 - Smooth(0.30, 0.32, Math.Abs(u))) * (1.0 - Smooth(0.035, 0.05, Math.Abs(v - 0.36)));
                if (bar > 0 && bar * 0.5 > a)
                {
                    a = bar * 0.5;
                    cr = 255; cg = 255; cb = 255;
                }

                int i = (y * w + x) * 4;
                px[i] = (byte)Math.Round(cb);
                px[i + 1] = (byte)Math.Round(cg);
                px[i + 2] = (byte)Math.Round(cr);
                px[i + 3] = (byte)Math.Round(Math.Clamp(a, 0, 1) * 255);
            }
        }
        return new PreviewPicture(px, w, h);

        static double Smooth(double e0, double e1, double x)
        {
            double t = Math.Clamp((x - e0) / (e1 - e0), 0, 1);
            return t * t * (3 - 2 * t);
        }
    }

    /// <summary>
    /// The layer a BACKDROP effect (sparky:backdrop, Stage 07) is previewed on: a soft edged rounded panel in the middle of the frame (about 62 % x 56 %) with a thick ring inside it, on a transparent background,
    /// so glass, a lens, a haze or a light wrap has a shape and edges to work with. The picture UNDER it is the preview picture. No random state.
    /// </summary>
    public static PreviewPicture BackdropPanel(int w, int h)
    {
        var px = new byte[w * h * 4];
        double minSide = Math.Min(w, h);
        double hx = 0.31 * w / minSide, hy = 0.28 * h / minSide, radius = 0.12;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double u = (x + 0.5 - w / 2.0) / minSide, v = (y + 0.5 - h / 2.0) / minSide;
                double qx = Math.Abs(u) - hx + radius, qy = Math.Abs(v) - hy + radius;
                double d = Math.Sqrt(Math.Max(qx, 0) * Math.Max(qx, 0) + Math.Max(qy, 0) * Math.Max(qy, 0)) + Math.Min(Math.Max(qx, qy), 0) - radius;
                double a = 1.0 - Smooth(-0.004, 0.004, d);
                double ring = Math.Sqrt(u * u + v * v);
                double bright = 0.92 - 0.12 * Smooth(0.10, 0.16, Math.Abs(ring - 0.13)); // a slightly different ring inside: the shape has an inner edge in its colour only (alpha stays 1)
                int i = (y * w + x) * 4;
                byte c = (byte)Math.Round(255 * bright);
                px[i] = c; px[i + 1] = c; px[i + 2] = c;
                px[i + 3] = (byte)Math.Round(Math.Clamp(a, 0, 1) * 255);
            }
        }
        return new PreviewPicture(px, w, h);

        static double Smooth(double e0, double e1, double x)
        {
            double t = Math.Clamp((x - e0) / (e1 - e0), 0, 1);
            return t * t * (3 - 2 * t);
        }
    }

    /// <summary>
    /// How much the picture changes between neighbouring frames: for each pair, the mean absolute difference of the colour channels as a fraction of 255 (alpha counts too).
    /// Empty for fewer than 2 frames. Used for the "this effect does not visibly animate" check.
    /// </summary>
    /// <summary>
    /// Stage 08: a MOVING picture for the preview of an effect that reads other frames (<c>sparky:time</c>): the base picture with a bright disc that travels across it on a gentle wave and a thin bar that sweeps the
    /// other way, so echo trails, smears and slit-scans have something to show. A pure function of (base, frame, frames): the same bytes every time, a frame reached by any route is the same picture.
    /// Straight-alpha BGRA like <see cref="FitBgra"/>; the base is not changed. Frames outside 0..frames-1 repeat the edge frame.
    /// </summary>
    public static byte[] MotionFrame(byte[] basePixels, int w, int h, int frame, int frames)
    {
        var px = (byte[])basePixels.Clone();
        double t = frames > 1 ? Math.Clamp((double)frame / (frames - 1), 0, 1) : 0;
        double minSide = Math.Min(w, h);
        double cx = (0.12 + 0.76 * t) * w, cy = (0.5 + 0.20 * Math.Sin(t * Math.PI * 2.0)) * h, r = 0.085 * minSide;
        double barX = (0.9 - 0.8 * t) * w, barHalf = Math.Max(1.5, 0.012 * w);
        static double Smooth(double e0, double e1, double x)
        {
            double k = Math.Clamp((x - e0) / (e1 - e0), 0, 1);
            return k * k * (3 - 2 * k);
        }
        static void Mix(byte[] p, int i, int b, int g, int r2, double a)
        {
            p[i] = (byte)Math.Round(p[i] * (1 - a) + b * a);
            p[i + 1] = (byte)Math.Round(p[i + 1] * (1 - a) + g * a);
            p[i + 2] = (byte)Math.Round(p[i + 2] * (1 - a) + r2 * a);
        }
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double d = Math.Sqrt((x + 0.5 - cx) * (x + 0.5 - cx) + (y + 0.5 - cy) * (y + 0.5 - cy));
                double disc = 1.0 - Smooth(r - 1.5, r + 1.5, d);
                double bar = (1.0 - Smooth(barHalf - 1.0, barHalf + 1.0, Math.Abs(x + 0.5 - barX))) * 0.85;
                int i = (y * w + x) * 4;
                if (disc > 0) Mix(px, i, 190, 235, 255, disc); // warm white (B, G, R)
                if (bar > 0) Mix(px, i, 235, 220, 40, bar);    // cyan
            }
        }
        return px;
    }

    public static double[] MotionScores(IReadOnlyList<byte[]> frames)
    {
        if (frames.Count < 2)
            return [];
        var scores = new double[frames.Count - 1];
        for (int f = 0; f + 1 < frames.Count; f++)
        {
            byte[] a = frames[f], b = frames[f + 1];
            int n = Math.Min(a.Length, b.Length);
            if (n == 0)
                continue;
            long sum = 0;
            for (int i = 0; i < n; i++)
                sum += Math.Abs(a[i] - b[i]);
            scores[f] = sum / (255.0 * n);
        }
        return scores;
    }

    /// <summary>Largest difference between the first frame and any other, same measure. Catches slow drifts that no single step shows.</summary>
    public static double SpreadFromFirst(IReadOnlyList<byte[]> frames)
    {
        if (frames.Count < 2)
            return 0;
        double best = 0;
        for (int f = 1; f < frames.Count; f++)
            best = Math.Max(best, MotionScores([frames[0], frames[f]])[0]);
        return best;
    }

    public static byte[] RgbToBgra(byte[] rgb, int w, int h)
    {
        var bgra = new byte[w * h * 4];
        for (int i = 0, n = w * h; i < n; i++)
        {
            bgra[i * 4] = rgb[i * 3 + 2];
            bgra[i * 4 + 1] = rgb[i * 3 + 1];
            bgra[i * 4 + 2] = rgb[i * 3];
            bgra[i * 4 + 3] = 255;
        }
        return bgra;
    }

    // ------------------------------------------------------------------ loading

    /// <summary>
    /// The pictures for <paramref name="spec"/> (see <see cref="PreviewOptions.Source"/>). <paramref name="progress"/> are the wanted moments, 0..1 of the clip or of the preview window.
    /// Result: null pictures = "use the built-in sample"; one picture = the same for every frame; as many as <paramref name="progress"/> = one per frame (a video clip).
    /// Never decodes on the calling (MCP) thread: the lookup runs on the UI thread, the frames through <see cref="Mcp.FrameCapture"/>.
    /// </summary>
    public static async Task<(IReadOnlyList<PreviewPicture>? Pictures, string? Error, string Description)> LoadAsync(string spec, double[] progress, int maxWidth)
    {
        string lower = spec.ToLowerInvariant();
        switch (lower)
        {
            case "sample":
                return (null, null, "the built-in sample landscape");
            case "alpha":
                return (new[] { AlphaCutOut(maxWidth, Math.Max(1, maxWidth * 9 / 16)) }, null, "a procedural cut-out with transparency (ring, disc, bar)");
            case "portrait":
            case "city":
                return LoadFile(Path.Combine(TestMediaFolder, lower + ".png"), $"the test picture '{lower}'",
                    $"The test picture '{lower}' is not installed (expected {Path.Combine(TestMediaFolder, lower + ".png")}). It ships with the Stage 00 test media; until then use \"sample\", \"alpha\", \"asset:<name>\" or \"clip:<id>\".");
        }

        if (lower.StartsWith("asset:", StringComparison.Ordinal))
        {
            string name = spec[6..].Trim();
            (string? path, string? error) = await Dispatcher.UIThread.InvokeAsync(() => FindAssetFile(name));
            if (path == null)
                return (null, error, string.Empty);
            return LoadFile(path, $"the image asset '{name}'", error ?? "the picture could not be read");
        }

        // clip:<id>
        if (!int.TryParse(spec[5..].Trim(), out int clipId))
            return (null, "clip:<id> needs the number of a clip (describe_project lists them).", string.Empty);

        (string? file, double startSec, double lengthSec, string? clipError) = await Dispatcher.UIThread.InvokeAsync(() => FindClip(clipId));
        if (clipError != null)
            return (null, clipError, string.Empty);
        if (file != null)
            return LoadFile(file, $"clip {clipId} (a still picture)", "the clip's picture file could not be read");

        // A video (or anything without a plain picture file): the viewer's own frame at the matching time.
        var pictures = new List<PreviewPicture>(progress.Length);
        foreach (double p in progress)
        {
            RawShot shot = await FrameCapture.CaptureRawAsync(startSec + Math.Clamp(p, 0, 1) * lengthSec, maxWidth, useProxy: true);
            if (shot.Rgb == null)
                return (null, "Clip " + clipId + " could not be drawn: " + (shot.Error ?? "unknown reason"), string.Empty);
            pictures.Add(new PreviewPicture(RgbToBgra(shot.Rgb, shot.Width, shot.Height), shot.Width, shot.Height));
        }
        return (pictures, null,
            $"clip {clipId}, as the viewer draws the project at the matching times (the whole picture of that moment, so other layers on top of or under the clip show too)");
    }

    private static (IReadOnlyList<PreviewPicture>?, string?, string) LoadFile(string path, string what, string failure)
    {
        if (!File.Exists(path))
            return (null, failure, string.Empty);
        try
        {
            using SkiaSharp.SKBitmap? bitmap = SkiaSharp.SKBitmap.Decode(path);
            if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
                return (null, $"{what} is not a picture the editor can read.", string.Empty);

            SkiaSharp.SKColor[] pixels = bitmap.Pixels;
            var bgra = new byte[bitmap.Width * bitmap.Height * 4];
            for (int i = 0; i < pixels.Length; i++)
            {
                bgra[i * 4] = pixels[i].Blue;
                bgra[i * 4 + 1] = pixels[i].Green;
                bgra[i * 4 + 2] = pixels[i].Red;
                bgra[i * 4 + 3] = pixels[i].Alpha;
            }
            return (new[] { new PreviewPicture(bgra, bitmap.Width, bitmap.Height) }, null, what);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, $"{what} could not be read: {ex.Message}", string.Empty);
        }
    }

    /// <summary>The file of the image asset with this name, looked up on the UI thread (Stage 04: texture sources <c>asset:&lt;name&gt;</c>).</summary>
    internal static async Task<(string? Path, string? Error)> FindAssetFileAsync(string name) =>
        await Dispatcher.UIThread.InvokeAsync(() => FindAssetFile(name));

    /// <summary>UI thread: the file of the image asset with this name (exact, case-insensitive, else the only partial match).</summary>
    private static (string? Path, string? Error) FindAssetFile(string name)
    {
        List<Asset> pool = AssetsApi.Pool();
        Asset? hit = pool.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
        if (hit == null)
        {
            List<Asset> partial = pool.Where(a => a.Name.Contains(name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (partial.Count > 1)
                return (null, $"'{name}' matches {partial.Count} assets: {string.Join(", ", partial.Select(a => "\"" + a.Name + "\"").Take(8))}. Use a longer name.");
            hit = partial.FirstOrDefault();
        }
        if (hit == null)
            return (null, $"There is no asset called '{name}' in the project.");
        if (hit is not ImageAsset image)
            return (null, $"Asset '{hit.Name}' is not an image. For video use \"clip:<id>\" of a clip that uses it.");
        string path = image.Metadata?.FilePath is { Length: > 0 } p ? p : image.SourcePath;
        return (path, null);
    }

    /// <summary>UI thread: for a clip with a plain picture file its path; otherwise the clip's start and length in seconds (frames are then drawn by the viewer).</summary>
    private static (string? File, double StartSeconds, double LengthSeconds, string? Error) FindClip(int id)
    {
        TlClip? clip = TimelineEditor.Clips.GetAll().FirstOrDefault(c => c.Id == id);
        if (clip == null)
            return (null, 0, 0, $"There is no clip with id {id}. describe_project lists the clips and their ids.");
        if (clip.Asset is ImageAsset { ParticleJson: null } image && clip.Type == ClipType.Image)
        {
            string path = image.Metadata?.FilePath is { Length: > 0 } p ? p : image.SourcePath;
            return (path, 0, 0, null);
        }
        double fps = ApiUtil.Fps();
        return (null, clip.Start / fps, Math.Max(1, clip.Duration - 1) / fps, null);
    }
}
