// Stage 11 Showcase: 3D Voronoi Shatter with deterministic baked physics
int pieces = (int)MathF.Round(ctx.Param(0, 48f));
float blast = ctx.Param(1, 1.0f);
float gravity = ctx.Param(2, 18.0f);
float thickness = ctx.Param(3, 0.14f);
float spin = ctx.Param(4, 1.0f);

float w = ctx.WorldWidth;
float h = ctx.WorldHeight;
float fov = 45f;
float fitDist = ctx.FitCameraDistance(fov);

ctx.EnableMotionBlur(0.6f);

// Clip B sits cleanly behind the shattering plane
ctx.AddPlane(ctx.To, w, h, name: "shatter_bg")
    .Material(0.05f, 24f, unlit: true)
    .Key(0f, new Vector3(0f, 0f, -0.25f))
    .Key(1f, new Vector3(0f, 0f, 0f));

// The physics below is tuned in "virtual seconds" and then stretched to the real transition length, so the shards are flung out, tumble and
// leave the frame at about the same moment (just before the end) for ANY duration. Baked as plain seconds the shards were gone after ~0.65 s,
// i.e. at 60 % of a 1 s transition and at 30 % of a 2 s one.
const float virtualSeconds = 0.45f;
float k = virtualSeconds / ctx.Duration; // velocity scale; gravity scales with k squared

// Partition Clip A into solid extruded 3D Voronoi shards
var shards = Mesh.VoronoiShards(w, h, pieces, ctx.Seed, thickness);
var rng = new Random(ctx.Seed * 7919 + 17);
var bodies = new List<PhysicsBodySpec>(shards.Count);
float maxRadius = MathF.Sqrt(w * w * 0.25f + h * h * 0.25f);

for (int i = 0; i < shards.Count; i++)
{
    var s = shards[i];
    var obj = ctx.AddMesh(s.Mesh, ctx.From, $"shard_{i}")
        .Material(0.45f, 72f);

    // Radial blast vector outward + toward camera with organic jitter
    Vector2 radial = new(s.Centroid.X, s.Centroid.Y);
    float dist = radial.Length();
    Vector2 dir2 = dist > 1e-4f ? radial / dist : new Vector2((float)rng.NextDouble() - 0.5f, (float)rng.NextDouble() - 0.5f);
    float normDist = Math.Clamp(dist / MathF.Max(0.1f, maxRadius), 0f, 1f);

    float outSpeed = (3.5f + (1f - normDist) * 7.5f + (float)rng.NextDouble() * 3.0f) * blast;
    float zSpeed = (2.5f + (1f - normDist) * 6.0f + (float)rng.NextDouble() * 2.5f) * blast;
    Vector3 vel = new(
        dir2.X * outSpeed + ((float)rng.NextDouble() - 0.5f) * 2.2f * blast,
        dir2.Y * outSpeed + (1.5f + (float)rng.NextDouble() * 3.0f) * blast,
        zSpeed);

    Vector3 angVel = new(
        ((float)rng.NextDouble() - 0.5f) * 11f * spin,
        ((float)rng.NextDouble() - 0.5f) * 11f * spin,
        ((float)rng.NextDouble() - 0.5f) * 7f * spin);

    // Center shards break first, outer shards follow in a rapid 0..0.22 wave
    float wake = normDist * 0.22f + (float)rng.NextDouble() * 0.04f;

    bodies.Add(new PhysicsBodySpec
    {
        Object = obj,
        InitialPos = s.Centroid,
        InitialVelocity = vel * k,
        InitialAngularVelocity = angVel * k,
        StartTime = wake,
        FadeOutStart = 0.80f,
        FadeOutEnd = 1.00f,
    });
}

ctx.BakePhysics(bodies, gravity: -gravity * k * k, linearDrag: 0.12f * k, angularDrag: 0.08f * k, floorY: null, bounce: 0.3f, sampleRate: 30);

// Subtle camera punch on impact
ctx.Camera()
    .Key(0f, new Vector3(0f, 0f, fitDist), Vector3.Zero, fov)
    .Key(0.18f, new Vector3(0f, 0f, fitDist * 1.04f), Vector3.Zero, fov, ease: SceneEase.OutQuad)
    .Key(1f, new Vector3(0f, 0f, fitDist), Vector3.Zero, fov, ease: SceneEase.InOutCubic);
