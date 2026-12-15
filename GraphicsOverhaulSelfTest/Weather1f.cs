// Lighting step 1f: the visual weather state and its sounds (scratch/graphics-overhaul/lighting/weather-1f.md).
//   wx-probe   facts 1f rests on: the FMOD weather parameters and who uses them, the strike's sound and particle, the camera's
//              rain and snow loop and particles, the raining type per place, and one change of weather logged second by second.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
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

        private static string WxPath(Transform t) => t.parent ? WxPath(t.parent) + "/" + t.name : t.name;
    }
}
