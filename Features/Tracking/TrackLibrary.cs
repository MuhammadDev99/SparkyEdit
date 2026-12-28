namespace SparkyEdit.Tracking;

using System;
using System.Collections.Generic;

/// <summary>
/// The tracks of the project, shown as cards in the Track panel and saved with the project. UI thread only. Adding or removing a card is not an undo step (like importing an asset), but it
/// does count as an unsaved change (<see cref="Revision"/>). The clips that carry a track keep their keyframes whatever happens to the card.
/// </summary>
public static class TrackLibrary
{
    private static readonly List<TrackAsset> Assets = [];
    private static int _nextId = 1;

    public static IReadOnlyList<TrackAsset> Items => Assets;

    public static int Count => Assets.Count;

    /// <summary>Bumped on every change (the save service compares it with the one it saved).</summary>
    public static int Revision { get; private set; }

    /// <summary>The list or a name changed.</summary>
    public static event Action? Changed;

    public static TrackAsset? Find(int id)
    {
        for (int i = 0; i < Assets.Count; i++)
        {
            if (Assets[i].Id == id)
                return Assets[i];
        }
        return null;
    }

    /// <summary>The newest camera track made on the clip; null when the clip was never solved.</summary>
    public static TrackAsset? FindCamera(int clipId)
    {
        for (int i = Assets.Count - 1; i >= 0; i--)
        {
            if (Assets[i].IsCamera && Assets[i].SourceClipId == clipId)
                return Assets[i];
        }
        return null;
    }

    /// <summary>The track now belongs to another clip (the video moved into a sequence).</summary>
    public static void Retarget(TrackAsset asset, int newClipId)
    {
        if (asset.SourceClipId == newClipId)
            return;
        asset.RetargetClip(newClipId);
        Touch();
    }

    /// <summary>Keeps a finished analysis as a new card. The name is made unique ("Logo track", "Logo track 2" ...).</summary>
    public static TrackAsset Add(PointTrack track, int patchSize, string baseName, TrackFootageInfo? footage = null)
    {
        var asset = TrackAsset.From(_nextId++, UniqueName(baseName), track, patchSize, footage);
        Assets.Add(asset);
        Touch();
        return asset;
    }

    /// <summary>Keeps two finished analyses of the same clip as ONE two point card (see <see cref="TrackAsset.FromPair"/>).</summary>
    public static TrackAsset AddPair(PointTrack first, PointTrack second, int patchSize, string baseName, TrackFootageInfo? footage = null)
    {
        var asset = TrackAsset.FromPair(_nextId++, UniqueName(baseName), first, second, patchSize, footage);
        Assets.Add(asset);
        Touch();
        return asset;
    }

    /// <summary>Replaces an existing saved track in place (keeping its id and name so clips already referencing it pick up the updated samples).</summary>
    public static TrackAsset Update(int id, TrackAsset replacement)
    {
        int index = Assets.FindIndex(a => a.Id == id);
        if (index >= 0)
            Assets[index] = replacement;
        else
            Assets.Add(replacement);
        Touch();
        return replacement;
    }

    /// <summary>Keeps a camera solve as a new card (see <see cref="TrackAsset.FromCamera"/>), named "Camera track", "Camera track 2" ...</summary>
    public static TrackAsset AddCamera(int sourceClipId, CameraSolution solution, string baseName, TrackFootageInfo? footage = null)
    {
        var asset = TrackAsset.FromCamera(_nextId++, UniqueName(baseName), sourceClipId, solution, footage);
        Assets.Add(asset);
        Touch();
        return asset;
    }

    public static void Remove(int id)
    {
        int index = Assets.FindIndex(a => a.Id == id);
        if (index < 0)
            return;
        Assets.RemoveAt(index);
        Touch();
    }

    public static void Rename(int id, string name)
    {
        TrackAsset? asset = Find(id);
        name = (name ?? string.Empty).Trim();
        if (asset == null || name.Length == 0 || string.Equals(asset.Name, name, StringComparison.Ordinal))
            return;
        asset.Name = name;
        Touch();
    }

    /// <summary>A project was opened (or a new one started): these are its tracks, nothing else.</summary>
    public static void ReplaceAll(IEnumerable<TrackAsset> items)
    {
        Assets.Clear();
        _nextId = 1;
        foreach (TrackAsset item in items)
        {
            if (Find(item.Id) != null)
                continue; // a damaged file with the same number twice: the first one wins
            Assets.Add(item);
            _nextId = Math.Max(_nextId, item.Id + 1);
        }
        TrackLinkSync.Forget();
        TrackingSession.Instance.ResetHydrated();
        Touch();
    }

    private static string UniqueName(string baseName)
    {
        baseName = string.IsNullOrWhiteSpace(baseName) ? "Track" : baseName.Trim();
        string name = baseName;
        for (int n = 2; Assets.Exists(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)); n++)
            name = baseName + " " + n;
        return name;
    }

    private static void Touch()
    {
        Revision++;
        Changed?.Invoke();
    }
}
