using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppScheduleOne.Avatar;
using Il2CppScheduleOne.NPCs;
using UnityEngine;

namespace NPCOutfits
{
    /// <summary>
    /// Breasts / Breast round / Hips / Glutes, baked per set of values.
    ///
    /// Unity blend shapes are linear: a shape baked once and scaled by a slider just stretches (a bell pushed 3x
    /// further forward becomes a cone). So instead each NPC's body LODs get a mesh copy with that NPC's exact values
    /// baked into one shape ("Mod_Body", weight 100). That lets size change width AND projection together, and
    /// "round" change the profile itself. Copies are shared between NPCs with the same values and destroyed when
    /// no NPC uses them any more.
    ///
    /// Per source mesh (each body LOD) we prepare once: a readable copy (the game's are not readable; see
    /// BodyMeshCache), with extra triangles around the breasts and glutes (MeshSubdivider), plus the data needed to
    /// generate shapes quickly (positions in hips-bone space, surface neighbours, base normals).
    /// </summary>
    public static class BodyMorphs
    {
        const string ShapeName = "Mod_Body";

        // ---------------------------------------------------------------- body measurements (once)

        static Field _field;

        class Field
        {
            public Vector3 Up, Fwd, Left;   // unit axes in hips space
            public float L;                 // hips -> neck distance (body scale unit)
            public Vector3 BreastL, BreastR, GluteL, GluteR; // apex points in hips space
            public Dictionary<string, Vector3> Bones = new(); // joint positions (hips space) for muscles
            public float BreastLat, GluteLat;                 // apex distance from the centre line (L units)
        }

        // ---------------------------------------------------------------- per-source preparation (once per LOD)

        class Prepared
        {
            public Mesh Mesh;               // readable, subdivided copy (never shown; instantiated per value set)
            public int N;
            public Vector3[] Pos, Nrm;      // feminine form, hips-bone space
            public float[] Keep;            // 1 - arm influence
            public Matrix4x4 FromHips;
            public int[] Tris;
            public Vector3[] Feminine;      // feminine form, mesh space (for normals)
            public Vector3[] BaseNormals;   // smooth normals of the feminine form
            public int[] Weld; public int[][] Adj;
            public Dictionary<string, float[]> BoneW = new(); // per-vertex weight of each muscle bone
        }

        static readonly Dictionary<IntPtr, Prepared> _prepared = new();     // source mesh -> prepared (null = can't)

        // ---------------------------------------------------------------- baked copies, shared and ref-counted

        class Baked { public Mesh Mesh; public int Refs; public IntPtr Source; public Mesh SourceMesh; }
        static readonly Dictionary<string, Baked> _baked = new();           // key -> copy
        static readonly Dictionary<IntPtr, string> _keyOfMesh = new();      // copy pointer -> key
        static readonly Dictionary<IntPtr, (SkinnedMeshRenderer r, Mesh m)> _originalOf = new(); // renderer -> game's mesh
        static readonly Dictionary<IntPtr, (SkinnedMeshRenderer r, Mesh m)> _assigned = new();   // renderer -> our copy
        static readonly HashSet<string> _untouched = new();                 // keys whose shapes don't reach the mesh

        public struct Values
        {
            public float Breasts, Round, Hips, Glutes, Muscles;
            public bool Any => Breasts != 0 || Hips != 0 || Glutes != 0 || Muscles != 0;
            // Quantised so slider jitter doesn't create endless copies.
            public string Key => $"{Q(Breasts)}|{Q(Round)}|{Q(Hips)}|{Q(Glutes)}|{Q(Muscles)}";
            static int Q(float v) => Mathf.RoundToInt(v * 40f);
            public Values Quantised => new() { Breasts = R(Breasts), Round = R(Round), Hips = R(Hips), Glutes = R(Glutes), Muscles = R(Muscles) };
            static float R(float v) => Mathf.Round(v * 40f) / 40f;
        }

        public static Values ValuesFrom(BodySpec body) => new Values
        {
            Breasts = Mathf.Clamp(body?.Breasts ?? 0f, -1f, 1.8f),
            Round = Mathf.Clamp(body?.BreastWidth ?? 0f, 0f, 1.5f), // "Even bigger"
            Hips = Mathf.Clamp(body?.Hips ?? 0f, -1f, 1.2f),       // top of the useful range
            Glutes = Mathf.Clamp(body?.Glutes ?? 0f, -1f, 1.25f),   // looks bad past 1.25
            Muscles = Mathf.Clamp(body?.Muscles ?? 0f, 0f, 1.5f),
        }.Quantised;

        /// <summary>Give this NPC's body the shape from its config (or put the game's mesh back).</summary>
        public static void Apply(AvatarAppearance appearance)
        {
            try
            {
                var npc = appearance.GetComponentInParent<NPC>();
                if (npc == null) return; // the player, or the editor's preview copy (shaped separately)
                ApplyValues(appearance, npc, ValuesFrom(ConfigStore.Find(OutfitPatches.SafeId(npc))?.Body));
            }
            catch (Exception e)
            {
                Mod.Log.Error($"Body morph failed: {e}");
            }
        }

        /// <summary>Shape every skinned mesh under `root` (body LODs and 3D clothing) with the given values.</summary>
        public static void ApplyValues(AvatarAppearance appearance, Component root, Values vals)
        {
            try
            {
                if (vals.Any && _field == null) _field = BuildField(appearance);
                Sweep();

                // The body LODs and any 3D clothing on the NPC (skirts, belts, jackets...): everything skinned to
                // the skeleton gets the same shape so clothing follows the body. The face and unskinned bits are skipped.
                var renderers = root.GetComponentsInChildren<SkinnedMeshRenderer>(true);
                foreach (var r in renderers) // remember the detailed body: clothing copies its movement
                {
                    if (r == null) continue;
                    var o = OriginalOf(r);
                    if (o != null && o.name.StartsWith("Body_LOD0")) { _bodyLod0 = o; _bodyLod0Renderer = r; break; }
                }
                foreach (var r in renderers)
                {
                    if (r == null || r == appearance._faceMesh) continue;
                    var bones = r.bones;
                    if (bones == null || bones.Length == 0) continue;
                    if (!vals.Any || _field == null) { Restore(r); continue; }
                    Assign(r, vals);
                }
            }
            catch (Exception e)
            {
                Mod.Log.Error($"Body morph failed: {e}");
            }
        }

        /// <summary>Release copies held by renderers that no longer exist (e.g. clothing that was taken off).</summary>
        static void Sweep()
        {
            List<IntPtr> dead = null;
            foreach (var kv in _assigned)
                if (kv.Value.r == null) (dead ??= new()).Add(kv.Key);
            if (dead != null)
                foreach (var ptr in dead)
                {
                    var m = _assigned[ptr].m;
                    _assigned.Remove(ptr);
                    if (m != null) Release(m);
                }
            List<IntPtr> gone = null;
            foreach (var kv in _originalOf)
                if (kv.Value.r == null) (gone ??= new()).Add(kv.Key);
            if (gone != null) foreach (var ptr in gone) _originalOf.Remove(ptr);
        }

        static Mesh OriginalOf(SkinnedMeshRenderer r)
        {
            if (_originalOf.TryGetValue(r.Pointer, out var e) && e.r != null && e.m != null) return e.m;
            var cur = r.sharedMesh;
            if (cur == null) return null;
            // A copied renderer (the editor's preview avatar) can already hold one of our shaped meshes:
            // map it back to the game's mesh it was made from.
            if (_keyOfMesh.TryGetValue(cur.Pointer, out var key))
            {
                if (!_baked.TryGetValue(key, out var b) || b.SourceMesh == null) return null;
                cur = b.SourceMesh;
            }
            _originalOf[r.Pointer] = (r, cur);
            return cur;
        }

        /// <summary>Release `cur` only if this renderer holds a counted reference to it.</summary>
        static void ReleaseHeld(SkinnedMeshRenderer r, Mesh cur)
        {
            if (_assigned.TryGetValue(r.Pointer, out var a) && a.m != null && cur != null && a.m.Pointer == cur.Pointer)
            {
                _assigned.Remove(r.Pointer);
                Release(cur);
            }
        }

        static void Restore(SkinnedMeshRenderer r)
        {
            var cur = r.sharedMesh;
            if (cur == null || !_keyOfMesh.ContainsKey(cur.Pointer)) return;
            var orig = OriginalOf(r);
            if (orig != null) r.sharedMesh = orig;
            ReleaseHeld(r, cur);
        }

        static void Assign(SkinnedMeshRenderer r, Values vals)
        {
            var orig = OriginalOf(r);
            if (orig == null) return;
            var key = orig.Pointer.ToString() + "|" + vals.Key;
            var cur = r.sharedMesh;
            if (cur != null && _keyOfMesh.TryGetValue(cur.Pointer, out var curKey) && curKey == key &&
                _assigned.TryGetValue(r.Pointer, out var held) && held.m != null && held.m.Pointer == cur.Pointer)
            {
                SetWeight(r, cur);
                return;
            }
            if (_untouched.Contains(key)) { Restore(r); return; } // shapes don't reach this mesh (hats, shoes...)

            if (_baked.TryGetValue(key, out var stale) && stale.Mesh == null) _baked.Remove(key); // destroyed somehow
            if (!_baked.TryGetValue(key, out var baked))
            {
                var mesh = Bake(orig, r, vals, out bool untouched);
                if (untouched) { _untouched.Add(key); Restore(r); return; }
                if (mesh == null) return;
                baked = new Baked { Mesh = mesh, Source = orig.Pointer, SourceMesh = orig };
                _baked[key] = baked;
                _keyOfMesh[mesh.Pointer] = key;
            }
            baked.Refs++;
            ReleaseHeld(r, cur);
            r.sharedMesh = baked.Mesh;
            _assigned[r.Pointer] = (r, baked.Mesh);
            SetWeight(r, baked.Mesh);
        }

        static void SetWeight(SkinnedMeshRenderer r, Mesh m)
        {
            int i = m.GetBlendShapeIndex(ShapeName);
            if (i >= 0) r.SetBlendShapeWeight(i, 100f);
        }

        static void Release(Mesh m)
        {
            if (!_keyOfMesh.TryGetValue(m.Pointer, out var key) || !_baked.TryGetValue(key, out var b)) return;
            if (--b.Refs > 0) return;
            _baked.Remove(key);
            _keyOfMesh.Remove(m.Pointer);
            Mod.Trace($"shapes: destroying unused copy {m.name}");
            UnityEngine.Object.Destroy(m);
        }

        // ---------------------------------------------------------------- baking

        /// <param name="untouched">true when this mesh should keep the game's version (shapes don't reach it, or it
        /// can't be read).</param>
        static Mesh Bake(Mesh orig, SkinnedMeshRenderer r, Values v, out bool untouched)
        {
            Mod.Trace($"shapes: baking {orig.name} [{v.Key}]");
            untouched = false;
            var p = Prepare(orig, r);
            if (p == null) { untouched = true; return null; }
            int n = p.N;

            // The body works its shape out from the measurements; clothing copies what the skin under it does
            // (nearest body points), so belts, jackets and vests stay snug instead of being shaped on their own.
            bool isBody = orig.name.StartsWith("Body_");
            var local = isBody ? ComputeLocal(p, v) : (Transfer(p, v) ?? ComputeLocal(p, v));
            if (isBody && orig.name.StartsWith("Body_LOD0")) _skin[v.Key] = new Skin(p.Pos, local, _field.L);
            var delta = new Vector3[n];
            for (int i = 0; i < n; i++) delta[i] = p.FromHips.MultiplyVector(local[i]);
            return Finish(orig, p, delta, out untouched);
        }

        /// <summary>The shape as a movement per vertex, in hips-bone space.</summary>
        static Vector3[] ComputeLocal(Prepared p, Values v)
        {
            var f = _field;
            int n = p.N;

            var breast = new Vector3[n];
            var glute = new Vector3[n];
            var hips = new Vector3[n];
            var breastMask = new float[n];
            var gluteMask = new float[n];

            // Breast size scales the footprint (width) and the projection together, so bigger stays bell-shaped.
            float s = v.Breasts, sp = Mathf.Max(0f, s);
            // (Tuned against side-profile renders of the real mesh: depth stays below width at every size.)
            float baseWidth = Mathf.Max(0.06f, f.BreastLat * 0.95f);
            float bWidth = baseWidth * (1f + 0.50f * sp) * (1f + 0.45f * v.Round);   // round = noticeably wider
            float bHeight = 0.06f * s * (1f + 0.25f * v.Round);                       // ...and fuller
            float bPower = 2f + 1.5f * Mathf.Min(1f, v.Round); // 2 = bell, higher = fuller dome (profile stops changing past 1)
            float lift = -0.02f * sp;                       // a touch of natural drop with size (negative = down)
            float merge = Smooth(0.5f, 2.5f, s);           // 0 at small sizes -> 1 at large: how much the sides meet
            float share = 0.45f + 0.23f * merge;            // how much of the other side each spot borrows
            float centreHold = 0.55f + 0.27f * merge;       // how much of the push the centre line keeps
            var bl = f.BreastL + f.Up * (lift * f.L);
            var br = f.BreastR + f.Up * (lift * f.L);

            float g = v.Glutes, gp = Mathf.Max(0f, g);
            float gWidth = Mathf.Max(0.06f, f.GluteLat * 0.9f) * (1f + 0.25f * gp);
            float gHeight = 0.065f * g;

            for (int i = 0; i < n; i++)
            {
                float keep = p.Keep[i];
                if (keep <= 0) continue;
                var pos = p.Pos[i];
                var nrm = p.Nrm[i];
                float h = Vector3.Dot(pos, f.Up) / f.L;
                float lat = Vector3.Dot(pos, f.Left) / f.L;

                if (s != 0)
                {
                    var dl = Mound(f, pos, nrm, bl, f.Fwd, bWidth, bHeight, bPower, true);
                    var dr = Mound(f, pos, nrm, br, f.Fwd, bWidth, bHeight, bPower, true);
                    // Larger side plus part of the smaller one: the inner slopes meet in a soft cleavage valley
                    // (pure max left a V-shaped gap; a plain sum merges them into one). As size grows, both the
                    // share and the centre line rise so they widen into each other, keeping a soft cleavage line.
                    bool leftBigger = dl.sqrMagnitude > dr.sqrMagnitude;
                    breast[i] = ((leftBigger ? dl : dr) + share * (leftBigger ? dr : dl)) * keep;
                    breastMask[i] = centreHold + (1f - centreHold) * Smooth(0f, f.BreastLat * 0.6f, Mathf.Abs(lat));
                }
                if (g != 0)
                {
                    var dl = Mound(f, pos, nrm, f.GluteL, (-f.Fwd + f.Left * 0.2f).normalized, gWidth, gHeight, 2.5f, false);
                    var dr = Mound(f, pos, nrm, f.GluteR, (-f.Fwd - f.Left * 0.2f).normalized, gWidth, gHeight, 2.5f, false);
                    glute[i] = (dl.sqrMagnitude > dr.sqrMagnitude ? dl : dr) * keep;
                    gluteMask[i] = Smooth(f.GluteLat * 0.15f, f.GluteLat * 0.7f, Mathf.Abs(lat));
                }
                if (v.Hips != 0)
                {
                    // Sideways at upper-thigh height, more the further from the centre line (crotch stays put).
                    float hf = Mathf.Exp(-Mathf.Pow((h + 0.12f) / 0.16f, 2));
                    float lf = Smooth(0.04f, 0.24f, Mathf.Abs(lat));
                    hips[i] = f.Left * (Mathf.Sign(lat) * 0.07f * v.Hips * f.L * hf * lf) * keep;
                }
            }

            // Muscles: all over, including the arms (so not limited by `keep` like the shapes above).
            var muscle = new Vector3[n];
            if (v.Muscles > 0)
            {
                for (int i = 0; i < n; i++) muscle[i] = Muscle(f, p, i, v.Muscles);
                Relax(muscle, p, 2);
            }

            // Light relaxation over the (now denser) surface, then pin the centre lines for cleavage / cleft.
            Relax(breast, p, 2); Relax(glute, p, 2); Relax(hips, p, 2);
            var local = new Vector3[n];
            for (int i = 0; i < n; i++)
                local[i] = breast[i] * breastMask[i] + glute[i] * gluteMask[i] + hips[i] + muscle[i];
            return local;
        }

        // ---------------------------------------------------------------- clothing follows the skin

        /// <summary>The body's shape movement for one set of values, with a grid for nearest-point lookups.</summary>
        class Skin
        {
            // Hips-bone space isn't metres (the body's hips->neck length L is ~0.005 in it), so size everything by L:
            // cells of L/10 (~5 cm on a real body).
            readonly float Cell, Eps;
            public readonly Vector3[] Pos, Delta;
            readonly Dictionary<(int, int, int), List<int>> _grid = new();
            public Skin(Vector3[] pos, Vector3[] delta, float bodyScale)
            {
                Pos = pos; Delta = delta;
                Cell = Mathf.Max(1e-6f, bodyScale * 0.1f); Eps = Cell * 0.1f;
                for (int i = 0; i < pos.Length; i++)
                {
                    var c = CellOf(pos[i]);
                    if (!_grid.TryGetValue(c, out var l)) _grid[c] = l = new List<int>();
                    l.Add(i);
                }
            }
            (int, int, int) CellOf(Vector3 p) => (Mathf.FloorToInt(p.x / Cell), Mathf.FloorToInt(p.y / Cell), Mathf.FloorToInt(p.z / Cell));

            /// <summary>Distance-weighted movement of the nearest few skin points (zero if none within 3 cells).</summary>
            public Vector3 At(Vector3 p)
            {
                var (cx, cy, cz) = CellOf(p);
                Span<int> best = stackalloc int[4]; Span<float> bestD = stackalloc float[4];
                for (int k = 0; k < 4; k++) { best[k] = -1; bestD[k] = float.MaxValue; }
                for (int reach = 1; reach <= 3; reach++)
                {
                    for (int x = cx - reach; x <= cx + reach; x++)
                        for (int y = cy - reach; y <= cy + reach; y++)
                            for (int z = cz - reach; z <= cz + reach; z++)
                            {
                                // only the new outer shell on wider passes
                                if (reach > 1 && Math.Abs(x - cx) < reach && Math.Abs(y - cy) < reach && Math.Abs(z - cz) < reach) continue;
                                if (!_grid.TryGetValue((x, y, z), out var l)) continue;
                                foreach (int i in l)
                                {
                                    float d = (Pos[i] - p).sqrMagnitude;
                                    if (d >= bestD[3]) continue;
                                    int k = 3;
                                    while (k > 0 && bestD[k - 1] > d) { bestD[k] = bestD[k - 1]; best[k] = best[k - 1]; k--; }
                                    bestD[k] = d; best[k] = i;
                                }
                            }
                    if (best[0] >= 0 && bestD[0] <= (reach * Cell) * (reach * Cell)) break; // nothing closer can be outside
                }
                if (best[0] < 0) return Vector3.zero;
                Vector3 sum = Vector3.zero; float wsum = 0;
                for (int k = 0; k < 4; k++)
                {
                    if (best[k] < 0) break;
                    float w = 1f / (Mathf.Sqrt(bestD[k]) + Eps);
                    w *= w;
                    sum += Delta[best[k]] * w; wsum += w;
                }
                return sum / wsum;
            }
        }

        static readonly Dictionary<string, Skin> _skin = new();
        static Mesh _bodyLod0; static SkinnedMeshRenderer _bodyLod0Renderer; // where to get the skin from

        static Vector3[] Transfer(Prepared p, Values v)
        {
            if (!_skin.TryGetValue(v.Key, out var skin))
            {
                if (_bodyLod0 == null || _bodyLod0Renderer == null) return null;
                var bp = Prepare(_bodyLod0, _bodyLod0Renderer);
                if (bp == null) return null;
                if (_skin.Count > 32) _skin.Clear();
                _skin[v.Key] = skin = new Skin(bp.Pos, ComputeLocal(bp, v), _field.L);
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var local = new Vector3[p.N];
            for (int i = 0; i < p.N; i++) local[i] = skin.At(p.Pos[i]);
            Relax(local, p, 1);
            Mod.Log.Msg($"Fitted clothing to the body ({p.N} verts, {sw.ElapsedMilliseconds} ms)");
            return local;
        }

        static Mesh Finish(Mesh orig, Prepared p, Vector3[] delta, out bool untouched)
        {
            untouched = false;
            int n = p.N;

            // Nothing moved (e.g. shoes, hats)? Keep the game's mesh rather than making a pointless copy.
            float maxMove = 0;
            for (int i = 0; i < n; i++) maxMove = Mathf.Max(maxMove, delta[i].sqrMagnitude);
            float size = p.Mesh.bounds.size.magnitude;
            if (maxMove <= (size * 1e-4f) * (size * 1e-4f)) { untouched = true; return null; }

            // Shading: normals of the shaped surface minus the unshaped one.
            var moved = new Vector3[n];
            for (int i = 0; i < n; i++) moved[i] = p.Feminine[i] + delta[i];
            var nn = MeshSubdivider.Normals(moved, p.Tris);
            var dn = new Vector3[n];
            for (int i = 0; i < n; i++) dn[i] = nn[i] - p.BaseNormals[i];

            var m = UnityEngine.Object.Instantiate(p.Mesh).TryCast<Mesh>();
            if (m == null) return null;
            m.name = orig.name + "_shaped";
            m.hideFlags = HideFlags.DontUnloadUnusedAsset; // we destroy it ourselves when no NPC uses it
            m.AddBlendShapeFrame(ShapeName, 100f, new Il2CppStructArray<Vector3>(delta), new Il2CppStructArray<Vector3>(dn),
                new Il2CppStructArray<Vector3>(n));
            return m;
        }

        /// <summary>
        /// A mound centred on `apex`: the surface moves (mostly) along `outward` by height * exp(-x^power), where x is
        /// the distance from the apex axis divided by `width`. power 2 = natural bell, higher = fuller dome. For breasts
        /// the lower half is measured a little shorter, so the fullness sits low (teardrop rather than a cone).
        /// </summary>
        static Vector3 Mound(Field f, Vector3 p, Vector3 n, Vector3 apex, Vector3 outward, float width, float height, float power, bool teardrop)
        {
            var v = p - apex;
            float along = Vector3.Dot(v, outward) / f.L;
            if (along < -0.3f) return Vector3.zero;                         // back / far side of the torso
            var radial = v - outward * (along * f.L);
            float up = Vector3.Dot(radial, f.Up) / f.L;
            var side = radial - f.Up * (up * f.L);
            // Breasts: the lower half is compressed so it ends at a fold on the chest instead of fading into the
            // stomach; the upper slope is slightly longer and gentler.
            if (teardrop) up *= up < 0 ? 2.0f : 0.9f;
            float r = Mathf.Sqrt(up * up + side.sqrMagnitude / (f.L * f.L));
            float x = r / width;
            if (x > 2.0f) return Vector3.zero;
            float facing = Smooth(-0.3f, 0.3f, Vector3.Dot(n, outward));
            if (facing <= 0) return Vector3.zero;
            float amount = height * Mathf.Exp(-Mathf.Pow(x, power)) * facing * Smooth(2.0f, 1.5f, x); // defined edge
            var dir = (outward * 0.8f + n * 0.2f).normalized;
            return dir * (amount * f.L);
        }

        // ---------------------------------------------------------------- muscles

        static readonly string[] MuscleBones =
        {
            "LeftShoulder", "LeftArm", "LeftForeArm", "LeftHand", "LeftUpLeg", "LeftLeg", "LeftFoot",
            "RightShoulder", "RightArm", "RightForeArm", "RightHand", "RightUpLeg", "RightLeg", "RightFoot",
            "Neck", "Spine2", "Spine1",
        };

        /// <summary>
        /// Muscle mass at one vertex (hips space, for Muscles = 1). Each muscle is limited to the vertices that move
        /// with its bone (from the mesh's skin weights), so e.g. biceps never pull the chest.
        /// </summary>
        static Vector3 Muscle(Field f, Prepared p, int i, float mu)
        {
            var pos = p.Pos[i]; var n = p.Nrm[i];
            float W(string b) => p.BoneW.TryGetValue(b, out var a) ? a[i] : 0f;
            bool B(string b, out Vector3 v) => f.Bones.TryGetValue(b, out v);
            var d = Vector3.zero;

            foreach (var side in new[] { "Left", "Right" })
            {
                var outward = side == "Left" ? f.Left : -f.Left;   // arms point sideways in the bind pose

                // Biceps / triceps: fullest mid upper arm, a little more at the front.
                float w = W(side + "Arm");
                if (w > 0 && B(side + "Arm", out var arm) && B(side + "ForeArm", out var fore))
                    d += Limb(f, pos, n, arm, fore, 0.5f, 0.30f, 0.035f, f.Fwd, 0.3f) * w;
                // Forearm: fullest near the elbow.
                w = W(side + "ForeArm");
                if (w > 0 && B(side + "ForeArm", out fore) && B(side + "Hand", out var hand))
                    d += Limb(f, pos, n, fore, hand, 0.3f, 0.30f, 0.022f, f.Up, 0.2f) * w;
                // Deltoid: rounds out the shoulder joint, mostly upward and outward.
                w = W(side + "Arm") + W(side + "Shoulder");
                if (w > 0 && B(side + "Arm", out arm))
                    d += Joint(f, pos, n, arm, 0.11f, 0.035f, (f.Up * 0.6f + outward * 0.4f).normalized) * Mathf.Min(1f, w);
                // Trapezius: raises the slope between neck and shoulder.
                w = W("Neck") + W(side + "Shoulder") + W("Spine2");
                if (w > 0 && B("Neck", out var neck) && B(side + "Shoulder", out var sh))
                    d += Joint(f, pos, n, Vector3.Lerp(neck, sh, 0.55f), 0.10f, 0.022f, f.Up) * Mathf.Min(1f, w);
                // Quads (front) and hamstrings: fullest mid-thigh.
                w = W(side + "UpLeg");
                if (w > 0 && B(side + "UpLeg", out var thigh) && B(side + "Leg", out var knee))
                    d += Limb(f, pos, n, thigh, knee, 0.45f, 0.32f, 0.04f, f.Fwd, 0.5f) * w;
                // Calves: high on the back of the lower leg.
                w = W(side + "Leg");
                if (w > 0 && B(side + "Leg", out knee) && B(side + "Foot", out var foot))
                    d += Limb(f, pos, n, knee, foot, 0.28f, 0.22f, 0.03f, -f.Fwd, 0.7f) * w;
            }

            float keep = p.Keep[i];
            if (keep > 0)
            {
                float h = Vector3.Dot(pos, f.Up) / f.L, lat = Vector3.Dot(pos, f.Left) / f.L;

                // Lats: widen the sides of the upper back (V-taper).
                float band = Mathf.Exp(-Mathf.Pow((h - 0.62f) / 0.13f, 2)) * Smooth(0.10f, 0.18f, Mathf.Abs(lat));
                float facing = Smooth(0.1f, 0.6f, Mathf.Abs(Vector3.Dot(n, f.Left))) * Smooth(-0.3f, 0.2f, -Vector3.Dot(n, f.Fwd));
                d += n * (0.02f * f.L * band * facing * keep);
            }
            d *= mu;

            if (keep > 0)
            {
                // Pecs (option "B", chosen from renders): wide, flat mound sitting a little higher than breasts, whose
                // depth grows more slowly than the slider so big values spread out instead of looking like breasts.
                float depth = 0.03f * Mathf.Pow(mu, 0.6f);
                var pl = Mound(f, pos, n, f.BreastL + f.Up * (0.08f * f.L) + f.Left * (0.02f * f.L), f.Fwd, 0.19f, depth, 6f, true);
                var pr = Mound(f, pos, n, f.BreastR + f.Up * (0.08f * f.L) - f.Left * (0.02f * f.L), f.Fwd, 0.19f, depth, 6f, true);
                d += (pl.sqrMagnitude > pr.sqrMagnitude ? pl : pr) * keep;
            }
            return d;
        }

        /// <summary>A bulge along a limb segment a->b, fullest at peakT (0..1 along it), favouring one side.</summary>
        static Vector3 Limb(Field f, Vector3 p, Vector3 n, Vector3 a, Vector3 b, float peakT, float halfWidth, float amount, Vector3 favour, float favourAmount)
        {
            var axis = b - a;
            float len2 = axis.sqrMagnitude;
            if (len2 < 1e-12f) return Vector3.zero;
            float t = Vector3.Dot(p - a, axis) / len2;
            float bump = Mathf.Exp(-Mathf.Pow((t - peakT) / halfWidth, 2));
            if (bump < 0.02f) return Vector3.zero;
            var radial = p - (a + axis * t);
            float r = radial.magnitude;
            if (r < 1e-7f) return Vector3.zero;
            var dir = radial / r;
            float bias = 1f - favourAmount + favourAmount * Mathf.Max(0f, Vector3.Dot(dir, favour));
            return (dir * 0.6f + n * 0.4f).normalized * (amount * f.L * bump * bias);
        }

        /// <summary>A rounded bulge around a point (e.g. the shoulder joint), favouring one direction.</summary>
        static Vector3 Joint(Field f, Vector3 p, Vector3 n, Vector3 centre, float radius, float amount, Vector3 favour)
        {
            var v = p - centre;
            float dist = v.magnitude / f.L;
            float bump = Mathf.Exp(-Mathf.Pow(dist / radius, 2));
            if (bump < 0.02f || v.sqrMagnitude < 1e-14f) return Vector3.zero;
            var dir = v.normalized;
            float bias = 0.4f + 0.6f * Mathf.Max(0f, Vector3.Dot(dir, favour));
            return (dir * 0.5f + n * 0.5f).normalized * (amount * f.L * bump * bias);
        }

        static void Relax(Vector3[] delta, Prepared p, int iterations)
        {
            int groups = p.Adj.Length;
            var gd = new Vector3[groups]; var cnt = new int[groups];
            for (int i = 0; i < delta.Length; i++) { gd[p.Weld[i]] += delta[i]; cnt[p.Weld[i]]++; }
            for (int g = 0; g < groups; g++) gd[g] /= Mathf.Max(1, cnt[g]);
            var next = new Vector3[groups];
            for (int it = 0; it < iterations; it++)
            {
                for (int g = 0; g < groups; g++)
                {
                    var adj = p.Adj[g];
                    if (adj.Length == 0) { next[g] = gd[g]; continue; }
                    var sum = Vector3.zero;
                    foreach (int o in adj) sum += gd[o];
                    next[g] = gd[g] * 0.5f + sum / adj.Length * 0.5f;
                }
                (gd, next) = (next, gd);
            }
            for (int i = 0; i < delta.Length; i++) delta[i] = gd[p.Weld[i]];
        }

        // ---------------------------------------------------------------- preparation

        static Prepared Prepare(Mesh orig, SkinnedMeshRenderer r)
        {
            if (_prepared.TryGetValue(orig.Pointer, out var cached))
            {
                if (cached == null) return null;                  // preparing failed before
                if (cached.Mesh != null) return cached;           // template still alive
                Mod.Log.Msg($"Body template for '{orig.name}' was unloaded; rebuilding");
            }
            Prepared p = null;
            try { p = BuildPrepared(orig, r); }
            catch (Exception e) { Mod.Log.Warning($"Could not prepare '{orig.name}' for body shapes: {e.Message}"); }
            _prepared[orig.Pointer] = p;
            return p;
        }

        static Prepared BuildPrepared(Mesh orig, SkinnedMeshRenderer r)
        {
            // Body LODs and body-following clothing are in the extracted file (BodyExtractor); other meshes aren't.
            var src = orig.isReadable ? orig : BodyMeshCache.GetReadable(orig);
            if (src == null || _field == null) return null;
            var f = _field;

            if (!TryRead(src, r, out var d0)) return null;
            var toHips = d0.ToHips;
            var detail = MeshSubdivider.Subdivide(src, v => NearShapes(f, toHips.MultiplyPoint3x4(v)), 2) ?? src;
            if (!TryRead(detail, r, out var d)) return null;

            int n = d.Pos.Length;
            var p = new Prepared { Mesh = detail, N = n, Pos = d.Pos, Nrm = d.Nrm, FromHips = d.FromHips, Keep = new float[n] };
            for (int i = 0; i < n; i++) p.Keep[i] = 1f - Mathf.Clamp01(d.ArmWeight[i]);

            // Per-vertex weight of each bone a muscle is tied to.
            var bwArr = detail.boneWeights;
            if (bwArr != null && bwArr.Length == n)
            {
                var bw = new BoneWeight[n];
                for (int i = 0; i < n; i++) bw[i] = bwArr[i];
                foreach (var bone in MuscleBones)
                {
                    int idx = Array.FindIndex(d.BoneNames, nm => nm.EndsWith(":" + bone) || nm == bone);
                    if (idx < 0) continue;
                    var arr = new float[n];
                    for (int i = 0; i < n; i++)
                    {
                        var w = bw[i];
                        arr[i] = (w.boneIndex0 == idx ? w.weight0 : 0f) + (w.boneIndex1 == idx ? w.weight1 : 0f)
                               + (w.boneIndex2 == idx ? w.weight2 : 0f) + (w.boneIndex3 == idx ? w.weight3 : 0f);
                    }
                    p.BoneW[bone] = arr;
                }
            }

            var tris = detail.triangles;
            p.Tris = new int[tris.Length];
            for (int i = 0; i < p.Tris.Length; i++) p.Tris[i] = tris[i];

            // Feminine form in mesh space, and its normals.
            var mv = detail.vertices;
            p.Feminine = new Vector3[n];
            for (int i = 0; i < n; i++) p.Feminine[i] = mv[i];
            int gi = GenderShapeIndex(detail);
            if (gi >= 0)
            {
                var gv = new Il2CppStructArray<Vector3>(n); var gn = new Il2CppStructArray<Vector3>(n); var gt = new Il2CppStructArray<Vector3>(n);
                detail.GetBlendShapeFrameVertices(gi, detail.GetBlendShapeFrameCount(gi) - 1, gv, gn, gt);
                for (int i = 0; i < n; i++) p.Feminine[i] += gv[i];
            }
            p.BaseNormals = MeshSubdivider.Normals(p.Feminine, p.Tris);

            // Surface neighbours (welded across seams) for relaxation.
            var basePos = new Vector3[n];
            for (int i = 0; i < n; i++) basePos[i] = mv[i];
            p.Weld = WeldIds(basePos, out int groups);
            var adj = new HashSet<int>[groups];
            for (int g = 0; g < groups; g++) adj[g] = new HashSet<int>();
            for (int t = 0; t + 2 < p.Tris.Length; t += 3)
            {
                int a = p.Weld[p.Tris[t]], b = p.Weld[p.Tris[t + 1]], c = p.Weld[p.Tris[t + 2]];
                if (a != b) { adj[a].Add(b); adj[b].Add(a); }
                if (b != c) { adj[b].Add(c); adj[c].Add(b); }
                if (a != c) { adj[a].Add(c); adj[c].Add(a); }
            }
            p.Adj = new int[groups][];
            for (int g = 0; g < groups; g++) { p.Adj[g] = new int[adj[g].Count]; adj[g].CopyTo(p.Adj[g]); }

            Mod.Log.Msg($"Prepared '{orig.name}' for body shapes ({n} verts)");
            return p;
        }

        static int[] WeldIds(Vector3[] pos, out int groups)
        {
            float ext = 0; foreach (var v in pos) ext = Mathf.Max(ext, Mathf.Abs(v.x), Mathf.Abs(v.y), Mathf.Abs(v.z));
            float q = 1e5f / Mathf.Max(1e-6f, ext);
            var map = new Dictionary<(int, int, int), int>();
            var weld = new int[pos.Length];
            for (int i = 0; i < pos.Length; i++)
            {
                var key = (Mathf.RoundToInt(pos[i].x * q), Mathf.RoundToInt(pos[i].y * q), Mathf.RoundToInt(pos[i].z * q));
                if (!map.TryGetValue(key, out int g)) { g = map.Count; map[key] = g; }
                weld[i] = g;
            }
            groups = map.Count;
            return weld;
        }

        /// <summary>Is a point (hips-bone space) close enough to the breasts or glutes to need extra detail?</summary>
        static bool NearShapes(Field f, Vector3 p)
        {
            float b = 0.34f * f.L, g = 0.34f * f.L;
            return (p - f.BreastL).sqrMagnitude < b * b || (p - f.BreastR).sqrMagnitude < b * b ||
                   (p - f.GluteL).sqrMagnitude < g * g || (p - f.GluteR).sqrMagnitude < g * g;
        }

        // ---------------------------------------------------------------- reading meshes / measuring the body

        struct MeshData
        {
            public Vector3[] Pos;      // feminine shape (base + Gender morph), hips-bone space
            public Vector3[] Nrm;
            public float[] ArmWeight;  // how much each vertex follows arm/hand bones
            public Matrix4x4 ToHips;   // mesh space -> hips bone space
            public Matrix4x4 FromHips;
            public Matrix4x4[] Bind;
            public string[] BoneNames;
        }

        /// <summary>The body's gender blend shape: "Gender" on most meshes, "Feminine" on some clothing (e.g. one vest set).</summary>
        static int GenderShapeIndex(Mesh m)
        {
            int i = m.GetBlendShapeIndex("Gender");
            return i >= 0 ? i : m.GetBlendShapeIndex("Feminine");
        }

        static bool TryRead(Mesh m, SkinnedMeshRenderer r, out MeshData d)
        {
            d = default;
            if (!m.isReadable) return false;
            var bones = r.bones;
            var bind = m.bindposes;
            if (bones == null || bind == null || bind.Length == 0 || bones.Length != bind.Length) return false;

            d.BoneNames = new string[bones.Length];
            d.Bind = new Matrix4x4[bind.Length];
            int hips = -1;
            for (int i = 0; i < bones.Length; i++)
            {
                d.BoneNames[i] = bones[i] != null ? bones[i].name : "";
                d.Bind[i] = bind[i];
                if (d.BoneNames[i].EndsWith(":Hips") || d.BoneNames[i] == "Hips") hips = i;
            }
            if (hips < 0) return false;
            d.ToHips = d.Bind[hips];
            d.FromHips = d.ToHips.inverse;

            int n = m.vertexCount;
            var v = m.vertices; var nr = m.normals; var bw = m.boneWeights;
            d.Pos = new Vector3[n]; d.Nrm = new Vector3[n]; d.ArmWeight = new float[n];

            Vector3[] gd = null, gn = null;
            int gi = GenderShapeIndex(m);
            if (gi >= 0)
            {
                var dv = new Il2CppStructArray<Vector3>(n);
                var dn = new Il2CppStructArray<Vector3>(n);
                var dt = new Il2CppStructArray<Vector3>(n);
                m.GetBlendShapeFrameVertices(gi, m.GetBlendShapeFrameCount(gi) - 1, dv, dn, dt);
                gd = new Vector3[n]; gn = new Vector3[n];
                for (int i = 0; i < n; i++) { gd[i] = dv[i]; gn[i] = dn[i]; }
            }

            bool hasNormals = nr != null && nr.Length == n;
            bool hasWeights = bw != null && bw.Length == n;
            for (int i = 0; i < n; i++)
            {
                var p = v[i] + (gd != null ? gd[i] : Vector3.zero);
                var q = hasNormals ? nr[i] + (gn != null ? gn[i] : Vector3.zero) : Vector3.zero;
                d.Pos[i] = d.ToHips.MultiplyPoint3x4(p);
                d.Nrm[i] = d.ToHips.MultiplyVector(q).normalized;
                if (hasWeights)
                {
                    var w = bw[i];
                    d.ArmWeight[i] = ArmW(d.BoneNames, w.boneIndex0, w.weight0) + ArmW(d.BoneNames, w.boneIndex1, w.weight1)
                                   + ArmW(d.BoneNames, w.boneIndex2, w.weight2) + ArmW(d.BoneNames, w.boneIndex3, w.weight3);
                }
            }
            return true;
        }

        static float ArmW(string[] names, int idx, float w)
        {
            if (idx < 0 || idx >= names.Length || w <= 0) return 0;
            var n = names[idx];
            return n.Contains("Arm") || n.Contains("Hand") ? w : 0;
        }

        static Vector3 BonePos(MeshData d, string suffix)
        {
            for (int i = 0; i < d.BoneNames.Length; i++)
                if (d.BoneNames[i].EndsWith(suffix))
                    return d.ToHips.MultiplyPoint3x4(d.Bind[i].inverse.MultiplyPoint3x4(Vector3.zero));
            throw new Exception($"bone *{suffix} not found");
        }

        /// <summary>Measure the body once: axes, scale, and where the breast and glute apexes are.</summary>
        static Field BuildField(AvatarAppearance appearance)
        {
            var bodies = appearance._bodyMeshes;
            var r = bodies != null && bodies.Length > 0 ? bodies[0] : null;
            if (r == null) return null;
            var orig = OriginalOf(r) ?? r.sharedMesh;
            var mesh = orig == null ? null : (orig.isReadable ? orig : BodyMeshCache.GetReadable(orig));
            if (mesh == null || !TryRead(mesh, r, out var d)) return null;

            var f = new Field();
            var hips = BonePos(d, ":Hips");
            var neck = BonePos(d, ":Neck");
            var lLeg = BonePos(d, ":LeftUpLeg");
            var rLeg = BonePos(d, ":RightUpLeg");
            f.L = (neck - hips).magnitude;
            f.Up = (neck - hips).normalized;
            f.Left = Vector3.ProjectOnPlane(lLeg - rLeg, f.Up).normalized;
            f.Fwd = Vector3.Cross(f.Up, f.Left).normalized;
            try
            {
                var toe = BonePos(d, ":LeftToeBase") - BonePos(d, ":LeftFoot");
                if (Vector3.Dot(toe, f.Fwd) < 0) f.Fwd = -f.Fwd;
            }
            catch { }

            Vector3 Apex(float hMin, float hMax, float latMin, float latMax, int side, int dir)
            {
                var cands = new List<(float s, Vector3 p)>();
                for (int i = 0; i < d.Pos.Length; i++)
                {
                    if (d.ArmWeight[i] > 0.3f) continue;
                    var p = d.Pos[i] - hips;
                    float h = Vector3.Dot(p, f.Up) / f.L, lat = Vector3.Dot(p, f.Left) / f.L * side;
                    if (h < hMin || h > hMax || lat < latMin || lat > latMax) continue;
                    cands.Add((Vector3.Dot(p, f.Fwd) * dir, d.Pos[i]));
                }
                if (cands.Count == 0) throw new Exception("could not locate body landmark");
                cands.Sort((a, b) => b.s.CompareTo(a.s));
                var sum = Vector3.zero; int k = Math.Min(4, cands.Count);
                for (int i = 0; i < k; i++) sum += cands[i].p;
                return sum / k;
            }

            f.BreastL = Apex(0.45f, 0.95f, 0.08f, 0.30f, +1, +1);
            f.BreastR = Apex(0.45f, 0.95f, 0.08f, 0.30f, -1, +1);
            f.GluteL = Apex(-0.35f, 0.15f, 0.06f, 0.30f, +1, -1);
            f.GluteR = Apex(-0.35f, 0.15f, 0.06f, 0.30f, -1, -1);

            float Lat(Vector3 p) => Mathf.Abs(Vector3.Dot(p - hips, f.Left)) / f.L;
            float H(Vector3 p) => Vector3.Dot(p - hips, f.Up) / f.L;
            f.BreastLat = (Lat(f.BreastL) + Lat(f.BreastR)) / 2;
            f.GluteLat = (Lat(f.GluteL) + Lat(f.GluteR)) / 2;
            foreach (var b in MuscleBones)
                try { f.Bones[b] = BonePos(d, ":" + b); } catch { }

            Mod.Log.Msg($"Body measured: L={f.L:F3}, breast apex h={H(f.BreastL):F2} lat={f.BreastLat:F2}, glute apex h={H(f.GluteL):F2} lat={f.GluteLat:F2}");
            return f;
        }

        static float Smooth(float edge0, float edge1, float x)
        {
            float t = Mathf.Clamp01((x - edge0) / (edge1 - edge0));
            return t * t * (3 - 2 * t);
        }
    }
}
