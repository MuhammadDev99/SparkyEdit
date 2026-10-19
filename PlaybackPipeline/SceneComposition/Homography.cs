namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Numerics;

/// <summary>
/// 2D projective maps (3x3, column-vector convention: [X Y W] = H * [x y 1]). Pure maths, no GPU and no UI.
/// Used by the corner pin: the pinned picture is a homography of the layer's rectangle, folded into the model matrix (see
/// <see cref="SceneBuilder"/>), and the viewer's pin handles use the inverse to turn a mouse position back into a pin value.
/// </summary>
public readonly struct Homography
{
    // Row-major: a b c / d e f / g h i
    public readonly double A, B, C, D, E, F, G, H, I;

    public Homography(double a, double b, double c, double d, double e, double f, double g, double h, double i)
    {
        A = a; B = b; C = c;
        D = d; E = e; F = f;
        G = g; H = h; I = i;
    }

    public static Homography Identity => new(1, 0, 0, 0, 1, 0, 0, 0, 1);

    /// <summary>
    /// The map from the unit square to a quad: (0,0) -> p0, (1,0) -> p1, (1,1) -> p2, (0,1) -> p3 (Heckbert). Null when the quad is degenerate
    /// (collapsed to a line or a point), which has no inverse and cannot be drawn.
    /// </summary>
    public static Homography? SquareToQuad(Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3)
        => SquareToQuad(p0.X, p0.Y, p1.X, p1.Y, p2.X, p2.Y, p3.X, p3.Y);

    public static Homography? SquareToQuad(double x0, double y0, double x1, double y1, double x2, double y2, double x3, double y3)
    {
        double dx1 = x1 - x2, dx2 = x3 - x2, dx3 = x0 - x1 + x2 - x3;
        double dy1 = y1 - y2, dy2 = y3 - y2, dy3 = y0 - y1 + y2 - y3;

        double g, h;
        if (Math.Abs(dx3) < 1e-12 && Math.Abs(dy3) < 1e-12)
        {
            g = 0.0;
            h = 0.0; // a parallelogram: the map is affine
        }
        else
        {
            double den = dx1 * dy2 - dx2 * dy1;
            if (Math.Abs(den) < 1e-12)
                return null;
            g = (dx3 * dy2 - dx2 * dy3) / den;
            h = (dx1 * dy3 - dx3 * dy1) / den;
        }

        var result = new Homography(
            x1 - x0 + g * x1, x3 - x0 + h * x3, x0,
            y1 - y0 + g * y1, y3 - y0 + h * y3, y0,
            g, h, 1.0);

        // A quad that folds over itself or collapses has no usable inverse
        return Math.Abs(result.Determinant()) < 1e-12 ? null : result;
    }

    public double Determinant() => A * (E * I - F * H) - B * (D * I - F * G) + C * (D * H - E * G);

    public Homography? Inverse()
    {
        double det = Determinant();
        if (Math.Abs(det) < 1e-12)
            return null;
        double k = 1.0 / det;
        return new Homography(
            (E * I - F * H) * k, (C * H - B * I) * k, (B * F - C * E) * k,
            (F * G - D * I) * k, (A * I - C * G) * k, (C * D - A * F) * k,
            (D * H - E * G) * k, (B * G - A * H) * k, (A * E - B * D) * k);
    }

    /// <summary>this * other: other is applied first, then this.</summary>
    public Homography Then(Homography other) => Multiply(this, other);

    public static Homography Multiply(Homography l, Homography r) => new(
        l.A * r.A + l.B * r.D + l.C * r.G, l.A * r.B + l.B * r.E + l.C * r.H, l.A * r.C + l.B * r.F + l.C * r.I,
        l.D * r.A + l.E * r.D + l.F * r.G, l.D * r.B + l.E * r.E + l.F * r.H, l.D * r.C + l.E * r.F + l.F * r.I,
        l.G * r.A + l.H * r.D + l.I * r.G, l.G * r.B + l.H * r.E + l.I * r.H, l.G * r.C + l.H * r.F + l.I * r.I);

    /// <summary>Maps a point (with the divide by W). Null when the point goes to infinity.</summary>
    public Vector2? Apply(double x, double y)
    {
        double w = G * x + H * y + I;
        if (Math.Abs(w) < 1e-12)
            return null;
        return new Vector2((float)((A * x + B * y + C) / w), (float)((D * x + E * y + F) / w));
    }

    /// <summary>
    /// The same map as a 4x4 matrix for System.Numerics (row vectors: [x y z 1] * M = [X Y z W]). Z passes through unchanged and W carries the
    /// projective divide, which the renderer (and the perspective camera, which only adds to W) already handles.
    /// </summary>
    public Matrix4x4 ToMatrix4x4()
    {
        Matrix4x4 m = Matrix4x4.Identity;
        m.M11 = (float)A; m.M12 = (float)D; m.M14 = (float)G;
        m.M21 = (float)B; m.M22 = (float)E; m.M24 = (float)H;
        m.M41 = (float)C; m.M42 = (float)F; m.M44 = (float)I;
        return m;
    }
}
