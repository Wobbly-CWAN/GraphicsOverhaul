// Graphics Overhaul self-test, mode halo: the light fringe round the museum's desk (owner, 2026-12-16: "whats with the
// glowing around the desk here?", on run reflp0r-b-1.2's museum shot; there in the old and the new reflections alike). Run
// halo-a shot the same view with each suspect switched off in turn: the fringe went with the AO set to the game's and with
// the lighting off, and stayed without bloom. The AO set to the game's turns the linear path off too (LinearPossible needs
// the AO's compose), so this run adds the AO forced to 1 on the linear path, which takes GTAO out alone.
// The suspect (Shaders/Gtao.compute's header): GTAO's horizons come from the depth but its normal came from the G-buffer; where
// the two disagree a plain floor occludes itself, and next to a nearer object's silhouette the samples toward it fall outside
// the radius and are dropped with that self-occlusion, so a band there comes out lighter than the open floor. The fix takes
// the normal from the depth (AmbientOcclusionFeature.DepthNormals); its old path stays behind the switch for the before.
// The numbers: the view's depth and RT2 read once (the camera is pinned), the desk found among the museum's renderers, and
// pairs of floor pixels: one 2 to 4 px outside the desk's silhouette, the other 30 to 60 px further out along the same line,
// all floor in between (at halo-a's 720 rows; scaled with the height). Pairs where the floor is over 0.3 m behind the desk's
// pixel are the fringe's (the silhouette against the floor behind); the rest are at its base (the contact shadow, which must
// stay). Per case: the near band's mean luminance over the far band's, from the screen, and the same from the AO term (whose
// picture, the AO alone, is saved beside each shot as <shot>-ao.png). halo-bands.png shows the pairs.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        /// <summary>The pinned view's geometry: per pixel (in the buffers' memory order) what it is, and the pairs.</summary>
        private sealed class HaloView
        {
            public int W, H;
            public bool BottomUp;        // the buffers' row 0 is the view's bottom, as the screen grab's
            public byte[] Kind;          // 0 other, 1 floor, 2 desk
            public float[] Z;            // view depth (m)
            public List<(int Near, int[] Far, bool Behind)> Pairs = new List<(int, int[], bool)>();
            public int Rn, F0, F1;
        }

        private struct HaloBands
        {
            public float BehindNear, BehindFar, BaseNear, BaseFar; public int Behind, Base;
            public float BehindRatio => BehindFar > 0f ? BehindNear / BehindFar : -1f;
            public float BaseRatio => BaseFar > 0f ? BaseNear / BaseFar : -1f;
            public override string ToString() =>
                $"behind the desk {BehindNear:0.0000}/{BehindFar:0.0000} = {BehindRatio:0.000} ({Behind} pairs), at its base {BaseNear:0.0000}/{BaseFar:0.0000} = {BaseRatio:0.000} ({Base} pairs)";
        }

        private IEnumerator Halo()
        {
            var museum = InteriorSpots[0];
            yield return ClearWeather();
            yield return SetTimeAndWait(90f);
            (Vector3 Stand, Vector3 Eye, Vector3 Look) view = default;
            yield return GoInside(museum, got: v => view = v);
            yield return Wait(6f);   // the exposure and the AO's history settle

            var bloom = ModConfig("Lighting", "Bloom");
            var ao = ModConfig("Lighting", "AmbientOcclusion");
            var light = ModConfig("Lighting", "Enabled");
            _ao1c = ModField("_ao");
            var depthN = _ao1c?.GetType().GetField("DepthNormals");
            string bWas = bloom?.GetSerializedValue(), aWas = ao?.GetSerializedValue(), lWas = light?.GetSerializedValue();
            _restore.Add(() =>
            {
                if (bWas != null) bloom.SetSerializedValue(bWas);
                if (aWas != null) ao.SetSerializedValue(aWas);
                if (lWas != null) light.SetSerializedValue(lWas);
                if (depthN != null) depthN.SetValue(_ao1c, true);
                if (_ao1c != null) AoForce(-1f);
            });
            var cam = Cam1();
            Info($"halo: bloom {bWas}, AO {aWas}, lighting {lWas}; GTAO running {(cam && _ao1c != null && AoRunning(cam))} at share {(cam && _ao1c != null ? AoShare(cam) : 0f):0.00}; " +
                 $"the wetness {HaloOther("_wet", cam)}, the fresh snow {HaloOther("_snow", cam)} (both rewrite the G-buffer's normals GTAO used to read)");
            if (!cam || _ao1c == null || depthN == null || bloom == null || ao == null || light == null)
            {
                Check("halo: the camera, the AO feature with its DepthNormals switch, and the three settings", false,
                      $"camera {(bool)cam}, AO {_ao1c != null}, DepthNormals {depthN != null}, settings {bloom != null}/{ao != null}/{light != null}");
                yield break;
            }

            // The geometry, once: depth and RT2 at AfterLighting, the desk, the pairs; RT2's lean on the floor (the cause's evidence).
            HaloView hv = null;
            yield return HaloGeometry(cam, view.Stand.y - 0.5f, v => hv = v);   // GoInside stands 0.5 m over the floor it finds
            bool geo = hv != null && hv.Pairs.Count(p => p.Behind) >= 200 && hv.Pairs.Count(p => !p.Behind) >= 50;
            Check("halo: the desk and the floor round it are found in the depth (200 pairs or more behind it, 50 at its base)", geo,
                  hv == null ? "no geometry" : $"{hv.Pairs.Count(p => p.Behind)} behind, {hv.Pairs.Count(p => !p.Behind)} at the base");

            var res = new Dictionary<string, (HaloBands Lum, HaloBands Ao, bool HasAo)>();
            IEnumerator Case(string key, string shot)
            {
                yield return Wait(4f);   // the exposure and the AO's 10%-a-frame history
                yield return Shot(shot);
                yield return G13Grab();
                var lum = HaloLum(_g13Grab, hv);
                float[] aoV = null;
                if (AoRunning(cam)) yield return ReadAoTerm(cam, $"{shot}-ao", r => aoV = r?.V);   // the AO term alone (the debug view)
                var l = HaloMeasure(hv, lum);
                var a = HaloMeasure(hv, aoV);
                res[key] = (l, a, aoV != null);
                Info($"halo {key}: luminance {l}" + (aoV != null ? $"; AO term {a}" : "; GTAO not running"));
            }

            // The fix (normals from the depth, the default) and the before (the G-buffer's), all else on.
            depthN.SetValue(_ao1c, true);
            yield return Case("fix", "halo-1-all");
            yield return Without(bloom, "Off", bWas, "2-no-bloom");
            yield return Without(ao, "Game", aWas, "3-game-ao");
            yield return Without(light, "false", lWas, "4-no-lighting");
            depthN.SetValue(_ao1c, false);
            yield return Case("before", "halo-5-before");
            depthN.SetValue(_ao1c, true);
            AoForce(1f);   // GTAO out alone: the linear path stays
            yield return Case("ao-off", "halo-6-ao-off");
            AoForce(-1f);
            yield return Wait(2f);

            IEnumerator Without(ConfigEntryBase e, string off, string was, string name)
            {
                e.SetSerializedValue(off);
                yield return Case(name.Substring(2), $"halo-{name}");
                e.SetSerializedValue(was);
                yield return Wait(4f);
            }

            Check("halo: the six shots were taken", res.Count == 6, string.Join(", ", res.Keys));
            if (!geo || res.Count < 6) yield break;
            var fix = res["fix"]; var before = res["before"]; var game = res["game-ao"]; var off0 = res["ao-off"];
            float Ex(HaloBands b) => b.BehindRatio - 1f;
            Info($"halo: the band's excess behind the desk (near over far - 1, luminance): before {Ex(before.Lum):+0.000;-0.000}, fix {Ex(fix.Lum):+0.000;-0.000}, " +
                 $"game's AO {Ex(game.Lum):+0.000;-0.000}, AO forced to 1 {Ex(off0.Lum):+0.000;-0.000}, no bloom {Ex(res["no-bloom"].Lum):+0.000;-0.000}, no lighting {Ex(res["no-lighting"].Lum):+0.000;-0.000}");
            Check("halo: with the fix, the floor just outside the desk's silhouette is no lighter than the floor 30-60 px out (within 1%)",
                  fix.Lum.BehindRatio <= 1.01f, $"{fix.Lum.BehindRatio:0.000} (before {before.Lum.BehindRatio:0.000})");
            Check("halo: against the game's AO, the fix's band has no excess of its own (within 1%)",
                  Ex(fix.Lum) <= Mathf.Max(0f, Ex(game.Lum)) + 0.01f, $"fix {Ex(fix.Lum):+0.000;-0.000}, game's AO {Ex(game.Lum):+0.000;-0.000}");
            Check("halo: against the AO forced to 1 (the linear path, no GTAO), the fix's band has no excess of its own (within 1%)",
                  Ex(fix.Lum) <= Mathf.Max(0f, Ex(off0.Lum)) + 0.01f, $"fix {Ex(fix.Lum):+0.000;-0.000}, AO forced to 1 {Ex(off0.Lum):+0.000;-0.000}");
            if (fix.HasAo && before.HasAo)
            {
                Check("halo: in the AO term, the fix's floor next to the silhouette is no lighter than further out (within 1%)",
                      fix.Ao.BehindRatio <= 1.01f, $"{fix.Ao.BehindRatio:0.000} (before {before.Ao.BehindRatio:0.000})");
                Check("halo: the floor at the desk's base still darkens with the fix (the AO term near it under 97% of further out)",
                      fix.Ao.BaseRatio > 0f && fix.Ao.BaseRatio < 0.97f, $"{fix.Ao.BaseRatio:0.000} (before {before.Ao.BaseRatio:0.000})");
                Info($"halo: the open floor's AO term (the far band behind the desk): before {before.Ao.BehindFar:0.000}, fix {fix.Ao.BehindFar:0.000}");
            }
            else Check("halo: the AO term read back for the fix and the before", false);
            Check("halo: the before shows the fringe the fix removes (its band over 2% lighter than the fix's)",
                  Ex(before.Lum) > Ex(fix.Lum) + 0.02f, $"before {Ex(before.Lum):+0.000;-0.000}, fix {Ex(fix.Lum):+0.000;-0.000}");

            // The cost: the GTAO buffer's GPU time with the normals from the depth and from the G-buffer.
            GpuResult on = null, offR = null;
            depthN.SetValue(_ao1c, true);
            yield return GpuProfile("halo GTAO, normals from the depth", r => on = r);
            depthN.SetValue(_ao1c, false);
            yield return GpuProfile("halo GTAO, normals from the G-buffer", r => offR = r);
            depthN.SetValue(_ao1c, true);
            if (!_gpuReady || on == null || offR == null || on.Frames == 0 || offR.Frames == 0)
                Skip("halo: the GTAO buffer's GPU time with the fix", $"the D3D11 timer: {D3DTimer.Error ?? "no frames"}");
            else
            {
                double a = on.Of("GraphicsOverhaul GTAO"), b = offR.Of("GraphicsOverhaul GTAO");
                Info($"halo: the GTAO buffer (GTAO, its compose and the linear compose) {a:0.000} ms with the normals from the depth, {b:0.000} ms from the G-buffer ({a - b:+0.000;-0.000} ms)");
                Check("halo: the normals from the depth cost at most 10% more (or 0.05 ms)", a > 0 && b > 0 && a <= Math.Max(b * 1.10, b + 0.05), $"{a:0.000} against {b:0.000} ms");
            }
        }

        /// <summary>A feature's state for the log: running on the camera, and the wetness's level.</summary>
        private static string HaloOther(string field, Camera cam)
        {
            var f = ModField(field);
            if (f == null || !cam) return "absent";
            bool run = f.GetType().GetMethod("RunningOn")?.Invoke(f, new object[] { cam }) is bool r && r;
            var lv = f.GetType().GetMethod("LevelOf")?.Invoke(f, new object[] { cam });
            return $"{(run ? "running" : "off")}{(lv is float l ? $" (level {l:0.00})" : "")}";
        }

        /// <summary>The camera's raw depth and RT2 copied at AfterLighting (where the mod's own passes read both) through the mod's
        /// GBufferCopy, read back; the floor and the desk; the pairs.</summary>
        private IEnumerator HaloGeometry(Camera cam, float floorY, Action<HaloView> done)
        {
            var sh = GiCopyShader();
            if (!sh || !sh.isSupported) { Info("halo: the mod's GBufferCopy shader is missing"); done(null); yield break; }
            int w = cam.pixelWidth, h = cam.pixelHeight;
            var mat = new Material(sh) { hideFlags = HideFlags.HideAndDontSave };
            var dRt = new RenderTexture(w, h, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear) { name = "GO halo depth", hideFlags = HideFlags.HideAndDontSave };
            var nRt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear) { name = "GO halo normals", hideFlags = HideFlags.HideAndDontSave };
            var sentinel = new Texture2D(1, 1, TextureFormat.RGBAFloat, false, true) { hideFlags = HideFlags.HideAndDontSave };
            sentinel.SetPixel(0, 0, new Color(-7f, -7f, -7f, -7f)); sentinel.Apply();
            dRt.Create(); nRt.Create();
            var cb = new CommandBuffer { name = "GO halo capture" };
            int idD = Shader.PropertyToID("_GOCopyDepth"), idS = Shader.PropertyToID("_GOCopySrc");
            // A source that doesn't bind reads the sentinel (-7 at its one texel, 0 past it), never the previous buffer (GiCopyDepth's note).
            cb.SetGlobalTexture(idD, sentinel); cb.SetGlobalTexture(idD, BuiltinRenderTextureType.ResolvedDepth);
            cb.SetRenderTarget(dRt); cb.DrawProcedural(Matrix4x4.identity, mat, 0, MeshTopology.Triangles, 3);
            cb.SetGlobalTexture(idS, sentinel); cb.SetGlobalTexture(idS, BuiltinRenderTextureType.GBuffer2);
            cb.SetRenderTarget(nRt); cb.DrawProcedural(Matrix4x4.identity, mat, 1, MeshTopology.Triangles, 3);
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);   // the rest of the frame draws there
            float[] depth = null; ushort[] nraw = null;
            try
            {
                cam.AddCommandBuffer(CameraEvent.AfterLighting, cb);
                yield return Frames(3);
                cam.RemoveCommandBuffer(CameraEvent.AfterLighting, cb);
                var reqD = AsyncGPUReadback.Request(dRt); var reqN = AsyncGPUReadback.Request(nRt);
                float t0 = Time.realtimeSinceStartup;
                while ((!reqD.done || !reqN.done) && Time.realtimeSinceStartup - t0 < 5f) yield return null;
                if (reqD.done && !reqD.hasError) depth = reqD.GetData<float>().ToArray();
                if (reqN.done && !reqN.hasError) nraw = reqN.GetData<ushort>().ToArray();
            }
            finally
            {
                if (cam) cam.RemoveCommandBuffer(CameraEvent.AfterLighting, cb);
                cb.Release(); dRt.Release(); nRt.Release();
                UnityEngine.Object.Destroy(dRt); UnityEngine.Object.Destroy(nRt); UnityEngine.Object.Destroy(sentinel); UnityEngine.Object.Destroy(mat);
            }
            if (depth == null || nraw == null || depth.Length < w * h || nraw.Length < w * h * 4) { Info("halo: the depth or RT2 didn't read back"); done(null); yield break; }

            // View depth and world height per pixel, rows as stored (row 0 the view's bottom: Unity's render textures on D3D, checked
            // below against the other way by how much floor each finds).
            bool rev = SystemInfo.usesReversedZBuffer;
            float n = cam.nearClipPlane, f = cam.farClipPlane;
            var P = cam.projectionMatrix;
            float tanX = 1f / P.m00, tanY = 1f / P.m11;
            Vector3 pos = cam.transform.position, fwd = cam.transform.forward, right = cam.transform.right, up = cam.transform.up;
            var z = new float[w * h];
            for (int i = 0; i < z.Length; i++)
            {
                float d = depth[i];
                z[i] = d < -1f ? -1f : rev ? n * f / (d * (f - n) + n) : n * f / (f - d * (f - n));
            }
            Vector3 World(int x, int y, bool bottomUp)
            {
                float vy = bottomUp ? (2f * (y + 0.5f) / h - 1f) : (1f - 2f * (y + 0.5f) / h);
                float vx = 2f * (x + 0.5f) / w - 1f;
                return pos + z[y * w + x] * (fwd + vx * tanX * right + vy * tanY * up);
            }
            // The floor: the commonest height (1 cm bins) within 0.6 m of the guess on a 4-px grid, for each row order; the order whose
            // peak holds more points is the right one (the other spreads the floor over a slope).
            (float Y, int N) Floor(bool bu)
            {
                var bins = new int[121];
                for (int y = 0; y < h; y += 4)
                    for (int x = 0; x < w; x += 4)
                    {
                        float zz = z[y * w + x];
                        if (zz <= 0f || zz >= 0.99f * f) continue;
                        int b = Mathf.RoundToInt((World(x, y, bu).y - floorY) * 100f) + 60;
                        if (b >= 0 && b < bins.Length) bins[b]++;
                    }
                int best = 0;
                for (int b = 1; b < bins.Length; b++) if (bins[b] > bins[best]) best = b;
                int lo = Math.Max(0, best - 2), hi = Math.Min(bins.Length - 1, best + 2), cnt = 0; double sy = 0;
                for (int b = lo; b <= hi; b++) { cnt += bins[b]; sy += bins[b] * (b - 60) / 100.0; }
                return (floorY + (cnt > 0 ? (float)(sy / cnt) : 0f), cnt);
            }
            var fu = Floor(true); var fd = Floor(false);
            bool bottomUpRows = fu.N >= fd.N;
            floorY = bottomUpRows ? fu.Y : fd.Y;
            Info($"halo: the floor near y {floorY:0.00}: {fu.N} of a 4-px grid's points at y {fu.Y:0.000} with row 0 the view's bottom, {fd.N} at {fd.Y:0.000} with it the top; using {(bottomUpRows ? "the bottom" : "the top")}");

            // The desk: the museum's renderer of about its size standing on the floor, nearest the view's middle, with what touches it
            // (not skinned: the player stands inside it).
            var rends = UnityEngine.Object.FindObjectsOfType<Renderer>().Where(r => r && r.enabled && !(r is SkinnedMeshRenderer) && !(r is ParticleSystemRenderer)).ToArray();
            Renderer desk = null; float bestOff = 1f;
            foreach (var r in rends)
            {
                var b = r.bounds; float hz = Mathf.Max(b.size.x, b.size.z);
                if (b.size.y < 0.3f || b.size.y > 1.6f || hz < 2f || hz > 10f || Mathf.Abs(b.min.y - floorY) > 0.2f) continue;
                if ((b.center - pos).magnitude > 30f) continue;
                var vp = cam.WorldToViewportPoint(b.center);
                if (vp.z <= 0f || vp.x < 0.15f || vp.x > 0.85f) continue;
                float off = Mathf.Abs(vp.x - 0.5f);
                if (off < bestOff) { bestOff = off; desk = r; }
            }
            // None (a combined mesh): the collider a ray up the view's middle meets first between 0.1 and 1.5 m over the floor.
            Bounds start; string deskName;
            if (desk) { start = desk.bounds; deskName = $"renderer '{desk.name}'"; }
            else
            {
                Collider hitC = null;
                for (float vy = 0.05f; vy <= 0.7f && !hitC; vy += 0.01f)
                    if (Physics.Raycast(cam.ViewportPointToRay(new Vector3(0.5f, vy, 0f)), out var hit, 40f, ~((1 << 2) | (1 << 5)), QueryTriggerInteraction.Ignore)
                        && hit.point.y > floorY + 0.1f && hit.point.y < floorY + 1.5f)
                    {
                        var b = hit.collider.bounds; float hz = Mathf.Max(b.size.x, b.size.z);
                        if (hz >= 1f && hz <= 10f && b.size.y <= 1.6f) hitC = hit.collider;
                    }
                if (!hitC) { Info("halo: no desk-sized renderer standing on the floor in view, and no collider of its size up the view's middle"); done(null); yield break; }
                start = hitC.bounds; deskName = $"collider '{hitC.name}'";
            }
            var box = start;
            var near = start; near.Expand(0.1f);
            var parts = new List<string>();
            foreach (var r in rends)
            {
                if (r == desk) continue;
                var b = r.bounds;
                if (!b.Intersects(near) || b.size.y < 0.1f || b.size.y > 1.6f || b.min.y > floorY + 1.2f || Mathf.Max(b.size.x, b.size.z) > 10f) continue;
                box.Encapsulate(b); parts.Add(r.name);
            }
            box.Expand(0.03f);
            Info($"halo: the desk: {deskName} with {parts.Count} renderers touching it ({string.Join(", ", parts.Take(8))}); box {box.min} to {box.max}");

            var kind = new byte[w * h];
            int minX = w, maxX = -1, minY = h, maxY = -1, nf = 0, nd = 0;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x; float zz = z[i];
                    if (zz <= 0f || zz >= 0.99f * f) continue;
                    var p = World(x, y, bottomUpRows);
                    if (Mathf.Abs(p.y - floorY) < 0.04f) { kind[i] = 1; nf++; }
                    else if (p.y > floorY + 0.02f && box.Contains(p))
                    {
                        kind[i] = 2; nd++;
                        if (x < minX) minX = x; if (x > maxX) maxX = x; if (y < minY) minY = y; if (y > maxY) maxY = y;
                    }
                }
            Info($"halo: {nf} floor pixels, {nd} desk pixels (screen box x {minX}-{maxX}, rows {minY}-{maxY} from the bottom)");
            if (nd < 1000) { done(null); yield break; }

            // RT2's normal on the floor round the desk, against the floor's plane (up): the lean GTAO's old normal had there.
            double sumAng = 0, lx = 0, lz = 0; int cnt = 0, bad = 0, over10 = 0;
            int pad = Mathf.RoundToInt(40f * h / 720f);
            for (int y = Mathf.Max(0, minY - pad); y <= Mathf.Min(h - 1, maxY + pad); y++)
                for (int x = Mathf.Max(0, minX - pad); x <= Mathf.Min(w - 1, maxX + pad); x++)
                {
                    int i = y * w + x;
                    if (kind[i] != 1) continue;
                    var nv = new Vector3(Mathf.HalfToFloat(nraw[i * 4]), Mathf.HalfToFloat(nraw[i * 4 + 1]), Mathf.HalfToFloat(nraw[i * 4 + 2])) * 2f - Vector3.one;
                    if (nv.sqrMagnitude < 0.25f || nv.sqrMagnitude > 2f) { bad++; continue; }
                    nv.Normalize();
                    float ang = Mathf.Acos(Mathf.Clamp(nv.y, -1f, 1f)) * Mathf.Rad2Deg;
                    sumAng += ang; if (ang > 10f) over10++;
                    lx += Vector3.Dot(nv, right); lz += Vector3.Dot(nv, Vector3.ProjectOnPlane(fwd, Vector3.up).normalized); cnt++;
                }
            if (cnt > 0)
                Info($"halo: RT2's normal on the floor round the desk ({cnt} px, {bad} unreadable) leans {sumAng / cnt:0.0} degrees from the floor's plane on average, " +
                     $"{100.0 * over10 / cnt:0}% over 10 degrees; its mean lean toward the view's right {lx / cnt:+0.000;-0.000}, away from the camera {lz / cnt:+0.000;-0.000}");

            // The pairs.
            var hv = new HaloView { W = w, H = h, BottomUp = bottomUpRows, Kind = kind, Z = z };
            float s = h / 720f;   // halo-a's 720 rows, where the fringe faded over 12 to 25 px; GTAO's radius in pixels scales with the height
            hv.Rn = Mathf.Max(3, Mathf.RoundToInt(4f * s)); hv.F0 = Mathf.RoundToInt(30f * s); hv.F1 = Mathf.RoundToInt(60f * s);
            int rn = hv.Rn, f1 = hv.F1, f0 = hv.F0;
            int ry0 = Mathf.Max(0, minY - f1 - rn - 2), ry1 = Mathf.Min(h - 1, maxY + f1 + rn + 2), rx0 = Mathf.Max(0, minX - f1 - rn - 2), rx1 = Mathf.Min(w - 1, maxX + f1 + rn + 2);
            for (int y = ry0; y <= ry1; y++)
                for (int x = rx0; x <= rx1; x++)
                {
                    int i = y * w + x;
                    if (kind[i] != 1) continue;
                    int bd = int.MaxValue, bx = 0, by = 0;
                    for (int dy = -rn; dy <= rn; dy++)
                    {
                        int yy = y + dy; if (yy < 0 || yy >= h) continue;
                        for (int dx = -rn; dx <= rn; dx++)
                        {
                            int xx = x + dx; if (xx < 0 || xx >= w) continue;
                            if (kind[yy * w + xx] != 2) continue;
                            int d2 = dx * dx + dy * dy;
                            if (d2 < bd) { bd = d2; bx = xx; by = yy; }
                        }
                    }
                    if (bd == int.MaxValue) continue;
                    float dist = Mathf.Sqrt(bd);
                    if (dist < 2f || dist > rn) continue;
                    float ux = (x - bx) / dist, uy = (y - by) / dist;
                    var far = new List<int>();
                    bool ok = true;
                    for (int k = 1; k <= f1; k++)
                    {
                        int px = Mathf.RoundToInt(x + ux * k), py = Mathf.RoundToInt(y + uy * k);
                        if (px < 0 || py < 0 || px >= w || py >= h || kind[py * w + px] != 1) { ok = false; break; }
                        if (k >= f0 && (k - f0) % 2 == 0) far.Add(py * w + px);
                    }
                    if (!ok || far.Count == 0) continue;
                    hv.Pairs.Add((i, far.ToArray(), z[i] - z[by * w + bx] > 0.3f));
                }
            Info($"halo: {hv.Pairs.Count(p => p.Behind)} pairs behind the desk, {hv.Pairs.Count(p => !p.Behind)} at its base (near 2-{rn} px, far {f0}-{f1} px out)");

            // A picture of them: the desk blue, the near pixels red (behind) or orange (base), the far ones green.
            var px32 = new Color32[w * h];
            for (int i = 0; i < px32.Length; i++) px32[i] = kind[i] == 2 ? new Color32(40, 60, 200, 255) : kind[i] == 1 ? new Color32(70, 70, 70, 255) : new Color32(0, 0, 0, 255);
            foreach (var p in hv.Pairs)
            {
                px32[p.Near] = p.Behind ? new Color32(255, 40, 40, 255) : new Color32(255, 160, 0, 255);
                foreach (var q in p.Far) px32[q] = new Color32(40, 220, 40, 255);
            }
            SavePng("halo-bands", w, h, px32);
            done(hv);
        }

        /// <summary>The screen's luminance in the buffers' row order (GetPixels32's row 0 is the view's bottom).</summary>
        private static float[] HaloLum(Texture2D shot, HaloView hv)
        {
            if (!shot || hv == null || shot.width != hv.W || shot.height != hv.H) { Info($"halo: the screen grab is {(shot ? $"{shot.width}x{shot.height}" : "missing")}, the camera {hv?.W}x{hv?.H}"); return null; }
            var px = shot.GetPixels32();
            var l = new float[px.Length];
            for (int i = 0; i < px.Length; i++)
            {
                int y = i / hv.W, j = hv.BottomUp ? i : (hv.H - 1 - y) * hv.W + i % hv.W;   // into the buffers' row order
                l[j] = (0.2126f * px[i].r + 0.7152f * px[i].g + 0.0722f * px[i].b) / 255f;
            }
            return l;
        }

        /// <summary>The near and far bands' means over the pairs, apart for behind the desk and at its base.</summary>
        private static HaloBands HaloMeasure(HaloView hv, float[] v)
        {
            var r = new HaloBands();
            if (hv == null || v == null || v.Length < hv.W * hv.H) return r;
            double bn = 0, bf = 0, an = 0, af = 0;
            foreach (var p in hv.Pairs)
            {
                double far = 0; foreach (var q in p.Far) far += Mathf.Clamp01(v[q]); far /= p.Far.Length;
                double nr = Mathf.Clamp01(v[p.Near]);
                if (p.Behind) { bn += nr; bf += far; r.Behind++; } else { an += nr; af += far; r.Base++; }
            }
            if (r.Behind > 0) { r.BehindNear = (float)(bn / r.Behind); r.BehindFar = (float)(bf / r.Behind); }
            if (r.Base > 0) { r.BaseNear = (float)(an / r.Base); r.BaseFar = (float)(af / r.Base); }
            return r;
        }
    }
}
