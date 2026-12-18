namespace SparkyEdit.Features;

using Avalonia.Threading;
using Newtonsoft.Json.Linq;
using System;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

public enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    Failed
}

public sealed record UpdateInfo(
    string Version,
    string Title,
    string Platform,
    string FileName,
    long FileSizeBytes,
    string Sha256,
    string Changelog,
    string DownloadUrl,
    string PageUrl,
    DateTimeOffset? PublishedAt
);

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    string CurrentVersion,
    UpdateInfo? Latest = null,
    string? Error = null
);

/// <summary>
/// Checks <see cref="DefaultEndpoint"/> for newer SparkyEdit releases on startup (when enabled)
/// and on manual request from Settings -> General.
/// </summary>
public sealed class UpdateService : ISingleton<UpdateService>
{
    public static UpdateService Instance { get; } = new();

    public const string DefaultEndpoint = "https://sparkyedit.com/api/releases/latest";
    public const string DownloadPageUrl = "https://sparkyedit.com/download";

    private static readonly HttpClient SharedHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    private int _started;

    internal string? EndpointOverride { get; set; }

    private UpdateService() { }

    public static string CurrentVersion
    {
        get
        {
            var entry = Assembly.GetEntryAssembly();
            string? info = entry?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                int plus = info.IndexOf('+');
                return plus > 0 ? info[..plus].Trim() : info.Trim();
            }
            return entry?.GetName().Version?.ToString(3) ?? "1.0.0";
        }
    }

    public static string CurrentPlatform =>
        OperatingSystem.IsWindows() ? "windows-x64" :
        OperatingSystem.IsLinux() ? "linux-x64" :
        string.Empty;

    public static bool IsAutoCheckEnabled
    {
        get
        {
            if (string.Equals(Environment.GetEnvironmentVariable("SPARKYEDIT_UPDATE_CHECK"), "0", StringComparison.Ordinal))
                return false;
            return SettingsStore.Instance.Current.CheckForUpdates;
        }
    }

    public UpdateCheckResult? LastResult { get; private set; }

    public event Action<UpdateCheckResult>? Checked;

    internal string ResolveEndpoint()
    {
        if (!string.IsNullOrWhiteSpace(EndpointOverride))
            return EndpointOverride.Trim().TrimEnd('/');
        string? env = Environment.GetEnvironmentVariable("SPARKYEDIT_UPDATE_URL");
        return string.IsNullOrWhiteSpace(env) ? DefaultEndpoint : env.Trim().TrimEnd('/');
    }

    public static int CompareVersions(string a, string b)
    {
        int[] pa = ParseVersionParts(a);
        int[] pb = ParseVersionParts(b);
        int len = Math.Max(pa.Length, pb.Length);
        for (int i = 0; i < len; i++)
        {
            int va = i < pa.Length ? pa[i] : 0;
            int vb = i < pb.Length ? pb[i] : 0;
            int cmp = va.CompareTo(vb);
            if (cmp != 0)
                return cmp;
        }
        return 0;
    }

    private static int[] ParseVersionParts(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [0];

        string s = raw.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            s = s[1..];

        int cut = s.IndexOfAny(['-', '+']);
        if (cut >= 0)
            s = s[..cut];

        string[] segs = s.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length == 0)
            return [0];

        var nums = new int[segs.Length];
        for (int i = 0; i < segs.Length; i++)
            nums[i] = int.TryParse(segs[i], out int n) ? n : 0;
        return nums;
    }

    public async Task<UpdateCheckResult> CheckAsync(bool manual = true, CancellationToken ct = default)
    {
        string current = CurrentVersion;
        UpdateCheckResult result;

        try
        {
            string baseUrl = ResolveEndpoint();
            string platform = CurrentPlatform;
            string url = string.IsNullOrEmpty(platform)
                ? baseUrl
                : $"{baseUrl}?platform={Uri.EscapeDataString(platform)}";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd($"SparkyEdit/{current}");
            using HttpResponseMessage resp = await SharedHttp.SendAsync(req, ct).ConfigureAwait(false);

            HttpResponseMessage activeResp = resp;
            if (resp.StatusCode == HttpStatusCode.NotFound && !string.IsNullOrEmpty(platform))
            {
                resp.Dispose();
                using var fallbackReq = new HttpRequestMessage(HttpMethod.Get, baseUrl);
                fallbackReq.Headers.UserAgent.ParseAdd($"SparkyEdit/{current}");
                activeResp = await SharedHttp.SendAsync(fallbackReq, ct).ConfigureAwait(false);
            }

            using (activeResp)
            {
                if (!activeResp.IsSuccessStatusCode)
                {
                    result = new UpdateCheckResult(
                        UpdateCheckStatus.Failed,
                        current,
                        Error: $"Server returned HTTP {(int)activeResp.StatusCode}"
                    );
                    return PublishResult(result);
                }

                string json = await activeResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var obj = JObject.Parse(json);
                string? version = obj.Value<string>("version")?.Trim();
                if (string.IsNullOrWhiteSpace(version))
                {
                    result = new UpdateCheckResult(UpdateCheckStatus.Failed, current, Error: "Invalid release response");
                    return PublishResult(result);
                }

                DateTimeOffset? publishedAt = null;
                string? pubRaw = obj.Value<string>("publishedAt");
                if (!string.IsNullOrWhiteSpace(pubRaw) && DateTimeOffset.TryParse(pubRaw, out var parsedDate))
                    publishedAt = parsedDate;

                string pageUrl = obj.Value<string>("pageUrl")?.Trim() is { Length: > 0 } p ? p : DownloadPageUrl;
                string downloadUrl = obj.Value<string>("downloadUrl")?.Trim() is { Length: > 0 } d ? d : pageUrl;

                var info = new UpdateInfo(
                    Version: version,
                    Title: obj.Value<string>("title")?.Trim() ?? $"SparkyEdit {version}",
                    Platform: obj.Value<string>("platform")?.Trim() ?? platform,
                    FileName: obj.Value<string>("fileName")?.Trim() ?? string.Empty,
                    FileSizeBytes: obj.Value<long?>("fileSizeBytes") ?? 0,
                    Sha256: obj.Value<string>("sha256")?.Trim() ?? string.Empty,
                    Changelog: obj.Value<string>("changelog")?.Trim() ?? string.Empty,
                    DownloadUrl: downloadUrl,
                    PageUrl: pageUrl,
                    PublishedAt: publishedAt
                );

                UpdateCheckStatus status = CompareVersions(current, info.Version) < 0
                    ? UpdateCheckStatus.UpdateAvailable
                    : UpdateCheckStatus.UpToDate;

                result = new UpdateCheckResult(status, current, Latest: info);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            result = new UpdateCheckResult(UpdateCheckStatus.Failed, current, Error: "Update check cancelled");
        }
        catch (Exception ex)
        {
            result = new UpdateCheckResult(UpdateCheckStatus.Failed, current, Error: ex.Message);
        }

        return PublishResult(result);
    }

    private UpdateCheckResult PublishResult(UpdateCheckResult result)
    {
        LastResult = result;
        Checked?.Invoke(result);
        return result;
    }

    public void StartBackgroundCheck()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            return;

        if (!IsAutoCheckEnabled)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                var result = await CheckAsync(manual: false).ConfigureAwait(false);
                if (result.Status == UpdateCheckStatus.UpdateAvailable && result.Latest != null)
                {
                    string skipped = SettingsStore.Instance.Current.SkippedUpdateVersion;
                    if (string.Equals(result.Latest.Version, skipped, StringComparison.OrdinalIgnoreCase))
                        return;

                    Dispatcher.UIThread.Post(() =>
                    {
                        NotificationPortal.Instance.Show(new Notification
                        {
                            Type = NotificationType.Information,
                            Title = $"SparkyEdit {result.Latest.Version} is available",
                            Content = $"You are running v{result.CurrentVersion}. Open Settings -> General to download or view release notes.",
                            DurationMs = 9000,
                        });
                    });
                }
            }
            catch
            {
                // Never let background update check affect startup
            }
        });
    }

    public static void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return;

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            if (OperatingSystem.IsLinux())
            {
                try
                {
                    Process.Start(new ProcessStartInfo("xdg-open", url) { UseShellExecute = false });
                }
                catch { }
            }
        }
    }
}
