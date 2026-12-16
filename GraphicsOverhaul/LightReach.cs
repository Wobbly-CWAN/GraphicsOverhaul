// The lamps' reach (the owner: "can you make so lights reach further? e.g. headlights seem to have a distance cutoff beyond which
// the light is cut off. It should respect the inverse square law, not cut off suddenly"). Unity's falloff for point and spot
// lights is about 1 / (1 + 25 d^2 / r^2), an inverse square past the first fifth of the range, forced to zero at the range r:
// the game's headlights and lamps stop at a visible line. So on a camera the linear lighting runs on, every spot and point
// light's range is stretched (spots SpotReach times, points PointReach times) while that camera renders, and the deferred
// shader (DeferredShading.shader) computes the falloff from the game's own range, under a smooth window at the stretched edge:
// the same brightness up close, the inverse square well past the old edge, and a fade to nothing. Put back after each camera.
// Forward-drawn objects (the water) see Unity's curve over the longer range, a little brighter far out.
using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Logging;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GraphicsOverhaul
{
    internal sealed class LightReach : IDisposable
    {
        public float SpotReach = 2.5f, PointReach = 2f;
        // The game shows its lights by 50 m chunks inside a square of half-width 100 m x the render distance setting round each
        // camera, fading a chunk over 1 s as it enters: with the lamps at their physical brightness that edge pops (the owner:
        // "i don't like lights popping in as i drive around the town"). So each light also fades in by its distance across
        // the outer EdgeFade share of that square, reaching nothing at its edge.
        public float EdgeFade = 0.3f;
        private readonly List<(Light L, float Intensity)> _savedI = new List<(Light, float)>();
        private readonly LightingFeature _lighting;
        private readonly ModCameraHook _before, _after;
        private readonly List<Light> _lights = new List<Light>();
        private float _listedAt = -100f;
        private readonly UnityEngine.Events.UnityAction<Scene, LoadSceneMode> _onLoaded;
        private readonly List<(Light L, float Range)> _saved = new List<(Light, float)>();
        private static readonly int IdReach = Shader.PropertyToID("_GOLightReach");
        /// <summary>The self-test's: the lights stretched for the last camera.</summary>
        public int LastCount { get; private set; }

        public LightReach(BaseUnityPlugin mod, ManualLogSource log, LightingFeature lighting)
        {
            _lighting = lighting;
            // Before the lamp shadows (-5), which pick lights by their reach, and after the lighting (-10).
            _before = ModCameras.OnBeforeRender(mod, "light reach", Before, -6);
            _after = ModCameras.OnAfterRender(mod, "light reach", After, -6);
            // A chunk of the world loads as a scene, with its lights: list them on the next render, not up to a second later.
            // Until listed a light isn't stretched or edge-faded while the shader assumes it is, so it shows shrunk and at full
            // strength at the render distance's edge, then drops to its fade (the owner: lights popping in while driving).
            _onLoaded = (sc, mode) => _listedAt = -100f;
            SceneManager.sceneLoaded += _onLoaded;
        }

        private void Before(ModCamera c)
        {
            var cam = c.Camera;
            LastCount = 0;
            bool on = cam && _lighting.LinearOn(cam) && (SpotReach > 1.001f || PointReach > 1.001f);
            Shader.SetGlobalVector(IdReach, on ? new Vector4(SpotReach, PointReach, 0, 0) : new Vector4(1, 1, 0, 0));
            if (!on) return;
            if (Time.unscaledTime - _listedAt > 1f)   // the game turns its lights on and off by distance: list them now and then
            {
                _listedAt = Time.unscaledTime;
                _lights.Clear();
                foreach (var l in UnityEngine.Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                    if (l.type == LightType.Spot || l.type == LightType.Point) _lights.Add(l);
            }
            float edge = 100f;
            var save = SaveGameManager.InstanceRaw;   // TOOLKIT-GAP: the game's render distance (DynamicLightChunkUpdater)
            var gd = save ? save.GetGraphicsData() : null;
            if (gd != null) edge = 2f * Mathf.Clamp(gd.renderDistance, 0.2f, 1f) * 50f;
            var cp = cam.transform.position;
            foreach (var l in _lights)
            {
                if (!l || !l.isActiveAndEnabled) continue;
                if (EdgeFade > 0f)
                {
                    var lp = l.transform.position;
                    float cheb = Mathf.Max(Mathf.Abs(lp.x - cp.x), Mathf.Abs(lp.z - cp.z));
                    float f = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(edge, edge * (1f - EdgeFade), cheb));
                    if (f < 0.999f) { _savedI.Add((l, l.intensity)); l.intensity *= f; }
                }
                float k = l.type == LightType.Spot ? SpotReach : PointReach;
                if (k <= 1.001f) continue;
                _saved.Add((l, l.range));
                l.range *= k;
                LastCount++;
            }
        }

        private void After(ModCamera c)
        {
            for (int i = _saved.Count - 1; i >= 0; i--) if (_saved[i].L) _saved[i].L.range = _saved[i].Range;
            _saved.Clear();
            for (int i = _savedI.Count - 1; i >= 0; i--) if (_savedI[i].L) _savedI[i].L.intensity = _savedI[i].Intensity;
            _savedI.Clear();
            Shader.SetGlobalVector(IdReach, new Vector4(1, 1, 0, 0));
        }

        public void Dispose()
        {
            SceneManager.sceneLoaded -= _onLoaded;
            After(null);
            _before?.Dispose();
            _after?.Dispose();
        }
    }
}
