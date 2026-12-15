// Graphics Overhaul self-test, mode light-1d: the lighting plan's step 1d, the sky capture (SkyCapture.cs, Sky.shader's
// capture passes). Checks, in order:
//   1. It runs: the capture renews (its version climbs), with the clouds in it.
//   2. Its faces point the right way: its reflection cube (the screen's colours) against Unity's own cube capture of the same
//      sky (Camera.RenderToCubemap), with the mod's clouds off so the game's cloud cubemap gives both the same shapes; the
//      same compare with each face flipped shows the test can tell.
//   3. The SH against the light model's own sky (the lookup) on a cloudless sky (SkyOnly), at noon and dusk: the same
//      light in every direction, give or take the horizon's haze.
//   4. Per mood and time, the model's sky ("a") against the capture's ("b"): the cards (the light from above must stay the
//      model's) and a shot each.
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

        private T CapGet<T>(string name) => (T)_cap1d.GetType().GetProperty(name).GetValue(_cap1d);
        private void CapSet(string field, object v) => _cap1d.GetType().GetField(field).SetValue(_cap1d, v);
        private void LightSet(string field, object v) => _light1d.GetType().GetField(field).SetValue(_light1d, v);
        private T LightGet<T>(string name) => (T)_light1d.GetType().GetProperty(name).GetValue(_light1d);

        private IEnumerator Light1d()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            _cap1d = ModField("_capture");
            var cloudsOn = ModConfig("Clouds", "Enabled");
            var lightOn = ModConfig("Lighting", "Enabled");
            bool loaded = _skyMode != null && clouds != null && _light1d != null && _cap1d != null && cloudsOn != null && lightOn != null;
            Check("light-1d: the mod is loaded with its clouds, lighting and sky capture", loaded);
            if (!loaded) yield break;
            string modeWas = _skyMode.GetSerializedValue(), cloudsWas = cloudsOn.GetSerializedValue(), lightWas = lightOn.GetSerializedValue();
            _restore.Add(() =>
            {
                CapSet("SkyOnly", false); CapSet("FacesPerFrame", 1); CapSet("TimingHook", null);
                LightSet("UseCapture", true); LightSet("UseCaptureReflection", true);
                _skyMode.SetSerializedValue(modeWas); cloudsOn.SetSerializedValue(cloudsWas); lightOn.SetSerializedValue(lightWas);
                Force(clouds, null);
            });
            _reflHook = ModCameras.OnBeforeRender(this, "light-1d reflection probe", c =>
            {
                if (c.Camera) _refl1d[c.Camera] = (RenderSettings.defaultReflectionMode, RenderSettings.customReflectionTexture, RenderSettings.reflectionIntensity, Time.frameCount);
            }, 100);
            _restore.Insert(0, () => { _reflHook?.Dispose(); _reflHook = null; });
            cloudsOn.SetSerializedValue("true");
            yield return SetMode("Overhaul");
            lightOn.SetSerializedValue("true");
            yield return ClearWeather();
            var village = IslandSpots[0];
            var sea = SkySpots[1];
            var cloudy = CloudMoods.First(m => m.Name == "cloudy").Mood;

            yield return Guard("light-1d runs", CapRuns(clouds, village, cloudy), 120f);
            yield return Guard("light-1d orientation", CapOrientation(cloudsOn, village), 180f);
            yield return Guard("light-1d SH", CapSh(village), 180f);
            yield return Guard("light-1d moods", CapMoods(clouds, village, sea), 600f);
            yield return Guard("light-1d reflection", CapReflection(clouds, cloudy), 300f);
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
            int v0 = CapGet<int>("Version");
            yield return Wait(1f);
            int v1 = CapGet<int>("Version");
            var atlas = CapGet<RenderTexture>("Atlas");
            var cube = CapGet<RenderTexture>("Cube");
            Info($"light-1d runs: version {v0} -> {v1} in 1 s, clouds in it {CapGet<bool>("HadClouds")}, main-thread {CapGet<float>("CpuMs"):0.###} ms this frame; {Prop(_light1d, "Raw")}");
            Check("light-1d runs: the capture renews (at least five times a second at one face a frame)", v1 - v0 >= 5 && atlas && cube, $"{v1 - v0} new captures; atlas {(atlas ? $"{atlas.width}x{atlas.height}" : "none")}, cube {(cube ? $"{cube.width}" : "none")}");
            Check("light-1d runs: the clouds are in it and the lighting uses it", CapGet<bool>("HadClouds") && LightGet<bool>("CaptureUsed"),
                $"clouds {CapGet<bool>("HadClouds")}, used {LightGet<bool>("CaptureUsed")}");
            if (atlas) yield return SaveAtlas(atlas, "capture-atlas-cloudy-noon", true);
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
                    int good = 0, structured = 0;
                    var detail = new System.Text.StringBuilder();
                    for (int f = 0; f < 6; f++)
                    {
                        if (mine[f] == null || refs[f] == null) continue;
                        float Med(Func<int, int, int> idx)
                        {
                            var diffs = new List<float>(n * n);
                            for (int y = 0; y < n; y++)
                            for (int x = 0; x < n; x++)
                                diffs.Add(Mathf.Abs(Lum(mine[f][idx(x, y)]) - Lum(refs[f][y * n + x])));
                            diffs.Sort();
                            return diffs[diffs.Count / 2];
                        }
                        float direct = Med((x, y) => y * n + x), flipU = Med((x, y) => y * n + (n - 1 - x)), flipV = Med((x, y) => (n - 1 - y) * n + x);
                        bool hasShape = Mathf.Min(flipU, flipV) > 0.02f;
                        bool faceOk = direct < 0.03f && (!hasShape || direct < 0.5f * Mathf.Min(flipU, flipV));
                        if (faceOk) good++;
                        if (hasShape) structured++;
                        detail.Append($"[face {f}: {direct:0.###} (flipped {flipU:0.###}, {flipV:0.###})] ");
                        for (int y = 0; y < n; y++)
                        for (int x = 0; x < n; x++)
                        {
                            sheet[y * n * 6 + f * n + x] = (Color32)Clamp01(mine[f][y * n + x]);
                            sheet[(y + n) * n * 6 + f * n + x] = (Color32)Clamp01(refs[f][y * n + x]);
                        }
                    }
                    SavePng("capture-orientation-mine-over-unity", n * 6, n * 2, sheet);
                    Info($"light-1d orientation: Unity's cube capture ran {ok}; median luminance difference per face, and with the capture's face flipped across and up: {detail}");
                    Check("light-1d orientation: every face of the capture's cube matches Unity's own capture of the sky (and not its flips)", good == 6 && structured >= 3,
                        $"{good} of 6 faces match, {structured} with shape enough to tell a flip; {detail}");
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

        private IEnumerator CapSh(Spot s)
        {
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
                        worst = Mathf.Max(worst, Mathf.Abs(Mathf.Log(r)));
                        detail.Append($"[{names[i]}: model {Fmt3(em[i])}, capture {Fmt3(ec[i])}, ratio {r:0.##}] ");
                    }
                    Info($"light-1d SH at {t:0} (cloudless): {detail}; {Prop(_light1d, "Raw")}");
                    Check($"light-1d SH at {t:0}: the cloudless capture lights every direction within 30% of the model's sky",
                        LightGet<bool>("CaptureUsed") && worst < Mathf.Log(1.3f), $"worst ratio {Mathf.Exp(worst):0.##}; {detail}");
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
                for (int ab = 0; ab < 2; ab++)
                {
                    LightSet("UseCapture", ab == 1);
                    yield return Wait(2.5f);
                    NeutralLuts();
                    cards[ab, 0] = (Color)Prop(_light1d, "AmbientUpCard");
                    cards[ab, 1] = (Color)Prop(_light1d, "AmbientDownCard");
                    cards[ab, 2] = (Color)Prop(_light1d, "SunCard");
                    Info($"light-1d {cs.Name} {(ab == 0 ? "a model" : "b capture")}: up {Fmt3(cards[ab, 0])}, down {Fmt3(cards[ab, 1])}, sun {Fmt3(cards[ab, 2])}; {Prop(_light1d, "Raw")}");
                    yield return Hold($"1D {cs.Name.ToUpper()}: {(ab == 0 ? "THE MODEL'S SKY" : "THE CAPTURE'S")}");
                    yield return Shot($"l1d{k:00}-{cs.Name}-{(ab == 0 ? "a-model" : "b-capture")}");
                }
                LightSet("UseCapture", true);
                float upDiff = Mathf.Abs(Lum(cards[0, 0]) - Lum(cards[1, 0]));
                Check($"light-1d {cs.Name}: the capture changes the ambient's colour and direction, not its light from above", upDiff < 0.02f,
                    $"up card luminance {Lum(cards[0, 0]):0.###} against {Lum(cards[1, 0]):0.###}");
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
                yield return Wait(4f);
                var cam = Cam1();
                var cube = CapGet<RenderTexture>("Cube");
                float gameIntensity = RenderSettings.reflectionIntensity;   // between cameras: the game's
                var gameMode = RenderSettings.defaultReflectionMode;
                (DefaultReflectionMode Mode, Texture Tex, float Intensity, int Frame) r = default;
                bool seen = cam && _refl1d.TryGetValue(cam, out r) && Time.frameCount - r.Frame < 5;
                bool outdoors = sp.Name.Contains("outdoors");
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
                foreach (var per in new[] { 1, 6, 1, 6 })
                {
                    CapSet("FacesPerFrame", per);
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
                    Info($"light-1d cost, {per} face(s) a frame: GPU median {mg:0.000} ms, 90th percentile {p90:0.000} ms over {gpu.Count} frames; main thread median {cpu[cpu.Count / 2]:0.000} ms");
                    if (!med.ContainsKey(per) || double.IsNaN(med[per].gpu)) med[per] = (mg, cpu[cpu.Count / 2]);
                }
            }
            finally
            {
                QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0;
                CapSet("FacesPerFrame", 1);
                Release();
            }
            Check("light-1d cost: timed at one face a frame and at six", med.Count == 2 && med.Values.All(m => !double.IsNaN(m.gpu)),
                string.Join("; ", med.Select(kv => $"{kv.Key}: GPU {kv.Value.gpu:0.000} ms, CPU {kv.Value.cpu:0.000} ms")));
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
