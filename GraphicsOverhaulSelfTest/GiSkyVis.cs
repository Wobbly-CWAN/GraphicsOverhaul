// Graphics Overhaul self-test, mode gi-2a: the sky's visibility from the height field (the lighting plan's step 2a, first slice;
// SkyVisibility.cs, SkyVis.compute, SkyVis.cginc). Under cover the height field gives no sky (D72: interiors lit through their
// windows, tunnels from their ends, no flat ambient; the probes that bring the openings' sky come later), and the pass never
// stands down inside the game's ambient areas. With the linear, physical lighting at a clear noon:
//  1. the house the inside test finds (game 1.2 doesn't seal it, so the whole sky lit it and the exposure didn't move): the
//     visibility under 0.5 on its floor and walls; the exposure adapts 0.3 stops or more going in, smoothly (under 0.6 stops a
//     quarter second); the same walk with the visibility at strength 0 for comparison; the visibility along a line out of it;
//  2. open village ground (nothing above 15 degrees all round): the visibility over 0.9; the village picture within a small
//     change of before, the exposure held; ground with no collider overhead that the field calls covered (a tree's crown,
//     most likely), counted, since D72 leaves it no sky;
//  3. the city: a street between tall blocks darker than a roof; a wall's visibility as it rises;
//  4. under a bridge deck (the Fair's long train bridge first, found from the loaded renderers): covered;
//  5. old and new shots at each place (the exposure held, so the change shows), the adapted ones in the house, and the
//     visibility itself as grey (gi2a-*-vis.png);
//  6. GPU time: the compose's buffer with and without it (GpuProfile), and one tile's march (D3D11 stamps round it);
//  7. the main thread: the height field's update, whoever asks for it (where snow lies, as on 1.2, the fresh snow keeps the
//     whole field), and this one's, still, flying and with every coarse tile redrawn; the weather's readers stay off while only
//     the GI keeps the field, unless the weather's own readers ask (named).
// The numbers come from the product itself (SkyVisibility.At runs the compose's read at points and normals); the grey
// pictures are the compose's own output with the debug view on.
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
        private object _sv, _svOcc;

        private void SvSet(string field, object v) => _sv.GetType().GetField(field).SetValue(_sv, v);
        private T SvGet<T>(string prop) => (T)_sv.GetType().GetProperty(prop).GetValue(_sv);
        private object SvField(string field) => _sv.GetType().GetField(field).GetValue(_sv);
        private bool SvReadyAt(Vector3 p) => (bool)_sv.GetType().GetMethod("ReadyAt").Invoke(_sv, new object[] { p });

        /// <summary>The product's read at points with normals: (visibility, open share, tile computed).</summary>
        private (float V, float Open, bool Found)[] SvAt(IList<(Vector3 P, Vector3 N)> pts)
        {
            var p = pts.Select(x => x.P).ToArray();
            var n = pts.Select(x => x.N).ToArray();
            var r = (Vector4[])_sv.GetType().GetMethod("At").Invoke(_sv, new object[] { p, n });
            return r.Select(v => (v.x, v.y, v.z > 0.5f)).ToArray();
        }

        private static string SvSum(IEnumerable<float> vals)
        {
            var v = vals.ToList();
            if (v.Count == 0) return "none";
            v.Sort();
            return $"{v.Count} points, min {v[0]:0.00}, median {v[v.Count / 2]:0.00}, mean {v.Average():0.00}, max {v[v.Count - 1]:0.00}";
        }

        private IEnumerator SvWaitReady(Vector3 p, string where, float timeout = 30f)
        {
            float t0 = Time.unscaledTime;
            // The coarse tiles' products, and the field's fine tiles within 12 m (read where a read straddles a step).
            bool Ready() => SvReadyAt(p) && (!(bool)SvField("Fine") || (bool)_sv.GetType().GetMethod("FineReadyAt").Invoke(_sv, new object[] { p, 12f }));
            while (!Ready() && Time.unscaledTime - t0 < timeout) yield return null;
            bool ok = Ready();
            Check($"gi-2a {where}: the tiles round it are computed", ok,
                  $"{Time.unscaledTime - t0:0.0} s; {SvGet<int>("Tiles")} tiles, {SvGet<int>("Computed")} computes so far; the fine tiles within 12 m " +
                  $"{((bool)_sv.GetType().GetMethod("FineReadyAt").Invoke(_sv, new object[] { p, 12f }) ? "drawn" : "not all drawn")}");
            yield return Frames(3);
        }

        private static int _svWater = -2;
        private static bool SvWaterHit(RaycastHit h)
        {
            if (_svWater == -2) _svWater = LayerMask.NameToLayer("Water");
            if (!h.collider) return false;
            var n = h.collider.name;
            return h.collider.gameObject.layer == _svWater || n.IndexOf("water", StringComparison.OrdinalIgnoreCase) >= 0
                   || n.IndexOf("ocean", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("sea", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>The ground straight down from (x, fromY, z): solid, not water, with no water volume above it.</summary>
        private static bool SvGround(float x, float z, float fromY, float reach, out RaycastHit hit)
        {
            var o = new Vector3(x, fromY, z);
            if (!Physics.Raycast(o, Vector3.down, out hit, reach, ~0, QueryTriggerInteraction.Ignore) || SvWaterHit(hit)) return false;
            if (Physics.Raycast(o, Vector3.down, out var any, reach, ~0, QueryTriggerInteraction.Collide)
                && any.collider.isTrigger && SvWaterHit(any) && any.point.y > hit.point.y + 0.2f) return false;
            return true;
        }

        private static bool SvSkyAbove(Vector3 p) => !Physics.Raycast(p + Vector3.up * 0.3f, Vector3.up, 400f, ~0, QueryTriggerInteraction.Ignore);

        /// <summary>How many of 16 directions at the given elevation hit something within reach from p.</summary>
        private static int SvBlocked(Vector3 p, float elevDeg, float reach)
        {
            int n = 0;
            float ce = Mathf.Cos(elevDeg * Mathf.Deg2Rad), se = Mathf.Sin(elevDeg * Mathf.Deg2Rad);
            for (int k = 0; k < 16; k++)
            {
                float a = k * Mathf.PI / 8f;
                if (Physics.Raycast(p, new Vector3(Mathf.Cos(a) * ce, se, Mathf.Sin(a) * ce), reach, ~0, QueryTriggerInteraction.Ignore)) n++;
            }
            return n;
        }

        private object SvMeter() => ModField("_meter");
        private float SvStops(Camera cam)
        {
            var m = SvMeter();
            var t = m.GetType().GetMethod("SayOf").Invoke(m, new object[] { cam });
            return (float)t.GetType().GetField("Item1").GetValue(t);
        }
        private void SvHold(Camera cam, float? stops)
        {
            var m = SvMeter();
            m.GetType().GetMethod("Force").Invoke(m, new object[] { cam, stops });
        }

        /// <summary>The compose's grey output (the debug view) for the current view, saved as a PNG; done gets the mean over the
        /// middle of the frame and the share of grey pixels (a sanity check that the read caught the compose).</summary>
        private IEnumerator SvVisShot(Camera cam, string name, Action<float, float> done = null)
        {
            SvSet("DebugView", 1);
            yield return Frames(4);
            Color[] px = null;
            yield return G3Grab(cam, CameraEvent.BeforeReflections, r => px = r);
            SvSet("DebugView", 0);
            if (px == null) { Info($"gi-2a {name}: the grey view wasn't read"); done?.Invoke(float.NaN, 0f); yield break; }
            int w = cam.pixelWidth, h = cam.pixelHeight;
            var c32 = new Color32[px.Length];
            double sum = 0; int nMid = 0, grey = 0;
            for (int i = 0; i < px.Length; i++)
            {
                var c = px[i];
                bool g = c.r >= 0f && c.r <= 1.001f && Mathf.Abs(c.r - c.g) < 1e-4f && Mathf.Abs(c.r - c.b) < 1e-4f;
                if (g) grey++;
                byte b = (byte)Mathf.Clamp(Mathf.RoundToInt(c.r * 255f), 0, 255);
                c32[i] = g ? new Color32(b, b, b, 255) : new Color32(255, 0, 255, 255);   // magenta: not the compose's (the sky)
                int x = i % w, y = i / w;
                if (g && x > w / 5 && x < w * 4 / 5 && y > h / 5 && y < h * 4 / 5) { sum += c.r; nMid++; }
            }
            SavePng($"gi2a-{name}-vis", w, h, c32);
            float mean = nMid > 0 ? (float)(sum / nMid) : float.NaN, share = (float)grey / px.Length;
            Info($"gi-2a {name}: the grey view (gi2a-{name}-vis.png): mean {mean:0.00} over the middle of the frame, {share:P0} of the frame grey");
            done?.Invoke(mean, share);
        }

        /// <summary>The same view with the visibility at strength 0 then 1, the exposure held: two shots and the change in the
        /// screen's luminance.</summary>
        private IEnumerator SvOldNew(Camera cam, string name, Action<float, float> done = null)
        {
            float stops = SvStops(cam);
            SvHold(cam, stops);
            SvSet("Strength", 0f);
            yield return Wait(0.6f);
            yield return Shot($"gi2a-{name}-old");
            yield return G13Grab();
            var a = G13Lum(_g13Grab);
            SvSet("Strength", 1f);
            yield return Wait(0.6f);
            yield return Shot($"gi2a-{name}-new");
            yield return G13Grab();
            var b = G13Lum(_g13Grab);
            SvHold(cam, null);
            if (a == null || b == null || a.Length != b.Length) { Info($"gi-2a {name}: the screen wasn't read"); done?.Invoke(float.NaN, float.NaN); yield break; }
            double sa = 0, sb = 0; int moved = 0;
            for (int i = 0; i < a.Length; i++) { sa += a[i]; sb += b[i]; if (Mathf.Abs(b[i] - a[i]) > 0.05f) moved++; }
            float ratio = sa > 0 ? (float)(sb / sa) : float.NaN, share = (float)moved / a.Length;
            Info($"gi-2a {name}: old vs new (gi2a-{name}-old/new), exposure held at {stops:+0.00;-0.00} stops: mean luminance {sa / a.Length:0.000} -> {sb / b.Length:0.000} " +
                 $"(x{ratio:0.000}), {share:P1} of pixels moved by more than 0.05");
            done?.Invoke(ratio, share);
        }

        private IEnumerator GiSkyVis()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            _sv = ModField("_skyVis");
            _svOcc = ModField("_occ");
            var lightOn = ModConfig("Lighting", "Enabled");
            bool loaded = clouds != null && _light1d != null && _sv != null && _svOcc != null && SvMeter() != null && lightOn != null;
            Check("gi-2a: the mod is loaded with its lighting, meter, height field and sky visibility", loaded,
                  $"sky visibility {(_sv != null ? "present" : "missing")}");
            if (!loaded) yield break;
            Check("gi-2a: the sky visibility's compute shader is in the bundle", (bool)_sv.GetType().GetProperty("Ready").GetValue(_sv));
            string lightWas = lightOn.GetSerializedValue();
            _restore.Add(() =>
            {
                LightSet("Physical", false); LightSet("Linear", false); lightOn.SetSerializedValue(lightWas); Force(clouds, null);
                if (_sv != null) { SvSet("Enabled", true); SvSet("Strength", 1f); SvSet("DebugView", 0); SvSet("Fine", true); }
                var c = ModCameras.All.FirstOrDefault(m => m.LocalPlayerId == 0)?.Camera;
                if (c && SvMeter() != null) SvHold(c, null);
            });
            _restore.Add(() =>
            {
                G3Ungrab(); _g3Grab?.Release(); _g3Grab = null;
                if (_g3Rt) { _g3Rt.Release(); UnityEngine.Object.Destroy(_g3Rt); _g3Rt = null; }
            });
            yield return ClearWeather();
            lightOn.SetSerializedValue("true");
            Force(clouds, G1Clear);
            LightSet("Linear", true); LightSet("Physical", true);
            SvSet("Enabled", true); SvSet("Strength", 1f);
            Camera Cam() => ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            Info($"gi-2a: game {Application.version}, {Screen.width}x{Screen.height}");
            yield return SetTimeAndWait(90f);   // noon

            var village = IslandSpots[0];
            yield return MoveTo(village.Stand);
            yield return Pin(village.Eye, village.Look);
            yield return Wait(2f);
            var cam = Cam();
            Check("gi-2a: the linear path runs at the village", cam && G1On(cam), cam ? G1Why(cam) : "no camera");
            yield return SvWaitReady(village.Stand, "village");

            yield return Guard("gi-2a house", SvHouse(village, Cam), 300f);
            yield return Guard("gi-2a open ground", SvOpen(village, Cam), 120f);
            yield return Guard("gi-2a city", SvCity(Cam), 150f);
            yield return Guard("gi-2a deck", SvDeck(Cam), 200f);
            yield return Guard("gi-2a costs", SvCosts(village, Cam), 320f);
            Unpin();
        }

        // ---- 1. the house ----

        private IEnumerator SvHouse(Spot village, Func<Camera> Cam)
        {
            // The inside test's house: the game's roof test passes (four rays 31 degrees up hit Building or Road) and the point
            // isn't inside a wall (the same search as Inside.cs).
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
            Check("gi-2a house: a house interior near the village passes the game's roof test", found, found ? $"{house}" : "none within 90 m");
            if (!found) yield break;
            yield return MoveTo(house + Vector3.up * 0.2f, ground: false);
            Vector3 bestDir = Vector3.forward; float bestLen = -1f;
            for (int k = 0; k < 16; k++)
            {
                var d = Quaternion.Euler(0, k * 22.5f, 0) * Vector3.forward;
                float len = Physics.Raycast(house, d, out var hd, 30f, ~0, QueryTriggerInteraction.Ignore) ? hd.distance : 30f;
                if (len > bestLen) { bestLen = len; bestDir = d; }
            }
            Vector3 lookIn = house + bestDir * Mathf.Max(2f, bestLen) + Vector3.down * 0.4f;
            yield return Pin(house, lookIn);
            yield return Wait(1f);
            var cam = Cam();
            Check("gi-2a house: the linear path runs in the house (the game doesn't seal it)", cam && G1On(cam), cam ? G1Why(cam) : "no camera");
            var mc = ModCameras.All.FirstOrDefault(m => m.LocalPlayerId == 0);
            Info($"gi-2a house: the camera {(mc != null && mc.InAmbientTrigger ? "is" : "isn't")} in one of the game's ambient areas (the visibility applies either way)");
            yield return SvWaitReady(house, "house");

            // The floor round the eye and the walls of the room, at eye height and at 0.8 m. The floor: the static ground under
            // the eye and every 1.25 m out to 4 m along 16 directions (it was the centre alone, 14 times over: one point that
            // read 0.00, 0.17 or 0.58 from run to run while the point 1.6 m above it read 0.00), not a body or a character
            // standing there (they're left out of the field), the face as the physics sees it (a tilted one reads its column
            // further out).
            var floorPts = new List<(Vector3, Vector3)>();
            var wallPts = new List<(Vector3, Vector3)>();
            var floorWhat = new List<string>();
            float floorY = house.y - 1.6f;
            bool Static(RaycastHit h) => h.collider && !h.collider.attachedRigidbody && !h.collider.GetComponentInParent<CharacterController>();
            bool FloorAt(Vector3 from, out RaycastHit fh)
            {
                fh = default;
                foreach (var h in Physics.RaycastAll(from, Vector3.down, 3f, ~0, QueryTriggerInteraction.Ignore).OrderBy(h => h.distance))
                {
                    if (!Static(h)) continue;
                    fh = h;
                    return h.normal.y >= 0.7f;
                }
                return false;
            }
            for (int k = 0; k < 16; k++)
            {
                var d = Quaternion.Euler(0, k * 22.5f, 0) * Vector3.forward;
                float room = Physics.Raycast(house, d, out var wh, 15f, ~0, QueryTriggerInteraction.Ignore) ? wh.distance : 15f;
                if (room < 15f && Mathf.Abs(wh.normal.y) < 0.3f) wallPts.Add((wh.point, wh.normal));
                var low = new Vector3(house.x, floorY + 0.8f, house.z);
                if (Physics.Raycast(low, d, out var wl, 15f, ~0, QueryTriggerInteraction.Ignore) && Mathf.Abs(wl.normal.y) < 0.3f) wallPts.Add((wl.point, wl.normal));
                for (float r = k == 0 ? 0f : 1.25f; r < room - 0.5f && r <= 4f; r += 1.25f)
                {
                    var p = house + d * r;
                    if (!FloorAt(p, out var fh)) continue;
                    if (!Physics.Raycast(fh.point + Vector3.up * 0.2f, Vector3.up, 15f, ~0, QueryTriggerInteraction.Ignore)) continue;   // under the roof
                    floorPts.Add((fh.point, fh.normal));
                    floorWhat.Add($"{fh.collider.name} at {fh.point:F1} n {fh.normal:F2}");
                }
            }
            var fv = SvAt(floorPts); var wv = SvAt(wallPts);
            Info($"gi-2a house: floor {SvSum(fv.Select(v => v.V))} (open share {SvSum(fv.Select(v => v.Open))}); walls {SvSum(wv.Select(v => v.V))}");
            Info("gi-2a house: the floor points (visibility, open share, what was hit): " +
                 string.Join("; ", fv.Select((v, i) => $"{v.V:0.00}/{v.Open:0.00} {floorWhat[i]}")));
            float fMean = fv.Length > 0 ? fv.Average(v => v.V) : float.NaN, wMean = wv.Length > 0 ? wv.Average(v => v.V) : float.NaN;
            Check("gi-2a house: the floor sees under half the sky (visibility under 0.5)", fv.Length > 0 && fMean < 0.5f,
                  $"mean {fMean:0.00} over {fv.Length} floor points, {fv.Count(v => v.V < 0.5f)} under 0.5, max {(fv.Length > 0 ? fv.Max(v => v.V) : float.NaN):0.00}");
            Check("gi-2a house: no floor point under the roof reads open, by the walls too (each under 0.25: the fine tops at a building's edges)",
                  fv.Length >= 8 && fv.All(v => v.V < 0.25f && v.Open < 0.25f),
                  $"{fv.Length} floor points, {fv.Count(v => v.V >= 0.25f || v.Open >= 0.25f)} over 0.25, max visibility {(fv.Length > 0 ? fv.Max(v => v.V) : float.NaN):0.00}, max open share {(fv.Length > 0 ? fv.Max(v => v.Open) : float.NaN):0.00}");
            Check("gi-2a house: the walls inside see under half the sky (visibility under 0.5)", wv.Length > 0 && wMean < 0.5f,
                  $"mean {wMean:0.00} over {wv.Length} wall points, {wv.Count(v => v.V < 0.5f)} under 0.5, max {(wv.Length > 0 ? wv.Max(v => v.V) : float.NaN):0.00}");

            // One system: the visibility along a line from the eye out of the house (floating points at eye height, facing up), so
            // the step at the wall shows as a blend over a texel or two rather than a switch.
            var line = new List<(Vector3, Vector3)>();
            for (int i = 0; i <= 30; i++) line.Add((house + bestDir * i, Vector3.up));
            Info($"gi-2a house: the visibility every 1 m from the eye along the room's longest span, out past the wall ({bestLen:0.0} m): " +
                 string.Join(" ", SvAt(line).Select(v => v.V.ToString("0.00"))));

            // The grey view, and the held-exposure pair.
            yield return SvVisShot(cam, "house", (m, s) => Info($"gi-2a house: the screen's visibility over the middle of the room {m:0.00}"));
            yield return SvOldNew(cam, "house-held");

            // The exposure, walking in and out, at strength 0 (as before) and 1.
            foreach (var (label, strength) in new[] { ("old", 0f), ("new", 1f) })
            {
                SvSet("Strength", strength);
                SvHold(Cam(), null);
                var samples = new List<(string Where, float T, float Stops)>();
                float t0 = Time.unscaledTime;
                IEnumerator Hold(string where, Vector3 eye, Vector3 look, float secs, string shotEnd)
                {
                    yield return Pin(eye, look);
                    float start = Time.unscaledTime;
                    while (Time.unscaledTime - start < secs)
                    {
                        samples.Add((where, Time.unscaledTime - t0, SvStops(Cam())));
                        yield return Wait(0.25f);
                    }
                    if (shotEnd != null) yield return Shot(shotEnd);
                }
                yield return Hold("out", village.Eye, village.Look, 4f, null);
                yield return Hold("in", house, lookIn, 7f, $"gi2a-house-adapted-{label}");
                yield return Hold("back", village.Eye, village.Look, 6f, null);
                Info($"gi-2a house {label} (strength {strength:0}): " + string.Join("; ", samples.Select(s => $"{s.Where} {s.T:0.0}s {s.Stops:+0.00;-0.00}")));
                float stOut = samples.Where(s => s.Where == "out").Last().Stops, stIn = samples.Where(s => s.Where == "in").Last().Stops, stBack = samples.Last().Stops;
                float maxStep = 0f;
                // Per a quarter second of real time. Smooth means the change takes time, not that it's slow: no quarter second covers
                // more than 40 % of the whole change in or out (an ease with a time constant of 0.5 s or more; the meter's are 1.5 s
                // opening and 0.7 s closing). Run inside-2b: walking back out into the noon sun, 2.97 stops fell 1.24 in the first
                // 0.3 s, a 0.7 s ease, under 0.1 stop a frame; a pop would be the whole change in one sample.
                for (int i = 1; i < samples.Count; i++) maxStep = Mathf.Max(maxStep, Mathf.Abs(samples[i].Stops - samples[i - 1].Stops) * 0.25f / Mathf.Max(0.25f, samples[i].T - samples[i - 1].T));
                string detail = $"{stOut:+0.00;-0.00} outside, {stIn:+0.00;-0.00} inside ({stIn - stOut:+0.00;-0.00}), {stBack:+0.00;-0.00} back out; largest quarter-second step {maxStep:0.00}";
                if (label == "old") { Info($"gi-2a house, as before (strength 0): {detail}"); continue; }
                Check("gi-2a house: the exposure adapts in the house (0.3 stops or more from outside)", Mathf.Abs(stIn - stOut) >= 0.3f, detail);
                float whole = Mathf.Max(0.3f, Mathf.Max(Mathf.Abs(stIn - stOut), Mathf.Abs(stIn - stBack)));
                Check("gi-2a house: it eases (no quarter second covers more than 40 % of the change: an ease of 0.5 s or slower)", maxStep <= 0.4f * whole,
                      detail + $" ({maxStep / whole:P0} of the change)");
                Check("gi-2a house: it eases back outside (within 0.3 stops of before)", Mathf.Abs(stBack - stOut) <= 0.3f, detail);
            }
            SvSet("Strength", 1f);
        }

        // ---- 2. open village ground ----

        private IEnumerator SvOpen(Spot village, Func<Camera> Cam)
        {
            yield return MoveTo(village.Stand);
            yield return Pin(village.Eye, village.Look);
            yield return SvWaitReady(village.Stand, "village ground");
            var pts = new List<(Vector3, Vector3)>();
            float elev = 15f;
            for (int pass = 0; pass < 2 && pts.Count < 6; pass++, elev = 20f)
            {
                pts.Clear();
                for (float dx = -60f; dx <= 60f; dx += 6f)
                    for (float dz = -60f; dz <= 60f; dz += 6f)
                    {
                        if (!SvGround(village.Stand.x + dx, village.Stand.z + dz, village.Stand.y + 200f, 400f, out var h) || h.normal.y < 0.9f) continue;
                        if (!SvSkyAbove(h.point) || SvBlocked(h.point + Vector3.up * 1.5f, elev, 250f) > 0) continue;
                        pts.Add((h.point, h.normal));
                    }
            }
            Info($"gi-2a open ground: {pts.Count} points within 60 m of the village stand with nothing above {elev:0} degrees in 16 directions");
            // Ground with no collider overhead that the field still calls covered: something drawn but not solid to physics, most
            // likely a tree's crown. D72 leaves covered points no sky, so these are the places that go dark for it.
            var bare = new List<(Vector3, Vector3)>();
            for (float dx = -100f; dx <= 100f; dx += 4f)
                for (float dz = -100f; dz <= 100f; dz += 4f)
                    if (SvGround(village.Stand.x + dx, village.Stand.z + dz, village.Stand.y + 200f, 400f, out var bh) && bh.normal.y > 0.8f && SvSkyAbove(bh.point))
                        bare.Add((bh.point, bh.normal));
            var bv = SvAt(bare);
            var under = bv.Where(x => x.Open < 0.5f).ToList();
            Info($"gi-2a open ground: of {bv.Length} ground points within 100 m with no collider overhead, {under.Count} read covered by the field " +
                 $"(a canopy, likely): visibility there {SvSum(under.Select(x => x.V))}; {bv.Count(x => x.Open >= 0.5f && x.Open < 0.99f)} partly covered");
            var v = SvAt(pts);
            float mean = v.Length > 0 ? v.Average(x => x.V) : float.NaN;
            int over = v.Count(x => x.V > 0.9f);
            Check("gi-2a open ground: the visibility over 0.9 (open village ground keeps its sky)", v.Length > 0 && mean > 0.9f && over >= 0.9f * v.Length,
                  $"{SvSum(v.Select(x => x.V))}; {over} of {v.Length} over 0.9 (nothing above {elev:0} degrees round them)");
            var cam = Cam();
            float ratio = float.NaN;
            yield return SvOldNew(cam, "village", (r, s) => ratio = r);
            Check("gi-2a open ground: the village picture within a small change of before (mean luminance within 5%, exposure held)",
                  !float.IsNaN(ratio) && Mathf.Abs(ratio - 1f) < 0.05f, $"x{ratio:0.000}");
            yield return SvVisShot(cam, "village");
        }

        // ---- 3. the city ----

        private IEnumerator SvCity(Func<Camera> Cam)
        {
            var city = IslandSpots.First(s => s.Name == "city");
            yield return MoveTo(city.Stand);
            yield return Pin(city.Eye, city.Look);
            yield return Wait(3f);
            yield return SvWaitReady(city.Stand, "city");
            // A street: ground-level, open straight up, the most of 16 directions at 30 degrees up blocked within 80 m. A roof: the
            // highest flat top open above.
            RaycastHit street = default, roof = default; int bestBlocked = -1; float bestRoof = float.MinValue;
            for (float dx = -160f; dx <= 160f; dx += 8f)
                for (float dz = -160f; dz <= 160f; dz += 8f)
                {
                    if (!SvGround(city.Stand.x + dx, city.Stand.z + dz, 500f, 700f, out var h) || h.normal.y < 0.9f || !SvSkyAbove(h.point)) continue;
                    if (h.point.y > bestRoof) { bestRoof = h.point.y; roof = h; }
                    if (h.point.y > city.Stand.y + 4f) continue;
                    int blocked = SvBlocked(h.point + Vector3.up * 1.5f, 30f, 80f);
                    if (blocked > bestBlocked) { bestBlocked = blocked; street = h; }
                }
            bool ok = bestBlocked >= 0 && bestRoof > float.MinValue;
            Check("gi-2a city: a street between blocks and a roof are found", ok && bestBlocked >= 4 && roof.point.y > street.point.y + 10f,
                  ok ? $"street {street.point} ({bestBlocked} of 16 directions blocked at 30 degrees), roof {roof.point} ({roof.point.y - street.point.y:0} m above it)" : "none");
            if (!ok) yield break;
            var v = SvAt(new[] { (street.point, street.normal), (roof.point, roof.normal) });
            Check("gi-2a city: the street is darker than the roof (visibility at least 0.05 lower)", v[0].V <= v[1].V - 0.05f,
                  $"street {v[0].V:0.00} (open share {v[0].Open:0.00}, tile computed {v[0].Found}), roof {v[1].V:0.00} (open share {v[1].Open:0.00}, tile computed {v[1].Found})");
            // A wall by the street, as it rises.
            RaycastHit wall = default; float near = float.MaxValue;
            var from = street.point + Vector3.up * 1.5f;
            for (int k = 0; k < 16; k++)
            {
                var d = Quaternion.Euler(0, k * 22.5f, 0) * Vector3.forward;
                if (Physics.Raycast(from, d, out var wh, 40f, ~0, QueryTriggerInteraction.Ignore) && Mathf.Abs(wh.normal.y) < 0.3f && wh.distance < near) { near = wh.distance; wall = wh; }
            }
            if (near < 40f)
            {
                var wp = new List<(Vector3, Vector3)>(); var hs = new List<float>();
                foreach (float up in new[] { 0f, 3.5f, 8.5f, 18.5f, 28.5f, 48.5f })
                {
                    var o = wall.point + wall.normal * 1.5f + Vector3.up * up;
                    if (Physics.Raycast(o, -wall.normal, out var hh, 3f, ~0, QueryTriggerInteraction.Ignore) && Mathf.Abs(hh.normal.y) < 0.3f) { wp.Add((hh.point, hh.normal)); hs.Add(hh.point.y - street.point.y); }
                }
                var wv = SvAt(wp);
                Info($"gi-2a city: a wall {near:0.0} m from the street, its visibility as it rises: " +
                     string.Join(", ", wv.Select((x, i) => $"{hs[i]:0} m {x.V:0.00}")));
            }
            else Info("gi-2a city: no wall within 40 m of the street point");
            var cam = Cam();
            yield return SvOldNew(cam, "city");
            yield return SvVisShot(cam, "city");
            // At street level, looking along the longest open run.
            Vector3 along = Vector3.forward; float longest = -1f;
            for (int k = 0; k < 16; k++)
            {
                var d = Quaternion.Euler(0, k * 22.5f, 0) * Vector3.forward;
                float len = Physics.Raycast(from, d, out var hd, 200f, ~0, QueryTriggerInteraction.Ignore) ? hd.distance : 200f;
                if (len > longest) { longest = len; along = d; }
            }
            yield return Pin(street.point + Vector3.up * 1.7f, street.point + along * 40f + Vector3.up * 3f);
            yield return Wait(1f);
            yield return SvOldNew(cam, "city-street");
            yield return SvVisShot(cam, "city-street");
        }

        // ---- 4. under a deck ----

        private IEnumerator SvDeck(Func<Camera> Cam)
        {
            // Hints from the island's scan (the long train bridge by the Fair first); the deck itself is found in the loaded
            // scene: a point on a renderer named *Bridge* 30 m or more across, ground 3 to 25 m under it that isn't water, and
            // the deck still overhead 2 m to each side.
            var hints = new (string Name, Vector3 Min, Vector3 Max)[]
            {
                ("long train bridge (the Fair)", new Vector3(-317, -28, -521), new Vector3(410, 70, -381)),
                ("top road bridge", new Vector3(-74, 38, 187), new Vector3(-13, 43, 256)),
                ("train bridge", new Vector3(-116, 1, 301), new Vector3(-25, 50, 331)),
                ("small bridge", new Vector3(553, 19, -194), new Vector3(614, 44, -154)),
            };
            foreach (var hint in hints)
            {
                var c = 0.5f * (hint.Min + hint.Max);
                // Along its long axis in steps, so the chunks under each part load.
                bool alongX = hint.Max.x - hint.Min.x >= hint.Max.z - hint.Min.z;
                float len = alongX ? hint.Max.x - hint.Min.x : hint.Max.z - hint.Min.z;
                int stops = Mathf.Clamp(Mathf.CeilToInt(len / 150f), 1, 5);
                for (int s = 0; s < stops; s++)
                {
                    float f = (s + 0.5f) / stops;
                    var at = alongX ? new Vector3(Mathf.Lerp(hint.Min.x, hint.Max.x, f), c.y, c.z) : new Vector3(c.x, c.y, Mathf.Lerp(hint.Min.z, hint.Max.z, f));
                    yield return MoveTo(at);
                    yield return Wait(2f);
                    if (!SvFindDeck(at, out var deckY, out var ground, out var name, out var axis)) continue;
                    Info($"gi-2a deck: '{name}' ({hint.Name}): the deck at y {deckY:0.0}, ground {ground.point} ('{ground.collider.name}'), {deckY - ground.point.y:0.0} m under it");
                    yield return MoveTo(ground.point + Vector3.up * 0.3f, ground: false);
                    var eye = ground.point + Vector3.up * 1.7f;
                    yield return Pin(eye, eye + axis * 25f + Vector3.up * 1.5f);
                    yield return SvWaitReady(ground.point, "deck");
                    // Open ground beside the deck for comparison.
                    var side = Vector3.Cross(Vector3.up, axis);
                    (Vector3, Vector3)? open = null;
                    foreach (float off in new[] { 20f, -20f, 30f, -30f, 45f, -45f })
                    {
                        var q = ground.point + side * off;
                        if (SvGround(q.x, q.z, deckY + 30f, 120f, out var oh) && oh.normal.y > 0.8f && SvSkyAbove(oh.point)) { open = (oh.point, oh.normal); break; }
                    }
                    var pts = new List<(Vector3, Vector3)> { (ground.point, ground.normal) };
                    if (open != null) pts.Add(open.Value);
                    var v = SvAt(pts);
                    Check("gi-2a deck: the ground under a bridge deck is covered (visibility under 0.5, open share under 0.5)",
                          v[0].Found && v[0].V < 0.5f && v[0].Open < 0.5f,
                          $"'{name}': under the deck {v[0].V:0.00} (open share {v[0].Open:0.00}, computed {v[0].Found}), " +
                          (open != null ? $"open ground beside it {v[1].V:0.00} at {open.Value.Item1}" : "no open ground found beside it"));
                    var cam = Cam();
                    yield return SvOldNew(cam, "deck");
                    yield return SvVisShot(cam, "deck");
                    yield break;
                }
            }
            Check("gi-2a deck: a bridge deck with ground under it is found", false, "none of the hinted bridges had a deck over dry ground here");
        }

        private static bool SvFindDeck(Vector3 near, out float deckY, out RaycastHit ground, out string name, out Vector3 axis)
        {
            deckY = 0f; ground = default; name = null; axis = Vector3.forward;
            float best = float.MaxValue;
            foreach (var r in UnityEngine.Object.FindObjectsOfType<Renderer>())
            {
                if (!r || !r.enabled || r.name.IndexOf("bridge", StringComparison.OrdinalIgnoreCase) < 0) continue;
                var b = r.bounds;
                if (Mathf.Max(b.size.x, b.size.z) < 30f) continue;
                if (new Vector2(b.center.x - near.x, b.center.z - near.z).magnitude > Mathf.Max(b.extents.x, b.extents.z) + 200f) continue;
                var ax = b.size.x >= b.size.z ? Vector3.right : Vector3.forward;
                for (int i = 1; i < 12; i++)
                    for (int j = 1; j < 12; j++)
                    {
                        float x = Mathf.Lerp(b.min.x, b.max.x, i / 12f), z = Mathf.Lerp(b.min.z, b.max.z, j / 12f);
                        if (new Vector2(x - near.x, z - near.z).magnitude > 160f) continue;
                        if (!Physics.Raycast(new Vector3(x, b.max.y + 5f, z), Vector3.down, out var top, b.size.y + 60f, ~0, QueryTriggerInteraction.Ignore)) continue;
                        if (top.point.y < b.min.y - 1f || SvWaterHit(top)) continue;
                        // The deck overhead 2 m to each side too (not its edge).
                        bool inside = true;
                        foreach (var o in new[] { Vector3.right, Vector3.left, Vector3.forward, Vector3.back })
                        {
                            var q = new Vector3(x, b.max.y + 5f, z) + o * 2f;
                            if (!Physics.Raycast(q, Vector3.down, out var t2, b.size.y + 60f, ~0, QueryTriggerInteraction.Ignore) || Mathf.Abs(t2.point.y - top.point.y) > 1.5f) { inside = false; break; }
                        }
                        if (!inside) continue;
                        if (!SvGround(x, z, top.point.y - 0.4f, 40f, out var g) || g.normal.y < 0.7f) continue;
                        float depth = top.point.y - g.point.y;
                        if (depth < 3f || depth > 25f) continue;
                        float score = Mathf.Abs(depth - 8f) + 0.01f * new Vector2(x - near.x, z - near.z).magnitude;
                        if (score < best) { best = score; deckY = top.point.y; ground = g; name = r.name; axis = ax; }
                    }
            }
            return name != null;
        }

        // ---- 6, 7. costs ----

        private bool SvReadersOn(Camera cam) => (bool)_svOcc.GetType().GetMethod("MapOf", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Invoke(_svOcc, new object[] { cam, null, null });

        private IEnumerator SvCosts(Spot village, Func<Camera> Cam)
        {
            yield return MoveTo(village.Stand);
            yield return Pin(village.Eye, village.Look);
            // The lamps' leak guard keeps the full field too (LampShadows: while the linear, physical path runs), so it's off here
            // for the costs to be the GI's alone (run gi2a-a: "something else keeps the full field").
            var lampSh = ModField("_lampShadows");
            var guardF = lampSh?.GetType().GetField("Guard");
            object guardWas = guardF?.GetValue(lampSh);
            if (guardF != null) { guardF.SetValue(lampSh, false); _restore.Add(() => guardF.SetValue(lampSh, guardWas)); }
            yield return SvWaitReady(village.Stand, "costs");
            yield return Wait(2f);   // the field lets its fine tiles go
            var cam = Cam();
            // Snow lies everywhere on 1.2 (Christmas), so the fresh snow keeps the whole field there in clear weather (run gi2a-b):
            // the readers are on then, and that's right. They're on wrongly only if something other than the weather asks.
            string keepers = (string)_svOcc.GetType().GetMethod("KeepersOf").Invoke(_svOcc, new object[] { cam });
            var wrong = keepers.Split(new[] { ", " }, StringSplitOptions.RemoveEmptyEntries)
                .Where(k => k.EndsWith(" full") && !new[] { "SnowFeature", "WetnessFeature", "PrecipFeature", "AccumulationFeature" }.Any(k.StartsWith)).ToList();
            Check("gi-2a costs: the weather's readers stay off while only the GI keeps the field, unless the weather's own readers ask (clear weather, the lamp guard off)",
                  !SvReadersOn(cam) || wrong.Count == 0, $"readers {(SvReadersOn(cam) ? "on" : "off")}; asking: {keepers}");

            // 6. The compose's buffer (GTAO and the linear compose) with the visibility on and off.
            const string pass = "GraphicsOverhaul GTAO";
            GpuResult on = null, off = null, on2 = null;
            yield return GpuProfile("gi-2a village, sky visibility on", r => on = r, 120);
            SvSet("Enabled", false);
            yield return Wait(0.5f);
            yield return GpuProfile("gi-2a village, sky visibility off", r => off = r, 120);
            SvSet("Enabled", true);
            yield return Wait(0.5f);
            yield return GpuProfile("gi-2a village, sky visibility on again", r => on2 = r, 120);
            if (on != null && off != null && on2 != null && on.Frames > 0 && off.Frames > 0)
            {
                double a = Math.Min(on.Of(pass), on2.Of(pass)), b = off.Of(pass);
                double px = (double)cam.pixelWidth * cam.pixelHeight, scale = 3440.0 * 1440.0 / px;
                double delta = a - b;
                Check("gi-2a costs: the compose's extra GPU time for the visibility (scaled to 3440x1440, under 1 ms)", delta * scale < 1.0,
                      $"the AO and compose buffer {b:0.000} ms off, {on.Of(pass):0.000} / {on2.Of(pass):0.000} ms on at {cam.pixelWidth}x{cam.pixelHeight}: " +
                      $"{delta:+0.000;-0.000} ms, about {delta * scale:+0.00;-0.00} ms at 3440x1440; the GPU {on.GpuMs:0.00} ms of a {on.FrameMs:0.00} ms frame");
            }
            else Info("gi-2a costs: the GPU profile didn't run (no D3D11 timer)");

            // The fine tops at buildings' edges (SkyVisibility.Fine): the compose and the screen-space GI read them where a 2 x 2
            // read straddles a step. The village's view, with them off then on; the whole frame's GPU time too (the SSGI's pass
            // reads the visibility as well).
            GpuResult fOff = null, fOn = null;
            SvSet("Fine", false);
            yield return Wait(0.5f);
            yield return GpuProfile("gi-2a village, fine tops off", r => fOff = r, 120);
            SvSet("Fine", true);
            yield return Wait(0.5f);
            yield return GpuProfile("gi-2a village, fine tops on", r => fOn = r, 120);
            if (fOn != null && fOff != null && fOn.Frames > 0 && fOff.Frames > 0)
            {
                double px = (double)cam.pixelWidth * cam.pixelHeight, scale = 3440.0 * 1440.0 / px;
                double dPass = fOn.Of(pass) - fOff.Of(pass), dFrame = fOn.GpuMs - fOff.GpuMs;
                Check("gi-2a costs: the fine tops' extra GPU time in the compose (scaled to 3440x1440, under 0.3 ms)", dPass * scale < 0.3,
                      $"the AO and compose buffer {fOff.Of(pass):0.000} ms off, {fOn.Of(pass):0.000} ms on at {cam.pixelWidth}x{cam.pixelHeight}: {dPass:+0.000;-0.000} ms, " +
                      $"about {dPass * scale:+0.00;-0.00} ms at 3440x1440; the whole GPU frame {fOff.GpuMs:0.00} -> {fOn.GpuMs:0.00} ms ({dFrame:+0.00;-0.00}) of a {fOn.FrameMs:0.00} ms frame");
            }

            // One tile's march, stamped on its own (begin, stamp, the march, stamp, end), 40 frames, a different tile each.
            var march = new List<double>();
            if (_gpuReady)
            {
                int m0 = GpuMarker(), m1 = GpuMarker();
                var cb = new CommandBuffer { name = "GO gi-2a march timing" };
                int w0; lock (D3DTimer.Lock) w0 = D3DTimer.Written;
                try
                {
                    for (int i = 0; i < 40; i++)
                    {
                        cb.Clear();
                        cb.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpFrameBeginAuto, 0, 0), IntPtr.Zero);
                        cb.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpStampAuto, 0, m0), IntPtr.Zero);
                        bool rec = (bool)_sv.GetType().GetMethod("RecordOne").Invoke(_sv, new object[] { cb });
                        cb.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpStampAuto, 0, m1), IntPtr.Zero);
                        cb.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpFrameEndAuto, 0, 0), IntPtr.Zero);
                        if (rec) Graphics.ExecuteCommandBuffer(cb);
                        yield return null;
                    }
                    yield return Frames(D3DTimer.Slots + 3);
                    lock (D3DTimer.Lock)
                    {
                        int w1 = D3DTimer.Written;
                        for (int r = Math.Max(w0, w1 - D3DTimer.Rows + 1); r < w1; r++)
                        {
                            int row = r % D3DTimer.Rows;
                            double freq = D3DTimer.Results[row, 0];
                            ulong t0 = D3DTimer.Results[row, m0 + 1], t1 = D3DTimer.Results[row, m1 + 1];
                            if (freq > 0 && t0 > 0 && t1 > t0) march.Add((t1 - t0) / freq * 1000.0);
                        }
                    }
                }
                finally { cb.Release(); _gpuNext = 0; }
            }
            march.Sort();
            double marchMed = march.Count > 0 ? march[march.Count / 2] : double.NaN;
            Check("gi-2a costs: one tile's march on the GPU (median under 1 ms; runs once per coarse tile drawn and for its neighbours)",
                  march.Count >= 10 && marchMed < 1.0,
                  march.Count > 0 ? $"median {marchMed:0.000} ms, worst {march[march.Count - 1]:0.000} ms over {march.Count} tiles" : "no stamps read");

            // 7. The main thread: the field's update (coarse tiles only) and this one's, still, flying and with every coarse tile redrawn.
            var occMs = new List<double>(); var svMs = new List<double>();
            int draws0 = (int)_svOcc.GetType().GetProperty("CoarseDrawn").GetValue(_svOcc), comp0 = SvGet<int>("Computed");
            IEnumerator Sample(float secs, Action<float> step)
            {
                occMs.Clear(); svMs.Clear();
                draws0 = (int)_svOcc.GetType().GetProperty("CoarseDrawn").GetValue(_svOcc); comp0 = SvGet<int>("Computed");
                for (float t = 0f; t < secs; t += Time.unscaledDeltaTime)
                {
                    step?.Invoke(t / secs);
                    yield return null;
                    occMs.Add((double)_svOcc.GetType().GetProperty("LastUpdateMs").GetValue(_svOcc));
                    svMs.Add(SvGet<double>("LastUpdateMs"));
                }
            }
            string Counts() => $"{(int)_svOcc.GetType().GetProperty("CoarseDrawn").GetValue(_svOcc) - draws0} coarse tiles drawn, {SvGet<int>("Computed") - comp0} marches";

            _svOcc.GetType().GetMethod("ResetCosts").Invoke(_svOcc, null);
            yield return Sample(10f, null);
            string still = $"field {Stats(occMs)}; sky visibility {Stats(svMs)}; {Counts()}";
            double occStill = occMs.Average(), svStillWorst = svMs.Max(), occWorst = occMs.Max();
            Info($"gi-2a costs: main thread, still at the village: {still}");

            // Flying the pinned camera from the village to the city at about 45 m/s, 80 m up: new coarse tiles all the way.
            var city = IslandSpots.First(s => s.Name == "city");
            Vector3 a0 = village.Eye + Vector3.up * 50f, a1 = city.Eye + Vector3.up * 20f;
            float flySecs = Mathf.Max(8f, Vector3.Distance(a0, a1) / 45f);
            yield return Pin(a0, a1);
            yield return Sample(flySecs, f =>
            {
                if (!_focusGo) return;
                var p = Vector3.Lerp(a0, a1, f);
                _focusGo.transform.SetPositionAndRotation(p, Quaternion.LookRotation(a1 - a0 + Vector3.down * 20f, Vector3.up));
            });
            string moving = $"field {Stats(occMs)}; sky visibility {Stats(svMs)}; {Counts()}";
            double svMoveMean = svMs.Average(), svMoveWorst = svMs.Max(), occMoveMean = occMs.Average();
            occWorst = Math.Max(occWorst, occMs.Max());
            Info($"gi-2a costs: main thread, flying {Vector3.Distance(a0, a1):0} m in {flySecs:0.0} s: {moving}");

            // Every coarse tile redrawn (as after a big load): each draw queues its neighbours' marches.
            yield return Pin(city.Eye, city.Look);
            _svOcc.GetType().GetMethod("RedrawCoarse").Invoke(_svOcc, null);
            yield return Sample(10f, null);
            string churn = $"field {Stats(occMs)}; sky visibility {Stats(svMs)}; {Counts()}";
            occWorst = Math.Max(occWorst, occMs.Max());
            Info($"gi-2a costs: main thread, every coarse tile redrawn at the city: {churn}");
            Info($"gi-2a costs: where the field's time went over the three: {_svOcc.GetType().GetMethod("CostReport").Invoke(_svOcc, null)}");

            // The field's budgets (Occlusion.cs: tiles drawn in pieces, FrameBudgetMs a frame): whoever asks (the snow on 1.2).
            Check("gi-2a costs: the field's main-thread time, whoever asks (mean under 0.3 ms still, under 0.6 ms flying; no frame over 1.2 ms)",
                  occStill < 0.3 && occMoveMean < 0.6 && occWorst <= 1.2, $"asking: {keepers}; still: {still}; flying: {moving}; redrawn: {churn}");
            Check("gi-2a costs: the sky visibility's own main-thread time (mean under 0.3 ms, worst under 3 ms)",
                  svMoveMean < 0.3 && Math.Max(svMoveWorst, svStillWorst) < 3.0, $"still worst {svStillWorst:0.00} ms; flying mean {svMoveMean:0.00} ms, worst {svMoveWorst:0.00} ms");

            // 7b. The fine tops' main-thread cost when nothing else keeps the fine tiles (clear weather with no snow lying and
            // the wet ground dry: the accumulation and the weather ask for nothing). Every full asker taken off for it, the sky
            // visibility's own ask (near, no dynamic layer) against coarse only, still and flying.
            var keepMaps = (System.Collections.IList)_svOcc.GetType().GetField("KeepMaps").GetValue(_svOcc);
            var saved = keepMaps.Cast<object>().ToList();
            Action putBack = () => { keepMaps.Clear(); foreach (var k in saved) keepMaps.Add(k); };
            _restore.Add(putBack);
            keepMaps.Clear();
            var res = new Dictionary<bool, (double Still, double Fly, double Worst, string Text)>();
            foreach (bool fine in new[] { false, true })
            {
                SvSet("Fine", fine);
                yield return Pin(village.Eye, village.Look);
                yield return Wait(4f);   // the field lets go of what it no longer keeps, and draws what it now does
                string asking = (string)_svOcc.GetType().GetMethod("KeepersOf").Invoke(_svOcc, new object[] { Cam() });
                _svOcc.GetType().GetMethod("ResetCosts").Invoke(_svOcc, null);
                yield return Sample(10f, null);
                double st = occMs.Average(), wst = occMs.Max();
                string stillTxt = $"field {Stats(occMs)}";
                yield return Pin(a0, a1);
                yield return Sample(flySecs, f =>
                {
                    if (!_focusGo) return;
                    var p = Vector3.Lerp(a0, a1, f);
                    _focusGo.transform.SetPositionAndRotation(p, Quaternion.LookRotation(a1 - a0 + Vector3.down * 20f, Vector3.up));
                });
                double fl = occMs.Average(); wst = Math.Max(wst, occMs.Max());
                res[fine] = (st, fl, wst, $"asking: {asking}; still {stillTxt}; flying field {Stats(occMs)}, {Counts()}");
                Info($"gi-2a costs: nothing else keeping the field, fine tops {(fine ? "on" : "off")}: {res[fine].Text}");
            }
            putBack();
            SvSet("Fine", true);
            var on1 = res[true]; var off1 = res[false];
            Check("gi-2a costs: with nothing else keeping the field, the fine tops' asks stay in the field's budget (mean under 0.3 ms still, under 0.6 ms flying; no frame over 1.2 ms)",
                  on1.Still < 0.3 && on1.Fly < 0.6 && on1.Worst <= 1.2,
                  $"fine on: still mean {on1.Still:0.00} ms, flying mean {on1.Fly:0.00} ms, worst {on1.Worst:0.00} ms; coarse only: still mean {off1.Still:0.00} ms, flying mean {off1.Fly:0.00} ms, worst {off1.Worst:0.00} ms");
        }
    }
}
