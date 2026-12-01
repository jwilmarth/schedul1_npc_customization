// BodyExtractor: reads Schedule I's NPC body meshes (Body_LOD0..3) straight from the game's asset files and writes
// them to UserData\NPCOutfits_body.bin, so the NPC Outfits mod can build a readable copy at runtime.
// The game ships these meshes as non-readable, so the mod can't get their data from Unity directly.
//
// Usage: BodyExtractor [path to "Schedule I_Data"] [output file]
// Re-run after game updates that change the NPC body.

using AssetsTools.NET;
using AssetsTools.NET.Extra;

var gameData = args.Length > 0 ? args[0] : @"D:\SteamLibrary\steamapps\common\Schedule I\Schedule I_Data";
var outPath = args.Length > 1 ? args[1] : Path.Combine(Path.GetDirectoryName(gameData)!, "UserData", "NPCOutfits_body.bin");

// The live game's body LODs, identified by name + vertex count + having the Gender/Weight/ShrinkFeet shapes.
string[] wanted = { "Body_LOD0", "Body_LOD1", "Body_LOD2", "Body_LOD3" };

var am = new AssetsManager();
am.LoadClassPackage(Path.Combine(AppContext.BaseDirectory, "classdata.tpk"));

// The game has several meshes with these names (other body variants). Export all of them; the mod picks the one
// whose name and vertex count match the mesh actually on the NPC.
var found = new List<(string name, AssetsFileInstance inst, AssetTypeValueField bf)>();
foreach (var f in Directory.GetFiles(gameData).Where(p => p.EndsWith(".assets")))
{
    var inst = am.LoadAssetsFile(f, false);
    am.LoadClassDatabaseFromPackage(inst.file.Metadata.UnityVersion);
    foreach (var info in inst.file.GetAssetsOfType(AssetClassID.Mesh))
    {
        var bf = am.GetBaseField(inst, info);
        var name = bf["m_Name"].AsString;
        // Everything that follows the body shape: the body LODs plus 3D clothing that carries the body's
        // Gender/Weight blend shapes (belts, skirts, pants...), so the mod can reshape clothing with the body.
        var shapeNames = bf["m_Shapes"]["channels"]["Array"].Children.Select(c => c["name"].AsString).ToList();
        // Body-following meshes: the body's Gender/Weight shapes (some clothing names the first one "Feminine"),
        // or any mesh skinned to the avatar skeleton even without shapes (e.g. OpenVest), so body shapes can reach it.
        int bindCount = bf["m_BindPose"]["Array"].Children.Count;
        bool followsBody = shapeNames.Contains("Gender") || shapeNames.Contains("Feminine") || bindCount >= 20;
        if (!followsBody) continue;
        uint verts = bf["m_VertexData"]["m_VertexCount"].AsUInt;
        // Same name and vertex count can still be a different variant (other bone set / bind space), so the
        // bindposes are part of the identity. Keep every distinct variant; the mod picks the one matching the game's.
        string sig = BindSig(bf);
        if (found.Any(x => x.name == name && x.bf["m_VertexData"]["m_VertexCount"].AsUInt == verts && BindSig(x.bf) == sig)) continue; // exact duplicate
        found.Add((name, inst, bf));
    }
}

var missing = wanted.Where(w => !found.Any(f => f.name == w)).ToList();
if (missing.Count > 0) { Console.Error.WriteLine("Could not find: " + string.Join(", ", missing)); return 1; }

Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
using (var w = new BinaryWriter(File.Create(outPath)))
{
    w.Write("NPCB".ToCharArray());
    w.Write(1); // format version
    w.Write(found.Count);
    foreach (var (name, inst, bf) in found)
        MeshWriter.Write(w, name, bf, Path.GetDirectoryName(inst.path)!);
}
Console.WriteLine($"Wrote {outPath}");
return 0;

static string BindSig(AssetTypeValueField bf)
{
    var sb = new System.Text.StringBuilder();
    foreach (var m in bf["m_BindPose"]["Array"].Children)
        foreach (var c in m.Children) sb.Append(Math.Round(c.AsFloat, 3)).Append(',');
    return sb.ToString();
}

static class MeshWriter
{
    static int FormatSize(int fmt) => fmt switch { 0 => 4, 1 => 2, 2 or 3 or 6 or 7 => 1, 4 or 5 or 8 or 9 => 2, 10 or 11 => 4, _ => throw new Exception($"vertex format {fmt}") };

    static float ReadComp(byte[] d, int o, int fmt) => fmt switch
    {
        0 => BitConverter.ToSingle(d, o),
        1 => (float)BitConverter.ToHalf(d, o),
        2 => d[o] / 255f,
        3 => Math.Max((sbyte)d[o] / 127f, -1f),
        4 => BitConverter.ToUInt16(d, o) / 65535f,
        5 => Math.Max(BitConverter.ToInt16(d, o) / 32767f, -1f),
        6 => d[o],
        7 => (sbyte)d[o],
        8 => BitConverter.ToUInt16(d, o),
        9 => BitConverter.ToInt16(d, o),
        10 => BitConverter.ToUInt32(d, o),
        11 => BitConverter.ToInt32(d, o),
        _ => throw new Exception($"vertex format {fmt}"),
    };

    record Channel(int Stream, int Offset, int Format, int Dim);

    public static void Write(BinaryWriter w, string name, AssetTypeValueField bf, string dataDir)
    {
        var vd = bf["m_VertexData"];
        int n = (int)vd["m_VertexCount"].AsUInt;
        var chans = vd["m_Channels"]["Array"].Children
            .Select(c => new Channel(c["stream"].AsByte, c["offset"].AsByte, c["format"].AsByte, c["dimension"].AsByte & 0xF))
            .ToList();

        byte[] data = vd["m_DataSize"].AsByteArray;
        if (data == null || data.Length == 0)
        {
            var sd = bf["m_StreamData"];
            var path = Path.Combine(dataDir, Path.GetFileName(sd["path"].AsString));
            data = new byte[sd["size"].AsUInt];
            using var fs = File.OpenRead(path);
            fs.Seek((long)sd["offset"].AsULong, SeekOrigin.Begin);
            fs.ReadExactly(data);
        }

        // Stream layout: streams are stored one after another, each aligned to 16 bytes.
        int streamCount = chans.Where(c => c.Dim > 0).Select(c => c.Stream).DefaultIfEmpty(0).Max() + 1;
        var strides = new int[streamCount];
        foreach (var c in chans.Where(c => c.Dim > 0)) strides[c.Stream] += FormatSize(c.Format) * c.Dim;
        var streamOffsets = new int[streamCount];
        int off = 0;
        for (int s = 0; s < streamCount; s++) { streamOffsets[s] = off; off += strides[s] * n; off = (off + 15) & ~15; }

        float[,] Read(int ch)
        {
            if (ch >= chans.Count || chans[ch].Dim == 0) return null;
            var c = chans[ch];
            var r = new float[n, c.Dim];
            int sz = FormatSize(c.Format);
            for (int i = 0; i < n; i++)
            {
                int o = streamOffsets[c.Stream] + i * strides[c.Stream] + c.Offset;
                for (int k = 0; k < c.Dim; k++) r[i, k] = ReadComp(data, o + k * sz, c.Format);
            }
            return r;
        }

        // Channels (Unity 2019+): 0 pos, 1 normal, 2 tangent, 3 color, 4-11 uv0-7, 12 blend weights, 13 blend indices
        var pos = Read(0) ?? throw new Exception("no positions");
        var nrm = Read(1); var tan = Read(2); var col = Read(3);
        var bw = Read(12); var bi = Read(13);

        w.Write(name);
        w.Write(n);
        for (int i = 0; i < n; i++) { w.Write(pos[i, 0]); w.Write(pos[i, 1]); w.Write(pos[i, 2]); }

        w.Write(nrm != null);
        if (nrm != null) for (int i = 0; i < n; i++) { w.Write(nrm[i, 0]); w.Write(nrm[i, 1]); w.Write(nrm[i, 2]); }

        w.Write(tan != null && tan.GetLength(1) == 4);
        if (tan != null && tan.GetLength(1) == 4) for (int i = 0; i < n; i++) for (int k = 0; k < 4; k++) w.Write(tan[i, k]);

        w.Write(col != null && col.GetLength(1) == 4);
        if (col != null && col.GetLength(1) == 4) for (int i = 0; i < n; i++) for (int k = 0; k < 4; k++) w.Write(col[i, k]);

        var uvs = Enumerable.Range(0, 8).Select(u => (u, d: Read(4 + u))).Where(x => x.d != null).ToList();
        w.Write(uvs.Count);
        foreach (var (u, d) in uvs)
        {
            int dim = d.GetLength(1);
            w.Write(u); w.Write(dim);
            for (int i = 0; i < n; i++) for (int k = 0; k < dim; k++) w.Write(d[i, k]);
        }

        bool skin = bw != null && bi != null;
        w.Write(skin);
        if (skin)
        {
            int dw = bw.GetLength(1), di = bi.GetLength(1);
            for (int i = 0; i < n; i++)
            {
                for (int k = 0; k < 4; k++) w.Write(k < di ? (int)bi[i, k] : 0);
                // With a single weight channel Unity implies weight 1 on the first bone.
                for (int k = 0; k < 4; k++) w.Write(k < dw ? bw[i, k] : (dw == 0 && k == 0 ? 1f : 0f));
            }
        }

        var binds = bf["m_BindPose"]["Array"].Children;
        w.Write(binds.Count);
        foreach (var m in binds)
            for (int r = 0; r < 4; r++) for (int c = 0; c < 4; c++) w.Write(m[$"e{r}{c}"].AsFloat);

        // Index buffer + submeshes
        int indexFormat = bf["m_IndexFormat"].AsInt; // 0 = UInt16, 1 = UInt32
        var ib = bf["m_IndexBuffer"]["Array"].AsByteArray ?? bf["m_IndexBuffer"]["Array"].Children.Select(c => c.AsByte).ToArray();
        var subs = bf["m_SubMeshes"]["Array"].Children;
        w.Write(subs.Count);
        foreach (var s in subs)
        {
            int first = (int)s["firstByte"].AsUInt, count = (int)s["indexCount"].AsUInt;
            w.Write(s["topology"].AsInt);
            w.Write((int)s["baseVertex"].AsUInt);
            w.Write(count);
            for (int i = 0; i < count; i++)
                w.Write(indexFormat == 0 ? BitConverter.ToUInt16(ib, first + i * 2) : (int)BitConverter.ToUInt32(ib, first + i * 4));
        }

        // Blend shapes (stored sparse in the asset, written dense)
        var sh = bf["m_Shapes"];
        var sverts = sh["vertices"]["Array"].Children;
        var shapes = sh["shapes"]["Array"].Children;
        var channels = sh["channels"]["Array"].Children;
        var fullWeights = sh["fullWeights"]["Array"].Children.Select(c => c.AsFloat).ToArray();
        w.Write(channels.Count);
        foreach (var ch in channels)
        {
            w.Write(ch["name"].AsString);
            int fi = ch["frameIndex"].AsInt, fc = ch["frameCount"].AsInt;
            w.Write(fc);
            for (int f = fi; f < fi + fc; f++)
            {
                var s = shapes[f];
                var dv = new float[n * 3]; var dn = new float[n * 3]; var dt = new float[n * 3];
                int sv = (int)s["firstVertex"].AsUInt, svc = (int)s["vertexCount"].AsUInt;
                for (int j = sv; j < sv + svc; j++)
                {
                    var v = sverts[j];
                    int idx = (int)v["index"].AsUInt;
                    dv[idx * 3] = v["vertex"]["x"].AsFloat; dv[idx * 3 + 1] = v["vertex"]["y"].AsFloat; dv[idx * 3 + 2] = v["vertex"]["z"].AsFloat;
                    dn[idx * 3] = v["normal"]["x"].AsFloat; dn[idx * 3 + 1] = v["normal"]["y"].AsFloat; dn[idx * 3 + 2] = v["normal"]["z"].AsFloat;
                    dt[idx * 3] = v["tangent"]["x"].AsFloat; dt[idx * 3 + 1] = v["tangent"]["y"].AsFloat; dt[idx * 3 + 2] = v["tangent"]["z"].AsFloat;
                }
                w.Write(fullWeights[f]);
                foreach (var x in dv) w.Write(x);
                foreach (var x in dn) w.Write(x);
                foreach (var x in dt) w.Write(x);
            }
        }

        Console.WriteLine($"{name}: {n} verts, channels=[{string.Join(" ", chans.Select((c, i) => c.Dim > 0 ? $"{i}:f{c.Format}x{c.Dim}@s{c.Stream}" : null).Where(x => x != null))}], " +
                          $"{subs.Count} submesh(es), {binds.Count} bones, shapes=[{string.Join(", ", channels.Select(c => c["name"].AsString))}], " +
                          $"pos[0]=({pos[0, 0]:F3},{pos[0, 1]:F3},{pos[0, 2]:F3}) data={data.Length}B expected={off}B");
    }
}
