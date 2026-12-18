namespace SparkyEdit.Features.Cursors;

using System;
using System.Collections.Generic;
using System.Globalization;
using Vec2 = System.Numerics.Vector2;

/// <summary>
/// A cursor outline made of closed polygons, in cursor design units (a 32 x 32 grid, see <see cref="CursorShape.DesignSize"/>).
///
/// Build one from SVG-style path data with <see cref="Parse"/>. Supported commands: M L H V C Q Z (upper case =
/// absolute, lower case = relative). Curves are flattened into short line segments. Arcs (A) are not supported:
/// use <see cref="Circle"/> instead.
///
/// Subpaths are filled with the even-odd rule, so a subpath inside another one cuts a hole (see <see cref="Circle"/>
/// used twice for a ring). Parts that overlap should go into separate layers of the <see cref="CursorShape"/>.
/// </summary>
public sealed class CursorPath
{
    private readonly Vec2[][] _polygons;

    private CursorPath(Vec2[][] polygons) => _polygons = polygons;

    public IReadOnlyList<Vec2[]> Polygons => _polygons;

    // =====================================================================
    // BUILDING
    // =====================================================================

    /// <summary>Parses SVG-style path data, e.g. <c>"M13 7 H22 V25 H13 Z"</c>.</summary>
    public static CursorPath Parse(string d)
    {
        ArgumentNullException.ThrowIfNull(d);

        var polygons = new List<Vec2[]>();
        var current = new List<Vec2>();
        Vec2 pos = default;
        Vec2 start = default;
        char cmd = '\0';
        int i = 0;

        while (true)
        {
            SkipSeparators(d, ref i);
            if (i >= d.Length)
                break;

            char c = d[i];
            if (char.IsLetter(c))
            {
                i++;
                cmd = c;
                if (cmd is 'Z' or 'z')
                {
                    Flush(polygons, current);
                    pos = start;
                    cmd = '\0';
                }
                continue;
            }

            bool rel = char.IsLower(cmd);
            switch (char.ToUpperInvariant(cmd))
            {
                case 'M':
                {
                    Vec2 p = ReadPoint(d, ref i, pos, rel);
                    Flush(polygons, current);
                    current.Add(p);
                    pos = start = p;
                    cmd = rel ? 'l' : 'L'; // extra coordinate pairs after M are line-to's
                    break;
                }
                case 'L':
                {
                    Vec2 p = ReadPoint(d, ref i, pos, rel);
                    current.Add(p);
                    pos = p;
                    break;
                }
                case 'H':
                {
                    float x = ReadNumber(d, ref i);
                    pos = new Vec2(rel ? pos.X + x : x, pos.Y);
                    current.Add(pos);
                    break;
                }
                case 'V':
                {
                    float y = ReadNumber(d, ref i);
                    pos = new Vec2(pos.X, rel ? pos.Y + y : y);
                    current.Add(pos);
                    break;
                }
                case 'C':
                {
                    Vec2 p1 = ReadPoint(d, ref i, pos, rel);
                    Vec2 p2 = ReadPoint(d, ref i, pos, rel);
                    Vec2 p3 = ReadPoint(d, ref i, pos, rel);
                    const int steps = 12;
                    for (int s = 1; s <= steps; s++)
                    {
                        float t = (float)s / steps;
                        float u = 1f - t;
                        current.Add(u * u * u * pos + 3f * u * u * t * p1 + 3f * u * t * t * p2 + t * t * t * p3);
                    }
                    pos = p3;
                    break;
                }
                case 'Q':
                {
                    Vec2 p1 = ReadPoint(d, ref i, pos, rel);
                    Vec2 p2 = ReadPoint(d, ref i, pos, rel);
                    const int steps = 8;
                    for (int s = 1; s <= steps; s++)
                    {
                        float t = (float)s / steps;
                        float u = 1f - t;
                        current.Add(u * u * pos + 2f * u * t * p1 + t * t * p2);
                    }
                    pos = p2;
                    break;
                }
                default:
                    throw new FormatException($"Unsupported or missing path command '{cmd}' near index {i} in path data '{d}'.");
            }
        }

        Flush(polygons, current);
        return new CursorPath(polygons.ToArray());
    }

    /// <summary>A circle approximated by a polygon.</summary>
    public static CursorPath Circle(float cx, float cy, float radius, int segments = 40)
    {
        var pts = new Vec2[Math.Max(8, segments)];
        for (int k = 0; k < pts.Length; k++)
        {
            double a = 2.0 * Math.PI * k / pts.Length;
            pts[k] = new Vec2(cx + radius * (float)Math.Cos(a), cy + radius * (float)Math.Sin(a));
        }
        return new CursorPath([pts]);
    }

    /// <summary>Both paths in one (a hole where subpaths nest, because of the even-odd fill).</summary>
    public CursorPath Add(CursorPath other)
    {
        var all = new Vec2[_polygons.Length + other._polygons.Length][];
        _polygons.CopyTo(all, 0);
        other._polygons.CopyTo(all, _polygons.Length);
        return new CursorPath(all);
    }

    // =====================================================================
    // TRANSFORMS (each returns a new path)
    // =====================================================================

    public CursorPath Translate(float dx, float dy) => Map(p => new Vec2(p.X + dx, p.Y + dy));

    /// <summary>Mirrors left-right around the vertical line x = <paramref name="axisX"/>.</summary>
    public CursorPath MirrorX(float axisX) => Map(p => new Vec2((2f * axisX) - p.X, p.Y));

    /// <summary>Mirrors top-bottom around the horizontal line y = <paramref name="axisY"/>.</summary>
    public CursorPath MirrorY(float axisY) => Map(p => new Vec2(p.X, (2f * axisY) - p.Y));

    /// <summary>Rotates clockwise (as seen on screen) around a point.</summary>
    public CursorPath Rotate(float degrees, float cx, float cy)
    {
        float rad = degrees * (MathF.PI / 180f);
        float cos = MathF.Cos(rad);
        float sin = MathF.Sin(rad);
        return Map(p =>
        {
            float dx = p.X - cx;
            float dy = p.Y - cy;
            return new Vec2(cx + (dx * cos) - (dy * sin), cy + (dx * sin) + (dy * cos));
        });
    }

    private CursorPath Map(Func<Vec2, Vec2> f)
    {
        var result = new Vec2[_polygons.Length][];
        for (int k = 0; k < result.Length; k++)
        {
            var src = _polygons[k];
            var dst = new Vec2[src.Length];
            for (int j = 0; j < src.Length; j++)
                dst[j] = f(src[j]);
            result[k] = dst;
        }
        return new CursorPath(result);
    }

    // =====================================================================
    // PARSER HELPERS
    // =====================================================================

    private static void Flush(List<Vec2[]> polygons, List<Vec2> current)
    {
        if (current.Count >= 3)
            polygons.Add(current.ToArray());
        current.Clear();
    }

    private static Vec2 ReadPoint(string d, ref int i, Vec2 origin, bool relative)
    {
        float x = ReadNumber(d, ref i);
        float y = ReadNumber(d, ref i);
        return relative ? new Vec2(origin.X + x, origin.Y + y) : new Vec2(x, y);
    }

    private static void SkipSeparators(string d, ref int i)
    {
        while (i < d.Length && (char.IsWhiteSpace(d[i]) || d[i] == ','))
            i++;
    }

    private static float ReadNumber(string d, ref int i)
    {
        SkipSeparators(d, ref i);
        int s = i;

        if (i < d.Length && (d[i] == '-' || d[i] == '+'))
            i++;
        while (i < d.Length && (char.IsDigit(d[i]) || d[i] == '.'))
            i++;
        if (i < d.Length && (d[i] == 'e' || d[i] == 'E'))
        {
            i++;
            if (i < d.Length && (d[i] == '-' || d[i] == '+'))
                i++;
            while (i < d.Length && char.IsDigit(d[i]))
                i++;
        }

        if (i == s)
            throw new FormatException($"Expected a number at index {s} in path data '{d}'.");

        return float.Parse(d.AsSpan(s, i - s), NumberStyles.Float, CultureInfo.InvariantCulture);
    }
}
