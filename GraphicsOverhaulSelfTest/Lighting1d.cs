// Graphics Overhaul self-test, mode light-1d: the lighting plan's step 1d, the sky capture (SkyCapture.cs, Sky.shader's
// capture passes). Checks, in order:
//   1. It runs: the capture renews (its version climbs), with the clouds in it.
//   2. Its faces point the right way: its reflection cube (the screen's colours) against Unity's own cube capture of the same
//      sky (Camera.RenderToCubemap), with the mod's clouds off so the game's cloud cubemap gives both the same shapes; each
//      face also against its mirrors, transpose and half-turn (a mirror is the likely mistake), and each mirror must be
//      visible on some face, or the test couldn't have told.
//   3. The SH against the light model's own sky (the lookup) on a cloudless sky (SkyOnly), at noon and dusk: the same
//      light in every direction, give or take the horizon's haze.
//   4. Per mood and time, the approved look without the capture ("a": the model's sky, the game's reflection) against the
//      capture's ("b"): the cards (the light from above must stay the model's; the light on walls, four ways, is logged) and
//      a shot each.
//   4b. The screen with the capture running against paused (the capture borrows the screen's cloud renderer): the pixels
//      and the whole frame's time.
//   5. The reflection: the capture's cube per camera outdoors, fading to none indoors (hospital, museum), the game's
//      settings back after each camera.
//   6. Its GPU time per frame (T7's D3D11 timer around the capture's own buffers), one face a frame and all six.
//   7. Split-screen: one capture, both cameras reflect it.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Configuration;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private object _cap1d, _light1d;
        private ModCameraHook _reflHook;
        private readonly Dictionary<Camera, (DefaultReflectionMode Mode, Texture Tex, float Intensity, int Frame)> _refl1d =
            new Dictionary<Camera, (DefaultReflectionMode, Texture, float, int)>();
        private readonly Dictionary<Camera, SphericalHarmonicsL2> _probe1d = new Dictionary<Camera, SphericalHarmonicsL2>();

        private T CapGet<T>(string name) => (T)_cap1d.GetType().GetProperty(name).GetValue(_cap1d);
        private void CapSet(string field, object v) => _cap1d.GetType().GetField(field).SetValue(_cap1d, v);
        private void LightSet(string field, object v) => _light1d.GetType().GetField(field).SetValue(_light1d, v);
        private T LightGet<T>(string name) => (T)_light1d.GetType().GetProperty(name).GetValue(_light1d);
        private float Outdoor1d(Camera cam) => cam ? (float)_light1d.GetType().GetMethod("OutdoorOf").Invoke(_light1d, new object[] { cam }) : -1f;

        private IEnumerator Light1d()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            ShadowsOff();   // step 1e came later: this test's baselines are without it
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            _cap1d = ModField("_capture");
            var cloudsOn = ModConfig("Clouds", "Enabled");
            var lightOn = ModConfig("Lighting", "Enabled");
            var capQ = ModConfig("Lighting", "SkyCapture");
            bool loaded = _skyMode != null && clouds != null && _light1d != null && _cap1d != null && cloudsOn != null && lightOn != null && capQ != null;
            Check("light-1d: the mod is loaded with its clouds, lighting and sky capture", loaded);
            if (!loaded) yield break;
            string modeWas = _skyMode.GetSerializedValue(), cloudsWas = cloudsOn.GetSerializedValue(), lightWas = lightOn.GetSerializedValue(), capWas = capQ.GetSerializedValue();
            _restore.Add(() =>
            {
                CapSet("SkyOnly", false); CapSet("FacesPerFrame", 1); CapSet("TimingHook", null); CapSet("Paused", false); CapSet("IntervalOverride", 0);
                capQ.SetSerializedValue(capWas);
                LightSet("UseCapture", true); LightSet("UseCaptureReflection", true);
                _skyMode.SetSerializedValue(modeWas); cloudsOn.SetSerializedValue(cloudsWas); lightOn.SetSerializedValue(lightWas);
                Force(clouds, null);
            });
            _reflHook = ModCameras.OnBeforeRender(this, "light-1d reflection probe", c =>
            {
                if (!c.Camera) return;
                _refl1d[c.Camera] = (RenderSettings.defaultReflectionMode, RenderSettings.customReflectionTexture, RenderSettings.reflectionIntensity, Time.frameCount);
                _probe1d[c.Camera] = RenderSettings.ambientProbe;
            }, 100);
            _restore.Insert(0, () => { _reflHook?.Dispose(); _reflHook = null; });
            cloudsOn.SetSerializedValue("true");
            yield return SetMode("Overhaul");
            lightOn.SetSerializedValue("true");
            capQ.SetSerializedValue("Medium");
            CapSet("IntervalOverride", 1);   // a face every frame, as the checks below assume (Medium renews every other frame)
            yield return ClearWeather();
            var village = IslandSpots[0];
            var sea = SkySpots[1];
            var cloudy = CloudMoods.First(m => m.Name == "cloudy").Mood;

            yield return Guard("light-1d runs", CapRuns(clouds, village, cloudy), 120f);
            yield return Guard("light-1d orientation", CapOrientation(cloudsOn, village), 180f);
            yield return Guard("light-1d SH", CapSh(clouds, village), 180f);
            yield return Guard("light-1d moods", CapMoods(clouds, village, sea), 600f);
            yield return Guard("light-1d screen", CapScreen(clouds, village, cloudy), 240f);
            yield return Guard("light-1d reflection", CapReflection(clouds, cloudy), 300f);
            yield return Guard("light-1d levels", CapLevels(capQ, clouds, village, cloudy), 120f);
            yield return Guard("light-1d cost", CapCost(clouds, village, cloudy), 300f);
            yield return Guard("light-1d split", CapSplit(clouds, sea, cloudy), 300f);
            Unpin();
        }

        // ---- 1. it runs ----

        private IEnumerator CapRuns(object clouds, Spot s, float[] mood)
        {
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            yield return MoveTo(s.Stand);
            yield return Pin(s.Eye, s.Look);
            Force(clouds, mood);
            yield return Wait(2f);
            int v0 = CapGet<int>("Version"), f0 = Time.frameCount;
            yield return Wait(1f);
            int v1 = CapGet<int>("Version"), frames = Time.frameCount - f0;
            var atlas = CapGet<RenderTexture>("Atlas");
            var cube = CapGet<RenderTexture>("Cube");
            Info($"light-1d runs: version {v0} -> {v1} in 1 s, clouds in it {CapGet<bool>("HadClouds")}, main-thread {CapGet<float>("CpuMs"):0.###} ms this frame; {Prop(_light1d, "Raw")}");
            // One face a frame: a capture every 6 frames; a readback still in flight skips one, so at least a third of that.
            Check("light-1d runs: the capture renews (at least a third of one per six frames)", v1 - v0 >= Mathf.Max(1, frames / 18) && atlas && cube,
                $"{v1 - v0} new captures in {frames} frames; atlas {(atlas ? $"{atlas.width}x{atlas.height}" : "none")}, cube {(cube ? $"{cube.width}" : "none")}");
            Check("light-1d runs: the clouds are in it and the lighting uses it", CapGet<bool>("HadClouds") && LightGet<bool>("CaptureUsed"),
                $"clouds {CapGet<bool>("HadClouds")}, used {LightGet<bool>("CaptureUsed")}");
            if (atlas) yield return SaveAtlas(atlas, "capture-atlas-cloudy-noon", false);   // the screen's colours
        }

        /// <summary>The atlas (linear radiance) as a PNG, through the screen's curve roughly (1 - exp(-L)), gamma 2.2.</summary>
        private IEnumerator SaveAtlas(RenderTexture atlas, string file, bool linear)
        {
            var req = AsyncGPUReadback.Request(atlas, 0, TextureFormat.RGBAFloat);
            while (!req.done) yield return null;
            if (req.hasError) yield break;
            var d = req.GetData<Color>();
            var px = new Color32[d.Length];
            for (int i = 0; i < d.Length; i++)
            {
                var c = d[i];
                if (linear) c = new Color(1f - Mathf.Exp(-1.5f * c.r), 1f - Mathf.Exp(-1.5f * c.g), 1f - Mathf.Exp(-1.5f * c.b));
                px[i] = new Color(Mathf.Pow(Mathf.Clamp01(c.r), linear ? 1f / 2.2f : 1f), Mathf.Pow(Mathf.Clamp01(c.g), linear ? 1f / 2.2f : 1f), Mathf.Pow(Mathf.Clamp01(c.b), linear ? 1f / 2.2f : 1f), 1f);
            }
            SavePng(file, atlas.width, atlas.height, px);
        }

        // ---- 2. orientation: the capture's cube against Unity's ----

        private IEnumerator CapOrientation(ConfigEntryBase cloudsOn, Spot s)
        {
            if (ModTime.HasCycle) yield return SetTimeAndWait(150f);   // the sun low: a bright side, the haze, the game's clouds
            yield return MoveTo(s.Stand);
            yield return Pin(s.Eye, s.Look);
            cloudsOn.SetSerializedValue("false");   // the game's cloud cubemap shows in both: shapes to line up
            try
            {
                yield return Wait(2f);
                var cam = Cam1();
                var cube = CapGet<RenderTexture>("Cube");
                if (!cam || !cube) { Check("light-1d orientation: a camera and the capture's cube", false); yield break; }
                int n = cube.width;
                var go = new GameObject("GO 1d reference capture") { hideFlags = HideFlags.HideAndDontSave };
                var rc = go.AddComponent<Camera>();
                rc.enabled = false;
                rc.clearFlags = CameraClearFlags.Skybox;
                rc.cullingMask = 0;
                rc.allowMSAA = false;
                rc.allowHDR = true;
                rc.nearClipPlane = 0.3f;
                rc.farClipPlane = 1000f;
                go.transform.position = cam.transform.position;
                var refCube = new RenderTexture(n, n, 16, RenderTextureFormat.ARGBHalf) { dimension = TextureDimension.Cube, hideFlags = HideFlags.HideAndDontSave };
                refCube.Create();
                var face = new RenderTexture(n, n, 0, RenderTextureFormat.ARGBHalf) { hideFlags = HideFlags.HideAndDontSave };
                face.Create();
                try
                {
                    bool ok = rc.RenderToCubemap(refCube, 63);
                    yield return Frames(14);   // a fresh capture from the same moment
                    cube = CapGet<RenderTexture>("Cube");
                    var mine = new Color[6][]; var refs = new Color[6][];
                    for (int f = 0; f < 6; f++)
                    {
                        Graphics.CopyTexture(cube, f, 0, face, 0, 0);
                        Color[] a = null;
                        yield return ReadFloat(face, r => a = r);
                        Graphics.CopyTexture(refCube, f, 0, face, 0, 0);
                        Color[] b = null;
                        yield return ReadFloat(face, r => b = r);
                        mine[f] = a; refs[f] = b;
                    }
                    var sheet = new Color32[n * 6 * n * 2];
                    int good = 0;
                    var alts = new (string Name, Func<int, int, int> Idx)[]
                    {
                        ("mirrored across", (x, y) => y * n + (n - 1 - x)),
                        ("mirrored up", (x, y) => (n - 1 - y) * n + x),
                        ("transposed", (x, y) => x * n + y),
                        ("half-turned", (x, y) => (n - 1 - y) * n + (n - 1 - x)),
                    };
                    var told = new int[alts.Length];
                    var detail = new System.Text.StringBuilder();
                    for (int f = 0; f < 6; f++)
                    {
                        if (mine[f] == null || refs[f] == null) continue;
                        float Mean(Func<int, int, int> idx)
                        {
                            double sum = 0;
                            for (int y = 0; y < n; y++)
                            for (int x = 0; x < n; x++)
                                sum += Mathf.Abs(Lum(Clamp01(mine[f][idx(x, y)])) - Lum(Clamp01(refs[f][y * n + x])));
                            return (float)(sum / (n * n));
                        }
                        float direct = Mean((x, y) => y * n + x);
                        bool faceOk = direct < 0.03f;
                        detail.Append($"[face {f}: {direct:0.###} (");
                        for (int a = 0; a < alts.Length; a++)
                        {
                            float d = Mean(alts[a].Idx);
                            if (d > 0.02f) { told[a]++; if (!(direct < 0.5f * d)) faceOk = false; }
                            detail.Append($"{(a > 0 ? ", " : "")}{alts[a].Name} {d:0.###}");
                        }
                        detail.Append(")] ");
                        if (faceOk) good++;
                        for (int y = 0; y < n; y++)
                        for (int x = 0; x < n; x++)
                        {
                            sheet[y * n * 6 + f * n + x] = (Color32)Clamp01(mine[f][y * n + x]);
                            sheet[(y + n) * n * 6 + f * n + x] = (Color32)Clamp01(refs[f][y * n + x]);
                        }
                    }
                    SavePng("capture-orientation-mine-over-unity", n * 6, n * 2, sheet);
                    string toldText = string.Join(", ", alts.Select((a, k) => $"{a.Name} on {told[k]}"));
                    Info($"light-1d orientation: Unity's cube capture ran {ok}; mean luminance difference per face, and against the face's mirrors, transpose and half-turn: {detail}; faces that could tell each: {toldText}");
                    Check("light-1d orientation: every face of the capture's cube matches Unity's own capture of the sky, and not its mirrors (each mirror visible on two faces or more)",
                        good == 6 && told[0] >= 2 && told[1] >= 2, $"{good} of 6 faces match; faces that could tell: {toldText}; {detail}");
                }
                finally
                {
                    refCube.Release(); UnityEngine.Object.Destroy(refCube);
                    face.Release(); UnityEngine.Object.Destroy(face);
                    UnityEngine.Object.Destroy(go);
                }
            }
            finally { cloudsOn.SetSerializedValue("true"); }
        }

        private static Color Clamp01(Color c) => new Color(Mathf.Clamp01(c.r), Mathf.Clamp01(c.g), Mathf.Clamp01(c.b), 1f);
        private static float Lum(Color c) => 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;

        private static IEnumerator ReadFloat(RenderTexture rt, Action<Color[]> done)
        {
            var req = AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBAFloat);
            while (!req.done) yield return null;
            done(req.hasError ? null : req.GetData<Color>().ToArray());
        }

        // ---- 3. the SH against the model's own sky, cloudless ----

        private IEnumerator CapSh(object clouds, Spot s)
        {
            Force(clouds, CloudMoods.First(m => m.Name == "fair").Mood);
            yield return MoveTo(s.Stand);
            yield return Pin(s.Eye, s.Look);
            CapSet("SkyOnly", true);
            try
            {
                foreach (var t in new[] { 90f, 170f })
                {
                    if (ModTime.HasCycle) yield return SetTimeAndWait(t);
                    yield return Wait(2f);
                    var model = LightGet<SphericalHarmonicsL2>("ModelSky");
                    var cap = LightGet<SphericalHarmonicsL2>("CaptureSky");
                    var sun = ModTime.Sun;
                    var sd = sun ? -sun.transform.forward : Vector3.up;
                    var h = new Vector3(sd.x, 0f, sd.z);
                    h = h.sqrMagnitude > 1e-6f ? h.normalized : Vector3.forward;
                    var side = new Vector3(-h.z, 0f, h.x);
                    float c10 = Mathf.Cos(10f * Mathf.Deg2Rad), s10 = Mathf.Sin(10f * Mathf.Deg2Rad);
                    var names = new[] { "up", "toward the sun, 10 degrees up", "away, 10 up", "across, 10 up", "toward the sun, 45 up" };
                    var dirs = new[] { Vector3.up, (h * c10 + Vector3.up * s10).normalized, (-h * c10 + Vector3.up * s10).normalized, (side * c10 + Vector3.up * s10).normalized, (h + Vector3.up).normalized };
                    var em = new Color[dirs.Length]; var ec = new Color[dirs.Length];
                    model.Evaluate(dirs, em);
                    cap.Evaluate(dirs, ec);
                    float worst = 0f;
                    var detail = new System.Text.StringBuilder();
                    for (int i = 0; i < dirs.Length; i++)
                    {
                        float r = Lum(em[i]) > 1e-6f ? Lum(ec[i]) / Lum(em[i]) : float.NaN;
                        float off = r > 0f ? Mathf.Abs(Mathf.Log(r)) : float.PositiveInfinity;   // NaN and negatives fail
                        if (!(off <= worst)) worst = off;
                        detail.Append($"[{names[i]}: model {Fmt3(em[i])}, capture {Fmt3(ec[i])}, ratio {r:0.##}] ");
                    }
                    Info($"light-1d SH at {t:0} (cloudless): {detail}; {Prop(_light1d, "Raw")}");
                    Check($"light-1d SH at {t:0}: the cloudless capture lights every direction within 30% of the model's sky",
                        LightGet<bool>("CaptureUsed") && worst < Mathf.Log(1.3f), $"worst ratio off by a factor {Mathf.Exp(worst):0.##}; {detail}");
                }
            }
            finally { CapSet("SkyOnly", false); }
        }

        private static string Fmt3(Color c) => $"({c.r:0.###}, {c.g:0.###}, {c.b:0.###})";

        // ---- 4. per mood and time, the model's sky against the capture's ----

        private IEnumerator CapMoods(object clouds, Spot village, Spot sea)
        {
            var cases = new List<(string Name, Spot Where, float Time, string Mood)>
            {
                ("village-fair-noon", village, 90f, "fair"),
                ("village-cloudy-noon", village, 90f, "cloudy"),
                ("village-overcast-noon", village, 90f, "overcast"),
                ("village-storm-noon", village, 90f, "storm"),
                ("sea-cloudy-dusk", sea, 175f, "cloudy"),
                ("village-cloudy-night", village, 270f, "cloudy"),
            };
            int k = 0;
            foreach (var cs in cases)
            {
                k++;
                if (ModTime.HasCycle) yield return SetTimeAndWait(cs.Time);
                yield return MoveTo(cs.Where.Stand);
                yield return Pin(cs.Where.Eye, cs.Where.Look);
                Force(clouds, CloudMoods.First(m => m.Name == cs.Mood).Mood);
                var cards = new Color[2, 3];
                var walls = new float[2][];
                for (int ab = 0; ab < 2; ab++)
                {
                    LightSet("UseCapture", ab == 1);
                    LightSet("UseCaptureReflection", ab == 1);
                    yield return Wait(2.5f);
                    NeutralLuts();
                    cards[ab, 0] = (Color)Prop(_light1d, "AmbientUpCard");
                    cards[ab, 1] = (Color)Prop(_light1d, "AmbientDownCard");
                    cards[ab, 2] = (Color)Prop(_light1d, "SunCard");
                    var cam = Cam1();
                    if (cam && _probe1d.TryGetValue(cam, out var probe))
                    {
                        var dirs = new[] { Vector3.forward, Vector3.right, Vector3.back, Vector3.left };
                        var sides = new Color[4];
                        probe.Evaluate(dirs, sides);
                        walls[ab] = sides.Select(Lum).ToArray();
                    }
                    Info($"light-1d {cs.Name} {(ab == 0 ? "a model" : "b capture")}: up {Fmt3(cards[ab, 0])}, down {Fmt3(cards[ab, 1])}, sun {Fmt3(cards[ab, 2])}; {Prop(_light1d, "Raw")}");
                    yield return Hold($"1D {cs.Name.ToUpper()}: {(ab == 0 ? "THE MODEL'S SKY" : "THE CAPTURE'S")}");
                    yield return Shot($"l1d{k:00}-{cs.Name}-{(ab == 0 ? "a-model" : "b-capture")}");
                }
                LightSet("UseCapture", true);
                LightSet("UseCaptureReflection", true);
                if (walls[0] != null && walls[1] != null)
                    Info($"light-1d {cs.Name}: the ambient on walls facing north, east, south, west (the camera's probe): model " +
                         $"{string.Join(" ", walls[0].Select(v => v.ToString("0.###")))}, capture {string.Join(" ", walls[1].Select(v => v.ToString("0.###")))}, " +
                         $"ratio {string.Join(" ", walls[0].Zip(walls[1], (a, b) => a > 1e-6f ? (b / a).ToString("0.##") : "-"))}");
                float upDiff = Mathf.Abs(Lum(cards[0, 0]) - Lum(cards[1, 0]));
                Check($"light-1d {cs.Name}: the capture changes the ambient's colour and direction, not its light from above", upDiff < 0.02f,
                    $"up card luminance {Lum(cards[0, 0]):0.###} against {Lum(cards[1, 0]):0.###}");
            }
        }

        // ---- 4b. the screen, capture running against paused ----

        private IEnumerator CapScreen(object clouds, Spot s, float[] mood)
        {
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            yield return MoveTo(s.Stand);
            yield return Pin(s.Eye, s.Look);
            Force(clouds, mood);
            // Neither result in use, so running and paused can differ only by what the capture does to the screen's work.
            LightSet("UseCapture", false);
            LightSet("UseCaptureReflection", false);
            int vs0 = QualitySettings.vSyncCount, fps0 = Application.targetFrameRate;
            try
            {
                yield return Wait(2f);
                NeutralLuts();
                // Pixels: paused, running, paused, on three frames in a row. The clouds move a little each frame, so the
                // running frame may differ from the first paused one by no more than the second paused one does.
                var worst = new System.Text.StringBuilder();
                bool pixelsOk = true;
                for (int rep = 0; rep < 3; rep++)
                {
                    Texture2D p1 = null, r = null, p2 = null;
                    CapSet("Paused", true);
                    yield return Frames(3);
                    yield return Capture(t => p1 = t);
                    CapSet("Paused", false);
                    yield return null;
                    yield return Capture(t => r = t);
                    CapSet("Paused", true);
                    yield return null;
                    yield return Capture(t => p2 = t);
                    CapSet("Paused", false);
                    if (!p1 || !r || !p2) { pixelsOk = false; worst.Append("[a grab failed] "); }
                    else
                    {
                        var a = p1.GetPixels32(); var b = r.GetPixels32(); var c = p2.GetPixels32();
                        double dr = 0, dp = 0, drSky = 0, dpSky = 0;
                        int w = p1.width, h = p1.height, skyN = 0;
                        for (int i = 0; i < a.Length; i++)
                        {
                            float er = (Mathf.Abs(a[i].r - b[i].r) + Mathf.Abs(a[i].g - b[i].g) + Mathf.Abs(a[i].b - b[i].b)) / 765f;
                            float ep = (Mathf.Abs(a[i].r - c[i].r) + Mathf.Abs(a[i].g - c[i].g) + Mathf.Abs(a[i].b - c[i].b)) / 765f;
                            dr += er; dp += ep;
                            if (i / w >= h * 2 / 3) { drSky += er; dpSky += ep; skyN++; }   // rows start at the bottom: the top third
                        }
                        dr /= a.Length; dp /= a.Length; drSky /= Math.Max(1, skyN); dpSky /= Math.Max(1, skyN);
                        bool ok = dr <= dp + 0.003 && drSky <= dpSky + 0.003;
                        pixelsOk &= ok;
                        worst.Append($"[running {dr:0.0000} (top third {drSky:0.0000}) against paused-to-paused {dp:0.0000} ({dpSky:0.0000})] ");
                    }
                    foreach (var t in new[] { p1, r, p2 }) if (t) UnityEngine.Object.Destroy(t);
                }
                Info($"light-1d screen: mean pixel difference from the first paused frame: {worst}");
                Check("light-1d screen: the capture running leaves the screen as it is paused (within one frame's cloud motion)", pixelsOk, worst.ToString());

                // The whole frame's time: blocks of 120 frames, paused and running in turn, vSync off.
                QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1;
                var paused = new List<float>(); var running = new List<float>();
                for (int block = 0; block < 6; block++)
                {
                    bool run = block % 2 == 1;
                    CapSet("Paused", !run);
                    yield return Frames(20);
                    var dts = new List<float>();
                    for (int i = 0; i < 120; i++) { yield return null; dts.Add(Time.unscaledDeltaTime * 1000f); }
                    dts.Sort();
                    (run ? running : paused).Add(dts[dts.Count / 2]);
                }
                CapSet("Paused", false);
                float mp = paused.Average(), mr = running.Average();
                Info($"light-1d screen: whole frame, median per block: paused {string.Join(" ", paused.Select(v => v.ToString("0.00")))} ms, running {string.Join(" ", running.Select(v => v.ToString("0.00")))} ms; the capture adds {mr - mp:0.00} ms");
                Check("light-1d screen: the capture adds under 0.75 ms to the whole frame", mr - mp < 0.75f, $"paused {mp:0.00} ms, running {mr:0.00} ms");
            }
            finally
            {
                QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0;
                CapSet("Paused", false);
                LightSet("UseCapture", true);
                LightSet("UseCaptureReflection", true);
            }
        }

        // ---- 5. the reflection, outdoors and in ----

        private IEnumerator CapReflection(object clouds, float[] mood)
        {
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            Force(clouds, mood);
            var spots = new List<(string Name, Vector3 Stand, Vector3 Eye, Vector3 Look, string Scene)>
            {
                ("village street (outdoors)", IslandSpots[1].Stand, IslandSpots[1].Eye, IslandSpots[1].Look, null),
                ("hospital (indoor flag)", new Vector3(-179.8f, 50.7f, 21.1f), new Vector3(-154f, 43f, 23f), new Vector3(-154f, 43f, 33f), "WobblyIsland_Special_City_Hospital"),
                ("museum (ambient area)", new Vector3(-627f, 53f, -286f), new Vector3(-630.2f, 71.9f, -286.2f), new Vector3(-620f, 71.9f, -286.2f), null),
            };
            foreach (var sp in spots)
            {
                yield return MoveTo(sp.Stand, ground: sp.Scene == null);
                if (sp.Scene != null)
                {
                    float t0 = Time.realtimeSinceStartup;
                    while (!SceneLoaded(sp.Scene) && Time.realtimeSinceStartup - t0 < 30f) yield return null;
                }
                yield return Pin(sp.Eye, sp.Look);
                yield return Wait(2f);
                var cam = Cam1();
                bool outdoors = sp.Name.Contains("outdoors");
                float tw = Time.realtimeSinceStartup;
                while (Time.realtimeSinceStartup - tw < 8f && Outdoor1d(cam) != (outdoors ? 1f : 0f)) yield return null;
                Info($"light-1d reflection {sp.Name}: the lighting's outdoor weight {Outdoor1d(cam):0.###} after {2f + Time.realtimeSinceStartup - tw:0.#} s");
                var cube = CapGet<RenderTexture>("Cube");
                float gameIntensity = RenderSettings.reflectionIntensity;   // between cameras: the game's
                var gameMode = RenderSettings.defaultReflectionMode;
                (DefaultReflectionMode Mode, Texture Tex, float Intensity, int Frame) r = default;
                bool seen = cam && _refl1d.TryGetValue(cam, out r) && Time.frameCount - r.Frame < 5;
                Info($"light-1d reflection {sp.Name}: in the camera's render mode {r.Mode}, cube {(r.Tex == cube ? "the capture's" : r.Tex ? r.Tex.name : "none")}, intensity {r.Intensity:0.###}; between cameras mode {gameMode}, intensity {gameIntensity:0.###}");
                Check($"light-1d reflection {sp.Name}: {(outdoors ? "the capture's cube at the game's intensity" : "the sky reflection faded out")}, and the game's settings back between cameras",
                    seen && r.Mode == DefaultReflectionMode.Custom && r.Tex == cube && gameMode != DefaultReflectionMode.Custom &&
                    (outdoors ? Mathf.Abs(r.Intensity - gameIntensity) < 1e-3f : r.Intensity < 1e-3f),
                    $"seen {seen}, mode {r.Mode}, intensity {r.Intensity:0.###} (the game's {gameIntensity:0.###}), between cameras {gameMode}");
                NeutralLuts();
                yield return Hold($"1D REFLECTION: {sp.Name.ToUpper()}");
                yield return Shot($"l1d-refl-{sp.Name.Split(' ')[0]}");
            }
        }

        // ---- 5b. the setting's levels ----

        private IEnumerator CapLevels(ConfigEntryBase capQ, object clouds, Spot s, float[] mood)
        {
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            yield return MoveTo(s.Stand);
            yield return Pin(s.Eye, s.Look);
            Force(clouds, mood);
            CapSet("IntervalOverride", 0);
            try
            {
                foreach (var level in new[] { "Low", "Medium", "High", "Off" })
                {
                    capQ.SetSerializedValue(level);
                    yield return Frames(10);   // a readback still in flight from the last level lands first
                    int v0 = CapGet<int>("Version"), f0 = Time.frameCount;
                    yield return Wait(3f);   // past the lighting's 2 s freshness limit, for Off
                    int v1 = CapGet<int>("Version"), frames = Time.frameCount - f0;
                    var cam = Cam1();
                    (DefaultReflectionMode Mode, Texture Tex, float Intensity, int Frame) r = default;
                    bool seen = cam && _refl1d.TryGetValue(cam, out r) && Time.frameCount - r.Frame < 5;
                    bool used = LightGet<bool>("CaptureUsed"), hadClouds = CapGet<bool>("HadClouds"), reflects = seen && r.Mode == DefaultReflectionMode.Custom;
                    Info($"light-1d level {level}: {v1 - v0} captures in {frames} frames, clouds in it {hadClouds}, the lighting uses it {used}, the camera reflects it {reflects}");
                    bool ok = level == "Off" ? v1 == v0 && !used && seen && !reflects
                        : level == "Low" ? v1 > v0 && !hadClouds && used && reflects
                        : v1 - v0 >= Mathf.Max(1, frames / (level == "High" ? 18 : 36)) && hadClouds && used && reflects;
                    Check($"light-1d level {level}: {(level == "Off" ? "no capture; the model's sky light and the game's reflection" : level == "Low" ? "the capture without the clouds, in use" : "the capture with the clouds, in use")}", ok,
                        $"{v1 - v0} captures in {frames} frames, clouds {hadClouds}, used {used}, reflects {reflects}");
                }
            }
            finally
            {
                capQ.SetSerializedValue("Medium");
                CapSet("IntervalOverride", 1);
            }
            yield return Wait(1f);
        }

        // ---- 6. GPU time ----

        private IEnumerator CapCost(object clouds, Spot s, float[] mood)
        {
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            yield return MoveTo(s.Stand);
            yield return Pin(s.Eye, s.Look);
            Force(clouds, mood);
            yield return Frames(20);
            var rt = new RenderTexture(4, 4, 0, RenderTextureFormat.ARGB32) { name = "GO 1d timer", hideFlags = HideFlags.HideAndDontSave };
            rt.Create();
            D3DTimer.Resource = rt.GetNativeTexturePtr();
            var once = new CommandBuffer { name = "GO 1d timer once" };
            bool released = false;
            void Release()
            {
                if (released) return;
                released = true;
                CapSet("TimingHook", null);
                once.Clear();
                once.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpRelease, 0, 0), IntPtr.Zero);
                Graphics.ExecuteCommandBuffer(once);
                once.Release();
                if (rt) { rt.Release(); UnityEngine.Object.Destroy(rt); }
            }
            _restore.Add(Release);
            once.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpInit, 0, 0), IntPtr.Zero);
            Graphics.ExecuteCommandBuffer(once);
            yield return Frames(5);
            once.Clear();
            once.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpQueries, 0, 0), IntPtr.Zero);
            Graphics.ExecuteCommandBuffer(once);
            yield return Frames(5);
            bool ready = D3DTimer.Error == null && D3DTimer.Device != IntPtr.Zero && D3DTimer.ContextType == 0 && D3DTimer.CreateHr == 0;
            Check("light-1d cost: the D3D11 timer starts", ready, $"error {D3DTimer.Error ?? "none"}, create {D3DTimer.CreateHr:X}");
            if (!ready) yield break;
            Action<CommandBuffer, bool> hook = (cb, begin) =>
            {
                int sl = Time.frameCount % D3DTimer.Slots;
                if (begin)
                {
                    cb.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpFrameBegin, sl, 0), IntPtr.Zero);
                    cb.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpStamp, sl, 0), IntPtr.Zero);
                }
                else
                {
                    cb.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpStamp, sl, 1), IntPtr.Zero);
                    cb.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpFrameEnd, sl, 0), IntPtr.Zero);
                }
            };
            CapSet("TimingHook", hook);
            int vs0 = QualitySettings.vSyncCount, fps0 = Application.targetFrameRate;
            QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1;
            var med = new Dictionary<int, (double gpu, float cpu)>();
            try
            {
                foreach (var (per, skyOnly) in new[] { (1, false), (6, false), (1, true), (1, false), (6, false), (1, true) })
                {
                    CapSet("FacesPerFrame", per);
                    CapSet("SkyOnly", skyOnly);
                    yield return Frames(30);
                    int w0; lock (D3DTimer.Lock) w0 = D3DTimer.Written;
                    var cpu = new List<float>();
                    for (int i = 0; i < 150; i++) { yield return null; cpu.Add(CapGet<float>("CpuMs")); }
                    yield return Frames(D3DTimer.Slots + 2);
                    var gpu = new List<double>();
                    lock (D3DTimer.Lock)
                    {
                        int w1 = D3DTimer.Written;
                        for (int r = Math.Max(w0, w1 - D3DTimer.Rows + 1); r < w1; r++)
                        {
                            int row = r % D3DTimer.Rows;
                            double freq = D3DTimer.Results[row, 0];
                            ulong t0 = D3DTimer.Results[row, 1], t1 = D3DTimer.Results[row, 2];
                            if (freq <= 0 || t0 == 0 || t1 < t0) continue;
                            gpu.Add((t1 - t0) / freq * 1000.0);
                        }
                    }
                    gpu.Sort(); cpu.Sort();
                    double mg = gpu.Count > 0 ? gpu[gpu.Count / 2] : double.NaN;
                    double p90 = gpu.Count > 0 ? gpu[(int)(gpu.Count * 0.9)] : double.NaN;
                    Info($"light-1d cost, {per} face(s) a frame{(skyOnly ? ", the sky only" : ", with the clouds")}: GPU median {mg:0.000} ms, 90th percentile {p90:0.000} ms over {gpu.Count} frames; main thread median {cpu[cpu.Count / 2]:0.000} ms");
                    int key = skyOnly ? -per : per;
                    if (!med.ContainsKey(key) || double.IsNaN(med[key].gpu)) med[key] = (mg, cpu[cpu.Count / 2]);
                }
            }
            finally
            {
                QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0;
                CapSet("FacesPerFrame", 1);
                CapSet("SkyOnly", false);
                Release();
            }
            Check("light-1d cost: timed at one face a frame and at six, and the sky alone", med.Count == 3 && med.Values.All(m => !double.IsNaN(m.gpu)),
                string.Join("; ", med.Select(kv => $"{(kv.Key < 0 ? $"{-kv.Key}, the sky only" : $"{kv.Key}, with the clouds")}: GPU {kv.Value.gpu:0.000} ms, CPU {kv.Value.cpu:0.000} ms")));
        }

        // ---- 7. split-screen ----

        private IEnumerator CapSplit(object clouds, Spot s, float[] mood)
        {
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            yield return MoveTo(s.Stand);
            var joined = new Outcome();
            yield return JoinSecondPlayer(joined);
            Check("light-1d split: a second local player joins", joined.Ok);
            if (!joined.Ok) yield break;
            try
            {
                yield return Pin(s.Eye, s.Look);
                Force(clouds, mood);
                yield return Frames(40);
                var cube = CapGet<RenderTexture>("Cube");
                var cams = ModCameras.All.Where(c => c.Camera && c.Camera.isActiveAndEnabled).Select(c => c.Camera).ToList();
                int good = 0;
                var found = new System.Text.StringBuilder();
                foreach (var cam in cams)
                {
                    bool ok = _refl1d.TryGetValue(cam, out var r) && Time.frameCount - r.Frame < 5 && r.Mode == DefaultReflectionMode.Custom && r.Tex == cube;
                    if (ok) good++;
                    found.Append($"[{cam.name} {cam.pixelWidth}x{cam.pixelHeight}: {(ok ? "reflects the capture" : "doesn't")}] ");
                }
                Check("light-1d split: both views reflect the one capture", cams.Count >= 2 && good == cams.Count, found.ToString());
                yield return Hold("SPLIT-SCREEN: ONE SKY CAPTURE");
                yield return Shot("l1d-split-sea-noon");
            }
            finally { Unpin(); }
            var dropped = new Outcome();
            yield return DropSecondPlayer(dropped);
            Check("light-1d split: the second player drops out", dropped.Ok);
        }
    }
}
