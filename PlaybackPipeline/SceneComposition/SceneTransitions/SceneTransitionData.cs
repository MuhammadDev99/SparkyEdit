namespace SparkyEdit.SceneTransitions;

using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>Which picture a 3D mesh in a scene transition displays.</summary>
public enum SceneSourceRole
{
    /// <summary>Solid / shaded material colour only (no live clip texture).</summary>
    Solid = -1,

    /// <summary>The leaving clip (with its transform, opacity, and full effect chain applied).</summary>
    From = 0,

    /// <summary>The arriving clip (with its transform, opacity, and full effect chain applied).</summary>
    To = 1,
}

/// <summary>A single keyframed vertex buffer for animated-mesh transitions such as page curl and fold.</summary>
public sealed class VertexKeyframe
{
    public float Time { get; set; }

    /// <summary>Interleaved pos(3), normal(3), uv(2) = 8 floats per vertex.</summary>
    public float[] Vertices { get; set; } = [];
}

/// <summary>One uploaded 3D triangle mesh (static or vertex-animated) owned by a baked scene transition.</summary>
public sealed class SceneMeshAsset
{
    public string Id { get; set; } = string.Empty;

    /// <summary>Static vertices (8 floats/vertex: px, py, pz, nx, ny, nz, u, v). Also holds frame 0 for animated meshes.</summary>
    public float[] Vertices { get; set; } = [];

    /// <summary>Triangle list indices (multiple of 3).</summary>
    public uint[] Indices { get; set; } = [];

    /// <summary>Optional animated vertex keyframes (sorted by <see cref="VertexKeyframe.Time"/> in 0..1).</summary>
    public List<VertexKeyframe>? AnimatedFrames { get; set; }

    [JsonIgnore]
    public bool IsAnimated => AnimatedFrames is { Count: >= 2 };
}

/// <summary>One transform keyframe of a 3D object at normalized transition progress <see cref="Time"/> (0..1).</summary>
public sealed class TransformKey
{
    public float Time { get; set; }
    public float[] Pos { get; set; } = [0f, 0f, 0f];
    public float[] Rot { get; set; } = [0f, 0f, 0f, 1f]; // Quaternion (x, y, z, w)
    public float[] Scale { get; set; } = [1f, 1f, 1f];
    public float Opacity { get; set; } = 1f;
    public string Ease { get; set; } = "linear";

    public Vector3 Position => Pos.Length >= 3 ? new Vector3(Pos[0], Pos[1], Pos[2]) : Vector3.Zero;
    public Quaternion Rotation => Rot.Length >= 4 ? Quaternion.Normalize(new Quaternion(Rot[0], Rot[1], Rot[2], Rot[3])) : Quaternion.Identity;
    public Vector3 ScaleVec => Scale.Length >= 3 ? new Vector3(Scale[0], Scale[1], Scale[2]) : Vector3.One;
}

/// <summary>One 3D object drawn inside a scene transition.</summary>
public sealed class SceneObjectDesc
{
    public string Name { get; set; } = string.Empty;
    public string MeshId { get; set; } = string.Empty;
    public SceneSourceRole Source { get; set; } = SceneSourceRole.From;
    public float[] BaseColor { get; set; } = [1f, 1f, 1f, 1f];
    public float Specular { get; set; } = 0.22f;
    public float Shininess { get; set; } = 48f;
    public bool Unlit { get; set; }
    public bool Blend { get; set; }
    public List<TransformKey> Keys { get; set; } = [];
}

/// <summary>One camera keyframe at normalized progress <see cref="Time"/> (0..1).</summary>
public sealed class SceneCameraKey
{
    public float Time { get; set; }
    public float[] Pos { get; set; } = [0f, 0f, 12.071068f];
    public float[] Target { get; set; } = [0f, 0f, 0f];
    public float[] Up { get; set; } = [0f, 1f, 0f];
    public float FovDegrees { get; set; } = 45f;
    public string Ease { get; set; } = "linear";

    public Vector3 Position => Pos.Length >= 3 ? new Vector3(Pos[0], Pos[1], Pos[2]) : new Vector3(0f, 0f, 12.071068f);
    public Vector3 TargetVec => Target.Length >= 3 ? new Vector3(Target[0], Target[1], Target[2]) : Vector3.Zero;
    public Vector3 UpVec => Up.Length >= 3 ? new Vector3(Up[0], Up[1], Up[2]) : Vector3.UnitY;
}

/// <summary>One directional (Type=0) or point (Type=1) light inside a scene transition's studio rig.</summary>
public sealed class SceneLightDesc
{
    public int Type { get; set; } // 0 = directional, 1 = point
    public float[] Vec { get; set; } = [0.4f, 0.7f, 0.6f];
    public float[] Color { get; set; } = [1f, 0.98f, 0.95f];
    public float Intensity { get; set; } = 1.0f;
    public float Range { get; set; } = 25f;
}

/// <summary>Studio lighting rig for a scene transition.</summary>
public sealed class SceneLightingDesc
{
    /// <summary>When true, if the main timeline already has 3D lights they are used; otherwise this studio rig is used.</summary>
    public bool UseTimelineLightsIfPresent { get; set; } = true;

    public float[] Ambient { get; set; } = [0.34f, 0.35f, 0.38f];
    public List<SceneLightDesc> Lights { get; set; } = [];

    public static SceneLightingDesc DefaultStudio() => new()
    {
        UseTimelineLightsIfPresent = true,
        Ambient = [0.36f, 0.37f, 0.40f],
        Lights =
        [
            // Warm studio key light (front-top-right)
            new SceneLightDesc { Type = 0, Vec = [0.35f, 0.55f, 0.76f], Color = [1.00f, 0.97f, 0.92f], Intensity = 0.85f, Range = 0f },
            // Cool studio rim light (back-left-top) for specular edge sheen on shards & folds
            new SceneLightDesc { Type = 0, Vec = [-0.65f, 0.45f, -0.60f], Color = [0.76f, 0.86f, 1.00f], Intensity = 0.55f, Range = 0f },
            // Soft fill light (front-bottom-left) so shadow sides stay rich, never muddy black
            new SceneLightDesc { Type = 0, Vec = [-0.40f, -0.35f, 0.85f], Color = [0.90f, 0.93f, 1.00f], Intensity = 0.28f, Range = 0f },
        ],
    };
}

/// <summary>
/// The baked, deterministic 3D mini-scene owned by a <c>"mode": "scene"</c> transition (Stage 11).
/// Built once when the transition is created, edited, or trimmed, and serialized into the project file so it opens identically even if the template changes.
/// </summary>
public sealed class BakedSceneTransition
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;
    public string TemplateId { get; set; } = string.Empty;
    public float Aspect { get; set; } = 16f / 9f;
    public float DurationSeconds { get; set; } = 1f;
    public int Seed { get; set; }
    public float[] Params { get; set; } = [];

    public bool MotionBlur { get; set; }
    public float MotionBlurStrength { get; set; } = 0.45f;

    public List<SceneMeshAsset> Meshes { get; set; } = [];
    public List<SceneObjectDesc> Objects { get; set; } = [];
    public List<SceneCameraKey> CameraKeys { get; set; } = [];
    public SceneLightingDesc Lighting { get; set; } = SceneLightingDesc.DefaultStudio();

    private static readonly JsonSerializerSettings JsonSettings = new()
    {
        Formatting = Formatting.None,
        NullValueHandling = NullValueHandling.Ignore,
    };

    public string ToJson() => JsonConvert.SerializeObject(this, JsonSettings);

    public static BakedSceneTransition? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonConvert.DeserializeObject<BakedSceneTransition>(json, JsonSettings);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Evaluates an object's world matrix and opacity at normalized progress <paramref name="t"/> (0..1).</summary>
    public static (Matrix4x4 World, float Opacity) EvaluateObject(SceneObjectDesc obj, float t)
    {
        List<TransformKey> keys = obj.Keys;
        if (keys.Count == 0)
            return (Matrix4x4.Identity, 1f);
        if (keys.Count == 1 || t <= keys[0].Time)
            return (ComposeWorld(keys[0].Position, keys[0].Rotation, keys[0].ScaleVec), Math.Clamp(keys[0].Opacity, 0f, 1f));
        TransformKey last = keys[^1];
        if (t >= last.Time)
            return (ComposeWorld(last.Position, last.Rotation, last.ScaleVec), Math.Clamp(last.Opacity, 0f, 1f));

        int hi = 1;
        while (hi < keys.Count - 1 && keys[hi].Time < t)
            hi++;
        TransformKey a = keys[hi - 1];
        TransformKey b = keys[hi];
        float span = MathF.Max(1e-6f, b.Time - a.Time);
        float u = Math.Clamp((t - a.Time) / span, 0f, 1f);
        float e = SceneEase.Eval(b.Ease, u);

        Vector3 pos = Vector3.Lerp(a.Position, b.Position, e);
        Quaternion rot = Quaternion.Slerp(a.Rotation, b.Rotation, e);
        Vector3 scl = Vector3.Lerp(a.ScaleVec, b.ScaleVec, e);
        float op = Math.Clamp(a.Opacity + (b.Opacity - a.Opacity) * e, 0f, 1f);
        return (ComposeWorld(pos, rot, scl), op);
    }

    /// <summary>Evaluates the transition's perspective camera (ViewProj row-major for HLSL mul(float4, Camera), plus world eye position) at progress <paramref name="t"/>.</summary>
    public (Matrix4x4 ViewProj, Vector3 Eye) EvaluateCamera(float t, float canvasAspect)
    {
        float aspect = canvasAspect > 0.05f ? canvasAspect : (Aspect > 0.05f ? Aspect : 16f / 9f);
        const float halfH = 5.0f; // matches kCanvasWorldHeight / 2 (10 / 2)

        Vector3 pos, target, up;
        float fovDeg;
        if (CameraKeys.Count == 0)
        {
            fovDeg = 45f;
            float dist = halfH / MathF.Tan(fovDeg * 0.5f * MathF.PI / 180f);
            pos = new Vector3(0f, 0f, dist);
            target = Vector3.Zero;
            up = Vector3.UnitY;
        }
        else if (CameraKeys.Count == 1 || t <= CameraKeys[0].Time)
        {
            SceneCameraKey k = CameraKeys[0];
            pos = k.Position;
            target = k.TargetVec;
            up = k.UpVec;
            fovDeg = k.FovDegrees;
        }
        else if (t >= CameraKeys[^1].Time)
        {
            SceneCameraKey k = CameraKeys[^1];
            pos = k.Position;
            target = k.TargetVec;
            up = k.UpVec;
            fovDeg = k.FovDegrees;
        }
        else
        {
            int hi = 1;
            while (hi < CameraKeys.Count - 1 && CameraKeys[hi].Time < t)
                hi++;
            SceneCameraKey a = CameraKeys[hi - 1];
            SceneCameraKey b = CameraKeys[hi];
            float span = MathF.Max(1e-6f, b.Time - a.Time);
            float u = Math.Clamp((t - a.Time) / span, 0f, 1f);
            float e = SceneEase.Eval(b.Ease, u);
            pos = Vector3.Lerp(a.Position, b.Position, e);
            target = Vector3.Lerp(a.TargetVec, b.TargetVec, e);
            up = Vector3.Normalize(Vector3.Lerp(a.UpVec, b.UpVec, e));
            fovDeg = a.FovDegrees + (b.FovDegrees - a.FovDegrees) * e;
        }

        if (up.LengthSquared() < 1e-6f)
            up = Vector3.UnitY;
        else
            up = Vector3.Normalize(up);

        float fovRad = Math.Clamp(fovDeg, 10f, 140f) * (MathF.PI / 180f);
        // Right-handed look-at (+Z toward viewer, +Y up, +X right) matching SparkyEdit's world space, with D3D depth 0..1.
        Matrix4x4 view = CreateLookAtRH(pos, target, up);
        Matrix4x4 proj = CreatePerspectiveRH(fovRad, aspect, 0.1f, 200f);
        return (view * proj, pos);
    }

    /// <summary>
    /// Evaluates interpolated vertex data for an animated mesh into <paramref name="dst"/> (reused buffer to avoid per-frame allocations).
    /// When <paramref name="dst"/> is given (right length) the result is ALWAYS written into it, also at the first and last keyframe, so the caller's scratch buffer
    /// never ends up being one of the baked keyframe arrays. Without <paramref name="dst"/> the keyframe arrays may be returned as they are: treat them as read only.
    /// </summary>
    public static float[] EvaluateVertices(SceneMeshAsset mesh, float t, float[]? dst = null)
    {
        if (!mesh.IsAnimated || mesh.AnimatedFrames == null)
            return mesh.Vertices;

        List<VertexKeyframe> frames = mesh.AnimatedFrames;
        if (t <= frames[0].Time)
            return CopyKeyframe(frames[0].Vertices, dst);
        if (t >= frames[^1].Time)
            return CopyKeyframe(frames[^1].Vertices, dst);

        int hi = 1;
        while (hi < frames.Count - 1 && frames[hi].Time < t)
            hi++;
        VertexKeyframe a = frames[hi - 1];
        VertexKeyframe b = frames[hi];
        int len = Math.Min(a.Vertices.Length, b.Vertices.Length);
        float span = MathF.Max(1e-6f, b.Time - a.Time);
        float u = Math.Clamp((t - a.Time) / span, 0f, 1f);

        // The result must never be (or share memory with) one of the two keyframes it is read from: writing into a keyframe would corrupt the baked animation.
        float[] result = dst != null && dst.Length == len && !ReferenceEquals(dst, a.Vertices) && !ReferenceEquals(dst, b.Vertices) ? dst : new float[len];
        for (int i = 0; i < len; i += 8)
        {
            // Position
            result[i + 0] = a.Vertices[i + 0] + (b.Vertices[i + 0] - a.Vertices[i + 0]) * u;
            result[i + 1] = a.Vertices[i + 1] + (b.Vertices[i + 1] - a.Vertices[i + 1]) * u;
            result[i + 2] = a.Vertices[i + 2] + (b.Vertices[i + 2] - a.Vertices[i + 2]) * u;
            // Normal (lerp + renormalize)
            float nx = a.Vertices[i + 3] + (b.Vertices[i + 3] - a.Vertices[i + 3]) * u;
            float ny = a.Vertices[i + 4] + (b.Vertices[i + 4] - a.Vertices[i + 4]) * u;
            float nz = a.Vertices[i + 5] + (b.Vertices[i + 5] - a.Vertices[i + 5]) * u;
            float nlen = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
            if (nlen > 1e-6f)
            {
                float inv = 1f / nlen;
                result[i + 3] = nx * inv;
                result[i + 4] = ny * inv;
                result[i + 5] = nz * inv;
            }
            else
            {
                result[i + 3] = 0f;
                result[i + 4] = 0f;
                result[i + 5] = 1f;
            }
            // UV
            result[i + 6] = a.Vertices[i + 6] + (b.Vertices[i + 6] - a.Vertices[i + 6]) * u;
            result[i + 7] = a.Vertices[i + 7] + (b.Vertices[i + 7] - a.Vertices[i + 7]) * u;
        }
        return result;
    }

    /// <summary>Copies a keyframe's vertices into <paramref name="dst"/> when it has the right length; otherwise hands the (read only) keyframe array back.</summary>
    private static float[] CopyKeyframe(float[] src, float[]? dst)
    {
        if (dst == null || dst.Length != src.Length || ReferenceEquals(dst, src))
            return src;
        Array.Copy(src, dst, src.Length);
        return dst;
    }

    private static Matrix4x4 ComposeWorld(Vector3 pos, Quaternion rot, Vector3 scale)
    {
        return Matrix4x4.CreateScale(scale)
            * Matrix4x4.CreateFromQuaternion(rot)
            * Matrix4x4.CreateTranslation(pos);
    }

    /// <summary>Row-vector right-handed LookAt matrix matching HLSL <c>mul(float4(p, 1), View)</c>.</summary>
    private static Matrix4x4 CreateLookAtRH(Vector3 eye, Vector3 target, Vector3 up)
    {
        Vector3 zAxis = Vector3.Normalize(eye - target); // camera looks down -Z
        if (zAxis.LengthSquared() < 1e-6f)
            zAxis = Vector3.UnitZ;
        Vector3 xAxis = Vector3.Cross(up, zAxis);
        if (xAxis.LengthSquared() < 1e-6f)
            xAxis = Vector3.UnitX;
        else
            xAxis = Vector3.Normalize(xAxis);
        Vector3 yAxis = Vector3.Cross(zAxis, xAxis);

        return new Matrix4x4(
            xAxis.X, yAxis.X, zAxis.X, 0f,
            xAxis.Y, yAxis.Y, zAxis.Y, 0f,
            xAxis.Z, yAxis.Z, zAxis.Z, 0f,
            -Vector3.Dot(xAxis, eye), -Vector3.Dot(yAxis, eye), -Vector3.Dot(zAxis, eye), 1f);
    }

    /// <summary>Row-vector right-handed perspective projection to D3D clip space (z in 0..1, +Y up, +X right).</summary>
    private static Matrix4x4 CreatePerspectiveRH(float fovYRad, float aspect, float nearZ, float farZ)
    {
        float yScale = 1f / MathF.Tan(fovYRad * 0.5f);
        float xScale = yScale / aspect;
        float q = farZ / (nearZ - farZ);
        return new Matrix4x4(
            xScale, 0f, 0f, 0f,
            0f, yScale, 0f, 0f,
            0f, 0f, q, -1f,
            0f, 0f, q * nearZ, 0f);
    }
}

/// <summary>Easing curves shared by scene transition templates and keyframe evaluation.</summary>
public static class SceneEase
{
    public const string Linear = "linear";
    public const string InQuad = "inQuad";
    public const string OutQuad = "outQuad";
    public const string InOutQuad = "inOutQuad";
    public const string InCubic = "inCubic";
    public const string OutCubic = "outCubic";
    public const string InOutCubic = "inOutCubic";
    public const string InExpo = "inExpo";
    public const string OutExpo = "outExpo";
    public const string InOutExpo = "inOutExpo";
    public const string OutBack = "outBack";
    public const string InOutBack = "inOutBack";
    public const string Smooth = "smooth";

    public static float Eval(string? name, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return (name ?? Linear) switch
        {
            InQuad => t * t,
            OutQuad => 1f - (1f - t) * (1f - t),
            InOutQuad => t < 0.5f ? 2f * t * t : 1f - MathF.Pow(-2f * t + 2f, 2f) * 0.5f,
            InCubic => t * t * t,
            OutCubic => 1f - MathF.Pow(1f - t, 3f),
            InOutCubic => t < 0.5f ? 4f * t * t * t : 1f - MathF.Pow(-2f * t + 2f, 3f) * 0.5f,
            InExpo => t <= 0f ? 0f : MathF.Pow(2f, 10f * t - 10f),
            OutExpo => t >= 1f ? 1f : 1f - MathF.Pow(2f, -10f * t),
            InOutExpo => t <= 0f ? 0f : t >= 1f ? 1f : (t < 0.5f ? MathF.Pow(2f, 20f * t - 10f) * 0.5f : (2f - MathF.Pow(2f, -20f * t + 10f)) * 0.5f),
            OutBack => 1f + 2.70158f * MathF.Pow(t - 1f, 3f) + 1.70158f * MathF.Pow(t - 1f, 2f),
            InOutBack => InOutBackEval(t),
            Smooth => t * t * (3f - 2f * t),
            _ => t,
        };
    }

    private static float InOutBackEval(float t)
    {
        const float c2 = 1.70158f * 1.525f;
        return t < 0.5f
            ? (MathF.Pow(2f * t, 2f) * ((c2 + 1f) * 2f * t - c2)) * 0.5f
            : (MathF.Pow(2f * t - 2f, 2f) * ((c2 + 1f) * (t * 2f - 2f) + c2) + 2f) * 0.5f;
    }
}
