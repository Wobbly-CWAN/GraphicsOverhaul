// Graphics Overhaul: the clouds' moods (D64): which kind of sky each weather brings, and how it changes. Unity types only,
// no game types: the editor's look-development project compiles this same file.
using System;
using UnityEngine;

namespace GraphicsOverhaul
{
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
        /// <summary>The mood <see cref="Current"/> eases toward (the weather's, with the console's pins).</summary>
        public Mood Toward { get; private set; } = new Mood(0.18f, 1f, 0.9f, 0f);
        /// <summary>The kind of sky being drawn toward ("clear", "scattered cumulus", or "a -> b" while one blends in).</summary>
        public string Target { get; private set; } = "";
        bool _started;
        double _skip;   // seconds added to the clock by Next
        SkyWeather _weather;
        // Next's picks: from each slot on, that kind (index into the weather's table), until the next pick.
        readonly System.Collections.Generic.List<(long Slot, int Kind)> _pins = new System.Collections.Generic.List<(long, int)>();
        int _browse = -1;

        /// <summary>The values the console can pin, in <see cref="Mood"/>'s field order (cover is the density).</summary>
        public static readonly string[] PinNames = { "cover", "size", "height", "storm", "overcast", "dark", "wind" };
        /// <summary>Values pinned from the console, by <see cref="PinNames"/> (null: the mood's own). The drawn sky eases to
        /// them like to any mood.</summary>
        public readonly float?[] Pinned = new float?[7];
        /// <summary>The kind of sky held from the console whatever the weather, or null.</summary>
        public string Held => _held?.Name;
        Kind? _held;
        static readonly string[] WeatherNames = { "clear weather", "light fog", "heavy fog", "rain", "storm" };

        /// <summary>The kind <see cref="Next"/> last stepped to, for the current weather, or null.</summary>
        public string Stepped
        {
            get
            {
                if (_pins.Count == 0) return null;
                var table = Table[(int)_weather];
                return table[_pins[_pins.Count - 1].Kind % table.Length].Name;
            }
        }

        /// <summary>Lets go of everything set by hand: the held kind, pinned values and <see cref="Next"/>'s picks. The
        /// weather picks the sky again (the drawn sky eases there).</summary>
        public void Release()
        {
            _held = null;
            for (int i = 0; i < Pinned.Length; i++) Pinned[i] = null;
            _pins.Clear();
            _browse = -1;
        }

        /// <summary>Every kind of sky, by weather, for the console.</summary>
        public static string KindList()
        {
            var parts = new string[Table.Length];
            for (int w = 0; w < Table.Length; w++)
                parts[w] = WeatherNames[w] + ": " + string.Join("; ", System.Array.ConvertAll(Table[w], k => k.Name));
            return string.Join(". ", parts);
        }

        /// <summary>
        /// Holds the kind of sky whose name matches <paramref name="query"/> whatever the weather: the whole name, else the
        /// only one starting with it, else the only one containing it (case and commas ignored). Returns its name, or null
        /// with the names that matched in <paramref name="matches"/> (none or several). A null query lets go.
        /// </summary>
        public string Hold(string query, out string matches)
        {
            matches = "";
            if (query == null) { _held = null; return null; }
            string Norm(string x) => string.Join(" ", x.ToLowerInvariant().Replace(",", " ").Split(new[] { ' ' }, System.StringSplitOptions.RemoveEmptyEntries));
            string q = Norm(query);
            var all = new System.Collections.Generic.List<Kind>();
            foreach (var t in Table) all.AddRange(t);
            var hit = all.FindAll(k => Norm(k.Name) == q);
            if (hit.Count == 0) hit = all.FindAll(k => Norm(k.Name).StartsWith(q));
            if (hit.Count == 0) hit = all.FindAll(k => Norm(k.Name).Contains(q));
            if (hit.Count != 1) { matches = string.Join("; ", hit.ConvertAll(k => k.Name)); return null; }
            _held = hit[0];
            return hit[0].Name;
        }

        Mood WithPins(Mood m)
        {
            if (Pinned[0] is float d) m.Density = d;
            if (Pinned[1] is float sz) m.Size = sz;
            if (Pinned[2] is float ht) m.Height = ht;
            if (Pinned[3] is float st) m.Storm = st;
            if (Pinned[4] is float oc) m.Overcast = oc;
            if (Pinned[5] is float dk) m.Dark = dk;
            if (Pinned[6] is float wn) m.Wind = wn;
            return m;
        }

        public void Update(SkyWeather weather, double clock, float dt)
        {
            _weather = weather;
            var target = WithPins(TargetMood(weather, clock + _skip, out var name));
            Toward = target;
            bool pinned = System.Array.Exists(Pinned, v => v != null);
            Target = _held != null ? $"{name} (held)" + (pinned ? ", values pinned" : "") : pinned ? name + ", values pinned" : name;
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
            if (_held != null) k = _held.Value;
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
}
