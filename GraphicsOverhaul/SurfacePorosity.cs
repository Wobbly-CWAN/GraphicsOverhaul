// Graphics Overhaul: how porous the ground is, per 0.5 m world texel, for the accumulation (Accumulation.cs) and the wet
// look (Wet.shader through Accumulation.cginc). The owner: "Dirt doesn't reflect as much as the road."
//
// A stopgap until PBR materials: the game has no per-material roughness or porosity, but it labels its surfaces for the
// footstep sounds (WobblySurface: a collider's WobblySurfaceMaterial, else a terrain layer's label through
// TerrainLayerSurfaceManager), and those labels say enough: dirt, sand and grass soak, roads and roofs ("General"), metal and
// ice don't. When PBR materials land, their per-material porosity becomes the source and Label() the fallback for materials
// without it; only the measure changes. Everything else reads the result through Porosity.cginc's readers or At() here.
//
// Measured the way the game's feet find their surface: a ray straight down per texel (RaycastCommand, on the job threads),
// the highest static collider hit. A terrain's texel weighs its layers' labels by the splat (the feet take the strongest
// layer; weighting blends the edges). Once when a tile comes into a slot, again when the field redraws it and the last
// measure is older than RemeasureSeconds (chunks load their objects over seconds).
//
// The main thread's share (filling the rays, reading the hits, the upload) is spread over frames under BudgetMs a frame.
// Per hit it's a dictionary lookup on the hit's collider id: RaycastHit.collider, a collider's body and every Terrain and
// TerrainData property are calls into the engine, and with ten or so of them per hit a 1024-hit slice took 1.3 ms on 1.2
// (run wxacc-b). So each collider is looked at once per measure, a label once per collider, and a terrain's splat is
// weighed once per alphamap cell, a few rows at a time as the hits reach them.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using BepInEx.Logging;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;

namespace GraphicsOverhaul
{
    internal sealed class SurfacePorosity : IDisposable
    {
        public const int Texels = 64, Slots = 16;
        public float Texel = 0.5f, RayTop = 4000f, RayLength = 8000f, RemeasureSeconds = 30f;
        public int MaxHits = 4;
        /// <summary>Main-thread time a frame (ms): the work goes on in small steps until this is spent (one step at least).</summary>
        public double BudgetMs = 0.1;
        // A step's size: rays filled, hits read, splat values weighed per terrain fetch. Each is a few tens of microseconds at
        // most, so a frame ends within a step of the budget.
        private const int FillStep = 256, ReadStep = 32, SplatStep = 2048;

        /// <summary>What a texel reads before it's measured (or where nothing was hit): mostly sealed, not sure.</summary>
        public static readonly Vector2 Unknown = new Vector2(0.15f, 0f);

        /// <summary>
        /// A label's porosity (x: 0 sealed to 1 soaking) and how sure it is (y). Kept to the labels; no per-material cases.
        /// </summary>
        public static Vector2 Label(WobblySurface s)
        {
            switch (s)
            {
                // Soil under a mat or bare: water soaks in, the surface darkens and barely shines; puddles late, in hollows.
                case WobblySurface.Grass: case WobblySurface.JungleGrass: return new Vector2(0.8f, 1f);
                case WobblySurface.Dirt: case WobblySurface.Moon: case WobblySurface.Carpet: return new Vector2(0.9f, 1f);
                case WobblySurface.Sand: return new Vector2(1f, 1f);
                // Snow takes the water up as slush; its own layer (Snow.cs) owns how it looks.
                case WobblySurface.Snow: return new Vector2(0.7f, 1f);
                // Sealed: a film on top that shines, runs off and pools.
                case WobblySurface.Metal: case WobblySurface.MetalGrill: case WobblySurface.Ice: case WobblySurface.Water:
                case WobblySurface.Coins: case WobblySurface.Fish: return new Vector2(0f, 1f);
                // Soft oddities: in between.
                case WobblySurface.Squishy: case WobblySurface.Jelly: case WobblySurface.Cloud: return new Vector2(0.5f, 0.5f);
                // General: roads, pavements, roofs and most buildings, mostly sealed. It's broad (pale concrete and a lawn
                // mesh share it), so only half sure: the wet look blends in its albedo hint (dark grey reads as asphalt).
                default: return new Vector2(0.15f, 0.4f);
            }
        }

        private readonly ManualLogSource _log;
        private RenderTexture _atlas;
        private Texture2D _stage, _blank;
        private ushort[] _px;
        // Queued measures; First: the slot's tile hasn't been measured yet (it reads unknown until it is).
        private readonly List<(int Slot, int X, int Z, bool First)> _todo = new List<(int, int, int, bool)>();
        private NativeArray<RaycastCommand> _cmds;
        private NativeArray<RaycastHit> _hits;
        private JobHandle _job;
        private bool _scheduled, _failed, _first;
        private int _slot, _x, _z, _done, _errors;
        private Phase _phase;
        private readonly Stopwatch _watch = new Stopwatch();

        private enum Phase { Idle, Fill, Rays, Read, Upload }

        // What a collider is to this measure, by its id: left out (a moving body, or gone), a terrain's patch, or a label.
        // Learnt once per measure, since a body can stop or start moving between measures.
        private struct Seen { public bool Skip; public TerrainPatch Patch; public Vector2 Value; }
        private readonly Dictionary<int, Seen> _seen = new Dictionary<int, Seen>();
        // A collider's label, by its id, kept across measures: a label doesn't change and ids aren't reused in a session.
        private readonly Dictionary<int, Vector2> _labels = new Dictionary<int, Vector2>();

        // One terrain's splat over the tile being measured, weighed into porosity per alphamap cell as the hits need its rows.
        private sealed class TerrainPatch
        {
            public TerrainData Data;
            public float X, Z, ToCellX, ToCellZ;   // the terrain's corner (m) and m to alphamap cells
            public int X0, Z0, W, H;               // the tile's window of the alphamap
            public Vector2[] Layers, Cells;
            public bool[] Rows;                    // the rows weighed so far
        }

        public int Measured { get; private set; }
        public double LastMs { get; private set; }
        /// <summary>The self-test's: texels read since load, and tiles queued or being measured.</summary>
        public long TexelsRead { get; private set; }
        public int Pending => _todo.Count + (_phase != Phase.Idle ? 1 : 0);
        /// <summary>The self-test's: tiles not measured yet since they came into their slots (queued or being measured).</summary>
        public int FirstPending => _todo.Count(t => t.First) + (_phase != Phase.Idle && _first && _slot >= 0 ? 1 : 0);
        public RenderTexture Atlas => _atlas;
        public bool Failed => _failed;

        public SurfacePorosity(ManualLogSource log) { _log = log; }

        private bool Setup()
        {
            if (_atlas || _failed) return !_failed;
            try
            {
                _atlas = new RenderTexture(Texels * Slots, Texels * Slots, 0, RenderTextureFormat.RGHalf, RenderTextureReadWrite.Linear)
                    { name = "GO porosity", filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, useMipMap = false };
                _atlas.Create();
                _stage = new Texture2D(Texels, Texels, TextureFormat.RGHalf, false, true) { name = "GO porosity stage" };
                _blank = new Texture2D(Texels, Texels, TextureFormat.RGHalf, false, true) { name = "GO porosity blank" };
                _px = new ushort[Texels * Texels * 2];
                for (int i = 0; i < Texels * Texels; i++) { _px[2 * i] = Mathf.FloatToHalf(Unknown.x); _px[2 * i + 1] = Mathf.FloatToHalf(Unknown.y); }
                _blank.SetPixelData(_px, 0); _blank.Apply(false);
                for (int s = 0; s < Slots * Slots; s++) Clear(s);
                _cmds = new NativeArray<RaycastCommand>(Texels * Texels, Allocator.Persistent);
                _hits = new NativeArray<RaycastHit>(Texels * Texels * MaxHits, Allocator.Persistent);
                return true;
            }
            catch (Exception e)
            {
                _log.LogWarning($"Porosity: can't set up ({e.Message}); every surface reads as unknown");
                _failed = true;
                return false;
            }
        }

        /// <summary>A slot back to unknown (a new tile in it); a measure of it still queued or running is dropped.</summary>
        public void Clear(int slot)
        {
            if (!Setup()) return;
            _todo.RemoveAll(t => t.Slot == slot);
            if (_phase != Phase.Idle && _slot == slot) _slot = -1;
            Graphics.CopyTexture(_blank, 0, 0, 0, 0, Texels, Texels, _atlas, 0, 0, (slot % Slots) * Texels, (slot / Slots) * Texels);
        }

        /// <summary>
        /// Measures a fine tile (32 m) into a slot, after the ones queued before it. first: the tile is new in the slot (its
        /// measure goes before measures again). A slot already queued for the same tile keeps its place.
        /// </summary>
        public void Request(int slot, int x, int z, bool first)
        {
            if (!Setup()) return;
            int at = _todo.FindIndex(t => t.Slot == slot);
            if (at >= 0 && _todo[at].X == x && _todo[at].Z == z) { if (first) _todo[at] = (slot, x, z, true); return; }
            if (at >= 0) _todo.RemoveAt(at);
            _todo.Add((slot, x, z, first));
        }

        /// <summary>
        /// Moves the measures on within the frame's budget. wanted (per slot, above 0 for a slot in use this frame, or null)
        /// picks the next tile: the first queued one a camera is using, else the first queued.
        /// </summary>
        public void Update(float[] wanted = null)
        {
            LastMs = 0;
            if (_failed || !_atlas) return;
            _watch.Restart();
            try
            {
                while (Advance(wanted) && _watch.Elapsed.TotalMilliseconds < BudgetMs) { }
            }
            catch (Exception e)
            {
                // One measure dropped (a terrain unloaded under it, say); a third in a row stops measuring for good.
                if (_scheduled) { _job.Complete(); _scheduled = false; }
                _phase = Phase.Idle;
                _seen.Clear();
                _failed = ++_errors >= 3;
                _log.LogWarning($"Porosity: measuring a tile failed ({e.GetType().Name}: {e.Message}); " +
                                (_failed ? "every surface reads as unknown from now on" : "that tile reads as unknown"));
            }
            finally { LastMs = _watch.Elapsed.TotalMilliseconds; }
        }

        // One step of the measure; false when there's nothing more to do this frame (nothing queued, or the rays still out).
        private bool Advance(float[] wanted)
        {
            const int n = Texels * Texels;
            switch (_phase)
            {
                case Phase.Idle:
                {
                    if (_todo.Count == 0) return false;
                    // New tiles before measures again, and within each the slots a camera uses this frame first.
                    int pick = 0, rank = int.MaxValue;
                    for (int t = 0; t < _todo.Count && rank > 0; t++)
                    {
                        bool used = wanted == null || _todo[t].Slot < wanted.Length && wanted[_todo[t].Slot] > 0f;
                        int r = (_todo[t].First ? 0 : 2) + (used ? 0 : 1);
                        if (r < rank) { rank = r; pick = t; }
                    }
                    (_slot, _x, _z, _first) = _todo[pick];
                    _todo.RemoveAt(pick);
                    _seen.Clear();
                    _done = 0;
                    _phase = Phase.Fill;
                    return true;
                }
                case Phase.Fill:
                {
                    if (_slot < 0) { _phase = Phase.Idle; return true; }   // cleared meanwhile
                    var q = new QueryParameters(Physics.DefaultRaycastLayers, false, QueryTriggerInteraction.Ignore, false);
                    float x0 = _x * Texels * Texel, z0 = _z * Texels * Texel;
                    int end = Math.Min(_done + FillStep, n);
                    for (int k = _done; k < end; k++)
                        _cmds[k] = new RaycastCommand(new Vector3(x0 + (k % Texels + 0.5f) * Texel, RayTop, z0 + (k / Texels + 0.5f) * Texel), Vector3.down, q, RayLength);
                    _done = end;
                    if (_done < n) return true;
                    _job = RaycastCommand.ScheduleBatch(_cmds, _hits, 64, MaxHits);
                    JobHandle.ScheduleBatchedJobs();
                    _scheduled = true;
                    _phase = Phase.Rays;
                    return true;
                }
                case Phase.Rays:
                    if (!_job.IsCompleted) return false;
                    _job.Complete();
                    _scheduled = false;
                    _done = 0;
                    _phase = _slot < 0 ? Phase.Idle : Phase.Read;
                    return true;
                case Phase.Read:
                {
                    if (_slot < 0) { _phase = Phase.Idle; return true; }
                    int end = Math.Min(_done + ReadStep, n);
                    for (int i = _done; i < end; i++)
                    {
                        var v = Read(i);
                        _px[2 * i] = Mathf.FloatToHalf(v.x);
                        _px[2 * i + 1] = Mathf.FloatToHalf(v.y);
                    }
                    TexelsRead += end - _done;
                    _done = end;
                    if (_done == n) _phase = Phase.Upload;
                    return true;
                }
                default:   // Upload
                    if (_slot >= 0)
                    {
                        _stage.SetPixelData(_px, 0);
                        _stage.Apply(false);
                        Graphics.CopyTexture(_stage, 0, 0, 0, 0, Texels, Texels, _atlas, 0, 0, (_slot % Slots) * Texels, (_slot / Slots) * Texels);
                        Measured++;
                        _errors = 0;
                    }
                    _seen.Clear();   // the patches' splats go with it
                    _phase = Phase.Idle;
                    return true;
            }
        }

        // Texel i's porosity: its highest hit on something that doesn't move (bodies and players come and go).
        private Vector2 Read(int i)
        {
            bool any = false; float bestY = float.MinValue; Vector3 bestP = default; Seen best = default;
            for (int k = 0; k < MaxHits; k++)
            {
                var h = _hits[i * MaxHits + k];
                int id = h.colliderInstanceID;
                if (id == 0) break;
                if (!_seen.TryGetValue(id, out var s)) _seen[id] = s = Learn(h.collider, id);
                if (s.Skip || h.point.y <= bestY) continue;
                any = true; bestY = h.point.y; bestP = h.point; best = s;
            }
            if (!any) return Unknown;
            return best.Patch != null ? Cell(best.Patch, bestP) : best.Value;
        }

        // The engine calls for a collider, once per measure.
        private Seen Learn(Collider c, int id)
        {
            if (!c) return new Seen { Skip = true };
            var rb = c.attachedRigidbody;
            if (rb && !rb.isKinematic) return new Seen { Skip = true };
            if (c is TerrainCollider)
            {
                var pt = Patch(c.GetComponent<Terrain>());
                return pt != null ? new Seen { Patch = pt } : new Seen { Value = Unknown };
            }
            return new Seen { Value = LabelOf(c, id) };
        }

        private Vector2 LabelOf(Collider c, int id)
        {
            if (_labels.TryGetValue(id, out var v)) return v;
            if (_labels.Count > 20000) _labels.Clear();
            var m = c.GetComponentInParent<WobblySurfaceMaterial>();
            var s = m ? m.GetWobblySurface() : WobblySurface.General;
            return _labels[id] = s == WobblySurface.None ? Unknown : Label(s);
        }

        // A terrain's window over the tile being measured, its rows weighed later as the hits reach them.
        private TerrainPatch Patch(Terrain t)
        {
            var td = t ? t.terrainData : null;
            if (!td || td.alphamapLayers == 0) return null;
            var pos = t.GetPosition();
            var size = td.size;
            int aw = td.alphamapWidth, ah = td.alphamapHeight;
            var pt = new TerrainPatch { Data = td, X = pos.x, Z = pos.z, ToCellX = aw / size.x, ToCellZ = ah / size.z, Layers = LayerLabels(td) };
            float side = Texels * Texel, x0 = _x * side, z0 = _z * side;
            pt.X0 = Mathf.Clamp(Mathf.FloorToInt((x0 - pos.x) * pt.ToCellX), 0, aw - 1);
            pt.Z0 = Mathf.Clamp(Mathf.FloorToInt((z0 - pos.z) * pt.ToCellZ), 0, ah - 1);
            pt.W = Mathf.Clamp(Mathf.FloorToInt((x0 + side - pos.x) * pt.ToCellX), 0, aw - 1) - pt.X0 + 1;
            pt.H = Mathf.Clamp(Mathf.FloorToInt((z0 + side - pos.z) * pt.ToCellZ), 0, ah - 1) - pt.Z0 + 1;
            pt.Cells = new Vector2[pt.W * pt.H];
            pt.Rows = new bool[pt.H];
            return pt;
        }

        private static Vector2 Cell(TerrainPatch pt, Vector3 p)
        {
            if (!pt.Data) return Unknown;   // unloaded since the patch was made (its rows are fetched as the hits reach them)
            int ix = Mathf.Clamp(Mathf.FloorToInt((p.x - pt.X) * pt.ToCellX) - pt.X0, 0, pt.W - 1);
            int iz = Mathf.Clamp(Mathf.FloorToInt((p.z - pt.Z) * pt.ToCellZ) - pt.Z0, 0, pt.H - 1);
            if (!pt.Rows[iz]) Weigh(pt, iz);
            return pt.Cells[iz * pt.W + ix];
        }

        // Rows from iz on (those not weighed yet, about SplatStep values' worth): the splat fetched and each cell's labels mixed.
        private static void Weigh(TerrainPatch pt, int iz)
        {
            int rows = Math.Max(1, SplatStep / Math.Max(1, pt.W * pt.Layers.Length));
            int end = iz + 1;
            while (end < pt.H && end - iz < rows && !pt.Rows[end]) end++;
            var a = pt.Data.GetAlphamaps(pt.X0, pt.Z0 + iz, pt.W, end - iz);
            for (int r = 0; r < end - iz; r++)
            {
                for (int x = 0; x < pt.W; x++) pt.Cells[(iz + r) * pt.W + x] = Mix(a, r, x, pt.Layers);
                pt.Rows[iz + r] = true;
            }
        }

        private static Vector2 Mix(float[,,] a, int r, int x, Vector2[] layers)
        {
            Vector2 sum = Vector2.zero; float wsum = 0f;
            for (int l = 0; l < layers.Length; l++)
            {
                float w = a[r, x, l];
                sum += w * layers[l]; wsum += w;
            }
            return wsum > 1e-3f ? sum / wsum : Unknown;
        }

        private static Vector2[] LayerLabels(TerrainData td)
        {
            var layers = td.terrainLayers;
            var mgr = UnitySingleton<TerrainLayerSurfaceManager>.Instance;
            var v = new Vector2[td.alphamapLayers];
            for (int l = 0; l < v.Length; l++)
                v[l] = layers != null && l < layers.Length && mgr ? Label(mgr.GetWobblySurface(layers[l])) : Unknown;
            return v;
        }

        /// <summary>
        /// The C# reader: a point's porosity (x 0 sealed to 1 soaking, y how sure), as Porosity.cginc's readers give it, and a
        /// name for the surface (the self-test's logs). One ray down from 2 m over the point.
        /// </summary>
        public Vector2 At(Vector3 p, out string surface)
        {
            surface = "nothing";
            var hits = Physics.RaycastAll(p + Vector3.up * 2f, Vector3.down, 6f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
            RaycastHit best = default; bool any = false;
            foreach (var h in hits)
            {
                var rb = h.collider.attachedRigidbody;
                if (rb && !rb.isKinematic) continue;
                if (!any || h.point.y > best.point.y) { best = h; any = true; }
            }
            if (!any) return Unknown;
            if (best.collider is TerrainCollider)
            {
                var t = best.collider.GetComponent<Terrain>();
                surface = "terrain " + (t ? TerrainNames(t, best.point) : "?");
                if (!t || !t.terrainData || t.terrainData.alphamapLayers == 0) return Unknown;
                var td = t.terrainData;
                var pos = t.GetPosition();
                int ix = Mathf.Clamp(Mathf.FloorToInt((best.point.x - pos.x) / td.size.x * td.alphamapWidth), 0, td.alphamapWidth - 1);
                int iz = Mathf.Clamp(Mathf.FloorToInt((best.point.z - pos.z) / td.size.z * td.alphamapHeight), 0, td.alphamapHeight - 1);
                return Mix(td.GetAlphamaps(ix, iz, 1, 1), 0, 0, LayerLabels(td));
            }
            var m = best.collider.GetComponentInParent<WobblySurfaceMaterial>();
            surface = $"{(m ? m.GetWobblySurface().ToString() : "General (no label)")} on {best.collider.name}";
            return LabelOf(best.collider, best.colliderInstanceID);
        }

        // The strongest layers at a terrain point, named with their labels.
        private static string TerrainNames(Terrain t, Vector3 p)
        {
            var td = t.terrainData;
            var pos = t.GetPosition();
            int ix = Mathf.Clamp(Mathf.FloorToInt((p.x - pos.x) / td.size.x * td.alphamapWidth), 0, td.alphamapWidth - 1);
            int iz = Mathf.Clamp(Mathf.FloorToInt((p.z - pos.z) / td.size.z * td.alphamapHeight), 0, td.alphamapHeight - 1);
            var a = td.GetAlphamaps(ix, iz, 1, 1);
            var layers = td.terrainLayers;
            var mgr = UnitySingleton<TerrainLayerSurfaceManager>.Instance;
            var parts = new List<string>();
            for (int l = 0; l < td.alphamapLayers; l++)
            {
                float w = a[0, 0, l];
                if (w < 0.1f) continue;
                string name = layers != null && l < layers.Length && layers[l] ? layers[l].name : "?";
                string label = layers != null && l < layers.Length && mgr ? mgr.GetWobblySurface(layers[l]).ToString() : "?";
                parts.Add($"{name}={label} {w:0.00}");
            }
            return string.Join(", ", parts);
        }

        public void Dispose()
        {
            if (_scheduled) { _job.Complete(); _scheduled = false; }
            if (_cmds.IsCreated) _cmds.Dispose();
            if (_hits.IsCreated) _hits.Dispose();
            if (_atlas) { _atlas.Release(); UnityEngine.Object.Destroy(_atlas); }
            if (_stage) UnityEngine.Object.Destroy(_stage);
            if (_blank) UnityEngine.Object.Destroy(_blank);
            _atlas = null;
        }
    }
}
