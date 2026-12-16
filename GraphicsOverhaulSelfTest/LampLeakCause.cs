// Graphics Overhaul self-test, lamp-leak's cause in the geometry (the owner, 2026-12-16: "that light bleed in buildings is so
// annoying, i wonder if normals aren't calculated properly on the meshes, or there are tiny like 1mm gaps between walls or
// something"). For the leakiest lights the trusted measure found (LampLeak.cs):
//   1. real gaps: a depth cube from the light (512 per face), every renderer drawn both sides; texels whose depth lies past
//      the building's bounds see out. Big clusters are openings (windows, doors); clusters one or two texels thin are
//      slivers along seams (the owner's "1mm gaps");
//   2. what casts: the cube again with front faces only, and as cast in the rendered frame (each renderer's casting mode
//      recorded inside the render: Off out, both sides only where set TwoSided);
//   3. normals: at the light's leaked pixels, the G-buffer normal against the surface's own (from the depth's neighbours):
//      the share whose G-buffer normal faces the lamp while the surface faces away.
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

        /// <summary>The leakiest lights (each with its view and its own leak against the reference, most first): for the two
        /// worst, the depth cube from the light (real gaps and slivers in its building, and what casts as rendered) and the
        /// G-buffer normals at its leaked pixels.</summary>
        private IEnumerator LampLeakCause(List<(LkView V, Light L, LkDiff D)> leaking, float ts0, Action<Camera> holding)
        {
            var dn = Shader.Find("Hidden/Internal-DepthNormalsTexture") ?? GraphicsSettings.GetCustomShader(BuiltinShaderType.DepthNormals);
            var done = new HashSet<Light>();
            int sliverTotal = 0, castExtra = 0, geomEsc = 0, castEsc = 0, cubes = 0;
            float worstShare = -1f; int judgedAll = 0;
            foreach (var (view, l, d) in leaking)
            {
                if (done.Count >= 2) break;
                if (!l || done.Contains(l)) continue;
                done.Add(l);
                Time.timeScale = ts0;
                Unpin();
                yield return MoveTo(view.Stand);
                yield return Pin(view.Eye, view.Look);
                yield return Wait(3f);
                Time.timeScale = 0f;
                var cam = G1Cam();
                if (!cam) continue;
                SvHold(cam, SvStops(cam));
                holding(cam);
                LwAdd(l);
                if (dn && dn.isSupported)
                {
                    var prep = LkCubePrep(l);
                    _lkModes.Clear();
                    _lkWatchR = prep.Sphere;
                    yield return Frames(3);
                    var res = LkCubes(l, dn, view.Name, prep);
                    _lkWatchR = null;
                    cubes++;
                    sliverTotal += res.Sliver; geomEsc += res.Geom; castEsc += res.Cast;
                    castExtra += Mathf.Max(0, res.Cast - res.Geom);
                }
                string note = null; float share = -1f; int judged = 0;
                yield return LkNormals(cam, l, d.Idx, _g13Grab ? _g13Grab.width : cam.pixelWidth, _g13Grab ? _g13Grab.height : cam.pixelHeight,
                                       (s, n, t) => { share = s; judged = n; note = t; });
                Info($"lamp-leak cause normals '{WxPath(l.transform)}' in {view.Name}: {note}");
                if (share >= 0f && judged >= 20) { worstShare = Mathf.Max(worstShare, share); judgedAll += judged; }
                SvHold(cam, null);
            }
            Time.timeScale = ts0;
            if (cubes == 0) Skip("lamp-leak cause: depth cubes", !dn ? "Unity's depth-normals shader isn't loaded" : !dn.isSupported ? "Unity's depth-normals shader isn't supported here" :
                                 $"no cube drawn for the {done.Count} leakiest lights of {leaking.Count} (no camera at their views)");
            else
            {
                // Slivers: one texel at 512 a face is 0.18 degrees, 6 mm at 2 m; 20 texels are a seam you'd see as a line of dots.
                Check("lamp-leak cause: no slivers (seams one or two texels thin) in the leaking lights' buildings, drawn both sides at 512 a face",
                      sliverTotal <= 20, $"{sliverTotal} sliver texels in {cubes} cubes; escapes: geometry both sides {geomEsc}, as cast {castEsc}");
                Info($"lamp-leak cause: what casts as rendered against the geometry: {castEsc} escape texels against {geomEsc} ({castExtra} more as cast)");
            }
            if (judgedAll >= 20)
                Check("lamp-leak cause: the G-buffer normals agree with the surfaces at the leaked pixels (under 10% face the lamp while the surface faces away)",
                      worstShare < 0.1f, $"worst {worstShare:P1}, {judgedAll} pixels judged");
            else Info($"lamp-leak cause: too few leaked pixels judged for the normals ({judgedAll})");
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
