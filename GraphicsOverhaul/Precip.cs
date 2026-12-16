// Rain and snow drawn by the mod (lighting 1f, piece 3, widened by the owner: "introduce wind, make it wider (right now it only
// rains/snows for a few meters in front of the camera), and make the particles look a lot better"). The game draws one
// particle box 20 m over the player (rain 300 or 700 drops a second, snow 400 flakes, GameplayCameraFX.cs); the mod turns its
// rate to 0 (through the weather feature, which already owns it) and draws its own per camera: layers of drops in boxes that
// wrap round the camera (Precip.shader), near and dense to far and sparse, so the view fills to the fog.
// What falls where is the occlusion field's, per drop (W1: rain and snow per texel, crossing over a sleet band at a rain
// zone's edge), so a view across the edge draws both kinds' layers. How hard it falls, the storm, the wind with its gusts
// and the snow's swirl bursts are the weather state's (WeatherState.cs: one set of numbers with inertia on the shared clock,
// so every player gets the same); per camera only the fade under cover stays.
// Everything else follows from the rain rate R (weather-design.md 3.2; PrecipPhysics.cs): the drops' sizes and count per m^3
// (Marshall-Palmer for rain, Gunn-Marshall for snow), their fall speeds, each drawn drop's opacity (it stands for k real ones,
// capped; what's over goes to the veil past the boxes), the impacts' rate, the snow's whiteout. One exaggeration knob for the
// streaks (RainBoost) and one for the impacts (ImpactBoost); the look is tuned on those (W6).
using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaul
{
    /// <summary>How many drops the mod draws (Game: the game's own particles).</summary>
    public enum PrecipQuality { Game, Low, Medium, High, Ultra }

    internal sealed class PrecipFeature : IDisposable
    {
        private readonly ManualLogSource _log;
        private readonly SkyFeature _sky;
        private readonly CloudsFeature _clouds;
        private readonly WeatherFeature _weather;
        private readonly ConfigEntry<PrecipQuality> _quality;
        private readonly ModCameraHook _before, _after;
        private Material _mat;
        private bool _failed;

        // ---- what follows from R (PrecipPhysics.cs); the two knobs for the tuning ----
        /// <summary>The streaks' exaggeration over physical (weather-design.md: one knob, starting at about 3).</summary>
        public float RainBoost = 3f, SnowBoost = 1f;
        /// <summary>The impacts' share: 1 draws the level's whole budget at ImpactFullRate mm/h and the true rate's share
        /// below it.</summary>
        public float ImpactBoost = 1f, ImpactFullRate = 30f;
        /// <summary>Snow's water equivalent for the state's rate (the state's storm is 20 to 30 mm/h of rain; a blizzard 4 to 6
        /// of water as snow).</summary>
        public float SnowWater = 0.2f;
        /// <summary>mm/h water equivalent at which the snow layers have their whole budget (fewer, not fainter, below it: a
        /// flake should read as a flake).</summary>
        public float SnowFull = 2f;
        /// <summary>s: rain's shutter (the eye's and a camera's 1/45 s); snow's from 1/180 s in calm air to rain's in a gale
        /// (SnowShutterCalm to SnowShutterWind m/s), so gentle flakes stay flakes and a blizzard's become streaks.</summary>
        public float RainShutter = 1f / 45f, SnowShutterCalm = 2f, SnowShutterWind = 14f, SnowShutterMin = 1f / 180f;
        /// <summary>The most a drawn drop's opacity can be (the rest goes to the veil); a flake's.</summary>
        public float RainCap = 0.5f, SnowCap = 0.9f;
        /// <summary>Flakes fall at their size's speed x these, by group (rimed and unrimed ones differ).</summary>
        private static readonly float[] SnowSpread = { 0.9f, 0.97f, 1.03f, 1.1f };
        // m: drawn widths. A raindrop is 1 to 4 mm, drawn 6 mm (the eye's blur: at 3 mm nearly every streak was one pixel and
        // read as hair, run wxprecip-c); its opacity is scaled for the width it's drawn at. A flake is drawn at SnowWidth for a
        // flake of SnowWidthAt mm, bigger or smaller with the rate's mean flake.
        public float RainWidth = 0.006f, SnowWidth = 0.012f, SnowWidthAt = 3.9f;
        public float MinPixels = 1f, RainMinPixels = 1.5f;     // the least width drawn (thinner: less alpha, so no flicker)
        // Rain's near fade (m): drops closer than this fade out (within a metre a streak crosses the screen).
        public float RainNear = 0.8f;
        // Rain's brightness floor: a drop shows the sky round it, never darker than the haze behind it.
        public float RainOverHaze = 1.05f, SnowOverHaze = 1.3f;
        /// <summary>Rain's light (drops, veil, splashes): a drop is a small lens showing the light round the way it's seen and a
        /// little of the sky above, so this gain on the ambient (RainUpShare of it from above, the rest from the side) is about
        /// 1: over the sky a drop is about the sky's brightness and shows against dark ground (the owner, of bright streaks over
        /// a storm sky: "what are these streaks?"; it was 1.4 with three quarters from above). RainGlint: the sun's glint.</summary>
        public float RainGain = 1f, RainUpShare = 0.5f, RainGlint = 0.6f;
        // The soft fade against what's behind (m): small for snow, so flakes near the ground don't fade before they land.
        public float RainSoft = 0.3f, SnowSoft = 0.05f;
        public float SnowFlutter = 0.12f;                      // m: the circle a flake flutters round its path
        /// <summary>Near snowflakes as ribbons along their curved path (Medium and up).</summary>
        public bool Ribbons = true;
        /// <summary>Near raindrops' segments (Medium and up): 2 runs a ribbon through the drop now, half a shutter ago and a
        /// shutter ago, each as the camera saw it, so a turning camera curves the streaks; 1 a straight streak.</summary>
        public int RainSegments = 2;
        // The whiteout (F12): falling snow's extinction (PrecipPhysics.SnowExtinction x WhiteoutBoost) and blowing snow's in a
        // gale (BlowMax per m from BlowFrom to BlowTo m/s at the ground), with the in-scattered colour: the light at the flakes
        // x the snow's albedo (white by day, dark at night). Under cover the near air clears (the camera's cover).
        public float WhiteoutBoost = 1f, BlowMax = 0.008f, BlowFrom = 10f, BlowTo = 20f, SnowAlbedo = 0.9f;
        // The whiteout over the sky and the clouds (Sky.shader, CloudComposite.shader): the snow a view up crosses, the falling
        // snow's over WhiteoutColumn m and the blowing snow's over BlowColumn m, towards the fog's colour. A view up to the clouds
        // crosses about 1 km of falling snow, which would close the sky in light snow too (5/km: a depth of 5); 300 m keeps the
        // clouds' shapes faint in light snow (a depth of 1.5 overhead) and closes the sky in a blizzard (38/km: 11).
        public float WhiteoutColumn = 300f, BlowColumn = 20f;
        /// <summary>s: the fade when the camera goes under cover (the amount itself has the state's inertia).</summary>
        public float EaseSeconds = 2f;
        /// <summary>m: a kind is drawn when it falls within this of the camera (the field decides each drop).</summary>
        public float KindReach = 200f;
        /// <summary>The camera's velocity (the veil's share, the self-test's): smoothed over this (s); faster than MaxCamSpeed
        /// m/s is a jump.</summary>
        public float CamVelSmooth = 0.1f, MaxCamSpeed = 90f;
        /// <summary>The camera's pose history for the streaks (each point of a streak seen by the camera as it was then):
        /// moving faster than MaxCamSpeed or turning faster than MaxCamTurn degrees/s, or a gap over HistorySeconds, is a jump
        /// (a pin, a respawn, a cut) and starts it again, so a jump doesn't smear the drops.</summary>
        public float MaxCamTurn = 1440f, HistorySeconds = 0.25f;
        // The lamps on the drops: the nearest spot lights (street lamps, car lights) whose reach comes within LampReach of the
        // camera, at most the level's count. Point lights are the game's indoor and decor lights (light-g11), whose light would
        // reach the rain outside through their walls: off unless PointLamps.
        public float LampGain = 1f;
        public float LampReach = 60f;
        public bool PointLamps = false;
        public static int LampCount(PrecipQuality q) => q == PrecipQuality.Low ? 4 : q == PrecipQuality.Medium ? 8 : q == PrecipQuality.High ? 12 : q == PrecipQuality.Ultra ? 16 : 0;
        // Layers: the box's size (m) and its drops at Medium (the quality scales them); the count is the budget and k absorbs
        // the rest. Two boxes: past them rain is the veil and snow the whiteout (the far layer drew 60,000 sub-pixel quads).
        public float[] LayerBox = { 16f, 50f };
        // Snow's: 16000 and 70000 before the owner's "a bit less dense but going further forward" (2026-12-16), with the
        // flakes past 3 m drawn wider (SnowFarGrow).
        public int[] RainLayerDrops = { 32000, 90000 }, SnowLayerDrops = { 12000, 56000 };
        /// <summary>How much of each box lies below the camera (the rest above): drops under the ground are culled, so a box
        /// centred on the camera wasted half of them.</summary>
        public float BoxBelow = 0.3f, BoxBelowMax = 0.75f, BoxGround = 2f;
        // Each box sits ahead of the camera by this share of its size, along the view flattened to the ground (the owner: "it
        // should go further in front of the camera. Right now, i'm in a car, and there are no rain effects in front of the
        // car"). Its sides, top and bottom fade over EdgeSoft, TopSoft and BottomSoft, and the box inside it takes over.
        public float BoxAhead = 0.3f, EdgeSoft = 0.35f, TopSoft = 0.2f, BottomSoft = 0.1f;
        // The veil: shells from each of these radii to the next (m), each a sheet drawn at its inner radius that integrates
        // the rain along a pixel's ray to the scene or the shell's end (so the haze grows smoothly with distance: a sheet with
        // its whole band at one radius drew a seam on the ground that travelled with the camera, F2); Low fewer, thicker
        // shells. Segments round and rows from VeilLow to VeilHigh degrees of elevation, the streaks' contrast (0 a plain
        // haze). At most 6 shells, and the near shell (Precip.shader's GO_VEIL_SHEETS). Nearly straight down and up: from 10 m up the rays below
        // -35 degrees (where it stopped) had no veil, so the middle box's capped drops there lost about 0.7 of their light and
        // the light per metre rose with distance (F2 from 10 m up, wxprecip-w2c-1.1); at eye height those rays meet the ground
        // before the first sheet, where the depth test drops its pixels early.
        public float[] VeilEdges = { 6f, 12f, 24f, 48f, 96f, 192f, 384f }, VeilEdgesLow = { 6f, 24f, 96f, 384f };
        /// <summary>Snow has no veil for what the cap holds back, so each of the middle box's flakes (k_mid / k_near times a
        /// near flake's light) is drawn wider, at most this many times, until the cap shows as much of its light as the near
        /// box shows of a flake of its size and path (Precip.shader, per flake: the boxes hand over at one light per metre,
        /// F2). The ratio is about 7 (the boxes' volumes over their budgets, the same at every level), and a streak needs all
        /// of it in width (a dot its root, about 2.6), so 8 hands over all of it: at 5 a blizzard's middle box kept 0.75 to
        /// 0.85 of the near box's light per metre where the wind ran across the view (wxprecip-w2d2-1.2: F2's step).</summary>
        public float SnowGrowMax = 8f;
        public int VeilSegments = 48, VeilRows = 12;
        public float VeilLow = -85f, VeilHigh = 85f, VeilContrast = 0.6f;
        /// <summary>The veil's streaks by how wide a drawn drop is there (pixels): fully at x and up, a uniform haze at y and
        /// under (at 1440 rows full to 10 m, gone by 17 m): far rain is a grey curtain, its light the same, not a screen door
        /// of crisp lines over the sky.</summary>
        public Vector2 VeilStreakPx = new Vector2(0.75f, 0.45f);
        // The wind's eddies (Precip.shader's Eddies): their reach (m) in calm air, a rain storm and a blizzard, and their rate.
        // A blizzard's wind is gusty and swirls (the owner: "wind strength and direction isn't constant, they change a lot, and
        // you often get the effect of swirls"): the eddies move drops several metres off their line, and the wind's direction
        // wanders up to StormVeer radians in a storm.
        // Rain is heavy: small eddies barely move it (the owner: "the swirling works very well for snow, because snow particles
        // are light, but not that well for rain which is heavy"), so it sways with the gusts as a whole.
        public float EddyCalm = 0.15f, EddyBlizzard = 4f, EddyRate = 1.1f, EddyVertical = 0.35f;
        public float EddyRainCalm = 0.05f, EddyRainStorm = 0.3f;
        // Snow swirls in bursts (the owner: "swirling shouldn't be on all the time, but only some times when it gets more
        // intense"); the bursts are the weather state's (on the shared clock); their gust and eddies are applied here.
        public float EddySnowBurst = 1.2f, BurstGust = 0.4f;
        /// <summary>The swirl burst of the camera drawn last (the self-test's); each view keeps its own.</summary>
        public float BurstNow { get; private set; }
        /// <summary>The swirl burst on this camera's last frame, 0 before it has drawn.</summary>
        public float BurstOf(Camera cam) => cam && _views.TryGetValue(cam, out var v) ? v.Burst : 0f;
        public float StormVeer = 0.6f;
        // The top-down height map is OcclusionFeature's (Occlusion.cs); these forward to it for the self-tests.
        public int MapSkipped => _occ.MapSkipped;
        public bool MapSkipMovers { get => _occ.MapSkipMovers; set => _occ.MapSkipMovers = value; }
        // Depth of field on the drops, as a lens focused on the player (the owner's snow reference: near flakes are soft discs):
        // the focus (m), the blur circle's diameter (pixels at 1 m, at 1080 rows), the least alpha share a blurred drop keeps,
        // the largest blur (pixels at 1080 rows).
        // 12 px was a 35 mm f/2.8's aperture at the game's 60 degrees: a flake 2 m off blurred 5 px at 1440 rows, too little to
        // see (the owner's blizzard shot: near flakes sharp as confetti). 40 is about an 85 mm f/1.8's (43 mm across): at 1440
        // rows a flake 1 m off is a 45 px soft disc, 2 m 18 px, 3 m 9 px, sharp from about 4 to 12 m.
        public float DofFocus = 6f, DofAperture = 40f, DofKeep = 0.15f, DofMax = 90f;
        // Snowflakes (the owner: "a bit of randomness instead of perfect rectangles or squares"): the size spread (a factor of
        // 2^spread either way), the share of clumps and how much bigger, the outline's irregularity.
        public float FlakeSpread = 0.8f, FlakeClumps = 0.06f, FlakeClumpSize = 2.5f, FlakeIrregular = 1f;
        // Snow near the camera and on the ground (the owner, 2026-12-16: "snow feels like it blows a lot in your face, but like
        // 3m in front it's not snowing anymore... more connected to the environment"): the share of flakes kept at the camera,
        // rising to all by SnowNearFull m; a landed flake rests where it landed for SnowRest s, fading; the sun's light on a
        // flake goes through the field (in a building's shadow a flake is lit by the sky alone).
        public float SnowNearKeep = 0.3f, SnowNearFull = 3f, SnowRest = 0.6f;
        // Snow further out: a flake drawn SnowFarGrow times as wide from SnowGrowFrom to SnowGrowTo m (smoothly), so past the
        // depth of field it still reads as a flake: below a pixel it was a faint dot and the snow seemed to stop 3 m out.
        public float SnowFarGrow = 2f, SnowGrowFrom = 3f, SnowGrowTo = 15f;
        // Snow's far box, past the middle one (the owner: "going further forward"; the middle box ends about 40 m ahead and
        // the fog 90 to 150 m out): SnowFarBox m across, SnowFarAhead of it ahead, SnowFarDrops at Medium, one segment each,
        // grown to the near box's light at most SnowFarGrowMax times and SnowFarMaxPx pixels (at 1080 rows), so it fades in
        // fainter than the middle box where they meet and its flakes get smaller and fainter into the fog. 0 drops: none.
        public float SnowFarBox = 112f, SnowFarAhead = 0.4f, SnowFarGrowMax = 32f, SnowFarMaxPx = 2.5f;
        public int SnowFarDrops = 20000;
        public bool SnowShade = true;
        // Rain's impacts: slots in a box round the camera (at Medium; x the level), each showing for SplashLife, as many as the
        // true impact rate's budgeted share. An impact is a crown of sheets (CrownRadius, CrownHeight m, CrownLife s: real ones
        // are 1 to 3 cm and 10 to 20 ms, drawn a little bigger and slower to read), droplets thrown out at DropSpeedMin to
        // DropSpeedMax m/s (30 to 70 degrees up, so they fly 0.08 to 0.3 s), and a soft ripple (RippleRadius m, RippleLife s).
        // Smaller, fainter and nearer than before W2b (F3, F4: "too few, too big, too bright").
        public float SplashBox = 16f, SplashLife = 0.35f, SplashFade = 14f, SplashAlpha = 0.4f;
        public float CrownRadius = 0.03f, CrownHeight = 0.04f, CrownLife = 0.12f, RippleRadius = 0.1f, RippleLife = 0.22f;
        public float DropSpeedMin = 0.8f, DropSpeedMax = 1.6f, DropWidth = 0.004f;
        public int SplashSlots = 4000;
        // Quads per impact by level (Low to Ultra): the crown's sheets and the most droplets (each impact throws 3 to that many),
        // and one for the ripple: 11, 15, 18 and 21 quads. Fewer slots at Low (QualityScale) too.
        public static int CrownSheets(PrecipQuality q) => q == PrecipQuality.Low ? 6 : q == PrecipQuality.Medium ? 8 : q == PrecipQuality.High ? 10 : 12;
        public static int MaxDroplets(PrecipQuality q) => q == PrecipQuality.Low ? 4 : q == PrecipQuality.Medium ? 6 : q == PrecipQuality.High ? 7 : 8;
        /// <summary>The self-test's: the amount forced (0 to 1, today's scale: R from it) and the kind ("rain", "snow"), or -1 /
        /// null for the weather's.</summary>
        public float ForceAmount = -1f, ForceStorm = -1f;
        public string ForceKind = null;
        /// <summary>The self-test's: everything as now (amount, wind, fog, maps) but no drops, veil or splashes drawn.</summary>
        public bool HideDrops = false;
        /// <summary>The self-test's: the splashes alone not drawn.</summary>
        public bool HideSplashes = false;
        /// <summary>The self-test's: the veil alone not drawn.</summary>
        public bool HideVeil = false;
        /// <summary>The self-test's: the boxes' drops and the splashes not drawn, the veil alone.</summary>
        public bool HideBoxes = false;
        /// <summary>The self-test's: drops and veil drawn under cover too (the height map not read: the layers alone, F2).</summary>
        public bool TestNoCover = false;
        /// <summary>The self-test's: drops and veil under the static top only (no bodies' roofs from the dynamic layer).</summary>
        public bool TestNoBodies = false;
        /// <summary>The self-test's: only drops (and veil sheets) at a view depth in this band (m) drawn; y 0 for all.</summary>
        public Vector2 TestBand = Vector2.zero;
        /// <summary>The self-test's: the surface wind forced (m/s), or -1 for the state's.</summary>
        public float ForceWind = -1f;
        /// <summary>The self-test's streak geometry: drops hang still (no fall, wind or eddies: only the camera's motion streaks
        /// them), the share of drops drawn (0 all), drawn as solid white capsules.</summary>
        public bool TestStill = false, TestSolid = false;
        /// <summary>The self-test's: drops drawn as their profile alone (the blur's shape, magenta, without their opacity).</summary>
        public bool TestShape = false;
        public float TestKeep = 0f;
        /// <summary>The self-test's light measure: TestLightCam's drops and veil drawn white onto TestLight (cleared black)
        /// instead of onto its frame, so each pixel holds their coverage (1 - the product of (1 - alpha)), linear, free of what's
        /// behind them and of the post stack. The frame itself shows none.</summary>
        public RenderTexture TestLight = null;
        public Camera TestLightCam = null;
        /// <summary>The self-test's: with TestLight, the scene's view depth per pixel (m) drawn onto this (RFloat, TestLight's
        /// size) first, the same way up, so the open pixels are exact.</summary>
        public RenderTexture TestDepth = null;

        /// <summary>A camera's numbers on its last frame (the self-test's; one object per camera, filled in place).</summary>
        public sealed class Stats
        {
            public float Rate, Share, RainCount, SnowCount, Flux, SplashRate, VeilSigma, SnowSigma, AirSigma, RainShutter, SnowShutter;
            public float RainK0, RainK1, RainLeft0, RainLeft1, SnowK0, SnowK1, SnowK2, RainFall, SnowFall;
            public int RainDrops, SnowDrops, Sheets, Splashes;
            public bool RainOn, SnowOn;
            public Vector3 CamVel;
            /// <summary>Over rain's shutter, the camera's turn (degrees) and move (m) from its pose history; the history's starts
            /// again after a jump (counted).</summary>
            public float Turned, Moved;
            /// <summary>The fog end drawn with (after the whiteout); the snow's middle flakes' light against a near flake's
            /// (k_mid / k_near, which their growth makes up; 0 none).</summary>
            public float FogEnd, SnowGrow;
            public int Jumps;
            /// <summary>The fog colour drawn with, the snow's (the light at the flakes x the albedo), the snow's share of
            /// the extinction.</summary>
            public Color Whiteout, SnowLight;
            public Color FlakeLight;
            public float SnowShare;
            /// <summary>The whiteout's depth a view straight up crosses (the sky and the clouds behind the snow; 0 none).</summary>
            public float SkyDepth;
        }
        /// <summary>A camera's numbers (null before it has drawn).</summary>
        public Stats StatsOf(Camera c) => c && _views.TryGetValue(c, out var v) ? v.Stats : null;

        private sealed class View
        {
            public CommandBuffer Cb;
            public MaterialPropertyBlock[] Props;   // [kind x 2 + layer]: rain near, rain middle, snow near, snow middle; 4 the splashes, 5 the veil, 6 snow far
            public Vector3[,,] Disp = new Vector3[2, 3, 4];   // kind, layer, size group
            public Precip Kind = Precip.None;
            public float Amount, Storm, Heavy, Wind = -1f, LastTime = -1f, Share, SnowAir;
            public int Drops;
            public float FogEnd = -1f;
            public bool FogSaved;
            public float FogStartWas, FogEndWas;
            public Color FogColorWas;
            public float Target;
            public float Burst;
            public int Splashes;
            public Vector3 LastPos, CamVel;
            public Vector4 BoxNear, BoxMid, BoxFar;
            public bool HasPos;
            // The camera's poses (newest at HHead), for the streaks.
            public const int Hist = 16;
            public readonly float[] HT = new float[Hist];
            public readonly Vector3[] HP = new Vector3[Hist];
            public readonly Quaternion[] HR = new Quaternion[Hist];
            public int HN, HHead;
            public readonly int[] Count = new int[5];   // what each layer draws this frame (Props' order; 4 snow far)
            public readonly Stats Stats = new Stats();
        }
        private readonly Dictionary<Camera, View> _views = new Dictionary<Camera, View>();
        private readonly Vector3[] _dirs = { Vector3.up, new Vector3(1, 0, 0), new Vector3(-1, 0, 0), new Vector3(0, 0, 1), new Vector3(0, 0, -1) };
        private readonly Color[] _shOut = new Color[5];
        private readonly List<Light> _lamps = new List<Light>();
        private float _lampsListed = -100f;
        private readonly Vector4[] _lPos = new Vector4[16], _lCol = new Vector4[16], _lDir = new Vector4[16], _lCone = new Vector4[16];
        private readonly List<(float Key, Light L)> _near = new List<(float, Light)>();
        /// <summary>The lamps on the drops for the last camera drawn (the self-test's).</summary>
        public int LampsNow { get; private set; }

        public bool Active => !_failed && !_weather.Broken && _quality.Value != PrecipQuality.Game && _sky.PrecipShader;

        private readonly LightingFeature _lighting;

        private readonly OcclusionFeature _occ;
        /// <summary>The weather here (WeatherState.cs); the plugin sets it.</summary>
        public WeatherState State { get; set; }
        private readonly Func<Camera, bool> _keep;

        public PrecipFeature(BaseUnityPlugin mod, ManualLogSource log, SkyFeature sky, CloudsFeature clouds, WeatherFeature weather, LightingFeature lighting, ConfigEntry<PrecipQuality> quality, OcclusionFeature occ)
        {
            _log = log;
            _occ = occ;
            // A map while something falls here or is about to (the drops' own buffer comes with the first draw).
            _keep = c => Active && _views.TryGetValue(c, out var v) && (v.Amount > 0f || v.Target > 0f);
            _occ.KeepMaps.Add(_keep);
            _lighting = lighting;
            _sky = sky;
            _clouds = clouds;
            _weather = weather;
            _quality = quality;
            _before = ModCameras.OnBeforeRender(mod, "precipitation", Before, 5);   // after the lighting (-10) set the ambient and lights
            _after = ModCameras.OnAfterRender(mod, "precipitation", After, 5);
        }

        public static float QualityScale(PrecipQuality q) => q == PrecipQuality.Low ? 0.35f : q == PrecipQuality.Medium ? 1f : q == PrecipQuality.High ? 1.5f : q == PrecipQuality.Ultra ? 2f : 0f;

        /// <summary>A camera's height map now (the self-test's): its box (x, z of the low corner, size, 1 when made) and texture.</summary>
        public (Vector4 Box, RenderTexture Map, int Splashes) HeightOf(Camera c)
        {
            var (box, map) = _occ.HeightOf(c);
            return (box, map, c && _views.TryGetValue(c, out var v) ? v.Splashes : 0);
        }

        /// <summary>Who needs a camera's height map kept current even with nothing falling (the wetness while it dries, the
        /// snow while it lies); any of them asking is enough.</summary>
        public List<Func<Camera, bool>> KeepMaps => _occ.KeepMaps;
        /// <summary>Who needs the fine tiles only round some points (the lamp guard): OcclusionFeature.KeepNear.</summary>
        public List<Action<Camera, List<Vector3>>> KeepNear => _occ.KeepNear;

        /// <summary>A camera's height map and its box (x, z of the low corner, size, 1), if it has one.</summary>
        internal bool MapOf(Camera c, out Texture map, out Vector4 box) => _occ.MapOf(c, out map, out box);

        /// <summary>The amount a camera is heading for (the self-test's).</summary>
        public float TargetOf(Camera c) => c && _views.TryGetValue(c, out var v) ? v.Target : -1f;

        /// <summary>A camera's state now (the self-test's).</summary>
        public (string Kind, float Amount, float Storm, float Wind, int Drops, float FogEnd) StateOf(Camera c) =>
            c && _views.TryGetValue(c, out var v) ? (v.Kind.ToString(), v.Amount, v.Storm, v.Wind, v.Drops, v.FogEnd) : ("none", 0f, 0f, 0f, 0, -1f);

        /// <summary>Every frame: the game's particles off while the mod draws, and cameras gone dropped.</summary>
        public void Update()
        {
            _weather.GameShare = Active ? 0f : 1f;
            List<Camera> gone = null;
            foreach (var kv in _views) if (!kv.Key) (gone ??= new List<Camera>()).Add(kv.Key);
            if (gone != null) foreach (var c in gone) { Free(_views[c]); _views.Remove(c); }
        }

        private static void Free(View v)
        {
            v.Cb?.Release();
        }

        private void Before(ModCamera c)
        {
            var cam = c.Camera;
            if (!cam) return;
            Shader.SetGlobalVector(IdWhiteout, Vector4.zero);   // set again below where snow falls on this camera
            if (!Active)
            {
                if (_views.TryGetValue(cam, out var old)) { old.Cb?.Clear(); old.Drops = 0; }
                return;
            }
            try { Draw(c, cam); }
            catch (Exception e)
            {
                _failed = true;
                _weather.GameShare = 1f;
                _log.LogWarning($"Precipitation: {e.Message}; the game's rain and snow are back");
                foreach (var v in _views.Values) v.Cb?.Clear();
            }
        }

        // Scratch, so a frame allocates nothing.
        private readonly float[] _d = new float[4];
        private readonly Vector3[] _gVel = new Vector3[4];
        private readonly float[] _gArea = new float[4], _gPath = new float[4];
        private readonly Vector4[] _grp = new Vector4[4], _disp = new Vector4[4], _sheets = new Vector4[7], _veilRel = new Vector4[4];
        /// <summary>The self-test's cover for the shader (_GOPrecipTest.w): 0 as drawn, 1 none, 2 the static top only.</summary>
        private float TestCover => TestNoCover ? 1f : TestNoBodies ? 2f : 0f;
        private static readonly int IdBox = Shader.PropertyToID("_GOPrecipBox"), IdInner = Shader.PropertyToID("_GOPrecipInner"),
            IdEdge = Shader.PropertyToID("_GOPrecipEdge"), IdDisp = Shader.PropertyToID("_GOPrecipDisp"), IdGroup = Shader.PropertyToID("_GOPrecipGroup"),
            IdVel = Shader.PropertyToID("_GOPrecipVel"), IdSize = Shader.PropertyToID("_GOPrecipSize"), IdLook = Shader.PropertyToID("_GOPrecipLook"),
            IdMode = Shader.PropertyToID("_GOPrecipMode"), IdDof = Shader.PropertyToID("_GOPrecipDof"), IdFlake = Shader.PropertyToID("_GOPrecipFlake"),
            IdNear = Shader.PropertyToID("_GOPrecipNear"), IdFar = Shader.PropertyToID("_GOPrecipFar"),
            IdAmbUp = Shader.PropertyToID("_GOPrecipAmbUp"), IdAmbSide = Shader.PropertyToID("_GOPrecipAmbSide"), IdSun = Shader.PropertyToID("_GOPrecipSun"),
            IdSunDir = Shader.PropertyToID("_GOPrecipSunDir"), IdFog = Shader.PropertyToID("_GOPrecipFog"), IdFogColor = Shader.PropertyToID("_GOPrecipFogColor"),
            IdScreen = Shader.PropertyToID("_GOPrecipScreen"), IdLightPos = Shader.PropertyToID("_GOPrecipLightPos"), IdLightCol = Shader.PropertyToID("_GOPrecipLightCol"),
            IdLightDir = Shader.PropertyToID("_GOPrecipLightDir"), IdLightCone = Shader.PropertyToID("_GOPrecipLightCone"), IdLights = Shader.PropertyToID("_GOPrecipLights"),
            IdTurb = Shader.PropertyToID("_GOPrecipTurb"), IdSplashBox = Shader.PropertyToID("_GOPrecipSplashBox"), IdSplash = Shader.PropertyToID("_GOPrecipSplash"),
            IdSplashCrown = Shader.PropertyToID("_GOPrecipSplashCrown"), IdSplashDrop = Shader.PropertyToID("_GOPrecipSplashDrop"),
            IdSplashLook = Shader.PropertyToID("_GOPrecipSplashLook"), IdVeilSheet = Shader.PropertyToID("_GOVeilSheet"), IdVeil = Shader.PropertyToID("_GOVeil"),
            IdVeilFall = Shader.PropertyToID("_GOVeilFall"), IdVeilWind = Shader.PropertyToID("_GOVeilWind"), IdVeilNear = Shader.PropertyToID("_GOVeilNear"),
            IdVeilMid = Shader.PropertyToID("_GOVeilMid"), IdViewHalf = Shader.PropertyToID("_GOPrecipViewHalf"),
            IdViewFull = Shader.PropertyToID("_GOPrecipViewFull"), IdTest = Shader.PropertyToID("_GOPrecipTest"),
            IdRain = Shader.PropertyToID("_GOPrecipRain"), IdVeilLook = Shader.PropertyToID("_GOVeilLook"),
            IdVeilLeft = Shader.PropertyToID("_GOVeilLeft"), IdVeilRel = Shader.PropertyToID("_GOVeilRel"),
            IdWhiteout = Shader.PropertyToID("_GOWhiteout"), IdWhiteoutUp = Shader.PropertyToID("_GOWhiteoutUp");

        private void Draw(ModCamera c, Camera cam)
        {
            if (!_mat) _mat = new Material(_sky.PrecipShader) { hideFlags = HideFlags.HideAndDontSave };
            if (!_views.TryGetValue(cam, out var v)) _views[cam] = v = new View();
            if (v.Cb == null)
            {
                v.Cb = new CommandBuffer { name = "GraphicsOverhaul precipitation" };
                v.Props = new MaterialPropertyBlock[7];
                for (int i = 0; i < v.Props.Length; i++) v.Props[i] = new MaterialPropertyBlock();
                PassOrder.Place(cam, CameraEvent.AfterForwardAlpha, v.Cb, PassOrder.Rank.Precip);
            }
            float now = Time.time;
            float dt = v.LastTime < 0f ? 0f : Mathf.Clamp(now - v.LastTime, 0f, 0.25f);
            v.LastTime = now;
            var stats = v.Stats;

            // The camera's own motion: its smoothed velocity (the veil's share, the self-test's) and its pose history, from which
            // each streak's points are seen as the camera saw them over the shutter (rain slants toward a moving car, F1; a
            // turning camera streaks and curves the drops).
            var pos = cam.transform.position;
            if (dt > 0f)
            {
                var raw = v.HasPos ? (pos - v.LastPos) / dt : Vector3.zero;
                if (raw.magnitude > MaxCamSpeed) raw = Vector3.zero;   // a jump (a teleport, a respawn)
                v.CamVel = Vector3.Lerp(v.CamVel, raw, 1f - Mathf.Exp(-dt / Mathf.Max(1e-3f, CamVelSmooth)));
            }
            v.LastPos = pos;
            v.HasPos = true;
            Remember(v, now, pos, cam.transform.rotation);
            var nowToWorld = Matrix4x4.TRS(pos, cam.transform.rotation, Vector3.one);

            // How hard it falls: the weather state's rate R (mm/h); what falls where: the field, per drop. A kind is drawn when it
            // falls anywhere near (both across a rain zone's edge).
            var st = State;
            bool live = st != null && st.Live;
            bool forced = ForceKind == "rain" || ForceKind == "snow";
            float rate = ForceAmount >= 0f ? PrecipPhysics.RateForAmount(ForceAmount) : live ? st.Rate : 0f;
            float amount = ForceAmount >= 0f ? ForceAmount : live ? st.Amount : 0f;
            float heavy = ForceAmount >= 0f ? Mathf.Clamp01((ForceAmount - 0.35f) / 0.65f) : live ? st.Heavy : 0f;
            float storm = ForceStorm >= 0f ? ForceStorm : live ? st.Storm : 0f;
            Precip here = ForceKind == "rain" ? Precip.Rain : ForceKind == "snow" ? Precip.Snow : live ? st.KindAt(pos) : Precip.None;
            bool rainOn = forced ? ForceKind == "rain" : live && _occ.Near(pos, Precip.Rain, KindReach);
            bool snowOn = forced ? ForceKind == "snow" : live && _occ.Near(pos, Precip.Snow, KindReach);
            // Indoors: the game's ambient areas (it does the same with its own rain). Elsewhere the field keeps drops out of
            // buildings and from under roofs; the lighting's indoor flag only stands in while there's no field.
            bool haveMap = _occ.MapOf(cam, out var mapTex, out var mapBoxNow);
            bool covered = c.InAmbientTrigger || (!haveMap && _lighting != null && _lighting.InsideOf(cam) > 0.5f) || (!rainOn && !snowOn);
            v.Target = covered ? 0f : amount;
            v.Share = Mathf.MoveTowards(v.Share, covered ? 0f : 1f, EaseSeconds > 0f ? dt / EaseSeconds : 1f);
            v.Kind = here != Precip.None ? here : rainOn ? Precip.Rain : snowOn ? Precip.Snow : Precip.None;
            v.Amount = amount * v.Share;
            v.Storm = storm;
            v.Heavy = heavy;
            bool snowHere = v.Kind == Precip.Snow;
            float cover = _occ.CoverOf(cam);

            // The wind: the state's one wind (its direction aloft, its surface speed for each kind), its gusts and the snow's
            // bursts from the shared clock; a storm veers it quickly, a burst more.
            var wd0 = live ? st.WindAloft : Vector2.zero;
            wd0 = wd0.sqrMagnitude > 1e-6f ? wd0.normalized : new Vector2(1f, 0f);
            float burst = live ? st.Burst : 0f;
            v.Burst = snowHere ? burst : 0f;
            BurstNow = v.Burst;
            float gust = live ? st.Gust : 1f;
            float veer0 = live ? st.Veer : 0f;

            // The camera's light, as the forward objects get it (the lighting set it before this hook). The probe holds linear
            // light and the forward objects turn it to the frame's gamma (ShadeSH9 in a gamma project): so do the drops.
            var sh = RenderSettings.ambientProbe;
            sh.Evaluate(_dirs, _shOut);
            var ambUp = Gamma(_shOut[0]);
            var ambSide = Gamma((_shOut[1] + _shOut[2] + _shOut[3] + _shOut[4]) * 0.25f);
            var (sunCol, sunDir) = KeyLight();
            int lamps = PickLamps(pos, LampCount(_quality.Value));
            LampsNow = lamps;

            // The whiteout (F12): where snow falls on this camera its extinction adds to the air's, and the fog takes the light
            // the flakes scatter (their light x the snow's albedo). Under cover the near air clears.
            v.FogSaved = true;
            v.FogStartWas = RenderSettings.fogStartDistance;
            v.FogEndWas = RenderSettings.fogEndDistance;
            v.FogColorWas = RenderSettings.fogColor;
            v.SnowAir = Mathf.MoveTowards(v.SnowAir, snowHere && snowOn ? 1f : 0f, EaseSeconds > 0f ? dt / EaseSeconds : 1f);
            float rs = rate * SnowWater;
            float windSnow = (live ? st.SurfaceWind(Precip.Snow) : 0f) * gust * (1f + BurstGust * burst);
            var flakeLight = 0.5f * (ambUp + ambSide) + 0.5f * sunCol;
            float sigmaFall = WhiteoutBoost * PrecipPhysics.SnowExtinction(rs) * v.SnowAir * (1f - 0.8f * cover);
            float sigmaBlow = BlowMax * Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(BlowFrom, BlowTo, windSnow)) * Mathf.Clamp01(rs / 0.5f)
                              * v.SnowAir * (1f - 0.8f * cover);
            float sigmaSnow = sigmaFall + sigmaBlow;
            float sigmaAir = 3f / Mathf.Max(1f, v.FogEndWas);
            stats.AirSigma = sigmaAir;
            stats.SnowSigma = 0f;
            stats.FlakeLight = flakeLight;
            stats.Whiteout = v.FogColorWas;
            stats.SnowLight = SnowAlbedo * flakeLight;
            stats.SnowShare = 0f;
            stats.SkyDepth = 0f;
            if (sigmaSnow > 1e-6f && RenderSettings.fog && RenderSettings.fogMode == FogMode.Linear)
            {
                float total = sigmaAir + sigmaSnow, w = sigmaSnow / total;
                var white = SnowAlbedo * flakeLight;
                white.a = v.FogColorWas.a;
                RenderSettings.fogEndDistance = 3f / total;
                RenderSettings.fogStartDistance = Mathf.Lerp(v.FogStartWas, 0f, w);
                RenderSettings.fogColor = Color.Lerp(v.FogColorWas, white, w);
                stats.SnowSigma = sigmaSnow;
                stats.SnowShare = w;
                stats.Whiteout = RenderSettings.fogColor;
                // The sky and the clouds behind the same snow: its depth straight up, and what the composite needs for each
                // pixel's view up (a symmetric view: forward + x right tan + y up tan, for x and y -1 to 1).
                float depthUp = sigmaFall * WhiteoutColumn + sigmaBlow * BlowColumn;
                var ct = cam.transform;
                float ty = Mathf.Tan(0.5f * cam.fieldOfView * Mathf.Deg2Rad), tx = ty * cam.aspect;
                Shader.SetGlobalVector(IdWhiteout, new Vector4(depthUp, tx * tx, ty * ty, 0f));
                Shader.SetGlobalVector(IdWhiteoutUp, new Vector4(ct.forward.y, ct.right.y * tx, ct.up.y * ty, 0f));
                stats.SkyDepth = depthUp;
            }
            v.FogEnd = RenderSettings.fogEndDistance;
            stats.FogEnd = v.FogEnd;
            var fog = new Vector4(RenderSettings.fog ? 1f : 0f, RenderSettings.fogStartDistance, RenderSettings.fogEndDistance,
                                  RenderSettings.fogMode == FogMode.Linear ? 0f : RenderSettings.fogDensity);
            var fogColor = RenderSettings.fogColor;

            v.Cb.Clear();
            v.Drops = 0;
            v.Splashes = 0;
            stats.Rate = rate;
            stats.Share = v.Share;
            stats.CamVel = v.CamVel;
            stats.RainOn = rainOn;
            stats.SnowOn = snowOn;
            stats.RainDrops = stats.SnowDrops = stats.Sheets = stats.Splashes = 0;
            stats.RainCount = PrecipPhysics.RainCount(rate);
            stats.SnowCount = PrecipPhysics.SnowCount(rs);
            stats.Flux = PrecipPhysics.RainFlux(rate);
            stats.VeilSigma = 0f;
            for (int i = 0; i < v.Count.Length; i++) v.Count[i] = 0;
            stats.SnowK2 = 0f;
            float scale = QualityScale(_quality.Value);
            bool toLight = TestLight != null && cam == TestLightCam;
            float pixAt1 = 2f * Mathf.Tan(0.5f * cam.fieldOfView * Mathf.Deg2Rad) / Mathf.Max(1, cam.pixelHeight);
            float rows = cam.pixelHeight / 1080f;
            var dof = new Vector4(DofFocus, DofAperture * rows, DofKeep, DofMax * rows);
            var ahead = cam.transform.forward; ahead.y = 0f;
            ahead = ahead.magnitude > 0.2f ? ahead.normalized : Vector3.zero;   // looking straight down: centred
            // The ground under the camera (one ray a frame): from high up a box reaches down to it, so flakes end on the
            // ground rather than at the box's bottom in mid-air.
            float gap = Physics.Raycast(pos, Vector3.down, out var gHit, 300f, ~0, QueryTriggerInteraction.Ignore) ? pos.y - gHit.point.y : 0f;
            var boxNear = BoxAt(pos, ahead, LayerBox[0], gap, BoxAhead);
            var boxMid = BoxAt(pos, ahead, LayerBox[1], gap, BoxAhead);
            var boxFar = BoxAt(pos, ahead, SnowFarBox, gap, SnowFarAhead);
            v.BoxNear = boxNear; v.BoxMid = boxMid; v.BoxFar = boxFar;
            var edge = new Vector4(EdgeSoft, TopSoft, BottomSoft, 0f);
            float rainFall = 6f;
            Vector2 rainWind = Vector2.zero;
            var veilLeft = Vector4.zero;   // rain's: the near box's k, the middle box's, the cap, the shutter (the veil's VeilLeft)
            var look = cam.transform.forward;

            // Each kind's layers: the sizes and count per m^3 from R, each group's fall speed and cross-section, each drawn
            // drop's share k and its opacity numerator.
            for (int k = 0; k < 2; k++)
            {
                bool snow = k == 1;
                if (!(snow ? snowOn : rainOn) || rate <= 0f || v.Share <= 0f) continue;
                var kind = snow ? Precip.Snow : Precip.Rain;
                float r = snow ? rs : rate;
                float lambda = snow ? PrecipPhysics.SnowLambda(r) : PrecipPhysics.RainLambda(r);
                float rho = snow ? PrecipPhysics.SnowCount(r) : PrecipPhysics.RainCount(r);
                PrecipPhysics.Groups(lambda, snow ? PrecipPhysics.SnowDmin : PrecipPhysics.RainDmin, _d);
                float kb = snow ? burst : 0f;
                float veer = StormVeer * storm * (snow ? 0.3f + 0.7f * kb : 1f) * veer0;
                var wd = new Vector2(wd0.x * Mathf.Cos(veer) - wd0.y * Mathf.Sin(veer), wd0.x * Mathf.Sin(veer) + wd0.y * Mathf.Cos(veer));
                float wind = ForceWind >= 0f ? ForceWind : (live ? st.SurfaceWind(kind) : 0f) * gust * (1f + (snow ? BurstGust * kb : 0f));
                if (kind == v.Kind) v.Wind = wind;
                float meanFall = 0f, meanArea = 0f, meanSize = 0f;
                for (int g = 0; g < 4; g++)
                {
                    float size = snow ? PrecipPhysics.FlakeRatio * _d[g] : _d[g];
                    float fall = snow ? PrecipPhysics.FlakeSpeed(size) * SnowSpread[g] : PrecipPhysics.Atlas(_d[g]);
                    _gVel[g] = TestStill ? Vector3.zero : new Vector3(wd.x * wind, -fall, wd.y * wind);
                    // Its speed against the camera across the view's middle ray: what its streak there shows (the stats'
                    // leftover; the veil takes it per ray).
                    var rel = _gVel[g] - v.CamVel;
                    _gPath[g] = (rel - Vector3.Dot(rel, look) * look).magnitude;
                    _gArea[g] = PrecipPhysics.Area(size);
                    meanFall += 0.25f * fall; meanArea += 0.25f * _gArea[g]; meanSize += 0.25f * size;
                }
                float shutter = snow ? Mathf.Lerp(SnowShutterMin, RainShutter, Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(SnowShutterCalm, SnowShutterWind, wind))) : RainShutter;
                float width = snow ? SnowWidth * Mathf.Clamp(meanSize / SnowWidthAt, 0.6f, 1.4f) : RainWidth;
                float boost = snow ? SnowBoost : RainBoost, cap = snow ? SnowCap : RainCap;
                float kNear = 0f;
                if (!snow)
                {
                    for (int g = 0; g < 4; g++)
                    {
                        var rel = _gVel[g] - v.CamVel;
                        _veilRel[g] = new Vector4(rel.x, rel.y, rel.z, boost * _gArea[g] / width);
                    }
                    veilLeft.z = cap;
                    veilLeft.w = shutter;
                }
                // The camera as it was half a shutter and a shutter ago.
                var viewHalf = ViewThen(v, cam, nowToWorld, now - 0.5f * shutter);
                var viewFull = ViewThen(v, cam, nowToWorld, now - shutter);
                if (!snow)
                {
                    PoseAt(v, now - shutter, out var pp, out var pr);
                    stats.Moved = (pos - pp).magnitude;
                    stats.Turned = Quaternion.Angle(cam.transform.rotation, pr);
                }
                if (snow) { stats.SnowShutter = shutter; stats.SnowFall = meanFall; }
                else { stats.RainShutter = shutter; stats.RainFall = meanFall; rainFall = meanFall; rainWind = new Vector2(wd.x * wind, wd.y * wind); }
                float eddy = snow ? Mathf.Lerp(EddyCalm, Mathf.Lerp(EddySnowBurst, EddyBlizzard, storm), kb) : Mathf.Lerp(EddyRainCalm, EddyRainStorm, storm);
                eddy *= TestStill ? 0f : Mathf.Clamp01(v.Amount / 0.35f);
                var turb = new Vector4(eddy, EddyRate * (1f + 0.5f * storm), snow ? EddyVertical : 0f, 1.7f);
                var screen = new Vector4(cam.pixelWidth, cam.pixelHeight, pixAt1, snow ? SnowOverHaze : RainOverHaze);
                for (int l = 0; l < (snow && SnowFarDrops > 0 ? 3 : 2); l++)
                {
                    float S = l < 2 ? LayerBox[l] : SnowFarBox;
                    for (int g = 0; g < 4; g++)
                    {
                        var dd = v.Disp[k, l, g] + _gVel[g] * dt;
                        dd.x = Mathf.Repeat(dd.x, S); dd.y = Mathf.Repeat(dd.y, S); dd.z = Mathf.Repeat(dd.z, S);
                        v.Disp[k, l, g] = dd;
                        _disp[g] = new Vector4(dd.x, dd.y, dd.z, 0f);
                    }
                    float vol = S * S * S;
                    float budget = (l == 2 ? SnowFarDrops : snow ? SnowLayerDrops[l] : RainLayerDrops[l]) * scale;
                    // Rain: as many as the budget (k absorbs the rest). Snow: fewer below SnowFull, not fainter.
                    float kMin = snow ? Mathf.Max(1f, PrecipPhysics.SnowCount(SnowFull) * vol / Mathf.Max(1f, budget)) : 1f;
                    float nFull = Mathf.Min(budget, rho * vol / kMin);
                    int n = Mathf.RoundToInt(nFull * v.Share);
                    float kk = nFull >= 1f ? rho * vol / nFull : 0f;
                    for (int g = 0; g < 4; g++) _grp[g] = new Vector4(_gVel[g].x, _gVel[g].y, _gVel[g].z, kk * boost * _gArea[g]);
                    // What each size group's drops would want over the cap, against all they want, along the view's middle
                    // ray: the veil carries it (rain; the veil's own per ray, Precip.shader's VeilLeft).
                    float wantAll = 0f, shownAll = 0f;
                    for (int g = 0; g < 4; g++)
                    {
                        float wg = kk * boost * _gArea[g] / (width * Mathf.Max(_gPath[g] * shutter, width));
                        wantAll += wg; shownAll += Mathf.Min(cap, wg);
                    }
                    float shown = wantAll > 0f ? shownAll / wantAll : 1f;
                    float left = 1f - shown;
                    // Snow has no veil: the middle box's flakes match the near box's light per flake (the shader widens each
                    // as far as its own size and path need; one width for the box overshot some and fell short of others).
                    if (l == 0) kNear = kk;
                    float match = snow && l >= 1 && kNear > 0f ? kk / kNear : 0f;
                    if (snow && l == 1) stats.SnowGrow = match;
                    if (!snow) { if (l == 0) { veilLeft.x = kk; stats.RainK0 = kk; stats.RainLeft0 = left; } else { veilLeft.y = kk; stats.RainK1 = kk; stats.RainLeft1 = left; } }
                    else if (l == 0) stats.SnowK0 = kk; else if (l == 1) stats.SnowK1 = kk; else stats.SnowK2 = kk;
                    if (n <= 0) continue;
                    int segs = l != 0 || _quality.Value == PrecipQuality.Low ? 1 : snow ? (Ribbons ? 3 : 1) : Mathf.Clamp(RainSegments, 1, 3);
                    int slot = l == 2 ? 6 : k * 2 + l;
                    var p = v.Props[slot];
                    p.SetVector(IdBox, l == 0 ? boxNear : l == 1 ? boxMid : boxFar);
                    p.SetVector(IdInner, l == 0 ? Vector4.zero : l == 1 ? boxNear : boxMid);
                    p.SetVector(IdEdge, edge);
                    p.SetVectorArray(IdDisp, _disp);
                    p.SetVectorArray(IdGroup, _grp);
                    p.SetVector(IdVel, new Vector4(match, Mathf.Max(1f, l == 2 ? SnowFarGrowMax : SnowGrowMax), 0f, shutter));
                    p.SetMatrix(IdViewHalf, viewHalf);
                    p.SetMatrix(IdViewFull, viewFull);
                    p.SetVector(IdTest, new Vector4(TestKeep, TestShape ? 2f : TestSolid ? 1f : 0f, toLight ? 1f : 0f, TestCover));
                    p.SetVector(IdSize, new Vector4(width, snow ? MinPixels : RainMinPixels, l == 0 ? (snow ? 0.3f : RainNear) : 2f, 17 + l * 101 + k * 53));
                    p.SetVector(IdLook, new Vector4(snow ? 1f : 0f, cap, snow ? SnowSoft : RainSoft, snow && !TestStill ? SnowFlutter : 0f));
                    p.SetVector(IdMode, new Vector4(segs, forced ? 1f : 0f, TestBand.x, TestBand.y));
                    p.SetVector(IdDof, dof);
                    p.SetVector(IdFlake, new Vector4(FlakeSpread, FlakeClumps, FlakeClumpSize, FlakeIrregular));
                    p.SetVector(IdNear, snow ? new Vector4(SnowNearKeep, SnowNearFull, TestStill ? 0f : SnowRest, SnowShade ? 1f : 0f) : Vector4.zero);
                    p.SetVector(IdFar, snow ? new Vector4(SnowFarGrow, SnowGrowFrom, SnowGrowTo, l == 2 ? SnowFarMaxPx * rows : 0f) : Vector4.zero);
                    SetLight(p, ambUp, ambSide, sunCol, sunDir, fog, fogColor, screen, lamps);
                    p.SetVector(IdTurb, turb);
                    v.Count[l == 2 ? 4 : k * 2 + l] = n * segs;
                    v.Drops += n;
                    if (snow) stats.SnowDrops += n; else stats.RainDrops += n;
                }
            }

            // The veil: rain past the boxes (and what their capped drops leave over), sheets round the camera to the fog.
            int sheets = 0;
            if (rainOn && rate > 0f && v.Share > 0f)
            {
                float sigma = 0f;
                float rho = PrecipPhysics.RainCount(rate);
                PrecipPhysics.Groups(PrecipPhysics.RainLambda(rate), PrecipPhysics.RainDmin, _d);
                for (int g = 0; g < 4; g++) sigma += 0.25f * rho * PrecipPhysics.Area(_d[g]);
                sigma *= RainBoost * v.Share;
                stats.VeilSigma = sigma;
                // Shells that meet, to the fog's end; w 2 where the boxes reach into the shell (the fragment weighs their share).
                var edges = _quality.Value == PrecipQuality.Low ? VeilEdgesLow : VeilEdges;
                float boxReach = BoxReach(pos, boxMid);
                for (int i = 0; i < _sheets.Length; i++)
                {
                    bool on = i + 1 < edges.Length && edges[i] < fog.z;
                    _sheets[i] = on ? new Vector4(edges[i], edges[i + 1], 31 + i * 17, edges[i] < boxReach ? 2f : 1f) : new Vector4(1f, 1f, 0f, 0f);
                    if (on) sheets = i + 1;
                }
                // The near shell, from where the near drops fade in to the first sheet: what the near box's capped drops leave
                // there (a plain haze; drawn last, the nearest).
                if (edges[0] > RainNear && sheets < _sheets.Length) _sheets[sheets++] = new Vector4(RainNear, edges[0], 0f, 3f);
                if (sheets > 0)
                {
                    var p = v.Props[5];
                    p.SetVectorArray(IdVeilSheet, _sheets);
                    p.SetVector(IdVeil, new Vector4(sheets, VeilSegments, VeilRows, VeilContrast));
                    p.SetVector(IdVeilFall, new Vector4(sigma, RainNear, 0f, rainFall));
                    p.SetVector(IdVeilLeft, veilLeft);
                    p.SetVectorArray(IdVeilRel, _veilRel);
                    p.SetVector(IdVeilLook, new Vector4(RainWidth, VeilStreakPx.x, VeilStreakPx.y, 0f));
                    p.SetVector(IdVeilWind, new Vector4(rainWind.x, VeilHigh * Mathf.Deg2Rad, rainWind.y, VeilLow * Mathf.Deg2Rad));
                    p.SetVector(IdVeilNear, boxNear);
                    p.SetVector(IdVeilMid, boxMid);
                    p.SetVector(IdEdge, edge);
                    p.SetVector(IdMode, new Vector4(0f, forced ? 1f : 0f, TestBand.x, TestBand.y));
                    p.SetVector(IdTest, new Vector4(0f, 0f, toLight ? 1f : 0f, TestCover));
                    SetLight(p, ambUp, ambSide, sunCol, sunDir, fog, fogColor, new Vector4(cam.pixelWidth, cam.pixelHeight, pixAt1, RainOverHaze), 0);
                }
            }
            stats.Sheets = sheets;

            // Rain's impacts: the true rate's budgeted share, on the field where rain falls (snow just settles).
            int splashes = rainOn && haveMap ? Mathf.RoundToInt(SplashSlots * scale * v.Share * Mathf.Min(1f, ImpactBoost * PrecipPhysics.RainFlux(rate) / Mathf.Max(1e-3f, PrecipPhysics.RainFlux(ImpactFullRate)))) : 0;
            int crown = CrownSheets(_quality.Value), flung = MaxDroplets(_quality.Value);
            if (splashes > 0)
            {
                var p = v.Props[4];
                var smid = pos + ahead * (SplashBox * BoxAhead);
                p.SetVector(IdSplashBox, new Vector4(smid.x - 0.5f * SplashBox, 0f, smid.z - 0.5f * SplashBox, SplashBox));
                p.SetVector(IdSplash, new Vector4(SplashLife, RippleRadius, SplashFade, RippleLife));
                p.SetVector(IdSplashCrown, new Vector4(crown, flung, CrownRadius, CrownLife));
                p.SetVector(IdSplashDrop, new Vector4(DropSpeedMin, DropSpeedMax, DropWidth, CrownHeight));
                p.SetVector(IdSplashLook, new Vector4(SplashAlpha, 0f, 0f, 0f));
                p.SetVector(IdLook, new Vector4(0f, RainCap, RainSoft, 0f));
                SetLight(p, ambUp, ambSide, sunCol, sunDir, fog, fogColor, new Vector4(cam.pixelWidth, cam.pixelHeight, pixAt1, RainOverHaze), lamps);
            }
            stats.Splashes = splashes;
            stats.SplashRate = splashes / (SplashBox * SplashBox);   // a slot shows once a second on average (0.6 to 1.4 s)

            // Far to near, as transparent things go: the veil, the middle boxes, the impacts on the ground, the near boxes.
            if (!HideDrops)
            {
                if (toLight)
                {
                    if (TestDepth != null) { v.Cb.SetRenderTarget(TestDepth); v.Cb.DrawProcedural(Matrix4x4.identity, _mat, 3, MeshTopology.Triangles, 3, 1); }
                    v.Cb.SetRenderTarget(TestLight);
                    v.Cb.ClearRenderTarget(false, true, Color.clear);
                }
                if (sheets > 0 && !HideVeil) v.Cb.DrawProcedural(Matrix4x4.identity, _mat, 2, MeshTopology.Triangles, sheets * VeilSegments * VeilRows * 6, 1, v.Props[5]);
                if (!HideBoxes)
                {
                    if (v.Count[4] > 0) v.Cb.DrawProcedural(Matrix4x4.identity, _mat, 0, MeshTopology.Triangles, v.Count[4] * 6, 1, v.Props[6]);
                    for (int k = 0; k < 2; k++) if (v.Count[k * 2 + 1] > 0) v.Cb.DrawProcedural(Matrix4x4.identity, _mat, 0, MeshTopology.Triangles, v.Count[k * 2 + 1] * 6, 1, v.Props[k * 2 + 1]);
                    if (splashes > 0 && !HideSplashes) v.Cb.DrawProcedural(Matrix4x4.identity, _mat, 1, MeshTopology.Triangles, splashes * (1 + crown + flung) * 6, 1, v.Props[4]);
                    for (int k = 0; k < 2; k++) if (v.Count[k * 2] > 0) v.Cb.DrawProcedural(Matrix4x4.identity, _mat, 0, MeshTopology.Triangles, v.Count[k * 2] * 6, 1, v.Props[k * 2]);
                }
                if (toLight) v.Cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);
            }
            v.Splashes = splashes;
        }

        /// <summary>Adds the camera's pose at t to its history; a jump (too fast a move or turn, a gap, or a new pose with no time
        /// passed) starts the history again.</summary>
        private void Remember(View v, float t, Vector3 pos, Quaternion rot)
        {
            if (v.HN > 0)
            {
                int i = v.HHead;
                float dt = t - v.HT[i];
                float moved = (pos - v.HP[i]).magnitude, turned = Quaternion.Angle(rot, v.HR[i]);
                bool jump = dt <= 0f ? moved > 1e-3f || turned > 0.05f
                                     : moved > MaxCamSpeed * dt || turned > MaxCamTurn * dt || dt > HistorySeconds;
                if (jump) { v.HN = 0; v.Stats.Jumps++; }
                else if (dt <= 0f) { v.HP[i] = pos; v.HR[i] = rot; return; }   // the same moment again (time stopped)
            }
            v.HHead = (v.HHead + 1) % View.Hist;
            v.HT[v.HHead] = t; v.HP[v.HHead] = pos; v.HR[v.HHead] = rot;
            v.HN = Mathf.Min(v.HN + 1, View.Hist);
        }

        /// <summary>The camera's pose at t from its history (between the two poses round it; its oldest before that).</summary>
        private static void PoseAt(View v, float t, out Vector3 pos, out Quaternion rot)
        {
            int i = v.HHead;
            pos = v.HP[i]; rot = v.HR[i];
            if (v.HN == 0 || t >= v.HT[i]) return;
            for (int n = 1; n < v.HN; n++)
            {
                int j = (v.HHead - n + View.Hist) % View.Hist;
                if (v.HT[j] <= t)
                {
                    float a = Mathf.InverseLerp(v.HT[j], v.HT[i], t);
                    pos = Vector3.Lerp(v.HP[j], v.HP[i], a);
                    rot = Quaternion.Slerp(v.HR[j], v.HR[i], a);
                    return;
                }
                i = j;
            }
            pos = v.HP[i]; rot = v.HR[i];
        }

        /// <summary>The camera's view (world to camera) at t: the frame's own view moved back by the pose's change since, so the
        /// frame's conventions carry over and at t = now it is the frame's view exactly.</summary>
        private static Matrix4x4 ViewThen(View v, Camera cam, Matrix4x4 nowToWorld, float t)
        {
            PoseAt(v, t, out var p, out var r);
            return cam.worldToCameraMatrix * nowToWorld * Matrix4x4.TRS(p, r, Vector3.one).inverse;
        }

        /// <summary>How far from the camera a box reaches (its farthest corner).</summary>
        private static float BoxReach(Vector3 pos, Vector4 box)
        {
            float dx = Mathf.Max(Mathf.Abs(box.x - pos.x), Mathf.Abs(box.x + box.w - pos.x));
            float dy = Mathf.Max(Mathf.Abs(box.y - pos.y), Mathf.Abs(box.y + box.w - pos.y));
            float dz = Mathf.Max(Mathf.Abs(box.z - pos.z), Mathf.Abs(box.z + box.w - pos.z));
            return Mathf.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        /// <summary>A layer's box: S across, ahead of the camera by BoxAhead of it, BoxBelow of it under the camera, more (to
        /// BoxBelowMax) when the ground is further down than that (gap: the camera over the ground, m), reaching BoxGround m
        /// under it.</summary>
        private Vector4 BoxAt(Vector3 pos, Vector3 ahead, float S, float gap, float share)
        {
            var mid = pos + ahead * (S * share);
            float below = Mathf.Clamp((gap + BoxGround) / S, BoxBelow, Mathf.Max(BoxBelow, BoxBelowMax));
            return new Vector4(mid.x - S / 2f, pos.y - S * below, mid.z - S / 2f, S);
        }

        /// <summary>A camera's boxes on its last frame (the self-test's: corner, size), near and middle.</summary>
        public (Vector4 Near, Vector4 Mid) BoxesOf(Camera c) => c && _views.TryGetValue(c, out var v) ? (v.BoxNear, v.BoxMid) : (Vector4.zero, Vector4.zero);
        /// <summary>A camera's snow far box on its last frame (corner, size).</summary>
        public Vector4 FarBoxOf(Camera c) => c && _views.TryGetValue(c, out var v) ? v.BoxFar : Vector4.zero;

        private void SetLight(MaterialPropertyBlock p, Color ambUp, Color ambSide, Color sunCol, Vector4 sunDir, Vector4 fog, Color fogColor, Vector4 screen, int lamps)
        {
            p.SetVector(IdAmbUp, ambUp);
            p.SetVector(IdAmbSide, ambSide);
            p.SetVector(IdSun, sunCol);
            p.SetVector(IdSunDir, sunDir);
            p.SetVector(IdFog, fog);
            p.SetVector(IdFogColor, fogColor);
            p.SetVector(IdScreen, screen);
            p.SetVector(IdRain, new Vector4(RainGain, RainUpShare, RainGlint, 0f));
            p.SetVectorArray(IdLightPos, _lPos);
            p.SetVectorArray(IdLightCol, _lCol);
            p.SetVectorArray(IdLightDir, _lDir);
            p.SetVectorArray(IdLightCone, _lCone);
            p.SetVector(IdLights, new Vector4(lamps, 0f, 0f, 0f));
        }

        /// <summary>Linear light to the frame's gamma, as ShadeSH9 does for the forward objects in a gamma project.</summary>
        private static Color Gamma(Color c) =>
            QualitySettings.activeColorSpace == ColorSpace.Gamma
                ? new Color(Mathf.LinearToGammaSpace(Mathf.Max(0f, c.r)), Mathf.LinearToGammaSpace(Mathf.Max(0f, c.g)), Mathf.LinearToGammaSpace(Mathf.Max(0f, c.b)), c.a)
                : c;

        /// <summary>Fills the lamp arrays with the nearest lamps whose reach comes within LampReach of the camera.</summary>
        private int PickLamps(Vector3 cam, int max)
        {
            if (Time.unscaledTime - _lampsListed > 1f)   // the game turns its lights on and off by distance: list them now and then
            {
                _lampsListed = Time.unscaledTime;
                _lamps.Clear();
                foreach (var l in UnityEngine.Object.FindObjectsOfType<Light>())
                    if (l.type == LightType.Spot || (PointLamps && l.type == LightType.Point)) _lamps.Add(l);
            }
            _near.Clear();
            foreach (var l in _lamps)
            {
                if (!l || !l.isActiveAndEnabled || l.intensity <= 0f || l.range <= 0f) continue;
                if (l.type == LightType.Point && !PointLamps) continue;
                float gap = (l.transform.position - cam).magnitude - l.range;
                if (gap < LampReach) _near.Add((Mathf.Max(0f, gap), l));
            }
            _near.Sort((a, b) => a.Key.CompareTo(b.Key));
            int n = Mathf.Min(max, Mathf.Min(_near.Count, _lPos.Length));
            for (int i = 0; i < _lPos.Length; i++)
            {
                if (i >= n) { _lCol[i] = Vector4.zero; continue; }
                var l = _near[i].L;
                var lp = l.transform.position;
                var c = l.color * (l.intensity * LampGain);
                bool spot = l.type == LightType.Spot;
                var fwd = l.transform.forward;
                _lPos[i] = new Vector4(lp.x, lp.y, lp.z, 1f / (l.range * l.range));
                _lCol[i] = new Vector4(c.r, c.g, c.b, spot ? 1f : 0f);
                _lDir[i] = new Vector4(fwd.x, fwd.y, fwd.z, spot ? Mathf.Cos(0.5f * l.spotAngle * Mathf.Deg2Rad) : -1f);
                _lCone[i] = new Vector4(1f, 0f, 0f, 0f);   // soft to the edge, like the built-in pipeline's spot cookie (it has no inner angle)
            }
            return n;
        }

        /// <summary>The sun or the moon, whichever lights the forward objects more now: its colour x intensity and the way to it.</summary>
        private static (Color, Vector4) KeyLight()
        {
            Light best = null;
            float bestI = 0f;
            foreach (var l in new[] { ModTime.Sun, ModTime.Moon })
            {
                if (!l || !l.isActiveAndEnabled) continue;
                float i = l.intensity * l.color.maxColorComponent;
                if (i > bestI) { bestI = i; best = l; }
            }
            if (!best) return (Color.black, new Vector4(0f, 1f, 0f, 0f));
            var dir = -best.transform.forward;
            return (best.color * best.intensity, new Vector4(dir.x, dir.y, dir.z, 0f));
        }

        private void After(ModCamera c)
        {
            var cam = c.Camera;
            Shader.SetGlobalVector(IdWhiteout, Vector4.zero);   // other cameras (the probes, the sky capture) draw the sky without it
            if (!cam || !_views.TryGetValue(cam, out var v) || !v.FogSaved) return;
            v.FogSaved = false;
            RenderSettings.fogStartDistance = v.FogStartWas;
            RenderSettings.fogEndDistance = v.FogEndWas;
            RenderSettings.fogColor = v.FogColorWas;
        }

        public void Dispose()
        {
            _before?.Dispose();
            _after?.Dispose();
            _weather.GameShare = 1f;
            foreach (var kv in _views)
            {
                PassOrder.Remove(kv.Key, CameraEvent.AfterForwardAlpha, kv.Value.Cb);
                Free(kv.Value);
            }
            _views.Clear();
            if (_mat) UnityEngine.Object.Destroy(_mat);
            _occ.KeepMaps.Remove(_keep);
        }
    }
}
