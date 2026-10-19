namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// One handle of the shadow resolution graph. <paramref name="Distance"/> is how far from the camera, 0..1 of the max shadow distance (0 = at the camera, 1 = at the max distance).
/// <paramref name="Quality"/> is the height in the graph, 0..1 between the min and the max shadow resolution (1 = the max resolution, 0 = the min resolution).
/// </summary>
public readonly record struct ShadowCurveHandle(float Distance, float Quality);

/// <summary>
/// The smooth curve through the handles of the shadow resolution graph (distance -> shadow resolution), built like the speed curve of the keyframes: two fixed ends and a few handles between them.
/// The curve always starts at the top left (at the camera: the Max resolution) and ends at the bottom right (at the max distance: the Min resolution); those two never move.
/// Handles between them can be added, moved and removed.
/// The curve is a monotone cubic through the handles, so it never overshoots a handle (no hidden bumps above or below the handles).
/// </summary>
public sealed class ShadowCurve
{
    /// <summary>The two fixed ends plus at most 32 handles between them (the keyframe speed curve allows 32 handles too).</summary>
    public const int MinHandles = 2, MaxHandles = 34;

    /// <summary>Closest two handles may be, as a fraction of the max distance (the same 2% as the keyframe speed curve).</summary>
    public const float MinGap = 0.02f;

    /// <summary>Lowest quality the renderer is given (the shadow there has texels up to 20 times bigger than at the sharpest). The graph itself goes down to 0.</summary>
    public const float MinQuality = 0.05f;

    /// <summary>The default graph: sharp at the camera, coarser with distance.</summary>
    public static ShadowCurveHandle[] Default() => [new(0f, 1f), new(0.1f, 0.7f), new(0.4f, 0.3f), new(1f, 0f)];

    private readonly ShadowCurveHandle[] _handles;
    private readonly float[] _tangents;

    /// <summary>The (sanitized) handles, in order of distance. Do not change the array.</summary>
    public ShadowCurveHandle[] Handles => _handles;

    private ShadowCurve(ShadowCurveHandle[] sanitized)
    {
        _handles = sanitized;
        _tangents = Tangents(sanitized);
    }

    /// <summary>Builds the curve of these handles (see <see cref="Sanitize"/>: a wrong list gives the default graph or a repaired one, never an exception).</summary>
    public static ShadowCurve Create(IReadOnlyList<ShadowCurveHandle>? handles) => new(Sanitize(handles));

    /// <summary>
    /// Makes any list of handles valid: values clamped, sorted by distance, the first one put at the top left (distance 0, quality 1) and the last at the bottom right (distance 1, quality 0), handles closer than <see cref="MinGap"/> dropped,
    /// the quality never rising from one handle to the next, at most <see cref="MaxHandles"/>. Fewer than <see cref="MinHandles"/> usable handles gives the default graph.
    /// </summary>
    public static ShadowCurveHandle[] Sanitize(IReadOnlyList<ShadowCurveHandle>? handles)
    {
        if (handles == null)
            return Default();

        List<ShadowCurveHandle> list = handles
            .Where(h => float.IsFinite(h.Distance) && float.IsFinite(h.Quality))
            .Select(h => new ShadowCurveHandle(Math.Clamp(h.Distance, 0f, 1f), Math.Clamp(h.Quality, 0f, 1f)))
            .OrderBy(h => h.Distance)
            .ToList();
        if (list.Count < MinHandles)
            return Default();

        list[0] = new ShadowCurveHandle(0f, 1f);
        list[^1] = new ShadowCurveHandle(1f, 0f);

        // Same rules as SpeedCurve.Build: handles between the ends are kept at least MinGap away from the ends and from each other,
        // and the quality never rises with distance (the keyframe curve's progress never runs backwards), so the curve cannot bump back up.
        List<ShadowCurveHandle> kept = [list[0]];
        for (int i = 1; i < list.Count - 1 && kept.Count < MaxHandles - 1; i++)
        {
            float distance = Math.Clamp(list[i].Distance, MinGap, 1f - MinGap);
            if (distance - kept[^1].Distance < MinGap - 1e-4f) // the graph clamps handles to exactly MinGap apart: float rounding must not drop them
                continue;
            kept.Add(new ShadowCurveHandle(distance, Math.Min(list[i].Quality, kept[^1].Quality)));
        }
        kept.Add(list[^1]);
        return kept.ToArray();
    }

    /// <summary>The height of the graph, 0..1, at a distance <paramref name="distance"/> (0..1 of the max distance).</summary>
    public float Eval(float distance)
    {
        ShadowCurveHandle[] h = _handles;
        int n = h.Length;
        if (distance <= h[0].Distance)
            return h[0].Quality;
        if (distance >= h[n - 1].Distance)
            return h[n - 1].Quality;

        int i = 0;
        while (i < n - 2 && distance > h[i + 1].Distance)
            i++;

        float width = h[i + 1].Distance - h[i].Distance;
        float t = (distance - h[i].Distance) / width;
        float t2 = t * t, t3 = t2 * t;
        float value = ((2 * t3) - (3 * t2) + 1) * h[i].Quality
                    + (t3 - (2 * t2) + t) * width * _tangents[i]
                    + ((-2 * t3) + (3 * t2)) * h[i + 1].Quality
                    + (t3 - t2) * width * _tangents[i + 1];
        return Math.Clamp(value, 0f, 1f);
    }

    /// <summary>
    /// The curve as <paramref name="count"/> quality values for the renderer, spaced evenly on the SQUARE ROOT of the distance (sample i sits at distance (i / (count - 1))^2),
    /// which is how the renderer reads them: it spends its shadow texels near the camera, where detail is seen.
    /// </summary>
    public float[] Sample(int count)
    {
        float[] samples = new float[count];
        for (int i = 0; i < count; i++)
        {
            float u = (float)i / (count - 1);
            samples[i] = Math.Max(MinQuality, Eval(u * u));
        }
        return samples;
    }

    /// <summary>Fritsch-Carlson tangents: the slope at each handle, limited so the curve stays monotone between neighbours.</summary>
    private static float[] Tangents(ShadowCurveHandle[] h)
    {
        int n = h.Length;
        float[] slope = new float[n - 1];
        for (int i = 0; i < n - 1; i++)
            slope[i] = (h[i + 1].Quality - h[i].Quality) / (h[i + 1].Distance - h[i].Distance);

        float[] m = new float[n];
        m[0] = slope[0];
        m[n - 1] = slope[n - 2];
        for (int i = 1; i < n - 1; i++)
            m[i] = slope[i - 1] * slope[i] <= 0f ? 0f : (slope[i - 1] + slope[i]) / 2f;

        for (int i = 0; i < n - 1; i++)
        {
            if (slope[i] == 0f)
            {
                m[i] = m[i + 1] = 0f;
                continue;
            }
            float a = m[i] / slope[i], b = m[i + 1] / slope[i];
            float s = (a * a) + (b * b);
            if (s > 9f)
            {
                float k = 3f / MathF.Sqrt(s);
                m[i] = k * a * slope[i];
                m[i + 1] = k * b * slope[i];
            }
        }
        return m;
    }
}
