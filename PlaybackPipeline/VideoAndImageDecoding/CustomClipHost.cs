namespace SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

/// <param name="World">The real 3D content the world sent besides its picture (contract output <c>geometry</c>, see <see cref="CustomWorldReader"/>). Null for a world that sent none: such a clip is only its picture.</param>
public sealed record CustomFrameResult(byte[]? Bgra, int Width, int Height, bool HasAlpha, string? Error, CustomWorldFrame? World = null);

/// <summary>
/// Manages persistent out-of-process worker processes for <see cref="CustomAsset"/> clips.
/// Protocol: 1 JSON line on stdin -> 16-byte <c>"SPCF"</c> binary header + raw BGRA8 (or UTF-8 error) on stdout.
/// Features: 64-frame LRU cache, stateful reset on seek-back or param change, timeout + crash isolation, idle cleanup.
/// </summary>
public sealed class CustomClipHost : IDisposable
{
    private static readonly Lazy<CustomClipHost> LazyInstance = new(() => new CustomClipHost(), LazyThreadSafetyMode.ExecutionAndPublication);
    public static CustomClipHost Instance => LazyInstance.Value;

    public static void DisposeIfCreated()
    {
        if (LazyInstance.IsValueCreated)
            LazyInstance.Value.Dispose();
    }

    private const int MaxCacheEntries = 64;
    private static readonly TimeSpan PreviewTimeout = TimeSpan.FromSeconds(5);

    private readonly record struct CacheKey(string ManifestPath, long MtimeTicks, int Frame, int Width, int Height, string ParamsHash, bool GeometryOnly = false);

    private sealed class CacheEntry
    {
        public required byte[] Bgra;
        public int Width;
        public int Height;
        public bool HasAlpha;
        public CustomWorldFrame? World;
        public long LastUse;
    }

    private sealed class WorkerState : IDisposable
    {
        public Process? Process;
        public int LastFrame = -1;
        public string LastParamsHash = string.Empty;
        public long MtimeTicks;
        public readonly StringBuilder StderrTail = new();

        public void Dispose()
        {
            if (Process != null)
            {
                try { if (!Process.HasExited) Process.Kill(true); } catch { }
                Process.Dispose();
                Process = null;
            }
            LastFrame = -1;
        }
    }

    private readonly object _gate = new();
    private readonly Dictionary<(int OwnerId, string ManifestPath), WorkerState> _workers = [];
    private readonly Dictionary<CacheKey, CacheEntry> _cache = [];
    private long _tick;
    private bool _disposed;

    private CustomClipHost()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Dispose();
    }

    public CustomFrameResult RenderFrame(int ownerId, CustomManifest manifest, int frame, double time, double fps, int width, int height, JObject? paramsObj, TimeSpan? timeout = null, CustomCameraPose? camera = null, bool geometryOnly = false)
    {
        if (_disposed)
            return new CustomFrameResult(null, 0, 0, false, "CustomClipHost is disposed.");

        int w = Math.Clamp(width, 16, 3840);
        int h = Math.Clamp(height, 16, 2160);
        int f = Math.Max(0, frame);
        long mtime = File.Exists(manifest.ManifestPath) ? File.GetLastWriteTimeUtc(manifest.ManifestPath).Ticks : 0;
        string paramsJson = (paramsObj ?? new JObject()).ToString(Formatting.None);
        string paramsHash = HashString(paramsJson);
        // geometryOnly: the caller draws the world's real 3D content and never shows the flat picture, so the worker is told not to draw it (only a world that declared geometry can be asked)
        bool geoOnly = geometryOnly && manifest.ProvidesWorld;

        var key = new CacheKey(manifest.ManifestPath, mtime, f, w, h, paramsHash, geoOnly);
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out CacheEntry? hit))
            {
                hit.LastUse = ++_tick;
                return new CustomFrameResult(hit.Bgra, hit.Width, hit.Height, hit.HasAlpha, null, hit.World);
            }
        }

        WorkerState worker;
        lock (_gate)
        {
            if (!_workers.TryGetValue((ownerId, manifest.ManifestPath), out worker!))
            {
                worker = new WorkerState { MtimeTicks = mtime };
                _workers[(ownerId, manifest.ManifestPath)] = worker;
            }
            else if (worker.MtimeTicks != mtime)
            {
                worker.Dispose();
                worker.MtimeTicks = mtime;
            }
        }

        CustomFrameResult result;
        lock (worker)
        {
            bool needReset = manifest.Stateful && (worker.Process == null || worker.Process.HasExited || f <= worker.LastFrame || worker.LastParamsHash != paramsHash);
            if (worker.Process == null || worker.Process.HasExited)
            {
                if (!TryStartWorker(manifest, worker, out string? startErr))
                    return new CustomFrameResult(null, 0, 0, false, startErr);
                needReset = true;
            }

            result = RequestFrameLocked(worker, manifest, f, time, fps, w, h, needReset, paramsObj ?? new JObject(), timeout ?? PreviewTimeout, manifest.AcceptsInput("camera") ? camera : null, geoOnly);
            if (result.Bgra != null)
            {
                worker.LastFrame = f;
                worker.LastParamsHash = paramsHash;
            }
            else
            {
                // Clean up failed/crashed worker so next reload starts fresh
                worker.Dispose();
            }
        }

        if (result.Bgra != null)
        {
            lock (_gate)
            {
                _cache[key] = new CacheEntry
                {
                    Bgra = result.Bgra,
                    Width = result.Width,
                    Height = result.Height,
                    HasAlpha = result.HasAlpha,
                    World = result.World,
                    LastUse = ++_tick,
                };
                TrimCacheLocked();
            }
        }
        return result;
    }

    /// <summary>
    /// The world (real 3D content) of a frame that was already rendered for the picture, or false when it is not in the cache (never rendered, evicted, or the world sent none).
    /// The renderer asks with the same numbers the picture was requested with; it never starts a worker itself, so the render thread cannot block on one.
    /// </summary>
    public bool TryGetWorld(CustomManifest manifest, int frame, int width, int height, JObject? paramsObj, out CustomWorldFrame world, bool geometryOnly = false)
    {
        world = CustomWorldFrame.Empty;
        int w = Math.Clamp(width, 16, 3840);
        int h = Math.Clamp(height, 16, 2160);
        long mtime = File.Exists(manifest.ManifestPath) ? File.GetLastWriteTimeUtc(manifest.ManifestPath).Ticks : 0;
        string paramsHash = HashString((paramsObj ?? new JObject()).ToString(Formatting.None));
        var key = new CacheKey(manifest.ManifestPath, mtime, Math.Max(0, frame), w, h, paramsHash, geometryOnly && manifest.ProvidesWorld);
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out CacheEntry? hit) && hit.World != null)
            {
                hit.LastUse = ++_tick;
                world = hit.World;
                return true;
            }
        }
        return false;
    }

    public void Invalidate(string manifestPath)
    {
        string full = Path.GetFullPath(manifestPath);
        lock (_gate)
        {
            foreach (var kv in _workers)
            {
                if (string.Equals(kv.Key.ManifestPath, full, StringComparison.OrdinalIgnoreCase))
                    kv.Value.Dispose();
            }
            var toRemove = new List<CacheKey>();
            foreach (CacheKey k in _cache.Keys)
            {
                if (string.Equals(k.ManifestPath, full, StringComparison.OrdinalIgnoreCase))
                    toRemove.Add(k);
            }
            foreach (CacheKey k in toRemove)
                _cache.Remove(k);
        }
    }

    private static bool TryStartWorker(CustomManifest manifest, WorkerState worker, out string? error)
    {
        error = null;
        try
        {
            var psi = new ProcessStartInfo(manifest.Command[0])
            {
                WorkingDirectory = manifest.WorkingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            for (int i = 1; i < manifest.Command.Count; i++)
                psi.ArgumentList.Add(manifest.Command[i]);

            Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start returned null.");
            worker.StderrTail.Clear();
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                lock (worker.StderrTail)
                {
                    if (worker.StderrTail.Length > 2000)
                        worker.StderrTail.Remove(0, worker.StderrTail.Length - 1000);
                    worker.StderrTail.AppendLine(e.Data);
                }
            };
            proc.BeginErrorReadLine();
            worker.Process = proc;
            worker.LastFrame = -1;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Could not start custom clip '{manifest.Name}': {ex.Message}";
            return false;
        }
    }

    private static CustomFrameResult RequestFrameLocked(
        WorkerState worker, CustomManifest manifest, int frame, double time, double fps, int w, int h, bool reset, JObject paramsObj, TimeSpan timeout, CustomCameraPose? camera = null, bool geometryOnly = false)
    {
        Process proc = worker.Process!;
        var req = new JObject
        {
            ["frame"] = frame,
            ["time"] = Math.Round(time, 6),
            ["fps"] = fps,
            ["width"] = w,
            ["height"] = h,
            ["reset"] = reset,
            ["params"] = paramsObj,
        };
        if (manifest.ProvidesWorld)
            req["world"] = true;   // only for a world that declared "geometry": it may answer with the world section (header flag bit 2). Everything else sees exactly the request it always saw
        if (geometryOnly)
            req["picture"] = false;   // the editor draws the geometry and ignores the flat picture: a worker that knows this flag skips drawing it (one that does not simply sends it)
        if (camera != null)
            req["camera"] = camera.ToJson();   // only for a world that declared "camera" (RenderFrame checks): everything else sees exactly the request it always saw

        using var cts = new CancellationTokenSource(timeout);
        using CancellationTokenRegistration reg = cts.Token.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(true); } catch { }
        });

        try
        {
            byte[] line = Encoding.UTF8.GetBytes(req.ToString(Formatting.None) + "\n");
            proc.StandardInput.BaseStream.Write(line, 0, line.Length);
            proc.StandardInput.BaseStream.Flush();

            Stream stdout = proc.StandardOutput.BaseStream;
            byte[] hdr = new byte[16];
            if (!ReadExact(stdout, hdr, 16))
            {
                string errTail;
                lock (worker.StderrTail) errTail = worker.StderrTail.ToString().Trim();
                return new CustomFrameResult(null, 0, 0, false,
                    $"Custom clip '{manifest.Name}' exited unexpectedly" + (errTail.Length > 0 ? ": " + errTail : "."));
            }

            if (hdr[0] != (byte)'S' || hdr[1] != (byte)'P' || hdr[2] != (byte)'C' || hdr[3] != (byte)'F')
                return new CustomFrameResult(null, 0, 0, false, $"Custom clip '{manifest.Name}' returned invalid header (expected 'SPCF').");

            int rw = BitConverter.ToInt32(hdr, 4);
            int rh = BitConverter.ToInt32(hdr, 8);
            uint flags = BitConverter.ToUInt32(hdr, 12);
            bool hasAlpha = (flags & 1u) != 0;
            bool isError = (flags & 2u) != 0;
            bool hasWorld = (flags & 4u) != 0 && manifest.ProvidesWorld;   // a world that did not declare geometry cannot make the editor read extra bytes

            if (isError)
            {
                int errLen = Math.Clamp(rw, 0, 65536);
                byte[] errBytes = new byte[errLen];
                ReadExact(stdout, errBytes, errLen);
                return new CustomFrameResult(null, 0, 0, false, Encoding.UTF8.GetString(errBytes));
            }

            if (rw <= 0 || rh <= 0 || rw > 3840 || rh > 2160)
                return new CustomFrameResult(null, 0, 0, false, $"Custom clip '{manifest.Name}' returned invalid dimensions {rw}x{rh}.");

            int byteCount = rw * rh * 4;
            byte[] bgra = new byte[byteCount];
            if (!ReadExact(stdout, bgra, byteCount))
                return new CustomFrameResult(null, 0, 0, false, $"Custom clip '{manifest.Name}' closed pipe mid-frame.");

            CustomWorldFrame? world = null;
            if (hasWorld)
            {
                byte[] lenBytes = new byte[4];
                if (!ReadExact(stdout, lenBytes, 4))
                    return new CustomFrameResult(null, 0, 0, false, $"Custom clip '{manifest.Name}' closed pipe before its world section.");
                uint sectionLen = BitConverter.ToUInt32(lenBytes, 0);
                if (sectionLen > CustomWorldReader.MaxSectionBytes)
                    return new CustomFrameResult(null, 0, 0, false, $"Custom clip '{manifest.Name}' sent a world section of {sectionLen:N0} bytes (limit {CustomWorldReader.MaxSectionBytes:N0}).");
                byte[] section = new byte[sectionLen];
                if (!ReadExact(stdout, section, (int)sectionLen))
                    return new CustomFrameResult(null, 0, 0, false, $"Custom clip '{manifest.Name}' closed pipe mid world section.");
                world = CustomWorldReader.Read(section);
                if (world.Problem != null)
                    SparkyLogger.Log($"Custom clip '{manifest.Name}', frame {frame}: {world.Problem}.", "CustomClip");
            }

            return new CustomFrameResult(bgra, rw, rh, hasAlpha, null, world);
        }
        catch (Exception ex) when (cts.IsCancellationRequested)
        {
            return new CustomFrameResult(null, 0, 0, false, $"Custom clip '{manifest.Name}' timed out after {timeout.TotalSeconds:0.#}s.");
        }
        catch (Exception ex)
        {
            return new CustomFrameResult(null, 0, 0, false, $"Custom clip '{manifest.Name}' failed: {ex.Message}");
        }
    }

    private static bool ReadExact(Stream s, byte[] buf, int count)
    {
        int read = 0;
        while (read < count)
        {
            int n = s.Read(buf, read, count - read);
            if (n <= 0)
                return false;
            read += n;
        }
        return true;
    }

    private void TrimCacheLocked()
    {
        while (_cache.Count > MaxCacheEntries)
        {
            CacheKey? oldest = null;
            long best = long.MaxValue;
            foreach (var kv in _cache)
            {
                if (kv.Value.LastUse < best)
                {
                    best = kv.Value.LastUse;
                    oldest = kv.Key;
                }
            }
            if (oldest is { } k) _cache.Remove(k);
            else break;
        }
    }

    private static string HashString(string s) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))[..8]).ToLowerInvariant();

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (WorkerState w in _workers.Values)
                w.Dispose();
            _workers.Clear();
            _cache.Clear();
        }
    }
}
