using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using ModdingToolkit;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaul
{
    /// <summary>
    /// The light model (D61 step 2; the lighting plan's step 1b): the sun, the moon and the sky's ambient all come from the
    /// sky lookup the sky is drawn with, so the world is lit in the sky's colours at every moment.
    ///   - One exposure rule for all of them (the white card, research.md section 3): each light is set so a white card facing
    ///     it shows what the sky's own curve (Sky.ToScreen) shows for the same light.
    ///   - The ambient is the sky's radiance as L2 spherical harmonics, in Custom ambient mode per camera (Unity ignores a
    ///     written probe in Flat mode; run A's T2), with the ground's bounce below the horizon and a starlight floor at night.
    ///   - Packed clouds blend the sky toward an overcast dome (brighter overhead, tinted like the sky's haze) and take the sun's
    ///     direct light. That replaces the clouds' even dimming (CloudsFeature.Shade) until the cloud shadows (step 1e).
    ///   - The mod owns the sun's and moon's shadows (D68): full strength wherever there is direct light.
    ///   - Indoors (the game's ambient areas, or its indoor flag in buildings without one; T10) the lighting fades back to the
    ///     game's own, at the game's own rate.
    /// Only where the overhaul sky is up. HDR is forced on while it lights a camera (D68).
    /// </summary>
    internal sealed class LightingFeature : IDisposable
    {
        // The game eases each player's light toward its target at this rate (DayNightCycle: Lerp by deltaTime x 2).
        private const float FadeRate = 2f;

        // Tunables, picked from contact sheets (research.md section 3; how dark nights get is the owner's call 7).
        public float GroundAlbedo = 0.3f;        // the ground's mean reflectance, for the bounce from below
        public float OvercastTransmit = 0.35f;   // the share of the sun and sky that reaches the ground through a full overcast
        public float SunUnderOvercast = 0.1f;    // the sun's direct light left under a full overcast (until the cloud shadows)
        public float NightFloor = 1f;            // times SkyFeature.NightSky: the starlight and airglow in the ambient
        public float SunScale = 1f, MoonScale = 1f, AmbientScale = 1f;

        // The lookup: SkyCommon.cginc's layout (rows 0-63 radiance by azimuth from the sun and elevation; row 64 single values).
        private const int LutW = 128, LutH = 66, LutRows = 64, MiscSun = 0, MiscMoon = 1, MiscHaze = 5;
        // The sampling grid over the sky: azimuths 0..pi from the sun (mirrored, the sky is symmetric about the sun's plane)
        // by elevations 0..pi/2. Spherical harmonics of order 2 need no more.
        private const int Az = 32, El = 16;
        private const float RecomputeEvery = 0.25f;

        private readonly BaseUnityPlugin _mod;
        private readonly ManualLogSource _log;
        private readonly SkyFeature _sky;
        private readonly ConfigEntry<bool> _enabled;
        private readonly ModCameraHook _before, _after;

        private Color[] _lutData;
        private int _lutDataVersion = -1, _requestedVersion = -1;
        private bool _readbackPending;
        private float _lastCompute = -1f;
        private int _computedVersion = -1;

        // Shapes that don't depend on the sun's azimuth, built once: unit radiance over the lower hemisphere, over the upper
        // one, and the overcast dome (CIE standard overcast sky, the zenith 3x the horizon), with their up-facing irradiance.
        private SphericalHarmonicsL2 _lowerUnit, _upperUnit, _domeUnit;
        private float _upperUnitUp, _domeUnitUp;

        // The model, recomputed from the lookup: the ambient (linear SH, scaled by the white-card rule) and each light's
        // colour x intensity as the game's gamma-space lights take it.
        private SphericalHarmonicsL2 _sh;
        private Color _sunCI, _moonCI;
        private bool _ready;

        private sealed class View
        {
            public float Outdoor = -1f;   // 1 outdoors, 0 indoors, eased; -1 until the first frame
            public float LastTime;
            public bool Indoors;
            public float IndoorAt = -1f;
            // What the game had, put back after the camera renders.
            public bool Saved;
            public bool Hdr;
            public AmbientMode Mode;
            public SphericalHarmonicsL2 Probe;
            public LightState Sun, Moon;
        }

        private struct LightState
        {
            public Light Light;
            public Color Color;
            public float Intensity, Strength;
            public LightShadows Shadows;
            public bool Enabled;

            public static LightState Of(Light l) => l == null ? default : new LightState
            {
                Light = l, Color = l.color, Intensity = l.intensity, Strength = l.shadowStrength, Shadows = l.shadows, Enabled = l.enabled,
            };

            public void Restore()
            {
                if (!Light) return;
                Light.color = Color;
                Light.intensity = Intensity;
                Light.shadowStrength = Strength;
                Light.shadows = Shadows;
                Light.enabled = Enabled;
            }
        }

        private readonly Dictionary<Camera, View> _views = new Dictionary<Camera, View>();

        public LightingFeature(BaseUnityPlugin mod, ManualLogSource log, SkyFeature sky, ConfigEntry<bool> enabled)
        {
            _mod = mod;
            _log = log;
            _sky = sky;
            _enabled = enabled;
            BuildShapes();
            // Before the clouds (order 0), so they see LightOwned and leave the sun and ambient alone; put back last.
            _before = ModCameras.OnBeforeRender(mod, "lighting", Before, -10);
            _after = ModCameras.OnAfterRender(mod, "lighting", After, -10);
        }

        /// <summary>Whether the lighting runs at all right now (the setting, the overhaul sky up, and a model computed).</summary>
        public bool Active => _enabled.Value && _sky.Overhaul && _ready;

        // ---- read by the self-test: what a white card shows (gamma, the game's screen colours) ----
        /// <summary>A white card facing the sun, the moon, straight up and straight down, from the model alone.</summary>
        public Color SunCard => _sunCI;
        public Color MoonCard => _moonCI;
        public Color AmbientUpCard => CardFrom(_sh, Vector3.up);
        public Color AmbientDownCard => CardFrom(_sh, Vector3.down);
        /// <summary>The lighting's share for a camera: 1 outdoors, 0 indoors (eased), or -1 if it hasn't seen it.</summary>
        public float OutdoorOf(Camera c) => c && _views.TryGetValue(c, out var v) ? v.Outdoor : -1f;

        public void Update()
        {
            if (!_enabled.Value || !_sky.Overhaul) return;
            var lut = _sky.Lut;
            if (!lut) return;
            if (!_readbackPending && _requestedVersion != _sky.LutVersion && SystemInfo.supportsAsyncGPUReadback)
            {
                _readbackPending = true;
                int version = _sky.LutVersion;
                _requestedVersion = version;
                AsyncGPUReadback.Request(lut, 0, TextureFormat.RGBAFloat, r =>
                {
                    _readbackPending = false;
                    if (r.hasError) return;
                    NativeArray<Color> data = r.GetData<Color>();
                    if (data.Length < LutW * (LutRows + 1)) return;
                    if (_lutData == null || _lutData.Length != data.Length) _lutData = new Color[data.Length];
                    data.CopyTo(_lutData);
                    _lutDataVersion = version;
                });
            }
            if (_lutData == null) return;
            float now = Time.unscaledTime;
            // The sun's azimuth, the exposure and the clouds change without a redraw, so recompute on a clock too.
            if (_computedVersion == _lutDataVersion && now - _lastCompute < RecomputeEvery) return;
            _computedVersion = _lutDataVersion;
            _lastCompute = now;
            Compute();
            if (!_ready)
            {
                _ready = true;
                _log.LogInfo($"Lighting: on; a white card shows sun {Fmt(SunCard)}, moon {Fmt(MoonCard)}, sky above {Fmt(AmbientUpCard)}, ground below {Fmt(AmbientDownCard)}");
            }
        }

        // ---- the model ----

        private void Compute()
        {
            var sunDir = _sky.SunDir;
            float exposure = _sky.ExposureNow, saturation = _sky.SaturationNow;
            float dim = Mathf.Clamp01(Mathf.Max(_sky.Overcast, _sky.Storm));

            // The sky's frame: the sun at azimuth 0. s is the sun's horizontal direction, t a right angle from it.
            var s = new Vector3(sunDir.x, 0f, sunDir.z);
            if (s.sqrMagnitude < 1e-8f) s = Vector3.forward;
            s.Normalize();
            var t = new Vector3(-s.z, 0f, s.x);

            // The clear sky, from the lookup.
            var clear = new SphericalHarmonicsL2();
            var eUp = Color.black;   // its irradiance on a card facing up
            float dPhi = Mathf.PI / Az, dEl = Mathf.PI * 0.5f / El;
            for (int i = 0; i < El; i++)
            {
                float e = (i + 0.5f) * dEl;
                float ce = Mathf.Cos(e), se = Mathf.Sin(e);
                float row = (0.5f + 0.5f * Mathf.Sqrt(e / (Mathf.PI * 0.5f))) * (LutRows - 1);
                for (int j = 0; j < Az; j++)
                {
                    float phi = (j + 0.5f) * dPhi;
                    var L = Sample(phi / Mathf.PI * (LutW - 1), row);
                    float dOmega = ce * dEl * dPhi;
                    var h = s * Mathf.Cos(phi);
                    var side = t * Mathf.Sin(phi);
                    clear.AddDirectionalLight(new Vector3(h.x + side.x, 0f, h.z + side.z) * ce + Vector3.up * se, L, dOmega);
                    clear.AddDirectionalLight(new Vector3(h.x - side.x, 0f, h.z - side.z) * ce + Vector3.up * se, L, dOmega);
                    eUp += L * (2f * se * dOmega);
                }
            }

            // The direct lights reaching cloud height (the lookup's single values), and the sun's share left under the clouds.
            var sunE = Misc(MiscSun) * Mathf.Lerp(1f, SunUnderOvercast, dim);
            var moonE = Misc(MiscMoon) * Mathf.Lerp(1f, SunUnderOvercast, dim);
            float sunUp = Mathf.Max(0f, sunDir.y), moonUp = Mathf.Max(0f, -sunDir.y);   // the moon sits opposite the sun
            var clearSunOnGround = Misc(MiscSun) * sunUp + Misc(MiscMoon) * moonUp;

            // The overcast dome: brighter overhead, tinted like the sky's haze (grey, and blue in storms), carrying the share of
            // the light a full overcast lets through.
            var haze = Misc(MiscHaze);
            float hazeLum = Lum(haze);
            var tint = hazeLum > 1e-6f ? haze * (1f / hazeLum) : Color.white;
            float domeE = OvercastTransmit * Lum(eUp + clearSunOnGround);
            var dome = Scaled(_domeUnit, tint * (domeE / Mathf.Max(1e-6f, _domeUnitUp)));
            var domeUp = tint * domeE;

            // The sky above: the clear sky and the dome, blended by how packed the clouds are, with the night's floor.
            var floor = SkyFeature.NightSky * NightFloor;
            var sky = Add(Scaled(clear, Gray(1f - dim)), Scaled(dome, Gray(dim)));
            sky = Add(sky, Scaled(_upperUnit, floor));
            var skyUp = eUp * (1f - dim) + domeUp * dim + floor * _upperUnitUp;

            // The ground below: its albedo times what reaches it (the sky, and the sun and moon through the clouds).
            var groundE = skyUp + (Misc(MiscSun) * sunUp + Misc(MiscMoon) * moonUp) * Mathf.Lerp(1f, SunUnderOvercast, dim);
            var ground = Scaled(_lowerUnit, groundE * (GroundAlbedo / Mathf.PI));
            var all = Add(sky, ground);

            // The white-card rule for the ambient: a card facing up shows the sky's curve of its irradiance (as radiance, /pi);
            // everything else keeps its ratio to that card.
            var target = ToLinear(SkyFeature.ToScreen(skyUp * (1f / Mathf.PI), exposure, saturation));
            var have = Eval(all, Vector3.up);
            var k = new Color(Ratio(target.r, have.r), Ratio(target.g, have.g), Ratio(target.b, have.b), 0f) * AmbientScale;
            _sh = Scaled(all, k);

            // The white-card rule for the sun and the moon: their gamma-space colour x intensity.
            _sunCI = SkyFeature.ToScreen(sunE * (1f / Mathf.PI), exposure, saturation) * SunScale;
            _moonCI = SkyFeature.ToScreen(moonE * (1f / Mathf.PI), exposure, saturation) * MoonScale;
            _sunCI.a = _moonCI.a = 1f;
        }

        private void BuildShapes()
        {
            _lowerUnit = new SphericalHarmonicsL2();
            _upperUnit = new SphericalHarmonicsL2();
            _domeUnit = new SphericalHarmonicsL2();
            _upperUnitUp = _domeUnitUp = 0f;
            float dPhi = 2f * Mathf.PI / (2 * Az), dEl = Mathf.PI * 0.5f / El;
            for (int i = 0; i < El; i++)
            {
                float e = (i + 0.5f) * dEl, ce = Mathf.Cos(e), se = Mathf.Sin(e);
                float cie = (1f + 2f * se) / 3f;
                for (int j = 0; j < 2 * Az; j++)
                {
                    float phi = (j + 0.5f) * dPhi;
                    float dOmega = ce * dEl * dPhi;
                    var up = new Vector3(Mathf.Cos(phi) * ce, se, Mathf.Sin(phi) * ce);
                    var down = new Vector3(up.x, -se, up.z);
                    _upperUnit.AddDirectionalLight(up, Color.white, dOmega);
                    _domeUnit.AddDirectionalLight(up, Color.white, cie * dOmega);
                    _lowerUnit.AddDirectionalLight(down, Color.white, dOmega);
                    _upperUnitUp += se * dOmega;
                    _domeUnitUp += cie * se * dOmega;
                }
            }
        }

        // ---- per camera ----

        private void Before(ModCamera c)
        {
            if (!Active) return;
            var cam = c.Camera;
            if (!cam) return;
            if (!_views.TryGetValue(cam, out var v)) _views[cam] = v = new View();
            bool indoor = c.InAmbientTrigger || IndoorFlag(c, v);
            float now = Time.time;
            if (v.Outdoor < 0f) v.Outdoor = indoor ? 0f : 1f;
            else
            {
                float dt = Mathf.Clamp(now - v.LastTime, 0f, 0.25f);
                v.Outdoor = Mathf.Lerp(v.Outdoor, indoor ? 0f : 1f, dt * FadeRate);
                if (Mathf.Abs(v.Outdoor - (indoor ? 0f : 1f)) < 0.002f) v.Outdoor = indoor ? 0f : 1f;
            }
            v.LastTime = now;
            float w = v.Outdoor;
            if (w <= 0f) return;   // indoors: the game's own light

            v.Saved = true;
            v.Hdr = cam.allowHDR;
            v.Mode = RenderSettings.ambientMode;
            v.Probe = RenderSettings.ambientProbe;
            v.Sun = LightState.Of(ModTime.Sun);
            v.Moon = LightState.Of(ModTime.Moon);
            _sky.LightOwned = true;

            cam.allowHDR = true;
            SetLight(v.Sun, _sunCI, w);
            SetLight(v.Moon, _moonCI, w);

            // The game's ambient (a flat colour, in the game's gamma space) as SH, blended out as the lighting fades in.
            var probe = _sh;
            if (w < 1f)
            {
                var game = new SphericalHarmonicsL2();
                game.AddAmbientLight(RenderSettings.ambientSkyColor.linear);
                probe = Add(Scaled(game, Gray(1f - w)), Scaled(_sh, Gray(w)));
            }
            RenderSettings.ambientMode = AmbientMode.Custom;
            RenderSettings.ambientProbe = probe;
        }

        private void After(ModCamera c)
        {
            var cam = c.Camera;
            _sky.LightOwned = false;
            if (!cam || !_views.TryGetValue(cam, out var v) || !v.Saved) return;
            v.Saved = false;
            cam.allowHDR = v.Hdr;
            RenderSettings.ambientMode = v.Mode;
            RenderSettings.ambientProbe = v.Probe;
            v.Sun.Restore();
            v.Moon.Restore();
        }

        /// <summary>Sets a light to the model's colour x intensity, blended from the game's by w, with full-strength shadows
        /// while it carries light (D68).</summary>
        private static void SetLight(LightState game, Color modCI, float w)
        {
            var l = game.Light;
            if (!l) return;
            var gameCI = game.Enabled ? game.Color * game.Intensity : Color.black;
            var ci = Color.Lerp(gameCI, modCI, w);
            float i = Mathf.Max(ci.r, Mathf.Max(ci.g, ci.b));
            if (i < 0.01f)
            {
                l.enabled = false;
                return;
            }
            l.enabled = true;
            l.intensity = i;
            l.color = new Color(ci.r / i, ci.g / i, ci.b / i, 1f);
            l.shadowStrength = Mathf.Lerp(game.Enabled ? game.Strength : 1f, 1f, w);
            if (l.shadows == LightShadows.None) l.shadows = LightShadows.Soft;
        }

        // TOOLKIT-GAP: the game's indoor flag (GameplayCameraIndoorOutdoor.IsIndoors) isn't in the toolkit, and the mod uses
        // no game types. So the same test, from the game's source (1.2, Update): indoors when four rays, 31 degrees above the
        // horizontal toward +x, -x, +z and -z, of unlimited length, all hit the Building or Road layer; every 0.2 s. (The game
        // also lets a sound override volume decide; that isn't copied.)
        private static readonly Vector3[] IndoorRays =
        {
            new Vector3(1f, 0.6f, 0f).normalized, new Vector3(-1f, 0.6f, 0f).normalized,
            new Vector3(0f, 0.6f, 1f).normalized, new Vector3(0f, 0.6f, -1f).normalized,
        };
        private int _indoorMask = -1;

        /// <summary>The game's indoor flag for this camera (T10), for buildings without an ambient area.</summary>
        private bool IndoorFlag(ModCamera c, View v)
        {
            float now = Time.time;
            if (v.IndoorAt >= 0f && now - v.IndoorAt < 0.2f) return v.Indoors;
            v.IndoorAt = now;
            if (_indoorMask == -1) _indoorMask = LayerMask.GetMask("Building", "Road");
            if (_indoorMask == 0) return v.Indoors = false;
            var p = c.Camera.transform.position;
            foreach (var d in IndoorRays)
                if (!Physics.Raycast(p, d, float.PositiveInfinity, _indoorMask, QueryTriggerInteraction.Ignore)) return v.Indoors = false;
            return v.Indoors = true;
        }

        public void Dispose()
        {
            _before?.Dispose();
            _after?.Dispose();
            _views.Clear();
        }

        // ---- helpers ----

        private Color Sample(float x, float row)
        {
            x = Mathf.Clamp(x, 0f, LutW - 1);
            row = Mathf.Clamp(row, 0f, LutRows - 1);
            int x0 = (int)x, y0 = (int)row;
            int x1 = Mathf.Min(x0 + 1, LutW - 1), y1 = Mathf.Min(y0 + 1, LutRows - 1);
            float fx = x - x0, fy = row - y0;
            var a = Color.Lerp(_lutData[y0 * LutW + x0], _lutData[y0 * LutW + x1], fx);
            var b = Color.Lerp(_lutData[y1 * LutW + x0], _lutData[y1 * LutW + x1], fx);
            var c = Color.Lerp(a, b, fy);
            c.a = 0f;
            return c;
        }

        private Color Misc(int index)
        {
            var c = _lutData[LutRows * LutW + index];
            c.a = 0f;
            return c;
        }

        private static float Lum(Color c) => 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;
        private static Color Gray(float v) => new Color(v, v, v, 0f);
        private static float Ratio(float want, float have) => have > 1e-6f ? want / have : 0f;
        private static Color ToLinear(Color gamma) => new Color(Mathf.Pow(gamma.r, 2.2f), Mathf.Pow(gamma.g, 2.2f), Mathf.Pow(gamma.b, 2.2f), 0f);
        private static Color ToGamma(Color linear)
        {
            const float inv = 1f / 2.2f;
            return new Color(Mathf.Pow(Mathf.Max(0f, linear.r), inv), Mathf.Pow(Mathf.Max(0f, linear.g), inv), Mathf.Pow(Mathf.Max(0f, linear.b), inv), 1f);
        }

        private static readonly Vector3[] OneDir = new Vector3[1];
        private static readonly Color[] OneResult = new Color[1];

        private static Color Eval(SphericalHarmonicsL2 sh, Vector3 dir)
        {
            OneDir[0] = dir;
            sh.Evaluate(OneDir, OneResult);
            return OneResult[0];
        }

        private static Color CardFrom(SphericalHarmonicsL2 sh, Vector3 dir) => ToGamma(Eval(sh, dir));

        private static SphericalHarmonicsL2 Scaled(SphericalHarmonicsL2 sh, Color k)
        {
            for (int i = 0; i < 9; i++)
            {
                sh[0, i] *= k.r;
                sh[1, i] *= k.g;
                sh[2, i] *= k.b;
            }
            return sh;
        }

        private static SphericalHarmonicsL2 Add(SphericalHarmonicsL2 a, SphericalHarmonicsL2 b) => a + b;

        private static string Fmt(Color c) => $"({c.r:0.###}, {c.g:0.###}, {c.b:0.###})";
    }
}
