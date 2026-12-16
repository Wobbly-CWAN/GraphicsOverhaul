// Graphics Overhaul self-test, mode wx-acc: the ground remembers (Accumulation.cs, weather-design.md 3.3, step W3a).
// A storm from the game's weather, the weather state's clock frozen and stepped (TestStep, at most 5 s a frame), the
// accumulation read back through its View (water, snow, top and porosity per 0.5 m texel round a point). The channel is the
// kind lying at the place (1.2's village holds snow, the rest rain): the same pause and refill either way.
//  - F5, a car parked before the rain: the patch under it stays dry while the ground round it builds; right after it drives
//    off the patch is still dry; after more rain it has caught up (water) or built at the open rate (snow).
//  - F5, a car driven through the rain: no dry trail along its path (the path's middle against the ground beside it).
//  - F5, a car under an underpass: the deck above it builds as the deck round it (a body covers only what it sits on).
//  - F7's ground part: water collects where it can't run off (hollows over flat ground over slopes, sealed texels).
//  - F19 and F17's ground part: across the jungle's edge (1.2) the snow ramps over 15 m or more, none deep in the jungle.
//  - Porosity (the owner: "Dirt doesn't reflect as much as the road"): a road next to dirt or grass, wet from the same rain:
//    the road's G-buffer smoothness clearly above the dirt's, the dirt darkening at least as much. The patch is listed.
//  - Costs: the update's main-thread time, the porosity's, and the wet pass's GPU time with the memory on and off.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private object _accF, _accSt;

        private T AccGet<T>(string name) => (T)_accF.GetType().GetProperty(name).GetValue(_accF);
        private void AccReset(float film, float pit, float snow) => _accF.GetType().GetMethod("Reset").Invoke(_accF, new object[] { film, pit, snow });
        private void AccStep(double s) => _accSt.GetType().GetMethod("TestStep").Invoke(_accSt, new object[] { s });
        private float AccRate() => (float)_accSt.GetType().GetProperty("Rate").GetValue(_accSt);
        private string AccKind(Vector3 p) => _accSt.GetType().GetMethod("KindAt").Invoke(_accSt, new object[] { p }).ToString();

        /// <summary>The weather state's clock run on by seconds, at most 5 s a frame (the accumulation steps each frame).</summary>
        private IEnumerator AccRain(float seconds)
        {
            for (float left = seconds; left > 0f; left -= 5f) { AccStep(Mathf.Min(5f, left)); yield return null; }
            yield return null;
        }

        /// <summary>The state round a point: per texel (water mm, snow mm, top m, porosity); null when it isn't ready.</summary>
        private (Color[] Px, Vector2 Lo, float Texel, int N) AccMap(Vector3 c, float side = 64f)
        {
            int n = Mathf.RoundToInt(side / 0.5f);
            var rt = _accF.GetType().GetMethod("View").Invoke(_accF, new object[] { new Vector2(c.x, c.z), side, n }) as RenderTexture;
            if (!rt) return (null, Vector2.zero, 0.5f, n);
            var was = RenderTexture.active;
            RenderTexture.active = rt;
            var tex = new Texture2D(n, n, TextureFormat.RGBAFloat, false, true);
            tex.ReadPixels(new Rect(0, 0, n, n), 0, 0);
            tex.Apply();
            RenderTexture.active = was;
            var px = tex.GetPixels();
            UnityEngine.Object.Destroy(tex);
            return (px, new Vector2(c.x - side / 2, c.z - side / 2), side / n, n);
        }

        private static Color AccAt((Color[] Px, Vector2 Lo, float Texel, int N) m, float x, float z)
        {
            int i = Mathf.FloorToInt((x - m.Lo.x) / m.Texel), j = Mathf.FloorToInt((z - m.Lo.y) / m.Texel);
            return m.Px == null || i < 0 || j < 0 || i >= m.N || j >= m.N ? new Color(-1, -1, -20000, 0) : m.Px[j * m.N + i];
        }

        /// <summary>The mean of one channel over the texels within r of a point (and over r0), at the point's height (0.3 m).</summary>
        private static (float Mean, int Count) AccMean((Color[] Px, Vector2 Lo, float Texel, int N) m, Vector3 p, float r0, float r1, int ch, float h)
        {
            float sum = 0f; int n = 0;
            for (float dz = -r1; dz <= r1; dz += m.Texel)
                for (float dx = -r1; dx <= r1; dx += m.Texel)
                {
                    float d = Mathf.Sqrt(dx * dx + dz * dz);
                    if (d < r0 || d > r1) continue;
                    var c = AccAt(m, p.x + dx, p.z + dz);
                    if (c.r < 0f || Mathf.Abs(c.b - h) > 0.3f) continue;
                    sum += c[ch]; n++;
                }
            return (n > 0 ? sum / n : -1f, n);
        }

        private IEnumerator WxAcc()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _accF = ModField("_acc"); _accSt = ModField("_state");
            var clouds = ModField("_clouds"); var wet = ModField("_wet"); var sky = ModField("_sky"); _precip = ModField("_precip");
            bool loaded = _accF != null && _accSt != null && clouds != null && wet != null && sky != null && UnitySingleton<WeatherSystem>.InstanceExists;
            Check("wx-acc: the mod is loaded with its accumulation, weather state and a weather system", loaded);
            if (!loaded) yield break;
            bool compute = sky.GetType().GetProperty("AccumulationCompute")?.GetValue(sky) != null;
            Check("wx-acc: the bundle has the Accumulation compute shader", compute, compute ? null : "rebuild Shaders/Built");
            if (!compute) yield break;
            var W = wet.GetType();
            var ws = UnitySingleton<WeatherSystem>.Instance;
            var all = ws.GetAllWeatherData() ?? new WeatherData[0];
            int was = Array.IndexOf(all, ws.GetCurrentWeatherData());
            var testClock = _accSt.GetType().GetMethod("TestClock");
            var hide = _precip?.GetType().GetField("HideDrops");
            _restore.Add(() =>
            {
                testClock.Invoke(_accSt, new object[] { null });
                _accF.GetType().GetField("Enabled").SetValue(_accF, true);
                W.GetField("ForceLevel").SetValue(wet, -1f);
                hide?.SetValue(_precip, false);
                Force(clouds, null);
                if (was >= 0 && UnitySingleton<WeatherSystem>.InstanceExists) UnitySingleton<WeatherSystem>.Instance.ServerSetWeatherByIndex(was, true);
            });
            int storm = Array.FindIndex(all, w => w?.data != null && w.data.bIsStorm);
            if (storm < 0) { Check("wx-acc: a storm weather exists", false); yield break; }
            Camera Cam() => ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            yield return SetTimeAndWait(90f);
            ws.ServerSetWeatherByIndex(storm, true);
            Force(clouds, null);
            clouds.GetType().GetMethod("Snap")?.Invoke(clouds, null);
            _accSt.GetType().GetMethod("Snap")?.Invoke(_accSt, null);
            yield return WaitFor(() => AccRate() > 1f, 30f);
            testClock.Invoke(_accSt, new object[] { (double?)0.0 });   // frozen: only TestStep moves it
            hide?.SetValue(_precip, true);
            Info($"wx-acc: storm, the weather's rate {AccRate():0.0} mm/h");

            yield return AccParked(Cam);
            yield return AccDrivenThrough(Cam);
            yield return AccUnderpass(Cam);
            yield return AccHollows(Cam);
            yield return AccEdge(Cam);
            yield return AccPorosity(Cam, wet);
            yield return AccCosts(Cam);
        }

        // The nearest body (a car, a crate) to a point within reach, as wx-occ picks it.
        private static Rigidbody AccBody(Vector3 c, float reach)
        {
            Rigidbody near = null; float nd = reach;
            foreach (var rb in UnityEngine.Object.FindObjectsByType<Rigidbody>(FindObjectsSortMode.None))
            {
                if (!rb || rb.gameObject.layer == LayerMask.NameToLayer("Player") || rb.gameObject.layer == LayerMask.NameToLayer("Ragdoll")) continue;
                var rs = rb.GetComponentsInChildren<Renderer>();
                if (rs.Length == 0) continue;
                var b = rs[0].bounds; foreach (var r in rs) b.Encapsulate(r.bounds);
                if (b.size.magnitude < 2.5f || b.size.magnitude > 30f) continue;
                float d = Vector2.Distance(new Vector2(rb.position.x, rb.position.z), new Vector2(c.x, c.z));
                if (d < nd) { nd = d; near = rb; }
            }
            return near;
        }

        // The highest static surface under a point (from 3 m over it; a body's own colliders and anything moving left out):
        // what the field sees as the top there, so a car on a deck reads the deck.
        private static float AccGround(Vector3 p, Rigidbody skip = null)
        {
            var hits = Physics.RaycastAll(p + Vector3.up * 3f, Vector3.down, 10f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
            float best = float.NaN;
            foreach (var h in hits)
            {
                if (h.rigidbody && (h.rigidbody == skip || !h.rigidbody.isKinematic || h.rigidbody.gameObject.layer == LayerMask.NameToLayer("Player"))) continue;
                if (skip && h.collider.transform.IsChildOf(skip.transform)) continue;
                if (float.IsNaN(best) || h.point.y > best) best = h.point.y;
            }
            return best;
        }

        // ---- F5: parked before the rain, then driven off ----
        private IEnumerator AccParked(Func<Camera> Cam)
        {
            var spot = IslandSpots.First(s => s.Name == "village");
            yield return MoveTo(spot.Stand);
            yield return Pin(spot.Eye, spot.Look);
            var car = AccBody(spot.Look, 30f);
            if (!car) { Skip("wx-acc F5 parked: a body near the village's view", "none within 30 m"); yield break; }
            var start = car.position;
            float h = AccGround(start, car);
            string kind = AccKind(start);
            int ch = kind == "Snow" ? 1 : 0;
            string unit = ch == 1 ? "snow" : "water";
            AccReset(0f, 0f, 0f);
            yield return Wait(2f);   // seen still: parked
            yield return AccRain(150f);
            var m = AccMap(start);
            var patch = AccMean(m, start, 0f, 0.6f, ch, h); var ring = AccMean(m, start, 4f, 7f, ch, h);
            Info($"wx-acc F5 parked: {car.name} at {start} ({kind}), ground {h:0.00}; after 150 s of storm {unit} under it {patch.Mean:0.000} mm ({patch.Count} texels), round it {ring.Mean:0.000} mm ({ring.Count}); parked bodies sent {AccGet<int>("Parked")}");
            yield return Shot("wxacc-parked");
            Check("wx-acc F5: the patch under a car parked before the rain stays dry (10% of the ground round it or less)",
                patch.Count > 0 && ring.Count > 0 && ring.Mean > 0.05f && patch.Mean <= 0.1f * ring.Mean, $"{patch.Mean:0.000} under it, {ring.Mean:0.000} round it ({unit}, mm)");

            var dest = start + Vector3.ProjectOnPlane(Cam().transform.right, Vector3.up).normalized * 12f;
            yield return DriveBody(car, dest, 8f);
            m = AccMap(start);
            var left = AccMean(m, start, 0f, 0.6f, ch, h); var ringL = AccMean(m, start, 4f, 7f, ch, h);
            Check("wx-acc F5: right after the car drives off its patch is still dry (20% of the ground round it or less)",
                left.Count > 0 && left.Mean <= 0.2f * ringL.Mean, $"{left.Mean:0.000} where it stood, {ringL.Mean:0.000} round it");
            yield return AccRain(150f);
            m = AccMap(start);
            var after = AccMean(m, start, 0f, 0.6f, ch, h); var ringA = AccMean(m, start, 4f, 7f, ch, h);
            Info($"wx-acc F5 parked: after it left and 150 s more, {after.Mean:0.000} where it stood, {ringA.Mean:0.000} round it");
            yield return Shot("wxacc-parked-left");
            if (ch == 0)
                Check("wx-acc F5: the patch fills after the car leaves (80% of the ground round it or more)", after.Mean >= 0.8f * ringA.Mean, $"{after.Mean:0.000} against {ringA.Mean:0.000} mm");
            else
                Check("wx-acc F5: the patch builds at the open rate after the car leaves (80% of the ground round it's gain or more)",
                    after.Mean - left.Mean >= 0.8f * (ringA.Mean - ringL.Mean), $"gained {after.Mean - left.Mean:0.000} against {ringA.Mean - ringL.Mean:0.000} mm");
        }

        // ---- F5: driven through the rain: no dry trail ----
        private IEnumerator AccDrivenThrough(Func<Camera> Cam)
        {
            var spot = IslandSpots.First(s => s.Name == "village");
            var car = AccBody(spot.Look, 40f);
            if (!car) { Skip("wx-acc F5 driven: a body near the village's view", "none within 40 m"); yield break; }
            var from = car.position;
            var dir = Vector3.ProjectOnPlane(Cam().transform.right, Vector3.up).normalized;
            var to = from - dir * 24f;
            int ch = AccKind(from) == "Snow" ? 1 : 0;
            AccReset(0f, 0f, 0f);
            yield return null; yield return null;
            // 0.5 s of the weather's clock per physics step while it drives: about 75 s of storm over the 24 m.
            yield return DriveBody(car, to, 8f, f => AccStep(0.5));
            yield return null; yield return null;
            var m = AccMap(from - dir * 12f);
            var side = Vector3.Cross(Vector3.up, dir);
            float path = 0f, beside = 0f; int np = 0, nb = 0;
            for (float t = 6f; t <= 18f; t += 0.5f)
            {
                var p = from - dir * t;
                float h = AccGround(p);
                if (float.IsNaN(h)) continue;
                var c = AccAt(m, p.x, p.z);
                if (c.r >= 0f && Mathf.Abs(c.b - h) < 0.3f) { path += c[ch]; np++; }
                foreach (float s in new[] { -4f, 4f })
                {
                    var q = p + side * s;
                    var cq = AccAt(m, q.x, q.z);
                    if (cq.r >= 0f && Mathf.Abs(cq.b - h) < 0.3f) { beside += cq[ch]; nb++; }
                }
            }
            path = np > 0 ? path / np : -1f; beside = nb > 0 ? beside / nb : -1f;
            Info($"wx-acc F5 driven: {car.name} 24 m at 8 m/s through {AccRate():0.0} mm/h; along the path's middle {path:0.000} mm ({np} texels), 4 m beside it {beside:0.000} mm ({nb})");
            yield return Shot("wxacc-driven");
            Check("wx-acc F5: a car driven through leaves no dry trail (the path's middle 95% of beside it or more)",
                np > 4 && nb > 4 && beside > 0.02f && path >= 0.95f * beside, $"{path:0.000} on the path, {beside:0.000} beside");
        }

        // An underpass: a point with two flat static surfaces over each other 3 to 10 m apart (a deck over a road).
        private static bool AccFindUnderpass(Vector3 c, float reach, out Vector3 low, out Vector3 deck)
        {
            low = deck = Vector3.zero; float best = float.MaxValue;
            for (float dz = -reach; dz <= reach; dz += 3f)
                for (float dx = -reach; dx <= reach; dx += 3f)
                {
                    var p = new Vector3(c.x + dx, c.y + 200f, c.z + dz);
                    var hits = Physics.RaycastAll(p, Vector3.down, 400f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)
                        .Where(x => (!x.rigidbody || x.rigidbody.isKinematic) && x.normal.y > 0.9f).OrderByDescending(x => x.point.y).ToArray();
                    for (int i = 0; i + 1 < hits.Length; i++)
                    {
                        float gap = hits[i].point.y - hits[i + 1].point.y;
                        if (gap < 3f || gap > 10f) continue;
                        float d = dx * dx + dz * dz;
                        if (d < best) { best = d; deck = hits[i].point; low = hits[i + 1].point; }
                        break;
                    }
                }
            return best < float.MaxValue;
        }

        // ---- F5: a car under an underpass: the deck above builds as the deck round it ----
        private IEnumerator AccUnderpass(Func<Camera> Cam)
        {
            Vector3 low = default, deck = default; string where = null;
            foreach (var s in IslandSpots.Where(x => x.Name == "city" || x.Name == "street" || x.Name == "village"))
                if (AccFindUnderpass(s.Look, 60f, out low, out deck)) { where = s.Name; break; }
            if (where == null) { Skip("wx-acc F5 underpass: an underpass (a deck 3 to 10 m over a road) near the city, street or village", "none found on a 3 m grid within 60 m"); yield break; }
            yield return MoveTo(deck + Vector3.right * 6f);
            yield return Pin(deck + new Vector3(0f, 12f, -14f), deck);
            var car = AccBody(low, 80f);
            if (!car) { Skip("wx-acc F5 underpass: a body to park under it", "none within 80 m"); yield break; }
            yield return DriveBody(car, low + Vector3.up * 1f, 40f);
            int ch = AccKind(deck) == "Snow" ? 1 : 0;
            AccReset(0f, 0f, 0f);
            yield return Wait(2f);
            yield return AccRain(120f);
            float off = Vector2.Distance(new Vector2(car.position.x, car.position.z), new Vector2(low.x, low.z));
            int parked = AccGet<int>("Parked");
            Check("wx-acc F5 underpass: the car is under the deck and counts as parked", off < 1.5f && car.position.y < deck.y && parked > 0,
                $"{off:0.0} m from the spot, its height {car.position.y:0.0} under the deck's {deck.y:0.0}; parked bodies sent {parked}");
            var m = AccMap(deck);
            var over = AccMean(m, deck, 0f, 0.6f, ch, deck.y); var round = AccMean(m, deck, 2f, 4f, ch, deck.y);
            Info($"wx-acc F5 underpass ({where}): deck at {deck} over {low.y:0.0}, {car.name} parked under it; the deck over the car {over.Mean:0.000} mm, round it {round.Mean:0.000} mm");
            yield return Shot("wxacc-underpass");
            Check("wx-acc F5: a car under an underpass leaves the deck above it as wet as round it (90% or more)",
                over.Count > 0 && round.Count > 0 && round.Mean > 0.02f && over.Mean >= 0.9f * round.Mean, $"{over.Mean:0.000} over the car, {round.Mean:0.000} round it");
        }

        // ---- F7's ground part: water stands where it can't run off ----
        private IEnumerator AccHollows(Func<Camera> Cam)
        {
            var spot = IslandSpots.FirstOrDefault(s => AccKind(s.Look) == "Rain");
            if (spot == null) { Skip("wx-acc F7 ground: a place where rain lies", "none of the island spots"); yield break; }
            yield return MoveTo(spot.Stand);
            yield return Pin(spot.Eye, spot.Look);
            AccReset(0f, 0f, 0f);
            yield return null;
            yield return AccRain(300f);
            var m = AccMap(spot.Look, 64f);
            var pit = new List<float>(); var flat = new List<float>(); var slope = new List<float>();
            for (int j = 1; j < m.N - 1; j++)
                for (int i = 1; i < m.N - 1; i++)
                {
                    var c = m.Px[j * m.N + i];
                    if (c.r < 0f || c.b < -10000f || c.a > 0.3f) continue;   // sealed texels only
                    float lo = float.MaxValue, hi = float.MinValue;
                    for (int dj = -1; dj <= 1; dj++)
                        for (int di = -1; di <= 1; di++)
                        {
                            if (di == 0 && dj == 0) continue;
                            float hn = m.Px[(j + dj) * m.N + i + di].b;
                            if (hn < -10000f) continue;
                            lo = Mathf.Min(lo, hn - c.b); hi = Mathf.Max(hi, Mathf.Abs(hn - c.b));
                        }
                    if (lo >= 0.003f) pit.Add(c.r);
                    else if (hi < 0.002f) flat.Add(c.r);
                    else if (hi > 0.03f && hi < 0.3f) slope.Add(c.r);
                }
            float Med(List<float> v) { if (v.Count == 0) return -1f; v.Sort(); return v[v.Count / 2]; }
            float mp = Med(pit), mf = Med(flat), ms = Med(slope);
            Info($"wx-acc F7 ground ({spot.Name}): after 300 s of storm, sealed texels' water (median): hollows {mp:0.000} mm ({pit.Count}), flat {mf:0.000} ({flat.Count}), slopes {ms:0.000} ({slope.Count}); the open levels {AccGet<float>("FilmOpen"):0.000} flat, {AccGet<float>("PitOpen"):0.000} hollow");
            yield return Shot("wxacc-hollows");
            if (pit.Count < 3) Skip("wx-acc F7: water collects in hollows", $"{pit.Count} hollow texels in view");
            else Check("wx-acc F7: water collects in hollows (their median over 1.5x the flat's)", mp > 1.5f * mf, $"{mp:0.000} against {mf:0.000} mm");
            if (flat.Count < 10 || slope.Count < 10) Skip("wx-acc F7: water runs off slopes", $"{flat.Count} flat, {slope.Count} sloped texels");
            else Check("wx-acc F7: water runs off slopes (their median under the flat's)", ms < mf, $"{ms:0.000} on slopes, {mf:0.000} flat");
        }

        // ---- F19 / F17's ground part: the jungle's edge ----
        private IEnumerator AccEdge(Func<Camera> Cam)
        {
            var jungle = IslandSpots.First(s => s.Name == "jungle");
            if (AccKind(jungle.Look) != "Rain") { Skip("wx-acc F19: the jungle's edge", $"rain doesn't lie in the jungle here ({AccKind(jungle.Look)})"); yield break; }
            Vector3 edge = default, dir = default; bool found = false;
            for (int a = 0; a < 16 && !found; a++)
            {
                var d = Quaternion.Euler(0f, a * 22.5f, 0f) * Vector3.forward;
                for (float r = 10f; r <= 250f; r += 5f)
                    if (AccKind(jungle.Look + d * r) == "Snow") { edge = jungle.Look + d * (r - 2.5f); dir = d; found = true; break; }
            }
            if (!found) { Skip("wx-acc F19: the jungle's edge", "no snow within 250 m of the jungle spot"); yield break; }
            yield return MoveTo(edge + Vector3.up * 2f);
            yield return Pin(edge + new Vector3(0f, 25f, 0f) - dir * 20f, edge);
            AccReset(0f, 0f, 0f);
            yield return null;
            yield return AccRain(240f);
            var m = AccMap(edge, 96f);
            var prof = new List<(float T, float Snow, float Water)>();
            for (float t = -40f; t <= 40f; t += 1f)
            {
                var p = edge + dir * t;
                var c = AccAt(m, p.x, p.z);
                if (c.r >= 0f) prof.Add((t, c.g, c.r));
            }
            if (prof.Count < 40) { Skip("wx-acc F19: the profile across the edge", $"{prof.Count} texels kept along 80 m"); yield break; }
            float top = prof.Max(x => x.Snow);
            float inside = prof.Where(x => x.T <= -25f).Select(x => x.Snow).DefaultIfEmpty(-1f).Max();
            float t10 = prof.Where(x => x.Snow >= 0.1f * top).Select(x => x.T).DefaultIfEmpty(float.NaN).Min();
            float t90 = prof.Where(x => x.Snow >= 0.9f * top).Select(x => x.T).DefaultIfEmpty(float.NaN).Min();
            Info($"wx-acc F19 edge at {edge} heading {Mathf.Atan2(dir.x, dir.z) * Mathf.Rad2Deg:0}°: snow rises from 10% at {t10:0} m to 90% at {t90:0} m (deepest {top:0.0} mm); deepest 25 m or more into the jungle {inside:0.00} mm; " +
                 string.Join(" ", prof.Where(x => ((int)x.T) % 5 == 0).Select(x => $"{x.T:0}:{x.Snow:0.0}/{x.Water:0.00}")));
            yield return Shot("wxacc-edge");
            Check("wx-acc F19: rain turns to snow over 15 m or more on the ground", !float.IsNaN(t10) && !float.IsNaN(t90) && t90 - t10 >= 15f, $"{t90 - t10:0} m");
            Check("wx-acc F17: no snow builds deep in the jungle (2% of the deepest or less, the deepest over 2 mm)", top > 2f && inside >= 0f && inside <= 0.02f * top, $"{inside:0.00} of {top:0.0} mm");
        }

        // A road (General, sealed) next to dirt or grass (porous), both flat and open, a few metres apart, near a point.
        private (bool Ok, Vector3 Road, Vector3 Soil, string RoadLabel, string SoilLabel) AccFindPatch(Vector3 c)
        {
            var por = _accF.GetType().GetProperty("Porosity").GetValue(_accF);
            var at = por.GetType().GetMethod("At");
            (Vector2 P, string L, Vector3 X)? Probe(Vector3 p)
            {
                if (!Physics.Raycast(p + Vector3.up * 60f, Vector3.down, out var hit, 120f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)) return null;
                if (hit.normal.y < 0.97f || (hit.rigidbody && !hit.rigidbody.isKinematic)) return null;
                var args = new object[] { hit.point, null };
                var v = (Vector2)at.Invoke(por, args);
                return (v, (string)args[1], hit.point);
            }
            var pts = new List<(Vector2 P, string L, Vector3 X)>();
            for (float dz = -45f; dz <= 45f; dz += 2f)
                for (float dx = -45f; dx <= 45f; dx += 2f)
                {
                    var r = Probe(new Vector3(c.x + dx, c.y, c.z + dz));
                    if (r.HasValue) pts.Add(r.Value);
                }
            var roads = pts.Where(x => x.P.x <= 0.2f && x.L.StartsWith("General")).ToList();
            var soils = pts.Where(x => x.P.x >= 0.75f && x.P.y >= 0.9f).ToList();
            float best = float.MaxValue; (bool, Vector3, Vector3, string, string) res = (false, default, default, null, null);
            foreach (var a in roads)
                foreach (var b in soils)
                {
                    float d = Vector3.Distance(a.X, b.X);
                    if (d < 3f || d > 8f || Mathf.Abs(a.X.y - b.X.y) > 1f) continue;
                    float score = Vector3.Distance(a.X, c) + Vector3.Distance(b.X, c);
                    if (score < best) { best = score; res = (true, a.X, b.X, a.L, b.L); }
                }
            return res;
        }

        private RenderTexture _accG0, _accG1;
        private CommandBuffer _accGrab;

        /// <summary>RT0 and RT1 of a camera after the reflections (the wet pass has written them), from one frame.</summary>
        private IEnumerator AccReadGBuffer(Camera cam, Action<Color[][]> done)
        {
            G0Rt(ref _accG0, cam.pixelWidth, cam.pixelHeight, RenderTextureFormat.ARGBFloat, "GO acc rt0");
            G0Rt(ref _accG1, cam.pixelWidth, cam.pixelHeight, RenderTextureFormat.ARGBFloat, "GO acc rt1");
            if (_accGrab == null) _accGrab = new CommandBuffer { name = "GO wx-acc G-buffer grab" };
            _accGrab.Clear();
            _accGrab.Blit(BuiltinRenderTextureType.GBuffer0, _accG0);
            _accGrab.Blit(BuiltinRenderTextureType.GBuffer1, _accG1);
            cam.AddCommandBuffer(CameraEvent.AfterReflections, _accGrab);
            yield return Frames(3);
            Color[][] got = null;
            yield return G0ReadAll(new[] { (_accG0, TextureFormat.RGBAFloat), (_accG1, TextureFormat.RGBAFloat) }, r => got = r);
            cam.RemoveCommandBuffer(CameraEvent.AfterReflections, _accGrab);
            done(got);
        }

        // ---- porosity: the road shines, the dirt darkens ----
        private IEnumerator AccPorosity(Func<Camera> Cam, object wet)
        {
            (bool Ok, Vector3 Road, Vector3 Soil, string RoadLabel, string SoilLabel) patch = default;
            string where = null;
            foreach (var s in IslandSpots.Where(x => AccKind(x.Look) == "Rain"))
            {
                patch = AccFindPatch(s.Look);
                if (patch.Ok) { where = s.Name; break; }
            }
            if (where == null) { Skip("wx-acc porosity: a road next to dirt or grass where rain lies", "none found within 45 m of the island spots where rain lies"); yield break; }
            var mid = (patch.Road + patch.Soil) / 2;
            var across = (patch.Soil - patch.Road).normalized;
            var back = Vector3.Cross(across, Vector3.up).normalized;
            Info($"wx-acc porosity: the patch at {where}: road {patch.Road} ({patch.RoadLabel}), soil {patch.Soil} ({patch.SoilLabel}), {Vector3.Distance(patch.Road, patch.Soil):0.0} m apart");
            yield return MoveTo(patch.Road - across * 6f);
            var eye = mid + Vector3.up * 7f + back * 9f;
            if (Physics.Linecast(eye, patch.Road + Vector3.up * 0.1f) || Physics.Linecast(eye, patch.Soil + Vector3.up * 0.1f)) eye = mid + Vector3.up * 7f - back * 9f;
            yield return Pin(eye, mid);
            AccReset(1f, 2f, 0f);
            yield return null;
            yield return AccRain(60f);
            var cam = Cam();
            var W = wet.GetType();
            W.GetField("ForceLevel").SetValue(wet, 0f);   // dry: the pass doesn't run
            yield return Wait(0.3f);
            Color[][] dry = null; yield return AccReadGBuffer(cam, r => dry = r);
            yield return Shot("wxacc-porosity-dry");
            W.GetField("ForceLevel").SetValue(wet, -1f);  // the ground's memory
            yield return Wait(0.3f);
            Color[][] wetG = null; yield return AccReadGBuffer(cam, r => wetG = r);
            yield return Shot("wxacc-porosity-wet");
            var m = AccMap(mid, 32f);
            var cr = AccAt(m, patch.Road.x, patch.Road.z); var cs = AccAt(m, patch.Soil.x, patch.Soil.z);
            if (dry == null || wetG == null) { Check("wx-acc porosity: the G-buffer is read", false); yield break; }
            int w = cam.pixelWidth, h = cam.pixelHeight;
            (float Smooth, float Lum) Px(Color[][] g, Vector3 p)
            {
                var sp = cam.WorldToScreenPoint(p);
                if (sp.z <= 0f) return (-1f, -1f);
                var c0 = G1At(g[0], w, h, new Vector2(sp.x, sp.y), 3); var c1 = G1At(g[1], w, h, new Vector2(sp.x, sp.y), 3);
                return (c1.a, 0.2126f * c0.r + 0.7152f * c0.g + 0.0722f * c0.b);
            }
            var rd = Px(dry, patch.Road); var rw = Px(wetG, patch.Road); var sd = Px(dry, patch.Soil); var sw = Px(wetG, patch.Soil);
            float rRatio = rd.Lum > 0f ? rw.Lum / rd.Lum : -1f, sRatio = sd.Lum > 0f ? sw.Lum / sd.Lum : -1f;
            Info($"wx-acc porosity: road ({patch.RoadLabel}) water {cr.r:0.00} mm porosity {cr.a:0.00}: smoothness {rd.Smooth:0.00} dry, {rw.Smooth:0.00} wet, albedo x{rRatio:0.00}; " +
                 $"soil ({patch.SoilLabel}) water {cs.r:0.00} mm porosity {cs.a:0.00}: smoothness {sd.Smooth:0.00} dry, {sw.Smooth:0.00} wet, albedo x{sRatio:0.00}");
            Check("wx-acc porosity: both points are in view", rd.Smooth >= 0f && sd.Smooth >= 0f);
            Check("wx-acc porosity: wet from the same rain, the road's smoothness is clearly above the dirt's (by 0.15 or more)",
                rw.Smooth - sw.Smooth >= 0.15f, $"road {rw.Smooth:0.00}, soil {sw.Smooth:0.00}");
            Check("wx-acc porosity: the rain raises the road's smoothness more than the dirt's (by 0.1 or more)",
                (rw.Smooth - rd.Smooth) - (sw.Smooth - sd.Smooth) >= 0.1f, $"road +{rw.Smooth - rd.Smooth:0.00}, soil +{sw.Smooth - sd.Smooth:0.00}");
            Check("wx-acc porosity: the dirt darkens at least as much as the road", sRatio > 0f && rRatio > 0f && sRatio <= rRatio + 0.02f, $"soil x{sRatio:0.00}, road x{rRatio:0.00}");
        }

        // ---- costs ----
        private IEnumerator AccCosts(Func<Camera> Cam)
        {
            var upd = new List<double>(); var por = new List<double>(); int stepped = 0;
            var p = _accF.GetType().GetProperty("Porosity").GetValue(_accF);
            for (int i = 0; i < 120; i++)
            {
                AccStep(0.1);
                yield return null;
                upd.Add(AccGet<double>("LastUpdateMs"));
                por.Add((double)p.GetType().GetProperty("LastMs").GetValue(p));
                stepped = Math.Max(stepped, AccGet<int>("Stepped"));
            }
            Info($"wx-acc costs: the update {upd.Average():0.000} ms mean, {upd.Max():0.000} worst on the main thread; the porosity {por.Average():0.000} mean, {por.Max():0.000} worst; " +
                 $"{stepped} slots stepped ({stepped * 4096} texels), {AccGet<int>("Parked")} parked bodies");
            GpuResult on = null, off = null;
            yield return GpuProfile("wx-acc on", r => on = r);
            _accF.GetType().GetField("Enabled").SetValue(_accF, false);
            yield return GpuProfile("wx-acc off", r => off = r);
            _accF.GetType().GetField("Enabled").SetValue(_accF, true);
            if (on == null || off == null || on.Frames == 0 || off.Frames == 0) { Skip("wx-acc costs: GPU time", "the GPU timer isn't available"); yield break; }
            Info($"wx-acc costs: GPU {on.GpuMs:0.000} ms with the memory, {off.GpuMs:0.000} without (the dispatch runs before the cameras, outside these); " +
                 $"the wet pass {on.Of("GraphicsOverhaul wetness"):0.000} against {off.Of("GraphicsOverhaul wetness"):0.000} ms; frame {on.FrameMs:0.0} against {off.FrameMs:0.0} ms");
            Check("wx-acc costs: the update's main-thread time stays under 0.5 ms on average", upd.Average() < 0.5, $"{upd.Average():0.000} ms");
        }
    }
}
