// Graphics Overhaul self-test, mode wx-precip: the mod's rain and snow (Precip.cs; lighting 1f piece 3, widened by the
// owner: wind, wider, better particles). At the village: clear (nothing drawn), light rain or snow (drawn, the game's
// particles at rate 0, a light wind), the storm (the full amount, a storm's wind; in snow a blizzard: the fog closes in on
// the camera), indoors (nothing), the setting at Game (nothing drawn, the game's particles back). Frame time per level in
// the storm, starting at Low (a new shader: small first). Sheets: each weather at noon, the storm at night, three frames of
// the storm a tenth of a second apart; on 1.1 also the snow mountain in a storm (a blizzard in summer's snow area).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private object _precip;

        private (string Kind, float Amount, float Storm, float Wind, int Drops, float FogEnd) PrecipState(Camera cam)
        {
            var t = _precip.GetType().GetMethod("StateOf").Invoke(_precip, new object[] { cam });
            var tt = t.GetType();
            return ((string)tt.GetField("Item1").GetValue(t), (float)tt.GetField("Item2").GetValue(t), (float)tt.GetField("Item3").GetValue(t),
                    (float)tt.GetField("Item4").GetValue(t), (int)tt.GetField("Item5").GetValue(t), (float)tt.GetField("Item6").GetValue(t));
        }

        private string PrecipText(Camera cam)
        {
            var s = PrecipState(cam);
            return $"kind {s.Kind}, amount {s.Amount:0.###}, storm {s.Storm:0.###}, wind {s.Wind:0.#} m/s, drops {s.Drops}, fog end {s.FogEnd:0}";
        }

        /// <summary>The game's rain and snow systems under this camera's effect root, with their rates now.</summary>
        private static List<(string Name, float Rate)> GameParticleRates(Camera cam)
        {
            var list = new List<(string, float)>();
            if (!cam) return list;
            string fx = cam.gameObject.name + "_FX";
            foreach (var root in cam.gameObject.scene.GetRootGameObjects())
                if (root.name == fx)
                    foreach (var ps in root.GetComponentsInChildren<ParticleSystem>(true))
                        if (ps.name.Contains("Snow Particle") || ps.name.Contains("Light Particle") || ps.name.Contains("Heavy Rain"))
                            list.Add((ps.name, ps.emission.rateOverTimeMultiplier));
            return list;
        }

        private IEnumerator WxPrecip()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var clouds = ModField("_clouds");
            _precip = ModField("_precip");
            var q = ModConfig("Weather", "Precipitation");
            bool loaded = clouds != null && _precip != null && q != null && UnitySingleton<WeatherSystem>.InstanceExists;
            Check("wx-precip: the mod is loaded with its precipitation, and a weather system", loaded);
            if (!loaded) yield break;
            var ws = UnitySingleton<WeatherSystem>.Instance;
            var all = ws.GetAllWeatherData() ?? new WeatherData[0];
            int was = Array.IndexOf(all, ws.GetCurrentWeatherData());
            string qWas = q.GetSerializedValue();
            int vs0 = QualitySettings.vSyncCount, fps0 = Application.targetFrameRate;
            _restore.Add(() =>
            {
                QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0;
                q.SetSerializedValue(qWas);
                Force(clouds, null);
                if (was >= 0 && UnitySingleton<WeatherSystem>.InstanceExists) UnitySingleton<WeatherSystem>.Instance.ServerSetWeatherByIndex(was, true);
            });
            int clear = Array.FindIndex(all, w => w?.data != null && w.data.fogEndDistance > 1000f && w.data.rainState == WeatherIntensity.None);
            int light = Array.FindIndex(all, w => w?.data != null && w.data.rainState == WeatherIntensity.Light && !w.data.bIsStorm);
            int storm = Array.FindIndex(all, w => w?.data != null && w.data.bIsStorm);
            Info($"wx-precip weathers: clear {clear}, light {light}, storm {storm}; default raining type {ws.GetDefaultRainingType()}");
            if (clear < 0 || light < 0 || storm < 0) { Check("wx-precip: clear, light rain and storm weathers exist", false); yield break; }
            bool winter = ws.GetDefaultRainingType() == WeatherRainingType.Snow;
            string kindHere = winter ? "Snow" : "Rain";
            Camera Cam() => ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            void Snap() => clouds.GetType().GetMethod("Snap")?.Invoke(clouds, null);

            var view = IslandSpots[0];
            yield return MoveTo(view.Stand);
            yield return Pin(view.Eye, view.Look);
            yield return SetTimeAndWait(90f);
            q.SetSerializedValue("Low");   // a new shader: small first

            // (1) Clear.
            ws.ServerSetWeatherByIndex(clear, true);
            Force(clouds, null); Snap();
            yield return Wait(4f);
            var s0 = PrecipState(Cam());
            Info($"wx-precip clear: {PrecipText(Cam())}");
            Check("wx-precip: clear: nothing drawn", s0.Drops == 0 && s0.Amount < 0.01f, PrecipText(Cam()));

            // (2) Light rain or snow.
            ws.ServerSetWeatherByIndex(light, true);
            Snap();
            yield return Until(() => PrecipState(Cam()).Amount > 0.3f, 60f);
            yield return Wait(3f);
            var s1 = PrecipState(Cam());
            var rates = GameParticleRates(Cam());
            Info($"wx-precip light: {PrecipText(Cam())}; the game's systems: {string.Join(", ", rates.Select(r => $"{r.Name} {r.Rate:0.#}"))}");
            Check($"wx-precip: light weather: {kindHere.ToLowerInvariant()} drawn (amount near 0.35)", s1.Kind == kindHere && s1.Drops > 0 && Mathf.Abs(s1.Amount - 0.35f) < 0.05f, PrecipText(Cam()));
            Check("wx-precip: light weather: the game's rain and snow at rate 0", rates.Count > 0 && rates.All(r => r.Rate < 1e-3f), string.Join(", ", rates.Select(r => $"{r.Name} {r.Rate:0.#}")));
            Check("wx-precip: light weather: a light wind (1.5 to 5 m/s)", s1.Wind > 1.5f && s1.Wind < 5f, $"{s1.Wind:0.##}");
            q.SetSerializedValue("Medium");
            yield return Wait(1f);
            yield return Shot($"wxp-light-noon");

            // (3) The storm: a rain storm, or a blizzard in snow.
            ws.ServerSetWeatherByIndex(storm, true);
            Snap();
            yield return Until(() => PrecipState(Cam()).Storm > 0.9f && PrecipState(Cam()).Amount > 0.9f, 90f);
            yield return Wait(3f);
            var s2 = PrecipState(Cam());
            Info($"wx-precip storm: {PrecipText(Cam())}; the game's fog end {RenderSettings.fogEndDistance:0}");
            Check($"wx-precip: storm: {kindHere.ToLowerInvariant()} at the full amount", s2.Kind == kindHere && s2.Amount > 0.9f && s2.Drops > s1.Drops, PrecipText(Cam()));
            Check($"wx-precip: storm: a storm's wind ({(winter ? "a blizzard: over 12" : "over 8")} m/s)", s2.Wind > (winter ? 12f : 8f), $"{s2.Wind:0.##}");
            if (winter) Check("wx-precip: blizzard: the fog closes in on the camera (end at most 110 m)", s2.FogEnd > 0f && s2.FogEnd <= 110f, $"{s2.FogEnd:0}");
            else Check("wx-precip: rain storm: the fog is the game's", Mathf.Abs(s2.FogEnd - RenderSettings.fogEndDistance) < 1f, $"{s2.FogEnd:0} against {RenderSettings.fogEndDistance:0}");
            yield return Shot("wxp-storm-noon-medium");
            for (int f = 0; f < 3; f++) { yield return Wait(0.1f); yield return Shot($"wxp-storm-noon-seq{f}"); }

            // Frame time per level in the storm (vsync off).
            var times = new Dictionary<string, float>();
            foreach (var level in new[] { "Game", "Low", "Medium", "High", "Ultra" })
            {
                q.SetSerializedValue(level);
                QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1;
                yield return G13Frame($"precip {level}", ms => times[level] = ms);
                QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0;
                Info($"wx-precip {level}: {PrecipText(Cam())}");
                if (level == "Game" || level == "Ultra") { yield return Wait(0.5f); yield return Shot($"wxp-storm-noon-{level.ToLowerInvariant()}"); }
            }
            Info($"wx-precip frame time in the storm: {string.Join(", ", times.Select(kv => $"{kv.Key} {kv.Value:0.00} ms"))}");

            // (4) The setting at Game: nothing drawn, the game's particles back.
            q.SetSerializedValue("Game");
            yield return Wait(2f);
            var sg = PrecipState(Cam());
            var ratesG = GameParticleRates(Cam());
            Check("wx-precip: at Game the mod draws nothing", sg.Drops == 0, PrecipText(Cam()));
            Check("wx-precip: at Game the game's rain and snow have their rates", ratesG.Count > 0 && ratesG.Any(r => r.Rate > 1f), string.Join(", ", ratesG.Select(r => $"{r.Name} {r.Rate:0.#}")));
            q.SetSerializedValue("Medium");

            // The storm at night, at the street by a lamp.
            yield return SetTimeAndWait(210f);
            yield return Wait(2f);
            int lampsNight = (int)_precip.GetType().GetProperty("LampsNow").GetValue(_precip);
            Info($"wx-precip night: {PrecipText(Cam())}; lamps on the drops {lampsNight}");
            Check("wx-precip: at night the nearest lamps light the drops", lampsNight > 0, $"{lampsNight}");
            yield return Shot("wxp-storm-night");
            var gainF = _precip.GetType().GetField("LampGain");
            float gainWas = (float)gainF.GetValue(_precip);
            gainF.SetValue(_precip, 0f);
            yield return Wait(0.5f);
            yield return Shot("wxp-storm-night-nolamps");
            gainF.SetValue(_precip, gainWas);
            yield return SetTimeAndWait(176f);
            yield return Wait(2f);
            yield return Shot("wxp-storm-dusk");
            yield return SetTimeAndWait(90f);

            // (5) Indoors: nothing.
            var inside = InteriorSpots.FirstOrDefault();
            if (inside != null)
            {
                Unpin();
                var stand = inside.Stand;
                if (Physics.Raycast(inside.Eye, Vector3.down, out var floor, 30f, ~0, QueryTriggerInteraction.Ignore)) stand = floor.point;
                yield return MoveTo(stand, ground: false);
                yield return Pin(inside.Eye, inside.Look);
                yield return Wait(4f);
                var si = PrecipState(Cam());
                Info($"wx-precip indoors ({inside.Name}): {PrecipText(Cam())}");
                Check($"wx-precip: indoors ({inside.Name}) nothing is drawn", si.Drops == 0, PrecipText(Cam()));
            }

            // (6) 1.1: the snow mountain in a storm is a blizzard.
            if (!winter)
            {
                var snowVol = UnityEngine.Object.FindObjectsOfType<WeatherTrigger>(true).FirstOrDefault(t => t.GetWeatherRainingType() == WeatherRainingType.Snow);
                if (snowVol)
                {
                    Unpin();
                    yield return MoveTo(snowVol.transform.position);
                    yield return Wait(2f);
                    var p = G14Inside(snowVol);
                    Info($"wx-precip the snow volume after the move: inside {(p?.ToString() ?? "none")}");
                    if (p != null)
                    {
                        yield return Pin(p.Value, p.Value + new Vector3(0f, -15f, -60f));
                        yield return Until(() => PrecipState(Cam()).Kind == "Snow" && PrecipState(Cam()).Amount > 0.9f, 20f);
                        yield return Wait(2f);
                        var sm = PrecipState(Cam());
                        Info($"wx-precip snow mountain: {PrecipText(Cam())}");
                        Check("wx-precip: the snow mountain in a storm: a blizzard (snow, fog end at most 110 m)", sm.Kind == "Snow" && sm.FogEnd > 0f && sm.FogEnd <= 110f, PrecipText(Cam()));
                        yield return Shot("wxp-mountain-blizzard");
                    }
                    else Skip("wx-precip: the snow mountain in a storm: a blizzard", "no enabled collider in the snow volume after the move");
                }
                else Skip("wx-precip: the snow mountain in a storm: a blizzard", "no snow volume");
            }
            Unpin();
        }
    }
}
