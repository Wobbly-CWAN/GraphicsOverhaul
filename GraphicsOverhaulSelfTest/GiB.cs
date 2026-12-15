// Graphics Overhaul self-test, mode gi-b: run B of the lighting strategy (strategy.md section 5), the checks the baked-GI
// pipeline rests on. C# and Unity's built-in shaders only, plus the mod's own PrecipHeight shader for the height map. Small
// and capped: one Camera.Render() a frame for the top-down tiles (1024 squared), two 64 x 64 cube faces a frame for the probe,
// a frame between every render, and everything changed is put back right after the render that needed it.
//   1. T14: motion vectors on player 1's camera, copied by a command buffer and read back, still and moving.
//   2. T8 (P1, P2, P3, P4): top-down captures of 4 tiles of 384 m (two at the village, the farm, one further west, so the
//      terrain is at LOD 0, 1 and 2): ortho forward with neutral light (albedo), the PrecipHeight replacement (height), and a
//      near-ortho perspective deferred camera from 50 km (RT0, RT2, depth at AfterGBuffer); LODGroups drawn at lodBias 1, 4
//      and 8 against the ortho formula; the renderers drawn, by layer and kind, and a draft of the bake's renderer filter.
//   3. P5: the settle time of ProcessSceneChunkObjects, at the mode's start and after a teleport to the city.
//   4. T11 (P11): one probe's G-buffer cube by a mod camera (deferred, 90 degrees, 64 x 64, HDR, near 0.05, far 60) in a box
//      built at y -3000 (depth and face orientation against Physics.Raycast, normals, albedo), then on a city street.
//   5. P12: RT3 at AfterGBuffer with the ambient zeroed holds emission only (plain walls zero, emitters lit), day and night.
//   6. P16: the content-hash records (r7-bake.md 3.3) of the loaded chunk scenes and the extras, by day and by night.
//   7. P18: skipped (needs a scene change to each arcade map).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace GraphicsOverhaulSelfTest
{
    /// <summary>gi-b's census: the stamp of the last render of <see cref="Target"/> that drew this object's renderer.</summary>
    internal sealed class GiSeen : MonoBehaviour
    {
        public static Camera Target;
        public static int Stamp;
        public int Seen = -1;
        private void OnWillRenderObject() { if (Target != null && Camera.current == Target) Seen = Stamp; }
    }

    public partial class SelfTest
    {
        private float _giWorldAt = -1f;   // realtimeSinceStartup when ModWorld.Loaded last fired (set in Awake), for P5
        private readonly List<UnityEngine.Object> _giTrash = new List<UnityEngine.Object>();
        private readonly List<CommandBuffer> _giCbs = new List<CommandBuffer>();
        private Camera _giProbe;
        private CommandBuffer _giCbG, _giCbL;
        private RenderTexture[,] _giFaceRt;   // [face, 0 RT0 | 1 RT2 | 2 RT3 | 3 ResolvedDepth | 4 _CameraDepthTexture]

        private const float GiTileSize = 384f, GiGridOrigin = -1536f, GiFarY = 50000f;
        private const int GiRes = 1024, GiN = 64;
        private const float GiNear = 0.05f, GiFar = 60f;
        private const float GiDielectric = 0.220916301f;   // unity_ColorSpaceDielectricSpec.r in gamma space: RT0 = albedo x (1 - this)
        private static readonly Color GiSentinel = new Color(-7f, -7f, -7f, -7f);

        // The cube's faces in Unity's order, each a LookRotation(forward, up) whose image (row 0 at the top) is the D3D cube face.
        private static readonly Vector3[] GiFaceFwd = { Vector3.right, Vector3.left, Vector3.up, Vector3.down, Vector3.forward, Vector3.back };
        private static readonly Vector3[] GiFaceUp = { Vector3.up, Vector3.up, Vector3.back, Vector3.forward, Vector3.up, Vector3.up };
        private static readonly string[] GiFaceName = { "+X", "-X", "+Y", "-Y", "+Z", "-Z" };

        // A slice of the 8 x 8 grid of 384 m tiles over +-1536 m: the village and the tile south of it (chunks loaded, terrain
        // LOD 0), the farm (terrain LOD 1 and 2, the Farm extra) and one further west (LOD 2, mostly coast).
        private static readonly (string Name, int Ix, int Iz)[] GiTiles = { ("village", 4, 4), ("village-south", 4, 3), ("farm", 1, 4), ("west", 0, 5) };

        private static readonly FieldInfo GiHlodCombined = HarmonyLib.AccessTools.Field(typeof(WobblyHLODController), "combinedRenderers");
        private static readonly FieldInfo GiHlodOriginal = HarmonyLib.AccessTools.Field(typeof(WobblyHLODController), "originalRenderers");
        private static readonly FieldInfo GiExtrasField = HarmonyLib.AccessTools.Field(typeof(WorldManager), "extraScenesLoaded");
        private static readonly FieldInfo GiDynActual = HarmonyLib.AccessTools.Field(typeof(DynamicLight), "actualIntensity");

        private IEnumerator GiB()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            _restore.Add(GiFree);
            Info($"gi-b: {Screen.width}x{Screen.height} {Screen.fullScreenMode}, colour space {QualitySettings.activeColorSpace}, reversed Z {SystemInfo.usesReversedZBuffer}, " +
                 $"{SystemInfo.graphicsDeviceType}, lodBias {QualitySettings.lodBias}, maximumLODLevel {QualitySettings.maximumLODLevel}, shadow distance {QualitySettings.shadowDistance}, " +
                 $"RGHalf {SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RGHalf)}, RFloat {SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RFloat)}, game {Application.version}");
            yield return Guard("gi-b P5 settle at the start", GiSettleAtStart(), 120f);
            LogEnvironment("gi-b");
            FreezeClock();
            yield return ClearWeather();
            yield return Guard("gi-b T14 motion vectors", GiMotionVectors(), 150f);
            yield return Guard("gi-b T8 top-down capture", GiTopDown(), 600f);
            yield return Guard("gi-b P16 hash inputs", GiHash(), 240f);
            yield return Guard("gi-b T11 box", GiBox(), 240f);
            yield return Guard("gi-b P5 settle after a teleport", GiSettleAfterMove(), 150f);
            yield return Guard("gi-b T11 street", GiStreet(), 240f);
            Skip("gi-b P18: each arcade map keeps a fixed time of day", "needs a scene change to each arcade map; not in this run");
            Unpin();
        }

        // ================================================================== shared helpers

        private void GiFree()
        {
            foreach (var cb in _giCbs) cb?.Release();
            _giCbs.Clear();
            foreach (var o in _giTrash)
            {
                if (!o) continue;
                if (o is RenderTexture rt) rt.Release();
                UnityEngine.Object.Destroy(o);
            }
            _giTrash.Clear();
            foreach (var s in UnityEngine.Object.FindObjectsOfType<GiSeen>(true)) if (s) UnityEngine.Object.Destroy(s);
            GiSeen.Target = null;
            _giProbe = null; _giCbG = null; _giCbL = null; _giFaceRt = null;
        }

        private RenderTexture GiRt(int w, int h, int depth, RenderTextureFormat fmt, string name)
        {
            var rt = new RenderTexture(w, h, depth, fmt, RenderTextureReadWrite.Linear)
            {
                name = "GO gi-b " + name, hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp,
            };
            rt.Create();
            _giTrash.Add(rt);
            return rt;
        }

        private static void GiClear(RenderTexture rt, Color c)
        {
            var was = RenderTexture.active;
            RenderTexture.active = rt;
            GL.Clear(true, true, c);
            RenderTexture.active = was;
        }

        private static IEnumerator GiRead(RenderTexture rt, TextureFormat fmt, Action<AsyncGPUReadbackRequest, bool> take)
        {
            var req = AsyncGPUReadback.Request(rt, 0, fmt);
            float t0 = Time.realtimeSinceStartup;
            while (!req.done && Time.realtimeSinceStartup - t0 < 10f) yield return null;
            take(req, req.done && !req.hasError);
        }

        private static IEnumerator GiReadF(RenderTexture rt, Action<float[]> done) =>
            GiRead(rt, TextureFormat.RFloat, (r, ok) => done(ok ? r.GetData<float>().ToArray() : null));

        private static IEnumerator GiRead32(RenderTexture rt, Action<Color32[]> done) =>
            GiRead(rt, TextureFormat.RGBA32, (r, ok) => done(ok ? r.GetData<Color32>().ToArray() : null));

        /// <summary>Many readbacks in flight at once; each result is taken the frame it lands (its data lives one frame).</summary>
        private static IEnumerator GiReadBatch(List<(RenderTexture Rt, TextureFormat Fmt, Action<AsyncGPUReadbackRequest, bool> Take)> jobs)
        {
            var reqs = jobs.Select(j => AsyncGPUReadback.Request(j.Rt, 0, j.Fmt)).ToArray();
            var got = new bool[reqs.Length];
            int left = reqs.Length;
            float t0 = Time.realtimeSinceStartup;
            while (left > 0)
            {
                for (int i = 0; i < reqs.Length; i++)
                {
                    if (got[i] || !reqs[i].done) continue;
                    got[i] = true; left--;
                    jobs[i].Take(reqs[i], !reqs[i].hasError);
                }
                if (left == 0) yield break;
                if (Time.realtimeSinceStartup - t0 > 10f)
                {
                    for (int i = 0; i < reqs.Length; i++) if (!got[i]) jobs[i].Take(reqs[i], false);
                    yield break;
                }
                yield return null;
            }
        }

        private static (RenderTexture, TextureFormat, Action<AsyncGPUReadbackRequest, bool>) GiJobC(RenderTexture rt, Action<Color[]> set) =>
            (rt, TextureFormat.RGBAFloat, (r, ok) => set(ok ? r.GetData<Color>().ToArray() : null));

        private static (RenderTexture, TextureFormat, Action<AsyncGPUReadbackRequest, bool>) GiJobF(RenderTexture rt, Action<float[]> set) =>
            (rt, TextureFormat.RFloat, (r, ok) => set(ok ? r.GetData<float>().ToArray() : null));

        private static (int N, float Median, float P90, float Mean) GiStats(IEnumerable<float> xs)
        {
            var a = xs.Where(v => !float.IsNaN(v) && !float.IsInfinity(v)).ToArray();
            if (a.Length == 0) return (0, float.NaN, float.NaN, float.NaN);
            Array.Sort(a);
            return (a.Length, a[a.Length / 2], a[Math.Min(a.Length - 1, a.Length * 9 / 10)], a.Average());
        }

        /// <summary>Eye depth from a raw depth-buffer value (D3D, [0,1], reversed or not).</summary>
        private static float GiEyeDepth(float d, float near, float far)
        {
            if (!SystemInfo.usesReversedZBuffer) d = 1f - d;
            return far / ((far / near - 1f) * d + 1f);
        }

        private static int GiMaskOf(params string[] names)
        {
            int m = 0;
            foreach (var n in names) { int l = LayerMask.NameToLayer(n); if (l >= 0) m |= 1 << l; }
            return m;
        }

        private static string GiLayers(int mask) =>
            string.Join(",", Enumerable.Range(0, 32).Where(i => (mask & (1 << i)) != 0).Select(i => LayerMask.LayerToName(i) is string s && s.Length > 0 ? s : i.ToString()));

        private static string GiPath(Transform t)
        {
            var parts = new List<string>();
            for (var x = t; x; x = x.parent) parts.Add(x.name);
            parts.Reverse();
            return string.Join("/", parts);
        }

        private static string GiShort(string s, int n = 90) => s == null ? "" : s.Length <= n ? s : "..." + s.Substring(s.Length - n);

        private static bool GiLoadDelay()
        {
            try { return UnitySingleton<GameInstance>.Instance.ShouldSceneUseLoadDelay(); } catch { return false; }
        }

        private static bool GiLoadingShown()
        {
            try { return UnitySingleton<UILoadingCanvas>.InstanceExists && UnitySingleton<UILoadingCanvas>.Instance.IsShowingLoading(); } catch { return false; }
        }

        // ---- the renderer classes, for P4's census and P16's records (a draft of world-representation.md 1.4's filter) ----

        private static readonly HashSet<string> GiStaticLayers = new HashSet<string> { "Terrain", "Building", "World", "WorldLarge", "Road", "MeshDisplacement", "Default", "DynamicObject" };

        /// <summary>What a renderer is by its components (the first match up its parents); layers are separate.</summary>
        private static string GiKind(Renderer r)
        {
            if (r is ParticleSystemRenderer || r is TrailRenderer || r is LineRenderer) return "effect";
            for (var t = r.transform; t; t = t.parent)
            {
                if (t.GetComponent<PlayerCharacter>()) return "character";
                if (t.GetComponent<PlayerVehicle>()) return "vehicle";
                if (t.GetComponent<DynamicObject>() || t.GetComponent<WorldDynamicObject>()) return "dynamic object";
                var body = t.GetComponent<Rigidbody>();
                if (body && !body.isKinematic) return "physics body";
                if (t.GetComponent<VanishComponent>()) return "vanish";
                if (t.GetComponent<PlayerVisibilityRenderer>()) return "player visibility";
            }
            if (r.gameObject.name.IndexOf("Cone", StringComparison.OrdinalIgnoreCase) >= 0) return "cone (light fake?)";
            if (r is SkinnedMeshRenderer) return "skinned";
            if (r is MeshRenderer) return "static mesh";
            return r.GetType().Name;
        }

        /// <summary>Null when the draft filter keeps the renderer, else why it's dropped.</summary>
        private static string GiDrop(Renderer r, out string kind)
        {
            kind = GiKind(r);
            string layer = LayerMask.LayerToName(r.gameObject.layer);
            if (!GiStaticLayers.Contains(layer)) return "layer " + (layer.Length > 0 ? layer : r.gameObject.layer.ToString());
            return kind == "static mesh" || kind == "skinned" ? null : kind;
        }

        // ================================================================== P5: settle time

        /// <summary>ProcessSceneChunkObjects still working (enabled, on an active object), by scene; and enabled ones on inactive
        /// objects, which never run and so never disable themselves.</summary>
        private static (int Pending, int Dormant, Dictionary<string, int> ByScene) GiPending()
        {
            var byScene = new Dictionary<string, int>();
            int pending = 0, dormant = 0;
            foreach (var p in UnityEngine.Object.FindObjectsOfType<ProcessSceneChunkObjects>(true))
            {
                if (!p || !p.enabled) continue;
                if (!p.gameObject.activeInHierarchy) { dormant++; continue; }
                pending++;
                string sc = p.gameObject.scene.name;
                byScene[sc] = byScene.TryGetValue(sc, out var n) ? n + 1 : 1;
            }
            return (pending, dormant, byScene);
        }

        private IEnumerator GiSettleAtStart()
        {
            float t0 = Time.realtimeSinceStartup;
            float since = _giWorldAt > 0f ? t0 - _giWorldAt : -1f;
            var first = GiPending();
            var wm = UnityEngine.Object.FindObjectOfType<WorldManager>();
            var tm = UnityEngine.Object.FindObjectOfType<WobblyTerrainManager>();
            int all = UnityEngine.Object.FindObjectsOfType<ProcessSceneChunkObjects>(true).Length;
            Info($"gi-b P5 start: the mode starts {(since >= 0f ? $"{since:0.0} s after ModWorld.Loaded" : "(ModWorld.Loaded not seen)")}; ProcessSceneChunkObjects {all} loaded, " +
                 $"{first.Pending} still working ({string.Join(", ", first.ByScene.OrderByDescending(kv => kv.Value).Take(12).Select(kv => $"{kv.Key} {kv.Value}"))}), " +
                 $"{first.Dormant} enabled on inactive objects (never run); extras loaded {(wm ? wm.HasLoadedExtraScenes_ActuallyLoaded().ToString() : "no WorldManager")}, " +
                 $"terrain finished {(tm ? tm.HasFinishedLoadingTerrain().ToString() : "no terrain manager")}, loading screen {GiLoadingShown()}, load delay {GiLoadDelay()}");
            float done = first.Pending == 0 ? 0f : -1f;
            while (done < 0f && Time.realtimeSinceStartup - t0 < 90f)
            {
                yield return Wait(0.1f);
                if (GiPending().Pending == 0) done = Time.realtimeSinceStartup - t0;
            }
            string when = done < 0f ? "still working after 90 s" :
                $"{done:0.0} s after the mode's start{(since >= 0f ? $", {since + done:0.0} s after ModWorld.Loaded" : "")}";
            Info($"gi-b P5 start: every active ProcessSceneChunkObjects disabled: {when}");
            Check("gi-b P5 (start): every active ProcessSceneChunkObjects is disabled within 90 s of the mode's start", done >= 0f, when);
        }

        private IEnumerator GiSettleAfterMove()
        {
            var wm = UnityEngine.Object.FindObjectOfType<WorldManager>();
            var tm = UnityEngine.Object.FindObjectOfType<WobblyTerrainManager>();
            if (!wm) { Skip("gi-b P5 (teleport)", "no WorldManager here"); yield break; }
            var target = IslandSpots[2];   // the city, about 600 m from the village: every chunk in its load box is new
            float t0 = Time.realtimeSinceStartup;
            var loads = new List<(Vector2Int Chunk, string Scene, float At, bool Delay)>();
            Action<Vector2Int> onLoad = c =>
            {
                var sc = wm.GetSceneByChunk(c);
                loads.Add((c, sc.IsValid() ? sc.name : null, Time.realtimeSinceStartup - t0, GiLoadDelay()));
            };
            var last = new Dictionary<string, float>();   // scene -> the last time it had a working ProcessSceneChunkObjects
            var counts = new Dictionary<string, int>();
            float terrainBusy = -1f, terrainDone = -1f;
            bool polling = true;
            IEnumerator Poll()
            {
                while (polling)
                {
                    float now = Time.realtimeSinceStartup - t0;
                    foreach (var kv in GiPending().ByScene)
                    {
                        last[kv.Key] = now;
                        if (!counts.TryGetValue(kv.Key, out var c) || kv.Value > c) counts[kv.Key] = kv.Value;
                    }
                    if (tm)
                    {
                        bool fin = tm.HasFinishedLoadingTerrain();
                        if (!fin && terrainBusy < 0f) terrainBusy = now;
                        if (fin && terrainBusy >= 0f && terrainDone < 0f) terrainDone = now;
                    }
                    yield return new WaitForSecondsRealtime(0.1f);
                }
            }
            wm.onSceneChunkLoaded += onLoad;
            var poller = StartCoroutine(Poll());
            float moved = -1f, quiet = -1f;
            try
            {
                yield return MoveTo(target.Stand);
                moved = Time.realtimeSinceStartup - t0;
                // Until nothing has worked for 3 s (no more chunks arriving), or 75 s.
                float quietSince = -1f;
                while (Time.realtimeSinceStartup - t0 < 75f)
                {
                    bool none = GiPending().Pending == 0;
                    if (!none) quietSince = -1f;
                    else if (quietSince < 0f) quietSince = Time.realtimeSinceStartup;
                    if (quietSince > 0f && Time.realtimeSinceStartup - quietSince > 3f) { quiet = quietSince - t0; break; }
                    yield return Wait(0.1f);
                }
            }
            finally
            {
                polling = false;
                if (poller != null) StopCoroutine(poller);
                if (wm) wm.onSceneChunkLoaded -= onLoad;
            }
            float settledAll = last.Count > 0 ? last.Values.Max() + 0.1f : 0f;
            var per = loads.Select(l =>
            {
                float s = l.Scene != null && last.TryGetValue(l.Scene, out var v) ? v + 0.1f : l.At;
                int n = l.Scene != null && counts.TryGetValue(l.Scene, out var c) ? c : 0;
                return (l.Chunk, l.Scene, l.At, l.Delay, Settled: s, Workers: n);
            }).OrderBy(x => x.At).ToList();
            var slow = per.OrderByDescending(x => x.Settled - x.At).FirstOrDefault();
            Info($"gi-b P5 teleport to {target.Name}: MoveTo returned at +{moved:0.0} s; {per.Count} chunk scenes loaded" +
                 (per.Count > 0 ? $" (first +{per.First().At:0.0} s, last +{per.Last().At:0.0} s; the game's load delay was on for {per.Count(x => x.Delay)} of them)" : "") +
                 $"; every ProcessSceneChunkObjects disabled by +{settledAll:0.0} s (quiet from +{quiet:0.0} s)" +
                 (per.Count > 0 ? $"; slowest chunk {slow.Chunk} {slow.Settled - slow.At:0.0} s from load to settled" : "") +
                 $"; terrain busy from +{terrainBusy:0.0} s, finished +{terrainDone:0.0} s");
            Info("gi-b P5 teleport per chunk (load -> settled, max working ProcessSceneChunkObjects): " +
                 string.Join("; ", per.Select(x => $"{x.Chunk.x},{x.Chunk.y} +{x.At:0.0} -> +{x.Settled:0.0}{(x.Workers > 0 ? $" ({x.Workers})" : "")}{(x.Delay ? " delay" : "")}")));
            Check("gi-b P5 (teleport): after a move to a fresh area, every chunk's ProcessSceneChunkObjects is disabled within 75 s", quiet >= 0f,
                  $"{per.Count} chunks, settled by +{settledAll:0.0} s, MoveTo +{moved:0.0} s");
        }

        // ================================================================== T14: motion vectors

        private IEnumerator GiMotionVectors()
        {
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            var s = IslandSpots[1];   // the village street: walls and the road a few metres away
            yield return MoveTo(s.Stand);
            yield return Pin(s.Eye, s.Look);
            yield return Wait(2f);
            var cam = Cam1();
            if (!cam || _focusGo == null) { Check("gi-b T14: player 1's camera, pinned", false); yield break; }
            if (!SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RGHalf)) { Skip("gi-b T14", "RGHalf render textures unsupported"); yield break; }
            var mode0 = cam.depthTextureMode;
            float ts0 = Time.timeScale;
            var events = new[] { CameraEvent.BeforeImageEffectsOpaque, CameraEvent.BeforeImageEffects };
            const int w = 640, h = 360;   // the copy is downsampled (bilinear); the statistics are medians over the frame
            var rts = events.Select(e => GiRt(w, h, 0, RenderTextureFormat.RGHalf, "motion " + e)).ToArray();
            var cbs = new CommandBuffer[events.Length];
            bool undone = false;
            void Undo()
            {
                if (undone) return;
                undone = true;
                for (int i = 0; i < events.Length; i++) if (cam && cbs[i] != null) cam.RemoveCommandBuffer(events[i], cbs[i]);
                foreach (var cb in cbs) cb?.Release();
                if (cam) cam.depthTextureMode = mode0;
                Time.timeScale = ts0;
            }
            _restore.Add(Undo);
            try
            {
                cam.depthTextureMode = mode0 | DepthTextureMode.MotionVectors;
                Time.timeScale = 0f;   // cars and characters stand still: only the camera moves
                for (int i = 0; i < events.Length; i++)
                {
                    cbs[i] = new CommandBuffer { name = "GO gi-b motion vectors " + events[i] };
                    cbs[i].Blit(BuiltinRenderTextureType.MotionVectors, rts[i]);
                    cam.AddCommandBuffer(events[i], cbs[i]);
                }
                var ctaa = cam.GetComponent("CTAA_PC") as Behaviour;
                var ppl = cam.GetComponent<UnityEngine.Rendering.PostProcessing.PostProcessLayer>();
                Info($"gi-b T14: camera '{cam.name}' depthTextureMode {mode0} -> {cam.depthTextureMode}, path {cam.actualRenderingPath}, {cam.pixelWidth}x{cam.pixelHeight}, " +
                     $"CTAA {(ctaa ? ctaa.enabled.ToString() : "none")}, PP antialiasing {(ppl ? ppl.antialiasingMode.ToString() : "no layer")}");
                foreach (var rt in rts) GiClear(rt, GiSentinel);
                yield return Frames(10);
                float[][] still = null;
                yield return GiReadMotion(rts, cam, null, r => still = r);
                var right = _focusGo.transform.right;
                var basePos = _focusGo.transform.position;
                for (int i = 0; i < 12; i++) { _focusGo.transform.position += right * 0.05f; yield return null; }
                float[][] moving = null;
                // The readback is asked for at the end of a frame in which the eye moved again.
                yield return GiReadMotion(rts, cam, () => _focusGo.transform.position += right * 0.05f, r => moving = r);
                _focusGo.transform.position = basePos;
                bool any = false;
                var detail = new StringBuilder();
                for (int i = 0; i < events.Length; i++)
                {
                    var a = still?[i]; var b = moving?[i];
                    int lost = a == null ? -1 : a.Count(float.IsNaN);
                    var sa = a == null ? default : GiStats(a);
                    var sb = b == null ? default : GiStats(b);
                    bool ok = a != null && b != null && sa.N > a.Length / 2 && sb.N > b.Length / 2 && sb.Median >= 0.3f && sa.Median <= 0.05f;
                    any |= ok;
                    string line = a == null || b == null ? $"{events[i]}: no readback" :
                        $"{events[i]}: still median {sa.Median:0.###} px (p90 {sa.P90:0.###}, mean {sa.Mean:0.###}), moving 5 cm a frame median {sb.Median:0.###} px (p90 {sb.P90:0.###}, mean {sb.Mean:0.###}); " +
                        $"texels never written {lost} of {a.Length}{(ok ? "" : " (fails)")}";
                    Info("gi-b T14: " + line);
                    detail.Append(line).Append("; ");
                }
                Check("gi-b T14: motion vectors copied by a command buffer read non-zero for a moving camera (median >= 0.3 px) and near zero for a still one (median <= 0.05 px), at one event or more",
                      any, detail.ToString());
            }
            finally { Undo(); Unpin(); }
        }

        /// <summary>Each copy's per-texel motion in screen pixels (NaN where the copy never wrote).</summary>
        private IEnumerator GiReadMotion(RenderTexture[] rts, Camera cam, Action thisFrame, Action<float[][]> done)
        {
            thisFrame?.Invoke();
            yield return new WaitForEndOfFrame();
            float pw = cam ? cam.pixelWidth : 1f, ph = cam ? cam.pixelHeight : 1f;
            var res = new float[rts.Length][];
            var jobs = new List<(RenderTexture Rt, TextureFormat Fmt, Action<AsyncGPUReadbackRequest, bool> Take)>();
            for (int i = 0; i < rts.Length; i++)
            {
                int k = i;
                jobs.Add((rts[i], TextureFormat.RGHalf, (r, ok) =>
                {
                    if (!ok) return;
                    var d = r.GetData<ushort>();
                    var m = new float[d.Length / 2];
                    for (int j = 0; j < m.Length; j++)
                    {
                        float x = Mathf.HalfToFloat(d[2 * j]), y = Mathf.HalfToFloat(d[2 * j + 1]);
                        m[j] = x < -6f ? float.NaN : Mathf.Sqrt(x * pw * x * pw + y * ph * y * ph);
                    }
                    res[k] = m;
                }));
            }
            yield return GiReadBatch(jobs);
            done(res);
        }

        // ================================================================== T8: the top-down capture

        private sealed class GiTileResult
        {
            public string Name;
            public float[] FwdMs = new float[3], HeightMs = new float[3];
            public float DefMs, Coverage = -1f, Land = -1f, LodChanged = -1f;
            public int[] Visible = new int[3], MatchBias = new int[3], MatchPlain = new int[3];
            public int Eligible, Full, GroupsOff, Candidates, Drawn, Building, TerrainLayer, Terrains;
            public string DefPath;
            public float DefGeometry = -1f, DefRt0Lost = -1f, DefDepthLost = -1f, HeightDiff = float.NaN, HeightDiffFlipped = float.NaN, HeightDiffP90 = float.NaN, AlbedoDiff = float.NaN;
        }

        private Shader GiHeightShader()
        {
            var sky = ModField("_sky");
            return sky?.GetType().GetProperty("PrecipHeightShader")?.GetValue(sky) as Shader;
        }

        /// <summary>One render of a top-down camera at a lodBias, shadows and fog off; with neutral light for the albedo (flat white
        /// ambient, sun and moon off, no pixel lights, no reflections); everything put back before returning. CPU ms of the render.</summary>
        private static float GiRenderTop(Camera c, float bias, bool neutral, Shader replace)
        {
            var mode = RenderSettings.ambientMode;
            var amb = RenderSettings.ambientLight;
            var probe = RenderSettings.ambientProbe;
            bool fog = RenderSettings.fog;
            float refl = RenderSettings.reflectionIntensity, lb = QualitySettings.lodBias, sd = QualitySettings.shadowDistance;
            int plc = QualitySettings.pixelLightCount;
            var lights = new List<Light>();
            var was = new List<bool>();
            foreach (var l in new[] { ModTime.Sun, ModTime.Moon, RenderSettings.sun })
                if (l && !lights.Contains(l)) { lights.Add(l); was.Add(l.enabled); }
            var sw = new Stopwatch();
            try
            {
                QualitySettings.lodBias = bias;
                QualitySettings.shadowDistance = 0f;
                RenderSettings.fog = false;
                if (neutral)
                {
                    RenderSettings.ambientMode = AmbientMode.Flat;
                    RenderSettings.ambientLight = Color.white;
                    RenderSettings.reflectionIntensity = 0f;
                    QualitySettings.pixelLightCount = 0;
                    foreach (var l in lights) l.enabled = false;
                }
                sw.Start();
                if (replace) c.RenderWithShader(replace, "RenderType");
                else c.Render();
                sw.Stop();
            }
            finally
            {
                QualitySettings.lodBias = lb;
                QualitySettings.shadowDistance = sd;
                RenderSettings.fog = fog;
                if (neutral)
                {
                    for (int i = 0; i < lights.Count; i++) if (lights[i]) lights[i].enabled = was[i];
                    QualitySettings.pixelLightCount = plc;
                    RenderSettings.reflectionIntensity = refl;
                    RenderSettings.ambientMode = mode;
                    RenderSettings.ambientLight = amb;
                    RenderSettings.ambientProbe = probe;
                }
            }
            return (float)sw.Elapsed.TotalMilliseconds;
        }

        private IEnumerator GiTopDown()
        {
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            yield return MoveTo(IslandSpots[0].Stand);   // the village: its chunks loaded, the terrain near it at LOD 0
            yield return WaitFor(() => GiPending().Pending == 0, 30f);
            yield return Wait(2f);
            var cam1 = Cam1();
            if (!cam1) { Check("gi-b T8: player 1's camera", false); yield break; }
            int mask = cam1.cullingMask;
            var hs = GiHeightShader();
            var combined = new HashSet<Renderer>();
            var originals = new HashSet<Renderer>();
            foreach (var hc in UnityEngine.Object.FindObjectsOfType<WobblyHLODController>())
            {
                if (GiHlodCombined?.GetValue(hc) is MeshRenderer[] c) foreach (var r in c) if (r) combined.Add(r);
                if (GiHlodOriginal?.GetValue(hc) is MeshRenderer[] o) foreach (var r in o) if (r) originals.Add(r);
            }
            Info($"gi-b T8: the gameplay mask {GiLayers(mask)}; the mod's PrecipHeight shader {(hs ? "found" : "missing (no height maps)")}; " +
                 $"HLOD combined renderers {combined.Count} ({combined.Count(r => r.enabled)} showing), originals {originals.Count} ({originals.Count(r => r.enabled)} showing)");

            var go = new GameObject("GO gi-b top-down ortho") { hideFlags = HideFlags.HideAndDontSave };
            _giTrash.Add(go);
            var oc = go.AddComponent<Camera>();
            oc.enabled = false;
            oc.orthographic = true;
            oc.orthographicSize = 0.5f * GiTileSize;
            oc.aspect = 1f;
            oc.renderingPath = RenderingPath.Forward;
            oc.allowHDR = false;
            oc.allowMSAA = false;
            oc.useOcclusionCulling = false;
            oc.depthTextureMode = DepthTextureMode.None;
            oc.nearClipPlane = 1f;
            oc.farClipPlane = 1100f;
            oc.clearFlags = CameraClearFlags.SolidColor;
            oc.backgroundColor = Color.clear;
            oc.cullingMask = mask;

            var go2 = new GameObject("GO gi-b top-down near-ortho deferred") { hideFlags = HideFlags.HideAndDontSave };
            _giTrash.Add(go2);
            var dc = go2.AddComponent<Camera>();
            dc.enabled = false;
            dc.orthographic = false;
            dc.fieldOfView = 2f * Mathf.Atan(0.5f * GiTileSize / GiFarY) * Mathf.Rad2Deg;
            dc.aspect = 1f;
            dc.renderingPath = RenderingPath.DeferredShading;
            dc.allowHDR = true;
            dc.allowMSAA = false;
            dc.useOcclusionCulling = false;
            dc.nearClipPlane = GiFarY - 700f;
            dc.farClipPlane = GiFarY + 200f;
            dc.clearFlags = CameraClearFlags.SolidColor;
            dc.backgroundColor = Color.clear;
            dc.cullingMask = mask;

            var albedo = GiRt(GiRes, GiRes, 24, RenderTextureFormat.ARGB32, "albedo");
            var height = hs ? GiRt(GiRes, GiRes, 24, RenderTextureFormat.RFloat, "height") : null;
            var dTarget = GiRt(GiRes, GiRes, 24, RenderTextureFormat.ARGBHalf, "deferred target");
            var d0 = GiRt(GiRes, GiRes, 0, RenderTextureFormat.ARGB32, "deferred RT0");
            var d2 = GiRt(GiRes, GiRes, 0, RenderTextureFormat.ARGB32, "deferred RT2");
            var dz = GiRt(GiRes, GiRes, 0, RenderTextureFormat.RFloat, "deferred depth");
            dc.targetTexture = dTarget;
            var dcb = new CommandBuffer { name = "GO gi-b top-down G-buffer copies" };
            _giCbs.Add(dcb);
            dcb.Blit(BuiltinRenderTextureType.GBuffer0, d0);
            dcb.Blit(BuiltinRenderTextureType.GBuffer2, d2);
            dcb.Blit(BuiltinRenderTextureType.ResolvedDepth, dz);
            dc.AddCommandBuffer(CameraEvent.AfterGBuffer, dcb);

            var results = new List<GiTileResult>();
            foreach (var t in GiTiles)
            {
                GiTileResult r = null;
                yield return Guard($"gi-b T8 tile {t.Name}", GiOneTile(t, oc, dc, albedo, height, d0, d2, dz, mask, hs, combined, originals, x => r = x), 140f);
                if (r != null) results.Add(r);
                yield return null;
            }

            var v = results.FirstOrDefault(r => r.Name == "village");
            Check("gi-b T8/P1: every tile renders top-down (forward and the height pass), CPU ms logged, and the village's height map covers 99% of its texels",
                  results.Count == GiTiles.Length && v != null && (!hs || v.Coverage >= 0.99f),
                  string.Join("; ", results.Select(r => $"{r.Name}: forward {r.FwdMs[1]:0.0} ms, height {r.HeightMs[1]:0.0} ms, deferred {r.DefMs:0.0} ms, coverage {r.Coverage:P1}, land {r.Land:P1}")));
            Check("gi-b T8/P1: the village tile draws buildings (Building layer) and terrain-layer meshes",
                  v != null && v.Building > 0 && v.TerrainLayer > 0, v == null ? "no village tile" : $"Building {v.Building}, Terrain layer {v.TerrainLayer}, Terrain components over it {v.Terrains}");
            var lodTiles = results.Where(r => r.Eligible >= 10).ToList();
            var fitTiles = results.Where(r => r.Full >= 10).ToList();
            Check("gi-b T8/P2: LODGroups drawn by the ortho camera never fall as lodBias rises (1, 4, 8), on every tile with 10 groups or more",
                  lodTiles.Count > 0 && lodTiles.All(r => r.Visible[0] <= r.Visible[1] && r.Visible[1] <= r.Visible[2] && r.Visible[2] > 0),
                  string.Join("; ", results.Select(r => $"{r.Name}: {r.Visible[0]}/{r.Visible[1]}/{r.Visible[2]} of {r.Eligible} (off {r.GroupsOff})")));
            bool biasFits = fitTiles.Count > 0 && fitTiles.All(r => Enumerable.Range(0, 3).All(k => r.MatchBias[k] >= 0.9f * r.Full));
            bool plainFits = fitTiles.Count > 0 && fitTiles.All(r => Enumerable.Range(0, 3).All(k => r.MatchPlain[k] >= 0.9f * r.Full));
            Check("gi-b T8/P2: one ortho LOD formula predicts the drawn LOD for 90% of the groups (every level drawable) at every bias: relative height = size / (2 x orthographicSize), times lodBias or not",
                  biasFits || plainFits,
                  $"with lodBias {(biasFits ? "fits" : "doesn't")}, without {(plainFits ? "fits" : "doesn't")}; " +
                  string.Join("; ", fitTiles.Select(r => $"{r.Name} with {string.Join("/", r.MatchBias)} without {string.Join("/", r.MatchPlain)} of {r.Full}")));
            Check("gi-b T8/P4: the village tile's render was censused (over 100 renderers drawn; the lists are in the log)", v != null && v.Drawn > 100,
                  v == null ? "no village tile" : $"{v.Drawn} drawn of {v.Candidates} candidates");
            Check("gi-b T8/P3: a near-ortho perspective camera 50 km up renders deferred, its AfterGBuffer copies hold the village tile (RT0 and depth written, geometry on half the texels), " +
                  "and its depth gives the height map's heights the same way up (median within 1 m)",
                  v != null && v.DefPath == "DeferredShading" && v.DefRt0Lost < 0.01f && v.DefDepthLost < 0.01f && v.DefGeometry >= 0.5f && v.HeightDiff <= 1f,
                  string.Join("; ", results.Select(r => $"{r.Name}: path {r.DefPath}, RT0 unwritten {r.DefRt0Lost:P1}, depth unwritten {r.DefDepthLost:P1}, geometry {r.DefGeometry:P1}, " +
                                                        $"height against the map: median {r.HeightDiff:0.00} m (p90 {r.HeightDiffP90:0.00}), upside down {r.HeightDiffFlipped:0.00} m; forward albedo against RT0 {r.AlbedoDiff:0.000}")));
        }

        private IEnumerator GiOneTile((string Name, int Ix, int Iz) t, Camera oc, Camera dc, RenderTexture albedo, RenderTexture height, RenderTexture d0, RenderTexture d2,
                                      RenderTexture dz, int mask, Shader hs, HashSet<Renderer> combined, HashSet<Renderer> originals, Action<GiTileResult> done)
        {
            var res = new GiTileResult { Name = t.Name };
            float x0 = GiGridOrigin + t.Ix * GiTileSize, z0 = GiGridOrigin + t.Iz * GiTileSize;
            float cx = x0 + 0.5f * GiTileSize, cz = z0 + 0.5f * GiTileSize;
            var rect = new Rect(x0, z0, GiTileSize, GiTileSize);
            oc.transform.SetPositionAndRotation(new Vector3(cx, 1000f, cz), Quaternion.Euler(90f, 0f, 0f));
            dc.transform.SetPositionAndRotation(new Vector3(cx, GiFarY, cz), Quaternion.Euler(90f, 0f, 0f));
            res.Terrains = Terrain.activeTerrains.Count(tr => tr && tr.terrainData && new Rect(tr.GetPosition().x, tr.GetPosition().z, tr.terrainData.size.x, tr.terrainData.size.z).Overlaps(rect));

            // The census: every renderer that could be drawn here carries a GiSeen for this tile's renders.
            var cands = new List<Renderer>();
            foreach (var r in UnityEngine.Object.FindObjectsOfType<Renderer>())
            {
                if (!r || !r.enabled || (mask & (1 << r.gameObject.layer)) == 0) continue;
                var b = r.bounds;
                if (b.max.x < rect.xMin || b.min.x > rect.xMax || b.max.z < rect.yMin || b.min.z > rect.yMax) continue;
                cands.Add(r);
            }
            res.Candidates = cands.Count;
            var probe = new Dictionary<Renderer, GiSeen>();
            var added = new List<GiSeen>();
            var biases = new[] { 1f, 4f, 8f };
            var seen = new HashSet<Renderer>[3];
            var heights = new float[3][];
            Color32[] fwd = null, g0 = null, g2 = null;
            float[] gz = null;
            try
            {
                foreach (var r in cands)
                {
                    var s = r.GetComponent<GiSeen>();
                    if (!s) { s = r.gameObject.AddComponent<GiSeen>(); added.Add(s); }
                    probe[r] = s;
                }
                GiSeen.Target = oc;
                for (int k = 0; k < 3; k++)
                {
                    int stamp = ++GiSeen.Stamp;
                    oc.targetTexture = albedo;
                    res.FwdMs[k] = GiRenderTop(oc, biases[k], true, null);
                    oc.targetTexture = null;
                    seen[k] = new HashSet<Renderer>(probe.Where(kv => kv.Value && kv.Value.Seen == stamp).Select(kv => kv.Key));
                    if (k == 1) yield return GiRead32(albedo, a => fwd = a);
                    yield return null;
                    if (hs && height)
                    {
                        oc.targetTexture = height;
                        res.HeightMs[k] = GiRenderTop(oc, biases[k], false, hs);
                        oc.targetTexture = null;
                        float[] hk = null;
                        yield return GiReadF(height, a => hk = a);
                        heights[k] = hk;
                        yield return null;
                    }
                }
            }
            finally
            {
                GiSeen.Target = null;
                foreach (var s in added) if (s) UnityEngine.Object.Destroy(s);
            }
            // The deferred near-ortho capture at Ultra's lodBias 4: RT0 and RT2 cleared to magenta, depth to the sentinel, first.
            GiClear(d0, Color.magenta); GiClear(d2, Color.magenta); GiClear(dz, GiSentinel);
            res.DefMs = GiRenderTop(dc, 4f, false, null);
            res.DefPath = dc.actualRenderingPath.ToString();
            yield return GiReadBatch(new List<(RenderTexture Rt, TextureFormat Fmt, Action<AsyncGPUReadbackRequest, bool> Take)>
            {
                (d0, TextureFormat.RGBA32, (r, ok) => g0 = ok ? r.GetData<Color32>().ToArray() : null),
                (d2, TextureFormat.RGBA32, (r, ok) => g2 = ok ? r.GetData<Color32>().ToArray() : null),
                GiJobF(dz, a => gz = a),
            });

            int n = GiRes, nn = n * n;
            float H(float[] a, int i) => a == null || a[i] < 1f ? float.NaN : a[i] - 20000f;   // the map stores height + 20000, 0 = nothing
            // P1: coverage and land.
            var h4 = heights[1];
            if (h4 != null)
            {
                int cov = 0, land = 0;
                for (int i = 0; i < nn; i++) { float hv = H(h4, i); if (float.IsNaN(hv)) continue; cov++; if (hv > 1f) land++; }
                res.Coverage = cov / (float)nn; res.Land = land / (float)nn;
            }
            // P2: the height map at lodBias 1 against 8.
            if (heights[0] != null && heights[2] != null)
            {
                int ch = 0;
                for (int i = 0; i < nn; i++)
                {
                    float a = H(heights[0], i), b = H(heights[2], i);
                    if (float.IsNaN(a) != float.IsNaN(b) || (!float.IsNaN(a) && Mathf.Abs(a - b) > 0.5f)) ch++;
                }
                res.LodChanged = ch / (float)nn;
            }
            // P2: LODGroups whose reference point is inside the tile (10 m in from its edges).
            var inner = new Rect(rect.x + 10f, rect.y + 10f, rect.width - 20f, rect.height - 20f);
            int maxLod = QualitySettings.maximumLODLevel;
            var hist = new int[3, 6];   // observed LOD index + 1 (0 = none drawn), capped at 5
            var misses = new List<string>();
            foreach (var g in UnityEngine.Object.FindObjectsOfType<LODGroup>())
            {
                if (!g) continue;
                var rp = g.transform.TransformPoint(g.localReferencePoint);
                if (!inner.Contains(new Vector2(rp.x, rp.z))) continue;
                if (!g.enabled) { res.GroupsOff++; continue; }
                var lods = g.GetLODs();
                if (!lods.Any(l => l.renderers != null && l.renderers.Any(r => r && probe.ContainsKey(r)))) continue;
                res.Eligible++;
                // The formula is judged only on groups whose every LOD level has a drawable renderer here (an inactive or
                // disabled LOD member would show up as the next level down, not as a formula miss).
                bool full = lods.All(l => l.renderers != null && l.renderers.Any(r => r && probe.ContainsKey(r)));
                if (full) res.Full++;
                var sc = g.transform.lossyScale;
                float size = g.size * Mathf.Max(Mathf.Abs(sc.x), Mathf.Abs(sc.y), Mathf.Abs(sc.z));
                for (int k = 0; k < 3; k++)
                {
                    int obs = -1;
                    for (int i = 0; i < lods.Length && obs < 0; i++)
                        if (lods[i].renderers != null && lods[i].renderers.Any(r => r && seen[k].Contains(r))) obs = i;
                    if (obs >= 0) res.Visible[k]++;
                    hist[k, Mathf.Min(obs + 1, 5)]++;
                    float rel = size / (2f * oc.orthographicSize);
                    int pa = GiPredictLod(lods, rel * biases[k], maxLod), pb = GiPredictLod(lods, rel, maxLod);
                    if (!full) continue;
                    if (pa == obs) res.MatchBias[k]++;
                    if (pb == obs) res.MatchPlain[k]++;
                    if (pa != obs && pb != obs && misses.Count < 6)
                        misses.Add($"'{g.name}' size {size:0.0} m bias {biases[k]} rel {rel:0.000} cuts {string.Join("/", lods.Select(l => l.screenRelativeTransitionHeight.ToString("0.###")))} drawn LOD {obs}, predicted {pa} (with bias) {pb} (without)");
                }
            }
            string Hist(int k) => $"none {hist[k, 0]}, LOD0 {hist[k, 1]}, LOD1 {hist[k, 2]}, LOD2 {hist[k, 3]}, LOD3 {hist[k, 4]}, more {hist[k, 5]}";

            // P3: the deferred capture against the forward maps.
            int nGeo = 0, lost0 = 0, lostZ = 0;
            float[] dh = new float[nn];
            for (int i = 0; i < nn; i++)
            {
                dh[i] = float.NaN;
                if (g0 != null && g0[i].r == 255 && g0[i].g == 0 && g0[i].b == 255) lost0++;
                if (gz == null) continue;
                float raw = gz[i];
                if (raw <= -6f) { lostZ++; continue; }
                float z = GiEyeDepth(raw, dc.nearClipPlane, dc.farClipPlane);
                if (z >= dc.farClipPlane - 1f) continue;
                dh[i] = GiFarY - z;
                nGeo++;
            }
            res.DefGeometry = gz == null ? -1f : nGeo / (float)nn;
            res.DefRt0Lost = g0 == null ? 1f : lost0 / (float)nn;
            res.DefDepthLost = gz == null ? 1f : lostZ / (float)nn;
            if (h4 != null && gz != null)
            {
                var direct = new List<float>(); var flipped = new List<float>();
                double ad = 0; int an = 0;
                for (int y = 0; y < n; y += 2)
                    for (int x = 0; x < n; x += 2)
                    {
                        int i = y * n + x, j = (n - 1 - y) * n + x;
                        float hm = H(h4, i);
                        if (float.IsNaN(hm)) continue;
                        if (!float.IsNaN(dh[i])) direct.Add(Mathf.Abs(dh[i] - hm));
                        if (!float.IsNaN(dh[j])) flipped.Add(Mathf.Abs(dh[j] - hm));
                        if (!float.IsNaN(dh[i]) && fwd != null && g0 != null)
                        {
                            ad += (Mathf.Abs(fwd[i].r - g0[i].r) + Mathf.Abs(fwd[i].g - g0[i].g) + Mathf.Abs(fwd[i].b - g0[i].b)) / (3.0 * 255.0);
                            an++;
                        }
                    }
                var sd = GiStats(direct);
                res.HeightDiff = sd.Median; res.HeightDiffP90 = sd.P90;
                res.HeightDiffFlipped = GiStats(flipped).Median;
                res.AlbedoDiff = an > 0 ? (float)(ad / an) : float.NaN;
            }

            // P4: what the lodBias 4 render drew, by layer and kind; the lists the filter needs.
            var drawn = seen[1] ?? new HashSet<Renderer>();
            res.Drawn = drawn.Count;
            var cls = drawn.Where(r => r).Select(r => (R: r, Layer: LayerMask.LayerToName(r.gameObject.layer), Kind: GiKind(r))).ToList();
            res.Building = cls.Count(c => c.Layer == "Building");
            res.TerrainLayer = cls.Count(c => c.Layer == "Terrain");
            string Tally(IEnumerable<string> keys, int take = 20) =>
                string.Join(", ", keys.GroupBy(k => k).OrderByDescending(g => g.Count()).Take(take).Select(g => $"{(string.IsNullOrEmpty(g.Key) ? "?" : g.Key)} {g.Count()}"));
            string Listing(IEnumerable<(Renderer R, string Layer, string Kind)> xs, int take = 10)
            {
                var l = xs.ToList();
                return $"{l.Count}" + (l.Count == 0 ? "" : ": " + string.Join("; ", l.Take(take).Select(c =>
                {
                    var p = c.R.bounds.center;
                    return $"'{GiShort(GiPath(c.R.transform), 70)}' ({c.Layer}, {c.Kind}, {c.R.gameObject.scene.name}, at {p.x:0},{p.y:0},{p.z:0})";
                })));
            }
            var vehLayers = new HashSet<string> { "Vehicle", "Wheel" };
            var chrLayers = new HashSet<string> { "Ragdoll", "OnlyRagdoll", "Player1", "Player2", "Player3", "Player4" };
            Info($"gi-b T8 {t.Name} ({x0:0},{z0:0} to {x0 + GiTileSize:0},{z0 + GiTileSize:0}): CPU ms forward at lodBias 1/4/8 {string.Join("/", res.FwdMs.Select(m => m.ToString("0.0")))}, " +
                 $"height {string.Join("/", res.HeightMs.Select(m => m.ToString("0.0")))}, deferred near-ortho {res.DefMs:0.0} ({res.DefPath}); height map coverage {res.Coverage:P1}, land (above 1 m) {res.Land:P1}; " +
                 $"Terrain components over it {res.Terrains}; texels changed between lodBias 1 and 8 (over 0.5 m) {res.LodChanged:P2}");
            Info($"gi-b T8 {t.Name} P2: {res.Eligible} LODGroups inside ({res.Full} with every level drawable; {res.GroupsOff} disabled, HLOD combined showing); drawn LOD at lodBias 1: {Hist(0)}; 4: {Hist(1)}; 8: {Hist(2)}; " +
                 $"of the {res.Full}, the formula with lodBias predicts {string.Join("/", res.MatchBias)}, without {string.Join("/", res.MatchPlain)}" + (misses.Count > 0 ? $"; neither: {string.Join("; ", misses)}" : ""));
            Info($"gi-b T8 {t.Name} P3: deferred path {res.DefPath}, geometry {res.DefGeometry:P1}, RT0 unwritten {res.DefRt0Lost:P2}, depth unwritten {res.DefDepthLost:P2}; height from its depth against the map: " +
                 $"median {res.HeightDiff:0.00} m, p90 {res.HeightDiffP90:0.00} m, read upside down {res.HeightDiffFlipped:0.00} m; mean |forward neutral albedo - RT0| {res.AlbedoDiff:0.000}");
            Info($"gi-b T8 {t.Name} P4: drawn {drawn.Count} of {cands.Count} candidates; by layer: {Tally(cls.Select(c => c.Layer))}; by kind: {Tally(cls.Select(c => c.Kind))}; " +
                 $"HLOD combined {cls.Count(c => combined.Contains(c.R))}, HLOD originals {cls.Count(c => originals.Contains(c.R))}");
            Info($"gi-b T8 {t.Name} P4 vehicles (component or layer) {Listing(cls.Where(c => c.Kind == "vehicle" || vehLayers.Contains(c.Layer)))}");
            Info($"gi-b T8 {t.Name} P4 characters (component or layer) {Listing(cls.Where(c => c.Kind == "character" || chrLayers.Contains(c.Layer)))}");
            Info($"gi-b T8 {t.Name} P4 physics props (DynamicObject, WorldDynamicObject or a moving Rigidbody) {Listing(cls.Where(c => c.Kind == "dynamic object" || c.Kind == "physics body"), 15)}");
            Info($"gi-b T8 {t.Name} P4 other movers and fakes: vanish, player-visibility (telephone-box interiors), cones, effects, skinned {Listing(cls.Where(c => c.Kind == "vanish" || c.Kind == "player visibility" || c.Kind.StartsWith("cone") || c.Kind == "effect" || c.Kind == "skinned"), 12)}");
            var dynStatic = cls.Where(c => c.Layer == "DynamicObject" && c.Kind == "static mesh").ToList();
            Info($"gi-b T8 {t.Name} P4 static meshes on the DynamicObject layer (combines to add back), {dynStatic.Count} by name: " +
                 string.Join(", ", dynStatic.GroupBy(c => Regex.Replace(c.R.gameObject.name, @"[\s_]*(\(\d+\)|\d+)$", ""))
                     .OrderByDescending(g => g.Count()).Take(15).Select(g => $"{g.Key} {g.Count()} (largest {g.Max(c => c.R.bounds.size.magnitude):0} m)")));
            var drops = cls.Select(c => GiDrop(c.R, out _)).ToList();
            Info($"gi-b T8 {t.Name} P4 draft filter (static layers, then no movers or fakes by component): keeps {drops.Count(d => d == null)}, drops {Tally(drops.Where(d => d != null))}");

            // Evidence images.
            string file = $"gib-t8-{t.Name}";
            if (fwd != null) SavePng(file + "-albedo-forward", n, n, fwd.Select(c => new Color32(c.r, c.g, c.b, 255)).ToArray());
            if (h4 != null)
            {
                var px = new Color32[nn];
                for (int i = 0; i < nn; i++)
                {
                    float hv = H(h4, i);
                    px[i] = float.IsNaN(hv) ? new Color32(255, 0, 255, 255) : (Color32)new Color(Mathf.Clamp01((hv + 20f) / 500f), Mathf.Clamp01((hv + 20f) / 500f), Mathf.Clamp01((hv + 20f) / 500f), 1f);
                }
                SavePng(file + "-height", n, n, px);
                if (heights[0] != null && heights[2] != null)
                {
                    for (int i = 0; i < nn; i++)
                    {
                        float a = H(heights[0], i), b = H(heights[2], i);
                        if (float.IsNaN(a) != float.IsNaN(b)) px[i] = new Color32(255, 255, 0, 255);
                        else if (!float.IsNaN(a) && Mathf.Abs(a - b) > 0.5f) px[i] = new Color32(255, 0, 0, 255);
                        else px[i] = new Color32((byte)(px[i].r / 2), (byte)(px[i].g / 2), (byte)(px[i].b / 2), 255);
                    }
                    SavePng(file + "-lodbias-1-vs-8", n, n, px);
                }
            }
            if (g0 != null) SavePng(file + "-rt0-deferred", n, n, g0.Select(c => new Color32(c.r, c.g, c.b, 255)).ToArray());
            if (g2 != null && t.Name == "village") SavePng(file + "-rt2-deferred", n, n, g2.Select(c => new Color32(c.r, c.g, c.b, 255)).ToArray());
            done(res);
        }

        /// <summary>The LOD a group should draw at a relative height (-1: culled), with QualitySettings.maximumLODLevel.</summary>
        private static int GiPredictLod(LOD[] lods, float rel, int maxLod)
        {
            for (int i = 0; i < lods.Length; i++)
                if (rel >= lods[i].screenRelativeTransitionHeight) return Math.Max(i, Math.Min(maxLod, lods.Length - 1));
            return -1;
        }

        // ================================================================== P16: the hash's inputs

        private sealed class GiRec { public string Rb, Mb; public bool Kept; }

        private sealed class GiSnap
        {
            public readonly Dictionary<string, List<GiRec>> Chunks = new Dictionary<string, List<GiRec>>();
            public readonly Dictionary<string, List<GiRec>> Extras = new Dictionary<string, List<GiRec>>();
            public string Holiday;
        }

        private static string GiR5(Bounds b) =>
            $"{Mathf.RoundToInt(b.min.x * 20f)},{Mathf.RoundToInt(b.min.y * 20f)},{Mathf.RoundToInt(b.min.z * 20f)},{Mathf.RoundToInt(b.max.x * 20f)},{Mathf.RoundToInt(b.max.y * 20f)},{Mathf.RoundToInt(b.max.z * 20f)}";

        private static Bounds GiWorldAabb(Bounds local, Matrix4x4 m)
        {
            var c = local.center; var e = local.extents;
            var b = new Bounds(m.MultiplyPoint3x4(c + new Vector3(-e.x, -e.y, -e.z)), Vector3.zero);
            for (int i = 1; i < 8; i++)
                b.Encapsulate(m.MultiplyPoint3x4(c + new Vector3((i & 1) != 0 ? e.x : -e.x, (i & 2) != 0 ? e.y : -e.y, (i & 4) != 0 ? e.z : -e.z)));
            return b;
        }

        /// <summary>r7-bake.md 3.3's records for one scene, active or not: per renderer the path, name, mesh name, vertex and
        /// sub-mesh counts and layer, with its bounds rounded to 5 cm two ways (Renderer.bounds, and the mesh's own bounds through
        /// the transform, which doesn't depend on the object being active); per light its path, type, range, spot angle, colour,
        /// intensity (DynamicLight's own value when there is one) and position.</summary>
        private static List<GiRec> GiRecords(Scene sc)
        {
            var list = new List<GiRec>();
            foreach (var root in sc.GetRootGameObjects())
            {
                foreach (var r in root.GetComponentsInChildren<Renderer>(true))
                {
                    if (!r) continue;
                    string mesh = "-"; int vc = -1, smc = -1;
                    Bounds? local = null;
                    if (r is MeshRenderer)
                    {
                        var mf = r.GetComponent<MeshFilter>();
                        var m = mf ? mf.sharedMesh : null;
                        if (m) { mesh = m.name; vc = m.vertexCount; smc = m.subMeshCount; local = m.bounds; }
                    }
                    else if (r is SkinnedMeshRenderer smr)
                    {
                        var m = smr.sharedMesh;
                        if (m) { mesh = m.name; vc = m.vertexCount; smc = m.subMeshCount; }
                        local = smr.localBounds;
                    }
                    else local = r.localBounds;
                    string head = $"R|{GiPath(r.transform)}|{r.gameObject.name}|{mesh}|{vc}|{smc}|{r.gameObject.layer}";
                    list.Add(new GiRec
                    {
                        Rb = head + "|" + GiR5(r.bounds),
                        Mb = head + "|" + (local.HasValue ? GiR5(GiWorldAabb(local.Value, r.transform.localToWorldMatrix)) : "-"),
                        Kept = GiDrop(r, out _) == null,
                    });
                }
                foreach (var l in root.GetComponentsInChildren<Light>(true))
                {
                    if (!l) continue;
                    float inten = l.intensity;
                    var dl = l.GetComponent<DynamicLight>();
                    if (dl && GiDynActual != null) inten = (float)GiDynActual.GetValue(dl);
                    var c = l.color; var p = l.transform.position;
                    string rec = $"L|{GiPath(l.transform)}|{l.type}|{Mathf.RoundToInt(l.range * 20f)}|{Mathf.RoundToInt(l.spotAngle * 10f)}|" +
                                 $"{Mathf.RoundToInt(c.r * 255f)},{Mathf.RoundToInt(c.g * 255f)},{Mathf.RoundToInt(c.b * 255f)}|{Mathf.RoundToInt(inten * 100f)}|" +
                                 $"{Mathf.RoundToInt(p.x * 20f)},{Mathf.RoundToInt(p.y * 20f)},{Mathf.RoundToInt(p.z * 20f)}";
                    list.Add(new GiRec { Rb = rec, Mb = rec, Kept = true });
                }
            }
            return list;
        }

        private static List<Scene> GiExtraScenes(WorldManager wm)
        {
            var res = new List<Scene>();
            if (GiExtrasField?.GetValue(wm) is IEnumerable items)
                foreach (var it in items)
                {
                    var m = it?.GetType().GetMethod("GetLoadedScene", Type.EmptyTypes);
                    if (m != null && m.Invoke(it, null) is Scene sc && sc.IsValid() && sc.isLoaded && !res.Contains(sc)) res.Add(sc);
                }
            return res;
        }

        private IEnumerator GiGather(WorldManager wm, Action<GiSnap> done)
        {
            var snap = new GiSnap();
            var over = HolidaySceneOverride.GetStaticOverrideHoliday();
            snap.Holiday = $"H|{WobblyHolidayScriptableObject.GetCurrentHoliday()}|{(over.HasValue ? over.Value.ToString() : "none")}";
            var chunks = new List<Scene>();
            foreach (var c in wm.GetAllLoadedChunks().ToList())
            {
                var sc = wm.GetSceneByChunk(c);
                if (sc.IsValid() && sc.isLoaded && !chunks.Contains(sc)) chunks.Add(sc);
            }
            foreach (var sc in chunks) { snap.Chunks[sc.name] = GiRecords(sc); yield return null; }
            foreach (var sc in GiExtraScenes(wm)) { snap.Extras[sc.name] = GiRecords(sc); yield return null; }
            done(snap);
        }

        private const ulong GiFnvOffset = 14695981039346656037UL, GiFnvPrime = 1099511628211UL;

        private static ulong GiFnv(string s)
        {
            ulong h = GiFnvOffset;
            foreach (var b in Encoding.UTF8.GetBytes(s)) { h ^= b; h *= GiFnvPrime; }
            return h;
        }

        /// <summary>FNV-1a 64 of each record, sorted, then FNV-1a 64 over the sorted values: order-free and stable across runs.</summary>
        private static ulong GiHashOf(IEnumerable<string> recs)
        {
            var hs = recs.Select(GiFnv).ToList();
            hs.Sort();
            ulong h = GiFnvOffset;
            foreach (var x in hs)
                for (int i = 0; i < 8; i++) { h ^= (byte)(x >> (8 * i)); h *= GiFnvPrime; }
            return h;
        }

        private static IEnumerable<string> GiPick(GiSnap s, IEnumerable<string> keys, Dictionary<string, List<GiRec>> part, bool kept, bool mesh) =>
            keys.SelectMany(k => part[k]).Where(r => !kept || r.Kept).Select(r => mesh ? r.Mb : r.Rb).Concat(new[] { s.Holiday });

        private IEnumerator GiHash()
        {
            var wm = UnityEngine.Object.FindObjectOfType<WorldManager>();
            if (!wm) { Skip("gi-b P16", "no WorldManager here"); yield break; }
            if (!ModTime.HasCycle) { Skip("gi-b P16", "no day-night cycle here"); yield break; }
            yield return SetTimeAndWait(90f);
            yield return WaitFor(() => GiPending().Pending == 0, 30f);
            GiSnap day = null, night = null;
            yield return GiGather(wm, s => day = s);
            void Log(string when, GiSnap s)
            {
                var ck = s.Chunks.Keys.ToList(); var ek = s.Extras.Keys.ToList();
                Info($"gi-b P16 {when}: {ck.Count} chunk scenes ({GiPick(s, ck, s.Chunks, false, true).Count() - 1} records, {GiPick(s, ck, s.Chunks, true, true).Count() - 1} through the draft filter), " +
                     $"{ek.Count} extras ({GiPick(s, ek, s.Extras, false, true).Count() - 1} records, {GiPick(s, ek, s.Extras, true, true).Count() - 1} filtered); holiday {s.Holiday}; " +
                     $"FNV-1a 64 filtered, mesh bounds: chunks {GiHashOf(GiPick(s, ck, s.Chunks, true, true)):x16}, extras {GiHashOf(GiPick(s, ek, s.Extras, true, true)):x16}");
            }
            Log("day (time 90)", day);
            yield return SetTimeAndWait(225f);
            yield return Wait(20f);
            yield return GiGather(wm, s => night = s);
            Log("night (time 225, 20 s on)", night);

            var chunkKeys = day.Chunks.Keys.Intersect(night.Chunks.Keys).OrderBy(k => k).ToList();
            var extraKeys = day.Extras.Keys.Intersect(night.Extras.Keys).OrderBy(k => k).ToList();
            if (chunkKeys.Count != day.Chunks.Count || chunkKeys.Count != night.Chunks.Count)
                Info($"gi-b P16: the loaded chunk scenes changed between the passes ({day.Chunks.Count} by day, {night.Chunks.Count} by night, {chunkKeys.Count} in both); only those in both are compared");
            bool mainOk = false;
            foreach (var (kept, mesh) in new[] { (true, true), (true, false), (false, true), (false, false) })
            {
                string label = $"{(kept ? "filtered" : "all renderers")}, {(mesh ? "mesh bounds" : "Renderer.bounds")}";
                ulong cd = GiHashOf(GiPick(day, chunkKeys, day.Chunks, kept, mesh)), cn = GiHashOf(GiPick(night, chunkKeys, night.Chunks, kept, mesh));
                ulong ed = GiHashOf(GiPick(day, extraKeys, day.Extras, kept, mesh)), en = GiHashOf(GiPick(night, extraKeys, night.Extras, kept, mesh));
                string line = $"gi-b P16 {label}: chunks day {cd:x16} night {cn:x16} {(cd == cn ? "match" : "DIFFER")}; extras day {ed:x16} night {en:x16} {(ed == en ? "match" : "DIFFER")}";
                if (cd != cn || ed != en)
                {
                    var a = new HashSet<string>(GiPick(day, chunkKeys, day.Chunks, kept, mesh).Concat(GiPick(day, extraKeys, day.Extras, kept, mesh)));
                    var b = new HashSet<string>(GiPick(night, chunkKeys, night.Chunks, kept, mesh).Concat(GiPick(night, extraKeys, night.Extras, kept, mesh)));
                    var onlyDay = a.Where(x => !b.Contains(x)).ToList();
                    var onlyNight = b.Where(x => !a.Contains(x)).ToList();
                    line += $"; {onlyDay.Count} records only by day, {onlyNight.Count} only by night; first by day: {string.Join(" || ", onlyDay.Take(10).Select(x => GiShort(x, 160)))}" +
                            $"; first by night: {string.Join(" || ", onlyNight.Take(10).Select(x => GiShort(x, 160)))}";
                }
                if (kept && mesh)
                {
                    mainOk = cd == cn && ed == en;
                    var differ = chunkKeys.Where(k => GiHashOf(GiPick(day, new[] { k }, day.Chunks, true, true)) != GiHashOf(GiPick(night, new[] { k }, night.Chunks, true, true))).ToList();
                    if (differ.Count > 0) line += $"; chunk scenes that differ: {string.Join(", ", differ.Take(16))}";
                }
                Info(line);
            }
            Check("gi-b P16: the content-hash records (filtered, mesh bounds, lights, the holiday) of the loaded chunk scenes and of the extras hash the same by day and by night, 20 s after the change",
                  mainOk, $"{chunkKeys.Count} chunk scenes, {extraKeys.Count} extras; the differing records are in the log");
            Info("gi-b P16: not covered here: the same chunk across two loads, the holiday on and off, before and after MeshCombiner (each needs a scene reload)");
        }

        // ================================================================== T11 and P12: the probe's G-buffer cube

        private sealed class GiCube
        {
            public Vector3 Pos;
            public readonly Color[][] Rt0 = new Color[6][], Rt2 = new Color[6][], Rt3 = new Color[6][];
            public readonly float[][] Dr = new float[6][], Dt = new float[6][];   // ResolvedDepth at AfterGBuffer, _CameraDepthTexture at BeforeLighting
            public readonly float[] Ms = new float[6];
            public float[][] Depth;
            public string DepthFrom = "none";
        }

        private sealed class GiRays { public float[] Dist; public Vector3[] Normal; public Collider[] Col; }

        private Camera GiProbeCam()
        {
            if (_giProbe) return _giProbe;
            var go = new GameObject("GO gi-b probe camera") { hideFlags = HideFlags.HideAndDontSave };
            _giTrash.Add(go);
            var c = go.AddComponent<Camera>();
            c.enabled = false;
            c.renderingPath = RenderingPath.DeferredShading;
            c.allowHDR = true;
            c.allowMSAA = false;
            c.useOcclusionCulling = false;
            c.fieldOfView = 90f;
            c.nearClipPlane = GiNear;
            c.farClipPlane = GiFar;
            c.clearFlags = CameraClearFlags.SolidColor;
            c.backgroundColor = Color.clear;
            c.depthTextureMode = DepthTextureMode.Depth;
            c.targetTexture = GiRt(GiN, GiN, 24, RenderTextureFormat.ARGBHalf, "probe target");
            c.aspect = 1f;
            _giFaceRt = new RenderTexture[6, 5];
            for (int f = 0; f < 6; f++)
                for (int k = 0; k < 5; k++)
                    _giFaceRt[f, k] = GiRt(GiN, GiN, 0, k < 3 ? RenderTextureFormat.ARGBHalf : RenderTextureFormat.RFloat, $"probe face {f} copy {k}");
            _giCbG = new CommandBuffer { name = "GO gi-b probe G-buffer copies" };
            _giCbL = new CommandBuffer { name = "GO gi-b probe depth texture copy" };
            _giCbs.Add(_giCbG); _giCbs.Add(_giCbL);
            c.AddCommandBuffer(CameraEvent.AfterGBuffer, _giCbG);
            c.AddCommandBuffer(CameraEvent.BeforeLighting, _giCbL);
            _giProbe = c;
            return c;
        }

        /// <summary>One render of the probe camera, shadows off; with the ambient zeroed (Custom, a zero probe, black colours, no
        /// reflections) when asked; everything put back before returning. CPU ms of the render.</summary>
        private static float GiRenderProbe(Camera c, bool zero)
        {
            var mode = RenderSettings.ambientMode;
            var probe = RenderSettings.ambientProbe;
            Color sky = RenderSettings.ambientSkyColor, eq = RenderSettings.ambientEquatorColor, gr = RenderSettings.ambientGroundColor;
            float refl = RenderSettings.reflectionIntensity, sd = QualitySettings.shadowDistance;
            var sw = new Stopwatch();
            try
            {
                QualitySettings.shadowDistance = 0f;
                if (zero)
                {
                    RenderSettings.ambientMode = AmbientMode.Custom;
                    RenderSettings.ambientSkyColor = Color.black; RenderSettings.ambientEquatorColor = Color.black; RenderSettings.ambientGroundColor = Color.black;
                    RenderSettings.ambientProbe = new SphericalHarmonicsL2();
                    RenderSettings.reflectionIntensity = 0f;
                }
                sw.Start();
                c.Render();
                sw.Stop();
            }
            finally
            {
                QualitySettings.shadowDistance = sd;
                if (zero)
                {
                    RenderSettings.reflectionIntensity = refl;
                    RenderSettings.ambientMode = mode;
                    RenderSettings.ambientSkyColor = sky; RenderSettings.ambientEquatorColor = eq; RenderSettings.ambientGroundColor = gr;
                    RenderSettings.ambientProbe = probe;
                }
            }
            return (float)sw.Elapsed.TotalMilliseconds;
        }

        /// <summary>The six faces (or one), two renders a frame, each face's copies cleared to the sentinel first; then read back.</summary>
        private IEnumerator GiCaptureCube(Vector3 pos, int mask, bool zero, GiCube cube, int onlyFace = -1)
        {
            var c = GiProbeCam();
            c.cullingMask = mask;
            c.transform.position = pos;
            cube.Pos = pos;
            int depthTex = Shader.PropertyToID("_CameraDepthTexture");
            int inFrame = 0;
            for (int f = 0; f < 6; f++)
            {
                if (onlyFace >= 0 && f != onlyFace) continue;
                c.transform.rotation = Quaternion.LookRotation(GiFaceFwd[f], GiFaceUp[f]);
                _giCbG.Clear();
                _giCbG.Blit(BuiltinRenderTextureType.GBuffer0, _giFaceRt[f, 0]);
                _giCbG.Blit(BuiltinRenderTextureType.GBuffer2, _giFaceRt[f, 1]);
                _giCbG.Blit(BuiltinRenderTextureType.GBuffer3, _giFaceRt[f, 2]);
                _giCbG.Blit(BuiltinRenderTextureType.ResolvedDepth, _giFaceRt[f, 3]);
                _giCbL.Clear();
                _giCbL.Blit(new RenderTargetIdentifier(depthTex), _giFaceRt[f, 4]);
                for (int k = 0; k < 5; k++) GiClear(_giFaceRt[f, k], GiSentinel);
                cube.Ms[f] = GiRenderProbe(c, zero);
                if (++inFrame == 2) { inFrame = 0; yield return null; }
            }
            yield return null;
            var jobs = new List<(RenderTexture Rt, TextureFormat Fmt, Action<AsyncGPUReadbackRequest, bool> Take)>();
            for (int f = 0; f < 6; f++)
            {
                if (onlyFace >= 0 && f != onlyFace) continue;
                int ff = f;
                jobs.Add(GiJobC(_giFaceRt[f, 0], a => cube.Rt0[ff] = a));
                jobs.Add(GiJobC(_giFaceRt[f, 1], a => cube.Rt2[ff] = a));
                jobs.Add(GiJobC(_giFaceRt[f, 2], a => cube.Rt3[ff] = a));
                jobs.Add(GiJobF(_giFaceRt[f, 3], a => cube.Dr[ff] = a));
                jobs.Add(GiJobF(_giFaceRt[f, 4], a => cube.Dt[ff] = a));
            }
            yield return GiReadBatch(jobs);
            bool Written(float[][] d) => Enumerable.Range(0, 6).Where(f => onlyFace < 0 || f == onlyFace).All(f => d[f] != null && d[f].All(v => v > -6f));
            if (Written(cube.Dr)) { cube.Depth = cube.Dr; cube.DepthFrom = "ResolvedDepth at AfterGBuffer"; }
            else if (Written(cube.Dt)) { cube.Depth = cube.Dt; cube.DepthFrom = "_CameraDepthTexture at BeforeLighting"; }
        }

        private static GiRays GiCastFace(Vector3 pos, int f, int n, float maxDist, int mask)
        {
            var q = Quaternion.LookRotation(GiFaceFwd[f], GiFaceUp[f]);
            var r = new GiRays { Dist = new float[n * n], Normal = new Vector3[n * n], Col = new Collider[n * n] };
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    int i = y * n + x;
                    var d = q * new Vector3((x + 0.5f) / n * 2f - 1f, (y + 0.5f) / n * 2f - 1f, 1f);
                    if (Physics.Raycast(pos, d.normalized, out var hit, maxDist, mask, QueryTriggerInteraction.Ignore))
                    { r.Dist[i] = hit.distance; r.Normal[i] = hit.normal; r.Col[i] = hit.collider; }
                    else r.Dist[i] = float.NaN;
                }
            return r;
        }

        private static float GiRayLen(int x, int y, int n)
        {
            float u = (x + 0.5f) / n * 2f - 1f, v = (y + 0.5f) / n * 2f - 1f;
            return Mathf.Sqrt(u * u + v * v + 1f);
        }

        // How a face's stored texel (x, y), row 0 first as read back, is taken to map to the camera's image.
        private static readonly (string Name, Func<int, int, int, int> Map)[] GiMaps =
        {
            ("as stored (row 0 the image's bottom)", (x, y, n) => y * n + x),
            ("upside down", (x, y, n) => (n - 1 - y) * n + x),
            ("mirrored", (x, y, n) => y * n + (n - 1 - x)),
            ("transposed", (x, y, n) => x * n + y),
        };

        /// <summary>The share of a face's texels whose unprojected depth (read through the map) lands where the texel's ray hits,
        /// within one texel's footprint (distance x 2 / n), both empty counting as agreeing; and the median error on hits.</summary>
        private static (float Share, float MedianErr) GiAgree(float[] depth, GiRays rays, int n, Func<int, int, int, int> map)
        {
            if (depth == null || rays == null) return (0f, float.NaN);
            int ok = 0;
            var errs = new List<float>();
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    int i = y * n + x, j = map(x, y, n);
                    float len = GiRayLen(x, y, n);
                    float z = GiEyeDepth(depth[j], GiNear, GiFar);
                    bool capNone = depth[j] <= -6f || z >= GiFar * 0.999f;
                    float rd = rays.Dist[i];
                    bool rayNone = float.IsNaN(rd) || rd / len > GiFar;
                    if (capNone || rayNone) { if (capNone && rayNone) ok++; continue; }
                    float err = Mathf.Abs(z * len - rd);
                    errs.Add(err);
                    if (err <= rd * 2f / n) ok++;
                }
            return (ok / (float)(n * n), GiStats(errs).Median);
        }

        private static Color32 GiTone(Color c) => new Color(c.r / (1f + c.r), c.g / (1f + c.g), c.b / (1f + c.b), 1f);

        /// <summary>The cube as one PNG: the 6 faces left to right (+X -X +Y -Y +Z -Z), rows from the top: RT0 albedo, RT2
        /// normal, RT3 (x / (1 + x)), the distance (white near, black at the far plane, magenta where nothing was written).</summary>
        private static void GiSheet(string file, GiCube c)
        {
            int n = GiN, w = n * 6, h = n * 4;
            var px = new Color32[w * h];
            for (int f = 0; f < 6; f++)
                for (int y = 0; y < n; y++)
                    for (int x = 0; x < n; x++)
                    {
                        int i = y * n + x;
                        void Put(int row, Color32 v) => px[(row * n + y) * w + f * n + x] = v;
                        Put(3, c.Rt0[f] == null ? new Color32(255, 0, 255, 255) : (Color32)Clamp01(c.Rt0[f][i]));
                        Put(2, c.Rt2[f] == null ? new Color32(255, 0, 255, 255) : (Color32)Clamp01(c.Rt2[f][i]));
                        Put(1, c.Rt3[f] == null ? new Color32(255, 0, 255, 255) : GiTone(new Color(Mathf.Max(0f, c.Rt3[f][i].r), Mathf.Max(0f, c.Rt3[f][i].g), Mathf.Max(0f, c.Rt3[f][i].b))));
                        var d = c.Depth?[f];
                        if (d == null || d[i] <= -6f) Put(0, new Color32(255, 0, 255, 255));
                        else
                        {
                            float g = 1f - Mathf.Clamp01(GiEyeDepth(d[i], GiNear, GiFar) * GiRayLen(x, y, n) / GiFar);
                            Put(0, (Color32)new Color(g, g, g, 1f));
                        }
                    }
            SavePng(file, w, h, px);
        }

        private static string GiMs(GiCube c, int faces = 6)
        {
            float sum = c.Ms.Sum(), mean = sum / faces;
            return $"CPU ms per face {string.Join("/", c.Ms.Select(m => m.ToString("0.00")))}, per cube {sum:0.00}, about {(mean > 0f ? Mathf.FloorToInt(16.7f / mean) : 0)} faces in a 16.7 ms frame";
        }

        private GameObject GiBlock(string name, Vector3 centre, Vector3 size, Material mat, List<GameObject> built)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = "GraphicsOverhaulSelfTest gi-b " + name;
            go.layer = 0;
            go.transform.position = centre;
            go.transform.localScale = size;
            var mr = go.GetComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
            mr.lightProbeUsage = LightProbeUsage.Off;
            mr.reflectionProbeUsage = ReflectionProbeUsage.Off;
            built.Add(go);
            return go;
        }

        private IEnumerator GiBox()
        {
            var shader = Shader.Find("WobblyLife/Default/WobblyDiffuseTexture");
            if (!shader) { Check("gi-b T11 box: the game's WobblyDiffuseTexture shader is loaded", false); yield break; }
            var mats = Resources.FindObjectsOfTypeAll<Material>();
            var std = mats.FirstOrDefault(m => m && m.shader && m.shader.name == "Standard" && m.IsKeywordEnabled("_EMISSION"));
            var wob = mats.FirstOrDefault(m => m && m.shader && m.shader.name.StartsWith("WobblyLife/") && m.HasProperty("_EmissiveColour"));
            // The box: the probe at o, walls at -2 / +5 m (x), -1.5 / +3.5 m (y), -2.5 / +6 m (z), so no face is symmetric.
            var o = new Vector3(293f, -3000f, 10f);
            var min = new Vector3(-2f, -1.5f, -2.5f); var max = new Vector3(5f, 3.5f, 6f);
            var albedos = new[] { new Color(0.8f, 0.3f, 0.3f), new Color(0.3f, 0.8f, 0.3f), new Color(0.3f, 0.3f, 0.8f), new Color(0.8f, 0.8f, 0.3f), new Color(0.3f, 0.8f, 0.8f), new Color(0.8f, 0.3f, 0.8f) };
            var built = new List<GameObject>();
            var owned = new List<UnityEngine.Object>();
            var walls = new Collider[6];
            var wallAlbedo = new Color[6];
            var emitters = new List<(Collider Col, string Label)>();
            try
            {
                var centre = 0.5f * (min + max); var size = max - min;
                for (int w = 0; w < 6; w++)
                {
                    int axis = w / 2; bool plus = w % 2 == 0;   // the wall each face looks at: +X, -X, +Y, -Y, +Z, -Z
                    var tex = new Texture2D(4, 4, TextureFormat.RGBA32, false);
                    var c32 = (Color32)albedos[w];
                    tex.SetPixels32(Enumerable.Repeat(c32, 16).ToArray());
                    tex.Apply();
                    owned.Add(tex);
                    wallAlbedo[w] = c32;
                    var mat = G1WhiteMaterial(shader, tex);
                    owned.Add(mat);
                    var pc = centre; var ps = size + Vector3.one * 0.4f;
                    pc[axis] = plus ? max[axis] + 0.1f : min[axis] - 0.1f;
                    ps[axis] = 0.2f;
                    walls[w] = GiBlock($"wall {GiFaceName[w]}", o + pc, ps, mat, built).GetComponent<Collider>();
                }
                Material Emissive(Material src, Color colour)
                {
                    var m = new Material(src);
                    foreach (var tn in new[] { "_MainTexture", "_MainTex", "_EmissionMap" }) if (m.HasProperty(tn)) m.SetTexture(tn, Texture2D.whiteTexture);
                    if (m.HasProperty("_EmissiveColour"))
                    {
                        if (m.HasProperty("_EmmissionStrength")) { m.SetColor("_EmissiveColour", colour); m.SetFloat("_EmmissionStrength", 2f); }
                        else m.SetColor("_EmissiveColour", colour * 2f);
                    }
                    if (m.HasProperty("_EmissionColor")) m.SetColor("_EmissionColor", colour * 2f);
                    owned.Add(m);
                    return m;
                }
                if (std) emitters.Add((GiBlock("emitter Standard", o + new Vector3(3.6f, -0.6f, 1.2f), Vector3.one * 0.6f, Emissive(std, new Color(1f, 0.6f, 0.2f)), built).GetComponent<Collider>(), $"Standard ('{std.name}')"));
                if (wob) emitters.Add((GiBlock("emitter Wobbly", o + new Vector3(-0.8f, 0.3f, 4.5f), Vector3.one * 0.6f, Emissive(wob, new Color(0.2f, 0.6f, 1f)), built).GetComponent<Collider>(), $"{wob.shader.name} ('{wob.name}')"));
                Info($"gi-b T11 box: built at {o} with walls of WobblyDiffuseTexture (albedo per wall {string.Join(", ", wallAlbedo.Select((a, i) => $"{GiFaceName[i]} {C(a)}"))}); emitters: " +
                     (emitters.Count == 0 ? "none (no emissive material loaded to clone)" : string.Join(", ", emitters.Select(e => e.Label))));
                Physics.SyncTransforms();
                int mask = (Cam1() ? Cam1().cullingMask : ~0) | 1;

                // By day: T11's checks and P12's.
                yield return SetTimeAndWait(90f);
                var day = new GiCube();
                yield return GiCaptureCube(o, mask, true, day);
                var rays = new GiRays[6];
                for (int f = 0; f < 6; f++) { rays[f] = GiCastFace(o, f, GiN, GiFar * 2f, ~0); yield return null; }
                Info($"gi-b T11 box: {GiMs(day)}; depth read from {day.DepthFrom} (ResolvedDepth written {day.Dr.All(d => d != null && d.All(v => v > -6f))}, _CameraDepthTexture written {day.Dt.All(d => d != null && d.All(v => v > -6f))})");
                bool copied = day.Depth != null && Enumerable.Range(0, 6).All(f => day.Rt0[f] != null && day.Rt2[f] != null && day.Rt3[f] != null &&
                                                                                  day.Rt0[f].All(c => c.r > -6f) && day.Rt2[f].All(c => c.r > -6f) && day.Rt3[f].All(c => c.r > -6f));
                Check("gi-b T11 box: the G-buffer copies at AfterGBuffer (RT0, RT2, RT3) and a depth copy run for a mod camera with a 64x64 target (no sentinel left)", copied,
                      $"depth from {day.DepthFrom}");
                GiSheet("gib-t11-box-day", day);
                if (!copied || day.Depth == null) yield break;

                // Orientation and depth: every texel against its ray.
                var share = new float[GiMaps.Length, 6];
                var err = new float[6];
                for (int f = 0; f < 6; f++)
                    for (int m = 0; m < GiMaps.Length; m++)
                    {
                        var a = GiAgree(day.Depth[f], rays[f], GiN, GiMaps[m].Map);
                        share[m, f] = a.Share;
                        if (m == 0) err[f] = a.MedianErr;
                    }
                string Shares(int m) => string.Join("/", Enumerable.Range(0, 6).Select(f => share[m, f].ToString("0.000")));
                Info("gi-b T11 box: share of texels whose unprojected depth lands on the ray's hit within one texel, per face +X/-X/+Y/-Y/+Z/-Z: " +
                     string.Join("; ", GiMaps.Select((mp, m) => $"{mp.Name} {Shares(m)}")) + $"; median error as stored {string.Join("/", err.Select(e => e.ToString("0.0000")))} m");
                int toldUp = Enumerable.Range(0, 6).Count(f => share[1, f] < 0.8f), toldMirror = Enumerable.Range(0, 6).Count(f => share[2, f] < 0.8f);
                Check("gi-b T11 box: every face's depth, unprojected, lands where Physics.Raycast hits the box within one texel (98% of texels per face), and the upside-down and mirrored readings fail on 2 faces or more",
                      Enumerable.Range(0, 6).All(f => share[0, f] >= 0.98f) && toldUp >= 2 && toldMirror >= 2,
                      $"as stored {Shares(0)}; upside down {Shares(1)} (fails on {toldUp}); mirrored {Shares(2)} (fails on {toldMirror}); transposed {Shares(3)}");

                // Normals, albedo, emission, by the ray's collider (read as stored).
                int nHit = 0, nGood = 0;
                var wallSum = new Color[6]; var wallN = new int[6]; var wallMax3 = new float[6];
                var emSum = new float[emitters.Count]; var emN = new int[emitters.Count];
                for (int f = 0; f < 6; f++)
                    for (int i = 0; i < GiN * GiN; i++)
                    {
                        var col = rays[f].Col[i];
                        if (!col) continue;
                        nHit++;
                        var g2 = day.Rt2[f][i];
                        var nn = new Vector3(g2.r * 2f - 1f, g2.g * 2f - 1f, g2.b * 2f - 1f);
                        if (nn.sqrMagnitude > 0.25f && Vector3.Dot(nn.normalized, rays[f].Normal[i]) >= 0.95f) nGood++;
                        var g3 = day.Rt3[f][i];
                        float e3 = Mathf.Max(g3.r, Mathf.Max(g3.g, g3.b));
                        int w = Array.IndexOf(walls, col);
                        if (w >= 0) { wallSum[w] += day.Rt0[f][i]; wallN[w]++; wallMax3[w] = Mathf.Max(wallMax3[w], e3); }
                        int e = emitters.FindIndex(x => x.Col == col);
                        if (e >= 0) { emSum[e] += e3; emN[e]++; }
                    }
                Check("gi-b T11 box: RT2 holds the surfaces' normals (decoded within 18 degrees of the ray's hit normal on 95% of texels)", nHit > 0 && nGood >= 0.95f * nHit, $"{nGood} of {nHit}");
                var ratios = new float[6];
                var albedoText = new StringBuilder();
                for (int w = 0; w < 6; w++)
                {
                    var mean = wallN[w] > 0 ? wallSum[w] / wallN[w] : Color.black;
                    float want = wallAlbedo[w].r + wallAlbedo[w].g + wallAlbedo[w].b;
                    ratios[w] = wallN[w] > 0 ? (mean.r + mean.g + mean.b) / want : float.NaN;
                    albedoText.Append($"{GiFaceName[w]}: {wallN[w]} texels, RT0 {C(mean)} against albedo {C(wallAlbedo[w])}, ratio {ratios[w]:0.000}; ");
                }
                Info($"gi-b T11 box albedo: {albedoText}");
                Check($"gi-b T11 box: RT0 is each wall's albedo times 1 - the gamma dielectric ({1f - GiDielectric:0.000}) within 0.03, the same on every wall",
                      Enumerable.Range(0, 6).All(w => wallN[w] >= 20 && Mathf.Abs(ratios[w] - (1f - GiDielectric)) <= 0.03f), albedoText.ToString());

                // P12 by day, and the same +X face with the game's ambient left on, for contrast.
                var amb = new GiCube();
                yield return GiCaptureCube(o, mask, false, amb, 0);
                float ambWall = 0f; int ambN = 0;
                if (amb.Rt3[0] != null)
                    for (int i = 0; i < GiN * GiN; i++)
                        if (Array.IndexOf(walls, rays[0].Col[i]) >= 0) { var g3 = amb.Rt3[0][i]; ambWall += (g3.r + g3.g + g3.b) / 3f; ambN++; }
                string emText = string.Join(", ", emitters.Select((x, e) => $"{x.Label} mean {(emN[e] > 0 ? emSum[e] / emN[e] : float.NaN):0.###} on {emN[e]} texels"));
                string p12 = $"walls' RT3 max {string.Join("/", wallMax3.Select(v => v.ToString("0.0000")))}; emitters: {(emitters.Count == 0 ? "none" : emText)}; " +
                             $"with the game's ambient left on, the +X face's walls read RT3 {(ambN > 0 ? ambWall / ambN : float.NaN):0.0000} (ambient {RenderSettings.ambientMode} {C(RenderSettings.ambientSkyColor)})";
                Info($"gi-b P12 day: {p12}");
                Check("gi-b P12 (day): with the ambient zeroed, RT3 at AfterGBuffer is zero on the plain walls (max 0.004) and lit on an emitter (mean 0.05 or more)",
                      wallMax3.All(v => v <= 0.004f) && Enumerable.Range(0, emitters.Count).Any(e => emN[e] > 0 && emSum[e] / emN[e] >= 0.05f), p12);

                // P12 by night.
                yield return SetTimeAndWait(225f);
                var night = new GiCube();
                yield return GiCaptureCube(o, mask, true, night);
                GiSheet("gib-t11-box-night", night);
                var nMax3 = new float[6]; var nemSum = new float[emitters.Count]; var nemN = new int[emitters.Count];
                for (int f = 0; f < 6; f++)
                {
                    if (night.Rt3[f] == null) continue;
                    for (int i = 0; i < GiN * GiN; i++)
                    {
                        var col = rays[f].Col[i];
                        if (!col) continue;
                        var g3 = night.Rt3[f][i];
                        float e3 = Mathf.Max(g3.r, Mathf.Max(g3.g, g3.b));
                        int w = Array.IndexOf(walls, col);
                        if (w >= 0) nMax3[w] = Mathf.Max(nMax3[w], e3);
                        int e = emitters.FindIndex(x => x.Col == col);
                        if (e >= 0) { nemSum[e] += e3; nemN[e]++; }
                    }
                }
                string p12n = $"walls' RT3 max {string.Join("/", nMax3.Select(v => v.ToString("0.0000")))}; emitters: " +
                              string.Join(", ", emitters.Select((x, e) => $"{x.Label} mean {(nemN[e] > 0 ? nemSum[e] / nemN[e] : float.NaN):0.###}")) + $"; {GiMs(night)}";
                Info($"gi-b P12 night: {p12n}");
                Check("gi-b P12 (night, time 225): with the ambient zeroed, RT3 is still zero on the plain walls and lit on an emitter",
                      night.Rt3.All(a => a != null) && nMax3.All(v => v <= 0.004f) && Enumerable.Range(0, emitters.Count).Any(e => nemN[e] > 0 && nemSum[e] / nemN[e] >= 0.05f), p12n);
            }
            finally
            {
                foreach (var g in built) if (g) UnityEngine.Object.Destroy(g);
                foreach (var x in owned) if (x) UnityEngine.Object.Destroy(x);
                Physics.SyncTransforms();
            }
        }

        private IEnumerator GiStreet()
        {
            var pc = Player1();
            var ch = pc ? pc.GetPlayerCharacter() : null;
            if (!ch) { Check("gi-b T11 street: player 1 has a character", false); yield break; }
            var p = ch.GetPlayerTransform().position;
            var pos = p + Vector3.up * 2f;   // 2 m over where the player stands in the city; characters and vehicles left out
            int movers = GiMaskOf("Ragdoll", "OnlyRagdoll", "Player1", "Player2", "Player3", "Player4", "Vehicle", "Wheel");
            int mask = (Cam1() ? Cam1().cullingMask : ~0) & ~movers;
            int rayMask = ~movers & ~GiMaskOf("CameraCollide", "UI", "Minimap", "TransparentFX", "PostProcessing");
            Info($"gi-b T11 street: the probe at ({pos.x:0.0},{pos.y:0.0},{pos.z:0.0}), mask {GiLayers(mask)}");
            var emission = new List<string>();
            foreach (var time in new[] { 90f, 225f })
            {
                yield return SetTimeAndWait(time);
                yield return Wait(1f);
                var cube = new GiCube();
                yield return GiCaptureCube(pos, mask, true, cube);
                GiSheet($"gib-t11-street-t{time:000}", cube);
                if (cube.Depth == null || cube.Rt0.Any(a => a == null) || cube.Rt3.Any(a => a == null))
                {
                    Check($"gi-b T11 street (time {time}): the copies were written", false, $"depth from {cube.DepthFrom}");
                    continue;
                }
                var geo = new float[6];
                var alb = new float[6];
                int e3n = 0, gn = 0; float e3sum = 0f;
                for (int f = 0; f < 6; f++)
                {
                    int g = 0; float a = 0f;
                    for (int i = 0; i < GiN * GiN; i++)
                    {
                        float z = GiEyeDepth(cube.Depth[f][i], GiNear, GiFar);
                        if (z >= GiFar * 0.999f) continue;
                        g++;
                        var c0 = cube.Rt0[f][i]; a += (c0.r + c0.g + c0.b) / 3f;
                        var c3 = cube.Rt3[f][i]; float e = Mathf.Max(c3.r, Mathf.Max(c3.g, c3.b));
                        gn++;
                        if (e > 0.01f) { e3n++; e3sum += e; }
                    }
                    geo[f] = g / (float)(GiN * GiN);
                    alb[f] = g > 0 ? a / g : 0f;
                }
                string sees = $"geometry per face {string.Join("/", geo.Select(v => v.ToString("P0")))}, mean RT0 on it {string.Join("/", alb.Select(v => v.ToString("0.00")))}";
                if (time < 100f)
                {
                    var rays = new GiRays[6];
                    for (int f = 0; f < 6; f++) { rays[f] = GiCastFace(pos, f, GiN, GiFar * 2f, rayMask); yield return null; }
                    var asStored = Enumerable.Range(0, 6).Select(f => GiAgree(cube.Depth[f], rays[f], GiN, GiMaps[0].Map).Share).ToArray();
                    var upside = Enumerable.Range(0, 6).Select(f => GiAgree(cube.Depth[f], rays[f], GiN, GiMaps[1].Map).Share).ToArray();
                    Info($"gi-b T11 street: {GiMs(cube)}; depth from {cube.DepthFrom}; {sees}; depth against the colliders (they aren't the drawn meshes): as stored {string.Join("/", asStored.Select(v => v.ToString("0.00")))}, " +
                         $"upside down {string.Join("/", upside.Select(v => v.ToString("0.00")))}");
                    Check("gi-b T11 street: the cube sees the street (the -Y face has geometry on 95% of texels and each side face on 30%, with albedo on it)",
                          geo[3] >= 0.95f && new[] { 0, 1, 4, 5 }.All(f => geo[f] >= 0.3f) && alb[3] > 0.02f, sees);
                }
                emission.Add($"time {time}: RT3 over 0.01 on {(gn > 0 ? e3n / (float)gn : 0f):P1} of the geometry texels (mean there {(e3n > 0 ? e3sum / e3n : 0f):0.###}); {GiMs(cube)}");
            }
            Info($"gi-b P12 street (the ambient zeroed): {string.Join("; ", emission)}");
        }
    }
}
