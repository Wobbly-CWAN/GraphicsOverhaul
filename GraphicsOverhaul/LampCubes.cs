// Static occlusion cubes for the point lights (part of the lamp shadows). The live shadows can afford only the setting's few
// lights a frame (each costs a cube's casters drawn on the CPU every frame); the rest stood under the guard, whose top-down
// height map can't tell one storey from the next or one room from another under the same roof: lamp-leak found a light under
// the bank's floor lighting the room above through it (108527 pixels at Medium, every one over 1.5 times the reference).
// So each point light near the camera gets, once, a small cube of the distances from it to the opaque scene, which it carries
// as its cookie; the deferred shader (DeferredShading.shader GOCubeStatic) compares each pixel's distance with it and lights
// only what the light sees.
// Drawn as the height field draws its tiles (Occlusion.cs): from the field's index of the renderers by place (FieldIndex.cs),
// renderer by renderer into a command buffer, a slice a frame within CubeBudgetMs of the main thread, with no camera and so no
// cull of the whole scene (a camera's RenderToCubemap cost 1.7 to 1.9 ms of the main thread a face, 34 ms at worst: lamp-leak
// run l). The shader (LampCube.shader) projects each face itself and keeps the nearest distance by a min blend; a cube is drawn
// into a spare and swapped in whole, so a light never reads a half-drawn one.
// What it holds is what was at rest there when drawn (doors, parked vehicles, props included), without the characters, the
// bodies in motion, skinned meshes, the glass, or what encloses the light closely (its own small fixture, a lamp's shell: the
// jelly lamps lit nothing round them); the live shadows add the movers and the soft edges for the lights that count most. A
// cube is drawn again when a body it holds moves (a door swung, a car driven off: else the cube keeps their old place, lamp-leak's
// village-close), one it left out comes to rest, or the index lists renderers in its reach (a chunk's objects coming on),
// checked a few hundred bodies a frame. A light that moves is drawn again, and one that keeps moving keeps the guard. A light
// with a cookie of its own keeps it (and the guard).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace GraphicsOverhaul
{
    internal sealed partial class LampShadows
    {
        /// <summary>Set by the plugin: the bundle's shaders (LampCube).</summary>
        public SkyFeature Sky;
        /// <summary>Set by the plugin: the height field, whose renderers' index the cubes draw from.</summary>
        public OcclusionFeature Occ;
        public bool CubeOn = true;   // the shader reads them (the self-test's switch: the cubes stay drawn either way)
        // Half floats (-1 / (1 + d) to about 1 cm at 20 m), no depth buffer (the blend keeps the nearest): 128 a face on Low,
        // 0.2 MB a cube (the kids' 4 GB card); 256 from Medium, 0.8 MB a cube, 25 to 40 MB for the 34 to 51 cubes of the village
        // and city views, 75 MB at the cap. At 128 a texel is 20 cm at 13 m, and the read's normal offset of a texel moved a
        // wall's edge some 5 px at 30 m (lamp-leak village-close, the garage's jambs); at 256, 10 cm.
        public static int CubeRes(LampShadowQuality q) => q == LampShadowQuality.Low ? 128 : 256;
        public int FixedCubeRes = 0;   // the self-test's: over 0, every static cube this size
        private int CubeResNow => FixedCubeRes > 0 ? FixedCubeRes : CubeRes(_quality.Value);
        public float CubeRadius = 100f;   // lights within this of the camera (on x and z: the game's lit square, LightReach.Edge)
        public int MaxCubes = 96;
        // The static read compares the receiver's plane at each texel (DeferredShading's GOCubeStatic), so it needs no normal
        // offset: a whole texel of one kept acne off a driveway and a curb but moved window light on the ground at a grazing
        // angle by some three texels (4900 to 6900 px of bands in lamp-leak village-close, against the reference).
        public float CubeBias = 0.03f;
        /// <summary>The cubes' main-thread time a frame (ms): the walk, the draws recorded and the buffer's run.</summary>
        public float CubeBudgetMs = 0.3f;
        /// <summary>A renderer whose bounds hold the light with every side within this (m) encloses it (a lamp's shell): not a
        /// caster for that light. A room's walls stand farther off on some side. Lamp-leak's survey of the 965 meshes holding a
        /// light with a cube (run n, the village and the city): the jelly lamp's body has its farthest side at 1.49 m, the
        /// next is a ladder round a strip light at 2.68 m, then the lifts round their lights (3.36 m, rooms: drawn), and 945
        /// over 6 m (houses); 2 m sits mid-gap.</summary>
        public float ShellReach = 2f;
        private const float CubeNear = 0.05f;
        /// <summary>The self-test's: the draws recorded and the main-thread time of the last Update's cube work; the cubes
        /// ready, finished, and the time over the frames that worked.</summary>
        public int LastCubeDraws { get; private set; }
        public double LastCubeMs { get; private set; }
        public int CubesReady { get; private set; }
        public int CubesDrawn { get; private set; }
        public long CubeDrawsTotal { get; private set; }
        public double CubeMsTotal { get; private set; }
        public double CubeMsMax { get; private set; }
        public int CubeFrames { get; private set; }
        public bool CubeBusy => _job.L != null;
        public void ResetCubeCosts() { CubesDrawn = 0; CubeDrawsTotal = 0; CubeMsTotal = 0; CubeMsMax = 0; CubeFrames = 0; }
        private const string CubeName = "GraphicsOverhaul lamp cube";
        public static bool IsCube(Texture t) => t && t.name == CubeName;

        private sealed class Cube
        {
            public RenderTexture Rt; public int Res, Redraws, Items, Draws, Skinned, Terrains; public Vector3 Pos; public bool Ready, Stale; public float DrawnAt;
            public int Version;   // one more each time a drawing is swapped in (its lists with it): the live casters' cache key
            public readonly List<Renderer> Hide = new List<Renderer>();     // left out: its fixture, shells, the bodies in motion
            public readonly List<Renderer> Shells = new List<Renderer>();   // of those, what encloses it
            public readonly HashSet<int> DrawnIds = new HashSet<int>();     // the renderers drawn (the self-test's)
            public readonly List<Renderer> Drawn = new List<Renderer>();     // and themselves: its live shadow's casters (CastBothSides)
            public readonly HashSet<Material> Glass = new HashSet<Material>();   // the glass in its reach: no caster of its live shadow
            public readonly List<Held> Bodies = new List<Held>();   // the bodies in its reach when drawn: at rest (drawn) or moving (left out)
            public string Why;                                      // the last redraw's cause (the self-test's)
            public readonly HashSet<Rigidbody> Restless = new HashSet<Rigidbody>();   // moved again within 3 s of a redraw: left out for good
        }
        private struct Held { public Rigidbody B; public Vector3 P; public Quaternion R; public bool Moving, Restless; }
        private static bool InMotion(Rigidbody b) => !b.isKinematic && !b.IsSleeping() && (b.velocity.sqrMagnitude > 0.01f || b.angularVelocity.sqrMagnitude > 0.01f);
        private int _staleAt;   // the round robin's place in the cubes (bodies checked a frame: StaleChecks)
        public int StaleChecks = 300;
        private readonly Dictionary<Light, Cube> _cubes = new Dictionary<Light, Cube>();
        private readonly HashSet<Light> _movers = new HashSet<Light>();
        private Vector3 _cubeAt;
        private bool _cubeAtSet;
        private int _cubeMask = ~0, _charMask = -1;
        private readonly Collider[] _overlap = new Collider[1024];
        private readonly HashSet<Rigidbody> _bodies = new HashSet<Rigidbody>();
        private static readonly int IdCubeCenter = Shader.PropertyToID("_GOCubeCenter"), IdCubeFace = Shader.PropertyToID("_GOCubeFace"),
            IdLampCube = Shader.PropertyToID("_GOLampCube"), IdCutoff = Shader.PropertyToID("_Cutoff");

        // ---- the drawing: one cube at a time, a slice a frame ----
        private struct Job
        {
            public Light L; public Cube C; public Vector3 P; public float Reach;
            public int Phase;        // 0 the bodies in reach, 1 the index's renderers, 2 the faces' draws
            public int Bodies, BodyAt;   // the overlap's colliders, and the next
            public int Face, Item;   // the draw's place
            public bool FaceOpen;    // the face was cleared (its draws go on next frame)
        }
        private Job _job;

        // The terrains round the job's light (not renderers: the index has none), each a grid on its heightmap's samples over the
        // light's reach, at most TerrainCells a side, lowered TerrainDrop (Unity draws the terrain simplified, a little off its
        // samples: the ground the light falls on stays in front of the grid). Lamp-leak run m: a yard below a house on a slope
        // lit by its lights through the hill (the physics rays from the yard met the terrain first on 87 of 304, the cube saw
        // through on 176).
        public int TerrainCells = 128;
        public float TerrainDrop = 0.25f;
        private struct TerrainDraw { public Texture Height, Holes; public Vector4 Pos, Size, Grid; public int Mask; }
        private readonly List<TerrainDraw> _terrainDraws = new List<TerrainDraw>();
        private MaterialPropertyBlock _terrainMpb;
        private static readonly int IdTerrainHeight = Shader.PropertyToID("_GOTerrainHeight"), IdTerrainHoles = Shader.PropertyToID("_GOTerrainHoles"),
            IdTerrainPos = Shader.PropertyToID("_GOTerrainPos"), IdTerrainSize = Shader.PropertyToID("_GOTerrainSize"),
            IdTerrainGrid = Shader.PropertyToID("_GOTerrainGrid"), IdTerrainDrop = Shader.PropertyToID("_GOTerrainDrop");
        public int LastTerrains { get; private set; }

        private void ListTerrains(Vector3 p, float r)
        {
            _terrainDraws.Clear();
            foreach (var t in Terrain.activeTerrains)
            {
                if (!t || !t.isActiveAndEnabled) continue;
                var td = t.terrainData;
                var hm = td ? td.heightmapTexture : null;
                if (!hm) continue;
                var tp = t.GetPosition(); var sz = td.size;
                float xa = Mathf.Max(tp.x, p.x - r), xb = Mathf.Min(tp.x + sz.x, p.x + r);
                float za = Mathf.Max(tp.z, p.z - r), zb = Mathf.Min(tp.z + sz.z, p.z + r);
                if (xa >= xb || za >= zb) continue;
                int res = td.heightmapResolution;
                float cell = sz.x / Mathf.Max(1, res - 1);
                float span = Mathf.Max(xb - xa, zb - za);
                if (span / cell > TerrainCells) cell *= Mathf.Ceil(span / cell / TerrainCells);
                float x0 = tp.x + Mathf.Floor((xa - tp.x) / cell) * cell, z0 = tp.z + Mathf.Floor((za - tp.z) / cell) * cell;
                int n = Mathf.Min(TerrainCells, Mathf.CeilToInt(Mathf.Max(xb - x0, zb - z0) / cell));
                var lb = td.bounds;
                var b = new Bounds();
                b.SetMinMax(new Vector3(x0, tp.y + lb.min.y - TerrainDrop, z0), new Vector3(x0 + n * cell, tp.y + lb.max.y, z0 + n * cell));
                int mask = FaceMask(b, p);
                if (mask == 0) continue;
                var holes = td.holesTexture;
                _terrainDraws.Add(new TerrainDraw
                {
                    Height = hm, Holes = holes ? holes : Texture2D.whiteTexture, Mask = mask,
                    Pos = new Vector4(tp.x, tp.y, tp.z, res), Size = new Vector4(sz.x, sz.y, sz.z, sz.y / (32766f / 65535f)),
                    Grid = new Vector4(x0, z0, cell, n),
                });
            }
        }

        private int DrawTerrains(CommandBuffer cb, int face)
        {
            int draws = 0;
            foreach (var d in _terrainDraws)
            {
                if ((d.Mask & (1 << face)) == 0 || !d.Height) continue;
                _terrainMpb ??= new MaterialPropertyBlock();
                _terrainMpb.Clear();
                _terrainMpb.SetTexture(IdTerrainHeight, d.Height);
                _terrainMpb.SetTexture(IdTerrainHoles, d.Holes ? d.Holes : Texture2D.whiteTexture);
                _terrainMpb.SetVector(IdTerrainPos, d.Pos);
                _terrainMpb.SetVector(IdTerrainSize, d.Size);
                _terrainMpb.SetVector(IdTerrainGrid, d.Grid);
                _terrainMpb.SetFloat(IdTerrainDrop, TerrainDrop);
                int n = (int)d.Grid.w;
                cb.DrawProcedural(Matrix4x4.identity, _cubeMat, 2, MeshTopology.Triangles, n * n * 6, 1, _terrainMpb);
                draws++;
            }
            return draws;
        }
        private readonly FieldIndex.Walk _walk = new FieldIndex.Walk();
        private struct Item { public Renderer R; public int Mask; public Prep P; }
        private sealed class Prep { public MeshFilter Mf; public Mesh Mesh; public int[] Kind, Sub; public Material[] Glass; }   // per material: -1 none, 0 plain, k cut by _cubeCut[k]; its glass
        private readonly HashSet<Material> _glassTmp = new HashSet<Material>();   // the job's glass, the cube's at Finish
        // The job's left-out renderers, shells and bodies, the cube's at Finish with its texture: while a cube is drawn again
        // the old drawing stays in use, and its lists with it (the live shadows leave out its light's fixture by them; cleared at
        // a redraw's start, a jelly lamp's own body cast into its live cube till the redraw ended, its room lit in a pool only).
        private readonly List<Renderer> _hideNew = new List<Renderer>(), _shellsNew = new List<Renderer>();
        private readonly List<Held> _bodiesNew = new List<Held>();
        private readonly List<Item> _items = new List<Item>();
        private readonly HashSet<int> _itemIds = new HashSet<int>();
        private readonly HashSet<Renderer> _movingR = new HashSet<Renderer>();
        private readonly List<Renderer> _rTmp = new List<Renderer>();
        private readonly List<Material> _matTmp = new List<Material>();
        private readonly List<Rect> _addedTmp = new List<Rect>();
        private readonly Dictionary<int, Prep> _preps = new Dictionary<int, Prep>();
        private readonly Dictionary<Material, int> _cubeKind = new Dictionary<Material, int>();
        private readonly List<Material> _cubeCut = new List<Material> { null };
        private Material _cubeMat;
        private RenderTexture _spare;   // the cube being drawn, swapped in when whole
        private CommandBuffer _cubeCb;
        private readonly Stopwatch _cubeWatch = new Stopwatch();
        private float _runUs = 2f, _runFixedMs = 0.05f;   // a run of the buffer: a fixed part and a part per draw (ms, us), eased
        // What the frames the budget stopped ran over it, summed in: taken off the budget, so they average the budget on a slower
        // machine too (the laptop ran 0.36 ms on average at 0.3, lampleak-m-win; Linux 0.32).
        private float _trim;
        private bool _stopped;
        private bool _indexKept, _blendChecked, _blendOk;

        private bool CubesWanted => _quality.Value != LampShadowQuality.Off && Sky != null && Sky.LampCubeShader && Occ != null && _blendOk;

        /// <summary>From Before, on a camera the linear lighting runs on: where the cubes are wanted, and the shader's terms.</summary>
        private void CubesBefore(Camera cam)
        {
            _cubeAt = cam.transform.position;
            _cubeMask = cam.cullingMask;
            _cubeAtSet = true;
            Shader.SetGlobalVector(IdLampCube, CubeOn && CubesWanted ? new Vector4(1f, CubeBias, 0f, CubeResNow) : Vector4.zero);
        }

        private static float Cheb(Vector3 a, Vector3 b) => Mathf.Max(Mathf.Abs(a.x - b.x), Mathf.Abs(a.z - b.z));
        private float ReachOf(Light l) => l.range * Mathf.Max(1f, GuardReach) * 1.05f;   // the game's range (the reach stretches it per camera)

        /// <summary>Once a frame: drops the cubes no longer wanted and goes on drawing the nearest light that needs one.</summary>
        private void UpdateCubes()
        {
            LastCubeDraws = 0;
            LastCubeMs = 0;
            if (!_blendChecked)
            {
                _blendChecked = true;
                _blendOk = SystemInfo.SupportsBlendingOnRenderTextureFormat(RenderTextureFormat.RHalf);
                if (!_blendOk) _log.LogWarning("Lamp shadows: this card can't blend half floats; the static cubes are off (the guard stands in)");
            }
            if (Occ != null && !_indexKept) { _indexKept = true; Occ.KeepIndex.Add(IndexWanted); }
            _cubeWatch.Restart();
            _stopped = false;
            bool want = CubesWanted && _cubeAtSet;
            int res = CubeResNow;
            List<Light> gone = null;
            int ready = 0;
            foreach (var kv in _cubes)
            {
                var l = kv.Key;
                if (!want || !l || kv.Value.Res != res || Cheb(l.transform.position, _cubeAt) > 1.25f * CubeRadius) (gone ??= new List<Light>()).Add(l);
                else if (kv.Value.Ready) ready++;
            }
            if (gone != null) foreach (var l in gone) FreeCube(l);
            CubesReady = ready;
            if (!want) { _job = default; return; }
            var index = Occ.Renderers;
            if (!index.Ready) return;   // a cube drawn now would miss what isn't listed yet
            _movers.RemoveWhere(l => !l);
            if (index.TakeAddedCubes(_addedTmp))
            {
                foreach (var kv in _cubes)
                {
                    var c = kv.Value;
                    if (c.Stale || !c.Ready && !ReferenceEquals(c, _job.C)) continue;   // the one being drawn may have passed them
                    float r = ReachOf(kv.Key);
                    foreach (var a in _addedTmp)
                        if (c.Pos.x + r >= a.xMin && c.Pos.x - r <= a.xMax && c.Pos.z + r >= a.yMin && c.Pos.z - r <= a.yMax) { c.Stale = true; c.Why = "renderers listed in its reach"; break; }
                }
                _addedTmp.Clear();
            }

            if (_job.L != null && !JobStillGood())
            {
                // Dropped half drawn (its light went off, as the game's chunks turn lights off, or moved): the cube keeps its old
                // picture and lists, and is drawn again whole when its light is back (it may have moved meanwhile).
                if (_job.C != null && _job.C.Ready) { _job.C.Stale = true; _job.C.Why = "its drawing was stopped"; }
                _job = default;
            }
            if (_job.L != null || StartNext(res)) Work(index);
            CheckStale();   // with what's left of the budget
            Account();
        }

        private bool IndexWanted() => CubesWanted && _cubeAtSet;

        private void Account()
        {
            LastCubeMs = _cubeWatch.Elapsed.TotalMilliseconds;
            if (_stopped) _trim = Mathf.Clamp(_trim + 0.1f * (float)(LastCubeMs - CubeBudgetMs), 0f, 0.6f * CubeBudgetMs);
            if (LastCubeDraws == 0 && _job.L == null) return;
            CubeFrames++;
            CubeMsTotal += LastCubeMs;
            CubeMsMax = Math.Max(CubeMsMax, LastCubeMs);
            CubeDrawsTotal += LastCubeDraws;
        }

        // The job's light is still there, where it was, and its cube still wanted.
        private bool JobStillGood()
        {
            var l = _job.L;
            return l && l.isActiveAndEnabled && _cubes.TryGetValue(l, out var c) && ReferenceEquals(c, _job.C) &&
                   (l.transform.position - _job.P).sqrMagnitude <= 0.0025f;
        }

        // The nearest light that needs its cube drawn (again), started.
        private bool StartNext(int res)
        {
            Light next = null;
            float best = float.MaxValue;
            foreach (var l in _points)
            {
                if (!l || !l.isActiveAndEnabled || l.intensity <= 0f || _movers.Contains(l)) continue;
                if (l.cookie && !IsCube(l.cookie)) continue;   // the game's own cookie
                var p = l.transform.position;
                if (Cheb(p, _cubeAt) > CubeRadius) continue;
                if (_cubes.TryGetValue(l, out var c))
                {
                    bool moved = (c.Pos - p).sqrMagnitude > 0.0025f;
                    if (c.Ready && !moved && !c.Stale) continue;
                    if (moved && c.Ready && Time.unscaledTime - c.DrawnAt < 3f) { FreeCube(l); _movers.Add(l); continue; }   // it keeps moving
                }
                float d = (p - _cubeAt).sqrMagnitude;
                if (d < best) { best = d; next = l; }
            }
            if (next == null) return false;
            if (!_cubes.TryGetValue(next, out var cube))
            {
                if (_cubes.Count >= MaxCubes)
                {
                    Light far = null;
                    float fd = -1f;
                    foreach (var kv in _cubes) { float d = kv.Key ? (kv.Key.transform.position - _cubeAt).sqrMagnitude : float.MaxValue; if (d > fd) { fd = d; far = kv.Key; } }
                    if ((object)far == null || fd <= best) return false;
                    FreeCube(far);
                }
                _cubes[next] = cube = new Cube { Res = res };
            }
            var pos = next.transform.position;
            _job = new Job { L = next, C = cube, P = pos, Reach = ReachOf(next) };
            if (cube.Ready) cube.Redraws++;
            cube.Stale = false;
            _hideNew.Clear(); _shellsNew.Clear(); _bodiesNew.Clear();
            cube.Skinned = 0;
            _items.Clear(); _itemIds.Clear(); _movingR.Clear(); _bodies.Clear(); _glassTmp.Clear();
            if (_charMask == -1)
            {
                _charMask = 0;
                foreach (var ln in new[] { "Player", "Ragdoll", "Character" }) { int n = LayerMask.NameToLayer(ln); if (n >= 0) _charMask |= 1 << n; }
            }
            _job.Bodies = Physics.OverlapSphereNonAlloc(pos, _job.Reach, _overlap, ~0, QueryTriggerInteraction.Ignore);
            ListTerrains(pos, _job.Reach);
            LastTerrains = _terrainDraws.Count;
            var index = Occ.Renderers;
            float cs = index.CellSize, r = _job.Reach;
            float x0 = Mathf.Floor((pos.x - r) / cs) * cs, z0 = Mathf.Floor((pos.z - r) / cs) * cs;
            float side = Mathf.Max(Mathf.Ceil((pos.x + r) / cs) * cs - x0, Mathf.Ceil((pos.z + r) / cs) * cs - z0);
            index.Begin(_walk, new Rect(x0, z0, side, side), 2);
            return true;
        }

        private bool Spent(double reserveMs)
        {
            if (_cubeWatch.Elapsed.TotalMilliseconds + reserveMs < CubeBudgetMs - _trim) return false;
            _stopped = true;
            return true;
        }
        private double RunMs(int draws) => draws > 0 ? _runFixedMs + 0.001 * _runUs * draws : 0;

        // The job's slices for this frame, within the budget (the buffer's run counted ahead), then the run.
        private void Work(FieldIndex index)
        {
            ref var j = ref _job;
            var c = j.C;
            int n = 0;
            // 0: the bodies in reach. At rest: drawn (the index may not have them: what's made under an old root isn't found);
            // in motion: left out, and the cube drawn again when they rest.
            while (j.Phase == 0)
            {
                if (j.BodyAt >= j.Bodies) { j.Phase = 1; break; }
                if ((++n & 1) == 0 && Spent(0)) break;   // a body may have many renderers
                var col = _overlap[j.BodyAt++];
                var rb = col ? col.attachedRigidbody : null;
                if (!rb || !_bodies.Add(rb)) continue;
                bool restless = c.Restless.Contains(rb), moving = restless || InMotion(rb);
                _bodiesNew.Add(new Held { B = rb, P = rb.position, R = rb.rotation, Moving = moving, Restless = restless });
                rb.GetComponentsInChildren(_rTmp);
                foreach (var r in _rTmp)
                {
                    if (moving) { if (_movingR.Add(r)) _hideNew.Add(r); continue; }
                    if (r is MeshRenderer && r.enabled && !r.forceRenderingOff && r.gameObject.activeInHierarchy && Drawn(r.gameObject.layer)) Consider(r, r.bounds);
                }
            }
            // 1: the index's renderers over the light's square, as the field's tiles meet them (one gone, off or moved is
            // dropped, put to sleep or listed again as there).
            while (j.Phase == 1)
            {
                if ((++n & 7) == 0 && Spent(0)) break;
                var e = index.Next(_walk);
                if (e == null) { j.Phase = 2; break; }
                var r = e.R;
                if (!r || !e.Go) { index.Drop(e); continue; }
                var go = e.Go;
                if (!go.activeInHierarchy) { index.Sleep(e); continue; }
                if (!Drawn(go.layer) || !r.enabled || r.forceRenderingOff) continue;
                if (r is SkinnedMeshRenderer) { if (BoundsIn(e.B)) c.Skinned++; continue; }   // its pose is a camera's; it moves
                if (!(r is MeshRenderer) || _movingR.Contains(r)) continue;
                var b = r.bounds;
                if ((b.center - e.B.center).sqrMagnitude > 1f || (b.extents - e.B.extents).sqrMagnitude > 1f) index.Moved(e, b);
                Consider(r, b);
            }
            // 2: the faces, each cleared then its renderers drawn, into the spare (begun only with room for a run of the buffer,
            // the room asked at most half the budget: one run that stalls, as the first can while the driver builds the cube
            // shader, teaches the estimate a whole budget's run, and then no frame had room and no run came to teach it back;
            // lampleak-p drew no cube after its first 30 draws, a 17.6 ms frame).
            if (j.Phase == 2 && !Spent(Math.Min(RunMs(8), 0.5 * CubeBudgetMs)))
            {
                if (!_spare || _spare.width != c.Res)
                {
                    if (_spare) { _spare.Release(); Object.Destroy(_spare); }
                    _spare = NewCube(c.Res);
                }
                if (_cubeCb == null) _cubeCb = new CommandBuffer { name = "GraphicsOverhaul lamp cubes" };
                if (!_cubeMat) _cubeMat = new Material(Sky.LampCubeShader) { name = "GraphicsOverhaul lamp cube", hideFlags = HideFlags.HideAndDontSave };
                var cb = _cubeCb;
                int draws = 0;
                bool target = false;
                while (j.Face < 6)
                {
                    if (!j.FaceOpen || !target)
                    {
                        cb.SetRenderTarget(new RenderTargetIdentifier(_spare, 0, (CubemapFace)j.Face));
                        cb.SetGlobalVector(IdCubeCenter, new Vector4(j.P.x, j.P.y, j.P.z, j.Reach));
                        cb.SetGlobalFloat(IdCubeFace, j.Face);
                        if (!j.FaceOpen)
                        {
                            cb.ClearRenderTarget(false, true, Color.clear);   // 0: nothing there
                            j.FaceOpen = true;
                            j.Item = 0;
                            draws += DrawTerrains(cb, j.Face);
                        }
                        target = true;
                    }
                    int bit = 1 << j.Face;
                    bool stop = false;
                    while (j.Item < _items.Count)
                    {
                        if ((++n & 7) == 0 && Spent(RunMs(draws + 8))) { stop = true; break; }
                        var it = _items[j.Item++];
                        if ((it.Mask & bit) == 0 || !it.R) continue;
                        var pr = it.P;
                        for (int s = 0; s < pr.Kind.Length; s++)
                        {
                            int k = pr.Kind[s];
                            if (k < 0) continue;
                            cb.DrawRenderer(it.R, k == 0 ? _cubeMat : _cubeCut[k], pr.Sub[s], k == 0 ? 0 : 1);
                            draws++;
                        }
                    }
                    if (stop) break;
                    j.Face++;
                    j.FaceOpen = false;
                }
                if (draws > 0 || target)
                {
                    double t0 = _cubeWatch.Elapsed.TotalMilliseconds;
                    Graphics.ExecuteCommandBuffer(cb);
                    cb.Clear();
                    float run = (float)(_cubeWatch.Elapsed.TotalMilliseconds - t0);
                    if (draws >= 24) _runUs = Mathf.Clamp(Mathf.Lerp(_runUs, 1000f * (run - _runFixedMs) / draws, 0.1f), 0.2f, 20f);
                    else _runFixedMs = Mathf.Clamp(Mathf.Lerp(_runFixedMs, run - 0.001f * _runUs * draws, 0.1f), 0.005f, 0.3f);
                }
                LastCubeDraws = draws;
                c.Draws += draws;
                if (j.Face >= 6) Finish();
            }
        }

        private bool Drawn(int layer) => ((_cubeMask & ~_charMask) & (1 << layer)) != 0;
        private bool BoundsIn(Bounds b) => b.SqrDistance(_job.P) <= _job.Reach * _job.Reach;

        // A renderer in the job's reach: left out if it's the light's own fixture or encloses it, else listed for the faces its
        // bounds meet.
        private void Consider(Renderer r, Bounds b)
        {
            if (!_itemIds.Add(r.GetInstanceID())) return;
            var p = _job.P;
            float d2 = b.SqrDistance(p);
            if (d2 > _job.Reach * _job.Reach) return;
            if (Fixture(b, p)) { _hideNew.Add(r); return; }
            if (Shell(b, p, ShellReach)) { _hideNew.Add(r); _shellsNew.Add(r); return; }
            int mask = FaceMask(b, p);
            if (mask == 0) return;
            var pr = PrepOf(r);
            foreach (var g in pr.Glass) _glassTmp.Add(g);
            bool any = false;
            foreach (int k in pr.Kind) if (k >= 0) { any = true; break; }
            if (!any) return;
            _items.Add(new Item { R = r, Mask = mask, P = pr });
            _job.C.Items = _items.Count;
        }

        /// <summary>As lamp-leak's reference (LampLeak.cs LkRefPrep): a mesh under 2 m within 0.3 m of the light is its fixture.</summary>
        public static bool Fixture(Bounds b, Vector3 p) => b.SqrDistance(p) < 0.09f && Mathf.Max(b.size.x, Mathf.Max(b.size.y, b.size.z)) < 2f;

        // A shell: the light inside its bounds, every side of them within ShellReach (the jelly lamps' bodies, opaque meshes over
        // 2 m round their lights, made every cube of theirs dark: lamp-leak run l, the cube agreeing with the physics rays in 0 to
        // 4% of directions). A house or a room round a light has a wall farther off.
        public static bool Shell(Bounds b, Vector3 p, float reach)
        {
            Vector3 lo = p - b.min, hi = b.max - p;
            float least = Mathf.Min(Mathf.Min(lo.x, lo.y), Mathf.Min(lo.z, Mathf.Min(hi.x, Mathf.Min(hi.y, hi.z))));
            float most = Mathf.Max(Mathf.Max(lo.x, lo.y), Mathf.Max(lo.z, Mathf.Max(hi.x, Mathf.Max(hi.y, hi.z))));
            return least >= -0.05f && most <= reach;
        }

        // The cube's faces (+X, -X, +Y, -Y, +Z, -Z) whose 90-degree pyramid from p the bounds may meet: each face's farthest
        // reach into the box bounds the other two axes (a cheap, safe test).
        private static int FaceMask(Bounds b, Vector3 p)
        {
            Vector3 lo = b.min - p, hi = b.max - p;
            int m = 0;
            float f = hi.x; if (f > CubeNear && lo.y <= f && hi.y >= -f && lo.z <= f && hi.z >= -f) m |= 1;
            f = -lo.x; if (f > CubeNear && lo.y <= f && hi.y >= -f && lo.z <= f && hi.z >= -f) m |= 2;
            f = hi.y; if (f > CubeNear && lo.x <= f && hi.x >= -f && lo.z <= f && hi.z >= -f) m |= 4;
            f = -lo.y; if (f > CubeNear && lo.x <= f && hi.x >= -f && lo.z <= f && hi.z >= -f) m |= 8;
            f = hi.z; if (f > CubeNear && lo.x <= f && hi.x >= -f && lo.y <= f && hi.y >= -f) m |= 16;
            f = -lo.z; if (f > CubeNear && lo.x <= f && hi.x >= -f && lo.y <= f && hi.y >= -f) m |= 32;
            return m;
        }

        // A renderer's materials, once (again if its mesh changes): which pass draws each, and its sub-mesh, as the height
        // field's (Occlusion.cs Prepare: a material past the mesh's sub-meshes over its last one; a statically batched
        // renderer's materials one to one with its own sub-meshes, inside the batch's mesh).
        private Prep PrepOf(Renderer r)
        {
            int id = r.GetInstanceID();
            if (_preps.TryGetValue(id, out var pr) && (!pr.Mf || ReferenceEquals(pr.Mf.sharedMesh, pr.Mesh))) return pr;
            if (pr == null) _preps[id] = pr = new Prep();
            if (!pr.Mf) pr.Mf = r.GetComponent<MeshFilter>();
            var mesh = pr.Mf ? pr.Mf.sharedMesh : null;
            pr.Mesh = mesh;
            if (!mesh) { pr.Kind = pr.Sub = Array.Empty<int>(); pr.Glass = Array.Empty<Material>(); return pr; }
            r.GetSharedMaterials(_matTmp);
            bool batched = r.isPartOfStaticBatch;
            int subs = batched ? Math.Min(_matTmp.Count, mesh.subMeshCount) : _matTmp.Count, last = Math.Max(0, mesh.subMeshCount - 1);
            pr.Kind = new int[subs];
            pr.Sub = new int[subs];
            for (int s = 0; s < subs; s++)
            {
                pr.Kind[s] = CubeKind(_matTmp[s]);
                pr.Sub[s] = batched ? s : Math.Min(s, last);
            }
            int glass = 0;
            for (int s = 0; s < subs; s++) if (_matTmp[s] && _matTmp[s].renderQueue >= 2500) glass++;
            pr.Glass = glass == 0 ? Array.Empty<Material>() : new Material[glass];
            for (int s = 0, g = 0; s < subs; s++) if (_matTmp[s] && _matTmp[s].renderQueue >= 2500) pr.Glass[g++] = _matTmp[s];
            return pr;
        }

        // Opaque surfaces and trees drawn plain, cutouts cut by their own texture (by their RenderType, as a replacement shader
        // picks); glass and the rest of the transparent queue cast nothing, whatever their RenderType (as Unity's casters and
        // the reference's).
        private int CubeKind(Material m)
        {
            if (!m) return -1;
            if (_cubeKind.TryGetValue(m, out int k)) return k;
            string t = m.GetTag("RenderType", true, "");
            if (m.renderQueue >= 2500) k = -1;
            else if (t == "Opaque" || t == "TreeOpaque" || t == "TreeBark") k = 0;
            else if (t == "TransparentCutout" || t == "TreeLeaf" || t == "TreeTransparentCutout")
            {
                // The colour texture by either name the game uses, white when a material has neither; the threshold, 0.5 if none.
                var c = new Material(Sky.LampCubeShader) { name = "GraphicsOverhaul lamp cube cut-out", hideFlags = HideFlags.HideAndDontSave };
                CubeTex(m, c, "_MainTex");
                CubeTex(m, c, "_MainTexture");
                c.SetFloat(IdCutoff, m.HasProperty(IdCutoff) ? m.GetFloat(IdCutoff) : 0.5f);
                k = _cubeCut.Count;
                _cubeCut.Add(c);
            }
            else k = -1;
            _cubeKind[m] = k;
            return k;
        }

        private static void CubeTex(Material from, Material to, string name)
        {
            bool has = from.HasProperty(name);
            var t = has ? from.GetTexture(name) : null;
            to.SetTexture(name, t ? t : Texture2D.whiteTexture);
            if (has) { var sc = from.GetTextureScale(name); var of = from.GetTextureOffset(name); to.SetVector(name + "_ST", new Vector4(sc.x, sc.y, of.x, of.y)); }
            else to.SetVector(name + "_ST", new Vector4(1f, 1f, 0f, 0f));
        }

        private static RenderTexture NewCube(int res)
        {
            var rt = new RenderTexture(res, res, 0, RenderTextureFormat.RHalf)
            {
                dimension = TextureDimension.Cube, name = CubeName, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp,
                useMipMap = false, autoGenerateMips = false, hideFlags = HideFlags.HideAndDontSave
            };
            rt.Create();
            return rt;
        }

        // The job's six faces are in the spare: it becomes the light's cube, the old one the spare.
        private void Finish()
        {
            var c = _job.C;
            var was = c.Rt;
            c.Rt = _spare;
            _spare = was;
            c.Pos = _job.P;
            c.Terrains = _terrainDraws.Count;
            c.DrawnIds.Clear();
            c.Drawn.Clear();
            foreach (var it in _items)
                if (it.R && c.DrawnIds.Add(it.R.GetInstanceID())) c.Drawn.Add(it.R);
            c.Glass.Clear();
            c.Glass.UnionWith(_glassTmp);
            c.Hide.Clear(); c.Hide.AddRange(_hideNew);
            c.Shells.Clear(); c.Shells.AddRange(_shellsNew);
            c.Bodies.Clear(); c.Bodies.AddRange(_bodiesNew);
            c.Version++;
            c.Ready = true;
            c.DrawnAt = Time.unscaledTime;
            _job.L.cookie = c.Rt;
            CubesDrawn++;
            _job = default;
        }

        /// <summary>The self-test's: what a light's cube leaves out (the renderers it hid; the light's shadow casters in its reach that
        /// it doesn't draw, for their RenderType or queue, or for their layer), biggest first.</summary>
        public string CubeCensus(Light l)
        {
            if (!l || !_cubes.TryGetValue(l, out var c)) return "no cube";
            var p = l.transform.position;
            float reach = ReachOf(l);
            int mask = _cubeMask & ~_charMask;
            var tags = new Dictionary<string, int>();
            var tagMiss = new List<KeyValuePair<float, string>>();
            var layerMiss = new List<KeyValuePair<float, string>>();
            int casters = 0;
            foreach (var r in Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (!r || !r.enabled || r.shadowCastingMode == ShadowCastingMode.Off || !(r is MeshRenderer || r is SkinnedMeshRenderer)) continue;
                var b = r.bounds;
                if (b.SqrDistance(p) > reach * reach || (l.cullingMask & (1 << r.gameObject.layer)) == 0) continue;
                casters++;
                float sz = b.size.magnitude;
                if ((mask & (1 << r.gameObject.layer)) == 0)
                {
                    layerMiss.Add(new KeyValuePair<float, string>(sz, $"'{r.name}' layer {LayerMask.LayerToName(r.gameObject.layer)} {sz:0.0} m"));
                    continue;
                }
                foreach (var m in r.sharedMaterials)
                {
                    if (!m) continue;
                    string t = m.GetTag("RenderType", false, "");
                    tags[t] = tags.TryGetValue(t, out int k) ? k + 1 : 1;
                    if (CubeKind(m) < 0)
                        tagMiss.Add(new KeyValuePair<float, string>(sz, $"'{r.name}' '{(m.shader ? m.shader.name : "?")}' '{t}' queue {m.renderQueue} {sz:0.0} m {(c.Hide.Contains(r) ? "(hidden)" : "")}"));
                }
            }
            string Top(List<KeyValuePair<float, string>> xs) => string.Join(", ", xs.OrderByDescending(x => x.Key).Take(6).Select(x => x.Value));
            string Box(Renderer r) { var b = r.bounds; Vector3 lo = p - b.min, hi = b.max - p; return $"'{r.name}' {b.size.x:0.0}x{b.size.y:0.0}x{b.size.z:0.0} m, sides {Mathf.Min(lo.x, hi.x):0.0}/{Mathf.Max(lo.x, hi.x):0.0}, {Mathf.Min(lo.y, hi.y):0.0}/{Mathf.Max(lo.y, hi.y):0.0}, {Mathf.Min(lo.z, hi.z):0.0}/{Mathf.Max(lo.z, hi.z):0.0} m{(r.GetComponentInParent<Rigidbody>() ? " (a body)" : "")}"; }
            var hid = new List<string>();
            foreach (var r in c.Hide) if (r && !c.Shells.Contains(r)) hid.Add($"'{r.name}' {r.bounds.size.magnitude:0.0} m{(r.GetComponentInParent<Rigidbody>() ? " (a body)" : "")}");
            var shells = new List<string>();
            foreach (var r in c.Shells) if (r) shells.Add(Box(r));
            // What holds the light but was drawn (a room's or a house's mesh): the shell rule's other side.
            var round = new List<string>();
            foreach (var r in Object.FindObjectsByType<MeshRenderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (!r || c.Shells.Contains(r) || c.Hide.Contains(r)) continue;
                var b = r.bounds;
                b.Expand(0.1f);
                if (b.Contains(p)) round.Add(Box(r));
            }
            var held = new List<string>();
            foreach (var h in c.Bodies)
                if (h.B) held.Add($"'{h.B.name}'{(h.B.isKinematic ? " kinematic" : "")}{(h.Restless ? " restless" : h.Moving ? " left out, moving" : "")} moved {(h.B.position - h.P).magnitude:0.00} m {Quaternion.Angle(h.B.rotation, h.R):0} deg");
            var tagList = new List<string>();
            foreach (var kv in tags) tagList.Add($"'{kv.Key}' {kv.Value}");
            return $"{casters} casters in its reach {reach:0.#} m; drawn {Time.unscaledTime - c.DrawnAt:0} s ago, {c.Redraws} redraws (last: {c.Why ?? "none"}), " +
                   $"{c.Items} renderers in {c.Draws} draws, {c.Terrains} terrains, {c.Skinned} skinned left out; " +
                   $"bodies {c.Bodies.Count} ({string.Join(", ", held.GetRange(0, Mathf.Min(10, held.Count)))}); hidden {hid.Count} ({string.Join(", ", hid.GetRange(0, Mathf.Min(8, hid.Count)))}); " +
                   $"shells {shells.Count} ({string.Join("; ", shells)}); holding it but drawn {round.Count} ({string.Join("; ", round.Take(6))}); " +
                   $"materials by RenderType: {string.Join(", ", tagList)}; not drawn for their RenderType or queue: {tagMiss.Count} ({Top(tagMiss)}); " +
                   $"for their layer: {layerMiss.Count} ({Top(layerMiss)})";
        }

        /// <summary>The self-test's: whether a light's cube drew a renderer, and if not, why.</summary>
        public string CubeWhy(Light l, Renderer r)
        {
            if (!l || !_cubes.TryGetValue(l, out var c) || !c.Ready) return "no cube";
            if (!r) return "gone";
            if (c.DrawnIds.Contains(r.GetInstanceID())) return "drawn";
            if (c.Shells.Contains(r)) return "left out, a shell round the light";
            if (c.Hide.Contains(r)) return "left out, its fixture or a body in motion";
            if (r is SkinnedMeshRenderer) return "left out, skinned";
            if (!(r is MeshRenderer)) return $"left out, a {r.GetType().Name}";
            if (!Drawn(r.gameObject.layer)) return $"left out, layer {LayerMask.LayerToName(r.gameObject.layer)}";
            if (!r.enabled || r.forceRenderingOff) return "off";
            var pr = PrepOf(r);
            bool any = false;
            foreach (int k in pr.Kind) if (k >= 0) any = true;
            if (!any) return "no material drawn (RenderType or queue)";
            var b = r.bounds;
            float reach = ReachOf(l);
            if (b.SqrDistance(c.Pos) > reach * reach || FaceMask(b, c.Pos) == 0) return "out of reach";
            return "not met (not listed where it is, or an LOD level the cubes don't draw)";
        }

        /// <summary>Up to a few hundred bodies a frame, within what's left of the budget, round the cubes in turn: a cube whose held
        /// body moved (2 cm, 2 degrees) or whose left-out body came to rest is drawn again.</summary>
        private void CheckStale()
        {
            if (_cubes.Count == 0) return;
            if (_staleList.Count != _cubes.Count || _staleList.Exists(x => !_cubes.ContainsKey(x))) { _staleList.Clear(); _staleList.AddRange(_cubes.Keys); }
            int budget = StaleChecks, n = _staleList.Count;
            for (int k = 0; k < n && budget > 0; k++)
            {
                if (budget < StaleChecks - 32 && Spent(0)) break;   // 32 a frame at least, so a long run of draws doesn't stop them
                _staleAt = (_staleAt + 1) % n;
                var l = _staleList[_staleAt];
                if (!l || !_cubes.TryGetValue(l, out var c) || !c.Ready || c.Stale || ReferenceEquals(c, _job.C)) continue;
                foreach (var h in c.Bodies)
                {
                    budget--;
                    if (h.Restless) continue;
                    if (!h.B) { c.Stale = true; c.Why = "a body went away"; break; }
                    if (h.Moving ? !InMotion(h.B) : (h.B.position - h.P).sqrMagnitude > 4e-4f || Quaternion.Angle(h.B.rotation, h.R) > 2f)
                    {
                        c.Stale = true;
                        c.Why = h.Moving ? $"'{h.B.name}' came to rest" : $"'{h.B.name}' moved";
                        if (!h.Moving && Time.unscaledTime - c.DrawnAt < 3f) { c.Restless.Add(h.B); c.Why += " again (left out for good)"; }
                        break;
                    }
                }
            }
        }
        private readonly List<Light> _staleList = new List<Light>();

        private void FreeCube(Light l)
        {
            if (!_cubes.TryGetValue(l, out var c)) return;
            _cubes.Remove(l);
            if (ReferenceEquals(_job.C, c)) _job = default;
            if (l && IsCube(l.cookie)) l.cookie = null;
            if (c.Rt) { c.Rt.Release(); Object.Destroy(c.Rt); }
        }

        /// <summary>The self-test's: every cube dropped (drawn again from nothing, as on arriving somewhere).</summary>
        public void FreeAllCubes()
        {
            foreach (var l in new List<Light>(_cubes.Keys)) FreeCube(l);
            _job = default;
        }

        private void DisposeCubes()
        {
            FreeAllCubes();
            Shader.SetGlobalVector(IdLampCube, Vector4.zero);
            if (_indexKept && Occ != null) Occ.KeepIndex.Remove(IndexWanted);
            _indexKept = false;
            if (_spare) { _spare.Release(); Object.Destroy(_spare); _spare = null; }
            _cubeCb?.Release();
            _cubeCb = null;
            if (_cubeMat) Object.Destroy(_cubeMat);
            foreach (var m in _cubeCut) if (m) Object.Destroy(m);
            _cubeCut.Clear(); _cubeCut.Add(null);
            _cubeKind.Clear();
            _preps.Clear();
        }
    }
}
