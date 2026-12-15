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
    ///   - One exposure rule for all of them (the white card, research.md section 3), applied to the totals a card receives:
    ///     a white card in the shade shows curve(sky), a white card turned to the sun shows curve(sky + sun), and the sun's
    ///     light is the difference. The curve is the sky's (1 - exp, the sky's exposure by sun height) with its own surface
    ///     exposure, anchored so the clear-noon sunlit card sits just under white. (Run light1b-a: the curve per light, at the
    ///     sky's exposure, puts a sunlit card far up the shoulder, so storms barely darkened and the lights added past white.)
    ///   - The ambient is the sky's radiance as L2 spherical harmonics, in Custom ambient mode per camera (Unity ignores a
    ///     written probe in Flat mode; run A's T2), with the ground's bounce below the horizon and a starlight floor at night.
    ///   - Packed clouds blend the sky toward an overcast dome (brighter overhead, tinted like the sky's haze, carrying a share
    ///     of the clear light, before the curve) and take the sun's direct light (after the curve, as the cloud shadows of step
    ///     1e will). That replaces the clouds' even dimming (CloudsFeature.Shade). The fog is already in the lookup's sun.
    ///   - The mod owns the sun's and moon's shadows (D68): full strength wherever there is direct light.
    ///   - Indoors (the game's ambient areas, or its indoor flag in buildings without one; T10) the lighting fades back to the
    ///     game's own, at the game's own rate.
    /// Only where the overhaul sky is up. HDR is forced on for every camera while the lighting is on (D68), and put back when
    /// it's turned off: not flipped per frame, since the post-processing reads the flag before the mod's hook.
    /// </summary>
    internal sealed class LightingFeature : IDisposable
    {
        // The game eases each player's light toward its target at this rate (DayNightCycle: Lerp by deltaTime x 2).
        private const float FadeRate = 2f;

        // Tunables, picked from contact sheets (research.md section 3; how dark nights get is the owner's call 7).
        // Calibrated on the lookup's values (run light1b-b, noon: sun 17.7, sky 0.79, exposure 1.5). The owner (2026-12-15) on
        // run light1b-c (sun 0.5, shade 0.44 at noon): "most of the shots i've seen look as if they come from overcast", "sun
        // should be a lot brighter". So: the shade 0.36 at noon, and the sun past white into HDR (bloom's range), 0.9 at noon.
        public float SurfaceExposure = 0.31f;    // times the sky's exposure, for surfaces: the curve's sunlit card 0.97 at noon
        public float SkyLight = 1f;              // the sky's light on surfaces, times the lookup's
        public float SunBoost = 1.5f;            // the sun's and moon's share of the curve, times this: past white on faces turned
                                                 // to the sun (HDR), so sunlight reads as sunlight
        public float MaxCard = 1.3f;             // a white card turned to the sun, with the shade's light, at most this per channel
        public float AmbientSaturation = 1f;     // the sky's light on surfaces, around grey (more tints sunlit faces blue)
        public float NightExposure = 2f;         // the surfaces' exposure at least this with the sun down (the sky's own drops to
                                                 // 0.5 to keep the night sky dark); how dark nights get is the owner's call 7
        public float GroundAlbedo = 0.25f;       // the ground's mean reflectance, for the bounce from below
        public float GroundCap = 1f;             // the bounce from below at most this times the sky from above (a style limit)
        public float OvercastTransmit = 0.3f;    // the share of the clear light a full overcast lets through, as sky light
        public float StormTransmit = 0.15f;      // the same under storm clouds
        public float SunUnderOvercast = 0.1f;    // the sun's direct light left under a full overcast (until the cloud shadows)
        public float LightSaturation = 1.25f;    // the lights' colour, around grey (the sky uses 1.7); eased to 0.8 in haze
        public float NightFloor = 1f;            // times SkyFeature.NightSky: the starlight and airglow in the ambient
        public float SunScale = 1f, MoonScale = 1f, AmbientScale = 1f;

        // ---- step 1g's option (B) (LinearLighting.cs), behind a switch while it's built and checked ----
        /// <summary>The deferred surfaces lit in linear light, on the cameras the lighting runs on outdoors.</summary>
        public bool Linear;
        public float LampScale = 1f;      // every light but the sun and moon: pow(its gamma colour x intensity, 2.2) x this
        public float WhiteLimit = 1f;     // the albedo's limit, linear (D61's no pure white; 1 is off)
        public float ForwardBoost = 1f;   // the game's gamma lights and probe x this on linear cameras (only forward objects see them)
        public int LinearDebug = 0;       // bit 1: no specular; bit 2: the compose only (the lights and reflections as Unity's);
                                          // bit 4: raw (the encode leaves the linear light); bit 8: the probe (every light but the
                                          // sun and moon writes its falloff, cookie and shadow: the self-test's)
        public int LampFalloff = 0;       // every light but the sun and moon: 0 Unity's curve as linear light (an inverse square),
                                          // 1 the game's pool (pow(colour x falloff, 2.2)), 2 an inverse square with a smooth window
        public float EmissionScale = 1f;  // the emission x this (1: the game's look when alone)
        public float EmissionPower = 1f;  // above white, the emission's multiplier ^ this (1: linear)
        public bool LinearIdentity = false;   // the self-test's: the compose and encode write the camera target back untouched
        // The reflections on the linear path (DeferredReflections.shader): the sky capture's linear cube outdoors, in the same
        // units as the ambient, so a mirror shows the sky as a white card under it would; the game's probes as their look.
        public bool LinearReflections = true;   // off: none, as before P0r (the self-test's old behaviour)
        public float SkyReflection = 1f;        // the sky's reflection x this (1: physical; the game's own reflectionIntensity, 0.5 on
                                                // the island, was a gamma-path look and stays there)
        public float ProbeReflection = 1f;      // a game probe's reflection (its look in x) x this
        public int ReflDebug = 0;               // the self-test's: 1 the reflected source, 2 smoothness, n.v, 1 + occlusion, 3 the path

        // ---- step 5 (3): the physical model (strategy.md), behind a switch while it's built and checked ----
        /// <summary>The linear path's light from sourced curves (USNO 171's clear sky, the full moon's 0.32 lux, the night floor),
        /// in the lookup's colours and directions, at the compensation curve's exposure. The gamma path and the drawn sky keep
        /// today's model.</summary>
        public bool Physical = false;
        public float NightStops = 6.7f;     // S: a white card under the full moon this many stops under the noon one, on screen
                                            // (the owner's call 7 on light-g9's sheets: the physical model at 6.7 looks best)
        public float NoonCardX = 2.73f;     // a white card facing up at noon, in x (today's model's: 0.148 x 18.45)
        public float MoonPhase = 1f;        // the moon's light x this (1: full)
        public float FloorLux = 0.0008f;    // the night floor (starlight and airglow), lux on the ground
        public string PhysRaw { get; private set; } = "";
        public float PhysStormTransmit = 0.08f;      // a storm deck lets 8% of the clear light through as sky light (physical-values.md 3)
        public float PhysSunUnderOvercast = 0f;      // a full overcast lets no direct sun through (the cloud shadows' holes do)
        public float PhysGroundAlbedo = 0.2f;
        public float PhysSnowAlbedo = 0.8f;      // fresh snow on the ground (physical-values.md 4), where the weather says snow lies
        public float SnowSeconds = 3f;           // the ground's change eases over about this (into the snow mountain's volume)
        /// <summary>Whether snow lies on the ground at a point (the weather's per-place raining type; null: never).</summary>
        public Func<Vector3, bool> SnowAt;
        /// <summary>The self-test's: the snow cover forced for every camera (0 to 1), or -1 for the weather's.</summary>
        public float ForceSnow = -1f;
        /// <summary>A camera's snow cover now (0 to 1, eased; -1 before its first frame outdoors).</summary>
        public float SnowOf(Camera c) => c && _views.TryGetValue(c, out var v) ? v.Snow : -1f;
        /// <summary>Whether the lighting has a camera indoors now (its ambient area or the indoor flag for buildings without
        /// one; eased, so true from halfway through the fade). False while the lighting is off.</summary>
        public bool IndoorsOf(Camera c) => Active && c && _views.TryGetValue(c, out var v) && v.Outdoor >= 0f && v.Outdoor < 0.5f;
        /// <summary>How far inside a building this camera is (0 to 1, eased over InsideSeconds): the game's roof raycasts or a
        /// sealed space. The lighting doesn't change for it (the owner: "going inside shouldn't completely swap the lighting
        /// system"); the exposure meter widens its range with it, so the eye adapts to the room.</summary>
        public float InsideOf(Camera c) => c && _views.TryGetValue(c, out var v) ? v.Inside : 0f;
        public float InsideSeconds = 0.8f;
        public float InsideReflection = 0.25f;   // the sky reflection's share inside a building (until the height field does it per pixel)
        public float LampLux = 20f;      // a street lamp's pool centre (lux): Portland's residential lamps measured 23.7 (physical-values.md 6)
        public float LampRef = 0.0427f;  // the median village lamp's value at its pool centre in the shader's units (falloff mode 0; light-g8 a:
                                         // 16 lit lamps 8.4 m up, two kinds: 0.478 at intensity 1, 0.023 to 0.043 at 0.25 to 0.33)
        /// <summary>The lamps' scale in the linear shader now: today's LampScale, or on the physical model LampLux at LampRef,
        /// riding this camera's exposure (Kx).</summary>
        public float WindowCd = 6f;      // a lit home window (cd/m2): measured district average, Výškovice (physical-values.md 7)
        /// <summary>The home window's emission (`Room_Night_Light`, light-g8 c): the anchor every emission keeps its game ratio to.</summary>
        public static readonly Color WindowEmission = new Color(1.478f, 1.292f, 0.594f);
        /// <summary>The emission's scale in the compose now: today's EmissionScale, or on the physical model the home window at
        /// WindowCd (a Lambertian surface of luminance L lights the curve like a white card under pi x L lux), riding Kx.</summary>
        public float EmissionScaleNow => Physical && _p.Valid
            ? EmissionScale * (Mathf.PI * WindowCd / LuxPerUnit) * Kx / Mathf.Max(1e-6f, EmissionLum(WindowEmission, EmissionPower))
            : EmissionScale;
        /// <summary>The compose's emission at scale 1 (Linear.shader), as luminance: the encode's inverse of the chroma (clamped
        /// at 0.98) x the HDR multiplier ^ power.</summary>
        public static float EmissionLum(Color e, float power)
        {
            float m = Mathf.Max(e.r, Mathf.Max(e.g, e.b)), d = Mathf.Max(1f, m);
            float Inv(float c) => -Mathf.Log(1f - Mathf.Pow(Mathf.Min(Mathf.Max(0f, c / d), 0.98f), 2.2f));
            return (0.2126f * Inv(e.r) + 0.7152f * Inv(e.g) + 0.0722f * Inv(e.b)) * Mathf.Pow(d, power);
        }
        public float LampScaleNow => Physical && _p.Valid ? LampScale * (LampLux / Mathf.Max(1e-6f, LampRef)) * Kx / LuxPerUnit : LampScale;
        /// <summary>Every point light on the physical lamp scale, shadowed or not (a test switch). Off: the unshadowed ones keep
        /// today's (LampScale). The game's point lights are its indoor and decor lights (furniture lamps, room and garage lights;
        /// the street lamps and car lights are spots, light-g11), with no shadows: at the street lamps' scale they shine through
        /// walls and roofs (the owner, on light-g9's sheets: a garage's roof edge and the grass by a house lit from inside). The
        /// owner's fix is shadows (LampShadows.cs): the ones it shadows take the physical scale.</summary>
        public bool PointLampsPhysical = false;
        /// <summary>The point lights' scale in the linear shader now.</summary>
        public float PointScaleNow => PointLampsPhysical ? LampScaleNow : LampScale;
        /// <summary>The light on level ground (lux): the sky, and the sun and moon through the clouds. The physical model's when
        /// it's on, else today's model's in the lookup's units x 6,400 (today's night is far brighter than a real one).</summary>
        public float GroundLux => Physical && _p.Valid ? _p.GroundLux : _groundLux;
        private float _groundLux;        // the light falling on level ground (lux; what it reflects is PhysGroundAlbedo, or PhysSnowAlbedo on snow)
        /// <summary>The physical model's white card facing up under the clear sky now (lux; 0 when the physical model is off):
        /// the meter's reference for what a clear day or night at this hour would show.</summary>
        public float ClearCardLux => Physical && _p.Valid ? _p.Card : 0f;
        /// <summary>The physical model's white card facing up under the clear sky, in x (the self-test's anchors).</summary>
        public float PhysCardX { get; private set; }
        /// <summary>Whether the linear path can run now (the AO's compose can, the linear lighting holds its slots).</summary>
        public Func<bool> LinearPossible;
        /// <summary>The sky's light in the curve's units, linear (a white card facing n under the sky alone has x = ShLin(n)).</summary>
        public SphericalHarmonicsL2 ShLin { get; private set; }
        /// <summary>The sun's and moon's x on a white card at normal incidence, linear, the clouds' average in.</summary>
        public Color SunLin { get; private set; }
        public Color MoonLin { get; private set; }
        /// <summary>The curve's scale: x = E x Kx for a white card under irradiance E (the lookup's units).</summary>
        public float Kx { get; private set; }
        /// <summary>The sky's irradiance on a card facing up, in the model's units (1b's shade card is Curve of it).</summary>
        public float SkyUpLum { get; private set; }
        /// <summary>A white card facing up under the sky alone, in x (ShLin's sky part at up), at the current camera's exposure.</summary>
        public float SkyUpX { get; private set; }
        /// <summary>The ground's radiance in x (ShLin's ground part on a card facing down: under a whole hemisphere of one
        /// radiance a white card and a mirror show the same).</summary>
        public Color GroundX { get; private set; }
        /// <summary>The ambient's saturation now (the sky's SH gets it; the reflections take the same).</summary>
        public float AmbientSatNow => _m.Valid ? _m.AmbSat : 1f;
        /// <summary>The linear reflections' values for the camera rendering now (set in its hook, read by the compose's buffer):
        /// x the linear cube's radiance to x (strength and indoor share in; 0 without a fresh capture), y the saturation, z 1 with
        /// the cube; and the ground's radiance in x, the same share in.</summary>
        public Vector4 ReflSkyNow { get; private set; }
        public Color ReflGroundNow { get; private set; }
        /// <summary>Whether this camera's frame takes the linear path.</summary>
        public bool LinearOn(Camera c) => c && _views.TryGetValue(c, out var v) && v.LinearFrame == Time.frameCount;
        /// <summary>For the self-test (a coroutine runs a frame after the render): whether it took the linear path lately.</summary>
        public bool LinearRan(Camera c) => c && _views.TryGetValue(c, out var v) && Time.frameCount - v.LinearFrame <= 2;
        /// <summary>For the self-test: why the linear path does or doesn't run.</summary>
        public string LinearWhy(Camera c) => $"switch {Linear}, active {Active}, possible {(LinearPossible != null && LinearPossible())}, " +
                                             $"outdoor {OutdoorOf(c):0.###}, last frame {(c && _views.TryGetValue(c, out var v) ? v.LinearFrame : -1)} (now {Time.frameCount})";

        // The lookup: SkyCommon.cginc's layout (rows 0-63 radiance by azimuth from the sun and elevation; row 64 single values).
        private const int LutW = 128, LutH = 66, LutRows = 64, MiscSun = 0, MiscMoon = 1, MiscHaze = 5;
        // The sampling grid over the sky: azimuths 0..pi from the sun (mirrored, the sky is symmetric about the sun's plane)
        // by elevations 0..pi/2. Spherical harmonics of order 2 need no more.
        private const int Az = 32, El = 16;
        private const float RecomputeEvery = 0.25f;

        private readonly BaseUnityPlugin _mod;
        private readonly ManualLogSource _log;
        private readonly SkyFeature _sky;
        /// <summary>The sky's eased haze (the game's fog fill: 0 at a fog end of 2000 m, 1 at 200 m).</summary>
        internal float Haze => _sky != null ? Mathf.Clamp01(_sky.HazeAmount) : 0f;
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
        private float _through = 1f;   // the cloud term baked into _sunCI and _moonCI (the cloud shadows' average when mapped)
        private bool _ready;
        /// <summary>The model's inputs and its curve, for the self-test's log (calibration).</summary>
        public string Raw { get; private set; } = "";

        // ---- the sky capture (SkyCapture.cs, piece 1d) ----
        /// <summary>The capture, set by the plugin; null runs the light model on the sky lookup alone.</summary>
        public SkyCapture Capture { get; set; }
        /// <summary>The ambient's colour and direction from the capture (the sky with its clouds); its brightness stays the
        /// model's. Off: the model's own sky (the lookup, and an overcast dome).</summary>
        public bool UseCapture = true;
        /// <summary>The cloud shadows (step 1e): while Active, their area average replaces the packed-cloud cut on the direct
        /// light, and each lit camera opens their gate.</summary>
        public CloudShadows Shadows;
        /// <summary>The sky reflection from the capture's cube, fading out indoors.</summary>
        public bool UseCaptureReflection = true;
        /// <summary>A capture older than this (seconds) is stale: the model's own sky is used.</summary>
        public float CaptureMaxAge = 2f;
        /// <summary>For the self-test: whether the last compute used the capture, the model's sky (before the capture
        /// replaced it) and the capture's, both scaled to the same light from above.</summary>
        public bool CaptureUsed { get; private set; }
        public SphericalHarmonicsL2 ModelSky { get; private set; }
        public SphericalHarmonicsL2 CaptureSky { get; private set; }
        /// <summary>Whether a capture is fresh enough to use.</summary>
        public bool CaptureFresh => Capture != null && Capture.Version > 0 && Time.unscaledTime - Capture.ResultTime < CaptureMaxAge;

        private sealed class View
        {
            public float Outdoor = -1f;   // 1 outdoors, 0 indoors, eased; -1 until the first frame
            public float Snow = -1f;      // the ground's snow cover where it stands, 0 to 1, eased; -1 until the first frame
            public int LinearFrame = -1;  // the last frame it took the linear path
            public float LastTime;
            public bool Indoors;
            public float IndoorAt = -1f;
            public bool Sealed;
            public float SealedAt = -1f;
            public float Inside;
            // What the game had, put back after the camera renders.
            public bool Saved;
            public AmbientMode Mode;
            public SphericalHarmonicsL2 Probe;
            public LightState Sun, Moon;
            public bool ReflSaved;
            public DefaultReflectionMode ReflMode;
            public Texture ReflTexture;
            public float ReflIntensity;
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
        // The cameras the lighting forced HDR on, with what they had (put back when the lighting stops).
        private readonly Dictionary<Camera, bool> _hdrWas = new Dictionary<Camera, bool>();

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
            if (!_enabled.Value || !_sky.Overhaul)
            {
                RestoreHdr();
                return;
            }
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
            float exposure = _sky.ExposureNow;
            if (sunDir.y < 0f) exposure = Mathf.Max(exposure, NightExposure);   // continuous: at dusk the sky's is higher
            float dim = Mathf.Clamp01(Mathf.Max(_sky.Overcast, _sky.Storm));
            float sat = Mathf.Lerp(LightSaturation, 0.8f, Mathf.Clamp01(_sky.HazeAmount));

            // The sky's frame: the sun at azimuth 0. s is the sun's horizontal direction, t a right angle from it.
            var s = new Vector3(sunDir.x, 0f, sunDir.z);
            if (s.sqrMagnitude < 1e-8f) s = Vector3.forward;
            s.Normalize();
            var t = new Vector3(-s.z, 0f, s.x);

            // The clear sky, from the lookup, in its own units (radiance; the sun at cloud height is about 20).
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
                    var L = Sample(phi / Mathf.PI * (LutW - 1), row) * SkyLight;
                    float dOmega = ce * dEl * dPhi;
                    var h = s * Mathf.Cos(phi);
                    var side = t * Mathf.Sin(phi);
                    clear.AddDirectionalLight(new Vector3(h.x + side.x, 0f, h.z + side.z) * ce + Vector3.up * se, L, dOmega);
                    clear.AddDirectionalLight(new Vector3(h.x - side.x, 0f, h.z - side.z) * ce + Vector3.up * se, L, dOmega);
                    eUp += L * (2f * se * dOmega);
                }
            }

            // The direct lights reaching cloud height (the lookup's single values; the fog's dimming is already in them).
            var sunE = Misc(MiscSun);
            var moonE = Misc(MiscMoon);
            float sunUp = Mathf.Max(0f, sunDir.y), moonUp = Mathf.Max(0f, -sunDir.y);   // the moon sits opposite the sun

            // The overcast dome: brighter overhead, tinted like the sky's haze (grey, and blue in storms), carrying a share of
            // the clear light (sky and sun) as sky light.
            var haze = Misc(MiscHaze);
            float hazeLum = Lum(haze);
            var tint = hazeLum > 1e-6f ? haze * (1f / hazeLum) : Color.white;
            tint.a = 0f;
            float transmit = Mathf.Lerp(OvercastTransmit, StormTransmit, Mathf.Clamp01(_sky.Storm));
            float domeE = transmit * Lum(eUp + sunE * sunUp + moonE * moonUp);
            var dome = Scaled(_domeUnit, tint * (domeE / Mathf.Max(1e-6f, _domeUnitUp)));

            // The sky above: the clear sky and the dome, blended by how packed the clouds are, with the night's floor.
            var floor = SkyFeature.NightSky * NightFloor;
            var sky = Add(Add(Scaled(clear, Gray(1f - dim)), Scaled(dome, Gray(dim))), Scaled(_upperUnit, floor));
            var skyUp = eUp * (1f - dim) + tint * (domeE * dim) + floor * _upperUnitUp;
            float skyUpLum = Lum(skyUp);
            // The capture: the sky as drawn, clouds and the night's floor in it, scaled to the model's light from above, so
            // the brightness (and the ground's share below) stays the model's and only the colour and direction change.
            ModelSky = sky;
            CaptureUsed = false;
            string cap = "capture: none";
            if (CaptureFresh)
            {
                float modelUp = Lum(Eval(sky, Vector3.up)), capUp = Lum(Eval(Capture.Sky, Vector3.up));
                if (modelUp > 1e-8f && capUp > 1e-8f)
                {
                    CaptureSky = Scaled(Capture.Sky, Gray(modelUp / capUp));
                    cap = $"capture: up {Lum(Capture.Up):0.###} against the model's {skyUpLum:0.###}, clouds {(Capture.HadClouds ? "in" : "out")}";
                    if (UseCapture)
                    {
                        sky = CaptureSky;
                        CaptureUsed = true;
                    }
                }
            }

            // The clouds take the direct light, after the curve: the shadow map's average round the camera when it runs (its
            // pattern goes on per pixel), else a cut by how packed the clouds are.
            bool mapped = Shadows != null && Shadows.Active;
            float through = mapped ? Shadows.Avg : Mathf.Lerp(1f, SunUnderOvercast, dim);
            _through = through;
            // The ambient: the sky above and the ground's bounce below, in the sky's colours, one brightness scale for all.
            var groundE = skyUp + (sunE * sunUp + moonE * moonUp) * through;
            _groundLux = Lum(groundE) * LuxPerUnit;
            var ground = Scaled(_lowerUnit, groundE * (GroundAlbedo / Mathf.PI));
            float ambSat = Mathf.Lerp(AmbientSaturation, 0.8f, Mathf.Clamp01(_sky.HazeAmount));
            sky = Saturate(sky, ambSat);
            ground = Saturate(ground, ambSat);
            SkyUpLum = skyUpLum;
            _m = new ModelState { Sky = sky, Ground = ground, SkyUpLum = skyUpLum, SunE = sunE, MoonE = moonE, Through = through, Sat = sat, Exposure = exposure, AmbSat = ambSat, Valid = true };
            _p = Physical ? PhysicalState(clear, eUp, sunE, moonE, sunDir, tint, dim, transmit, through, ambSat) : default;
            Expose(1f);
            float shade = _shade, sunlit = _sunlit, moonlit = _moonlit;

            Raw = $"exposure {exposure:0.###} dim {dim:0.##} haze {_sky.HazeAmount:0.##} storm {_sky.Storm:0.##} | sun {Lum(sunE):0.###} (up {sunUp:0.##}), moon {Lum(moonE):0.####}, sky up {skyUpLum:0.###} | " +
                  $"curve: shade {shade:0.###}, sunlit {sunlit:0.###}, moonlit {moonlit:0.###}, through {through:0.##}{(mapped ? $" (cloud shadows, pattern {Shadows.Pattern:0.##}{(Shadows.Ready ? "" : ", no map yet")})" : "")} | {cap}{(CaptureUsed ? " (used)" : "")}";
            if (Physical && _p.Valid) Raw += " | " + PhysRaw;
        }

        /// <summary>The model's exposure-free state (Compute, on its clock); Expose takes it to a camera's exposure.</summary>
        private struct ModelState
        {
            public SphericalHarmonicsL2 Sky, Ground;
            public Color SunE, MoonE;
            public float SkyUpLum, Through, Sat, Exposure, AmbSat;
            public bool Valid;
        }
        private ModelState _m;
        private float _shade, _sunlit, _moonlit, _scale = 1f, _groundNow = 1f;

        /// <summary>The camera's exposure as a ratio to the time of day's (the exposure control's; null or 1: the time of day's).</summary>
        public Func<Camera, float> CameraScale;
        /// <summary>The ratio the lights are set to now (1 between cameras).</summary>
        public float ScaleNow => _scale;
        /// <summary>The physical model's ground bounce now, as a ratio to its grass (1 between cameras; 4 on snow).</summary>
        public float GroundScaleNow => _groundNow;

        /// <summary>The curve's part of the model, at the time of day's exposure x r: the forward lights and probe (1b's
        /// curve on the totals), and the linear path's values (x Kx). Run on the model's clock at r 1, and per camera when its
        /// exposure differs.</summary>
        private void Expose(float r, float g = 1f)
        {
            if (!_m.Valid) return;
            _scale = r;
            _groundNow = g;
            float exposure = _m.Exposure * r;
            var sky = _m.Sky;
            var ground = _m.Ground;
            var sunE = _m.SunE;
            var moonE = _m.MoonE;
            float skyUpLum = _m.SkyUpLum, through = _m.Through, sat = _m.Sat;
            // The curve on the totals: a shaded white card, and one turned to the sun (or the moon).
            float shade = Curve(skyUpLum, exposure);
            float sunlit = Curve(skyUpLum + Lum(sunE), exposure);
            float moonlit = Curve(skyUpLum + Lum(moonE), exposure);
            _shade = shade; _sunlit = sunlit; _moonlit = moonlit;
            float sunMag = Mathf.Max(0f, sunlit - shade) * SunBoost * SunScale;
            float moonMag = Mathf.Max(0f, moonlit - shade) * SunBoost * MoonScale;
            // Step 1g's (B): the same sky and ground in the curve's units, linear: a white card facing up under the sky alone has
            // x = Kx x skyUp (its screen value 1b's shade, (1 - exp(-x))^(1/2.2)); the sun's x at normal incidence is Kx x sunE.
            float kx = exposure * SurfaceExposure / Mathf.PI;
            Kx = kx;
            float sLin = Ratio(kx * skyUpLum, Lum(Eval(sky, Vector3.up)));
            ShLin = Add(Scaled(sky, Gray(sLin)), Scaled(ground, Gray(sLin)));
            SunLin = sunE * (kx * SunScale * through);
            MoonLin = moonE * (kx * MoonScale * through);
            SkyUpX = kx * skyUpLum;
            GroundX = Positive(Eval(Scaled(ground, Gray(sLin)), Vector3.down));
            if (Physical && _p.Valid)
            {
                // Step 5 (3): the physical model's light at its own exposure (the compensation curve) x the camera's ratio.
                float kxp = _p.Kx * r;
                Kx = kxp;
                float sp = kxp * _p.SkyUpLum / Mathf.Max(1e-30f, Lum(Eval(_p.Sky, Vector3.up)));
                ShLin = Add(Scaled(_p.Sky, Gray(sp)), Scaled(_p.Ground, Gray(sp * g)));   // g: the camera's snow on the ground
                SunLin = _p.SunE * (kxp * SunScale * _p.Through);
                MoonLin = _p.MoonE * (kxp * MoonScale * _p.Through);
                SkyUpX = kxp * _p.SkyUpLum;
                GroundX = Positive(Eval(Scaled(_p.Ground, Gray(sp * g)), Vector3.down));
            }
            float shadeTarget = Mathf.Pow(Mathf.Clamp01(shade * AmbientScale), 2.2f);   // the shaded card, linear (the shader gamma-encodes SH)
            float k = Ratio(shadeTarget, Lum(Eval(sky, Vector3.up)));
            var skyK = Scaled(sky, Gray(k));
            var groundK = Scaled(ground, Gray(k));
            // The bounce from below at most GroundCap times the sky from above (in what the screen shows).
            float upLum = Lum(Eval(Add(skyK, groundK), Vector3.up));
            float downSky = Lum(Eval(skyK, Vector3.down)), downGround = Lum(Eval(groundK, Vector3.down));
            float capLin = Mathf.Pow(Mathf.Pow(upLum, 1f / 2.2f) * GroundCap, 2.2f);
            if (downGround > 1e-6f && downSky + downGround > capLin)
                groundK = Scaled(groundK, Gray(Mathf.Max(0f, (capLin - downSky) / downGround)));
            _sh = Add(skyK, groundK);

            // The sun and moon: their colour (from the lookup, with the lights' saturation) times their share of the curve,
            // limited so a white card turned to them, with the shade's light, stays at or under MaxCard in every channel.
            var shadeCard = CardFrom(_sh, Vector3.up);
            // The clouds' cut after the limit: the clear-sky light is what's limited, so a gap in the clouds (T(x) / avg' on
            // the cloud shadows' path) gets exactly the clear sky's sun.
            _sunCI = Fit(Chroma(sunE, sat) * sunMag, shadeCard, MaxCard) * through;
            _moonCI = Fit(Chroma(moonE, sat) * moonMag, shadeCard, MaxCard) * through;
            _sunCI.a = _moonCI.a = 1f;
        }

        // ---- step 5 (3)'s physical model ----

        private struct PhysState
        {
            public SphericalHarmonicsL2 Sky, Ground;
            public Color SunE, MoonE;   // the lookup's colours at the sourced luminance (normal incidence, the lookup's units)
            public float SkyUpLum, Card, Kx, Alpha, Through, GroundLux;
            public bool Valid;
        }
        private PhysState _p;

        /// <summary>The physical model's light: the sourced magnitudes in the lookup's colours and directions, built as Compute
        /// builds today's (the clear sky, the overcast dome, the floor, the capture, the ground's bounce), and the compensation
        /// curve's exposure: a white card facing up shows (1 - alpha) of the light's stops under noon taken back, alpha = S over
        /// the model's own noon-to-full-moon range, so noon holds NoonCardX and the full moon S stops under.</summary>
        private PhysState PhysicalState(SphericalHarmonicsL2 clear, Color eUp, Color sunE, Color moonE, Vector3 sunDir, Color tint,
            float dim, float transmit, float through, float ambSat)
        {
            transmit = Mathf.Lerp(OvercastTransmit, PhysStormTransmit, Mathf.Clamp01(_sky.Storm));
            if (!(Shadows != null && Shadows.Active)) through = Mathf.Lerp(1f, PhysSunUnderOvercast, dim);
            float e = Mathf.Asin(Mathf.Clamp(sunDir.y, -1f, 1f)) * Mathf.Rad2Deg;
            float moonK = MoonFullLux / SunTopLux * MoonPhase;   // the moon opposite the sun, at the same height (as the lookup has it)
            float hazeDim = 1f - 0.5f * Mathf.Clamp01(_sky.HazeAmount);   // as the lookup dims its sun and moon in haze
            float sunN = SunNormalLux(e) * hazeDim / LuxPerUnit, moonN = SunNormalLux(-e) * moonK * hazeDim / LuxPerUnit;
            float skyL = (SkyDiffuseLux(e) + SkyDiffuseLux(-e) * moonK) / LuxPerUnit;   // the clear sky's light from above
            float floorL = FloorLux / LuxPerUnit;
            float sunUp = Mathf.Max(0f, sunDir.y), moonUp = Mathf.Max(0f, -sunDir.y);
            var sunP = Unit(sunE) * sunN;
            var moonP = Unit(moonE) * moonN;
            float eUpLum = Lum(eUp);
            float cs = eUpLum > 1e-12f ? skyL / eUpLum : 0f;
            var clearP = Scaled(clear, Gray(cs));
            var eUpP = eUp * cs;
            float domeE = transmit * (skyL + sunN * sunUp + moonN * moonUp);
            var dome = Scaled(_domeUnit, tint * (domeE / Mathf.Max(1e-6f, _domeUnitUp)));
            var floorRad = SkyFeature.NightSky * (floorL / Mathf.Max(1e-12f, Lum(SkyFeature.NightSky) * _upperUnitUp));
            var sky = Add(Add(Scaled(clearP, Gray(1f - dim)), Scaled(dome, Gray(dim))), Scaled(_upperUnit, floorRad));
            var skyUp = eUpP * (1f - dim) + tint * (domeE * dim) + floorRad * _upperUnitUp;
            float skyUpLum = Lum(skyUp);
            if (CaptureUsed)
            {
                float modelUp = Lum(Eval(sky, Vector3.up)), capUp = Lum(Eval(Capture.Sky, Vector3.up));
                if (modelUp > 0f && capUp > 1e-8f) sky = Scaled(Capture.Sky, Gray(modelUp / capUp));
            }
            var groundE = skyUp + (sunP * sunUp + moonP * moonUp) * through;
            var ground = Scaled(_lowerUnit, groundE * (PhysGroundAlbedo / Mathf.PI));
            sky = Saturate(sky, ambSat);
            ground = Saturate(ground, ambSat);
            float card = CardLux(e, moonK, FloorLux), noon = CardLux(90f, moonK, FloorLux), full = CardLux(-90f, MoonFullLux / SunTopLux, FloorLux);
            float range = Mathf.Log(noon / full, 2f);
            float alpha = Mathf.Clamp01(NightStops / Mathf.Max(1f, range));
            float kxNoon = NoonCardX / (noon / LuxPerUnit);
            float kx = kxNoon * Mathf.Pow(noon / Mathf.Max(1e-12f, card), 1f - alpha);
            PhysCardX = kx * card / LuxPerUnit;
            PhysRaw = $"phys: elev {e:0.0}, card {card:G4} lux, k x{kx / kxNoon:G4} (alpha {alpha:0.####}, range {range:0.##} stops), " +
                      $"sky up {skyUpLum * LuxPerUnit:G4} lux, sun {sunN * LuxPerUnit:G4}, moon {moonN * LuxPerUnit:G4}, floor {FloorLux:G4}, " +
                      $"card x {kx * card / LuxPerUnit:G4} (noon {NoonCardX:G4}), transmit {transmit:0.###}, through {through:0.###}, ground {Lum(groundE) * LuxPerUnit:G4} lux";
            return new PhysState { Sky = sky, Ground = ground, SunE = sunP, MoonE = moonP, SkyUpLum = skyUpLum, Card = card, Kx = kx, Alpha = alpha, Through = through, GroundLux = Lum(groundE) * LuxPerUnit, Valid = true };
        }

        private const float LuxPerUnit = 6400f, SunTopLux = 133775f, MoonFullLux = 0.32f;
        // USNO Circular 171's clear sky, diffuse on the ground by the sun's elevation (lux; physical-values.md section 1).
        private static readonly float[] DifElev = { -18f, -12f, -6f, -4f, -2f, 0f, 6f, 15f, 30f, 60f, 90f };
        private static readonly float[] DifLux = { 7e-6f, 0.0044f, 3.0f, 24f, 169f, 757f, 3110f, 4850f, 7280f, 12030f, 15350f };

        /// <summary>Kasten and Young's air mass (valid to the horizon).</summary>
        private static float AirMass(float elevDeg) =>
            1f / (Mathf.Sin(elevDeg * Mathf.Deg2Rad) + 0.50572f * Mathf.Pow(elevDeg + 6.07995f, -1.6364f));

        /// <summary>The sun's light at normal incidence on the ground, clear sky (lux): one optical depth, 0.204, fitted to USNO
        /// 171's direct light (90 degrees 109 klux against 108.4, 30: 89 against 88, 15: 61 against 59.9, 6: 20.0 against 20.0).</summary>
        internal static float SunNormalLux(float elevDeg) =>
            elevDeg <= -0.83f ? 0f : SunTopLux * Mathf.Exp(-0.204f * AirMass(elevDeg));

        /// <summary>The clear sky's light on the ground (lux): USNO 171's diffuse, interpolated in log, to nautical twilight and on.</summary>
        internal static float SkyDiffuseLux(float elevDeg)
        {
            if (elevDeg <= DifElev[0]) return DifLux[0] * Mathf.Pow(10f, Mathf.Max(-20f, (elevDeg - DifElev[0]) * 0.5f));
            for (int i = 1; i < DifElev.Length; i++)
                if (elevDeg <= DifElev[i])
                {
                    float t = (elevDeg - DifElev[i - 1]) / (DifElev[i] - DifElev[i - 1]);
                    return Mathf.Exp(Mathf.Lerp(Mathf.Log(DifLux[i - 1]), Mathf.Log(DifLux[i]), t));
                }
            return DifLux[DifLux.Length - 1];
        }

        /// <summary>A white card facing up under the clear sky (lux): the sun, the sky, the moon opposite at moonK of the sun, the floor.</summary>
        internal static float CardLux(float elevDeg, float moonK, float floorLux)
        {
            return SunNormalLux(elevDeg) * UpOf(elevDeg) + SkyDiffuseLux(elevDeg)
                 + (SunNormalLux(-elevDeg) * UpOf(-elevDeg) + SkyDiffuseLux(-elevDeg)) * moonK + floorLux;
        }

        private static float UpOf(float elevDeg) => Mathf.Max(0f, Mathf.Sin(elevDeg * Mathf.Deg2Rad));

        private static Color Unit(Color c)
        {
            float l = Lum(c);
            var u = l > 1e-12f ? c * (1f / l) : Color.white;
            u.a = 0f;
            return u;
        }

        /// <summary>The surface curve: what a white card shows (gamma) under a total irradiance (the lookup's units).</summary>
        private float Curve(float irradiance, float exposure)
        {
            float x = Mathf.Max(0f, irradiance) / Mathf.PI * exposure * SurfaceExposure;
            return Mathf.Pow(1f - Mathf.Exp(-x), 1f / 2.2f);
        }

        /// <summary>A light's colour in the game's gamma space, of luminance 1, with the lights' saturation (never negative).</summary>
        private static Color Chroma(Color linear, float sat)
        {
            float l = Lum(linear);
            if (l <= 1e-8f) return new Color(1f, 1f, 1f, 0f);
            const float inv = 1f / 2.2f;
            var g = new Color(Mathf.Pow(Mathf.Max(0f, linear.r / l), inv), Mathf.Pow(Mathf.Max(0f, linear.g / l), inv), Mathf.Pow(Mathf.Max(0f, linear.b / l), inv), 0f);
            float gl = Lum(g);
            g *= 1f / Mathf.Max(1e-6f, gl);
            g = new Color(Mathf.Max(0f, 1f + sat * (g.r - 1f)), Mathf.Max(0f, 1f + sat * (g.g - 1f)), Mathf.Max(0f, 1f + sat * (g.b - 1f)), 0f);
            return g * (1f / Mathf.Max(1e-6f, Lum(g)));
        }

        /// <summary>Scales a light down so light + shade stays at or under max in every channel (keeps its hue).</summary>
        private static Color Fit(Color light, Color shade, float max)
        {
            float f = 1f;
            for (int c = 0; c < 3; c++)
                if (light[c] > 1e-6f && shade[c] + light[c] > max) f = Mathf.Min(f, Mathf.Max(0f, max - shade[c]) / light[c]);
            var r = light * f;
            r.a = 1f;
            return r;
        }

        /// <summary>Saturation around grey, on SH coefficients (a linear operation, so it holds for every direction).</summary>
        private static SphericalHarmonicsL2 Saturate(SphericalHarmonicsL2 sh, float sat)
        {
            for (int i = 0; i < 9; i++)
            {
                float r = sh[0, i], g = sh[1, i], b = sh[2, i];
                float l = 0.2126f * r + 0.7152f * g + 0.0722f * b;
                sh[0, i] = l + sat * (r - l);
                sh[1, i] = l + sat * (g - l);
                sh[2, i] = l + sat * (b - l);
            }
            return sh;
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
            // HDR on for as long as the lighting is (D68), indoors too (no bloom pop at a door). Set before the stand-down,
            // and left set between frames: the post-processing reads it before this hook. The game's options can turn it
            // back off; then it's set again here, a frame later.
            if (!cam.allowHDR)
            {
                if (!_hdrWas.ContainsKey(cam)) _hdrWas[cam] = false;
                cam.allowHDR = true;
            }
            // Only a sealed space (an ambient area where the game hides the sun and moon: the bank, the museum's basement, the
            // caves, sewers, temple and trial rooms) hands the light back to the game. In houses, the museum, the jungle tunnel
            // and the mine the physical lighting carries on, and the exposure adapts (the owner: "going inside shouldn't
            // completely swap the lighting system, it should be the same system continuously. Only interior spaces which are
            // completely sealed from the main world should have the light system change").
            bool indoor = SealedOf(c, v);
            bool inside = indoor || IndoorFlag(c, v);
            float now = Time.time;
            {
                float dti = v.LastTime > 0f ? Mathf.Clamp(now - v.LastTime, 0f, 0.25f) : 1f;
                v.Inside = Mathf.MoveTowards(v.Inside, inside ? 1f : 0f, dti / Mathf.Max(0.01f, InsideSeconds));
            }
            if (v.Outdoor < 0f) v.Outdoor = indoor ? 0f : 1f;
            else
            {
                float dt = Mathf.Clamp(now - v.LastTime, 0f, 0.25f);
                v.Outdoor = Mathf.Lerp(v.Outdoor, indoor ? 0f : 1f, 1f - Mathf.Exp(-dt * FadeRate));   // the same ease at any frame rate (run light1d-a: 0.012 left after 4 s)
                if (Mathf.Abs(v.Outdoor - (indoor ? 0f : 1f)) < 0.01f) v.Outdoor = indoor ? 0f : 1f;   // the ease's tail (run light1b-c on 1.1: 0.003 after 4 s)
            }
            // The snow on the ground where the camera stands, eased (the physical model's bounce).
            float snowTarget = ForceSnow >= 0f ? Mathf.Clamp01(ForceSnow) : SnowAt != null && SnowAt(cam.transform.position) ? 1f : 0f;
            if (v.Snow < 0f || ForceSnow >= 0f) v.Snow = snowTarget;
            else
            {
                float dt = Mathf.Clamp(now - v.LastTime, 0f, 0.25f);
                v.Snow = Mathf.MoveTowards(v.Snow, snowTarget, dt / Mathf.Max(0.01f, SnowSeconds));
            }
            v.LastTime = now;
            float w = v.Outdoor;
            // The sky reflection: the capture's cube outdoors, fading out indoors, where the game still reflected the sky.
            // Only while the capture renews: where it stops (another sky, Space, the arcade) its cube is another place's sky.
            if (UseCaptureReflection && Capture != null && Capture.Version > 0 && Capture.Cube && Time.unscaledTime - Capture.ResultTime < CaptureMaxAge)
            {
                v.ReflSaved = true;
                v.ReflMode = RenderSettings.defaultReflectionMode;
                v.ReflTexture = RenderSettings.customReflectionTexture;
                v.ReflIntensity = RenderSettings.reflectionIntensity;
                RenderSettings.defaultReflectionMode = DefaultReflectionMode.Custom;
                RenderSettings.customReflectionTexture = Capture.Cube;
                RenderSettings.reflectionIntensity = v.ReflIntensity * w * Mathf.Lerp(1f, InsideReflection, v.Inside);
            }
            if (w <= 0f) return;   // indoors: the game's own light

            // The camera's exposure (the exposure control's ratio to the time of day's): the curve and the linear values at it,
            // and the sky's. Put back in After.
            float r = CameraScale != null ? CameraScale(cam) : 1f;
            if (float.IsNaN(r) || float.IsInfinity(r) || r <= 0f) r = 1f;
            float g = Physical && _p.Valid ? Mathf.Lerp(1f, PhysSnowAlbedo / Mathf.Max(1e-3f, PhysGroundAlbedo), v.Snow) : 1f;
            if (Mathf.Abs(r - _scale) > 1e-5f || Mathf.Abs(g - _groundNow) > 1e-5f) Expose(r, g);   // against what's set, not 1: a camera whose After didn't run leaves its ratio
            _sky.SetCameraScale(r);

            v.Saved = true;
            v.Mode = RenderSettings.ambientMode;
            v.Probe = RenderSettings.ambientProbe;
            v.Sun = LightState.Of(ModTime.Sun);
            v.Moon = LightState.Of(ModTime.Moon);
            _sky.LightOwned = true;

            // Step 1g's (B), outdoors only for now: the deferred surfaces lit in linear light; the game's lights and probe stay
            // 1b's for the forward objects, x ForwardBoost, and the probe loses its L2 band (the compose subtracts what the
            // G-buffer pass wrote, which evaluates L2 per vertex: run light-g0).
            bool linear = Linear && w >= 0.999f && LinearPossible != null && LinearPossible();
            if (linear) v.LinearFrame = Time.frameCount;
            if (linear) LinearReflectionsFor(v);
            float fb = linear ? ForwardBoost : 1f;

            // With the cloud shadows bound, the lights stay on however dim their average: the gaps get T(x) / avg' back.
            bool bound = Shadows != null && Shadows.Ready;
            float sunShare = SetLight(v.Sun, _sunCI * fb, w, bound);
            float moonShare = SetLight(v.Moon, _moonCI * fb, w, bound);
            if (bound) Shadows.Bind(_through, Shadows.MapIsSun ? sunShare : moonShare);

            // The game's ambient (a flat colour, in the game's gamma space) as SH, blended out as the lighting fades in.
            var probe = _sh;
            if (w < 1f)
            {
                var game = new SphericalHarmonicsL2();
                game.AddAmbientLight(RenderSettings.ambientSkyColor.linear);
                probe = Add(Scaled(game, Gray(1f - w)), Scaled(_sh, Gray(w)));
            }
            if (linear && !LinearIdentity) probe = NoL2(Scaled(probe, Gray(Mathf.Pow(fb, 2.2f))));
            RenderSettings.ambientMode = AmbientMode.Custom;
            RenderSettings.ambientProbe = probe;
        }

        /// <summary>The linear reflections' values for this camera (DeferredReflections.shader). The capture's linear cube holds
        /// the sky in the lookup's radiance units as drawn; its up card's irradiance is Capture.Up. The ambient scales the same
        /// sky so a white card facing up shows SkyUpX, and a white card under a whole sky of radiance L has E = pi L, so a
        /// radiance in the cube is x = pi x SkyUpX / Up x L: a mirror then shows the sky as a white card under it would.</summary>
        private void LinearReflectionsFor(View v)
        {
            float share = SkyReflection * Mathf.Lerp(1f, InsideReflection, v.Inside);
            float up = Capture != null ? Lum(Capture.Up) : 0f;
            bool cube = UseCaptureReflection && CaptureFresh && Capture.CubeLinear && up > 1e-8f && SkyUpX > 0f;
            ReflSkyNow = new Vector4(cube ? Mathf.PI * SkyUpX / up * share : 0f, AmbientSatNow, cube ? 1f : 0f, 0f);
            ReflGroundNow = GroundX * share;
        }

        private static SphericalHarmonicsL2 NoL2(SphericalHarmonicsL2 sh)
        {
            for (int c = 0; c < 3; c++)
                for (int i = 4; i < 9; i++) sh[c, i] = 0f;
            return sh;
        }

        private void After(ModCamera c)
        {
            if (_scale != 1f || _groundNow != 1f) Expose(1f);
            _sky.SetCameraScale(1f);
            CloudShadows.Unbind();
            LinearLighting.Shut();
            var cam = c.Camera;
            _sky.LightOwned = false;
            if (!cam || !_views.TryGetValue(cam, out var v)) return;
            if (v.ReflSaved)
            {
                v.ReflSaved = false;
                RenderSettings.defaultReflectionMode = v.ReflMode;
                RenderSettings.customReflectionTexture = v.ReflTexture;
                RenderSettings.reflectionIntensity = v.ReflIntensity;
            }
            if (!v.Saved) return;
            v.Saved = false;
            RenderSettings.ambientMode = v.Mode;
            RenderSettings.ambientProbe = v.Probe;
            v.Sun.Restore();
            v.Moon.Restore();
        }

        /// <summary>Sets a light to the model's colour x intensity, blended from the game's by w, with full-strength shadows
        /// while it carries light (D68).</summary>
        /// <returns>The mod's share of the light set (0 to 1): through a door the game's light is blended in, and only the mod's
        /// share carries the clouds' average, so only it gets the clouds' pattern.</returns>
        private static float SetLight(LightState game, Color modCI, float w, bool keepOn = false)
        {
            var l = game.Light;
            if (!l) return 0f;
            var gameCI = game.Enabled ? game.Color * game.Intensity : Color.black;
            var ci = Color.Lerp(gameCI, modCI, w);
            float i = Mathf.Max(ci.r, Mathf.Max(ci.g, ci.b));
            float modI = w * Mathf.Max(modCI.r, Mathf.Max(modCI.g, modCI.b));
            float share = i > 1e-6f ? Mathf.Clamp01(modI / i) : 0f;
            if (i < (keepOn && modI > 1e-6f ? 1e-5f : 0.01f))
            {
                l.enabled = false;
                return 0f;
            }
            l.enabled = true;
            l.intensity = i;
            l.color = new Color(ci.r / i, ci.g / i, ci.b / i, 1f);
            l.shadowStrength = Mathf.Lerp(game.Enabled ? game.Strength : 1f, 1f, w);
            if (l.shadows == LightShadows.None) l.shadows = LightShadows.Soft;
            return share;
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

        // TOOLKIT-GAP: whether the game hides the sun and moon for this camera (GameplayCameraAmbient.Update, 1.1 and 1.2 alike):
        // the first ambient area under a 1 cm sphere at the camera, its day/night flag, then the two shadow-setting overrides.
        private readonly Collider[] _overlap = new Collider[64];
        private bool SealedOf(ModCamera c, View v)
        {
            if (!c.InAmbientTrigger) { v.SealedAt = -1f; return v.Sealed = false; }
            float now = Time.time;
            if (v.SealedAt >= 0f && now - v.SealedAt < 0.5f) return v.Sealed;
            v.SealedAt = now;
            int n = Physics.OverlapSphereNonAlloc(c.Camera.transform.position, 0.01f, _overlap, int.MaxValue, QueryTriggerInteraction.Collide);
            AmbientTrigger t = null;
            for (int i = 0; i < n && !t; i++) if (_overlap[i]) t = _overlap[i].GetComponentInParent<AmbientTrigger>();
            if (!t) return v.Sealed;   // the toolkit says inside one but none found: keep the last answer
            bool shadowsOn = QualitySettings.shadows != ShadowQuality.Disable;
            bool sunKept = t.IsUseDayNightCycleLight();
            if (!shadowsOn) { if (t.IsForceDayNightCycleLightOffForDisabledShadows()) sunKept = false; }
            else if (t.IsOverrideDisableDayNightCycleLightForDisabledShadows()) sunKept = true;
            return v.Sealed = !sunKept;
        }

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

        private void RestoreHdr()
        {
            if (_hdrWas.Count == 0) return;
            foreach (var kv in _hdrWas)
                if (kv.Key) kv.Key.allowHDR = kv.Value;
            _hdrWas.Clear();
        }

        public void Dispose()
        {
            _before?.Dispose();
            _after?.Dispose();
            RestoreHdr();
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
        private static Color Positive(Color c) => new Color(Mathf.Max(0f, c.r), Mathf.Max(0f, c.g), Mathf.Max(0f, c.b), 0f);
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
