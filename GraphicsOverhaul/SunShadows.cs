// Graphics Overhaul: soft sun and moon shadows with contact shadows (the lighting plan's step 2b). The owner: "at specific
// angles, shadows have a lot of stairstepping", and a GI look: shadows sharp where a thing meets the ground and softer the
// farther they fall, as real sunlight casts them, with short contact shadows grounding small things.
// The mod's shader takes Unity's ScreenSpaceShadows slot (SunShadows.shader), which every shadowed directional light's
// cascades are collected through: a blocker search and a filter sized by the light's disc (0.53 degrees, the sun's and the
// moon's) and the blocker's distance, the cascades blended over the outer share of their split spheres, contact shadows
// marched toward the light through the depth buffer. The sun's and moon's maps get a finer resolution from Medium.
// Off: the slot and the lights go back to what they were, so the frame is the game's own.
using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using BepInEx.Logging;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaul
{
    /// <summary>The sun's and moon's soft shadows: samples per pixel, and the maps' resolution. Off: the game's own.</summary>
    public enum SunShadowQuality { Off, Low, Medium, High, Ultra }

    /// <summary>Contact shadows: the march's steps. Off: none.</summary>
    public enum ContactShadowQuality { Off, Low, Medium, High, Ultra }

    internal sealed class SunShadows : IDisposable
    {
        private static readonly int IdSun = Shader.PropertyToID("_GOSun"), IdTaps = Shader.PropertyToID("_GOSunTaps"),
            IdBias = Shader.PropertyToID("_GOSunBias"), IdContact = Shader.PropertyToID("_GOContact"), IdFilter = Shader.PropertyToID("_GOSunFilter");

        // Physical defaults (D70). The sun's disc is 0.53 degrees across, the full moon's 0.52.
        public float DiscDegrees = 0.53f;
        public float SizeScale = 1f;         // the disc x this (a look knob; 1 is physical)
        public float MinTexels = 1.5f;       // the filter's least radius, in the cascade's texels: under it a texel's steps show
        public float SearchMeters = 40f;     // the farthest blocker the search sizes a penumbra for (40 m: 37 cm across)
        public float BlendBand = 0.2f;       // the cascades blend over this outer share of each split sphere's radius
        public float NormalTexels = 1f;      // the receiver's offset along its normal at a grazing light, in texels
        public float DepthBias = 0.02f;      // a constant bias on top of the receiver's plane, m
        public float SlopeLimit = 8f;        // the receiver plane's steepest slope (depth over distance; 8 is 83 degrees)
        public float ContactLength = 0.5f;   // the contact march, m toward the light
        public float ContactThickness = 0.25f;   // what's behind a surface seen in the depth buffer counts as solid this deep
        public float ContactFar = 60f;       // the contact shadows fade out toward this distance from the camera, m
        // The filter's taps grow with a wide penumbra, to stay about 2 texels apart (farther, a texel's steps show through
        // as a ripple along the edge), up to this many times the level's.
        public float TapsMost = 2.5f;
        // The sun's and moon's caster bias while the mod reads their maps (below 0: the game's, 0.2). The game's pushes a
        // small thing's shadow several cm off it; the mod's read biases by the receiver's own plane instead.
        public float CasterBias = -1f;
        public int Debug = 0;                // the self-test's: SunShadows.shader's debug outputs
        public bool UnityRead = false;       // the self-test's: Unity's own PCF 7x7 from the mod's shader

        /// <summary>Gathers in the blocker search, beyond the five round the receiver.</summary>
        public static int SearchTaps(SunShadowQuality q) => q == SunShadowQuality.Low ? 6 : q == SunShadowQuality.Medium ? 10 : q == SunShadowQuality.High ? 16 : 24;
        /// <summary>Taps in the filter.</summary>
        public static int FilterTaps(SunShadowQuality q) => q == SunShadowQuality.Low ? 12 : q == SunShadowQuality.Medium ? 20 : q == SunShadowQuality.High ? 32 : 48;
        /// <summary>The sun's and moon's maps at least this (directional: High a 2048 atlas, VeryHigh 4096); the game's own
        /// setting if finer.</summary>
        public static LightShadowResolution MapFloor(SunShadowQuality q) => q == SunShadowQuality.Low ? LightShadowResolution.High : LightShadowResolution.VeryHigh;
        public static int ContactSteps(ContactShadowQuality q) => q == ContactShadowQuality.Low ? 8 : q == ContactShadowQuality.Medium ? 12 : q == ContactShadowQuality.High ? 16 : q == ContactShadowQuality.Ultra ? 24 : 0;

        private readonly ManualLogSource _log;
        private readonly SkyFeature _sky;
        private readonly ConfigEntry<SunShadowQuality> _quality;
        private readonly ConfigEntry<ContactShadowQuality> _contact;
        private readonly Dictionary<Light, (LightShadowResolution Res, float Bias)> _resWas = new Dictionary<Light, (LightShadowResolution, float)>();
        private readonly List<Light> _gone = new List<Light>();
        private bool _held, _warned;

        /// <summary>The mod's shader is in the slot.</summary>
        public bool Active => _held;

        public SunShadows(ManualLogSource log, SkyFeature sky, ConfigEntry<SunShadowQuality> quality, ConfigEntry<ContactShadowQuality> contact)
        {
            _log = log;
            _sky = sky;
            _quality = quality;
            _contact = contact;
        }

        public void Update()
        {
            var q = _quality.Value;
            var shader = _sky.SunShadowShader;
            bool usable = shader && shader.isSupported;
            if (q != SunShadowQuality.Off && !usable && !_warned)
            {
                _warned = true;
                _log.LogWarning($"Sun shadows: the shader is {(shader ? "not supported here" : "missing")}; the game's own shadows stay.");
            }
            if (q == SunShadowQuality.Off || !usable) { Release(); return; }
            if (!_held)
            {
                DeferredSlots.Take(this, BuiltinShaderType.ScreenSpaceShadows, shader, _log);
                _held = true;
            }
            float tanH = Mathf.Tan(0.5f * DiscDegrees * SizeScale * Mathf.Deg2Rad);
            Shader.SetGlobalVector(IdSun, new Vector4(UnityRead ? 0f : 1f, tanH, MinTexels, SearchMeters));
            Shader.SetGlobalVector(IdTaps, new Vector4(SearchTaps(q), FilterTaps(q), BlendBand, Mathf.Max(1, QualitySettings.shadowCascades)));
            Shader.SetGlobalVector(IdBias, new Vector4(NormalTexels, DepthBias, SlopeLimit, Debug));
            Shader.SetGlobalVector(IdFilter, new Vector4(0f, TapsMost, 0f, 0f));
            var cq = _contact.Value;
            Shader.SetGlobalVector(IdContact, new Vector4(ContactLength, ContactSteps(cq), ContactThickness, ContactFar));
            // The sun's and moon's maps: the level's floor, or the game's setting if finer.
            var floor = MapFloor(q);
            var game = (LightShadowResolution)(int)QualitySettings.shadowResolution;
            var res = game > floor ? game : floor;
            Hold(ModTime.Sun, res);
            Hold(ModTime.Moon, res);
            if (_resWas.Count > 2)
            {
                _gone.Clear();
                foreach (var l in _resWas.Keys) if (!l) _gone.Add(l);
                foreach (var l in _gone) _resWas.Remove(l);
            }
        }

        private void Hold(Light l, LightShadowResolution res)
        {
            if (!l) return;
            if (!_resWas.TryGetValue(l, out var was)) _resWas[l] = was = (l.shadowResolution, l.shadowBias);
            if (l.shadowResolution != res) l.shadowResolution = res;
            float bias = CasterBias >= 0f ? CasterBias : was.Bias;
            if (l.shadowBias != bias) l.shadowBias = bias;
        }

        private void Release()
        {
            if (_held)
            {
                DeferredSlots.Give(this, BuiltinShaderType.ScreenSpaceShadows);
                _held = false;
            }
            if (_resWas.Count == 0) return;
            foreach (var kv in _resWas) if (kv.Key) { kv.Key.shadowResolution = kv.Value.Res; kv.Key.shadowBias = kv.Value.Bias; }
            _resWas.Clear();
        }

        public void Dispose() => Release();
    }
}
