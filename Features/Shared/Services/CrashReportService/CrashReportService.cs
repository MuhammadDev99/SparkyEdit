namespace SparkyEdit.Features;

using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Captures unhandled crashes and application errors, sanitizes local paths, and sends anonymous
/// diagnostic reports to <see cref="DefaultEndpoint"/> when <see cref="AppSettings.SendCrashReports"/> is enabled.
/// </summary>
public sealed class CrashReportService : ISingleton<CrashReportService>
{
    public static CrashReportService Instance { get; } = new();

    public const string DefaultEndpoint = "https://sparkyedit.com/api/crash-reports";

    private const int MaxMessageChars = 4096;
    private const int MaxStackChars = 32768;
    private const int MaxLogsChars = 32768;
    private const int MaxRecentLogEntries = 150;
    private const int MaxNonFatalPerSession = 10;
    private const int MaxQueuedFiles = 20;
    private static readonly TimeSpan MaxQueueAge = TimeSpan.FromDays(7);
    private static readonly TimeSpan FatalUploadTimeout = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan AsyncUploadTimeout = TimeSpan.FromSeconds(10);

    private static readonly HttpClient SharedHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    private readonly object _gate = new();
    private readonly HashSet<string> _seenKeys = new(StringComparer.Ordinal);
    private int _nonFatalCount;
    private int _handlersInstalled;
    private int _started;

    /// <summary>Overrides the upload URL (used by self-tests). Null falls back to env var or <see cref="DefaultEndpoint"/>.</summary>
    internal string? EndpointOverride { get; set; }

    /// <summary>Overrides the local queue directory (used by self-tests).</summary>
    internal string? QueueDirectoryOverride { get; set; }

    private CrashReportService() { }

    public static bool IsEnabled
    {
        get
        {
            if (string.Equals(Environment.GetEnvironmentVariable("SPARKYEDIT_CRASH_REPORTS"), "0", StringComparison.Ordinal))
                return false;
            return SettingsStore.Instance.Current.SendCrashReports;
        }
    }

    internal string ResolveEndpoint()
    {
        if (!string.IsNullOrWhiteSpace(EndpointOverride))
            return EndpointOverride;
        string? env = Environment.GetEnvironmentVariable("SPARKYEDIT_CRASH_REPORT_URL");
        return string.IsNullOrWhiteSpace(env) ? DefaultEndpoint : env.Trim();
    }

    internal string ResolveQueueDirectory()
    {
        if (!string.IsNullOrWhiteSpace(QueueDirectoryOverride))
            return QueueDirectoryOverride;
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            localAppData = Path.GetTempPath();
        return Path.Combine(localAppData, "SparkyEdit", "CrashReports");
    }

    /// <summary>Attaches process-wide unhandled exception handlers (idempotent).</summary>
    public void InstallGlobalHandlers()
    {
        if (Interlocked.Exchange(ref _handlersInstalled, 1) != 0)
            return;

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try
            {
                if (e.ExceptionObject is Exception ex)
                {
                    ReportFatalException(ex, e.IsTerminating ? "fatal_crash" : "unhandled_exception");
                }
                else if (e.ExceptionObject != null)
                {
                    ReportFatalRaw(
                        e.ExceptionObject.GetType().FullName ?? "UnknownObject",
                        e.ExceptionObject.ToString() ?? "Unknown unhandled error",
                        string.Empty,
                        e.IsTerminating ? "fatal_crash" : "unhandled_exception",
                        fatal: e.IsTerminating);
                }
            }
            catch
            {
                // Never throw from an unhandled exception handler.
            }
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            try
            {
                ReportNonFatalException(e.Exception, "unobserved_task");
            }
            catch
            {
                // Never throw from a task exception handler.
            }
        };
    }

    /// <summary>Subscribes to error notifications and flushes any crash reports queued from earlier sessions (idempotent).</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            return;

        NotificationPortal.Instance.Opened += OnNotificationOpened;
        _ = Task.Run(FlushPendingAsync);
    }

    private void OnNotificationOpened(Notification notification)
    {
        if (notification.Type != NotificationType.Error)
            return;
        ReportAppError(notification.Title, notification.Content);
    }

    /// <summary>Writes a fatal crash report to disk and makes a best-effort bounded upload attempt.</summary>
    public void ReportFatalException(Exception ex, string kind = "fatal_crash")
    {
        if (ex == null || !IsEnabled)
            return;

        try
        {
            ReportFatalRaw(
                ex.GetType().FullName ?? "System.Exception",
                ex.Message,
                ex.ToString(),
                kind,
                fatal: true);
        }
        catch (Exception inner)
        {
            Debug.WriteLine($"[CrashReport] Failed to report fatal exception: {inner.Message}");
        }
    }

    private void ReportFatalRaw(string exceptionType, string message, string stackTrace, string kind, bool fatal)
    {
        if (!IsEnabled)
            return;

        CrashReportPayload payload = BuildPayload(kind, fatal, exceptionType, message, stackTrace);
        string json = JsonConvert.SerializeObject(payload, Formatting.None);
        string? queuedPath = WriteToQueue(payload.ReportId, json);

        try
        {
            using var cts = new CancellationTokenSource(FatalUploadTimeout);
            if (SendJsonAsync(json, cts.Token).GetAwaiter().GetResult() && queuedPath != null)
                TryDeleteFile(queuedPath);
        }
        catch
        {
            // Keep queuedPath on disk so the next launch flushes it.
        }
    }

    /// <summary>Reports a non-fatal exception asynchronously, subject to per-session deduplication and rate limiting.</summary>
    public void ReportNonFatalException(Exception ex, string kind = "non_fatal")
    {
        if (ex == null || !IsEnabled)
            return;

        string exType = ex.GetType().FullName ?? "System.Exception";
        string dedupKey = $"{kind}|{exType}|{ex.Message}";
        if (!TryAcquireNonFatalSlot(dedupKey))
            return;

        CrashReportPayload payload = BuildPayload(kind, fatal: false, exType, ex.Message, ex.ToString());
        string json = JsonConvert.SerializeObject(payload, Formatting.None);
        _ = Task.Run(() => SendWithTimeoutAsync(json));
    }

    /// <summary>Reports an application error notification asynchronously, subject to per-session deduplication and rate limiting.</summary>
    public void ReportAppError(string title, string content)
    {
        if (!IsEnabled)
            return;

        string cleanTitle = title?.Trim() ?? string.Empty;
        string cleanContent = content?.Trim() ?? string.Empty;
        if (cleanTitle.Length == 0 && cleanContent.Length == 0)
            return;

        string dedupKey = $"app_error|{cleanTitle}|{cleanContent}";
        if (!TryAcquireNonFatalSlot(dedupKey))
            return;

        string combined = cleanTitle.Length > 0 && cleanContent.Length > 0
            ? $"{cleanTitle}: {cleanContent}"
            : (cleanTitle.Length > 0 ? cleanTitle : cleanContent);

        CrashReportPayload payload = BuildPayload("app_error", fatal: false, "AppError", combined, string.Empty);
        string json = JsonConvert.SerializeObject(payload, Formatting.None);
        _ = Task.Run(() => SendWithTimeoutAsync(json));
    }

    /// <summary>Uploads any queued crash reports from disk and prunes stale/excess files.</summary>
    public async Task FlushPendingAsync()
    {
        if (!IsEnabled)
            return;

        string dir = ResolveQueueDirectory();
        if (!Directory.Exists(dir))
            return;

        string[] files;
        try
        {
            files = Directory.GetFiles(dir, "*.json");
        }
        catch
        {
            return;
        }

        if (files.Length == 0)
            return;

        Array.Sort(files, StringComparer.Ordinal);
        DateTime cutoff = DateTime.UtcNow - MaxQueueAge;

        // Prune excess oldest files first so disk usage stays bounded.
        int excess = files.Length - MaxQueuedFiles;
        for (int i = 0; i < files.Length; i++)
        {
            string file = files[i];
            try
            {
                if (i < excess || File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    TryDeleteFile(file);
                    continue;
                }

                string json = await File.ReadAllTextAsync(file).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(json))
                {
                    TryDeleteFile(file);
                    continue;
                }

                using var cts = new CancellationTokenSource(AsyncUploadTimeout);
                bool ok = await SendJsonAsync(json, cts.Token).ConfigureAwait(false);
                if (ok)
                    TryDeleteFile(file);
            }
            catch
            {
                // Leave for next launch if upload failed.
            }
        }
    }

    internal void ResetSessionStateForTests()
    {
        lock (_gate)
        {
            _seenKeys.Clear();
            _nonFatalCount = 0;
        }
    }

    private bool TryAcquireNonFatalSlot(string dedupKey)
    {
        lock (_gate)
        {
            if (_nonFatalCount >= MaxNonFatalPerSession)
                return false;
            if (!_seenKeys.Add(dedupKey))
                return false;
            _nonFatalCount++;
            return true;
        }
    }

    internal CrashReportPayload BuildPayload(string kind, bool fatal, string exceptionType, string? message, string? stackTrace)
    {
        return new CrashReportPayload
        {
            ReportId = Guid.NewGuid().ToString("N"),
            TimestampUtc = DateTime.UtcNow.ToString("O"),
            Kind = Truncate(kind, 64),
            Fatal = fatal,
            AppVersion = GetAppVersion(),
            Os = Truncate(RuntimeInformation.OSDescription, 128),
            OsPlatform = OperatingSystem.IsWindows() ? "windows" : (OperatingSystem.IsLinux() ? "linux" : "other"),
            Arch = RuntimeInformation.OSArchitecture.ToString(),
            Runtime = Truncate(RuntimeInformation.FrameworkDescription, 128),
            Gpu = Truncate(SanitizeText(SettingsStore.Instance.Current.RenderGpu), 128),
            ExceptionType = Truncate(SanitizeText(exceptionType), 256),
            Message = Truncate(SanitizeText(message), MaxMessageChars),
            StackTrace = Truncate(SanitizeText(stackTrace), MaxStackChars),
            RecentLogs = CollectRecentLogs(),
        };
    }

    private string CollectRecentLogs()
    {
        try
        {
            List<LogEntry> entries = LogStore.Instance.GetRecent(MaxRecentLogEntries);
            if (entries.Count == 0)
                return string.Empty;

            var sb = new StringBuilder();
            foreach (LogEntry e in entries)
            {
                string line = string.IsNullOrEmpty(e.Title)
                    ? $"{e.TimeText} [{e.Group}] {e.Message}"
                    : $"{e.TimeText} [{e.Group}] {e.Title}: {e.Message}";
                sb.AppendLine(SanitizeText(line));
            }
            return Truncate(sb.ToString().TrimEnd(), MaxLogsChars);
        }
        catch
        {
            return string.Empty;
        }
    }

    internal static string SanitizeText(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        string result = text;
        try
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(profile))
            {
                result = result.Replace(profile, "<USER>", StringComparison.OrdinalIgnoreCase);
                string alt = profile.Replace('\\', '/');
                if (!string.Equals(alt, profile, StringComparison.Ordinal))
                    result = result.Replace(alt, "<USER>", StringComparison.OrdinalIgnoreCase);
            }

            string user = Environment.UserName;
            if (!string.IsNullOrWhiteSpace(user))
            {
                result = result.Replace($@"\{user}\", @"\<USER>\", StringComparison.OrdinalIgnoreCase);
                result = result.Replace($"/{user}/", "/<USER>/", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch
        {
            // Keep original text if environment lookup fails.
        }
        return result;
    }

    private static string Truncate(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        return value.Length <= maxChars ? value : value[..maxChars];
    }

    private static string GetAppVersion()
    {
        try
        {
            Assembly asm = typeof(CrashReportService).Assembly;
            string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                int plus = info.IndexOf('+');
                return plus > 0 ? info[..plus] : info;
            }
            return asm.GetName().Version?.ToString() ?? "1.0.0";
        }
        catch
        {
            return "1.0.0";
        }
    }

    private string? WriteToQueue(string reportId, string json)
    {
        try
        {
            string dir = ResolveQueueDirectory();
            Directory.CreateDirectory(dir);
            string fileName = $"{DateTime.UtcNow:yyyyMMddHHmmssfff}_{reportId}.json";
            string path = Path.Combine(dir, fileName);
            File.WriteAllText(path, json, Encoding.UTF8);
            return path;
        }
        catch
        {
            return null;
        }
    }

    private async Task SendWithTimeoutAsync(string json)
    {
        try
        {
            using var cts = new CancellationTokenSource(AsyncUploadTimeout);
            await SendJsonAsync(json, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Non-fatal reports are best-effort and never surface errors to the user.
        }
    }

    private async Task<bool> SendJsonAsync(string json, CancellationToken ct)
    {
        string endpoint = ResolveEndpoint();
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = content };
        req.Headers.UserAgent.ParseAdd("SparkyEdit-CrashReporter/1.0");
        using HttpResponseMessage resp = await SharedHttp.SendAsync(req, ct).ConfigureAwait(false);
        return resp.IsSuccessStatusCode;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    internal sealed class CrashReportPayload
    {
        [JsonProperty("reportId")]
        public string ReportId { get; init; } = string.Empty;

        [JsonProperty("timestampUtc")]
        public string TimestampUtc { get; init; } = string.Empty;

        [JsonProperty("kind")]
        public string Kind { get; init; } = string.Empty;

        [JsonProperty("fatal")]
        public bool Fatal { get; init; }

        [JsonProperty("appVersion")]
        public string AppVersion { get; init; } = string.Empty;

        [JsonProperty("os")]
        public string Os { get; init; } = string.Empty;

        [JsonProperty("osPlatform")]
        public string OsPlatform { get; init; } = string.Empty;

        [JsonProperty("arch")]
        public string Arch { get; init; } = string.Empty;

        [JsonProperty("runtime")]
        public string Runtime { get; init; } = string.Empty;

        [JsonProperty("gpu")]
        public string Gpu { get; init; } = string.Empty;

        [JsonProperty("exceptionType")]
        public string ExceptionType { get; init; } = string.Empty;

        [JsonProperty("message")]
        public string Message { get; init; } = string.Empty;

        [JsonProperty("stackTrace")]
        public string StackTrace { get; init; } = string.Empty;

        [JsonProperty("recentLogs")]
        public string RecentLogs { get; init; } = string.Empty;
    }
}
