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
// all floor in between (at halo-a's 720 rows; scaled with the height). By how far the floor lies past the desk pixel next to
// it: at the base (under 0.3 m: the contact shadow, which must stay), beside it (0.3 to 1.5 m) and behind it (over 1.5 m);
// the last two are the open floor where the fringe showed. Per case: the near band's mean over the far band's, from the
// screen's luminance and from the AO term (whose picture, the AO alone, is saved beside each shot as <shot>-ao.png), and the
// mean of each pair's excess of near over far where positive, which a local fringe raises however dark the rest is (an
// offline model of the pass shows the floor just past a silhouette darker than the open floor even with exact normals, so a
// mean ratio alone hides a fringe on part of the edge). halo-bands.png shows the pairs.
// Run halo-b got no numbers: on 1.2 (3440x1440) the async readbacks of the depth and RT2 didn't come back, and on 1.1 the
// floor rebuilt from the depth through the camera's pose and matrices came out smeared (its commonest height 0.4 m under the
// floor the rig's ray found, 2572 of a 4-px grid's points), so the desk's height test missed it. Now:
//  - each read is one texture at a time with a ReadPixels fallback, and logs how it went;
//  - the floor is a plane in the raw depth: on a plane the raw depth is affine in the pixel's position (it is affine in 1/z),
//    so a least-squares fit over the pixels where rays from the camera hit the floor's collider needs neither the camera's
//    pose nor its clip planes; floor pixels sit on the fit, the desk's in front of it inside the desk's box on the screen;
//  - the row order comes from the same rays (the fit's spread and the rays' depths in each order);
//  - the camera's pose and matrices are taken as it renders (onPreRender), and the log compares them with the coroutine's,
//    and the rays' depths with the depth's, so a run that still fails says which input is off.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Configuration;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        /// <summary>The pinned view's geometry, row 0 the view's bottom (the screen grab's order): per pixel what it is, and the pairs.</summary>
        private sealed class HaloView
        {
            public int W, H;
            public bool Flip;            // the buffers read back with row 0 at the view's top (flipped into the order above)
            public string How;           // how the depth was read ("async" or "ReadPixels"); the AO term's read is flipped alike
            public byte[] Kind;          // 0 other, 1 floor, 2 desk
            public float[] Z;            // view depth (m)
            public List<(int Near, int[] Far, float Dz)> Pairs = new List<(int, int[], float)>();   // Dz: the floor's depth past the desk pixel's
            public int Class(float dz) => dz < 0.3f ? 0 : dz < 1.5f ? 1 : 2;
            public int Count(int k) => Pairs.Count(p => Class(p.Dz) == k);
            public int Rn, F0, F1;
        }

        /// <summary>The camera as it renders (Camera.onPreRender): the coroutine runs after Update, before the game's LateUpdate.</summary>
        private sealed class HaloCam
        {
            public Matrix4x4 ToWorld, ToCam, Proj; public Vector3 Pos, Fwd; public Quaternion Rot; public float N, F; public int W, H;
            public static HaloCam Of(Camera c) => new HaloCam
            {
                ToWorld = c.cameraToWorldMatrix, ToCam = c.worldToCameraMatrix, Proj = c.projectionMatrix, Pos = c.transform.position,
                Fwd = c.transform.forward, Rot = c.transform.rotation, N = c.nearClipPlane, F = c.farClipPlane, W = c.pixelWidth, H = c.pixelHeight,
            };
            /// <summary>The world direction through pixel (x, y) (row 0 the bottom), scaled to 1 m of view depth.</summary>
            public Vector3 Dir(float x, float y)
            {
                float nx = 2f * (x + 0.5f) / W - 1f, ny = 2f * (y + 0.5f) / H - 1f;
                return ToWorld.MultiplyVector(new Vector3((nx + Proj.m02) / Proj.m00, (ny + Proj.m12) / Proj.m11, -1f));
            }
            /// <summary>A world point's pixel (row 0 the bottom) and view depth.</summary>
            public Vector3 Pixel(Vector3 p)
            {
                var v = ToCam.MultiplyPoint(p); float z = -v.z;
                float nx = v.x * Proj.m00 / z - Proj.m02, ny = v.y * Proj.m11 / z - Proj.m12;
                return new Vector3((nx + 1f) * 0.5f * W - 0.5f, (ny + 1f) * 0.5f * H - 0.5f, z);
            }
            public float Linear(float d) => SystemInfo.usesReversedZBuffer ? N * F / (d * (F - N) + N) : N * F / (F - d * (F - N));
        }

        /// <summary>Per class of pair (0 at the desk's base, the floor under 0.3 m past the desk pixel's depth; 1 beside it, 0.3 to
        /// 1.5 m; 2 behind it, over 1.5 m): the near and far bands' means, and the mean of each pair's excess (near over far - 1)
        /// where it's positive, which a local fringe raises however dark the rest is.</summary>
        private sealed class HaloBands
        {
            public readonly float[] Near = new float[3], Far = new float[3], Pos = new float[3]; public readonly int[] N = new int[3];
            public float PosAll, NearOpen, FarOpen;
            public float Ratio(int k) => Far[k] > 0f ? Near[k] / Far[k] : -1f;
            public float OpenRatio => FarOpen > 0f ? NearOpen / FarOpen : -1f;   // beside and behind together: where the floor is open
            public override string ToString()
            {
                string C(int k, string name) => $"{name} {Near[k]:0.0000}/{Far[k]:0.0000} = {Ratio(k):0.000}, over far {Pos[k]:0.0000} ({N[k]} pairs)";
                return $"{C(0, "at the base")}; {C(1, "beside")}; {C(2, "behind")}; beside and behind {OpenRatio:0.000}; mean excess over far, all {PosAll:0.0000}";
            }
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
                 $"the wetness {HaloOther("_wet", cam)}, the fresh snow {HaloOther("_snow", cam)} (both rewrite the G-buffer's normals GTAO used to read); " +
                 $"screen {Screen.width}x{Screen.height}, camera {(cam ? $"{cam.pixelWidth}x{cam.pixelHeight}" : "none")}");
            if (!cam || _ao1c == null || depthN == null || bloom == null || ao == null || light == null)
            {
                Check("halo: the camera, the AO feature with its DepthNormals switch, and the three settings", false,
                      $"camera {(bool)cam}, AO {_ao1c != null}, DepthNormals {depthN != null}, settings {bloom != null}/{ao != null}/{light != null}");
                yield break;
            }

            // The geometry, once: depth and RT2 at AfterLighting, the desk, the pairs; RT2's lean on the floor (the cause's evidence).
            HaloView hv = null;
            yield return HaloGeometry(cam, view.Stand.y - 0.5f, v => hv = v);   // GoInside stands 0.5 m over the floor its ray finds
            bool geo = hv != null && hv.Count(1) + hv.Count(2) >= 150 && hv.Count(0) >= 50;
            Check("halo: the desk and the floor round it are found in the depth (150 pairs or more beside or behind it, 50 at its base)", geo,
                  hv == null ? "no geometry" : $"{hv.Count(0)} at the base, {hv.Count(1)} beside, {hv.Count(2)} behind");

            var res = new Dictionary<string, (HaloBands Lum, HaloBands Ao, bool HasAo)>();
            IEnumerator Case(string key, string shot)
            {
                yield return Wait(4f);   // the exposure and the AO's 10%-a-frame history
                yield return Shot(shot);
                yield return G13Grab();
                var lum = HaloLum(_g13Grab, hv);
                float[] aoV = null;
                if (AoRunning(cam)) yield return HaloAo(cam, hv, $"{shot}-ao", v => aoV = v);   // the AO term alone (the debug view)
                var l = HaloMeasure(hv, lum);
                var a = HaloMeasure(hv, aoV);
                res[key] = (l, a, aoV != null);
                Info($"halo {key}: luminance {l}" + (aoV != null ? $"; AO term {a}" : AoRunning(cam) ? "; the AO term didn't read back" : "; GTAO not running"));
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

            // The cost (needs no geometry): the GTAO buffer's GPU time with the normals from the depth and from the G-buffer.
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

            if (!geo || res.Count < 6) yield break;
            var fix = res["fix"]; var before = res["before"]; var game = res["game-ao"]; var off0 = res["ao-off"];
            Info($"halo: the mean excess over far (all pairs, luminance): before {before.Lum.PosAll:0.0000}, fix {fix.Lum.PosAll:0.0000}, game's AO {game.Lum.PosAll:0.0000}, " +
                 $"AO forced to 1 {off0.Lum.PosAll:0.0000}, no bloom {res["no-bloom"].Lum.PosAll:0.0000}, no lighting {res["no-lighting"].Lum.PosAll:0.0000} (the floor's own texture gives some)");
            Check("halo: with the fix, the open floor just outside the desk's silhouette is no lighter than the floor 30-60 px out (within 1%, luminance)",
                  fix.Lum.OpenRatio > 0f && fix.Lum.OpenRatio <= 1.01f, $"{fix.Lum.OpenRatio:0.000} (before {before.Lum.OpenRatio:0.000})");
            Check("halo: against the game's AO, the fix adds no fringe (its mean excess over far within 0.01 of the game's, luminance)",
                  fix.Lum.PosAll <= game.Lum.PosAll + 0.01f, $"fix {fix.Lum.PosAll:0.0000}, game's AO {game.Lum.PosAll:0.0000}");
            Check("halo: against the AO forced to 1 (the linear path, no GTAO), the fix adds no fringe (within 0.01, luminance)",
                  fix.Lum.PosAll <= off0.Lum.PosAll + 0.01f, $"fix {fix.Lum.PosAll:0.0000}, AO forced to 1 {off0.Lum.PosAll:0.0000}");
            if (fix.HasAo && before.HasAo)
            {
                Check("halo: in the AO term, the fix's open floor next to the silhouette is no lighter than further out (within 1%)",
                      fix.Ao.OpenRatio > 0f && fix.Ao.OpenRatio <= 1.01f, $"{fix.Ao.OpenRatio:0.000} (before {before.Ao.OpenRatio:0.000})");
                Check("halo: in the AO term, the fix leaves no local fringe (the mean excess over far under 0.01)",
                      fix.Ao.PosAll < 0.01f, $"{fix.Ao.PosAll:0.0000} (before {before.Ao.PosAll:0.0000})");
                Check("halo: the floor at the desk's base still darkens with the fix (the AO term near it under 97% of further out)",
                      fix.Ao.Ratio(0) > 0f && fix.Ao.Ratio(0) < 0.97f, $"{fix.Ao.Ratio(0):0.000} (before {before.Ao.Ratio(0):0.000})");
                Check("halo: the before shows the fringe the fix removes (its AO term's mean excess over far 0.02 above the fix's)",
                      before.Ao.PosAll > fix.Ao.PosAll + 0.02f, $"before {before.Ao.PosAll:0.0000}, fix {fix.Ao.PosAll:0.0000}");
                Info($"halo: the open floor's AO term (the far band beside and behind the desk): before {before.Ao.FarOpen:0.000}, fix {fix.Ao.FarOpen:0.000}");
            }
            else Check("halo: the AO term read back for the fix and the before", false);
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

        /// <summary>A render texture's texels as stored, one texture at a time: the async readback (10 s), or ReadPixels if that
        /// fails (run halo-b: 1.2's 3440x1440 reads of the depth and RT2, requested together, didn't come back). done gets the bytes
        /// (4 a texel: fmt is RFloat or RGBA32) and how they were read, or null.</summary>
        private static IEnumerator HaloRead(RenderTexture rt, TextureFormat fmt, string what, Action<byte[], string> done)
        {
            int need = rt.width * rt.height * 4;
            float t0 = Time.realtimeSinceStartup;
            var req = AsyncGPUReadback.Request(rt, 0, fmt);
            while (!req.done && Time.realtimeSinceStartup - t0 < 10f) yield return null;
            float ms = (Time.realtimeSinceStartup - t0) * 1000f;
            string why;
            if (req.done && !req.hasError)
            {
                var b = req.GetData<byte>().ToArray();
                if (b.Length >= need) { done(b, "async"); yield break; }
                why = $"gave {b.Length} bytes for {need}";
            }
            else why = req.done ? $"failed after {ms:0} ms" : "didn't finish in 10 s";
            var was = RenderTexture.active;
            var tex = new Texture2D(rt.width, rt.height, fmt, false, true);
            byte[] raw = null;
            try
            {
                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0, false);
                tex.Apply(false);
                raw = tex.GetRawTextureData();
            }
            catch (Exception ex) { Info($"halo: {what}: ReadPixels threw {ex.GetType().Name}: {ex.Message}"); }
            finally { RenderTexture.active = was; UnityEngine.Object.Destroy(tex); }
            bool ok = raw != null && raw.Length >= need;
            Info($"halo: {what} ({rt.width}x{rt.height} {fmt}): the async readback {why}; ReadPixels {(ok ? "read it" : $"didn't either ({raw?.Length ?? 0} bytes)")}");
            done(ok ? raw : null, "ReadPixels");
        }

        private static void HaloFlipRows(byte[] a, int rowBytes, int h)
        {
            var tmp = new byte[rowBytes];
            for (int y = 0; y < h / 2; y++)
            {
                int a0 = y * rowBytes, a1 = (h - 1 - y) * rowBytes;
                Buffer.BlockCopy(a, a0, tmp, 0, rowBytes); Buffer.BlockCopy(a, a1, a, a0, rowBytes); Buffer.BlockCopy(tmp, 0, a, a1, rowBytes);
            }
        }

        /// <summary>The camera's raw depth and RT2 copied at AfterLighting (where the mod's own passes read both) through the mod's
        /// GBufferCopy, read back; the row order and the floor's plane from rays at the floor's collider; the desk; the pairs.</summary>
        private IEnumerator HaloGeometry(Camera cam, float floorRay, Action<HaloView> done)
        {
            var sh = GiCopyShader();
            if (!sh || !sh.isSupported) { Info("halo: the mod's GBufferCopy shader is missing"); done(null); yield break; }
            int w = cam.pixelWidth, h = cam.pixelHeight;
            var mat = new Material(sh) { hideFlags = HideFlags.HideAndDontSave };
            var dRt = new RenderTexture(w, h, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear) { name = "GO halo depth", hideFlags = HideFlags.HideAndDontSave };
            var nRt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear) { name = "GO halo normals", hideFlags = HideFlags.HideAndDontSave };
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
            HaloCam st = null;
            Camera.CameraCallback pre = c => { if (c == cam) st = HaloCam.Of(c); };
            byte[] dB = null, nB = null; string dHow = null, nHow = null;
            var co = HaloCam.Of(cam);   // the coroutine's view of the camera, against the render's
            try
            {
                Camera.onPreRender += pre;
                cam.AddCommandBuffer(CameraEvent.AfterLighting, cb);
                yield return Frames(3);
                cam.RemoveCommandBuffer(CameraEvent.AfterLighting, cb);
                Camera.onPreRender -= pre;
                yield return HaloRead(dRt, TextureFormat.RFloat, "the depth", (b, how) => { dB = b; dHow = how; });
                yield return HaloRead(nRt, TextureFormat.RGBA32, "RT2", (b, how) => { nB = b; nHow = how; });
            }
            finally
            {
                Camera.onPreRender -= pre;
                if (cam) cam.RemoveCommandBuffer(CameraEvent.AfterLighting, cb);
                cb.Release(); dRt.Release(); nRt.Release();
                UnityEngine.Object.Destroy(dRt); UnityEngine.Object.Destroy(nRt); UnityEngine.Object.Destroy(sentinel); UnityEngine.Object.Destroy(mat);
            }
            if (st == null) { Info("halo: the camera never rendered while the capture was on"); done(null); yield break; }
            Info($"halo: read the depth ({dHow ?? "not at all"}) and RT2 ({nHow ?? "not at all"}); the camera as it rendered against the coroutine's: " +
                 $"{(st.Pos - co.Pos).magnitude:0.000} m and {Quaternion.Angle(st.Rot, co.Rot):0.00} degrees apart, projection {(st.Proj == co.Proj ? "the same" : "different")}, " +
                 $"near {st.N} far {st.F}, m00 {st.Proj.m00:0.0000} m11 {st.Proj.m11:0.0000} m02 {st.Proj.m02:0.0000} m12 {st.Proj.m12:0.0000}, {st.W}x{st.H}, reversed Z {SystemInfo.usesReversedZBuffer}");
            if (dB == null || st.W != w || st.H != h) { done(null); yield break; }
            var depth = new float[w * h];
            Buffer.BlockCopy(dB, 0, depth, 0, w * h * 4);
            dB = null;
            bool rev = SystemInfo.usesReversedZBuffer;
            float U(float d) => rev ? d : 1f - d;   // grows toward the camera, affine in 1/z
            {
                int unw = 0, zero = 0; foreach (var d in depth) { if (d <= -6f) unw++; else if (d == 0f) zero++; }
                if (unw + zero > depth.Length / 2) { Info($"halo: the depth copy is mostly unwritten ({unw}) or 0 ({zero}): ResolvedDepth didn't bind"); done(null); yield break; }
            }

            // Rays from the camera as it rendered through a grid of pixels in the lower 70% of the view; those that hit the floor's
            // collider (up-facing, within 15 cm of the rig's floor) are the floor's seeds.
            const int mask = ~((1 << 2) | (1 << 5));   // not Ignore Raycast, not UI
            var hits = new List<(int X, int Y, float Zr, bool Up, float Py)>();
            int step = Mathf.Max(4, h / 60);
            for (int y = step / 2; y < h * 7 / 10; y += step)
                for (int x = step / 2; x < w; x += step)
                {
                    var dir = st.Dir(x, y);
                    if (!Physics.Raycast(st.Pos, dir.normalized, out var hit, 80f, mask, QueryTriggerInteraction.Ignore)) continue;
                    if (hit.rigidbody && !hit.rigidbody.isKinematic) continue;   // a ragdoll's or a prop's: may be posed off its drawing
                    hits.Add((x, y, Vector3.Dot(hit.point - st.Pos, st.Fwd), hit.normal.y > 0.95f, hit.point.y));
                }
            // The floor's height: the commonest up-facing hit (5 cm bins) from 2 m under the rig's to 0.5 m over it. The rig's floor
            // is the highest under a roof near its stand, which can be a step or the desk's own top (halo-c: 59.24 with no hits
            // within 15 cm; halo-d, within 1 m: 58.71, the desk's top, with the hall's floor about 57.7).
            float rigFloor = floorRay;
            var bins = hits.Where(r => r.Up && r.Py > rigFloor - 2f && r.Py < rigFloor + 0.5f).GroupBy(r => Mathf.RoundToInt(r.Py * 20f)).OrderByDescending(g => g.Count()).FirstOrDefault();
            if (bins != null) floorRay = bins.Average(r => r.Py);
            var rays = hits.Select(r => (r.X, r.Y, r.Zr, Floor: r.Up && Mathf.Abs(r.Py - floorRay) < 0.15f)).ToList();
            int nFloor = rays.Count(r => r.Floor);
            Info($"halo: {rays.Count} rays hit something, {nFloor} the floor's collider near y {floorRay:0.00} (the rig's {rigFloor:0.00})");
            if (nFloor < 30) { done(null); yield break; }

            // Each row order: the floor's plane fitted to the seeds' raw depth, its spread, and the rays' depths against the depth's.
            int Row(int y, bool flip) => flip ? h - 1 - y : y;
            (double A, double B, double C, float Spread, int Kept) FitFloor(bool flip)
            {
                var pts = rays.Where(r => r.Floor).Select(r => (x: (double)r.X / w, y: (double)r.Y / h, u: (double)U(depth[Row(r.Y, flip) * w + r.X]))).Where(p => p.u > 0).ToList();
                double a = 0, b = 0, c = 0;
                for (int pass = 0; pass < 3 && pts.Count >= 10; pass++)
                {
                    if (!HaloSolve(pts, out a, out b, out c)) break;
                    var res = pts.Select(p => Math.Abs((a * p.x + b * p.y + c) / p.u - 1)).OrderBy(v => v).ToList();
                    double cut = Math.Max(0.004, 3 * res[res.Count / 2]);
                    var keep = pts.Where(p => Math.Abs((a * p.x + b * p.y + c) / p.u - 1) < cut).ToList();
                    if (keep.Count == pts.Count) break;
                    pts = keep;
                }
                if (pts.Count < 10 || !HaloSolve(pts, out a, out b, out c)) return (0, 0, 0, float.MaxValue, 0);
                var r2 = pts.Select(p => Math.Abs((a * p.x + b * p.y + c) / p.u - 1)).OrderBy(v => v).ToList();
                return (a, b, c, (float)r2[r2.Count / 2], pts.Count);
            }
            (int Close, float Ratio) Rays(bool flip)
            {
                var ratios = new List<float>();
                foreach (var r in rays)
                {
                    float d = depth[Row(r.Y, flip) * w + r.X];
                    if (d <= 0f || d >= 1f) continue;
                    ratios.Add(r.Zr / st.Linear(d));
                }
                if (ratios.Count == 0) return (0, 0f);
                ratios.Sort();
                return (ratios.Count(v => Mathf.Abs(v - 1f) < 0.02f), ratios[ratios.Count / 2]);
            }
            var fitB = FitFloor(false); var fitT = FitFloor(true);
            var rayB = Rays(false); var rayT = Rays(true);
            bool flipRows = fitT.Spread < fitB.Spread;
            Info($"halo: row order: with row 0 the view's bottom, the floor's plane fits {fitB.Kept} seeds to a median {fitB.Spread:P3} and {rayB.Close} of {rays.Count} rays' depths are within 2% " +
                 $"of the depth's (median ratio {rayB.Ratio:0.0000}); with it the top, {fitT.Kept} seeds to {fitT.Spread:P3}, {rayT.Close} rays (ratio {rayT.Ratio:0.0000}); using the {(flipRows ? "top" : "bottom")}");
            var fit = flipRows ? fitT : fitB;
            float kz = flipRows ? rayT.Ratio : rayB.Ratio;
            if (fit.Kept < 10 || fit.Spread > 0.01f) { Info("halo: no plane fits the floor's seeds (median off it over 1%)"); done(null); yield break; }
            if (kz > 0.5f && kz < 2f && Mathf.Abs(kz - 1f) > 0.02f) Info($"halo: the depth's metres are scaled by the rays' median ratio {kz:0.0000} (the camera's clip planes as read don't match the render's)");
            else kz = 1f;
            if (flipRows)
            {
                var db = new byte[w * h * 4]; Buffer.BlockCopy(depth, 0, db, 0, db.Length); HaloFlipRows(db, w * 4, h); Buffer.BlockCopy(db, 0, depth, 0, db.Length);
                if (nB != null) HaloFlipRows(nB, w * 4, h);
            }

            // The desk: the renderer of about its size standing on the rig's floor, nearest the view's middle, with what touches it
            // (not skinned: the clerk behind it is, and the player). Projected through the camera as it rendered.
            var rends = UnityEngine.Object.FindObjectsOfType<Renderer>().Where(r => r && r.enabled && !(r is SkinnedMeshRenderer) && !(r is ParticleSystemRenderer)).ToArray();
            Renderer desk = null; float bestOff = 1f; bool whole = false;
            var near = new List<(Renderer R, float Off, string Why)>();
            foreach (var r in rends)
            {
                var b = r.bounds; float hz = Mathf.Max(b.size.x, b.size.z);
                if ((b.center - st.Pos).magnitude > 40f) continue;
                var pc = st.Pixel(b.center);
                if (pc.z <= 0f || pc.x < 0f || pc.x > w || pc.y < 0f || pc.y > h) continue;
                float off = Mathf.Abs(pc.x / w - 0.5f);
                string why = b.size.y < 0.3f || b.size.y > 1.6f ? "height" : hz < 0.5f || hz > 10f ? "width" : Mathf.Abs(b.min.y - floorRay) > 0.3f ? "base" : pc.x < 0.15f * w || pc.x > 0.85f * w ? "side" : null;
                if (hz >= 0.5f && hz <= 15f && b.size.y < 3f) near.Add((r, off, why));
                if (why != null) continue;
                bool w2 = hz >= 2f;   // the whole desk, against a piece of it (a ring drawn in parts grows back from one)
                if ((w2 && !whole) || (w2 == whole && off < bestOff)) { bestOff = off; desk = r; whole = w2; }
            }
            Info($"halo: renderers 0.5-15 m wide in view, nearest the middle: " + string.Join("; ", near.OrderBy(q => q.Off).Take(8).Select(q =>
                 $"'{q.R.name}' size {q.R.bounds.size.x:0.0}x{q.R.bounds.size.y:0.00}x{q.R.bounds.size.z:0.0} base {q.R.bounds.min.y:0.00} {(q.Why == null ? "fits" : "off on " + q.Why)}")));
            if (!desk) { Info("halo: no desk-sized renderer standing on the floor in view"); done(null); yield break; }
            var box = desk.bounds;
            var parts = new List<Renderer> { desk };
            for (int pass = 0; pass < 4; pass++)   // what touches it, and what touches that, up to 10 m across
            {
                var touch = box; touch.Expand(0.1f);
                int added = 0;
                foreach (var r in rends)
                {
                    if (parts.Contains(r)) continue;
                    var b = r.bounds;
                    if (!b.Intersects(touch) || b.size.y < 0.1f || b.size.y > 1.6f || b.min.y > floorRay + 1.2f || b.min.y < floorRay - 0.3f || Mathf.Max(b.size.x, b.size.z) > 10f) continue;
                    var grown = box; grown.Encapsulate(b);
                    if (Mathf.Max(grown.size.x, grown.size.z) > 10f) continue;
                    box = grown; parts.Add(r); added++;
                }
                if (added == 0) break;
            }
            float sx0 = float.MaxValue, sx1 = float.MinValue, sy0 = float.MaxValue, sy1 = float.MinValue, sz0 = float.MaxValue, sz1 = float.MinValue;
            for (int k = 0; k < 8; k++)
            {
                var p = st.Pixel(new Vector3((k & 1) != 0 ? box.max.x : box.min.x, (k & 2) != 0 ? box.max.y + 1.8f : box.min.y, (k & 4) != 0 ? box.max.z : box.min.z));   // + the clerk's height
                sx0 = Mathf.Min(sx0, p.x); sx1 = Mathf.Max(sx1, p.x); sy0 = Mathf.Min(sy0, p.y); sy1 = Mathf.Max(sy1, p.y); sz0 = Mathf.Min(sz0, p.z); sz1 = Mathf.Max(sz1, p.z);
            }
            int mg = 8 + w / 50;
            int bx0 = Mathf.Clamp((int)sx0 - mg, 0, w - 1), bx1 = Mathf.Clamp((int)sx1 + mg, 0, w - 1), by0 = Mathf.Clamp((int)sy0 - mg, 0, h - 1), by1 = Mathf.Clamp((int)sy1 + mg, 0, h - 1);
            Info($"halo: the desk '{desk.name}' ({(whole ? "whole" : "a piece")}) with {parts.Count - 1} renderers touching it ({string.Join(", ", parts.Skip(1).Take(8).Select(r => r.name))}); " +
                 $"box {box.min} to {box.max}, on the screen x {bx0}-{bx1}, rows {by0}-{by1} from the bottom, view depth {sz0:0.0}-{sz1:0.0} m");

            // Floor: on the plane (within 0.15% of its raw depth, about 2 cm at 14 m). Desk: in front of the plane, inside the desk's box
            // on the screen and in depth (the wall behind it is in front of the floor's plane too).
            var hv = new HaloView { W = w, H = h, Flip = flipRows, How = dHow };
            float s = h / 720f;   // halo-a's 720 rows, where the fringe faded over 12 to 25 px; GTAO's radius in pixels scales with the height
            hv.Rn = Mathf.Max(3, Mathf.RoundToInt(4f * s)); hv.F0 = Mathf.RoundToInt(30f * s); hv.F1 = Mathf.RoundToInt(60f * s);
            int rn = hv.Rn, f0 = hv.F0, f1 = hv.F1;
            int rx0 = Mathf.Max(0, bx0 - f1 - rn - 2), rx1 = Mathf.Min(w - 1, bx1 + f1 + rn + 2), ry0 = Mathf.Max(0, by0 - f1 - rn - 2), ry1 = Mathf.Min(h - 1, by1 + f1 + rn + 2);
            var kind = new byte[w * h];
            var z = new float[w * h];
            float tol = Mathf.Max(0.0015f, 3f * fit.Spread);
            int nf = 0, nd = 0;
            for (int y = ry0; y <= ry1; y++)
                for (int x = rx0; x <= rx1; x++)
                {
                    int i = y * w + x; float d = depth[i];
                    if (d <= 0f || d >= 1f) continue;
                    z[i] = st.Linear(d) * kz;
                    double uf = fit.A * x / w + fit.B * y / h + fit.C;
                    double r = uf > 0 ? U(d) / uf - 1 : 1;   // over the plane's horizon: in front of it
                    if (Math.Abs(r) < tol) { kind[i] = 1; nf++; }
                    else if (r > 2 * tol && x >= bx0 && x <= bx1 && y >= by0 && y <= by1 && z[i] > sz0 - 0.3f && z[i] < sz1 + 0.3f) { kind[i] = 2; nd++; }
                }
            hv.Kind = kind; hv.Z = z;
            Info($"halo: {nf} floor pixels and {nd} desk pixels round the desk (the floor within {tol:P2} of its plane's raw depth)");
            if (nd < 1000 || nf < 1000) { done(null); yield break; }

            // RT2 on the floor round the desk, left and right of its middle (halo-b's before AO: the right half of the floor grey),
            // against the floor's plane from the depth (the rays' world points on it, through the camera as it rendered).
            if (nB != null)
            {
                int mid = (bx0 + bx1) / 2;
                var sum = new Vector3[2]; var ang = new double[2]; var cnt = new int[2]; var over = new int[2];
                for (int y = ry0; y <= ry1; y++)
                    for (int x = rx0; x <= rx1; x++)
                    {
                        int i = y * w + x;
                        if (kind[i] != 1) continue;
                        var nv = new Vector3(nB[i * 4] / 255f, nB[i * 4 + 1] / 255f, nB[i * 4 + 2] / 255f) * 2f - Vector3.one;
                        if (nv.sqrMagnitude < 0.25f) continue;
                        nv.Normalize();
                        int side = x < mid ? 0 : 1;
                        float a = Mathf.Acos(Mathf.Clamp(nv.y, -1f, 1f)) * Mathf.Rad2Deg;
                        sum[side] += nv; ang[side] += a; cnt[side]++; if (a > 10f) over[side]++;
                    }
                Vector3 P(int x, int y) => st.Pos + st.Dir(x, y) * z[y * w + x];
                Vector3 planeN = Vector3.zero;
                int cx = Mathf.Clamp(mid, rx0 + 40, rx1 - 40), cyy = Mathf.Max(ry0, by0 - f1);
                if (kind[cyy * w + cx - 40] == 1 && kind[cyy * w + cx + 40] == 1 && cyy + 40 <= ry1 && kind[(cyy + 40) * w + cx] == 1)
                    planeN = Vector3.Cross(P(cx + 40, cyy) - P(cx - 40, cyy), P(cx, cyy + 40) - P(cx - 40, cyy)).normalized;
                if (planeN.y < 0f) planeN = -planeN;
                string Side(int k) => cnt[k] == 0 ? "none" :
                    $"{cnt[k]} px, mean lean from up {ang[k] / cnt[k]:0.0} degrees ({100.0 * over[k] / cnt[k]:0}% over 10), mean normal {(sum[k] / cnt[k]).normalized}" +
                    (planeN != Vector3.zero ? $", {Vector3.Angle((sum[k] / cnt[k]).normalized, planeN):0.0} degrees off the depth's plane" : "");
                Info($"halo: RT2 on the floor round the desk: left {Side(0)}; right {Side(1)}; the floor's plane from the depth {(planeN != Vector3.zero ? $"{planeN}, {Vector3.Angle(planeN, Vector3.up):0.0} degrees from up" : "not sampled")}");
            }

            // The pairs: the nearest desk pixel within rn of each floor pixel (stamped from the desk's edge), then the line outward.
            int rw = rx1 - rx0 + 1, rh = ry1 - ry0 + 1;
            var bestD = new int[rw * rh]; var src = new int[rw * rh];
            for (int j = 0; j < bestD.Length; j++) bestD[j] = int.MaxValue;
            for (int y = ry0; y <= ry1; y++)
                for (int x = rx0; x <= rx1; x++)
                {
                    int i = y * w + x;
                    if (kind[i] != 2) continue;
                    bool edge = (x > 0 && kind[i - 1] != 2) || (x < w - 1 && kind[i + 1] != 2) || (y > 0 && kind[i - w] != 2) || (y < h - 1 && kind[i + w] != 2);
                    if (!edge) continue;
                    for (int dy = -rn; dy <= rn; dy++)
                    {
                        int yy = y + dy; if (yy < ry0 || yy > ry1) continue;
                        for (int dx = -rn; dx <= rn; dx++)
                        {
                            int xx = x + dx; if (xx < rx0 || xx > rx1) continue;
                            int d2 = dx * dx + dy * dy, j = (yy - ry0) * rw + (xx - rx0);
                            if (d2 <= rn * rn && d2 < bestD[j]) { bestD[j] = d2; src[j] = i; }
                        }
                    }
                }
            for (int y = ry0; y <= ry1; y++)
                for (int x = rx0; x <= rx1; x++)
                {
                    int i = y * w + x, j = (y - ry0) * rw + (x - rx0);
                    if (kind[i] != 1 || bestD[j] < 4 || bestD[j] == int.MaxValue) continue;
                    int si = src[j], sx = si % w, sy = si / w;
                    float dist = Mathf.Sqrt(bestD[j]), ux = (x - sx) / dist, uy = (y - sy) / dist;
                    var far = new List<int>();
                    bool ok = true;
                    for (int k = 1; k <= f1; k++)
                    {
                        int px = Mathf.RoundToInt(x + ux * k), py = Mathf.RoundToInt(y + uy * k);
                        if (px < 0 || py < 0 || px >= w || py >= h || kind[py * w + px] != 1) { ok = false; break; }
                        if (k >= f0 && (k - f0) % 2 == 0) far.Add(py * w + px);
                    }
                    if (!ok || far.Count == 0) continue;
                    hv.Pairs.Add((i, far.ToArray(), z[i] - z[si]));
                }
            Info($"halo: pairs {hv.Count(0)} at the desk's base (the floor under 0.3 m past it), {hv.Count(1)} beside it (0.3 to 1.5 m), {hv.Count(2)} behind it (near 2-{rn} px, far {f0}-{f1} px out)");

            // A picture of them: the desk blue, the near pixels orange (base), yellow (beside) or red (behind), the far ones green.
            var px32 = new Color32[w * h];
            for (int i = 0; i < px32.Length; i++) px32[i] = kind[i] == 2 ? new Color32(40, 60, 200, 255) : kind[i] == 1 ? new Color32(70, 70, 70, 255) : new Color32(0, 0, 0, 255);
            foreach (var p in hv.Pairs)
            {
                int k = hv.Class(p.Dz);
                px32[p.Near] = k == 2 ? new Color32(255, 40, 40, 255) : k == 1 ? new Color32(255, 240, 0, 255) : new Color32(255, 140, 0, 255);
                foreach (var q in p.Far) px32[q] = new Color32(40, 220, 40, 255);
            }
            SavePng("halo-bands", w, h, px32);
            done(hv);
        }

        /// <summary>Least squares u = a x + b y + c (x and y as fractions of the view, so the sums stay well conditioned).</summary>
        private static bool HaloSolve(List<(double x, double y, double u)> p, out double a, out double b, out double c)
        {
            double sxx = 0, sxy = 0, sx = 0, syy = 0, sy = 0, n = p.Count, sxu = 0, syu = 0, su = 0;
            foreach (var q in p) { sxx += q.x * q.x; sxy += q.x * q.y; sx += q.x; syy += q.y * q.y; sy += q.y; sxu += q.x * q.u; syu += q.y * q.u; su += q.u; }
            double det = sxx * (syy * n - sy * sy) - sxy * (sxy * n - sy * sx) + sx * (sxy * sy - syy * sx);
            a = b = c = 0;
            if (Math.Abs(det) < 1e-12) return false;
            a = (sxu * (syy * n - sy * sy) - sxy * (syu * n - sy * su) + sx * (syu * sy - syy * su)) / det;
            b = (sxx * (syu * n - su * sy) - sxu * (sxy * n - sy * sx) + sx * (sxy * su - syu * sx)) / det;
            c = (sxx * (syy * su - sy * syu) - sxy * (sxy * su - syu * sx) + sxu * (sxy * sy - syy * sx)) / det;
            return true;
        }

        /// <summary>The AO term alone (AoCompose pass 2 into a float target), read as the depth was and in its row order; saved
        /// as file.png, upright.</summary>
        private IEnumerator HaloAo(Camera cam, HaloView hv, string file, Action<float[]> done)
        {
            var fin = AoFinal(cam);
            var mat = _ao1c.GetType().GetField("_compose", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(_ao1c) as Material;
            if (!fin || !fin.IsCreated() || !mat) { Info($"halo: no AO term or compose material to read ({(fin ? "term" : "no term")}, {(mat ? "material" : "no material")})"); done(null); yield break; }
            int w = fin.width, h = fin.height;
            var rt = new RenderTexture(w, h, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear) { name = "GO halo ao read", hideFlags = HideFlags.HideAndDontSave };
            rt.Create();
            byte[] b = null; string how = null;
            try
            {
                var cb = new CommandBuffer { name = "GO halo ao read" };
                cb.SetRenderTarget(rt);
                cb.SetGlobalTexture("_GOAo", fin);
                cb.DrawProcedural(Matrix4x4.identity, mat, 2, MeshTopology.Triangles, 3);
                Graphics.ExecuteCommandBuffer(cb);
                cb.Release();
                yield return HaloRead(rt, TextureFormat.RFloat, "the AO term", (x, y) => { b = x; how = y; });
            }
            finally { rt.Release(); UnityEngine.Object.Destroy(rt); }
            if (b == null) { done(null); yield break; }
            if (hv != null && hv.Flip) HaloFlipRows(b, w * 4, h);
            if (hv != null && how != hv.How) Info($"halo: the AO term was read by {how}, the depth by {hv.How}: their row orders are taken to agree");
            var v = new float[w * h];
            Buffer.BlockCopy(b, 0, v, 0, v.Length * 4);
            var px = new Color32[v.Length];
            for (int i = 0; i < v.Length; i++) { byte g = (byte)Mathf.RoundToInt(Mathf.Clamp01(v[i]) * 255f); px[i] = new Color32(g, g, g, 255); }
            SavePng(file, w, h, px);
            done(v);
        }

        /// <summary>The screen's luminance (GetPixels32's row 0 is the view's bottom, the geometry's order).</summary>
        private static float[] HaloLum(Texture2D shot, HaloView hv)
        {
            if (!shot || hv == null) return null;
            if (shot.width != hv.W || shot.height != hv.H) { Info($"halo: the screen grab is {shot.width}x{shot.height}, the camera {hv.W}x{hv.H}"); return null; }
            var px = shot.GetPixels32();
            var l = new float[px.Length];
            for (int i = 0; i < px.Length; i++) l[i] = (0.2126f * px[i].r + 0.7152f * px[i].g + 0.0722f * px[i].b) / 255f;
            return l;
        }

        /// <summary>The near and far bands' means per class of pair, and the mean positive excess of near over far.</summary>
        private static HaloBands HaloMeasure(HaloView hv, float[] v)
        {
            var r = new HaloBands();
            if (hv == null || v == null || v.Length < hv.W * hv.H) return r;
            var sn = new double[3]; var sf = new double[3]; var sp = new double[3];
            double all = 0;
            foreach (var p in hv.Pairs)
            {
                double far = 0; foreach (var q in p.Far) far += Mathf.Clamp01(v[q]); far /= p.Far.Length;
                double nr = Mathf.Clamp01(v[p.Near]);
                int k = hv.Class(p.Dz);
                double ex = far > 1e-4 ? Math.Max(0, nr / far - 1) : 0;
                sn[k] += nr; sf[k] += far; sp[k] += ex; r.N[k]++; all += ex;
            }
            for (int k = 0; k < 3; k++)
                if (r.N[k] > 0) { r.Near[k] = (float)(sn[k] / r.N[k]); r.Far[k] = (float)(sf[k] / r.N[k]); r.Pos[k] = (float)(sp[k] / r.N[k]); }
            int open = r.N[1] + r.N[2];
            if (open > 0) { r.NearOpen = (float)((sn[1] + sn[2]) / open); r.FarOpen = (float)((sf[1] + sf[2]) / open); }
            if (hv.Pairs.Count > 0) r.PosAll = (float)(all / hv.Pairs.Count);
            return r;
        }
    }
}
