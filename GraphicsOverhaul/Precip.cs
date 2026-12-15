// Rain and snow drawn by the mod (lighting 1f, piece 3, widened by the owner: "introduce wind, make it wider (right now it only
// rains/snows for a few meters in front of the camera), and make the particles look a lot better"). The game draws one
// particle box 20 m over the player (rain 300 or 700 drops a second, snow 400 flakes, GameplayCameraFX.cs); the mod turns its
// rate to 0 (through the weather feature, which already owns it) and draws its own per camera: layers of drops in boxes that
// wrap round the camera (Precip.shader), near and dense to far and sparse, so the view fills to the fog.
// Per camera, the game's own rule decides rain or snow (the weather areas, Weather.At), and nothing falls indoors. The amount
// follows the weather's intensity as the weather feature lets it through (held to the drawn sky); the storm's share follows its
// storm gate. Wind: the clouds' direction, its surface speed by the weather (calm to a storm's), with gusts. In snow the storm
// is a blizzard (D71): the strongest wind, and the fog closing in (a whiteout) on that camera.
// Mechanics with physical defaults (D70); the look is tuned later.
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

        // ---- the physical defaults (D70) ----
        public float RainFallLight = 6f, RainFallHeavy = 9f;   // m/s: small drops about 4 to 6, big ones 9 (terminal speeds)
        public float SnowFall = 1.2f;                          // m/s: a snowflake's terminal speed, about 1
        // m: a snowflake aggregate 0.5 to 2 cm; a raindrop is 1 to 4 mm, drawn 6 mm (the eye's blur: at 3 mm nearly every streak
        // was one pixel and read as hair, run wxprecip-c).
        public float RainWidth = 0.006f, SnowWidth = 0.012f;
        public float MinPixels = 1f, RainMinPixels = 1.5f;     // the least width drawn (thinner: less alpha, so no flicker)
        // Rain's near fade (m): drops closer than this fade out (within a metre a streak crosses the screen).
        public float RainNear = 0.8f;
        // Rain's brightness floor: a drop shows the sky round it, never darker than the haze behind it (at dusk the ambient
        // alone drew dark scratches).
        public float RainOverHaze = 1.15f, SnowOverHaze = 1.3f;
        // The soft fade against what's behind (m): small for snow, so flakes near the ground don't fade before they land.
        public float RainSoft = 0.3f, SnowSoft = 0.05f;
        public float StreakTime = 1f / 45f;                    // s: rain's shutter (the owner: "little streaks"; 1/30 drew 0.3 to 0.5 m lines)
        public float RainAlpha = 0.6f, SnowAlpha = 0.9f;
        public float SnowFlutter = 0.12f;                      // m: the circle a flake flutters round its path
        public float WindCalm = 1.5f, WindLight = 3f, WindHeavy = 6f, WindStorm = 12f, WindBlizzard = 18f;   // m/s at the surface
        public float Gust = 0.25f;                             // the gusts' share (more in a storm)
        public float BlizzardFogEnd = 100f;                    // m: a blizzard's visibility (blizzard: 400 m or less; heavy 100 to 200)
        public float EaseSeconds = 2f;
        // The lamps on the drops: the nearest spot lights (street lamps, car lights) whose reach comes within LampReach of the
        // camera, at most the level's count. Point lights are the game's indoor and decor lights (light-g11), whose light would
        // reach the rain outside through their walls: off unless PointLamps.
        public float LampGain = 1f;
        public float LampReach = 60f;
        public bool PointLamps = false;
        public static int LampCount(PrecipQuality q) => q == PrecipQuality.Low ? 4 : q == PrecipQuality.Medium ? 8 : q == PrecipQuality.High ? 12 : q == PrecipQuality.Ultra ? 16 : 0;
        // Layers: the box's size (m) and its drops at Medium in heavy rain; the amount and the quality scale the count.
        // Wider and denser after the owner's "still not enough particles, generator needs to be wider" (was 14, 40, 110 m with
        // 6000, 9000, 9000): about five times the drops, the mid layer three times as dense.
        public float[] LayerBox = { 16f, 50f, 160f };
        public int[] LayerDrops = { 16000, 50000, 60000 };
        /// <summary>How much of each box lies below the camera (the rest above): drops under the ground are culled, so a box
        /// centred on the camera wasted half of them.</summary>
        public float BoxBelow = 0.3f;
        // Each box sits ahead of the camera by this share of its size, along the view flattened to the ground (the owner: "it
        // should go further in front of the camera. Right now, i'm in a car, and there are no rain effects in front of the
        // car"): a centred box spends half its drops behind the camera. Its sides and top fade over EdgeSoft and TopSoft.
        public float BoxAhead = 0.3f, EdgeSoft = 0.35f, TopSoft = 0.2f;
        // The wind's eddies (Precip.shader's Eddies): their reach (m) in calm air, a rain storm and a blizzard, and their rate.
        // A blizzard's wind is gusty and swirls (the owner: "wind strength and direction isn't constant, they change a lot, and
        // you often get the effect of swirls"): the eddies move drops several metres off their line, and the wind's direction
        // wanders up to StormVeer radians in a storm.
        // Rain is heavy: small eddies barely move it (the owner: "the swirling works very well for snow, because snow particles
        // are light, but not that well for rain which is heavy"), so it sways with the gusts as a whole.
        public float EddyCalm = 0.15f, EddyBlizzard = 4f, EddyRate = 1.1f, EddyVertical = 0.35f;
        public float EddyRainCalm = 0.05f, EddyRainStorm = 0.3f;
        // Snow swirls in bursts (the owner: "swirling shouldn't be on all the time, but only some times when it gets more
        // intense"): a slow irregular envelope (periods of about 25 to 130 s) passes a threshold now and then (in a blizzard
        // more often), and then the wind picks up and the eddies swell; between bursts snow just drifts (EddyCalm).
        public float EddySnowBurst = 1.2f, BurstGust = 0.4f;
        /// <summary>Rain's near layer has this many times the drops (the near streaks are what reads as rain).</summary>
        public float RainNearDrops = 2f;
        /// <summary>The snow's burst now (0 to 1) on the last camera drawn (the self-test's).</summary>
        public float BurstNow { get; private set; }
        public float StormVeer = 0.6f, StormGust = 0.45f;
        // The top-down height map round each camera (roofs, bridges, trees keep the drops out; splashes land on it).
        // Per level (Low to Ultra): the map's side (m) at a quarter metre a texel. Drops past it aren't kept out.
        public float[] MapSizes = { 48f, 64f, 96f, 128f };
        public float MapSnap = 4f, MapEvery = 0.5f, MapTexel = 0.25f;
        // What the map leaves out: anything that has moved since it was first seen (cars being driven, knocked props) and the
        // characters. The owner, on the dry rectangle under a moving police car: "it should only affect static cars that are
        // not driving, not cars that are driving on the street". A body parked since the scene loaded keeps the ground under it
        // dry (and snow-free); one that has moved never does, so no dry patch pops in when a car stops.
        public bool MapSkipMovers = true;
        public float MoverSpeed = 0.3f, MoverListEvery = 3f;
        private readonly List<Rigidbody> _bodies = new List<Rigidbody>();
        private readonly HashSet<Rigidbody> _moved = new HashSet<Rigidbody>();
        private readonly Dictionary<Rigidbody, Renderer[]> _bodyRenderers = new Dictionary<Rigidbody, Renderer[]>();
        private readonly List<Renderer> _hidden = new List<Renderer>();
        private float _bodiesAt = -100f;
        private int _charMask = -1;
        /// <summary>The self-test's: the renderers the last map left out.</summary>
        public int MapSkipped { get; private set; }
        // Depth of field on the drops, as a lens focused on the player (the owner's snow reference: near flakes are soft discs):
        // the focus (m), the blur circle's diameter (pixels at 1 m, at 1080 rows), the least alpha share a blurred drop keeps,
        // the largest blur (pixels at 1080 rows).
        public float DofFocus = 6f, DofAperture = 12f, DofKeep = 0.15f, DofMax = 60f;
        // Snowflakes (the owner: "a bit of randomness instead of perfect rectangles or squares"): the size spread (a factor of
        // 2^spread either way), the share of clumps and how much bigger, the outline's irregularity; and snow's own shutter,
        // shorter than rain's so flakes read as flakes, not streaks.
        public float FlakeSpread = 0.8f, FlakeClumps = 0.06f, FlakeClumpSize = 2.5f, FlakeIrregular = 1f, SnowStreakTime = 1f / 200f;
        // Rain's splashes: slots in a box round the camera (at Medium; x amount x the level), each showing for SplashLife.
        // An impact shows for SplashLife: a crown of sheets (CrownRadius, CrownHeight m, CrownLife s: real ones are 1 to 3 cm and
        // 10 to 20 ms, drawn bigger and slower to read), droplets thrown out at DropSpeedMin to DropSpeedMax m/s (30 to 70 degrees
        // up, so they fly 0.08 to 0.3 s), and a soft ripple (RippleRadius m, RippleLife s). Width of a droplet in m.
        public float SplashBox = 24f, SplashLife = 0.35f, SplashFade = 25f;
        public float CrownRadius = 0.045f, CrownHeight = 0.06f, CrownLife = 0.12f, RippleRadius = 0.14f, RippleLife = 0.22f;
        public float DropSpeedMin = 0.8f, DropSpeedMax = 1.6f, DropWidth = 0.004f;
        public int SplashSlots = 3000;
        // Quads per impact by level (Low to Ultra): the crown's sheets and the most droplets (each impact throws 3 to that many),
        // and one for the ripple: 11, 15, 18 and 21 quads. Fewer slots at Low (QualityScale) too.
        public static int CrownSheets(PrecipQuality q) => q == PrecipQuality.Low ? 6 : q == PrecipQuality.Medium ? 8 : q == PrecipQuality.High ? 10 : 12;
        public static int MaxDroplets(PrecipQuality q) => q == PrecipQuality.Low ? 4 : q == PrecipQuality.Medium ? 6 : q == PrecipQuality.High ? 7 : 8;
        /// <summary>The self-test's: the amount forced (0 to 1) and the kind ("rain", "snow"), or -1 / null for the weather's.</summary>
        public float ForceAmount = -1f, ForceStorm = -1f;
        public string ForceKind = null;
        /// <summary>The self-test's: everything as now (amount, wind, fog, maps) but no drops or splashes drawn.</summary>
        public bool HideDrops = false;
        /// <summary>The self-test's: the splashes alone not drawn.</summary>
        public bool HideSplashes = false;

        private static readonly float[] GroupSpeed = { 0.82f, 0.94f, 1.06f, 1.18f };

        private sealed class View
        {
            public CommandBuffer Cb;
            public MaterialPropertyBlock[] Props;
            public Vector3[,] Disp = new Vector3[3, 4];
            public Precip Kind = Precip.None;
            public float Amount, Storm, Heavy, Wind = -1f, LastTime = -1f;
            public int Drops;
            public float FogEnd = -1f;
            public bool FogSaved;
            public float FogStartWas, FogEndWas;
            public float Target;
            public RenderTexture Height;
            public Vector2 MapCenter;
            public float MapAt = -100f;
            public bool MapReady;
            public Vector4 MapBox;
            public int Splashes;
        }
        private Camera _heightCam;
        private int _waterLayer = -2;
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

        public PrecipFeature(BaseUnityPlugin mod, ManualLogSource log, SkyFeature sky, CloudsFeature clouds, WeatherFeature weather, LightingFeature lighting, ConfigEntry<PrecipQuality> quality)
        {
            _log = log;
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
        public (Vector4 Box, RenderTexture Map, int Splashes) HeightOf(Camera c) =>
            c && _views.TryGetValue(c, out var v) ? (v.MapReady ? v.MapBox : Vector4.zero, v.Height, v.Splashes) : (Vector4.zero, null, 0);

        /// <summary>Who needs a camera's height map kept current even with nothing falling (the wetness while it dries, the
        /// snow while it lies); any of them asking is enough.</summary>
        public readonly List<Func<Camera, bool>> KeepMaps = new List<Func<Camera, bool>>();

        /// <summary>A camera's height map and its box (x, z of the low corner, size, 1), if it has one.</summary>
        internal bool MapOf(Camera c, out Texture map, out Vector4 box)
        {
            map = null; box = Vector4.zero;
            if (_heightFailed || !c || !_views.TryGetValue(c, out var v) || !v.MapReady || !v.Height) return false;
            map = v.Height; box = v.MapBox;
            return true;
        }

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
            if (_failed || _weather.Broken || !_sky.PrecipHeightShader) return;
            // The height maps, outside any camera's render: for each camera where something falls or is about to, or where
            // the wetness or the snow needs one (even with the drops at the game's own).
            foreach (var mc in ModCameras.All)
            {
                var cam = mc.Camera;
                if (!cam) continue;
                bool keep = false;
                foreach (var k in KeepMaps) if (k(cam)) { keep = true; break; }
                _views.TryGetValue(cam, out var v);
                bool falling = Active && v != null && (v.Amount > 0f || v.Target > 0f);
                if (!falling && !keep) continue;
                if (v == null) _views[cam] = v = new View();   // a map only; the drops' buffer comes with the first draw
                try { RenderHeight(cam, v); }
                catch (Exception e)
                {
                    _log.LogWarning($"Precipitation: the height map failed ({e.Message}); drops fall everywhere");
                    v.MapReady = false;
                    _heightFailed = true;
                }
            }
        }

        private bool _heightFailed;

        private static void Free(View v)
        {
            v.Cb?.Release();
            if (v.Height) { v.Height.Release(); UnityEngine.Object.Destroy(v.Height); }
        }

        /// <summary>Renders the opaque scene's heights from above round the camera (snapped, so the map doesn't swim), then
        /// the Water layer's surfaces. Every MapEvery seconds, or when the snapped centre moves.</summary>
        private void RenderHeight(Camera cam, View v)
        {
            if (_heightFailed) return;
            var pos = cam.transform.position;
            var center = new Vector2(Mathf.Round(pos.x / MapSnap) * MapSnap, Mathf.Round(pos.z / MapSnap) * MapSnap);
            float now = Time.unscaledTime;
            if (v.MapReady && center == v.MapCenter && now - v.MapAt < MapEvery) return;
            float size = MapSizes[Mathf.Clamp((int)_quality.Value - 1, 0, MapSizes.Length - 1)];
            int res = Mathf.ClosestPowerOfTwo(Mathf.RoundToInt(size / MapTexel));
            size = res * MapTexel;
            if (!v.Height || v.Height.width != res)
            {
                if (v.Height) { v.Height.Release(); UnityEngine.Object.Destroy(v.Height); }
                v.Height = new RenderTexture(res, res, 16, RenderTextureFormat.RFloat)
                {
                    name = "GraphicsOverhaul precipitation height", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp,
                    hideFlags = HideFlags.HideAndDontSave,
                };
                v.Height.Create();
            }
            if (!_heightCam)
            {
                var go = new GameObject("GraphicsOverhaul precipitation height") { hideFlags = HideFlags.HideAndDontSave };
                _heightCam = go.AddComponent<Camera>();
                _heightCam.enabled = false;
                _heightCam.orthographic = true;
                _heightCam.aspect = 1f;
                _heightCam.renderingPath = RenderingPath.Forward;
                _heightCam.allowHDR = false;
                _heightCam.allowMSAA = false;
                _heightCam.useOcclusionCulling = false;
                _heightCam.depthTextureMode = DepthTextureMode.None;
            }
            if (_waterLayer == -2) _waterLayer = LayerMask.NameToLayer("Water");
            var hc = _heightCam;
            hc.orthographicSize = 0.5f * size;
            hc.transform.SetPositionAndRotation(new Vector3(center.x, pos.y + 300f, center.y), Quaternion.Euler(90f, 0f, 0f));
            hc.nearClipPlane = 0.5f;
            hc.farClipPlane = 1500f;
            hc.clearFlags = CameraClearFlags.SolidColor;
            hc.backgroundColor = Color.clear;   // 0: nothing there (the map stores height + 20000)
            hc.cullingMask = cam.cullingMask;
            hc.targetTexture = v.Height;
            if (_charMask == -1)
            {
                _charMask = 0;
                foreach (var ln in new[] { "Player", "Ragdoll", "Character" }) { int l = LayerMask.NameToLayer(ln); if (l >= 0) _charMask |= 1 << l; }
            }
            if (MapSkipMovers) hc.cullingMask &= ~_charMask;
            float sd = QualitySettings.shadowDistance;
            QualitySettings.shadowDistance = 0f;   // no shadow maps for this render
            try
            {
                if (MapSkipMovers) HideMovers(now);
                hc.RenderWithShader(_sky.PrecipHeightShader, "RenderType");
                if (_waterLayer >= 0 && (cam.cullingMask & (1 << _waterLayer)) != 0)
                {
                    hc.clearFlags = CameraClearFlags.Nothing;
                    hc.cullingMask = 1 << _waterLayer;
                    hc.RenderWithShader(_sky.PrecipHeightShader, "");
                }
            }
            finally
            {
                QualitySettings.shadowDistance = sd;
                hc.targetTexture = null;
                foreach (var r in _hidden) if (r) r.forceRenderingOff = false;
                _hidden.Clear();
            }
            v.MapCenter = center;
            v.MapAt = now;
            v.MapReady = true;
            v.MapBox = new Vector4(center.x - 0.5f * size, center.y - 0.5f * size, size, 1f);
        }

        /// <summary>Hides, for the map's render only, every non-kinematic body that has moved since it was first seen.</summary>
        private void HideMovers(float now)
        {
            if (now - _bodiesAt > MoverListEvery)
            {
                _bodiesAt = now;
                _bodies.Clear();
                foreach (var rb in UnityEngine.Object.FindObjectsByType<Rigidbody>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                    if (!rb.isKinematic) _bodies.Add(rb);
                if (_moved.Count > 4 * _bodies.Count + 500) _moved.RemoveWhere(b => !b);
                if (_bodyRenderers.Count > 4 * _bodies.Count + 500)
                {
                    var dead = new List<Rigidbody>();
                    foreach (var kv in _bodyRenderers) if (!kv.Key) dead.Add(kv.Key);
                    foreach (var d in dead) _bodyRenderers.Remove(d);
                }
            }
            float v2 = MoverSpeed * MoverSpeed;
            MapSkipped = 0;
            foreach (var rb in _bodies)
            {
                if (!rb) continue;
                if (!_moved.Contains(rb))
                {
                    if (rb.IsSleeping() || rb.velocity.sqrMagnitude < v2) continue;
                    _moved.Add(rb);
                }
                if (!_bodyRenderers.TryGetValue(rb, out var rs)) _bodyRenderers[rb] = rs = rb.GetComponentsInChildren<Renderer>();
                foreach (var r in rs)
                    if (r && r.enabled && !r.forceRenderingOff) { r.forceRenderingOff = true; _hidden.Add(r); MapSkipped++; }
            }
        }

        private void Before(ModCamera c)
        {
            var cam = c.Camera;
            if (!cam) return;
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

        private void Draw(ModCamera c, Camera cam)
        {
            if (!_mat) _mat = new Material(_sky.PrecipShader) { hideFlags = HideFlags.HideAndDontSave };
            if (!_views.TryGetValue(cam, out var v)) _views[cam] = v = new View();
            if (v.Cb == null)
            {
                v.Cb = new CommandBuffer { name = "GraphicsOverhaul precipitation" };
                v.Props = new MaterialPropertyBlock[3];
                for (int i = 0; i < 3; i++) v.Props[i] = new MaterialPropertyBlock();
                cam.AddCommandBuffer(CameraEvent.AfterForwardAlpha, v.Cb);
            }
            float now = Time.time;
            float dt = v.LastTime < 0f ? 0f : Mathf.Clamp(now - v.LastTime, 0f, 0.25f);
            v.LastTime = now;

            // What falls here and how much: the game's rule per place, the weather's intensity as let through.
            var pos = cam.transform.position;
            Precip kind = ForceKind == "rain" ? Precip.Rain : ForceKind == "snow" ? Precip.Snow : _weather.At(pos);
            float intensity = _weather.Intensity;   // 0 none, 1 light, 2 heavy
            float target = ForceAmount >= 0f ? ForceAmount : intensity <= 1f ? 0.35f * intensity : Mathf.Lerp(0.35f, 1f, intensity - 1f);
            float heavy = Mathf.Clamp01(intensity - 1f);
            float storm = ForceStorm >= 0f ? ForceStorm : _weather.GameStorm ? _weather.StormGate : 0f;
            // Indoors: the game's ambient areas (it does the same with its own rain). Elsewhere the height map keeps drops out of
            // buildings and from under roofs; the lighting's indoor flag (rays up hitting buildings, which a street between tall
            // buildings also passes) only stands in while there's no map.
            bool noMap = !v.MapReady || _heightFailed;
            if (c.InAmbientTrigger || (noMap && _lighting != null && _lighting.InsideOf(cam) > 0.5f) || kind == Precip.None) target = 0f;
            v.Target = target;
            // A change of kind (into a snow area) fades out, then in.
            if (kind != v.Kind && kind != Precip.None)
            {
                if (v.Amount > 0.01f) target = 0f;
                else v.Kind = kind;
            }
            float k = EaseSeconds > 0f ? dt / EaseSeconds : 1f;
            v.Amount = Mathf.MoveTowards(v.Amount, target, k);
            v.Storm = Mathf.MoveTowards(v.Storm, storm, k * 0.5f);
            v.Heavy = Mathf.MoveTowards(v.Heavy, ForceAmount >= 0f ? Mathf.Clamp01((ForceAmount - 0.35f) / 0.65f) : heavy, k);
            bool snow = v.Kind == Precip.Snow;

            // The wind: the clouds' direction, wandering in a storm, the surface speed by the weather, gusts.
            var wd = _clouds != null ? _clouds.WindNow : Vector2.zero;
            wd = wd.sqrMagnitude > 1e-6f ? wd.normalized : new Vector2(1f, 0f);
            double tv = Time.timeAsDouble;
            float veer = StormVeer * v.Storm * (snow ? 0.3f + 0.7f * BurstNow : 1f) * (float)(0.6 * Math.Sin(tv * 0.23 + 0.5) + 0.4 * Math.Sin(tv * 0.71 + 2.1));
            wd = new Vector2(wd.x * Mathf.Cos(veer) - wd.y * Mathf.Sin(veer), wd.x * Mathf.Sin(veer) + wd.y * Mathf.Cos(veer));
            float speed = v.Amount <= 0.01f ? WindCalm : Mathf.Lerp(WindLight, WindHeavy, v.Heavy);
            speed = Mathf.Lerp(speed, snow ? WindBlizzard : WindStorm, v.Storm);
            double t = Time.timeAsDouble;
            float gust = 1f + (Gust + StormGust * v.Storm) * (float)(0.6 * Math.Sin(t * 0.37) * Math.Sin(t * 0.11 + 1.3) + 0.4 * Math.Sin(t * 1.7 + 0.4));
            float slow = 0.5f + 0.5f * (float)(0.55 * Math.Sin(t * 0.11 + 0.3) + 0.3 * Math.Sin(t * 0.047 + 1.9) + 0.15 * Math.Sin(t * 0.23 + 4.1));
            float th = Mathf.Lerp(0.82f, 0.55f, v.Storm);
            float burst = snow ? Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(th, th + 0.15f, slow)) : 0f;
            BurstNow = burst;
            float eddy = (snow ? Mathf.Lerp(EddyCalm, Mathf.Lerp(EddySnowBurst, EddyBlizzard, v.Storm), burst) : Mathf.Lerp(EddyRainCalm, EddyRainStorm, v.Storm)) * Mathf.Clamp01(v.Amount / 0.35f);
            gust *= 1f + BurstGust * burst;
            float windNow = speed * gust;
            v.Wind = v.Wind < 0f ? windNow : Mathf.Lerp(v.Wind, windNow, 1f - Mathf.Exp(-dt / 0.8f));
            float fall = snow ? SnowFall : Mathf.Lerp(RainFallLight, RainFallHeavy, v.Heavy);
            var vel = new Vector3(wd.x * v.Wind, -fall, wd.y * v.Wind);

            // The camera's light, as the forward objects get it (the lighting set it before this hook).
            var sh = RenderSettings.ambientProbe;
            sh.Evaluate(_dirs, _shOut);
            var ambUp = _shOut[0];
            var ambSide = (_shOut[1] + _shOut[2] + _shOut[3] + _shOut[4]) * 0.25f;
            var (sunCol, sunDir) = KeyLight();
            int lamps = PickLamps(pos, LampCount(_quality.Value));
            LampsNow = lamps;

            // The whiteout: in a blizzard the fog closes in on this camera.
            v.FogSaved = true;
            v.FogStartWas = RenderSettings.fogStartDistance;
            v.FogEndWas = RenderSettings.fogEndDistance;
            float blizzard = snow ? v.Storm * Mathf.Clamp01(v.Amount / 0.35f) : 0f;
            if (blizzard > 0f && RenderSettings.fog && RenderSettings.fogMode == FogMode.Linear && v.FogEndWas > BlizzardFogEnd)
            {
                RenderSettings.fogEndDistance = Mathf.Lerp(v.FogEndWas, BlizzardFogEnd, blizzard);
                RenderSettings.fogStartDistance = Mathf.Lerp(v.FogStartWas, 0f, blizzard);
            }
            v.FogEnd = RenderSettings.fogEndDistance;
            var fog = new Vector4(RenderSettings.fog ? 1f : 0f, RenderSettings.fogStartDistance, RenderSettings.fogEndDistance,
                                  RenderSettings.fogMode == FogMode.Linear ? 0f : RenderSettings.fogDensity);

            v.Cb.Clear();
            v.Drops = 0;
            v.Splashes = 0;
            var map = v.MapReady && v.Height ? (Texture)v.Height : Texture2D.blackTexture;
            var mapBox = v.MapReady && v.Height ? v.MapBox : Vector4.zero;
            var turb = new Vector4(eddy, EddyRate * (1f + 0.5f * v.Storm), snow ? EddyVertical : 0f, 1.7f);
            float scale = QualityScale(_quality.Value);
            float pixAt1 = 2f * Mathf.Tan(0.5f * cam.fieldOfView * Mathf.Deg2Rad) / Mathf.Max(1, cam.pixelHeight);
            var screen = new Vector4(cam.pixelWidth, cam.pixelHeight, pixAt1, snow ? SnowOverHaze : RainOverHaze);
            float rows = cam.pixelHeight / 1080f;
            var dof = new Vector4(DofFocus, DofAperture * rows, DofKeep, DofMax * rows);
            var ahead = cam.transform.forward; ahead.y = 0f;
            ahead = ahead.magnitude > 0.2f ? ahead.normalized : Vector3.zero;   // looking straight down: centred
            for (int l = 0; l < LayerBox.Length && l < 3; l++)
            {
                float S = LayerBox[l];
                for (int g = 0; g < 4; g++)
                {
                    var d = v.Disp[l, g] + vel * (GroupSpeed[g] * dt);
                    d.x = Mathf.Repeat(d.x, S); d.y = Mathf.Repeat(d.y, S); d.z = Mathf.Repeat(d.z, S);
                    v.Disp[l, g] = d;
                }
                if (_quality.Value == PrecipQuality.Low && l == 2) continue;   // Low: no far layer
                int n = Mathf.RoundToInt(LayerDrops[l] * (snow || l > 0 ? 1f : RainNearDrops) * scale * v.Amount);
                if (n <= 0 || v.Kind == Precip.None) continue;
                var p = v.Props[l];
                var mid = pos + ahead * (S * BoxAhead);
                p.SetVector("_GOPrecipBox", new Vector4(mid.x - S / 2f, pos.y - S * BoxBelow, mid.z - S / 2f, S));
                p.SetVector("_GOPrecipEdge", new Vector4(EdgeSoft, TopSoft, 0f, 0f));
                var disp = new Vector4[4];
                for (int g = 0; g < 4; g++) { var d = v.Disp[l, g]; disp[g] = new Vector4(d.x, d.y, d.z, GroupSpeed[g]); }
                p.SetVectorArray("_GOPrecipDisp", disp);
                p.SetVector("_GOPrecipVel", new Vector4(vel.x, vel.y, vel.z, snow ? SnowStreakTime : StreakTime));
                p.SetVector("_GOPrecipDof", dof);
                p.SetVector("_GOPrecipFlake", new Vector4(FlakeSpread, FlakeClumps, FlakeClumpSize, FlakeIrregular));
                p.SetVector("_GOPrecipSize", new Vector4(snow ? SnowWidth : RainWidth, snow ? MinPixels : RainMinPixels, l == 0 ? (snow ? 0.3f : RainNear) : 2f, 17 + l * 101));
                p.SetVector("_GOPrecipLook", new Vector4(snow ? 1f : 0f, snow ? SnowAlpha : RainAlpha, snow ? SnowSoft : RainSoft, snow ? SnowFlutter : 0f));
                p.SetVector("_GOPrecipAmbUp", ambUp);
                p.SetVector("_GOPrecipAmbSide", ambSide);
                p.SetVector("_GOPrecipSun", sunCol);
                p.SetVector("_GOPrecipSunDir", sunDir);
                p.SetVector("_GOPrecipFog", fog);
                p.SetVector("_GOPrecipFogColor", RenderSettings.fogColor);
                p.SetVector("_GOPrecipScreen", screen);
                p.SetVectorArray("_GOPrecipLightPos", _lPos);
                p.SetVectorArray("_GOPrecipLightCol", _lCol);
                p.SetVectorArray("_GOPrecipLightDir", _lDir);
                p.SetVectorArray("_GOPrecipLightCone", _lCone);
                p.SetVector("_GOPrecipLights", new Vector4(lamps, 0f, 0f, 0f));
                p.SetTexture("_GOPrecipHeight", map);
                p.SetVector("_GOPrecipHeightBox", mapBox);
                p.SetVector("_GOPrecipTurb", turb);
                if (!HideDrops) v.Cb.DrawProcedural(Matrix4x4.identity, _mat, 0, MeshTopology.Triangles, n * 6, 1, p);
                v.Drops += n;
            }
            // Rain's splashes on the height map (snow just settles: it fades on the surface).
            int splashes = Mathf.RoundToInt(SplashSlots * scale * v.Amount);
            if (!snow && v.MapReady && splashes > 0 && v.Kind == Precip.Rain)
            {
                var p = v.Props[0];   // the near layer's: the same light, lamps, fog and map
                var smid = pos + ahead * (SplashBox * BoxAhead);
                p.SetVector("_GOPrecipSplashBox", new Vector4(smid.x - 0.5f * SplashBox, 0f, smid.z - 0.5f * SplashBox, SplashBox));
                p.SetVector("_GOPrecipSplash", new Vector4(SplashLife, RippleRadius, SplashFade, RippleLife));
                int sheets = CrownSheets(_quality.Value), flung = MaxDroplets(_quality.Value);
                p.SetVector("_GOPrecipSplashCrown", new Vector4(sheets, flung, CrownRadius, CrownLife));
                p.SetVector("_GOPrecipSplashDrop", new Vector4(DropSpeedMin, DropSpeedMax, DropWidth, CrownHeight));
                if (v.Drops == 0) return;   // the near layer's block wasn't filled
                if (!HideDrops && !HideSplashes) v.Cb.DrawProcedural(Matrix4x4.identity, _mat, 1, MeshTopology.Triangles, splashes * (1 + sheets + flung) * 6, 1, p);
                v.Splashes = splashes;
            }
        }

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
            if (!cam || !_views.TryGetValue(cam, out var v) || !v.FogSaved) return;
            v.FogSaved = false;
            RenderSettings.fogStartDistance = v.FogStartWas;
            RenderSettings.fogEndDistance = v.FogEndWas;
        }

        public void Dispose()
        {
            _before?.Dispose();
            _after?.Dispose();
            _weather.GameShare = 1f;
            foreach (var kv in _views)
            {
                if (kv.Key && kv.Value.Cb != null) kv.Key.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, kv.Value.Cb);
                Free(kv.Value);
            }
            _views.Clear();
            if (_mat) UnityEngine.Object.Destroy(_mat);
            if (_heightCam) UnityEngine.Object.Destroy(_heightCam.gameObject);
        }
    }
}
