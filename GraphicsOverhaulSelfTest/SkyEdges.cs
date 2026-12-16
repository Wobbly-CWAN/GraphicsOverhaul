// Graphics Overhaul self-test, mode sky-edges: how the sky visibility's read rebuilds a building's edge (SkyVis.cginc,
// SkyVisibility.FineEdge and CameraSide*). The field's tops are sampled at texel centres (2 m coarse, 0.25 m fine), so a wall
// at an angle to the map is a staircase, and a read that blends the texels round it leaks a half-open band inside the wall
// (the owner, 2026-12-16: "a wall which is like / where the map is |, so it's an aliasing issue"). The ways of reading it,
// each as the compose's raw view of the field's own open share (before the probes judge it):
//   coarse      the fine tops off;
//   blend       the fine tops' 2 x 2 blend (as before);
//   edge2       the 2 x 2 edge (the answers interpolated, then sharpened across the edge);
//   edge4       the 4 x 4 edge (a cubic B-spline over the answers, sharpened): the default;
//   blend+cam   the blend with each fine read moved a texel toward the camera (the owner's cheap path: the staircase falls on
//               the wall's far side, which the wall hides);
//   blend+cam2  the same at both levels (the coarse read moved 2 m);
//   edge4+cam   the 4 x 4 edge with the fine shift;
//   coarse+cam  the fine tops off, the coarse read moved 2 m (a Low path with no fine tiles at all).
// Where, at a clear noon with the linear, physical lighting:
//   1. the house the inside test finds, looking into the room (the owner's corner);
//   2. the same room from outside, through its window (where the camera-side shift should fail: the floor by the window
//      reads toward the opening);
//   3. a street beside a building whose walls run at an angle to the map, across the wall and along it (grazing);
//   4. the camera passing the window wall's line (the shift's shimmer), on the compute probe;
//   5. the GPU time of each read in the compose (GpuProfile), at the street.
// Truth: physics rays through every 4th pixel, kept where they land on a face turned up (a floor, the street): covered if a
// ray straight up meets a fixed collider within 60 m, open if not. In the house, also the probes' own judgement (where they
// cover a pixel, what they call closed). Counts per read: false open (covered, read over 0.5), false closed (open, read under
// 0.5), within the fine tops' 16 m and from 16 to 40 m; and the frame's pixels the coarse read calls plainly open (over 0.9)
// that the read closes (under 0.5), the count the coordinator asked to keep near 8 of 921,600.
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
        private sealed class SeMode
        {
            public string Name; public bool Fine; public int Edge; public float CamFine, CamCoarse;
            public SeMode(string n, bool fine, int edge, float cf, float cc) { Name = n; Fine = fine; Edge = edge; CamFine = cf; CamCoarse = cc; }
        }

        private static readonly SeMode[] SeModes =
        {
            new SeMode("coarse", false, 0, 0f, 0f),
            new SeMode("blend", true, 0, 0f, 0f),
            new SeMode("edge2", true, 1, 0f, 0f),
            new SeMode("edge4", true, 2, 0f, 0f),
            new SeMode("blend+cam", true, 0, 1f, 0f),
            new SeMode("blend+cam2", true, 0, 1f, 1f),
            new SeMode("edge4+cam", true, 2, 1f, 0f),
            new SeMode("coarse+cam", false, 0, 0f, 1f),
        };

        private void SeApply(SeMode m)
        {
            SvSet("Fine", m.Fine); SvSet("FineEdge", m.Edge); SvSet("CameraSideFine", m.CamFine); SvSet("CameraSideCoarse", m.CamCoarse);
        }

        private void SeDefaults() { SvSet("Fine", true); SvSet("FineEdge", 2); SvSet("CameraSideFine", 0f); SvSet("CameraSideCoarse", 0f); }

        /// <summary>One physics sample: its pixel, distance from the camera, and whether the sky is over it.</summary>
        private struct SeTruth { public int Px; public float Dist; public bool Covered; public Vector3 P, N; }

        private static bool SeLoose(RaycastHit h) => h.rigidbody && !h.rigidbody.isKinematic;

        private static bool SeSeeThrough(Collider c)
        {
            var r = c ? c.GetComponent<Renderer>() : null;
            if (!r) return false;
            var m = r.sharedMaterial;
            return m && (m.renderQueue >= 2500 || (m.shader && m.shader.name.IndexOf("glass", StringComparison.OrdinalIgnoreCase) >= 0));
        }

        /// <summary>The first hit along a ray that isn't a loose body (the player, a car) or see-through (glass).</summary>
        private static bool SeFirst(Vector3 from, Vector3 dir, float len, int mask, out RaycastHit hit)
        {
            hit = default;
            foreach (var h in Physics.RaycastAll(from, dir, len, mask, QueryTriggerInteraction.Ignore).OrderBy(h => h.distance))
                if (!SeLoose(h) && !SeSeeThrough(h.collider)) { hit = h; return true; }
            return false;
        }

        /// <summary>Physics truth through every step-th pixel of the view (pixel rows from the bottom, as the grabs are), and the
        /// rays that met nothing (the sky). Spread over frames.</summary>
        private IEnumerator SeTruthOf(Camera cam, int step, Action<List<SeTruth>, HashSet<int>> done)
        {
            int mask = ~((1 << 2) | (1 << 5));
            var list = new List<SeTruth>();
            var sky = new HashSet<int>();
            int w = cam.pixelWidth, h = cam.pixelHeight, n = 0;
            for (int y = step / 2; y < h; y += step)
            {
                for (int x = step / 2; x < w; x += step)
                {
                    var ray = cam.ScreenPointToRay(new Vector3(x + 0.5f, y + 0.5f, 0f));
                    int px = y * w + x;
                    if (!SeFirst(ray.origin, ray.direction, 1000f, mask, out var hit)) { sky.Add(px); continue; }
                    if (hit.distance > 40f || hit.normal.y < 0.7f) continue;
                    bool covered = SeFirst(hit.point + hit.normal * 0.05f, Vector3.up, 60f, mask, out _);
                    list.Add(new SeTruth { Px = px, Dist = hit.distance, Covered = covered, P = hit.point, N = hit.normal });
                }
                if (++n % 12 == 0) yield return null;
            }
            done(list, sky);
        }

        /// <summary>The compose's raw view of the field's own open share under a read, saved as se-name.png.</summary>
        private IEnumerator SeOpenView(Camera cam, string name, Action<Color[]> done)
        {
            SvSet("DebugView", 2);
            yield return Frames(4);
            Color[] px = null;
            yield return G3Grab(cam, CameraEvent.BeforeReflections, r => px = r);
            SvSet("DebugView", 0);
            if (px != null)
            {
                var c32 = new Color32[px.Length];
                for (int i = 0; i < px.Length; i++)
                {
                    byte b = (byte)Mathf.Clamp(Mathf.RoundToInt(px[i].r * 255f), 0, 255);
                    c32[i] = px[i].r < -0.5f ? new Color32(255, 0, 255, 255) : new Color32(b, b, b, 255);
                }
                SavePng("se-" + name, cam.pixelWidth, cam.pixelHeight, c32);
            }
            done(px);
        }

        private sealed class SeCounts
        {
            public int FalseOpenNear, FalseClosedNear, CoveredNear, OpenNear, FalseOpenFar, FalseClosedFar, CoveredFar, OpenFar;
            public int PlainClosed, Part, Geo, ProbesWrong, ProbesLeft;
            public string Say() =>
                $"within 16 m: false open {FalseOpenNear} of {CoveredNear} covered, false closed {FalseClosedNear} of {OpenNear} open; " +
                $"16 to 40 m: false open {FalseOpenFar} of {CoveredFar}, false closed {FalseClosedFar} of {OpenFar}; " +
                $"plainly open by the coarse read and closed {PlainClosed} of {Geo}; part open (0.15 to 0.85) {Part}" +
                (ProbesWrong >= 0 ? $"; of {ProbesWrong} pixels the probes call closed, left open {ProbesLeft}" : "");
        }

        /// <summary>Every read at the current view: the open share's raw view per read, counted against the physics truth, the
        /// coarse read's plain opens and (where given) the probes' judgement. Returns the counts by read name.</summary>
        private IEnumerator SeMeasure(Camera cam, string view, Func<int, bool> probesClosed, Dictionary<string, SeCounts> into)
        {
            List<SeTruth> truth = null; HashSet<int> sky = null;
            yield return SeTruthOf(cam, 4, (t, s) => { truth = t; sky = s; });
            Color[] coarse = null;
            var views = new Dictionary<string, Color[]>();
            foreach (var m in SeModes)
            {
                SeApply(m);
                yield return Wait(0.4f);
                Color[] px = null;
                yield return SeOpenView(cam, $"{view}-{m.Name.Replace('+', '-')}", r => px = r);
                if (px == null) continue;
                views[m.Name] = px;
                if (m.Name == "coarse") coarse = px;
            }
            SeDefaults();
            // The grabs' rows against the rays': the sky (no ray hit) where the compose didn't write, either way up.
            int agree = 0, agreeFlip = 0, w = cam.pixelWidth, h = cam.pixelHeight;
            if (coarse != null)
                foreach (int p in sky)
                {
                    int x = p % w, y = p / w;
                    if (coarse[p].r < -0.5f) agree++;
                    if (coarse[(h - 1 - y) * w + x].r < -0.5f) agreeFlip++;
                }
            bool flip = agreeFlip > agree;
            Info($"sky-edges {view}: {truth.Count} truth samples on faces turned up within 40 m ({truth.Count(t => t.Covered)} covered, " +
                 $"{truth.Count(t => t.Dist <= 16f)} within 16 m); sky rays {sky.Count}, the grab's sky agreeing {agree} as read, {agreeFlip} flipped{(flip ? ": rows flipped" : "")}");
            int At(int p) { int x = p % w, y = p / w; return flip ? (h - 1 - y) * w + x : p; }
            foreach (var kv in views)
            {
                var px = kv.Value;
                var c = new SeCounts { ProbesWrong = probesClosed != null ? 0 : -1 };
                foreach (var t in truth)
                {
                    float o = px[At(t.Px)].r;
                    if (o < -0.5f) continue;
                    bool near = t.Dist <= 16f;
                    if (t.Covered) { if (near) { c.CoveredNear++; if (o > 0.5f) c.FalseOpenNear++; } else { c.CoveredFar++; if (o > 0.5f) c.FalseOpenFar++; } }
                    else { if (near) { c.OpenNear++; if (o < 0.5f) c.FalseClosedNear++; } else { c.OpenFar++; if (o < 0.5f) c.FalseClosedFar++; } }
                }
                for (int i = 0; i < px.Length; i++)
                {
                    if (px[i].r < -0.5f) continue;
                    c.Geo++;
                    if (px[i].r > 0.15f && px[i].r < 0.85f) c.Part++;
                    if (coarse != null && coarse[i].r > 0.9f && px[i].r < 0.5f) c.PlainClosed++;
                    if (probesClosed != null && probesClosed(i)) { c.ProbesWrong++; if (px[i].r > 0.15f) c.ProbesLeft++; }
                }
                into[kv.Key] = c;
                Info($"sky-edges {view}, {kv.Key}: {c.Say()}");
            }
            // The default read's misses within 16 m, taken apart on the compute probe (the same read at the physics point): the
            // fine top over each, so a miss of the edge (a top over it) tells from a miss of the truth (none drawn, or under it).
            if (views.TryGetValue("edge4", out var d4))
            {
                var miss = truth.Where(t => t.Dist <= 16f && px4(t) >= -0.5f && (t.Covered ? px4(t) > 0.5f : px4(t) < 0.5f)).Take(12).ToList();
                float px4(SeTruth t) => d4[At(t.Px)].r;
                if (miss.Count > 0)
                {
                    SeDefaults();
                    var r = (Vector4[])_sv.GetType().GetMethod("At", new[] { typeof(Vector3[]), typeof(Vector3[]) })
                        .Invoke(_sv, new object[] { miss.Select(t => t.P).ToArray(), miss.Select(t => t.N).ToArray() });
                    Info($"sky-edges {view}, edge4's misses within 16 m (truth, the view's open, the probe's open, the fine top over it): " +
                         string.Join("; ", miss.Select((t, i) => $"{t.P:F2} {(t.Covered ? "covered" : "open")} {px4(t):0.00}/{r[i].y:0.00} " +
                                                                 $"{(r[i].w < -2e4 ? "no fine read" : r[i].w < -9000 ? "no top" : r[i].w.ToString("+0.00;-0.00") + " m")}")));
                }
            }
        }

        private IEnumerator SkyEdgesTest()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            _sv = ModField("_skyVis");
            _il = ModField("_interior");
            var lightOn = ModConfig("Lighting", "Enabled");
            bool loaded = clouds != null && _light1d != null && _sv != null && _il != null && SvMeter() != null && lightOn != null
                          && _sv.GetType().GetField("FineEdge") != null;
            Check("sky-edges: the mod is loaded with its lighting, sky visibility (with its edge reads) and interior probes", loaded);
            if (!loaded) yield break;
            string lightWas = lightOn.GetSerializedValue();
            _restore.Add(() =>
            {
                LightSet("Physical", false); LightSet("Linear", false);
                lightOn.SetSerializedValue(lightWas); Force(clouds, null);
                if (_sv != null) { SvSet("DebugView", 0); SeDefaults(); }
                if (_il != null) { IlSet("DebugView", 0); IlSet("ProbesJudgeOpen", true); }
                var c = IlCam();
                if (c && SvMeter() != null) SvHold(c, null);
            });
            yield return ClearWeather();
            lightOn.SetSerializedValue("true");
            Force(clouds, G1Clear);
            LightSet("Linear", true); LightSet("Physical", true);
            SvSet("Enabled", true); SvSet("Strength", 1f);
            IlSet("Enabled", true);
            SeDefaults();
            Info($"sky-edges: game {Application.version}, {Screen.width}x{Screen.height}; reads {string.Join(", ", SeModes.Select(m => m.Name))}");
            yield return SetTimeAndWait(90f);   // noon

            var village = IslandSpots[0];
            var results = new Dictionary<string, Dictionary<string, SeCounts>>();
            yield return Guard("sky-edges house", SeHouse(village, results), 420f);
            yield return Guard("sky-edges street", SeStreet(village, results), 420f);
            // Checks: the default (edge4) against the blend it replaces.
            if (results.TryGetValue("house", out var hs) && hs.ContainsKey("edge4") && hs.ContainsKey("blend"))
            {
                var e = hs["edge4"]; var b = hs["blend"];
                Check("sky-edges house: the 4 x 4 edge leaves no more of what the probes call closed open than the blend, and no more false opens on the floors within 16 m",
                      e.ProbesLeft <= b.ProbesLeft && e.FalseOpenNear <= b.FalseOpenNear,
                      $"left open of what the probes call closed: blend {b.ProbesLeft}, edge4 {e.ProbesLeft} (of {e.ProbesWrong}); false open within 16 m: blend {b.FalseOpenNear}, edge4 {e.FalseOpenNear}");
            }
            foreach (var v in new[] { "street-across", "street-along" })
                if (results.TryGetValue(v, out var ss) && ss.ContainsKey("edge4") && ss.ContainsKey("blend"))
                {
                    var e = ss["edge4"]; var b = ss["blend"];
                    Check($"sky-edges {v}: the 4 x 4 edge doesn't darken the sunlit street beside the building (false closed within 16 m and plainly open pixels closed, each at most the blend's + 8 or + 10%)",
                          e.FalseClosedNear <= b.FalseClosedNear + Math.Max(8, b.FalseClosedNear / 10) && e.PlainClosed <= b.PlainClosed + Math.Max(8, b.PlainClosed / 10),
                          $"false closed within 16 m: blend {b.FalseClosedNear}, edge4 {e.FalseClosedNear} (of {e.OpenNear}); plainly open closed: blend {b.PlainClosed}, edge4 {e.PlainClosed}");
                }
            Unpin();
        }

        // ---- 1, 2 and 4: the house, inside, through its window from outside, and the camera passing the window wall ----

        private IEnumerator SeHouse(Spot village, Dictionary<string, Dictionary<string, SeCounts>> results)
        {
            bool found = false; Vector3 house = Vector3.zero, lookIn = Vector3.zero, dir = Vector3.forward; float span = 0f;
            yield return IlFindHouse(village, "sky-edges", (f, h, l, d, n) => { found = f; house = h; lookIn = l; dir = d; span = n; });
            if (!found) yield break;
            yield return Pin(house, lookIn);
            yield return Wait(4f);
            var cam = IlCam();
            yield return IlSettle(cam, "sky-edges house", 60f);
            yield return Wait(2f);
            yield return Shot("se-house");
            // The probes' judgement on the coarse read alone: what they call closed where they have a say (IlHouseParts').
            Color[] cover = null, judged = null, coarse = null;
            SeApply(SeModes[0]);
            IlSet("ProbesJudgeOpen", false);
            yield return Wait(0.4f);
            IlSet("DebugView", 2);
            yield return Frames(4);
            yield return G3Grab(cam, CameraEvent.BeforeReflections, r => cover = r);
            IlSet("DebugView", 0);
            SvSet("DebugView", 2);
            yield return Frames(4);
            yield return G3Grab(cam, CameraEvent.BeforeReflections, r => coarse = r);
            IlSet("ProbesJudgeOpen", true);
            SvSet("DebugView", 3);
            yield return Frames(4);
            yield return G3Grab(cam, CameraEvent.BeforeReflections, r => judged = r);
            SvSet("DebugView", 0);
            SeDefaults();
            Func<int, bool> closed = null;
            if (cover != null && judged != null && coarse != null)
                closed = i => coarse[i].r > 0.15f && cover[i].r > 0.3f && 1f - (1f - judged[i].r / coarse[i].r) / cover[i].r < 0.5f;
            Check("sky-edges house: the probes' coverage and judgement were read", closed != null);
            var house1 = new Dictionary<string, SeCounts>();
            yield return SeMeasure(cam, "house", closed, house1);
            results["house"] = house1;

            // 2. Through the window from outside: the camera out past the window wall, looking back in.
            var wall = house + dir * span;
            Vector3? outEye = null;
            foreach (float d in new[] { 3f, 4.5f, 6f, 8f })
            {
                var e = wall + dir * d;
                if (Physics.CheckSphere(e, 0.3f, ~0, QueryTriggerInteraction.Ignore)) continue;
                if (SeFirst(e, Vector3.up, 60f, ~((1 << 2) | (1 << 5)), out _)) continue;
                outEye = e; break;
            }
            Info($"sky-edges window: the window wall about {wall:F1} ({span:0.0} m from the eye along {dir:F2}); outside eye {(outEye.HasValue ? outEye.Value.ToString("F1") : "none free under open sky")}");
            if (outEye.HasValue)
            {
                if (Physics.Raycast(outEye.Value + Vector3.up * 2f, Vector3.down, out var g, 12f, ~((1 << 2) | (1 << 5)), QueryTriggerInteraction.Ignore))
                    yield return MoveTo(g.point, ground: false);
                yield return Pin(outEye.Value, house + Vector3.down * 1.2f);
                yield return Wait(3f);
                yield return Shot("se-window");
                var win = new Dictionary<string, SeCounts>();
                yield return SeMeasure(cam = IlCam(), "window", null, win);
                results["window"] = win;
            }

            // 4. The camera passing the window wall's line (4 m out to 4 m in, 10 cm steps), on the compute probe: the floor within
            // 1 m inside the wall and the ground within 1 m outside it. A read that depends on the camera flips where it passes.
            var side = Vector3.Cross(Vector3.up, dir).normalized;
            var pts = new List<Vector3>(); var nrm = new List<Vector3>();
            float floorY = house.y - 1.6f + 0.02f;
            for (float d = 0.1f; d <= 1.01f; d += 0.15f)
                for (float s = -1.5f; s <= 1.51f; s += 0.5f)
                {
                    pts.Add(new Vector3(wall.x - dir.x * d + side.x * s, floorY, wall.z - dir.z * d + side.z * s)); nrm.Add(Vector3.up);
                    var o = wall + dir * (0.4f + d) + side * s;
                    if (Physics.Raycast(new Vector3(o.x, house.y + 1f, o.z), Vector3.down, out var gh, 8f, ~((1 << 2) | (1 << 5)), QueryTriggerInteraction.Ignore) && gh.normal.y > 0.7f)
                    { pts.Add(gh.point + Vector3.up * 0.02f); nrm.Add(Vector3.up); }
                }
            var at = _sv.GetType().GetMethod("At", new[] { typeof(Vector3[]), typeof(Vector3[]), typeof(Vector3?) });
            if (at != null)
            {
                foreach (var m in SeModes)
                {
                    SeApply(m);
                    float[] prev = null; int flips = 0; var flipped = new HashSet<int>();
                    for (float t = 4f; t >= -4.01f; t -= 0.1f)
                    {
                        var from = new Vector3(wall.x + dir.x * t, house.y, wall.z + dir.z * t);
                        var r = (Vector4[])at.Invoke(_sv, new object[] { pts.ToArray(), nrm.ToArray(), (Vector3?)from });
                        var cur = r.Select(v => v.y).ToArray();
                        if (prev != null) for (int i = 0; i < cur.Length; i++) if (Mathf.Abs(cur[i] - prev[i]) > 0.5f) { flips++; flipped.Add(i); }
                        prev = cur;
                    }
                    Info($"sky-edges shimmer, {m.Name}: the camera passing the window wall (81 places, 10 cm apart) over {pts.Count} points by it: {flips} flips over 0.5, at {flipped.Count} points");
                    yield return null;
                }
                SeDefaults();
            }
            else Info("sky-edges shimmer: SkyVisibility.At(points, normals, from) not found");

            yield return Pin(house, lookIn);
        }

        // ---- 3 and 5: a street beside a building at an angle to the map; the GPU time of each read ----

        private IEnumerator SeStreet(Spot village, Dictionary<string, Dictionary<string, SeCounts>> results)
        {
            yield return MoveTo(village.Stand);
            yield return Wait(2f);
            int mask = ~((1 << 2) | (1 << 5));
            int bld = LayerMask.GetMask("Building");
            // A building's collider within 90 m turned 20 to 70 degrees off the map's axes, at least 5 m across.
            Collider pick = null; float best = float.MaxValue; float yawOf = 0f;
            // Its footprint in its own frame: a box's size, or the mesh's own bounds, scaled.
            bool Footprint(Collider c, out Vector3 centre, out float alongFwd, out float alongSide)
            {
                centre = Vector3.zero; alongFwd = alongSide = 0f;
                var sc = c.transform.lossyScale;
                if (c is BoxCollider bc) { centre = c.transform.TransformPoint(bc.center); alongFwd = 0.5f * bc.size.z * Mathf.Abs(sc.z); alongSide = 0.5f * bc.size.x * Mathf.Abs(sc.x); return true; }
                if (c is MeshCollider mc && mc.sharedMesh)
                {
                    var lb = mc.sharedMesh.bounds;
                    centre = c.transform.TransformPoint(lb.center); alongFwd = lb.extents.z * Mathf.Abs(sc.z); alongSide = lb.extents.x * Mathf.Abs(sc.x);
                    return true;
                }
                return false;
            }
            Vector3 centreOf = Vector3.zero; float ext = 0f, extSide = 0f;
            foreach (var c in Physics.OverlapSphere(village.Stand, 90f, bld == 0 ? ~0 : bld, QueryTriggerInteraction.Ignore))
            {
                if (!c || c.attachedRigidbody) continue;
                float yaw = Mathf.Repeat(c.transform.eulerAngles.y, 90f);
                if (yaw < 20f || yaw > 70f) continue;
                if (!Footprint(c, out var ctr, out float ef, out float es) || ef < 2.5f || es < 2.5f || c.bounds.size.y < 2.5f) continue;
                float d = (ctr - village.Stand).sqrMagnitude;
                if (d < best) { best = d; pick = c; yawOf = yaw; centreOf = ctr; ext = ef; extSide = es; }
            }
            if (!pick) { Check("sky-edges street: a building at an angle to the map within 90 m of the village", false); yield break; }
            var tr = pick.transform;
            var fwd = Vector3.ProjectOnPlane(tr.forward, Vector3.up).normalized;
            var right = Vector3.Cross(Vector3.up, fwd).normalized;
            var bb = pick.bounds;
            bb.center = new Vector3(centreOf.x, bb.center.y, centreOf.z);
            Info($"sky-edges street: '{pick.name}' ({pick.GetType().Name}, layer {LayerMask.LayerToName(pick.gameObject.layer)}) at {centreOf:F1}, turned {yawOf:0} degrees off the axes, about {2 * extSide:0.0} x {2 * ext:0.0} m");
            // Each side's wall in turn until one has open ground in front: across (6 m out, looking at the wall's foot) and along
            // (1.5 m out past the corner, looking along the wall's foot).
            foreach (var n in new[] { fwd, -fwd, right, -right })
            {
                float e = Mathf.Abs(Vector3.Dot(n, fwd)) > 0.5f ? ext : extSide;
                float eSide = Mathf.Abs(Vector3.Dot(n, fwd)) > 0.5f ? extSide : ext;
                var t = Vector3.Cross(Vector3.up, n).normalized;
                var foot = bb.center + n * e;
                Vector3? Ground(Vector3 q) => Physics.Raycast(new Vector3(q.x, bb.max.y + 5f, q.z), Vector3.down, out var g, bb.size.y + 30f, mask, QueryTriggerInteraction.Ignore)
                                             && g.normal.y > 0.7f && !SeFirst(g.point + Vector3.up * 0.1f, Vector3.up, 60f, mask, out _) ? g.point : (Vector3?)null;
                var across = Ground(foot + n * 6f + t * 2f);
                var along = Ground(foot + n * 1.5f + t * (eSide + 6f));
                if (!across.HasValue || !along.HasValue) continue;
                var footG = Ground(foot + n * 0.6f) ?? new Vector3(foot.x, across.Value.y, foot.z);
                Info($"sky-edges street: the wall facing {n:F2}, its foot about {foot:F1}; across from {across.Value:F1}, along from {along.Value:F1}");
                yield return MoveTo(across.Value + Vector3.up * 0.1f, ground: false);
                var eyeA = across.Value + Vector3.up * 1.6f;
                yield return Pin(eyeA, footG - t * 1f);
                yield return Wait(3f);
                var cam = IlCam();
                yield return Shot("se-street-across");
                var acrossR = new Dictionary<string, SeCounts>();
                yield return SeMeasure(cam, "street-across", null, acrossR);
                results["street-across"] = acrossR;

                // 5. The GPU time of each read here (the compose's buffer).
                const string pass = "GraphicsOverhaul GTAO";
                var gpu = new List<string>();
                double baseMs = -1;
                foreach (var m in SeModes)
                {
                    if (m.Name == "edge2" || m.Name == "blend+cam2") continue;
                    SeApply(m);
                    yield return Wait(0.5f);
                    GpuResult g = null;
                    yield return GpuProfile($"sky-edges street, {m.Name}", r => g = r, 120);
                    if (g == null || g.Frames == 0) { gpu.Add($"{m.Name} not measured"); continue; }
                    double ms = g.Of(pass);
                    if (m.Name == "blend") baseMs = ms;
                    gpu.Add($"{m.Name} {ms:0.000} ms");
                }
                SeDefaults();
                double scale = 3440.0 * 1440.0 / ((double)cam.pixelWidth * cam.pixelHeight);
                Info($"sky-edges street: the AO and compose buffer by read at {cam.pixelWidth}x{cam.pixelHeight} (x {scale:0.0} for 3440x1440): {string.Join(", ", gpu)}");

                yield return MoveTo(along.Value + Vector3.up * 0.1f, ground: false);
                var eyeB = along.Value + Vector3.up * 1.6f;
                yield return Pin(eyeB, footG - t * (eSide + 4f));
                yield return Wait(3f);
                yield return Shot("se-street-along");
                var alongR = new Dictionary<string, SeCounts>();
                yield return SeMeasure(cam = IlCam(), "street-along", null, alongR);
                results["street-along"] = alongR;
                yield break;
            }
            Check("sky-edges street: a wall of it with open ground in front, across and along", false);
        }
    }
}
