// Graphics Overhaul self-test, mode light-g14: snow on the ground raises the physical model's bounce (albedo 0.8 against
// grass's 0.2), per camera, where the weather says snow lies (Weather.GroundAt: the raining type at the camera, with a
// no-weather volume keeping the scene's default; D71's per-place rule). (1) The village: snow on 1.2 (the holiday's default),
// none on 1.1. (2) Inside the snow mountain's volume the cover is snow, eased in over SnowSeconds on 1.1; inside the jungle's
// rain zone (1.2) none. (3) The physical model off: the cover changes nothing on screen. On: snow brightens the frame and
// the ground scale is 4. (4) Sheets: the village at noon on the physical model, snow forced off and on, and the mountain.
using System;
using System.Collections;
using System.Linq;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private float G14Snow(Camera cam) => (float)_light1d.GetType().GetMethod("SnowOf").Invoke(_light1d, new object[] { cam });

        /// <summary>A point inside one of a weather volume's enabled colliders (its centre, where the collider holds it).</summary>
        private static Vector3? G14Inside(WeatherTrigger t)
        {
            foreach (var c in t.GetComponentsInChildren<Collider>(false))
            {
                if (!c.enabled || c.bounds.size.sqrMagnitude < 1f) continue;
                var p = c.bounds.center;
                if ((c.ClosestPoint(p) - p).sqrMagnitude < 0.01f) return p;
            }
            return null;
        }

        private static float G14MeanDiff(float[] a, float[] b)
        {
            if (a == null || b == null || a.Length != b.Length || a.Length == 0) return float.NaN;
            double d = 0; for (int i = 0; i < a.Length; i++) d += Math.Abs(a[i] - b[i]);
            return (float)(d / a.Length);
        }

        private static float G14LogMean(float[] a)
        {
            if (a == null || a.Length == 0) return float.NaN;
            double s = 0; for (int i = 0; i < a.Length; i++) s += Math.Log(Math.Max(1e-4, a[i]));
            return (float)Math.Exp(s / a.Length);
        }

        private IEnumerator LightG14()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            var lightOn = ModConfig("Lighting", "Enabled");
            bool loaded = clouds != null && _light1d != null && lightOn != null && _light1d.GetType().GetMethod("SnowOf") != null;
            Check("light-g14: the mod is loaded with its lighting and the snow cover", loaded);
            if (!loaded) yield break;
            string lightWas = lightOn.GetSerializedValue();
            float ts0 = Time.timeScale;
            _restore.Add(() =>
            {
                Time.timeScale = ts0;
                LightSet("ForceSnow", -1f);
                LightSet("Physical", false); LightSet("Linear", false);
                lightOn.SetSerializedValue(lightWas);
                Force(clouds, null);
            });
            yield return ClearWeather();
            lightOn.SetSerializedValue("true");
            Force(clouds, G1Clear);
            bool winter = UnitySingleton<WeatherSystem>.InstanceExists && UnitySingleton<WeatherSystem>.Instance.GetDefaultRainingType() == WeatherRainingType.Snow;
            Info($"g14 the scene's default raining type: {(UnitySingleton<WeatherSystem>.InstanceExists ? UnitySingleton<WeatherSystem>.Instance.GetDefaultRainingType().ToString() : "no weather system")}");
            Camera Cam() => ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;

            // (1) The village at noon, the physical model on.
            var view = IslandSpots[0];
            yield return MoveTo(view.Stand);
            yield return Pin(view.Eye, view.Look);
            yield return SetTimeAndWait(90f);
            LightSet("Linear", true); LightSet("Physical", true);
            yield return Wait(5f);
            float village = G14Snow(Cam());
            Info($"g14 village: snow {village:0.###}");
            Check($"light-g14: the village's ground is {(winter ? "snow (1.2's default)" : "not snow (1.1)")}", winter ? village >= 0.99f : village >= 0f && village <= 0.01f, $"{village:0.###}");

            // (2) The weather volumes: the snow mountain's (snow) and the jungle's rain zone.
            var vols = UnityEngine.Object.FindObjectsOfType<WeatherTrigger>(true);
            foreach (var t in vols)
                Info($"g14 volume '{t.name}' type {t.GetWeatherRainingType()} inside {(G14Inside(t)?.ToString() ?? "none (no enabled collider)")}");
            var snowVol = vols.FirstOrDefault(t => t.GetWeatherRainingType() == WeatherRainingType.Snow);
            if (snowVol && G14Inside(snowVol) == null)
            {
                // Its colliders come on near it (light-g14 a found none from the village): go there first.
                yield return MoveTo(snowVol.transform.position);
                yield return Wait(2f);
                Info($"g14 the snow volume '{snowVol.name}' after the move: inside {(G14Inside(snowVol)?.ToString() ?? "none")}");
            }
            if (snowVol && G14Inside(snowVol) != null)
            {
                var p = G14Inside(snowVol).Value;
                yield return Pin(p, p + new Vector3(0f, -10f, -60f));
                yield return Wait(1f);
                float early = G14Snow(Cam());
                yield return Wait(4f);
                float late = G14Snow(Cam());
                Info($"g14 inside '{snowVol.name}' at {p}: snow after 1 s {early:0.###}, after 5 s {late:0.###}");
                Check("light-g14: inside a snow volume the ground is snow", late >= 0.99f, $"{late:0.###}");
                if (!winter) Check("light-g14: the snow eases in (1 s in: between 0.1 and 0.9)", early > 0.1f && early < 0.9f, $"{early:0.###}");
                yield return Wait(0.5f);
                yield return Shot("g14-snow-volume");
                if (!winter) yield return MoveTo(view.Stand);
            }
            else Skip("light-g14: inside a snow volume the ground is snow", "no snow volume with an enabled collider");
            if (winter)
            {
                var rainVol = vols.FirstOrDefault(t => t.GetWeatherRainingType() == WeatherRainingType.Rain);
                if (rainVol)
                {
                    yield return MoveTo(rainVol.transform.position);
                    yield return Wait(2f);
                    var p = G14Inside(rainVol);
                    Info($"g14 the rain zone '{rainVol.name}' after the move: inside {(p?.ToString() ?? "none")}");
                    if (p != null)
                    {
                        yield return Pin(p.Value, p.Value + new Vector3(0f, -10f, -60f));
                        yield return Wait(5f);
                        float rain = G14Snow(Cam());
                        Info($"g14 inside the rain zone: snow {rain:0.###}");
                        Check("light-g14: inside the jungle's rain zone the ground isn't snow", rain <= 0.01f, $"{rain:0.###}");
                    }
                    else Skip("light-g14: inside the jungle's rain zone the ground isn't snow", "the rain zone's collider stayed off");
                }
                else Skip("light-g14: inside the jungle's rain zone the ground isn't snow", "no rain volume");
                yield return MoveTo(view.Stand);
            }

            // (3) Forced cover at the village: off and on, the physical model off then on (the cars stand still).
            yield return Pin(view.Eye, view.Look);
            yield return Wait(3f);
            Time.timeScale = 0f;
            var lum = new System.Collections.Generic.Dictionary<string, float[]>();
            foreach (var phys in new[] { false, true })
            {
                LightSet("Physical", phys);
                foreach (var s in new[] { 0f, 1f })
                {
                    LightSet("ForceSnow", s);
                    yield return Wait(1f);
                    yield return G13Grab();
                    string k = $"{(phys ? "physical" : "today")}-snow{s:0}";
                    lum[k] = G13Lum(_g13Grab);
                    if (phys) yield return Shot($"g14-{k}");
                }
            }
            float todayDiff = G14MeanDiff(lum["today-snow0"], lum["today-snow1"]);
            float g0 = G14LogMean(lum["physical-snow0"]), g1 = G14LogMean(lum["physical-snow1"]);
            Info($"g14 village noon: today's model snow off/on mean difference {todayDiff:0.#####}; physical log-mean {g0:0.####} -> {g1:0.####} (x{g1 / g0:0.###})");
            Check("light-g14: on today's model the snow cover changes nothing (mean difference under 1/255)", todayDiff < 1f / 255f, $"{todayDiff:0.#####}");
            Check("light-g14: on the physical model snow brightens the frame (log-mean up over 2%)", g1 > g0 * 1.02f, $"x{g1 / g0:0.###}");
            Time.timeScale = ts0;
            LightSet("ForceSnow", -1f);
            if (_g13Grab) UnityEngine.Object.Destroy(_g13Grab);
            Unpin();
        }
    }
}
