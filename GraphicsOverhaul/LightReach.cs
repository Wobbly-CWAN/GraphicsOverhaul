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
//  - Lights are found by their scenes' roots, inactive ones too, so a light the game blinks by switching its object (an
//    emergency light's flash) stays listed: each loaded scene's roots once, walked a few a frame (WalkMs, and a 60th of the
//    queue at least), and every frame each scene's count of roots: on a change, its roots from the last back to the first
//    seen before (a new root goes to the end of its scene's list: Instantiate, SetParent(null)), each new one (a car spawned
//    with its lights on) walked at once, before the frame draws it. A whole compare of a big scene's roots (the island's
//    change most frames: effects, NPCs) cost some 0.3 ms; the fetch alone and a lookup or two, TBD.
//    One found that way hasn't been drawn yet, and eases in from nothing over RampSeconds with its range stretched.
//    (Unfound, a light renders at its game range under the stretched falloff, about 1/k^2 of itself: light-reach saw a
//    police car's headlights jump from 0 to 0.16 at 54 m.) One scene's roots are also compared whole every SweepSeconds in
//    turn, for a root swapped for another in one frame. What's made under a root already there isn't found (as FieldIndex.cs).
//    Not FindObjectsByType, which goes through every light loaded, on or off: as a scan every frame and a list every 0.25 s
//    it cost 0.08 to 0.19 ms a frame on average in lamp-leak's flight (run m, 1.2), 6.6 ms at most.
//    A light the game switches back on after an OffSeconds pause or more (a street lamp at dusk, a car's) eases in from
//    nothing the same way; quicker blinks stay crisp.
//  - The point lights on this frame are kept for the lamp shadows (ActivePoints), which found them themselves before.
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
        public float WalkMs = 0.05f;        // a newly seen scene's roots walked for lights, this long a frame (or 1/60 of them at least)
        public float SweepSeconds = 0.25f;  // a scene's roots compared whole, one scene each this often
        public float RampSeconds = 0.4f;    // a light found or back on eases in over this (2.5/s at most on its light)
        public float OffSeconds = 1f;       // switched off for this long or more, it eases back in
        private readonly LightingFeature _lighting;
        private readonly ModCameraHook _before, _after;
        private readonly List<Light> _lights = new List<Light>();
        private readonly HashSet<Light> _known = new HashSet<Light>();
        private int _scannedFrame = -1;
        private readonly UnityEngine.Events.UnityAction<Scene> _onUnloaded;
        private readonly Scene _ddol;   // the DontDestroyOnLoad scene: not among SceneManager's loaded ones
        private int _dead;
        private sealed class SceneRoots { public int Count = -1; public readonly HashSet<int> Ids = new HashSet<int>(); }
        private readonly Dictionary<int, SceneRoots> _scenes = new Dictionary<int, SceneRoots>();
        private readonly Queue<GameObject> _walkQueue = new Queue<GameObject>();
        private readonly List<GameObject> _rootTmp = new List<GameObject>();
        private readonly List<Light> _lightTmp = new List<Light>();
        private int _sweepAt;
        private float _sweptAt;
        private bool _prune;
        private readonly List<Light> _activePoints = new List<Light>();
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
        public double LastFindMs { get; private set; }
        /// <summary>The self-test's: the main thread's time in the camera hooks, summed (ms), the hooks run, and the lights listed.</summary>
        public double HookMsTotal { get; private set; }
        public double HookMsMax { get; private set; }
        public int HookRuns { get; private set; }
        public int Listed => _lights.Count;
        /// <summary>The self-test's: the scenes' roots compared whole (GetRootGameObjects), since the start.</summary>
        public int Compares { get; private set; }
        /// <summary>The self-test's: the ends of scenes' roots looked at on a new count, since the start.</summary>
        public int Tails { get; private set; }
        /// <summary>The point lights on as of this frame's first render (null-checked before use): the lamp shadows' list.</summary>
        public IReadOnlyList<Light> ActivePoints => _activePoints;
        private readonly System.Diagnostics.Stopwatch _findWatch = new System.Diagnostics.Stopwatch(), _hookWatch = new System.Diagnostics.Stopwatch();
        private double _hookMs;
        /// <summary>The point and spot lights found in the scene, inactive ones too (check isActiveAndEnabled before use).</summary>
        public IReadOnlyList<Light> Lights => _lights;

        public LightReach(BaseUnityPlugin mod, ManualLogSource log, LightingFeature lighting)
        {
            _lighting = lighting;
            var probe = new GameObject("GO light reach probe");
            UnityEngine.Object.DontDestroyOnLoad(probe);
            _ddol = probe.scene;
            UnityEngine.Object.Destroy(probe);
            // Before the lamp shadows (-5), which pick lights by their reach, and after the lighting (-10).
            _before = ModCameras.OnBeforeRender(mod, "light reach", Before, -6);
            _after = ModCameras.OnAfterRender(mod, "light reach", After, -6);
            // A chunk unloaded: its lights are gone; the lists are cleaned on the next render.
            _onUnloaded = sc => { _scenes.Remove(sc.handle); _prune = true; };
            SceneManager.sceneUnloaded += _onUnloaded;
        }

        /// <summary>The render distance's square round a camera (half-width, m): the game's lights are on inside it.</summary>
        public static float Edge()
        {
            var save = SaveGameManager.InstanceRaw;   // TOOLKIT-GAP: the game's render distance (DynamicLightChunkUpdater)
            var gd = save ? save.GetGraphicsData() : null;
            return gd != null ? 2f * Mathf.Clamp(gd.renderDistance, 0.2f, 1f) * 50f : 100f;
        }

        /// <summary>Once a frame: new roots in the loaded scenes walked for point and spot lights (a new scene's a few a frame, one
        /// added to a scene seen before at once), and one scene's roots compared whole.</summary>
        private void Find()
        {
            if (_scannedFrame == Time.frameCount) return;
            _scannedFrame = Time.frameCount;
            float now = Time.unscaledTime;
            if (_prune || _dead > 64)
            {
                _prune = false;
                _dead = 0;
                _lights.RemoveAll(l => !l);
                _known.RemoveWhere(l => !l);
                var gone = new List<Light>();
                foreach (var kv in _state) if (!kv.Key) gone.Add(kv.Key);
                foreach (var l in gone) _state.Remove(l);
            }
            int n = SceneManager.sceneCount;
            bool start = _scenes.Count == 0;   // the first frame: everything at once, as it's all on screen already
            int sweep = -1;
            if (now - _sweptAt >= SweepSeconds) { _sweptAt = now; sweep = _sweepAt++ % (n + 1); }
            for (int i = 0; i <= n; i++)
            {
                var sc = i < n ? SceneManager.GetSceneAt(i) : _ddol;
                if (!sc.IsValid() || !sc.isLoaded) continue;
                if (!_scenes.TryGetValue(sc.handle, out var sr)) _scenes[sc.handle] = sr = new SceneRoots();
                int rc = sc.rootCount;
                bool first = sr.Count < 0, whole = first || i == sweep;
                if (!whole && rc == sr.Count) continue;
                bool changed = rc != sr.Count;
                sr.Count = rc;
                _rootTmp.Clear();
                sc.GetRootGameObjects(_rootTmp);
                if (!whole)
                {
                    // A new count: the new roots are at the end, back to the first seen before.
                    Tails++;
                    for (int k = _rootTmp.Count - 1; k >= 0; k--)
                    {
                        var r = _rootTmp[k];
                        if (!sr.Ids.Add(r.GetInstanceID())) break;
                        Walk(r, now);
                    }
                    continue;
                }
                Compares++;
                foreach (var r in _rootTmp)
                {
                    if (sr.Ids.Contains(r.GetInstanceID())) continue;
                    changed = true;
                    // A scene loaded since: its roots a few a frame (the game's chunk lights start hidden and fade in over a second,
                    // DynamicLight). A new root (a car spawned): at once, its lights may be on this frame.
                    if (first && !start) _walkQueue.Enqueue(r);
                    else Walk(r, now);
                }
                if (changed || sr.Ids.Count != _rootTmp.Count)   // a sweep that met nothing new or gone leaves the set as it was
                {
                    sr.Ids.Clear();
                    foreach (var r in _rootTmp) sr.Ids.Add(r.GetInstanceID());
                }
            }
            // A few a frame: at least a 60th of the queue, so a scene's lights are all found within a second or so (the game's
            // chunk lights start hidden and fade in over a second); more while under WalkMs.
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            int least = (_walkQueue.Count + 59) / 60, walked = 0;
            while (_walkQueue.Count > 0 && (walked < least || (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency < WalkMs))
            {
                var r = _walkQueue.Dequeue();
                walked++;
                if (r) Walk(r, now);
            }
        }

        // A root's point and spot lights, inactive ones too. On: new this frame, not drawn yet, so it eases in from nothing. Off:
        // off since before it was found, so as after a long pause: it eases in when it comes on (a pooled vehicle's headlights,
        // a chunk's lights switched on within a second of being listed popped in at full, light-reach d); only a known light the
        // game switches off and on within OffSeconds stays crisp.
        private void Walk(GameObject root, float now)
        {
            root.GetComponentsInChildren(true, _lightTmp);
            foreach (var l in _lightTmp)
            {
                if ((l.type != LightType.Spot && l.type != LightType.Point) || !_known.Add(l)) continue;
                _lights.Add(l);
                _state[l] = l.isActiveAndEnabled ? new State { Since = now, From = 0f, On = true }
                                                 : new State { Since = now - RampSeconds, From = 1f, On = false, OffAt = now - OffSeconds };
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
            bool linear = cam && _lighting.LinearOn(cam), on = linear && (SpotReach > 1.001f || PointReach > 1.001f);
            float edge = Edge();
            Shader.SetGlobalVector(IdReach, on ? new Vector4(SpotReach, PointReach, EdgeFade > 0f ? edge : 0f, edge * (1f - EdgeFade)) : new Vector4(1, 1, 0, 0));
            if (!linear) return;   // (the lamp shadows run only on the linear lighting too)
            bool fresh = _scannedFrame != Time.frameCount;
            if (fresh) _activePoints.Clear();
            _findWatch.Restart();
            Find();
            if (fresh)
            {
                double ms = LastFindMs = _findWatch.Elapsed.TotalMilliseconds;
                FindMsTotal += ms; FindFrames++;
                if (ms > FindMsMax) FindMsMax = ms;
            }
            float now = Time.unscaledTime;
            foreach (var l in _lights)
            {
                if (!l) { _dead++; continue; }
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
                if (fresh && l.type == LightType.Point) _activePoints.Add(l);
                if (!on) continue;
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
            SceneManager.sceneUnloaded -= _onUnloaded;
            After(null);
            _before?.Dispose();
            _after?.Dispose();
        }
    }
}
