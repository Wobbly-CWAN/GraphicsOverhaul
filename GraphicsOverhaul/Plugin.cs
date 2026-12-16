using BepInEx;
using BepInEx.Configuration;
using ModdingToolkit;

namespace GraphicsOverhaul
{
    /// <summary>
    /// Graphics Overhaul: the cartoon look with more fidelity, in every scene. The design and the order of work are in the
    /// workspace's docs (knowledge/mods/graphics-overhaul.md, D61). So far: the sky (Sky.cs) and its clouds (Clouds.cs).
    /// </summary>
    [BepInPlugin(MyPluginInfo.PLUGIN_GUID, MyPluginInfo.PLUGIN_NAME, MyPluginInfo.PLUGIN_VERSION)]
    [BepInDependency("cwan.moddingtoolkit", "0.4.3")]
    [ModNetwork(NetworkSide.Local)]
    [TestedGameVersions("1.1.0.0", "1.2.0.0")]
    public class Plugin : ToolkitMod
    {
        private ConfigEntry<SkyMode> _skyMode;
        private SkyFeature _sky;
        private ConfigEntry<bool> _cloudsOn;
        private ConfigEntry<CloudQuality> _cloudQuality;
        private CloudsFeature _clouds;
        private QualityPresets _quality;
        private ConfigEntry<bool> _lightingOn;
        private LightingFeature _lighting;
        private SkyCapture _capture;
        private ConfigEntry<AoQuality> _aoQuality;
        private ConfigEntry<SkyCaptureQuality> _captureQuality;
        private ConfigEntry<CloudShadowQuality> _shadowQuality;
        private ConfigEntry<BloomQuality> _bloomQuality;
        private CloudShadows _shadows;
        private AmbientOcclusionFeature _ao;
        private LinearLighting _linear;
        private BloomFeature _bloom;
        private EmissionClasses _emission;
        private ExposureMeter _meter;
        private ConfigEntry<bool> _weatherSounds;
        private ConfigEntry<PrecipQuality> _precipQuality;
        private PrecipFeature _precip;
        private OcclusionFeature _occ;
        private SkyVisibility _skyVis;
        private InteriorLight _interior;
        private AccumulationFeature _acc;
        private WeatherState _state;
        private WeatherAir _air;
        private ConfigEntry<bool> _wetOn;
        private ConfigEntry<WetReflectionQuality> _wetReflQuality;
        private WetnessFeature _wet;
        private ConfigEntry<bool> _snowOn;
        private SnowFeature _snow;
        private WeatherFeature _weather;
        private ConfigEntry<LampShadowQuality> _lampShadowQuality;
        private LampShadows _lampShadows;
        private LightReach _reach;
        private BrightnessOnce _brightness;
        private ConfigEntry<SsgiQuality> _ssgiQuality;
        private SsgiFeature _ssgi;
        private ConfigEntry<SunShadowQuality> _sunShadowQuality;
        private ConfigEntry<ContactShadowQuality> _contactQuality;
        private SunShadows _sunShadows;

        private void Awake()
        {
            _skyMode = Config.Bind("Sky", "Mode", SkyMode.Overhaul,
                "Overhaul: the new sky. Game: the game's own sky. Port: the game's sky drawn by the mod's copy of its shader (for testing).");
            _cloudsOn = Config.Bind("Clouds", "Enabled", true,
                "3D clouds that follow the weather, over the Overhaul sky (instead of the game's flat ones).");
            _weatherSounds = Config.Bind("Weather", "SoundsFollowSky", true,
                "The rain, snow, wind and storm sounds follow the weather as it changes (gradually, with the sky, the rain and the wind you see), and thunder plays only with lightning in view.");
            _precipQuality = Config.Bind("Weather", "Precipitation", PrecipQuality.Medium,
                "Rain and snow drawn by the mod, with wind, filling the view to the fog (a blizzard closes the fog in). Game: the game's own particles. Low, Medium, High, Ultra: how many drops.");
            _wetOn = Config.Bind("Weather", "Wetness", true,
                "Rain wets the ground where it reaches it: rough surfaces darken with a faint sheen, flat ground gathers standing water that rain ripples, walls get drips, and it all dries after. Needs \"Lit by the sky\" on.");
            _wetReflQuality = Config.Bind("Weather", "WetReflections", WetReflectionQuality.Medium,
                "Standing water and smooth wet surfaces reflect the lit world (lamps, headlights, lit windows, cars) as long, streaky reflections, traced on screen. Needs \"Wet ground in rain\" on. " +
                "Off: the sky's reflection only. Low (older cards, like a GTX 1050 Ti) and Medium at half size, High and Ultra at full size, each further and finer.");
            _snowOn = Config.Bind("Weather", "FreshSnow", false,   // off until the weather effects are reworked (owner, 2026-12-16)
                "Early and off by default: it still pops and needs work. Snow settles where it falls: fresh snow covers open ground, snowy ground gets soft drifts, and cars and footsteps leave tracks that falling snow fills in. Needs \"Lit by the sky\" on.");
            _lightingOn = Config.Bind("Lighting", "Enabled", true,
                "The world lit by the new sky: the sun, the moon and the sky's light take the sky's colours (warm at dusk, dark at night), and packed clouds soften the light.");
            _aoQuality = Config.Bind("Lighting", "AmbientOcclusion", AoQuality.Medium,
                "Soft contact shadows where things meet (XeGTAO), on the sky's light only, so lamps, windows and sunlit faces keep their brightness. Needs \"Lit by the sky\" on, and replaces the game's own outdoors. Game: the game's own (its option decides). Low (older cards, like a GTX 1050 Ti), Medium, High, Ultra.");
            _captureQuality = Config.Bind("Lighting", "SkyCapture", SkyCaptureQuality.Medium,
                "The sky's light and reflections taken from the sky as drawn, clouds included (its colours and from where it comes), instead of a model of a cloudless sky. Needs \"Lit by the sky\" on. Off: the model, and the game's reflections. Low: the sky without the clouds. Medium: with the clouds. High and Ultra: renewed twice as often.");
            _shadowQuality = Config.Bind("Lighting", "CloudShadows", CloudShadowQuality.Medium,
                "The clouds' shadows on the ground, moving with them; under a packed sky, the sun gets through only where the clouds thin. Needs \"Lit by the sky\" and the 3D clouds on. Off: the sun dims evenly by how packed the clouds are. Low, Medium, High: sharper shadows (a map of 512, 1024 or 2048 texels over 8 km), and Ultra the same as High.");
            _bloomQuality = Config.Bind("Lighting", "Bloom", BloomQuality.High,
                "A glow round lamps, flames, the sun and bright highlights. It runs with the new linear lighting only (being built; not in the menu yet). On the physical lighting it spreads a small share of all light, as a lens and the eye do, so a bulb glows and a sunlit wall doesn't visibly; fog and haze widen it. Off, Low (fewer samples), High.");
            _lampShadowQuality = Config.Bind("Lighting", "LampShadows", LampShadowQuality.Medium,
                "Shadows for the indoor and decor lights nearest you, so walls and roofs stop their light and they shine at their real brightness (the rest stay as dim as the game has them). With the new linear lighting only (being built; not in the menu yet). Off, Low (2 lights), Medium (4), High (8), Ultra (16).");
            _ssgiQuality = Config.Bind("Lighting", "ScreenSpaceGI", SsgiQuality.Off,
                "Light bouncing off what's on screen: a sunlit wall brightens the shaded street in front of it, and at night lamps and lit windows light the walls and ground round them. With the new linear lighting only (being built; not in the menu yet), outdoors. Off, Low (cheap and grainier), Medium, High (more samples), Ultra (full resolution).");
            _sunShadowQuality = Config.Bind("Lighting", "SunShadows", SunShadowQuality.Medium,
                "Soft shadows from the sun and the moon, as real sunlight casts them: sharp where a thing meets the ground, softer the farther the shadow falls from it, " +
                "with no stair-steps along their edges and no seams where their detail changes with distance. Off: the game's own. " +
                "Low (older cards, like a GTX 1050 Ti), Medium, High, Ultra: more samples, and finer shadow maps from Medium.");
            _contactQuality = Config.Bind("Lighting", "ContactShadows", ContactShadowQuality.Medium,
                "Short shadows where small things meet the ground or a wall (a fence's foot, a pot on a step, a car's tyres), traced on screen toward the sun or the moon, " +
                "for the detail the shadow maps are too coarse to catch. Needs \"Soft sun shadows\" on. Off, Low, Medium, High, Ultra: more steps.");
            _cloudQuality = Config.Bind("Clouds", "Quality", CloudQuality.Medium,
                "Low: softer cloud edges, about half the cost (older graphics cards, like a GTX 1050 Ti). Medium: sharp edges (cards like an RTX 3060 Ti). High: the clouds at full resolution everywhere (the fastest cards). To save more, turn Enabled off: the new sky stays, with the game's own clouds.");
            // Granular quality settings under one preset (D66). Each costly part adds its setting here; the cost marks come from
            // measurements (clouds, RTX 3060 Ti at 3440x1440: about 0.5 ms at Low, 1 ms at Medium, 3-4 ms at High).
            _quality = new QualityPresets(Config, Log);
            _quality.Add(_cloudQuality, heavy: true, low: CloudQuality.Low, medium: CloudQuality.Medium, high: CloudQuality.High, ultra: CloudQuality.High);
            // Not heavy: it replaces the game's MSVO. Run light1c-b (RTX 3060 Ti, 1280x720): GTAO alone Low 0.08, Medium 0.10, High
            // 0.18, Ultra 0.41 ms; the whole frame against the game's MSVO the same up to High, Ultra +0.15 ms. Untimed at native size.
            _quality.Add(_aoQuality, heavy: false, low: AoQuality.Low, medium: AoQuality.Medium, high: AoQuality.High, ultra: AoQuality.Ultra);
            // Run light1d-b (RTX 3060 Ti, 1280x720): with the clouds, 0.39 ms of GPU per face, a face a frame; the whole frame +0.31 ms.
            // Medium renews every other frame. Not marked heavy until the cloud share and the 1050 Ti are measured.
            _quality.Add(_captureQuality, heavy: false, low: SkyCaptureQuality.Low, medium: SkyCaptureQuality.Medium, high: SkyCaptureQuality.High, ultra: SkyCaptureQuality.Ultra);
            // Not timed in game yet. The map is built a band of rows a frame under a fixed budget (about 0.1 ms on an RTX 3060 Ti,
            // from look-dev R4), so the levels differ in how often the map renews, not in frame time.
            _quality.Add(_shadowQuality, heavy: false, low: CloudShadowQuality.Low, medium: CloudShadowQuality.Medium, high: CloudShadowQuality.High, ultra: CloudShadowQuality.Ultra);
            // Not timed yet; PPv2's bloom is a few blurs at falling resolution. Added to the menu once linear lighting ships.
            _quality.Add(_bloomQuality, heavy: false, low: BloomQuality.Low, medium: BloomQuality.High, high: BloomQuality.High, ultra: BloomQuality.High);
            // Heavy: each light is a cube map of shadows, six views of what's in its reach. Run light-g13 a (RTX 3060 Ti, 1280x720,
            // the village at night, frame medians against Off): Low +0.4 to 0.9 ms, Medium +1.2 to 1.8, High +2.1 to 2.4.
            // Not timed yet (wx-precip times it): thin streaks, a few tens of thousands at most.
            _quality.Add(_precipQuality, heavy: false, low: PrecipQuality.Low, medium: PrecipQuality.Medium, high: PrecipQuality.High, ultra: PrecipQuality.Ultra);
            _quality.Add(_lampShadowQuality, heavy: true, low: LampShadowQuality.Low, medium: LampShadowQuality.Medium, high: LampShadowQuality.High, ultra: LampShadowQuality.Ultra);
            // The screen-space GI isn't under the presets yet (Off by default while it's built): it joins them once timed in
            // game, likely heavy, Off at Low (the 1050 Ti's budget), and Medium, High and Ultra from there.
            // Heavy, from the estimate until wx-wet times it (RTX 3060 Ti, 3440x1440, a wet street): a ray march over the smooth
            // wet pixels, about 0.4 to 0.6 ms at Medium (half size, 20 steps) and 1 to 2 ms at High and Ultra (full size), only
            // while the ground is wet.
            _quality.Add(_wetReflQuality, heavy: true, low: WetReflectionQuality.Low, medium: WetReflectionQuality.Medium, high: WetReflectionQuality.High, ultra: WetReflectionQuality.Ultra);
            // Not timed on the RTX 3060 Ti yet (the laptop's sun-shadows runs gave the shape, not the numbers): a full-screen
            // pass per shadowed directional light, its taps by level, plus the sun's map at 4096 from Medium.
            _quality.Add(_sunShadowQuality, heavy: false, low: SunShadowQuality.Low, medium: SunShadowQuality.Medium, high: SunShadowQuality.High, ultra: SunShadowQuality.Ultra);
            _quality.Add(_contactQuality, heavy: false, low: ContactShadowQuality.Off, medium: ContactShadowQuality.Medium, high: ContactShadowQuality.High, ultra: ContactShadowQuality.Ultra);
            _quality.Reconcile();
            ModSettings.AddPage(this, "Graphics Overhaul", BuildPage);

            _sky = new SkyFeature(this, Log, _skyMode);
            _state = new WeatherState(Log);   // the weather that's here: everything below reads it
            _sky.Weather = _state;
            _clouds = new CloudsFeature(this, Log, _sky, _cloudsOn, _cloudQuality, _state);
            _lighting = new LightingFeature(this, Log, _sky, _lightingOn);
            _capture = new SkyCapture(Log, _sky, _clouds, _captureQuality);
            _lighting.Capture = _capture;
            _shadows = new CloudShadows(Log, _sky, _clouds, _shadowQuality);
            _lighting.Shadows = _shadows;
            _ao = new AmbientOcclusionFeature(this, Log, _sky, _lighting, _aoQuality);
            _linear = new LinearLighting(this, Log, _sky, _lighting);
            _ao.Linear = _linear;
            _lighting.LinearPossible = () => _ao.CanRun && _linear.Slotted;
            _bloom = new BloomFeature(this, Log, _sky, _lighting, _bloomQuality);
            _meter = new ExposureMeter(this, Log, _sky, _lighting);
            _emission = new EmissionClasses(this, Log, _lighting, _bloom, _sky);   // the glowing materials in cd/m2 on the physical model
            _lighting.CameraScale = _meter.Scale;
            _weather = new WeatherFeature(this, Log, _clouds, _state, _weatherSounds);
            _state.Places = _weather;
            _air = new WeatherAir(this, _state, () => _sky != null && _sky.Overhaul);   // the Air group's fog on each camera
            // Snow round the camera (the bounce off the ground): the field's kinds near it, else the game's rule at the point.
            _lighting.SnowAt = p => _occ != null ? _occ.Near(p, Precip.Snow, 60f) : _weather.GroundAt(p) == Precip.Snow;
            _lampShadows = new LampShadows(this, Log, _lighting, _lampShadowQuality);
            _reach = new LightReach(this, Log, _lighting);
            _brightness = new BrightnessOnce(Log);
            _ssgi = new SsgiFeature(this, Log, _sky, _lighting, _ao, _ssgiQuality);
            _sunShadows = new SunShadows(Log, _sky, _sunShadowQuality, _contactQuality);
            _occ = new OcclusionFeature(this, Log, _sky, _precipQuality);
            _occ.KindAt = _state.KindAt;
            _weather.CoverOf = _air.CoverOf = _occ.CoverOf;   // one cover: the sound loops and the air's rain haze follow it
            _precip = new PrecipFeature(this, Log, _sky, _clouds, _weather, _lighting, _precipQuality, _occ);
            if (_lampShadows != null) { _lampShadows.Precip = _precip; _lampShadows.Sky = _sky; _lampShadows.Occ = _occ; _lampShadows.Reach = _reach; }
            _wet = new WetnessFeature(this, Log, _sky, _lighting, _weather, _precip, _ao, _wetOn, _wetReflQuality);
            _snow = new SnowFeature(this, Log, _sky, _weather, _precip, _ao, _snowOn, _precipQuality);
            _precip.State = _wet.State = _snow.State = _state;   // one weather for the drops, the wet ground and the snow
            // Rain and snow per texel: the passes run while their kind lies anywhere in view.
            _snow.SnowNear = p => _occ.Near(p, Precip.Snow);
            _wet.RainNear = p => _occ.Near(p, Precip.Rain);
            _wet.Snow = _snow;   // the snow owns the pixels it covers; the wetness leaves them alone
            _skyVis = new SkyVisibility(this, Log, _sky, _lighting, _occ);   // the sky's visibility for the linear compose (step 2a)
            _lighting.SkyVisReady = () => _skyVis.Enabled && _skyVis.Ready;   // the walk-in areas that hide the sun take their sky from it
            // The interior and tunnel probes (step 6): the sky through the openings where the height field gives none, and the
            // sky's reflection occluded per pixel.
            _interior = new InteriorLight(this, Log, _sky, _lighting, _skyVis.Covers, _skyVis.BindCompute);   // the field bound and the camera's tile computed
            _linear.Interior = _interior;
            _lighting.ReflectionsPerPixel = _interior.OccludesReflections;
            // The ground remembers: water and snow per texel of the field, once a frame for every camera.
            _acc = new AccumulationFeature(Log, _sky, _occ, _state, () => _wetOn.Value || _snowOn.Value);
            _acc.RainNear = _wet.RainNear;
            _acc.SnowNear = _snow.SnowNear;
            _wet.Acc = _snow.Acc = _acc;
            PassOrder.Start(this);   // last, so its check runs after every feature recorded
            Log.LogInfo($"Graphics Overhaul {MyPluginInfo.PLUGIN_VERSION} on game {GameInfo.Version} ({GameInfo.Flavour}): sky {(_sky.Ready ? _skyMode.Value.ToString() : "off (no shaders)")}, " +
                        $"clouds {(_clouds.Ready ? (_cloudsOn.Value ? _cloudQuality.Value + " quality" : "off") : "off (no shaders)")}; lighting {(_lightingOn.Value ? "on" : "off")}, " +
                        $"ambient occlusion {(_sky.GtaoCompute && _sky.ComposeShader ? _aoQuality.Value.ToString() : "off (no shaders)")}, sky capture {(_sky.CaptureShader ? _captureQuality.Value.ToString() : "off (no shader)")}, cloud shadows {(_sky.DeferredShader && _sky.ShadowCompute ? _shadowQuality.Value.ToString() : "off (no shaders)")}, sun shadows {(_sky.SunShadowShader ? $"{_sunShadowQuality.Value} (contact {_contactQuality.Value})" : "off (no shader)")}; preset {_quality.Preset.Value}");
        }

        /// <summary>The mod's page in the toolkit's Mods window (main menu, "All worlds"). Plain ASCII labels: the game's font.</summary>
        private void BuildPage(SettingsPage page)
        {
            page.Header("Quality");
            page.Choice("Preset", _quality.Preset, new[] { QualityPreset.Low, QualityPreset.Medium, QualityPreset.High, QualityPreset.Ultra, QualityPreset.Custom });
            page.Note("Low suits older cards (a GTX 1050 Ti), Medium cards like an RTX 3060 Ti, High the fastest cards; Ultra turns everything up. " +
                      "Settings marked (heavy) cost the most frame time. Changing one yourself makes the preset Custom.");
            page.Header("Sky");
            page.Choice("Sky", _skyMode, new[] { SkyMode.Overhaul, SkyMode.Game }, m => m == SkyMode.Overhaul ? "New sky" : m == SkyMode.Game ? "Game's sky" : m.ToString());
            page.Header("Lighting");
            page.Toggle("Lit by the sky", _lightingOn);
            page.Choice(_quality.Label(_aoQuality, "Ambient occlusion"), _aoQuality, new[] { AoQuality.Game, AoQuality.Low, AoQuality.Medium, AoQuality.High, AoQuality.Ultra },
                q => q == AoQuality.Game ? "Game's own" : q.ToString());
            page.Choice(_quality.Label(_captureQuality, "Sky capture"), _captureQuality, new[] { SkyCaptureQuality.Off, SkyCaptureQuality.Low, SkyCaptureQuality.Medium, SkyCaptureQuality.High, SkyCaptureQuality.Ultra },
                q => q == SkyCaptureQuality.Low ? "Low (no clouds)" : q.ToString());
            page.Choice(_quality.Label(_shadowQuality, "Cloud shadows"), _shadowQuality, new[] { CloudShadowQuality.Off, CloudShadowQuality.Low, CloudShadowQuality.Medium, CloudShadowQuality.High, CloudShadowQuality.Ultra });
            page.Choice(_quality.Label(_sunShadowQuality, "Soft sun shadows"), _sunShadowQuality,
                new[] { SunShadowQuality.Off, SunShadowQuality.Low, SunShadowQuality.Medium, SunShadowQuality.High, SunShadowQuality.Ultra },
                q => q == SunShadowQuality.Off ? "Game's own" : q.ToString());
            page.Choice(_quality.Label(_contactQuality, "Contact shadows"), _contactQuality,
                new[] { ContactShadowQuality.Off, ContactShadowQuality.Low, ContactShadowQuality.Medium, ContactShadowQuality.High, ContactShadowQuality.Ultra });
            page.Note("Ambient occlusion, the sky capture and the cloud shadows work with \"Lit by the sky\" on; indoors and with it off, the game's own is used. The cloud shadows also need the 3D clouds.");
            page.Header("Clouds");
            page.Toggle("3D clouds", _cloudsOn);
            page.Choice(_quality.Label(_cloudQuality, "Cloud quality"), _cloudQuality, new[] { CloudQuality.Low, CloudQuality.Medium, CloudQuality.High });
            page.Header("Weather");
            page.Choice(_quality.Label(_precipQuality, "Rain and snow"), _precipQuality, new[] { PrecipQuality.Game, PrecipQuality.Low, PrecipQuality.Medium, PrecipQuality.High, PrecipQuality.Ultra },
                q => q == PrecipQuality.Game ? "Game's own" : q.ToString());
            page.Toggle("Wet ground in rain", _wetOn);
            page.Choice(_quality.Label(_wetReflQuality, "Wet reflections"), _wetReflQuality,
                new[] { WetReflectionQuality.Off, WetReflectionQuality.Low, WetReflectionQuality.Medium, WetReflectionQuality.High, WetReflectionQuality.Ultra });
            page.Toggle("Fresh snow and tracks", _snowOn);
        }

        private void Update()
        {
            _state?.Update();    // first: the weather everything reads this frame
            _brightness?.Update();
            _clouds?.Update();   // the clouds set the sky's storminess
            _weather?.Update();  // the weather's sounds follow the clouds' mood
            _sky?.Update();
            _capture?.Update(_lightingOn.Value && _sky != null && _sky.Overhaul);   // after the clouds and sky: it draws them
            _shadows?.Update(_lightingOn.Value && _sky != null && _sky.Overhaul);   // after the clouds; the lighting reads its average
            _lighting?.Update(); // it reads the sky's lookup and state, and the capture
            _linear?.Update();   // its deferred slots, while the lighting's switch is on
            _ao?.Update();
            _ssgi?.Update();
            _sunShadows?.Update();
            _meter?.Update();
            _bloom?.Update();
            _emission?.Update();
            _lampShadows?.Update();
            _precip?.Update();
            _occ?.Update();      // the height maps, for whoever asked (the drops, the wetness, the snow, the lamp guard)
            _skyVis?.Update();   // the sky's visibility over the coarse tiles the field just drew
            _interior?.Update(); // the probes' captures (a budget a frame) and their relight from the sky now
            _acc?.Update();      // on the field's tiles drawn this frame, before the wetness and the snow read it
            _wet?.Update();
            _snow?.Update();
        }

        private void OnDestroy()
        {
            PassOrder.Stop();
            _weather?.Dispose();
            _air?.Dispose();
            _meter?.Dispose();
            _lampShadows?.Dispose();
            _reach?.Dispose();
            _brightness?.Dispose();
            _snow?.Dispose();
            _wet?.Dispose();
            _precip?.Dispose();
            _interior?.Dispose();
            _skyVis?.Dispose();
            _acc?.Dispose();
            _occ?.Dispose();
            _emission?.Dispose();
            _bloom?.Dispose();
            _ssgi?.Dispose();
            _sunShadows?.Dispose();
            _linear?.Dispose();
            _ao?.Dispose();
            _lighting?.Dispose();
            _shadows?.Dispose();
            _capture?.Dispose();
            _clouds?.Dispose();
            _sky?.Dispose();
        }
    }
}
