// Stage 11 Showcase: 3D Origami Accordion Fold
int panels = Math.Clamp((int)MathF.Round(ctx.Param(0, 4f)), 2, 8);
int dir = (int)MathF.Round(ctx.Param(1, 0f)); // 0 = fold to left edge, 1 = fold to right edge
float sheen = ctx.Param(2, 0.35f);

float w = ctx.WorldWidth;
float h = ctx.WorldHeight;
float fov = 46f;
float fitDist = ctx.FitCameraDistance(fov);

// Clip B sits cleanly behind the folding sheet
ctx.AddPlane(ctx.To, w, h, name: "fold_under")
    .Material(0.05f, 24f, unlit: true)
    .Key(0f, new Vector3(0f, 0f, -0.05f))
    .Key(1f, new Vector3(0f, 0f, 0f));

float panelW = w / panels;
bool toRight = dir == 1;

// Build each panel as a separate sharp-creased mesh so every fold crease has crisp directional normals
for (int p = 0; p < panels; p++)
{
    int panelIndex = p;
    float u0 = (float)panelIndex / panels;
    float u1 = (float)(panelIndex + 1) / panels;

    ctx.AddAnimatedMesh(24, t =>
    {
        float e = SceneEase.Eval(SceneEase.InOutCubic, t);
        float angle = e * (MathF.PI * 0.495f); // 0 -> ~89 degrees
        float cosA = MathF.Cos(angle);
        float sinA = MathF.Sin(angle);

        // Compute horizontal hinge positions of this panel (anchored to left or right edge)
        int k = toRight ? (panels - 1 - panelIndex) : panelIndex;
        float anchorX = toRight ? (w * 0.5f) : (-w * 0.5f);
        float sign = toRight ? -1f : 1f;

        float xNear = anchorX + sign * (k * panelW * cosA);
        float xFar = anchorX + sign * ((k + 1) * panelW * cosA);
        float zNear = (k % 2 == 0) ? 0.02f : (0.02f + panelW * sinA);
        float zFar = ((k + 1) % 2 == 0) ? 0.02f : (0.02f + panelW * sinA);

        // Left/right vertices in world X
        float xl = toRight ? xFar : xNear;
        float zl = toRight ? zFar : zNear;
        float xr = toRight ? xNear : xFar;
        float zr = toRight ? zNear : zFar;

        // Compute outward face normal from right-edge vector x up-vector
        Vector3 rightVec = new(xr - xl, 0f, zr - zl);
        Vector3 n = Vector3.Cross(rightVec, Vector3.UnitY);
        n = n.LengthSquared() > 1e-6f ? Vector3.Normalize(n) : Vector3.UnitZ;
        if (n.Z < 0f)
            n = -n;

        float hh = h * 0.5f;
        float[] verts =
        [
            xl,  hh, zl, n.X, n.Y, n.Z, u0, 0f,
            xr,  hh, zr, n.X, n.Y, n.Z, u1, 0f,
            xr, -hh, zr, n.X, n.Y, n.Z, u1, 1f,
            xl, -hh, zl, n.X, n.Y, n.Z, u0, 1f,
        ];
        uint[] idx = [0, 3, 1, 1, 3, 2];
        return new SceneMeshData(verts, idx);
    }, ctx.From, $"fold_panel_{p}")
        .Material(0.18f + sheen * 0.45f, 36f + sheen * 44f)
        .Key(0f, Vector3.Zero, Vector3.Zero, Vector3.One, 1f)
        .Key(0.92f, Vector3.Zero, Vector3.Zero, Vector3.One, 1f)
        .Key(1f, Vector3.Zero, Vector3.Zero, Vector3.One, 0f);
}

ctx.Camera()
    .Key(0f, new Vector3(0f, 0f, fitDist), Vector3.Zero, fov)
    .Key(1f, new Vector3(0f, 0f, fitDist), Vector3.Zero, fov);
