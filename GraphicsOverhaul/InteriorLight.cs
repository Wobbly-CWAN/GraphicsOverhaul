// Graphics Overhaul: the interior and tunnel probes, the lighting plan's step 6, first slice (strategy.md; D72, the owner:
// "i'd like the interior lights to be accurate as if they are coming from the windows, no fake ambient light. Same in tunnels,
// they should be lit from the tunnel ends"). Under a roof the height field gives no sky (SkyVisibility.cs), so without this a
// room is lit by its lamps and the sun through its windows only, and the exposure lifts what's left: the sky's uncoloured
// reflection, a grey room.
//
// It's the runtime form of the bake (r7-bake.md), not a system of its own: the probes sit on the bake's interior lattice (2 m
// from the world origin, BakeFormat.InteriorSpacing; a brick is 4 x 4 x 4 of them), and the capture is the bake's in small
// (a cube of first hits per probe), so it computes the bake's sky-visibility layer V as well, for baked bricks to fill the
// same probes later with more bounces; this path stays the fallback where there's no bake. No light is placed at windows:
// the sky comes in through the openings the capture sees, plus its bounce; the sun through a window is the real, shadowed sun.
//
// Round each camera that's indoors or under cover (the lighting's inside share: an ambient area that hides the sun, walked
// into, or the game's roof test; or a roof straight overhead), a box of that lattice (6 x 3 x 6 probes, 10 x 4 x 10 m; it
// scrolls with the camera, a probe keeping its slot while it stays in the box). Each probe, once:
//   - a cube of 32 x 32 faces (InteriorCapture.shader) of the opaque meshes within the reach (24 m), glass and every other
//     see-through thing left out, drawn with CommandBuffer.DrawRenderer and this feature's own cull, not a camera render (the
//     occlusion field measured a camera render's fixed cost at 0.6 to 0.9 ms of main thread: run fieldcost-a), recorded into
//     the camera's own buffer ahead of the compose (no submission of its own), so the main thread pays only for the draws it
//     records, a budget a frame (BudgetMs), a face split over frames if need be;
//   - reduced to 384 bins (InteriorProbes.compute): the open share (the sky through the windows, doors or the tunnel's ends),
//     what's hit (albedo, normal, distance) and the distance's moments for the read's leak test; and the bake's V (the SH of
//     the escaping directions above the horizon).
//   A probe in a wall (or seeing back faces over a quarter of its sphere) isn't used (the bake's virtual offset comes later).
// Every frame, the probes are relit from the sky as it is now (no capture: the day and the weather change them with no pop):
// the sky through the openings, and the light off what each probe sees: a hit out in the open (the height field says where:
// a street or a facade through a window, the ground past a tunnel's end) takes the sky as the field sees it there and the
// sun (or the moon), shadowed by a map of the same meshes along the light where the map reaches; a hit under cover (the
// room's own walls, a tunnel's tube) takes the room's own light, the probe's from its last frame, so the bounces inside add
// up over frames, and the sun's patch through a window from the map. The sky's and the light's parts are kept apart so a
// camera whose sun the game hides drops it. The linear compose
// reads the 8 probes round each covered pixel (Interior.cginc: DDGI's weights and Chebyshev test, so no light comes through a
// wall) and adds their light by the covered share, and writes the reflections' per pixel occlusion (the sky's share, and the
// room's own light along the reflected ray) for DeferredReflections.shader.
// The meshes come from a budgeted walk of the scenes whose colliders are round the grid (an index of their mesh renderers in
// a 16 m spatial hash, LOD 1 and up left out, physics bodies left out); a probe is captured only once every scene round it is
// in. A sealed room (a portal room, D72) gets none: no probe runs there.
// A scene that loads round probes already captured has them captured again, in place.
// Holes (by design for this slice): the lamps' bounce, the sealed rooms' own light and the baked bricks come later; Unity
// terrains aren't drawn (a downward miss takes the sky model's ground lobe, the terrain's bounce, in its place); a mesh whose
// bounds stay outside the reach isn't drawn, so a street's far facade can read as sky; the light's map sees only the scenes
// round the grid; a hit's own light under cover is the probe's, not its own.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using BepInEx;
using BepInEx.Logging;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace GraphicsOverhaul
{
    internal sealed class InteriorLight : IDisposable
    {
        // ---- tunables
        public bool Enabled = true;
        /// <summary>The reflections' per pixel occlusion (the sky cube's share, the room's light where it's hidden).</summary>
        public bool SpecOcclusion = true;
        /// <summary>Where the probes cover a pixel, they judge how open it is (their own overhead open share, blended as their
        /// light is), not the height field, whose 2 m texels straddle a room's walls (a white ceiling corner and a sky-coloured
        /// strip by a house's window wall, owner 2026-12-16) and read a river over a road tunnel as open sky. They can only
        /// close what the field calls open. The catch to watch: probes indoors see the street through a window (glass is left
        /// out of their capture), so the street within a probe cell of the window is partly closed too (the probes' light
        /// takes its place there); the self-test's house breakdown counts it.</summary>
        public bool ProbesJudgeOpen = true;
        public float Strength = 1f;
        // The bake's interior lattice (Bake/BakeFormat.InteriorSpacing: 2 m from the world origin), a box of it round the camera.
        public int DimX = 6, DimY = 3, DimZ = 6;
        public float Spacing = 2f, SpacingY = 2f, LatticeY = 0f;
        public float Reach = 24f;              // the capture's reach (m): the meshes whose bounds meet it are drawn, whole
        public float Near = 0.05f;
        public float BudgetMs = 0.3f;          // main-thread capture time a frame (the draws recorded into the camera's buffer)
        public float IndexBudgetMs = 0.12f;    // the scenes' walk a frame
        public float FadeSeconds = 0.6f;       // a probe fades in over this once captured
        public float NormalBias = 0.045f, ViewBias = 0.18f;   // x the spacing: the read's point pushed off the surface (DDGI's)
        public float BoxFade = 24f;            // past the outermost probes the read (theirs) fades out over this (m; the reach: the
                                               // distance test, not the box, is what stops them past a wall)
        public float CoverFull = 0.15f;        // the probes' summed weight at a point that counts as whole coverage
        public bool LeakTest = true;
        public float LeakPower = 1f;           // the distance test's power (DDGI's 3 is too sharp for 8 x 8 bins a face: it failed floors
                                               // and walls seen at a grazing angle, run interior-light-a)
        public float SkyBounce = 1f, SunBounce = 1f;
        public float RoomLight = 1f;           // under cover a hit takes the room's own light (the probe's, from its last frame): 0 to 1
        public float AlbedoMax = 0.8f;         // the albedo's cap in the bounce (the room's light, adding up over frames, stays bounded)
        public int SunMapSize = 256;
        public float SunMapDepth = 60f;        // the light's map reaches this far either side of the grid's centre along it (m)
        public float SunMoveDegrees = 0.5f;    // the map is drawn again when the light turns this far
        public float RoofRay = 40f;            // a roof this close overhead counts as cover (m)
        public float KeepSeconds = 30f;        // a grid not wanted for this long is let go
        public int DebugView = 0;              // the self-test's (the compose writes them): 1 the probes' light alone, 2 their coverage,
                                               // 3 the whole ambient on a white card, 4 the same through GO_AmbientPixel (the SSGI's read),
                                               // 5 GO_AmbientPixel's probe weight x 4 in red

        // ---- the self-test's
        public double LastUpdateMs { get; private set; }    // the frame's update: the grids placed, the scenes found and walked
        public double LastIndexMs { get; private set; }     // the scenes' walk alone
        public double LastCaptureMs { get; private set; }   // the camera's recording (RecordBind): the captures, the light map, the relight
        public double LastRelightMs { get; private set; }   // the relight's recording alone
        public int LastDraws { get; private set; }
        public int ProbesCaptured { get; private set; }
        public int FacesDrawn { get; private set; }
        public int SunMapsDrawn { get; private set; }
        public int ScenesIndexed => _index.Indexed;
        public int RenderersIndexed => _index.Count;

        private const int Face = 32, BinCount = 384, ShPerSlot = 27;
        private static readonly Vector3[] FF = { Vector3.right, Vector3.left, Vector3.up, Vector3.down, Vector3.forward, Vector3.back };
        private static readonly Vector3[] FR = { Vector3.back, Vector3.forward, Vector3.right, Vector3.right, Vector3.right, Vector3.left };
        private static readonly Vector3[] FU = { Vector3.up, Vector3.up, Vector3.back, Vector3.forward, Vector3.up, Vector3.up };

        private readonly ManualLogSource _log;
        private readonly SkyFeature _sky;
        private readonly LightingFeature _lighting;
        private readonly Func<Camera, bool> _skyVisOn;
        private readonly Func<CommandBuffer, ComputeShader, int, Vector3, bool> _bindField;
        private readonly Index _index;
        private readonly Action<WorldKind> _onWorld;
        // The camera's own buffer being recorded into (RecordBind): the captures, the light maps and the relight run inside the
        // camera's render, not through Graphics.ExecuteCommandBuffer (run interior-light-d: the submission alone stalled the main
        // thread 0.6 to 1.2 ms on some frames, with nothing or 29 draws in it).
        private CommandBuffer _cb;
        private readonly Stopwatch _watch = new Stopwatch(), _camWatch = new Stopwatch();
        private readonly Dictionary<Camera, Volume> _vols = new Dictionary<Camera, Volume>();
        private readonly Dictionary<Camera, RenderTexture> _spec = new Dictionary<Camera, RenderTexture>();
        private readonly List<Camera> _gone = new List<Camera>();
        private readonly Collider[] _overlap = new Collider[2048];
        private Material _mat;
        private ComputeBuffer _binDir;
        private RenderTexture _dummySun, _noMap;
        private readonly Dictionary<int, Bounds> _newScenes = new Dictionary<int, Bounds>();
        private bool _failed, _warned;
        private int _kReduce = -1, _kRelight = -1, _kAt = -1;
        private int _mask = -1;
        private int _frameDraws;   // the draws recorded this frame (a camera's)
        private float _kxBase = 1f;

        private static readonly int IdOrigin = Shader.PropertyToID("_GOICapOrigin"), IdF = Shader.PropertyToID("_GOICapF"),
            IdR = Shader.PropertyToID("_GOICapR"), IdU = Shader.PropertyToID("_GOICapU"), IdTile = Shader.PropertyToID("_GOICapTile"),
            IdAlbTex = Shader.PropertyToID("_GOIAlbedoTex"), IdAlbST = Shader.PropertyToID("_GOIAlbedoST"),
            IdAlbColor = Shader.PropertyToID("_GOIAlbedoColor"), IdCutoff = Shader.PropertyToID("_GOICutoff"),
            IdAtlasA = Shader.PropertyToID("_GOIAtlasA"), IdAtlasN = Shader.PropertyToID("_GOIAtlasN"), IdBinDir = Shader.PropertyToID("_GOIBinDir"),
            IdBinsRW = Shader.PropertyToID("_GOIBinsRW"), IdBinsRO = Shader.PropertyToID("_GOIBinsRO"), IdMomentsRW = Shader.PropertyToID("_GOIMomentsRW"),
            IdInfoRW = Shader.PropertyToID("_GOIInfoRW"), IdSHRW = Shader.PropertyToID("_GOISHRW"), IdReduce = Shader.PropertyToID("_GOIReduce"),
            IdSkyQ = Shader.PropertyToID("_GOISkyQ"), IdSunDir = Shader.PropertyToID("_GOISunDir"), IdSunX = Shader.PropertyToID("_GOISunX"),
            IdSunC = Shader.PropertyToID("_GOISunC"), IdSunF = Shader.PropertyToID("_GOISunF"), IdSunR = Shader.PropertyToID("_GOISunR"),
            IdSunU = Shader.PropertyToID("_GOISunU"), IdBounce = Shader.PropertyToID("_GOIBounce"), IdMix = Shader.PropertyToID("_GOIMix"), IdAlbedoMax = Shader.PropertyToID("_GOIAlbedoMax"), IdSunMap = Shader.PropertyToID("_GOISunMap"),
            IdSH = Shader.PropertyToID("_GOISH"), IdMoments = Shader.PropertyToID("_GOIMoments"), IdSlot = Shader.PropertyToID("_GOISlot"),
            IdInfo = Shader.PropertyToID("_GOIInfo"), IdOn = Shader.PropertyToID("_GOIOn"), IdGrid = Shader.PropertyToID("_GOIGrid"),
            IdDims = Shader.PropertyToID("_GOIDims"), IdScale = Shader.PropertyToID("_GOIScale"), IdBoxMin = Shader.PropertyToID("_GOIBoxMin"),
            IdBoxMax = Shader.PropertyToID("_GOIBoxMax"), IdRefl = Shader.PropertyToID("_GOIRefl"), IdSpecTex = Shader.PropertyToID("_GOISpecTex"),
            IdSpecOn = Shader.PropertyToID("_GOISpecOn"), IdAtPos = Shader.PropertyToID("_GOIAtPos"), IdAtNrm = Shader.PropertyToID("_GOIAtNrm"),
            IdAtEye = Shader.PropertyToID("_GOIAtEye"), IdAtOut = Shader.PropertyToID("_GOIAtOut"), IdAtCount = Shader.PropertyToID("_GOIAtCount"),
            IdVisSHRW = Shader.PropertyToID("_GOIVisSHRW");

        // skyVisOn: whether the height field's visibility is bound for a camera and real round it (SkyVisibility.Covers); the
        // probes take the covered share it gives, and the reflections' per pixel occlusion needs it (else every pixel reads
        // open and the lighting's indoor cut is the one to keep). bindField: the field's read bound for a compute kernel
        // (SkyVisibility.BindCompute): the relight asks it where each probe's hits are, out in the open or under cover.
        public InteriorLight(BaseUnityPlugin mod, ManualLogSource log, SkyFeature sky, LightingFeature lighting, Func<Camera, bool> skyVisOn,
                             Func<CommandBuffer, ComputeShader, int, Vector3, bool> bindField)
        {
            _log = log;
            _sky = sky;
            _lighting = lighting;
            _skyVisOn = skyVisOn;
            _bindField = bindField;
            _index = new Index(this);
            _onWorld = k => Clear();
            ModWorld.Loaded += _onWorld;
            SceneManager.sceneUnloaded += OnUnloaded;
            SceneManager.sceneLoaded += OnLoaded;
            ModConsole.Add(mod, "interior", Usage, Command);
        }

        private const string Usage = "interior: the interior and tunnel probes (step 6, with linear lighting on). interior <on|off>. " +
                                     "interior strength <0 to 1>. interior reflections <on|off>: the sky's reflection occluded per pixel. " +
                                     "interior debug <off|light|cover|ambient|ssgi|weight>: the surfaces show the probes' light, their coverage, the whole ambient (a white " +
                                     "card's), the same as the SSGI reads it, or the probes' weight in it (red). interior again: every probe captured again.";

        private void Command(ConsoleCall call)
        {
            var a = call.Args;
            if (a.Count == 0)
            {
                var cam = ModCameras.All.Count > 0 ? ModCameras.All[0].Camera : null;
                call.Reply($"Interior probes {(Enabled ? "on" : "off")}{(Ready ? "" : " (not ready: " + (_failed ? "failed" : "no shaders") + ")")}, strength {Strength:0.##}, " +
                           $"reflections {(SpecOcclusion ? "occluded per pixel" : "as before")}; {StateOf(cam)}; index: {_index.Indexed} scenes, {_index.Count} renderers.");
                return;
            }
            switch (a[0].ToLowerInvariant())
            {
                case "on": case "off": Enabled = a[0].ToLowerInvariant() == "on"; call.Reply($"Interior probes {a[0].ToLowerInvariant()}."); break;
                case "strength":
                    if (a.Count < 2 || !call.TryFloat(1, out float v) || v < 0f || v > 1f) { call.Error("interior strength <0 to 1>"); return; }
                    Strength = v; call.Reply($"Strength {v:0.##}."); break;
                case "reflections":
                    if (a.Count < 2 || !(a[1] == "on" || a[1] == "off")) { call.Error("interior reflections <on|off>"); return; }
                    SpecOcclusion = a[1] == "on"; call.Reply($"Reflections occluded per pixel: {a[1]}."); break;
                case "debug":
                    int d = a.Count < 2 ? -1 : Array.IndexOf(new[] { "off", "light", "cover", "ambient", "ssgi", "weight" }, a[1].ToLowerInvariant());
                    if (d < 0) { call.Error("interior debug <off|light|cover|ambient|ssgi|weight>"); return; }
                    DebugView = d; call.Reply($"Debug view {a[1]}."); break;
                case "again":
                    foreach (var vol in _vols.Values) Requeue(vol);
                    call.Reply("Every probe will be captured again."); break;
                default: call.Error(Usage); break;
            }
        }

        /// <summary>Its shaders are loaded and supported, and it hasn't failed.</summary>
        public bool Ready
        {
            get
            {
                if (_failed || !_sky.InteriorCaptureShader || !_sky.InteriorCaptureShader.isSupported || !_sky.InteriorCompute || !SystemInfo.supportsComputeShaders) return false;
                if (_kReduce < 0)
                {
                    var cs = _sky.InteriorCompute;
                    if (!cs.HasKernel("CSReduce") || !cs.HasKernel("CSRelight") || !cs.HasKernel("CSAt")) { _failed = true; return false; }
                    _kReduce = cs.FindKernel("CSReduce");
                    _kRelight = cs.FindKernel("CSRelight");
                    _kAt = cs.FindKernel("CSAt");
                }
                return true;
            }
        }

        // ================================================================ the renderer index

        private sealed class MatInfo { public Texture Tex; public Vector4 ST; public Color Color; public float Cutoff; }

        private sealed class Entry
        {
            public Renderer R;
            public Bounds B;
            public MatInfo[] Mats;   // per submesh (null: left out)
            public bool Casts, ShadowOnly, Any;
            public SceneIdx Scene;
            public int Stamp;
        }

        private sealed class SceneIdx
        {
            public Scene Scene;
            public readonly Stack<Transform> Pending = new Stack<Transform>();
            public readonly HashSet<Renderer> NotLod0 = new HashSet<Renderer>();
            public int Entries;
            public bool Started, Done, Dead;
        }

        /// <summary>The mesh renderers of the scenes asked for, in a 16 m spatial hash, walked a budget a frame.</summary>
        private sealed class Index
        {
            private const float Cell = 16f;
            private readonly InteriorLight _o;
            private readonly Dictionary<int, SceneIdx> _scenes = new Dictionary<int, SceneIdx>();
            private readonly Dictionary<long, List<Entry>> _cells = new Dictionary<long, List<Entry>>();
            private readonly List<Entry> _big = new List<Entry>();
            private readonly Dictionary<Material, MatInfo> _mats = new Dictionary<Material, MatInfo>();
            private readonly Queue<SceneIdx> _queue = new Queue<SceneIdx>();
            private readonly List<GameObject> _roots = new List<GameObject>();
            private readonly List<Material> _matList = new List<Material>();
            private int _stamp;
            public int Count, Indexed;

            public Index(InteriorLight o) { _o = o; }

            public void Clear()
            {
                _scenes.Clear(); _cells.Clear(); _big.Clear(); _mats.Clear(); _queue.Clear();
                Count = Indexed = 0;
            }

            /// <summary>Asks for a scene; true once it's walked.</summary>
            public bool Want(Scene s)
            {
                if (!s.IsValid() || !s.isLoaded) return true;
                if (!_scenes.TryGetValue(s.handle, out var si))
                {
                    si = new SceneIdx { Scene = s };
                    _scenes[s.handle] = si;
                    _queue.Enqueue(si);
                }
                return si.Done;
            }

            public void Unloaded(Scene s)
            {
                if (!_scenes.TryGetValue(s.handle, out var si)) return;
                si.Dead = true;
                _scenes.Remove(s.handle);
                if (si.Done) Indexed--;
                Count -= si.Entries;
            }

            /// <summary>Walks the queued scenes until the budget's spent.</summary>
            public void Step(Stopwatch w, double untilMs)
            {
                int n = 0;
                while (_queue.Count > 0)
                {
                    var si = _queue.Peek();
                    if (si.Dead || !si.Scene.IsValid() || !si.Scene.isLoaded) { _queue.Dequeue(); si.Dead = true; continue; }
                    if (!si.Started)
                    {
                        si.Started = true;
                        si.Scene.GetRootGameObjects(_roots);
                        for (int i = _roots.Count - 1; i >= 0; i--) if (_roots[i]) si.Pending.Push(_roots[i].transform);
                        _roots.Clear();
                    }
                    while (si.Pending.Count > 0)
                    {
                        if ((++n & 15) == 0 && w.Elapsed.TotalMilliseconds > untilMs) return;
                        Visit(si, si.Pending.Pop());
                    }
                    si.Done = true;
                    si.NotLod0.Clear();
                    Indexed++;
                    _queue.Dequeue();
                }
            }

            private void Visit(SceneIdx si, Transform t)
            {
                if (!t) return;
                // A physics body (a prop, a door on a hinge) isn't part of the room.
                if (t.TryGetComponent<Rigidbody>(out var rb) && !rb.isKinematic) return;
                if (t.TryGetComponent<LODGroup>(out var lg))
                {
                    var lods = lg.GetLODs();
                    // A renderer in LOD 0 stays, even when a later LOD shares it (a wall kept across the LODs).
                    var lod0 = lods.Length > 0 ? lods[0].renderers : null;
                    for (int i = 1; i < lods.Length; i++)
                        foreach (var r in lods[i].renderers)
                            if (r && (lod0 == null || Array.IndexOf(lod0, r) < 0)) si.NotLod0.Add(r);
                }
                var go = t.gameObject;
                if (((1 << go.layer) & _o.Mask) != 0 && t.TryGetComponent<MeshRenderer>(out var mr) && !si.NotLod0.Contains(mr)) Add(si, mr);
                for (int i = t.childCount - 1; i >= 0; i--) si.Pending.Push(t.GetChild(i));
            }

            private void Add(SceneIdx si, MeshRenderer mr)
            {
                // The game's per-player interiors (the telephone boxes' big cubes) show only to the player inside.
                if (mr.GetComponent("PlayerVisibilityRenderer") != null) return;
                if (!mr.TryGetComponent<MeshFilter>(out var mf) || !mf.sharedMesh) return;
                var mesh = mf.sharedMesh;
                mr.GetSharedMaterials(_matList);
                bool batched = mr.isPartOfStaticBatch;
                int subs = batched ? _matList.Count : Mathf.Min(_matList.Count, mesh.subMeshCount);
                if (subs <= 0) return;
                Bounds b;
                if (batched || mr.gameObject.activeInHierarchy && mr.enabled) b = mr.bounds;
                else b = Transform(mesh.bounds, mr.transform.localToWorldMatrix);
                if (b.size.sqrMagnitude <= 0f) return;
                var e = new Entry { R = mr, B = b, Mats = new MatInfo[subs], Scene = si, ShadowOnly = mr.shadowCastingMode == ShadowCastingMode.ShadowsOnly,
                                    Casts = mr.shadowCastingMode != ShadowCastingMode.Off };
                for (int i = 0; i < subs; i++) { e.Mats[i] = Info(_matList[i]); e.Any |= e.Mats[i] != null; }
                _matList.Clear();
                if (!e.Any) return;
                Vector3 lo = b.min, hi = b.max;
                long x0 = (long)Mathf.Floor(lo.x / Cell), x1 = (long)Mathf.Floor(hi.x / Cell), y0 = (long)Mathf.Floor(lo.y / Cell), y1 = (long)Mathf.Floor(hi.y / Cell);
                long z0 = (long)Mathf.Floor(lo.z / Cell), z1 = (long)Mathf.Floor(hi.z / Cell);
                if ((x1 - x0 + 1) * (y1 - y0 + 1) * (z1 - z0 + 1) > 64) _big.Add(e);
                else
                    for (long x = x0; x <= x1; x++) for (long y = y0; y <= y1; y++) for (long z = z0; z <= z1; z++)
                    {
                        long k = Key(x, y, z);
                        if (!_cells.TryGetValue(k, out var l)) _cells[k] = l = new List<Entry>();
                        l.Add(e);
                    }
                si.Entries++;
                Count++;
            }

            private static long Key(long x, long y, long z) => ((x & 0xFFFFF) << 40) | ((y & 0xFFFFF) << 20) | (z & 0xFFFFF);

            private static Bounds Transform(Bounds b, Matrix4x4 m)
            {
                var c = m.MultiplyPoint3x4(b.center);
                var e = b.extents;
                var ext = new Vector3(Mathf.Abs(m.m00) * e.x + Mathf.Abs(m.m01) * e.y + Mathf.Abs(m.m02) * e.z,
                                      Mathf.Abs(m.m10) * e.x + Mathf.Abs(m.m11) * e.y + Mathf.Abs(m.m12) * e.z,
                                      Mathf.Abs(m.m20) * e.x + Mathf.Abs(m.m21) * e.y + Mathf.Abs(m.m22) * e.z);
                return new Bounds(c, 2f * ext);
            }

            // A material as the capture draws it, or null: see-through (glass, water, effects) is left out.
            private MatInfo Info(Material m)
            {
                if (!m) return null;
                if (_mats.TryGetValue(m, out var info)) return info;
                string rt = m.GetTag("RenderType", false, "");
                int q = m.renderQueue;
                bool cut = rt.IndexOf("Cutout", StringComparison.Ordinal) >= 0 || rt == "TreeLeaf" || q >= 2450 && q <= 2500;
                bool see = rt == "Transparent" || rt == "TreeTransparent" || rt == "Overlay" || rt == "Background" && q > 2500 || q > 2500;
                if (see) { _mats[m] = null; return null; }
                info = new MatInfo { Tex = Texture2D.whiteTexture, ST = new Vector4(1f, 1f, 0f, 0f), Color = Color.white, Cutoff = -1f };
                foreach (var name in TexNames)
                {
                    if (!m.HasProperty(name)) continue;
                    var t = m.GetTexture(name);
                    if (!t) continue;
                    var s = m.GetTextureScale(name); var o = m.GetTextureOffset(name);
                    info.Tex = t; info.ST = new Vector4(s.x, s.y, o.x, o.y);
                    break;
                }
                if (m.HasProperty("_Color")) info.Color = m.GetColor("_Color");
                if (cut) info.Cutoff = m.HasProperty("_Cutoff") ? m.GetFloat("_Cutoff") : 0.5f;
                _mats[m] = info;
                return info;
            }

            private static readonly string[] TexNames = { "_MainTexture", "_MainTex", "_BaseTexture", "_TextureSample0" };

            /// <summary>The entries whose bounds meet the box [lo, hi] (each once), alive (not necessarily on).</summary>
            public void Query(Vector3 lo, Vector3 hi, List<Entry> into, bool shadow)
            {
                into.Clear();
                int stamp = ++_stamp;
                long x0 = (long)Mathf.Floor(lo.x / Cell), x1 = (long)Mathf.Floor(hi.x / Cell), y0 = (long)Mathf.Floor(lo.y / Cell), y1 = (long)Mathf.Floor(hi.y / Cell);
                long z0 = (long)Mathf.Floor(lo.z / Cell), z1 = (long)Mathf.Floor(hi.z / Cell);
                for (long x = x0; x <= x1; x++) for (long y = y0; y <= y1; y++) for (long z = z0; z <= z1; z++)
                {
                    if (!_cells.TryGetValue(Key(x, y, z), out var l)) continue;
                    for (int i = l.Count - 1; i >= 0; i--)
                    {
                        var e = l[i];
                        if (e.Scene.Dead || !e.R) { l[i] = l[l.Count - 1]; l.RemoveAt(l.Count - 1); continue; }   // gone: pruned as met
                        Consider(e, stamp, lo, hi, into, shadow);
                    }
                }
                for (int i = _big.Count - 1; i >= 0; i--)
                {
                    var e = _big[i];
                    if (e.Scene.Dead || !e.R) { _big.RemoveAt(i); continue; }
                    Consider(e, stamp, lo, hi, into, shadow);
                }
            }

            private static void Consider(Entry e, int stamp, Vector3 lo, Vector3 hi, List<Entry> into, bool shadow)
            {
                if (e.Stamp == stamp) return;
                e.Stamp = stamp;
                var b = e.B;
                if (b.max.x < lo.x || b.min.x > hi.x || b.max.y < lo.y || b.min.y > hi.y || b.max.z < lo.z || b.min.z > hi.z) return;
                if (shadow ? !e.Casts : e.ShadowOnly) return;
                into.Add(e);   // whether it's on is checked as it's drawn (a native call: only for those a face sees)
            }
        }

        private int _solidMask = -1;
        private int SolidMask
        {
            get
            {
                if (_solidMask == -1)
                {
                    int l = LayerMask.NameToLayer("DynamicObject");
                    _solidMask = Mask & ~(l >= 0 ? 1 << l : 0);
                }
                return _solidMask;
            }
        }

        private int Mask
        {
            get
            {
                if (_mask == -1)
                {
                    _mask = 0;
                    foreach (var n in new[] { "Default", "World", "WorldLarge", "Building", "Road", "Terrain", "MeshDisplacement", "DynamicObject" })
                    { int l = LayerMask.NameToLayer(n); if (l >= 0) _mask |= 1 << l; }
                    if (_mask == 0) _mask = 1;
                }
                return _mask;
            }
        }

        private void OnUnloaded(Scene s) => _index.Unloaded(s);
        private void OnLoaded(Scene s, LoadSceneMode m) => _loads++;
        private int _loads;

        // ================================================================ the grids

        private enum SlotState { Empty, Queued, Solid, Ready }

        private sealed class Volume
        {
            public Camera Cam;
            public int Dx, Dy, Dz, Slots, Cols;
            public float S, Sy, Y0;
            public Vector3Int Base;
            public bool HasBase, Wanted;
            public float WantedAt, ScenesAt = -100f;
            public bool ScenesReady;
            public readonly List<Scene> Scenes = new List<Scene>();
            public readonly HashSet<int> Seen = new HashSet<int>();
            public int LoadsSeen = -1;   // the scene loads counted when the scenes round it were last found
            public bool ScenesDue;       // the grid moved since   // the scenes' handles the probes were captured with (forgotten on a far move)
            public Vector3Int[] Coord;
            public SlotState[] State;
            public bool[] Stale;   // ready, and to be captured again (its old light stays until the new reduce replaces it)
            public float[] ReadyAt;
            public Vector4[] SlotData;
            public RenderTexture AtlasA, AtlasN, Depth, SunDepth;
            public readonly RenderTexture[] Sun = new RenderTexture[2];
            public RenderTargetIdentifier[] Mrt;
            public ComputeBuffer Bins, Moments, Info, SH, SlotBuf, VisSH;
            public bool Cleared;
            // the capture in progress
            public int Job = -1, JobFace, JobEntry;
            public Vector3 JobPos;
            public readonly List<Entry> JobList = new List<Entry>();
            // the light's map
            public int SunFront = -1;
            public bool LightSeen = true;   // a sun or moon to map at the camera's last recording (its sun may be hidden there)
            public bool SunJob;
            public int SunEntry;
            public readonly List<Entry> SunList = new List<Entry>();
            public Vector3 SunCentre, SunF, SunR, SunU, SunJobCentre, SunJobF, SunJobR, SunJobU;
            public float SunHalf, SunJobHalf;
            public bool SunIsSun, SunJobIsSun;
            public Vector3Int SunBase;
            public int ReadyCount;
            public float SkyK = 1f, SunK = 1f;   // the camera's sky and sun shares at its last frame (the relight's mix)
            public int RelitFrame = -1;          // the frame of the last relight, and its exposure (the room's light carries over from it)
            public float RelitKx = 1f;
            public Vector3 ProbePos(Vector3Int c) => new Vector3(c.x * S, c.y * Sy + Y0, c.z * S);
            public int SlotOf(Vector3Int c) => Mod(c.x, Dx) + Dx * (Mod(c.y, Dy) + Dy * Mod(c.z, Dz));
            /// <summary>The outermost probes' corners.</summary>
            public Vector3 BoxMin => ProbePos(Base);
            public Vector3 BoxMax => ProbePos(Base + new Vector3Int(Dx - 1, Dy - 1, Dz - 1));
        }

        private static int Mod(int v, int m) => ((v % m) + m) % m;

        private Volume Create(Camera cam)
        {
            int dx = Mathf.Clamp(DimX, 2, 12), dy = Mathf.Clamp(DimY, 2, 8), dz = Mathf.Clamp(DimZ, 2, 12);
            int slots = dx * dy * dz, faces = slots * 6;
            int cols = Mathf.Min(64, Mathf.CeilToInt(Mathf.Sqrt(faces * 2f)));
            int rows = (faces + cols - 1) / cols;
            var v = new Volume
            {
                Cam = cam, Dx = dx, Dy = dy, Dz = dz, Slots = slots, Cols = cols, S = Mathf.Max(1f, Spacing), Sy = Mathf.Max(1f, SpacingY), Y0 = LatticeY,
                Coord = new Vector3Int[slots], State = new SlotState[slots], Stale = new bool[slots], ReadyAt = new float[slots], SlotData = new Vector4[slots],
            };
            v.AtlasA = Rt(cols * Face, rows * Face, RenderTextureFormat.ARGBHalf, "GO interior faces");
            v.AtlasN = Rt(cols * Face, rows * Face, RenderTextureFormat.ARGB32, "GO interior normals");
            v.Depth = new RenderTexture(cols * Face, rows * Face, 24, RenderTextureFormat.Depth) { name = "GO interior depth", hideFlags = HideFlags.HideAndDontSave };
            v.Depth.Create();
            v.Mrt = new RenderTargetIdentifier[] { v.AtlasA, v.AtlasN };
            int sm = Mathf.Clamp(SunMapSize, 64, 1024);
            for (int i = 0; i < 2; i++) v.Sun[i] = Rt(sm, sm, RenderTextureFormat.RFloat, "GO interior light map");
            v.SunDepth = new RenderTexture(sm, sm, 24, RenderTextureFormat.Depth) { name = "GO interior light map depth", hideFlags = HideFlags.HideAndDontSave };
            v.SunDepth.Create();
            v.Bins = new ComputeBuffer(slots * BinCount * 2, 16);
            v.Moments = new ComputeBuffer(slots * BinCount, 8);
            v.Info = new ComputeBuffer(slots, 16);
            v.SH = new ComputeBuffer(slots * ShPerSlot, 16);
            v.SlotBuf = new ComputeBuffer(slots, 16);
            v.VisSH = new ComputeBuffer(slots * 9, 4);
            v.Info.SetData(new Vector4[slots]);
            v.SH.SetData(new Vector4[slots * ShPerSlot]);
            for (int i = 0; i < slots; i++) v.SlotData[i] = new Vector4(-99999f, -99999f, -99999f, 0f);
            v.SlotBuf.SetData(v.SlotData);
            _vols[cam] = v;
            return v;
        }

        private static RenderTexture Rt(int w, int h, RenderTextureFormat f, string name)
        {
            var rt = new RenderTexture(w, h, 0, f, RenderTextureReadWrite.Linear)
            { name = name, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, useMipMap = false, autoGenerateMips = false, hideFlags = HideFlags.HideAndDontSave };
            rt.Create();
            return rt;
        }

        private static void Release(Volume v)
        {
            foreach (var rt in new[] { v.AtlasA, v.AtlasN, v.Depth, v.Sun[0], v.Sun[1], v.SunDepth })
                if (rt) { rt.Release(); UnityEngine.Object.Destroy(rt); }
            v.Bins?.Release(); v.Moments?.Release(); v.Info?.Release(); v.SH?.Release(); v.SlotBuf?.Release(); v.VisSH?.Release();
        }

        // Every probe captured again: the ready ones in place (their light stays until each new reduce replaces it, so nothing
        // pops), the ones inside walls tried again; the light's map drawn again.
        private void Requeue(Volume v, Bounds? near = null)
        {
            float r2 = Reach * Reach;
            bool Hit(int i) => near == null || near.Value.SqrDistance(v.ProbePos(v.Coord[i])) <= r2;
            // The probe being captured starts again (its list of meshes is from before): a ready one stays as it is meanwhile.
            if (v.Job >= 0 && Hit(v.Job))
            {
                if (v.State[v.Job] == SlotState.Ready) v.Stale[v.Job] = true;
                v.Job = -1;
            }
            for (int i = 0; i < v.Slots; i++)
            {
                if (v.State[i] == SlotState.Empty || !Hit(i)) continue;
                if (v.State[i] == SlotState.Ready) v.Stale[i] = true;
                else if (v.State[i] == SlotState.Solid) v.State[i] = SlotState.Queued;
            }
            v.SunBase = new Vector3Int(int.MinValue, 0, 0);
        }

        // Everything forgotten (a new world).
        private void Clear()
        {
            _index.Clear();
            foreach (var v in _vols.Values) Release(v);
            _vols.Clear();
        }

        /// <summary>A camera gets probes where the linear compose runs on it, it isn't in a sealed room, and it's inside a
        /// building, in an ambient area that hides the sun (walked into), or under a roof.</summary>
        public bool Wants(Camera c)
        {
            if (!Enabled || !c || !Ready || !_lighting.LinearRan(c) || _lighting.SealedOf(c) >= 0.5f) return false;
            if (_lighting.InsideOf(c) > 0.01f) return true;
            return Physics.Raycast(c.transform.position, Vector3.up, RoofRay, Mask, QueryTriggerInteraction.Ignore);
        }

        // ================================================================ every frame

        public void Update()
        {
            _watch.Restart();
            LastIndexMs = 0;
            try { Step(); }
            catch (Exception e)
            {
                _log.LogWarning($"Interior probes: failed ({e.GetType().Name}: {e.Message}); off");
                _failed = true;
            }
            LastUpdateMs = _watch.Elapsed.TotalMilliseconds;
        }

        private void Step()
        {
            if (!Ready) return;
            float now = Time.unscaledTime;
            if (!_mat) _mat = new Material(_sky.InteriorCaptureShader) { hideFlags = HideFlags.HideAndDontSave, name = "GraphicsOverhaul interior capture" };
            if (_binDir == null) { _binDir = new ComputeBuffer(BinCount, 16); _binDir.SetData(BinTable()); }
            // The grids: made, moved and let go.
            foreach (var mc in ModCameras.All)
            {
                var cam = mc.Camera;
                if (!cam) continue;
                bool want = Wants(cam);
                if (!_vols.TryGetValue(cam, out var v))
                {
                    if (!want) continue;
                    v = Create(cam);
                }
                v.Wanted = want;
                if (want) { v.WantedAt = now; Place(v, cam.transform.position, now); }
            }
            _gone.Clear();
            foreach (var kv in _vols)
                if (!kv.Key || now - kv.Value.WantedAt > KeepSeconds || !Enabled) _gone.Add(kv.Key);
            foreach (var c in _gone) { Release(_vols[c]); _vols.Remove(c); }
            if (_spec.Count > 0 && Time.frameCount % 120 == 0)
            {
                _gone.Clear();
                foreach (var kv in _spec) if (!kv.Key) _gone.Add(kv.Key);
                foreach (var c in _gone) { var rt = _spec[c]; if (rt) { rt.Release(); UnityEngine.Object.Destroy(rt); } _spec.Remove(c); }
            }
            if (_vols.Count == 0) return;

            // The scenes round each grid, walked into the index.
            double t0 = _watch.Elapsed.TotalMilliseconds;
            foreach (var v in _vols.Values)
            {
                if (!v.Wanted) continue;
                // Again when the grid moved, or a scene loaded since (not on a timer: the physics query is the slow part).
                if (v.ScenesAt < 0f || (v.ScenesDue || v.LoadsSeen != _loads) && now - v.ScenesAt > 1f) FindScenes(v, now);
                bool ready = true;
                foreach (var s in v.Scenes) ready &= _index.Want(s);
                v.ScenesReady = ready;
            }
            _index.Step(_watch, t0 + IndexBudgetMs);
            LastIndexMs = _watch.Elapsed.TotalMilliseconds - t0;
        }

        // The lattice round the camera: a probe keeps its slot while it stays in the grid; new ones are queued.
        private void Place(Volume v, Vector3 p, float now)
        {
            var c = new Vector3Int(Mathf.RoundToInt(p.x / v.S), Mathf.RoundToInt((p.y - v.Y0) / v.Sy), Mathf.RoundToInt(p.z / v.S));
            var b = c - new Vector3Int(v.Dx / 2, v.Dy / 2, v.Dz / 2);
            if (v.HasBase && b == v.Base) return;
            bool far = !v.HasBase || Mathf.Abs(b.x - v.Base.x) >= v.Dx || Mathf.Abs(b.y - v.Base.y) >= v.Dy || Mathf.Abs(b.z - v.Base.z) >= v.Dz;
            v.Base = b;
            v.HasBase = true;
            for (int z = 0; z < v.Dz; z++) for (int y = 0; y < v.Dy; y++) for (int x = 0; x < v.Dx; x++)
            {
                var k = b + new Vector3Int(x, y, z);
                int s = v.SlotOf(k);
                if (v.State[s] != SlotState.Empty && v.Coord[s] == k) continue;
                if (v.Job == s) v.Job = -1;
                if (v.State[s] == SlotState.Ready) v.ReadyCount--;
                v.Coord[s] = k;
                v.State[s] = SlotState.Queued;
                v.Stale[s] = false;
                v.SlotData[s] = new Vector4(k.x, k.y, k.z, 0f);
            }
            if (far) { v.ScenesAt = -100f; v.SunFront = -1; v.SunJob = false; v.Seen.Clear(); }
            else v.ScenesDue = true;   // the grid moved: the scenes round it again (at most once a second)
        }

        private void FindScenes(Volume v, float now)
        {
            v.ScenesAt = now;
            v.LoadsSeen = _loads;
            v.ScenesDue = false;
            var lo = v.BoxMin - Vector3.one * Reach; var hi = v.BoxMax + Vector3.one * Reach;
            // The static layers only: a passing car's or a prop's scene isn't a reason to capture again.
            int n = Physics.OverlapBoxNonAlloc(0.5f * (lo + hi), 0.5f * (hi - lo), _overlap, Quaternion.identity, SolidMask, QueryTriggerInteraction.Ignore);
            if (n >= _overlap.Length && !_warned) { _warned = true; _log.LogInfo($"Interior probes: over {_overlap.Length} colliders round the grid; the scenes are those of the first {n}"); }
            v.Scenes.Clear();
            _newScenes.Clear();
            for (int i = 0; i < n; i++)
            {
                var col = _overlap[i];
                if (!col) continue;
                var s = col.gameObject.scene;
                if (!v.Scenes.Contains(s)) v.Scenes.Add(s);
                if (v.Seen.Contains(s.handle)) continue;   // one that left the box and came back isn't new
                var b = col.bounds;
                if (_newScenes.TryGetValue(s.handle, out var had)) { had.Encapsulate(b); b = had; }
                _newScenes[s.handle] = b;
            }
            // A scene new to the grid (a chunk streaming in, or one the grid reaches now): the probes within reach of its
            // colliders are captured again once it's indexed (the one being captured too, its list being from before).
            foreach (var kv in _newScenes)
            {
                v.Seen.Add(kv.Key);
                Requeue(v, kv.Value);
            }
        }

        // ---- the capture

        // Whether the camera's recording has used the frame's budget (the draws are recorded into its own buffer: nothing is
        // submitted on the main thread).
        private bool Over(double c0) => _camWatch.Elapsed.TotalMilliseconds - c0 > BudgetMs;

        // A camera's work, into its own buffer before the compose: the atlas cleared once, the captures and the light map within
        // the budget, then its grid relit from the sky as it is now.
        private void RecordWork(Volume v)
        {
            float now = Time.unscaledTime;
            _frameDraws = 0;
            v.LightSeen = LightNow(out _, out _, out _);
            if (!v.Cleared)
            {
                _cb.SetRenderTarget(v.Mrt, v.Depth);
                _cb.ClearRenderTarget(true, true, Color.clear);
                v.Cleared = true;
            }
            if (v.Wanted && v.ScenesReady) Capture(v, 0.0, now);
            LastDraws = _frameDraws;
            _cb.SetRenderTarget(Dummy());   // the atlases and light maps unbound before the computes read them
            double l0 = _camWatch.Elapsed.TotalMilliseconds;
            Relight(v, now);
            LastRelightMs = _camWatch.Elapsed.TotalMilliseconds - l0;
        }

        private void Capture(Volume v, double c0, float now)
        {
            bool bound = false;
            MatInfo last = null;
            while (true)
            {
                if (v.Job < 0)
                {
                    if (Over(c0)) break;
                    v.Job = Next(v);
                    if (v.Job < 0) break;
                    var k = v.Coord[v.Job];
                    v.JobPos = v.ProbePos(k);
                    v.JobFace = 0; v.JobEntry = 0;
                    // A probe inside a wall or a floor isn't captured: it would see their insides (a prop doesn't count).
                    if (Physics.CheckSphere(v.JobPos, 0.25f, SolidMask, QueryTriggerInteraction.Ignore))
                    {
                        if (v.State[v.Job] == SlotState.Ready) v.ReadyCount--;
                        v.Stale[v.Job] = false;
                        v.State[v.Job] = SlotState.Solid;
                        v.SlotData[v.Job].w = 0f;
                        v.Job = -1;
                        continue;
                    }
                    _index.Query(v.JobPos - Vector3.one * Reach, v.JobPos + Vector3.one * Reach, v.JobList, false);
                }
                int slot = v.Job, f = v.JobFace;
                if (!bound) { _cb.SetRenderTarget(v.Mrt, v.Depth); bound = true; }
                // This face's place and view (again each frame it continues: a new buffer).
                var tile = slot * 6 + f;
                int col = tile % v.Cols, row = tile / v.Cols;
                float W = v.AtlasA.width, H = v.AtlasA.height;
                _cb.SetGlobalVector(IdTile, new Vector4(Face / W, Face / H, -1f + 2f * (col * Face + 0.5f * Face) / W, 1f - 2f * (row * Face + 0.5f * Face) / H));
                _cb.SetGlobalVector(IdOrigin, new Vector4(v.JobPos.x, v.JobPos.y, v.JobPos.z, Near));
                _cb.SetGlobalVector(IdF, new Vector4(FF[f].x, FF[f].y, FF[f].z, SystemInfo.usesReversedZBuffer ? 1f : 0f));
                _cb.SetGlobalVector(IdR, (Vector4)FR[f]);
                _cb.SetGlobalVector(IdU, (Vector4)FU[f]);
                if (v.JobEntry == 0) _cb.DrawProcedural(Matrix4x4.identity, _mat, 1, MeshTopology.Triangles, 6);
                last = null;
                Vector3 nA = FF[f] - FR[f], nB = FF[f] + FR[f], nC = FF[f] - FU[f], nD = FF[f] + FU[f];
                var list = v.JobList;
                bool stopped = false;
                int seen = 0;
                while (v.JobEntry < list.Count)
                {
                    if ((++seen & 7) == 0 && Over(c0)) { stopped = true; break; }
                    var e = list[v.JobEntry++];
                    var c = e.B.center - v.JobPos; var x = e.B.extents;
                    if (!Inside(nA, c, x) || !Inside(nB, c, x) || !Inside(nC, c, x) || !Inside(nD, c, x)) continue;
                    if (!e.R || !e.R.enabled || !e.R.gameObject.activeInHierarchy) continue;
                    for (int s = 0; s < e.Mats.Length; s++)
                    {
                        var m = e.Mats[s];
                        if (m == null) continue;
                        if (m != last) { Albedo(m); last = m; }
                        _cb.DrawRenderer(e.R, _mat, s, 0);
                        _frameDraws++;
                    }
                }
                if (stopped) break;
                FacesDrawn++;
                v.JobFace++;
                v.JobEntry = 0;
                if (v.JobFace < 6) continue;
                // The probe's six faces are in: reduce it, and it fades in from now. The atlas unbound first (D3D11 won't read
                // a texture that's still a target).
                _cb.SetRenderTarget(Dummy());
                var cs = _sky.InteriorCompute;
                _cb.SetComputeTextureParam(cs, _kReduce, IdAtlasA, v.AtlasA);
                _cb.SetComputeTextureParam(cs, _kReduce, IdAtlasN, v.AtlasN);
                _cb.SetComputeBufferParam(cs, _kReduce, IdBinsRW, v.Bins);
                _cb.SetComputeBufferParam(cs, _kReduce, IdMomentsRW, v.Moments);
                _cb.SetComputeBufferParam(cs, _kReduce, IdInfoRW, v.Info);
                _cb.SetComputeBufferParam(cs, _kReduce, IdVisSHRW, v.VisSH);
                _cb.SetComputeVectorParam(cs, IdReduce, new Vector4(slot, v.Cols, Reach, Face));
                _cb.DispatchCompute(cs, _kReduce, 1, 1, 1);
                if (v.State[slot] != SlotState.Ready) { v.ReadyAt[slot] = now; v.ReadyCount++; }
                v.State[slot] = SlotState.Ready;
                v.Stale[slot] = false;
                ProbesCaptured++;
                v.Job = -1;
                bound = false;   // the dispatch may unbind: set the targets again for the next face
            }
            // The light's map once the probes are in (or it's missing), over frames, drawn into the back map and swapped.
            if (v.Job < 0 && v.ReadyCount > 0 && !Over(c0)) SunMap(v, c0, now);
        }

        private static bool Inside(Vector3 n, Vector3 c, Vector3 x) => Vector3.Dot(n, c) + Mathf.Abs(n.x) * x.x + Mathf.Abs(n.y) * x.y + Mathf.Abs(n.z) * x.z >= 0f;

        private void Albedo(MatInfo m)
        {
            _cb.SetGlobalTexture(IdAlbTex, m.Tex ? m.Tex : Texture2D.whiteTexture);
            _cb.SetGlobalVector(IdAlbST, m.ST);
            _cb.SetGlobalColor(IdAlbColor, m.Color);
            _cb.SetGlobalFloat(IdCutoff, m.Cutoff);
        }

        // The queued probe nearest the camera; with none, the stale one nearest.
        private int Next(Volume v)
        {
            var cp = v.Cam ? v.Cam.transform.position : v.ProbePos(v.Base);
            int best = -1, stale = -1; float bd = float.MaxValue, sd = float.MaxValue;
            for (int i = 0; i < v.Slots; i++)
            {
                bool q = v.State[i] == SlotState.Queued, st = v.State[i] == SlotState.Ready && v.Stale[i];
                if (!q && !st) continue;
                float d = (v.ProbePos(v.Coord[i]) - cp).sqrMagnitude;
                if (q && d < bd) { bd = d; best = i; }
                if (st && d < sd) { sd = d; stale = i; }
            }
            return best >= 0 ? best : stale;
        }

        // The light the map is for: the sun by day, the moon by night (the brighter of the two on a white card).
        private bool LightNow(out Vector3 travel, out Color x, out bool isSun)
        {
            var sun = ModTime.Sun; var moon = ModTime.Moon;
            var sl = _lighting.SunLin; var ml = _lighting.MoonLin;
            isSun = sl.maxColorComponent >= ml.maxColorComponent;
            var l = isSun ? sun : moon;
            x = isSun ? sl : ml;
            travel = l ? l.transform.forward : Vector3.down;
            return l && x.maxColorComponent > 0f && travel.y < -0.01f;
        }

        private void SunMap(Volume v, double c0, float now)
        {
            if (!v.SunJob)
            {
                if (!LightNow(out var travel, out _, out bool isSun)) return;
                bool need = v.SunFront < 0 || v.SunIsSun != isSun || Vector3.Angle(travel, v.SunF) > SunMoveDegrees || v.SunBase != v.Base;
                if (!need) return;
                v.SunJob = true;
                v.SunEntry = 0;
                v.SunJobIsSun = isSun;
                v.SunJobF = travel.normalized;
                v.SunJobR = Vector3.Cross(Mathf.Abs(v.SunJobF.y) > 0.95f ? Vector3.forward : Vector3.up, v.SunJobF).normalized;
                v.SunJobU = Vector3.Cross(v.SunJobF, v.SunJobR).normalized;
                v.SunJobCentre = 0.5f * (v.BoxMin + v.BoxMax);
                v.SunJobHalf = 0.5f * (v.BoxMax - v.BoxMin).magnitude + Reach + 2f;
                v.SunBase = v.Base;
                // Everything round the box within the map's reach (more toward the light: what shades the room from there).
                var ext = new Vector3(v.SunJobHalf, v.SunJobHalf, v.SunJobHalf);
                var toward = -v.SunJobF * SunMapDepth;
                var lo = Vector3.Min(v.SunJobCentre - ext, v.SunJobCentre + toward - ext);
                var hi = Vector3.Max(v.SunJobCentre + ext, v.SunJobCentre + toward + ext);
                _index.Query(lo, hi, v.SunList, true);
            }
            int back = v.SunFront == 0 ? 1 : 0;
            _cb.SetRenderTarget(v.Sun[back], v.SunDepth);
            if (v.SunEntry == 0) _cb.ClearRenderTarget(true, true, new Color(1e6f, 0f, 0f, 0f));
            _cb.SetGlobalVector(IdOrigin, new Vector4(v.SunJobCentre.x, v.SunJobCentre.y, v.SunJobCentre.z, 0f));
            _cb.SetGlobalVector(IdF, new Vector4(v.SunJobF.x, v.SunJobF.y, v.SunJobF.z, SystemInfo.usesReversedZBuffer ? 1f : 0f));
            _cb.SetGlobalVector(IdR, new Vector4(v.SunJobR.x, v.SunJobR.y, v.SunJobR.z, v.SunJobHalf));
            _cb.SetGlobalVector(IdU, new Vector4(v.SunJobU.x, v.SunJobU.y, v.SunJobU.z, SunMapDepth + v.SunJobHalf));
            MatInfo last = null;
            var list = v.SunList;
            int seen = 0;
            while (v.SunEntry < list.Count)
            {
                if ((++seen & 7) == 0 && Over(c0)) return;
                var e = list[v.SunEntry++];
                if (!e.R || !e.R.enabled || !e.R.gameObject.activeInHierarchy) continue;
                for (int s = 0; s < e.Mats.Length; s++)
                {
                    var m = e.Mats[s];
                    if (m == null) continue;
                    if (m != last) { Albedo(m); last = m; }
                    _cb.DrawRenderer(e.R, _mat, s, 2);
                    _frameDraws++;
                }
            }
            v.SunJob = false;
            v.SunFront = back;
            v.SunCentre = v.SunJobCentre; v.SunF = v.SunJobF; v.SunR = v.SunJobR; v.SunU = v.SunJobU; v.SunHalf = v.SunJobHalf; v.SunIsSun = v.SunJobIsSun;
            SunMapsDrawn++;
        }

        // ---- the relight

        private static readonly float[] Band = { Mathf.PI, 2f * Mathf.PI / 3f, 2f * Mathf.PI / 3f, 2f * Mathf.PI / 3f, Mathf.PI / 4f, Mathf.PI / 4f, Mathf.PI / 4f, Mathf.PI / 4f, Mathf.PI / 4f };
        private readonly Vector4[] _skyQ = new Vector4[9];

        private void Relight(Volume v, float now)
        {
            // The slots: their lattice points and fade-ins.
            for (int i = 0; i < v.Slots; i++)
            {
                var k = v.Coord[i];
                float w = v.State[i] == SlotState.Ready ? Mathf.Max(1e-4f, Mathf.Clamp01((now - v.ReadyAt[i]) / Mathf.Max(0.01f, FadeSeconds))) : 0f;
                v.SlotData[i] = v.State[i] == SlotState.Empty ? new Vector4(-99999f, -99999f, -99999f, 0f) : new Vector4(k.x, k.y, k.z, w);
            }
            v.SlotBuf.SetData(v.SlotData);
            if (v.ReadyCount <= 0) return;
            // The sky's radiance from the lighting's SH (an irradiance in x: each band divided by the clamped cosine's), at the
            // lighting's own exposure between cameras; each camera's ratio goes on in the compose.
            var sh = _lighting.ShLin;
            _kxBase = Mathf.Max(1e-12f, _lighting.Kx);
            for (int i = 0; i < 9; i++) _skyQ[i] = new Vector4(sh[0, i] / Band[i], sh[1, i] / Band[i], sh[2, i] / Band[i], 0f);
            // The light: on whenever there is one; its map shadows the hits where it reaches (drawn along v.SunF, which trails the
            // light by up to SunMoveDegrees), the field's open share past it.
            bool light = LightNow(out var tNow, out var lx, out bool isSun);
            bool map = light && v.SunFront >= 0 && v.SunIsSun == isSun;
            var cs = _sky.InteriorCompute;
            int k0 = _kRelight;
            _cb.SetComputeBufferParam(cs, k0, IdBinsRO, v.Bins);
            _cb.SetComputeBufferParam(cs, k0, IdBinDir, _binDir);
            _cb.SetComputeBufferParam(cs, k0, IdSlot, v.SlotBuf);
            _cb.SetComputeBufferParam(cs, k0, IdSHRW, v.SH);
            _cb.SetComputeVectorArrayParam(cs, IdSkyQ, _skyQ);
            _cb.SetComputeVectorParam(cs, IdGrid, new Vector4(0f, v.Y0, 0f, v.S));
            _cb.SetComputeVectorParam(cs, IdDims, new Vector4(v.Dx, v.Dy, v.Dz, v.Sy));
            var travel = v.SunF;
            _cb.SetComputeVectorParam(cs, IdSunDir, new Vector4(-tNow.x, -tNow.y, -tNow.z, map ? 1f : 0f));
            _cb.SetComputeVectorParam(cs, IdSunX, light ? (Vector4)lx : Vector4.zero);
            _cb.SetComputeVectorParam(cs, IdSunC, new Vector4(v.SunCentre.x, v.SunCentre.y, v.SunCentre.z, v.SunHalf));
            _cb.SetComputeVectorParam(cs, IdSunF, new Vector4(travel.x, travel.y, travel.z, 0.25f));
            _cb.SetComputeVectorParam(cs, IdSunR, new Vector4(v.SunR.x, v.SunR.y, v.SunR.z, v.SunFront >= 0 ? v.Sun[v.SunFront].width : 1f));
            _cb.SetComputeVectorParam(cs, IdSunU, (Vector4)v.SunU);
            _cb.SetComputeVectorParam(cs, IdBounce, new Vector4(SkyBounce, SunBounce, Reach, Mathf.Clamp01(RoomLight)));
            // The room's light carries over from the last frame's sets only when they're this grid's, from the frame before.
            bool carry = v.RelitFrame == Time.frameCount - 1;
            _cb.SetComputeVectorParam(cs, IdMix, new Vector4(v.SkyK, v.SunK, carry ? _kxBase / Mathf.Max(1e-12f, v.RelitKx) : 0f, carry ? 1f : 0f));
            _cb.SetComputeVectorParam(cs, IdAlbedoMax, new Vector4(Mathf.Clamp(AlbedoMax, 0f, 0.95f), 0f, 0f, 0f));
            _cb.SetComputeTextureParam(cs, k0, IdSunMap, map ? v.Sun[v.SunFront] : NoMap());
            _bindField(_cb, cs, k0, 0.5f * (v.BoxMin + v.BoxMax));   // where each hit is: the field's read (off: every hit under cover)
            _cb.DispatchCompute(cs, k0, v.Slots, 1, 1);
            v.RelitFrame = Time.frameCount;
            v.RelitKx = _kxBase;
        }

        // The target bound while the computes read the atlases and maps (so none of them is still a target).
        private RenderTexture Dummy()
        {
            if (!_dummySun) _dummySun = Rt(1, 1, RenderTextureFormat.RFloat, "GO interior unbound target");
            return _dummySun;
        }

        // The relight's light map when there's none (not read then; never a target, so D3D11 has nothing to null).
        private RenderTexture NoMap()
        {
            if (!_noMap) _noMap = Rt(1, 1, RenderTextureFormat.RFloat, "GO interior no light map");
            return _noMap;
        }

        // The bins' directions and solid angles, as the reduce weighs them.
        private static Vector4[] BinTable()
        {
            var t = new Vector4[BinCount];
            float px = 2f / Face;
            int per = Face / 8;
            for (int b = 0; b < BinCount; b++)
            {
                int f = b / 64, bi = b % 64, bx = bi % 8, by = bi / 8;
                var d = Vector3.zero; float w = 0f;
                for (int j = 0; j < per; j++)
                for (int i = 0; i < per; i++)
                {
                    float x = (bx * per + i + 0.5f) * px - 1f, y = 1f - (by * per + j + 0.5f) * px;
                    float dw = px * px / Mathf.Pow(1f + x * x + y * y, 1.5f);
                    d += (FF[f] + x * FR[f] + y * FU[f]).normalized * dw;
                    w += dw;
                }
                d.Normalize();
                t[b] = new Vector4(d.x, d.y, d.z, w);
            }
            return t;
        }

        /// <summary>For the self-test: each bin's direction (xyz) and solid angle (w).</summary>
        public static Vector4[] BinDirections() => BinTable();

        // ================================================================ per camera

        /// <summary>Into the linear compose's buffer for its camera (LinearLighting.RecordCompose): the probes' globals, and the
        /// reflections' texture. Returns the texture to bind as UAV 1 for the compose's draw, or null.</summary>
        public RenderTexture RecordBind(CommandBuffer cb, Camera cam)
        {
            // This camera's captures, light map and relight first (the compose that follows sets its own targets).
            if (Enabled && Ready && cam && _mat && _binDir != null && _vols.TryGetValue(cam, out var work))
            {
                _camWatch.Restart();
                _cb = cb;
                try { RecordWork(work); }
                catch (Exception e)
                {
                    _log.LogWarning($"Interior probes: failed ({e.GetType().Name}: {e.Message}); off");
                    _failed = true;
                }
                finally { _cb = null; }
                LastCaptureMs = _camWatch.Elapsed.TotalMilliseconds;
            }
            bool probes = Enabled && Ready && cam && _vols.TryGetValue(cam, out var v) && v.ReadyCount > 0 && _skyVisOn(cam) && _lighting.SealedOf(cam) < 1f;
            RenderTexture spec = null;
            if (OccludesReflections(cam))
            {
                int w = cam.pixelWidth, h = cam.pixelHeight;
                if (!_spec.TryGetValue(cam, out spec) || !spec || spec.width != w || spec.height != h)
                {
                    if (spec) { spec.Release(); UnityEngine.Object.Destroy(spec); }
                    spec = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
                    { name = "GO interior reflections", enableRandomWrite = true, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
                    spec.Create();
                    _spec[cam] = spec;
                }
            }
            if (probes)
            {
                v = _vols[cam];
                float ratio = Mathf.Max(0f, _lighting.Kx) / _kxBase;
                float skyK = Mathf.Clamp01(1f - _lighting.SealedOf(cam)), sunK = Mathf.Clamp01(_lighting.SunShownOf(cam));
                cb.SetGlobalBuffer(IdSH, v.SH);
                cb.SetGlobalBuffer(IdMoments, v.Moments);
                cb.SetGlobalBuffer(IdSlot, v.SlotBuf);
                cb.SetGlobalBuffer(IdInfo, v.Info);
                cb.SetGlobalVector(IdGrid, new Vector4(0f, v.Y0, 0f, v.S));
                cb.SetGlobalVector(IdDims, new Vector4(v.Dx, v.Dy, v.Dz, v.Sy));
                // The shares go into the next relight's mix (they move slowly: a fade into a tunnel); the ratio is this frame's.
                v.SkyK = skyK; v.SunK = sunK;
                cb.SetGlobalVector(IdScale, new Vector4(ratio, ProbesJudgeOpen ? 1f : 0f, NormalBias * v.S, ViewBias * v.S));
                var lo = v.BoxMin; var hi = v.BoxMax;
                cb.SetGlobalVector(IdBoxMin, new Vector4(lo.x, lo.y, lo.z, BoxFade));
                cb.SetGlobalVector(IdBoxMax, new Vector4(hi.x, hi.y, hi.z, 0f));
                cb.SetGlobalVector(IdRefl, new Vector4(_lighting.SkyReflection, LeakTest ? 1f : 0f, CoverFull, LeakPower));
            }
            cb.SetGlobalVector(IdOn, new Vector4(probes ? 1f : 0f, Mathf.Clamp01(Strength), DebugView, spec ? 1f : 0f));
            if (spec)
            {
                cb.SetGlobalTexture(IdSpecTex, spec);
                cb.SetGlobalFloat(IdSpecOn, 1f);
            }
            else cb.SetGlobalFloat(IdSpecOn, 0f);
            return spec;
        }

        /// <summary>Whether a camera's sky reflection is occluded per pixel (the lighting then leaves out its indoor cut).</summary>
        public bool OccludesReflections(Camera cam) => Enabled && SpecOcclusion && Ready && cam && _skyVisOn(cam);

        /// <summary>After a camera's encode: the reflections' texture no longer this frame's.</summary>
        public static void Shut(CommandBuffer cb) { cb.SetGlobalFloat(IdSpecOn, 0f); cb.SetGlobalVector(IdOn, Vector4.zero); }

        // ================================================================ the self-test's

        /// <summary>The grid round a camera, in words.</summary>
        public string StateOf(Camera cam)
        {
            if (!cam || !_vols.TryGetValue(cam, out var v)) return cam && Wants(cam) ? "wanted, no grid yet" : "no grid (not covered, sealed, or the linear path off)";
            int q = 0, solid = 0;
            int stale = 0;
            for (int i = 0; i < v.Slots; i++) { if (v.State[i] == SlotState.Queued) q++; else if (v.State[i] == SlotState.Solid) solid++; if (v.Stale[i]) stale++; }
            return $"grid {v.Dx}x{v.Dy}x{v.Dz} at {v.ProbePos(v.Base)}{(v.Wanted ? "" : " (not wanted now)")}: {v.ReadyCount} probes ready ({stale} to capture again), {q} queued, {solid} inside walls; " +
                   $"{v.Scenes.Count} scenes round it{(v.ScenesReady ? "" : " (being indexed)")}; light map {(v.SunFront >= 0 ? (v.SunIsSun ? "sun" : "moon") : v.SunJob ? "being drawn" : "none")}";
        }

        /// <summary>Every probe the camera wants is captured (or inside a wall), its scenes indexed and its light map drawn
        /// (when the camera had a sun or moon at its last recording: the game hides it in a road tunnel, and the lighting's
        /// light is the last camera's, so it's judged as the recording saw it, not now).</summary>
        public bool Settled(Camera cam)
        {
            if (!cam || !_vols.TryGetValue(cam, out var v) || !v.ScenesReady || v.Job >= 0 || v.SunJob) return false;
            for (int i = 0; i < v.Slots; i++) if (v.State[i] == SlotState.Queued || v.Stale[i]) return false;
            return v.ReadyCount > 0 && (v.SunFront >= 0 && v.SunBase == v.Base || !v.LightSeen);
        }

        /// <summary>The exposure (Kx) the probes were last relit at: their light / this is the light itself.</summary>
        public float KxBase => _kxBase;

        public int ReadyOf(Camera cam) => cam && _vols.TryGetValue(cam, out var v) ? v.ReadyCount : 0;

        /// <summary>Every probe of the camera's grid captured again, in place (the capture's whole cost, with no pop).</summary>
        public void Again(Camera cam) { if (cam && _vols.TryGetValue(cam, out var v)) Requeue(v); }

        /// <summary>The compose's read at points with normals, seen from eye, at the lighting's own exposure (the camera's mix
        /// of the sky and sun sets, as the compose reads it): per point (E rgb, coverage) and (the reflection's room light rgb, 0). leak: the Chebyshev test. Waits for
        /// the GPU.</summary>
        public Vector4[] At(Camera cam, Vector3[] points, Vector3[] normals, Vector3 eye, bool leak = true)
        {
            int n = points?.Length ?? 0;
            var res = new Vector4[2 * n];
            if (n == 0 || !Ready || !cam || !_vols.TryGetValue(cam, out var v) || v.ReadyCount <= 0) return res;
            var pos = new ComputeBuffer(n, 16); var nrm = new ComputeBuffer(n, 16); var eyes = new ComputeBuffer(n, 16); var outb = new ComputeBuffer(2 * n, 16);
            try
            {
                var pv = new Vector4[n]; var nv = new Vector4[n]; var ev = new Vector4[n];
                for (int i = 0; i < n; i++)
                {
                    pv[i] = points[i];
                    nv[i] = normals != null && i < normals.Length ? (Vector4)normals[i] : (Vector4)Vector3.up;
                    ev[i] = eye;
                }
                pos.SetData(pv); nrm.SetData(nv); eyes.SetData(ev);
                var cs = _sky.InteriorCompute;
                cs.SetBuffer(_kAt, IdSH, v.SH);
                cs.SetBuffer(_kAt, IdMoments, v.Moments);
                cs.SetBuffer(_kAt, IdSlot, v.SlotBuf);
                cs.SetBuffer(_kAt, IdInfo, v.Info);
                cs.SetVector(IdOn, new Vector4(1f, 1f, 0f, 0f));
                cs.SetVector(IdGrid, new Vector4(0f, v.Y0, 0f, v.S));
                cs.SetVector(IdDims, new Vector4(v.Dx, v.Dy, v.Dz, v.Sy));
                cs.SetVector(IdScale, new Vector4(1f, 1f, NormalBias * v.S, ViewBias * v.S));
                var lo = v.BoxMin; var hi = v.BoxMax;
                cs.SetVector(IdBoxMin, new Vector4(lo.x, lo.y, lo.z, BoxFade));
                cs.SetVector(IdBoxMax, new Vector4(hi.x, hi.y, hi.z, 0f));
                cs.SetVector(IdRefl, new Vector4(1f, leak ? 1f : 0f, CoverFull, LeakPower));
                cs.SetBuffer(_kAt, IdAtPos, pos);
                cs.SetBuffer(_kAt, IdAtNrm, nrm);
                cs.SetBuffer(_kAt, IdAtEye, eyes);
                cs.SetBuffer(_kAt, IdAtOut, outb);
                cs.SetInt(IdAtCount, n);
                cs.Dispatch(_kAt, (n + 63) / 64, 1, 1);
                outb.GetData(res);
            }
            finally { pos.Release(); nrm.Release(); eyes.Release(); outb.Release(); }
            return res;
        }

        /// <summary>The ready probe nearest a point: its position, its bins (768: per bin (albedo rgb, open share) and (normal,
        /// the hits' mean distance)), its info (valid, open share, hit share, back faces) and its 27 SH coefficients (sky set, sun set, the camera's mix). Waits for
        /// the GPU. False without one.</summary>
        public bool Probe(Camera cam, Vector3 near, out Vector3 at, out Vector4[] bins, out Vector4 info, out Vector4[] sh)
        {
            at = default; bins = null; info = default; sh = null;
            if (!cam || !_vols.TryGetValue(cam, out var v) || v.ReadyCount <= 0) return false;
            int best = -1; float bd = float.MaxValue;
            for (int i = 0; i < v.Slots; i++)
            {
                if (v.State[i] != SlotState.Ready) continue;
                float d = (v.ProbePos(v.Coord[i]) - near).sqrMagnitude;
                if (d < bd) { bd = d; best = i; }
            }
            if (best < 0) return false;
            at = v.ProbePos(v.Coord[best]);
            var all = new Vector4[v.Slots * BinCount * 2];
            v.Bins.GetData(all);
            bins = new Vector4[BinCount * 2];
            Array.Copy(all, best * BinCount * 2, bins, 0, BinCount * 2);
            var inf = new Vector4[v.Slots];
            v.Info.GetData(inf);
            info = inf[best];
            var s = new Vector4[v.Slots * ShPerSlot];
            v.SH.GetData(s);
            sh = new Vector4[ShPerSlot];
            Array.Copy(s, best * ShPerSlot, sh, 0, ShPerSlot);
            return true;
        }

        /// <summary>The bin (0 to 383) a direction falls in, as Interior.cginc's GO_IBin.</summary>
        public static int Bin(Vector3 d)
        {
            float ax = Mathf.Abs(d.x), ay = Mathf.Abs(d.y), az = Mathf.Abs(d.z);
            int f = ax >= ay && ax >= az ? (d.x > 0f ? 0 : 1) : ay >= az ? (d.y > 0f ? 2 : 3) : (d.z > 0f ? 4 : 5);
            float fz = Mathf.Max(Vector3.Dot(d, FF[f]), 1e-6f);
            float x = Vector3.Dot(d, FR[f]) / fz, y = Vector3.Dot(d, FU[f]) / fz;
            int i = Mathf.Clamp(Mathf.FloorToInt((x + 1f) * 4f), 0, 7), j = Mathf.Clamp(Mathf.FloorToInt((1f - y) * 4f), 0, 7);
            return f * 64 + j * 8 + i;
        }

        /// <summary>For the self-test's leak check: the 8 probes the compose's read takes for a point p with unit normal n seen
        /// from eye, as Interior.cginc's GO_InteriorRad picks them (the point moved along the normal and toward the eye by the
        /// biases, the lookup clamped to the grid), whether each is ready (captured and not inside a wall), its mean distance
        /// toward the moved point, and the weight its distance test gives that point (Chebyshev to LeakPower; 1 within the mean). At:
        /// the moved point, from which the test measures. Empty where the read gives the point nothing (past the box's fade).
        /// Waits for the GPU.</summary>
        public List<(Vector3 Probe, bool Ready, float Mean, float Weight, Vector3 At)> Corners(Camera cam, Vector3 p, Vector3 n, Vector3 eye)
        {
            var res = new List<(Vector3, bool, float, float, Vector3)>();
            if (!cam || !_vols.TryGetValue(cam, out var v) || v.ReadyCount <= 0) return res;
            var lo = v.BoxMin; var hi = v.BoxMax;
            var o = Vector3.Max(lo - p, p - hi);
            if (Mathf.Max(0f, Mathf.Max(o.x, Mathf.Max(o.y, o.z))) >= BoxFade) return res;
            var mom = new Vector2[v.Slots * BinCount];
            v.Moments.GetData(mom);
            var inf = new Vector4[v.Slots];
            v.Info.GetData(inf);
            var q = p + n.normalized * (NormalBias * v.S) + (eye - p).normalized * (ViewBias * v.S);
            var cl = Vector3.Max(lo, Vector3.Min(hi, q));
            var c0 = new Vector3Int(Mathf.FloorToInt(cl.x / v.S), Mathf.FloorToInt((cl.y - v.Y0) / v.Sy), Mathf.FloorToInt(cl.z / v.S));
            for (int k = 0; k < 8; k++)
            {
                var c = c0 + new Vector3Int(k & 1, (k >> 1) & 1, k >> 2);
                int slot = v.SlotOf(c);
                bool ready = v.State[slot] == SlotState.Ready && v.Coord[slot] == c && inf[slot].x > 0.5f;
                var pp = v.ProbePos(c);
                var d = q - pp;
                float r = d.magnitude;
                var m = r > 1e-3f ? Moments(mom, slot, d / r) : Vector2.zero;
                float w = 1f;
                if (LeakTest && r > 1e-3f && r > m.x)
                {
                    float var = Mathf.Max(Mathf.Abs(m.y - m.x * m.x), 0.01f), dd = r - m.x;
                    w = Mathf.Pow(var / (var + dd * dd), Mathf.Max(LeakPower, 0.5f));
                }
                res.Add((pp, ready, m.x, w, q));
            }
            return res;
        }

        // As Interior.cginc's GO_IMoments: bilinear between the bins' centres on the direction's face.
        private static Vector2 Moments(Vector2[] mom, int slot, Vector3 d)
        {
            float ax = Mathf.Abs(d.x), ay = Mathf.Abs(d.y), az = Mathf.Abs(d.z);
            int f = ax >= ay && ax >= az ? (d.x > 0f ? 0 : 1) : ay >= az ? (d.y > 0f ? 2 : 3) : (d.z > 0f ? 4 : 5);
            float fz = Mathf.Max(Vector3.Dot(d, FF[f]), 1e-6f);
            float x = Vector3.Dot(d, FR[f]) / fz, y = Vector3.Dot(d, FU[f]) / fz;
            float u = Mathf.Clamp((x + 1f) * 4f - 0.5f, 0f, 7f), v = Mathf.Clamp((1f - y) * 4f - 0.5f, 0f, 7f);
            int i0 = (int)u, j0 = (int)v, i1 = Mathf.Min(i0 + 1, 7), j1 = Mathf.Min(j0 + 1, 7);
            float fu = u - i0, fv = v - j0;
            int b = slot * BinCount + f * 64;
            var a = Vector2.Lerp(mom[b + j0 * 8 + i0], mom[b + j0 * 8 + i1], fu);
            var c = Vector2.Lerp(mom[b + j1 * 8 + i0], mom[b + j1 * 8 + i1], fu);
            return Vector2.Lerp(a, c, fv);
        }

        /// <summary>The bake's sky-visibility layer V at the ready probe nearest a point (r7-bake.md 1.3: the orthonormal L2
        /// projection of the directions above the horizon that escape, within the reach: coefficient 0 is 0.282095 x the open
        /// solid angle, 1.7725 with the whole upper hemisphere open), with the probe's lattice index (its position / the spacing:
        /// the bake's with the default 2 m). Waits for the GPU. Null without one.</summary>
        public float[] VisibilitySH(Camera cam, Vector3 near, out Vector3Int lattice)
        {
            lattice = default;
            if (!cam || !_vols.TryGetValue(cam, out var v) || v.ReadyCount <= 0) return null;
            int best = -1; float bd = float.MaxValue;
            for (int i = 0; i < v.Slots; i++)
            {
                if (v.State[i] != SlotState.Ready) continue;
                float d = (v.ProbePos(v.Coord[i]) - near).sqrMagnitude;
                if (d < bd) { bd = d; best = i; }
            }
            if (best < 0) return null;
            var all = new float[v.Slots * 9];
            v.VisSH.GetData(all);
            var r = new float[9];
            Array.Copy(all, best * 9, r, 0, 9);
            lattice = v.Coord[best];
            return r;
        }

        /// <summary>The ready probes' positions and infos (valid, open share, hit share, back faces). Waits for the GPU.</summary>
        public List<(Vector3 At, Vector4 Info)> Probes(Camera cam)
        {
            var res = new List<(Vector3, Vector4)>();
            if (!cam || !_vols.TryGetValue(cam, out var v) || v.ReadyCount <= 0) return res;
            var inf = new Vector4[v.Slots];
            v.Info.GetData(inf);
            for (int i = 0; i < v.Slots; i++) if (v.State[i] == SlotState.Ready) res.Add((v.ProbePos(v.Coord[i]), inf[i]));
            return res;
        }

        public void Dispose()
        {
            ModWorld.Loaded -= _onWorld;
            SceneManager.sceneUnloaded -= OnUnloaded;
            SceneManager.sceneLoaded -= OnLoaded;
            foreach (var v in _vols.Values) Release(v);
            _vols.Clear();
            foreach (var rt in _spec.Values) if (rt) { rt.Release(); UnityEngine.Object.Destroy(rt); }
            _spec.Clear();
            _binDir?.Release();
            if (_dummySun) { _dummySun.Release(); UnityEngine.Object.Destroy(_dummySun); }
            if (_noMap) { _noMap.Release(); UnityEngine.Object.Destroy(_noMap); }
            if (_mat) UnityEngine.Object.Destroy(_mat);
            Shader.SetGlobalFloat(IdSpecOn, 0f);
            Shader.SetGlobalVector(IdOn, Vector4.zero);
        }
    }
}
