// Graphics Overhaul self-test, mode light-g9: the sheets for the owner's night call (lighting call 7, strategy.md). The
// physical model at S (NightStops) 4.7, 5.7 and 6.7 beside today's look, at dusk (sun -4 degrees) and at night (sun -30:
// the moon 30 degrees up), in clear air and light fog, from the village and the city. The clouds forced clear so the
// pictures compare; the lamps on lux, the windows at 6 cd/m2, the bloom from the air.
using System.Collections;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private IEnumerator LightG9()
        {
            _withLook = false;
            float startTime = ModdingToolkit.ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            var cloudsOn = ModConfig("Clouds", "Enabled");
            var lightOn = ModConfig("Lighting", "Enabled");
            bool loaded = _skyMode != null && clouds != null && _light1d != null && cloudsOn != null && lightOn != null;
            Check("light-g9: the mod is loaded with its sky, clouds and lighting", loaded);
            if (!loaded) yield break;
            if (!UnitySingleton<WeatherSystem>.InstanceExists) { Check("light-g9: a weather system", false); yield break; }
            var ws = UnitySingleton<WeatherSystem>.Instance;
            var all = ws.GetAllWeatherData() ?? new WeatherData[0];
            int was = System.Array.IndexOf(all, ws.GetCurrentWeatherData());
            string modeWas = _skyMode.GetSerializedValue(), cloudsWas = cloudsOn.GetSerializedValue(), lightWas = lightOn.GetSerializedValue();
            float sWas = (float)_light1d.GetType().GetField("NightStops").GetValue(_light1d);
            _restore.Add(() =>
            {
                LightSet("Physical", false); LightSet("Linear", false); LightSet("NightStops", sWas);
                _skyMode.SetSerializedValue(modeWas); cloudsOn.SetSerializedValue(cloudsWas); lightOn.SetSerializedValue(lightWas);
                Force(clouds, null);
                if (was >= 0 && UnitySingleton<WeatherSystem>.InstanceExists) UnitySingleton<WeatherSystem>.Instance.ServerSetWeatherByIndex(was, true);
            });
            cloudsOn.SetSerializedValue("true");
            yield return SetMode("Overhaul");
            lightOn.SetSerializedValue("true");
            Force(clouds, G1Clear);
            int shots = 0;
            foreach (var wName in new[] { "Clear", "LightFog" })
            {
                int pick = System.Array.FindIndex(all, w => Expected(WeatherName(w)) == wName);
                if (pick < 0) { Info($"light-g9: no '{wName}' weather here"); continue; }
                ws.ServerSetWeatherByIndex(pick, true);
                yield return Wait(8f);
                foreach (var view in new[] { IslandSpots[0], IslandSpots[2] })
                {
                    yield return MoveTo(view.Stand);
                    yield return Pin(view.Eye, view.Look);
                    foreach (var e in new[] { -4f, -30f })
                    {
                        yield return SetTimeAndWait(180f - e);
                        yield return Wait(3f);   // the lamps fade in, the lookup redraws
                        LightSet("Linear", false);
                        LightSet("Physical", false);
                        yield return Wait(1f);
                        yield return Shot($"g9-{wName}-{view.Name}-e{e:0}-today");
                        shots++;
                        LightSet("Linear", true);
                        LightSet("Physical", true);
                        foreach (var s in new[] { 4.7f, 5.7f, 6.7f })
                        {
                            LightSet("NightStops", s);
                            yield return Wait(1f);
                            Info($"g9 weather={wName} view={view.Name} elev={e:0} S={s} | {(string)_light1d.GetType().GetProperty("Raw").GetValue(_light1d)}");
                            yield return Shot($"g9-{wName}-{view.Name}-e{e:0}-S{s * 10f:0}");
                            shots++;
                        }
                    }
                    Unpin();
                }
            }
            Check("light-g9: the sheets' shots", shots == 32, $"{shots} of 32");
        }
    }
}
