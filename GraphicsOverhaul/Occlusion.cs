// Graphics Overhaul: where the sky reaches, as one feature every weather effect reads (weather-design.md 3.1).
// Today's form, moved out of the precipitation unchanged (step P0): a top-down height map round each camera, the opaque
// scene's highest surface (and the Water layer's) drawn from above with a replacement shader, re-centred on a 4 m snap every
// half second. Bodies that have moved since they were first seen, and characters, are left out. W1 replaces this with
// world-anchored tiles shared by every camera (static top and dynamic cover, the terrain stamped from its heightmap); the
// readers (Shaders/Occlusion.cginc in the shaders, MapOf here) stay.

using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaul
{
    internal sealed class OcclusionFeature : IDisposable
    {
        private readonly ManualLogSource _log;
        private readonly SkyFeature _sky;
        private readonly ConfigEntry<PrecipQuality> _quality;

        // Per level (Low to Ultra): the map's side (m) at a quarter metre a texel. Past it, everything is open.
        public float[] MapSizes = { 48f, 64f, 96f, 128f };
        public float MapSnap = 4f, MapEvery = 0.5f, MapTexel = 0.25f;
        // What the map leaves out: anything that has moved since it was first seen (cars being driven, knocked props) and the
        // characters. The owner, on the dry rectangle under a moving police car: "it should only affect static cars that are
        // not driving, not cars that are driving on the street". A body parked since the scene loaded keeps the ground under it
        // dry (and snow-free); one that has moved never does, so no dry patch pops in when a car stops.
        public bool MapSkipMovers = true;
        public float MoverSpeed = 0.3f, MoverListEvery = 3f;
        /// <summary>The self-test's: the renderers the last map left out.</summary>
        public int MapSkipped { get; private set; }

        /// <summary>Who needs a camera's map kept current (the drops while something falls, the wetness while it dries, the
        /// snow while it lies, the lamp guard); any of them asking is enough.</summary>
        public readonly List<Func<Camera, bool>> KeepMaps = new List<Func<Camera, bool>>();

        private sealed class View
        {
            public RenderTexture Height;
            public Vector2 Center;
            public float At = -100f;
            public bool Ready;
            public Vector4 Box;
        }
        private readonly Dictionary<Camera, View> _views = new Dictionary<Camera, View>();
        private readonly List<Rigidbody> _bodies = new List<Rigidbody>();
        private readonly HashSet<Rigidbody> _moved = new HashSet<Rigidbody>();
        private readonly Dictionary<Rigidbody, Renderer[]> _bodyRenderers = new Dictionary<Rigidbody, Renderer[]>();
        private readonly List<Renderer> _hidden = new List<Renderer>();
        private float _bodiesAt = -100f;
        private int _charMask = -1;
        private Camera _heightCam;
        private int _waterLayer = -2;
        private bool _failed;

        public bool Failed => _failed;

        private static readonly int IdOccHeight = Shader.PropertyToID("_GOOccHeight"), IdOccBox = Shader.PropertyToID("_GOOccBox"),
            IdOccTexel = Shader.PropertyToID("_GOOccTexel"), IdOccKind = Shader.PropertyToID("_GOOccKind");
        private readonly ModCameraHook _bind;

        /// <summary>What falls at a point (the plugin sets it to the weather state's rule): the shaders' GO_Kind, per camera
        /// until W1 records it per texel.</summary>
        public Func<Vector3, Precip> KindAt;

        public OcclusionFeature(BaseUnityPlugin mod, ManualLogSource log, SkyFeature sky, ConfigEntry<PrecipQuality> quality)
        {
            _log = log;
            _sky = sky;
            _quality = quality;
            // Before every other pass records (they're all later than -20): the camera's map into the globals
            // Occlusion.cginc reads, so every shader that asks where the sky reaches gets this camera's answer.
            _bind = ModCameras.OnBeforeRender(mod, "occlusion", Bind, -20);
        }

        private void Bind(ModCamera mc)
        {
            var cam = mc.Camera;
            if (MapOf(cam, out var map, out var box))
            {
                Shader.SetGlobalTexture(IdOccHeight, map);
                Shader.SetGlobalVector(IdOccBox, box);
                Shader.SetGlobalFloat(IdOccTexel, box.z / Mathf.Max(1, map.width));
            }
            else
            {
                Shader.SetGlobalTexture(IdOccHeight, Texture2D.blackTexture);
                Shader.SetGlobalVector(IdOccBox, Vector4.zero);
            }
            var kind = KindAt != null && cam ? KindAt(cam.transform.position) : Precip.None;
            Shader.SetGlobalVector(IdOccKind, new Vector4(kind == Precip.Rain ? 1f : kind == Precip.Snow ? 2f : 0f, 0f, 0f, 0f));
        }

        /// <summary>A camera's map and its box (x, z of the low corner, size, 1), if it has one.</summary>
        internal bool MapOf(Camera c, out Texture map, out Vector4 box)
        {
            map = null; box = Vector4.zero;
            if (_failed || !c || !_views.TryGetValue(c, out var v) || !v.Ready || !v.Height) return false;
            map = v.Height; box = v.Box;
            return true;
        }

        /// <summary>A camera's map now (the self-test's): its box (zero until made) and texture.</summary>
        public (Vector4 Box, RenderTexture Map) HeightOf(Camera c) =>
            c && _views.TryGetValue(c, out var v) ? (v.Ready ? v.Box : Vector4.zero, v.Height) : (Vector4.zero, null);

        /// <summary>Every frame, outside any camera's render: a map for each camera someone needs one for.</summary>
        public void Update()
        {
            List<Camera> gone = null;
            foreach (var kv in _views) if (!kv.Key) (gone ??= new List<Camera>()).Add(kv.Key);
            if (gone != null) foreach (var c in gone) { Free(_views[c]); _views.Remove(c); }
            if (_failed || !_sky.PrecipHeightShader) return;
            foreach (var mc in ModCameras.All)
            {
                var cam = mc.Camera;
                if (!cam) continue;
                bool keep = false;
                foreach (var k in KeepMaps) if (k(cam)) { keep = true; break; }
                if (!keep) continue;
                if (!_views.TryGetValue(cam, out var v)) _views[cam] = v = new View();
                try { Render(cam, v); }
                catch (Exception e)
                {
                    _log.LogWarning($"Occlusion: the height map failed ({e.Message}); rain and snow reach everywhere");
                    v.Ready = false;
                    _failed = true;
                }
            }
        }

        private static void Free(View v)
        {
            if (v.Height) { v.Height.Release(); UnityEngine.Object.Destroy(v.Height); }
        }

        /// <summary>Renders the opaque scene's heights from above round the camera (snapped, so the map doesn't swim), then
        /// the Water layer's surfaces. Every MapEvery seconds, or when the snapped centre moves.</summary>
        private void Render(Camera cam, View v)
        {
            var pos = cam.transform.position;
            var center = new Vector2(Mathf.Round(pos.x / MapSnap) * MapSnap, Mathf.Round(pos.z / MapSnap) * MapSnap);
            float now = Time.unscaledTime;
            if (v.Ready && center == v.Center && now - v.At < MapEvery) return;
            float size = MapSizes[Mathf.Clamp((int)_quality.Value - 1, 0, MapSizes.Length - 1)];
            int res = Mathf.ClosestPowerOfTwo(Mathf.RoundToInt(size / MapTexel));
            size = res * MapTexel;
            if (!v.Height || v.Height.width != res)
            {
                if (v.Height) { v.Height.Release(); UnityEngine.Object.Destroy(v.Height); }
                v.Height = new RenderTexture(res, res, 16, RenderTextureFormat.RFloat)
                {
                    name = "GraphicsOverhaul precipitation height", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp,
                    hideFlags = HideFlags.HideAndDontSave,
                };
                v.Height.Create();
            }
            if (!_heightCam)
            {
                var go = new GameObject("GraphicsOverhaul precipitation height") { hideFlags = HideFlags.HideAndDontSave };
                _heightCam = go.AddComponent<Camera>();
                _heightCam.enabled = false;
                _heightCam.orthographic = true;
                _heightCam.aspect = 1f;
                _heightCam.renderingPath = RenderingPath.Forward;
                _heightCam.allowHDR = false;
                _heightCam.allowMSAA = false;
                _heightCam.useOcclusionCulling = false;
                _heightCam.depthTextureMode = DepthTextureMode.None;
            }
            if (_waterLayer == -2) _waterLayer = LayerMask.NameToLayer("Water");
            var hc = _heightCam;
            hc.orthographicSize = 0.5f * size;
            hc.transform.SetPositionAndRotation(new Vector3(center.x, pos.y + 300f, center.y), Quaternion.Euler(90f, 0f, 0f));
            hc.nearClipPlane = 0.5f;
            hc.farClipPlane = 1500f;
            hc.clearFlags = CameraClearFlags.SolidColor;
            hc.backgroundColor = Color.clear;   // 0: nothing there (the map stores height + 20000)
            hc.cullingMask = cam.cullingMask;
            hc.targetTexture = v.Height;
            if (_charMask == -1)
            {
                _charMask = 0;
                foreach (var ln in new[] { "Player", "Ragdoll", "Character" }) { int l = LayerMask.NameToLayer(ln); if (l >= 0) _charMask |= 1 << l; }
            }
            if (MapSkipMovers) hc.cullingMask &= ~_charMask;
            float sd = QualitySettings.shadowDistance;
            QualitySettings.shadowDistance = 0f;   // no shadow maps for this render
            try
            {
                if (MapSkipMovers) HideMovers(now);
                hc.RenderWithShader(_sky.PrecipHeightShader, "RenderType");
                if (_waterLayer >= 0 && (cam.cullingMask & (1 << _waterLayer)) != 0)
                {
                    hc.clearFlags = CameraClearFlags.Nothing;
                    hc.cullingMask = 1 << _waterLayer;
                    hc.RenderWithShader(_sky.PrecipHeightShader, "");
                }
            }
            finally
            {
                QualitySettings.shadowDistance = sd;
                hc.targetTexture = null;
                foreach (var r in _hidden) if (r) r.forceRenderingOff = false;
                _hidden.Clear();
            }
            v.Center = center;
            v.At = now;
            v.Ready = true;
            v.Box = new Vector4(center.x - 0.5f * size, center.y - 0.5f * size, size, 1f);
        }

        /// <summary>Hides, for the map's render only, every non-kinematic body that has moved since it was first seen.</summary>
        private void HideMovers(float now)
        {
            if (now - _bodiesAt > MoverListEvery)
            {
                _bodiesAt = now;
                _bodies.Clear();
                foreach (var rb in UnityEngine.Object.FindObjectsByType<Rigidbody>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                    if (!rb.isKinematic) _bodies.Add(rb);
                if (_moved.Count > 4 * _bodies.Count + 500) _moved.RemoveWhere(b => !b);
                if (_bodyRenderers.Count > 4 * _bodies.Count + 500)
                {
                    var dead = new List<Rigidbody>();
                    foreach (var kv in _bodyRenderers) if (!kv.Key) dead.Add(kv.Key);
                    foreach (var d in dead) _bodyRenderers.Remove(d);
                }
            }
            float v2 = MoverSpeed * MoverSpeed;
            MapSkipped = 0;
            foreach (var rb in _bodies)
            {
                if (!rb) continue;
                if (!_moved.Contains(rb))
                {
                    if (rb.IsSleeping() || rb.velocity.sqrMagnitude < v2) continue;
                    _moved.Add(rb);
                }
                if (!_bodyRenderers.TryGetValue(rb, out var rs)) _bodyRenderers[rb] = rs = rb.GetComponentsInChildren<Renderer>();
                foreach (var r in rs)
                    if (r && r.enabled && !r.forceRenderingOff) { r.forceRenderingOff = true; _hidden.Add(r); MapSkipped++; }
            }
        }

        public void Dispose()
        {
            _bind?.Dispose();
            Shader.SetGlobalVector(IdOccBox, Vector4.zero);
            foreach (var v in _views.Values) Free(v);
            _views.Clear();
            if (_heightCam) UnityEngine.Object.Destroy(_heightCam.gameObject);
        }
    }
}
