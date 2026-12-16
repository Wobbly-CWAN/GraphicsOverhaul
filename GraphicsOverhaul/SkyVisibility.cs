// Graphics Overhaul: how much of the sky each point sees, from the top-down height field (the lighting plan's step 2a, first
// slice; world-representation.md 3.1). The linear compose multiplies the sky's share of the ambient by it (Linear.shader,
// SkyVis.cginc), so a house the game doesn't seal, a covered street, a deck and a valley floor get darker by what's over and
// round them, in the one lighting system: nothing switches at a door. Under cover the height field gives no sky at all (D72,
// the owner: interiors lit through their windows, tunnels from their ends, no fake ambient); the sky through the openings
// comes later from the interior and tunnel probes (strategy.md step 6), which take the compose's sky input per pixel
// (GO_SkyLight). It never stands down inside the game's ambient areas.
//
// It rides on the occlusion field's coarse tiles (Occlusion.cs: 256 m at 2 m a texel, out to about 512 m round each camera),
// keeping only those round the cameras the linear path runs on (no fine tiles, no dynamic layer). When the field draws a
// coarse tile, SkyVis.compute marches the horizon over it once (16 directions, 16 log steps out to 256 m) into a slot of its
// own atlas; when the tile is new or a load changed it, the 8 round it are queued again (it may stand on their horizon). A pixel then costs a
// read of a small index and a 2 x 2 footprint of one 8-byte texture. Nothing marches per frame or per pixel.
// At a building's edge a 2 x 2 read of 2 m texels straddles the wall and can't tell a room from the street outside it, so
// there, within FineTo of the camera, the cover test is made again on the field's fine tiles (0.25 m): it asks the field for
// them round each camera it runs on (KeepNear, no dynamic layer), and the compose reads them only where a read's tops step.
// Holes (by design for this slice): the field has one layer and can't see windows or tell a canopy from a roof, so whatever is
// under the top (a room, a deck, a tree's crown if the capture drew it solid) gets no sky until the probes come; past the
// coarse tiles (about 500 m out) the sky reads open, faded in from FadeFrom.
using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Logging;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GraphicsOverhaul
{
    internal sealed class SkyVisibility : IDisposable
    {
        // ---- tunables
        public bool Enabled = true;
        public float Strength = 1f;            // 0 to 1, a lerp from none
        public int Directions = 16, Steps = 16;
        public float Reach = 256f;             // the horizon march's reach (m)
        public float CoverDrop = 3f;           // a cover ends where the top falls this far below it (m): a roof's or a deck's edge
        public float EdgeSky = 0f;             // under cover, the share of the sky seen under the cover's edge to put back: 0 by
                                               // D72 (covered points get no sky from the height field); for comparing looks
        public float FlatCover = 250f;         // a cover whose edge is this far or further (m) isn't one: the sea, a pond
        public float Slack = 0.5f;             // how far under a texel's top a point still counts as on it (m)
        public float SlackPerMetre = 0.005f;   // and more with the distance from the camera, where the terrain's LOD strays
        public float WallOffset = 3f;          // walls read the column this far out along their normal (m)
        public float FadeFrom = 320f, FadeTo = 480f;   // toward the coarse tiles' edge (512 m) the product fades to open
        public float Row0Up = -1f;             // as the wetness's: row 0 of the camera's targets is the bottom of the view
        public int RecomputePerFrame = 1;      // tiles recomputed a frame for a neighbour or a tile found without one
        /// <summary>More samples at buildings' edges: where a read's 2 x 2 tops step by more than FineStep (m), within FineTo of
        /// the camera (faded out from FineFrom), the cover test is made again on the field's fine tiles, which it asks the
        /// field to keep within FineKeep of each camera it runs on.</summary>
        public bool Fine = true;
        public float FineStep = 1.5f, FineFrom = 16f, FineTo = 22f, FineKeep = 28f;
        /// <summary>How the fine read rebuilds a building's edge from the texels round it (SkyVis.cginc GO_SkyFineEdge): 0 the
        /// 2 x 2 blend of their answers (a wall at an angle to the map leaks a half-open band inside it), 1 the 2 x 2 edge,
        /// 2 the 4 x 4 edge (a cubic B-spline over the answers, sharpened across the edge by FineSharp).</summary>
        public int FineEdge = 2;
        public float FineSharp = 4f;
        /// <summary>The camera-side shift (the cheap path): each read moved toward the camera by this many texels, fine and
        /// coarse, so a wall's staircase falls on its far side, which the wall hides. 0 off. It fails looking into a room
        /// from outside (the floor by the window reads toward the opening).</summary>
        public float CameraSideFine = 0f, CameraSideCoarse = 0f;
        /// <summary>The self-test's: the compose writes, in place of the surfaces' light, 1 the visibility, 2 the field's own
        /// open share, 3 the open share it used (the interior probes may have closed it).</summary>
        public int DebugView = 0;

        // ---- the self-test's
        /// <summary>Tile computes since load.</summary>
        public int Computed { get; private set; }
        /// <summary>Tiles with a computed product now.</summary>
        public int Tiles => _where.Count;
        /// <summary>The last update's main-thread time (ms), the dispatches included.</summary>
        public double LastUpdateMs { get; private set; }

        private const int SlotSide = OcclusionFeature.TileTexels + 2, Across = 10, IndexSide = 64;

        private readonly ManualLogSource _log;
        private readonly SkyFeature _sky;
        private readonly LightingFeature _lighting;
        private readonly OcclusionFeature _occ;
        private readonly ModCameraHook _bind;
        private readonly Func<Camera, bool> _keep;
        private readonly Action<Camera, List<Vector3>> _keepNear;
        private readonly Action<WorldKind> _onWorld;
        private readonly CommandBuffer _cb = new CommandBuffer { name = "GraphicsOverhaul sky visibility" };
        private readonly System.Diagnostics.Stopwatch _watch = new System.Diagnostics.Stopwatch();
        private RenderTexture _data, _standIn;
        private Texture2D _index;
        private Color[] _indexPx;
        private bool _indexDirty, _failed, _warned;
        private int _kMarch = -1, _kProbe = -1, _cycle;

        private sealed class Slot { public bool Used; public (int X, int Z) Key; public float WantedAt, ComputedAt; }
        private readonly Slot[] _slots = new Slot[Across * Across];
        private readonly Dictionary<(int X, int Z), int> _where = new Dictionary<(int, int), int>();
        private readonly Dictionary<(int X, int Z), bool> _drawn = new Dictionary<(int, int), bool>();   // this frame's draws: new or marked
        private readonly HashSet<(int X, int Z)> _stale = new HashSet<(int, int)>();
        private readonly List<((int X, int Z) Key, float Dist)> _missing = new List<((int, int), float)>();
        private readonly Vector4[] _nb = new Vector4[9];

        private static readonly int IdIndex = Shader.PropertyToID("_GOSkyVisIndex"), IdData = Shader.PropertyToID("_GOSkyVisData"),
            IdOn = Shader.PropertyToID("_GOSkyVisOn"), IdGrid = Shader.PropertyToID("_GOSkyVisGrid"), IdCover = Shader.PropertyToID("_GOSkyVisCover"),
            IdFade = Shader.PropertyToID("_GOSkyVisFade"), IdCam = Shader.PropertyToID("_GOSkyVisCam"), IdRight = Shader.PropertyToID("_GOSkyVisRight"),
            IdUp = Shader.PropertyToID("_GOSkyVisUp"), IdFwd = Shader.PropertyToID("_GOSkyVisFwd"), IdClip = Shader.PropertyToID("_GOSkyVisClip"),
            IdOccAtlas = Shader.PropertyToID("_GOSkyOccAtlas"), IdNb = Shader.PropertyToID("_GOSkyNb"), IdTile = Shader.PropertyToID("_GOSkyTile"),
            IdMarch = Shader.PropertyToID("_GOSkyMarch"), IdOutBox = Shader.PropertyToID("_GOSkyOut"), IdOut = Shader.PropertyToID("_GOSkyVisOut"),
            IdProbePos = Shader.PropertyToID("_GOSkyProbePos"), IdProbeNrm = Shader.PropertyToID("_GOSkyProbeNrm"),
            IdProbeOut = Shader.PropertyToID("_GOSkyProbeOut"), IdProbeCount = Shader.PropertyToID("_GOSkyProbeCount"),
            IdFineAtlas = Shader.PropertyToID("_GOSkyFineAtlas"), IdFineIndex = Shader.PropertyToID("_GOSkyFineIndex"),
            IdFine = Shader.PropertyToID("_GOSkyFine"), IdFineFade = Shader.PropertyToID("_GOSkyFineFade"), IdEdge = Shader.PropertyToID("_GOSkyEdge");

        public SkyVisibility(BaseUnityPlugin mod, ManualLogSource log, SkyFeature sky, LightingFeature lighting, OcclusionFeature occ)
        {
            _log = log;
            _sky = sky;
            _lighting = lighting;
            _occ = occ;
            for (int i = 0; i < _slots.Length; i++) _slots[i] = new Slot();
            _keep = Wants;
            _occ.KeepCoarse.Add(_keep);
            _keepNear = (c, discs) =>
            {
                if (!Fine || !Wants(c)) return;
                var p = c.transform.position;
                discs.Add(new Vector3(p.x, p.z, FineKeep));
            };
            _occ.KeepNear.Add(_keepNear);
            _occ.CoarseTileDrawn += OnDrawn;
            _onWorld = k => Clear();
            ModWorld.Loaded += _onWorld;
            // Before the lighting (-10) and the AO's compose (-5) record: the product and this camera's place into the globals
            // SkyVis.cginc reads.
            _bind = ModCameras.OnBeforeRender(mod, "sky visibility", Bind, -12);
            ModConsole.Add(mod, "skyvis", Usage, Command);
        }

        private const string Usage = "skyvis: the sky's visibility from the height field (step 2a, with linear lighting on). " +
                                     "skyvis <on|off>. skyvis strength <0 to 1>. skyvis debug <on|off>: the surfaces show it as grey. " +
                                     "skyvis edge <0 to 1>: the sky under a cover's edge put back (0, no sky under cover, is D72's).";

        private void Command(ConsoleCall call)
        {
            var a = call.Args;
            if (a.Count == 0)
            {
                var cam = ModCameras.All.Count > 0 ? ModCameras.All[0].Camera : null;
                call.Reply($"Sky visibility {(Enabled ? "on" : "off")}{(Ready ? "" : " (not ready: " + (_failed ? "failed" : "no compute shader") + ")")}, " +
                           $"strength {Strength:0.##}; {Tiles} tiles computed ({Computed} computes), {_stale.Count} queued; " +
                           $"{(cam && Wants(cam) ? "running on player 1's view" : "not running on player 1's view (linear lighting off, handed to the game, or a sealed room)")}.");
                return;
            }
            switch (a[0].ToLowerInvariant())
            {
                case "on": case "off": Enabled = a[0] == "on"; call.Reply($"Sky visibility {a[0]}."); break;
                case "strength":
                    if (a.Count < 2 || !call.TryFloat(1, out float v) || v < 0f || v > 1f) { call.Error("skyvis strength <0 to 1>"); return; }
                    Strength = v; call.Reply($"Strength {v:0.##}."); break;
                case "edge":
                    if (a.Count < 2 || !call.TryFloat(1, out float ev) || ev < 0f || ev > 1f) { call.Error("skyvis edge <0 to 1>"); return; }
                    EdgeSky = ev; call.Reply($"Sky under a cover's edge {ev:0.##}."); break;
                case "debug":
                    if (a.Count < 2 || !(a[1] == "on" || a[1] == "off")) { call.Error("skyvis debug <on|off>"); return; }
                    DebugView = a[1] == "on" ? 1 : 0; call.Reply($"Debug view {a[1]}."); break;
                default: call.Error(Usage); break;
            }
        }

        /// <summary>The compute shader is loaded and the field hasn't failed.</summary>
        public bool Ready
        {
            get
            {
                if (_failed || _occ.Failed || !_sky.SkyVisCompute || !SystemInfo.supportsComputeShaders) return false;
                if (_kMarch < 0)
                {
                    var cs = _sky.SkyVisCompute;
                    if (!cs.HasKernel("CSMarch") || !cs.HasKernel("CSProbe")) { _failed = true; return false; }
                    _kMarch = cs.FindKernel("CSMarch");
                    _kProbe = cs.FindKernel("CSProbe");
                }
                return true;
            }
        }

        /// <summary>A camera gets the product where the linear path ran on it lately (its compose is the one that reads it),
        /// except in a sealed room: the sky's light there is 0 whatever the field says (Lighting.SealedOf, D72).</summary>
        public bool Wants(Camera c) => Enabled && c && Ready && _lighting.LinearRan(c) && _lighting.SealedOf(c) < 1f;

        /// <summary>The field is bound for a camera (as Bind does it) and the tile under the camera is computed, so the compose's
        /// open share round it is real (before that every point reads as open). The interior probes' per pixel reflections
        /// hang on it.</summary>
        public bool Covers(Camera c)
        {
            if (!Wants(c) || Strength <= 0.001f || !_data || !_index || _where.Count == 0) return false;   // at 0 every point reads open
            var p = c.transform.position;
            float side = _occ.CoarseTile;
            return _where.ContainsKey((Mathf.FloorToInt(p.x / side), Mathf.FloorToInt(p.z / side)));
        }

        /// <summary>The field's read (GO_SkyVisCore) bound for a compute kernel, recorded into cb: the interior probes' relight
        /// asks it whether each probe's hits are out in the open or under cover. Without a field yet the read is off (every
        /// point open, not found) and stand-ins are bound, so the kernel still runs. True when the field is real. fineAt: the
        /// camera, round which the fine tops are read.</summary>
        public bool BindCompute(CommandBuffer cb, ComputeShader cs, int kernel, Vector3 fineAt)
        {
            bool ok = Enabled && Ready && _data && _index && _where.Count > 0;
            if (ok && _indexDirty) { _index.SetPixels(_indexPx); _index.Apply(false); _indexDirty = false; }
            if (!ok && !_standIn)
            {
                _standIn = new RenderTexture(new RenderTextureDescriptor(1, 1, GraphicsFormat.R32G32_UInt, 0) { msaaSamples = 1 })
                { name = "GraphicsOverhaul sky visibility stand-in", hideFlags = HideFlags.HideAndDontSave };
                _standIn.Create();
            }
            cb.SetComputeTextureParam(cs, kernel, IdIndex, ok ? (Texture)_index : Texture2D.blackTexture);
            cb.SetComputeTextureParam(cs, kernel, IdData, ok ? _data : _standIn);
            cb.SetComputeVectorParam(cs, IdOn, ok ? new Vector4(1f, 1f, 0f, 0f) : Vector4.zero);
            cb.SetComputeVectorParam(cs, IdGrid, Grid());
            cb.SetComputeVectorParam(cs, IdCover, Cover());
            cb.SetComputeTextureParam(cs, kernel, IdFineAtlas, FineAtlasOr());
            cb.SetComputeTextureParam(cs, kernel, IdFineIndex, FineIndexOr());
            cb.SetComputeVectorParam(cs, IdFine, ok ? FineParams() : Vector4.zero);
            cb.SetComputeVectorParam(cs, IdFineFade, FineFade(fineAt));
            cb.SetComputeVectorParam(cs, IdEdge, Edge(false));   // the probes' hits aren't a view: no camera-side shift
            return ok;
        }

        private void OnDrawn(int x, int z, bool fresh) => _drawn[(x, z)] = (_drawn.TryGetValue((x, z), out bool was) && was) || fresh;

        // ---------------------------------------------------------------- every frame

        /// <summary>Every frame, after the occlusion field's update: computes the tiles it just drew, then one queued tile.</summary>
        public void Update()
        {
            _watch.Restart();
            try { Step(); }
            catch (Exception e)
            {
                _log.LogWarning($"Sky visibility: failed ({e.GetType().Name}: {e.Message}); the sky's light stays as it was");
                _failed = true;
            }
            LastUpdateMs = _watch.Elapsed.TotalMilliseconds;
        }

        private void Step()
        {
            if (!Ready) { _drawn.Clear(); return; }
            float now = Time.unscaledTime;
            _missing.Clear();
            bool any = false;
            foreach (var mc in ModCameras.All)
            {
                var cam = mc.Camera;
                if (!Wants(cam)) continue;
                any = true;
                MarkWanted(cam.transform.position, now);
            }
            if (!any)
            {
                // Drawn while nobody needs it: a tile already computed is stale; the rest is found missing when it's wanted.
                foreach (var kv in _drawn) if (_where.ContainsKey(kv.Key)) _stale.Add(kv.Key);
                _drawn.Clear();
                return;
            }
            Setup();
            int done = 0;
            foreach (var kv in _drawn)
            {
                var k = kv.Key;
                if (Compute(k, now)) { done++; _stale.Remove(k); }
                // A new or changed tile may stand on its neighbours' horizons; the age refresh (likely unchanged) doesn't queue them.
                if (!kv.Value) continue;
                for (int dz = -1; dz <= 1; dz++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        var nk = (k.X + dx, k.Z + dz);
                        if ((dx != 0 || dz != 0) && _where.ContainsKey(nk) && !_drawn.ContainsKey(nk)) _stale.Add(nk);
                    }
            }
            _drawn.Clear();
            // Nothing new this frame: a tile in range the field has but this hasn't computed (nearest first), else a stale one.
            for (int n = 0; done == 0 && n < RecomputePerFrame; n++)
            {
                if (_missing.Count > 0)
                {
                    _missing.Sort((a, b) => a.Dist.CompareTo(b.Dist));
                    var k = _missing[0].Key;
                    _missing.RemoveAt(0);
                    if (Compute(k, now)) _stale.Remove(k);
                }
                else if (_stale.Count > 0)
                {
                    (int X, int Z) pick = default;
                    foreach (var k in _stale) { pick = k; break; }
                    _stale.Remove(pick);
                    if (_where.ContainsKey(pick)) Compute(pick, now);
                }
            }
            if (_indexDirty) { _index.SetPixels(_indexPx); _index.Apply(false); _indexDirty = false; }
        }

        // The coarse tiles round a camera, as the occlusion field wants them: computed ones are marked wanted, drawn ones without
        // a product are listed missing with their distance.
        private void MarkWanted(Vector3 p, float now)
        {
            float side = _occ.CoarseTile, r = _occ.CoarseRadius;
            int x0 = Mathf.FloorToInt((p.x - r) / side), x1 = Mathf.FloorToInt((p.x + r) / side);
            int z0 = Mathf.FloorToInt((p.z - r) / side), z1 = Mathf.FloorToInt((p.z + r) / side);
            for (int x = x0; x <= x1; x++)
                for (int z = z0; z <= z1; z++)
                {
                    var k = (x, z);
                    if (_where.TryGetValue(k, out int si)) { _slots[si].WantedAt = now; continue; }
                    if (!_occ.CoarseSlot(x, z, out _, out _) || _drawn.ContainsKey(k)) continue;
                    float cx = (x + 0.5f) * side, cz = (z + 0.5f) * side;
                    float d = Mathf.Max(0f, Mathf.Max(Mathf.Abs(cx - p.x), Mathf.Abs(cz - p.z)) - 0.5f * side);
                    int found = -1;
                    for (int i = 0; i < _missing.Count; i++) if (_missing[i].Key.Equals(k)) { found = i; break; }
                    if (found < 0) _missing.Add((k, d));
                    else if (d < _missing[found].Dist) _missing[found] = (k, d);
                }
        }

        private void Setup()
        {
            if (!_data)
            {
                if (!SystemInfo.IsFormatSupported(GraphicsFormat.R32G32_UInt, FormatUsage.LoadStore))
                {
                    if (!_warned) { _warned = true; _log.LogWarning("Sky visibility: this card can't write R32G32_UInt from a compute shader; off"); }
                    _failed = true;
                    return;
                }
                var d = new RenderTextureDescriptor(Across * SlotSide, Across * SlotSide, GraphicsFormat.R32G32_UInt, 0)
                { enableRandomWrite = true, msaaSamples = 1, useMipMap = false, autoGenerateMips = false };
                _data = new RenderTexture(d) { name = "GraphicsOverhaul sky visibility", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
                _data.Create();
                foreach (var s in _slots) s.Used = false;
                _where.Clear();
            }
            if (!_index)
            {
                _index = new Texture2D(IndexSide, IndexSide, TextureFormat.RGBAFloat, false, true)
                { name = "GraphicsOverhaul sky visibility index", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
                _indexPx = new Color[IndexSide * IndexSide];
                for (int i = 0; i < _indexPx.Length; i++) _indexPx[i] = new Color(-1f, -1f, 0f, 0f);
                _indexDirty = true;
            }
        }

        // Everything forgotten (a new world: the same tile numbers are another place).
        private void Clear()
        {
            foreach (var s in _slots) s.Used = false;
            _where.Clear();
            _stale.Clear();
            _drawn.Clear();
            if (_indexPx != null) { for (int i = 0; i < _indexPx.Length; i++) _indexPx[i] = new Color(-1f, -1f, 0f, 0f); _indexDirty = true; }
        }

        private static int Wrap(int v) => ((v % IndexSide) + IndexSide) % IndexSide;

        private void SetIndex((int X, int Z) k, int si)
        {
            int i = Wrap(k.Z) * IndexSide + Wrap(k.X);
            if (si < 0)
            {
                // Clearing: only if the entry is still this tile's.
                if (_indexPx[i].b != k.X || _indexPx[i].a != k.Z) return;
                _indexPx[i] = new Color(-1f, -1f, 0f, 0f);
            }
            else _indexPx[i] = new Color(si % Across, si / Across, k.X, k.Z);
            _indexDirty = true;
        }

        // The tile's slot: its own, else a free one, else the one wanted longest ago (never one wanted this frame).
        private int SlotFor((int X, int Z) k, float now)
        {
            if (_where.TryGetValue(k, out int si)) return si;
            int lru = -1; float oldest = float.MaxValue;
            for (int i = 0; i < _slots.Length; i++)
            {
                var s = _slots[i];
                if (!s.Used) return i;
                if (s.WantedAt < now && s.WantedAt < oldest) { oldest = s.WantedAt; lru = i; }
            }
            if (lru >= 0)
            {
                var s = _slots[lru];
                _where.Remove(s.Key);
                _stale.Remove(s.Key);
                SetIndex(s.Key, -1);
                s.Used = false;
            }
            return lru;
        }

        // One tile's march, into its slot: executed now, or recorded into a buffer the caller runs (the self-test's timing).
        private bool Compute((int X, int Z) k, float now, CommandBuffer into = null)
        {
            if (!_data || !_occ.Atlas || !_occ.CoarseSlot(k.X, k.Z, out _, out _)) return false;
            int si = SlotFor(k, now);
            if (si < 0) return false;
            for (int dz = -1; dz <= 1; dz++)
                for (int dx = -1; dx <= 1; dx++)
                    _nb[(dz + 1) * 3 + dx + 1] = _occ.CoarseSlot(k.X + dx, k.Z + dz, out int sx, out int sy) ? new Vector4(sx, sy, 0f, 0f) : new Vector4(-1f, -1f, 0f, 0f);
            var cs = _sky.SkyVisCompute;
            var cb = into ?? _cb;
            if (into == null) cb.Clear();
            float side = _occ.CoarseTile, texel = side / OcclusionFeature.TileTexels;
            cb.SetComputeTextureParam(cs, _kMarch, IdOccAtlas, _occ.Atlas);
            cb.SetComputeTextureParam(cs, _kMarch, IdOut, _data);
            cb.SetComputeVectorArrayParam(cs, IdNb, _nb);
            cb.SetComputeVectorParam(cs, IdTile, new Vector4(k.X * side, k.Z * side, side, texel));
            cb.SetComputeVectorParam(cs, IdMarch, new Vector4(Mathf.Clamp(Directions, 4, 32), Mathf.Clamp(Steps, 4, 32), Reach, CoverDrop));
            cb.SetComputeVectorParam(cs, IdOutBox, new Vector4((si % Across) * SlotSide, (si / Across) * SlotSide, SlotSide, OcclusionFeature.TileTexels));
            cb.DispatchCompute(cs, _kMarch, (SlotSide + 7) / 8, (SlotSide + 7) / 8, 1);
            if (into == null) { Graphics.ExecuteCommandBuffer(cb); cb.Clear(); }
            var s = _slots[si];
            s.Used = true; s.Key = k; s.ComputedAt = now; s.WantedAt = Mathf.Max(s.WantedAt, now);
            _where[k] = si;
            SetIndex(k, si);
            Computed++;
            return true;
        }

        private Vector4 Grid() => new Vector4(_occ.CoarseTile, _occ.CoarseTile / OcclusionFeature.TileTexels, SlotSide, WallOffset);
        private Vector4 On() => new Vector4(1f, Mathf.Clamp01(Strength), DebugView, 0f);
        private Vector4 Cover() => new Vector4(Slack, FlatCover, Mathf.Clamp01(EdgeSky), SlackPerMetre);
        private bool FineReady => Fine && _occ.Atlas && _occ.Index;
        private Vector4 FineParams() => FineReady
            ? new Vector4(1f, _occ.FineTile / OcclusionFeature.TileTexels, OcclusionFeature.TileTexels, FineStep) : Vector4.zero;
        private Vector4 FineFade(Vector3 p) => new Vector4(p.x, p.z, FineFrom, Mathf.Max(FineTo, FineFrom + 0.1f));
        private Vector4 Edge(bool view) => new Vector4(Mathf.Clamp(FineEdge, 0, 2), view ? Mathf.Max(0f, CameraSideFine) : 0f,
                                                       view ? Mathf.Max(0f, CameraSideCoarse) : 0f, Mathf.Max(1f, FineSharp));
        // A 1 x 1 stand-in where the field's textures aren't there, so a kernel that declares them still runs.
        private Texture FineAtlasOr() => FineReady ? (Texture)_occ.Atlas : Texture2D.blackTexture;
        private Texture FineIndexOr() => FineReady ? (Texture)_occ.Index : Texture2D.blackTexture;

        // ---------------------------------------------------------------- per camera

        private void Bind(ModCamera mc)
        {
            var cam = mc.Camera;
            if (!cam || !Enabled || !Ready || !_data || !_index || _where.Count == 0)
            {
                Shader.SetGlobalVector(IdOn, Vector4.zero);
                return;
            }
            Shader.SetGlobalTexture(IdIndex, _index);
            Shader.SetGlobalTexture(IdData, _data);
            Shader.SetGlobalVector(IdOn, On());
            Shader.SetGlobalVector(IdGrid, Grid());
            Shader.SetGlobalVector(IdCover, Cover());
            var tr = cam.transform;
            var P = cam.projectionMatrix;
            var pos = tr.position;
            Shader.SetGlobalVector(IdFade, new Vector4(pos.x, pos.z, FadeFrom, FadeTo));
            Shader.SetGlobalVector(IdCam, new Vector4(pos.x, pos.y, pos.z, SystemInfo.usesReversedZBuffer ? 1f : 0f));
            var r = tr.right; var u = tr.up; var f = tr.forward;
            Shader.SetGlobalVector(IdRight, new Vector4(r.x, r.y, r.z, 1f / P.m00));
            Shader.SetGlobalVector(IdUp, new Vector4(u.x, u.y, u.z, 1f / P.m11));
            Shader.SetGlobalVector(IdFwd, new Vector4(f.x, f.y, f.z, Row0Up));
            Shader.SetGlobalVector(IdClip, new Vector4(cam.nearClipPlane, cam.farClipPlane, cam.pixelWidth, cam.pixelHeight));
            Shader.SetGlobalTexture(IdFineAtlas, FineAtlasOr());
            Shader.SetGlobalTexture(IdFineIndex, FineIndexOr());
            Shader.SetGlobalVector(IdFine, FineParams());
            Shader.SetGlobalVector(IdFineFade, FineFade(pos));
            Shader.SetGlobalVector(IdEdge, Edge(true));
        }

        // ---------------------------------------------------------------- the self-test's

        /// <summary>The visibility at points with normals as the compose reads it, without the fade: x the visibility, y the open
        /// share of the read, z 1 where the point's tile is computed. Waits for the GPU.</summary>
        public Vector4[] At(Vector3[] points, Vector3[] normals) => At(points, normals, null);

        /// <summary>As above, read as from a camera at from (the camera-side shift's and the fine fade's centre; player 1's
        /// camera when null). w: the fine top over the point (m above it) where the fine read ran, -3e4 where it didn't.</summary>
        public Vector4[] At(Vector3[] points, Vector3[] normals, Vector3? from)
        {
            int n = points?.Length ?? 0;
            var res = new Vector4[n];
            for (int i = 0; i < n; i++) res[i] = new Vector4(1f, 1f, 0f, 0f);
            if (n == 0 || !Ready || !_data || !_index) return res;
            if (_indexDirty) { _index.SetPixels(_indexPx); _index.Apply(false); _indexDirty = false; }
            var pos = new ComputeBuffer(n, 16);
            var nrm = new ComputeBuffer(n, 16);
            var outb = new ComputeBuffer(n, 16);
            try
            {
                var pv = new Vector4[n]; var nv = new Vector4[n];
                for (int i = 0; i < n; i++)
                {
                    pv[i] = points[i];
                    nv[i] = normals != null && i < normals.Length ? (Vector4)normals[i] : (Vector4)Vector3.up;
                }
                pos.SetData(pv); nrm.SetData(nv);
                var cs = _sky.SkyVisCompute;
                cs.SetTexture(_kProbe, IdIndex, _index);
                cs.SetTexture(_kProbe, IdData, _data);
                cs.SetVector(IdOn, On());
                cs.SetVector(IdGrid, Grid());
                cs.SetVector(IdCover, Cover());
                cs.SetTexture(_kProbe, IdFineAtlas, FineAtlasOr());
                cs.SetTexture(_kProbe, IdFineIndex, FineIndexOr());
                cs.SetVector(IdFine, FineParams());
                var c0 = from ?? (ModCameras.All.Count > 0 && ModCameras.All[0].Camera ? ModCameras.All[0].Camera.transform.position : Vector3.zero);
                cs.SetVector(IdFineFade, FineFade(c0));
                cs.SetVector(IdEdge, Edge(true));
                cs.SetBuffer(_kProbe, IdProbePos, pos);
                cs.SetBuffer(_kProbe, IdProbeNrm, nrm);
                cs.SetBuffer(_kProbe, IdProbeOut, outb);
                cs.SetInt(IdProbeCount, n);
                cs.Dispatch(_kProbe, (n + 63) / 64, 1, 1);
                outb.GetData(res);
            }
            finally { pos.Release(); nrm.Release(); outb.Release(); }
            return res;
        }

        /// <summary>The self-test's: the field's fine tiles within radius of a point are all in its atlas (the fine read has
        /// them there).</summary>
        public bool FineReadyAt(Vector3 p, float radius)
        {
            if (!FineReady) return false;
            float side = _occ.FineTile;
            var have = new HashSet<(int, int)>();
            int slots = OcclusionFeature.AtlasTiles * OcclusionFeature.AtlasTiles;
            for (int i = 0; i < slots; i++)
                if (_occ.SlotOf(i, out int layer, out int x, out int z, out _, out _) && layer == 0) have.Add((x, z));
            int x0 = Mathf.FloorToInt((p.x - radius) / side), x1 = Mathf.FloorToInt((p.x + radius) / side);
            int z0 = Mathf.FloorToInt((p.z - radius) / side), z1 = Mathf.FloorToInt((p.z + radius) / side);
            for (int x = x0; x <= x1; x++)
                for (int z = z0; z <= z1; z++)
                    if (!have.Contains((x, z))) return false;
            return true;
        }

        /// <summary>The tile under a point and the 8 round it are computed (those the field has drawn) and none is queued.</summary>
        public bool ReadyAt(Vector3 p)
        {
            float side = _occ.CoarseTile;
            int tx = Mathf.FloorToInt(p.x / side), tz = Mathf.FloorToInt(p.z / side);
            if (!_where.ContainsKey((tx, tz)) || _stale.Contains((tx, tz))) return false;
            for (int dz = -1; dz <= 1; dz++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    var k = (tx + dx, tz + dz);
                    if (_stale.Contains(k)) return false;
                    if (_occ.CoarseSlot(k.Item1, k.Item2, out _, out _) && !_where.ContainsKey(k)) return false;
                }
            return true;
        }

        /// <summary>Records one computed tile's march again (round robin) into a buffer the caller runs: the self-test times it.</summary>
        public bool RecordOne(CommandBuffer cb)
        {
            if (cb == null || !Ready || !_data || _where.Count == 0) return false;
            for (int i = 0; i < _slots.Length; i++)
            {
                var s = _slots[(_cycle + i) % _slots.Length];
                if (!s.Used || !_occ.CoarseSlot(s.Key.X, s.Key.Z, out _, out _)) continue;
                _cycle = (_cycle + i + 1) % _slots.Length;
                return Compute(s.Key, Time.unscaledTime, cb);
            }
            return false;
        }

        public void Dispose()
        {
            _bind?.Dispose();
            _occ.KeepCoarse.Remove(_keep);
            _occ.KeepNear.Remove(_keepNear);
            _occ.CoarseTileDrawn -= OnDrawn;
            ModWorld.Loaded -= _onWorld;
            Shader.SetGlobalVector(IdOn, Vector4.zero);
            if (_data) { _data.Release(); UnityEngine.Object.Destroy(_data); }
            if (_index) UnityEngine.Object.Destroy(_index);
            if (_standIn) { _standIn.Release(); UnityEngine.Object.Destroy(_standIn); }
            _cb.Release();
        }
    }
}
