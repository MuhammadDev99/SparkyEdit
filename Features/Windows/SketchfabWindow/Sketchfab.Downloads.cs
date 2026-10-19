namespace SparkyEdit.Features;

using Avalonia.Threading;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

public enum DownloadState
{
    Queued,
    Downloading,
    Done,
    Failed,
    Canceled
}

/// <summary>One model being downloaded. Created and changed on the UI thread; <see cref="Changed"/> fires there too.</summary>
public sealed class DownloadJob
{
    internal CancellationTokenSource Cts { get; } = new();

    public SketchfabModel Model { get; }

    /// <summary>Import the file into the asset panel as soon as it is on disk.</summary>
    public bool AddToAssets { get; }

    public DownloadState State { get; internal set; } = DownloadState.Queued;

    /// <summary>0..1 while downloading.</summary>
    public double Progress { get; internal set; }

    /// <summary>Why it failed, for the user.</summary>
    public string? Error { get; internal set; }

    /// <summary>The finished file (State = Done).</summary>
    public string? FilePath { get; internal set; }

    public bool IsActive => State is DownloadState.Queued or DownloadState.Downloading;

    public event Action<DownloadJob>? Changed;

    internal DownloadJob(SketchfabModel model, bool addToAssets)
    {
        Model = model;
        AddToAssets = addToAssets;
    }

    public void Cancel() => Cts.Cancel();

    internal void RaiseChanged() => Changed?.Invoke(this);
}

/// <summary>
/// Runs the downloads. Independent of the Sketchfab window: closing the window does not stop a download, and when the window is opened again
/// the cards pick the running jobs up again (<see cref="Find"/>). At most <see cref="MaxParallel"/> files are fetched at once.
/// Call everything from the UI thread.
/// </summary>
public sealed class SketchfabDownloads : ISingleton<SketchfabDownloads>
{
    public static SketchfabDownloads Instance { get; } = new();

    private const int MaxParallel = 2;

    private readonly Dictionary<string, DownloadJob> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _slots = new(MaxParallel);

    private SketchfabDownloads() { }

    /// <summary>Raised after any job finished, failed or was cancelled (the "Downloaded" list refreshes on it).</summary>
    public event Action<DownloadJob>? JobFinished;

    /// <summary>The latest job of a model, or null when it was not downloaded in this session.</summary>
    public DownloadJob? Find(string uid) => _jobs.TryGetValue(uid, out DownloadJob? job) ? job : null;

    public DownloadJob Start(SketchfabModel model, bool addToAssets)
    {
        if (_jobs.TryGetValue(model.Uid, out DownloadJob? running) && running.IsActive)
            return running;

        var job = new DownloadJob(model, addToAssets);
        _jobs[model.Uid] = job;
        _ = RunAsync(job);
        return job;
    }

    private async Task RunAsync(DownloadJob job)
    {
        CancellationToken ct = job.Cts.Token;
        bool gotSlot = false;
        try
        {
            job.RaiseChanged();

            await _slots.WaitAsync(ct);
            gotSlot = true;

            job.State = DownloadState.Downloading;
            job.Progress = 0;
            job.RaiseChanged();

            SketchfabClient client = SketchfabClient.Instance;

            // Already on disk (an earlier session): nothing to fetch
            string? existing = SketchfabLibrary.FindFile(job.Model.Uid);
            if (existing != null)
            {
                job.FilePath = existing;
            }
            else
            {
                string token = SettingsStore.Instance.Current.SketchfabApiToken;

                SketchfabArchive archive = await client.GetArchiveAsync(job.Model.Uid, token, ct);
                string destination = SketchfabLibrary.PathFor(job.Model, archive.Extension);

                var progress = new Progress<double>(p =>
                {
                    job.Progress = p;
                    job.RaiseChanged();
                });

                await client.DownloadFileAsync(archive.Url, destination, archive.SizeBytes, progress, ct);
                job.FilePath = destination;

                // License, author and a preview picture next to the file. Best effort: a failure here must not fail the download itself.
                SketchfabDetails? details = await client.TryGetDetailsAsync(job.Model.Uid, ct);
                SketchfabLibrary.WriteSidecar(destination, new SketchfabSidecar
                {
                    Uid = job.Model.Uid,
                    Name = job.Model.Name,
                    Author = details?.Author is { Length: > 0 } a ? a : job.Model.Author,
                    License = details?.License ?? string.Empty,
                    ViewerUrl = job.Model.ViewerUrl,
                    DownloadedAtUtc = DateTime.UtcNow,
                });

                string thumbUrl = details?.ThumbnailUrl is { Length: > 0 } t ? t : job.Model.ThumbnailUrl;
                byte[]? picture = await client.TryGetBytesAsync(thumbUrl, ct);
                if (picture != null)
                {
                    try { await File.WriteAllBytesAsync(SketchfabLibrary.ThumbPath(destination), picture, ct); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }

            job.State = DownloadState.Done;
            job.Progress = 1;
        }
        catch (OperationCanceledException)
        {
            job.State = DownloadState.Canceled;
        }
        catch (SketchfabException ex)
        {
            job.State = DownloadState.Failed;
            job.Error = ex.Message;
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

        job.RaiseChanged();
        JobFinished?.Invoke(job);

        if (job.State == DownloadState.Failed)
        {
            Notify(NotificationType.Error, job.Model.Name, job.Error ?? "The download failed.");
            return;
        }

        if (job.State == DownloadState.Done && job.AddToAssets && job.FilePath != null)
            await SketchfabWindow.Instance.ImportAsync(job.FilePath);
        else if (job.State == DownloadState.Done)
            Notify(NotificationType.Information, job.Model.Name, "Downloaded.");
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
