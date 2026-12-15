// Graphics Overhaul self-test, mode wx-precip: the mod's rain and snow (Precip.cs; lighting 1f piece 3, widened by the
// owner: wind, wider, better particles). At the village: clear (nothing drawn), light rain or snow (drawn, the game's
// particles at rate 0, a light wind), the storm (the full amount, a storm's wind; in snow a blizzard: the fog closes in on
// the camera), indoors (nothing), the setting at Game (nothing drawn, the game's particles back). Frame time per level in
// the storm, starting at Low (a new shader: small first). Sheets: each weather at noon, the storm at night, three frames of
// the storm a tenth of a second apart; on 1.1 also the snow mountain in a storm (a blizzard in summer's snow area).
// The owner's "make sure particles don't appear indoors, and they still have the ground hit effect": the height map round
// the camera matches the scene's colliders, rain splashes on it, and indoors the frame is the same with the drops hidden
// (checked against the storm outside, where hiding them changes it).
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

        private (Vector4 Box, RenderTexture Map, int Splashes) PrecipHeight(Camera cam)
        {
            var t = _precip.GetType().GetMethod("HeightOf").Invoke(_precip, new object[] { cam });
            var tt = t.GetType();
            return ((Vector4)tt.GetField("Item1").GetValue(t), (RenderTexture)tt.GetField("Item2").GetValue(t), (int)tt.GetField("Item3").GetValue(t));
        }

        /// <summary>The height map's heights, read back (row-major, the map's resolution).</summary>
        private static float[] ReadMap(RenderTexture rt)
        {
            var was = RenderTexture.active;
            RenderTexture.active = rt;
            var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGBAFloat, false);
            tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            tex.Apply();
            RenderTexture.active = was;
            var px = tex.GetPixels();
            UnityEngine.Object.Destroy(tex);
            var h = new float[px.Length];
            for (int i = 0; i < px.Length; i++) h[i] = px[i].r - 20000f;
            return h;
        }

        private static float MapAt(float[] h, int res, Vector4 box, float x, float z)
        {
            int ix = Mathf.FloorToInt((x - box.x) / box.z * res), iz = Mathf.FloorToInt((z - box.y) / box.z * res);
            if (ix < 0 || iz < 0 || ix >= res || iz >= res) return float.NaN;
            return h[iz * res + ix];
        }

        /// <summary>The map against the colliders: on a grid round the camera, the highest collider straight down from high
        /// above and the map there. Returns (points compared, points within 0.75 m).</summary>
        private (int Count, int Close, string Worst) MapAgainstColliders(Camera cam)
        {
            var hm = PrecipHeight(cam);
            if (hm.Box.w < 0.5f || !hm.Map) return (0, 0, "no map");
            var h = ReadMap(hm.Map);
            int res = hm.Map.width, n = 0, close = 0;
            float worst = 0f; string worstAt = "";
            var c = cam.transform.position;
            for (int i = -3; i <= 3; i++)
                for (int j = -3; j <= 3; j++)
                {
                    float x = c.x + i * 3.1f, z = c.z + j * 3.1f;
                    if (!Physics.Raycast(new Vector3(x, c.y + 250f, z), Vector3.down, out var hit, 1000f, ~0, QueryTriggerInteraction.Ignore)) continue;
                    float m = MapAt(h, res, hm.Box, x, z);
                    if (float.IsNaN(m) || m < -1000f) continue;
                    n++;
                    float d = Mathf.Abs(m - hit.point.y);
                    if (d <= 0.75f) close++;
                    else if (d > worst) { worst = d; worstAt = $"({x:0},{z:0}) map {m:0.0} collider {hit.point.y:0.0} ({hit.collider.name})"; }
                }
            return (n, close, worstAt);
        }

        /// <summary>The share of pixels whose brightness changes by over 0.01 between the frame with the drops and without (time
        /// stopped, so nothing else moves: the museum's frames match to the pixel).</summary>
        /// <summary>The share of pixels that change with the drops hidden (time stopped). With maxDist, only pixels whose
        /// surface (a ray per 16-pixel cell) lies within maxDist m: what the camera's height map covers.</summary>
        private IEnumerator DropsShare(Action<float> done, float maxDist = 0f, string hideField = "HideDrops")
        {
            var hide = _precip.GetType().GetField(hideField);
            float ts = Time.timeScale;
            Time.timeScale = 0f;
            hide.SetValue(_precip, false);
            yield return null; yield return null;
            yield return G13Grab();
            var a = G13Lum(_g13Grab);
            hide.SetValue(_precip, true);
            yield return null; yield return null;
            yield return G13Grab();
            var b = G13Lum(_g13Grab);
            hide.SetValue(_precip, false);
            Time.timeScale = ts;
            int changed = 0, counted = 0;
            int w = _g13Grab ? _g13Grab.width : 0, h = _g13Grab ? _g13Grab.height : 0;
            bool[] near = null;
            int cw = 0;
            var cam = ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            if (maxDist > 0f && cam && w > 0)
            {
                cw = (w + 15) / 16;
                int ch = (h + 15) / 16;
                near = new bool[cw * ch];
                for (int cy = 0; cy < ch; cy++)
                    for (int cx = 0; cx < cw; cx++)
                    {
                        var ray = cam.ScreenPointToRay(new Vector3((cx * 16 + 8f) * cam.pixelWidth / w, (cy * 16 + 8f) * cam.pixelHeight / h, 0f));
                        near[cy * cw + cx] = Physics.Raycast(ray, out var hit, maxDist, ~0, QueryTriggerInteraction.Ignore);
                    }
            }
            for (int i = 0; i < a.Length && i < b.Length; i++)
            {
                if (near != null && !near[(i / w / 16) * cw + (i % w) / 16]) continue;
                counted++;
                if (Mathf.Abs(a[i] - b[i]) > 0.01f) changed++;
            }
            if (near != null) Info($"drops share: {counted} of {a.Length} pixels within {maxDist:0} m");
            done(counted > 0 ? (float)changed / counted : -1f);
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

        /// <summary>The rain's splashes seen close: 2 m over the street, looking down at it. A frame with the splashes on and one
        /// with them off (time stopped) must differ; then the frame time per level with and without them.</summary>
        private IEnumerator SplashClose(string tag, Camera cam, Vector3 eyeWas, Vector3 lookWas, Func<string, Action<float>, IEnumerator> frame)
        {
            var c = cam.transform.position;
            var fwd = cam.transform.forward; fwd.y = 0f;
            fwd = fwd.sqrMagnitude > 0.01f ? fwd.normalized : Vector3.forward;
            float gy = Physics.Raycast(c + Vector3.up * 5f, Vector3.down, out var gh, 60f, ~0, QueryTriggerInteraction.Ignore) ? gh.point.y : c.y - 1.7f;
            var eye = new Vector3(c.x, gy + 2f, c.z);
            yield return Pin(eye, eye + fwd * 2.5f + Vector3.down * 2f);
            yield return Wait(1f);
            var hideF = _precip.GetType().GetField("HideSplashes");
            hideF.SetValue(_precip, false);
            yield return Shot($"wxp-splash-{tag}-on");
            hideF.SetValue(_precip, true);
            yield return Wait(0.3f);
            yield return Shot($"wxp-splash-{tag}-off");
            hideF.SetValue(_precip, false);
            float share = -1f;
            yield return DropsShare(f => share = f, 0f, "HideSplashes");
            Info($"wx-precip splashes {tag}: {share:P3} of the pixels change with the splashes hidden; {PrecipHeight(cam).Splashes} slots");
            Check($"wx-precip: splashes {tag}: they show in the close view over the street (over 0.01% of the pixels change with them hidden)", share > 0.0001f, $"{share:P4}");
            var q = ModConfig("Weather", "Precipitation");
            var vs = QualitySettings.vSyncCount; var fps = Application.targetFrameRate;
            var rows = new List<string>();
            foreach (var level in new[] { "Low", "Medium", "High", "Ultra" })
            {
                q.SetSerializedValue(level);
                yield return Wait(1f);
                float on = 0f, off = 0f;
                QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1;
                hideF.SetValue(_precip, false);
                yield return frame($"splash {tag} {level} on", ms => on = ms);
                hideF.SetValue(_precip, true);
                yield return frame($"splash {tag} {level} off", ms => off = ms);
                hideF.SetValue(_precip, false);
                QualitySettings.vSyncCount = vs; Application.targetFrameRate = fps;
                rows.Add($"{level} {on:0.00} ms with, {off:0.00} ms without ({on - off:+0.00;-0.00} ms), {PrecipHeight(cam).Splashes} slots");
            }
            Info($"wx-precip splash frame time {tag}: {string.Join("; ", rows)}");
            q.SetSerializedValue("Medium");
            yield return Pin(eyeWas, lookWas);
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
            float target1 = (float)_precip.GetType().GetMethod("TargetOf").Invoke(_precip, new object[] { Cam() });
            var rates = GameParticleRates(Cam());
            Info($"wx-precip light: {PrecipText(Cam())}; the game's systems: {string.Join(", ", rates.Select(r => $"{r.Name} {r.Rate:0.#}"))}");
            // The amount follows the weather's intensity (0.35 at full light rain; the game ramps its intensity in slowly).
            Check($"wx-precip: light weather: {kindHere.ToLowerInvariant()} drawn, the amount following the weather (at most 0.35)", s1.Kind == kindHere && s1.Drops > 0 && target1 > 0f && target1 <= 0.351f && Mathf.Abs(s1.Amount - target1) < 0.05f, $"{PrecipText(Cam())}, heading for {target1:0.###}");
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
            // The height map and the splashes; outside in the storm, hiding the drops changes the frame (the indoor check's control).
            var mc = MapAgainstColliders(Cam());
            Info($"wx-precip the height map against the colliders: {mc.Close} of {mc.Count} within 0.75 m; worst {mc.Worst}");
            Check("wx-precip: storm: the height map matches the scene's colliders (at least 70% of a grid round the camera within 0.75 m)", mc.Count >= 20 && mc.Close >= 0.7f * mc.Count, $"{mc.Close} of {mc.Count}; worst {mc.Worst}");
            int splashes = PrecipHeight(Cam()).Splashes;
            if (winter) Check("wx-precip: blizzard: no splashes (snow settles)", splashes == 0, $"{splashes}");
            else Check("wx-precip: rain storm: the drops splash on the ground", splashes > 500, $"{splashes}");
            float outside = -1f;
            yield return DropsShare(f => outside = f);
            Info($"wx-precip storm outside: {outside:P2} of the pixels change with the drops hidden");
            Check("wx-precip: storm outside: the drops show (over 1% of the pixels change with them hidden)", outside > 0.01f, $"{outside:P2}");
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
            if (!winter)
            {
                q.SetSerializedValue("Medium");
                yield return SplashClose("noon", Cam(), view.Eye, view.Look, (label, done) => G13Frame(label, done));
            }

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
            if (!winter) yield return SplashClose("night", Cam(), view.Eye, view.Look, (label, done) => G13Frame(label, done));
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
                Info($"wx-precip indoors ({inside.Name}): {PrecipText(Cam())}, in an ambient area {ModCameras.All.FirstOrDefault(m => m.Camera == Cam())?.InAmbientTrigger}");
                var hm = PrecipHeight(Cam());
                if (hm.Box.w > 0.5f && hm.Map)
                {
                    var cp = Cam().transform.position;
                    float roof = MapAt(ReadMap(hm.Map), hm.Map.width, hm.Box, cp.x, cp.z);
                    Info($"wx-precip indoors: the map over the camera {roof:0.0} (camera at {cp.y:0.0})");
                    Check($"wx-precip: indoors ({inside.Name}): the height map has the roof over the camera", roof > cp.y + 1f, $"map {roof:0.0}, camera {cp.y:0.0}");
                }
                float inShare = -1f;
                // Only what the height map covers (run d: the museum's view shows the outdoor world through a gap below it, where
                // the wider far layer's rain is right to show).
                float reach = hm.Box.w > 0.5f ? 0.5f * hm.Box.z - 4f : 28f;
                yield return DropsShare(f => inShare = f, reach);
                Info($"wx-precip indoors: {inShare:P3} of the pixels within {reach:0} m change with the drops hidden");
                Check($"wx-precip: indoors ({inside.Name}) no drops show in front of what's within the map (under 0.1% of those pixels change with them hidden)", inShare >= 0f && inShare < 0.001f, $"{inShare:P3}");
                yield return Shot("wxp-indoors");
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
                        // Look the most open way (run c's fixed view faced a slope a few metres off): of 16 headings tilted
                        // 8 degrees down from 2 m up, the one whose ray runs furthest.
                        var eye = p.Value + Vector3.up * 2f;
                        Vector3 bestDir = new Vector3(0f, -0.25f, -1f).normalized; float bestRun = -1f;
                        for (int k = 0; k < 16; k++)
                        {
                            float yaw = k * 22.5f * Mathf.Deg2Rad;
                            var dir = Quaternion.AngleAxis(8f, Vector3.Cross(Vector3.up, new Vector3(Mathf.Sin(yaw), 0f, Mathf.Cos(yaw)))) * new Vector3(Mathf.Sin(yaw), 0f, Mathf.Cos(yaw));
                            float run = Physics.Raycast(eye, dir, out var hh, 200f, ~0, QueryTriggerInteraction.Ignore) ? hh.distance : 200f;
                            if (run > bestRun) { bestRun = run; bestDir = dir; }
                        }
                        Info($"wx-precip snow mountain view: {bestRun:0} m open");
                        yield return Pin(eye, eye + bestDir * 30f);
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
