// Graphics Overhaul: the clouds the mod manages (D64). Unity types only, no game types: the editor's look-development
// project compiles this same file.
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaul
{
    /// <summary>One cloud: where it is, how big, and its spheres (built at unit size, scaled by <see cref="Scale"/>).</summary>
    public sealed class Cloud
    {
        public Vector3 Position;          // world, the centre of its base
        public float Yaw;                 // radians; local +x points along (cos, 0, sin)
        public float Scale;               // metres per local unit
        public float Fade;                // 0..1, for coming and going
        public float Dark;                // 0..1, rain-heavy darkening of the lower cloud
        public readonly Vector4[] Spheres = new Vector4[CloudShapes.MaxSpheres];
        public int Count;
        public int Phase;                 // which of every 8 frames its shape is rebuilt on
        public float SortKey;             // squared distance from the eye being drawn for
        public int Core;                  // the first Core spheres are the big shape; enough for a distant cloud
        public Bounds LocalBounds;        // in local units
        internal long Key;
        internal int LastSeen;
    }

    /// <summary>
    /// The sky's clouds: a jittered grid of cumulus cells and a coarse grid of storm cells, drifting with the wind. Which
    /// cells hold a cloud, how big it is and how dark follow <see cref="Density"/> and <see cref="Storminess"/>; each cloud
    /// also builds and thins over its own slow cycle. Every value is a function of the seed and the time, so every player
    /// sees the same sky for the same clock.
    /// </summary>
    public sealed class CloudField
    {
        public float Density = 0.4f;            // 0 clear .. 1 every cell taken
        public float Storminess;                // 0 fair .. 1 thunderstorm
        public float Overcast;                  // 0 .. 1: big flat clouds packed together until they fill the sky
        public bool Cumuli = true;              // false: storm cells only (look development)
        public float SizeBias = 1f;             // x the clouds' size
        public float CumulusScale = 0.8f;       // the owner's pick (2026-12-14): 80% of the first size; packed skies stay closed
        public float HeightBias = 1f;           // x how tall they build
        public Vector2 Wind = new Vector2(6f, 2f);   // metres a second
        public float CellSize = 2600f;
        public float BaseHeight = 2000f;   // owner: a bit higher
        // Rain clouds hang lower: the base drops to 75% as the sky turns to rain and storm.
        private float Base => BaseHeight * Mathf.Lerp(1f, 0.75f, Mathf.Clamp01(Storminess * 2f));
        public float Range = 28000f;            // clouds further than this from the viewer aren't drawn
        public float StormCell = 16000f;
        public float StormRadius = 1900f;
        public float StormHeight = 8000f;
        public uint Seed = 12345;

        public readonly List<Cloud> Visible = new List<Cloud>();
        readonly Dictionary<long, Cloud> _clouds = new Dictionary<long, Cloud>();
        readonly List<long> _stale = new List<long>();
        int _frame;
        float _cumulusRange;

        /// <summary>Works out which clouds exist around <paramref name="viewer"/> at <paramref name="time"/> seconds.</summary>
        public void Update(Vector3 viewer, float time)
        {
            _frame++;
            Visible.Clear();
            var drift = Wind * time;
            var centre = new Vector2(viewer.x, viewer.z) - drift;   // the viewer in the field's (drifting) frame

            // Packed into an overcast, far clouds sit behind nearer ones: draw the cumulus less far out.
            // Packed and stormy skies end sooner: the low sky there is haze (Sky.shader), and far packed clouds cost the most.
            _cumulusRange = Mathf.Lerp(Range, Range * 0.4f, Mathf.Max(Overcast, Storminess * 0.8f));
            int reach = Mathf.CeilToInt(_cumulusRange / CellSize) + 1;
            int cx = Mathf.FloorToInt(centre.x / CellSize), cz = Mathf.FloorToInt(centre.y / CellSize);
            if (Cumuli)
                for (int j = cz - reach; j <= cz + reach; j++)
                    for (int i = cx - reach; i <= cx + reach; i++)
                    {
                        Cumulus(i, j, 0, drift, centre, time);
                        Cumulus(i, j, 1, drift, centre, time);
                    }

            if (Storminess > 0.001f)
            {
                int sreach = Mathf.CeilToInt(Range / StormCell) + 1;
                int sx = Mathf.FloorToInt(centre.x / StormCell), sz = Mathf.FloorToInt(centre.y / StormCell);
                for (int j = sz - sreach; j <= sz + sreach; j++)
                    for (int i = sx - sreach; i <= sx + sreach; i++)
                        Storm(i, j, drift, centre, time);
            }

            // Forget clouds that have been gone for a while.
            _stale.Clear();
            foreach (var kv in _clouds) if (_frame - kv.Value.LastSeen > 120) _stale.Add(kv.Key);
            foreach (var k in _stale) _clouds.Remove(k);
        }

        // Each cell holds a main cloud (sub 0) and, in about a third of cells, a small extra one (sub 1), so the clouds
        // don't sit in rows.
        void Cumulus(int i, int j, int sub, Vector2 drift, Vector2 centre, float time)
        {
            var r = sub == 0 ? Hash4(i, j, Seed) : Hash4(i * 3 + 1, j * 5 + 2, Seed ^ 0x5A7E11u);
            // Packed skies keep one cloud a cell, grown to touch its neighbours: two per cell stack into many layers of boxes
            // towards the horizon, and every box is a march (cost).
            if (sub == 1 && Hash4(j, i, Seed ^ 0x1234567u).x > Mathf.Lerp(0.35f, 0f, Overcast)) return;
            float wet = Mathf.Max(Density, Storminess);
            float cover = Mathf.Lerp(Mathf.Lerp(0.12f, 0.95f, wet), 1.08f, Overcast);   // overcast: every cell
            float present = Mathf.Clamp01((cover - r.x) / 0.08f);
            if (present <= 0f) return;
            float spread = 0.8f;   // centres anywhere in the middle 80% of the cell, either way
            var at = new Vector2((i + 0.5f + (r.y - 0.5f) * spread) * CellSize, (j + 0.5f + (r.z - 0.5f) * spread) * CellSize);
            float dist = (at - centre).magnitude;
            if (dist > _cumulusRange) return;

            float period = Mathf.Lerp(420f, 900f, r.w);   // builds and thins over 7 to 15 minutes
            float life = 0.5f + 0.5f * Mathf.Sin(time * 6.2831853f / period + r.y * 6.2831853f);
            // Sizes are skewed: mostly small puffs, some medium, now and then a big one (about 1:6 from smallest to biggest);
            // the extra clouds are small. Bigger clouds build taller, small ones stay flat.
            float size = sub == 0 ? 0.07f + 0.38f * Mathf.Pow(r.w, 2.5f) : 0.05f + 0.1f * r.w;
            // Overcast: big and even, so neighbours touch into a ceiling (a cell is 2.6 km).
            size = Mathf.Lerp(size, sub == 0 ? 0.55f + 0.2f * r.w : 0.32f + 0.14f * r.w, Overcast);
            // A cloud that's coming or going grows from (or shrinks to) a small puff rather than fading like a ghost.
            float width = CellSize * size * Mathf.Lerp(0.75f, 1.05f, life) * Mathf.Lerp(1f, 1.35f, wet) * SizeBias * Mathf.Lerp(CumulusScale, 1f, Mathf.Clamp01(Overcast / 0.6f))
                          * Mathf.Lerp(0.25f, 1f, present);
            // Packed: no wider than about a cell, so neighbours touch rather than pile up (every cloud a pixel sees is a march:
            // a storm deck of clouds two to four deep cost 25 ms and looked no different).
            width = Mathf.Min(width, CellSize * Mathf.Lerp(10f, Mathf.Lerp(0.95f, 1.15f, Storminess), Mathf.Clamp01(Overcast / 0.6f)));   // storms: bigger
            var r2 = Hash4(i + 7919 + sub * 31, j - 104729, Seed);
            // Overcast clouds pack by size, not length: long ones blend their puffs into sausages.
            float aspect = Mathf.Lerp(Mathf.Lerp(1.3f, 2.2f, r2.x), Mathf.Lerp(1.3f, 1.9f, r2.x), Overcast);   // fair: wide, like the owner's references
            float fair = Mathf.Lerp(0.75f, 1.05f, Mathf.SmoothStep(0f, 1f, (size - 0.08f) / 0.27f)) + (r2.y - 0.5f) * 0.15f;   // about a third as tall as long
            fair = Mathf.Lerp(fair, Mathf.Lerp(0.45f, 0.65f, r2.y), Overcast);   // overcast clouds are flat, stratocumulus
            // Storms build the cumulus up into towers; packed into a storm deck they stay lower (the storm cells are the towers).
            float height = Mathf.Lerp(fair, Mathf.Lerp(1.4f, 2.0f, r2.y), Storminess * (1f - 0.7f * Overcast)) * HeightBias;

            var c = Get((((long)i << 32) ^ (uint)j) * 2 + sub);
            if (Rebuild(c))
            {
                c.Count = CloudShapes.Cumulus(Hash(i * 2 + sub, j, Seed ^ 0x9E3779B9u), 1f, aspect, height, time, c.Spheres, out c.Core, Overcast);
                c.LocalBounds = CloudShapes.BoundsOf(c.Spheres, c.Count);
            }
            c.Position = new Vector3(at.x + drift.x, Base + (r.z - 0.5f) * 150f, at.y + drift.y);
            c.Yaw = r2.z * 6.2831853f;
            c.Scale = width;
            c.Fade = Mathf.Clamp01(present * 4f) * (1f - Mathf.SmoothStep(0f, 1f, (dist - _cumulusRange * 0.85f) / (_cumulusRange * 0.15f)));
            c.Dark = Mathf.Max(Storminess * 0.9f, Overcast * 0.3f);   // a storm's whole sky is dark, not just its towers
            Visible.Add(c);
        }

        void Storm(int i, int j, Vector2 drift, Vector2 centre, float time)
        {
            var r = Hash4(i * 31 + 5, j * 17 - 3, Seed ^ 0xA5A5A5A5u);
            float present = Mathf.Clamp01((Storminess * 0.7f - r.x) / 0.06f);
            if (present <= 0f) return;
            var at = new Vector2((i + 0.5f + (r.y - 0.5f) * 0.5f) * StormCell, (j + 0.5f + (r.z - 0.5f) * 0.5f) * StormCell);
            float dist = (at - centre).magnitude;
            if (dist > Range + StormRadius * 4f) return;

            float period = Mathf.Lerp(900f, 1500f, r.w);   // storms build and collapse over 15 to 25 minutes
            float life = 0.5f + 0.5f * Mathf.Sin(time * 6.2831853f / period + r.y * 6.2831853f);
            float grow = Mathf.Lerp(0.7f, 1f, life);
            float radius = StormRadius * Mathf.Lerp(0.95f, 1.4f, r.w);
            float height = StormHeight * Mathf.Lerp(0.75f, 1f, r.y) * Mathf.Lerp(0.8f, 1f, grow) / radius;   // in radii

            var c = Get(~(((long)i << 32) ^ (uint)j));
            if (Rebuild(c))
            {
                c.Count = CloudShapes.Cumulonimbus(Hash(i, j, Seed ^ 0x51ED27u), 1f, height, time, c.Spheres, out c.Core);
                c.LocalBounds = CloudShapes.BoundsOf(c.Spheres, c.Count);
            }
            c.Position = new Vector3(at.x + drift.x, Base - 100f, at.y + drift.y);
            c.Yaw = Mathf.Atan2(Wind.y, Wind.x);   // the anvil streams downwind
            c.Scale = radius * grow * Mathf.Lerp(0.8f, 1f, present);
            c.Fade = Mathf.Clamp01(present * 4f) * (1f - Mathf.SmoothStep(0f, 1f, (dist - Range) / (StormRadius * 4f)));
            c.Dark = 1f;
            Visible.Add(c);
        }

        // The shapes change slowly (the boil takes a minute or more), so each cloud's spheres are rebuilt on one frame in 8;
        // a new cloud is built at once.
        bool Rebuild(Cloud c) => c.Count == 0 || ((_frame + c.Phase) & 7) == 0;

        Cloud Get(long key)
        {
            if (!_clouds.TryGetValue(key, out var c)) _clouds[key] = c = new Cloud { Key = key, Phase = (int)((key ^ (key >> 29)) & 7) };
            c.LastSeen = _frame;
            return c;
        }

        static uint Hash(int x, int y, uint seed)
        {
            uint h = seed ^ (uint)x * 0x27D4EB2Du ^ (uint)y * 0x165667B1u;
            h ^= h >> 15; h *= 0x85EBCA6Bu; h ^= h >> 13; h *= 0xC2B2AE35u; h ^= h >> 16;
            return h;
        }

        static Vector4 Hash4(int x, int y, uint seed)
        {
            uint h = Hash(x, y, seed);
            uint h2 = Hash(y, x, h);
            return new Vector4((h & 0xFFFF) / 65536f, (h >> 16) / 65536f, (h2 & 0xFFFF) / 65536f, (h2 >> 16) / 65536f);
        }
    }

    /// <summary>The game's weather, as far as the sky cares.</summary>
    public enum SkyWeather { Clear, LightFog, HeavyFog, Rain, Storm }

    /// <summary>
    /// The sky's mood within the game's weather: how much cloud (none at all, up to a packed overcast), how big, how tall,
    /// how dark, how stormy, and how hard the wind blows. Each weather has its kinds of sky (clear, fair-weather cumulus,
    /// towering cumulus, a high overcast...), drawn by weight; each kind's values are drawn within its ranges, so the same
    /// kind is never quite the same sky. A new mood every <see cref="Slot"/> seconds, blended in over <see cref="Blend"/>;
    /// the drawn sky eases toward it (a change of weather over about a minute). Drawn from the seed and the clock.
    /// </summary>
    public sealed class CloudSky
    {
        public struct Mood
        {
            public float Density, Size, Height, Storm, Overcast, Dark, Wind;
            /// <summary>Darkness and wind follow from the rest, as before moods carried them.</summary>
            public Mood(float density, float size, float height, float storm, float overcast = 0f)
                : this(density, size, height, storm, overcast, Mathf.Max(storm * 0.9f, overcast * 0.3f),
                       Mathf.Lerp(5f, 13f, Mathf.Clamp01(density)) * Mathf.Lerp(1f, 1.25f, overcast) + 20f * storm) { }
            /// <summary>dark: how grey and heavy the clouds look, 0-1 (the shader's albedo low down); wind: its speed, m/s
            /// (before its slow wander and gusts).</summary>
            public Mood(float density, float size, float height, float storm, float overcast, float dark, float wind)
            {
                Density = density; Size = size; Height = height; Storm = storm; Overcast = overcast; Dark = dark; Wind = wind;
            }
            /// <summary>Density blends along the threshold it gives (<see cref="PuffRenderer.FairThreshold"/>), so a clear sky
            /// clouds over at the same pace as the rest.</summary>
            public static Mood Lerp(Mood a, Mood b, float t) => new Mood(
                PuffRenderer.DensityFor(Mathf.Lerp(PuffRenderer.FairThreshold(a.Density), PuffRenderer.FairThreshold(b.Density), t)), Mathf.Lerp(a.Size, b.Size, t),
                Mathf.Lerp(a.Height, b.Height, t), Mathf.Lerp(a.Storm, b.Storm, t), Mathf.Lerp(a.Overcast, b.Overcast, t),
                Mathf.Lerp(a.Dark, b.Dark, t), Mathf.Lerp(a.Wind, b.Wind, t));
            public override string ToString() =>
                $"density {Density:0.00} size {Size:0.00} height {Height:0.00} storm {Storm:0.00} overcast {Overcast:0.00} dark {Dark:0.00} wind {Wind:0.0}";
        }

        /// <summary>A kind of sky: its weight within the weather and the ranges its values are drawn from.</summary>
        struct Kind
        {
            public string Name; public float Weight; public Mood Lo, Hi;
            public Kind(string name, float weight, Mood lo, Mood hi) { Name = name; Weight = weight; Lo = lo; Hi = hi; }
        }

        static Mood M(float density, float size, float height, float storm, float overcast, float dark, float wind) =>
            new Mood(density, size, height, storm, overcast, dark, wind);

        // Per SkyWeather, in its order. Ranges: density, size, height (the towers, against the usual), storm, overcast,
        // dark, wind (m/s). Owner, 2026-12-14: a clear sky must happen; the mood covers coverage, darkness, wind, kinds
        // and sizes of cloud.
        static readonly Kind[][] Table =
        {
            new[] {   // clear weather
                new Kind("clear", 0.22f, M(0f, 1f, 1f, 0f, 0f, 0f, 2f), M(0f, 1f, 1f, 0f, 0f, 0f, 5f)),
                new Kind("fair-weather cumulus", 0.26f, M(0.07f, 0.70f, 0.55f, 0f, 0f, 0f, 4f), M(0.14f, 0.90f, 0.80f, 0f, 0f, 0f, 7f)),
                new Kind("scattered cumulus", 0.24f, M(0.28f, 0.95f, 0.85f, 0f, 0f, 0f, 6f), M(0.45f, 1.15f, 1.15f, 0f, 0f, 0.05f, 9f)),
                new Kind("towering cumulus", 0.12f, M(0.30f, 1.05f, 1.30f, 0f, 0f, 0f, 5f), M(0.48f, 1.25f, 1.60f, 0f, 0f, 0.10f, 8f)),
                new Kind("mostly cloudy", 0.10f, M(0.55f, 1.05f, 0.90f, 0f, 0f, 0.05f, 8f), M(0.72f, 1.25f, 1.20f, 0f, 0f, 0.20f, 11f)),
                new Kind("high overcast", 0.06f, M(0.50f, 0.95f, 0.40f, 0f, 0.65f, 0.25f, 9f), M(0.50f, 1.10f, 0.70f, 0f, 1.00f, 0.35f, 12f)),
            },
            new[] {   // light fog: hazy
                new Kind("hazy, partly cloudy", 0.5f, M(0.30f, 1.00f, 0.75f, 0f, 0.30f, 0.15f, 5f), M(0.50f, 1.10f, 0.95f, 0f, 0.60f, 0.25f, 8f)),
                new Kind("hazy overcast", 0.5f, M(0.50f, 1.05f, 0.80f, 0f, 0.80f, 0.25f, 5f), M(0.60f, 1.15f, 1.00f, 0f, 1.00f, 0.35f, 8f)),
            },
            new[] {   // heavy fog
                new Kind("fog overcast", 1f, M(0.70f, 1.10f, 0.70f, 0.05f, 1f, 0.30f, 3f), M(0.70f, 1.25f, 0.90f, 0.12f, 1f, 0.40f, 6f)),
            },
            new[] {   // rain
                new Kind("rain", 0.6f, M(0.75f, 1.15f, 1.00f, 0.20f, 1.00f, 0.30f, 14f), M(0.85f, 1.30f, 1.30f, 0.35f, 1.00f, 0.45f, 20f)),
                new Kind("showers", 0.4f, M(0.85f, 1.25f, 1.20f, 0.35f, 0.75f, 0.40f, 18f), M(0.95f, 1.35f, 1.50f, 0.50f, 0.90f, 0.55f, 24f)),
            },
            new[] {   // storm: packed, big and dark, towers among them
                new Kind("storm", 1f, M(0.85f, 1.35f, 1.10f, 0.90f, 0.70f, 0.85f, 26f), M(0.95f, 1.50f, 1.30f, 1.00f, 0.80f, 1.00f, 34f)),
            },
        };

        public float Slot = 720f;     // a new mood every twelve minutes
        public float Blend = 180f;    // blended in over three
        public float Ease = 60f;      // the drawn sky eases toward the mood: a change of weather over about a minute
        public uint Seed = 777;
        public Mood Current = new Mood(0.18f, 1f, 0.9f, 0f);
        /// <summary>The kind of sky being drawn toward ("clear", "scattered cumulus", or "a -> b" while one blends in).</summary>
        public string Target { get; private set; } = "";
        bool _started;
        double _skip;   // seconds added to the clock by Next
        SkyWeather _weather;
        // Next's picks: from each slot on, that kind (index into the weather's table), until the next pick.
        readonly System.Collections.Generic.List<(long Slot, int Kind)> _pins = new System.Collections.Generic.List<(long, int)>();
        int _browse = -1;

        public void Update(SkyWeather weather, double clock, float dt)
        {
            _weather = weather;
            var target = TargetMood(weather, clock + _skip, out var name);
            Target = name;
            Current = _started ? Mood.Lerp(Current, target, 1f - Mathf.Exp(-Mathf.Max(dt, 0f) / Ease)) : target;
            _started = true;
        }

        /// <summary>Jumps to the weather's mood on the next update instead of easing into it.</summary>
        public void Snap() => _started = false;

        /// <summary>
        /// Starts the blend into the next kind of sky now, as a change would come on its own, and returns its name. Steps
        /// through the weather's kinds in order, clear first, and holds that kind until the next call. For testing.
        /// </summary>
        public string Next(double clock)
        {
            double c = clock + _skip;
            double start = System.Math.Floor(c / Slot) * Slot + (Slot - Blend);   // this slot's blend into the next
            if (c >= start) start += Slot;
            _skip += start - c;
            var table = Table[(int)_weather];
            _browse = (_browse + 1) % table.Length;
            _pins.Add(((long)System.Math.Floor(start / Slot) + 1, _browse));
            return table[_browse].Name;
        }

        /// <summary>Applies the mood to a field.</summary>
        public void Apply(CloudField field)
        {
            field.Density = Current.Density;
            field.SizeBias = Current.Size;
            field.HeightBias = Current.Height;
            field.Storminess = Current.Storm;
            field.Overcast = Current.Overcast;
        }

        public Mood TargetMood(SkyWeather weather, double clock, out string name)
        {
            long slot = (long)System.Math.Floor(clock / Slot);
            float into = (float)(clock - slot * (double)Slot);
            var mood = Pick(weather, slot, out name);
            float t = Mathf.SmoothStep(0f, 1f, (into - (Slot - Blend)) / Blend);
            if (t <= 0f) return mood;
            var next = Pick(weather, slot + 1, out var nextName);
            if (nextName != name) name = $"{name} -> {nextName}";
            return Mood.Lerp(mood, next, t);
        }

        Mood Pick(SkyWeather weather, long slot, out string name)
        {
            var table = Table[(int)weather];
            uint h = Hash((uint)(slot * 0x9E3779B1L) ^ Seed ^ ((uint)weather * 0x85EBCA6Bu));
            float u = (h & 0xFFFF) / 65536f, acc = 0f;
            var k = table[table.Length - 1];
            foreach (var e in table) { acc += e.Weight; if (u < acc) { k = e; break; } }
            for (int i = _pins.Count - 1; i >= 0; i--)
                if (_pins[i].Slot <= slot) { k = table[_pins[i].Kind % table.Length]; break; }
            name = k.Name;
            // Each value on its own draw within the kind's range.
            float R(uint i) => (Hash(h ^ (i * 0x27D4EB2Fu)) & 0xFFFFFF) / 16777216f;
            return new Mood(Mathf.Lerp(k.Lo.Density, k.Hi.Density, R(1)), Mathf.Lerp(k.Lo.Size, k.Hi.Size, R(2)),
                Mathf.Lerp(k.Lo.Height, k.Hi.Height, R(3)), Mathf.Lerp(k.Lo.Storm, k.Hi.Storm, R(4)),
                Mathf.Lerp(k.Lo.Overcast, k.Hi.Overcast, R(5)), Mathf.Lerp(k.Lo.Dark, k.Hi.Dark, R(6)), Mathf.Lerp(k.Lo.Wind, k.Hi.Wind, R(7)));
        }

        static uint Hash(uint h)
        {
            h ^= h >> 15; h *= 0x2C1B3C6Du; h ^= h >> 12; h *= 0x297A2D39u; h ^= h >> 15;
            return h;
        }
    }

    /// <summary>
    /// Draws a <see cref="CloudField"/> into a camera: one box per cloud, far to near, in the camera's sky step. The game
    /// clips each camera at about fog distance + 300 m, so Cloud.shader pins the boxes to the far plane: clouds show only
    /// where the sky does, always behind the world.
    /// </summary>
    public sealed class CloudRenderer
    {
        static readonly int SpheresId = Shader.PropertyToID("_Spheres");
        static readonly int CountId = Shader.PropertyToID("_SphereCount");
        static readonly int PosId = Shader.PropertyToID("_CloudPos");
        static readonly int RotId = Shader.PropertyToID("_CloudRot");
        static readonly int BMinId = Shader.PropertyToID("_BoundsMin");
        static readonly int BMaxId = Shader.PropertyToID("_BoundsMax");
        static readonly int FadeId = Shader.PropertyToID("_CloudFade");
        static readonly int DarkId = Shader.PropertyToID("_CloudDark");
        static readonly int EyeId = Shader.PropertyToID("_GOEye");

        /// <summary>Clouds narrower than this on screen (radians) draw without their crust.</summary>
        public float DetailAngle = 0.06f;

        /// <summary>The shader pass: 0 straight onto the screen; 1 into a cloud buffer with its own depth, after occluders
        /// (the clouds' solid cores) so clouds hidden behind another's core are skipped before their march.</summary>
        public int Pass;

        static readonly int OccludersId = Shader.PropertyToID("_GOOccluders");
        const int OccluderVertices = 6 * 6 * 10;   // GO_STACKS x GO_SLICES quads, two triangles each
        readonly Vector4[] _occluders = new Vector4[1023];

        /// <summary>The solid cores of the clouds in <see cref="_order"/>, as depth-only spheres (pass 2): each core sphere
        /// shrunk inside the cloud's opaque part and kept above its flat base.</summary>
        void Occluders(CommandBuffer cb)
        {
            int n = 0;
            foreach (var c in _order)
            {
                if (c.Fade < 0.99f || c.Count == 0) continue;
                float cs = Mathf.Cos(c.Yaw), sn = Mathf.Sin(c.Yaw);
                var x = new Vector3(cs, 0, sn);
                var z = new Vector3(-sn, 0, cs);
                for (int k = 0; k < c.Core; k++)
                {
                    var sp = c.Spheres[k];
                    // The soft shell and fluff (about 0.06 + 0.02 of the width), and the base (0.17, uneven by 0.03).
                    float r = Mathf.Min(sp.w - 0.1f, sp.y - 0.23f);
                    if (r < 0.06f) continue;
                    var w = c.Position + (x * sp.x + Vector3.up * sp.y + z * sp.z) * c.Scale;
                    _occluders[n++] = new Vector4(w.x, w.y, w.z, r * c.Scale);
                    if (n == _occluders.Length) { Flush(cb, n); n = 0; }
                }
            }
            if (n > 0) Flush(cb, n);
        }

        void Flush(CommandBuffer cb, int n)
        {
            cb.SetGlobalVectorArray(OccludersId, _occluders);
            cb.DrawProcedural(Matrix4x4.identity, _material, 2, MeshTopology.Triangles, OccluderVertices, n);
        }

        static bool Inside(Cloud c, Vector3 eye)
        {
            float cs = Mathf.Cos(c.Yaw), sn = Mathf.Sin(c.Yaw);
            var d = (eye - c.Position) / c.Scale;
            var l = new Vector3(cs * d.x + sn * d.z, d.y, -sn * d.x + cs * d.z);
            var b = c.LocalBounds;
            b.Expand(b.size * 0.04f);
            return b.Contains(l);
        }

        /// <summary>The view-projection for a cloud buffer (pass 1): the camera's, with a depth range that reaches the clouds.</summary>
        public static Matrix4x4 BufferViewProj(Camera cam)
        {
            var p = cam.projectionMatrix;
            const float n = 1f, f = 200000f;
            p.m22 = -(f + n) / (f - n);
            p.m23 = -2f * f * n / (f - n);
            return GL.GetGPUProjectionMatrix(p, true) * cam.worldToCameraMatrix;
        }

        readonly Material _material;
        readonly Mesh _box;
        readonly List<MaterialPropertyBlock> _blocks = new List<MaterialPropertyBlock>();
        readonly List<Cloud> _order = new List<Cloud>();

        public CloudRenderer(Material material)
        {
            _material = material;
            _box = Box();
        }

        /// <summary>How many clouds the last <see cref="Fill"/> drew (the rest were outside the view).</summary>
        public int Drawn { get; private set; }

        readonly Plane[] _planes = new Plane[6];

        /// <summary>The view's side planes for <see cref="Fill"/>: the clouds are far beyond the game's far plane, so the
        /// frustum is taken from a projection that reaches them.</summary>
        public void SetView(Camera cam)
        {
            var vp = Matrix4x4.Perspective(cam.fieldOfView, cam.aspect, Mathf.Max(cam.nearClipPlane, 0.01f), 1e7f) * cam.worldToCameraMatrix;
            GeometryUtility.CalculateFrustumPlanes(vp, _planes);
            _culling = true;
        }

        bool _culling;

        /// <summary>Records the draws for <paramref name="field"/>'s visible clouds as seen from <paramref name="eye"/>;
        /// after <see cref="SetView"/>, only those in the view.</summary>
        public void Fill(CommandBuffer cb, CloudField field, Vector3 eye)
        {
            cb.SetGlobalVector(EyeId, eye);
            _order.Clear();
            foreach (var c in field.Visible)
                if (!_culling || InView(c)) _order.Add(c);
            _culling = false;
            Drawn = _order.Count;
            for (int k = 0; k < _order.Count; k++) _order[k].SortKey = (_order[k].Position - eye).sqrMagnitude;
            _order.Sort(FarFirst);
            if (Pass == 1) Occluders(cb);
            while (_blocks.Count < _order.Count) _blocks.Add(new MaterialPropertyBlock());
            for (int k = 0; k < _order.Count; k++)
            {
                var c = _order[k];
                if (c.Fade <= 0.001f || c.Count == 0) continue;
                var mpb = _blocks[k];
                mpb.SetVectorArray(SpheresId, c.Spheres);
                float across = c.Scale * c.LocalBounds.size.x / Mathf.Max(1f, (c.Position - eye).magnitude);   // radians, roughly
                mpb.SetFloat(CountId, across < DetailAngle ? c.Core : c.Count);
                mpb.SetVector(PosId, new Vector4(c.Position.x, c.Position.y, c.Position.z, c.Scale));
                float cs = Mathf.Cos(c.Yaw), sn = Mathf.Sin(c.Yaw);
                mpb.SetVector(RotId, new Vector4(cs, sn, 0, 0));
                mpb.SetVector(BMinId, c.LocalBounds.min);
                mpb.SetVector(BMaxId, c.LocalBounds.max);
                mpb.SetFloat(FadeId, c.Fade);
                mpb.SetFloat(DarkId, c.Dark);
                // The eye inside the box: no near face to test, so the far face, untested (pass 0; ZTest Always in a buffer).
                cb.DrawMesh(_box, BoxMatrix(c, cs, sn), _material, 0, Pass == 1 && !Inside(c, eye) ? 1 : 0, mpb);
            }
        }

        static readonly Comparison<Cloud> FarFirst = (a, b) => b.SortKey.CompareTo(a.SortKey);

        // The cloud's bounding sphere against the four side planes (0-3; 4 and 5 are near and far).
        bool InView(Cloud c)
        {
            var mid = c.LocalBounds.center * c.Scale;
            float cs = Mathf.Cos(c.Yaw), sn = Mathf.Sin(c.Yaw);
            var centre = c.Position + new Vector3(cs, 0, sn) * mid.x + Vector3.up * mid.y + new Vector3(-sn, 0, cs) * mid.z;
            float radius = 0.5f * c.LocalBounds.size.magnitude * c.Scale * 1.02f;
            for (int k = 0; k < 4; k++)
                if (_planes[k].GetDistanceToPoint(centre) < -radius) return false;
            return true;
        }

        // Unit cube -> the cloud's local bounds, scaled and turned into the world.
        static Matrix4x4 BoxMatrix(Cloud c, float cs, float sn)
        {
            var size = c.LocalBounds.size * c.Scale * 1.02f;
            var mid = c.LocalBounds.center * c.Scale;
            var x = new Vector3(cs, 0, sn);
            var z = new Vector3(-sn, 0, cs);
            var origin = c.Position + x * mid.x + Vector3.up * mid.y + z * mid.z;
            var m = new Matrix4x4();
            m.SetColumn(0, x * size.x);
            m.SetColumn(1, Vector3.up * size.y);
            m.SetColumn(2, z * size.z);
            m.SetColumn(3, new Vector4(origin.x, origin.y, origin.z, 1));
            return m;
        }

        static Mesh Box()
        {
            var mesh = new Mesh { name = "GraphicsOverhaul cloud box" };
            var v = new Vector3[8];
            for (int i = 0; i < 8; i++) v[i] = new Vector3((i & 1) - 0.5f, ((i >> 1) & 1) - 0.5f, ((i >> 2) & 1) - 0.5f);
            mesh.vertices = v;
            mesh.triangles = new[]
            {
                0, 2, 1, 1, 2, 3,   4, 5, 6, 5, 7, 6,   0, 1, 4, 1, 5, 4,
                2, 6, 3, 3, 6, 7,   0, 4, 2, 2, 4, 6,   1, 3, 5, 3, 7, 5,
            };
            mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 1e6f);
            return mesh;
        }
    }
}
