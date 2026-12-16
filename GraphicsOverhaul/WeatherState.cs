// Graphics Overhaul: the weather that's actually here, one set of numbers every effect reads (weather-design.md 3.2b). The
// numbers and their inertia are WeatherSim's; this feeds it the shared clock and the game's weather history, and gives the
// readers (the clouds, the drops, the wet ground, the fresh snow, the fog, the sky's haze, the sounds) what they need.
//
// Everyone sees the same weather: the clock is the host's network time (HawkNetworkManager.GetTimestep(), milliseconds, the
// clock the game's own weather runs on, WeatherSystem.cs:189, 231, 477), and the history is what the game syncs: the time of
// the last change and the weather before it (WeatherSystem's private changedTime and previousWeatherData, read by reflection;
// set on clients by its buffered RPC, WeatherSystem.cs:418-441, so a late joiner gets them too). A late joiner, a world
// loading and a clock that jumps all replay the state from 600 s before now through the change, rather than snapping to the
// goals. A change the game made "fully transitioned" (a world loading into its saved weather, WeatherSystem.cs:176) and the
// change on waking after a night's sleep (WorldManagerSleep.cs:111-117: SetMorning, then NextRndWeatherType) are sets, not
// transitions: the state lands settled in the new weather.
//
// TOOLKIT-GAP: the toolkit (0.4.3) has no weather or network-clock API. Public members of Game.dll and HawkNetworking.dll, each
// read in a NoInlining method inside a try; the three private fields by reflection. Anything missing: one log line, and the
// state runs as clear weather on the local clock.
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using HawkNetworking;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaul
{
    internal sealed class WeatherState
    {
        private readonly ManualLogSource _log;
        private readonly WeatherSim _sim = new WeatherSim();
        private bool _broken;

        /// <summary>The game's weather areas (what falls where); the plugin sets it.</summary>
        public WeatherFeature Places;

        public WeatherState(ManualLogSource log) { _log = log; }

        /// <summary>The simulation (the self-test reads and pins it through this).</summary>
        public WeatherSim Sim => _sim;

        /// <summary>The game's weather couldn't be read (a changed game?); the state runs as clear weather.</summary>
        public bool Broken => _broken || Places == null || Places.Broken;

        // ================================================================== every frame

        private UnityEngine.Object _ws;
        private object _curData, _prevSeen;
        private ulong _changedSeen;
        private float _nextRead;
        private bool _gameWeather;
        private double _lastClock = double.NaN;
        private float _lastReal;
        private float _lastTimeOfDay = float.NaN;
        private double _sleptAt = double.NegativeInfinity;
        private bool _waiting;

        /// <summary>The clock the state ran on this frame (ms): the network's, or the test clock.</summary>
        public double ClockMs { get; private set; }
        /// <summary>The network clock, ms (0 with no network manager).</summary>
        public double GameClockMs { get; private set; }
        /// <summary>The state is up and stepping (false before the first frame, and while a joining client's clock catches up).</summary>
        public bool Live { get; private set; }

        /// <summary>Called first in the plugin's Update: everything after reads this frame's values.</summary>
        public void Update()
        {
            float real = Time.unscaledTime;
            float dReal = _lastReal > 0f ? real - _lastReal : 0f;
            _lastReal = real;
            Game g = default;
            if (!_broken)
            {
                try { g = ReadGame(); }
                catch (Exception e) { Fail("the game's weather or network clock can't be read (a changed game?)", e); }
            }
            double gameClock = g.HasClock ? g.Clock : Time.unscaledTimeAsDouble * 1000.0;
            GameClockMs = gameClock;
            // A joining client's clock reads its own time since connecting until the host's first sync (up to a second).
            _waiting = g.HasClock && !g.Server && g.Clock < 2000.0;
            if (_waiting) { Live = false; return; }

            double clock = gameClock;
            if (_test)
            {
                if (!_testFrozen) _testMs += dReal * 1000.0 * _testSpeed;
                clock = _testMs;
            }
            ClockMs = clock;
            Sleep(gameClock);
            try { History(g, clock, real); }
            catch (Exception e) { Fail("the game's weather history can't be read", e); }
            _sim.Advance(clock);
            _lastClock = clock;
            Live = _sim.Started;
            Outputs();
        }

        /// <summary>A night's sleep jumps the time of day; the weather change the game makes with it is a set.</summary>
        private void Sleep(double clock)
        {
            if (!ModTime.HasCycle) { _lastTimeOfDay = float.NaN; return; }
            float t = ModTime.TimeOfDay;
            if (!float.IsNaN(_lastTimeOfDay) && Mathf.Abs(Mathf.DeltaAngle(_lastTimeOfDay, t)) > 10f) _sleptAt = clock;
            _lastTimeOfDay = t;
        }

        /// <summary>Reads the game's weather history when something may have changed, and gives it to the simulation.</summary>
        private void History(Game g, double clock, float real)
        {
            if (!g.Exists)
            {
                if (_gameWeather || !_sim.Started) _sim.SetWeather(0, 0, 0, true);   // no weather here (a menu): clear
                _gameWeather = false;
                _ws = null;
                return;
            }
            bool newInstance = !ReferenceEquals(g.Instance, _ws);
            if (newInstance) { _ws = g.Instance; ReadFogEnds(g.Instance); _changedSeen = _classified = ulong.MaxValue; }
            bool clockJumped = !double.IsNaN(_lastClock) && Math.Abs(clock - _lastClock) > 5000.0;
            if (!newInstance && _gameWeather && ReferenceEquals(g.Data, _curData) && real < _nextRead && !clockJumped && !_testChanged) return;
            _nextRead = real + 1f;   // same-weather sets and moved change times show only in the private fields
            _gameWeather = true;
            _curData = g.Data;
            var h = ReadHistory(g.Instance);
            if (h.Changed == _changedSeen && ReferenceEquals(h.Previous, _prevSeen) && !_testChanged) return;
            bool fresh = h.Changed != _changedSeen;
            _changedSeen = h.Changed;
            _prevSeen = h.Previous;
            long changed = unchecked((long)h.Changed);   // set back past 0 by a "fully transitioned" set right after connecting
            // A set rather than a transition: the RPC's own send time is its change time plus the transition (clients; the host
            // too if it hears its own RPC); else, on the host, the change is already that old when first seen.
            // Classified once per change, so going back from the test clock doesn't take an old change for a set.
            bool instant = LastInstant;
            if (h.Changed != _classified)
            {
                _classified = h.Changed;
                long sent = unchecked((long)(h.Sent - h.Changed));
                float threshold = Mathf.Max(400f, 500f * h.Transition);
                instant = h.Sent != 0 && sent >= 0 && sent < 3_600_000 ? sent >= threshold : g.Clock - changed >= threshold;
                if (!_test && Math.Abs(changed - _sleptAt) <= 3000.0) instant = true;   // the change made on waking
            }
            int cur = (int)Classify(g.Data), prev = h.Previous != null ? (int)Classify(h.Previous) : cur;
            long at = changed;
            if (_test) at = (long)(_testMs - Math.Max(0.0, g.Clock - changed));   // the test clock: as long ago on it
            _testChanged = false;
            if (fresh && !_firstHistory) _log.LogInfo($"Weather: {WeatherTable.WeatherNames[prev]} to {WeatherTable.WeatherNames[cur]} ('{g.Title}'), " +
                                                     $"{(instant ? "set at once" : "changing")}, {(g.Clock - changed) / 1000.0:0.0} s ago");
            _firstHistory = false;
            LastInstant = instant;
            _sim.SetWeather(prev, cur, at, instant);
        }

        private bool _firstHistory = true, _testChanged;
        private ulong _classified = ulong.MaxValue;

        /// <summary>Whether the last change seen was a set (no transition).</summary>
        public bool LastInstant { get; private set; }

        private void Fail(string why, Exception e)
        {
            if (_broken) return;
            _broken = true;
            _log.LogWarning($"Weather state: {why}: {e.Message}; the weather runs as clear on the local clock");
            _sim.SetWeather(0, 0, 0, true);
        }

        // ================================================================== the game

        private struct Game
        {
            public bool Exists, HasClock, Server;
            public double Clock;
            public UnityEngine.Object Instance;
            public object Data;   // the current WeatherDataScriptableObject
            public string Title;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Game ReadGame()
        {
            var g = new Game();
            if (HawkNetworkManager.InstanceExists)
            {
                var nm = HawkNetworkManager.DefaultInstance;
                if (nm) { g.HasClock = true; g.Clock = nm.GetTimestep(); g.Server = nm.IsServer(); }
            }
            if (!UnitySingleton<WeatherSystem>.InstanceExists) return g;
            var ws = UnitySingleton<WeatherSystem>.Instance;
            if (!ws || !ws.isActiveAndEnabled) return g;
            var cur = ws.GetCurrentWeatherData();
            if (cur == null || cur.data == null) return g;
            g.Exists = true;
            g.Instance = ws;
            g.Data = cur.data;
            g.Title = cur.data.title;
            return g;
        }

        private struct Hist { public ulong Changed, Sent; public object Previous; public float Transition; }

        private static FieldInfo _fChanged, _fPrevious, _fSent;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Hist ReadHistory(UnityEngine.Object instance)
        {
            var ws = (WeatherSystem)instance;
            const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic;
            _fChanged ??= typeof(WeatherSystem).GetField("changedTime", F) ?? throw new MissingFieldException("WeatherSystem.changedTime");
            _fPrevious ??= typeof(WeatherSystem).GetField("previousWeatherData", F) ?? throw new MissingFieldException("WeatherSystem.previousWeatherData");
            _fSent ??= typeof(WeatherSystem).GetField("setWeatherTimestep", F);
            var prev = _fPrevious.GetValue(ws) as WeatherData;
            var cur = ws.GetCurrentWeatherData();
            return new Hist
            {
                Changed = (ulong)_fChanged.GetValue(ws),
                Sent = _fSent != null ? (ulong)_fSent.GetValue(ws) : 0,
                Previous = prev?.data,
                Transition = cur?.data != null ? cur.data.transitionTime : 1f,
            };
        }

        /// <summary>The weather the table knows, from the game's weather data (not its eased fog): a storm, rain, then by its
        /// fog end (2000 m clear, 800 light fog, 200 heavy fog).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static SkyWeather Classify(object data)
        {
            var d = data as WeatherDataScriptableObject;
            if (d == null) return SkyWeather.Clear;
            if (d.bIsStorm) return SkyWeather.Storm;
            if (d.rainState != WeatherIntensity.None) return SkyWeather.Rain;
            return d.fogEndDistance >= 1400f ? SkyWeather.Clear : d.fogEndDistance >= 500f ? SkyWeather.LightFog : SkyWeather.HeavyFog;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ReadFogEnds(UnityEngine.Object instance)
        {
            var all = ((WeatherSystem)instance).GetAllWeatherData();
            if (all == null) return;
            var seen = new bool[_sim.FogEnds.Length];
            var names = new System.Collections.Generic.List<string>();
            foreach (var w in all)
            {
                if (w?.data == null) continue;
                int k = (int)Classify(w.data);
                names.Add($"'{w.data.title}' {WeatherTable.WeatherNames[k]} (fog {w.data.fogEndDistance:0} m, change {w.data.transitionTime:0.#} s)");
                if (seen[k]) continue;
                seen[k] = true;
                _sim.FogEnds[k] = w.data.fogEndDistance;
            }
            _log.LogInfo("Weather: the game's weathers: " + string.Join(", ", names));
        }

        // ================================================================== the test clock (the self-test's)

        private bool _test, _testFrozen;
        private double _testMs, _testSpeed = 1.0;

        /// <summary>The test clock: runs speed times faster than real time from the state's clock now (0: frozen); null goes
        /// back to the network clock (a jump: the state replays).</summary>
        public void TestClock(double? speed)
        {
            if (speed == null)
            {
                _test = false;
                _changedSeen = ulong.MaxValue;   // the history read again on the game's clock
                _testChanged = true;
                return;
            }
            if (!_test) { _testMs = double.IsNaN(_lastClock) ? GameClockMs : _lastClock; _testChanged = true; }
            _test = true;
            _testFrozen = speed.Value <= 0.0;
            _testSpeed = Math.Max(0.0, speed.Value);
        }

        /// <summary>Moves the test clock on by seconds and brings the state there at once (many steps a frame).</summary>
        public void TestStep(double seconds)
        {
            if (!_test) return;
            _testMs += seconds * 1000.0;
            ClockMs = _testMs;
            _sim.Advance(_testMs);
            _lastClock = _testMs;
            Live = _sim.Started;
            Outputs();
        }

        public bool Testing => _test;

        // ================================================================== what the readers read

        /// <summary>The rain rate R (water equivalent, mm/h): rain or snow, by place.</summary>
        public float Rate { get; private set; }
        /// <summary>Today's 0-1 amount for the drops, the wet ground and the fresh snow until W2b redoes them from R: light rain
        /// (3 mm/h) 0.35, a storm (25) 1.</summary>
        public float Amount { get; private set; }
        /// <summary>How far into heavy it is, 0 (light or less) to 1.</summary>
        public float Heavy { get; private set; }
        /// <summary>The storm, 0 to 1, from the clouds' storminess (0.5 to 0.85, as the sound's gate had it).</summary>
        public float Storm { get; private set; }
        /// <summary>FMOD's WeatherIntensity, 0 to 2: light rain (3 mm/h) 1, a storm (20 and more) 2.</summary>
        public float Intensity { get; private set; }
        /// <summary>Lightning strikes a minute.</summary>
        public float Lightning { get; private set; }
        /// <summary>The fog's end, metres (95% opaque), and the sky's haze 0-1: the Air group.</summary>
        public float FogEnd { get; private set; } = 2000f;
        /// <summary>The rain's own part of the fog's extinction (per km): gone under cover.</summary>
        public float RainFog => WeatherSim.RainFog * Rate;
        public float Haze { get; private set; }
        /// <summary>The wind aloft (m/s, x and z): the clouds drift with it.</summary>
        public Vector2 WindAloft { get; private set; }
        /// <summary>The gust layer's factor now (about 1 ± the gustiness), the snow's swirl burst (0-1) and the storm's quick
        /// veer (-1 to 1), from the shared clock.</summary>
        public float Gust { get; private set; } = 1f;
        public float Burst { get; private set; }
        public float Veer { get; private set; }
        /// <summary>The clouds' mood now, and the one their goals hold.</summary>
        public CloudSky.Mood Clouds { get; private set; } = new CloudSky.Mood(0.18f, 1f, 0.9f, 0f);
        public CloudSky.Mood CloudsGoal { get; private set; } = new CloudSky.Mood(0.18f, 1f, 0.9f, 0f);
        /// <summary>How fast the clouds are changing after a change of the game's weather (0 otherwise: a mood drifting
        /// inside one weather doesn't speed them up, the owner).</summary>
        public float CloudChange { get; private set; }
        /// <summary>The game's weather as the table knows it, and the mood's name (the snow name where snow falls is the
        /// reader's).</summary>
        public SkyWeather Weather { get; private set; }
        public string Mood { get; private set; } = "";

        private void Outputs()
        {
            var s = _sim;
            float r = Mathf.Max(0f, s.Value(WeatherSim.Rain));
            Rate = r;
            Amount = AmountFor(r);
            Heavy = Mathf.Clamp01((Amount - 0.35f) / 0.65f);
            Storm = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.5f, 0.85f, s.Value(WeatherSim.Storminess)));
            Intensity = IntensityFor(r);
            Lightning = Mathf.Max(0f, s.Value(WeatherSim.Lightning));
            FogEnd = 3000f / Mathf.Max(0.3f, s.Value(WeatherSim.Fog));
            Haze = Mathf.Clamp01(s.Value(WeatherSim.Haze));
            float dir = s.Value(WeatherSim.Direction) * Mathf.Deg2Rad, wind = s.Value(WeatherSim.Wind);
            WindAloft = new Vector2(Mathf.Cos(dir), Mathf.Sin(dir)) * wind;
            Gust = s.GustAt(ClockMs);
            Burst = s.BurstAt(ClockMs);
            Veer = WeatherSim.VeerAt(ClockMs);
            Clouds = new CloudSky.Mood(PuffRenderer.DensityFor(s.Value(WeatherSim.Cover)), s.Value(WeatherSim.Size), s.Value(WeatherSim.Height),
                s.Value(WeatherSim.Storminess), s.Value(WeatherSim.Overcast), s.Value(WeatherSim.Dark), wind);
            CloudsGoal = new CloudSky.Mood(PuffRenderer.DensityFor(s.Goal(WeatherSim.Cover)), s.Goal(WeatherSim.Size), s.Goal(WeatherSim.Height),
                s.Goal(WeatherSim.Storminess), s.Goal(WeatherSim.Overcast), s.Goal(WeatherSim.Dark), s.Goal(WeatherSim.Wind));
            // Only a change of the game's weather speeds the clouds up (for about three of their settle times after it).
            CloudChange = ClockMs - s.ChangeMs < 3.0 * 75_000.0 && s.Previous != s.Current ? s.CloudChange : 0f;
            Weather = (SkyWeather)s.Current;
            var row = s.Row;
            bool held = s.HeldRow != null;
            if (!ReferenceEquals(row, _moodRow) || _moodPins != PinCount() || held != _moodHeld)
            {
                _moodRow = row;
                _moodHeld = held;
                _moodPins = PinCount();
                Mood = row.Name + (s.HeldRow != null ? " (held)" : "") + (_moodPins > 0 ? ", values pinned" : "");
            }
            if (BarsOn) FillBars();
        }

        private WeatherTable.Row _moodRow;
        private int _moodPins;
        private bool _moodHeld;

        private int PinCount() { int n = 0; for (int i = 0; i < WeatherSim.Count; i++) if (_sim.Pinned(i) != null) n++; return n; }

        /// <summary>R (mm/h) to today's 0-1 amount: light rain 0.35 at 3 mm/h, 1 at 25; drizzle eases in from 0.</summary>
        public static float AmountFor(float r) => r <= 0f ? 0f : r <= 3f ? 0.35f * Mathf.Sqrt(r / 3f) : Mathf.Min(1f, 0.35f + 0.65f * (r - 3f) / 22f);

        /// <summary>R to FMOD's WeatherIntensity: 1 at 3 mm/h (the game's light rain), 2 from 20 (its storm).</summary>
        public static float IntensityFor(float r) => r <= 0f ? 0f : r < 3f ? r / 3f : 1f + Mathf.Clamp01((r - 3f) / 17f);

        /// <summary>The wind at the ground where kind falls (m/s, before the gusts): the wind aloft scaled down, more in a
        /// storm, most in a blizzard (light rain 3 to 6, a storm 12, a blizzard 18, as the drops had it).</summary>
        public float SurfaceWind(Precip kind) => WindAloft.magnitude * Mathf.Lerp(0.25f, kind == Precip.Snow ? 0.6f : 0.4f, Storm);

        /// <summary>What falls at a point (the game's rule per place: its weather volumes and the build's default).</summary>
        public Precip KindAt(Vector3 p) => Places == null ? Precip.None : Places.At(p);

        /// <summary>How hard it rains at a point, 0 to 1; indoors too (it rains outside).</summary>
        public float RainAt(Vector3 p) => KindAt(p) == Precip.Rain ? Amount : 0f;

        /// <summary>How hard it snows at a point, 0 to 1.</summary>
        public float SnowAt(Vector3 p) => KindAt(p) == Precip.Snow ? Amount : 0f;

        // ================================================================== the console and the sliders (local only)

        /// <summary>Every value to its goal with no velocity (the console's "now", the self-test's after setting a weather).</summary>
        public void Snap() { _sim.Snap(); Outputs(); }

        /// <summary>Holds the mood whose name matches whatever the weather (null lets go); its name, or null with what matched.</summary>
        public string Hold(string query, out string matches)
        {
            matches = "";
            if (query == null) { _sim.Hold(null); return null; }
            var row = WeatherTable.Find(query, out matches);
            if (row == null) return null;
            _sim.Hold(row);
            return row.Name;
        }

        public string Held => _sim.HeldRow?.Name;
        public string Stepped => _sim.Stepped;
        /// <summary>The weather's next mood from now on (a hold: the shared clock isn't moved); its name.</summary>
        public string Next() => _sim.Next().Name;
        public void Release() => _sim.Release();

        /// <summary>The mood seed (the same on every machine unless a test pins another).</summary>
        public uint Seed { get => _sim.Seed; set => _sim.Seed = value; }

        /// <summary>The sliders as shown: cover as the share of sky covered (0-1), direction 0-360 degrees, the rest as stepped.</summary>
        public static readonly float[] BarMin = { 0f, 0.3f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f };
        public static readonly float[] BarMax = { 1f, 2f, 3f, 1f, 1f, 1f, 60f, 360f, 1f, 1f, 35f, 40f, 1f, 10f };

        /// <summary>Filled every frame while on (the self-test's sliders page): value, goal, sweet spot, pin (NaN: none).</summary>
        public bool BarsOn = false;
        public readonly float[] BarValue = new float[WeatherSim.Count], BarGoal = new float[WeatherSim.Count],
            BarLo = new float[WeatherSim.Count], BarHi = new float[WeatherSim.Count], BarPin = new float[WeatherSim.Count];

        private void FillBars()
        {
            for (int i = 0; i < WeatherSim.Count; i++)
            {
                var sw = _sim.Sweet(i);
                var pin = _sim.Pinned(i);
                BarValue[i] = Shown(i, _sim.Value(i));
                BarGoal[i] = Shown(i, _sim.Goal(i));
                float a = Shown(i, sw.x), b = Shown(i, sw.y);
                BarLo[i] = Mathf.Min(a, b); BarHi[i] = Mathf.Max(a, b);
                if (i == WeatherSim.Direction && BarHi[i] - BarLo[i] > 180f) { BarLo[i] = Shown(i, sw.x); BarHi[i] = BarLo[i] + (sw.y - sw.x); }
                BarPin[i] = pin.HasValue ? Shown(i, pin.Value) : float.NaN;
            }
        }

        /// <summary>A stepped value as the sliders show it.</summary>
        public static float Shown(int i, float v) =>
            i == WeatherSim.Cover ? PuffRenderer.DensityFor(v) : i == WeatherSim.Direction ? Mathf.Repeat(v, 360f) : v;

        /// <summary>Pins parameter i's goal at a value as shown (null lets go).</summary>
        public void PinShown(int i, float? shown)
        {
            if (shown == null) { _sim.Pin(i, null); return; }
            float v = Mathf.Clamp(shown.Value, BarMin[i], BarMax[i]);
            if (i == WeatherSim.Cover) v = PuffRenderer.FairThreshold(v);
            else if (i == WeatherSim.Direction)
            {
                // Unwrapped next to the value now, so the spring turns the short way.
                float now = _sim.Value(i);
                v = now + Mathf.DeltaAngle(now, v);
            }
            _sim.Pin(i, v);
        }

        /// <summary>Parameter i's pin as shown, or null.</summary>
        public float? PinOf(int i) { var p = _sim.Pinned(i); return p.HasValue ? Shown(i, p.Value) : (float?)null; }

        /// <summary>Parameter i's value as shown.</summary>
        public float ShownValue(int i) => Shown(i, _sim.Value(i));
    }
}
