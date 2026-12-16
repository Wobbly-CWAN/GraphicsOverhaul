// Lighting step 1f: the visual weather state and its sounds (scratch/graphics-overhaul/lighting/weather-1f.md).
//   wx-probe   facts 1f rests on: the FMOD weather parameters and who uses them, the strike's sound and particle, the camera's
//              rain and snow loop and particles, the raining type per place, and one change of weather logged second by second.
//   wx-sound   piece 1's checks: the rain, snow and storm sounds and the rain particles held to the weather state through a
//              change of weather (W2a: the mod's own rain and snow loops, the game's held at 0); thunder only for strikes in
//              view (ahead heard, behind and indoors muted, either view in split screen); the game's own timing with the
//              feature off; the samples playing, for thunder that comes without a strike.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Configuration;
using ModdingToolkit;
using UnityEngine;
using Studio = FMOD.Studio;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private static readonly string[] WxParams = { "IsStorm", "IsRaining", "WeatherIntensity" };

        private static GameplayCameraFX WxFx(int player = 0) =>
            UnityEngine.Object.FindObjectsOfType<GameplayCameraFX>().FirstOrDefault(f => f && f.gameplayCamera && ModCameras.All.Any(c => c.LocalPlayerId == player && c.Camera == f.gameplayCamera.GetCamera()));

        private static string WxParamText(WeatherSystem ws)
        {
            var sys = FMODUnity.RuntimeManager.StudioSystem;
            var names = new[] { ws.isStormParameter, ws.isRainingParameter, ws.weatherIntensityParameter };
            return string.Join(", ", names.Select(n => { sys.getParameterByName(n, out float v, out float f); return $"{n} {v:0.##}/{f:0.##}"; }));
        }

        private static string WxEventText(string path)
        {
            if (string.IsNullOrEmpty(path)) return "no path";
            var sys = FMODUnity.RuntimeManager.StudioSystem;
            var r = sys.getEvent(path, out var d);
            if (r != FMOD.RESULT.OK || !d.isValid()) return $"'{path}': {r}";
            d.is3D(out bool is3d); d.isOneshot(out bool one); d.getLength(out int len); d.getMinMaxDistance(out float mn, out float mx);
            d.getParameterDescriptionCount(out int n);
            var ps = new List<string>();
            for (int i = 0; i < n; i++)
            {
                d.getParameterDescriptionByIndex(i, out var p);
                ps.Add($"{(string)p.name} [{p.minimum:0.##}..{p.maximum:0.##}, default {p.defaultvalue:0.##}, {p.type}, {p.flags}]");
            }
            d.getInstanceCount(out int count);
            return $"'{path}': 3D {is3d}, oneshot {one}, length {len} ms, distance {mn:0.#}..{mx:0.#}, instances {count}, parameters: {string.Join("; ", ps)}";
        }

        private static string WxInstances(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            var sys = FMODUnity.RuntimeManager.StudioSystem;
            if (sys.getEvent(path, out var d) != FMOD.RESULT.OK) return "none";
            d.getInstanceList(out var list);
            if (list == null || list.Length == 0) return "none";
            return string.Join("; ", list.Select(i =>
            {
                i.getPlaybackState(out var st); i.getVolume(out float v, out float fv); i.get3DAttributes(out var a); i.getTimelinePosition(out int tl);
                return $"{st} vol {v:0.##}/{fv:0.##} at ({a.position.x:0},{a.position.y:0},{a.position.z:0}) t {tl} ms";
            }));
        }

        /// <summary>Every loaded event's path that has at least one instance, with the count (what's playing now).</summary>
        private static string WxPlaying()
        {
            var sys = FMODUnity.RuntimeManager.StudioSystem;
            sys.getBankList(out var banks);
            var on = new List<string>();
            foreach (var b in banks ?? new Studio.Bank[0])
            {
                b.getEventList(out var evs);
                foreach (var e in evs ?? new Studio.EventDescription[0])
                {
                    e.getInstanceCount(out int n);
                    if (n <= 0) continue;
                    e.getPath(out string p);
                    on.Add($"{p} x{n}");
                }
            }
            return string.Join(", ", on);
        }

        // Master bus output level, metered (peak and RMS over the last mix block, the loudest channel).
        private FMOD.DSP _wxMeter;
        private bool _wxMeterOn;
        private bool WxMeterInit()
        {
            if (_wxMeterOn) return true;
            var sys = FMODUnity.RuntimeManager.StudioSystem;
            if (sys.getBus("bus:/", out var bus) != FMOD.RESULT.OK) return false;
            bus.lockChannelGroup();
            sys.flushCommands();
            if (bus.getChannelGroup(out var cg) != FMOD.RESULT.OK) return false;
            if (cg.getDSP(-1, out _wxMeter) != FMOD.RESULT.OK) return false;
            _wxMeter.setMeteringEnabled(false, true);
            _wxMeterOn = true;
            return true;
        }

        private void WxMeter(out float peak, out float rms)
        {
            peak = rms = -1f;
            if (!_wxMeterOn || _wxMeter.getMeteringInfo(IntPtr.Zero, out var m) != FMOD.RESULT.OK || m.peaklevel == null) return;
            for (int c = 0; c < Mathf.Min(m.numchannels, m.peaklevel.Length); c++) { peak = Mathf.Max(peak, m.peaklevel[c]); rms = Mathf.Max(rms, m.rmslevel[c]); }
        }

        /// <summary>The loudest master peak and RMS over the next seconds.</summary>
        private IEnumerator WxListen(float seconds, Action<float, float> got)
        {
            float pk = 0f, rm = 0f, t0 = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - t0 < seconds)
            {
                WxMeter(out float p, out float r);
                pk = Mathf.Max(pk, p); rm = Mathf.Max(rm, r);
                yield return null;
            }
            got(pk, rm);
        }

        private IEnumerator WxProbe()
        {
            if (!UnitySingleton<WeatherSystem>.InstanceExists) { Info("wx: no weather system"); yield break; }
            var ws = UnitySingleton<WeatherSystem>.Instance;
            var sys = FMODUnity.RuntimeManager.StudioSystem;
            sys.getCoreSystem(out var core);
            core.getVersion(out uint ver);
            core.getOutput(out var outType);
            Info($"wx: FMOD {ver:x}, output {outType}; weather system '{ws.name}' default raining type {ws.GetDefaultRainingType()}, auto {ws.bAuto}; params '{ws.isStormParameter}', '{ws.isRainingParameter}', '{ws.weatherIntensityParameter}'");
            foreach (var w in UnityEngine.Object.FindObjectsOfType<WeatherSystem>(true))
                Info($"wx: WeatherSystem '{w.transform.root.name}/{w.name}' scene '{w.gameObject.scene.name}' active {w.isActiveAndEnabled}, default {w.GetDefaultRainingType()}");
            var all = ws.GetAllWeatherData() ?? new WeatherData[0];
            for (int i = 0; i < all.Length; i++)
            {
                var d = all[i]?.data;
                if (d == null) continue;
                Info($"wx: weather {i} '{WeatherName(all[i])}' rain {d.rainState} storm {d.bIsStorm} fog {d.fogEndDistance} transition {d.transitionTime} weight {all[i].pickWeight} strikes {d.thunderData?.minLightingStrikeFrequency}..{d.thunderData?.maxLightingStrikeFrequency} s, particles {d.thunderData?.groundLightingParticles?.Length ?? 0}");
            }
            sys.getParameterDescriptionList(out var globals);
            Info("wx: FMOD globals: " + string.Join("; ", (globals ?? new Studio.PARAMETER_DESCRIPTION[0]).Select(p => $"{(string)p.name} [{p.minimum:0.##}..{p.maximum:0.##}, default {p.defaultvalue:0.##}, {p.flags}]")));
            // Who uses the weather's parameters.
            sys.getBankList(out var banks);
            int events = 0;
            foreach (var b in banks ?? new Studio.Bank[0])
            {
                b.getPath(out string bp);
                b.getEventList(out var evs);
                foreach (var e in evs ?? new Studio.EventDescription[0])
                {
                    events++;
                    e.getParameterDescriptionCount(out int n);
                    var hit = new List<string>();
                    for (int i = 0; i < n; i++) { e.getParameterDescriptionByIndex(i, out var p); string pn = p.name; if (WxParams.Contains(pn)) hit.Add(pn); }
                    if (hit.Count == 0) continue;
                    e.getPath(out string path);
                    e.is3D(out bool is3d); e.isOneshot(out bool one);
                    Info($"wx: uses {string.Join("+", hit)}: {path} ({bp}, 3D {is3d}, oneshot {one})");
                }
            }
            Info($"wx: {banks?.Length ?? 0} banks, {events} events");
            var stormIdx = Array.FindIndex(all, w => w?.data != null && w.data.bIsStorm);
            var storm = stormIdx >= 0 ? all[stormIdx].data : null;
            string strikePath = null;
            foreach (var bp in storm?.thunderData?.groundLightingParticles ?? new BaseParticle[0])
            {
                if (!bp) continue;
                strikePath = bp.playEvent;
                Info($"wx: strike particle '{bp.name}' event '{bp.playEvent}' oneshot {bp.bOneshot} room {bp.soundRoom} occlusion {bp.bSoundOcclusion}; components {string.Join(", ", bp.GetComponentsInChildren<Component>(true).Select(c => c.GetType().Name).Distinct())}");
                foreach (var ps in bp.GetComponentsInChildren<ParticleSystem>(true))
                {
                    var m = ps.main; var r = ps.GetComponent<ParticleSystemRenderer>();
                    Info($"wx:   system '{ps.name}' duration {m.duration} lifetime {m.startLifetime.constantMax} size {m.startSize.constantMax} 3D size {m.startSize3D} speed {m.startSpeed.constantMax} sim {m.simulationSpace} render {(r ? r.renderMode.ToString() : "-")} {(r && r.sharedMaterial ? r.sharedMaterial.name + "/" + r.sharedMaterial.shader.name : "")} mesh {(r && r.mesh ? r.mesh.name + " " + r.mesh.bounds.size : "-")} local pos {ps.transform.localPosition} scale {ps.transform.lossyScale}");
                }
                foreach (var l in bp.GetComponentsInChildren<Light>(true)) Info($"wx:   light '{l.name}' {l.type} x{l.intensity} range {l.range}");
                Info("wx:   sound " + WxEventText(bp.playEvent));
            }
            var fx = WxFx();
            if (fx)
            {
                Info($"wx: camera FX on '{fx.name}' (ModCamera object '{ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera.gameObject.name}'), fx root '{(fx.fxTransform ? fx.fxTransform.name : "-")}' parent {(fx.fxTransform && fx.fxTransform.parent ? fx.fxTransform.parent.name : "none")}");
                foreach (var (n, rd) in new[] { ("rain", fx.rainData), ("snow", fx.snowData) })
                {
                    if (rd == null) continue;
                    Info($"wx: {n} sound '{rd.sound}', light '{(rd.lightParticle ? rd.lightParticle.name : "-")}' heavy '{(rd.heavyParticle ? rd.heavyParticle.name : "-")}'");
                    foreach (var ps in new[] { rd.lightParticle, rd.heavyParticle })
                        if (ps) Info($"wx:   '{ps.name}' path '{WxPath(ps.transform)}' systems {string.Join(", ", ps.GetComponentsInChildren<ParticleSystem>(true).Select(x => $"{x.name} rate {x.emission.rateOverTimeMultiplier:0.#} life {x.main.startLifetime.constantMax:0.#} size {x.main.startSize.constantMax:0.##} max {x.main.maxParticles}"))}");
                    Info("wx:   sound " + WxEventText(rd.sound));
                }
            }
            else Info("wx: no camera FX for player 1");
            foreach (var t in UnityEngine.Object.FindObjectsOfType<WeatherTrigger>(true))
            {
                var cols = t.GetComponentsInChildren<Collider>(true);
                var bb = cols.Length > 0 ? cols.Select(c => c.bounds).Aggregate((a, b) => { a.Encapsulate(b); return a; }) : new Bounds(t.transform.position, Vector3.zero);
                Info($"wx: trigger '{WxPath(t.transform)}' scene '{t.gameObject.scene.name}' type {t.GetWeatherRainingType()} layer {LayerMask.LayerToName(t.gameObject.layer)} colliders {cols.Length} bounds min {bb.min} max {bb.max}");
            }
            Info("wx: meter " + (WxMeterInit() ? "on" : "unavailable"));

            // A change of weather, clear to the storm, from the village: the game's sound switches against the drawn sky.
            var spot = IslandSpots.First(s => s.Name == "village");
            yield return MoveTo(spot.Stand);
            yield return Pin(spot.Eye, spot.Look);
            int was = Array.IndexOf(all, ws.GetCurrentWeatherData());
            if (was >= 0) _restore.Add(() => { if (UnitySingleton<WeatherSystem>.InstanceExists) UnitySingleton<WeatherSystem>.Instance.ServerSetWeatherByIndex(was, true); });
            int clear = Array.FindIndex(all, w => w?.data != null && w.data.fogEndDistance > 1000f && w.data.rainState == WeatherIntensity.None);
            if (clear < 0 || stormIdx < 0) { Info("wx: no clear or no storm weather"); yield break; }
            ws.ServerSetWeatherByIndex(clear, true);
            var clouds = ModField("_clouds");
            clouds?.GetType().GetMethod("Snap")?.Invoke(clouds, null);
            yield return Wait(6f);
            Info($"wx: clear: params {WxParamText(ws)}; playing: {WxPlaying()}");
            yield return WxListen(2f, (p, r) => Info($"wx: clear, master peak {p:0.000} rms {r:0.000}"));
            var strikes = new List<string>();
            WeatherSystem.ThunderLighting onStrike = (type, pos) =>
            {
                var cam = ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
                string n = "?";
                if (!string.IsNullOrEmpty(strikePath) && sys.getEvent(strikePath, out var d) == FMOD.RESULT.OK) { d.getInstanceCount(out int c); n = c.ToString(); }
                strikes.Add($"{type} at ({pos.x:0},{pos.y:0},{pos.z:0}) {(cam ? (pos - cam.transform.position).magnitude : -1):0} m, strike sound instances in the callback {n}");
            };
            ws.onLightingStrike += onStrike;
            _restore.Add(() => { if (UnitySingleton<WeatherSystem>.InstanceExists) UnitySingleton<WeatherSystem>.Instance.onLightingStrike -= onStrike; });
            float t0 = Time.time;
            ws.ServerSetWeatherByIndex(stormIdx);
            var fxNow = WxFx();
            for (int s = 0; s <= 90; s += 3)
            {
                while (Time.time - t0 < s) yield return null;
                int parts = fxNow && fxNow.currentFX ? fxNow.currentFX.GetComponentsInChildren<ParticleSystem>().Sum(x => x.particleCount) : -1;
                string rain = fxNow && fxNow.rainEventInstance.isValid() ? (fxNow.rainEventInstance.getPlaybackState(out var st) == FMOD.RESULT.OK ? st.ToString() : "?") : "none";
                WxMeter(out float pk, out float rm);
                Info($"wx: t {s} s: moved {ws.HasMovedToWeather()}, fog {RenderSettings.fogEndDistance:0}, params {WxParamText(ws)}, rain loop {rain}, type {(fxNow ? fxNow.GetWeatherRainingType().ToString() : "-")}, fx '{(fxNow && fxNow.currentFX ? fxNow.currentFX.name : "-")}' {parts} particles, peak {pk:0.000} rms {rm:0.000}, mood {clouds?.GetType().GetProperty("Mood")?.GetValue(clouds)}, strikes {strikes.Count}");
                if (s == 12 || s == 60) yield return Shot($"wx-probe-t{s}");
            }
            foreach (var s in strikes) Info("wx: natural strike: " + s);
            Info($"wx: storm: playing: {WxPlaying()}");
            if (fxNow && fxNow.rainEventInstance.isValid()) { fxNow.rainEventInstance.getDescription(out var rd); rd.getPath(out string rp); Info($"wx: the camera's loop is '{rp}': " + WxEventText(rp) + "; " + WxInstances(rp)); }
            yield return WxListen(2f, (p, r) => Info($"wx: storm, no strike, master peak {p:0.000} rms {r:0.000}"));

            // Strikes made by the test: ahead in view, behind, and ahead with the sound stopped in the same frame.
            var camT = ModCameras.All.First(c => c.LocalPlayerId == 0).Camera.transform;
            Vector3 Ground(Vector3 p) => Physics.Raycast(p + Vector3.up * 300f, Vector3.down, out var h, 600f, ~0, QueryTriggerInteraction.Ignore) ? h.point : p;
            Vector3 fwd = Vector3.ProjectOnPlane(camT.forward, Vector3.up).normalized;
            var cases = new[] { ("ahead", Ground(camT.position + fwd * 40f), false), ("behind", Ground(camT.position - fwd * 40f), false), ("ahead, stopped at once", Ground(camT.position + fwd * 40f + camT.right * 15f), true) };
            foreach (var (name, pos, stop) in cases)
            {
                strikes.Clear();
                bool stopNow = stop;
                WeatherSystem.ThunderLighting stopper = (type, p) =>
                {
                    if (!stopNow || string.IsNullOrEmpty(strikePath) || sys.getEvent(strikePath, out var d) != FMOD.RESULT.OK) return;
                    d.getInstanceList(out var list);
                    foreach (var i in list ?? new Studio.EventInstance[0]) i.stop(Studio.STOP_MODE.IMMEDIATE);
                    strikes.Add($"stopped {list?.Length ?? 0} in the callback");
                };
                ws.onLightingStrike += stopper;
                yield return Wait(1.5f);
                ws.ServerLightingStrike(pos);
                ws.onLightingStrike -= stopper;
                string inst = "";
                float pk = 0f, rm = 0f, ts = Time.realtimeSinceStartup;
                for (int f = 0; Time.realtimeSinceStartup - ts < 2.5f; f++)
                {
                    WxMeter(out float p1, out float r1);
                    pk = Mathf.Max(pk, p1); rm = Mathf.Max(rm, r1);
                    if (f == 2) inst = WxInstances(strikePath);
                    yield return null;
                }
                Info($"wx: test strike {name} at ({pos.x:0},{pos.y:0},{pos.z:0}): {string.Join("; ", strikes)}; 2 frames on: {inst}; master peak {pk:0.000} rms {rm:0.000}");
                if (name == "ahead") yield return Shot("wx-probe-strike-ahead");
            }
            ws.ServerSetWeatherByIndex(clear, true);
            yield return Wait(4f);
            Info($"wx: back to clear: params {WxParamText(ws)}");
        }

        // ---- the mod's weather feature, through reflection (the self-test doesn't reference the mod) ----

        private static object WxFeature() => ModField("_weather");
        private static T WxGet<T>(string name) { var w = WxFeature(); return w == null ? default : (T)w.GetType().GetProperty(name).GetValue(w); }
        private static object WxStatic(string name) => WxFeature()?.GetType().GetField(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null);
        private static bool WxVisible(Vector3 p, out string who)
        {
            who = "";
            var w = WxFeature();
            var args = new object[] { p, null };
            bool r = (bool)w.GetType().GetMethod("Visible").Invoke(w, args);
            who = (string)args[1];
            return r;
        }
        private static string WxState() =>
            $"gating {WxGet<bool>("Gating")}, storm gate {WxGet<float>("StormGate"):0.00}, precipitation gate {WxGet<float>("PrecipGate"):0.00}, out: intensity {WxGet<float>("Intensity"):0.00} share {WxGet<float>("Volume"):0.00}, strikes {WxGet<int>("Strikes")} (muted {WxGet<int>("MutedHidden")}), rumbles muted {WxGet<int>("RumblesMuted")}, last: {WxGet<string>("LastStrike")}";

        private static float WxParam(string n) { FMODUnity.RuntimeManager.StudioSystem.getParameterByName(n, out float v); return v; }

        /// <summary>The sample names playing under the master channel group (FMOD core), into names.</summary>
        private static void WxSamples(FMOD.ChannelGroup g, HashSet<string> names, int depth = 0)
        {
            if (depth > 16) return;
            if (g.getNumChannels(out int nc) == FMOD.RESULT.OK)
                for (int i = 0; i < nc; i++)
                    if (g.getChannel(i, out var ch) == FMOD.RESULT.OK && ch.getCurrentSound(out var snd) == FMOD.RESULT.OK && snd.hasHandle() && snd.getName(out string n, 96) == FMOD.RESULT.OK)
                        names.Add(n);
            if (g.getNumGroups(out int ng) == FMOD.RESULT.OK)
                for (int i = 0; i < ng; i++)
                    if (g.getGroup(i, out var sub) == FMOD.RESULT.OK) WxSamples(sub, names, depth + 1);
        }

        // Sample starts seen this mode (time, name), for the weather's samples only.
        private readonly List<(float T, string Name)> _wxStarts = new List<(float, string)>();
        private HashSet<string> _wxLast = new HashSet<string>();
        private float _wxT0;
        private bool _wxWatching;

        private IEnumerator WxWatchSamples()
        {
            FMODUnity.RuntimeManager.StudioSystem.getCoreSystem(out var core);
            core.getMasterChannelGroup(out var master);
            while (_wxWatching)
            {
                var now = new HashSet<string>();
                WxSamples(master, now);
                foreach (var n in now)
                    if (!_wxLast.Contains(n) && (n.Contains("Thunder") || n.Contains("Lightning") || n.Contains("Rain") || n.Contains("Snow") || n.Contains("Wind") || n.Contains("Storm")))
                        _wxStarts.Add((Time.time - _wxT0, n));
                _wxLast = now;
                yield return null;
            }
        }

        // The storm's thunder rumbles seen this mode: which event plays them, and whether the mod muted them.
        private sealed class WxRumble
        {
            public float T; public string Name, Owner, Groups, State; public bool On, Muted, Done, Muted30; public int Frames;
            public float Aud = -1f, Aud30 = -1f; public FMOD.Channel Ch; public bool Seen30;
        }
        private readonly List<WxRumble> _wxRumbles = new List<WxRumble>();
        private bool _wxTestStrike;   // inside the test's own ServerLightingStrike (its callback is synchronous)

        private IEnumerator WxWatchRumbles()
        {
            FMODUnity.RuntimeManager.StudioSystem.getCoreSystem(out var core);
            core.getMasterChannelGroup(out var master);
            var live = new Dictionary<IntPtr, WxRumble>();
            var found = new List<(FMOD.Channel ch, FMOD.ChannelGroup g, string name)>();
            while (_wxWatching)
            {
                found.Clear();
                WxRumbleChannels(master, found, 0);
                foreach (var (ch, g, name) in found)
                {
                    if (live.ContainsKey(ch.handle)) continue;
                    var cfg = ModConfig("Weather", "SoundsFollowSky");
                    var r = new WxRumble { T = Time.time - _wxT0, Name = name, Ch = ch, On = cfg != null && (bool)cfg.BoxedValue, Owner = WxOwner(g), Groups = WxGroups(g),
                                           State = $"gating {WxGet<bool>("Gating")}, cameras {ModCameras.All.Count}, mod's count {WxGet<int>("RumblesMuted")}" };
                    live[ch.handle] = r;
                    _wxRumbles.Add(r);
                }
                foreach (var r in live.Values)
                {
                    if (r.Seen30) continue;
                    ++r.Frames;
                    if (r.Frames == 3) { r.Ch.getMute(out r.Muted); r.Ch.getAudibility(out r.Aud); r.Done = true; }
                    if (r.Frames == 30)
                    {
                        r.Seen30 = true;
                        if (r.Ch.isPlaying(out bool pl) == FMOD.RESULT.OK && pl) { r.Ch.getMute(out r.Muted30); r.Ch.getAudibility(out r.Aud30); }
                        else r.Aud30 = -2f;   // over
                    }
                }
                yield return null;
            }
        }

        private static void WxRumbleChannels(FMOD.ChannelGroup g, List<(FMOD.Channel, FMOD.ChannelGroup, string)> found, int depth)
        {
            if (depth > 16) return;
            if (g.getNumChannels(out int nc) == FMOD.RESULT.OK)
                for (int i = 0; i < nc; i++)
                    if (g.getChannel(i, out var ch) == FMOD.RESULT.OK && ch.getCurrentSound(out var snd) == FMOD.RESULT.OK && snd.hasHandle() && snd.getName(out string n, 96) == FMOD.RESULT.OK
                        && n != null && (n.StartsWith("WL_Amb_Thunder") || n.StartsWith("WL_Amb_LightningSky")))
                        found.Add((ch, g, n));
            if (g.getNumGroups(out int ng) == FMOD.RESULT.OK)
                for (int i = 0; i < ng; i++)
                    if (g.getGroup(i, out var sub) == FMOD.RESULT.OK) WxRumbleChannels(sub, found, depth + 1);
        }

        /// <summary>The event whose instance's channel group holds g (the path), by every loaded event's instances.</summary>
        private static string WxOwner(FMOD.ChannelGroup g)
        {
            var up = new HashSet<IntPtr>();
            for (int i = 0; i < 20 && g.hasHandle(); i++) { up.Add(g.handle); if (g.getParentGroup(out g) != FMOD.RESULT.OK) break; }
            FMODUnity.RuntimeManager.StudioSystem.getBankList(out var banks);
            foreach (var b in banks ?? new Studio.Bank[0])
            {
                if (b.getEventList(out var evs) != FMOD.RESULT.OK || evs == null) continue;
                foreach (var e in evs)
                {
                    if (e.getInstanceList(out var insts) != FMOD.RESULT.OK || insts == null) continue;
                    foreach (var i in insts)
                        if (i.getChannelGroup(out var cg) == FMOD.RESULT.OK && up.Contains(cg.handle)) { e.getPath(out string path); return path; }
                }
            }
            return "no event";
        }

        private static string WxGroups(FMOD.ChannelGroup g)
        {
            var names = new List<string>();
            for (int i = 0; i < 5 && g.hasHandle(); i++)
            {
                names.Add(g.getName(out string n, 64) == FMOD.RESULT.OK ? $"'{n}'" : "?");
                if (g.getParentGroup(out g) != FMOD.RESULT.OK) break;
            }
            return string.Join(" < ", names);
        }

        private void WxConfig(string section, string key, bool value)
        {
            var e = ModConfig(section, key);
            if (e == null) { Info($"wx: no setting [{section}] {key}"); return; }
            var was = e.BoxedValue;
            e.BoxedValue = value;
            _restore.Add(() => e.BoxedValue = was);
        }

        /// <summary>A strike by the test at pos; heard means a new instance of the strike's sound is alive 3 frames on.</summary>
        private IEnumerator WxStrike(WeatherSystem ws, string strikePath, Vector3 pos, Action<bool, float, string> got)
        {
            var sys = FMODUnity.RuntimeManager.StudioSystem;
            sys.getEvent(strikePath, out var d);
            // No natural strike while this one is measured: the game's timer pushed out, then put back (WeatherSystem.cs:290).
            float next0 = ws.timeTillNextStrikeLighting;
            ws.timeTillNextStrikeLighting = 1e6f;
            yield return Wait(6f);   // the last strike's thunder (5.7 s) is over
            float basePk = 0f;
            yield return WxListen(1f, (p, r) => basePk = p);
            d.getInstanceList(out var before);
            var old = new HashSet<IntPtr>((before ?? new Studio.EventInstance[0]).Select(i => i.handle));
            int muted0 = WxGet<int>("MutedHidden");
            _wxTestStrike = true;
            try { ws.ServerLightingStrike(pos); } finally { _wxTestStrike = false; }
            float pk = 0f, ts = Time.realtimeSinceStartup;
            bool alive = false;
            string inst = "";
            for (int f = 0; Time.realtimeSinceStartup - ts < 2.5f; f++)
            {
                WxMeter(out float p1, out float r1);
                pk = Mathf.Max(pk, p1);
                if (f == 3)
                {
                    d.getInstanceList(out var list);
                    var fresh = (list ?? new Studio.EventInstance[0]).Where(i => !old.Contains(i.handle)).ToList();
                    // STOPPING is a stop being applied (FMOD applies an IMMEDIATE stop on its next update; run merge2-wx-sound-1.2
                    // caught one there, its peak 0.063 against heard strikes' 0.55 to 0.62), so it counts as muted.
                    alive = fresh.Any(i => i.getPlaybackState(out var st) == FMOD.RESULT.OK && st != Studio.PLAYBACK_STATE.STOPPED && st != Studio.PLAYBACK_STATE.STOPPING);
                    inst = string.Join("; ", fresh.Select(i => { i.getPlaybackState(out var st); return st.ToString(); }));
                }
                yield return null;
            }
            ws.timeTillNextStrikeLighting = next0;
            got(alive, pk, $"new instances [{inst}], master peak {pk:0.000} against {basePk:0.000} before, muted +{WxGet<int>("MutedHidden") - muted0}; {WxGet<string>("LastStrike")}");
        }

        private static Vector3 WxGround(Vector3 p) => Physics.Raycast(p + Vector3.up * 300f, Vector3.down, out var h, 600f, ~0, QueryTriggerInteraction.Ignore) ? h.point : p;

        private IEnumerator WxSound()
        {
            if (!UnitySingleton<WeatherSystem>.InstanceExists) { Info("wx: no weather system"); yield break; }
            var ws = UnitySingleton<WeatherSystem>.Instance;
            var w = WxFeature();
            if (w == null) { Check("wx: the mod has its weather feature", false); yield break; }
            var all = ws.GetAllWeatherData() ?? new WeatherData[0];
            int stormIdx = Array.FindIndex(all, x => x?.data != null && x.data.bIsStorm);
            int clearIdx = Array.FindIndex(all, x => x?.data != null && x.data.fogEndDistance > 1000f && x.data.rainState == WeatherIntensity.None);
            if (stormIdx < 0 || clearIdx < 0) { Info("wx: no clear or no storm weather"); yield break; }
            int was = Array.IndexOf(all, ws.GetCurrentWeatherData());
            if (was >= 0) _restore.Add(() => { if (UnitySingleton<WeatherSystem>.InstanceExists) UnitySingleton<WeatherSystem>.Instance.ServerSetWeatherByIndex(was, true); });

            // The mod's copies of the game's private names.
            var fx = WxFx();
            var loops = (string[])WxStatic("Loops");
            string strikePath = (string)WxStatic("StrikeSound");
            var bp = all[stormIdx].data.thunderData?.groundLightingParticles?.FirstOrDefault(x => x);
            Check("wx: the mod's copies of the game's sound names match the game's", fx && loops != null && bp && fx.rainData.sound == loops[0] && fx.snowData.sound == loops[1] && bp.playEvent == strikePath
                  && ws.isStormParameter == (string)WxStatic("ParamStorm") && ws.weatherIntensityParameter == (string)WxStatic("ParamIntensity"),
                  $"rain '{fx?.rainData?.sound}' snow '{fx?.snowData?.sound}' strike '{(bp ? bp.playEvent : "-")}' params '{ws.isStormParameter}' '{ws.weatherIntensityParameter}'; the mod's: {string.Join(", ", loops ?? new string[0])}, '{strikePath}'");
            Check("wx: the weather feature is running", !(bool)w.GetType().GetField("_broken", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(w), (string)w.GetType().GetField("_brokenWhy", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(w));
            WxMeterInit();

            // A change of weather, clear to the storm, at the village, with the weather state's clock 1.5 times faster than in play.
            var spot = IslandSpots.First(s => s.Name == "village");
            yield return MoveTo(spot.Stand);
            yield return Pin(spot.Eye, spot.Look);
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            ws.ServerSetWeatherByIndex(clearIdx, true);
            yield return Wait(6f);
            var clouds = ModField("_clouds");
            var state = ModField("_state");
            var testClock = state?.GetType().GetMethod("TestClock");
            if (testClock != null) { testClock.Invoke(state, new object[] { 1.5 }); _restore.Add(() => testClock.Invoke(state, new object[] { null })); }
            state?.GetType().GetMethod("Snap")?.Invoke(state, null);
            bool discreteStorm = (bool)w.GetType().GetField("_discreteStorm", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(w);
            yield return Wait(2f);
            Info($"wx: clear at the village: {WxState()}; mood {Prop(clouds, "Mood")}; IsStorm {WxParam("IsStorm"):0.##}, WeatherIntensity {WxParam("WeatherIntensity"):0.##}");
            var rates = (System.Collections.IDictionary)w.GetType().GetField("_rates", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(w);
            var baseRates = new Dictionary<ParticleSystem, float>();   // the mod's record clears when it lets go
            float RateShare()
            {
                var ps = fx && fx.currentFX ? fx.currentFX : null;
                if (!ps) return -1f;
                if (rates.Contains(ps) && !baseRates.ContainsKey(ps)) baseRates[ps] = (float)rates[ps];
                if (!baseRates.TryGetValue(ps, out float b)) return -1f;
                return b > 0f ? ps.emission.rateOverTimeMultiplier / b : -1f;
            }
            float LoopVolume() { if (!fx || !fx.rainEventInstance.isValid()) return -1f; fx.rainEventInstance.getVolume(out float v); return v; }   // the game's
            float OwnLoop() => Mathf.Max(WxGet<float>("RainLoop"), WxGet<float>("SnowLoop"));   // the mod's

            _wxStarts.Clear(); _wxT0 = Time.time; _wxWatching = true;
            StartCoroutine(WxWatchSamples());
            _wxRumbles.Clear();
            StartCoroutine(WxWatchRumbles());
            _restore.Add(() => _wxWatching = false);
            var natural = new List<float>();
            WeatherSystem.ThunderLighting onStrike = (type, pos) => { if (!_wxTestStrike) natural.Add(Time.time - _wxT0); };
            ws.onLightingStrike += onStrike;
            _restore.Add(() => { if (UnitySingleton<WeatherSystem>.InstanceExists) UnitySingleton<WeatherSystem>.Instance.onLightingStrike -= onStrike; });
            float tc = Time.time;
            _wxT0 = tc;
            ws.ServerSetWeatherByIndex(stormIdx);
            var rows = new List<(float t, float sg, float pg, float st, float wi, float vol, float rate, bool moved, float own)>();
            for (int s = 2; s <= 56; s += 2)
            {
                while (Time.time - tc < s) yield return null;
                var row = (t: (float)s, sg: WxGet<float>("StormGate"), pg: WxGet<float>("PrecipGate"), st: WxParam("IsStorm"), wi: WxParam("WeatherIntensity"), vol: LoopVolume(), rate: RateShare(), moved: ws.HasMovedToWeather(), own: OwnLoop());
                rows.Add(row);
                Info($"wx: t {s} s: game moved {row.moved}, gates storm {row.sg:0.00} precipitation {row.pg:0.00}; IsStorm {row.st:0.00}, WeatherIntensity {row.wi:0.00}, the game's loop {row.vol:0.00}, the mod's {row.own:0.00}, particles' rate {row.rate:0.00}, mood {Prop(clouds, "Mood")}, R {(state == null ? -1f : (float)Prop(state, "Rate")):0.0} mm/h");
                if (s == 12 || s == 30 || s == 56) yield return Shot($"wx-sound-t{s}");
            }
            var r12 = rows.First(r => r.t >= 12f);
            // Held: below the game's own jump (it goes straight to 1, 2, 1), at whatever the state's settle time has reached
            // (wx-sound at 0d575ed: 1.22 at 12 s, rising).
            Check("wx: 12 s into the storm (the game's rain and storm sounds full) the mod holds them to the weather state, under the game's jump, the game's loop at 0", r12.moved && r12.st <= 0.5f && r12.wi < 1.9f && r12.vol >= 0f && r12.vol <= 0.01f,
                  $"IsStorm {r12.st:0.00}, WeatherIntensity {r12.wi:0.00}, the game's loop {r12.vol:0.00} (the game: 1, 2, 1); the mod's loop {r12.own:0.00}, particles' rate {r12.rate:0.00}");
            var rEnd = rows.Last();
            // The game's own rain and snow particles stay off: the mod draws the drops (wx-precip checks them at rate 0).
            Check("wx: once the storm has built the sounds are full (the mod's loop playing) and the game's particles stay off", rEnd.st >= 0.95f && rEnd.wi >= 1.9f && rEnd.own >= 0.4f && rEnd.rate <= 0.01f,
                  $"at {rEnd.t:0} s: gates {rEnd.sg:0.00}/{rEnd.pg:0.00}, IsStorm {rEnd.st:0.00}, WeatherIntensity {rEnd.wi:0.00}, the mod's loop {rEnd.own:0.00} (the game's {rEnd.vol:0.00}), particles' rate {rEnd.rate:0.00}");
            // What's put out only rises (the loops' volume swings with the gusts, so it isn't in this).
            bool rising = rows.Zip(rows.Skip(1), (a, b) => b.sg >= a.sg - 0.02f && b.wi >= a.wi - 0.02f && b.st >= a.st - 0.02f && (a.rate < 0f || b.rate >= a.rate - 0.02f)).All(x => x);
            Check("wx: the held sounds only rise through the change", rising,
                  string.Join("; ", rows.Select(r => $"{r.t:0} s: {r.st:0.00}/{r.wi:0.00}/{r.rate:0.00}")));
            var firstOpen = rows.FirstOrDefault(r => r.st >= 0.5f);
            Info($"wx: the storm sound half open at {(firstOpen.t > 0 ? firstOpen.t.ToString("0") : "-")} s, the rain at {rows.FirstOrDefault(r => r.wi >= 1f).t:0} s (the state's clock at 1.5 times)");

            // Thunder: a test strike ahead in view is heard, one behind is muted.
            var camT = ModCameras.All.First(c => c.LocalPlayerId == 0).Camera.transform;
            Vector3 fwd = Vector3.ProjectOnPlane(camT.forward, Vector3.up).normalized;
            var ahead = WxGround(camT.position + fwd * 45f);
            var behind = WxGround(camT.position - fwd * 45f);
            bool vAhead = WxVisible(ahead, out string whoA), vBehind = WxVisible(behind, out _);
            Info($"wx: test strikes: ahead {ahead} visible {vAhead} ({whoA}), behind {behind} visible {vBehind}");
            bool heard = false; float peak = 0f; string detail = "";
            yield return WxStrike(ws, strikePath, ahead, (a, p, d) => { heard = a; peak = p; detail = d; });
            Check("wx: a strike in view is heard", vAhead && heard && peak > 0.2f, detail);
            yield return WxStrike(ws, strikePath, behind, (a, p, d) => { heard = a; peak = p; detail = d; });
            Check("wx: a strike out of view is muted (nothing reaches the mix)", !vBehind && !heard && peak < 0.15f, detail);

            // The game's own timing with the feature off, and with the clouds off.
            WxConfig("Weather", "SoundsFollowSky", false);
            ws.ServerSetWeatherByIndex(clearIdx, true);
            yield return Wait(3f);
            ws.ServerSetWeatherByIndex(stormIdx);
            yield return Wait(13f);
            Check("wx: with the feature off the game's sounds come at once", !WxGet<bool>("Gating") && WxParam("IsStorm") >= 0.99f && WxParam("WeatherIntensity") >= 1.99f && LoopVolume() >= 0.99f && RateShare() >= 0.99f,
                  $"{WxState()}; IsStorm {WxParam("IsStorm"):0.00}, WeatherIntensity {WxParam("WeatherIntensity"):0.00}, loop volume {LoopVolume():0.00}, rate {RateShare():0.00}");
            yield return WxStrike(ws, strikePath, behind, (a, p, d) => { heard = a; detail = d; });
            Check("wx: with the feature off a strike out of view is heard (the game's)", heard, detail);
            ModConfig("Weather", "SoundsFollowSky").BoxedValue = true;
            WxConfig("Clouds", "Enabled", false);
            ws.ServerSetWeatherByIndex(clearIdx, true);
            yield return Wait(3f);
            ws.ServerSetWeatherByIndex(stormIdx);
            yield return Wait(13f);
            // W2a: the weather state drives the drops whatever the clouds, so the sounds follow it with the clouds off too.
            Check("wx: with the clouds off the sounds still follow the weather state", WxGet<bool>("Gating") && LoopVolume() <= 0.01f,
                  $"{WxState()}; IsStorm {WxParam("IsStorm"):0.00}, WeatherIntensity {WxParam("WeatherIntensity"):0.00}, the game's loop {LoopVolume():0.00}, the mod's {OwnLoop():0.00}");
            yield return WxStrike(ws, strikePath, behind, (a, p, d) => { heard = a; detail = d; });
            Check("wx: with the clouds off a strike out of view is still muted", !heard, detail);
            ModConfig("Clouds", "Enabled").BoxedValue = true;
            WxConfig("Lighting", "Enabled", false);
            yield return Wait(2f);
            Check("wx: with the lighting off the feature still holds to the sky", WxGet<bool>("Gating"), WxState());
            ModConfig("Lighting", "Enabled").BoxedValue = true;
            // Out of the storm: the storm sound eases off with the state (F13: nothing stops at once).
            ws.ServerSetWeatherByIndex(clearIdx);
            yield return Wait(2f);
            float wantStorm = discreteStorm ? Mathf.Round(WxGet<float>("StormGate")) : WxGet<float>("StormGate");
            Check("wx: out of the storm the storm sound follows the state's storm", WxGet<bool>("Gating") && Mathf.Abs(WxParam("IsStorm") - wantStorm) <= 0.1f, $"IsStorm {WxParam("IsStorm"):0.00} (the state's {wantStorm:0.00}); {WxState()}");

            // Indoors: a strike outside the museum while the camera is in it.
            var museum = InteriorSpots.First(s => s.Name == "museum");
            ws.ServerSetWeatherByIndex(stormIdx, true);
            yield return GoInside(museum);   // on its real floor (the stand is under it)
            yield return Wait(2f);
            var outside = WxGround(museum.Stand + new Vector3(40f, 0f, 25f));
            bool vIn = WxVisible(outside, out string whoIn);
            yield return WxStrike(ws, strikePath, outside, (a, p, d) => { heard = a; detail = d; });
            Check("wx: indoors a strike outside is muted unless seen through an opening", heard == vIn, $"visible {vIn} ({whoIn}), heard {heard}; {detail}");
            yield return Shot("wx-sound-museum");

            // Split screen: a strike only the second view sees is heard.
            yield return MoveTo(spot.Stand);
            Unpin();
            var joined = new Outcome();
            yield return JoinSecondPlayer(joined);
            if (joined.Ok && ModCameras.All.Count >= 2)
            {
                yield return Wait(3f);
                var cams = ModCameras.All.OrderBy(c => c.LocalPlayerId).Select(c => c.Camera).ToList();
                Vector3? only2 = null;
                for (int a = 0; a < 24 && only2 == null; a++)
                {
                    var dir = Quaternion.Euler(0f, a * 15f, 0f) * Vector3.forward;
                    var p = WxGround(cams[1].transform.position + dir * 45f);
                    // Not in the first view's frustum at all, and seen by the second by the mod's own test (nothing between).
                    if (!WxInView(cams[0], p) && WxVisible(p, out string who) && who.StartsWith("player 2")) only2 = p;
                }
                if (only2 == null) Info("wx: split screen: no strike point only the second view sees (the views overlap)");
                else
                {
                    yield return WxStrike(ws, strikePath, only2.Value, (a, p, d) => { heard = a; detail = d; });
                    Check("wx: split screen: a strike only the second view sees is heard", heard, detail);
                }
                var none = new Vector3?();
                for (int a = 0; a < 24 && none == null; a++)
                {
                    var dir = Quaternion.Euler(0f, a * 15f, 0f) * Vector3.forward;
                    var p = WxGround(cams[0].transform.position + dir * 45f);
                    if (!WxInView(cams[0], p) && !WxInView(cams[1], p)) none = p;
                }
                if (none != null)
                {
                    yield return WxStrike(ws, strikePath, none.Value, (a, p, d) => { heard = a; detail = d; });
                    Check("wx: split screen: a strike neither view sees is muted", !heard, detail);
                }
                yield return Shot("wx-sound-split");
                var dropped = new Outcome();
                yield return DropSecondPlayer(dropped);
            }
            else Check("wx: split screen: a second player joins", false);

            // What falls per camera, the mod's lookup against the game's (valid while it rains or snows), at the village and in
            // the jungle (inside WeatherOverride_Rain on every build: a rain storm in winter, with lightning).
            ws.ServerSetWeatherByIndex(stormIdx, true);
            foreach (var place in new[] { spot, IslandSpots.First(s => s.Name == "jungle") })
            {
                yield return MoveTo(place.Stand);
                yield return Pin(place.Eye, place.Look);
                int n0 = natural.Count, m0 = WxGet<int>("MutedHidden");
                yield return Wait(25f);
                var cam = ModCameras.All.First(c => c.LocalPlayerId == 0).Camera;
                var w2 = WxFeature();
                var mine = w2.GetType().GetMethod("At").Invoke(w2, new object[] { cam.transform.position }).ToString();
                var game = fx ? fx.GetWeatherRainingType().ToString() : "-";
                fx.rainEventInstance.getDescription(out var ld);
                ld.getPath(out string loopPath);
                Check($"wx: at the {place.Name}, what falls by the mod's lookup is the game's", mine == game, $"mod {mine}, game {game}, loop '{loopPath}'");
                // What the game's strike rule sees here (a ray down from 450 m into the weather areas, else the default):
                // lightning only where that's Rain.
                var atStrike = w2.GetType().GetMethod("AtStrike");
                var seen = new Dictionary<string, int>();
                for (int gx = -5; gx <= 5; gx++)
                    for (int gz = -5; gz <= 5; gz++)
                    {
                        string k = atStrike.Invoke(w2, new object[] { place.Stand + new Vector3(gx * 10f, 0f, gz * 10f) }).ToString();
                        seen[k] = seen.TryGetValue(k, out int c) ? c + 1 : 1;
                    }
                Info($"wx: at the {place.Name} the strike rule sees {atStrike.Invoke(w2, new object[] { cam.transform.position })} at the camera; within 50 m (121 points, 10 m apart): {string.Join(", ", seen.Select(kv => $"{kv.Key} {kv.Value}"))}");
                Info($"wx: at the {place.Name} in the storm for 25 s: {natural.Count - n0} natural strikes, {WxGet<int>("MutedHidden") - m0} muted; {WxState()}");
                yield return Shot($"wx-sound-{place.Name}-storm");
            }
            Unpin();

            _wxWatching = false;
            yield return null;
            var onR = _wxRumbles.Where(r => r.On && r.Done).ToList();
            var offR = _wxRumbles.Where(r => !r.On && r.Done).ToList();
            if (onR.Count > 0)
                Check("wx: thunder with no strike (the storm's rumbles) is muted with the feature on", onR.All(r => r.Muted),
                      $"{onR.Count} rumbles, {onR.Count(r => r.Muted)} muted 3 frames on; audibility then {string.Join(", ", onR.Take(12).Select(r => r.Aud.ToString("0.###")))}");
            else Info("wx: no thunder rumbles with the feature on");
            if (offR.Count > 0)
                Check("wx: with the feature off the rumbles play (the game's)", offR.All(r => !r.Muted),
                      $"{offR.Count} rumbles, {offR.Count(r => r.Muted)} muted; audibility {string.Join(", ", offR.Take(12).Select(r => r.Aud.ToString("0.###")))}");
            else Info("wx: no thunder rumbles with the feature off");
            foreach (var r in onR)
                Info($"wx: rumble at {r.T:0.0} s {r.Name}: 3 frames on muted {r.Muted} audibility {r.Aud:0.###}, 30 frames on muted {r.Muted30} audibility {r.Aud30:0.###} (-2: over); at its start {r.State}");
            foreach (var g in _wxRumbles.GroupBy(r => r.Owner + " in groups " + r.Groups))
                Info($"wx: rumbles from {g.Key}: {g.Count()}: {string.Join(", ", g.Take(20).Select(r => $"{r.T:0.0} s {r.Name}{(r.On ? "" : " (off)")}"))}");
            Info($"wx: natural strikes at {string.Join(", ", natural.Select(t => t.ToString("0.0")))} s");
            foreach (var g in _wxStarts.GroupBy(x => System.Text.RegularExpressions.Regex.Replace(x.Name, @"_\d+$", "")))
                Info($"wx: sample {g.Key}: {g.Count()} starts at {string.Join(", ", g.Take(30).Select(x => x.T.ToString("0.0")))}");
            ws.ServerSetWeatherByIndex(clearIdx, true);
            yield return Wait(3f);
        }

        /// <summary>Some point of a bolt at p in this camera's view (frustum only), as the mod tests it.</summary>
        private static bool WxInView(Camera cam, Vector3 p)
        {
            foreach (float h in new[] { 1f, 15f, 50f, 104f, 200f, 310f })
            {
                var v = cam.WorldToViewportPoint(p + Vector3.up * h);
                if (v.z > cam.nearClipPlane && v.z < cam.farClipPlane && v.x >= 0f && v.x <= 1f && v.y >= 0f && v.y <= 1f) return true;
            }
            return false;
        }

        private static string WxPath(Transform t) => t.parent ? WxPath(t.parent) + "/" + t.name : t.name;
    }
}
