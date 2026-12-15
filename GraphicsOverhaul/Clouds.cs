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
    /// <summary>
    /// The clouds' quality, by graphics card (owner, 2026-12-14). Look-dev, sphere clouds, 1920x1080 on an RTX 3060 Ti:
    /// Low 1.7-1.9 ms, Medium 3.6-4.5, High 4.0-4.6; at 3440x1440 Medium 3.9-6.0 and High 10-11.
    /// </summary>
    public enum CloudQuality
    {
        /// <summary>Traced at half size each way, softer edges: older cards (a GTX 1050 Ti).</summary>
        Low,
        /// <summary>Traced at full size up to 1720x720 pixels, beyond that at half size with the edges traced again at full
        /// size: sharp, the default (an RTX 3060 Ti at 3440x1440).</summary>
        Medium,
        /// <summary>Traced at full size at any resolution: the fastest cards.</summary>
        High,
    }

    /// <summary>
    /// The clouds (D64): 3D clouds built from spheres (PuffClouds.cs), their moods from the weather (CloudMoods.cs), drawn over the overhaul's sky in
    /// each gameplay camera, with the game's own cloud cubemap left out for those cameras. Their mood (how many, how big,
    /// storms, packed into an overcast) follows the weather, which the game's fog tells apart, and changes every half hour within
    /// it. Only where the overhaul's sky is up; the main menu's camera isn't reached (the toolkit doesn't hook it), so it
    /// keeps the game's clouds.
    /// </summary>
    internal sealed partial class CloudsFeature : IDisposable
    {
        private static readonly int IdCloudsOn = Shader.PropertyToID("_GOCloudsOn");
        private static readonly int IdBuf = Shader.PropertyToID("_GOCloudBuf");

        private readonly ManualLogSource _log;
        private readonly SkyFeature _sky;
        private readonly ConfigEntry<bool> _enabled;
        private readonly ConfigEntry<CloudQuality> _quality;
        private readonly Material _composite, _puffMat;
        private readonly PuffRenderer _puffs;
        private readonly CloudSky _moods = new CloudSky();
        private CloudSky.Mood _lastMood;
        private bool _hadMood;
        // The game's weather last frame, and until when its last change still speeds the clouds up (unscaled seconds).
        private SkyWeather _lastWeather;
        private bool _hadWeather;
        private float _weatherShiftUntil = -1f;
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
            public CommandBuffer Sky;      // at the camera's sky step: the composite of the clouds' buffer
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

        /// <summary>The mood the drawn one eases toward (the weather's; the forced one when forced).</summary>
        public CloudSky.Mood MoodTarget => Forced ?? _moods.Toward;

        /// <summary>The kind of sky the weather is heading for (a name, for logs and tests).</summary>
        public string MoodKind => Forced != null ? "forced" : _moods.Target;

        /// <summary>Starts the blend into the next mood now and returns its kind (the self-test's explore, F10).</summary>
        public string NextMood() => _moods.Next(_clock0 + Time.unscaledTimeAsDouble);

        /// <summary>Sphere slots drawn for the last camera.</summary>
        public int Count => _puffs != null ? _puffs.Slots : 0;

        /// <summary>Main-thread time the clouds took last frame (field update and every camera's draws), milliseconds.</summary>
        public float CpuMs { get; private set; }

        public CloudsFeature(BaseUnityPlugin mod, ManualLogSource log, SkyFeature sky, ConfigEntry<bool> enabled, ConfigEntry<CloudQuality> quality)
        {
            _log = log;
            _sky = sky;
            _enabled = enabled;
            _quality = quality;
            var rng = new System.Random();
            _clock0 = rng.NextDouble() * 1e6;   // each session starts somewhere else in the moods
            _moods.Seed = (uint)rng.Next();
            ModConsole.Add(mod, "clouds", Usage, Command);
            if (!sky.Ready || !sky.CompositeShader || !sky.CompositeShader.isSupported || !sky.PuffShader || !sky.PuffShader.isSupported
                || !sky.PuffTrace || !SystemInfo.supportsComputeShaders)
            {
                _log.LogWarning($"Clouds: the clouds need {(sky.Ready ? "" : "the mod's shaders, ")}{(sky.CompositeShader && sky.CompositeShader.isSupported ? "" : "a supported composite shader, ")}" +
                                $"{(sky.PuffShader && sky.PuffShader.isSupported ? "" : "a supported light shader, ")}{(sky.PuffTrace ? "" : "the trace shader, ")}" +
                                $"{(SystemInfo.supportsComputeShaders ? "" : "compute shaders, ")}which this card or build lacks; the game's clouds stay.");
                return;
            }
            _composite = new Material(sky.CompositeShader) { name = "GraphicsOverhaul cloud composite", hideFlags = HideFlags.HideAndDontSave };
            _puffMat = new Material(sky.PuffShader) { name = "GraphicsOverhaul sphere clouds", hideFlags = HideFlags.HideAndDontSave };
            _puffs = new PuffRenderer(_puffMat, sky.PuffTrace) { Seed = (uint)rng.Next() % 100000u };
            ApplyQuality();
            // Set when the setting changes, not every frame, so a test can still set the renderer's fields itself.
            _quality.SettingChanged += (_, __) => ApplyQuality();
            _triangle = new Mesh { name = "GraphicsOverhaul full-screen triangle", hideFlags = HideFlags.HideAndDontSave };
            _triangle.vertices = new[] { new Vector3(-1f, -1f, 0f), new Vector3(3f, -1f, 0f), new Vector3(-1f, 3f, 0f) };
            _triangle.triangles = new[] { 0, 1, 2 };
            _triangle.bounds = new Bounds(Vector3.zero, Vector3.one * 1e6f);
            _before = ModCameras.OnBeforeRender(mod, "clouds", Before);
            _after = ModCameras.OnAfterRender(mod, "clouds", After);
            _log.LogInfo("Clouds: ready");
        }

        public bool Ready => _puffs != null;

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
            _sky.Overcast = mood.Overcast;   // the sky sets the global and greys its haze
            _sky.Storm = mood.Storm;
            // How fast the sky is changing (a whole change of weather eases over about a minute): the clouds evolve
            // faster while it does (owner).
            float dt = Time.deltaTime;
            float moved = Mathf.Abs(mood.Density - _lastMood.Density) + Mathf.Abs(mood.Storm - _lastMood.Storm)
                        + Mathf.Abs(mood.Overcast - _lastMood.Overcast) + 0.5f * Mathf.Abs(mood.Size - _lastMood.Size)
                        + 0.5f * Mathf.Abs(mood.Height - _lastMood.Height);
            float change = dt > 1e-4f && _hadMood ? Mathf.Min(moved / dt * _moods.Ease, 2f) : 0f;
            _lastMood = mood;
            _hadMood = true;
            // Only a change of the game's weather speeds them up, not the slow drift between moods within one
            // weather (owner). The mood eases over a minute, so the speed-up gets about three.
            if (_hadWeather && Weather != _lastWeather) _weatherShiftUntil = Time.unscaledTime + 3f * _moods.Ease;
            _lastWeather = Weather;
            _hadWeather = true;
            if (Time.unscaledTime > _weatherShiftUntil) change = 0f;
            _puffs.SetMood(mood.Density, mood.Size, mood.Height, mood.Storm, mood.Overcast, mood.Dark, mood.Wind);
            _puffs.Advance(dt, _clock0 + Time.timeAsDouble, change);
            CpuMs = (float)sw.Elapsed.TotalMilliseconds + draws;
            Report();
        }

        /// <summary>The clouds for one face of the sky capture (SkyCapture.cs), into target, with the screen's renderer and
        /// mood. Recorded into cb, which the capture runs from Update, before any camera draws: the renderer's buffers and
        /// globals are rebuilt by each camera's own record after it. False when the clouds aren't drawn.</summary>
        /// <summary>The density field's values as the shaders take them (the cloud shadows' map reads the same field).</summary>
        internal void FieldVectors(out Vector4 a, out Vector4 b, out Vector4 c, out Vector4 d) => _puffs.FieldVectors(out a, out b, out c, out d);
        /// <summary>How far the clouds have drifted with the wind, metres.</summary>
        internal Vector2 Drift => _puffs.Drift;
        /// <summary>The clouds' wind now (m/s in x and z), zero before they draw.</summary>
        internal Vector2 WindNow => _puffs != null ? _puffs.WindNow : Vector2.zero;

        /// <summary>The mod draws the clouds, so the capture can record them.</summary>
        internal bool CanCapture => _active && _puffs != null;

        internal bool RecordCapture(CommandBuffer cb, CloudView view, RenderTexture target)
        {
            if (!CanCapture) return false;
            int slots = _puffs.Slots;
            _puffs.Record(cb, view, target, target.width, target.height, 0);   // the coarsest spheres: a texel spans about 3 degrees
            _puffs.Slots = slots;   // the count the console shows stays the screen's
            return true;
        }

        /// <summary>The first gameplay camera (the first local player's), or null.</summary>
        internal static Camera Viewer() => FirstCamera();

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
            // Drawn now, before the camera renders, with the camera's own view, at its own size (the trace's size: ApplyQuality);
            // then laid over its sky.
            int w = Mathf.Max(16, cam.pixelWidth), h = Mathf.Max(16, cam.pixelHeight);
            Target(view, w, h);
            var b = view.Buffer;
            b.Clear();
            _puffs.Record(b, cam, cam.transform.position, view.Target, w, h);
            Graphics.ExecuteCommandBuffer(b);
            view.Sky.SetGlobalTexture(IdBuf, view.Target);
            view.Sky.DrawMesh(_triangle, Matrix4x4.identity, _composite, 0, 0);
            sky.SetFloat(IdCloudsOn, 1f);
            _cloudless = sky;
            if (!c.InAmbientTrigger && !_sky.LightOwned) Shade();   // the lighting (Lighting.cs) owns the sun and ambient when it's on
            _drawMs += (float)sw.Elapsed.TotalMilliseconds;
        }

        private static void Target(View view, int w, int h)
        {
            if (view.Target && view.Target.width == w && view.Target.height == h) return;
            if (view.Target) { view.Target.Release(); UnityEngine.Object.Destroy(view.Target); }
            view.Target = new RenderTexture(w, h, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
            {
                name = "GraphicsOverhaul clouds", filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave,
            };
            view.Target.Create();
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
            PassOrder.Place(cam, CameraEvent.AfterSkybox, v.Sky, PassOrder.Rank.Clouds);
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
        private int _frames;
        private long _countSum;   // a long: the spheres renderer counts its slots, which overflowed an int within a minute
        private bool _reported;

        /// <summary>The sphere renderer's settings for the quality (see <see cref="CloudQuality"/>).</summary>
        private void ApplyQuality()
        {
            var q = _quality.Value;
            _puffs.TraceScale = q == CloudQuality.High ? 1f : q == CloudQuality.Low ? 0.5f : 0f;   // 0: the pixel budget
            _puffs.Refine = q == CloudQuality.Medium;
        }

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
            _log.LogInfo($"Clouds: over {span:0} s, {_countSum / (float)_frames:0} sphere slots and {_cpuSum / _frames:0.00} ms of main thread a frame " +
                         $"(field update and every camera's draws); {_quality.Value} quality; weather {Weather}, mood {MoodKind}: {Mood}");
        }

        public void Dispose()
        {
            _before?.Dispose();
            _after?.Dispose();
            Unshade();
            if (_cloudless) _cloudless.SetFloat(IdCloudsOn, 0f);
            foreach (var kv in _views)
            {
                PassOrder.Remove(kv.Key, CameraEvent.AfterSkybox, kv.Value.Sky);
                Free(kv.Value);
            }
            _views.Clear();
            if (_composite) UnityEngine.Object.Destroy(_composite);
            if (_puffMat) UnityEngine.Object.Destroy(_puffMat);
            _puffs?.Dispose();
            if (_triangle) UnityEngine.Object.Destroy(_triangle);
        }
    }
}
