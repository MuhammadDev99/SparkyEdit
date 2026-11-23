// Stage 11 Showcase: 3D Cylindrical Page Curl with shaded back side
float radius = Math.Clamp(ctx.Param(0, 1.6f), 0.5f, 3.5f);
float angleDeg = ctx.Param(1, 15f);
float sheen = ctx.Param(2, 0.30f);

float w = ctx.WorldWidth;
float h = ctx.WorldHeight;
float fov = 45f;
float fitDist = ctx.FitCameraDistance(fov);

// Clip B sits flat slightly behind the curling page
ctx.AddPlane(ctx.To, w, h, name: "page_under")
    .Material(0.05f, 24f, unlit: true)
    .Key(0f, new Vector3(0f, 0f, -0.04f))
    .Key(1f, new Vector3(0f, 0f, 0f));

// Curl axis direction in XY plane
float ang = angleDeg * (MathF.PI / 180f);
Vector2 axisDir = new(MathF.Cos(ang), MathF.Sin(ang));   // direction the fold line travels (right -> left)
Vector2 alongDir = new(-axisDir.Y, axisDir.X);           // direction along the cylinder axis

// Compute projection range of the 4 corners onto axisDir
float maxProj = MathF.Abs(axisDir.X) * (w * 0.5f) + MathF.Abs(axisDir.Y) * (h * 0.5f);

// Start: the fold line sits right on the page's far edge, so the peel begins with the first frame.
float startLine = maxProj + 0.02f;

// End: the first fold line position at which NO part of the page (flat front, curl cylinder, flipped back) is still inside the frame.
// The page lifts toward the camera (up to z = 2 * radius), where the frame edge is closer to the centre: maxProj * (fitDist - z) / fitDist.
// (The old end, -maxProj - PI * radius - 0.5 * radius, was far outside the frame, so the page was already gone at about 60 % of the transition.)
float endLine = float.MaxValue;
for (int i = 0; i <= 128; i++)
{
    float th = MathF.PI * i / 128f;
    float lift = radius * (1f - MathF.Cos(th));
    float limit = -maxProj * (1f - lift / fitDist) - radius * MathF.Sin(th);
    endLine = MathF.Min(endLine, limit);
}
endLine -= 0.05f;

// Animated double-sided curling grid (front shows Clip A, back sheet gets flipped normals catching studio light)
var page = ctx.AddAnimatedMesh(28, t =>
{
    float e = SceneEase.Eval(SceneEase.Smooth, t); // gentler than InOutCubic: the peel is visibly moving for the whole transition
    float line = startLine + (endLine - startLine) * e;

    return Mesh.Grid(w, h, 36, 20, (u, v) =>
    {
        float x = (u - 0.5f) * w;
        float y = (0.5f - v) * h;
        Vector2 p2 = new(x, y);

        float d = Vector2.Dot(p2, axisDir) - line; // > 0 means past the fold line (curled)
        float along = Vector2.Dot(p2, alongDir);

        if (d <= 0f)
        {
            return (new Vector3(x, y, 0.01f), Vector3.UnitZ);
        }

        float arcLen = MathF.PI * radius;
        float s, z;
        Vector3 n;
        if (d <= arcLen)
        {
            float theta = d / radius; // 0 .. pi
            s = line + radius * MathF.Sin(theta);
            z = 0.01f + radius * (1f - MathF.Cos(theta));
            float nx = -MathF.Sin(theta) * axisDir.X;
            float ny = -MathF.Sin(theta) * axisDir.Y;
            float nz = MathF.Cos(theta);
            n = new Vector3(nx, ny, nz);
        }
        else
        {
            float rem = d - arcLen;
            s = line - rem;
            z = 0.01f + 2f * radius;
            n = -Vector3.UnitZ;
        }

        Vector2 final2 = axisDir * s + alongDir * along;
        return (new Vector3(final2.X, final2.Y, z), n);
    }, doubleSided: true, backOffset: 0.018f);
}, ctx.From, "page_curl")
    .Material(0.15f + sheen * 0.45f, 32f + sheen * 48f)
    .Key(0f, Vector3.Zero, Vector3.Zero, Vector3.One, 1f)
    .Key(0.92f, Vector3.Zero, Vector3.Zero, Vector3.One, 1f)
    .Key(1f, Vector3.Zero, Vector3.Zero, Vector3.One, 0f);

ctx.Camera()
    .Key(0f, new Vector3(0f, 0f, fitDist), Vector3.Zero, fov)
    .Key(1f, new Vector3(0f, 0f, fitDist), Vector3.Zero, fov);
