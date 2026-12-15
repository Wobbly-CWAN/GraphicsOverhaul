// Graphics Overhaul self-test, mode light-d: run C's second part (strategy.md T18's other slots, T19, T15) and the T4
// fallback's effect on deferred ground. Needs the go-lighttest bundle embedded (run.sh: LIGHT_BUNDLE):
//   - T18: verbatim copies of Internal-ScreenSpaceShadows (all four sub-shaders) and Internal-DeferredReflections in their
//     slots (the frame must not change), then test copies with a gate (the mask scaled; the reflection replaced); water dimming
//     through the sun's intensity alone; a camera that isn't a player's renders as before while the deferred gate is on;
//   - T19: the cascade shadow map copied at AfterShadowMap, the shadow constants copied at BeforeScreenspaceMask (a compute
//     dispatch, as Unity's volumetric fog sample does), checked against each other at a known point; a multiply into the mask
//     at AfterScreenspaceMask; whether that still runs at shadowStrength 0 and with no casters in range;
//   - T15: RT0 and RT2 copied at BeforeReflections and read back, and a pass writing RT0 from its copy;
//   - T4: whether the fallback's Water-only uncookied sun touches deferred ground (the manual says a deferred culling mask
//     must keep 28 of 32 layers).
// One camera; the island village at noon, clear weather.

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
        private Shader _ssCopy, _ssTest, _drCopy, _drTest, _probeSh;
        private ComputeShader _shadowParamsCs;
        private Material _probeMat;
        private Mesh _triMesh;

        private static readonly int IdMaskGate = Shader.PropertyToID("_GOMaskGate"), IdMaskScale = Shader.PropertyToID("_GOMaskScale"),
            IdRefGate = Shader.PropertyToID("_GORefGate"), IdRefColor = Shader.PropertyToID("_GORefColor"),
            IdMaskMul = Shader.PropertyToID("_GOMaskMul"), IdGbufCopy = Shader.PropertyToID("_GOGbufCopy"), IdGbufScale = Shader.PropertyToID("_GOGbufScale"),
            IdShadowParams = Shader.PropertyToID("_GOShadowParams");

        private IEnumerator LightD()
        {
            Info("light-d: run C's second part (strategy.md T18's other slots, T19, T15) and the T4 fallback on deferred ground");
            Info($"light-d: colour space {QualitySettings.activeColorSpace}, game {Application.version}");
            if (!LoadLightBundle() || !LoadLightD()) yield break;
            bool ready = false;
            yield return LightSetup(r => ready = r);
            if (!ready) yield break;
            _undo.Add(ModCameras.OnBeforeRender(this, "light-c state", LightCBefore));
            _undo.Add(ModCameras.OnAfterRender(this, "light-c state", LightCAfter));
            _restore.Add(() =>
            {
                Shader.SetGlobalFloat(IdGate, 0f); Shader.SetGlobalFloat(IdMaskGate, 0f); Shader.SetGlobalFloat(IdRefGate, 0f);
                if (_probeMat) UnityEngine.Object.Destroy(_probeMat);
                if (_triMesh) UnityEngine.Object.Destroy(_triMesh);
            });

            var sun = ModTime.Sun;
            if (!sun) { Check("light-d: the sun light exists", false); yield break; }
            var shadows0 = sun.shadows; float strength0 = sun.shadowStrength; float dist0 = QualitySettings.shadowDistance;
            _restore.Add(() => { if (sun) { sun.shadows = shadows0; sun.shadowStrength = strength0; } QualitySettings.shadowDistance = dist0; });
            Info($"light-d: the sun {LightInfo(sun)}; shadow distance {QualitySettings.shadowDistance}, cascades {QualitySettings.shadowCascades}, resolution {QualitySettings.shadowResolution}, projection {QualitySettings.shadowProjection}");
            if (sun.shadows == LightShadows.None) { sun.shadows = LightShadows.Soft; sun.shadowStrength = 1f; Info("light-d: the sun had no shadows; set Soft at strength 1 for the run (D68: the mod owns them)"); }

            var village = IslandSpots[0];
            yield return MoveTo(village.Stand);
            yield return Pin(village.Eye, village.Look);
            yield return Frames(30);
            yield return Shot("light-d-village-baseline");

            bool shadowsShow = false;
            yield return Guard("light-d: the sun's shadows show in the view", ShadowsShow(sun, r => shadowsShow = r));
            yield return Guard("T18 ScreenSpaceShadows slot", ShadowSlot(shadowsShow));
            yield return Guard("T18 DeferredReflections slot", ReflectionSlot());
            yield return Guard("T18 a non-player camera while the deferred gate is on", CaptureCameraGate(sun));
            yield return Guard("T19 the cascade shadow map and its constants", CascadeCopy(sun));
            yield return Guard("T19 a multiply into the screen-space mask", MaskMultiply(sun));
            yield return Guard("T15 G-buffer copies at BeforeReflections", GbufferCopies());
            yield return Guard("T4 the fallback's Water-only sun on deferred ground", FallbackGround(sun));
            yield return Guard("T18 water dimming through the sun's intensity", WaterIntensity());
            ResolutionOk("end");
        }

        private bool LoadLightD()
        {
            Shader Find(string n) => _lightShaders.FirstOrDefault(s => s && s.name == n);
            _ssCopy = Find("Hidden/GraphicsOverhaul/ScreenSpaceShadowsCopy");
            _ssTest = Find("Hidden/GraphicsOverhaul/ScreenSpaceShadowsTest");
            _drCopy = Find("Hidden/GraphicsOverhaul/DeferredReflectionsCopy");
            _drTest = Find("Hidden/GraphicsOverhaul/DeferredReflectionsTest");
            _probeSh = Find("Hidden/GraphicsOverhaul/ShadowProbe");
            _shadowParamsCs = _lightComputes.FirstOrDefault(c => c && c.name == "GOShadowParams");
            var all = new[] { _ssCopy, _ssTest, _drCopy, _drTest, _probeSh };
            bool ok = all.All(s => s && s.isSupported) && _shadowParamsCs;
            Check("light-d: the bundle's light-d shaders load and are supported", ok, string.Join(", ", all.Select(s => s ? $"'{s.name}' {s.isSupported}" : "missing")) + $", compute {(_shadowParamsCs ? "ok" : "missing")}");
            if (!ok) return false;
            _probeMat = new Material(_probeSh) { hideFlags = HideFlags.HideAndDontSave };
            _triMesh = new Mesh { name = "GO selftest full-screen triangle", hideFlags = HideFlags.HideAndDontSave };
            _triMesh.vertices = new[] { new Vector3(-1, -1, 0), new Vector3(3, -1, 0), new Vector3(-1, 3, 0) };
            _triMesh.triangles = new[] { 0, 1, 2 };
            _triMesh.bounds = new Bounds(Vector3.zero, Vector3.one * 1e6f);
            return true;
        }

        private ModCamera P1Cam => ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0);

        /// <summary>Distance from player 1's camera to what each FrameGreens sample shows (same 64x64 grid; colliders only, so
        /// infinity where nothing solid is hit).</summary>
        private float[] SampleDistances(float x0, float x1, float y0, float y1)
        {
            var d = new float[64 * 64];
            var cam = P1Cam?.Camera;
            for (int i = 0; i < 64; i++)
                for (int j = 0; j < 64; j++)
                {
                    d[i * 64 + j] = float.PositiveInfinity;
                    if (!cam) continue;
                    var ray = cam.ViewportPointToRay(new Vector3(x0 + (x1 - x0) * (i + 0.5f) / 64f, y0 + (y1 - y0) * (j + 0.5f) / 64f, 0f));
                    if (Physics.Raycast(ray, out var h, 3000f, ~0, QueryTriggerInteraction.Ignore)) d[i * 64 + j] = h.distance;
                }
            return d;
        }

        /// <summary>The kept share over unclipped samples nearer than near and farther than far (metres).</summary>
        private static string KeptByDistance(float[] a, float[] z, float[] s, float[] dist, float near, float far)
        {
            (float median, float high, float low, int n) Pick(Func<float, bool> keep)
            {
                var aa = new List<float>(); var zz = new List<float>(); var ss = new List<float>();
                for (int i = 0; i < a.Length; i++) if (a[i] < 0.97f && keep(dist[i])) { aa.Add(a[i]); zz.Add(z[i]); ss.Add(s[i]); }
                return Kept(aa.ToArray(), zz.ToArray(), ss.ToArray());
            }
            return $"nearer than {near:0} m: {KeptText(Pick(x => x < near))}; farther than {far:0} m: {KeptText(Pick(x => x > far && !float.IsInfinity(x)))}";
        }

        /// <summary>The sun's share and the frame with the sun's shadows off, against on: shadows must show before a mask test
        /// says anything.</summary>
        private IEnumerator ShadowsShow(Light sun, Action<bool> ok)
        {
            Color on = default, off = default;
            yield return FrameRegion(Full, 0.05f, 0.95f, 0.05f, 0.6f, c => on = c);
            var s0 = sun.shadows;
            sun.shadows = LightShadows.None;
            yield return Frames(15);
            yield return FrameRegion(Full, 0.05f, 0.95f, 0.05f, 0.6f, c => off = c);
            yield return Shot("light-d-shadows-off");
            sun.shadows = s0;
            yield return Frames(15);
            bool show = Rgb4(off) - Rgb4(on) > 0.01f;
            Info($"light-d: the frame with the sun's shadows off: {C(on)} -> {C(off)} ({(show ? "shadows show" : "too few shadows at noon to move the mean; the mask tests below show whether the mask is drawn")})");
            ok(show);
        }

        // ================================================================== T18, the other slots

        private IEnumerator ShadowSlot(bool shadowsShow)
        {
            var mode0 = GraphicsSettings.GetShaderMode(BuiltinShaderType.ScreenSpaceShadows);
            var custom0 = GraphicsSettings.GetCustomShader(BuiltinShaderType.ScreenSpaceShadows);
            void Put() { GraphicsSettings.SetCustomShader(BuiltinShaderType.ScreenSpaceShadows, custom0); GraphicsSettings.SetShaderMode(BuiltinShaderType.ScreenSpaceShadows, mode0); }
            _restore.Add(Put);
            Info($"T18 shadows: the slot is '{custom0?.name}' ({mode0})");
            yield return TakeBaseline("village, for T18 shadows");
            float[] a = null, z = null;
            yield return SunShare(x => a = x, x => z = x);

            GraphicsSettings.SetCustomShader(BuiltinShaderType.ScreenSpaceShadows, _ssCopy);
            GraphicsSettings.SetShaderMode(BuiltinShaderType.ScreenSpaceShadows, BuiltinShaderMode.UseCustom);
            yield return Frames(15);
            Color full = default; float[] cp = null;
            yield return FrameRegion(Full, 0.05f, 0.95f, 0.05f, 0.95f, c => full = c);
            yield return FrameGreens(0.05f, 0.95f, 0.05f, 0.5f, x => cp = x);
            yield return Shot("light-d-t18-shadows-copy");
            var kc = KeptUnclipped(a, z, cp);
            Info($"T18 shadows: the verbatim copy, now '{GraphicsSettings.GetCustomShader(BuiltinShaderType.ScreenSpaceShadows)?.name}' ({GraphicsSettings.GetShaderMode(BuiltinShaderType.ScreenSpaceShadows)}): frame {C(full)} against {C(_base)}; sun kept {KeptText(kc)}");
            Check("T18 shadows: the bundle's verbatim copy renders the frame as the built-in one does", Dist(full, _base) < 0.02f && Mathf.Abs(kc.median - 1f) < 0.05f, $"off by {Dist(full, _base):0.000}, sun kept {kc.median:0.00}");

            GraphicsSettings.SetCustomShader(BuiltinShaderType.ScreenSpaceShadows, _ssTest);
            yield return Frames(15);
            yield return FrameRegion(Full, 0.05f, 0.95f, 0.05f, 0.95f, c => full = c);
            Check("T18 shadows: the test shader with its gate off renders the frame unchanged", Dist(full, _base) < 0.02f, $"off by {Dist(full, _base):0.000}");

            Shader.SetGlobalFloat(IdMaskScale, 0.5f); Shader.SetGlobalFloat(IdMaskGate, 1f);
            yield return Frames(15);
            float[] half = null;
            yield return FrameGreens(0.05f, 0.95f, 0.05f, 0.5f, x => half = x);
            yield return Shot("light-d-t18-shadows-mask-half");
            Shader.SetGlobalFloat(IdMaskGate, 0f);
            var kh = KeptUnclipped(a, z, half);
            Info($"T18 shadows: gate on, mask x0.5: sun kept {KeptText(kh)}; by distance: {KeptByDistance(a, z, half, SampleDistances(0.05f, 0.95f, 0.05f, 0.5f), 140f, 160f)}");
            Check("T18 shadows: the test shader's mask scale halves the sun (kept 0.4 to 0.6)", kh.n > 200 && kh.median > 0.4f && kh.median < 0.6f, KeptText(kh));

            Put();
            yield return BackToBaseline("T18 shadows, put back");
        }

        private IEnumerator ReflectionSlot()
        {
            var mode0 = GraphicsSettings.GetShaderMode(BuiltinShaderType.DeferredReflections);
            var custom0 = GraphicsSettings.GetCustomShader(BuiltinShaderType.DeferredReflections);
            void Put() { GraphicsSettings.SetCustomShader(BuiltinShaderType.DeferredReflections, custom0); GraphicsSettings.SetShaderMode(BuiltinShaderType.DeferredReflections, mode0); }
            _restore.Add(Put);
            Info($"T18 reflections: the slot is '{custom0?.name}' ({mode0}); default reflection {RenderSettings.defaultReflectionMode} at {RenderSettings.reflectionIntensity}");
            yield return TakeBaseline("village, for T18 reflections");
            const float X0 = 0.05f, X1 = 0.95f, Y0 = 0.05f, Y1 = 0.5f;
            Color g0 = default, gc = default, gt = default, gm = default;
            yield return FrameRegion(Full, X0, X1, Y0, Y1, c => g0 = c);

            GraphicsSettings.SetCustomShader(BuiltinShaderType.DeferredReflections, _drCopy);
            GraphicsSettings.SetShaderMode(BuiltinShaderType.DeferredReflections, BuiltinShaderMode.UseCustom);
            yield return Frames(15);
            Color full = default;
            yield return FrameRegion(Full, 0.05f, 0.95f, 0.05f, 0.95f, c => full = c);
            yield return FrameRegion(Full, X0, X1, Y0, Y1, c => gc = c);
            Info($"T18 reflections: the verbatim copy, now '{GraphicsSettings.GetCustomShader(BuiltinShaderType.DeferredReflections)?.name}' ({GraphicsSettings.GetShaderMode(BuiltinShaderType.DeferredReflections)}): frame {C(full)} against {C(_base)}");
            Check("T18 reflections: the bundle's verbatim copy renders the frame as the built-in one does", Dist(full, _base) < 0.02f && Dist(gc, g0) < 0.01f, $"off by {Dist(full, _base):0.000}, ground {Dist(gc, g0):0.000}");

            GraphicsSettings.SetCustomShader(BuiltinShaderType.DeferredReflections, _drTest);
            yield return Frames(15);
            yield return FrameRegion(Full, X0, X1, Y0, Y1, c => gt = c);
            Check("T18 reflections: the test shader with its gate off renders the ground unchanged", Dist(gt, g0) < 0.01f, $"off by {Dist(gt, g0):0.000}");

            Shader.SetGlobalColor(IdRefColor, new Color(0.25f, 0f, 0.25f, 1f)); Shader.SetGlobalFloat(IdRefGate, 1f);
            yield return Frames(15);
            yield return FrameRegion(Full, X0, X1, Y0, Y1, c => gm = c);
            yield return Shot("light-d-t18-reflections-magenta");
            Info($"T18 reflections: gate on, reflection (0.25, 0, 0.25): ground {C(g0)} -> {C(gm)}, magenta {Magenta01(g0):0.000} -> {Magenta01(gm):0.000}");
            string how = "set at runtime";
            if (Magenta01(gm) - Magenta01(g0) <= 0.05f)
            {
                // Run 1 (lightd1) saw no change: the slot may keep the shader it built at startup. Try making it rebuild.
                GraphicsSettings.SetShaderMode(BuiltinShaderType.DeferredReflections, BuiltinShaderMode.Disabled);
                yield return Frames(5);
                GraphicsSettings.SetCustomShader(BuiltinShaderType.DeferredReflections, _drTest);
                GraphicsSettings.SetShaderMode(BuiltinShaderType.DeferredReflections, BuiltinShaderMode.UseCustom);
                yield return Frames(15);
                yield return FrameRegion(Full, X0, X1, Y0, Y1, c => gm = c);
                Info($"T18 reflections: after Disabled then UseCustom again: magenta {Magenta01(gm):0.000}");
                how = "after a pass through Disabled";
                var cam = P1Cam?.Camera;
                if (Magenta01(gm) - Magenta01(g0) <= 0.05f && cam)
                {
                    var path0 = cam.renderingPath;
                    cam.renderingPath = RenderingPath.Forward;
                    yield return Frames(3);
                    cam.renderingPath = path0;
                    yield return Frames(15);
                    yield return FrameRegion(Full, X0, X1, Y0, Y1, c => gm = c);
                    Info($"T18 reflections: after the camera's path went Forward and back ({path0}): magenta {Magenta01(gm):0.000}");
                    how = "after the camera's rendering path was toggled";
                }
                if (Magenta01(gm) - Magenta01(g0) <= 0.05f)
                {
                    // Does the test shader draw at all? A huge reflection colour would show even through a small weight.
                    Shader.SetGlobalColor(IdRefColor, new Color(20f, 0f, 20f, 1f));
                    yield return Frames(15);
                    yield return FrameRegion(Full, X0, X1, Y0, Y1, c => gm = c);
                    Info($"T18 reflections: reflection colour (20, 0, 20): magenta {Magenta01(gm):0.000}");
                    how = "with a huge reflection colour";
                }
            }
            Shader.SetGlobalFloat(IdRefGate, 0f);
            yield return Shot("light-d-t18-reflections-after");
            // Known (strategy.md, run C): the slot ignores a runtime custom shader. An Info line, so RESULT FAIL means a regression.
            Info($"T18 reflections: the test shader's reflection {(Magenta01(gm) - Magenta01(g0) > 0.05f ? "reaches" : "doesn't reach")} the frame: magenta {Magenta01(g0):0.000} -> {Magenta01(gm):0.000}, {how}");

            Put();
            yield return BackToBaseline("T18 reflections, put back");
        }

        /// <summary>A camera that isn't a player's (the kind a capture or the bake uses), rendering to a texture after player 1's
        /// camera, while the deferred test shader removes the sun on player 1's camera only: it must still see the sun.</summary>
        private IEnumerator CaptureCameraGate(Light sun)
        {
            var main = P1Cam?.Camera;
            if (!main) { Check("T18 capture: player 1's camera", false); yield break; }
            var mode0 = GraphicsSettings.GetShaderMode(BuiltinShaderType.DeferredShading);
            var custom0 = GraphicsSettings.GetCustomShader(BuiltinShaderType.DeferredShading);
            void Put() { GraphicsSettings.SetCustomShader(BuiltinShaderType.DeferredShading, custom0); GraphicsSettings.SetShaderMode(BuiltinShaderType.DeferredShading, mode0); }
            _restore.Add(Put);
            var rt = new RenderTexture(320, 180, 24, RenderTextureFormat.ARGBHalf) { name = "GO selftest capture", hideFlags = HideFlags.HideAndDontSave };
            rt.Create();
            var go = new GameObject("GraphicsOverhaul selftest capture camera");
            var cap = go.AddComponent<Camera>();
            cap.CopyFrom(main);
            cap.targetTexture = rt; cap.depth = main.depth + 10f; cap.renderingPath = RenderingPath.DeferredShading; cap.allowHDR = true; cap.allowMSAA = false;
            _restore.Add(() => { if (go) UnityEngine.Object.Destroy(go); if (rt) { rt.Release(); UnityEngine.Object.Destroy(rt); } });
            yield return Frames(15);
            Color c0 = default, c1 = default;
            yield return ReadMean(rt, c => c0 = c);
            float[] a = null, z = null;
            yield return SunShare(x => a = x, x => z = x);

            GraphicsSettings.SetCustomShader(BuiltinShaderType.DeferredShading, _dsTest);
            GraphicsSettings.SetShaderMode(BuiltinShaderType.DeferredShading, BuiltinShaderMode.UseCustom);
            _gateOn = true; _gateTarget = 0; _gateRatio = 0f; _gateDir = sun.transform.forward;
            yield return Frames(15);
            float[] none = null;
            yield return FrameGreens(0.05f, 0.95f, 0.05f, 0.5f, x => none = x);
            yield return ReadMean(rt, c => c1 = c);
            _gateOn = false;
            // Positive control: the gate forced on as a plain global, so every camera reads it, the capture camera included.
            Color c2 = default;
            Shader.SetGlobalFloat(IdGate, 1f); Shader.SetGlobalVector(IdSunDir, sun.transform.forward); Shader.SetGlobalFloat(IdRatio, 0f);
            yield return Frames(15);
            yield return ReadMean(rt, c => c2 = c);
            Shader.SetGlobalFloat(IdGate, 0f);
            Info($"T18 capture, positive control (gate on for every camera): the capture camera {C(c0)} -> {C(c2)}");
            Check("T18 capture: the capture camera does read the gate when it's on for it (positive control darkens it)", Rgb4(c0) - Rgb4(c2) > 0.02f, $"{C(c0)} -> {C(c2)}");
            Put();
            yield return Frames(15);
            var kn = KeptUnclipped(a, z, none);
            Info($"T18 capture: player 1's sun kept {KeptText(kn)}; the capture camera {C(c0)} -> {C(c1)}");
            Check("T18 capture: with the gate on player 1's camera, a non-player camera rendering after it keeps its sun", kn.median < 0.1f && Dist(c0, c1) < 0.01f, $"player 1 kept {kn.median:0.00}, capture off by {Dist(c0, c1):0.000}");
            UnityEngine.Object.Destroy(go); rt.Release(); UnityEngine.Object.Destroy(rt);
        }

        private static IEnumerator ReadMean(RenderTexture rt, Action<Color> got)
        {
            yield return new WaitForEndOfFrame();
            var t = ReadFloat(rt);
            var px = t.GetPixels();
            UnityEngine.Object.Destroy(t);
            float r = 0, g = 0, b = 0;
            foreach (var p in px) { r += p.r; g += p.g; b += p.b; }
            got(new Color(r / px.Length, g / px.Length, b / px.Length));
        }

        // ================================================================== T19

        private IEnumerator CascadeCopy(Light sun)
        {
            var cam = P1Cam?.Camera;
            if (!cam) { Check("T19: player 1's camera", false); yield break; }
            const int N = 2048;
            var copy = new RenderTexture(N, N, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear) { name = "GO selftest shadow copy", hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Point };
            copy.Create();
            var parms = new ComputeBuffer(26, 16);
            var cbCopy = new CommandBuffer { name = "GO selftest shadow copy" };
            cbCopy.SetShadowSamplingMode(BuiltinRenderTextureType.CurrentActive, ShadowSamplingMode.RawDepth);
            cbCopy.Blit(BuiltinRenderTextureType.CurrentActive, copy);
            var cbParams = new CommandBuffer { name = "GO selftest shadow params" };
            int k = _shadowParamsCs.FindKernel("CSCopy");
            cbParams.SetComputeBufferParam(_shadowParamsCs, k, IdShadowParams, parms);
            cbParams.DispatchCompute(_shadowParamsCs, k, 1, 1, 1);
            sun.AddCommandBuffer(LightEvent.AfterShadowMap, cbCopy);
            sun.AddCommandBuffer(LightEvent.BeforeScreenspaceMask, cbParams);
            void Remove()
            {
                if (sun) { sun.RemoveCommandBuffer(LightEvent.AfterShadowMap, cbCopy); sun.RemoveCommandBuffer(LightEvent.BeforeScreenspaceMask, cbParams); }
                cbCopy.Release(); cbParams.Release(); parms.Release(); copy.Release(); UnityEngine.Object.Destroy(copy);
            }
            bool removed = false;
            _restore.Add(() => { if (!removed) Remove(); });
            yield return Frames(15);
            Color full = default;
            yield return FrameRegion(Full, 0.05f, 0.95f, 0.05f, 0.95f, c => full = c);
            Check("T19: the copies leave the frame unchanged", Dist(full, _base) < 0.02f, $"{C(full)} against {C(_base)}");

            // Read back both.
            yield return new WaitForEndOfFrame();
            var p = new Vector4[26];
            parms.GetData(p);
            float[] depth = null;
            var req = AsyncGPUReadback.Request(copy, 0, TextureFormat.RFloat);
            while (!req.done) yield return null;
            if (!req.hasError) depth = req.GetData<float>().ToArray();
            removed = true; Remove();

            bool marker = p[25] == new Vector4(1, 2, 3, 4);
            Info($"T19: constants marker {p[25]}; splits near {p[16]}, far {p[17]}; spheres {p[18]} {p[19]} {p[20]} {p[21]}; sq radii {p[22]}; _LightShadowData {p[23]}; fade {p[24]}");
            Info($"T19: unity_WorldToShadow[0] rows {p[0]} {p[1]} {p[2]} {p[3]}");
            Check("T19: a compute dispatch at BeforeScreenspaceMask reads the shadow constants (marker written, matrix 0 not zero, split radii set)", marker && p[0].sqrMagnitude > 0f && p[22].x > 0f, $"marker {marker}, row 0 {p[0]}, sq radii {p[22]}");
            if (depth == null) { Check("T19: the shadow map copy reads back", false); yield break; }
            int written = depth.Count(d => d > 1e-6f && d < 1f - 1e-6f);
            Info($"T19: shadow map copy {N}x{N}: {written} of {depth.Length} texels between the clear values; min {depth.Min():0.0000}, max {depth.Max():0.0000}");
            Check("T19: the cascade shadow map copied at AfterShadowMap holds depth (a fifth or more of the texels written)", written > depth.Length / 5, $"{written} of {depth.Length}");

            // Agreement at a lit point of open ground: its shadow coordinate's depth against the copied map's depth there.
            var hits = new List<(Vector3 pt, string what)>();
            foreach (var v in new[] { new Vector2(0.5f, 0.3f), new Vector2(0.3f, 0.25f), new Vector2(0.7f, 0.25f), new Vector2(0.5f, 0.15f), new Vector2(0.4f, 0.4f) })
                if (Physics.Raycast(cam.ViewportPointToRay(v), out var h, 140f, ~0, QueryTriggerInteraction.Ignore)) hits.Add((h.point, $"viewport {v} '{h.collider.name}'"));
            int agree = 0, tried = 0;
            foreach (var (pt, what) in hits)
            {
                int ci = -1;
                for (int i = 0; i < 4; i++) { var sp = p[18 + i]; if ((pt - (Vector3)sp).sqrMagnitude < p[22][i]) { ci = i; break; } }
                if (ci < 0) { Info($"T19: {what} at {pt} is in no cascade"); continue; }
                var w = new Vector4(pt.x, pt.y, pt.z, 1f);
                var sc = new Vector3(Vector4.Dot(p[ci * 4], w), Vector4.Dot(p[ci * 4 + 1], w), Vector4.Dot(p[ci * 4 + 2], w));
                float Near(float u, float vv)
                {
                    int x = Mathf.Clamp((int)(u * N), 1, N - 2), y = Mathf.Clamp((int)(vv * N), 1, N - 2);
                    float best = float.MaxValue, at = 0;
                    for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++) { float d = depth[(y + dy) * N + x + dx]; if (Mathf.Abs(d - sc.z) < best) { best = Mathf.Abs(d - sc.z); at = d; } }
                    return at;
                }
                float dUp = Near(sc.x, sc.y), dFlip = Near(sc.x, 1f - sc.y);
                tried++;
                bool ok = Mathf.Abs(dUp - sc.z) < 0.01f || Mathf.Abs(dFlip - sc.z) < 0.01f;
                if (ok) agree++;
                Info($"T19: {what} at {pt}: cascade {ci}, shadow coordinate {sc}; copied depth there {dUp:0.0000} (rows as read), {dFlip:0.0000} (rows flipped)");
            }
            Check("T19: the copied map and the copied constants agree at lit ground points (depth within 0.01 at the shadow coordinate)", tried > 0 && agree * 2 >= tried, $"{agree} of {tried}");
        }

        private IEnumerator MaskMultiply(Light sun)
        {
            var cb = new CommandBuffer { name = "GO selftest mask multiply" };
            cb.DrawMesh(_triMesh, Matrix4x4.identity, _probeMat, 0, 0);
            bool on = false;
            void Add() { if (!on && sun) { sun.AddCommandBuffer(LightEvent.AfterScreenspaceMask, cb); on = true; } }
            void Drop() { if (on && sun) { sun.RemoveCommandBuffer(LightEvent.AfterScreenspaceMask, cb); on = false; } }
            float strength0 = sun.shadowStrength, dist0 = QualitySettings.shadowDistance;
            _restore.Add(() => { Drop(); cb.Release(); _strengthOn = false; if (sun) sun.shadowStrength = strength0; QualitySettings.shadowDistance = dist0; });
            _probeMat.SetFloat(IdMaskMul, 0.5f);
            var parms = new ComputeBuffer(26, 16);
            var cbParams = new CommandBuffer { name = "GO selftest shadow params (mask cases)" };
            int pk = _shadowParamsCs.FindKernel("CSCopy");
            cbParams.SetComputeBufferParam(_shadowParamsCs, pk, IdShadowParams, parms);
            cbParams.DispatchCompute(_shadowParamsCs, pk, 1, 1, 1);
            sun.AddCommandBuffer(LightEvent.BeforeScreenspaceMask, cbParams);
            _restore.Add(() => { if (sun) sun.RemoveCommandBuffer(LightEvent.BeforeScreenspaceMask, cbParams); cbParams.Release(); parms.Release(); });
            var dist = SampleDistances(0.05f, 0.95f, 0.05f, 0.5f);
            Info($"T19 mask: sample distances: {dist.Count(x => x < 140f)} nearer than 140 m, {dist.Count(x => x > 160f && !float.IsInfinity(x))} farther than 160 m, {dist.Count(float.IsInfinity)} hit nothing solid");

            // Each case: the sun's share as is and with no sun, then with the multiply.
            var cases = new (string name, Action set)[]
            {
                ("shadows as set", () => { }),
                ("shadowStrength 0", () => { _strength = 0f; _strengthOn = true; }),
                ("no casters in range (shadow distance 0.5 m)", () => { _strengthOn = false; QualitySettings.shadowDistance = 0.5f; }),
            };
            foreach (var (name, set) in cases)
            {
                set();
                yield return Frames(15);
                float[] a = null, z = null, m = null;
                yield return SunShare(x => a = x, x => z = x);
                Add();
                yield return Frames(15);
                yield return FrameGreens(0.05f, 0.95f, 0.05f, 0.5f, x => m = x);
                yield return Shot($"light-d-t19-mask-x05-{name.Split(' ')[0]}");
                Drop();
                yield return new WaitForEndOfFrame();
                var pv = new Vector4[26];
                parms.GetData(pv);
                Info($"T19 mask, {name}: _LightShadowData read at BeforeScreenspaceMask {pv[23]} (x is the strength term: 1 - strength), marker {pv[25]}; kept by distance: {KeptByDistance(a, z, m, dist, 140f, 160f)}");
                var km = KeptUnclipped(a, z, m);
                Info($"T19 mask, {name} (strength in the hook {(_strengthOn ? _strength.ToString() : "as the game sets it")}, distance {QualitySettings.shadowDistance}): a x0.5 multiply at AfterScreenspaceMask keeps {KeptText(km)}");
                if (name == "shadows as set")
                    Check("T19: a multiply into the screen-space mask at AfterScreenspaceMask halves the sun (kept 0.4 to 0.6)", km.n > 200 && km.median > 0.4f && km.median < 0.6f, KeptText(km));
                else
                    Info($"T19 mask, {name}: {(km.median < 0.7f ? "the mask is still drawn and the multiply applies" : "the multiply doesn't apply: no mask is drawn in this case")}");
            }
            _strengthOn = false; QualitySettings.shadowDistance = dist0;
            yield return BackToBaseline("T19 mask");
        }

        // ================================================================== T15

        private IEnumerator GbufferCopies()
        {
            var cam = P1Cam?.Camera;
            if (!cam) { Check("T15: player 1's camera", false); yield break; }
            int w = cam.pixelWidth, h = cam.pixelHeight;
            var g0 = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear) { name = "GO selftest RT0 copy", hideFlags = HideFlags.HideAndDontSave };
            var g2 = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear) { name = "GO selftest RT2 copy", hideFlags = HideFlags.HideAndDontSave };
            var g1 = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear) { name = "GO selftest RT1 copy", hideFlags = HideFlags.HideAndDontSave };
            g0.Create(); g2.Create(); g1.Create();
            float scale = 0.5f;
            int target = 0;   // 0: write RT0 from its copy; 1: write RT1 (specular colour; smoothness, in alpha, kept by ColorMask RGB)
            var cb = new CommandBuffer { name = "GO selftest G-buffer copies" };
            bool write = false;
            void Record()
            {
                cb.Clear();
                cb.Blit(BuiltinRenderTextureType.GBuffer0, g0);
                cb.Blit(BuiltinRenderTextureType.GBuffer2, g2);
                cb.Blit(BuiltinRenderTextureType.GBuffer1, g1);
                if (write)
                {
                    cb.SetGlobalTexture(IdGbufCopy, target == 1 ? g1 : g0);
                    cb.SetGlobalFloat(IdGbufScale, scale);
                    cb.SetRenderTarget(target == 1 ? BuiltinRenderTextureType.GBuffer1 : BuiltinRenderTextureType.GBuffer0);
                    cb.DrawMesh(_triMesh, Matrix4x4.identity, _probeMat, 0, 1);
                }
            }
            Record();
            cam.AddCommandBuffer(CameraEvent.BeforeReflections, cb);
            bool removed = false;
            void Remove() { if (removed) return; removed = true; if (cam) cam.RemoveCommandBuffer(CameraEvent.BeforeReflections, cb); cb.Release(); g0.Release(); g2.Release(); g1.Release(); UnityEngine.Object.Destroy(g0); UnityEngine.Object.Destroy(g2); UnityEngine.Object.Destroy(g1); }
            _restore.Add(Remove);
            yield return Frames(15);
            Color full = default;
            yield return FrameRegion(Full, 0.05f, 0.95f, 0.05f, 0.95f, c => full = c);
            Check("T15: copying RT0 and RT2 at BeforeReflections leaves the frame unchanged", Dist(full, _base) < 0.02f, $"{C(full)} against {C(_base)}");

            yield return new WaitForEndOfFrame();
            var t0 = ReadFloat(g0); var t2 = ReadFloat(g2); var t1 = ReadFloat(g1);
            var p0 = t0.GetPixels(); var p2 = t2.GetPixels(); var p1 = t1.GetPixels();
            UnityEngine.Object.Destroy(t1);
            DumpPng(t0, "t15-rt0-copy"); DumpPng(t2, "t15-rt2-copy");
            Info($"T15: RT0 copy sum {p0.Sum(c => c.r + c.g + c.b):0}, RT2 copy sum {p2.Sum(c => c.r + c.g + c.b):0} over {p0.Length} pixels");
            UnityEngine.Object.Destroy(t0); UnityEngine.Object.Destroy(t2);
            int geo = 0, unit = 0; float ar = 0, ag = 0, ab = 0, sr = 0, sg = 0, sb = 0, sa = 0;
            for (int i = 0; i < p2.Length; i++)
            {
                var n = new Vector3(p2[i].r * 2 - 1, p2[i].g * 2 - 1, p2[i].b * 2 - 1);
                float len = n.magnitude;
                if (p2[i].r + p2[i].g + p2[i].b < 1e-3f && p0[i].r + p0[i].g + p0[i].b < 1e-3f) continue;   // cleared (sky)
                geo++;
                if (Mathf.Abs(len - 1f) < 0.05f) unit++;
                ar += p0[i].r; ag += p0[i].g; ab += p0[i].b;
                sr += p1[i].r; sg += p1[i].g; sb += p1[i].b; sa += p1[i].a;
            }
            Info($"T15: RT1 copy on geometry: mean specular colour ({sr / Math.Max(geo, 1):0.000}, {sg / Math.Max(geo, 1):0.000}, {sb / Math.Max(geo, 1):0.000}), smoothness {sa / Math.Max(geo, 1):0.000}");
            Info($"T15: RT0 copy mean albedo on {geo} geometry pixels ({ar / Math.Max(geo, 1):0.000}, {ag / Math.Max(geo, 1):0.000}, {ab / Math.Max(geo, 1):0.000}); RT2 copy normals of unit length {unit} of {geo}");
            Check("T15: the copies read back as a G-buffer (geometry albedo, unit-length normals on 90% of geometry pixels)", geo > p0.Length / 4 && unit > geo * 9 / 10, $"geometry {geo} of {p0.Length}, unit normals {unit}");

            // A pass writing RT0 from its own copy at x1, x0.5 and x0: x1 must change nothing; x0 leaves only what doesn't scale
            // with albedo (the sun's specular, from RT1).
            float[] a = null, z = null;
            yield return SunShare(x => a = x, x => z = x);
            var dist = SampleDistances(0.05f, 0.95f, 0.05f, 0.5f);
            var kept = new Dictionary<float, (float median, float high, float low, int n)>();
            foreach (var sc in new[] { 1f, 0.5f, 0f })
            {
                scale = sc; write = true; Record();
                yield return Frames(15);
                float[] m = null;
                yield return FrameGreens(0.05f, 0.95f, 0.05f, 0.5f, x => m = x);
                yield return Shot($"light-d-t15-albedo-x{sc:0.0}");
                write = false; Record();
                yield return Frames(5);
                var k = KeptUnclipped(a, z, m);
                kept[sc] = k;
                int above09 = 0, nn = 0;
                for (int i = 0; i < a.Length; i++) { float share = a[i] - z[i]; if (a[i] < 0.97f && share > 0.1f) { nn++; if ((m[i] - z[i]) / share > 0.9f) above09++; } }
                Info($"T15: RT0 rewritten from its copy at x{sc:0.0}: sun kept {KeptText(k)}, above 0.9 {(nn > 0 ? above09 / (float)nn : 0):P0}; by distance: {KeptByDistance(a, z, m, dist, 140f, 160f)}");
            }
            Check("T15: writing RT0 from its copy at x1 changes nothing (kept 0.9 to 1.1)", kept[1f].median > 0.9f && kept[1f].median < 1.1f, KeptText(kept[1f]));
            Check("T15: a pass at BeforeReflections writing RT0 from its copy reaches the lighting (x0.5 keeps less than x1, x0 less than x0.5)", kept[0.5f].median < kept[1f].median - 0.15f && kept[0f].median < kept[0.5f].median - 0.15f, $"x1 {kept[1f].median:0.00}, x0.5 {kept[0.5f].median:0.00}, x0 {kept[0f].median:0.00}");
            Info($"T15: if the part of the sun's share that doesn't scale with albedo is s, x0.5 should keep (1 + s) / 2: x0 kept {kept[0f].median:0.00} predicts {(1f + kept[0f].median) / 2f:0.00} at x0.5, measured {kept[0.5f].median:0.00}");
            {
                int unclipped = 0; for (int i = 0; i < a.Length; i++) if (a[i] < 0.97f) unclipped++;
                Info($"T15: the kept shares come from {unclipped} unclipped samples of {a.Length}");
            }

            // RT1's colour at x0: no specular from anything. Both frames (sun and no sun) with RT1 zeroed, since reflections
            // read RT1 too. If the part that doesn't scale with albedo is the sun's specular, the sun keeps 1 - s here.
            target = 1; scale = 0f; write = true; Record();
            yield return Frames(15);
            float[] a1 = null, z1 = null;
            yield return SunShare(x => a1 = x, x => z1 = x);
            yield return Shot("light-d-t15-specular-x0");
            write = false; target = 0; Record();
            yield return Frames(5);
            var m1 = new float[a.Length];
            for (int i = 0; i < a.Length; i++) m1[i] = a1[i] - z1[i] + z[i];
            var ks = KeptUnclipped(a, z, m1);
            Info($"T15: RT1's colour zeroed (frames with and without the sun both zeroed): the sun's share keeps {KeptText(ks)}; RT0 x0 kept {kept[0f].median:0.00}, so a specular reading predicts {1f - kept[0f].median:0.00}");
            Check("T15: the part of the sun that doesn't scale with albedo is its specular (RT1 zeroed keeps 1 - s, within 0.1)", ks.n > 100 && Mathf.Abs(ks.median - (1f - kept[0f].median)) < 0.1f, $"RT1 zeroed kept {ks.median:0.00}, predicted {1f - kept[0f].median:0.00}");
            Remove();
            yield return BackToBaseline("T15");
        }

        // ================================================================== T4 fallback on the ground

        private IEnumerator FallbackGround(Light sun)
        {
            EnsureCookie();
            Texture cookie0 = sun.cookie; float size0 = sun.cookieSize; int mask0 = sun.cullingMask;
            _restore.Add(() => { if (sun) { sun.cookie = cookie0; sun.cookieSize = size0; sun.cullingMask = mask0; } if (_waterSun) { UnityEngine.Object.Destroy(_waterSun.gameObject); _waterSun = null; } });
            int waterMask = LayerMask.GetMask("Water");
            const float X0 = 0.05f, X1 = 0.95f, Y0 = 0.05f, Y1 = 0.5f;
            float[] a = null, z = null, c = null, f = null;
            yield return SunShare(x => a = x, x => z = x);
            sun.cookie = _cookie; sun.cookieSize = 24f; sun.cullingMask = mask0 & ~waterMask;
            yield return Frames(20);
            yield return FrameGreens(X0, X1, Y0, Y1, x => c = x);
            yield return Shot("light-d-t4-ground-cookie-off-water");
            var go = new GameObject("GraphicsOverhaul selftest water sun");
            _waterSun = go.AddComponent<Light>();
            _waterSun.type = LightType.Directional; _waterSun.shadows = LightShadows.None; _waterSun.cullingMask = waterMask;
            yield return Frames(20);
            yield return FrameGreens(X0, X1, Y0, Y1, x => f = x);
            yield return Shot("light-d-t4-ground-fallback");
            UnityEngine.Object.Destroy(go); _waterSun = null;
            sun.cookie = cookie0; sun.cookieSize = size0; sun.cullingMask = mask0;
            yield return Frames(20);
            var kc = Kept(a, z, c); var kf = Kept(a, z, f);
            var diff = new List<float>();
            for (int i = 0; i < a.Length; i++) { float share = a[i] - z[i]; if (share > 0.1f) diff.Add((f[i] - c[i]) / share); }
            diff.Sort();
            float med = diff.Count > 0 ? diff[diff.Count / 2] : 0f;
            float p90 = diff.Count > 0 ? diff[(int)(diff.Count * 0.9f)] : 0f;
            Info($"T4 ground: cookied sun off Water {KeptText(kc)}; plus the Water-only copy {KeptText(kf)}; the copy adds a median {med:0.00} (p90 {p90:0.00}) of the sun's share to deferred ground");
            Info($"T4 ground VERDICT: {(Mathf.Abs(med) < 0.05f && p90 < 0.1f ? "the Water-only copy leaves deferred ground alone; the fallback holds" : "the Water-only copy changes deferred ground (the manual's 28-of-32-layers rule); the fallback needs another way to light the water")}");
            yield return BackToBaseline("T4 ground");
        }

        // ================================================================== T18 water through intensity

        private IEnumerator WaterIntensity()
        {
            bool ok = false;
            yield return SeaView(r => ok = r);
            if (!ok) yield break;
            float[] a = null, z = null, h = null;
            yield return FrameGreens(SeaX0, SeaX1, SeaY0, SeaY1, x => a = x);
            _sunScale = 0f; yield return Frames(20);
            yield return FrameGreens(SeaX0, SeaX1, SeaY0, SeaY1, x => z = x);
            _sunScale = 0.5f; yield return Frames(20);
            yield return FrameGreens(SeaX0, SeaX1, SeaY0, SeaY1, x => h = x);
            yield return Shot("light-d-t18-sea-sun-half");
            _sunScale = 1f; yield return Frames(20);
            var kh = Kept(a, z, h);
            Info($"T18 water: the sun's intensity at half keeps {KeptText(kh)} of its share on the sea");
            Check("T18 water: forward water dims with the sun's intensity (kept 0.4 to 0.6)", kh.n > 500 && kh.median > 0.4f && kh.median < 0.6f, KeptText(kh));
        }
    }
}
