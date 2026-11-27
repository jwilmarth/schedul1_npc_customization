using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace NPCOutfits
{
    /// <summary>
    /// Adds detail to part of a (readable) skinned mesh: triangles in a region are split at their edge midpoints,
    /// `levels` times. Neighbouring triangles get matching splits so there are no cracks (edges are matched by
    /// position, so UV seams are handled too). All attributes are interpolated: normals, tangents, UVs, bone weights
    /// and existing blend shapes, so the mesh looks identical until it's deformed.
    /// </summary>
    public static class MeshSubdivider
    {
        class Data
        {
            public List<Vector3> Pos = new(), Nrm = new();
            public List<Vector4> Tan = new();
            public List<Vector2> Uv = new();
            public List<BoneWeight> Bw = new();
            public List<int[]> Subs = new();
            public List<(string name, List<(float w, List<Vector3> dv, List<Vector3> dn, List<Vector3> dt)> frames)> Shapes = new();
            public bool HasNrm, HasTan, HasUv, HasBw;
        }

        /// <returns>A new mesh, or null if nothing was in the region.</returns>
        public static Mesh Subdivide(Mesh src, Func<Vector3, bool> inRegion, int levels)
        {
            var d = Read(src);
            int before = d.Pos.Count;
            bool any = false;
            for (int l = 0; l < levels; l++) any |= SplitOnce(d, inRegion);
            if (!any) return null;
            var m = Build(d, src);
            Mod.Log.Msg($"Subdivided '{src.name}': {before} -> {d.Pos.Count} verts");
            return m;
        }

        static Data Read(Mesh m)
        {
            var d = new Data();
            int n = m.vertexCount;
            var v = m.vertices; for (int i = 0; i < n; i++) d.Pos.Add(v[i]);
            var nr = m.normals; d.HasNrm = nr != null && nr.Length == n; if (d.HasNrm) for (int i = 0; i < n; i++) d.Nrm.Add(nr[i]);
            var t = m.tangents; d.HasTan = t != null && t.Length == n; if (d.HasTan) for (int i = 0; i < n; i++) d.Tan.Add(t[i]);
            var uv = m.uv; d.HasUv = uv != null && uv.Length == n; if (d.HasUv) for (int i = 0; i < n; i++) d.Uv.Add(uv[i]);
            var bw = m.boneWeights; d.HasBw = bw != null && bw.Length == n; if (d.HasBw) for (int i = 0; i < n; i++) d.Bw.Add(bw[i]);
            for (int s = 0; s < m.subMeshCount; s++)
            {
                var tri = m.GetTriangles(s);
                var arr = new int[tri.Length];
                for (int i = 0; i < arr.Length; i++) arr[i] = tri[i];
                d.Subs.Add(arr);
            }
            for (int s = 0; s < m.blendShapeCount; s++)
            {
                var frames = new List<(float, List<Vector3>, List<Vector3>, List<Vector3>)>();
                for (int f = 0; f < m.GetBlendShapeFrameCount(s); f++)
                {
                    var dv = new Il2CppStructArray<Vector3>(n); var dn = new Il2CppStructArray<Vector3>(n); var dt = new Il2CppStructArray<Vector3>(n);
                    m.GetBlendShapeFrameVertices(s, f, dv, dn, dt);
                    var lv = new List<Vector3>(n); var ln = new List<Vector3>(n); var lt = new List<Vector3>(n);
                    for (int i = 0; i < n; i++) { lv.Add(dv[i]); ln.Add(dn[i]); lt.Add(dt[i]); }
                    frames.Add((m.GetBlendShapeFrameWeight(s, f), lv, ln, lt));
                }
                d.Shapes.Add((m.GetBlendShapeName(s), frames));
            }
            return d;
        }

        static int[] Weld(List<Vector3> pos)
        {
            float ext = 0; foreach (var p in pos) ext = Mathf.Max(ext, Mathf.Abs(p.x), Mathf.Abs(p.y), Mathf.Abs(p.z));
            float q = 1e5f / Mathf.Max(1e-6f, ext);
            var map = new Dictionary<(int, int, int), int>();
            var weld = new int[pos.Count];
            for (int i = 0; i < pos.Count; i++)
            {
                var key = (Mathf.RoundToInt(pos[i].x * q), Mathf.RoundToInt(pos[i].y * q), Mathf.RoundToInt(pos[i].z * q));
                if (!map.TryGetValue(key, out int g)) { g = map.Count; map[key] = g; }
                weld[i] = g;
            }
            return weld;
        }

        static (int, int) Key(int a, int b) => a < b ? (a, b) : (b, a);

        static bool SplitOnce(Data d, Func<Vector3, bool> inRegion)
        {
            var weld = Weld(d.Pos);
            var region = new bool[d.Pos.Count];
            for (int i = 0; i < region.Length; i++) region[i] = inRegion(d.Pos[i]);

            // Edges to split, keyed by welded position ids (so both sides of a UV seam agree).
            var split = new HashSet<(int, int)>();
            foreach (var tris in d.Subs)
                for (int t = 0; t + 2 < tris.Length; t += 3)
                {
                    int a = tris[t], b = tris[t + 1], c = tris[t + 2];
                    if (!(region[a] || region[b] || region[c])) continue;
                    split.Add(Key(weld[a], weld[b])); split.Add(Key(weld[b], weld[c])); split.Add(Key(weld[c], weld[a]));
                }
            if (split.Count == 0) return false;

            var mids = new Dictionary<(int, int), int>();
            int Mid(int a, int b)
            {
                var k = Key(a, b);
                if (mids.TryGetValue(k, out int m)) return m;
                m = AddMidpoint(d, a, b);
                mids[k] = m;
                return m;
            }

            for (int s = 0; s < d.Subs.Count; s++)
            {
                var tris = d.Subs[s];
                var outTris = new List<int>(tris.Length * 2);
                for (int t = 0; t + 2 < tris.Length; t += 3)
                {
                    int a = tris[t], b = tris[t + 1], c = tris[t + 2];
                    bool s01 = split.Contains(Key(weld[a], weld[b]));
                    bool s12 = split.Contains(Key(weld[b], weld[c]));
                    bool s20 = split.Contains(Key(weld[c], weld[a]));
                    int count = (s01 ? 1 : 0) + (s12 ? 1 : 0) + (s20 ? 1 : 0);

                    if (count == 0) { outTris.Add(a); outTris.Add(b); outTris.Add(c); continue; }
                    if (count == 3)
                    {
                        int m01 = Mid(a, b), m12 = Mid(b, c), m20 = Mid(c, a);
                        outTris.AddRange(new[] { a, m01, m20, m01, b, m12, m20, m12, c, m01, m12, m20 });
                        continue;
                    }
                    if (count == 1)
                    {
                        // rotate so the split edge is a-b
                        if (s12) (a, b, c) = (b, c, a); else if (s20) (a, b, c) = (c, a, b);
                        int m = Mid(a, b);
                        outTris.AddRange(new[] { a, m, c, m, b, c });
                        continue;
                    }
                    // count == 2: rotate so the unsplit edge is c-a
                    if (!s01) (a, b, c) = (b, c, a); else if (!s12) (a, b, c) = (c, a, b);
                    int n01 = Mid(a, b), n12 = Mid(b, c);
                    outTris.AddRange(new[] { n01, b, n12, a, n01, n12, a, n12, c });
                }
                d.Subs[s] = outTris.ToArray();
            }
            return true;
        }

        static int AddMidpoint(Data d, int a, int b)
        {
            d.Pos.Add((d.Pos[a] + d.Pos[b]) * 0.5f);
            if (d.HasNrm) d.Nrm.Add((d.Nrm[a] + d.Nrm[b]).normalized);
            if (d.HasTan)
            {
                var ta = d.Tan[a]; var tb = d.Tan[b];
                var xyz = (new Vector3(ta.x, ta.y, ta.z) + new Vector3(tb.x, tb.y, tb.z)).normalized;
                d.Tan.Add(new Vector4(xyz.x, xyz.y, xyz.z, ta.w));
            }
            if (d.HasUv) d.Uv.Add((d.Uv[a] + d.Uv[b]) * 0.5f);
            if (d.HasBw) d.Bw.Add(MixWeights(d.Bw[a], d.Bw[b]));
            foreach (var (_, frames) in d.Shapes)
                foreach (var (_, dv, dn, dt) in frames)
                {
                    dv.Add((dv[a] + dv[b]) * 0.5f);
                    dn.Add((dn[a] + dn[b]) * 0.5f);
                    dt.Add((dt[a] + dt[b]) * 0.5f);
                }
            return d.Pos.Count - 1;
        }

        static BoneWeight MixWeights(BoneWeight a, BoneWeight b)
        {
            var w = new Dictionary<int, float>();
            void Add(int i, float x) { if (x <= 0) return; w.TryGetValue(i, out var o); w[i] = o + x * 0.5f; }
            Add(a.boneIndex0, a.weight0); Add(a.boneIndex1, a.weight1); Add(a.boneIndex2, a.weight2); Add(a.boneIndex3, a.weight3);
            Add(b.boneIndex0, b.weight0); Add(b.boneIndex1, b.weight1); Add(b.boneIndex2, b.weight2); Add(b.boneIndex3, b.weight3);
            var top = new List<KeyValuePair<int, float>>(w);
            top.Sort((x, y) => y.Value.CompareTo(x.Value));
            float sum = 0; for (int i = 0; i < top.Count && i < 4; i++) sum += top[i].Value;
            if (sum <= 0) return a;
            KeyValuePair<int, float> T(int i) => i < top.Count ? top[i] : new KeyValuePair<int, float>(0, 0);
            return new BoneWeight
            {
                boneIndex0 = T(0).Key, weight0 = T(0).Value / sum,
                boneIndex1 = T(1).Key, weight1 = T(1).Value / sum,
                boneIndex2 = T(2).Key, weight2 = T(2).Value / sum,
                boneIndex3 = T(3).Key, weight3 = T(3).Value / sum,
            };
        }

        static Mesh Build(Data d, Mesh src)
        {
            int n = d.Pos.Count;
            var m = new Mesh { name = src.name + "_detail", hideFlags = HideFlags.DontUnloadUnusedAsset };
            if (n > 65535) m.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            m.vertices = new Il2CppStructArray<Vector3>(d.Pos.ToArray());
            if (d.HasNrm) m.normals = new Il2CppStructArray<Vector3>(d.Nrm.ToArray());
            if (d.HasTan) m.tangents = new Il2CppStructArray<Vector4>(d.Tan.ToArray());
            if (d.HasUv) m.uv = new Il2CppStructArray<Vector2>(d.Uv.ToArray());
            if (d.HasBw) m.boneWeights = new Il2CppStructArray<BoneWeight>(d.Bw.ToArray());
            m.bindposes = src.bindposes;
            m.subMeshCount = d.Subs.Count;
            for (int s = 0; s < d.Subs.Count; s++) m.SetTriangles(new Il2CppStructArray<int>(d.Subs[s]), s);
            foreach (var (name, frames) in d.Shapes)
                foreach (var (w, dv, dn, dt) in frames)
                    m.AddBlendShapeFrame(name, w, new Il2CppStructArray<Vector3>(dv.ToArray()),
                        new Il2CppStructArray<Vector3>(dn.ToArray()), new Il2CppStructArray<Vector3>(dt.ToArray()));
            m.RecalculateBounds();
            return m;
        }

        /// <summary>
        /// Smooth per-vertex normals for a set of positions, averaging across vertices that share a position
        /// (so UV seams don't show). Used to work out how a shape changes the shading.
        /// </summary>
        public static Vector3[] Normals(Vector3[] pos, int[] tris)
        {
            var list = new List<Vector3>(pos);
            var weld = Weld(list);
            int groups = 0; foreach (var g in weld) groups = Math.Max(groups, g + 1);
            var acc = new Vector3[groups];
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                int a = tris[t], b = tris[t + 1], c = tris[t + 2];
                var fn = Vector3.Cross(pos[b] - pos[a], pos[c] - pos[a]); // area-weighted
                acc[weld[a]] += fn; acc[weld[b]] += fn; acc[weld[c]] += fn;
            }
            var res = new Vector3[pos.Length];
            for (int i = 0; i < pos.Length; i++) res[i] = acc[weld[i]].normalized;
            return res;
        }
    }
}
