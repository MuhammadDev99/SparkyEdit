namespace SparkyEdit.SceneTransitions;

using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>
/// Fluent builder for one 3D object in a Stage 11 scene transition template.
/// </summary>
public sealed class SceneObjectBuilder
{
    internal readonly SceneObjectDesc Desc;

    internal SceneObjectBuilder(SceneObjectDesc desc) => Desc = desc;

    /// <summary>Sets the material specular intensity (0..2) and shininess (1..256).</summary>
    public SceneObjectBuilder Material(float specular, float shininess = 48f, bool unlit = false, bool blend = false)
    {
        Desc.Specular = Math.Clamp(specular, 0f, 2f);
        Desc.Shininess = Math.Clamp(shininess, 1f, 256f);
        Desc.Unlit = unlit;
        Desc.Blend = blend;
        return this;
    }

    /// <summary>Sets the RGBA base colour multiplier (0..1).</summary>
    public SceneObjectBuilder Color(float r, float g, float b, float a = 1f)
    {
        Desc.BaseColor = [Math.Clamp(r, 0f, 1f), Math.Clamp(g, 0f, 1f), Math.Clamp(b, 0f, 1f), Math.Clamp(a, 0f, 1f)];
        return this;
    }

    /// <summary>Adds a transform keyframe at normalized progress <paramref name="t"/> (0..1) with Euler rotation in degrees (XYZ).</summary>
    public SceneObjectBuilder Key(
        float t,
        Vector3? pos = null,
        Vector3? rotDeg = null,
        Vector3? scale = null,
        float opacity = 1f,
        string ease = SceneEase.Linear)
    {
        Vector3 p = pos ?? Vector3.Zero;
        Vector3 r = rotDeg ?? Vector3.Zero;
        Vector3 s = scale ?? Vector3.One;
        const float deg2Rad = MathF.PI / 180f;
        Quaternion q = Quaternion.CreateFromYawPitchRoll(r.Y * deg2Rad, r.X * deg2Rad, r.Z * deg2Rad);
        return KeyQuat(t, p, q, s, opacity, ease);
    }

    /// <summary>Adds a transform keyframe using an explicit quaternion rotation.</summary>
    public SceneObjectBuilder KeyQuat(
        float t,
        Vector3 pos,
        Quaternion rot,
        Vector3? scale = null,
        float opacity = 1f,
        string ease = SceneEase.Linear)
    {
        Vector3 s = scale ?? Vector3.One;
        Quaternion q = rot.LengthSquared() > 1e-8f ? Quaternion.Normalize(rot) : Quaternion.Identity;
        Desc.Keys.Add(new TransformKey
        {
            Time = Math.Clamp(t, 0f, 1f),
            Pos = [pFix(pos.X), pFix(pos.Y), pFix(pos.Z)],
            Rot = [q.X, q.Y, q.Z, q.W],
            Scale = [pFix(s.X), pFix(s.Y), pFix(s.Z)],
            Opacity = Math.Clamp(opacity, 0f, 1f),
            Ease = ease ?? SceneEase.Linear,
        });
        Desc.Keys.Sort((a, b) => a.Time.CompareTo(b.Time));
        return this;
    }

    private static float pFix(float v) => float.IsFinite(v) ? v : 0f;
}

/// <summary>Fluent builder for the scene transition's 3D perspective camera.</summary>
public sealed class SceneCameraBuilder
{
    private readonly List<SceneCameraKey> _keys;

    internal SceneCameraBuilder(List<SceneCameraKey> keys) => _keys = keys;

    public SceneCameraBuilder Key(
        float t,
        Vector3 pos,
        Vector3? target = null,
        float fovDegrees = 45f,
        Vector3? up = null,
        string ease = SceneEase.Linear)
    {
        Vector3 tgt = target ?? Vector3.Zero;
        Vector3 u = up ?? Vector3.UnitY;
        _keys.Add(new SceneCameraKey
        {
            Time = Math.Clamp(t, 0f, 1f),
            Pos = [pos.X, pos.Y, pos.Z],
            Target = [tgt.X, tgt.Y, tgt.Z],
            Up = [u.X, u.Y, u.Z],
            FovDegrees = Math.Clamp(fovDegrees, 10f, 140f),
            Ease = ease ?? SceneEase.Linear,
        });
        _keys.Sort((a, b) => a.Time.CompareTo(b.Time));
        return this;
    }
}

/// <summary>Initial rigid-body state for one object in <see cref="SceneTransitionContext.BakePhysics"/>.</summary>
public sealed class PhysicsBodySpec
{
    public required SceneObjectBuilder Object { get; init; }
    public Vector3 InitialPos { get; init; }
    public Quaternion InitialRot { get; init; } = Quaternion.Identity;
    public Vector3 InitialVelocity { get; init; }
    public Vector3 InitialAngularVelocity { get; init; } // radians/sec
    public float StartTime { get; init; } // normalized 0..1 when body wakes up
    public float FadeOutStart { get; init; } = 0.85f;
    public float FadeOutEnd { get; init; } = 1.0f;
}

/// <summary>
/// The API surface exposed to Stage 11 C# scene transition templates (<c>ctx</c>).
/// Templates run ONCE when the transition is created, edited, or trimmed, producing a deterministic <see cref="BakedSceneTransition"/>.
/// </summary>
public sealed class SceneTransitionContext
{
    public const float CanvasWorldHeight = 10f;

    /// <summary>The leaving clip's live picture (with its transform, opacity, and effects applied).</summary>
    public SceneSourceRole From => SceneSourceRole.From;

    /// <summary>The arriving clip's live picture (with its transform, opacity, and effects applied).</summary>
    public SceneSourceRole To => SceneSourceRole.To;

    /// <summary>Solid shaded material colour (no clip texture).</summary>
    public SceneSourceRole Solid => SceneSourceRole.Solid;

    public float Duration { get; }
    public float CanvasAspect { get; }
    public int Seed { get; }
    public float[] Params { get; }

    /// <summary>Canvas height in world units (always 10.0, matching SparkyEdit's 3D scene).</summary>
    public float WorldHeight => CanvasWorldHeight;

    /// <summary>Canvas width in world units (<c>WorldHeight * CanvasAspect</c>).</summary>
    public float WorldWidth => CanvasWorldHeight * CanvasAspect;

    /// <summary>Exact Z distance at which a plane of size <c>(WorldWidth, WorldHeight)</c> at Z=0 fills the camera frame at <paramref name="fovDegrees"/>.</summary>
    public float FitCameraDistance(float fovDegrees = 45f)
    {
        float halfFov = Math.Clamp(fovDegrees, 10f, 140f) * 0.5f * (MathF.PI / 180f);
        return (WorldHeight * 0.5f) / MathF.Tan(halfFov);
    }

    /// <summary>Reads parameter <paramref name="index"/> (0..14), or <paramref name="fallback"/> if absent.</summary>
    public float Param(int index, float fallback = 0f) =>
        index >= 0 && index < Params.Length && float.IsFinite(Params[index]) ? Params[index] : fallback;

    private readonly BakedSceneTransition _baked;
    private readonly Dictionary<string, SceneMeshAsset> _meshes = new(StringComparer.Ordinal);
    private int _meshCounter;
    private int _objCounter;
    private bool _customLightsAdded;

    public SceneTransitionContext(string templateId, float durationSeconds, float canvasAspect, int seed, float[] parameters)
    {
        Duration = MathF.Max(0.05f, float.IsFinite(durationSeconds) ? durationSeconds : 1f);
        CanvasAspect = Math.Clamp(float.IsFinite(canvasAspect) ? canvasAspect : 16f / 9f, 0.25f, 4.0f);
        Seed = seed;
        Params = parameters ?? [];
        _baked = new BakedSceneTransition
        {
            TemplateId = templateId ?? string.Empty,
            Aspect = CanvasAspect,
            DurationSeconds = Duration,
            Seed = Seed,
            Params = [.. Params],
            Lighting = SceneLightingDesc.DefaultStudio(),
        };
    }

    /// <summary>Adds a flat or subdivided plane textured with <paramref name="source"/>.</summary>
    public SceneObjectBuilder AddPlane(
        SceneSourceRole source,
        float? width = null,
        float? height = null,
        int cols = 1,
        int rows = 1,
        string? name = null,
        bool flipU = false,
        bool flipV = false)
    {
        SceneMeshData data = Mesh.Plane(width ?? WorldWidth, height ?? WorldHeight, cols, rows, flipU, flipV);
        return AddMesh(data, source, name);
    }

    /// <summary>Adds a static 3D mesh object textured with <paramref name="source"/>.</summary>
    public SceneObjectBuilder AddMesh(SceneMeshData mesh, SceneSourceRole source, string? name = null)
    {
        string meshId = $"m{++_meshCounter}";
        var asset = new SceneMeshAsset
        {
            Id = meshId,
            Vertices = mesh.Vertices,
            Indices = mesh.Indices,
        };
        _meshes[meshId] = asset;
        _baked.Meshes.Add(asset);

        var obj = new SceneObjectDesc
        {
            Name = name ?? $"obj_{++_objCounter}",
            MeshId = meshId,
            Source = source,
        };
        _baked.Objects.Add(obj);
        return new SceneObjectBuilder(obj);
    }

    /// <summary>
    /// Adds a vertex-animated 3D mesh (such as a curling page or folding sheet) by sampling <paramref name="buildFrame"/> across <paramref name="steps"/> keyframes in 0..1.
    /// Topology (vertex count and indices) must stay identical across frames.
    /// </summary>
    public SceneObjectBuilder AddAnimatedMesh(
        int steps,
        Func<float, SceneMeshData> buildFrame,
        SceneSourceRole source,
        string? name = null)
    {
        steps = Math.Clamp(steps, 2, 64);
        var frames = new List<VertexKeyframe>(steps + 1);
        uint[]? indices = null;
        int expectedVerts = -1;

        for (int i = 0; i <= steps; i++)
        {
            float t = (float)i / steps;
            SceneMeshData frame = buildFrame(t);
            if (indices == null)
            {
                indices = frame.Indices;
                expectedVerts = frame.Vertices.Length;
            }
            else if (frame.Vertices.Length != expectedVerts)
            {
                throw new InvalidOperationException($"AddAnimatedMesh: vertex count changed between frames ({expectedVerts / 8} -> {frame.Vertices.Length / 8}).");
            }
            frames.Add(new VertexKeyframe { Time = t, Vertices = frame.Vertices });
        }

        string meshId = $"am{++_meshCounter}";
        var asset = new SceneMeshAsset
        {
            Id = meshId,
            Vertices = frames[0].Vertices,
            Indices = indices ?? [],
            AnimatedFrames = frames,
        };
        _meshes[meshId] = asset;
        _baked.Meshes.Add(asset);

        var obj = new SceneObjectDesc
        {
            Name = name ?? $"anim_{++_objCounter}",
            MeshId = meshId,
            Source = source,
        };
        _baked.Objects.Add(obj);
        return new SceneObjectBuilder(obj);
    }

    /// <summary>Returns the camera builder to add perspective camera keyframes.</summary>
    public SceneCameraBuilder Camera() => new(_baked.CameraKeys);

    /// <summary>Configures ambient colour and whether timeline lights override the studio rig.</summary>
    public void SetAmbient(float r, float g, float b, bool useTimelineLightsIfPresent = true)
    {
        _baked.Lighting.Ambient = [Math.Clamp(r, 0f, 2f), Math.Clamp(g, 0f, 2f), Math.Clamp(b, 0f, 2f)];
        _baked.Lighting.UseTimelineLightsIfPresent = useTimelineLightsIfPresent;
    }

    /// <summary>Adds a directional (type=0) or point (type=1) light to the transition's studio rig (replaces the default rig on first call).</summary>
    public void AddLight(int type, Vector3 vec, Vector3 color, float intensity = 1f, float range = 25f)
    {
        if (!_customLightsAdded)
        {
            _baked.Lighting.Lights.Clear();
            _customLightsAdded = true;
        }
        if (_baked.Lighting.Lights.Count >= 8)
            return;
        _baked.Lighting.Lights.Add(new SceneLightDesc
        {
            Type = type == 1 ? 1 : 0,
            Vec = [vec.X, vec.Y, vec.Z],
            Color = [color.X, color.Y, color.Z],
            Intensity = Math.Clamp(intensity, 0f, 10f),
            Range = MathF.Max(0f, range),
        });
    }

    /// <summary>Enables optical motion blur for fast 3D transitions (cube, shatter, fly-through).</summary>
    public void EnableMotionBlur(float strength = 0.45f)
    {
        _baked.MotionBlur = strength > 0.01f;
        _baked.MotionBlurStrength = Math.Clamp(strength, 0f, 1f);
    }

    /// <summary>
    /// Deterministically simulates rigid-body motion at a fixed 60 Hz timestep and bakes exact (Pos, Rot, Opacity) keyframes onto each body.
    /// Playback, scrubbing, and export then replay the baked keyframes with zero per-frame simulation cost and 100% determinism.
    /// </summary>
    public void BakePhysics(
        IReadOnlyList<PhysicsBodySpec> bodies,
        float gravity = -18f,
        float linearDrag = 0.15f,
        float angularDrag = 0.12f,
        float? floorY = null,
        float bounce = 0.35f,
        int sampleRate = 30)
    {
        if (bodies == null || bodies.Count == 0)
            return;

        sampleRate = Math.Clamp(sampleRate, 15, 60);
        int totalSteps = Math.Clamp((int)MathF.Ceiling(Duration * sampleRate), 12, 180);
        float dt = Duration / totalSteps;
        float linDamp = MathF.Exp(-Math.Clamp(linearDrag, 0f, 5f) * dt);
        float angDamp = MathF.Exp(-Math.Clamp(angularDrag, 0f, 5f) * dt);
        float bnc = Math.Clamp(bounce, 0f, 0.9f);

        foreach (PhysicsBodySpec spec in bodies)
        {
            Vector3 pos = spec.InitialPos;
            Quaternion rot = spec.InitialRot.LengthSquared() > 1e-8f ? Quaternion.Normalize(spec.InitialRot) : Quaternion.Identity;
            Vector3 vel = spec.InitialVelocity;
            Vector3 angVel = spec.InitialAngularVelocity;
            float wakeT = Math.Clamp(spec.StartTime, 0f, 0.95f);
            bool awake = false;

            spec.Object.Desc.Keys.Clear();
            spec.Object.KeyQuat(0f, pos, rot, Vector3.One, 1f);

            for (int step = 1; step <= totalSteps; step++)
            {
                float t = (float)step / totalSteps;
                if (t >= wakeT)
                {
                    if (!awake)
                    {
                        // Emit exact pre-wake key so the shard sits completely still until its blast wave arrives
                        if (step > 1)
                            spec.Object.KeyQuat((float)(step - 1) / totalSteps, pos, rot, Vector3.One, 1f);
                        awake = true;
                    }

                    // Semi-implicit Euler integration (deterministic, stable)
                    vel.Y += gravity * dt;
                    vel *= linDamp;
                    angVel *= angDamp;
                    pos += vel * dt;

                    // Optional floor bounce
                    if (floorY.HasValue && pos.Y < floorY.Value)
                    {
                        pos.Y = floorY.Value;
                        if (vel.Y < 0f)
                        {
                            vel.Y = -vel.Y * bnc;
                            vel.X *= 0.85f;
                            vel.Z *= 0.85f;
                            angVel *= 0.85f;
                        }
                    }

                    // Integrate angular velocity quaternion: dq = 0.5 * (w, 0) * q * dt
                    float speed = angVel.Length();
                    if (speed > 1e-5f)
                    {
                        Quaternion dq = Quaternion.CreateFromAxisAngle(angVel / speed, speed * dt);
                        rot = Quaternion.Normalize(dq * rot);
                    }

                    float opacity = 1f;
                    if (spec.FadeOutEnd > spec.FadeOutStart && t > spec.FadeOutStart)
                    {
                        float u = Math.Clamp((t - spec.FadeOutStart) / (spec.FadeOutEnd - spec.FadeOutStart), 0f, 1f);
                        opacity = 1f - u * u;
                    }

                    spec.Object.KeyQuat(t, pos, rot, Vector3.One, opacity);
                }
            }
        }
    }

    /// <summary>Finalizes and validates the baked scene transition.</summary>
    internal BakedSceneTransition Build()
    {
        if (_baked.CameraKeys.Count == 0)
        {
            float dist = FitCameraDistance(45f);
            _baked.CameraKeys.Add(new SceneCameraKey
            {
                Time = 0f,
                Pos = [0f, 0f, dist],
                Target = [0f, 0f, 0f],
                Up = [0f, 1f, 0f],
                FovDegrees = 45f,
            });
        }
        return _baked;
    }
}
