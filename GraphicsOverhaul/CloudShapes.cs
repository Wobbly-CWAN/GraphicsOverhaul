// Graphics Overhaul: lays out the spheres each cloud is built from (D64). Unity types only, no game types: the editor's
// look-development project compiles this same file.
using UnityEngine;

namespace GraphicsOverhaul
{
    /// <summary>
    /// Builds one cloud as a list of spheres, which Cloud.shader joins with a smooth union. Spheres stay spheres; the look
    /// comes from the layout: a broad bottom of many spheres whose bottoms line up, a dome of bigger ones above, and a crust
    /// of small ones over the upper surface. Local space: metres, y up from the cloud's base, x along its long axis
    /// (downwind for storms). Deterministic for a seed, so every player builds the same cloud. Every sphere moves
    /// continuously with the inputs and the time (the crust swells and shrinks slowly), so a cloud can be rebuilt every
    /// frame and never jumps.
    /// </summary>
    public static class CloudShapes
    {
        public const int MaxSpheres = 64;

        // Cloud.shader's flat base (_GOBaseCut), in the same units (a cumulus's half width): puffs at the edge sit on it
        // rather than poke through it, or from below each one shows its own flat disc (a cluster of bubbles).
        const float BaseCut = 0.17f;

        /// <summary>Spheres are written big ones first: the first <c>core</c> of them make the shape on their own (what a
        /// distant cloud needs); the rest are the crust.</summary>
        public static int CoreOf(int count, int core) => Mathf.Min(count, core);

        /// <summary>A fair-weather cumulus, the cartoon kind (the owner's references): a low heap covered all over in round
        /// puffs, with a flat bottom. Its outline is two or three hills of different heights; puffs are biggest on the hills
        /// and smaller to the edges; big spheres hidden inside fill the body. A turret grows on the main hill only when the
        /// cloud builds up (rain). About three times as long as tall.</summary>
        /// <param name="seed">Picks the cloud.</param>
        /// <param name="width">Half its width across the short axis, in metres.</param>
        /// <param name="aspect">How much longer than wide (1 to about 2.5).</param>
        /// <param name="height">Height of the main hill as a share of <paramref name="width"/> (about 0.9 fair; 1.2 and up
        /// grows the turret).</param>
        /// <param name="time">Seconds; the puffs' slow boiling.</param>
        /// <param name="spheres">Receives the spheres, up to <see cref="MaxSpheres"/>.</param>
        /// <param name="core">How many of them are the big shape (the rest are the surface puffs).</param>
        /// <param name="smooth">0..1: bigger, overlapping puffs (an overcast deck's underside stays calm, not bubble wrap).</param>
        /// <returns>How many spheres were written (xyz centre, w radius).</returns>
        public static int Cumulus(uint seed, float width, float aspect, float height, float time, Vector4[] spheres, out int core, float smooth = 0f)
        {
            var rng = new Rng(seed);
            int n = 0;
            float b = width, a = width * aspect, H = height * b;

            // The outline (u along the length, v across, both -1..1): a tower a little off the middle, and a lower wing on
            // each side, of different heights.
            var hills = new Vector4[3];   // u, v, height share, spread
            for (int k = 0; k < 3; k++)
            {
                float side = k == 0 ? 0f : k == 1 ? -1f : 1f;
                hills[k] = new Vector4(k == 0 ? rng.Range(-0.3f, 0.3f) : side * rng.Range(0.4f, 0.75f), rng.Range(-0.2f, 0.2f),
                                       k == 0 ? 1f : rng.Range(0.4f, 0.65f), k == 0 ? rng.Range(0.36f, 0.48f) : rng.Range(0.4f, 0.6f));
            }
            float Top(float u, float v)
            {
                float rho2 = u * u + v * v, h = 0f;
                for (int k = 0; k < 3; k++)
                {
                    float du = u - hills[k].x, dv = v - hills[k].y;
                    h = Mathf.Max(h, hills[k].z * Mathf.Exp(-(du * du + dv * dv) / (hills[k].w * hills[k].w)));
                }
                return H * Mathf.Max(0.3f, h) * Mathf.Sqrt(Mathf.Clamp01(1f - 0.85f * rho2));
            }

            // The body: big spheres inside the outline, low, so the bottom is one flat cut and the puffs have something to sit on.
            const int nFill = 8;
            for (int k = 0; k < nFill; k++)
            {
                float rho = 0.8f * Mathf.Sqrt((k + rng.Range(0.2f, 0.8f)) / nFill);
                float ang = k * 2.3999632f + rng.Range(-0.4f, 0.4f);
                float u = Mathf.Cos(ang) * rho, v = Mathf.Sin(ang) * rho;
                float top = Top(u, v);
                float r = Mathf.Min(b * 0.55f, Mathf.Max(b * 0.3f, top * 0.6f));
                Add(spheres, ref n, u * (a - r), Mathf.Max(r * 0.35f, top - r * 1.25f), v * (b - r) * 0.85f, r);
            }

            // The turret: two puffs stacked on the main hill, grown by how far the cloud builds past fair weather. Always
            // drawn from the random sequence (nothing jumps); at fair weather they sit inside the heap.
            float build = Mathf.Clamp01((height - 0.9f) / 0.8f);
            for (int k = 0; k < 2; k++)
            {
                float r = b * Mathf.Lerp(0.25f, 0.45f - 0.08f * k, build) * rng.Range(0.9f, 1.1f);
                float y = H * Mathf.Lerp(0.45f, 0.8f + 0.45f * k, build) - r * 0.5f;
                Add(spheres, ref n, (hills[0].x + rng.Range(-0.08f, 0.08f)) * a, Mathf.Max(r * 0.6f, y), hills[0].y * b, r);
            }
            core = n;

            // The puffs: spread over the footprint (a sunflower spiral), each one's top on the outline, poking out by about
            // two thirds of its size; big on the hills, small at the edges. The rim's puffs are the side bulges.
            const int nPuff = 34;
            int puff0 = n;
            for (int k = 0; k < nPuff && n < MaxSpheres; k++)
            {
                float rho = Mathf.Sqrt((k + rng.Range(0.2f, 0.8f)) / nPuff);
                float ang = k * 2.3999632f + rng.Range(-0.3f, 0.3f);
                float u = Mathf.Cos(ang) * rho, v = Mathf.Sin(ang) * rho;
                float top = Top(u, v);
                float period = rng.Range(60f, 180f), phase = rng.Next() * 6.2831853f;
                float boil = Mathf.Lerp(0.85f, 1.08f, 0.5f + 0.5f * Mathf.Sin(time * 6.2831853f / period + phase));
                // Packed skies: the first 20 grow and overlap (a calm underside); the rest shrink away (half the cost).
                float packed = k < 20 ? Mathf.Lerp(1f, 1.7f, smooth) : 1f - smooth;
                float r = b * Mathf.Lerp(0.16f, 0.36f, top / H) * rng.Range(0.8f, 1.2f) * boil * Mathf.Max(0.001f, packed);
                float y = Mathf.Max(BaseCut * b + r * 0.8f, top * rng.Range(0.92f, 1.05f) - r);
                if (r < 0.02f * b) y = top * 0.5f;   // a shrunk puff hides inside
                Add(spheres, ref n, u * (a - r * 0.4f), y, v * (b - r * 0.4f), r);
            }

            // Puffs on the puffs: smaller balls on their upper sides (the cauliflower); none in a packed sky.
            Crust(ref rng, spheres, ref n, puff0, n, 18, 0.35f, 0.55f, 0.15f, 0.3f, time, 1f - smooth);
            return n;
        }

        /// <summary>A cumulonimbus: a broad base, a tower of stacked lobes that leans downwind, a flat anvil on top.</summary>
        /// <param name="radius">The tower's radius in metres.</param>
        /// <param name="seed">Picks the cloud.</param>
        /// <param name="height">From the base to the anvil, in tower radii.</param>
        /// <param name="time">Seconds; the crust's slow boiling.</param>
        /// <param name="spheres">Receives the spheres, up to <see cref="MaxSpheres"/>.</param>
        /// <param name="core">How many of them are the big shape (the rest is crust).</param>
        public static int Cumulonimbus(uint seed, float radius, float height, float time, Vector4[] spheres, out int core)
        {
            var rng = new Rng(seed);
            int n = 0;
            float R = radius;

            const int nBase = 12;
            for (int k = 0; k < nBase; k++)
            {
                float rho = Mathf.Sqrt((k + rng.Range(0.2f, 0.8f)) / nBase);
                float ang = k * 2.3999632f + rng.Range(-0.4f, 0.4f);
                float r = R * rng.Range(0.45f, 0.6f) * Mathf.Lerp(1f, 0.7f, rho);
                Add(spheres, ref n, Mathf.Cos(ang) * rho * 1.6f * R, r * rng.Range(0.85f, 1.0f), Mathf.Sin(ang) * rho * 1.6f * R, r);
            }

            int towerStart = n;
            const int levels = 6;
            for (int i = 0; i < levels; i++)
            {
                float f = (i + 0.5f) / levels;
                float y = R * 0.7f + f * (height - 1.0f * R);
                float ring = R * Mathf.Lerp(0.55f, 0.4f, f);
                float lean = f * f * R * 0.5f;
                for (int k = 0; k < 4; k++)
                {
                    float ang = k * 1.5707963f + i * 0.7f + rng.Range(-0.35f, 0.35f);
                    float r = R * Mathf.Lerp(0.72f, 0.55f, f) * rng.Range(0.85f, 1.1f);
                    Add(spheres, ref n, lean + Mathf.Cos(ang) * ring, y + rng.Range(-0.1f, 0.1f) * R, Mathf.Sin(ang) * ring, r);
                }
            }
            int towerEnd = n;

            // The anvil: one flat layer of overlapping spheres, centres at the same height, spread wide and pushed downwind.
            const int nAnvil = 12;
            for (int k = 0; k < nAnvil; k++)
            {
                float rho = Mathf.Sqrt((k + rng.Range(0.2f, 0.8f)) / nAnvil);
                float ang = k * 2.3999632f + rng.Range(-0.4f, 0.4f);
                float r = R * rng.Range(0.65f, 0.8f) * Mathf.Lerp(1f, 0.8f, rho);
                Add(spheres, ref n, 1.1f * R + Mathf.Cos(ang) * rho * 1.6f * R * 1.3f, height + rng.Range(-0.08f, 0.08f) * R,
                    Mathf.Sin(ang) * rho * 1.6f * R, r);
            }

            core = n;
            Crust(ref rng, spheres, ref n, towerStart, towerEnd, MaxSpheres - n, 0.3f, 0.5f, 0.0f, 0.45f, time);
            return n;
        }

        /// <summary>Local bounds of the first <paramref name="count"/> spheres.</summary>
        public static Bounds BoundsOf(Vector4[] spheres, int count)
        {
            Vector3 min = Vector3.one * float.MaxValue, max = Vector3.one * float.MinValue;
            for (int i = 0; i < count; i++)
            {
                var c = (Vector3)spheres[i];
                var r = Vector3.one * spheres[i].w;
                min = Vector3.Min(min, c - r);
                max = Vector3.Max(max, c + r);
            }
            var bounds = new Bounds();
            bounds.SetMinMax(min, max);
            return bounds;
        }

        // Small spheres on the upper surfaces of spheres [from, to): a random parent, a direction on its upper side, a sphere
        // of radius (rMin..rMax) x the parent's whose centre sits sink x its radius inside the parent's surface. Each swells and shrinks over 1 to 3
        // minutes. The random sequence doesn't depend on any size, so the crust moves continuously.
        static void Crust(ref Rng rng, Vector4[] spheres, ref int n, int from, int to, int count, float rMin, float rMax, float minUp, float sink, float time, float keep = 1f)
        {
            if (to <= from) return;
            for (int k = 0; k < count && n < MaxSpheres; k++)
            {
                Vector4 parent = spheres[from + Mathf.Min(to - from - 1, (int)(rng.Next() * (to - from)))];
                float polar = Mathf.Acos(Mathf.Lerp(1f, minUp, rng.Next()));
                float az = rng.Next() * 6.2831853f;
                var dir = new Vector3(Mathf.Sin(polar) * Mathf.Cos(az), Mathf.Cos(polar), Mathf.Sin(polar) * Mathf.Sin(az));
                float period = rng.Range(60f, 180f), phase = rng.Next() * 6.2831853f;
                float boil = Mathf.Lerp(0.6f, 1.1f, 0.5f + 0.5f * Mathf.Sin(time * 6.2831853f / period + phase));
                float r = parent.w * rng.Range(rMin, rMax) * boil * keep;
                var c = (Vector3)parent + dir * (parent.w - r * sink);
                if (r > 0.01f) Add(spheres, ref n, c.x, c.y, c.z, r);   // after every draw: skipping one moves nothing else
            }
        }

        static void Add(Vector4[] spheres, ref int n, float x, float y, float z, float r)
        {
            if (n < MaxSpheres) spheres[n++] = new Vector4(x, y, z, r);
        }

        // xorshift32: small, fast, the same on every machine.
        struct Rng
        {
            uint _s;
            public Rng(uint seed) { _s = seed * 747796405u + 2891336453u; if (_s == 0) _s = 1; Next(); }
            public float Next() { _s ^= _s << 13; _s ^= _s >> 17; _s ^= _s << 5; return (_s & 0xFFFFFF) / 16777216f; }
            public float Range(float a, float b) => a + (b - a) * Next();
        }
    }
}
