namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.AssetPanel;
using SparkyEdit.EffectsPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;

/// <summary>
/// <c>SparkyEdit --color-controls-test</c> checks the custom effect controls and the colour effects built on them, without a window or a GPU: Curves, Levels and LUT are registered; a Curves clip carries its
/// curves to the renderer as effect DATA (block table + points, the layout SparkyCurve reads), starting as straight lines and following edited points; the curve maths never overshoots; an effect without a
/// curve sends no data; and the user LUT library (in a temporary folder) resamples, numbers and loads imported .cube files so that a LUT's slice never changes.
/// </summary>
public static class ColorControlsSelfTest
{
    public const string Flag = "--color-controls-test";

    private static readonly EffectRef CurvesRef = new(ShaderEffectDefinition.IdPrefix + "curves");

    public static int Run(string[] args)
    {
        try
        {
            TestRegistered();
            TestCurvesData();
            TestCurvesKeyframing();
            TestCurveMath();
            TestNoDataWithoutCurve();
            TestUserLuts();
            Console.WriteLine("ColorControlsSelfTest: all passed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ColorControlsSelfTest FAILED: {ex.Message}\n{ex}");
            return 1;
        }
    }

    private static void Check(string name, bool ok)
    {
        if (!ok)
            throw new InvalidOperationException($"Check failed: {name}");
    }

    private static Clip AddImage(Timeline tl)
    {
        var asset = new ImageAsset { Name = "Shot", Metadata = new ImageMetadata { Width = 1920, Height = 1080 } };
        Track t = tl.EnsureTrackExists(0);
        var clip = new Clip { Type = ClipType.Image, Asset = asset, Track = t, Start = 0, Duration = 120, SourceIn = 0, Speed = 1.0 };
        t.Clips.Add(clip);
        return clip;
    }

    private static void TestRegistered()
    {
        ShaderEffectDefinition? curves = EffectLibrary.FindById("curves");
        Check("Curves is in the library", curves is { Category: "Color" });
        Check("Curves has one curve control with RGB, R, G and B", curves!.Controls.Count == 1 && curves.Controls[0].IsCurve
            && string.Join(",", curves.Controls[0].Channels.Select(c => c.Key)) == "master,red,green,blue");
        Check("its points are hidden parameters", EffectRegistry.FindParam(CurvesRef.DefId, EffectData.PointKey("red", 0)) is { PanelHidden: true });

        ShaderEffectDefinition? levels = EffectLibrary.FindById("levels");
        Check("Levels is in the library with five parameters", levels is { Category: "Color" } && levels.Params.Count == 5);

        ShaderEffectDefinition? lut = EffectLibrary.FindById("lut");
        Check("LUT is in the library", lut is { Category: "Color" });
        Check("LUT has a lut control on its hidden 'lut' parameter", lut!.Controls.Count == 1 && lut.Controls[0].Type == EffectControl.Lut && lut.Params.Any(p => p.Key == "lut" && p.Hidden));
        Check("LUT's image set is the user LUT folder", lut.ImageSets.Count == 1 && lut.ImageSets[0].Kind == EffectImageKind.Lut
            && Path.GetFullPath(lut.ImageSets[0].FullPath).TrimEnd('/') == Path.GetFullPath(Path.Combine(EffectImageSets.UserRoot, UserLuts.FolderName)).TrimEnd('/'));

        // An import bumps the set's generation, so the renderer loads it again
        int slot = lut.ImageSets[0].Slot;
        int before = EffectImageSets.Generation(slot);
        EffectImageSets.RefreshFolder(lut.ImageSets[0].FullPath);
        Check("RefreshFolder makes the renderer reload the LUT set", EffectImageSets.Generation(slot) != before);
    }

    private static LayerEffect CurvesOf(Timeline tl)
    {
        foreach (LayerEffect e in SceneBuilder.Build(tl, 5).Layers[0].ShaderEffects ?? [])
        {
            if (e.Def.Id == "curves")
                return e;
        }
        throw new InvalidOperationException("the Curves effect did not reach the layer");
    }

    /// <summary>Reads block b of the data the way SparkyDataPoint does.</summary>
    private static Vector2[] Block(float[] data, int b)
    {
        int start = (int)data[(1 + b) * 2], count = (int)data[((1 + b) * 2) + 1];
        return Enumerable.Range(0, count).Select(i => new Vector2(data[(start + i) * 2], data[((start + i) * 2) + 1])).ToArray();
    }

    private static void TestCurvesData()
    {
        var tl = new Timeline();
        Clip clip = AddImage(tl);
        TimelineEditor.Timeline.ReplaceAll([tl], tl);
        TimelineEditor.Effects.AddEffect([clip], CurvesRef);

        float[]? data = CurvesOf(tl).Data;
        Check("Curves sends data", data != null);
        Check("four blocks", (int)data![0] == 4);
        for (int b = 0; b < 4; b++)
        {
            Vector2[] pts = Block(data, b);
            Check($"block {b} starts as the straight line", pts.Length == 2 && pts[0] == Vector2.Zero && pts[1] == Vector2.One);
        }

        // An S-curve on the red channel, written out of order: the data comes sorted
        void Set(string key, ParamValue v) => clip.Effects = ClipEffects.WithValue(clip.Effects, CurvesRef, key, v, Components.All, 0, Interpolation.Hold);
        Set(EffectData.CountKey("red"), new ParamValue(4));
        Set(EffectData.PointKey("red", 0), new ParamValue(1, 1));
        Set(EffectData.PointKey("red", 1), new ParamValue(0.25, 0.15));
        Set(EffectData.PointKey("red", 2), new ParamValue(0, 0));
        Set(EffectData.PointKey("red", 3), new ParamValue(0.75, 0.85));

        data = CurvesOf(tl).Data!;
        Vector2[] red = Block(data, 1);
        Check("the red block has the four points", red.Length == 4);
        Check("sorted by x", red.Zip(red.Skip(1)).All(p => p.First.X < p.Second.X));
        Check("the points are the ones written", Math.Abs(red[1].X - 0.25f) < 1e-5f && Math.Abs(red[1].Y - 0.15f) < 1e-5f);
        Check("the other channels are untouched", Block(data, 0).Length == 2 && Block(data, 2).Length == 2 && Block(data, 3).Length == 2);
        Check("the red curve darkens the shadows", CurveMath.Eval(red, 0.2f) < 0.2f);
        Check("and brightens the highlights", CurveMath.Eval(red, 0.8f) > 0.8f);
    }

    private static void TestCurvesKeyframing()
    {
        var tl = new Timeline();
        Clip clip = AddImage(tl);
        TimelineEditor.Timeline.ReplaceAll([tl], tl);
        TimelineEditor.Effects.AddEffect([clip], CurvesRef);

        string anchor = EffectData.ControlKey(EffectLibrary.FindById("curves")!.Controls[0]);
        TimelineEditor.Effects.SetAnimated([clip], CurvesRef, anchor, true, 0);
        TimelineEditor.Effects.AddKeyframe([clip], CurvesRef, anchor, 0);

        // At frame 60, set a 3-point master curve (0,0), (0.5,0.8), (1,1) and bend red's top point to (1,0.6)
        TimelineEditor.Effects.SetParam([clip], CurvesRef, EffectData.CountKey("master"), new ParamValue(3), Components.X, 60);
        TimelineEditor.Effects.SetParam([clip], CurvesRef, EffectData.PointKey("master", 0), new ParamValue(0, 0), Components.X | Components.Y, 60);
        TimelineEditor.Effects.SetParam([clip], CurvesRef, EffectData.PointKey("master", 1), new ParamValue(0.5, 0.8), Components.X | Components.Y, 60);
        TimelineEditor.Effects.SetParam([clip], CurvesRef, EffectData.PointKey("master", 2), new ParamValue(1, 1), Components.X | Components.Y, 60);
        TimelineEditor.Effects.SetParam([clip], CurvesRef, EffectData.PointKey("red", 1), new ParamValue(1, 0.6), Components.X | Components.Y, 60);

        Vector2[] m0 = Block(CurvesOf(tl).Data!, 0); // tl at frame 5? SceneBuilder.Build(tl, f) uses f
        Vector2[] mAt0 = Block(SceneBuilder.Build(tl, 0).Layers[0].ShaderEffects![0].Data!, 0);
        Vector2[] mAt60 = Block(SceneBuilder.Build(tl, 60).Layers[0].ShaderEffects![0].Data!, 0);
        Vector2[] mAt30 = Block(SceneBuilder.Build(tl, 30).Layers[0].ShaderEffects![0].Data!, 0);
        Vector2[] rAt30 = Block(SceneBuilder.Build(tl, 30).Layers[0].ShaderEffects![0].Data!, 1);
        Check("frame 0 has 2-point identity master curve", mAt0.Length == 2 && mAt0[0] == Vector2.Zero && mAt0[1] == Vector2.One);
        Check("frame 60 has 3-point bent master curve", mAt60.Length == 3 && Math.Abs(mAt60[1].Y - 0.8f) < 1e-4f);
        Check("frame 30 interpolates master curve halfway (0.5 -> ~0.65)", Math.Abs(CurveMath.Eval(mAt30, 0.5f) - 0.65f) < 0.02f);
        Check("frame 30 interpolates red curve halfway (1.0 -> 0.8)", Math.Abs(rAt30[1].Y - 0.8f) < 1e-4f);

        // Hold interpolation at frame 0 holds the identity curve at frame 30
        TimelineEditor.Effects.SetKeyInterpolation([clip], [new KeyRef(CurvesRef, anchor, 0)], Interpolation.Hold);
        Vector2[] mHold30 = Block(SceneBuilder.Build(tl, 30).Layers[0].ShaderEffects![0].Data!, 0);
        Check("Hold keyframe at 0 holds identity at frame 30", mHold30.Length == 2 && Math.Abs(CurveMath.Eval(mHold30, 0.5f) - 0.5f) < 1e-4f);

        // Back to Linear, then MoveKeys & DeleteKeys
        TimelineEditor.Effects.SetKeyInterpolation([clip], [new KeyRef(CurvesRef, anchor, 0)], Interpolation.Linear);
        TimelineEditor.Effects.MoveKeys([clip], [new KeyRef(CurvesRef, anchor, 60)], 20);
        Check("MoveKeys moves all curve sub-keys together to frame 80",
            ClipEffects.HasKeyAt(clip.Effects, CurvesRef, anchor, 80)
            && ClipEffects.HasKeyAt(clip.Effects, CurvesRef, EffectData.PointKey("red", 1), 80)
            && !ClipEffects.HasKeyAt(clip.Effects, CurvesRef, anchor, 60));

        // Turning off animation at frame 40 preserves the interpolated curve as static
        TimelineEditor.Effects.SetAnimated([clip], CurvesRef, anchor, false, 40);
        Vector2[] mStatic = Block(SceneBuilder.Build(tl, 0).Layers[0].ShaderEffects![0].Data!, 0);
        Check("SetAnimated(false) at 40 preserves halfway curve as static", !ClipEffects.IsAnimated(clip.Effects, CurvesRef, anchor) && Math.Abs(CurveMath.Eval(mStatic, 0.5f) - 0.65f) < 0.02f);

        // Turning animation back on and ClearKeyframes preserves static
        TimelineEditor.Effects.SetAnimated([clip], CurvesRef, anchor, true, 40);
        TimelineEditor.Effects.ClearKeyframes([clip], CurvesRef, anchor, 40);
        Check("ClearKeyframes removes all keys while preserving curve", !ClipEffects.HasAnyKeys(clip.Effects, CurvesRef));

        // Undo brings back the keys
        TimelineEditor.History.Undo();
        Check("Undo restores curve keyframes", ClipEffects.IsAnimated(clip.Effects, CurvesRef, anchor));
    }

    private static void TestCurveMath()
    {
        Vector2[] identity = [Vector2.Zero, Vector2.One];
        foreach (float x in new[] { 0f, 0.1f, 0.5f, 0.9f, 1f })
            Check($"the straight line gives {x} back", Math.Abs(CurveMath.Eval(identity, x) - x) < 1e-5f);

        // Monotone: a curve through rising points never dips, a sharp step never overshoots
        Vector2[] step = [new(0, 0), new(0.45f, 0.05f), new(0.55f, 0.95f), new(1, 1)];
        float last = -1f;
        for (int i = 0; i <= 200; i++)
        {
            float y = CurveMath.Eval(step, i / 200f);
            Check($"no overshoot at {i}", y >= -1e-5f && y <= 1f + 1e-5f);
            Check($"never falls at {i}", y >= last - 1e-5f);
            last = y;
        }
        Check("the curve passes through its points", step.All(p => Math.Abs(CurveMath.Eval(step, p.X) - p.Y) < 1e-4f));
    }

    private static void TestNoDataWithoutCurve()
    {
        ShaderEffectDefinition lut = EffectLibrary.FindById("lut")!;
        Check("an effect with only a lut control sends no data", EffectData.Pack(lut.Controls, _ => new ParamValue(0)) == null);
        Check("an effect without controls sends no data", EffectData.Pack([], _ => new ParamValue(0)) == null);
    }

    private static string Cube(int n, Func<float, float, float, (float, float, float)> f, string extra = "")
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("# test\nTITLE \"t\"\n").Append(extra).Append("LUT_3D_SIZE ").Append(n).Append('\n');
        for (int b = 0; b < n; b++)
            for (int g = 0; g < n; g++)
                for (int r = 0; r < n; r++)
                {
                    (float x, float y, float z) = f(r / (float)(n - 1), g / (float)(n - 1), b / (float)(n - 1));
                    sb.Append(x.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(y.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(z.ToString(CultureInfo.InvariantCulture)).Append('\n');
                }
        return sb.ToString();
    }

    private static void TestUserLuts()
    {
        // Resampling the identity keeps the identity
        float[] up = UserLuts.Resample(17, UserLuts.Identity(17), 33);
        float[] id33 = UserLuts.Identity(33);
        Check("resampling the identity gives the identity", up.Zip(id33).All(p => Math.Abs(p.First - p.Second) < 1e-5f));

        string temp = Path.Combine(Path.GetTempPath(), "sparky-lut-test-" + Guid.NewGuid().ToString("N"));
        string? old = UserLuts.FolderOverride;
        UserLuts.FolderOverride = temp;
        try
        {
            UserLuts.EnsureFolder();
            Check("a new library has only None", UserLuts.Names().SequenceEqual(["None"]));

            string a = Path.Combine(Path.GetTempPath(), "Invert Look.cube");
            File.WriteAllText(a, Cube(17, (r, g, b) => (1 - r, 1 - g, 1 - b), "LUT_3D_INPUT_RANGE 0.0 1.0\n"));
            int sliceA = UserLuts.Import(a);
            Check("the first import is slice 1", sliceA == 1);

            string b = Path.Combine(Path.GetTempPath(), "Warm.cube");
            File.WriteAllText(b, Cube(65, (r, g, bb) => (Math.Min(1, r * 1.1f), g, bb * 0.9f)));
            int sliceB = UserLuts.Import(b);
            Check("the second import is slice 2 (the first keeps its slice)", sliceB == 2);
            Check("the names are shown without the number", UserLuts.Names().SequenceEqual(["None", "Invert Look", "Warm"]));

            // Every file of the library is a 33 grid, so the set loads as one array of three slices
            var set = new EffectImageSet("userluts", UserLuts.FolderName, 4, false, -1) { Kind = EffectImageKind.Lut, FullPath = temp };
            EffectImagePixels pixels = EffectImageSets.Load(set);
            Check("the library loads as one LUT set of three slices", pixels.Layers == 3 && pixels.Width == 33 * 33 && pixels.Height == 33);

            // A 1D LUT is refused with a message, and nothing is added
            string bad = Path.Combine(Path.GetTempPath(), "Bad.cube");
            File.WriteAllText(bad, "LUT_1D_SIZE 4\n0 0 0\n0.3 0.3 0.3\n0.6 0.6 0.6\n1 1 1\n");
            bool refused = false;
            try
            {
                UserLuts.Import(bad);
            }
            catch (InvalidDataException)
            {
                refused = true;
            }
            Check("a 1D LUT is refused", refused && UserLuts.Names().Count == 3);

            File.Delete(a);
            File.Delete(b);
            File.Delete(bad);
        }
        finally
        {
            UserLuts.FolderOverride = old;
            try
            {
                Directory.Delete(temp, true);
            }
            catch (IOException)
            {
            }
        }
    }
}
