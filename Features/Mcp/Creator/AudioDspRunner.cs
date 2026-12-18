namespace SparkyEdit.Mcp.Creator;

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal sealed record AudioDspOptions
{
    public required string Code { get; init; }
    public string Name { get; init; } = "DspAudio";
    public double Duration { get; init; } = 2.0;
    public int SampleRate { get; init; } = 48000;
}

internal sealed record AudioDspResult(string Path, int SampleRate, int SampleCount, double Duration, bool CacheHit);

/// <summary>
/// Runs deterministic JavaScript DSP audio synthesis scripts via Node.js and writes hash-cached 48 kHz stereo PCM16 WAVs.
/// Scripts define either <c>render(L, R, sr, duration)</c> or <c>sample(t, sr, i)</c> returning <c>[L, R]</c> or mono float.
/// </summary>
internal static class AudioDspRunner
{
    public static string OutputFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SparkyEdit", "MCP Audio");

    public static string ComputeHash(AudioDspOptions o)
    {
        double dur = Math.Clamp(o.Duration, 0.05, 60.0);
        int sr = Math.Clamp(o.SampleRate, 22050, 96000);
        string key = $"{o.Code}\n|{dur.ToString("0.###", CultureInfo.InvariantCulture)}|{sr}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hash[..16]).ToLowerInvariant();
    }

    public static void WriteWav16Stereo(string path, float[] left, float[] right, int sampleRate)
    {
        int n = Math.Min(left.Length, right.Length);
        int dataBytes = n * 4;
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var bw = new BinaryWriter(fs, Encoding.ASCII);

        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataBytes);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)2); // stereo
        bw.Write(sampleRate);
        bw.Write(sampleRate * 4);
        bw.Write((short)4);
        bw.Write((short)16);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataBytes);

        for (int i = 0; i < n; i++)
        {
            float lv = float.IsFinite(left[i]) ? Math.Clamp(left[i], -1f, 1f) : 0f;
            float rv = float.IsFinite(right[i]) ? Math.Clamp(right[i], -1f, 1f) : 0f;
            bw.Write((short)Math.Round(lv * 32767f));
            bw.Write((short)Math.Round(rv * 32767f));
        }
    }

    public static async Task<AudioDspResult> RenderWavAsync(AudioDspOptions options, CancellationToken ct)
    {
        double dur = Math.Clamp(options.Duration, 0.05, 60.0);
        int sr = Math.Clamp(options.SampleRate, 22050, 96000);
        int count = Math.Max(1, (int)Math.Round(dur * sr));

        Directory.CreateDirectory(OutputFolder);
        string hash = ComputeHash(options with { Duration = dur, SampleRate = sr });
        string outPath = Path.Combine(OutputFolder, $"dsp_{hash}.wav");
        if (File.Exists(outPath) && new FileInfo(outPath).Length > 44)
            return new AudioDspResult(outPath, sr, count, dur, CacheHit: true);

        string? node = FindNode();
        if (node == null)
            throw new InvalidOperationException("Node.js was not found (set SPARKY_NODE or install node on PATH).");

        string tmpDir = Path.Combine(Path.GetTempPath(), "sparkyedit-dsp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        string scriptPath = Path.Combine(tmpDir, "synth.mjs");
        string pcmPath = Path.Combine(tmpDir, "out.f32");

        string harness =
            "import fs from 'node:fs';\n" +
            $"const sr = {sr}, duration = {dur.ToString("0.######", CultureInfo.InvariantCulture)}, N = {count};\n" +
            "const L = new Float32Array(N), R = new Float32Array(N);\n" +
            options.Code + "\n" +
            "if (typeof render === 'function') { await render(L, R, sr, duration); }\n" +
            "else if (typeof sample === 'function') {\n" +
            "  for (let i = 0; i < N; i++) {\n" +
            "    const v = sample(i / sr, sr, i);\n" +
            "    if (Array.isArray(v)) { L[i] = v[0] ?? 0; R[i] = v[1] ?? L[i]; }\n" +
            "    else { L[i] = R[i] = Number(v) || 0; }\n" +
            "  }\n" +
            "} else { throw new Error('Define render(L, R, sr, duration) or sample(t, sr, i).'); }\n" +
            "const out = new Float32Array(N * 2);\n" +
            "for (let i = 0; i < N; i++) { out[i * 2] = L[i]; out[i * 2 + 1] = R[i]; }\n" +
            $"fs.writeFileSync({Newtonsoft.Json.JsonConvert.ToString(pcmPath)}, Buffer.from(out.buffer));\n";

        try
        {
            await File.WriteAllTextAsync(scriptPath, harness, Encoding.UTF8, ct);
            var psi = new ProcessStartInfo(node)
            {
                WorkingDirectory = tmpDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add(scriptPath);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));

            using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start Node.js.");
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync(timeout.Token);
            await proc.WaitForExitAsync(timeout.Token);
            string stderr = await stderrTask;
            if (proc.ExitCode != 0)
                throw new InvalidOperationException("DSP script failed: " + stderr.Trim());

            byte[] raw = await File.ReadAllBytesAsync(pcmPath, ct);
            var left = new float[count];
            var right = new float[count];
            for (int i = 0; i < count && (i * 8 + 7) < raw.Length; i++)
            {
                left[i] = BitConverter.ToSingle(raw, i * 8);
                right[i] = BitConverter.ToSingle(raw, i * 8 + 4);
            }
            string tmpWav = outPath + ".tmp.wav";
            WriteWav16Stereo(tmpWav, left, right, sr);
            if (File.Exists(outPath)) File.Delete(outPath);
            File.Move(tmpWav, outPath);
            return new AudioDspResult(outPath, sr, count, dur, CacheHit: false);
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    private static string? FindNode()
    {
        string? env = Environment.GetEnvironmentVariable("SPARKY_NODE");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
            return env;
        foreach (string c in new[] { "/usr/bin/node", "/usr/local/bin/node", "node" })
        {
            if (c == "node" || File.Exists(c))
                return c;
        }
        return null;
    }
}
