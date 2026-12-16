// Graphics Overhaul self-test, mode refl-p0r: the weather plan's step P0r, the reflections on the linear path
// (DeferredReflections.shader's linear branch: the sky capture's linear cube outdoors, the game's probes as their look, in
// the linear path's units). The linear lighting and the physical model on (the owner's look), the exposure held at the
// meter's say once a view settles. Per view:
//   - pictures: the frame with the new reflections and with the old behaviour (none on the linear path: the lighting's
//     LinearReflections off), each and the two side by side at half size (refl-<view>-old-vs-new.png, old left);
//   - numbers, from the raw linear light after the lighting (LinearDebug 4), the AO held at 1 and the scene frozen (time
//     scale 0), every second pixel each way:
//     * the reflections run (the frame changes) and which source each pixel took (debug 3: the default reflection's quad and
//       the capture's cube, or a game probe's box);
//     * bounded: on every surface the light they add is at most the light they reflect (debug 1: env) x 1.0;
//     * dry rough ground (smoothness under 0.1, n.v over 0.3) barely changes on screen (its median under 3%), smooth surfaces
//       (over 0.5) gain more than rough ones, and more at a grazing view (n.v under 0.2) than facing (over 0.5);
//     * wet, the trace off (every ray a miss, so the puddle shows what a miss shows): standing water at a grazing view (n.v
//       under 0.3) against the same pixels dry, its median ratio, new and old; at noon no darker than dry (a check), at night
//       reported (the dry road there is lamp-lit and a puddle mirrors the night sky);
//   - the reflections pass's GPU time (BeforeReflections>AfterReflections), new and old, at the dry street and the museum.
// Views: the street at noon (dry), the village at golden hour (dry), the street wet at noon and at night in the storm, the
// museum (the game's reflection probes listed: the bundle scan found none there, so the sky's at the inside share).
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
        private const int ReflDebugEnv = 1, ReflDebugClass = 2, ReflDebugPath = 3;

        private sealed class ReflView
        {
            public string Name; public Spot Spot; public float Time; public bool Wet, Storm, Inside, Gpu;
        }

        // One view's raw frames, every second pixel each way: luminance of the light, and the debug frames' classes.
        private sealed class ReflNums
        {
            public float[] A, B, S, B2, DryA, DryB, Sm, Nv, Occ;
            public bool[] Geo, Quad, Cube;
            public int N;
        }

        private IEnumerator ReflP0r()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            _ao1c = ModField("_ao");
            _precip = ModField("_precip");
            var wet = ModField("_wet");
            var meter = ModField("_meter");
            var capture = ModField("_capture");
            var lightOn = ModConfig("Lighting", "Enabled");
            var aoQ = ModConfig("Lighting", "AmbientOcclusion");
            var giQ = ModConfig("Lighting", "ScreenSpaceGI");
            var wetOn = ModConfig("Weather", "Wetness");
            var snowOn = ModConfig("Weather", "FreshSnow");
            var wetRefl = ModConfig("Weather", "WetReflections");
            var L = _light1d?.GetType();
            bool loaded = clouds != null && _light1d != null && _ao1c != null && _precip != null && wet != null && meter != null && capture != null
                          && lightOn != null && aoQ != null && giQ != null && wetOn != null && snowOn != null && wetRefl != null
                          && L.GetField("LinearReflections") != null && L.GetField("ReflDebug") != null && L.GetProperty("ReflSkyNow") != null
                          && capture.GetType().GetProperty("CubeLinear") != null && UnitySingleton<WeatherSystem>.InstanceExists;
            Check("refl-p0r: the mod is loaded with its lighting, the linear reflections' switch, the capture's linear cube, wetness and the meter", loaded);
            if (!loaded) yield break;
            var W = wet.GetType();
            var M = meter.GetType();
            var hide = _precip.GetType().GetField("HideDrops");
            object Field(string f) => L.GetField(f).GetValue(_light1d);
            bool linWas = (bool)Field("Linear"), physWas = (bool)Field("Physical"), reflWas = (bool)Field("LinearReflections");
            string lightWas = lightOn.GetSerializedValue(), aoWas = aoQ.GetSerializedValue(), giWas = giQ.GetSerializedValue(),
                   wetWas = wetOn.GetSerializedValue(), snowWas = snowOn.GetSerializedValue(), wetReflWas = wetRefl.GetSerializedValue();
            float ts0 = Time.timeScale;
            Camera Cam() => ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            void Hold(Camera cam, float? stops) => M.GetMethod("Force").Invoke(meter, new object[] { cam, stops });
            _restore.Add(() =>
            {
                Time.timeScale = ts0;
                LightSet("LinearDebug", 0); LightSet("ReflDebug", 0); LightSet("LinearReflections", reflWas);
                LightSet("Physical", physWas); LightSet("Linear", linWas);
                AoForce(-1f);
                var c = Cam(); if (c) Hold(c, null);
                W.GetField("ForceLevel").SetValue(wet, -1f);
                W.GetField("ForceCover").SetValue(wet, -1f);
                hide.SetValue(_precip, false);
                lightOn.SetSerializedValue(lightWas); aoQ.SetSerializedValue(aoWas); giQ.SetSerializedValue(giWas);
                wetOn.SetSerializedValue(wetWas); snowOn.SetSerializedValue(snowWas); wetRefl.SetSerializedValue(wetReflWas);
                Force(clouds, null);
            });
            _restore.Insert(0, G3Teardown);
            lightOn.SetSerializedValue("true");
            if (aoQ.GetSerializedValue() == "Game") aoQ.SetSerializedValue("Medium");
            giQ.SetSerializedValue("Off");        // its history is noise between the frames compared
            snowOn.SetSerializedValue("false");   // the storm snows on 1.2: the same ground in every frame
            wetOn.SetSerializedValue("true");
            wetRefl.SetSerializedValue("Medium");
            LightSet("Linear", true); LightSet("Physical", true); LightSet("LinearReflections", true);
            bool winter = UnitySingleton<WeatherSystem>.Instance.GetDefaultRainingType() == WeatherRainingType.Snow;
            Info($"refl-p0r: the island's default raining type {(winter ? "snow (1.2)" : "rain (1.1)")}; the physical model on");

            var street = IslandSpots[1];
            var views = new[]
            {
                new ReflView { Name = "street-noon", Spot = street, Time = 90f, Gpu = true },
                new ReflView { Name = "village-golden", Spot = IslandSpots[0], Time = 174f },
                new ReflView { Name = "street-wet-noon", Spot = street, Time = 90f, Wet = true, Storm = true },
                new ReflView { Name = "street-wet-night", Spot = street, Time = 270f, Wet = true, Storm = true },
                new ReflView { Name = "museum", Spot = InteriorSpots[0], Time = 90f, Inside = true, Gpu = true },
            };
            bool stormOn = false;
            foreach (var v in views)
            {
                Time.timeScale = ts0;
                // The weather: clear, or the storm with its precipitation's drops hidden and the ground forced wet.
                if (v.Storm && !stormOn)
                {
                    yield return SetWeatherWhere("storm", w => w.data.bIsStorm);
                    Force(clouds, null);
                    stormOn = true;
                }
                else if (!v.Storm && (stormOn || v == views[0]))
                {
                    yield return ClearWeather();
                    Force(clouds, null);
                    stormOn = false;
                }
                W.GetField("ForceLevel").SetValue(wet, v.Wet ? 1f : -1f);
                W.GetField("ForceCover").SetValue(wet, v.Wet ? 0.97f : -1f);

                // An interior on its real floor (GoInside: the stand is under the museum's floor, and its rooms load only nearby).
                if (v.Inside) yield return GoInside(v.Spot);
                else
                {
                    yield return MoveTo(v.Spot.Stand, ground: true);
                    yield return Pin(v.Spot.Eye, v.Spot.Look);
                }
                yield return SetTimeAndWait(v.Time);
                if (v.Storm) yield return Until(() => PrecipState(Cam()).Amount > 0.5f, 60f);
                hide.SetValue(_precip, v.Storm);
                yield return Wait(5f);   // the lamps fade in, the indoor share eases, the meter settles
                var cam = Cam();
                if (!cam) { Check($"refl-p0r {v.Name}: player 1's camera exists", false); continue; }
                bool linear = G1On(cam);
                if (!linear)
                {
                    if (v.Inside) Skip($"refl-p0r {v.Name}: the reflections on the linear path", $"the linear path doesn't run here: {G1Why(cam)}");
                    else Check($"refl-p0r {v.Name}: the linear path runs", false, G1Why(cam));
                    continue;
                }
                var say = M.GetMethod("SayOf").Invoke(meter, new object[] { cam });
                float stops = (float)say.GetType().GetField("Item1").GetValue(say);
                if (float.IsNaN(stops)) stops = 0f;
                Hold(cam, stops);
                yield return Frames(10);
                ReflState(v.Name, cam, capture);
                if (v.Inside) ReflProbeCensus(v.Name, cam);
                Time.timeScale = 0f;   // cars and people stand still: the frames differ only by what's switched

                // Pictures, the game's look (the AO's own, the trace at Medium on the wet ground).
                yield return ReflPictures(v.Name);

                // Numbers.
                ReflNums n = null;
                yield return ReflMeasure(cam, v.Wet, wet, wetRefl, r => n = r);
                if (n == null) Check($"refl-p0r {v.Name}: the raw frames read back", false);
                else ReflJudge(v, n);

                if (v.Gpu) yield return ReflGpu(v.Name);
                Time.timeScale = ts0;
                Hold(cam, null);
                Unpin();
            }
            W.GetField("ForceLevel").SetValue(wet, -1f);
            W.GetField("ForceCover").SetValue(wet, -1f);
            hide.SetValue(_precip, false);
        }

        private void ReflState(string name, Camera cam, object capture)
        {
            var sky = LightGet<Vector4>("ReflSkyNow");
            var ground = LightGet<Color>("ReflGroundNow");
            float upX = LightGet<float>("SkyUpX");
            var capUp = (Color)capture.GetType().GetProperty("Up").GetValue(capture);
            bool fresh = LightGet<bool>("CaptureFresh");
            var lin = capture.GetType().GetProperty("CubeLinear").GetValue(capture) as RenderTexture;
            float inside = (float)_light1d.GetType().GetMethod("InsideOf").Invoke(_light1d, new object[] { cam });
            Info($"refl-p0r {name}: sky to x {sky.x:0.####} (saturation {sky.y:0.##}, cube {(sky.z > 0.5f ? "on" : "off")}), ground x ({ground.r:0.####}, {ground.g:0.####}, {ground.b:0.####}), " +
                 $"the sky's up card x {upX:0.####}, the capture's up irradiance {0.2126f * capUp.r + 0.7152f * capUp.g + 0.0722f * capUp.b:0.####} (fresh {fresh}, linear cube {(lin ? "made" : "none")}), " +
                 $"inside {inside:0.##}, time {ModTime.TimeOfDay:0.0}");
        }

        private static void ReflProbeCensus(string name, Camera cam)
        {
            var probes = UnityEngine.Object.FindObjectsOfType<ReflectionProbe>();
            var p = cam.transform.position;
            Info($"refl-p0r {name}: {probes.Length} reflection probes in the scenes; containing the camera: " +
                 $"{probes.Count(r => r.bounds.Contains(p))}; nearest: " +
                 string.Join("; ", probes.OrderBy(r => (r.transform.position - p).sqrMagnitude).Take(6).Select(r =>
                     $"'{r.name}' {r.mode} at {r.transform.position} size {r.size} box {r.boxProjection} blend {r.blendDistance} texture {(r.texture ? r.texture.name : "none")}")));
        }

        /// <summary>The old and new frames as screenshots, and the two side by side at half size (old left).</summary>
        private IEnumerator ReflPictures(string name)
        {
            LightSet("LinearReflections", false);
            yield return Frames(8);
            yield return Shot($"refl-{name}-old");
            yield return G13Grab();
            var oldTex = _g13Grab; _g13Grab = null;
            LightSet("LinearReflections", true);
            yield return Frames(8);
            yield return Shot($"refl-{name}-new");
            yield return G13Grab();
            var newTex = _g13Grab; _g13Grab = null;
            try
            {
                if (!oldTex || !newTex || oldTex.width != newTex.width || oldTex.height != newTex.height) { Info($"refl-p0r {name}: no side-by-side (the grabs failed)"); yield break; }
                int w = oldTex.width, h = oldTex.height, w2 = w / 2, h2 = h / 2;
                var a = oldTex.GetPixels32(); var b = newTex.GetPixels32();
                var px = new Color32[2 * w2 * h2];
                int changed = 0;
                for (int i = 0; i < a.Length; i++)
                    if (Mathf.Abs(a[i].r - b[i].r) > 2 || Mathf.Abs(a[i].g - b[i].g) > 2 || Mathf.Abs(a[i].b - b[i].b) > 2) changed++;
                for (int y = 0; y < h2; y++)
                for (int x = 0; x < 2 * w2; x++)
                {
                    var src = x < w2 ? a : b;
                    int sx = (x % w2) * 2, sy = y * 2;
                    int r = 0, g = 0, bl = 0;
                    for (int dy = 0; dy < 2; dy++)
                    for (int dx = 0; dx < 2; dx++)
                    {
                        var c = src[(sy + dy) * w + sx + dx];
                        r += c.r; g += c.g; bl += c.b;
                    }
                    px[y * 2 * w2 + x] = new Color32((byte)(r / 4), (byte)(g / 4), (byte)(bl / 4), 255);
                }
                SavePng($"refl-{name}-old-vs-new", 2 * w2, h2, px);
                Info($"refl-p0r {name}: {changed / (float)a.Length:P1} of the screen's pixels change by more than 2/255 (old to new); side by side in refl-{name}-old-vs-new.png");
            }
            finally
            {
                if (oldTex) UnityEngine.Object.Destroy(oldTex);
                if (newTex) UnityEngine.Object.Destroy(newTex);
            }
        }

        /// <summary>The raw frames: old, new, the reflected source, the classes, the path, old again (the noise); wet, the
        /// same pixels dry (new and old). The trace off on the wet ground, the AO held at 1.</summary>
        private IEnumerator ReflMeasure(Camera cam, bool isWet, object wet, BepInEx.Configuration.ConfigEntryBase wetRefl, Action<ReflNums> done)
        {
            var W = wet.GetType();
            LightSet("LinearDebug", G3Raw);
            AoForce(1f);
            if (isWet) wetRefl.SetSerializedValue("Off");
            var n = new ReflNums();
            Color[] b = null;
            int[] idx = null;
            bool ok = true;
            IEnumerator Grab(bool on, int debug, Action<Color[]> got)
            {
                LightSet("LinearReflections", on);
                LightSet("ReflDebug", debug);
                Color[] px = null;
                yield return G3Grab(cam, CameraEvent.AfterLighting, r => px = r);
                if (px == null || px.Length != cam.pixelWidth * cam.pixelHeight) { ok = false; got(null); yield break; }
                if (idx == null)
                {
                    int w = cam.pixelWidth, h = cam.pixelHeight;
                    var l = new List<int>(w * h / 4);
                    for (int y = 0; y < h; y += 2) for (int x = 0; x < w; x += 2) l.Add(y * w + x);
                    idx = l.ToArray();
                    n.N = idx.Length;
                }
                var sub = new Color[idx.Length];
                for (int i = 0; i < idx.Length; i++) sub[i] = px[idx[i]];
                got(sub);
            }
            float[] Lum(Color[] c) => c?.Select(p => 0.2126f * p.r + 0.7152f * p.g + 0.0722f * p.b).ToArray();
            try
            {
                yield return Grab(false, 0, c => b = c);
                if (b == null) { done(null); yield break; }
                n.B = Lum(b);
                yield return Grab(true, 0, c => n.A = Lum(c));
                yield return Grab(true, ReflDebugEnv, c => n.S = Lum(c));
                yield return Grab(true, ReflDebugClass, c =>
                {
                    if (c == null) return;
                    n.Sm = new float[n.N]; n.Nv = new float[n.N]; n.Occ = new float[n.N]; n.Geo = new bool[n.N];
                    for (int i = 0; i < n.N; i++)
                    {
                        float z = c[i].b - b[i].b;
                        n.Geo[i] = z > 0.5f;
                        n.Sm[i] = c[i].r - b[i].r; n.Nv[i] = c[i].g - b[i].g; n.Occ[i] = z - 1f;
                    }
                });
                yield return Grab(true, ReflDebugPath, c =>
                {
                    if (c == null) return;
                    n.Quad = new bool[n.N]; n.Cube = new bool[n.N];
                    for (int i = 0; i < n.N; i++) { n.Quad[i] = c[i].r - b[i].r > 0.5f; n.Cube[i] = c[i].g - b[i].g > 0.5f; }
                });
                yield return Grab(false, 0, c => n.B2 = Lum(c));
                if (isWet)
                {
                    W.GetField("ForceLevel").SetValue(wet, 0f);
                    yield return Frames(4);
                    yield return Grab(true, 0, c => n.DryA = Lum(c));
                    yield return Grab(false, 0, c => n.DryB = Lum(c));
                    W.GetField("ForceLevel").SetValue(wet, 1f);
                }
            }
            finally
            {
                LightSet("LinearDebug", 0); LightSet("ReflDebug", 0); LightSet("LinearReflections", true);
                AoForce(-1f);
                if (isWet) wetRefl.SetSerializedValue("Medium");
            }
            done(ok && n.A != null && n.S != null && n.Geo != null && n.Quad != null && n.B2 != null && (!isWet || (n.DryA != null && n.DryB != null)) ? n : null);
        }

        private static float ReflEnc(float x) => Mathf.Pow(1f - Mathf.Exp(-Mathf.Max(0f, x)), 1f / 2.2f);

        private static float ReflMedian(List<float> l)
        {
            if (l.Count == 0) return float.NaN;
            l.Sort();
            return l[l.Count / 2];
        }

        private static float ReflPct(List<float> l, float p)
        {
            if (l.Count == 0) return float.NaN;
            l.Sort();
            return l[Mathf.Clamp((int)(p * l.Count), 0, l.Count - 1)];
        }

        private void ReflJudge(ReflView v, ReflNums n)
        {
            string tag = $"refl-p0r {v.Name}";
            int geo = 0, noisy = 0, quadCube = 0, probe = 0, changed = 0;
            double addSum = 0, noiseSum = 0;
            int bad = 0; float worst = 0f;
            var roughX = new List<float>(); var roughScr = new List<float>();
            double roughAdd = 0, roughB = 0, smoothAdd = 0, smoothB = 0; int nRough = 0, nSmooth = 0;
            double grazR = 0, faceR = 0; int nGraz = 0, nFace = 0;
            for (int i = 0; i < n.N; i++)
            {
                if (!n.Geo[i]) continue;
                geo++;
                float b = n.B[i], a = n.A[i], env = n.S[i] - b, add = a - b;
                float noise = Mathf.Abs(n.B2[i] - b);
                noiseSum += noise;
                if (noise > 1e-4f + 0.001f * b) noisy++;
                if (n.Quad[i] && n.Cube[i]) quadCube++;
                if (!n.Quad[i]) probe++;
                if (add > 1e-4f + 2f * noise) changed++;
                addSum += add;
                // Bounded: what's added is at most the light reflected (the env debug's), x 1.0.
                float tol = 1e-4f + 0.01f * b + 2f * noise;
                if (add > env + tol) bad++;
                if (env > 1e-3f) worst = Mathf.Max(worst, add / env);
                float s = n.Sm[i], nv = n.Nv[i];
                if (s < 0.1f && nv > 0.3f && b > 1e-3f)
                {
                    nRough++; roughAdd += add; roughB += b;
                    roughX.Add(add / b);
                    float eb = ReflEnc(b);
                    if (eb > 1e-3f) roughScr.Add((ReflEnc(a) - eb) / eb);
                }
                if (s > 0.5f && b > 1e-4f)
                {
                    nSmooth++; smoothAdd += add; smoothB += b;
                    if (env > 1e-3f)
                    {
                        if (nv < 0.2f) { nGraz++; grazR += add / env; }
                        else if (nv > 0.5f) { nFace++; faceR += add / env; }
                    }
                }
            }
            // The debug frame's marks (1 + occlusion on every surface) come from our shader's linear branch only.
            Check($"{tag}: our reflections pass runs on the linear path (its debug frame marks the surfaces)", geo > 0, $"{geo} of {n.N} samples");
            if (geo == 0) return;
            float share(int k) => k / (float)geo;
            Info($"{tag}: {geo} geometry samples; {share(changed):P1} gain light, mean +{addSum / geo:0.#####} x; {share(noisy):P2} differ old to old (the noise); " +
                 $"the default reflection's quad with the sky cube {share(quadCube):P1}, a game probe's box {share(probe):P1}");
            Check($"{tag}: the new reflections add light (their mean over the surfaces above twice the noise's)", addSum / geo > Math.Max(1e-6, 2 * noiseSum / geo),
                  $"mean +{addSum / geo:0.######}, noise {noiseSum / geo:0.######}; {share(changed):P1} of the surfaces gain past the noise");
            if (!v.Inside)
                Check($"{tag}: outdoors the default reflection is the sky capture's linear cube (90% of the surfaces or more)", share(quadCube) >= 0.9f, $"{share(quadCube):P1}");
            Check($"{tag}: bounded, no surface gains more than the light it reflects x 1.0 (0.1% of the surfaces at most, past the noise)",
                  share(bad) <= 0.001f, $"{bad} of {geo} ({share(bad):P3}); the largest added / reflected {worst:0.###}");

            float rx = ReflMedian(roughX), rs = ReflMedian(roughScr), rs90 = ReflPct(roughScr, 0.9f);
            float gRough = roughB > 0 ? (float)(roughAdd / roughB) : float.NaN, gSmooth = smoothB > 0 ? (float)(smoothAdd / smoothB) : float.NaN;
            Info($"{tag}: rough ground (smoothness under 0.1, n.v over 0.3, {nRough} samples): light +{rx:P2} median, on screen +{rs:P2} median, +{rs90:P2} at the 90th percentile; " +
                 $"overall gain rough {gRough:P2}, smooth (over 0.5, {nSmooth} samples) {gSmooth:P2}; smooth reflectance (added / reflected) grazing {(nGraz > 0 ? grazR / nGraz : double.NaN):0.###} ({nGraz}), facing {(nFace > 0 ? faceR / nFace : double.NaN):0.###} ({nFace})");
            if (!v.Wet && !v.Inside)
            {
                if (nRough >= 500) Check($"{tag}: dry rough ground barely changes (on screen, median under 3%)", rs < 0.03f, $"+{rs:P2} (light +{rx:P2})");
                else Skip($"{tag}: dry rough ground barely changes", $"{nRough} rough samples");
            }
            if (nSmooth >= 200 && nRough >= 200)
                Check($"{tag}: smooth surfaces gain more than rough ones (their gain 2x or more)", gSmooth >= 2f * gRough, $"smooth {gSmooth:P2}, rough {gRough:P2}");
            else Skip($"{tag}: smooth surfaces gain more than rough ones", $"{nSmooth} smooth, {nRough} rough samples");
            if (nGraz >= 100 && nFace >= 100)
                Check($"{tag}: smooth surfaces reflect more at a grazing view than facing (the Fresnel)", grazR / nGraz > faceR / nFace,
                      $"grazing {grazR / nGraz:0.###}, facing {faceR / nFace:0.###}");

            if (!v.Wet) return;
            // The puddle where the trace misses (the trace off) against the same pixels dry, by n.v.
            float[] edges = { 0f, 0.1f, 0.2f, 0.3f, 0.5f, 1.01f };
            var binsNew = Enumerable.Range(0, 5).Select(_ => new List<float>()).ToArray();
            var binsOld = Enumerable.Range(0, 5).Select(_ => new List<float>()).ToArray();
            var newG = new List<float>(); var oldG = new List<float>();
            int water = 0;
            for (int i = 0; i < n.N; i++)
            {
                if (!n.Geo[i] || n.Sm[i] < 0.9f) continue;
                water++;
                float dA = n.DryA[i], dB = n.DryB[i];
                if (dA < 1e-4f || dB < 1e-4f) continue;
                float rn = n.A[i] / dA, ro = n.B[i] / dB, nv = n.Nv[i];
                for (int k = 0; k < 5; k++) if (nv >= edges[k] && nv < edges[k + 1]) { binsNew[k].Add(rn); binsOld[k].Add(ro); }
                if (nv < 0.3f) { newG.Add(rn); oldG.Add(ro); }
            }
            float mNew = ReflMedian(newG), mOld = ReflMedian(oldG);
            int darkNew = newG.Count(r => r < 1f), darkOld = oldG.Count(r => r < 1f);
            Info($"{tag}: standing water (smoothness over 0.9) {water} samples; wet / dry by n.v, new (old): " +
                 string.Join(", ", Enumerable.Range(0, 5).Select(k => $"{edges[k]:0.0}-{Mathf.Min(1f, edges[k + 1]):0.0} {ReflMedian(binsNew[k]):0.###} ({ReflMedian(binsOld[k]):0.###}) n {binsNew[k].Count}")) +
                 $"; grazing (n.v under 0.3) median {mNew:0.###} new, {mOld:0.###} old; darker than dry {(newG.Count > 0 ? darkNew / (float)newG.Count : float.NaN):P1} new, {(oldG.Count > 0 ? darkOld / (float)oldG.Count : float.NaN):P1} old");
            if (newG.Count < 200) { Skip($"{tag}: the puddle where the trace misses is no darker than the dry road", $"{newG.Count} grazing water samples in view"); return; }
            if (v.Time < 200f)
                Check($"{tag}: the puddle where the trace misses is no darker than the dry road (grazing, n.v under 0.3, median wet / dry 1.0 or more)",
                      mNew >= 1f, $"{mNew:0.###} (old {mOld:0.###})");
            else Info($"{tag}: at night the dry road is lamp-lit and a puddle mirrors the night sky: wet / dry {mNew:0.###} (old {mOld:0.###}), reported, not checked");
        }

        private IEnumerator ReflGpu(string name)
        {
            GpuResult on = null, off = null;
            LightSet("LinearReflections", true);
            yield return GpuProfile($"refl {name} new", r => on = r);
            LightSet("LinearReflections", false);
            yield return GpuProfile($"refl {name} old", r => off = r);
            LightSet("LinearReflections", true);
            if (!_gpuReady || on == null || off == null || on.Frames == 0 || off.Frames == 0)
            {
                Skip($"refl-p0r {name}: the reflections pass's GPU time", $"the D3D11 timer: {D3DTimer.Error ?? "no frames"}");
                yield break;
            }
            const string span = "BeforeReflections>AfterReflections";
            double a = on.Of(span), b = off.Of(span);
            Info($"refl-p0r {name}: the reflections pass {a:0.000} ms new, {b:0.000} ms old (+{a - b:0.000}); GPU {on.GpuMs:0.00} / {off.GpuMs:0.00} ms, frame {on.FrameMs:0.00} / {off.FrameMs:0.00} ms");
            Check($"refl-p0r {name}: the reflections pass costs at most 0.3 ms more than before (one full-screen pass's worth)", a - b <= 0.3, $"+{a - b:0.000} ms");
        }
    }
}
