namespace SparkyEdit.RotoPanel;

using SparkyEdit.AiModels;
using SparkyEdit.Features;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;

/// <summary>
/// Out-of-process GPU client for SAM-MT (<c>sam_mt_worker.py</c>).
/// Keeps one persistent Python process alive with the checkpoint resident in VRAM and falls back cleanly
/// (returning <c>null</c>) whenever Python, the SAM-MT repo/checkpoint, or the pipe is unavailable.
/// </summary>
internal static class SamMtClient
{
    private const byte CmdSolve = 1;
    private const byte CmdStep = 2;

    private static readonly object Gate = new();
    private static readonly byte[] MagicExpected = [(byte)'S', (byte)'A', (byte)'M', (byte)'T'];

    private static Process? _proc;
    private static Stream? _stdin;
    private static Stream? _stdout;
    private static DateTime _lastFailUtc = DateTime.MinValue;
    private static bool _exitHooked;
    private static FrameRgb? _activeWorkerFrame;
    private static bool _forceRestart; // the next step starts the follower again from the mask it is given (a correction was made)

    private static readonly SamModel ModelHandle = new();

    /// <summary>The SAM-MT model, for the Load / Eject buttons of the Rotoscoping panel.</summary>
    public static IAiModel Model => ModelHandle;

    /// <summary>SAM-MT as an <see cref="IAiModel"/>: loaded while its process is up, ejected by ending the process.</summary>
    private sealed class SamModel : IAiModel
    {
        public SamModel() => AiModelManager.Register(this);

        public string Name => "SAM-MT";

        public string? PackageId => AiPackageId.Roto;

        public bool IsInstalled
        {
            get
            {
                string? repo = FindRepoDir();
                if (repo == null || FindWorkerScript() == null)
                    return false;
                string? py = ResolvePythonExe(repo);
                return py != null && File.Exists(py) && File.Exists(Path.Combine(repo, "checkpoints", "sam-mt.pt"));
            }
        }

        public bool IsLoaded => IsWorkerRunning;

        /// <summary>A brush stroke is being solved or a Rotoscope run is going (a paused run still owns the follower's memory).</summary>
        public bool IsBusy => RotoSession.Instance.IsBusy || RotoSession.Instance.IsPropagating;

        public bool Load(out string? error)
        {
            bool ok;
            lock (Gate)
                ok = EnsureStartedLocked();
            error = ok ? null : "SAM-MT is not downloaded or could not be started. Download or repair it in AI Models.";
            return ok;
        }

        public void Eject() => Shutdown();
    }

    /// <summary>True while the SAM-MT process is up (the AI is loaded). The first brush stroke of a session has to start it, which takes a while.</summary>
    public static bool IsWorkerRunning
    {
        get
        {
            Process? p = _proc;
            try { return p is { HasExited: false }; }
            catch { return false; }
        }
    }

    /// <summary>The follower must not carry on from what it remembers: its next step starts again from the previous mask it is handed.</summary>
    public static void ForgetFollower()
    {
        lock (Gate)
        {
            _activeWorkerFrame = null;
            _forceRestart = true;
        }
    }

    /// <summary>
    /// Loads SAM-MT now (off the calling thread's critical path); false when it is not installed or fails.
    /// Any other AI model that is loaded is ejected first, so only one model sits in VRAM at a time.
    /// </summary>
    public static bool WarmUp() => AiModelManager.Activate(Model, out _);

    /// <summary>Runs single-frame segmentation via SAM-MT. Returns null to fall back to the CPU solver.</summary>
    public static RotoSegmenter.Output? TrySolve(
        FrameRgb frame,
        IReadOnlyList<BrushStroke> strokes,
        float[]? priorMask,
        int maxPoints)
    {
        int w = frame.Width, h = frame.Height, n = w * h;
        if (w <= 0 || h <= 0 || frame.Rgb.Length != n * 3)
            return null;

        SampleStrokePoints(strokes, w, h, out List<Vector2> fgPts, out List<List<Vector2>> bgGroups);
        bool hasPrior = priorMask != null && priorMask.Length == n;
        if (fgPts.Count == 0 && !hasPrior)
            return null;

        byte[]? priorBytes = null;
        if (hasPrior)
        {
            priorBytes = new byte[n];
            for (int i = 0; i < n; i++)
                priorBytes[i] = priorMask![i] > 0.5f ? (byte)1 : (byte)0;
        }

        byte[] packet;
        using (var ms = new MemoryStream(frame.Rgb.Length + n + 1024))
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(CmdSolve);
            bw.Write(w);
            bw.Write(h);
            bw.Write(frame.Rgb);
            bw.Write(priorBytes != null ? (byte)1 : (byte)0);
            if (priorBytes != null)
                bw.Write(priorBytes);

            bw.Write(fgPts.Count);
            foreach (Vector2 pt in fgPts)
            {
                bw.Write(pt.X);
                bw.Write(pt.Y);
            }

            bw.Write(bgGroups.Count);
            foreach (List<Vector2> grp in bgGroups)
            {
                bw.Write(grp.Count);
                foreach (Vector2 pt in grp)
                {
                    bw.Write(pt.X);
                    bw.Write(pt.Y);
                }
            }
            bw.Flush();
            packet = ms.ToArray();
        }

        byte[]? mask = ExchangeSolve(packet, frame, n);
        if (mask == null)
            return null;

        ApplyNegativeStrokesAndBuildCore(strokes, w, h, mask, out byte[]? core);
        byte[] cleanMask = (byte[])mask.Clone();
        Vector2[]? contour = RotoSegmenter.MaskToContour(mask, core, w, h, maxPoints);
        if (contour == null)
            return null;

        return new RotoSegmenter.Output { Contour = contour, Mask = cleanMask, FgHist = [], BgHist = [] };
    }

    /// <summary>Tracks the previous mask onto <paramref name="next"/> via SAM-MT's streaming memory state.</summary>
    public static RotoSegmenter.Output? TryPropagateStep(
        FrameRgb prev,
        float[] prevMask,
        FrameRgb next,
        int maxPoints)
    {
        int w = next.Width, h = next.Height, n = w * h;
        if (w <= 0 || h <= 0 || prev.Width != w || prev.Height != h)
            return null;
        if (prev.Rgb.Length != n * 3 || next.Rgb.Length != n * 3 || prevMask.Length != n)
            return null;

        byte[]? mask = ExchangeStep(prev, prevMask, next, w, h, n);
        if (mask == null)
            return null;

        byte[] cleanMask = (byte[])mask.Clone();
        Vector2[]? contour = RotoSegmenter.MaskToContour(mask, null, w, h, maxPoints);
        if (contour == null)
            return null;

        return new RotoSegmenter.Output { Contour = contour, Mask = cleanMask, FgHist = [], BgHist = [] };
    }

    private static byte[]? ExchangeSolve(byte[] requestPacket, FrameRgb activeFrame, int maskByteCount)
    {
        // Not loaded yet (or ejected, or another model took the GPU): load it as the one model in VRAM. Before the gate, never inside it.
        if (!IsWorkerRunning && !WarmUp())
            return null;

        lock (Gate)
        {
            if (!EnsureStartedLocked())
                return null;

            byte[]? mask = ExchangePacketLocked(requestPacket, maskByteCount);
            if (mask != null)
                _activeWorkerFrame = activeFrame;
            return mask;
        }
    }

    private static byte[]? ExchangeStep(FrameRgb prev, float[] prevMask, FrameRgb next, int w, int h, int n)
    {
        if (!IsWorkerRunning && !WarmUp())
            return null;

        lock (Gate)
        {
            if (!EnsureStartedLocked())
                return null;

            bool force = _forceRestart;
            bool samePrev = !force && ReferenceEquals(_activeWorkerFrame, prev);
            byte[] packet;
            if (samePrev)
            {
                packet = new byte[1 + 8 + 1 + next.Rgb.Length];
                packet[0] = CmdStep;
                BitConverter.TryWriteBytes(packet.AsSpan(1, 4), w);
                BitConverter.TryWriteBytes(packet.AsSpan(5, 4), h);
                packet[9] = 0;
                Buffer.BlockCopy(next.Rgb, 0, packet, 10, next.Rgb.Length);
            }
            else
            {
                packet = new byte[1 + 8 + 1 + prev.Rgb.Length + n + next.Rgb.Length];
                packet[0] = CmdStep;
                BitConverter.TryWriteBytes(packet.AsSpan(1, 4), w);
                BitConverter.TryWriteBytes(packet.AsSpan(5, 4), h);
                packet[9] = force ? (byte)2 : (byte)1; // 2 = start the follower again from this mask even if the picture is the one it saw last
                int offset = 10;
                Buffer.BlockCopy(prev.Rgb, 0, packet, offset, prev.Rgb.Length);
                offset += prev.Rgb.Length;
                for (int i = 0; i < n; i++)
                    packet[offset + i] = prevMask[i] > 0.5f ? (byte)1 : (byte)0;
                offset += n;
                Buffer.BlockCopy(next.Rgb, 0, packet, offset, next.Rgb.Length);
            }

            byte[]? mask = ExchangePacketLocked(packet, n);
            if (mask != null)
            {
                _activeWorkerFrame = next;
                _forceRestart = false;
            }
            return mask;
        }
    }

    private static byte[]? ExchangePacketLocked(byte[] requestPacket, int maskByteCount)
    {
        try
        {
            _stdin!.Write(requestPacket, 0, requestPacket.Length);
            _stdin.Flush();

            int status = _stdout!.ReadByte();
            if (status != 1)
            {
                ResetWorkerLocked(recordFailure: true);
                return null;
            }

            var mask = new byte[maskByteCount];
            _stdout.ReadExactly(mask, 0, maskByteCount);
            return mask;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[SamMtClient] Pipe error: {ex.Message}");
            ResetWorkerLocked(recordFailure: true);
            return null;
        }
    }

    private static bool EnsureStartedLocked()
    {
        if (_proc is { HasExited: false } && _stdin != null && _stdout != null)
            return true;

        ResetWorkerLocked(recordFailure: false);
        if ((DateTime.UtcNow - _lastFailUtc).TotalSeconds < 5.0)
            return false;

        string? repoDir = FindRepoDir();
        string? workerScript = FindWorkerScript();
        if (repoDir == null || workerScript == null)
        {
            _lastFailUtc = DateTime.UtcNow;
            return false;
        }

        string? pythonExe = ResolvePythonExe(repoDir);
        string ckptPath = Path.Combine(repoDir, "checkpoints", "sam-mt.pt");
        if (string.IsNullOrWhiteSpace(pythonExe) || !File.Exists(pythonExe) || !File.Exists(ckptPath))
        {
            _lastFailUtc = DateTime.UtcNow;
            return false;
        }

        Process? proc = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = pythonExe,
                Arguments = $"\"{workerScript}\" \"{repoDir}\"",
                WorkingDirectory = repoDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            AiInstallService.ApplyCleanPythonEnv(psi);

            proc = Process.Start(psi);
            if (proc == null)
            {
                _lastFailUtc = DateTime.UtcNow;
                return false;
            }

            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    Console.Error.WriteLine($"[SAM-MT] {e.Data}");
            };
            proc.BeginErrorReadLine();

            // A process that dies on its own leaves the model unloaded: tell the panels.
            proc.EnableRaisingEvents = true;
            proc.Exited += (_, _) => AiModelManager.NotifyChanged();

            var magic = new byte[4];
            proc.StandardOutput.BaseStream.ReadExactly(magic, 0, 4);
            for (int i = 0; i < 4; i++)
            {
                if (magic[i] != MagicExpected[i])
                    throw new InvalidDataException("Unexpected SAM-MT handshake header.");
            }

            _proc = proc;
            _stdin = proc.StandardInput.BaseStream;
            _stdout = proc.StandardOutput.BaseStream;

            if (!_exitHooked)
            {
                _exitHooked = true;
                AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown();
            }

            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[SamMtClient] Startup failed: {ex.Message}");
            try { proc?.Kill(entireProcessTree: true); } catch { }
            try { proc?.Dispose(); } catch { }
            _lastFailUtc = DateTime.UtcNow;
            return false;
        }
    }

    private static void ResetWorkerLocked(bool recordFailure)
    {
        if (recordFailure)
            _lastFailUtc = DateTime.UtcNow;

        _activeWorkerFrame = null;
        _forceRestart = false;
        _stdin = null;
        _stdout = null;
        if (_proc != null)
        {
            try { if (!_proc.HasExited) _proc.Kill(entireProcessTree: true); } catch { }
            try { _proc.Dispose(); } catch { }
            _proc = null;
        }
        AiModelManager.NotifyChanged();
    }

    private static void Shutdown()
    {
        lock (Gate)
            ResetWorkerLocked(recordFailure: false);
    }

    private static string? FindRepoDir()
    {
        string? env = Environment.GetEnvironmentVariable("SPARKY_SAM_MT_DIR");
        if (!string.IsNullOrWhiteSpace(env))
        {
            string trimmed = env.Trim();
            if (File.Exists(Path.Combine(trimmed, "checkpoints", "sam-mt.pt")))
                return trimmed;
            string sub = Path.Combine(trimmed, "repo");
            if (File.Exists(Path.Combine(sub, "checkpoints", "sam-mt.pt")))
                return sub;
        }

        if (AiInstallService.Instance.TryGetInstalled(AiPackageId.Roto, out string managedRepo, out _)
            && File.Exists(Path.Combine(managedRepo, "checkpoints", "sam-mt.pt")))
            return managedRepo;

        string bundled = Path.Combine(AppContext.BaseDirectory, "SAM-MT", "repo");
        return File.Exists(Path.Combine(bundled, "checkpoints", "sam-mt.pt")) ? bundled : null;
    }

    private static string? ResolvePythonExe(string repoDir)
    {
        string? envPy = Environment.GetEnvironmentVariable("SPARKY_SAM_MT_PYTHON");
        if (!string.IsNullOrWhiteSpace(envPy) && File.Exists(envPy.Trim()))
            return envPy.Trim();

        if (AiInstallService.Instance.TryGetInstalled(AiPackageId.Roto, out string managedRepo, out string managedPy)
            && string.Equals(Path.GetFullPath(repoDir), Path.GetFullPath(managedRepo), StringComparison.OrdinalIgnoreCase))
            return managedPy;

        string venvPy = Path.Combine(repoDir, ".venv", "Scripts", "python.exe");
        return File.Exists(venvPy) ? venvPy : null;
    }

    private static string? FindWorkerScript([CallerFilePath] string callerPath = "")
    {
        if (!string.IsNullOrEmpty(callerPath))
        {
            string? callerDir = Path.GetDirectoryName(callerPath);
            if (!string.IsNullOrEmpty(callerDir))
            {
                string nextToSource = Path.Combine(callerDir, "sam_mt_worker.py");
                if (File.Exists(nextToSource))
                    return nextToSource;
            }
        }

        string nextToRel = Path.Combine(AppContext.BaseDirectory, "Features", "Panels", "RotoPanel", "sam_mt_worker.py");
        if (File.Exists(nextToRel))
            return nextToRel;

        string nextToBin = Path.Combine(AppContext.BaseDirectory, "sam_mt_worker.py");
        if (File.Exists(nextToBin))
            return nextToBin;

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "Features", "Panels", "RotoPanel", "sam_mt_worker.py");
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private static void SampleStrokePoints(
        IReadOnlyList<BrushStroke> strokes,
        int w,
        int h,
        out List<Vector2> fgPts,
        out List<List<Vector2>> bgGroups)
    {
        fgPts = [];
        bgGroups = [];

        int fgStrokeCount = 0;
        foreach (BrushStroke s in strokes)
        {
            if (s.IsForeground && s.Uvs.Length > 0)
                fgStrokeCount++;
        }

        int maxPerFg = fgStrokeCount > 0 ? Math.Clamp(24 / fgStrokeCount, 2, 8) : 0;
        var allBgGroups = new List<List<Vector2>>();

        foreach (BrushStroke s in strokes)
        {
            if (s.Uvs.Length == 0)
                continue;

            if (s.IsForeground)
            {
                fgPts.AddRange(SamplePolyline(s.Uvs, w, h, maxPerFg));
            }
            else
            {
                List<Vector2> pts = SamplePolyline(s.Uvs, w, h, 6);
                if (pts.Count > 0)
                    allBgGroups.Add(pts);
            }
        }

        // Keep at most 12 background stroke targets so competing targets remain lightweight.
        if (allBgGroups.Count <= 12)
        {
            bgGroups = allBgGroups;
        }
        else
        {
            int start = allBgGroups.Count - 12;
            for (int i = start; i < allBgGroups.Count; i++)
                bgGroups.Add(allBgGroups[i]);
        }
    }

    private static List<Vector2> SamplePolyline(Vector2[] uvs, int w, int h, int maxPts)
    {
        var px = new Vector2[uvs.Length];
        for (int i = 0; i < uvs.Length; i++)
            px[i] = new Vector2(Math.Clamp(uvs[i].X * w, 0f, w - 1f), Math.Clamp(uvs[i].Y * h, 0f, h - 1f));

        if (px.Length == 1 || maxPts <= 1)
            return [px[0]];

        var cum = new float[px.Length];
        float total = 0f;
        for (int i = 1; i < px.Length; i++)
        {
            total += Vector2.Distance(px[i - 1], px[i]);
            cum[i] = total;
        }

        if (total < 1f)
            return [px[0]];

        int count = Math.Clamp(1 + (int)(total / 35f), 2, maxPts);
        var result = new List<Vector2>(count);
        int seg = 1;
        for (int k = 0; k < count; k++)
        {
            float target = (k * total) / (count - 1);
            while (seg < px.Length - 1 && cum[seg] < target)
                seg++;
            float prev = cum[seg - 1];
            float span = cum[seg] - prev;
            float t = span > 1e-5f ? Math.Clamp((target - prev) / span, 0f, 1f) : 0f;
            result.Add(Vector2.Lerp(px[seg - 1], px[seg], t));
        }
        return result;
    }

    private static void ApplyNegativeStrokesAndBuildCore(
        IReadOnlyList<BrushStroke> strokes,
        int w,
        int h,
        byte[] mask,
        out byte[]? core)
    {
        int n = w * h;
        var st = new sbyte[n];
        foreach (BrushStroke s in strokes)
        {
            if (s.Uvs.Length == 0)
                continue;

            float r = Math.Max(1.5f, s.RadiusUv * w);
            float hardFrac = r < 3f ? 1f : 0.55f;
            float hardR2 = (r * hardFrac) * (r * hardFrac);
            sbyte hv = s.IsForeground ? (sbyte)1 : (sbyte)-1;

            for (int k = 0; k < s.Uvs.Length; k++)
            {
                Vector2 a = s.Uvs[k];
                Vector2 b = k + 1 < s.Uvs.Length ? s.Uvs[k + 1] : a;
                float x0 = a.X * w, y0 = a.Y * h, x1 = b.X * w, y1 = b.Y * h;
                int bx0 = Math.Max(0, (int)MathF.Floor(Math.Min(x0, x1) - r));
                int by0 = Math.Max(0, (int)MathF.Floor(Math.Min(y0, y1) - r));
                int bx1 = Math.Min(w - 1, (int)MathF.Ceiling(Math.Max(x0, x1) + r));
                int by1 = Math.Min(h - 1, (int)MathF.Ceiling(Math.Max(y0, y1) + r));
                float dx = x1 - x0, dy = y1 - y0, len2 = (dx * dx) + (dy * dy);

                for (int y = by0; y <= by1; y++)
                {
                    for (int x = bx0; x <= bx1; x++)
                    {
                        float t = len2 > 1e-6f ? Math.Clamp((((x - x0) * dx) + ((y - y0) * dy)) / len2, 0f, 1f) : 0f;
                        float ex = x - (x0 + (t * dx)), ey = y - (y0 + (t * dy));
                        if (((ex * ex) + (ey * ey)) <= hardR2)
                            st[(y * w) + x] = hv;
                    }
                }
            }
        }

        byte[]? fgCore = null;
        bool hasOverlap = false;
        for (int i = 0; i < n; i++)
        {
            if (st[i] == -1)
            {
                mask[i] = 0;
            }
            else if (st[i] == 1)
            {
                fgCore ??= new byte[n];
                fgCore[i] = 1;
                if (mask[i] != 0)
                    hasOverlap = true;
            }
        }

        core = hasOverlap ? fgCore : null;
    }
}
