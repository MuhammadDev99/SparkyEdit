namespace SparkyEdit.AssetPanel;

using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

/// <summary>
/// How a particle clip looks at one frame. The look of an emitter (shape, rate, wind, colours ...) is the Particles effect of the CLIP, keyframable like any effect
/// (the structural settings - emitter, rate, lifetime, seed, quality - are plain values: changing them mid-clip would make the whole plume jump). The emitter asset is only the
/// white picture the clips share, so two clips of the same asset can look completely different, and the clip's Transform, Opacity, 2D / 3D, effects and transitions work on it like on any picture.
/// A parameter that is not stored is at its default, and the defaults ARE <see cref="ParticleSettings"/>' defaults (see <see cref="EffectRegistry.Particles"/>), so a clip with no Particles effect is plain smoke.
/// </summary>
public static class ParticleStyling
{
    // The styled copy last handed out for each clip: the same look at the next call gives the SAME object back (the viewers ask many times a second). Weak, so a deleted clip takes its copy with it.
    private static readonly ConditionalWeakTable<Clip, ImageAsset> s_last = new();

    /// <summary>A 0xRRGGBB colour as a colour parameter (linear light, R G B A).</summary>
    public static ParamValue ColorParam(int rgb) => TextStyling.FromSrgb(0xFF000000u | (uint)(rgb & 0xFFFFFF));

    private static int ColorOf(ParamValue linear) => (int)(TextStyling.ToSrgb(linear) & 0xFFFFFFu);

    /// <summary>Every setting of an emitter as (key of the Particles effect, value). The keys are part of the file format (see <see cref="EffectRegistry.Particles"/>): never rename, only add.</summary>
    public static (string Key, ParamValue Value)[] ValuesOf(ParticleSettings s) =>
    [
        ("shape", new ParamValue((int)s.Shape)),
        ("emitX", new ParamValue(s.EmitX)),
        ("emitY", new ParamValue(s.EmitY)),
        ("emitWidth", new ParamValue(s.EmitWidth)),
        ("emitHeight", new ParamValue(s.EmitHeight)),
        ("emitDepth", new ParamValue(s.EmitDepth)),
        ("emitTopWidth", new ParamValue(s.EmitTopWidth)),
        ("fill", new ParamValue((int)s.Fill)),
        ("launch", new ParamValue((int)s.Launch)),
        ("confineToBox", ParamValue.Of(s.ConfineToBox)),
        ("density", new ParamValue(s.Density)),
        ("rateFollows", ParamValue.Of(s.RateFollowsEmitter)),
        ("rateRef", new ParamValue(s.RateReference)),
        ("rateRefKind", new ParamValue(s.RateReferenceKind)),
        (ParticleQuick.TemplateParamKey, new ParamValue(ParticleQuick.TemplateId(s.Template))),
        ("scale", new ParamValue(s.Scale)),
        ("rate", new ParamValue(s.Rate)),
        ("prewarm", new ParamValue(s.Prewarm)),
        ("seed", new ParamValue(s.Seed)),
        ("maxParticles", new ParamValue(s.MaxParticles)),
        ("lifetime", new ParamValue(s.Lifetime)),
        ("lifetimeVariation", new ParamValue(s.LifetimeVariation)),
        ("direction", new ParamValue(s.Direction)),
        ("spread", new ParamValue(s.Spread)),
        ("speed", new ParamValue(s.Speed)),
        ("speedVariation", new ParamValue(s.SpeedVariation)),
        ("buoyancy", new ParamValue(s.Buoyancy)),
        ("wind", new ParamValue(s.Wind)),
        ("drag", new ParamValue(s.Drag)),
        ("turbulence", new ParamValue(s.Turbulence)),
        ("turbulenceScale", new ParamValue(s.TurbulenceScale)),
        ("turbulenceSpeed", new ParamValue(s.TurbulenceSpeed)),
        ("sizeStart", new ParamValue(s.SizeStart)),
        ("sizeEnd", new ParamValue(s.SizeEnd)),
        ("sizeVariation", new ParamValue(s.SizeVariation)),
        ("alpha", new ParamValue(s.Opacity)),
        ("fadeIn", new ParamValue(s.FadeIn)),
        ("fadeOut", new ParamValue(s.FadeOut)),
        ("colorStart", ColorParam(s.ColorStart)),
        ("colorEnd", ColorParam(s.ColorEnd)),
        ("spin", new ParamValue(s.Spin)),
        ("softness", new ParamValue(s.Softness)),
        ("wispiness", new ParamValue(s.Wispiness)),
        ("additive", ParamValue.Of(s.Additive)),
        ("quality", new ParamValue(s.Quality)),
        ("sheetColumns", new ParamValue(s.SheetColumns)),
        ("sheetRows", new ParamValue(s.SheetRows)),
        ("sheetFrames", new ParamValue(s.SheetFrames)),
        ("sheetMode", new ParamValue((int)s.SheetMode)),
        ("sheetCycles", new ParamValue(s.SheetCycles)),
        ("sheetFps", new ParamValue(s.SheetFps)),
        ("startRotation", new ParamValue(s.StartRotation)),
        ("startRotationVariation", new ParamValue(s.StartRotationVariation)),
        ("alignToMotion", ParamValue.Of(s.AlignToMotion)),
        ("stretch", new ParamValue(s.Stretch)),
        ("sizeCurve", new ParamValue((int)s.SizeCurve)),
        ("useColorMid", ParamValue.Of(s.UseColorMid)),
        ("colorMid", ColorParam(s.ColorMid)),
        ("colorMidPosition", new ParamValue(s.ColorMidPosition * 100.0)),   // shown in percent
        ("continuous", ParamValue.Of(s.Continuous)),
        ("burstCount", new ParamValue(s.BurstCount)),
        ("burstTime", new ParamValue(s.BurstTime)),
        ("burstInterval", new ParamValue(s.BurstInterval)),
        ("burstRepeats", new ParamValue(s.BurstRepeats)),
        // every old quick slider goes back to "as the template was made" (the template sections are cleared by ApplyPreset)
        .. ParticleQuick.All.Select(static q => (q.ParamKey, new ParamValue(q.Default))),
    ];

    /// <summary>The settings the numbers of a Particles effect say, plus <paramref name="texture"/>: the picture is not a number, it belongs to the emitter asset (see <see cref="TextureOf"/>).</summary>
    private static ParticleSettings FromValues(Func<string, ParamValue> v, string? texture)
    {
        ParticleSettings s = new()
        {
            Shape = (ParticleEmitterShape)Math.Clamp((int)Math.Round(v("shape").X), 0, 7),
            EmitX = v("emitX").X,
            EmitY = v("emitY").X,
            EmitWidth = v("emitWidth").X,
            EmitHeight = v("emitHeight").X,
            EmitDepth = v("emitDepth").X,
            EmitTopWidth = v("emitTopWidth").X,
            Fill = (ParticleFill)Math.Clamp((int)Math.Round(v("fill").X), 0, 1),
            Launch = (ParticleLaunch)Math.Clamp((int)Math.Round(v("launch").X), 0, 2),
            ConfineToBox = v("confineToBox").AsBool,
            Density = v("density").X,
            RateFollowsEmitter = v("rateFollows").AsBool,
            RateReference = v("rateRef").X,
            RateReferenceKind = (int)Math.Round(v("rateRefKind").X),
            Scale = v("scale").X,
            Rate = v("rate").X,
            Prewarm = v("prewarm").X,
            Seed = (int)Math.Round(v("seed").X),
            MaxParticles = (int)Math.Round(v("maxParticles").X),
            Lifetime = v("lifetime").X,
            LifetimeVariation = v("lifetimeVariation").X,
            Direction = v("direction").X,
            Spread = v("spread").X,
            Speed = v("speed").X,
            SpeedVariation = v("speedVariation").X,
            Buoyancy = v("buoyancy").X,
            Wind = v("wind").X,
            Drag = v("drag").X,
            Turbulence = v("turbulence").X,
            TurbulenceScale = v("turbulenceScale").X,
            TurbulenceSpeed = v("turbulenceSpeed").X,
            SizeStart = v("sizeStart").X,
            SizeEnd = v("sizeEnd").X,
            SizeVariation = v("sizeVariation").X,
            Opacity = v("alpha").X,
            FadeIn = v("fadeIn").X,
            FadeOut = v("fadeOut").X,
            ColorStart = ColorOf(v("colorStart")),
            ColorEnd = ColorOf(v("colorEnd")),
            Spin = v("spin").X,
            Softness = v("softness").X,
            Wispiness = v("wispiness").X,
            Additive = v("additive").AsBool,
            Quality = (int)Math.Round(v("quality").X),
            Texture = texture,
            SheetColumns = (int)Math.Round(v("sheetColumns").X),
            SheetRows = (int)Math.Round(v("sheetRows").X),
            SheetFrames = (int)Math.Round(v("sheetFrames").X),
            SheetMode = (ParticleSheetMode)Math.Clamp((int)Math.Round(v("sheetMode").X), 0, 3),
            SheetCycles = v("sheetCycles").X,
            SheetFps = v("sheetFps").X,
            StartRotation = v("startRotation").X,
            StartRotationVariation = v("startRotationVariation").X,
            AlignToMotion = v("alignToMotion").AsBool,
            Stretch = v("stretch").X,
            SizeCurve = (ParticleSizeCurve)Math.Clamp((int)Math.Round(v("sizeCurve").X), 0, 3),
            UseColorMid = v("useColorMid").AsBool,
            ColorMid = ColorOf(v("colorMid")),
            ColorMidPosition = v("colorMidPosition").X / 100.0,
            Continuous = v("continuous").AsBool,
            BurstCount = (int)Math.Round(v("burstCount").X),
            BurstTime = v("burstTime").X,
            BurstInterval = v("burstInterval").X,
            BurstRepeats = (int)Math.Round(v("burstRepeats").X),
        };
        return s.Sanitized();
    }

    /// <summary>The picture the emitter asset is drawn with (null = the round puff). It lives on the asset, next to the look it started from; see <see cref="SetTexture"/>.</summary>
    public static string? TextureOf(ImageAsset? asset) => asset?.ParticleJson == null ? null : ParticleSettings.FromJson(asset.ParticleJson).Texture;

    private static ParamValue DefaultOf(EffectRef fx, string key) => EffectRegistry.FindParam(fx.DefId, key)?.Default ?? default;

    /// <summary>The look of the emitter clip at <paramref name="localFrame"/> (frame - clip.Start), as stored in the clip (no drag in progress is taken into account).</summary>
    /// <summary>
    /// Stage 09: the Picture shape's settings (source clip, weight, front ...) live in the emitter ASSET only; the clip's Particles effect has no parameters for them. The look read from the effect values takes them
    /// (and the shape itself) from the asset when the asset's shape is Picture, so a Picture emitter stays one whatever the effect values say. Edit them with Sparky.Recipes, a preset or the asset's JSON.
    /// </summary>
    public static ParticleSettings CarryPicture(ParticleSettings look, ImageAsset? asset)
    {
        if (asset?.ParticleJson == null)
            return look;
        ParticleSettings a = ParticleSettings.FromJson(asset.ParticleJson);
        if (a.Shape != ParticleEmitterShape.Picture)
            return look;
        return look with
        {
            Shape = ParticleEmitterShape.Picture,
            PictureSource = a.PictureSource, PictureWeight = a.PictureWeight, PictureColor = a.PictureColor, PictureDepth = a.PictureDepth,
            PictureReveal = a.PictureReveal, RevealDirection = a.RevealDirection, RevealSoftness = a.RevealSoftness, RevealRoughness = a.RevealRoughness,
            RevealScale = a.RevealScale, RevealSeed = a.RevealSeed, RevealStart = a.RevealStart, RevealSeconds = a.RevealSeconds, PictureAssemble = a.PictureAssemble,
        };
    }

    public static ParticleSettings LookOf(Clip clip, int localFrame)
    {
        EffectRef fx = EffectRegistry.Particles.Ref;
        ClipEffects? effects = clip.Effects;
        bool on = clip.FxEnabled && ClipEffects.IsEnabled(effects, fx);
        return CarryPicture(FromValues(key => on ? ClipEffects.Get(effects, fx, key, localFrame) : DefaultOf(fx, key), TextureOf(clip.Asset as ImageAsset)), clip.Asset as ImageAsset);
    }

    /// <summary>
    /// The look with the OLD quick sliders put on it (replaced by the template sections, see <see cref="WithTemplate"/>; the parameters stay in the file format, hidden, so an old project looks the same).
    /// A slider that was never touched changes nothing.
    /// </summary>
    private static ParticleSettings WithLegacyQuick(ParticleSettings look, Func<string, ParamValue> v)
        => ParticleQuick.Apply(look, c => v(c.ParamKey).X, ParticleQuick.All);

    /// <summary>
    /// The look with the friendly sliders of the clip's template section put on it (Flame Height, Cloud Cover, Drop Size ...): what is DRAWN. <see cref="LookOf"/> stays the look without them
    /// (a slider multiplies the settings, it never rewrites them, so Reset on a slider brings back the template's own look). <paramref name="live"/> shows a slider that is being dragged.
    /// </summary>
    private static ParticleSettings WithTemplate(ParticleSettings look, Clip clip, int localFrame, bool live)
    {
        ClipEffects? effects = clip.Effects;
        int template = (int)Math.Round(ClipEffects.Get(effects, EffectRegistry.Particles.Ref, ParticleQuick.TemplateParamKey, 0).X);
        TemplateSection section = ParticleTemplateSections.Resolve(ParticleLibrary.FindByTemplate(template)?.Section);
        EffectRef fx = new(section.EffectId);
        if (!clip.FxEnabled || !ClipEffects.IsEnabled(effects, fx))
            return look;

        EffectScrubSession? scrub = live ? ScrubOf(clip, fx) : null;
        int frame = Math.Max(0, localFrame);
        return section.Apply(look, key => WithScrub(scrub, clip, fx, key, ClipEffects.Get(effects, fx, key, frame)).X);
    }

    /// <summary>The look of the emitter clip at <paramref name="localFrame"/> as it is drawn: <see cref="LookOf"/> with the sliders of its template section on it.</summary>
    public static ParticleSettings RenderedLookOf(Clip clip, int localFrame)
    {
        EffectRef fx = EffectRegistry.Particles.Ref;
        ClipEffects? effects = clip.Effects;
        bool on = clip.FxEnabled && ClipEffects.IsEnabled(effects, fx);
        ParamValue V(string key) => on ? ClipEffects.Get(effects, fx, key, localFrame) : DefaultOf(fx, key);
        ParticleSettings look = WithLegacyQuick(CarryPicture(FromValues(V, TextureOf(clip.Asset as ImageAsset)), clip.Asset as ImageAsset), V);
        return on ? WithTemplate(look, clip, localFrame, live: false) : look;
    }

    /// <summary>
    /// The emitter to draw for <paramref name="clip"/> at <paramref name="localFrame"/> (frame - clip.Start): the asset itself when the look is the one it carries,
    /// otherwise a copy of it with the clip's look (never part of the project, only what the renderer is handed). A value being dragged in the Effect Controls shows live.
    /// </summary>
    public static ImageAsset Resolve(ImageAsset asset, Clip clip, int localFrame)
    {
        EffectRef fx = EffectRegistry.Particles.Ref;
        ClipEffects? effects = clip.Effects;
        EffectScrubSession? scrub = ScrubOf(clip, fx);
        bool on = clip.FxEnabled && ClipEffects.IsEnabled(effects, fx);

        ParamValue V(string key) => on ? WithScrub(scrub, clip, fx, key, ClipEffects.Get(effects, fx, key, Math.Max(0, localFrame))) : DefaultOf(fx, key);

        ParticleSettings look = CarryPicture(FromValues(V, TextureOf(asset)) with { Template = ParticleSettings.FromJson(asset.ParticleJson).Template }, asset);
        if (s_live is { } live && live.TryGetValue(clip.Id, out ParticleSettings? shaping))
            look = WithEmitter(look, shaping); // the Particle tool is dragging this emitter: the picture follows the mouse before anything is written
        look = WithLegacyQuick(look, V);
        if (on)
            look = WithTemplate(look, clip, localFrame, live: true);
        string json = look.ToJson();
        if (string.Equals(json, asset.ParticleJson, StringComparison.Ordinal))
            return asset;

        if (s_last.TryGetValue(clip, out ImageAsset? last) && last.Id == asset.Id && string.Equals(last.ParticleJson, json, StringComparison.Ordinal))
            return last;

        ImageAsset made = new()
        {
            Id = asset.Id,
            Name = asset.Name,
            SourcePath = asset.SourcePath,
            Metadata = asset.Metadata,
            ProxyMetadata = asset.ProxyMetadata,
            ThumbnailMetadata = asset.ThumbnailMetadata,
            ParticleJson = json,
        };
        s_last.AddOrUpdate(clip, made);
        return made;
    }

    /// <summary>
    /// The effects with <paramref name="look"/> stored in the Particles effect. Unchanged when the clip already has one. Values equal to the parameter defaults are not stored
    /// (they are the defaults), so a clip with the standard smoke stays free of effects.
    /// </summary>
    public static ClipEffects? Seed(ParticleSettings look, ClipEffects? effects)
    {
        EffectRef fx = EffectRegistry.Particles.Ref;
        if (ClipEffects.HasEffect(effects, fx.DefId))
            return effects;

        foreach ((string key, ParamValue value) in ValuesOf(look.Sanitized()))
            effects = ClipEffects.WithValue(effects, fx, key, value, Components.All, 0, Interpolation.Hold);
        return effects;
    }

    /// <summary>The effects of a clip made from the emitter asset: the asset's look, with a seed of its own so two clips of the same emitter never puff in step.</summary>
    public static ClipEffects? SeedNew(ImageAsset asset) =>
        Seed(ParticleSettings.FromJson(asset.ParticleJson) with { Seed = Random.Shared.Next(1, 100000) }, null);

    /// <summary>The effects of a clip loaded from a project: the asset's own look when the clip has no Particles effect yet (projects from before the effect existed).</summary>
    public static ClipEffects? SeedLoaded(ImageAsset asset, ClipEffects? effects) =>
        Seed(ParticleSettings.FromJson(asset.ParticleJson), effects);

    /// <summary>
    /// Gives the particle clips among <paramref name="clips"/> the look of a preset (a .spparticle file: Smoke, Fire ...; by id or name) as ONE undo step. Where the emitter sits, its seed and its picture quality stay.
    /// Keys the clip had on the Particles effect are dropped (the preset's values would be overruled by them). Returns how many clips changed.
    /// </summary>
    public static int ApplyPreset(IReadOnlyList<Clip> clips, string preset)
    {
        EffectRef fx = EffectRegistry.Particles.Ref;
        int applied = 0;
        Dictionary<(int, string?), ImageAsset> madeAssets = [];
        using var _ = ChangeTracker.Track(label: ParticleLibrary.Find(preset)?.Name ?? preset);
        foreach (Clip clip in clips)
        {
            if (clip.Track is not { IsLocked: false } || !IsParticleClip(clip))
                continue;

            ParticleSettings next = ParticleSettings.Preset(preset, LookOf(clip, 0));
            IReadOnlyList<Clip> one = [clip];

            // the sliders of the template sections go back to "as the template was made" too (a new template must not inherit the Flame Height of the old one)
            ClipEffects? cleaned = clip.Effects;
            foreach (EffectDef section in EffectRegistry.TemplateSections)
                cleaned = ClipEffects.WithoutEffect(cleaned, section.Ref);
            if (!Equals(cleaned, clip.Effects))
                clip.Effects = cleaned;

            TimelineEditor.Effects.ClearKeyframes(one, fx, null, 0);
            foreach ((string key, ParamValue value) in ValuesOf(next))
                TimelineEditor.Effects.SetParam(one, fx, key, value, Components.All, 0);
            UseTexture(clip, next.Texture, madeAssets);   // the preset's picture (or none) comes with its look
            applied++;
        }
        return applied;
    }

    // ------------------------------------------------------------------ the picture of the particles

    /// <summary>
    /// Gives <paramref name="clip"/> the picture at <paramref name="path"/> (null = the round puff) for its particles, as part of the open undo step. The picture is part of the emitter asset's look, and an
    /// undo step only remembers what is stored in the CLIP (its asset included), so the clip is pointed at an emitter asset that carries the picture instead of the shared asset being edited behind the
    /// history's back (undo / redo would then never bring the old picture back). The asset the clip had stays as it was, for the undo and for the clips that still play it. Clips given the same picture
    /// from the same emitter share one asset (<paramref name="made"/>). The new asset is not in the asset pool (no extra card): the project file keeps every asset a clip plays.
    /// </summary>
    private static void UseTexture(Clip clip, string? path, Dictionary<(int, string?), ImageAsset> made)
    {
        if (clip.Asset is not ImageAsset emitter || emitter.ParticleJson == null)
            return;

        string? wanted = string.IsNullOrWhiteSpace(path) ? null : path.Trim();
        if (string.Equals(TextureOf(emitter), wanted, StringComparison.Ordinal))
            return;

        if (!made.TryGetValue((emitter.Id, wanted), out ImageAsset? copy))
        {
            copy = new ImageAsset
            {
                Name = emitter.Name,
                SourcePath = emitter.SourcePath,
                Metadata = emitter.Metadata,
                ProxyMetadata = emitter.ProxyMetadata,
                ThumbnailMetadata = emitter.ThumbnailMetadata,
                ParticleJson = (ParticleSettings.FromJson(emitter.ParticleJson) with { Texture = wanted }).ToJson(),
            };
            made[(emitter.Id, wanted)] = copy;
        }
        clip.Asset = copy;
    }

    /// <summary>A sheet's size from its file name: "smoke_4x4.png" is 4 x 4 pictures. False when the name says nothing (the picture is then one single sprite).</summary>
    public static bool TryReadSheetSize(string? path, out int columns, out int rows)
    {
        columns = rows = 1;
        if (string.IsNullOrWhiteSpace(path))
            return false;
        Match m = Regex.Match(Path.GetFileNameWithoutExtension(path), @"(?<![0-9])(\d{1,2})[xX](\d{1,2})(?![0-9])");
        if (!m.Success)
            return false;
        columns = Math.Clamp(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), 1, 16);
        rows = Math.Clamp(int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), 1, 16);
        return true;
    }

    /// <summary>
    /// Gives the particle clips among <paramref name="clips"/> the picture at <paramref name="path"/> (null = back to the round puff) as ONE undo step for their sheet settings. A file name that says its
    /// sheet size ("..._4x4.png") also sets Sheet Columns / Rows (a plain picture resets them to 1 x 1). Returns how many clips changed.
    /// </summary>
    public static int SetTexture(IReadOnlyList<Clip> clips, string? path)
    {
        EffectRef fx = EffectRegistry.Particles.Ref;
        bool sheet = TryReadSheetSize(path, out int columns, out int rows);
        int changed = 0;
        Dictionary<(int, string?), ImageAsset> madeAssets = [];
        using var _ = ChangeTracker.Track(label: path == null ? "Remove particle texture" : "Particle texture");
        foreach (Clip clip in clips)
        {
            if (clip.Track is not { IsLocked: false } || !IsParticleClip(clip))
                continue;

            if (path != null)
            {
                IReadOnlyList<Clip> one = [clip];
                TimelineEditor.Effects.SetParam(one, fx, "sheetColumns", new ParamValue(sheet ? columns : 1), Components.All, 0);
                TimelineEditor.Effects.SetParam(one, fx, "sheetRows", new ParamValue(sheet ? rows : 1), Components.All, 0);
            }
            UseTexture(clip, path, madeAssets);
            changed++;
        }
        return changed;
    }

    // ------------------------------------------------------------------ the Particle tool (shaping the emitter on the picture)

    // The emitter shapes the viewer's Particle tool is dragging right now (clip id -> settings). Only what the tool edits is read from them (see WithEmitter).
    private static volatile IReadOnlyDictionary<int, ParticleSettings>? s_live;

    /// <summary>While the Particle tool drags an emitter handle: the look the clips should be drawn with (<see cref="Resolve"/> uses it). Nothing is written to the clips; null ends the preview.</summary>
    public static void SetLive(IReadOnlyDictionary<int, ParticleSettings>? shapes) => s_live = shapes;

    /// <summary>The settings the Particle tool edits: where the particles are born (shape, position, size) and where they go (direction, spread).</summary>
    private static ParticleSettings WithEmitter(ParticleSettings look, ParticleSettings from) => look with
    {
        Shape = from.Shape,
        EmitX = from.EmitX,
        EmitY = from.EmitY,
        EmitWidth = from.EmitWidth,
        EmitHeight = from.EmitHeight,
        EmitDepth = from.EmitDepth,
        EmitTopWidth = from.EmitTopWidth,
        Direction = from.Direction,
        Spread = from.Spread,
    };

    private static IEnumerable<(string Key, ParamValue Value)> EmitterChanges(ParticleSettings was, ParticleSettings next)
    {
        const double Eps = 1e-6;
        if (was.Shape != next.Shape)
            yield return ("shape", new ParamValue((int)next.Shape));
        if (Math.Abs(was.EmitX - next.EmitX) > Eps)
            yield return ("emitX", new ParamValue(next.EmitX));
        if (Math.Abs(was.EmitY - next.EmitY) > Eps)
            yield return ("emitY", new ParamValue(next.EmitY));
        if (Math.Abs(was.EmitWidth - next.EmitWidth) > Eps)
            yield return ("emitWidth", new ParamValue(next.EmitWidth));
        if (Math.Abs(was.EmitHeight - next.EmitHeight) > Eps)
            yield return ("emitHeight", new ParamValue(next.EmitHeight));
        if (Math.Abs(was.EmitDepth - next.EmitDepth) > Eps)
            yield return ("emitDepth", new ParamValue(next.EmitDepth));
        if (Math.Abs(was.EmitTopWidth - next.EmitTopWidth) > Eps)
            yield return ("emitTopWidth", new ParamValue(next.EmitTopWidth));
        if (Math.Abs(was.Direction - next.Direction) > Eps)
            yield return ("direction", new ParamValue(next.Direction));
        if (Math.Abs(was.Spread - next.Spread) > Eps)
            yield return ("spread", new ParamValue(next.Spread));
    }

    /// <summary>
    /// Writes the emitter shapes made with the Particle tool into the Particles effect of their clips as ONE undo step (only the values that changed are written).
    /// <c>LocalFrame</c> is the clip-local frame the shape was made at (it only matters for a value that is keyed). Returns how many values were written.
    /// </summary>
    public static int CommitEmitter(IEnumerable<(Clip Clip, int LocalFrame, ParticleSettings Shape)> edits, string label)
    {
        EffectRef fx = EffectRegistry.Particles.Ref;
        int written = 0;
        using var _ = ChangeTracker.Track(label: label);
        foreach ((Clip clip, int localFrame, ParticleSettings shape) in edits)
        {
            if (clip.Track is not { IsLocked: false } || !IsParticleClip(clip))
                continue;

            ParticleSettings was = LookOf(clip, localFrame);
            IReadOnlyList<Clip> one = [clip];
            foreach ((string key, ParamValue value) in EmitterChanges(was, shape.Sanitized()))
            {
                TimelineEditor.Effects.SetParam(one, fx, key, value, Components.All, localFrame);
                written++;
            }
        }
        return written;
    }

    /// <summary>True for a clip that plays a particle emitter.</summary>
    public static bool IsParticleClip(Clip clip) => clip.Type == ClipType.Particles && clip.Asset is ImageAsset { ParticleJson: not null };

    /// <summary>The Effect Controls drag in progress when it edits the Particles effect of this clip (nothing is written to the clip until it ends), otherwise null.</summary>
    private static EffectScrubSession? ScrubOf(Clip clip, EffectRef fx)
    {
        if (SessionManager.Instance.Current is not EffectScrubSession s || s.Mask == Components.None || s.Effect != fx)
            return null;
        foreach (Clip c in s.Clips)
        {
            if (c.Id == clip.Id)
                return s;
        }
        return null;
    }

    /// <summary>The value with the dragged one substituted when <paramref name="key"/> is the parameter being dragged.</summary>
    private static ParamValue WithScrub(EffectScrubSession? scrub, Clip clip, EffectRef fx, string key, ParamValue value)
    {
        if (scrub == null || scrub.ParamKey != key)
            return value;
        ParamValue preview = scrub.Preview;
        if (scrub.PerClip != null && !scrub.PerClip.TryGetValue(clip.Id, out preview))
            return value;
        value = value.With(preview, scrub.Mask);
        ParamDef? def = EffectRegistry.FindParam(fx.DefId, key);
        return def != null ? def.Clamp(value) : value;
    }
}
