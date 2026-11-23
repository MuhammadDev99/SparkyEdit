// Stage 11 Showcase: 3D Cube Rotation with studio lighting & specular sheen
int dir = (int)MathF.Round(ctx.Param(0, 0f)); // 0=Left, 1=Right, 2=Up, 3=Down
float pullBack = ctx.Param(1, 0.35f);
float sheen = ctx.Param(2, 0.35f);
float fov = ctx.Param(3, 48f);

float w = ctx.WorldWidth;
float h = ctx.WorldHeight;
bool horizontal = dir == 0 || dir == 1;
float depth = horizontal ? w : h;
float halfDepth = depth * 0.5f;
float fitDist = ctx.FitCameraDistance(fov);

ctx.EnableMotionBlur(0.55f);

var faces = Mesh.CubeFaces(w, h, depth);

// Pivot is at the cube's center (0, 0, -halfDepth) so at t=0 the front face sits flush at z=0.
string toFace = dir switch
{
    0 => "right",
    1 => "left",
    2 => "bottom",
    _ => "top",
};

Vector3 endRot = dir switch
{
    0 => new Vector3(0f, -90f, 0f),
    1 => new Vector3(0f, 90f, 0f),
    2 => new Vector3(-90f, 0f, 0f),
    _ => new Vector3(90f, 0f, 0f),
};

float spec = sheen * 0.65f;
float shiny = 36f + sheen * 44f;

// Front face = From, adjacent face = To, remaining faces = dark metallic slate
foreach (var kv in faces)
{
    SceneSourceRole src = kv.Key == "front" ? ctx.From : (kv.Key == toFace ? ctx.To : ctx.Solid);
    var obj = ctx.AddMesh(kv.Value, src, $"cube_{kv.Key}")
        .Material(spec, shiny);
    if (src == ctx.Solid)
        obj.Color(0.08f, 0.09f, 0.11f, 1f);

    obj.Key(0f, new Vector3(0f, 0f, -halfDepth), Vector3.Zero, Vector3.One, 1f);
    obj.Key(1f, new Vector3(0f, 0f, -halfDepth), endRot, Vector3.One, 1f, SceneEase.InOutCubic);
}

// Camera smoothly pulls back at midpoint so the turning corners never clip and depth feels cinematic
float extraZ = pullBack * depth * 0.55f;
ctx.Camera()
    .Key(0f, new Vector3(0f, 0f, fitDist), Vector3.Zero, fov)
    .Key(0.5f, new Vector3(0f, 0f, fitDist + extraZ), Vector3.Zero, fov, ease: SceneEase.InOutQuad)
    .Key(1f, new Vector3(0f, 0f, fitDist), Vector3.Zero, fov, ease: SceneEase.InOutQuad);
