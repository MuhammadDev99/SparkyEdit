namespace SparkyEdit.Features;

using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

public sealed record BakedRangeEntry(
    int ClipId,
    string BakedMediaPath,
    int StartFrame,
    int DurationFrames,
    string OriginalSourcePath);

/// <summary>
/// Explicit, opt-in manifest (<c>&lt;project&gt;.baked.json</c>) for user-triggered "Bake / Pre-render Selection".
/// Never runs automatic background cache invalidation; entries are added and removed only on explicit user action.
/// </summary>
internal sealed class BakeManifest
{
    public List<BakedRangeEntry> Entries { get; set; } = [];

    public void RegisterBake(BakedRangeEntry entry)
    {
        Entries.RemoveAll(e => e.ClipId == entry.ClipId);
        Entries.Add(entry);
    }

    public bool Unbake(int clipId) => Entries.RemoveAll(e => e.ClipId == clipId) > 0;

    public BakedRangeEntry? TryGetBake(int clipId) => Entries.FirstOrDefault(e => e.ClipId == clipId);

    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonConvert.SerializeObject(this, Formatting.Indented));
    }

    public static BakeManifest Load(string path)
    {
        if (!File.Exists(path))
            return new BakeManifest();
        try
        {
            return JsonConvert.DeserializeObject<BakeManifest>(File.ReadAllText(path)) ?? new BakeManifest();
        }
        catch (JsonException)
        {
            return new BakeManifest();
        }
    }
}
