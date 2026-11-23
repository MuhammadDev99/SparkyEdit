namespace SparkyEdit.Features;

using Avalonia.Threading;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>One font being downloaded and installed. Created and changed on the UI thread.</summary>
public sealed class FontJob
{
    internal CancellationTokenSource Cts { get; } = new();

    public FontEntry Entry { get; }
    public DownloadState State { get; internal set; } = DownloadState.Queued;

    /// <summary>0..1 while downloading; the last bit is the installation.</summary>
    public double Progress { get; internal set; }

    public string? Error { get; internal set; }
    public bool IsActive => State is DownloadState.Queued or DownloadState.Downloading;

    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when the job is over (done, failed or cancelled), for callers that wait for it (the MCP server).</summary>
    public Task Completion => _done.Task;

    internal void MarkFinished() => _done.TrySetResult();

    internal FontJob(FontEntry entry) => Entry = entry;

    public void Cancel() => Cts.Cancel();
}

/// <summary>
/// Downloads the files of a family into the cache folder and installs them for the current user. Independent of the window: closing it does not
/// stop a job. At most two run at once. Call everything from the UI thread.
/// </summary>
public sealed class FontsDownloads : ISingleton<FontsDownloads>
{
    public static FontsDownloads Instance { get; } = new();

    private readonly Dictionary<string, FontJob> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _slots = new(2);

    private FontsDownloads() { }

    /// <summary>Raised after every change of any job (progress too) and after an installation or removal.</summary>
    public event Action<FontJob?>? Changed;

    public FontJob? Find(string id) => _jobs.TryGetValue(id, out FontJob? job) ? job : null;

    public FontJob Start(FontEntry entry)
    {
        if (_jobs.TryGetValue(entry.Id, out FontJob? running) && running.IsActive)
            return running;

        var job = new FontJob(entry);
        _jobs[entry.Id] = job;
        _ = RunAsync(job);
        return job;
    }

    /// <summary>Removes the font from Windows (the downloaded files stay in the cache folder).</summary>
    public async Task UninstallAsync(FontEntry entry)
    {
        _jobs.Remove(entry.Id);
        try
        {
            bool allGone = await Task.Run(() => FontsInstaller.Uninstall(entry.Id));
            Notify(allGone ? NotificationType.Information : NotificationType.Warning, entry.Family,
                allGone ? "Removed." : "Removed from the font list. A program still uses the file, so it is deleted later.");
        }
        catch (Exception ex)
        {
            Notify(NotificationType.Error, entry.Family, "Could not remove the font: " + ex.Message);
        }

        Changed?.Invoke(null);
    }

    private async Task RunAsync(FontJob job)
    {
        CancellationToken ct = job.Cts.Token;
        bool gotSlot = false;
        try
        {
            Changed?.Invoke(job);
            await _slots.WaitAsync(ct);
            gotSlot = true;

            job.State = DownloadState.Downloading;
            Changed?.Invoke(job);

            FontsClient client = FontsClient.Instance;
            IReadOnlyList<FontFileInfo> files = await client.GetFilesAsync(job.Entry.Id, ct);

            string cache = FontsLibrary.CacheDir(job.Entry.Id);
            long total = Math.Max(1, files.Sum(f => f.SizeBytes));
            long done = 0;
            var paths = new List<string>();
            var progress = new Progress<long>(n =>
            {
                done += n;
                job.Progress = Math.Min(0.95, (double)done / total);
                Changed?.Invoke(job);
            });

            foreach (FontFileInfo file in files)
            {
                string destination = Path.Combine(cache, SparkyPaths.SanitizeName(file.Name));
                if (!(File.Exists(destination) && new FileInfo(destination).Length > 0))
                    await client.DownloadFileAsync(file.Url, destination, progress, ct);
                paths.Add(destination);
            }

            ct.ThrowIfCancellationRequested();
            await Task.Run(() => FontsInstaller.Install(job.Entry.Id, paths), ct);

            job.State = DownloadState.Done;
            job.Progress = 1;
        }
        catch (OperationCanceledException)
        {
            job.State = DownloadState.Canceled;
        }
        catch (Exception ex)
        {
            job.State = DownloadState.Failed;
            job.Error = ex.Message;
        }
        finally
        {
            if (gotSlot)
                _slots.Release();
        }

        Changed?.Invoke(job);
        job.MarkFinished();

        if (job.State == DownloadState.Failed)
            Notify(NotificationType.Error, job.Entry.Family, job.Error ?? "The installation failed.");
        else if (job.State == DownloadState.Done)
            Notify(NotificationType.Information, job.Entry.Family, "Installed. Restart SparkyEdit to use it in the Text tool.");
    }

    internal static void Notify(NotificationType type, string title, string content) =>
        Dispatcher.UIThread.Post(() => NotificationPortal.Instance.Show(new Notification
        {
            Type = type,
            Title = title,
            Content = content,
            DurationMs = 6000,
        }));
}
