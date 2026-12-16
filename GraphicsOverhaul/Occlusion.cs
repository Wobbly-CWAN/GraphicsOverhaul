// Graphics Overhaul: where the sky reaches, as one feature every weather effect reads (weather-design.md 3.1, step W1).
//
// Square tiles of the highest surface, anchored to the world and shared by every camera, in one atlas:
//  - fine: FineTile m at 0.25 m a texel, within FineRadius of each camera that needs them;
//  - coarse: CoarseTile m at 2 m a texel, within CoarseRadius (the far drop boxes, the far wet ground).
// A tile is drawn once when it comes into range, nearest first, a few a frame at most; then redrawn now and then, oldest first
// (the game switches chunk objects on and combines them over seconds after load, and doors and props change). Turning the
// camera redraws nothing. Each tile: the opaque meshes from above with a replacement shader (both texture names the game uses
// declared, so leaves cut out right), the Water layer, then every loaded terrain stamped from its own heightmap (the game draws
// its terrains instanced, which a replacement shader can't follow). Bodies (anything with a rigidbody under 30 m, parked or
// driving) and characters are left out of it.
// Per camera, a dynamic layer redrawn every frame: every body near it as its oriented box from above (top and bottom; the
// moving ones again apart). Drops stop on car roofs; the surface passes leave a moving body's own pixels alone; a car driving
// through leaves the ground under it as it was.
// The readers: Shaders/Occlusion.cginc in the shaders (globals bound per camera before it renders), MapOf and HeightOf here.
// The GI's sky visibility (SkyVisibility.cs) keeps only the coarse tiles round a camera (KeepCoarse) and computes its own
// product from each coarse tile as it's drawn (CoarseTileDrawn, CoarseSlot); the readers above stay off for such a camera.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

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
        /// <summary>At most this many fine tiles drawn a frame, and a coarse one every CoarseEvery s.</summary>
        public int FinePerFrame = 1;
        public float CoarseEvery = 0.25f;
        /// <summary>A drawn tile in range is redrawn once it's this old (s), oldest first, one a frame at most.</summary>
        public float RefreshFine = 8f, RefreshCoarse = 60f;
        /// <summary>The level-of-detail bias for tile renders: at the default, small LOD groups drop out of a wide view from above.</summary>
        public float TileLodBias = 4f;
        public float BuildHeight = 3000f;

        // ---- bodies
        /// <summary>Leave bodies out of the static top (they go in the dynamic layer). False: they're drawn in, the old way.</summary>
        public bool MapSkipMovers = true;
        public float BodyMaxSize = 30f, BodyMinSize = 0.3f, MoverSpeed = 0.5f, MovingHold = 1f, MoverListEvery = 3f;
        public float DynSide = 64f;
        /// <summary>The self-test's: the renderers the last tile render left out.</summary>
        public int MapSkipped { get; private set; }
        /// <summary>The self-test's: tiles drawn since load, fine and coarse, and the bodies in the last dynamic layer.</summary>
        public int FineDrawn { get; private set; }
        public int CoarseDrawn { get; private set; }
        /// <summary>Tiles drawn because they were missing (came into range), not refreshed for their age.</summary>
        public int NewDrawn { get; private set; }
        public int DynBodies { get; private set; }
        /// <summary>The self-test's: every kept camera has the field, whoever asks; and the last update's main-thread time (ms).</summary>
        public bool ForceKeep = false;
        public double LastUpdateMs { get; private set; }
        private readonly System.Diagnostics.Stopwatch _watch = new System.Diagnostics.Stopwatch();

        /// <summary>Who needs a camera's field kept current (the drops while something falls, the wetness while it dries, the
        /// snow while it lies, the lamp guard); any of them asking is enough.</summary>
        public readonly List<Func<Camera, bool>> KeepMaps = new List<Func<Camera, bool>>();
        /// <summary>Who needs only the coarse tiles round a camera (the GI's sky visibility): they're drawn and refreshed as for
        /// the others, with no fine tiles and no dynamic layer, and the readers stay off for that camera unless KeepMaps keeps it.</summary>
        public readonly List<Func<Camera, bool>> KeepCoarse = new List<Func<Camera, bool>>();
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

        /// <summary>The self-test's: every drawn coarse tile is due for a redraw now (one at a time, every CoarseEvery).</summary>
        public void RedrawCoarse()
        {
            foreach (var s in _slots) if (s.Used && s.Key.Layer == 1) s.DrawnAt = -1e6f;
        }

        /// <summary>What falls at a point (the plugin sets it to the weather state's rule): the shaders' GO_Kind, per camera
        /// until W1b records it per texel.</summary>
        public Func<Vector3, Precip> KindAt;

        // ---- what falls where: the game's weather volumes as boxes for the shaders (Occlusion.cginc GO_FallAt)
        public float WxListEvery = 5f, SleetBand = 20f, WxReach = 800f;
        public const int WxMax = 64;
        private struct WxBox { public Vector3 C, A0, A1, A2, H; public float Kind, Vol; }
        private readonly List<WxBox> _wx = new List<WxBox>();
        private float _wxAt = -100f;
        private readonly Vector4[] _wxArr = new Vector4[WxMax * 4];
        private readonly float[] _wxDist = new float[WxMax];
        private readonly int[] _wxPick = new int[WxMax];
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
            public float DrawnAt, WantedAt;
        }
        private readonly Slot[] _slots = new Slot[AtlasTiles * AtlasTiles];
        private readonly Dictionary<Key, int> _where = new Dictionary<Key, int>();
        private RenderTexture _atlas, _kinds;
        private Texture2D _index;
        private Color[] _indexPx;
        private bool _indexDirty;
        private float _coarseAt = -100f;
        private readonly List<(Key Key, float Dist)> _missing = new List<(Key, float)>();

        private sealed class View
        {
            public bool Kept;
            public bool CoarseOnly;   // kept for the coarse tiles alone (KeepCoarse)
            public RenderTexture Dyn;
            public Vector4 DynBox;
            public bool DynReady;
        }
        private readonly Dictionary<Camera, View> _views = new Dictionary<Camera, View>();

        private sealed class Body
        {
            public Rigidbody Rb;
            public Renderer[] Renderers;
            public Vector3 Center, Size;   // the box in the body's own space
            public bool HasBox;
            public Vector3 LastPos;
            public float MovingUntil = -100f;
        }
        private readonly List<Body> _bodies = new List<Body>();
        private readonly Dictionary<Rigidbody, Body> _bodyOf = new Dictionary<Rigidbody, Body>();
        private readonly List<Renderer> _hidden = new List<Renderer>();
        private float _bodiesAt = -100f;
        private int _charMask = -1;
        private int _waterLayer = -2;
        private Camera _heightCam;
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
        private const int PassStamp = 0, PassParked = 1, PassMoving = 2, PassCompose = 3, PassKinds = 4;
        private static readonly int IdKindAtlas = Shader.PropertyToID("_GOOccKindAtlas"), IdKindSlot = Shader.PropertyToID("_GOKindSlot");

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

        private RenderTexture _compose;
        /// <summary>The field round a camera as one plain map (the self-test's): a 128 m square at 0.25 m, R the top + 20000, G
        /// the meshes' top + 20000, 0 nothing; B the snow's share of what lies on the ground, A whether anything does; its box
        /// (x, z of the low corner, side, 1), zero when there's no field.</summary>
        /// <summary>The self-test's: a camera's dynamic layer and its box.</summary>
        public (Vector4 Box, RenderTexture Map) DynOf(Camera c) =>
            c && _views.TryGetValue(c, out var v) && v.DynReady ? (v.DynBox, v.Dyn) : (Vector4.zero, null);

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
        /// Time.unscaledTime); false while the slot is free.</summary>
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
                if (b.Rb && near(b.Rb.position)) into.Add((b.Rb, b.Rb.transform.localToWorldMatrix * Matrix4x4.TRS(b.Center, Quaternion.identity, b.Size)));
        }

        // ---- the camera's own cover: in an interior (the game's ambient areas), in a tunnel (its TunnelTrigger volumes, which
        // stop its own rain), or under something drawn straight overhead; eased over CoverSeconds. It drives the fog now (and
        // the sound and haze with W2b); the drops are culled per drop against the field.
        public float CoverSeconds = 1f, CoverReach = 120f;
        private sealed class Cover { public float Value, Raw, At = -1f; public bool Tunnel, Interior, Overhead; public GameplayCameraTunnel Tun; public bool Looked; }
        private readonly Dictionary<Camera, Cover> _cover = new Dictionary<Camera, Cover>();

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
            var hits = Physics.RaycastAll(cam.transform.position, Vector3.up, CoverReach, mask, QueryTriggerInteraction.Ignore);
            foreach (var h in hits)
                if (!h.rigidbody || h.rigidbody.isKinematic) { v.Overhead = true; break; }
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
            Array.Sort(_wxPick, 0, n, Comparer<int>.Create((x, y) => _wx[y].Vol.CompareTo(_wx[x].Vol)));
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

        // Every WxListEvery s: the game's weather volumes as boxes (a box collider as itself, any other collider as its bounds).
        private void ListWeather(float now)
        {
            _wxAt = now;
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
            foreach (var wt in UnityEngine.Object.FindObjectsByType<WeatherTrigger>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (!wt) continue;
                float kind = Code(wt.GetWeatherRainingType());
                foreach (var col in wt.GetComponentsInChildren<Collider>())
                {
                    if (!col || !col.enabled) continue;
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

        /// <summary>Every frame, outside any camera's render: the tiles each kept camera needs, then its dynamic layer.</summary>
        public void Update()
        {
            List<Camera> gone = null;
            foreach (var kv in _views) if (!kv.Key) (gone ??= new List<Camera>()).Add(kv.Key);
            if (gone != null) foreach (var c in gone) { Free(_views[c]); _views.Remove(c); }
            List<Camera> deadCover = null;
            foreach (var kv in _cover) if (!kv.Key) (deadCover ??= new List<Camera>()).Add(kv.Key);
            if (deadCover != null) foreach (var c in deadCover) _cover.Remove(c);
            float now = Time.unscaledTime;
            if (now - _wxAt > WxListEvery) ListWeather(now);
            if (_failed || !_sky.PrecipHeightShader || !_sky.OcclusionToolsShader) return;
            bool any = false;
            int mask = 0;
            foreach (var mc in ModCameras.All)
            {
                var cam = mc.Camera;
                if (!cam) continue;
                bool keep = ForceKeep, coarse = false;
                if (!keep) foreach (var k in KeepMaps) if (k(cam)) { keep = true; break; }
                if (!keep) foreach (var k in KeepCoarse) if (k(cam)) { coarse = true; break; }
                if (!_views.TryGetValue(cam, out var v)) { if (!keep && !coarse) continue; _views[cam] = v = new View(); }
                v.Kept = keep || coarse;
                v.CoarseOnly = !keep && coarse;
                if (!v.Kept) continue;
                any = true;
                mask |= cam.cullingMask;
            }
            if (!any) { LastUpdateMs = 0; return; }
            _watch.Restart();
            try
            {
                Setup();
                try { WatchWorld(now); } catch (Exception e) { _log.LogWarning($"Occlusion: chunk and terrain loads can't be followed ({e.Message})"); _watchBroken = true; }
                if (now - _bodiesAt > MoverListEvery) ListBodies(now);
                Want(now);
                DrawTiles(now, mask);
                if (_indexDirty) { _index.SetPixels(_indexPx); _index.Apply(false); _indexDirty = false; }
                foreach (var kv in _views) if (kv.Value.Kept && !kv.Value.CoarseOnly && kv.Key) DrawDynamic(kv.Key, kv.Value, now);
                LastUpdateMs = _watch.Elapsed.TotalMilliseconds;
            }
            catch (Exception e)
            {
                _log.LogWarning($"Occlusion: the field failed ({e.GetType().Name}: {e.Message}); rain and snow reach everywhere");
                _failed = true;
            }
        }

        // ---- tiles redrawn when the world under them loads: a chunk scene (100 m; its objects switch on and get combined over
        // seconds, so again at 3 s and 8 s) or a terrain tile.
        private WorldManager _wm;
        private Action<Vector2Int> _onChunk;
        private readonly List<(Rect R, float At)> _dirty = new List<(Rect, float)>();
        private int _terrainSig;
        private float _terrainAt = -100f;
        private bool _watchBroken;
        /// <summary>The self-test's: tiles marked for a redraw by loads.</summary>
        public int DirtyMarked { get; private set; }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void WatchWorld(float now)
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
            if (now - _terrainAt > 0.5f)
            {
                _terrainAt = now;
                var ts = Terrain.activeTerrains;
                int sig = 17;
                foreach (var t in ts) if (t) sig = sig * 31 + t.GetInstanceID();
                if (sig != _terrainSig)
                {
                    _terrainSig = sig;
                    foreach (var t in ts)
                        if (t && t.terrainData)
                        {
                            var p = t.GetPosition(); var sz = t.terrainData.size;
                            _dirty.Add((new Rect(p.x, p.z, sz.x, sz.z), now));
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
        }

        // Every drawn tile over the rect is due now (the refresh draws the oldest first, one a frame).
        private void Dirty(Rect r)
        {
            foreach (var s in _slots)
            {
                if (s == null || !s.Used) continue;
                float side = s.Key.Layer == 0 ? FineTile : CoarseTile;
                if (new Rect(s.Key.X * side, s.Key.Z * side, side, side).Overlaps(r)) { s.DrawnAt = -1e6f; DirtyMarked++; }
            }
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
                foreach (var s in _slots) s.Used = false;
                _where.Clear();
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
            if (!_heightCam)
            {
                var go = new GameObject("GraphicsOverhaul occlusion tiles") { hideFlags = HideFlags.HideAndDontSave };
                _heightCam = go.AddComponent<Camera>();
                _heightCam.enabled = false;
                _heightCam.orthographic = true;
                _heightCam.renderingPath = RenderingPath.Forward;
                _heightCam.allowHDR = false;
                _heightCam.allowMSAA = false;
                _heightCam.useOcclusionCulling = false;
                _heightCam.depthTextureMode = DepthTextureMode.None;
            }
            if (_charMask == -1)
            {
                _charMask = 0;
                foreach (var ln in new[] { "Player", "Ragdoll", "Character" }) { int l = LayerMask.NameToLayer(ln); if (l >= 0) _charMask |= 1 << l; }
            }
            if (_waterLayer == -2) _waterLayer = LayerMask.NameToLayer("Water");
        }

        // Marks every tile in range of a kept camera as wanted now, and lists the ones not drawn yet with their distance.
        private void Want(float now)
        {
            _missing.Clear();
            float fineR = FineRadius[Mathf.Clamp((int)_quality.Value - 1, 0, FineRadius.Length - 1)];
            foreach (var kv in _views)
            {
                if (!kv.Value.Kept || !kv.Key) continue;
                var p = kv.Key.transform.position;
                if (!kv.Value.CoarseOnly) WantLayer(0, FineTile, fineR, p, now);
                WantLayer(1, CoarseTile, CoarseRadius, p, now);
            }
        }

        private void WantLayer(int layer, float side, float radius, Vector3 p, float now)
        {
            int x0 = Mathf.FloorToInt((p.x - radius) / side), x1 = Mathf.FloorToInt((p.x + radius) / side);
            int z0 = Mathf.FloorToInt((p.z - radius) / side), z1 = Mathf.FloorToInt((p.z + radius) / side);
            for (int x = x0; x <= x1; x++)
                for (int z = z0; z <= z1; z++)
                {
                    var k = new Key { Layer = layer, X = x, Z = z };
                    float cx = (x + 0.5f) * side, cz = (z + 0.5f) * side;
                    float d = Mathf.Max(0f, Mathf.Max(Mathf.Abs(cx - p.x), Mathf.Abs(cz - p.z)) - 0.5f * side);   // to the tile's edge
                    if (_where.TryGetValue(k, out int si)) _slots[si].WantedAt = now;
                    else
                    {
                        int found = -1;
                        for (int i = 0; i < _missing.Count; i++) if (_missing[i].Key.Equals(k)) { found = i; break; }
                        if (found < 0) _missing.Add((k, d));
                        else if (d < _missing[found].Dist) _missing[found] = (k, d);
                    }
                }
        }

        private void DrawTiles(float now, int mask)
        {
            int fine = 0;
            bool coarseFree = now - _coarseAt >= CoarseEvery;
            if (_missing.Count > 0)
            {
                _missing.Sort((a, b) => a.Dist.CompareTo(b.Dist));
                foreach (var m in _missing)
                {
                    if (m.Key.Layer == 0 ? fine >= FinePerFrame : !coarseFree) continue;
                    int si = Allocate(now);
                    if (si < 0) break;
                    DrawTile(m.Key, si, now, mask);
                    NewDrawn++;
                    if (m.Key.Layer == 0) fine++; else { coarseFree = false; _coarseAt = now; }
                }
            }
            if (fine > 0) return;
            // Nothing new: the oldest wanted tile past its age, one a frame.
            int best = -1; float bestAge = 0f;
            for (int i = 0; i < _slots.Length; i++)
            {
                var s = _slots[i];
                if (!s.Used || s.WantedAt < now) continue;
                if (s.Key.Layer == 1 && !coarseFree) continue;
                float age = (now - s.DrawnAt) / (s.Key.Layer == 0 ? RefreshFine : RefreshCoarse);
                if (age > 1f && age > bestAge) { bestAge = age; best = i; }
            }
            if (best >= 0)
            {
                DrawTile(_slots[best].Key, best, now, mask);
                if (_slots[best].Key.Layer == 1) _coarseAt = now;
            }
        }

        // A free slot, else the one wanted longest ago (never one wanted this frame).
        private int Allocate(float now)
        {
            int lru = -1; float oldest = float.MaxValue;
            for (int i = 0; i < _slots.Length; i++)
            {
                var s = _slots[i];
                if (!s.Used) return i;
                if (s.WantedAt < now && s.WantedAt < oldest) { oldest = s.WantedAt; lru = i; }
            }
            if (lru >= 0) Forget(lru);
            return lru;
        }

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

        // The tile's meshes from above into its slot, the Water layer, then the terrains stamped.
        private void DrawTile(Key k, int si, float now, int mask)
        {
            // Another tile on the same wrapped index entry (64 tiles away) loses its place: forget it first.
            var e = _indexPx[IndexOf(k)];
            if (e.r >= 0f && (e.b != k.X || e.a != k.Z)
                && _where.TryGetValue(new Key { Layer = k.Layer, X = (int)e.b, Z = (int)e.a }, out int other) && other != si) Forget(other);

            float side = k.Layer == 0 ? FineTile : CoarseTile;
            int sx = si % AtlasTiles, sy = si / AtlasTiles;
            var hc = _heightCam;
            hc.targetTexture = _atlas;
            hc.rect = new Rect((float)sx / AtlasTiles, (float)sy / AtlasTiles, 1f / AtlasTiles, 1f / AtlasTiles);
            hc.aspect = 1f;
            hc.orthographicSize = 0.5f * side;
            var center = new Vector3((k.X + 0.5f) * side, BuildHeight, (k.Z + 0.5f) * side);
            hc.transform.SetPositionAndRotation(center, Quaternion.Euler(90f, 0f, 0f));
            hc.nearClipPlane = 0.5f;
            hc.farClipPlane = 2f * BuildHeight + 2000f;
            hc.clearFlags = CameraClearFlags.SolidColor;
            hc.backgroundColor = Color.clear;   // 0: nothing there (the field stores height + 20000)
            hc.cullingMask = mask & ~_charMask;
            float sd = QualitySettings.shadowDistance, lb = QualitySettings.lodBias;
            QualitySettings.shadowDistance = 0f;   // no shadow maps for this render
            QualitySettings.lodBias = TileLodBias;
            var bounds = new Bounds(new Vector3(center.x, 0f, center.z), new Vector3(side + 4f, 1e5f, side + 4f));
            try
            {
                if (MapSkipMovers) HideBodies(bounds);
                hc.RenderWithShader(_sky.PrecipHeightShader, "RenderType");
                if (_waterLayer >= 0 && (mask & (1 << _waterLayer)) != 0)
                {
                    hc.clearFlags = CameraClearFlags.Nothing;
                    hc.cullingMask = 1 << _waterLayer;
                    hc.RenderWithShader(_sky.PrecipHeightShader, "");
                }
            }
            finally
            {
                QualitySettings.shadowDistance = sd;
                QualitySettings.lodBias = lb;
                hc.targetTexture = null;
                hc.rect = new Rect(0f, 0f, 1f, 1f);
                foreach (var r in _hidden) if (r) r.forceRenderingOff = false;
                _hidden.Clear();
            }
            StampTerrains(k, side, sx, sy);
            FillKinds(k, side, sx, sy);

            var s = _slots[si];
            bool fresh = !(s.Used && s.Key.Equals(k)) || s.DrawnAt < -1e5f;
            if (s.Used && !s.Key.Equals(k)) Forget(si);
            s.Key = k; s.Used = true; s.DrawnAt = now; s.WantedAt = now;
            _where[k] = si;
            SetIndex(k, sx, sy);
            if (k.Layer == 0) FineDrawn++;
            else
            {
                CoarseDrawn++;
                try { CoarseTileDrawn?.Invoke(k.X, k.Z, fresh); }
                catch (Exception ex) { _log.LogWarning($"Occlusion: a coarse tile's listener failed ({ex.Message})"); }
            }
        }

        // A tile's kinds (what lies and falls there) from the weather boxes near it, read at the tile's top.
        private void FillKinds(Key k, float side, int sx, int sy)
        {
            float x0 = k.X * side, z0 = k.Z * side;
            _cb.Clear();
            BindWeather(new Vector3(x0 + 0.5f * side, 0f, z0 + 0.5f * side), _cb);
            _cb.SetGlobalTexture(IdAtlas, _atlas);
            _cb.SetRenderTarget(_kinds);
            _cb.SetViewport(new Rect(sx * TileTexels, sy * TileTexels, TileTexels, TileTexels));
            _mpb.Clear();
            _mpb.SetVector(IdTileBox, new Vector4(x0, z0, side, 0f));
            _mpb.SetVector(IdKindSlot, new Vector4((float)sx / AtlasTiles, (float)sy / AtlasTiles, 1f / AtlasTiles, 0f));
            _cb.DrawProcedural(Matrix4x4.identity, _tools, PassKinds, MeshTopology.Triangles, 3, 1, _mpb);
            Graphics.ExecuteCommandBuffer(_cb);
            _cb.Clear();
        }

        private void StampTerrains(Key k, float side, int sx, int sy)
        {
            var terrains = Terrain.activeTerrains;
            if (terrains == null || terrains.Length == 0) return;
            float x0 = k.X * side, z0 = k.Z * side;
            _cb.Clear();
            _cb.SetRenderTarget(_atlas);
            _cb.SetViewport(new Rect(sx * TileTexels, sy * TileTexels, TileTexels, TileTexels));
            int n = 0;
            foreach (var t in terrains)
            {
                if (!t || !t.isActiveAndEnabled || !t.terrainData) continue;
                var td = t.terrainData;
                var hm = td.heightmapTexture;
                if (!hm) continue;
                var p = t.GetPosition();
                var sz = td.size;
                if (p.x > x0 + side || p.z > z0 + side || p.x + sz.x < x0 || p.z + sz.z < z0) continue;
                _mpb.Clear();
                _mpb.SetTexture(IdTerrainHeight, hm);
                _mpb.SetVector(IdTerrainPos, new Vector4(p.x, p.y, p.z, td.heightmapResolution));
                _mpb.SetVector(IdTerrainSize, new Vector4(sz.x, sz.y, sz.z, sz.y / (32766f / 65535f)));
                _mpb.SetVector(IdTileBox, new Vector4(x0, z0, side, 0f));
                _cb.DrawProcedural(Matrix4x4.identity, _tools, PassStamp, MeshTopology.Triangles, 3, 1, _mpb);
                n++;
            }
            if (n > 0) Graphics.ExecuteCommandBuffer(_cb);
            _cb.Clear();
        }

        // ---------------------------------------------------------------- bodies

        private void ListBodies(float now)
        {
            _bodiesAt = now;
            _bodies.Clear();
            foreach (var rb in UnityEngine.Object.FindObjectsByType<Rigidbody>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (!rb || ((1 << rb.gameObject.layer) & _charMask) != 0) continue;
                if (!_bodyOf.TryGetValue(rb, out var b))
                {
                    b = new Body { Rb = rb, Renderers = rb.GetComponentsInChildren<Renderer>(), LastPos = rb.transform.position };
                    Shape(b);
                    _bodyOf[rb] = b;
                }
                if (b.HasBox) _bodies.Add(b);
            }
            if (_bodyOf.Count > 2 * _bodies.Count + 500)
            {
                var dead = new List<Rigidbody>();
                foreach (var kv in _bodyOf) if (!kv.Key) dead.Add(kv.Key);
                foreach (var d in dead) _bodyOf.Remove(d);
            }
        }

        // The box round a body's renderers in its own space, once. Too small or too big (a building on a body): no box.
        private void Shape(Body b)
        {
            var w2l = b.Rb.transform.worldToLocalMatrix;
            Vector3 lo = Vector3.positiveInfinity, hi = Vector3.negativeInfinity;
            bool any = false;
            foreach (var r in b.Renderers)
            {
                if (!r || r is ParticleSystemRenderer || r is TrailRenderer || r is LineRenderer) continue;
                if (((1 << r.gameObject.layer) & _charMask) != 0) continue;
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
            var scale = b.Rb.transform.lossyScale;
            big *= Mathf.Max(Mathf.Abs(scale.x), Mathf.Max(Mathf.Abs(scale.y), Mathf.Abs(scale.z)));
            if (big > BodyMaxSize || big < BodyMinSize) return;
            b.Center = 0.5f * (lo + hi);
            b.Size = size;
            b.HasBox = true;
        }

        // Hides, for a tile's render only, every body's renderers near it.
        private void HideBodies(Bounds tile)
        {
            MapSkipped = 0;
            foreach (var b in _bodies)
            {
                if (!b.Rb) continue;
                var p = b.Rb.transform.position;
                if (!tile.Contains(new Vector3(p.x, 0f, p.z))) continue;
                foreach (var r in b.Renderers)
                    if (r && r.enabled && !r.forceRenderingOff) { r.forceRenderingOff = true; _hidden.Add(r); MapSkipped++; }
            }
        }

        // The camera's dynamic layer: every body within DynSide/2 as its box from above; the moving ones twice.
        private void DrawDynamic(Camera cam, View v, float now)
        {
            if (!v.Dyn)
            {
                int res = Mathf.RoundToInt(DynSide / (FineTile / TileTexels));
                v.Dyn = new RenderTexture(res, res, 0, RenderTextureFormat.ARGBFloat)
                { name = "GraphicsOverhaul occlusion bodies", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
                v.Dyn.Create();
            }
            float texel = FineTile / TileTexels, half = 0.5f * DynSide;
            var p = cam.transform.position;
            float cx = Mathf.Round(p.x / texel) * texel, cz = Mathf.Round(p.z / texel) * texel;
            int np = 0, nm = 0;
            float dt = Mathf.Max(1e-3f, Time.deltaTime);
            foreach (var b in _bodies)
            {
                if (!b.Rb) continue;
                var tr = b.Rb.transform;
                var pos = tr.position;
                // Speed from the transform: on a network client a remote body's velocity reads 0.
                float speed = (pos - b.LastPos).magnitude / dt;
                b.LastPos = pos;
                if (speed > MoverSpeed && speed < 200f) b.MovingUntil = now + MovingHold;
                if (Mathf.Abs(pos.x - cx) > half + 15f || Mathf.Abs(pos.z - cz) > half + 15f) continue;
                var m = tr.localToWorldMatrix * Matrix4x4.TRS(b.Center, Quaternion.identity, b.Size);
                if (now < b.MovingUntil) { if (nm < _moving.Length) _moving[nm++] = m; }
                else if (np < _parked.Length) _parked[np++] = m;
            }
            DynBodies = np + nm;
            var box = new Vector4(cx - half, cz - half, DynSide, 1f);
            _cb.Clear();
            _cb.SetRenderTarget(v.Dyn);
            _cb.ClearRenderTarget(false, true, new Color(-1e4f, -1e4f, -1e4f, -1e4f));
            _cb.SetGlobalVector(IdDynDraw, box);   // the shader places each box from it (no camera matrices)
            // The data goes in through the buffer itself, so each camera's draw reads its own bodies.
            if (np > 0) { _cb.SetBufferData(_parkedBuf, _parked, 0, 0, np); _cb.DrawProcedural(Matrix4x4.identity, _tools, PassParked, MeshTopology.Triangles, 36, np, _parkedMpb); }
            if (nm > 0) { _cb.SetBufferData(_movingBuf, _moving, 0, 0, nm); _cb.DrawProcedural(Matrix4x4.identity, _tools, PassMoving, MeshTopology.Triangles, 36, nm, _movingMpb); }
            Graphics.ExecuteCommandBuffer(_cb);
            _cb.Clear();
            v.DynBox = box;
            v.DynReady = true;
        }

        private static void Free(View v)
        {
            if (v.Dyn) { v.Dyn.Release(); UnityEngine.Object.Destroy(v.Dyn); }
        }

        public void Dispose()
        {
            try { Unwatch(); } catch { }
            _bind?.Dispose();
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
            if (_heightCam) UnityEngine.Object.Destroy(_heightCam.gameObject);
            _cb.Release();
        }
    }
}
