// Graphics Overhaul self-test, mode light-g7: the model's light by the sun's elevation, for lighting step 5 (3)
// (strategy.md). Clear weather, the clouds forced clear, and for each elevation the model's sun (normal), moon and the sky's
// light from above, logged in the lookup's units (6.4 klux each) beside nothing else: run twice, with today's moon and
// night floor, and with the moon at its real strength (x 1e-4, the full moon's 0.32 lux) and the floor near 0, so the
// lookup's own twilight shows (sourced: -2 degrees 169 lux, -6 degrees 3 lux, -12 degrees 0.0044 lux).
using System.Collections;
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
        }
    }
}
