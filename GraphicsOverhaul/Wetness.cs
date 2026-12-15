using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaul
{
    /// <summary>
    /// Ground wetness in rain (Shaders/Wet.shader; lighting plan step 4, brought forward by the owner: "what really sells it is
    /// the ground wetness and ground hitting effect"). Per camera, a level that rises while it rains where the camera is
    /// (WetSeconds to soak at full rain, slower in light rain) and dries after (DrySeconds); at BeforeReflections, before the
    /// AO compose, the G-buffer's surfaces darken (porous ones), get glossier and grow puddles on flat open ground, so the
    /// reflections pass and every light see them; the ambient already in RT3 follows. Where rain reaches comes from the
    /// precipitation's height map round the camera. Needs the lighting to own the ambient and HDR (as the AO does); snow
    /// doesn't wet.
    /// </summary>
    internal sealed class WetnessFeature : IDisposable
    {
        private readonly ManualLogSource _log;
        private readonly SkyFeature _sky;
        private readonly LightingFeature _lighting;
        private readonly WeatherFeature _weather;
        private readonly PrecipFeature _precip;
        private readonly AmbientOcclusionFeature _ao;
        private readonly ConfigEntry<bool> _on;
        private readonly IDisposable _before;
        private Material _mat;
        private bool _failed;
        private readonly Func<Camera, bool> _keep;

        // Seconds to soak at full rain (light rain, 0.35 of it, takes about three times as long) and to dry from soaked.
        public float WetSeconds = 45f, DrySeconds = 240f;
        // The look: a porous surface's albedo at full wetness (linear factor), the wet smoothness, the puddles' smoothness; the
        // level puddles start at, their noise's scale (1/m), the share of flat open ground they cover when soaked.
        public float PorousFactor = 0.4f, WetSmooth = 0.75f, PuddleSmooth = 0.95f, PuddleStart = 0.5f, PuddleScale = 0.35f, PuddleCover = 0.45f;
        /// <summary>1: row 0 of the camera's targets is the top of the view; -1 the bottom (the self-test's wx-wet checks it).</summary>
        public float Row0Up = -1f;
        /// <summary>The self-test's: the level forced (0 to 1), or -1; the debug mask (frac of the world x and y, no writes).</summary>
        public float ForceLevel = -1f;
        public bool Debug = false;

        private sealed class View
        {
            public CommandBuffer Cb;
            public RenderTexture Mask;
            public float Level, LastTime = -1f;
            public bool Running;
        }
        private readonly Dictionary<Camera, View> _views = new Dictionary<Camera, View>();

        private static readonly int IdMask = Shader.PropertyToID("_GOWetMask"), IdDepth = Shader.PropertyToID("_GOWetDepth"),
            IdHeight = Shader.PropertyToID("_GOWetHeight"), IdMap = Shader.PropertyToID("_GOWetMap"), IdMapTexel = Shader.PropertyToID("_GOWetMapTexel"), IdCam = Shader.PropertyToID("_GOWetCam"),
            IdRight = Shader.PropertyToID("_GOWetRight"), IdUp = Shader.PropertyToID("_GOWetUp"), IdFwd = Shader.PropertyToID("_GOWetFwd"),
            IdClip = Shader.PropertyToID("_GOWetClip"), IdLevel = Shader.PropertyToID("_GOWetLevel"), IdPuddle = Shader.PropertyToID("_GOWetPuddle"),
            IdRow0 = Shader.PropertyToID("_GOWetRow0Up"),
            IdG0 = Shader.PropertyToID("_GOGBuf0"), IdG1 = Shader.PropertyToID("_GOGBuf1"), IdG2 = Shader.PropertyToID("_GOGBuf2");
        private static readonly int[] IdSH =
        {
            Shader.PropertyToID("_GOSHAr"), Shader.PropertyToID("_GOSHAg"), Shader.PropertyToID("_GOSHAb"),
            Shader.PropertyToID("_GOSHBr"), Shader.PropertyToID("_GOSHBg"), Shader.PropertyToID("_GOSHBb"), Shader.PropertyToID("_GOSHC"),
        };

        public WetnessFeature(BaseUnityPlugin mod, ManualLogSource log, SkyFeature sky, LightingFeature lighting, WeatherFeature weather,
                              PrecipFeature precip, AmbientOcclusionFeature ao, ConfigEntry<bool> on)
        {
            _log = log;
            _sky = sky;
            _lighting = lighting;
            _weather = weather;
            _precip = precip;
            _ao = ao;
            _on = on;
            // After the lighting's hook (-10, which sets the SH the G-buffer pass sees), before the AO's (-5).
            _before = ModCameras.OnBeforeRender(mod, "wetness", Before, -7);
            _keep = c => LevelOf(c) > 0.001f || ForceLevel > 0f;   // the map stays current while it dries
            _precip?.KeepMaps.Add(_keep);
        }

        /// <summary>The camera's wetness now (0 to 1), or 0.</summary>
        public float LevelOf(Camera c) => c && _views.TryGetValue(c, out var v) ? v.Level : 0f;

        /// <summary>Whether the pass ran on this camera's last frame (the self-test's).</summary>
        public bool RunningOn(Camera c) => c && _views.TryGetValue(c, out var v) && v.Running;

        /// <summary>The camera's mask (the self-test's).</summary>
        public RenderTexture MaskOf(Camera c) => c && _views.TryGetValue(c, out var v) ? v.Mask : null;

        /// <summary>How hard it rains where the camera is, 0 to 1 (light rain 0.35); indoors too (it rains outside).</summary>
        private float RainAt(Vector3 p)
        {
            if (_weather == null || _weather.At(p) != Precip.Rain) return 0f;
            float i = _weather.Intensity;
            return i <= 1f ? 0.35f * i : Mathf.Lerp(0.35f, 1f, i - 1f);
        }

        private void Before(ModCamera c)
        {
            var cam = c.Camera;
            if (!cam) return;
            if (!_views.TryGetValue(cam, out var v)) _views[cam] = v = new View();
            float now = Time.time;
            float dt = v.LastTime < 0f ? 0f : Mathf.Clamp(now - v.LastTime, 0f, 0.5f);
            v.LastTime = now;
            float rain = RainAt(cam.transform.position);
            v.Level = rain > 0.02f ? Mathf.MoveTowards(v.Level, 1f, dt * rain / WetSeconds) : Mathf.MoveTowards(v.Level, 0f, dt / DrySeconds);
            float level = ForceLevel >= 0f ? ForceLevel : v.Level;

            bool want = !_failed && _on.Value && _sky.WetShader && _sky.LightOwned && RenderSettings.ambientMode == AmbientMode.Custom && cam.allowHDR && (level > 0.001f || Debug);
            if (!want)
            {
                if (v.Running) { v.Cb?.Clear(); v.Running = false; }
                return;
            }
            try
            {
                Record(cam, v, level);
                v.Running = true;
            }
            catch (Exception e)
            {
                _failed = true;
                _log.LogWarning($"Wetness: {e.Message}; off");
                foreach (var x in _views.Values) x.Cb?.Clear();
            }
        }

        private void Record(Camera cam, View v, float level)
        {
            if (!_mat) _mat = new Material(_sky.WetShader) { hideFlags = HideFlags.HideAndDontSave, name = "GraphicsOverhaul wetness" };
            int w = cam.pixelWidth, h = cam.pixelHeight;
            if (!v.Mask || v.Mask.width != w || v.Mask.height != h)
            {
                if (v.Mask) { v.Mask.Release(); UnityEngine.Object.Destroy(v.Mask); }
                v.Mask = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
                {
                    name = "GraphicsOverhaul wetness mask", filterMode = FilterMode.Point, hideFlags = HideFlags.HideAndDontSave,
                };
                v.Mask.Create();
            }
            if (v.Cb == null)
            {
                v.Cb = new CommandBuffer { name = "GraphicsOverhaul wetness" };
                cam.AddCommandBuffer(CameraEvent.BeforeReflections, v.Cb);
                _ao?.MoveAfter(cam);   // the AO compose reads the wet albedo: its buffer runs after this one
            }
            var cb = v.Cb;
            cb.Clear();

            var tr = cam.transform;
            var P = cam.projectionMatrix;
            float tanX = 1f / P.m00, tanY = 1f / P.m11;
            cb.SetGlobalTexture(IdDepth, BuiltinRenderTextureType.ResolvedDepth);
            cb.SetGlobalTexture(IdG0, BuiltinRenderTextureType.GBuffer0);
            cb.SetGlobalTexture(IdG1, BuiltinRenderTextureType.GBuffer1);
            cb.SetGlobalTexture(IdG2, BuiltinRenderTextureType.GBuffer2);
            if (_precip != null && _precip.MapOf(cam, out var map, out var box))
            {
                cb.SetGlobalTexture(IdHeight, map);
                cb.SetGlobalVector(IdMap, box);
                cb.SetGlobalFloat(IdMapTexel, box.z / Mathf.Max(1, map.width));
            }
            else
            {
                cb.SetGlobalTexture(IdHeight, Texture2D.blackTexture);
                cb.SetGlobalVector(IdMap, Vector4.zero);
            }
            var pos = tr.position;
            cb.SetGlobalVector(IdCam, new Vector4(pos.x, pos.y, pos.z, SystemInfo.usesReversedZBuffer ? 1f : 0f));
            var r = tr.right; var u = tr.up; var f = tr.forward;
            cb.SetGlobalVector(IdRight, new Vector4(r.x, r.y, r.z, tanX));
            cb.SetGlobalVector(IdUp, new Vector4(u.x, u.y, u.z, tanY));
            cb.SetGlobalVector(IdFwd, new Vector4(f.x, f.y, f.z, 0f));
            cb.SetGlobalVector(IdClip, new Vector4(cam.nearClipPlane, cam.farClipPlane, w, h));
            cb.SetGlobalFloat(IdRow0, Row0Up);
            cb.SetGlobalVector(IdLevel, new Vector4(level, PorousFactor, WetSmooth, PuddleSmooth));
            cb.SetGlobalVector(IdPuddle, new Vector4(PuddleStart, PuddleScale, PuddleCover, Debug ? 1f : 0f));
            // The SH the G-buffer pass saw (the lighting's, set by its hook before this one), packed as the AO packs it.
            var sh = RenderSettings.ambientProbe;
            for (int c = 0; c < 3; c++)
            {
                cb.SetGlobalVector(IdSH[c], new Vector4(sh[c, 3], sh[c, 1], sh[c, 2], sh[c, 0] - sh[c, 6]));
                cb.SetGlobalVector(IdSH[3 + c], new Vector4(sh[c, 4], sh[c, 5], sh[c, 6] * 3f, sh[c, 7]));
            }
            cb.SetGlobalVector(IdSH[6], new Vector4(sh[0, 8], sh[1, 8], sh[2, 8], 1f));

            cb.SetRenderTarget(v.Mask);
            cb.DrawProcedural(Matrix4x4.identity, _mat, 0, MeshTopology.Triangles, 3);
            if (!Debug)
            {
                cb.SetGlobalTexture(IdMask, v.Mask);
                cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
                cb.DrawProcedural(Matrix4x4.identity, _mat, 1, MeshTopology.Triangles, 3);
                cb.SetRenderTarget(BuiltinRenderTextureType.GBuffer0);
                cb.DrawProcedural(Matrix4x4.identity, _mat, 2, MeshTopology.Triangles, 3);
                cb.SetRenderTarget(BuiltinRenderTextureType.GBuffer1);
                cb.DrawProcedural(Matrix4x4.identity, _mat, 3, MeshTopology.Triangles, 3);
                cb.SetRenderTarget(BuiltinRenderTextureType.GBuffer2);
                cb.DrawProcedural(Matrix4x4.identity, _mat, 4, MeshTopology.Triangles, 3);
            }
            // Leave the camera target bound, as Unity left it.
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
        }

        public void Update()
        {
            List<Camera> gone = null;
            foreach (var kv in _views) if (!kv.Key) (gone ??= new List<Camera>()).Add(kv.Key);
            if (gone != null) foreach (var c in gone) { Free(_views[c]); _views.Remove(c); }
        }

        private static void Free(View v)
        {
            v.Cb?.Release();
            if (v.Mask) { v.Mask.Release(); UnityEngine.Object.Destroy(v.Mask); }
        }

        public void Dispose()
        {
            _before?.Dispose();
            _precip?.KeepMaps.Remove(_keep);
            foreach (var kv in _views)
            {
                if (kv.Key && kv.Value.Cb != null) kv.Key.RemoveCommandBuffer(CameraEvent.BeforeReflections, kv.Value.Cb);
                Free(kv.Value);
            }
            _views.Clear();
            if (_mat) UnityEngine.Object.Destroy(_mat);
        }
    }
}
