namespace SparkyEdit.Features;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

/// <summary>One graphics card the person can pick. <see cref="Id"/> is what the settings file stores.</summary>
/// <param name="Id">Render GPUs: the adapter name, "name#2" for the second card with the same name. AI GPUs: the NVIDIA UUID ("GPU-...").</param>
/// <param name="Name">Name shown to the person.</param>
/// <param name="VramBytes">Dedicated video memory (0 = unknown).</param>
/// <param name="Index">Render GPUs: position among the hardware adapters (what the video decoder takes as gpuIndex). AI GPUs: the nvidia-smi index.</param>
/// <param name="PciSlot">PCI address when known ("0000:01:00.0"), used to match the same card between the Linux DRM list and nvidia-smi.</param>
public sealed record GpuInfo(string Id, string Name, long VramBytes, int Index, string? PciSlot = null)
{
    /// <summary>"NVIDIA GeForce RTX 4090 (24 GB)".</summary>
    public string Label => VramBytes > 0
        ? string.Create(CultureInfo.InvariantCulture, $"{Name} ({VramBytes / 1073741824.0:0.#} GB)")
        : Name;
}

/// <summary>
/// Lists the graphics cards and turns the saved choice (<see cref="AppSettings.RenderGpu"/>, <see cref="AppSettings.AiGpu"/>) into what the rest of the app needs.
/// <list type="bullet">
/// <item>Render GPU: found through DXGI, in the same order the video decoder counts them (software adapters skipped). The decoder picks the card and the
/// Direct3D 12 renderer follows the decoder's adapter, so one choice covers decoding and drawing. Applied once at startup (<see cref="ApplyRenderGpu"/>).</item>
/// <item>Linux: the render GPUs come from /sys/class/drm (PCI vendor/device ids, names from nvidia-smi or lspci). The choice reaches the native layers through
/// environment variables set at startup (<see cref="ApplyLinuxRenderGpu"/>): the decoder opens NVDEC on that CUDA device (or VAAPI on that card's render node).
/// Identical cards work because the card is found by PCI address. On Linux the choice covers decoding only; the viewer is drawn by the display's card.</item>
/// <item>AI GPU: found through nvidia-smi (the AI workers use CUDA, so only NVIDIA cards count). Applied to every Python worker at launch
/// (<see cref="ApplyAiGpu"/>) through <c>CUDA_VISIBLE_DEVICES</c>, so the worker sees that card as its device 0.</item>
/// </list>
/// An empty setting means "automatic": nothing is forced and the app behaves as before.
/// </summary>
public static class GpuCatalog
{
    private static readonly object Gate = new();
    private static IReadOnlyList<GpuInfo>? _aiCache;

    /// <summary>The render GPU choice that was in force when the app started (a change made later needs a restart).</summary>
    public static string StartupRenderGpu { get; private set; } = string.Empty;

    // ------------------------------------------------------------------ render GPUs (DXGI)

    private const uint DxgiAdapterFlagSoftware = 2;
    private const int DescSize = 312;           // sizeof(DXGI_ADAPTER_DESC1) on x64
    private const int DescVramOffset = 272;     // DedicatedVideoMemory
    private const int DescFlagsOffset = 304;    // Flags

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Fn(IntPtr self, uint index, out IntPtr adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Fn(IntPtr self, IntPtr desc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseFn(IntPtr self);

    private static T Method<T>(IntPtr com, int slot) where T : Delegate
    {
        IntPtr vtable = Marshal.ReadIntPtr(com);
        return Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(vtable, slot * IntPtr.Size));
    }

    /// <summary>The hardware GPUs Windows reports, in decoder order. Empty when DXGI is not available.</summary>
    public static IReadOnlyList<GpuInfo> ListRenderGpus()
    {
        var result = new List<GpuInfo>();
        if (OperatingSystem.IsLinux())
            return ListLinuxGpus();
        if (!OperatingSystem.IsWindows())
            return result;

        IntPtr factory = IntPtr.Zero;
        IntPtr desc = IntPtr.Zero;
        try
        {
            Guid iidFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
            if (CreateDXGIFactory1(ref iidFactory1, out factory) < 0 || factory == IntPtr.Zero)
                return result;

            var enumAdapters1 = Method<EnumAdapters1Fn>(factory, 12); // IDXGIFactory1::EnumAdapters1
            desc = Marshal.AllocHGlobal(DescSize);
            var names = new Dictionary<string, int>(StringComparer.Ordinal);
            int hardware = 0;

            for (uint i = 0; ; i++)
            {
                if (enumAdapters1(factory, i, out IntPtr adapter) < 0 || adapter == IntPtr.Zero)
                    break; // DXGI_ERROR_NOT_FOUND ends the list
                try
                {
                    for (int b = 0; b < DescSize; b += 8)
                        Marshal.WriteInt64(desc, b, 0);
                    if (Method<GetDesc1Fn>(adapter, 10)(adapter, desc) < 0) // IDXGIAdapter1::GetDesc1
                        continue;

                    if ((Marshal.ReadInt32(desc, DescFlagsOffset) & DxgiAdapterFlagSoftware) != 0)
                        continue; // the decoder skips these too, so the index stays in step

                    string name = (Marshal.PtrToStringUni(desc) ?? string.Empty).Trim();
                    if (name.Length == 0)
                        name = "GPU " + hardware;
                    long vram = Marshal.ReadInt64(desc, DescVramOffset);

                    names.TryGetValue(name, out int seen);
                    names[name] = ++seen;
                    string id = seen == 1 ? name : name + "#" + seen.ToString(CultureInfo.InvariantCulture);
                    string shown = seen == 1 ? name : name + " (" + seen.ToString(CultureInfo.InvariantCulture) + ")";
                    result.Add(new GpuInfo(id, shown, vram, hardware));
                    hardware++;
                }
                finally
                {
                    Method<ReleaseFn>(adapter, 2)(adapter);
                }
            }
        }
        catch (Exception ex)
        {
            SparkyLogger.Log("Could not list the GPUs: " + ex.Message, "Gpu");
        }
        finally
        {
            if (desc != IntPtr.Zero)
                Marshal.FreeHGlobal(desc);
            if (factory != IntPtr.Zero)
                Method<ReleaseFn>(factory, 2)(factory);
        }
        return result;
    }

    /// <summary>The decoder gpuIndex for a saved render choice, or -1 for "automatic" / a card that is no longer there.</summary>
    public static int ResolveRenderIndex(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return -1;
        GpuInfo? gpu = ListRenderGpus().FirstOrDefault(g => string.Equals(g.Id, id, StringComparison.Ordinal));
        return gpu?.Index ?? -1;
    }

    /// <summary>
    /// Call once at startup, after the settings are loaded and before the video decoder is first used. Tells the decoder (and so the renderer)
    /// which card to run on. A missing card falls back to automatic.
    /// </summary>
    public static void ApplyRenderGpu()
    {
        try
        {
            string id = SettingsStore.Instance.Current.RenderGpu ?? string.Empty;
            StartupRenderGpu = id;
            if (OperatingSystem.IsLinux())
            {
                ApplyLinuxRenderGpu(id);
                return;
            }
            int index = ResolveRenderIndex(id);
            if (index < 0)
            {
                if (!string.IsNullOrWhiteSpace(id))
                    SparkyLogger.Log($"The chosen GPU '{id}' was not found; using the automatic choice.", "Gpu");
                return;
            }

            SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.VideoDecoderService.ConfigureGpu(index);
            SparkyLogger.Log($"Rendering and decoding on GPU {index}: {id}.", "Gpu");
        }
        catch (Exception ex)
        {
            SparkyLogger.Log("Could not apply the GPU choice: " + ex.Message, "Gpu");
        }
    }


    // ------------------------------------------------------------------ render GPUs (Linux: DRM sysfs + Mesa device select)

    [DllImport("libc", EntryPoint = "setenv")]
    private static extern int LibcSetEnv(string name, string value, int overwrite);

    private const string DrmRoot = "/sys/class/drm";

    private static bool TryReadHex(string path, out int value)
    {
        value = 0;
        try
        {
            string text = File.ReadAllText(path).Trim();
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                text = text[2..];
            return int.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The display-class PCI GPUs the kernel knows, as (vendor, device, PCI slot, sysfs device folder), in card order.</summary>
    private static List<(int Vendor, int Device, string Slot, string Dir)> ReadDrmCards()
    {
        var cards = new List<(int Num, int Vendor, int Device, string Slot, string Dir)>();
        if (!Directory.Exists(DrmRoot))
            return [];

        foreach (string dir in Directory.GetDirectories(DrmRoot))
        {
            string leaf = Path.GetFileName(dir);
            if (!leaf.StartsWith("card", StringComparison.Ordinal) ||
                !int.TryParse(leaf.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out int num))
                continue; // skips the connectors ("card0-DP-1") and render nodes

            string dev = Path.Combine(dir, "device");
            if (!TryReadHex(Path.Combine(dev, "vendor"), out int vendor) || !TryReadHex(Path.Combine(dev, "device"), out int device))
                continue; // virtual devices without a PCI id
            if (TryReadHex(Path.Combine(dev, "class"), out int cls) && (cls >> 16) != 0x03)
                continue; // not a display controller

            string slot;
            try { slot = Directory.ResolveLinkTarget(dev, returnFinalTarget: true)?.Name ?? Path.GetFileName(dev); }
            catch { slot = Path.GetFileName(dev); }
            cards.Add((num, vendor, device, slot, dev));
        }

        cards.Sort((a, b) => a.Num.CompareTo(b.Num));
        return cards.ConvertAll(c => (c.Vendor, c.Device, c.Slot, c.Dir));
    }

    /// <summary>"0000:01:00.0" and "00000000:01:00.0" (nvidia-smi) are the same card: compare them in one shape.</summary>
    private static string NormalizePci(string? slot)
    {
        if (string.IsNullOrWhiteSpace(slot))
            return string.Empty;
        slot = slot.Trim().ToLowerInvariant();
        int colon = slot.IndexOf(':');
        if (colon > 0 && slot.IndexOf(':', colon + 1) > colon &&
            int.TryParse(slot.AsSpan(0, colon), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int domain))
            return domain.ToString("x", CultureInfo.InvariantCulture) + slot[colon..];
        return "0:" + slot; // no domain given: domain 0
    }

    private static string? RunTool(string file, string args, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = file,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using Process? proc = Process.Start(psi);
            if (proc == null)
                return null;
            Task<string> read = proc.StandardOutput.ReadToEndAsync();
            _ = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            return proc.ExitCode == 0 ? read.GetAwaiter().GetResult() : null;
        }
        catch
        {
            return null; // tool not installed
        }
    }

    private static string VendorName(int vendor) => vendor switch
    {
        0x10de => "NVIDIA",
        0x1002 => "AMD",
        0x8086 => "Intel",
        _ => "GPU " + vendor.ToString("x4", CultureInfo.InvariantCulture),
    };

    /// <summary>A readable name from lspci ("NVIDIA GeForce RTX 4090"), or null when lspci is missing.</summary>
    private static string? LspciName(string slot, int vendor)
    {
        string? text = RunTool("lspci", "-s " + slot + " -mm", 2000);
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var quoted = new List<string>();
        int i = 0;
        while ((i = text.IndexOf('"', i)) >= 0)
        {
            int j = text.IndexOf('"', i + 1);
            if (j < 0)
                break;
            quoted.Add(text.Substring(i + 1, j - i - 1));
            i = j + 1;
        }
        if (quoted.Count < 3)
            return null;

        string model = quoted[2].Trim();
        int open = model.LastIndexOf('[');
        int close = model.LastIndexOf(']');
        if (open >= 0 && close > open)
            model = model.Substring(open + 1, close - open - 1).Trim(); // "AD102 [GeForce RTX 4090]" -> "GeForce RTX 4090"

        string vendorName = VendorName(vendor);
        if (vendorName.StartsWith("GPU ", StringComparison.Ordinal))
            vendorName = quoted[1].Replace(", Inc.", "").Replace(" Corporation", "").Replace(" Corp.", "").Trim();
        return model.StartsWith(vendorName, StringComparison.OrdinalIgnoreCase) ? model : vendorName + " " + model;
    }

    private static long AmdVram(string deviceDir)
    {
        try
        {
            return long.TryParse(File.ReadAllText(Path.Combine(deviceDir, "mem_info_vram_total")).Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out long bytes) ? bytes : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>The GPUs on a Linux machine. Id = "vvvv:dddd@slot" (PCI vendor, device, address). Blocks briefly (nvidia-smi, lspci): call it off the UI thread.</summary>
    private static IReadOnlyList<GpuInfo> ListLinuxGpus()
    {
        var result = new List<GpuInfo>();
        try
        {
            var cards = ReadDrmCards();
            if (cards.Count == 0)
                return result;

            IReadOnlyList<GpuInfo> nvidia = cards.Exists(c => c.Vendor == 0x10de) ? ListAiGpus() : [];
            var names = new Dictionary<string, int>(StringComparer.Ordinal);
            int hardware = 0;

            foreach (var (vendor, device, slot, dir) in cards)
            {
                string? name = null;
                long vram = 0;

                if (vendor == 0x10de)
                {
                    string want = NormalizePci(slot);
                    GpuInfo? match = nvidia.FirstOrDefault(g => NormalizePci(g.PciSlot) == want);
                    if (match != null)
                    {
                        name = "NVIDIA " + (match.Name.StartsWith("NVIDIA ", StringComparison.OrdinalIgnoreCase) ? match.Name[7..] : match.Name);
                        vram = match.VramBytes;
                    }
                }
                else if (vendor == 0x1002)
                {
                    vram = AmdVram(dir);
                }

                name ??= LspciName(slot, vendor) ?? $"{VendorName(vendor)} GPU ({vendor:x4}:{device:x4})";

                names.TryGetValue(name, out int seen);
                names[name] = ++seen;
                string shown = seen == 1 ? name : name + " (" + seen.ToString(CultureInfo.InvariantCulture) + ")";
                string id = $"{vendor:x4}:{device:x4}@{slot}";
                result.Add(new GpuInfo(id, shown, vram, hardware, slot));
                hardware++;
            }
        }
        catch (Exception ex)
        {
            SparkyLogger.Log("Could not list the GPUs: " + ex.Message, "Gpu");
        }
        return result;
    }

    private static void SetNativeEnv(string name, string value)
    {
        LibcSetEnv(name, value, 1); // .NET's Environment.SetEnvironmentVariable does not reach native code on Linux
        Environment.SetEnvironmentVariable(name, value);
    }

    private static void PrependEnvList(string name, string entry)
    {
        string? existing = Environment.GetEnvironmentVariable(name);
        var parts = string.IsNullOrEmpty(existing)
            ? new List<string>()
            : existing.Split(':', StringSplitOptions.RemoveEmptyEntries).ToList();
        parts.RemoveAll(p => string.Equals(p, entry, StringComparison.Ordinal));
        parts.Insert(0, entry);
        SetNativeEnv(name, string.Join(':', parts));
    }

    private static void AppendEnvList(string name, string entry)
    {
        string? existing = Environment.GetEnvironmentVariable(name);
        var parts = string.IsNullOrEmpty(existing)
            ? new List<string>()
            : existing.Split(':', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (!parts.Any(p => string.Equals(p, entry, StringComparison.Ordinal)))
            parts.Add(entry);
        SetNativeEnv(name, string.Join(':', parts));
    }

    private static int PickPrimaryDisplayCard(List<(int Vendor, int Device, string Slot, string Dir)> cards)
    {
        // Prefer the boot_vga primary display card, then the card with the most connected DRM outputs and an accessible render node.
        int bestIdx = 0;
        int bestScore = int.MinValue;
        for (int i = 0; i < cards.Count; i++)
        {
            string devDir = cards[i].Dir;
            int score = 0;
            try
            {
                string bootVgaPath = Path.Combine(devDir, "boot_vga");
                if (File.Exists(bootVgaPath) && File.ReadAllText(bootVgaPath).Trim() == "1")
                    score += 1000;
            }
            catch { }

            try
            {
                string drmDir = Path.Combine(devDir, "drm");
                if (Directory.Exists(drmDir))
                {
                    if (Directory.GetDirectories(drmDir, "renderD*").Length > 0)
                        score += 10;
                    foreach (string cardDir in Directory.GetDirectories(drmDir, "card*"))
                    {
                        foreach (string conn in Directory.GetDirectories(cardDir))
                        {
                            string statusFile = Path.Combine(conn, "status");
                            if (File.Exists(statusFile) && File.ReadAllText(statusFile).Trim() == "connected")
                                score += 100;
                        }
                    }
                }
            }
            catch { }

            if (score > bestScore)
            {
                bestScore = score;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    /// <summary>
    /// Linux startup: hands the chosen card to both the video decoder and the Vulkan renderer (Diligent + Veldrid).
    /// When "automatic" is selected on a multi-GPU machine, picks the primary display card (<c>boot_vga</c> / connected outputs)
    /// so Vulkan rendering never lands on a headless secondary card.
    /// <list type="bullet">
    /// <item>NVIDIA card: <c>SPARKYEDIT_CUDA_DEVICE</c> = its CUDA index (with <c>CUDA_DEVICE_ORDER=PCI_BUS_ID</c> the same number as nvidia-smi), so NVDEC runs on it.</item>
    /// <item>Other card: <c>SPARKYEDIT_VAAPI_DEVICE</c> = its render node (/dev/dri/renderD...), so VAAPI runs on it.</item>
    /// <item>Vulkan: <c>SPARKYEDIT_VK_PCI_SLOT</c> + <c>VK_LAYER_SPARKY_device_select</c> pins Vulkan physicalDevices[0] and Diligent's adapter to the chosen card.</item>
    /// </list>
    /// </summary>
    private static void ApplyLinuxRenderGpu(string id)
    {
        try
        {
            var cards = ReadDrmCards();
            if (cards.Count == 0)
                return;

            int pos;
            if (string.IsNullOrWhiteSpace(id))
            {
                if (cards.Count == 1)
                    return;
                pos = PickPrimaryDisplayCard(cards);
            }
            else
            {
                int at = id.IndexOf('@');
                string slot = at >= 0 ? id[(at + 1)..] : string.Empty;
                string[] pair = (at > 0 ? id[..at] : id).Split(':');

                pos = cards.FindIndex(c => slot.Length > 0 && string.Equals(c.Slot, slot, StringComparison.OrdinalIgnoreCase));
                if (pos < 0 && pair.Length == 2 &&
                    int.TryParse(pair[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int vendor) &&
                    int.TryParse(pair[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int device))
                    pos = cards.FindIndex(c => c.Vendor == vendor && c.Device == device); // the card moved to another slot: take the first of its kind
                if (pos < 0)
                {
                    SparkyLogger.Log($"The chosen GPU '{id}' was not found; using the primary display GPU.", "Gpu");
                    pos = cards.Count > 1 ? PickPrimaryDisplayCard(cards) : 0;
                }
            }

            var card = cards[pos];
            SetNativeEnv("SPARKYEDIT_VK_PCI_SLOT", card.Slot);

            string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (File.Exists(Path.Combine(baseDir, "VkLayer_Sparky_device_select.json")))
            {
                PrependEnvList("VK_ADD_LAYER_PATH", baseDir);
                AppendEnvList("VK_INSTANCE_LAYERS", "VK_LAYER_SPARKY_device_select");
            }

            if (card.Vendor == 0x10de)
            {
                string want = NormalizePci(card.Slot);
                GpuInfo? nv = ListAiGpus().FirstOrDefault(g => NormalizePci(g.PciSlot) == want);
                if (nv != null)
                {
                    SetNativeEnv("CUDA_DEVICE_ORDER", "PCI_BUS_ID");
                    SetNativeEnv("SPARKYEDIT_CUDA_DEVICE", nv.Index.ToString(CultureInfo.InvariantCulture));
                }
                else
                    SparkyLogger.Log($"nvidia-smi does not list the GPU at {card.Slot}; video decoding keeps its default card.", "Gpu");
            }
            else
            {
                string drm = Path.Combine(card.Dir, "drm");
                string? node = Directory.Exists(drm) ? Directory.GetDirectories(drm, "renderD*").FirstOrDefault() : null;
                if (node != null)
                    SetNativeEnv("SPARKYEDIT_VAAPI_DEVICE", "/dev/dri/" + Path.GetFileName(node));
                else
                    SparkyLogger.Log($"The GPU at {card.Slot} has no render node; video decoding keeps its default card.", "Gpu");
            }

            SparkyLogger.Log($"Rendering and decoding on GPU at PCI {card.Slot} ({(string.IsNullOrWhiteSpace(id) ? "auto" : id)}).", "Gpu");
        }
        catch (Exception ex)
        {
            SparkyLogger.Log("Could not apply the GPU choice: " + ex.Message, "Gpu");
        }
    }

    // ------------------------------------------------------------------ AI GPUs (nvidia-smi)

    /// <summary>The NVIDIA GPUs (the AI tools run on CUDA). Cached after the first call; <paramref name="refresh"/> asks again. Blocks up to three seconds: call it off the UI thread.</summary>
    public static IReadOnlyList<GpuInfo> ListAiGpus(bool refresh = false)
    {
        lock (Gate)
        {
            if (!refresh && _aiCache != null)
                return _aiCache;
        }

        IReadOnlyList<GpuInfo> found = QueryNvidia();
        lock (Gate)
            _aiCache = found;
        return found;
    }

    private static IReadOnlyList<GpuInfo> QueryNvidia()
    {
        var result = new List<GpuInfo>();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "nvidia-smi",
                Arguments = "--query-gpu=index,uuid,name,memory.total,pci.bus_id --format=csv,noheader,nounits",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            using Process? proc = Process.Start(psi);
            if (proc == null)
                return result;

            Task<string> read = proc.StandardOutput.ReadToEndAsync();
            _ = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(3000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return result;
            }
            if (proc.ExitCode != 0)
                return result;

            string output = read.GetAwaiter().GetResult();
            foreach (string line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = line.Split(',');
                if (parts.Length < 5)
                    continue;
                if (!int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
                    continue;
                string uuid = parts[1].Trim();
                string name = string.Join(",", parts.Skip(2).Take(parts.Length - 4)).Trim();
                double.TryParse(parts[^2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double vramMb);
                string busId = parts[^1].Trim();
                if (uuid.Length == 0)
                    continue;
                result.Add(new GpuInfo(uuid, name, (long)(vramMb * 1048576.0), index, busId));
            }
        }
        catch
        {
            // no nvidia-smi / no NVIDIA driver: no AI GPU to choose, the workers keep their default
        }
        return result;
    }

    /// <summary>
    /// Makes a Python AI worker use the chosen GPU: the worker sees only that card (as its device 0). Does nothing for "automatic",
    /// or when the card is gone (a wrong value would hide every GPU and silently push the model onto the CPU).
    /// Call it for every worker process, after the environment is cleaned.
    /// </summary>
    public static void ApplyAiGpu(ProcessStartInfo psi)
    {
        try
        {
            string id = SettingsStore.Instance.Current.AiGpu ?? string.Empty;
            if (string.IsNullOrWhiteSpace(id))
                return;

            if (!ListAiGpus().Any(g => string.Equals(g.Id, id, StringComparison.OrdinalIgnoreCase)))
            {
                SparkyLogger.Log($"The chosen AI GPU '{id}' was not found; the AI tool uses its default GPU.", "Gpu");
                return;
            }

            psi.Environment["CUDA_VISIBLE_DEVICES"] = id;
        }
        catch (Exception ex)
        {
            SparkyLogger.Log("Could not apply the AI GPU choice: " + ex.Message, "Gpu");
        }
    }
}
