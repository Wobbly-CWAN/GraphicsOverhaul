// Graphics Overhaul: the renderers the height field draws (Occlusion.cs), found once and kept by place, so a tile is drawn
// renderer by renderer from a command buffer, a few a frame, instead of by a camera (whose cull of the whole scene cost about
// 1 ms a render on 1.2 however little it drew: run fieldprof-a).
//
// Found: every renderer in the loaded scenes (inactive ones too: the game switches a chunk's objects on over seconds), once,
// then each scene that loads later, root by root (and again 8 s on, for what its scripts make at start). Both go through
// the list a slice a frame. Kept: per 32 m cell of the ground (a fine tile), an entry in every cell its bounds cross; one
// wider than 8 cells in the big list every tile looks at. An LOD group's renderers count only at the level a tile's scale
// picks, as the tile camera picked them (screen height size / side x 4, Occlusion.TileLodBias): the fine tiles and the coarse
// apart. A destroyed renderer is dropped where a tile's draw meets it; one moved is listed again where it is.
// Made at runtime: each loaded scene's roots are looked at again, a scene a check (all of them every RootCheckSeconds, 1 s), and a
// root that wasn't there the time before is walked like a scene's (what Instantiate or new GameObject makes as a new root).
// What's made under a root that was there already isn't found (a limit; the bodies' layer has what moves). Run wxacc-main-1.2:
// without it, the test's pits (a new root) never reached the field.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace GraphicsOverhaul
{
    internal sealed class FieldIndex
    {
        internal sealed class Entry
        {
            public Renderer R;
            public GameObject Go;
            public MeshFilter Mf;    // a mesh renderer's filter, and the mesh Draw was made for (made again if it changes)
            public Mesh Mesh;
            public int Id, Layer;
            public Bounds B;
            public byte Lod = 3;     // 1 drawn in the fine tiles, 2 in the coarse
            public int StampF, StampC, StampL;   // the last fine, coarse and lamp-cube walks that met it (it sits in every cell its bounds cross)
            public bool Big, Listed, Gone;
            public int X0, Z0, X1, Z1;   // the cells it's listed in
            public int[] Draw, Sub;  // per material: -1 none, 0 the plain pass, k > 0 cut out with material k; its sub-mesh (Prepare)
        }

        public float CellSize = 32f;
        public int BigCells = 8;
        /// <summary>The screen height a tile's scale gives an LOD group (its world size / the tile's side x this), as the tile
        /// camera's did.</summary>
        public float LodBias = 4f;
        public float FineSide = 32f, CoarseSide = 256f;

        private readonly Dictionary<long, List<Entry>> _cells = new Dictionary<long, List<Entry>>();
        private readonly List<Entry> _big = new List<Entry>();
        private readonly HashSet<int> _known = new HashSet<int>();
        private readonly Dictionary<int, byte> _lodOf = new Dictionary<int, byte>();   // renderer id -> its LOD bits
        // Renderers found on objects switched off (their bounds aren't to be trusted): looked at again a few a frame, listed
        // once their object is on (a chunk's objects come on over seconds after it loads).
        private readonly List<Entry> _asleep = new List<Entry>();
        private int _asleepAt;
        private Entry _last;
        /// <summary>How many sleeping renderers a frame are looked at again.</summary>
        public int WakeChecks = 96;

        // ---- what's still to go through
        private Renderer[] _found;
        private int _foundAt;
        private LODGroup[] _groups;
        private int _groupAt;
        private readonly List<LODGroup> _groupList = new List<LODGroup>();
        private readonly List<Renderer> _rendList = new List<Renderer>();
        private readonly List<(Scene Scene, float At)> _scenes = new List<(Scene, float)>();
        private readonly List<GameObject> _roots = new List<GameObject>();
        private readonly Queue<GameObject> _rootQueue = new Queue<GameObject>();
        private readonly Stack<Transform> _stack = new Stack<Transform>();
        /// <summary>The self-test's: the objects gone through for scenes loaded later.</summary>
        public long Walked;
        // ---- the roots looked at again
        /// <summary>Every loaded scene's roots are looked at again within this (one scene a check).</summary>
        public float RootCheckSeconds = 1f;   // 0.5 s cost 0.011 ms a frame still, 0.031 flying (fieldcost-field3-1.2)
        private float _rootCheckAt;
        private int _rootScene;
        private readonly Dictionary<int, HashSet<int>> _rootsOf = new Dictionary<int, HashSet<int>>();   // scene handle -> its roots' ids
        private readonly HashSet<int> _rootsNow = new HashSet<int>();
        private readonly List<int> _handlesGone = new List<int>();
        /// <summary>The self-test's: new roots found and walked.</summary>
        public int NewRoots { get; private set; }
        private bool _started;
        // Where renderers listed since the last TakeAdded lie: their bounds' union on the ground per 256 m of it (two far apart
        // mustn't mark everything between).
        private readonly Dictionary<long, Rect> _addedAt = new Dictionary<long, Rect>();
        private readonly Dictionary<long, Rect> _addedCubes = new Dictionary<long, Rect>();   // the same, for the lamp cubes (LampCubes.cs)

        /// <summary>Where renderers listed after the first find lie, once each (the tiles there are to be drawn again).</summary>
        public bool TakeAdded(List<Rect> into) => Take(_addedAt, into);
        /// <summary>The same for the lamp cubes (their own copy: the cubes there are to be drawn again).</summary>
        public bool TakeAddedCubes(List<Rect> into) => Take(_addedCubes, into);

        private static bool Take(Dictionary<long, Rect> added, List<Rect> into)
        {
            if (added.Count == 0) return false;
            into.AddRange(added.Values);
            added.Clear();
            return true;
        }

        /// <summary>The first find is gone through (before that, a tile drawn may miss what's not listed yet).</summary>
        public bool Ready => _started && _found == null && _groups == null;
        /// <summary>Bumped whenever renderers are listed: a tile drawn before may miss them.</summary>
        public int Serial { get; private set; }
        public int Entries => _known.Count;
        public int Asleep => _asleep.Count;
        public int Cells => _cells.Count;
        /// <summary>The self-test's: the first find's time (ms) and its counts.</summary>
        public double FindMs { get; private set; }
        public int Found { get; private set; }

        public void SceneLoaded(Scene s)
        {
            if (!_started) return;   // the first find takes it
            _scenes.Add((s, 0f));
            _scenes.Add((s, Time.unscaledTime + 8f));
        }

        /// <summary>Lists renderers until the watch passes stopMs. The first call finds every renderer and LOD group loaded.</summary>
        public void Step(Stopwatch watch, double stopMs)
        {
            if (!_started)
            {
                _started = true;
                long t0 = Stopwatch.GetTimestamp();
                _groups = UnityEngine.Object.FindObjectsByType<LODGroup>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                _found = UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                FindMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                Found = _found.Length;
                _groupAt = _foundAt = 0;
                return;
            }
            int n = 0;
            // The LOD groups first: an entry takes its bits when it's made.
            while (_groups != null)
            {
                if (_groupAt >= _groups.Length) { _groups = null; break; }
                if ((++n & 7) == 0 && watch.Elapsed.TotalMilliseconds > stopMs) return;
                Group(_groups[_groupAt++]);
            }
            while (_found != null)
            {
                if (_foundAt >= _found.Length)
                {
                    _found = null;
                    Serial++;
                    // The scenes the first find went through, again 8 s on, for what their scripts make at start.
                    float at = Time.unscaledTime + 8f;
                    for (int i = 0; i < SceneManager.sceneCount; i++) _scenes.Add((SceneManager.GetSceneAt(i), at));
                    break;
                }
                if ((++n & 15) == 0 && watch.Elapsed.TotalMilliseconds > stopMs) { Serial++; return; }
                Add(_found[_foundAt++]);
            }
            // Scenes loaded since: their objects one at a time, parents first (an LOD group before its levels' renderers), so a
            // big root doesn't make a big frame.
            float now = Time.unscaledTime;
            for (int i = 0; i < _scenes.Count && _rootQueue.Count == 0 && _stack.Count == 0; i++)
            {
                if (_scenes[i].At > now) continue;
                var s = _scenes[i].Scene;
                _scenes.RemoveAt(i--);
                if (!s.IsValid() || !s.isLoaded) continue;
                _roots.Clear();
                s.GetRootGameObjects(_roots);
                foreach (var r in _roots) _rootQueue.Enqueue(r);
            }
            if (_found == null && _groups == null && _rootQueue.Count == 0 && _stack.Count == 0 && now >= _rootCheckAt) CheckRoots(now);
            bool added = false;
            while (_stack.Count > 0 || _rootQueue.Count > 0)
            {
                if ((++n & 7) == 0 && watch.Elapsed.TotalMilliseconds > stopMs) break;
                if (_stack.Count == 0) { var root = _rootQueue.Dequeue(); if (root) _stack.Push(root.transform); continue; }
                var t = _stack.Pop();
                if (!t) continue;
                Walked++;
                t.GetComponents(_groupList);
                foreach (var g in _groupList) Group(g);
                t.GetComponents(_rendList);
                foreach (var r in _rendList)
                    if (Add(r)) { added = true; Grow(_last.B); }
                for (int c = t.childCount - 1; c >= 0; c--) _stack.Push(t.GetChild(c));
            }
            // A few of the sleeping ones: listed once on, where they are.
            for (int k = 0; k < WakeChecks && _asleep.Count > 0; k++)
            {
                if (_asleepAt >= _asleep.Count) _asleepAt = 0;
                var e = _asleep[_asleepAt];
                if (!e.R) { _asleep[_asleepAt] = _asleep[_asleep.Count - 1]; _asleep.RemoveAt(_asleep.Count - 1); continue; }
                if (!e.Go || !e.Go.activeInHierarchy) { _asleepAt++; continue; }
                _asleep[_asleepAt] = _asleep[_asleep.Count - 1];
                _asleep.RemoveAt(_asleep.Count - 1);
                e.B = e.R.bounds;
                e.Layer = e.Go.layer;
                List(e);
                added = true;
                Grow(e.B);
            }
            if (added) Serial++;
        }

        // One scene's roots against the last time: the new ones walked. A scene seen the first time only records them (its
        // load's walk, or the first find, has them).
        private void CheckRoots(float now)
        {
            int n = SceneManager.sceneCount;
            _rootCheckAt = now + RootCheckSeconds / Mathf.Max(1, n);
            if (_rootScene >= n)
            {
                _rootScene = 0;
                // Scenes unloaded since: their records go.
                _handlesGone.Clear();
                foreach (var h in _rootsOf.Keys)
                {
                    bool loaded = false;
                    for (int i = 0; i < n && !loaded; i++) { var sc = SceneManager.GetSceneAt(i); loaded = sc.handle == h && sc.isLoaded; }
                    if (!loaded) _handlesGone.Add(h);
                }
                foreach (var h in _handlesGone) _rootsOf.Remove(h);
            }
            if (n == 0) return;
            var s = SceneManager.GetSceneAt(_rootScene++);
            if (!s.IsValid() || !s.isLoaded) return;
            _roots.Clear();
            s.GetRootGameObjects(_roots);
            bool first = !_rootsOf.TryGetValue(s.handle, out var seen);
            if (first) { seen = new HashSet<int>(); _rootsOf[s.handle] = seen; }
            _rootsNow.Clear();
            foreach (var r in _roots)
            {
                int id = r.GetInstanceID();
                _rootsNow.Add(id);
                if (!first && !seen.Contains(id)) { _rootQueue.Enqueue(r); NewRoots++; }
            }
            seen.Clear();
            seen.UnionWith(_rootsNow);
        }

        private void Grow(Bounds b)
        {
            var rr = Rect.MinMaxRect(b.min.x, b.min.z, b.max.x, b.max.z);
            long k = CellKey(Mathf.FloorToInt(b.center.x / 256f), Mathf.FloorToInt(b.center.z / 256f));
            Union(_addedAt, k, rr);
            Union(_addedCubes, k, rr);
        }

        private static void Union(Dictionary<long, Rect> added, long k, Rect rr) =>
            added[k] = added.TryGetValue(k, out var a)
                ? Rect.MinMaxRect(Mathf.Min(a.xMin, rr.xMin), Mathf.Min(a.yMin, rr.yMin), Mathf.Max(a.xMax, rr.xMax), Mathf.Max(a.yMax, rr.yMax))
                : rr;

        // The level of an LOD group a tile of a side would draw (-1 none), and its renderers' bits.
        private void Group(LODGroup g)
        {
            if (!g) return;
            var lods = g.GetLODs();
            if (lods.Length == 0) return;
            var ls = g.transform.lossyScale;
            float size = g.size * Mathf.Max(Mathf.Abs(ls.x), Mathf.Max(Mathf.Abs(ls.y), Mathf.Abs(ls.z)));
            int fine = Level(lods, size / FineSide * LodBias), coarse = Level(lods, size / CoarseSide * LodBias);
            for (int i = 0; i < lods.Length; i++)
            {
                byte bits = (byte)((i == fine ? 1 : 0) | (i == coarse ? 2 : 0));
                foreach (var r in lods[i].renderers)
                {
                    if (!r) continue;
                    int id = r.GetInstanceID();
                    _lodOf[id] = _lodOf.TryGetValue(id, out byte was) ? (byte)(was | bits) : bits;
                }
            }
        }

        private static int Level(LOD[] lods, float relHeight)
        {
            for (int i = 0; i < lods.Length; i++) if (relHeight >= lods[i].screenRelativeTransitionHeight) return i;
            return -1;
        }

        private bool Add(Renderer r)
        {
            if (!r) return false;
            if (r is ParticleSystemRenderer || r is TrailRenderer || r is LineRenderer || r is BillboardRenderer || r is SpriteRenderer) return false;
            int id = r.GetInstanceID();
            if (!_known.Add(id)) return false;
            var go = r.gameObject;
            var e = new Entry { R = r, Go = go, Id = id, Layer = go.layer };
            if (_lodOf.TryGetValue(id, out byte bits)) e.Lod = bits;
            if (e.Lod == 0) return false;
            if (!go.activeInHierarchy) { _asleep.Add(e); return false; }
            e.B = r.bounds;
            List(e);
            _last = e;
            return true;
        }

        private static long CellKey(int x, int z) => ((long)x << 32) ^ (uint)z;

        private void List(Entry e)
        {
            var b = e.B;
            e.X0 = Mathf.FloorToInt(b.min.x / CellSize); e.X1 = Mathf.FloorToInt(b.max.x / CellSize);
            e.Z0 = Mathf.FloorToInt(b.min.z / CellSize); e.Z1 = Mathf.FloorToInt(b.max.z / CellSize);
            e.Big = e.X1 - e.X0 >= BigCells || e.Z1 - e.Z0 >= BigCells;
            if (e.Big) { _big.Add(e); e.Listed = true; return; }
            for (int x = e.X0; x <= e.X1; x++)
                for (int z = e.Z0; z <= e.Z1; z++)
                {
                    long k = CellKey(x, z);
                    if (!_cells.TryGetValue(k, out var l)) _cells[k] = l = new List<Entry>();
                    l.Add(e);
                }
            e.Listed = true;
        }

        private void Unlist(Entry e)
        {
            if (!e.Listed) return;
            e.Listed = false;
            if (e.Big) { RemoveFrom(_big, e); return; }
            for (int x = e.X0; x <= e.X1; x++)
                for (int z = e.Z0; z <= e.Z1; z++)
                    if (_cells.TryGetValue(CellKey(x, z), out var l)) { RemoveFrom(l, e); if (l.Count == 0) _cells.Remove(CellKey(x, z)); }
        }

        // Out of one list, every walk in it kept on its next entry (a walk paused mid-list over frames included).
        private void RemoveFrom(List<Entry> l, Entry e)
        {
            int i = l.IndexOf(e);
            if (i < 0) return;
            l.RemoveAt(i);
            foreach (var w in _walks) if (w != null && ReferenceEquals(w.List, l) && w.At > i) w.At--;
        }

        /// <summary>A renderer that moved since it was listed: listed again where it is now.</summary>
        public void Moved(Entry e, Bounds now)
        {
            Unlist(e);
            e.B = now;
            List(e);
        }

        /// <summary>A destroyed renderer: out of every cell, and forgotten (a destroyed object's id is never met again).</summary>
        public void Drop(Entry e)
        {
            e.Gone = true;
            Unlist(e);
            _known.Remove(e.Id);
            _lodOf.Remove(e.Id);
        }

        /// <summary>A renderer met switched off: out of every cell until it comes on again, then listed where it is then (a
        /// pooled prop may come back on somewhere else).</summary>
        public void Sleep(Entry e)
        {
            Unlist(e);
            _asleep.Add(e);
        }

        // ---- a walk over a tile's entries, a few at a time

        /// <summary>Where a walk over a tile stands: the cell (its index across the tile, then the big list) and the entry in it.</summary>
        public sealed class Walk
        {
            public int X0, Z0, N;       // the tile's first cell and its side in cells
            public Rect Rect;
            public int Stamp, Cell, At, Slot;   // Slot: 0 the fine tiles' walk, 1 the coarse, 2 the lamp cubes' (LampCubes.cs)
            public byte Bit;
            public List<Entry> List;    // the list it's in
            /// <summary>In its last list (the big one): the next entries may be its last.</summary>
            public bool Last => Cell >= N * N;
        }

        private int _stamp;
        private readonly Walk[] _walks = new Walk[3];   // the walk going on for each layer, and the lamp cubes'

        public void Begin(Walk w, Rect tile, bool coarse) => Begin(w, tile, coarse ? 1 : 0);

        /// <summary>A walk over a square of whole cells (tile's side a multiple of CellSize) for a slot: 0 the fine tiles, 1 the
        /// coarse, 2 the lamp cubes (the LOD levels the fine tiles draw). Each slot has its own stamp, so walks don't meet.</summary>
        public void Begin(Walk w, Rect tile, int slot)
        {
            w.X0 = Mathf.FloorToInt(tile.xMin / CellSize + 0.01f);
            w.Z0 = Mathf.FloorToInt(tile.yMin / CellSize + 0.01f);
            w.N = Mathf.Max(1, Mathf.RoundToInt(tile.width / CellSize));
            w.Rect = tile;
            w.Stamp = ++_stamp;
            w.Cell = 0; w.At = 0; w.List = null;
            w.Bit = (byte)(slot == 1 ? 2 : 1);
            w.Slot = slot;
            _walks[slot] = w;
        }

        /// <summary>The next entry over the tile for its layer (by the bounds it was listed with), null when the walk is done.</summary>
        public Entry Next(Walk w)
        {
            int cells = w.N * w.N;
            while (w.Cell <= cells)
            {
                List<Entry> l;
                if (w.Cell == cells) l = _big;
                else if (!_cells.TryGetValue(CellKey(w.X0 + w.Cell % w.N, w.Z0 + w.Cell / w.N), out l)) { w.Cell++; w.At = 0; w.List = null; continue; }
                if (!ReferenceEquals(w.List, l)) { if (w.List != null) w.At = 0; w.List = l; }   // its list was emptied and made again
                while (w.At < l.Count)
                {
                    var e = l[w.At++];
                    if ((e.Lod & w.Bit) == 0) continue;
                    if (w.Slot == 0) { if (e.StampF == w.Stamp) continue; e.StampF = w.Stamp; }
                    else if (w.Slot == 1) { if (e.StampC == w.Stamp) continue; e.StampC = w.Stamp; }
                    else { if (e.StampL == w.Stamp) continue; e.StampL = w.Stamp; }
                    var b = e.B;
                    if (b.max.x < w.Rect.xMin || b.min.x > w.Rect.xMax || b.max.z < w.Rect.yMin || b.min.z > w.Rect.yMax) continue;
                    return e;
                }
                w.Cell++; w.At = 0; w.List = null;
            }
            return null;
        }

        public void Clear()
        {
            _cells.Clear(); _big.Clear(); _known.Clear(); _lodOf.Clear(); _asleep.Clear(); _addedAt.Clear(); _addedCubes.Clear();
            _walks[0] = _walks[1] = _walks[2] = null;
            _found = null; _groups = null; _scenes.Clear(); _rootQueue.Clear(); _stack.Clear(); _rootsOf.Clear();
            _started = false;
            Serial++;
        }
    }
}
