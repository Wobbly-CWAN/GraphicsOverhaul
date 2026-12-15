using System;
using System.Collections.Generic;

namespace GraphicsOverhaul.Bake.Check
{
    /// <summary>splitmix64: the same sequence on every runtime (System.Random's isn't promised).</summary>
    internal sealed class Rng
    {
        private ulong _s;
        public Rng(ulong seed) { _s = seed; }

        public ulong Next()
        {
            ulong z = _s += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }

        public double Uniform() => (Next() >> 11) * (1.0 / (1UL << 53));
        public double Range(double a, double b) => a + (b - a) * Uniform();
        public int Int(int n) => (int)(Next() % (ulong)n);

        public void Shuffle<T>(IList<T> list)
        {
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = Int(i + 1);
                T t = list[i];
                list[i] = list[j];
                list[j] = t;
            }
        }
    }

    internal struct D3
    {
        public double X, Y, Z;
        public D3(double x, double y, double z) { X = x; Y = y; Z = z; }
        public static D3 operator +(D3 a, D3 b) => new D3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static D3 operator -(D3 a, D3 b) => new D3(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static D3 operator *(D3 a, double k) => new D3(a.X * k, a.Y * k, a.Z * k);
        public static D3 operator *(D3 a, D3 b) => new D3(a.X * b.X, a.Y * b.Y, a.Z * b.Z);
        public double Dot(D3 b) => X * b.X + Y * b.Y + Z * b.Z;
        public double Length => Math.Sqrt(Dot(this));
        public D3 Normalized => this * (1.0 / Length);
        public Vec3 F => new Vec3((float)X, (float)Y, (float)Z);
    }

    internal sealed class Box
    {
        public D3 Min, Max, Albedo;
        /// <summary>Radiance of its vertical faces at night (lit windows), or zero.</summary>
        public D3 Emission;
    }

    internal struct PointLight
    {
        public D3 Pos, Color;
    }

    internal struct Hit
    {
        public bool Any;
        public double T;
        public D3 P, N, Albedo, Emission;
    }

    /// <summary>
    /// A 400 m x 400 m stand-in for a stretch of the island: rolling terrain, a town of box buildings on a 40 m street grid
    /// (the west 60%), fences, trees and sheds on open land, lamp posts at the crossings and a few coloured placed lights.
    /// It gives the probe lattice a realistic occupancy (cells touched by surfaces, r7-bake.md section 1.2's rule) and, traced,
    /// a proxy bake with real occlusion edges and colour changes for the size measurement.
    /// </summary>
    internal sealed class Scene
    {
        public const double Spacing = 8, X0 = -200, Z0 = -200, Size = 400, TownEdge = 40;
        private const int N = 401;   // the height grid, 1 m
        private readonly float[] _h = new float[N * N];
        public readonly List<Box> Boxes = new List<Box>();
        public readonly List<PointLight> Lamps = new List<PointLight>(), Placed = new List<PointLight>();

        public Scene(ulong seed)
        {
            for (int zi = 0; zi < N; zi++)
                for (int xi = 0; xi < N; xi++)
                    _h[zi * N + xi] = (float)BaseHeight(X0 + xi, Z0 + zi);
            var rng = new Rng(seed);
            var palette = new[]
            {
                new D3(0.80, 0.32, 0.25), new D3(0.90, 0.80, 0.50), new D3(0.40, 0.60, 0.80), new D3(0.85, 0.85, 0.80),
                new D3(0.55, 0.75, 0.45), new D3(0.70, 0.55, 0.40), new D3(0.95, 0.65, 0.70), new D3(0.35, 0.35, 0.40),
            };
            // The town: blocks between 12 m streets on a 40 m grid.
            for (double bx = X0; bx < TownEdge - 1; bx += 40)
                for (double bz = Z0; bz < Z0 + Size - 1; bz += 40)
                {
                    int parts = 1 + rng.Int(3);
                    double x = bx + 6, w = 28.0 / parts;
                    for (int p = 0; p < parts; p++)
                    {
                        double x0 = x + p * w + rng.Range(0, 2), x1 = x + (p + 1) * w - rng.Range(0, 2);
                        double z0 = bz + 6 + rng.Range(0, 4), z1 = bz + 34 - rng.Range(0, 4);
                        double ground = Math.Min(Math.Min(Height(x0, z0), Height(x1, z0)), Math.Min(Height(x0, z1), Height(x1, z1)));
                        double top = Math.Max(Math.Max(Height(x0, z0), Height(x1, z0)), Math.Max(Height(x0, z1), Height(x1, z1))) + rng.Range(6, 28);
                        var b = new Box { Min = new D3(x0, ground - 0.5, z0), Max = new D3(x1, top, z1), Albedo = palette[rng.Int(palette.Length)] };
                        if (rng.Uniform() < 0.4) b.Emission = new D3(1.0, 0.78, 0.5) * 0.6;
                        Boxes.Add(b);
                    }
                    double lx = bx + 6.5, lz = bz + 6.5;   // a lamp on the block's corner
                    Lamps.Add(new PointLight { Pos = new D3(lx, Height(lx, lz) + 5.5, lz), Color = new D3(1, 1, 1) });
                }
            int buildings = Boxes.Count;
            for (int i = 0; i < 20; i++)
            {
                var b = Boxes[rng.Int(buildings)];
                double x = rng.Uniform() < 0.5 ? b.Min.X - 1 : b.Max.X + 1, z = rng.Range(b.Min.Z, b.Max.Z);
                var c = palette[rng.Int(palette.Length)];
                Placed.Add(new PointLight { Pos = new D3(x, Height(x, z) + 3, z), Color = c * 3.0 });
            }
            // Open land: fences, trees (trunk and canopy), sheds.
            for (int i = 0; i < 30; i++)
            {
                double x = rng.Range(TownEdge + 10, X0 + Size - 15), z = rng.Range(Z0 + 5, Z0 + Size - 15), l = rng.Range(8, 16);
                bool alongX = rng.Uniform() < 0.5;
                double h = Height(x, z);
                Boxes.Add(new Box { Min = new D3(x, h - 0.2, z), Max = new D3(x + (alongX ? l : 0.2), h + 1.4, z + (alongX ? 0.2 : l)), Albedo = new D3(0.5, 0.4, 0.3) });
            }
            for (int i = 0; i < 70; i++)
            {
                double x = rng.Range(TownEdge + 5, X0 + Size - 5), z = rng.Range(Z0 + 5, Z0 + Size - 5), h = Height(x, z), r = rng.Range(1.5, 3);
                Boxes.Add(new Box { Min = new D3(x - 0.25, h - 0.2, z - 0.25), Max = new D3(x + 0.25, h + 3, z + 0.25), Albedo = new D3(0.3, 0.2, 0.12) });
                Boxes.Add(new Box { Min = new D3(x - r, h + 3, z - r), Max = new D3(x + r, h + 3 + 2 * r, z + r), Albedo = new D3(0.12, 0.25, 0.08) });
            }
            for (int i = 0; i < 8; i++)
            {
                double x = rng.Range(TownEdge + 10, X0 + Size - 10), z = rng.Range(Z0 + 10, Z0 + Size - 10), h = Height(x, z);
                Boxes.Add(new Box { Min = new D3(x, h - 0.3, z), Max = new D3(x + 5, h + 3, z + 4), Albedo = palette[rng.Int(palette.Length)] });
            }
        }

        private static double BaseHeight(double x, double z)
        {
            double h = 18 + 7 * Math.Sin(0.031 * x + 0.4) * Math.Cos(0.023 * z) + 3 * Math.Sin(0.071 * x + 0.053 * z) + 1.5 * Math.Sin(0.13 * x - 0.11 * z);
            double t = Math.Max(0, Math.Min(1, (TownEdge + 20 - x) / 40));   // flatter in the town
            return h + (14 + 0.5 * Math.Sin(0.05 * z) - h) * 0.85 * t;
        }

        public double Height(double x, double z)
        {
            double fx = Math.Max(0, Math.Min(N - 1.001, x - X0)), fz = Math.Max(0, Math.Min(N - 1.001, z - Z0));
            int xi = (int)fx, zi = (int)fz;
            double tx = fx - xi, tz = fz - zi;
            double a = _h[zi * N + xi], b = _h[zi * N + xi + 1], c = _h[(zi + 1) * N + xi], d = _h[(zi + 1) * N + xi + 1];
            return (a + (b - a) * tx) * (1 - tz) + (c + (d - c) * tx) * tz;
        }

        private D3 TerrainNormal(double x, double z)
        {
            double dx = Height(x + 0.5, z) - Height(x - 0.5, z), dz = Height(x, z + 0.5) - Height(x, z - 0.5);
            return new D3(-dx, 1, -dz).Normalized;
        }

        private D3 TerrainAlbedo(double x, double z)
        {
            if (x < TownEdge)
            {
                double sx = ((x - X0) % 40 + 40) % 40, sz = ((z - Z0) % 40 + 40) % 40;
                if (sx < 6 || sx > 34 || sz < 6 || sz > 34) return new D3(0.2, 0.2, 0.21);   // street
                return new D3(0.35, 0.33, 0.3);                                               // paving
            }
            double s = 0.5 + 0.5 * Math.Sin(0.045 * x + 1.3) * Math.Cos(0.037 * z);
            return new D3(0.16 + 0.3 * s * s, 0.27 + 0.12 * s * s, 0.08 + 0.2 * s * s);         // grass to sand
        }

        public bool Inside(D3 p)
        {
            if (p.Y < Height(p.X, p.Z)) return true;
            foreach (var b in Boxes)
                if (p.X > b.Min.X && p.X < b.Max.X && p.Y > b.Min.Y && p.Y < b.Max.Y && p.Z > b.Min.Z && p.Z < b.Max.Z) return true;
            return false;
        }

        public Hit Trace(D3 o, D3 d, double maxT)
        {
            var best = new Hit { T = maxT };
            foreach (var b in Boxes)
            {
                double t0 = 0, t1 = best.T;
                int axis = -1;
                bool ok = true;
                for (int a = 0; a < 3 && ok; a++)
                {
                    double oa = a == 0 ? o.X : a == 1 ? o.Y : o.Z, da = a == 0 ? d.X : a == 1 ? d.Y : d.Z;
                    double mn = a == 0 ? b.Min.X : a == 1 ? b.Min.Y : b.Min.Z, mx = a == 0 ? b.Max.X : a == 1 ? b.Max.Y : b.Max.Z;
                    if (Math.Abs(da) < 1e-12)
                    {
                        if (oa < mn || oa > mx) ok = false;
                        continue;
                    }
                    double ta = (mn - oa) / da, tb = (mx - oa) / da;
                    if (ta > tb) { double t = ta; ta = tb; tb = t; }
                    if (ta > t0) { t0 = ta; axis = a; }
                    if (tb < t1) t1 = tb;
                    if (t0 > t1) ok = false;
                }
                if (!ok) continue;
                if (axis < 0)
                {
                    // Starting inside: a black backface right away (an invalid probe's view).
                    best = new Hit { Any = true, T = 1e-4, P = o, N = d * -1, Albedo = default, Emission = default };
                    continue;
                }
                var n = new D3(axis == 0 ? -Math.Sign(d.X) : 0, axis == 1 ? -Math.Sign(d.Y) : 0, axis == 2 ? -Math.Sign(d.Z) : 0);
                best = new Hit { Any = true, T = t0, P = o + d * t0, N = n, Albedo = b.Albedo, Emission = axis == 1 ? default : b.Emission };
            }
            // The terrain, marched with steps that shrink near the surface, then bisected.
            double tp = 0, tt = 0;
            while (tt < best.T)
            {
                var p = o + d * tt;
                double above = p.Y - Height(p.X, p.Z);
                if (above < 0)
                {
                    if (tt == 0)
                    {
                        best = new Hit { Any = true, T = 1e-4, P = o, N = d * -1 };
                        break;
                    }
                    double lo = tp, hi = tt;
                    for (int i = 0; i < 10; i++)
                    {
                        double mid = 0.5 * (lo + hi);
                        var q = o + d * mid;
                        if (q.Y < Height(q.X, q.Z)) hi = mid;
                        else lo = mid;
                    }
                    var h = o + d * hi;
                    best = new Hit { Any = true, T = hi, P = h, N = TerrainNormal(h.X, h.Z), Albedo = TerrainAlbedo(h.X, h.Z) };
                    break;
                }
                tp = tt;
                tt += Math.Max(0.4, Math.Min(4.0, above * 0.6));
            }
            return best;
        }

        /// <summary>The probe lattice: corners of the 8 m cells that the surfaces, pushed a third of a spacing along their
        /// normals, pass through (r7-bake.md section 1.2's count, here on the stand-in).</summary>
        public List<(int I, int J, int K)> Lattice()
        {
            double push = Spacing / 3;
            var set = new HashSet<(int, int, int)>();
            int i0 = (int)Math.Floor(X0 / Spacing), i1 = (int)Math.Floor((X0 + Size) / Spacing) - 1;
            int k0 = (int)Math.Floor(Z0 / Spacing), k1 = (int)Math.Floor((Z0 + Size) / Spacing) - 1;
            void Mark(int i, int j, int k)
            {
                for (int c = 0; c < 8; c++) set.Add((i + (c & 1), j + ((c >> 1) & 1), k + (c >> 2)));
            }
            for (int i = i0; i <= i1; i++)
                for (int k = k0; k <= k1; k++)
                {
                    double lo = double.MaxValue, hi = double.MinValue;
                    for (int s = 0; s <= 4; s++)
                        for (int t = 0; t <= 4; t++)
                        {
                            double h = Height(i * Spacing + s * Spacing / 4, k * Spacing + t * Spacing / 4) + push;
                            lo = Math.Min(lo, h);
                            hi = Math.Max(hi, h);
                        }
                    for (int j = (int)Math.Floor(lo / Spacing); j <= (int)Math.Floor(hi / Spacing); j++) Mark(i, j, k);
                }
            foreach (var b in Boxes)
            {
                // The box grown by the push; cells it overlaps without lying wholly inside the original box.
                D3 mn = b.Min - new D3(push, push, push), mx = b.Max + new D3(push, push, push);
                for (int i = (int)Math.Floor(mn.X / Spacing); i <= (int)Math.Floor(mx.X / Spacing); i++)
                    for (int j = (int)Math.Floor(mn.Y / Spacing); j <= (int)Math.Floor(mx.Y / Spacing); j++)
                        for (int k = (int)Math.Floor(mn.Z / Spacing); k <= (int)Math.Floor(mx.Z / Spacing); k++)
                        {
                            if (i < i0 || i > i1 || k < k0 || k > k1) continue;
                            bool inside = i * Spacing >= b.Min.X && (i + 1) * Spacing <= b.Max.X && j * Spacing >= b.Min.Y
                                && (j + 1) * Spacing <= b.Max.Y && k * Spacing >= b.Min.Z && (k + 1) * Spacing <= b.Max.Z;
                            if (!inside) Mark(i, j, k);
                        }
            }
            var list = new List<(int, int, int)>(set);
            list.Sort();
            return list;
        }
    }

    /// <summary>A probe volume being built: dense 64-probe bricks, compacted to the writer's input per chunk.</summary>
    internal sealed class Volume
    {
        public readonly LayerDesc[] Layers;
        public readonly Dictionary<BrickCoord, Dense> Bricks = new Dictionary<BrickCoord, Dense>();

        internal sealed class Dense
        {
            public ulong Occ;
            public readonly ProbeFlags[] Flags = new ProbeFlags[BakeFormat.BrickProbes];
            public ProbeSh[][] L;
        }

        public Volume(LayerDesc[] layers) { Layers = layers; }

        public void Set(int i, int j, int k, ProbeFlags flags, ProbeSh[] layers)
        {
            var c = BrickCoord.OfLattice(i, j, k);
            if (!Bricks.TryGetValue(c, out var d))
            {
                d = new Dense { L = new ProbeSh[Layers.Length][] };
                for (int l = 0; l < Layers.Length; l++) d.L[l] = new ProbeSh[BakeFormat.BrickProbes];
                Bricks[c] = d;
            }
            int bit = BrickCoord.BitOfLattice(i, j, k);
            d.Occ |= 1UL << bit;
            d.Flags[bit] = flags;
            for (int l = 0; l < Layers.Length; l++) d.L[l][bit] = layers[l];
        }

        public BrickInput Input(BrickCoord c)
        {
            var d = Bricks[c];
            int n = BakeFormat.PopCount(d.Occ);
            var flags = new ProbeFlags[n];
            var layers = new ProbeSh[Layers.Length][];
            for (int l = 0; l < Layers.Length; l++) layers[l] = new ProbeSh[n];
            for (int b = 0, at = 0; b < BakeFormat.BrickProbes; b++)
            {
                if ((d.Occ & (1UL << b)) == 0) continue;
                flags[at] = d.Flags[b];
                for (int l = 0; l < Layers.Length; l++) layers[l][at] = d.L[l][b];
                at++;
            }
            return new BrickInput(c, d.Occ, flags, layers);
        }

        /// <summary>Bricks per 100 m game chunk, each brick in the chunk holding its centre (the rule this check assumes;
        /// r7 leaves it open).</summary>
        public SortedDictionary<(int, int), List<BrickCoord>> ByChunk(double spacing, double chunk = 100)
        {
            var r = new SortedDictionary<(int, int), List<BrickCoord>>();
            double brick = spacing * BakeFormat.BrickSide;
            foreach (var c in Bricks.Keys)
            {
                var key = ((int)Math.Floor((c.X * brick + brick / 2) / chunk), (int)Math.Floor((c.Z * brick + brick / 2) / chunk));
                if (!r.TryGetValue(key, out var list)) r[key] = list = new List<BrickCoord>();
                list.Add(c);
            }
            foreach (var l in r.Values) l.Sort();
            return r;
        }

        public int ProbeCount
        {
            get
            {
                int n = 0;
                foreach (var d in Bricks.Values) n += BakeFormat.PopCount(d.Occ);
                return n;
            }
        }
    }

    /// <summary>The two volumes on the scene's lattice: analytic (the round trip's known values) and traced (the size proxy).</summary>
    internal static class Volumes
    {
        private const double Y00 = 0.282095, Y1 = 0.488603;

        /// <summary>L0 a known function of position per layer, L1 a known direction per layer with a magnitude that sweeps
        /// most of the ratio range, chroma sweeping its range, every 13th probe (by a position hash) invalid.</summary>
        public static Volume Analytic(List<(int I, int J, int K)> lattice)
        {
            var layers = LayerDesc.Outdoor();
            var v = new Volume(layers);
            var lamps = new[] { new D3(-150, 20, -120), new D3(-60, 18, 40), new D3(10, 22, 150), new D3(120, 26, -40) };
            foreach (var (i, j, k) in lattice)
            {
                double x = i * Scene.Spacing, y = j * Scene.Spacing, z = k * Scene.Spacing;
                var vals = new ProbeSh[layers.Length];
                for (int l = 0; l < layers.Length; l++)
                {
                    double y0;
                    switch (layers[l].Kind)
                    {
                        case LayerKind.SkyVisibility: y0 = 3.5449 * (0.5 + 0.45 * Math.Sin(0.03 * x + 0.02 * z) * Math.Cos(0.05 * y)); break;
                        case LayerKind.LampPosts:
                        case LayerKind.PlacedLights:
                            y0 = 0;
                            foreach (var lp in lamps) y0 += (layers[l].Kind == LayerKind.LampPosts ? 2.0 : 0.5) / (1 + (new D3(x, y, z) - lp).Dot(new D3(x, y, z) - lp) / 16);
                            break;
                        case LayerKind.Emission: y0 = Math.Max(0, Math.Sin(0.03 * x) * Math.Cos(0.03 * z)) * 0.8; break;
                        default: y0 = (0.3 + 0.1 * l) * (1.1 + 0.5 * Math.Sin(0.05 * x + l) * Math.Cos(0.04 * z - 0.7 * l) + 0.3 * Math.Sin(0.09 * y + 0.3 * l)); break;
                    }
                    double a = 0.9 * l + 0.3, b = 0.6 * l - 0.4;
                    var dir = new D3(Math.Cos(a) * Math.Cos(b), Math.Sin(b), Math.Sin(a) * Math.Cos(b)).Normalized;
                    double m = (layers[l].Encoding == LayerEncoding.MonoL1 ? 0.85 : 0.95) + (layers[l].Encoding == LayerEncoding.MonoL1 ? 0.8 : 0.9) * Math.Sin(0.07 * x + 0.05 * z + l);
                    var p = new ProbeSh { Y0 = (float)y0, Y1 = (dir * (y0 * m)).F };
                    if (layers[l].Encoding == LayerEncoding.YL1Chroma)
                    {
                        p.Co = (float)(y0 * 1.9 * Math.Sin(0.02 * x + 0.5 * l));
                        p.Cg = (float)(y0 * 0.95 * Math.Cos(0.03 * z + 0.2 * l));
                    }
                    vals[l] = p;
                }
                uint h = (uint)(i * 73856093 ^ j * 19349663 ^ k * 83492791);
                v.Set(i, j, k, new ProbeFlags((byte)(h >> 8), h % 13 != 0), vals);
            }
            return v;
        }

        /// <summary>
        /// A proxy bake: fixed directions per probe (48 unless --rays says otherwise), traced against the scene. Keys are one bounce of a unit white sun at each
        /// arc angle (shadowed at the hit), V the escaping directions, S one bounce of a uniform unit sky, P and Q one bounce of
        /// the lamps and placed lights, M the lit windows seen. Inside probes take a virtual offset of up to 0.45 spacing, else
        /// stay invalid. Projected to L1 in Unity's form and reduced to Y-L1 + chroma-L0.
        /// </summary>
        public static Volume Traced(Scene s, List<(int I, int J, int K)> lattice, int rays, out int invalid)
        {
            var layers = LayerDesc.Outdoor();
            var v = new Volume(layers);
            int K = rays;
            var dirs = new D3[K];
            double golden = Math.PI * (3 - Math.Sqrt(5));
            for (int i = 0; i < K; i++)
            {
                double y = 1 - 2 * (i + 0.5) / K, r = Math.Sqrt(1 - y * y);
                dirs[i] = new D3(r * Math.Cos(i * golden), y, r * Math.Sin(i * golden));
            }
            var keys = new D3[BakeFormat.KeyAngles.Length];
            double inv2 = 1 / Math.Sqrt(2);
            for (int k = 0; k < keys.Length; k++)
            {
                double th = BakeFormat.KeyAngles[k] * Math.PI / 180;
                keys[k] = new D3(-inv2 * Math.Cos(th), Math.Sin(th), -inv2 * Math.Cos(th));
            }
            double dw = 4 * Math.PI / K;
            var offsets = new List<D3>();
            foreach (double dist in new[] { 1.0, 2.0, 3.0, 0.45 * Scene.Spacing })
                foreach (var ax in new[] { new D3(0, 1, 0), new D3(1, 0, 0), new D3(-1, 0, 0), new D3(0, 0, 1), new D3(0, 0, -1), new D3(0, -1, 0) })
                    offsets.Add(ax * dist);
            invalid = 0;
            int nl = layers.Length;
            var l00 = new D3[nl];
            var l1 = new D3[nl, 3];   // [layer, channel] the L1 vector
            var hits = new Hit[K];
            var done = new Dictionary<(int, int, int), (ProbeSh[] Vals, ProbeFlags Flags)>();
            foreach (var (i, j, k) in lattice)
            {
                var p = new D3(i * Scene.Spacing, j * Scene.Spacing, k * Scene.Spacing);
                bool valid = true;
                if (s.Inside(p))
                {
                    valid = false;
                    foreach (var o in offsets)
                        if (!s.Inside(p + o)) { p = p + o; valid = true; break; }
                }
                if (!valid) invalid++;
                for (int d = 0; d < K; d++) hits[d] = s.Trace(p, dirs[d], 150);
                Array.Clear(l00, 0, nl);
                Array.Clear(l1, 0, l1.Length);
                for (int d = 0; d < K; d++)
                {
                    var h = hits[d];
                    var dir = dirs[d];
                    for (int l = 0; l < nl; l++)
                    {
                        D3 L = default;
                        var kind = layers[l].Kind;
                        if (kind == LayerKind.SkyVisibility)
                        {
                            if (!h.Any && dir.Y > 0) L = new D3(1, 1, 1);
                        }
                        else if (h.Any)
                        {
                            var rho = h.Albedo * (1 / Math.PI);
                            switch (kind)
                            {
                                case LayerKind.Key:
                                {
                                    var sun = keys[layers[l].Index];
                                    double c = h.N.Dot(sun);
                                    if (c > 0 && !s.Trace(h.P + h.N * 0.05, sun, 100).Any) L = rho * c;
                                    break;
                                }
                                case LayerKind.SkyBounce: L = rho * (0.5 * (1 + h.N.Y)); break;
                                case LayerKind.LampPosts: L = rho * Lit(s.Lamps, h); break;
                                case LayerKind.PlacedLights: L = rho * Lit(s.Placed, h); break;
                                case LayerKind.Emission: L = h.Emission; break;
                            }
                        }
                        if (L.X == 0 && L.Y == 0 && L.Z == 0) continue;
                        l00[l] = l00[l] + L * (Y00 * dw);
                        l1[l, 0] = l1[l, 0] + dir * (L.X * Y1 * dw);
                        l1[l, 1] = l1[l, 1] + dir * (L.Y * Y1 * dw);
                        l1[l, 2] = l1[l, 2] + dir * (L.Z * Y1 * dw);
                    }
                }
                var vals = new ProbeSh[nl];
                for (int l = 0; l < nl; l++)
                {
                    if (layers[l].Kind == LayerKind.SkyVisibility)
                    {
                        // Orthonormal coefficients, for the SH product with the sky at runtime.
                        vals[l] = new ProbeSh { Y0 = (float)l00[l].X, Y1 = l1[l, 0].F };
                        continue;
                    }
                    double a0 = Math.PI * Y00, a1 = 2 * Math.PI / 3 * Y1;   // to irradiance, in Unity's form
                    vals[l] = ProbeSh.FromRgb((float)(l00[l].X * a0), (float)(l00[l].Y * a0), (float)(l00[l].Z * a0),
                        (l1[l, 0] * a1).F, (l1[l, 1] * a1).F, (l1[l, 2] * a1).F);
                }
                byte oct = 0;
                for (int o = 0; o < 8; o++)
                {
                    var dir = new D3((o & 1) != 0 ? 1 : -1, (o & 2) != 0 ? 1 : -1, (o & 4) != 0 ? 1 : -1).Normalized;
                    if (!s.Trace(p, dir, Scene.Spacing * 0.866).Any) oct |= (byte)(1 << o);
                }
                done[(i, j, k)] = (vals, new ProbeFlags(oct, valid));
            }
            // Invalid probes carry the mean of their valid neighbours, as a bake-time dilation would store them.
            foreach (var kv in done)
            {
                var (vals, flags) = kv.Value;
                if (!flags.Valid)
                {
                    var sum = new ProbeSh[nl];
                    int n = 0;
                    var (i, j, k) = kv.Key;
                    for (int d = 0; d < 27; d++)
                    {
                        if (d == 13 || !done.TryGetValue((i + d % 3 - 1, j + d / 3 % 3 - 1, k + d / 9 - 1), out var nb) || !nb.Flags.Valid) continue;
                        n++;
                        for (int l = 0; l < nl; l++)
                        {
                            var a = nb.Vals[l];
                            sum[l].Y0 += a.Y0;
                            sum[l].Y1 = new Vec3(sum[l].Y1.X + a.Y1.X, sum[l].Y1.Y + a.Y1.Y, sum[l].Y1.Z + a.Y1.Z);
                            sum[l].Co += a.Co;
                            sum[l].Cg += a.Cg;
                        }
                    }
                    if (n > 0)
                    {
                        float w = 1f / n;
                        for (int l = 0; l < nl; l++)
                            vals[l] = new ProbeSh { Y0 = sum[l].Y0 * w, Y1 = new Vec3(sum[l].Y1.X * w, sum[l].Y1.Y * w, sum[l].Y1.Z * w), Co = sum[l].Co * w, Cg = sum[l].Cg * w };
                    }
                }
                v.Set(kv.Key.Item1, kv.Key.Item2, kv.Key.Item3, flags, vals);
            }
            return v;
        }

        /// <summary>The same volume with every invalid probe's data zeroed (dilation left to the upload).</summary>
        public static Volume InvalidZeroed(Volume src)
        {
            var o = new Volume(src.Layers);
            foreach (var kv in src.Bricks)
                for (int bit = 0; bit < BakeFormat.BrickProbes; bit++)
                {
                    if ((kv.Value.Occ & (1UL << bit)) == 0) continue;
                    var f = kv.Value.Flags[bit];
                    var vals = new ProbeSh[src.Layers.Length];
                    for (int l = 0; l < vals.Length; l++) vals[l] = f.Valid ? kv.Value.L[l][bit] : default;
                    int sd = BakeFormat.BrickSide;
                    o.Set(kv.Key.X * sd + (bit & 3), kv.Key.Y * sd + ((bit >> 2) & 3), kv.Key.Z * sd + (bit >> 4), f, vals);
                }
            return o;
        }

        /// <summary>The lights' irradiance at the hit, per channel (unshadowed, as the game's lights are).</summary>
        private static D3 Lit(List<PointLight> lights, Hit h)
        {
            D3 e = default;
            foreach (var lp in lights)
            {
                var d = lp.Pos - h.P;
                double r2 = d.Dot(d);
                if (r2 > 900) continue;
                double r = Math.Sqrt(r2), c = h.N.Dot(d) / r;
                if (c <= 0) continue;
                double f = 1 - r2 * r2 / 810000.0;   // a smooth cut at 30 m
                e = e + lp.Color * (c / Math.Max(r2, 0.25) * f * f);
            }
            return e;
        }
    }
}
