// The lamps' reach (the owner: "can you make so lights reach further? e.g. headlights seem to have a distance cutoff beyond which
// the light is cut off. It should respect the inverse square law, not cut off suddenly"). Unity's falloff for point and spot
// lights is about 1 / (1 + 25 d^2 / r^2), an inverse square past the first fifth of the range, forced to zero at the range r:
// the game's headlights and lamps stop at a visible line. So on a camera the linear lighting runs on, every spot and point
// light's range is stretched (spots SpotReach times, points PointReach times) while that camera renders, and the deferred
// shader (DeferredShading.shader) computes the falloff from the game's own range, under a smooth window at the stretched edge:
// the same brightness up close, the inverse square well past the old edge, and a fade to nothing. Put back after each camera.
// Forward-drawn objects (the water) see Unity's curve over the longer range, a little brighter far out.
// No popping (the owner: "i don't like lights popping in as i drive around the town"):
//  - The game shows its lights by 50 m chunks inside a square of half-width 100 m x the render distance setting round each
//    camera, fading a chunk over 1 s as it enters: at the lamps' physical brightness that edge pops. So the shader fades
//    every point and spot light by its distance across the outer EdgeFade share of that square, to nothing at its edge. In
//    the shader, so a light the game has just switched on is faded from its first frame, listed here or not.
//  - Lights are found every ListSeconds (and on the render after a world chunk loads), inactive ones too, so a light the
//    game blinks by switching its object (an emergency light's flash) stays listed. Every frame the active lights are also
//    checked for new ones (a car spawned with its lights on): one found there hasn't been drawn yet, and eases in from
//    nothing over RampSeconds with its range stretched. (Unfound, a light renders at its game range under the stretched
//    falloff, about 1/k^2 of itself: light-reach saw a police car's headlights jump from 0 to 0.16 at 54 m.) A light the
//    game switches back on after an OffSeconds pause or more (a street lamp at dusk, a car's) eases in from nothing the
//    same way; quicker blinks stay crisp.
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
        public float EdgeFade = 0.3f;
        public float ListSeconds = 0.25f;   // how often the scene's lights are listed
        public float RampSeconds = 0.4f;    // a light found or back on eases in over this (2.5/s at most on its light)
        public float OffSeconds = 1f;       // switched off for this long or more, it eases back in
        private readonly LightingFeature _lighting;
        private readonly ModCameraHook _before, _after;
        private readonly List<Light> _lights = new List<Light>();
        private readonly HashSet<Light> _known = new HashSet<Light>();
        private float _listedAt = -100f;
        private int _scannedFrame = -1;
        private readonly UnityEngine.Events.UnityAction<Scene, LoadSceneMode> _onLoaded;
        private sealed class State { public float Since, From, OffAt = -1f; public bool On; }
        private readonly Dictionary<Light, State> _state = new Dictionary<Light, State>();
        private readonly List<(Light L, float Range)> _saved = new List<(Light, float)>();
        private readonly List<(Light L, float Intensity)> _savedI = new List<(Light, float)>();
        private static readonly int IdReach = Shader.PropertyToID("_GOLightReach");
        /// <summary>The self-test's: the lights stretched for the last camera.</summary>
        public int LastCount { get; private set; }
        /// <summary>The self-test's: the main thread's time listing and scanning the lights, summed, and the frames (ms).</summary>
        public double FindMsTotal { get; private set; }
        public double FindMsMax { get; private set; }
        public int FindFrames { get; private set; }
        /// <summary>The self-test's: the main thread's time in the camera hooks, summed (ms), the hooks run, and the lights listed.</summary>
        public double HookMsTotal { get; private set; }
        public double HookMsMax { get; private set; }
        public int HookRuns { get; private set; }
        public int Listed => _lights.Count;
        private readonly System.Diagnostics.Stopwatch _findWatch = new System.Diagnostics.Stopwatch(), _hookWatch = new System.Diagnostics.Stopwatch();
        private double _hookMs;
        /// <summary>The point and spot lights found in the scene, inactive ones too (check isActiveAndEnabled before use).</summary>
        public IReadOnlyList<Light> Lights => _lights;

        public LightReach(BaseUnityPlugin mod, ManualLogSource log, LightingFeature lighting)
        {
            _lighting = lighting;
            // Before the lamp shadows (-5), which pick lights by their reach, and after the lighting (-10).
            _before = ModCameras.OnBeforeRender(mod, "light reach", Before, -6);
            _after = ModCameras.OnAfterRender(mod, "light reach", After, -6);
            // A chunk of the world loads as a scene, with its lights: list them on the next render.
            _onLoaded = (sc, mode) => _listedAt = -100f;
            SceneManager.sceneLoaded += _onLoaded;
        }

        /// <summary>The render distance's square round a camera (half-width, m): the game's lights are on inside it.</summary>
        public static float Edge()
        {
            var save = SaveGameManager.InstanceRaw;   // TOOLKIT-GAP: the game's render distance (DynamicLightChunkUpdater)
            var gd = save ? save.GetGraphicsData() : null;
            return gd != null ? 2f * Mathf.Clamp(gd.renderDistance, 0.2f, 1f) * 50f : 100f;
        }

        /// <summary>Lists the scene's point and spot lights now and then, inactive ones too.</summary>
        public void List()
        {
            if (Time.unscaledTime - _listedAt <= ListSeconds) return;
            _listedAt = Time.unscaledTime;
            _lights.Clear();
            foreach (var l in UnityEngine.Object.FindObjectsByType<Light>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                if (l.type == LightType.Spot || l.type == LightType.Point) _lights.Add(l);
            float now = Time.unscaledTime;
            foreach (var l in _lights)
            {
                if (_known.Contains(l)) continue;
                _known.Add(l);
                // On: new this frame (Scan finds the active ones every frame), not drawn yet, so it eases in from nothing.
                // Off: off since before it was found, so as after a long pause: it eases in when it comes on (a pooled
                // vehicle's headlights, a chunk's lights switched on within a second of being listed popped in at full,
                // light-reach d); only a known light the game switches off and on within OffSeconds stays crisp.
                _state[l] = l.isActiveAndEnabled ? new State { Since = now, From = 0f, On = true }
                                                 : new State { Since = now - RampSeconds, From = 1f, On = false, OffAt = now - OffSeconds };
            }
            if (_known.Count > 2 * _lights.Count + 500)
            {
                _known.RemoveWhere(l => !l);
                var gone = new List<Light>();
                foreach (var kv in _state) if (!kv.Key) gone.Add(kv.Key);
                foreach (var l in gone) _state.Remove(l);
            }
        }

        /// <summary>Once a frame: active point and spot lights not yet known, found before they are drawn, ease in from nothing.</summary>
        private void Scan()
        {
            if (_scannedFrame == Time.frameCount) return;
            _scannedFrame = Time.frameCount;
            float now = Time.unscaledTime;
            foreach (var l in UnityEngine.Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if ((l.type != LightType.Spot && l.type != LightType.Point) || _known.Contains(l)) continue;
                _known.Add(l);
                _lights.Add(l);
                _state[l] = new State { Since = now, From = 0f, On = true };
            }
        }

        private void Before(ModCamera c)
        {
            _hookWatch.Restart();
            try { BeforeTimed(c); }
            finally { _hookMs = _hookWatch.Elapsed.TotalMilliseconds; }
        }

        private void BeforeTimed(ModCamera c)
        {
            var cam = c.Camera;
            LastCount = 0;
            bool on = cam && _lighting.LinearOn(cam) && (SpotReach > 1.001f || PointReach > 1.001f);
            float edge = Edge();
            Shader.SetGlobalVector(IdReach, on ? new Vector4(SpotReach, PointReach, EdgeFade > 0f ? edge : 0f, edge * (1f - EdgeFade)) : new Vector4(1, 1, 0, 0));
            if (!on) return;
            bool fresh = _scannedFrame != Time.frameCount;
            _findWatch.Restart();
            List();
            Scan();
            if (fresh)
            {
                double ms = _findWatch.Elapsed.TotalMilliseconds;
                FindMsTotal += ms; FindFrames++;
                if (ms > FindMsMax) FindMsMax = ms;
            }
            float now = Time.unscaledTime;
            foreach (var l in _lights)
            {
                if (!l) continue;
                if (!_state.TryGetValue(l, out var s)) _state[l] = s = new State { Since = now - RampSeconds, From = 1f, On = true };
                if (!l.isActiveAndEnabled)
                {
                    if (s.On) { s.On = false; s.OffAt = now; }
                    continue;
                }
                if (!s.On)
                {
                    s.On = true;
                    if (s.OffAt >= 0f && now - s.OffAt >= OffSeconds) { s.Since = now; s.From = 0f; }
                }
                // The ease, linear in the light (the shader takes the intensity to the 2.2).
                float t = RampSeconds > 0f ? (now - s.Since) / RampSeconds : 1f;
                if (t < 1f)
                {
                    float e = Mathf.Lerp(s.From, 1f, Mathf.Clamp01(t));
                    _savedI.Add((l, l.intensity));
                    l.intensity *= Mathf.Pow(e, 1f / 2.2f);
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
            _hookWatch.Restart();
            for (int i = _saved.Count - 1; i >= 0; i--) if (_saved[i].L) _saved[i].L.range = _saved[i].Range;
            _saved.Clear();
            for (int i = _savedI.Count - 1; i >= 0; i--) if (_savedI[i].L) _savedI[i].L.intensity = _savedI[i].Intensity;
            _savedI.Clear();
            Shader.SetGlobalVector(IdReach, new Vector4(1, 1, 0, 0));
            double ms = _hookMs + _hookWatch.Elapsed.TotalMilliseconds;
            HookMsTotal += ms; HookRuns++;
            if (ms > HookMsMax) HookMsMax = ms;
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
