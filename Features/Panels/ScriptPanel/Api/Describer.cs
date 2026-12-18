namespace SparkyEdit.ScriptPanel.Api;

using SparkyEdit.AssetPanel;
using SparkyEdit.EffectsPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TextEffectsPanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TransitionsPanel;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;
using TlTrack = global::SparkyEdit.TimelinePanel.Core.Track;

/// <summary>
/// Text for the AI: <see cref="Project"/> is "what is in the project right now", <see cref="Catalog"/> is "what exists that I can use".
/// Everything is generated from the real libraries, so effects / transitions added as files show up without touching the scripting code. UI thread only.
/// </summary>
internal static class Describer
{
    private const int MaxClips = 400;

    private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    // ---------------------------------------------------------------- the project

    public static string Project()
    {
        var timeline = TimelineEditor.Timeline.GetActive();
        double fps = ApiUtil.Fps();
        var sb = new StringBuilder();

        int last = 0;
        foreach (TlClip c in timeline.Clips)
            last = Math.Max(last, c.End);

        sb.AppendLine($"TIMELINE \"{timeline.Name}\": {timeline.Width}x{timeline.Height}, {F(fps)} fps, length {F(last / fps)}s, playhead {F(timeline.PlayheadPosition / fps)}s, {timeline.Tracks.Count} tracks, {timeline.ClipCount} clips");
        if (timeline.WorkAreaIn.HasValue || timeline.WorkAreaOut.HasValue)
            sb.AppendLine($"Work area: {F((timeline.WorkAreaIn ?? 0) / fps)}s to {F((timeline.WorkAreaOut ?? last) / fps)}s");

        sb.AppendLine();
        sb.AppendLine("TRACKS (0 = bottom; higher tracks draw on top) and CLIPS");
        int shown = 0;
        foreach (TlTrack track in timeline.Tracks)
        {
            string flags = (track.IsEnabled ? string.Empty : " DISABLED") + (track.IsLocked ? " LOCKED" : string.Empty);
            if (track.Clips.Count == 0 && flags.Length == 0)
                continue;

            sb.AppendLine($"Track {track.Index}{flags}: {track.Clips.Count} clip(s)");
            foreach (TlClip clip in track.Clips.OrderBy(c => c.Start))
            {
                if (++shown > MaxClips)
                    break;
                DescribeClip(sb, clip, fps);
            }
        }
        if (shown > MaxClips)
            sb.AppendLine($"... only the first {MaxClips} clips are listed.");
        if (shown == 0)
            sb.AppendLine("(the timeline is empty)");

        var transitions = TimelineEditor.Transitions.GetAll();
        if (transitions.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("TRANSITIONS");
            foreach (Transition t in transitions)
            {
                string look = t.Asset is TransitionAsset a ? TransitionLibrary.Resolve(a)?.Name ?? TransitionLibrary.IdOf(a) : t.Asset.Name;
                string where = t.Type switch
                {
                    TransitionType.Between => $"between clip #{t.ClipLeft?.Id} and #{t.ClipRight?.Id}",
                    TransitionType.Head => $"on the start of clip #{t.ClipRight?.Id}",
                    _ => $"on the end of clip #{t.ClipLeft?.Id}",
                };
                sb.AppendLine($"- {look} {where}, {F(t.Start / fps)}s to {F(t.End / fps)}s (track {t.Track?.Index})");
            }
        }

        var markers = TimelineEditor.Markers.GetAll();
        if (markers.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("MARKERS");
            foreach (Marker m in markers)
                sb.AppendLine($"- {F(m.Start / fps)}s \"{m.Name}\" ({m.Color})");
        }

        sb.AppendLine();
        sb.AppendLine("ASSETS (the asset panel)");
        List<Asset> pool = AssetsApi.Pool();
        if (pool.Count == 0)
            sb.AppendLine("(no assets yet: use Sparky.Assets.Import(path))");
        foreach (Asset a in pool.OrderBy(a => AssetHandle.Kind(a)).ThenBy(a => a.Name))
        {
            var h = new AssetHandle(a);
            string size = h.Width > 0 ? $" {h.Width}x{h.Height}" : string.Empty;
            string dur = h.Duration > 0 ? $" {F(h.Duration)}s" : string.Empty;
            string audio = h.HasAudio ? " +audio" : string.Empty;
            string text = a is TextAsset t ? $" \"{Clip(t.Text, 40)}\"" : string.Empty;
            sb.AppendLine($"- {h.Type} \"{a.Name}\"{size}{dur}{audio}{text}");
        }

        List<SharedTransformAsset> groups = SharedTransformsApi.Pool();
        if (groups.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("SHARED TRANSFORMS (clips that move as one: Sparky.SharedTransforms)");
            foreach (SharedTransformAsset g in groups.OrderBy(g => g.Name))
                sb.AppendLine($"- \"{g.Name}\": clips {(SharedTransforms.MembersOf(g) is { Count: > 0 } members ? string.Join(", ", members.Select(c => "#" + c.Id)) : "(none)")}");
        }

        return sb.ToString();
    }

    private static void DescribeClip(StringBuilder sb, TlClip clip, double fps)
    {
        string name = clip.Asset?.Name ?? string.Empty;
        var parts = new List<string>
        {
            $"#{clip.Id} {clip.Type} \"{Clip(name, 40)}\" {F(clip.Start / fps)}s-{F(clip.End / fps)}s (len {F(clip.Duration / fps)}s)",
        };
        if (clip.Type is ClipType.Video or ClipType.Audio)
            parts.Add($"source from {F(clip.SourceIn / fps)}s");
        if (clip.Speed != 1.0)
            parts.Add($"speed {F(clip.Speed)}x");
        if (clip.IsReversed)
            parts.Add("reversed");
        if (!clip.IsEnabled)
            parts.Add("DISABLED");
        if (clip.LinkId is int link)
            parts.Add($"linked:{link}");
        if (clip.Asset is TextAsset text)
            parts.Add($"text \"{Clip(text.Text.Replace("\n", "\\n"), 60)}\"");
        ModelSkeleton? skeleton = EffectRegistry.SkeletonOf(clip);
        if (skeleton is { Count: > 0 })
            parts.Add($"rigged:{skeleton.Count} bones");

        sb.AppendLine("  " + string.Join(" | ", parts));

        if (clip.Effects != null)
        {
            foreach (EffectInstance inst in clip.Effects.Items)
            {
                string line = DescribeEffect(inst, fps, skeleton);
                if (line.Length > 0)
                    sb.AppendLine("      " + line);
            }
        }
    }

    private static string DescribeEffect(EffectInstance inst, double fps, ModelSkeleton? skeleton)
    {
        EffectDef? def = EffectRegistry.Find(inst.Ref.DefId);
        string name = def?.Name ?? inst.Ref.DefId;
        bool isPose = inst.Ref.DefId == EffectRegistry.Pose.Id && skeleton != null;
        var items = new List<string>();
        foreach (ParamEntry e in inst.Entries)
        {
            ParamDef? p = def?.FindParam(e.Key);
            if (p == null)
                continue;
            string label = e.Key;
            if (isPose && e.Key.Length > 1 && e.Key[0] == 'b'
                && int.TryParse(e.Key.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int bi)
                && (uint)bi < (uint)skeleton!.Count)
                label = $"{e.Key} ({skeleton.Names[bi]})";

            if (e.Track != null && e.KeysOn && e.Track.Keys.Count > 0)
                items.Add($"{label}: " + string.Join(" -> ", e.Track.Keys.Select(k => $"{F(k.Frame / fps)}s={Value(p, k.Value)}")));
            else
                items.Add($"{label}={Value(p, e.Static)}");
        }

        string head = inst.Enabled ? name : name + " (OFF)";
        if (items.Count == 0)
            return def is { IsApplied: true } ? head + " (defaults)" : string.Empty;
        return $"{head}: " + string.Join("; ", items) + "   [keyframe times are seconds from the clip start]";
    }

    private static string Value(ParamDef p, ParamValue v)
    {
        switch (p.Kind)
        {
            case ParamKind.Bool:
                return v.X != 0 ? "true" : "false";
            case ParamKind.Choice:
            {
                int i = (int)Math.Round(v.X);
                return p.Choices != null && i >= 0 && i < p.Choices.Count ? "\"" + p.Choices[i] + "\"" : i.ToString(CultureInfo.InvariantCulture);
            }
            case ParamKind.Color:
                return ApiUtil.LinearToHex(v.X, v.Y, v.Z) + (v.W < 0.999 ? $" a={F(v.W)}" : string.Empty);
            case ParamKind.Vector2:
                return $"({F(v.X)}, {F(v.Y)})";
            case ParamKind.Vector3:
                return $"({F(v.X)}, {F(v.Y)}, {F(v.Z)})";
            default:
                return F(v.X) + p.Unit;
        }
    }

    // ---------------------------------------------------------------- what exists

    public static string Catalog()
    {
        var sb = new StringBuilder();

        sb.AppendLine("BUILT-IN EFFECTS (on every clip they apply to; use clip.Effect(\"id\"))");
        foreach (EffectDef def in EffectRegistry.All)
            DescribeDef(sb, def);

        IReadOnlyList<ShaderEffectDefinition> shaders = EffectLibrary.All;
        sb.AppendLine();
        sb.AppendLine($"SHADER EFFECTS (Effects panel; they work on Video, Image and Text clips, at most {ShaderEffectDefinition.MaxChain} per clip; they are put on the clip the first time you set something on them)");
        foreach (ShaderEffectDefinition s in shaders)
        {
            sb.AppendLine($"- {s.Id} \"{s.Name}\" [{s.Category}]" + (s.Description.Length > 0 ? " - " + s.Description : string.Empty));
            foreach (ParamDef p in s.Def.Params)
                sb.AppendLine("    " + DescribeParam(p));
        }

        sb.AppendLine();
        sb.AppendLine($"AUDIO EFFECTS (Effects panel, Audio side; they work on Audio clips (and last the whole clip) and on Adjustment layers (they work on every audio clip on the tracks below, while the layer lasts), at most {ShaderEffectDefinition.MaxAudioChain} per clip; put on the clip the first time you set something on them. Volume above is the clip's level)");
        foreach (ShaderEffectDefinition s in EffectLibrary.AudioAll)
        {
            sb.AppendLine($"- {s.Id} \"{s.Name}\" [{s.Category}]" + (s.Description.Length > 0 ? " - " + s.Description : string.Empty));
            foreach (ParamDef p in s.Def.Params)
                sb.AppendLine("    " + DescribeParam(p));
        }

        sb.AppendLine();
        sb.AppendLine("TRANSITIONS (Sparky.Transitions.Between / In / Out; the parameters can be changed with transition.Set(name, value))");
        foreach (TransitionDefinition t in TransitionLibrary.All)
        {
            string prm = t.Params.Count == 0 ? string.Empty : "  params: " + string.Join(", ", t.Params.Select(DescribeTransitionParam));
            sb.AppendLine($"- {t.Id} \"{t.Name}\" [{t.Category}]{(t.IsAudio ? " AUDIO clips only" : string.Empty)}{(t.Description.Length > 0 ? " - " + t.Description : string.Empty)}{prm}");
        }

        sb.AppendLine();
        sb.AppendLine("TEXT PRESETS (Sparky.Effects.ApplyTextPreset for looks and emphasis; Sparky.Transitions.TextIn / TextOut for the ones marked [transition])");
        foreach (IGrouping<string, TextEffectPreset> group in TextEffectLibrary.All.GroupBy(p => p.Category))
            sb.AppendLine($"- {group.Key}: " + string.Join(", ", group.Select(p => p.IsTransition ? p.Name + " [transition]" : p.Name)));

        sb.AppendLine();
        sb.AppendLine("PARTICLE PRESETS (Sparky.Timeline.AddParticle): " + string.Join(", ", SparkyEdit.PlaybackPipeline.SceneComposition.ParticleLibrary.All.Select(p => p.Id)));
        sb.AppendLine("3D SHAPES (Sparky.Timeline.AddShape): " + string.Join(", ", Enum.GetNames<PrimitiveShape>()));
        sb.AppendLine("MARKER COLOURS: " + string.Join(", ", Enum.GetNames<LabelColor>()));

        IReadOnlyList<string> fonts = TextFonts.Names;
        sb.AppendLine($"FONTS (AddText font: \"...\"; {fonts.Count} installed): " + ApiUtil.List(fonts, 40));

        return sb.ToString();
    }

    private static void DescribeDef(StringBuilder sb, EffectDef def)
    {
        if (def.Id == EffectRegistry.Pose.Id)
        {
            sb.AppendLine($"- {def.Id} \"{def.Name}\" applies to: {string.Join(", ", def.AppliesTo)} - Per-bone rotation (x, y, z degrees around each bone's rest axes, up to {ModelSkeleton.MaxPosable} bones). Address bones by bone name (see get_skeleton / clip.Bones) or \"b0\"..\"b{ModelSkeleton.MaxPosable - 1}\".");
            return;
        }
        sb.AppendLine($"- {def.Id} \"{def.Name}\" applies to: {string.Join(", ", def.AppliesTo)}" + (def.Description.Length > 0 ? " - " + def.Description : string.Empty));
        foreach (ParamDef p in def.Params)
            sb.AppendLine("    " + DescribeParam(p));
    }

    private static string DescribeParam(ParamDef p)
    {
        string kind = p.Kind switch
        {
            ParamKind.Number => "number",
            ParamKind.Vector2 => "x,y",
            ParamKind.Vector3 => "x,y,z",
            ParamKind.Color => "colour \"#RRGGBB\"",
            ParamKind.Bool => "true/false",
            _ => "choice",
        };

        string def = Value(p, p.Default);
        string range = (p.Kind is ParamKind.Number or ParamKind.Vector2 or ParamKind.Vector3) && double.IsFinite(p.Min) && double.IsFinite(p.Max) && Math.Abs(p.Max) < 1e5 && Math.Abs(p.Min) < 1e5
            ? $", range {F(p.Min)}..{F(p.Max)}"
            : string.Empty;
        string choices = p.Choices is { Count: > 0 } ? ", choices: " + string.Join(" / ", p.Choices.Take(24)) + (p.Choices.Count > 24 ? " / ..." : string.Empty) : string.Empty;
        string anim = p.Animatable ? string.Empty : ", not animatable (use Set, not Key)";
        string only = p.AppliesTo is { Count: > 0 } ? $", only on {string.Join("/", p.AppliesTo)}" : string.Empty;
        return $"{p.Key} ({p.Label}): {kind}, default {def}{range}{choices}{anim}{only}";
    }

    private static string DescribeTransitionParam(TransitionParam p)
    {
        string extra = p.Choices is { Count: > 0 } ? " [" + string.Join("/", p.Choices) + "]" : $" {F(p.Min)}..{F(p.Max)}";
        return $"{p.Name}{extra} (default {F(p.Default)})";
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "...";
}
