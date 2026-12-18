namespace SparkyEdit.DepthPanel;

using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using TlClip = SparkyEdit.TimelinePanel.Core.Clip;
using TlTimeline = SparkyEdit.TimelinePanel.Core.Timeline;

internal readonly record struct ProbedVideoInfo(double Fps, int FrameCount, double DurationSec, int Width, int Height);

internal enum DepthRangeMode
{
    EntireClip = 0,
    InOut = 1,
    EntireSource = 2,
}

internal readonly record struct FrameSpan(int Start, int End)
{
    public int Length => Math.Max(0, End - Start);
}

internal sealed record DepthClipTarget(
    int ClipId,
    string ClipName,
    string SourcePath,
    string DecodePath,
    bool UsingProxy,
    bool IsImage,
    int TimelineStart,
    int TimelineEnd,
    int SourceStartFrame,
    int SourceEndFrame,
    double SourceFps,
    int SourceTotalFrames,
    int SourceWidth,
    int SourceHeight)
{
    public int RequestedFrames => Math.Max(0, SourceEndFrame - SourceStartFrame);
}

internal sealed record SourceSpanPlan(
    string SourcePath,
    string DecodePath,
    bool UsingProxy,
    string SourceName,
    bool IsImage,
    double SourceFps,
    int SourceTotalFrames,
    int SourceWidth,
    int SourceHeight,
    List<FrameSpan> RequestedSpans,
    List<FrameSpan> MissingSpans,
    int TotalRequestedFrames,
    int CachedFrames,
    int MissingFrames);

/// <summary>
/// Maps selected timeline clips / In-Out / entire sources into native source frame spans
/// and subtracts already-cached spans so previously generated pieces are never recomputed.
/// </summary>
internal static class DepthRanges
{
    private static readonly ConcurrentDictionary<string, ProbedVideoInfo> ProbeCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Task> InFlightProbes = new(StringComparer.OrdinalIgnoreCase);

    private static string? ProbeKey(string? decodePath)
    {
        if (string.IsNullOrWhiteSpace(decodePath) || !File.Exists(decodePath))
            return null;
        try
        {
            var fi = new FileInfo(decodePath);
            return $"{decodePath.Trim().Replace('\\', '/').ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        }
        catch
        {
            return null;
        }
    }

    public static bool TryGetProbedVideo(string? decodePath, out ProbedVideoInfo info)
    {
        string? key = ProbeKey(decodePath);
        if (key != null && ProbeCache.TryGetValue(key, out info))
            return true;
        info = default;
        return false;
    }

    public static Task EnsureProbedAsync(string? decodePath, Action? onCompleted = null, CancellationToken ct = default)
    {
        string? key = ProbeKey(decodePath);
        if (key == null || ProbeCache.ContainsKey(key))
            return Task.CompletedTask;

        Task task = InFlightProbes.GetOrAdd(key, _ => RunProbeAndCacheAsync(key, decodePath!, onCompleted));
        return ct.CanBeCanceled ? task.WaitAsync(ct) : task;
    }

    public static async Task EnsureProbedAllAsync(IEnumerable<string> decodePaths, CancellationToken ct = default)
    {
        List<Task> tasks = [];
        foreach (string path in decodePaths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase))
            tasks.Add(EnsureProbedAsync(path, null, ct));
        if (tasks.Count > 0)
            await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static async Task RunProbeAndCacheAsync(string key, string decodePath, Action? onCompleted)
    {
        try
        {
            string? ffprobe = DepthPro2Client.FindFfprobe();
            if (string.IsNullOrWhiteSpace(ffprobe) || !File.Exists(ffprobe))
                return;

            var psi = new ProcessStartInfo
            {
                FileName = ffprobe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("-v");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-select_streams");
            psi.ArgumentList.Add("v:0");
            psi.ArgumentList.Add("-show_entries");
            psi.ArgumentList.Add("stream=r_frame_rate,avg_frame_rate,nb_frames,width,height,duration");
            psi.ArgumentList.Add("-show_entries");
            psi.ArgumentList.Add("format=duration");
            psi.ArgumentList.Add("-of");
            psi.ArgumentList.Add("json");
            psi.ArgumentList.Add(decodePath);

            using var proc = Process.Start(psi);
            if (proc == null)
                return;

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using CancellationTokenRegistration reg = timeout.Token.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            string stdout = await stdoutTask.ConfigureAwait(false);
            _ = await stderrTask.ConfigureAwait(false);
            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
                return;

            JsonNode? root = JsonNode.Parse(stdout);
            JsonNode? stream = (root?["streams"] as JsonArray)?.FirstOrDefault();
            if (stream == null)
                return;

            double fps = ParseFrameRate(CacheProbe.Str(stream["avg_frame_rate"]));
            if (fps <= 0.0)
                fps = ParseFrameRate(CacheProbe.Str(stream["r_frame_rate"]));

            double duration = CacheProbe.PositiveDouble(stream["duration"]);
            if (duration <= 0.0)
                duration = CacheProbe.PositiveDouble(root?["format"]?["duration"]);

            int frameCount = 0;
            double? nbFramesVal = CacheProbe.Number(stream["nb_frames"]);
            if (nbFramesVal is > 0 && double.IsFinite(nbFramesVal.Value))
                frameCount = (int)Math.Round(nbFramesVal.Value);
            if (frameCount <= 0 && duration > 0.0 && fps > 0.0)
                frameCount = Math.Max(1, (int)Math.Round(duration * fps));

            int width = (int)(CacheProbe.Number(stream["width"]) ?? 0);
            int height = (int)(CacheProbe.Number(stream["height"]) ?? 0);

            if (fps > 0.0 && frameCount > 0)
            {
                ProbeCache[key] = new ProbedVideoInfo(fps, frameCount, duration, width, height);
                onCompleted?.Invoke();
            }
        }
        catch
        {
        }
        finally
        {
            InFlightProbes.TryRemove(key, out _);
        }
    }

    private static double ParseFrameRate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return 0.0;
        string s = raw.Trim();
        int slash = s.IndexOf('/');
        if (slash > 0)
        {
            if (double.TryParse(s[..slash], NumberStyles.Float, CultureInfo.InvariantCulture, out double num)
                && double.TryParse(s[(slash + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double den)
                && den > 0.0)
            {
                double val = num / den;
                return val is > 0.0 and <= 1000.0 && double.IsFinite(val) ? val : 0.0;
            }
            return 0.0;
        }

        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double plain))
            return plain is > 0.0 and <= 1000.0 && double.IsFinite(plain) ? plain : 0.0;
        return 0.0;
    }

    public static List<TlClip> FindSelectedVisualClips(
        TlTimeline tl,
        IReadOnlyList<TlClip> selectedTargets,
        DepthRangeMode mode,
        out bool hasInOutBounds)
    {
        hasInOutBounds = tl.WorkAreaIn.HasValue || tl.WorkAreaOut.HasValue;
        int? wIn = tl.WorkAreaIn;
        int? wOut = tl.WorkAreaOut;
        if (wIn.HasValue && wOut.HasValue && wOut.Value <= wIn.Value)
        {
            hasInOutBounds = false;
            if (mode == DepthRangeMode.InOut)
                return [];
        }

        var found = new List<TlClip>();
        var seen = new HashSet<int>();

        void TryAddVisual(TlClip c)
        {
            if (IsEligibleVisualClip(c) && seen.Add(c.Id))
                found.Add(c);
        }

        foreach (TlClip c in selectedTargets)
        {
            if (IsEligibleVisualClip(c))
                TryAddVisual(c);
        }

        // Also pick up linked video clips when only the linked audio clip is selected.
        foreach (TlClip c in selectedTargets)
        {
            if (c.Type == ClipType.Audio && c.LinkId is int linkId)
            {
                foreach (TlClip other in tl.Clips)
                {
                    if (other.LinkId == linkId && IsEligibleVisualClip(other))
                        TryAddVisual(other);
                }
            }
        }

        // In In/Out mode, if nothing visual is selected, fall back to enabled visual clips intersecting In/Out.
        if (found.Count == 0 && mode == DepthRangeMode.InOut && hasInOutBounds)
        {
            int rangeStart = wIn ?? int.MinValue;
            int rangeEnd = wOut ?? int.MaxValue;
            foreach (TlClip c in tl.Clips)
            {
                if (!c.IsEnabled || !IsEligibleVisualClip(c))
                    continue;
                if (c.End > rangeStart && c.Start < rangeEnd)
                    TryAddVisual(c);
            }
        }

        return [.. found.OrderBy(c => c.Start).ThenBy(c => c.TrackIndex)];
    }

    public static bool IsEligibleVisualClip(TlClip clip)
    {
        if (clip.Duration <= 0)
            return false;

        if (clip.Type == ClipType.Video && clip.Asset is VideoAsset video)
        {
            string? canonical = SourcePathOf(video);
            string? decode = DecodePathOf(video, out _);
            return !string.IsNullOrWhiteSpace(canonical)
                && !string.IsNullOrWhiteSpace(decode)
                && Path.IsPathRooted(decode)
                && File.Exists(decode);
        }

        if (clip.Type == ClipType.Image && clip.Asset is ImageAsset image)
        {
            if (!string.IsNullOrEmpty(image.ParticleJson))
                return false;
            string? canonical = SourcePathOf(image);
            string? decode = DecodePathOf(image, out _);
            return !string.IsNullOrWhiteSpace(canonical)
                && !string.IsNullOrWhiteSpace(decode)
                && Path.IsPathRooted(decode)
                && File.Exists(decode);
        }

        return false;
    }

    public static string? SourcePathOf(Asset? asset) => asset switch
    {
        VideoAsset v => !string.IsNullOrWhiteSpace(v.SourcePath) ? v.SourcePath : v.Metadata?.FilePath,
        ImageAsset i => !string.IsNullOrWhiteSpace(i.SourcePath) ? i.SourcePath : i.Metadata?.FilePath,
        _ => null,
    };

    /// <summary>Prefers the asset's generated proxy file when available on disk, falling back to the original source file.</summary>
    public static string? DecodePathOf(Asset? asset, out bool isProxy)
    {
        switch (asset)
        {
            case VideoAsset v:
                string? vProxy = v.VideoProxyMetadata?.FilePath;
                if (!string.IsNullOrWhiteSpace(vProxy) && File.Exists(vProxy))
                {
                    isProxy = true;
                    return vProxy;
                }
                isProxy = false;
                return SourcePathOf(v);

            case ImageAsset i:
                string? iProxy = i.ProxyMetadata?.FilePath;
                if (!string.IsNullOrWhiteSpace(iProxy) && File.Exists(iProxy))
                {
                    isProxy = true;
                    return iProxy;
                }
                isProxy = false;
                return SourcePathOf(i);

            default:
                isProxy = false;
                return null;
        }
    }

    public static bool ClipToSourceSpan(
        TlClip clip,
        TlTimeline tl,
        DepthRangeMode mode,
        out int startFrame,
        out int endFrame,
        out double sourceFps,
        out int totalFrames,
        out int sourceWidth,
        out int sourceHeight,
        DepthSourceMeta? cachedMeta = null,
        bool preferOriginal = false)
    {
        startFrame = 0;
        endFrame = 0;
        sourceFps = 0.0;
        totalFrames = 0;
        sourceWidth = 0;
        sourceHeight = 0;

        if (clip.Asset is ImageAsset img)
        {
            if (mode == DepthRangeMode.InOut && !ClipIntersectsWorkArea(clip, tl, out _, out _))
                return false;

            DecodePathOf(img, out bool imgUsesProxy);
            ImageMetadata? imgProxy = imgUsesProxy ? img.ProxyMetadata : null;
            startFrame = 0;
            endFrame = 1;
            sourceFps = 0.0;
            totalFrames = 1;
            sourceWidth = imgProxy?.Width > 0 ? imgProxy.Width : (img.Metadata?.Width ?? 0);
            sourceHeight = imgProxy?.Height > 0 ? imgProxy.Height : (img.Metadata?.Height ?? 0);
            return true;
        }

        if (clip.Asset is not VideoAsset video)
            return false;

        double timelineFps = tl.FrameRate.ToFps();
        if (timelineFps <= 0.0 || !double.IsFinite(timelineFps))
            timelineFps = 30.0;

        string? decodePath = preferOriginal ? SourcePathOf(video) : DecodePathOf(video, out _);
        VideoMetadata? proxyMeta = preferOriginal ? null : (video.VideoProxyMetadata is { FilePath: { Length: > 0 } p } && File.Exists(p) ? video.VideoProxyMetadata : null);
        VideoMetadata? origMeta = video.Metadata;
        bool hasProbed = TryGetProbedVideo(decodePath, out ProbedVideoInfo probed);

        sourceFps = hasProbed && probed.Fps > 0.0
            ? probed.Fps
            : cachedMeta is { SourceFps: > 0.0 }
                ? cachedMeta.SourceFps
                : proxyMeta?.FrameRate > 0.0 && double.IsFinite(proxyMeta.FrameRate)
                    ? proxyMeta.FrameRate
                    : origMeta?.FrameRate > 0.0 && double.IsFinite(origMeta.FrameRate)
                        ? origMeta.FrameRate
                        : timelineFps;

        sourceWidth = hasProbed && probed.Width > 0
            ? probed.Width
            : proxyMeta?.Width > 0
                ? proxyMeta.Width
                : origMeta?.Width > 0
                    ? origMeta.Width
                    : (cachedMeta?.SourceWidth ?? 0);
        sourceHeight = hasProbed && probed.Height > 0
            ? probed.Height
            : proxyMeta?.Height > 0
                ? proxyMeta.Height
                : origMeta?.Height > 0
                    ? origMeta.Height
                    : (cachedMeta?.SourceHeight ?? 0);

        TimeSpan assetDuration = hasProbed && probed.DurationSec > 0.0
            ? TimeSpan.FromSeconds(probed.DurationSec)
            : proxyMeta?.Duration > TimeSpan.Zero
                ? proxyMeta.Duration
                : (origMeta?.Duration ?? TimeSpan.Zero);

        totalFrames = hasProbed && probed.FrameCount > 0
            ? probed.FrameCount
            : cachedMeta is { SourceFrameCount: > 0 }
                ? cachedMeta.SourceFrameCount
                : assetDuration > TimeSpan.Zero
                    ? Math.Max(1, (int)Math.Round(assetDuration.TotalSeconds * sourceFps))
                    : Math.Max(1, (int)Math.Ceiling((clip.SourceOut / timelineFps) * sourceFps));

        if (mode == DepthRangeMode.EntireSource)
        {
            startFrame = 0;
            endFrame = totalFrames;
            return true;
        }

        int tlStart = clip.Start;
        int tlEnd = clip.End;
        if (mode == DepthRangeMode.InOut)
        {
            if (!ClipIntersectsWorkArea(clip, tl, out tlStart, out tlEnd))
                return false;
        }

        if (tlEnd <= tlStart)
            return false;

        double speed = clip.Speed > 0.0 ? clip.Speed : 1.0;
        double s0 = ClipResolver.SourceSecondsAt(clip, tlStart, timelineFps, assetDuration);
        double s1 = ClipResolver.SourceSecondsAt(clip, Math.Max(tlStart, tlEnd - 1), timelineFps, assetDuration);
        double secMin = Math.Min(s0, s1);
        double secMax = Math.Max(s0, s1) + speed / timelineFps;

        if (assetDuration > TimeSpan.Zero)
            secMax = Math.Min(secMax, assetDuration.TotalSeconds);

        startFrame = Math.Clamp((int)Math.Floor(secMin * sourceFps), 0, Math.Max(0, totalFrames - 1));
        endFrame = Math.Clamp((int)Math.Ceiling(secMax * sourceFps), startFrame + 1, totalFrames);
        return endFrame > startFrame;
    }

    private static bool ClipIntersectsWorkArea(TlClip clip, TlTimeline tl, out int tlStart, out int tlEnd)
    {
        int wIn = tl.WorkAreaIn ?? clip.Start;
        int wOut = tl.WorkAreaOut ?? clip.End;
        tlStart = Math.Max(clip.Start, wIn);
        tlEnd = Math.Min(clip.End, wOut);
        return tlEnd > tlStart;
    }

    public static List<FrameSpan> MergeSpans(IEnumerable<FrameSpan> spans, int maxGap = 0)
    {
        var result = new List<FrameSpan>();
        foreach (FrameSpan span in spans.Where(s => s.Length > 0).OrderBy(s => s.Start).ThenBy(s => s.End))
        {
            if (result.Count > 0 && span.Start <= result[^1].End + maxGap)
                result[^1] = new FrameSpan(result[^1].Start, Math.Max(result[^1].End, span.End));
            else
                result.Add(span);
        }
        return result;
    }

    public static List<FrameSpan> SubtractCovered(
        IReadOnlyList<FrameSpan> requested,
        IReadOnlyList<FrameSpan> covered,
        int endTolerance = 1,
        int knownTotalFrames = 0)
    {
        List<FrameSpan> reqMerged = MergeSpans(requested, maxGap: 0);
        if (covered.Count == 0)
            return reqMerged;

        List<FrameSpan> covMerged = MergeSpans(covered, maxGap: 0);
        if (endTolerance > 0 && knownTotalFrames > 0)
        {
            for (int i = 0; i < covMerged.Count; i++)
            {
                if (covMerged[i].End >= knownTotalFrames - endTolerance)
                    covMerged[i] = covMerged[i] with { End = knownTotalFrames };
            }
        }

        var missing = new List<FrameSpan>();
        foreach (FrameSpan req in reqMerged)
        {
            int cursor = req.Start;
            foreach (FrameSpan cov in covMerged)
            {
                if (cov.End <= cursor)
                    continue;
                if (cov.Start >= req.End)
                    break;
                if (cov.Start > cursor)
                    missing.Add(new FrameSpan(cursor, Math.Min(req.End, cov.Start)));
                cursor = Math.Max(cursor, cov.End);
                if (cursor >= req.End)
                    break;
            }
            if (cursor < req.End)
                missing.Add(new FrameSpan(cursor, req.End));
        }

        return missing;
    }

    public static (DepthSegmentMeta? Left, DepthSegmentMeta? Right) FindBoundaryAnchors(
        FrameSpan missing,
        IReadOnlyList<DepthSegmentMeta> segments)
    {
        DepthSegmentMeta? left = null;
        DepthSegmentMeta? right = null;

        foreach (DepthSegmentMeta seg in segments)
        {
            if (!File.Exists(seg.File))
                continue;
            if (seg.End >= missing.Start && seg.Start < missing.Start)
                left = seg;
            else if (seg.End == missing.Start)
                left = seg;

            if (seg.Start <= missing.End && seg.End > missing.End)
                right = seg;
            else if (seg.Start == missing.End)
                right = seg;
        }

        return (left, right);
    }
}
