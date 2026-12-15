// Graphics Overhaul self-test, mode light-g13: shadows for the game's point lights (LampShadows.cs), the owner's fix for the
// light bleeding out of buildings at night (light-g11). On the village view at night, physical model on: the leak's two
// spots (a garage's roof edge, the grass by a house) with the setting Off (the lights at the game's brightness), with the
// shadows at each level (the nearest lights at their physical brightness, walls and roofs stopping them), and the leak
// itself (every point light physical, no shadows). Counts the bright pixels in the leak's crop, checks the shadowed count is
// the budget, and times the frame at each level (vsync off).
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private IEnumerator G13Frame(string label, System.Action<float> done, int frames = 240)
        {
            yield return Frames(30);
            var dts = new List<float>(frames);
            for (int i = 0; i < frames; i++) { yield return null; dts.Add(Time.unscaledDeltaTime * 1000f); }
            dts.Sort();
            Info($"g13timing {label}: median {dts[frames / 2]:0.00} ms, p90 {dts[frames * 9 / 10]:0.00} ms");
            done(dts[frames / 2]);
        }

        private Texture2D _g13Grab;
        private IEnumerator G13Grab()
        {
            yield return new WaitForEndOfFrame();
            if (_g13Grab) Object.Destroy(_g13Grab);
            _g13Grab = ScreenCapture.CaptureScreenshotAsTexture();
        }

        private static float[] G13Lum(Texture2D shot)
        {
            if (!shot) return null;
            var px = shot.GetPixels();
            var l = new float[px.Length];
            for (int i = 0; i < px.Length; i++) l[i] = 0.2126f * px[i].r + 0.7152f * px[i].g + 0.0722f * px[i].b;
            return l;
        }

        private IEnumerator LightG13()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            var lamp = ModField("_lampShadows");
            var lightOn = ModConfig("Lighting", "Enabled");
            var q = ModConfig("Lighting", "LampShadows");
            bool loaded = clouds != null && _light1d != null && lamp != null && lightOn != null && q != null;
            Check("light-g13: the mod is loaded with its lighting and the lamp shadows", loaded);
            if (!loaded) yield break;
            string lightWas = lightOn.GetSerializedValue(), qWas = q.GetSerializedValue();
            int vs0 = QualitySettings.vSyncCount, fps0 = Application.targetFrameRate;
            _restore.Add(() =>
            {
                QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0;
                LightSet("Physical", false); LightSet("Linear", false); LightSet("PointLampsPhysical", false);
                q.SetSerializedValue(qWas); lightOn.SetSerializedValue(lightWas);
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
            LightSet("Linear", true); LightSet("Physical", true); LightSet("PointLampsPhysical", false);
            float ts0 = Time.timeScale;
            _restore.Insert(0, () => Time.timeScale = ts0);
            Time.timeScale = 0f;   // the cars stand still, so the shots differ only by the lights
            int Count() => (int)lamp.GetType().GetProperty("LastCount").GetValue(lamp);
            var lums = new Dictionary<string, float[]>();
            int texW = 0, texH = 0;
            var times = new Dictionary<string, float>();
            int budgetOk = 0, budgets = 0;
            QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1;
            foreach (var level in new[] { "Off", "Low", "Medium", "High", "Ultra" })
            {
                q.SetSerializedValue(level);
                yield return Wait(1.5f);   // the fade (0.4 s) and the light list (1 s)
                int n = Count();
                int want = level == "Off" ? 0 : level == "Low" ? 2 : level == "Medium" ? 4 : level == "High" ? 8 : 16;
                Info($"g13 {level}: {n} lights shadowed (budget {want})");
                budgets++;
                if (level == "Off" ? n == 0 : n > 0 && n <= want) budgetOk++;
                yield return G13Frame(level, ms => times[level] = ms);
                QualitySettings.vSyncCount = vs0;
                yield return Wait(0.5f);
                yield return G13Grab();
                lums[level] = G13Lum(_g13Grab);
                if (_g13Grab) { texW = _g13Grab.width; texH = _g13Grab.height; }
                yield return Shot($"g13-shadows-{level.ToLowerInvariant()}");
                QualitySettings.vSyncCount = 0;
            }
            q.SetSerializedValue("Off");
            LightSet("PointLampsPhysical", true);
            QualitySettings.vSyncCount = vs0;
            yield return Wait(1f);
            yield return G13Grab();
            lums["leak"] = G13Lum(_g13Grab);
            yield return Shot("g13-leak");
            LightSet("PointLampsPhysical", false);
            // The leak's own pixels: in the frame's lower 40% (the texture's rows from the bottom), over 0.25 brighter with
            // every point light physical and unshadowed than with the setting off. Cars' lights move between shots, so the
            // shadows are judged there only: each level's mean no brighter than off's.
            var off = lums["Off"]; var lk = lums["leak"];
            var mask = new List<int>();
            if (off != null && lk != null && off.Length == lk.Length)
                for (int i = 0; i < (int)(0.4f * texH) * texW && i < off.Length; i++) if (lk[i] - off[i] > 0.25f) mask.Add(i);
            float Mean(float[] a) => a == null || mask.Count == 0 ? float.NaN : mask.Average(i => a[i]);
            var means = new[] { "Off", "Low", "Medium", "High", "Ultra", "leak" }.ToDictionary(n => n, n => Mean(lums.TryGetValue(n, out var a) ? a : null));
            Info($"g13 the leak's pixels ({mask.Count}): mean luminance {string.Join(", ", means.Select(kv => $"{kv.Key} {kv.Value:0.###}"))}");
            Info($"g13 frame time: {string.Join(", ", times.Select(kv => $"{kv.Key} {kv.Value:0.00} ms"))}");
            Check("light-g13: the shadowed count is within the setting's budget (0 when off)", budgetOk == budgets, $"{budgetOk} of {budgets}");
            Check("light-g13: the leak shows without shadows (the test sees it: over 1,000 pixels)", mask.Count > 1000, $"{mask.Count} pixels");
            Check("light-g13: with the shadows on, the leak's pixels are no brighter than with them off (within 0.02)",
                mask.Count > 0 && new[] { "Low", "Medium", "High", "Ultra" }.All(l => means[l] <= means["Off"] + 0.02f),
                string.Join(", ", means.Select(kv => $"{kv.Key} {kv.Value:0.###}")));
            if (_g13Grab) Object.Destroy(_g13Grab);
            Time.timeScale = ts0;
            Unpin();
        }
    }
}
