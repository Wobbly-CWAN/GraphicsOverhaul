// Graphics Overhaul self-test, part of wx-precip: the drops' streaks follow their motion relative to the camera (the owner:
// "streaks should curve based on path of the particle... A particle close to the camera will move much faster across the
// screen than one further back"). Each point of a streak is where the drop was then, seen by the camera as it was then
// (Precip.cs's pose history). Three cases, on a frozen frame (time stopped on the frame the camera's motion ends, so the
// history holds the motion):
// - a still camera in still air: the streaks are the fall's, f x v x T / z on the screen (as before the history);
// - the camera turning at 90 degrees/s with the drops hanging still: near and far streaks are the same angle, rate x shutter;
// - the camera moving sideways at 10 m/s with the drops hanging still: drops 2 m off streak at least 3x longer than 10 m off.
// The streaks are measured alone in a depth band, drawn as the shader's solid test capsules (magenta, thinned where dense):
// the pixels whose red-minus-green rose, grouped 8-connected, each group's length from its second moments (a capsule's long
// extent minus its short one).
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
        private void PSet(string field, object value) => _precip.GetType().GetField(field).SetValue(_precip, value);
        private object PGet(string field) => _precip.GetType().GetField(field).GetValue(_precip);
        private static Camera Player0() => ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;

        /// <summary>The drops' light on the (frozen) frame, through Precip's TestLight: the camera's drops and veil drawn white
        /// onto black before the post stack, so each pixel is their coverage (1 - the product of (1 - alpha)), linear and free
        /// of what's behind them. Rows from the bottom, as a screenshot's. A screenshot's change can't stand in for it: after
        /// the post stack a unit of alpha moved red-minus-green by 21 to 41 of 255 depending on the scene (wxprecip-f2), and
        /// a drop's change depends on what's behind it.</summary>
        private IEnumerator LightGrab(Camera cam, Action<float[], int, int> done, Action<float[]> depth = null)
        {
            if (!cam) { done(null, 0, 0); yield break; }
            int w = cam.pixelWidth, h = cam.pixelHeight;
            var rt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
            rt.Create();
            RenderTexture dt = null;
            if (depth != null)
            {
                dt = new RenderTexture(w, h, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear);
                dt.Create();
            }
            Action undo = () => { PSet("TestLight", null); PSet("TestLightCam", null); PSet("TestDepth", null); };
            _restore.Add(undo);
            PSet("TestLight", rt); PSet("TestLightCam", cam); PSet("TestDepth", dt);
            yield return null; yield return null;
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            var tex = new Texture2D(w, h, TextureFormat.RGBAHalf, false, true);
            tex.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
            float[] z = null;
            if (dt != null)
            {
                RenderTexture.active = dt;
                var dtex = new Texture2D(w, h, TextureFormat.RFloat, false, true);
                dtex.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                z = dtex.GetRawTextureData<float>().ToArray();
                UnityEngine.Object.Destroy(dtex);
            }
            RenderTexture.active = prev;
            undo();
            _restore.Remove(undo);
            var raw = tex.GetRawTextureData<ushort>();
            var v = new float[w * h];
            for (int i = 0; i < v.Length && 4 * i < raw.Length; i++) v[i] = Mathf.HalfToFloat(raw[4 * i]);
            UnityEngine.Object.Destroy(tex);
            rt.Release();
            UnityEngine.Object.Destroy(rt);
            if (dt != null) { dt.Release(); UnityEngine.Object.Destroy(dt); }
            if (depth != null) depth(z);
            done(v, w, h);
        }

        /// <summary>Moves the pinned camera along pose(seconds since the start) for at least `seconds`, then stops time on the
        /// frame the last pose is set, so the frozen frames keep the motion in the pose history.</summary>
        private IEnumerator MoveThenFreeze(Func<float, (Vector3 Pos, Quaternion Rot)> pose, float seconds)
        {
            if (_focusGo == null) yield break;
            float t0 = Time.time;
            while (true)
            {
                float e = Time.time - t0;
                var (p, r) = pose(e);   // the last frame too at its own time (a clamped pose would slow the last shutter down)
                _focusGo.transform.SetPositionAndRotation(p, r);
                if (e >= seconds) { Time.timeScale = 0f; yield break; }
                yield return null;
            }
        }

        /// <summary>A streak on the screen: its centre (pixels, y up), its direction and its length (pixels, the capsule's ends
        /// left out).</summary>
        private struct Streak { public Vector2 Mid, Dir; public float Length, Width, Peak; public int Pixels; }

        /// <summary>The streaks on the frozen frame, alone in a depth band (m), a share of the drops drawn (0 all). Solid: the
        /// capsules' cores, each pixel counting once (magenta on a screenshot); shape: their profiles (the blur's) through the
        /// light measure, each pixel weighted by its value and cut at ShapeCut, as DiscWidth models it. Width: the short
        /// extent of a uniform bar with the same second moment across.</summary>
        private IEnumerator StreaksIn(Vector2 band, float keep, Action<List<Streak>> done, bool shape = false)
        {
            PSet("TestBand", band); PSet("TestKeep", keep); PSet(shape ? "TestShape" : "TestSolid", true);
            PSet("HideSplashes", true); PSet("HideVeil", true);
            int w = 0, h = 0;
            bool[] mask;
            float[] rise;
            if (shape)
            {
                float[] lv = null;
                yield return LightGrab(Player0(), (x, ww, hh) => { lv = x; w = ww; h = hh; });
                mask = new bool[w * h];
                rise = new float[w * h];
                for (int i = 0; lv != null && i < mask.Length; i++) { mask[i] = lv[i] > ShapeCut; rise[i] = lv[i]; }
            }
            else
            {
                PSet("HideDrops", true);
                yield return null; yield return null;
                yield return G13Grab();
                var a = _g13Grab.GetPixels32();
                PSet("HideDrops", false);
                yield return null; yield return null;
                yield return G13Grab();
                var b = _g13Grab.GetPixels32();
                w = _g13Grab.width; h = _g13Grab.height;
                mask = new bool[w * h];
                rise = new float[w * h];
                for (int i = 0; i < mask.Length && i < a.Length && i < b.Length; i++)
                    mask[i] = (b[i].r - b[i].g) - (a[i].r - a[i].g) > 80;   // magenta over anything grey
                for (int i = 0; i < rise.Length; i++) rise[i] = 1f;
            }
            PSet("TestBand", Vector2.zero); PSet("TestKeep", 0f); PSet("TestSolid", false); PSet("TestShape", false);
            PSet("HideSplashes", false); PSet("HideVeil", false);

            var outv = new List<Streak>();
            var stack = new Stack<int>();
            for (int i0 = 0; i0 < mask.Length; i0++)
            {
                if (!mask[i0]) continue;
                mask[i0] = false;
                stack.Push(i0);
                double sw = 0, sx = 0, sy = 0, sxx = 0, syy = 0, sxy = 0, peak = 0; int n = 0; bool edge = false;
                while (stack.Count > 0)
                {
                    int i = stack.Pop();
                    int x = i % w, y = i / w;
                    if (x < 2 || y < 2 || x >= w - 2 || y >= h - 2) edge = true;
                    double q = rise[i];
                    if (q > peak) peak = q;
                    sw += q; sx += q * x; sy += q * y; sxx += q * x * x; syy += q * y * y; sxy += q * x * y; n++;
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int xx = x + dx, yy = y + dy;
                            if (xx < 0 || yy < 0 || xx >= w || yy >= h) continue;
                            int j = yy * w + xx;
                            if (mask[j]) { mask[j] = false; stack.Push(j); }
                        }
                }
                if (edge || n < 3 || sw <= 0) continue;
                double mx = sx / sw, my = sy / sw;
                double cxx = sxx / sw - mx * mx, cyy = syy / sw - my * my, cxy = sxy / sw - mx * my;
                double tr = cxx + cyy, det = cxx * cyy - cxy * cxy, disc = Math.Sqrt(Math.Max(0, tr * tr / 4 - det));
                double l1 = tr / 2 + disc, l2 = Math.Max(0, tr / 2 - disc);
                var dir = Math.Abs(cxy) > 1e-9 ? new Vector2((float)(l1 - cyy), (float)cxy).normalized : cxx >= cyy ? Vector2.right : Vector2.up;
                // A uniform bar's variance along it is its extent squared over 12: the long extent less the short one is the
                // streak without its round ends.
                float len = (float)(Math.Sqrt(12 * l1) - Math.Sqrt(12 * l2));
                outv.Add(new Streak { Mid = new Vector2((float)mx + 0.5f, (float)my + 0.5f), Dir = dir, Length = Mathf.Max(0f, len), Width = (float)Math.Sqrt(12 * l2), Peak = (float)peak, Pixels = n });
            }
            done(outv);
        }

        /// <summary>The least profile value a shape streak's pixel counts at (the light measure's, so the model's own cut).</summary>
        private const float ShapeCut = 6f / 255f;

        /// <summary>The width a still drop's disc shows (the short extent of a uniform bar with its second moment): the frag's
        /// profile, 1 out to r - s falling to 0 at r + s, round, what's under `cut` not seen.</summary>
        private static float DiscWidth(float r, float s, float cut)
        {
            double m0 = 0, m2 = 0, R = r + s, dr = R / 400.0;
            for (double rho = 0.5 * dr; rho < R; rho += dr)
            {
                double f = Math.Min(1, Math.Max(0, (r - rho) / (2 * s) + 0.5));
                if (f < cut) continue;
                m0 += f * rho; m2 += f * rho * rho * rho;
            }
            return m0 > 0 ? (float)Math.Sqrt(12 * 0.5 * m2 / m0) : 0f;
        }

        /// <summary>Depth of field on the drops: those 1.2 to 1.8 m off alone, hanging still (round discs), drawn as their
        /// profile, with the lens off and on. The core's radius comes from the sharp discs' width; the blurred ones should be as
        /// wide as the lens's circle of confusion at the band's median depth makes them (within 30%).</summary>
        private IEnumerator DofWidthCheck(Func<Camera> cam)
        {
            var c = cam();
            if (!c) { Skip("wx-precip: depth of field widens the near drops", "no camera"); yield break; }
            float apWas = (float)PGet("DofAperture"), focus = (float)PGet("DofFocus"), dmax = (float)PGet("DofMax");
            float tsWas = Time.timeScale;
            Action undo = () => { PSet("DofAperture", apWas); PSet("TestStill", false); Time.timeScale = tsWas > 0f ? tsWas : 1f; };
            _restore.Add(undo);
            PSet("TestStill", true);
            yield return Frames(3);
            Time.timeScale = 0f;
            yield return null;
            var band = new Vector2(1.2f, 1.8f);
            List<Streak> sharp = null, soft = null;
            PSet("DofAperture", 0f);
            yield return StreaksIn(band, 0f, x => sharp = x, shape: true);
            PSet("DofAperture", apWas);
            yield return StreaksIn(band, 0f, x => soft = x, shape: true);
            undo();
            _restore.Remove(undo);

            const float cut = ShapeCut, zMid = 1.56f;   // drops per metre of depth grow as z^2: the band's median depth
            float rows = c.pixelHeight / 1080f;
            float coc = Mathf.Min(dmax * rows, apWas * rows * Mathf.Abs(1f / zMid - 1f / focus));
            float w0 = Median(sharp.Select(k => k.Width).ToList()), w1 = Median(soft.Select(k => k.Width).ToList());
            // The core's radius whose sharp disc is w0 wide (the width grows with it).
            float lo = 0.1f, hi = 40f;
            for (int it = 0; it < 40; it++) { float mid = 0.5f * (lo + hi); if (DiscWidth(mid, 0.5f, cut) < w0) lo = mid; else hi = mid; }
            float r = 0.5f * (lo + hi);
            float want = DiscWidth(r, 0.5f + 0.5f * coc, cut);
            // A blurred disc's middle is 0.5 + r / 2s of the profile, its pixels about pi (r + s)^2: a half disc (wxprecip-w2c:
            // still drops' ribbons drew their two round ends on one side) has the same peak and half the pixels.
            float p1 = Median(soft.Select(k => k.Peak).ToList()), n1 = Median(soft.Select(k => (float)k.Pixels).ToList());
            float sB = 0.5f + 0.5f * coc;
            Info($"wx-precip depth of field: {sharp.Count} drops 1.2 to 1.8 m off sharp, median width {w0:0.0} px (core radius {r:0.0}); {soft.Count} blurred, {w1:0.0} px; the lens's blur {coc:0.0} px at {zMid} m (aperture {apWas}, focus {focus} m) makes them {want:0.0} px; " +
                 $"blurred discs' median peak {p1:0.00} (the profile's {Mathf.Min(1f, 0.5f + r / (2f * sB)):0.00}), median pixels {n1:0} (a disc's about {Mathf.PI * (r + sB) * (r + sB):0})");
            if (sharp.Count >= 5 && soft.Count >= 5)
                Check("wx-precip: depth of field widens the drops 1.2 to 1.8 m off as the lens does (width within 30%)",
                      w0 > 0f && Mathf.Abs(w1 / want - 1f) < 0.3f, $"{w0:0.0} px sharp, {w1:0.0} px blurred against {want:0.0}");
            else Skip("wx-precip: depth of field widens the drops 1.2 to 1.8 m off as the lens does", $"{sharp.Count} sharp, {soft.Count} blurred drops in the band");
        }

        private static float Median(List<float> v)
        {
            if (v.Count == 0) return -1f;
            v.Sort();
            return v.Count % 2 == 1 ? v[v.Count / 2] : 0.5f * (v[v.Count / 2 - 1] + v[v.Count / 2]);
        }

        /// <summary>The three streak cases at a spot (eye height, looking the most open way), in forced heavy rain.</summary>
        private IEnumerator StreakMotionChecks(Vector3 eye0, Func<Camera> cam)
        {
            var was = (A: PGet("ForceAmount"), K: PGet("ForceKind"), S: PGet("ForceStorm"), W: PGet("ForceWind"));
            float tsWas = Time.timeScale;
            Action undo = () =>
            {
                PSet("ForceAmount", was.A); PSet("ForceKind", was.K); PSet("ForceStorm", was.S); PSet("ForceWind", was.W);
                PSet("TestStill", false); PSet("TestSolid", false); PSet("TestKeep", 0f); PSet("TestBand", Vector2.zero);
                PSet("HideDrops", false); PSet("HideSplashes", false); PSet("HideVeil", false);
                Time.timeScale = tsWas > 0f ? tsWas : 1f;
            };
            _restore.Add(undo);
            PSet("ForceAmount", 1f); PSet("ForceKind", "rain"); PSet("ForceStorm", 0f); PSet("ForceWind", 0f);

            var (look, run) = OpenHeading(eye0, 0f, 150f);
            var flat = new Vector3(look.x, 0f, look.z).normalized;
            float yaw0 = Mathf.Atan2(flat.x, flat.z) * Mathf.Rad2Deg;
            var near = new Vector2(1.8f, 2.2f);
            var far = new Vector2(9f, 11f);
            Info($"wx-precip streaks: at {eye0}, looking {yaw0:0} degrees ({run:0} m open)");

            // (1) A still camera in still air: the fall's streaks.
            yield return Pin(eye0, eye0 + flat * 30f);
            yield return Wait(3f);   // the share eases in over 2 s
            Time.timeScale = 0f;
            yield return null;
            {
                var c = cam();
                var st = PrecipStats(c);
                float T = SF<float>(st, "RainShutter"), v = SF<float>(st, "RainFall");
                List<Streak> s = null;
                yield return StreaksIn(near, 0f, x => s = x);
                float f = _g13Grab.height * 0.5f / Mathf.Tan(0.5f * c.fieldOfView * Mathf.Deg2Rad);
                float want = f * v * T / 2f;
                float got = Median(s.Select(k => k.Length).ToList());
                float upright = s.Count > 0 ? s.Average(k => Mathf.Abs(k.Dir.y)) : 0f;
                Info($"wx-precip streaks, still: {s.Count} streaks at 2 m, median {got:0.0} px (f v T / z: {want:0.0} px, v {v:0.0} m/s, T 1/{1f / Mathf.Max(1e-4f, T):0} s), upright {upright:0.00}; the history: turned {SF<float>(st, "Turned"):0.00} deg, moved {SF<float>(st, "Moved"):0.000} m");
                if (s.Count >= 5)
                    Check("wx-precip: streaks: a still camera in still air keeps the fall's streaks (f x v x T / z at 2 m, within 25%, upright)",
                          Mathf.Abs(got / want - 1f) < 0.25f && upright > 0.9f, $"{got:0.0} px against {want:0.0} from {s.Count} streaks, upright {upright:0.00}");
                else Skip("wx-precip: streaks: a still camera in still air keeps the fall's streaks", $"{s.Count} streaks at 2 m");
                yield return Shot("wxp-streaks-still");
            }
            Time.timeScale = tsWas > 0f ? tsWas : 1f;

            // (2) Turning at 90 degrees/s, the drops hanging still: every streak is the turn over the shutter, near or far.
            PSet("TestStill", true);
            const float rate = 90f, turnFor = 0.5f;
            float yawStart = yaw0 - rate * turnFor;
            yield return Pin(eye0, eye0 + Quaternion.Euler(0f, -rate * turnFor, 0f) * flat * 30f);
            yield return Wait(0.5f);
            yield return MoveThenFreeze(e => (eye0, Quaternion.Euler(0f, yawStart + rate * e, 0f)), turnFor);
            yield return null;
            {
                var c = cam();
                var st = PrecipStats(c);
                float T = SF<float>(st, "RainShutter");
                float turned = SF<float>(st, "Turned");
                Check("wx-precip: streaks: the camera's history sees the turn (90 deg/s x the shutter, within 10%)", Mathf.Abs(turned / (rate * T) - 1f) < 0.1f,
                      $"turned {turned:0.00} deg against {rate * T:0.00} (jumps {SF<int>(st, "Jumps")})");
                foreach (var (band, keep, name) in new[] { (near, 0f, "2 m"), (far, 0.12f, "10 m") })
                {
                    List<Streak> s = null;
                    yield return StreaksIn(band, keep, x => s = x);
                    var ratios = new List<float>();
                    float sx = _g13Grab.width, sy = _g13Grab.height;
                    foreach (var k in s)
                    {
                        var a0 = k.Mid - k.Dir * (0.5f * k.Length);
                        var a1 = k.Mid + k.Dir * (0.5f * k.Length);
                        var r0 = c.ViewportPointToRay(new Vector3(a0.x / sx, a0.y / sy, 0f)).direction;
                        var r1 = c.ViewportPointToRay(new Vector3(a1.x / sx, a1.y / sy, 0f)).direction;
                        var rm = c.ViewportPointToRay(new Vector3(k.Mid.x / sx, k.Mid.y / sy, 0f)).direction;
                        float want = rate * T * Mathf.Sqrt(Mathf.Max(0f, 1f - rm.y * rm.y));   // a yaw sweeps rate x T x cos(elevation)
                        if (want > 1e-3f) ratios.Add(Vector3.Angle(r0, r1) / want);
                    }
                    float med = Median(ratios);
                    Info($"wx-precip streaks, turning: {s.Count} streaks at {name}, median angle {med:0.00} x rate x shutter ({rate * T:0.00} deg), median length {Median(s.Select(k => k.Length).ToList()):0.0} px");
                    if (s.Count >= 5)
                        Check($"wx-precip: streaks: turning at 90 deg/s, drops {name} off streak by the turn over the shutter (in angle, within 25%)",
                              Mathf.Abs(med - 1f) < 0.25f, $"{med:0.00}x of {rate * T:0.00} deg from {s.Count} streaks");
                    else Skip($"wx-precip: streaks: turning at 90 deg/s, drops {name} off streak by the turn over the shutter", $"{s.Count} streaks");
                }
                yield return Shot("wxp-streaks-turning");
            }
            Time.timeScale = tsWas > 0f ? tsWas : 1f;

            // (3) Moving sideways at 10 m/s, the drops hanging still: the near ones sweep across the screen faster (1/z).
            {
                var right = Vector3.Cross(Vector3.up, flat).normalized;
                const float speed = 10f, moveFor = 0.4f;
                // Away from what's nearer at the side.
                bool hitR = Physics.Raycast(eye0, right, speed * moveFor + 1f, ~0, QueryTriggerInteraction.Ignore);
                bool hitL = Physics.Raycast(eye0, -right, speed * moveFor + 1f, ~0, QueryTriggerInteraction.Ignore);
                if (hitR && !hitL) right = -right;
                var start = eye0 - right * (speed * moveFor);
                yield return Pin(start, start + flat * 30f);
                yield return Wait(0.5f);
                var rot = Quaternion.LookRotation(flat, Vector3.up);
                yield return MoveThenFreeze(e => (start + right * (speed * e), rot), moveFor);
                yield return null;
                var c = cam();
                var st = PrecipStats(c);
                float T = SF<float>(st, "RainShutter");
                float moved = SF<float>(st, "Moved");
                Check("wx-precip: streaks: the camera's history sees the move (10 m/s x the shutter, within 10%)", Mathf.Abs(moved / (speed * T) - 1f) < 0.1f,
                      $"moved {moved:0.000} m against {speed * T:0.000} (jumps {SF<int>(st, "Jumps")})");
                List<Streak> sn = null, sf = null;
                yield return StreaksIn(near, 0f, x => sn = x);
                yield return StreaksIn(far, 0.12f, x => sf = x);
                float f = _g13Grab.height * 0.5f / Mathf.Tan(0.5f * c.fieldOfView * Mathf.Deg2Rad);
                float ln = Median(sn.Select(k => k.Length).ToList()), lf = Median(sf.Select(k => k.Length).ToList());
                Info($"wx-precip streaks, moving: at 2 m {sn.Count} streaks, median {ln:0.0} px (f v T / z: {f * speed * T / 2f:0.0}); at 10 m {sf.Count}, median {lf:0.0} px ({f * speed * T / 10f:0.0})");
                if (sn.Count >= 5 && sf.Count >= 5)
                    Check("wx-precip: streaks: moving sideways at 10 m/s, drops 2 m off streak at least 3x longer on the screen than 10 m off",
                          lf > 0f && ln >= 3f * lf, $"{ln:0.0} px against {lf:0.0} px ({(lf > 0f ? ln / lf : 0f):0.0}x; the geometry says 5x)");
                else Skip("wx-precip: streaks: moving sideways at 10 m/s, near drops streak longer", $"{sn.Count} streaks at 2 m, {sf.Count} at 10 m");
                yield return Shot("wxp-streaks-moving");
            }

            undo();
            _restore.Remove(undo);
        }

        /// <summary>The veil's high frequencies over the sky, at most (mean |Laplacian| over the mean coverage; provisional).</summary>
        private const float VeilHfMax = 0.25f;
        /// <summary>The veil's streaks past VeilFarFrom m, at most (each row's coverage less its 17-pixel running mean, rms over
        /// the mean).</summary>
        private const float VeilFarMax = 0.05f, VeilFarFrom = 15f;
        /// <summary>The windy storm's wind for the veil's look (m/s): the streaks slant and the columns crowd.</summary>
        private const float VeilWind = 12f;

        /// <summary>The veil's look in a windy rain storm at eye height, looking a little up the most open way (the owner, of a
        /// storm sky covered in crisp streaks: "what are these streaks?", then of the same sky in dotted lines and moire: "very
        /// ugly"). On the light measure with the boxes hidden (the veil alone): over the sky its high frequencies (mean
        /// |Laplacian| over the mean coverage, on pixels whose 3x3 lies past 400 m: the sky) under VeilHfMax, logged with the drops too; past
        /// VeilFarFrom (the depth band) its streaks along each row (the coverage less its 17-pixel running mean, rms over the
        /// mean, on runs open past the band) under VeilFarMax: far rain is a haze. On the frame (screenshots with the boxes and
        /// without): the near drops' contrast over the sky and over the ground, logged. Shots with all and with the veil alone,
        /// for the sky's crops.</summary>
        private IEnumerator VeilLookChecks(Vector3 eye0, Func<Camera> cam)
        {
            var was = (A: PGet("ForceAmount"), K: PGet("ForceKind"), S: PGet("ForceStorm"), W: PGet("ForceWind"));
            float tsWas = Time.timeScale;
            Action undo = () =>
            {
                PSet("ForceAmount", was.A); PSet("ForceKind", was.K); PSet("ForceStorm", was.S); PSet("ForceWind", was.W);
                PSet("HideBoxes", false); PSet("HideSplashes", false); PSet("TestBand", Vector2.zero);
                Time.timeScale = tsWas > 0f ? tsWas : 1f;
            };
            _restore.Add(undo);
            PSet("ForceAmount", 1f); PSet("ForceKind", "rain"); PSet("ForceStorm", 1f); PSet("ForceWind", VeilWind);
            var (look, run) = OpenHeading(eye0, -6f, 150f);
            yield return Pin(eye0, eye0 + look * 30f);
            yield return Wait(3f);   // the share eases in over 2 s
            Time.timeScale = 0f;
            yield return null;
            var c = cam();
            int w = 0, h = 0;
            float[] veil = null, all = null, far = null, z = null;
            if (c)
            {
                PSet("HideSplashes", true);
                PSet("HideBoxes", true);
                yield return LightGrab(c, (x, ww, hh) => { veil = x; w = ww; h = hh; }, d => z = d);
                PSet("HideBoxes", false);
                yield return LightGrab(c, (x, ww, hh) => all = x);
                PSet("HideBoxes", true);
                PSet("TestBand", new Vector2(VeilFarFrom, 1e4f));
                yield return LightGrab(c, (x, ww, hh) => far = x);
                PSet("TestBand", Vector2.zero);
                PSet("HideBoxes", false);
                PSet("HideSplashes", false);
            }
            if (veil == null || all == null || far == null || z == null || z.Length != w * h)
            {
                Skip("wx-precip: veil: over the sky no aliased streaks or dots", "no light measure");
                undo();
                _restore.Remove(undo);
                yield break;
            }
            // All of it the rays' way up (bottom-up, as a screenshot).
            if (DepthFlipped(z, w, h, c)) { FlipRows(z, w, h); FlipRows(veil, w, h); FlipRows(all, w, h); FlipRows(far, w, h); }
            // "Sky": past the veil's last shell (384 m), so the veil's whole depth is in front (whether the sky writes depth or not).
            const float skyFrom = 400f;
            var sky = new bool[w * h];
            for (int i = 0; i < sky.Length; i++) sky[i] = z[i] > skyFrom;
            float hfVeil = Hf(veil, sky, w, h, out int nHf, out float meanVeil), hfAll = Hf(all, sky, w, h, out _, out float meanAll);
            float ripple = RowRipple(far, z, VeilFarFrom + 0.5f, w, h, out int nFar, out float meanFar);
            Info($"wx-precip veil: in a rain storm, wind {VeilWind} m/s, at eye height looking {run:0} m open; {StatsText(c)}");
            Info($"wx-precip veil: over the sky ({nHf} pixels) the veil's coverage {meanVeil:0.000}, its high frequencies {hfVeil:0.000} of it; with the drops {meanAll:0.000} and {hfAll:0.000}; " +
                 $"past {VeilFarFrom} m ({nFar} pixels) {meanFar:0.000}, its ripple along the rows {ripple:0.000} of it");
            if (nHf > 5000) Check($"wx-precip: veil: over the sky no aliased streaks or dots (the veil's mean |Laplacian| under {VeilHfMax} of its mean, the boxes hidden)", hfVeil >= 0f && hfVeil < VeilHfMax, $"{hfVeil:0.000} (with the drops {hfAll:0.000})");
            else Skip("wx-precip: veil: over the sky no aliased streaks or dots", $"{nHf} sky pixels");
            if (nFar > 5000) Check($"wx-precip: veil: past {VeilFarFrom} m a haze, not streaks (each row's ripple under {VeilFarMax:P0} of its mean, the boxes hidden)", ripple >= 0f && ripple < VeilFarMax, $"{ripple:0.000}");
            else Skip($"wx-precip: veil: past {VeilFarFrom} m a haze, not streaks", $"{nFar} pixels open past it");

            // On the frame: the near drops (the boxes) against the sky and against the ground, as change over what's behind.
            PSet("HideBoxes", true);
            yield return null; yield return null;
            yield return G13Grab();
            var bg = G13Lum(_g13Grab);
            int sw = _g13Grab ? _g13Grab.width : 0, shh = _g13Grab ? _g13Grab.height : 0;
            PSet("HideBoxes", false);
            yield return null; yield return null;
            yield return G13Grab();
            var fg = G13Lum(_g13Grab);
            if (bg != null && fg != null && sw == w && shh == h && fg.Length == bg.Length)
            {
                double dS = 0, aS = 0, bS = 0, dG = 0, aG = 0, bG = 0; int nS = 0, nG = 0;
                for (int i = 0; i < bg.Length; i++)
                {
                    float d = fg[i] - bg[i];
                    if (sky[i]) { dS += d; aS += Math.Abs(d); bS += bg[i]; nS++; }
                    else if (z[i] > 3f) { dG += d; aG += Math.Abs(d); bG += bg[i]; nG++; }
                }
                string Part(double dd, double aa, double bb, int nn) => nn > 0 && bb > 0 ? $"{aa / bb:0.000} (signed {dd / bb:+0.000;-0.000}; behind {bb / nn:0.000}, {nn} pixels)" : "-";
                Info($"wx-precip veil: the near drops' contrast on the frame (mean |change| over the mean behind them): over the sky {Part(dS, aS, bS, nS)}, over the ground {Part(dG, aG, bG, nG)}");
            }
            else Info($"wx-precip veil: the near drops' contrast not measured (screenshot {sw}x{shh}, camera {w}x{h})");
            yield return Shot("wxp-veil-sky");
            PSet("HideBoxes", true);
            yield return null; yield return null;
            yield return Shot("wxp-veil-alone");
            PSet("HideBoxes", false);
            undo();
            _restore.Remove(undo);
        }

        /// <summary>An image's high frequencies where a mask holds: the mean |Laplacian| (4 neighbours) over the mean, on pixels
        /// whose 3x3 is all in the mask.</summary>
        private static float Hf(float[] c, bool[] m, int w, int h, out int n, out float mean)
        {
            double lap = 0, sum = 0;
            n = 0;
            for (int y = 1; y < h - 1; y++)
                for (int x = 1; x < w - 1; x++)
                {
                    int i = y * w + x;
                    if (!m[i] || !m[i - 1] || !m[i + 1] || !m[i - w] || !m[i + w] || !m[i - w - 1] || !m[i - w + 1] || !m[i + w - 1] || !m[i + w + 1]) continue;
                    lap += Math.Abs(4 * c[i] - c[i - 1] - c[i + 1] - c[i - w] - c[i + w]);
                    sum += c[i];
                    n++;
                }
            mean = n > 0 ? (float)(sum / n) : 0f;
            return n > 0 && sum > 0 ? (float)(lap / sum) : -1f;
        }

        /// <summary>Streaks along the rows: on runs of pixels whose scene lies past `open` (m), each pixel at least 8 from a
        /// run's ends less the mean of the 17 round it; their rms over the mean.</summary>
        private static float RowRipple(float[] c, float[] z, float open, int w, int h, out int n, out float mean)
        {
            double r2 = 0, sum = 0;
            n = 0;
            for (int y = 0; y < h; y++)
            {
                int row = y * w, x = 0;
                while (x < w)
                {
                    if (z[row + x] < open) { x++; continue; }
                    int x0 = x;
                    while (x < w && z[row + x] >= open) x++;
                    if (x - x0 < 17) continue;
                    double win = 0;
                    for (int k = x0; k < x0 + 17; k++) win += c[row + k];
                    for (int k = x0 + 8; k < x - 8; k++)
                    {
                        double d = c[row + k] - win / 17;
                        r2 += d * d;
                        sum += c[row + k];
                        n++;
                        if (k + 9 < x) win += c[row + k + 9] - c[row + k - 8];
                    }
                }
            }
            mean = n > 0 ? (float)(sum / n) : 0f;
            return n > 0 && sum > 0 ? (float)(Math.Sqrt(r2 / n) / (sum / n)) : -1f;
        }
    }
}
