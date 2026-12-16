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
            public int Id, Layer;
            public Bounds B;
            public byte Lod = 3;     // 1 drawn in the fine tiles, 2 in the coarse
            public int StampF, StampC;   // the last fine and coarse walks that met it (it sits in every cell its bounds cross)
            public bool Big, Listed, Gone;
            public int X0, Z0, X1, Z1;   // the cells it's listed in
            public int[] Draw;       // per sub-mesh: -1 none, 0 the plain pass, k > 0 cut out with material k (Prepare)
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
        private bool _started;
        private bool _added;
        private Rect _addedArea;

        /// <summary>Where renderers listed from a scene loaded later lie (their bounds' union on the ground), once.</summary>
        public bool TakeAdded(out Rect area)
        {
            area = _addedArea;
            bool any = _added;
            _added = false;
            return any;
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
                if (_foundAt >= _found.Length) { _found = null; Serial++; break; }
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
                if (!e.R.gameObject.activeInHierarchy) { _asleepAt++; continue; }
                _asleep[_asleepAt] = _asleep[_asleep.Count - 1];
                _asleep.RemoveAt(_asleep.Count - 1);
                e.B = e.R.bounds;
                e.Layer = e.R.gameObject.layer;
                List(e);
                added = true;
                Grow(e.B);
            }
            if (added) Serial++;
        }

        private void Grow(Bounds b)
        {
            var rr = Rect.MinMaxRect(b.min.x, b.min.z, b.max.x, b.max.z);
            _addedArea = _added ? Rect.MinMaxRect(Mathf.Min(_addedArea.xMin, rr.xMin), Mathf.Min(_addedArea.yMin, rr.yMin),
                                                  Mathf.Max(_addedArea.xMax, rr.xMax), Mathf.Max(_addedArea.yMax, rr.yMax)) : rr;
            _added = true;
        }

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
            if (r.shadowCastingMode == ShadowCastingMode.ShadowsOnly) return false;
            var e = new Entry { R = r, Id = id, Layer = r.gameObject.layer };
            if (_lodOf.TryGetValue(id, out byte bits)) e.Lod = bits;
            if (e.Lod == 0) return false;
            if (!r.gameObject.activeInHierarchy) { _asleep.Add(e); return false; }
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
            if (e.Big) { _big.Remove(e); return; }
            for (int x = e.X0; x <= e.X1; x++)
                for (int z = e.Z0; z <= e.Z1; z++)
                    if (_cells.TryGetValue(CellKey(x, z), out var l)) { l.Remove(e); if (l.Count == 0) _cells.Remove(CellKey(x, z)); }
        }

        /// <summary>A renderer that moved since it was listed: listed again where it is now.</summary>
        public void Moved(Entry e, Bounds now)
        {
            Unlist(e);
            e.B = now;
            List(e);
        }

        /// <summary>A destroyed renderer: out of every cell (its id stays known, so a later pass over its scene skips it... a
        /// destroyed object's id is never reused).</summary>
        public void Drop(Entry e)
        {
            e.Gone = true;
            Unlist(e);
        }

        // ---- a walk over a tile's entries, a few at a time

        /// <summary>Where a walk over a tile stands: the cell (its index across the tile, then the big list) and the entry in it.</summary>
        public sealed class Walk
        {
            public int X0, Z0, N;       // the tile's first cell and its side in cells
            public Rect Rect;
            public int Stamp, Cell, At;
            public byte Bit;
        }

        private int _stamp;

        public void Begin(Walk w, Rect tile, bool coarse)
        {
            w.X0 = Mathf.FloorToInt(tile.xMin / CellSize + 0.01f);
            w.Z0 = Mathf.FloorToInt(tile.yMin / CellSize + 0.01f);
            w.N = Mathf.Max(1, Mathf.RoundToInt(tile.width / CellSize));
            w.Rect = tile;
            w.Stamp = ++_stamp;
            w.Cell = 0; w.At = 0;
            w.Bit = (byte)(coarse ? 2 : 1);
        }

        /// <summary>The next entry over the tile for its layer (by the bounds it was listed with), null when the walk is done.</summary>
        public Entry Next(Walk w)
        {
            int cells = w.N * w.N;
            while (w.Cell <= cells)
            {
                List<Entry> l;
                if (w.Cell == cells) l = _big;
                else if (!_cells.TryGetValue(CellKey(w.X0 + w.Cell % w.N, w.Z0 + w.Cell / w.N), out l)) { w.Cell++; w.At = 0; continue; }
                while (w.At < l.Count)
                {
                    var e = l[w.At++];
                    if ((e.Lod & w.Bit) == 0) continue;
                    if (w.Bit == 1) { if (e.StampF == w.Stamp) continue; e.StampF = w.Stamp; }
                    else { if (e.StampC == w.Stamp) continue; e.StampC = w.Stamp; }
                    var b = e.B;
                    if (b.max.x < w.Rect.xMin || b.min.x > w.Rect.xMax || b.max.z < w.Rect.yMin || b.min.z > w.Rect.yMax) continue;
                    return e;
                }
                w.Cell++; w.At = 0;
            }
            return null;
        }

        /// <summary>The walk's place was shifted by a removal in the list it's in (Drop or Moved of the entry just returned).</summary>
        public void Back(Walk w) { if (w.At > 0) w.At--; }

        public void Clear()
        {
            _cells.Clear(); _big.Clear(); _known.Clear(); _lodOf.Clear(); _asleep.Clear();
            _found = null; _groups = null; _scenes.Clear(); _rootQueue.Clear(); _stack.Clear();
            _started = false;
            Serial++;
        }
    }
}
