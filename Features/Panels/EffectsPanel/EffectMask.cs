namespace SparkyEdit.EffectsPanel;

using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>
/// The MASK every picture effect of the Effects panel has: where in the picture the effect shows. It is made of ordinary parameters (keys start with <see cref="Prefix"/>) that
/// <see cref="ShaderEffectDefinition"/> appends to the effect's own, so a mask is keyframed, saved, reset, scripted and shown in the Effect Controls exactly like any other parameter, and
/// every effect gets it without a line of its own.
/// <para>
/// Modes: Off, Rectangle, Ellipse, Custom (a closed polygon of up to <see cref="MaxPoints"/> points, optionally smoothed into a curve). Every mask parameter (including mode, point count, and smoothing) is keyframable.
/// </para>
/// <para>
/// The shader side is <c>SparkyMaskCoverage</c> in Native/SceneRenderer/Shaders/LayerShaders.h; <see cref="Pack"/> writes the header it reads. Keep both in step with kMaskFloats / kMaskPoolPoints in Native/SceneRenderer/Internal/Types.h.
/// </para>
/// </summary>
public static class EffectMask
{
    public const string Prefix = "mask.";
    public const string ModeKey = "mask.mode";
    public const string CountKey = "mask.count";
    public const string SmoothKey = "mask.smooth";

    public const int ModeOff = 0, ModeRectangle = 1, ModeEllipse = 2, ModeCustom = 3;

    /// <summary>Most points a Custom mask has (the parameters Point 1 .. Point 32).</summary>
    public const int MaxPoints = 32;

    /// <summary>Floats of a mask header (four float4). Keep in step with kMaskFloats in Native/SceneRenderer/Internal/Types.h.</summary>
    public const int HeaderFloats = 16;

    /// <summary>Vertices all the Custom masks of ONE layer can share. Keep in step with kMaskPoolPoints in Native/SceneRenderer/Internal/Types.h.</summary>
    public const int PoolPoints = 1024;

    /// <summary>Index of the "first vertex" float in a header (mask2.w): the host fills it in when it puts the vertices of every effect into one pool.</summary>
    public const int PolyStartSlot = 11;

    private const int SmoothSteps = 5; // a smoothed edge is drawn as this many straight pieces

    public static string PointKey(int index) => Prefix + "p" + (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static bool IsMaskKey(string key) => key.StartsWith(Prefix, StringComparison.Ordinal);

    private static readonly string[] ModeNames = ["Off", "Rectangle", "Ellipse", "Custom"];

    /// <summary>The corners of the default Custom mask: a square in the middle. Points beyond the fourth start on the last one (no new shape until they are moved).</summary>
    private static readonly Vector2[] DefaultCorners = [new(0.3f, 0.3f), new(0.7f, 0.3f), new(0.7f, 0.7f), new(0.3f, 0.7f)];

    /// <summary>The mask parameters of the effect <paramref name="defId"/>, in the order the Effect Controls show them.</summary>
    internal static List<ParamDef> BuildParams(string defId)
    {
        // Rows only show when they mean something for the chosen mode at the current local frame.
        bool On(Clip c, int localFrame, Func<int, bool> modeIs) => AnyInstance(c, defId, localFrame, v => modeIs((int)Math.Round(v(ModeKey))));
        bool Custom(Clip c, int localFrame, int index) => AnyInstance(c, defId, localFrame, v => (int)Math.Round(v(ModeKey)) == ModeCustom && index < (int)Math.Round(v(CountKey)));

        // The Mask effect (ClipMask) exists only for its shape: it starts as an ellipse, not Off
        bool clipMask = ClipMask.IsDefId(defId);
        var list = new List<ParamDef>(16 + MaxPoints)
        {
            new(ModeKey, "Mask", ParamKind.Choice, new ParamValue(clipMask ? ModeEllipse : ModeOff), 0, ModeNames.Length - 1, Choices: ModeNames),
            new(Prefix + "invert", "Mask Invert", ParamKind.Bool, ParamValue.Of(false), ShownWhenAt: (c, f) => On(c, f, m => m != ModeOff)),
            new(Prefix + "feather", "Mask Feather", ParamKind.Number, new ParamValue(0), 0, 100, 0, 50, Step: 0.1, Unit: "%", Decimals: 1, ShownWhenAt: (c, f) => On(c, f, m => m != ModeOff)),
            new(Prefix + "expand", "Mask Expansion", ParamKind.Number, new ParamValue(0), -100, 100, -50, 50, Step: 0.1, Unit: "%", Decimals: 1, ShownWhenAt: (c, f) => On(c, f, m => m != ModeOff)),
            new(Prefix + "opacity", "Mask Opacity", ParamKind.Number, new ParamValue(100), 0, 100, 0, 100, Step: 1, Unit: "%", Decimals: 0, ShownWhenAt: (c, f) => On(c, f, m => m != ModeOff)),
            new(Prefix + "center", "Mask Centre", ParamKind.Vector2, new ParamValue(0.5, 0.5), -1e6, 1e6, -0.5, 1.5, Step: 0.01, Decimals: 3, ShownWhenAt: (c, f) => On(c, f, m => m is ModeRectangle or ModeEllipse)),
            new(Prefix + "size", "Mask Size", ParamKind.Vector2, clipMask ? new ParamValue(0.6, 0.8) : new ParamValue(0.5, 0.5), 0, 100, 0, 2, Step: 0.01, Decimals: 3, ShownWhenAt: (c, f) => On(c, f, m => m is ModeRectangle or ModeEllipse)),
            new(Prefix + "rotation", "Mask Rotation", ParamKind.Number, new ParamValue(0), -36000, 36000, -360, 360, Step: 0.5, Unit: "°", Decimals: 1, ShownWhenAt: (c, f) => On(c, f, m => m is ModeRectangle or ModeEllipse)),
            new(Prefix + "round", "Mask Corner Radius", ParamKind.Number, new ParamValue(0), 0, 100, 0, 100, Step: 1, Unit: "%", Decimals: 0, ShownWhenAt: (c, f) => On(c, f, m => m == ModeRectangle)),
            new(CountKey, "Mask Points", ParamKind.Number, new ParamValue(4), 3, MaxPoints, 3, MaxPoints, Step: 1, Decimals: 0, ShownWhenAt: (c, f) => On(c, f, m => m == ModeCustom)),
            new(SmoothKey, "Mask Smooth Curve", ParamKind.Bool, ParamValue.Of(false), ShownWhenAt: (c, f) => On(c, f, m => m == ModeCustom)),
        };

        for (int i = 0; i < MaxPoints; i++)
        {
            int index = i;
            Vector2 d = DefaultCorners[Math.Min(i, DefaultCorners.Length - 1)];
            list.Add(new ParamDef(PointKey(i), "Mask Point " + (i + 1), ParamKind.Vector2, new ParamValue(d.X, d.Y), -1e6, 1e6, -0.5, 1.5, Step: 0.001, Decimals: 3, ShownWhenAt: (c, f) => Custom(c, f, index)));
        }
        return list;
    }

    /// <summary>True when the test passes for ANY instance of the effect on the clip (a clip can carry the same effect twice) at <paramref name="localFrame"/>.</summary>
    private static bool AnyInstance(Clip clip, string defId, int localFrame, Func<Func<string, double>, bool> test)
    {
        ClipEffects? effects = clip.Effects;
        if (effects == null)
            return false;
        foreach (EffectInstance inst in effects.Items)
        {
            if (!string.Equals(inst.Ref.DefId, defId, StringComparison.Ordinal))
                continue;
            EffectRef fx = inst.Ref;
            if (test(key => ClipEffects.Get(effects, fx, key, localFrame).X))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The mask of an effect at one frame, as the 16 floats the shader reads (see <c>SparkyMaskCoverage</c>), or null when it is off. <paramref name="points"/>: the vertices of a Custom mask
    /// (x, y pairs, picture units), starting at 0 (the renderer's host moves them into the layer's shared pool and fills in <see cref="PolyStartSlot"/>), null for the other shapes.
    /// </summary>
    public static float[]? Pack(Func<string, ParamValue> valueOf, out float[]? points)
    {
        points = null;
        int mode = (int)Math.Round(valueOf(ModeKey).X);
        if (mode <= ModeOff || mode > ModeCustom)
            return null;

        var h = new float[HeaderFloats];
        h[0] = mode;
        h[1] = valueOf(Prefix + "invert").X != 0.0 ? 1f : 0f;
        h[2] = (float)(Math.Clamp(valueOf(Prefix + "feather").X, 0.0, 100.0) / 100.0);
        h[3] = (float)(Math.Clamp(valueOf(Prefix + "expand").X, -100.0, 100.0) / 100.0);
        h[10] = (float)(Math.Clamp(valueOf(Prefix + "opacity").X, 0.0, 100.0) / 100.0);

        if (mode == ModeCustom)
        {
            int count = Math.Clamp((int)Math.Round(valueOf(CountKey).X), 3, MaxPoints);
            var control = new Vector2[count];
            for (int i = 0; i < count; i++)
            {
                ParamValue p = valueOf(PointKey(i));
                control[i] = new Vector2((float)p.X, (float)p.Y);
            }

            bool smooth = valueOf(SmoothKey).X != 0.0;
            Vector2[] outline = Outline(control, smooth);
            points = new float[outline.Length * 2];
            for (int i = 0; i < outline.Length; i++)
            {
                points[i * 2] = outline[i].X;
                points[(i * 2) + 1] = outline[i].Y;
            }
            h[12] = outline.Length;
            return h;
        }

        ParamValue c = valueOf(Prefix + "center");
        ParamValue s = valueOf(Prefix + "size");
        h[4] = (float)c.X;
        h[5] = (float)c.Y;
        h[6] = (float)(Math.Max(0.0, s.X) * 0.5);
        h[7] = (float)(Math.Max(0.0, s.Y) * 0.5);
        h[8] = (float)(valueOf(Prefix + "rotation").X * Math.PI / 180.0);
        h[9] = (float)(Math.Clamp(valueOf(Prefix + "round").X, 0.0, 100.0) / 100.0);
        return h;
    }


    /// <summary>The closed outline of a Custom mask as straight pieces: the points themselves, or (smooth) a Catmull-Rom curve through them. What the shader fills and what the viewer draws.</summary>
    public static Vector2[] Outline(Vector2[] control, bool smooth) => smooth && control.Length >= 3 ? Smooth(control) : control;

    /// <summary>A closed Catmull-Rom curve through the points, as straight pieces (<see cref="SmoothSteps"/> per edge).</summary>
    private static Vector2[] Smooth(Vector2[] p)
    {
        int n = p.Length;
        var result = new Vector2[n * SmoothSteps];
        int at = 0;
        for (int i = 0; i < n; i++)
        {
            Vector2 p0 = p[(i + n - 1) % n], p1 = p[i], p2 = p[(i + 1) % n], p3 = p[(i + 2) % n];
            for (int j = 0; j < SmoothSteps; j++)
            {
                float t = j / (float)SmoothSteps, t2 = t * t, t3 = t2 * t;
                result[at++] = 0.5f * ((2f * p1) + ((p2 - p0) * t) + (((2f * p0) - (5f * p1) + (4f * p2) - p3) * t2) + (((3f * p1) - p0 - (3f * p2) + p3) * t3));
            }
        }
        return result;
    }
}
