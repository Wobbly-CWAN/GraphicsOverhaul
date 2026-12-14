using System;
using System.Collections.Generic;
using System.Diagnostics;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaul
{
    /// <summary>How big the clouds' own buffer is, against the camera's.</summary>
    public enum CloudResolution
    {
        /// <summary>Drawn straight into the camera: sharpest, slowest.</summary>
        Full,
        /// <summary>A buffer half as wide and half as tall (a quarter of the pixels), laid over the sky.</summary>
        Half,
        /// <summary>A quarter as wide and tall: for slower graphics cards.</summary>
        Quarter,
    }

    /// <summary>
    /// The clouds (D64): 3D clouds built from spheres, managed by the mod (CloudField.cs), drawn over the overhaul's sky in
    /// each gameplay camera, with the game's own cloud cubemap left out for those cameras. Their mood (how many, how big,
    /// storms, packed into an overcast) follows the weather, which the game's fog tells apart, and changes every half hour within
    /// it. Only where the overhaul's sky is up; the main menu's camera isn't reached (the toolkit doesn't hook it), so it
    /// keeps the game's clouds.
    /// </summary>
    internal sealed class CloudsFeature : IDisposable
    {
        private static readonly int IdCloudsOn = Shader.PropertyToID("_GOCloudsOn");
        private static readonly int IdTime = Shader.PropertyToID("_GOTime");
        private static readonly int IdWind = Shader.PropertyToID("_GOWind");
        private static readonly int IdBuf = Shader.PropertyToID("_GOCloudBuf");
        private static readonly int IdViewProj = Shader.PropertyToID("_GOViewProj");
        private static readonly int IdZTest = Shader.PropertyToID("_GOZTest");
        private static readonly int IdOffscreen = Shader.PropertyToID("_GOOffscreen");

        private readonly ManualLogSource _log;
        private readonly SkyFeature _sky;
        private readonly ConfigEntry<bool> _enabled;
        private readonly ConfigEntry<CloudResolution> _resolution;
        private readonly Material _direct, _offscreen, _composite;
        private readonly CloudRenderer _drawDirect, _drawOffscreen;
        private readonly CloudField _field = new CloudField();
        private readonly CloudSky _moods = new CloudSky();
        private readonly Dictionary<Camera, View> _views = new Dictionary<Camera, View>();
        private readonly List<Camera> _dead = new List<Camera>();
        private readonly ModCameraHook _before, _after;
        private readonly Mesh _triangle;
        private readonly double _clock0;
        private bool _active;
        private Material _cloudless;   // the sky material while a camera with our clouds draws it

        // The light under the clouds (D61 step 2 starts here): an overcast or a storm dims the sun and softens its shadows,
        // and the clouds' glow (the overcast's haze colour) becomes the light all around. Applied per camera after the
        // game's own per-camera light, undone after it renders.
        // Compensate: the share of the sunlight the clouds take away that comes back as light from all around (about the
        // average N.L of a scene's surfaces, so the scene keeps its brightness but loses its contrast).
        private const float SunUnder = 0.45f, ShadowUnder = 0.3f, Compensate = 0.5f;
        private bool _shaded;
        private Light _shadedSun, _shadedMoon;
        private float _sunIntensity, _sunShadow, _moonIntensity, _moonShadow;
        private Color _ambientSky, _ambientEquator, _ambientGround;
        private float _drawMs;         // main-thread time of this frame's camera draws so far

        private sealed class View
        {
            public CommandBuffer Sky;      // at the camera's sky step: the clouds, or the composite of their buffer
            public CommandBuffer Buffer;   // run just before the camera renders: the clouds into Target
            public RenderTexture Target;
        }

        /// <summary>A mood to hold instead of the weather's (the self-test sets it).</summary>
        public CloudSky.Mood? Forced { get; set; }

        /// <summary>Jumps to the current weather's mood instead of easing into it (the self-test, after it sets a weather).</summary>
        public void Snap() => _moods.Snap();

        /// <summary>The weather as last read from the game's fog.</summary>
        public SkyWeather Weather { get; private set; }

        /// <summary>The mood being drawn.</summary>
        public CloudSky.Mood Mood => Forced ?? _moods.Current;

        /// <summary>Clouds in the field last frame.</summary>
        public int Count => _field.Visible.Count;

        /// <summary>Main-thread time the clouds took last frame (field update and every camera's draws), milliseconds.</summary>
        public float CpuMs { get; private set; }

        public CloudsFeature(BaseUnityPlugin mod, ManualLogSource log, SkyFeature sky, ConfigEntry<bool> enabled, ConfigEntry<CloudResolution> resolution)
        {
            _log = log;
            _sky = sky;
            _enabled = enabled;
            _resolution = resolution;
            var rng = new System.Random();
            _clock0 = rng.NextDouble() * 1e6;   // each session starts somewhere else in the moods
            _moods.Seed = (uint)rng.Next();
            _field.Seed = (uint)rng.Next();
            if (!sky.Ready || !sky.CloudShader || !sky.CompositeShader || !sky.CloudShader.isSupported || !sky.CompositeShader.isSupported)
            {
                _log.LogWarning("Clouds: shaders missing or unsupported; the game's clouds stay.");
                return;
            }
            _direct = new Material(sky.CloudShader) { name = "GraphicsOverhaul clouds", hideFlags = HideFlags.HideAndDontSave };
            _offscreen = new Material(sky.CloudShader) { name = "GraphicsOverhaul clouds (buffer)", hideFlags = HideFlags.HideAndDontSave };
            _offscreen.SetFloat(IdZTest, (float)CompareFunction.Always);
            _offscreen.SetFloat(IdOffscreen, 1f);
            _composite = new Material(sky.CompositeShader) { name = "GraphicsOverhaul cloud composite", hideFlags = HideFlags.HideAndDontSave };
            _drawDirect = new CloudRenderer(_direct);
            _drawOffscreen = new CloudRenderer(_offscreen) { Pass = 1 };
            _triangle = new Mesh { name = "GraphicsOverhaul full-screen triangle", hideFlags = HideFlags.HideAndDontSave };
            _triangle.vertices = new[] { new Vector3(-1f, -1f, 0f), new Vector3(3f, -1f, 0f), new Vector3(-1f, 3f, 0f) };
            _triangle.triangles = new[] { 0, 1, 2 };
            _triangle.bounds = new Bounds(Vector3.zero, Vector3.one * 1e6f);
            _before = ModCameras.OnBeforeRender(mod, "clouds", Before);
            _after = ModCameras.OnAfterRender(mod, "clouds", After);
            _log.LogInfo("Clouds: ready");
        }

        public bool Ready => _direct;

        /// <summary>The weather from the game's fog. Fog ends at 2000 m in clear weather, 800 in light fog, 200 in heavy
        /// fog and light rain, 150 in a thunderstorm; at 200, rain's fog is the grey-blue one, fog's a saturated blue.
        /// Holiday weathers (snow) read as rain or fog by the same rule. Between weathers the game eases its fog distance,
        /// so the reading passes through the ones between; the moods ease over a minute.</summary>
        internal static SkyWeather Classify(float fogEnd, Color fog)
        {
            if (fogEnd >= 1400f) return SkyWeather.Clear;
            if (fogEnd >= 500f) return SkyWeather.LightFog;
            if (fogEnd < 175f) return SkyWeather.Storm;
            float max = Mathf.Max(fog.r, Mathf.Max(fog.g, fog.b)), min = Mathf.Min(fog.r, Mathf.Min(fog.g, fog.b));
            float saturation = max > 1e-3f ? (max - min) / max : 0f;
            return saturation < 0.4f ? SkyWeather.Rain : SkyWeather.HeavyFog;
        }

        /// <summary>Called every frame from the plugin's Update, before the sky's (it sets the sky's storminess).</summary>
        public void Update()
        {
            var sw = Stopwatch.StartNew();
            float draws = _drawMs;   // last frame's cameras
            _drawMs = 0f;
            Prune();
            var viewer = FirstCamera();
            _active = Ready && _enabled.Value && _sky.Overhaul && viewer;
            if (!_active)
            {
                _sky.Storm = 0f;
                _sky.Overcast = 0f;
                CpuMs = 0f;
                return;
            }
            Weather = Classify(RenderSettings.fogEndDistance, _sky.GameFog);
            _moods.Update(Weather, _clock0 + Time.unscaledTimeAsDouble, Time.unscaledDeltaTime);
            var mood = Mood;
            _field.Density = mood.Density;
            _field.SizeBias = mood.Size;
            _field.HeightBias = mood.Height;
            _field.Storminess = mood.Storm;
            _field.Overcast = mood.Overcast;
            _sky.Overcast = mood.Overcast;   // the sky sets the global and greys its haze
            _sky.Storm = mood.Storm;
            float time = Time.time;
            _field.Update(viewer.transform.position, time);
            Shader.SetGlobalFloat(IdTime, time);
            Shader.SetGlobalVector(IdWind, new Vector4(_field.Wind.x, 0f, _field.Wind.y, 0f));
            CpuMs = (float)sw.Elapsed.TotalMilliseconds + draws;
            Report();
        }

        private static Camera FirstCamera()
        {
            Camera first = null;
            foreach (var c in ModCameras.All)
            {
                var cam = c.Camera;
                if (!cam || !cam.isActiveAndEnabled) continue;
                if (c.LocalPlayerId == 0) return cam;
                if (!first) first = cam;
            }
            return first;
        }

        private void Before(ModCamera c)
        {
            var cam = c.Camera;
            if (!cam) return;
            var sw = Stopwatch.StartNew();
            var view = ViewOf(cam);
            view.Sky.Clear();
            var sky = _sky.Swapped;
            if (!_active || !sky) return;
            var eye = cam.transform.position;
            var res = _resolution.Value;
            if (res == CloudResolution.Full)
            {
                _drawDirect.SetView(cam);
                _drawDirect.Fill(view.Sky, _field, eye);
            }
            else
            {
                // A packed overcast is big soft shapes covering the sky: a third of the size looks the same and costs much less;
                // a storm deck, dark and soft, a quarter.
                int div = res == CloudResolution.Quarter ? 4 : Mood.Overcast > 0.5f ? (Mood.Storm > 0.5f ? 4 : 3) : 2;
                int w = Mathf.Max(16, cam.pixelWidth / div), h = Mathf.Max(16, cam.pixelHeight / div);
                if (!view.Target || view.Target.width != w || view.Target.height != h)
                {
                    if (view.Target) { view.Target.Release(); UnityEngine.Object.Destroy(view.Target); }
                    view.Target = new RenderTexture(w, h, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
                    {
                        name = "GraphicsOverhaul clouds", filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp,
                        hideFlags = HideFlags.HideAndDontSave,
                    };
                    view.Target.Create();
                }
                // Drawn now, before the camera renders, with the camera's own view; then laid over its sky.
                var b = view.Buffer;
                b.Clear();
                b.SetRenderTarget(view.Target);
                b.ClearRenderTarget(true, true, Color.clear);
                b.SetGlobalMatrix(IdViewProj, CloudRenderer.BufferViewProj(cam));
                _drawOffscreen.SetView(cam);
                _drawOffscreen.Fill(b, _field, eye);
                Graphics.ExecuteCommandBuffer(b);
                view.Sky.SetGlobalTexture(IdBuf, view.Target);
                view.Sky.DrawMesh(_triangle, Matrix4x4.identity, _composite, 0, 0);
            }
            sky.SetFloat(IdCloudsOn, 1f);
            _cloudless = sky;
            if (!c.InAmbientTrigger) Shade();
            _drawMs += (float)sw.Elapsed.TotalMilliseconds;
        }

        private void After(ModCamera c)
        {
            Unshade();
            if (!_cloudless) return;
            _cloudless.SetFloat(IdCloudsOn, 0f);
            _cloudless = null;
        }

        private void Shade()
        {
            var mood = Mood;
            float dim = Mathf.Clamp01(Mathf.Max(mood.Overcast, mood.Storm));
            if (dim < 0.01f) return;
            _shaded = true;
            _shadedSun = ModTime.Sun;
            _shadedMoon = ModTime.Moon;
            if (_shadedSun)
            {
                _sunIntensity = _shadedSun.intensity; _sunShadow = _shadedSun.shadowStrength;
                _shadedSun.intensity = _sunIntensity * Mathf.Lerp(1f, SunUnder, dim);
                _shadedSun.shadowStrength = _sunShadow * Mathf.Lerp(1f, ShadowUnder, dim);
            }
            if (_shadedMoon)
            {
                _moonIntensity = _shadedMoon.intensity; _moonShadow = _shadedMoon.shadowStrength;
                _shadedMoon.intensity = _moonIntensity * Mathf.Lerp(1f, SunUnder, dim);
                _shadedMoon.shadowStrength = _moonShadow * Mathf.Lerp(1f, ShadowUnder, dim);
            }
            _ambientSky = RenderSettings.ambientSkyColor;
            _ambientEquator = RenderSettings.ambientEquatorColor;
            _ambientGround = RenderSettings.ambientGroundColor;
            // What the clouds took from the sun (or moon) comes back from every direction, coloured between the sunlight and
            // the overcast's haze (light scattered through the cloud).
            float lost = 0f;
            var tint = Color.white;
            var main = _shadedSun && _shadedSun.enabled ? _shadedSun : _shadedMoon;
            if (main)
            {
                float was = main == _shadedSun ? _sunIntensity : _moonIntensity;
                // A low sun lights level ground little anyway (by the sine of its height): give back only what it gave.
                float height = Mathf.Clamp01(-main.transform.forward.y * 1.4f + 0.05f);
                lost = (was - main.intensity) * height;
                tint = main.color;
            }
            var haze = _sky.Haze;
            if (haze != null)
            {
                var h = haze.Value;
                float peak = Mathf.Max(0.01f, Mathf.Max(h.r, Mathf.Max(h.g, h.b)));
                tint = Color.Lerp(tint, new Color(h.r / peak, h.g / peak, h.b / peak), 0.5f);
            }
            var add = tint * (lost * Compensate);
            add.a = 0f;
            RenderSettings.ambientSkyColor = _ambientSky + add;
            if (RenderSettings.ambientMode == AmbientMode.Trilight)
            {
                RenderSettings.ambientEquatorColor = _ambientEquator + add * 0.85f;
                RenderSettings.ambientGroundColor = _ambientGround + add * 0.6f;
            }
        }

        private void Unshade()
        {
            if (!_shaded) return;
            _shaded = false;
            if (_shadedSun) { _shadedSun.intensity = _sunIntensity; _shadedSun.shadowStrength = _sunShadow; }
            if (_shadedMoon) { _shadedMoon.intensity = _moonIntensity; _shadedMoon.shadowStrength = _moonShadow; }
            RenderSettings.ambientSkyColor = _ambientSky;
            RenderSettings.ambientEquatorColor = _ambientEquator;
            RenderSettings.ambientGroundColor = _ambientGround;
        }



        private View ViewOf(Camera cam)
        {
            if (_views.TryGetValue(cam, out var v)) return v;
            v = new View
            {
                Sky = new CommandBuffer { name = "GraphicsOverhaul clouds" },
                Buffer = new CommandBuffer { name = "GraphicsOverhaul cloud buffer" },
            };
            cam.AddCommandBuffer(CameraEvent.AfterSkybox, v.Sky);
            _views[cam] = v;
            return v;
        }

        /// <summary>Lets go of cameras that are gone (a scene change destroys them).</summary>
        private void Prune()
        {
            _dead.Clear();
            foreach (var kv in _views) if (!kv.Key) _dead.Add(kv.Key);
            foreach (var cam in _dead) { Free(_views[cam]); _views.Remove(cam); }
        }

        private static void Free(View v)
        {
            v.Sky.Release();
            v.Buffer.Release();
            if (v.Target) { v.Target.Release(); UnityEngine.Object.Destroy(v.Target); }
        }

        private float _reportSince = -1f;
        private double _cpuSum;
        private int _frames, _countSum;
        private bool _reported;

        /// <summary>Logs the clouds' main-thread cost over the first minute they're up.</summary>
        private void Report()
        {
            if (_reported) return;
            if (_reportSince < 0f) _reportSince = Time.realtimeSinceStartup;
            _cpuSum += CpuMs;
            _countSum += Count;
            _frames++;
            float span = Time.realtimeSinceStartup - _reportSince;
            if (span < 60f) return;
            _reported = true;
            _log.LogInfo($"Clouds: over {span:0} s, {_countSum / (float)_frames:0} clouds and {_cpuSum / _frames:0.00} ms of main thread a frame " +
                         $"(field update and every camera's draws); {_resolution.Value} resolution; weather {Weather}, mood {Mood}");
        }

        public void Dispose()
        {
            _before?.Dispose();
            _after?.Dispose();
            Unshade();
            if (_cloudless) _cloudless.SetFloat(IdCloudsOn, 0f);
            foreach (var kv in _views)
            {
                if (kv.Key) kv.Key.RemoveCommandBuffer(CameraEvent.AfterSkybox, kv.Value.Sky);
                Free(kv.Value);
            }
            _views.Clear();
            if (_direct) UnityEngine.Object.Destroy(_direct);
            if (_offscreen) UnityEngine.Object.Destroy(_offscreen);
            if (_composite) UnityEngine.Object.Destroy(_composite);
            if (_triangle) UnityEngine.Object.Destroy(_triangle);
        }
    }
}
