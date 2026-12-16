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

        // ---- step 5 (4): the meter's say (strategy.md), on the physical model only ----
        /// <summary>The meter moves the exposure: off, the compensation curve's alone.</summary>
        public bool Say = true;
        public float Beta = 0.5f;          // log2 r = -Beta x log2 q (0: no say, 1: every scene shown alike)
        public float UpStops = 1.5f;       // at most this many stops brighter than the curve (a storm, an overcast, a dark street)
        public float DownStops = 0f;       // at most this many darker: 0, the curve's look (the owner's S 6.7 nights, 1.2's snow) is
                                           // the darkest (light-g12 a: the lamps lift a night village's average 9x, snow 2.4x)
        public float DeadbandStops = 1f;   // q within this many stops of 1 moves nothing (the village against the city at noon)
        public float Albedo = 0.1f;        // the scene's mean reflectance the curve was made for: q = geometry / (this x the clear card);
                                           // 0.1: q 1 on 1.1's village at clear noon (light-g12 a: 0.54 at 0.18)
        public float BrightenSeconds = 1.5f, DarkenSeconds = 0.7f;   // the easing's time constants (an eye opens slower than it closes)
        // Inside a building (the lighting's InsideOf, eased) the eye adapts to the room both ways: a dim room by day brightens,
        // a lamp-lit room at night darkens, and stepping out eases back (the owner: "going inside, exposure should adjust
        // smoothly to the brighter lights ... going outside same"). Outdoors keeps the approved look (no darker than the curve).
        public float IndoorBeta = 0.8f, IndoorUpStops = 3f, IndoorDownStops = 3f, IndoorDeadbandStops = 0.3f;
        // In a sealed room (the lighting's SealedOf: a portal room, lit only by its own lights, D72) the time of day means
        // nothing, so the eye adapts to the room alone: the say is the compensation curve's own slope (beta = 1 - alpha, the
        // lighting's CurveSlope), with no deadband, so the room shows as the outdoors would under the same light. With q =
        // the room's light over the clear card's, log2 r = -(1 - alpha) log2 q gives Kx(room) = Kx(noon) x (noon x Albedo /
        // L)^(1 - alpha): the same at any hour. The hour's own exposure runs 2^(range - NightStops), some 12 stops, from noon
        // to a full-moon night, and the say has to take all of it back: a lamp-lit room of about 200 lux sits some 4 stops up
        // at noon and 8 down at night, a brighter one further down. So the limits are wide; they only stop a room with nothing
        // lit in view from running away.
        public float SealedBeta = -1f;    // -1: the lighting's CurveSlope
        public float SealedUpStops = 10f, SealedDownStops = 16f;
        public float MinCoverage = 0.1f, FullCoverage = 0.25f;       // the say fades out as the frame's geometry falls under these
        private struct SayState { public float LogR, Target, Q; public int Frame; public float Time; }
        private readonly Dictionary<Camera, SayState> _say = new Dictionary<Camera, SayState>();
        /// <summary>The meter's say for a camera now: stops, the target, and q (the scene against the clear sky's card).</summary>
        public (float Stops, float Target, float Q) SayOf(Camera cam) => cam && _say.TryGetValue(cam, out var s) ? (s.LogR, s.Target, s.Q) : (0f, 0f, float.NaN);

        /// <summary>The camera's exposure as a ratio to the time of day's (the lighting reads it in its hook, once per camera
        /// per frame): a forced value (the self-test's), else the meter's say on the physical model, else 1.</summary>
        public float Scale(Camera cam)
        {
            if (!cam) return 1f;
            if (_forced.TryGetValue(cam, out var st)) return Mathf.Pow(2f, st);
            float card = _lighting.ClearCardLux;
            if (!Say || card <= 0f || Beta <= 0f) { _say.Remove(cam); return 1f; }
            _say.TryGetValue(cam, out var s);
            int frame = Time.frameCount;
            if (s.Frame == frame) return Mathf.Pow(2f, s.LogR);
            float now = Time.unscaledTime, dt = s.Frame == 0 ? 0f : Mathf.Clamp(now - s.Time, 0f, 0.25f);
            // The target from the latest reading, if it's recent (no reading for half a second: back to the curve's).
            float target = 0f, q = float.NaN;
            if (_views.TryGetValue(cam, out var v) && v.Last.Valid && frame - v.Last.Frame < 30 && !float.IsNaN(v.Last.LogGeo))
            {
                float want = Albedo * card / 6400f / Mathf.PI;   // a surface of the mean reflectance under the clear sky, in the meter's units
                q = v.Last.Geo / Mathf.Max(1e-12f, want);
                float w = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(MinCoverage, FullCoverage, v.Last.Coverage));
                float l = Mathf.Log(Mathf.Max(1e-9f, q), 2f);
                float inside = _lighting.InsideOf(cam), seal = _lighting.SealedOf(cam);
                float dead = Mathf.Lerp(DeadbandStops, IndoorDeadbandStops, inside), beta = Mathf.Lerp(Beta, IndoorBeta, inside);
                float down = Mathf.Lerp(DownStops, IndoorDownStops, inside), up = Mathf.Lerp(UpStops, IndoorUpStops, inside);
                if (seal > 0f)
                {
                    dead = Mathf.Lerp(dead, 0f, seal);
                    beta = Mathf.Lerp(beta, SealedBeta >= 0f ? SealedBeta : _lighting.CurveSlope, seal);
                    down = Mathf.Lerp(down, SealedDownStops, seal);
                    up = Mathf.Lerp(up, SealedUpStops, seal);
                }
                l = Mathf.Sign(l) * Mathf.Max(0f, Mathf.Abs(l) - dead);
                target = Mathf.Clamp(-beta * l, -down, up) * w;
            }
            float tau = target > s.LogR ? BrightenSeconds : DarkenSeconds;
            s.LogR = s.Frame == 0 ? target : s.LogR + (target - s.LogR) * (1f - Mathf.Exp(-dt / Mathf.Max(0.01f, tau)));
            s.Target = target; s.Q = q; s.Frame = frame; s.Time = now;
            _say[cam] = s;
            return Mathf.Pow(2f, s.LogR);
        }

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
            ModConsole.Add(mod, "exposure", "exposure: the meter's reading and its say for player 1's view.", call =>
            {
                var cam = ModCameras.All.Count > 0 ? ModCameras.All[0].Camera : null;
                var say = SayOf(cam);
                call.Reply(cam ? $"Meter: {Of(cam)}; say {say.Stops:+0.00;-0.00} stops (target {say.Target:+0.00;-0.00}, q {say.Q:0.###})" : "No camera.");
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
            PassOrder.Place(cam, v.AttachedAt, v.Cb, PassOrder.Rank.ExposureMeter);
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
            PassOrder.Remove(v.Cam, v.AttachedAt, v.Cb);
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
            if (_say.Count > 0) foreach (var c in new List<Camera>(_say.Keys)) if (!c) _say.Remove(c);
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
