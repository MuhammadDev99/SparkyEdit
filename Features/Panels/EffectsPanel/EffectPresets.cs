namespace SparkyEdit.EffectsPanel;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

public sealed record EffectPresetKey(int Frame, ParamValue Value, Interpolation Out);

public sealed record EffectPresetParam(string Key, ParamValue Value, IReadOnlyList<EffectPresetKey> Keys);

public sealed record EffectPresetEntry(string DefId, IReadOnlyList<EffectPresetParam> Params);

/// <summary>
/// Loads, saves, and applies saved multi-effect presets (<c>*.sppreset</c> in <c>Effects/Presets</c> and <c>%AppData%/SparkyEdit/Presets</c>).
/// Applying a preset drops all of its effects (with values and keyframes) inside a single <see cref="ChangeTracker.Track"/> undo step.
/// </summary>
public static class EffectPresetLibrary
{
    public static string BuiltInFolder => Path.Combine(AppContext.BaseDirectory, "Effects", "Presets");

    public static string UserFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SparkyEdit", "Presets");

    /// <summary>Loads all built-in and user <c>.sppreset</c> files into <see cref="ShaderEffectDefinition"/> entries under category <c>Presets</c>.</summary>
    public static IReadOnlyList<ShaderEffectDefinition> LoadAll()
    {
        var list = new List<ShaderEffectDefinition>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string folder in new[] { BuiltInFolder, UserFolder })
        {
            if (!Directory.Exists(folder))
                continue;
            foreach (string file in Directory.EnumerateFiles(folder, "*.sppreset", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    ShaderEffectDefinition? def = ParseFile(file);
                    if (def != null && seen.Add(def.Id))
                        list.Add(def);
                }
                catch (Exception ex)
                {
                    SparkyLogger.Log($"Preset '{file}' skipped: {ex.Message}", "Effects");
                }
            }
        }
        return list;
    }

    private static ShaderEffectDefinition? ParseFile(string file)
    {
        JObject o = JObject.Parse(File.ReadAllText(file, Encoding.UTF8));
        string? id = ((string?)o["id"])?.Trim();
        string? name = ((string?)o["name"])?.Trim();
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name))
            return null;

        string desc = ((string?)o["description"])?.Trim() ?? "Saved multi-effect preset.";
        var entries = new List<EffectPresetEntry>();
        if (o["effects"] is JArray arr)
        {
            foreach (JToken tok in arr)
            {
                if (tok is not JObject eo)
                    continue;
                string? defId = ((string?)eo["id"])?.Trim();
                if (string.IsNullOrEmpty(defId))
                    continue;
                if (!defId.StartsWith(ShaderEffectDefinition.IdPrefix, StringComparison.Ordinal))
                    defId = ShaderEffectDefinition.IdPrefix + defId;

                var pList = new List<EffectPresetParam>();
                if (eo["params"] is JArray pa)
                {
                    foreach (JToken pt in pa)
                    {
                        if (pt is not JObject po)
                            continue;
                        string? pKey = ((string?)po["key"])?.Trim();
                        if (string.IsNullOrEmpty(pKey))
                            continue;
                        ParamValue val = ReadParamValue(po["value"]);
                        var kList = new List<EffectPresetKey>();
                        if (po["keys"] is JArray ka)
                        {
                            foreach (JToken kt in ka)
                            {
                                if (kt is not JObject ko)
                                    continue;
                                int f = (int?)ko["frame"] ?? 0;
                                ParamValue kv = ReadParamValue(ko["value"]);
                                string interpStr = ((string?)ko["out"]) ?? "Linear";
                                if (!Enum.TryParse(interpStr, true, out Interpolation interp))
                                    interp = Interpolation.Linear;
                                kList.Add(new EffectPresetKey(f, kv, interp));
                            }
                        }
                        pList.Add(new EffectPresetParam(pKey, val, kList));
                    }
                }
                entries.Add(new EffectPresetEntry(defId, pList));
            }
        }
        if (entries.Count == 0)
            return null;

        return new ShaderEffectDefinition
        {
            Id = "preset." + id,
            Name = name,
            Description = desc,
            Category = "Presets",
            Shader = "float4 Effect(EffectInput e) { return e.color; }",
            IsPreset = true,
            PresetEntries = entries,
            SourcePath = file,
        };
    }

    private static ParamValue ReadParamValue(JToken? tok)
    {
        if (tok is JArray a && a.Count > 0)
        {
            double x = (double?)a[0] ?? 0.0;
            double y = a.Count > 1 ? ((double?)a[1] ?? 0.0) : 0.0;
            double z = a.Count > 2 ? ((double?)a[2] ?? 0.0) : 0.0;
            double w = a.Count > 3 ? ((double?)a[3] ?? 0.0) : 0.0;
            return new ParamValue(x, y, z, w);
        }
        if (tok != null && tok.Type is JTokenType.Float or JTokenType.Integer)
            return new ParamValue((double)tok);
        return default;
    }

    /// <summary>Saves all applied effects (<c>fx.*</c>) on <paramref name="clip"/> to <see cref="UserFolder"/> and registers the preset in <see cref="EffectLibrary"/>.</summary>
    public static string? SaveFromClip(TlClip clip, string name, string description = "")
    {
        if (clip.Effects == null)
            return null;

        var entries = new List<EffectPresetEntry>();
        var fxJson = new JArray();

        foreach (EffectInstance inst in clip.Effects.Items)
        {
            if (!inst.Enabled || !inst.Ref.DefId.StartsWith(ShaderEffectDefinition.IdPrefix, StringComparison.Ordinal))
                continue;

            var pRecords = new List<EffectPresetParam>();
            var pArray = new JArray();
            foreach (ParamEntry pe in inst.Entries)
            {
                var kRecords = new List<EffectPresetKey>();
                var kArray = new JArray();
                if (pe.KeysOn && pe.Track is { Keys.Count: > 0 } track)
                {
                    foreach (Keyframe k in track.Keys)
                    {
                        kRecords.Add(new EffectPresetKey(k.Frame, k.Value, k.Out));
                        kArray.Add(new JObject
                        {
                            ["frame"] = k.Frame,
                            ["value"] = new JArray(k.Value.X, k.Value.Y, k.Value.Z, k.Value.W),
                            ["out"] = k.Out.ToString(),
                        });
                    }
                }
                pRecords.Add(new EffectPresetParam(pe.Key, pe.Static, kRecords));
                var po = new JObject
                {
                    ["key"] = pe.Key,
                    ["value"] = new JArray(pe.Static.X, pe.Static.Y, pe.Static.Z, pe.Static.W),
                };
                if (kArray.Count > 0)
                    po["keys"] = kArray;
                pArray.Add(po);
            }
            entries.Add(new EffectPresetEntry(inst.Ref.DefId, pRecords));
            fxJson.Add(new JObject
            {
                ["id"] = inst.Ref.DefId,
                ["params"] = pArray,
            });
        }

        if (entries.Count == 0)
            return null;

        string cleanName = string.IsNullOrWhiteSpace(name) ? "Custom Preset" : name.Trim();
        string slug = new string(cleanName.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray()).Trim('_');
        if (string.IsNullOrEmpty(slug))
            slug = "preset_" + DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        Directory.CreateDirectory(UserFolder);
        string path = Path.Combine(UserFolder, slug + ".sppreset");
        string desc = string.IsNullOrWhiteSpace(description) ? $"Saved effect stack ({entries.Count} effects)." : description.Trim();

        var root = new JObject
        {
            ["id"] = slug,
            ["name"] = cleanName,
            ["description"] = desc,
            ["effects"] = fxJson,
        };
        File.WriteAllText(path, root.ToString(Formatting.Indented), new UTF8Encoding(false));

        EffectLibrary.RegisterPreset(new ShaderEffectDefinition
        {
            Id = "preset." + slug,
            Name = cleanName,
            Description = desc,
            Category = "Presets",
            Shader = "float4 Effect(EffectInput e) { return e.color; }",
            IsPreset = true,
            PresetEntries = entries,
            SourcePath = path,
        });
        return path;
    }

    /// <summary>Applies all effects in <paramref name="preset"/> to <paramref name="clips"/> inside a single undo step.</summary>
    public static int ApplyToClips(IReadOnlyList<TlClip> clips, ShaderEffectDefinition preset)
    {
        if (preset.PresetEntries.Count == 0 || clips.Count == 0)
            return 0;

        using var _ = ChangeTracker.Track(label: "Apply Preset: " + preset.Name);
        int applied = 0;

        for (int ci = 0; ci < clips.Count; ci++)
        {
            TlClip clip = clips[ci];
            if (clip.Track == null || clip.Track.IsLocked)
                continue;

            foreach (EffectPresetEntry entry in preset.PresetEntries)
            {
                ShaderEffectDefinition? fxDef = EffectLibrary.Find(entry.DefId);
                if (fxDef == null || EffectLibrary.IsFull(clip, fxDef))
                    continue;

                var fxRef = new EffectRef(entry.DefId);
                if (!ClipEffects.HasEffect(clip.Effects, entry.DefId))
                {
                    clip.Effects = ClipEffects.WithEffect(clip.Effects, fxRef);
                    applied++;
                }

                foreach (EffectPresetParam p in entry.Params)
                {
                    if (p.Keys.Count > 0)
                    {
                        var kfs = new List<Keyframe>(p.Keys.Count);
                        foreach (EffectPresetKey k in p.Keys)
                            kfs.Add(new Keyframe(k.Frame, k.Value, k.Out));
                        clip.Effects = ClipEffects.WithKeysInserted(clip.Effects, fxRef, p.Key, kfs);
                    }
                    else
                    {
                        clip.Effects = ClipEffects.WithValue(clip.Effects, fxRef, p.Key, p.Value, Components.All, 0, Interpolation.Linear);
                    }
                }
            }
        }
        return applied;
    }
}
