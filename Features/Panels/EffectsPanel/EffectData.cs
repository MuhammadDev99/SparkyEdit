namespace SparkyEdit.EffectsPanel;

using Newtonsoft.Json.Linq;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;

/// <summary>
/// One CHANNEL of a custom control: a list of 2D points the control edits (the red curve of a Curves control). <see cref="Key"/> names it in the parameter keys, <see cref="Color"/> is the hex colour its tab and line use ("" = the theme's).
/// </summary>
public sealed record EffectControlChannel(string Key, string Name, string Color);

/// <summary>
/// A CUSTOM CONTROL an effect declares in its .speffect (<c>"controls"</c>): a widget the Effect Controls draw in place of plain slider rows, for values a slider cannot edit (a curve). <see cref="Type"/> picks the widget
/// (today <c>"curve"</c>). Its data is a list of 2D points per channel, up to <see cref="MaxPoints"/> each, stored as ordinary hidden parameters (see <see cref="EffectData"/>), so undo, saving, scripting and Link work on it
/// like on any parameter, and the shader reads the points through <c>SparkyDataPoint</c> / <c>SparkyCurve</c> (Native/SceneRenderer/Shaders/LayerShaders.h).
/// <para>
/// <c>"lut"</c>: a list of the 3D LUTs of the user's LUT folder (<see cref="UserLuts"/>) with an Import button. It edits ONE ordinary parameter of the effect, <see cref="Param"/> (declare it in "params" with "hidden": true),
/// which holds the LUT's slice in the image set <see cref="Texture"/> (a "lut" kind set on the folder <see cref="UserLuts.FolderName"/>). It has no channels and no pool data.
/// </para>
/// </summary>
public sealed record EffectControl(string Type, string Label, IReadOnlyList<EffectControlChannel> Channels, int MaxPoints, string Hint = "", string Param = "", string Texture = "")
{
    public const string Curve = "curve", Lut = "lut", ColorWheels = "colorwheels";

    public bool IsCurve => Type == Curve;
}

/// <summary>
/// Parsing, parameters and GPU packing of the custom controls of an effect.
/// <para>
/// .speffect: <c>"controls": [ { "type": "curve", "label": "Curve", "maxPoints": 16, "channels": [ { "key": "master", "name": "RGB" }, { "key": "red", "name": "R", "color": "#E24B4A" } ] } ]</c>.
/// Every channel adds the hidden parameters <c>data.&lt;key&gt;.count</c> (how many points are used) and <c>data.&lt;key&gt;.p1 .. pN</c> (the points, x and y in 0..1). A new channel starts as the identity line (0,0)-(1,1).
/// </para>
/// <para>
/// The shader's data (what <see cref="Pack"/> writes, read by <c>SparkyDataAt</c>): point 0 = (number of channels, 0); point 1 + b = (start, count) of channel b, counted from point 0; then the points of the channels in order.
/// The renderer's host moves them into the layer's shared pool (the one the Custom masks use) and fills in header slots <see cref="StartSlot"/> / <see cref="CountSlot"/>.
/// </para>
/// </summary>
public static class EffectData
{
    public const string Prefix = "data.";

    /// <summary>Most points a channel can have, whatever the .speffect asks for (the pool has 1024 points for the whole layer).</summary>
    public const int HardMaxPoints = 32;

    /// <summary>Header slots (mask3.z and mask3.w) that hold where the effect's data starts in the pool and how many points it has. Keep in step with LayerShaders.h.</summary>
    public const int StartSlot = 14, CountSlot = 15;

    /// <summary>Smallest gap between two neighbouring points' x (the shader divides by it).</summary>
    public const float MinGap = 0.0005f;

    public static string CountKey(string channel) => Prefix + channel + ".count";

    public static string PointKey(string channel, int index) => Prefix + channel + ".p" + (index + 1).ToString(CultureInfo.InvariantCulture);

    public static bool IsDataKey(string key) => key.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>The anchor parameter key for a curve control: its first channel's point count. All channels of the control share keyframes with this key.</summary>
    public static string ControlKey(EffectControl control) => CountKey(control.Channels[0].Key);

    /// <summary>Every hidden parameter key belonging to a curve control (every channel's count and point slots 0..MaxPoints-1).</summary>
    public static IReadOnlyList<string> AllKeys(EffectControl control)
    {
        if (!control.IsCurve)
            return [];
        var keys = new List<string>(control.Channels.Count * (1 + control.MaxPoints));
        foreach (EffectControlChannel ch in control.Channels)
        {
            keys.Add(CountKey(ch.Key));
            for (int i = 0; i < control.MaxPoints; i++)
                keys.Add(PointKey(ch.Key, i));
        }
        return keys;
    }

    /// <summary>Returns the curve control whose anchor key is <paramref name="key"/>, or null.</summary>
    public static EffectControl? FindCurveControlByAnchor(string effectDefId, string key)
    {
        if (!IsDataKey(key) || EffectLibrary.Find(effectDefId) is not { Controls.Count: > 0 } def)
            return null;
        foreach (EffectControl control in def.Controls)
        {
            if (control.IsCurve && string.Equals(ControlKey(control), key, StringComparison.Ordinal))
                return control;
        }
        return null;
    }

    /// <summary>Returns the curve control that owns <paramref name="key"/> (either count or any point slot of any channel), or null.</summary>
    public static EffectControl? FindCurveControlByAnyKey(string effectDefId, string key)
    {
        if (!IsDataKey(key) || EffectLibrary.Find(effectDefId) is not { Controls.Count: > 0 } def)
            return null;
        foreach (EffectControl control in def.Controls)
        {
            if (!control.IsCurve)
                continue;
            foreach (EffectControlChannel ch in control.Channels)
            {
                if (string.Equals(key, CountKey(ch.Key), StringComparison.Ordinal) || TryParsePointKey(ch.Key, key, out _))
                    return control;
            }
        }
        return null;
    }

    /// <summary>Parses a point key like <c>data.master.p3</c> into its 0-based slot index (2).</summary>
    public static bool TryParsePointKey(string channelKey, string paramKey, out int slot)
    {
        slot = -1;
        string prefix = Prefix + channelKey + ".p";
        if (!paramKey.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        if (!int.TryParse(paramKey.AsSpan(prefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out int oneBased) || oneBased < 1)
            return false;
        slot = oneBased - 1;
        return true;
    }

    /// <summary>Reads <c>"controls"</c>. Bad input throws (the library logs the file and leaves the effect out).</summary>
    public static IReadOnlyList<EffectControl> Parse(JToken? token)
    {
        if (token is not JArray arr || arr.Count == 0)
            return [];

        var list = new List<EffectControl>(arr.Count);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (JToken t in arr)
        {
            string type = ((string?)t["type"] ?? string.Empty).Trim().ToLowerInvariant();
            if (type == EffectControl.Lut)
            {
                string param = ((string?)t["param"] ?? string.Empty).Trim();
                string texture = ((string?)t["texture"] ?? string.Empty).Trim();
                if (param.Length == 0 || texture.Length == 0)
                    throw new System.IO.InvalidDataException("a \"lut\" control needs \"param\" (the hidden parameter that holds the chosen LUT) and \"texture\" (the name of its \"lut\" texture set)");
                list.Add(new EffectControl(type, (string?)t["label"] ?? "LUT", [], 0, (string?)t["hint"] ?? string.Empty, param, texture));
                continue;
            }
            if (type == EffectControl.ColorWheels)
            {
                list.Add(new EffectControl(type, (string?)t["label"] ?? "Color Wheels", [], 0, (string?)t["hint"] ?? string.Empty));
                continue;
            }
            if (type != EffectControl.Curve)
                throw new System.IO.InvalidDataException($"a control has the unknown type \"{type}\" (known: curve, lut, colorwheels)");
            int max = Math.Clamp((int?)t["maxPoints"] ?? 16, 2, HardMaxPoints);
            var channels = new List<EffectControlChannel>();
            if (t["channels"] is JArray ca)
            {
                foreach (JToken c in ca)
                {
                    string key = ((string?)c["key"] ?? string.Empty).Trim();
                    if (key.Length == 0 || key.Any(ch => !(char.IsLetterOrDigit(ch) || ch == '_')))
                        throw new System.IO.InvalidDataException("a control channel needs a \"key\" of letters, digits and _");
                    if (!keys.Add(key))
                        throw new System.IO.InvalidDataException($"the channel key \"{key}\" is used twice");
                    channels.Add(new EffectControlChannel(key, (string?)c["name"] ?? key, (string?)c["color"] ?? string.Empty));
                }
            }
            if (channels.Count == 0)
                throw new System.IO.InvalidDataException("a control needs at least one channel");
            list.Add(new EffectControl(type, (string?)t["label"] ?? "Curve", channels, max, (string?)t["hint"] ?? string.Empty));
        }
        return list;
    }

    public static JToken ToJson(IReadOnlyList<EffectControl> controls)
    {
        var arr = new JArray();
        foreach (EffectControl c in controls)
        {
            var o = new JObject { ["type"] = c.Type, ["label"] = c.Label };
            if (c.Hint.Length > 0)
                o["hint"] = c.Hint;
            if (!c.IsCurve)
            {
                o["param"] = c.Param;
                o["texture"] = c.Texture;
                arr.Add(o);
                continue;
            }
            o["maxPoints"] = c.MaxPoints;
            var ch = new JArray();
            foreach (EffectControlChannel k in c.Channels)
            {
                var co = new JObject { ["key"] = k.Key, ["name"] = k.Name };
                if (k.Color.Length > 0)
                    co["color"] = k.Color;
                ch.Add(co);
            }
            o["channels"] = ch;
            arr.Add(o);
        }
        return arr;
    }

    /// <summary>The default point of slot <paramref name="index"/>: the identity line's two ends, every later slot (unused until the count grows) on the top end.</summary>
    public static Vector2 DefaultPoint(int index) => index == 0 ? new Vector2(0f, 0f) : new Vector2(1f, 1f);

    /// <summary>The hidden parameters of every channel of every control (they are data, not rows: the control's widget edits them).</summary>
    internal static List<ParamDef> BuildParams(IReadOnlyList<EffectControl> controls)
    {
        var list = new List<ParamDef>();
        foreach (EffectControl control in controls)
        {
            if (!control.IsCurve)
                continue; // a "lut" control edits a parameter the effect declares itself
            foreach (EffectControlChannel ch in control.Channels)
            {
                list.Add(new ParamDef(CountKey(ch.Key), control.Label + " " + ch.Name + " Points", ParamKind.Number, new ParamValue(2), 0, control.MaxPoints, 0, control.MaxPoints, Step: 1, Decimals: 0, Animatable: true, PanelHidden: true));
                for (int i = 0; i < control.MaxPoints; i++)
                {
                    Vector2 d = DefaultPoint(i);
                    list.Add(new ParamDef(PointKey(ch.Key, i), control.Label + " " + ch.Name + " Point " + (i + 1), ParamKind.Vector2, new ParamValue(d.X, d.Y), 0, 1, 0, 1, Step: 0.001, Decimals: 3, PanelHidden: true));
                }
            }
        }
        return list;
    }

    /// <summary>The points of one channel as the shader will see them: the used points, sorted by x, no two closer than <see cref="MinGap"/>, x and y in 0..1.</summary>
    public static Vector2[] ChannelPoints(EffectControl control, EffectControlChannel channel, Func<string, ParamValue> valueOf)
    {
        int n = Math.Clamp((int)Math.Round(valueOf(CountKey(channel.Key)).X), 0, control.MaxPoints);
        var pts = new Vector2[n];
        for (int i = 0; i < n; i++)
        {
            ParamValue p = valueOf(PointKey(channel.Key, i));
            pts[i] = new Vector2(Math.Clamp((float)p.X, 0f, 1f), Math.Clamp((float)p.Y, 0f, 1f));
        }
        return Normalize(pts);
    }

    /// <summary>
    /// Interpolates two normalized curves at <paramref name="u"/> in 0..1. When both curves have the same point count, corresponding points are lerped;
    /// otherwise the blended curve is sampled at the deduplicated union of X coordinates (or uniformly if that exceeds <paramref name="maxPoints"/>).
    /// </summary>
    public static Vector2[] InterpolateCurves(Vector2[] a, Vector2[] b, float u, int maxPoints)
    {
        if (u <= 0f)
            return a;
        if (u >= 1f)
            return b;

        if (a.Length == b.Length)
        {
            var res = new Vector2[a.Length];
            for (int i = 0; i < a.Length; i++)
                res[i] = new Vector2(Math.Clamp(a[i].X + ((b[i].X - a[i].X) * u), 0f, 1f), Math.Clamp(a[i].Y + ((b[i].Y - a[i].Y) * u), 0f, 1f));
            return Normalize(res);
        }

        var allX = new List<float>(a.Length + b.Length);
        foreach (Vector2 p in a)
            allX.Add(p.X);
        foreach (Vector2 p in b)
            allX.Add(p.X);
        allX.Sort();

        var xs = new List<float>(allX.Count);
        foreach (float x in allX)
        {
            if (xs.Count == 0 || x - xs[^1] >= MinGap * 2f)
                xs.Add(x);
        }

        if (xs.Count <= maxPoints)
        {
            var res = new Vector2[xs.Count];
            for (int i = 0; i < xs.Count; i++)
            {
                float x = xs[i];
                float y = (CurveMath.Eval(a, x) * (1f - u)) + (CurveMath.Eval(b, x) * u);
                res[i] = new Vector2(x, Math.Clamp(y, 0f, 1f));
            }
            return Normalize(res);
        }

        int n = Math.Max(2, maxPoints);
        var uniform = new Vector2[n];
        for (int i = 0; i < n; i++)
        {
            float x = i / (float)(n - 1);
            float y = (CurveMath.Eval(a, x) * (1f - u)) + (CurveMath.Eval(b, x) * u);
            uniform[i] = new Vector2(x, Math.Clamp(y, 0f, 1f));
        }
        return Normalize(uniform);
    }

    /// <summary>Keyframe-aware channel evaluation: interpolates between adjacent curve keyframes and applies any live point scrub.</summary>
    public static Vector2[] ChannelPoints(
        EffectControl control,
        EffectControlChannel channel,
        ClipEffects? effects,
        EffectRef fx,
        int localFrame,
        Func<string, ParamValue> valueOf,
        EffectScrubSession? scrub = null)
    {
        string anchor = ControlKey(control);
        IReadOnlyList<Keyframe> keys = ClipEffects.IsAnimated(effects, fx, anchor) ? ClipEffects.KeysOf(effects, fx, anchor) : [];
        if (keys.Count == 0)
            return ChannelPoints(control, channel, valueOf);

        Vector2[] AtKey(int keyFrame)
        {
            int n = Math.Clamp((int)Math.Round(ClipEffects.Get(effects, fx, CountKey(channel.Key), keyFrame).X), 0, control.MaxPoints);
            var pts = new Vector2[n];
            for (int i = 0; i < n; i++)
            {
                ParamValue p = ClipEffects.Get(effects, fx, PointKey(channel.Key, i), keyFrame);
                pts[i] = new Vector2(Math.Clamp((float)p.X, 0f, 1f), Math.Clamp((float)p.Y, 0f, 1f));
            }
            return Normalize(pts);
        }

        Vector2[] result;
        if (localFrame <= keys[0].Frame)
        {
            result = AtKey(keys[0].Frame);
        }
        else if (localFrame >= keys[^1].Frame)
        {
            result = AtKey(keys[^1].Frame);
        }
        else
        {
            int lo = 0;
            int hi = keys.Count - 1;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) >> 1;
                if (keys[mid].Frame <= localFrame)
                    lo = mid;
                else
                    hi = mid - 1;
            }
            Keyframe a = keys[lo];
            Keyframe b = keys[lo + 1];
            if (localFrame == a.Frame || a.Out == Interpolation.Hold || b.Frame <= a.Frame)
            {
                result = AtKey(a.Frame);
            }
            else
            {
                double t = (localFrame - a.Frame) / (double)(b.Frame - a.Frame);
                if (a.Curve != null)
                    t = a.Curve.Ease(t);
                else if (a.Out == Interpolation.Smooth)
                    t = t * t * (3.0 - (2.0 * t));
                result = InterpolateCurves(AtKey(a.Frame), AtKey(b.Frame), (float)Math.Clamp(t, 0.0, 1.0), control.MaxPoints);
            }
        }

        if (scrub != null && scrub.Mask != Components.None && scrub.Effect == fx
            && TryParsePointKey(channel.Key, scrub.ParamKey, out int slot) && slot >= 0 && slot < result.Length)
        {
            var copy = new Vector2[result.Length];
            Array.Copy(result, copy, result.Length);
            copy[slot] = new Vector2(Math.Clamp((float)scrub.Preview.X, 0f, 1f), Math.Clamp((float)scrub.Preview.Y, 0f, 1f));
            result = Normalize(copy);
        }

        return result;
    }

    /// <summary>Evaluates every channel of a curve control at <paramref name="localFrame"/> into a complete list of (key, value) pairs (padding unused point slots with defaults).</summary>
    public static List<(string Key, ParamValue Value)> SnapshotCurve(ClipEffects? effects, EffectRef fx, EffectControl control, int localFrame)
    {
        var values = new List<(string Key, ParamValue Value)>(control.Channels.Count * (1 + control.MaxPoints));
        foreach (EffectControlChannel ch in control.Channels)
        {
            Vector2[] pts = ChannelPoints(control, ch, effects, fx, localFrame, k => ClipEffects.Get(effects, fx, k, localFrame));
            values.Add((CountKey(ch.Key), new ParamValue(pts.Length)));
            for (int i = 0; i < control.MaxPoints; i++)
            {
                Vector2 v = i < pts.Length ? pts[i] : DefaultPoint(i);
                values.Add((PointKey(ch.Key, i), new ParamValue(v.X, v.Y)));
            }
        }
        return values;
    }

    /// <summary>Sorts by x (stable) and keeps neighbours at least <see cref="MinGap"/> apart, so the curve is a function of x.</summary>
    public static Vector2[] Normalize(Vector2[] pts)
    {
        Vector2[] sorted = pts.Select((p, i) => (p, i)).OrderBy(t => t.p.X).ThenBy(t => t.i).Select(t => t.p).ToArray();
        for (int i = 1; i < sorted.Length; i++)
        {
            if (sorted[i].X < sorted[i - 1].X + MinGap)
                sorted[i] = new Vector2(Math.Min(1f, sorted[i - 1].X + MinGap), sorted[i].Y);
        }
        return sorted;
    }

    /// <summary>The shader's data for every control of the effect (see the class comment for the layout), or null when it has none.</summary>
    public static float[]? Pack(IReadOnlyList<EffectControl> controls, Func<string, ParamValue> valueOf) =>
        PackBlocks(controls, (control, ch) => ChannelPoints(control, ch, valueOf));

    /// <summary>Keyframe-aware shader data packing for every control of the effect.</summary>
    public static float[]? Pack(
        IReadOnlyList<EffectControl> controls,
        ClipEffects? effects,
        EffectRef fx,
        int localFrame,
        Func<string, ParamValue> valueOf,
        EffectScrubSession? scrub = null) =>
        PackBlocks(controls, (control, ch) => ChannelPoints(control, ch, effects, fx, localFrame, valueOf, scrub));

    private static float[]? PackBlocks(IReadOnlyList<EffectControl> controls, Func<EffectControl, EffectControlChannel, Vector2[]> readChannel)
    {
        var blocks = new List<Vector2[]>();
        foreach (EffectControl control in controls)
        {
            if (!control.IsCurve)
                continue;
            foreach (EffectControlChannel ch in control.Channels)
                blocks.Add(readChannel(control, ch));
        }
        if (blocks.Count == 0)
            return null;

        int total = 1 + blocks.Count + blocks.Sum(b => b.Length);
        var data = new float[total * 2];
        data[0] = blocks.Count;
        int start = 1 + blocks.Count;
        for (int b = 0; b < blocks.Count; b++)
        {
            data[(1 + b) * 2] = start;
            data[((1 + b) * 2) + 1] = blocks[b].Length;
            for (int i = 0; i < blocks[b].Length; i++)
            {
                data[(start + i) * 2] = blocks[b][i].X;
                data[((start + i) * 2) + 1] = blocks[b][i].Y;
            }
            start += blocks[b].Length;
        }
        return data;
    }
}

/// <summary>
/// The curve the shader draws (<c>SparkyCurve</c> in Native/SceneRenderer/Shaders/LayerShaders.h) on the CPU: a monotone cubic (Fritsch-Carlson) through points sorted by x, so it never overshoots between two points.
/// The Effect Controls draw the curve with this, the self test checks it. Same formulas as the shader: change them together.
/// </summary>
public static class CurveMath
{
    public static float Eval(IReadOnlyList<Vector2> p, float x)
    {
        int n = p.Count;
        if (n <= 0)
            return x;
        if (n == 1 || x <= p[0].X)
            return p[0].Y;
        if (x >= p[n - 1].X)
            return p[n - 1].Y;

        int k = 0;
        for (int i = 1; i < n - 1; i++)
        {
            if (x >= p[i].X)
                k = i;
        }

        Vector2 p0 = p[k], p1 = p[k + 1];
        float h = Math.Max(p1.X - p0.X, 0.00001f);
        float d = (p1.Y - p0.Y) / h;
        float m0 = Slope(p, n, k), m1 = Slope(p, n, k + 1);
        if (Math.Abs(d) < 0.0000001f)
        {
            m0 = 0f;
            m1 = 0f;
        }
        else
        {
            float a = m0 / d, c = m1 / d, s = (a * a) + (c * c);
            if (s > 9f)
            {
                float lim = 3f / MathF.Sqrt(s);
                m0 = lim * a * d;
                m1 = lim * c * d;
            }
        }

        float t = Math.Clamp((x - p0.X) / h, 0f, 1f), t2 = t * t, t3 = t2 * t;
        return (((2f * t3) - (3f * t2) + 1f) * p0.Y) + ((t3 - (2f * t2) + t) * h * m0) + (((-2f * t3) + (3f * t2)) * p1.Y) + ((t3 - t2) * h * m1);
    }

    private static float Slope(IReadOnlyList<Vector2> p, int n, int j)
    {
        Vector2 c = p[j];
        if (j == 0)
            return (p[1].Y - c.Y) / Math.Max(p[1].X - c.X, 0.00001f);
        Vector2 pv = p[j - 1];
        if (j == n - 1)
            return (c.Y - pv.Y) / Math.Max(c.X - pv.X, 0.00001f);
        Vector2 nx = p[j + 1];
        float d0 = (c.Y - pv.Y) / Math.Max(c.X - pv.X, 0.00001f);
        float d1 = (nx.Y - c.Y) / Math.Max(nx.X - c.X, 0.00001f);
        return d0 * d1 <= 0f ? 0f : (d0 + d1) * 0.5f;
    }
}
