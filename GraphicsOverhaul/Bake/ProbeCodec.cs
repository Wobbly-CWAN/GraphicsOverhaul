using System;
using System.Runtime.InteropServices;

namespace GraphicsOverhaul.Bake
{
    /// <summary>
    /// IEEE half floats for the per-brick scales (net472 has no System.Half). Only non-negative scales are written.
    /// </summary>
    internal static class HalfFloat
    {
        public const ushort MaxFinite = 0x7BFF;   // 65504

        [StructLayout(LayoutKind.Explicit)]
        private struct Bits
        {
            [FieldOffset(0)] public float F;
            [FieldOffset(0)] public uint U;
        }

        public static float ToFloat(ushort h)
        {
            uint sign = (uint)(h >> 15) << 31;
            int exp = (h >> 10) & 31, mant = h & 1023;
            Bits b = default;
            if (exp == 0)
                b.F = mant * 5.9604644775390625E-8f;   // subnormal: mant x 2^-24, exact in a float
            else if (exp == 31)
                b.U = 0x7F800000u | ((uint)mant << 13);
            else
                b.U = ((uint)(exp - 15 + 127) << 23) | ((uint)mant << 13);
            b.U |= sign;
            return b.F;
        }

        /// <summary>The smallest half at or above f, so the brick's largest value encodes at or under 255. 0 for f at or below
        /// 0; the largest finite half for anything past it.</summary>
        public static ushort FromFloatUp(float f)
        {
            if (!(f > 0f)) return 0;
            if (f >= 65504f) return MaxFinite;
            int lo = 0, hi = MaxFinite;   // positive halves sort like their bits
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (ToFloat((ushort)mid) >= f) hi = mid;
                else lo = mid + 1;
            }
            return (ushort)lo;
        }
    }

    /// <summary>
    /// The 8-bit probe encodings (r7-bake.md section 1.3). Y0 is 8 bits against a per-brick, per-layer half-float scale (the
    /// brick's largest Y0, rounded up). Every other value is an int8 ratio to the true Y0, so direction and colour keep their
    /// precision however dim the probe, and the decoded SH is Y0' times a fixed shape.
    /// Ratio ranges: the L1 of a non-negative irradiance in Unity's form reaches |c1| = 2 c0 (one directional light gives
    /// 1/4 + n.d/2), so the Y1 ratios span +-2; YCoCg chroma of non-negative RGB stays within |Co| &lt;= 2 Y and |Cg| &lt;= Y.
    /// The visibility's orthonormal L1 stays within |v1| &lt;= sqrt(3) v0, inside the same +-2.
    /// </summary>
    internal static class ProbeCodec
    {
        public const float L1Range = 2f, CoRange = 2f, CgRange = 1f;
        /// <summary>The flags' bytes a probe (octant mask, valid bit).</summary>
        public const int FlagBytes = 2;

        public static int BytesPerProbe(LayerEncoding e) => e == LayerEncoding.YL1Chroma ? 6 : e == LayerEncoding.MonoL1 ? 4 : 0;

        public static bool Known(LayerEncoding e) => e == LayerEncoding.YL1Chroma || e == LayerEncoding.MonoL1;
        public static bool Known(ScaleType t) => t == ScaleType.Sqrt || t == ScaleType.Linear;

        /// <summary>The ratio range of component c (0 to 2: Y1 x, y, z; 3: Co; 4: Cg).</summary>
        public static float RatioRange(int c) => c < 3 ? L1Range : c == 3 ? CoRange : CgRange;

        public static byte EncodeLevel(float v, float scale, ScaleType t)
        {
            if (!(v > 0f) || !(scale > 0f)) return 0;
            double x = Math.Min(1.0, (double)v / scale);
            if (t == ScaleType.Sqrt) x = Math.Sqrt(x);
            return (byte)Math.Min(255, (int)Math.Floor(x * 255.0 + 0.5));
        }

        public static float DecodeLevel(byte q, float scale, ScaleType t)
        {
            float x = q / 255f;
            return t == ScaleType.Sqrt ? scale * x * x : scale * x;
        }

        public static byte EncodeRatio(double r, float range, ref int clipped)
        {
            int q = (int)Math.Floor(r / range * 127.0 + 0.5);
            if (q > 127 || q < -127)
            {
                clipped++;
                q = q > 0 ? 127 : -127;
            }
            return (byte)(sbyte)q;
        }

        public static float DecodeRatio(byte q, float range) => (sbyte)q * range / 127f;

        /// <summary>Writes one probe's layer value at dst[at..], against the brick's decoded scale. Negative Y0 and ratios
        /// past their range are clamped and counted.</summary>
        public static void Encode(ProbeSh p, float scale, LayerDesc d, byte[] dst, int at, ref int clipped)
        {
            if (p.Y0 < 0f) clipped++;
            dst[at] = EncodeLevel(p.Y0, scale, d.Scale);
            double inv = p.Y0 > 0f ? 1.0 / p.Y0 : 0.0;
            dst[at + 1] = EncodeRatio(p.Y1.X * inv, L1Range, ref clipped);
            dst[at + 2] = EncodeRatio(p.Y1.Y * inv, L1Range, ref clipped);
            dst[at + 3] = EncodeRatio(p.Y1.Z * inv, L1Range, ref clipped);
            if (d.Encoding == LayerEncoding.YL1Chroma)
            {
                dst[at + 4] = EncodeRatio(p.Co * inv, CoRange, ref clipped);
                dst[at + 5] = EncodeRatio(p.Cg * inv, CgRange, ref clipped);
            }
        }

        public static ProbeSh Decode(byte[] src, int at, float scale, LayerDesc d)
        {
            ProbeSh p;
            p.Y0 = DecodeLevel(src[at], scale, d.Scale);
            p.Y1 = new Vec3(p.Y0 * DecodeRatio(src[at + 1], L1Range), p.Y0 * DecodeRatio(src[at + 2], L1Range),
                p.Y0 * DecodeRatio(src[at + 3], L1Range));
            if (d.Encoding == LayerEncoding.YL1Chroma)
            {
                p.Co = p.Y0 * DecodeRatio(src[at + 4], CoRange);
                p.Cg = p.Y0 * DecodeRatio(src[at + 5], CgRange);
            }
            else
            {
                p.Co = 0f;
                p.Cg = 0f;
            }
            return p;
        }
    }
}
