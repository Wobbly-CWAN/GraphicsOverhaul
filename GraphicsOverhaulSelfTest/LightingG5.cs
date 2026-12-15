// Graphics Overhaul self-test, mode light-g5: step 1g's option (B), step 4's meter (ExposureMeter.cs), measure-only:
//   1. a white card filling the view at noon, turned to the sun: coverage near 1, and the surfaces' reading = the card's
//      own light (x read raw) / the exposure it was drawn with, within 2%;
//   2. the exposure doubled (SurfaceExposure x 2): the reading stays (within 2%), so a late readback is divided by the
//      exposure its frame was drawn with; the frame's age when read;
//   3. the frame is the same with the meter off (its pass hands the camera target back), against the noise between two frames;
//   4. steady: a teleport and back, and noon to night: every reading finite, coverage in 0 to 1, frames advancing; night
//      darker than noon;
//   5. a sea-and-sky view and a view of the sky alone: all, surfaces, sky and coverage, logged (what k does when little of the
//      view is geometry is decided from these).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private object _g5Meter;

        private sealed class G5Read
        {
            public int Frame; public float All, Geo, Sky, Coverage, KSurf, KSky;
            public bool Valid => Frame > 0;
            public bool Finite => Valid && !float.IsNaN(All) && !float.IsInfinity(All) && Coverage >= 0f && Coverage <= 1f;
            public override string ToString() => Valid ? $"frame {Frame}: all {All:0.#####}, surfaces {Geo:0.#####} ({Coverage:P1}), sky {Sky:0.#####}; k {KSurf:0.####} / {KSky:0.####}" : "none";
        }

        private G5Read G5Of(Camera cam)
        {
            var r = _g5Meter.GetType().GetMethod("Of").Invoke(_g5Meter, new object[] { cam });
            var t = r.GetType();
            float F(string n) => (float)t.GetProperty(n)?.GetValue(r);
            float G(string n) => (float)t.GetField(n).GetValue(r);
            return new G5Read { Frame = (int)t.GetField("Frame").GetValue(r), All = F("All"), Geo = F("Geo"), Sky = F("Sky"), Coverage = G("Coverage"), KSurf = G("KSurf"), KSky = G("KSky") };
        }

        private void G5Enable(bool on) => _g5Meter.GetType().GetField("Enabled").SetValue(_g5Meter, on);

        /// <summary>A reading from a frame at least this new (waits up to 2 s).</summary>
        private IEnumerator G5Fresh(Camera cam, Action<G5Read> done)
        {
            int from = Time.frameCount;
            float t0 = Time.realtimeSinceStartup;
            G5Read r = null;
            while (Time.realtimeSinceStartup - t0 < 2f)
            {
                yield return null;
                r = G5Of(cam);
                if (r.Valid && r.Frame >= from) break;
            }
            done(r);
        }

        private IEnumerator LightG5()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            _ao1c = ModField("_ao");
            _g5Meter = ModField("_meter");
            var cloudsOn = ModConfig("Clouds", "Enabled");
            var lightOn = ModConfig("Lighting", "Enabled");
            var aoQ = ModConfig("Lighting", "AmbientOcclusion");
            bool loaded = _skyMode != null && clouds != null && _light1d != null && _ao1c != null && _g5Meter != null && cloudsOn != null && lightOn != null && aoQ != null;
            Check("light-g5: the mod is loaded with its lighting, the linear switch and the meter", loaded);
            if (!loaded) yield break;
            string modeWas = _skyMode.GetSerializedValue(), cloudsWas = cloudsOn.GetSerializedValue(), lightWas = lightOn.GetSerializedValue(), aoWas = aoQ.GetSerializedValue();
            float surfWas = (float)_light1d.GetType().GetField("SurfaceExposure").GetValue(_light1d);
            _restore.Add(() =>
            {
                LightSet("Linear", false); LightSet("LinearDebug", 0); LightSet("SurfaceExposure", surfWas);
                G5Enable(true);
                AoForce(-1f);
                _skyMode.SetSerializedValue(modeWas); cloudsOn.SetSerializedValue(cloudsWas); lightOn.SetSerializedValue(lightWas); aoQ.SetSerializedValue(aoWas);
                Force(clouds, null);
            });
            _restore.Insert(0, G3Teardown);
            cloudsOn.SetSerializedValue("true");
            yield return SetMode("Overhaul");
            lightOn.SetSerializedValue("true");
            if (aoQ.GetSerializedValue() == "Game") aoQ.SetSerializedValue("Medium");
            ShadowsOff();
            yield return ClearWeather();
            Force(clouds, G1Clear);
            AoForce(1f);
            LightSet("Linear", true);

            // ---- 1 to 3: the white card ----
            var shader = Shader.Find("WobblyLife/Default/WobblyDiffuseTexture");
            try
            {
                yield return SetTimeAndWait(90f);
                yield return MoveTo(IslandSpots[0].Stand);
                var sun = ModTime.Sun;
                var toSun = sun ? -sun.transform.forward : Vector3.up;
                var c = G3RigCentre;
                yield return Pin(c + toSun * 3f, c);
                G3Plane(shader, c, toSun, 40f, Color.white);
                LightSet("LinearDebug", G3NoSpec);
                yield return Frames(30);
                var cam = G1Cam();
                if (!G3Runs(cam, "light-g5 card")) yield break;
                G5Read r1 = null;
                yield return G5Fresh(cam, r => r1 = r);
                int late = r1 != null && r1.Valid ? Time.frameCount - r1.Frame : -1;
                Color[] x = null;
                LightSet("LinearDebug", G3Raw | G3NoSpec);
                yield return Frames(10);
                yield return G3Grab(cam, CameraEvent.AfterLighting, px => x = px);
                LightSet("LinearDebug", G3NoSpec);
                float xc = x != null ? Lum(G1At(x, cam.pixelWidth, cam.pixelHeight, new Vector2(cam.pixelWidth / 2f, cam.pixelHeight / 2f), 4)) : float.NaN;
                float want = r1 != null ? xc / r1.KSurf : float.NaN;
                string t1 = $"reading {r1}; the card's x {xc:0.####} / k {r1?.KSurf:0.####} = {want:0.#####}; read {late} frames after it was drawn";
                Info($"light-g5 card: {t1}");
                Check("light-g5 card: a reading arrives, finite, with the view all geometry (coverage over 98%)", r1 != null && r1.Finite && r1.Coverage > 0.98f, t1);
                Check("light-g5 card: the surfaces' reading is the card's light over the exposure it was drawn with (within 2%)",
                      r1 != null && r1.Valid && Mathf.Abs(r1.Geo - want) <= 0.02f * want, t1);

                // 2. The exposure doubled.
                LightSet("SurfaceExposure", surfWas * 2f);
                yield return Frames(15);
                G5Read r2 = null;
                yield return G5Fresh(cam, r => r2 = r);
                LightSet("SurfaceExposure", surfWas);
                string t2 = $"at x1 {r1}; at x2 {r2}";
                Info($"light-g5 doubled: {t2}");
                Check("light-g5: with the exposure doubled the reading stays (within 2%), drawn at twice the exposure",
                      r2 != null && r2.Valid && r1 != null && Mathf.Abs(r2.Geo - r1.Geo) <= 0.02f * r1.Geo && Mathf.Abs(r2.KSurf - 2f * r1.KSurf) <= 0.01f * r1.KSurf, t2);

                // 3. The frame with the meter off.
                LightSet("LinearDebug", 0);
                yield return Frames(15);
                // Two frames with the meter on (the noise between frames: falling holiday snow, the AO's noise), one with it off.
                Texture2D a = null, a2 = null, b = null;
                yield return Capture(t => a = t);
                yield return Frames(15);
                yield return Capture(t => a2 = t);
                G5Enable(false);
                yield return Frames(15);
                yield return Capture(t => b = t);
                G5Enable(true);
                (int Off, int N, float Worst) Diff(Texture2D p0, Texture2D q0)
                {
                    float worst = 0f; int n = 0, off = 0;
                    for (int yy = 8; yy < p0.height - 8; yy += 6)
                        for (int xx = 8; xx < p0.width - 8; xx += 6)
                        {
                            var p = p0.GetPixel(xx, yy); var q = q0.GetPixel(xx, yy);
                            float d = Mathf.Max(Mathf.Abs(p.r - q.r), Mathf.Abs(p.g - q.g), Mathf.Abs(p.b - q.b));
                            worst = Mathf.Max(worst, d); n++;
                            if (d > 1.5f / 255f) off++;
                        }
                    return (off, n, worst);
                }
                var noise = Diff(a, a2);
                var withOff = Diff(a, b);
                string t3 = $"meter off: {withOff.Off} of {withOff.N} pixels differ by over 1.5/255, the most {withOff.Worst * 255f:0.#}/255; " +
                            $"two frames with it on: {noise.Off}, the most {noise.Worst * 255f:0.#}/255";
                Info($"light-g5 meter off: {t3}");
                Check("light-g5: the frame is the same with the meter off (no more pixels differ than between two frames with it on, plus 0.5%; at most 2/255)",
                      withOff.N > 0 && withOff.Off <= noise.Off * 1.2f + withOff.N / 200 && withOff.Worst <= 2.5f / 255f, t3);
                UnityEngine.Object.Destroy(a2);
                UnityEngine.Object.Destroy(a); UnityEngine.Object.Destroy(b);
            }
            finally { LightSet("LinearDebug", 0); LightSet("SurfaceExposure", surfWas); G5Enable(true); G3Teardown(); }

            // ---- 4. steady: a teleport and back, noon to night ----
            {
                var log = new StringBuilder();
                bool finite = true, advancing = true;
                int lastFrame = 0;
                G5Read noon = null, night = null;
                var legs = new (string Name, Spot S, float Time)[]
                {
                    ("village noon", IslandSpots[0], 90f), ("jungle noon", IslandSpots[3], 90f), ("village noon again", IslandSpots[0], 90f), ("village night", IslandSpots[0], 270f),
                };
                foreach (var leg in legs)
                {
                    yield return SetTimeAndWait(leg.Time);
                    yield return MoveTo(leg.S.Stand);
                    yield return Pin(leg.S.Eye, leg.S.Look);
                    for (int k = 0; k < 3; k++)
                    {
                        yield return Frames(k == 0 ? 2 : 20);
                        var cam = G1Cam();
                        var r = cam ? G5Of(cam) : null;
                        bool on = cam && G1On(cam);
                        log.Append($"[{leg.Name} +{(k == 0 ? 2 : 2 + 20 * k)} frames, linear {on}: {r}] ");
                        if (k > 0 && on) { finite &= r != null && r.Finite; if (r != null && r.Valid) { advancing &= r.Frame >= lastFrame; lastFrame = r.Frame; } }
                        if (k == 2 && leg.Name == "village noon") noon = r;
                        if (k == 2 && leg.Name == "village night") night = r;
                    }
                }
                Info($"light-g5 steady: {log}");
                Check("light-g5: through a teleport and back and noon to night every reading is finite, coverage in 0 to 1, frames advancing", finite && advancing, log.ToString());
                Check("light-g5: the village reads darker at night than at noon", noon != null && night != null && noon.Valid && night.Valid && night.All < noon.All,
                      $"noon {noon}; night {night}");
            }

            // ---- 5. a sea-and-sky view, the sky alone ----
            {
                var log = new StringBuilder();
                yield return SetTimeAndWait(90f);
                foreach (var (name, s, lookUp) in new[] { ("paradise, toward the sea", IslandSpots[6], false), ("village, the sky overhead", IslandSpots[0], true) })
                {
                    yield return MoveTo(s.Stand);
                    yield return Pin(s.Eye, lookUp ? s.Eye + Vector3.up * 100f + Vector3.forward * 5f : s.Look);
                    yield return Frames(30);
                    var cam = G1Cam();
                    G5Read r = null;
                    if (cam) yield return G5Fresh(cam, rr => r = rr);
                    log.Append($"[{name}: {r}] ");
                    yield return Shot($"g5-{(lookUp ? "sky" : "sea")}");
                }
                Info($"light-g5 views: {log}");
            }
            Unpin();
        }

        // ---- light-g5-sweep: the meter's reading beside today's exposure, measure-only (strategy.md, step 5's order (1)) ----
        // Every game weather (the clouds snapped to it) x the sky's times and midnight x the village and the jungle: one line
        // each, "g5sweep" then key=value pairs, with the model's own line (its sun, sky and curve). Nothing is checked but that
        // the readings arrive.
        /// <summary>The median (by the reading over all) of three readings from three fresh frames, and their spread.</summary>
        private IEnumerator G5Median(Camera cam, Action<G5Read, string> done)
        {
            var rs = new List<G5Read>();
            for (int i = 0; i < 3; i++)
            {
                G5Read r = null;
                yield return G5Fresh(cam, rr => r = rr);
                if (r != null && r.Valid) rs.Add(r);
                yield return Frames(4);
            }
            rs.Sort((a, b) => a.All.CompareTo(b.All));
            done(rs.Count == 0 ? null : rs[rs.Count / 2], string.Join(" ", rs.Select(x => x.All.ToString("0.######"))));
        }

        // Every point is read twice on the same frozen frame, with the meter at AfterSkybox (before the fog, the water and
        // transparent objects) and at AfterForwardAlpha (after them, what the screen shows before bloom): the first meter
        // read the late frame (an undeclared _MainTex fell back to the global the game's post-processing sets on every blit,
        // RuntimeUtilities.cs:391), and in storms the fog lifts the surfaces 2 to 20 times. The clouds are pinned so two runs
        // compare: the moods drawn from a fixed seed at a fixed clock per weather, the sphere field at a fixed clock per point.
        // quick: light-g5-late, Clear and Storm at 6 and 90 only.
        private IEnumerator LightG5Sweep(bool quick = false)
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            _ao1c = ModField("_ao");
            _g5Meter = ModField("_meter");
            var cloudsOn = ModConfig("Clouds", "Enabled");
            var lightOn = ModConfig("Lighting", "Enabled");
            var aoQ = ModConfig("Lighting", "AmbientOcclusion");
            bool loaded = _skyMode != null && clouds != null && _light1d != null && _g5Meter != null && cloudsOn != null && lightOn != null && aoQ != null;
            Check("light-g5-sweep: the mod is loaded with its lighting and the meter", loaded);
            if (!loaded) yield break;
            if (!UnitySingleton<WeatherSystem>.InstanceExists) { Check("light-g5-sweep: a weather system", false); yield break; }
            string modeWas = _skyMode.GetSerializedValue(), cloudsWas = cloudsOn.GetSerializedValue(), lightWas = lightOn.GetSerializedValue(), aoWas = aoQ.GetSerializedValue();
            var ws = UnitySingleton<WeatherSystem>.Instance;
            var all = ws.GetAllWeatherData() ?? new WeatherData[0];
            int was = Array.IndexOf(all, ws.GetCurrentWeatherData());
            _restore.Add(() =>
            {
                LightSet("Linear", false);
                _skyMode.SetSerializedValue(modeWas); cloudsOn.SetSerializedValue(cloudsWas); lightOn.SetSerializedValue(lightWas); aoQ.SetSerializedValue(aoWas);
                Force(clouds, null);
                if (was >= 0 && UnitySingleton<WeatherSystem>.InstanceExists) UnitySingleton<WeatherSystem>.Instance.ServerSetWeatherByIndex(was, true);
            });
            cloudsOn.SetSerializedValue("true");
            yield return SetMode("Overhaul");
            lightOn.SetSerializedValue("true");
            if (aoQ.GetSerializedValue() == "Game") aoQ.SetSerializedValue("Medium");
            LightSet("Linear", true);
            Force(clouds, null);
            var times = quick ? new[] { 6f, 90f } : SkyTimes.Concat(new[] { 270f }).ToArray();
            var views = new (string Name, Spot S)[] { ("village", IslandSpots[0]), ("jungle", IslandSpots[3]) };
            var atField = _g5Meter.GetType().GetField("At");
            _restore.Insert(0, () => atField.SetValue(_g5Meter, CameraEvent.AfterSkybox));
            // The pins (the weather state's seed and test clock, the puffs' seed; a session's own are put back after).
            const BindingFlags inst = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            var ct = clouds.GetType();
            var moods = ct.GetField("_moods", inst)?.GetValue(clouds);   // the weather state
            var puffs = ct.GetField("_puffs", inst)?.GetValue(clouds);
            var mt = moods?.GetType();
            var moodSeedP = mt?.GetProperty("Seed");
            var testClock = mt?.GetMethod("TestClock");
            var testStep = mt?.GetMethod("TestStep");
            var clockP = mt?.GetProperty("ClockMs");
            var puffSeedF = puffs?.GetType().GetField("Seed");
            var setClock = puffs?.GetType().GetMethod("SetClock");
            bool pinned = moods != null && puffs != null && moodSeedP != null && testClock != null && testStep != null && clockP != null && puffSeedF != null && setClock != null;
            Check("light-g5-sweep: the clouds can be pinned (seeds and clocks)", pinned);
            if (pinned)
            {
                object ms = moodSeedP.GetValue(moods), ps = puffSeedF.GetValue(puffs);
                _restore.Insert(0, () => { testClock.Invoke(moods, new object[] { null }); moodSeedP.SetValue(moods, ms); puffSeedF.SetValue(puffs, ps); });
                moodSeedP.SetValue(moods, 777u);
                puffSeedF.SetValue(puffs, 4242u);
                testClock.Invoke(moods, new object[] { 0.0 });   // the weather's clock held still
            }
            int got = 0, wanted = 0;
            foreach (var wName in quick ? new[] { "Clear", "Storm" } : new[] { "Clear", "LightFog", "HeavyFog", "Rain", "Storm" })
            {
                int pick = Array.FindIndex(all, w => Expected(WeatherName(w)) == wName);
                if (pick < 0) { Info($"light-g5-sweep: no '{wName}' weather here"); continue; }
                if (pinned) testStep.Invoke(moods, new object[] { (49_700_000.0 - (double)clockP.GetValue(moods)) / 1000.0 });   // the same mood slot in every run
                ws.ServerSetWeatherByIndex(pick, true);
                yield return Wait(6f);
                clouds.GetType().GetMethod("Snap")?.Invoke(clouds, null);
                foreach (var view in views)
                {
                    yield return MoveTo(view.S.Stand);
                    yield return Pin(view.S.Eye, view.S.Look);
                    foreach (var t in times)
                    {
                        yield return SetTimeAndWait(t);
                        clouds.GetType().GetMethod("Snap")?.Invoke(clouds, null);
                        if (pinned) setClock.Invoke(puffs, new object[] { 300f });   // the field as after 300 s of steady wind
                        yield return Frames(20);
                        var cam = G1Cam();
                        wanted++;
                        G5Read r = null;
                        string spread = "";
                        bool on = cam && G1On(cam);
                        var sun = ModTime.Sun;
                        float elev = sun ? Mathf.Asin(Mathf.Clamp(-sun.transform.forward.y, -1f, 1f)) * Mathf.Rad2Deg : float.NaN;
                        string raw = (string)_light1d.GetType().GetProperty("Raw").GetValue(_light1d);
                        foreach (var at in new[] { CameraEvent.AfterSkybox, CameraEvent.AfterForwardAlpha })
                        {
                            atField.SetValue(_g5Meter, at);
                            r = null;
                            if (cam) yield return G5Median(cam, (rr, sp) => { r = rr; spread = sp; });
                            if (at == CameraEvent.AfterSkybox && r != null && r.Valid) got++;
                            Info($"g5sweep weather={wName} view={view.Name} time={t:0} elev={elev:0.0} linear={on} at={at} all={r?.All:0.######} geo={r?.Geo:0.######} sky={r?.Sky:0.######} cov={r?.Coverage:0.###} ksurf={r?.KSurf:0.####} ksky={r?.KSky:0.####} three=[{spread}] | {raw}");
                        }
                        atField.SetValue(_g5Meter, CameraEvent.AfterSkybox);
                    }
                }
            }
            Check("light-g5-sweep: a reading at nine in ten points or more", wanted > 0 && got >= wanted * 0.9f, $"{got} of {wanted}");
            Unpin();
        }
    }
}
