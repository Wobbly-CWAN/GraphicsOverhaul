// Graphics Overhaul self-test, mode light-1c: the lighting plan's step 1c, ambient occlusion (XeGTAO on the ambient light
// only: AmbientOcclusion.cs and Shaders/AoCompose.shader). Every view is shot with the game's own AO ("a") and with GTAO at
// Medium ("b"); the close street view also at Low, High and Ultra. Per view: GTAO runs where the lighting owns the camera,
// its term varies (saved as ao-*.png), and the game's MSVO is faded out there. The compose pass's residual: the light
// buffer right after it with the AO forced to 0, against forced to 1 (nothing taken out). Where the game's shaders wrote
// diffuse x occlusion x the ambient, as the pass assumes, the residual is only emission; negative means the pass took out
// light that was never there (saved as residual-*.png: red negative, green bright, grey the ambient taken out). Then the
// cost per level on the GPU (D3D11 timestamps, T7's timer), the interiors (GTAO off, the game's MSVO back) and split-screen.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx.Configuration;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;
using PPAo = UnityEngine.Rendering.PostProcessing.AmbientOcclusion;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private object _ao1c;
        private ConfigEntryBase _aoQ1c;
        private float _msvoGame = -1f;   // the game's MSVO intensity on player 1's camera, read with AO set to Game

        private sealed class AoStats { public bool Ok; public int W, H; public float Mean, Min, Max, Below07, Below05; public float[] V; }

        private bool AoRunning(Camera cam) => cam && (bool)_ao1c.GetType().GetMethod("RunningOn").Invoke(_ao1c, new object[] { cam });
        private float AoShare(Camera cam) => cam ? (float)_ao1c.GetType().GetMethod("ShareOn").Invoke(_ao1c, new object[] { cam }) : 0f;
        private RenderTexture AoFinal(Camera cam) => cam ? _ao1c.GetType().GetMethod("FinalOf").Invoke(_ao1c, new object[] { cam }) as RenderTexture : null;
        private void AoForce(float v) => _ao1c.GetType().GetField("ForceAo").SetValue(_ao1c, v);

        /// <summary>The game's MSVO on that camera after PPv2's blend (the layer's settings): its intensity, or -1 without one.</summary>
        private static float MsvoIntensity(Camera cam, out bool enabled)
        {
            enabled = false;
            var layer = cam ? cam.GetComponent<PostProcessLayer>() : null;
            if (!layer) return -1f;
            var s = layer.GetSettings<PPAo>();
            if (s == null) return -1f;
            enabled = s.enabled.value;
            return s.intensity.value;
        }

        private IEnumerator Light1c()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            ShadowsOff();   // step 1e came later: this test's baselines are without it
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            var lighting = ModField("_lighting");
            _ao1c = ModField("_ao");
            var cloudsOn = ModConfig("Clouds", "Enabled");
            var lightOn = ModConfig("Lighting", "Enabled");
            _aoQ1c = ModConfig("Lighting", "AmbientOcclusion");
            bool loaded = _skyMode != null && clouds != null && lighting != null && _ao1c != null && cloudsOn != null && lightOn != null && _aoQ1c != null;
            Check("light-1c: the mod is loaded with its clouds, lighting and ambient occlusion", loaded);
            if (!loaded) yield break;
            string modeWas = _skyMode.GetSerializedValue(), cloudsWas = cloudsOn.GetSerializedValue(), lightWas = lightOn.GetSerializedValue(), aoWas = _aoQ1c.GetSerializedValue();
            _restore.Add(() =>
            {
                AoForce(-1f);
                _skyMode.SetSerializedValue(modeWas); cloudsOn.SetSerializedValue(cloudsWas); lightOn.SetSerializedValue(lightWas); _aoQ1c.SetSerializedValue(aoWas);
                Force(clouds, null);
            });
            cloudsOn.SetSerializedValue("true");
            yield return SetMode("Overhaul");
            lightOn.SetSerializedValue("true");
            _aoQ1c.SetSerializedValue("Medium");
            yield return ClearWeather();

            var village = IslandSpots[0];
            var street = IslandSpots[1];
            var close = Over("village-close", new Vector3(293, 31, 10), 9f, new Vector3(240, 26, -40));   // street: a quest marker bobs in front
            var sea = SkySpots[1];
            var cloudy = CloudMoods.First(m => m.Name == "cloudy").Mood;
            var overcast = CloudMoods.First(m => m.Name == "overcast").Mood;
            var views = new List<(string Name, Spot Where, float Time, float[] Mood, bool Levels)>
            {
                ("close-noon", close, 90f, cloudy, true),
                ("village-noon", village, 90f, cloudy, false),
                ("sea-noon", sea, 90f, cloudy, false),
                ("village-overcast", village, 90f, overcast, false),
                ("village-dusk", village, 178f, cloudy, false),
                ("village-night", village, 270f, cloudy, false),
            };
            for (int v = 0; v < views.Count; v++)
            {
                var view = views[v];
                yield return Guard($"light-1c {view.Name}", AoView(clouds, $"l1c{v + 1:00}-{view.Name}", view.Where, view.Time, view.Mood, view.Levels), 240f);
            }
            yield return Guard("light-1c cost", AoCost(clouds, close, cloudy), 400f);
            yield return Guard("light-1c interiors", AoInteriors(), 300f);
            yield return Guard("light-1c split", AoSplit(clouds, sea, cloudy), 300f);
            Unpin();
        }

        private IEnumerator AoView(object clouds, string name, Spot s, float time, float[] mood, bool levels)
        {
            if (ModTime.HasCycle) yield return SetTimeAndWait(time);
            yield return MoveTo(s.Stand);
            yield return Pin(s.Eye, s.Look);
            yield return Wait(2f);
            Force(clouds, mood);
            NeutralLuts();
            try
            {
                // a: the game's own AO
                _aoQ1c.SetSerializedValue("Game");
                yield return Frames(20);
                var cam = Cam1();
                float msvoA = MsvoIntensity(cam, out bool msvoAOn);
                if (_msvoGame < 0f) _msvoGame = msvoA;
                Check($"light-1c {name}: with the game's own AO, GTAO doesn't run and the game's MSVO is as the game set it", !AoRunning(cam) && Mathf.Abs(msvoA - _msvoGame) < 1e-3f,
                    $"GTAO running {AoRunning(cam)}, MSVO enabled {msvoAOn} intensity {msvoA:0.###} (the game's {_msvoGame:0.###})");
                yield return Hold($"{name}: GAME'S AO");
                yield return Shot($"{name}-a-game-ao");

                // b: GTAO at Medium
                _aoQ1c.SetSerializedValue("Medium");
                yield return Frames(20);
                cam = Cam1();
                float msvoB = MsvoIntensity(cam, out bool msvoBOn);
                float share = AoShare(cam);
                var fin = AoFinal(cam);
                Check($"light-1c {name}: GTAO runs at the lighting's full share, into a term the camera's size, and the game's MSVO is faded out",
                    AoRunning(cam) && share > 0.99f && fin && fin.IsCreated() && fin.width == cam.pixelWidth && fin.height == cam.pixelHeight && msvoB < 1e-3f,
                    $"running {AoRunning(cam)}, share {share:0.###}, term {(fin ? $"{fin.width}x{fin.height} created {fin.IsCreated()}" : "none")} against {cam.pixelWidth}x{cam.pixelHeight}, MSVO intensity {msvoB:0.###}");
                AoStats st = null;
                yield return ReadAoTerm(cam, $"ao-{name}-medium", r => st = r);
                Check($"light-1c {name}: the AO term varies: mostly open, with some occlusion", st != null && st.Ok && st.Mean > 0.5f && st.Mean < 0.995f && st.Below07 > 0.001f && st.Max - st.Min > 0.2f,
                    st == null || !st.Ok ? "no readback" : $"mean {st.Mean:0.###}, min {st.Min:0.###}, max {st.Max:0.###}, under 0.7 {st.Below07:P2}, under 0.5 {st.Below05:P2}");
                yield return Hold($"{name}: GTAO MEDIUM");
                yield return Shot($"{name}-b-gtao-medium");

                // the compose pass's residual (not at dusk: the same as noon's, darker)
                if (!name.Contains("dusk")) yield return AoResidual(cam, name);

                if (levels)
                {
                    foreach (var (q, tag) in new[] { ("Low", "c"), ("High", "d"), ("Ultra", "e") })
                    {
                        _aoQ1c.SetSerializedValue(q);
                        yield return Frames(20);
                        AoStats lq = null;
                        yield return ReadAoTerm(Cam1(), $"ao-{name}-{q.ToLowerInvariant()}", r => lq = r);
                        Info($"light-1c {name} {q}: running {AoRunning(Cam1())}, the term's mean {(lq != null && lq.Ok ? lq.Mean.ToString("0.###") : "?")}, under 0.7 {(lq != null && lq.Ok ? lq.Below07.ToString("P2") : "?")}");
                        yield return Hold($"{name}: GTAO {q.ToUpperInvariant()}");
                        yield return Shot($"{name}-{tag}-gtao-{q.ToLowerInvariant()}");
                    }
                    _aoQ1c.SetSerializedValue("Medium");
                    // the radius (metres; the default 1): what reads as soft corner shading at this scale
                    var rad = _ao1c.GetType().GetField("Radius");
                    float radWas = (float)rad.GetValue(_ao1c);
                    try
                    {
                        foreach (var (r, tag) in new[] { (2f, "f"), (3f, "g") })
                        {
                            rad.SetValue(_ao1c, r);
                            yield return Frames(20);
                            AoStats rs = null;
                            yield return ReadAoTerm(Cam1(), $"ao-{name}-medium-radius{r:0}", x => rs = x);
                            Info($"light-1c {name} Medium radius {r:0} m: the term's mean {(rs != null && rs.Ok ? rs.Mean.ToString("0.###") : "?")}, under 0.7 {(rs != null && rs.Ok ? rs.Below07.ToString("P2") : "?")}");
                            yield return Hold($"{name}: GTAO MEDIUM, RADIUS {r:0} M");
                            yield return Shot($"{name}-{tag}-gtao-medium-radius{r:0}");
                        }
                    }
                    finally { rad.SetValue(_ao1c, radWas); }
                }
            }
            finally { AoForce(-1f); _aoQ1c.SetSerializedValue("Medium"); }
        }

        /// <summary>Reads the camera's final AO term back (through the compose shader's pass 2 into a float target: R8_UINT
        /// doesn't read back), saves it as a grey PNG and reports its spread.</summary>
        private IEnumerator ReadAoTerm(Camera cam, string file, Action<AoStats> done)
        {
            var fin = AoFinal(cam);
            var mat = _ao1c.GetType().GetField("_compose", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(_ao1c) as Material;
            if (!fin || !fin.IsCreated() || !mat) { Info($"light-1c: no AO term or compose material to read ({(fin ? "term" : "no term")}, {(mat ? "material" : "no material")})"); done(null); yield break; }
            int w = fin.width, h = fin.height, n = w * h;
            var rt = new RenderTexture(w, h, 0, RenderTextureFormat.RFloat) { name = "GO 1c ao read", hideFlags = HideFlags.HideAndDontSave };
            rt.Create();
            float[] data;
            try
            {
                var cb = new CommandBuffer { name = "GO 1c ao read" };
                cb.SetRenderTarget(rt);
                cb.SetGlobalTexture("_GOAo", fin);
                cb.DrawProcedural(Matrix4x4.identity, mat, 2, MeshTopology.Triangles, 3);
                Graphics.ExecuteCommandBuffer(cb);
                cb.Release();
                var req = AsyncGPUReadback.Request(rt);
                while (!req.done) yield return null;
                if (req.hasError) { Info("light-1c: the AO term's float copy didn't read back"); done(null); yield break; }
                data = req.GetData<float>().ToArray();
            }
            finally { rt.Release(); UnityEngine.Object.Destroy(rt); }
            if (data.Length < n) { Info($"light-1c: the AO term read back {data.Length} values for {n} pixels"); done(null); yield break; }
            var st = new AoStats { Ok = true, W = w, H = h, Min = 1f, Max = 0f };
            double sum = 0; int b7 = 0, b5 = 0;
            var px = new Color32[n];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float v = Mathf.Clamp01(data[y * w + x]);
                    sum += v;
                    if (v < st.Min) st.Min = v;
                    if (v > st.Max) st.Max = v;
                    if (v < 0.7f) b7++;
                    if (v < 0.5f) b5++;
                    byte g = (byte)Mathf.RoundToInt(v * 255f);
                    px[y * w + x] = new Color32(g, g, g, 255);   // drawn into a render texture: rows as the residual's (which come out upright)
                }
            st.Mean = (float)(sum / n); st.Below07 = b7 / (float)n; st.Below05 = b5 / (float)n; st.V = data;
            SavePng(file, w, h, px);
            done(st);
        }

        private static void SavePng(string file, int w, int h, Color32[] px)
        {
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            try
            {
                tex.SetPixels32(px);
                tex.Apply();
                Directory.CreateDirectory(ShotDir);
                File.WriteAllBytes(Path.Combine(ShotDir, file + ".png"), tex.EncodeToPNG());
            }
            finally { UnityEngine.Object.Destroy(tex); }
        }

        // ---- the residual: the light buffer right after the compose pass, with the AO forced to 1 and to 0 ----

        private CommandBuffer _copyCb;
        private Camera _copyCam;
        private RenderTexture _rt3Copy;

        /// <summary>Copies the light buffer (RT3, the camera target in HDR) at BeforeReflections, after the mod's command buffer
        /// (added later, so it runs later), every frame while on.</summary>
        private void CopyRt3(Camera cam, bool on)
        {
            if (_copyCb == null)
            {
                _copyCb = new CommandBuffer { name = "GO 1c light buffer copy" };
                _restore.Add(() =>
                {
                    if (_copyCam) _copyCam.RemoveCommandBuffer(CameraEvent.BeforeReflections, _copyCb);
                    _copyCb.Release(); _copyCb = null; _copyCam = null;
                    if (_rt3Copy) { _rt3Copy.Release(); UnityEngine.Object.Destroy(_rt3Copy); }
                });
            }
            if (_copyCam != cam)
            {
                if (_copyCam) _copyCam.RemoveCommandBuffer(CameraEvent.BeforeReflections, _copyCb);
                _copyCam = cam;
                if (cam) cam.AddCommandBuffer(CameraEvent.BeforeReflections, _copyCb);
            }
            _copyCb.Clear();
            if (!on || !cam) return;
            int w = cam.pixelWidth, h = cam.pixelHeight;
            if (!_rt3Copy || _rt3Copy.width != w || _rt3Copy.height != h)
            {
                if (_rt3Copy) { _rt3Copy.Release(); UnityEngine.Object.Destroy(_rt3Copy); }
                _rt3Copy = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBFloat) { name = "GO 1c light buffer copy", hideFlags = HideFlags.HideAndDontSave };
                _rt3Copy.Create();
            }
            _copyCb.Blit(BuiltinRenderTextureType.CameraTarget, _rt3Copy);
            _copyCb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
        }

        private IEnumerator ReadRt3(Action<Vector4[]> done)
        {
            var req = AsyncGPUReadback.Request(_rt3Copy);
            while (!req.done) yield return null;
            if (req.hasError) { done(null); yield break; }
            done(req.GetData<Vector4>().ToArray());
        }

        private IEnumerator AoResidual(Camera cam, string name)
        {
            Vector4[] full = null, none = null;
            try
            {
                AoForce(1f);                       // nothing taken out: the buffer as the game's shaders wrote it
                CopyRt3(cam, true);
                yield return Frames(4);
                yield return ReadRt3(r => full = r);
                AoForce(0f);                       // all the ambient the pass assumes taken out
                yield return Frames(4);
                yield return ReadRt3(r => none = r);
            }
            finally { AoForce(-1f); CopyRt3(cam, false); }
            if (full == null || none == null || full.Length != none.Length) { Check($"light-1c {name}: the light buffer reads back", false); yield break; }
            int w = _rt3Copy.width, h = _rt3Copy.height, n = full.Length;
            float L(Vector4 c) => 0.2126f * c.x + 0.7152f * c.y + 0.0722f * c.z;
            var res = new List<float>(n);
            int geo = 0, neg = 0, negSmall = 0, bright = 0;
            double sumTaken = 0, sumLeft = 0;
            var px = new Color32[n];
            for (int i = 0; i < n; i++)
            {
                float a = L(full[i]), b = L(none[i]), taken = a - b;
                byte bg = 0;
                Color32 c = new Color32(bg, bg, bg, 255);
                // Above 0.01: the post-processing's dithering moves the sky's stale pixels by about 0.004 between the two frames
                // (run light1c-c: green speckle over the whole sky at 0.003).
                if (taken > 0.01f)
                {
                    geo++; res.Add(b); sumTaken += taken; sumLeft += b;
                    if (b < -0.02f) { neg++; c = new Color32((byte)Mathf.Clamp(128 - b * 1270f, 0, 255), 0, 0, 255); }
                    else if (b < -0.005f) { negSmall++; c = new Color32(110, 40, 40, 255); }
                    else if (b > 0.05f) { bright++; c = new Color32(0, (byte)Mathf.Clamp(100 + b * 300f, 0, 255), 0, 255); }
                    else { byte g = (byte)Mathf.Clamp(taken * 255f, 0, 255); c = new Color32(g, g, g, 255); }
                }
                px[i] = c;
            }
            SavePng($"residual-{name}", w, h, px);
            res.Sort();
            float P(float q) => res.Count == 0 ? float.NaN : res[Mathf.Clamp((int)(q * res.Count), 0, res.Count - 1)];
            float negFrac = geo > 0 ? neg / (float)geo : 1f;
            float medAbs = res.Count == 0 ? 1f : res.Select(Mathf.Abs).OrderBy(x => x).ElementAt(res.Count / 2);
            Info($"light-1c {name} residual: {geo} pixels with ambient taken out ({geo / (float)n:P1} of the view); ambient taken out mean {sumTaken / Math.Max(1, geo):0.####}, " +
                 $"left mean {sumLeft / Math.Max(1, geo):0.####}; left percentiles 1% {P(0.01f):0.####}, 5% {P(0.05f):0.####}, 50% {P(0.5f):0.####}, 95% {P(0.95f):0.####}, 99% {P(0.99f):0.####}; " +
                 $"under -0.02 {negFrac:P2}, -0.005 to -0.02 {negSmall / (float)Math.Max(1, geo):P2}, over 0.05 (emission or more ambient than assumed) {bright / (float)Math.Max(1, geo):P2}");
            Check($"light-1c {name}: the compose pass takes out only ambient the game's shaders wrote (with the AO at 0, under 2% of pixels go below -0.02 and the median is near 0)",
                geo > 1000 && negFrac < 0.02f && medAbs < 0.01f, $"{geo} pixels, under -0.02 {negFrac:P2}, median |left| {medAbs:0.####}");
        }

        // ---- the cost per level: D3D11 timestamps (T7's timer) ----

        private IEnumerator AoCost(object clouds, Spot s, float[] mood)
        {
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            yield return MoveTo(s.Stand);
            yield return Pin(s.Eye, s.Look);
            Force(clouds, mood);
            _aoQ1c.SetSerializedValue("Medium");
            yield return Frames(20);
            var cam = Cam1();
            if (!cam) { Check("light-1c cost: player 1's camera", false); yield break; }

            // T7's stages 2 and 3 (stage 1, the callback itself, passed on 1.2 in run T7)
            var rt = new RenderTexture(4, 4, 0, RenderTextureFormat.ARGB32) { name = "GO 1c timer", hideFlags = HideFlags.HideAndDontSave };
            rt.Create();
            D3DTimer.Resource = rt.GetNativeTexturePtr();
            var once = new CommandBuffer { name = "GO 1c timer once" };
            bool released = false;
            _restore.Add(() =>
            {
                if (!released)
                {
                    released = true; once.Clear();
                    once.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpRelease, 0, 0), IntPtr.Zero);
                    Graphics.ExecuteCommandBuffer(once);
                }
                once.Release();
                if (rt) { rt.Release(); UnityEngine.Object.Destroy(rt); }
            });
            once.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpInit, 0, 0), IntPtr.Zero);
            Graphics.ExecuteCommandBuffer(once);
            yield return Frames(5);
            once.Clear();
            once.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpQueries, 0, 0), IntPtr.Zero);
            Graphics.ExecuteCommandBuffer(once);
            yield return Frames(5);
            bool ready = D3DTimer.Error == null && D3DTimer.Device != IntPtr.Zero && D3DTimer.ContextType == 0 && D3DTimer.CreateHr == 0 && D3DTimer.TsSize == 8 && D3DTimer.DjSize == 16;
            Check("light-1c cost: the D3D11 timer starts (T7's stages 2 and 3)", ready, $"device {D3DTimer.Device.ToInt64():X}, context type {D3DTimer.ContextType}, create {D3DTimer.CreateHr:X}, error {D3DTimer.Error ?? "none"}");
            if (!ready) yield break;

            // stamps: 0 after the G-buffer, 1 at BeforeReflections after the mod's buffer (GTAO, its compose and the game's
            // ambient-only MSVO all run there), 2 after everything (the game's post-processing included)
            var events = new[] { CameraEvent.AfterGBuffer, CameraEvent.BeforeReflections, CameraEvent.AfterEverything };
            var cbs = events.Select(e => new CommandBuffer { name = $"GO 1c timer {e}" }).ToArray();
            for (int i = 0; i < events.Length; i++) cam.AddCommandBuffer(events[i], cbs[i]);
            bool on = true;
            _restore.Add(() =>
            {
                on = false;
                if (cam) for (int i = 0; i < events.Length; i++) cam.RemoveCommandBuffer(events[i], cbs[i]);
                foreach (var c in cbs) c.Release();
            });
            IEnumerator Stamping()
            {
                while (on)
                {
                    int sl = Time.frameCount % D3DTimer.Slots;
                    foreach (var c in cbs) c.Clear();
                    void Stamp(CommandBuffer c, int m) => c.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpStamp, sl, m), IntPtr.Zero);
                    cbs[0].IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpFrameBegin, sl, 0), IntPtr.Zero);
                    Stamp(cbs[0], 0);
                    Stamp(cbs[1], 1);
                    Stamp(cbs[2], 2);
                    cbs[2].IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpFrameEnd, sl, 0), IntPtr.Zero);
                    yield return null;
                }
            }
            StartCoroutine(Stamping());
            int vs0 = QualitySettings.vSyncCount, fps0 = Application.targetFrameRate;
            QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1;
            var med = new Dictionary<string, (double ao, double post, float frame)>();
            var allAo = new Dictionary<string, List<double>>(); var allPost = new Dictionary<string, List<double>>(); var allFrame = new Dictionary<string, List<float>>();
            try
            {
                // Two interleaved rounds: at 720p the GPU is mostly idle, so its clock moves; one level at a time skews.
                foreach (var q in new[] { "Game", "Low", "Medium", "High", "Ultra", "Game", "Low", "Medium", "High", "Ultra" })
                {
                    _aoQ1c.SetSerializedValue(q);
                    yield return Frames(30);
                    int w0; lock (D3DTimer.Lock) w0 = D3DTimer.Written;
                    var dts = new List<float>();
                    for (int i = 0; i < 150; i++) { yield return null; dts.Add(Time.unscaledDeltaTime * 1000f); }
                    yield return Frames(D3DTimer.Slots + 2);
                    var aoT = new List<double>(); var postT = new List<double>();
                    lock (D3DTimer.Lock)
                    {
                        int w1 = D3DTimer.Written;
                        for (int r = Math.Max(w0, w1 - D3DTimer.Rows + 1); r < w1; r++)
                        {
                            int row = r % D3DTimer.Rows;
                            double freq = D3DTimer.Results[row, 0];
                            ulong t0 = D3DTimer.Results[row, 1], t1 = D3DTimer.Results[row, 2], t2 = D3DTimer.Results[row, 3];
                            if (freq <= 0 || t0 == 0 || t1 < t0 || t2 < t0) continue;
                            aoT.Add((t1 - t0) / freq * 1000.0); postT.Add((t2 - t0) / freq * 1000.0);
                        }
                    }
                    if (!allAo.ContainsKey(q)) { allAo[q] = new List<double>(); allPost[q] = new List<double>(); allFrame[q] = new List<float>(); }
                    allAo[q].AddRange(aoT); allPost[q].AddRange(postT); allFrame[q].AddRange(dts);
                    aoT.Sort(); postT.Sort(); dts.Sort();
                    double ma = aoT.Count > 0 ? aoT[aoT.Count / 2] : double.NaN, mp = postT.Count > 0 ? postT[postT.Count / 2] : double.NaN;
                    Info($"light-1c cost {q}: {aoT.Count} timed frames at {cam.pixelWidth}x{cam.pixelHeight}; the G-buffer's end to BeforeReflections {ma:0.000} ms, to the frame's end {mp:0.000} ms; frame median {dts[dts.Count / 2]:0.00} ms; GTAO running {AoRunning(cam)}");
                }
            }
            finally
            {
                QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0;
                _aoQ1c.SetSerializedValue("Medium");
            }
            foreach (var q in allAo.Keys)
            {
                var a = allAo[q].OrderBy(x => x).ToList(); var b = allPost[q].OrderBy(x => x).ToList(); var f = allFrame[q].OrderBy(x => x).ToList();
                med[q] = (a.Count > 0 ? a[a.Count / 2] : double.NaN, b.Count > 0 ? b[b.Count / 2] : double.NaN, f.Count > 0 ? f[f.Count / 2] : float.NaN);
                Info($"light-1c cost {q}, both rounds: BeforeReflections {med[q].ao:0.000} ms, to the frame's end {med[q].post:0.000} ms over {a.Count} frames");
            }
            if (med.TryGetValue("Game", out var g))
                Info("light-1c cost against the game's AO (the G-buffer's end to the frame's end): " +
                     string.Join(", ", new[] { "Low", "Medium", "High", "Ultra" }.Where(med.ContainsKey).Select(q => $"{q} {med[q].post - g.post:+0.000;-0.000} ms")));
            Check("light-1c cost: every level was timed", med.Count == 5 && med.Values.All(m => !double.IsNaN(m.ao) && !double.IsNaN(m.post)),
                string.Join("; ", med.Select(kv => $"{kv.Key} {kv.Value.ao:0.000}/{kv.Value.post:0.000}")));
        }

        // ---- interiors: GTAO off and the game's MSVO back; the street outside as the control ----

        private IEnumerator AoInteriors()
        {
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            _aoQ1c.SetSerializedValue("Medium");
            var spots = new List<(string Name, Vector3 Stand, Vector3 Eye, Vector3 Look, string Scene)>
            {
                ("hospital (indoor flag)", new Vector3(-179.8f, 50.7f, 21.1f), new Vector3(-154f, 43f, 23f), new Vector3(-154f, 43f, 33f), "WobblyIsland_Special_City_Hospital"),
                ("museum (ambient area)", new Vector3(-627f, 53f, -286f), new Vector3(-630.2f, 71.9f, -286.2f), new Vector3(-620f, 71.9f, -286.2f), null),
                ("village street (outdoors)", IslandSpots[1].Stand, IslandSpots[1].Eye, IslandSpots[1].Look, null),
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
                NeutralLuts();
                var cam = Cam1();
                bool outdoors = sp.Name.Contains("outdoors");
                float msvo = MsvoIntensity(cam, out bool msvoOn), share = AoShare(cam);
                bool run = AoRunning(cam);
                Info($"light-1c interiors {sp.Name}: GTAO running {run} at share {share:0.###}; MSVO enabled {msvoOn} intensity {msvo:0.###} (the game's {_msvoGame:0.###})");
                Check($"light-1c interiors {sp.Name}: {(outdoors ? "GTAO runs and the game's MSVO is faded out" : "GTAO is off and the game's MSVO is back")}",
                    outdoors ? run && share > 0.99f && msvo < 1e-3f : !run && Mathf.Abs(msvo - _msvoGame) < 1e-3f,
                    $"running {run}, share {share:0.###}, MSVO {msvo:0.###}");
                yield return Hold($"light-1c {sp.Name}");
                yield return Shot($"l1c-interior-{sp.Name.Split(' ')[0]}");
            }
        }

        // ---- split-screen: a term per camera, each its own size ----

        private IEnumerator AoSplit(object clouds, Spot s, float[] mood)
        {
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            yield return MoveTo(s.Stand);
            var joined = new Outcome();
            yield return JoinSecondPlayer(joined);
            Check("light-1c split: a second local player joins", joined.Ok);
            if (!joined.Ok) yield break;
            try
            {
                yield return Pin(s.Eye, s.Look);
                Force(clouds, mood);
                _aoQ1c.SetSerializedValue("Medium");
                yield return Frames(40);
                var cams = ModCameras.All.Where(c => c.Camera && c.Camera.isActiveAndEnabled).Select(c => c.Camera).ToList();
                var found = new System.Text.StringBuilder();
                int good = 0;
                foreach (var cam in cams)
                {
                    var fin = AoFinal(cam);
                    bool ok = AoRunning(cam) && fin && fin.width == cam.pixelWidth && fin.height == cam.pixelHeight;
                    if (ok) good++;
                    found.Append($"[{cam.name} {cam.pixelWidth}x{cam.pixelHeight}: running {AoRunning(cam)}, term {(fin ? $"{fin.width}x{fin.height}" : "none")}] ");
                }
                Check("light-1c split: GTAO runs on both views, each into a term of its own size", cams.Count >= 2 && good == cams.Count, found.ToString());
                for (int i = 0; i < cams.Count; i++)
                {
                    AoStats st = null;
                    yield return ReadAoTerm(cams[i], $"ao-split-view{i + 1}", r => st = r);
                    Info($"light-1c split view {i + 1}: the term's mean {(st != null && st.Ok ? st.Mean.ToString("0.###") : "?")}");
                }
                yield return Hold("SPLIT-SCREEN: GTAO IN BOTH VIEWS");
                yield return Shot("l1c-split-sea-noon");
            }
            finally { Unpin(); }
            var dropped = new Outcome();
            yield return DropSecondPlayer(dropped);
            Check("light-1c split: the second player drops out", dropped.Ok);
        }
    }
}
