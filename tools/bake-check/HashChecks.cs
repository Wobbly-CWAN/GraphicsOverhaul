using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace GraphicsOverhaul.Bake.Check
{
    /// <summary>
    /// The chunk hash as a unit (r7-bake.md section 5, step 3), on the scans' paths, mesh names and bounds when given
    /// (tiles_all.jsonl: one chunk per scene file), else on synthetic records.
    /// </summary>
    internal static class HashChecks
    {
        /// <summary>What the Unity gatherer will see on a renderer, materials and active state included; ToRecord is the
        /// contract it must keep (geometry only).</summary>
        private sealed class SceneRenderer
        {
            public string Path, Mesh, Material;
            public int VertexCount, SubMeshCount, Layer;
            public bool Active;
            public Vec3 Min, Max;

            public RendererRecord ToRecord() => new RendererRecord(Path, Mesh, VertexCount, SubMeshCount, Layer, Min, Max);
            public SceneRenderer Clone() => (SceneRenderer)MemberwiseClone();
        }

        private sealed class SceneChunk
        {
            public string Name;
            public List<SceneRenderer> Renderers = new List<SceneRenderer>();
            public List<LightRecord> Lights = new List<LightRecord>();
        }

        private static ulong Hash(SceneChunk c, string holiday = "Christmas", List<SceneRenderer> rs = null, List<LightRecord> ls = null)
        {
            var recs = new List<RendererRecord>();
            foreach (var s in rs ?? c.Renderers) recs.Add(s.ToRecord());
            return ChunkHash.Compute(recs, ls ?? c.Lights, holiday);
        }

        public static void Run(Report r, string scanPath)
        {
            var kat = Fnv64.Start;
            kat.Byte((byte)'a');
            r.Check(kat.Value == 0xaf63dc4c8601ec8cUL, "FNV-1a 64 known answer", "\"a\" -> " + kat.Value.ToString("x16"));

            bool fromScan = scanPath != null && File.Exists(scanPath);
            var chunks = fromScan ? FromScan(scanPath) : Synthetic();
            int records = 0, lights = 0, maxRecords = 0;
            foreach (var c in chunks)
            {
                records += c.Renderers.Count;
                lights += c.Lights.Count;
                maxRecords = Math.Max(maxRecords, c.Renderers.Count);
            }
            r.Info("hash input", (fromScan ? "the scan " + Path.GetFileName(scanPath) : "synthetic records (no --scan given)") + ": " + chunks.Count +
                " chunks, " + records + " renderer records (up to " + maxRecords + " a chunk), " + lights + " light records");

            var rng = new Rng(17);
            var baseHash = new ulong[chunks.Count];
            for (int i = 0; i < chunks.Count; i++) baseHash[i] = Hash(chunks[i]);

            // Order: records and lights shuffled.
            int orderOk = 0;
            for (int i = 0; i < chunks.Count; i++)
            {
                bool same = true;
                for (int t = 0; t < 5; t++)
                {
                    var rs = new List<SceneRenderer>(chunks[i].Renderers);
                    var ls = new List<LightRecord>(chunks[i].Lights);
                    rng.Shuffle(rs);
                    rng.Shuffle(ls);
                    same &= Hash(chunks[i], "Christmas", rs, ls) == baseHash[i];
                }
                if (same) orderOk++;
            }
            r.Check(orderOk == chunks.Count, "hash order independence", orderOk + " of " + chunks.Count + " chunks unchanged under 5 shuffles of their renderers and lights");

            // Rounding: noise on every bound that sits clear of a 5 cm boundary is absorbed.
            int clearOk = 0;
            for (int i = 0; i < chunks.Count; i++)
            {
                var rs = new List<SceneRenderer>();
                foreach (var s in chunks[i].Renderers)
                {
                    var n = s.Clone();
                    n.Min = Jiggle(n.Min, rng, 4, true);
                    n.Max = Jiggle(n.Max, rng, 4, true);
                    rs.Add(n);
                }
                if (Hash(chunks[i], "Christmas", rs) == baseHash[i]) clearOk++;
            }
            r.Check(clearOk == chunks.Count, "hash rounding absorbs noise", clearOk + " of " + chunks.Count + " chunks unchanged with up to 4 float ulps of noise on every bound clear of a rounding boundary");

            // The same noise on every bound, boundaries or not: how often a chunk's hash flips.
            foreach (int ulps in new[] { 1, 4, 16 })
            {
                int changed = 0;
                double predicted = 0, meanUlps = ulps * (ulps + 1.0) / (2 * ulps + 1);   // E|u| for u uniform on -ulps..ulps
                for (int i = 0; i < chunks.Count; i++)
                {
                    var rs = new List<SceneRenderer>();
                    double stay = 1;
                    foreach (var s in chunks[i].Renderers)
                    {
                        var n = s.Clone();
                        n.Min = Jiggle(n.Min, rng, ulps, false);
                        n.Max = Jiggle(n.Max, rng, ulps, false);
                        rs.Add(n);
                        foreach (float v in new[] { s.Min.X, s.Min.Y, s.Min.Z, s.Max.X, s.Max.Y, s.Max.Z })
                            stay *= 1 - Math.Min(1, meanUlps * Ulp(v) / ChunkHash.PositionStep);
                    }
                    predicted += 1 - stay;
                    if (Hash(chunks[i], "Christmas", rs) != baseHash[i]) changed++;
                }
                r.Warn("hash rounding at boundaries", "up to " + ulps + " ulp" + (ulps > 1 ? "s" : "") + " of noise on every bound: " + changed + " of " + chunks.Count +
                    " chunks (" + (100.0 * changed / chunks.Count).ToString("F1") + "%) change; " + (100 * predicted / chunks.Count).ToString("F1") + "% expected (a value flips with odds E|noise| / 5 cm)");
            }

            // A real move: one renderer per chunk moved by a full step always changes it; a smaller move usually does.
            int moveFull = 0, moveSmall = 0, movable = 0;
            for (int i = 0; i < chunks.Count; i++)
            {
                if (chunks[i].Renderers.Count == 0) continue;
                movable++;
                int k = rng.Int(chunks[i].Renderers.Count);
                foreach (double d in new[] { ChunkHash.PositionStep, 0.02 })
                {
                    var rs = new List<SceneRenderer>(chunks[i].Renderers);
                    var n = rs[k].Clone();
                    n.Min = new Vec3(n.Min.X + (float)d, n.Min.Y, n.Min.Z);
                    n.Max = new Vec3(n.Max.X + (float)d, n.Max.Y, n.Max.Z);
                    rs[k] = n;
                    if (Hash(chunks[i], "Christmas", rs) != baseHash[i])
                    {
                        if (d >= ChunkHash.PositionStep) moveFull++;
                        else moveSmall++;
                    }
                }
            }
            r.Check(moveFull == movable, "hash sees a real move", "one renderer moved 5 cm along x: " + moveFull + " of " + movable + " chunks change (moved 2 cm: " + moveSmall + ")");

            // Materials and active state: every renderer's material swapped and active flag flipped.
            int matOk = 0, cellRename = 0;
            for (int i = 0; i < chunks.Count; i++)
            {
                var rs = new List<SceneRenderer>();
                foreach (var s in chunks[i].Renderers)
                {
                    var n = s.Clone();
                    n.Material = s.Material + "_Night";
                    n.Active = !s.Active;
                    rs.Add(n);
                }
                if (Hash(chunks[i], "Christmas", rs) == baseHash[i]) matOk++;
                if (chunks[i].Renderers.Count == 0) continue;
                // A Mesh Combine Studio cell object is named after its material: renaming the material renames the object.
                var rc = new List<SceneRenderer>(chunks[i].Renderers);
                var cell = rc[0].Clone();
                cell.Path = cell.Path + "_Renamed";
                rc[0] = cell;
                if (Hash(chunks[i], "Christmas", rc) != baseHash[i]) cellRename++;
            }
            r.Check(matOk == chunks.Count, "materials and active state excluded", matOk + " of " + chunks.Count +
                " chunks unchanged with every material swapped and every active flag flipped (the record type has no field for either)");
            r.Check(cellRename == movable, "object names included", "a renamed object (as an MCS cell whose material was renamed) changes " + cellRename + " of " + movable + " chunks");

            int holiday = 0;
            for (int i = 0; i < chunks.Count; i++)
                if (Hash(chunks[i], "None") != baseHash[i]) holiday++;
            r.Check(holiday == chunks.Count, "holiday included", "Christmas against None: " + holiday + " of " + chunks.Count + " chunks differ");

            // Each geometry field, one record per chunk.
            string[] fields = { "vertex count", "sub-mesh count", "layer", "mesh name", "path", "a duplicate record", "a removed record", "light intensity +0.01", "light colour", "light range" };
            var fieldHits = new int[fields.Length];
            int withLights = 0;
            for (int i = 0; i < chunks.Count; i++)
            {
                var c = chunks[i];
                if (c.Renderers.Count == 0) continue;
                int k = rng.Int(c.Renderers.Count);
                for (int f = 0; f < 7; f++)
                {
                    var rs = new List<SceneRenderer>(c.Renderers);
                    var n = rs[k].Clone();
                    switch (f)
                    {
                        case 0: n.VertexCount++; break;
                        case 1: n.SubMeshCount++; break;
                        case 2: n.Layer ^= 1; break;
                        case 3: n.Mesh += "x"; break;
                        case 4: n.Path = "x" + n.Path; break;
                    }
                    if (f == 5) rs.Add(n);
                    else if (f == 6) rs.RemoveAt(k);
                    else rs[k] = n;
                    if (Hash(c, "Christmas", rs) != baseHash[i]) fieldHits[f]++;
                }
                if (c.Lights.Count == 0) continue;
                withLights++;
                for (int f = 7; f < 10; f++)
                {
                    var ls = new List<LightRecord>(c.Lights);
                    var l = ls[0];
                    if (f == 7) l.Intensity += 0.01f;
                    else if (f == 8) l.Color = new Vec3(l.Color.X, l.Color.Y - 0.05f, l.Color.Z);
                    else l.Range += 0.5f;
                    ls[0] = l;
                    if (Hash(c, "Christmas", null, ls) != baseHash[i]) fieldHits[f]++;
                }
            }
            var detail = new System.Text.StringBuilder();
            bool allFields = true;
            for (int f = 0; f < fields.Length; f++)
            {
                int of = f < 7 ? movable : withLights;
                allFields &= fieldHits[f] == of;
                detail.Append(f > 0 ? ", " : "").Append(fields[f]).Append(' ').Append(fieldHits[f]).Append('/').Append(of);
            }
            r.Check(allFields, "a changed vertex count (and every other hashed field) changes it", detail.ToString());

            var all = Fnv64.Start;
            foreach (ulong h in baseHash) all.Long((long)h);
            r.Info("hash digest", all.Value.ToString("x16") + " over every chunk (identical across runtimes means the hash is runtime-independent)");
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct FloatBits
        {
            [FieldOffset(0)] public float F;
            [FieldOffset(0)] public int I;
        }

        private static float Step(float v, int ulps)
        {
            var b = new FloatBits { F = v };
            b.I += v >= 0 ? ulps : -ulps;   // away from or toward zero by |ulps|
            return b.F;
        }

        private static double Ulp(float v) => Math.Abs((double)Step(v, 1) - v);

        /// <summary>Up to maxUlps float steps up or down. With clearOnly, values within that reach of a rounding boundary stay.</summary>
        private static Vec3 Jiggle(Vec3 v, Rng rng, int maxUlps, bool clearOnly)
        {
            float J(float x)
            {
                int u = rng.Int(2 * maxUlps + 1) - maxUlps;
                if (clearOnly)
                {
                    double q = x / ChunkHash.PositionStep, frac = q - Math.Floor(q + 0.5);   // -0.5 to 0.5 from the nearest grid point
                    if ((0.5 - Math.Abs(frac)) * ChunkHash.PositionStep <= 2 * maxUlps * Ulp(x)) return x;
                }
                return Step(x, u);
            }
            return new Vec3(J(v.X), J(v.Y), J(v.Z));
        }

        /// <summary>tiles_all.jsonl: one record a line with the GameObject, layer, active flag, world bounds (to 0.1 m),
        /// mesh name and the path leaf first. Vertex and sub-mesh counts aren't in the scan, so they're made up from the
        /// mesh name; the bounds get a fixed sub-decimetre offset each, so their fractions are spread as real ones are.</summary>
        private static List<SceneChunk> FromScan(string path)
        {
            var byFile = new SortedDictionary<string, SceneChunk>(StringComparer.Ordinal);
            var rng = new Rng(23);
            foreach (string line in File.ReadLines(path))
            {
                if (line.Length == 0) continue;
                var o = MiniJson.Parse(line) as Dictionary<string, object>;
                if (o == null || !(o["aabb"] is List<object> box) || !(o["mesh"] is string mesh)) continue;
                string f = (string)o["f"];
                if (!byFile.TryGetValue(f, out var c)) byFile[f] = c = new SceneChunk { Name = f };
                var parts = (List<object>)o["path"];
                var names = new string[parts.Count];
                for (int i = 0; i < parts.Count; i++) names[parts.Count - 1 - i] = (string)parts[i];
                var mh = Fnv64.Start;
                mh.Str(mesh);
                var lh = Fnv64.Start;
                lh.Str((string)o["layer"]);
                c.Renderers.Add(new SceneRenderer
                {
                    Path = string.Join("/", names),
                    Mesh = mesh,
                    Material = "M_" + mesh,
                    VertexCount = 24 + (int)(mh.Value % 4000),
                    SubMeshCount = 1 + (int)((mh.Value >> 32) % 3),
                    Layer = (int)(lh.Value % 32),
                    Active = o["act"] is bool act && act,
                    Min = Corner((List<object>)box[0], rng),
                    Max = Corner((List<object>)box[1], rng),
                });
            }
            var list = new List<SceneChunk>(byFile.Values);
            AddLights(list, rng);
            return list;
        }

        private static Vec3 Corner(List<object> p, Rng rng) =>
            new Vec3((float)((double)p[0] + rng.Range(-0.05, 0.05)), (float)((double)p[1] + rng.Range(-0.05, 0.05)), (float)((double)p[2] + rng.Range(-0.05, 0.05)));

        private static List<SceneChunk> Synthetic()
        {
            var rng = new Rng(29);
            var list = new List<SceneChunk>();
            string[] meshes = { "Fence_01", "House_A", "Tree_Oak", "Lamp", "Road_Straight", "Rock_02", "Bench", "Sign" };
            for (int c = 0; c < 200; c++)
            {
                var ch = new SceneChunk { Name = "Chunk_" + c };
                double cx = rng.Range(-1500, 1500), cz = rng.Range(-1500, 1500);
                int n = 5 + rng.Int(295);
                for (int i = 0; i < n; i++)
                {
                    string mesh = meshes[rng.Int(meshes.Length)];
                    double x = cx + rng.Range(0, 100), y = rng.Range(0, 120), z = cz + rng.Range(0, 100), sx = rng.Range(0.5, 30), sy = rng.Range(0.5, 20), sz = rng.Range(0.5, 30);
                    ch.Renderers.Add(new SceneRenderer
                    {
                        Path = "World/Group_" + rng.Int(6) + "/" + mesh + "_" + rng.Int(40),
                        Mesh = mesh,
                        Material = "M_" + mesh,
                        VertexCount = 24 + rng.Int(4000),
                        SubMeshCount = 1 + rng.Int(3),
                        Layer = rng.Int(32),
                        Active = rng.Uniform() < 0.8,
                        Min = new Vec3((float)x, (float)y, (float)z),
                        Max = new Vec3((float)(x + sx), (float)(y + sy), (float)(z + sz)),
                    });
                }
                list.Add(ch);
            }
            AddLights(list, rng);
            return list;
        }

        private static void AddLights(List<SceneChunk> chunks, Rng rng)
        {
            foreach (var c in chunks)
            {
                if (c.Renderers.Count == 0) continue;
                int n = rng.Int(5);
                for (int i = 0; i < n; i++)
                {
                    var at = c.Renderers[rng.Int(c.Renderers.Count)].Max;
                    c.Lights.Add(new LightRecord(c.Name + "/Light_" + i, 2, 10f, 30f, new Vec3(1f, 0.9f, 0.7f), 1.5f, new Vec3(at.X, at.Y + 1f, at.Z)));
                }
            }
        }
    }
}
