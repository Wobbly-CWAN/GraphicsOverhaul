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
            public bool Attached;   // on the camera for this render only (onPreRender to onPostRender)
            public CameraEvent AttachedAt;
            public float KSurf, KSky;
            public RenderTexture Dump;   // the self-test's: what the meter copied, the last time Dumping was on
            public int Want = -1;    // the frame Before recorded the buffer for
            public Reading Last;
            public int Pending;
        }

        private const int W = 256, H = 128;
        private static readonly int IdDepth = Shader.PropertyToID("_GOMeterDepth"), IdK = Shader.PropertyToID("_GOMeterK"),
            IdOut = Shader.PropertyToID("_GOMeterOut"), IdTmp = Shader.PropertyToID("_GOMeterCopy"), IdSrc = Shader.PropertyToID("_GOMeterSrc");

        private readonly ManualLogSource _log;
        private readonly SkyFeature _sky;
        private readonly LightingFeature _lighting;
        private readonly Dictionary<Camera, View> _views = new Dictionary<Camera, View>();
        private readonly ModCameraHook _before;
        private Material _mat;
        private bool _warned;
        public bool Enabled = true;   // the self-test's: off, to check the frame is the same without it
        /// <summary>The self-test's: while on, each camera's copy also goes into its view's Dump (DumpOf).</summary>
        public bool Dumping = false;
        /// <summary>The self-test's: draw through the shader's pass 1, the first meter's material Blit (now with _MainTex
        /// declared), to settle why that one read another view's image.</summary>
        public bool UseBlit = false;
        /// <summary>The self-test's: where in the frame the meter copies it. AfterSkybox (the default) is before the fog
        /// (the game's post-processing draws it for deferred cameras), the water and transparent objects.</summary>
        public CameraEvent At = CameraEvent.AfterSkybox;
        public RenderTexture DumpOf(Camera cam) => cam && _views.TryGetValue(cam, out var v) ? v.Dump : null;
        private readonly Dictionary<Camera, float> _forced = new Dictionary<Camera, float>();

        /// <summary>The self-test's: holds a camera's exposure this many stops off the time of day's (null lets it go).</summary>
        public void Force(Camera cam, float? stops)
        {
            if (!cam) return;
            if (stops == null) _forced.Remove(cam); else _forced[cam] = stops.Value;
        }

        /// <summary>The camera's exposure as a ratio to the time of day's (the lighting reads it in its hook). Only a forced
        /// value for now: the meter's own say (beta) comes after the checks (strategy.md, step 5's order).</summary>
        public float Scale(Camera cam) => cam && _forced.TryGetValue(cam, out var st) ? Mathf.Pow(2f, st) : 1f;

        public ExposureMeter(BaseUnityPlugin mod, ManualLogSource log, SkyFeature sky, LightingFeature lighting)
        {
            _log = log;
            _sky = sky;
            _lighting = lighting;
            _before = ModCameras.OnBeforeRender(mod, "exposure meter", Before, 10);   // after the lighting (-10) and the clouds (0)
            // The buffer goes on in Unity's pre-render, after the game's water probes ran: they CopyFrom the camera in its
            // pre-cull, and a copy of the meter ran on another image with this camera's exposure (run light-g6 b, split screen).
            // Added last, so it reads after the clouds' composite at the same event.
            Camera.onPreRender += PreRender;
            Camera.onPostRender += PostRender;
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

            // This camera's values (the lighting's hook ran first); the buffer is recorded in pre-render, where the camera's
            // own target exists (Camera.activeTexture).
            v.KSurf = _lighting.Kx * Mathf.PI;
            v.KSky = _sky.ExposureCam;
            v.Want = Time.frameCount;
        }

        private void PreRender(Camera cam)
        {
            if (!cam || !_views.TryGetValue(cam, out var v) || v.Attached || v.Cb == null || v.Want != Time.frameCount) return;
            if (v.Pending >= 4) return;   // at most a few readbacks in flight per camera
            Record(v, cam);
            v.Pending++;
            v.AttachedAt = At;
            cam.AddCommandBuffer(v.AttachedAt, v.Cb);
            v.Attached = true;
        }

        private void Record(View v, Camera cam)
        {
            float kSurf = v.KSurf, kSky = v.KSky;
            int frame = v.Want;
            v.Cb.Clear();
            v.Cb.SetGlobalTexture(IdDepth, BuiltinRenderTextureType.ResolvedDepth);
            v.Cb.SetGlobalVector(IdK, new Vector4(kSurf, kSky, cam.pixelWidth, cam.pixelHeight));
            v.Cb.SetGlobalVector(IdOut, new Vector4(1f / W, 1f / H, 0f, 0f));
            v.Cb.GetTemporaryRT(IdTmp, -1, -1, 0, FilterMode.Bilinear, RenderTextureFormat.ARGBHalf);
            v.Cb.Blit(BuiltinRenderTextureType.CameraTarget, IdTmp);
            if (Dumping)
            {
                if (!v.Dump) { v.Dump = new RenderTexture(cam.pixelWidth, cam.pixelHeight, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear) { name = "GraphicsOverhaul meter dump" }; v.Dump.Create(); }
                v.Cb.Blit(IdTmp, v.Dump);
            }
            if (UseBlit) v.Cb.Blit(IdTmp, v.Rt, _mat, 1);
            else
            {
                v.Cb.SetGlobalTexture(IdSrc, IdTmp);
                v.Cb.SetRenderTarget(v.Rt);
                v.Cb.DrawProcedural(Matrix4x4.identity, _mat, 0, MeshTopology.Triangles, 3);
            }
            v.Cb.ReleaseTemporaryRT(IdTmp);
            v.Cb.GenerateMips(v.Rt);
            v.Cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);   // the rest of the frame draws there
            v.Cb.RequestAsyncReadback(v.Rt, v.Rt.mipmapCount - 1, req => Done(v, req, frame, kSurf, kSky));
        }

        private void PostRender(Camera cam)
        {
            if (cam && _views.TryGetValue(cam, out var v)) Detach(v);
        }

        private static void Detach(View v)
        {
            if (!v.Attached) return;
            if (v.Cam && v.Cb != null) v.Cam.RemoveCommandBuffer(v.AttachedAt, v.Cb);
            v.Attached = false;
        }

        /// <summary>The self-test's: every readback as it arrives (frame, camera, the mean and the coverage), while not null.</summary>
        public List<string> Trace = null;

        private void Done(View v, AsyncGPUReadbackRequest req, int frame, float kSurf, float kSky)
        {
            v.Pending = Mathf.Max(0, v.Pending - 1);
            if (req.hasError) return;
            var d = req.GetData<Vector4>();
            if (d.Length < 1) return;
            var m = d[0];
            Trace?.Add($"{frame} #{(v.Cam ? v.Cam.GetInstanceID() : 0)} all {Mathf.Exp(m.x):0.####} coverage {m.y:0.###} k {kSurf:0.###}/{kSky:0.###}{(frame <= v.Last.Frame ? " (not newer)" : "")}");
            if (frame <= v.Last.Frame) return;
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
            if (_forced.Count > 0) foreach (var c in new List<Camera>(_forced.Keys)) if (!c) _forced.Remove(c);
        }

        private static void Release(View v)
        {
            Detach(v);
            v.Cb?.Release();
            if (v.Dump) { v.Dump.Release(); UnityEngine.Object.Destroy(v.Dump); }
            if (v.Rt) { v.Rt.Release(); UnityEngine.Object.Destroy(v.Rt); }
        }

        public void Dispose()
        {
            _before?.Dispose();
            Camera.onPreRender -= PreRender;
            Camera.onPostRender -= PostRender;
            foreach (var v in _views.Values) Release(v);
            _views.Clear();
            if (_mat) UnityEngine.Object.Destroy(_mat);
        }
    }
}
