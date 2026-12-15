// Graphics Overhaul self-test, mode light-g12: lighting step 5 (4), the meter's say (strategy.md), on the physical model.
// (1) The reading doesn't follow the exposure (it's scene luminance): forced one stop up, each content class reads within 3%
// (the village at noon, the sky alone, the horizon at sunset, the village at night with its lamps and windows). (2) At clear
// noon the say holds near the curve (the reflectance it assumes, Albedo, logged for calibration: q near 1). (3) A noon storm:
// the say brightens toward min(UpStops, -Beta log2 q), eased in. (4) The physical model off: no say. (5) Sheets: the say off
// and on at noon, in a noon storm, at dusk and at night, village and city.
using System;
using System.Collections;
using System.Linq;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private (float Stops, float Target, float Q) G12Say(Camera cam)
        {
            var t = _g5Meter.GetType().GetMethod("SayOf").Invoke(_g5Meter, new object[] { cam });
            var tt = t.GetType();
            return ((float)tt.GetField("Item1").GetValue(t), (float)tt.GetField("Item2").GetValue(t), (float)tt.GetField("Item3").GetValue(t));
        }

        private void MeterSet(string name, object value) => _g5Meter.GetType().GetField(name).SetValue(_g5Meter, value);

        private IEnumerator G12Mean(Camera cam, Action<float, float, float> done)
        {
            // Three readings a third of a second apart: the geometry's and the whole frame's log-average, and the coverage.
            float lg = 0f, la = 0f, cov = 0f;
            int n = 0;
            for (int i = 0; i < 3; i++)
            {
                yield return Wait(0.35f);
                var r = G5Of(cam);
                if (!r.Finite) continue;
                la += Mathf.Log(r.All); cov += r.Coverage;
                lg += r.Coverage > 1e-3f ? Mathf.Log(r.Geo) : 0f;
                n++;
            }
            done(n > 0 ? Mathf.Exp(lg / n) : float.NaN, n > 0 ? Mathf.Exp(la / n) : float.NaN, n > 0 ? cov / n : float.NaN);
        }

        private IEnumerator LightG12()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            _g5Meter = ModField("_meter");
            var cloudsOn = ModConfig("Clouds", "Enabled");
            var lightOn = ModConfig("Lighting", "Enabled");
            bool loaded = _skyMode != null && clouds != null && _light1d != null && _g5Meter != null && cloudsOn != null && lightOn != null
                          && _g5Meter.GetType().GetMethod("SayOf") != null && _light1d.GetType().GetProperty("ClearCardLux") != null;
            Check("light-g12: the mod is loaded with its lighting and the meter's say", loaded);
            if (!loaded) yield break;
            if (!UnitySingleton<WeatherSystem>.InstanceExists) { Check("light-g12: a weather system", false); yield break; }
            var ws = UnitySingleton<WeatherSystem>.Instance;
            var all = ws.GetAllWeatherData() ?? new WeatherData[0];
            int was = Array.IndexOf(all, ws.GetCurrentWeatherData());
            string modeWas = _skyMode.GetSerializedValue(), cloudsWas = cloudsOn.GetSerializedValue(), lightWas = lightOn.GetSerializedValue();
            bool sayWas = (bool)_g5Meter.GetType().GetField("Say").GetValue(_g5Meter);
            _restore.Add(() =>
            {
                foreach (var c in ModCameras.All) if (c.Camera) G6Force(c.Camera, null);
                MeterSet("Say", sayWas);
                LightSet("Physical", false); LightSet("Linear", false);
                _skyMode.SetSerializedValue(modeWas); cloudsOn.SetSerializedValue(cloudsWas); lightOn.SetSerializedValue(lightWas);
                Force(clouds, null);
                if (was >= 0 && UnitySingleton<WeatherSystem>.InstanceExists) UnitySingleton<WeatherSystem>.Instance.ServerSetWeatherByIndex(was, true);
            });
            cloudsOn.SetSerializedValue("true");
            yield return SetMode("Overhaul");
            lightOn.SetSerializedValue("true");
            Force(clouds, G1Clear);
            int clear = Array.FindIndex(all, w => Expected(WeatherName(w)) == "Clear");
            int storm = Array.FindIndex(all, w => Expected(WeatherName(w)) == "Storm");
            if (clear >= 0) ws.ServerSetWeatherByIndex(clear, true);
            LightSet("Linear", true);
            LightSet("Physical", true);
            var village = IslandSpots[0];
            yield return MoveTo(village.Stand);
            Camera Cam() => ModCameras.All.Count > 0 ? ModCameras.All[0].Camera : null;
            float beta = (float)_g5Meter.GetType().GetField("Beta").GetValue(_g5Meter);
            float up = (float)_g5Meter.GetType().GetField("UpStops").GetValue(_g5Meter);
            float down = (float)_g5Meter.GetType().GetField("DownStops").GetValue(_g5Meter);
            float band = (float)_g5Meter.GetType().GetField("DeadbandStops").GetValue(_g5Meter);
            float Formula(float q) { float l = Mathf.Log(q, 2f); l = Mathf.Sign(l) * Mathf.Max(0f, Mathf.Abs(l) - band); return Mathf.Clamp(-beta * l, -down, up); }
            var skyF = ModField("_sky");
            var stormF = skyF?.GetType().GetField("Storm");
            float StormNow() => stormF != null ? (float)stormF.GetValue(skyF) : float.NaN;

            // (1) The reading against a forced stop, per content class, with the say off (the exposure held by the force).
            MeterSet("Say", false);
            var classes = new (string Name, float Time, Vector3 Eye, Vector3 Look, bool Sky)[]
            {
                ("village-noon", 90f, village.Eye, village.Look, false),
                ("sky-noon", 90f, village.Eye, village.Eye + new Vector3(0.05f, 1f, 0f) * 100f, true),
                ("horizon-sunset", 175f, village.Eye, village.Eye + new Vector3(-1f, 0.02f, -0.6f) * 300f, false),
                ("village-night", 210f, village.Eye, village.Look, false),
            };
            int okDoubling = 0;
            foreach (var c in classes)
            {
                yield return SetTimeAndWait(c.Time);
                yield return Pin(c.Eye, c.Look);
                yield return Wait(2f);
                var cam = Cam();
                if (!cam) { Check("light-g12: a camera", false); yield break; }
                G6Force(cam, 0f);
                float g0 = 0, a0 = 0, cv0 = 0, g1 = 0, a1 = 0, cv1 = 0;
                yield return Wait(1f);
                yield return G12Mean(cam, (g, a, cv) => { g0 = g; a0 = a; cv0 = cv; });
                G6Force(cam, 1f);
                yield return Wait(1f);
                yield return G12Mean(cam, (g, a, cv) => { g1 = g; a1 = a; cv1 = cv; });
                G6Force(cam, null);
                float x0 = c.Sky ? a0 : g0, x1 = c.Sky ? a1 : g1;
                bool ok = x0 > 0f && x1 > 0f && Mathf.Abs(x1 / x0 - 1f) < 0.03f;
                if (ok) okDoubling++;
                Info($"g12doubling {c.Name}: {(c.Sky ? "frame" : "geometry")} {x0:G4} at 0 stops, {x1:G4} at +1 (ratio {x1 / Mathf.Max(1e-12f, x0):0.####}), coverage {cv0:0.###}");
                Unpin();
            }
            Check("light-g12: the meter reads scene luminance, not the exposure (forced one stop up, each content class within 3%)",
                okDoubling == classes.Length, $"{okDoubling} of {classes.Length}");

            // (2) Clear noon, the say on: q near 1 if Albedo fits the village.
            MeterSet("Say", true);
            yield return SetTimeAndWait(90f);
            yield return Pin(village.Eye, village.Look);
            yield return Wait(4f);
            var s0 = G12Say(Cam());
            float card = (float)_light1d.GetType().GetProperty("ClearCardLux").GetValue(_light1d);
            Info($"g12say clear-noon: stops {s0.Stops:0.###}, target {s0.Target:0.###}, q {s0.Q:0.####}, clear card {card:G5} lux");
            Check("light-g12: the say follows its formula at clear noon (target = clamp(-beta x log2 q past the dead band))",
                !float.IsNaN(s0.Q) && Mathf.Abs(s0.Target - Formula(s0.Q)) < 0.05f, $"target {s0.Target:0.###}, q {s0.Q:0.####}");
            Unpin();

            // (3) A noon storm: the deck dims the light about 4 stops, the say brings back up to UpStops, eased in.
            if (storm >= 0)
            {
                yield return Pin(village.Eye, village.Look);
                Force(clouds, null);
                ws.ServerSetWeatherByIndex(storm, true);
                // The game brings a storm in over a minute or more: wait for it (light-g12 a measured one at 15%).
                for (int i = 0; i < 90 && !(StormNow() > 0.95f); i++) yield return Wait(1f);
                Info($"g12say storm built: {StormNow():0.###}");
                clouds.GetType().GetMethod("Snap")?.Invoke(clouds, null);
                for (int i = 0; i < 6; i++)
                {
                    yield return Wait(2f);
                    var s = G12Say(Cam());
                    Info($"g12say storm t={2 * (i + 1)} s: stops {s.Stops:0.###}, target {s.Target:0.###}, q {s.Q:0.####} | {(string)_light1d.GetType().GetProperty("Raw").GetValue(_light1d)}");
                }
                var sEnd = G12Say(Cam());
                Check("light-g12: a noon storm brightens the exposure past clear noon's, by the formula, and the say has reached it",
                    sEnd.Target > s0.Target + 0.1f && Mathf.Abs(sEnd.Target - Formula(sEnd.Q)) < 0.05f && Mathf.Abs(sEnd.Stops - sEnd.Target) < 0.1f,
                    $"stops {sEnd.Stops:0.###}, target {sEnd.Target:0.###} (clear noon {s0.Target:0.###}), q {sEnd.Q:0.####}");
                Unpin();
            }

            // (4) The physical model off: no say.
            LightSet("Physical", false);
            yield return Wait(1f);
            float rOff = (float)_light1d.GetType().GetProperty("ScaleNow").GetValue(_light1d);
            var sOff = G12Say(Cam());
            Check("light-g12: with the physical model off the say is out (the camera's ratio 1)", Mathf.Abs(sOff.Stops) < 1e-4f, $"stops {sOff.Stops}, ScaleNow {rOff}");
            LightSet("Physical", true);

            // (5) The sheets: the say off and on.
            int shots = 0;
            var cases = new (string Name, float Time, bool Storm)[] { ("noon", 90f, false), ("storm", 90f, true), ("dusk", 184f, false), ("night", 210f, false) };
            foreach (var view in new[] { IslandSpots[0], IslandSpots[2] })
            {
                yield return MoveTo(view.Stand);
                foreach (var c in cases)
                {
                    if (c.Storm && storm < 0) continue;
                    if (c.Storm) { Force(clouds, null); ws.ServerSetWeatherByIndex(storm, true); }
                    else { Force(clouds, G1Clear); if (clear >= 0) ws.ServerSetWeatherByIndex(clear, true); }
                    yield return SetTimeAndWait(c.Time);
                    yield return Pin(view.Eye, view.Look);
                    if (c.Storm) { for (int i = 0; i < 90 && !(StormNow() > 0.95f); i++) yield return Wait(1f); clouds.GetType().GetMethod("Snap")?.Invoke(clouds, null); }
                    yield return Wait(6f);
                    MeterSet("Say", false);
                    yield return Wait(1f);
                    yield return Shot($"g12-{view.Name}-{c.Name}-say-off");
                    MeterSet("Say", true);
                    yield return Wait(5f);
                    var s = G12Say(Cam());
                    Info($"g12sheet {view.Name} {c.Name}: stops {s.Stops:0.###}, target {s.Target:0.###}, q {s.Q:0.####}");
                    yield return Shot($"g12-{view.Name}-{c.Name}-say-on");
                    shots += 2;
                    Unpin();
                }
            }
            Check("light-g12: the sheets' shots", shots == (storm >= 0 ? 16 : 12), $"{shots}");
        }
    }
}
