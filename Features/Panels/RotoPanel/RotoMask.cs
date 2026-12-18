namespace SparkyEdit.RotoPanel;

using SparkyEdit.EffectsPanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>
/// Built-in rotoscoping cutout effect (<see cref="DefId"/> = <c>"fx.__roto"</c>).
/// Uses the GPU <c>SparkyMaskCoverage</c> pipeline so every roto mask is stored in <see cref="Clip.Effects"/>,
/// keyframed, undoable, and saved/loaded automatically, with up to <see cref="MaxPoints"/> (128) contour vertices.
/// </summary>
public static class RotoMask
{
    public const string EffectId = "__roto";
    public const string DefId = ShaderEffectDefinition.IdPrefix + EffectId;

    /// <summary>
    /// Default mask feather in percent of the picture height. The shader uses it as the HALF width of the soft edge, so the old
    /// default of 1.5 blurred the cutout edge by roughly +-10 px on 720p. Smart Brush contours already follow the real edge,
    /// so the default is a thin anti-aliasing edge (about 1.4 px each side on 720p); raise it in the effect panel for a softer cut.
    /// </summary>
    public const double DefaultFeatherPercent = 0.2;

    /// <summary>Maximum contour vertices for a rotoscope mask (128 * 3 smooth steps = 384 <= 1024 GPU pool).</summary>
    public const int MaxPoints = 128;
    private const int SmoothSteps = 3;

    /// <summary>
    /// Temporarily set to a clip ID during an offscreen unmasked readback for Smart Brush / propagation
    /// so <see cref="SceneBuilder"/> skips cutting out that clip for that single read.
    /// </summary>
    /// <remarks>
    /// Per THREAD: the caller sets it and builds the scene on the same thread. It used to be one global, so while Track / Redo built an unmasked scene on the UI thread the preview worker,
    /// building the picture on screen at the same moment, saw it too and drew that clip without its cutout for a frame (the flicker).
    /// </remarks>
    [ThreadStatic]
    public static int BypassClipId;

    private static readonly Vector2[] DefaultCorners = [new(0.3f, 0.3f), new(0.7f, 0.3f), new(0.7f, 0.7f), new(0.3f, 0.7f)];

    private const string CutoutShader = @"
// sparky:matte
float4 Effect(EffectInput e)
{
    if (g_TParams.y > 1.5)
    {
        float m = FetchMatte(e.uv);
        float expand = e.values.z;
        if (abs(expand) > 0.001)
            m = saturate(m + expand);
        if (e.values.y > 0.5)
            m = 1.0 - m;

        float3 rgb = e.color.rgb;
        if (m > 0.01 && m < 0.96)
        {
            float2 px = float2(1.0 / (1080.0 * max(e.aspect, 0.1)), 1.0 / 1080.0) * 2.5;
            float gx = FetchMatte(e.uv + float2(px.x, 0.0)) - FetchMatte(e.uv - float2(px.x, 0.0));
            float gy = FetchMatte(e.uv + float2(0.0, px.y)) - FetchMatte(e.uv - float2(0.0, px.y));
            float len = length(float2(gx, gy));
            if (len > 0.001)
            {
                float2 dir = float2(gx, gy) / len;
                if (e.values.y > 0.5) dir = -dir;
                float3 innerRgb = Fetch(e.uv + dir * px).rgb;
                rgb = lerp(rgb, innerRgb, saturate((1.0 - m) * 0.85));
            }
        }

        float op = saturate(e.values.w);
        if (e.values.x > 0.001)
        {
            float vis = lerp(e.values.x, 1.0, m * op);
            return float4(rgb * vis, e.color.a);
        }
        return float4(rgb, e.color.a * m * op);
    }

    if (e.values.x > 0.001)
        return float4(e.color.rgb * e.values.x, e.color.a);
    return float4(e.color.rgb, 0.0);
}
";

    public static readonly ShaderEffectDefinition Definition = new()
    {
        Id = EffectId,
        Name = "Rotoscope",
        Description = "Alpha cutout mask for rotoscoping.",
        Category = "Transform",
        Shader = CutoutShader,
        IsInternal = true,
        HasStrength = true,
    };

    /// <summary>Builds the parameter definitions for <see cref="DefId"/> with up to <see cref="MaxPoints"/> vertices.</summary>
    internal static List<ParamDef> BuildParams(string defId)
    {
        var list = new List<ParamDef>(16 + MaxPoints)
        {
            // The Effect Controls panel shows the matte rows only (invert, feather, expansion, opacity, smooth curve). The mode, the shape and the points are edited in the Rotoscoping panel.
            new(EffectMask.ModeKey, "Mask", ParamKind.Choice, new ParamValue(EffectMask.ModeOff), 0, 3, Choices: ["Off", "Rectangle", "Ellipse", "Custom"], PanelHidden: true),
            new(EffectMask.Prefix + "invert", "Invert Cutout", ParamKind.Bool, ParamValue.Of(false)),
            new(EffectMask.Prefix + "feather", "Feather", ParamKind.Number, new ParamValue(DefaultFeatherPercent), 0, 100, 0, 50, Step: 0.1, Unit: "%", Decimals: 1),
            new(EffectMask.Prefix + "expand", "Expansion", ParamKind.Number, new ParamValue(0), -100, 100, -50, 50, Step: 0.1, Unit: "%", Decimals: 1),
            new(EffectMask.Prefix + "opacity", "Opacity", ParamKind.Number, new ParamValue(100), 0, 100, 0, 100, Step: 1, Unit: "%", Decimals: 0),
            new(EffectMask.Prefix + "center", "Mask Centre", ParamKind.Vector2, new ParamValue(0.5, 0.5), -1e6, 1e6, -0.5, 1.5, Step: 0.01, Decimals: 3, PanelHidden: true),
            new(EffectMask.Prefix + "size", "Mask Size", ParamKind.Vector2, new ParamValue(0.5, 0.5), 0, 100, 0, 2, Step: 0.01, Decimals: 3, PanelHidden: true),
            new(EffectMask.Prefix + "rotation", "Mask Rotation", ParamKind.Number, new ParamValue(0), -36000, 36000, -360, 360, Step: 0.5, Unit: "°", Decimals: 1, PanelHidden: true),
            new(EffectMask.Prefix + "round", "Mask Corner Radius", ParamKind.Number, new ParamValue(0), 0, 100, 0, 100, Step: 1, Unit: "%", Decimals: 0, PanelHidden: true),
            new(EffectMask.CountKey, "Mask Points", ParamKind.Number, new ParamValue(4), 3, MaxPoints, 3, MaxPoints, Step: 1, Decimals: 0, PanelHidden: true),
            new(EffectMask.SmoothKey, "Smooth Curve", ParamKind.Bool, ParamValue.Of(false)),
        };

        for (int i = 0; i < MaxPoints; i++)
        {
            Vector2 d = DefaultCorners[Math.Min(i, DefaultCorners.Length - 1)];
            list.Add(new ParamDef(EffectMask.PointKey(i), "Mask Point " + (i + 1), ParamKind.Vector2, new ParamValue(d.X, d.Y), -1e6, 1e6, -0.5, 1.5, Step: 0.001, Decimals: 3, PanelHidden: true));
        }
        return list;
    }

    /// <summary>
    /// A cutout with a hole (the gap between an arm and the body) is ONE polygon: the outer boundary, a zero width bridge to the hole, the hole walked once, the bridge back.
    /// The bridge is marked by a repeated vertex: when a vertex equals the one before it, the edge that FOLLOWS is part of a bridge (it is walked twice, so the fill is unchanged,
    /// and the shader leaves it out of the edge distance so no hairline shows). True when the outline has such a marker.
    /// </summary>
    public static bool HasBridges(Vector2[] p)
    {
        int n = p.Length;
        for (int i = 0; i < n; i++)
        {
            if (p[i] == p[(i + 1) % n])
                return true;
        }
        return false;
    }

    /// <summary>True when the edge from <paramref name="p"/>[i] to the next vertex is a bridge edge (see <see cref="HasBridges"/>).</summary>
    public static bool IsBridgeEdge(Vector2[] p, int i)
    {
        int n = p.Length;
        return n >= 3 && p[(i + n - 1) % n] == p[i];
    }

    /// <summary>The outline with extra vertices (midpoints of its longest edges) until it has <paramref name="n"/>. An edge that follows a repeated vertex (a bridge) is never split.</summary>
    public static Vector2[] PadTo(Vector2[] c, int n)
    {
        if (c.Length >= n || c.Length < 3)
            return c;
        var l = new List<Vector2>(c);
        while (l.Count < n)
        {
            int best = -1, cnt = l.Count;
            float bestLen = -1f;
            for (int i = 0; i < cnt; i++)
            {
                Vector2 a = l[i];
                if (l[(i + cnt - 1) % cnt] == a)
                    continue;
                float d = Vector2.DistanceSquared(a, l[(i + 1) % cnt]);
                if (d > bestLen) { bestLen = d; best = i; }
            }
            if (best < 0)
                break;
            l.Insert(best + 1, (l[best] + l[(best + 1) % cnt]) * 0.5f);
        }
        return [.. l];
    }

    public static Vector2[] Outline(Vector2[] control, bool smooth) => smooth && control.Length >= 3 && !HasBridges(control) ? Smooth(control) : control;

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

    /// <summary>
    /// Packs a rotoscope mask at one frame into the 16-float header expected by <c>SparkyMaskCoverage</c>,
    /// returning <c>null</c> when the mask mode is Off.
    /// </summary>
    public static float[]? Pack(Func<string, ParamValue> valueOf, out float[]? points, out float opacity)
    {
        points = null;
        opacity = 0f;
        int mode = (int)Math.Round(valueOf(EffectMask.ModeKey).X);
        if (mode <= EffectMask.ModeOff || mode > EffectMask.ModeCustom)
            return null;

        var h = new float[EffectMask.HeaderFloats];
        h[0] = mode;
        bool userInvert = valueOf(EffectMask.Prefix + "invert").X != 0.0;
        h[1] = userInvert ? 0f : 1f; // inverted so SparkyMaskCoverage is 0 inside kept region, 1 outside
        h[2] = (float)(Math.Clamp(valueOf(EffectMask.Prefix + "feather").X, 0.0, 100.0) / 100.0);
        h[3] = (float)(Math.Clamp(valueOf(EffectMask.Prefix + "expand").X, -100.0, 100.0) / 100.0);
        opacity = (float)(Math.Clamp(valueOf(EffectMask.Prefix + "opacity").X, 0.0, 100.0) / 100.0);
        h[10] = 1f;

        if (mode == EffectMask.ModeCustom)
        {
            int count = Math.Clamp((int)Math.Round(valueOf(EffectMask.CountKey).X), 3, MaxPoints);
            var control = new Vector2[count];
            for (int i = 0; i < count; i++)
            {
                ParamValue p = valueOf(EffectMask.PointKey(i));
                control[i] = new Vector2((float)p.X, (float)p.Y);
            }

            bool smooth = valueOf(EffectMask.SmoothKey).X != 0.0;
            Vector2[] outline = Outline(control, smooth);
            points = new float[outline.Length * 2];
            for (int i = 0; i < outline.Length; i++)
            {
                points[i * 2] = outline[i].X;
                points[(i * 2) + 1] = outline[i].Y;
            }
            h[12] = outline.Length;
            h[13] = HasBridges(outline) ? 1f : 0f; // mask3.y: the polygon has bridge edges the shader leaves out of the edge distance
            return h;
        }

        ParamValue c = valueOf(EffectMask.Prefix + "center");
        ParamValue s = valueOf(EffectMask.Prefix + "size");
        h[4] = (float)c.X;
        h[5] = (float)c.Y;
        h[6] = (float)(Math.Max(0.0, s.X) * 0.5);
        h[7] = (float)(Math.Max(0.0, s.Y) * 0.5);
        h[8] = (float)(valueOf(EffectMask.Prefix + "rotation").X * Math.PI / 180.0);
        h[9] = (float)(Math.Clamp(valueOf(EffectMask.Prefix + "round").X, 0.0, 100.0) / 100.0);
        return h;
    }
}
