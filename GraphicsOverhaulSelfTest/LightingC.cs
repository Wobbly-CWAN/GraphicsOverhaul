// Graphics Overhaul self-test, mode light-c: run C of the lighting plan (strategy.md T18, T20, T21), the hooks that need
// bundle shaders. Needs the go-lighttest bundle embedded (run.sh: LIGHT_BUNDLE, built by the scratch Unity project's
// BuildBundle.BuildLight):
//   - T18: a bundle shader in the DeferredShading slot, first a verbatim copy of Internal-DeferredShading (the frame must not
//     change), then a copy that scales the mod's sun, gated per camera and on the light's direction;
//   - T21: XeGTAO at BeforeReflections, per camera: prefilter, main pass (High), two denoise passes; the AO image, the depth
//     MIP chain written through five mip UAVs of one texture, and which y orientation the G-buffer normals need;
//   - T20: RWTexture3D writes, typed UAV loads of RGBA16F, and the same volume sampled as a texture.
// One camera, then two (T18's gate and T21's per-camera chain in split-screen).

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
        private Shader _dsCopy, _dsTest;
        private Shader[] _lightShaders = new Shader[0];
        private ComputeShader[] _lightComputes = new ComputeShader[0];
        private ComputeShader _gtao, _volCs;

        // T18: the gate the test shader reads, per camera
        private bool _gateOn;
        private int _gateTarget = -1;
        private float _gateRatio = 1f;
        private Vector3 _gateDir;
        private static readonly int IdGate = Shader.PropertyToID("_GOLightGate"), IdSunDir = Shader.PropertyToID("_GOSunDir"), IdRatio = Shader.PropertyToID("_GOSunRatio");

        // T21: XeGTAO per camera
        private sealed class Gtao
        {
            public Camera Cam;
            public CommandBuffer Cb;
            public int W, H;
            public RenderTexture Depth, Edges, Ao, AoPong, Final, NDepth, NGbuf, NGbufFlip;
            public int Frames;
        }
        private readonly Dictionary<Camera, Gtao> _gtaos = new Dictionary<Camera, Gtao>();
        private bool _gtaoOn;
        private int _gtaoTarget = -1;
        private int _gtaoDepthSource;       // 0 ResolvedDepth, 1 Depth, 2 _CameraDepthTexture
        private float _gtaoRadius = 1f;

        private IEnumerator LightC()
        {
            Info("light-c: run C of the lighting plan (strategy.md T18, T20, T21), bundle shaders");
            if (!LoadLightBundle()) yield break;
            bool ready = false;
            yield return LightSetup(r => ready = r);
            if (!ready) yield break;
            _undo.Add(ModCameras.OnBeforeRender(this, "light-c state", LightCBefore));
            _undo.Add(ModCameras.OnAfterRender(this, "light-c state", LightCAfter));
            _restore.Add(() =>
            {
                foreach (var g in _gtaos.Values) ReleaseGtao(g);
                _gtaos.Clear();
                Shader.SetGlobalFloat(IdGate, 0f);
            });

            var village = IslandSpots[0];
            yield return MoveTo(village.Stand);
            yield return Pin(village.Eye, village.Look);
            yield return Frames(30);
            yield return Shot("light-c-village-baseline");

            yield return Guard("T20 RWTexture3D and typed UAV loads", Volume3D());
            yield return Guard("T21 XeGTAO at BeforeReflections, one camera", GtaoOne(village));
            yield return Guard("T18 a bundle shader in the DeferredShading slot", DeferredSlot(village));

            // Two cameras.
            yield return MoveTo(village.Stand);
            var joined = new Outcome();
            yield return JoinSecondPlayer(joined);
            Check("light: a second local player joins and the screen splits", joined.Ok, Rects());
            if (joined.Ok)
            {
                yield return Settle(LocalControllers(), 30f, s => { });
                ForceHdr();
                yield return Pin(village.Eye, village.Look);
                yield return Frames(30);
                ResolutionOk("two cameras");
                yield return Guard("T21 XeGTAO per camera in split-screen", GtaoSplit());
                yield return Guard("T18 the gate on one camera of two", DeferredSlotSplit());
                Unpin();
                var dropped = new Outcome();
                yield return DropSecondPlayer(dropped);
                Check("light: the second player drops out", dropped.Ok);
                yield return Frames(30);
            }
            ResolutionOk("end");
        }

        private bool LoadLightBundle()
        {
            using (var stream = typeof(SelfTest).Assembly.GetManifestResourceStream("go-lighttest"))
            {
                if (stream == null) { Check("light-c: the go-lighttest bundle is embedded (run.sh: LIGHT_BUNDLE)", false); return false; }
                var bytes = new byte[stream.Length];
                int read = 0;
                while (read < bytes.Length) { int n = stream.Read(bytes, read, bytes.Length - read); if (n <= 0) break; read += n; }
                var bundle = AssetBundle.LoadFromMemory(bytes);
                if (!bundle) { Check("light-c: the go-lighttest bundle loads", false); return false; }
                _restore.Insert(0, () => bundle.Unload(true));
                var shaders = bundle.LoadAllAssets<Shader>();
                var computes = bundle.LoadAllAssets<ComputeShader>();
                _lightShaders = shaders; _lightComputes = computes;
                _dsCopy = shaders.FirstOrDefault(s => s.name == "Hidden/GraphicsOverhaul/DeferredShadingCopy");
                _dsTest = shaders.FirstOrDefault(s => s.name == "Hidden/GraphicsOverhaul/DeferredShadingTest");
                _gtao = computes.FirstOrDefault(c => c.name == "GOXeGTAO");
                _volCs = computes.FirstOrDefault(c => c.name == "GOVolumeTest");
                Info($"light-c: bundle shaders {string.Join(", ", shaders.Select(s => $"'{s.name}' supported {s.isSupported}"))}; compute {string.Join(", ", computes.Select(c => $"'{c.name}'"))}");
                Check("light-c: the bundle's shaders load and are supported", _dsCopy && _dsTest && _dsCopy.isSupported && _dsTest.isSupported && _gtao && _volCs);
                return _dsCopy && _dsTest && _gtao && _volCs;
            }
        }

        // ================================================================== hooks

        private bool _sGate;
        private void LightCBefore(ModCamera c)
        {
            var cam = c.Camera;
            if (!cam) return;
            if (_gateOn && Targets(_gateTarget, c))
            {
                _sGate = true;
                Shader.SetGlobalFloat(IdGate, 1f);
                Shader.SetGlobalVector(IdSunDir, _gateDir);
                Shader.SetGlobalFloat(IdRatio, _gateRatio);
            }
            if (_gtaoOn && Targets(_gtaoTarget, c)) RecordGtao(cam);
            else if (_gtaos.TryGetValue(cam, out var g) && g.Cb != null) g.Cb.Clear();
            if (_strengthOn && ModTime.Sun) { _sStrength = true; _sStrengthWas = ModTime.Sun.shadowStrength; ModTime.Sun.shadowStrength = _strength; }
        }

        private bool _strengthOn, _sStrength;
        private float _strength, _sStrengthWas;

        private void LightCAfter(ModCamera c)
        {
            if (_sStrength) { _sStrength = false; if (ModTime.Sun) ModTime.Sun.shadowStrength = _sStrengthWas; }
            if (_sGate) { _sGate = false; Shader.SetGlobalFloat(IdGate, 0f); }
        }

        // ================================================================== T20

        private IEnumerator Volume3D()
        {
            const int N = 32;
            var vol = new RenderTexture(N, N, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
            { dimension = TextureDimension.Tex3D, volumeDepth = N, enableRandomWrite = true, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, name = "GO selftest volume", hideFlags = HideFlags.HideAndDontSave };
            bool made = vol.Create();
            var result = new ComputeBuffer(4, sizeof(uint));
            try
            {
                Check("T20: an RGBA16F 3D render texture with random write is created", made && vol.IsCreated(), $"{vol.width}x{vol.height}x{vol.volumeDepth} {vol.format}");
                if (!made) yield break;
                result.SetData(new uint[4]);
                int kw = _volCs.FindKernel("CSWrite"), kr = _volCs.FindKernel("CSRead"), ks = _volCs.FindKernel("CSSample");
                var cb = new CommandBuffer { name = "GraphicsOverhaul selftest volume" };
                cb.SetComputeTextureParam(_volCs, kw, "_GOVol", vol);
                cb.DispatchCompute(_volCs, kw, N / 4, N / 4, N / 4);
                cb.SetComputeTextureParam(_volCs, kr, "_GOVol", vol);
                cb.SetComputeBufferParam(_volCs, kr, "_GOResult", result);
                cb.DispatchCompute(_volCs, kr, N / 4, N / 4, N / 4);
                cb.SetComputeTextureParam(_volCs, ks, "_GOVolSrv", vol);
                cb.SetComputeBufferParam(_volCs, ks, "_GOResult", result);
                cb.SetComputeFloatParam(_volCs, "_GOSize", N);
                cb.DispatchCompute(_volCs, ks, N / 4, N / 4, N / 4);
                Graphics.ExecuteCommandBuffer(cb);
                cb.Release();
                yield return Frames(3);
                var r = new uint[4];
                result.GetData(r);
                Info($"T20: typed UAV loads {r[1]}, mismatched {r[0]}; samples {r[3]}, mismatched {r[2]}");
                Check("T20: RWTexture3D writes read back right through typed UAV loads of RGBA16F", r[1] == N * N * N && r[0] == 0, $"{r[0]} of {r[1]} wrong");
                Check("T20: the same volume samples right as a texture", r[3] == N * N * N && r[2] == 0, $"{r[2]} of {r[3]} wrong");
            }
            finally { result.Release(); vol.Release(); UnityEngine.Object.Destroy(vol); }
        }

        // ================================================================== T21

        private static RenderTexture UavTex(int w, int h, RenderTextureFormat f, string name, int mips = 1)
        {
            var d = new RenderTextureDescriptor(w, h, f, 0) { enableRandomWrite = true, msaaSamples = 1, sRGB = false };
            if (mips > 1) { d.useMipMap = true; d.autoGenerateMips = false; d.mipCount = mips; }
            var rt = new RenderTexture(d) { name = name, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
            rt.Create();
            return rt;
        }

        private static RenderTexture UintTex(int w, int h, string name)
        {
            var d = new RenderTextureDescriptor(w, h, UnityEngine.Experimental.Rendering.GraphicsFormat.R32_UInt, 0) { enableRandomWrite = true, msaaSamples = 1 };
            var rt = new RenderTexture(d) { name = name, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
            rt.Create();
            return rt;
        }

        private static void ReleaseGtao(Gtao g)
        {
            if (g.Cam && g.Cb != null) g.Cam.RemoveCommandBuffer(CameraEvent.BeforeReflections, g.Cb);
            g.Cb?.Release();
            foreach (var rt in new[] { g.Depth, g.Edges, g.Ao, g.AoPong, g.Final, g.NDepth, g.NGbuf, g.NGbufFlip })
                if (rt) { rt.Release(); UnityEngine.Object.Destroy(rt); }
        }

        private Gtao GtaoFor(Camera cam)
        {
            int w = cam.pixelWidth, h = cam.pixelHeight;
            if (_gtaos.TryGetValue(cam, out var g) && g.W == w && g.H == h) return g;
            if (g != null) ReleaseGtao(g);
            g = new Gtao { Cam = cam, W = w, H = h, Cb = new CommandBuffer { name = "GraphicsOverhaul selftest XeGTAO" } };
            g.Depth = UavTex(w, h, RenderTextureFormat.RHalf, "GO gtao depth", 5);
            g.Edges = UavTex(w, h, RenderTextureFormat.R8, "GO gtao edges");
            g.Ao = UintTex(w, h, "GO gtao term");
            g.AoPong = UintTex(w, h, "GO gtao term pong");
            g.Final = UintTex(w, h, "GO gtao final");
            g.NDepth = UintTex(w, h, "GO gtao normals from depth");
            g.NGbuf = UintTex(w, h, "GO gtao normals from RT2");
            g.NGbufFlip = UintTex(w, h, "GO gtao normals from RT2, y flipped");
            cam.AddCommandBuffer(CameraEvent.BeforeReflections, g.Cb);
            _gtaos[cam] = g;
            Info($"T21: XeGTAO buffers for '{cam.name}' {w}x{h}: depth {g.Depth.format} mips {g.Depth.mipmapCount}, edges {g.Edges.format}, terms {g.Ao.graphicsFormat}");
            return g;
        }

        private void RecordGtao(Camera cam)
        {
            var g = GtaoFor(cam);
            var cb = g.Cb;
            cb.Clear();
            var cs = _gtao;
            int w = g.W, h = g.H;
            var P = cam.projectionMatrix;
            float tanX = 1f / P.m00, tanY = 1f / P.m11;
            float n = cam.nearClipPlane, f = cam.farClipPlane;
            var unpack = SystemInfo.usesReversedZBuffer ? new Vector4(-n * f / (f - n), -n / (f - n)) : new Vector4(n * f / (f - n), f / (f - n));
            var mul = new Vector4(tanX * 2f, tanY * -2f);
            cb.SetComputeIntParams(cs, "_GTAOViewportSize", w, h);
            cb.SetComputeVectorParam(cs, "_GTAOViewportPixelSize", new Vector4(1f / w, 1f / h));
            cb.SetComputeVectorParam(cs, "_GTAODepthUnpackConsts", unpack);
            cb.SetComputeVectorParam(cs, "_GTAOCameraTanHalfFOV", new Vector4(tanX, tanY));
            cb.SetComputeVectorParam(cs, "_GTAONDCToViewMul", mul);
            cb.SetComputeVectorParam(cs, "_GTAONDCToViewAdd", new Vector4(-tanX, tanY));
            cb.SetComputeVectorParam(cs, "_GTAONDCToViewMul_x_PixelSize", new Vector4(mul.x / w, mul.y / h));
            cb.SetComputeFloatParam(cs, "_GTAOEffectRadius", _gtaoRadius);
            cb.SetComputeFloatParam(cs, "_GTAOEffectFalloffRange", 0.615f);
            cb.SetComputeFloatParam(cs, "_GTAORadiusMultiplier", 1.457f);
            cb.SetComputeFloatParam(cs, "_GTAOFinalValuePower", 2.2f);
            cb.SetComputeFloatParam(cs, "_GTAODenoiseBlurBeta", 1.2f);
            cb.SetComputeFloatParam(cs, "_GTAOSampleDistributionPower", 2f);
            cb.SetComputeFloatParam(cs, "_GTAOThinOccluderCompensation", 0f);
            cb.SetComputeFloatParam(cs, "_GTAODepthMIPSamplingOffset", 3.3f);
            cb.SetComputeIntParam(cs, "_GTAONoiseIndex", 0);
            var w2c = cam.worldToCameraMatrix;
            var toView = Matrix4x4.Scale(new Vector3(1, 1, -1)) * w2c;
            var toViewFlip = Matrix4x4.Scale(new Vector3(1, -1, -1)) * w2c;
            RenderTargetIdentifier depth = _gtaoDepthSource == 0 ? new RenderTargetIdentifier(BuiltinRenderTextureType.ResolvedDepth)
                : _gtaoDepthSource == 1 ? new RenderTargetIdentifier(BuiltinRenderTextureType.Depth) : new RenderTargetIdentifier(Shader.PropertyToID("_CameraDepthTexture"));

            int kPre = cs.FindKernel("CSPrefilterDepths16x16");
            cb.SetComputeTextureParam(cs, kPre, "g_srcRawDepth", depth);
            for (int m = 0; m < 5; m++) cb.SetComputeTextureParam(cs, kPre, "g_outWorkingDepthMIP" + m, g.Depth, m);
            cb.DispatchCompute(cs, kPre, (w + 15) / 16, (h + 15) / 16, 1);

            cb.SetComputeMatrixParam(cs, "_GTAOWorldToView", _gtaoFlip ? toViewFlip : toView);
            int kMain = cs.FindKernel("CSGTAOHigh");
            cb.SetComputeTextureParam(cs, kMain, "g_srcWorkingDepth", g.Depth);
            cb.SetComputeTextureParam(cs, kMain, "g_srcNormalmap", BuiltinRenderTextureType.GBuffer2);
            cb.SetComputeTextureParam(cs, kMain, "g_outWorkingAOTerm", g.Ao);
            cb.SetComputeTextureParam(cs, kMain, "g_outWorkingEdges", g.Edges);
            cb.DispatchCompute(cs, kMain, (w + 7) / 8, (h + 7) / 8, 1);

            int kDen = cs.FindKernel("CSDenoisePass"), kLast = cs.FindKernel("CSDenoiseLastPass");
            cb.SetComputeTextureParam(cs, kDen, "g_srcWorkingAOTerm", g.Ao);
            cb.SetComputeTextureParam(cs, kDen, "g_srcWorkingEdges", g.Edges);
            cb.SetComputeTextureParam(cs, kDen, "g_outFinalAOTerm", g.AoPong);
            cb.DispatchCompute(cs, kDen, (w + 15) / 16, (h + 7) / 8, 1);
            cb.SetComputeTextureParam(cs, kLast, "g_srcWorkingAOTerm", g.AoPong);
            cb.SetComputeTextureParam(cs, kLast, "g_srcWorkingEdges", g.Edges);
            cb.SetComputeTextureParam(cs, kLast, "g_outFinalAOTerm", g.Final);
            cb.DispatchCompute(cs, kLast, (w + 15) / 16, (h + 7) / 8, 1);

            if (_gtaoNormals)
            {
                int kN = cs.FindKernel("CSGenerateNormals"), kL = cs.FindKernel("CSDebugLoadNormals");
                cb.SetComputeTextureParam(cs, kN, "g_srcRawDepth", depth);
                cb.SetComputeTextureParam(cs, kN, "g_outNormalmap", g.NDepth);
                cb.DispatchCompute(cs, kN, (w + 7) / 8, (h + 7) / 8, 1);
                cb.SetComputeTextureParam(cs, kL, "g_srcNormalmap", BuiltinRenderTextureType.GBuffer2);
                cb.SetComputeMatrixParam(cs, "_GTAOWorldToView", toView);
                cb.SetComputeTextureParam(cs, kL, "g_outNormalmap", g.NGbuf);
                cb.DispatchCompute(cs, kL, (w + 7) / 8, (h + 7) / 8, 1);
                cb.SetComputeMatrixParam(cs, "_GTAOWorldToView", toViewFlip);
                cb.SetComputeTextureParam(cs, kL, "g_outNormalmap", g.NGbufFlip);
                cb.DispatchCompute(cs, kL, (w + 7) / 8, (h + 7) / 8, 1);
            }
            g.Frames++;
        }

        private bool _gtaoFlip, _gtaoNormals;

        private static IEnumerator ReadUint(RenderTexture rt, Action<uint[]> got)
        {
            var req = AsyncGPUReadback.Request(rt, 0);
            float t0 = Time.realtimeSinceStartup;
            while (!req.done && Time.realtimeSinceStartup - t0 < 5f) yield return null;
            if (!req.done || req.hasError) { Info($"readback of '{rt.name}' failed (done {req.done}, error {req.hasError})"); got(null); yield break; }
            got(req.GetData<uint>().ToArray());
        }

        private static IEnumerator ReadHalfMip(RenderTexture rt, int mip, Action<float[], int, int> got)
        {
            var req = AsyncGPUReadback.Request(rt, mip);
            float t0 = Time.realtimeSinceStartup;
            while (!req.done && Time.realtimeSinceStartup - t0 < 5f) yield return null;
            if (!req.done || req.hasError) { Info($"readback of '{rt.name}' mip {mip} failed (done {req.done}, error {req.hasError})"); got(null, 0, 0); yield break; }
            var raw = req.GetData<ushort>().ToArray();
            got(raw.Select(Mathf.HalfToFloat).ToArray(), req.width, req.height);
        }

        private static Vector3 Unpack111110(uint p) => new Vector3((p & 0x7FF) / 2047f, ((p >> 11) & 0x7FF) / 2047f, ((p >> 22) & 0x3FF) / 1023f) * 2f - Vector3.one;

        /// <summary>Visibility from the final term (no bent normals): the last denoise pass stores visibility x 255.</summary>
        private static float[] Visibility(uint[] final) => final.Select(v => v / 255f).ToArray();

        private static void DumpGrey(float[] v, int w, int h, string name)
        {
            var t = new Texture2D(w, h, TextureFormat.RGBAFloat, false, true);
            t.SetPixels(v.Select(x => new Color(x, x, x, 1f)).ToArray());
            t.Apply(false);
            DumpPng(t, name);
            UnityEngine.Object.Destroy(t);
        }

        private static string Pct(float[] v, params float[] ps)
        {
            if (v == null || v.Length == 0) return "none";
            var s = v.OrderBy(x => x).ToArray();
            return string.Join(" ", ps.Select(p => $"p{p * 100:0}={s[Mathf.Clamp((int)(p * (s.Length - 1)), 0, s.Length - 1)]:0.00}"));
        }

        /// <summary>One camera's chain, read back: the AO image, the depth MIP chain, and the normal orientation.</summary>
        private IEnumerator GtaoRead(Camera cam, string tag, bool judgeAo, bool judgeNormals, Action<bool> ok)
        {
            var g = _gtaos.TryGetValue(cam, out var gg) ? gg : null;
            if (g == null || g.Frames == 0) { Check($"T21 {tag}: the chain ran (recorded on the camera)", false); ok(false); yield break; }
            uint[] fin = null, nd = null, ng = null, ngf = null;
            yield return ReadUint(g.Final, d => fin = d);
            yield return ReadUint(g.NDepth, d => nd = d);
            yield return ReadUint(g.NGbuf, d => ng = d);
            yield return ReadUint(g.NGbufFlip, d => ngf = d);
            float[] mip0 = null, mip4 = null; int m4w = 0, m4h = 0;
            yield return ReadHalfMip(g.Depth, 0, (d, w, h) => mip0 = d);
            yield return ReadHalfMip(g.Depth, 4, (d, w, h) => { mip4 = d; m4w = w; m4h = h; });
            if (fin == null || mip0 == null) { Check($"T21 {tag}: the chain's outputs read back", false); ok(false); yield break; }

            var vis = Visibility(fin);
            DumpGrey(vis.Select(x => Mathf.Clamp01(x)).ToArray(), g.W, g.H, $"t21-ao-{tag}");
            // Sky: the far rows at the top of the view (rows run bottom-up in a Unity render texture on D3D; checked by the normals below).
            float near = mip0.Where(x => x > 0).DefaultIfEmpty(0).Min(), far = mip0.Max();
            var ground = new List<float>();
            var skyVis = new List<float>();
            for (int i = 0; i < vis.Length; i++)
            {
                if (mip0[i] > 0.9f * far) skyVis.Add(vis[i]);
                else ground.Add(vis[i]);
            }
            Info($"T21 {tag}: view depth {near:0.0} to {far:0.0} m; visibility on geometry ({ground.Count} px) {Pct(ground.ToArray(), 0.02f, 0.1f, 0.5f, 0.9f)}; at the far plane ({skyVis.Count} px, sky: its RT2 normal is garbage, so up to 1.5) {Pct(skyVis.ToArray(), 0.1f, 0.5f)}");
            if (ground.Count < 1000) { Info($"T21 {tag}: the depth reads as the far plane (or nothing) almost everywhere: this depth source gives XeGTAO nothing"); if (judgeAo) Check($"T21 {tag}: the depth source gives geometry", false); ok(false); yield break; }
            int mip4Written = mip4 == null ? -1 : mip4.Count(x => x > 0);
            Info($"T21 {tag}: depth mip 4 {m4w}x{m4h}, {mip4Written} of {(mip4?.Length ?? 0)} texels written");
            if (judgeAo) Check($"T21 {tag}: the depth MIP chain is written through five mip UAVs of one texture (mip 4 non-zero)", mip4 != null && mip4Written > 0.9f * mip4.Length, $"{mip4Written} of {mip4?.Length ?? 0}");
            var gs = ground.OrderBy(x => x).ToArray();
            bool sane = gs.Length > 1000 && gs[gs.Length / 2] > 0.55f && gs[gs.Length / 2] < 1.1f && gs[(int)(gs.Length * 0.05f)] < gs[gs.Length / 2] - 0.08f;
            if (judgeAo) Check($"T21 {tag}: XeGTAO gives a plausible AO image on geometry (median between 0.55 and 1.1, the darkest 5% clearly darker)", sane, Pct(gs, 0.05f, 0.5f));

            if (nd != null && ng != null && ngf != null)
            {
                double dot = 0, dotF = 0; int cnt = 0;
                for (int i = 0; i < nd.Length; i++)
                {
                    if (mip0[i] > 0.9f * far || mip0[i] <= 0) continue;
                    var a = Unpack111110(nd[i]); var b = Unpack111110(ng[i]); var c = Unpack111110(ngf[i]);
                    if (a.sqrMagnitude < 0.5f) continue;
                    dot += Vector3.Dot(a.normalized, b.normalized); dotF += Vector3.Dot(a.normalized, c.normalized); cnt++;
                }
                if (cnt > 0) { dot /= cnt; dotF /= cnt; }
                _lastNormalDot = (float)dot; _lastNormalDotFlip = (float)dotF;
                Info($"T21 {tag}: normals from depth against RT2 normals in XeGTAO's view space ({cnt} px): mean dot {dot:0.000} as is, {dotF:0.000} with y flipped");
                if (judgeNormals) Check($"T21 {tag}: one y orientation of the RT2 normals matches XeGTAO's depth normals (mean dot above 0.8)", Math.Max(dot, dotF) > 0.8, $"as is {dot:0.000}, flipped {dotF:0.000}");
            }
            ok(sane);
        }

        private float _lastNormalDot, _lastNormalDotFlip;

        private IEnumerator GtaoOne(Spot village)
        {
            yield return TakeBaseline("village, for T21");
            var cam = ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            if (!cam) { Check("T21: player 1's camera", false); yield break; }
            _gtaoOn = true; _gtaoTarget = 0; _gtaoNormals = true; _gtaoFlip = false; _gtaoDepthSource = 0;
            bool ok = false;
            // 1. Which way up the RT2 normals go (and the AO they give as is, for the record).
            yield return Frames(10);
            yield return GtaoRead(cam, "one camera, ResolvedDepth, normals as is", false, true, r => ok = r);
            _gtaoFlip = _lastNormalDotFlip > _lastNormalDot;
            Info($"T21: using the RT2 normals {(_gtaoFlip ? "with y flipped (Unity's render textures run bottom-up)" : "as is")} from here on");
            // 2. The AO with them.
            yield return Frames(10);
            yield return GtaoRead(cam, "one camera, ResolvedDepth, oriented", true, false, r => ok = r);
            yield return Shot("light-c-t21-frame");
            // 3. The other depth sources, for the record.
            foreach (int src in new[] { 1, 2 })
            {
                _gtaoDepthSource = src;
                yield return Frames(10);
                yield return GtaoRead(cam, $"one camera, depth {(src == 1 ? "Depth" : "_CameraDepthTexture")}", false, false, r => { });
            }
            _gtaoDepthSource = 0;
            // Cost: frames with and without the chain (CPU-bound at 1280x720, so this bounds it, it doesn't measure it).
            yield return Frames(10);
            yield return LightTiming("1 camera, XeGTAO High dispatched");
            _gtaoOn = false; _gtaoNormals = false;
            yield return Frames(5);
            yield return LightTiming("1 camera, XeGTAO off");
            yield return BackToBaseline("T21, one camera");
        }

        private IEnumerator GtaoSplit()
        {
            _gtaoOn = true; _gtaoTarget = -1; _gtaoNormals = true; _gtaoDepthSource = 0;
            yield return Frames(15);
            foreach (var mc in ModCameras.All.ToList())
            {
                var cam = mc.Camera;
                if (!cam) continue;
                Info($"T21 split: camera {mc.LocalPlayerId} pixel rect {cam.pixelRect}, buffers {(_gtaos.TryGetValue(cam, out var g) ? $"{g.W}x{g.H}" : "none")}");
                yield return GtaoRead(cam, $"split camera {mc.LocalPlayerId}", true, true, r => { });
            }
            yield return Shot("light-c-t21-split-frame");
            yield return LightTiming("2 cameras, XeGTAO High on both");
            _gtaoOn = false; _gtaoNormals = false;
            yield return Frames(5);
        }

        // ================================================================== T18

        private IEnumerator SunShare(Action<float[]> asIs, Action<float[]> noSun)
        {
            const float X0 = 0.05f, X1 = 0.95f, Y0 = 0.05f, Y1 = 0.5f;
            yield return FrameGreens(X0, X1, Y0, Y1, asIs);
            _sunScale = 0f;
            yield return Frames(15);
            yield return FrameGreens(X0, X1, Y0, Y1, noSun);
            _sunScale = 1f;
            yield return Frames(15);
        }

        /// <summary>Kept share of the sun per sample, over samples that aren't clipped (as is below 0.97).</summary>
        private static (float median, float high, float low, int n) KeptUnclipped(float[] a, float[] z, float[] s)
        {
            var aa = new List<float>(); var zz = new List<float>(); var ss = new List<float>();
            for (int i = 0; i < a.Length; i++) if (a[i] < 0.97f) { aa.Add(a[i]); zz.Add(z[i]); ss.Add(s[i]); }
            return Kept(aa.ToArray(), zz.ToArray(), ss.ToArray());
        }

        private IEnumerator DeferredSlot(Spot village)
        {
            var mode0 = GraphicsSettings.GetShaderMode(BuiltinShaderType.DeferredShading);
            var custom0 = GraphicsSettings.GetCustomShader(BuiltinShaderType.DeferredShading);
            _restore.Add(() => { GraphicsSettings.SetCustomShader(BuiltinShaderType.DeferredShading, custom0); GraphicsSettings.SetShaderMode(BuiltinShaderType.DeferredShading, mode0); });
            var sun = ModTime.Sun;
            if (!sun) { Check("T18: the sun light exists", false); yield break; }
            yield return TakeBaseline("village, for T18");
            float[] a = null, z = null;
            yield return SunShare(x => a = x, x => z = x);

            // 1. The verbatim copy: accepted, and the frame doesn't change.
            GraphicsSettings.SetCustomShader(BuiltinShaderType.DeferredShading, _dsCopy);
            GraphicsSettings.SetShaderMode(BuiltinShaderType.DeferredShading, BuiltinShaderMode.UseCustom);
            yield return Frames(15);
            Color full = default;
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.05f, 0.95f, 0.05f, 0.95f, c => full = c);
            float[] cp = null;
            yield return FrameGreens(0.05f, 0.95f, 0.05f, 0.5f, x => cp = x);
            yield return Shot("light-c-t18-copy");
            var kc = KeptUnclipped(a, z, cp);
            Info($"T18: a verbatim copy of Internal-DeferredShading from the bundle, now '{GraphicsSettings.GetCustomShader(BuiltinShaderType.DeferredShading)?.name}' ({GraphicsSettings.GetShaderMode(BuiltinShaderType.DeferredShading)}): frame {C(full)} against {C(_base)}; sun kept {KeptText(kc)}");
            Check("T18: the bundle's verbatim copy renders the frame as the built-in one does", Dist(full, _base) < 0.02f && Mathf.Abs(kc.median - 1f) < 0.05f, $"off by {Dist(full, _base):0.000}, sun kept {kc.median:0.00}");

            // 2. The test copy, gate off: unchanged.
            GraphicsSettings.SetCustomShader(BuiltinShaderType.DeferredShading, _dsTest);
            yield return Frames(15);
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.05f, 0.95f, 0.05f, 0.95f, c => full = c);
            Check("T18: the test shader with its gate off renders the frame unchanged", Dist(full, _base) < 0.02f, $"off by {Dist(full, _base):0.000}");

            // 3. Gate on, the sun's direction, ratio 0.5: the sun's share halves.
            _gateOn = true; _gateTarget = -1; _gateRatio = 0.5f; _gateDir = sun.transform.forward;
            yield return Frames(15);
            float[] half = null;
            yield return FrameGreens(0.05f, 0.95f, 0.05f, 0.5f, x => half = x);
            yield return Shot("light-c-t18-sun-half");
            var kh = KeptUnclipped(a, z, half);
            Info($"T18: gate on, ratio 0.5: sun kept {KeptText(kh)}");
            Check("T18: the gated scale halves the deferred sun (kept 0.4 to 0.6)", kh.n > 200 && kh.median > 0.4f && kh.median < 0.6f, KeptText(kh));

            // 4. Gate on, a direction that isn't the sun's, ratio 0: unchanged.
            _gateRatio = 0f; _gateDir = -sun.transform.forward;
            yield return Frames(15);
            float[] wrong = null;
            yield return FrameGreens(0.05f, 0.95f, 0.05f, 0.5f, x => wrong = x);
            var kw = KeptUnclipped(a, z, wrong);
            Check("T18: the direction gate leaves other directional lights alone (ratio 0 on the wrong direction keeps the sun)", Mathf.Abs(kw.median - 1f) < 0.05f, KeptText(kw));

            // 5. Gate on, the sun, ratio 0: the sun's share goes; the moon and points keep theirs (not checked at noon).
            _gateDir = sun.transform.forward;
            yield return Frames(15);
            float[] none = null;
            yield return FrameGreens(0.05f, 0.95f, 0.05f, 0.5f, x => none = x);
            var kn = KeptUnclipped(a, z, none);
            Check("T18: ratio 0 removes the deferred sun", kn.median < 0.08f, KeptText(kn));

            _gateOn = false;
            GraphicsSettings.SetCustomShader(BuiltinShaderType.DeferredShading, custom0);
            GraphicsSettings.SetShaderMode(BuiltinShaderType.DeferredShading, mode0);
            yield return BackToBaseline("T18, put back");
        }

        private IEnumerator DeferredSlotSplit()
        {
            var mode0 = GraphicsSettings.GetShaderMode(BuiltinShaderType.DeferredShading);
            var custom0 = GraphicsSettings.GetCustomShader(BuiltinShaderType.DeferredShading);
            var sun = ModTime.Sun;
            var c0 = ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            var c1 = ModCameras.All.FirstOrDefault(c => c.LocalPlayerId != 0)?.Camera;
            if (!sun || !c0 || !c1) { Check("T18 split: the sun and both cameras", false); yield break; }
            Rect r0v = c0.rect, r1v = c1.rect;   // each camera's own part of the screen
            Color a0 = default, b0 = default, a1 = default, b1 = default;
            yield return FrameRegion(r0v, 0.05f, 0.95f, 0.05f, 0.5f, c => a0 = c);
            yield return FrameRegion(r1v, 0.05f, 0.95f, 0.05f, 0.5f, c => b0 = c);
            GraphicsSettings.SetCustomShader(BuiltinShaderType.DeferredShading, _dsTest);
            GraphicsSettings.SetShaderMode(BuiltinShaderType.DeferredShading, BuiltinShaderMode.UseCustom);
            _gateOn = true; _gateTarget = 0; _gateRatio = 0f; _gateDir = sun.transform.forward;
            yield return Frames(15);
            yield return FrameRegion(r0v, 0.05f, 0.95f, 0.05f, 0.5f, c => a1 = c);
            yield return FrameRegion(r1v, 0.05f, 0.95f, 0.05f, 0.5f, c => b1 = c);
            yield return Shot("light-c-t18-split-gate-p1");
            _gateOn = false;
            GraphicsSettings.SetCustomShader(BuiltinShaderType.DeferredShading, custom0);
            GraphicsSettings.SetShaderMode(BuiltinShaderType.DeferredShading, mode0);
            yield return Frames(15);
            Info($"T18 split: the sun off on camera 0 only: camera 0 {r0v} {C(a0)} -> {C(a1)}, camera 1 {r1v} {C(b0)} -> {C(b1)}");
            Check("T18 split: the per-camera gate darkens camera 0's view only", Rgb4(a0) - Rgb4(a1) > 0.05f && Mathf.Abs(Rgb4(b0) - Rgb4(b1)) < 0.02f, $"camera 0 -{Rgb4(a0) - Rgb4(a1):0.000}, camera 1 {Rgb4(b1) - Rgb4(b0):+0.000;-0.000}");
        }
    }
}
