namespace SparkyEdit.PlaybackPipeline.GpuRendering;

using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.SceneTransitions;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TransitionsPanel;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;

public sealed unsafe partial class DiligentRenderer
{
    private static bool s_sceneTransEntryPoint = true; // Stage 11: SR_SetLastDrawSceneRole / SR_BeginSceneBlock / SR_SetLastDrawLiveTex / SR_EndSceneBlock

    private sealed class CachedBakedScene
    {
        public required BakedSceneTransition Baked;
        public required Dictionary<string, int> MeshParts; // SceneMeshAsset.Id -> native SR_ModelPartCreate id
        public List<PooledPart> Pooled = new(); // static meshes: shared with other baked scenes (released by reference count)
        public List<int> Owned = new();         // animated meshes: updated per frame, so private to this scene
        public long LastUse;
    }

    /// <summary>
    /// One uploaded static mesh, shared by every cached baked scene that has the same geometry. A re-bake that only changes motion (Shatter's Blast / Gravity / Spin) produces identical
    /// meshes, so dragging such a slider uploads nothing; only a geometry change (Pieces, Thickness) uploads. Compared by content, never by id.
    /// </summary>
    private sealed class PooledPart
    {
        public int PartId;
        public int Refs;
        public int Hash;
        public required float[] Vertices;
        public required uint[] Indices;
        public float R, G, B, A;
        public int Cutout;
    }

    private readonly Dictionary<int, List<PooledPart>> _scenePartPool = new();

    private readonly Dictionary<string, CachedBakedScene> _sceneTransCache = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reportedSceneErrors = new(StringComparer.Ordinal);
    private float[]? _sceneAnimScratch;
    private long _sceneCacheTick;
    private const int MaxCachedSceneTransitions = 16;

    // Active scene transition being assembled in the current frame's draw loop
    private bool _pendingSceneActive;
    private int _pendingSceneTransId;
    private TransitionPhase _pendingScenePhase;
    private TransitionDefinition? _pendingSceneDef;
    private int _pendingSceneRoleMask;

    /// <summary>True when the layer belongs to a Stage 11 3D scene transition that can render on the GPU.</summary>
    private static bool IsSceneTransitionLayer(RenderLayer layer) =>
        s_sceneTransEntryPoint
        && SceneTransitionCompiler.Enabled
        && !layer.InScene3D
        && layer.Source.Phase is { Shader: { Mode: TransitionMode.Scene, IsScene: true } };

    /// <summary>
    /// Stage 11: marks the flat layer queued last to render into GPU role target 0 (From) or 1 (To) with its full effect chain.
    /// Returns true if the scene transition is active; false if it fell back (caller lets the layer draw plain).
    /// </summary>
    private bool MarkSceneTransitionRole(RenderLayer layer, TransitionPhase phase, TransitionDefinition def)
    {
        if (!s_sceneTransEntryPoint || !SceneTransitionCompiler.Enabled || !s_meshSupported || !s_modelSupported)
        {
            ReportSceneFailureOnce(def.Id, !SceneTransitionCompiler.Enabled ? "SPARKYEDIT_FX_SCENE=off" : (!s_sceneTransEntryPoint ? "SceneRenderer.dll lacks Stage 11 exports" : "3D model pipeline unavailable"));
            return false;
        }

        // Verify the baked scene is available BEFORE suppressing the flat layer draw; if broken, fall back cleanly to Cross Dissolve.
        if (ResolveOrBakeScene(phase, def) == null)
            return false;

        try
        {
            int role = phase.Incoming ? 1 : 0;
            SR_SetLastDrawSceneRole(_handle, role);
            if (!_pendingSceneActive || _pendingSceneTransId != phase.TransitionId)
            {
                _pendingSceneActive = true;
                _pendingSceneTransId = phase.TransitionId;
                _pendingScenePhase = phase;
                _pendingSceneDef = def;
                _pendingSceneRoleMask = 0;
            }
            _pendingSceneRoleMask |= 1 << role;
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            s_sceneTransEntryPoint = false;
            ReportSceneFailureOnce(def.Id, "Scene transitions need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).");
            return false;
        }
    }

    /// <summary>Emits the 3D scene transition block once both roles (or the lone Head/Tail role) have been captured into PairRT[0/1].</summary>
    private void FlushPendingSceneTransition(SceneEnvironment? environment)
    {
        if (!_pendingSceneActive || _pendingSceneDef == null)
            return;

        TransitionPhase phase = _pendingScenePhase;
        TransitionDefinition def = _pendingSceneDef;
        _pendingSceneActive = false;
        _pendingSceneDef = null;
        _pendingSceneRoleMask = 0;

        CachedBakedScene? cached = ResolveOrBakeScene(phase, def);
        if (cached == null)
            return;

        BakedSceneTransition baked = cached.Baked;
        float progress = Math.Clamp((float)phase.Progress, 0f, 1f);

        try
        {
            (Matrix4x4 viewProj, Vector3 eye) = baked.EvaluateCamera(progress, _canvasAspect);

            // Lighting: use timeline lights if present and allowed; otherwise use the transition's studio rig.
            bool timelineHasLights = environment is { Lights.Count: > 0 };
            bool overrideLights = !(timelineHasLights && baked.Lighting.UseTimelineLightsIfPresent);

            float* vp = stackalloc float[16];
            CopyMatrix(viewProj, vp);
            float* eyePtr = stackalloc float[3];
            eyePtr[0] = eye.X;
            eyePtr[1] = eye.Y;
            eyePtr[2] = eye.Z;

            float* ambPtr = stackalloc float[3];
            ambPtr[0] = baked.Lighting.Ambient.Length > 0 ? baked.Lighting.Ambient[0] : 0.34f;
            ambPtr[1] = baked.Lighting.Ambient.Length > 1 ? baked.Lighting.Ambient[1] : 0.35f;
            ambPtr[2] = baked.Lighting.Ambient.Length > 2 ? baked.Lighting.Ambient[2] : 0.38f;

            int lightCount = overrideLights ? Math.Min(baked.Lighting.Lights.Count, 8) : 0;
            NativeLight* lightsPtr = stackalloc NativeLight[Math.Max(1, lightCount)];
            for (int i = 0; i < lightCount; i++)
            {
                SceneLightDesc l = baked.Lighting.Lights[i];
                float vx = l.Vec.Length > 0 ? l.Vec[0] : 0f;
                float vy = l.Vec.Length > 1 ? l.Vec[1] : 1f;
                float vz = l.Vec.Length > 2 ? l.Vec[2] : 1f;
                if (l.Type == 0)
                {
                    Vector3 d = new(vx, vy, vz);
                    if (d.LengthSquared() > 1e-6f)
                        d = Vector3.Normalize(d);
                    vx = d.X;
                    vy = d.Y;
                    vz = d.Z;
                }
                lightsPtr[i] = new NativeLight
                {
                    VecType = new Vector4(vx, vy, vz, l.Type == 1 ? 1f : 0f),
                    ColorIntensity = new Vector4(
                        l.Color.Length > 0 ? l.Color[0] : 1f,
                        l.Color.Length > 1 ? l.Color[1] : 1f,
                        l.Color.Length > 2 ? l.Color[2] : 1f,
                        l.Intensity),
                    RangePad = new Vector4(l.Range, 0f, 0f, 0f),
                };
            }

            if (SR_BeginSceneBlock(_handle, vp, eyePtr, overrideLights ? 1 : 0, ambPtr, lightCount > 0 ? lightsPtr : null, lightCount) == 0)
                return;

            // Update any vertex-animated meshes (page curl, fold) for the current progress
            for (int m = 0; m < baked.Meshes.Count; m++)
            {
                SceneMeshAsset mesh = baked.Meshes[m];
                if (!mesh.IsAnimated || !cached.MeshParts.TryGetValue(mesh.Id, out int partId) || partId < 0)
                    continue;
                // The scratch buffer is OURS: it is never handed a baked keyframe array (SR_ModelPartUpdate copies it right away, so one buffer serves every animated mesh).
                // Using the array EvaluateVertices returned as the next scratch made later frames write into the baked keyframes (stale 3D Fold / Page Curl geometry on the first frames after a scrub).
                if (_sceneAnimScratch == null || _sceneAnimScratch.Length != mesh.Vertices.Length)
                    _sceneAnimScratch = new float[mesh.Vertices.Length];
                float[] verts = BakedSceneTransition.EvaluateVertices(mesh, progress, _sceneAnimScratch);
                fixed (float* vPtr = verts)
                fixed (uint* iPtr = mesh.Indices)
                {
                    SR_ModelPartUpdate(_handle, partId, vPtr, verts.Length / 8, iPtr, mesh.Indices.Length);
                }
            }

            float* worldPtr = stackalloc float[16];
            for (int o = 0; o < baked.Objects.Count; o++)
            {
                SceneObjectDesc obj = baked.Objects[o];
                if (!cached.MeshParts.TryGetValue(obj.MeshId, out int partId) || partId < 0)
                    continue;
                (Matrix4x4 world, float opacity) = BakedSceneTransition.EvaluateObject(obj, progress);
                if (opacity <= 0.001f)
                    continue;

                CopyMatrix(world, worldPtr);
                if (SR_AddModelPartEx(_handle, partId, worldPtr, opacity, null, 0) != 0)
                {
                    SR_SetLastDrawLiveTex(_handle, (int)obj.Source, obj.Specular, obj.Shininess);
                    if (obj.Unlit)
                        SR_SetLastDrawUnlit(_handle, 1);
                }
            }

            SR_EndSceneBlock(_handle);
        }
        catch (EntryPointNotFoundException)
        {
            s_sceneTransEntryPoint = false;
            ReportSceneFailureOnce(def.Id, "Scene transitions need a rebuilt SceneRenderer.dll (python BuildDlls.py --only renderer).");
        }
        catch (Exception ex)
        {
            ReportSceneFailureOnce(def.Id, ex.Message);
        }
    }

    private CachedBakedScene? ResolveOrBakeScene(TransitionPhase phase, TransitionDefinition def)
    {
        float[] paramValues = ExtractSceneParams(phase, def);
        float duration = phase.DurationSeconds > 0.05 ? (float)phase.DurationSeconds : 1.0f;
        int seed = Math.Max(1, phase.TransitionId);
        int aspectBucket = (int)MathF.Round(_canvasAspect * 1000f);

        // Build cache key: if the transition carries saved BakedSceneJson, key on its hash (the parameters are NOT part of that key: the resolver leaves the JSON out while a field is being dragged,
        // see ClipResolver.TryGetTransition, so the drag re-bakes live); otherwise key on template + params + duration + aspect + seed.
        string cacheKey;
        if (!string.IsNullOrWhiteSpace(phase.BakedSceneJson))
        {
            cacheKey = $"baked:{phase.TransitionId}:{phase.BakedSceneJson.GetHashCode(StringComparison.Ordinal)}";
        }
        else
        {
            var hc = new HashCode();
            hc.Add(def.Id, StringComparer.Ordinal);
            hc.Add(def.Template, StringComparer.Ordinal);
            hc.Add(seed);
            hc.Add((int)MathF.Round(duration * 100f));
            hc.Add(aspectBucket);
            for (int i = 0; i < paramValues.Length; i++)
                hc.Add(paramValues[i]);
            cacheKey = $"tpl:{def.Id}:{hc.ToHashCode()}";
        }

        if (_sceneTransCache.TryGetValue(cacheKey, out CachedBakedScene? existing))
        {
            existing.LastUse = ++_sceneCacheTick;
            return existing;
        }

        BakedSceneTransition? baked = null;
        if (!string.IsNullOrWhiteSpace(phase.BakedSceneJson))
            baked = BakedSceneTransition.FromJson(phase.BakedSceneJson);

        if (baked == null)
        {
            SceneBakeResult res = SceneTransitionCompiler.Bake(def.Id, def.Template ?? string.Empty, duration, _canvasAspect, seed, paramValues);
            if (!res.Success || res.Baked == null)
            {
                ReportSceneFailureOnce(def.Id, res.Error ?? "template bake failed");
                return null;
            }
            baked = res.Baked;
        }

        // Upload all meshes once into native ModelParts
        var parts = new Dictionary<string, int>(baked.Meshes.Count, StringComparer.Ordinal);
        var pooled = new List<PooledPart>();
        var owned = new List<int>();
        // Map each mesh to its first object's baseColor / blend flag so material alpha/color matches
        var objByMesh = new Dictionary<string, SceneObjectDesc>(StringComparer.Ordinal);
        foreach (SceneObjectDesc obj in baked.Objects)
            objByMesh.TryAdd(obj.MeshId, obj);

        foreach (SceneMeshAsset mesh in baked.Meshes)
        {
            if (mesh.Vertices.Length < 24 || mesh.Indices.Length < 3)
                continue;
            objByMesh.TryGetValue(mesh.Id, out SceneObjectDesc? owner);
            float* baseColor = stackalloc float[4];
            if (owner is { BaseColor.Length: >= 4 })
            {
                baseColor[0] = owner.BaseColor[0];
                baseColor[1] = owner.BaseColor[1];
                baseColor[2] = owner.BaseColor[2];
                baseColor[3] = owner.BaseColor[3];
            }
            else
            {
                baseColor[0] = baseColor[1] = baseColor[2] = baseColor[3] = 1f;
            }
            int cutout = owner is { Blend: true } ? 2 : 0;

            // A static mesh with the same geometry and material as one already on the GPU is shared; an animated one is rewritten every frame, so it is never shared
            PooledPart? shared = null;
            int contentHash = 0;
            if (!mesh.IsAnimated)
            {
                var hc = new HashCode();
                hc.AddBytes(MemoryMarshal.AsBytes(mesh.Vertices.AsSpan()));
                hc.AddBytes(MemoryMarshal.AsBytes(mesh.Indices.AsSpan()));
                hc.Add(baseColor[0]);
                hc.Add(baseColor[1]);
                hc.Add(baseColor[2]);
                hc.Add(baseColor[3]);
                hc.Add(cutout);
                contentHash = hc.ToHashCode();
                if (_scenePartPool.TryGetValue(contentHash, out List<PooledPart>? bucket))
                {
                    foreach (PooledPart candidate in bucket)
                    {
                        if (candidate.Cutout == cutout
                            && candidate.R == baseColor[0] && candidate.G == baseColor[1] && candidate.B == baseColor[2] && candidate.A == baseColor[3]
                            && candidate.Vertices.AsSpan().SequenceEqual(mesh.Vertices.AsSpan())
                            && candidate.Indices.AsSpan().SequenceEqual(mesh.Indices.AsSpan()))
                        {
                            shared = candidate;
                            break;
                        }
                    }
                }
            }

            if (shared != null)
            {
                shared.Refs++;
                pooled.Add(shared);
                parts[mesh.Id] = shared.PartId;
                continue;
            }

            fixed (float* vPtr = mesh.Vertices)
            fixed (uint* iPtr = mesh.Indices)
            {
                int partId = SR_ModelPartCreate(_handle, vPtr, mesh.Vertices.Length / 8, iPtr, mesh.Indices.Length, null, 0, 0, baseColor, cutout, 0.5f);
                if (partId < 0)
                    continue;
                parts[mesh.Id] = partId;
                if (mesh.IsAnimated)
                {
                    owned.Add(partId);
                    continue;
                }
                var part = new PooledPart
                {
                    PartId = partId, Refs = 1, Hash = contentHash, Vertices = mesh.Vertices, Indices = mesh.Indices,
                    R = baseColor[0], G = baseColor[1], B = baseColor[2], A = baseColor[3], Cutout = cutout,
                };
                if (!_scenePartPool.TryGetValue(contentHash, out List<PooledPart>? list))
                    _scenePartPool[contentHash] = list = new List<PooledPart>(1);
                list.Add(part);
                pooled.Add(part);
            }
        }

        var entry = new CachedBakedScene { Baked = baked, MeshParts = parts, Pooled = pooled, Owned = owned, LastUse = ++_sceneCacheTick };
        _sceneTransCache[cacheKey] = entry;
        EvictOldSceneTransitions();
        return entry;
    }

    private void EvictOldSceneTransitions()
    {
        while (_sceneTransCache.Count > MaxCachedSceneTransitions)
        {
            string? oldestKey = null;
            long oldestTick = long.MaxValue;
            foreach (KeyValuePair<string, CachedBakedScene> kv in _sceneTransCache)
            {
                if (kv.Value.LastUse < oldestTick)
                {
                    oldestTick = kv.Value.LastUse;
                    oldestKey = kv.Key;
                }
            }
            if (oldestKey == null)
                break;
            ReleaseCachedScene(_sceneTransCache[oldestKey]);
            _sceneTransCache.Remove(oldestKey);
        }
    }

    private void ReleaseCachedScene(CachedBakedScene entry)
    {
        if (_handle == IntPtr.Zero)
            return;
        foreach (int partId in entry.Owned)
            SR_ModelPartRelease(_handle, partId);
        entry.Owned.Clear();

        foreach (PooledPart part in entry.Pooled)
        {
            if (--part.Refs > 0)
                continue; // another cached scene still draws it
            SR_ModelPartRelease(_handle, part.PartId);
            if (_scenePartPool.TryGetValue(part.Hash, out List<PooledPart>? bucket))
            {
                bucket.Remove(part);
                if (bucket.Count == 0)
                    _scenePartPool.Remove(part.Hash);
            }
        }
        entry.Pooled.Clear();
        entry.MeshParts.Clear();
    }

    private void DisposeSceneTransitionResources()
    {
        foreach (CachedBakedScene entry in _sceneTransCache.Values)
            ReleaseCachedScene(entry);
        _sceneTransCache.Clear();
        _scenePartPool.Clear();
        _sceneAnimScratch = null;
    }

    private static float[] ExtractSceneParams(TransitionPhase phase, TransitionDefinition def)
    {
        int count = Math.Max(def.Params.Count, def.DefaultParams.Length);
        float[] values = new float[count];
        for (int i = 0; i < count; i++)
            values[i] = phase.Settings is { } s ? s[i] : (i < def.DefaultParams.Length ? def.DefaultParams[i] : 0f);
        return values;
    }

    private void ReportSceneFailureOnce(string id, string reason)
    {
        if (_reportedSceneErrors.Add(id + "|" + reason))
        {
            SparkyLogger.Log($"legacy=scene transition failed ({id}): {reason}", "EffectPerformance");
            SparkyEdit.Mcp.ShaderDiagnostics.Record("transition", id, reason);
        }
    }

    private static void CopyMatrix(Matrix4x4 m, float* dst)
    {
        dst[0] = m.M11; dst[1] = m.M12; dst[2] = m.M13; dst[3] = m.M14;
        dst[4] = m.M21; dst[5] = m.M22; dst[6] = m.M23; dst[7] = m.M24;
        dst[8] = m.M31; dst[9] = m.M32; dst[10] = m.M33; dst[11] = m.M34;
        dst[12] = m.M41; dst[13] = m.M42; dst[14] = m.M43; dst[15] = m.M44;
    }

    // ---- Stage 11 native exports ----

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetLastDrawSceneRole(IntPtr renderer, int role);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetLastDrawLiveTex(IntPtr renderer, int role, float specular, float shininess);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_BeginSceneBlock(IntPtr renderer, float* viewProj16, float* eye3, int overrideLights, float* ambientRgb, NativeLight* lights, int lightCount);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_EndSceneBlock(IntPtr renderer);
}
