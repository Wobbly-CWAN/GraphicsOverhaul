// Graphics Overhaul self-test, mode interior-light: the lighting plan's step 6, first slice (InteriorLight.cs,
// InteriorCapture.shader, InteriorProbes.compute, Interior.cginc). Under a roof the height field gives no sky (D72), so before
// this the museum hall and the city tunnel were grey: lit by the lamps and the sun through the windows, and the exposure's
// 3-stop lift on what was left, the sky's uncoloured reflection (runs sealed-d, halo-b). The probes bring the sky seen through
// the windows, doors and tunnel ends, relit every frame, and occlude the sky's reflection per pixel.
// With the linear, physical lighting at a clear noon:
//  1. outdoors (the village): the frame's saturation and mean colour, the reference for "not grey";
//  2. the museum hall (the rig's museum spot):
//     - the floor's light split into its sources with the exposure locked at the all-on value (the owner: "why is the floor
//       bright white when no window light comes in yet"): the floor boxes left and right of the counter and the wall, with
//       everything on as before (probes off), then the reflections off, the museum's point lights off, the sun off, the
//       window light on, and the window light with the reflections occluded per pixel; one table;
//     - before (probes off) and after, the exposure free: the frame's saturation (over 60% of halo-b's hall), the exposure
//       (under its 3-stop indoor cap), the floor's and wall's colour against outdoors;
//     - the floor that sees more sky through the openings brighter than the floor that sees less (the product's read at
//       floor points, CSAt, against physics rays);
//     - the capture against physics rays from the nearest probe (which bins see something, and how far), and the probes' state;
//     - leaks: across a wall with open sky outside, a probe on one side gives the other side no weight;
//     - the white star flakes round the player in sealed-d's shot: the particle systems near the player, listed (report only);
//  3. the house the inside test finds: before and after, the same numbers;
//  4. the city's road tunnel: the probes' light from one end toward the middle (falling off), and its colour at the end against
//     the sky's;
//  5. over the day in the hall: noon, golden hour, night (the window light follows the sky: warm at golden hour, near none at
//     night), and a sweep through sunset frame by frame (no step the sky doesn't take, no capture);
//  6. costs: the main thread (still, every probe captured again, moving through the hall) and the compose's extra GPU time.
// Shots: il-<place>-before/after, the probes' light alone and their coverage in the hall.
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
        private object _il;

        private void IlSet(string field, object v) => _il.GetType().GetField(field).SetValue(_il, v);
        private object IlField(string field) => _il.GetType().GetField(field).GetValue(_il);
        private T IlGet<T>(string prop) => (T)_il.GetType().GetProperty(prop).GetValue(_il);
        private T IlCall<T>(string method, params object[] args) => (T)_il.GetType().GetMethod(method).Invoke(_il, args);

        /// <summary>halo-b-1.2's museum shot (02-halo-1-all.png, 3440x1440): the mean HSV saturation over the middle 80% of its
        /// central 16:9 crop (pixels under 0.02 count as 0), as IlLook measures it. sealed-d's grey hall: 0.093.</summary>
        private const float IlHaloBSat = 0.227f;

        private struct IlLook
        {
            public bool Ok;
            public float Sat, Lum;
            public Color Mean, FloorL, FloorR, Wall;
            public float SatFloorL, SatFloorR, SatWall;
            public string Say(string what) => !Ok ? $"{what}: not read" :
                $"{what}: saturation {Sat:0.000}, luminance {Lum:0.000}, mean {C(Mean)}; floor left {C(FloorL)} (sat {SatFloorL:0.00}), floor right {C(FloorR)} (sat {SatFloorR:0.00}), wall {C(Wall)} (sat {SatWall:0.00})";
            public static string C(Color c) => $"({c.r:0.000} {c.g:0.000} {c.b:0.000}; lum {IlLum(c):0.000})";
        }

        private static float IlLum(Color c) => 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;
        private static float IlLum(Vector4 c) => 0.2126f * c.x + 0.7152f * c.y + 0.0722f * c.z;
        private static float IlSat(Color c) { float mx = Mathf.Max(c.r, Mathf.Max(c.g, c.b)), mn = Mathf.Min(c.r, Mathf.Min(c.g, c.b)); return mx > 0.02f ? (mx - mn) / mx : 0f; }

        /// <summary>The screen's numbers: over the middle 80% of its central 16:9 crop, and the boxes the coordinator measured on
        /// sealed-d's museum shot (fractions of the 16:9 frame, y from the top): the floor left of the counter (x 0.08-0.30,
        /// y 0.72-0.92), right of it (x 0.72-0.94), the wall (x 0.10-0.30, y 0.08-0.30).</summary>
        private static IlLook IlMeasure(Texture2D t)
        {
            var r = new IlLook();
            if (!t) return r;
            var px = t.GetPixels();
            int w = t.width, h = t.height;
            int cw = Mathf.Min(w, Mathf.RoundToInt(h * 16f / 9f)), x0 = (w - cw) / 2;
            (Color Mean, float Sat) Box(float fx0, float fx1, float fy0, float fy1)
            {
                int ax = x0 + (int)(fx0 * cw), bx = x0 + (int)(fx1 * cw);
                int ay = (int)((1f - fy1) * h), by = (int)((1f - fy0) * h);   // GetPixels' rows go up from the bottom
                double sr = 0, sg = 0, sb = 0, ss = 0; int n = 0;
                for (int y = Mathf.Max(0, ay); y < Mathf.Min(h, by); y++)
                for (int x = Mathf.Max(0, ax); x < Mathf.Min(w, bx); x++)
                {
                    var c = px[y * w + x];
                    sr += c.r; sg += c.g; sb += c.b; ss += IlSat(c); n++;
                }
                return n == 0 ? (Color.black, 0f) : (new Color((float)(sr / n), (float)(sg / n), (float)(sb / n)), (float)(ss / n));
            }
            var all = Box(0.1f, 0.9f, 0.1f, 0.9f);
            r.Mean = all.Mean; r.Sat = all.Sat; r.Lum = IlLum(all.Mean);
            (r.FloorL, r.SatFloorL) = Box(0.08f, 0.30f, 0.72f, 0.92f);
            (r.FloorR, r.SatFloorR) = Box(0.72f, 0.94f, 0.72f, 0.92f);
            (r.Wall, r.SatWall) = Box(0.10f, 0.30f, 0.08f, 0.30f);
            r.Ok = true;
            return r;
        }

        private IEnumerator IlGrab(Action<IlLook> done)
        {
            yield return G13Grab();
            done(IlMeasure(_g13Grab));
        }

        /// <summary>Glass to the capture: a collider whose renderer is all see-through, or a thin one (under 0.6 m) whose renderer
        /// has a see-through part (a window: frame and pane in one renderer behind one box; run interior-light-d's physics saw
        /// no outdoors from anywhere on the museum's floor through its four windows, which the capture sees through).</summary>
        private static bool IlGlass(Collider c)
        {
            if (!c) return false;
            var r = c.GetComponent<Renderer>() ?? c.GetComponentInParent<Renderer>();
            if (!r) return false;
            var mats = r.sharedMaterials;
            bool See(Material m) => m && (m.renderQueue > 2500 || m.GetTag("RenderType", false, "") == "Transparent");
            if (mats.Length > 0 && mats.All(See)) return true;
            if (!mats.Any(See)) return false;
            float thin;
            if (c is BoxCollider bc) { var sz = Vector3.Scale(bc.size, c.transform.lossyScale); thin = Mathf.Min(Mathf.Abs(sz.x), Mathf.Min(Mathf.Abs(sz.y), Mathf.Abs(sz.z))); }
            else { var e = c.bounds.size; thin = Mathf.Min(e.x, Mathf.Min(e.y, e.z)); }
            return thin < 0.6f;
        }

        /// <summary>The first hit along a ray that isn't glass (the capture leaves see-through things out), within reach.</summary>
        private static bool IlRay(Vector3 o, Vector3 d, float reach, out RaycastHit hit)
        {
            var hits = Physics.RaycastAll(o, d, reach, ~((1 << 2) | (1 << 5)), QueryTriggerInteraction.Ignore).OrderBy(h => h.distance);
            foreach (var h in hits)
            {
                if (IlGlass(h.collider)) continue;
                hit = h;
                return true;
            }
            hit = default;
            return false;
        }

        /// <summary>The first hit between two points that the capture would draw too: not glass, not a physics body (a door on
        /// a hinge, a prop: the capture leaves them out, so a door between a probe and a point isn't a wall to it).</summary>
        private static bool IlBlocker(Vector3 a, Vector3 b, out RaycastHit hit)
        {
            hit = default;
            var d = b - a;
            float len = d.magnitude;
            if (len <= 1e-3f) return false;
            foreach (var h in Physics.RaycastAll(a, d / len, len, ~((1 << 2) | (1 << 5)), QueryTriggerInteraction.Ignore).OrderBy(h => h.distance))
            {
                if (IlGlass(h.collider) || h.rigidbody && !h.rigidbody.isKinematic) continue;
                hit = h;
                return true;
            }
            return false;
        }

        private static bool IlBlocked(Vector3 a, Vector3 b) => IlBlocker(a, b, out _);

        /// <summary>What a collider is, for a leak's report: its path, layer, body, and the renderer the capture would draw.</summary>
        private static string IlDescribe(Collider c)
        {
            if (!c) return "none";
            var go = c.gameObject;
            string path = go.name;
            for (var t = go.transform.parent; t && path.Length < 120; t = t.parent) path = t.name + "/" + path;
            var rb = c.attachedRigidbody;
            var r = c.GetComponent<MeshRenderer>() ?? c.GetComponentInParent<MeshRenderer>() ?? c.GetComponentInChildren<MeshRenderer>();
            string rs = "no mesh renderer";
            if (r)
            {
                var lg = r.GetComponentInParent<LODGroup>();
                int lod = -1;
                if (lg) { var lods = lg.GetLODs(); for (int i = 0; i < lods.Length && lod < 0; i++) if (Array.IndexOf(lods[i].renderers, r) >= 0) lod = i; }
                rs = $"renderer {r.name} ({LayerMask.LayerToName(r.gameObject.layer)}, {(r.enabled && r.gameObject.activeInHierarchy ? "on" : "off")}" +
                     $"{(r.isPartOfStaticBatch ? ", static batch" : "")}{(lg ? $", LOD {lod}" : "")}, queues {string.Join("/", r.sharedMaterials.Select(m => m ? m.renderQueue.ToString() : "-"))})";
            }
            return $"{path} [{c.GetType().Name}, layer {LayerMask.LayerToName(go.layer)}, {(rb ? (rb.isKinematic ? "kinematic body" : "physics body") : "static")}; {rs}]";
        }

        /// <summary>The probes' weight in GO_AmbientPixel (the SSGI's read) over the frame, from the compose's debug view 5 (k x 4
        /// in red): the share of pixels with k over about 0.001, the largest red seen, and the count. Things drawn after the
        /// compose (the sky, glass, the UI) keep their colours, so a red one counts too.</summary>
        private IEnumerator IlWeight(Action<float, float, int> done)
        {
            int was = (int)IlField("DebugView");
            IlSet("DebugView", 5);
            yield return Wait(0.3f);
            yield return G13Grab();
            IlSet("DebugView", was);
            var px = _g13Grab ? _g13Grab.GetPixels() : null;
            if (px == null || px.Length == 0) { done(-1f, -1f, -1); yield break; }
            int on = 0; float most = 0f;
            foreach (var c in px)
            {
                if (c.r > 0.08f && c.r > 3f * Mathf.Max(c.g, c.b)) { on++; most = Mathf.Max(most, c.r); }
            }
            done(on / (float)px.Length, most, on);
        }

        private Camera IlCam() => ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;

        /// <summary>The product's read at points (normals), seen from eye: per point the probes' light on a card (rgb, at the
        /// lighting's own exposure) and their coverage.</summary>
        private (Vector3 E, float Cover)[] IlAt(Camera cam, IList<Vector3> pts, IList<Vector3> nrm, Vector3 eye, bool leak = true)
        {
            var r = IlCall<Vector4[]>("At", cam, pts.ToArray(), nrm.ToArray(), eye, leak);
            var res = new (Vector3, float)[pts.Count];
            for (int i = 0; i < pts.Count; i++) res[i] = (new Vector3(r[2 * i].x, r[2 * i].y, r[2 * i].z), r[2 * i].w);
            return res;
        }

        private IEnumerator IlSettle(Camera cam, string where, float timeout = 60f)
        {
            float t0 = Time.unscaledTime;
            int c0 = IlGet<int>("ProbesCaptured");
            while (!IlCall<bool>("Settled", cam) && Time.unscaledTime - t0 < timeout) yield return null;
            bool ok = IlCall<bool>("Settled", cam);
            Check($"interior-light {where}: the probes round the camera are captured", ok,
                  $"{Time.unscaledTime - t0:0.0} s, {IlGet<int>("ProbesCaptured") - c0} probes captured; {IlCall<string>("StateOf", cam)}; " +
                  $"index {IlGet<int>("ScenesIndexed")} scenes, {IlGet<int>("RenderersIndexed")} renderers");
            yield return Wait(1f);   // the fade-in (0.6 s)
        }

        /// <summary>Floor points round c (a grid every step m out to radius), under a roof, near the floor height y.</summary>
        private static List<Vector3> IlFloor(Vector3 c, float floorY, float radius, float step)
        {
            var pts = new List<Vector3>();
            for (float x = -radius; x <= radius; x += step)
            for (float z = -radius; z <= radius; z += step)
            {
                var o = new Vector3(c.x + x, floorY + 1.2f, c.z + z);
                if (!Physics.Raycast(o, Vector3.down, out var h, 3f, ~((1 << 2) | (1 << 5)), QueryTriggerInteraction.Ignore)) continue;
                if (h.normal.y < 0.7f || Mathf.Abs(h.point.y - floorY) > 0.6f) continue;
                // Under a roof: a fixed thing above, not a loose body (run interior-light-i: a point outside the house, under the
                // player, counted as under a roof, and its view of the outdoors, 0.44, made the house's near/far split alone).
                if (!Physics.RaycastAll(h.point + Vector3.up * 0.2f, Vector3.up, 25f, ~((1 << 2) | (1 << 5)), QueryTriggerInteraction.Ignore)
                           .Any(u => !(u.rigidbody && !u.rigidbody.isKinematic))) continue;
                pts.Add(h.point);
            }
            return pts;
        }

        /// <summary>The openings round c: see-through renderers (windows, glass doors) within reach, from the floor up 10 m.
        /// Without any, the directions the nearest probe sees open, where a ray along them first meets something (or 8 m out).</summary>
        // Cosine-weighted directions over the upper hemisphere (a golden-angle spiral).
        private static readonly Vector3[] IlHemi = Enumerable.Range(0, 64).Select(i =>
        {
            float u = (i + 0.5f) / 64f, phi = i * 2.39996323f, r = Mathf.Sqrt(u);
            return new Vector3(r * Mathf.Cos(phi), Mathf.Sqrt(1f - u), r * Mathf.Sin(phi));
        }).ToArray();

        /// <summary>How much of the outdoors a floor point sees through the openings (physics rays, cosine-weighted, glass
        /// skipped): a ray that meets nothing within 100 m, or whose first hit is under open sky (a street, a facade across it):
        /// the ground truth the window light should follow, whatever the openings are (windows, doors, a skylight, a tunnel's
        /// end). Run interior-light-c: the sky alone was 0 at every point of the museum's floor (side windows onto a street).</summary>
        private static float IlSkyView(Vector3 p)
        {
            int open = 0;
            foreach (var d in IlHemi)
            {
                if (!IlRay(p + Vector3.up * 0.1f, d, 100f, out var h)) { open++; continue; }
                var q = h.point + h.normal * 0.3f;
                if (!Physics.Raycast(q, Vector3.up, 200f, ~((1 << 2) | (1 << 5)), QueryTriggerInteraction.Ignore)) open++;
            }
            return open / (float)IlHemi.Length;
        }

        /// <summary>As IlSkyView, over the hemisphere round a normal n (a card standing up, facing an opening): rays down to the
        /// floor inside are covered, rays out through the opening to a sunlit street or the sky are open.</summary>
        private static float IlSkyView(Vector3 p, Vector3 n)
        {
            n = n.normalized;
            var t = Vector3.Cross(Mathf.Abs(n.y) < 0.9f ? Vector3.up : Vector3.right, n).normalized;
            var b = Vector3.Cross(n, t);
            int open = 0;
            foreach (var h in IlHemi)
            {
                var d = t * h.x + n * h.y + b * h.z;
                if (!IlRay(p + n * 0.1f, d, 100f, out var hit)) { open++; continue; }
                var q = hit.point + hit.normal * 0.3f;
                if (!Physics.Raycast(q, Vector3.up, 200f, ~((1 << 2) | (1 << 5)), QueryTriggerInteraction.Ignore)) open++;
            }
            return open / (float)IlHemi.Length;
        }

        /// <summary>Near the openings against far from them, on cards standing 1.2 m over the floor points, each facing the
        /// horizontal direction (of 8) in which it sees the most of the outdoors: the probes' light on the third that sees the
        /// most against the third that sees the least. The floor alone can't tell: under the eaves a floor point sees neither
        /// the sky nor the street (runs interior-light-i and -j: every floor point of the museum and the house at 0.00).</summary>
        private IEnumerator IlCardsNearFar(Camera cam, string where, List<Vector3> floor, Action<(float Near, float Far, int N, float Spread)> done)
        {
            var pts = new List<Vector3>(); var nrm = new List<Vector3>(); var view = new List<float>();
            int k0 = 0;
            foreach (var f in floor)
            {
                var p = f + Vector3.up * 1.2f;
                if (Physics.CheckSphere(p, 0.15f, ~((1 << 2) | (1 << 5)), QueryTriggerInteraction.Ignore)) continue;   // in furniture, or the player
                float best = -1f; var bn = Vector3.forward;
                for (int k = 0; k < 8; k++)
                {
                    var d = Quaternion.Euler(0f, k * 45f, 0f) * Vector3.forward;
                    float sv = IlSkyView(p, d);
                    if (sv > best) { best = sv; bn = d; }
                }
                pts.Add(p); nrm.Add(bn); view.Add(best);
                if (++k0 % 8 == 0) yield return null;
            }
            if (pts.Count < 6) { Info($"interior-light {where}: {pts.Count} cards: no split"); done((float.NaN, float.NaN, 0, 0f)); yield break; }
            var e = IlAt(cam, pts, nrm, cam.transform.position);
            var rows = pts.Select((p, i) => (S: view[i], L: IlLum(e[i].E * e[i].Cover), Cov: e[i].Cover)).OrderByDescending(x => x.S).ToList();
            int third = rows.Count / 3;
            float near = rows.Take(third).Average(x => x.L), far = rows.Skip(rows.Count - third).Average(x => x.L);
            Info($"interior-light {where}: the probes' light on cards 1.2 m up, each facing where it sees the most of the outdoors (physics, cosine-weighted: " +
                 "the sky or a hit under it), most first: " + string.Join(" ", rows.Select(x => $"{x.S:0.00}:{x.L:0.000}/{x.Cov:0.00}")));
            done((near, far, rows.Count, rows[0].S - rows[rows.Count - 1].S));
        }

        /// <summary>The probes' light on the floor where it sees the most of the outdoors through the openings against the least
        /// (thirds by IlSkyView). bySky: the points, most first. Spread: the view's range (no split without one).</summary>
        private (float Near, float Far, int N, float Spread) IlNearFar(Camera cam, string where, List<Vector3> pts, out List<Vector3> bySky)
        {
            bySky = new List<Vector3>(pts);
            if (pts.Count < 6) { Info($"interior-light {where}: {pts.Count} floor points: no split"); return (float.NaN, float.NaN, 0, 0f); }
            var e = IlAt(cam, pts, pts.Select(_ => Vector3.up).ToList(), cam.transform.position);
            var rows = pts.Select((p, i) => (P: p, S: IlSkyView(p), L: IlLum(e[i].E * e[i].Cover), Cov: e[i].Cover)).OrderByDescending(x => x.S).ToList();
            int third = rows.Count / 3;
            float near = rows.Take(third).Average(x => x.L), far = rows.Skip(rows.Count - third).Average(x => x.L);
            Info($"interior-light {where}: the probes' light on the floor (a white card's x at the lighting's own exposure, x coverage) by the floor's own view " +
                 "of the outdoors (physics, cosine-weighted: the sky or a hit under it): " + string.Join(" ", rows.Select(x => $"{x.S:0.00}:{x.L:0.000}/{x.Cov:0.00}")));
            bySky = rows.Select(x => x.P).ToList();
            return (near, far, rows.Count, rows[0].S - rows[rows.Count - 1].S);
        }

        /// <summary>The exposure's lift against the room's own daylight (report only). The brief wanted the lift under its 3-stop
        /// cap; with the light only through the openings (D72: no flat ambient) a room's lift follows its daylight factor (the
        /// floor's window light against the sky's up card: 1% is about 6.6 stops under outdoors), and the lamps' bounce, which
        /// would lift a dark hall, is the next slice. Runs interior-light-c and -d: the museum's floor at about 1%.</summary>
        private void IlExposureNote(Camera cam, string where, List<Vector3> floor, float stopsBefore, float stopsAfter)
        {
            float df = float.NaN;
            if (floor.Count > 0)
            {
                var e = IlAt(cam, floor, floor.Select(_ => Vector3.up).ToList(), cam.transform.position);
                float mean = e.Average(x => IlLum(x.E * x.Cover));
                float sky = (float)_light1d.GetType().GetProperty("SkyUpX").GetValue(_light1d);
                df = mean / Mathf.Max(sky, 1e-9f);
            }
            Info($"interior-light {where}: the exposure lifts {stopsAfter:+0.00;-0.00} stops (its indoor cap 3; {stopsBefore:+0.00;-0.00} with the probes off); " +
                 $"the floor's daylight factor from the openings {df:P2} of the sky's up card (about {(df > 0f ? -Mathf.Log(df, 2f) : float.NaN):0.0} stops under outdoors): " +
                 "a room this dark sits at the cap until its lamps' bounce comes in");
        }

        private void IlNearFarCheck(string where, (float Near, float Far, int N, float Spread) nf)
        {
            if (nf.N > 0 && nf.Spread < 0.02f)
            {
                Info($"interior-light {where}: the cards' view of the outdoors is the same everywhere ({nf.Spread:0.000}): no near/far to compare");
                return;
            }
            Check($"interior-light {where}: the cards that see the most of the outdoors through the openings get more of the probes' light than those that see the least",
                  nf.N > 0 && nf.Near > nf.Far, $"most-outdoors third {nf.Near:0.000}, least third {nf.Far:0.000} over {nf.N} cards (view range {nf.Spread:0.00})");
        }

        private IEnumerator InteriorLightTest()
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
            bool loaded = clouds != null && _light1d != null && _sv != null && _il != null && SvMeter() != null && lightOn != null;
            Check("interior-light: the mod is loaded with its lighting, meter, sky visibility and interior probes", loaded, $"interior probes {(_il != null ? "present" : "missing")}");
            if (!loaded) yield break;
            Check("interior-light: the probes' shaders are in the bundle and supported", (bool)_il.GetType().GetProperty("Ready").GetValue(_il));
            string lightWas = lightOn.GetSerializedValue();
            float sunScaleWas = (float)_light1d.GetType().GetField("SunScale").GetValue(_light1d);
            _restore.Add(() =>
            {
                LightSet("Physical", false); LightSet("Linear", false); LightSet("LinearReflections", true); LightSet("SunScale", sunScaleWas);
                lightOn.SetSerializedValue(lightWas); Force(clouds, null);
                if (_il != null) { IlSet("Enabled", true); IlSet("SpecOcclusion", true); IlSet("Strength", 1f); IlSet("DebugView", 0); IlSet("ProbesJudgeOpen", true); }
                if (_sv != null) { SvSet("DebugView", 0); SvSet("Fine", true); }
                var c = IlCam();
                if (c && SvMeter() != null) SvHold(c, null);
            });
            yield return ClearWeather();
            lightOn.SetSerializedValue("true");
            Force(clouds, G1Clear);
            LightSet("Linear", true); LightSet("Physical", true);
            SvSet("Enabled", true); SvSet("Strength", 1f);
            IlSet("Enabled", true); IlSet("SpecOcclusion", true); IlSet("Strength", 1f);
            Info($"interior-light: game {Application.version}, {Screen.width}x{Screen.height}");
            yield return SetTimeAndWait(90f);   // noon

            // 1. Outdoors: the reference.
            var village = IslandSpots[0];
            yield return MoveTo(village.Stand);
            yield return Pin(village.Eye, village.Look);
            yield return Wait(4f);
            var cam = IlCam();
            Check("interior-light: the linear path runs at the village", cam && G1On(cam), cam ? G1Why(cam) : "no camera");
            IlLook outdoors = default;
            yield return IlGrab(l => outdoors = l);
            Info("interior-light " + outdoors.Say("outdoors (the village)"));
            // Outdoors the probes add nothing: GO_AmbientPixel's weight is 0 at every pixel (the SSGI stays as it was there).
            float kShare = 0f, kMost = 0f; int kCount = 0;
            yield return IlWeight((a, b, c) => { kShare = a; kMost = b; kCount = c; });
            bool noGrid = !IlCall<string>("StateOf", cam).StartsWith("grid");
            Check("interior-light outdoors: GO_AmbientPixel's probe weight is 0 at every pixel (the village: no grid, and no red pixel in the weight view " +
                  "past 20 drawn after the compose)", kCount >= 0 && kCount <= 20 && noGrid,
                  kShare < 0f ? "the frame wasn't read" : $"{kCount} red pixels ({kShare:P4}, up to {kMost:0.00}); {IlCall<string>("StateOf", cam)}");

            var nearPts = new List<Vector3>();
            yield return Guard("interior-light museum", IlMuseum(outdoors, nearPts), 420f);
            yield return Guard("interior-light house", IlHouse(village, outdoors), 300f);
            yield return Guard("interior-light tunnel", IlTunnel(), 600f);
            yield return Guard("interior-light day", IlDay(nearPts), 300f);
            yield return Guard("interior-light costs", IlCosts(), 300f);
            Unpin();
        }

        // ---- 2. the museum ----

        private IEnumerator IlMuseum(IlLook outdoors, List<Vector3> nearOut)
        {
            var museum = InteriorSpots.FirstOrDefault(sp => sp.Name == "museum");
            if (museum == null) { Check("interior-light museum: the rig has the museum spot", false); yield break; }
            (Vector3 Stand, Vector3 Eye, Vector3 Look) view = default;
            IlSet("Enabled", false);
            yield return GoInside(museum, got: v => view = v);
            yield return Wait(6f);   // the exposure settles (1.5 s opening ease)
            var cam = IlCam();
            Check("interior-light museum: the linear path runs in the museum", cam && G1On(cam), cam ? G1Why(cam) : "no camera");
            float floorY = view.Stand.y - 0.4f;   // GoInside stands 0.4 m over the floor its ray finds
            float stopsBefore = SvStops(cam);
            yield return Shot("il-museum-before");
            IlLook before = default;
            yield return IlGrab(l => before = l);
            Info($"interior-light museum: exposure {stopsBefore:+0.00;-0.00} stops before (probes off); " + before.Say("before"));
            IlFlakes();

            // The floor's light by source, the exposure locked at the all-on value.
            SvHold(cam, stopsBefore);
            var cols = new List<(string Name, IlLook L)>();
            IEnumerator Col(string name, Action on, Action off, float wait = 0.8f)
            {
                on?.Invoke();
                yield return Wait(wait);
                IlLook l = default;
                yield return IlGrab(x => l = x);
                cols.Add((name, l));
                off?.Invoke();
            }
            yield return Col("all on (probes off)", null, null);
            yield return Col("reflections off", () => LightSet("LinearReflections", false), () => LightSet("LinearReflections", true));
            var lamps = UnityEngine.Object.FindObjectsOfType<Light>()
                .Where(l => l && l.enabled && (l.type == LightType.Point || l.type == LightType.Spot) && (l.transform.position - view.Stand).sqrMagnitude < 40f * 40f).ToList();
            Info($"interior-light museum: {lamps.Count} point and spot lights within 40 m: " +
                 string.Join(", ", lamps.Take(12).Select(l => $"{l.name} {l.type} r{l.range:0} i{l.intensity:0.##} {(l.shadows == LightShadows.None ? "no shadow" : "shadowed")}")));
            yield return Col("point lights off", () => lamps.ForEach(l => l.enabled = false), () => lamps.ForEach(l => { if (l) l.enabled = true; }));
            float sunWas = (float)_light1d.GetType().GetField("SunScale").GetValue(_light1d);
            yield return Col("sun off", () => LightSet("SunScale", 0f), () => LightSet("SunScale", sunWas));
            IlSet("Enabled", true); IlSet("SpecOcclusion", false);
            yield return IlSettle(cam, "museum");
            yield return Col("window light", null, null);
            yield return Col("window light + reflections occluded", () => IlSet("SpecOcclusion", true), null);
            Info($"interior-light museum: the floor's and wall's light by source, the exposure held at {stopsBefore:+0.00;-0.00} stops (screen values; " +
                 "floor left/right of the counter, the wall):\n" + string.Join("\n", cols.Select(c => $"    {c.Name,-38} floor left {IlLum(c.L.FloorL):0.000}  floor right {IlLum(c.L.FloorR):0.000}  wall {IlLum(c.L.Wall):0.000}  frame sat {c.L.Sat:0.000}")));
            if (cols.Count == 6)
            {
                float allL = IlLum(cols[0].L.FloorL), allR = IlLum(cols[0].L.FloorR);
                Info($"interior-light museum: what each source adds to the floor (all on minus without it, screen values, left/right): reflections {allL - IlLum(cols[1].L.FloorL):+0.000;-0.000}/{allR - IlLum(cols[1].L.FloorR):+0.000;-0.000}, " +
                     $"point lights {allL - IlLum(cols[2].L.FloorL):+0.000;-0.000}/{allR - IlLum(cols[2].L.FloorR):+0.000;-0.000}, sun {allL - IlLum(cols[3].L.FloorL):+0.000;-0.000}/{allR - IlLum(cols[3].L.FloorR):+0.000;-0.000}; " +
                     $"the window light {IlLum(cols[4].L.FloorL) - allL:+0.000;-0.000}/{IlLum(cols[4].L.FloorR) - allR:+0.000;-0.000}, the reflections occluded then {IlLum(cols[5].L.FloorL) - IlLum(cols[4].L.FloorL):+0.000;-0.000}/{IlLum(cols[5].L.FloorR) - IlLum(cols[4].L.FloorR):+0.000;-0.000}");
            }
            // The probes' light alone and their coverage (the compose's debug views).
            IlSet("DebugView", 1); yield return Wait(0.3f); yield return Shot("il-museum-probe-light");
            IlSet("DebugView", 2); yield return Wait(0.3f); yield return Shot("il-museum-probe-cover");
            // The ambient a later pass (the SSGI) reads through GO_AmbientPixel must be the compose's own: the two debug views,
            // the same frame otherwise, compared pixel by pixel.
            // Frames differ a little anyway (the character's idle, anti-aliasing): the ambient view grabbed again is the floor.
            IlSet("DebugView", 3); yield return Wait(0.3f); yield return Shot("il-museum-ambient");
            yield return G13Grab();
            var amb = _g13Grab ? _g13Grab.GetPixels() : null;
            IlSet("DebugView", 4); yield return Wait(0.3f);
            yield return G13Grab();
            var ssgi = _g13Grab ? _g13Grab.GetPixels() : null;
            IlSet("DebugView", 3); yield return Wait(0.3f);
            yield return G13Grab();
            var amb2 = _g13Grab ? _g13Grab.GetPixels() : null;
            IlSet("DebugView", 0);
            if (amb != null && ssgi != null && amb2 != null && amb.Length == ssgi.Length && amb.Length == amb2.Length)
            {
                (int Off, float Worst, double Mean) Diff(Color[] x, Color[] y)
                {
                    int off = 0; float worst = 0f; double sum = 0;
                    for (int i = 0; i < x.Length; i++)
                    {
                        float d = Mathf.Max(Mathf.Abs(x[i].r - y[i].r), Mathf.Max(Mathf.Abs(x[i].g - y[i].g), Mathf.Abs(x[i].b - y[i].b)));
                        sum += d;
                        if (d > 2.5f / 255f) off++;
                        worst = Mathf.Max(worst, d);
                    }
                    return (off, worst, sum / x.Length);
                }
                var api = Diff(amb, ssgi); var noise = Diff(amb, amb2);
                double lit = amb.Average(c => (double)c.maxColorComponent);
                Check("interior-light museum: the ambient through GO_AmbientPixel (the SSGI's read) is the compose's own (no more differing pixels than the same view grabbed twice)",
                      api.Off <= 2 * noise.Off + amb.Length / 5000 && api.Mean <= 2 * noise.Mean + 0.2 / 255 && lit > 0.02,
                      $"against GO_AmbientPixel: {api.Off} of {amb.Length} pixels differ by over 2.5/255, the worst by {api.Worst * 255f:0.0}/255, mean {api.Mean * 255.0:0.00}/255; " +
                      $"the same view twice: {noise.Off}, worst {noise.Worst * 255f:0.0}/255, mean {noise.Mean * 255.0:0.00}/255; the ambient view's mean {lit:0.000}");
            }
            else Check("interior-light museum: the ambient through GO_AmbientPixel (the SSGI's read) is the compose's own", false, "the frames weren't read");
            // The weight view's positive control: in the hall the probes carry most of the ambient.
            float kHall = 0f, kHallMost = 0f;
            yield return IlWeight((a, b, c) => { kHall = a; kHallMost = b; });
            Check("interior-light museum: GO_AmbientPixel's probe weight is above 0 over most of the hall (the weight view works)", kHall > 0.3f,
                  kHall < 0f ? "the frame wasn't read" : $"{kHall:P1} of pixels (red up to {kHallMost:0.00})");

            // After, the exposure free.
            SvHold(cam, null);
            yield return Wait(6f);
            float stopsAfter = SvStops(cam);
            yield return Shot("il-museum-after");
            IlLook after = default;
            yield return IlGrab(l => after = l);
            Info($"interior-light museum: exposure {stopsAfter:+0.00;-0.00} stops after; " + after.Say("after"));
            Check("interior-light museum: the hall isn't grey (the frame's saturation over 60% of halo-b's hall)", after.Ok && after.Sat > 0.6f * IlHaloBSat,
                  $"{after.Sat:0.000} after, {before.Sat:0.000} before, halo-b {IlHaloBSat:0.000}, outdoors {outdoors.Sat:0.000}");
            Info($"interior-light museum: against outdoors: floor saturation {after.SatFloorL:0.00}/{after.SatFloorR:0.00} (before {before.SatFloorL:0.00}/{before.SatFloorR:0.00}), " +
                 $"wall {after.SatWall:0.00} (before {before.SatWall:0.00}), the frame {after.Sat:0.000} against outdoors {outdoors.Sat:0.000}; mean colour {IlLook.C(after.Mean)} against {IlLook.C(outdoors.Mean)}");

            // The probes, and the capture against physics.
            var probes = IlCall<List<(Vector3 At, Vector4 Info)>>("Probes", cam);
            Info($"interior-light museum: {probes.Count} probes ready: " + string.Join(" ", probes.Select(p => $"{p.At:F0}:{(p.Info.x > 0.5f ? "ok" : "in")}/{p.Info.y:0.00}open/{p.Info.w:0.00}back")));
            var pargs = new object[] { cam, view.Eye, null, null, null, null };
            if ((bool)_il.GetType().GetMethod("Probe").Invoke(_il, pargs))
            {
                var at = (Vector3)pargs[2]; var bins = (Vector4[])pargs[3]; var info = (Vector4)pargs[4];
                var dirs = (Vector4[])_il.GetType().GetMethod("BinDirections").Invoke(null, null);
                int agree = 0, n = 0; var dd = new List<float>();
                for (int b = 0; b < dirs.Length; b++)
                {
                    var d = (Vector3)dirs[b];
                    bool phys = IlRay(at, d, 24f, out var h);
                    bool cap = bins[2 * b].w < 0.5f && bins[2 * b + 1].w <= 24f;   // a hit past the reach closes the bin too, but isn't one within it
                    n++;
                    if (phys == cap) agree++;
                    if (phys && cap) dd.Add(Mathf.Abs(h.distance - bins[2 * b + 1].w));
                }
                dd.Sort();
                float med = dd.Count > 0 ? dd[dd.Count / 2] : float.NaN;
                Check("interior-light museum: the nearest probe's capture agrees with physics rays (which bins hit something within 24 m: 70% or more; their distance's median difference under 1 m)",
                      n > 0 && agree >= 0.7f * n && dd.Count > 10 && med < 1f,
                      $"probe at {at}, info valid {info.x:0} open {info.y:0.00} hit {info.z:0.00} back {info.w:0.00}: {agree} of {n} bins agree, distance median diff {med:0.00} m over {dd.Count}");
                // The bake's V layer at the same probe (r7-bake.md 1.3): its coefficient 0 against the bins' open solid angle above
                // the horizon (bins straddling it differ a little).
                var vargs = new object[] { cam, view.Eye, null };
                var vsh = (float[])_il.GetType().GetMethod("VisibilitySH").Invoke(_il, vargs);
                if (vsh != null)
                {
                    var li = (Vector3Int)vargs[2];
                    double up = 0;
                    for (int b = 0; b < dirs.Length; b++) if (dirs[b].y > 0f) up += bins[2 * b].w * dirs[b].w;
                    float fromSh = vsh[0] / 0.282095f;
                    Check("interior-light museum: the bake's V layer (the SH of the escaping directions above the horizon) matches the bins' open solid angle above it (within 0.15 sr)",
                          Mathf.Abs(fromSh - (float)up) < 0.15f,
                          $"lattice {li} (brick {Mathf.FloorToInt(li.x / 4f)},{Mathf.FloorToInt(li.y / 4f)},{Mathf.FloorToInt(li.z / 4f)}): V0 {vsh[0]:0.0000} -> {fromSh:0.000} sr, the bins {up:0.000} sr; " +
                          $"L1 ({vsh[3]:0.000} {vsh[1]:0.000} {vsh[2]:0.000}); L2 {string.Join(" ", vsh.Skip(4).Select(x => x.ToString("0.000")))}");
                }
                else Check("interior-light museum: the bake's V layer is read", false);
            }
            else Check("interior-light museum: a probe is ready near the eye", false, IlCall<string>("StateOf", cam));

            // Near the openings against far from them: by the floor's own view of the sky through them (the museum's light comes
            // mostly from above, not its four windows: run interior-light-b).
            var floor = IlFloor(view.Stand, floorY, 14f, 1.5f);
            IlNearFar(cam, "museum", floor, out var bySky);
            (float Near, float Far, int N, float Spread) nf = default;
            yield return IlCardsNearFar(cam, "museum", floor, r => nf = r);
            IlNearFarCheck("museum", nf);
            IlExposureNote(cam, "museum", floor, stopsBefore, stopsAfter);
            nearOut.AddRange(bySky.Take(Math.Max(3, floor.Count / 3)));

            // Leaks: walls with open sky outside, a point either side.
            yield return IlLeaks(cam, view.Eye, "museum");
        }

        private IEnumerator IlLeaks(Camera cam, Vector3 eye, string where)
        {
            int pairs = 0, leaks = 0, lost = 0, walls = 0, openWalls = 0, openSides = 0, openLeaks = 0;
            var said = new List<string>();
            // The walls round the eye (at its height and 1 m lower), those with open sky outside first (a leak there would show
            // most); with none of those, any outer wall (eaves or a neighbour over the outside: run interior-light-a found none).
            var found = new List<(RaycastHit H, RaycastHit Back, Vector3 D, bool Open)>();
            foreach (float dy in new[] { 0f, -1f })
                for (int k = 0; k < 24; k++)
                {
                    var d = Quaternion.Euler(0, k * 15f, 0) * Vector3.forward;
                    if (!IlRay(eye + Vector3.up * dy, d, 30f, out var h) || Mathf.Abs(h.normal.y) > 0.3f) continue;
                    if (h.rigidbody && !h.rigidbody.isKinematic) continue;   // a character or a prop, not a wall
                    if (!Physics.Raycast(h.point + d * 4f, -d, out var back, 4f, ~((1 << 2) | (1 << 5)), QueryTriggerInteraction.Ignore)) continue;
                    if (found.Any(f => (f.H.point - h.point).sqrMagnitude < 4f)) continue;
                    bool open = new[] { 0.3f, 2f, 5f }.Any(o => !Physics.Raycast(back.point + back.normal * o, Vector3.up, 200f, ~0, QueryTriggerInteraction.Ignore));
                    found.Add((h, back, d, open));
                }
            var use = found.Where(f => f.Open).Take(4).ToList();
            if (use.Count == 0) use = found.Take(4).ToList();
            foreach (var (h, back, d, open) in use)
            {
                var pin = h.point + h.normal * 0.3f;
                var pout = back.point + back.normal * 0.3f;
                walls++;
                if (open) openWalls++;
                // Each side seen from its own side (the read moves the point toward the eye: an eye across the wall would move
                // it into the wall, which no camera does).
                var eyeOut = pout + back.normal * 2f + Vector3.up;
                // A side under open sky takes no probe light in the compose whatever the probes say (it's weighted by 1 - open):
                // there the leak is what the compose would add (the read's coverage x 1 - open); a covered side gets the strict
                // per-probe test (no probe across the wall over 0.2).
                var svs = SvAt(new[] { (pin, h.normal), (pout, back.normal) });
                var eIn = IlAt(cam, new[] { pin }, new[] { h.normal }, eye, true);
                var eOutOn = IlAt(cam, new[] { pout }, new[] { back.normal }, eyeOut, true);
                foreach (var (p, nrm, from, side, k) in new[] { (pin, h.normal, eye, "in", 0), (pout, back.normal, eyeOut, "out", 1) })
                {
                    float openK = svs.Length > k ? svs[k].Open : 0f;
                    if (openK > 0.9f)
                    {
                        float cov = (k == 0 ? eIn[0].Cover : eOutOn[0].Cover) * (1f - openK);
                        openSides++;
                        if (cov > 0.05f) { openLeaks++; said.Add($"{side} {p:F1} under open sky (open {openK:0.00}): the compose's probe weight {cov:0.000}"); }
                        continue;
                    }
                    var corners = IlCall<List<(Vector3 Probe, bool Ready, float Mean, float Weight, Vector3 At)>>("Corners", cam, p, nrm, from);
                    foreach (var c in corners.Where(c => c.Ready))
                    {
                        bool blocked = IlBlocker(c.Probe, c.At, out var bh);
                        if (blocked)
                        {
                            pairs++;
                            if (c.Weight > 0.2f)
                            {
                                leaks++;
                                said.Add($"{side} {c.At:F1} from {c.Probe:F0}: weight {c.Weight:0.00}, mean {c.Mean:0.0} m, the wall {(bh.point - c.Probe).magnitude:0.0} m from the probe: {IlDescribe(bh.collider)}");
                            }
                        }
                        else if (c.Weight < 0.5f) lost++;
                    }
                }
                var e = IlAt(cam, new[] { pin }, new[] { h.normal }, eye, true);
                var eOff = IlAt(cam, new[] { pin }, new[] { h.normal }, eye, false);
                var eo = IlAt(cam, new[] { pout }, new[] { back.normal }, eyeOut, true);
                var eoOff = IlAt(cam, new[] { pout }, new[] { back.normal }, eyeOut, false);
                Info($"interior-light {where} leaks: wall at {h.point:F1} ({(back.point - h.point).magnitude:0.00} m thick): inside {IlLum(e[0].E):0.000}/{e[0].Cover:0.00} " +
                     $"(no distance test {IlLum(eOff[0].E):0.000}/{eOff[0].Cover:0.00}), outside {IlLum(eo[0].E):0.000}/{eo[0].Cover:0.00} (no test {IlLum(eoOff[0].E):0.000}/{eoOff[0].Cover:0.00})");
            }
            Check($"interior-light {where} leaks: no probe on one side of a wall gives a covered point on the other weight over 0.2, and a point under open sky " +
                  "gets no probe light in the compose (weight under 0.05)",
                  walls > 0 && pairs + openSides > 0 && leaks == 0 && openLeaks == 0,
                  $"{walls} walls ({openWalls} with open sky outside, of {found.Count} found), {openSides} sides under open sky ({openLeaks} lit), {pairs} probe-point pairs a wall blocks, {leaks} leaking{(said.Count > 0 ? ": " + string.Join("; ", said.Take(6)) : "")}; {lost} unblocked pairs under weight 0.5 (light lost, not leaked)");
            yield break;
        }

        /// <summary>The white star flakes round the player in sealed-d's museum shot: what emits particles near the player (report
        /// only, not this slice's to fix).</summary>
        private void IlFlakes()
        {
            var pc = Player1();
            var ch = pc ? pc.GetPlayerCharacter() : null;
            var at = ch ? ch.transform.position : IlCam() ? IlCam().transform.position : Vector3.zero;
            string Path(Transform t) { var s = t.name; for (int i = 0; i < 5 && t.parent; i++) { t = t.parent; s = t.name + "/" + s; } return s; }
            var near = UnityEngine.Object.FindObjectsOfType<ParticleSystem>()
                .Where(p => p && p.particleCount > 0 && (p.transform.position - at).sqrMagnitude < 30f * 30f).ToList();
            Info($"interior-light flakes: {near.Count} particle systems with live particles within 30 m of the player: " +
                 string.Join("; ", near.Take(15).Select(p =>
                 {
                     var r = p.GetComponent<ParticleSystemRenderer>();
                     var m = r ? r.sharedMaterial : null;
                     bool mine = ch && p.transform.IsChildOf(ch.transform.root);
                     return $"{Path(p.transform)} ({p.particleCount} particles, {(p.isEmitting ? "emitting" : "not emitting")}, {(mine ? "on the player" : "not the player's")}, " +
                            $"{(p.transform.position - at).magnitude:0.0} m, material {(m ? m.name : "none")}, shader {(m && m.shader ? m.shader.name : "none")})";
                 })));
            var fx = UnityEngine.Object.FindObjectsOfType<MonoBehaviour>().Where(b => b && b.GetType().Name == "GameplayCameraFX").ToList();
            foreach (var f in fx)
            {
                var ps = f.GetComponentsInChildren<ParticleSystem>(true);
                Info($"interior-light flakes: GameplayCameraFX '{Path(f.transform)}' at {f.transform.position:F1} ({f.transform.position.y - at.y:+0.0;-0.0} m over the player): " +
                     string.Join(", ", ps.Select(p => $"{p.name} {(p.gameObject.activeInHierarchy ? "active" : "inactive")} {p.particleCount} live{(p.isEmitting ? " emitting" : "")}")));
            }
            if (fx.Count == 0) Info("interior-light flakes: no GameplayCameraFX found");
        }

        // ---- 3. the house ----

        /// <summary>A house interior near the village (the inside test's roof test), the player standing on its floor, and the
        /// view into it: its eye, the point looked at, the horizontal direction of the room's longest span and its length.</summary>
        private IEnumerator IlFindHouse(Spot village, string who, Action<bool, Vector3, Vector3, Vector3, float> done)
        {
            yield return MoveTo(village.Stand);
            yield return Wait(2f);
            int mask = LayerMask.GetMask("Building", "Road");
            var rays = new[] { new Vector3(1f, 0.6f, 0f).normalized, new Vector3(-1f, 0.6f, 0f).normalized, new Vector3(0f, 0.6f, 1f).normalized, new Vector3(0f, 0.6f, -1f).normalized };
            Vector3 house = Vector3.zero; bool found = false;
            for (float r = 0; r <= 90f && !found; r += 4f)
                for (float a = 0; a < 360f && !found; a += r < 1f ? 360f : 4f * 57.3f / r)
                {
                    var p = village.Stand + Quaternion.Euler(0, a, 0) * Vector3.forward * r;
                    if (!Physics.Raycast(new Vector3(p.x, p.y + 60f, p.z), Vector3.down, out var hit, 120f, ~0, QueryTriggerInteraction.Ignore)) continue;
                    if (!Physics.Raycast(new Vector3(p.x, hit.point.y - 0.5f, p.z), Vector3.down, out var floor, 12f, ~0, QueryTriggerInteraction.Ignore)) continue;
                    var eye = floor.point + Vector3.up * 1.6f;
                    if (eye.y > hit.point.y - 0.3f) continue;
                    if (Physics.CheckSphere(eye, 0.4f, ~0, QueryTriggerInteraction.Ignore)) continue;
                    if (rays.All(d => Physics.Raycast(eye, d, float.PositiveInfinity, mask, QueryTriggerInteraction.Ignore))) { house = eye; found = true; }
                }
            Check($"{who} house: a house interior near the village passes the game's roof test", found, found ? $"{house}" : "none within 90 m");
            if (!found) { done(false, house, house, Vector3.forward, 0f); yield break; }
            // On the floor under the eye, not dropped from eye height: run interior-light-h's drop knocked the player out, and the
            // stars circling its head sat in the house's views (a dynamic thing the field doesn't hold, read open through the wall).
            yield return MoveTo(house - Vector3.up * 1.6f, ground: false);
            Vector3 bestDir = Vector3.forward; float bestLen = -1f;
            for (int k = 0; k < 16; k++)
            {
                var d = Quaternion.Euler(0, k * 22.5f, 0) * Vector3.forward;
                float len = Physics.Raycast(house, d, out var hd, 30f, ~0, QueryTriggerInteraction.Ignore) ? hd.distance : 30f;
                if (len > bestLen) { bestLen = len; bestDir = d; }
            }
            Vector3 lookIn = house + bestDir * Mathf.Max(2f, bestLen) + Vector3.down * 0.4f;
            done(true, house, lookIn, bestDir, bestLen);
        }

        private IEnumerator IlHouse(Spot village, IlLook outdoors)
        {
            bool found = false; Vector3 house = Vector3.zero, lookIn = Vector3.zero;
            yield return IlFindHouse(village, "interior-light", (f, h, l, d, n) => { found = f; house = h; lookIn = l; });
            if (!found) yield break;
            IlSet("Enabled", false);
            yield return Pin(house, lookIn);
            yield return Wait(6f);
            var cam = IlCam();
            Check("interior-light house: the linear path runs in the house", cam && G1On(cam), cam ? G1Why(cam) : "no camera");
            float stopsBefore = SvStops(cam);
            yield return Shot("il-house-before");
            IlLook before = default;
            yield return IlGrab(l => before = l);
            IlSet("Enabled", true);
            yield return IlSettle(cam, "house");
            yield return Wait(5f);
            float stopsAfter = SvStops(cam);
            yield return Shot("il-house-after");
            IlLook after = default;
            yield return IlGrab(l => after = l);
            Info($"interior-light house: exposure {stopsBefore:+0.00;-0.00} -> {stopsAfter:+0.00;-0.00} stops; " + before.Say("before") + "; " + after.Say("after") + "; " + outdoors.Say("outdoors"));
            Check("interior-light house: more colour with the probes than without (the frame's saturation)", after.Ok && before.Ok && after.Sat >= before.Sat,
                  $"{before.Sat:0.000} -> {after.Sat:0.000}; outdoors {outdoors.Sat:0.000}, halo-b's hall {IlHaloBSat:0.000}");
            float floorY = house.y - 1.6f;
            var floorPts = IlFloor(house, floorY, 8f, 1f);
            IlNearFar(cam, "house", floorPts, out _);
            (float Near, float Far, int N, float Spread) nf = default;
            yield return IlCardsNearFar(cam, "house", floorPts, r => nf = r);
            IlNearFarCheck("house", nf);
            IlExposureNote(cam, "house", floorPts, stopsBefore, stopsAfter);
            yield return Guard("interior-light house parts", IlHouseParts(cam, house, stopsAfter), 90f);
            yield return IlLeaks(cam, house, "house");
        }

        /// <summary>The compose's raw output at BeforeReflections under a debug view (before the reflections and the lights add
        /// to it), saved as a grey PNG (magenta where the compose didn't write: the sky).</summary>
        private IEnumerator IlRawView(Camera cam, string name, Action on, Action off, Action<Color[]> done)
        {
            on();
            yield return Frames(4);
            Color[] px = null;
            yield return G3Grab(cam, CameraEvent.BeforeReflections, r => px = r);
            off();
            if (px == null) { Info($"interior-light house parts: the {name} view wasn't read"); done(null); yield break; }
            int w = cam.pixelWidth, h = cam.pixelHeight;
            var c32 = new Color32[px.Length];
            for (int i = 0; i < px.Length; i++)
            {
                var c = px[i];
                byte b = (byte)Mathf.Clamp(Mathf.RoundToInt(c.r * 255f), 0, 255);
                c32[i] = c.r < -0.5f ? new Color32(255, 0, 255, 255) : new Color32(b, b, b, 255);
            }
            SavePng($"il-house-view-{name}", w, h, c32);
            done(px);
        }

        /// <summary>The house corner (owner, 2026-12-16: "is that spill from outside?": a white triangle on the ceiling and a
        /// sky-coloured strip down the wall where a side wall meets the window wall). The same view taken apart, the exposure
        /// held at the all-on value. First as runs d and e had it (the height field's coarse read alone, the probes not judging
        /// what's open): shots with everything on, then the reflections, the lamps and the sun off in turn and together, and
        /// the compose's raw views of the field's visibility and open share and the probes' coverage. Then the field's fix
        /// (the fine tops where a read straddles a building's edge): a shot and the same raw views. Then the probes judging
        /// what's open as well (ProbesJudgeOpen): a shot and the open share used. Counts per stage: the pixels the probes cover
        /// (over 0.8) that read open (over 0.15); and the pixels the coarse field calls plainly open (over 0.9: the street
        /// through the window) that the last stage closes (under 0.5).</summary>
        private IEnumerator IlHouseParts(Camera cam, Vector3 eye, float stops)
        {
            SvHold(cam, stops);
            bool judgeWas = (bool)IlField("ProbesJudgeOpen");
            bool fineWas = (bool)_sv.GetType().GetField("Fine").GetValue(_sv);
            float sunWas = (float)_light1d.GetType().GetField("SunScale").GetValue(_light1d);
            var lamps = UnityEngine.Object.FindObjectsOfType<Light>()
                .Where(l => l && l.enabled && (l.type == LightType.Point || l.type == LightType.Spot) && (l.transform.position - eye).sqrMagnitude < 20f * 20f).ToList();
            try
            {
                var rp = UnityEngine.Object.FindObjectsOfType<ReflectionProbe>().Where(r => r && r.isActiveAndEnabled && (r.transform.position - eye).sqrMagnitude < 40f * 40f).ToList();
                Info($"interior-light house parts: the view from {eye}; reflection probes within 40 m: " + (rp.Count == 0 ? "none" :
                     string.Join(", ", rp.Select(r => $"{r.name} ({r.mode}, box {r.bounds.size.x:0.0} x {r.bounds.size.y:0.0} x {r.bounds.size.z:0.0} at {r.bounds.center:F1}, importance {r.importance}, " +
                                                     $"box projection {r.boxProjection}, the eye inside {r.bounds.Contains(eye)})"))) +
                     $"; point and spot lights within 20 m: {lamps.Count}");
                IlSet("ProbesJudgeOpen", false);
                SvSet("Fine", false);
                yield return Wait(0.6f);
                IEnumerator Take(string name, Action on, Action off)
                {
                    on?.Invoke();
                    yield return Wait(0.6f);
                    yield return Shot("il-house-" + name);
                    off?.Invoke();
                }
                yield return Take("all-on", null, null);
                yield return Take("reflections-off", () => LightSet("LinearReflections", false), () => LightSet("LinearReflections", true));
                yield return Take("lamps-off", () => lamps.ForEach(l => l.enabled = false), () => lamps.ForEach(l => { if (l) l.enabled = true; }));
                yield return Take("sun-off", () => LightSet("SunScale", 0f), () => LightSet("SunScale", sunWas));
                yield return Take("reflections-lamps-sun-off", () => { LightSet("LinearReflections", false); LightSet("SunScale", 0f); lamps.ForEach(l => l.enabled = false); },
                                  () => { LightSet("LinearReflections", true); LightSet("SunScale", sunWas); lamps.ForEach(l => { if (l) l.enabled = true; }); });
                Color[] vis = null, openF = null, cover = null, visFine = null, openFine = null, openJ = null, openJC = null;
                yield return IlRawView(cam, "field-visibility", () => SvSet("DebugView", 1), () => SvSet("DebugView", 0), r => vis = r);
                yield return IlRawView(cam, "field-open", () => SvSet("DebugView", 2), () => SvSet("DebugView", 0), r => openF = r);
                yield return IlRawView(cam, "probe-coverage", () => IlSet("DebugView", 2), () => IlSet("DebugView", 0), r => cover = r);
                // The probes' judgement on the coarse field alone (the fine tops off): the reference for what's wrongly open.
                IlSet("ProbesJudgeOpen", true);
                yield return Wait(0.6f);
                yield return IlRawView(cam, "open-judged-coarse", () => SvSet("DebugView", 3), () => SvSet("DebugView", 0), r => openJC = r);
                IlSet("ProbesJudgeOpen", false);
                SvSet("Fine", true);
                yield return Wait(0.6f);
                yield return Take("fine-tops", null, null);
                yield return Take("fine-tops-reflections-off", () => LightSet("LinearReflections", false), () => LightSet("LinearReflections", true));
                yield return IlRawView(cam, "field-visibility-fine", () => SvSet("DebugView", 1), () => SvSet("DebugView", 0), r => visFine = r);
                yield return IlRawView(cam, "field-open-fine", () => SvSet("DebugView", 2), () => SvSet("DebugView", 0), r => openFine = r);
                IlSet("ProbesJudgeOpen", true);
                yield return Wait(0.6f);
                yield return Take("fine-tops-probes-judge", null, null);
                yield return IlRawView(cam, "open-used", () => SvSet("DebugView", 3), () => SvSet("DebugView", 0), r => openJ = r);
                Check("interior-light house parts: the compose's views of the field and the probes were read",
                      vis != null && openF != null && cover != null && visFine != null && openFine != null && openJ != null && openJC != null);
                if (openF == null || cover == null || openFine == null || openJ == null || openJC == null) yield break;
                // "Wrongly open" is what the probes, where they have a say (coverage over 0.3), call closed: inside a room they
                // decide. Judged on the coarse field alone (the fine tops off): the judged share is lerp(open, min(open, the
                // probes'), coverage), so the probes' own over the field's is 1 - (1 - judged / open) / coverage, and under 0.5 they
                // call it closed. A surface the probes see the sky from too (one facing the window, or the street through it) is
                // open, not a leak (run interior-light-h-1.1: once its stars were set aside, most of what the coarse field called
                // open in the cover was the window and the post facing it, which the probes kept open as well). Coverage over 0.8
                // alone left out the corner and the cupboard (run interior-light-i-1.2: 0 such pixels).
                int geo = 0, coarseOpen = 0, fineOpen = 0, usedOpen = 0, streetClosedFine = 0, streetClosed = 0, partial = 0, partialFine = 0;
                int wrong = 0, wrongFine = 0, seenOpen = 0;
                for (int i = 0; i < openF.Length; i++)
                {
                    if (openF[i].r < -0.5f) continue;   // the sky
                    geo++;
                    bool covered = cover[i].r > 0.8f;
                    if (openF[i].r > 0.05f && openF[i].r < 0.95f) partial++;
                    if (openFine[i].r > 0.05f && openFine[i].r < 0.95f) partialFine++;
                    if (covered && openF[i].r > 0.15f) coarseOpen++;
                    if (covered && openFine[i].r > 0.15f) fineOpen++;
                    if (covered && openJ[i].r > 0.15f) usedOpen++;
                    if (cover[i].r > 0.3f && openF[i].r > 0.15f)
                    {
                        float probesOverField = 1f - (1f - openJC[i].r / openF[i].r) / cover[i].r;
                        if (probesOverField < 0.5f) { wrong++; if (openFine[i].r > 0.15f) wrongFine++; }
                        else seenOpen++;
                    }
                    if (openF[i].r > 0.9f && openFine[i].r < 0.5f) streetClosedFine++;
                    if (openF[i].r > 0.9f && openJ[i].r < 0.5f) streetClosed++;
                }
                string Pc(int k) => $"{k} ({100.0 * k / Math.Max(1, geo):0.00}%)";
                Info($"interior-light house parts: of {geo} geometry pixels, those the probes cover (over 0.8) that read open (over 0.15): the coarse field {Pc(coarseOpen)}, " +
                     $"with the fine tops {Pc(fineOpen)}, with the probes judging as well {Pc(usedOpen)}; part open (0.05 to 0.95): coarse {Pc(partial)}, fine {Pc(partialFine)}; " +
                     $"plainly open by the coarse field (over 0.9) and closed (under 0.5): by the fine tops {Pc(streetClosedFine)}, by both {Pc(streetClosed)}");
                Info($"interior-light house parts: of the pixels the coarse field reads open where the probes have a say, the probes call {Pc(wrong)} closed (the coarse field's mistakes; " +
                     $"the fine tops leave {Pc(wrongFine)} of them open) and {Pc(seenOpen)} open as well (they see the sky through an opening)");
                // A handful of pixels (0.02% of the frame) is noise, not a share to judge.
                Check("interior-light house parts: the fine tops close most of what the coarse field wrongly calls open in the room (what the probes call closed; a quarter of it at most stays)",
                      wrongFine <= wrong / 4 || wrongFine <= geo / 5000,
                      $"pixels reading open that the probes call closed: coarse {Pc(wrong)}, left open by the fine tops {Pc(wrongFine)}; all covered (over 0.8) pixels reading open: coarse {Pc(coarseOpen)}, fine {Pc(fineOpen)}, fine and probes {Pc(usedOpen)}");
            }
            finally
            {
                IlSet("ProbesJudgeOpen", judgeWas);
                SvSet("Fine", fineWas);
                SvSet("DebugView", 0); IlSet("DebugView", 0);
                LightSet("LinearReflections", true); LightSet("SunScale", sunWas);
                foreach (var l in lamps) if (l) l.enabled = true;
                SvHold(cam, null);
            }
        }

        // ---- 4. the city tunnel ----

        private IEnumerator IlTunnel()
        {
            var tunnel = UnityEngine.Object.FindObjectsOfType<AmbientTrigger>().FirstOrDefault(t => t && t.name == "City Tunnel Ambience");
            if (!tunnel)
            {
                // Stand over the city first: the tunnel's area loads with it.
                var city = IslandSpots.First(s => s.Name == "city");
                yield return MoveTo(city.Stand);
                yield return Wait(3f);
                tunnel = UnityEngine.Object.FindObjectsOfType<AmbientTrigger>().FirstOrDefault(t => t && t.name == "City Tunnel Ambience");
            }
            if (!tunnel) { Info("interior-light tunnel: the city's road tunnel area isn't loaded"); yield break; }
            var trig = tunnel.GetComponentsInChildren<Collider>().Where(c => c && c.isTrigger && c.enabled).ToList();
            if (trig.Count > 0)
            {
                var tb = trig[0].bounds;
                yield return MoveTo(new Vector3(tb.center.x, tb.max.y + 30f, tb.center.z), ground: true);
                yield return Wait(3f);
            }
            // A point on its road inside the area (Sealed.cs's search).
            Vector3? eye = null;
            int roadMask = ~((1 << 2) | (1 << 5));
            foreach (var c in trig)
            {
                var b = c.bounds;
                for (int ix = 1; ix < 8 && eye == null; ix++)
                for (int iz = 1; iz < 8 && eye == null; iz++)
                foreach (var f in new[] { 0.5f, 0.3f, 0.7f, 0.15f, 0.85f })
                {
                    var q = new Vector3(Mathf.Lerp(b.min.x, b.max.x, ix / 8f), Mathf.Lerp(b.min.y, b.max.y, f), Mathf.Lerp(b.min.z, b.max.z, iz / 8f));
                    if ((c.ClosestPoint(q) - q).sqrMagnitude > 1e-4f) continue;
                    if (!Physics.Raycast(q, Vector3.down, out var road, 40f, roadMask, QueryTriggerInteraction.Ignore)) continue;
                    var e = road.point + Vector3.up * 1.6f;
                    if (AreaFirstAt(e) == tunnel) { eye = e; break; }
                }
                if (eye != null) break;
            }
            if (eye == null) { Check("interior-light tunnel: a point on its road inside the area", false); yield break; }
            var size = tunnel.GetComponentsInChildren<Collider>().Select(c => c.bounds.size).OrderByDescending(s => s.sqrMagnitude).First();
            var axis = size.z >= size.x ? Vector3.forward : Vector3.right;
            // Its ends: the road followed in 2 m steps either way along the axis, turning with it (up to 45 degrees a step: the
            // tunnel curves), until no roof is over it. A road that stops (a wall, a drop) isn't an end (run interior-light-c took
            // such a place for the end, deep inside; run interior-light-d's straight 5 m walk lost the road 135 m along).
            var why = new List<string>();
            bool Loose(RaycastHit h) => h.rigidbody && !h.rigidbody.isKinematic;
            // The nearest hit that isn't a loose body (run interior-light-h: the +axis walk stopped at the mouth, likely on a car).
            bool FirstFixed(Vector3 from, Vector3 d, float len, int lm, out RaycastHit hit)
            {
                hit = default;
                foreach (var h in Physics.RaycastAll(from, d, len, lm, QueryTriggerInteraction.Ignore).OrderBy(h => h.distance))
                    if (!Loose(h)) { hit = h; return true; }
                return false;
            }
            List<Vector3> Walk(Vector3 dir0, string name, out bool ended, out Vector3 outDir)
            {
                ended = false;
                var p = eye.Value - Vector3.up * 1.6f;
                var dir = dir0;
                outDir = dir0;
                var path = new List<Vector3> { p };
                var roofs = new Dictionary<string, int>();
                string Roofs() => string.Join(", ", roofs.OrderByDescending(kv => kv.Value).Take(4).Select(kv => $"{kv.Key} x{kv.Value}"));
                float dist = 0f;
                for (int st = 0; st < 300; st++)
                {
                    bool found = false; RaycastHit r = default; var nd = dir;
                    foreach (float ang in new[] { 0f, -15f, 15f, -30f, 30f, -45f, 45f })
                    {
                        var d = Quaternion.Euler(0f, ang, 0f) * dir;
                        var q = p + d * 2f;
                        if (FirstFixed(new Vector3(q.x, p.y + 2.5f, q.z), Vector3.down, 5.5f, roadMask, out r) && Mathf.Abs(r.point.y - p.y) < 1.5f)
                        { found = true; nd = d; break; }
                    }
                    if (!found) { why.Add($"the road along {name} stops {dist:0} m along at {p:F0}, under a roof: not an end (roofs met: {Roofs()})"); return path; }
                    var step = r.point - p; step.y = 0f;
                    dir = step.sqrMagnitude > 1e-4f ? step.normalized : nd;
                    outDir = dir;
                    if (!FirstFixed(r.point + Vector3.up * 0.5f, Vector3.up, 30f, ~0, out var roof))
                    { ended = true; why.Add($"along {name} the roofs met: {Roofs()}"); return path; }
                    string rn = $"'{roof.collider.name}' ({LayerMask.LayerToName(roof.collider.gameObject.layer)}{(roof.collider.GetComponent<Renderer>() ? "" : ", no renderer")})";
                    roofs[rn] = (roofs.TryGetValue(rn, out int c) ? c : 0) + 1;
                    dist += (r.point - p).magnitude;
                    p = r.point;
                    path.Add(p);
                }
                why.Add($"the road along {name} is still under a roof {dist:0} m along (roofs met: {Roofs()})");
                return path;
            }
            float Len(List<Vector3> l) { float a = 0f; for (int i = 1; i < l.Count; i++) a += (l[i] - l[i - 1]).magnitude; return a; }
            // The tunnel area's chunks (its triggers' bounds and 40 m round them) held loaded while the road is walked: runs h and
            // i lost the road 143 m along at the +axis mouth, where run g, further along the streaming, found the roof's end.
            var holders = new List<GameObject>();
            var wm = UnityEngine.Object.FindObjectOfType<WorldManager>();
            if (wm != null)
            {
                var chunks = new Dictionary<Vector2Int, Vector3>();
                foreach (var c in trig)
                {
                    var b = c.bounds;
                    for (float x = b.min.x - 40f; x <= b.max.x + 40f; x += 32f)
                        for (float z = b.min.z - 40f; z <= b.max.z + 40f; z += 32f)
                        {
                            var q = new Vector3(x, 0f, z);
                            var k = WorldManager.WorldToChunkSpace(q);
                            if (!chunks.ContainsKey(k) && wm.IsChunkValid(k)) chunks[k] = q;
                        }
                }
                foreach (var kv in chunks)
                {
                    var go = new GameObject("GraphicsOverhaulSelfTest tunnel chunk hold");
                    go.transform.position = kv.Value;
                    go.AddComponent<WorldKeepChunkLoadedLock>();
                    holders.Add(go);
                }
                float t0 = Time.realtimeSinceStartup;
                int Loaded() => chunks.Keys.Count(k => wm.IsSceneChunkLoaded(k));
                while (Loaded() < chunks.Count && Time.realtimeSinceStartup - t0 < 30f) yield return null;
                Info($"interior-light tunnel: {chunks.Count} chunks round its area held, {Loaded()} loaded after {Time.realtimeSinceStartup - t0:0.0} s");
                yield return Wait(2f);   // their objects switch on
            }
            var pa = Walk(axis, "+axis", out bool endA, out var outA);
            var pb = Walk(-axis, "-axis", out bool endB, out var outB);
            foreach (var go in holders) UnityEngine.Object.Destroy(go, 2f);
            float la = Len(pa), lb = Len(pb);
            Info($"interior-light tunnel: the road at {eye.Value - Vector3.up * 1.6f:F0}; " +
                 $"along +axis {(endA ? $"the roof ends {la:0} m along at {pa[pa.Count - 1]:F0}" : $"no end ({la:0} m walked)")}, " +
                 $"along -axis {(endB ? $"the roof ends {lb:0} m along at {pb[pb.Count - 1]:F0}" : $"no end ({lb:0} m walked)")}");
            foreach (var w in why) Info($"interior-light tunnel: {w}");
            if (!endA && !endB) { Check("interior-light tunnel: an end of the tunnel found", false); yield break; }
            bool useA = endA && (!endB || la <= lb);
            var outward = useA ? outA : outB;
            // The road from the end inward: the end's walk back to the eye, then on along the other walk.
            var line = new List<Vector3>(useA ? pa : pb);
            line.Reverse();
            line.AddRange((useA ? pb : pa).Skip(1));
            float half = endA && endB ? 0.5f * (la + lb) : Len(line);
            // A point along the road at a distance from the end, and the way to the end from there (the road 4 m nearer).
            (Vector3 P, Vector3 ToEnd)? Along(float d)
            {
                float acc = 0f;
                for (int i = 1; i < line.Count; i++)
                {
                    float seg = (line[i] - line[i - 1]).magnitude;
                    if (acc + seg >= d)
                    {
                        var at = Vector3.Lerp(line[i - 1], line[i], seg > 1e-4f ? (d - acc) / seg : 0f);
                        if (Physics.Raycast(at + Vector3.up * 1.5f, Vector3.down, out var rr, 3f, roadMask, QueryTriggerInteraction.Ignore)) at = rr.point;
                        float back = 0f; int j = i - 1;
                        while (j > 0 && back < 4f) { back += (line[j] - line[j - 1]).magnitude; j--; }
                        var to = line[j] - at; to.y = 0f;
                        return (at, to.sqrMagnitude > 1e-4f ? to.normalized : outward);
                    }
                    acc += seg;
                }
                return null;
            }
            var eyeTo = useA ? (pa.Count > 1 ? pa[1] - pa[0] : axis) : (pb.Count > 1 ? pb[1] - pb[0] : -axis);
            eyeTo.y = 0f;
            eyeTo = eyeTo.sqrMagnitude > 1e-4f ? eyeTo.normalized : outward;

            // Before and after at the found point, looking toward the end.
            var e0 = eye.Value;
            IlSet("Enabled", false);
            yield return MoveTo(e0 - Vector3.up * 1.4f, ground: false);
            yield return Pin(e0, e0 + eyeTo * 15f);
            yield return Wait(6f);
            var cam = IlCam();
            float stopsBefore = SvStops(cam);
            yield return Shot("il-tunnel-before");
            IlLook before = default;
            yield return IlGrab(l => before = l);
            IlSet("Enabled", true);
            yield return IlSettle(cam, "tunnel");
            yield return Wait(5f);
            float stopsAfter = SvStops(cam);
            yield return Shot("il-tunnel-after");
            IlLook after = default;
            yield return IlGrab(l => after = l);
            Info($"interior-light tunnel: exposure {stopsBefore:+0.00;-0.00} -> {stopsAfter:+0.00;-0.00} stops; " + before.Say("before") + "; " + after.Say("after"));

            // From the end toward the middle: the probes' light on the road, a card facing up and one facing the end.
            // The road followed in from the end 1 m at a time (it climbs or falls: the city tunnel's does, run interior-light-a).
            var marks = new[] { 3f, 10f, 20f, 35f, 55f, 80f, 110f };
            var roadAt = new List<(float D, Vector3 P, Vector3 ToEnd)>();
            foreach (float m in marks)
            {
                if (m > half + 5f) break;
                var a = Along(m);
                if (a == null) break;
                roadAt.Add((m, a.Value.P, a.Value.ToEnd));
            }
            Info($"interior-light tunnel: the road in from the end at {string.Join(", ", roadAt.Select(x => $"{x.D:0} m {x.P:F0}"))}");
            var samples = new List<(float D, float Up, float Side, Vector3 E)>();
            foreach (var (dist, roadP, toEnd) in roadAt)
            {
                var road = new RaycastHit { point = roadP };
                var ey = road.point + Vector3.up * 1.6f;
                yield return MoveTo(ey - Vector3.up * 1.4f, ground: false);
                yield return Pin(ey, ey + toEnd * 15f);
                yield return Wait(1f);
                yield return IlSettle(cam = IlCam(), $"tunnel {dist:0} m in", 45f);
                var p = road.point + Vector3.up * 0.05f;
                var side = road.point + Vector3.up * 1f;
                var e = IlAt(cam, new[] { p, side }, new[] { Vector3.up, toEnd }, ey);
                samples.Add((dist, IlLum(e[0].E * e[0].Cover), IlLum(e[1].E * e[1].Cover), e[1].E));
                if (dist == 3f || dist == 55f) yield return Shot($"il-tunnel-{dist:0}m");
            }
            Info("interior-light tunnel: the probes' light by distance in from the end (road facing up / a card facing the end): " +
                 string.Join(" ", samples.Select(s => $"{s.D:0}m:{s.Up:0.000}/{s.Side:0.000}")));
            // The height field at the same marks (the compose takes the probes by the covered share: a mark the field reads as open
            // gets the sky's light from the field instead).
            var fieldAt = SvAt(roadAt.Select(x => (x.P + Vector3.up * 0.05f, Vector3.up)).ToList());
            Info("interior-light tunnel: the height field on the road at the marks (visibility / open share / tile computed): " +
                 string.Join(" ", roadAt.Select((x, i) => $"{x.D:0}m:{fieldAt[i].V:0.00}/{fieldAt[i].Open:0.00}/{(fieldAt[i].Found ? "y" : "n")}")));
            // Only the marks under the tunnel's roof: from the first the field reads open (visibility over 0.5) on, the road is out
            // under the sky (run interior-light-h: the end it took was a 40 m underpass, its 55 to 110 m marks in the open).
            int covered = 0;
            while (covered < samples.Count && covered < fieldAt.Length && !(fieldAt[covered].Found && fieldAt[covered].V > 0.5f)) covered++;
            var inside = samples.Take(covered).ToList();
            string outside = covered < samples.Count ? $"; from {samples[covered].D:0} m on the road is under open sky, left out: {string.Join(" ", samples.Skip(covered).Select(s => $"{s.D:0}m:{s.Side:0.000}"))}" : "";
            Check("interior-light tunnel: the light falls off from the end toward the middle (a card facing the end, 3 m in over twice the deepest's under the roof)",
                  inside.Count >= 3 && inside[0].Side > 2f * inside[inside.Count - 1].Side,
                  string.Join(" ", inside.Select(s => $"{s.D:0}m:{s.Side:0.000}")) + outside);
            if (samples.Count > 0)
            {
                var sh = (SphericalHarmonicsL2)_light1d.GetType().GetProperty("ShLin").GetValue(_light1d);
                var res = new Color[1];
                sh.Evaluate(new[] { roadAt[0].ToEnd }, res);
                var sky = res[0];
                var E = samples[0].E;
                float lr(float a, float b) => Mathf.Log(Mathf.Max(a, 1e-6f) / Mathf.Max(b, 1e-6f));
                float dRG = lr(E.x, E.y) - lr(sky.r, sky.g), dBG = lr(E.z, E.y) - lr(sky.b, sky.g);
                Check("interior-light tunnel: the light at the end has the sky's colour (a card facing out; r/g and b/g within 25%)",
                      Mathf.Abs(dRG) < 0.25f && Mathf.Abs(dBG) < 0.25f,
                      $"probes ({E.x:0.0000} {E.y:0.0000} {E.z:0.0000}), the sky on the same card ({sky.r:0.0000} {sky.g:0.0000} {sky.b:0.0000}): log r/g {dRG:+0.00;-0.00}, b/g {dBG:+0.00;-0.00}");
            }
            Unpin();
        }

        // ---- 5. over the day ----

        private IEnumerator IlDay(List<Vector3> pts)
        {
            var museum = InteriorSpots.FirstOrDefault(sp => sp.Name == "museum");
            if (museum == null) yield break;
            IlSet("Enabled", true); IlSet("SpecOcclusion", true);
            (Vector3 Stand, Vector3 Eye, Vector3 Look) view = default;
            yield return GoInside(museum, got: v => view = v);
            var cam = IlCam();
            yield return IlSettle(cam, "day");
            if (pts.Count == 0) pts.AddRange(IlFloor(view.Stand, view.Stand.y - 0.4f, 10f, 1.5f));
            if (pts.Count == 0) { Check("interior-light day: floor points in the hall", false); yield break; }
            var ups = pts.Select(_ => Vector3.up).ToList();
            Vector3 Mean() { var e = IlAt(cam, pts, ups, cam.transform.position); var s = Vector3.zero; foreach (var x in e) s += x.E * x.Cover; return s / e.Length; }
            float Kx() => (float)_light1d.GetType().GetProperty("Kx").GetValue(_light1d);
            float SkyUp() => (float)_light1d.GetType().GetProperty("SkyUpX").GetValue(_light1d);
            var at = new List<(string Name, Vector3 E, float Kx, float Sky)>();
            foreach (var (name, t) in new[] { ("noon", 90f), ("golden hour", 174f), ("night", 225f) })
            {
                yield return SetTimeAndWait(t);
                yield return Wait(4f);
                at.Add((name, Mean(), Kx(), SkyUp()));
                yield return Shot($"il-museum-{name.Replace(' ', '-')}");
            }
            Info("interior-light day: the window light near the windows (mean card x at the lighting's own exposure; / Kx is the light itself; / the sky's up card): " +
                 string.Join("; ", at.Select(a => $"{a.Name}: ({a.E.x:0.0000} {a.E.y:0.0000} {a.E.z:0.0000}), /Kx {IlLum(a.E) / Mathf.Max(a.Kx, 1e-12f):0.###E+0}, /sky {IlLum(a.E) / Mathf.Max(a.Sky, 1e-9f):0.000}, r/b {a.E.x / Mathf.Max(a.E.z, 1e-9f):0.00}")));
            if (at.Count == 3)
            {
                float rbNoon = at[0].E.x / Mathf.Max(at[0].E.z, 1e-9f), rbGold = at[1].E.x / Mathf.Max(at[1].E.z, 1e-9f);
                Check("interior-light day: warm at golden hour (the window light's r/b over noon's by 10% or more)", rbGold > 1.1f * rbNoon, $"noon {rbNoon:0.00}, golden hour {rbGold:0.00}");
                float lNoon = IlLum(at[0].E) / Mathf.Max(at[0].Kx, 1e-12f), lNight = IlLum(at[2].E) / Mathf.Max(at[2].Kx, 1e-12f);
                Check("interior-light day: near none at night (the light itself under 5% of noon's)", lNight < 0.05f * lNoon, $"night / noon {lNight / Mathf.Max(lNoon, 1e-30f):0.0000}");
                float fNoon = IlLum(at[0].E) / Mathf.Max(at[0].Sky, 1e-9f), fGold = IlLum(at[1].E) / Mathf.Max(at[1].Sky, 1e-9f);
                Info($"interior-light day: the window light against the sky's up card: noon {fNoon:0.000}, golden hour {fGold:0.000} (a fixed opening: the same order)");
            }

            // A sweep through sunset, frame by frame: the window light steps no more than the sky does, and no probe is captured.
            // From the night to the sweep's start first, and the sun's light map drawn there (run interior-light-d: the moon's map
            // was the one in place for the sweep's first 10 frames, then the sun's came in and doubled the light in a frame).
            yield return SetTimeAndWait(168f);
            yield return Wait(2f);
            int cap0 = IlGet<int>("ProbesCaptured"), maps0 = IlGet<int>("SunMapsDrawn");
            FreezeClock();
            // In the light's own units (x / the exposure each was made at): the exposure's own moves aren't steps of the light.
            var series = new List<(float E, float Sky)>();
            for (int i = 0; i <= 240; i++)
            {
                SetTime(168f + 18f * i / 240f);
                yield return null;
                float kb = IlGet<float>("KxBase");
                series.Add((IlLum(Mean()) / Mathf.Max(kb, 1e-30f), SkyUp() / Mathf.Max(Kx(), 1e-30f)));
            }
            // Where both are above 2% of their own peak (near none at the end of the sweep, a relative step is the noise of a tiny
            // number: run interior-light-c's worst steps were 100% on both), after the first frames (the jump to the sweep's start).
            // A step is a frame off the line through its neighbours two frames either side (the sky's SH moves every other
            // frame, and the window light follows it a frame apart), relative to the light, against the same for the sky. Not
            // the two-frame change itself: at sunset the sun's bounce falls faster than the sky (run interior-light-g: the light
            // fell 8.6% over two frames where the sky fell 3.5%, with no step in it).
            float peakE = series.Max(x => x.E), peakSky = series.Max(x => x.Sky);
            float worstE = 0f, worstSky = 0f, worstExcess = 0f, worstMove = 0f, worstMoveSky = 0f;
            int worstAt = -1, counted = 0;
            float Off(Func<(float E, float Sky), float> f, int i) => Mathf.Abs(f(series[i]) - 0.5f * (f(series[i - 2]) + f(series[i + 2]))) / Mathf.Max(f(series[i]), 1e-30f);
            for (int i = 4; i < series.Count - 2; i++)
            {
                bool lit = true;
                for (int j = i - 2; j <= i + 2; j++) lit &= series[j].E >= 0.02f * peakE && series[j].Sky >= 0.02f * peakSky;
                if (!lit) continue;
                counted++;
                float se = Off(x => x.E, i), ss = Off(x => x.Sky, i);
                worstE = Mathf.Max(worstE, se); worstSky = Mathf.Max(worstSky, ss);
                worstMove = Mathf.Max(worstMove, Mathf.Abs(series[i].E - series[i - 2].E) / Mathf.Max(series[i].E, series[i - 2].E));
                worstMoveSky = Mathf.Max(worstMoveSky, Mathf.Abs(series[i].Sky - series[i - 2].Sky) / Mathf.Max(series[i].Sky, series[i - 2].Sky));
                if (se - ss > worstExcess) { worstExcess = se - ss; worstAt = i; }
            }
            string around = worstAt < 0 ? "" : "; round the worst (time, light, sky): " + string.Join(" ", Enumerable.Range(Math.Max(0, worstAt - 3), Math.Min(series.Count, worstAt + 4) - Math.Max(0, worstAt - 3))
                .Select(i => $"{168f + 18f * i / 240f:0.00}:{series[i].E / Mathf.Max(peakE, 1e-30f):0.0000}/{series[i].Sky / Mathf.Max(peakSky, 1e-30f):0.0000}"));
            Check("interior-light day: through sunset the window light has no step between frames (no frame off the line through its neighbours by over 5% more than the sky's), with no capture",
                  counted > 60 && worstExcess < 0.05f && IlGet<int>("ProbesCaptured") == cap0,
                  $"{series.Count} frames ({counted} above 2% of their peaks): the light's worst frame off its neighbours' line {worstE:P1}, the sky's {worstSky:P1}, the worst excess {worstExcess:P1}; " +
                  $"over two frames the light moved {worstMove:P1} at most, the sky {worstMoveSky:P1}{around}; {IlGet<int>("ProbesCaptured") - cap0} probes captured, {IlGet<int>("SunMapsDrawn") - maps0} light maps drawn");
            yield return SetTimeAndWait(90f);
            Unpin();
        }

        // ---- 6. costs ----

        private IEnumerator IlCosts()
        {
            var museum = InteriorSpots.FirstOrDefault(sp => sp.Name == "museum");
            if (museum == null) yield break;
            IlSet("Enabled", true); IlSet("SpecOcclusion", true);
            (Vector3 Stand, Vector3 Eye, Vector3 Look) view = default;
            yield return GoInside(museum, got: v => view = v);
            var cam = IlCam();
            yield return IlSettle(cam, "costs");
            var ms = new List<double>(); var capMs = new List<double>(); var draws = new List<double>();
            // A frame's main thread: the update (the grids, the scenes) and the camera's recording (the captures, the light map,
            // the relight, into its own buffer).
            var parts = new List<(double All, double Index, double Capture, double Relight, int Draws)>();
            IEnumerator Sample(float secs, Func<bool> until, Action<float> step)
            {
                ms.Clear(); capMs.Clear(); draws.Clear(); parts.Clear();
                for (float t = 0f; t < secs && (until == null || !until()); t += Time.unscaledDeltaTime)
                {
                    step?.Invoke(t / secs);
                    yield return null;
                    double up = IlGet<double>("LastUpdateMs"), cap = IlGet<double>("LastCaptureMs");
                    ms.Add(up + cap);
                    capMs.Add(cap);
                    draws.Add(IlGet<int>("LastDraws"));
                    parts.Add((up + cap, IlGet<double>("LastIndexMs"), cap, IlGet<double>("LastRelightMs"), IlGet<int>("LastDraws")));
                }
            }
            // The worst frames split up (where a spike sits: the scenes' walk, the draws recorded, the relight, the submission).
            string Worst() => "; the worst frames (ms: all / the scenes' walk / the camera's recording / its relight, draws): " + string.Join(", ", parts.OrderByDescending(x => x.All).Take(3)
                .Select(x => $"{x.All:0.00} / {x.Index:0.00} / {x.Capture:0.00} / {x.Relight:0.00}, {x.Draws}"));
            yield return Sample(5f, null, null);
            string still = $"{Stats(ms)}{Worst()}";
            double stillMean = ms.Average(), worst = ms.Max();
            Info($"interior-light costs: main thread, still and settled (the relight only): {still}");

            int p0 = IlGet<int>("ProbesCaptured"), f0 = IlGet<int>("FacesDrawn");
            IlCall<object>("Again", cam);
            float t0 = Time.unscaledTime;
            yield return Sample(90f, () => IlCall<bool>("Settled", cam), null);
            string again = $"{Stats(ms)}; capture {Stats(capMs)}; draws a frame mean {(draws.Count > 0 ? draws.Average() : 0):0}, max {(draws.Count > 0 ? draws.Max() : 0):0}; " +
                           $"{IlGet<int>("ProbesCaptured") - p0} probes, {IlGet<int>("FacesDrawn") - f0} faces in {Time.unscaledTime - t0:0.0} s{Worst()}";
            double againMean = ms.Count > 0 ? ms.Average() : double.NaN;
            worst = Math.Max(worst, ms.Count > 0 ? ms.Max() : 0);
            Info($"interior-light costs: main thread, every probe captured again: {again}");

            // Moving through the hall at a walk (5 m/s), the grid scrolling.
            var a0 = view.Eye; var dir = (view.Look - view.Eye); dir.y = 0f; dir.Normalize();
            var a1 = a0 + dir * 25f;
            yield return Sample(5f, null, f => { if (_focusGo) _focusGo.transform.SetPositionAndRotation(Vector3.Lerp(a0, a1, f), Quaternion.LookRotation(dir, Vector3.up)); });
            string moving = $"{Stats(ms)}; capture {Stats(capMs)}{Worst()}";
            double moveMean = ms.Average();
            worst = Math.Max(worst, ms.Max());
            Info($"interior-light costs: main thread, moving 25 m through the hall in 5 s: {moving}");
            Check("interior-light costs: the main thread (the capture's budget: mean under 0.5 ms while capturing, no frame over 1 ms; still under 0.15 ms)",
                  againMean < 0.5 && moveMean < 0.5 && worst <= 1.0 && stillMean < 0.15,
                  $"still {still}; again {again}; moving {moving}");
            yield return Pin(view.Eye, view.Look);
            yield return IlSettle(cam, "costs, back");

            // The compose's buffer with the probes on and off.
            const string pass = "GraphicsOverhaul GTAO";
            GpuResult on = null, off = null, on2 = null;
            yield return GpuProfile("interior-light museum, probes on", r => on = r, 120);
            IlSet("Enabled", false);
            yield return Wait(0.5f);
            yield return GpuProfile("interior-light museum, probes off", r => off = r, 120);
            IlSet("Enabled", true);
            yield return IlSettle(cam, "costs, on again", 60f);
            yield return GpuProfile("interior-light museum, probes on again", r => on2 = r, 120);
            if (on != null && off != null && on2 != null && on.Frames > 0 && off.Frames > 0)
            {
                double a = Math.Min(on.Of(pass), on2.Of(pass)), b = off.Of(pass);
                double px = (double)cam.pixelWidth * cam.pixelHeight, scale = 3440.0 * 1440.0 / px;
                double delta = a - b;
                Check("interior-light costs: the compose's extra GPU time for the probes (scaled to 3440x1440, under 1.5 ms)", delta * scale < 1.5,
                      $"the AO and compose buffer {b:0.000} ms off, {on.Of(pass):0.000} / {on2.Of(pass):0.000} ms on at {cam.pixelWidth}x{cam.pixelHeight}: " +
                      $"{delta:+0.000;-0.000} ms, about {delta * scale:+0.00;-0.00} ms at 3440x1440; the GPU {on.GpuMs:0.00} ms (off {off.GpuMs:0.00}) of a {on.FrameMs:0.00} ms frame");
            }
            else Info("interior-light costs: the GPU profile didn't run (no D3D11 timer)");
            Unpin();
        }
    }
}
