// Graphics Overhaul: the weather's sounds follow the drawn sky (lighting step 1f; D69, D71). The game switches its rain loop and
// its storm sound at once when the weather changes, while the mod's clouds ease into the new weather over a minute or two; so
// the mod holds the rain and storm sounds to what the sky shows, and thunder plays only with lightning a local camera can see.
//
// TOOLKIT-GAP: the toolkit (0.4.3) has no weather or sound API (docs: graphics-overhaul.md, "Still needed", Weather). This file
// is the mod's only use of game types: public members of Game.dll and Utils.dll (GameLibs, not publicized; strict-check), each
// game read in a NoInlining method inside a try, and FMOD's public Studio API (FMODUnity.dll, third-party, like the
// post-processing assembly). Anything missing turns this feature off with one log line; the game's sounds then stay as they are.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using ModdingToolkit;
using UnityEngine;
using Studio = FMOD.Studio;

namespace GraphicsOverhaul
{
    /// <summary>What falls at a camera, by the game's own lookup (the scene's default, then a weather area).</summary>
    internal enum Precip { None, Rain, Snow }

    internal sealed class WeatherFeature : IDisposable
    {
        // The game's serialized values (GameplayCameraRainData.sound, the storm's strike particle's playEvent, WeatherSystem's
        // parameter names, WeatherSystem.cs:60-71). Private in the game, so copied here; the self-test (wx-sound) checks them
        // against the game's on each build.
        internal static readonly string[] Loops = { "event:/Ambience/Amb_2D_Rain", "event:/Ambience/Amb_2D_Snow" };
        internal const string StrikeSound = "event:/Ambience/Amb_LightningStrike";
        // The game also writes "IsRaining" (WeatherSystem.cs:352), which no bank defines (run wx-probe-a): not held.
        internal const string ParamStorm = "IsStorm", ParamIntensity = "WeatherIntensity";

        // The gates. Storm: on the drawn sky's storminess (storm moods draw 0.9 to 1, rain and showers at most 0.5, CloudMoods.cs).
        // Precipitation: on how far the drawn sky has come toward the weather's own since the weather last changed.
        public float StormFrom = 0.5f, StormTo = 0.85f;
        public float PrecipFrom = 0.4f, PrecipTo = 0.8f;
        /// <summary>Heights above the strike's ground point tested for a view of the bolt, metres.</summary>
        public float[] BoltHeights = { 1f, 15f, 50f, 104f, 200f, 310f };   // the strike's forks hang 104 m and 310 m up

        private readonly ManualLogSource _log;
        private readonly CloudsFeature _clouds;
        private readonly ConfigEntry<bool> _enabled;
        private bool _broken;
        private string _brokenWhy;

        /// <summary>0 to 1: how far the storm sounds may come through (1: the game's own).</summary>
        public float StormGate { get; private set; } = 1f;
        /// <summary>0 to 1: how far the rain or snow sounds and particles may come through (1: the game's own).</summary>
        public float PrecipGate { get; private set; } = 1f;
        /// <summary>The mod holds the sounds to the drawn sky now (its clouds are drawn and the feature is on).</summary>
        public bool Gating { get; private set; }
        /// <summary>What the mod puts out: WeatherIntensity, and the share of the loops' volume and the particles' rate.</summary>
        public float Intensity { get; private set; }
        public float Volume { get; private set; } = 1f;
        public int Strikes { get; private set; }
        public int MutedHidden { get; private set; }
        public string LastStrike { get; private set; } = "";
        /// <summary>The share of the game's rain and snow particles kept (0 while the mod draws its own: Precip.cs).</summary>
        public float GameShare = 1f;
        /// <summary>The game's storm flag (IsStorm) as it last wrote it.</summary>
        public bool GameStorm => _gameStorm;
        public bool Broken => _broken;
        /// <summary>Thunder rumbles muted (the game's storm plays them with no strike; D69).</summary>
        public int RumblesMuted { get; private set; }
        public bool MuteRumbles = true;

        // Progress toward the weather's sky, from the last change (of the game's weather, or of the drawn sky's kind): the
        // drawn mood then and the values put out then.
        private SkyWeather _weather;
        private bool _hadWeather;
        private CloudSky.Mood _from;
        private float _fromIntensity, _fromVolume;
        private object _gameData;           // the game's weather (its data object) at the last change
        private bool _pending, _pendingSawUnmoved;   // the game's weather changed, the drawn sky's kind not yet
        private float _pendingSince;

        // FMOD.
        private readonly Studio.EventDescription[] _loopDesc;
        private Studio.EventDescription _strikeDesc;
        private readonly HashSet<IntPtr> _strikeSeen = new HashSet<IntPtr>(), _strikeNow = new HashSet<IntPtr>();
        private readonly HashSet<IntPtr> _loopTouched = new HashSet<IntPtr>();
        private bool _paramsOwned;
        private bool _discreteStorm, _discreteIntensity;

        // The game's weather.
        private UnityEngine.Object _ws;     // the WeatherSystem subscribed to
        private readonly Action<int, Vector3> _onStrike;
        private readonly Action<int> _onRain;
        private readonly Action<WorldKind> _onUnload;
        private float _gameRain;            // the WeatherIntensity the game last wrote
        private bool _gameStorm;            // and IsStorm

        // The camera's rain particles (the game's, under GameplayCameraFX's unparented fx object).
        private readonly Dictionary<ParticleSystem, float> _rates = new Dictionary<ParticleSystem, float>();
        private float _particlesAt = -1f, _particlesGate = -1f;

        public WeatherFeature(BaseUnityPlugin mod, ManualLogSource log, CloudsFeature clouds, ConfigEntry<bool> enabled)
        {
            _log = log;
            _clouds = clouds;
            _enabled = enabled;
            _loopDesc = new Studio.EventDescription[Loops.Length];
            _onStrike = OnStrike;
            _onRain = OnRainState;
            _onUnload = _ => Release();
            ModWorld.Unloading += _onUnload;
        }

        private void Fail(string why, Exception e = null)
        {
            if (_broken) return;
            _broken = true;
            _brokenWhy = why;
            _log.LogWarning($"Weather: {why}{(e != null ? ": " + e.Message : "")}; the game's weather sounds stay as they are");
            try { Release(); } catch { }
        }

        /// <summary>Every frame, after the clouds' update (it reads their mood).</summary>
        public void Update()
        {
            if (_broken) return;
            Game g;
            try { g = ReadGame(); }
            catch (Exception e) { Fail("the game's weather can't be read (a changed game?)", e); return; }
            bool on = _enabled.Value && g.Exists && ModCameras.All.Count > 0;
            bool drawn = on && _clouds != null && _clouds.CanCapture;
            try { Subscribe(g); }
            catch (Exception e) { Fail("the strike event can't be followed", e); return; }
            if (!on)
            {
                UpdateGates(false, g); Release();
                try { if (GameShare < 1f) ApplyParticles(); }   // the mod's own rain and snow still replace the game's
                catch (Exception e) { Fail("the rain particles", e); }
                return;
            }
            try
            {
                FindEvents();
                _gameStorm = g.Storm;
                Gating = drawn;
                UpdateGates(drawn, g);
                ApplyParams();
                ApplyLoops();
                TrackStrikeSounds();
                MuteRumbleChannels();
            }
            catch (Exception e) { Fail("FMOD", e); return; }
            try { ApplyParticles(); }
            catch (Exception e) { Fail("the rain particles", e); }
        }

        private void UpdateGates(bool drawn, Game g)
        {
            if (!drawn)
            {
                StormGate = PrecipGate = 1f;
                Intensity = _gameRain;
                Volume = 1f;
                _hadWeather = _pending = false;
                return;
            }
            float now = Time.unscaledTime;
            var mood = _clouds.Mood;
            if (!_hadWeather) { _hadWeather = true; _weather = _clouds.Weather; _gameData = g.Data; Restart(mood); }
            if (!ReferenceEquals(g.Data, _gameData))
            {
                // The game's weather changed; its fog (which the clouds read) eases over its transition, so the drawn sky's
                // kind follows a few seconds later. Nothing comes through until it does.
                _gameData = g.Data;
                _pending = true;
                _pendingSawUnmoved = false;
                _pendingSince = now;
                Restart(mood);
            }
            if (_clouds.Weather != _weather) { _weather = _clouds.Weather; _pending = false; Restart(mood); }
            if (_pending)
            {
                // Two weathers of one kind: the hold ends with the game's transition (its flag is stale on the first frame).
                _pendingSawUnmoved |= !g.Moved;
                if (g.Moved && (_pendingSawUnmoved || now - _pendingSince > 2f)) _pending = false;
            }
            StormGate = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(StormFrom, StormTo, mood.Storm));
            float p = 0f;
            if (!_pending)
            {
                var target = _clouds.MoodTarget;
                float whole = Dist(_from, target), left = Dist(mood, target);
                p = whole < 0.02f ? 1f : Mathf.Clamp01(1f - left / whole);
            }
            PrecipGate = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(PrecipFrom, PrecipTo, p));
            Outputs();
        }

        /// <summary>Up: from where it was toward the game's, with the sky. Down: the game's at once (out of rain the game
        /// stops the loop and the particles at once).</summary>
        private void Outputs()
        {
            if (_gameRain <= _fromIntensity) _fromIntensity = _gameRain;
            Intensity = Mathf.Lerp(_fromIntensity, _gameRain, PrecipGate);
            Volume = Mathf.Lerp(_fromVolume, 1f, PrecipGate);
        }

        /// <summary>A change: what's put out now is the start, and progress counts from the drawn mood now.</summary>
        private void Restart(CloudSky.Mood mood)
        {
            _from = mood;
            _fromIntensity = Intensity;
            _fromVolume = _gameRain > 0f ? Volume : 0f;   // nothing falling (clear to rain): from silence; else from the share now
        }

        private static float Dist(CloudSky.Mood a, CloudSky.Mood b)
        {
            float d = a.Density - b.Density, s = a.Storm - b.Storm, o = a.Overcast - b.Overcast, k = a.Dark - b.Dark;
            return Mathf.Sqrt(d * d + s * s + o * o + k * k);
        }

        // ---- the game's state ----

        private struct Game
        {
            public bool Exists;
            public UnityEngine.Object Instance;
            public object Data;        // the current weather's data object: a new one is a change of weather
            public bool Storm, Moved;
            public int RainTarget;     // WeatherIntensity: 0 none, 1 light, 2 heavy
            public Precip Default;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Game ReadGame()
        {
            if (!UnitySingleton<WeatherSystem>.InstanceExists) return default;
            var ws = UnitySingleton<WeatherSystem>.Instance;
            if (!ws || !ws.isActiveAndEnabled) return default;
            var cur = ws.GetCurrentWeatherData();
            return new Game
            {
                Exists = cur != null && cur.data != null,
                Instance = ws,
                Data = cur?.data,
                Storm = ws.IsStorm(),
                Moved = ws.HasMovedToWeather(),
                RainTarget = (int)ws.GetRainState(),
                Default = ToPrecip(ws.GetDefaultRainingType()),
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Precip ToPrecip(WeatherRainingType t) => t == WeatherRainingType.Rain ? Precip.Rain : t == WeatherRainingType.Snow ? Precip.Snow : Precip.None;

        /// <summary>What falls at a point, as the game decides for its rain effect (GameplayCameraFX.cs:212-230): the scene's
        /// default, then a weather area within 0.5 m (the first that says what falls; one that says nothing ends the search).</summary>
        public Precip At(Vector3 p)
        {
            if (_broken) return Precip.None;
            try { return AtGame(p); } catch (Exception e) { Fail("the weather areas", e); return Precip.None; }
        }

        private static readonly Collider[] Overlap = new Collider[10];
        private static int _weatherMask = -1;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Precip AtGame(Vector3 p)
        {
            if (!UnitySingleton<WeatherSystem>.InstanceExists) return Precip.None;
            var t = ToPrecip(UnitySingleton<WeatherSystem>.Instance.GetDefaultRainingType());
            if (_weatherMask == -1) _weatherMask = LayerMask.GetMask("Weather");
            int n = Physics.OverlapSphereNonAlloc(p, 0.5f, Overlap, _weatherMask, QueryTriggerInteraction.Collide);
            for (int i = 0; i < n; i++)
            {
                var wt = Overlap[i] ? Overlap[i].GetComponentInParent<WeatherTrigger>() : null;
                if (!wt) continue;
                t = ToPrecip(wt.GetWeatherRainingType());
                if (t == Precip.None) break;
            }
            return t;
        }

        /// <summary>What lies on the ground at a point: what falls there (At), except that a no-weather volume (an interior, the
        /// temple, the mountain base) keeps the scene's default, since the game marks them so no rain falls in them, not for
        /// what's outside. So 1.2's island is snow everywhere but the jungle's rain zone, and 1.1's only on the snow
        /// mountain.</summary>
        public Precip GroundAt(Vector3 p)
        {
            if (_broken) return Precip.None;
            try
            {
                var t = AtGame(p);
                return t != Precip.None ? t : DefaultGame();
            }
            catch (Exception e) { Fail("the weather areas", e); return Precip.None; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Precip DefaultGame() =>
            UnitySingleton<WeatherSystem>.InstanceExists ? ToPrecip(UnitySingleton<WeatherSystem>.Instance.GetDefaultRainingType()) : Precip.None;

        /// <summary>What falls on a strike's point, as the game decides whether lightning may strike there
        /// (WeatherSystem.cs:330-338): a weather area hit straight down from 450 m, else the scene's default.</summary>
        public Precip AtStrike(Vector3 p)
        {
            if (_broken) return Precip.None;
            try { return StrikeGround(p); } catch (Exception e) { Fail("the weather areas", e); return Precip.None; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Precip StrikeGround(Vector3 p)
        {
            if (!UnitySingleton<WeatherSystem>.InstanceExists) return Precip.None;
            var t = ToPrecip(UnitySingleton<WeatherSystem>.Instance.GetDefaultRainingType());
            if (_weatherMask == -1) _weatherMask = LayerMask.GetMask("Weather");
            if (Physics.Raycast(new Vector3(p.x, 450f, p.z), Vector3.down, out var hit, float.PositiveInfinity, _weatherMask, QueryTriggerInteraction.Collide))
            {
                var wt = hit.collider.GetComponentInParent<WeatherTrigger>();
                if (wt) t = ToPrecip(wt.GetWeatherRainingType());
            }
            return t;
        }

        // ---- lightning ----

        private void Subscribe(Game g)
        {
            var ws = g.Exists ? g.Instance : null;
            if (ws == _ws) return;
            if (_ws) { Unhook(_ws, _onStrike); UnhookRain(_ws, _onRain); }
            _ws = ws;
            if (!ws) return;
            Hook(ws, _onStrike);
            HookRain(ws, _onRain);
            // Until the game next writes it: what FMOD holds now, if the mod hasn't written it (else the target's, once there).
            if (!_paramsOwned && FMODUnity.RuntimeManager.StudioSystem.getParameterByName(ParamIntensity, out float _, out float fin) == FMOD.RESULT.OK)
                _gameRain = fin;
            else _gameRain = g.Moved ? g.RainTarget : 0f;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Hook(UnityEngine.Object ws, Action<int, Vector3> cb) => ((WeatherSystem)ws).onLightingStrike += Relay(cb);
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Unhook(UnityEngine.Object ws, Action<int, Vector3> cb) => ((WeatherSystem)ws).onLightingStrike -= Relay(cb);
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void HookRain(UnityEngine.Object ws, Action<int> cb) => ((WeatherSystem)ws).onRainingStateChanged += RainRelay(cb);
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void UnhookRain(UnityEngine.Object ws, Action<int> cb) => ((WeatherSystem)ws).onRainingStateChanged -= RainRelay(cb);

        private static readonly Dictionary<Action<int>, object> RainRelays = new Dictionary<Action<int>, object>();
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeatherSystem.RainingStateChanged RainRelay(Action<int> cb)
        {
            if (!RainRelays.TryGetValue(cb, out var d)) RainRelays[cb] = d = new WeatherSystem.RainingStateChanged(state => cb((int)state));
            return (WeatherSystem.RainingStateChanged)d;
        }

        /// <summary>The game has just written WeatherIntensity (WeatherSystem.cs:349-353), and the camera's effect, called
        /// before this, may have just started its loop at full volume (GameplayCameraFX.cs:299-303). Both held again at once,
        /// so FMOD never mixes a frame of them.</summary>
        private void OnRainState(int state)
        {
            _gameRain = state;
            if (_broken || !Gating) return;
            try
            {
                Outputs();
                ApplyParams();
                ApplyLoops();
            }
            catch (Exception e) { Fail("FMOD", e); }
        }

        private static readonly Dictionary<Action<int, Vector3>, object> Relays = new Dictionary<Action<int, Vector3>, object>();
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeatherSystem.ThunderLighting Relay(Action<int, Vector3> cb)
        {
            if (!Relays.TryGetValue(cb, out var d)) Relays[cb] = d = new WeatherSystem.ThunderLighting((type, pos) => cb((int)type, pos));
            return (WeatherSystem.ThunderLighting)d;
        }

        /// <summary>A strike from the weather (host or client, the same frame its particle and sound start): its sound is
        /// stopped at once unless a local camera can see the bolt. (No weather strike lands under snow: the game strikes only
        /// where rain falls, WeatherSystem.cs:330-344, so a blizzard has none, D71.)</summary>
        private void OnStrike(int type, Vector3 pos)
        {
            if (_broken || !_enabled.Value || ModCameras.All.Count == 0) return;
            try
            {
                Strikes++;
                string where = $"({pos.x:0},{pos.y:0},{pos.z:0}) under {AtStrike(pos)}";
                if (Visible(pos, out string who)) { LastStrike = $"heard at {where}, seen by {who}"; return; }
                MutedHidden++;
                int stopped = StopNewStrikeSounds();
                LastStrike = $"muted at {where}: not in view, {stopped} sound(s) stopped";
            }
            catch (Exception e) { Fail("a lightning strike", e); }
        }

        private static int _viewMask = -1;

        /// <summary>Some point of the bolt (its ground point and the heights above it) in some local camera's view, within its
        /// far plane, with nothing of the world between.</summary>
        public bool Visible(Vector3 ground, out string who)
        {
            who = "";
            if (_viewMask == -1) _viewMask = LayerMask.GetMask("World", "WorldLarge", "Building", "Road", "Terrain");   // not the players' own layers
            foreach (var c in ModCameras.All)
            {
                var cam = c.Camera;
                if (!cam || !cam.isActiveAndEnabled) continue;
                var eye = cam.transform.position;
                foreach (float h in BoltHeights)
                {
                    var p = ground + Vector3.up * h;
                    var v = cam.WorldToViewportPoint(p);
                    if (v.z < cam.nearClipPlane || v.z > cam.farClipPlane || v.x < 0f || v.x > 1f || v.y < 0f || v.y > 1f) continue;
                    if (Physics.Linecast(eye, p, _viewMask, QueryTriggerInteraction.Ignore)) continue;
                    who = $"player {c.LocalPlayerId + 1}, {h:0} m up";
                    return true;
                }
            }
            return false;
        }

        /// <summary>Stops the strike sound's instances that started since the last frame (the one this strike just played).</summary>
        private int StopNewStrikeSounds()
        {
            if (!_strikeDesc.isValid()) return 0;
            _strikeDesc.getInstanceList(out var list);
            int n = 0;
            foreach (var i in list ?? Array.Empty<Studio.EventInstance>())
            {
                if (_strikeSeen.Contains(i.handle)) continue;
                i.stop(Studio.STOP_MODE.IMMEDIATE);
                _strikeSeen.Add(i.handle);
                n++;
            }
            return n;
        }

        private void TrackStrikeSounds()
        {
            if (!_strikeDesc.isValid()) return;
            _strikeDesc.getInstanceList(out var list);
            _strikeNow.Clear();
            foreach (var i in list ?? Array.Empty<Studio.EventInstance>()) _strikeNow.Add(i.handle);
            _strikeSeen.Clear();
            _strikeSeen.UnionWith(_strikeNow);
        }

        // ---- FMOD ----

        private bool _eventsFound;

        private void FindEvents()
        {
            if (_eventsFound) return;
            _eventsFound = true;
            var sys = FMODUnity.RuntimeManager.StudioSystem;
            for (int i = 0; i < Loops.Length; i++)
                if (sys.getEvent(Loops[i], out _loopDesc[i]) != FMOD.RESULT.OK) _log.LogWarning($"Weather: no FMOD event '{Loops[i]}'; that loop isn't held");
            if (sys.getEvent(StrikeSound, out _strikeDesc) != FMOD.RESULT.OK) _log.LogWarning($"Weather: no FMOD event '{StrikeSound}'; thunder isn't held");
            _discreteStorm = Discrete(sys, ParamStorm);
            _discreteIntensity = Discrete(sys, ParamIntensity);
            _log.LogInfo($"Weather: ready (loops {Loops.Length}, strike sound {_strikeDesc.isValid()}, discrete storm {_discreteStorm} intensity {_discreteIntensity})");
        }

        private static bool Discrete(Studio.System sys, string name) =>
            sys.getParameterDescriptionByName(name, out var d) == FMOD.RESULT.OK && (d.flags & Studio.PARAMETER_FLAGS.DISCRETE) != 0;

        // The game writes WeatherIntensity only on a change (when the change into rain completes, and at once out of it,
        // WeatherSystem.cs:264-268, 349-353) and then raises onRainingStateChanged: _gameRain follows that event. (Reading
        // FMOD's value back doesn't work: it lags the mod's own writes by a frame or more, run wx-sound-b-1.2.)
        private void ApplyParams()
        {
            float storm = _gameStorm ? 1f : 0f, intensity = _gameRain;
            if (Gating)
            {
                storm = _discreteStorm ? (StormGate >= 0.5f ? storm : 0f) : storm * StormGate;
                intensity = _discreteIntensity ? Mathf.Round(Intensity) : Intensity;
            }
            else if (!_paramsOwned) return;
            var sys = FMODUnity.RuntimeManager.StudioSystem;
            Set(sys, ParamStorm, storm);
            Set(sys, ParamIntensity, intensity);
            _paramsOwned = Gating;   // the game's values written back: let go until gating again
        }

        // Written every frame while holding: the game writes IsStorm in its Update with no event (WeatherSystem.cs:252-256),
        // and FMOD's read-back lags writes, so neither a cache nor a read can tell when it needs writing again. (IsStorm
        // has a seek speed, so the game's 1 for the frame before the mod's 0 barely moves it.)
        private static void Set(Studio.System sys, string name, float v) => sys.setParameterByName(name, v);

        private void ApplyLoops()
        {
            float vol = Gating ? Volume : 1f;
            foreach (var d in _loopDesc)
            {
                if (!d.isValid()) continue;
                d.getInstanceList(out var list);
                foreach (var i in list ?? Array.Empty<Studio.EventInstance>())
                {
                    if (vol >= 1f && !_loopTouched.Contains(i.handle)) continue;
                    i.setVolume(vol);
                    if (vol >= 1f) _loopTouched.Remove(i.handle); else _loopTouched.Add(i.handle);
                }
            }
        }

        // ---- thunder with no lightning ----

        // The game's rain loop plays thunder rumbles with no strike and no flash (runs wx-sound-a-1.1 and b-1.2:
        // WL_Amb_Thunder_* every 8 to 20 s in event:/Ambience/Amb_2D_Rain, none at a strike; the strike's own sound is
        // WL_Amb_LightningStrike_*). D69: lightning sounds only with lightning in view; so each channel in the loops playing
        // one is muted the frame it's first seen.
        internal static readonly string[] RumbleSamples = { "WL_Amb_Thunder", "WL_Amb_LightningSky" };
        // Per sound, with its length: streams make a new sound per play, and a freed sound's handle comes back as another one
        // (run merge1-wx-sound-1.1: a rumble right after the second player left reused a handle cached as not a rumble).
        private readonly Dictionary<IntPtr, (uint Len, bool R)> _isRumble = new Dictionary<IntPtr, (uint Len, bool R)>();
        private readonly Dictionary<IntPtr, FMOD.Channel> _rumbles = new Dictionary<IntPtr, FMOD.Channel>();
        private readonly HashSet<IntPtr> _rumblesNow = new HashSet<IntPtr>();
        private readonly List<IntPtr> _gone = new List<IntPtr>();

        private void MuteRumbleChannels()
        {
            if (!MuteRumbles) { UnmuteRumbles(); return; }
            _rumblesNow.Clear();
            foreach (var d in _loopDesc)
            {
                if (!d.isValid() || d.getInstanceList(out var list) != FMOD.RESULT.OK || list == null) continue;
                foreach (var i in list)
                    if (i.getChannelGroup(out var cg) == FMOD.RESULT.OK && cg.hasHandle()) WalkRumbles(cg, 0);
            }
            _gone.Clear();
            foreach (var h in _rumbles.Keys) if (!_rumblesNow.Contains(h)) _gone.Add(h);
            foreach (var h in _gone) _rumbles.Remove(h);
        }

        private void WalkRumbles(FMOD.ChannelGroup g, int depth)
        {
            if (depth > 16) return;
            if (g.getNumChannels(out int nc) == FMOD.RESULT.OK)
                for (int i = 0; i < nc; i++)
                {
                    if (g.getChannel(i, out var ch) != FMOD.RESULT.OK || ch.getCurrentSound(out var snd) != FMOD.RESULT.OK || !snd.hasHandle()) continue;
                    if (!IsRumble(snd)) continue;
                    _rumblesNow.Add(ch.handle);
                    ch.setMute(true);   // every frame, not only the first: nothing then can let one through for long
                    if (_rumbles.ContainsKey(ch.handle)) continue;
                    _rumbles[ch.handle] = ch;
                    RumblesMuted++;
                }
            if (g.getNumGroups(out int ng) == FMOD.RESULT.OK)
                for (int i = 0; i < ng; i++)
                    if (g.getGroup(i, out var sub) == FMOD.RESULT.OK) WalkRumbles(sub, depth + 1);
        }

        private bool IsRumble(FMOD.Sound snd)
        {
            if (snd.getLength(out uint len, FMOD.TIMEUNIT.PCM) != FMOD.RESULT.OK) len = 0;
            if (_isRumble.TryGetValue(snd.handle, out var c) && c.Len == len) return c.R;
            if (_isRumble.Count > 1024) _isRumble.Clear();   // streams make a sound per play
            bool r = false;
            if (snd.getName(out string n, 64) == FMOD.RESULT.OK && n != null)
                foreach (var pre in RumbleSamples) r |= n.StartsWith(pre, StringComparison.Ordinal);
            _isRumble[snd.handle] = (len, r);
            return r;
        }

        private void UnmuteRumbles()
        {
            foreach (var ch in _rumbles.Values) ch.setMute(false);   // an ended one just returns an invalid handle
            _rumbles.Clear();
        }

        // ---- the rain particles ----

        private void ApplyParticles()
        {
            float gate = (Gating ? Volume : 1f) * GameShare;
            if (Time.unscaledTime - _particlesAt > 1f) { _particlesAt = Time.unscaledTime; FindParticles(); _particlesGate = -1f; }
            if (Mathf.Abs(gate - _particlesGate) < 0.005f) return;
            _particlesGate = gate;
            foreach (var kv in _rates)
            {
                if (!kv.Key) continue;
                var e = kv.Key.emission;
                e.rateOverTimeMultiplier = kv.Value * gate;
            }
        }

        // TOOLKIT-GAP: the camera's rain effect is private (GameplayCameraFX.fxTransform); the game unparents it at Awake and
        // names it "<camera object>_<effect>" (GameplayCameraFX.cs:84-89); its children are the rain and snow systems.
        private void FindParticles()
        {
            foreach (var c in ModCameras.All)
            {
                var cam = c.Camera;
                if (!cam) continue;
                string fxName = cam.gameObject.name + "_FX";   // "GameplayCamera(Clone)_FX" (run wx-probe-a)
                foreach (var root in cam.gameObject.scene.GetRootGameObjects())
                {
                    if (root.name != fxName) continue;
                    foreach (var ps in root.GetComponentsInChildren<ParticleSystem>(true))
                        if (!_rates.ContainsKey(ps)) _rates[ps] = ps.emission.rateOverTimeMultiplier;
                }
            }
        }

        // ---- letting go ----

        /// <summary>The game's values back: its parameters, full loop volume, the particles' own rates.</summary>
        private void Release()
        {
            Gating = false;
            StormGate = PrecipGate = 1f;
            Volume = 1f;
            _hadWeather = _pending = false;
            _isRumble.Clear();   // sounds die with their banks; a handle can come back as another sound
            try
            {
                if (_paramsOwned && !_broken)
                {
                    var g = ReadGame();
                    if (g.Exists) { _gameStorm = g.Storm; ApplyParams(); }
                }
                _paramsOwned = false;
                foreach (var d in _loopDesc)
                {
                    if (!d.isValid()) continue;
                    d.getInstanceList(out var list);
                    foreach (var i in list ?? Array.Empty<Studio.EventInstance>()) if (_loopTouched.Contains(i.handle)) i.setVolume(1f);
                }
            }
            catch { }
            _loopTouched.Clear();
            try { UnmuteRumbles(); } catch { }
            foreach (var kv in _rates) if (kv.Key) { var e = kv.Key.emission; e.rateOverTimeMultiplier = kv.Value; }
            _rates.Clear();
            _particlesGate = -1f;
        }

        public void Dispose()
        {
            ModWorld.Unloading -= _onUnload;
            try { if (_ws) { Unhook(_ws, _onStrike); UnhookRain(_ws, _onRain); } } catch { }
            _ws = null;
            Release();
        }
    }
}
