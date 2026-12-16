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
    /// <summary>
    /// Fresh snow and tracks (Shaders/Snow.shader; the owner: "for snow, i would put a 'fresh snow' shader instead of wetness
    /// which is affected by vehicles to leave streaks and by steps. Fresh snow should affect bump map too, not only the
    /// color"). Per camera: a cover level that builds while it snows where the camera is and melts only outside the snowy
    /// places; a track map round the camera (top-down, 0.125 m a texel) that grounded wheels and players' feet press grooves
    /// into, refilled while it snows; and at BeforeReflections, ahead of the AO compose, the G-buffer's snow (fresh cover and
    /// the snow already in the textures) gets drifted bumps in its normals and the grooves; fresh cover turns it white.
    /// </summary>
    internal sealed class SnowFeature : IDisposable
    {
        private readonly ManualLogSource _log;
        private readonly SkyFeature _sky;
        private readonly WeatherFeature _weather;
        private readonly PrecipFeature _precip;
        private readonly AmbientOcclusionFeature _ao;
        private readonly ConfigEntry<bool> _on;
        private readonly ConfigEntry<PrecipQuality> _quality;

        // The shells (SnowShell.shader): snow built up as geometry on every nearby opaque mesh. Depth at full cover (m; 0.12
        // before the owner asked for thick, rounded slabs), the lip (the share of the depth the rounded edge bulges out), the
        // cover snowy places show without snowfall (1.2's island is white already), the snow's albedo and smoothness. Reach (m)
        // and the most renderers drawn, by the rain-and-snow level (Game, Low, Medium, High, Ultra; Low draws none, for the
        // 1050 Ti; Game uses Medium's).
        public float ShellDepth = 0.16f, ShellLip = 0.45f, ShellSnowyBase = 0.5f;
        public float[] ShellReach = { 45f, 0f, 45f, 70f, 100f };
        public int[] ShellMax = { 500, 0, 500, 1000, 2000 };
        public float ShellListEvery = 3f;
        private readonly List<Renderer> _shellCands = new List<Renderer>();
        private readonly List<(float D, Renderer R)> _shellNear = new List<(float, Renderer)>();
        private readonly Plane[] _planes = new Plane[6];
        private float _shellListed = -100f;
        private Material _shellMat;
        private static readonly string[] ShellSkipLayers = { "Player", "Ragdoll", "Character", "UI", "Water", "Ignore Raycast", "TransparentFX" };
        /// <summary>The self-test's: renderers in the list, drawn last frame (per the last camera), ms the list took.</summary>
        public int ShellCandidates => _shellCands.Count;
        public int ShellsDrawn { get; private set; }
        public float ShellListMs { get; private set; }
        private readonly IDisposable _before;
        private Material _mat;
        private bool _failed;
        private readonly Func<Camera, bool> _keep;

        // Seconds to cover at full snowfall and to melt from covered (outside the snowy places); tracks refill in FillSeconds of
        // full snowfall.
        public float CoverSeconds = 120f, MeltSeconds = 900f, FillSeconds = 90f;
        // The look: bumps' and grooves' strength, packed snow's albedo factor, and fresh snow's smoothness and albedo (gamma)
        // until the game's own snow is measured (GameSnow; the albedo is that on 1.2's snow mountain, the G-buffer's median).
        // BumpStrength: the drifts' slope in the normal (0: smooth, the owner's look of 2026-12-16; 0.35 before).
        public float BumpStrength = 0f, GrooveStrength = 0.6f, PackedFactor = 0.82f, SnowSmooth = 0.3f;
        // The undulation's strength (metres-wide, faint), the share of cells that glint, a glint's smoothness, the blue in the
        // undulation's dips (0 to 1).
        public float DetailStrength = 1f, GlintShare = 0.5f, GlintSmooth = 0.92f, HollowBlue = 1f;
        public Color SnowAlbedo = new Color(0.71f, 0.76f, 0.80f);
        // The track map: its side (m), texel (m), the snap its centre moves by (m); stamps: feet and wheels.
        public float TrackSize = 64f, TrackTexel = 0.125f, TrackSnap = 8f, StampReach = 80f;
        // A finer level round the camera (the owner: tracks "not pixelated like ours"; "resolution needs to be significantly
        // higher as you get closer to camera"): its side (m, 0 for none), texel (m), snap (m). The surface blends from it to
        // the coarse level over its last 1.5 m.
        public float TrackFineSize = 16f, TrackFineTexel = 0.03125f, TrackFineSnap = 2f;
        // Buildup in corners (the owner, 2026-12-16: snow piling up in corners): a fillet against every step of the field's
        // top (a wall, an object's foot) higher than FilletStep, FilletHeight high at full cover and FilletReach wide, less
        // on the windward side (that share). The fillet map round the camera: its side, texel and snap (m), redrawn when it
        // moves and every FilletEvery seconds (the field's tiles and the wind change); it fades over its last 4 m.
        public float FilletHeight = 0.35f, FilletReach = 0.6f, FilletStep = 0.35f, FilletWindward = 0.6f;
        public float FilletSize = 64f, FilletTexel = 0.125f, FilletSnap = 8f, FilletEvery = 2f;
        // Everything read from the fillet map (the fillets, the top's slope for facing up, a wall's foot) fades with the distance
        // from the camera over FilletFade m before the map's box can end there: the box moves in snaps and is drawn again from
        // the field's tiles, so near its edge a fillet or a slope appeared or went in one frame (snow-pop, walls 25 to 32 m off).
        public float FilletFade = 6f;
        // The game's snow in the G-buffer (the textured term): its texture's blue-white (b over r, this ramp) or the palette's
        // near-white (luminance, this ramp); a neutral grey as pale isn't snow. The luminance ramp sits below the village's open
        // neutral surfaces (snowpop-w3g2-win: none under 0.84, then 21 to 531 blocks a 0.02 bin up to 0.99, smoothness 0.05): at
        // 0.86 to 0.92 it ran across them and they flickered as the camera moved (1.2% of the view in a frame walking; 0.17% at
        // 0.78 to 0.84, 2.3% at 0.93 to 0.95).
        public Vector2 SnowishLum = new Vector2(0.78f, 0.84f), SnowishBlue = new Vector2(0.02f, 0.06f);
        // Roads cleared to slush (F16, the owner's concept: "roads cleared to slush with tyre tracks, pavements and verges
        // white"): the game's lanes (Road, its RoadNodeBase path; the same in 1.1) drawn into a map round the camera, LaneHalf m
        // each side of a lane's path. On a lane the cover is SlushCover of the open ground's (patchy, in the drifts' hollows
        // first) and in its two wheel paths (WheelOffset m off its middle, WheelHalf wide) WheelCover; the snow there is the
        // slush: SlushTint x the snow, SlushSmooth (wet). The fillets against a kerb stay (snow pushed to the gutter), and no
        // shells on a lane. The map keeps the lane's height, so a roof over a road or a road under a bridge isn't taken. Its
        // side, texel and snap (m); the lanes listed every RoadsEvery s.
        // snowlook-a7-win: at a cover of 0.4 the drifts' threshold left the lane bare asphalt with ragged edges, no slush and
        // no wheel paths to see: the slush is now most of the lane (0.85), darker (wet grey slush, about 0.38 on the game's
        // snow), and the wheel paths are where the asphalt shows.
        public float LaneHalf = 1.9f, WheelOffset = 0.8f, WheelHalf = 0.3f, SlushCover = 0.85f, WheelCover = 0.05f, SlushSmooth = 0.6f;
        public Color SlushTint = new Color(0.5f, 0.48f, 0.45f);
        public float RoadSize = 96f, RoadTexel = 0.25f, RoadSnap = 8f, RoadsEvery = 10f;
        public bool Roads = true;
        /// <summary>The lanes' segments known, and the last map's (the self-test's).</summary>
        public int RoadSegments => _segA.Count;
        public int RoadSegmentsDrawn { get; private set; }
        /// <summary>The self-test's: the lane segments whose middle is within r of p (from, to).</summary>
        public void RoadSegmentsNear(Vector3 p, float r, List<(Vector3 A, Vector3 B)> into)
        {
            into.Clear();
            for (int i = 0; i < _segA.Count; i++)
            {
                Vector3 a = _segA[i], b = _segB[i];
                if (((a + b) * 0.5f - p).sqrMagnitude <= r * r) into.Add((a, b));
            }
        }
        // A wheel's stamp radius: TyreShare x its tyre's width (the visual wheel's narrowest side: the game's wheel collider holds
        // it as its first child), else, with no visual, the old rule from the collider's radius.
        public float FootRadius = 0.13f, FootDepth = 0.6f, WheelDepth = 1f, WheelMinWidth = 0.18f, TyreShare = 0.7f;
        // Tracks' look (the owner, 2026-12-16: "in this game tires are smooth, so smooth tracks are fine, just they should look
        // like tracks"): a soft raised rim of pushed snow beside each groove (its height, a share of the groove's depth) and a
        // compacted floor, darker (PackedFactor) and a little shinier (its smoothness).
        public float RimShare = 0.35f, PackedSmooth = 0.45f;
        /// <summary>As the wetness's (the self-test checks it).</summary>
        public float Row0Up = -1f;
        /// <summary>The self-test's: the cover forced (0 to 1), or -1.</summary>
        public float ForceCover = -1f;
        /// <summary>The self-test's (snow-pop): 1 leaves a term of the cover out: x the textured snow (2: found as before W3), y
        /// the field's openness, z its kinds, w the ground's memory (the camera's level instead). And for DebugCam, per block of
        /// DebugBlock pixels: DebugA the cover's terms (the snow, the level, the openness, the textured snow), DebugB the world
        /// point (y -1e5 where there's none) and the luminance after the snow, DebugC the albedo before the snow (gamma) and the
        /// normal's y, DebugD the fresh cover, the smoothness before, the game's snow texture's luminance there and the textured
        /// snow as found before W3. AccOnLast: whether the last camera drawn took its cover from the memory.</summary>
        public Vector4 Switch = Vector4.zero;
        public Camera DebugCam = null;
        public int DebugBlock = 8;
        public RenderTexture DebugA, DebugB, DebugC, DebugD;
        public bool AccOnLast => _accOn;

        // The game's own snow (F11, one snow material): the texture of the terrain layer the game labels Snow, mapped as the
        // terrain maps it (fresh snow and the shells take it), and its mean (gamma), read back once. Looked for every few
        // seconds until found; a scene without a snow layer keeps SnowAlbedo.
        public Color GameSnow { get; private set; }
        public float GameSnowSmooth { get; private set; }
        public bool GameSnowMeasured { get; private set; }
        public string GameSnowFrom { get; private set; } = "none";
        private Texture2D _gameTex;
        private Terrain _gameTerrain;
        private Vector4 _gameMap, _gameRes;
        private float _gameNext;
        private RenderTexture _gameRt;
        private Color Look => GameSnowMeasured ? GameSnow : SnowAlbedo;
        private float LookSmooth => GameSnowMeasured ? GameSnowSmooth : SnowSmooth;
        private static readonly int IdGameTex = Shader.PropertyToID("_GOSnowGameTex"), IdGameMap = Shader.PropertyToID("_GOSnowGameMap"),
            IdGameRes = Shader.PropertyToID("_GOSnowGameRes");

        private Texture2D _measuredTex;   // the texture GameSnow is the mean of

        private void FindGameSnow()
        {
            // Terrains stream in and out (clones): look again when this one goes, or until the mean is read.
            if ((_gameTex && _gameTerrain && (GameSnowMeasured || _measuring)) || Time.unscaledTime < _gameNext) return;
            _gameNext = Time.unscaledTime + 5f;
            _gameTex = null; _gameTerrain = null; _gameMap = Vector4.zero;
            GameSnowFrom = "none";
            var mgr = UnitySingleton<TerrainLayerSurfaceManager>.InstanceExists ? UnitySingleton<TerrainLayerSurfaceManager>.Instance : null;
            foreach (var t in Terrain.activeTerrains)
            {
                var layers = t && t.terrainData ? t.terrainData.terrainLayers : null;
                if (layers == null) continue;
                foreach (var l in layers)
                {
                    if (!l || !(l.diffuseTexture is Texture2D tex) || l.tileSize.x <= 0f || l.tileSize.y <= 0f) continue;
                    bool snow = (mgr && mgr.GetWobblySurface(l) == WobblySurface.Snow) || l.name.IndexOf("snow", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!snow) continue;
                    // The terrain's splat UV: (p - its corner) / the tile + the offset / the tile.
                    var o = t.GetPosition();
                    _gameTex = tex; _gameTerrain = t;
                    GameSnowSmooth = l.smoothness;   // 0 on 1.2, as the G-buffer has it (snowpop-c-win)
                    _gameMap = new Vector4(1f / l.tileSize.x, 1f / l.tileSize.y, (l.tileOffset.x - o.x) / l.tileSize.x, (l.tileOffset.y - o.z) / l.tileSize.y);
                    _gameRes = new Vector4(Mathf.Log(tex.width / l.tileSize.x, 2f), 0f, 0f, 0f);
                    GameSnowFrom = $"terrain layer '{l.name}' ('{tex.name}', {tex.width}x{tex.height}, tile {l.tileSize.x:0.##} x {l.tileSize.y:0.##} m, offset {l.tileOffset}) on '{t.name}' at {o}";
                    if (_measuredTex != tex) { GameSnowMeasured = false; MeasureGameSnow(tex); }
                    return;
                }
            }
        }

        // The mean: the texture drawn into 16 x 16 and read back, averaged here (gamma: the game draws in gamma space). A
        // black read (snowpop-c-win: the first one came back 0, 0, 0 while the scene was loading) is thrown away and tried again.
        private bool _measuring;
        private void MeasureGameSnow(Texture2D tex)
        {
            if (!SystemInfo.supportsAsyncGPUReadback || _measuring) return;
            if (!_gameRt)
            {
                _gameRt = new RenderTexture(16, 16, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
                    { hideFlags = HideFlags.HideAndDontSave, name = "GraphicsOverhaul game snow's mean" };
                _gameRt.Create();
            }
            Graphics.Blit(tex, _gameRt);
            _measuring = true;
            AsyncGPUReadback.Request(_gameRt, 0, TextureFormat.RGBA32, r =>
            {
                _measuring = false;
                if (r.hasError || _gameTex != tex) return;
                var px = r.GetData<Color32>();
                float sr = 0f, sg = 0f, sb = 0f;
                for (int i = 0; i < px.Length; i++) { sr += px[i].r; sg += px[i].g; sb += px[i].b; }
                float k = 1f / (255f * Mathf.Max(1, px.Length));
                var m = new Color(sr * k, sg * k, sb * k);
                if (QualitySettings.activeColorSpace == ColorSpace.Linear) m = m.gamma;
                if (0.2126f * m.r + 0.7152f * m.g + 0.0722f * m.b < 0.05f)
                {
                    _log.LogInfo($"Fresh snow: the game's snow from {GameSnowFrom} read back black; trying again");
                    _gameNext = Time.unscaledTime + 2f;
                    return;
                }
                GameSnow = m;
                GameSnowMeasured = true;
                _measuredTex = tex;
                _log.LogInfo($"Fresh snow: the game's snow from {GameSnowFrom}, its mean {GameSnow.r:0.000}, {GameSnow.g:0.000}, {GameSnow.b:0.000} (gamma)");
            });
        }

        private void GameSnowGlobals(CommandBuffer cb)
        {
            if (_gameTex) cb.SetGlobalTexture(IdGameTex, _gameTex);
            cb.SetGlobalVector(IdGameMap, _gameTex ? _gameMap : Vector4.zero);
            cb.SetGlobalVector(IdGameRes, _gameRes);
        }

        private sealed class View
        {
            public CommandBuffer Cb, ShellCb;
            public RenderTexture MaskA, MaskB, Tracks, TracksOld, Fine, FineOld, Fillet, Road;
            public Vector2 Center, FineCenter, FilletCenter, RoadCenter = new Vector2(1e9f, 1e9f);
            public Vector4 RoadBox;
            public bool RoadDirty;
            public int RoadVersion = -1;
            public float FilletAt = -100f;
            public Vector2 FilletWind;
            public bool TracksReady, FineReady;
            public float Cover, LastTime = -1f;
            public bool Running;
        }
        private readonly Dictionary<Camera, View> _views = new Dictionary<Camera, View>();

        // The stamps of this frame (capsules), gathered once in Update for every camera.
        private readonly List<Vector4> _stampA = new List<Vector4>(), _stampB = new List<Vector4>();
        private readonly List<RagdollFoot> _feet = new List<RagdollFoot>();   // TOOLKIT-GAP: the game's foot component, read only
        private readonly List<WheelCollider> _wheels = new List<WheelCollider>();
        private readonly Dictionary<Component, Vector3> _last = new Dictionary<Component, Vector3>();
        private readonly HashSet<Component> _touching = new HashSet<Component>();
        private readonly Dictionary<WheelCollider, float> _tyre = new Dictionary<WheelCollider, float>();
        private readonly List<WheelCollider> _tyreGone = new List<WheelCollider>();
        private readonly RaycastHit[] _hits = new RaycastHit[8];
        private float _listed = -100f;
        private readonly Vector4[] _arrA = new Vector4[64], _arrB = new Vector4[64];
        /// <summary>The stamps last frame (the self-test's), and the wheels and feet it watches.</summary>
        public int StampsNow { get; private set; }
        public int WheelsKnown => _wheels.Count;
        public int FeetKnown => _feet.Count;
        private readonly List<(Vector4 A, Vector4 B)> _extra = new List<(Vector4, Vector4)>();
        // The lanes: every Road's path as segments (from, to), rebuilt when the roads change.
        private readonly List<Vector4> _segA = new List<Vector4>(), _segB = new List<Vector4>();
        private readonly HashSet<int> _roadIds = new HashSet<int>(), _roadIdsNow = new HashSet<int>();
        private float _roadsListed = -100f;
        private int _roadVersion;

        /// <summary>The self-test's: a track from a to b (radius m, depth 0 to 1), stamped next frame.</summary>
        public void AddStamp(Vector3 a, Vector3 b, float radius, float depth) =>
            _extra.Add((new Vector4(a.x, a.y, a.z, radius), new Vector4(b.x, b.y, b.z, depth)));

        private static readonly int IdMaskA = Shader.PropertyToID("_GOSnowMaskA"), IdMaskB = Shader.PropertyToID("_GOSnowMaskB"),
            IdDepth = Shader.PropertyToID("_GOSnowDepth"), IdHeight = Shader.PropertyToID("_GOSnowHeight"), IdTracks = Shader.PropertyToID("_GOSnowTracks"),
            IdMap = Shader.PropertyToID("_GOSnowMap"), IdShell = Shader.PropertyToID("_GOShell"), IdShellLook = Shader.PropertyToID("_GOShellLook"), IdFx = Shader.PropertyToID("_GOSnowFx"), IdMapTexel = Shader.PropertyToID("_GOSnowMapTexel"), IdTrackBox = Shader.PropertyToID("_GOSnowTrackBox"), IdCam = Shader.PropertyToID("_GOSnowCam"),
            IdRight = Shader.PropertyToID("_GOSnowRight"), IdUp = Shader.PropertyToID("_GOSnowUp"), IdFwd = Shader.PropertyToID("_GOSnowFwd"),
            IdClip = Shader.PropertyToID("_GOSnowClip"), IdRow0 = Shader.PropertyToID("_GOSnowRow0Up"), IdLevel = Shader.PropertyToID("_GOSnowLevel"), IdAcc = Shader.PropertyToID("_GOSnowAcc"), IdShellAcc = Shader.PropertyToID("_GOShellAcc"),
            IdLook = Shader.PropertyToID("_GOSnowLook"), IdRefill = Shader.PropertyToID("_GOSnowRefill"), IdOld = Shader.PropertyToID("_GOSnowOld"),
            IdOldBox = Shader.PropertyToID("_GOSnowOldBox"), IdStampA = Shader.PropertyToID("_GOStampA"), IdStampB = Shader.PropertyToID("_GOStampB"),
            IdG0 = Shader.PropertyToID("_GOGBuf0"), IdG1 = Shader.PropertyToID("_GOGBuf1"), IdG2 = Shader.PropertyToID("_GOGBuf2"),
            IdSwitch = Shader.PropertyToID("_GOSnowSwitch"), IdDebug = Shader.PropertyToID("_GOSnowDebug"), IdSun = Shader.PropertyToID("_GOSnowSun"),
            IdTracksF = Shader.PropertyToID("_GOSnowTracksF"), IdTrackBoxF = Shader.PropertyToID("_GOSnowTrackBoxF"),
            IdCoarse = Shader.PropertyToID("_GOSnowCoarse"), IdCoarseBox = Shader.PropertyToID("_GOSnowCoarseBox"),
            IdTrackLook = Shader.PropertyToID("_GOSnowTrackLook"), IdFillet = Shader.PropertyToID("_GOSnowFillet"),
            IdFilletBox = Shader.PropertyToID("_GOSnowFilletBox"), IdFilletPar = Shader.PropertyToID("_GOSnowFilletPar"),
            IdFilletFade = Shader.PropertyToID("_GOSnowFilletFade"), IdSnowish = Shader.PropertyToID("_GOSnowSnowish"),
            IdRoads = Shader.PropertyToID("_GOSnowRoads"), IdRoadBox = Shader.PropertyToID("_GOSnowRoadBox"), IdRoadPar = Shader.PropertyToID("_GOSnowRoadPar"),
            IdRoadLane = Shader.PropertyToID("_GOSnowRoadLane"), IdSlush = Shader.PropertyToID("_GOSnowSlush"),
            IdRoadA = Shader.PropertyToID("_GORoadA"), IdRoadB = Shader.PropertyToID("_GORoadB");
        private static readonly int[] IdSH =
        {
            Shader.PropertyToID("_GOSHAr"), Shader.PropertyToID("_GOSHAg"), Shader.PropertyToID("_GOSHAb"),
            Shader.PropertyToID("_GOSHBr"), Shader.PropertyToID("_GOSHBg"), Shader.PropertyToID("_GOSHBb"), Shader.PropertyToID("_GOSHC"),
        };

        public SnowFeature(BaseUnityPlugin mod, ManualLogSource log, SkyFeature sky, WeatherFeature weather, PrecipFeature precip,
                           AmbientOcclusionFeature ao, ConfigEntry<bool> on, ConfigEntry<PrecipQuality> quality)
        {
            _quality = quality;
            _log = log;
            _sky = sky;
            _weather = weather;
            _precip = precip;
            _ao = ao;
            _on = on;
            _before = ModCameras.OnBeforeRender(mod, "fresh snow", Before, -7);
            // Fresh cover and the textured snow both need to know what's under a roof.
            _keep = c => _on.Value && (CoverOf(c) > 0.001f || ForceCover > 0f || SnowNearby(c.transform.position));
            _precip?.KeepMaps.Add(_keep);
        }

        /// <summary>The camera's fresh cover now (0 to 1).</summary>
        public float CoverOf(Camera c) => c && _views.TryGetValue(c, out var v) ? v.Cover : 0f;
        public bool RunningOn(Camera c) => c && _views.TryGetValue(c, out var v) && v.Running;
        public RenderTexture MaskOf(Camera c) => c && _views.TryGetValue(c, out var v) ? v.MaskA : null;
        public RenderTexture TracksOf(Camera c) => c && _views.TryGetValue(c, out var v) ? v.Tracks : null;

        /// <summary>Whether snow lies anywhere in view of a point (the occlusion field's weather volumes; the plugin sets it). The
        /// shader keeps the snow to where it lies, per texel; without it, the game's rule at the point.</summary>
        public Func<Vector3, bool> SnowNear;

        /// <summary>The ground's memory (Accumulation.cs; the plugin sets it): when it's ready and nothing is forced, the fresh
        /// snow and the shells take their cover per texel from it instead of the camera's level.</summary>
        public AccumulationFeature Acc;
        private bool _accOn;
        private float _accBase;
        private bool SnowNearby(Vector3 p) => SnowNear != null ? SnowNear(p) : _weather != null && _weather.GroundAt(p) == Precip.Snow;

        // How hard it snows in view (the cover grows with it; the shader keeps it to where snow lies): indoors or in the jungle
        // it still snows outside.
        private float SnowfallAt(Vector3 p) => State == null || !State.Live ? 0f : SnowNear != null ? (SnowNear(p) ? State.Amount : 0f) : State.SnowAt(p);

        /// <summary>The weather here (WeatherState.cs); the plugin sets it.</summary>
        public WeatherState State { get; set; }

        /// <summary>Every frame: the stamps of grounded wheels and feet near any camera.</summary>
        public void Update()
        {
            List<Camera> gone = null;
            foreach (var kv in _views) if (!kv.Key) (gone ??= new List<Camera>()).Add(kv.Key);
            if (gone != null) foreach (var c in gone) { Free(_views[c]); _views.Remove(c); }
            _stampA.Clear(); _stampB.Clear();
            StampsNow = 0;
            if (_failed || !_on.Value || _views.Count == 0) return;
            FindGameSnow();
            if (Time.unscaledTime - _listed > 1f)
            {
                _listed = Time.unscaledTime;
                _feet.Clear(); _feet.AddRange(UnityEngine.Object.FindObjectsOfType<RagdollFoot>());
                _wheels.Clear(); _wheels.AddRange(UnityEngine.Object.FindObjectsOfType<WheelCollider>());
                _tyreGone.Clear();
                foreach (var kv in _tyre) if (!kv.Key) _tyreGone.Add(kv.Key);
                foreach (var k in _tyreGone) _tyre.Remove(k);
            }
            if (Roads && Time.unscaledTime - _roadsListed > RoadsEvery) ListRoads();
            _touching.Clear();
            foreach (var w in _wheels)
            {
                if (!w || !w.enabled || !w.gameObject.activeInHierarchy || !Near(w.transform.position)) continue;
                if (!w.GetGroundHit(out var hit)) continue;
                Stamp(w, hit.point, WheelRadius(w), WheelDepth, 2f);
            }
            foreach (var f in _feet)
            {
                if (!f || !f.isActiveAndEnabled || !Near(f.transform.position)) continue;
                var root = f.transform.root;
                int n = Physics.RaycastNonAlloc(f.transform.position + Vector3.up * 0.05f, Vector3.down, _hits, 0.3f, ~0, QueryTriggerInteraction.Ignore);
                float best = float.MaxValue; Vector3 at = default;
                for (int i = 0; i < n; i++)
                    if (_hits[i].collider && _hits[i].collider.transform.root != root && _hits[i].distance < best) { best = _hits[i].distance; at = _hits[i].point; }
                if (best < float.MaxValue) Stamp(f, at, FootRadius, FootDepth, 0.4f);
            }
            // Sources that lifted off start a new track next time they touch.
            foreach (var e in _extra) { _stampA.Add(e.A); _stampB.Add(e.B); }
            _extra.Clear();
            List<Component> lifted = null;
            foreach (var k in _last.Keys) if (!_touching.Contains(k)) (lifted ??= new List<Component>()).Add(k);
            if (lifted != null) foreach (var k in lifted) _last.Remove(k);
            StampsNow = _stampA.Count;
        }

        private bool Near(Vector3 p)
        {
            foreach (var mc in ModCameras.All)
                if (mc.Camera && (mc.Camera.transform.position - p).sqrMagnitude < StampReach * StampReach) return true;
            return false;
        }

        // A wheel's stamp radius, its tyre's width measured once: the visual wheel's mesh bounds, scaled, at their narrowest (a
        // tyre is narrower than it is round); 0 when there's no such mesh or it isn't tyre-like.
        private float WheelRadius(WheelCollider w)
        {
            if (!_tyre.TryGetValue(w, out var width))
            {
                width = 0f;
                if (w.transform.childCount > 0)
                {
                    var mf = w.transform.GetChild(0).GetComponentInChildren<MeshFilter>();
                    if (mf && mf.sharedMesh)
                    {
                        var sz = Vector3.Scale(mf.sharedMesh.bounds.size, mf.transform.lossyScale);
                        width = Mathf.Min(Mathf.Abs(sz.x), Mathf.Min(Mathf.Abs(sz.y), Mathf.Abs(sz.z)));
                        if (width < 0.05f || width > Mathf.Min(1f, 2f * w.radius)) width = 0f;
                    }
                }
                _tyre[w] = width;
            }
            return width > 0f ? TyreShare * width : Mathf.Max(WheelMinWidth, 0.6f * w.radius);
        }

        private void Stamp(Component src, Vector3 at, float radius, float depth, float join)
        {
            _touching.Add(src);
            var from = _last.TryGetValue(src, out var l) && (l - at).sqrMagnitude < join * join ? l : at;
            _last[src] = at;
            if (_stampA.Count >= 256) return;
            _stampA.Add(new Vector4(from.x, from.y, from.z, radius));
            _stampB.Add(new Vector4(at.x, at.y, at.z, depth));
        }

        /// <summary>The lanes, when the set of roads changed (a world chunk loaded or went): each Road's nodes to their next.</summary>
        private void ListRoads()
        {
            _roadsListed = Time.unscaledTime;
            var roads = UnityEngine.Object.FindObjectsOfType<Road>();
            _roadIdsNow.Clear();
            foreach (var r in roads) if (r) _roadIdsNow.Add(r.GetInstanceID());
            if (_roadIdsNow.SetEquals(_roadIds)) return;
            _roadIds.Clear(); _roadIds.UnionWith(_roadIdsNow);
            _segA.Clear(); _segB.Clear();
            foreach (var r in roads)
            {
                var nodes = r ? r.GetRoadNodes() : null;
                if (nodes == null) continue;
                foreach (var n in nodes)
                {
                    if (!n) continue;
                    var next = n.GetNextNode();
                    if (!next) continue;
                    var a = n.GetPosition();
                    var b = next.GetPosition();
                    if ((a - b).sqrMagnitude > 80f * 80f || (a - b).sqrMagnitude < 1e-4f) continue;
                    _segA.Add(new Vector4(a.x, a.y, a.z, 0f));
                    _segB.Add(new Vector4(b.x, b.y, b.z, 0f));
                }
            }
            _roadVersion++;
        }

        /// <summary>The road map's box round the camera this frame, and whether it must be drawn again (Before: so the shells'
        /// buffer, which draws it, and the surface's, which reads it, agree on the box).</summary>
        private void PlanRoads(Vector3 pos, View v)
        {
            if (!Roads || RoadTexel <= 0f || _segA.Count == 0) { v.RoadBox = Vector4.zero; v.RoadDirty = false; return; }
            int res = Mathf.RoundToInt(RoadSize / RoadTexel);
            float size = res * RoadTexel;
            var rc = new Vector2(Mathf.Round(pos.x / RoadSnap) * RoadSnap, Mathf.Round(pos.z / RoadSnap) * RoadSnap);
            if (!v.Road || v.Road.width != res)
            {
                if (v.Road) { v.Road.Release(); UnityEngine.Object.Destroy(v.Road); }
                v.Road = Rt(res, res, RenderTextureFormat.ARGBFloat, "GraphicsOverhaul snow roads");
                v.Road.filterMode = FilterMode.Bilinear;
                v.RoadVersion = -1;
            }
            v.RoadDirty = rc != v.RoadCenter || v.RoadVersion != _roadVersion;
            v.RoadCenter = rc;
            v.RoadVersion = _roadVersion;
            v.RoadBox = new Vector4(rc.x - 0.5f * size, rc.y - 0.5f * size, size, RoadTexel);
        }

        /// <summary>Draws the road map (pass 15: each lane segment in the box, max blend) into cb when it's due.</summary>
        private void DrawRoads(CommandBuffer cb, View v)
        {
            if (!v.RoadDirty || !v.Road) return;
            v.RoadDirty = false;
            var box = v.RoadBox;
            float m = LaneHalf + 1f;
            float x0 = box.x - m, z0 = box.y - m, x1 = box.x + box.z + m, z1 = box.y + box.z + m;
            cb.SetRenderTarget(v.Road);
            cb.ClearRenderTarget(false, true, Color.clear);
            cb.SetGlobalVector(IdRoadBox, box);
            cb.SetGlobalVector(IdRoadLane, new Vector4(LaneHalf, WheelOffset, WheelHalf, 0f));
            int n = 0, drawn = 0;
            for (int i = 0; i < _segA.Count; i++)
            {
                var a = _segA[i]; var b = _segB[i];
                if (Mathf.Max(a.x, b.x) < x0 || Mathf.Min(a.x, b.x) > x1 || Mathf.Max(a.z, b.z) < z0 || Mathf.Min(a.z, b.z) > z1) continue;
                _arrA[n] = a; _arrB[n] = b; n++; drawn++;
                if (n == 64) { FlushRoads(cb, n); n = 0; }
            }
            if (n > 0) FlushRoads(cb, n);
            RoadSegmentsDrawn = drawn;
        }

        private void FlushRoads(CommandBuffer cb, int n)
        {
            for (int k = n; k < 64; k++) { _arrA[k] = new Vector4(0f, -1e4f, 0f, 0f); _arrB[k] = _arrA[k]; }
            cb.SetGlobalVectorArray(IdRoadA, _arrA);
            cb.SetGlobalVectorArray(IdRoadB, _arrB);
            cb.DrawProcedural(Matrix4x4.identity, _mat, 15, MeshTopology.Triangles, n * 6);
        }

        /// <summary>The road map's globals for a buffer that reads it (the shells', the surface's).</summary>
        private void RoadGlobals(CommandBuffer cb, View v)
        {
            cb.SetGlobalVector(IdRoadBox, v.Road ? v.RoadBox : Vector4.zero);
            if (v.Road) cb.SetGlobalTexture(IdRoads, v.Road);
            cb.SetGlobalVector(IdRoadPar, new Vector4(SlushCover, WheelCover, SlushSmooth, 0f));
            cb.SetGlobalVector(IdSlush, new Vector4(SlushTint.r, SlushTint.g, SlushTint.b, 0f));
        }

        private void Before(ModCamera c)
        {
            var cam = c.Camera;
            if (!cam) return;
            if (!_views.TryGetValue(cam, out var v)) _views[cam] = v = new View();
            float now = Time.time;
            float dt = v.LastTime < 0f ? 0f : Mathf.Clamp(now - v.LastTime, 0f, 0.5f);
            v.LastTime = now;
            var pos = cam.transform.position;
            float fall = SnowfallAt(pos);
            bool snowyPlace = SnowNearby(pos);
            if (fall > 0.02f) v.Cover = Mathf.MoveTowards(v.Cover, 1f, dt * fall / CoverSeconds);
            else if (!snowyPlace) v.Cover = Mathf.MoveTowards(v.Cover, 0f, dt / MeltSeconds);
            float cover = ForceCover >= 0f ? ForceCover : v.Cover;
            // The ground's memory, unless the self-test forces a cover: snow where it built up, for as long as it lies.
            _accOn = Acc != null && Acc.Ready && ForceCover < 0f && snowyPlace;
            _accBase = snowyPlace ? ShellSnowyBase : 0f;
            if (_accOn) cover = Mathf.Max(cover, Acc.SnowLevel);

            bool want = !_failed && _on.Value && _sky.SnowShader && _sky.LightOwned && RenderSettings.ambientMode == AmbientMode.Custom
                        && cam.allowHDR && (cover > 0.001f || snowyPlace || ForceCover >= 0f);
            if (!want)
            {
                if (v.Running) { v.Cb?.Clear(); v.ShellCb?.Clear(); v.Running = false; }
                return;
            }
            try
            {
                PlanRoads(pos, v);
                Record(cam, v, cover, fall, dt);
                RecordShells(cam, v, ForceCover >= 0f ? ForceCover : Mathf.Max(_accOn ? cover : v.Cover, snowyPlace ? ShellSnowyBase : 0f));
                v.Running = true;
            }
            catch (Exception e)
            {
                _failed = true;
                _log.LogWarning($"Fresh snow: {e.Message}; off");
                foreach (var x in _views.Values) { x.Cb?.Clear(); x.ShellCb?.Clear(); }
            }
        }

        // Each renderer is judged once (layer, mesh, an opaque material) and remembered: wx-snow on 1.2 found 3579 renderers,
        // and judging all of them every 3 s took 5.3 ms, a hitch. Now only the new ones are judged.
        private readonly Dictionary<MeshRenderer, bool> _shellJudged = new Dictionary<MeshRenderer, bool>();
        private int _shellSkip = -1;

        // The listing runs over several frames: one find, then ShellListPerFrame renderers judged a frame into a list that
        // replaces the candidates when it's done (wx-snow measured 2.1 ms for the whole listing in one frame, a hitch every 3 s).
        // ShellListMs is the longest frame's share of the last listing.
        public int ShellListPerFrame = 600;
        private MeshRenderer[] _shellAll;
        private int _shellAt = -1;
        private readonly List<Renderer> _shellBuild = new List<Renderer>();
        private float _shellSliceMax;

        private void ListShells()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (_shellAt < 0)
            {
                if (_shellSkip < 0)
                {
                    _shellSkip = 0;
                    foreach (var name in ShellSkipLayers) { int l = LayerMask.NameToLayer(name); if (l >= 0) _shellSkip |= 1 << l; }
                }
                _shellAll = UnityEngine.Object.FindObjectsByType<MeshRenderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
                if (_shellJudged.Count > 2 * _shellAll.Length + 1000)   // renderers destroyed with their scene: start afresh
                    _shellJudged.Clear();
                _shellBuild.Clear();
                _shellAt = 0;
                _shellSliceMax = 0f;
            }
            int end = Mathf.Min(_shellAll.Length, _shellAt + ShellListPerFrame);
            for (; _shellAt < end; _shellAt++)
            {
                var r = _shellAll[_shellAt];
                if (!r) continue;
                if (!_shellJudged.TryGetValue(r, out bool ok))
                {
                    ok = false;
                    if ((_shellSkip & (1 << r.gameObject.layer)) == 0)
                    {
                        var mf = r.GetComponent<MeshFilter>();
                        if (mf && mf.sharedMesh)
                            foreach (var m in r.sharedMaterials) if (m && m.renderQueue < 2450) { ok = true; break; }
                    }
                    _shellJudged[r] = ok;
                }
                if (ok && r.enabled) _shellBuild.Add(r);
            }
            _shellSliceMax = Mathf.Max(_shellSliceMax, (float)sw.Elapsed.TotalMilliseconds);
            if (_shellAt >= _shellAll.Length)
            {
                _shellCands.Clear();
                _shellCands.AddRange(_shellBuild);
                _shellAll = null;
                _shellAt = -1;
                _shellListed = Time.unscaledTime;
                ShellListMs = _shellSliceMax;
            }
        }

        /// <summary>The shells for this camera at AfterGBuffer: the nearest visible opaque renderers in reach, drawn through
        /// SnowShell.shader into the G-buffer.</summary>
        private void RecordShells(Camera cam, View v, float cover)
        {
            int q = Mathf.Clamp((int)_quality.Value, 0, ShellReach.Length - 1);
            float reach = ShellReach[q];
            int max = ShellMax[q];
            if (v.ShellCb == null)
            {
                v.ShellCb = new CommandBuffer { name = "GraphicsOverhaul snow buildup" };
                PassOrder.Place(cam, CameraEvent.AfterGBuffer, v.ShellCb, PassOrder.Rank.SnowShells);
            }
            var cb = v.ShellCb;
            cb.Clear();
            ShellsDrawn = 0;
            // The road map, before anything reads it (this buffer runs first, at AfterGBuffer).
            if (_mat) DrawRoads(cb, v);
            RoadGlobals(cb, v);
            if (!_sky.SnowShellShader || reach <= 0f || max <= 0 || cover < 0.02f) return;
            if (!_shellMat) _shellMat = new Material(_sky.SnowShellShader) { hideFlags = HideFlags.HideAndDontSave, name = "GraphicsOverhaul snow buildup" };
            if (_shellAt >= 0 || Time.unscaledTime - _shellListed > ShellListEvery) ListShells();   // a listing under way goes on
            if (_precip == null || !_precip.MapOf(cam, out var map, out var mbox)) return;   // no map, no shells: nothing would know the roofs

            var pos = cam.transform.position;
            GeometryUtility.CalculateFrustumPlanes(cam, _planes);
            _shellNear.Clear();
            float r2 = reach * reach;
            foreach (var r in _shellCands)
            {
                if (!r || !r.isVisible) continue;
                var b = r.bounds;
                float d = b.SqrDistance(pos);
                if (d > r2 || !GeometryUtility.TestPlanesAABB(_planes, b)) continue;
                _shellNear.Add((d, r));
            }
            if (_shellNear.Count > max) _shellNear.Sort((x, y) => x.D.CompareTo(y.D));

            // With the ground's memory the cover is per corner (SnowShell.shader), the snowy place's base under it.
            cb.SetGlobalVector(IdShell, new Vector4(ShellDepth, _accOn ? 1f : cover, reach, ShellLip));
            cb.SetGlobalVector(IdShellAcc, new Vector4(_accOn ? 1f : 0f, _accBase, 0f, 0f));
            var look = Look;
            cb.SetGlobalVector(IdShellLook, new Vector4(look.r, look.g, look.b, LookSmooth));
            GameSnowGlobals(cb);
            var sh = RenderSettings.ambientProbe;
            for (int c = 0; c < 3; c++)
            {
                cb.SetGlobalVector(IdSH[c], new Vector4(sh[c, 3], sh[c, 1], sh[c, 2], sh[c, 0] - sh[c, 6]));
                cb.SetGlobalVector(IdSH[3 + c], new Vector4(sh[c, 4], sh[c, 5], sh[c, 6] * 3f, sh[c, 7]));
            }
            cb.SetGlobalVector(IdSH[6], new Vector4(sh[0, 8], sh[1, 8], sh[2, 8], 1f));
            cb.SetRenderTarget(ShellTargets, BuiltinRenderTextureType.CameraTarget);
            int n = Mathf.Min(max, _shellNear.Count);
            for (int i = 0; i < n; i++)
            {
                var r = _shellNear[i].R;
                var mats = r.sharedMaterials;
                int subs = r.GetComponent<MeshFilter>().sharedMesh.subMeshCount;
                for (int s = 0; s < mats.Length && s < subs; s++)
                    if (mats[s] && mats[s].renderQueue < 2450) cb.DrawRenderer(r, _shellMat, s, 0);
            }
            ShellsDrawn = n;
        }

        private static readonly RenderTargetIdentifier[] ShellTargets =
        {
            BuiltinRenderTextureType.GBuffer0, BuiltinRenderTextureType.GBuffer1, BuiltinRenderTextureType.GBuffer2, BuiltinRenderTextureType.CameraTarget,
        };

        private static RenderTexture Rt(int w, int h, RenderTextureFormat f, string name)
        {
            var rt = new RenderTexture(w, h, 0, f, RenderTextureReadWrite.Linear) { name = name, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
            rt.Create();
            return rt;
        }

        // One level of the track map: re-centred when the camera's snapped place moves (the old map copied across; a fine level
        // takes what the old one didn't hold from the coarse one), then this frame's stamps, then the refill while it snows.
        // Returns its box (xy low corner, z side, w texel).
        private Vector4 UpdateTracks(CommandBuffer cb, ref RenderTexture map, ref RenderTexture old, ref Vector2 center0, ref bool ready, float size,
                                     float texel, float snap, Vector3 pos, float fall, float dt, RenderTexture coarse, Vector4 coarseBox)
        {
            var center = new Vector2(Mathf.Round(pos.x / snap) * snap, Mathf.Round(pos.z / snap) * snap);
            var box = new Vector4(center.x - 0.5f * size, center.y - 0.5f * size, size, texel);
            if (!ready || center != center0)
            {
                var oldBox = ready ? new Vector4(center0.x - 0.5f * size, center0.y - 0.5f * size, size, texel) : new Vector4(0f, 0f, -1f, 0f);
                (map, old) = (old, map);
                cb.SetGlobalVector(IdTrackBox, box);
                cb.SetRenderTarget(map);
                if (ready || coarse)
                {
                    cb.SetGlobalTexture(IdOld, old);
                    cb.SetGlobalVector(IdOldBox, oldBox);
                    if (coarse) { cb.SetGlobalTexture(IdCoarse, coarse); cb.SetGlobalVector(IdCoarseBox, coarseBox); }
                    cb.DrawProcedural(Matrix4x4.identity, _mat, coarse ? 13 : 8, MeshTopology.Triangles, 3);
                }
                else cb.ClearRenderTarget(false, true, Color.clear);
                center0 = center;
                ready = true;
            }
            cb.SetGlobalVector(IdTrackBox, box);
            cb.SetRenderTarget(map);
            for (int i = 0; i < _stampA.Count; i += 64)
            {
                int n = Mathf.Min(64, _stampA.Count - i);
                for (int k = 0; k < 64; k++)
                {
                    _arrA[k] = k < n ? _stampA[i + k] : new Vector4(0, -1e4f, 0, 0.01f);
                    _arrB[k] = k < n ? _stampB[i + k] : new Vector4(0, -1e4f, 0, 0f);
                }
                cb.SetGlobalVectorArray(IdStampA, _arrA);
                cb.SetGlobalVectorArray(IdStampB, _arrB);
                cb.DrawProcedural(Matrix4x4.identity, _mat, 6, MeshTopology.Triangles, n * 6);
            }
            if (fall > 0.02f && dt > 0f)
            {
                cb.SetGlobalFloat(IdRefill, Mathf.Clamp01(1f - dt * fall / FillSeconds));
                cb.DrawProcedural(Matrix4x4.identity, _mat, 7, MeshTopology.Triangles, 3);
            }
            return box;
        }

        private void Record(Camera cam, View v, float cover, float fall, float dt)
        {
            if (!_mat) _mat = new Material(_sky.SnowShader) { hideFlags = HideFlags.HideAndDontSave, name = "GraphicsOverhaul fresh snow" };
            int w = cam.pixelWidth, h = cam.pixelHeight;
            if (!v.MaskA || v.MaskA.width != w || v.MaskA.height != h)
            {
                if (v.MaskA) { v.MaskA.Release(); UnityEngine.Object.Destroy(v.MaskA); }
                if (v.MaskB) { v.MaskB.Release(); UnityEngine.Object.Destroy(v.MaskB); }
                v.MaskA = Rt(w, h, RenderTextureFormat.ARGB32, "GraphicsOverhaul snow mask A");
                v.MaskB = Rt(w, h, RenderTextureFormat.ARGB32, "GraphicsOverhaul snow mask B");
            }
            int res = Mathf.ClosestPowerOfTwo(Mathf.RoundToInt(TrackSize / TrackTexel));
            float size = res * TrackTexel;
            if (!v.Tracks || v.Tracks.width != res)
            {
                if (v.Tracks) { v.Tracks.Release(); UnityEngine.Object.Destroy(v.Tracks); }
                if (v.TracksOld) { v.TracksOld.Release(); UnityEngine.Object.Destroy(v.TracksOld); }
                v.Tracks = Rt(res, res, RenderTextureFormat.ARGBFloat, "GraphicsOverhaul snow tracks");
                v.TracksOld = Rt(res, res, RenderTextureFormat.ARGBFloat, "GraphicsOverhaul snow tracks (old)");
                v.Tracks.filterMode = FilterMode.Bilinear;
                v.TracksOld.filterMode = FilterMode.Bilinear;
                v.TracksReady = false;
            }
            int fineRes = TrackFineSize > 0f && TrackFineTexel > 0f ? Mathf.ClosestPowerOfTwo(Mathf.RoundToInt(TrackFineSize / TrackFineTexel)) : 0;
            if (fineRes > 0 && (!v.Fine || v.Fine.width != fineRes))
            {
                if (v.Fine) { v.Fine.Release(); UnityEngine.Object.Destroy(v.Fine); }
                if (v.FineOld) { v.FineOld.Release(); UnityEngine.Object.Destroy(v.FineOld); }
                v.Fine = Rt(fineRes, fineRes, RenderTextureFormat.ARGBFloat, "GraphicsOverhaul snow tracks (fine)");
                v.FineOld = Rt(fineRes, fineRes, RenderTextureFormat.ARGBFloat, "GraphicsOverhaul snow tracks (fine, old)");
                v.Fine.filterMode = FilterMode.Bilinear;
                v.FineOld.filterMode = FilterMode.Bilinear;
                v.FineReady = false;
            }
            if (v.Cb == null)
            {
                v.Cb = new CommandBuffer { name = "GraphicsOverhaul fresh snow" };
                PassOrder.Place(cam, CameraEvent.BeforeReflections, v.Cb, PassOrder.Rank.FreshSnow);
            }
            var cb = v.Cb;
            cb.Clear();
            var pos = cam.transform.position;

            // The track map, coarse then fine (the fine level filled from the coarse where it didn't hold the place before).
            var box = UpdateTracks(cb, ref v.Tracks, ref v.TracksOld, ref v.Center, ref v.TracksReady, size, TrackTexel, TrackSnap, pos, fall, dt, null, default);
            var fineBox = Vector4.zero;
            if (fineRes > 0)
                fineBox = UpdateTracks(cb, ref v.Fine, ref v.FineOld, ref v.FineCenter, ref v.FineReady, fineRes * TrackFineTexel, TrackFineTexel, TrackFineSnap,
                                       pos, fall, dt, v.Tracks, box);
            cb.SetGlobalVector(IdTrackBox, box);
            cb.SetGlobalVector(IdTrackBoxF, fineBox);
            if (fineRes > 0) cb.SetGlobalTexture(IdTracksF, v.Fine);

            // The fillet map: from the field's tops round the camera, when it moves a snap and now and then.
            var filletBox = Vector4.zero;
            int filletRes = FilletHeight > 0f && FilletTexel > 0f ? Mathf.RoundToInt(FilletSize / FilletTexel) : 0;
            if (filletRes > 0)
            {
                if (!v.Fillet || v.Fillet.width != filletRes)
                {
                    if (v.Fillet) { v.Fillet.Release(); UnityEngine.Object.Destroy(v.Fillet); }
                    v.Fillet = Rt(filletRes, filletRes, RenderTextureFormat.ARGBFloat, "GraphicsOverhaul snow fillets");
                    v.Fillet.filterMode = FilterMode.Bilinear;
                    v.FilletAt = -100f;
                }
                float fs = filletRes * FilletTexel;
                var fc = new Vector2(Mathf.Round(pos.x / FilletSnap) * FilletSnap, Mathf.Round(pos.z / FilletSnap) * FilletSnap);
                filletBox = new Vector4(fc.x - 0.5f * fs, fc.y - 0.5f * fs, fs, FilletTexel);
                float now = Time.unscaledTime;
                if (fc != v.FilletCenter || now - v.FilletAt > FilletEvery || now < v.FilletAt)
                {
                    v.FilletCenter = fc;
                    v.FilletAt = now;
                    var wind = State != null ? State.WindAloft : Vector2.zero;
                    var wd = wind.sqrMagnitude > 0.25f ? wind.normalized : Vector2.zero;
                    v.FilletWind = wd;
                    cb.SetGlobalVector(IdFilletBox, filletBox);
                    cb.SetGlobalVector(IdFilletPar, new Vector4(FilletStep, FilletReach, wd.x, wd.y));
                    cb.SetGlobalVector(IdTrackLook, new Vector4(PackedSmooth, RimShare, FilletHeight, FilletWindward));
                    cb.SetRenderTarget(v.Fillet);
                    cb.DrawProcedural(Matrix4x4.identity, _mat, 14, MeshTopology.Triangles, 3);
                }
                cb.SetGlobalTexture(IdFillet, v.Fillet);
            }
            cb.SetGlobalVector(IdFilletBox, filletBox);
            cb.SetGlobalVector(IdFilletPar, new Vector4(FilletStep, FilletReach, v.FilletWind.x, v.FilletWind.y));
            {
                // The camera is within half a snap of the box's middle on each axis, and the share fades over the box's last
                // 4.5 m: everything nearer than this is inside the box at full share.
                float fEnd = 0.5f * filletRes * FilletTexel - 0.5f * FilletSnap - 4.5f;
                cb.SetGlobalVector(IdFilletFade, new Vector4(Mathf.Max(0f, fEnd - FilletFade), Mathf.Max(0.01f, fEnd), 0f, 0f));
            }
            cb.SetGlobalVector(IdSnowish, new Vector4(SnowishLum.x, SnowishLum.y, SnowishBlue.x, SnowishBlue.y));
            RoadGlobals(cb, v);

            // The surface.
            var tr = cam.transform;
            var P = cam.projectionMatrix;
            cb.SetGlobalTexture(IdDepth, BuiltinRenderTextureType.ResolvedDepth);
            cb.SetGlobalTexture(IdG0, BuiltinRenderTextureType.GBuffer0);
            cb.SetGlobalTexture(IdG1, BuiltinRenderTextureType.GBuffer1);
            cb.SetGlobalTexture(IdG2, BuiltinRenderTextureType.GBuffer2);
            cb.SetGlobalTexture(IdTracks, v.Tracks);
            // where the sky reaches: the occlusion feature binds this camera's map for Occlusion.cginc
            cb.SetGlobalVector(IdCam, new Vector4(pos.x, pos.y, pos.z, SystemInfo.usesReversedZBuffer ? 1f : 0f));
            var r = tr.right; var u = tr.up; var f = tr.forward;
            cb.SetGlobalVector(IdRight, new Vector4(r.x, r.y, r.z, 1f / P.m00));
            cb.SetGlobalVector(IdUp, new Vector4(u.x, u.y, u.z, 1f / P.m11));
            cb.SetGlobalVector(IdFwd, new Vector4(f.x, f.y, f.z, 0f));
            cb.SetGlobalVector(IdClip, new Vector4(cam.nearClipPlane, cam.farClipPlane, w, h));
            cb.SetGlobalFloat(IdRow0, Row0Up);
            cb.SetGlobalVector(IdLevel, new Vector4(cover, BumpStrength, GrooveStrength, PackedFactor));
            cb.SetGlobalVector(IdTrackLook, new Vector4(PackedSmooth, RimShare, FilletHeight, FilletWindward));
            cb.SetGlobalVector(IdAcc, new Vector4(_accOn ? 1f : 0f, 0f, 0f, 0f));
            var look = Look;
            cb.SetGlobalVector(IdLook, new Vector4(look.r, look.g, look.b, LookSmooth));
            GameSnowGlobals(cb);
            cb.SetGlobalVector(IdFx, new Vector4(DetailStrength, GlintShare, GlintSmooth, HollowBlue));
            // The glints face the game's own sun light, the one that draws them.
            var sun = ModTime.Sun;
            var toSun = sun ? -sun.transform.forward : Vector3.down;
            bool sunUp = sun && sun.isActiveAndEnabled && sun.intensity > 0f && toSun.y > 0f;
            cb.SetGlobalVector(IdSun, new Vector4(toSun.x, toSun.y, toSun.z, sunUp ? 1f : 0f));
            cb.SetGlobalVector(IdSwitch, Switch);
            var sh = RenderSettings.ambientProbe;
            for (int c = 0; c < 3; c++)
            {
                cb.SetGlobalVector(IdSH[c], new Vector4(sh[c, 3], sh[c, 1], sh[c, 2], sh[c, 0] - sh[c, 6]));
                cb.SetGlobalVector(IdSH[3 + c], new Vector4(sh[c, 4], sh[c, 5], sh[c, 6] * 3f, sh[c, 7]));
            }
            cb.SetGlobalVector(IdSH[6], new Vector4(sh[0, 8], sh[1, 8], sh[2, 8], 1f));
            cb.SetRenderTarget(v.MaskA);
            cb.DrawProcedural(Matrix4x4.identity, _mat, 0, MeshTopology.Triangles, 3);
            cb.SetRenderTarget(v.MaskB);
            cb.DrawProcedural(Matrix4x4.identity, _mat, 1, MeshTopology.Triangles, 3);
            if (cam == DebugCam && DebugBlock > 0)
            {
                // The self-test's reads, from the G-buffer as the masks saw it (before passes 3 to 5 replace it).
                int dw = (w + DebugBlock - 1) / DebugBlock, dh = (h + DebugBlock - 1) / DebugBlock;
                if (!DebugA || DebugA.width != dw || DebugA.height != dh)
                {
                    if (DebugA) { DebugA.Release(); UnityEngine.Object.Destroy(DebugA); }
                    if (DebugB) { DebugB.Release(); UnityEngine.Object.Destroy(DebugB); }
                    if (DebugC) { DebugC.Release(); UnityEngine.Object.Destroy(DebugC); }
                    if (DebugD) { DebugD.Release(); UnityEngine.Object.Destroy(DebugD); }
                    DebugA = Rt(dw, dh, RenderTextureFormat.ARGBHalf, "GraphicsOverhaul snow debug A");
                    DebugB = Rt(dw, dh, RenderTextureFormat.ARGBFloat, "GraphicsOverhaul snow debug B");
                    DebugC = Rt(dw, dh, RenderTextureFormat.ARGBHalf, "GraphicsOverhaul snow debug C");
                    DebugD = Rt(dw, dh, RenderTextureFormat.ARGBHalf, "GraphicsOverhaul snow debug D");
                }
                cb.SetGlobalVector(IdDebug, new Vector4(DebugBlock, 0f, 0f, 0f));
                cb.SetRenderTarget(DebugA);
                cb.DrawProcedural(Matrix4x4.identity, _mat, 9, MeshTopology.Triangles, 3);
                cb.SetRenderTarget(DebugB);
                cb.DrawProcedural(Matrix4x4.identity, _mat, 10, MeshTopology.Triangles, 3);
                cb.SetRenderTarget(DebugC);
                cb.DrawProcedural(Matrix4x4.identity, _mat, 11, MeshTopology.Triangles, 3);
                cb.SetRenderTarget(DebugD);
                cb.DrawProcedural(Matrix4x4.identity, _mat, 12, MeshTopology.Triangles, 3);
            }
            cb.SetGlobalTexture(IdMaskA, v.MaskA);
            cb.SetGlobalTexture(IdMaskB, v.MaskB);
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            cb.DrawProcedural(Matrix4x4.identity, _mat, 2, MeshTopology.Triangles, 3);
            cb.SetRenderTarget(BuiltinRenderTextureType.GBuffer0);
            cb.DrawProcedural(Matrix4x4.identity, _mat, 3, MeshTopology.Triangles, 3);
            cb.SetRenderTarget(BuiltinRenderTextureType.GBuffer1);
            cb.DrawProcedural(Matrix4x4.identity, _mat, 4, MeshTopology.Triangles, 3);
            cb.SetRenderTarget(BuiltinRenderTextureType.GBuffer2);
            cb.DrawProcedural(Matrix4x4.identity, _mat, 5, MeshTopology.Triangles, 3);
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
        }

        private static void Free(View v)
        {
            v.Cb?.Release();
            v.ShellCb?.Release();
            foreach (var rt in new[] { v.MaskA, v.MaskB, v.Tracks, v.TracksOld, v.Fine, v.FineOld, v.Fillet, v.Road })
                if (rt) { rt.Release(); UnityEngine.Object.Destroy(rt); }
        }

        public void Dispose()
        {
            _before?.Dispose();
            _precip?.KeepMaps.Remove(_keep);
            foreach (var kv in _views)
            {
                PassOrder.Remove(kv.Key, CameraEvent.BeforeReflections, kv.Value.Cb);
                PassOrder.Remove(kv.Key, CameraEvent.AfterGBuffer, kv.Value.ShellCb);
                Free(kv.Value);
            }
            _views.Clear();
            if (_mat) UnityEngine.Object.Destroy(_mat);
            if (_shellMat) UnityEngine.Object.Destroy(_shellMat);
            if (_gameRt) { _gameRt.Release(); UnityEngine.Object.Destroy(_gameRt); }
        }
    }
}
