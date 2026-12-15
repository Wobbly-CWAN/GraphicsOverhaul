// Graphics Overhaul self-test, mode wx-state: the weather state (WeatherState.cs, WeatherSim.cs; weather-design.md 3.2b, the
// suite's F13 and F14 rows and its multiplayer row). On the state's test clock (frozen, then stepped in 1/30 s frames, so the
// numbers don't depend on this PC's frame rate), with the parameters' own wiggle off so the settle times can be measured, and
// inside one mood slot (a new mood would move the goals mid-measurement):
//   - F13, the storm (a blizzard where it snows) to clear: no frame moves a parameter by more than 2% of its range; the free
//     ones settle (95%) within their T +-20%, the coupled ones in the window; the rain (or snow) stops while the cover is
//     still above half its storm value; FMOD's WeatherIntensity reads back what the state puts out, along the way;
//   - F14, clear to the storm and clear to rain: the same frame and settle checks (the cover builds in its 40 s); no rain
//     before the cover passes the rain's limit; lightning only once the storminess has built;
//   - multiplayer, in process: a host at 144 fps and a client joining 20 s into a clear-to-storm change at 30 fps, its clock
//     off by up to 50 ms (resynced each second, as the game's is), and a client that hears the change 150 ms late: every
//     parameter within 1% of its range of the host's from the client's first frame.
// The weather is set with the game's own call (ServerSetWeatherByIndex); the old weather and the network clock come back after.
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
        private IEnumerator WxStateMode()
        {
            var st = ModField("_state");
            bool loaded = st != null && UnitySingleton<WeatherSystem>.InstanceExists;
            Check("wx-state: the mod has its weather state and the game a weather system", loaded);
            if (!loaded) yield break;
            var T = st.GetType();
            var sim = T.GetProperty("Sim").GetValue(st);
            var S = sim.GetType();
            var asm = T.Assembly;
            var names = (string[])S.GetField("Names").GetValue(null);
            var settle = (float[])S.GetField("Settle").GetValue(null);
            var lo = (float[])S.GetField("Min").GetValue(null);
            var hi = (float[])S.GetField("Max").GetValue(null);
            int n = names.Length;
            int I(string f) => (int)S.GetField(f).GetValue(null);
            int cover = I("Cover"), rain = I("Rain"), storminess = I("Storminess"), lightning = I("Lightning"), wind = I("Wind"), direction = I("Direction");
            float toRain = (float)S.GetField("CoverToRain").GetValue(null);
            var rangeM = S.GetMethod("Range");
            var ranges = Enumerable.Range(0, n).Select(i => (float)rangeM.Invoke(null, new object[] { i })).ToArray();
            var density = (Func<float, float>)Delegate.CreateDelegate(typeof(Func<float, float>), asm.GetType("GraphicsOverhaul.PuffRenderer").GetMethod("DensityFor", BindingFlags.Public | BindingFlags.Static));
            var slotOf = (Func<long, long>)Delegate.CreateDelegate(typeof(Func<long, long>), S.GetMethod("Slot", BindingFlags.Public | BindingFlags.Static));
            var value = (Func<int, float>)Delegate.CreateDelegate(typeof(Func<int, float>), sim, "Value");
            var goal = (Func<int, float>)Delegate.CreateDelegate(typeof(Func<int, float>), sim, "Goal");
            var step = (Action<double>)Delegate.CreateDelegate(typeof(Action<double>), st, "TestStep");
            var testClock = T.GetMethod("TestClock");
            var wiggle = S.GetField("Wiggle");
            float Out(string p) => (float)T.GetProperty(p).GetValue(st);
            double Clock() => (double)T.GetProperty("ClockMs").GetValue(st);

            // Wait for the state (a joining client waits for the host's clock).
            float until = Time.unscaledTime + 10f;
            while (!(bool)T.GetProperty("Live").GetValue(st) && Time.unscaledTime < until) yield return null;
            Check("wx-state: the state is live", (bool)T.GetProperty("Live").GetValue(st), $"broken {T.GetProperty("Broken").GetValue(st)}, clock {Clock():0} ms");

            var ws = UnitySingleton<WeatherSystem>.Instance;
            var all = ws.GetAllWeatherData() ?? new WeatherData[0];
            int was = Array.IndexOf(all, ws.GetCurrentWeatherData());
            int clearIdx = Array.FindIndex(all, x => x?.data != null && x.data.fogEndDistance > 1000f && x.data.rainState == WeatherIntensity.None && !x.data.bIsStorm);
            int stormIdx = Array.FindIndex(all, x => x?.data != null && x.data.bIsStorm);
            int rainIdx = Array.FindIndex(all, x => x?.data != null && x.data.rainState != WeatherIntensity.None && !x.data.bIsStorm);
            Info("wx-state: the game's weathers: " + string.Join(", ", all.Select((x, i) => $"{i} '{WeatherName(x)}' fog {x?.data?.fogEndDistance} rain {x?.data?.rainState} storm {x?.data?.bIsStorm} transition {x?.data?.transitionTime}")));
            if (clearIdx < 0 || stormIdx < 0) { Check("wx-state: clear and storm weathers exist", false); yield break; }
            _restore.Add(() =>
            {
                testClock.Invoke(st, new object[] { null });
                wiggle.SetValue(sim, true);
                T.GetMethod("Release").Invoke(st, null);
                if (was >= 0 && UnitySingleton<WeatherSystem>.InstanceExists) UnitySingleton<WeatherSystem>.Instance.ServerSetWeatherByIndex(was, true);
            });
            var cam = ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            if (cam) Info($"wx-state: here ({cam.transform.position.x:0},{cam.transform.position.z:0}) the game's rule says {T.GetMethod("KindAt").Invoke(st, new object[] { cam.transform.position })} falls");

            wiggle.SetValue(sim, false);
            T.GetMethod("Release").Invoke(st, null);
            testClock.Invoke(st, new object[] { 0.0 });   // frozen: only TestStep moves it
            yield return Frames(3);

            var w = WxFeature();
            bool discrete = w != null && (bool)w.GetType().GetField("_discreteIntensity", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(w);

            // One weather change, recorded frame by frame on the test clock.
            const float Fps = 30f, Window = 240f;
            int frames = (int)(Window * Fps);
            var rec = new float[n][];
            for (int i = 0; i < n; i++) rec[i] = new float[frames + 1];
            var dens = new float[frames + 1];
            var finalGoal = new float[n];

            IEnumerator Into(int fromIdx, int toIdx, string label, float[] soundAt, List<string> sound)
            {
                // Inside one mood slot: on to the start of the next one, plus a little.
                double now = Clock();
                long s0 = slotOf((long)now);
                double t = now;
                while (slotOf((long)t) == s0 && t < now + 1_000_000) t += 1000.0;
                step((t - now) / 1000.0 + 2.0);
                ws.ServerSetWeatherByIndex(fromIdx, true);
                yield return Frames(3);
                T.GetMethod("Snap").Invoke(st, null);
                yield return Frames(2);
                ws.ServerSetWeatherByIndex(toIdx, false);
                yield return Frames(3);   // the state reads the change (the clock is frozen, it lands now)
                long change = (long)S.GetProperty("ChangeMs").GetValue(sim);
                int cur = (int)S.GetProperty("Current").GetValue(sim), prev = (int)S.GetProperty("Previous").GetValue(sim);
                Info($"wx-state {label}: the state took the change at {change} ms (clock {Clock():0}), {prev} -> {cur}, mood '{T.GetProperty("Mood").GetValue(st)}'");
                step(Math.Max(0.0, (change - Clock()) / 1000.0));
                int si = 0;
                for (int f = 0; f <= frames; f++)
                {
                    if (f > 0) step(1.0 / Fps);
                    for (int i = 0; i < n; i++) rec[i][f] = value(i);
                    dens[f] = density(rec[cover][f]);
                    if (si < soundAt.Length && f / Fps >= soundAt[si])
                    {
                        // The sound feature writes the state's on its frames: let a few run with the clock held, then read FMOD.
                        si++;
                        yield return Wait(0.6f);
                        float want = Out("Intensity");
                        if (discrete) want = want > 0f ? Mathf.Max(1f, Mathf.Round(want)) : 0f;
                        float got = WxParam("WeatherIntensity");
                        sound.Add($"{f / Fps:0}s: R {Out("Rate"):0.0} mm/h, state {Out("Intensity"):0.00}, FMOD {got:0.00} (want {want:0.00}, gating {WxGet<bool>("Gating")}), IsStorm {WxParam("IsStorm"):0.00} (storm {Out("Storm"):0.00}), loops rain {WxGet<float>("RainLoop"):0.00} snow {WxGet<float>("SnowLoop"):0.00}");
                        if (!WxGet<bool>("Gating") || Mathf.Abs(got - want) > 0.15f) sound.Add("MISMATCH");
                    }
                    if (f % 600 == 599) yield return null;
                }
                for (int i = 0; i < n; i++) finalGoal[i] = goal(i);
            }

            // Frame steps, and the 95% settle time of each parameter (from the change to its last frame off by more than 5%), to
            // where it can go ("none" is a goal under the bound at 0).
            float Settled(int i)
            {
                float x0 = rec[i][0], xf = Mathf.Clamp(finalGoal[i], lo[i], hi[i]);
                float d = i == direction ? Mathf.Abs(Mathf.DeltaAngle(x0, xf)) : Mathf.Abs(xf - x0);
                if (d < 0.01f * ranges[i]) return -1f;
                for (int f = frames; f >= 0; f--)
                {
                    float off = i == direction ? Mathf.Abs(Mathf.DeltaAngle(rec[i][f], xf)) : Mathf.Abs(rec[i][f] - xf);
                    if (off > 0.05f * d) return (f + 1) / Fps;
                }
                return 0f;
            }
            float MaxStep(int i, out float at)
            {
                float m = 0f; at = 0f;
                for (int f = 1; f <= frames; f++)
                {
                    float s = i == direction ? Mathf.Abs(Mathf.DeltaAngle(rec[i][f - 1], rec[i][f])) : Mathf.Abs(rec[i][f] - rec[i][f - 1]);
                    if (s > m) { m = s; at = f / Fps; }
                }
                return m / ranges[i];
            }
            void Common(string label, int[] free, float[] freeT)
            {
                var steps = Enumerable.Range(0, n).Select(i => { float m = MaxStep(i, out float at); return (i, m, at); }).ToArray();
                var worst = steps.OrderByDescending(s => s.m).First();
                Check($"wx-state {label}: no frame (1/30 s) moves a parameter by more than 2% of its range", worst.m <= 0.02f,
                      $"largest {names[worst.i]} {worst.m * 100f:0.00}% at {worst.at:0.0}s; all: {string.Join(", ", steps.Select(s => $"{names[s.i]} {s.m * 100f:0.00}%"))}");
                var times = Enumerable.Range(0, n).Select(i => Settled(i)).ToArray();
                var bad = new List<string>();
                for (int k = 0; k < free.Length; k++)
                {
                    int i = free[k];
                    float tt = times[i], want = freeT[k];
                    if (tt < 0f) continue;   // it didn't move in this change
                    if (tt < 0.8f * want || tt > 1.2f * want) bad.Add($"{names[i]} {tt:0.0}s (T {want:0})");
                }
                string all2 = string.Join(", ", Enumerable.Range(0, n).Select(i => $"{names[i]} {(times[i] < 0f ? "still" : $"{times[i]:0.0}s")}"));
                Check($"wx-state {label}: the free parameters settle (95%) within their settle time +-20%", bad.Count == 0, (bad.Count > 0 ? "off: " + string.Join(", ", bad) + "; " : "") + all2);
                var late = Enumerable.Range(0, n).Where(i => !free.Contains(i) && times[i] >= Window - 1f).Select(i => names[i]).ToList();
                Check($"wx-state {label}: the coupled ones settle within the {Window:0} s window", late.Count == 0, (late.Count > 0 ? "not settled: " + string.Join(", ", late) + "; " : "") + all2);
                Info($"wx-state {label}: start -> end: {string.Join(", ", Enumerable.Range(0, n).Select(i => $"{names[i]} {rec[i][0]:0.##}->{rec[i][frames]:0.##}"))}; cover density {dens[0]:0.00}->{dens[frames]:0.00}");
            }
            int[] Free(params string[] f) => f.Select(x => Array.IndexOf(names, x)).ToArray();
            float[] Ts(int[] idx) => idx.Select(i => settle[i]).ToArray();

            // ---- F13: the storm (a blizzard where it snows) to clear ----
            var sound = new List<string>();
            yield return Into(stormIdx, clearIdx, "storm to clear", new[] { 0f, 15f, 30f, 60f, 120f, 239f }, sound);
            var free = Free("size", "height", "overcast", "dark", "storm", "wind", "direction", "swirl");
            Common("storm to clear", free, Ts(free));
            int stop = Array.FindIndex(rec[rain], r => r <= 0f);
            Check("wx-state storm to clear: it rains (snows) at the start, and stops while the cover is still above half its storm value",
                  rec[rain][0] > 10f && stop > 0 && dens[stop] >= 0.5f * dens[0],
                  $"R {rec[rain][0]:0.0} mm/h at the start; 0 at {(stop < 0 ? "never" : $"{stop / Fps:0.0}s")}, cover density then {(stop < 0 ? float.NaN : dens[stop]):0.00} (storm {dens[0]:0.00})");
            int half = Array.FindIndex(rec[wind], v => v <= 0.5f * (rec[wind][0] + rec[wind][frames]));
            Info($"wx-state storm to clear: the wind is halfway down at {half / Fps:0.0}s; R halves at {Array.FindIndex(rec[rain], r => r <= 0.5f * rec[rain][0]) / Fps:0.0}s");
            Check("wx-state storm to clear: FMOD's WeatherIntensity reads back what the state puts out", !sound.Contains("MISMATCH"), string.Join(" | ", sound));

            // ---- F14: clear to the storm ----
            sound.Clear();
            yield return Into(clearIdx, stormIdx, "clear to storm", new[] { 5f, 20f, 45f, 90f, 239f }, sound);
            free = Free("cover", "size", "height", "overcast", "dark", "storm", "wind", "direction", "swirl");
            var freeT = Ts(free);
            freeT[0] = toRain;   // building toward rain, the cover settles in its own 40 s
            Common("clear to storm", free, freeT);
            int wet = Array.FindIndex(rec[rain], r => r > 0f);
            Check("wx-state clear to storm: no rain before the cover passes the rain's limit (density 0.55)",
                  wet > 0 && dens[wet] >= 0.55f,
                  $"R first above 0 at {(wet < 0 ? "never" : $"{wet / Fps:0.0}s")}, cover density then {(wet < 0 ? float.NaN : dens[wet]):0.00}; R 0.1 at {Array.FindIndex(rec[rain], r => r > 0.1f) / Fps:0.0}s");
            int flash = Array.FindIndex(rec[lightning], r => r > 0f);
            Check("wx-state clear to storm: lightning only once the storminess has built (0.6)", flash > 0 && rec[storminess][flash] >= 0.6f,
                  $"lightning first at {(flash < 0 ? "never" : $"{flash / Fps:0.0}s")}, storminess then {(flash < 0 ? float.NaN : rec[storminess][flash]):0.00}");
            Check("wx-state clear to storm: FMOD's WeatherIntensity reads back what the state puts out", !sound.Contains("MISMATCH"), string.Join(" | ", sound));

            // ---- clear to rain (the rain weather's mood of this slot) ----
            if (rainIdx >= 0)
            {
                sound.Clear();
                yield return Into(clearIdx, rainIdx, "clear to rain", new float[0], sound);
                wet = Array.FindIndex(rec[rain], r => r > 0f);
                Check("wx-state clear to rain: no rain before the cover passes the rain's limit",
                      wet > 0 && dens[wet] >= 0.55f,
                      $"mood '{T.GetProperty("Mood").GetValue(st)}', R first above 0 at {(wet < 0 ? "never" : $"{wet / Fps:0.0}s")}, cover density then {(wet < 0 ? float.NaN : dens[wet]):0.00}, R at the end {rec[rain][frames]:0.0} mm/h");
                var steps = Enumerable.Range(0, n).Select(i => MaxStep(i, out _)).ToArray();
                Check("wx-state clear to rain: no frame moves a parameter by more than 2% of its range", steps.Max() <= 0.02f, string.Join(", ", Enumerable.Range(0, n).Select(i => $"{names[i]} {steps[i] * 100f:0.00}%")));
            }

            // Back on the game's clock: the state replays to now.
            wiggle.SetValue(sim, true);
            testClock.Invoke(st, new object[] { null });
            yield return Frames(5);
            Info($"wx-state: back on the network clock ({Clock():0} ms), replays {S.GetProperty("Replays").GetValue(sim)}, rewinds {S.GetProperty("Rewinds").GetValue(sim)}");

            // ---- multiplayer, in process ----
            yield return WxStateMultiplayer(S, ranges, names, direction);
        }

        /// <summary>Two (three) simulations as on two (three) machines: the host from before a clear-to-storm change at 144 fps;
        /// a client joining 20 s after it at 30 fps with its clock off by up to 50 ms; one that hears the change 150 ms late.</summary>
        private IEnumerator WxStateMultiplayer(Type S, float[] ranges, string[] names, int direction)
        {
            int n = names.Length;
            object New() { var o = Activator.CreateInstance(S); S.GetField("Wiggle").SetValue(o, true); return o; }
            var set = S.GetMethod("SetWeather");
            Action<double> Adv(object o) => (Action<double>)Delegate.CreateDelegate(typeof(Action<double>), o, "Advance");
            Func<int, float> Val(object o) => (Func<int, float>)Delegate.CreateDelegate(typeof(Func<int, float>), o, "Value");
            const int Clear = 0, Storm = 4;
            const long C = 7_200_000;   // the change, two hours into the session

            var host = New(); var hostAdv = Adv(host); var hostVal = Val(host);
            var late = New(); var lateAdv = Adv(late); var lateVal = Val(late);
            set.Invoke(host, new object[] { Clear, Clear, 0L, true });
            set.Invoke(late, new object[] { Clear, Clear, 0L, true });
            double t = C - 60_000;
            bool lateHeard = false, hostHeard = false;
            float worstLate = 0f; string worstLateAt = "";
            for (; t < C + 20_000; t += 1000.0 / 144.0)
            {
                if (t >= C && !hostHeard) { set.Invoke(host, new object[] { Clear, Storm, C, false }); hostHeard = true; }
                if (t >= C + 150 && !lateHeard) { set.Invoke(late, new object[] { Clear, Storm, C, false }); lateHeard = true; }
                hostAdv(t);
                lateAdv(t);
                if (lateHeard) Compare(hostVal, lateVal, ref worstLate, ref worstLateAt, t);
            }

            // The joiner: from its first frame, 30 fps, its clock off by a different amount each second (the game resyncs each
            // second), up to 50 ms either way.
            var join = New(); var joinAdv = Adv(join); var joinVal = Val(join);
            set.Invoke(join, new object[] { Clear, Storm, C, false });
            float worst = 0f; string worstAt = "";
            double hostT = t;
            int frame = 0;
            for (double tj = C + 20_000; tj < C + 260_000; tj += 1000.0 / 30.0, frame++)
            {
                while (hostT + 1000.0 / 144.0 < tj) { hostT += 1000.0 / 144.0; hostAdv(hostT); lateAdv(hostT); Compare(hostVal, lateVal, ref worstLate, ref worstLateAt, hostT); }
                hostAdv(tj);   // and the host at the joiner's moment, to compare
                long second = (long)(tj / 1000.0);
                double jitter = 50.0 * (2.0 * Hash01(second) - 1.0);
                joinAdv(tj + jitter);
                Compare(hostVal, joinVal, ref worst, ref worstAt, tj);
                if (frame == 0) Info($"wx-state multiplayer: the joiner's first frame: {Diffs(hostVal, joinVal)}");
                if (frame % 1200 == 1199) yield return null;
            }
            Check("wx-state multiplayer: a client joining 20 s into a change (30 fps, clock off by up to 50 ms) is within 1% of the host (144 fps) from its first frame",
                  worst <= 0.01f, $"worst {worstAt}; replays {S.GetProperty("Replays").GetValue(join)}, rewinds {S.GetProperty("Rewinds").GetValue(join)}");
            Check("wx-state multiplayer: a client that hears the change 150 ms late is within 1% of the host",
                  worstLate <= 0.01f, $"worst {worstLateAt}; rewinds {S.GetProperty("Rewinds").GetValue(late)}");

            void Compare(Func<int, float> a, Func<int, float> b, ref float w, ref string at, double when)
            {
                for (int i = 0; i < n; i++)
                {
                    float d = (i == direction ? Mathf.Abs(Mathf.DeltaAngle(a(i), b(i))) : Mathf.Abs(a(i) - b(i))) / ranges[i];
                    if (d > w) { w = d; at = $"{names[i]} {d * 100f:0.000}% at {(when - C) / 1000.0:0.0}s ({a(i):0.###} vs {b(i):0.###})"; }
                }
            }
            string Diffs(Func<int, float> a, Func<int, float> b) =>
                string.Join(", ", Enumerable.Range(0, n).Select(i => $"{names[i]} {(i == direction ? Mathf.Abs(Mathf.DeltaAngle(a(i), b(i))) : Mathf.Abs(a(i) - b(i))) / ranges[i] * 100f:0.000}%"));
            double Hash01(long k)
            {
                ulong h = (ulong)k * 0x9E3779B97F4A7C15UL;
                h ^= h >> 31; h *= 0xBF58476D1CE4E5B9UL; h ^= h >> 29;
                return (h >> 11) / (double)(1UL << 53);
            }
        }
    }
}
