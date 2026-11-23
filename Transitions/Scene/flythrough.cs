// Stage 11 Showcase: 3D Camera Fly-Through between floating clip planes
float depth = Math.Clamp(ctx.Param(0, 18f), 6f, 40f);
float bankDeg = ctx.Param(1, 18f);
float sideOffset = ctx.Param(2, 0.45f);
float fov = Math.Clamp(ctx.Param(3, 52f), 30f, 85f);

float w = ctx.WorldWidth;
float h = ctx.WorldHeight;
float fitDist = ctx.FitCameraDistance(fov);

ctx.EnableMotionBlur(0.65f);

// Clip A sits at the origin (0, 0, 0)
ctx.AddPlane(ctx.From, w, h, name: "plane_from")
    .Material(0.28f, 48f)
    .Key(0f, Vector3.Zero, Vector3.Zero, Vector3.One, 1f)
    .Key(0.65f, Vector3.Zero, Vector3.Zero, Vector3.One, 1f)
    .Key(0.85f, Vector3.Zero, Vector3.Zero, Vector3.One, 0f);

// Clip B sits deeper in 3D space, slightly offset horizontally
Vector3 posB = new(sideOffset * w * 0.65f, 0f, -depth);
ctx.AddPlane(ctx.To, w, h, name: "plane_to")
    .Material(0.28f, 48f)
    .Key(0f, posB, Vector3.Zero, Vector3.One, 1f)
    .Key(1f, posB, Vector3.Zero, Vector3.One, 1f);

// Camera banks and swings past Clip A's edge, diving smoothly toward Clip B
float bankRad = bankDeg * (MathF.PI / 180f);
Vector3 upBank = new(-MathF.Sin(bankRad), MathF.Cos(bankRad), 0f);
Vector3 camStart = new(0f, 0f, fitDist);
Vector3 camEnd = new(posB.X, posB.Y, posB.Z + fitDist);

// Midpoint swings out laterally so the camera flies right past the edge of Clip A with dramatic perspective
float swingX = (sideOffset >= 0f ? 1f : -1f) * w * 0.58f;
Vector3 camMid = new(swingX, h * 0.12f, -depth * 0.25f + fitDist * 0.55f);
Vector3 tgtMid = new(posB.X * 0.55f, 0f, -depth * 0.65f);

ctx.Camera()
    .Key(0f, camStart, Vector3.Zero, fov, Vector3.UnitY)
    .Key(0.45f, camMid, tgtMid, fov + 8f, upBank, SceneEase.InOutCubic)
    .Key(1f, camEnd, posB, fov, Vector3.UnitY, SceneEase.InOutCubic);
