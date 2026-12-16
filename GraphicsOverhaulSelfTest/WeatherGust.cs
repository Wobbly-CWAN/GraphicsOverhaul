// Graphics Overhaul self-test, mode wx-gust: the wind's sound follows the wind you see (F14; the owner: "Wind sound should
// match in-game wind", then "i mean wind sound should match visuals :)"). The mod has no wind loop of its own: the gust
// layer drives the volume of its rain and snow loops (Weather.cs, GustVolume from WeatherState.Gust), and the drops blow with
// the same gusts (Precip.cs: the surface wind x the gust, x the swirl's bursts in snow). In the storm (a blizzard in a winter
// build), outdoors, 60 s sampled every frame: the drops' wind as drawn, the loop's volume as set and as FMOD plays it (its
// final volume, and its output metered), the clouds' wind aloft. The played volume must follow the drops' wind (Pearson r
// 0.8 or more at its best lag) and not lag it by more than half a second.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private IEnumerator WxGust()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var clouds = ModField("_clouds");
            _precip = ModField("_precip");
            var state = ModField("_state");
            var wx = WxFeature();
            var sounds = ModConfig("Weather", "SoundsFollowSky");
            var ownF = wx?.GetType().GetField("_own", BindingFlags.NonPublic | BindingFlags.Instance);
            bool loaded = clouds != null && _precip != null && state != null && wx != null && sounds != null && ownF != null && UnitySingleton<WeatherSystem>.InstanceExists;
            Check("wx-gust: the mod is loaded with its weather sounds, the weather state and the drops", loaded);
            if (!loaded) yield break;
            var ws = UnitySingleton<WeatherSystem>.Instance;
            var all = ws.GetAllWeatherData() ?? new WeatherData[0];
            int was = Array.IndexOf(all, ws.GetCurrentWeatherData());
            string soundsWas = sounds.GetSerializedValue();
            _restore.Add(() =>
            {
                sounds.SetSerializedValue(soundsWas);
                Force(clouds, null);
                if (was >= 0 && UnitySingleton<WeatherSystem>.InstanceExists) UnitySingleton<WeatherSystem>.Instance.ServerSetWeatherByIndex(was, true);
            });
            sounds.SetSerializedValue("true");
            int storm = Array.FindIndex(all, w => w?.data != null && w.data.bIsStorm);
            if (storm < 0) { Check("wx-gust: a storm weather exists", false); yield break; }
            bool winter = ws.GetDefaultRainingType() == WeatherRainingType.Snow;
            yield return MoveTo(IslandSpots[1].Stand);
            yield return Pin(IslandSpots[1].Eye, IslandSpots[1].Look);
            yield return SetTimeAndWait(90f);
            ws.ServerSetWeatherByIndex(storm, true);
            clouds.GetType().GetMethod("Snap")?.Invoke(clouds, null);
            state.GetType().GetMethod("Snap")?.Invoke(state, null);
            var ST = state.GetType();
            float Sf(string n) => (float)ST.GetProperty(n).GetValue(state);
            Camera Cam() => G1Cam();
            var o = new Outcome();
            yield return Until(() => WxGet<bool>("Gating") && Mathf.Max(WxGet<float>("RainLoop"), WxGet<float>("SnowLoop")) > 0.05f && Sf("Storm") > 0.9f, 120f, o);
            Info($"wx-gust: {(winter ? "blizzard" : "rain storm")} '{WeatherName(all[storm])}': gating {WxGet<bool>("Gating")}, rain loop {WxGet<float>("RainLoop"):0.###}, " +
                 $"snow loop {WxGet<float>("SnowLoop"):0.###}, storm {Sf("Storm"):0.##}, {PrecipText(Cam())}; playing: {WxPlaying()}");
            Check("wx-gust: in the storm, outdoors, the mod's loop plays", o.Ok, $"after {o.Seconds:0} s");
            if (!o.Ok) yield break;
            yield return Shot("wxg-storm");
            int li = WxGet<float>("RainLoop") >= WxGet<float>("SnowLoop") ? 0 : 1;
            string loopName = li == 0 ? "RainLoop" : "SnowLoop";

            // 60 s, every frame. The played volume: the instance's final volume (after FMOD's own automation) and its output
            // metered (RMS, the loudest channel) from its channel group's head DSP once FMOD has made it.
            var t = new List<float>(); var wind = new List<float>(); var gust = new List<float>(); var burst = new List<float>(); var aloft = new List<float>();
            var set = new List<float>(); var fin = new List<float>(); var rms = new List<float>();
            FMOD.DSP meter = default; bool metered = false;
            float t0 = Time.unscaledTime;
            while (Time.unscaledTime - t0 < 60f)
            {
                yield return null;
                var own = (FMOD.Studio.EventInstance[])ownF.GetValue(wx);
                var inst = own != null && own.Length > li ? own[li] : default;
                if (!inst.isValid()) continue;
                if (!metered && inst.getChannelGroup(out var cg) == FMOD.RESULT.OK && cg.getDSP(FMOD.CHANNELCONTROL_DSP_INDEX.HEAD, out meter) == FMOD.RESULT.OK)
                { meter.setMeteringEnabled(false, true); metered = true; }
                inst.getVolume(out float v, out float fv);
                float r = -1f;
                if (metered && meter.getMeteringInfo(IntPtr.Zero, out var mi) == FMOD.RESULT.OK && mi.rmslevel != null)
                    for (int c = 0; c < Mathf.Min(mi.numchannels, mi.rmslevel.Length); c++) r = Mathf.Max(r, mi.rmslevel[c]);
                var cam = Cam();
                t.Add(Time.unscaledTime - t0);
                wind.Add(cam ? PrecipState(cam).Wind : float.NaN);
                gust.Add(Sf("Gust")); burst.Add(Sf("Burst"));
                aloft.Add(((Vector2)ST.GetProperty("WindAloft").GetValue(state)).magnitude);
                set.Add(WxGet<float>(loopName)); fin.Add(fv); rms.Add(r);
            }
            if (metered) meter.setMeteringEnabled(false, false);
            Info($"wx-gust: {t.Count} frames sampled over 60 s, the {loopName}; metered {metered}");
            if (t.Count < 600) { Check("wx-gust: 600 frames or more sampled", false, $"{t.Count}"); yield break; }

            // Resampled at 20 Hz, then Pearson's r of the played volume against the drops' wind at lags -1 to 1 s: lag L
            // compares the volume at t with the wind at t - L (L > 0: the sound comes after what you see).
            const float hz = 20f;
            float[] R(List<float> v) => GustResample(t, v, hz, 60f);
            var W = R(wind); var F = R(fin); var S = R(set); var G = R(gust); var M = R(rms); var B = R(burst); var A = R(aloft);
            (float Best, float Lag, float At0) Fit(float[] y, float[] x)
            {
                float best = -2f, lag = 0f, r0 = GustPearson(y, x, 0);
                for (int k = -20; k <= 20; k++) { float r = GustPearson(y, x, k); if (r > best) { best = r; lag = k / hz; } }
                return (best, lag, r0);
            }
            string S3((float Best, float Lag, float At0) f) => $"r {f.At0:0.000} at lag 0, best {f.Best:0.000} at {f.Lag:+0.00;-0.00} s";
            float Mean(float[] v) => v.Where(x => !float.IsNaN(x)).DefaultIfEmpty(0f).Average();
            float Sd(float[] v) { float m = Mean(v); return Mathf.Sqrt(v.Where(x => !float.IsNaN(x)).Select(x => (x - m) * (x - m)).DefaultIfEmpty(0f).Average()); }
            var fFin = Fit(F, W); var fSet = Fit(S, W); var fGust = Fit(F, G); var fRms = Fit(M, W);
            Info($"wx-gust: drops' wind {Mean(W):0.0} m/s (sd {Sd(W):0.00}), gust {Mean(G):0.00} (sd {Sd(G):0.000}), burst mean {Mean(B):0.00} (sd {Sd(B):0.000}), " +
                 $"clouds' wind aloft {Mean(A):0.0} m/s (sd {Sd(A):0.000}: the clouds drift steadily, no gusts); loop volume set {Mean(S):0.###} (sd {Sd(S):0.0000}), " +
                 $"played {Mean(F):0.###} (sd {Sd(F):0.0000}), metered RMS {Mean(M):0.####} (sd {Sd(M):0.#####})");
            Info($"wx-gust: played volume against the drops' wind: {S3(fFin)}; set volume against it: {S3(fSet)}; played against the gust layer: {S3(fGust)}; " +
                 $"metered output against the drops' wind: {S3(fRms)} (the loop's own sound varies too)");
            Info("wx-gust samples (t, wind, gust, burst, set, played, rms) every 0.5 s: " +
                 string.Join(" ", Enumerable.Range(0, W.Length / 10).Select(i => $"[{i * 0.5f:0.0} {W[i * 10]:0.00} {G[i * 10]:0.000} {B[i * 10]:0.00} {S[i * 10]:0.000} {F[i * 10]:0.000} {M[i * 10]:0.0000}]")));
            // Nothing to follow without gusts: the drops' wind must move by 3% of itself at least.
            if (Sd(W) < 0.03f * Mean(W)) { Skip("wx-gust: the loop's volume follows the drops' wind", $"the wind barely gusts here (sd {Sd(W):0.000} of {Mean(W):0.00} m/s)"); yield break; }
            // r 0.8: the volume is the gust layer's (1 + 0.5 (gust - 1), clamped to 0.6 to 1.4) and the drops blow with the same
            // gust, so a working coupling is near 1; snow's swirl bursts (in the drops, not the sound) or a lag pull it down.
            Check("wx-gust: the loop's played volume follows the drops' wind (Pearson r 0.8 or more at its best lag)", fFin.Best >= 0.8f, S3(fFin));
            // Half a second: gusts swing over about 1.7 to 3 s; a sound later than 0.5 s trails the gust you see.
            Check("wx-gust: the loop's volume doesn't lag the drops' wind by more than 0.5 s", Mathf.Abs(fFin.Lag) <= 0.5f, S3(fFin));
        }

        /// <summary>A series sampled at times t, linearly resampled at hz over [0, len).</summary>
        private static float[] GustResample(List<float> t, List<float> v, float hz, float len)
        {
            int n = Mathf.FloorToInt(len * hz);
            var o = new float[n];
            int j = 0;
            for (int i = 0; i < n; i++)
            {
                float ti = i / hz;
                while (j + 1 < t.Count && t[j + 1] < ti) j++;
                if (j + 1 >= t.Count) { o[i] = v[t.Count - 1]; continue; }
                float a = t[j], b = t[j + 1];
                o[i] = ti <= a ? v[j] : Mathf.Lerp(v[j], v[j + 1], (ti - a) / Mathf.Max(1e-6f, b - a));
            }
            return o;
        }

        /// <summary>Pearson's r of y[i] against x[i - lag] over the overlap (NaN and negative samples skipped).</summary>
        private static float GustPearson(float[] y, float[] x, int lag)
        {
            double sy = 0, sx = 0, syy = 0, sxx = 0, sxy = 0; int n = 0;
            for (int i = 0; i < y.Length; i++)
            {
                int k = i - lag;
                if (k < 0 || k >= x.Length) continue;
                float a = y[i], b = x[k];
                if (float.IsNaN(a) || float.IsNaN(b) || a < 0f || b < 0f) continue;
                sy += a; sx += b; syy += a * a; sxx += b * b; sxy += a * b; n++;
            }
            if (n < 10) return float.NaN;
            double cov = sxy / n - sx / n * sy / n, vy = syy / n - sy / n * sy / n, vx = sxx / n - sx / n * sx / n;
            return vy <= 1e-12 || vx <= 1e-12 ? 0f : (float)(cov / Math.Sqrt(vy * vx));
        }
    }
}
