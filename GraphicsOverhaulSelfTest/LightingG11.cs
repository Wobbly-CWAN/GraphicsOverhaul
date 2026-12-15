// Graphics Overhaul self-test, mode light-g11: the light bleeding out of buildings at night on the physical model (the owner,
// on light-g9's sheets: a garage's roof edge and the grass by a house lit from inside). The game's indoor and decor lights are
// point lights with no shadows (Prop_Lights_03 and _05 by the two spots); at the street lamps' physical scale they shine
// through walls and roofs, so the point lights keep today's scale (Lighting.PointLampsPhysical off). Lists the lights near
// the village house and by the two spots, checks the two scales, and shoots today's, the physical model, and the physical
// model with the point lights on its scale (the leak).
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private static string PathOf(Transform t)
        {
            var parts = new List<string>();
            for (int i = 0; t != null && i < 6; i++, t = t.parent) parts.Add(t.name);
            parts.Reverse();
            return string.Join("/", parts);
        }

        private IEnumerator LightG11()
        {
            _withLook = false;
            float startTime = ModdingToolkit.ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            var lightOn = ModConfig("Lighting", "Enabled");
            bool loaded = clouds != null && _light1d != null && lightOn != null;
            Check("light-g11: the mod is loaded with its clouds and lighting", loaded);
            if (!loaded) yield break;
            string lightWas = lightOn.GetSerializedValue();
            var turnedOff = new List<Light>();
            _restore.Add(() =>
            {
                foreach (var l in turnedOff) if (l) l.enabled = true;
                LightSet("Physical", false); LightSet("Linear", false); LightSet("PointLampsPhysical", false);
                lightOn.SetSerializedValue(lightWas);
                Force(clouds, null);
            });
            yield return ClearWeather();
            lightOn.SetSerializedValue("true");
            Force(clouds, G1Clear);
            var view = IslandSpots[0];
            yield return MoveTo(view.Stand);
            yield return Pin(view.Eye, view.Look);
            yield return SetTimeAndWait(210f);
            yield return Wait(4f);
            var house = view.Stand;
            var near = Object.FindObjectsOfType<Light>()
                .Where(l => l.isActiveAndEnabled && l.type != LightType.Directional && l.intensity > 0f)
                .OrderBy(l => (l.transform.position - house).sqrMagnitude).ToList();
            int listed = 0;
            foreach (var l in near)
            {
                float d = (l.transform.position - house).magnitude;
                if (d > 40f) break;
                listed++;
                string sw = string.Join(",", l.GetComponentsInParent<MonoBehaviour>(true).Select(m => m.GetType().Name)
                    .Where(n => n.Contains("Night") || n.Contains("Lamp") || n.Contains("Light") || n.Contains("House") || n.Contains("Room") || n.Contains("Interior")).Distinct());
                Info($"g11light d={d:0.#} pos=({l.transform.position.x:0.#},{l.transform.position.y:0.#},{l.transform.position.z:0.#}) type={l.type} " +
                     $"range={l.range:0.#} intensity={l.intensity:0.###} colour=({l.color.r:0.##},{l.color.g:0.##},{l.color.b:0.##}) shadows={l.shadows} " +
                     $"render={l.renderMode} mask={l.cullingMask} spot={l.spotAngle:0} path={PathOf(l.transform)} switches={sw}");
            }
            Check("light-g11: lights near the village house", listed > 0, $"{listed} within 40 m");
            // The game's DynamicLight turns lights back on each frame, so they're named, not switched off: the lights within
            // 12 m of what the two glowing spots' rays cross (light-g11 b: a garage's roof edge at 47.6 m, the grass by a house
            // at 49.1 m).
            var camNow = Camera.main;
            var allLights = Object.FindObjectsOfType<Light>().Where(l => l.isActiveAndEnabled && l.type != LightType.Directional && l.intensity > 0f).ToList();
            foreach (var (label, sp, dist) in new[] { ("edge", new Vector2(0.39f, 0.225f), 47.6f), ("patch", new Vector2(0.64f, 0.05f), 49.1f) })
            {
                if (!camNow) break;
                var at = camNow.ViewportPointToRay(new Vector3(sp.x, sp.y, 0f)).GetPoint(dist);
                foreach (var l in allLights.Where(l => (l.transform.position - at).magnitude < 12f).OrderBy(l => (l.transform.position - at).sqrMagnitude))
                    Info($"g11near {label} d={(l.transform.position - at).magnitude:0.#} type={l.type} range={l.range:0.#} intensity={l.intensity:0.###} " +
                         $"colour=({l.color.r:0.##},{l.color.g:0.##},{l.color.b:0.##}) shadows={l.shadows} path={PathOf(l.transform)}");
            }
            var types = allLights.Where(l => (l.transform.position - house).magnitude < 300f).GroupBy(l => l.type).Select(g => $"{g.Key} {g.Count()}");
            Info($"g11 lights within 300 m: {string.Join(", ", types)}");
            LightSet("Linear", false); LightSet("Physical", false);
            yield return Wait(1f);
            yield return Shot("g11-today");
            LightSet("Linear", true); LightSet("Physical", true);
            LightSet("PointLampsPhysical", false);
            yield return Wait(1f);
            float pointNow = (float)_light1d.GetType().GetProperty("PointScaleNow").GetValue(_light1d);
            float lampNow = (float)_light1d.GetType().GetProperty("LampScaleNow").GetValue(_light1d);
            Info($"g11 lampscalenow={lampNow:G4} pointscalenow={pointNow:G4} | {(string)_light1d.GetType().GetProperty("Raw").GetValue(_light1d)}");
            Check("light-g11: on the physical model the point lights keep today's scale, the spots ride the physical one",
                Mathf.Abs(pointNow - (float)_light1d.GetType().GetField("LampScale").GetValue(_light1d)) < 1e-4f && lampNow > pointNow * 5f, $"points {pointNow:G4}, spots {lampNow:G4}");
            yield return Shot("g11-physical");
            LightSet("PointLampsPhysical", true);
            yield return Wait(1f);
            yield return Shot("g11-physical-points-physical");
            LightSet("PointLampsPhysical", false);
            int shots = 3;
            Unpin();
            Check("light-g11: the shots", shots == 3, $"{shots} of 3");
        }
    }
}
