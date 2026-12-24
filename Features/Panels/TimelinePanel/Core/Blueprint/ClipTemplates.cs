using SparkyEdit.EffectsPanel;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace SparkyEdit.TimelinePanel.Core;

/// <summary>
/// Resolves and merges live <see cref="ClipType.Template"/> clip inheritance.
/// A template clip never renders on its own; other clips store <see cref="Clip.TemplateClipId"/> and inherit
/// its effects as a live base, with the child clip's own parameters and extra effects overriding/stacking on top.
/// </summary>
public static class ClipTemplates
{
    private sealed class CacheEntry
    {
        public int TemplateId;
        public ClipEffects? TemplateEffects;
        public ClipEffects? OwnEffects;
        public ClipEffects? Merged;
    }

    private sealed class TemplateTable
    {
        public int Version;
        public int TotalClips;
        public Dictionary<int, Clip> ById = [];
        public Dictionary<int, List<Clip>> ByAssetId = [];
        public List<Clip> Ordered = [];
        public List<Clip> Distinct = [];
    }

    private static readonly ConditionalWeakTable<Clip, CacheEntry> Cache = new();
    private static readonly ConditionalWeakTable<Timeline, TemplateTable> Tables = new();
    private static int _structureVersion;

    public static void NotifyStructureChanged() => Interlocked.Increment(ref _structureVersion);

    private static TemplateTable GetTable(Timeline tl)
    {
        int totalClips = 0;
        var tracks = tl.Tracks;
        for (int i = 0; i < tracks.Count; i++)
            totalClips += tracks[i].Clips.Count;

        int ver = Volatile.Read(ref _structureVersion);
        if (Tables.TryGetValue(tl, out TemplateTable? table) && table.Version == ver && table.TotalClips == totalClips)
            return table;

        var rebuilt = new TemplateTable { Version = ver, TotalClips = totalClips };
        for (int i = 0; i < tracks.Count; i++)
        {
            var clips = tracks[i].Clips;
            for (int j = 0; j < clips.Count; j++)
            {
                Clip c = clips[j];
                if (c.Type == ClipType.Template)
                {
                    rebuilt.ById[c.Id] = c;
                    rebuilt.Ordered.Add(c);
                }
            }
        }
        rebuilt.Ordered.Sort(static (a, b) =>
        {
            int cmp = a.Start.CompareTo(b.Start);
            return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
        });
        for (int i = 0; i < rebuilt.Ordered.Count; i++)
        {
            Clip c = rebuilt.Ordered[i];
            if (c.Asset is { } asset)
            {
                if (!rebuilt.ByAssetId.TryGetValue(asset.Id, out List<Clip>? pieces))
                {
                    rebuilt.ByAssetId[asset.Id] = pieces = [];
                    rebuilt.Distinct.Add(c);
                }
                pieces.Add(c);
            }
            else
            {
                rebuilt.Distinct.Add(c);
            }
        }
        Tables.AddOrUpdate(tl, rebuilt);
        return rebuilt;
    }

    public static bool CanUseTemplate(Clip clip) => clip.Type != ClipType.Template;

    public static bool IsAssetInTimeline(Timeline? timeline, SparkyEdit.AssetPanel.Asset asset)
    {
        if (timeline == null)
            return false;
        IReadOnlyList<Clip> templates = AllIn(timeline);
        for (int i = 0; i < templates.Count; i++)
        {
            if (ReferenceEquals(templates[i].Asset, asset))
                return true;
        }
        return false;
    }

    public static SparkyEdit.AssetPanel.TemplateAsset CreateUniqueCopy(SparkyEdit.AssetPanel.TemplateAsset source)
    {
        string raw = string.IsNullOrWhiteSpace(source.Name) ? "Template" : source.Name.Trim();
        string baseName = raw;
        int lastSpace = raw.LastIndexOf(' ');
        if (lastSpace > 0 && lastSpace + 1 < raw.Length && int.TryParse(raw.AsSpan(lastSpace + 1), out _))
            baseName = raw[..lastSpace].TrimEnd();
        if (string.IsNullOrEmpty(baseName))
            baseName = "Template";

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (SparkyEdit.AssetPanel.TemplateAsset existing in SparkyEdit.AssetPanel.Core.Instance.GetProjectItems().Templates)
        {
            if (!string.IsNullOrWhiteSpace(existing.Name))
                used.Add(existing.Name.Trim());
        }

        string name = baseName;
        for (int n = 2; used.Contains(name); n++)
            name = $"{baseName} {n}";

        var copy = new SparkyEdit.AssetPanel.TemplateAsset { Name = name };
        SparkyEdit.AssetPanel.Core.Instance.Add(copy);
        return copy;
    }

    public static Clip? ResolveById(Timeline? timeline, int templateClipId)
    {
        if (timeline == null)
            return null;
        return GetTable(timeline).ById.TryGetValue(templateClipId, out Clip? tpl) ? tpl : null;
    }

    public static Clip? Resolve(Clip clip, int? timelineFrame = null)
    {
        if (clip.Type == ClipType.Template || clip.TemplateClipId is not int tid || clip.Track?.Timeline is not { } tl)
            return null;

        TemplateTable table = GetTable(tl);
        if (!table.ById.TryGetValue(tid, out Clip? anchor))
            return null;

        int frame = timelineFrame ?? clip.Start;
        if (anchor.Asset is { } asset && table.ByAssetId.TryGetValue(asset.Id, out List<Clip>? pieces))
        {
            for (int i = 0; i < pieces.Count; i++)
            {
                Clip p = pieces[i];
                if (p.IsEnabled && p.Track is { IsEnabled: true } && frame >= p.Start && frame < p.End)
                    return p;
            }
            return null;
        }

        return anchor.IsEnabled && anchor.Track is { IsEnabled: true } && frame >= anchor.Start && frame < anchor.End ? anchor : null;
    }

    /// <summary>
    /// Splits a Template clip's effects at <paramref name="cutOffset"/> (frames from the clip's start):
    /// static parameters stay on both sides, keyframes before the cut stay on the left, and keyframes at/after
    /// the cut move to the right shifted by <c>-cutOffset</c>.
    /// </summary>
    public static (ClipEffects? Left, ClipEffects? Right) SplitEffectsAt(ClipEffects? effects, int cutOffset)
    {
        if (effects == null)
            return (null, null);

        var leftItems = new List<EffectInstance>(effects.Items.Count);
        var rightItems = new List<EffectInstance>(effects.Items.Count);
        for (int i = 0; i < effects.Items.Count; i++)
        {
            EffectInstance inst = effects.Items[i];
            var leftEntries = new List<ParamEntry>(inst.Entries.Count);
            var rightEntries = new List<ParamEntry>(inst.Entries.Count);

            for (int e = 0; e < inst.Entries.Count; e++)
            {
                ParamEntry pe = inst.Entries[e];
                if (pe.Track == null)
                {
                    leftEntries.Add(pe);
                    rightEntries.Add(pe);
                    continue;
                }

                var leftKeys = new List<Keyframe>();
                var rightKeys = new List<Keyframe>();
                for (int k = 0; k < pe.Track.Keys.Count; k++)
                {
                    Keyframe kf = pe.Track.Keys[k];
                    if (kf.Frame < cutOffset)
                        leftKeys.Add(kf);
                    else
                        rightKeys.Add(kf with { Frame = kf.Frame - cutOffset });
                }

                ParamValue atCut = pe.KeysOn ? pe.Track.EvaluateOr(cutOffset, pe.Static) : pe.Static;
                if (leftKeys.Count > 0)
                {
                    leftEntries.Add(pe with { Track = new KeyframeTrack(leftKeys) });
                }
                else
                {
                    ParamValue leftVal = pe.KeysOn ? pe.Track.EvaluateOr(Math.Max(0, cutOffset - 1), pe.Static) : pe.Static;
                    leftEntries.Add(new ParamEntry(pe.Key, leftVal, null, KeysOn: false));
                }

                if (rightKeys.Count > 0)
                    rightEntries.Add(new ParamEntry(pe.Key, atCut, new KeyframeTrack(rightKeys), pe.KeysOn));
                else
                    rightEntries.Add(new ParamEntry(pe.Key, atCut, null, KeysOn: false));
            }

            leftItems.Add(inst with { Entries = leftEntries });
            rightItems.Add(inst with { Entries = rightEntries });
        }

        return (ClipEffects.Create(leftItems), ClipEffects.Create(rightItems));
    }

    public static IReadOnlyList<Clip> AllIn(Timeline? timeline) =>
        timeline == null ? [] : GetTable(timeline).Ordered;

    /// <summary>One representative clip per unique Template asset on the timeline (split pieces are deduplicated).</summary>
    public static IReadOnlyList<Clip> DistinctIn(Timeline? timeline) =>
        timeline == null ? [] : GetTable(timeline).Distinct;

    public static bool EffectiveFxEnabled(Clip clip) => clip.FxEnabled;

    /// <summary>
    /// The effective effects of <paramref name="clip"/>: when it references a live template clip, the template provides the
    /// base layer and the clip's own effects layer/override on top. Memoized per clip so repeated frame renders allocate nothing.
    /// </summary>
    public static ClipEffects? EffectiveEffects(Clip clip, int? timelineFrame = null)
    {
        if (clip.Type == ClipType.Template || clip.TemplateClipId is null)
            return clip.Effects;

        Clip? tpl = Resolve(clip, timelineFrame);
        if (tpl == null)
            return clip.Effects;

        ClipEffects? tplEffects = tpl.FxEnabled ? tpl.Effects : null;
        ClipEffects? ownEffects = clip.Effects;
        if (tplEffects == null)
            return ownEffects;

        if (Cache.TryGetValue(clip, out CacheEntry? entry)
            && entry.TemplateId == tpl.Id
            && ReferenceEquals(entry.TemplateEffects, tplEffects)
            && ReferenceEquals(entry.OwnEffects, ownEffects))
        {
            return entry.Merged;
        }

        ClipEffects? merged = Merge(clip, tplEffects, ownEffects);
        Cache.AddOrUpdate(clip, new CacheEntry
        {
            TemplateId = tpl.Id,
            TemplateEffects = tplEffects,
            OwnEffects = ownEffects,
            Merged = merged,
        });
        return merged;
    }

    private static ClipEffects? Merge(Clip target, ClipEffects tplEffects, ClipEffects? ownEffects)
    {
        var merged = new List<EffectInstance>(tplEffects.Items.Count + (ownEffects?.Items.Count ?? 0));
        var usedMultiInstances = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);

        void TrackInstance(EffectRef r)
        {
            if (!usedMultiInstances.TryGetValue(r.DefId, out HashSet<int>? set))
                usedMultiInstances[r.DefId] = set = [];
            set.Add(r.Instance);
        }

        int NextFree(string defId)
        {
            if (!usedMultiInstances.TryGetValue(defId, out HashSet<int>? set))
                return 0;
            int id = 0;
            while (set.Contains(id))
                id++;
            return id;
        }

        // 1. Add compatible template effects (base layer)
        for (int i = 0; i < tplEffects.Items.Count; i++)
        {
            EffectInstance tplInst = tplEffects.Items[i];
            EffectDef? def = EffectRegistry.Find(tplInst.Ref.DefId);
            if (def == null)
                continue;

            if (def.IsApplied)
            {
                if (!def.AppliesToType(target.Type) || !EffectOperations.CanApply(target, def.Library))
                    continue;
            }
            else if (!def.AppliesToClip(target))
            {
                continue;
            }

            var entries = new List<ParamEntry>(tplInst.Entries.Count);
            for (int e = 0; e < tplInst.Entries.Count; e++)
            {
                ParamEntry pe = tplInst.Entries[e];
                if (EffectRegistry.FindParam(tplInst.Ref.DefId, pe.Key)?.AppliesToClip(target) == false)
                    continue;
                entries.Add(pe);
            }

            merged.Add(new EffectInstance(tplInst.Ref, tplInst.Enabled, entries));
            TrackInstance(tplInst.Ref);
        }

        // 2. Layer / stack target clip's own effects on top
        if (ownEffects != null)
        {
            for (int i = 0; i < ownEffects.Items.Count; i++)
            {
                EffectInstance ownInst = ownEffects.Items[i];
                EffectDef? def = EffectRegistry.Find(ownInst.Ref.DefId);
                if (def == null)
                {
                    merged.Add(ownInst);
                    continue;
                }

                bool multiInstance = def.IsApplied && (def.Library is { SingleInstance: false } || ownInst.Ref.DefId == SparkyEdit.RotoPanel.RotoMask.DefId);

                int matchIndex = -1;
                if (!def.IsApplied)
                {
                    for (int m = 0; m < merged.Count; m++)
                    {
                        if (merged[m].Ref == ownInst.Ref)
                        {
                            matchIndex = m;
                            break;
                        }
                    }
                }
                else if (!multiInstance)
                {
                    for (int m = 0; m < merged.Count; m++)
                    {
                        if (string.Equals(merged[m].Ref.DefId, ownInst.Ref.DefId, StringComparison.Ordinal))
                        {
                            matchIndex = m;
                            break;
                        }
                    }
                }

                if (matchIndex >= 0)
                {
                    EffectInstance baseInst = merged[matchIndex];
                    var entryMap = new Dictionary<string, ParamEntry>(baseInst.Entries.Count + ownInst.Entries.Count, StringComparer.Ordinal);
                    for (int e = 0; e < baseInst.Entries.Count; e++)
                        entryMap[baseInst.Entries[e].Key] = baseInst.Entries[e];
                    for (int e = 0; e < ownInst.Entries.Count; e++)
                        entryMap[ownInst.Entries[e].Key] = ownInst.Entries[e];

                    // For built-in effects (Transform/Opacity/Volume), keep enabled if either side is on so additive composition
                    // still runs the active side (ParamCore checks each side's IsEnabled separately).
                    bool enabled = def.IsApplied ? (ownInst.Enabled && baseInst.Enabled) : (ownInst.Enabled || baseInst.Enabled);
                    merged[matchIndex] = new EffectInstance(baseInst.Ref, enabled, [.. entryMap.Values]);
                }
                else if (multiInstance && usedMultiInstances.TryGetValue(ownInst.Ref.DefId, out HashSet<int>? set) && set.Contains(ownInst.Ref.Instance))
                {
                    EffectRef shifted = new(ownInst.Ref.DefId, NextFree(ownInst.Ref.DefId));
                    merged.Add(ownInst with { Ref = shifted });
                    TrackInstance(shifted);
                }
                else
                {
                    merged.Add(ownInst);
                    TrackInstance(ownInst.Ref);
                }
            }
        }

        return ClipEffects.Create(merged);
    }
}
