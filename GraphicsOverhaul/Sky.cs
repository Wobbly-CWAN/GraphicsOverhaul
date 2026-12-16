using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using ModdingToolkit;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaul
{
    /// <summary>What the sky shows.</summary>
    public enum SkyMode
    {
        /// <summary>The game's own sky, untouched.</summary>
        Game,
        /// <summary>The game's sky drawn by the mod's copy of its shader. Looks the same as Game; the self-test compares the two.</summary>
        Port,
        /// <summary>The overhaul's sky: scattered sunlight and moonlight, lit clouds, a bright sun.</summary>
        Overhaul,
    }

    /// <summary>
    /// The sky (D61 step 1). The mod swaps the shader of the game's own sky material (the day-night cycle's clone, one per
    /// scene) for Shaders/Sky.shader, which keeps the game's property names, so the cycle keeps driving it: time of day,
    /// sun direction, stars, clouds, and the weather through _FogFill and the fog colour. Only skies drawn with the game's
    /// WobblySkybox shader are swapped; Space's sky is left alone for now. The scattered-light lookup (SkyLut.shader) is
    /// redrawn when the sun's height changes, and in Overhaul each camera's fog colour becomes the new sky's horizon,
    /// so distant ground and sea fade into the haze the sky fades into at the horizon.
    /// </summary>
    internal sealed class SkyFeature : IDisposable
    {
        private const string GameShader = "WobblyLife/Custom/WobblySkybox";
        private const string BundleResource = "graphicsoverhaul-shaders";
        private const int LutW = 128, LutH = 66, LutRows = 64;   // SkyCommon.cginc: GO_LUT_W, GO_LUT_H, GO_LUT_ROWS
        private const int MiscHaze = 5;                            // GO_MISC_HAZE

        private static readonly int IdMode = Shader.PropertyToID("_GOMode");
        private static readonly int IdLut = Shader.PropertyToID("_GOSkyLut");
        private static readonly int IdExposure = Shader.PropertyToID("_GOExposure");
        private static readonly int IdSaturation = Shader.PropertyToID("_GOSaturation");
        private static readonly int IdSunDir = Shader.PropertyToID("_GOSunDir");
        private static readonly int IdLight = Shader.PropertyToID("_LightTransformMatrix");
        private static readonly int IdFogFill = Shader.PropertyToID("_FogFill");
        private static readonly int IdHaze = Shader.PropertyToID("_GOHaze");
        private static readonly int IdMieScale = Shader.PropertyToID("_GOMieScale");
        private static readonly int IdMieG = Shader.PropertyToID("_GOMieG");
        private static readonly int IdSunLight = Shader.PropertyToID("_GOSunLight");
        private static readonly int IdMoonLight = Shader.PropertyToID("_GOMoonLight");
        private static readonly int IdStorm = Shader.PropertyToID("_GOStorm");
        private static readonly int IdNightSky = Shader.PropertyToID("_GONightSky");
        private static readonly Vector4 SunLight = new Vector4(20f, 20f, 20f, 0f);          // SkyLut.shader's defaults
        private static readonly Vector4 MoonLight = new Vector4(0.4f, 0.5f, 0.76f, 0f);

        private readonly ManualLogSource _log;
        private readonly ConfigEntry<SkyMode> _mode;
        private AssetBundle _bundle;
        private Shader _sky, _lutShader;
        private Material _lutMat;
        private RenderTexture _lut;
        private Material _swapped;   // the game's sky material while it wears our shader
        private Shader _swappedFrom;
        private float _lutSunY = float.NaN, _lutHaze = float.NaN;
        private int _lutVersion, _readVersion = -1;
        private bool _readbackPending;
        private float _haze, _saturation = 1.7f;
        private Color _hazeLinear;
        private bool _horizonValid;
        private float _exposure = 1.5f;
        private ModCameraHook _fogBefore, _fogAfter;
        private bool _fogSaved;
        private Color _fogWas;

        /// <summary>Saturation of the mapped sky.</summary>
        public float Saturation = 1.7f;

        /// <summary>Storminess, 0 to 1 (set by the clouds).</summary>
        public float Storm;

        /// <summary>How packed into an overcast the clouds are, 0 to 1 (set by the clouds): it greys the haze, so the lookup
        /// is redrawn when it changes.</summary>
        public float Overcast;
        private float _lutOvercast = float.NaN, _lutStorm = float.NaN, _lutMoon = float.NaN;
        /// <summary>The self-test's: the moon's light into the lookup times this (1: today's, brighter than real; about 1e-4 is
        /// the full moon's 0.32 lux).</summary>
        internal float MoonLightScale = 1f;
        private static readonly int IdOvercast = Shader.PropertyToID("_GOOvercast");

        /// <summary>The cloud shaders, from the same bundle (null when missing).</summary>
        public Shader CompositeShader { get; private set; }
        public Shader PuffShader { get; private set; }
        public ComputeShader PuffTrace { get; private set; }
        /// <summary>The lighting's shaders, from the same bundle (null when missing): XeGTAO and the compose pass.</summary>
        public ComputeShader GtaoCompute { get; private set; }
        public Shader ComposeShader { get; private set; }
        /// <summary>The sky capture's passes (SkyCapture.shader), kept out of the sky's own material.</summary>
        public Shader CaptureShader { get; private set; }
        /// <summary>Unity's deferred lighting shader with the cloud shadows' term (DeferredShading.shader).</summary>
        public Shader DeferredShader { get; private set; }
        /// <summary>Unity's deferred reflections shader, adding nothing under the linear lighting (DeferredReflections.shader).</summary>
        public Shader DeferredReflShader { get; private set; }
        /// <summary>The linear lighting's compose and encode (Linear.shader, step 1g's option (B)).</summary>
        public Shader LinearShader { get; private set; }
        public Shader MeterShader { get; private set; }
        /// <summary>The lens bloom on the physical model (LensBloom.shader).</summary>
        public Shader LensBloomShader { get; private set; }
        /// <summary>The flame particles at their class's luminance (EmitParticle.shader, Emission.cs).</summary>
        public Shader EmitParticleShader { get; private set; }
        public Shader EmitButtonShader { get; private set; }
        public Shader PrecipShader { get; private set; }
        public Shader PrecipHeightShader { get; private set; }
        public Shader OcclusionToolsShader { get; private set; }
        public Shader LampCubeShader { get; private set; }
        public Shader WetShader { get; private set; }
        public Shader SnowShader { get; private set; }
        public Shader SnowShellShader { get; private set; }
        /// <summary>The cloud shadows' map (CloudShadow.compute).</summary>
        public ComputeShader ShadowCompute { get; private set; }
        /// <summary>The screen-space GI's kernels (Ssgi.compute) and its full-resolution passes (Ssgi.shader).</summary>
        public ComputeShader SsgiCompute { get; private set; }
        /// <summary>The ground's memory (Accumulation.cs): its step, commit and view kernels.</summary>
        public ComputeShader AccumulationCompute { get; private set; }
        public Shader SsgiShader { get; private set; }
        /// <summary>The sky's visibility over the height field's coarse tiles (SkyVis.compute, step 2a).</summary>
        public ComputeShader SkyVisCompute { get; private set; }
        /// <summary>The interior probes' capture and their reduce and relight (step 6, InteriorLight.cs).</summary>
        public Shader InteriorCaptureShader { get; private set; }
        public ComputeShader InteriorCompute { get; private set; }
        /// <summary>Texel copies out of a camera's G-buffer and depth through named globals (GBufferCopy.shader), for captures
        /// that read them back (the self-test's gi-b, the bake's G-buffer cube).</summary>
        public Shader GBufferCopyShader { get; private set; }
        /// <summary>The sun's and moon's soft shadow mask, for the ScreenSpaceShadows slot (SunShadows.shader, step 2b).</summary>
        public Shader SunShadowShader { get; private set; }
        /// <summary>The self-test's: the shadow constants and the cascade atlas's size, copied out (SunShadowProbe.compute).</summary>
        public ComputeShader SunShadowProbe { get; private set; }

        /// <summary>The game's own fog colour as it last set it for a camera, before the mod's fog: with the fog distance it
        /// tells the weathers apart.</summary>
        public Color GameFog { get; private set; } = new Color(0.17f, 0.68f, 1f);

        /// <summary>True while the overhaul's sky is up (mode Overhaul and a sky swapped).</summary>
        public bool Overhaul => _swapped && _mode.Value == SkyMode.Overhaul;

        /// <summary>Sky.shader's _GONightSky default, added to the haze as the shader adds it.</summary>
        internal static readonly Color NightSky = new Color(0.002f, 0.0035f, 0.009f, 0f);   // owner: darker at night

        // ---- for the lighting (Lighting.cs), which reads the same lookup so the world is lit in the sky's colours ----
        /// <summary>The sky lookup (SkyCommon.cginc's layout), or null before the first draw.</summary>
        internal RenderTexture Lut => _lut && _lut.IsCreated() ? _lut : null;
        /// <summary>Set by the lighting for the camera being drawn: it owns the sun, the moon and the ambient, so the clouds'
        /// old even dimming (CloudsFeature.Shade) stands aside.</summary>
        internal bool LightOwned;
        /// <summary>Goes up each time the lookup is redrawn.</summary>
        internal int LutVersion => _lutVersion;
        /// <summary>The direction towards the sun the lookup was last drawn for (its azimuth is applied when reading).</summary>
        internal Vector3 SunDir { get; private set; } = Vector3.up;
        /// <summary>The sky's exposure and saturation this frame (ToScreen's arguments).</summary>
        internal float ExposureNow => _exposure;
        private float _cameraScale = 1f;
        /// <summary>The exposure the camera being drawn takes (the time of day's x the lighting's per-camera ratio).</summary>
        internal float ExposureCam => _exposure * _cameraScale;

        /// <summary>The camera's exposure as a ratio to the time of day's, for the sky, the clouds and the fog colour (the
        /// lighting sets it in its hook and puts 1 back after the camera; the sky capture, outside the hooks, sees 1).</summary>
        internal void SetCameraScale(float r)
        {
            _cameraScale = r;
            if (_swapped) _swapped.SetFloat(IdExposure, _exposure * r);   // a material value: a global alone wouldn't reach the skybox
            Shader.SetGlobalFloat(IdExposure, _exposure * r);
        }
        internal float SaturationNow => _saturation;
        /// <summary>The weather's haze, 0 in clear air to 1 in thick fog or rain: the weather state's Air group (the lighting
        /// reads it here), else the game's fog fill.</summary>
        internal float HazeAmount => _haze;

        /// <summary>The weather that's here (WeatherState.cs): its Air group owns the haze. The plugin sets it.</summary>
        internal WeatherState Weather;

        public SkyFeature(BaseUnityPlugin mod, ManualLogSource log, ConfigEntry<SkyMode> mode)
        {
            _log = log;
            _mode = mode;
            LoadShaders();
            if (!Ready) return;
            _fogBefore = ModCameras.OnBeforeRender(mod, "sky fog", FogBefore);
            _fogAfter = ModCameras.OnAfterRender(mod, "sky fog", FogAfter);
        }

        /// <summary>True when the shaders loaded and run on this GPU.</summary>
        public bool Ready => _sky && _lutShader && _sky.isSupported && _lutShader.isSupported;

        /// <summary>The material wearing the mod's sky shader, or null.</summary>
        public Material Swapped => _swapped;

        private void LoadShaders()
        {
            using (var stream = typeof(SkyFeature).Assembly.GetManifestResourceStream(BundleResource))
            {
                if (stream == null) { _log.LogWarning("Sky: this build has no shaders built in; the game's sky stays."); return; }
                var bytes = new byte[stream.Length];
                int read = 0;
                while (read < bytes.Length) { int n = stream.Read(bytes, read, bytes.Length - read); if (n <= 0) break; read += n; }
                _bundle = AssetBundle.LoadFromMemory(bytes);
            }
            if (!_bundle) { _log.LogWarning("Sky: the shader bundle didn't load (built for another Unity version?); the game's sky stays."); return; }
            foreach (var s in _bundle.LoadAllAssets<Shader>())
            {
                if (s.name == "GraphicsOverhaul/Sky") _sky = s;
                else if (s.name == "Hidden/GraphicsOverhaul/SkyLut") _lutShader = s;
                else if (s.name == "Hidden/GraphicsOverhaul/CloudComposite") CompositeShader = s;
                else if (s.name == "Hidden/GraphicsOverhaul/Puffs") PuffShader = s;
                else if (s.name == "Hidden/GraphicsOverhaul/AoCompose") ComposeShader = s;
                else if (s.name == "Hidden/GraphicsOverhaul/SkyCapture") CaptureShader = s;
                else if (s.name == "Hidden/GraphicsOverhaul/DeferredShading") DeferredShader = s;
                else if (s.name == "Hidden/GraphicsOverhaul/DeferredReflections") DeferredReflShader = s;
                else if (s.name == "Hidden/GraphicsOverhaul/Linear") LinearShader = s;
                else if (s.name == "Hidden/GraphicsOverhaul/Meter") MeterShader = s;
                else if (s.name == "Hidden/GraphicsOverhaul/LensBloom") LensBloomShader = s;
                else if (s.name == "Hidden/GraphicsOverhaul/EmitParticle") EmitParticleShader = s;
                else if (s.name == "Hidden/GraphicsOverhaul/EmitButton") EmitButtonShader = s;
                else if (s.name == "Hidden/GraphicsOverhaul/Precip") PrecipShader = s;
                else if (s.name == "Hidden/GraphicsOverhaul/PrecipHeight") PrecipHeightShader = s;
                else if (s.name == "Hidden/GraphicsOverhaul/OcclusionTools") OcclusionToolsShader = s;
                else if (s.name == "Hidden/GraphicsOverhaul/LampCube") LampCubeShader = s;
                else if (s.name == "Hidden/GraphicsOverhaul/Wet") WetShader = s;
                else if (s.name == "Hidden/GraphicsOverhaul/Snow") SnowShader = s;
                else if (s.name == "Hidden/GraphicsOverhaul/SnowShell") SnowShellShader = s;
                else if (s.name == "Hidden/GraphicsOverhaul/Ssgi") SsgiShader = s;
                else if (s.name == "Hidden/GraphicsOverhaul/GBufferCopy") GBufferCopyShader = s;
                else if (s.name == "Hidden/GraphicsOverhaul/InteriorCapture") InteriorCaptureShader = s;
                else if (s.name == "Hidden/GraphicsOverhaul/SunShadows") SunShadowShader = s;
            }
            foreach (var c in _bundle.LoadAllAssets<ComputeShader>())
            {
                if (c.name == "PuffTrace") PuffTrace = c;
                else if (c.name == "Gtao") GtaoCompute = c;
                else if (c.name == "CloudShadow") ShadowCompute = c;
                else if (c.name == "Ssgi") SsgiCompute = c;
                else if (c.name == "SkyVis") SkyVisCompute = c;
                else if (c.name == "InteriorProbes") InteriorCompute = c;
                else if (c.name == "Accumulation") AccumulationCompute = c;
                else if (c.name == "SunShadowProbe") SunShadowProbe = c;
            }
            if (!Ready)
            {
                _log.LogWarning($"Sky: shaders missing or unsupported (sky {(_sky ? _sky.isSupported.ToString() : "missing")}, " +
                                $"lookup {(_lutShader ? _lutShader.isSupported.ToString() : "missing")}); the game's sky stays.");
                return;
            }
            _lutMat = new Material(_lutShader) { name = "GraphicsOverhaul sky lookup", hideFlags = HideFlags.HideAndDontSave };
            _log.LogInfo("Sky: shaders loaded");
        }

        /// <summary>Called every frame from the plugin's Update.</summary>
        public void Update()
        {
            if (!Ready) return;
            var current = RenderSettings.skybox;
            // The scene changed (its clone is gone) or something else replaced the sky: let go of the old one.
            if ((object)_swapped != null && (!_swapped || current != _swapped)) Release();
            if (_mode.Value == SkyMode.Game) { Release(); return; }
            if ((object)_swapped == null && current && current.shader && current.shader.name == GameShader)
            {
                _swappedFrom = current.shader;
                current.shader = _sky;   // property values carry over by name
                _swapped = current;
                _lutSunY = float.NaN;
            }
            if (!_swapped) return;
            bool overhaul = _mode.Value == SkyMode.Overhaul;
            _swapped.SetFloat(IdMode, overhaul ? 1f : 0f);
            if (overhaul) UpdateLookup();
        }

        private void UpdateLookup()
        {
            if (!_lut || !_lut.IsCreated())
            {
                if (_lut) _lut.Release();
                _lut = new RenderTexture(LutW, LutH, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
                {
                    name = "GraphicsOverhaul sky lookup", filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp,
                    hideFlags = HideFlags.HideAndDontSave,
                };
                _lut.Create();
                _lutSunY = float.NaN;
            }
            var sun = SunDirection();
            SunDir = sun;
            // The weather: haze, 0 in clear air (fog from 2000 m) to 1 in thick fog or rain (200 m). The weather state's Air group
            // owns it (eased with the rest of the weather); without the state, the game's fog fill (from its eased fog distance).
            _haze = Weather != null && Weather.Live ? Weather.Haze : Mathf.Clamp01(_swapped.GetFloat(IdFogFill));
            _saturation = Mathf.Lerp(Saturation, 0.7f, _haze);
            // Only the sun's height and the haze change the lookup (it's stored relative to the sun's azimuth). 0.001 is about
            // 0.06 degrees.
            Shader.SetGlobalFloat(IdOvercast, Overcast);
            Shader.SetGlobalFloat(IdStorm, Storm);   // the lookup's wet grey
            if (float.IsNaN(_lutSunY) || Mathf.Abs(sun.y - _lutSunY) > 0.001f || Mathf.Abs(_haze - _lutHaze) > 0.01f
                || Mathf.Abs(Overcast - _lutOvercast) > 0.01f || Mathf.Abs(Storm - _lutStorm) > 0.01f || MoonLightScale != _lutMoon)
            {
                _lutMat.SetVector(IdSunDir, sun);
                _lutMat.SetFloat(IdMieScale, 1f + 19f * Mathf.Pow(_haze, 1.5f));   // thicker air: a whiter sky, a wider glow
                _lutMat.SetFloat(IdMieG, 0.8f - 0.15f * _haze);
                _lutMat.SetVector(IdSunLight, SunLight * (1f - 0.5f * _haze));      // the overcast dims the light
                _lutMat.SetVector(IdMoonLight, MoonLight * (MoonLightScale * (1f - 0.5f * _haze)));
                _lutMoon = MoonLightScale;
                Graphics.Blit(null, _lut, _lutMat);
                CountRedraw();
                _lutSunY = sun.y;
                _lutHaze = _haze;
                _lutOvercast = Overcast;
                _lutStorm = Storm;
                _lutVersion++;
            }
            if (!_readbackPending && _readVersion != _lutVersion) RequestHaze();
            _exposure = Exposure(Mathf.Asin(Mathf.Clamp(sun.y, -1f, 1f)) * Mathf.Rad2Deg);
            _swapped.SetTexture(IdLut, _lut);
            _swapped.SetFloat(IdExposure, _exposure);
            _swapped.SetFloat(IdSaturation, _saturation);
            _swapped.SetFloat(IdHaze, _haze);
            _swapped.SetFloat(IdStorm, Storm);
            // The same state as globals, for the clouds (Puffs.shader declares none of these as material properties).
            Shader.SetGlobalTexture(IdLut, _lut);
            Shader.SetGlobalVector(IdSunDir, sun);
            Shader.SetGlobalFloat(IdHaze, _haze);
            Shader.SetGlobalFloat(IdStorm, Storm);
            Shader.SetGlobalFloat(IdExposure, _exposure);
            Shader.SetGlobalFloat(IdSaturation, _saturation);
            Shader.SetGlobalVector(IdNightSky, NightSky);
        }

        private float _redrawSince = -1f;
        private int _redraws;
        private bool _redrawsLogged;

        /// <summary>Logs how often the lookup is redrawn over the first minute (a cost for the Light preset to weigh).</summary>
        private void CountRedraw()
        {
            if (_redrawsLogged) return;
            if (_redrawSince < 0f) _redrawSince = Time.realtimeSinceStartup;
            _redraws++;
            float span = Time.realtimeSinceStartup - _redrawSince;
            if (span < 60f) return;
            _redrawsLogged = true;
            _log.LogInfo($"Sky: the lookup was redrawn {_redraws} times in {span:0} s ({_redraws / span:0.0} a second)");
        }

        /// <summary>The direction towards the sun: the game's sky gets its light transform every frame, and draws the sun
        /// against its forward axis.</summary>
        private Vector3 SunDirection()
        {
            Vector3 fwd = _swapped.GetMatrix(IdLight).GetColumn(2);
            if (fwd.sqrMagnitude < 0.25f)
            {
                var light = ModTime.Sun;
                fwd = light ? light.transform.forward : Vector3.down;
            }
            return (-fwd).normalized;
        }

        /// <summary>Exposure by the sun's height in degrees: brighter through dusk, the blue hour and the night, so they read
        /// as evening light and a navy night rather than black.</summary>
        internal static float Exposure(float sunElevation)
        {
            float[] e = { -90f, -18f, -10f, -4f, 2f, 15f, 90f };
            float[] v = { 0.5f, 0.6f, 1.6f, 4.0f, 3.0f, 1.6f, 1.5f };   // night: much darker (owner, twice)
            if (sunElevation <= e[0]) return v[0];
            for (int i = 1; i < e.Length; i++)
                if (sunElevation <= e[i]) return Mathf.Lerp(v[i - 1], v[i], (sunElevation - e[i - 1]) / (e[i] - e[i - 1]));
            return v[v.Length - 1];
        }

        /// <summary>Sky.shader's ToScreen: linear light to the game's gamma-space colour.</summary>
        internal static Color ToScreen(Color linear, float exposure, float saturation)
        {
            float r = 1f - Mathf.Exp(-Mathf.Max(linear.r, 0f) * exposure);
            float g = 1f - Mathf.Exp(-Mathf.Max(linear.g, 0f) * exposure);
            float b = 1f - Mathf.Exp(-Mathf.Max(linear.b, 0f) * exposure);
            float lum = 0.2126f * r + 0.7152f * g + 0.0722f * b;
            r = Mathf.Max(0f, lum + (r - lum) * saturation);
            g = Mathf.Max(0f, lum + (g - lum) * saturation);
            b = Mathf.Max(0f, lum + (b - lum) * saturation);
            const float inv = 1f / 2.2f;
            return new Color(Mathf.Pow(r, inv), Mathf.Pow(g, inv), Mathf.Pow(b, inv), 1f);
        }

        /// <summary>Reads the haze colour back from the lookup (one pixel), for the fog; again whenever the lookup was redrawn
        /// since.</summary>
        private void RequestHaze()
        {
            if (!SystemInfo.supportsAsyncGPUReadback) return;
            _readbackPending = true;
            _readVersion = _lutVersion;
            AsyncGPUReadback.Request(_lut, 0, MiscHaze, 1, LutRows, 1, 0, 1, TextureFormat.RGBAFloat, r =>
            {
                _readbackPending = false;
                if (r.hasError) return;
                NativeArray<Color> data = r.GetData<Color>();
                if (data.Length < 1) return;
                _hazeLinear = data[0];
                _horizonValid = true;
            });
        }

        /// <summary>The overhaul sky's haze (its sea line), as Sky.shader draws it, or null when there is none yet.</summary>
        public Color? Haze => _horizonValid && _swapped && _mode.Value == SkyMode.Overhaul
            ? ToScreen(_hazeLinear + NightSky, ExposureCam, _saturation) : (Color?)null;

        private void FogBefore(ModCamera c)
        {
            if (!c.InAmbientTrigger) GameFog = RenderSettings.fogColor;
            var h = Haze;
            if (h == null || c.InAmbientTrigger) return;
            _fogWas = RenderSettings.fogColor;
            _fogSaved = true;
            RenderSettings.fogColor = h.Value;   // the sky's sea line, in every weather (the sky closes into it in thick fog)
        }

        private void FogAfter(ModCamera c)
        {
            if (!_fogSaved) return;
            _fogSaved = false;
            RenderSettings.fogColor = _fogWas;
        }

        /// <summary>Gives the game's sky its own shader back.</summary>
        private void Release()
        {
            if (_swapped && _swappedFrom) _swapped.shader = _swappedFrom;
            _swapped = null;
            _swappedFrom = null;
            _horizonValid = false;
        }

        public void Dispose()
        {
            Release();
            _fogBefore?.Dispose();
            _fogAfter?.Dispose();
            if (_lut) { _lut.Release(); UnityEngine.Object.Destroy(_lut); }
            if (_lutMat) UnityEngine.Object.Destroy(_lutMat);
            if (_bundle) _bundle.Unload(true);
        }
    }
}
