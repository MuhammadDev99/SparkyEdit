namespace SparkyEdit.Dev;

using SparkyEdit.Features;
using SparkyEdit.Mcp;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <param name="Image">Which picture (5 s each), 1-based.</param>
/// <param name="Cell">Which of its 16 cells, 1-based.</param>
/// <param name="Ms">Capture time since the recording started.</param>
/// <param name="DiffPercent">How different this frame is from the frame chosen for the segment before it (mean absolute pixel difference, 0..100).</param>
/// <param name="BlackPercent">Share of pure black pixels (black bars and black panels show up as a rise).</param>
internal sealed record DevPick(int Image, int Cell, double Ms, double DiffPercent, double BlackPercent, int FrameIndex, string File);

internal sealed class DevRecording
{
    public List<DevPick> Picks = new();
    public List<string> Images = new();
    public int Frames;
    public double Seconds;
    public int MissedSlots;
    public double LongestGapMs;
    public double CaptureAvgMs;

    /// <summary>Grabs that differ from the grab before them: what actually changed on screen, not how often the UI was asked to draw.</summary>
    public int UniqueFrames;
    public double UniqueFps;
    /// <summary>Longest time the picture stood still between two changes (ms), measured over the whole recording.</summary>
    public double LongestFreezeMs;
    /// <summary>Frames whose black share is clearly above the recording's usual (median + <see cref="DevRecorder.BlackMarginPercent"/>): black bars and black panels. Top half = viewers, bottom half = timeline.</summary>
    public int BadTopFrames, BadBottomFrames;
    public double BlackMedianTop, BlackMedianBottom, BlackMaxTop, BlackMaxBottom;
    public string? Problem;
}

/// <summary>
/// Records the main window at 60 frames per second and keeps, of every 312.5 ms segment, the frame that differs most from the frame kept for the segment before.
/// 16 segments = 5 s = one picture of 4 x 4 cells (recording_N.jpg); every kept frame is also written at full size to frames/. Short visual faults
/// (a black flash, a missing panel, a bar at an edge) are what makes a frame differ, so they are what ends up in the pictures.
/// The capture runs on its own thread with its own X connection and never touches the UI thread. Linux / X11 / Xwayland only.
/// </summary>
internal sealed class DevRecorder
{
    public const int CellsPerImage = 16;
    public const double SecondsPerImage = 5.0;
    public const double SegmentMs = SecondsPerImage * 1000.0 / CellsPerImage; // 312.5
    public const double TargetFps = 60.0;
    public const double BlackMarginPercent = 3.0;
    private const int Columns = 4;
    private const int CellWidth = 512;
    private const int SampleStep = 4; // the difference is measured on every 4th pixel of every 4th row
    private const int MaxStripBytes = 900_000; // the AI harness reads these pictures; very large files are refused

    private readonly IntPtr _xid;
    private readonly double _seconds;
    private readonly string _folder;
    private readonly TaskCompletionSource<DevRecording> _done = new();
    private volatile bool _finished;

    public DevRecorder(IntPtr xid, double seconds, string folder)
    {
        _xid = xid;
        _seconds = Math.Max(SecondsPerImage, Math.Ceiling(seconds / SecondsPerImage) * SecondsPerImage);
        _folder = folder;
    }

    public bool IsDone => _finished;
    public Task<DevRecording> Result => _done.Task;

    public void Start()
    {
        var thread = new Thread(Run) { IsBackground = true, Name = "DevRecorder", Priority = ThreadPriority.AboveNormal };
        thread.Start();
    }

    private sealed class Candidate
    {
        public byte[] Bgra = Array.Empty<byte>();
        public byte[] Small = Array.Empty<byte>();
        public int Width, Height, FrameIndex;
        public double Ms, Diff;
    }

    private sealed class Selected
    {
        public Candidate Frame = null!;
        public int Segment;
    }

    private void Run()
    {
        var result = new DevRecording();
        var queue = new BlockingCollection<Selected>(3);
        var cells = new ConcurrentDictionary<int, (StripCell Cell, DevPick Pick)>();
        Task worker = Task.CompletedTask;
        try
        {
            using var grabber = new LinuxX11.WindowRecorder();
            if (!grabber.IsOpen || !grabber.TryGetSize(_xid, out int w0, out int h0))
            {
                result.Problem = "Recording is not available: the X11 window could not be read (Linux / X11 / Xwayland only).";
                return;
            }

            string framesDir = Path.Combine(_folder, "frames");
            Directory.CreateDirectory(framesDir);
            foreach (string old in Directory.GetFiles(framesDir))
                File.Delete(old);
            foreach (string old in Directory.GetFiles(_folder, "recording_*.jpg"))
                File.Delete(old);

            worker = Task.Run(() =>
            {
                foreach (Selected sel in queue.GetConsumingEnumerable())
                {
                    Candidate c = sel.Frame;
                    int image = sel.Segment / CellsPerImage, cell = sel.Segment % CellsPerImage;
                    byte[] rgb = FrameCapture.BgraToRgb(c.Bgra, c.Width, c.Height, CellWidth, out int cw, out int ch);
                    long black = 0;
                    for (int i = 0; i < rgb.Length; i += 3)
                        if (rgb[i] + rgb[i + 1] + rgb[i + 2] < 6)
                            black++;

                    // The full size frame, to look at a cell in detail
                    byte[] full = FrameCapture.BgraToRgb(c.Bgra, c.Width, c.Height, c.Width, out int fw, out int fh);
                    string name = $"r{image + 1}_c{cell + 1:00}_t{c.Ms / 1000.0:0.000}s.jpg";
                    File.WriteAllBytes(Path.Combine(framesDir, name), DevBenchmark.Jpeg(full, fw, fh, 85));

                    double inImage = (c.Ms - image * SecondsPerImage * 1000.0) / 1000.0;
                    var pick = new DevPick(image + 1, cell + 1, c.Ms, c.Diff, 100.0 * black / (cw * ch), c.FrameIndex, "frames/" + name);
                    cells[sel.Segment] = (new StripCell(rgb, cw, ch, $"#{cell + 1} {inImage:0.00}s d{c.Diff:0.0}%"), pick);
                    ArrayPool<byte>.Shared.Return(c.Bgra);
                }
            });

            int totalSegments = (int)Math.Round(_seconds * 1000.0 / SegmentMs);
            double totalMs = _seconds * 1000.0;
            double slotMs = 1000.0 / TargetFps;
            int bufferSize = w0 * h0 * 4;
            byte[] scratch = ArrayPool<byte>.Shared.Rent(bufferSize);
            Candidate? best = null;
            byte[]? previousSmall = null; // of the frame kept for the segment before
            int segment = 0, frameIndex = 0, slot = 0;
            double lastMs = 0, gapMax = 0, grabMs = 0;
            byte[]? previousGrab = null;
            int unique = 0;
            double lastUniqueMs = -1, freezeMax = 0;
            var blackTop = new List<double>();
            var blackBottom = new List<double>();
            long t0 = Stopwatch.GetTimestamp();
            double Now() => (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;

            void Commit(int seg)
            {
                if (best == null)
                    return;
                previousSmall = best.Small;
                queue.Add(new Selected { Frame = best, Segment = seg });
                best = null;
            }

            while (true)
            {
                double target = slot * slotMs;
                double now = Now();
                if (now >= totalMs)
                    break;
                while (now < target)
                {
                    if (target - now > 2.0)
                        Thread.Sleep(1);
                    else
                        Thread.SpinWait(40);
                    now = Now();
                }

                double a = Now();
                bool ok = grabber.TryGrab(_xid, scratch, out int w, out int h) && w == w0 && h == h0;
                double t = Now();
                grabMs += t - a;

                if (ok)
                {
                    int seg = Math.Min(totalSegments - 1, (int)(t / SegmentMs));
                    if (seg != segment)
                    {
                        Commit(segment);
                        segment = seg;
                    }

                    byte[] small = Sample(scratch, w, h);
                    double changed = previousGrab != null ? Difference(small, previousGrab) : 100.0;
                    if (changed > 0.02)
                    {
                        unique++;
                        if (lastUniqueMs >= 0)
                            freezeMax = Math.Max(freezeMax, t - lastUniqueMs);
                        lastUniqueMs = t;
                    }
                    previousGrab = small;
                    BlackShare(small, w / SampleStep, h / SampleStep, out double top, out double bottom);
                    blackTop.Add(top);
                    blackBottom.Add(bottom);
                    previousSmall ??= small; // the first frame is the reference for the first segment
                    double diff = Difference(small, previousSmall);
                    if (best == null || diff > best.Diff)
                    {
                        if (best != null)
                            ArrayPool<byte>.Shared.Return(best.Bgra);
                        best = new Candidate { Bgra = scratch, Small = small, Width = w, Height = h, FrameIndex = frameIndex, Ms = t, Diff = diff };
                        scratch = ArrayPool<byte>.Shared.Rent(bufferSize);
                    }
                    if (frameIndex > 0)
                        gapMax = Math.Max(gapMax, t - lastMs);
                    lastMs = t;
                    frameIndex++;
                }

                // The next 60 Hz slot after now; slots that went by while grabbing are counted as missed
                int next = (int)Math.Floor(Now() / slotMs) + 1;
                result.MissedSlots += Math.Max(0, next - (slot + 1));
                slot = next;
            }

            Commit(segment);
            ArrayPool<byte>.Shared.Return(scratch);
            queue.CompleteAdding();
            worker.Wait();

            result.Frames = frameIndex;
            result.Seconds = _seconds;
            result.LongestGapMs = gapMax;
            result.CaptureAvgMs = frameIndex > 0 ? grabMs / frameIndex : 0;
            result.UniqueFrames = unique;
            result.UniqueFps = unique / _seconds;
            result.LongestFreezeMs = freezeMax;
            Judge(blackTop, out result.BlackMedianTop, out result.BlackMaxTop, out result.BadTopFrames);
            Judge(blackBottom, out result.BlackMedianBottom, out result.BlackMaxBottom, out result.BadBottomFrames);
            if (frameIndex == 0)
                result.Problem = "No frame could be captured from the window.";

            // One picture per 5 s. A segment without a frame stays a dark empty cell.
            int images = (int)Math.Ceiling(totalSegments / (double)CellsPerImage);
            for (int image = 0; image < images; image++)
            {
                StripCell? sample = cells.Values.Select(v => (StripCell?)v.Cell).FirstOrDefault();
                if (sample == null)
                    break;
                var list = new List<StripCell>();
                for (int cell = 0; cell < CellsPerImage; cell++)
                {
                    int seg = image * CellsPerImage + cell;
                    if (cells.TryGetValue(seg, out var entry))
                    {
                        list.Add(entry.Cell);
                        result.Picks.Add(entry.Pick);
                    }
                    else
                    {
                        list.Add(new StripCell(new byte[sample.Value.Width * sample.Value.Height * 3], sample.Value.Width, sample.Value.Height, $"#{cell + 1} no frame"));
                    }
                }
                byte[] rgb = StripComposer.Compose(list, Columns, out int sw, out int sh);
                string file = Path.Combine(_folder, $"recording_{image + 1}.jpg");
                File.WriteAllBytes(file, JpegUnderLimit(rgb, sw, sh));
                result.Images.Add(file);
            }
            result.Picks = result.Picks.OrderBy(p => p.Ms).ToList();
        }
        catch (Exception ex)
        {
            result.Problem = "Recording failed: " + ex.Message;
            try { queue.CompleteAdding(); } catch { }
        }
        finally
        {
            _finished = true;
            _done.TrySetResult(result);
        }
    }

    /// <summary>Every 4th pixel of every 4th row, as BGR.</summary>
    private static byte[] Sample(byte[] bgra, int w, int h)
    {
        int sw = w / SampleStep, sh = h / SampleStep;
        var small = new byte[sw * sh * 3];
        int o = 0;
        for (int y = 0; y < sh; y++)
        {
            int row = y * SampleStep * w * 4;
            for (int x = 0; x < sw; x++)
            {
                int i = row + x * SampleStep * 4;
                small[o++] = bgra[i];
                small[o++] = bgra[i + 1];
                small[o++] = bgra[i + 2];
            }
        }
        return small;
    }

    /// <summary>Share of (nearly) black sampled pixels in the top and the bottom half of the window.</summary>
    private static void BlackShare(byte[] bgr, int sw, int sh, out double top, out double bottom)
    {
        long blackTop = 0, blackBottom = 0, countTop = 0, countBottom = 0;
        int half = sh / 2;
        for (int y = 0; y < sh; y++)
        {
            int i = y * sw * 3;
            long black = 0;
            for (int x = 0; x < sw; x++, i += 3)
                if (bgr[i] + bgr[i + 1] + bgr[i + 2] < 12)
                    black++;
            if (y < half)
            {
                blackTop += black;
                countTop += sw;
            }
            else
            {
                blackBottom += black;
                countBottom += sw;
            }
        }
        top = countTop > 0 ? 100.0 * blackTop / countTop : 0;
        bottom = countBottom > 0 ? 100.0 * blackBottom / countBottom : 0;
    }

    private static void Judge(List<double> shares, out double median, out double max, out int bad)
    {
        median = max = 0;
        bad = 0;
        if (shares.Count == 0)
            return;
        median = shares.OrderBy(v => v).ElementAt(shares.Count / 2);
        max = shares.Max();
        double limit = median + BlackMarginPercent;
        bad = shares.Count(v => v > limit);
    }

    /// <summary>Mean absolute difference per channel, in percent of full scale.</summary>
    private static double Difference(byte[] a, byte[] b)
    {
        if (a.Length != b.Length || a.Length == 0)
            return 0;
        long sum = 0;
        for (int i = 0; i < a.Length; i++)
            sum += Math.Abs(a[i] - b[i]);
        return 100.0 * sum / ((double)a.Length * 255.0);
    }

    private static byte[] JpegUnderLimit(byte[] rgb, int w, int h)
    {
        byte[] data = Array.Empty<byte>();
        for (int quality = 84; quality >= 40; quality -= 8)
        {
            data = DevBenchmark.Jpeg(rgb, w, h, quality);
            if (data.Length <= MaxStripBytes)
                break;
        }
        return data;
    }
}
