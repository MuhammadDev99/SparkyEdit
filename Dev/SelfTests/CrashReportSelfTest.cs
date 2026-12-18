namespace SparkyEdit.Dev.SelfTests;

using Newtonsoft.Json.Linq;
using SparkyEdit.Features;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

/// <summary>
/// <c>SparkyEdit --crash-report-test</c> verifies crash report sanitization, opt-out gating,
/// offline queuing + flush upload to a local loopback HTTP listener, and per-session deduplication.
/// </summary>
public static class CrashReportSelfTest
{
    public const string Flag = "--crash-report-test";

    public static int Run(string[] args)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "sparky-crash-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        bool origSetting = SettingsStore.Instance.Current.SendCrashReports;
        string? origEndpoint = CrashReportService.Instance.EndpointOverride;
        string? origQueue = CrashReportService.Instance.QueueDirectoryOverride;

        try
        {
            TestSanitization();
            TestPayloadTruncation();
            TestDisabledDoesNotQueueOrSend(tempRoot);
            TestQueueFlushAndDeduplication(tempRoot).GetAwaiter().GetResult();

            Console.WriteLine("CrashReportSelfTest: all passed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"CrashReportSelfTest FAILED: {ex.Message}\n{ex}");
            return 1;
        }
        finally
        {
            CrashReportService.Instance.EndpointOverride = origEndpoint;
            CrashReportService.Instance.QueueDirectoryOverride = origQueue;
            CrashReportService.Instance.ResetSessionStateForTests();
            SettingsStore.Instance.Update(s => s with { SendCrashReports = origSetting });
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void Check(string name, bool ok)
    {
        if (!ok)
            throw new InvalidOperationException($"Check failed: {name}");
    }

    private static void TestSanitization()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            string sample = Path.Combine(profile, "Documents", "SecretProject", "clip.mp4");
            string sanitized = CrashReportService.SanitizeText(sample);
            Check("user profile scrubbed", !sanitized.Contains(profile, StringComparison.OrdinalIgnoreCase) && sanitized.Contains("<USER>", StringComparison.Ordinal));
        }

        string user = Environment.UserName;
        if (!string.IsNullOrWhiteSpace(user))
        {
            string unixPath = $"/home/{user}/Desktop/test.sparky";
            string sanitized = CrashReportService.SanitizeText(unixPath);
            Check("username path segment scrubbed", !sanitized.Contains(user, StringComparison.OrdinalIgnoreCase) && sanitized.Contains("<USER>", StringComparison.Ordinal));
        }
    }

    private static void TestPayloadTruncation()
    {
        string hugeMessage = new string('A', 6000);
        string hugeStack = new string('B', 40000);
        var payload = CrashReportService.Instance.BuildPayload("fatal_crash", fatal: true, "System.Exception", hugeMessage, hugeStack);
        Check("message truncated to 4096", payload.Message.Length == 4096);
        Check("stack truncated to 32768", payload.StackTrace.Length == 32768);
        Check("reportId present", payload.ReportId.Length == 32);
        Check("fatal flag preserved", payload.Fatal);
    }

    private static void TestDisabledDoesNotQueueOrSend(string tempRoot)
    {
        string queueDir = Path.Combine(tempRoot, "disabled_queue");
        CrashReportService.Instance.QueueDirectoryOverride = queueDir;
        CrashReportService.Instance.EndpointOverride = "http://127.0.0.1:9/api/crash-reports";
        CrashReportService.Instance.ResetSessionStateForTests();

        SettingsStore.Instance.Update(s => s with { SendCrashReports = false });
        CrashReportService.Instance.ReportFatalException(new InvalidOperationException("should not send"));
        CrashReportService.Instance.ReportAppError("Err", "should not send");

        Check("disabled writes no queue files", !Directory.Exists(queueDir) || Directory.GetFiles(queueDir).Length == 0);
    }

    private static async Task TestQueueFlushAndDeduplication(string tempRoot)
    {
        string queueDir = Path.Combine(tempRoot, "enabled_queue");
        CrashReportService.Instance.QueueDirectoryOverride = queueDir;
        CrashReportService.Instance.ResetSessionStateForTests();
        SettingsStore.Instance.Update(s => s with { SendCrashReports = true });

        // 1. Force a failed upload so the fatal report remains queued on disk.
        int closedPort = GetFreeTcpPort();
        CrashReportService.Instance.EndpointOverride = $"http://127.0.0.1:{closedPort}/api/crash-reports";
        CrashReportService.Instance.ReportFatalException(new InvalidOperationException("boom fatal"));

        string[] queued = Directory.GetFiles(queueDir, "*.json");
        Check("failed fatal upload queued to disk", queued.Length == 1);

        // 2. Start a local HttpListener and flush the queued report.
        int port = GetFreeTcpPort();
        string prefix = $"http://127.0.0.1:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        var receivedBodies = new List<string>();
        var acceptTask = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
                catch { break; }

                using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                string body = await reader.ReadToEndAsync().ConfigureAwait(false);
                lock (receivedBodies)
                    receivedBodies.Add(body);

                byte[] respBytes = Encoding.UTF8.GetBytes("{\"ok\":true}");
                ctx.Response.StatusCode = 201;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(respBytes).ConfigureAwait(false);
                ctx.Response.Close();
            }
        });

        CrashReportService.Instance.EndpointOverride = prefix + "api/crash-reports";
        await CrashReportService.Instance.FlushPendingAsync().ConfigureAwait(false);

        Check("flush removed queued file", Directory.GetFiles(queueDir, "*.json").Length == 0);
        Check("listener received flushed report", receivedBodies.Count == 1);
        JObject parsed = JObject.Parse(receivedBodies[0]);
        Check("json kind is fatal_crash", string.Equals((string?)parsed["kind"], "fatal_crash", StringComparison.Ordinal));
        Check("json message matches", ((string?)parsed["message"])?.Contains("boom fatal", StringComparison.Ordinal) == true);

        // 3. Deduplication: two identical app errors should only send once.
        CrashReportService.Instance.ReportAppError("Save failed", "Disk full");
        CrashReportService.Instance.ReportAppError("Save failed", "Disk full");
        await Task.Delay(350).ConfigureAwait(false);

        int countAfterDup;
        lock (receivedBodies)
            countAfterDup = receivedBodies.Count;
        Check("duplicate app error deduplicated", countAfterDup == 2);

        listener.Stop();
        await acceptTask.ConfigureAwait(false);
    }

    private static int GetFreeTcpPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }
}
