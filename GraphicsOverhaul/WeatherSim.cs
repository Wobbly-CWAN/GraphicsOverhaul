// Graphics Overhaul: the weather that's actually here, as numbers with inertia (weather-design.md 3.2b, the owner's model:
// "Weather and mood are 2 states that combined give a range for the weather system parameters ... each parameter has an
// inertia attached to it. Nothign changes instantly ... Those parameters can also wiggle on their own, with the same inertia
// ... the weather and mood give a preferred range or sweet spot + a "pull strength"").
//
// Pure: Unity's math types only, no game types, so the self-test can run two of these side by side (its in-process
// multiplayer check) and the game wrapper (WeatherState.cs) only feeds it the shared clock and the game's weather history.
// Everything here is a function of that clock and that history: two machines that agree on them step the same numbers.
using System;
using UnityEngine;

namespace GraphicsOverhaul
{
    /// <summary>
    /// The weather's parameters, each a critically damped spring with its own settle time, stepped on fixed 0.1 s ticks of the
    /// shared clock toward a goal that wanders inside the current mood's sweet spot.
    /// </summary>
    public sealed class WeatherSim
    {
        // ---- the parameters ----

        public const int Cover = 0, Size = 1, Height = 2, Overcast = 3, Dark = 4, Storminess = 5,
            Wind = 6, Direction = 7, Gustiness = 8, Swirl = 9, Rain = 10, Fog = 11, Haze = 12, Lightning = 13, Count = 14;

        /// <summary>Their names, for the console and the sliders.</summary>
        public static readonly string[] Names = { "cover", "size", "height", "overcast", "dark", "storm", "wind", "direction", "gust", "swirl", "rain", "fog", "haze", "lightning" };

        /// <summary>
        /// Cover is sprung in threshold space (the clouds' coverage threshold, <see cref="PuffRenderer.FairThreshold"/>: 1.4 no
        /// cloud, 0.3 packed), as moods always blended, so a clear sky clouds over at the pace of the rest. Size and height
        /// scale the clouds; overcast, dark, storm(iness), gust(iness) and swirl are 0-1; wind is m/s aloft; direction degrees
        /// (atan2 of the wind's z over x); rain mm/h of water (snow too, as water); fog the extinction per km (the fog ends,
        /// 95% opaque, at 3000/fog metres); haze 0-1 (the sky's whitening, the game's fog fill); lightning strikes a minute.
        /// </summary>
        public static readonly string[] Units = { "threshold", "x", "x", "0-1", "0-1", "0-1", "m/s", "deg", "0-1", "0-1", "mm/h", "/km", "0-1", "/min" };

        /// <summary>Settle time T, seconds: 95% of a change in T (weather-design.md 3.2b's starting values). The game holds a
        /// weather for 240 to 600 s, so none comes near 4 minutes.</summary>
        public static readonly float[] Settle = { 75f, 75f, 75f, 75f, 60f, 60f, 20f, 120f, 20f, 20f, 30f, 60f, 60f, 30f };

        /// <summary>Cover's settle time while it builds toward rain, so drizzle starts within a minute of a rain weather.</summary>
        public const float CoverToRain = 40f;

        /// <summary>The physical bounds: a value never leaves them (none of the rain below 0, cover within the threshold's
        /// reach). Direction has none.</summary>
        public static readonly float[] Min = { 0.3f, 0.3f, 0f, 0f, 0f, 0f, 0f, float.NegativeInfinity, 0f, 0f, 0f, 0.3f, 0f, 0f };
        public static readonly float[] Max = { 1.4f, 2f, 3f, 1f, 1f, 1f, 60f, float.PositiveInfinity, 1f, 1f, 50f, 60f, 1f, 20f };

        /// <summary>A parameter's whole range, for the sliders and the self-test's "no step over 2% of the range".</summary>
        public static float Range(int i) => i == Direction ? 360f : Max[i] - Min[i];

        /// <summary>A goal this far below zero is "none": the bound at 0 stops the value there exactly (no stray drops).</summary>
        public const float None = -0.3f;

        public const long TickMs = 100;
        private const float Dt = TickMs / 1000f;
        /// <summary>A replay starts this long before now, settled at the goals then: after 300 s the slowest spring (120 s) has
        /// about 1e-4 of any difference left (weather-design.md 3.2b's 600 s cost about 6 ms; this is half).</summary>
        public const long ReplayMs = 300_000;
        private const int Ring = 128;   // ticks kept (12.8 s) to step again from a change that arrived late

        // ---- the history it's given ----

        private int _prev, _cur;          // SkyWeather as int, before and from the change
        private long _changeMs;
        private bool _started, _historyChanged, _replayNeeded;
        private long _historyFrom;        // the earliest tick the new history changes

        /// <summary>Mood seed, mixed into every pick: the same on every machine (0) unless a test pins another.</summary>
        public uint Seed;

        /// <summary>The goals wander inside their sweet spots (off: each goal at its spot's middle, for the self-test's settle
        /// checks).</summary>
        public bool Wiggle = true;

        /// <summary>Each weather's fog end in metres (the game's data, which every machine shares), by SkyWeather.</summary>
        public readonly float[] FogEnds = { 2000f, 800f, 200f, 200f, 150f };

        // ---- the state ----

        private readonly float[] _x = new float[Count], _v = new float[Count], _px = new float[Count], _g = new float[Count];
        private readonly float[] _drawn = new float[Count];
        private long _tick;               // the state is the value at _tick * TickMs; _px at the tick before
        private readonly float[] _ringX = new float[Ring * Count], _ringV = new float[Ring * Count];
        private readonly long[] _ringTick = new long[Ring];
        private double _drawnMs;
        private readonly float[] _ekA = new float[Count], _ekB = new float[Count];   // exp(-w dt) per parameter, and for cover building

        // The goal's local overrides (the console and the sliders; never shared).
        private readonly float[] _pin = new float[Count];
        private readonly bool[] _pinned = new bool[Count];
        private WeatherTable.Row _held;
        private bool _holding;

        public WeatherSim()
        {
            for (int i = 0; i < Count; i++)
            {
                _ekA[i] = Mathf.Exp(-Omega(Settle[i]) * Dt);
                _ekB[i] = Mathf.Exp(-Omega(i == Cover ? CoverToRain : Settle[i]) * Dt);
            }
            for (int r = 0; r < Ring; r++) _ringTick[r] = long.MinValue;
        }

        private static float Omega(float settle) => 4.74f / settle;   // (1 + wT) e^-wT = 0.05

        // ---- inputs ----

        /// <summary>
        /// The game's weather history as the network syncs it: the weather before the last change, the one since, and when
        /// it changed (shared clock, ms). instant: the change was a set, not a transition (a world loading into its saved
        /// weather, waking after a night's sleep): the previous weather is dropped, so the state is settled in this one.
        /// </summary>
        public void SetWeather(int previous, int current, long changeMs, bool instant)
        {
            if (instant) previous = current;
            if (_started && previous == _prev && current == _cur && changeMs == _changeMs) return;
            long from = changeMs;
            bool replay = !_started || instant;
            if (!replay)
            {
                if (previous == _cur) from = changeMs;   // the next change: the goals differ from it on
                else if (previous == _prev && current == _cur) from = Math.Min(changeMs, _changeMs);   // the same change, moved
                else replay = true;   // a history that doesn't follow on from this one
            }
            _prev = previous; _cur = current; _changeMs = changeMs;
            if (!_started) return;   // the first Advance replays anyway
            if (replay) { _replayNeeded = true; return; }
            _historyFrom = _historyChanged ? Math.Min(_historyFrom, from) : from;
            _historyChanged = true;
        }

        /// <summary>The weather now (SkyWeather as int) and since when.</summary>
        public int Current => _cur;
        public int Previous => _prev;
        public long ChangeMs => _changeMs;

        // ---- stepping ----

        /// <summary>
        /// Brings the state to clockMs: steps the ticks up to the one just after it, and interpolates the drawn values between
        /// the last two. The first call, a late change, a clock that jumped (joining, loading, a test clock) replay instead.
        /// </summary>
        public void Advance(double clockMs)
        {
            long now = (long)Math.Floor(clockMs);
            long target = FloorDiv(now, TickMs) + 1;
            if (!_started || _replayNeeded) { Replay(now); }
            else if (_historyChanged)
            {
                // The change arrived after ticks past it were stepped with the old goals (a client hears of it a ping late):
                // step again from the tick it applies to, if it's still kept; else replay.
                long k = CeilDiv(_historyFrom, TickMs);
                if (k <= _tick && !Restore(k)) Replay(now);
            }
            _historyChanged = false;
            if (target - _tick > ReplayMs / TickMs) Replay(now);                  // a jump forward of more than a replay
            else if (_tick - target > 20) Replay(now);                               // back by over 2 s: another clock
            while (_tick < target) Step();
            _drawnMs = clockMs;
            float a = Mathf.Clamp01((float)((clockMs - (_tick - 1) * (double)TickMs) / TickMs));
            for (int i = 0; i < Count; i++)
                _drawn[i] = i == Direction ? _px[i] + Mathf.DeltaAngle(_px[i], _x[i]) * a : Mathf.Lerp(_px[i], _x[i], a);
        }

        /// <summary>Steps from ReplayMs before now with the history, starting settled at the goals then.</summary>
        private void Replay(long now)
        {
            long k0 = FloorDiv(now - ReplayMs, TickMs);
            for (int r = 0; r < Ring; r++) _ringTick[r] = long.MinValue;
            for (int i = 0; i < Count; i++) { _x[i] = Mid(i, k0); _v[i] = 0f; }
            Goals(k0 * TickMs);   // twice: the couplings read the values
            Array.Copy(_g, _x, Count);
            Goals(k0 * TickMs);
            Array.Copy(_g, _x, Count);
            Array.Copy(_x, _px, Count);
            _tick = k0;
            Keep();
            _started = true;
            _replayNeeded = _historyChanged = false;
            Replays++;
            long target = FloorDiv(now, TickMs) + 1;
            while (_tick < target) Step();
        }

        private float Mid(int i, long k)
        {
            var row = RowAt(k * TickMs);
            return 0.5f * (row.Lo[i] + row.Hi[i]);
        }

        /// <summary>How many times the state was replayed from scratch (the self-test's).</summary>
        public int Replays { get; private set; }
        /// <summary>Ticks stepped in all (the self-test's cost check).</summary>
        public long Steps { get; private set; }

        private bool Restore(long k)
        {
            int r = (int)Mod(k, Ring), rp = (int)Mod(k - 1, Ring);
            if (_ringTick[r] != k || _ringTick[rp] != k - 1) return false;
            Array.Copy(_ringX, r * Count, _x, 0, Count);
            Array.Copy(_ringV, r * Count, _v, 0, Count);
            Array.Copy(_ringX, rp * Count, _px, 0, Count);
            for (long j = k + 1; j < k + Ring; j++) { int q = (int)Mod(j, Ring); if (_ringTick[q] > k) _ringTick[q] = long.MinValue; }
            _tick = k;
            Rewinds++;
            return true;
        }

        /// <summary>How many times a late change stepped the last ticks again (the self-test's).</summary>
        public int Rewinds { get; private set; }

        private void Keep()
        {
            int r = (int)Mod(_tick, Ring);
            _ringTick[r] = _tick;
            Array.Copy(_x, 0, _ringX, r * Count, Count);
            Array.Copy(_v, 0, _ringV, r * Count, Count);
        }

        /// <summary>One tick: the goals at its start, held over it, and each spring's exact step toward its goal.</summary>
        private void Step()
        {
            Goals(_tick * TickMs);
            bool building = _g[Cover] < _x[Cover] && _wantRain;   // more cloud wanted, and the mood wants rain
            for (int i = 0; i < Count; i++)
            {
                float x = _x[i], v = _v[i], g = _g[i];
                float w = Omega(i == Cover && building ? CoverToRain : Settle[i]);
                float e = i == Cover && building ? _ekB[i] : _ekA[i];
                float y = i == Direction ? Mathf.DeltaAngle(g, x) : x - g;   // angles: the shortest way round
                float a = v + w * y;
                x = g + (y + a * Dt) * e;
                v = (v - w * a * Dt) * e;
                if (x < Min[i]) { x = Min[i]; v = Mathf.Max(v, 0f); }
                else if (x > Max[i]) { x = Max[i]; v = Mathf.Min(v, 0f); }
                _px[i] = _x[i];
                _x[i] = x; _v[i] = v;
            }
            _tick++;
            Steps++;
            Keep();
        }

        // ---- goals ----

        /// <summary>The goals at time t (ms): the mood's sweet spots, each wandering with its pull, then the couplings, which
        /// read the values now, then the local pins.</summary>
        private void Goals(long t)
        {
            int w = t >= _changeMs ? _cur : _prev;
            var row = RowAt(t);
            double s = t / 1000.0;
            for (int i = 0; i < Count; i++)
            {
                if (i == Haze) continue;
                float lo = row.Lo[i], hi = row.Hi[i];
                float mid = 0.5f * (lo + hi), half = 0.5f * (hi - lo);
                // The wander: smooth noise with a period of 2.5 T, so the spring follows it rather than flattening it.
                float n = Wiggle && half > 0f ? Value1(s / (2.5 * Settle[i]), 0x51A7u + (uint)i * 0x9E37u) : 0f;
                float g = Mathf.Clamp(mid + half * n / Mathf.Max(0.05f, row.Pull[i]), lo, hi);
                if (i == Fog) g *= 3000f / Mathf.Max(20f, FogEnds[Mathf.Clamp(w, 0, FogEnds.Length - 1)]);   // the row scales the game's own fog
                if (i == Direction) g += Wiggle ? Prevailing(s) : Prevailing(0.0);
                _g[i] = g;
            }
            // Couplings act on the goals, not the values: clouds build before rain starts and the rain stops before they clear.
            _wantRain = _g[Rain] > 0f;
            float density = PuffRenderer.DensityFor(_x[Cover]);
            _g[Rain] = Mathf.Min(_g[Rain], RainCap(density));
            float hold = CoverHold(_x[Rain]);
            if (hold > 0f) _g[Cover] = Mathf.Min(_g[Cover], PuffRenderer.FairThreshold(hold));
            _g[Lightning] = Mathf.Min(_g[Lightning], 8f * Smooth(0.6f, 0.9f, _x[Storminess]) + None);
            _g[Gustiness] = Mathf.Max(_g[Gustiness], 0.75f * Smooth(0.4f, 1f, _x[Storminess]));
            _g[Fog] += RainFog * Mathf.Max(0f, _x[Rain]);
            _g[Haze] = FogFill(3000f / Mathf.Max(0.01f, _g[Fog]));
            for (int i = 0; i < Count; i++) if (_pinned[i]) _g[i] = _pin[i];
        }

        private bool _wantRain;

        /// <summary>How fast the clouds are changing, about 1 at the height of a whole change of weather (they evolve faster
        /// while it lasts: the owner).</summary>
        public float CloudChange
        {
            get
            {
                float c = 0f;
                for (int i = Cover; i <= Storminess; i++) c += Mathf.Abs(_v[i]) * Settle[i] / Range(i);
                return 0.6f * c;
            }
        }

        /// <summary>Extinction per km that each mm/h of rain adds to the fog's goal.</summary>
        public const float RainFog = 0.05f;

        /// <summary>The most rain the clouds allow (mm/h, "none" below): nothing under a cover of 0.55, all of it by 0.75.</summary>
        public static float RainCap(float density) => 30f * Smooth(0.55f, 0.75f, density) + None;

        /// <summary>The least cover rain keeps (0 when none falls): the clouds can't clear while it rains.</summary>
        public static float CoverHold(float rain) => rain > 0f ? 0.62f + 0.2f * Smooth(0f, 8f, rain) : 0f;

        /// <summary>The game's fog fill for a fog end (DayNightCycle.cs:681-689): 0 at 2000 m, 1 at 200 m and nearer.</summary>
        public static float FogFill(float fogEnd) => fogEnd >= 200f ? 1f - (Mathf.Clamp(fogEnd, 0f, 2000f) - 200f) / 1800f : 1f;

        /// <summary>The prevailing wind's direction (degrees): the clouds' old wind (16, 5), wandering half a radian over
        /// fifteen minutes.</summary>
        private static float Prevailing(double s) => 17.35f + 28.6f * Value1(s / 900.0, 23u);

        private static float Smooth(float a, float b, float x) { float t = Mathf.Clamp01((x - a) / (b - a)); return t * t * (3f - 2f * t); }

        // ---- moods ----

        /// <summary>The mood row in force at time t: the held one, else the weather's pick for the clock's slot.</summary>
        private WeatherTable.Row RowAt(long t)
        {
            if (_holding) return _held;
            int w = t >= _changeMs ? _cur : _prev;
            // Kept for its slot: a tick would otherwise hash the slot's bounds and the pick each time.
            if (w == _rowW && t >= _rowFrom && t < _rowTo && Seed == _rowSeed && _stepped == _rowStepped && _steppedFrom == _rowSteppedFrom) return _row;
            long slot = Slot(t);
            _row = WeatherTable.Pick(w, slot, Seed, _stepped, _steppedFrom);
            _rowW = w; _rowFrom = Boundary(slot); _rowTo = Boundary(slot + 1); _rowSeed = Seed; _rowStepped = _stepped; _rowSteppedFrom = _steppedFrom;
            return _row;
        }

        private WeatherTable.Row _row;
        private int _rowW = -1, _rowStepped;
        private long _rowFrom, _rowTo, _rowSteppedFrom;
        private uint _rowSeed;

        /// <summary>
        /// The mood slot holding time t (ms): about every 12.5 minutes, each boundary moved up to 75 s either way by a hash, so
        /// a mood lasts 10 to 15 minutes. From the clock alone, so every machine changes mood together.
        /// </summary>
        public static long Slot(long t)
        {
            long k = FloorDiv(t, SlotMs);
            if (t < Boundary(k)) return k - 1;
            if (t >= Boundary(k + 1)) return k + 1;
            return k;
        }

        public const long SlotMs = 750_000;
        private static long Boundary(long k) => k * SlotMs + (long)((Hash01(k, 0xB0B0u) - 0.5f) * 150_000f);

        // ---- local holds and pins (the console, the sliders; never shared) ----

        /// <summary>Pins parameter i's goal at value (null lets go).</summary>
        public void Pin(int i, float? value)
        {
            _pinned[i] = value.HasValue;
            _pin[i] = value ?? 0f;
        }

        public float? Pinned(int i) => _pinned[i] ? _pin[i] : (float?)null;

        /// <summary>Holds a mood row whatever the weather (null lets go).</summary>
        public void Hold(WeatherTable.Row row)
        {
            _holding = row != null;
            _held = row;
        }

        public WeatherTable.Row HeldRow => _holding ? _held : null;

        private int _stepped = -1;        // "next": this row of the weather in force from _steppedFrom on
        private long _steppedFrom = long.MaxValue;

        /// <summary>Holds the current weather's next mood row from now on (the console's "next": a hold, since moving the clock
        /// would break the shared clock). Returns the row.</summary>
        public WeatherTable.Row Next()
        {
            var rows = WeatherTable.Rows(_cur);
            var now = RowAt(_tick * TickMs);
            int at = Array.IndexOf(rows, now);
            _stepped = (at + 1) % rows.Length;
            _steppedFrom = _tick * TickMs;
            _holding = false;
            return rows[_stepped];
        }

        public string Stepped => _stepped >= 0 ? WeatherTable.Rows(_cur)[_stepped % WeatherTable.Rows(_cur).Length].Name : null;

        /// <summary>Lets go of the holds, the steps and the pins.</summary>
        public void Release()
        {
            _holding = false; _held = null;
            _stepped = -1; _steppedFrom = long.MaxValue;
            for (int i = 0; i < Count; i++) _pinned[i] = false;
        }

        /// <summary>Every value to its goal with no velocity, now (the console's "now"; local).</summary>
        public void Snap()
        {
            if (!_started) return;
            Goals(_tick * TickMs);
            Array.Copy(_g, _x, Count);
            Array.Copy(_g, _px, Count);
            Array.Copy(_g, _drawn, Count);
            Array.Clear(_v, 0, Count);
            for (int r = 0; r < Ring; r++) _ringTick[r] = long.MinValue;
            Keep();
        }

        // ---- outputs ----

        public bool Started => _started;
        /// <summary>A parameter's value as drawn (interpolated between the last two ticks).</summary>
        public float Value(int i) => _drawn[i];
        /// <summary>Its goal at the last tick.</summary>
        public float Goal(int i) => _g[i];
        /// <summary>Its velocity at the last tick (per second).</summary>
        public float Velocity(int i) => _v[i];
        /// <summary>The sweet spot in force now (lo, hi), with the weather's fog and the prevailing wind applied; haze has none
        /// of its own (it follows the fog's goal).</summary>
        public Vector2 Sweet(int i)
        {
            long t = _tick * TickMs;
            var row = RowAt(t);
            float lo = row.Lo[i], hi = row.Hi[i];
            if (i == Fog) { float k = 3000f / Mathf.Max(20f, FogEnds[Mathf.Clamp(t >= _changeMs ? _cur : _prev, 0, FogEnds.Length - 1)]); lo *= k; hi *= k; }
            if (i == Direction) { float p = Wiggle ? Prevailing(t / 1000.0) : Prevailing(0.0); lo += p; hi += p; }
            if (i == Haze) lo = hi = _g[Haze];
            return new Vector2(lo, hi);
        }
        /// <summary>The mood row in force now.</summary>
        public WeatherTable.Row Row => RowAt(_tick * TickMs);
        public double ClockMs => _drawnMs;
        public long Tick => _tick;

        // ---- the gust layer: faster than any spring, from noise on the shared clock ----

        /// <summary>The gusts' factor on the wind, about 1 ± the gustiness: two noises of about 3 and 1.7 s.</summary>
        public float GustAt(double clockMs)
        {
            double s = clockMs / 1000.0;
            float n = 0.6f * Value1(s / 3.0, 0x6A57u) + 0.4f * Value1(s / 1.7, 0x6A58u);
            return Mathf.Max(0.05f, 1f + Value(Gustiness) * n * 1.3f);
        }

        /// <summary>The swirl bursts (snow), 0 to 1: a slow irregular envelope (periods of about 25 to 130 s) passing a
        /// threshold now and then, more often as the swirl rises (today's bursts, on the shared clock).</summary>
        public float BurstAt(double clockMs)
        {
            double s = clockMs / 1000.0;
            float slow = 0.5f + 0.5f * (float)(0.55 * Math.Sin(s * 0.11 + 0.3) + 0.3 * Math.Sin(s * 0.047 + 1.9) + 0.15 * Math.Sin(s * 0.23 + 4.1));
            float th = Mathf.Lerp(0.82f, 0.55f, Value(Swirl));
            return Smooth(th, th + 0.15f, slow);
        }

        /// <summary>The wind's quick veer in a storm, -1 to 1 (the storm's share and the burst scale it).</summary>
        public static float VeerAt(double clockMs)
        {
            double s = clockMs / 1000.0;
            return (float)(0.6 * Math.Sin(s * 0.23 + 0.5) + 0.4 * Math.Sin(s * 0.71 + 2.1));
        }

        // ---- helpers ----

        private static long FloorDiv(long a, long b) { long q = a / b; return (a % b != 0 && (a < 0) != (b < 0)) ? q - 1 : q; }
        private static long CeilDiv(long a, long b) => -FloorDiv(-a, b);
        private static long Mod(long a, long b) { long m = a % b; return m < 0 ? m + b : m; }

        // Smooth 1D value noise, -1..1 (as PuffRenderer's).
        private static float Value1(double x, uint seed)
        {
            double f = Math.Floor(x);
            float u = (float)(x - f);
            u = u * u * (3f - 2f * u);
            return Mathf.Lerp(Hash01((long)f, seed), Hash01((long)f + 1, seed), u) * 2f - 1f;
        }

        internal static float Hash01(long i, uint seed)
        {
            uint h = (uint)(i * 0x9E3779B1L) ^ (uint)(i >> 32) * 0x27D4EB2Fu ^ seed * 0x85EBCA6Bu;
            h ^= h >> 15; h *= 0x2C1B3C6Du; h ^= h >> 12; h *= 0x297A2D39u; h ^= h >> 15;
            return (h & 0xFFFFFF) / 16777216f;
        }
    }

    /// <summary>
    /// The table: for each of the game's weathers (SkyWeather; the game's 5 on both builds), its moods, each with a sweet spot
    /// and a pull for every parameter. Cloud values start from the moods the owner approved (CloudMoods.cs, which look-dev keeps
    /// using); the game has one rain weather, so the range of rain comes from its moods; where the game's rule says snow, the
    /// same rows are light snow, snow, heavy snow and a blizzard (the drawing decides rain or snow per place).
    /// </summary>
    public static class WeatherTable
    {
        public sealed class Row
        {
            public string Name, SnowName;
            public float Weight;
            public readonly float[] Lo = new float[WeatherSim.Count], Hi = new float[WeatherSim.Count], Pull = new float[WeatherSim.Count];
            public override string ToString() => Name;
        }

        // One row: weight; cloud cover (density, 0-1, stored in threshold space); size; height; overcast; dark; storminess;
        // wind aloft m/s; gustiness; swirl; rain mm/h (null: none); fog as a share of the game's own extinction; the wind's
        // turn from the prevailing direction, degrees; lightning a minute (null: none). Pulls are 1 unless set after.
        private static Row R(string name, string snow, float weight, (float, float) cover, (float, float) size, (float, float) height,
            (float, float) overcast, (float, float) dark, (float, float) storm, (float, float) wind, (float, float) gust, (float, float) swirl,
            (float, float)? rain, (float, float) fog, (float, float) turn, (float, float)? lightning)
        {
            var r = new Row { Name = name, SnowName = snow ?? name, Weight = weight };
            void S(int i, (float, float) v) { r.Lo[i] = v.Item1; r.Hi[i] = v.Item2; r.Pull[i] = 1f; }
            S(WeatherSim.Cover, (PuffRenderer.FairThreshold(cover.Item2), PuffRenderer.FairThreshold(cover.Item1)));
            S(WeatherSim.Size, size); S(WeatherSim.Height, height); S(WeatherSim.Overcast, overcast); S(WeatherSim.Dark, dark);
            S(WeatherSim.Storminess, storm); S(WeatherSim.Wind, wind); S(WeatherSim.Direction, turn); S(WeatherSim.Gustiness, gust);
            S(WeatherSim.Swirl, swirl); S(WeatherSim.Rain, rain ?? (WeatherSim.None, WeatherSim.None)); S(WeatherSim.Fog, fog);
            S(WeatherSim.Haze, (0f, 0f)); S(WeatherSim.Lightning, lightning ?? (WeatherSim.None, WeatherSim.None));
            return r;
        }

        private static readonly (float, float) Calm = (0f, 0.05f), Plain = (0.9f, 1.1f), Ahead = (-10f, 10f);

        /// <summary>By SkyWeather: Clear, LightFog, HeavyFog, Rain, Storm.</summary>
        public static readonly Row[][] Table =
        {
            new[] {   // clear weather (CloudMoods.cs's six kinds)
                R("clear", null, 0.22f, (0f, 0f), (1f, 1f), (1f, 1f), (0f, 0f), (0f, 0f), (0f, 0f), (2f, 5f), (0.10f, 0.20f), Calm, null, Plain, Ahead, null),
                R("fair-weather cumulus", null, 0.26f, (0.07f, 0.14f), (0.70f, 0.90f), (0.55f, 0.80f), (0f, 0f), (0f, 0f), (0f, 0f), (4f, 7f), (0.15f, 0.25f), Calm, null, Plain, Ahead, null),
                R("scattered cumulus", null, 0.24f, (0.28f, 0.45f), (0.95f, 1.15f), (0.85f, 1.15f), (0f, 0f), (0f, 0.05f), (0f, 0f), (6f, 9f), (0.20f, 0.30f), Calm, null, Plain, Ahead, null),
                R("towering cumulus", null, 0.12f, (0.30f, 0.48f), (1.05f, 1.25f), (1.30f, 1.60f), (0f, 0f), (0f, 0.10f), (0f, 0f), (5f, 8f), (0.20f, 0.30f), Calm, null, Plain, Ahead, null),
                R("mostly cloudy", null, 0.10f, (0.55f, 0.72f), (1.05f, 1.25f), (0.90f, 1.20f), (0f, 0f), (0.05f, 0.20f), (0f, 0f), (8f, 11f), (0.20f, 0.30f), Calm, null, Plain, Ahead, null),
                R("high overcast", null, 0.06f, (0.50f, 0.50f), (0.95f, 1.10f), (0.40f, 0.70f), (0.65f, 1.00f), (0.25f, 0.35f), (0f, 0f), (9f, 12f), (0.15f, 0.25f), Calm, null, Plain, Ahead, null),
            },
            new[] {   // light fog: hazy
                R("hazy, partly cloudy", null, 0.5f, (0.30f, 0.50f), (1.00f, 1.10f), (0.75f, 0.95f), (0.30f, 0.60f), (0.15f, 0.25f), (0f, 0f), (5f, 8f), (0.10f, 0.20f), Calm, null, Plain, Ahead, null),
                R("hazy overcast", null, 0.5f, (0.50f, 0.60f), (1.05f, 1.15f), (0.80f, 1.00f), (0.80f, 1.00f), (0.25f, 0.35f), (0f, 0f), (5f, 8f), (0.10f, 0.20f), Calm, null, Plain, Ahead, null),
            },
            new[] {   // heavy fog
                R("fog overcast", null, 1f, (0.70f, 0.70f), (1.10f, 1.25f), (0.70f, 0.90f), (1f, 1f), (0.30f, 0.40f), (0.05f, 0.12f), (3f, 6f), (0.05f, 0.15f), Calm, null, Plain, Ahead, null),
            },
            new[] {   // rain: the game's one rain weather, so drizzle to heavy showers are moods (3.2: 1-2, 2-4, 4-8, 8-15 mm/h)
                R("drizzle", "light snow", 0.25f, (0.75f, 0.85f), (1.15f, 1.30f), (1.00f, 1.20f), (1f, 1f), (0.30f, 0.40f), (0.20f, 0.30f), (14f, 18f), (0.15f, 0.25f), (0.05f, 0.15f), (1f, 2f), Plain, (5f, 25f), null),
                R("light rain", "snow", 0.35f, (0.75f, 0.85f), (1.15f, 1.30f), (1.00f, 1.30f), (1f, 1f), (0.30f, 0.45f), (0.20f, 0.35f), (14f, 20f), (0.20f, 0.30f), (0.05f, 0.15f), (2f, 4f), Plain, (5f, 25f), null),
                R("steady rain", "steady snow", 0.25f, (0.80f, 0.90f), (1.20f, 1.35f), (1.00f, 1.30f), (1f, 1f), (0.38f, 0.50f), (0.30f, 0.40f), (16f, 22f), (0.20f, 0.30f), (0.10f, 0.20f), (4f, 8f), Plain, (5f, 25f), null),
                R("heavy showers", "heavy snow", 0.15f, (0.85f, 0.95f), (1.25f, 1.35f), (1.20f, 1.50f), (0.75f, 0.90f), (0.40f, 0.55f), (0.35f, 0.50f), (18f, 24f), (0.30f, 0.45f), (0.15f, 0.25f), (8f, 15f), Plain, (5f, 25f), null),
            },
            new[] {   // storm: packed, big and dark, towers among them; where it snows, a blizzard (no lightning strikes there: the game's rule)
                R("thunderstorm", "blizzard", 1f, (0.85f, 0.95f), (1.35f, 1.50f), (1.10f, 1.30f), (0.70f, 0.80f), (0.85f, 1.00f), (0.90f, 1.00f), (26f, 34f), (0.60f, 0.80f), (0.90f, 1.00f), (20f, 30f), Plain, (30f, 60f), (2f, 6f)),
            },
        };

        public static readonly string[] WeatherNames = { "clear weather", "light fog", "heavy fog", "rain", "storm" };

        public static Row[] Rows(int weather) => Table[Mathf.Clamp(weather, 0, Table.Length - 1)];

        /// <summary>The weather's mood for a slot, by weight from a hash of the weather, the slot and the seed; a "next" step
        /// holds its row from its slot on.</summary>
        public static Row Pick(int weather, long slot, uint seed, int stepped, long steppedFrom)
        {
            var rows = Rows(weather);
            if (stepped >= 0 && slot >= WeatherSim.Slot(steppedFrom)) return rows[stepped % rows.Length];
            float u = WeatherSim.Hash01(slot, seed ^ (uint)(weather + 1) * 0x85EBCA6Bu), acc = 0f, sum = 0f;
            foreach (var r in rows) sum += r.Weight;
            u *= sum;
            foreach (var r in rows) { acc += r.Weight; if (u < acc) return r; }
            return rows[rows.Length - 1];
        }

        /// <summary>The row whose name (or snow name) matches: the whole name, else the only one starting with it, else the
        /// only one containing it (case and commas ignored). Null with the names that matched (none or several).</summary>
        public static Row Find(string query, out string matches)
        {
            matches = "";
            string Norm(string x) => string.Join(" ", x.ToLowerInvariant().Replace(",", " ").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
            string q = Norm(query);
            var all = new System.Collections.Generic.List<Row>();
            foreach (var t in Table) all.AddRange(t);
            var hit = all.FindAll(k => Norm(k.Name) == q || Norm(k.SnowName) == q);
            if (hit.Count == 0) hit = all.FindAll(k => Norm(k.Name).StartsWith(q) || Norm(k.SnowName).StartsWith(q));
            if (hit.Count == 0) hit = all.FindAll(k => Norm(k.Name).Contains(q) || Norm(k.SnowName).Contains(q));
            if (hit.Count != 1) { matches = string.Join("; ", hit.ConvertAll(k => k.Name)); return null; }
            return hit[0];
        }

        /// <summary>Every mood, by weather, for the console.</summary>
        public static string List()
        {
            var parts = new string[Table.Length];
            for (int w = 0; w < Table.Length; w++)
                parts[w] = WeatherNames[w] + ": " + string.Join("; ", Array.ConvertAll(Table[w], k => k.SnowName != k.Name ? $"{k.Name} ({k.SnowName})" : k.Name));
            return string.Join(". ", parts);
        }
    }
}
