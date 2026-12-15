// Graphics Overhaul self-test, mode gi-b: run B of the lighting strategy (strategy.md section 5), the checks the baked-GI
// pipeline rests on. C# and Unity's built-in shaders, plus the mod's own PrecipHeight (the height map) and GBufferCopy. Small
// and capped: one Camera.Render() a frame for the top-down tiles (1024 squared), two 64 x 64 cube faces a frame for the probe,
// a frame between every render, and everything changed is put back right after the render that needed it.
//   1. T14: motion vectors on player 1's camera, copied by a command buffer and read back, still and moving.
//   2. T8 (P1, P2, P3, P4): top-down captures of 4 tiles of 384 m (two at the village, the farm, one further west, so the
//      terrain is at LOD 0, 1 and 2): ortho forward with neutral light (albedo), the PrecipHeight replacement (height; the
//      real Terrain near the player draws instanced and a replacement shader can't draw it, so its texels wait on the
//      terrain stamp and are counted apart), and a near-ortho perspective deferred camera from 50 km (RT0, RT2, and depth
//      by three routes); LODGroups drawn at lodBias 1, 4 and 8 against the ortho formula; the renderers drawn, by layer and
//      kind, and a draft of the bake's renderer filter.
//   3. P5: the settle time of ProcessSceneChunkObjects, at the mode's start and after a teleport to the city.
//   4. T11 (P11): one probe's G-buffer cube by a mod camera (deferred, 90 degrees, 64 x 64, HDR, near 0.05, far 60) in a box
//      built at y -3000 (depth by four routes and face orientation against Physics.Raycast, normals, albedo), then on a
//      city street.
//   5. P12: RT3 (the camera target under HDR) at AfterGBuffer with the ambient zeroed holds emission only (plain walls
//      zero, emitters lit), day and night.
//   6. P16: the content-hash records (r7-bake.md 3.3) of the loaded chunk scenes and the extras: two day passes 5 s apart,
//      then by night; and a kept renderer moved 25 cm must change its chunk's hash.
//   7. P18: skipped (needs a scene change to each arcade map).
// Copies out of a camera's buffers: a Blit of a built-in identifier that doesn't resolve at that point silently copies the
// previous Blit's source (run gib-a: ResolvedDepth at AfterGBuffer copied RT2's red channel, GBuffer3 under HDR copied RT2).
// So every Blit copy here follows a Blit of a sentinel (an unbound source then reads -7 or magenta), RT3 comes from the
// camera target, and depth goes through the mod's GBufferCopy shader from a named global, set to a sentinel first.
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
        private CommandBuffer _giCbG, _giCbR, _giCbL;
        private CommandBuffer[] _giCbT;        // per face, run right after the face's render: the target's own depth
        private RenderTexture[,] _giFaceRt;   // [face, GiCopy*]
        private RenderTexture _giUnboundC, _giUnboundD, _giDecoy;
        private Material _giCopyMat, _giCopyMatT;
        private int _giDepthRoute = -1;        // the depth route the box found right, for the street

        private const float GiTileSize = 384f, GiGridOrigin = -1536f, GiFarY = 50000f;
        private const int GiRes = 1024, GiN = 64;
        private const float GiNear = 0.05f, GiFar = 60f;
        private const float GiDielectric = 0.220916301f;   // unity_ColorSpaceDielectricSpec.r in gamma space: RT0 = albedo x (1 - this)
        private static readonly Color GiSentinel = new Color(-7f, -7f, -7f, -7f);

        // The depth routes. 0 to 2 read a built-in buffer inside the camera's render; 3 reads the depth of the camera's own
        // target texture once the render is done. All go through GBufferCopy's pass 0 (Load from a named global).
        private static readonly string[] GiDepthRoutes =
            { "ResolvedDepth at AfterGBuffer", "ResolvedDepth at BeforeReflections", "_CameraDepthTexture at BeforeLighting", "the target's depth after the render" };
        private const int GiRouteCount = 4;
        // The probe's copies per face: RT0, RT2, RT3 (the camera target), GBuffer3 (for the record: under HDR RT3 is the
        // camera target and this identifier shouldn't bind), then one per depth route.
        private const int GiCopyRt0 = 0, GiCopyRt2 = 1, GiCopyRt3 = 2, GiCopyG3 = 3, GiCopyDepth0 = 4, GiCopies = GiCopyDepth0 + GiRouteCount;
        private static readonly int GiIdCopyDepth = Shader.PropertyToID("_GOCopyDepth");
        // The G-buffer pass's targets, as Unity leaves them at AfterGBuffer (Snow.cs draws its shells into the same).
        private static readonly RenderTargetIdentifier[] GiGBufferMrt =
            { BuiltinRenderTextureType.GBuffer0, BuiltinRenderTextureType.GBuffer1, BuiltinRenderTextureType.GBuffer2, BuiltinRenderTextureType.CameraTarget };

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
            _giProbe = null; _giCbG = null; _giCbR = null; _giCbL = null; _giCbT = null; _giFaceRt = null;
            _giUnboundC = null; _giUnboundD = null; _giDecoy = null; _giCopyMat = null; _giCopyMatT = null;
            _giMoving.Clear();
        }

        /// <summary>The mod's GBufferCopy shader (texel copies through named globals), or null when this build's bundle lacks it.</summary>
        private Shader GiCopyShader()
        {
            var sky = ModField("_sky");
            return sky?.GetType().GetProperty("GBufferCopyShader")?.GetValue(sky) as Shader ?? Shader.Find("Hidden/GraphicsOverhaul/GBufferCopy");
        }

        private Material GiMaterial(Shader s, string name)
        {
            if (!s || !s.isSupported) return null;
            var m = new Material(s) { name = "GO gi-b " + name, hideFlags = HideFlags.HideAndDontSave };
            _giTrash.Add(m);
            return m;
        }

        /// <summary>A Blit of a built-in buffer, after a Blit from the sentinel: a source that doesn't bind at this point then
        /// leaves the sentinel's value in the copy, not the previous Blit's source (run gib-a).</summary>
        private static void GiBlitGuarded(CommandBuffer cb, RenderTargetIdentifier src, RenderTexture dst, RenderTexture sentinel, RenderTexture decoy)
        {
            cb.Blit(sentinel, decoy);
            cb.Blit(src, dst);
        }

        /// <summary>The raw depth of src into dst (same size) through GBufferCopy pass 0, the named global set to the unbound
        /// sentinel first: an identifier that doesn't bind reads -7 (or 0 if it unbinds the global).</summary>
        private static void GiCopyDepth(CommandBuffer cb, Material mat, RenderTargetIdentifier src, RenderTexture dst, RenderTexture unbound)
        {
            cb.SetGlobalTexture(GiIdCopyDepth, unbound);
            cb.SetGlobalTexture(GiIdCopyDepth, src);
            cb.SetRenderTarget(dst);
            cb.DrawProcedural(Matrix4x4.identity, mat, 0, MeshTopology.Triangles, 3);
        }

        /// <summary>The depth of a camera's own target texture, once its render is done (its own material: the texture is set
        /// on the material, as a global can't name a render texture's depth).</summary>
        private static void GiCopyTargetDepth(CommandBuffer cb, Material mat, RenderTexture target, RenderTexture dst)
        {
            mat.SetTexture(GiIdCopyDepth, target, RenderTextureSubElement.Depth);
            cb.SetRenderTarget(dst);
            cb.DrawProcedural(Matrix4x4.identity, mat, 0, MeshTopology.Triangles, 3);
        }

        /// <summary>Share of values at the sentinel (-7: the copy never ran or its source didn't bind) and at exactly 0.</summary>
        private static (float Unwritten, float Zero) GiDepthState(float[] d)
        {
            if (d == null) return (1f, 0f);
            int u = 0, z = 0;
            foreach (var v in d) { if (v <= -6f) u++; else if (v == 0f) z++; }
            return (u / (float)d.Length, z / (float)d.Length);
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

        // The parts the game turns by script, whatever the time of day or the player does: WindMill's blades (WindMill.cs,
        // every frame), TownClock's hands (TownClock.cs, from the time of day) and TelephoneBox's rotatingProp (the car keys,
        // TelephoneBox.cs:94). Found by the components' own fields, so the static parts (tower, clock face, booth) stay in.
        private static readonly Dictionary<Transform, string> _giMoving = new Dictionary<Transform, string>();
        private static readonly FieldInfo GiWindBlade = HarmonyLib.AccessTools.Field(typeof(WindMill), "bladeNonPhysics");
        private static readonly FieldInfo GiWindBody = HarmonyLib.AccessTools.Field(typeof(WindMill), "bladeRigidbody");
        private static readonly FieldInfo[] GiClockHands = new[] { "secondHands", "minuteHands", "hoursHands" }.Select(n => HarmonyLib.AccessTools.Field(typeof(TownClock), n)).ToArray();
        private static readonly FieldInfo GiPhoneProp = HarmonyLib.AccessTools.Field(typeof(TelephoneBox), "rotatingProp");
        private static readonly FieldInfo GiLampLight = HarmonyLib.AccessTools.Field(typeof(LampPost), "light");
        private static readonly FieldInfo GiLampDefault = HarmonyLib.AccessTools.Field(typeof(LampPost), "defaultLightIntensity");
        private static readonly FieldInfo GiDynAwake = HarmonyLib.AccessTools.Field(typeof(DynamicLight), "bAwake");

        private static void GiFindMoving()
        {
            _giMoving.Clear();
            void Add(Transform t, string why) { if (t && !_giMoving.ContainsKey(t)) _giMoving[t] = why; }
            foreach (var w in UnityEngine.Object.FindObjectsOfType<WindMill>(true))
            {
                Add(GiWindBlade?.GetValue(w) as Transform, "WindMill blade");
                if (GiWindBody?.GetValue(w) is Rigidbody b && b) Add(b.transform, "WindMill blade");
            }
            foreach (var c in UnityEngine.Object.FindObjectsOfType<TownClock>(true))
                foreach (var f in GiClockHands)
                    if (f?.GetValue(c) is Transform[] hands) foreach (var h in hands) Add(h, "TownClock hand");
            foreach (var p in UnityEngine.Object.FindObjectsOfType<TelephoneBox>(true)) Add(GiPhoneProp?.GetValue(p) as Transform, "TelephoneBox rotating prop");
        }

        /// <summary>Why a transform moves at run time, by the components on it and up its parents (the first match from the
        /// object up), or null: a mover of the bake's filter (world-representation.md 1.4) or a part the game animates.</summary>
        private static string GiMover(Transform from)
        {
            for (var t = from; t; t = t.parent)
            {
                if (t.GetComponent<PlayerCharacter>()) return "character";
                if (t.GetComponent<PlayerVehicle>()) return "vehicle";
                if (t.GetComponent<DynamicObject>() || t.GetComponent<WorldDynamicObject>()) return "dynamic object";
                var body = t.GetComponent<Rigidbody>();
                if (body && !body.isKinematic) return "physics body";
                if (t.GetComponent<VanishComponent>()) return "vanish";
                if (t.GetComponent<PlayerVisibilityRenderer>()) return "player visibility";
                if (_giMoving.TryGetValue(t, out var why)) return "animated (" + why + ")";
                if (t.GetComponent<Animator>()) return "animated (Animator)";
            }
            return null;
        }

        /// <summary>What a renderer is by its components (see GiMover); layers are separate.</summary>
        private static string GiKind(Renderer r)
        {
            if (r is ParticleSystemRenderer || r is TrailRenderer || r is LineRenderer) return "effect";
            var m = GiMover(r.transform);
            if (m != null) return m;
            if (r.gameObject.name.IndexOf("Cone", StringComparison.OrdinalIgnoreCase) >= 0) return "cone (light fake?)";
            if (r is SkinnedMeshRenderer) return "skinned";
            if (r is MeshRenderer) return "static mesh";
            return r.GetType().Name;
        }

        /// <summary>Null when the draft filter keeps the renderer, else why it's dropped. Static meshes on the static layers
        /// only: skinned meshes follow a rig (characters, clothes), animated parts move by themselves, and both would put
        /// a moment's pose into the capture and the hash.</summary>
        private static string GiDrop(Renderer r, out string kind)
        {
            kind = GiKind(r);
            string layer = LayerMask.LayerToName(r.gameObject.layer);
            if (!GiStaticLayers.Contains(layer)) return "layer " + (layer.Length > 0 ? layer : r.gameObject.layer.ToString());
            return kind == "static mesh" ? null : kind;
        }

        /// <summary>True when the renderer is part of a prop that breaks in play (DestructibleStaticProp swaps in a physics
        /// copy and destroys itself; Fence destroys itself), so it can be gone from a later pass without any day/night cause.</summary>
        private static bool GiBreakable(Transform from)
        {
            for (var t = from; t; t = t.parent)
                if (t.GetComponent<DestructibleStaticProp>() || t.GetComponent<Fence>()) return true;
            return false;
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
            // P1 split: the share of texels over a Terrain component, the map's coverage there (meshes on top of it only:
            // the instanced terrain itself doesn't draw) and elsewhere; the Terrains' flags; the coverage over them with
            // drawInstanced off for one render (village only, -1 when not tried).
            public float TerrainShare = -1f, CovTerrain = -1f, CovOff = -1f, CovTerrainPlain = -1f;
            public string TerrainFlags = "";
            public string DefPath;
            public float DefGeometry = -1f, DefRt0Lost = -1f, DefRt2Lost = -1f, AlbedoDiff = float.NaN;
            // P3 per depth route (GiTopRoutes): unwritten (sentinel) and zero shares, geometry, the height error's median,
            // p90 and median read upside down; Best the route the check judges (-1: none written).
            public float[] DzLost = new float[GiTopRoutes.Length], DzZero = new float[GiTopRoutes.Length], DzGeo = new float[GiTopRoutes.Length];
            public float[] DzDiff = new float[GiTopRoutes.Length], DzP90 = new float[GiTopRoutes.Length], DzFlip = new float[GiTopRoutes.Length];
            public int Best = -1;
            public float DefDepthLost => Best >= 0 ? DzLost[Best] : 1f;
            public float HeightDiff => Best >= 0 ? DzDiff[Best] : float.NaN;
        }

        // The top-down deferred camera's depth routes (indices into GiDepthRoutes; it has no depth texture mode, so no
        // _CameraDepthTexture route).
        private static readonly int[] GiTopRoutes = { 0, 1, 3 };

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
            GiFindMoving();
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
            var dz = GiTopRoutes.Select(k => GiRt(GiRes, GiRes, 0, RenderTextureFormat.RFloat, "deferred depth, " + GiDepthRoutes[k])).ToArray();
            var magenta = GiRt(4, 4, 0, RenderTextureFormat.ARGB32, "unbound colour sentinel (magenta)");
            var decoy = GiRt(4, 4, 0, RenderTextureFormat.ARGB32, "decoy");
            var unbound = GiRt(GiRes, GiRes, 0, RenderTextureFormat.RFloat, "unbound depth sentinel");
            GiClear(magenta, Color.magenta); GiClear(unbound, GiSentinel);
            var copyShader = GiCopyShader();
            var copyMat = GiMaterial(copyShader, "top-down depth copy");
            var copyMatT = GiMaterial(copyShader, "top-down target depth copy");
            dc.targetTexture = dTarget;
            // At AfterGBuffer: RT0 and RT2 (guarded Blits), depth route 0; the G-buffer's targets put back after.
            var dcb = new CommandBuffer { name = "GO gi-b top-down G-buffer copies" };
            _giCbs.Add(dcb);
            GiBlitGuarded(dcb, BuiltinRenderTextureType.GBuffer0, d0, magenta, decoy);
            GiBlitGuarded(dcb, BuiltinRenderTextureType.GBuffer2, d2, magenta, decoy);
            if (copyMat) GiCopyDepth(dcb, copyMat, BuiltinRenderTextureType.ResolvedDepth, dz[0], unbound);
            dcb.SetRenderTarget(GiGBufferMrt, BuiltinRenderTextureType.CameraTarget);
            dc.AddCommandBuffer(CameraEvent.AfterGBuffer, dcb);
            // At BeforeReflections: depth route 1 (where the mod's own passes read ResolvedDepth); the camera target put back.
            var dcbR = new CommandBuffer { name = "GO gi-b top-down depth at BeforeReflections" };
            _giCbs.Add(dcbR);
            if (copyMat) GiCopyDepth(dcbR, copyMat, BuiltinRenderTextureType.ResolvedDepth, dz[1], unbound);
            dcbR.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);
            dc.AddCommandBuffer(CameraEvent.BeforeReflections, dcbR);
            // After the render: the target's own depth (route 3), run by GiOneTile right after the render.
            CommandBuffer dcbT = null;
            if (copyMatT)
            {
                dcbT = new CommandBuffer { name = "GO gi-b top-down target depth" };
                _giCbs.Add(dcbT);
                GiCopyTargetDepth(dcbT, copyMatT, dTarget, dz[2]);
            }
            Info($"gi-b T8: the near-ortho deferred camera's depth by {string.Join(", ", GiTopRoutes.Select(k => GiDepthRoutes[k]))}; " +
                 (copyMat ? "through the mod's GBufferCopy shader" : "the mod's GBufferCopy shader is missing from this build's bundle (rebuild Shaders/Built): no depth routes"));

            var results = new List<GiTileResult>();
            foreach (var t in GiTiles)
            {
                GiTileResult r = null;
                yield return Guard($"gi-b T8 tile {t.Name}", GiOneTile(t, oc, dc, albedo, height, d0, d2, dz, dcbT, mask, hs, combined, originals, x => r = x), 140f);
                if (r != null) results.Add(r);
                yield return null;
            }

            var v = results.FirstOrDefault(r => r.Name == "village");
            // P1, split: the meshes (every texel away from the Terrain components) and the terrain (the texels over them).
            var offTiles = results.Where(r => r.TerrainShare >= 0f && r.TerrainShare < 0.99f).ToList();
            Check("gi-b T8/P1: every tile renders top-down (forward and the height pass), CPU ms logged, and away from the Terrain components (meshes only, " +
                  "terrain LOD 1 and 2 included) every tile's height map covers 99% of its texels",
                  results.Count == GiTiles.Length && (!hs || (offTiles.Count > 0 && offTiles.All(r => r.CovOff >= 0.99f))),
                  string.Join("; ", results.Select(r => $"{r.Name}: forward {r.FwdMs[1]:0.0} ms, height {r.HeightMs[1]:0.0} ms, deferred {r.DefMs:0.0} ms, " +
                                                        $"{(1f - r.TerrainShare):P1} of the texels away from Terrain components, covered {(r.TerrainShare >= 0.999f ? "(none there)" : r.CovOff.ToString("P1"))}; " +
                                                        $"land {r.Land:P1}")));
            var onTiles = results.Where(r => r.TerrainShare > 0.01f).ToList();
            string gap = string.Join("; ", onTiles.Select(r => $"{r.Name}: {r.TerrainShare:P1} of the texels over {r.Terrains} Terrain ({r.TerrainFlags}), " +
                                                               $"covered by meshes on top {r.CovTerrain:P1}, so {(1f - r.CovTerrain) * r.TerrainShare:P1} of the tile waits on the stamp" +
                                                               (r.CovTerrainPlain >= 0f ? $"; with drawInstanced off for one render, covered {r.CovTerrainPlain:P1}" : "")));
            Info($"gi-b T8/P1 terrain: {(onTiles.Count == 0 ? "no tile over a Terrain component" : gap)}");
            if (hs && onTiles.Count > 0)
                Skip("gi-b T8/P1 terrain: the height map covers the texels over the Terrain components (the real terrain near players, LOD 0)",
                     "waiting on the terrain stamp from the heightmap, designed, not built: the terrain draws instanced (WobblyTerrain.cs:442) and a replacement " +
                     $"shader can't draw it; uncovered now {string.Join(", ", onTiles.Select(r => $"{r.Name} {(1f - r.CovTerrain) * r.TerrainShare:P1}"))} of the tile (gi-b T8/P1 terrain line)");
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
            // P3: judged on the route whose heights fit best (the log has every route); the bake reads depth the same way.
            string Routes(GiTileResult r) => string.Join(", ", Enumerable.Range(0, GiTopRoutes.Length).Select(k =>
                $"{GiDepthRoutes[GiTopRoutes[k]]}: unwritten {r.DzLost[k]:P1}, median {r.DzDiff[k]:0.00} m (p90 {r.DzP90[k]:0.00}, upside down {r.DzFlip[k]:0.00})"));
            Check("gi-b T8/P3: a near-ortho perspective camera 50 km up renders deferred, its G-buffer copies hold the village tile (RT0 and RT2 copied, depth " +
                  "written by one route or more, geometry on half the texels), and that depth gives the height map's heights the same way up (median within 1 m)",
                  v != null && v.DefPath == "DeferredShading" && v.DefRt0Lost < 0.01f && v.DefRt2Lost < 0.01f && v.Best >= 0 && v.DefDepthLost < 0.01f && v.DefGeometry >= 0.5f && v.HeightDiff <= 1f,
                  string.Join("; ", results.Select(r => $"{r.Name}: path {r.DefPath}, RT0 unwritten {r.DefRt0Lost:P1}, RT2 unwritten {r.DefRt2Lost:P1}; " +
                                                        $"best depth route {(r.Best >= 0 ? GiDepthRoutes[GiTopRoutes[r.Best]] : "none")}, geometry {r.DefGeometry:P1}; " +
                                                        $"height against the map by route: {Routes(r)}; forward albedo against RT0 {r.AlbedoDiff:0.000}")));
        }

        private IEnumerator GiOneTile((string Name, int Ix, int Iz) t, Camera oc, Camera dc, RenderTexture albedo, RenderTexture height, RenderTexture d0, RenderTexture d2,
                                      RenderTexture[] dz, CommandBuffer dzAfter, int mask, Shader hs, HashSet<Renderer> combined, HashSet<Renderer> originals,
                                      Action<GiTileResult> done)
        {
            var res = new GiTileResult { Name = t.Name };
            float x0 = GiGridOrigin + t.Ix * GiTileSize, z0 = GiGridOrigin + t.Iz * GiTileSize;
            float cx = x0 + 0.5f * GiTileSize, cz = z0 + 0.5f * GiTileSize;
            var rect = new Rect(x0, z0, GiTileSize, GiTileSize);
            oc.transform.SetPositionAndRotation(new Vector3(cx, 1000f, cz), Quaternion.Euler(90f, 0f, 0f));
            dc.transform.SetPositionAndRotation(new Vector3(cx, GiFarY, cz), Quaternion.Euler(90f, 0f, 0f));
            var terrains = Terrain.activeTerrains.Where(tr => tr && tr.terrainData && new Rect(tr.GetPosition().x, tr.GetPosition().z, tr.terrainData.size.x, tr.terrainData.size.z).Overlaps(rect)).ToList();
            res.Terrains = terrains.Count;
            res.TerrainFlags = string.Join(", ", terrains.Select(tr => $"'{tr.name}' drawInstanced {tr.drawInstanced}, drawHeightmap {tr.drawHeightmap}"));
            // The texels over a Terrain component's rectangle (row 0 the tile's south edge, as the readback stores the camera's
            // image: its up is +z). The tiles here lie wholly inside one 500 m Terrain or outside all, so this doesn't hang on it.
            int n = GiRes, nn = n * n;
            var onTerrain = new bool[nn];
            foreach (var tr in terrains)
            {
                var tp = tr.GetPosition(); var ts = tr.terrainData.size;
                int xa = Mathf.Clamp(Mathf.FloorToInt((tp.x - x0) / GiTileSize * n), 0, n), xb = Mathf.Clamp(Mathf.CeilToInt((tp.x + ts.x - x0) / GiTileSize * n), 0, n);
                int ya = Mathf.Clamp(Mathf.FloorToInt((tp.z - z0) / GiTileSize * n), 0, n), yb = Mathf.Clamp(Mathf.CeilToInt((tp.z + ts.z - z0) / GiTileSize * n), 0, n);
                for (int y = ya; y < yb; y++) for (int x = xa; x < xb; x++) onTerrain[y * n + x] = true;
            }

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
            // The terrain gap's cause, tried once at the village: the same height render with the Terrains drawn the classic way
            // (drawInstanced off for one frame and one render, put back right after; the game sets it on at load).
            float[] hPlain = null;
            var inst = terrains.Where(tr => tr.drawInstanced).ToList();
            if (hs && height && t.Name == "village" && inst.Count > 0)
            {
                bool back = false;
                void Undo() { if (back) return; back = true; foreach (var tr in inst) if (tr) tr.drawInstanced = true; }
                _restore.Add(Undo);
                try
                {
                    foreach (var tr in inst) tr.drawInstanced = false;
                    yield return null;
                    oc.targetTexture = height;
                    GiRenderTop(oc, 4f, false, hs);
                    oc.targetTexture = null;
                }
                finally { Undo(); }
                yield return GiReadF(height, a => hPlain = a);
                yield return null;
            }
            // The deferred near-ortho capture at Ultra's lodBias 4: RT0 and RT2 cleared to magenta, each depth route to the
            // sentinel, first; the target's own depth copied right after the render.
            GiClear(d0, Color.magenta); GiClear(d2, Color.magenta);
            foreach (var z in dz) GiClear(z, GiSentinel);
            res.DefMs = GiRenderTop(dc, 4f, false, null);
            if (dzAfter != null) Graphics.ExecuteCommandBuffer(dzAfter);
            res.DefPath = dc.actualRenderingPath.ToString();
            var gzs = new float[dz.Length][];
            var jobs = new List<(RenderTexture Rt, TextureFormat Fmt, Action<AsyncGPUReadbackRequest, bool> Take)>
            {
                (d0, TextureFormat.RGBA32, (r, ok) => g0 = ok ? r.GetData<Color32>().ToArray() : null),
                (d2, TextureFormat.RGBA32, (r, ok) => g2 = ok ? r.GetData<Color32>().ToArray() : null),
            };
            for (int k = 0; k < dz.Length; k++) { int kk = k; jobs.Add(GiJobF(dz[k], a => gzs[kk] = a)); }
            yield return GiReadBatch(jobs);

            float H(float[] a, int i) => a == null || a[i] < 1f ? float.NaN : a[i] - 20000f;   // the map stores height + 20000, 0 = nothing
            // P1: coverage and land, over the Terrain components and away from them.
            var h4 = heights[1];
            if (h4 != null)
            {
                int cov = 0, land = 0, on = 0, covOn = 0, covOnPlain = 0;
                for (int i = 0; i < nn; i++)
                {
                    if (onTerrain[i]) { on++; if (hPlain != null && !float.IsNaN(H(hPlain, i))) covOnPlain++; }
                    float hv = H(h4, i);
                    if (float.IsNaN(hv)) continue;
                    cov++;
                    if (hv > 1f) land++;
                    if (onTerrain[i]) covOn++;
                }
                res.Coverage = cov / (float)nn; res.Land = land / (float)nn;
                res.TerrainShare = on / (float)nn;
                res.CovTerrain = on > 0 ? covOn / (float)on : -1f;
                res.CovOff = on < nn ? (cov - covOn) / (float)(nn - on) : -1f;
                if (hPlain != null && on > 0) res.CovTerrainPlain = covOnPlain / (float)on;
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

            // P3: the deferred capture against the forward maps, per depth route. The eye depth (reversed Z: 1 at near, 0 at
            // far) is the distance down from the camera, so the height is GiFarY minus it; at near 49,300 and far 50,200 a
            // 24-bit depth resolves well under a millimetre.
            int lost0 = 0, lost2 = 0;
            for (int i = 0; i < nn; i++)
            {
                if (g0 != null && g0[i].r == 255 && g0[i].g == 0 && g0[i].b == 255) lost0++;
                if (g2 != null && g2[i].r == 255 && g2[i].g == 0 && g2[i].b == 255) lost2++;
            }
            res.DefRt0Lost = g0 == null ? 1f : lost0 / (float)nn;
            res.DefRt2Lost = g2 == null ? 1f : lost2 / (float)nn;
            float[] bestDh = null;
            for (int k = 0; k < dz.Length; k++)
            {
                var gz = gzs[k];
                var st = GiDepthState(gz);
                res.DzLost[k] = st.Unwritten; res.DzZero[k] = st.Zero;
                res.DzDiff[k] = res.DzP90[k] = res.DzFlip[k] = float.NaN;
                if (gz == null) continue;
                int nGeo = 0;
                var dh = new float[nn];
                for (int i = 0; i < nn; i++)
                {
                    dh[i] = float.NaN;
                    float raw = gz[i];
                    if (raw <= -6f) continue;
                    float z = GiEyeDepth(raw, dc.nearClipPlane, dc.farClipPlane);
                    if (z >= dc.farClipPlane - 1f) continue;
                    dh[i] = GiFarY - z;
                    nGeo++;
                }
                res.DzGeo[k] = nGeo / (float)nn;
                if (h4 == null) continue;
                var direct = new List<float>(); var flipped = new List<float>();
                for (int y = 0; y < n; y += 2)
                    for (int x = 0; x < n; x += 2)
                    {
                        int i = y * n + x, j = (n - 1 - y) * n + x;
                        float hm = H(h4, i);
                        if (float.IsNaN(hm)) continue;
                        if (!float.IsNaN(dh[i])) direct.Add(Mathf.Abs(dh[i] - hm));
                        if (!float.IsNaN(dh[j])) flipped.Add(Mathf.Abs(dh[j] - hm));
                    }
                var sd = GiStats(direct);
                res.DzDiff[k] = sd.Median; res.DzP90[k] = sd.P90;
                res.DzFlip[k] = GiStats(flipped).Median;
                if (st.Unwritten < 0.01f && sd.N > 0 && (res.Best < 0 || !(res.DzDiff[res.Best] <= sd.Median))) { res.Best = k; bestDh = dh; }
            }
            res.DefGeometry = res.Best >= 0 ? res.DzGeo[res.Best] : -1f;
            if (bestDh != null && fwd != null && g0 != null)
            {
                double ad = 0; int an = 0;
                for (int y = 0; y < n; y += 2)
                    for (int x = 0; x < n; x += 2)
                    {
                        int i = y * n + x;
                        if (float.IsNaN(bestDh[i]) || (h4 != null && float.IsNaN(H(h4, i)))) continue;
                        ad += (Mathf.Abs(fwd[i].r - g0[i].r) + Mathf.Abs(fwd[i].g - g0[i].g) + Mathf.Abs(fwd[i].b - g0[i].b)) / (3.0 * 255.0);
                        an++;
                    }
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
                 $"Terrain components over it {res.Terrains}{(res.Terrains > 0 ? $" ({res.TerrainFlags})" : "")}; texels changed between lodBias 1 and 8 (over 0.5 m) {res.LodChanged:P2}");
            Info($"gi-b T8 {t.Name} P1 coverage: {res.TerrainShare:P1} of the texels over a Terrain component, covered {(res.CovTerrain >= 0f ? res.CovTerrain.ToString("P1") : "-")} there " +
                 $"(meshes on top: roads, buildings; the instanced terrain itself draws nothing under the replacement shader); away from them {(res.CovOff >= 0f ? res.CovOff.ToString("P1") : "- (no such texels)")}" +
                 (res.CovTerrainPlain >= 0f ? $"; with drawInstanced off for one render the Terrain texels are covered {res.CovTerrainPlain:P1}" : ""));
            Info($"gi-b T8 {t.Name} P2: {res.Eligible} LODGroups inside ({res.Full} with every level drawable; {res.GroupsOff} disabled, HLOD combined showing); drawn LOD at lodBias 1: {Hist(0)}; 4: {Hist(1)}; 8: {Hist(2)}; " +
                 $"of the {res.Full}, the formula with lodBias predicts {string.Join("/", res.MatchBias)}, without {string.Join("/", res.MatchPlain)}" + (misses.Count > 0 ? $"; neither: {string.Join("; ", misses)}" : ""));
            Info($"gi-b T8 {t.Name} P3: deferred path {res.DefPath}, RT0 unwritten {res.DefRt0Lost:P2}, RT2 unwritten {res.DefRt2Lost:P2} (magenta: the Blit's source didn't bind); " +
                 "height from the depth against the map (where the map has one), by route: " +
                 string.Join("; ", Enumerable.Range(0, dz.Length).Select(k => $"{GiDepthRoutes[GiTopRoutes[k]]}: unwritten {res.DzLost[k]:P1} (the identifier didn't bind), zero {res.DzZero[k]:P1}, " +
                                                                              $"geometry {res.DzGeo[k]:P1}, median {res.DzDiff[k]:0.00} m, p90 {res.DzP90[k]:0.00} m, upside down {res.DzFlip[k]:0.00} m")) +
                 $"; best {(res.Best >= 0 ? GiDepthRoutes[GiTopRoutes[res.Best]] : "none")}; mean |forward neutral albedo - RT0| there {res.AlbedoDiff:0.000}");
            Info($"gi-b T8 {t.Name} P4: drawn {drawn.Count} of {cands.Count} candidates; by layer: {Tally(cls.Select(c => c.Layer))}; by kind: {Tally(cls.Select(c => c.Kind))}; " +
                 $"HLOD combined {cls.Count(c => combined.Contains(c.R))}, HLOD originals {cls.Count(c => originals.Contains(c.R))}");
            Info($"gi-b T8 {t.Name} P4 vehicles (component or layer) {Listing(cls.Where(c => c.Kind == "vehicle" || vehLayers.Contains(c.Layer)))}");
            Info($"gi-b T8 {t.Name} P4 characters (component or layer) {Listing(cls.Where(c => c.Kind == "character" || chrLayers.Contains(c.Layer)))}");
            Info($"gi-b T8 {t.Name} P4 physics props (DynamicObject, WorldDynamicObject or a moving Rigidbody) {Listing(cls.Where(c => c.Kind == "dynamic object" || c.Kind == "physics body"), 15)}");
            Info($"gi-b T8 {t.Name} P4 other movers and fakes: vanish, player-visibility (telephone-box interiors), cones, effects, skinned {Listing(cls.Where(c => c.Kind == "vanish" || c.Kind == "player visibility" || c.Kind.StartsWith("cone") || c.Kind == "effect" || c.Kind == "skinned"), 12)}");
            var animated = cls.Where(c => c.Kind.StartsWith("animated")).ToList();
            Info($"gi-b T8 {t.Name} P4 animated parts (WindMill blades, TownClock hands, TelephoneBox props, under an Animator), {animated.Count} by kind and name: " +
                 string.Join(", ", animated.GroupBy(c => $"{c.Kind} '{Regex.Replace(c.R.gameObject.name, @"[\s_]*(\(\d+\)|\d+)$", "")}'")
                     .OrderByDescending(g => g.Max(c => c.R.bounds.size.magnitude)).Take(15).Select(g => $"{g.Key} {g.Count()} (largest {g.Max(c => c.R.bounds.size.magnitude):0.0} m)")));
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
            if (hPlain != null)
                SavePng(file + "-height-terrain-not-instanced", n, n, Enumerable.Range(0, nn).Select(i =>
                {
                    float hv = H(hPlain, i);
                    return float.IsNaN(hv) ? new Color32(255, 0, 255, 255) : (Color32)new Color(Mathf.Clamp01((hv + 20f) / 500f), Mathf.Clamp01((hv + 20f) / 500f), Mathf.Clamp01((hv + 20f) / 500f), 1f);
                }).ToArray());
            if (res.Best >= 0 && gzs[res.Best] != null)
            {
                // The best route's heights, on the map's scale (magenta: no geometry), to set beside the height map.
                var gz = gzs[res.Best];
                SavePng(file + "-height-from-deferred-depth", n, n, gz.Select(raw =>
                {
                    float z = raw <= -6f ? float.PositiveInfinity : GiEyeDepth(raw, dc.nearClipPlane, dc.farClipPlane);
                    if (z >= dc.farClipPlane - 1f) return new Color32(255, 0, 255, 255);
                    float g = Mathf.Clamp01((GiFarY - z + 20f) / 500f);
                    return (Color32)new Color(g, g, g, 1f);
                }).ToArray());
            }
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

        /// <summary>One record: the text hashed two ways (Renderer.bounds, mesh bounds through the transform), whether the
        /// draft filter keeps it and why not, the object it came from (to tell, later, whether it's been destroyed) and
        /// whether it's part of a prop that breaks in play.</summary>
        private sealed class GiRec { public string Rb, Mb, Drop; public bool Kept, Breakable; public Component Obj; }

        private sealed class GiSnap
        {
            public readonly Dictionary<string, List<GiRec>> Chunks = new Dictionary<string, List<GiRec>>();
            public readonly Dictionary<string, List<GiRec>> Extras = new Dictionary<string, List<GiRec>>();
            public readonly Dictionary<string, Scene> Scenes = new Dictionary<string, Scene>();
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

        /// <summary>A light's intensity as authored, whatever the time of day the scene loaded at: LampPost fades its light
        /// up from 0 at night (LampPost.cs FadeLight) and DynamicLight re-reads the light's value whenever the chunk manager
        /// enables it, so the light's current value isn't stable, nor is DynamicLight's before its Awake (0 for a lamp that
        /// never lit). So: the LampPost's defaultLightIntensity (read in its Awake, before any fade), else DynamicLight's
        /// actualIntensity once it's awake (read in its Awake), else the light's own (a light that never woke is untouched).</summary>
        private static (float Value, string From) GiAuthoredIntensity(Light l)
        {
            for (var t = l.transform; t; t = t.parent)
            {
                var lp = t.GetComponent<LampPost>();
                if (lp && GiLampLight?.GetValue(lp) as Light == l && GiLampDefault?.GetValue(lp) is float d && d > 0f) return (d, "LampPost");
            }
            var dl = l.GetComponent<DynamicLight>();
            if (dl && GiDynAwake?.GetValue(dl) is bool awake && awake && GiDynActual?.GetValue(dl) is float a) return (a, "DynamicLight");
            return (l.intensity, "light");
        }

        /// <summary>r7-bake.md 3.3's records for one scene, active or not: per renderer the path, name, mesh name, vertex and
        /// sub-mesh counts and layer, with its bounds rounded to 5 cm two ways (Renderer.bounds, and the mesh's own bounds through
        /// the transform, which doesn't depend on the object being active); per light its path, type, range, spot angle, colour,
        /// authored intensity (GiAuthoredIntensity) and position. A light on a mover (GiMover) is left out as its renderers are.</summary>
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
                    string drop = GiDrop(r, out _);
                    list.Add(new GiRec
                    {
                        Rb = head + "|" + GiR5(r.bounds),
                        Mb = head + "|" + (local.HasValue ? GiR5(GiWorldAabb(local.Value, r.transform.localToWorldMatrix)) : "-"),
                        Kept = drop == null, Drop = drop, Obj = r, Breakable = GiBreakable(r.transform),
                    });
                }
                foreach (var l in root.GetComponentsInChildren<Light>(true))
                {
                    if (!l) continue;
                    var inten = GiAuthoredIntensity(l);
                    var c = l.color; var p = l.transform.position;
                    string rec = $"L|{GiPath(l.transform)}|{l.type}|{Mathf.RoundToInt(l.range * 20f)}|{Mathf.RoundToInt(l.spotAngle * 10f)}|" +
                                 $"{Mathf.RoundToInt(c.r * 255f)},{Mathf.RoundToInt(c.g * 255f)},{Mathf.RoundToInt(c.b * 255f)}|{Mathf.RoundToInt(inten.Value * 100f)}|" +
                                 $"{Mathf.RoundToInt(p.x * 20f)},{Mathf.RoundToInt(p.y * 20f)},{Mathf.RoundToInt(p.z * 20f)}";
                    string drop = GiMover(l.transform);
                    list.Add(new GiRec { Rb = rec, Mb = rec, Kept = drop == null, Drop = drop == null ? null : "light on " + drop, Obj = l, Breakable = GiBreakable(l.transform) });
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
            GiFindMoving();
            var snap = new GiSnap();
            var over = HolidaySceneOverride.GetStaticOverrideHoliday();
            snap.Holiday = $"H|{WobblyHolidayScriptableObject.GetCurrentHoliday()}|{(over.HasValue ? over.Value.ToString() : "none")}";
            var chunks = new List<Scene>();
            foreach (var c in wm.GetAllLoadedChunks().ToList())
            {
                var sc = wm.GetSceneByChunk(c);
                if (sc.IsValid() && sc.isLoaded && !chunks.Contains(sc)) chunks.Add(sc);
            }
            foreach (var sc in chunks) { snap.Chunks[sc.name] = GiRecords(sc); snap.Scenes[sc.name] = sc; yield return null; }
            foreach (var sc in GiExtraScenes(wm)) { snap.Extras[sc.name] = GiRecords(sc); snap.Scenes[sc.name] = sc; yield return null; }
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

        /// <summary>The records of the given scenes (kept ones only when asked; leaving out those skip names), plus the holiday.</summary>
        private static IEnumerable<string> GiPick(GiSnap s, IEnumerable<string> keys, Dictionary<string, List<GiRec>> part, bool kept, bool mesh, Func<GiRec, bool> skip = null) =>
            keys.SelectMany(k => part[k]).Where(r => (!kept || r.Kept) && (skip == null || !skip(r))).Select(r => mesh ? r.Mb : r.Rb).Concat(new[] { s.Holiday });

        /// <summary>Compares two passes over the scenes in both: per variant (filtered or all, mesh bounds or Renderer.bounds)
        /// the two hashes and, when they differ, the records only in one or the other. skipA leaves records of the first pass
        /// out (breakables destroyed by the second). Returns whether the filtered mesh-bounds hashes match, and the log lines.</summary>
        private static (bool Same, List<string> Lines, List<string> Differ) GiCompare(string tag, string an, string bn, GiSnap a, GiSnap b, Func<GiRec, bool> skipA)
        {
            var chunkKeys = a.Chunks.Keys.Intersect(b.Chunks.Keys).OrderBy(k => k).ToList();
            var extraKeys = a.Extras.Keys.Intersect(b.Extras.Keys).OrderBy(k => k).ToList();
            var lines = new List<string>();
            var differ = new List<string>();
            if (chunkKeys.Count != a.Chunks.Count || chunkKeys.Count != b.Chunks.Count)
                lines.Add($"{tag}: the loaded chunk scenes changed between the passes ({a.Chunks.Count} {an}, {b.Chunks.Count} {bn}, {chunkKeys.Count} in both); only those in both are compared");
            bool same = false;
            foreach (var (kept, mesh) in new[] { (true, true), (true, false), (false, true), (false, false) })
            {
                string label = $"{(kept ? "filtered" : "all renderers")}, {(mesh ? "mesh bounds" : "Renderer.bounds")}";
                IEnumerable<string> Pa(IEnumerable<string> keys, Dictionary<string, List<GiRec>> part) => GiPick(a, keys, part, kept, mesh, skipA);
                IEnumerable<string> Pb(IEnumerable<string> keys, Dictionary<string, List<GiRec>> part) => GiPick(b, keys, part, kept, mesh);
                ulong ca = GiHashOf(Pa(chunkKeys, a.Chunks)), cb = GiHashOf(Pb(chunkKeys, b.Chunks));
                ulong ea = GiHashOf(Pa(extraKeys, a.Extras)), eb = GiHashOf(Pb(extraKeys, b.Extras));
                string line = $"{tag} {label}: chunks {an} {ca:x16} {bn} {cb:x16} {(ca == cb ? "match" : "DIFFER")}; extras {an} {ea:x16} {bn} {eb:x16} {(ea == eb ? "match" : "DIFFER")}";
                if (ca != cb || ea != eb)
                {
                    var sa = new HashSet<string>(Pa(chunkKeys, a.Chunks).Concat(Pa(extraKeys, a.Extras)));
                    var sb = new HashSet<string>(Pb(chunkKeys, b.Chunks).Concat(Pb(extraKeys, b.Extras)));
                    var onlyA = sa.Where(x => !sb.Contains(x)).ToList();
                    var onlyB = sb.Where(x => !sa.Contains(x)).ToList();
                    line += $"; {onlyA.Count} records only {an}, {onlyB.Count} only {bn}; first {an}: {string.Join(" || ", onlyA.Take(10).Select(x => GiShort(x, 160)))}" +
                            $"; first {bn}: {string.Join(" || ", onlyB.Take(10).Select(x => GiShort(x, 160)))}";
                }
                if (kept && mesh)
                {
                    same = ca == cb && ea == eb;
                    differ = chunkKeys.Where(k => GiHashOf(Pa(new[] { k }, a.Chunks)) != GiHashOf(Pb(new[] { k }, b.Chunks)))
                        .Concat(extraKeys.Where(k => GiHashOf(Pa(new[] { k }, a.Extras)) != GiHashOf(Pb(new[] { k }, b.Extras)))).ToList();
                    if (differ.Count > 0) line += $"; scenes that differ: {string.Join(", ", differ.Take(16))}";
                }
                lines.Add(line);
            }
            return (same, lines, differ);
        }

        private IEnumerator GiHash()
        {
            var wm = UnityEngine.Object.FindObjectOfType<WorldManager>();
            if (!wm) { Skip("gi-b P16", "no WorldManager here"); yield break; }
            if (!ModTime.HasCycle) { Skip("gi-b P16", "no day-night cycle here"); yield break; }
            yield return SetTimeAndWait(90f);
            yield return WaitFor(() => GiPending().Pending == 0, 30f);
            GiSnap day = null, again = null, night = null;
            yield return GiGather(wm, s => day = s);
            void Log(string when, GiSnap s)
            {
                var ck = s.Chunks.Keys.ToList(); var ek = s.Extras.Keys.ToList();
                Info($"gi-b P16 {when}: {ck.Count} chunk scenes ({GiPick(s, ck, s.Chunks, false, true).Count() - 1} records, {GiPick(s, ck, s.Chunks, true, true).Count() - 1} through the draft filter), " +
                     $"{ek.Count} extras ({GiPick(s, ek, s.Extras, false, true).Count() - 1} records, {GiPick(s, ek, s.Extras, true, true).Count() - 1} filtered); holiday {s.Holiday}; " +
                     $"FNV-1a 64 filtered, mesh bounds: chunks {GiHashOf(GiPick(s, ck, s.Chunks, true, true)):x16}, extras {GiHashOf(GiPick(s, ek, s.Extras, true, true)):x16}");
            }
            Log("day (time 90)", day);
            var all = day.Chunks.Values.Concat(day.Extras.Values).SelectMany(x => x).ToList();
            Info("gi-b P16 the draft filter drops, by reason (day): " + string.Join(", ", all.Where(r => !r.Kept).GroupBy(r => r.Drop).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}")));
            Info("gi-b P16 animated parts dropped (day), by kind and name with the largest: " +
                 string.Join(", ", all.Where(r => !r.Kept && r.Drop.StartsWith("animated") && r.Obj is Renderer).Select(r => (R: (Renderer)r.Obj, r.Drop))
                     .Where(x => x.R).GroupBy(x => $"{x.Drop} '{Regex.Replace(x.R.gameObject.name, @"[\s_]*(\(\d+\)|\d+)$", "")}'")
                     .OrderByDescending(g => g.Max(x => x.R.bounds.size.magnitude)).Take(20)
                     .Select(g => $"{g.Key} {g.Count()} ({g.Max(x => x.R.bounds.size.magnitude):0.0} m, e.g. {GiShort(GiPath(g.First().R.transform), 60)})")));
            Info("gi-b P16 lights' intensity read from (day): " + string.Join(", ", day.Chunks.Values.Concat(day.Extras.Values).SelectMany(x => x).Where(r => r.Obj is Light l && l)
                     .GroupBy(r => GiAuthoredIntensity((Light)r.Obj).From).Select(g => $"{g.Key} {g.Count()}")));

            // Two day passes 5 s apart (the clock frozen): what moves by itself. The filter must leave none of it in.
            yield return Wait(5f);
            yield return GiGather(wm, s => again = s);
            Log("day again (5 s on, the clock frozen)", again);
            int brokenSoon = day.Chunks.Values.Concat(day.Extras.Values).SelectMany(x => x).Count(r => r.Breakable && !r.Obj);
            var still = GiCompare("gi-b P16 day against day 5 s on", "first", "then", day, again, r => r.Breakable && !r.Obj);
            foreach (var l in still.Lines) Info(l);
            Check("gi-b P16: nothing the draft filter keeps moves by itself: two day passes 5 s apart (the clock frozen) hash the same (filtered, mesh bounds; breakables broken in play set apart)",
                  still.Same, $"{brokenSoon} breakables broken in between; " +
                              (still.Same ? "match" : $"differ in {string.Join(", ", still.Differ.Take(8))}; the records are in the log (what moves there needs a rule)"));

            // By night, 20 s after the change. A breakable prop (DestructibleStaticProp, Fence) destroyed in between was broken
            // in play (a car), not by the night: it's set apart and listed. The hash runs when a chunk loads, with every one whole.
            yield return SetTimeAndWait(225f);
            yield return Wait(20f);
            yield return GiGather(wm, s => night = s);
            Log("night (time 225, 20 s on)", night);
            var broken = day.Chunks.Values.Concat(day.Extras.Values).SelectMany(x => x).Where(r => r.Breakable && !r.Obj).ToList();
            Info($"gi-b P16 breakables destroyed between day and night (broken in play, not by the night; set apart): {broken.Count}" +
                 (broken.Count > 0 ? ": " + string.Join(" || ", broken.Take(8).Select(r => GiShort(r.Mb, 140))) : ""));
            var dn = GiCompare("gi-b P16 day against night", "by day", "by night", day, night, r => r.Breakable && !r.Obj);
            foreach (var l in dn.Lines) Info(l);
            Check("gi-b P16: the content-hash records (filtered, mesh bounds, lights at their authored intensity, the holiday) of the loaded chunk scenes and of the extras " +
                  "hash the same by day and by night, 20 s after the change (breakables broken in play set apart)",
                  dn.Same, $"{day.Chunks.Count} chunk scenes, {day.Extras.Count} extras, {broken.Count} breakables broken in between; " +
                            (dn.Same ? "match" : $"differ in {string.Join(", ", dn.Differ.Take(8))}; the records are in the log"));

            // A real change still shows: a kept static mesh in a chunk moved 25 cm (5 steps of the 5 cm grid), the chunk
            // re-hashed in the same frame, then put back exactly and hashed again.
            GiRec pick = null; string pickScene = null;
            foreach (var kv in night.Chunks.OrderBy(k => k.Key))
            {
                pick = kv.Value.FirstOrDefault(r => r.Kept && r.Obj is MeshRenderer mr && mr && mr.gameObject.activeInHierarchy && !r.Breakable &&
                                                    mr.bounds.size.magnitude > 2f && (mr.gameObject.layer == LayerMask.NameToLayer("World") || mr.gameObject.layer == LayerMask.NameToLayer("Building")));
                if (pick != null) { pickScene = kv.Key; break; }
            }
            if (pick == null) Check("gi-b P16: a kept renderer moved 25 cm changes its chunk's hash", false, "no kept World or Building mesh in the loaded chunks to move");
            else
            {
                var sc = night.Scenes[pickScene];
                var tr = ((Renderer)pick.Obj).transform;
                ulong H() => GiHashOf(GiRecords(sc).Where(r => r.Kept).Select(r => r.Mb).Concat(new[] { night.Holiday }));
                var lp0 = tr.localPosition;
                ulong before, moved, back;
                try
                {
                    before = H();
                    tr.position += new Vector3(0.25f, 0f, 0f);
                    moved = H();
                }
                finally { tr.localPosition = lp0; }
                back = H();
                Check("gi-b P16: a real change still shows: a kept renderer moved 25 cm changes its chunk's hash, and put back it hashes as before",
                      moved != before && back == before, $"'{GiShort(GiPath(tr), 80)}' in {pickScene}: before {before:x16}, moved {moved:x16}, put back {back:x16}");
            }
            Info("gi-b P16: not covered here: the same chunk across two loads (by day and by night: LampPost and DynamicLight state at load), the holiday on and off, " +
                 "before and after MeshCombiner (each needs a scene reload)");
        }

        // ================================================================== T11 and P12: the probe's G-buffer cube

        private sealed class GiCube
        {
            public Vector3 Pos;
            // RT0, RT2, RT3 (the camera target at AfterGBuffer) and GBuffer3 (for the record), per face.
            public readonly Color[][] Rt0 = new Color[6][], Rt2 = new Color[6][], Rt3 = new Color[6][], G3 = new Color[6][];
            public readonly float[][][] Dz = Enumerable.Range(0, GiRouteCount).Select(_ => new float[6][]).ToArray();   // [route][face]
            public readonly float[] Ms = new float[6];
            public int Route = -1;
            public float[][] Depth => Route >= 0 ? Dz[Route] : null;
            public string DepthFrom => Route >= 0 ? GiDepthRoutes[Route] : "none";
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
            _giFaceRt = new RenderTexture[6, GiCopies];
            for (int f = 0; f < 6; f++)
                for (int k = 0; k < GiCopies; k++)
                    _giFaceRt[f, k] = GiRt(GiN, GiN, 0, k < GiCopyDepth0 ? RenderTextureFormat.ARGBHalf : RenderTextureFormat.RFloat, $"probe face {f} copy {k}");
            _giUnboundC = GiRt(4, 4, 0, RenderTextureFormat.ARGBHalf, "unbound colour sentinel");
            _giDecoy = GiRt(4, 4, 0, RenderTextureFormat.ARGBHalf, "decoy");
            _giUnboundD = GiRt(GiN, GiN, 0, RenderTextureFormat.RFloat, "unbound depth sentinel");
            GiClear(_giUnboundC, GiSentinel); GiClear(_giUnboundD, GiSentinel);
            var cs = GiCopyShader();
            _giCopyMat = GiMaterial(cs, "probe depth copy");
            _giCopyMatT = GiMaterial(cs, "probe target depth copy");
            _giCbG = new CommandBuffer { name = "GO gi-b probe G-buffer copies" };
            _giCbR = new CommandBuffer { name = "GO gi-b probe depth at BeforeReflections" };
            _giCbL = new CommandBuffer { name = "GO gi-b probe depth texture copy" };
            _giCbs.Add(_giCbG); _giCbs.Add(_giCbR); _giCbs.Add(_giCbL);
            _giCbT = new CommandBuffer[6];
            for (int f = 0; f < 6; f++) { _giCbT[f] = new CommandBuffer { name = $"GO gi-b probe target depth, face {f}" }; _giCbs.Add(_giCbT[f]); }
            c.AddCommandBuffer(CameraEvent.AfterGBuffer, _giCbG);
            c.AddCommandBuffer(CameraEvent.BeforeReflections, _giCbR);
            c.AddCommandBuffer(CameraEvent.BeforeLighting, _giCbL);
            Info($"gi-b T11: the probe camera: deferred, allowHDR {c.allowHDR}, target {c.targetTexture.format} with a {c.targetTexture.depth}-bit depth; " +
                 $"depth by {string.Join(", ", GiDepthRoutes)}; {(_giCopyMat ? "through the mod's GBufferCopy shader" : "the mod's GBufferCopy shader is missing from this build's bundle (rebuild Shaders/Built): no depth routes")}");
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

        /// <summary>The six faces (or one), two renders a frame, each face's copies cleared to the sentinel first; then read back.
        /// At AfterGBuffer RT0, RT2, RT3 (the camera target) and GBuffer3 by guarded Blits, and depth route 0; route 1 at
        /// BeforeReflections, route 2 at BeforeLighting, route 3 from the target once the face is rendered.</summary>
        private IEnumerator GiCaptureCube(Vector3 pos, int mask, bool zero, GiCube cube, int onlyFace = -1)
        {
            var c = GiProbeCam();
            c.cullingMask = mask;
            c.transform.position = pos;
            cube.Pos = pos;
            var depthTex = new RenderTargetIdentifier(Shader.PropertyToID("_CameraDepthTexture"));
            int inFrame = 0;
            for (int f = 0; f < 6; f++)
            {
                if (onlyFace >= 0 && f != onlyFace) continue;
                c.transform.rotation = Quaternion.LookRotation(GiFaceFwd[f], GiFaceUp[f]);
                _giCbG.Clear();
                GiBlitGuarded(_giCbG, BuiltinRenderTextureType.GBuffer0, _giFaceRt[f, GiCopyRt0], _giUnboundC, _giDecoy);
                GiBlitGuarded(_giCbG, BuiltinRenderTextureType.GBuffer2, _giFaceRt[f, GiCopyRt2], _giUnboundC, _giDecoy);
                GiBlitGuarded(_giCbG, BuiltinRenderTextureType.CameraTarget, _giFaceRt[f, GiCopyRt3], _giUnboundC, _giDecoy);
                GiBlitGuarded(_giCbG, BuiltinRenderTextureType.GBuffer3, _giFaceRt[f, GiCopyG3], _giUnboundC, _giDecoy);
                _giCbR.Clear(); _giCbL.Clear(); _giCbT[f].Clear();
                if (_giCopyMat)
                {
                    GiCopyDepth(_giCbG, _giCopyMat, BuiltinRenderTextureType.ResolvedDepth, _giFaceRt[f, GiCopyDepth0], _giUnboundD);
                    GiCopyDepth(_giCbR, _giCopyMat, BuiltinRenderTextureType.ResolvedDepth, _giFaceRt[f, GiCopyDepth0 + 1], _giUnboundD);
                    GiCopyDepth(_giCbL, _giCopyMat, depthTex, _giFaceRt[f, GiCopyDepth0 + 2], _giUnboundD);
                    GiCopyTargetDepth(_giCbT[f], _giCopyMatT, c.targetTexture, _giFaceRt[f, GiCopyDepth0 + 3]);
                }
                // Put back the targets Unity had at each point: the G-buffer's after AfterGBuffer (its depth resolve and the
                // reflections follow), the camera target after the other two.
                _giCbG.SetRenderTarget(GiGBufferMrt, BuiltinRenderTextureType.CameraTarget);
                _giCbR.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);
                _giCbL.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);
                for (int k = 0; k < GiCopies; k++) GiClear(_giFaceRt[f, k], GiSentinel);
                cube.Ms[f] = GiRenderProbe(c, zero);
                if (_giCopyMat) Graphics.ExecuteCommandBuffer(_giCbT[f]);
                if (++inFrame == 2) { inFrame = 0; yield return null; }
            }
            yield return null;
            var jobs = new List<(RenderTexture Rt, TextureFormat Fmt, Action<AsyncGPUReadbackRequest, bool> Take)>();
            for (int f = 0; f < 6; f++)
            {
                if (onlyFace >= 0 && f != onlyFace) continue;
                int ff = f;
                jobs.Add(GiJobC(_giFaceRt[f, GiCopyRt0], a => cube.Rt0[ff] = a));
                jobs.Add(GiJobC(_giFaceRt[f, GiCopyRt2], a => cube.Rt2[ff] = a));
                jobs.Add(GiJobC(_giFaceRt[f, GiCopyRt3], a => cube.Rt3[ff] = a));
                jobs.Add(GiJobC(_giFaceRt[f, GiCopyG3], a => cube.G3[ff] = a));
                for (int r = 0; r < GiRouteCount; r++) { int rr = r; jobs.Add(GiJobF(_giFaceRt[f, GiCopyDepth0 + r], a => cube.Dz[rr][ff] = a)); }
            }
            yield return GiReadBatch(jobs);
            // Unless the caller judges the routes (the box does, against rays): the route the box found right, else the first
            // with every texel written and not all zero.
            IEnumerable<int> faces = Enumerable.Range(0, 6).Where(f => onlyFace < 0 || f == onlyFace);
            bool Usable(int r) => faces.All(f => cube.Dz[r][f] != null && cube.Dz[r][f].All(v => v > -6f)) && faces.Any(f => cube.Dz[r][f].Any(v => v != 0f));
            if (_giDepthRoute >= 0 && Usable(_giDepthRoute)) cube.Route = _giDepthRoute;
            else cube.Route = Enumerable.Range(0, GiRouteCount).Where(Usable).DefaultIfEmpty(-1).First();
        }

        /// <summary>Per face, the share of texels of copy a that equal copy b's (within 1e-3 on r, g and b): a Blit whose source
        /// didn't bind holds the previous Blit's source.</summary>
        private static string GiSameAs(Color[][] a, Color[][] b)
        {
            return string.Join("/", Enumerable.Range(0, 6).Select(f =>
            {
                if (a[f] == null || b[f] == null) return "-";
                int same = 0;
                for (int i = 0; i < a[f].Length; i++)
                    if (Mathf.Abs(a[f][i].r - b[f][i].r) < 1e-3f && Mathf.Abs(a[f][i].g - b[f][i].g) < 1e-3f && Mathf.Abs(a[f][i].b - b[f][i].b) < 1e-3f) same++;
                return (same / (float)a[f].Length).ToString("0.00");
            }));
        }

        private static string GiUnwrittenC(Color[][] a) => string.Join("/", a.Select(x => x == null ? "-" : (x.Count(c => c.r <= -6f) / (float)x.Length).ToString("0.00")));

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
                        Put(1, c.Rt3[f] == null || c.Rt3[f][i].r <= -6f ? new Color32(255, 0, 255, 255) : GiTone(new Color(Mathf.Max(0f, c.Rt3[f][i].r), Mathf.Max(0f, c.Rt3[f][i].g), Mathf.Max(0f, c.Rt3[f][i].b))));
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
                bool colourCopied = Enumerable.Range(0, 6).All(f => day.Rt0[f] != null && day.Rt2[f] != null && day.Rt3[f] != null &&
                                                                    day.Rt0[f].All(c => c.r > -6f) && day.Rt2[f].All(c => c.r > -6f) && day.Rt3[f].All(c => c.r > -6f));

                // Orientation and depth: every texel against its ray, for every depth route. The route judged is the one whose
                // worst face agrees best as stored (ties to the earlier route).
                var share = new float[GiRouteCount, GiMaps.Length, 6];
                var err = new float[GiRouteCount, 6];
                var state = new (float Unwritten, float Zero)[GiRouteCount];
                int best = -1;
                for (int r = 0; r < GiRouteCount; r++)
                {
                    var st = Enumerable.Range(0, 6).Select(f => GiDepthState(day.Dz[r][f])).ToArray();
                    state[r] = (st.Average(x => x.Unwritten), st.Average(x => x.Zero));
                    for (int f = 0; f < 6; f++)
                        for (int m = 0; m < GiMaps.Length; m++)
                        {
                            var a = GiAgree(day.Dz[r][f], rays[f], GiN, GiMaps[m].Map);
                            share[r, m, f] = a.Share;
                            if (m == 0) err[r, f] = a.MedianErr;
                        }
                    float worst = Enumerable.Range(0, 6).Min(f => share[r, 0, f]);
                    if (state[r].Unwritten < 0.01f && (best < 0 || worst > Enumerable.Range(0, 6).Min(f => share[best, 0, f]))) best = r;
                }
                day.Route = best;
                if (best >= 0 && Enumerable.Range(0, 6).All(f => share[best, 0, f] >= 0.98f)) _giDepthRoute = best;
                string Shares(int r, int m) => string.Join("/", Enumerable.Range(0, 6).Select(f => share[r, m, f].ToString("0.000")));
                Info($"gi-b T11 box: {GiMs(day)}; RT0/RT2/RT3 copies unwritten (the sentinel: the Blit's source didn't bind) per face {GiUnwrittenC(day.Rt0)} | {GiUnwrittenC(day.Rt2)} | {GiUnwrittenC(day.Rt3)}");
                for (int r = 0; r < GiRouteCount; r++)
                    Info($"gi-b T11 box depth, {GiDepthRoutes[r]}: unwritten {state[r].Unwritten:P1} (the identifier didn't bind), zero {state[r].Zero:P1} (nothing there, or unbound); " +
                         "share of texels whose unprojected depth lands on the ray's hit within one texel, per face +X/-X/+Y/-Y/+Z/-Z: " +
                         string.Join("; ", GiMaps.Select((mp, m) => $"{mp.Name} {Shares(r, m)}")) +
                         $"; median error as stored {string.Join("/", Enumerable.Range(0, 6).Select(f => err[r, f].ToString("0.0000")))} m");
                Check("gi-b T11 box: the G-buffer copies at AfterGBuffer (RT0, RT2, RT3 from the camera target) and a depth copy run for a mod camera with a 64x64 target (no sentinel left)",
                      colourCopied && best >= 0,
                      $"RT0/RT2/RT3 unwritten {GiUnwrittenC(day.Rt0)} | {GiUnwrittenC(day.Rt2)} | {GiUnwrittenC(day.Rt3)}; depth routes written: " +
                      string.Join(", ", Enumerable.Range(0, GiRouteCount).Select(r => $"{GiDepthRoutes[r]} {(state[r].Unwritten < 0.01f ? "yes" : $"no ({state[r].Unwritten:P0} unwritten)")}")));
                GiSheet("gib-t11-box-day", day);
                if (!colourCopied) yield break;
                if (best >= 0)
                {
                    int toldUp = Enumerable.Range(0, 6).Count(f => share[best, 1, f] < 0.8f), toldMirror = Enumerable.Range(0, 6).Count(f => share[best, 2, f] < 0.8f);
                    Check("gi-b T11 box: every face's depth (the best route), unprojected, lands where Physics.Raycast hits the box within one texel (98% of texels per face), " +
                          "and the upside-down and mirrored readings fail on 2 faces or more",
                          Enumerable.Range(0, 6).All(f => share[best, 0, f] >= 0.98f) && toldUp >= 2 && toldMirror >= 2,
                          $"route {GiDepthRoutes[best]}: as stored {Shares(best, 0)}; upside down {Shares(best, 1)} (fails on {toldUp}); mirrored {Shares(best, 2)} (fails on {toldMirror}); " +
                          $"transposed {Shares(best, 3)}; the other routes in the log");
                }
                else Check("gi-b T11 box: every face's depth, unprojected, lands where Physics.Raycast hits the box within one texel (98% of texels per face)", false,
                           "no depth route wrote its copy (every one left the sentinel: none of the identifiers bound, or the GBufferCopy shader is missing)");

                // The texels away from any silhouette: the rays through the texel and its four neighbours hit the same collider,
                // so the raster and the ray agree on what's there (run gib-a's normals: 24,575 of 24,576 agree, the one at an
                // edge). The walls' RT3 maximum is taken there, so an emitter's edge texel isn't counted as the wall's.
                bool Inside(GiRays ry, int i)
                {
                    int x = i % GiN, y = i / GiN;
                    if (x == 0 || y == 0 || x == GiN - 1 || y == GiN - 1) return false;
                    var c = ry.Col[i];
                    return c && ry.Col[i - 1] == c && ry.Col[i + 1] == c && ry.Col[i - GiN] == c && ry.Col[i + GiN] == c;
                }

                // Normals, albedo, emission, by the ray's collider (read as stored).
                int nHit = 0, nGood = 0;
                var wallSum = new Color[6]; var wallN = new int[6]; var wallMax3 = new float[6]; var wallMin3 = Enumerable.Repeat(float.MaxValue, 6).ToArray(); var wallIn = new int[6];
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
                        int w = Array.IndexOf(walls, col);
                        if (w >= 0) { wallSum[w] += day.Rt0[f][i]; wallN[w]++; }
                        var g3 = day.Rt3[f][i];
                        float e3 = Mathf.Max(g3.r, Mathf.Max(g3.g, g3.b));
                        int e = emitters.FindIndex(x => x.Col == col);
                        if (e >= 0) { emSum[e] += e3; emN[e]++; }
                        if (w >= 0 && Inside(rays[f], i)) { wallMax3[w] = Mathf.Max(wallMax3[w], e3); wallMin3[w] = Mathf.Min(wallMin3[w], Mathf.Min(g3.r, Mathf.Min(g3.g, g3.b))); wallIn[w]++; }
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

                // P12 by day, and the same +X face with the game's ambient left on, for contrast (on the same texels).
                var amb = new GiCube();
                yield return GiCaptureCube(o, mask, false, amb, 0);
                float WallMean(GiCube cu)
                {
                    float sum = 0f; int k = 0;
                    if (cu.Rt3[0] == null) return float.NaN;
                    for (int i = 0; i < GiN * GiN; i++)
                        if (Array.IndexOf(walls, rays[0].Col[i]) >= 0 && Inside(rays[0], i)) { var g3 = cu.Rt3[0][i]; sum += (g3.r + g3.g + g3.b) / 3f; k++; }
                    return k > 0 ? sum / k : float.NaN;
                }
                bool ldr = wallIn.All(k => k > 0) && wallMin3.All(v => v >= 0.99f);
                string emText = string.Join(", ", emitters.Select((x, e) => $"{x.Label} mean {(emN[e] > 0 ? emSum[e] / emN[e] : float.NaN):0.###} on {emN[e]} texels"));
                string p12 = $"walls' RT3 max {string.Join("/", wallMax3.Select(v => v.ToString("0.0000")))} on {string.Join("/", wallIn)} texels away from the edges; " +
                             $"emitters: {(emitters.Count == 0 ? "none" : emText)}; the +X face's walls read RT3 {WallMean(day):0.0000} zeroed, {WallMean(amb):0.0000} with the game's ambient left on " +
                             $"(ambient {RenderSettings.ambientMode} {C(RenderSettings.ambientSkyColor)}: the zeroing works if the first is 0 and the second isn't)" +
                             (ldr ? "; every wall reads 1.0 or more on every channel: RT3 looks LDR-encoded (exp2(-x): 1 is no light), the probe camera isn't HDR" : "");
                Info($"gi-b P12 day: {p12}");
                Info($"gi-b P12 copies, per face: RT3 (camera target) equal to the RT2 copy on {GiSameAs(day.Rt3, day.Rt2)} of the texels (near 1: the camera target didn't bind); " +
                     $"GBuffer3, for the record: unwritten {GiUnwrittenC(day.G3)} (1: the identifier doesn't bind; under HDR RT3 is the camera target), equal to the RT2 copy on {GiSameAs(day.G3, day.Rt2)}, " +
                     $"equal to the camera target's on {GiSameAs(day.G3, day.Rt3)}");
                Check("gi-b P12 (day): with the ambient zeroed, RT3 (the camera target) at AfterGBuffer is zero on the plain walls (max 0.004 away from the edges) and lit on an emitter (mean 0.05 or more)",
                      wallIn.All(k => k > 0) && wallMax3.All(v => v <= 0.004f) && Enumerable.Range(0, emitters.Count).Any(e => emN[e] > 0 && emSum[e] / emN[e] >= 0.05f), p12);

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
                        if (w >= 0 && Inside(rays[f], i)) nMax3[w] = Mathf.Max(nMax3[w], e3);
                        int e = emitters.FindIndex(x => x.Col == col);
                        if (e >= 0) { nemSum[e] += e3; nemN[e]++; }
                    }
                }
                string p12n = $"walls' RT3 max {string.Join("/", nMax3.Select(v => v.ToString("0.0000")))}; emitters: " +
                              string.Join(", ", emitters.Select((x, e) => $"{x.Label} mean {(nemN[e] > 0 ? nemSum[e] / nemN[e] : float.NaN):0.###}")) + $"; {GiMs(night)}";
                Info($"gi-b P12 night: {p12n}");
                Check("gi-b P12 (night, time 225): with the ambient zeroed, RT3 (the camera target) is still zero on the plain walls (away from the edges) and lit on an emitter",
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
