// Graphics Overhaul self-test, mode wx-splash: the rain's impacts rise off the ground and throw secondary droplets (F7; the
// owner: "make the splash effect more realistic. IRL, it splashes upwards too emitting secondary smaller particles";
// Precip.cs's splash knobs, Precip.shader's pass 1, 2176d33). Forced heavy rain with no wind at noon, precipitation at Ultra
// (12 crown sheets, up to 8 droplets an impact), on a flat stretch of open ground where the game says rain falls (in a
// winter build the game's default kind is set to rain for the mode). The camera 3.5 cm over the ground, looking along it;
// time stopped at six moments. Each part of an impact alone (the others' lifetimes set to nothing: the ripple, the crown,
// the droplets) against the same frame with the splashes hidden. A changed pixel whose ray points above the ground's plane
// sees something higher than the eye: the ripple (2 cm up) shows none there (the control), the crown (up to 5.7 cm) and the
// droplets (up to about 11 cm) must. The droplets, counted as blobs, outnumber the crowns, and rise higher.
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
        private sealed class SpPart { public string Name; public int Changed, Above, Blobs, AboveBlobs; public readonly List<float> Elev = new List<float>(); }

        private IEnumerator WxSplash()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var clouds = ModField("_clouds");
            _precip = ModField("_precip");
            var state = ModField("_state");
            var q = ModConfig("Weather", "Precipitation");
            bool loaded = clouds != null && _precip != null && state != null && q != null && UnitySingleton<WeatherSystem>.InstanceExists
                          && _precip.GetType().GetField("CrownLife") != null && _precip.GetType().GetField("DropSpeedMax") != null;
            Check("wx-splash: the mod is loaded with its precipitation and the splash knobs, and a weather system", loaded);
            if (!loaded) yield break;
            var PT = _precip.GetType();
            string[] knobs = { "ForceKind", "ForceAmount", "ForceStorm", "ForceWind", "HideSplashes", "CrownLife", "RippleLife", "DropSpeedMin", "DropSpeedMax" };
            var was = knobs.ToDictionary(k => k, k => PT.GetField(k).GetValue(_precip));
            void Set(string f, object v) => PT.GetField(f).SetValue(_precip, v);
            var ws = UnitySingleton<WeatherSystem>.Instance;
            var all = ws.GetAllWeatherData() ?? new WeatherData[0];
            int wasW = Array.IndexOf(all, ws.GetCurrentWeatherData());
            string qWas = q.GetSerializedValue();
            float ts0 = Time.timeScale;
            var kindField = HarmonyLib.AccessTools.Field(typeof(WeatherSystem), "defaultRainingType");
            object kindWas = kindField?.GetValue(ws);
            _restore.Add(() =>
            {
                Time.timeScale = ts0;
                foreach (var kv in was) Set(kv.Key, kv.Value);
                q.SetSerializedValue(qWas);
                Force(clouds, null);
                if (UnitySingleton<WeatherSystem>.InstanceExists)
                {
                    if (kindField != null && kindWas != null) kindField.SetValue(UnitySingleton<WeatherSystem>.Instance, kindWas);
                    if (wasW >= 0) UnitySingleton<WeatherSystem>.Instance.ServerSetWeatherByIndex(wasW, true);
                }
            });
            int storm = Array.FindIndex(all, w => w?.data != null && w.data.bIsStorm);
            if (storm >= 0) ws.ServerSetWeatherByIndex(storm, true);
            // Splashes only draw where the kind field says rain (the game's default kind and its weather volumes); a winter
            // build snows by default, so the default is set to rain for this mode (put back after).
            if (ws.GetDefaultRainingType() == WeatherRainingType.Snow)
            {
                if (kindField != null) { kindField.SetValue(ws, WeatherRainingType.Rain); Info("wx-splash: the game's default kind set from snow to rain for the mode"); }
                else Info("wx-splash: a winter build, and the default kind can't be set: looking for a rain zone");
            }
            q.SetSerializedValue("Ultra");
            Set("ForceKind", "rain"); Set("ForceAmount", 1f); Set("ForceStorm", 0f); Set("ForceWind", 0f);
            yield return SetTimeAndWait(90f);
            Camera Cam() => G1Cam();
            var kindAt = state.GetType().GetMethod("KindAt");

            // A flat stretch under open sky where rain falls.
            var stands = new[] { IslandSpots[1].Stand, IslandSpots[2].Stand, IslandSpots[3].Stand, IslandSpots[6].Stand, IslandSpots[5].Stand };
            Vector3 p = default, n = Vector3.up, dir = Vector3.forward; bool found = false;
            foreach (var s in stands)
            {
                yield return MoveTo(s);
                yield return Wait(1f);
                if (!SpFlat(s, out p, out n, out dir)) { Info($"wx-splash: no flat open stretch near ({s.x:0},{s.z:0})"); continue; }
                string kind = kindAt?.Invoke(state, new object[] { p })?.ToString() ?? "?";
                Info($"wx-splash: flat stretch at {p} (normal {n}, heading {dir}), the game's kind there {kind}");
                if (kind != "Rain") continue;
                found = true;
                break;
            }
            if (!found) { Skip("wx-splash", "no flat open stretch where rain falls near the stands"); yield break; }
            yield return MoveTo(p - dir * 3f);   // the player behind the camera
            // 3.5 cm up: the ripple (2 cm up, on the height map's surface, which may sit a centimetre off the colliders')
            // stays under the eye; crowns peak at 4 to 5.7 cm, droplets up to about 11 cm.
            var eye = p + n * 0.035f;
            var along = Vector3.ProjectOnPlane(dir, n).normalized;
            yield return Pin(eye, eye + along * 10f);
            yield return Wait(4f);   // the amount eases in, the height map fills
            var cam = Cam();
            var hp = PrecipHeight(cam);
            Info($"wx-splash: {PrecipText(cam)}; {StatsText(cam)}; {hp.Splashes} impact slots; crown sheets {PT.GetMethod("CrownSheets")?.Invoke(null, new object[] { Enum.Parse(PT.Assembly.GetType("GraphicsOverhaul.PrecipQuality"), "Ultra") })}, " +
                 $"droplets up to {PT.GetMethod("MaxDroplets")?.Invoke(null, new object[] { Enum.Parse(PT.Assembly.GetType("GraphicsOverhaul.PrecipQuality"), "Ultra") })}");
            Check("wx-splash: impacts are drawn here (forced heavy rain on flat ground)", hp.Splashes > 100, $"{hp.Splashes} slots");
            if (hp.Splashes <= 100) yield break;
            yield return Shot("wxs-low-all");

            // The parts: each alone, the others' lives set to nothing (a = age / life >= 1 draws nothing; a droplet's flight
            // 2 v sin(el) / g is 0 at speed 0).
            float crownLife = (float)was["CrownLife"], rippleLife = (float)was["RippleLife"], dMin = (float)was["DropSpeedMin"], dMax = (float)was["DropSpeedMax"];
            var parts = new (string Name, float Crown, float Ripple, float DMin, float DMax)[]
            {
                ("all", crownLife, rippleLife, dMin, dMax),
                ("ripple", 1e-6f, rippleLife, 0f, 0f),
                ("crown", crownLife, 1e-6f, 0f, 0f),
                ("droplets", 1e-6f, 1e-6f, dMin, dMax),
            };
            var res = parts.ToDictionary(x => x.Name, x => new SpPart { Name = x.Name });
            for (int m = 0; m < 6; m++)
            {
                Time.timeScale = ts0;
                yield return Wait(0.137f);
                Time.timeScale = 0f;   // the splashes hash _Time: frozen, every part's frame is the same moment
                foreach (var part in parts)
                {
                    Set("CrownLife", part.Crown); Set("RippleLife", part.Ripple); Set("DropSpeedMin", part.DMin); Set("DropSpeedMax", part.DMax);
                    Set("HideSplashes", false);
                    yield return Frames(2);
                    yield return G13Grab();
                    var on = G13Lum(_g13Grab);
                    if (m == 0) yield return Shot($"wxs-low-{part.Name}");
                    Set("HideSplashes", true);
                    yield return Frames(2);
                    yield return G13Grab();
                    var off = G13Lum(_g13Grab);
                    Set("HideSplashes", false);
                    SpDiff(cam, on, off, _g13Grab.width, _g13Grab.height, n, res[part.Name]);
                }
            }
            Time.timeScale = ts0;
            Set("CrownLife", crownLife); Set("RippleLife", rippleLife); Set("DropSpeedMin", dMin); Set("DropSpeedMax", dMax);
            // A picture for the eye: 0.6 m up, looking down along the street.
            yield return Pin(p + n * 0.6f, p + n * 0.6f + along * 4f - n * 1.2f);
            yield return Wait(1f);
            yield return Shot("wxs-high-all");

            string T(SpPart s)
            {
                var e = s.Elev.OrderBy(x => x).ToList();
                return $"{s.Name}: {s.Changed} pixels changed ({s.Blobs} blobs), {s.Above} above the ground's plane ({s.AboveBlobs} blobs), elevation " +
                       (e.Count == 0 ? "-" : $"median {e[e.Count / 2]:0.00} deg, p95 {e[e.Count * 95 / 100]:0.00} deg, top {e[e.Count - 1]:0.00} deg");
            }
            Info("wx-splash parts over 6 moments: " + string.Join("; ", res.Values.Select(T)));
            var rip = res["ripple"]; var crown = res["crown"]; var drops = res["droplets"];
            float P95(SpPart s) { var e = s.Elev.OrderBy(x => x).ToList(); return e.Count == 0 ? float.NaN : e[e.Count * 95 / 100]; }
            // The control: the ripple lies 2 cm up, under the eye at 3.5 cm, so above the plane it shows nothing but stray pixels
            // where a ring's soft edge meets the horizon (2% of its pixels, or 20).
            bool control = rip.Changed > 0 && rip.Above <= Mathf.Max(20, rip.Changed / 50);
            Check("wx-splash: the control: the ripple (2 cm up) shows nothing above the eye's plane", control, T(rip));
            if (!control) { Skip("wx-splash: the crown and the droplets rise above the ground", "the control failed: this view can't tell"); yield break; }
            // At Ultra about 100 crowns stand in the view's first 10 m at any moment; a crown 3 m off is 5 pixels tall above
            // the eye. 30 pixels over six moments is a crown or two, the least that says they rise.
            Check("wx-splash: the crown rises above the ground (30 pixels or more above the plane over six moments)", crown.Above >= 30, T(crown));
            Check("wx-splash: secondary droplets fly up off the ground (30 pixels or more above the plane over six moments)", drops.Above >= 30, T(drops));
            // Each impact throws 3 to 8 droplets that fly 0.08 to 0.3 s, against one crown of 0.12 s: about 3 to 5 droplets a
            // crown on screen; 1.5 x allows for blobs that merge and droplets too faint to see.
            Check("wx-splash: the droplets are many and small (1.5 times as many blobs as the crowns)", drops.Blobs >= 1.5f * crown.Blobs && crown.Blobs > 0,
                  $"{drops.Blobs} droplet blobs, {crown.Blobs} crown blobs");
            Check("wx-splash: the droplets rise higher than the crown (their 95th percentile elevation above the crown's)",
                  !float.IsNaN(P95(drops)) && !float.IsNaN(P95(crown)) && P95(drops) > P95(crown), $"droplets {P95(drops):0.00} deg, crown {P95(crown):0.00} deg");
            Unpin();
        }

        /// <summary>A flat stretch near a stand: ground under open sky whose heights along a heading (-1 to 12 m) and 0.5 m
        /// either side lie within 1.5 cm of a plane, with nothing in the way 10 cm up for 12 m.</summary>
        private static bool SpFlat(Vector3 around, out Vector3 p, out Vector3 n, out Vector3 dir)
        {
            p = around; n = Vector3.up; dir = Vector3.forward;
            const int mask = ~((1 << 2) | (1 << 5));
            float H(Vector3 q) => Physics.Raycast(new Vector3(q.x, around.y + 40f, q.z), Vector3.down, out var h, 120f, mask, QueryTriggerInteraction.Ignore) ? h.point.y : float.NaN;
            foreach (float r in new[] { 0f, 3f, 6f, 9f, 12f })
                for (int a = 0; a < (r == 0f ? 1 : 8); a++)
                {
                    float ang = a * 45f * Mathf.Deg2Rad;
                    var c = around + new Vector3(Mathf.Sin(ang), 0f, Mathf.Cos(ang)) * r;
                    float gy = H(c);
                    if (float.IsNaN(gy)) continue;
                    var g = new Vector3(c.x, gy, c.z);
                    if (Physics.Raycast(g + Vector3.up * 0.2f, Vector3.up, 100f, mask, QueryTriggerInteraction.Ignore)) continue;
                    for (int k = 0; k < 8; k++)
                    {
                        float hk = k * 45f * Mathf.Deg2Rad;
                        var d = new Vector3(Mathf.Sin(hk), 0f, Mathf.Cos(hk));
                        var side = new Vector3(d.z, 0f, -d.x);
                        if (Physics.Raycast(g + Vector3.up * 0.1f, d, 12f, mask, QueryTriggerInteraction.Ignore)) continue;
                        // Least squares over the line, then the residuals and the side samples against the plane.
                        var ss = new List<float>(); var hs = new List<float>();
                        bool ok = true;
                        for (float s = -1f; s <= 12f; s += 0.5f) { float y = H(g + d * s); if (float.IsNaN(y)) { ok = false; break; } ss.Add(s); hs.Add(y); }
                        if (!ok) continue;
                        float ms = ss.Average(), mh = hs.Average();
                        float slope = ss.Zip(hs, (s, y) => (s - ms) * (y - mh)).Sum() / Mathf.Max(1e-6f, ss.Sum(s => (s - ms) * (s - ms)));
                        float y0 = mh - slope * ms;
                        if (ss.Zip(hs, (s, y) => Mathf.Abs(y - (y0 + slope * s))).Max() > 0.015f) continue;
                        float yl = H(g + side * 0.5f), yr = H(g - side * 0.5f);
                        if (float.IsNaN(yl) || float.IsNaN(yr)) continue;
                        float lateral = (yl - yr);   // over 1 m
                        if (Mathf.Abs((yl + yr) * 0.5f - y0) > 0.015f) continue;
                        var tAlong = new Vector3(d.x, slope, d.z).normalized;
                        var tSide = new Vector3(side.x, lateral, side.z).normalized;
                        n = Vector3.Cross(tSide, tAlong).normalized;
                        if (n.y < 0f) n = -n;
                        p = new Vector3(g.x, y0, g.z);
                        dir = d;
                        return true;
                    }
                }
            return false;
        }

        /// <summary>One part's frame against the splashes hidden: the changed pixels (display luminance by over 0.008, about
        /// two 8-bit steps), those whose ray points above the ground's plane (by over 0.17 degrees, two pixels at 720 rows),
        /// and their blobs (8-connected).</summary>
        private static void SpDiff(Camera cam, float[] on, float[] off, int w, int h, Vector3 n, SpPart acc)
        {
            if (on == null || off == null || on.Length != off.Length) return;
            var changed = new bool[on.Length];
            var above = new bool[on.Length];
            float sx = cam.pixelWidth / (float)w, sy = cam.pixelHeight / (float)h;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;
                    if (Mathf.Abs(on[i] - off[i]) <= 0.008f) continue;
                    changed[i] = true;
                    acc.Changed++;
                    var d = cam.ScreenPointToRay(new Vector3((x + 0.5f) * sx, (y + 0.5f) * sy, 0f)).direction;
                    float e = Mathf.Asin(Mathf.Clamp(Vector3.Dot(d, n), -1f, 1f)) * Mathf.Rad2Deg;
                    if (e > 0.17f) { above[i] = true; acc.Above++; acc.Elev.Add(e); }
                }
            acc.Blobs += SpBlobs(changed, w, h);
            acc.AboveBlobs += SpBlobs(above, w, h);
        }

        private static int SpBlobs(bool[] m, int w, int h)
        {
            var seen = new bool[m.Length];
            var st = new Stack<int>();
            int count = 0;
            for (int s = 0; s < m.Length; s++)
            {
                if (!m[s] || seen[s]) continue;
                count++;
                seen[s] = true; st.Push(s);
                while (st.Count > 0)
                {
                    int i = st.Pop(), x = i % w, y = i / w;
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int xx = x + dx, yy = y + dy;
                            if (xx < 0 || yy < 0 || xx >= w || yy >= h) continue;
                            int j = yy * w + xx;
                            if (m[j] && !seen[j]) { seen[j] = true; st.Push(j); }
                        }
                }
            }
            return count;
        }
    }
}
