// Graphics Overhaul self-test, lamp-leak's cause (the owner, 2026-12-16: "that light bleed in buildings is so annoying, i
// wonder if normals aren't calculated properly on the meshes, or there are tiny like 1mm gaps between walls or something").
// In the leakiest view, with the mod's settings:
//   0. which indoor lights leak (each switched off alone against all on), and each one's state as rendered (in the shadowed
//      set or not, its range against the game's, its shadow bias and normal bias);
//   1. real gaps: a depth cube from each leaking light (512 per face, about a point light's shadow map at High), every
//      renderer drawn both sides; texels whose depth lies past the building's bounds see out. Big clusters are openings
//      (windows, doors); clusters one or two texels thin are slivers along seams (the owner's "1mm gaps");
//   2. one-sided walls and what casts: the cube again with front faces only, and as cast in the leaking frame (each
//      renderer's casting mode recorded inside the render: Off out, both sides only where the mod set TwoSided);
//   3. normals: at the leaking pixels, the G-buffer normal against the surface's own (from the depth's neighbours): the
//      share whose G-buffer normal faces the lamp while the surface faces away;
//   4. our settings: the leak with every light of the building shadowed, the reach off, the bias halved, both sides off,
//      the guard off.
// The faces are saved as PNGs beside the shots (yellow slivers, red openings, grey by distance, blue back faces only).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private Camera _lkCubeCam;
        private RenderTexture _lkCubeRt;
        private Texture2D _lkCubeTex;
        private const int LkN = 512;
        private static readonly Quaternion[] LkFaces =
        {
            Quaternion.LookRotation(Vector3.right, Vector3.up), Quaternion.LookRotation(Vector3.left, Vector3.up),
            Quaternion.LookRotation(Vector3.up, Vector3.back), Quaternion.LookRotation(Vector3.down, Vector3.forward),
            Quaternion.LookRotation(Vector3.forward, Vector3.up), Quaternion.LookRotation(Vector3.back, Vector3.up),
        };

        private sealed class LkCubeImg { public int N; public float Far; public float[] D; public Vector3[] Dir, Nrm; }

        private sealed class LkEscape
        {
            public int Escape, Sliver, Opening, SliverComps, OpeningComps, Down;
            public byte[] Class;   // 0 covered, 2 sliver, 3 opening
            public readonly List<(int Area, string Note)> Slivers = new List<(int, string)>();
        }

        private IEnumerator LampLeakCause(LkView view, LkVariant current, Action<LkVariant> apply, float ts0)
        {
            Time.timeScale = ts0;
            Unpin();
            apply(current);
            yield return MoveTo(view.Stand);
            yield return Pin(view.Eye, view.Look);
            yield return Wait(3f);
            Time.timeScale = 0f;
            var cam = G1Cam();
            if (!cam) { Check("lamp-leak cause: player 1 has a camera", false); yield break; }
            var indoor = LkIndoorLights(view.Eye, 60f);
            if (view.Light && !indoor.Contains(view.Light)) indoor.Insert(0, view.Light);
            foreach (var l in indoor) LwAdd(l);
            yield return Frames(3);
            string state = "the mod's settings";

            // ---- 0. which lights leak ----
            var per = new List<(Light L, LkCount C)>();
            IEnumerator PerLight()
            {
                per.Clear();
                foreach (var l in indoor.OrderBy(x => view.Light && x == view.Light ? 0 : 1).ThenBy(x => (x.transform.position - view.Eye).sqrMagnitude).Take(8))
                {
                    LkCount n = null;
                    yield return LkMeasure(cam, new List<Light> { l }, new List<Light> { l }, r => n = r, 0.03f);
                    per.Add((l, n));
                }
            }
            yield return PerLight();
            if (!per.Any(x => x.C != null && x.C.Leak > 0))
            {
                // Nothing leaks with the mod's settings here: diagnose the worst case (every point light physical, no guard, no
                // shadows), so the geometry and the normals are still judged; the shadow parts then say so.
                state = "every point light physical, no guard, no shadows";
                LightSet("PointLampsPhysical", true); _lkLamp.GetType().GetField("Guard").SetValue(_lkLamp, false);
                ModConfig("Lighting", "LampShadows").SetSerializedValue("Off");
                yield return Wait(1.5f);
                yield return PerLight();
            }
            var leaking = per.Where(x => x.C != null && x.C.Leak >= 50).OrderByDescending(x => x.C.Leak).Take(3).ToList();
            if (leaking.Count == 0) leaking = per.Where(x => x.C != null && x.C.Leak > 0).OrderByDescending(x => x.C.Leak).Take(1).ToList();
            Info($"lamp-leak cause {view.Name} ({state}): per light, pixels it lights and of them leaked: " +
                 string.Join("; ", per.Select(x => $"'{WxPath(x.L.transform)}' {x.C?.Lit} lit, {x.C?.Leak} leaked")));
            yield return Shot($"leak-cause-{view.Name}");
            if (leaking.Count == 0) { Skip("lamp-leak cause", $"no light leaks in {view.Name}, even with {state}"); yield break; }

            // The state as rendered (the light watch's records, taken in the hook after every mod hook).
            float k = (float)_lkReach.GetType().GetField("PointReach").GetValue(_lkReach);
            var rows = new List<string>();
            int unshadowed = 0;
            foreach (var (l, c) in leaking)
            {
                _lw.TryGetValue(l.GetInstanceID(), out var r);
                bool shadowed = r != null && r.Sh != LightShadows.None && r.Str > 0f;
                if (!shadowed) unshadowed++;
                rows.Add($"'{WxPath(l.transform)}' at {l.transform.position}: {c.Leak} leaked of {c.Lit} lit; " +
                         (r == null ? "no record" : $"shadowed {(shadowed ? $"yes (strength {r.Str:0.##}, bias {r.Bias:0.###}, normal bias {r.NBias:0.###})" : "no")}, " +
                         $"range {r.R0:0.#} m rendered at {r.RR:0.#} m{(r.RR > r.R0 * 1.01f ? $" (stretched x{r.RR / Mathf.Max(1e-3f, r.R0):0.##} by the reach)" : "")}, " +
                         $"intensity {r.IR:0.##}, culling mask {l.cullingMask}"));
            }
            Info($"lamp-leak cause: leaking lights as rendered: {string.Join("; ", rows)}; guard {_lkLamp.GetType().GetField("Guard").GetValue(_lkLamp)}, point reach x{k}");
            // LampShadows shadows the nearest 16 point lights in view at Ultra; the rest light at the physical scale under the
            // guard, which can't stop light through a wall under the same roof.
            if (state == "the mod's settings")
                Check("lamp-leak cause: every light leaking in the worst view is one of the shadowed ones", unshadowed == 0, string.Join("; ", rows));

            // ---- 1 and 2. the depth cubes ----
            var dn = Shader.Find("Hidden/Internal-DepthNormalsTexture") ?? GraphicsSettings.GetCustomShader(BuiltinShaderType.DepthNormals);
            int sliverTotal = -1, castExtra = -1, geomEsc = -1, castEsc = -1, frontEsc = -1, castFrontEsc = -1;
            if (!dn || !dn.isSupported) Skip("lamp-leak cause: depth cubes", "Unity's depth-normals shader isn't loaded");
            else
            {
                sliverTotal = 0; castExtra = 0; geomEsc = 0; castEsc = 0; frontEsc = 0; castFrontEsc = 0;
                foreach (var (l, c) in leaking.Take(2))
                {
                    // The casting modes as rendered: the light watch's hook records them for these renderers in the next frames.
                    var prep = LkCubePrep(l);
                    _lkModes.Clear();
                    _lkWatchR = prep.Sphere;
                    yield return Frames(3);
                    var res = LkCubes(l, dn, view.Name, prep);
                    _lkWatchR = null;
                    sliverTotal += res.Sliver; geomEsc += res.Geom; castEsc += res.Cast; frontEsc += res.Front; castFrontEsc += res.CastFront;
                    castExtra += Mathf.Max(0, res.Cast - res.Geom);
                    yield return null;
                }
                // Slivers: one shadow-map texel at 512 a face is 0.18 degrees, 6 mm at 2 m; 20 texels are a seam you'd see as
                // a line of dots. A closed building has none.
                Check("lamp-leak cause: no slivers (seams one or two texels thin) in the leaking lights' buildings, drawn both sides at 512 a face",
                      sliverTotal <= 20, $"{sliverTotal} sliver texels; escapes: geometry both sides {geomEsc}, front faces only {frontEsc}, as cast {castEsc}, as cast front faces only {castFrontEsc}");
                // What casts in the leaking frame should close the building as well as its geometry does: more escapes as cast
                // means meshes that don't cast (Off) or cast one side only.
                Check("lamp-leak cause: what casts in the leaking frame closes the buildings as well as their geometry (escapes within 5% or 50 texels)",
                      castEsc <= geomEsc + Mathf.Max(50, geomEsc / 20), $"as cast {castEsc} against the geometry's {geomEsc} (front faces only {frontEsc})");
            }

            // ---- 3. the normals at the leaking pixels ----
            float nShare = -1f; int nJudged = 0;
            {
                var top = leaking[0];
                string note = null; float share = -1f; int judgedN = 0;
                yield return LkNormals(cam, top.L, top.C.LeakIdx, _g13Grab ? _g13Grab.width : cam.pixelWidth, _g13Grab ? _g13Grab.height : cam.pixelHeight,
                                       (s, n, t) => { share = s; judgedN = n; note = t; });
                Info($"lamp-leak cause normals: {note}");
                if (share < 0f) Skip("lamp-leak cause: the G-buffer normals agree with the surfaces at the leaking pixels", note ?? "not read");
                else Check("lamp-leak cause: the G-buffer normals agree with the surfaces at the leaking pixels (under 10% face the lamp while the surface faces away)",
                           judgedN >= 20 && share < 0.1f, $"{share:P1} of {judgedN} judged pixels; {note}");
                nShare = share; nJudged = judgedN;
            }

            // ---- 4. our settings ----
            var lampT = _lkLamp.GetType();
            var RT = _lkReach.GetType();
            var near = UnityEngine.Object.FindObjectsByType<MeshRenderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)
                .Where(r => r.enabled && r.sharedMaterials.Any(m => m && m.renderQueue < 2450) && r.bounds.SqrDistance(leaking[0].L.transform.position) < 60f * 60f).ToList();
            _lkCasters = near;
            var box = LkBuilding(leaking[0].L, near.Cast<Renderer>().ToList());
            var building = indoor.Where(l => box.Contains(l.transform.position)).Union(leaking.Select(x => x.L)).ToList();
            var topL = leaking[0].L;
            var results = new List<string>();
            var counts = new Dictionary<string, (int All, int Top)>();
            IEnumerator Measure(string name)
            {
                yield return Wait(1.5f);
                LkCount all = null, one = null;
                yield return LkMeasure(cam, indoor, indoor, r => all = r);
                yield return LkMeasure(cam, new List<Light> { topL }, new List<Light> { topL }, r => one = r, 0.03f);
                counts[name] = (all?.Leak ?? -1, one?.Leak ?? -1);
                results.Add($"{name}: {all?.Leak} leaked in the view, {one?.Leak} from '{topL.name}'");
                yield return Shot($"leak-cause-{view.Name}-{name}");
            }
            yield return Measure("as found");
            _lkForce.Clear(); _lkForce.AddRange(building);
            yield return Measure("building's lights all shadowed");
            _lkForce.Clear();
            float spot = (float)RT.GetField("SpotReach").GetValue(_lkReach), point = (float)RT.GetField("PointReach").GetValue(_lkReach);
            RT.GetField("SpotReach").SetValue(_lkReach, 1f); RT.GetField("PointReach").SetValue(_lkReach, 1f);
            yield return Measure("reach off");
            RT.GetField("SpotReach").SetValue(_lkReach, spot); RT.GetField("PointReach").SetValue(_lkReach, point);
            float b0 = (float)lampT.GetField("ShadowBias").GetValue(_lkLamp), nb0 = (float)lampT.GetField("NormalBias").GetValue(_lkLamp);
            lampT.GetField("ShadowBias").SetValue(_lkLamp, b0 * 0.5f); lampT.GetField("NormalBias").SetValue(_lkLamp, nb0 * 0.5f);
            _lkForce.AddRange(building);
            yield return Measure("all shadowed, bias halved");
            _lkForce.Clear();
            lampT.GetField("ShadowBias").SetValue(_lkLamp, b0); lampT.GetField("NormalBias").SetValue(_lkLamp, nb0);
            bool two0 = (bool)lampT.GetField("TwoSided").GetValue(_lkLamp);
            lampT.GetField("TwoSided").SetValue(_lkLamp, false);
            _lkForce.AddRange(building);
            yield return Measure("all shadowed, front faces only");
            _lkForce.Clear();
            lampT.GetField("TwoSided").SetValue(_lkLamp, two0);
            bool g0 = (bool)lampT.GetField("Guard").GetValue(_lkLamp);
            lampT.GetField("Guard").SetValue(_lkLamp, !g0);
            yield return Measure(g0 ? "guard off" : "guard on");
            lampT.GetField("Guard").SetValue(_lkLamp, g0);
            Info($"lamp-leak cause {view.Name} ({state}), the building's {building.Count} lights ({string.Join(", ", building.Select(l => l.name))}), box {box.center} size {box.size}: {string.Join("; ", results)}");

            // ---- the verdict ----
            var found = counts["as found"];
            var causes = new List<string>();
            if (unshadowed > 0 && counts["building's lights all shadowed"].All < 0.5f * found.All)
                causes.Add($"unshadowed lights: shadowing the building's lights cuts the leak {found.All} to {counts["building's lights all shadowed"].All} (fix: shadows for every light near the camera)");
            if (sliverTotal > 20) causes.Add($"seams: {sliverTotal} sliver texels in the geometry (fix: expand the shadow casters or bias along edges)");
            if (castExtra > 50) causes.Add($"casters: {castEsc} escapes as cast against {geomEsc} in the geometry (meshes that don't cast or cast one side; fix the two-sided cast)");
            if (counts["reach off"].All >= 0 && counts["reach off"].All < 0.5f * found.All)
                causes.Add($"reach: with the reach off the leak falls {found.All} to {counts["reach off"].All} (unshadowed lights leak further when stretched)");
            if (counts["all shadowed, bias halved"].All >= 0 && counts["all shadowed, bias halved"].All < 0.7f * counts["building's lights all shadowed"].All)
                causes.Add($"bias: halving it takes the shadowed leak {counts["building's lights all shadowed"].All} to {counts["all shadowed, bias halved"].All}");
            if (nJudged >= 20 && nShare >= 0.1f)
                causes.Add($"normals: at {nShare:P0} of {nJudged} leaking pixels the G-buffer's normal faces the lamp while the surface faces away (fix the normals in the G-buffer)");
            Info($"lamp-leak cause verdict for {view.Name} ({state}): {(causes.Count == 0 ? "no single cause stands out; see the numbers above" : string.Join("; ", causes))}");
            _lkWatchR = null;
            _lkCasters = null;
        }

        // ---- the cubes ----

        private sealed class LkPrep { public Bounds Box; public float Far; public List<Renderer> Sphere; }

        /// <summary>The building's box round a light, the cube's far plane (its farthest corner and a metre), and the renderers
        /// within that of the light.</summary>
        private static LkPrep LkCubePrep(Light l)
        {
            var lp = l.transform.position;
            var all = UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)
                .Where(r => r && r.enabled && (r is MeshRenderer || r is SkinnedMeshRenderer)).ToList();
            var box = LkBuilding(l, all);
            float far = Mathf.Min(60f, Enumerable.Range(0, 8).Select(i => (new Vector3(i % 2 == 0 ? box.min.x : box.max.x, (i / 2) % 2 == 0 ? box.min.y : box.max.y, i / 4 == 0 ? box.min.z : box.max.z) - lp).magnitude).Max() + 1f);
            return new LkPrep { Box = box, Far = far, Sphere = all.Where(r => r.bounds.SqrDistance(lp) <= far * far).ToList() };
        }

        private (int Geom, int Front, int Cast, int CastFront, int Sliver) LkCubes(Light l, Shader dn, string view, LkPrep prep)
        {
            var lp = l.transform.position;
            var box = prep.Box;
            float far = prep.Far;
            var sphere = prep.Sphere.Where(r => r).ToList();
            // The casting modes in the rendered frames (recorded inside the render, after the mod's hooks); a renderer not
            // recorded keeps its mode now (outside a render: the scene's own).
            int recorded = sphere.Count(r => _lkModes.ContainsKey(r));
            var modes = sphere.ToDictionary(r => r, r => _lkModes.TryGetValue(r, out var m) ? m : r.shadowCastingMode);
            Info($"lamp-leak cube '{l.name}': casting modes recorded in the render for {recorded} of {sphere.Count} renderers within {far:0.0} m");
            var tags = new Dictionary<string, int>();
            var noTag = new List<string>();
            var ok = new HashSet<string> { "Opaque", "TransparentCutout", "TreeBark", "TreeLeaf", "TreeOpaque", "TreeTransparentCutout", "TreeBillboard", "GrassBillboard", "Grass" };
            var inBox = sphere.Where(r => r.bounds.Intersects(box)).ToList();
            foreach (var r in inBox)
                foreach (var m in r.sharedMaterials)
                {
                    if (!m) continue;
                    string t = m.GetTag("RenderType", false, "");
                    tags[t == "" ? "(none)" : t] = (tags.TryGetValue(t == "" ? "(none)" : t, out var c) ? c : 0) + 1;
                    if (!ok.Contains(t) && m.renderQueue < 2450) noTag.Add($"'{r.name}' '{m.shader.name}' ({(t == "" ? "no RenderType" : t)})");
                }
            var modeText = string.Join("; ", inBox.Take(40).Select(r =>
            {
                var mats = r.sharedMaterials.Where(m => m).Select(m => $"{m.shader.name}{(m.HasProperty("_Cull") ? $" cull {m.GetFloat("_Cull"):0}" : "")} queue {m.renderQueue}");
                return $"'{WxPath(r.transform)}' cast {modes[r]} in the frame ({r.shadowCastingMode} outside it), {string.Join(", ", mats)}";
            }));
            Info($"lamp-leak cube '{WxPath(l.transform)}': building box {box.center} size {box.size}, far {far:0.0} m; {inBox.Count} renderers in it: {modeText}");
            Info($"lamp-leak cube '{l.name}': materials by RenderType {string.Join(", ", tags.Select(kv => $"{kv.Key} {kv.Value}"))}; opaque ones the depth pass can't draw: " +
                 (noTag.Count == 0 ? "none" : string.Join(", ", noTag.Take(15))));
            int mask = l.cullingMask & LkMask;

            var geomF = LkCubeRender(lp, 0.2f, far, mask, false, dn);
            var geomB = LkCubeRender(lp, 0.2f, far, mask, true, dn);
            // As cast: Off left out, ShadowsOnly drawn (a camera skips them), then the back faces of the TwoSided ones only.
            var toggled = new List<(Renderer R, bool En, ShadowCastingMode M)>();
            LkCubeImg castF, castB;
            try
            {
                foreach (var r in sphere)
                {
                    var m = modes[r];
                    if (m == ShadowCastingMode.Off) { toggled.Add((r, r.enabled, r.shadowCastingMode)); r.enabled = false; }
                    else if (m == ShadowCastingMode.ShadowsOnly) { toggled.Add((r, r.enabled, r.shadowCastingMode)); r.shadowCastingMode = ShadowCastingMode.On; }
                }
                castF = LkCubeRender(lp, 0.2f, far, mask, false, dn);
                foreach (var r in sphere)
                    if (modes[r] != ShadowCastingMode.TwoSided && r.enabled) { toggled.Add((r, true, r.shadowCastingMode)); r.enabled = false; }
                castB = LkCubeRender(lp, 0.2f, far, mask, true, dn);
            }
            finally
            {
                for (int i = toggled.Count - 1; i >= 0; i--) if (toggled[i].R) { toggled[i].R.enabled = toggled[i].En; toggled[i].R.shadowCastingMode = toggled[i].M; }
            }
            bool flip = LkOrient(geomF, lp);
            if (flip) foreach (var img in new[] { geomF, geomB, castF, castB }) LkFlipRows(img);
            var geom = LkMin(geomF, geomB);
            var cast = LkMin(castF, castB);
            var eGeom = LkClassify(geom, lp, box);
            var eFront = LkClassify(geomF, lp, box);
            var eCast = LkClassify(cast, lp, box);
            var eCastF = LkClassify(castF, lp, box);
            string tag = $"{view}-{l.name}".Replace(' ', '_').Replace('/', '.');
            LkSavePng(geom, geomF, eGeom, $"leak-cube-{tag}-geometry");
            LkSavePng(cast, castF, eCast, $"leak-cube-{tag}-as-cast");
            string E(LkEscape e) => $"{e.Escape} escape texels ({e.Opening} in {e.OpeningComps} openings, {e.Sliver} in {e.SliverComps} slivers, {e.Down} pointing down)";
            Info($"lamp-leak cube '{l.name}' (512 a face, near 0.2 m): geometry both sides {E(eGeom)}; front faces only {E(eFront)} (back faces only seen: " +
                 $"{Mathf.Max(0, eFront.Escape - eGeom.Escape)}); as cast {E(eCast)}; as cast front faces only {E(eCastF)}");
            Info($"lamp-leak cube '{l.name}' slivers in the geometry (largest first): " +
                 (eGeom.Slivers.Count == 0 ? "none" : string.Join("; ", eGeom.Slivers.OrderByDescending(s => s.Area).Take(12).Select(s => s.Note))));
            if (eCast.Slivers.Count > 0)
                Info($"lamp-leak cube '{l.name}' slivers as cast: " + string.Join("; ", eCast.Slivers.OrderByDescending(s => s.Area).Take(12).Select(s => s.Note)));
            return (eGeom.Escape, eFront.Escape, eCast.Escape, eCastF.Escape, eGeom.Sliver);
        }

        /// <summary>The building round a light: the bounds of the renderers that contain it, and of those the light's rays hit
        /// first in 26 directions (within 20 m), none over 40 m (terrain-sized meshes); else a box of twice its range.</summary>
        private static Bounds LkBuilding(Light l, List<Renderer> near)
        {
            var lp = l.transform.position;
            var bs = new List<Bounds>();
            bool Small(Bounds b) => b.size.x <= 40f && b.size.y <= 40f && b.size.z <= 40f;
            foreach (var r in near) { if (!r) continue; var b = r.bounds; if (Small(b) && b.Contains(lp)) bs.Add(b); }
            for (int x = -1; x <= 1; x++)
                for (int y = -1; y <= 1; y++)
                    for (int z = -1; z <= 1; z++)
                    {
                        if (x == 0 && y == 0 && z == 0) continue;
                        if (LkFirstHit(lp, new Vector3(x, y, z).normalized, 20f, 0.3f, out var h) < 0f) continue;
                        foreach (var r in near) { if (!r) continue; var b = r.bounds; if (Small(b) && b.SqrDistance(h.point) < 0.0025f) bs.Add(b); }
                    }
            if (bs.Count == 0) return new Bounds(lp, Vector3.one * 2f * l.range);
            var box = bs[0];
            foreach (var b in bs) box.Encapsulate(b);
            box.Encapsulate(lp);
            box.Expand(0.2f);
            return box;
        }

        private LkCubeImg LkCubeRender(Vector3 pos, float near, float far, int mask, bool invert, Shader dn)
        {
            int n = LkN;
            if (!_lkCubeCam)
            {
                var go = new GameObject("GraphicsOverhaulSelfTest leak cube") { hideFlags = HideFlags.HideAndDontSave };
                _lkCubeCam = go.AddComponent<Camera>();
                _lkCubeCam.enabled = false;
                _restore.Add(() =>
                {
                    if (_lkCubeCam) UnityEngine.Object.Destroy(_lkCubeCam.gameObject);
                    if (_lkCubeRt) { _lkCubeRt.Release(); UnityEngine.Object.Destroy(_lkCubeRt); }
                    if (_lkCubeTex) UnityEngine.Object.Destroy(_lkCubeTex);
                    _lkCubeCam = null; _lkCubeRt = null; _lkCubeTex = null;
                });
            }
            var cc = _lkCubeCam;
            cc.fieldOfView = 90f; cc.aspect = 1f; cc.nearClipPlane = near; cc.farClipPlane = far;
            cc.clearFlags = CameraClearFlags.SolidColor; cc.backgroundColor = new Color(0.5f, 0.5f, 1f, 1f);
            cc.cullingMask = mask; cc.renderingPath = RenderingPath.Forward; cc.allowHDR = false; cc.allowMSAA = false;
            cc.useOcclusionCulling = false; cc.depthTextureMode = DepthTextureMode.None;
            cc.SetReplacementShader(dn, "RenderType");
            if (!_lkCubeRt) { _lkCubeRt = new RenderTexture(n, n, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear) { filterMode = FilterMode.Point, hideFlags = HideFlags.HideAndDontSave }; _lkCubeRt.Create(); }
            if (!_lkCubeTex) _lkCubeTex = new Texture2D(n, n, TextureFormat.RGBA32, false, true);
            cc.targetTexture = _lkCubeRt;
            var img = new LkCubeImg { N = n, Far = far, D = new float[6 * n * n], Dir = LkDirs(n), Nrm = new Vector3[6 * n * n] };
            var was = RenderTexture.active;
            var shadows0 = QualitySettings.shadows;
            for (int f = 0; f < 6; f++)
            {
                cc.transform.SetPositionAndRotation(pos, LkFaces[f]);
                bool inv0 = GL.invertCulling;
                GL.invertCulling = invert;
                QualitySettings.shadows = ShadowQuality.Disable;   // a depth pass needs no shadow maps
                try { cc.Render(); }
                finally { GL.invertCulling = inv0; QualitySettings.shadows = shadows0; }
                RenderTexture.active = _lkCubeRt;
                _lkCubeTex.ReadPixels(new Rect(0, 0, n, n), 0, 0, false);
                _lkCubeTex.Apply(false);
                RenderTexture.active = was;
                var px = _lkCubeTex.GetPixels32();
                var fwd = cc.transform.forward;
                var c2w = cc.cameraToWorldMatrix;
                for (int y = 0; y < n; y++)
                    for (int x = 0; x < n; x++)
                    {
                        int i = f * n * n + y * n + x;
                        var dir = img.Dir[i];
                        var c = px[y * n + x];
                        // EncodeDepthNormal: zw the view depth over the far plane (EncodeFloatRG), xy the view normal
                        // (EncodeViewNormalStereo); the clear colour decodes past 1: nothing drawn.
                        float d01 = c.b / 255f + c.a / (255f * 255f);
                        if (d01 >= 0.9999f) { img.D[i] = float.PositiveInfinity; continue; }
                        img.D[i] = d01 * far / Mathf.Max(1e-4f, Vector3.Dot(dir, fwd));
                        const float sc = 1.7777f;
                        var nn = new Vector3(c.r / 255f * 2f * sc - sc, c.g / 255f * 2f * sc - sc, 1f);
                        float g = 2f / Vector3.Dot(nn, nn);
                        img.Nrm[i] = c2w.MultiplyVector(new Vector3(g * nn.x, g * nn.y, g - 1f)).normalized;
                    }
            }
            cc.targetTexture = null;
            return img;
        }

        private static Vector3[] _lkDirs;

        /// <summary>Each texel's direction (the faces at 90 degrees, square: a camera's viewport point (u, v) looks along
        /// (2u - 1, 2v - 1, 1) in its own frame).</summary>
        private static Vector3[] LkDirs(int n)
        {
            if (_lkDirs != null && _lkDirs.Length == 6 * n * n) return _lkDirs;
            var d = new Vector3[6 * n * n];
            for (int f = 0; f < 6; f++)
                for (int y = 0; y < n; y++)
                    for (int x = 0; x < n; x++)
                        d[f * n * n + y * n + x] = (LkFaces[f] * new Vector3(2f * (x + 0.5f) / n - 1f, 2f * (y + 0.5f) / n - 1f, 1f)).normalized;
            return _lkDirs = d;
        }

        /// <summary>Whether the faces read back upside down: 400 texels' depths against the colliders along the same
        /// directions, as read and with each face's rows flipped; the better agreement wins (logged).</summary>
        private static bool LkOrient(LkCubeImg img, Vector3 lp)
        {
            int n = img.N, agree = 0, agreeF = 0, judged = 0;
            var rng = new System.Random(7);
            for (int s = 0; s < 400; s++)
            {
                int f = rng.Next(6), x = rng.Next(n), y = rng.Next(n);
                int i = f * n * n + y * n + x, j = f * n * n + (n - 1 - y) * n + x;
                var dir = img.Dir[i];
                float ph = LkFirstHit(lp, dir, img.Far, 0.2f, out _);
                if (ph < 0f) ph = float.PositiveInfinity;
                bool Same(float a, float b) => (float.IsInfinity(a) && float.IsInfinity(b)) || Mathf.Abs(a - b) < 0.3f;
                judged++;
                if (Same(img.D[i], ph)) agree++;
                if (Same(img.D[j], ph)) agreeF++;
            }
            Info($"lamp-leak cube orientation: {agree} of {judged} texels agree with the colliders as read, {agreeF} with the rows flipped{(agreeF > agree + 20 ? ": flipped" : "")}");
            return agreeF > agree + 20;
        }

        private static void LkFlipRows(LkCubeImg img)
        {
            int n = img.N;
            for (int f = 0; f < 6; f++)
                for (int y = 0; y < n / 2; y++)
                    for (int x = 0; x < n; x++)
                    {
                        int i = f * n * n + y * n + x, j = f * n * n + (n - 1 - y) * n + x;
                        (img.D[i], img.D[j]) = (img.D[j], img.D[i]);
                        (img.Nrm[i], img.Nrm[j]) = (img.Nrm[j], img.Nrm[i]);
                    }
        }

        private static LkCubeImg LkMin(LkCubeImg a, LkCubeImg b)
        {
            var o = new LkCubeImg { N = a.N, Far = a.Far, Dir = a.Dir, D = new float[a.D.Length], Nrm = new Vector3[a.D.Length] };
            for (int i = 0; i < a.D.Length; i++)
            {
                bool useA = a.D[i] <= b.D[i];
                o.D[i] = useA ? a.D[i] : b.D[i];
                o.Nrm[i] = useA ? a.Nrm[i] : b.Nrm[i];
            }
            return o;
        }

        /// <summary>Where a ray from inside a box leaves it.</summary>
        private static float LkExit(Vector3 o, Vector3 d, Bounds b)
        {
            float t = float.PositiveInfinity;
            for (int a = 0; a < 3; a++)
            {
                if (Mathf.Abs(d[a]) < 1e-6f) continue;
                float edge = d[a] > 0f ? b.max[a] : b.min[a];
                t = Mathf.Min(t, (edge - o[a]) / d[a]);
            }
            return Mathf.Max(0f, t);
        }

        /// <summary>Texels that see past the building's box, grouped per face (8-connected): a group whose mean thickness
        /// (area over its longest side) is 2.5 texels or less is a sliver, else an opening.</summary>
        private static LkEscape LkClassify(LkCubeImg img, Vector3 lp, Bounds box)
        {
            int n = img.N, nn = n * n;
            var e = new LkEscape { Class = new byte[img.D.Length] };
            var esc = new bool[img.D.Length];
            for (int i = 0; i < img.D.Length; i++)
            {
                esc[i] = img.D[i] > LkExit(lp, img.Dir[i], box) + 0.05f;
                if (esc[i]) { e.Escape++; if (img.Dir[i].y < -0.3f) e.Down++; }
            }
            var seen = new bool[img.D.Length];
            var stack = new Stack<int>();
            var comp = new List<int>();
            for (int s = 0; s < img.D.Length; s++)
            {
                if (!esc[s] || seen[s]) continue;
                int f = s / nn;
                comp.Clear();
                stack.Push(s); seen[s] = true;
                int x0 = n, x1 = -1, y0 = n, y1 = -1;
                while (stack.Count > 0)
                {
                    int i = stack.Pop();
                    comp.Add(i);
                    int x = (i % nn) % n, y = (i % nn) / n;
                    x0 = Mathf.Min(x0, x); x1 = Mathf.Max(x1, x); y0 = Mathf.Min(y0, y); y1 = Mathf.Max(y1, y);
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int xx = x + dx, yy = y + dy;
                            if (xx < 0 || yy < 0 || xx >= n || yy >= n) continue;
                            int j = f * nn + yy * n + xx;
                            if (esc[j] && !seen[j]) { seen[j] = true; stack.Push(j); }
                        }
                }
                int area = comp.Count, len = Mathf.Max(x1 - x0 + 1, y1 - y0 + 1);
                bool sliver = area <= 2.5f * len;
                foreach (var i in comp) e.Class[i] = (byte)(sliver ? 2 : 3);
                if (!sliver) { e.Opening += area; e.OpeningComps++; continue; }
                e.Sliver += area; e.SliverComps++;
                // Where it points, where it leaves the box, and the surfaces either side (the covered neighbours' normals).
                var md = Vector3.zero;
                foreach (var i in comp) md += img.Dir[i];
                md.Normalize();
                var exit = lp + md * LkExit(lp, md, box);
                var normals = new List<Vector3>();
                foreach (var i in comp)
                {
                    int x = (i % nn) % n, y = (i % nn) / n;
                    for (int dy = -1; dy <= 1 && normals.Count < 60; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int xx = x + dx, yy = y + dy;
                            if (xx < 0 || yy < 0 || xx >= n || yy >= n) continue;
                            int j = f * nn + yy * n + xx;
                            if (!esc[j] && !float.IsInfinity(img.D[j])) normals.Add(img.Nrm[j]);
                        }
                }
                var groups = new List<(Vector3 N, int C)>();
                foreach (var v in normals)
                {
                    int g = groups.FindIndex(q => Vector3.Angle(q.N, v) < 30f);
                    if (g < 0) groups.Add((v, 1)); else groups[g] = (groups[g].N, groups[g].C + 1);
                }
                string sides = string.Join(" and ", groups.OrderByDescending(q => q.C).Take(2).Select(q => $"({q.N.x:0.0},{q.N.y:0.0},{q.N.z:0.0})"));
                e.Slivers.Add((area, $"{area} texels {len} long toward ({md.x:0.00},{md.y:0.00},{md.z:0.00}), leaving the box at ({exit.x:0.0},{exit.y:0.0},{exit.z:0.0}), between surfaces facing {(sides == "" ? "?" : sides)}"));
            }
            return e;
        }

        /// <summary>The six faces side by side (3 x 2: +x -x +y / -y +z -z): yellow slivers, red openings, grey by distance
        /// where front faces cover, blue where only back faces do.</summary>
        private static void LkSavePng(LkCubeImg both, LkCubeImg front, LkEscape e, string name)
        {
            int n = both.N;
            var t = new Texture2D(3 * n, 2 * n, TextureFormat.RGBA32, false);
            var px = new Color32[3 * n * 2 * n];
            for (int f = 0; f < 6; f++)
            {
                int ox = (f % 3) * n, oy = (1 - f / 3) * n;
                for (int y = 0; y < n; y++)
                    for (int x = 0; x < n; x++)
                    {
                        int i = f * n * n + y * n + x;
                        Color32 c;
                        if (e.Class[i] == 2) c = new Color32(255, 220, 0, 255);
                        else if (e.Class[i] == 3) c = new Color32(220, 30, 30, 255);
                        else if (float.IsInfinity(front.D[i]) || front.D[i] > both.D[i] + 0.01f) c = new Color32(40, 80, 230, 255);
                        else { byte g = (byte)Mathf.Clamp(255f * (1f - both.D[i] / both.Far), 30f, 255f); c = new Color32(g, g, g, 255); }
                        px[(oy + y) * 3 * n + ox + x] = c;
                    }
            }
            t.SetPixels32(px);
            t.Apply();
            var dir = System.IO.Path.Combine(BepInEx.Paths.GameRootPath, typeof(SelfTest).Assembly.GetName().Name + "-shots");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, name + ".png"), t.EncodeToPNG());
            UnityEngine.Object.Destroy(t);
            Info($"lamp-leak cube saved {name}.png");
        }

        // ---- the normals ----

        /// <summary>At the leaking pixels: the G-buffer's normal (RT2 at BeforeReflections) against the surface's own from the
        /// depth's neighbours (ResolvedDepth through the mod's GBufferCopy). Gives the share of judged pixels whose G-buffer
        /// normal faces the lamp while the surface faces away, how many were judged, and a note.</summary>
        private IEnumerator LkNormals(Camera cam, Light l, List<int> leakIdx, int sw, int sh, Action<float, int, string> done)
        {
            var copy = GiCopyShader();
            if (!copy || !copy.isSupported) { done(-1f, 0, "the mod's GBufferCopy shader is missing"); yield break; }
            var mat = new Material(copy) { hideFlags = HideFlags.HideAndDontSave };
            int w = cam.pixelWidth, h = cam.pixelHeight;
            var rt2 = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBFloat) { hideFlags = HideFlags.HideAndDontSave };
            var rtZ = new RenderTexture(w, h, 0, RenderTextureFormat.RFloat) { hideFlags = HideFlags.HideAndDontSave };
            var unbound = new RenderTexture(w, h, 0, RenderTextureFormat.RFloat) { hideFlags = HideFlags.HideAndDontSave };
            rt2.Create(); rtZ.Create(); unbound.Create();
            GiClear(unbound, GiSentinel);
            var cb = new CommandBuffer { name = "GO lamp-leak normals" };
            cb.Blit(BuiltinRenderTextureType.GBuffer2, rt2);
            GiCopyDepth(cb, mat, BuiltinRenderTextureType.ResolvedDepth, rtZ, unbound);
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);
            Color[][] got = null;
            cam.AddCommandBuffer(CameraEvent.BeforeReflections, cb);
            try
            {
                yield return Frames(3);
                yield return G0ReadAll(new[] { (rt2, TextureFormat.RGBAFloat), (rtZ, TextureFormat.RFloat) }, r => got = r);
            }
            finally
            {
                if (cam) cam.RemoveCommandBuffer(CameraEvent.BeforeReflections, cb);
                cb.Release();
                foreach (var rt in new[] { rt2, rtZ, unbound }) { rt.Release(); UnityEngine.Object.Destroy(rt); }
                UnityEngine.Object.Destroy(mat);
            }
            if (got == null) { done(-1f, 0, "the read back failed"); yield break; }
            var nb = got[0]; var z = got[1];
            if (z.Count(c => c.r <= -6f) > z.Length / 2) { done(-1f, 0, "the depth copy didn't run (sentinel)"); yield break; }
            float near = cam.nearClipPlane, far = cam.farClipPlane;
            bool rev = SystemInfo.usesReversedZBuffer;
            float zx = rev ? -1f + far / near : 1f - far / near, zy = rev ? 1f : far / near;
            float Lin(float raw) => 1f / (zx / far * raw + zy / far);
            var cp = cam.transform.position; var cf = cam.transform.forward;
            bool flip = false;
            Vector3 Pos(int x, int y)
            {
                int yy = flip ? h - 1 - y : y;
                var dir = cam.ScreenPointToRay(new Vector3(x + 0.5f, y + 0.5f, 0f)).direction;
                return cp + dir * (Lin(z[yy * w + x].r) / Mathf.Max(1e-4f, Vector3.Dot(dir, cf)));
            }
            // The depth's orientation against the colliders (60 pixels on a grid), as read and flipped.
            float Err(bool fl)
            {
                flip = fl;
                var errs = new List<float>();
                for (int gy = 1; gy < 8; gy++)
                    for (int gx = 1; gx < 10; gx++)
                    {
                        int x = gx * w / 10, y = gy * h / 8;
                        if (!Physics.Raycast(cam.ScreenPointToRay(new Vector3(x + 0.5f, y + 0.5f, 0f)), out var hit, 300f, LkMask, QueryTriggerInteraction.Ignore)) continue;
                        errs.Add((Pos(x, y) - hit.point).magnitude);
                    }
                errs.Sort();
                return errs.Count == 0 ? float.PositiveInfinity : errs[errs.Count / 2];
            }
            float e0 = Err(false), e1 = Err(true);
            flip = e1 < e0;
            string orient = $"depth against the colliders: median {e0:0.00} m as read, {e1:0.00} m flipped";
            if (Mathf.Min(e0, e1) > 0.5f) { done(-1f, 0, orient + ": the depth doesn't match the scene"); yield break; }
            var lp = l.transform.position;
            int judged = 0, flagged = 0, edges = 0;
            var angles = new List<float>();
            float sx = w / (float)sw, sy = h / (float)sh;
            foreach (var idx in leakIdx)
            {
                int x = Mathf.RoundToInt((idx % sw) * sx), y = Mathf.RoundToInt((idx / sw) * sy);
                if (x < 1 || y < 1 || x >= w - 1 || y >= h - 1) continue;
                var p = Pos(x, y);
                Vector3 a1 = Pos(x + 1, y) - p, a0 = p - Pos(x - 1, y), b1 = Pos(x, y + 1) - p, b0 = p - Pos(x, y - 1);
                var dx = a1.sqrMagnitude < a0.sqrMagnitude ? a1 : a0;
                var dy = b1.sqrMagnitude < b0.sqrMagnitude ? b1 : b0;
                if (dx.magnitude > 0.5f || dy.magnitude > 0.5f) { edges++; continue; }
                var ng = Vector3.Cross(dx, dy).normalized;
                if (ng.sqrMagnitude < 0.5f) { edges++; continue; }
                if (Vector3.Dot(ng, cp - p) < 0f) ng = -ng;
                int yy = flip ? h - 1 - y : y;
                var c = nb[yy * w + x];
                var n = new Vector3(c.r * 2f - 1f, c.g * 2f - 1f, c.b * 2f - 1f).normalized;
                var toL = lp - p;
                judged++;
                angles.Add(Vector3.Angle(n, ng));
                if (Vector3.Dot(n, toL) > 0f && Vector3.Dot(ng, toL) < 0f) flagged++;
            }
            angles.Sort();
            string note = $"{orient}; {leakIdx.Count} leaking pixels of '{l.name}', {judged} judged, {edges} on depth edges; " +
                          $"G-buffer normal against the surface's: median {(angles.Count > 0 ? angles[angles.Count / 2] : float.NaN):0.0} deg, p90 {(angles.Count > 0 ? angles[angles.Count * 9 / 10] : float.NaN):0.0} deg; " +
                          $"{flagged} face the lamp while the surface faces away";
            done(judged > 0 ? (float)flagged / judged : -1f, judged, note);
        }
    }
}
