// Graphics Overhaul: the exposure meter (lighting step 1g, option B step 4), measure-only: it reads each camera's frame and
// reports the scene's log-average luminance; nothing uses it yet. Once checked, the exposure follows it (with a cap that
// keeps sunlit white under the tail's knee, and lamps and emission riding the exposure: strategy.md).
// Per camera where the linear path runs: at AfterSkybox (the deferred surfaces encoded, the sky and clouds drawn; forward
// objects and the water not yet), Meter.shader undoes the screen's mapping and divides by the exposure that frame was drawn
// with, into a 256 x 128 float target; its mips average it, and the last one (1 x 1) is read back a few frames later. The
// reading carries the frame and the exposures it was taken with, so a late readback is never divided by a newer exposure.
// Indoors (no linear path) a camera keeps its last reading. The clouds composite at AfterSkybox too: the meter is kept last there.
using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Logging;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaul
{
    internal sealed class ExposureMeter : IDisposable
    {
        public struct Reading
        {
            public int Frame;                 // the frame it was drawn in
            public float LogAll, LogGeo, LogSky, Coverage;   // natural-log averages of the scene's luminance; the share of geometry
            public float KSurf, KSky;         // the exposures that frame was drawn with
            public bool Valid => Frame > 0;
            public float All => Mathf.Exp(LogAll);
            public float Geo => Coverage > 0f ? Mathf.Exp(LogGeo) : float.NaN;
            public float Sky => Coverage < 1f ? Mathf.Exp(LogSky) : float.NaN;
            public override string ToString() => Valid
                ? $"frame {Frame}: all {All:0.####}, surfaces {Geo:0.####} ({Coverage:P0} of the view), sky {Sky:0.####}; drawn at exposure {KSurf:0.###} (surfaces), {KSky:0.###} (sky)"
                : "no reading yet";
        }

        private sealed class View
        {
            public Camera Cam;
            public CommandBuffer Cb;
            public RenderTexture Rt;
            public bool Added;
            public Reading Last;
            public int Pending;
        }

        private const int W = 256, H = 128;
        private static readonly int IdDepth = Shader.PropertyToID("_GOMeterDepth"), IdK = Shader.PropertyToID("_GOMeterK"),
            IdOut = Shader.PropertyToID("_GOMeterOut");

        private readonly ManualLogSource _log;
        private readonly SkyFeature _sky;
        private readonly LightingFeature _lighting;
        private readonly Dictionary<Camera, View> _views = new Dictionary<Camera, View>();
        private readonly ModCameraHook _before;
        private Material _mat;
        private bool _warned;
        public bool Enabled = true;   // the self-test's: off, to check the frame is the same without it

        public ExposureMeter(BaseUnityPlugin mod, ManualLogSource log, SkyFeature sky, LightingFeature lighting)
        {
            _log = log;
            _sky = sky;
            _lighting = lighting;
            _before = ModCameras.OnBeforeRender(mod, "exposure meter", Before, 10);   // after the lighting (-10) and the clouds (0)
            ModConsole.Add(mod, "exposure", "exposure: the meter's reading for player 1's view (measure-only).", call =>
            {
                var cam = ModCameras.All.Count > 0 ? ModCameras.All[0].Camera : null;
                call.Reply(cam ? $"Meter: {Of(cam)}" : "No camera.");
            });
        }

        /// <summary>The latest reading for a camera (Valid false before the first).</summary>
        public Reading Of(Camera cam) => cam && _views.TryGetValue(cam, out var v) ? v.Last : default;

        public bool Ready => _sky.MeterShader && _sky.MeterShader.isSupported && SystemInfo.supportsAsyncGPUReadback;

        private void Before(ModCamera c)
        {
            var cam = c.Camera;
            if (!cam) return;
            if (!_views.TryGetValue(cam, out var v)) _views[cam] = v = new View { Cam = cam };
            bool want = Enabled && Ready && _lighting.LinearOn(cam);
            if (!want)
            {
                if (v.Cb != null) v.Cb.Clear();
                if (!Ready && !_warned && _lighting.Linear) { _warned = true; _log.LogWarning("Exposure meter: its shader or async readback is missing; no readings."); }
                return;
            }
            if (!_mat) _mat = new Material(_sky.MeterShader) { hideFlags = HideFlags.HideAndDontSave, name = "GraphicsOverhaul exposure meter" };
            if (!v.Rt)
            {
                v.Rt = new RenderTexture(W, H, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear)
                    { useMipMap = true, autoGenerateMips = false, filterMode = FilterMode.Bilinear, name = "GraphicsOverhaul meter" };
                v.Rt.Create();
            }
            if (v.Cb == null) v.Cb = new CommandBuffer { name = "GraphicsOverhaul exposure meter" };
            if (!v.Added) { cam.AddCommandBuffer(CameraEvent.AfterSkybox, v.Cb); v.Added = true; }
            else if (Time.frameCount % 30 == 0) LastAtSkybox(cam, v.Cb);

            float kSurf = _lighting.Kx * Mathf.PI, kSky = _sky.ExposureNow;
            int frame = Time.frameCount;
            v.Cb.Clear();
            v.Cb.SetGlobalTexture(IdDepth, BuiltinRenderTextureType.ResolvedDepth);
            v.Cb.SetGlobalVector(IdK, new Vector4(kSurf, kSky, cam.pixelWidth, cam.pixelHeight));
            v.Cb.SetGlobalVector(IdOut, new Vector4(1f / W, 1f / H, 0f, 0f));
            v.Cb.Blit(BuiltinRenderTextureType.CameraTarget, v.Rt, _mat, 0);
            v.Cb.GenerateMips(v.Rt);
            v.Cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);   // the rest of the frame draws there
            if (v.Pending < 4)   // at most a few readbacks in flight per camera
            {
                v.Pending++;
                v.Cb.RequestAsyncReadback(v.Rt, v.Rt.mipmapCount - 1, req => Done(v, req, frame, kSurf, kSky));
            }
        }

        /// <summary>The clouds composite at AfterSkybox too; the meter reads after it (and after anything added later).</summary>
        private static void LastAtSkybox(Camera cam, CommandBuffer cb)
        {
            var all = cam.GetCommandBuffers(CameraEvent.AfterSkybox);
            if (all.Length > 0 && all[all.Length - 1] != cb)
            {
                cam.RemoveCommandBuffer(CameraEvent.AfterSkybox, cb);
                cam.AddCommandBuffer(CameraEvent.AfterSkybox, cb);
            }
        }

        private void Done(View v, AsyncGPUReadbackRequest req, int frame, float kSurf, float kSky)
        {
            v.Pending = Mathf.Max(0, v.Pending - 1);
            if (req.hasError || frame <= v.Last.Frame) return;
            var d = req.GetData<Vector4>();
            if (d.Length < 1) return;
            var m = d[0];
            float cov = Mathf.Clamp01(m.y);
            if (float.IsNaN(m.x) || float.IsInfinity(m.x)) return;
            v.Last = new Reading
            {
                Frame = frame, LogAll = m.x, Coverage = cov,
                LogGeo = cov > 1e-4f ? m.z / cov : float.NaN,
                LogSky = cov < 1f - 1e-4f ? (m.x - m.z) / (1f - cov) : float.NaN,
                KSurf = kSurf, KSky = kSky,
            };
        }

        public void Update()
        {
            List<Camera> gone = null;
            foreach (var kv in _views) if (!kv.Key) (gone ??= new List<Camera>()).Add(kv.Key);
            if (gone != null) foreach (var c in gone) { Release(_views[c]); _views.Remove(c); }
        }

        private static void Release(View v)
        {
            if (v.Cam && v.Added && v.Cb != null) v.Cam.RemoveCommandBuffer(CameraEvent.AfterSkybox, v.Cb);
            v.Cb?.Release();
            if (v.Rt) { v.Rt.Release(); UnityEngine.Object.Destroy(v.Rt); }
        }

        public void Dispose()
        {
            _before?.Dispose();
            foreach (var v in _views.Values) Release(v);
            _views.Clear();
            if (_mat) UnityEngine.Object.Destroy(_mat);
        }
    }
}
