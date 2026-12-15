using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace GraphicsOverhaul.Bake
{
    /// <summary>
    /// What a chunk file was baked from and how: its header and its dependency block, the two parts its key covers.
    /// </summary>
    internal sealed class ChunkInfo
    {
        /// <summary>The lighting model's units version (<see cref="BakeFormat.Model"/> when written by this build).</summary>
        public int Model = BakeFormat.Model;
        public float Spacing = BakeFormat.OutdoorSpacing;
        public LayerDesc[] Layers = LayerDesc.Outdoor();
        /// <summary>The chunk's own geometry signature (<see cref="ChunkHash"/>).</summary>
        public ulong Signature;
        /// <summary>The signatures of the persistent scenes and terrain tiles within the faces' reach (150 m). Any order: the
        /// writer sorts them.</summary>
        public ulong[] Neighbours = new ulong[0];
        /// <summary>The build's holiday (a name, so an enum renumbering can't alias two holidays). At most 255 UTF-8 bytes.</summary>
        public string Holiday = "";
        /// <summary>The bake settings' hash (rays, bounces, key angles, materials pass, solver version...).</summary>
        public ulong Settings;
    }

    /// <summary>One brick as the solve hands it to the writer: floats, one entry per occupied probe in bit order.</summary>
    internal sealed class BrickInput
    {
        public BrickCoord Coord;
        public ulong Occupancy;
        public ProbeFlags[] Flags;
        /// <summary>[layer][occupied probe], in the chunk's layer table order.</summary>
        public ProbeSh[][] Layers;

        public BrickInput(BrickCoord coord, ulong occupancy, ProbeFlags[] flags, ProbeSh[][] layers)
        {
            Coord = coord;
            Occupancy = occupancy;
            Flags = flags;
            Layers = layers;
        }
    }

    /// <summary>
    /// One brick as stored: its key, occupancy, per-layer half scales, and the 8-bit data per probe (interleaved per probe,
    /// ready for the source pool's upload). The reader hands these out; the writer quantises into them.
    /// </summary>
    internal sealed class ChunkBrick
    {
        public readonly BrickCoord Coord;
        public readonly ulong Occupancy;
        public readonly int Count;
        /// <summary>Per layer: the half-float scale's bits.</summary>
        public readonly ushort[] Scales;
        /// <summary>Per probe: 2 bytes (octant mask, flag bits).</summary>
        public readonly byte[] Flags;
        /// <summary>Per layer: BytesPerProbe x Count bytes, probe after probe.</summary>
        public readonly byte[][] Data;
        private readonly LayerDesc[] _layers;
        private readonly byte[] _bits;

        internal ChunkBrick(LayerDesc[] layers, BrickCoord coord, ulong occupancy)
        {
            _layers = layers;
            Coord = coord;
            Occupancy = occupancy;
            Count = BakeFormat.PopCount(occupancy);
            Scales = new ushort[layers.Length];
            Flags = new byte[ProbeCodec.FlagBytes * Count];
            Data = new byte[layers.Length][];
            for (int l = 0; l < layers.Length; l++) Data[l] = new byte[layers[l].BytesPerProbe * Count];
            _bits = new byte[Count];
            for (int b = 0, n = 0; b < BakeFormat.BrickProbes; b++)
                if ((occupancy & (1UL << b)) != 0) _bits[n++] = (byte)b;
        }

        public float Scale(int layer) => HalfFloat.ToFloat(Scales[layer]);

        public ProbeFlags FlagsOf(int probe) => new ProbeFlags(Flags[2 * probe], (Flags[2 * probe + 1] & 1) != 0);

        /// <summary>The decoded value (Y0' and the ratios times Y0').</summary>
        public ProbeSh Decode(int layer, int probe) =>
            ProbeCodec.Decode(Data[layer], probe * _layers[layer].BytesPerProbe, Scale(layer), _layers[layer]);

        /// <summary>The decoded Y0'.</summary>
        public float Level(int layer, int probe) =>
            ProbeCodec.DecodeLevel(Data[layer][probe * _layers[layer].BytesPerProbe], Scale(layer), _layers[layer].Scale);

        /// <summary>The decoded ratio of component c (0 to 2: Y1 x, y, z; 3: Co; 4: Cg) to Y0.</summary>
        public float Ratio(int layer, int probe, int c) =>
            ProbeCodec.DecodeRatio(Data[layer][probe * _layers[layer].BytesPerProbe + 1 + c], ProbeCodec.RatioRange(c));

        /// <summary>The probe's bit in the occupancy mask (x + 4 y + 16 z within the brick).</summary>
        public int Bit(int probe) => _bits[probe];

        /// <summary>The probe's world lattice index; its position is the index times the spacing.</summary>
        public void Lattice(int probe, out int i, out int j, out int k)
        {
            int b = _bits[probe], s = BakeFormat.BrickSide;
            i = Coord.X * s + (b & 3);
            j = Coord.Y * s + ((b >> 2) & 3);
            k = Coord.Z * s + (b >> 4);
        }
    }

    /// <summary>A chunk file, read and checked.</summary>
    internal sealed class ChunkData
    {
        public ChunkInfo Info;
        /// <summary>The file's key: the first 16 bytes of SHA-256 over its header and dependency block.</summary>
        public byte[] Key;
        public ChunkBrick[] Bricks;
        public int ProbeCount;
    }

    /// <summary>What a write did, for the bake's log.</summary>
    internal sealed class WriteStats
    {
        public int Bricks, Probes, BodyBytes, FileBytes;
        /// <summary>Values clamped: negative Y0 or a ratio past its range.</summary>
        public int Clipped;
    }

    /// <summary>
    /// One baked chunk file (r7-bake.md section 3.2): an island chunk, interior scene, arcade map or Space chunk, named
    /// <c>&lt;key&gt;.gob</c>. Little-endian throughout.
    ///   - Prefix, plain: "GOBK", u16 format. Then everything else through Deflate (the BCL's DeflateStream, in System.dll; the
    ///     game's Mono runs it on the zlib 1.2.11 in MonoPosixHelper.dll, so its bytes can differ from .NET's for the same
    ///     content, which any inflater reads alike).
    ///   - Header: u16 format again, u16 model, f32 spacing, u8 layer count, then per layer u8 kind, index, encoding, scale type.
    ///   - Dependencies: u64 own signature, u16 count and that many u64 neighbour signatures (ascending), u8 length and the
    ///     holiday's UTF-8, u64 bake-settings hash. The key is the first 16 bytes of SHA-256 over the header and this block:
    ///     the same inputs and settings give the same key on every build, so unchanged chunks share one file.
    ///   - Counts: u32 bricks, u32 probes.
    ///   - Brick table, ascending by (z, y, x): 3 x i16 world brick coordinates, u64 occupancy, one u16 half scale per layer.
    ///   - Payload, layer-major and plane by plane so Deflate sees like next to like: the flags' 2 planes, then per layer each
    ///     byte position's plane, each plane running over every brick's occupied probes in table and bit order.
    ///   - Checksum: the first 16 bytes of SHA-256 over everything above (raw Deflate has none, and a flipped bit could
    ///     inflate to plausible garbage).
    /// The writer throws on bad input (it runs at bake time). The reader never throws: a refused file is a false return and a
    /// reason, and the caller falls back to the runtime path for that chunk.
    /// </summary>
    internal static class ChunkFile
    {
        public const string Extension = ".gob";
        private static readonly byte[] Magic = { (byte)'G', (byte)'O', (byte)'B', (byte)'K' };
        private const int PrefixBytes = 6, CheckBytes = 16, KeyBytes = 16;
        // Limits that keep a tampered count from allocating the machine away.
        public const int MaxBody = 64 << 20, MaxBricks = 1 << 16, MaxLayers = 32, MaxNeighbours = 4096;

        /// <summary>The key a file written from this info will carry.</summary>
        public static byte[] Key(ChunkInfo info)
        {
            Validate(info);
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            WriteKeyed(w, info);
            w.Flush();
            return Sha16(ms.GetBuffer(), (int)ms.Length);
        }

        public static string Hex(byte[] key)
        {
            var sb = new StringBuilder(key.Length * 2);
            foreach (byte b in key) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        /// <summary>Quantises, sorts and packs the bricks. Brick order doesn't matter: the same bricks give the same bytes.</summary>
        public static byte[] Write(ChunkInfo info, IList<BrickInput> bricks, WriteStats stats = null)
        {
            Validate(info);
            if (bricks.Count > MaxBricks) throw new ArgumentException("too many bricks: " + bricks.Count);
            int clipped = 0;
            var q = new List<ChunkBrick>(bricks.Count);
            foreach (var b in bricks) q.Add(Quantise(info.Layers, b, ref clipped));
            q.Sort((a, b) => a.Coord.CompareTo(b.Coord));
            for (int i = 1; i < q.Count; i++)
                if (q[i].Coord.Equals(q[i - 1].Coord)) throw new ArgumentException("brick " + q[i].Coord + " given twice");
            byte[] body = Body(info, q);
            byte[] file = Compress(body);
            if (stats != null)
            {
                stats.Bricks = q.Count;
                stats.Probes = 0;
                foreach (var b in q) stats.Probes += b.Count;
                stats.BodyBytes = body.Length;
                stats.FileBytes = file.Length;
                stats.Clipped = clipped;
            }
            return file;
        }

        /// <summary>Reads and checks a file. With expectedKey (the file's name), a file whose header and dependencies don't
        /// hash to it is refused too. Never throws: corrupt Deflate data throws IOException on Mono and InvalidDataException
        /// on .NET, so everything is caught.</summary>
        public static bool TryRead(byte[] file, byte[] expectedKey, out ChunkData chunk, out string error)
        {
            try
            {
                return Read(file, expectedKey, out chunk, out error);
            }
            catch (Exception e)
            {
                chunk = null;
                error = "unreadable (" + e.GetType().Name + ": " + e.Message + ")";
                return false;
            }
        }

        /// <summary>The inflated body, for tools that measure it. Null if the file isn't one.</summary>
        internal static byte[] BodyOf(byte[] file)
        {
            try
            {
                return file != null && file.Length > PrefixBytes && HasMagic(file) ? Inflate(file) : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void Validate(ChunkInfo info)
        {
            if (info == null) throw new ArgumentNullException(nameof(info));
            if (info.Model < 0 || info.Model > ushort.MaxValue) throw new ArgumentException("model out of range");
            if (!(info.Spacing > 0f) || float.IsInfinity(info.Spacing)) throw new ArgumentException("bad spacing");
            if (info.Layers == null || info.Layers.Length == 0 || info.Layers.Length > MaxLayers) throw new ArgumentException("bad layer table");
            foreach (var l in info.Layers)
                if (!ProbeCodec.Known(l.Encoding) || !ProbeCodec.Known(l.Scale)) throw new ArgumentException("unknown encoding in layer " + l.Name);
            if (info.Neighbours != null && info.Neighbours.Length > MaxNeighbours) throw new ArgumentException("too many neighbours");
            if (Encoding.UTF8.GetByteCount(info.Holiday ?? "") > 255) throw new ArgumentException("holiday name too long");
        }

        private static void WriteKeyed(BinaryWriter w, ChunkInfo info)
        {
            w.Write((ushort)BakeFormat.Format);
            w.Write((ushort)info.Model);
            w.Write(info.Spacing);
            w.Write((byte)info.Layers.Length);
            foreach (var l in info.Layers)
            {
                w.Write((byte)l.Kind);
                w.Write(l.Index);
                w.Write((byte)l.Encoding);
                w.Write((byte)l.Scale);
            }
            w.Write(info.Signature);
            var n = (ulong[])(info.Neighbours ?? new ulong[0]).Clone();
            Array.Sort(n);
            w.Write((ushort)n.Length);
            foreach (ulong s in n) w.Write(s);
            byte[] h = Encoding.UTF8.GetBytes(info.Holiday ?? "");
            w.Write((byte)h.Length);
            w.Write(h);
            w.Write(info.Settings);
        }

        private static ChunkBrick Quantise(LayerDesc[] layers, BrickInput b, ref int clipped)
        {
            if (b == null || b.Occupancy == 0) throw new ArgumentException("an empty brick");
            var q = new ChunkBrick(layers, b.Coord, b.Occupancy);
            int n = q.Count;
            if (b.Flags == null || b.Flags.Length != n) throw new ArgumentException("brick " + b.Coord + ": flags don't match the occupancy");
            if (b.Layers == null || b.Layers.Length != layers.Length) throw new ArgumentException("brick " + b.Coord + ": layers don't match the table");
            for (int i = 0; i < n; i++)
            {
                q.Flags[2 * i] = b.Flags[i].Octants;
                q.Flags[2 * i + 1] = (byte)(b.Flags[i].Valid ? 1 : 0);
            }
            for (int l = 0; l < layers.Length; l++)
            {
                var src = b.Layers[l];
                if (src == null || src.Length != n) throw new ArgumentException("brick " + b.Coord + ": layer " + layers[l].Name + " doesn't match the occupancy");
                float max = 0f;
                for (int i = 0; i < n; i++)
                {
                    var p = src[i];
                    if (!Finite(p.Y0) || !Finite(p.Y1.X) || !Finite(p.Y1.Y) || !Finite(p.Y1.Z) || !Finite(p.Co) || !Finite(p.Cg))
                        throw new ArgumentException("brick " + b.Coord + ": a non-finite value in layer " + layers[l].Name);
                    if (p.Y0 > max) max = p.Y0;
                }
                if (max > 65504f) clipped++;
                q.Scales[l] = HalfFloat.FromFloatUp(max);
                float scale = HalfFloat.ToFloat(q.Scales[l]);
                int bpp = layers[l].BytesPerProbe;
                for (int i = 0; i < n; i++) ProbeCodec.Encode(src[i], scale, layers[l], q.Data[l], i * bpp, ref clipped);
            }
            return q;
        }

        private static bool Finite(float f) => !float.IsNaN(f) && !float.IsInfinity(f);

        private static byte[] Body(ChunkInfo info, List<ChunkBrick> bricks)
        {
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            WriteKeyed(w, info);
            int probes = 0;
            foreach (var b in bricks) probes += b.Count;
            w.Write((uint)bricks.Count);
            w.Write((uint)probes);
            foreach (var b in bricks)
            {
                w.Write(b.Coord.X);
                w.Write(b.Coord.Y);
                w.Write(b.Coord.Z);
                w.Write(b.Occupancy);
                foreach (ushort s in b.Scales) w.Write(s);
            }
            w.Flush();
            var plane = new byte[probes];
            for (int c = 0; c < ProbeCodec.FlagBytes; c++)
            {
                int at = 0;
                foreach (var b in bricks)
                    for (int i = 0; i < b.Count; i++) plane[at++] = b.Flags[ProbeCodec.FlagBytes * i + c];
                ms.Write(plane, 0, probes);
            }
            for (int l = 0; l < info.Layers.Length; l++)
            {
                int bpp = info.Layers[l].BytesPerProbe;
                for (int c = 0; c < bpp; c++)
                {
                    int at = 0;
                    foreach (var b in bricks)
                        for (int i = 0; i < b.Count; i++) plane[at++] = b.Data[l][bpp * i + c];
                    ms.Write(plane, 0, probes);
                }
            }
            byte[] check = Sha16(ms.GetBuffer(), (int)ms.Length);
            ms.Write(check, 0, check.Length);
            return ms.ToArray();
        }

        private static byte[] Compress(byte[] body)
        {
            var ms = new MemoryStream();
            ms.Write(Magic, 0, Magic.Length);
            ms.WriteByte((byte)(BakeFormat.Format & 0xFF));
            ms.WriteByte((byte)(BakeFormat.Format >> 8));
            using (var ds = new DeflateStream(ms, CompressionLevel.Optimal, true))
                ds.Write(body, 0, body.Length);
            return ms.ToArray();
        }

        private static bool HasMagic(byte[] file)
        {
            for (int i = 0; i < Magic.Length; i++)
                if (file[i] != Magic[i]) return false;
            return true;
        }

        private static byte[] Inflate(byte[] file)
        {
            using (var src = new MemoryStream(file, PrefixBytes, file.Length - PrefixBytes, false))
            using (var ds = new DeflateStream(src, CompressionMode.Decompress))
            {
                var dst = new MemoryStream();
                var buf = new byte[16384];
                int n;
                while ((n = ds.Read(buf, 0, buf.Length)) > 0)
                {
                    if (dst.Length + n > MaxBody) return null;
                    dst.Write(buf, 0, n);
                }
                return dst.ToArray();
            }
        }

        private static byte[] Sha16(byte[] data, int count)
        {
            using (var sha = SHA256.Create())
            {
                byte[] full = sha.ComputeHash(data, 0, count);
                var r = new byte[KeyBytes];
                Array.Copy(full, r, KeyBytes);
                return r;
            }
        }

        private static bool Same(byte[] a, int aAt, byte[] b, int count)
        {
            for (int i = 0; i < count; i++)
                if (a[aAt + i] != b[i]) return false;
            return true;
        }

        private static bool Read(byte[] file, byte[] expectedKey, out ChunkData chunk, out string error)
        {
            chunk = null;
            if (file == null || file.Length <= PrefixBytes) { error = "too short"; return false; }
            if (!HasMagic(file)) { error = "not a baked chunk (no GOBK)"; return false; }
            int format = file[4] | (file[5] << 8);
            if (format != BakeFormat.Format) { error = "format " + format + ", this reader knows " + BakeFormat.Format; return false; }
            byte[] body = Inflate(file);
            if (body == null) { error = "inflates past " + MaxBody + " bytes"; return false; }
            if (body.Length < CheckBytes + 4) { error = "body too short"; return false; }
            int end = body.Length - CheckBytes;
            if (!Same(body, end, Sha16(body, end), CheckBytes)) { error = "checksum mismatch (corrupt, truncated or tampered)"; return false; }

            var r = new BinaryReader(new MemoryStream(body, 0, end, false));
            if (r.ReadUInt16() != format) { error = "header format doesn't match the prefix"; return false; }
            var info = new ChunkInfo();
            info.Model = r.ReadUInt16();
            if (info.Model != BakeFormat.Model) { error = "model " + info.Model + ", this reader knows " + BakeFormat.Model; return false; }
            info.Spacing = r.ReadSingle();
            if (!(info.Spacing > 0f) || float.IsInfinity(info.Spacing)) { error = "bad spacing"; return false; }
            int nl = r.ReadByte();
            if (nl == 0 || nl > MaxLayers) { error = "bad layer count " + nl; return false; }
            info.Layers = new LayerDesc[nl];
            for (int l = 0; l < nl; l++)
            {
                var d = new LayerDesc((LayerKind)r.ReadByte(), r.ReadByte(), (LayerEncoding)r.ReadByte(), (ScaleType)r.ReadByte());
                if (!ProbeCodec.Known(d.Encoding) || !ProbeCodec.Known(d.Scale)) { error = "layer " + l + ": unknown encoding"; return false; }
                info.Layers[l] = d;
            }
            info.Signature = r.ReadUInt64();
            int nn = r.ReadUInt16();
            if (nn > MaxNeighbours) { error = "too many neighbours"; return false; }
            info.Neighbours = new ulong[nn];
            for (int i = 0; i < nn; i++) info.Neighbours[i] = r.ReadUInt64();
            int hl = r.ReadByte();
            byte[] hb = r.ReadBytes(hl);
            if (hb.Length != hl) { error = "truncated holiday"; return false; }
            info.Holiday = Encoding.UTF8.GetString(hb);
            info.Settings = r.ReadUInt64();
            int keyed = (int)r.BaseStream.Position;
            byte[] key = Sha16(body, keyed);
            if (expectedKey != null && (expectedKey.Length != KeyBytes || !Same(key, 0, expectedKey, KeyBytes)))
            {
                error = "key " + Hex(key) + " isn't the expected " + Hex(expectedKey);
                return false;
            }

            uint nb = r.ReadUInt32(), np = r.ReadUInt32();
            if (nb > MaxBricks || np > nb * (ulong)BakeFormat.BrickProbes) { error = "bad counts"; return false; }
            if ((long)nb * (14 + 2 * nl) > end - r.BaseStream.Position) { error = "brick table truncated"; return false; }
            // The table first, then the payload's size against it, and only then the bricks' buffers.
            var coords = new BrickCoord[nb];
            var occs = new ulong[nb];
            var scales = new ushort[nb * nl];
            long sum = 0;
            for (int i = 0; i < nb; i++)
            {
                coords[i] = new BrickCoord(r.ReadInt16(), r.ReadInt16(), r.ReadInt16());
                occs[i] = r.ReadUInt64();
                if (occs[i] == 0) { error = "an empty brick"; return false; }
                if (i > 0 && coords[i].CompareTo(coords[i - 1]) <= 0) { error = "bricks out of order or repeated"; return false; }
                for (int l = 0; l < nl; l++) scales[i * nl + l] = r.ReadUInt16();
                sum += BakeFormat.PopCount(occs[i]);
            }
            if (sum != np) { error = "occupancy doesn't add up to the probe count"; return false; }
            long payload = (long)np * ProbeCodec.FlagBytes;
            foreach (var d in info.Layers) payload += (long)np * d.BytesPerProbe;
            int at = (int)r.BaseStream.Position;
            if (end - at != payload) { error = "payload is " + (end - at) + " bytes, the table says " + payload; return false; }

            var bricks = new ChunkBrick[nb];
            for (int i = 0; i < nb; i++)
            {
                bricks[i] = new ChunkBrick(info.Layers, coords[i], occs[i]);
                Array.Copy(scales, i * nl, bricks[i].Scales, 0, nl);
            }
            for (int c = 0; c < ProbeCodec.FlagBytes; c++)
                foreach (var b in bricks)
                    for (int i = 0; i < b.Count; i++) b.Flags[ProbeCodec.FlagBytes * i + c] = body[at++];
            for (int l = 0; l < nl; l++)
            {
                int bpp = info.Layers[l].BytesPerProbe;
                for (int c = 0; c < bpp; c++)
                    foreach (var b in bricks)
                        for (int i = 0; i < b.Count; i++) b.Data[l][bpp * i + c] = body[at++];
            }

            chunk = new ChunkData { Info = info, Key = key, Bricks = bricks, ProbeCount = (int)np };
            error = null;
            return true;
        }
    }
}
