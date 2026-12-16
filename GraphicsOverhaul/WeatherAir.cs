// Graphics Overhaul: the weather state's Air group on each camera (weather-design.md 3.2b, "What it replaces"). The game sets
// every camera's fog end from its weather, easing it between weathers over the change's few seconds (WeatherSystem.cs:208-228),
// and the camera's far plane 300 m past it. The Air group owns the fog (decided): outdoors, each camera's fog ends where the
// state says, so the fog closes in and lifts with the rest of the weather (over a minute, not the game's ten seconds). Inside
// the game's ambient areas (interiors, caves) the game's own fog stays, since those set theirs per player
// (GameplayCameraAmbient.cs:129-135). The camera's cover is eased over about a second. The far plane is pushed out when the
// state's fog reaches past the game's, so nothing is cut off before the fog hides it.
using System;
using System.Collections.Generic;
using BepInEx;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaul
{
    internal sealed class WeatherAir : IDisposable
    {
        private readonly WeatherState _state;
        private readonly Func<bool> _enabled;
        private readonly ModCameraHook _before, _after;
        private readonly Dictionary<Camera, View> _views = new Dictionary<Camera, View>();
        private readonly List<Camera> _gone = new List<Camera>();

        /// <summary>s: the camera's cover eases over about a second (3 of these).</summary>
        public float CoverEase = 0.35f;

        private sealed class View { public float Fog = -1f, Last = -1f, Was; public bool Saved; }

        // enabled: whether the mod's weather is drawn (its sky is up); the game's fog otherwise.
        public WeatherAir(BaseUnityPlugin mod, WeatherState state, Func<bool> enabled)
        {
            _state = state;
            _enabled = enabled;
            // Before the lighting (-10) and the drops (5), which read the fog (the drops close it in further in a blizzard).
            _before = ModCameras.OnBeforeRender(mod, "weather air", Before, -20);
            _after = ModCameras.OnAfterRender(mod, "weather air", After, -20);
        }

        /// <summary>The camera's cover, 0 open to 1 covered (OcclusionFeature.CoverOf; the plugin sets it).</summary>
        public Func<Camera, float> CoverOf;

        /// <summary>The fog end a camera got last (the self-test's), or -1.</summary>
        public float FogOf(Camera c) => c && _views.TryGetValue(c, out var v) ? v.Fog : -1f;

        private void Before(ModCamera c)
        {
            var cam = c.Camera;
            if (!cam) return;
            if (!_enabled() || !_state.Live || _state.Broken || !RenderSettings.fog) { if (_views.TryGetValue(cam, out var o)) o.Fog = -1f; return; }
            if (!_views.TryGetValue(cam, out var v)) { Prune(); _views[cam] = v = new View(); }
            float game = RenderSettings.fogEndDistance;   // as the game set it for this camera, a moment ago
            // Under cover (a tunnel, a roof straight overhead) the air is the same air without the rain's own haze in it; an
            // interior keeps the game's.
            float cover = CoverOf != null ? CoverOf(cam) : 0f;
            float target = c.InAmbientTrigger ? game : 3000f / Mathf.Max(0.3f, 3000f / Mathf.Max(1f, _state.FogEnd) - cover * _state.RainFog);
            float now = Time.unscaledTime;
            float dt = v.Last < 0f ? 0f : Mathf.Clamp(now - v.Last, 0f, 0.5f);
            v.Last = now;
            v.Fog = v.Fog < 0f ? target : Mathf.Lerp(v.Fog, target, 1f - Mathf.Exp(-dt / CoverEase));
            v.Was = game;
            v.Saved = true;
            RenderSettings.fogEndDistance = v.Fog;
            // The game's far plane for its own fog (WeatherSystem.cs:221-227), pushed out for ours.
            float far = Mathf.Min(10000f, v.Fog + 300f + Mathf.Max(0f, cam.transform.position.y * 10f));
            if (far > cam.farClipPlane) cam.farClipPlane = far;
        }

        private void After(ModCamera c)
        {
            var cam = c.Camera;
            if (!cam || !_views.TryGetValue(cam, out var v) || !v.Saved) return;
            v.Saved = false;
            RenderSettings.fogEndDistance = v.Was;   // the game's, for whatever reads it between cameras
        }

        private void Prune()
        {
            _gone.Clear();
            foreach (var k in _views.Keys) if (!k) _gone.Add(k);
            foreach (var k in _gone) _views.Remove(k);
        }

        public void Dispose()
        {
            _before?.Dispose();
            _after?.Dispose();
            _views.Clear();
        }
    }
}
