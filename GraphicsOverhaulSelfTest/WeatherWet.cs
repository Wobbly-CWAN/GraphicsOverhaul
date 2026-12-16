// Graphics Overhaul self-test, mode wx-wet: ground wetness in rain (Wetness.cs, Wet.shader; the owner: "what really sells it
// is the ground wetness and ground hitting effect"). In the storm at the village, with the drops hidden so only the ground
// changes:
//   - the position the shader rebuilds from the depth against raycasts (its debug mask: frac of the world x and y), trying
//     both row orientations (which one the camera's targets use is checked, not assumed); the rest uses the one that matches;
//   - at a forced level of 1 against 0: the pass runs, the open ground darkens;
//   - in the museum (no ambient area: the map keeps its floor dry): no pixel changes;
//   - 1.1: the level rises in the rain storm and falls after; 1.2: the island's snow doesn't wet;
//   - frame time with and without. Sheets: dry and wet at noon, wet at dusk and at night (the lamps' highlights);
//   - dry (level 0): neither the wetness nor its reflections run, and the frame is the one with the setting off;
//   - a street with a lit lamp post at night (then at noon): dry, wet without reflections, wet with them (sheets); the
//     reflections brighten the road where the lamp's head mirrors; the frame time per reflection level (Off to Ultra);
//   - the same street from 0.45 m up, a grazing view, the camera creeping 1.5 cm a frame: the shimmer (the brightness's
//     second difference between frames, wet against dry; the owner: "this bump mapping at shallow angle looks terrible");
//   - a large slope (a mesh if one is found) in the storm and at noon after the rain: the share of it that shines brighter
//     than dry (the owner: "this shiny hill looks unrealistic").
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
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
                W.GetField("ForceCover").SetValue(wet, -1f);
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

            // (2) Forced 1 against 0: the pass runs, the open ground darkens. Where snow lies (1.2's island) the fresh snow's
            // pass owns the snowy pixels and the wetness leaves them alone by design (run wxwet-w3-1.2: 3.9% of the pixels
            // changed, the mean 0.401 to 0.395), so the fresh snow is off for this check.
            float dryMean = 0f, wetMean = 0f, changed = 0f;
            var snowOn = winter ? ModConfig("Weather", "FreshSnow") : null;
            string snowWas = snowOn?.GetSerializedValue();
            if (snowOn != null) { snowOn.SetSerializedValue("false"); _restore.Add(() => snowOn.SetSerializedValue(snowWas)); yield return Wait(0.5f); }
            yield return WetPair(f => { dryMean = f.Dry; wetMean = f.Wet; changed = f.Changed; }, Forced);
            if (snowOn != null) { snowOn.SetSerializedValue(snowWas); yield return Wait(0.5f); }
            Info($"wx-wet village: lower third mean {dryMean:0.###} dry, {wetMean:0.###} wet; {changed:P1} of the pixels change; running {Running()}{(snowOn != null ? " (fresh snow off for it)" : "")}");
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

            // (5) Dry changes nothing; (6) the street with a lamp: reflections, their cost, the shimmer at a grazing angle.
            yield return WetDry(wet, Cam, Forced);
            yield return WetStreet(wet, Cam, Forced);
            yield return Pin(view.Eye, view.Look);

            // (3) The museum: its floor is under the roof.
            var inside = InteriorSpots.FirstOrDefault();
            if (inside != null)
            {
                Unpin();
                yield return GoInside(inside);   // on its real floor (the stand is under it)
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
                // Up 0.1, or already near full and reaching it (run wxwet-w3-1.1 began at 0.93, still wet from the step before).
                Check("wx-wet: the rain storm wets (the level up 0.1 or more in 20 s, or from 0.9 up to full)", l1 - l0 >= 0.1f || (l0 >= 0.9f && l1 >= 0.99f), $"{l0:0.###} to {l1:0.###}");
                ws.ServerSetWeatherByIndex(clear, true);
                Force(clouds, null); Snap();
                yield return Until(() => PrecipState(Cam()).Amount < 0.01f, 60f);
                float d0 = Level();
                yield return Wait(10f);
                float d1 = Level();
                Info($"wx-wet drying: {d0:0.###} then {d1:0.###} 10 s later");
                Check("wx-wet: after the rain it dries (the level falls)", d1 < d0, $"{d0:0.###} to {d1:0.###}");
            }

            // (7) A large slope soaked: in the storm, then at noon after the rain.
            hide.SetValue(_precip, true);
            yield return WetSlope(wet, Cam, Forced, ws, storm, clear, () => { Force(clouds, null); Snap(); }, winter);
            Forced(-1f);
            Unpin();
        }

        /// <summary>The share of pixels whose brightness differs by more than by (-1 if the frames don't match).</summary>
        private static float WetChanged(float[] a, float[] b, float by)
        {
            if (a == null || b == null || a.Length != b.Length || a.Length == 0) return -1f;
            int n = 0;
            for (int i = 0; i < a.Length; i++) if (Mathf.Abs(a[i] - b[i]) > by) n++;
            return (float)n / a.Length;
        }

        /// <summary>A box's mean and 95th percentile brightness (x0..x1, y0..y1 in screen pixels from the bottom left).</summary>
        private static (float Mean, float P95) WetBox(float[] lum, int w, int h, int x0, int x1, int y0, int y1)
        {
            if (lum == null || w <= 0) return (-1f, -1f);
            var v = new List<float>();
            for (int y = Mathf.Max(0, y0); y <= Mathf.Min(h - 1, y1); y++)
                for (int x = Mathf.Max(0, x0); x <= Mathf.Min(w - 1, x1); x++) v.Add(lum[y * w + x]);
            if (v.Count == 0) return (-1f, -1f);
            v.Sort();
            return (v.Average(), v[v.Count * 95 / 100]);
        }

        /// <summary>One frame with time stopped (the rings and drips hold still): its brightness per pixel and size.</summary>
        private IEnumerator WetGrab(Action<float[], int, int> done)
        {
            float ts = Time.timeScale;
            Time.timeScale = 0f;
            yield return null; yield return null; yield return null;
            yield return G13Grab();
            Time.timeScale = ts;
            done(G13Lum(_g13Grab), _g13Grab ? _g13Grab.width : 0, _g13Grab ? _g13Grab.height : 0);
        }

        /// <summary>(5) At level 0 neither pass runs, and the frame matches the one with the Wetness setting off.</summary>
        private IEnumerator WetDry(object wet, Func<Camera> Cam, Action<float> forced)
        {
            var W = wet.GetType();
            var on = ModConfig("Weather", "Wetness");
            if (on == null) { Check("wx-wet: the Wetness setting exists", false); yield break; }
            string was = on.GetSerializedValue();
            forced(0f);
            float[] a = null, b = null;
            yield return WetGrab((l, w, h) => a = l);
            bool runs = (bool)W.GetMethod("RunningOn").Invoke(wet, new object[] { Cam() });
            bool refl = (bool)W.GetMethod("ReflectingOn").Invoke(wet, new object[] { Cam() });
            on.SetSerializedValue("false");
            yield return WetGrab((l, w, h) => b = l);
            on.SetSerializedValue(was);
            float ch = WetChanged(a, b, 0.02f);
            Info($"wx-wet dry: running {runs}, reflecting {refl}; {ch:P3} of the pixels differ from the setting off");
            Check("wx-wet: dry (level 0), neither the wetness nor its reflections run", !runs && !refl, $"running {runs}, reflecting {refl}");
            Check("wx-wet: dry, the frame is the one with the setting off (under 0.5% of the pixels differ by over 0.02)", ch >= 0f && ch < 0.005f, $"{ch:P3}");
        }

        /// <summary>A lit lamp post near the village and a flat open place dist m from it (the first of dists that fits, 16 ways
        /// round each post): the eye eyeUp over that place, the lamp's head, the ground under the post, where the head mirrors
        /// in the ground, and a point to look at that frames both. The mirror point has to be on flat ground at the post's
        /// height, open (no fence or kerb over it), seen from the eye and seeing the head, and the head and it within three
        /// quarters of a view vfov degrees tall. (Run wxwet-w3: the 18 m spot it found then had the mirror point behind a
        /// picket fence, at the screen's bottom edge, so the check's box saw the fence, not the road.)</summary>
        private static bool FindLampStreet(float eyeUp, float[] dists, float vfov, out Vector3 eye, out Vector3 head, out Vector3 foot,
                                           out Vector3 mirror, out Vector3 look)
        {
            eye = head = foot = mirror = look = default;
            var lightF = typeof(LampPost).GetField("light", BindingFlags.Instance | BindingFlags.NonPublic);
            var centre = IslandSpots[0].Stand;
            var posts = new List<(Vector3 Head, Vector3 Foot)>();
            foreach (var post in UnityEngine.Object.FindObjectsOfType<LampPost>().OrderBy(p => (p.transform.position - centre).sqrMagnitude).Take(40))
            {
                var light = lightF?.GetValue(post) as Light ?? post.GetComponentInChildren<Light>(true);
                if (!light || !light.isActiveAndEnabled || light.intensity <= 0f) continue;
                var h = light.transform.position;
                foreach (var hit in Physics.RaycastAll(h, Vector3.down, 60f, ~0, QueryTriggerInteraction.Ignore).OrderBy(x => x.distance))
                {
                    if (hit.collider.transform.IsChildOf(post.transform)) continue;
                    if (hit.normal.y > 0.95f) posts.Add((h, hit.point));
                    break;
                }
            }
            bool Flat(Vector3 at, float y, float within, out float gy)
            {
                gy = y;
                if (!Physics.Raycast(new Vector3(at.x, y + 4f, at.z), Vector3.down, out var g, 10f, ~0, QueryTriggerInteraction.Ignore)) return false;
                gy = g.point.y;
                return g.normal.y >= 0.95f && Mathf.Abs(g.point.y - y) <= within;
            }
            var lift = Vector3.up * 0.05f;
            foreach (float dist in dists)
                foreach (var (h, f) in posts)
                    for (int k = 0; k < 16; k++)
                    {
                        var dir = Quaternion.Euler(0f, 22.5f * k, 0f) * Vector3.forward;
                        var at = f + dir * dist;
                        if (!Flat(at, f.y, 0.5f, out float ey) || !Flat(Vector3.Lerp(at, f, 0.5f), f.y, 1f, out _)) continue;
                        var e = new Vector3(at.x, ey + eyeUp, at.z);
                        if (Physics.Linecast(e, h + (e - h).normalized * 0.6f, ~0, QueryTriggerInteraction.Ignore)) continue;   // the head in sight
                        // The mirror point on the post's ground plane, then on the ground found there.
                        var img = new Vector3(h.x, 2f * f.y - h.y, h.z);
                        var m = e + (e.y - f.y) / (e.y - img.y) * (img - e);
                        if (!Flat(m, f.y, 0.3f, out float my)) continue;
                        img.y = 2f * my - h.y;
                        m = e + (e.y - my) / (e.y - img.y) * (img - e);
                        if (!Flat(m, my, 0.1f, out _)) continue;
                        if (Physics.Linecast(e, m + lift, ~0, QueryTriggerInteraction.Ignore)) continue;   // the eye sees it
                        if (Physics.Linecast(m + lift, h + (m - h).normalized * 0.6f, ~0, QueryTriggerInteraction.Ignore)) continue;   // it sees the head
                        var dH = (h - e).normalized;
                        var dM = (m - e).normalized;
                        if (Vector3.Angle(dH, dM) > 0.75f * vfov) continue;
                        eye = e; head = h; foot = f; mirror = m;
                        look = e + (dH + dM).normalized * 10f;
                        return true;
                    }
            return false;
        }

        /// <summary>(6) The street with a lamp: at night dry, wet without and with the reflections (standing water over nearly
        /// all the flat ground, so the mirror point is water); the frame time per reflection level; the grazing view's
        /// shimmer; then noon.</summary>
        private IEnumerator WetStreet(object wet, Func<Camera> Cam, Action<float> forced)
        {
            var W = wet.GetType();
            var refl = ModConfig("Weather", "WetReflections");
            if (refl == null) { Check("wx-wet: the WetReflections setting exists", false); yield break; }
            string reflWas = refl.GetSerializedValue();
            _restore.Add(() => refl.SetSerializedValue(reflWas));
            yield return SetTimeAndWait(260f);
            yield return Wait(4f);   // the lamps fade in over 1 s
            var cam = Cam();
            if (!FindLampStreet(1.6f, new[] { 18f, 25f, 12f, 35f }, cam ? cam.fieldOfView : 60f, out var eye, out var head, out var foot, out var mirror, out var look))
            {
                Skip("wx-wet: the lamp mirrored in the wet road", "no lit lamp post with a flat open view near the village");
                yield return SetTimeAndWait(90f);
                yield break;
            }
            Info($"wx-wet street: the lamp's head {head}, the ground under it {foot}, the eye {eye}, the head's mirror point {mirror}");
            yield return Pin(eye, look);
            cam = Cam();
            var sp = cam ? cam.WorldToScreenPoint(mirror) : Vector3.zero;
            bool inView = cam && sp.z > 0f && sp.x > 0f && sp.y > 0f && sp.x < Screen.width && sp.y < Screen.height;

            string[] states = { "dry", "wet-noreflect", "wet" };
            var box = new (float Mean, float P95)[3];
            float[][] frames = new float[3][];
            for (int pass = 0; pass < 2; pass++)   // night, then noon
            {
                string when = pass == 0 ? "night" : "noon";
                W.GetField("ForceCover").SetValue(wet, 0.97f);
                for (int k = 0; k < 3; k++)
                {
                    forced(k == 0 ? 0f : 1f);
                    refl.SetSerializedValue(k == 2 ? "Medium" : "Off");
                    int gw = 0, gh = 0;
                    yield return WetGrab((l, w, h) => { frames[k] = l; gw = w; gh = h; });
                    int bx = Mathf.Max(6, gh / 60);
                    // The box round the mirror point, longer toward the camera (down the screen): the streak.
                    box[k] = inView ? WetBox(frames[k], gw, gh, (int)sp.x - bx, (int)sp.x + bx, (int)sp.y - 5 * bx, (int)sp.y + bx) : (-1f, -1f);
                    yield return Shot($"wxw-street-{when}-{states[k]}");
                }
                bool on = (bool)W.GetMethod("ReflectingOn").Invoke(wet, new object[] { Cam() });
                float ch = WetChanged(frames[1], frames[2], 0.02f);
                Info($"wx-wet street {when}: the mirror point at ({sp.x:0},{sp.y:0}) (in view {inView}); its box mean/p95 {box[0].Mean:0.###}/{box[0].P95:0.###} dry, " +
                     $"{box[1].Mean:0.###}/{box[1].P95:0.###} wet without reflections, {box[2].Mean:0.###}/{box[2].P95:0.###} with; reflecting {on}; {ch:P1} of the pixels change with them");
                if (pass == 0)
                {
                    Check("wx-wet: at night, wet, the reflections run", on);
                    if (inView) Check("wx-wet: the reflections show the lamp in the wet road (its mirror point's box, 95th percentile, up 0.03 or more)",
                                      box[2].P95 - box[1].P95 >= 0.03f, $"{box[1].P95:0.###} to {box[2].P95:0.###}");
                    else Skip("wx-wet: the lamp mirrored in the wet road", "the mirror point is out of view");

                    // The frame time per reflection level, wet (standing water nearly everywhere flat: the most pixels traced).
                    int vs0 = QualitySettings.vSyncCount, fps0 = Application.targetFrameRate;
                    QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1;
                    var ms = new Dictionary<string, float>();
                    string[] levels = { "Off", "Low", "Medium", "High", "Ultra" };
                    try
                    {
                        Info($"wx-wet timing: screen {Screen.width}x{Screen.height}");
                        forced(0f); refl.SetSerializedValue("Off");
                        yield return G13Frame("wx-wet street dry", x => ms["dry"] = x);
                        forced(1f);
                        foreach (var q in levels)
                        {
                            refl.SetSerializedValue(q);
                            yield return G13Frame($"wx-wet street wet, reflections {q}", x => ms[q] = x);
                        }
                    }
                    finally
                    {
                        QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0;
                    }
                    Info("wx-wet frame time at the street: dry " + ms["dry"].ToString("0.00") + " ms; wet " +
                         string.Join(", ", levels.Select(q => $"{q} {ms[q]:0.00} ms ({ms[q] - ms["Off"]:+0.00;-0.00})")));
                    Check("wx-wet: the reflections at Medium cost under 2 ms over Off (median frame time)", ms["Medium"] - ms["Off"] < 2f,
                          $"{ms["Medium"] - ms["Off"]:0.00} ms");

                    // The grazing view: 0.45 m over the road toward the lamp, creeping 1.5 cm a frame, with the cover as in rain
                    // (water and damp road side by side). Shimmer: the mean |second difference| of the lower half's brightness
                    // between frames (zero for smooth motion; sparkles that switch on and off raise it).
                    W.GetField("ForceCover").SetValue(wet, -1f);
                    refl.SetSerializedValue("Medium");
                    var flat = foot - eye; flat.y = 0f;
                    var dir = flat.normalized;
                    var low = eye + Vector3.down * (1.6f - 0.45f);
                    var far = low + dir * 30f; far.y = foot.y + 0.2f;
                    var shimmer = new float[2]; var sparkle = new float[2];
                    for (int k = 0; k < 2; k++)
                    {
                        forced(k == 0 ? 0f : 1f);
                        float ts = Time.timeScale;
                        Time.timeScale = 0f;
                        float[] p1 = null, p2 = null;
                        double sum = 0; long n = 0, hot = 0;
                        for (int i = 0; i < 16; i++)
                        {
                            var off = dir * (0.015f * i);
                            yield return Pin(low + off, far + off);
                            yield return G13Grab();
                            var L = G13Lum(_g13Grab);
                            int w = _g13Grab ? _g13Grab.width : 0, h = _g13Grab ? _g13Grab.height : 0;
                            if (L != null && p1 != null && p2 != null && L.Length == p1.Length && L.Length == p2.Length)
                                for (int j = 0; j < w * (h / 2); j++)   // GetPixels' row 0 is the bottom: the road
                                {
                                    float d2 = Mathf.Abs(L[j] - 2f * p1[j] + p2[j]);
                                    sum += d2; n++;
                                    if (d2 > 0.1f) hot++;
                                }
                            p2 = p1; p1 = L;
                        }
                        Time.timeScale = ts;
                        shimmer[k] = n > 0 ? (float)(sum / n) : -1f;
                        sparkle[k] = n > 0 ? (float)hot / n : -1f;
                        yield return Shot(k == 0 ? "wxw-grazing-night-dry" : "wxw-grazing-night-wet");
                    }
                    Info($"wx-wet grazing shimmer (the road's mean |second difference| while the camera creeps 1.5 cm a frame): dry {shimmer[0]:0.0000}, wet {shimmer[1]:0.0000}; " +
                         $"sparkling pixels (over 0.1) dry {sparkle[0]:P3}, wet {sparkle[1]:P3}");
                    Check("wx-wet: at a grazing angle the wet road doesn't shimmer (its second difference under 1.5x the dry road's plus 0.002)",
                          shimmer[0] >= 0f && shimmer[1] >= 0f && shimmer[1] <= 1.5f * shimmer[0] + 0.002f, $"dry {shimmer[0]:0.0000}, wet {shimmer[1]:0.0000}");
                    yield return Pin(eye, look);
                    yield return SetTimeAndWait(90f);
                }
            }
            W.GetField("ForceCover").SetValue(wet, -1f);
            refl.SetSerializedValue(reflWas);
            forced(1f);
        }

        /// <summary>A large slope near the village, the farm or the jungle (0.45 to 0.92 up, the same for 3 m round; a mesh
        /// preferred to the terrain): the point and its normal.</summary>
        private static bool FindSlope(Vector3 centre, out Vector3 at, out Vector3 normal, out string what)
        {
            at = normal = default; what = null;
            bool haveTerrain = false; Vector3 tAt = default, tN = default; string tWhat = null;
            for (int gx = -8; gx <= 8; gx++)
                for (int gz = -8; gz <= 8; gz++)
                {
                    var p = centre + new Vector3(gx * 10f, 0f, gz * 10f);
                    if (!Physics.Raycast(new Vector3(p.x, centre.y + 120f, p.z), Vector3.down, out var hit, 300f, ~0, QueryTriggerInteraction.Ignore)) continue;
                    if (hit.normal.y < 0.45f || hit.normal.y > 0.92f) continue;
                    int alike = 0;
                    foreach (var d in new[] { Vector3.right, Vector3.left, Vector3.forward, Vector3.back })
                    {
                        var q = hit.point + d * 3f;
                        if (Physics.Raycast(new Vector3(q.x, hit.point.y + 10f, q.z), Vector3.down, out var h2, 30f, ~0, QueryTriggerInteraction.Ignore)
                            && Vector3.Dot(h2.normal, hit.normal) > 0.9f && h2.collider == hit.collider) alike++;
                    }
                    if (alike < 4) continue;
                    bool terrain = hit.collider is TerrainCollider;
                    if (!terrain) { at = hit.point; normal = hit.normal; what = hit.collider.name; return true; }
                    if (!haveTerrain) { haveTerrain = true; tAt = hit.point; tN = hit.normal; tWhat = "terrain " + hit.collider.name; }
                }
            if (!haveTerrain) return false;
            at = tAt; normal = tN; what = tWhat;
            return true;
        }

        /// <summary>(7) A large slope, soaked: in the storm, then at noon in clear weather after the rain. The share of it
        /// (a box round it on screen) brighter wet than dry by over 0.02: the sheen's spread.</summary>
        private IEnumerator WetSlope(object wet, Func<Camera> Cam, Action<float> forced, WeatherSystem ws, int storm, int clear, Action settle, bool winter)
        {
            Vector3 at = default, n = default; string what = null; bool found = false;
            foreach (int s in new[] { 0, 5, 3 })   // the village, the farm, the jungle
            {
                if (s != 0) yield return MoveTo(IslandSpots[s].Stand);
                found = FindSlope(IslandSpots[s].Stand, out at, out n, out what);
                if (found) break;
            }
            if (!found) { Skip("wx-wet: a soaked slope's sheen", "no large slope found"); yield break; }
            var out_ = new Vector3(n.x, 0f, n.z).normalized;
            Vector3 eye = at + out_ * 25f + Vector3.up * 4f;
            if (Physics.Raycast(new Vector3(eye.x, eye.y + 50f, eye.z), Vector3.down, out var g, 100f, ~0, QueryTriggerInteraction.Ignore) && g.point.y > eye.y - 1.5f)
                eye.y = g.point.y + 2f;
            if (Physics.Linecast(eye, at + n * 0.3f, ~0, QueryTriggerInteraction.Ignore)) { eye = at + n * 12f; }   // something between: from closer, along the normal
            Info($"wx-wet slope: {what} at {at}, normal {n}, the eye {eye}");
            yield return Pin(eye, at);
            var cam = Cam();
            var sp = cam ? cam.WorldToScreenPoint(at) : Vector3.zero;
            for (int pass = 0; pass < 2; pass++)
            {
                string when = pass == 0 ? "storm" : "noon-after";
                if (pass == 0)
                {
                    ws.ServerSetWeatherByIndex(storm, true); settle();
                    yield return Until(() => PrecipState(Cam()).Amount > 0.5f, 60f);
                    yield return SetTimeAndWait(150f);
                }
                else
                {
                    ws.ServerSetWeatherByIndex(clear, true); settle();
                    yield return Until(() => PrecipState(Cam()).Amount < 0.01f, 60f);
                    yield return SetTimeAndWait(90f);
                    yield return Wait(4f);
                }
                float[] dry = null, wetL = null; int w = 0, h = 0;
                forced(0f);
                yield return WetGrab((l, gw, gh) => { dry = l; w = gw; h = gh; });
                yield return Shot($"wxw-slope-{when}-dry");
                forced(1f);
                yield return WetGrab((l, gw, gh) => wetL = l);
                yield return Shot($"wxw-slope-{when}-wet");
                int half = h / 6, cx = (int)sp.x, cy = (int)sp.y, cnt = 0, shine = 0;
                if (dry != null && wetL != null && dry.Length == wetL.Length)
                    for (int y = Mathf.Max(0, cy - half); y <= Mathf.Min(h - 1, cy + half); y++)
                        for (int x = Mathf.Max(0, cx - half); x <= Mathf.Min(w - 1, cx + half); x++)
                        {
                            int i = y * w + x;
                            cnt++;
                            if (wetL[i] > dry[i] + 0.02f) shine++;
                        }
                float share = cnt > 0 ? (float)shine / cnt : -1f;
                Info($"wx-wet slope {when}: {share:P1} of the box round it shines brighter wet than dry ({cnt} pixels){(winter && pass == 0 ? " (snow: no rain)" : "")}");
                if (pass == 1) Check("wx-wet: a soaked slope at noon after the rain mostly darkens (under 25% of it brighter wet than dry)", share >= 0f && share < 0.25f, $"{share:P1}");
            }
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
            // The others at most a quarter of the best (run wxwet-w3-1.2: 65% against 10%).
            Check("rows: the shader rebuilds world positions from the depth (the best orientation matches 60% of ground points within 6 cm of the raycasts, every other at most a quarter of that)",
                  best >= 0.6f && second <= 0.25f * best,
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
