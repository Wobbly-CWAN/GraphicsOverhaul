using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GraphicsOverhaul
{
    /// <summary>Off, or the screen-space GI's levels (working resolution, slices x steps): see SsgiFeature.</summary>
    public enum SsgiQuality { Off, Low, Medium, High, Ultra }

    /// <summary>
    /// Screen-space GI (the lighting plan's 4.8): one diffuse bounce of what's on screen, so a sunlit wall lights the shaded
    /// street in front of it, and at night lamps and lit windows light the walls and ground round them. The visibility bitmask
    /// method (Therrien et al. 2023), in Shaders/Ssgi.compute and Shaders/Ssgi.shader; the frame's order is there.
    /// Where it runs: the cameras the linear lighting runs on this frame (outdoors, the AO's compose running, HDR), since it
    /// adds linear light into the light buffer at AfterLighting before the linear encode, and reads last frame's light from
    /// the same place. Elsewhere it stands down and its history is dropped.
    /// Not double counting the sky: the SH ambient already lights every surface, scaled by the AO's visibility. The bounce
    /// adds light only from the bitmask's covered sectors (directions where a surface within reach stands in front of the
    /// sky), over the AO's own reach and with the AO's cosine weighting (XeGTAO's arc integral), so it gives back from nearby
    /// surfaces about what the AO took from the sky (less behind thin things: the AO counts everything behind a horizon). Open
    /// sectors add nothing; the far field stays the ambient's (its SH carries the ground's bounce from below).
    /// The feedback: the captured light includes the bounce, so it builds up over frames into multiple bounces. Each bounce
    /// is under albedo x the covered share (well under 1), so it converges; the captured luminance is clamped as well.
    /// </summary>
    internal sealed class SsgiFeature : IDisposable
    {
        // Tunables. The defaults are Community Shaders' numbers where they carry over (16 frames, a 0.1 rejection), the reach
        // the AO's, the thickness half a metre (the game's props and walls are chunky).
        public float Intensity = 1f;        // the bounce x this (1: as computed)
        public int Debug = 0;               // the self-test's: 0 the bounce, 1 what it adds only, 2 the sky it takes out only (negated)
        public float Radius = 8f;           // metres: the GI's reach, at least the AO's (its Radius x XeGTAO's 1.457; below 0 the
                                            // AO's). Past the AO's reach the bounce replaces the ambient's sky in the covered
                                            // sectors instead of adding to it (Ssgi.compute), so the two can differ
        public float Thickness = 0.5f;      // metres behind every surface on screen, for what's hidden behind it
        public float MaxRadiance = 8f;      // the captured light's luminance at most this (a white card at noon is about 2.7)
        public int MaxFrames = 16;          // the history's length

        private readonly ManualLogSource _log;
        private readonly SkyFeature _sky;
        private readonly LightingFeature _lighting;
        private readonly AmbientOcclusionFeature _ao;
        private readonly ConfigEntry<SsgiQuality> _quality;
        private readonly ModCameraHook _before;
        private Material _mat;
        private bool _warned;

        /// <summary>Per level: camera pixels per working texel, slices, steps per side, and the reach's cap on screen as a
        /// share of the camera's height (near the camera the reach would span the screen and thrash the cache).</summary>
        private static readonly (int Scale, int Slices, int Steps, float MaxScreen)[] Levels =
        {
            (2, 0, 0, 0f),          // Off (unused)
            (2, 2, 4, 0.3f),        // Low: 16 samples a texel at half resolution, a quarter of Medium's (grainier, leans on the
                                    // history); for cards between. The Low preset keeps it Off (the GTX 1050 Ti's budget)
            (2, 4, 8, 0.4f),        // Medium: Community Shaders' default, 64 samples
            (2, 6, 10, 0.5f),       // High: 120 samples
            (1, 4, 8, 0.5f),        // Ultra: Medium's at full resolution (four times the texels)
        };

        private sealed class PerCamera
        {
            public Camera Cam;
            public int W, H, Scale, WW, WH;
            public CommandBuffer Cb;
            public RenderTexture[] Prep = new RenderTexture[2];
            public RenderTexture[] Hist = new RenderTexture[2];
            public RenderTexture[] HistB = new RenderTexture[2];   // the covered share past the AO's reach, its history
            public RenderTexture Gi, GiB, Radiance;
            public int PrepIdx, HistIdx, Frame, LastFrame = -10;
            public bool HistValid, RadValid, Running;
            public Matrix4x4 PrevWorldToCam;
        }

        private readonly Dictionary<Camera, PerCamera> _cams = new Dictionary<Camera, PerCamera>();

        private static readonly int IdDepth = Shader.PropertyToID("_GOSsgiDepth"), IdSizes = Shader.PropertyToID("_GOSsgiSizes"),
            IdParams = Shader.PropertyToID("_GOSsgiParams"), IdDebug = Shader.PropertyToID("_GOSsgiDebug"), IdUnpack = Shader.PropertyToID("_GOSsgiUnpack"),
            IdGi = Shader.PropertyToID("_GOSsgiGI"), IdGiB = Shader.PropertyToID("_GOSsgiGIB"), IdPrep = Shader.PropertyToID("_GOSsgiPrep"), IdW2V = Shader.PropertyToID("_GOSsgiWorldToView"),
            IdG0 = Shader.PropertyToID("_GOSsgiG0"), IdG1 = Shader.PropertyToID("_GOSsgiG1"), IdG2 = Shader.PropertyToID("_GOSsgiG2"),
            IdSrc = Shader.PropertyToID("_GOSsgiSrc"), IdTmp = Shader.PropertyToID("_GOSsgiTmp");

        public SsgiFeature(BaseUnityPlugin mod, ManualLogSource log, SkyFeature sky, LightingFeature lighting, AmbientOcclusionFeature ao, ConfigEntry<SsgiQuality> quality)
        {
            _log = log;
            _sky = sky;
            _lighting = lighting;
            _ao = ao;
            _quality = quality;
            // After the lighting's hook (-10, which decides the linear path) and the AO's (-5, which records the compose and
            // the encode this adds ahead of).
            _before = ModCameras.OnBeforeRender(mod, "screen-space GI", Before, -4);
        }

        /// <summary>For the self-test: whether it ran for this camera on its last frame.</summary>
        public bool RunningOn(Camera c) => c && _cams.TryGetValue(c, out var p) && p.Running;

        /// <summary>For the self-test: the camera's accumulated term (working size, RGBA half: the cosine-weighted radiance
        /// from covered directions, frames accumulated), or null.</summary>
        public RenderTexture ResultOf(Camera c) => c && _cams.TryGetValue(c, out var p) ? p.Hist[p.HistIdx] : null;   // Record flips the index after writing

        public void Update()
        {
            // Cameras that went away, and every buffer once the setting is off.
            List<Camera> gone = null;
            bool off = _quality.Value == SsgiQuality.Off;
            foreach (var kv in _cams) if (!kv.Key || off) (gone ??= new List<Camera>()).Add(kv.Key);
            if (gone != null) foreach (var c in gone) { Release(_cams[c]); _cams.Remove(c); }
        }

        private void Before(ModCamera c)
        {
            var cam = c.Camera;
            if (!cam) return;
            var q = _quality.Value;
            if (q == SsgiQuality.Off) return;
            var cs = _sky.SsgiCompute;
            bool ready = cs && _sky.SsgiShader && _sky.SsgiShader.isSupported;
            float share = _lighting != null ? _lighting.OutdoorOf(cam) : 0f;
            bool want = ready && _lighting != null && _lighting.LinearOn(cam) && !_lighting.LinearIdentity && _ao != null && _ao.RunningOn(cam)
                        && _sky.LightOwned && RenderSettings.ambientMode == AmbientMode.Custom && cam.allowHDR && share > 0f;
            if (!want)
            {
                if (_cams.TryGetValue(cam, out var idle) && idle.Running) { idle.Cb.Clear(); idle.Running = false; idle.HistValid = false; idle.RadValid = false; }
                if (!ready && !_warned)
                {
                    _warned = true;
                    _log.LogWarning("Screen-space GI: its shaders aren't in the bundle; it stays off.");
                }
                return;
            }
            if (!_mat) _mat = new Material(_sky.SsgiShader) { hideFlags = HideFlags.HideAndDontSave, name = "GraphicsOverhaul SSGI" };
            var lv = Levels[(int)q];
            var p = For(cam, lv.Scale);
            // A gap (it stood down, or the camera skipped frames): last frame's light and history are another view's.
            if (p.LastFrame != Time.frameCount - 1) { p.HistValid = false; p.RadValid = false; }
            Record(p, cam, cs, lv.Slices, lv.Steps, lv.MaxScreen, share);
            p.LastFrame = Time.frameCount;
            p.Running = true;
        }

        private PerCamera For(Camera cam, int scale)
        {
            int w = cam.pixelWidth, h = cam.pixelHeight;
            if (_cams.TryGetValue(cam, out var p) && p.W == w && p.H == h && p.Scale == scale) return p;
            if (p != null) Release(p);
            int ww = (w + scale - 1) / scale, wh = (h + scale - 1) / scale;
            p = new PerCamera { Cam = cam, W = w, H = h, Scale = scale, WW = ww, WH = wh, Cb = new CommandBuffer { name = "GraphicsOverhaul SSGI" } };
            p.Prep[0] = Uav(ww, wh, GraphicsFormat.R16G16B16A16_SFloat, "GO ssgi prep 0");
            p.Prep[1] = Uav(ww, wh, GraphicsFormat.R16G16B16A16_SFloat, "GO ssgi prep 1");
            p.Gi = Uav(ww, wh, GraphicsFormat.R16G16B16A16_SFloat, "GO ssgi term");
            p.Hist[0] = Uav(ww, wh, GraphicsFormat.R16G16B16A16_SFloat, "GO ssgi history 0");
            p.Hist[1] = Uav(ww, wh, GraphicsFormat.R16G16B16A16_SFloat, "GO ssgi history 1");
            p.GiB = Uav(ww, wh, GraphicsFormat.R16G16B16A16_SFloat, "GO ssgi covered");
            p.HistB[0] = Uav(ww, wh, GraphicsFormat.R16G16B16A16_SFloat, "GO ssgi covered history 0");
            p.HistB[1] = Uav(ww, wh, GraphicsFormat.R16G16B16A16_SFloat, "GO ssgi covered history 1");
            // Last frame's light: drawn into (not a UAV), sampled bilinear; alpha carries the geometry's share of each block.
            p.Radiance = new RenderTexture(ww, wh, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
                { name = "GO ssgi radiance", filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
            p.Radiance.Create();
            PassOrder.Place(cam, CameraEvent.AfterLighting, p.Cb, PassOrder.Rank.Ssgi);
            _cams[cam] = p;
            return p;
        }

        private static RenderTexture Uav(int w, int h, GraphicsFormat f, string name)
        {
            var d = new RenderTextureDescriptor(w, h, f, 0) { enableRandomWrite = true, msaaSamples = 1, useMipMap = false, autoGenerateMips = false };
            var rt = new RenderTexture(d) { name = name, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
            rt.Create();
            return rt;
        }

        private void Record(PerCamera p, Camera cam, ComputeShader cs, int slices, int steps, float maxScreen, float share)
        {
            var cb = p.Cb;
            cb.Clear();
            int w = p.W, h = p.H, ww = p.WW, wh = p.WH;

            // The AO's constants (AmbientOcclusion.Record): XeGTAO's view space, x right, y as the rows run, z forward.
            var P = cam.projectionMatrix;
            float tanX = 1f / P.m00, tanY = 1f / P.m11;
            float n = cam.nearClipPlane, f = cam.farClipPlane;
            var unpack = SystemInfo.usesReversedZBuffer ? new Vector4(-n * f / (f - n), -n / (f - n)) : new Vector4(n * f / (f - n), f / (f - n));
            var mul = new Vector4(tanX * 2f, tanY * -2f);
            var flip = Matrix4x4.Scale(new Vector3(1, -1, -1));
            var w2c = cam.worldToCameraMatrix;
            var w2v = flip * w2c;
            var reproj = flip * p.PrevWorldToCam * cam.cameraToWorldMatrix * flip;

            float aoRadius = _ao.Radius * 1.457f;                      // XeGTAO's EffectRadius x RadiusMultiplier
            float radius = Radius > 0f ? Mathf.Max(Radius, aoRadius) : aoRadius;
            const float falloffRange = 0.615f;                         // XeGTAO's, as the AO sets it
            float falloffFrom = radius * (1f - falloffRange);
            float aoFalloffFrom = aoRadius * (1f - falloffRange);
            cb.SetComputeIntParams(cs, "_SsgiFullSize", w, h);
            cb.SetComputeIntParams(cs, "_SsgiSize", ww, wh);
            cb.SetComputeIntParam(cs, "_SsgiScale", p.Scale);
            cb.SetComputeVectorParam(cs, "_SsgiFullPixelSize", new Vector4(1f / w, 1f / h));
            cb.SetComputeVectorParam(cs, "_SsgiDepthUnpack", unpack);
            cb.SetComputeVectorParam(cs, "_SsgiNDCToViewMul", mul);
            cb.SetComputeVectorParam(cs, "_SsgiNDCToViewAdd", new Vector4(-tanX, tanY));
            cb.SetComputeMatrixParam(cs, "_SsgiWorldToView", w2v);
            cb.SetComputeMatrixParam(cs, "_SsgiReproj", reproj);
            cb.SetComputeFloatParam(cs, "_SsgiRadius", radius);
            // The near field sampled as densely as at the AO's reach: the first gap is radius / steps^power, so the power grows
            // by log(radius / aoRadius) / log(steps) (ssgi-e: at power 2 the 8 m reach found less light next to lit edges than
            // the AO's 2.9 m, the same steps spread over 2.8 times the distance). The far gaps widen; the history averages them.
            float power = 2f + Mathf.Log(Mathf.Max(1f, radius / Mathf.Max(0.01f, aoRadius))) / Mathf.Log(Mathf.Max(2, steps));
            cb.SetComputeFloatParam(cs, "_SsgiPower", power);
            cb.SetComputeFloatParam(cs, "_SsgiFalloffMul", -1f / (falloffRange * radius));
            cb.SetComputeFloatParam(cs, "_SsgiFalloffAdd", falloffFrom / (falloffRange * radius) + 1f);
            cb.SetComputeFloatParam(cs, "_SsgiAoFalloffMul", -1f / (falloffRange * aoRadius));
            cb.SetComputeFloatParam(cs, "_SsgiAoFalloffAdd", aoFalloffFrom / (falloffRange * aoRadius) + 1f);
            cb.SetComputeMatrixParam(cs, "_SsgiViewToWorld", cam.cameraToWorldMatrix * flip);   // directions only (w 0)
            cb.SetComputeFloatParam(cs, "_SsgiThickness", Mathf.Max(0.01f, Thickness));
            cb.SetComputeFloatParam(cs, "_SsgiMaxTexels", Mathf.Max(4f, maxScreen * wh));
            cb.SetComputeIntParam(cs, "_SsgiSlices", slices);
            cb.SetComputeIntParam(cs, "_SsgiSteps", steps);
            cb.SetComputeIntParam(cs, "_SsgiNoiseIndex", p.Frame++ % 64);
            cb.SetComputeIntParam(cs, "_SsgiRadianceValid", p.RadValid ? 1 : 0);
            cb.SetComputeIntParam(cs, "_SsgiHistoryValid", p.HistValid ? 1 : 0);
            cb.SetComputeFloatParam(cs, "_SsgiMaxFrames", Mathf.Clamp(MaxFrames, 1, 64));
            cb.SetComputeFloatParam(cs, "_SsgiMaxValue", Mathf.Max(0.01f, MaxRadiance));

            int gx = (ww + 7) / 8, gy = (wh + 7) / 8;
            var prep = p.Prep[p.PrepIdx];
            var prevPrep = p.Prep[1 - p.PrepIdx];
            var histSrc = p.Hist[p.HistIdx];
            var histDst = p.Hist[1 - p.HistIdx];
            var histBSrc = p.HistB[p.HistIdx];
            var histBDst = p.HistB[1 - p.HistIdx];

            int kPrep = cs.FindKernel("CSPrepare");
            cb.SetComputeTextureParam(cs, kPrep, "g_srcDepth", BuiltinRenderTextureType.ResolvedDepth);
            cb.SetComputeTextureParam(cs, kPrep, "g_srcNormals", BuiltinRenderTextureType.GBuffer2);
            cb.SetComputeTextureParam(cs, kPrep, "g_outPrep", prep);
            cb.DispatchCompute(cs, kPrep, gx, gy, 1);

            int kGi = cs.FindKernel("CSGI");
            cb.SetComputeTextureParam(cs, kGi, "g_srcPrep", prep);
            cb.SetComputeTextureParam(cs, kGi, "g_srcRadiance", p.Radiance);
            cb.SetComputeTextureParam(cs, kGi, "g_outGI", p.Gi);
            cb.SetComputeTextureParam(cs, kGi, "g_outGIB", p.GiB);
            cb.DispatchCompute(cs, kGi, gx, gy, 1);

            int kT = cs.FindKernel("CSTemporal");
            cb.SetComputeTextureParam(cs, kT, "g_srcPrep", prep);
            cb.SetComputeTextureParam(cs, kT, "g_srcGI", p.Gi);
            cb.SetComputeTextureParam(cs, kT, "g_srcGIB", p.GiB);
            cb.SetComputeTextureParam(cs, kT, "g_srcHistoryB", histBSrc);
            cb.SetComputeTextureParam(cs, kT, "g_outHistoryB", histBDst);
            cb.SetComputeTextureParam(cs, kT, "g_srcPrevPrep", prevPrep);
            cb.SetComputeTextureParam(cs, kT, "g_srcHistory", histSrc);
            cb.SetComputeTextureParam(cs, kT, "g_outHistory", histDst);
            cb.DispatchCompute(cs, kT, gx, gy, 1);

            // The bounce into the light buffer (pass 0). The AO's term and knobs (_GOAo, _GOAoStrength, _GOAoForce) are still
            // the globals its buffer set at BeforeReflections this frame.
            cb.SetGlobalTexture(IdDepth, BuiltinRenderTextureType.ResolvedDepth);
            cb.SetGlobalVector(IdSizes, new Vector4(w, h, ww, wh));
            cb.SetGlobalVector(IdParams, new Vector4(Mathf.Max(0f, Intensity) * Mathf.Clamp01(share), _lighting.WhiteLimit, p.Scale, Mathf.Max(0.01f, MaxRadiance)));
            cb.SetGlobalVector(IdUnpack, unpack);
            cb.SetGlobalFloat(IdDebug, Debug);
            cb.SetGlobalTexture(IdGi, histDst);
            cb.SetGlobalTexture(IdGiB, histBDst);
            cb.SetGlobalTexture(IdPrep, prep);
            cb.SetGlobalTexture(IdG0, BuiltinRenderTextureType.GBuffer0);
            cb.SetGlobalTexture(IdG1, BuiltinRenderTextureType.GBuffer1);
            cb.SetGlobalTexture(IdG2, BuiltinRenderTextureType.GBuffer2);
            cb.SetGlobalMatrix(IdW2V, w2v);
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);
            cb.DrawProcedural(Matrix4x4.identity, _mat, 0, MeshTopology.Triangles, 3);

            // This frame's light, bounce included, for the next frame (pass 1): a copy first (a target can't be read while
            // drawn into), then averaged down to the working size.
            cb.GetTemporaryRT(IdTmp, -1, -1, 0, FilterMode.Point, RenderTextureFormat.ARGBHalf);
            cb.Blit(BuiltinRenderTextureType.CameraTarget, IdTmp);
            cb.SetGlobalTexture(IdSrc, IdTmp);
            cb.SetRenderTarget(p.Radiance);
            cb.DrawProcedural(Matrix4x4.identity, _mat, 1, MeshTopology.Triangles, 3);
            cb.ReleaseTemporaryRT(IdTmp);
            // The camera target bound again, as the encode and the rest of the frame expect.
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);

            p.PrepIdx = 1 - p.PrepIdx;
            p.HistIdx = 1 - p.HistIdx;
            p.HistValid = true;
            p.RadValid = true;
            p.PrevWorldToCam = w2c;
        }

        private static void Release(PerCamera p)
        {
            PassOrder.Remove(p.Cam, CameraEvent.AfterLighting, p.Cb);
            p.Cb?.Release();
            foreach (var rt in new[] { p.Prep[0], p.Prep[1], p.Gi, p.Hist[0], p.Hist[1], p.GiB, p.HistB[0], p.HistB[1], p.Radiance })
                if (rt) { rt.Release(); UnityEngine.Object.Destroy(rt); }
        }

        public void Dispose()
        {
            _before?.Dispose();
            foreach (var p in _cams.Values) Release(p);
            _cams.Clear();
            if (_mat) UnityEngine.Object.Destroy(_mat);
        }
    }
}
