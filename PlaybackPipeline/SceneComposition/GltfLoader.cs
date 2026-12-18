namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>
/// Reads a glTF 2.0 file (.gltf with its .bin / image files next to it, or a self-contained .glb) into a <see cref="ModelData"/>.
/// What is read: the node tree of the default scene (every node's transform is baked into its meshes), triangle / strip / fan primitives with
/// POSITION, NORMAL, TEXCOORD_0 and COLOR_0, and the base colour of each material (factor + texture, also the old specular-glossiness extension).
/// See-through materials (water, glass, ice) are found by every sign an exporter may leave (alphaMode BLEND, KHR_materials_transmission, a base colour alpha below 1, the
/// material's name) and by the alpha channel of the texture. Each primitive is then split into a solid, a cut-out and a see-through part triangle by triangle, so a Minecraft
/// world made of ONE texture atlas still gets see-through water next to cut-out leaves. All of it is plain C#: the renderer only needs a per draw opacity.
/// Skins ARE read (joints, weights, inverse bind matrices) so a rigged model can be posed, see ModelSkeleton. What is NOT read: animations, morph targets, cameras, lights, sparse accessors and any other material property.
/// Draco / meshopt compressed files are refused with a clear message.
/// Pure CPU code: no GPU, no UI, safe on any thread. Every problem with the file is an <see cref="InvalidDataException"/> whose message is fit for the user.
/// </summary>
public static class GltfLoader
{
    /// <summary>
    /// A model with more triangles than this is refused. The preview is drawn by the software renderer, so frame time and memory grow with the count:
    /// a few million triangles already play slowly, and each triangle costs roughly 100 bytes while the file is read. Raise it only as far as the machine copes.
    /// </summary>
    public const int MaxTriangles = 12_000_000;

    private const int MaxTextureSide = 2048;
    private const int MaxNodeDepth = 64;
    private const uint GlbMagic = 0x46546C67;       // "glTF"
    private const uint GlbChunkJson = 0x4E4F534A;   // "JSON"
    private const uint GlbChunkBin = 0x004E4942;    // "BIN\0"

    public static ModelData Load(string path)
    {
        try
        {
            byte[] file = File.ReadAllBytes(path);
            ReadContainer(file, out byte[] json, out byte[]? glbBinary);

            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true });
            string baseDirectory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? string.Empty;
            return new Reader(document.RootElement, baseDirectory, glbBinary).Build();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException or ArgumentException or IndexOutOfRangeException)
        {
            throw new InvalidDataException("The glTF file is damaged or incomplete: " + ex.Message, ex);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // CONTAINER (.gltf = plain JSON, .glb = 12 byte header + chunks)
    // ---------------------------------------------------------------------------------------------------------------

    private static void ReadContainer(byte[] file, out byte[] json, out byte[]? binary)
    {
        binary = null;

        if (file.Length >= 12 && BinaryPrimitives.ReadUInt32LittleEndian(file) == GlbMagic)
        {
            uint version = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(4));
            if (version != 2)
                throw new InvalidDataException($"Only glTF 2.0 is supported (this GLB is version {version}).");

            long total = Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(8)), (uint)file.Length);
            byte[]? jsonChunk = null;
            long position = 12;
            while (position + 8 <= total)
            {
                long length = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan((int)position));
                uint type = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan((int)position + 4));
                position += 8;
                if (position + length > file.Length)
                    throw new InvalidDataException("The GLB file is truncated.");

                if (type == GlbChunkJson && jsonChunk == null)
                    jsonChunk = file[(int)position..(int)(position + length)];
                else if (type == GlbChunkBin && binary == null)
                    binary = file[(int)position..(int)(position + length)];

                position += (length + 3) & ~3L;   // chunks are padded to 4 bytes
            }

            json = jsonChunk ?? throw new InvalidDataException("The GLB file has no JSON chunk.");
            return;
        }

        int skip = file.Length >= 3 && file[0] == 0xEF && file[1] == 0xBB && file[2] == 0xBF ? 3 : 0;   // UTF-8 byte order mark
        json = skip == 0 ? file : file[skip..];
    }

    // ---------------------------------------------------------------------------------------------------------------
    // READER
    // ---------------------------------------------------------------------------------------------------------------

    private sealed class Reader
    {
        private readonly JsonElement _root;
        private readonly string _baseDirectory;
        private readonly byte[]? _glbBinary;

        private readonly Dictionary<int, byte[]> _buffers = [];
        private readonly Dictionary<int, ModelMaterial> _materials = [];
        private readonly Dictionary<int, ModelTexture?> _textures = [];
        private readonly List<ModelPart> _parts = [];
        private long _triangles;
        private readonly Dictionary<ModelMaterial, AlphaHint> _hints = [];
        private readonly Dictionary<ModelTexture, bool> _textureHasAlpha = [];
        private readonly Dictionary<string, long[]> _stats = [];   // material name -> triangles (solid, cut out, see-through)

        // ---- skeleton (see BuildSkeleton) ----
        private ModelSkeleton? _skeleton;
        private readonly Dictionary<int, int> _skinBindingOf = [];     // glTF skin index -> index in ModelSkeleton.Skins
        private Matrix4x4[][]? _restJoints;                            // per skin binding: the joint matrices of the rest pose

        /// <summary>What the file says about a material's transparency. <see cref="UsesAlpha"/>: the texture's alpha channel is meant to count (alphaMode is not OPAQUE, or another sign).</summary>
        private readonly record struct AlphaHint(bool Explicit, bool ByName, bool UsesAlpha, string Name);

        private static readonly Regex SeeThroughName = new(@"(?<![a-z])(water|glass|ice|window|pane|stained|transparent|translucent)(?![a-z])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Opacity given to a material that is named like water / glass but carries no alpha anywhere in the file.</summary>
        private const float NamedSeeThroughOpacity = 0.6f;

        public Reader(JsonElement root, string baseDirectory, byte[]? glbBinary)
        {
            _root = root;
            _baseDirectory = baseDirectory;
            _glbBinary = glbBinary;
        }

        public ModelData Build()
        {
            RefuseCompressedFiles();

            if (TryArray(_root, "nodes", out JsonElement nodes) && nodes.GetArrayLength() > 0)
            {
                BuildSkeleton(nodes);
                foreach (int rootNode in SceneRoots(nodes))
                    Visit(rootNode, Matrix4x4.Identity, 0, []);
            }
            else if (TryArray(_root, "meshes", out JsonElement meshes))
            {
                for (int i = 0; i < meshes.GetArrayLength(); i++)
                    AddMesh(i, Matrix4x4.Identity);
            }

            if (_parts.Count == 0)
                throw new InvalidDataException("The model has no triangle meshes to show.");

            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            int vertices = 0;
            foreach (ModelPart part in _parts)
            {
                vertices += part.Positions.Length;
                foreach (Vector3 p in part.Positions)
                {
                    if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z))
                        continue;
                    min = Vector3.Min(min, p);
                    max = Vector3.Max(max, p);
                }
            }
            if (min.X > max.X)
                throw new InvalidDataException("The model has no usable vertices.");

            Vector3 center = (min + max) * 0.5f;
            float radiusSquared = 0f;
            foreach (ModelPart part in _parts)
            {
                foreach (Vector3 p in part.Positions)
                {
                    if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z))
                        continue;
                    radiusSquared = MathF.Max(radiusSquared, Vector3.DistanceSquared(p, center));
                }
            }

            return new ModelData
            {
                Parts = _parts,
                Min = min,
                Max = max,
                Radius = MathF.Sqrt(radiusSquared),
                TriangleCount = (int)_triangles,
                VertexCount = vertices,
                Skeleton = _parts.Any(static part => part.Skin != null) ? _skeleton : null,
            };
        }

        private void RefuseCompressedFiles()
        {
            if (!TryArray(_root, "extensionsRequired", out JsonElement required))
                return;

            foreach (JsonElement name in required.EnumerateArray())
            {
                string? text = name.ValueKind == JsonValueKind.String ? name.GetString() : null;
                if (text == "KHR_draco_mesh_compression")
                    throw new InvalidDataException("This model uses Draco mesh compression, which is not supported yet. Export it again without compression.");
                if (text == "EXT_meshopt_compression")
                    throw new InvalidDataException("This model uses meshopt compression, which is not supported yet. Export it again without compression.");
            }
        }

        // ---- node tree ----

        private IEnumerable<int> SceneRoots(JsonElement nodes)
        {
            if (TryArray(_root, "scenes", out JsonElement scenes) && scenes.GetArrayLength() > 0)
            {
                int index = _root.TryGetProperty("scene", out JsonElement s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : 0;
                if (index < 0 || index >= scenes.GetArrayLength())
                    index = 0;

                if (TryArray(scenes[index], "nodes", out JsonElement sceneNodes))
                {
                    foreach (JsonElement n in sceneNodes.EnumerateArray())
                        yield return n.GetInt32();
                    yield break;
                }
            }

            // No scene: every node nobody lists as a child is a root
            int count = nodes.GetArrayLength();
            bool[] isChild = new bool[count];
            for (int i = 0; i < count; i++)
            {
                if (!TryArray(nodes[i], "children", out JsonElement children))
                    continue;
                foreach (JsonElement c in children.EnumerateArray())
                {
                    int child = c.GetInt32();
                    if (child >= 0 && child < count)
                        isChild[child] = true;
                }
            }
            for (int i = 0; i < count; i++)
            {
                if (!isChild[i])
                    yield return i;
            }
        }

        private void Visit(int index, Matrix4x4 parent, int depth, HashSet<int> path)
        {
            if (!TryArray(_root, "nodes", out JsonElement nodes) || index < 0 || index >= nodes.GetArrayLength())
                return;
            if (depth > MaxNodeDepth || !path.Add(index))
                return;   // too deep, or a node that is its own ancestor

            JsonElement node = nodes[index];
            Matrix4x4 world = LocalMatrix(node) * parent;   // row vectors: the child's matrix comes first

            if (node.TryGetProperty("mesh", out JsonElement mesh) && mesh.ValueKind == JsonValueKind.Number)
            {
                int skin = node.TryGetProperty("skin", out JsonElement skinIndex) && skinIndex.ValueKind == JsonValueKind.Number ? skinIndex.GetInt32() : -1;
                AddMesh(mesh.GetInt32(), world, skin);
            }

            if (TryArray(node, "children", out JsonElement children))
            {
                foreach (JsonElement child in children.EnumerateArray())
                    Visit(child.GetInt32(), world, depth + 1, path);
            }

            path.Remove(index);
        }

        /// <summary>
        /// A node's own matrix. glTF stores matrices column-major and multiplies column vectors (v' = M v); System.Numerics is row-vector (v' = v M),
        /// so reading the 16 numbers straight into a Matrix4x4 gives exactly the matrix we need.
        /// </summary>
        private static Matrix4x4 LocalMatrix(JsonElement node)
        {
            if (node.TryGetProperty("matrix", out JsonElement m) && m.ValueKind == JsonValueKind.Array && m.GetArrayLength() == 16)
            {
                float[] a = Floats(m);
                return new Matrix4x4(a[0], a[1], a[2], a[3], a[4], a[5], a[6], a[7], a[8], a[9], a[10], a[11], a[12], a[13], a[14], a[15]);
            }

            Vector3 translation = node.TryGetProperty("translation", out JsonElement t) && t.GetArrayLength() == 3 ? Vec3(t) : Vector3.Zero;
            Vector3 scale = node.TryGetProperty("scale", out JsonElement s) && s.GetArrayLength() == 3 ? Vec3(s) : Vector3.One;
            Quaternion rotation = Quaternion.Identity;
            if (node.TryGetProperty("rotation", out JsonElement r) && r.GetArrayLength() == 4)
            {
                float[] q = Floats(r);
                Quaternion raw = new(q[0], q[1], q[2], q[3]);
                if (raw.LengthSquared() > 1e-12f)
                    rotation = Quaternion.Normalize(raw);
            }

            return Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(translation);
        }

        // ---- meshes ----

        private void AddMesh(int meshIndex, Matrix4x4 world, int skin = -1)
        {
            if (!TryArray(_root, "meshes", out JsonElement meshes) || meshIndex < 0 || meshIndex >= meshes.GetArrayLength())
                return;
            if (!TryArray(meshes[meshIndex], "primitives", out JsonElement primitives))
                return;

            Matrix4x4 normalMatrix = Matrix4x4.Invert(world, out Matrix4x4 inverse) ? Matrix4x4.Transpose(inverse) : world;

            foreach (JsonElement primitive in primitives.EnumerateArray())
            {
                int mode = primitive.TryGetProperty("mode", out JsonElement m) && m.ValueKind == JsonValueKind.Number ? m.GetInt32() : 4;
                if (mode is not (4 or 5 or 6))
                    continue;   // points and lines have nothing to fill

                if (primitive.TryGetProperty("extensions", out JsonElement extensions) && extensions.ValueKind == JsonValueKind.Object
                    && extensions.TryGetProperty("KHR_draco_mesh_compression", out _))
                    throw new InvalidDataException("This model uses Draco mesh compression, which is not supported yet. Export it again without compression.");

                if (!primitive.TryGetProperty("attributes", out JsonElement attributes) || !attributes.TryGetProperty("POSITION", out JsonElement positionIndex))
                    continue;

                Vector3[] positions = ReadVec3(positionIndex.GetInt32());
                if (positions.Length == 0)
                    continue;

                Vector3[]? normals = attributes.TryGetProperty("NORMAL", out JsonElement ni) ? ReadVec3(ni.GetInt32()) : null;
                if (normals != null && normals.Length != positions.Length)
                    normals = null;

                Vector2[]? uvs = attributes.TryGetProperty("TEXCOORD_0", out JsonElement ui) ? ReadVec2(ui.GetInt32()) : null;
                if (uvs != null && uvs.Length != positions.Length)
                    uvs = null;

                Vector4[]? colors = attributes.TryGetProperty("COLOR_0", out JsonElement ci) ? ReadColors(ci.GetInt32()) : null;
                if (colors != null && colors.Length != positions.Length)
                    colors = null;

                int[] source;
                if (primitive.TryGetProperty("indices", out JsonElement ii) && ii.ValueKind == JsonValueKind.Number)
                {
                    source = ReadIndices(ii.GetInt32());
                }
                else
                {
                    source = new int[positions.Length];
                    for (int i = 0; i < source.Length; i++)
                        source[i] = i;
                }

                int[] triangles = ToTriangles(source, mode, positions.Length);
                if (triangles.Length == 0)
                    continue;

                _triangles += triangles.Length / 3;
                if (_triangles > MaxTriangles)
                    throw new InvalidDataException($"This model has more than {MaxTriangles:N0} triangles, which is more than the editor can show. Try a lighter version of the model (many Sketchfab models offer one), or reduce its triangles in a 3D tool and import it again.");

                // A skinned primitive: its node's own transform does NOT apply (glTF 3.7.3.3); the joints place the vertices. The part keeps the file's vertices and weights, and its
                // positions / normals are the REST pose skinned once here, so a model that is never posed is drawn exactly like any other.
                ModelPartSkin? partSkin = skin >= 0 ? ReadPartSkin(attributes, skin, positions, normals) : null;
                if (partSkin != null)
                {
                    Vector3[] restPositions = new Vector3[positions.Length];
                    Vector3[]? restNormals = normals != null ? new Vector3[normals.Length] : null;
                    ModelSkinner.Skin(partSkin, _restJoints![partSkin.Skin], restPositions, restNormals);
                    AddSplit(restPositions, restNormals, uvs, colors, triangles, GetMaterial(primitive), partSkin);
                    continue;
                }

                Vector3[] movedPositions = new Vector3[positions.Length];
                for (int i = 0; i < positions.Length; i++)
                    movedPositions[i] = Vector3.Transform(positions[i], world);

                Vector3[]? movedNormals = null;
                if (normals != null)
                {
                    movedNormals = new Vector3[normals.Length];
                    for (int i = 0; i < normals.Length; i++)
                    {
                        Vector3 n = Vector3.TransformNormal(normals[i], normalMatrix);
                        movedNormals[i] = n.LengthSquared() > 1e-12f ? Vector3.Normalize(n) : Vector3.UnitZ;
                    }
                }

                AddSplit(movedPositions, movedNormals, uvs, colors, triangles, GetMaterial(primitive));
            }
        }

        // ---- skeleton ----

        /// <summary>
        /// Reads the skins that a mesh node uses into a <see cref="ModelSkeleton"/>: every joint of those skins is a bone, sorted parents first; a bone's bind transform is local to
        /// its parent bone (a root bone's carries the non-bone nodes above it, such as the Armature node of a Blender export). Does nothing for a file without skins.
        /// </summary>
        private void BuildSkeleton(JsonElement nodes)
        {
            if (!TryArray(_root, "skins", out JsonElement skins) || skins.GetArrayLength() == 0)
                return;

            int nodeCount = nodes.GetArrayLength();
            SortedSet<int> usedSkins = [];
            for (int i = 0; i < nodeCount; i++)
            {
                JsonElement node = nodes[i];
                if (node.TryGetProperty("mesh", out JsonElement m) && m.ValueKind == JsonValueKind.Number
                    && node.TryGetProperty("skin", out JsonElement sk) && sk.ValueKind == JsonValueKind.Number
                    && sk.GetInt32() >= 0 && sk.GetInt32() < skins.GetArrayLength())
                    usedSkins.Add(sk.GetInt32());
            }
            if (usedSkins.Count == 0)
                return;

            int[] parent = new int[nodeCount];
            Array.Fill(parent, -1);
            for (int i = 0; i < nodeCount; i++)
            {
                if (!TryArray(nodes[i], "children", out JsonElement children))
                    continue;
                foreach (JsonElement c in children.EnumerateArray())
                {
                    int child = c.GetInt32();
                    if (child >= 0 && child < nodeCount)
                        parent[child] = i;
                }
            }

            Matrix4x4?[] worlds = new Matrix4x4?[nodeCount];
            Matrix4x4 WorldOf(int n)
            {
                if (worlds[n] is { } known)
                    return known;
                Matrix4x4 w = LocalMatrix(nodes[n]);
                int p = parent[n];
                for (int guard = 0; p >= 0 && guard < MaxNodeDepth; guard++, p = parent[p])
                    w *= LocalMatrix(nodes[p]);   // row vectors: the parent's matrix comes after the child's
                worlds[n] = w;
                return w;
            }

            HashSet<int> boneNodes = [];
            foreach (int skinIndex in usedSkins)
            {
                if (!TryArray(skins[skinIndex], "joints", out JsonElement joints))
                    continue;
                foreach (JsonElement j in joints.EnumerateArray())
                {
                    int node = j.GetInt32();
                    if (node >= 0 && node < nodeCount)
                        boneNodes.Add(node);
                }
            }

            // Pre-order walk of the scene: a parent bone is always met before its children, so it gets the lower index
            List<int> order = [];
            HashSet<int> seen = [];
            void Walk(int n, int depth)
            {
                if (n < 0 || n >= nodeCount || depth > MaxNodeDepth || !seen.Add(n))
                    return;
                if (boneNodes.Contains(n))
                    order.Add(n);
                if (TryArray(nodes[n], "children", out JsonElement children))
                {
                    foreach (JsonElement c in children.EnumerateArray())
                        Walk(c.GetInt32(), depth + 1);
                }
            }
            foreach (int root in SceneRoots(nodes))
                Walk(root, 0);

            if (order.Count == 0)
                return;

            Dictionary<int, int> boneOfNode = [];
            for (int i = 0; i < order.Count; i++)
                boneOfNode[order[i]] = i;

            string[] names = new string[order.Count];
            int[] parents = new int[order.Count];
            Vector3[] translations = new Vector3[order.Count];
            Quaternion[] rotations = new Quaternion[order.Count];
            Vector3[] scales = new Vector3[order.Count];
            HashSet<string> usedNames = new(StringComparer.Ordinal);

            for (int i = 0; i < order.Count; i++)
            {
                int node = order[i];
                string name = nodes[node].TryGetProperty("name", out JsonElement nm) && nm.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nm.GetString())
                    ? nm.GetString()!.Trim()
                    : "Bone " + i;
                string unique = name;
                for (int n = 2; !usedNames.Add(unique); n++)
                    unique = name + " " + n;
                names[i] = unique;

                int parentNode = parent[node];
                int guard = 0;
                while (parentNode >= 0 && !boneOfNode.ContainsKey(parentNode) && guard++ < MaxNodeDepth)
                    parentNode = parent[parentNode];
                parents[i] = parentNode >= 0 && boneOfNode.TryGetValue(parentNode, out int pb) ? pb : -1;

                // The node's own numbers when its parent in the file is the parent bone (the usual case: exact), otherwise the transform relative to the parent bone, decomposed
                bool direct = parent[node] == (parents[i] >= 0 ? order[parents[i]] : -1);
                if (direct && TryTrs(nodes[node], out Vector3 t, out Quaternion r, out Vector3 sc))
                {
                    translations[i] = t;
                    rotations[i] = r;
                    scales[i] = sc;
                    continue;
                }

                Matrix4x4 relative = WorldOf(node);
                if (parents[i] >= 0 && Matrix4x4.Invert(WorldOf(order[parents[i]]), out Matrix4x4 parentInverse))
                    relative *= parentInverse;
                if (Matrix4x4.Decompose(relative, out Vector3 ds, out Quaternion dr, out Vector3 dt))
                {
                    translations[i] = dt;
                    rotations[i] = dr;
                    scales[i] = ds;
                }
                else
                {
                    translations[i] = relative.Translation;
                    rotations[i] = Quaternion.Identity;
                    scales[i] = Vector3.One;
                }
            }

            List<ModelSkinBinding> bindings = [];
            foreach (int skinIndex in usedSkins)
            {
                JsonElement skin = skins[skinIndex];
                if (!TryArray(skin, "joints", out JsonElement joints))
                    continue;

                int count = joints.GetArrayLength();
                int[] jointBones = new int[count];
                for (int j = 0; j < count; j++)
                    jointBones[j] = boneOfNode.TryGetValue(joints[j].GetInt32(), out int b) ? b : -1;

                Matrix4x4[] inverseBind = new Matrix4x4[count];
                float[]? ibm = skin.TryGetProperty("inverseBindMatrices", out JsonElement ia) && ia.ValueKind == JsonValueKind.Number
                    ? ReadFloats(GetAccessor(ia.GetInt32()), 16)
                    : null;
                for (int j = 0; j < count; j++)
                {
                    if (ibm == null || ibm.Length < (j + 1) * 16)
                    {
                        inverseBind[j] = Matrix4x4.Identity;
                        continue;
                    }
                    int o = j * 16;   // column-major in the file, row vectors here: the same 16 numbers (see LocalMatrix)
                    inverseBind[j] = new Matrix4x4(ibm[o], ibm[o + 1], ibm[o + 2], ibm[o + 3], ibm[o + 4], ibm[o + 5], ibm[o + 6], ibm[o + 7],
                                                   ibm[o + 8], ibm[o + 9], ibm[o + 10], ibm[o + 11], ibm[o + 12], ibm[o + 13], ibm[o + 14], ibm[o + 15]);
                }

                _skinBindingOf[skinIndex] = bindings.Count;
                bindings.Add(new ModelSkinBinding { JointBones = jointBones, InverseBind = inverseBind });
            }

            _skeleton = new ModelSkeleton
            {
                Names = names,
                Parents = parents,
                BindTranslation = translations,
                BindRotation = rotations,
                BindScale = scales,
                Skins = [.. bindings],
            };

            Matrix4x4[] globals = new Matrix4x4[_skeleton.Count];
            _skeleton.ComputeGlobals(null, globals);
            _restJoints = new Matrix4x4[bindings.Count][];
            for (int s = 0; s < bindings.Count; s++)
            {
                _restJoints[s] = new Matrix4x4[bindings[s].JointBones.Length];
                _skeleton.ComputeJointMatrices(s, globals, _restJoints[s]);
            }
        }

        /// <summary>The node's translation / rotation / scale as the file gives them. False when the node uses a matrix instead.</summary>
        private static bool TryTrs(JsonElement node, out Vector3 translation, out Quaternion rotation, out Vector3 scale)
        {
            translation = Vector3.Zero;
            rotation = Quaternion.Identity;
            scale = Vector3.One;
            if (node.TryGetProperty("matrix", out JsonElement m) && m.ValueKind == JsonValueKind.Array)
                return false;

            if (node.TryGetProperty("translation", out JsonElement t) && t.GetArrayLength() == 3)
                translation = Vec3(t);
            if (node.TryGetProperty("scale", out JsonElement s) && s.GetArrayLength() == 3)
                scale = Vec3(s);
            if (node.TryGetProperty("rotation", out JsonElement r) && r.GetArrayLength() == 4)
            {
                float[] q = Floats(r);
                Quaternion raw = new(q[0], q[1], q[2], q[3]);
                if (raw.LengthSquared() > 1e-12f)
                    rotation = Quaternion.Normalize(raw);
            }
            return true;
        }

        /// <summary>
        /// The joints and weights of a skinned primitive (JOINTS_0 / WEIGHTS_0, the first four influences of every vertex), or null when the primitive has none or its skin is unusable
        /// (it is then drawn as a plain static mesh).
        /// </summary>
        private ModelPartSkin? ReadPartSkin(JsonElement attributes, int skin, Vector3[] positions, Vector3[]? normals)
        {
            if (_skeleton == null || !_skinBindingOf.TryGetValue(skin, out int binding))
                return null;
            if (!attributes.TryGetProperty("JOINTS_0", out JsonElement ji) || !attributes.TryGetProperty("WEIGHTS_0", out JsonElement wi))
                return null;

            float[] rawJoints = ReadFloats(GetAccessor(ji.GetInt32()), 4);
            float[] weights = ReadFloats(GetAccessor(wi.GetInt32()), 4);
            if (rawJoints.Length != positions.Length * 4 || weights.Length != positions.Length * 4)
                return null;

            int jointCount = _skeleton.Skins[binding].JointBones.Length;
            ushort[] joints = new ushort[rawJoints.Length];
            for (int i = 0; i < joints.Length; i++)
            {
                float j = rawJoints[i];
                joints[i] = j >= 0f && j < jointCount ? (ushort)j : (ushort)0;
                if (!(weights[i] > 0f) || !float.IsFinite(weights[i]))
                    weights[i] = 0f;
            }

            // a vertex without any weight stays on joint 0
            for (int v = 0; v < positions.Length; v++)
            {
                int o = v * 4;
                if (weights[o] + weights[o + 1] + weights[o + 2] + weights[o + 3] <= 1e-6f)
                {
                    joints[o] = 0;
                    weights[o] = 1f;
                }
            }

            return new ModelPartSkin { Skin = binding, Positions = positions, Normals = normals, Joints = joints, Weights = weights };
        }

        /// <summary>Strips and fans become plain triangle lists; triangles that point at missing vertices or have a repeated one (strip restarts) are dropped.</summary>
        private static int[] ToTriangles(int[] source, int mode, int vertexCount)
        {
            int triangleCount = mode == 4 ? source.Length / 3 : Math.Max(0, source.Length - 2);
            int[] result = new int[triangleCount * 3];
            int written = 0;

            for (int t = 0; t < triangleCount; t++)
            {
                int a, b, c;
                if (mode == 4)
                {
                    a = source[t * 3];
                    b = source[t * 3 + 1];
                    c = source[t * 3 + 2];
                }
                else if (mode == 5)
                {
                    bool odd = (t & 1) == 1;   // every second strip triangle is wound the other way
                    a = odd ? source[t + 1] : source[t];
                    b = odd ? source[t] : source[t + 1];
                    c = source[t + 2];
                }
                else
                {
                    a = source[0];
                    b = source[t + 1];
                    c = source[t + 2];
                }

                if ((uint)a >= (uint)vertexCount || (uint)b >= (uint)vertexCount || (uint)c >= (uint)vertexCount)
                    continue;
                if (a == b || b == c || a == c)
                    continue;

                result[written++] = a;
                result[written++] = b;
                result[written++] = c;
            }

            return written == result.Length ? result : result[..written];
        }

        // ---- accessors ----

        private sealed class Accessor
        {
            public int ComponentType;
            public int Components;
            public int Count;
            public bool Normalized;
            public byte[]? Buffer;     // null: the accessor has no data (all zeros)
            public long Offset;
            public int Stride;
        }

        private Accessor GetAccessor(int index)
        {
            if (!TryArray(_root, "accessors", out JsonElement accessors) || index < 0 || index >= accessors.GetArrayLength())
                throw new InvalidDataException($"The model refers to accessor {index}, which does not exist.");

            JsonElement a = accessors[index];
            int componentType = a.GetProperty("componentType").GetInt32();
            int components = ComponentCount(a.GetProperty("type").GetString());
            int count = a.GetProperty("count").GetInt32();
            int elementSize = ComponentSize(componentType) * components;
            bool normalized = a.TryGetProperty("normalized", out JsonElement n) && n.ValueKind == JsonValueKind.True;

            var accessor = new Accessor { ComponentType = componentType, Components = components, Count = Math.Max(0, count), Normalized = normalized };
            if (!a.TryGetProperty("bufferView", out JsonElement viewIndex) || viewIndex.ValueKind != JsonValueKind.Number)
                return accessor;   // sparse-only accessor: zeros

            if (!TryArray(_root, "bufferViews", out JsonElement views) || viewIndex.GetInt32() < 0 || viewIndex.GetInt32() >= views.GetArrayLength())
                throw new InvalidDataException("The model refers to a buffer view that does not exist.");

            JsonElement view = views[viewIndex.GetInt32()];
            byte[] buffer = GetBuffer(view.GetProperty("buffer").GetInt32());
            long viewOffset = view.TryGetProperty("byteOffset", out JsonElement vo) ? vo.GetInt64() : 0;
            long accessorOffset = a.TryGetProperty("byteOffset", out JsonElement ao) ? ao.GetInt64() : 0;
            int stride = view.TryGetProperty("byteStride", out JsonElement bs) && bs.GetInt32() > 0 ? bs.GetInt32() : elementSize;

            long start = viewOffset + accessorOffset;
            if (accessor.Count > 0)
            {
                long end = start + (long)(accessor.Count - 1) * stride + elementSize;
                if (start < 0 || end > buffer.Length)
                    throw new InvalidDataException("The model reads past the end of its data (a .bin file is probably missing or cut off).");
            }

            accessor.Buffer = buffer;
            accessor.Offset = start;
            accessor.Stride = stride;
            return accessor;
        }

        private static float ReadComponent(byte[] data, long offset, int componentType, bool normalized)
        {
            int o = (int)offset;
            switch (componentType)
            {
                case 5126:
                    return BitConverter.ToSingle(data, o);
                case 5121:
                    return normalized ? data[o] / 255f : data[o];
                case 5120:
                {
                    sbyte v = (sbyte)data[o];
                    return normalized ? MathF.Max(v / 127f, -1f) : v;
                }
                case 5123:
                {
                    ushort v = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(o));
                    return normalized ? v / 65535f : v;
                }
                case 5122:
                {
                    short v = BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(o));
                    return normalized ? MathF.Max(v / 32767f, -1f) : v;
                }
                case 5125:
                    return BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o));
                default:
                    throw new InvalidDataException($"Unknown glTF component type {componentType}.");
            }
        }

        private float[] ReadFloats(Accessor accessor, int wanted)
        {
            if (accessor.Components < wanted)
                throw new InvalidDataException("A vertex attribute of the model has the wrong shape.");

            float[] result = new float[accessor.Count * wanted];
            if (accessor.Buffer == null)
                return result;

            int componentSize = ComponentSize(accessor.ComponentType);
            for (int i = 0; i < accessor.Count; i++)
            {
                long at = accessor.Offset + (long)i * accessor.Stride;
                for (int c = 0; c < wanted; c++)
                    result[i * wanted + c] = ReadComponent(accessor.Buffer, at + c * componentSize, accessor.ComponentType, accessor.Normalized);
            }
            return result;
        }

        private Vector3[] ReadVec3(int accessorIndex)
        {
            float[] f = ReadFloats(GetAccessor(accessorIndex), 3);
            Vector3[] result = new Vector3[f.Length / 3];
            for (int i = 0; i < result.Length; i++)
                result[i] = new Vector3(f[i * 3], f[i * 3 + 1], f[i * 3 + 2]);
            return result;
        }

        private Vector2[] ReadVec2(int accessorIndex)
        {
            float[] f = ReadFloats(GetAccessor(accessorIndex), 2);
            Vector2[] result = new Vector2[f.Length / 2];
            for (int i = 0; i < result.Length; i++)
                result[i] = new Vector2(f[i * 2], f[i * 2 + 1]);
            return result;
        }

        private Vector4[] ReadColors(int accessorIndex)
        {
            Accessor accessor = GetAccessor(accessorIndex);
            if (accessor.Components < 3)
                throw new InvalidDataException("A vertex colour attribute of the model has the wrong shape.");

            bool hasAlpha = accessor.Components >= 4;
            float[] f = ReadFloats(accessor, hasAlpha ? 4 : 3);
            int step = hasAlpha ? 4 : 3;
            Vector4[] result = new Vector4[f.Length / step];
            for (int i = 0; i < result.Length; i++)
                result[i] = new Vector4(f[i * step], f[i * step + 1], f[i * step + 2], hasAlpha ? f[i * step + 3] : 1f);
            return result;
        }

        private int[] ReadIndices(int accessorIndex)
        {
            Accessor accessor = GetAccessor(accessorIndex);
            if (accessor.Components != 1 || accessor.ComponentType is not (5121 or 5123 or 5125))
                throw new InvalidDataException("The model's index data has an unsupported format.");

            int[] result = new int[accessor.Count];
            if (accessor.Buffer == null)
                return result;

            for (int i = 0; i < result.Length; i++)
            {
                int at = (int)(accessor.Offset + (long)i * accessor.Stride);
                uint value = accessor.ComponentType switch
                {
                    5121 => accessor.Buffer[at],
                    5123 => BinaryPrimitives.ReadUInt16LittleEndian(accessor.Buffer.AsSpan(at)),
                    _ => BinaryPrimitives.ReadUInt32LittleEndian(accessor.Buffer.AsSpan(at)),
                };
                result[i] = value > int.MaxValue ? int.MaxValue : (int)value;   // out of range ends up dropped by ToTriangles
            }
            return result;
        }

        private static int ComponentCount(string? type) => type switch
        {
            "SCALAR" => 1,
            "VEC2" => 2,
            "VEC3" => 3,
            "VEC4" => 4,
            "MAT2" => 4,
            "MAT3" => 9,
            "MAT4" => 16,
            _ => throw new InvalidDataException($"Unknown glTF accessor type '{type}'."),
        };

        private static int ComponentSize(int componentType) => componentType switch
        {
            5120 or 5121 => 1,
            5122 or 5123 => 2,
            5125 or 5126 => 4,
            _ => throw new InvalidDataException($"Unknown glTF component type {componentType}."),
        };

        // ---- buffers and images ----

        private byte[] GetBuffer(int index)
        {
            if (_buffers.TryGetValue(index, out byte[]? known))
                return known;

            if (!TryArray(_root, "buffers", out JsonElement buffers) || index < 0 || index >= buffers.GetArrayLength())
                throw new InvalidDataException($"The model refers to buffer {index}, which does not exist.");

            JsonElement buffer = buffers[index];
            byte[] data;
            if (buffer.TryGetProperty("uri", out JsonElement uri) && uri.ValueKind == JsonValueKind.String)
            {
                data = LoadUri(uri.GetString()!);
            }
            else if (index == 0 && _glbBinary != null)
            {
                data = _glbBinary;
            }
            else
            {
                throw new InvalidDataException($"Buffer {index} of the model has no data.");
            }

            _buffers[index] = data;
            return data;
        }

        private byte[] LoadUri(string uri)
        {
            if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                int comma = uri.IndexOf(',');
                if (comma < 0)
                    throw new InvalidDataException("The model has a damaged embedded data block.");

                string header = uri[..comma];
                string payload = uri[(comma + 1)..];
                return header.Contains(";base64", StringComparison.OrdinalIgnoreCase)
                    ? Convert.FromBase64String(payload)
                    : Encoding.UTF8.GetBytes(Uri.UnescapeDataString(payload));
            }

            if (uri.Contains("://", StringComparison.Ordinal))
                throw new InvalidDataException("The model refers to a file on the internet, which is not supported. Put the file in the zip next to the model.");

            string relative = Uri.UnescapeDataString(uri).Replace('/', Path.DirectorySeparatorChar);
            string full = Path.GetFullPath(Path.Combine(_baseDirectory, relative));
            if (!File.Exists(full))
                throw new InvalidDataException($"The model needs the file '{uri}', which is not there.");
            return File.ReadAllBytes(full);
        }

        // ---- see-through detection ----

        /// <summary>
        /// Adds a primitive as one part, or - when its material is (partly) see-through - as several: solid, cut-out (leaves, fences) and see-through (water, glass),
        /// decided triangle by triangle from the alpha of the texture where the triangle's UVs point (and from the material's own alpha / name).
        /// </summary>
        private void AddSplit(Vector3[] positions, Vector3[]? normals, Vector2[]? uvs, Vector4[]? colors, int[] triangles, ModelMaterial material, ModelPartSkin? skin = null)
        {
            if (!_hints.TryGetValue(material, out AlphaHint hint) || !hint.UsesAlpha)
            {
                _parts.Add(new ModelPart { Positions = positions, Normals = normals, Uvs = uvs, Colors = colors, Indices = triangles, Material = material, Skin = skin });
                return;
            }

            ModelTexture? texture = material.Texture is { } t && uvs != null && TextureHasAlpha(t) ? t : null;
            float baseAlpha = material.BaseColor.W;
            int count = triangles.Length / 3;

            // group key: kind (0 solid, 1 cut out, 2 see-through) * 100 + opacity in 5 % steps
            Dictionary<int, List<int>> groups = [];
            for (int tri = 0; tri < count; tri++)
            {
                int kind = 0;
                float opacity = 1f;
                float min = 1f, max = 1f, avg = 1f;
                if (texture != null)
                {
                    int i0 = triangles[tri * 3], i1 = triangles[tri * 3 + 1], i2 = triangles[tri * 3 + 2];
                    Vector2 centre = (uvs![i0] + uvs[i1] + uvs[i2]) / 3f;
                    min = float.MaxValue;
                    max = float.MinValue;
                    float sum = 0f;
                    for (int k = 0; k < 4; k++)
                    {
                        // the centre and the three corners pulled towards it, so a corner on the border of an atlas cell does not read its neighbour
                        Vector2 uv = k == 3 ? centre : centre + (uvs[triangles[tri * 3 + k]] - centre) * 0.6f;
                        float a = AlphaAt(texture, uv);
                        min = MathF.Min(min, a);
                        max = MathF.Max(max, a);
                        sum += a;
                    }
                    avg = sum / 4f;
                }

                if (texture != null && max < 0.02f)
                {
                    kind = 1;   // nothing there: cut out
                }
                else if (texture != null && max - min > 0.5f)
                {
                    kind = 1;   // solid next to empty texels: a leaf, a fence, a sign
                }
                else
                {
                    opacity = avg * baseAlpha;
                    if (opacity >= 0.95f && hint.ByName && (texture == null || min >= 0.95f))
                        opacity = NamedSeeThroughOpacity;   // called "water" / "glass" but the file gives no alpha anywhere
                    if (opacity < 0.95f)
                    {
                        kind = 2;
                        opacity = Math.Clamp(opacity, 0.15f, 0.95f);
                    }
                    else
                    {
                        opacity = 1f;
                        // Opaque at the few places that were looked at is not "no holes": the other triangle of the same leaf quad may have looked at different texels,
                        // and a solid triangle would show its transparent texels (black) while its neighbour is cut out. A textured material keeps its alpha test everywhere.
                        if (texture != null)
                            kind = 1;
                    }
                }

                int key = kind * 100 + (kind == 2 ? (int)MathF.Round(opacity * 20f) : 0);
                if (!groups.TryGetValue(key, out List<int>? list))
                    groups[key] = list = [];
                list.Add(tri);
            }

            long[] stats = StatsFor(hint.Name);
            foreach (KeyValuePair<int, List<int>> g in groups)
                stats[g.Key / 100] += g.Value.Count;

            if (groups.Count == 1 && groups.ContainsKey(0))
            {
                _parts.Add(new ModelPart { Positions = positions, Normals = normals, Uvs = uvs, Colors = colors, Indices = triangles, Material = material, Skin = skin });
                return;
            }

            foreach (KeyValuePair<int, List<int>> g in groups.OrderBy(e => e.Key))
            {
                int kind = g.Key / 100;
                ModelMaterial derived = new()
                {
                    BaseColor = new Vector4(material.BaseColor.X, material.BaseColor.Y, material.BaseColor.Z, 1f),
                    Texture = material.Texture,
                    AlphaTested = kind == 1,
                    AlphaCutoff = material.AlphaTested ? material.AlphaCutoff : 0.5f,
                    SeeThrough = kind == 2,
                    Opacity = kind == 2 ? (g.Key % 100) / 20f : 1f,
                    Name = material.Name,
                    Unlit = material.Unlit,
                };
                AddSubset(positions, normals, uvs, colors, triangles, g.Value, derived, skin);
            }
        }

        /// <summary>A part made of only the listed triangles, with just the vertices they use (so splitting a big primitive does not copy its whole vertex data into every piece).</summary>
        private void AddSubset(Vector3[] positions, Vector3[]? normals, Vector2[]? uvs, Vector4[]? colors, int[] triangles, List<int> chosen, ModelMaterial material, ModelPartSkin? skin = null)
        {
            int[] map = new int[positions.Length];
            Array.Fill(map, -1);
            List<int> used = [];
            int[] indices = new int[chosen.Count * 3];
            for (int n = 0; n < chosen.Count; n++)
            {
                for (int c = 0; c < 3; c++)
                {
                    int v = triangles[chosen[n] * 3 + c];
                    if (map[v] < 0)
                    {
                        map[v] = used.Count;
                        used.Add(v);
                    }
                    indices[n * 3 + c] = map[v];
                }
            }

            Vector3[] p = new Vector3[used.Count];
            Vector3[]? nn = normals != null ? new Vector3[used.Count] : null;
            Vector2[]? uu = uvs != null ? new Vector2[used.Count] : null;
            Vector4[]? cc = colors != null ? new Vector4[used.Count] : null;
            for (int i = 0; i < used.Count; i++)
            {
                int v = used[i];
                p[i] = positions[v];
                if (nn != null) nn[i] = normals![v];
                if (uu != null) uu[i] = uvs![v];
                if (cc != null) cc[i] = colors![v];
            }

            ModelPartSkin? subSkin = null;
            if (skin != null)
            {
                Vector3[] sp = new Vector3[used.Count];
                Vector3[]? sn = skin.Normals != null ? new Vector3[used.Count] : null;
                ushort[] sj = new ushort[used.Count * 4];
                float[] sw = new float[used.Count * 4];
                for (int i = 0; i < used.Count; i++)
                {
                    int v = used[i];
                    sp[i] = skin.Positions[v];
                    if (sn != null) sn[i] = skin.Normals![v];
                    for (int k = 0; k < 4; k++)
                    {
                        sj[(i * 4) + k] = skin.Joints[(v * 4) + k];
                        sw[(i * 4) + k] = skin.Weights[(v * 4) + k];
                    }
                }
                subSkin = new ModelPartSkin { Skin = skin.Skin, Positions = sp, Normals = sn, Joints = sj, Weights = sw };
            }

            _parts.Add(new ModelPart { Positions = p, Normals = nn, Uvs = uu, Colors = cc, Indices = indices, Material = material, Skin = subSkin });
        }

        private bool TextureHasAlpha(ModelTexture texture)
        {
            if (_textureHasAlpha.TryGetValue(texture, out bool known))
                return known;

            bool any = false;
            byte[] rgba = texture.Rgba;
            int n = Math.Min(rgba.Length, texture.Width * texture.Height * 4);
            for (int i = 3; i < n; i += 4)
            {
                if (rgba[i] < 250)
                {
                    any = true;
                    break;
                }
            }
            _textureHasAlpha[texture] = any;
            return any;
        }

        /// <summary>The alpha (0..1) of the texel a UV points at (nearest texel, the texture's own wrap mode; glTF's V grows downwards like the rows of <see cref="ModelTexture.Rgba"/>).</summary>
        private static float AlphaAt(ModelTexture t, Vector2 uv)
        {
            int x = Texel(uv.X, t.Width, t.WrapS);
            int y = Texel(uv.Y, t.Height, t.WrapT);
            int i = (y * t.Width + x) * 4 + 3;
            return i < t.Rgba.Length ? t.Rgba[i] / 255f : 1f;
        }

        private static int Texel(float coordinate, int size, int wrap)
        {
            if (!float.IsFinite(coordinate))
                return 0;
            float f;
            if (wrap == ModelTexture.WrapClamp)
                f = Math.Clamp(coordinate, 0f, 0.99999f);
            else if (wrap == ModelTexture.WrapMirror)
            {
                f = coordinate - 2f * MathF.Floor(coordinate / 2f);
                if (f > 1f)
                    f = 2f - f;
                f = Math.Min(f, 0.99999f);
            }
            else
                f = coordinate - MathF.Floor(coordinate);
            return Math.Clamp((int)(f * size), 0, size - 1);
        }

        private long[] StatsFor(string name)
        {
            string key = string.IsNullOrEmpty(name) ? "(unnamed)" : name;
            if (!_stats.TryGetValue(key, out long[]? stats))
                _stats[key] = stats = new long[3];
            return stats;
        }

        // ---- materials and textures ----

        private ModelMaterial GetMaterial(JsonElement primitive)
        {
            if (!primitive.TryGetProperty("material", out JsonElement index) || index.ValueKind != JsonValueKind.Number)
                return ModelMaterial.Default;

            int materialIndex = index.GetInt32();
            if (_materials.TryGetValue(materialIndex, out ModelMaterial? known))
                return known;

            ModelMaterial result = ModelMaterial.Default;
            if (TryArray(_root, "materials", out JsonElement materials) && materialIndex >= 0 && materialIndex < materials.GetArrayLength())
            {
                JsonElement material = materials[materialIndex];
                Vector4 color = Vector4.One;
                ModelTexture? texture = null;

                if (material.TryGetProperty("pbrMetallicRoughness", out JsonElement pbr) && pbr.ValueKind == JsonValueKind.Object)
                {
                    if (pbr.TryGetProperty("baseColorFactor", out JsonElement factor) && factor.ValueKind == JsonValueKind.Array && factor.GetArrayLength() == 4)
                        color = Vec4(factor);
                    if (pbr.TryGetProperty("baseColorTexture", out JsonElement info))
                        texture = GetTexture(info);
                }
                else if (material.TryGetProperty("extensions", out JsonElement extensions) && extensions.ValueKind == JsonValueKind.Object
                    && extensions.TryGetProperty("KHR_materials_pbrSpecularGlossiness", out JsonElement glossiness))
                {
                    if (glossiness.TryGetProperty("diffuseFactor", out JsonElement factor) && factor.ValueKind == JsonValueKind.Array && factor.GetArrayLength() == 4)
                        color = Vec4(factor);
                    if (glossiness.TryGetProperty("diffuseTexture", out JsonElement info))
                        texture = GetTexture(info);
                }

                string mode = material.TryGetProperty("alphaMode", out JsonElement am) && am.ValueKind == JsonValueKind.String ? am.GetString() ?? "OPAQUE" : "OPAQUE";
                float cutoff = mode == "MASK" && material.TryGetProperty("alphaCutoff", out JsonElement ac) && ac.ValueKind == JsonValueKind.Number
                    ? ac.GetSingle()
                    : mode == "BLEND" ? 0.1f : 0.5f;   // the CPU fallback has no sorted blending: nearly transparent texels are cut out, the rest is drawn solid

                // A transmissive material (KHR_materials_transmission, how some exporters write glass and water) is see-through too, with an alpha derived from how much light it lets through.
                bool transmissive = false;
                if (mode == "OPAQUE"
                    && material.TryGetProperty("extensions", out JsonElement materialExtensions) && materialExtensions.ValueKind == JsonValueKind.Object
                    && materialExtensions.TryGetProperty("KHR_materials_transmission", out JsonElement transmission) && transmission.ValueKind == JsonValueKind.Object
                    && transmission.TryGetProperty("transmissionFactor", out JsonElement transmissionFactor) && transmissionFactor.ValueKind == JsonValueKind.Number
                    && transmissionFactor.GetSingle() > 0.01f)
                {
                    transmissive = true;
                    color.W *= Math.Clamp(1f - 0.85f * transmissionFactor.GetSingle(), 0.15f, 1f);
                }

                string name = material.TryGetProperty("name", out JsonElement nameElement) && nameElement.ValueKind == JsonValueKind.String ? nameElement.GetString() ?? string.Empty : string.Empty;
                bool byName = name.Length > 0 && SeeThroughName.IsMatch(name);
                bool isExplicit = mode == "BLEND" || transmissive || color.W < 0.99f;
                bool unlit = material.TryGetProperty("extensions", out JsonElement unlitExtensions) && unlitExtensions.ValueKind == JsonValueKind.Object
                    && unlitExtensions.TryGetProperty("KHR_materials_unlit", out _);

                result = new ModelMaterial { BaseColor = color, Texture = texture, AlphaTested = mode is "MASK" or "BLEND", AlphaCutoff = cutoff, Name = name, Unlit = unlit };
                _hints[result] = new AlphaHint(isExplicit, byName, mode != "OPAQUE" || isExplicit || byName, name);
            }

            _materials[materialIndex] = result;
            return result;
        }

        private ModelTexture? GetTexture(JsonElement textureInfo)
        {
            if (!textureInfo.TryGetProperty("index", out JsonElement index) || index.ValueKind != JsonValueKind.Number)
                return null;

            int textureIndex = index.GetInt32();
            if (_textures.TryGetValue(textureIndex, out ModelTexture? known))
                return known;

            ModelTexture? result = null;
            try
            {
                result = DecodeTexture(textureIndex);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException)
            {
                // A texture that cannot be read is not worth failing the whole model for: its material shows the plain colour instead
            }

            _textures[textureIndex] = result;
            return result;
        }

        private ModelTexture? DecodeTexture(int textureIndex)
        {
            if (!TryArray(_root, "textures", out JsonElement textures) || textureIndex < 0 || textureIndex >= textures.GetArrayLength())
                return null;

            JsonElement texture = textures[textureIndex];
            int source = -1;
            if (texture.TryGetProperty("source", out JsonElement s) && s.ValueKind == JsonValueKind.Number)
            {
                source = s.GetInt32();
            }
            else if (texture.TryGetProperty("extensions", out JsonElement extensions) && extensions.ValueKind == JsonValueKind.Object)
            {
                // KHR_texture_basisu / EXT_texture_webp keep the image in an extension
                foreach (JsonProperty extension in extensions.EnumerateObject())
                {
                    if (extension.Value.ValueKind == JsonValueKind.Object && extension.Value.TryGetProperty("source", out JsonElement es) && es.ValueKind == JsonValueKind.Number)
                    {
                        source = es.GetInt32();
                        break;
                    }
                }
            }
            if (source < 0 || !TryArray(_root, "images", out JsonElement images) || source >= images.GetArrayLength())
                return null;

            int wrapS = ModelTexture.WrapRepeat, wrapT = ModelTexture.WrapRepeat;
            if (texture.TryGetProperty("sampler", out JsonElement si) && si.ValueKind == JsonValueKind.Number
                && TryArray(_root, "samplers", out JsonElement samplers) && si.GetInt32() >= 0 && si.GetInt32() < samplers.GetArrayLength())
            {
                JsonElement sampler = samplers[si.GetInt32()];
                if (sampler.TryGetProperty("wrapS", out JsonElement ws) && ws.ValueKind == JsonValueKind.Number)
                    wrapS = ws.GetInt32();
                if (sampler.TryGetProperty("wrapT", out JsonElement wt) && wt.ValueKind == JsonValueKind.Number)
                    wrapT = wt.GetInt32();
            }

            byte[] encoded = ReadImageBytes(images[source]);

            using SkiaSharp.SKBitmap? bitmap = SkiaSharp.SKBitmap.Decode(encoded);
            if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
                return null;

            int width = bitmap.Width, height = bitmap.Height;
            SkiaSharp.SKColor[] pixels = bitmap.Pixels;
            byte[] rgba = new byte[width * height * 4];
            for (int i = 0; i < pixels.Length && i * 4 + 3 < rgba.Length; i++)
            {
                rgba[i * 4] = pixels[i].Red;
                rgba[i * 4 + 1] = pixels[i].Green;
                rgba[i * 4 + 2] = pixels[i].Blue;
                rgba[i * 4 + 3] = pixels[i].Alpha;
            }

            while (width > MaxTextureSide || height > MaxTextureSide)
                rgba = Halve(rgba, width, height, out width, out height);

            return new ModelTexture { Width = width, Height = height, Rgba = rgba, WrapS = wrapS, WrapT = wrapT };
        }

        private byte[] ReadImageBytes(JsonElement image)
        {
            if (image.TryGetProperty("uri", out JsonElement uri) && uri.ValueKind == JsonValueKind.String)
                return LoadUri(uri.GetString()!);

            if (image.TryGetProperty("bufferView", out JsonElement viewIndex) && viewIndex.ValueKind == JsonValueKind.Number
                && TryArray(_root, "bufferViews", out JsonElement views) && viewIndex.GetInt32() >= 0 && viewIndex.GetInt32() < views.GetArrayLength())
            {
                JsonElement view = views[viewIndex.GetInt32()];
                byte[] buffer = GetBuffer(view.GetProperty("buffer").GetInt32());
                long offset = view.TryGetProperty("byteOffset", out JsonElement bo) ? bo.GetInt64() : 0;
                long length = view.GetProperty("byteLength").GetInt64();
                if (offset < 0 || length < 0 || offset + length > buffer.Length)
                    throw new InvalidDataException("An image inside the model is cut off.");
                return buffer[(int)offset..(int)(offset + length)];
            }

            throw new InvalidDataException("An image of the model has no data.");
        }

        private static byte[] Halve(byte[] source, int width, int height, out int newWidth, out int newHeight)
        {
            newWidth = Math.Max(1, width / 2);
            newHeight = Math.Max(1, height / 2);
            byte[] result = new byte[newWidth * newHeight * 4];
            for (int y = 0; y < newHeight; y++)
            {
                for (int x = 0; x < newWidth; x++)
                {
                    for (int c = 0; c < 4; c++)
                    {
                        int sum = 0;
                        for (int dy = 0; dy < 2; dy++)
                        {
                            int sy = Math.Min(height - 1, y * 2 + dy);
                            for (int dx = 0; dx < 2; dx++)
                            {
                                int sx = Math.Min(width - 1, x * 2 + dx);
                                sum += source[(sy * width + sx) * 4 + c];
                            }
                        }
                        result[(y * newWidth + x) * 4 + c] = (byte)(sum / 4);
                    }
                }
            }
            return result;
        }

        // ---- small JSON helpers ----

        private static bool TryArray(JsonElement parent, string name, out JsonElement array)
        {
            if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out array) && array.ValueKind == JsonValueKind.Array)
                return true;
            array = default;
            return false;
        }

        private static float[] Floats(JsonElement array)
        {
            float[] result = new float[array.GetArrayLength()];
            int i = 0;
            foreach (JsonElement e in array.EnumerateArray())
                result[i++] = e.GetSingle();
            return result;
        }

        private static Vector3 Vec3(JsonElement array)
        {
            float[] f = Floats(array);
            return new Vector3(f[0], f[1], f[2]);
        }

        private static Vector4 Vec4(JsonElement array)
        {
            float[] f = Floats(array);
            return new Vector4(f[0], f[1], f[2], f[3]);
        }
    }
}
