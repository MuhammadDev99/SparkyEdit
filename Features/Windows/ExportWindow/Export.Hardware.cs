namespace SparkyEdit.Features;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

/// <summary>The GPU vendors found on this machine (a machine can have several: a laptop's iGPU + dGPU, two cards...).</summary>
[Flags]
internal enum GpuVendors
{
    None = 0,
    Nvidia = 1,
    Amd = 2,
    Intel = 4,
}

/// <summary>
/// A hardware encoder that was proven to work on this machine: which ffmpeg runs it, which encoder, and (VAAPI only) which DRM render node.
/// The export must run exactly this ffmpeg: the bundled one and a system one can differ in what the installed driver accepts.
/// </summary>
internal sealed record HardwareChoice(string FfmpegPath, string Encoder, string? VaapiDevice);

/// <summary>
/// Finds the hardware video encoder to export with (NVIDIA NVENC, AMD AMF / VAAPI, Intel Quick Sync / VAAPI), on Windows and Linux.
///
/// Listing the encoders an ffmpeg has says nothing about this machine (driver too old, GPU not usable, no permission on the render node), so each
/// candidate encodes a few real frames with the very command line an export uses. Candidates are tried vendor-first (the GPUs that are
/// actually in the PC), with the bundled ffmpeg first and then an ffmpeg from PATH, because an ffmpeg build can need a newer driver than the
/// user has (NVENC API 13.1 needs driver 610+) while another build works. Every failure is explained in plain words and logged.
/// </summary>
internal static class HardwareEncoders
{
    private static readonly ConcurrentDictionary<ExportCodec, HardwareChoice> Resolved = new();
    private static readonly ConcurrentDictionary<ExportCodec, string> Reports = new();
    private static readonly ConcurrentDictionary<ExportCodec, string> ShortReasons = new();
    private static readonly SemaphoreSlim ProbeLock = new(1, 1);
    private static readonly ConcurrentDictionary<string, HashSet<string>> EncoderLists = new();

    /// <summary>The hardware encoder already proven for <paramref name="codec"/>, or null (not probed yet, or none works).</summary>
    public static HardwareChoice? Proven(ExportCodec codec) => Resolved.TryGetValue(codec, out HardwareChoice? c) ? c : null;

    /// <summary>One line for the window: why no GPU encoder was usable (empty when one works or nothing was probed yet).</summary>
    public static string ShortReason(ExportCodec codec) => ShortReasons.TryGetValue(codec, out string? r) ? r : string.Empty;

    /// <summary>The full probe report (every ffmpeg x encoder tried and what it said), for the tooltip and the log.</summary>
    public static string Report(ExportCodec codec) => Reports.TryGetValue(codec, out string? r) ? r : string.Empty;

    /// <summary>Forget what was probed (the user installed a driver, plugged a card in...): the next call probes again.</summary>
    public static void Reset()
    {
        Resolved.Clear();
        Reports.Clear();
        ShortReasons.Clear();
        EncoderLists.Clear();
    }

    /// <summary>
    /// The largest picture each hardware encoder takes. NVENC / AMF / VAAPI H.264 stop at 4096 on a side, HEVC at 8192; past that the encoder
    /// refuses to open, so such an export goes to the CPU encoder instead of failing.
    /// </summary>
    public static bool SupportsSize(ExportCodec codec, int width, int height)
    {
        int max = codec == ExportCodec.H264 ? 4096 : 8192;
        return width <= max && height <= max;
    }

    // ------------------------------------------------------------------ candidates

    /// <summary>The ffmpeg encoder names to try, best first. The vendors in the PC go first; the rest follow (a hybrid laptop, or detection that found nothing).</summary>
    public static IReadOnlyList<string> Candidates(ExportCodec codec, bool isWindows, GpuVendors vendors)
    {
        string p = codec == ExportCodec.H265 ? "hevc" : "h264";
        string nv = p + "_nvenc", amf = p + "_amf", qsv = p + "_qsv", vaapi = p + "_vaapi";

        // Windows has AMF for AMD; Linux has VAAPI (Mesa) for AMD and Intel, and AMF only with AMD's own driver
        List<string> nvidia = [nv];
        List<string> amd = isWindows ? [amf] : [vaapi, amf];
        List<string> intel = isWindows ? [qsv] : [vaapi, qsv];

        List<string> ordered = [];
        void Add(IEnumerable<string> names)
        {
            foreach (string n in names)
            {
                if (!ordered.Contains(n))
                    ordered.Add(n);
            }
        }

        // the discrete-GPU vendors first: NVIDIA, then AMD, then Intel (an iGPU next to a dGPU is the slower one)
        if (vendors.HasFlag(GpuVendors.Nvidia))
            Add(nvidia);
        if (vendors.HasFlag(GpuVendors.Amd))
            Add(amd);
        if (vendors.HasFlag(GpuVendors.Intel))
            Add(intel);
        Add(nvidia);
        Add(amd);
        Add(intel);
        return ordered;
    }

    /// <summary>The ffmpeg executables to try, in order: the bundled one, then one from PATH.</summary>
    private static List<string> FfmpegCandidates()
    {
        List<string> list = [];
        if (FfmpegTools.Find("ffmpeg") is { } bundled)
            list.Add(bundled);
        if (FfmpegTools.FindOnPath("ffmpeg") is { } system && !list.Contains(system))
            list.Add(system);
        return list;
    }

    /// <summary>Which GPU vendors this PC has. Never throws: an unreadable source just means "unknown" and every vendor is tried.</summary>
    public static GpuVendors DetectVendors()
    {
        GpuVendors found = GpuVendors.None;
        try
        {
            if (OperatingSystem.IsWindows())
                found = DetectWindows();
            else if (OperatingSystem.IsLinux())
                found = DetectLinux();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException)
        {
            // unknown: fall through
        }
        return found;
    }

    private static GpuVendors DetectWindows()
    {
        GpuVendors found = GpuVendors.None;
        if (!OperatingSystem.IsWindows())
            return found;

        // the display adapter class: every installed graphics driver has a DriverDesc ("NVIDIA GeForce RTX 3090", "AMD Radeon RX 7900 XT", "Intel(R) UHD Graphics")
        using Microsoft.Win32.RegistryKey? cls = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
        if (cls == null)
            return found;
        foreach (string name in cls.GetSubKeyNames())
        {
            using Microsoft.Win32.RegistryKey? sub = cls.OpenSubKey(name);
            string desc = (sub?.GetValue("DriverDesc") as string ?? string.Empty) + " " + (sub?.GetValue("ProviderName") as string ?? string.Empty);
            found |= VendorFromText(desc);
        }
        return found;
    }

    private static GpuVendors DetectLinux()
    {
        GpuVendors found = GpuVendors.None;
        const string drm = "/sys/class/drm";
        if (!Directory.Exists(drm))
            return found;
        foreach (string card in Directory.GetDirectories(drm, "card*"))
        {
            if (card.Contains('-', StringComparison.Ordinal))
                continue; // card0-HDMI-A-1 is a connector, not a GPU
            found |= VendorFromId(ReadFirstLine(Path.Combine(card, "device", "vendor")));
        }
        return found;
    }

    /// <summary>PCI vendor id ("0x10de") to a vendor.</summary>
    public static GpuVendors VendorFromId(string? id) => (id ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "0x10de" => GpuVendors.Nvidia,
        "0x1002" or "0x1022" => GpuVendors.Amd,
        "0x8086" => GpuVendors.Intel,
        _ => GpuVendors.None,
    };

    /// <summary>An adapter / driver name to a vendor.</summary>
    public static GpuVendors VendorFromText(string text)
    {
        GpuVendors v = GpuVendors.None;
        if (text.Contains("nvidia", StringComparison.OrdinalIgnoreCase) || text.Contains("geforce", StringComparison.OrdinalIgnoreCase))
            v |= GpuVendors.Nvidia;
        if (text.Contains("amd", StringComparison.OrdinalIgnoreCase) || text.Contains("radeon", StringComparison.OrdinalIgnoreCase) || text.Contains("advanced micro", StringComparison.OrdinalIgnoreCase))
            v |= GpuVendors.Amd;
        if (text.Contains("intel", StringComparison.OrdinalIgnoreCase))
            v |= GpuVendors.Intel;
        return v;
    }

    private static string? ReadFirstLine(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadLines(path).FirstOrDefault() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The DRM render nodes VAAPI can use on Linux: readable by this user, and not an NVIDIA card (NVIDIA has no VAAPI encoder, and its node
    /// is often renderD128, which is why a fixed /dev/dri/renderD128 failed on PCs with an NVIDIA card plus an AMD / Intel GPU).
    /// AMD and Intel nodes come first.
    /// </summary>
    public static List<string> VaapiDevices()
    {
        List<string> usable = [];
        if (!OperatingSystem.IsLinux() || !Directory.Exists("/dev/dri"))
            return usable;

        List<(string Path, GpuVendors Vendor)> nodes = [];
        foreach (string node in Directory.GetFiles("/dev/dri", "renderD*").OrderBy(n => n, StringComparer.Ordinal))
        {
            GpuVendors vendor = VendorFromId(ReadFirstLine($"/sys/class/drm/{Path.GetFileName(node)}/device/vendor"));
            if (vendor == GpuVendors.Nvidia)
                continue;
            if (!CanOpen(node))
                continue;
            nodes.Add((node, vendor));
        }
        usable.AddRange(nodes.Where(n => n.Vendor == GpuVendors.Amd).Select(n => n.Path));
        usable.AddRange(nodes.Where(n => n.Vendor != GpuVendors.Amd).Select(n => n.Path));
        return usable;
    }

    private static bool CanOpen(string path)
    {
        try
        {
            using FileStream fs = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ probing

    /// <summary>
    /// True when a hardware encoder works for <paramref name="codec"/> on this machine. A success is remembered for the session; a failure is
    /// tried again next time (a driver can be installed while SparkyEdit runs, <see cref="Reset"/> forces it).
    /// </summary>
    public static async Task<bool> ResolveAsync(ExportCodec codec, CancellationToken ct)
    {
        if (!ExportFormats.HasHardware(codec))
            return false;
        if (Resolved.ContainsKey(codec))
            return true;

        await ProbeLock.WaitAsync(ct); // one probe at a time: they open real encoder sessions
        try
        {
            if (Resolved.ContainsKey(codec))
                return true;

            StringBuilder report = new();
            List<string> ffmpegs = FfmpegCandidates();
            if (ffmpegs.Count == 0)
            {
                Remember(codec, null, "ffmpeg was not found (it has to be next to SparkyEdit or on PATH).", "ffmpeg was not found");
                return false;
            }

            GpuVendors vendors = DetectVendors();
            report.AppendLine(CultureInfo.InvariantCulture, $"GPUs: {(vendors == GpuVendors.None ? "unknown" : vendors.ToString())}");
            string? firstReason = null;

            foreach (string ffmpeg in ffmpegs)
            {
                HashSet<string> have = await EncoderListAsync(ffmpeg, ct);
                string label = FfmpegTools.IsBundled(ffmpeg) ? "bundled ffmpeg" : "system ffmpeg";

                foreach (string encoder in Candidates(codec, OperatingSystem.IsWindows(), vendors))
                {
                    if (have.Count > 0 && !have.Contains(encoder))
                    {
                        report.AppendLine(CultureInfo.InvariantCulture, $"{label}: {encoder}: not in this ffmpeg build");
                        continue;
                    }

                    // VAAPI needs a render node: try each usable one
                    List<string?> devices = encoder.EndsWith("_vaapi", StringComparison.Ordinal) ? VaapiDevices().Cast<string?>().ToList() : [null];
                    if (devices.Count == 0)
                    {
                        report.AppendLine(CultureInfo.InvariantCulture, $"{label}: {encoder}: no usable /dev/dri render node (add yourself to the 'render' group)");
                        firstReason ??= "no usable GPU render node (is the user in the 'render' group?)";
                        continue;
                    }

                    foreach (string? device in devices)
                    {
                        (bool ok, string said) = await ProbeAsync(ffmpeg, codec, encoder, device, ct);
                        string why = ok ? "works" : Explain(encoder, said);
                        report.AppendLine(CultureInfo.InvariantCulture, $"{label}: {encoder}{(device != null ? " on " + device : string.Empty)}: {why}");
                        if (ok)
                        {
                            Remember(codec, new HardwareChoice(ffmpeg, encoder, device), report.ToString(), string.Empty);
                            return true;
                        }
                        firstReason ??= why;
                    }
                }
            }

            Remember(codec, null, report.ToString(), firstReason ?? "no GPU encoder is available");
            return false;
        }
        finally
        {
            ProbeLock.Release();
        }
    }

    private static void Remember(ExportCodec codec, HardwareChoice? choice, string report, string shortReason)
    {
        if (choice != null)
        {
            Resolved[codec] = choice;
            ShortReasons.TryRemove(codec, out _);
        }
        else
        {
            ShortReasons[codec] = shortReason;
        }
        Reports[codec] = report.TrimEnd();
        try
        {
            SparkyLogger.Log($"{ExportFormats.Label(codec)}: " + (choice != null ? $"using {choice.Encoder} ({choice.FfmpegPath})" : "no GPU encoder usable") + Environment.NewLine + report.TrimEnd(), "Export", "GPU encoder");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            // logging is best effort
        }
    }

    /// <summary>The encoder names this ffmpeg was built with ("ffmpeg -encoders"). Empty when the list could not be read: then every candidate is probed.</summary>
    private static async Task<HashSet<string>> EncoderListAsync(string ffmpeg, CancellationToken ct)
    {
        if (EncoderLists.TryGetValue(ffmpeg, out HashSet<string>? cached))
            return cached;

        HashSet<string> names = new(StringComparer.Ordinal);
        (int exit, string stdout, _) = await RunAsync(ffmpeg, ["-hide_banner", "-nostdin", "-encoders"], null, 15, ct);
        if (exit == 0)
        {
            foreach (string line in stdout.Split('\n'))
            {
                string[] parts = line.Trim().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && parts[0].StartsWith('V') && parts[0].Length == 6)
                    names.Add(parts[1]);
            }
        }
        EncoderLists[ffmpeg] = names;
        return names;
    }

    /// <summary>
    /// Encodes a few black frames with the exact arguments an export uses (<see cref="ExportFormats.Arguments"/>), fed through stdin like the real
    /// thing, into a temp file. Success means the encoder opened, took frames and finished.
    /// </summary>
    private static async Task<(bool Ok, string Said)> ProbeAsync(string ffmpeg, ExportCodec codec, string encoder, string? device, CancellationToken ct)
    {
        const int w = 640, h = 360;
        string temp = Path.Combine(Path.GetTempPath(), "SparkyEdit-gpuprobe-" + Guid.NewGuid().ToString("N") + ".mp4");
        ExportSettings probe = new() { OutputPath = temp, StartFrame = 0, EndFrame = 4, Codec = codec, Quality = ExportQuality.Medium, IncludeAudio = false };
        List<string> args = ExportFormats.Arguments(probe, w, h, 30, null, temp, hardware: true, hardwareEncoderOverride: encoder, vaapiDevice: device);
        try
        {
            (int exit, _, string stderr) = await RunAsync(ffmpeg, args, new byte[w * h * 4], 25, ct, frames: 4);
            bool ok = exit == 0 && File.Exists(temp) && new FileInfo(temp).Length > 0;
            return (ok, stderr);
        }
        finally
        {
            try
            {
                File.Delete(temp);
            }
            catch (IOException)
            {
                // a temp file
            }
        }
    }

    /// <summary>Runs ffmpeg with an optional frame fed to stdin <paramref name="frames"/> times. Returns the exit code (-1: could not start / timed out) and both outputs.</summary>
    private static async Task<(int Exit, string Stdout, string Stderr)> RunAsync(string ffmpeg, IEnumerable<string> args, byte[]? frame, int timeoutSec, CancellationToken ct, int frames = 0)
    {
        ProcessStartInfo info = FfmpegTools.CreateStartInfo("ffmpeg", args, exe: ffmpeg);
        info.RedirectStandardInput = frame != null;
        using Process process = new() { StartInfo = info };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return (-1, string.Empty, "could not start ffmpeg: " + ex.Message);
        }

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
        using CancellationTokenRegistration kill = timeout.Token.Register(() => FfmpegTools.Kill(process));

        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        try
        {
            if (frame != null)
            {
                try
                {
                    for (int i = 0; i < frames; i++)
                        await process.StandardInput.BaseStream.WriteAsync(frame, timeout.Token);
                    process.StandardInput.Close();
                }
                catch (IOException)
                {
                    // ffmpeg died while opening the encoder: its stderr says why
                }
            }
            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(stdout, stderr);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // the timeout killed it
        }
        finally
        {
            FfmpegTools.Kill(process);
        }

        ct.ThrowIfCancellationRequested();
        if (timeout.IsCancellationRequested)
            return (-1, string.Empty, $"timed out after {timeoutSec}s");
        return (process.ExitCode, await stdout, await stderr);
    }

    // ------------------------------------------------------------------ explaining failures

    private static readonly Regex ApiVersion = new(@"Required:\s*([\d.]+)\s*Found:\s*([\d.]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>ffmpeg's stderr to a sentence a person can act on. The raw text stays in the log.</summary>
    public static string Explain(string encoder, string stderr)
    {
        string s = stderr ?? string.Empty;
        string flat = s.ToLowerInvariant();

        if (flat.Contains("required nvenc api version", StringComparison.Ordinal) || flat.Contains("minimum required nvidia driver", StringComparison.Ordinal))
        {
            Match m = ApiVersion.Match(s);
            return m.Success
                ? $"this ffmpeg needs a newer NVIDIA driver (NVENC API {m.Groups[1].Value}, the installed driver has {m.Groups[2].Value})"
                : "this ffmpeg needs a newer NVIDIA driver";
        }
        if (flat.Contains("unsupported device", StringComparison.Ordinal) || flat.Contains("no capable devices", StringComparison.Ordinal))
            return "the NVIDIA driver refused to open an encoder session on this GPU (\"unsupported device\"): a driver / system problem outside SparkyEdit";
        if (flat.Contains("cannot load libcuda", StringComparison.Ordinal) || flat.Contains("cannot load nvcuda", StringComparison.Ordinal)
            || flat.Contains("libnvidia-encode", StringComparison.Ordinal) || flat.Contains("nvEncodeAPI", StringComparison.OrdinalIgnoreCase))
            return "the NVIDIA driver's encoder library could not be loaded (driver missing or too old)";
        if (flat.Contains("openencodesessionex failed", StringComparison.Ordinal))
            return "the NVIDIA driver could not open an encoder session (" + Tail(s, 90) + ")";
        if (flat.Contains("no va display", StringComparison.Ordinal) || flat.Contains("failed to initialise vaapi", StringComparison.Ordinal) || flat.Contains("failed to initialize vaapi", StringComparison.Ordinal))
            return "VAAPI could not open the GPU (missing Mesa VA driver, or no permission on /dev/dri)";
        if (flat.Contains("no usable encoding profile", StringComparison.Ordinal))
            return "this GPU cannot encode this codec through VAAPI";
        if (flat.Contains("permission denied", StringComparison.Ordinal))
            return "no permission to use the GPU device";
        if (flat.Contains("unknown encoder", StringComparison.Ordinal) || flat.Contains("encoder not found", StringComparison.Ordinal))
            return "this ffmpeg build does not contain " + encoder;
        if (flat.Contains("amf", StringComparison.Ordinal) && (flat.Contains("failed", StringComparison.Ordinal) || flat.Contains("not found", StringComparison.Ordinal) || flat.Contains("error", StringComparison.Ordinal)))
            return "the AMD AMF runtime is missing or this GPU / driver cannot encode with it (" + Tail(s, 90) + ")";
        if (flat.Contains("mfx", StringComparison.Ordinal) || flat.Contains("qsv", StringComparison.Ordinal) || flat.Contains("vpl", StringComparison.Ordinal))
            return "Intel Quick Sync is not available (" + Tail(s, 90) + ")";
        if (flat.StartsWith("could not start ffmpeg", StringComparison.Ordinal) || flat.StartsWith("timed out", StringComparison.Ordinal))
            return s;
        return string.IsNullOrWhiteSpace(s) ? "the encoder failed without a message" : Tail(s, 140);
    }

    private static string Tail(string text, int max)
    {
        string flat = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return flat.Length <= max ? flat : flat[^max..];
    }
}
