namespace SparkyEdit.DepthPanel;

using SparkyEdit.Features;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

/// <summary>
/// The viewer's depth view: while it is on, every frame of a video / image whose depth was generated shows its depth picture instead of the footage
/// (frames without depth keep showing the video). Only the preview is affected: playback of the export always uses the real footage.
/// <para>
/// It reads the ONE depth media kept per source (<see cref="DepthStore.SourceExportKey"/>) and which frames of it hold real depth, so a frame that was
/// never generated is never replaced by the black filler of the depth video.
/// </para>
/// </summary>
public static class DepthView
{
    private sealed record Entry(string MediaPath, bool IsImage, double Fps, int[] Starts, int[] Ends);

    private static readonly object Gate = new();
    private static Dictionary<string, Entry> _index = new(StringComparer.OrdinalIgnoreCase);
    private static bool _dirty = true;
    private static volatile bool _enabled;
    private static int _version;

    static DepthView()
    {
        DepthStore.Changed += Invalidate;
        SparkyContext.ActiveProjectChanged += Invalidate;
    }

    /// <summary>Raised (any thread) when the view is switched on / off or the depth behind it changed: the viewer draws the frame again.</summary>
    public static event Action? Changed;

    /// <summary>Show depth instead of the video for the frames that have depth.</summary>
    public static bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value)
                return;
            _enabled = value;
            Invalidate();
        }
    }

    /// <summary>Grows with every change of the view or of the depth files (part of what makes the viewer's picture signature).</summary>
    public static int Version => System.Threading.Volatile.Read(ref _version);

    private static void Invalidate()
    {
        lock (Gate)
            _dirty = true;
        System.Threading.Interlocked.Increment(ref _version);
        Changed?.Invoke();
    }

    /// <summary>
    /// The depth picture to show instead of the footage at <paramref name="sourceSeconds"/> of the source file
    /// (false when the view is off, the source has no depth, or this frame was not generated).
    /// </summary>
    internal static bool TryGetMedia(string? sourcePath, double sourceSeconds, out string mediaPath)
    {
        mediaPath = string.Empty;
        if (!_enabled || string.IsNullOrWhiteSpace(sourcePath))
            return false;

        Entry? entry;
        lock (Gate)
        {
            if (_dirty)
                Rebuild();
            _index.TryGetValue(Normalize(sourcePath), out entry);
        }

        if (entry == null)
            return false;

        if (!entry.IsImage)
        {
            int frame = (int)Math.Floor(Math.Max(0.0, sourceSeconds) * entry.Fps + 1e-6);
            if (!Covers(entry, frame))
                return false;
        }

        mediaPath = entry.MediaPath;
        return true;
    }

    /// <summary>
    /// Stage 05: the depth media of a source for the EFFECTS that read depth (sparky:depth), whether or not the viewer's depth view is on. Same rules as <see cref="TryGetMedia"/>: false when the source has no
    /// depth or this frame was never generated. Only cached depth is used: the model is never loaded during playback.
    /// </summary>
    internal static bool TryGetDepthMedia(string? sourcePath, double sourceSeconds, out string mediaPath, out bool isImage)
    {
        mediaPath = string.Empty;
        isImage = false;
        if (string.IsNullOrWhiteSpace(sourcePath))
            return false;

        Entry? entry;
        lock (Gate)
        {
            if (_dirty)
                Rebuild();
            _index.TryGetValue(Normalize(sourcePath), out entry);
        }

        if (entry == null)
            return false;

        if (!entry.IsImage)
        {
            int frame = (int)Math.Floor(Math.Max(0.0, sourceSeconds) * entry.Fps + 1e-6);
            if (!Covers(entry, frame))
                return false;
        }

        mediaPath = entry.MediaPath;
        isImage = entry.IsImage;
        return true;
    }

    private static bool Covers(Entry entry, int frame)
    {
        // a handful of spans: a binary search on the starts, then one end check
        int i = Array.BinarySearch(entry.Starts, frame);
        if (i < 0)
            i = ~i - 1;
        return i >= 0 && frame < entry.Ends[i];
    }

    private static void Rebuild()
    {
        var index = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (DepthSourceMeta meta in DepthStore.ListSources())
            {
                if (!DepthStore.TryGetSourceMedia(meta, out DepthExportRecord? record) || record == null)
                    continue;

                bool isImage = string.Equals(meta.MediaType, "image", StringComparison.OrdinalIgnoreCase);
                double fps = meta.SourceFps > 0 ? meta.SourceFps : 25.0;
                var spans = record.Covered.OrderBy(c => c.Start).ToList();
                index[Normalize(meta.SourcePath)] = new Entry(
                    record.GrayPath,
                    isImage,
                    fps,
                    [.. spans.Select(c => c.Start)],
                    [.. spans.Select(c => c.End)]);
            }
        }
        catch
        {
            // a depth folder that cannot be read just means no depth view for now
        }

        _index = index;
        _dirty = false;
    }

    private static string Normalize(string path) => path.Trim().Replace('\\', '/').ToLowerInvariant();
}
