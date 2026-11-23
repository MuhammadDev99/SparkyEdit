namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;

/// <summary>
/// The movement of the PICTURE of every frame of a video file, measured (see <see cref="ContentMotion"/>) and remembered: what Auto Motion Blur blurs along.
/// <para>
/// The scene builder runs on the thread that draws and must never wait for a decode, so it only ASKS (<see cref="TryGet"/>): a frame that has been measured answers at once, a frame that has not
/// is queued and answers "not yet" (no blur for that draw). One background thread measures, newest request first (so scrubbing is answered where the playhead is), then fills in the rest of the
/// clip around the playhead while somebody keeps asking, so playing a clip a second time is instant. <see cref="Changed"/> fires when a frame somebody asked for has been measured: the viewer draws it again.
/// The export and the frame capture cannot draw a frame without the answer: inside <see cref="Blocking"/> the calling thread measures what is missing itself.
/// </para>
/// Frame numbers here are SOURCE frames of the file (<c>floor(seconds * fps)</c>); the movement of frame n is the displacement from frame n - 1 to frame n, in uv per source frame.
/// The pictures are read through <see cref="VideoDecoderService"/> as 8-bit luma only (<see cref="VideoDecoderService.TryReadLuma"/>, the same door the point tracker uses), preferring the proxy file.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ContentMotionCache
{
    public static ContentMotionCache Instance { get; } = new();

    /// <summary>A frame somebody asked for has been measured (worker thread, a few times a second at most while it works): draw again.</summary>
    public event Action? Changed;

    /// <summary>Goes up every time <see cref="Changed"/> fires: a frame that was planned without its movement (not measured yet) has another picture now, so the playback engine puts this in the signature of such a frame.</summary>
    public int Version => Volatile.Read(ref _version);
    private int _version;

    private const int AnalysisOwner = int.MinValue / 4;   // the decoder clip of the measuring (the tracker uses other owner ids)
    private const int MaxWindow = 2048;                   // the largest luma window vd_read_luma gives: bigger pictures are read in tiles
    private const int MaxFramesKept = 400_000;            // about 40 MB: a file longer than that is measured again from scratch
    private const int MaxQueued = 256;
    private const int IdleReleaseMs = 15_000;             // the decoder clip is closed after this long without work
    private static readonly long BackfillLinger = 30 * Stopwatch.Frequency;   // the rest of the clip is measured while somebody asked within this time

    private sealed class Track
    {
        public readonly string Path;
        public string? ProxyPath;
        public double Fps = 30.0;
        public readonly ConcurrentDictionary<int, float[]> Motion = new();

        // the rest is guarded by ContentMotionCache._gate
        public readonly HashSet<int> Queued = new();
        public int RangeLo = int.MaxValue, RangeHi = int.MinValue;   // the source frames the clips on the timeline use
        public int Focus = int.MinValue;
        public int Ahead, Behind;                                    // backfill cursors (next frame to look at)
        public int Turn;
        public long Stamp;                                           // when somebody last asked
        public bool Logged;

        public Track(string path) => Path = path;
    }

    private readonly ConcurrentDictionary<string, Track> _tracks = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private readonly List<(Track Track, int Frame)> _urgent = [];
    private Thread? _thread;

    // The reader: one decoder clip and the last picture, shared by the worker and by a blocking caller (one at a time)
    private readonly object _readLock = new();
    private Track? _readerTrack;
    private GpuVideoClip? _clip;
    private string? _clipPath;
    private byte[] _luma = [];
    private byte[]? _tile;
    private int _lastIndex = -1;
    private float[]? _lastImage;
    private int _lastW, _lastH;

    [ThreadStatic]
    private static int s_blocking;

    /// <summary>
    /// While the scope is open, <see cref="TryGet"/> on THIS thread measures what is missing itself and returns only when it has the answer (export, frame capture).
    /// Without it nothing waits: the answer comes a little later and <see cref="Changed"/> says so.
    /// </summary>
    public static IDisposable Blocking()
    {
        s_blocking++;
        return new BlockingScope();
    }

    private sealed class BlockingScope : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done)
                return;
            _done = true;
            s_blocking--;
        }
    }

    // ---------------------------------------------------------------- asking

    /// <summary>
    /// The movement of the picture at source frame <paramref name="frame"/> of the file (average of the <paramref name="radius"/> frames either side that are already measured: a steadier answer).
    /// <paramref name="motion"/> = tu, tv, a00, a01, a10, a11 in uv per SOURCE frame, see <see cref="ContentMotion"/>.
    /// False while the frame itself is not measured yet (it is queued; <paramref name="motion"/> is all zeros).
    /// <paramref name="rangeLo"/> / <paramref name="rangeHi"/>: the frames of the file the clip uses (the rest of that range is measured in the background); pass -1, -1 when unknown.
    /// Never waits, except inside <see cref="Blocking"/>.
    /// </summary>
    public bool TryGet(string path, string? proxyPath, double fps, int frame, int radius, int rangeLo, int rangeHi, out float[] motion)
    {
        motion = new float[6];
        if (string.IsNullOrEmpty(path) || !(fps > 0.0) || !double.IsFinite(fps) || frame < 0)
            return false;

        Track t = _tracks.GetOrAdd(path, static p => new Track(p));
        radius = Math.Clamp(radius, 0, 8);
        int lo = Math.Max(0, frame - radius);
        int hi = frame + radius;
        if (rangeHi >= rangeLo && rangeLo >= 0)
        {
            lo = Math.Max(lo, Math.Min(rangeLo, frame));
            hi = Math.Min(hi, Math.Max(rangeHi, frame));
        }

        if (s_blocking > 0)
        {
            lock (_gate)
            {
                t.ProxyPath = proxyPath;
                t.Fps = fps;
            }
            // in order, so every picture is read once: measuring frame after frame reuses the picture it read last
            for (int k = lo; k <= hi; k++)
                Analyze(t, k);
        }
        else
        {
            bool missing = false;
            for (int k = lo; k <= hi; k++)
                missing |= !t.Motion.ContainsKey(k);

            lock (_gate)
            {
                t.ProxyPath = proxyPath;
                t.Fps = fps;
                t.Stamp = Stopwatch.GetTimestamp();
                if (rangeHi >= rangeLo && rangeLo >= 0)
                {
                    t.RangeLo = Math.Min(t.RangeLo, rangeLo);
                    t.RangeHi = Math.Max(t.RangeHi, rangeHi);
                }
                if (t.Focus == int.MinValue || Math.Abs(frame - t.Focus) > 30)
                {
                    t.Ahead = frame + 1;
                    t.Behind = frame - 1;
                }
                else
                {
                    t.Ahead = Math.Max(t.Ahead, frame + 1);
                    t.Behind = Math.Min(t.Behind, frame - 1);
                }
                t.Focus = frame;

                if (missing)
                {
                    // the neighbours first, the frame itself last: the worker takes the newest request first
                    for (int k = lo; k <= hi; k++)
                    {
                        if (k != frame && !t.Motion.ContainsKey(k) && t.Queued.Add(k))
                            _urgent.Add((t, k));
                    }
                    if (!t.Motion.ContainsKey(frame) && t.Queued.Add(frame))
                        _urgent.Add((t, frame));
                    if (_urgent.Count > MaxQueued)
                    {
                        for (int i = 0; i < _urgent.Count - MaxQueued; i++)
                            _urgent[i].Track.Queued.Remove(_urgent[i].Frame);
                        _urgent.RemoveRange(0, _urgent.Count - MaxQueued);
                    }
                }
                EnsureWorker();
                Monitor.PulseAll(_gate);
            }
        }

        if (!t.Motion.TryGetValue(frame, out float[]? centre))
            return false;

        var sum = new float[6];
        int n = 0;
        for (int k = lo; k <= hi; k++)
        {
            if (!t.Motion.TryGetValue(k, out float[]? m))
                continue;
            for (int i = 0; i < 6; i++)
                sum[i] += m[i];
            n++;
        }
        if (n == 0)
        {
            Array.Copy(centre, motion, 6);
            return true;
        }
        for (int i = 0; i < 6; i++)
            motion[i] = sum[i] / n;
        return true;
    }

    /// <summary>Forgets what was measured for a file (it was re-encoded or replaced).</summary>
    public void Forget(string path)
    {
        if (_tracks.TryRemove(path, out Track? t))
        {
            lock (_gate)
            {
                _urgent.RemoveAll(u => ReferenceEquals(u.Track, t));
                t.Queued.Clear();
            }
        }
    }

    /// <summary>Forgets everything (a project was closed).</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _urgent.Clear();
            _tracks.Clear();
        }
    }

    // ---------------------------------------------------------------- worker

    private void EnsureWorker()   // under _gate
    {
        if (_thread != null)
            return;
        _thread = new Thread(Run) { IsBackground = true, Name = "Auto Motion Blur analysis", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    private void Run()
    {
        long lastRaise = 0;
        while (true)
        {
            Track? track = null;
            int frame = 0;
            bool urgent = false;
            bool idle = false;

            lock (_gate)
            {
                while (true)
                {
                    if (TakeUrgent(out track, out frame))
                    {
                        urgent = true;
                        break;
                    }
                    if (TakeBackfill(out track, out frame))
                        break;
                    if (!Monitor.Wait(_gate, IdleReleaseMs))
                    {
                        idle = true;
                        break;
                    }
                }
            }

            if (idle)
            {
                lock (_readLock)
                    ReleaseReader();
                continue;
            }
            if (track == null)
                continue;

            try
            {
                Analyze(track, frame);
            }
            catch (Exception ex)
            {
                Store(track, frame, new float[6]);
                LogOnce(track, "the footage could not be measured: " + ex.Message);
            }

            bool more;
            lock (_gate)
            {
                track.Queued.Remove(frame);
                more = _urgent.Count > 0;
            }

            if (urgent)
            {
                long now = Stopwatch.GetTimestamp();
                if (!more || now - lastRaise > Stopwatch.Frequency / 20)
                {
                    lastRaise = now;
                    Interlocked.Increment(ref _version);
                    try { Changed?.Invoke(); }
                    catch (Exception) { /* a listener must not stop the measuring */ }
                }
            }
        }
    }

    /// <summary>Newest request first. Under _gate.</summary>
    private bool TakeUrgent(out Track? track, out int frame)
    {
        while (_urgent.Count > 0)
        {
            (Track t, int f) = _urgent[_urgent.Count - 1];
            _urgent.RemoveAt(_urgent.Count - 1);
            if (t.Motion.ContainsKey(f))
            {
                t.Queued.Remove(f);
                continue;
            }
            track = t;
            frame = f;
            return true;
        }
        track = null;
        frame = 0;
        return false;
    }

    /// <summary>The next frame of the clip around the playhead that has not been measured: two ahead, one behind. Only while somebody asked lately. Under _gate.</summary>
    private bool TakeBackfill(out Track? track, out int frame)
    {
        long now = Stopwatch.GetTimestamp();
        Track? best = null;
        foreach (Track t in _tracks.Values)
        {
            if (t.RangeHi < t.RangeLo || now - t.Stamp > BackfillLinger)
                continue;
            if (best == null || t.Stamp > best.Stamp)
                best = t;
        }

        if (best != null)
        {
            bool aheadFirst = best.Turn++ % 3 != 2;
            for (int pass = 0; pass < 2; pass++)
            {
                bool ahead = (pass == 0) == aheadFirst;
                if (ahead)
                {
                    while (best.Ahead <= best.RangeHi && best.Motion.ContainsKey(best.Ahead))
                        best.Ahead++;
                    if (best.Ahead <= best.RangeHi)
                    {
                        track = best;
                        frame = best.Ahead++;
                        return true;
                    }
                }
                else
                {
                    while (best.Behind >= Math.Max(0, best.RangeLo) && best.Motion.ContainsKey(best.Behind))
                        best.Behind--;
                    if (best.Behind >= Math.Max(0, best.RangeLo))
                    {
                        track = best;
                        frame = best.Behind--;
                        return true;
                    }
                }
            }
        }

        track = null;
        frame = 0;
        return false;
    }

    // ---------------------------------------------------------------- measuring

    /// <summary>Makes sure the movement of <paramref name="frame"/> is in the cache (zeros when it cannot be measured). Any thread; one measuring at a time.</summary>
    private void Analyze(Track t, int frame)
    {
        if (frame < 0 || t.Motion.ContainsKey(frame))
            return;

        lock (_readLock)
        {
            if (t.Motion.ContainsKey(frame))
                return;
            var result = new float[6];
            try
            {
                Measure(t, frame, result);
            }
            catch (Exception ex)
            {
                Array.Clear(result, 0, 6);
                LogOnce(t, "the footage could not be measured: " + ex.Message);
            }
            Store(t, frame, result);
        }
    }

    private void Store(Track t, int frame, float[] result)
    {
        if (t.Motion.Count > MaxFramesKept)
            t.Motion.Clear();
        t.Motion[frame] = (float[])result.Clone();
    }

    private static void LogOnce(Track t, string text)
    {
        if (t.Logged)
            return;
        t.Logged = true;
        SparkyLogger.Log($"'{System.IO.Path.GetFileName(t.Path)}': {text}", "Auto Motion Blur");
    }

    /// <summary>Under _readLock. Fills <paramref name="result"/> (zeros when nothing moves or it cannot be told).</summary>
    private void Measure(Track t, int n, float[] result)
    {
        if (n <= 0 || !OpenReader(t))
            return;
        if (_clip!.Duration > 0.0 && (n + 0.5) / t.Fps > _clip.Duration + 1.0 / t.Fps)
            return;   // past the end of the file

        float[]? prev = ImageOf(t, n - 1, out int pw, out int ph);
        if (prev == null)
            return;
        float[]? cur = ImageOf(t, n, out int cw, out int ch);   // (the picture just read stays in the one-picture memory: the next frame reuses it)
        if (cur == null || pw != cw || ph != ch)
            return;
        ContentMotion.Estimate(prev, cur, pw, ph, result);
    }

    /// <summary>The shrunk luma of source frame <paramref name="index"/>; the last one read is remembered, so measuring frame after frame reads one picture each. Null when it cannot be read.</summary>
    private float[]? ImageOf(Track t, int index, out int w, out int h)
    {
        if (index == _lastIndex && _lastImage != null)
        {
            w = _lastW;
            h = _lastH;
            return _lastImage;
        }

        w = h = 0;
        float[]? image = ReadShrunk(t, index, out int sw, out int sh);
        if (image == null)
            return null;
        _lastIndex = index;
        _lastImage = image;
        _lastW = sw;
        _lastH = sh;
        w = sw;
        h = sh;
        return image;
    }

    private float[]? ReadShrunk(Track t, int index, out int sw, out int sh)
    {
        sw = sh = 0;
        GpuVideoClip clip = _clip!;
        int w = clip.Width, h = clip.Height;
        if (w < 16 || h < 16)
            return null;

        double seconds = (index + 0.5) / t.Fps;   // the middle of the frame's time: robust against rounding at the edges
        if (_luma.Length < w * h)
            _luma = new byte[w * h];

        VideoDecoderService decoder = VideoDecoderService.Instance;
        if (w <= MaxWindow && h <= MaxWindow)
        {
            if (!decoder.TryReadLuma(clip, seconds, 0, 0, w, h, _luma.AsSpan(0, w * h), w, out _))
                return null;
        }
        else
        {
            // bigger than one window (4K): read it in tiles
            _tile ??= new byte[MaxWindow * MaxWindow];
            for (int y0 = 0; y0 < h; y0 += MaxWindow)
            {
                int th = Math.Min(MaxWindow, h - y0);
                for (int x0 = 0; x0 < w; x0 += MaxWindow)
                {
                    int tw = Math.Min(MaxWindow, w - x0);
                    if (!decoder.TryReadLuma(clip, seconds, x0, y0, tw, th, _tile.AsSpan(0, tw * th), tw, out _))
                        return null;
                    for (int r = 0; r < th; r++)
                        Buffer.BlockCopy(_tile, r * tw, _luma, (y0 + r) * w + x0, tw);
                }
            }
        }
        return ContentMotion.Shrink(_luma, w, h, out sw, out sh);
    }

    /// <summary>Under _readLock: opens the file of the track (its proxy when there is one, the original otherwise) on a decoder clip of its own.</summary>
    private bool OpenReader(Track t)
    {
        if (ReferenceEquals(_readerTrack, t) && _clip != null)
            return true;
        ReleaseReader();

        VideoDecoderService decoder = VideoDecoderService.Instance;
        GpuVideoClip? clip = null;
        string? opened = null;
        string? proxy = t.ProxyPath;
        if (!string.IsNullOrEmpty(proxy) && File.Exists(proxy))
        {
            clip = decoder.GetClip(proxy, AnalysisOwner);
            if (clip != null)
                opened = proxy;
        }
        if (clip == null)
        {
            clip = decoder.GetClip(t.Path, AnalysisOwner);
            opened = t.Path;
        }
        if (clip == null)
        {
            LogOnce(t, "the footage could not be opened: " + (decoder.LastError ?? "unknown error"));
            return false;
        }

        _clip = clip;
        _clipPath = opened;
        _readerTrack = t;
        _lastIndex = -1;
        _lastImage = null;
        return true;
    }

    /// <summary>Under _readLock.</summary>
    private void ReleaseReader()
    {
        if (_clip != null && _clipPath != null)
            VideoDecoderService.Instance.Release(_clipPath, AnalysisOwner);
        _clip = null;
        _clipPath = null;
        _readerTrack = null;
        _lastIndex = -1;
        _lastImage = null;
        _luma = [];
        _tile = null;
    }
}
