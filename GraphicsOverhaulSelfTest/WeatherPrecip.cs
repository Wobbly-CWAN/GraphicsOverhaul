// Graphics Overhaul self-test, mode wx-precip: the mod's rain and snow (Precip.cs; lighting 1f piece 3, widened by the
// owner: wind, wider, better particles). At the village: clear (nothing drawn), light rain or snow (drawn, the game's
// particles at rate 0, a light wind), the storm (the full amount, a storm's wind; in snow a blizzard: the fog closes in on
// the camera), indoors (nothing), the setting at Game (nothing drawn, the game's particles back). Frame time per level in
// the storm, starting at Low (a new shader: small first). Sheets: each weather at noon, the storm at night, three frames of
// the storm a tenth of a second apart; on 1.1 also the snow mountain in a storm (a blizzard in summer's snow area).
// The owner's "make sure particles don't appear indoors, and they still have the ground hit effect": the height map round
// the camera matches the scene's colliders, rain splashes on it, and indoors the frame is the same with the drops hidden
// (checked against the storm outside, where hiding them changes it).
// W2b (weather-design.md 3.2, what follows from R): the counts and impacts follow the rate by the formulas (Marshall-Palmer,
// Gunn-Marshall, Atlas), the veil shows past the boxes, no step by distance where the boxes meet (F2, at eye height and from
// 10 m up: the drops and veil of each depth band, alone, change the frame per metre on a smooth curve through the bands
// round it), depth of field widens the near drops as the lens does, streaks stay visible from a
// camera moving at 25 m/s (F1), the whiteout's fog is the light at the flakes x the snow's albedo (F12), and across the
// jungle's edge on 1.2 both kinds are drawn. The streaks follow each drop's motion relative to the camera, turning and
// moving (PrecipStreaks.cs).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Linq;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private object _precip;

        private (string Kind, float Amount, float Storm, float Wind, int Drops, float FogEnd) PrecipState(Camera cam)
        {
            var t = _precip.GetType().GetMethod("StateOf").Invoke(_precip, new object[] { cam });
            var tt = t.GetType();
            return ((string)tt.GetField("Item1").GetValue(t), (float)tt.GetField("Item2").GetValue(t), (float)tt.GetField("Item3").GetValue(t),
                    (float)tt.GetField("Item4").GetValue(t), (int)tt.GetField("Item5").GetValue(t), (float)tt.GetField("Item6").GetValue(t));
        }

        private object PrecipStats(Camera cam) => _precip.GetType().GetMethod("StatsOf").Invoke(_precip, new object[] { cam });
        private static T SF<T>(object st, string f) => st == null ? default : (T)st.GetType().GetField(f).GetValue(st);
        private string StatsText(Camera cam)
        {
            var st = PrecipStats(cam);
            if (st == null) return "no stats";
            return $"R {SF<float>(st, "Rate"):0.0} mm/h, share {SF<float>(st, "Share"):0.00}, rain {SF<bool>(st, "RainOn")} ({SF<int>(st, "RainDrops")} drops, k {SF<float>(st, "RainK0"):0.0}/{SF<float>(st, "RainK1"):0.0}, " +
                   $"left over {SF<float>(st, "RainLeft0"):0.00}/{SF<float>(st, "RainLeft1"):0.00}, shutter 1/{1f / Mathf.Max(1e-4f, SF<float>(st, "RainShutter")):0} s, fall {SF<float>(st, "RainFall"):0.0} m/s), " +
                   $"snow {SF<bool>(st, "SnowOn")} ({SF<int>(st, "SnowDrops")} flakes, k {SF<float>(st, "SnowK0"):0}/{SF<float>(st, "SnowK1"):0}{(st != null && st.GetType().GetField("SnowK2") != null && SF<float>(st, "SnowK2") > 0f ? $"/{SF<float>(st, "SnowK2"):0}" : "")}, shutter 1/{1f / Mathf.Max(1e-4f, SF<float>(st, "SnowShutter")):0} s), " +
                   $"veil {SF<int>(st, "Sheets")} sheets at {SF<float>(st, "VeilSigma") * 1000f:0.00}/km, impacts {SF<int>(st, "Splashes")} ({SF<float>(st, "SplashRate"):0.0}/m2/s of a true {SF<float>(st, "Flux"):0}), " +
                   $"air {SF<float>(st, "AirSigma") * 1000f:0.0}/km, snow {SF<float>(st, "SnowSigma") * 1000f:0.0}/km, camera {SF<Vector3>(st, "CamVel").magnitude:0.0} m/s";
        }

        // The design's sources, written out again here so the check doesn't read the mod's own: Marshall-Palmer drops of 1 mm
        // and up per m^3, and their impacts per m^2 per s (Atlas's speeds over the four quartile sizes).
        private static float MpCount(float r) { float l = 4.1f * Mathf.Pow(r, -0.21f); return 8000f / l * Mathf.Exp(-l); }
        private static float MpFlux(float r)
        {
            float l = 4.1f * Mathf.Pow(r, -0.21f), f = 0f;
            for (int g = 0; g < 4; g++) { float d = 1f - Mathf.Log(1f - (g + 0.5f) / 4f) / l; f += 9.65f - 10.3f * Mathf.Exp(-0.6f * Mathf.Max(d, 0.6f)); }
            return MpCount(r) * f / 4f;
        }

        /// <summary>Each depth band's drops' light per metre: the light measure's coverage (PrecipStreaks.cs LightGrab: linear,
        /// free of what's behind the drops and of the post stack), its mean over a set of pixels, over the band's depth. Set t
        /// holds the pixels whose scene lies past band t (half a metre: by the frame's own depth, per pixel, which the measure
        /// takes too) and, with snowCore, in the middle box's unfaded core at both ends of every band to t; done gets
        /// [t][i], band i's light over set t for i up to t (-1 past it, and for a set under 2 % of the view). Bands compared
        /// on one set see one mix of ray directions: where the cap holds light back (snow has no veil for it) a band's light
        /// depends on its rays too, a streak's path being its velocity across the ray, and bands each taking the rays open
        /// past them drew a step that was the rays' (wxprecip-w2d3-1.2: the far bands at 0.82 of the near at eye height). A
        /// near band's check uses the larger set past its neighbours rather than past every band (wxprecip-w2d4-1.2: on
        /// 10 % of the view light snow's 2-5 m read 1.75 and 3.17 in two moments' sets with nothing over it). A screenshot's
        /// change measured the background instead (wxprecip-f2-1.2), and colliders hit along 16-pixel cells' rays hid a
        /// band's drops in pixels still counted. Snow has no veil past the middle box (the whiteout carries it), so its core:
        /// the near box and its handover lie inside it, the middle box's own fade into the whiteout doesn't. Steps: moments
        /// averaged, time running stepSeconds between them so the drops move on. Cover: 0 as drawn, 1 drops and veil drawn
        /// under cover too (the height map not read: the layers alone), 2 under the static top only (no bodies' roofs). The
        /// weather state's clock is the caller's to stop (FreezeWeather): its gusts on the shared clock change a blizzard's
        /// paths, so its near flakes' capped light, while time stands still for the drops (wxprecip-w2d-1.2: the same
        /// frame's 2-5 m band 2.2 times as bright a second later).</summary>
        private IEnumerator BandShares((float A, float B)[] bands, Action<float[][]> done, bool snowCore = false, int steps = 1, float stepSeconds = 2f, int cover = 0)
        {
            var cam = Player0();
            int nb = bands.Length;
            var outv = new float[nb][];
            for (int t = 0; t < nb; t++) { outv[t] = new float[nb]; for (int i = 0; i < nb; i++) outv[t][i] = -1f; }
            if (!cam) { done(outv); yield break; }
            float ts = Time.timeScale;
            Time.timeScale = 0f;
            PSet("HideSplashes", true);
            PSet("TestNoCover", cover == 1);
            PSet("TestNoBodies", cover == 2);
            yield return null; yield return null;
            int w = cam.pixelWidth, h = cam.pixelHeight, cw = (w + 15) / 16, ch = (h + 15) / 16;
            var dirs = new Vector3[cw * ch];
            for (int cy = 0; cy < ch; cy++)
                for (int cx = 0; cx < cw; cx++)
                    dirs[cy * cw + cx] = cam.ScreenPointToRay(new Vector3(cx * 16 + 8f, cy * 16 + 8f, 0f)).direction;
            // The middle box as Precip places it (BoxAt), for snow's core.
            var pos = cam.transform.position;
            var fwd = cam.transform.forward;
            var ahead = new Vector3(fwd.x, 0f, fwd.z);
            ahead = ahead.magnitude > 0.2f ? ahead.normalized : Vector3.zero;
            float S = ((float[])PGet("LayerBox"))[1];
            var mid = pos + ahead * (S * (float)PGet("BoxAhead"));
            var box = new Vector4(mid.x - S / 2f, pos.y - S * (float)PGet("BoxBelow"), mid.z - S / 2f, S);
            var boxes = _precip.GetType().GetMethod("BoxesOf")?.Invoke(_precip, new object[] { cam });
            if (boxes != null)
            {
                var b4 = (Vector4)boxes.GetType().GetField("Item2").GetValue(boxes);   // as Precip placed it (from high up it reaches the ground)
                if (b4.w > 0f) box = new Vector4(b4.x, b4.y, b4.z, b4.w);
            }
            var edge = new Vector3((float)PGet("EdgeSoft"), (float)PGet("TopSoft"), (float)PGet("BottomSoft"));
            // By the furthest set a pixel is in (its scene's band and the core): sums and counts of each band's light.
            var open = new double[nb, nb];
            var n = new long[nb, nb];
            // Each band's rays in the middle box's unfaded core at both its ends (snow), per 16-pixel cell.
            var core = new bool[bands.Length][];
            for (int i = 0; i < bands.Length; i++)
            {
                core[i] = new bool[cw * ch];
                for (int c = 0; c < cw * ch; c++)
                {
                    float per = 1f / Mathf.Max(0.05f, Vector3.Dot(dirs[c], fwd));   // ray length per metre of view depth
                    core[i][c] = !snowCore || BoxWeight(pos + dirs[c] * (bands[i].A * per), box, edge) > 0.95f && BoxWeight(pos + dirs[c] * (bands[i].B * per), box, edge) > 0.95f;
                }
            }
            int flip = -1, last = -1;
            float[] z = null;
            sbyte[] set = null;
            for (int step = 0; step < steps; step++)
            for (int i = 0; i < nb; i++)
            {
                if (step > 0 && i == 0)
                {
                    PSet("TestBand", Vector2.zero);
                    Time.timeScale = ts > 0f ? ts : 1f;
                    yield return new WaitForSecondsRealtime(stepSeconds);
                    Time.timeScale = 0f;
                    yield return null; yield return null;
                }
                PSet("TestBand", new Vector2(bands[i].A, bands[i].B));
                float[] v = null;
                if (z == null) yield return LightGrab(cam, (x, ww, hh) => v = x, d => z = d);   // the scene's depth once: it holds still
                else yield return LightGrab(cam, (x, ww, hh) => v = x);
                if (v == null || z == null || v.Length != w * h || z.Length != w * h) continue;
                if (set == null)
                {
                    flip = DepthFlipped(z, w, h, cam) ? 1 : 0;
                    if (flip == 1) Info("wx-precip F2: the light measure reads top-down (its depth against the colliders): flipped");
                    set = new sbyte[w * h];
                    var cnt = new int[nb];
                    for (int y = 0; y < h; y++)
                    {
                        int row = (flip == 1 ? h - 1 - y : y) * w, crow = (y / 16) * cw;
                        for (int x = 0; x < w; x++)
                        {
                            int t = -1;
                            while (t + 1 < nb && z[row + x] >= bands[t + 1].B + 0.5f && core[t + 1][crow + x / 16]) t++;
                            set[row + x] = (sbyte)t;
                            for (int k = 0; k <= t; k++) cnt[k]++;
                        }
                    }
                    for (int t = 0; t < nb && cnt[t] >= Mathf.Max(1000, w * h / 50); t++) last = t;
                    if (cover == 1)
                        Info($"wx-precip F2: the rays past each band{(snowCore ? " and in the middle box's core" : "")}, of the view: " +
                             string.Join(", ", bands.Select((bd, t) => $"{bd.B + 0.5f:0.#} m {cnt[t] * 100f / (w * h):0.0} %")) +
                             $" (sets under {Mathf.Max(1000, w * h / 50) * 100f / (w * h):0.#} % not used)");
                }
                if (i > last) continue;
                for (int q = 0; q < v.Length; q++)
                {
                    int t = set[q];
                    if (t < i) continue;
                    if (t > last) t = last;
                    open[t, i] += v[q];
                    n[t, i]++;
                }
            }
            PSet("TestBand", Vector2.zero);
            PSet("HideSplashes", false);
            PSet("TestNoCover", false);
            PSet("TestNoBodies", false);
            Time.timeScale = ts;
            for (int t = 0; t <= last; t++)
                for (int i = 0; i <= t; i++)
                {
                    double sum = 0; long cnt = 0;
                    for (int s2 = t; s2 <= last; s2++) { sum += open[s2, i]; cnt += n[s2, i]; }
                    outv[t][i] = cnt > 1000 ? (float)(sum / cnt) / (bands[i].B - bands[i].A) : -1f;
                }
            done(outv);
        }

        /// <summary>Whether the light measure's rows run top-down (against the rays' and a screenshot's, bottom-up): its depth
        /// held against the colliders' along rays on a 32-pixel grid, as read and flipped; the better agreement wins.</summary>
        private static bool DepthFlipped(float[] z, int w, int h, Camera cam)
        {
            int agree = 0, agreeF = 0;
            var fwd = cam.transform.forward;
            float far = 0.5f * cam.farClipPlane;
            for (int y = 8; y < h; y += 32)
                for (int x = 8; x < w; x += 32)
                {
                    var ray = cam.ScreenPointToRay(new Vector3(x + 0.5f, y + 0.5f, 0f));
                    float want = Physics.Raycast(ray, out var hit, far, ~0, QueryTriggerInteraction.Ignore) ? hit.distance * Vector3.Dot(ray.direction, fwd) : -1f;
                    float u = z[y * w + x], f = z[(h - 1 - y) * w + x];
                    if (want < 0f ? u > 300f : Mathf.Abs(u - want) < 0.1f * want + 0.3f) agree++;   // a miss: the sky (or a dome)
                    if (want < 0f ? f > 300f : Mathf.Abs(f - want) < 0.1f * want + 0.3f) agreeF++;
                }
            return agreeF > agree;
        }

        /// <summary>An image's rows the other way up, in place.</summary>
        private static void FlipRows(float[] a, int w, int h)
        {
            var tmp = new float[w];
            for (int y = 0; y < h / 2; y++)
            {
                int r0 = y * w, r1 = (h - 1 - y) * w;
                Array.Copy(a, r0, tmp, 0, w);
                Array.Copy(a, r1, a, r0, w);
                Array.Copy(tmp, 0, a, r1, w);
            }
        }

        /// <summary>Precip.shader's BoxFade: a box's weight at p (1 inside, fading over its sides, top and bottom).</summary>
        private static float BoxWeight(Vector3 p, Vector4 box, Vector3 edge)
        {
            float half = 0.5f * box.w;
            float side = Mathf.Max(Mathf.Abs(p.x - (box.x + half)), Mathf.Abs(p.z - (box.z + half))) / half;
            float y01 = (p.y - box.y) / box.w;
            if (side >= 1f || y01 <= 0f || y01 >= 1f) return 0f;
            return (1f - Smooth(1f - edge.x, 1f, side)) * (1f - Smooth(1f - edge.y, 1f, y01)) * Smooth(0f, Mathf.Max(1e-3f, edge.z), y01);
        }

        private static float Smooth(float a, float b, float x)
        {
            float t = Mathf.Clamp01((x - a) / (b - a));
            return t * t * (3f - 2f * t);
        }

        /// <summary>F2's light snow: the forced amount (R about 3 mm/h, 0.6 mm/h of water: about a third of the snow layers'
        /// budget drawn).</summary>
        private const float GentleAmount = 0.35f;

        /// <summary>F1's wind (m/s), held for both frames: a blizzard's, its snow shutter about 1/56 s (a camera's 1/60).</summary>
        private const float F1Wind = 10f;
        /// <summary>F1's "seen" pixel: at least this coverage (a white flake over a mid grey moves it by a few percent).</summary>
        private const float F1Seen = 0.05f;

        /// <summary>The drops' light on the frozen frame (time stopped): the light measure summed (pixels of full coverage) and
        /// the share of pixels at F1Seen or more. Part: 0 all, 1 the boxes' drops alone, 2 the veil alone.</summary>
        private IEnumerator LightTotals(Action<(double Light, float Seen)> done, int part = 0)
        {
            float ts = Time.timeScale;
            Time.timeScale = 0f;
            PSet("HideSplashes", true);
            PSet("HideVeil", part == 1);
            PSet("HideBoxes", part == 2);
            float[] v = null;
            yield return LightGrab(Player0(), (x, w, h) => v = x);
            PSet("HideSplashes", false);
            PSet("HideVeil", false);
            PSet("HideBoxes", false);
            Time.timeScale = ts;
            double sum = 0; int seen = 0;
            if (v != null) foreach (var x in v) { sum += x; if (x >= F1Seen) seen++; }
            done((sum, v != null && v.Length > 0 ? (float)seen / v.Length : 0f));
        }

        /// <summary>F2's verdict: no step where the layers meet. Real rain's coverage per metre isn't flat (it falls with the fog
        /// and the cap), so each band is held against a smooth curve through its neighbours, all on one set of rays (s[t][i],
        /// BandShares: the rays past the furthest of them): the line in log(coverage) against distance fitted through up to
        /// two bands each side, within tol of it. An end band has neighbours on one side only, and a line extrapolated from a
        /// few carries their noise twice over: the near end fits through three (on the rays past the third, a larger set
        /// than every band's), the far end through up to five, as its rays are every band's anyway (wxprecip-w2d4-1.2: from
        /// 10 m up the 24-32 m band 1.31x of a line through three bands that alternated 10 %, on 5.5 % of the view). A curve
        /// falling 30 % a band, linear fog or an exponential fall pass; a 1.5x spike or a 0.6x step fail.</summary>
        private void BandCheck(string label, (float A, float B)[] bands, float[][] s, float tol)
        {
            int nb = bands.Length, last = -1;
            for (int t = 0; t < nb; t++) if (s[t][t] > 0f) last = t;
            var bad = new List<string>();
            var shown = new string[nb];
            for (int i = 0; i < nb; i++)
            {
                shown[i] = $"{bands[i].A:0}-{bands[i].B:0} m -";
                if (i > last || s[i][i] <= 0f) continue;
                int lo = i == last ? Math.Max(0, i - 5) : Math.Max(0, i - (i == 0 ? 0 : 2));
                int hi = i == 0 ? Math.Min(last, 3) : Math.Min(last, i + 2);
                if (i == last) hi = i;
                var row = s[hi];
                double n = 0, sx = 0, sy = 0, sxx = 0, sxy = 0;
                for (int j = lo; j <= hi; j++)
                {
                    if (j == i || row[j] <= 0f) continue;
                    double x = 0.5 * (bands[j].A + bands[j].B), y = Math.Log(row[j]);
                    n++; sx += x; sy += y; sxx += x * x; sxy += x * y;
                }
                if (n < 2 || row[i] <= 0f) continue;
                double den = n * sxx - sx * sx;
                double slope = Math.Abs(den) > 1e-9 ? (n * sxy - sx * sy) / den : 0, icpt = (sy - slope * sx) / n;
                float pred = (float)Math.Exp(icpt + slope * 0.5 * (bands[i].A + bands[i].B));
                float r = pred > 0f ? row[i] / pred : 1f;
                shown[i] = $"{bands[i].A:0}-{bands[i].B:0} m {row[i] * 1e4f:0.00} ({r:0.00}x, past {bands[hi].B + 0.5f:0.#} m)";
                if (Mathf.Abs(r - 1f) > tol) bad.Add($"{bands[i].A:0}-{bands[i].B:0} m {r:0.00}x");
            }
            string all = string.Join(", ", shown);
            string common = last >= 0 ? "; on the rays past every band: " + string.Join(", ", Enumerable.Range(0, last + 1).Select(i => $"{s[last][i] * 1e4f:0.00}")) : "";
            if (last < 3) { Skip($"wx-precip: F2 {label}: no step by distance", $"too few bands past the scene: {all}"); return; }
            Check($"wx-precip: F2 {label}: no step by distance in the drops' light (each depth band within {tol:P0} of a smooth fit through its neighbours on their rays, per metre)", bad.Count == 0,
                  (bad.Count > 0 ? "off: " + string.Join(", ", bad) + "; " : "") + "x1e-4 per m, against the fit: " + all + common);
        }

        /// <summary>Band i on the largest set it's in (the rays past it), for the cover's shares.</summary>
        private static float[] Own(float[][] s)
        {
            if (s == null) return null;
            var d = new float[s.Length];
            for (int i = 0; i < s.Length; i++) d[i] = s[i][i];
            return d;
        }

        /// <summary>F2's light as drawn and under the static top alone, each beside the layers' own (drawn under cover too):
        /// what the cover takes per band and how much of it the bodies' roofs take; with the share of each band's air the
        /// camera's static map and its dynamic layer (the bodies' boxes from above) put under cover (points along rays on a
        /// 32-pixel grid that reach past the band, by the colliders), and the bodies whose boxes hold most of those points.</summary>
        private void CoverInfo(string label, (float A, float B)[] bands, float[] layers, float[] drawn, float[] stat)
        {
            if (layers == null || drawn == null) return;
            var cam = Player0();
            if (!cam) return;
            var hm = PrecipHeight(cam);
            float[] map = hm.Map ? ReadMap(hm.Map) : null;
            var dyn = DynLayer(cam);
            float[] dmap = dyn.Map ? ReadRaw(dyn.Map) : null;
            var bodies = BodyBoxes();
            var held = new Dictionary<string, int>();
            var under = new string[bands.Length];
            var fwd = cam.transform.forward;
            for (int i = 0; i < bands.Length; i++)
            {
                under[i] = "-";
                int all = 0, coveredS = 0, coveredD = 0;
                for (int y = 16; y < cam.pixelHeight; y += 32)
                    for (int x = 16; x < cam.pixelWidth; x += 32)
                    {
                        var ray = cam.ScreenPointToRay(new Vector3(x, y, 0f));
                        float per = 1f / Mathf.Max(0.05f, Vector3.Dot(ray.direction, fwd));
                        float reach = Physics.Raycast(ray, out var hit, 500f, ~0, QueryTriggerInteraction.Ignore) ? hit.distance : 1e4f;
                        if (reach < bands[i].B * per + 0.5f) continue;
                        for (int k = 0; k < 6; k++)
                        {
                            var pt = ray.origin + ray.direction * (Mathf.Lerp(bands[i].A, bands[i].B, (k + 0.5f) / 6f) * per);
                            all++;
                            float m = map != null ? MapAt(map, hm.Map.width, hm.Box, pt.x, pt.z) : float.NaN;
                            if (!float.IsNaN(m) && pt.y < m) coveredS++;
                            float d = dmap != null ? MapAt(dmap, dyn.Map.width, dyn.Box, pt.x, pt.z) : float.NaN;
                            if (float.IsNaN(d) || pt.y >= d) continue;
                            coveredD++;
                            foreach (var b in bodies)
                                if (pt.x >= b.Lo.x && pt.x <= b.Hi.x && pt.z >= b.Lo.z && pt.z <= b.Hi.z && pt.y < b.Hi.y)
                                    held[b.Name] = held.TryGetValue(b.Name, out int n) ? n + 1 : 1;
                        }
                    }
                if (all > 0) under[i] = $"{(float)coveredS / all:P0}/{(float)coveredD / all:P0}";
            }
            string Ratio(float[] a, int i) => layers[i] > 0f && a != null && a[i] >= 0f ? (a[i] / layers[i]).ToString("0.00") : "-";
            Info($"wx-precip F2 {label}: as drawn, x1e-4 per m, then its share of the layers' own, under the static top alone, and the band's air under the static map / the bodies' boxes: " +
                 string.Join(", ", bands.Select((b, i) => $"{b.A:0}-{b.B:0} m " + (drawn[i] < 0f ? "-" : $"{drawn[i] * 1e4f:0.00} ({Ratio(drawn, i)}, {Ratio(stat, i)}, {under[i]})"))) +
                 $"; {bodies.Count} bodies near" + (held.Count > 0 ? ", holding most: " + string.Join(", ", held.OrderByDescending(kv => kv.Value).Take(4).Select(kv =>
                 {
                     var b = bodies.First(x => x.Name == kv.Key);
                     return $"{kv.Key} ({kv.Value} points; box {b.Hi.x - b.Lo.x:0.0} x {b.Hi.y - b.Lo.y:0.0} x {b.Hi.z - b.Lo.z:0.0} m, top {b.Hi.y:0.0}" +
                            (b.Big.Length > 0 ? $"; over 2 m: {b.Big}" : "") + ")";
                 })) : ""));
        }

        /// <summary>The camera's dynamic layer (the bodies' boxes from above: R their top, -1e4 none) and its box.</summary>
        private (Vector4 Box, RenderTexture Map) DynLayer(Camera cam)
        {
            var occ = _precip.GetType().GetField("_occ", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(_precip);
            var t = occ?.GetType().GetMethod("DynOf")?.Invoke(occ, new object[] { cam });
            if (t == null) return (Vector4.zero, null);
            var tt = t.GetType();
            return ((Vector4)tt.GetField("Item1").GetValue(t), (RenderTexture)tt.GetField("Item2").GetValue(t));
        }

        /// <summary>The bodies near the cameras' dynamic layers, each as its box's world bounds, its name and its renderers
        /// over 2 m across (what makes a box larger than the body).</summary>
        private List<(string Name, Vector3 Lo, Vector3 Hi, string Big)> BodyBoxes()
        {
            var list = new List<(string, Vector3, Vector3, string)>();
            var occ = _precip.GetType().GetField("_occ", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(_precip);
            if (!(occ?.GetType().GetField("_near", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(occ) is System.Collections.IList near)) return list;
            foreach (var b in near)
            {
                var bt = b.GetType();
                var rb = bt.GetField("Rb").GetValue(b) as Rigidbody;
                var tr = bt.GetField("Tr").GetValue(b) as Transform;
                if (!rb || !tr) continue;
                var m = tr.localToWorldMatrix * (Matrix4x4)bt.GetField("Box").GetValue(b);
                Vector3 lo = Vector3.positiveInfinity, hi = Vector3.negativeInfinity;
                for (int c = 0; c < 8; c++)
                {
                    var q = m.MultiplyPoint3x4(new Vector3((c & 1) == 0 ? -0.5f : 0.5f, (c & 2) == 0 ? -0.5f : 0.5f, (c & 4) == 0 ? -0.5f : 0.5f));
                    lo = Vector3.Min(lo, q); hi = Vector3.Max(hi, q);
                }
                var big = (bt.GetField("Renderers").GetValue(b) as Renderer[] ?? new Renderer[0])
                    .Where(r => r && r.bounds.size.magnitude > 2f)
                    .Select(r => $"{r.name} ({r.GetType().Name}, {r.bounds.size.x:0.0} x {r.bounds.size.y:0.0} x {r.bounds.size.z:0.0} m)");
                list.Add(($"{rb.name}#{list.Count}", lo, hi, string.Join(", ", big.Take(4))));
            }
            return list;
        }

        /// <summary>A float map's red channel as it is.</summary>
        private static float[] ReadRaw(RenderTexture rt)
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
            for (int i = 0; i < px.Length; i++) h[i] = px[i].r;
            return h;
        }

        /// <summary>The weather state's clock stopped (its test clock at 0) until the returned action runs: its gusts, bursts
        /// and veer hold, so frames taken seconds apart have one wind.</summary>
        private Action FreezeWeather()
        {
            var state = ModField("_state");
            var tc = state?.GetType().GetMethod("TestClock");
            if (tc == null) return () => { };
            tc.Invoke(state, new object[] { 0.0 });
            Action back = () => tc.Invoke(state, new object[] { null });
            _restore.Add(back);
            return () => { back(); _restore.Remove(back); };
        }

        /// <summary>The most open heading from an eye (of 16, tilted down by tilt degrees): its direction and how far it runs.</summary>
        private static (Vector3 Dir, float Run) OpenHeading(Vector3 eye, float tilt, float reach)
        {
            Vector3 best = Vector3.forward; float run = -1f;
            for (int k = 0; k < 16; k++)
            {
                float yaw = k * 22.5f * Mathf.Deg2Rad;
                var flat = new Vector3(Mathf.Sin(yaw), 0f, Mathf.Cos(yaw));
                var dir = Quaternion.AngleAxis(tilt, Vector3.Cross(Vector3.up, flat)) * flat;
                float r = Physics.Raycast(eye, dir, out var hh, reach, ~0, QueryTriggerInteraction.Ignore) ? hh.distance : reach;
                if (r > run) { run = r; best = dir; }
            }
            return (best, run);
        }

        private string PrecipText(Camera cam)
        {
            var s = PrecipState(cam);
            return $"kind {s.Kind}, amount {s.Amount:0.###}, storm {s.Storm:0.###}, wind {s.Wind:0.#} m/s, drops {s.Drops}, fog end {s.FogEnd:0}";
        }

        private (Vector4 Box, RenderTexture Map, int Splashes) PrecipHeight(Camera cam)
        {
            var t = _precip.GetType().GetMethod("HeightOf").Invoke(_precip, new object[] { cam });
            var tt = t.GetType();
            return ((Vector4)tt.GetField("Item1").GetValue(t), (RenderTexture)tt.GetField("Item2").GetValue(t), (int)tt.GetField("Item3").GetValue(t));
        }

        /// <summary>The height map's heights, read back (row-major, the map's resolution).</summary>
        private static float[] ReadMap(RenderTexture rt)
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
            for (int i = 0; i < px.Length; i++) h[i] = px[i].r - 20000f;
            return h;
        }

        private static float MapAt(float[] h, int res, Vector4 box, float x, float z)
        {
            int ix = Mathf.FloorToInt((x - box.x) / box.z * res), iz = Mathf.FloorToInt((z - box.y) / box.z * res);
            if (ix < 0 || iz < 0 || ix >= res || iz >= res) return float.NaN;
            return h[iz * res + ix];
        }

        /// <summary>The map against the colliders: on a grid round the camera, the highest collider straight down from high
        /// above and the map there. Returns (points compared, points within 0.75 m).</summary>
        private (int Count, int Close, string Worst) MapAgainstColliders(Camera cam)
        {
            var hm = PrecipHeight(cam);
            if (hm.Box.w < 0.5f || !hm.Map) return (0, 0, "no map");
            var h = ReadMap(hm.Map);
            int res = hm.Map.width, n = 0, close = 0;
            float worst = 0f; string worstAt = "";
            var c = cam.transform.position;
            for (int i = -3; i <= 3; i++)
                for (int j = -3; j <= 3; j++)
                {
                    float x = c.x + i * 3.1f, z = c.z + j * 3.1f;
                    if (!Physics.Raycast(new Vector3(x, c.y + 250f, z), Vector3.down, out var hit, 1000f, ~0, QueryTriggerInteraction.Ignore)) continue;
                    float m = MapAt(h, res, hm.Box, x, z);
                    if (float.IsNaN(m) || m < -1000f) continue;
                    n++;
                    float d = Mathf.Abs(m - hit.point.y);
                    if (d <= 0.75f) close++;
                    else if (d > worst) { worst = d; worstAt = $"({x:0},{z:0}) map {m:0.0} collider {hit.point.y:0.0} ({hit.collider.name})"; }
                }
            return (n, close, worstAt);
        }

        /// <summary>The share of pixels whose brightness changes by over 0.01 between the frame with the drops and without (time
        /// stopped, so nothing else moves: the museum's frames match to the pixel).</summary>
        /// <summary>The share of pixels that change with the drops hidden (time stopped). With maxDist, only pixels whose
        /// surface (a ray per 16-pixel cell) lies within maxDist m: what the camera's height map covers.</summary>
        private IEnumerator DropsShare(Action<float> done, float maxDist = 0f, string hideField = "HideDrops")
        {
            var hide = _precip.GetType().GetField(hideField);
            float ts = Time.timeScale;
            Time.timeScale = 0f;
            hide.SetValue(_precip, false);
            yield return null; yield return null;
            yield return G13Grab();
            var a = G13Lum(_g13Grab);
            hide.SetValue(_precip, true);
            yield return null; yield return null;
            yield return G13Grab();
            var b = G13Lum(_g13Grab);
            hide.SetValue(_precip, false);
            Time.timeScale = ts;
            int changed = 0, counted = 0;
            int w = _g13Grab ? _g13Grab.width : 0, h = _g13Grab ? _g13Grab.height : 0;
            bool[] near = null;
            int cw = 0;
            var cam = ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            if (maxDist > 0f && cam && w > 0)
            {
                cw = (w + 15) / 16;
                int ch = (h + 15) / 16;
                near = new bool[cw * ch];
                for (int cy = 0; cy < ch; cy++)
                    for (int cx = 0; cx < cw; cx++)
                    {
                        var ray = cam.ScreenPointToRay(new Vector3((cx * 16 + 8f) * cam.pixelWidth / w, (cy * 16 + 8f) * cam.pixelHeight / h, 0f));
                        near[cy * cw + cx] = Physics.Raycast(ray, out var hit, maxDist, ~0, QueryTriggerInteraction.Ignore);
                    }
            }
            for (int i = 0; i < a.Length && i < b.Length; i++)
            {
                if (near != null && !near[(i / w / 16) * cw + (i % w) / 16]) continue;
                counted++;
                if (Mathf.Abs(a[i] - b[i]) > 0.01f) changed++;
            }
            if (near != null) Info($"drops share: {counted} of {a.Length} pixels within {maxDist:0} m");
            done(counted > 0 ? (float)changed / counted : -1f);
        }

        /// <summary>The game's rain and snow systems under this camera's effect root, with their rates now.</summary>
        private static List<(string Name, float Rate)> GameParticleRates(Camera cam)
        {
            var list = new List<(string, float)>();
            if (!cam) return list;
            string fx = cam.gameObject.name + "_FX";
            foreach (var root in cam.gameObject.scene.GetRootGameObjects())
                if (root.name == fx)
                    foreach (var ps in root.GetComponentsInChildren<ParticleSystem>(true))
                        if (ps.name.Contains("Snow Particle") || ps.name.Contains("Light Particle") || ps.name.Contains("Heavy Rain"))
                            list.Add((ps.name, ps.emission.rateOverTimeMultiplier));
            return list;
        }

        /// <summary>The rain's splashes seen close: 2 m over the street, looking down at it. A frame with the splashes on and one
        /// with them off (time stopped) must differ; then the frame time per level with and without them.</summary>
        private IEnumerator SplashClose(string tag, Camera cam, Vector3 eyeWas, Vector3 lookWas, Func<string, Action<float>, IEnumerator> frame)
        {
            var c = cam.transform.position;
            var fwd = cam.transform.forward; fwd.y = 0f;
            fwd = fwd.sqrMagnitude > 0.01f ? fwd.normalized : Vector3.forward;
            float gy = Physics.Raycast(c + Vector3.up * 5f, Vector3.down, out var gh, 60f, ~0, QueryTriggerInteraction.Ignore) ? gh.point.y : c.y - 1.7f;
            var eye = new Vector3(c.x, gy + 2f, c.z);
            yield return Pin(eye, eye + fwd * 2.5f + Vector3.down * 2f);
            yield return Wait(1f);
            var hideF = _precip.GetType().GetField("HideSplashes");
            hideF.SetValue(_precip, false);
            yield return Shot($"wxp-splash-{tag}-on");
            hideF.SetValue(_precip, true);
            yield return Wait(0.3f);
            yield return Shot($"wxp-splash-{tag}-off");
            hideF.SetValue(_precip, false);
            float share = -1f;
            yield return DropsShare(f => share = f, 0f, "HideSplashes");
            Info($"wx-precip splashes {tag}: {share:P3} of the pixels change with the splashes hidden; {PrecipHeight(cam).Splashes} slots");
            Check($"wx-precip: splashes {tag}: they show in the close view over the street (over 0.01% of the pixels change with them hidden)", share > 0.0001f, $"{share:P4}");
            var q = ModConfig("Weather", "Precipitation");
            var vs = QualitySettings.vSyncCount; var fps = Application.targetFrameRate;
            var rows = new List<string>();
            foreach (var level in new[] { "Low", "Medium", "High", "Ultra" })
            {
                q.SetSerializedValue(level);
                yield return Wait(1f);
                float on = 0f, off = 0f;
                QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1;
                hideF.SetValue(_precip, false);
                yield return frame($"splash {tag} {level} on", ms => on = ms);
                hideF.SetValue(_precip, true);
                yield return frame($"splash {tag} {level} off", ms => off = ms);
                hideF.SetValue(_precip, false);
                QualitySettings.vSyncCount = vs; Application.targetFrameRate = fps;
                rows.Add($"{level} {on:0.00} ms with, {off:0.00} ms without ({on - off:+0.00;-0.00} ms), {PrecipHeight(cam).Splashes} slots");
            }
            Info($"wx-precip splash frame time {tag}: {string.Join("; ", rows)}");
            q.SetSerializedValue("Medium");
            yield return Pin(eyeWas, lookWas);
        }

        private IEnumerator WxPrecip()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var clouds = ModField("_clouds");
            _precip = ModField("_precip");
            var q = ModConfig("Weather", "Precipitation");
            bool loaded = clouds != null && _precip != null && q != null && UnitySingleton<WeatherSystem>.InstanceExists;
            Check("wx-precip: the mod is loaded with its precipitation, and a weather system", loaded);
            if (!loaded) yield break;
            var ws = UnitySingleton<WeatherSystem>.Instance;
            var all = ws.GetAllWeatherData() ?? new WeatherData[0];
            int was = Array.IndexOf(all, ws.GetCurrentWeatherData());
            string qWas = q.GetSerializedValue();
            int vs0 = QualitySettings.vSyncCount, fps0 = Application.targetFrameRate;
            _restore.Add(() =>
            {
                QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0;
                q.SetSerializedValue(qWas);
                Force(clouds, null);
                if (was >= 0 && UnitySingleton<WeatherSystem>.InstanceExists) UnitySingleton<WeatherSystem>.Instance.ServerSetWeatherByIndex(was, true);
            });
            int clear = Array.FindIndex(all, w => w?.data != null && w.data.fogEndDistance > 1000f && w.data.rainState == WeatherIntensity.None);
            int light = Array.FindIndex(all, w => w?.data != null && w.data.rainState == WeatherIntensity.Light && !w.data.bIsStorm);
            int storm = Array.FindIndex(all, w => w?.data != null && w.data.bIsStorm);
            Info($"wx-precip weathers: clear {clear}, light {light}, storm {storm}; default raining type {ws.GetDefaultRainingType()}");
            if (clear < 0 || light < 0 || storm < 0) { Check("wx-precip: clear, light rain and storm weathers exist", false); yield break; }
            bool winter = ws.GetDefaultRainingType() == WeatherRainingType.Snow;
            string kindHere = winter ? "Snow" : "Rain";
            Camera Cam() => ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            void Snap() => clouds.GetType().GetMethod("Snap")?.Invoke(clouds, null);

            var view = IslandSpots[0];
            yield return MoveTo(view.Stand);
            yield return Pin(view.Eye, view.Look);
            yield return SetTimeAndWait(90f);
            q.SetSerializedValue("Low");   // a new shader: small first

            // (1) Clear.
            ws.ServerSetWeatherByIndex(clear, true);
            Force(clouds, null); Snap();
            yield return Wait(4f);
            var s0 = PrecipState(Cam());
            Info($"wx-precip clear: {PrecipText(Cam())}");
            Check("wx-precip: clear: nothing drawn", s0.Drops == 0 && s0.Amount < 0.01f, PrecipText(Cam()));

            // (2) Light rain or snow.
            ws.ServerSetWeatherByIndex(light, true);
            Snap();
            yield return Until(() => PrecipState(Cam()).Amount > 0.3f, 60f);
            yield return Wait(3f);
            var s1 = PrecipState(Cam());
            float target1 = (float)_precip.GetType().GetMethod("TargetOf").Invoke(_precip, new object[] { Cam() });
            var rates = GameParticleRates(Cam());
            Info($"wx-precip light: {PrecipText(Cam())}; the game's systems: {string.Join(", ", rates.Select(r => $"{r.Name} {r.Rate:0.#}"))}");
            // The amount follows the weather state's target for light weather (W2a's table: 0.394 for light rain; the old
            // formula's 0.35 is gone), well under a storm's.
            Check($"wx-precip: light weather: {kindHere.ToLowerInvariant()} drawn, the amount following the weather state (its target under 0.6)", s1.Kind == kindHere && s1.Drops > 0 && target1 > 0f && target1 < 0.6f && Mathf.Abs(s1.Amount - target1) < 0.05f, $"{PrecipText(Cam())}, heading for {target1:0.###}");
            Check("wx-precip: light weather: the game's rain and snow at rate 0", rates.Count > 0 && rates.All(r => r.Rate < 1e-3f), string.Join(", ", rates.Select(r => $"{r.Name} {r.Rate:0.#}")));
            // The weather's own wind at the ground, before the gust layer: the drawn wind is that times the gusts (2 to 5 s), so
            // one frame's sample of it wandered over the line (4.66, 4.91, 5.19 m/s in three runs of the same weather).
            var stateL = ModField("_state");
            var precipKind = _precip.GetType().Assembly.GetType("GraphicsOverhaul.Precip");
            float calm1 = stateL != null && precipKind != null
                ? (float)stateL.GetType().GetMethod("SurfaceWind").Invoke(stateL, new object[] { Enum.Parse(precipKind, kindHere) }) : s1.Wind;
            float gust1 = stateL != null ? (float)stateL.GetType().GetProperty("Gust").GetValue(stateL) : 1f;
            Check("wx-precip: light weather: a light wind at the ground before the gusts (1.5 to 5 m/s)", calm1 > 1.5f && calm1 < 5f, $"{calm1:0.##} m/s, the gust factor now {gust1:0.##}, drawn {s1.Wind:0.##}");
            {
                var st1 = PrecipStats(Cam());
                float r1 = SF<float>(st1, "Rate"), n1 = SF<float>(st1, "RainCount");
                Info($"wx-precip light (R): {StatsText(Cam())}");
                Check("wx-precip: light weather: the drops per m^3 are Marshall-Palmer's at the state's rate", r1 > 0f && r1 < 16f && Mathf.Abs(n1 / MpCount(r1) - 1f) < 0.01f,
                      $"R {r1:0.00} mm/h: {n1:0.0} per m^3, the formula {(r1 > 0f ? MpCount(r1) : 0f):0.0}");
            }
            q.SetSerializedValue("Medium");
            yield return Wait(1f);
            yield return Shot($"wxp-light-noon");

            // (3) The storm: a rain storm, or a blizzard in snow.
            ws.ServerSetWeatherByIndex(storm, true);
            Snap();
            yield return Until(() => PrecipState(Cam()).Storm > 0.9f && PrecipState(Cam()).Amount > 0.9f, 90f);
            yield return Wait(3f);
            var s2 = PrecipState(Cam());
            Info($"wx-precip storm: {PrecipText(Cam())}; the game's fog end {RenderSettings.fogEndDistance:0}");
            // W2b: rain draws its whole budget at any rate (each drop stands for more real ones as R grows); snow fewer below
            // its full rate.
            Check($"wx-precip: storm: {kindHere.ToLowerInvariant()} at the full amount", s2.Kind == kindHere && s2.Amount > 0.9f && (winter ? s2.Drops > s1.Drops : s2.Drops >= s1.Drops), PrecipText(Cam()));
            Check($"wx-precip: storm: a storm's wind ({(winter ? "a blizzard: over 12" : "over 8")} m/s)", s2.Wind > (winter ? 12f : 8f), $"{s2.Wind:0.##}");
            if (winter) Check("wx-precip: blizzard: the fog closes in on the camera (end at most 110 m)", s2.FogEnd > 0f && s2.FogEnd <= 110f, $"{s2.FogEnd:0}");
            else
            {
                // W2a: the air's fog is the weather state's (WeatherAir), not the game's.
                var air = ModField("_air");
                float airFog = air != null ? (float)air.GetType().GetMethod("FogOf").Invoke(air, new object[] { Cam() }) : -1f;
                Check("wx-precip: rain storm: the fog is the air's (no whiteout in rain)", airFog > 0f && Mathf.Abs(s2.FogEnd - airFog) < 1f, $"{s2.FogEnd:0} against the air's {airFog:0} (the game's {RenderSettings.fogEndDistance:0})");
            }
            yield return Shot("wxp-storm-noon-medium");
            // Depth of field on the drops (the owner's blizzard shot: near flakes sharp as confetti): the drops 1.2 to 1.8 m off
            // alone, drawn as their profile (the blur's shape, without their opacity), with the blur off, then on. Each drop's
            // width across (second moments) grows to what the lens gives there (PrecipStreaks.cs's DofWidths).
            yield return DofWidthCheck(Cam);
            // The height map and the splashes; outside in the storm, hiding the drops changes the frame (the indoor check's control).
            var mc = MapAgainstColliders(Cam());
            Info($"wx-precip the height map against the colliders: {mc.Close} of {mc.Count} within 0.75 m; worst {mc.Worst}");
            Check("wx-precip: storm: the height map matches the scene's colliders (at least 70% of a grid round the camera within 0.75 m)", mc.Count >= 20 && mc.Close >= 0.7f * mc.Count, $"{mc.Close} of {mc.Count}; worst {mc.Worst}");
            int splashes = PrecipHeight(Cam()).Splashes;
            if (winter) Check("wx-precip: blizzard: no splashes (snow settles)", splashes == 0, $"{splashes}");
            else Check("wx-precip: rain storm: the drops splash on the ground", splashes > 500, $"{splashes}");
            float outside = -1f;
            yield return DropsShare(f => outside = f);
            Info($"wx-precip storm outside: {outside:P2} of the pixels change with the drops hidden");
            Check("wx-precip: storm outside: the drops show (over 1% of the pixels change with them hidden)", outside > 0.01f, $"{outside:P2}");
            for (int f = 0; f < 3; f++) { yield return Wait(0.1f); yield return Shot($"wxp-storm-noon-seq{f}"); }

            // W2b: what follows from R in the storm.
            {
                var st2 = PrecipStats(Cam());
                float r2 = SF<float>(st2, "Rate"), share2 = SF<float>(st2, "Share");
                Info($"wx-precip storm (R): {StatsText(Cam())}");
                if (!winter)
                {
                    int want = Mathf.RoundToInt(4000f * share2 * Mathf.Min(1f, MpFlux(r2) / MpFlux(30f)));
                    int got = SF<int>(st2, "Splashes");
                    Check("wx-precip: rain storm: the impacts are the true rate's share (Marshall-Palmer x Atlas, the whole budget at 30 mm/h)",
                          r2 > 10f && Mathf.Abs(got - want) <= 2 + 0.01f * want, $"R {r2:0.0}: {got} slots, the formula {want} ({MpFlux(r2):0} impacts per m2 per s)");
                    Check("wx-precip: rain storm: the veil is drawn past the boxes", SF<int>(st2, "Sheets") > 0 && SF<float>(st2, "VeilSigma") > 0f, StatsText(Cam()));
                    float veil = -1f;
                    yield return DropsShare(f => veil = f, 0f, "HideVeil");
                    Info($"wx-precip storm: {veil:P3} of the pixels change with the veil hidden");
                    Check("wx-precip: rain storm: the veil shows (over 0.05% of the pixels change with it hidden)", veil > 0.0005f, $"{veil:P3}");
                }
                else
                {
                    // F12: the whiteout. Its fog is the air's extinction plus the snow's (visibility 3/sigma), its colour the
                    // air's and the snow's light (the light at the flakes x the albedo) by their shares of it, and far ground,
                    // fully fogged, shows that colour on the screen.
                    // All from one frame: the snow's extinction follows the gusts (blowing snow), so a fog end read seconds
                    // earlier doesn't belong to these (run w2b: 78 m in a 25 m/s gust against 86 m from a later frame's sigma).
                    float air = SF<float>(st2, "AirSigma"), sn = SF<float>(st2, "SnowSigma"), end2 = SF<float>(st2, "FogEnd");
                    float endWant = 3f / Mathf.Max(1e-6f, air + sn);
                    Check("wx-precip: blizzard: the fog ends at 3 / (the air's + the snow's extinction)", sn > 0f && Mathf.Abs(end2 / endWant - 1f) < 0.05f,
                          $"fog end {end2:0} m, 3/sigma {endWant:0} m (air {air * 1000f:0.0}/km, snow {sn * 1000f:0.0}/km; {s2.FogEnd:0} m earlier)");
                    var white = SF<Color>(st2, "Whiteout");
                    var snowLight = SF<Color>(st2, "SnowLight");
                    float wShare = SF<float>(st2, "SnowShare");
                    Info($"wx-precip blizzard: the fog colour {white}, the snow's light {snowLight} (its share {wShare:0.00}), the game's {RenderSettings.fogColor}");
                    var cam2 = Cam();
                    _precip.GetType().GetField("HideDrops").SetValue(_precip, true);
                    yield return null; yield return null;
                    yield return G13Grab();
                    _precip.GetType().GetField("HideDrops").SetValue(_precip, false);
                    var lum = G13Lum(_g13Grab);
                    int gw = _g13Grab.width, gh = _g13Grab.height;
                    double sum = 0; int cells = 0;
                    for (int cy = 0; cy < gh; cy += 16)
                        for (int cx = 0; cx < gw; cx += 16)
                        {
                            var ray = cam2.ScreenPointToRay(new Vector3((cx + 8f) * cam2.pixelWidth / gw, (cy + 8f) * cam2.pixelHeight / gh, 0f));
                            if (!Physics.Raycast(ray, out var hit, 1500f, ~0, QueryTriggerInteraction.Ignore) || hit.distance < 1.3f * s2.FogEnd) continue;
                            sum += lum[Mathf.Min(gh - 1, cy + 8) * gw + Mathf.Min(gw - 1, cx + 8)]; cells++;
                        }
                    float wl = 0.2126f * white.r + 0.7152f * white.g + 0.0722f * white.b;
                    float sl = 0.2126f * snowLight.r + 0.7152f * snowLight.g + 0.0722f * snowLight.b;
                    if (cells >= 20)
                    {
                        float seen = (float)(sum / cells);
                        Check("wx-precip: blizzard (F12): fully fogged ground shows the whiteout's colour (the snow's share the light at the flakes x the albedo; within 30%)", wl > 0f && Mathf.Abs(seen / wl - 1f) < 0.3f,
                              $"{cells} cells past {1.3f * s2.FogEnd:0} m: {seen:0.000} against {wl:0.000}; the snow's light alone {sl:0.000} ({seen / Mathf.Max(1e-4f, sl):0.00}x), its share {wShare:0.00}");
                    }
                    else Skip("wx-precip: blizzard (F12): fully fogged ground shows the whiteout's colour", $"{cells} cells past {1.3f * s2.FogEnd:0} m");

                    // The sky and the clouds behind the same snow (wxprecip-f2-1.2: they stayed dark through the whiteout): where
                    // a view crosses enough of it (under 5 % let through), the sky shows the fog's colour as the far ground does.
                    float depthUp = SF<float>(PrecipStats(cam2), "SkyDepth");
                    double skySum = 0, openSum = 0; int sky = 0, open = 0;
                    for (int cy = 0; cy < gh; cy += 16)
                        for (int cx = 0; cx < gw; cx += 16)
                        {
                            var ray = cam2.ScreenPointToRay(new Vector3((cx + 8f) * cam2.pixelWidth / gw, (cy + 8f) * cam2.pixelHeight / gh, 0f));
                            if (Physics.Raycast(ray, 3000f, ~0, QueryTriggerInteraction.Ignore)) continue;
                            float l = lum[Mathf.Min(gh - 1, cy + 8) * gw + Mathf.Min(gw - 1, cx + 8)];
                            if (Mathf.Exp(-depthUp / Mathf.Max(ray.direction.y, 0.02f)) < 0.05f) { skySum += l; sky++; }
                            else { openSum += l; open++; }
                        }
                    Info($"wx-precip blizzard sky: depth up {depthUp:0.00}; {sky} sky cells closed by the snow (mean {(sky > 0 ? skySum / sky : -1):0.000}), " +
                         $"{open} still open (mean {(open > 0 ? openSum / open : -1):0.000}); the fog colour {wl:0.000}");
                    if (sky >= 10)
                        Check("wx-precip: blizzard (F12): the sky and the clouds take the whiteout too (the sky the snow closes shows the fog's colour, within 30%)",
                              depthUp > 0f && wl > 0f && Mathf.Abs((float)(skySum / sky) / wl - 1f) < 0.3f,
                              $"{sky} cells: {skySum / sky:0.000} against {wl:0.000} (depth up {depthUp:0.00})");
                    else Skip("wx-precip: blizzard (F12): the sky and the clouds take the whiteout too", $"{sky} sky cells closed by the snow in view (depth up {depthUp:0.00})");
                }
            }

            // F2: no step by distance where the boxes meet, at eye height on the street and from 10 m up. Checked on the layers
            // alone (drawn under cover too); the light as drawn and under the static top alone logged beside it, with what the
            // cover takes per band (wxprecip-w2c-1.2: every case dipped at 18-24 m on 1.2, where the island's street has trees,
            // lamps and the snow's shells; w2d-1.2: as drawn from 10 m up a quarter of the layers' light past 11 m, with 1 % of
            // the air under the static map). The weather's clock stands still over each case's frames (its gusts move a
            // blizzard's light), and each case averages moments (a band's few near flakes are noisy): six for the check.
            // Snow's flakes past 3 m are drawn wider on purpose (Precip.SnowFarGrow, the owner's "going further forward"): a
            // smooth rise of their light with depth, the same in every box, so it can't make a seam. F2 judges the boxes'
            // hand-over, so it runs without it (as physical light per metre).
            IEnumerator F2()
            {
                var growWas = PGet("SnowFarGrow");
                Action growBack = () => PSet("SnowFarGrow", growWas);
                _restore.Add(growBack);
                PSet("SnowFarGrow", 1f);
                var street = IslandSpots[1];
                var bands = new[] { (2f, 5f), (5f, 8f), (8f, 11f), (11f, 14f), (14f, 18f), (18f, 24f), (24f, 32f), (32f, 44f) };
                foreach (var up in new[] { 0f, 10f })
                {
                    var eye = street.Eye + Vector3.up * up;
                    var (dir, run) = OpenHeading(eye, up > 0f ? 25f : 3f, 300f);
                    yield return Pin(eye, eye + dir * 30f);
                    yield return Wait(1.5f);
                    float[][] v = null, drawn = null, stat = null;
                    var stF2 = PrecipStats(Cam());
                    bool snowOnly = SF<int>(stF2, "SnowDrops") > 0 && SF<int>(stF2, "RainDrops") == 0;
                    var thaw = FreezeWeather();
                    yield return BandShares(bands, x => v = x, snowOnly, 6, cover: 1);
                    yield return BandShares(bands, x => stat = x, snowOnly, 2, cover: 2);
                    yield return BandShares(bands, x => drawn = x, snowOnly, 3);
                    Info($"wx-precip F2 {(up > 0f ? "10 m up" : "eye height")}: open {run:0} m; {StatsText(Cam())}");
                    thaw();
                    CoverInfo(up > 0f ? "10 m up" : "eye height", bands, Own(v), Own(drawn), Own(stat));
                    BandCheck(up > 0f ? "from 10 m up" : "at eye height", bands, v, 0.2f);
                    yield return Shot($"wxp-f2-{(up > 0f ? "up" : "eye")}");
                }
                // Light snow in calm air too, at eye height: its flakes are dots (1/180 s), so the middle box's widen by about
                // the root of k_mid / k_near (2.6) where a blizzard's streaks widen up to 8x; fewer flakes, so ten moments.
                {
                    var forcedWas = (A: PGet("ForceAmount"), K: PGet("ForceKind"), S: PGet("ForceStorm"), W: PGet("ForceWind"));
                    Action back = () => { PSet("ForceAmount", forcedWas.A); PSet("ForceKind", forcedWas.K); PSet("ForceStorm", forcedWas.S); PSet("ForceWind", forcedWas.W); };
                    _restore.Add(back);
                    PSet("ForceAmount", GentleAmount); PSet("ForceKind", "snow"); PSet("ForceStorm", 0f); PSet("ForceWind", 2f);
                    var eye = street.Eye;
                    var (dir, run) = OpenHeading(eye, 3f, 300f);
                    yield return Pin(eye, eye + dir * 30f);
                    yield return Wait(2f);
                    float[][] v = null, drawn = null, stat = null;
                    var thaw = FreezeWeather();
                    yield return BandShares(bands, x => v = x, true, 10, cover: 1);
                    yield return BandShares(bands, x => stat = x, true, 3, cover: 2);
                    yield return BandShares(bands, x => drawn = x, true, 4);
                    Info($"wx-precip F2 light snow: open {run:0} m; {StatsText(Cam())}");
                    thaw();
                    CoverInfo("light snow", bands, Own(v), Own(drawn), Own(stat));
                    BandCheck("in light snow in calm air", bands, v, 0.2f);
                    back();
                    _restore.Remove(back);
                }
                growBack();
                _restore.Remove(growBack);
            }
            yield return Guard("wx-precip F2", F2(), 300f);

            // F1: from a camera moving at 25 m/s the drops keep their light. A shutter spreads a streak's light along its path
            // (camera-relative: slanted toward it and longer), it doesn't lose any, and a longer path leaves less of it over the
            // cap (the veil carries that). The wind is held so both frames have the same shutter (wxprecip-f2-1.2: the F2 frames
            // just before had a gale, 1/45 s and blowing snow, the moving frame 1/139 s and none), the weather's clock stands
            // still (its veer turns the wind), and both frames are at the move's end, the same view: from its start the street
            // ran 40 m further, so rays reached further through the rain (wxprecip-w2d-1.1: 0.79x). The light measure counts
            // what a screenshot's threshold lost; the drops' and the veil's shares logged apart.
            {
                var street = IslandSpots[1];
                var (dir, run) = OpenHeading(street.Eye, 0f, 120f);
                var flat = new Vector3(dir.x, 0f, dir.z).normalized;
                object windWas = PGet("ForceWind");
                Action unwind = () => PSet("ForceWind", windWas);
                _restore.Add(unwind);
                PSet("ForceWind", F1Wind);
                var thaw = FreezeWeather();
                yield return Pin(street.Eye, street.Eye + flat * 30f + Vector3.down * 3f);
                yield return Wait(1.5f);
                float go = Mathf.Min(40f, run - 5f) / 25f;
                if (go > 0.6f && _focusGo != null)
                {
                    (double Light, float Seen) standing = (-1, 0f), moving = (-1, 0f), stillDrops = (-1, 0f), stillVeil = (-1, 0f), moveDrops = (-1, 0f), moveVeil = (-1, 0f);
                    // Time stops on the frame the move ends, so the frozen frames keep the motion (the pose history).
                    float tsF = Time.timeScale;
                    var rotF = _focusGo.transform.rotation;
                    yield return MoveThenFreeze(e => (street.Eye + flat * (25f * e), rotF), go);
                    var stMove = PrecipStats(Cam());
                    bool snowF1 = SF<int>(stMove, "SnowDrops") > 0;
                    var camV = SF<Vector3>(stMove, "CamVel");
                    float tMove = SF<float>(stMove, snowF1 ? "SnowShutter" : "RainShutter");
                    string statsMove = StatsText(Cam());
                    yield return LightTotals(f => moving = f);
                    yield return LightTotals(f => moveDrops = f, 1);
                    yield return LightTotals(f => moveVeil = f, 2);
                    yield return Shot("wxp-f1-moving");
                    // Standing where the move ended: the pose held while time runs, so the history holds still.
                    Time.timeScale = tsF > 0f ? tsF : 1f;
                    yield return Wait(2f);
                    var stStill = PrecipStats(Cam());
                    float tStill = SF<float>(stStill, snowF1 ? "SnowShutter" : "RainShutter");
                    float vStill = SF<Vector3>(stStill, "CamVel").magnitude;
                    yield return LightTotals(f => standing = f);
                    yield return LightTotals(f => stillDrops = f, 1);
                    yield return LightTotals(f => stillVeil = f, 2);
                    double ratio = standing.Light > 0 ? moving.Light / standing.Light : 0;
                    Info($"wx-precip F1: the drops' light standing {standing.Light:0} px (the boxes' drops {stillDrops.Light:0}, the veil {stillVeil.Light:0}; camera {vStill:0.0} m/s), " +
                         $"moving {moving.Light:0} px (drops {moveDrops.Light:0}, veil {moveVeil.Light:0}) ({ratio:0.00}x); pixels at {F1Seen:P0} coverage or more standing {standing.Seen:P2}, moving {moving.Seen:P2}; " +
                         $"shutter 1/{1f / Mathf.Max(1e-4f, tStill):0} s and 1/{1f / Mathf.Max(1e-4f, tMove):0} s (wind held at {F1Wind} m/s); the camera's velocity {camV.magnitude:0.0} m/s; moving: {statsMove}");
                    Check("wx-precip: F1: the drops see the camera's own motion (25 m/s)", Mathf.Abs(camV.magnitude - 25f) < 4f, $"{camV.magnitude:0.0} m/s");
                    Check("wx-precip: F1: from a camera moving at 25 m/s the drops keep their light (at least 80% of standing's at the same place: a shutter spreads a streak's light, it doesn't lose it)",
                          standing.Light > 0 && ratio >= 0.8, $"standing {standing.Light:0} px, moving {moving.Light:0} px ({ratio:0.00}x); at {F1Seen:P0} or more {standing.Seen:P2} and {moving.Seen:P2}");
                }
                else Skip("wx-precip: F1: from a camera moving at 25 m/s the drops keep their light", $"no open run from the street ({run:0} m)");
                thaw();
                unwind();
                _restore.Remove(unwind);
                yield return Pin(view.Eye, view.Look);
            }

            // The streaks follow each drop's motion relative to the camera (PrecipStreaks.cs), on the street as F1 and F2.
            yield return StreakMotionChecks(IslandSpots[1].Eye, Cam);
            // The veil's look in a windy rain storm: far rain a haze, no aliased streaks over the sky (PrecipStreaks.cs).
            yield return VeilLookChecks(IslandSpots[1].Eye, Cam);
            yield return Pin(view.Eye, view.Look);

            // Frame time per level in the storm (vsync off), and the drops' own GPU time (their buffer: the boxes, the veil, the
            // splashes; the game's particles at Game).
            var times = new Dictionary<string, float>();
            var gpuMs = new Dictionary<string, string>();
            foreach (var level in new[] { "Game", "Low", "Medium", "High", "Ultra" })
            {
                q.SetSerializedValue(level);
                QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1;
                yield return G13Frame($"precip {level}", ms => times[level] = ms);
                QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0;
                GpuResult gr = null;
                yield return GpuProfile($"wx-precip storm {level}", r => gr = r, 90);
                if (gr != null && gr.Frames > 0) gpuMs[level] = $"{gr.Of("GraphicsOverhaul precipitation"):0.000} ms of {gr.GpuMs:0.00} ms GPU, frame {gr.FrameMs:0.00} ms";
                Info($"wx-precip {level}: {PrecipText(Cam())}");
                if (level == "Game" || level == "Ultra") { yield return Wait(0.5f); yield return Shot($"wxp-storm-noon-{level.ToLowerInvariant()}"); }
            }
            Info($"wx-precip frame time in the storm: {string.Join(", ", times.Select(kv => $"{kv.Key} {kv.Value:0.00} ms"))}");
            Info($"wx-precip the drops' pass in the storm (GPU): {(gpuMs.Count > 0 ? string.Join("; ", gpuMs.Select(kv => $"{kv.Key} {kv.Value}")) : "no D3D11 timer")}");
            if (!winter)
            {
                q.SetSerializedValue("Medium");
                yield return SplashClose("noon", Cam(), view.Eye, view.Look, (label, done) => G13Frame(label, done));
            }

            // (4) The setting at Game: nothing drawn, the game's particles back.
            q.SetSerializedValue("Game");
            yield return Wait(2f);
            var sg = PrecipState(Cam());
            var ratesG = GameParticleRates(Cam());
            Check("wx-precip: at Game the mod draws nothing", sg.Drops == 0, PrecipText(Cam()));
            Check("wx-precip: at Game the game's rain and snow have their rates", ratesG.Count > 0 && ratesG.Any(r => r.Rate > 1f), string.Join(", ", ratesG.Select(r => $"{r.Name} {r.Rate:0.#}")));
            q.SetSerializedValue("Medium");

            // The storm at night, at the street by a lamp.
            yield return SetTimeAndWait(210f);
            yield return Wait(2f);
            int lampsNight = (int)_precip.GetType().GetProperty("LampsNow").GetValue(_precip);
            Info($"wx-precip night: {PrecipText(Cam())}; lamps on the drops {lampsNight}");
            Check("wx-precip: at night the nearest lamps light the drops", lampsNight > 0, $"{lampsNight}");
            yield return Shot("wxp-storm-night");
            var gainF = _precip.GetType().GetField("LampGain");
            float gainWas = (float)gainF.GetValue(_precip);
            gainF.SetValue(_precip, 0f);
            yield return Wait(0.5f);
            yield return Shot("wxp-storm-night-nolamps");
            gainF.SetValue(_precip, gainWas);
            if (!winter) yield return SplashClose("night", Cam(), view.Eye, view.Look, (label, done) => G13Frame(label, done));
            yield return SetTimeAndWait(176f);
            yield return Wait(2f);
            yield return Shot("wxp-storm-dusk");
            yield return SetTimeAndWait(90f);

            // Across the jungle's edge on 1.2 (it rains in the jungle, it snows round it): both kinds drawn, each drop by its place.
            if (winter)
            {
                var jungle = IslandSpots[3];
                yield return MoveTo(jungle.Stand);
                yield return Pin(jungle.Eye, jungle.Look);
                yield return Wait(3f);
                var sj = PrecipStats(Cam());
                Info($"wx-precip jungle: {StatsText(Cam())}");
                if (SF<bool>(sj, "RainOn") && SF<bool>(sj, "SnowOn"))
                    Check("wx-precip: at the jungle's edge both kinds are drawn", SF<int>(sj, "RainDrops") > 0 && SF<int>(sj, "SnowDrops") > 0, StatsText(Cam()));
                else Skip("wx-precip: at the jungle's edge both kinds are drawn", $"the field has rain {SF<bool>(sj, "RainOn")}, snow {SF<bool>(sj, "SnowOn")} near the view");
                yield return Shot("wxp-jungle-edge");
                yield return MoveTo(view.Stand);
                yield return Pin(view.Eye, view.Look);
            }

            // (5) Indoors: nothing.
            var inside = InteriorSpots.FirstOrDefault();
            if (inside != null)
            {
                Unpin();
                yield return GoInside(inside);   // on its real floor (the stand is under it)
                yield return Wait(4f);
                Info($"wx-precip indoors ({inside.Name}): {PrecipText(Cam())}, in an ambient area {ModCameras.All.FirstOrDefault(m => m.Camera == Cam())?.InAmbientTrigger}");
                var hm = PrecipHeight(Cam());
                if (hm.Box.w > 0.5f && hm.Map)
                {
                    var cp = Cam().transform.position;
                    float roof = MapAt(ReadMap(hm.Map), hm.Map.width, hm.Box, cp.x, cp.z);
                    Info($"wx-precip indoors: the map over the camera {roof:0.0} (camera at {cp.y:0.0})");
                    Check($"wx-precip: indoors ({inside.Name}): the height map has the roof over the camera", roof > cp.y + 1f, $"map {roof:0.0}, camera {cp.y:0.0}");
                }
                float inShare = -1f;
                // Only what the height map covers (run d: the museum's view shows the outdoor world through a gap below it, where
                // the wider far layer's rain is right to show).
                float reach = hm.Box.w > 0.5f ? 0.5f * hm.Box.z - 4f : 28f;
                yield return DropsShare(f => inShare = f, reach);
                Info($"wx-precip indoors: {inShare:P3} of the pixels within {reach:0} m change with the drops hidden");
                Check($"wx-precip: indoors ({inside.Name}) no drops show in front of what's within the map (under 0.1% of those pixels change with them hidden)", inShare >= 0f && inShare < 0.001f, $"{inShare:P3}");
                yield return Shot("wxp-indoors");
            }

            // (6) 1.1: the snow mountain in a storm is a blizzard.
            if (!winter)
            {
                var snowVol = UnityEngine.Object.FindObjectsOfType<WeatherTrigger>(true).FirstOrDefault(t => t.GetWeatherRainingType() == WeatherRainingType.Snow);
                if (snowVol)
                {
                    Unpin();
                    yield return MoveTo(snowVol.transform.position);
                    yield return Wait(2f);
                    var p = G14Inside(snowVol);
                    Info($"wx-precip the snow volume after the move: inside {(p?.ToString() ?? "none")}");
                    if (p != null)
                    {
                        // Look the most open way (run c's fixed view faced a slope a few metres off): of 16 headings tilted
                        // 8 degrees down from 2 m up, the one whose ray runs furthest.
                        var eye = p.Value + Vector3.up * 2f;
                        Vector3 bestDir = new Vector3(0f, -0.25f, -1f).normalized; float bestRun = -1f;
                        for (int k = 0; k < 16; k++)
                        {
                            float yaw = k * 22.5f * Mathf.Deg2Rad;
                            var dir = Quaternion.AngleAxis(8f, Vector3.Cross(Vector3.up, new Vector3(Mathf.Sin(yaw), 0f, Mathf.Cos(yaw)))) * new Vector3(Mathf.Sin(yaw), 0f, Mathf.Cos(yaw));
                            float run = Physics.Raycast(eye, dir, out var hh, 200f, ~0, QueryTriggerInteraction.Ignore) ? hh.distance : 200f;
                            if (run > bestRun) { bestRun = run; bestDir = dir; }
                        }
                        Info($"wx-precip snow mountain view: {bestRun:0} m open");
                        yield return Pin(eye, eye + bestDir * 30f);
                        yield return Until(() => PrecipState(Cam()).Kind == "Snow" && PrecipState(Cam()).Amount > 0.9f, 20f);
                        yield return Wait(2f);
                        var sm = PrecipState(Cam());
                        Info($"wx-precip snow mountain: {PrecipText(Cam())}");
                        Check("wx-precip: the snow mountain in a storm: a blizzard (snow, fog end at most 110 m)", sm.Kind == "Snow" && sm.FogEnd > 0f && sm.FogEnd <= 110f, PrecipText(Cam()));
                        yield return Shot("wxp-mountain-blizzard");
                    }
                    else Skip("wx-precip: the snow mountain in a storm: a blizzard", "no enabled collider in the snow volume after the move");
                }
                else Skip("wx-precip: the snow mountain in a storm: a blizzard", "no snow volume");
            }
            Unpin();
        }
    }
}
