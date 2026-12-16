// Graphics Overhaul self-test, mode field-prof: where the height field's main-thread time goes (Occlusion.cs), measured part by
// part with the field's own replacement shader, into a scratch target (the field's atlas is left alone). Per place (the village
// and the city):
//  - a tile camera's render, one a frame, timed: nothing in its mask, the Water layer alone, the whole mask over the empty sea,
//    the fine tile cut 1, 2, 4 and 8 a side, the coarse tile the same, the fine tile with the vertex-lit path, with no pixel
//    lights, without the quality writes, and the quality writes alone;
//  - the renderers: a census of the scene (count, the time to find them, LOD groups), those over the fine and the coarse tile;
//  - the same tiles drawn from a command buffer (DrawRenderer per sub-mesh, no camera, no cull): the time to record and to run;
//  - the camera's tile against the command buffer's, read back (how many texels differ, and which way);
//  - the weather volumes' listing, whole and per scene root; the bodies' positions read one by one and in a job;
//  - the camera events that fire for a tile camera.
// Nothing here is a goal: the numbers go to the log (field-prof lines).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using ModdingToolkit;
using Unity.Collections;
using Unity.Jobs;
using Unity.Jobs.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Jobs;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private static double FpMs(long t0) => (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;

        private static string FpStats(List<double> v)
        {
            if (v.Count == 0) return "none";
            var s = v.OrderBy(x => x).ToList();
            return $"median {s[s.Count / 2]:0.000} min {s[0]:0.000} max {s[s.Count - 1]:0.000} (n {s.Count})";
        }

        private struct FpPosJob : IJobParallelForTransform
        {
            public NativeArray<Vector3> Pos;
            public void Execute(int i, TransformAccess t) { Pos[i] = t.position; }
        }

        private int _fpPreCull, _fpPreRender, _fpPostRender;
        private Camera _fpCam;
        private void FpOnPreCull(Camera c) { if (ReferenceEquals(c, _fpCam)) _fpPreCull++; }
        private void FpOnPreRender(Camera c) { if (ReferenceEquals(c, _fpCam)) _fpPreRender++; }
        private void FpOnPostRender(Camera c) { if (ReferenceEquals(c, _fpCam)) _fpPostRender++; }

        private IEnumerator FieldProf()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var sky = ModField("_sky");
            _occF = ModField("_occ");
            var shader = sky != null ? (Shader)sky.GetType().GetProperty("PrecipHeightShader").GetValue(sky) : null;
            Check("field-prof: the mod's height shader is loaded", shader != null);
            if (shader == null) yield break;
            yield return ClearWeather();
            yield return SetTimeAndWait(90f);
            Info($"field-prof: game {Application.version}, {Screen.width}x{Screen.height}, {QualitySettings.names[QualitySettings.GetQualityLevel()]}, " +
                 $"workers {JobsUtility.JobWorkerCount}, cores {SystemInfo.processorCount}, graphics jobs {SystemInfo.graphicsMultiThreaded}");

            var go = new GameObject("GraphicsOverhaulSelfTest field-prof camera") { hideFlags = HideFlags.HideAndDontSave };
            var hc = go.AddComponent<Camera>();
            hc.enabled = false; hc.orthographic = true; hc.renderingPath = RenderingPath.Forward; hc.allowHDR = false; hc.allowMSAA = false;
            hc.useOcclusionCulling = false; hc.depthTextureMode = DepthTextureMode.None; hc.opaqueSortMode = OpaqueSortMode.NoDistanceSort;
            _fpCam = hc;
            var rtA = new RenderTexture(128, 128, 24, RenderTextureFormat.RGFloat) { filterMode = FilterMode.Point, hideFlags = HideFlags.HideAndDontSave };
            var rtB = new RenderTexture(128, 128, 24, RenderTextureFormat.RGFloat) { filterMode = FilterMode.Point, hideFlags = HideFlags.HideAndDontSave };
            rtA.Create(); rtB.Create();
            var mat = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            var cb = new CommandBuffer { name = "field-prof" };
            _restore.Add(() =>
            {
                Camera.onPreCull -= FpOnPreCull; Camera.onPreRender -= FpOnPreRender; Camera.onPostRender -= FpOnPostRender;
                if (go) UnityEngine.Object.Destroy(go);
                rtA.Release(); rtB.Release(); UnityEngine.Object.Destroy(rtA); UnityEngine.Object.Destroy(rtB);
                UnityEngine.Object.Destroy(mat); cb.Release();
            });
            int water = LayerMask.NameToLayer("Water");
            int charMask = 0;
            foreach (var ln in new[] { "Player", "Ragdoll", "Character" }) { int l = LayerMask.NameToLayer(ln); if (l >= 0) charMask |= 1 << l; }

            // ---- who listens to every camera
            {
                string Names(Delegate d) => d == null ? "none" : string.Join(", ", d.GetInvocationList().Select(x => $"{x.Method.DeclaringType?.Name}.{x.Method.Name}"));
                Info($"field-prof: Camera.onPreCull: {Names(Camera.onPreCull)}; onPreRender: {Names(Camera.onPreRender)}; onPostRender: {Names(Camera.onPostRender)}");
            }

            void Setup(Vector2 c, float side, int mask, RenderTexture rt)
            {
                hc.targetTexture = rt; hc.rect = new Rect(0f, 0f, 1f, 1f); hc.aspect = 1f; hc.orthographicSize = 0.5f * side;
                hc.transform.SetPositionAndRotation(new Vector3(c.x, 3000f, c.y), Quaternion.Euler(90f, 0f, 0f));
                hc.nearClipPlane = 0.5f; hc.farClipPlane = 8000f; hc.clearFlags = CameraClearFlags.SolidColor; hc.backgroundColor = Color.clear;
                hc.cullingMask = mask;
            }

            // One render as the field draws a piece: the quality writes round it, the replacement shader by RenderType.
            double Render(Vector2 c, float side, int mask, string tag, float lodBias, bool qual, RenderingPath path, int pixelLights, RenderTexture rt)
            {
                Setup(c, side, mask, rt);
                hc.renderingPath = path;
                long t0 = Stopwatch.GetTimestamp();
                float sd = QualitySettings.shadowDistance, lb = QualitySettings.lodBias; int pl = QualitySettings.pixelLightCount;
                if (qual) { QualitySettings.shadowDistance = 0f; QualitySettings.lodBias = lodBias; }
                if (pixelLights >= 0) QualitySettings.pixelLightCount = pixelLights;
                hc.RenderWithShader(shader, tag);
                if (qual) { QualitySettings.shadowDistance = sd; QualitySettings.lodBias = lb; }
                if (pixelLights >= 0) QualitySettings.pixelLightCount = pl;
                double ms = FpMs(t0);
                hc.renderingPath = RenderingPath.Forward;
                hc.targetTexture = null;
                return ms;
            }

            // ---- the census (once): every renderer, the LOD groups, which renderers a tile would draw
            long c0 = Stopwatch.GetTimestamp();
            var all = UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            double findMs = FpMs(c0);
            c0 = Stopwatch.GetTimestamp();
            var lods = UnityEngine.Object.FindObjectsByType<LODGroup>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            double lodFindMs = FpMs(c0);
            c0 = Stopwatch.GetTimestamp();
            var lodLater = new HashSet<Renderer>();
            var lod0 = new HashSet<Renderer>();
            foreach (var g in lods)
            {
                if (!g) continue;
                var ls = g.GetLODs();
                for (int i = 0; i < ls.Length; i++)
                    foreach (var r in ls[i].renderers) if (r) { if (i == 0) lod0.Add(r); else lodLater.Add(r); }
            }
            lodLater.ExceptWith(lod0);
            double lodMs = FpMs(c0);
            c0 = Stopwatch.GetTimestamp();
            var cand = new List<(Renderer R, Bounds B, int Layer)>();
            int active = 0, shadowOnly = 0, fx = 0, batched = 0, skinned = 0;
            var tagCount = new Dictionary<string, int>();
            foreach (var r in all)
            {
                if (!r || !r.enabled || !r.gameObject.activeInHierarchy || r.forceRenderingOff) continue;
                active++;
                if (r is ParticleSystemRenderer || r is TrailRenderer || r is LineRenderer || r is BillboardRenderer || r is SpriteRenderer) { fx++; continue; }
                if (r.shadowCastingMode == ShadowCastingMode.ShadowsOnly) { shadowOnly++; continue; }
                if (lodLater.Contains(r)) continue;
                if (r.isPartOfStaticBatch) batched++;
                if (r is SkinnedMeshRenderer) skinned++;
                cand.Add((r, r.bounds, r.gameObject.layer));
            }
            double candMs = FpMs(c0);
            Info($"field-prof census: {all.Length} renderers found in {findMs:0.0} ms ({active} on, {fx} effects, {shadowOnly} shadow-only); {lods.Length} LOD groups found in " +
                 $"{lodFindMs:0.0} ms, read in {lodMs:0.0} ms ({lodLater.Count} renderers only in later levels); {cand.Count} candidates ({batched} statically batched, " +
                 $"{skinned} skinned) sorted with their bounds in {candMs:0.0} ms ({1000.0 * candMs / Math.Max(1, active):0.00} us each)");

            // ---- the weather volumes
            {
                c0 = Stopwatch.GetTimestamp();
                var wts = UnityEngine.Object.FindObjectsByType<WeatherTrigger>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
                double wFind = FpMs(c0);
                int roots = 0, found = 0; double rootWorst = 0, rootSum = 0; string worstRoot = "";
                var rootList = new List<GameObject>();
                for (int si = 0; si < SceneManager.sceneCount; si++)
                {
                    var s = SceneManager.GetSceneAt(si);
                    if (!s.isLoaded) continue;
                    rootList.Clear();
                    s.GetRootGameObjects(rootList);
                    foreach (var root in rootList)
                    {
                        roots++;
                        long r0 = Stopwatch.GetTimestamp();
                        found += root.GetComponentsInChildren<WeatherTrigger>(true).Length;
                        double ms = FpMs(r0);
                        rootSum += ms;
                        if (ms > rootWorst) { rootWorst = ms; worstRoot = $"{s.name}/{root.name}"; }
                    }
                }
                var layers = wts.GroupBy(w => LayerMask.LayerToName(w.gameObject.layer)).Select(g => $"{g.Key} {g.Count()}");
                Info($"field-prof weather: FindObjectsByType<WeatherTrigger> {wFind:0.00} ms ({wts.Length}); per root {rootSum:0.00} ms over {roots} roots ({found} found, " +
                     $"worst root {rootWorst:0.00} ms '{worstRoot}'); layers: {string.Join(", ", layers)}");
            }

            // ---- the bodies' positions
            {
                var rbs = UnityEngine.Object.FindObjectsByType<Rigidbody>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Where(r => r).ToArray();
                var trs = rbs.Select(r => r.transform).ToArray();
                var tp = new List<double>(); var rp = new List<double>(); var jb = new List<double>();
                Vector3 sum = default;
                c0 = Stopwatch.GetTimestamp();
                var taa = new TransformAccessArray(trs);
                double build = FpMs(c0);
                var pos = new NativeArray<Vector3>(trs.Length, Allocator.Persistent);
                for (int k = 0; k < 5; k++)
                {
                    c0 = Stopwatch.GetTimestamp();
                    foreach (var t in trs) sum += t.position;
                    tp.Add(FpMs(c0));
                    c0 = Stopwatch.GetTimestamp();
                    foreach (var r in rbs) sum += r.position;
                    rp.Add(FpMs(c0));
                    c0 = Stopwatch.GetTimestamp();
                    new FpPosJob { Pos = pos }.Schedule(taa).Complete();
                    jb.Add(FpMs(c0));
                    yield return null;
                }
                taa.Dispose(); pos.Dispose();
                Info($"field-prof bodies: {rbs.Length}; Transform.position all {FpStats(tp)} ms; Rigidbody.position all {FpStats(rp)} ms; " +
                     $"a transform job all {FpStats(jb)} ms (array built in {build:0.00} ms) [{sum.x:0}]");
            }

            var village = IslandSpots[0];
            var city = IslandSpots.First(s => s.Name == "city");
            foreach (var spot in new[] { village, city })
            {
                yield return MoveTo(spot.Stand);
                yield return Pin(spot.Eye, spot.Look);
                yield return Wait(4f);
                var gcam = ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
                int mask = (gcam ? gcam.cullingMask : ~0) & ~charMask;
                var p = spot.Stand;
                Vector2 fineC = new Vector2((Mathf.Floor(p.x / 32f) + 0.5f) * 32f, (Mathf.Floor(p.z / 32f) + 0.5f) * 32f);
                Vector2 coarseC = new Vector2((Mathf.Floor(p.x / 256f) + 0.5f) * 256f, (Mathf.Floor(p.z / 256f) + 0.5f) * 256f);
                // The piece of a tile cut n a side that holds the stand.
                Vector2 PieceC(Vector2 tc, float side, int n)
                {
                    float ps = side / n, x0 = tc.x - 0.5f * side, z0 = tc.y - 0.5f * side;
                    int i = Mathf.Clamp(Mathf.FloorToInt((p.x - x0) / ps), 0, n - 1), j = Mathf.Clamp(Mathf.FloorToInt((p.z - z0) / ps), 0, n - 1);
                    return new Vector2(x0 + (i + 0.5f) * ps, z0 + (j + 0.5f) * ps);
                }
                var variants = new List<(string Name, Func<double> Run)>
                {
                    ("mask 0, 32 m", () => Render(fineC, 32f, 0, "RenderType", 4f, true, RenderingPath.Forward, -1, rtA)),
                    ("water only, 32 m", () => Render(fineC, 32f, water >= 0 ? 1 << water : 0, "", 4f, true, RenderingPath.Forward, -1, rtA)),
                    ("whole mask over the sea, 32 m", () => Render(fineC + new Vector2(6000f, 0f), 32f, mask, "RenderType", 4f, true, RenderingPath.Forward, -1, rtA)),
                    ("fine n=1", () => Render(fineC, 32f, mask, "RenderType", 4f, true, RenderingPath.Forward, -1, rtA)),
                    ("fine n=2", () => Render(PieceC(fineC, 32f, 2), 16f, mask, "RenderType", 2f, true, RenderingPath.Forward, -1, rtA)),
                    ("fine n=4", () => Render(PieceC(fineC, 32f, 4), 8f, mask, "RenderType", 1f, true, RenderingPath.Forward, -1, rtA)),
                    ("fine n=8", () => Render(PieceC(fineC, 32f, 8), 4f, mask, "RenderType", 0.5f, true, RenderingPath.Forward, -1, rtA)),
                    ("coarse n=1", () => Render(coarseC, 256f, mask, "RenderType", 4f, true, RenderingPath.Forward, -1, rtA)),
                    ("coarse n=2", () => Render(PieceC(coarseC, 256f, 2), 128f, mask, "RenderType", 2f, true, RenderingPath.Forward, -1, rtA)),
                    ("coarse n=4", () => Render(PieceC(coarseC, 256f, 4), 64f, mask, "RenderType", 1f, true, RenderingPath.Forward, -1, rtA)),
                    ("coarse n=8", () => Render(PieceC(coarseC, 256f, 8), 32f, mask, "RenderType", 0.5f, true, RenderingPath.Forward, -1, rtA)),
                    ("fine n=1 vertex-lit", () => Render(fineC, 32f, mask, "RenderType", 4f, true, RenderingPath.VertexLit, -1, rtA)),
                    ("fine n=1 no pixel lights", () => Render(fineC, 32f, mask, "RenderType", 4f, true, RenderingPath.Forward, 0, rtA)),
                    ("fine n=1 no quality writes", () => Render(fineC, 32f, mask, "RenderType", 4f, false, RenderingPath.Forward, -1, rtA)),
                    ("quality writes alone", () =>
                    {
                        long t0 = Stopwatch.GetTimestamp();
                        float sd = QualitySettings.shadowDistance, lb = QualitySettings.lodBias;
                        QualitySettings.shadowDistance = 0f; QualitySettings.lodBias = 0.5f;
                        QualitySettings.shadowDistance = sd; QualitySettings.lodBias = lb;
                        return FpMs(t0);
                    }),
                };
                var times = variants.Select(_ => new List<double>()).ToList();
                _fpPreCull = _fpPreRender = _fpPostRender = 0;
                Camera.onPreCull += FpOnPreCull; Camera.onPreRender += FpOnPreRender; Camera.onPostRender += FpOnPostRender;
                for (int rep = 0; rep < 7; rep++)
                    for (int v = 0; v < variants.Count; v++)
                    {
                        yield return null;
                        times[v].Add(variants[v].Run());
                    }
                Camera.onPreCull -= FpOnPreCull; Camera.onPreRender -= FpOnPreRender; Camera.onPostRender -= FpOnPostRender;
                for (int v = 0; v < variants.Count; v++) Info($"field-prof {spot.Name} camera {variants[v].Name}: {FpStats(times[v])} ms");
                Info($"field-prof {spot.Name}: camera events for the tile camera over {7 * (variants.Count - 1)} renders: pre-cull {_fpPreCull}, pre-render {_fpPreRender}, post-render {_fpPostRender}");

                // ---- the same tiles from a command buffer
                var matTag = new Dictionary<Material, string>();
                var mats = new List<Material>();
                string TagOf(Material m)
                {
                    if (!m) return "";
                    if (!matTag.TryGetValue(m, out var t)) matTag[m] = t = m.GetTag("RenderType", true, "");
                    return t;
                }
                bool Drawn(string t) => t == "Opaque" || t == "TransparentCutout" || t == "TreeOpaque" || t == "TreeBark" || t == "TreeLeaf" || t == "TreeTransparentCutout";
                foreach (var (tc, side, name) in new[] { (fineC, 32f, "fine"), (coarseC, 256f, "coarse") })
                {
                    var rect = new Rect(tc.x - 0.5f * side, tc.y - 0.5f * side, side, side);
                    var gather = new List<double>(); var record = new List<double>(); var exec = new List<double>();
                    int nR = 0, nDraw = 0, nCut = 0;
                    var distinct = new HashSet<Material>();
                    var tags = new Dictionary<string, int>();
                    Setup(tc, side, mask, rtB);
                    var view = hc.worldToCameraMatrix; var proj = hc.projectionMatrix;
                    hc.targetTexture = null;
                    var list = new List<(Renderer R, int Sub)>();
                    for (int rep = 0; rep < 6; rep++)
                    {
                        yield return null;
                        long g0 = Stopwatch.GetTimestamp();
                        list.Clear();
                        nR = 0; nCut = 0;
                        foreach (var cnd in cand)
                        {
                            var b = cnd.B;
                            if (b.max.x < rect.xMin || b.min.x > rect.xMax || b.max.z < rect.yMin || b.min.z > rect.yMax) continue;
                            if ((mask & (1 << cnd.Layer)) == 0) continue;
                            var r = cnd.R;
                            if (!r || !r.enabled || r.forceRenderingOff) continue;
                            nR++;
                            r.GetSharedMaterials(mats);
                            for (int s = 0; s < mats.Count; s++)
                            {
                                string t = TagOf(mats[s]);
                                bool w = cnd.Layer == water;
                                if (!w && !Drawn(t)) continue;
                                if (t.Contains("Cutout") || t == "TreeLeaf") nCut++;
                                list.Add((r, s));
                                if (rep == 0) { distinct.Add(mats[s]); tags[w ? "Water" : t] = tags.TryGetValue(w ? "Water" : t, out int q) ? q + 1 : 1; }
                            }
                        }
                        gather.Add(FpMs(g0));
                        nDraw = list.Count;
                        long r0 = Stopwatch.GetTimestamp();
                        cb.Clear();
                        cb.SetRenderTarget(rtB);
                        cb.ClearRenderTarget(true, true, Color.clear);
                        cb.SetViewProjectionMatrices(view, proj);
                        foreach (var (r, s) in list) cb.DrawRenderer(r, mat, s, 0);
                        record.Add(FpMs(r0));
                        long e0 = Stopwatch.GetTimestamp();
                        Graphics.ExecuteCommandBuffer(cb);
                        exec.Add(FpMs(e0));
                        cb.Clear();
                    }
                    Info($"field-prof {spot.Name} buffer {name} tile: {nR} renderers, {nDraw} draws ({nCut} cut out, drawn solid here), {distinct.Count} materials " +
                         $"({string.Join(", ", tags.Select(kv => $"{(kv.Key == "" ? "untagged" : kv.Key)} {kv.Value}"))}); gather {FpStats(gather)} ms, record {FpStats(record)} ms, " +
                         $"run {FpStats(exec)} ms; per draw {1000.0 * (record.OrderBy(x => x).ElementAt(record.Count / 2) + exec.OrderBy(x => x).ElementAt(exec.Count / 2)) / Math.Max(1, nDraw):0.00} us");

                    // The camera's tile (as the field draws it: the meshes, then the Water layer) against the buffer's.
                    yield return null;
                    double camMs = Render(tc, side, mask, "RenderType", 4f, true, RenderingPath.Forward, -1, rtA);
                    Setup(tc, side, water >= 0 ? 1 << water : 0, rtA);
                    hc.clearFlags = CameraClearFlags.Nothing;
                    hc.RenderWithShader(shader, "");
                    hc.targetTexture = null;
                    var ra = AsyncGPUReadback.Request(rtA, 0, TextureFormat.RGFloat);
                    var rb = AsyncGPUReadback.Request(rtB, 0, TextureFormat.RGFloat);
                    ra.WaitForCompletion(); rb.WaitForCompletion();
                    if (ra.hasError || rb.hasError) { Info($"field-prof {spot.Name} {name}: the readback failed"); continue; }
                    var da = ra.GetData<Vector2>().ToArray(); var db = rb.GetData<Vector2>().ToArray();
                    foreach (bool flip in new[] { false, true })
                    {
                        int same = 0, both0 = 0, onlyCam = 0, onlyBuf = 0, bufHigher = 0, bufLower = 0;
                        for (int y = 0; y < 128; y++)
                            for (int x = 0; x < 128; x++)
                            {
                                float a = da[y * 128 + x].x, bv = db[(flip ? 127 - y : y) * 128 + x].x;
                                if (a == 0f && bv == 0f) { both0++; continue; }
                                if (a == 0f) { onlyBuf++; continue; }
                                if (bv == 0f) { onlyCam++; continue; }
                                if (Mathf.Abs(a - bv) <= 0.25f) same++;
                                else if (bv > a) bufHigher++; else bufLower++;
                            }
                        Info($"field-prof {spot.Name} {name} tile, camera ({camMs:0.00} ms) against buffer{(flip ? " flipped" : "")}: within 0.25 m {same}, both empty {both0}, " +
                             $"only the camera's {onlyCam}, only the buffer's {onlyBuf}, buffer higher {bufHigher}, lower {bufLower} (of 16384)");
                    }
                }
            }
            Unpin();
            Check("field-prof: measured", true);
        }
    }
}
