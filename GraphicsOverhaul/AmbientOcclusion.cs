using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;

namespace GraphicsOverhaul
{
    /// <summary>Game: the game's own ambient occlusion (its option decides whether there is any). The rest: XeGTAO's levels.</summary>
    public enum AoQuality { Game, Low, Medium, High, Ultra }

    /// <summary>
    /// Ambient occlusion (the lighting plan's step 1c): Intel's XeGTAO (MIT, Shaders/XeGTAO-LICENSE.txt) per camera at
    /// BeforeReflections, applied to the ambient light only by the compose pass (Shaders/AoCompose.shader), and to the
    /// reflections through RT0's occlusion. It replaces the game's MSVO, which darkened emission and sunlit faces alike.
    /// Runs where the lighting owns the camera (the ambient is then the lighting's SH, which the compose pass needs to know),
    /// at the lighting's outdoor share: going indoors, it fades out as the game's MSVO fades back in (its intensity, through a
    /// volume weighted by the same share). Elsewhere (indoors, the lighting off, Game chosen) the game's MSVO is untouched. Proven pieces: T1 (RT3 and RT0.a at
    /// BeforeReflections), T21 (the port, ResolvedDepth, the y-flipped RT2 normals), all on 1.2 (strategy.md, run C).
    /// </summary>
    internal sealed class AmbientOcclusionFeature : IDisposable
    {
        // Tunables, from contact sheets.
        public float Radius = 2f;            // metres (XeGTAO's EffectRadius; people are about 1.5 m tall). Run light1c-b: 1 m gave
                                             // contact shadows only, 2 m adds the soft corner and eave shading, 3 m shows grain on open snow
        public float FinalPower = 2.2f;      // XeGTAO's FinalValuePower: the visibility's contrast (it sits inside the gamma encode)
        public float Strength = 1f;          // 0 to 1, a lerp from no occlusion
        public float ForceAo = -1f;          // the self-test's: at 0 or more, the compose pass uses this AO everywhere
        public float Temporal = 0.1f;        // the share of each frame in the temporal accumulation (1: off, the noise then stays still).
                                             // The owner: "the AO we have looks a bit dirty, it's not a smooth texture but it has splotches"
        /// <summary>Step 1g's linear lighting: on the frames the lighting gives it a camera, its compose replaces the gamma
        /// one here, and its encode runs at AfterLighting.</summary>
        public LinearLighting Linear;
        /// <summary>The compose can run (the quality isn't the game's, and the shaders are in the bundle).</summary>
        public bool CanRun => _quality.Value != AoQuality.Game && _sky.GtaoCompute && _sky.ComposeShader;

        private readonly ManualLogSource _log;
        private readonly SkyFeature _sky;
        private readonly LightingFeature _lighting;
        private readonly ConfigEntry<AoQuality> _quality;
        private readonly ModCameraHook _before;
        private readonly ModVolume _noMsvo;
        private readonly PostProcessProfile _noMsvoProfile;
        private Material _compose;
        private bool _warned;

        private sealed class PerCamera
        {
            public Camera Cam;
            public int W, H;
            public CommandBuffer Cb, Encode;
            public RenderTexture Depth, Edges, Ao, AoPong, Spatial, Final;
            public RenderTexture[] Hist = new RenderTexture[2];
            public int HistIdx, Frame;
            public bool HistValid;
            public Matrix4x4 PrevWorldToCam;
            public bool Running;
            public float Share;
        }

        private readonly Dictionary<Camera, PerCamera> _cams = new Dictionary<Camera, PerCamera>();

        private static readonly int IdAo = Shader.PropertyToID("_GOAo"), IdStrength = Shader.PropertyToID("_GOAoStrength"), IdForce = Shader.PropertyToID("_GOAoForce");
        private static readonly int IdG0 = Shader.PropertyToID("_GOGBuf0"), IdG2 = Shader.PropertyToID("_GOGBuf2");
        private static readonly int[] IdSH =
        {
            Shader.PropertyToID("_GOSHAr"), Shader.PropertyToID("_GOSHAg"), Shader.PropertyToID("_GOSHAb"),
            Shader.PropertyToID("_GOSHBr"), Shader.PropertyToID("_GOSHBg"), Shader.PropertyToID("_GOSHBb"), Shader.PropertyToID("_GOSHC"),
        };

        public AmbientOcclusionFeature(BaseUnityPlugin mod, ManualLogSource log, SkyFeature sky, LightingFeature lighting, ConfigEntry<AoQuality> quality)
        {
            _log = log;
            _sky = sky;
            _lighting = lighting;
            _quality = quality;
            // After the lighting's hook (order -10), which sets the SH this pass subtracts.
            _before = ModCameras.OnBeforeRender(mod, "ambient occlusion", Before, -5);
            // The game's MSVO faded out where GTAO runs: intensity 0 at a per-camera weight of the lighting's outdoor share
            // (PPv2 skips AO at intensity 0). Priority 500 (the overhaul's volumes).
            _noMsvoProfile = ScriptableObject.CreateInstance<PostProcessProfile>();
            _noMsvoProfile.hideFlags = HideFlags.HideAndDontSave;
            var ao = _noMsvoProfile.AddSettings<UnityEngine.Rendering.PostProcessing.AmbientOcclusion>();
            ao.intensity.Override(0f);
            _noMsvo = ModPostFx.AddVolume(mod, "no MSVO", 500f, c => _noMsvoProfile);
        }

        /// <summary>For the self-test: whether GTAO ran for this camera on its last frame.</summary>
        public bool RunningOn(Camera c) => c && _cams.TryGetValue(c, out var p) && p.Running;

        /// <summary>For the self-test: the share GTAO ran at on this camera's last frame (the lighting's outdoor share).</summary>
        public float ShareOn(Camera c) => c && _cams.TryGetValue(c, out var p) && p.Running ? p.Share : 0f;

        /// <summary>For the self-test: the camera's final AO term (R8_UINT, visibility x 255), or null.</summary>
        public RenderTexture FinalOf(Camera c) => c && _cams.TryGetValue(c, out var p) ? p.Final : null;

        public void Update()
        {
            // Cameras that went away: release their buffers.
            List<Camera> gone = null;
            foreach (var kv in _cams) if (!kv.Key) (gone ??= new List<Camera>()).Add(kv.Key);
            if (gone != null) foreach (var c in gone) { Release(_cams[c]); _cams.Remove(c); }
        }

        private void Before(ModCamera c)
        {
            var cam = c.Camera;
            if (!cam) return;
            var kernels = _sky.GtaoCompute;
            float share = _lighting != null ? _lighting.OutdoorOf(cam) : 0f;
            bool want = _quality.Value != AoQuality.Game && kernels && _sky.ComposeShader
                        && RenderSettings.ambientMode == AmbientMode.Custom && _sky.LightOwned && cam.allowHDR && share > 0f;
            _noMsvo?.SetWeight(c, want ? share : 0f);
            if (!want)
            {
                if (_cams.TryGetValue(cam, out var off) && off.Running) { off.Cb.Clear(); off.Encode.Clear(); off.Running = false; off.HistValid = false; }
                if (_quality.Value != AoQuality.Game && (!kernels || !_sky.ComposeShader) && !_warned)
                {
                    _warned = true;
                    _log.LogWarning("Ambient occlusion: its shaders aren't in the bundle; the game's stays.");
                }
                return;
            }
            if (!_compose) _compose = new Material(_sky.ComposeShader) { hideFlags = HideFlags.HideAndDontSave, name = "GraphicsOverhaul AO compose" };
            var p = For(cam);
            p.Share = share;
            Record(p, cam, kernels);
            p.Running = true;
        }

        /// <summary>Puts this camera's buffers after any added since: the wetness and the snow change the G-buffer the compose
        /// reads, and the wet reflections add to the linear light before the encode.</summary>
        public void MoveAfter(Camera cam)
        {
            if (!cam || !_cams.TryGetValue(cam, out var p)) return;
            cam.RemoveCommandBuffer(CameraEvent.BeforeReflections, p.Cb);
            cam.AddCommandBuffer(CameraEvent.BeforeReflections, p.Cb);
            cam.RemoveCommandBuffer(CameraEvent.AfterLighting, p.Encode);
            cam.AddCommandBuffer(CameraEvent.AfterLighting, p.Encode);
        }

        /// <summary>Puts this camera's linear encode after any AfterLighting buffer added since (the screen-space GI adds
        /// linear light into the light buffer there, so it has to run before the encode turns it to gamma).</summary>
        public void MoveEncodeLast(Camera cam)
        {
            if (!cam || !_cams.TryGetValue(cam, out var p)) return;
            cam.RemoveCommandBuffer(CameraEvent.AfterLighting, p.Encode);
            cam.AddCommandBuffer(CameraEvent.AfterLighting, p.Encode);
        }

        private PerCamera For(Camera cam)
        {
            int w = cam.pixelWidth, h = cam.pixelHeight;
            if (_cams.TryGetValue(cam, out var p) && p.W == w && p.H == h) return p;
            if (p != null) Release(p);
            p = new PerCamera { Cam = cam, W = w, H = h, Cb = new CommandBuffer { name = "GraphicsOverhaul GTAO" }, Encode = new CommandBuffer { name = "GraphicsOverhaul linear encode" } };
            p.Depth = Uav(w, h, GraphicsFormat.R16_SFloat, "GO gtao depth", 5);
            p.Edges = Uav(w, h, GraphicsFormat.R8_UNorm, "GO gtao edges");
            p.Ao = Uav(w, h, GraphicsFormat.R8_UInt, "GO gtao term");
            p.AoPong = Uav(w, h, GraphicsFormat.R8_UInt, "GO gtao term pong");
            p.Final = Uav(w, h, GraphicsFormat.R8_UInt, "GO gtao final");
            p.Spatial = Uav(w, h, GraphicsFormat.R8_UInt, "GO gtao spatial");
            p.Hist[0] = Uav(w, h, GraphicsFormat.R16G16_SFloat, "GO gtao history 0");
            p.Hist[1] = Uav(w, h, GraphicsFormat.R16G16_SFloat, "GO gtao history 1");
            cam.AddCommandBuffer(CameraEvent.BeforeReflections, p.Cb);
            cam.AddCommandBuffer(CameraEvent.AfterLighting, p.Encode);
            _cams[cam] = p;
            return p;
        }

        private static RenderTexture Uav(int w, int h, GraphicsFormat f, string name, int mips = 1)
        {
            var d = new RenderTextureDescriptor(w, h, f, 0)
            {
                enableRandomWrite = true, msaaSamples = 1, useMipMap = mips > 1, autoGenerateMips = false, mipCount = mips,
            };
            var rt = new RenderTexture(d) { name = name, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
            rt.Create();
            return rt;
        }

        private void Record(PerCamera p, Camera cam, ComputeShader cs)
        {
            var cb = p.Cb;
            cb.Clear();
            int w = p.W, h = p.H;

            // XeGTAO's constants from the camera (r5-xegtao.md: reversed Z needs no shader change, only these).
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
            cb.SetComputeFloatParam(cs, "_GTAOEffectRadius", Radius);
            cb.SetComputeFloatParam(cs, "_GTAOEffectFalloffRange", 0.615f);
            cb.SetComputeFloatParam(cs, "_GTAORadiusMultiplier", 1.457f);
            cb.SetComputeFloatParam(cs, "_GTAOFinalValuePower", FinalPower);
            cb.SetComputeFloatParam(cs, "_GTAODenoiseBlurBeta", 1.2f);
            cb.SetComputeFloatParam(cs, "_GTAOSampleDistributionPower", 2f);
            cb.SetComputeFloatParam(cs, "_GTAOThinOccluderCompensation", 0f);
            cb.SetComputeFloatParam(cs, "_GTAODepthMIPSamplingOffset", 3.3f);
            bool temporal = Temporal < 0.999f;
            cb.SetComputeIntParam(cs, "_GTAONoiseIndex", temporal ? p.Frame++ % 64 : 0);
            // RT2's world normals into XeGTAO's view space, y flipped (T21: the mean dot with the depth normals 0.948 flipped).
            cb.SetComputeMatrixParam(cs, "_GTAOWorldToView", Matrix4x4.Scale(new Vector3(1, -1, -1)) * cam.worldToCameraMatrix);

            // Prefilter: the depth's 5 mips in one dispatch (ResolvedDepth: Depth and _CameraDepthTexture read nothing here, T21).
            int kPre = cs.FindKernel("CSPrefilterDepths16x16");
            cb.SetComputeTextureParam(cs, kPre, "g_srcRawDepth", BuiltinRenderTextureType.ResolvedDepth);
            for (int m = 0; m < 5; m++) cb.SetComputeTextureParam(cs, kPre, "g_outWorkingDepthMIP" + m, p.Depth, m);
            cb.DispatchCompute(cs, kPre, (w + 15) / 16, (h + 15) / 16, 1);

            var q = _quality.Value;
            int kMain = cs.FindKernel(q == AoQuality.Low ? "CSGTAOLow" : q == AoQuality.Medium ? "CSGTAOMedium" : q == AoQuality.High ? "CSGTAOHigh" : "CSGTAOUltra");
            cb.SetComputeTextureParam(cs, kMain, "g_srcWorkingDepth", p.Depth);
            cb.SetComputeTextureParam(cs, kMain, "g_srcNormalmap", BuiltinRenderTextureType.GBuffer2);
            cb.SetComputeTextureParam(cs, kMain, "g_outWorkingAOTerm", p.Ao);
            cb.SetComputeTextureParam(cs, kMain, "g_outWorkingEdges", p.Edges);
            cb.DispatchCompute(cs, kMain, (w + 7) / 8, (h + 7) / 8, 1);

            // Denoise: 2 passes on Low and Medium, 3 on High and Ultra (the last one undoes the working term's scale). XeGTAO's
            // default of 1 leans on TAA, which the game doesn't have: with 1, Low was grainy on walls (run light1c-a).
            int kDen = cs.FindKernel("CSDenoisePass"), kLast = cs.FindKernel("CSDenoiseLastPass");
            int passes = q >= AoQuality.High ? 3 : 2;
            var src = p.Ao;
            for (int i = 0; i < passes - 1; i++)
            {
                var dst = src == p.Ao ? p.AoPong : p.Ao;
                cb.SetComputeTextureParam(cs, kDen, "g_srcWorkingAOTerm", src);
                cb.SetComputeTextureParam(cs, kDen, "g_srcWorkingEdges", p.Edges);
                cb.SetComputeTextureParam(cs, kDen, "g_outFinalAOTerm", dst);
                cb.DispatchCompute(cs, kDen, (w + 15) / 16, (h + 7) / 8, 1);
                src = dst;
            }
            cb.SetComputeTextureParam(cs, kLast, "g_srcWorkingAOTerm", src);
            cb.SetComputeTextureParam(cs, kLast, "g_srcWorkingEdges", p.Edges);
            cb.SetComputeTextureParam(cs, kLast, "g_outFinalAOTerm", temporal ? p.Spatial : p.Final);
            cb.DispatchCompute(cs, kLast, (w + 15) / 16, (h + 7) / 8, 1);

            // Temporal: this frame's view position into the last frame's (XeGTAO view: x right, y as the rows run, z forward;
            // Unity's camera space has z backward and y up, hence the flips on both sides).
            var w2c = cam.worldToCameraMatrix;
            if (temporal)
            {
                var flip = Matrix4x4.Scale(new Vector3(1, -1, -1));
                var reproj = flip * p.PrevWorldToCam * cam.cameraToWorldMatrix * flip;
                int kT = cs.FindKernel("CSTemporal");
                var src0 = p.Hist[p.HistIdx]; var dst0 = p.Hist[1 - p.HistIdx];
                cb.SetComputeMatrixParam(cs, "_GTAOReproj", reproj);
                cb.SetComputeFloatParam(cs, "_GTAOTemporalBlend", Mathf.Clamp(Temporal, 0.02f, 1f));
                cb.SetComputeIntParam(cs, "_GTAOHistoryValid", p.HistValid ? 1 : 0);
                cb.SetComputeTextureParam(cs, kT, "g_srcWorkingDepth", p.Depth);
                cb.SetComputeTextureParam(cs, kT, "g_srcSpatialAO", p.Spatial);
                cb.SetComputeTextureParam(cs, kT, "g_srcHistory", src0);
                cb.SetComputeTextureParam(cs, kT, "g_outHistory", dst0);
                cb.SetComputeTextureParam(cs, kT, "g_outTemporalAO", p.Final);
                cb.DispatchCompute(cs, kT, (w + 7) / 8, (h + 7) / 8, 1);
                p.HistIdx = 1 - p.HistIdx;
                p.HistValid = true;
            }
            else p.HistValid = false;
            p.PrevWorldToCam = w2c;

            // The compose pass: the SH this camera's G-buffer pass saw (the lighting's, set by its hook just before this one).
            var sh = RenderSettings.ambientProbe;
            for (int c = 0; c < 3; c++)
            {
                cb.SetGlobalVector(IdSH[c], new Vector4(sh[c, 3], sh[c, 1], sh[c, 2], sh[c, 0] - sh[c, 6]));
                cb.SetGlobalVector(IdSH[3 + c], new Vector4(sh[c, 4], sh[c, 5], sh[c, 6] * 3f, sh[c, 7]));
            }
            cb.SetGlobalVector(IdSH[6], new Vector4(sh[0, 8], sh[1, 8], sh[2, 8], 1f));
            cb.SetGlobalTexture(IdAo, p.Final);
            cb.SetGlobalFloat(IdStrength, Mathf.Clamp01(Strength) * p.Share);
            cb.SetGlobalFloat(IdForce, ForceAo);
            cb.SetGlobalTexture(IdG0, BuiltinRenderTextureType.GBuffer0);
            cb.SetGlobalTexture(IdG2, BuiltinRenderTextureType.GBuffer2);
            bool linear = Linear != null && _lighting != null && _lighting.LinearOn(cam);
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            if (linear) Linear.RecordCompose(cb);   // the AO goes on the linear ambient there
            else cb.DrawProcedural(Matrix4x4.identity, _compose, 0, MeshTopology.Triangles, 3);
            if (linear) Linear.RecordEncode(p.Encode);
            else p.Encode.Clear();
            cb.SetRenderTarget(BuiltinRenderTextureType.GBuffer0);
            cb.DrawProcedural(Matrix4x4.identity, _compose, 1, MeshTopology.Triangles, 3);
            // Leave the camera target bound, as Unity left it: the reflections and the lights draw right after this event.
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
        }

        private static void Release(PerCamera p)
        {
            if (p.Cam && p.Cb != null) p.Cam.RemoveCommandBuffer(CameraEvent.BeforeReflections, p.Cb);
            if (p.Cam && p.Encode != null) p.Cam.RemoveCommandBuffer(CameraEvent.AfterLighting, p.Encode);
            p.Cb?.Release();
            p.Encode?.Release();
            foreach (var rt in new[] { p.Depth, p.Edges, p.Ao, p.AoPong, p.Spatial, p.Final, p.Hist[0], p.Hist[1] })
                if (rt) { rt.Release(); UnityEngine.Object.Destroy(rt); }
        }

        public void Dispose()
        {
            _before?.Dispose();
            _noMsvo?.Dispose();
            foreach (var p in _cams.Values) Release(p);
            _cams.Clear();
            if (_compose) UnityEngine.Object.Destroy(_compose);
            if (_noMsvoProfile) UnityEngine.Object.Destroy(_noMsvoProfile);
        }
    }
}
