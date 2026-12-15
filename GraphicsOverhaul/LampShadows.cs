// Shadows for the game's point lights on the physical model (lighting step 5 (3) f, strategy.md). The game's indoor and decor
// lights are point lights with no shadows; it keeps them dim enough that their light through walls and roofs doesn't show. At
// their physical brightness it does (the owner, on light-g9's sheets: a garage's roof edge and the grass by a house lit from
// inside), and the owner's fix is shadows, not dimmer lights. So per camera, the nearest point lights in view (the setting's
// count) get cube-map shadows and their physical brightness; the rest keep the game's brightness, which doesn't leak. A light
// joining or leaving the set fades: its shadow strength ramps, and the linear shader blends its scale by that strength
// (DeferredShading.shader), so a light is never bright without its shadow. Put back after each camera.
using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaul
{
    /// <summary>How many of the nearest point lights in view get shadows (and their physical brightness).</summary>
    public enum LampShadowQuality { Off, Low, Medium, High, Ultra }

    internal sealed class LampShadows : IDisposable
    {
        private readonly ManualLogSource _log;
        private readonly LightingFeature _lighting;
        private readonly ConfigEntry<LampShadowQuality> _quality;
        private readonly ModCameraHook _before, _after;
        private readonly List<Light> _points = new List<Light>();
        private float _listedAt = -100f;
        private readonly Dictionary<Camera, Dictionary<Light, float>> _fades = new Dictionary<Camera, Dictionary<Light, float>>();
        private readonly Dictionary<Camera, int> _stepped = new Dictionary<Camera, int>();
        private struct Saved { public Light L; public LightShadows Shadows; public float Strength, Near; public LightShadowResolution Res; }
        private readonly List<Saved> _saved = new List<Saved>();
        private readonly Plane[] _planes = new Plane[6];

        public float MaxDistance = 60f;    // a light farther than this (to its range's edge) is never shadowed
        public float FadeSeconds = 0.4f;   // a light's shadow and brightness ramp over this when it joins or leaves the set
        public float NearPlane = 0.2f;     // the cube map's near plane (Unity's default): the fixture round the light casts nothing
        /// <summary>The self-test's: the lights shadowed for the last camera, and their strengths.</summary>
        public int LastCount { get; private set; }

        public static int Budget(LampShadowQuality q) => q == LampShadowQuality.Low ? 2 : q == LampShadowQuality.Medium ? 4 : q == LampShadowQuality.High ? 8 : q == LampShadowQuality.Ultra ? 16 : 0;

        public LampShadows(BaseUnityPlugin mod, ManualLogSource log, LightingFeature lighting, ConfigEntry<LampShadowQuality> quality)
        {
            _log = log;
            _lighting = lighting;
            _quality = quality;
            _before = ModCameras.OnBeforeRender(mod, "lamp shadows", Before, -5);   // after the lighting (-10) decided the linear path
            _after = ModCameras.OnAfterRender(mod, "lamp shadows", After, -5);
        }

        private void Before(ModCamera c)
        {
            var cam = c.Camera;
            int budget = Budget(_quality.Value);
            if (!cam || !_lighting.Physical || !_lighting.LinearOn(cam))
            {
                _fades.Remove(cam);
                LastCount = 0;
                return;
            }
            if (Time.unscaledTime - _listedAt > 1f)   // the game turns its lights on and off by distance: list them now and then
            {
                _listedAt = Time.unscaledTime;
                _points.Clear();
                foreach (var l in UnityEngine.Object.FindObjectsOfType<Light>())
                    if (l.type == LightType.Point) _points.Add(l);
            }
            if (!_fades.TryGetValue(cam, out var fades)) _fades[cam] = fades = new Dictionary<Light, float>();
            // The nearest point lights whose reach is in view.
            GeometryUtility.CalculateFrustumPlanes(cam, _planes);
            var pos = cam.transform.position;
            var chosen = new HashSet<Light>();
            if (budget > 0)
            {
                foreach (var l in _points
                    .Where(l => l && l.isActiveAndEnabled && l.intensity > 0f && l.shadows == LightShadows.None
                                && (l.transform.position - pos).magnitude - l.range < MaxDistance
                                && GeometryUtility.TestPlanesAABB(_planes, new Bounds(l.transform.position, Vector3.one * (2f * l.range))))
                    .OrderBy(l => Mathf.Max(0f, (l.transform.position - pos).magnitude - l.range))
                    .Take(budget))
                    chosen.Add(l);
            }
            // Ease each light's strength toward 1 in the set and 0 out of it, once a frame per camera.
            int frame = Time.frameCount;
            if (!_stepped.TryGetValue(cam, out int last) || last != frame)
            {
                _stepped[cam] = frame;
                float step = Mathf.Clamp01(Time.unscaledDeltaTime / Mathf.Max(0.01f, FadeSeconds));
                foreach (var l in chosen) if (!fades.ContainsKey(l)) fades[l] = 0f;
                foreach (var l in fades.Keys.ToList())
                {
                    if (!l) { fades.Remove(l); continue; }
                    float f = Mathf.Clamp01(fades[l] + (chosen.Contains(l) ? step : -step));
                    if (f <= 0f && !chosen.Contains(l)) fades.Remove(l); else fades[l] = f;
                }
            }
            var res = _quality.Value == LampShadowQuality.Ultra ? LightShadowResolution.High
                    : _quality.Value == LampShadowQuality.High ? LightShadowResolution.Medium : LightShadowResolution.Low;
            int n = 0;
            foreach (var kv in fades)
            {
                var l = kv.Key;
                if (!l || !l.isActiveAndEnabled || kv.Value <= 0f) continue;
                _saved.Add(new Saved { L = l, Shadows = l.shadows, Strength = l.shadowStrength, Near = l.shadowNearPlane, Res = l.shadowResolution });
                l.shadows = LightShadows.Hard;
                l.shadowStrength = kv.Value;
                l.shadowNearPlane = NearPlane;
                l.shadowResolution = res;
                n++;
            }
            LastCount = n;
        }

        private void After(ModCamera c)
        {
            for (int i = _saved.Count - 1; i >= 0; i--)
            {
                var s = _saved[i];
                if (!s.L) continue;
                s.L.shadows = s.Shadows;
                s.L.shadowStrength = s.Strength;
                s.L.shadowNearPlane = s.Near;
                s.L.shadowResolution = s.Res;
            }
            _saved.Clear();
        }

        public void Update()
        {
            if (_fades.Count > 0) foreach (var c in _fades.Keys.ToList()) if (!c) { _fades.Remove(c); _stepped.Remove(c); }
        }

        public void Dispose()
        {
            After(null);
            _before?.Dispose();
            _after?.Dispose();
        }
    }
}
