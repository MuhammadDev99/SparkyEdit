namespace SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;

using SparkyEdit.PlaybackPipeline.SceneComposition;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

/// <summary>
/// One piece of real 3D geometry a custom world hands the editor for one frame (contract output <c>geometry</c>).
/// Vertices are 8 floats each: position (x y z), normal (x y z), uv (u v). Units: canvas heights, +X right, +Y up, +Z toward the viewer, origin at the clip's centre
/// (the same space as the camera input and as the 3D particle emitters). <see cref="Id"/> is stable between frames so the GPU copy can be updated in place.
/// </summary>
public sealed class CustomMeshPart
{
    public const uint FlagUnlit = 1, FlagSeeThrough = 2, FlagDoubleSided = 4;

    public required uint Id { get; init; }
    public required float[] Vertices { get; init; }
    public required uint[] Indices { get; init; }
    public Vector4 BaseColor { get; init; } = Vector4.One;
    public float Opacity { get; init; } = 1f;
    public uint Flags { get; init; }

    public int VertexCount => Vertices.Length / 8;
    public bool Unlit => (Flags & FlagUnlit) != 0;
    public bool SeeThrough => (Flags & FlagSeeThrough) != 0;
}

/// <summary>
/// Everything a custom world sent for one frame besides its picture. Built by <see cref="CustomWorldReader"/>. Open ended on purpose: the wire format is a list of
/// typed, length prefixed blocks, so a block type this editor does not know is skipped (and listed in <see cref="UnknownBlocks"/>) and never breaks the frame.
/// </summary>
public sealed class CustomWorldFrame
{
    public static readonly CustomWorldFrame Empty = new();

    public IReadOnlyList<CustomMeshPart> Meshes { get; init; } = [];
    public IReadOnlyList<SceneLight> Lights { get; init; } = [];

    /// <summary>Four letter names of the blocks this editor skipped because it does not know them (a newer world on an older editor).</summary>
    public IReadOnlyList<string> UnknownBlocks { get; init; } = [];

    /// <summary>Set when a block was damaged; the good blocks before it are kept and this says what went wrong (reported, never silent).</summary>
    public string? Problem { get; init; }

    public bool IsEmpty => Meshes.Count == 0 && Lights.Count == 0;
}

/// <summary>
/// Reads the world section that follows a custom clip's BGRA picture when the response header has flag bit 2 (see docs/ai/subsystems/custom-clip-contract.md).
/// <code>
/// section : "SPWD" u32 version u32 blockCount, then blockCount x { char[4] type, u32 byteLength, byte[byteLength] payload }
/// MESH    : u32 id, u32 vertexCount, u32 indexCount, f32 r g b a, f32 opacity, u32 flags, f32[vertexCount * 8], u32[indexCount]
/// LITE    : u32 count, then count x { u32 type (0 sun, 1 bulb), f32 x y z (sun: direction TOWARD the light, bulb: position), f32 r g b, f32 intensity, f32 range, u32 castShadow }   (40 bytes each)
/// </code>
/// All numbers little endian. Limits keep a broken world from eating memory: see the Max constants.
/// </summary>
public static class CustomWorldReader
{
    public const int Version = 1;
    public const int MaxSectionBytes = 256 * 1024 * 1024;
    public const int MaxBlocks = 4096;
    public const int MaxVerticesPerPart = 4_000_000;
    public const int MaxLights = 64;

    private const int MeshHeaderBytes = 36;   // u32 id, vertexCount, indexCount (12) + f32 r g b a (16) + f32 opacity (4) + u32 flags (4)
    private const int LightBytes = 40;

    public static CustomWorldFrame Read(byte[] section)
    {
        try
        {
            using var stream = new MemoryStream(section, writable: false);
            using var r = new BinaryReader(stream);

            if (section.Length < 12 || r.ReadByte() != 'S' || r.ReadByte() != 'P' || r.ReadByte() != 'W' || r.ReadByte() != 'D')
                return new CustomWorldFrame { Problem = "the world section does not start with 'SPWD'" };

            uint version = r.ReadUInt32();
            uint count = r.ReadUInt32();
            if (version < 1)
                return new CustomWorldFrame { Problem = $"world section version {version} is not valid" };
            if (count > MaxBlocks)
                return new CustomWorldFrame { Problem = $"world section declares {count} blocks (limit {MaxBlocks})" };

            var meshes = new List<CustomMeshPart>();
            var lights = new List<SceneLight>();
            var unknown = new List<string>();
            string? problem = null;

            for (uint i = 0; i < count; i++)
            {
                if (stream.Length - stream.Position < 8)
                {
                    problem = $"block {i} is cut off";
                    break;
                }

                string type = new(r.ReadChars(4));
                uint length = r.ReadUInt32();
                if (length > stream.Length - stream.Position)
                {
                    problem = $"block '{type}' claims {length} bytes but only {stream.Length - stream.Position} remain";
                    break;
                }

                long end = stream.Position + length;
                try
                {
                    switch (type)
                    {
                        case "MESH":
                            if (ReadMesh(r, length) is { } part)
                                meshes.Add(part);
                            else
                                problem ??= "a MESH block was malformed and was skipped";
                            break;
                        case "LITE":
                            if (!ReadLights(r, length, lights))
                                problem ??= "a LITE block was malformed and was skipped";
                            break;
                        default:
                            unknown.Add(type);   // length prefixed, so skipping is always safe: this is what keeps new block types from breaking old editors
                            break;
                    }
                }
                catch (EndOfStreamException)
                {
                    problem ??= $"block '{type}' ended early";
                }
                stream.Position = end;
            }

            return new CustomWorldFrame { Meshes = meshes, Lights = lights, UnknownBlocks = unknown, Problem = problem };
        }
        catch (Exception ex)
        {
            return new CustomWorldFrame { Problem = $"the world section could not be read: {ex.Message}" };
        }
    }

    private static CustomMeshPart? ReadMesh(BinaryReader r, uint length)
    {
        if (length < MeshHeaderBytes)
            return null;

        uint id = r.ReadUInt32();
        uint vc = r.ReadUInt32();
        uint ic = r.ReadUInt32();
        var color = new Vector4(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        float opacity = r.ReadSingle();
        uint flags = r.ReadUInt32();

        if (vc == 0 || ic == 0 || ic % 3 != 0 || vc > MaxVerticesPerPart || ic > (uint)MaxVerticesPerPart * 6)
            return null;
        if (length != MeshHeaderBytes + (ulong)vc * 32 + (ulong)ic * 4)
            return null;

        float[] verts = new float[vc * 8];
        for (int i = 0; i < verts.Length; i++)
            verts[i] = r.ReadSingle();

        uint[] idx = new uint[ic];
        for (int i = 0; i < idx.Length; i++)
        {
            idx[i] = r.ReadUInt32();
            if (idx[i] >= vc)
                return null;   // an index past the vertices would read GPU memory it does not own: refuse the whole part
        }

        if ((flags & CustomMeshPart.FlagDoubleSided) != 0)
            (verts, idx) = MakeDoubleSided(verts, idx);

        return new CustomMeshPart { Id = id, Vertices = verts, Indices = idx, BaseColor = color, Opacity = Math.Clamp(opacity, 0f, 1f), Flags = flags };
    }

    /// <summary>
    /// The renderer culls back faces, so a thin surface (a shard of latex, a leaf, a sheet of water) would vanish from behind. A double sided part is therefore sent to it as two closed halves:
    /// the original, and a copy with reversed triangles and negated normals that is lit correctly from the other side.
    /// </summary>
    private static (float[] Vertices, uint[] Indices) MakeDoubleSided(float[] verts, uint[] idx)
    {
        int vc = verts.Length / 8;
        float[] v2 = new float[verts.Length * 2];
        Array.Copy(verts, v2, verts.Length);
        for (int i = 0; i < vc; i++)
        {
            int s = i * 8, d = verts.Length + s;
            v2[d] = verts[s];
            v2[d + 1] = verts[s + 1];
            v2[d + 2] = verts[s + 2];
            v2[d + 3] = -verts[s + 3];
            v2[d + 4] = -verts[s + 4];
            v2[d + 5] = -verts[s + 5];
            v2[d + 6] = verts[s + 6];
            v2[d + 7] = verts[s + 7];
        }

        uint[] i2 = new uint[idx.Length * 2];
        Array.Copy(idx, i2, idx.Length);
        for (int t = 0; t < idx.Length; t += 3)
        {
            i2[idx.Length + t] = idx[t] + (uint)vc;
            i2[idx.Length + t + 1] = idx[t + 2] + (uint)vc;   // reversed winding
            i2[idx.Length + t + 2] = idx[t + 1] + (uint)vc;
        }
        return (v2, i2);
    }

    private static bool ReadLights(BinaryReader r, uint length, List<SceneLight> into)
    {
        if (length < 4)
            return false;
        uint n = r.ReadUInt32();
        if (n > MaxLights || length != 4 + (ulong)n * LightBytes)
            return false;

        for (uint i = 0; i < n; i++)
        {
            uint type = r.ReadUInt32();
            var vec = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            var col = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            float intensity = r.ReadSingle();
            float range = r.ReadSingle();
            bool shadow = r.ReadUInt32() != 0;
            into.Add(new SceneLight(type == 0 ? SceneLightType.Directional : SceneLightType.Point, vec, col, intensity, range, shadow));
        }
        return true;
    }
}
