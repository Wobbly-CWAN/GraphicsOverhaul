// Graphics Overhaul self-test, mode wx-acc: the ground remembers (Accumulation.cs, weather-design.md 3.3, step W3a).
// A storm from the game's weather, the weather state's clock frozen and stepped (TestStep, at most 5 s a frame), the
// accumulation read back through its View (water, snow, top and porosity per 0.5 m texel round a point, through the field's
// index as the shaders read it). Every read logs what came back at its probe points and how many texels were current.
//  - F19 and F17's ground part, first, under the scene's own kinds: across the edge of a weather volume that differs from
//    the scene's default (1.2: the jungle's rain in the snow; 1.1: a snow volume in the rain) the snow ramps over 15 m or
//    more, and none builds deep in a rain zone.
//  - Then rain is made to lie everywhere the default rules (the game's WeatherSystem default set to Rain for the test), so
//    1.2's snowy island tests the water too.
//  - F5 with the test's own car (a kinematic 1.8 x 1.4 x 4.2 m box body with no collider: the field lists it as a body,
//    nothing collides with it): parked on flat open ground before the rain, the patch under it stays dry while round it
//    builds, still dry right after it drives off, caught up after more rain; driven through the rain, no dry trail; parked
//    under an underpass, the deck above builds as the deck round it (a deck that is the field's top there, within 0.3 m of
//    the ray's hit, from the village, two road bridges and the city).
//  - F7's ground part: water collects where it can't run off. Slopes against flat ground (sealed texels classed by a plane
//    through each 3x3; the city where the village's sealed texels don't fill the classes); hollows in pits the test lays
//    (a sealed slab with three one-texel pits 5 cm deep), against the slab's flat top.
//  - The field's tiles: after the default kind is set, every drawn tile is marked to be drawn again (its kinds are drawn
//    with the default of the time), and each wait after a move holds until the camera's fine tiles are all drawn since; the
//    field's draw budget is raised tenfold while the cases run and put back before the costs.
//  - Porosity (the owner: "Dirt doesn't reflect as much as the road"): a road next to dirt or grass, wet from the same rain:
//    the road's G-buffer smoothness clearly above the dirt's, the dirt darkening at least as much. The patch is listed.
//  - Costs: the update's main-thread time, the porosity's (every slot measured again over the window, its worst frame under
//    0.3 ms), and the wet pass's GPU time with the memory on and off.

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
        private object _accF, _accSt, _accOcc;
        // When the test set the scene's default kind (Time.unscaledTime): a fine tile drawn before it still has the old kinds.
        private float _accKindsAt = float.NegativeInfinity;
        private Rigidbody _accCar;
        private Action _accBudgetBack;

        private T AccGet<T>(string name) => (T)_accF.GetType().GetProperty(name).GetValue(_accF);
        private void AccReset(float film, float pit, float snow) => _accF.GetType().GetMethod("Reset").Invoke(_accF, new object[] { film, pit, snow });
        private void AccStep(double s) => _accSt.GetType().GetMethod("TestStep").Invoke(_accSt, new object[] { s });
        private float AccRate() => (float)_accSt.GetType().GetProperty("Rate").GetValue(_accSt);
        private string AccKind(Vector3 p) => _accSt.GetType().GetMethod("KindAt").Invoke(_accSt, new object[] { p }).ToString();
        private bool AccParkedNow(Rigidbody rb) => (bool)_accF.GetType().GetMethod("IsParked").Invoke(_accF, new object[] { rb });

        /// <summary>The weather state's clock run on by seconds, at most 5 s a frame (the accumulation steps each frame).</summary>
        private IEnumerator AccRain(float seconds)
        {
            for (float left = seconds; left > 0f; left -= 5f) { AccStep(Mathf.Min(5f, left)); yield return null; }
            yield return null;
        }

        private object AccPor => AccGet<object>("Porosity");
        private T AccPorGet<T>(string name) { var p = AccPor; return (T)p.GetType().GetProperty(name).GetValue(p); }

        // The field's fine tiles a camera wants now: how many, how many aren't drawn yet, how many were drawn before the test
        // set the default kind (their kinds are the old default's until they're drawn again), and the oldest such slot's age.
        private (int Wanted, int Missing, int Old) AccFine()
        {
            var t = _accOcc.GetType();
            int wanted = (int)t.GetProperty("WantedFine").GetValue(_accOcc), missing = (int)t.GetProperty("MissingFine").GetValue(_accOcc), old = 0;
            var slotOf = t.GetMethod("SlotOf");
            float now = Time.unscaledTime;
            var args = new object[6];
            for (int i = 0; i < 256; i++)
            {
                args[0] = i;
                if (!(bool)slotOf.Invoke(_accOcc, args) || (int)args[1] != 0 || now - (float)args[4] > 0.5f) continue;
                if ((float)args[5] < _accKindsAt) old++;
            }
            return (wanted, missing, old);
        }

        /// <summary>After a move: every fine tile round the camera drawn, none left from before the test's default kind (or
        /// 120 s: the field draws tiles in pieces under a frame budget), and the state stepped; then the new tiles' porosity
        /// measured (or 20 s more: a tile's measure is spread over frames under the porosity's budget; measures again of
        /// tiles already measured don't hold it up).</summary>
        private IEnumerator AccWaitTiles(string label)
        {
            float t0 = Time.unscaledTime;
            yield return WaitFor(() => { var f = AccFine(); return f.Wanted > 0 && f.Missing == 0 && f.Old == 0 && AccGet<bool>("Ready"); }, 120f);
            float t1 = Time.unscaledTime;
            var fine = AccFine();
            yield return WaitFor(() => AccPorGet<int>("FirstPending") == 0, 20f);
            int left = AccPorGet<int>("FirstPending");
            Info($"wx-acc {label}: the field's fine tiles round the camera {fine.Wanted} wanted, {fine.Missing} not drawn, {fine.Old} with the old default's kinds after {t1 - t0:0.0} s; " +
                 $"{AccGet<int>("Stepped")} slots stepped (ready {AccGet<bool>("Ready")}); the porosity's new tiles " +
                 $"{(left == 0 ? "all measured" : left + " still unmeasured")} after {Time.unscaledTime - t1:0.0} s more ({AccPorGet<int>("Measured")} tiles measured since load, " +
                 $"{AccPorGet<int>("Pending")} queued, failed {AccPorGet<bool>("Failed")})");
        }

        /// <summary>The state round a point: per texel (water mm, snow mm, top m, porosity), r -1 where the tile isn't in the
        /// index and -2 where it isn't current; null when the accumulation isn't ready. Logs what it found.</summary>
        private (Color[] Px, Vector2 Lo, float Texel, int N) AccMap(string label, Vector3 c, float side = 64f)
        {
            int n = Mathf.RoundToInt(side / 0.5f);
            bool ready = AccGet<bool>("Ready");
            var rt = _accF.GetType().GetMethod("View").Invoke(_accF, new object[] { new Vector2(c.x, c.z), side, n }) as RenderTexture;
            if (!rt)
            {
                Info($"wx-acc {label}: no state to read (ready {ready}, slots stepped {AccGet<int>("Stepped")})");
                return (null, Vector2.zero, 0.5f, n);
            }
            var was = RenderTexture.active;
            RenderTexture.active = rt;
            var tex = new Texture2D(n, n, TextureFormat.RGBAFloat, false, true);
            tex.ReadPixels(new Rect(0, 0, n, n), 0, 0);
            tex.Apply();
            RenderTexture.active = was;
            var px = tex.GetPixels();
            UnityEngine.Object.Destroy(tex);
            int ok = px.Count(p => p.r >= 0f), noTile = px.Count(p => p.r < -0.5f && p.r > -1.5f), stale = px.Count(p => p.r < -1.5f);
            Info($"wx-acc {label}: the state round ({c.x:0}, {c.z:0}), {side:0} m: {ok} texels current, {noTile} with no tile in the index, {stale} not stepped this frame ({px.Length})");
            return (px, new Vector2(c.x - side / 2, c.z - side / 2), side / n, n);
        }

        private static Color AccAt((Color[] Px, Vector2 Lo, float Texel, int N) m, float x, float z)
        {
            int i = Mathf.FloorToInt((x - m.Lo.x) / m.Texel), j = Mathf.FloorToInt((z - m.Lo.y) / m.Texel);
            return m.Px == null || i < 0 || j < 0 || i >= m.N || j >= m.N ? new Color(-3, -3, -20000, 0) : m.Px[j * m.N + i];
        }

        /// <summary>Logs one probe point's texel as read back, against the static top a ray finds there.</summary>
        private void AccProbe((Color[] Px, Vector2 Lo, float Texel, int N) m, string label, Vector3 p)
        {
            var c = AccAt(m, p.x, p.z);
            string what = c.r <= -2.5f ? "outside the map read" : c.r <= -1.5f ? "its slot not stepped this frame" : c.r < 0f ? "no tile in the index" : "current";
            Info($"wx-acc probe {label} ({p.x:0.0}, {p.y:0.00}, {p.z:0.0}): {what}; water {c.r:0.000} mm, snow {c.g:0.000} mm, top {c.b:0.00} (a ray: {AccGround(p + Vector3.up * 0.5f):0.00}), porosity {c.a:0.00}");
        }

        /// <summary>The mean of one channel over the texels from r0 to r1 round a point whose top is within 0.3 m of h.</summary>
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

        // The highest static surface under a point (from 3 m over it; a body's own colliders and anything moving left out):
        // what the field sees as the top there.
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

        // Flat open ground near a point: a flat static top with nothing over it, the same height 4 m round it on 8 sides.
        private static bool AccFlatSpot(Vector3 c, float reach, out Vector3 spot)
        {
            spot = default; float best = float.MaxValue;
            for (float dz = -reach; dz <= reach; dz += 2f)
                for (float dx = -reach; dx <= reach; dx += 2f)
                {
                    var top = new Vector3(c.x + dx, c.y + 60f, c.z + dz);
                    if (!Physics.Raycast(top, Vector3.down, out var hit, 160f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)) continue;
                    if (hit.normal.y < 0.98f || hit.rigidbody && !hit.rigidbody.isKinematic) continue;
                    bool flat = true;
                    for (int k = 0; k < 8 && flat; k++)
                    {
                        var q = hit.point + Quaternion.Euler(0f, k * 45f, 0f) * Vector3.forward * 4f;
                        flat = Physics.Raycast(new Vector3(q.x, top.y, q.z), Vector3.down, out var h2, 160f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)
                               && Mathf.Abs(h2.point.y - hit.point.y) < 0.15f && h2.normal.y > 0.97f;
                    }
                    if (!flat) continue;
                    float d = dx * dx + dz * dz;
                    if (d < best) { best = d; spot = hit.point; }
                }
            return best < float.MaxValue;
        }

        /// <summary>The test's car: a kinematic box body (1.8 x 1.4 x 4.2 m, a cube's renderer, no collider) standing on a point,
        /// facing along fwd. The field lists it as a body like any car; nothing collides with it, so it goes where it's put.</summary>
        private Rigidbody AccSpawnCar(Vector3 ground, Vector3 fwd)
        {
            if (!_accCar)
            {
                var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
                go.name = "GO wx-acc car";
                UnityEngine.Object.Destroy(go.GetComponent<Collider>());
                go.transform.localScale = new Vector3(1.8f, 1.4f, 4.2f);
                _accCar = go.AddComponent<Rigidbody>();
                _accCar.isKinematic = true;
                _accCar.useGravity = false;
                _restore.Add(() => { if (_accCar) UnityEngine.Object.Destroy(_accCar.gameObject); _accCar = null; });
                Info("wx-acc: spawned the test's car, a kinematic 1.8 x 1.4 x 4.2 m box body with a cube's renderer and no collider");
            }
            _accCar.gameObject.SetActive(true);
            var rot = Quaternion.LookRotation(new Vector3(fwd.x, 0f, fwd.z).normalized);
            _accCar.transform.SetPositionAndRotation(ground + Vector3.up * 0.75f, rot);
            _accCar.position = ground + Vector3.up * 0.75f; _accCar.rotation = rot;
            return _accCar;
        }

        /// <summary>Waits until the accumulation lists the car as parked (the field lists bodies every 3 s, it every 2 s).</summary>
        private IEnumerator AccUntilParked(string label, Rigidbody car)
        {
            float t0 = Time.unscaledTime;
            yield return WaitFor(() => AccParkedNow(car), 12f);
            bool parked = AccParkedNow(car);
            Check($"wx-acc {label}: the car counts as parked", parked, $"after {Time.unscaledTime - t0:0.0} s; parked bodies sent {AccGet<int>("Parked")}");
        }

        // The field's fine tiles over an area marked to be drawn again (as after a load), then a wait until each is drawn since.
        private IEnumerator AccRedraw(Rect area, float timeout, Action<bool, float> done)
        {
            var ot = _accOcc.GetType();
            float since = Time.unscaledTime;
            ot.GetMethod("Dirty", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance, null, new[] { typeof(Rect) }, null)
                ?.Invoke(_accOcc, new object[] { area });
            var slotOf = ot.GetMethod("SlotOf");
            bool Redrawn()
            {
                var args = new object[6]; int seen = 0;
                for (int i = 0; i < 256; i++)
                {
                    args[0] = i;
                    if (!(bool)slotOf.Invoke(_accOcc, args) || (int)args[1] != 0) continue;
                    if (!new Rect((int)args[2] * 32f, (int)args[3] * 32f, 32f, 32f).Overlaps(area)) continue;
                    if ((float)args[5] < since) return false;
                    seen++;
                }
                return seen > 0;
            }
            yield return WaitFor(Redrawn, timeout);
            done(Redrawn(), Time.unscaledTime - since);
        }

        // The field leaves a body out of its tiles' top only once its body list has it (every 3 s, a slice a frame); a tile
        // drawn before that keeps the body's roof as its top until it's drawn again (run wxacc-e: the car's roof at 43.11 over
        // ground at 41.66, so nothing under it counted as the ground). So: wait for the list, then the tiles round it drawn again.
        private IEnumerator AccFieldLeavesOut(string label, Rigidbody car)
        {
            var bodies = _accOcc.GetType().GetField("_bodies", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            bool Listed()
            {
                if (bodies?.GetValue(_accOcc) is System.Collections.IEnumerable list)
                    foreach (var b in list) if (ReferenceEquals(b?.GetType().GetField("Rb")?.GetValue(b), car)) return true;
                return false;
            }
            float t0 = Time.unscaledTime;
            if (bodies != null) yield return WaitFor(Listed, 12f);
            else yield return Wait(4f);
            bool listed = bodies != null && Listed();
            float took = Time.unscaledTime - t0;
            var p = car.position;
            bool drawn = false; float dt = 0f;
            yield return AccRedraw(new Rect(p.x - 6f, p.z - 6f, 12f, 12f), 60f, (d, t) => { drawn = d; dt = t; });
            Info($"wx-acc {label}: the field {(bodies == null ? "has no body list to read (waited 4 s)" : listed ? $"lists the car after {took:0.0} s" : "doesn't list the car after 12 s")}; " +
                 $"its tiles round it drawn again {(drawn ? "" : "(not all) ")}after {dt:0.0} s");
        }

        private IEnumerator WxAcc()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _accF = ModField("_acc"); _accSt = ModField("_state"); _accOcc = ModField("_occ");
            _accKindsAt = float.NegativeInfinity;
            var clouds = ModField("_clouds"); var wet = ModField("_wet"); var sky = ModField("_sky"); _precip = ModField("_precip");
            bool loaded = _accF != null && _accSt != null && _accOcc != null && clouds != null && wet != null && sky != null && UnitySingleton<WeatherSystem>.InstanceExists;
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
            var defaultWas = ws.defaultRainingType;
            _restore.Add(() =>
            {
                if (UnitySingleton<WeatherSystem>.InstanceExists) UnitySingleton<WeatherSystem>.Instance.defaultRainingType = defaultWas;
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
            // The field draws its tiles in pieces under a frame budget (0.4 ms a frame for new tiles): a move's fine tiles
            // took a minute or more at the village (run wxacc-d: 3 to 5 of them after 15 s). The test isn't about the field's
            // cost, so it gives the field ten times the time while it runs; the cost case puts the budget back first.
            var ot = _accOcc.GetType();
            var budget = new[] { "FrameBudgetMs", "RateMs", "BurstMs", "RefreshRateMs", "RefreshBurstMs" }.Select(n => ot.GetField(n)).ToArray();
            var budgetWas = budget.Select(f => f?.GetValue(_accOcc)).ToArray();
            void BudgetBack() { for (int i = 0; i < budget.Length; i++) if (budget[i] != null && budgetWas[i] != null) budget[i].SetValue(_accOcc, budgetWas[i]); }
            _accBudgetBack = BudgetBack;
            _restore.Add(BudgetBack);
            for (int i = 0; i < budget.Length; i++) if (budget[i] != null && budgetWas[i] is float v) budget[i].SetValue(_accOcc, v * 10f);
            Info($"wx-acc: the field's budget raised tenfold for the test: {string.Join(", ", budget.Select((f, i) => f == null ? "?" : $"{f.Name} {budgetWas[i]} to {f.GetValue(_accOcc)}"))}");
            yield return SetTimeAndWait(90f);
            ws.ServerSetWeatherByIndex(storm, true);
            Force(clouds, null);
            clouds.GetType().GetMethod("Snap")?.Invoke(clouds, null);
            _accSt.GetType().GetMethod("Snap")?.Invoke(_accSt, null);
            yield return WaitFor(() => AccRate() > 1f, 30f);
            testClock.Invoke(_accSt, new object[] { (double?)0.0 });   // frozen: only TestStep moves it
            hide?.SetValue(_precip, true);
            Info($"wx-acc: storm, the weather's rate {AccRate():0.0} mm/h; the scene's default kind {defaultWas}");

            yield return AccEdge(Cam);
            // Rain lies wherever the default rules from here on (1.2's island is snow by default); the field's new tiles take it.
            ws.defaultRainingType = WeatherRainingType.Rain;
            // The field reads the default when it draws a tile's kinds, so the tiles drawn before keep the old one until drawn
            // again (run wxacc-d: the village's tile kept 1.2's snow, so the porosity case's road and soil had 3.6 mm of snow
            // and no water, and the wet pass drew nothing). Every drawn tile marked for a redraw, as after a load; the waits
            // after each move hold until the camera's fine tiles are all from after the change.
            _accKindsAt = Time.unscaledTime;
            var dirty = ot.GetMethod("Dirty", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance, null, new[] { typeof(Rect) }, null);
            dirty?.Invoke(_accOcc, new object[] { new Rect(-1e5f, -1e5f, 2e5f, 2e5f) });
            Info($"wx-acc: the scene's default kind set to Rain for the rest (was {defaultWas}); " +
                 (dirty != null ? "every drawn tile marked to be drawn again" : "the field has no Dirty(Rect): its tiles keep their kinds until the age refresh"));
            yield return Wait(6f);   // the field lists the weather volumes every 2 s
            yield return AccParked(Cam);
            yield return AccDrivenThrough(Cam);
            yield return AccUnderpass(Cam);
            yield return AccHollows(Cam);
            yield return AccPorosity(Cam, wet);
            _accBudgetBack?.Invoke();
            yield return AccCosts(Cam);
        }

        // ---- F5: parked before the rain, then driven off ----
        private IEnumerator AccParked(Func<Camera> Cam)
        {
            var spot = IslandSpots.First(s => s.Name == "village");
            // A spot's Look is where its camera aims (the village's is 250 m off): everything here is found round its Stand.
            if (!AccFlatSpot(spot.Stand, 30f, out var start)) { Skip("wx-acc F5 parked: flat open ground near the village's stand", "none within 30 m"); yield break; }
            var dir = Vector3.ProjectOnPlane(spot.Look - spot.Eye, Vector3.up).normalized;
            var side = Vector3.Cross(Vector3.up, dir);
            yield return MoveTo(start - dir * 10f + side * 5f);
            yield return Pin(start - dir * 14f + Vector3.up * 9f, start);
            yield return AccWaitTiles("F5 parked");
            var car = AccSpawnCar(start, dir);
            yield return AccUntilParked("F5 parked", car);
            yield return AccFieldLeavesOut("F5 parked", car);
            string kind = AccKind(start);
            int ch = kind == "Snow" ? 1 : 0;
            string unit = ch == 1 ? "snow" : "water";
            float h = start.y;
            AccReset(0f, 0f, 0f);
            yield return null; yield return null;
            yield return AccRain(150f);
            var m = AccMap("F5 parked", start);
            AccProbe(m, "under the car", start);
            AccProbe(m, "5 m beside it", start + side * 5f);
            var patch = AccMean(m, start, 0f, 0.6f, ch, h); var ring = AccMean(m, start, 4f, 7f, ch, h);
            Info($"wx-acc F5 parked: the car at {start} ({kind}); after 150 s of storm {unit} under it {patch.Mean:0.000} mm ({patch.Count} texels), round it {ring.Mean:0.000} mm ({ring.Count}); parked bodies sent {AccGet<int>("Parked")}");
            yield return Shot("wxacc-parked");
            Check("wx-acc F5: the patch under a car parked before the rain stays dry (10% of the ground round it or less)",
                patch.Count > 0 && ring.Count > 0 && ring.Mean > 0.05f && patch.Mean <= 0.1f * ring.Mean, $"{patch.Mean:0.000} under it ({patch.Count}), {ring.Mean:0.000} round it ({ring.Count}) ({unit}, mm)");

            yield return DriveBody(car, car.position + side * 12f, 8f);
            m = AccMap("F5 left", start);
            var left = AccMean(m, start, 0f, 0.6f, ch, h); var ringL = AccMean(m, start, 4f, 7f, ch, h);
            Check("wx-acc F5: right after the car drives off its patch is still dry (20% of the ground round it or less)",
                left.Count > 0 && ringL.Count > 0 && left.Mean <= 0.2f * ringL.Mean, $"{left.Mean:0.000} where it stood, {ringL.Mean:0.000} round it");
            yield return AccRain(300f);   // the refill is rain-limited: 150 s of a 22 mm/h storm drops 0.9 mm against the ground's 1.05 (run wxacc-b-1.1: 79 %)
            m = AccMap("F5 refilled", start);
            AccProbe(m, "where the car stood", start);
            var after = AccMean(m, start, 0f, 0.6f, ch, h); var ringA = AccMean(m, start, 4f, 7f, ch, h);
            Info($"wx-acc F5 parked: after it left and 300 s more, {after.Mean:0.000} where it stood, {ringA.Mean:0.000} round it");
            yield return Shot("wxacc-parked-left");
            if (ch == 0)
                Check("wx-acc F5: the patch fills after the car leaves (80% of the ground round it or more)", after.Count > 0 && after.Mean >= 0.8f * ringA.Mean, $"{after.Mean:0.000} against {ringA.Mean:0.000} mm");
            else
                Check("wx-acc F5: the patch builds at the open rate after the car leaves (80% of the ground round it's gain or more)",
                    after.Count > 0 && after.Mean - left.Mean >= 0.8f * (ringA.Mean - ringL.Mean), $"gained {after.Mean - left.Mean:0.000} against {ringA.Mean - ringL.Mean:0.000} mm");
        }

        // ---- F5: driven through the rain: no dry trail ----
        private IEnumerator AccDrivenThrough(Func<Camera> Cam)
        {
            var spot = IslandSpots.First(s => s.Name == "village");
            if (!AccFlatSpot(spot.Stand, 30f, out var mid)) { Skip("wx-acc F5 driven: flat open ground near the village's stand", "none within 30 m"); yield break; }
            var dir = Vector3.ProjectOnPlane(spot.Look - spot.Eye, Vector3.up).normalized;
            var sideV = Vector3.Cross(Vector3.up, dir);
            var from = mid - dir * 12f;
            yield return MoveTo(mid + sideV * 8f);
            yield return Pin(mid + sideV * 14f + Vector3.up * 10f, mid);
            yield return AccWaitTiles("F5 driven");
            var car = AccSpawnCar(from, dir);
            yield return AccUntilParked("F5 driven", car);
            int ch = AccKind(mid) == "Snow" ? 1 : 0;
            AccReset(0f, 0f, 0f);
            yield return null; yield return null;
            // 0.5 s of the weather's clock per physics step while it drives: about 75 s of storm over the 24 m.
            yield return DriveBody(car, car.position + dir * 24f, 8f, f => AccStep(0.5));
            yield return null; yield return null;
            var m = AccMap("F5 driven", mid);
            AccProbe(m, "on the path", mid);
            AccProbe(m, "4 m beside the path", mid + sideV * 4f);
            float path = 0f, beside = 0f; int np = 0, nb = 0;
            for (float t = 6f; t <= 18f; t += 0.5f)
            {
                var p = from + dir * t;
                float h = AccGround(p + Vector3.up * 0.5f);
                if (float.IsNaN(h)) continue;
                var c = AccAt(m, p.x, p.z);
                if (c.r >= 0f && Mathf.Abs(c.b - h) < 0.3f) { path += c[ch]; np++; }
                foreach (float s in new[] { -4f, 4f })
                {
                    var q = p + sideV * s;
                    var cq = AccAt(m, q.x, q.z);
                    if (cq.r >= 0f && Mathf.Abs(cq.b - h) < 0.3f) { beside += cq[ch]; nb++; }
                }
            }
            path = np > 0 ? path / np : -1f; beside = nb > 0 ? beside / nb : -1f;
            Info($"wx-acc F5 driven: the car 24 m at 8 m/s through {AccRate():0.0} mm/h; along the path's middle {path:0.000} mm ({np} texels), 4 m beside it {beside:0.000} mm ({nb})");
            yield return Shot("wxacc-driven");
            Check("wx-acc F5: a car driven through leaves no dry trail (the path's middle 95% of beside it or more)",
                np > 4 && nb > 4 && beside > 0.02f && path >= 0.95f * beside, $"{path:0.000} on the path ({np}), {beside:0.000} beside ({nb})");
        }

        // Underpass candidates near a point, nearest first, 6 m or more apart: a flat static deck that's the highest static hit
        // there (of any kind: a sloped roof or a pole over it rules it out), the same deck 1.5 m to each side (a slab, not a
        // beam's edge), and a flat static surface 3 to 10 m under it. The field's top comes from what's drawn, not from
        // colliders (a tree's leaves have none), so the caller still checks the deck is the field's top there.
        private static List<(Vector3 Deck, Vector3 Low)> AccUnderpasses(Vector3 c, float reach)
        {
            var found = new List<(Vector3 Deck, Vector3 Low, float D)>();
            bool Static(RaycastHit x) => !x.rigidbody || x.rigidbody.isKinematic;
            for (float dz = -reach; dz <= reach; dz += 3f)
                for (float dx = -reach; dx <= reach; dx += 3f)
                {
                    var p = new Vector3(c.x + dx, c.y + 200f, c.z + dz);
                    var hits = Physics.RaycastAll(p, Vector3.down, 400f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)
                        .Where(Static).OrderByDescending(x => x.point.y).ToArray();
                    if (hits.Length < 2 || hits[0].normal.y < 0.9f) continue;
                    var deck = hits[0].point;
                    bool slab = true;
                    for (int k = 0; k < 4 && slab; k++)
                    {
                        var q = deck + Quaternion.Euler(0f, k * 90f, 0f) * Vector3.forward * 1.5f;
                        var top = Physics.RaycastAll(new Vector3(q.x, p.y, q.z), Vector3.down, 400f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)
                            .Where(Static).OrderByDescending(x => x.point.y).FirstOrDefault();
                        slab = top.collider && Mathf.Abs(top.point.y - deck.y) < 0.3f && top.normal.y > 0.9f;
                    }
                    if (!slab) continue;
                    for (int i = 1; i < hits.Length; i++)
                    {
                        float gap = deck.y - hits[i].point.y;
                        if (gap < 3f) continue;
                        if (gap > 10f) break;
                        if (hits[i].normal.y > 0.9f) { found.Add((deck, hits[i].point, dx * dx + dz * dz)); break; }
                    }
                }
            var list = new List<(Vector3 Deck, Vector3 Low)>();
            foreach (var f in found.OrderBy(x => x.D))
                if (list.All(l => (new Vector2(l.Deck.x, l.Deck.z) - new Vector2(f.Deck.x, f.Deck.z)).sqrMagnitude >= 36f)) list.Add((f.Deck, f.Low));
            return list;
        }

        // ---- F5: a car under an underpass: the deck above builds as the deck round it ----
        private IEnumerator AccUnderpass(Func<Camera> Cam)
        {
            // Where to look: the village (the test's own ground), two road bridges from the island's scan (gi-2a's deck
            // hints), the city. At each, the player stands there first (its colliders load with the player), the candidates
            // are found by rays, and the state round it is read: a candidate counts only where the field's top at its deck is
            // the deck (within 0.3 m of the ray's hit). Before, a 'deck' under a tree passed while the texel read was the
            // canopy 9 m over it.
            var areas = new (string Name, Vector3 At)[]
            {
                ("village", IslandSpots.First(x => x.Name == "village").Stand),
                ("top road bridge", new Vector3(-43.5f, 40.5f, 221.5f)),
                ("small bridge", new Vector3(583.5f, 31.5f, -174f)),
                ("city", IslandSpots.First(x => x.Name == "city").Stand),
            };
            Vector3 low = default, deck = default; string where = null;
            var notes = new List<string>();
            foreach (var area in areas)
            {
                yield return MoveTo(area.At);
                yield return Wait(2f);
                var cands = AccUnderpasses(area.At, 60f);
                if (cands.Count == 0) { notes.Add($"{area.Name}: no deck 3 to 10 m over flat ground within 60 m"); continue; }
                yield return Pin(area.At + new Vector3(0f, 25f, -5f), area.At);   // over it: the fine tiles are wanted round the camera
                yield return AccWaitTiles($"F5 underpass search ({area.Name})");
                var m = AccMap($"F5 underpass search ({area.Name})", area.At, 128f);
                if (m.Px == null) { Check($"wx-acc F5 underpass: the state is read ({area.Name})", false, $"ready {AccGet<bool>("Ready")}, {AccGet<int>("Stepped")} slots stepped"); yield break; }
                var why = new List<string>();
                foreach (var cand in cands.Take(10))
                {
                    var c = AccAt(m, cand.Deck.x, cand.Deck.z);
                    if (c.r < 0f) { why.Add($"({cand.Deck.x:0}, {cand.Deck.z:0}) not in the state ({c.r:0})"); continue; }
                    if (Mathf.Abs(c.b - cand.Deck.y) > 0.3f) { why.Add($"({cand.Deck.x:0}, {cand.Deck.z:0}) deck {cand.Deck.y:0.00}, the field's top {c.b:0.00}"); continue; }
                    deck = cand.Deck; low = cand.Low; where = area.Name;
                    why.Add($"({cand.Deck.x:0}, {cand.Deck.z:0}) deck {cand.Deck.y:0.00}, the field's top {c.b:0.00}: taken");
                    break;
                }
                Info($"wx-acc F5 underpass search ({area.Name}): {cands.Count} candidates; {string.Join("; ", why)}");
                notes.Add($"{area.Name}: {cands.Count} candidates, {why.Count} read");
                if (where != null) break;
            }
            if (where == null)
            {
                Skip("wx-acc F5 underpass: a deck 3 to 10 m over flat ground that is the field's top (within 0.3 m of the ray's hit)", string.Join("; ", notes));
                yield break;
            }
            yield return MoveTo(deck + Vector3.right * 6f);
            yield return Pin(deck + new Vector3(0f, 12f, -14f), deck);
            yield return AccWaitTiles("F5 underpass");
            var car = AccSpawnCar(low, Vector3.forward);
            yield return AccUntilParked("F5 underpass", car);
            int ch = AccKind(deck) == "Snow" ? 1 : 0;
            AccReset(0f, 0f, 0f);
            yield return null; yield return null;
            yield return AccRain(120f);
            var mm = AccMap("F5 underpass", deck);
            AccProbe(mm, "the deck over the car", deck);
            AccProbe(mm, "the deck 3 m off", deck + Vector3.right * 3f);
            AccProbe(mm, "under the deck (the deck's texel; the ray from under it)", low);
            float topNow = AccAt(mm, deck.x, deck.z).b;   // the field's top there, as the step sees it
            bool isTop = Mathf.Abs(topNow - deck.y) <= 0.3f;
            var over = AccMean(mm, deck, 0f, 0.6f, ch, topNow); var round = AccMean(mm, deck, 2f, 4f, ch, topNow);
            Info($"wx-acc F5 underpass ({where}): deck at {deck} (the field's top {topNow:0.00}) over {low.y:0.0}, the car parked under it; the deck over the car {over.Mean:0.000} mm ({over.Count}), round it {round.Mean:0.000} mm ({round.Count})");
            yield return Shot("wxacc-underpass");
            Check("wx-acc F5: the deck read is the field's top (within 0.3 m of the ray's hit)", isTop, $"ray {deck.y:0.00}, the field's top {topNow:0.00}");
            Check("wx-acc F5: a car under an underpass leaves the deck above it as wet as round it (90% or more)",
                isTop && over.Count > 0 && round.Count > 0 && round.Mean > 0.02f && over.Mean >= 0.9f * round.Mean, $"{over.Mean:0.000} over the car ({over.Count}), {round.Mean:0.000} round it ({round.Count})");
        }

        // ---- F7's ground part: water stands where it can't run off ----

        // How the ground lies round each texel of a read with all eight neighbours: a plane through the 3x3 by central
        // differences, its slope and how far the neighbours stray from it. Classes, the step's way: hollow (every neighbour
        // 3 mm or more higher, the step's own test), flat (under 2%, the step's full-flow slope, within 1 cm of the plane),
        // sloped (10% to 60%, within 3 cm of the plane: a ramp, not a kerb or a ridge); texels next to a step over the
        // step's 0.4 m are left out. Sealed (porosity 0.3 or under) and porous texels apart: porous ground soaks the water
        // the classes compare.
        private sealed class AccLie
        {
            public readonly List<float> Pit = new List<float>(), Flat = new List<float>(), Slope = new List<float>();
            public int Texels, Other, Edges;
            public readonly int[] Grades = new int[8];   // slopes under 0.5, 1, 2, 5, 10, 30, 60% and over
            public static readonly string[] GradeNames = { "<0.5%", "<1%", "<2%", "<5%", "<10%", "<30%", "<60%", ">=60%" };
            public static float Med(List<float> v) { if (v.Count == 0) return -1f; var c = v.ToList(); c.Sort(); return c[c.Count / 2]; }
            public string Text => $"{Texels} texels: hollows {Med(Pit):0.000} mm ({Pit.Count}), flat {Med(Flat):0.000} ({Flat.Count}), slopes {Med(Slope):0.000} ({Slope.Count}), " +
                                  $"{Other} in between, {Edges} by a step; slopes " + string.Join(" ", GradeNames.Select((n, i) => $"{n} {Grades[i]}"));
        }

        private static (AccLie Sealed, AccLie Porous) AccClasses((Color[] Px, Vector2 Lo, float Texel, int N) m)
        {
            var sealedL = new AccLie(); var porous = new AccLie();
            float t = m.Texel;
            float[] edges = { 0.005f, 0.01f, 0.02f, 0.05f, 0.1f, 0.3f, 0.6f };
            for (int j = 1; j < m.N - 1; j++)
                for (int i = 1; i < m.N - 1; i++)
                {
                    var c = m.Px[j * m.N + i];
                    if (c.r < 0f || c.b < -10000f) continue;
                    bool all = true;
                    for (int dj = -1; dj <= 1 && all; dj++)
                        for (int di = -1; di <= 1 && all; di++)
                        {
                            var q = m.Px[(j + dj) * m.N + i + di];
                            all = q.r >= 0f && q.b > -10000f;
                        }
                    if (!all) continue;
                    var L = c.a > 0.3f ? porous : sealedL;
                    L.Texels++;
                    float H(int di, int dj) => m.Px[(j + dj) * m.N + i + di].b;
                    float gx = (H(1, 0) - H(-1, 0)) / (2f * t), gz = (H(0, 1) - H(0, -1)) / (2f * t);
                    float grade = Mathf.Sqrt(gx * gx + gz * gz);
                    float lo = float.MaxValue, step = 0f, res = 0f;
                    for (int dj = -1; dj <= 1; dj++)
                        for (int di = -1; di <= 1; di++)
                        {
                            if (di == 0 && dj == 0) continue;
                            float d = H(di, dj) - c.b;
                            lo = Mathf.Min(lo, d); step = Mathf.Max(step, Mathf.Abs(d));
                            res = Mathf.Max(res, Mathf.Abs(d - (gx * di + gz * dj) * t));
                        }
                    if (step > 0.4f) { L.Edges++; continue; }
                    int g = 0; while (g < edges.Length && grade >= edges[g]) g++;
                    L.Grades[g]++;
                    if (lo >= 0.003f) L.Pit.Add(c.r);
                    else if (grade < 0.02f && res < 0.01f) L.Flat.Add(c.r);
                    else if (grade >= 0.1f && grade <= 0.6f && res < 0.03f) L.Slope.Add(c.r);
                    else L.Other++;
                }
            return (sealedL, porous);
        }

        private IEnumerator AccHollows(Func<Camera> Cam)
        {
            // The village first; the city where the village's sealed texels don't fill a class. Run wxacc-b on 1.2 found 6521
            // sealed texels in the village's window against 1.1's 9564 (the flat ground the F5 cases stand on reads 0.70 there,
            // Snow, against 1.1's 0.15), none flat: the road by the stand rises about 10 cm in 3 m, past the step's 2%. The
            // hollows from the test's own pits (AccPits), where the slopes ran.
            bool slopesDone = false;
            var notes = new List<string>();
            string last = null;
            foreach (var name in new[] { "village", "city" })
            {
                last = name;
                var spot = IslandSpots.First(s => s.Name == name);
                yield return MoveTo(spot.Stand);
                yield return Pin(spot.Stand + Vector3.up * 30f, spot.Look);   // over the stand (the city's eye is 70 m off it): its tiles are wanted round the camera
                yield return AccWaitTiles($"F7 ({name})");
                AccReset(0f, 0f, 0f);
                yield return null; yield return null;
                yield return AccRain(300f);
                var m = AccMap($"F7 ({name})", spot.Stand, 64f);
                AccProbe(m, "the stand", spot.Stand);
                if (m.Px == null) { Check($"wx-acc F7: the state is read ({name})", false, $"ready {AccGet<bool>("Ready")}, {AccGet<int>("Stepped")} slots stepped"); yield break; }
                var (sl, po) = AccClasses(m);
                Info($"wx-acc F7 ground ({name}): after 300 s of storm, the water (median) on sealed {sl.Text}");
                Info($"wx-acc F7 ground ({name}): on porous {po.Text}; the open levels {AccGet<float>("FilmOpen"):0.000} flat, {AccGet<float>("PitOpen"):0.000} hollow");
                yield return Shot($"wxacc-hollows-{name}");
                float mf = AccLie.Med(sl.Flat), ms = AccLie.Med(sl.Slope);
                if (!slopesDone && sl.Flat.Count >= 10 && sl.Slope.Count >= 10)
                {
                    Check($"wx-acc F7: water runs off slopes (their median under the flat's; {name})", ms < mf, $"{ms:0.000} on slopes ({sl.Slope.Count}), {mf:0.000} flat ({sl.Flat.Count})");
                    slopesDone = true;
                }
                notes.Add($"{name}: {sl.Pit.Count} hollow, {sl.Flat.Count} flat, {sl.Slope.Count} sloped sealed texels");
                if (slopesDone) break;
            }
            if (!slopesDone) Skip("wx-acc F7: water runs off slopes", $"under 10 sealed flat or sloped texels: {string.Join("; ", notes)}");
            yield return AccPits(IslandSpots.First(s => s.Name == last).Stand, last);
            // The porosity case searches round the spots' stands with the colliders loaded: back to the village.
            if (last != "village") yield return MoveTo(IslandSpots.First(s => s.Name == "village").Stand);
        }

        // ---- F7's hollows, made on purpose ----
        // The game's ground is flat-shaded planes: next to no texel lies under all eight round it (run wxacc-d: none in the
        // village's or the city's 64 m, against 428 flat sealed texels in the city's). So the test lays its own on flat open
        // ground: a slab of boxes 45 cm over the ground (no body, so static and drawn into the field like any mesh; colliders
        // with no surface label, so General and sealed) with three pits 5 cm deep, each one 0.5 m texel on the state's grid
        // with the slab on all eight sides and a texel of slab between them. Its own flat top is the comparison: the same
        // surface, the same rain, the same place.
        private IEnumerator AccPits(Vector3 near, string where)
        {
            const string name = "wx-acc F7: water collects in hollows (the test's pits)";
            if (!AccFlatSpot(near, 40f, out var g)) { Skip(name, $"no flat open ground within 40 m of the {where} stand"); yield break; }
            if (_accCar) _accCar.gameObject.SetActive(false);
            float x0 = Mathf.Round((g.x - 1.25f) * 2f) / 2f, z0 = Mathf.Round((g.z - 0.25f) * 2f) / 2f;   // the first pit's corner, on the grid
            float yb = g.y + 0.40f, yr = g.y + 0.45f, xa = x0 - 1.5f, xb = x0 + 4f, za = z0 - 1.5f, zb = z0 + 2f;
            var c0 = new Vector3(x0 + 1.25f, yr, z0 + 0.25f);
            // The player off it first (it stands where the flat spot is looked for).
            yield return MoveTo(new Vector3(c0.x, g.y, za - 6f));
            var rends = _accOcc.GetType().GetField("_rends", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(_accOcc);
            int RootsWalked() => rends == null ? -1 : (int)rends.GetType().GetProperty("NewRoots").GetValue(rends);
            int rootsBefore = RootsWalked();
            var root = new GameObject("GO wx-acc pits");
            _restore.Add(() => { if (root) UnityEngine.Object.Destroy(root); });
            void Box(float ax, float az, float bx, float bz, float top, float bottom)
            {
                var c = GameObject.CreatePrimitive(PrimitiveType.Cube);
                c.transform.SetParent(root.transform, false);
                c.transform.position = new Vector3((ax + bx) / 2f, (top + bottom) / 2f, (az + bz) / 2f);
                c.transform.localScale = new Vector3(bx - ax, top - bottom, bz - az);
            }
            Box(xa, za, xb, zb, yb, g.y - 0.3f);                                   // the floor: the pits' bottom
            Box(xa, za, xb, z0, yr, yb); Box(xa, z0 + 0.5f, xb, zb, yr, yb);       // the slab before and behind the pits' row
            Box(xa, z0, x0, z0 + 0.5f, yr, yb);                                    // in the row: left of, between and right of them
            Box(x0 + 0.5f, z0, x0 + 1f, z0 + 0.5f, yr, yb);
            Box(x0 + 1.5f, z0, x0 + 2f, z0 + 0.5f, yr, yb);
            Box(x0 + 2.5f, z0, xb, z0 + 0.5f, yr, yb);
            var pits = new[] { new Vector3(x0 + 0.25f, yb, z0 + 0.25f), new Vector3(x0 + 1.25f, yb, z0 + 0.25f), new Vector3(x0 + 2.25f, yb, z0 + 0.25f) };
            Info($"wx-acc F7 pits ({where}): a slab {xb - xa:0.0} x {zb - za:0.0} m with its top at {yr:0.00} on ground at {g.y:0.00}, three pits to {yb:0.00} at z {z0:0.0}, x {x0:0.0}, {x0 + 1f:0.0}, {x0 + 2f:0.0}");
            yield return Pin(c0 + new Vector3(0f, 9f, -9f), c0);
            // The field's index finds the pits as a new root (FieldIndex.CheckRoots), then their tiles are drawn again.
            float listedIn = 0f;
            yield return WaitFor(() => { listedIn += Time.unscaledDeltaTime; return RootsWalked() > rootsBefore; }, 10f);
            yield return null; yield return null;
            Info($"wx-acc F7 pits: the field's index walked {RootsWalked() - rootsBefore} new roots within {listedIn:0.0} s");
            // Its tiles drawn again (marked as after a load) and their porosity measured again.
            var area = new Rect(xa, za, xb - xa, zb - za);
            bool drawn = false; float took = 0f;
            yield return AccRedraw(area, 60f, (d, t) => { drawn = d; took = t; });
            _accF.GetType().GetMethod("RemeasurePorosity").Invoke(_accF, null);
            yield return WaitFor(() => AccPorGet<int>("Pending") == 0, 30f);
            yield return null; yield return null;
            Info($"wx-acc F7 pits: their tiles drawn again {(drawn ? "" : "not all ")}after {took:0.0} s; the porosity's queue {AccPorGet<int>("Pending")}");
            AccReset(0f, 0f, 0f);
            yield return null; yield return null;
            yield return AccRain(300f);
            var m = AccMap("F7 pits", new Vector3(x0 + 1f, yr, z0), 12f);   // a corner on the grid: the read's texels are the state's
            if (m.Px == null) { Check("wx-acc F7 pits: the state is read", false, $"ready {AccGet<bool>("Ready")}, {AccGet<int>("Stepped")} slots stepped"); yield break; }
            for (int i = 0; i < pits.Length; i++) AccProbe(m, $"pit {i + 1}", pits[i]);
            var slab = new Vector3(c0.x, yr, za + 0.75f);
            AccProbe(m, "the slab", slab);
            var pa = pits.Select(p => AccAt(m, p.x, p.z)).ToArray(); var sa = AccAt(m, slab.x, slab.z);
            // The field must have the pits; the porosity is only reported. Run wxacc-e read one pit as porous (0.70, the snow
            // bank's label under the slab) beside two sealed ones, so the rays there are logged; a porous pit soaks up some of
            // its water but still collects (7.4 mm against the slab's 0.85), so the check reads the three pits themselves.
            bool seenRight = pa.All(c => c.r >= 0f && Mathf.Abs(c.b - yb) < 0.02f) && sa.r >= 0f && Mathf.Abs(sa.b - yr) < 0.02f;
            Check("wx-acc F7 pits: the field has them (the pits' and the slab's tops within 2 cm)", seenRight,
                $"pits' tops {string.Join(", ", pa.Select(c => c.b.ToString("0.000")))} for {yb:0.000}, the slab's {sa.b:0.000} for {yr:0.000}; porosity {string.Join(", ", pa.Select(c => c.a.ToString("0.00")))}, the slab's {sa.a:0.00}");
            for (int i = 0; i < pits.Length; i++)
            {
                if (pa[i].a <= 0.3f) continue;
                var hits = Physics.RaycastAll(new Vector3(pits[i].x, 4000f, pits[i].z), Vector3.down, 8000f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)
                    .OrderByDescending(h => h.point.y).Take(6);
                Info($"wx-acc F7 pits: pit {i + 1} reads porous ({pa[i].a:0.00}); a ray down there hits " +
                     string.Join(", ", hits.Select(h => $"'{h.collider.name}' at {h.point.y:0.000}{(h.collider.attachedRigidbody ? " (a body)" : "")}")));
            }
            var (sl, _) = AccClasses(m);
            Info($"wx-acc F7 pits ({where}): after 300 s of storm, the water (median) on sealed {sl.Text}; the open levels {AccGet<float>("FilmOpen"):0.000} flat, {AccGet<float>("PitOpen"):0.000} hollow");
            yield return Shot("wxacc-pits");
            var pw = pa.Select(c => c.r).OrderBy(v => v).ToArray();
            float mp = pw[1], mf = AccLie.Med(sl.Flat);
            Check("wx-acc F7: water collects in hollows (the test's three pits: their median over 1.5x the slab's flat top)",
                seenRight && sl.Flat.Count >= 10 && mp > 1.5f * mf,
                $"pits {string.Join(", ", pa.Select(c => c.r.ToString("0.000")))} mm (median {mp:0.000}) against {mf:0.000} on {sl.Flat.Count} sealed flat texels; {sl.Pit.Count} sealed texels classed as hollows");
            UnityEngine.Object.Destroy(root);
            yield return null;
            yield return AccRedraw(area, 30f, (d, t) => { });   // drawn again without it
        }

        // ---- F19 / F17's ground part: the edge of a weather volume that differs from the scene's default ----
        private IEnumerator AccEdge(Func<Camera> Cam)
        {
            var ws = UnitySingleton<WeatherSystem>.Instance;
            var def = ws.GetDefaultRainingType();
            Vector3 edge = default, dir = default; string inKind = null; string vol = null;
            foreach (var t in UnityEngine.Object.FindObjectsOfType<WeatherTrigger>(false))
            {
                var k = t.GetWeatherRainingType();
                if (k == def || k == WeatherRainingType.None) continue;
                var c = G14Inside(t);
                if (c == null || AccKind(c.Value) != k.ToString()) continue;
                for (int a = 0; a < 16 && vol == null; a++)
                {
                    var d = Quaternion.Euler(0f, a * 22.5f, 0f) * Vector3.forward;
                    for (float r = 10f; r <= 400f; r += 5f)
                    {
                        var p = c.Value + d * r;
                        if (AccKind(p) == k.ToString()) continue;
                        float g = Physics.Raycast(new Vector3(p.x, 400f, p.z), Vector3.down, out var gh, 800f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore) ? gh.point.y : float.NaN;
                        if (AccKind(p) == def.ToString() && !float.IsNaN(g)) { edge = new Vector3(p.x - d.x * 2.5f, g, p.z - d.z * 2.5f); dir = d; inKind = k.ToString(); vol = t.name; }
                        break;
                    }
                }
                if (vol != null) break;
            }
            if (vol == null) { Skip("wx-acc F19: the edge of a weather volume on the ground", $"no volume of another kind than the default ({def}) with an edge on ground within 400 m of its centre"); yield break; }
            yield return MoveTo(edge + Vector3.up * 2f);
            yield return Pin(edge + new Vector3(0f, 25f, 0f) - dir * 20f, edge);
            yield return AccWaitTiles("F19");
            AccReset(0f, 0f, 0f);
            yield return null; yield return null;
            yield return AccRain(240f);
            var m = AccMap("F19", edge, 96f);
            AccProbe(m, "the edge", edge);
            var prof = new List<(float T, float Snow, float Water)>();
            for (float t = -40f; t <= 40f; t += 1f)
            {
                var p = edge + dir * t;
                var c = AccAt(m, p.x, p.z);
                if (c.r >= 0f) prof.Add((t, c.g, c.r));
            }
            if (prof.Count < 40) { Skip("wx-acc F19: the profile across the edge", $"{prof.Count} texels current along 80 m"); yield break; }
            // Inside the volume is t < 0. The snow's 10% and 90% points, whichever side it lies.
            float top = prof.Max(x => x.Snow);
            bool snowOut = inKind == "Rain";
            var ordered = snowOut ? prof.OrderBy(x => x.T).ToList() : prof.OrderByDescending(x => x.T).ToList();
            float t10 = ordered.Where(x => x.Snow >= 0.1f * top).Select(x => x.T).DefaultIfEmpty(float.NaN).First();
            float t90 = ordered.Where(x => x.Snow >= 0.9f * top).Select(x => x.T).DefaultIfEmpty(float.NaN).First();
            float inside = prof.Where(x => x.T <= -25f).Select(x => x.Snow).DefaultIfEmpty(-1f).Max();
            Info($"wx-acc F19 edge of '{vol}' ({inKind} inside, {def} outside) at {edge} heading {Mathf.Atan2(dir.x, dir.z) * Mathf.Rad2Deg:0}°: snow from 10% at {t10:0} m to 90% at {t90:0} m (deepest {top:0.0} mm); 25 m or more inside {inside:0.00} mm; " +
                 string.Join(" ", prof.Where(x => ((int)x.T) % 5 == 0).Select(x => $"{x.T:0}:{x.Snow:0.0}/{x.Water:0.00}")));
            yield return Shot("wxacc-edge");
            Check("wx-acc F19: rain turns to snow over 15 m or more on the ground", top > 2f && !float.IsNaN(t10) && !float.IsNaN(t90) && Mathf.Abs(t90 - t10) >= 15f, $"{Mathf.Abs(t90 - t10):0} m, the deepest {top:0.0} mm");
            if (inKind == "Rain")
                Check("wx-acc F17: no snow builds deep in the rain zone (2% of the deepest or less, the deepest over 2 mm)", top > 2f && inside >= 0f && inside <= 0.02f * top, $"{inside:0.00} of {top:0.0} mm");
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
            foreach (var s in IslandSpots.Where(x => AccKind(x.Stand) == "Rain"))
            {
                patch = AccFindPatch(s.Stand);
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
            yield return AccWaitTiles("porosity");
            AccReset(1f, 2f, 0f);
            yield return null; yield return null;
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
            var m = AccMap("porosity", mid, 32f);
            AccProbe(m, "the road", patch.Road); AccProbe(m, "the soil", patch.Soil);
            var cr = AccAt(m, patch.Road.x, patch.Road.z); var cs = AccAt(m, patch.Soil.x, patch.Soil.z);
            Check("wx-acc porosity: rain lies on the patch (water on both points, no snow)", cr.r > 0.05f && cs.r > 0.05f && cr.g < 0.01f && cs.g < 0.01f,
                $"road {cr.r:0.000} mm water, {cr.g:0.000} mm snow; soil {cs.r:0.000} mm water, {cs.g:0.000} mm snow");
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
            Check("wx-acc porosity: the dirt darkens (by 2% or more), at least as much as the road", sRatio > 0f && rRatio > 0f && sRatio <= 0.98f && sRatio <= rRatio + 0.02f, $"soil x{sRatio:0.00}, road x{rRatio:0.00}");
        }

        // ---- costs ----
        private IEnumerator AccCosts(Func<Camera> Cam)
        {
            var upd = new List<double>(); var por = new List<double>(); var bod = new List<double>(); int stepped = 0;
            // Every slot's porosity queued again first, so the window measures throughout (run wxacc-b on 1.1 caught none,
            // 1.2 a queue left from the moves before it).
            int queued = (int)_accF.GetType().GetMethod("RemeasurePorosity").Invoke(_accF, null);
            int measured0 = AccPorGet<int>("Measured"); long texels0 = AccPorGet<long>("TexelsRead");
            for (int i = 0; i < 120; i++)
            {
                AccStep(0.1);
                yield return null;
                upd.Add(AccGet<double>("LastUpdateMs"));
                bod.Add(AccGet<double>("LastBodyMs"));
                por.Add(AccPorGet<double>("LastMs"));
                stepped = Math.Max(stepped, AccGet<int>("Stepped"));
            }
            int measured = AccPorGet<int>("Measured") - measured0; long texels = AccPorGet<long>("TexelsRead") - texels0;
            Info($"wx-acc costs: the update {upd.Average():0.000} ms mean, {upd.Max():0.000} worst on the main thread, of which the bodies {bod.Average():0.000} mean, {bod.Max():0.000} worst; the porosity {por.Average():0.000} mean, {por.Max():0.000} worst; " +
                 $"{stepped} slots stepped ({stepped * 4096} texels), {AccGet<int>("Parked")} parked bodies");
            Info($"wx-acc costs: the porosity over the window: {queued} tiles queued again, {measured} measured, {texels} texels read, " +
                 $"{(texels > 0 ? por.Sum() * 1000.0 / texels : 0):0.00} us a texel all in, {por.Count(x => x > 0.15):0} frames over 0.15 ms, {AccPorGet<int>("Pending")} tiles still queued");
            Check("wx-acc costs: the update's main-thread time stays under 0.5 ms on average", upd.Average() < 0.5, $"{upd.Average():0.000} ms");
            Check("wx-acc costs: the porosity is still measuring (it stops for good after three failed tiles in a row)", !AccPorGet<bool>("Failed"), $"failed {AccPorGet<bool>("Failed")}");
            if (queued == 0) Skip("wx-acc costs: the porosity's main-thread time in its worst frame", "no fine slot to measure again");
            else Check("wx-acc costs: the porosity's main-thread time stays under 0.3 ms in every frame, measuring all the while", por.Max() < 0.3 && texels > 0,
                       $"{por.Max():0.000} ms worst, {por.Average():0.000} mean over 120 frames, {measured} tiles and {texels} texels measured of {queued} queued");
            GpuResult on = null, off = null;
            yield return GpuProfile("wx-acc on", r => on = r);
            _accF.GetType().GetField("Enabled").SetValue(_accF, false);
            yield return GpuProfile("wx-acc off", r => off = r);
            _accF.GetType().GetField("Enabled").SetValue(_accF, true);
            if (on == null || off == null || on.Frames == 0 || off.Frames == 0) { Skip("wx-acc costs: GPU time", "the GPU timer isn't available"); yield break; }
            Info($"wx-acc costs: GPU {on.GpuMs:0.000} ms with the memory, {off.GpuMs:0.000} without (the dispatch runs before the cameras, outside these); " +
                 $"the wet pass {on.Of("GraphicsOverhaul wetness"):0.000} against {off.Of("GraphicsOverhaul wetness"):0.000} ms; frame {on.FrameMs:0.0} against {off.FrameMs:0.0} ms");
        }
    }
}
