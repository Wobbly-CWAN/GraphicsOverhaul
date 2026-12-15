// Graphics Overhaul self-test, mode light-g7: the model's light by the sun's elevation, for lighting step 5 (3)
// (strategy.md). Clear weather, the clouds forced clear, and for each elevation the model's sun (normal), moon and the sky's
// light from above, logged in the lookup's units (6.4 klux each) beside nothing else: run twice, with today's moon and
// night floor, and with the moon at its real strength (x 1e-4, the full moon's 0.32 lux) and the floor near 0, so the
// lookup's own twilight shows (sourced: -2 degrees 169 lux, -6 degrees 3 lux, -12 degrees 0.0044 lux).
using System;
using System.Collections;
using System.Linq;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private IEnumerator LightG7()
        {
            _withLook = false;
            float startTime = ModdingToolkit.ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            var sky = ModField("_sky");
            _light1d = ModField("_lighting");
            var cloudsOn = ModConfig("Clouds", "Enabled");
            var lightOn = ModConfig("Lighting", "Enabled");
            bool loaded = _skyMode != null && clouds != null && sky != null && _light1d != null && cloudsOn != null && lightOn != null;
            Check("light-g7: the mod is loaded with its sky, clouds and lighting", loaded);
            if (!loaded) yield break;
            var moonF = sky.GetType().GetField("MoonLightScale", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            Check("light-g7: the sky has the moon's scale", moonF != null);
            if (moonF == null) yield break;
            string modeWas = _skyMode.GetSerializedValue(), cloudsWas = cloudsOn.GetSerializedValue(), lightWas = lightOn.GetSerializedValue();
            float floorWas = (float)_light1d.GetType().GetField("NightFloor").GetValue(_light1d);
            _restore.Add(() =>
            {
                moonF.SetValue(sky, 1f); LightSet("NightFloor", floorWas);
                _skyMode.SetSerializedValue(modeWas); cloudsOn.SetSerializedValue(cloudsWas); lightOn.SetSerializedValue(lightWas);
                Force(clouds, null);
            });
            cloudsOn.SetSerializedValue("true");
            yield return SetMode("Overhaul");
            lightOn.SetSerializedValue("true");
            yield return ClearWeather();
            Force(clouds, G1Clear);
            float[] elevs = { 90f, 60f, 30f, 15f, 6f, 2f, 0f, -2f, -4f, -6f, -9f, -12f, -18f, -30f, -90f };
            int got = 0;
            foreach (var (name, moon, floor) in new[] { ("today", 1f, floorWas), ("real moon", 1e-4f, 1e-5f) })
            {
                moonF.SetValue(sky, moon);
                LightSet("NightFloor", floor);
                foreach (var e in elevs)
                {
                    yield return SetTimeAndWait(180f - e);   // the afternoon: 90 at noon, 180 at sunset, 270 at midnight
                    yield return Wait(0.6f);                 // the lookup redraws, the model recomputes (0.25 s)
                    var sun = ModdingToolkit.ModTime.Sun;
                    float elev = sun ? Mathf.Asin(Mathf.Clamp(-sun.transform.forward.y, -1f, 1f)) * Mathf.Rad2Deg : float.NaN;
                    string raw = (string)_light1d.GetType().GetProperty("Raw").GetValue(_light1d);
                    if (!string.IsNullOrEmpty(raw)) got++;
                    Info($"g7table case={name} elev={elev:0.0} | {raw}");
                }
            }
            Check("light-g7: the model's state at every elevation", got == elevs.Length * 2, $"{got} of {elevs.Length * 2}");

            // ---- the physical model (step 5 (3) a): the anchors, the gamma path untouched, a look by elevation ----
            moonF.SetValue(sky, 1f);
            LightSet("NightFloor", floorWas);
            _restore.Insert(0, () => { LightSet("Physical", false); LightSet("Linear", false); });
            float S = (float)_light1d.GetType().GetField("NightStops").GetValue(_light1d);
            float noonX = (float)_light1d.GetType().GetField("NoonCardX").GetValue(_light1d);
            var cardX = _light1d.GetType().GetProperty("PhysCardX");
            yield return MoveTo(IslandSpots[0].Stand);
            yield return Pin(IslandSpots[0].Eye, IslandSpots[0].Look);
            // The gamma path: with the linear path off, the frame is the same with the physical model on or off. Game time is
            // stopped (the falling snow and the clouds' drift), and the frames are taken at equal intervals: off, off, on, off.
            LightSet("Linear", false);
            LightSet("Physical", false);
            yield return SetTimeAndWait(90f);
            yield return Wait(1f);
            float tsWas = Time.timeScale;
            Time.timeScale = 0f;
            _restore.Insert(0, () => Time.timeScale = tsWas);
            yield return Wait(1f);
            Texture2D a = null, a2 = null, b = null, c = null;
            yield return Capture(t => a = t);
            yield return Wait(1f);
            yield return Capture(t => a2 = t);
            LightSet("Physical", true);
            yield return Wait(1f);
            yield return Capture(t => b = t);
            LightSet("Physical", false);
            yield return Wait(1f);
            yield return Capture(t => c = t);
            Time.timeScale = tsWas;
            var noise = G7Diff(a, a2);
            var on = G7Diff(a2, b);
            var off = G7Diff(b, c);
            // The frame's own noise (the AO's, dithering) moves a few percent of pixels by 1 to 3/255 from frame to frame; a change in
            // the gamma path would move most of the frame, or some pixels far more.
            int allowed = 2 * noise.Off + noise.N / 200;
            float worstAllowed = Mathf.Max(noise.Worst, 2f / 255f) + 2f / 255f;
            Check("light-g7: with the linear path off, the physical model changes nothing on screen (switched on and back off: at most twice the plain frames' pixels over 1.5/255 plus 0.5%, none 2/255 past their worst)",
                on.Off <= allowed && off.Off <= allowed && on.Worst <= worstAllowed && off.Worst <= worstAllowed,
                $"on: {on.Off} of {on.N} pixels over 1.5/255 (worst {on.Worst * 255f:0.#}/255); off again: {off.Off} (worst {off.Worst * 255f:0.#}/255); two plain frames: {noise.Off} (worst {noise.Worst * 255f:0.#}/255)");
            // The linear path on the physical model.
            LightSet("Linear", true);
            LightSet("Physical", true);
            float xNoon = float.NaN, xFull = float.NaN, groundNoon = float.NaN;
            foreach (var e in elevs)
            {
                yield return SetTimeAndWait(180f - e);
                yield return Wait(0.6f);
                var sun = ModdingToolkit.ModTime.Sun;
                float elev = sun ? Mathf.Asin(Mathf.Clamp(-sun.transform.forward.y, -1f, 1f)) * Mathf.Rad2Deg : float.NaN;
                string raw = (string)_light1d.GetType().GetProperty("Raw").GetValue(_light1d);
                float x = (float)cardX.GetValue(_light1d);
                if (e == 90f) { xNoon = x; groundNoon = (float)_light1d.GetType().GetProperty("GroundLux").GetValue(_light1d); }
                if (e == -90f) xFull = x;
                Info($"g7table case=physical elev={elev:0.0} cardx={x:G4} | {raw}");
                if (e == 90f || e == 15f || e == 6f || e == 2f || e == -2f || e == -6f || e == -12f || e == -90f)
                    yield return Shot($"g7-physical-e{e:0}");
            }
            Check("light-g7: the physical model's noon card is NoonCardX (2%)", Mathf.Abs(xNoon / noonX - 1f) < 0.02f, $"{xNoon:G4} against {noonX:G4}");
            float stops = Mathf.Log(xNoon / xFull, 2f);
            Check("light-g7: the full moon's card is S stops under noon's (2%)", Mathf.Abs(stops / S - 1f) < 0.02f, $"{stops:0.###} stops against S {S}");
            // The bloom's glow from the air: its numbers at three fog ends, then a lamp at night in clear air, light fog and heavy fog.
            var bloom = ModField("_bloom");
            var eff = bloom?.GetType().GetMethod("Effective");
            Check("light-g7: the bloom has the air's glow", eff != null);
            if (eff != null && UnitySingleton<WeatherSystem>.InstanceExists)
            {
                var ws = UnitySingleton<WeatherSystem>.Instance;
                var all = ws.GetAllWeatherData() ?? new WeatherData[0];
                int was = Array.IndexOf(all, ws.GetCurrentWeatherData());
                _restore.Insert(0, () => { if (was >= 0 && UnitySingleton<WeatherSystem>.InstanceExists) UnitySingleton<WeatherSystem>.Instance.ServerSetWeatherByIndex(was, true); });
                yield return SetTimeAndWait(180f + 30f);
                var seen = new System.Collections.Generic.List<(string W, float I, float D, float End)>();
                foreach (var wName in new[] { "Clear", "LightFog", "HeavyFog" })
                {
                    int pick = Array.FindIndex(all, w => Expected(WeatherName(w)) == wName);
                    if (pick < 0) { Info($"light-g7: no '{wName}' weather here"); continue; }
                    ws.ServerSetWeatherByIndex(pick, true);
                    yield return Wait(8f);
                    var v = eff.Invoke(bloom, null);
                    var vt = v.GetType();
                    float I = (float)vt.GetField("Item1").GetValue(v), D = (float)vt.GetField("Item2").GetValue(v), end = (float)vt.GetField("Item4").GetValue(v);
                    seen.Add((wName, I, D, end));
                    Info($"g7bloom weather={wName} fogend={end:0} intensity={I:0.###} diffusion={D:0.###} | {(string)_light1d.GetType().GetProperty("Raw").GetValue(_light1d)}");
                    yield return Shot($"g7-lamp-{wName}");
                }
                // Each weather's numbers against the formula: f = 1 - exp(-150 / end), intensity = 10 log2(1.231 + 0.5 f).
                bool ok = seen.Count == 3;
                foreach (var w in seen)
                {
                    float f = 1f - Mathf.Exp(-150f / w.End);
                    float want = 10f * Mathf.Log(Mathf.Pow(2f, 0.3f) + 0.5f * f, 2f);
                    ok &= Mathf.Abs(w.I - want) < 0.02f;
                }
                ok &= seen.Count == 3 && seen[0].I < seen[1].I && seen[1].I < seen[2].I && seen[0].D < seen[2].D;
                Check("light-g7: the bloom grows with the fog (the formula at each fog end; clear < light fog < heavy fog)", ok,
                    string.Join("; ", seen.Select(w => $"{w.W}: end {w.End:0} m, intensity {w.I:0.##}, diffusion {w.D:0.##}")));
                // A storm at noon: the deck lets 8% of the clear light through as sky light and no direct sun (the cloud
                // shadows' holes aside), so the ground gets far less than clear noon's.
                int storm = Array.FindIndex(all, w => Expected(WeatherName(w)) == "Storm");
                if (storm >= 0)
                {
                    Force(clouds, null);   // the storm's own clouds (the deck that dims the light)
                    ws.ServerSetWeatherByIndex(storm, true);
                    yield return SetTimeAndWait(90f);
                    yield return Wait(6f);
                    clouds.GetType().GetMethod("Snap")?.Invoke(clouds, null);
                    yield return Wait(10f);
                    float g = (float)_light1d.GetType().GetProperty("GroundLux").GetValue(_light1d);
                    string raw = (string)_light1d.GetType().GetProperty("Raw").GetValue(_light1d);
                    Info($"g7storm groundlux={g:G4} clearnoon={groundNoon:G4} | {raw}");
                    yield return Shot("g7-storm-noon");
                    Check("light-g7: a storm at noon lights the ground under a third of clear noon's (the physical transmits)",
                        g > 0f && g < groundNoon / 3f, $"{g:G4} lux against clear noon's {groundNoon:G4}");
                    Force(clouds, G1Clear);
                }
                if (was >= 0) ws.ServerSetWeatherByIndex(was, true);
                yield return Wait(6f);
            }
            // The same views with today's model, for the sheet beside them.
            LightSet("Physical", false);
            foreach (var e in new[] { 90f, 6f, -2f, -6f, -90f })
            {
                yield return SetTimeAndWait(180f - e);
                yield return Wait(0.6f);
                yield return Shot($"g7-today-e{e:0}");
            }
            Unpin();
        }

        private static (int Off, int N, float Worst) G7Diff(Texture2D p0, Texture2D q0)
        {
            float worst = 0f; int n = 0, off = 0;
            if (!p0 || !q0) return (int.MaxValue, 0, 1f);
            for (int yy = 8; yy < p0.height - 8; yy += 6)
                for (int xx = 8; xx < p0.width - 8; xx += 6)
                {
                    var p = p0.GetPixel(xx, yy); var q = q0.GetPixel(xx, yy);
                    float d = Mathf.Max(Mathf.Abs(p.r - q.r), Mathf.Abs(p.g - q.g), Mathf.Abs(p.b - q.b));
                    worst = Mathf.Max(worst, d); n++;
                    if (d > 1.5f / 255f) off++;
                }
            return (off, n, worst);
        }
    }
}
