// lamp-leak's stair-step view (the owner, 1.2 at Ultra: "at specific angles, shadows have a lot of stairstepping ... i'm looking
// at interior light shadows that go outside"). A lit room's light falls out through its door onto the ground, and a frame's
// shadow edge there, metres from the light and at a grazing angle, magnifies the cube's texels into steps. The view is found by
// rays from the garage's light (light-g11): the farthest edge on open ground outside where one ray reaches the ground and its
// neighbour a degree over stops on something nearer. The camera sits low beyond it, looking back along the edge.
// The measure: the edge's 50% line in the light's shadow term alone (its share of the frame shadowed over its share with no
// shadow at all, no live shadow, static cube or guard: the ground's texture and the falloff cancel), crossing by crossing
// along the edge, against a quadratic fitted through them: the RMS of what's left, in pixels.
// A smooth edge leaves a tenth of a pixel or two; a texel's steps, or a filter pattern's wobble, a pixel or more. (On the
// frame's light instead, the ground's texture moves a soft edge's 50% line: run g read 0.87 px off a smooth penumbra.) The
// other point lights near are switched off for it, so the garage's light has a live shadow at any setting. Measured as the
// mod had it (Unity's hard read, a fixed 1024 cube: High at Ultra) and as it has it now, at the shipping setting and at Ultra.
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
        private IEnumerator LkStairs(float ts0, BepInEx.Configuration.ConfigEntryBase q, string ship)
        {
            Time.timeScale = ts0;
            if (Mathf.Abs(Mathf.DeltaAngle(ModTime.TimeOfDay, LkNight)) > 1f) yield return SetTimeAndWait(LkNight);
            var lpos = new Vector3(273.24f, 39.08f, -22.75f);
            yield return MoveTo(new Vector3(283.8f, 33f, -12.2f));
            yield return Wait(2f);
            var l = LkIndoorLights(lpos, 3f).FirstOrDefault();
            if (!l) { Check("lamp-leak stairs: the garage's light (light-g11) is there", false); yield break; }
            // The edge: per elevation, rays a degree apart round the light.
            Vector3 best = Vector3.zero; float bestD = 0f;
            var L = l.transform.position;
            for (float el = -8f; el >= -40f; el -= 4f)
            {
                Vector3? prevGround = null; bool prevOut = false; float prevDist = 0f;
                for (float az = 0f; az <= 360f; az += 1f)
                {
                    var dir = Quaternion.Euler(-el, az, 0f) * Vector3.forward;
                    bool outside = false; float dist = 0f; Vector3 hp = Vector3.zero;
                    if (Physics.Raycast(L, dir, out var hit, 2f * l.range, LkMask, QueryTriggerInteraction.Ignore))
                    {
                        dist = hit.distance; hp = hit.point;
                        outside = hit.normal.y > 0.8f && !Physics.Raycast(hit.point + Vector3.up * 0.1f, Vector3.up, 30f, LkMask, QueryTriggerInteraction.Ignore);
                    }
                    // Lit open ground beside something nearer the light: a shadow's edge on the ground outside.
                    if (az > 0f && outside != prevOut && dist > 0f && prevDist > 0f)
                    {
                        var g = outside ? hp : prevGround.Value;
                        float near = outside ? prevDist : dist, far = outside ? dist : prevDist;
                        float gd = (g - L).magnitude;
                        if (near < far - 0.5f && gd > 4f && gd < 14f && gd > bestD) { bestD = gd; best = g; }
                    }
                    prevOut = outside; prevDist = dist; prevGround = outside ? hp : (Vector3?)null;
                    if (!outside) prevGround = hp;
                }
            }
            if (bestD <= 0f) { Check("lamp-leak stairs: an edge of the garage light's shadow on open ground outside was found", false); yield break; }
            var radial = new Vector3(best.x - L.x, 0f, best.z - L.z).normalized;
            var eye = best + radial * 3f + Vector3.up * 0.45f;
            if (Physics.CheckSphere(eye, 0.2f, LkMask, QueryTriggerInteraction.Ignore)) eye += Vector3.up * 0.5f;
            Info($"lamp-leak stairs: '{WxPath(l.transform)}' at {L}; the edge at {best}, {bestD:0.0} m from it; eye {eye}");
            yield return MoveTo(best + radial * 5f);
            yield return Pin(eye, best);
            yield return Wait(2f);
            Time.timeScale = 0f;
            var cam = G1Cam();
            if (!cam) yield break;
            if (_lkFov0 > 0f) cam.fieldOfView = _lkFov0;
            var sp = cam.WorldToScreenPoint(best);
            var T = _lkLamp.GetType();
            object phys0 = _light1d.GetType().GetField("PointLampsPhysical").GetValue(_light1d);
            object soft0 = T.GetField("SoftOn").GetValue(_lkLamp), own0 = T.GetField("OwnRead").GetValue(_lkLamp), fixed0 = T.GetField("FixedRes").GetValue(_lkLamp);
            var rows = new List<string>();
            var rms = new Dictionary<string, float>();
            var lights = new List<Light> { l };
            LwAdd(l);
            var others = new List<Light>();
            foreach (var o in UnityEngine.Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                if (o != l && o.enabled && o.type == LightType.Point && (o.transform.position - L).sqrMagnitude < 80f * 80f) { o.enabled = false; others.Add(o); }
            var states = new Dictionary<string, bool>();
            try
            {
                foreach (var (name, quality, own, soft, fixedRes, taps) in new[]
                {
                    ("before (Unity's hard read, 1024)", "Ultra", false, false, 1024, 0),
                    ($"now at {ship}", ship, true, true, 0, 0),
                    ($"now at {ship} with 4 taps", ship, true, true, 0, 4),
                    ("now at Ultra", "Ultra", true, true, 0, 0),
                })
                {
                    q.SetSerializedValue(quality);
                    T.GetField("OwnRead").SetValue(_lkLamp, own); T.GetField("SoftOn").SetValue(_lkLamp, soft); T.GetField("FixedRes").SetValue(_lkLamp, fixedRes);
                    T.GetField("FixedTaps").SetValue(_lkLamp, taps);
                    Time.timeScale = ts0; yield return Wait(0.5f); Time.timeScale = 0f;   // the shadow's fade in (0.4 s)
                    LkFrame f = null;
                    yield return LkContrib(null, lights, r => f = r);
                    _lw.TryGetValue(l.GetInstanceID(), out var rec);
                    bool shadowed = rec != null && rec.Sh != LightShadows.None;
                    states[name] = shadowed;
                    string state = shadowed ? $"shadowed (strength {rec.Str:0.##})" : "not shadowed";
                    if (f == null) { rows.Add($"{name}: not read"); continue; }
                    // The shadow term: the light's share over its share unshadowed (no live shadow, cube or guard), on the same
                    // physical scale: with neither cube nor guard an unshadowed point light takes the game's scale, some 1/70 of it,
                    // and the ratio sat at 1 down to the penumbra's last percent (the "50% line" was its tail, and on 1.1's darker
                    // ground the unshadowed share fell under the 0.01 cut: a speckled 0, lampleak-x-1.1 4.4 px).
                    LkFrame u = null;
                    T.GetField("LiveOn").SetValue(_lkLamp, false); T.GetField("CubeOn").SetValue(_lkLamp, false); T.GetField("Guard").SetValue(_lkLamp, false);
                    LightSet("PointLampsPhysical", true);
                    Time.timeScale = ts0; yield return Wait(0.5f); Time.timeScale = 0f;
                    yield return LkContrib(null, lights, r => u = r);
                    LightSet("PointLampsPhysical", phys0);
                    T.GetField("LiveOn").SetValue(_lkLamp, true); T.GetField("CubeOn").SetValue(_lkLamp, true); T.GetField("Guard").SetValue(_lkLamp, true);
                    Time.timeScale = ts0; yield return Wait(0.5f); Time.timeScale = 0f;
                    if (u == null || u.C.Length != f.C.Length) { rows.Add($"{name}: {state}; the unshadowed frame not read"); continue; }
                    var term = new float[f.C.Length];
                    for (int i = 0; i < term.Length; i++) term[i] = u.C[i] > 0.01f ? Mathf.Clamp01(f.C[i] / u.C[i]) : 0f;
                    var sf = new LkFrame { Px = f.Px, C = term, W = f.W, H = f.H };
                    var (r0, mx, n, orient) = LkEdgeSteps(term, f.W, f.H, (int)(sp.x * f.W / cam.pixelWidth), (int)(sp.y * f.H / cam.pixelHeight));
                    // The penumbra's dark end too (15%): where the static cube blocks all its taps the live read is skipped, dark,
                    // so a cut there would step along the static cube's texels.
                    var (r15, mx15, n15, _) = LkEdgeSteps(term, f.W, f.H, (int)(sp.x * f.W / cam.pixelWidth), (int)(sp.y * f.H / cam.pixelHeight), 0.15f);
                    rms[name] = r0;
                    rows.Add($"{name}: {state}; the edge's steps RMS {r0:0.###} px, most {mx:0.##} px over {n} crossings ({orient}); " +
                             $"its 15% line {r15:0.###} px, most {mx15:0.##} over {n15}");
                    LkStairsCrop(sf, (int)(sp.x * f.W / cam.pixelWidth), (int)(sp.y * f.H / cam.pixelHeight), $"lkstairs-{name.Split(' ')[0]}-{quality}{(taps > 0 ? $"-{taps}taps" : "")}");
                }
            }
            finally
            {
                foreach (var o in others) if (o) o.enabled = true;
                if (l) l.enabled = true;
                T.GetField("LiveOn").SetValue(_lkLamp, true); T.GetField("CubeOn").SetValue(_lkLamp, true); T.GetField("Guard").SetValue(_lkLamp, true);
                T.GetField("OwnRead").SetValue(_lkLamp, own0); T.GetField("SoftOn").SetValue(_lkLamp, soft0); T.GetField("FixedRes").SetValue(_lkLamp, fixed0);
                T.GetField("FixedTaps").SetValue(_lkLamp, 0);
                LightSet("PointLampsPhysical", phys0);
                q.SetSerializedValue(ship);
                Time.timeScale = ts0;
            }
            Info("lamp-leak stairs: " + string.Join("; ", rows));
            float before = rms.TryGetValue("before (Unity's hard read, 1024)", out var b) ? b : float.NaN;
            foreach (var kv in rms.Where(x => !x.Key.StartsWith("before")))
                // A texel here is some 6 px on screen at 512 a face (13.7 m from the lamp, 3 m from the eye): a hard read steps by it.
                // Within a pixel of a smooth curve, no step shows.
                Check($"lamp-leak stairs: {kv.Key}, the lamp's live shadow edge outside is smooth (its shadow term's 50% line within 1 px RMS of a smooth curve)",
                      !float.IsNaN(kv.Value) && kv.Value < 1f && states.TryGetValue(kv.Key, out bool sh) && sh,
                      $"{kv.Value:0.###} px{(states.TryGetValue(kv.Key, out bool s2) && s2 ? "" : ", the light not shadowed")}; the old hard read {before:0.###} px");
        }

        /// <summary>The box the steps are measured in, three times over (the frame | the light's share), for the eye.</summary>
        private static void LkStairsCrop(LkFrame f, int cx, int cy, string name)
        {
            int bw = Math.Min(240, f.W / 3), bh = Math.Min(160, f.H / 3), s = 3;
            int x0 = Mathf.Clamp(cx - bw / 2, 1, f.W - bw - 1), y0 = Mathf.Clamp(cy - bh / 2, 1, f.H - bh - 1);
            var t = new Texture2D(2 * bw * s + 4, bh * s, TextureFormat.RGBA32, false);
            var px = new Color32[t.width * t.height];
            for (int y = 0; y < bh * s; y++)
                for (int x = 0; x < bw * s; x++)
                {
                    int i = (y0 + y / s) * f.W + x0 + x / s;
                    px[y * t.width + x] = f.Px[i];
                    byte g = (byte)Mathf.Clamp(f.C[i] * 255f, 0f, 255f);
                    px[y * t.width + bw * s + 4 + x] = new Color32(g, g, g, 255);
                }
            LkSave(t, px, name);
        }

        /// <summary>An edge's steps: in a box round (cx, cy), the 50% crossings of the lit level along the edge (per column for a
        /// mostly level edge, per row for an upright one), each the one nearest the last, a quadratic fitted through them, and the
        /// RMS and most of what's left.</summary>
        private static (float Rms, float Max, int N, string Orient) LkEdgeSteps(float[] c, int w, int h, int cx, int cy, float frac = 0.5f)
        {
            int bw = Math.Min(240, w / 3), bh = Math.Min(160, h / 3);
            int x0 = Mathf.Clamp(cx - bw / 2, 1, w - bw - 1), y0 = Mathf.Clamp(cy - bh / 2, 1, h - bh - 1);
            var vals = new List<float>();
            double gx = 0, gy = 0;
            for (int y = y0; y < y0 + bh; y++)
                for (int x = x0; x < x0 + bw; x++)
                {
                    vals.Add(c[y * w + x]);
                    gx += Math.Abs(c[y * w + x + 1] - c[y * w + x - 1]);
                    gy += Math.Abs(c[(y + 1) * w + x] - c[(y - 1) * w + x]);
                }
            vals.Sort();
            float lit = vals[(int)(vals.Count * 0.9f)], level = frac * lit;
            if (lit < 0.02f) return (float.NaN, float.NaN, 0, "no light in the box");
            bool level_ = gy > gx;   // the brightness changes up and down: a level edge, crossings per column
            int along = level_ ? bw : bh, across = level_ ? bh : bw;
            float At(int a, int b) => level_ ? c[(y0 + b) * w + x0 + a] : c[(y0 + a) * w + x0 + b];
            var pts = new List<Vector2>();
            float last = across / 2f;
            for (int a = 0; a < along; a++)
            {
                float bestB = float.NaN, bestDist = float.MaxValue;
                for (int b = 0; b + 1 < across; b++)
                {
                    float v0 = At(a, b), v1 = At(a, b + 1);
                    if ((v0 - level) * (v1 - level) > 0f || v0 == v1) continue;
                    float t = (level - v0) / (v1 - v0), pos = b + t;
                    if (Mathf.Abs(pos - last) < bestDist) { bestDist = Mathf.Abs(pos - last); bestB = pos; }
                }
                if (float.IsNaN(bestB) || (pts.Count > 0 && bestDist > 4f)) continue;
                pts.Add(new Vector2(a, bestB)); last = bestB;
            }
            if (pts.Count < 20) return (float.NaN, float.NaN, pts.Count, "too few crossings");
            // Least squares for b = p0 + p1 a + p2 a^2, then again without the crossings far off it (the shadows of the snow's
            // own drifts that meet the edge: over 3 robust deviations and 2 px), which are the ground's relief, not steps.
            double[] Fit(List<Vector2> ps)
            {
                double s0 = ps.Count, s1 = 0, s2 = 0, s3 = 0, s4 = 0, t0 = 0, t1 = 0, t2 = 0;
                foreach (var p in ps) { double a = p.x, a2 = a * a; s1 += a; s2 += a2; s3 += a2 * a; s4 += a2 * a2; t0 += p.y; t1 += a * p.y; t2 += a2 * p.y; }
                var m = new double[3, 4] { { s0, s1, s2, t0 }, { s1, s2, s3, t1 }, { s2, s3, s4, t2 } };
                for (int i = 0; i < 3; i++)
                {
                    int piv = i; for (int k = i + 1; k < 3; k++) if (Math.Abs(m[k, i]) > Math.Abs(m[piv, i])) piv = k;
                    for (int j = 0; j < 4; j++) { var tmp = m[i, j]; m[i, j] = m[piv, j]; m[piv, j] = tmp; }
                    if (Math.Abs(m[i, i]) < 1e-12) return null;
                    for (int k = 0; k < 3; k++)
                    {
                        if (k == i) continue;
                        double fct = m[k, i] / m[i, i];
                        for (int j = 0; j < 4; j++) m[k, j] -= fct * m[i, j];
                    }
                }
                return new[] { m[0, 3] / m[0, 0], m[1, 3] / m[1, 1], m[2, 3] / m[2, 2] };
            }
            double R(double[] f, Vector2 p) => p.y - (f[0] + f[1] * p.x + f[2] * p.x * p.x);
            var fit = Fit(pts);
            if (fit == null) return (float.NaN, float.NaN, pts.Count, "degenerate fit");
            var dev = pts.Select(p => Math.Abs(R(fit, p))).OrderBy(x => x).ToList();
            double cut = Math.Max(2.0, 3.0 * 1.4826 * dev[dev.Count / 2]);
            var kept = pts.Where(p => Math.Abs(R(fit, p)) <= cut).ToList();
            int dropped = pts.Count - kept.Count;
            if (kept.Count >= 20 && dropped > 0) { var f2 = Fit(kept); if (f2 != null) { fit = f2; pts = kept; } }
            double ss = 0, mx = 0;
            foreach (var p in pts) { double r = R(fit, p); ss += r * r; mx = Math.Max(mx, Math.Abs(r)); }
            return ((float)Math.Sqrt(ss / pts.Count), (float)mx, pts.Count, (level_ ? "a level edge, per column" : "an upright edge, per row") + $", {dropped} crossings off the edge left out");
        }
    }
}
