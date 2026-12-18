namespace SparkyEdit.Features;

using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetCore = SparkyEdit.AssetPanel.Core;

public sealed record CollectResult(int FilesCopied, int MissingSkipped, string ProjectPath);

/// <summary>
/// Batch-relinks offline file-backed assets against a user-chosen folder and regenerates their media caches.
/// </summary>
internal static class MediaRelinker
{
    public static bool IsFileBacked(Asset asset) =>
        asset is VideoAsset or AudioAsset or ImageAsset or ModelAsset
        && !string.IsNullOrWhiteSpace(asset.SourcePath);

    public static Dictionary<Asset, string> MatchInFolder(IReadOnlyList<Asset> offlineAssets, string searchFolder)
    {
        var matches = new Dictionary<Asset, string>();
        if (offlineAssets.Count == 0 || string.IsNullOrWhiteSpace(searchFolder) || !Directory.Exists(searchFolder))
            return matches;

        var byFileName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (string file in Directory.EnumerateFiles(searchFolder, "*", opts))
        {
            string fn = Path.GetFileName(file);
            if (!byFileName.TryGetValue(fn, out List<string>? list))
            {
                list = [];
                byFileName[fn] = list;
            }
            list.Add(file);
        }

        foreach (Asset asset in offlineAssets)
        {
            if (!IsFileBacked(asset))
                continue;

            string targetName = Path.GetFileName(asset.SourcePath);
            if (string.IsNullOrEmpty(targetName) || !byFileName.TryGetValue(targetName, out List<string>? candidates) || candidates.Count == 0)
                continue;

            string? origParent = Path.GetFileName(Path.GetDirectoryName(asset.SourcePath));
            string chosen = candidates.FirstOrDefault(c =>
                !string.IsNullOrEmpty(origParent)
                && string.Equals(Path.GetFileName(Path.GetDirectoryName(c)), origParent, StringComparison.OrdinalIgnoreCase))
                ?? candidates.OrderBy(c => c.Length).First();

            matches[asset] = chosen;
        }

        return matches;
    }

    public static void ApplyPaths(IReadOnlyDictionary<Asset, string> matches)
    {
        foreach ((Asset asset, string newPath) in matches)
        {
            asset.SourcePath = newPath;
            switch (asset)
            {
                case VideoAsset v:
                    if (v.Metadata != null)
                        v.Metadata.FilePath = newPath;
                    foreach (AudioAsset embedded in v.AudioProjectItems)
                    {
                        embedded.SourcePath = newPath;
                        if (embedded.Metadata != null)
                            embedded.Metadata.FilePath = newPath;
                    }
                    break;
                case AudioAsset a:
                    if (a.Metadata != null)
                        a.Metadata.FilePath = newPath;
                    break;
                case ImageAsset img:
                    if (img.Metadata != null)
                        img.Metadata.FilePath = newPath;
                    break;
            }
        }
    }

    public static async Task<int> RelinkFromFolderAsync(IReadOnlyList<Asset> offlineAssets, string searchFolder, CancellationToken ct = default)
    {
        List<Asset> targets = offlineAssets.Where(IsFileBacked).ToList();
        if (targets.Count == 0)
            return 0;

        Dictionary<Asset, string> matches = await Task.Run(() => MatchInFolder(targets, searchFolder), ct);
        if (matches.Count == 0)
            return 0;

        ApplyPaths(matches);
        AssetCore.Instance.MarkPoolMutated();

        List<Asset> relinked = matches.Keys.ToList();
        await AssetCore.Instance.RegenerateAsync(relinked, cancellationToken: ct);
        TimelineContext.Instance.RefreshCachedMedia?.Invoke();
        return matches.Count;
    }
}

/// <summary>
/// Packages a project snapshot and all existing referenced source files into a self-contained portable folder.
/// </summary>
internal static class ProjectCollector
{
    public static CollectResult CollectFromSnapshot(SparkyFile file, string destinationFolder)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (string.IsNullOrWhiteSpace(destinationFolder))
            throw new ArgumentException("Destination folder is required.", nameof(destinationFolder));

        string fullDest = Path.GetFullPath(destinationFolder);
        string mediaDir = Path.Combine(fullDest, "Media");
        Directory.CreateDirectory(mediaDir);

        var copiedBySource = new Dictionary<string, (string DestPath, string DestName)>(StringComparer.OrdinalIgnoreCase);
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int filesCopied = 0;
        int missingSkipped = 0;

        var updatedAssets = new List<AssetDto>(file.Assets.Count);
        foreach (AssetDto asset in file.Assets)
        {
            string? src = asset.Source?.AbsolutePath;
            bool isFileBacked = !string.IsNullOrWhiteSpace(src)
                && asset.Kind is AssetType.Video or AssetType.Audio or AssetType.Image or AssetType.Vector or AssetType.ThreeD;

            if (!isFileBacked)
            {
                updatedAssets.Add(asset);
                continue;
            }

            if (!File.Exists(src!))
            {
                missingSkipped++;
                updatedAssets.Add(asset);
                continue;
            }

            if (!copiedBySource.TryGetValue(src!, out (string DestPath, string DestName) dest))
            {
                string destName = AllocateUniqueName(Path.GetFileName(src!), usedNames);
                string destPath = Path.Combine(mediaDir, destName);
                File.Copy(src!, destPath, overwrite: true);
                dest = (destPath, destName);
                copiedBySource[src!] = dest;
                filesCopied++;
            }

            long size = new FileInfo(dest.DestPath).Length;
            MediaSourceDto newSource = (asset.Source ?? new MediaSourceDto()) with
            {
                AbsolutePath = dest.DestPath,
                RelativePath = $"Media/{dest.DestName}",
                SizeBytes = size,
            };

            VideoMetadata? newVideo = asset.Video == null
                ? null
                : new VideoMetadata
                {
                    FilePath = dest.DestPath,
                    FileName = dest.DestName,
                    FileSizeBytes = size,
                    Duration = asset.Video.Duration,
                    Width = asset.Video.Width,
                    Height = asset.Video.Height,
                    FrameRate = asset.Video.FrameRate,
                    PixelAspectRatio = asset.Video.PixelAspectRatio,
                    Rotation = asset.Video.Rotation,
                    Codec = asset.Video.Codec,
                    BitDepth = asset.Video.BitDepth,
                    HasAlpha = asset.Video.HasAlpha,
                    IsInterlaced = asset.Video.IsInterlaced,
                    Hdr = asset.Video.Hdr,
                    EmbeddedAudio = asset.Video.EmbeddedAudio,
                };

            AudioMetadata? newAudio = asset.Audio == null
                ? null
                : new AudioMetadata
                {
                    FilePath = dest.DestPath,
                    FileName = dest.DestName,
                    FileSizeBytes = size,
                    Duration = asset.Audio.Duration,
                    Codec = asset.Audio.Codec,
                    SampleRateHz = asset.Audio.SampleRateHz,
                    Channels = asset.Audio.Channels,
                    Layout = asset.Audio.Layout,
                    BitDepth = asset.Audio.BitDepth,
                };

            ImageMetadata? newImage = asset.Image == null
                ? null
                : new ImageMetadata
                {
                    FilePath = dest.DestPath,
                    FileName = dest.DestName,
                    FileSizeBytes = size,
                    Width = asset.Image.Width,
                    Height = asset.Image.Height,
                    Format = asset.Image.Format,
                    HasAlpha = asset.Image.HasAlpha,
                    BitDepth = asset.Image.BitDepth,
                };

            updatedAssets.Add(asset with
            {
                Source = newSource,
                Video = newVideo,
                Audio = newAudio,
                Image = newImage,
            });
        }

        string projName = SparkyPaths.SanitizeName(file.Project.Name);
        if (string.IsNullOrWhiteSpace(projName))
            projName = "Project";

        string destProjectPath = Path.Combine(fullDest, projName + SparkyFormat.Extension);
        SparkyFile collected = file with { Assets = updatedAssets };
        SparkyIo.Write(destProjectPath, collected);

        return new CollectResult(filesCopied, missingSkipped, destProjectPath);
    }

    public static async Task<CollectResult?> CollectCurrentProjectAsync(CancellationToken ct = default)
    {
        string? folder = await SparkyDialogs.PickFolderAsync("Collect project files into folder", SparkyPaths.ProjectsRoot);
        if (folder == null)
            return null;

        string name = ProjectContext.Instance.Name;
        string basePath = SaveService.Instance.CurrentPath ?? Path.Combine(folder, name + SparkyFormat.Extension);
        SparkyFile snapshot = SparkyMapper.Snapshot(name, "SparkyEdit", basePath);

        CollectResult result = await Task.Run(() => CollectFromSnapshot(snapshot, folder), ct);

        string msg = result.MissingSkipped > 0
            ? $"Copied {result.FilesCopied} media file(s) to '{folder}' ({result.MissingSkipped} missing file(s) skipped)."
            : $"Copied {result.FilesCopied} media file(s) to '{folder}'.";
        NotificationPortal.Instance.Show(new Notification
        {
            Type = result.MissingSkipped > 0 ? NotificationType.Warning : NotificationType.Information,
            Title = "Project collected",
            Content = msg,
            DurationMs = 6000,
        });
        return result;
    }

    private static string AllocateUniqueName(string fileName, HashSet<string> used)
    {
        if (used.Add(fileName))
            return fileName;

        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        for (int i = 2; ; i++)
        {
            string candidate = $"{stem}_{i}{ext}";
            if (used.Add(candidate))
                return candidate;
        }
    }
}
