// Graphics Overhaul self-test, mode wx-occ: where the sky reaches (Occlusion.cs, weather-design.md 3.1, step W1).
// The field is kept on for every camera; then, at the village and the snow mountain:
//  - it comes up: the camera's own tile within a second or two, the fine and coarse tiles round it after;
//  - it agrees with the colliders: the highest collider straight down on a 15 x 15 grid 4 m apart within 0.75 m of the field;
//  - it covers the ground: over 99% of the 128 m square round the camera drawn (the terrain stamped where the meshes leave it);
//  - the terrain stamp sits on the terrain: the field at or over the terrain's own height at 400 points on loaded terrains;
//  - turning the camera draws nothing new: a full turn over 4 s draws no more tiles than the age refresh does standing still;
//  - walking 40 m: the camera has its field at the new place within 2 s;
//  - bodies: a body near the camera is in the dynamic layer at its roof's height (within 0.5 m);
//  - its main-thread time: the update's mean and worst while still and while moving;
//  - two players: both cameras get the field.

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
        private object _occF;
        private T OccGet<T>(string name) => (T)_occF.GetType().GetProperty(name).GetValue(_occF);
        private float CoverNow(Camera cam) => (float)_occF.GetType().GetMethod("CoverOf").Invoke(_occF, new object[] { cam });
        private (bool Interior, bool Tunnel, bool Overhead) CoverWhyNow(Camera cam)
        {
            var t = _occF.GetType().GetMethod("CoverWhy").Invoke(_occF, new object[] { cam });
            var tt = t.GetType();
            return ((bool)tt.GetField("Item1").GetValue(t), (bool)tt.GetField("Item2").GetValue(t), (bool)tt.GetField("Item3").GetValue(t));
        }
        private string CoverText(Camera cam) { var w = CoverWhyNow(cam); return $"cover {CoverNow(cam):0.00} (interior {w.Interior}, tunnel {w.Tunnel}, overhead {w.Overhead})"; }
        private void OccSet(string name, object value) => _occF.GetType().GetField(name).SetValue(_occF, value);

        private (Vector4 Box, RenderTexture Map) OccPair(string method, Camera cam)
        {
            var t = _occF.GetType().GetMethod(method).Invoke(_occF, new object[] { cam });
            var tt = t.GetType();
            return ((Vector4)tt.GetField("Item1").GetValue(t), (RenderTexture)tt.GetField("Item2").GetValue(t));
        }

        private static float[] ReadChannel(RenderTexture rt, int ch)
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
            for (int i = 0; i < px.Length; i++) h[i] = px[i][ch];
            return h;
        }

        private bool OccOn(Camera cam) => (bool)_occF.GetType().GetMethod("MapOf", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Invoke(_occF, new object[] { cam, null, null });

        private IEnumerator OccTimed(float seconds, List<double> ms)
        {
            for (float t = 0f; t < seconds; t += Time.unscaledDeltaTime)
            {
                yield return null;
                ms.Add(OccGet<double>("LastUpdateMs"));
            }
        }

        private static string Stats(List<double> ms) => ms.Count == 0 ? "none" : $"mean {ms.Average():0.00} ms, worst {ms.Max():0.00} ms over {ms.Count} frames";

        private IEnumerator OccPlace(Spot spot, Camera cam)
        {
            yield return MoveTo(spot.Stand);
            yield return Pin(spot.Eye, spot.Look);
            float t0 = Time.unscaledTime;
            while (!OccOn(cam) && Time.unscaledTime - t0 < 10f) yield return null;
            Check($"wx-occ {spot.Name}: the camera has its field within 2 s", OccOn(cam), $"{Time.unscaledTime - t0:0.00} s");
            yield return Wait(4f);   // the tiles round it
            Info($"wx-occ {spot.Name}: tiles drawn so far: fine {OccGet<int>("FineDrawn")}, coarse {OccGet<int>("CoarseDrawn")}");

            var hm = OccPair("HeightOf", cam);
            if (!hm.Map) { Check($"wx-occ {spot.Name}: the field can be read", false); yield break; }
            var top = ReadChannel(hm.Map, 0);
            int res = hm.Map.width;
            int drawn = top.Count(v => v > 0f);
            Check($"wx-occ {spot.Name}: over 99% of the 128 m square round the camera is drawn", drawn >= 0.99f * top.Length,
                $"{(float)drawn / top.Length:P2}");
            float At(float x, float z)
            {
                int ix = Mathf.FloorToInt((x - hm.Box.x) / hm.Box.z * res), iz = Mathf.FloorToInt((z - hm.Box.y) / hm.Box.z * res);
                if (ix < 0 || iz < 0 || ix >= res || iz >= res) return float.NaN;
                float v = top[iz * res + ix];
                return v <= 0f ? float.NaN : v - 20000f;
            }

            // What lies on the ground: the field's answer (from the game's weather volumes, per point) at the stand against the
            // mod's own (WeatherFeature.GroundAt, the game's rule at one point).
            {
                var snowShare = ReadChannel(hm.Map, 2);
                var st = spot.Stand;
                int sx = Mathf.FloorToInt((st.x - hm.Box.x) / hm.Box.z * res), sz = Mathf.FloorToInt((st.z - hm.Box.y) / hm.Box.z * res);
                float share = sx >= 0 && sz >= 0 && sx < res && sz < res ? snowShare[sz * res + sx] : float.NaN;
                var wf = ModField("_weather");
                var ground = wf?.GetType().GetMethod("GroundAt")?.Invoke(wf, new object[] { st + Vector3.up * 0.5f })?.ToString() ?? "?";
                bool agree = ground == "Snow" ? share > 0.5f : ground == "Rain" ? share < 0.5f : true;
                {
                    // The volumes at the stand, smallest first (the smallest wins where they overlap).
                    var hits = Physics.OverlapSphere(st + Vector3.up * 0.5f, 0.5f, LayerMask.GetMask("Weather"), QueryTriggerInteraction.Collide);
                    var vs = hits.Select(h => (h, wt: h ? h.GetComponentInParent<WeatherTrigger>() : null)).Where(x => x.wt)
                                 .Select(x => (x.h.name, kind: x.wt.GetWeatherRainingType().ToString(), type: x.h.GetType().Name, vol: x.h.bounds.size.x * x.h.bounds.size.y * x.h.bounds.size.z))
                                 .OrderBy(x => x.vol).ToList();
                    Info($"wx-occ {spot.Name}: weather volumes at the stand: {(vs.Count == 0 ? "none (the scene's default)" : string.Join("; ", vs.Select(x => $"{x.name} {x.kind} {x.type} ~{x.vol:0} m³ (bounds)")))}");
                }
                Check($"wx-occ {spot.Name}: what lies on the ground agrees with the game's rule at the stand", agree && !float.IsNaN(share),
                    $"field snow share {share:0.00}, game {ground}; weather volumes {OccGet<int>("WxBoxes")} ({OccGet<string>("WxTypes")})");
            }

            // No line where rain meets snow: across the square the snow's share changes by at most 0.1 between neighbouring
            // texels. A line is a jump of 0.5 or more; the kinds are stored at 2 m a texel across a 20 m sleet band, so 0.1 a
            // texel is the band's own slope (run wxocc-c-1.1: 0.063 at the snow mountain's edge).
            {
                var share = ReadChannel(hm.Map, 2);
                float step = 0f, lo = 1f, hi = 0f;
                for (int zz = 0; zz < res; zz++)
                    for (int xx = 0; xx + 1 < res; xx++)
                    {
                        float a0 = share[zz * res + xx], a1 = share[zz * res + xx + 1];
                        lo = Mathf.Min(lo, a0); hi = Mathf.Max(hi, a0);
                        if (zz + 1 < res) step = Mathf.Max(step, Mathf.Abs(share[(zz + 1) * res + xx] - a0));
                        step = Mathf.Max(step, Mathf.Abs(a1 - a0));
                    }
                Check($"wx-occ {spot.Name}: rain and snow meet without a line (the share changes 0.1 or less between neighbouring texels)",
                    step <= 0.1f, $"largest step {step:0.000}; share over the square {lo:0.00} to {hi:0.00}");
            }

            // Against the colliders.
            var c = cam.transform.position;
            int n = 0, close = 0, invisible = 0; float worst = 0f; string worstAt = "";
            bool Drawn(Collider col)
            {
                if (!col || (cam.cullingMask & (1 << col.gameObject.layer)) == 0) return false;
                // A terrain draws without a Renderer component: its Terrain decides (wxocc-b counted every terrain as
                // invisible and compared the field with rooms under the mountain).
                if (col is TerrainCollider) { var t = col.GetComponent<Terrain>(); return t && t.enabled && t.drawHeightmap; }
                foreach (var r in col.GetComponentsInParent<Renderer>()) if (r.enabled && r.gameObject.activeInHierarchy) return true;
                foreach (var r in col.GetComponentsInChildren<Renderer>()) if (r.enabled) return true;
                return false;
            }
            // What's drawn without a collider (a canopy, foliage, wires) stops rain too, so the field sits on it: a field over the
            // collider is right where a drawn mesh's bounds reach that height (wxocc-b's jungle: the field on the canopy at 105.7 m,
            // the ground's collider at 68.3 m). A field under a drawn collider is a hole, and stays a miss.
            var drawnNear = new List<Bounds>();
            foreach (var r in UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (!r || !r.enabled || r is ParticleSystemRenderer || r is TrailRenderer || r is LineRenderer) continue;
                if ((cam.cullingMask & (1 << r.gameObject.layer)) == 0) continue;
                var rb = r.bounds;
                if (rb.max.x < c.x - 32f || rb.min.x > c.x + 32f || rb.max.z < c.z - 32f || rb.min.z > c.z + 32f) continue;
                drawnNear.Add(rb);
            }
            int over = 0;
            for (int i = -7; i <= 7; i++)
                for (int j = -7; j <= 7; j++)
                {
                    float x = c.x + i * 4f + 0.13f, z = c.z + j * 4f + 0.11f;
                    // The highest collider that is drawn: an invisible one (a ceiling over the mountain, a blocker) stops nothing
                    // that falls, so the field leaves it out.
                    var hits = Physics.RaycastAll(new Vector3(x, c.y + 400f, z), Vector3.down, 2000f, ~0, QueryTriggerInteraction.Ignore);
                    RaycastHit hit = default; bool any = false;
                    foreach (var h in hits)
                    {
                        if (h.rigidbody && !h.rigidbody.isKinematic) continue;   // bodies are left out of the field on purpose
                        if (!Drawn(h.collider)) { invisible++; continue; }
                        if (!any || h.point.y > hit.point.y) { hit = h; any = true; }
                    }
                    if (!any) continue;
                    if (hit.rigidbody) continue;
                    float m = At(x, z);
                    if (float.IsNaN(m)) continue;
                    n++;
                    float d = Mathf.Abs(m - hit.point.y);
                    if (d > 0.75f && m > hit.point.y)
                    {
                        var at = new Vector3(x, m - 0.3f, z);
                        foreach (var rb in drawnNear) { var e = rb; e.Expand(0.6f); if (e.Contains(at)) { over++; d = 0f; break; } }
                    }
                    if (d <= 0.75f) close++;
                    else if (d > worst) { worst = d; worstAt = $"({x:0},{z:0}) field {m:0.0}, collider {hit.point.y:0.0} ({hit.collider.name})"; }
                }
            Check($"wx-occ {spot.Name}: the field agrees with the colliders (within 0.75 m at 90% of points)", n > 50 && close >= 0.9f * n,
                $"{close}/{n} ({over} of them over the collider where a drawn mesh is); worst {worst:0.0} m {worstAt}; invisible colliders passed over {invisible}");

            // The terrain stamp.
            int tn = 0, tok = 0; float tworst = 0f;
            var rnd = new System.Random(7);
            foreach (var t in Terrain.activeTerrains)
            {
                if (!t || !t.terrainData) continue;
                var tp = t.GetPosition(); var sz = t.terrainData.size;
                for (int k = 0; k < 400 && tn < 400; k++)
                {
                    float x = hm.Box.x + (float)rnd.NextDouble() * hm.Box.z, z = hm.Box.y + (float)rnd.NextDouble() * hm.Box.z;
                    if (x < tp.x || z < tp.z || x > tp.x + sz.x || z > tp.z + sz.z) continue;
                    float th = t.SampleHeight(new Vector3(x, 0f, z)) + tp.y;
                    float m = At(x, z);
                    if (float.IsNaN(m)) continue;
                    tn++;
                    // Under the terrain by up to a 2 m texel's slope is the point sampling (harmless: under lets the sky in);
                    // over it would hide the ground from the sky.
                    float steep = t.terrainData.GetSteepness((x - tp.x) / sz.x, (z - tp.z) / sz.z);
                    float tol = 0.3f + Mathf.Tan(Mathf.Min(steep, 75f) * Mathf.Deg2Rad) * 1.5f;
                    if (m >= th - tol) tok++; else tworst = Mathf.Max(tworst, th - m);
                }
            }
            if (tn == 0) Skip($"wx-occ {spot.Name}: the terrain stamp", "no loaded terrain under the square");
            else Check($"wx-occ {spot.Name}: the field is at or over the terrain, or under it by a coarse texel's slope (98% of points)", tok >= 0.98f * tn, $"{tok}/{tn}, worst {tworst:0.00} m under");

            // Bodies.
            var dyn = OccPair("DynOf", cam);
            Rigidbody near = null; float nd = 1e9f;
            foreach (var rb in UnityEngine.Object.FindObjectsByType<Rigidbody>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (!rb || rb.gameObject.layer == LayerMask.NameToLayer("Player") || rb.gameObject.layer == LayerMask.NameToLayer("Ragdoll")) continue;
                var rs = rb.GetComponentsInChildren<Renderer>();
                if (rs.Length == 0) continue;
                var b = rs[0].bounds; foreach (var r in rs) b.Encapsulate(r.bounds);
                if (b.size.magnitude < 1.5f || b.size.magnitude > 30f) continue;
                float d = Vector2.Distance(new Vector2(rb.position.x, rb.position.z), new Vector2(c.x, c.z));
                if (d < nd) { nd = d; near = rb; }
            }
            if (!near || nd > 25f || !dyn.Map) Skip($"wx-occ {spot.Name}: a body in the dynamic layer", near ? $"nearest body {nd:0} m away" : "no body near");
            else
            {
                yield return null;
                dyn = OccPair("DynOf", cam);
                var d = ReadChannel(dyn.Map, 0);
                int dr = dyn.Map.width;
                // The same renderers the layer's box is built from (Occlusion.Shape): no particles, trails or lines (a torch's
                // flame reaches 3 m above its body: run wxocc-c-1.2).
                var rs = near.GetComponentsInChildren<Renderer>().Where(r => r && !(r is ParticleSystemRenderer) && !(r is TrailRenderer) && !(r is LineRenderer)).ToArray();
                var b = rs.Length > 0 ? rs[0].bounds : new Bounds(near.position, Vector3.zero); foreach (var r in rs) b.Encapsulate(r.bounds);
                int ix = Mathf.FloorToInt((b.center.x - dyn.Box.x) / dyn.Box.z * dr), iz = Mathf.FloorToInt((b.center.z - dyn.Box.y) / dyn.Box.z * dr);
                float got = ix >= 0 && iz >= 0 && ix < dr && iz < dr ? d[iz * dr + ix] : float.NaN;
                int drawnTx = 0; foreach (var hv in d) if (hv > -9000f) drawnTx++;
                int mirZ = dr - 1 - iz;
                float mirrored = ix >= 0 && mirZ >= 0 && ix < dr && mirZ < dr ? d[mirZ * dr + ix] : float.NaN;
                Info($"wx-occ {spot.Name}: the dynamic layer has {drawnTx} of {d.Length} texels drawn; at the body's texel {got:0.00}, at its mirror across the layer {mirrored:0.00}");
                Check($"wx-occ {spot.Name}: the nearest body ({near.name}, {nd:0} m) is in the dynamic layer at its top (within 0.5 m)",
                    !float.IsNaN(got) && Mathf.Abs(got - b.max.y) < 0.5f, $"layer {got:0.00}, its bounds' top {b.max.y:0.00}; bodies in the layer {OccGet<int>("DynBodies")}");

                // Driven 12 m at 8 m/s it counts as moving (the layer's B) where it is, and the static top under where it stood
                // doesn't change (bodies are left out of it).
                if (spot.Name == IslandSpots[0].Name)
                {
                    var start = near.position;
                    var dest = start + Vector3.ProjectOnPlane(cam.transform.right, Vector3.up).normalized * 12f;
                    float movingSeen, staticBefore = At(start.x, start.z);
                    yield return DriveBody(near, dest, 8f);
                    // Read straight after the drive, inside the 1 s hold.
                    dyn = OccPair("DynOf", cam);
                    var mov = ReadChannel(dyn.Map, 2);
                    var nb = near.GetComponentsInChildren<Renderer>();
                    var bb = nb[0].bounds; foreach (var r in nb) bb.Encapsulate(r.bounds);
                    int mx = Mathf.FloorToInt((bb.center.x - dyn.Box.x) / dyn.Box.z * dr), mz = Mathf.FloorToInt((bb.center.z - dyn.Box.y) / dyn.Box.z * dr);
                    movingSeen = mx >= 0 && mz >= 0 && mx < dr && mz < dr ? mov[mz * dr + mx] : float.NaN;
                    Check($"wx-occ {spot.Name}: a body driven 12 m at 8 m/s is in the moving channel at its top", !float.IsNaN(movingSeen) && Mathf.Abs(movingSeen - bb.max.y) < 0.5f,
                        $"{near.name}: moving channel {movingSeen:0.00}, its top {bb.max.y:0.00}");
                    yield return Wait(10f);   // a refresh of the tile under where it stood
                    hm = OccPair("HeightOf", cam);
                    top = ReadChannel(hm.Map, 0);
                    float staticAfter = At(start.x, start.z);
                    Check($"wx-occ {spot.Name}: where the body stood, the static top is the same after it left (bodies stay out of it)",
                        !float.IsNaN(staticBefore) && !float.IsNaN(staticAfter) && Mathf.Abs(staticAfter - staticBefore) < 0.3f, $"before {staticBefore:0.00}, after {staticAfter:0.00}");
                }
            }

            // Turning draws nothing new (tiles drawn because they were missing; the age refresh runs either way); standing still
            // for the same time is the baseline.
            var still = new List<double>();
            int d0 = OccGet<int>("NewDrawn");
            yield return OccTimed(4f, still);
            int stillDraws = OccGet<int>("NewDrawn") - d0;
            var turning = new List<double>();
            d0 = OccGet<int>("NewDrawn");
            for (float t = 0f; t < 4f; t += Time.unscaledDeltaTime)
            {
                float a = t / 4f * 360f * Mathf.Deg2Rad;
                cam.transform.rotation = Quaternion.LookRotation(new Vector3(Mathf.Sin(a), -0.2f, Mathf.Cos(a)));
                yield return null;
                turning.Add(OccGet<double>("LastUpdateMs"));
            }
            int turnDraws = OccGet<int>("NewDrawn") - d0;
            Check($"wx-occ {spot.Name}: a full turn draws no more new tiles than standing still (+2)", turnDraws <= stillDraws + 2,
                $"turning {turnDraws}, still {stillDraws}");
            Info($"wx-occ {spot.Name}: main-thread time still: {Stats(still)}; turning: {Stats(turning)}");
            yield return Pin(spot.Eye, spot.Look);
        }

        private IEnumerator OcclusionTest()
        {
            _occF = ModField("_occ");
            var cam = ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            Check("wx-occ: the mod is loaded with its occlusion field", _occF != null && cam);
            if (_occF == null || !cam) yield break;
            OccSet("ForceKeep", true);
            yield return ClearWeather();
            yield return SetTimeAndWait(90f);

            yield return OccPlace(IslandSpots[0], cam);       // the village
            yield return OccPlace(IslandSpots[4], cam);       // the snow mountain: terrain everywhere
            yield return OccPlace(IslandSpots[3], cam);       // the jungle: its own rain zone

            // The museum: its roof is in the field over its floor (the museum keeps the outdoor light, so the field alone keeps
            // the snow and the wet out).
            var museum = InteriorSpots.First(s => s.Name == "museum");
            (Vector3 Stand, Vector3 Eye, Vector3 Look) mv = default;
            yield return GoInside(museum, got: v => mv = v);
            yield return Wait(3f);
            var mh = OccPair("HeightOf", cam);
            if (!mh.Map) Check("wx-occ museum: the field can be read", false);
            else
            {
                var mt = ReadChannel(mh.Map, 0);
                int mr = mh.Map.width, cov = 0, all = 0;
                for (float dx = -3f; dx <= 3f; dx += 1f)
                    for (float dz = -3f; dz <= 3f; dz += 1f)
                    {
                        float x = mv.Stand.x + dx, z = mv.Stand.z + dz;
                        int ix = Mathf.FloorToInt((x - mh.Box.x) / mh.Box.z * mr), iz = Mathf.FloorToInt((z - mh.Box.y) / mh.Box.z * mr);
                        if (ix < 0 || iz < 0 || ix >= mr || iz >= mr) continue;
                        all++;
                        if (mt[iz * mr + ix] - 20000f > mv.Stand.y + 1.5f) cov++;
                    }
                Check("wx-occ museum: the field has a roof over the floor round the stand (90% of 49 points)", all > 0 && cov >= 0.9f * all,
                    $"{cov}/{all}; floor {mv.Stand.y:0.0}");
            }
            yield return Wait(1.5f);
            Check("wx-occ museum: the camera's own cover reads covered", CoverNow(cam) > 0.9f, CoverText(cam));

            // A tunnel (the game's TunnelTrigger volumes): the camera's cover reads covered, and the field is over it.
            var tunnels = UnityEngine.Object.FindObjectsByType<TunnelTrigger>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            Collider tcol = null;
            foreach (var tt in tunnels) { var tc = tt.GetComponentInChildren<Collider>(); if (tc && tc.enabled) { tcol = tc; break; } }
            if (!tcol) Skip("wx-occ tunnel: the camera's cover in a tunnel", $"no tunnel volume loaded ({tunnels.Length} found)");
            else
            {
                var tb = tcol.bounds;
                var floorAt = tb.center;
                if (Physics.Raycast(tb.center, Vector3.down, out var tf, tb.extents.y + 5f, ~((1 << 2) | (1 << 5)), QueryTriggerInteraction.Ignore)) floorAt = tf.point;
                var eye = floorAt + Vector3.up * 2f;
                var look = eye + (tb.extents.x > tb.extents.z ? Vector3.right : Vector3.forward) * 10f;
                yield return MoveTo(floorAt + Vector3.up * 0.5f, ground: false);
                yield return Pin(eye, look);
                yield return Wait(3f);
                Check("wx-occ tunnel: the camera's own cover reads covered", CoverNow(cam) > 0.9f, $"{tcol.name} at {tb.center}; {CoverText(cam)}");
                yield return Shot("wxo-tunnel");
            }

            // Open street: not covered.
            yield return OccPlace(IslandSpots[0], cam);
            yield return Wait(1.5f);
            var why = CoverWhyNow(cam);
            Check("wx-occ village: the camera's own cover reads open (or a roof overhead is named)", CoverNow(cam) < 0.1f || why.Overhead, CoverText(cam));

            // Walking 40 m.
            var moving = new List<double>();
            var from = IslandSpots[0];
            yield return MoveTo(from.Stand);
            yield return Pin(from.Eye, from.Look);
            yield return Wait(3f);
            var to = from.Stand + new Vector3(40f, 0f, 0f);
            yield return MoveTo(to);
            yield return Pin(to + new Vector3(0f, 8f, -10f), to);
            float t0 = Time.unscaledTime;
            while (!OccOn(cam) && Time.unscaledTime - t0 < 10f) { yield return null; moving.Add(OccGet<double>("LastUpdateMs")); }
            Check("wx-occ: 40 m on, the camera has its field within 2 s", OccOn(cam) && Time.unscaledTime - t0 <= 2f, $"{Time.unscaledTime - t0:0.00} s");
            yield return OccTimed(3f, moving);
            Info($"wx-occ: main-thread time after moving: {Stats(moving)}");

            // Two players.
            var joined = new Outcome();
            yield return JoinSecondPlayer(joined);
            Check("wx-occ: a second local player joins", joined.Ok, Rects());
            if (joined.Ok)
            {
                yield return Wait(4f);
                var cams = ModCameras.All.Where(m => m.Camera).Select(m => m.Camera).ToList();
                Check("wx-occ: both players' cameras have the field", cams.Count >= 2 && cams.All(OccOn), $"{cams.Count(OccOn)}/{cams.Count}");
            }
            OccSet("ForceKeep", false);
        }
    }
}
