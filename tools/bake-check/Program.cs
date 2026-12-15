using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace GraphicsOverhaul.Bake.Check
{
    /// <summary>
    /// The no-launch checks of r7-bake.md section 5, steps 2 and 3: the chunk format's round trip, determinism, refusals and
    /// size, and the chunk hash as a unit. Prints PASS, FAIL, INFO and WARN lines; exits 1 on any FAIL. Nothing is written
    /// outside a temporary folder, which is deleted.
    ///   dotnet run -c Release [-- --scan path/to/tiles_all.jsonl]     (or the net472 build under mono)
    /// </summary>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            string scan = null;
            int rays = 48;
            for (int i = 0; i + 1 < args.Length; i++)
            {
                if (args[i] == "--scan") scan = args[i + 1];
                if (args[i] == "--rays") rays = int.Parse(args[i + 1]);
            }
            Console.WriteLine("bake-check on " + RuntimeInformation.FrameworkDescription);
            var r = new Report();
            var sw = Stopwatch.StartNew();
            var scene = new Scene(7);
            var lattice = scene.Lattice();
            var analytic = Volumes.Analytic(lattice);
            FormatChecks.RoundTrip(r, analytic);
            FormatChecks.Shuffled(r, analytic);
            FormatChecks.Refusals(r, analytic);
            FormatChecks.Size(r, scene, lattice, analytic, rays);
            HashChecks.Run(r, scan);
            Console.WriteLine(r.Passed + " passed, " + r.Failed + " failed (" + sw.Elapsed.TotalSeconds.ToString("F1") + " s)");
            return r.Failed == 0 ? 0 : 1;
        }
    }

    internal sealed class Report
    {
        public int Passed, Failed;

        public void Check(bool ok, string name, string detail)
        {
            if (ok) Passed++;
            else Failed++;
            Console.WriteLine((ok ? "PASS " : "FAIL ") + name + ": " + detail);
        }

        public void Info(string name, string detail) => Console.WriteLine("INFO " + name + ": " + detail);
        public void Warn(string name, string detail) => Console.WriteLine("WARN " + name + ": " + detail);
    }

    internal static class FormatChecks
    {
        private const string Version12 = "STANDALONEWINDOWS64_1.2.0.0-e212af2372d", Guid12 = "b4651e93f0884a47ae3de4cda20a7d5c";

        private static ChunkInfo InfoFor((int X, int Z) c)
        {
            var h = Fnv64.Start;
            h.Int(c.X);
            h.Int(c.Z);
            return new ChunkInfo
            {
                Signature = h.Value,
                Neighbours = new[] { h.Value * 3 + 1, 0x1111UL + (ulong)(c.X & 3), 0x2222UL + (ulong)(c.Z & 3) },
                Holiday = "Christmas",
                Settings = 0x5EEDUL,
            };
        }

        private static string SceneName((int X, int Z) c) => "Chunk_" + c.X + "_" + c.Z;

        private sealed class Written
        {
            public (int X, int Z) Chunk;
            public byte[] Key, File;
            public WriteStats Stats;
            public List<BrickInput> Inputs;
        }

        private static List<Written> WriteAll(Volume v)
        {
            var all = new List<Written>();
            foreach (var kv in v.ByChunk(Scene.Spacing))
            {
                var inputs = new List<BrickInput>();
                foreach (var c in kv.Value) inputs.Add(v.Input(c));
                var info = InfoFor(kv.Key);
                var st = new WriteStats();
                all.Add(new Written { Chunk = kv.Key, Key = ChunkFile.Key(info), File = ChunkFile.Write(info, inputs, st), Stats = st, Inputs = inputs });
            }
            return all;
        }

        /// <summary>Every value within half a quantisation step, after a trip through files on disk and the manifest.</summary>
        public static void RoundTrip(Report r, Volume v)
        {
            string dir = Path.Combine(Path.GetTempPath(), "bake-check-" + Process.GetCurrentProcess().Id);
            try
            {
                Directory.CreateDirectory(Path.Combine(dir, "data"));
                var m = new Manifest { Materials = 1 };
                var build = new ManifestBuild { Version = Version12, Guid = Guid12, Holiday = "Christmas" };
                m.Builds.Add(build);
                int clipped = 0;
                var written = WriteAll(v);
                foreach (var w in written)
                {
                    string hex = ChunkFile.Hex(w.Key);
                    File.WriteAllBytes(Path.Combine(dir, "data", hex + ChunkFile.Extension), w.File);
                    build.Scenes[SceneName(w.Chunk)] = hex;
                    m.Files[hex] = new FileCounts(w.Stats.Bricks, w.Stats.Probes);
                    clipped += w.Stats.Clipped;
                }
                File.WriteAllText(Path.Combine(dir, Manifest.FileName), m.ToJson());

                // Back as the game would: the manifest, its build by GUID, each scene's file by its key.
                bool parsed = Manifest.TryParse(File.ReadAllText(Path.Combine(dir, Manifest.FileName)), out var m2, out string merr);
                r.Check(parsed && m2.ToJson() == m.ToJson(), "manifest round trip", parsed ? "parsed, re-serialises identically" : merr);
                var b2 = parsed ? m2.FindBuild(Guid12.ToUpperInvariant()) : null;
                r.Check(b2 != null && b2.Scenes.Count == written.Count, "manifest build lookup", b2 == null ? "build not found" : "GUID found, " + b2.Scenes.Count + " scenes");
                if (b2 == null) return;

                double maxLevel = 0, maxRatio = 0;
                var lumaErr = new double[2];   // worst |E'(n) - E(n)| / Y0 for probes at 10% and 50% of their brick's scale or more
                var rgbErr = new double[2];
                long values = 0, probes = 0, invalid = 0, countMismatch = 0, readFail = 0, flagsBad = 0, scaleBad = 0;
                foreach (var kv in b2.Scenes)
                {
                    byte[] bytes = File.ReadAllBytes(Path.Combine(dir, "data", kv.Value + ChunkFile.Extension));
                    if (!ChunkFile.TryRead(bytes, Manifest.ParseKey(kv.Value), out var chunk, out string err))
                    {
                        readFail++;
                        r.Info("read", kv.Key + ": " + err);
                        continue;
                    }
                    var counts = m2.Files[kv.Value];
                    if (counts.Bricks != chunk.Bricks.Length || counts.Probes != chunk.ProbeCount) countMismatch++;
                    foreach (var b in chunk.Bricks)
                    {
                        var dense = v.Bricks[b.Coord];
                        if (dense.Occ != b.Occupancy) countMismatch++;
                        for (int l = 0; l < v.Layers.Length; l++)
                        {
                            float max = 0f;
                            foreach (var p in dense.L[l]) max = Math.Max(max, p.Y0);
                            float s = b.Scale(l);
                            if (s < max || (max > 1e-4f && s > max * (1 + 1.0 / 1024))) scaleBad++;
                        }
                        for (int p = 0; p < b.Count; p++)
                        {
                            int bit = b.Bit(p);
                            probes++;
                            var f = b.FlagsOf(p);
                            if (!f.Valid) invalid++;
                            if (f.Valid != dense.Flags[bit].Valid || f.Octants != dense.Flags[bit].Octants) flagsBad++;
                            for (int l = 0; l < v.Layers.Length; l++)
                            {
                                var want = dense.L[l][bit];
                                var desc = v.Layers[l];
                                float s = b.Scale(l), got = b.Level(l, p);
                                double e = 0;
                                if (s > 0)
                                    e = desc.Scale == ScaleType.Sqrt
                                        ? Math.Abs(Math.Sqrt(Math.Max(0, want.Y0) / s) - Math.Sqrt(got / s)) * 255
                                        : Math.Abs(Math.Max(0, want.Y0) / s - got / s) * 255;
                                maxLevel = Math.Max(maxLevel, e);
                                values++;
                                if (want.Y0 <= 0) continue;
                                int comps = desc.Encoding == LayerEncoding.YL1Chroma ? 5 : 3;
                                for (int c = 0; c < comps; c++)
                                {
                                    double wr = (c == 0 ? want.Y1.X : c == 1 ? want.Y1.Y : c == 2 ? want.Y1.Z : c == 3 ? want.Co : want.Cg) / (double)want.Y0;
                                    maxRatio = Math.Max(maxRatio, Math.Abs(wr - b.Ratio(l, p, c)) * 127 / ProbeCodec.RatioRange(c));
                                    values++;
                                }
                                if (want.Y0 >= 0.1 * s && desc.Encoding == LayerEncoding.YL1Chroma)
                                {
                                    // The irradiance E(n) = c0 + c1.n along the 6 axes, luma and per channel, against Y0.
                                    var dec = b.Decode(l, p);
                                    want.ToRgb(out float r0, out float g0, out float b0, out var r1, out var g1, out var b1);
                                    dec.ToRgb(out float r0d, out float g0d, out float b0d, out var r1d, out var g1d, out var b1d);
                                    int band = want.Y0 >= 0.5 * s ? 1 : 0;
                                    for (int a = 0; a < 6; a++)
                                    {
                                        float sg = a < 3 ? 1 : -1;
                                        double luma = Math.Abs(dec.Y0 - want.Y0 + sg * (Axis(dec.Y1, a) - Axis(want.Y1, a))) / want.Y0;
                                        double rgb = Math.Max(Math.Abs(r0d - r0 + sg * (Axis(r1d, a) - Axis(r1, a))),
                                            Math.Max(Math.Abs(g0d - g0 + sg * (Axis(g1d, a) - Axis(g1, a))), Math.Abs(b0d - b0 + sg * (Axis(b1d, a) - Axis(b1, a)))))
                                            / Math.Max(Math.Abs(r0), Math.Max(Math.Abs(g0), Math.Abs(b0)));
                                        for (int q = 0; q <= band; q++)
                                        {
                                            lumaErr[q] = Math.Max(lumaErr[q], luma);
                                            rgbErr[q] = Math.Max(rgbErr[q], rgb);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                const double Half = 0.5 + 1e-3;   // half a step, and float rounding in the decode
                r.Check(readFail == 0 && countMismatch == 0, "restore counts", written.Count + " files read through the manifest, bricks and probes match its counts and the volume's occupancy");
                r.Check(maxLevel <= Half && maxRatio <= Half && clipped == 0 && scaleBad == 0, "round trip within half a step",
                    values + " values over " + probes + " probes x " + v.Layers.Length + " layers: worst Y0 " + maxLevel.ToString("F4") +
                    " step, worst ratio " + maxRatio.ToString("F4") + " step (half = 0.5); " + clipped + " clipped; scales tight in every brick");
                r.Check(flagsBad == 0 && invalid > 0, "flags round trip", invalid + " invalid probes scattered (" + (100.0 * invalid / probes).ToString("F1") + "%), every valid bit and octant mask back intact");
                r.Info("decoded accuracy", "irradiance E(n) = c0 + c1.n on the 6 axes, worst error against Y0 (luma) and against the brightest channel's c0 (per channel): probes at 50% of their brick's scale or more, luma " +
                    (100 * lumaErr[1]).ToString("F2") + "%, per channel " + (100 * rgbErr[1]).ToString("F2") + "%; at 10% or more, luma " + (100 * lumaErr[0]).ToString("F2") +
                    "%, per channel " + (100 * rgbErr[0]).ToString("F2") + "% (the analytic L1 ratios reach 1.85, the chroma ratios 1.9 and 0.95)");
            }
            finally
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }

        private static float Axis(Vec3 v, int a) => a % 3 == 0 ? v.X : a % 3 == 1 ? v.Y : v.Z;

        /// <summary>Brick order and neighbour order don't change a byte or the key; the key follows the inputs.</summary>
        public static void Shuffled(Report r, Volume v)
        {
            var biggest = default((int, int));
            int most = -1;
            foreach (var kv in v.ByChunk(Scene.Spacing))
                if (kv.Value.Count > most) { most = kv.Value.Count; biggest = kv.Key; }
            var inputs = new List<BrickInput>();
            foreach (var c in v.ByChunk(Scene.Spacing)[biggest]) inputs.Add(v.Input(c));
            var info = InfoFor(biggest);
            byte[] a = ChunkFile.Write(info, inputs);
            var rng = new Rng(99);
            bool same = true, sameKey = true;
            for (int t = 0; t < 8; t++)
            {
                var shuffled = new List<BrickInput>(inputs);
                rng.Shuffle(shuffled);
                var n = new List<ulong>(info.Neighbours);
                rng.Shuffle(n);
                var info2 = InfoFor(biggest);
                info2.Neighbours = n.ToArray();
                byte[] b = ChunkFile.Write(info2, shuffled);
                same &= Equal(a, b);
                sameKey &= Equal(ChunkFile.Key(info), ChunkFile.Key(info2));
            }
            r.Check(same && sameKey, "shuffled order", "chunk " + SceneName(biggest) + " (" + inputs.Count + " bricks) written in 8 shuffled brick and neighbour orders: identical bytes and key");

            ChunkFile.TryRead(a, null, out var chunk, out _);
            bool keyMatches = chunk != null && Equal(chunk.Key, ChunkFile.Key(info));
            var k = ChunkFile.Key(info);
            var hol = InfoFor(biggest); hol.Holiday = "None";
            var set = InfoFor(biggest); set.Settings++;
            var nb = InfoFor(biggest); nb.Neighbours = new[] { nb.Neighbours[0], nb.Neighbours[1] };
            var sig = InfoFor(biggest); sig.Signature ^= 1;
            var sp = InfoFor(biggest); sp.Spacing = 4f;
            bool differ = !Equal(k, ChunkFile.Key(hol)) && !Equal(k, ChunkFile.Key(set)) && !Equal(k, ChunkFile.Key(nb)) && !Equal(k, ChunkFile.Key(sig)) && !Equal(k, ChunkFile.Key(sp));
            r.Check(keyMatches && differ, "key follows the inputs", "the key read back equals Key(info); the holiday, settings hash, a neighbour, the own signature and the spacing each change it");
        }

        public static void Refusals(Report r, Volume v)
        {
            var byChunk = v.ByChunk(Scene.Spacing);
            (int, int) chunkId = default;
            int most = -1;
            foreach (var kv in byChunk)
                if (kv.Value.Count > most) { most = kv.Value.Count; chunkId = kv.Key; }
            var inputs = new List<BrickInput>();
            foreach (var c in byChunk[chunkId]) inputs.Add(v.Input(c));
            var info = InfoFor(chunkId);
            byte[] good = ChunkFile.Write(info, inputs);
            byte[] key = ChunkFile.Key(info);
            byte[] goodBody = ChunkFile.BodyOf(good);
            int threw = 0;

            bool Refused(byte[] file, byte[] expect, out string err)
            {
                try
                {
                    bool ok = ChunkFile.TryRead(file, expect, out _, out err);
                    return !ok;
                }
                catch (Exception e)
                {
                    threw++;
                    err = "THREW " + e.GetType().Name;
                    return false;
                }
            }

            bool okGood = !Refused(good, key, out string e0);
            r.Check(okGood, "reader accepts the good file", okGood ? "with its key" : e0);

            var wrongModel = InfoFor(chunkId);
            wrongModel.Model = BakeFormat.Model + 1;
            bool refModel = Refused(ChunkFile.Write(wrongModel, inputs), null, out string e1);
            r.Check(refModel && e1.Contains("model"), "wrong model refused (chunk)", e1);

            var mm = new Manifest { Model = BakeFormat.Model + 1 };
            bool mRef = !Manifest.TryParse(mm.ToJson(), out _, out string e2);
            var mf = new Manifest { Format = BakeFormat.Format + 1 };
            bool fRef = !Manifest.TryParse(mf.ToJson(), out _, out string e3);
            bool gRef = !Manifest.TryParse("{\"format\": 1, \"model\": ", out _, out string e4);
            r.Check(mRef && fRef && gRef, "wrong model refused (manifest)", e2 + "; " + e3 + "; truncated JSON: " + e4);

            // Every cut in the first and last 96 bytes, and 400 more spread over the file.
            var cuts = new SortedSet<int>();
            for (int i = 0; i < Math.Min(96, good.Length); i++) cuts.Add(i);
            for (int i = Math.Max(0, good.Length - 96); i < good.Length; i++) cuts.Add(i);
            for (int i = 0; i < 400; i++) cuts.Add((int)((long)good.Length * i / 400));
            int truncRefused = 0, truncSame = 0, truncChanged = 0, shortestSame = int.MaxValue;
            foreach (int n in cuts)
            {
                var t = new byte[n];
                Array.Copy(good, t, n);
                if (Refused(t, key, out _)) truncRefused++;
                else if (Equal(ChunkFile.BodyOf(t), goodBody)) { truncSame++; shortestSame = Math.Min(shortestSame, n); }
                else truncChanged++;
            }
            r.Check(truncChanged == 0, "truncated files refused", cuts.Count + " cut lengths of a " + good.Length + " B file: " + truncRefused + " refused, " + truncSame +
                " accepted with byte-identical content" + (truncSame > 0 ? " (the shortest drops " + (good.Length - shortestSame) + " B: Deflate's end, after the last data bit)" : "") + ", " + truncChanged + " accepted with changed content");

            // Single bit flips anywhere. A flip in Deflate's padding after the last block leaves the content intact.
            var rng = new Rng(5);
            int flips = 3000, refused = 0, sameContent = 0, changedAccepted = 0;
            for (int t = 0; t < flips; t++)
            {
                var f = (byte[])good.Clone();
                f[rng.Int(f.Length)] ^= (byte)(1 << rng.Int(8));
                if (Refused(f, key, out _)) refused++;
                else if (Equal(ChunkFile.BodyOf(f), goodBody)) sameContent++;
                else changedAccepted++;
            }
            r.Check(changedAccepted == 0, "tampered files refused", flips + " single-bit flips: " + refused + " refused, " + sameContent + " accepted with byte-identical content (padding bits), " + changedAccepted + " accepted with changed content");

            // A data byte changed and re-deflated, checksum left alone; then a dependency changed with the checksum redone.
            var body = (byte[])goodBody.Clone();
            body[body.Length - 40] ^= 0x10;
            bool csRef = Refused(Deflated(body), key, out string e5);
            var forged = (byte[])goodBody.Clone();
            forged[10] ^= 0x01;   // inside the layer table or the signature: covered by the key
            Rechecksum(forged);
            bool keyRef = Refused(Deflated(forged), key, out string e6);
            bool otherKeyRef = Refused(good, ChunkFile.Key(InfoFor((99, 99))), out string e7);
            r.Check(csRef && keyRef && otherKeyRef, "edited content refused", "data byte without a new checksum: " + e5 + "; forged header with a valid checksum: " + e6 + "; another chunk's key: " + e7.Substring(0, Math.Min(e7.Length, 40)) + "...");

            var noise = new byte[2048];
            for (int i = 0; i < noise.Length; i++) noise[i] = (byte)rng.Next();
            var magicNoise = (byte[])noise.Clone();
            magicNoise[0] = (byte)'G'; magicNoise[1] = (byte)'O'; magicNoise[2] = (byte)'B'; magicNoise[3] = (byte)'K'; magicNoise[4] = 1; magicNoise[5] = 0;
            var fmt2 = (byte[])good.Clone();
            fmt2[4] = 2;
            bool junk = Refused(null, null, out _) & Refused(new byte[0], null, out _) & Refused(noise, null, out _) & Refused(magicNoise, null, out string e8) & Refused(fmt2, null, out string e9);
            r.Check(junk, "junk refused", "null, empty, random bytes, random bytes behind the magic (" + e8 + "), format 2 (" + e9 + ")");
            r.Check(threw == 0, "reader never throws", threw + " exceptions escaped TryRead over every refusal above");
        }

        /// <summary>Bytes per probe after Deflate, on the traced stand-in (the estimate), the analytic volume (smooth, the
        /// low end) and random data (incompressible, the high end); and the payload layouts compared.</summary>
        public static void Size(Report r, Scene scene, List<(int I, int J, int K)> lattice, Volume analytic, int rays)
        {
            var sw = Stopwatch.StartNew();
            var traced = Volumes.Traced(scene, lattice, rays, out int invalid);
            double secs = sw.Elapsed.TotalSeconds;
            int probes = traced.ProbeCount, bricks = traced.Bricks.Count;
            r.Info("stand-in", lattice.Count + " probes in " + bricks + " bricks (" + ((double)probes / bricks).ToString("F1") +
                " a brick; r7's island scan: 32.8), " + traced.ByChunk(Scene.Spacing).Count + " chunk files, " + scene.Boxes.Count + " boxes, " + invalid +
                " probes left invalid (" + (100.0 * invalid / probes).ToString("F1") + "%), " + rays + " rays a probe, traced in " + secs.ToString("F1") + " s");

            var random = RandomLike(analytic);
            Measure(r, "traced stand-in", traced);
            Measure(r, "traced, invalid probes zeroed", Volumes.InvalidZeroed(traced));
            Measure(r, "analytic (smooth)", analytic);
            Measure(r, "random (incompressible)", random);
        }

        /// <summary>Over the 16 chunks wholly inside the stand-in (the edge chunks hold slivers of bricks).</summary>
        private static void Measure(Report r, string name, Volume v)
        {
            long file = 0, body = 0, probes = 0, bricks = 0, files = 0, clipped = 0;
            long planar = 0, delta = 0, interleaved = 0, perLayer = 0, spatial = 0;
            var written = WriteAll(v);
            List<byte> digest = new List<byte>(), fileDigest = new List<byte>();
            foreach (var w in written)
            {
                if (w.Chunk.X < -2 || w.Chunk.X > 1 || w.Chunk.Z < -2 || w.Chunk.Z > 1) continue;
                file += w.Stats.FileBytes;
                body += w.Stats.BodyBytes;
                probes += w.Stats.Probes;
                bricks += w.Stats.Bricks;
                clipped += w.Stats.Clipped;
                files++;
                digest.AddRange(Sha(ChunkFile.BodyOf(w.File)));
                fileDigest.AddRange(Sha(w.File));
                ChunkFile.TryRead(w.File, null, out var chunk, out _);
                planar += DeflatedLength(Payload(chunk, 0));
                delta += DeflatedLength(Payload(chunk, 1));
                interleaved += DeflatedLength(Payload(chunk, 2));
                perLayer += DeflatedLength(Payload(chunk, 3));
                spatial += DeflatedLength(Payload(chunk, 4));
            }
            double p = probes;
            int raw = ProbeCodec.FlagBytes;
            foreach (var d in v.Layers) raw += d.BytesPerProbe;
            r.Info("size, " + name, (file / p).ToString("F1") + " B a probe after Deflate (" + raw + " raw; body " + (body / p).ToString("F1") +
                " B a probe with the brick table and header; ratio " + ((double)file / body).ToString("F2") + "), " + files + " files, " +
                (file / (double)files / 1024).ToString("F1") + " KB a file, " + clipped + " clipped");
            r.Info("size, " + name + ", island", "445,755 probes (layout B) x " + (file / p).ToString("F1") + " B = " + (445755 * file / p / 1e6).ToString("F1") + " MB");
            r.Info("digests, " + name, "content " + Hex(Sha(digest.ToArray())).Substring(0, 16) + ", files " + Hex(Sha(fileDigest.ToArray())).Substring(0, 16) +
                " (the content must match across runtimes; the files match only under the same zlib)");
            r.Info("payload layouts, " + name, "Deflate of the payload alone, B a probe: planes per byte position (the format) " + (planar / p).ToString("F1") +
                    ", the same planes delta-coded " + (delta / p).ToString("F1") + ", per probe interleaved " + (interleaved / p).ToString("F1") +
                    ", layer-major with each layer's bytes per probe " + (perLayer / p).ToString("F1") + ", planes with a spatial predictor " + (spatial / p).ToString("F1"));
        }

        /// <summary>The chunk's payload in one of four layouts: 0 the format's planes, 1 the planes delta-coded (each byte
        /// minus the one before it in its plane), 2 every probe's bytes together, 3 layer by layer with each probe's bytes
        /// together.</summary>
        private static byte[] Payload(ChunkData c, int layout)
        {
            var ms = new MemoryStream();
            var layers = c.Info.Layers;
            if (layout == 2)
            {
                foreach (var b in c.Bricks)
                    for (int p = 0; p < b.Count; p++)
                    {
                        ms.Write(b.Flags, 2 * p, 2);
                        for (int l = 0; l < layers.Length; l++) ms.Write(b.Data[l], p * layers[l].BytesPerProbe, layers[l].BytesPerProbe);
                    }
                return ms.ToArray();
            }
            if (layout == 3)
            {
                foreach (var b in c.Bricks) ms.Write(b.Flags, 0, b.Flags.Length);
                for (int l = 0; l < layers.Length; l++)
                    foreach (var b in c.Bricks) ms.Write(b.Data[l], 0, b.Data[l].Length);
                return ms.ToArray();
            }
            var planes = new List<byte[]>();
            for (int k = 0; k < 2; k++)
            {
                var pl = new List<byte>();
                foreach (var b in c.Bricks)
                    for (int p = 0; p < b.Count; p++) pl.Add(b.Flags[2 * p + k]);
                planes.Add(pl.ToArray());
            }
            for (int l = 0; l < layers.Length; l++)
                for (int k = 0; k < layers[l].BytesPerProbe; k++)
                {
                    var pl = new List<byte>();
                    foreach (var b in c.Bricks)
                    {
                        // Layout 4: each byte minus its -x neighbour's in the brick, else -y's, else -z's (when occupied).
                        var at = new int[BakeFormat.BrickProbes];
                        for (int p = 0; p < b.Count; p++) at[b.Bit(p)] = p + 1;
                        for (int p = 0; p < b.Count; p++)
                        {
                            byte val = b.Data[l][p * layers[l].BytesPerProbe + k];
                            if (layout == 4)
                            {
                                int bit = b.Bit(p), nb = (bit & 3) > 0 && at[bit - 1] > 0 ? bit - 1 : ((bit >> 2) & 3) > 0 && at[bit - 4] > 0 ? bit - 4 : (bit >> 4) > 0 && at[bit - 16] > 0 ? bit - 16 : -1;
                                if (nb >= 0) val = (byte)(val - b.Data[l][(at[nb] - 1) * layers[l].BytesPerProbe + k]);
                            }
                            pl.Add(val);
                        }
                    }
                    planes.Add(pl.ToArray());
                }
            foreach (var pl in planes)
            {
                if (layout == 1)
                    for (int i = pl.Length - 1; i > 0; i--) pl[i] = (byte)(pl[i] - pl[i - 1]);
                ms.Write(pl, 0, pl.Length);
            }
            return ms.ToArray();
        }

        /// <summary>The analytic volume's occupancy and flags with uniformly random values: what Deflate can't shrink.</summary>
        private static Volume RandomLike(Volume v)
        {
            var rng = new Rng(11);
            var o = new Volume(v.Layers);
            foreach (var kv in v.Bricks)
                for (int bit = 0; bit < BakeFormat.BrickProbes; bit++)
                {
                    if ((kv.Value.Occ & (1UL << bit)) == 0) continue;
                    var vals = new ProbeSh[v.Layers.Length];
                    for (int l = 0; l < vals.Length; l++)
                    {
                        float y0 = (float)rng.Uniform();
                        vals[l] = new ProbeSh
                        {
                            Y0 = y0,
                            Y1 = new Vec3((float)rng.Range(-1.9, 1.9) * y0, (float)rng.Range(-1.9, 1.9) * y0, (float)rng.Range(-1.9, 1.9) * y0),
                            Co = (float)rng.Range(-1.9, 1.9) * y0,
                            Cg = (float)rng.Range(-0.95, 0.95) * y0,
                        };
                    }
                    int s = BakeFormat.BrickSide, i = kv.Key.X * s + (bit & 3), j = kv.Key.Y * s + ((bit >> 2) & 3), k = kv.Key.Z * s + (bit >> 4);
                    o.Set(i, j, k, new ProbeFlags((byte)rng.Next(), rng.Uniform() > 0.08), vals);
                }
            return o;
        }

        private static byte[] Deflated(byte[] body)
        {
            var ms = new MemoryStream();
            ms.Write(new byte[] { (byte)'G', (byte)'O', (byte)'B', (byte)'K', (byte)BakeFormat.Format, 0 }, 0, 6);
            using (var ds = new DeflateStream(ms, CompressionLevel.Optimal, true)) ds.Write(body, 0, body.Length);
            return ms.ToArray();
        }

        private static long DeflatedLength(byte[] data)
        {
            var ms = new MemoryStream();
            using (var ds = new DeflateStream(ms, CompressionLevel.Optimal, true)) ds.Write(data, 0, data.Length);
            return ms.Length;
        }

        private static void Rechecksum(byte[] body)
        {
            var h = Sha(body, body.Length - 16);
            Array.Copy(h, 0, body, body.Length - 16, 16);
        }

        internal static byte[] Sha(byte[] data, int count = -1)
        {
            using (var sha = SHA256.Create()) return sha.ComputeHash(data, 0, count < 0 ? data.Length : count);
        }

        internal static string Hex(byte[] b) => ChunkFile.Hex(b);

        internal static bool Equal(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }
    }
}
