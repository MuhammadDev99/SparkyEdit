namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.AssetPanel;
using SparkyEdit.EffectsPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>
/// <c>SparkyEdit --clip-mask-test</c> checks the Mask effect (<see cref="ClipMask"/>) without a window, a GPU or media files: it is registered and starts as an ellipse, it is flipped so the clip
/// stays INSIDE the shape, an Off mask does not run, and on a SEQUENCE clip two layers inside it that sit in different places (scaled, moved off-centre) are cut by the SAME region of the
/// sequence's frame (the shader's polygon test is redone here on the CPU for a grid of points).
/// </summary>
public static class ClipMaskSelfTest
{
    public const string Flag = "--clip-mask-test";

    private static readonly EffectRef MaskRef = new(ClipMask.DefId);

    public static int Run(string[] args)
    {
        try
        {
            TestRegistered();
            TestGaussianBlurMask();
            TestPlainClip();
            TestMaskKeyframing();
            TestSequenceSharesOneShape(EffectMask.ModeEllipse);
            TestSequenceSharesOneShape(EffectMask.ModeRectangle);
            TestSequenceSharesOneShape(EffectMask.ModeCustom);
            Console.WriteLine("ClipMaskSelfTest: all passed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ClipMaskSelfTest FAILED: {ex.Message}\n{ex}");
            return 1;
        }
    }

    private static void Check(string name, bool ok)
    {
        if (!ok)
            throw new InvalidOperationException($"Check failed: {name}");
    }

    private static Clip AddImage(Timeline tl, int track, string name)
    {
        var asset = new ImageAsset { Name = name, Metadata = new ImageMetadata { Width = 1920, Height = 1080 } };
        Track t = tl.EnsureTrackExists(track);
        var clip = new Clip { Type = ClipType.Image, Asset = asset, Track = t, Start = 0, Duration = 120, SourceIn = 0, Speed = 1.0 };
        t.Clips.Add(clip);
        return clip;
    }

    private static void Set3D(Clip clip)
        => clip.Effects = ClipEffects.WithValue(clip.Effects, EffectRegistry.Transform.Ref, RenderMode.ParamKey, ParamValue.Of(true), Components.X, 0, Interpolation.Hold);

    private static void Set(Clip clip, EffectRef fx, string key, ParamValue value)
        => clip.Effects = ClipEffects.WithValue(clip.Effects, fx, key, value, Components.All, 0, Interpolation.Hold);

    private static LayerEffect? MaskOf(RenderLayer layer)
    {
        if (layer.ShaderEffects == null)
            return null;
        foreach (LayerEffect e in layer.ShaderEffects)
        {
            if (ClipMask.Is(e.Def))
                return e;
        }
        return null;
    }

    private static void TestRegistered()
    {
        Check("the Mask effect is in the library", EffectLibrary.Find(ClipMask.DefId) is { Category: "Utility", HasMask: true });
        Check("it starts as an ellipse", EffectRegistry.FindParam(ClipMask.DefId, EffectMask.ModeKey)?.Default.X == EffectMask.ModeEllipse);
        Check("other effects still start with the mask off", EffectRegistry.FindParam(ShaderEffectDefinition.IdPrefix + "crop", EffectMask.ModeKey)?.Default.X == EffectMask.ModeOff);
    }

    private static void TestGaussianBlurMask()
    {
        string id = ShaderEffectDefinition.IdPrefix + "gaussianblur";
        Check("Gaussian Blur supports masks", EffectLibrary.Find(id) is { HasMask: true });
        Check("Gaussian Blur mask defaults to Off", EffectRegistry.FindParam(id, EffectMask.ModeKey)?.Default.X == EffectMask.ModeOff);

        var tl = new Timeline();
        Clip clip = AddImage(tl, 0, "Blurred");
        TimelineEditor.Timeline.ReplaceAll([tl], tl);
        var blurRef = new EffectRef(id);
        TimelineEditor.Effects.AddEffect([clip], blurRef);
        Set(clip, blurRef, EffectMask.ModeKey, new ParamValue(EffectMask.ModeRectangle));

        RenderLayer layer = SceneBuilder.Build(tl, 5).Layers[0];
        LayerEffect? blurFx = null;
        if (layer.ShaderEffects != null)
        {
            foreach (LayerEffect e in layer.ShaderEffects)
            {
                if (e.Def == EffectLibrary.Find(id))
                    blurFx = e;
            }
        }
        Check("Gaussian Blur Rectangle mask reaches SceneBuilder", blurFx is { Mask: not null } m && (int)Math.Round(m.Mask![0]) == EffectMask.ModeRectangle);
    }

    private static void TestPlainClip()
    {
        var tl = new Timeline();
        Clip clip = AddImage(tl, 0, "Plain");
        TimelineEditor.Timeline.ReplaceAll([tl], tl);
        TimelineEditor.Effects.AddEffect([clip], MaskRef);

        LayerEffect? e = MaskOf(SceneBuilder.Build(tl, 5).Layers[0]);
        Check("a plain clip gets the Mask", e is { Mask: not null });
        Check("its Invert is flipped for the shader (the clip stays inside)", e!.Value.Mask![1] == 1f);

        Set(clip, MaskRef, EffectMask.Prefix + "invert", ParamValue.Of(true));
        Check("Invert on cuts a hole (the shader's invert is off)", MaskOf(SceneBuilder.Build(tl, 5).Layers[0])!.Value.Mask![1] == 0f);

        Set(clip, MaskRef, EffectMask.ModeKey, new ParamValue(EffectMask.ModeOff));
        Check("an Off mask does not run (it would cut the whole clip)", MaskOf(SceneBuilder.Build(tl, 5).Layers[0]) == null);
    }

    private static void TestMaskKeyframing()
    {
        var tl = new Timeline();
        Clip clip = AddImage(tl, 0, "KeyedMask");
        TimelineEditor.Timeline.ReplaceAll([tl], tl);
        TimelineEditor.Effects.AddEffect([clip], MaskRef);

        Check("mask.mode, mask.count and mask.smooth are animatable",
            EffectRegistry.FindParam(MaskRef.DefId, EffectMask.ModeKey) is { Animatable: true }
            && EffectRegistry.FindParam(MaskRef.DefId, EffectMask.CountKey) is { Animatable: true }
            && EffectRegistry.FindParam(MaskRef.DefId, EffectMask.SmoothKey) is { Animatable: true });

        TimelineEditor.Effects.SetAnimated([clip], MaskRef, EffectMask.ModeKey, true, 0);
        TimelineEditor.Effects.SetParam([clip], MaskRef, EffectMask.ModeKey, new ParamValue(EffectMask.ModeOff), Components.X, 0);
        TimelineEditor.Effects.SetParam([clip], MaskRef, EffectMask.ModeKey, new ParamValue(EffectMask.ModeRectangle), Components.X, 30);

        Check("at frame 10 mask is Off (no Mask layer effect)", MaskOf(SceneBuilder.Build(tl, 10).Layers[0]) == null);
        Check("at frame 40 mask is Rectangle", MaskOf(SceneBuilder.Build(tl, 40).Layers[0]) is { Mask: not null } m && (int)Math.Round(m.Mask![0]) == EffectMask.ModeRectangle);

        ParamDef roundDef = EffectRegistry.FindParam(MaskRef.DefId, EffectMask.Prefix + "round")!;
        Check("Mask Corner Radius is hidden at frame 10 (Off) and shown at frame 40 (Rectangle)",
            !roundDef.IsShownFor(clip, 10) && roundDef.IsShownFor(clip, 40));
    }

    private static void TestSequenceSharesOneShape(int mode)
    {
        // Inside the sequence: a full-frame background, and a small picture moved to the top right
        var inner = new Timeline();
        Clip bg = AddImage(inner, 0, "Background");
        Clip photo = AddImage(inner, 1, "Photo");
        Set(photo, EffectRegistry.Transform.Ref, "scale", new ParamValue(35, 35, 100));
        Set(photo, EffectRegistry.Transform.Ref, "position", new ParamValue(30, 20, 0));

        var outer = new Timeline();
        Track t = outer.EnsureTrackExists(0);
        var seqClip = new Clip { Type = ClipType.Sequence, Track = t, Asset = new SequenceAsset { Name = "Seq", Timeline = inner }, Start = 0, Duration = 120, SourceIn = 0, Speed = 1.0 };
        t.Clips.Add(seqClip);
        TimelineEditor.Timeline.ReplaceAll([outer], outer);
        TimelineEditor.Effects.AddEffect([seqClip], MaskRef);

        // A 2D sequence (the default) is drawn as ONE picture: the Mask cuts that picture like any clip, nothing to map
        RenderScene flatScene = SceneBuilder.Build(outer, 5);
        Check($"mode {mode}: a 2D sequence is one layer", flatScene.Layers.Count == 1 && flatScene.Layers[0].Source.Clip == seqClip);
        Check($"mode {mode}: a 2D sequence keeps the Mask as drawn", MaskOf(flatScene.Layers[0]) is { Mask: not null } m2d && (int)Math.Round(m2d.Mask![0]) == EffectMask.ModeEllipse);

        // A 3D sequence is flattened: every layer inside carries the sequence's effects, so the Mask has to be mapped into each one
        Set3D(seqClip);
        Set(seqClip, MaskRef, EffectMask.ModeKey, new ParamValue(mode));
        Set(seqClip, MaskRef, EffectMask.Prefix + "center", new ParamValue(0.55, 0.45));
        Set(seqClip, MaskRef, EffectMask.Prefix + "size", new ParamValue(0.6, 0.7));
        Set(seqClip, MaskRef, EffectMask.Prefix + "rotation", new ParamValue(15));
        if (mode == EffectMask.ModeCustom)
        {
            Set(seqClip, MaskRef, EffectMask.CountKey, new ParamValue(5));
            Set(seqClip, MaskRef, EffectMask.SmoothKey, ParamValue.Of(true));
            double[][] egg = [[0.5, 0.1], [0.8, 0.35], [0.75, 0.85], [0.3, 0.85], [0.22, 0.35]];
            for (int i = 0; i < egg.Length; i++)
                Set(seqClip, MaskRef, EffectMask.PointKey(i), new ParamValue(egg[i][0], egg[i][1]));
        }

        RenderScene scene = SceneBuilder.Build(outer, 5);
        Check($"mode {mode}: two layers (got {scene.Layers.Count}: {string.Join(", ", scene.Layers.ConvertAll(l => l.Source.Clip.Asset?.Name))})", scene.Layers.Count == 2);
        double worldW = ScenePolicy.CanvasWorldHeight * 16.0 / 9.0, worldH = ScenePolicy.CanvasWorldHeight;

        // The region every layer is cut by, read back through each layer's own polygon: it must be the same region of the sequence's frame
        var verdicts = new List<bool?[]>();
        foreach (RenderLayer layer in scene.Layers)
        {
            LayerEffect? e = MaskOf(layer);
            Check($"mode {mode}: every layer inside gets the Mask", e is { Mask: not null, MaskPoints: not null });
            Check($"mode {mode}: it reaches the shader as a polygon", (int)Math.Round(e!.Value.Mask![0]) == EffectMask.ModeCustom);
            float[] pts = e.Value.MaskPoints!;
            Matrix4x4 m = layer.Model;
            var v = new bool?[41 * 41];
            for (int gy = 0; gy <= 40; gy++)
            {
                for (int gx = 0; gx <= 40; gx++)
                {
                    double su = gx / 40.0, sv = gy / 40.0;
                    double wx = (su - 0.5) * worldW, wy = (0.5 - sv) * worldH;
                    double det = (m.M11 * m.M22) - (m.M12 * m.M21);
                    double qx = (((wx - m.M41) * m.M22) - ((wy - m.M42) * m.M21)) / det;
                    double qy = (((wy - m.M42) * m.M11) - ((wx - m.M41) * m.M12)) / det;
                    if (Math.Abs(qx) > 0.5 || Math.Abs(qy) > 0.5)
                        continue; // this layer has no picture there
                    v[(gy * 41) + gx] = Inside(pts, qx + 0.5, 0.5 - qy);
                }
            }
            verdicts.Add(v);
        }

        int compared = 0, insideCount = 0;
        for (int i = 0; i < verdicts[0].Length; i++)
        {
            if (verdicts[0][i] is not { } a || verdicts[1][i] is not { } b)
                continue;
            compared++;
            if (a)
                insideCount++;
            Check($"mode {mode}: both layers agree at grid point {i}", a == b);
        }
        Check($"mode {mode}: the layers overlap on enough points to compare ({compared})", compared > 50);
        Check($"mode {mode}: the shape covers part, not all, of the overlap ({insideCount} of {compared})", insideCount > 0 && insideCount < compared);
    }

    /// <summary>Even-odd point in polygon (picture units of the layer).</summary>
    private static bool Inside(float[] pts, double x, double y)
    {
        bool inside = false;
        int n = pts.Length / 2;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            double xi = pts[i * 2], yi = pts[(i * 2) + 1], xj = pts[j * 2], yj = pts[(j * 2) + 1];
            if ((yi > y) != (yj > y) && x < ((xj - xi) * (y - yi) / (yj - yi)) + xi)
                inside = !inside;
        }
        return inside;
    }
}
