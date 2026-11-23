namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;

/// <summary>
/// How the joints of ONE glTF skin map onto the model's bones: a vertex stores a joint number of its skin, <see cref="JointBones"/> turns it into a bone of the
/// <see cref="ModelSkeleton"/>, and <see cref="InverseBind"/> is that joint's inverse bind matrix (already in the row vector layout of System.Numerics, see <see cref="GltfLoader"/>).
/// </summary>
public sealed class ModelSkinBinding
{
    public required int[] JointBones { get; init; }
    public required Matrix4x4[] InverseBind { get; init; }
}

/// <summary>
/// The bones of a rigged model (the joints of its glTF skins) with their rest pose. Bones are sorted so that a parent always has a LOWER index than its children
/// (one pass computes every world matrix). Bind transforms are local to the parent bone; a root bone's is relative to the model (it carries the transforms of any
/// non-bone nodes above it, such as the "Armature" node Blender exports). Immutable and shared between every clip that uses the model.
/// </summary>
public sealed class ModelSkeleton
{
    /// <summary>The first this many bones can be posed (the Pose effect has this many Rotation rows). Bones past it keep their rest pose.</summary>
    public const int MaxPosable = 128;

    public required string[] Names { get; init; }

    /// <summary>Index of the parent bone, -1 for a root. Always smaller than the bone's own index.</summary>
    public required int[] Parents { get; init; }

    public required Vector3[] BindTranslation { get; init; }
    public required Quaternion[] BindRotation { get; init; }
    public required Vector3[] BindScale { get; init; }

    /// <summary>One entry per glTF skin of the file that has at least one mesh on it (parts point at theirs by index).</summary>
    public required ModelSkinBinding[] Skins { get; init; }

    public int Count => Names.Length;

    /// <summary>How many bones the Pose effect can pose.</summary>
    public int PosableCount => Math.Min(Count, MaxPosable);

    private int _signature;

    /// <summary>A number that is the same for models with the same bone names and hierarchy (the Effect Controls use it to tell whether two clips can share a Pose section).</summary>
    public int Signature
    {
        get
        {
            if (_signature != 0)
                return _signature;
            HashCode h = new();
            for (int i = 0; i < Count; i++)
            {
                h.Add(Names[i], StringComparer.Ordinal);
                h.Add(Parents[i]);
            }
            int value = h.ToHashCode();
            _signature = value == 0 ? 1 : value;
            return _signature;
        }
    }

    /// <summary>How many bones lie between this bone and its root (a root has depth 0).</summary>
    public int DepthOf(int bone)
    {
        int depth = 0;
        for (int p = Parents[bone]; p >= 0 && depth < 256; p = Parents[p])
            depth++;
        return depth;
    }

    /// <summary>The world matrix of every bone (row vectors: v * M) in model space, for the rest pose or <paramref name="pose"/> (a rotation applied in each bone's own rest frame).</summary>
    public void ComputeGlobals(ModelPose? pose, Matrix4x4[] globals)
    {
        for (int i = 0; i < Count; i++)
        {
            Matrix4x4 rotation = Matrix4x4.CreateFromQuaternion(BindRotation[i]);
            if (pose != null && i < pose.Count && !pose.IsRestBone(i))
                rotation = PoseMath.RotationOf(pose.Euler[i]) * rotation;

            Matrix4x4 local = Matrix4x4.CreateScale(BindScale[i]) * rotation * Matrix4x4.CreateTranslation(BindTranslation[i]);
            int parent = Parents[i];
            globals[i] = parent >= 0 ? local * globals[parent] : local;
        }
    }

    /// <summary>The matrices that move a vertex from the rest pose to the pose, for every joint of skin <paramref name="skin"/>: inverse bind * the bone's world matrix.</summary>
    public void ComputeJointMatrices(int skin, Matrix4x4[] globals, Matrix4x4[] joints)
    {
        ModelSkinBinding binding = Skins[skin];
        for (int j = 0; j < binding.JointBones.Length; j++)
        {
            int bone = binding.JointBones[j];
            joints[j] = bone >= 0 && bone < Count ? binding.InverseBind[j] * globals[bone] : Matrix4x4.Identity;
        }
    }
}

/// <summary>
/// A pose: for every bone the rotation (degrees, X / Y / Z in the order of the clip's own Rotation) applied on top of its rest rotation, in the bone's own rest axes.
/// All zero = the rest pose. Immutable; compares by value so the renderer can tell when a frame needs the model skinned again.
/// </summary>
public sealed class ModelPose : IEquatable<ModelPose>
{
    public Vector3[] Euler { get; }
    public int Count => Euler.Length;
    private readonly int _hash;

    public ModelPose(Vector3[] euler)
    {
        Euler = euler;
        HashCode h = new();
        for (int i = 0; i < euler.Length; i++)
            h.Add(euler[i]);
        _hash = h.ToHashCode();
    }

    public bool IsRestBone(int bone) => (uint)bone >= (uint)Euler.Length || Euler[bone] == Vector3.Zero;

    /// <summary>True when no bone is turned.</summary>
    public bool IsRest
    {
        get
        {
            for (int i = 0; i < Euler.Length; i++)
            {
                if (Euler[i] != Vector3.Zero)
                    return false;
            }
            return true;
        }
    }

    public bool Equals(ModelPose? other)
    {
        if (other is null || other._hash != _hash || other.Euler.Length != Euler.Length)
            return false;
        for (int i = 0; i < Euler.Length; i++)
        {
            if (Euler[i] != other.Euler[i])
                return false;
        }
        return true;
    }

    public override bool Equals(object? obj) => obj is ModelPose p && Equals(p);

    public override int GetHashCode() => _hash;
}

/// <summary>The Euler convention of a bone's Rotation parameter: the same as a clip's Rotation (Z, with a clockwise parameter, then X, then Y), so the numbers feel the same everywhere.</summary>
public static class PoseMath
{
    private const double Deg2Rad = Math.PI / 180.0;
    private const double Rad2Deg = 180.0 / Math.PI;

    public static Matrix4x4 RotationOf(Vector3 degrees)
        => Matrix4x4.CreateRotationZ((float)(-degrees.Z * Deg2Rad))
         * Matrix4x4.CreateRotationX((float)(degrees.X * Deg2Rad))
         * Matrix4x4.CreateRotationY((float)(degrees.Y * Deg2Rad));

    /// <summary>The inverse of <see cref="RotationOf"/> (the rotation part of <paramref name="m"/> only): X / Y / Z degrees that give this turn.</summary>
    public static Vector3 EulerOf(Matrix4x4 m)
    {
        double sb = Math.Clamp(-(double)m.M32, -1.0, 1.0);
        double b = Math.Asin(sb), c, a;
        if (Math.Abs(sb) < 0.99999)
        {
            c = Math.Atan2(m.M31, m.M33);
            a = Math.Atan2(m.M12, m.M22);
        }
        else
        {
            c = 0.0;
            a = Math.Atan2(-m.M21, m.M11);
        }
        return new Vector3((float)(b * Rad2Deg), (float)(c * Rad2Deg), (float)(-a * Rad2Deg));
    }
}

/// <summary>The vertex data of one <see cref="ModelPart"/> that a skeleton moves: the rest vertices in the mesh's own space and, per vertex, four joints (of the part's skin) with their weights.</summary>
public sealed class ModelPartSkin
{
    /// <summary>Which <see cref="ModelSkeleton.Skins"/> entry the joint numbers belong to.</summary>
    public required int Skin { get; init; }

    /// <summary>Vertices as the file stores them (before any node transform).</summary>
    public required Vector3[] Positions { get; init; }
    public Vector3[]? Normals { get; init; }

    /// <summary>4 joint numbers per vertex.</summary>
    public required ushort[] Joints { get; init; }

    /// <summary>4 weights per vertex, summing to 1 (a vertex without any weight is bound to joint 0 with weight 1).</summary>
    public required float[] Weights { get; init; }
}

/// <summary>Scratch matrices for posing one model instance again and again without allocating.</summary>
public sealed class SkinWorkspace
{
    private readonly Matrix4x4[] _globals;
    private readonly Matrix4x4[][] _joints;

    public SkinWorkspace(ModelSkeleton skeleton)
    {
        _globals = new Matrix4x4[skeleton.Count];
        _joints = new Matrix4x4[skeleton.Skins.Length][];
        for (int i = 0; i < _joints.Length; i++)
            _joints[i] = new Matrix4x4[skeleton.Skins[i].JointBones.Length];
    }

    public Matrix4x4[] Globals => _globals;

    public Matrix4x4[] JointsOf(int skin) => _joints[skin];

    /// <summary>Computes every bone's world matrix and every skin's joint matrices for <paramref name="pose"/> (null = rest).</summary>
    public void Update(ModelSkeleton skeleton, ModelPose? pose)
    {
        skeleton.ComputeGlobals(pose, _globals);
        for (int s = 0; s < _joints.Length; s++)
            skeleton.ComputeJointMatrices(s, _globals, _joints[s]);
    }
}

public static class ModelSkinner
{
    private const int Chunk = 4096;

    /// <summary>
    /// Moves the vertices of one part by the joint matrices of its skin (linear blend skinning). <paramref name="positions"/> (and <paramref name="normals"/>, when the part has them)
    /// receive the result in model space. Runs in parallel for big parts. Normals are turned only (the pose is rotations), then normalised.
    /// </summary>
    public static void Skin(ModelPartSkin skin, Matrix4x4[] joints, Vector3[] positions, Vector3[]? normals)
    {
        int count = Math.Min(skin.Positions.Length, positions.Length);
        if (count <= 0)
            return;

        bool withNormals = normals != null && skin.Normals != null && normals.Length >= count && skin.Normals.Length >= count;
        int chunks = (count + Chunk - 1) / Chunk;
        if (chunks <= 1)
        {
            SkinRange(skin, joints, positions, normals, withNormals, 0, count);
            return;
        }

        Parallel.For(0, chunks, c =>
        {
            int start = c * Chunk;
            SkinRange(skin, joints, positions, normals, withNormals, start, Math.Min(count, start + Chunk));
        });
    }

    private static void SkinRange(ModelPartSkin skin, Matrix4x4[] joints, Vector3[] positions, Vector3[]? normals, bool withNormals, int start, int end)
    {
        Vector3[] source = skin.Positions;
        Vector3[]? sourceNormals = skin.Normals;
        ushort[] ji = skin.Joints;
        float[] jw = skin.Weights;
        int jointCount = joints.Length;

        for (int v = start; v < end; v++)
        {
            Vector3 p = source[v];
            Vector3 n = withNormals ? sourceNormals![v] : default;
            Vector3 accP = default, accN = default;
            float used = 0f;

            for (int k = 0; k < 4; k++)
            {
                float w = jw[(v * 4) + k];
                if (w <= 0f)
                    continue;
                int j = ji[(v * 4) + k];
                if (j >= jointCount)
                    continue;

                ref readonly Matrix4x4 m = ref joints[j];
                accP += Vector3.Transform(p, m) * w;
                if (withNormals)
                    accN += Vector3.TransformNormal(n, m) * w;
                used += w;
            }

            if (used <= 1e-6f)
            {
                positions[v] = p;      // no influence at all: the vertex stays where the file put it
                if (withNormals)
                    normals![v] = n;
                continue;
            }

            positions[v] = accP / used;
            if (withNormals)
            {
                float len = accN.Length();
                normals![v] = len > 1e-12f ? accN / len : n;
            }
        }
    }
}
