// Graphics Overhaul: how porous the ground is, per 0.5 m world texel, for the accumulation (Accumulation.cs) and the wet
// look (Wet.shader through Accumulation.cginc). The owner: "Dirt doesn't reflect as much as the road."
//
// A stopgap until PBR materials: the game has no per-material roughness or porosity, but it labels its surfaces for the
// footstep sounds (WobblySurface: a collider's WobblySurfaceMaterial, else a terrain layer's label through
// TerrainLayerSurfaceManager), and those labels say enough: dirt, sand and grass soak, roads and roofs ("General"), metal and
// ice don't. When PBR materials land, their per-material porosity becomes the source and Label() the fallback for materials
// without it; only Measure() changes. Everything else reads the result through Porosity.cginc's readers or At() here.
//
// Measured the way the game's feet find their surface: a ray straight down per texel (RaycastCommand, on the job threads),
// the highest static collider hit. A terrain's texel weighs its layers' labels by the splat (the feet take the strongest
// layer; weighting blends the edges). Once when a tile comes into a slot, again when the field redraws it and the last
// measure is older than RemeasureSeconds (chunks load their objects over seconds). Results are read in slices, so a frame
// spends at most SliceRays hits' worth of main-thread time.
using System;
using System.Collections.Generic;
using System.Diagnostics;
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
        public int SliceRays = 1024, MaxHits = 4;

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
        private readonly Dictionary<Collider, Vector2> _byCollider = new Dictionary<Collider, Vector2>();
        private readonly List<(int Slot, int X, int Z)> _todo = new List<(int, int, int)>();
        private NativeArray<RaycastCommand> _cmds;
        private NativeArray<RaycastHit> _hits;
        private JobHandle _job;
        private bool _busy, _scheduled, _failed;
        private int _slot, _x, _z, _done;
        private readonly Dictionary<Terrain, TerrainPatch> _patches = new Dictionary<Terrain, TerrainPatch>();
        private readonly Stopwatch _watch = new Stopwatch();

        private sealed class TerrainPatch
        {
            public float[,,] A;   // the splat over the tile (z, x, layer)
            public int X0, Z0, W, H;
            public Vector2[] Layers;
        }

        public int Measured { get; private set; }
        public double LastMs { get; private set; }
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
            if (_busy && _slot == slot) _slot = -1;
            Graphics.CopyTexture(_blank, 0, 0, 0, 0, Texels, Texels, _atlas, 0, 0, (slot % Slots) * Texels, (slot / Slots) * Texels);
        }

        /// <summary>Measures a fine tile (32 m) into a slot, after the ones queued before it.</summary>
        public void Request(int slot, int x, int z)
        {
            if (!Setup()) return;
            _todo.RemoveAll(t => t.Slot == slot);
            _todo.Add((slot, x, z));
        }

        /// <summary>Moves the measures on: schedules the next tile's rays, or reads a slice of the running one's.</summary>
        public void Update()
        {
            LastMs = 0;
            if (_failed || !_atlas) return;
            _watch.Restart();
            try
            {
                if (!_busy)
                {
                    if (_todo.Count == 0) return;
                    (_slot, _x, _z) = _todo[0];
                    _todo.RemoveAt(0);
                    Schedule();
                    return;
                }
                if (_scheduled)
                {
                    if (!_job.IsCompleted) return;
                    _job.Complete();
                    _scheduled = false;
                    _patches.Clear();
                }
                if (_slot < 0) { _busy = false; return; }   // cleared meanwhile
                int end = Math.Min(_done + SliceRays, Texels * Texels);
                for (int i = _done; i < end; i++)
                {
                    var v = Read(i);
                    _px[2 * i] = Mathf.FloatToHalf(v.x);
                    _px[2 * i + 1] = Mathf.FloatToHalf(v.y);
                }
                _done = end;
                if (_done < Texels * Texels) return;
                _stage.SetPixelData(_px, 0);
                _stage.Apply(false);
                Graphics.CopyTexture(_stage, 0, 0, 0, 0, Texels, Texels, _atlas, 0, 0, (_slot % Slots) * Texels, (_slot / Slots) * Texels);
                Measured++;
                _busy = false;
            }
            catch (Exception e)
            {
                _log.LogWarning($"Porosity: measuring failed ({e.GetType().Name}: {e.Message}); every surface reads as unknown from now on");
                if (_scheduled) { _job.Complete(); _scheduled = false; }
                _failed = true;
            }
            finally { LastMs = _watch.Elapsed.TotalMilliseconds; }
        }

        private void Schedule()
        {
            var q = new QueryParameters(Physics.DefaultRaycastLayers, false, QueryTriggerInteraction.Ignore, false);
            float x0 = _x * Texels * Texel, z0 = _z * Texels * Texel;
            for (int j = 0; j < Texels; j++)
                for (int i = 0; i < Texels; i++)
                    _cmds[j * Texels + i] = new RaycastCommand(new Vector3(x0 + (i + 0.5f) * Texel, RayTop, z0 + (j + 0.5f) * Texel), Vector3.down, q, RayLength);
            _job = RaycastCommand.ScheduleBatch(_cmds, _hits, 64, MaxHits);
            JobHandle.ScheduleBatchedJobs();
            _busy = _scheduled = true;
            _done = 0;
        }

        // Texel i's porosity: its highest hit on something that doesn't move (bodies and players come and go).
        private Vector2 Read(int i)
        {
            int best = -1; float bestY = float.MinValue;
            for (int k = 0; k < MaxHits; k++)
            {
                var h = _hits[i * MaxHits + k];
                var c = h.collider;
                if (!c) break;
                var rb = c.attachedRigidbody;
                if (rb && !rb.isKinematic) continue;
                if (h.point.y > bestY) { bestY = h.point.y; best = k; }
            }
            if (best < 0) return Unknown;
            var hit = _hits[i * MaxHits + best];
            return Of(hit.collider, hit.point, _patches);
        }

        private Vector2 Of(Collider c, Vector3 p, Dictionary<Terrain, TerrainPatch> patches)
        {
            if (c is TerrainCollider)
            {
                var t = c.GetComponent<Terrain>();
                return t ? OfTerrain(t, p, patches) : Unknown;
            }
            if (!_byCollider.TryGetValue(c, out var v))
            {
                if (_byCollider.Count > 20000) _byCollider.Clear();
                var m = c.GetComponentInParent<WobblySurfaceMaterial>();
                var s = m ? m.GetWobblySurface() : WobblySurface.General;
                _byCollider[c] = v = s == WobblySurface.None ? Unknown : Label(s);
            }
            return v;
        }

        // The splat's weights at a point, each layer's label weighed in (a patch of the splat per terrain per tile).
        private Vector2 OfTerrain(Terrain t, Vector3 p, Dictionary<Terrain, TerrainPatch> patches)
        {
            var td = t.terrainData;
            if (!td || td.alphamapLayers == 0) return Unknown;
            var pos = t.GetPosition();
            int aw = td.alphamapWidth, ah = td.alphamapHeight;
            if (patches == null || !patches.TryGetValue(t, out var pt))
            {
                // This tile's square of the splat (or, for At(), the one texel).
                float side = patches == null ? 0f : Texels * Texel;
                float x0 = patches == null ? p.x : _x * side, z0 = patches == null ? p.z : _z * side;
                int ax0 = Mathf.Clamp(Mathf.FloorToInt((x0 - pos.x) / td.size.x * aw), 0, aw - 1);
                int az0 = Mathf.Clamp(Mathf.FloorToInt((z0 - pos.z) / td.size.z * ah), 0, ah - 1);
                int ax1 = Mathf.Clamp(Mathf.FloorToInt((x0 + side - pos.x) / td.size.x * aw), 0, aw - 1);
                int az1 = Mathf.Clamp(Mathf.FloorToInt((z0 + side - pos.z) / td.size.z * ah), 0, ah - 1);
                pt = new TerrainPatch { X0 = ax0, Z0 = az0, W = ax1 - ax0 + 1, H = az1 - az0 + 1 };
                pt.A = td.GetAlphamaps(ax0, az0, pt.W, pt.H);
                var layers = td.terrainLayers;
                pt.Layers = new Vector2[td.alphamapLayers];
                var mgr = UnitySingleton<TerrainLayerSurfaceManager>.Instance;
                for (int l = 0; l < pt.Layers.Length; l++)
                    pt.Layers[l] = layers != null && l < layers.Length && mgr ? Label(mgr.GetWobblySurface(layers[l])) : Unknown;
                if (patches != null) patches[t] = pt;
            }
            int ix = Mathf.Clamp(Mathf.FloorToInt((p.x - pos.x) / td.size.x * aw) - pt.X0, 0, pt.W - 1);
            int iz = Mathf.Clamp(Mathf.FloorToInt((p.z - pos.z) / td.size.z * ah) - pt.Z0, 0, pt.H - 1);
            Vector2 sum = Vector2.zero; float wsum = 0f;
            for (int l = 0; l < pt.Layers.Length; l++)
            {
                float w = pt.A[iz, ix, l];
                sum += w * pt.Layers[l]; wsum += w;
            }
            return wsum > 1e-3f ? sum / wsum : Unknown;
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
                return t ? OfTerrain(t, best.point, null) : Unknown;
            }
            var m = best.collider.GetComponentInParent<WobblySurfaceMaterial>();
            surface = $"{(m ? m.GetWobblySurface().ToString() : "General (no label)")} on {best.collider.name}";
            return Of(best.collider, best.point, null);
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
