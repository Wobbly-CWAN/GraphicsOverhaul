// Graphics Overhaul self-test, mode sky-edges: how the sky visibility's read rebuilds a building's edge (SkyVis.cginc,
// GO_SkyFineOpen). The field's tops are sampled at texel centres (2 m coarse, 0.25 m fine), so a wall at an angle to the map
// is a staircase (the owner, 2026-12-16: "a wall which is like / where the map is |, so it's an aliasing issue"); near the
// camera, where a read straddles a height step, the fine tops' bilinear answers rebuild the wall's line. Two reads, each as the
// compose's raw view of the field's own open share (before the probes judge it):
//   coarse   the fine tops off;
//   fine     the default (the fine tops where a read straddles a step, within 16 to 22 m).
// The options measured against it on 2026-12-16 (commit 1664531: a 4 x 4 B-spline over the answers, sharpening across the
// edge, a read moved toward the camera at either level) did no better and were taken out.
// Where, at a clear noon with the linear, physical lighting:
//   1. the house the inside test finds, looking into the room (the owner's corner);
//   2. the same room from outside, through its window;
//   3. a street beside a building whose walls run at an angle to the map, across the wall and along it (grazing);
//   4. the GPU time of each read in the compose (GpuProfile), at the street.
// Truth: physics rays through every 4th pixel, kept where they land on a face turned up (a floor, the street): covered if a
// ray straight up meets a fixed collider within 60 m, open if not. In the house, also the probes' own judgement (where they
// cover a pixel, what they call closed). Counts per read: false open (covered, read over 0.5), false closed (open, read under
// 0.5), within the fine tops' 16 m and from 16 to 40 m; and the frame's pixels the coarse read calls plainly open (over 0.9)
// that the read closes (under 0.5).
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
        /// <summary>The reads compared: the fine tops off, and on (the default).</summary>
        private static readonly string[] SeReads = { "coarse", "fine" };

        private void SeApply(string read) => SvSet("Fine", read != "coarse");

        private void SeDefaults() => SvSet("Fine", true);

        /// <summary>One physics sample: its pixel, distance from the camera, whether the sky is over it, and what covers it
        /// (the collider's name, with "no renderer" where nothing of it is drawn, so the field can't know it).</summary>
        private struct SeTruth { public int Px; public float Dist; public bool Covered; public Vector3 P, N; public string Cover; }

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
                    bool covered = SeFirst(hit.point + hit.normal * 0.05f, Vector3.up, 60f, mask, out var up);
                    string cover = covered ? $"'{up.collider.name}' {up.distance:0.0} m up{(up.collider.GetComponentInParent<Renderer>() || up.collider.GetComponentInChildren<Renderer>() ? "" : ", no renderer")}" : null;
                    list.Add(new SeTruth { Px = px, Dist = hit.distance, Covered = covered, P = hit.point, N = hit.normal, Cover = cover });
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
            foreach (var m in SeReads)
            {
                SeApply(m);
                yield return Wait(0.4f);
                Color[] px = null;
                yield return SeOpenView(cam, $"{view}-{m}", r => px = r);
                if (px == null) continue;
                views[m] = px;
                if (m == "coarse") coarse = px;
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
            // fine top over each, so a miss of the edge (a top over it) tells from a miss of the truth (none drawn, or under it),
            // and what physics found over the covered ones.
            if (views.TryGetValue("fine", out var dF))
            {
                var miss = truth.Where(t => t.Dist <= 16f && pxF(t) >= -0.5f && (t.Covered ? pxF(t) > 0.5f : pxF(t) < 0.5f)).ToList();
                float pxF(SeTruth t) => dF[At(t.Px)].r;
                if (miss.Count > 0)
                {
                    var covers = miss.Where(t => t.Covered).GroupBy(t => t.Cover.Split('\'')[1]).OrderByDescending(g => g.Count())
                                     .Select(g => $"'{g.Key}' {g.Count()}{(g.First().Cover.EndsWith("no renderer") ? " (no renderer)" : "")}").Take(6).ToList();
                    var few = miss.Take(12).ToList();
                    SeDefaults();
                    var r = (Vector4[])_sv.GetType().GetMethod("At", new[] { typeof(Vector3[]), typeof(Vector3[]) })
                        .Invoke(_sv, new object[] { few.Select(t => t.P).ToArray(), few.Select(t => t.N).ToArray() });
                    Info($"sky-edges {view}, the fine read's misses within 16 m: {miss.Count}; what covers the false opens: " +
                         (covers.Count > 0 ? string.Join(", ", covers) : "none") + "; the first (truth, the view's open, the probe's open, the fine top over it): " +
                         string.Join("; ", few.Select((t, i) => $"{t.P:F2} {(t.Covered ? "covered by " + t.Cover : "open")} {pxF(t):0.00}/{r[i].y:0.00} " +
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
                          && _sv.GetType().GetField("Fine") != null;
            Check("sky-edges: the mod is loaded with its lighting, sky visibility (with its fine read) and interior probes", loaded);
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
            Info($"sky-edges: game {Application.version}, {Screen.width}x{Screen.height}; reads {string.Join(", ", SeReads)}");
            yield return SetTimeAndWait(90f);   // noon

            var village = IslandSpots[0];
            var results = new Dictionary<string, Dictionary<string, SeCounts>>();
            yield return Guard("sky-edges house", SeHouse(village, results), 420f);
            yield return Guard("sky-edges street", SeStreet(village, results), 420f);
            // Checks: the fine read (the default) against the coarse.
            if (results.TryGetValue("house", out var hs) && hs.ContainsKey("fine") && hs.ContainsKey("coarse"))
            {
                var f = hs["fine"]; var c = hs["coarse"];
                Check("sky-edges house: the fine read leaves open at most 5% of what the probes call closed, with no more false opens on the floors within 16 m than the coarse + 8",
                      f.ProbesWrong > 0 && f.ProbesLeft <= f.ProbesWrong / 20 && f.FalseOpenNear <= c.FalseOpenNear + 8,
                      $"left open of what the probes call closed: coarse {c.ProbesLeft}, fine {f.ProbesLeft} (of {f.ProbesWrong}); false open within 16 m: coarse {c.FalseOpenNear}, fine {f.FalseOpenNear} (of {f.CoveredNear})");
            }
            if (results.TryGetValue("window", out var ws) && ws.ContainsKey("fine") && ws.ContainsKey("coarse"))
            {
                var f = ws["fine"]; var c = ws["coarse"];
                Check("sky-edges window: looking in through the window from outside, the room's floor reads covered (false opens within 16 m at most 2% of the covered samples)",
                      f.CoveredNear > 0 && f.FalseOpenNear <= Math.Max(3, f.CoveredNear / 50),
                      $"false open within 16 m: coarse {c.FalseOpenNear}, fine {f.FalseOpenNear} (of {f.CoveredNear})");
            }
            foreach (var v in new[] { "street-across", "street-along" })
                if (results.TryGetValue(v, out var ss) && ss.ContainsKey("fine") && ss.ContainsKey("coarse"))
                {
                    var f = ss["fine"]; var c = ss["coarse"];
                    Check($"sky-edges {v}: the fine read doesn't darken the sunlit street beside the building (false closed within 16 m at most the coarse's + 8 or + 10%; plainly open pixels it closes at most 0.1% of the frame)",
                          f.FalseClosedNear <= c.FalseClosedNear + Math.Max(8, c.FalseClosedNear / 10) && f.PlainClosed <= Math.Max(1, f.Geo / 1000),
                          $"false closed within 16 m: coarse {c.FalseClosedNear}, fine {f.FalseClosedNear} (of {f.OpenNear}); plainly open closed {f.PlainClosed} of {f.Geo}");
                }
            Unpin();
        }

        // ---- 1 and 2: the house, inside and through its window from outside ----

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
            SeApply("coarse");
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

            yield return Pin(house, lookIn);
        }

        // ---- 3 and 4: a street beside a building at an angle to the map; the GPU time of each read ----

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

                // 4. The GPU time of each read here (the compose's buffer), alternating twice so a drift in the frame doesn't
                // land on one read.
                const string pass = "GraphicsOverhaul GTAO";
                var sum = new Dictionary<string, double>(); var got = new Dictionary<string, int>();
                for (int round = 0; round < 2; round++)
                    foreach (var m in SeReads)
                    {
                        SeApply(m);
                        yield return Wait(0.5f);
                        GpuResult g = null;
                        yield return GpuProfile($"sky-edges street, {m} ({round + 1})", r => g = r, 120);
                        if (g == null || g.Frames == 0) continue;
                        sum[m] = (sum.TryGetValue(m, out var s0) ? s0 : 0) + g.Of(pass);
                        got[m] = (got.TryGetValue(m, out var n0) ? n0 : 0) + 1;
                    }
                SeDefaults();
                double scale = 3440.0 * 1440.0 / ((double)cam.pixelWidth * cam.pixelHeight);
                string Ms(string m) => got.TryGetValue(m, out var k) && k > 0 ? (sum[m] / k).ToString("0.000") + " ms" : "not measured";
                string extra = got.ContainsKey("fine") && got.ContainsKey("coarse") ? $"; the fine read {sum["fine"] / got["fine"] - sum["coarse"] / got["coarse"]:+0.000;-0.000} ms" : "";
                Info($"sky-edges street: the AO and compose buffer by read at {cam.pixelWidth}x{cam.pixelHeight} (x {scale:0.0} for 3440x1440): coarse {Ms("coarse")}, fine {Ms("fine")}{extra}");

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
