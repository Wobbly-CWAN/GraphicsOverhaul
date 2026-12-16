// Graphics Overhaul self-test, mode wx-refl: the wet road's reflections (Wetness.cs, Wet.shader passes 10 to 17, WetSsr.cginc;
// the owner, 2026-12-16: "Are you planning to fix these bad reflections?", a night street whose lamp streaks were built of
// rows of dots and chevrons). At night, on a street with a lit lamp post, the camera 1 m up and still, the ground forced wet
// with standing water over nearly all of the flat ground and the rain's rings in it, time stopped (the rings hold still),
// the reflections at Ultra: off, the old path (Wetness.SsrOld: the jittered march and the streak of sparse taps) and the new.
//   1. smoothness: in the reflection region (traced, confidence over 1/2) the high-frequency energy (mean |Laplacian| over
//      mean luminance) of the reflection the path made, new at most half the old's (the frames' reflection layer reported);
//   2. stability: over 30 still frames the per-pixel standard deviation of the frame in that region under 2% of its mean
//      (and the history in use); the same with time running (the rings moving) reported;
//   3. the lamp mirrored: the mirror point's box (95th percentile) up 0.03 or more over the reflections off (wx-wet's check,
//      which saw no change: its spot had the mirror point behind a fence at the screen's edge);
//   4. the streak's shape: the lamp's reflection at least twice as tall as wide (half-maximum widths, in the HDR reflection);
//   5. shots wxrefl-street-off, -old, -new (full size);
//   6. the GPU time of the reflections per quality (Off to Ultra, and the old path at Ultra).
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
        private IEnumerator WxRefl()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var clouds = ModField("_clouds");
            _precip = ModField("_precip");
            var wet = ModField("_wet");
            var refl = ModConfig("Weather", "WetReflections");
            bool loaded = clouds != null && _precip != null && wet != null && refl != null && UnitySingleton<WeatherSystem>.InstanceExists;
            Check("wx-refl: the mod is loaded with its wetness, its reflections' setting, precipitation and a weather system", loaded);
            if (!loaded) yield break;
            var W = wet.GetType();
            var oldF = W.GetField("SsrOld");
            if (oldF == null) { Check("wx-refl: the mod has the old reflections' switch (Wetness.SsrOld)", false); yield break; }
            var hide = _precip.GetType().GetField("HideDrops");
            var ws = UnitySingleton<WeatherSystem>.Instance;
            var all = ws.GetAllWeatherData() ?? new WeatherData[0];
            int was = Array.IndexOf(all, ws.GetCurrentWeatherData());
            string reflWas = refl.GetSerializedValue();
            float ts0 = Time.timeScale;
            _restore.Add(() =>
            {
                Time.timeScale = ts0;
                W.GetField("ForceLevel").SetValue(wet, -1f);
                W.GetField("ForceCover").SetValue(wet, -1f);
                W.GetField("ForceRain").SetValue(wet, -1f);
                oldF.SetValue(wet, false);
                hide.SetValue(_precip, false);
                refl.SetSerializedValue(reflWas);
                Force(clouds, null);
                if (was >= 0 && UnitySingleton<WeatherSystem>.InstanceExists) UnitySingleton<WeatherSystem>.Instance.ServerSetWeatherByIndex(was, true);
            });
            Camera Cam() => ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            int clear = Array.FindIndex(all, w => w?.data != null && w.data.fogEndDistance > 1000f && w.data.rainState == WeatherIntensity.None);
            if (clear >= 0) ws.ServerSetWeatherByIndex(clear, true);
            Force(clouds, null);
            clouds.GetType().GetMethod("Snap")?.Invoke(clouds, null);
            hide.SetValue(_precip, true);

            var view = IslandSpots[0];
            yield return MoveTo(view.Stand);
            yield return SetTimeAndWait(260f);
            yield return Wait(4f);   // the lamps fade in over 1 s
            var cam = Cam();
            if (!FindLampStreet(1f, new[] { 35f, 28f, 45f, 22f }, cam ? cam.fieldOfView : 60f, out var eye, out var head, out var foot, out var mirror, out var look))
            {
                Skip("wx-refl: the wet street's reflections", "no lit lamp post with a flat open view near the village");
                yield break;
            }
            yield return Pin(eye, look);
            cam = Cam();
            var sp = cam ? cam.WorldToScreenPoint(mirror) : Vector3.zero;
            int sw = Screen.width, sh = Screen.height;
            bool inView = cam && sp.z > 0f && sp.x > 0.05f * sw && sp.x < 0.95f * sw && sp.y > 0.05f * sh && sp.y < 0.95f * sh;
            Info($"wx-refl street: the lamp's head {head}, the ground under it {foot}, the eye {eye} ({(eye - foot).magnitude:0.0} m away), " +
                 $"the head's mirror point {mirror} at screen ({sp.x:0},{sp.y:0}) of {sw}x{sh}, in view {inView}");
            if (!inView) { Skip("wx-refl: the wet street's reflections", "the mirror point is out of view"); yield break; }

            W.GetField("ForceLevel").SetValue(wet, 1f);
            W.GetField("ForceCover").SetValue(wet, 0.97f);
            W.GetField("ForceRain").SetValue(wet, 1f);
            void State(string s)
            {
                oldF.SetValue(wet, s == "old");
                refl.SetSerializedValue(s == "off" ? "Off" : "Ultra");
            }
            IEnumerator Settle(int frames) { for (int i = 0; i < frames; i++) yield return null; }
            Time.timeScale = 0f;
            yield return Settle(10);

            string[] states = { "off", "old", "new" };
            var frame = new Dictionary<string, float[]>();
            var buf = new Dictionary<string, Color[]>();
            int bw = 0, bh = 0;
            foreach (var s in states)
            {
                State(s);
                yield return Settle(45);   // the new path's history converges (0.85^45: under 0.1%)
                yield return G13Grab();
                frame[s] = G13Lum(_g13Grab);
                if (s != "off")
                {
                    var rt = W.GetMethod("ReflectionOf").Invoke(wet, new object[] { Cam() }) as RenderTexture;
                    buf[s] = ReflReadHdr(rt, out bw, out bh);
                }
                yield return Shot($"wxrefl-street-{s}");
            }
            bool histOn = (bool)W.GetMethod("ReflectionHistoryOn").Invoke(wet, new object[] { Cam() });
            int gw = _g13Grab ? _g13Grab.width : 0, gh = _g13Grab ? _g13Grab.height : 0;
            if (buf["new"] == null || buf["old"] == null || frame["off"] == null || bw != gw || bh != gh)
            {
                Check("wx-refl: the reflections can be read back at the screen's size (Ultra: full size)", false,
                      $"new {(buf["new"] != null)}, old {(buf["old"] != null)}, buffer {bw}x{bh}, screen {gw}x{gh}");
                yield break;
            }
            // Which way the buffer's rows run against the screen's (from the bottom): the traced texels, wet ground, lie mostly
            // in the lower half.
            int low = 0, high = 0;
            for (int i = 0; i < buf["new"].Length; i++)
                if (buf["new"][i].a >= 0f) { if (i / bw < bh / 2) low++; else high++; }
            bool flip = high > low;
            Color B(string s, int x, int y) => buf[s][(flip ? bh - 1 - y : y) * bw + x];
            Info($"wx-refl: the buffer's traced texels {low + high} ({low} in the lower half, {high} upper): rows {(flip ? "flipped" : "as the screen's")}");

            // The region: traced, confidence over 1/2 (the new path's), with its four neighbours in it.
            var region = new bool[gw * gh];
            int nRegion = 0;
            for (int y = 1; y < gh - 1; y++)
                for (int x = 1; x < gw - 1; x++)
                    if (B("new", x, y).a > 0.5f && B("new", x - 1, y).a > 0.5f && B("new", x + 1, y).a > 0.5f && B("new", x, y - 1).a > 0.5f && B("new", x, y + 1).a > 0.5f)
                    { region[y * gw + x] = true; nRegion++; }
            Info($"wx-refl: the reflection region (confidence over 1/2) {nRegion} pixels, {(float)nRegion / (gw * gh):P1} of the view; history in use {histOn}");
            Check("wx-refl: the region holds 0.5% of the view or more", nRegion > gw * gh / 200, $"{nRegion} pixels");
            Check("wx-refl: still, the new reflections' history is in use", histOn);

            // (1) Smoothness: the reflection buffers (luminance, tone-mapped L / (1 + L) as the eye gets it, and raw), and the
            // frames' reflection layer (the frame less the one with the reflections off).
            float Lum(Color c) => 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;
            float Hf(Func<int, int, float> L, bool abs)
            {
                double lap = 0, sum = 0;
                for (int y = 1; y < gh - 1; y++)
                    for (int x = 1; x < gw - 1; x++)
                    {
                        if (!region[y * gw + x]) continue;
                        float c = L(x, y);
                        lap += Mathf.Abs(4f * c - L(x - 1, y) - L(x + 1, y) - L(x, y - 1) - L(x, y + 1));
                        sum += abs ? Mathf.Abs(c) : c;
                    }
                return sum > 1e-6 ? (float)(lap / sum) : -1f;
            }
            float hfNew = Hf((x, y) => { float l = Mathf.Max(0f, Lum(B("new", x, y))); return l / (1f + l); }, false);
            float hfOld = Hf((x, y) => { float l = Mathf.Max(0f, Lum(B("old", x, y))); return l / (1f + l); }, false);
            float hfNewRaw = Hf((x, y) => Mathf.Max(0f, Lum(B("new", x, y))), false);
            float hfOldRaw = Hf((x, y) => Mathf.Max(0f, Lum(B("old", x, y))), false);
            float[] fOff = frame["off"], fOld = frame["old"], fNew = frame["new"];
            float hfLayerNew = Hf((x, y) => fNew[y * gw + x] - fOff[y * gw + x], true);
            float hfLayerOld = Hf((x, y) => fOld[y * gw + x] - fOff[y * gw + x], true);
            float hfFrameNew = Hf((x, y) => fNew[y * gw + x], false), hfFrameOld = Hf((x, y) => fOld[y * gw + x], false);
            Info($"wx-refl smoothness (mean |Laplacian| / mean, the region): the reflection, tone-mapped, new {hfNew:0.0000}, old {hfOld:0.0000} " +
                 $"(x{(hfOld > 0 ? hfNew / hfOld : float.NaN):0.00}); raw HDR new {hfNewRaw:0.0000}, old {hfOldRaw:0.0000}; " +
                 $"the frames' reflection layer new {hfLayerNew:0.0000}, old {hfLayerOld:0.0000}; the frames new {hfFrameNew:0.0000}, old {hfFrameOld:0.0000}");
            Check("wx-refl: the reflection is smooth (its high-frequency energy in the region at most half the old path's)",
                  hfNew >= 0f && hfOld > 0f && hfNew <= 0.5f * hfOld, $"{hfNew:0.0000} against {hfOld:0.0000}");

            // (3) The lamp mirrored: wx-wet's box round the mirror point, longer toward the camera (down the screen).
            int bx = Mathf.Max(6, gh / 60);
            var boxOff = WetBox(fOff, gw, gh, (int)sp.x - bx, (int)sp.x + bx, (int)sp.y - 5 * bx, (int)sp.y + bx);
            var boxOld = WetBox(fOld, gw, gh, (int)sp.x - bx, (int)sp.x + bx, (int)sp.y - 5 * bx, (int)sp.y + bx);
            var boxNew = WetBox(fNew, gw, gh, (int)sp.x - bx, (int)sp.x + bx, (int)sp.y - 5 * bx, (int)sp.y + bx);
            Info($"wx-refl lamp mirror box mean/p95: off {boxOff.Mean:0.###}/{boxOff.P95:0.###}, old {boxOld.Mean:0.###}/{boxOld.P95:0.###}, new {boxNew.Mean:0.###}/{boxNew.P95:0.###}");
            Check("wx-refl: the reflections show the lamp in the wet road (its mirror point's box, 95th percentile, up 0.03 or more)",
                  boxNew.P95 - boxOff.P95 >= 0.03f, $"{boxOff.P95:0.###} to {boxNew.P95:0.###} (old {boxOld.P95:0.###})");

            // (4) The streak's shape: the brightest reflection near the mirror point (a box reaching further down the screen,
            // toward the camera), its half-maximum widths down the column and along the row.
            (float Peak, int X, int Y, int V, int H) Streak(string s)
            {
                int x0 = Mathf.Max(1, (int)sp.x - gw / 30), x1 = Mathf.Min(gw - 2, (int)sp.x + gw / 30);
                int y0 = Mathf.Max(1, (int)sp.y - gh / 6), y1 = Mathf.Min(gh - 2, (int)sp.y + gh / 20);
                float best = -1f; int px = 0, py = 0;
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        var c = B(s, x, y);
                        if (c.a < 0f) continue;
                        float l = Lum(c);
                        if (l > best) { best = l; px = x; py = y; }
                    }
                if (best <= 0f) return (0f, 0, 0, 0, 0);
                float half = 0.5f * best;
                bool Above(int x, int y) { var c = B(s, x, y); return c.a >= 0f && Lum(c) >= half; }
                int a = py, b = py;
                while (a > 0 && Above(px, a - 1)) a--;
                while (b < gh - 1 && Above(px, b + 1)) b++;
                int l0 = px, r0 = px;
                while (l0 > 0 && Above(l0 - 1, py)) l0--;
                while (r0 < gw - 1 && Above(r0 + 1, py)) r0++;
                return (best, px, py, b - a + 1, r0 - l0 + 1);
            }
            var stNew = Streak("new");
            var stOld = Streak("old");
            float aspect = stNew.H > 0 ? (float)stNew.V / stNew.H : 0f;
            Info($"wx-refl streak: new peak {stNew.Peak:0.##} at ({stNew.X},{stNew.Y}), half-maximum {stNew.V} px tall, {stNew.H} px wide (x{aspect:0.0}); " +
                 $"old peak {stOld.Peak:0.##} at ({stOld.X},{stOld.Y}), {stOld.V} by {stOld.H} px");
            Check("wx-refl: the lamp's reflection is a vertical streak (at least twice as tall as wide at half maximum)", aspect >= 2f,
                  $"{stNew.V} by {stNew.H} px");

            // (2) Stability: 30 consecutive still frames, the per-pixel standard deviation in the region against its mean; new,
            // then old, then new with time running (the rings moving: reported). Running sums over the region's pixels only.
            var at = new List<int>(nRegion);
            for (int i = 0; i < region.Length; i++) if (region[i]) at.Add(i);
            IEnumerator Series(Action<float> done)
            {
                var s1 = new double[at.Count];
                var s2 = new double[at.Count];
                int m = 0;
                for (int f = 0; f < 30; f++)
                {
                    yield return G13Grab();   // one a frame (at its end)
                    var L = G13Lum(_g13Grab);
                    if (L == null || L.Length != gw * gh) continue;
                    for (int k = 0; k < at.Count; k++) { double v = L[at[k]]; s1[k] += v; s2[k] += v * v; }
                    m++;
                }
                double sd = 0, mean = 0;
                for (int k = 0; k < at.Count && m >= 2; k++)
                {
                    double mu = s1[k] / m;
                    sd += Math.Sqrt(Math.Max(0.0, s2[k] / m - mu * mu));
                    mean += mu;
                }
                done(m >= 2 && mean > 1e-9 ? (float)(sd / mean) : -1f);
            }
            float stdNew = -1f, stdOld = -1f, stdNewRun = -1f;
            State("new"); yield return Settle(45);
            yield return Series(v => stdNew = v);
            State("old"); yield return Settle(10);
            yield return Series(v => stdOld = v);
            State("new"); yield return Settle(45);
            Time.timeScale = 1f;
            yield return Series(v => stdNewRun = v);
            Time.timeScale = 0f;
            Info($"wx-refl stability (30 frames, the region's mean per-pixel sd over its mean): still new {stdNew:P2}, old {stdOld:P2}; time running (the rings moving) new {stdNewRun:P2}");
            Check("wx-refl: still, the reflections hold steady (per-pixel sd under 2% of the mean over 30 frames)", stdNew >= 0f && stdNew < 0.02f, $"{stdNew:P2}");

            // (6) The GPU time of the reflections per quality, and the old path at Ultra.
            Time.timeScale = 1f;
            var gpu = new Dictionary<string, GpuResult>();
            foreach (var q in new[] { "Off", "Low", "Medium", "High", "Ultra" })
            {
                oldF.SetValue(wet, false);
                refl.SetSerializedValue(q);
                yield return Settle(20);
                yield return GpuProfile($"wx-refl {q}", r => gpu[q] = r);
            }
            oldF.SetValue(wet, true);
            refl.SetSerializedValue("Ultra");
            yield return Settle(20);
            yield return GpuProfile("wx-refl Ultra old", r => gpu["Ultra old"] = r);
            oldF.SetValue(wet, false);
            if (!_gpuReady || gpu.Values.Any(r => r == null || r.Frames == 0))
                Skip("wx-refl: the reflections' GPU time", $"the D3D11 timer: {D3DTimer.Error ?? "no frames"}");
            else
            {
                const string pass = "GraphicsOverhaul wet reflections";
                Info($"wx-refl GPU time of the reflections at {sw}x{sh}: " + string.Join(", ", gpu.Select(kv => $"{kv.Key} {kv.Value.Of(pass):0.000} ms")) +
                     $"; GPU total at Ultra {gpu["Ultra"].GpuMs:0.00} ms, frame {gpu["Ultra"].FrameMs:0.00} ms");
                // The owner's budget: about 1.5 ms at 3440x1440 on a 3060 Ti; scaled by the pixels here.
                float budget = 1.5f * sw * sh / (3440f * 1440f);
                Check($"wx-refl: the reflections at Ultra cost at most {budget:0.00} ms of GPU (1.5 ms at 3440x1440, by the pixels)",
                      gpu["Ultra"].Of(pass) <= budget, $"{gpu["Ultra"].Of(pass):0.000} ms");
            }
            Time.timeScale = ts0;
            Unpin();
        }

        /// <summary>A render texture's texels as floats (HDR kept), row 0 the texture's first.</summary>
        private static Color[] ReflReadHdr(RenderTexture rt, out int w, out int h)
        {
            w = h = 0;
            if (!rt) return null;
            var was = RenderTexture.active;
            RenderTexture.active = rt;
            var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGBAFloat, false, true);
            tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            RenderTexture.active = was;
            var px = tex.GetPixels();
            UnityEngine.Object.Destroy(tex);
            w = rt.width;
            h = rt.height;
            return px;
        }
    }
}
