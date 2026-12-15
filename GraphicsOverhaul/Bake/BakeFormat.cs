using System;

namespace GraphicsOverhaul.Bake
{
    /// <summary>
    /// The baked-GI package's format (the lighting plan's step 5): constants and the plain value types the writer, the reader
    /// and the hash share. Nothing under Bake/ uses UnityEngine, so the same files compile in the mod and in tools/bake-check
    /// (a console run on .NET and Mono), and the baker and the reader can't disagree. The Unity side converts at its edge.
    /// </summary>
    internal static class BakeFormat
    {
        /// <summary>The container's byte layout. The reader refuses any other.</summary>
        public const int Format = 1;
        /// <summary>The lighting model's units (albedo recovery, emission decode, the lamp colour rule). The reader refuses any
        /// other, in a chunk file or in the manifest, which sends everything to the runtime path.</summary>
        public const int Model = 1;
        /// <summary>A brick is 4 x 4 x 4 probes. A probe's bit in the occupancy mask is x + 4 y + 16 z (x fastest).</summary>
        public const int BrickSide = 4, BrickProbes = 64;
        /// <summary>Probe spacing (m): 8 outdoors (layout B), 2 in interiors. A brick spans 4 spacings.</summary>
        public const float OutdoorSpacing = 8f, InteriorSpacing = 2f;
        /// <summary>The sun keys' arc angles in degrees: 0 is sunrise on the (-x, -z) side, 90 the zenith, denser near the
        /// horizons where shadows sweep fastest.</summary>
        public static readonly float[] KeyAngles = { 4f, 12f, 30f, 60f, 90f, 120f, 150f, 168f, 176f };

        /// <summary>a / b rounded toward minus infinity (C#'s / rounds toward zero, which is wrong for negative lattice
        /// indices).</summary>
        public static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);

        public static int PopCount(ulong v)
        {
            v -= (v >> 1) & 0x5555555555555555UL;
            v = (v & 0x3333333333333333UL) + ((v >> 2) & 0x3333333333333333UL);
            v = (v + (v >> 4)) & 0x0F0F0F0F0F0F0F0FUL;
            return (int)((v * 0x0101010101010101UL) >> 56);
        }
    }

    /// <summary>A position or direction, without UnityEngine.</summary>
    internal struct Vec3
    {
        public float X, Y, Z;
        public Vec3(float x, float y, float z) { X = x; Y = y; Z = z; }
        public override string ToString() => "(" + X + ", " + Y + ", " + Z + ")";
    }

    /// <summary>
    /// A brick's world coordinates in bricks (4 spacings: 32 m outdoors, 8 m in interiors), from the world origin. It's the
    /// brick's stable key in every file and on the GPU, never a running index. Bricks sort by z, then y, then x.
    /// </summary>
    internal struct BrickCoord : IEquatable<BrickCoord>, IComparable<BrickCoord>
    {
        public short X, Y, Z;

        public BrickCoord(int x, int y, int z)
        {
            X = checked((short)x);
            Y = checked((short)y);
            Z = checked((short)z);
        }

        /// <summary>The brick holding the probe at lattice index (i, j, k), the probe's position over the spacing.</summary>
        public static BrickCoord OfLattice(int i, int j, int k) =>
            new BrickCoord(BakeFormat.FloorDiv(i, BakeFormat.BrickSide), BakeFormat.FloorDiv(j, BakeFormat.BrickSide),
                BakeFormat.FloorDiv(k, BakeFormat.BrickSide));

        /// <summary>The probe's bit in its brick's occupancy mask, for lattice index (i, j, k).</summary>
        public static int BitOfLattice(int i, int j, int k)
        {
            int s = BakeFormat.BrickSide;
            return (i - BakeFormat.FloorDiv(i, s) * s) + s * (j - BakeFormat.FloorDiv(j, s) * s) + s * s * (k - BakeFormat.FloorDiv(k, s) * s);
        }

        public int CompareTo(BrickCoord o) => Z != o.Z ? Z.CompareTo(o.Z) : Y != o.Y ? Y.CompareTo(o.Y) : X.CompareTo(o.X);
        public bool Equals(BrickCoord o) => X == o.X && Y == o.Y && Z == o.Z;
        public override bool Equals(object obj) => obj is BrickCoord o && Equals(o);
        public override int GetHashCode() => (X * 73856093) ^ (Y * 19349663) ^ (Z * 83492791);
        public override string ToString() => "[" + X + ", " + Y + ", " + Z + "]";
    }

    /// <summary>What a layer holds (r7-bake.md section 1.3). Keys carry their index 0 to 8 in <see cref="LayerDesc.Index"/>.</summary>
    internal enum LayerKind : byte
    {
        /// <summary>A sun key: the indirect light from a white sun of irradiance 1 at one arc angle (the moon reuses them).</summary>
        Key = 1,
        /// <summary>V: the directions whose ray escapes to the sky (mono L1).</summary>
        SkyVisibility = 2,
        /// <summary>S: the sky's light after one or more bounces, under a uniform unit sky.</summary>
        SkyBounce = 3,
        /// <summary>P: the lamp posts' bounce under a white unit lamp.</summary>
        LampPosts = 4,
        /// <summary>Q: every other point and spot light's bounce, in the game's colours.</summary>
        PlacedLights = 5,
        /// <summary>M: glowing surfaces and their bounces, in the night state.</summary>
        Emission = 6,
        /// <summary>Space outdoors and fixed-time arcade maps: one sun that never moves.</summary>
        FixedSun = 7,
        /// <summary>An interior's override directional light (Dream, Storm, Wizard_Forest), under white.</summary>
        Directional = 8,
    }

    /// <summary>How a layer's values are stored per probe.</summary>
    internal enum LayerEncoding : byte
    {
        /// <summary>6 bytes: Y0 (8-bit against the brick's scale), the Y1 vector as int8 ratios to Y0, Co and Cg as int8
        /// ratios to Y0.</summary>
        YL1Chroma = 1,
        /// <summary>4 bytes: Y0 and the Y1 vector as int8 ratios to Y0 (the sky visibility).</summary>
        MonoL1 = 2,
    }

    /// <summary>How Y0's 8 bits map onto the brick's per-layer scale s.</summary>
    internal enum ScaleType : byte
    {
        /// <summary>Y0 = s (q / 255)^2: fine steps near black, for light.</summary>
        Sqrt = 1,
        /// <summary>Y0 = s q / 255, for the bounded visibility.</summary>
        Linear = 2,
    }

    /// <summary>One row of a chunk's layer table.</summary>
    internal struct LayerDesc : IEquatable<LayerDesc>
    {
        public LayerKind Kind;
        public byte Index;
        public LayerEncoding Encoding;
        public ScaleType Scale;

        public LayerDesc(LayerKind kind, int index, LayerEncoding encoding, ScaleType scale)
        {
            Kind = kind;
            Index = checked((byte)index);
            Encoding = encoding;
            Scale = scale;
        }

        public int BytesPerProbe => ProbeCodec.BytesPerProbe(Encoding);

        /// <summary>The name the manifest lists: key0 to key8, sky-visibility, and so on.</summary>
        public string Name
        {
            get
            {
                switch (Kind)
                {
                    case LayerKind.Key: return "key" + Index;
                    case LayerKind.SkyVisibility: return "sky-visibility";
                    case LayerKind.SkyBounce: return "sky-bounce";
                    case LayerKind.LampPosts: return "lamp-posts";
                    case LayerKind.PlacedLights: return "placed-lights";
                    case LayerKind.Emission: return "emission";
                    case LayerKind.FixedSun: return "fixed-sun";
                    case LayerKind.Directional: return "directional" + Index;
                    default: return "unknown" + (int)Kind;
                }
            }
        }

        /// <summary>The outdoor island's 14 layers: the 9 keys, V, S, P, Q, M (82 bytes a probe, 84 with the flags).</summary>
        public static LayerDesc[] Outdoor()
        {
            var l = new LayerDesc[BakeFormat.KeyAngles.Length + 5];
            for (int k = 0; k < BakeFormat.KeyAngles.Length; k++)
                l[k] = new LayerDesc(LayerKind.Key, k, LayerEncoding.YL1Chroma, ScaleType.Sqrt);
            int n = BakeFormat.KeyAngles.Length;
            l[n] = new LayerDesc(LayerKind.SkyVisibility, 0, LayerEncoding.MonoL1, ScaleType.Linear);
            l[n + 1] = new LayerDesc(LayerKind.SkyBounce, 0, LayerEncoding.YL1Chroma, ScaleType.Sqrt);
            l[n + 2] = new LayerDesc(LayerKind.LampPosts, 0, LayerEncoding.YL1Chroma, ScaleType.Sqrt);
            l[n + 3] = new LayerDesc(LayerKind.PlacedLights, 0, LayerEncoding.YL1Chroma, ScaleType.Sqrt);
            l[n + 4] = new LayerDesc(LayerKind.Emission, 0, LayerEncoding.YL1Chroma, ScaleType.Sqrt);
            return l;
        }

        public bool Equals(LayerDesc o) => Kind == o.Kind && Index == o.Index && Encoding == o.Encoding && Scale == o.Scale;
        public override bool Equals(object obj) => obj is LayerDesc o && Equals(o);
        public override int GetHashCode() => ((int)Kind << 24) | (Index << 16) | ((int)Encoding << 8) | (int)Scale;
    }

    /// <summary>
    /// One layer at one probe: an irradiance SH in Unity's form (E(n) = c0 + c1.n per colour channel, the SHAr, SHAg, SHAb
    /// layout the compose's SH() reads), reduced to Y-L1 + chroma-L0. Y0 and Y1 are the YCoCg luma of c0 and of the three c1
    /// vectors; Co and Cg are c0's chroma. The L1 is taken to share c0's colour, so a probe has one colour with a brightness
    /// direction. The sky visibility (MonoL1) uses Y0 and Y1 only, as the orthonormal L1 projection of the visibility.
    /// </summary>
    internal struct ProbeSh
    {
        public float Y0;
        public Vec3 Y1;
        public float Co, Cg;

        /// <summary>From full RGB L1 in Unity's form: c0 per channel and the c1 vector per channel.</summary>
        public static ProbeSh FromRgb(float r0, float g0, float b0, Vec3 r1, Vec3 g1, Vec3 b1)
        {
            ProbeSh p;
            p.Y0 = 0.25f * r0 + 0.5f * g0 + 0.25f * b0;
            p.Y1 = new Vec3(0.25f * r1.X + 0.5f * g1.X + 0.25f * b1.X, 0.25f * r1.Y + 0.5f * g1.Y + 0.25f * b1.Y,
                0.25f * r1.Z + 0.5f * g1.Z + 0.25f * b1.Z);
            p.Co = 0.5f * (r0 - b0);
            p.Cg = 0.5f * g0 - 0.25f * (r0 + b0);
            return p;
        }

        /// <summary>Back to RGB L1 in Unity's form; each channel's c1 is Y1 times that channel's share of Y0.</summary>
        public void ToRgb(out float r0, out float g0, out float b0, out Vec3 r1, out Vec3 g1, out Vec3 b1)
        {
            r0 = Y0 + Co - Cg;
            g0 = Y0 + Cg;
            b0 = Y0 - Co - Cg;
            float inv = Y0 > 0f ? 1f / Y0 : 0f;
            r1 = new Vec3(Y1.X * r0 * inv, Y1.Y * r0 * inv, Y1.Z * r0 * inv);
            g1 = new Vec3(Y1.X * g0 * inv, Y1.Y * g0 * inv, Y1.Z * g0 * inv);
            b1 = new Vec3(Y1.X * b0 * inv, Y1.Y * b0 * inv, Y1.Z * b0 * inv);
        }
    }

    /// <summary>A probe's flags (2 bytes in the file): the octant mask (bit o set if the probe sees into the neighbouring
    /// cell o, o = x + 2 y + 4 z over the 8 cells around it, 1 meaning the + side) and whether its data is valid (false: still
    /// inside geometry after the virtual offset; the data is a dilation of its neighbours).</summary>
    internal struct ProbeFlags
    {
        public byte Octants;
        public bool Valid;

        public ProbeFlags(byte octants, bool valid)
        {
            Octants = octants;
            Valid = valid;
        }
    }
}
