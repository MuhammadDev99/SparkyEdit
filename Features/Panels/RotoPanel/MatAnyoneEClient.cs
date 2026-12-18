namespace SparkyEdit.RotoPanel;

using Newtonsoft.Json.Linq;
using SparkyEdit.AiModels;
using SparkyEdit.Features;
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Out-of-process runner for <c>matanyone_e_worker.py</c> (MatAnyone-E sparse memory video matting).
/// Takes a frame-0 segmentation mask from SAM-MT Smart Brush and propagates a soft 0..255 alpha matte video
/// registered in <see cref="RotoMatteStore"/>.
/// </summary>
internal static class MatAnyoneEClient
{
    public readonly record struct MatteVideoResult(string MattePath, int Frames, int Width, int Height);

    public static bool IsAvailable
        => TryResolvePaths(out _, out _, out _, out _);

    private static bool TryResolvePaths(out string pythonExe, out string checkpointPath, out string repoDir, out string workerScript, [CallerFilePath] string callerPath = "")
    {
        pythonExe = string.Empty;
        checkpointPath = string.Empty;
        repoDir = string.Empty;
        workerScript = string.Empty;

        string? toolRoot = null;
        if (AiInstallService.Instance.TryGetInstalled(AiPackageId.Roto, out string managedRepo, out string managedPy))
        {
            pythonExe = managedPy;
            toolRoot = Path.GetDirectoryName(managedRepo);
        }

        if (string.IsNullOrEmpty(toolRoot))
            return false;

        checkpointPath = Path.Combine(toolRoot, "checkpoints", "matanyone_e.pth");
        repoDir = Path.Combine(toolRoot, "matanyone-e-repo");
        if (!File.Exists(pythonExe) || !File.Exists(checkpointPath) || !Directory.Exists(repoDir))
            return false;

        workerScript = FindWorkerScript(callerPath) ?? string.Empty;
        return !string.IsNullOrEmpty(workerScript) && File.Exists(workerScript);
    }

    private static string? FindWorkerScript(string callerPath)
    {
        if (!string.IsNullOrEmpty(callerPath))
        {
            string? dir = Path.GetDirectoryName(callerPath);
            if (!string.IsNullOrEmpty(dir))
            {
                string p = Path.Combine(dir, "matanyone_e_worker.py");
                if (File.Exists(p))
                    return p;
            }
        }

        string nextToRel = Path.Combine(AppContext.BaseDirectory, "Features", "Panels", "RotoPanel", "matanyone_e_worker.py");
        if (File.Exists(nextToRel))
            return nextToRel;

        var cur = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 6 && cur != null; i++, cur = cur.Parent)
        {
            string p = Path.Combine(cur.FullName, "Features", "Panels", "RotoPanel", "matanyone_e_worker.py");
            if (File.Exists(p))
                return p;
        }
        return null;
    }

    public static async Task<MatteVideoResult?> PropagateAsync(
        string sourceVideoPath,
        FrameRgb frame0,
        float[] frame0Mask,
        double startSec,
        double endSec,
        double fps,
        CancellationToken ct)
    {
        if (!TryResolvePaths(out string pythonExe, out string checkpointPath, out string repoDir, out string workerScript))
            return null;
        if (!File.Exists(sourceVideoPath) || frame0Mask.Length != frame0.Width * frame0.Height)
            return null;

        string outMattePath = RotoMatteStore.NewMattePath(sourceVideoPath, startSec, endSec);
        string tmpMaskPath = Path.Combine(Path.GetTempPath(), $"sparky_roto_m0_{Guid.NewGuid():N}.png");
        try
        {
            WriteGrayscalePng(tmpMaskPath, frame0.Width, frame0.Height, frame0Mask);

            var psi = new ProcessStartInfo(pythonExe)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add(workerScript);
            psi.ArgumentList.Add("--video"); psi.ArgumentList.Add(sourceVideoPath);
            psi.ArgumentList.Add("--mask"); psi.ArgumentList.Add(tmpMaskPath);
            psi.ArgumentList.Add("--start"); psi.ArgumentList.Add(startSec.ToString("F6", CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("--end"); psi.ArgumentList.Add(endSec.ToString("F6", CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("--fps"); psi.ArgumentList.Add(fps.ToString("F3", CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("--out"); psi.ArgumentList.Add(outMattePath);
            psi.ArgumentList.Add("--checkpoint"); psi.ArgumentList.Add(checkpointPath);
            psi.ArgumentList.Add("--repo"); psi.ArgumentList.Add(repoDir);

            using var proc = Process.Start(psi);
            if (proc == null)
                return null;

            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            string stdout = await stdoutTask;
            string stderr = await stderrTask;

            if (proc.ExitCode != 0 || !File.Exists(outMattePath))
            {
                Console.Error.WriteLine($"[MatAnyoneEClient] Worker failed (exit {proc.ExitCode}): {stderr}");
                return null;
            }

            string lastLine = stdout.Trim();
            int nl = lastLine.LastIndexOf('\n');
            if (nl >= 0)
                lastLine = lastLine[(nl + 1)..].Trim();

            var info = JObject.Parse(lastLine);
            if (info["ok"]?.Value<bool>() != true)
                return null;

            int frames = info["frames"]?.Value<int>() ?? 0;
            int width = info["width"]?.Value<int>() ?? frame0.Width;
            int height = info["height"]?.Value<int>() ?? frame0.Height;
            double actualStart = info["start_sec"]?.Value<double>() ?? startSec;
            double actualEnd = info["end_sec"]?.Value<double>() ?? endSec;
            double actualFps = info["fps"]?.Value<double>() ?? fps;
            RotoMatteStore.Register(sourceVideoPath, outMattePath, actualStart, actualEnd, actualFps, width, height);
            return new MatteVideoResult(outMattePath, frames, width, height);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[MatAnyoneEClient] Error: {ex.Message}");
            return null;
        }
        finally
        {
            try { if (File.Exists(tmpMaskPath)) File.Delete(tmpMaskPath); }
            catch { }
        }
    }

    private static void WriteGrayscalePng(string path, int width, int height, float[] mask)
    {
        using var fs = File.Create(path);
        fs.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        byte[] ihdr = new byte[13];
        WriteBE(ihdr, 0, (uint)width);
        WriteBE(ihdr, 4, (uint)height);
        ihdr[8] = 8; // 8-bit
        ihdr[9] = 0; // grayscale
        WriteChunk(fs, "IHDR"u8, ihdr);

        byte[] raw = new byte[height * (width + 1)];
        for (int y = 0; y < height; y++)
        {
            int rowOff = y * (width + 1);
            raw[rowOff] = 0;
            int srcOff = y * width;
            for (int x = 0; x < width; x++)
                raw[rowOff + 1 + x] = mask[srcOff + x] > 0.5f ? (byte)255 : (byte)0;
        }

        using var ms = new MemoryStream();
        using (var zs = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            zs.Write(raw, 0, raw.Length);
        WriteChunk(fs, "IDAT"u8, ms.ToArray());
        WriteChunk(fs, "IEND"u8, []);
    }

    private static void WriteChunk(Stream s, ReadOnlySpan<byte> tag, ReadOnlySpan<byte> data)
    {
        byte[] len = new byte[4];
        WriteBE(len, 0, (uint)data.Length);
        s.Write(len);
        s.Write(tag);
        s.Write(data);
        uint crc = Crc32(tag, data);
        WriteBE(len, 0, crc);
        s.Write(len);
    }

    private static void WriteBE(byte[] buf, int offset, uint val)
    {
        buf[offset] = (byte)(val >> 24);
        buf[offset + 1] = (byte)(val >> 16);
        buf[offset + 2] = (byte)(val >> 8);
        buf[offset + 3] = (byte)val;
    }

    private static uint Crc32(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte v in a) crc = StepCrc(crc, v);
        foreach (byte v in b) crc = StepCrc(crc, v);
        return crc ^ 0xFFFFFFFFu;
    }

    private static uint StepCrc(uint crc, byte v)
    {
        crc ^= v;
        for (int i = 0; i < 8; i++)
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : (crc >> 1);
        return crc;
    }
}
