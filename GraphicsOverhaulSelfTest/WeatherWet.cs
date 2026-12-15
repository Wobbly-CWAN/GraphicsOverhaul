// Graphics Overhaul self-test, mode wx-wet: ground wetness in rain (Wetness.cs, Wet.shader; the owner: "what really sells it
// is the ground wetness and ground hitting effect"). In the storm at the village, with the drops hidden so only the ground
// changes:
//   - the position the shader rebuilds from the depth against raycasts (its debug mask: frac of the world x and y), trying
//     both row orientations (which one the camera's targets use is checked, not assumed); the rest uses the one that matches;
//   - at a forced level of 1 against 0: the pass runs, the open ground darkens;
//   - in the museum (no ambient area: the map keeps its floor dry): no pixel changes;
//   - 1.1: the level rises in the rain storm and falls after; 1.2: the island's snow doesn't wet;
//   - frame time with and without. Sheets: dry and wet at noon, wet at dusk and at night (the lamps' highlights).
using System;
using System.Collections;
using System.Linq;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private IEnumerator WxWet()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var clouds = ModField("_clouds");
            _precip = ModField("_precip");
            var wet = ModField("_wet");
            bool loaded = clouds != null && _precip != null && wet != null && UnitySingleton<WeatherSystem>.InstanceExists;
            Check("wx-wet: the mod is loaded with its wetness, precipitation and a weather system", loaded);
            if (!loaded) yield break;
            var W = wet.GetType();
            var hide = _precip.GetType().GetField("HideDrops");
            var ws = UnitySingleton<WeatherSystem>.Instance;
            var all = ws.GetAllWeatherData() ?? new WeatherData[0];
            int was = Array.IndexOf(all, ws.GetCurrentWeatherData());
            _restore.Add(() =>
            {
                W.GetField("ForceLevel").SetValue(wet, -1f);
                W.GetField("Debug").SetValue(wet, false);
                hide.SetValue(_precip, false);
                Force(clouds, null);
                if (was >= 0 && UnitySingleton<WeatherSystem>.InstanceExists) UnitySingleton<WeatherSystem>.Instance.ServerSetWeatherByIndex(was, true);
            });
            int clear = Array.FindIndex(all, w => w?.data != null && w.data.fogEndDistance > 1000f && w.data.rainState == WeatherIntensity.None);
            int storm = Array.FindIndex(all, w => w?.data != null && w.data.bIsStorm);
            if (clear < 0 || storm < 0) { Check("wx-wet: clear and storm weathers exist", false); yield break; }
            bool winter = ws.GetDefaultRainingType() == WeatherRainingType.Snow;
            Camera Cam() => ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            void Snap() => clouds.GetType().GetMethod("Snap")?.Invoke(clouds, null);
            float Level() => (float)W.GetMethod("LevelOf").Invoke(wet, new object[] { Cam() });
            bool Running() => (bool)W.GetMethod("RunningOn").Invoke(wet, new object[] { Cam() });
            void Forced(float l) => W.GetField("ForceLevel").SetValue(wet, l);

            var view = IslandSpots[0];
            yield return MoveTo(view.Stand);
            yield return Pin(view.Eye, view.Look);
            yield return SetTimeAndWait(90f);
            ws.ServerSetWeatherByIndex(storm, true);
            Force(clouds, null); Snap();
            yield return Until(() => PrecipState(Cam()).Amount > 0.5f, 60f);
            yield return Wait(2f);
            hide.SetValue(_precip, true);

            // (1) The rebuilt position against raycasts, both row orientations (the snow uses the same).
            float bestRow = -1f;
            yield return FindRow0(wet, Cam, r => bestRow = r);

            // (2) Forced 1 against 0: the pass runs, the open ground darkens.
            float dryMean = 0f, wetMean = 0f, changed = 0f;
            yield return WetPair(f => { dryMean = f.Dry; wetMean = f.Wet; changed = f.Changed; }, Forced);
            Info($"wx-wet village: lower third mean {dryMean:0.###} dry, {wetMean:0.###} wet; {changed:P1} of the pixels change; running {Running()}");
            Check("wx-wet: forced wet, the pass runs", Running());
            Check("wx-wet: the open ground darkens (the lower third's mean down 5% or more)", dryMean > 0f && wetMean < 0.95f * dryMean, $"{dryMean:0.###} to {wetMean:0.###}");
            Forced(0f); yield return Wait(0.3f); yield return Shot("wxw-noon-dry");
            Forced(1f); yield return Wait(0.3f); yield return Shot("wxw-noon-wet");
            Forced(0.6f); yield return Wait(0.3f); yield return Shot("wxw-noon-damp");
            float tDry = 0f, tWet = 0f;
            Forced(0f); yield return G13Frame("wx-wet dry", t => tDry = t);
            Forced(1f); yield return G13Frame("wx-wet wet", t => tWet = t);
            Info($"wx-wet frame time: dry {tDry:0.00} ms, wet {tWet:0.00} ms");
            yield return SetTimeAndWait(176f); yield return Wait(2f);
            yield return Shot("wxw-dusk-wet");
            yield return SetTimeAndWait(270f); yield return Wait(2f);
            yield return Shot("wxw-night-wet");
            Forced(0f); yield return Wait(0.3f); yield return Shot("wxw-night-dry");
            yield return SetTimeAndWait(90f);

            // (3) The museum: its floor is under the roof.
            var inside = InteriorSpots.FirstOrDefault();
            if (inside != null)
            {
                Unpin();
                var stand = inside.Stand;
                if (Physics.Raycast(inside.Eye, Vector3.down, out var floor, 30f, ~0, QueryTriggerInteraction.Ignore)) stand = floor.point;
                yield return MoveTo(stand, ground: false);
                yield return Pin(inside.Eye, inside.Look);
                Forced(1f);
                yield return Wait(3f);
                bool runsIn = Running();
                yield return WetPair(f => changed = f.Changed, Forced);
                Info($"wx-wet indoors ({inside.Name}): running {runsIn}, {changed:P3} of the pixels change");
                if (runsIn) Check($"wx-wet: indoors ({inside.Name}) nothing wets (under 0.2% of the pixels change)", changed < 0.002f, $"{changed:P3}");
                else Skip($"wx-wet: indoors ({inside.Name}) nothing wets", "the pass doesn't run here (the game's ambient)");
                Forced(1f); yield return Wait(0.3f); yield return Shot("wxw-indoors-wet");
                Unpin();
                yield return MoveTo(view.Stand);
                yield return Pin(view.Eye, view.Look);
            }

            // (4) The level by itself: rises in rain, falls after; snow doesn't wet.
            Forced(-1f);
            hide.SetValue(_precip, false);
            float l0 = Level();
            yield return Wait(20f);
            float l1 = Level();
            Info($"wx-wet the storm's level: {l0:0.###} then {l1:0.###} 20 s later ({(winter ? "snow" : "rain")})");
            if (winter) Check("wx-wet: the island's snow doesn't wet", l1 < 0.01f, $"{l1:0.###}");
            else
            {
                Check("wx-wet: the rain storm wets (the level up 0.1 or more in 20 s)", l1 - l0 >= 0.1f, $"{l0:0.###} to {l1:0.###}");
                ws.ServerSetWeatherByIndex(clear, true);
                Force(clouds, null); Snap();
                yield return Until(() => PrecipState(Cam()).Amount < 0.01f, 60f);
                float d0 = Level();
                yield return Wait(10f);
                float d1 = Level();
                Info($"wx-wet drying: {d0:0.###} then {d1:0.###} 10 s later");
                Check("wx-wet: after the rain it dries (the level falls)", d1 < d0, $"{d0:0.###} to {d1:0.###}");
            }
            Unpin();
        }

        /// <summary>The wetness's debug mask (frac of the world x and y as the shader rebuilds them) against raycasts, for both
        /// row orientations and both readbacks; checks the best and sets the wetness's Row0Up to it.</summary>
        private IEnumerator FindRow0(object wet, Func<Camera> Cam, Action<float> done)
        {
            var W = wet.GetType();
            bool Running() => (bool)W.GetMethod("RunningOn").Invoke(wet, new object[] { Cam() });
            W.GetField("Debug").SetValue(wet, true);
            float best = -1f, bestRow = -1f, second = 0f; bool bestFlip = false;
            foreach (float row in new[] { -1f, 1f })
            {
                W.GetField("Row0Up").SetValue(wet, row);
                yield return null; yield return null; yield return null;
                var mask = (RenderTexture)W.GetMethod("MaskOf").Invoke(wet, new object[] { Cam() });
                if (!mask) { Info($"rows: no mask (running {Running()})"); continue; }
                var px = ReadRgba(mask);
                foreach (bool flip in new[] { false, true })
                {
                    var r = Reconstruct(Cam(), px, mask.width, mask.height, flip);
                    Info($"rows: rebuilt position, row 0 {(row > 0 ? "top" : "bottom")}, readback {(flip ? "flipped" : "direct")}: {r.Close} of {r.Count} within 6 cm ({r.Worst})");
                    float share = r.Count > 0 ? (float)r.Close / r.Count : 0f;
                    if (r.Count >= 12 && share > best) { second = Mathf.Max(second, best); best = share; bestRow = row; bestFlip = flip; }
                    else second = Mathf.Max(second, share);
                }
            }
            W.GetField("Debug").SetValue(wet, false);
            // The drawn surface can sit a few cm off the collider (1.2's snow on the terrain: run wxwet-a, 69% against 88% on 1.1):
            // one orientation matching most points and the others almost none is the evidence.
            Check("rows: the shader rebuilds world positions from the depth (the best orientation matches 60% of ground points within 6 cm of the raycasts, every other under 10%)",
                  best >= 0.6f && second < 0.1f,
                  $"best {best:P0} with row 0 {(bestRow > 0 ? "top" : "bottom")}, readback {(bestFlip ? "flipped" : "direct")}; next {second:P0}");
            W.GetField("Row0Up").SetValue(wet, bestRow);
            Info($"rows: Row0Up {bestRow}");
            done(bestRow);
        }

        /// <summary>Frames at forced levels 0 and 1 (time stopped): the lower third's mean brightness each, and the share of
        /// pixels changing by over 0.03.</summary>
        private IEnumerator WetPair(Action<(float Dry, float Wet, float Changed)> done, Action<float> forced)
        {
            float ts = Time.timeScale;
            Time.timeScale = 0f;
            forced(0f);
            yield return null; yield return null;
            yield return G13Grab();
            var a = G13Lum(_g13Grab);
            int w = _g13Grab ? _g13Grab.width : 0, h = _g13Grab ? _g13Grab.height : 0;
            forced(1f);
            yield return null; yield return null;
            yield return G13Grab();
            var b = G13Lum(_g13Grab);
            Time.timeScale = ts;
            if (a == null || b == null || a.Length != b.Length || w == 0) { done((0f, 0f, -1f)); yield break; }
            double sa = 0, sb = 0; int n = 0, ch = 0;
            for (int i = 0; i < a.Length; i++)
            {
                if (Mathf.Abs(a[i] - b[i]) > 0.03f) ch++;
                if (i / w < h / 3) { sa += a[i]; sb += b[i]; n++; }   // GetPixels' row 0 is the bottom
            }
            done(((float)(sa / Math.Max(1, n)), (float)(sb / Math.Max(1, n)), (float)ch / a.Length));
        }

        private static Color[] ReadRgba(RenderTexture rt)
        {
            var was = RenderTexture.active;
            RenderTexture.active = rt;
            var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGBA32, false, true);
            tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            tex.Apply();
            RenderTexture.active = was;
            var px = tex.GetPixels();
            UnityEngine.Object.Destroy(tex);
            return px;
        }

        /// <summary>The debug mask (b frac x, a frac y) against raycasts through a grid of the lower half of the view.</summary>
        private static (int Count, int Close, string Worst) Reconstruct(Camera cam, Color[] px, int w, int h, bool flip)
        {
            int n = 0, close = 0; float worst = 0f; string worstAt = "";
            for (int i = 1; i <= 8; i++)
                for (int j = 1; j <= 6; j++)
                {
                    int x = i * w / 9, y = j * h / 14;   // screen pixels from the bottom left, the lower 43%
                    var ray = cam.ScreenPointToRay(new Vector3(x + 0.5f, y + 0.5f, 0f));
                    if (!Physics.Raycast(ray, out var hit, 300f, ~0, QueryTriggerInteraction.Ignore)) continue;
                    int row = flip ? h - 1 - y : y;
                    var c = px[row * w + x];
                    if (c.a < 1e-3f && c.b < 1e-3f && c.r > 0.99f) continue;   // the background's (1, 0, 0, 0)
                    n++;
                    float dx = Mathf.Abs(c.b - Frac(hit.point.x)), dy = Mathf.Abs(c.a - Frac(hit.point.y));
                    dx = Mathf.Min(dx, 1f - dx); dy = Mathf.Min(dy, 1f - dy);
                    float d = Mathf.Max(dx, dy);
                    if (d <= 0.06f) close++;
                    else if (d > worst) { worst = d; worstAt = $"({x},{y}) {hit.collider.name} at {hit.point}"; }
                }
            return (n, close, worstAt);
        }

        private static float Frac(float v) => v - Mathf.Floor(v);
    }
}
