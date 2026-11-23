namespace SparkyEdit.AssetPanel;

using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TlClip = SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>
/// Keeps the Text assets that a transcription makes out of the top of the Assets panel: every caption goes into
/// "Captions/&lt;name of the audio it was transcribed from&gt;" (a folder is only a place in the panel, nothing on disk changes).
/// </summary>
public static class CaptionFolders
{
    public const string Root = "Captions";

    /// <summary>"Captions/interview" for an audio called "interview.wav" (or "interview").</summary>
    public static string FolderFor(string? sourceName)
    {
        string name = (sourceName ?? string.Empty).Trim();
        string ext = Path.GetExtension(name);
        if (ext.Length is >= 2 and <= 5 && !ext.Contains(' '))
            name = name[..^ext.Length]; // drop ".wav" / ".mp3", keep a name like "take 2.5 mix" as it is
        name = name.Replace('/', ' ').Replace('\\', ' ').Trim();
        if (name.Length == 0)
            name = "Unknown source";
        return AssetFolders.Join(Root, name);
    }

    /// <summary>Puts the assets of each folder in it, one change per folder (not one per asset).</summary>
    public static void Place(Dictionary<string, List<int>> idsByFolder)
    {
        foreach ((string folder, List<int> ids) in idsByFolder)
            AssetFolders.Place(ids, folder);
    }

    /// <summary>
    /// For captions that were made before this existed: every Text clip that is linked to an audio / video clip (the
    /// transcription links them) has its asset put in that source's folder. Assets already in a folder are left alone.
    /// Returns how many assets were moved.
    /// </summary>
    public static int SortExisting(IEnumerable<TlClip> clips)
    {
        var all = clips.ToList();

        // link id -> name of the source (the audio clip wins over its video)
        var sourceNames = new Dictionary<int, string>();
        foreach (TlClip c in all)
        {
            if (c.Type == ClipType.Text || c.Asset == null || c.LinkId is not int link)
                continue;
            if (c.Type == ClipType.Audio || !sourceNames.ContainsKey(link))
                sourceNames[link] = c.Asset.Name;
        }

        var byFolder = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<int>();
        int moved = 0;
        foreach (TlClip c in all)
        {
            if (c.Type != ClipType.Text || c.Asset == null || c.LinkId is not int link || !sourceNames.TryGetValue(link, out string? name))
                continue;
            int id = c.Asset.Id;
            if (!seen.Add(id) || AssetFolders.FolderOf(id).Length > 0)
                continue;
            string folder = FolderFor(name);
            if (!byFolder.TryGetValue(folder, out List<int>? list))
                byFolder[folder] = list = [];
            list.Add(id);
            moved++;
        }

        Place(byFolder);
        return moved;
    }
}
