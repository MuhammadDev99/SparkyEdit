namespace SparkyEdit.Tracking;

using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.IO;
using System.Threading;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>Everything the analysis needs, copied out of the editor model so it can run on any thread while the user keeps editing.</summary>
public sealed class PointTrackRequest
{
    public int ClipId { get; init; }
    /// <summary>The ORIGINAL media file (never a proxy: the tracker wants the real pixels and the real picture size).</summary>
    public string Path { get; init; } = string.Empty;
    /// <summary>The all-intra proxy of <see cref="Path"/> when it exists. The analysis reads it (the same file the viewer plays) and falls back to <see cref="Path"/>.</summary>
    public string? ProxyPath { get; init; }
    /// <summary>Size of the original picture (0 when unknown). A track made on a proxy is handed back in these pixels.</summary>
    public int OriginalWidth { get; init; }
    public int OriginalHeight { get; init; }
    /// <summary>Source time in seconds of every clip-local frame, as the renderer maps it (speed, reverse and trim included).</summary>
    public double[] SourceSeconds { get; init; } = [];
    public int StartFrame { get; init; }
    public float X { get; init; }
    public float Y { get; init; }
    public bool Forward { get; init; } = true;
    public bool Backward { get; init; }

    /// <summary>
    /// Which of several analyses of the SAME clip that run side by side this is (0 for a lone one). Each gets its own read position in the decoder, so they never fight over it.
    /// </summary>
    public int Slot { get; init; }

    /// <summary>The same request as analysis number <paramref name="slot"/> of several that run side by side.</summary>
    public PointTrackRequest WithSlot(int slot) => new()
    {
        ClipId = ClipId,
        Path = Path,
        ProxyPath = ProxyPath,
        OriginalWidth = OriginalWidth,
        OriginalHeight = OriginalHeight,
        SourceSeconds = SourceSeconds,
        StartFrame = StartFrame,
        X = X,
        Y = Y,
        Forward = Forward,
        Backward = Backward,
        FirstFrame = FirstFrame,
        LastFrame = LastFrame,
        FullVideo = FullVideo,
        Options = Options,
        Normalized = Normalized,
        Slot = slot,
    };

    /// <summary>The first / last frame (index into <see cref="SourceSeconds"/>) the analysis may reach; -1 = the whole of it. The start frame is always inside.</summary>
    public int FirstFrame { get; init; } = -1;
    public int LastFrame { get; init; } = -1;

    /// <summary>True: <see cref="SourceSeconds"/> are the frames of the whole video FILE (not of one clip), so the result is a track of the video.</summary>
    public bool FullVideo { get; init; }
    public TkOptions Options { get; init; }

    /// <summary>
    /// True: <see cref="X"/> and <see cref="Y"/> are FRACTIONS of the picture (0..1, from the left / from the top), not pixels. <see cref="PointTrackJob.Run"/> turns them into pixels
    /// once the decoder knows the real size of the picture. The viewer works this way: it only knows where on the picture the user clicked, and it may be showing a proxy.
    /// </summary>
    public bool Normalized { get; init; }

    /// <summary>The same request with the point given as fractions of the picture (see <see cref="Normalized"/>).</summary>
    public PointTrackRequest AsNormalized() => CopyWith(X, Y, true);

    internal PointTrackRequest CopyWith(float x, float y, bool normalized) => CopyWith(x, y, normalized, Options);

    internal PointTrackRequest CopyWith(float x, float y, bool normalized, TkOptions options) => new()
    {
        ClipId = ClipId,
        Path = Path,
        ProxyPath = ProxyPath,
        OriginalWidth = OriginalWidth,
        OriginalHeight = OriginalHeight,
        SourceSeconds = SourceSeconds,
        StartFrame = StartFrame,
        X = x,
        Y = y,
        Forward = Forward,
        Backward = Backward,
        FirstFrame = FirstFrame,
        LastFrame = LastFrame,
        FullVideo = FullVideo,
        Options = options,
        Normalized = normalized,
        Slot = Slot,
    };

    /// <summary>The same request limited to clip-local frames <paramref name="first"/> .. <paramref name="last"/> (both included).</summary>
    public PointTrackRequest WithRange(int first, int last) => new()
    {
        ClipId = ClipId,
        Path = Path,
        ProxyPath = ProxyPath,
        OriginalWidth = OriginalWidth,
        OriginalHeight = OriginalHeight,
        SourceSeconds = SourceSeconds,
        StartFrame = StartFrame,
        X = X,
        Y = Y,
        Forward = Forward,
        Backward = Backward,
        FirstFrame = first,
        LastFrame = last,
        FullVideo = FullVideo,
        Options = Options,
        Normalized = Normalized,
        Slot = Slot,
    };

    /// <summary>
    /// A request over the WHOLE video file of <paramref name="clip"/>, whatever part of it the clip shows: one sample per frame of the file, starting at the moment
    /// <paramref name="markerSeconds"/> (a moment of the file). UI thread only. x and y are picture pixels.
    /// </summary>
    public static PointTrackRequest FromVideo(TlClip clip, double markerSeconds, float x, float y, TkOptions options)
    {
        if (clip.Type != ClipType.Video || clip.Asset is not VideoAsset video || string.IsNullOrEmpty(video.SourcePath))
            throw new InvalidOperationException("Only a video clip can be tracked.");
        if (clip.Track?.Timeline is not Timeline timeline)
            throw new InvalidOperationException("The clip is not on a timeline.");

        double duration = video.Metadata?.Duration.TotalSeconds ?? 0.0;
        if (duration <= 0.0)
            throw new InvalidOperationException("The length of the video is not known yet.");
        double fps = video.Metadata is { FrameRate: > 0.0 } m ? m.FrameRate : timeline.FrameRate.ToFps();
        if (fps <= 0.0)
            fps = 30.0;

        int n = Math.Max(1, (int)Math.Floor(duration * fps));
        var seconds = new double[n];
        for (int i = 0; i < n; i++)
            seconds[i] = i / fps;

        return new PointTrackRequest
        {
            ClipId = clip.Id,
            Path = video.SourcePath,
            ProxyPath = LayerSource.ProxyPathOf(video),
            OriginalWidth = video.Metadata?.Width ?? 0,
            OriginalHeight = video.Metadata?.Height ?? 0,
            SourceSeconds = seconds,
            StartFrame = Math.Clamp((int)Math.Round(markerSeconds * fps), 0, n - 1),
            X = x,
            Y = y,
            Forward = true,
            Backward = true,
            FullVideo = true,
            Options = options,
        };
    }

    /// <summary>
    /// Copies what the analysis needs from <paramref name="clip"/>. UI thread only. <paramref name="timeSeconds"/> is measured from the START OF THE CLIP;
    /// x and y are picture pixels (the middle of the top left pixel is 0, 0).
    /// </summary>
    public static PointTrackRequest From(TlClip clip, double timeSeconds, float x, float y, bool forward, bool backward, TkOptions options)
    {
        if (clip.Type != ClipType.Video || clip.Asset is not VideoAsset video || string.IsNullOrEmpty(video.SourcePath))
            throw new InvalidOperationException("Only a video clip can be tracked.");
        if (clip.Track?.Timeline is not Timeline timeline)
            throw new InvalidOperationException("The clip is not on a timeline.");

        double fps = timeline.FrameRate.ToFps();
        if (fps <= 0.0)
            fps = 30.0;

        int n = Math.Max(1, clip.Duration);
        var seconds = new double[n];
        for (int i = 0; i < n; i++)
            seconds[i] = ClipResolver.SourceSecondsAt(clip, clip.Start + i, fps, video.Metadata?.Duration ?? TimeSpan.Zero);

        int start = Math.Clamp((int)Math.Round(timeSeconds * fps), 0, n - 1);
        return new PointTrackRequest
        {
            ClipId = clip.Id,
            Path = video.SourcePath,
            ProxyPath = LayerSource.ProxyPathOf(video),
            OriginalWidth = video.Metadata?.Width ?? 0,
            OriginalHeight = video.Metadata?.Height ?? 0,
            SourceSeconds = seconds,
            StartFrame = start,
            X = x,
            Y = y,
            Forward = forward,
            Backward = backward,
            Options = options,
        };
    }
}

/// <summary>
/// Runs the point tracker over a clip. Uses the playback decoder (VideoDecoderService) on the clip's all-intra proxy when there is one, reading only a small luma
/// window per frame. Any thread. Cancelling throws <see cref="OperationCanceledException"/> (nothing is half written: the result is returned at the end).
/// </summary>
public static class PointTrackJob
{
    public static PointTrack Run(PointTrackRequest req, IProgress<double>? progress, CancellationToken ct)
    {
        int n = req.SourceSeconds.Length;
        if (n == 0)
            throw new ArgumentException("The clip has no frames.");
        if (req.StartFrame < 0 || req.StartFrame >= n)
            throw new ArgumentOutOfRangeException(nameof(req), "The start frame is outside the clip.");

        // The viewer's own decoder, on the proxy it plays (all intra: any frame, forward or backward, costs one decode). Own read position (owner id).
        VideoDecoderService decoder = VideoDecoderService.Instance;
        int owner = TrackOwner(req.ClipId, req.Slot);
        GpuVideoClip media = OpenMedia(decoder, req, owner, out string openedPath);
        try
        {
            return RunOn(decoder, media, openedPath, req, progress, ct);
        }
        finally
        {
            decoder.Release(openedPath, owner);   // frees the clip's surfaces and its slot in the decoder's list
        }
    }

    private static PointTrack RunOn(VideoDecoderService decoder, GpuVideoClip media, string openedPath, PointTrackRequest req, IProgress<double>? progress, CancellationToken ct)
    {
        int n = req.SourceSeconds.Length;
        int w = media.Width, h = media.Height;
        bool onProxy = !string.Equals(openedPath, req.Path, StringComparison.OrdinalIgnoreCase);
        if (req.Normalized)
            req = req.CopyWith(Math.Clamp(req.X * w - 0.5f, 0f, w - 1f), Math.Clamp(req.Y * h - 0.5f, 0f, h - 1f), false);
        if (!(req.X >= 0 && req.X <= w - 1 && req.Y >= 0 && req.Y <= h - 1))
            throw new ArgumentOutOfRangeException(nameof(req), $"The point ({req.X:0.#}, {req.Y:0.#}) is outside the picture ({w} x {h} pixels).");

        // A smaller picture holds the same object in fewer pixels: shrink the patch and the search window by the same factor
        if (onProxy && req.OriginalWidth > 0)
            req = req.CopyWith(req.X, req.Y, false, ScaleOptions(req.Options, w / (double)req.OriginalWidth));

        var track = new PointTrack(req.ClipId, n, w, h, req.StartFrame, req.X, req.Y)
        {
            SourceSeconds = req.SourceSeconds,
            SourcePeriod = media.Fps > 0.0 ? 1.0 / media.Fps : 1.0 / 30.0,
            ClipLocal = !req.FullVideo,
        };
        var luma = new byte[NativeTracker.MaxRoi * NativeTracker.MaxRoi];

        // the part of the clip (or of the video) the user asked for; the start frame is always inside it
        int first = req.FirstFrame >= 0 ? Math.Min(req.FirstFrame, req.StartFrame) : 0;
        int last = req.LastFrame >= 0 ? Math.Min(n - 1, Math.Max(req.LastFrame, req.StartFrame)) : n - 1;
        bool forward = req.Forward && last > req.StartFrame;
        bool backward = req.Backward && first < req.StartFrame;

        // every direction is followed by a verification pass back to the start (see Verify), so the work is about twice the frames
        int total = 2 * ((forward ? last - req.StartFrame : 0) + (backward ? req.StartFrame - first : 0));
        int done = 0;
        void Report(int frames)
        {
            done += frames;
            progress?.Report(total > 0 ? Math.Min(1.0, done / (double)total) : 1.0);
        }

        // The start frame itself is the user's point, exactly as given
        track.Set(req.StartFrame, req.X, req.Y, 1f, lost: false);

        if (forward)
            track.ForwardEnd = RunDirection(decoder, media, req, track, luma, +1, last, ct, Report);
        if (backward)
            track.BackwardEnd = RunDirection(decoder, media, req, track, luma, -1, first, ct, Report);

        progress?.Report(1.0);
        track.Finish();

        // Everything downstream (baking, the viewer, saved tracks) works in the pixels of the ORIGINAL picture
        if (onProxy && req.OriginalWidth > 0 && req.OriginalHeight > 0 && (req.OriginalWidth != w || req.OriginalHeight != h))
            return track.ScaledTo(req.OriginalWidth, req.OriginalHeight);
        return track;
    }

    private static int TrackOwner(int clipId, int slot = 0) => -1 - clipId - slot * 1_000_000;
    private static int ProbeOwner(int clipId) => int.MinValue / 2 - clipId;

    /// <summary>Opens the proxy of the request (the file the viewer plays) on the playback decoder, or the original when there is none or it will not open.</summary>
    private static GpuVideoClip OpenMedia(VideoDecoderService decoder, PointTrackRequest req, int owner, out string openedPath)
    {
        if (!string.IsNullOrEmpty(req.ProxyPath) && File.Exists(req.ProxyPath))
        {
            GpuVideoClip? proxy = decoder.GetClip(req.ProxyPath, owner);
            if (proxy != null)
            {
                openedPath = req.ProxyPath;
                return proxy;
            }
        }

        GpuVideoClip? original = decoder.GetClip(req.Path, owner);
        if (original == null)
            throw new InvalidOperationException(decoder.LastError ?? "The video could not be opened.");
        openedPath = req.Path;
        return original;
    }

    private static TkOptions ScaleOptions(TkOptions o, double ratio)
    {
        if (ratio <= 0.0 || ratio >= 0.999)
            return o;
        o.PatchSize = Math.Clamp((int)Math.Round(o.PatchSize * ratio / 4.0) * 4, TrackingSession.MinPatch, TrackingSession.MaxPatch);
        o.SearchRadius = Math.Clamp((int)Math.Round(o.SearchRadius * ratio), 8, 256);
        return o;
    }

    /// <summary>The size of the picture the user sees and tracks on (the original). Null when it cannot be opened. Any thread.</summary>
    public static (int Width, int Height)? ReadSize(string path)
    {
        VideoDecoderService decoder = VideoDecoderService.Instance;
        try
        {
            GpuVideoClip? media = decoder.GetClip(path, ProbeOwner(0));
            return media != null && media.Width > 0 && media.Height > 0 ? (media.Width, media.Height) : null;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            decoder.Release(path, ProbeOwner(0));
        }
    }

    /// <summary>
    /// How well the picked spot can be tracked: learns the patch on the start frame and reports its contrast and distinctness (the same numbers <see cref="PointTrack.Init"/> ends up with).
    /// Own decoder, any thread. Null when the picture could not be read or the point does not fit.
    /// </summary>
    public static TkInitInfo? Probe(PointTrackRequest req)
    {
        int n = req.SourceSeconds.Length;
        if (n == 0 || req.StartFrame < 0 || req.StartFrame >= n)
            return null;

        VideoDecoderService decoder = VideoDecoderService.Instance;
        int owner = ProbeOwner(req.ClipId);
        GpuVideoClip media = OpenMedia(decoder, req, owner, out string openedPath);
        try
        {
            int w = media.Width, h = media.Height;
            bool onProxy = !string.Equals(openedPath, req.Path, StringComparison.OrdinalIgnoreCase);
            if (req.Normalized)
                req = req.CopyWith(Math.Clamp(req.X * w - 0.5f, 0f, w - 1f), Math.Clamp(req.Y * h - 0.5f, 0f, h - 1f), false);
            if (!(req.X >= 0 && req.X <= w - 1 && req.Y >= 0 && req.Y <= h - 1))
                return null;
            if (onProxy && req.OriginalWidth > 0)
                req = req.CopyWith(req.X, req.Y, false, ScaleOptions(req.Options, w / (double)req.OriginalWidth));

            using var tracker = new NativeTracker(req.Options);
            var luma = new byte[NativeTracker.MaxRoi * NativeTracker.MaxRoi];
            tracker.InitRoi(req.X, req.Y, out TkRoi roi);
            if (!decoder.TryReadLuma(media, req.SourceSeconds[req.StartFrame], roi.X, roi.Y, roi.W, roi.H, luma, roi.W, out _))
                return null;
            return tracker.Init(luma, roi.W, roi, req.X, req.Y, out TkInitInfo info) ? info : null;
        }
        finally
        {
            decoder.Release(openedPath, owner);
        }
    }

    /// <summary>The raw answer of one tracking pass, per clip-local frame. <see cref="Has"/> tells which frames the pass reached.</summary>
    private sealed class Pass
    {
        public Pass(int n)
        {
            X = new float[n];
            Y = new float[n];
            Conf = new float[n];
            Lost = new bool[n];
            Has = new bool[n];
        }

        public readonly float[] X, Y, Conf;
        public readonly bool[] Lost, Has;
        public TkInitInfo Info;
        /// <summary>False when the point could not even be learned on the first frame.</summary>
        public bool Learned;
        /// <summary>Why the pass ended early; null when it reached its limit frame.</summary>
        public string? End;
        /// <summary>The last frame the pass produced an answer for.</summary>
        public int Last;
    }

    /// <summary>
    /// One tracking pass: learns the patch at (<paramref name="sx"/>, <paramref name="sy"/>) on <paramref name="startFrame"/> and follows it frame by frame in direction
    /// <paramref name="step"/> (+1 or -1) up to and including <paramref name="limit"/>. Each pass has a tracker of its own (no state leaks between passes).
    /// </summary>
    private static Pass RunPass(VideoDecoderService decoder, GpuVideoClip media, PointTrackRequest req, byte[] luma, int startFrame, float sx, float sy,
        int step, int limit, CancellationToken ct, Action<int> report)
    {
        double[] seconds = req.SourceSeconds;
        var pass = new Pass(seconds.Length) { Last = startFrame };

        using var tracker = new NativeTracker(req.Options);

        tracker.InitRoi(sx, sy, out TkRoi roi);
        if (!decoder.TryReadLuma(media, seconds[startFrame], roi.X, roi.Y, roi.W, roi.H, luma, roi.W, out _))
        {
            pass.End = "The first picture could not be read: " + decoder.LastError;
            return pass;
        }
        if (!tracker.Init(luma, roi.W, roi, sx, sy, out TkInitInfo info))
        {
            pass.End = "The point could not be learned (the window did not fit).";
            return pass;
        }
        pass.Info = info;
        pass.Learned = true;

        // The start frame is where the point was learned. Without this its slot stays (0, 0), and a following frame that shows the same source picture
        // (a 30 fps clip on a 60 fps timeline, slow motion) copies that (0, 0) as its answer: the track then jumps to the top left corner.
        pass.X[startFrame] = sx;
        pass.Y[startFrame] = sy;
        pass.Conf[startFrame] = 1f;
        pass.Has[startFrame] = true;

        double fps = media.Fps;
        long lastKey = KeyOf(seconds[startFrame], fps);
        int lastFrame = startFrame;
        float margin = req.Options.PatchSize / 2f;
        int sinceReport = 0;
        int lostStreak = 0;

        for (int f = startFrame + step; step > 0 ? f <= limit : f >= limit; f += step)
        {
            ct.ThrowIfCancellationRequested();

            // Slow motion shows the same picture on several timeline frames: track it once and repeat the answer
            long key = KeyOf(seconds[f], fps);
            if (key == lastKey && key >= 0)
            {
                pass.X[f] = pass.X[lastFrame];
                pass.Y[f] = pass.Y[lastFrame];
                pass.Conf[f] = pass.Conf[lastFrame];
                pass.Lost[f] = pass.Lost[lastFrame];
                pass.Has[f] = true;
                pass.Last = f;
                lastFrame = f;
                continue;
            }

            tracker.NextRoi(out roi);
            if (!decoder.TryReadLuma(media, seconds[f], roi.X, roi.Y, roi.W, roi.H, luma, roi.W, out _))
            {
                pass.End = $"A picture could not be read at frame {f}: {decoder.LastError}";
                break;
            }
            if (!tracker.Track(luma, roi.W, roi, out TkResult res))
            {
                pass.End = $"The tracker rejected the window at frame {f}.";
                break;
            }

            if (res.Lost != 0)
            {
                lostStreak++;
                if (lostStreak <= 2 || lostStreak % 6 == 0)
                {
                    int ww = Math.Min(media.Width, NativeTracker.MaxRoi);
                    int wh = Math.Min(media.Height, NativeTracker.MaxRoi);
                    int wx = Math.Clamp((int)Math.Round(pass.X[lastFrame]) - ww / 2, 0, Math.Max(0, media.Width - ww));
                    int wy = Math.Clamp((int)Math.Round(pass.Y[lastFrame]) - wh / 2, 0, Math.Max(0, media.Height - wh));
                    var wideRoi = new TkRoi { X = wx, Y = wy, W = ww, H = wh };
                    if (decoder.TryReadLuma(media, seconds[f], wideRoi.X, wideRoi.Y, wideRoi.W, wideRoi.H, luma, wideRoi.W, out _)
                        && tracker.Track(luma, wideRoi.W, wideRoi, out TkResult wideRes)
                        && wideRes.Lost == 0)
                    {
                        res = wideRes;
                        lostStreak = 0;
                    }
                }
            }
            else
            {
                lostStreak = 0;
            }

            bool outside = res.X < -margin || res.X > media.Width - 1 + margin || res.Y < -margin || res.Y > media.Height - 1 + margin;
            pass.X[f] = res.X;
            pass.Y[f] = res.Y;
            pass.Conf[f] = res.Confidence;
            pass.Lost[f] = res.Lost != 0 || outside;
            pass.Has[f] = true;
            pass.Last = f;
            lastKey = key;
            lastFrame = f;

            if (++sinceReport >= 8)
            {
                report(sinceReport);
                sinceReport = 0;
            }

            if (outside)
            {
                pass.End = "The point left the picture.";
                break;
            }
            if (res.Stop != 0)
            {
                pass.End = "The point was lost for too long.";
                break;
            }
        }

        report(sinceReport);
        return pass;
    }

    /// <summary>One direction from the start frame, forward (+1) or backward (-1), then a check that the result is not a hijack. Returns why it ended early, or null.</summary>
    private static string? RunDirection(VideoDecoderService decoder, GpuVideoClip media, PointTrackRequest req, PointTrack track, byte[] luma,
        int step, int limit, CancellationToken ct, Action<int> report)
    {
        int n = req.SourceSeconds.Length;

        Pass pass = RunPass(decoder, media, req, luma, req.StartFrame, req.X, req.Y, step, limit, ct, report);
        if (!pass.Learned)
            return pass.End;
        track.Init = pass.Info;

        for (int f = req.StartFrame + step; f >= 0 && f < n && pass.Has[f]; f += step)
            track.Set(f, pass.X[f], pass.Y[f], pass.Conf[f], pass.Lost[f]);

        string? note = Verify(decoder, media, req, track, luma, step, pass.Last, ct, report);
        if (note == null)
            return pass.End;
        return pass.End == null ? note : pass.End + " " + note;
    }

    /// <summary>
    /// Forward-backward check. A track that jumped onto a lookalike still reports a good match every frame, so the match itself cannot tell. Tracking back
    /// from the last good frame to the start does: a real track comes back to the point the user picked, a hijacked one does not, because from the wrong
    /// object the way back leads somewhere else. When the way back closes, frames where the two directions disagree clearly are marked lost. When it does
    /// not, the point where the forward track went wrong is searched with a few more reverse passes, and everything after it is marked lost.
    /// Returns a note for the user when a part of the track was thrown away because it jumped, otherwise null. <paramref name="lastFrame"/> is the last frame
    /// of the pass that was just written into <paramref name="track"/>.
    /// </summary>
    private static string? Verify(VideoDecoderService decoder, GpuVideoClip media, PointTrackRequest req, PointTrack track, byte[] luma,
        int step, int lastFrame, CancellationToken ct, Action<int> report)
    {
        int start = req.StartFrame;

        // The last frame the pass was sure about
        int end = -1;
        for (int f = lastFrame; f != start; f -= step)
        {
            if (track.State[f] == SampleState.Good)
            {
                end = f;
                break;
            }
        }
        int span = end < 0 ? 0 : Math.Abs(end - start);
        if (span < 4)
            return null;

        // Deliberately generous: a reverse pass on a flat or low-contrast object drifts a little even when the forward track was right, and throwing good
        // frames away is worse than keeping a slightly loose one. A real hijack lands on another object, many patch sizes away.
        float patch = req.Options.PatchSize;
        float closureTol = Math.Max(8f, 1.0f * patch) + 0.01f * span;
        float diffTol = Math.Max(6f, 0.5f * patch);

        Pass Reverse(int fromFrame) => RunPass(decoder, media, req, luma, fromFrame, track.X[fromFrame], track.Y[fromFrame], -step, start, ct, report);

        bool Closes(Pass p)
        {
            if (!p.Learned || !p.Has[start] || p.Lost[start])
                return false;
            float dx = p.X[start] - req.X, dy = p.Y[start] - req.Y;
            return MathF.Sqrt(dx * dx + dy * dy) <= closureTol;
        }

        Pass back = Reverse(end);
        if (Closes(back))
        {
            // The way back leads home. Frames where it passed somewhere else are not trusted (the frames in the middle are the usual place for a short slip).
            for (int f = start + step; f != end; f += step)
            {
                if (track.State[f] != SampleState.Good || !back.Has[f] || back.Lost[f])
                    continue;
                float dx = back.X[f] - track.X[f], dy = back.Y[f] - track.Y[f];
                if (MathF.Sqrt(dx * dx + dy * dy) > diffTol)
                    track.Set(f, track.X[f], track.Y[f], track.Confidence[f], lost: true);
            }
            return null;
        }

        // It does not close: the forward track went onto something else somewhere. The part up to the jump is the CORRECT part, so it is kept.
        // Bisect on how far from the start the reverse pass still comes home (offset lo does, offset hi does not).
        int lo = 0, hi = span;
        for (int probe = 0; probe < 5 && hi - lo > 1; probe++)
        {
            int mid = (lo + hi) / 2;
            while (mid > lo && track.State[start + step * mid] != SampleState.Good)
                mid--;
            if (mid <= lo)
                break;
            if (Closes(Reverse(start + step * mid)))
                lo = mid;
            else
                hi = mid;
        }

        int lastTrusted = start + step * lo;
        for (int f = lastTrusted + step; f != lastFrame + step; f += step)
        {
            if (track.State[f] == SampleState.Good)
                track.Set(f, track.X[f], track.Y[f], track.Confidence[f], lost: true);
        }
        return $"verification found that the track jumped to something else near frame {lastTrusted + step}; everything after that was dropped.";
    }

    private static long KeyOf(double seconds, double fps) => fps > 0.0 ? (long)Math.Floor(seconds * fps + 1e-3) : -1;
}
