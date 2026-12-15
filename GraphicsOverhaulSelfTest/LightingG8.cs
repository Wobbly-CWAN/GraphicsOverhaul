// Graphics Overhaul self-test, mode light-g8: the street lamps' light at their pools' centres, for lighting step 5 (3) f
// (strategy.md). At night in the village, every LampPost's light: its type, colour, intensity, range and aim, the ground
// below it (a ray down), and the value the linear shader gives a white card there with the default falloff (mode 0):
// pow(colour x intensity, 2.2) x Unity's falloff 1 / (1 + 25 d^2 / r^2) x the spot's cone (1 straight below an aimed-down
// spot). The median over lamps 3 to 15 m up is the reference the physical model maps to a sourced pool centre (20 lux).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private IEnumerator LightG8()
        {
            _withLook = false;
            float startTime = ModdingToolkit.ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            yield return ClearWeather();
            yield return MoveTo(IslandSpots[0].Stand);
            yield return SetTimeAndWait(250f);
            yield return Wait(4f);   // the lamps fade in over 1 s
            var posts = UnityEngine.Object.FindObjectsOfType<LampPost>();
            Check("light-g8: lamp posts in the loaded world", posts.Length > 0, $"{posts.Length}");
            var lightF = typeof(LampPost).GetField("light", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var values = new List<float>();
            var center = IslandSpots[0].Stand;
            int n = 0, on = 0;
            foreach (var post in posts.OrderBy(p => (p.transform.position - center).sqrMagnitude))
            {
                var light = lightF?.GetValue(post) as Light ?? post.GetComponentInChildren<Light>(true);
                if (!light) continue;
                n++;
                if (!light.isActiveAndEnabled || light.intensity <= 0f) continue;
                on++;
                var origin = light.transform.position;
                float h = float.NaN;
                foreach (var hit in Physics.RaycastAll(origin, Vector3.down, 60f, ~0, QueryTriggerInteraction.Ignore).OrderBy(x => x.distance))
                {
                    if (hit.collider.transform.IsChildOf(post.transform)) continue;
                    h = hit.distance;
                    break;
                }
                var c = light.color * light.intensity;
                var lin = new Color(Mathf.Pow(Mathf.Max(0f, c.r), 2.2f), Mathf.Pow(Mathf.Max(0f, c.g), 2.2f), Mathf.Pow(Mathf.Max(0f, c.b), 2.2f));
                float lum = 0.2126f * lin.r + 0.7152f * lin.g + 0.0722f * lin.b;
                float aim = light.type == LightType.Spot ? Vector3.Angle(light.transform.forward, Vector3.down) : 0f;
                float cone = light.type == LightType.Spot ? (aim < light.spotAngle * 0.5f ? 1f : 0f) : 1f;
                float falloff = float.IsNaN(h) || h >= light.range ? 0f : 1f / (1f + 25f * h * h / (light.range * light.range));
                float v = lum * falloff * cone;
                if (h >= 3f && h <= 15f && cone > 0f) values.Add(v);
                if (on <= 40)
                    Info($"g8lamp d={(post.transform.position - center).magnitude:0} type={light.type} colour=({light.color.r:0.###},{light.color.g:0.###},{light.color.b:0.###}) " +
                         $"intensity={light.intensity:0.###} range={light.range:0.#} spot={light.spotAngle:0.#} aim={aim:0.#} shadows={light.shadows} h={h:0.##} " +
                         $"lum={lum:G4} falloff={falloff:0.###} value={v:G4}");
            }
            values.Sort();
            float median = values.Count > 0 ? values[values.Count / 2] : float.NaN;
            Info($"g8summary posts={posts.Length} lights={n} on={on} used={values.Count} median={median:G4} " +
                 $"p25={(values.Count > 0 ? values[values.Count / 4] : float.NaN):G4} p75={(values.Count > 0 ? values[values.Count * 3 / 4] : float.NaN):G4}");
            Check("light-g8: lit street lamps 3 to 15 m above the ground, with a pool value", values.Count >= 5, $"{values.Count} of {on} lit ({n} lights), median {median:G4}");
            yield return Shot("g8-night");

            // The emission census: every renderer within 200 m with an emissive material, grouped by material, with the shader's
            // first form (Linear.shader: em = -log(1 - pow(min(e / max(1, m), 0.98), 2.2)) x max(1, m), m the colour's largest part).
            var groups = new Dictionary<string, (int N, Color E, string Map, string Shader)>();
            foreach (var r in UnityEngine.Object.FindObjectsOfType<Renderer>())
            {
                if (!r.enabled || !r.gameObject.activeInHierarchy || (r.bounds.center - center).sqrMagnitude > 200f * 200f) continue;
                foreach (var m in r.sharedMaterials)
                {
                    if (!m || !m.HasProperty("_EmissionColor")) continue;
                    var e = m.GetColor("_EmissionColor");
                    if (e.maxColorComponent <= 0.001f || (m.globalIlluminationFlags & MaterialGlobalIlluminationFlags.EmissiveIsBlack) != 0 && !m.IsKeywordEnabled("_EMISSION")) continue;
                    var map = m.HasProperty("_EmissionMap") && m.GetTexture("_EmissionMap") ? m.GetTexture("_EmissionMap").name : "-";
                    groups.TryGetValue(m.name, out var g);
                    groups[m.name] = (g.N + 1, e, map, m.shader ? m.shader.name : "?");
                }
            }
            foreach (var kv in groups.OrderByDescending(k => k.Value.N).Take(40))
            {
                var e = kv.Value.E;
                float mm = Mathf.Max(1f, e.maxColorComponent);
                var c = e / mm;
                float lum = 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;
                float em = -Mathf.Log(1f - Mathf.Pow(Mathf.Min(lum, 0.98f), 2.2f)) * mm;
                Info($"g8emit material='{kv.Key}' renderers={kv.Value.N} emission=({e.r:0.###},{e.g:0.###},{e.b:0.###}) map={kv.Value.Map} shader={kv.Value.Shader} em={em:G4}");
            }
            Check("light-g8: emissive materials near the village", groups.Count > 0, $"{groups.Count} materials");
            // The night's own glows: what EnableAtNight and DayNightSwitch turn on, and the lamp posts' lit material.
            string Describe(Material m)
            {
                if (!m) return "null";
                string P(string n) => m.HasProperty(n) ? (m.GetColor(n) is Color c ? $"({c.r:0.###},{c.g:0.###},{c.b:0.###})" : "?") : "-";
                string T(string n) => m.HasProperty(n) && m.GetTexture(n) ? m.GetTexture(n).name : "-";
                return $"'{m.name}' shader={(m.shader ? m.shader.name : "?")} color={P("_Color")} emission={P("_EmissionColor")} keyword={m.IsKeywordEnabled("_EMISSION")} main={T("_MainTex")} emap={T("_EmissionMap")}";
            }
            var nightMats = new Dictionary<string, (int N, string Desc, string From)>();
            void Add(Renderer r, string from)
            {
                foreach (var m in r.sharedMaterials)
                {
                    if (!m) continue;
                    nightMats.TryGetValue(m.name, out var g);
                    nightMats[m.name] = (g.N + 1, Describe(m), from);
                }
            }
            foreach (var t in new[] { "EnableAtNight", "DayNightSwitch" })
            {
                var type = typeof(LampPost).Assembly.GetType(t);
                if (type == null) { Info($"g8night no type {t}"); continue; }
                foreach (var o in UnityEngine.Object.FindObjectsOfType(type))
                    foreach (var r in ((Component)o).GetComponentsInChildren<Renderer>(true)) Add(r, t);
            }
            var lightMatF = typeof(LampPost).GetField("lightMaterial", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            foreach (var post in posts)
                if (lightMatF?.GetValue(post) is Material lm) { nightMats.TryGetValue(lm.name, out var g); nightMats[lm.name] = (g.N + 1, Describe(lm), "LampPost.lightMaterial"); }
            foreach (var kv in nightMats.OrderByDescending(k => k.Value.N).Take(30))
                Info($"g8night from={kv.Value.From} renderers={kv.Value.N} {kv.Value.Desc}");

            // The night on the physical model with the lamps on lux (LampLux at LampRef), beside today's linear look.
            _light1d = ModField("_lighting");
            var lightOn = ModConfig("Lighting", "Enabled");
            _skyMode = SkyModeEntry();
            if (_light1d != null && lightOn != null && _skyMode != null)
            {
                string modeWas = _skyMode.GetSerializedValue(), lightWas = lightOn.GetSerializedValue();
                _restore.Add(() => { LightSet("Physical", false); LightSet("Linear", false); _skyMode.SetSerializedValue(modeWas); lightOn.SetSerializedValue(lightWas); });
                yield return SetMode("Overhaul");
                lightOn.SetSerializedValue("true");
                yield return Pin(IslandSpots[0].Eye, IslandSpots[0].Look);
                LightSet("Linear", true);
                LightSet("Physical", false);
                yield return Wait(2f);
                yield return Shot("g8-today-night");
                LightSet("Physical", true);
                yield return Wait(2f);
                float now = (float)_light1d.GetType().GetProperty("LampScaleNow").GetValue(_light1d);
                float kx = (float)_light1d.GetType().GetProperty("Kx").GetValue(_light1d);
                Info($"g8phys lampscalenow={now:G4} kx={kx:G4} | {(string)_light1d.GetType().GetProperty("Raw").GetValue(_light1d)}");
                float es = (float)_light1d.GetType().GetProperty("EmissionScaleNow").GetValue(_light1d);
                var lumF = _light1d.GetType().GetMethod("EmissionLum");
                float wl = (float)lumF.Invoke(null, new object[] { new Color(1.478f, 1.292f, 0.594f), 1f });
                Info($"g8emitnow scale={es:G4} window={wl:G4} windowx={wl * es:G4} headx={(float)lumF.Invoke(null, new object[] { new Color(7.655f, 8f, 2.165f), 1f }) * es:G4}");
                Check("light-g8: on the physical model a home window is WindowCd (6 cd/m2: x = Kx pi 6 / 6400)",
                    Mathf.Abs(wl - 2.439f) < 0.01f && Mathf.Abs(wl * es / (kx * Mathf.PI * 6f / 6400f) - 1f) < 0.02f, $"window {wl:G4} at scale 1, x {wl * es:G4} against {kx * Mathf.PI * 6f / 6400f:G4}");
                Check("light-g8: on the physical model the median lamp's pool centre is LampLux (its value x the scale = 20 lux in x)",
                    Mathf.Abs(0.0427f * now / (kx * 20f / 6400f) - 1f) < 0.02f, $"scale {now:G4}, Kx {kx:G4}");
                yield return Shot("g8-physical-night");
                Unpin();
            }
        }
    }
}
