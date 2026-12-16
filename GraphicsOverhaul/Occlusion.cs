// Graphics Overhaul: where the sky reaches, as one feature every weather effect reads (weather-design.md 3.1, step W1).
//
// Square tiles of the highest surface, anchored to the world and shared by every camera, in one atlas:
//  - fine: FineTile m at 0.25 m a texel, within FineRadius of each camera that needs them;
//  - coarse: CoarseTile m at 2 m a texel, within CoarseRadius (the far drop boxes, the far wet ground).
// Each tile: the opaque meshes from above (leaves cut out by their own texture), the Water layer, then every loaded terrain
// stamped from its own heightmap (the game draws its terrains instanced). Bodies (anything with a rigidbody under 30 m, parked
// or driving) and characters are left out of it.
// The game is CPU-bound, so the main thread's time is what this costs. A camera's render culls the whole scene whatever it
// draws: about 1 ms on 1.2 for a few metres of ground, so a tile cut into 64 camera renders cost 120 ms in all and came in
// over 25 s (run fieldcost-a). So a tile is drawn renderer by renderer from a command buffer, no camera: the renderers are
// listed once by place (FieldIndex.cs), a frame draws the next ones over its tile into the layer's stage while the update stays
// within FrameBudgetMs, and the tile goes into its slot (copied in, the kinds filled) when its last renderer is in. A redraw
// shows only when whole.
// The order: the tile a camera stands in, then the missing tiles by distance (halved in view, halved again ahead in the
// direction of travel), fine and coarse in turn, then the tiles a load marked, then the age refresh (the game switches chunk
// objects on over seconds after load, and doors and props change). All but a camera's own tile draw from a time bucket
// (RateMs a frame), the age refresh from a slower one, so the field's mean stays low while flying (a new tile more than half
// drawn when a camera's own tile turns up finishes first, off the bucket). Turning the camera redraws nothing.
// Per camera, a dynamic layer redrawn every frame: every body near it as its oriented box from above (top and bottom; the
// moving ones again apart), placed from a job that reads every body's transform off the main thread. Drops stop on car roofs;
// the surface passes leave a moving body's own pixels alone; a car driving through leaves the ground under it as it was.
// The readers: Shaders/Occlusion.cginc in the shaders (globals bound per camera before it renders), MapOf and HeightOf here.
// The GI's sky visibility (SkyVisibility.cs) keeps only the coarse tiles round a camera (KeepCoarse) and computes its own
// product from each coarse tile as it's drawn (CoarseTileDrawn, CoarseSlot); the readers above stay off for such a camera.
// The lamp guard (LampShadows.cs) asks only for the fine tiles round the point lights near a camera (KeepNear): those, the
// camera's own fine tile and the coarse tiles, no dynamic layer.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace GraphicsOverhaul
{
    internal sealed class OcclusionFeature : IDisposable
    {
        private readonly ManualLogSource _log;
        private readonly SkyFeature _sky;
        private readonly ConfigEntry<PrecipQuality> _quality;

        // ---- the tiles
        public float FineTile = 32f, CoarseTile = 256f;
        public const int TileTexels = 128, AtlasTiles = 16, IndexSide = 64;
        /// <summary>Per level (Low to Ultra): how far round each camera the fine tiles reach (m).</summary>
        public float[] FineRadius = { 32f, 48f, 64f, 64f };
        public float CoarseRadius = 512f;
        /// <summary>A drawn tile in range is due for a redraw once it's this old (s), oldest first.</summary>
        public float RefreshFine = 8f, RefreshCoarse = 60f;
        /// <summary>The level-of-detail bias a tile's scale is read with (an LOD group's screen height: its size / the tile's
        /// side x this), as the tile camera's was: small LOD groups drop out of the coarse tiles.</summary>
        public float TileLodBias = 4f;

        // ---- the main thread's budget
        /// <summary>The most the update may spend in a frame (ms): a tile's slice stops drawing when the next renderer's
        /// estimate would pass it. A camera's own tile gets MinSliceMs a frame whatever the rest took.</summary>
        public float FrameBudgetMs = 0.6f, MinSliceMs = 0.15f;
        /// <summary>Frames a tile may wait with its bucket full but the budget spent before it, before it gets MinSliceMs anyway.</summary>
        public int StarveFrames = 20;
        /// <summary>What a bucket must hold before its work starts in a frame with nothing drawn yet (ms).</summary>
        public float MinBatchMs = 0.4f;
        /// <summary>Tiles finished in a frame, at most.</summary>
        public int MaxTilesPerFrame = 2;
        /// <summary>Draws in a frame's buffer, at most: its run varies by the renderers (0.8 to 17 us a draw on 1.2, fieldcost-e),
        /// and a run past its estimate made the frames over 1.2 ms.</summary>
        public int MaxDrawsPerFrame = 160;
        /// <summary>Slices in a frame's buffer, at most: each sets its tile's targets, and flying made 19 in a frame and a 1.5 ms
        /// run (fieldcost-sync: the empty run before it took 0.01 ms, so it's the slices' own work, not a sync).</summary>
        public int MaxSlicesPerFrame = 4;
        // The self-test's: an empty buffer run just before the frame's, timed apart (field-cost: the run's worst frames, 1.6 to
        // 2 ms against 0.08 mean, came with few draws and no new meshes; if the empty one takes the spikes, they're the render
        // thread's sync landing there, not the field's work).
        public bool ProbeSync = false;
        private CommandBuffer _syncCb;
        // The self-test's: a frame whose run passes SpikeMs logs what it drew (each renderer's mesh, its vertex layout and whether
        // the field had met that mesh or layout before), to find what the run's worst frames have in common (fieldcost-cap: up to
        // 2.95 ms with 2 slices, so not their number).
        public bool SpikeLog = false;
        public float SpikeMs = 1f;
        private readonly List<(Renderer R, Mesh M, int D, bool NewMesh, bool NewLayout)> _frameDrawn = new List<(Renderer, Mesh, int, bool, bool)>();
        private readonly HashSet<int> _metMeshes = new HashSet<int>();
        private readonly HashSet<string> _metLayouts = new HashSet<string>();
        private int _spikesLogged;
        /// <summary>The average time a frame (ms) the tiles other than a camera's own may take: missing and load-marked tiles from
        /// a bucket filled by RateMs a frame (up to BurstMs), the age refresh from one filled by RefreshRateMs (up to RefreshBurstMs).</summary>
        public float RateMs = 0.3f, BurstMs = 4f, RefreshRateMs = 0.08f, RefreshBurstMs = 1f;
        /// <summary>The renderers' listing's share of a frame (ms), and more while the first listing is under way and no tile can
        /// be drawn whole yet (FirstListMs).</summary>
        public float ListRendMs = 0.1f, FirstListMs = 0.7f;
        /// <summary>When the scene's weather volumes are listed again (s): 2.5 s and 7.5 s after a scene or chunk loads or
        /// unloads (just before its tiles are drawn again, the game switching its objects on over seconds), at most every
        /// WxListEvery; else every WxListIdle.</summary>
        public float WxListIdle = 30f;

        // ---- bodies
        /// <summary>Leave bodies out of the static top (they go in the dynamic layer). False: they're drawn in, the old way.</summary>
        public bool MapSkipMovers = true;
        public float BodyMaxSize = 30f, BodyMinSize = 0.3f, MoverSpeed = 0.5f, MovingHold = 1f, MoverListEvery = 3f;
        public float DynSide = 64f;
        /// <summary>Bodies farther than NearMargin past every dynamic layer are looked at one frame in FarEvery (a body would need
        /// over 90 m/s to cross it unseen at 30 frames a second). At 45 m the village's near set was 379 bodies, 0.33 ms a frame
        /// (fieldcost-d).</summary>
        public float NearMargin = 25f;
        public int FarEvery = 8;
        /// <summary>A near body that hasn't moved for StillAfter seconds is looked at one frame in StillEvery, its last answer kept
        /// between (a parked car that starts off is seen within StillEvery - 1 frames). Most bodies by a road are parked: the near
        /// set's loop cost 0.21 ms a frame over 269 bodies at the village, every one read every frame (fieldcost-main-1.2).</summary>
        public float StillAfter = 1f;
        public int StillEvery = 4;
        /// <summary>The body listing's share of a frame (ms): it walks the scene's rigidbodies a slice at a time.</summary>
        public float ListBudgetMs = 0.2f;
        /// <summary>The self-test's: the body renderers the last tile left out.</summary>
        public int MapSkipped { get; private set; }
        /// <summary>The self-test's: tiles drawn since load, fine and coarse, and the bodies in the last dynamic layer.</summary>
        public int FineDrawn { get; private set; }
        public int CoarseDrawn { get; private set; }
        /// <summary>Tiles drawn because they were missing (came into range), not refreshed for their age.</summary>
        public int NewDrawn { get; private set; }
        public int DynBodies { get; private set; }
        /// <summary>The self-test's: every kept camera has the whole field, whoever asks; and the last update's main-thread time (ms).</summary>
        public bool ForceKeep = false;
        public double LastUpdateMs { get; private set; }
        /// <summary>The self-test's: the slices drawn (a tile's renderers drawn in a go) and the tiles finished in the last update;
        /// the tiles in range not drawn yet.</summary>
        public int LastPieces { get; private set; }
        public int LastTiles { get; private set; }
        public int MissingFine { get; private set; }
        public int MissingCoarse { get; private set; }
        /// <summary>The self-test's: the fine and coarse tiles in range of the kept cameras (drawn or not) at the last update.</summary>
        public int WantedFine { get; private set; }
        public int WantedCoarse { get; private set; }
        private readonly Stopwatch _watch = new Stopwatch();

        /// <summary>Who needs a camera's whole field kept current (the drops while something falls, the wetness while it dries,
        /// the snow while it lies, the ground's memory); any of them asking is enough.</summary>
        public readonly List<Func<Camera, bool>> KeepMaps = new List<Func<Camera, bool>>();
        /// <summary>Who needs the fine tiles only round some points (the lamp guard): each adds discs (x, z, radius) for a
        /// camera. Such a camera gets those fine tiles, its own, the coarse tiles and no dynamic layer, unless KeepMaps keeps it;
        /// MapOf answers for it once its own tile is drawn.</summary>
        public readonly List<Action<Camera, List<Vector3>>> KeepNear = new List<Action<Camera, List<Vector3>>>();
        /// <summary>Who needs only the coarse tiles round a camera (the GI's sky visibility): they're drawn and refreshed as for
        /// the others, with no fine tiles and no dynamic layer, and the readers stay off for that camera unless KeepMaps keeps it.</summary>
        public readonly List<Func<Camera, bool>> KeepCoarse = new List<Func<Camera, bool>>();
        /// <summary>Who draws from the renderers' index themselves (the lamp cubes, LampCubes.cs): any of them asking keeps it
        /// listing when no camera keeps a map.</summary>
        public readonly List<Func<bool>> KeepIndex = new List<Func<bool>>();
        /// <summary>The renderers the field draws from, by place (for KeepIndex's askers; walk slot 2 is theirs).</summary>
        internal FieldIndex Renderers => _rends;
        /// <summary>After a coarse tile (tile x, z) is drawn into its slot, outside any camera's render; the flag is set when the
        /// tile is new to its slot or a load marked it, clear for the age refresh (likely the same as before).</summary>
        public event Action<int, int, bool> CoarseTileDrawn;

        /// <summary>The atlas (R the top + 20000, 0 nothing drawn), for products computed from it.</summary>
        internal RenderTexture Atlas => _atlas;

        /// <summary>Where a drawn coarse tile sits in the atlas (its slot's column and row).</summary>
        internal bool CoarseSlot(int x, int z, out int sx, out int sy)
        {
            sx = sy = -1;
            if (!_where.TryGetValue(new Key { Layer = 1, X = x, Z = z }, out int si)) return false;
            sx = si % AtlasTiles; sy = si / AtlasTiles;
            return true;
        }

        /// <summary>The self-test's: every drawn coarse tile is due for a redraw now (as after a load).</summary>
        public void RedrawCoarse()
        {
            foreach (var s in _slots) if (s.Used && s.Key.Layer == 1) s.DrawnAt = -1e6f;
        }

        /// <summary>What falls at a point (the plugin sets it to the weather state's rule): the shaders' GO_Kind, per camera
        /// until W1b records it per texel.</summary>
        public Func<Vector3, Precip> KindAt;

        // ---- what falls where: the game's weather volumes as boxes for the shaders (Occlusion.cginc GO_FallAt)
        public float WxListEvery = 2f, SleetBand = 20f, WxReach = 800f;
        public const int WxMax = 64;
        private struct WxBox { public Vector3 C, A0, A1, A2, H; public float Kind, Vol; }
        private readonly List<WxBox> _wx = new List<WxBox>();
        private float _wxAt = -100f;
        private readonly List<float> _wxDue = new List<float> { 0f };   // when a load wants the volumes listed again
        private readonly Vector4[] _wxArr = new Vector4[WxMax * 4];
        private readonly float[] _wxDist = new float[WxMax];
        private readonly int[] _wxPick = new int[WxMax];
        private Comparer<int> _byVolume;
        private readonly UnityEngine.Events.UnityAction<Scene, LoadSceneMode> _onSceneLoaded;
        private readonly UnityEngine.Events.UnityAction<Scene> _onSceneUnloaded;
        /// <summary>The self-test's: the weather volumes found and their colliders' kinds ("BoxCollider 12, MeshCollider 1").</summary>
        public int WxBoxes => _wx.Count;
        public string WxTypes { get; private set; } = "";

        private struct Key : IEquatable<Key>
        {
            public int Layer, X, Z;
            public bool Equals(Key o) => Layer == o.Layer && X == o.X && Z == o.Z;
            public override bool Equals(object o) => o is Key k && Equals(k);
            public override int GetHashCode() => (Layer * 73856093) ^ (X * 19349663) ^ (Z * 83492791);
        }
        private sealed class Slot
        {
            public Key Key;
            public bool Used;
            public bool Reserved;   // a new tile is being drawn into it, piece by piece (not shown yet)
            public float DrawnAt, WantedAt;
        }
        private readonly Slot[] _slots = new Slot[AtlasTiles * AtlasTiles];
        private readonly Dictionary<Key, int> _where = new Dictionary<Key, int>();
        private RenderTexture _atlas, _kinds;
        private Texture2D _index;
        private Color[] _indexPx;
        private bool _indexDirty;
        /// <summary>The tiles in range not drawn yet, with their order (lower first; a camera's own tile -1).</summary>
        private readonly List<(Key Key, float Score)> _missing = new List<(Key, float)>();

        // ---- a tile being drawn, renderer by renderer into its layer's stage: at most one a layer
        private sealed class Job
        {
            public Key Key;
            public int Slot;
            public int Class;           // 0 a camera's own tile, 1 missing, 2 marked by a load, 3 the age refresh
            public bool New;            // into a reserved slot, shown when done; else over the tile in place, when done
            public bool Urgent;         // a camera's own tile waits behind it: it runs off the buckets
            public float WantedAt;      // when its tile was last wanted (a light flickering in and out doesn't restart it)
            public bool Fresh, Dirtied, Unlisted, Partial, Started;
            public int Skipped, Draws, Slices, Mask;
            public readonly FieldIndex.Walk Walk = new FieldIndex.Walk();
        }
        private readonly Job[] _job = new Job[2];
        private float _tokNew, _tokRefresh;
        // The main thread's time a drawn sub-mesh costs when the buffer runs (us), from the slices so far; the recording is timed
        // as it goes. Up quickly, down slowly.
        private float _runUs = 4f, _runFixedMs = 0.06f, _finishMs = 0.1f;
        private int _frameDraws, _dynViews;
        private float _bodiesMs;   // the bodies' tracking and dynamic layers after the tiles (ms), kept back from the tiles' budget
        private readonly FieldIndex _rends = new FieldIndex();
        private readonly RenderTexture[] _stage = new RenderTexture[2];
        // Per source material: -1 not drawn, 0 the plain pass, k > 0 cut out with _cut[k] (its texture and threshold).
        private readonly Dictionary<Material, int> _matKind = new Dictionary<Material, int>();
        private readonly List<Material> _cut = new List<Material> { null };
        private readonly List<Material> _matTmp = new List<Material>();
        private readonly HashSet<Renderer> _bodyR = new HashSet<Renderer>();   // the listed bodies' renderers: left out
        private readonly List<Rect> _addedTmp = new List<Rect>();
        private int _starved;   // frames a job waited with its bucket full and the budget spent before it

        private enum Mode { None, Coarse, Near, Full }
        private sealed class View
        {
            public bool Kept;
            public bool CoarseOnly;   // kept for the coarse tiles alone (KeepCoarse)
            public Mode Mode;
            public readonly List<Vector3> Discs = new List<Vector3>();   // KeepNear's (x, z, radius)
            public Vector3 Pos;
            public Vector2 Fwd, Vel;   // the view's direction and the camera's velocity, on the ground (x, z)
            public float ViewCos = -2f, SeenAt = -1f;
            public Vector2 DynC;       // the dynamic layer's centre (snapped to its texels)
            public RenderTexture Dyn;
            public Vector4 DynBox;
            public bool DynReady;
            public float DynSum = float.NaN;   // what the layer was last drawn from (its box, its bodies' boxes), to skip a redraw
        }
        private readonly Dictionary<Camera, View> _views = new Dictionary<Camera, View>();
        private readonly List<Vector3> _discTmp = new List<Vector3>();

        private sealed class Body
        {
            public Rigidbody Rb;
            public Transform Tr;
            public Renderer[] Renderers;
            public Vector3 Center, Size;   // the box in the body's own space
            public Matrix4x4 Box;          // the unit cube to it
            public float Reach;            // how far its box reaches from its position (m)
            public bool HasBox;
            public Vector3 LastPos;        // where it was when last looked at, and when (the frames' summed delta time)
            public float LastAt;
            public float MovingUntil = -100f;
            public Matrix4x4 World;        // its box in the world when last looked at
            public bool InNear;            // in the near set (looked at every frame)
            public bool HasWorld;          // World read since it came near (asleep, it stays as it is)
            public float MovedAt = -100f;  // when it was last seen to move (the near set's still ones are looked at less often)
            public bool Inside;            // in a dynamic layer's reach when last looked at
            public int Serial;             // the listing it's in
        }
        private readonly List<Body> _nearSet = new List<Body>();
        private int _listSerial;
        private List<Body> _bodies = new List<Body>(), _bodiesNext = new List<Body>();
        private readonly Dictionary<Rigidbody, Body> _bodyOf = new Dictionary<Rigidbody, Body>();
        private readonly List<Body> _near = new List<Body>();
        private readonly List<Vector3> _dynBoxes = new List<Vector3>();   // per camera with a dynamic layer: its centre (x, z), reach
        private Rigidbody[] _listing;
        private int _listAt, _trackPhase;
        private bool _bodiesListed;
        private float _simNow;
        private float _bodiesAt = -100f;
        private int _charMask = -1;
        private int _waterLayer = -2;
        private Material _tools;
        private readonly Matrix4x4[] _parked = new Matrix4x4[1023], _moving = new Matrix4x4[1023];
        private ComputeBuffer _parkedBuf, _movingBuf;
        private readonly MaterialPropertyBlock _parkedMpb = new MaterialPropertyBlock(), _movingMpb = new MaterialPropertyBlock();
        private static readonly int IdBodies = Shader.PropertyToID("_GOOccBodies"), IdDynDraw = Shader.PropertyToID("_GOOccDynDraw");
        private readonly CommandBuffer _cb = new CommandBuffer { name = "GraphicsOverhaul occlusion" };
        private readonly MaterialPropertyBlock _mpb = new MaterialPropertyBlock();
        private bool _failed;
        private readonly ModCameraHook _bind;

        private static readonly int IdAtlas = Shader.PropertyToID("_GOOccAtlas"), IdIndex = Shader.PropertyToID("_GOOccIndex"),
            IdAtlasSize = Shader.PropertyToID("_GOOccAtlasSize"), IdLayer = Shader.PropertyToID("_GOOccLayer"),
            IdOn = Shader.PropertyToID("_GOOccOn"), IdDyn = Shader.PropertyToID("_GOOccDyn"), IdDynBox = Shader.PropertyToID("_GOOccDynBox"),
            IdKind = Shader.PropertyToID("_GOOccKind"), IdTerrainHeight = Shader.PropertyToID("_GOTerrainHeight"),
            IdTerrainPos = Shader.PropertyToID("_GOTerrainPos"), IdTerrainSize = Shader.PropertyToID("_GOTerrainSize"),
            IdTileBox = Shader.PropertyToID("_GOTileBox"), IdComposeBox = Shader.PropertyToID("_GOComposeBox"),
            IdWxBox = Shader.PropertyToID("_GOWxBox"), IdWxInfo = Shader.PropertyToID("_GOWxInfo");
        private const int PassStamp = 0, PassParked = 1, PassMoving = 2, PassCompose = 3, PassKinds = 4, PassMesh = 5, PassMeshCut = 6,
            PassClear = 7, PassCopy = 8;
        private static readonly int IdKindAtlas = Shader.PropertyToID("_GOOccKindAtlas"), IdKindSlot = Shader.PropertyToID("_GOKindSlot"),
            IdStage = Shader.PropertyToID("_GOFieldStage"), IdCutoff = Shader.PropertyToID("_Cutoff");

        public bool Failed => _failed;

        public OcclusionFeature(BaseUnityPlugin mod, ManualLogSource log, SkyFeature sky, ConfigEntry<PrecipQuality> quality)
        {
            _log = log;
            _sky = sky;
            _quality = quality;
            for (int i = 0; i < _slots.Length; i++) _slots[i] = new Slot();
            // Before every other pass records (they're all later than -20): the camera's field into the globals
            // Occlusion.cginc reads, so every shader that asks where the sky reaches gets this camera's answer.
            _bind = ModCameras.OnBeforeRender(mod, "occlusion", Bind, -20);
            // The weather volumes come and go with the scenes (the chunks), so they're listed again after a scene loads or unloads.
            // A scene's renderers are listed for the tiles too, and its weather volumes looked for, root by root.
            _onSceneLoaded = (s, m) => { WxSoon(); WxScene(s); _rends.SceneLoaded(s); };
            _onSceneUnloaded = s => WxSoon();
            SceneManager.sceneLoaded += _onSceneLoaded;
            SceneManager.sceneUnloaded += _onSceneUnloaded;
            _rends.LodBias = TileLodBias;
            _rends.FineSide = FineTile; _rends.CoarseSide = CoarseTile; _rends.CellSize = FineTile;
            // A new world: its renderers listed from scratch, every tile drawn again.
            _onWorld = k => OnWorld();
            ModWorld.Loaded += _onWorld;
        }
        private readonly Action<WorldKind> _onWorld;

        private void OnWorld()
        {
            _rends.Clear();
            _matKind.Clear();
            for (int i = 1; i < _cut.Count; i++) if (_cut[i]) UnityEngine.Object.Destroy(_cut[i]);
            _cut.RemoveRange(1, _cut.Count - 1);
            // Another world's tiles are no use here: all missing again (the readers wait for a camera's own tile).
            for (int l = 0; l < 2; l++) if (_job[l] != null) Abort(_job[l]);   // its walk was over the old world's renderers
            for (int i = 0; i < _slots.Length; i++) if (_slots[i] != null && _slots[i].Used) Forget(i);
            _indexDirty = true;
        }

        // ---------------------------------------------------------------- readers

        /// <summary>Whether a camera has the field now (its own fine tile drawn); map is the atlas, box (camera x, z, 0, 1).</summary>
        internal bool MapOf(Camera c, out Texture map, out Vector4 box)
        {
            map = null; box = Vector4.zero;
            if (!On(c)) return false;
            var p = c.transform.position;
            map = _atlas; box = new Vector4(p.x, p.z, 0f, 1f);
            return true;
        }

        private bool On(Camera c) =>
            !_failed && c && _atlas && _views.TryGetValue(c, out var v) && v.Kept && !v.CoarseOnly && Has(Fine(c.transform.position));

        private Key Fine(Vector3 p) => new Key { Layer = 0, X = Mathf.FloorToInt(p.x / FineTile), Z = Mathf.FloorToInt(p.z / FineTile) };
        private bool Has(Key k) => _where.ContainsKey(k);

        /// <summary>The self-test's: how the field is kept for a camera ("full", "near 12 discs", "coarse", "none").</summary>
        public string ModeOf(Camera c) =>
            c && _views.TryGetValue(c, out var v) && v.Kept
                ? v.Mode == Mode.Near ? $"near {v.Discs.Count} discs" : v.Mode.ToString().ToLowerInvariant()
                : "none";

        /// <summary>The self-test's: everyone asking for a camera's field now, by the type that asked ("SnowFeature full,
        /// LampShadows near 9 discs, SkyVisibility coarse"); every request is asked, not only the first that keeps.</summary>
        public string KeepersOf(Camera c)
        {
            if (!c) return "no camera";
            var parts = new List<string>();
            if (ForceKeep) parts.Add("ForceKeep full");
            foreach (var k in KeepMaps) if (k(c)) parts.Add($"{Asker(k)} full");
            foreach (var k in KeepNear)
            {
                _discTmp.Clear();
                k(c, _discTmp);
                if (_discTmp.Count > 0) parts.Add($"{Asker(k)} near {_discTmp.Count} discs");
            }
            foreach (var k in KeepCoarse) if (k(c)) parts.Add($"{Asker(k)} coarse");
            return parts.Count == 0 ? "nobody" : string.Join(", ", parts);
        }

        // The type a request came from (a lambda's closure is nested in it).
        private static string Asker(Delegate d)
        {
            var t = d.Method.DeclaringType;
            while (t != null && t.IsNested && t.Name.StartsWith("<")) t = t.DeclaringType;
            if (t == null && d.Target != null) t = d.Target.GetType();
            return t?.Name ?? "?";
        }

        private RenderTexture _compose;
        /// <summary>The self-test's: a camera's dynamic layer and its box.</summary>
        public (Vector4 Box, RenderTexture Map) DynOf(Camera c) =>
            c && _views.TryGetValue(c, out var v) && v.DynReady ? (v.DynBox, v.Dyn) : (Vector4.zero, null);

        /// <summary>The field round a camera as one plain map (the self-test's): a 128 m square at 0.25 m, R the top + 20000, G
        /// the meshes' top + 20000, 0 nothing; B the snow's share of what lies on the ground, A whether anything does; its box
        /// (x, z of the low corner, side, 1), zero when there's no field.</summary>
        public (Vector4 Box, RenderTexture Map) HeightOf(Camera c)
        {
            if (!On(c) || !_tools) return (Vector4.zero, null);
            if (!_compose)
            {
                _compose = new RenderTexture(512, 512, 0, RenderTextureFormat.ARGBFloat)
                { name = "GraphicsOverhaul occlusion view", filterMode = FilterMode.Point, hideFlags = HideFlags.HideAndDontSave };
                _compose.Create();
            }
            var p = c.transform.position;
            var box = new Vector4(Mathf.Round(p.x / 4f) * 4f - 64f, Mathf.Round(p.z / 4f) * 4f - 64f, 128f, 1f);
            BindWeather(p);
            _cb.Clear();
            Globals(_cb, c);
            _cb.SetGlobalVector(IdComposeBox, box);
            _cb.SetRenderTarget(_compose);
            _cb.DrawProcedural(Matrix4x4.identity, _tools, PassCompose, MeshTopology.Triangles, 3);
            Graphics.ExecuteCommandBuffer(_cb);
            _cb.Clear();
            return (box, _compose);
        }

        // ---- for the accumulation (Accumulation.cs, W3a): it keeps its state on the same slots, so it needs the atlas (above),
        // the kinds and the index, which tile each slot holds, and the bodies (parked ones pause it).
        public RenderTexture KindAtlas => _kinds;
        public Texture2D Index => _index;
        /// <summary>Slot i's tile (layer 0 fine, 1 coarse), when a camera last wanted it and when it was last drawn (both
        /// Time.unscaledTime); false while the slot is free (or a new tile is still being drawn into it).</summary>
        public bool SlotOf(int i, out int layer, out int x, out int z, out float wantedAt, out float drawnAt)
        {
            var s = _slots[i];
            layer = s.Key.Layer; x = s.Key.X; z = s.Key.Z; wantedAt = s.WantedAt; drawnAt = s.DrawnAt;
            return s.Used;
        }
        /// <summary>Every listed body that near accepts (by its rigidbody's position), with its box: a unit cube's matrix.</summary>
        public void BodyBoxes(List<(Rigidbody Rb, Matrix4x4 Box)> into, Func<Vector3, bool> near)
        {
            into.Clear();
            foreach (var b in _bodies)
                if (b.Rb && near(b.Rb.position)) into.Add((b.Rb, b.Tr.localToWorldMatrix * b.Box));
        }

        // ---- the camera's own cover: in an interior (the game's ambient areas), in a tunnel (its TunnelTrigger volumes, which
        // stop its own rain), or under something drawn straight overhead; eased over CoverSeconds. It drives the fog now (and
        // the sound and haze with W2b); the drops are culled per drop against the field.
        public float CoverSeconds = 1f, CoverReach = 120f;
        private sealed class Cover { public float Value, Raw, At = -1f; public bool Tunnel, Interior, Overhead; public GameplayCameraTunnel Tun; public bool Looked; }
        private readonly Dictionary<Camera, Cover> _cover = new Dictionary<Camera, Cover>();
        private readonly RaycastHit[] _coverHits = new RaycastHit[64];

        /// <summary>How covered the camera is, 0 open sky to 1 covered (eased).</summary>
        public float CoverOf(Camera c) => c && _cover.TryGetValue(c, out var v) ? v.Value : 0f;
        /// <summary>The self-test's: why (interior, tunnel, overhead).</summary>
        public (bool Interior, bool Tunnel, bool Overhead) CoverWhy(Camera c) =>
            c && _cover.TryGetValue(c, out var v) ? (v.Interior, v.Tunnel, v.Overhead) : (false, false, false);

        private void UpdateCover(ModCamera mc)
        {
            var cam = mc.Camera;
            if (!cam) return;
            if (!_cover.TryGetValue(cam, out var v)) _cover[cam] = v = new Cover();
            float now = Time.unscaledTime;
            if (v.At == now) return;
            float dt = v.At < 0f ? 1e3f : Mathf.Min(0.25f, now - v.At);
            v.At = now;
            v.Interior = mc.InAmbientTrigger;
            v.Tunnel = InTunnel(cam, v);
            int mask = cam.cullingMask & ~(_charMask == -1 ? 0 : _charMask);
            v.Overhead = false;
            int n = Physics.RaycastNonAlloc(cam.transform.position, Vector3.up, _coverHits, CoverReach, mask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < n; i++)
            {
                var rb = _coverHits[i].rigidbody;
                if (!rb || rb.isKinematic) { v.Overhead = true; break; }
            }
            v.Raw = v.Interior || v.Tunnel || v.Overhead ? 1f : 0f;
            v.Value = Mathf.MoveTowards(v.Value, v.Raw, dt / Mathf.Max(0.01f, CoverSeconds));
        }

        private bool InTunnel(Camera cam, Cover v)
        {
            if (!v.Looked) { v.Looked = true; v.Tun = FindTunnel(cam); }
            return v.Tun && TunnelGame(v.Tun);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static GameplayCameraTunnel FindTunnel(Camera cam) =>
            cam.GetComponentInParent<GameplayCameraTunnel>() ?? cam.transform.root.GetComponentInChildren<GameplayCameraTunnel>();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TunnelGame(GameplayCameraTunnel t) => t.IsInTunnel();

        private void Bind(ModCamera mc)
        {
            var cam = mc.Camera;
            try { UpdateCover(mc); } catch (Exception e) { _log.LogWarning($"Occlusion: the camera's cover failed ({e.Message})"); }
            if (!On(cam))
            {
                Shader.SetGlobalVector(IdOn, Vector4.zero);
                Shader.SetGlobalVector(IdDynBox, Vector4.zero);
            }
            else
            {
                Shader.SetGlobalTexture(IdAtlas, _atlas);
                Shader.SetGlobalTexture(IdKindAtlas, _kinds);
                Shader.SetGlobalTexture(IdIndex, _index);
                Shader.SetGlobalVector(IdAtlasSize, new Vector4(_atlas.width, TileTexels, 0f, 0f));
                Shader.SetGlobalVector(IdLayer, new Vector4(FineTile, CoarseTile, FineTile / TileTexels, CoarseTile / TileTexels));
                Shader.SetGlobalVector(IdOn, new Vector4(1f, 0f, 0f, 0f));
                var v = _views[cam];
                if (v.DynReady && v.Dyn) { Shader.SetGlobalTexture(IdDyn, v.Dyn); Shader.SetGlobalVector(IdDynBox, v.DynBox); }
                else Shader.SetGlobalVector(IdDynBox, Vector4.zero);
            }
            var kind = KindAt != null && cam ? KindAt(cam.transform.position) : Precip.None;
            Shader.SetGlobalVector(IdKind, new Vector4(kind == Precip.Rain ? 1f : kind == Precip.Snow ? 2f : 0f, 0f, 0f, 0f));
            if (cam) BindWeather(cam.transform.position);
        }

        // The nearest weather boxes (up to WxMax within WxReach) and the scene's default, for GO_FallAt; into a command buffer
        // when one is given (the kind fill), else globally.
        private void BindWeather(Vector3 p, CommandBuffer cb = null)
        {
            int n = 0;
            for (int bi = 0; bi < _wx.Count; bi++)
            {
                var b = _wx[bi];
                float d = Mathf.Max(0f, Vector3.Distance(p, b.C) - (b.H.z < 0f ? b.H.x + b.H.y : b.H.magnitude));
                if (d > WxReach) continue;
                int at = n < WxMax ? n++ : -1;
                if (at < 0)
                {
                    // Full: replace the farthest if this one is nearer.
                    int far = 0;
                    for (int i = 1; i < WxMax; i++) if (_wxDist[i] > _wxDist[far]) far = i;
                    if (d >= _wxDist[far]) continue;
                    at = far;
                }
                _wxDist[at] = d;
                _wxPick[at] = bi;
            }
            // Largest first: GO_FallAt blends in list order, the later on top, so where volumes overlap the smallest wins (a rain
            // zone inside a snow zone gives rain), the same rule as WeatherFeature.AtGame.
            _byVolume ??= Comparer<int>.Create((x, y) => _wx[y].Vol.CompareTo(_wx[x].Vol));
            Array.Sort(_wxPick, 0, n, _byVolume);
            for (int at = 0; at < n; at++)
            {
                var b = _wx[_wxPick[at]];
                _wxArr[at * 4] = new Vector4(b.C.x, b.C.y, b.C.z, b.Kind);
                _wxArr[at * 4 + 1] = new Vector4(b.A0.x, b.A0.y, b.A0.z, b.H.x);
                _wxArr[at * 4 + 2] = new Vector4(b.A1.x, b.A1.y, b.A1.z, b.H.y);
                _wxArr[at * 4 + 3] = new Vector4(b.A2.x, b.A2.y, b.A2.z, b.H.z);
            }
            var info = new Vector4(n, DefaultKind(), SleetBand, 0f);
            if (cb != null) { cb.SetGlobalVectorArray(IdWxBox, _wxArr); cb.SetGlobalVector(IdWxInfo, info); }
            else { Shader.SetGlobalVectorArray(IdWxBox, _wxArr); Shader.SetGlobalVector(IdWxInfo, info); }
        }

        /// <summary>Whether a kind lies anywhere within reach of a point (the snow and wet passes run for it): the scene's default
        /// unless the whole reach is inside a volume that says otherwise, or a volume of that kind within reach.</summary>
        public bool Near(Vector3 p, Precip kind, float reach = 300f)
        {
            float code = kind == Precip.Rain ? 1f : kind == Precip.Snow ? 2f : 0f;
            bool byDefault = Mathf.Abs(DefaultKind() - code) < 0.5f;
            foreach (var b in _wx)
            {
                float d = BoxDist(b, p);
                if (Mathf.Abs(b.Kind - code) < 0.5f) { if (d < reach) return true; }
                else if (b.Kind > 0.5f && byDefault && d < -reach) byDefault = false;   // deep inside another kind's volume
            }
            return byDefault;
        }

        // A box, or a capsule or sphere (H.z negative; A1 its axis, H.y the segment's half length, H.x its radius): as the
        // shader's GO_BoxDist.
        private static float BoxDist(WxBox b, Vector3 p)
        {
            var d = p - b.C;
            if (b.H.z < 0f)
            {
                float t = Mathf.Clamp(Vector3.Dot(d, b.A1), -b.H.y, b.H.y);
                return (d - b.A1 * t).magnitude - b.H.x;
            }
            float x = Mathf.Abs(Vector3.Dot(d, b.A0)) - b.H.x, y = Mathf.Abs(Vector3.Dot(d, b.A1)) - b.H.y, z = Mathf.Abs(Vector3.Dot(d, b.A2)) - b.H.z;
            return Mathf.Max(x, Mathf.Max(y, z));
        }

        private static float Code(WeatherRainingType t) => t == WeatherRainingType.Rain ? 1f : t == WeatherRainingType.Snow ? 2f : 0f;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static float DefaultKind() =>
            UnitySingleton<WeatherSystem>.InstanceExists ? Code(UnitySingleton<WeatherSystem>.Instance.GetDefaultRainingType()) : 0f;

        // A scene or chunk came or went: its volumes listed again before its tiles are drawn again (OnChunk: 3 s and 8 s).
        private void WxSoon()
        {
            float now = Time.unscaledTime;
            if (_wxDue.Count < 64) { _wxDue.Add(now + 2.5f); _wxDue.Add(now + 7.5f); }
        }

        private bool WxDue(float now)
        {
            if (now - _wxAt > WxListIdle) return true;
            if (now - _wxAt < WxListEvery) return false;
            foreach (var t in _wxDue) if (t <= now) return true;
            return false;
        }

        // The weather volumes found so far, with their colliders (inactive ones too: a load switches its objects on over
        // seconds), and the loaded scenes' roots still to look through. FindObjectsByType walks every script loaded (5.6 to 8.6 ms
        // on 1.2, run fieldcost-a), so it runs once, before a world loads; then each scene that loads, a root at a time.
        private readonly List<(WeatherTrigger T, Collider[] C)> _wxKnown = new List<(WeatherTrigger, Collider[])>();
        private readonly HashSet<int> _wxIds = new HashSet<int>();
        private readonly Queue<GameObject> _wxRoots = new Queue<GameObject>();
        private readonly Stack<Transform> _wxStack = new Stack<Transform>();
        private readonly List<GameObject> _wxRootTmp = new List<GameObject>();
        private readonly List<WeatherTrigger> _wxTmp = new List<WeatherTrigger>();
        private bool _wxFound;
        /// <summary>The weather volumes' search's share of a frame (ms), a scene root at a time.</summary>
        public float WxRootsMs = 0.1f;

        private void WxScene(Scene s)
        {
            if (!_wxFound || !s.IsValid() || !s.isLoaded) return;
            _wxRootTmp.Clear();
            s.GetRootGameObjects(_wxRootTmp);
            foreach (var r in _wxRootTmp) _wxRoots.Enqueue(r);
        }

        private bool WxKnow(WeatherTrigger wt)
        {
            if (!wt || !_wxIds.Add(wt.GetInstanceID())) return false;
            _wxKnown.Add((wt, wt.GetComponentsInChildren<Collider>(true)));
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void WxSearch(float now)
        {
            if (!_wxFound)
            {
                _wxFound = true;
                foreach (var wt in UnityEngine.Object.FindObjectsByType<WeatherTrigger>(FindObjectsInactive.Include, FindObjectsSortMode.None)) WxKnow(wt);
                _wxAt = -100f;
                return;
            }
            // A scene's objects one at a time (a root's GetComponentsInChildren over a whole chunk is one big frame).
            bool found = false;
            double stop = _watch.Elapsed.TotalMilliseconds + WxRootsMs;
            int n = 0;
            while (_wxStack.Count > 0 || _wxRoots.Count > 0)
            {
                if ((++n & 15) == 0 && _watch.Elapsed.TotalMilliseconds > stop) break;
                if (_wxStack.Count == 0) { var root = _wxRoots.Dequeue(); if (root) _wxStack.Push(root.transform); continue; }
                var t = _wxStack.Pop();
                if (!t) continue;
                t.GetComponents(_wxTmp);
                foreach (var wt in _wxTmp) found |= WxKnow(wt);
                for (int c = t.childCount - 1; c >= 0; c--) _wxStack.Push(t.GetChild(c));
            }
            if (found) _wxDue.Add(now);
        }

        // The game's weather volumes as boxes (a box collider as itself, any other collider as its bounds), from the volumes
        // found: only when a load asks (WxSoon) and otherwise every WxListIdle.
        private void ListWeather(float now)
        {
            _wxAt = now;
            for (int i = _wxDue.Count - 1; i >= 0; i--) if (_wxDue[i] <= now) _wxDue.RemoveAt(i);
            _wx.Clear();
            var types = new Dictionary<string, int>();
            try { ListWeatherGame(types); }
            catch (Exception e) { _log.LogWarning($"Occlusion: the weather volumes couldn't be listed ({e.Message})"); }
            var parts = new List<string>();
            foreach (var kv in types) parts.Add($"{kv.Key} {kv.Value}");
            WxTypes = string.Join(", ", parts);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ListWeatherGame(Dictionary<string, int> types)
        {
            for (int wi = _wxKnown.Count - 1; wi >= 0; wi--)
                if (!_wxKnown[wi].T) _wxKnown.RemoveAt(wi);   // its scene unloaded
            foreach (var (wt, cols) in _wxKnown)
            {
                if (!wt.gameObject.activeInHierarchy) continue;
                float kind = Code(wt.GetWeatherRainingType());
                foreach (var col in cols)
                {
                    if (!col || !col.enabled || !col.gameObject.activeInHierarchy) continue;
                    int at0 = _wx.Count;
                    var tn = col.GetType().Name;
                    types[tn] = types.TryGetValue(tn, out int c) ? c + 1 : 1;
                    if (col is BoxCollider bc)
                    {
                        var t = bc.transform;
                        var ls = t.lossyScale;
                        _wx.Add(new WxBox
                        {
                            C = t.TransformPoint(bc.center), A0 = t.right, A1 = t.up, A2 = t.forward,
                            H = new Vector3(Mathf.Abs(bc.size.x * ls.x), Mathf.Abs(bc.size.y * ls.y), Mathf.Abs(bc.size.z * ls.z)) * 0.5f,
                            Kind = kind,
                        });
                    }
                    else if (col is CapsuleCollider cc)
                    {
                        // As PhysX scales it: the radius by the larger of the two other axes' scales, the height by its own.
                        var t = cc.transform;
                        var ls = t.lossyScale;
                        var axis = cc.direction == 0 ? t.right : cc.direction == 1 ? t.up : t.forward;
                        float sa = Mathf.Abs(cc.direction == 0 ? ls.x : cc.direction == 1 ? ls.y : ls.z);
                        float sr = cc.direction == 0 ? Mathf.Max(Mathf.Abs(ls.y), Mathf.Abs(ls.z))
                                 : cc.direction == 1 ? Mathf.Max(Mathf.Abs(ls.x), Mathf.Abs(ls.z)) : Mathf.Max(Mathf.Abs(ls.x), Mathf.Abs(ls.y));
                        float r = cc.radius * sr, hl = Mathf.Max(0f, 0.5f * cc.height * sa - r);
                        _wx.Add(new WxBox { C = t.TransformPoint(cc.center), A0 = Vector3.zero, A1 = axis, A2 = Vector3.zero, H = new Vector3(r, hl, -1f), Kind = kind });
                    }
                    else if (col is SphereCollider sc)
                    {
                        var t = sc.transform;
                        var ls = t.lossyScale;
                        float r = sc.radius * Mathf.Max(Mathf.Abs(ls.x), Mathf.Max(Mathf.Abs(ls.y), Mathf.Abs(ls.z)));
                        _wx.Add(new WxBox { C = t.TransformPoint(sc.center), A0 = Vector3.zero, A1 = Vector3.up, A2 = Vector3.zero, H = new Vector3(r, 0f, -1f), Kind = kind });
                    }
                    else
                    {
                        // A mesh or other shape: its bounds, larger than the shape (none seen in the weather volumes so far).
                        var b = col.bounds;
                        _wx.Add(new WxBox { C = b.center, A0 = Vector3.right, A1 = Vector3.up, A2 = Vector3.forward, H = b.extents, Kind = kind });
                    }
                    if (_wx.Count > at0) { var wb = _wx[at0]; wb.Vol = WeatherFeature.VolumeOf(col); _wx[at0] = wb; }
                }
            }
        }

        // The same, into a command buffer (the compose pass).
        private void Globals(CommandBuffer cb, Camera cam)
        {
            cb.SetGlobalTexture(IdAtlas, _atlas);
            cb.SetGlobalTexture(IdKindAtlas, _kinds);
            cb.SetGlobalTexture(IdIndex, _index);
            cb.SetGlobalVector(IdAtlasSize, new Vector4(_atlas.width, TileTexels, 0f, 0f));
            cb.SetGlobalVector(IdLayer, new Vector4(FineTile, CoarseTile, FineTile / TileTexels, CoarseTile / TileTexels));
            cb.SetGlobalVector(IdOn, new Vector4(1f, 0f, 0f, 0f));
            var v = _views[cam];
            if (v.DynReady && v.Dyn) { cb.SetGlobalTexture(IdDyn, v.Dyn); cb.SetGlobalVector(IdDynBox, v.DynBox); }
            else cb.SetGlobalVector(IdDynBox, Vector4.zero);
        }

        // ---------------------------------------------------------------- every frame

        /// <summary>Every frame, outside any camera's render: the tiles each kept camera needs, a few pieces at a time, then the
        /// dynamic layers.</summary>
        public void Update()
        {
            _watch.Restart();
            long t0 = Stopwatch.GetTimestamp();
            LastPieces = LastTiles = 0;
            _frameDrawn.Clear();
            List<Camera> gone = null;
            foreach (var kv in _views) if (!kv.Key) (gone ??= new List<Camera>()).Add(kv.Key);
            if (gone != null) foreach (var c in gone) { Free(_views[c]); _views.Remove(c); }
            List<Camera> deadCover = null;
            foreach (var kv in _cover) if (!kv.Key) (deadCover ??= new List<Camera>()).Add(kv.Key);
            if (deadCover != null) foreach (var c in deadCover) _cover.Remove(c);
            float now = Time.unscaledTime;
            {
                long w0 = Stopwatch.GetTimestamp();
                try { WxSearch(now); } catch (Exception e) { _log.LogWarning($"Occlusion: the weather volumes couldn't be searched ({e.Message})"); _wxRoots.Clear(); _wxStack.Clear(); }
                if (WxDue(now)) ListWeather(now);
                Add(Part.Weather, w0);
            }
            if (_failed || !_sky.OcclusionToolsShader) { LastUpdateMs = _watch.Elapsed.TotalMilliseconds; return; }
            bool any = false;
            int mask = 0;
            _dynBoxes.Clear();
            foreach (var mc in ModCameras.All)
            {
                var cam = mc.Camera;
                if (!cam) continue;
                bool keep = ForceKeep, coarse = false;
                if (!keep) foreach (var k in KeepMaps) if (k(cam)) { keep = true; break; }
                _discTmp.Clear();
                if (!keep) foreach (var k in KeepNear) k(cam, _discTmp);
                bool near = !keep && _discTmp.Count > 0;
                if (!keep && !near) foreach (var k in KeepCoarse) if (k(cam)) { coarse = true; break; }
                if (!_views.TryGetValue(cam, out var v)) { if (!keep && !near && !coarse) continue; _views[cam] = v = new View(); }
                v.Mode = keep ? Mode.Full : near ? Mode.Near : coarse ? Mode.Coarse : Mode.None;
                v.Kept = v.Mode != Mode.None;
                v.CoarseOnly = v.Mode == Mode.Coarse;
                v.Discs.Clear();
                if (near) v.Discs.AddRange(_discTmp);
                if (v.Mode != Mode.Full) v.DynReady = false;   // no layer for it now: a stale one mustn't be bound
                if (!v.Kept) { v.SeenAt = -1f; continue; }
                any = true;
                mask |= cam.cullingMask;
                Look(cam, v, now);
                if (v.Mode == Mode.Full) _dynBoxes.Add(new Vector3(v.DynC.x, v.DynC.y, 0.5f * DynSide + 15f));
            }
            if (!any)
            {
                bool index = false;
                foreach (var k in KeepIndex) if (k()) { index = true; break; }
                if (index)
                {
                    long i0 = Stopwatch.GetTimestamp();
                    _rends.Step(_watch, _watch.Elapsed.TotalMilliseconds + (_rends.Ready ? ListRendMs : FirstListMs));
                    Add(Part.Census, i0);
                }
                LastUpdateMs = _watch.Elapsed.TotalMilliseconds;
                return;
            }
            try
            {
                Setup();
                _cb.Clear();   // the frame's draws: the dynamic layers, the tiles' slices and finishes, run once at the end
                _frameDraws = 0;
                try { WatchWorld(); } catch (Exception e) { _log.LogWarning($"Occlusion: chunk loads can't be followed ({e.Message})"); _watchBroken = true; }
                WatchTerrains(now);
                long b0 = Stopwatch.GetTimestamp();
                _rends.Step(_watch, _watch.Elapsed.TotalMilliseconds + (_rends.Ready ? ListRendMs : FirstListMs));
                if (_rends.TakeAdded(_addedTmp)) { foreach (var area in _addedTmp) Dirty(area); _addedTmp.Clear(); }   // renderers listed: their tiles drawn again
                Add(Part.Census, b0);
                b0 = Stopwatch.GetTimestamp();
                ListStep(now);
                Add(Part.List, b0);
                b0 = Stopwatch.GetTimestamp();
                Want(now);
                Add(Part.Want, b0);
                Schedule(now, mask & ~_charMask);
                // The bodies after the tiles: the tiles' budget kept their time back.
                long bt = Stopwatch.GetTimestamp();
                b0 = bt;
                Track(now);
                Add(Part.Track, b0);
                b0 = Stopwatch.GetTimestamp();
                _dynViews = 0;
                foreach (var kv in _views) if (kv.Value.Kept && kv.Value.Mode == Mode.Full && kv.Key) { DrawDynamic(kv.Key, kv.Value, now); _dynViews++; }
                Add(Part.Dynamic, b0);
                _bodiesMs = Mathf.Min(0.5f, Ease(_bodiesMs, (float)((Stopwatch.GetTimestamp() - bt) * 1000.0 / Stopwatch.Frequency)));
                if (_frameDraws > 0)
                {
                    if (ProbeSync)
                    {
                        if (_syncCb == null) _syncCb = new CommandBuffer { name = "GO field sync probe" };
                        b0 = Stopwatch.GetTimestamp();
                        Graphics.ExecuteCommandBuffer(_syncCb);
                        Add(Part.Sync, b0);
                    }
                    b0 = Stopwatch.GetTimestamp();
                    Graphics.ExecuteCommandBuffer(_cb);
                    _cb.Clear();
                    Add(Part.Run, b0);
                    // What a run costs: a fixed part and a part per draw, each eased from the runs with few draws and many.
                    float run = (float)((Stopwatch.GetTimestamp() - b0) * 1000.0 / Stopwatch.Frequency);
                    if (SpikeLog && run > SpikeMs && _spikesLogged < 40) LogSpike(run);
                    if (_frameDraws >= 24) _runUs = Mathf.Clamp(Ease(_runUs, 1000f * (run - _runFixedMs) / _frameDraws), 0.2f, 20f);
                    else _runFixedMs = Mathf.Clamp(Ease(_runFixedMs, run - 0.001f * _runUs * _frameDraws), 0.005f, 0.3f);
                }
                if (_indexDirty)
                {
                    b0 = Stopwatch.GetTimestamp();
                    _index.SetPixelData(_indexPx, 0);
                    _index.Apply(false);
                    _indexDirty = false;
                    Add(Part.Index, b0);
                }
            }
            catch (Exception e)
            {
                _log.LogWarning($"Occlusion: the field failed ({e.GetType().Name}: {e.Message}); rain and snow reach everywhere");
                _failed = true;
            }
            LastUpdateMs = _watch.Elapsed.TotalMilliseconds;
            Add(Part.Total, t0);
            _costFrames++;
            _costPiecesMax = Math.Max(_costPiecesMax, LastPieces);
            _costTilesMax = Math.Max(_costTilesMax, LastTiles);
            _costWorst = Math.Max(_costWorst, LastUpdateMs);
        }

        // A kept camera's place, the view's direction and the camera's velocity on the ground (a jump over 400 m/s is a teleport).
        private void Look(Camera cam, View v, float now)
        {
            var t = cam.transform;
            var p = t.position;
            float dt = now - v.SeenAt;
            if (v.SeenAt >= 0f && dt > 1e-4f && dt < 0.5f)
            {
                var step = new Vector2(p.x - v.Pos.x, p.z - v.Pos.z) / dt;
                v.Vel = step.magnitude > 400f ? Vector2.zero : Vector2.Lerp(v.Vel, step, 0.3f);
            }
            else v.Vel = Vector2.zero;
            v.SeenAt = now;
            v.Pos = p;
            var f = t.forward;
            var f2 = new Vector2(f.x, f.z);
            if (f2.sqrMagnitude < 0.01f) { v.Fwd = Vector2.zero; v.ViewCos = -2f; }   // straight down: every way is in view
            else
            {
                v.Fwd = f2.normalized;
                float half = Mathf.Atan(Mathf.Tan(0.5f * cam.fieldOfView * Mathf.Deg2Rad) * Mathf.Max(0.1f, cam.aspect));
                v.ViewCos = Mathf.Cos(Mathf.Min(1.55f, half + 0.26f));   // the view's half width, and 15 degrees more
            }
            float texel = FineTile / TileTexels;
            v.DynC = new Vector2(Mathf.Round(p.x / texel) * texel, Mathf.Round(p.z / texel) * texel);
        }

        // ---- tiles redrawn when the world under them loads: a chunk scene (100 m; its objects switch on and get combined over
        // seconds, so again at 3 s and 8 s) or a terrain tile.
        private WorldManager _wm;
        private Action<Vector2Int> _onChunk;
        private readonly List<(Rect R, float At)> _dirty = new List<(Rect, float)>();
        private int _terrainSig;
        private float _terrainAt = -100f;
        private bool _watchBroken;
        private struct TerrainTile { public Terrain T; public TerrainData Td; public Vector3 P, Size; }
        private readonly List<TerrainTile> _terrains = new List<TerrainTile>();
        /// <summary>The self-test's: tiles marked for a redraw by loads.</summary>
        public int DirtyMarked { get; private set; }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void WatchWorld()
        {
            if (_watchBroken) return;
            var wm = UnitySingleton<WorldManager>.InstanceExists ? UnitySingleton<WorldManager>.Instance : null;
            if (wm != _wm)
            {
                if (_wm) _wm.onSceneChunkLoaded -= _onChunk;
                _onChunk ??= OnChunk;
                if (wm) wm.onSceneChunkLoaded += _onChunk;
                _wm = wm;
            }
        }

        // The loaded terrains (for the stamp), listed again when the set changes: their tiles are drawn again then too.
        private void WatchTerrains(float now)
        {
            if (now - _terrainAt > 0.5f)
            {
                _terrainAt = now;
                var ts = Terrain.activeTerrains;
                // Which terrains, where and with which data (the game may move a terrain and give it new data as it streams).
                int sig = 17;
                foreach (var t in ts)
                    if (t)
                    {
                        var td = t.terrainData;
                        sig = (sig * 31 + t.GetInstanceID()) * 31 + (td ? td.GetInstanceID() : 0);
                        sig = sig * 31 + t.GetPosition().GetHashCode();
                    }
                if (sig != _terrainSig)
                {
                    _terrainSig = sig;
                    _terrains.Clear();
                    foreach (var t in ts)
                        if (t && t.terrainData)
                        {
                            var p = t.GetPosition(); var sz = t.terrainData.size;
                            _dirty.Add((new Rect(p.x, p.z, sz.x, sz.z), now));
                            _terrains.Add(new TerrainTile { T = t, Td = t.terrainData, P = p, Size = sz });
                        }
                }
            }
            for (int i = _dirty.Count - 1; i >= 0; i--)
                if (_dirty[i].At <= now) { Dirty(_dirty[i].R); _dirty.RemoveAt(i); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void Unwatch() { if (_wm && _onChunk != null) _wm.onSceneChunkLoaded -= _onChunk; _wm = null; }

        private void OnChunk(Vector2Int c)
        {
            float now = Time.unscaledTime;
            var r = new Rect(c.x * 100f, c.y * 100f, 100f, 100f);
            _dirty.Add((r, now)); _dirty.Add((r, now + 3f)); _dirty.Add((r, now + 8f));
            WxSoon();   // its weather volumes too, before those redraws
        }

        private Rect TileRect(Key k)
        {
            float side = k.Layer == 0 ? FineTile : CoarseTile;
            return new Rect(k.X * side, k.Z * side, side, side);
        }

        // Every drawn tile over the rect is due now (drawn again after the missing ones); a tile being drawn over it is drawn
        // again after.
        private void Dirty(Rect r)
        {
            foreach (var s in _slots)
            {
                if (s == null || !s.Used) continue;
                if (TileRect(s.Key).Overlaps(r)) { s.DrawnAt = -1e6f; DirtyMarked++; }
            }
            foreach (var j in _job) if (j != null && TileRect(j.Key).Overlaps(r)) j.Dirtied = true;
        }

        private void Setup()
        {
            if (!_atlas)
            {
                int side = AtlasTiles * TileTexels;
                _atlas = new RenderTexture(side, side, 24, RenderTextureFormat.RGFloat)
                {
                    name = "GraphicsOverhaul occlusion tiles", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp,
                    hideFlags = HideFlags.HideAndDontSave,
                };
                _atlas.Create();
                _kinds = new RenderTexture(side, side, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
                {
                    name = "GraphicsOverhaul occlusion kinds", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp,
                    hideFlags = HideFlags.HideAndDontSave,
                };
                _kinds.Create();
                foreach (var s in _slots) { s.Used = false; s.Reserved = false; }
                _where.Clear();
                _job[0] = _job[1] = null;
            }
            if (!_index)
            {
                _index = new Texture2D(2 * IndexSide, IndexSide, TextureFormat.RGBAFloat, false, true)
                { name = "GraphicsOverhaul occlusion index", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
                _indexPx = new Color[2 * IndexSide * IndexSide];
                for (int i = 0; i < _indexPx.Length; i++) _indexPx[i] = new Color(-1f, -1f, 0f, 0f);
                _indexDirty = true;
            }
            if (!_tools) _tools = new Material(_sky.OcclusionToolsShader) { hideFlags = HideFlags.HideAndDontSave };
            if (_parkedBuf == null)
            {
                _parkedBuf = new ComputeBuffer(_parked.Length, 64);
                _movingBuf = new ComputeBuffer(_moving.Length, 64);
                _parkedMpb.SetBuffer(IdBodies, _parkedBuf);
                _movingMpb.SetBuffer(IdBodies, _movingBuf);
            }
            for (int l = 0; l < 2; l++)
                if (!_stage[l])
                {
                    _stage[l] = new RenderTexture(TileTexels, TileTexels, 0, RenderTextureFormat.RGFloat)
                    {
                        name = "GraphicsOverhaul occlusion stage", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp,
                        hideFlags = HideFlags.HideAndDontSave,
                    };
                    _stage[l].Create();
                    if (_job[l] != null) _job[l].Started = false;   // its stage is new: drawn again from the start
                    if (_job[l] != null) _rends.Begin(_job[l].Walk, TileRect(_job[l].Key), l == 1);
                }
            if (_charMask == -1)
            {
                _charMask = 0;
                foreach (var ln in new[] { "Player", "Ragdoll", "Character" }) { int l = LayerMask.NameToLayer(ln); if (l >= 0) _charMask |= 1 << l; }
            }
            if (_waterLayer == -2) _waterLayer = LayerMask.NameToLayer("Water");
        }

        // Marks every tile in range of a kept camera as wanted now, and lists the ones not drawn yet with their order.
        private void Want(float now)
        {
            _missing.Clear();
            _wantFine = _wantCoarse = 0;
            float fineR = FineRadius[Mathf.Clamp((int)_quality.Value - 1, 0, FineRadius.Length - 1)];
            foreach (var kv in _views)
            {
                var v = kv.Value;
                if (!v.Kept || !kv.Key) continue;
                if (v.Mode == Mode.Full) WantLayer(0, FineTile, fineR, v, now, null);
                else if (v.Mode == Mode.Near) WantLayer(0, FineTile, fineR, v, now, v.Discs);
                WantLayer(1, CoarseTile, CoarseRadius, v, now, null);
            }
            int mf = 0, mc = 0;
            foreach (var m in _missing) if (m.Key.Layer == 0) mf++; else mc++;
            MissingFine = mf; MissingCoarse = mc;
            WantedFine = _wantFine; WantedCoarse = _wantCoarse;
        }
        private int _wantFine, _wantCoarse;

        // The tiles of a layer within radius of the camera (only those touching a disc, and its own, when discs are given).
        private void WantLayer(int layer, float side, float radius, View v, float now, List<Vector3> discs)
        {
            var p = v.Pos;
            int x0 = Mathf.FloorToInt((p.x - radius) / side), x1 = Mathf.FloorToInt((p.x + radius) / side);
            int z0 = Mathf.FloorToInt((p.z - radius) / side), z1 = Mathf.FloorToInt((p.z + radius) / side);
            for (int x = x0; x <= x1; x++)
                for (int z = z0; z <= z1; z++)
                {
                    float cx = (x + 0.5f) * side, cz = (z + 0.5f) * side;
                    float d = Mathf.Max(0f, Mathf.Max(Mathf.Abs(cx - p.x), Mathf.Abs(cz - p.z)) - 0.5f * side);   // to the tile's edge
                    if (discs != null && d > 0f && !Touches(discs, x * side, z * side, side)) continue;
                    if (layer == 0) _wantFine++; else _wantCoarse++;
                    var k = new Key { Layer = layer, X = x, Z = z };
                    if (_where.TryGetValue(k, out int si)) { _slots[si].WantedAt = now; continue; }
                    float score = Score(v, cx, cz, d);
                    int found = FindMissing(k);
                    if (found < 0) _missing.Add((k, score));
                    else if (score < _missing[found].Score) _missing[found] = (k, score);
                }
        }

        private static bool Touches(List<Vector3> discs, float x0, float z0, float side)
        {
            foreach (var c in discs)
            {
                float dx = Mathf.Max(0f, Mathf.Max(x0 - c.x, c.x - (x0 + side))), dz = Mathf.Max(0f, Mathf.Max(z0 - c.y, c.y - (z0 + side)));
                if (dx * dx + dz * dz <= c.z * c.z) return true;
            }
            return false;
        }

        // A missing tile's order (lower first): -1 the tile the camera is over; else its distance, halved in view and halved again
        // ahead in the direction of travel (doubled behind it).
        private static float Score(View v, float cx, float cz, float d)
        {
            if (d <= 0f) return -1f;
            float dx = cx - v.Pos.x, dz = cz - v.Pos.z, len = Mathf.Sqrt(dx * dx + dz * dz);
            if (len < 1e-3f) return d;
            dx /= len; dz /= len;
            float s = d;
            if (dx * v.Fwd.x + dz * v.Fwd.y > v.ViewCos) s *= 0.5f;
            float sp = v.Vel.magnitude;
            if (sp > 3f)
            {
                float a = (dx * v.Vel.x + dz * v.Vel.y) / sp;
                if (a > 0.5f) s *= 0.5f;
                else if (a < -0.3f) s *= 2f;
            }
            return s;
        }

        private int FindMissing(Key k)
        {
            for (int i = 0; i < _missing.Count; i++) if (_missing[i].Key.Equals(k)) return i;
            return -1;
        }

        // ---------------------------------------------------------------- the tiles

        // Each frame: keep or drop each layer's job, start the best work where there's none, then draw slices while the frame's
        // budget and the buckets allow: a camera's own tile first, else fine and coarse in turn. Nothing until the renderers'
        // first listing is through (a tile drawn before would miss what isn't listed yet).
        private void Schedule(float now, int mask)
        {
            _tokNew = Mathf.Min(BurstMs, _tokNew + RateMs);
            _tokRefresh = Mathf.Min(RefreshBurstMs, _tokRefresh + RefreshRateMs);
            if (!_rends.Ready) return;
            Review(0, now, mask);
            Review(1, now, mask);
            bool coarseFirst = (Time.frameCount & 1) == 1;
            for (int guard = 0; guard < 64; guard++)
            {
                Job a = _job[0], b = _job[1];
                bool ra = a != null && Runnable(a), rb = b != null && Runnable(b);
                Job j = !ra ? (rb ? b : null) : !rb ? a : a.Class != b.Class ? (a.Class < b.Class ? a : b) : coarseFirst ? b : a;
                if (j == null) break;
                double at = _watch.Elapsed.TotalMilliseconds, stop = FrameBudgetMs - _bodiesMs;
                // A camera's own tile (or the new tile it waits on) draws a little every frame, whatever the rest took; the rest
                // a little once in StarveFrames when the frame's budget was spent before them that long.
                double pending = _runFixedMs + _frameDraws * _runUs * 0.001;   // the frame's buffer's run, still to come
                if (LastPieces == 0 && (j.Class == 0 || j.Urgent || _starved >= StarveFrames)) stop = Math.Max(stop, at + pending + MinSliceMs);
                if (at + pending + 0.05 >= stop) { if (LastPieces == 0) _starved++; break; }
                _starved = 0;
                double spent = Slice(j, now, stop);
                if (j.Class == 3) _tokRefresh -= (float)spent; else if (j.Class != 0 && !j.Urgent) _tokNew -= (float)spent;
                coarseFirst = j.Key.Layer == 0;
                // At most MaxTilesPerFrame tiles finished in a frame: each switches render targets three times, and five in a
                // frame made a 1.2 ms run (fieldcost-d).
                if (LastTiles >= MaxTilesPerFrame || _frameDraws >= MaxDrawsPerFrame || LastPieces >= MaxSlicesPerFrame) break;
                if (_job[j.Key.Layer] == null) Review(j.Key.Layer, now, mask);   // done: the next tile for that layer
                else if (_job[j.Key.Layer] == j && _watch.Elapsed.TotalMilliseconds + 0.02 >= stop) break;   // the budget's spent
            }
        }

        // A bucket's work waits until it holds MinBatchMs: a frame's draws pay the buffer's run once (about 0.13 ms however few),
        // so a few bigger slices cost less than a small one every frame. Once going this frame, until the bucket is spent.
        private bool Runnable(Job j)
        {
            if (j.Class == 0 || j.Urgent) return true;
            float tok = j.Class == 3 ? _tokRefresh : _tokNew;
            return tok >= (_frameDraws > 0 ? 0f : Mathf.Min(MinBatchMs, j.Class == 3 ? RefreshBurstMs : BurstMs));
        }

        // The layer's job: dropped when its tile isn't wanted any more, dropped for better work (a redraw for a missing tile, a
        // missing tile not half done for a camera's own), and a new one started when there's none.
        private void Review(int layer, float now, int mask)
        {
            var j = _job[layer];
            if (j != null)
            {
                // Dropped once its tile has gone unwanted for a second (not on the first frame: a lamp's disc may come back).
                if (j.New)
                {
                    int mi = FindMissing(j.Key);
                    if (mi >= 0) { j.WantedAt = now; j.Class = _missing[mi].Score < 0f ? 0 : 1; }
                    else if (now - j.WantedAt > 1f) { Abort(j); j = null; }
                    else j.Class = Math.Max(j.Class, 1);
                }
                else
                {
                    var s = _slots[j.Slot];
                    if (!s.Used || !s.Key.Equals(j.Key)) { Abort(j); j = null; }
                    else if (s.WantedAt >= now) j.WantedAt = now;
                    else if (now - j.WantedAt > 1f) { Abort(j); j = null; }
                }
                if (j != null) j.Urgent = false;
            }
            int cls = Best(layer, now, j, out var key, out int slot);
            if (cls < 0) return;
            if (j != null)
            {
                bool better = cls < j.Class && (!j.New || cls == 0 && 2 * j.Walk.Cell < j.Walk.N * j.Walk.N);
                // A new tile more than half drawn finishes first, off the buckets, when a camera's own tile waits behind it.
                if (!better) { j.Urgent = cls == 0; return; }
                Abort(j);
            }
            Begin(layer, key, cls, slot, now, mask);
        }

        // The best work for a layer now: a missing tile (0 a camera's own, 1 the rest, by score), a tile a load marked (2, the
        // nearest a camera) or the oldest tile past its age (3); -1 none. The current job's own tile isn't counted.
        private int Best(int layer, float now, Job cur, out Key key, out int slot)
        {
            key = default; slot = -1;
            int bi = -1; float bs = float.MaxValue;
            for (int i = 0; i < _missing.Count; i++)
            {
                var m = _missing[i];
                if (m.Key.Layer != layer || (cur != null && cur.New && m.Key.Equals(cur.Key))) continue;
                if (m.Score < bs) { bs = m.Score; bi = i; }
            }
            if (bi >= 0) { key = _missing[bi].Key; return bs < 0f ? 0 : 1; }
            int skip = cur != null && !cur.New ? cur.Slot : -1;
            float side = layer == 0 ? FineTile : CoarseTile;
            int dirty = -1; float dirtyD = float.MaxValue;
            int old = -1; float oldAge = 1f;
            for (int i = 0; i < _slots.Length; i++)
            {
                var s = _slots[i];
                if (!s.Used || s.Key.Layer != layer || s.WantedAt < now || i == skip) continue;
                if (s.DrawnAt < -1e5f)
                {
                    float cx = (s.Key.X + 0.5f) * side, cz = (s.Key.Z + 0.5f) * side, d = float.MaxValue;
                    foreach (var v in _views.Values)
                        if (v.Kept) d = Mathf.Min(d, Mathf.Max(Mathf.Abs(cx - v.Pos.x), Mathf.Abs(cz - v.Pos.z)));
                    if (d < dirtyD) { dirtyD = d; dirty = i; }
                    continue;
                }
                float age = (now - s.DrawnAt) / (layer == 0 ? RefreshFine : RefreshCoarse);
                if (age > oldAge) { oldAge = age; old = i; }
            }
            if (dirty >= 0) { slot = dirty; key = _slots[dirty].Key; return 2; }
            if (old >= 0) { slot = old; key = _slots[old].Key; return 3; }
            return -1;
        }

        private void Begin(int layer, Key k, int cls, int slot, float now, int mask)
        {
            bool isNew = cls <= 1;
            if (isNew)
            {
                slot = Allocate(now);
                if (slot < 0) return;   // the atlas is full of tiles wanted now
                _slots[slot].Reserved = true;
            }
            var j = new Job
            {
                Key = k, Slot = slot, Class = cls, New = isNew, WantedAt = now, Mask = mask,
                Fresh = isNew || _slots[slot].DrawnAt < -1e5f, Unlisted = !_bodiesListed,
            };
            _rends.Begin(j.Walk, TileRect(k), layer == 1);
            _job[layer] = j;
        }

        // A job dropped: a new tile's reserved slot is free again; a redraw stopped part way leaves the tile as it was, still due.
        private void Abort(Job j)
        {
            if (_job[j.Key.Layer] == j) _job[j.Key.Layer] = null;
            if (j.New) _slots[j.Slot].Reserved = false;
        }

        // A free slot, else the one wanted longest ago (never one wanted this frame, nor one a new tile is being drawn into).
        private int Allocate(float now)
        {
            int lru = -1; float oldest = float.MaxValue;
            for (int i = 0; i < _slots.Length; i++)
            {
                var s = _slots[i];
                if (s.Reserved) continue;
                if (!s.Used) return i;
                if (s.WantedAt < now && s.WantedAt < oldest && !IsJobSlot(i)) { oldest = s.WantedAt; lru = i; }
            }
            if (lru >= 0) Forget(lru);
            return lru;
        }

        private bool IsJobSlot(int si) => _job[0] != null && _job[0].Slot == si || _job[1] != null && _job[1].Slot == si;

        private void Forget(int si)
        {
            var s = _slots[si];
            if (!s.Used) return;
            _where.Remove(s.Key);
            SetIndex(s.Key, -1f, -1f);
            s.Used = false;
        }

        private int IndexOf(Key k)
        {
            int ix = ((k.X % IndexSide) + IndexSide) % IndexSide, iz = ((k.Z % IndexSide) + IndexSide) % IndexSide;
            return iz * (2 * IndexSide) + ix + k.Layer * IndexSide;
        }

        private void SetIndex(Key k, float sx, float sy)
        {
            int i = IndexOf(k);
            // Clearing: only if the entry is still ours (another tile on the same wrapped place may hold it now).
            if (sx < 0f && (_indexPx[i].b != k.X || _indexPx[i].a != k.Z)) return;
            _indexPx[i] = new Color(sx, sy, k.X, k.Z);
            _indexDirty = true;
        }

        // One slice of a job: the next renderers over its tile into its layer's stage, until the watch would pass stopMs with
        // the buffer's run (at least one renderer); the stage emptied and the terrains stamped first. The tile goes into its slot
        // after its last renderer. Returns the slice's time (ms).
        private double Slice(Job j, float now, double stopMs)
        {
            long p0 = Stopwatch.GetTimestamp();
            bool first = _frameDraws == 0;   // this slice brings the buffer's run into the frame
            var k = j.Key;
            int layer = k.Layer;
            float side = layer == 0 ? FineTile : CoarseTile;
            var box = new Vector4(k.X * side, k.Z * side, side, 0f);
            _cb.SetRenderTarget(_stage[layer]);
            _cb.SetGlobalVector(IdTileBox, box);
            if (!j.Started)
            {
                j.Started = true;
                j.Partial = !_rends.Ready;
                _cb.DrawProcedural(Matrix4x4.identity, _tools, PassClear, MeshTopology.Triangles, 3);
                Stamp(box);
            }
            int draws = 0, looked = 0;
            bool done = false;
            // The frame's buffer runs once, at the end of the update: its run (a fixed part and the draws so far, this slice's and
            // the next renderer's) and the tile's finish, if this is its last slice, must fit.
            double drawMs = _runUs * 0.001;
            while (true)
            {
                double until = (j.Walk.Last ? stopMs - _finishMs - 2 * drawMs : stopMs) - _runFixedMs;
                if (looked > 0 && (_watch.Elapsed.TotalMilliseconds + (_frameDraws + draws + 4) * drawMs > until || _frameDraws + draws >= MaxDrawsPerFrame)) break;
                var e = _rends.Next(j.Walk);
                if (e == null) { done = true; break; }
                looked++;
                draws += DrawEntry(j, e);
            }
            Add(Part.Record, p0);
            _frameDraws += draws;
            j.Draws += draws;
            j.Slices++;
            LastPieces++;
            _drawN[layer] += draws;
            _lookN[layer] += looked;
            if (done)
            {
                long f0 = Stopwatch.GetTimestamp();
                Finish(j, now, box);
                _frameDraws += 2;   // the copy and the kinds
                Add(Part.Finish, f0);
                // (Kept within reason: one slow finish, a first use, mustn't stall the slices for many tiles.)
                _finishMs = Mathf.Clamp(Ease(_finishMs, (float)((Stopwatch.GetTimestamp() - f0) * 1000.0 / Stopwatch.Frequency)), 0.01f, 0.3f);
            }
            long p1 = Stopwatch.GetTimestamp();
            double ms = (p1 - p0) * 1000.0 / Stopwatch.Frequency + draws * drawMs + (first ? _runFixedMs : 0);   // its share of the run too
            _ticks[(int)Part.Piece] += p1 - p0;
            _pieceN[layer]++;
            _pieceSum[layer] += ms;
            _pieceMax[layer] = Math.Max(_pieceMax[layer], ms);
            return ms;
        }

        // One renderer over a job's tile into the buffer, each of its sub-meshes the field draws: left out when it's gone, off,
        // out of the cameras' layers or a body's; listed again where it is when it moved. Returns the draws.
        private static string LayoutOf(Mesh m)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var a in m.GetVertexAttributes()) sb.Append(a.attribute).Append(':').Append(a.format).Append('x').Append(a.dimension).Append('@').Append(a.stream).Append(' ');
            sb.Append(m.indexFormat);
            return sb.ToString();
        }

        private void LogSpike(float run)
        {
            _spikesLogged++;
            int newMeshes = 0, newLayouts = 0, skinned = 0, cut = 0, unreadable = 0;
            long verts = 0;
            foreach (var x in _frameDrawn)
            {
                if (x.NewMesh) newMeshes++;
                if (x.NewLayout) newLayouts++;
                if (x.R is SkinnedMeshRenderer) skinned++;
                if (x.D != 0) cut++;
                if (x.M) { verts += x.M.vertexCount; if (!x.M.isReadable) unreadable++; }
            }
            var sb = new System.Text.StringBuilder();
            sb.Append($"field spike: run {run:0.00} ms, {_frameDrawn.Count} renderer draws ({_frameDraws} in the buffer), {LastPieces} slices, {LastTiles} tiles; ");
            sb.Append($"meshes new to the field {newMeshes}, vertex layouts new {newLayouts}, skinned {skinned}, cut out {cut}, not readable {unreadable}, vertices {verts}; ");
            foreach (var x in System.Linq.Enumerable.Take(System.Linq.Enumerable.Where(_frameDrawn, x => x.NewLayout || x.NewMesh), 12))
                sb.Append($"[{(x.R ? x.R.name : "-")} {(x.R ? x.R.GetType().Name : "")} mesh '{(x.M ? x.M.name : "-")}' {(x.M ? x.M.vertexCount : 0)} v{(x.NewLayout ? " NEW LAYOUT " + (x.M ? LayoutOf(x.M) : "") : "")}{(x.D != 0 ? " cut " + x.D : "")}] ");
            _log.LogInfo(sb.ToString());
        }

        private int DrawEntry(Job j, FieldIndex.Entry e)
        {
            var r = e.R;
            if (!r || !e.Go) { _rends.Drop(e); return 0; }
            var go = e.Go;
            if (!go.activeInHierarchy) { _rends.Sleep(e); return 0; }   // listed again where it comes back on
            if ((j.Mask & (1 << go.layer)) == 0) return 0;
            if (!r.enabled || r.forceRenderingOff || r.shadowCastingMode == ShadowCastingMode.ShadowsOnly) return 0;
            if (MapSkipMovers && _bodyR.Contains(r)) { j.Skipped++; return 0; }
            // A skinned mesh no camera drew this frame has no pose to draw.
            if (r is SkinnedMeshRenderer && !r.isVisible) return 0;
            var b = r.bounds;
            if ((b.center - e.B.center).sqrMagnitude > 1f || (b.extents - e.B.extents).sqrMagnitude > 1f)
            {
                _rends.Moved(e, b);
                var rc = j.Walk.Rect;
                if (b.max.x < rc.xMin || b.min.x > rc.xMax || b.max.z < rc.yMin || b.min.z > rc.yMax) return 0;
            }
            if (e.Draw == null || (e.Mf && !ReferenceEquals(e.Mf.sharedMesh, e.Mesh))) Prepare(e);
            int n = 0;
            for (int s = 0; s < e.Draw.Length; s++)
            {
                int d = e.Draw[s];
                if (d < 0) continue;
                _cb.DrawRenderer(r, d == 0 ? _tools : _cut[d], e.Sub[s], d == 0 ? PassMesh : PassMeshCut);
                n++;
                if (SpikeLog)
                {
                    var m = e.Mesh;
                    bool newMesh = m && _metMeshes.Add(m.GetInstanceID());
                    string lay = m ? LayoutOf(m) : "-";
                    _frameDrawn.Add((r, m, d, newMesh, _metLayouts.Add(lay)));
                }
            }
            return n;
        }

        // A renderer's materials, once (again if its mesh changes): which pass draws each (by its material's RenderType, as the
        // replacement shader picked them; anything on the Water layer drawn plain, the sea included), and its sub-mesh (a
        // material past the mesh's sub-meshes over its last one, as the camera drew them; a statically batched renderer's
        // materials one to one with its own sub-meshes, inside the batch's mesh).
        private void Prepare(FieldIndex.Entry e)
        {
            var r = e.R;
            Mesh mesh = null;
            if (r is MeshRenderer) { if (!e.Mf) e.Mf = r.GetComponent<MeshFilter>(); mesh = e.Mf ? e.Mf.sharedMesh : null; }
            else if (r is SkinnedMeshRenderer smr) mesh = smr.sharedMesh;
            e.Mesh = mesh;
            if (!mesh) { e.Draw = Array.Empty<int>(); e.Sub = Array.Empty<int>(); return; }
            r.GetSharedMaterials(_matTmp);
            bool batched = r.isPartOfStaticBatch;
            int subs = batched ? Math.Min(_matTmp.Count, mesh.subMeshCount) : _matTmp.Count, last = Math.Max(0, mesh.subMeshCount - 1);
            e.Draw = new int[subs];
            e.Sub = new int[subs];
            bool water = e.Layer == _waterLayer;
            for (int s = 0; s < subs; s++)
            {
                e.Draw[s] = water ? (_matTmp[s] ? 0 : -1) : KindOf(_matTmp[s]);
                e.Sub[s] = batched ? s : Math.Min(s, last);
            }
        }

        private int KindOf(Material m)
        {
            if (!m) return -1;
            if (_matKind.TryGetValue(m, out int k)) return k;
            string t = m.GetTag("RenderType", true, "");
            if (t == "Opaque" || t == "TreeOpaque" || t == "TreeBark") k = 0;
            else if (t == "TransparentCutout" || t == "TreeLeaf" || t == "TreeTransparentCutout")
            {
                // The replacement shader read the colour texture by either name the game uses, white when a material has
                // neither, and the threshold, 0.5 when it has none.
                var c = new Material(_tools) { name = "GraphicsOverhaul occlusion cut-out", hideFlags = HideFlags.HideAndDontSave };
                CopyTex(m, c, "_MainTex");
                CopyTex(m, c, "_MainTexture");
                c.SetFloat(IdCutoff, m.HasProperty(IdCutoff) ? m.GetFloat(IdCutoff) : 0.5f);
                k = _cut.Count;
                _cut.Add(c);
            }
            else k = -1;
            _matKind[m] = k;
            return k;
        }

        private static void CopyTex(Material from, Material to, string name)
        {
            bool has = from.HasProperty(name);
            var t = has ? from.GetTexture(name) : null;
            to.SetTexture(name, t ? t : Texture2D.whiteTexture);
            if (has) { var sc = from.GetTextureScale(name); var of = from.GetTextureOffset(name); to.SetVector(name + "_ST", new Vector4(sc.x, sc.y, of.x, of.y)); }
            else to.SetVector(name + "_ST", new Vector4(1f, 1f, 0f, 0f));
        }

        // Each loaded terrain over a tile from its own heightmap, into the stage the buffer draws to (the highest kept).
        private void Stamp(Vector4 box)
        {
            float x0 = box.x, z0 = box.y, side = box.z;
            foreach (var tt in _terrains)
            {
                var p = tt.P; var sz = tt.Size;
                if (p.x > x0 + side || p.z > z0 + side || p.x + sz.x < x0 || p.z + sz.z < z0) continue;
                var t = tt.T;
                if (!t || !t.isActiveAndEnabled || !tt.Td) continue;
                var hm = tt.Td.heightmapTexture;
                if (!hm) continue;
                _mpb.Clear();
                _mpb.SetTexture(IdTerrainHeight, hm);
                _mpb.SetVector(IdTerrainPos, new Vector4(p.x, p.y, p.z, tt.Td.heightmapResolution));
                _mpb.SetVector(IdTerrainSize, new Vector4(sz.x, sz.y, sz.z, sz.y / (32766f / 65535f)));
                _mpb.SetVector(IdTileBox, box);
                _cb.DrawProcedural(Matrix4x4.identity, _tools, PassStamp, MeshTopology.Triangles, 3, 1, _mpb);
            }
        }

        private static float Ease(float was, float now) => was + (now > was ? 0.5f : 0.1f) * (now - was);

        // The tile is in: copied from its stage into its slot and its kinds filled (what lies and falls there, from the weather
        // boxes near it, at its new top); shown (a new one), its times and counts, and the coarse listeners told.
        private void Finish(Job j, float now, Vector4 box)
        {
            var k = j.Key;
            int si = j.Slot, sx = si % AtlasTiles, sy = si / AtlasTiles;
            var vp = new Rect(sx * TileTexels, sy * TileTexels, TileTexels, TileTexels);
            _cb.SetRenderTarget(_atlas);
            _cb.SetViewport(vp);
            _cb.SetGlobalTexture(IdStage, _stage[k.Layer]);
            _cb.DrawProcedural(Matrix4x4.identity, _tools, PassCopy, MeshTopology.Triangles, 3);
            BindWeather(new Vector3(box.x + 0.5f * box.z, 0f, box.y + 0.5f * box.z), _cb);
            _cb.SetGlobalTexture(IdAtlas, _atlas);
            _cb.SetRenderTarget(_kinds);
            _cb.SetViewport(vp);
            _mpb.Clear();
            _mpb.SetVector(IdTileBox, box);
            _mpb.SetVector(IdKindSlot, new Vector4((float)sx / AtlasTiles, (float)sy / AtlasTiles, 1f / AtlasTiles, 0f));
            _cb.DrawProcedural(Matrix4x4.identity, _tools, PassKinds, MeshTopology.Triangles, 3, 1, _mpb);

            var s = _slots[si];
            if (_job[k.Layer] == j) _job[k.Layer] = null;
            if (j.New)
            {
                s.Reserved = false;
                // Another tile on the same wrapped index entry (64 tiles away) loses its place.
                var e = _indexPx[IndexOf(k)];
                if (e.r >= 0f && (e.b != k.X || e.a != k.Z)
                    && _where.TryGetValue(new Key { Layer = k.Layer, X = (int)e.b, Z = (int)e.a }, out int other) && other != si) Forget(other);
                if (s.Used && !s.Key.Equals(k)) Forget(si);
                s.Key = k; s.Used = true;
                _where[k] = si;
                SetIndex(k, si % AtlasTiles, si / AtlasTiles);
                int mi = FindMissing(k);
                if (mi >= 0) _missing.RemoveAt(mi);
                NewDrawn++;
            }
            // Marked by a load while it was drawn, drawn before the bodies were first listed (they may be in it) or before the
            // renderers were: again soon.
            s.DrawnAt = j.Dirtied || j.Unlisted || j.Partial ? -1e6f : now;
            s.WantedAt = now;
            MapSkipped = j.Skipped;
            LastTiles++;
            _tileN[k.Layer]++;
            _tileDraws[k.Layer] += j.Draws;
            _tileSlices[k.Layer] += j.Slices;
            if (k.Layer == 0) FineDrawn++;
            else
            {
                CoarseDrawn++;
                try { CoarseTileDrawn?.Invoke(k.X, k.Z, j.Fresh); }
                catch (Exception ex) { _log.LogWarning($"Occlusion: a coarse tile's listener failed ({ex.Message})"); }
            }
        }

        // ---------------------------------------------------------------- bodies

        // The scene's rigidbodies, every MoverListEvery s, a slice a frame (ListBudgetMs): a new one gets its box once.
        private void ListStep(float now)
        {
            if (_listing == null)
            {
                if (now - _bodiesAt <= MoverListEvery) return;
                _bodiesAt = now;
                _listing = UnityEngine.Object.FindObjectsByType<Rigidbody>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
                _listAt = 0;
                _bodiesNext.Clear();
                return;   // the find was this frame's share; the list is gone through from the next
            }
            double stop = _watch.Elapsed.TotalMilliseconds + ListBudgetMs;
            int done = 0;
            while (_listAt < _listing.Length)
            {
                if (done >= 32 && (done & 15) == 0 && _watch.Elapsed.TotalMilliseconds > stop) return;
                var rb = _listing[_listAt++];
                done++;
                if (!rb || ((1 << rb.gameObject.layer) & _charMask) != 0) continue;
                if (!_bodyOf.TryGetValue(rb, out var b))
                {
                    var tr = rb.transform;
                    b = new Body { Rb = rb, Tr = tr, Renderers = rb.GetComponentsInChildren<Renderer>(), LastPos = tr.position, LastAt = _simNow };
                    Shape(b);
                    _bodyOf[rb] = b;
                    if (b.HasBox) foreach (var r in b.Renderers) if (r) _bodyR.Add(r);   // the tiles leave it out (MapSkipMovers)
                }
                else if (_simNow - b.LastAt > 0.5f) { b.LastPos = b.Tr.position; b.LastAt = _simNow; }   // off a while, or far: where it is now
                if (b.HasBox) { b.Serial = _listSerial + 1; _bodiesNext.Add(b); }
            }
            (_bodies, _bodiesNext) = (_bodiesNext, _bodies);
            _bodiesNext.Clear();
            _listing = null;
            _bodiesListed = true;
            _listSerial++;
            if (_bodyOf.Count > 2 * _bodies.Count + 500)
            {
                var dead = new List<Rigidbody>();
                foreach (var kv in _bodyOf) if (!kv.Key) dead.Add(kv.Key);
                foreach (var d in dead) _bodyOf.Remove(d);
                _bodyR.RemoveWhere(r => !r);
            }
        }

        // The box round a body's renderers in its own space, once. Too small or too big (a building on a body): no box.
        // A renderer drawn only after the opaque queue (2500) shelters nothing: 1.2's lamp posts carry a transparent light cone
        // (LampPostLightCone, 10.2 x 8.7 x 10.2 m) that made each post's box a 10 m roof, so no rain or snow fell round a lamp
        // and the ground under it stayed dry (the weather agent's find, wxprecip-w2d).
        private readonly List<Material> _shapeMats = new List<Material>();
        private bool SeeThrough(Renderer r)
        {
            r.GetSharedMaterials(_shapeMats);
            foreach (var m in _shapeMats) if (m && m.renderQueue <= 2500) return false;
            return true;
        }

        private void Shape(Body b)
        {
            var w2l = b.Tr.worldToLocalMatrix;
            Vector3 lo = Vector3.positiveInfinity, hi = Vector3.negativeInfinity;
            bool any = false;
            foreach (var r in b.Renderers)
            {
                if (!r || r is ParticleSystemRenderer || r is TrailRenderer || r is LineRenderer) continue;
                if (((1 << r.gameObject.layer) & _charMask) != 0) continue;
                if (SeeThrough(r)) continue;
                var lbx = r.localBounds;
                var m = w2l * r.localToWorldMatrix;
                for (int i = 0; i < 8; i++)
                {
                    var c = lbx.center + Vector3.Scale(lbx.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
                    var q = m.MultiplyPoint3x4(c);
                    lo = Vector3.Min(lo, q); hi = Vector3.Max(hi, q);
                }
                any = true;
            }
            if (!any) return;
            var size = hi - lo;
            float big = Mathf.Max(size.x, Mathf.Max(size.y, size.z));
            var scale = b.Tr.lossyScale;
            float sc = Mathf.Max(Mathf.Abs(scale.x), Mathf.Max(Mathf.Abs(scale.y), Mathf.Abs(scale.z)));
            big *= sc;
            if (big > BodyMaxSize || big < BodyMinSize) return;
            b.Center = 0.5f * (lo + hi);
            b.Size = size;
            b.Box = Matrix4x4.TRS(b.Center, Quaternion.identity, b.Size);
            b.Reach = (b.Center.magnitude + 0.5f * size.magnitude) * sc;
            b.HasBox = true;
        }

        // Where the bodies are, and which move, while a camera has a dynamic layer: one in FarEvery of the listed bodies a frame,
        // and every frame those within NearMargin of a layer (the near set). The ones in a layer's reach are listed for it.
        // Without a dynamic layer nothing is tracked (the tiles leave bodies out by their renderers, wherever they are). A loop
        // over every body a frame cost 0.15 ms on 1.2 with 670 bodies and none near (gi2a-field: Mono's per-iteration cost), a
        // transform job over all of them 0.07 ms of waiting, up to 3.6 ms; a transform read is 0.2 us (fieldprof-a).
        private void Track(float now)
        {
            _simNow += Time.deltaTime;
            int every = Mathf.Max(1, FarEvery);
            _trackPhase = (_trackPhase + 1) % every;
            _near.Clear();
            if (_dynBoxes.Count == 0 || _bodies.Count == 0)
            {
                foreach (var b in _nearSet) { b.InNear = false; b.HasWorld = false; }
                _nearSet.Clear();
                return;
            }
            for (int i = _trackPhase; i < _bodies.Count; i += every)
            {
                var b = _bodies[i];
                if (b.InNear || !b.Rb) continue;
                var pos = b.Tr.position;
                See(b, pos, now);
                if (DynGap(pos) <= NearMargin) { b.InNear = true; _nearSet.Add(b); }
            }
            int frame = Time.frameCount;
            int still = Mathf.Max(1, StillEvery);
            for (int i = _nearSet.Count - 1; i >= 0; i--)
            {
                var b = _nearSet[i];
                if (still > 1 && b.HasWorld && b.Serial >= _listSerial && now - b.MovedAt > StillAfter && (i + frame) % still != 0)
                {
                    if (b.Inside) _near.Add(b);
                    continue;
                }
                Vector3 pos = default;
                float gap = float.MaxValue;
                bool keep = b.Rb && b.Serial >= _listSerial;   // a listing under way has marked the ones it reached _listSerial + 1
                if (keep) { pos = b.Tr.position; gap = DynGap(pos); keep = gap <= NearMargin; }
                if (!keep)
                {
                    b.InNear = false;
                    b.HasWorld = false;
                    _nearSet[i] = _nearSet[_nearSet.Count - 1];
                    _nearSet.RemoveAt(_nearSet.Count - 1);
                    continue;
                }
                bool moved = pos != b.LastPos;
                if (moved) b.MovedAt = now;
                See(b, pos, now);
                b.Inside = gap <= 0f;
                if (gap > 0f) continue;
                // Its box read again when it moved, and one frame in eight anyway (a turn on the spot); most bodies by a road
                // are parked (fieldcost-e: 268 bodies near the village's layer, 0.24 ms a frame reading every box).
                if (moved || !b.HasWorld || ((i + frame) & 7) == 0) { b.World = b.Tr.localToWorldMatrix * b.Box; b.HasWorld = true; }
                _near.Add(b);
            }
        }

        // How far past every dynamic layer's reach a point is on the ground (negative inside one).
        private float DynGap(Vector3 p)
        {
            float g = float.MaxValue;
            for (int k = 0; k < _dynBoxes.Count; k++)
            {
                var d = _dynBoxes[k];
                float e = Mathf.Max(Mathf.Abs(p.x - d.x), Mathf.Abs(p.z - d.y)) - d.z;
                if (e < g) g = e;
            }
            return g;
        }

        // A body looked at: where it is, and whether it moves (speed from the transform: on a network client a remote body's
        // velocity reads 0).
        private void See(Body b, Vector3 pos, float now)
        {
            float dt = Mathf.Max(1e-3f, _simNow - b.LastAt);
            float speed = (pos - b.LastPos).magnitude / dt;
            if (speed > MoverSpeed && speed < 200f) b.MovingUntil = now + MovingHold;
            b.LastPos = pos;
            b.LastAt = _simNow;
        }

        // The camera's dynamic layer: every body within DynSide/2 (and 15 m) as its box from above; the moving ones twice.
        private void DrawDynamic(Camera cam, View v, float now)
        {
            if (!v.Dyn)
            {
                int res = Mathf.RoundToInt(DynSide / (FineTile / TileTexels));
                v.Dyn = new RenderTexture(res, res, 0, RenderTextureFormat.ARGBFloat)
                { name = "GraphicsOverhaul occlusion bodies", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
                v.Dyn.Create();
                v.DynSum = float.NaN;
            }
            float half = 0.5f * DynSide;
            float cx = v.DynC.x, cz = v.DynC.y;
            int np = 0, nm = 0;
            foreach (var b in _near)
            {
                var pos = b.LastPos;   // looked at this frame (Track)
                if (Mathf.Abs(pos.x - cx) > half + 15f || Mathf.Abs(pos.z - cz) > half + 15f) continue;
                var m = b.World;
                if (now < b.MovingUntil) { if (nm < _moving.Length) _moving[nm++] = m; }
                else if (np < _parked.Length) _parked[np++] = m;
            }
            DynBodies = np + nm;
            var box = new Vector4(cx - half, cz - half, DynSide, 1f);
            // Nothing moved since the last draw (the same box, the same bodies where they were): the layer as it is. A buffer's
            // run costs about 0.13 ms however little it draws (gi2a-field), so a still scene draws nothing.
            float sum = box.x * 1.7f + box.y * 2.3f + np * 101f + nm * 1009f;
            for (int i = 0; i < np; i++) sum += Sig(_parked[i]);
            for (int i = 0; i < nm; i++) sum += 3.1f * Sig(_moving[i]);
            v.DynBox = box;
            v.DynReady = true;
            if (sum == v.DynSum && v.Dyn.IsCreated()) return;
            v.DynSum = sum;
            _cb.SetRenderTarget(v.Dyn);
            _cb.ClearRenderTarget(false, true, new Color(-1e4f, -1e4f, -1e4f, -1e4f));
            _cb.SetGlobalVector(IdDynDraw, box);   // the shader places each box from it (no camera matrices)
            // The data goes in through the buffer itself, so each camera's draw reads its own bodies.
            if (np > 0) { _cb.SetBufferData(_parkedBuf, _parked, 0, 0, np); _cb.DrawProcedural(Matrix4x4.identity, _tools, PassParked, MeshTopology.Triangles, 36, np, _parkedMpb); }
            if (nm > 0) { _cb.SetBufferData(_movingBuf, _moving, 0, 0, nm); _cb.DrawProcedural(Matrix4x4.identity, _tools, PassMoving, MeshTopology.Triangles, 36, nm, _movingMpb); }
            _frameDraws += 3;   // run with the frame's buffer, at the end of the update
        }

        private static float Sig(in Matrix4x4 m) => m.m03 + 1.3f * m.m13 + 1.7f * m.m23 + 5f * (m.m00 + 2f * m.m02 + 3f * m.m11 + 4f * m.m20 + 6f * m.m22);

        private static void Free(View v)
        {
            if (v.Dyn) { v.Dyn.Release(); UnityEngine.Object.Destroy(v.Dyn); }
        }

        // ---------------------------------------------------------------- the cost report (the self-test's)

        private enum Part { Total, Weather, Census, List, Track, Dynamic, Want, Piece, Record, Run, Finish, Index, Sync, Count }
        private readonly long[] _ticks = new long[(int)Part.Count];
        private readonly double[] _partWorst = new double[(int)Part.Count];
        private readonly int[] _pieceN = new int[2], _tileN = new int[2];
        private readonly long[] _drawN = new long[2], _lookN = new long[2], _tileDraws = new long[2], _tileSlices = new long[2];
        private readonly double[] _pieceSum = new double[2], _pieceMax = new double[2];
        private int _costFrames, _costPiecesMax, _costTilesMax;
        private double _costWorst;

        private void Add(Part p, long from)
        {
            long d = Stopwatch.GetTimestamp() - from;
            _ticks[(int)p] += d;
            double ms = d * 1000.0 / Stopwatch.Frequency;
            if (ms > _partWorst[(int)p]) _partWorst[(int)p] = ms;
        }

        /// <summary>The self-test's: the cost report starts over.</summary>
        public void ResetCosts()
        {
            Array.Clear(_ticks, 0, _ticks.Length);
            Array.Clear(_partWorst, 0, _partWorst.Length);
            Array.Clear(_pieceN, 0, 2); Array.Clear(_pieceSum, 0, 2); Array.Clear(_pieceMax, 0, 2); Array.Clear(_tileN, 0, 2);
            Array.Clear(_drawN, 0, 2); Array.Clear(_lookN, 0, 2); Array.Clear(_tileDraws, 0, 2); Array.Clear(_tileSlices, 0, 2);
            _costFrames = _costPiecesMax = _costTilesMax = 0;
            _costWorst = 0;
        }

        /// <summary>The self-test's: where the update's time went since ResetCosts (ms a frame, mean and worst), the slices and
        /// tiles drawn per layer, what a tile took, the renderers listed and the bodies.</summary>
        public string CostReport()
        {
            double f = Math.Max(1, _costFrames), k = 1000.0 / Stopwatch.Frequency;
            string P(Part p) => $"{_ticks[(int)p] * k / f:0.000}/{_partWorst[(int)p]:0.00}";
            string L(int l) => (_pieceN[l] == 0 ? "none" : $"{_pieceN[l]} slices, mean {_pieceSum[l] / _pieceN[l]:0.000} ms, worst {_pieceMax[l]:0.00} ms, " +
                                $"{_drawN[l]} draws of {_lookN[l]} renderers met") +
                               (_tileN[l] == 0 ? "" : $"; {_tileN[l]} tiles, {(double)_tileDraws[l] / _tileN[l]:0} draws and {(double)_tileSlices[l] / _tileN[l]:0.0} slices a tile");
            return $"{_costFrames} frames, worst {_costWorst:0.00} ms, most slices in a frame {_costPiecesMax}, most tiles {_costTilesMax}; " +
                   $"mean/worst ms: total {P(Part.Total)}, weather {P(Part.Weather)}, renderers listed {P(Part.Census)}, bodies list {P(Part.List)}, " +
                   $"track {P(Part.Track)}, dynamic {P(Part.Dynamic)} ({_dynViews} layers), want {P(Part.Want)}, slices {P(Part.Piece)} (record {P(Part.Record)}, run " +
                   $"{P(Part.Run)}, finish {P(Part.Finish)}), index {P(Part.Index)}{(ProbeSync ? $", an empty run before it {P(Part.Sync)}" : "")}; the frame's run {_runFixedMs * 1000f:0} us and {_runUs:0.00} us a draw; fine: {L(0)}; coarse: {L(1)}; " +
                   $"renderers {_rends.Entries} listed in {_rends.Cells} cells (first find {_rends.FindMs:0.0} ms, {_rends.Found} found{(_rends.Ready ? "" : ", still listing")}; {_rends.NewRoots} new roots walked), " +
                   $"{_matKind.Count} materials ({_cut.Count - 1} cut out); bodies {_bodies.Count}, {_nearSet.Count} looked at every frame, {_near.Count} in a dynamic layer's reach";
        }

        public void Dispose()
        {
            try { Unwatch(); } catch { }
            _bind?.Dispose();
            SceneManager.sceneLoaded -= _onSceneLoaded;
            SceneManager.sceneUnloaded -= _onSceneUnloaded;
            ModWorld.Loaded -= _onWorld;
            Shader.SetGlobalVector(IdOn, Vector4.zero);
            Shader.SetGlobalVector(IdDynBox, Vector4.zero);
            foreach (var v in _views.Values) Free(v);
            _views.Clear();
            if (_atlas) { _atlas.Release(); UnityEngine.Object.Destroy(_atlas); }
            if (_kinds) { _kinds.Release(); UnityEngine.Object.Destroy(_kinds); }
            if (_compose) { _compose.Release(); UnityEngine.Object.Destroy(_compose); }
            if (_index) UnityEngine.Object.Destroy(_index);
            if (_tools) UnityEngine.Object.Destroy(_tools);
            _parkedBuf?.Release(); _movingBuf?.Release();
            foreach (var st in _stage) if (st) { st.Release(); UnityEngine.Object.Destroy(st); }
            foreach (var c in _cut) if (c) UnityEngine.Object.Destroy(c);
            _cb.Release();
            _syncCb?.Release();
        }
    }
}
