using System;
using System.Collections.Generic;
using System.IO;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MelonLoader.Utils;
using UnityEngine;

namespace NPCOutfits
{
    /// <summary>
    /// The game's body meshes are not CPU-readable, so their vertex data can't be read at runtime.
    /// BodyExtractor reads them from the game files into UserData\NPCOutfits_body.bin; this class rebuilds an
    /// identical, readable Mesh from that file, matched by mesh name + vertex count.
    /// </summary>
    public static class BodyMeshCache
    {
        static string FilePath => Path.Combine(MelonEnvironment.UserDataDirectory, "NPCOutfits_body.bin");

        class Entry
        {
            public string Name; public int N;
            public Vector3[] Pos, Nrm; public Vector4[] Tan; public Color[] Col;
            public List<(int ch, int dim, float[] data)> Uvs = new();
            public BoneWeight[] Weights;
            public float[][] Bind; // 16 floats each, serialized order e00 e01 ... e33
            public List<(int topology, int baseVertex, int[] indices)> Subs = new();
            public List<(string name, List<(float w, Vector3[] dv, Vector3[] dn, Vector3[] dt)> frames)> Shapes = new();
        }

        static Dictionary<string, List<Entry>> _entries;    // key: name|vertexCount; several variants can share a key
        static readonly Dictionary<IntPtr, Mesh> _built = new(); // original mesh -> readable copy
        static bool _loadFailed;

        public static Mesh GetReadable(Mesh original)
        {
            if (original == null) return null;
            if (original.isReadable) return original;
            if (_built.TryGetValue(original.Pointer, out var m))
            {
                if ((object)m == null) return null; // building failed before; don't retry every frame
                if (m != null) return m;            // still alive (Unity's == treats destroyed objects as null)
                // otherwise Unity destroyed it: rebuild below
            }
            m = Build(original);
            _built[original.Pointer] = m;
            return m;
        }

        static Mesh Build(Mesh original)
        {
            if (!Load()) return null;
            if (!_entries.TryGetValue($"{original.name}|{original.vertexCount}", out var list))
            {
                if (original.name.StartsWith("Body_")) Mod.Log.Warning($"No extracted data for mesh '{original.name}' ({original.vertexCount} verts). Re-run BodyExtractor if the game updated.");
                return null;
            }

            // Pick the variant whose bindposes match the game's mesh. A mismatch means a different bind space or bone
            // set, and skinning it would explode the mesh (a garment metres wide), so then leave the mesh alone.
            Entry e = null; Matrix4x4[] binds = null; float best = float.MaxValue;
            foreach (var cand in list)
            {
                var (mats, diff) = PickBindposes(cand, original);
                if (diff < best) { best = diff; e = cand; binds = mats; }
            }
            float limit = 0.001f * 16 * Mathf.Max(1, e.Bind.Length);
            if (float.IsNaN(best) || best > limit)
            {
                Mod.Log.Warning($"Extracted data for '{original.name}' doesn't match the game's bones ({list.Count} variant(s), best diff {best:F3}); not reshaping it");
                return null;
            }

            var m = new Mesh { name = original.name + "_readable", hideFlags = HideFlags.DontUnloadUnusedAsset };
            if (e.N > 65535) m.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            m.vertices = new Il2CppStructArray<Vector3>(e.Pos);
            if (e.Nrm != null) m.normals = new Il2CppStructArray<Vector3>(e.Nrm);
            if (e.Tan != null) m.tangents = new Il2CppStructArray<Vector4>(e.Tan);
            if (e.Col != null) m.colors = new Il2CppStructArray<Color>(e.Col);
            foreach (var (ch, dim, data) in e.Uvs)
            {
                if (dim != 2) { Mod.Log.Warning($"UV{ch} has {dim} components; skipped"); continue; }
                var uv = new Vector2[e.N];
                for (int i = 0; i < e.N; i++) uv[i] = new Vector2(data[i * 2], data[i * 2 + 1]);
                var arr = new Il2CppStructArray<Vector2>(uv);
                switch (ch)
                {
                    case 0: m.uv = arr; break; case 1: m.uv2 = arr; break; case 2: m.uv3 = arr; break; case 3: m.uv4 = arr; break;
                    case 4: m.uv5 = arr; break; case 5: m.uv6 = arr; break; case 6: m.uv7 = arr; break; case 7: m.uv8 = arr; break;
                }
            }
            if (e.Weights != null) m.boneWeights = new Il2CppStructArray<BoneWeight>(e.Weights);
            m.bindposes = new Il2CppStructArray<Matrix4x4>(binds);

            m.subMeshCount = e.Subs.Count;
            for (int s = 0; s < e.Subs.Count; s++)
            {
                var (topo, baseVertex, idx) = e.Subs[s];
                m.SetIndices(new Il2CppStructArray<int>(idx), (MeshTopology)topo, s, true, baseVertex);
            }

            foreach (var (name, frames) in e.Shapes)
                foreach (var (w, dv, dn, dt) in frames)
                    m.AddBlendShapeFrame(name, w, new Il2CppStructArray<Vector3>(dv), new Il2CppStructArray<Vector3>(dn), new Il2CppStructArray<Vector3>(dt));

            m.RecalculateBounds();

            // Sanity check: our bounds should match the game's mesh bounds (available even when not readable).
            var a = m.bounds; var b = original.bounds;
            float err = (a.center - b.center).magnitude + (a.size - b.size).magnitude;
            if (err > 0.01f * Mathf.Max(1e-4f, b.size.magnitude))
                Mod.Log.Warning($"Rebuilt '{original.name}' bounds differ from the game's: ours {a}, game {b}");
            else
                Mod.Log.Msg($"Rebuilt readable '{original.name}' ({e.N} verts, {e.Shapes.Count} shapes)");
            return m;
        }

        /// <summary>
        /// The serialized matrix element order could be row- or column-major; pick whichever matches the
        /// game's own bindposes (readable even on non-readable meshes in most cases), else assume row-major.
        /// </summary>
        static (Matrix4x4[] mats, float diff) PickBindposes(Entry e, Mesh original)
        {
            Matrix4x4[] rowMajor = new Matrix4x4[e.Bind.Length], colMajor = new Matrix4x4[e.Bind.Length];
            for (int i = 0; i < e.Bind.Length; i++)
            {
                var f = e.Bind[i];
                for (int row = 0; row < 4; row++)
                    for (int col = 0; col < 4; col++)
                    {
                        Set(ref rowMajor[i], row, col, f[row * 4 + col]);
                        Set(ref colMajor[i], col, row, f[row * 4 + col]);
                    }
            }
            try
            {
                var game = original.bindposes;
                if (game != null && game.Length == e.Bind.Length && game.Length > 0)
                {
                    float dr = 0, dc = 0;
                    for (int i = 0; i < game.Length; i++)
                        for (int row = 0; row < 4; row++)
                            for (int col = 0; col < 4; col++)
                            {
                                float g = Get(game[i], row, col);
                                dr += Mathf.Abs(g - Get(rowMajor[i], row, col));
                                dc += Mathf.Abs(g - Get(colMajor[i], row, col));
                            }
                    return dc < dr ? (colMajor, dc) : (rowMajor, dr);
                }
                if (game != null && game.Length > 0) return (rowMajor, float.MaxValue); // different bone count
            }
            catch (Exception ex) { Mod.Log.Warning($"Could not compare bindposes ({ex.Message}); assuming row-major"); }
            return (rowMajor, 0f); // game bindposes unavailable: trust the data
        }

        // Direct field access (avoids calling Unity's indexer through IL2CPP on a struct copy).
        static void Set(ref Matrix4x4 m, int row, int col, float v)
        {
            switch (row * 4 + col)
            {
                case 0: m.m00 = v; break; case 1: m.m01 = v; break; case 2: m.m02 = v; break; case 3: m.m03 = v; break;
                case 4: m.m10 = v; break; case 5: m.m11 = v; break; case 6: m.m12 = v; break; case 7: m.m13 = v; break;
                case 8: m.m20 = v; break; case 9: m.m21 = v; break; case 10: m.m22 = v; break; case 11: m.m23 = v; break;
                case 12: m.m30 = v; break; case 13: m.m31 = v; break; case 14: m.m32 = v; break; case 15: m.m33 = v; break;
            }
        }

        static float Get(Matrix4x4 m, int row, int col) => (row * 4 + col) switch
        {
            0 => m.m00, 1 => m.m01, 2 => m.m02, 3 => m.m03,
            4 => m.m10, 5 => m.m11, 6 => m.m12, 7 => m.m13,
            8 => m.m20, 9 => m.m21, 10 => m.m22, 11 => m.m23,
            12 => m.m30, 13 => m.m31, 14 => m.m32, _ => m.m33,
        };

        static bool Load()
        {
            if (_entries != null) return true;
            if (_loadFailed) return false;
            try
            {
                if (!File.Exists(FilePath))
                {
                    Mod.Log.Error($"{FilePath} not found. Run BodyExtractor to create it (needed for Breasts/Hips/Glutes).");
                    _loadFailed = true;
                    return false;
                }
                _entries = new Dictionary<string, List<Entry>>();
                using var r = new BinaryReader(File.OpenRead(FilePath));
                if (new string(r.ReadChars(4)) != "NPCB") throw new Exception("not an NPCOutfits body file");
                int version = r.ReadInt32();
                if (version != 1) throw new Exception($"unsupported version {version}");
                int count = r.ReadInt32();
                for (int c = 0; c < count; c++)
                {
                    var e = ReadEntry(r);
                    string key = $"{e.Name}|{e.N}";
                    if (!_entries.TryGetValue(key, out var l)) _entries[key] = l = new List<Entry>();
                    l.Add(e);
                }
                Mod.Log.Msg($"Loaded {count} extracted body meshes");
                return true;
            }
            catch (Exception ex)
            {
                Mod.Log.Error($"Could not load {FilePath}: {ex.Message}");
                _entries = null;
                _loadFailed = true;
                return false;
            }
        }

        static Vector3[] V3(BinaryReader r, int n)
        {
            var a = new Vector3[n];
            for (int i = 0; i < n; i++) a[i] = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            return a;
        }

        static Entry ReadEntry(BinaryReader r)
        {
            var e = new Entry { Name = r.ReadString() };
            int n = e.N = r.ReadInt32();
            e.Pos = V3(r, n);
            if (r.ReadBoolean()) e.Nrm = V3(r, n);
            if (r.ReadBoolean()) { e.Tan = new Vector4[n]; for (int i = 0; i < n; i++) e.Tan[i] = new Vector4(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()); }
            if (r.ReadBoolean()) { e.Col = new Color[n]; for (int i = 0; i < n; i++) e.Col[i] = new Color(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()); }

            int uvCount = r.ReadInt32();
            for (int u = 0; u < uvCount; u++)
            {
                int ch = r.ReadInt32(), dim = r.ReadInt32();
                var d = new float[n * dim];
                for (int i = 0; i < d.Length; i++) d[i] = r.ReadSingle();
                e.Uvs.Add((ch, dim, d));
            }

            if (r.ReadBoolean())
            {
                e.Weights = new BoneWeight[n];
                for (int i = 0; i < n; i++)
                {
                    int i0 = r.ReadInt32(), i1 = r.ReadInt32(), i2 = r.ReadInt32(), i3 = r.ReadInt32();
                    float w0 = r.ReadSingle(), w1 = r.ReadSingle(), w2 = r.ReadSingle(), w3 = r.ReadSingle();
                    float sum = w0 + w1 + w2 + w3;
                    if (sum > 0) { w0 /= sum; w1 /= sum; w2 /= sum; w3 /= sum; } else w0 = 1;
                    e.Weights[i] = new BoneWeight
                    {
                        boneIndex0 = i0, boneIndex1 = i1, boneIndex2 = i2, boneIndex3 = i3,
                        weight0 = w0, weight1 = w1, weight2 = w2, weight3 = w3,
                    };
                }
            }

            int binds = r.ReadInt32();
            e.Bind = new float[binds][];
            for (int b = 0; b < binds; b++) { e.Bind[b] = new float[16]; for (int k = 0; k < 16; k++) e.Bind[b][k] = r.ReadSingle(); }

            int subs = r.ReadInt32();
            for (int s = 0; s < subs; s++)
            {
                int topo = r.ReadInt32(), baseVertex = r.ReadInt32(), cnt = r.ReadInt32();
                var idx = new int[cnt];
                for (int i = 0; i < cnt; i++) idx[i] = r.ReadInt32();
                e.Subs.Add((topo, baseVertex, idx));
            }

            int shapes = r.ReadInt32();
            for (int s = 0; s < shapes; s++)
            {
                var name = r.ReadString();
                int frames = r.ReadInt32();
                var list = new List<(float, Vector3[], Vector3[], Vector3[])>();
                for (int f = 0; f < frames; f++)
                {
                    float w = r.ReadSingle();
                    list.Add((w, V3(r, n), V3(r, n), V3(r, n)));
                }
                e.Shapes.Add((name, list));
            }
            return e;
        }
    }
}
