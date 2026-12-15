// Graphics Overhaul self-test, mode light-g0: the three risks of option B in the lighting plan's step 1g (linear lighting
// for deferred surfaces), tested before building it (strategy.md, "1g", review 2):
//   1. a write-back into the camera target at AfterLighting: an identity write leaves the screen as it was (so the sky,
//      the water, the clouds, fog and forward objects still draw after it, depth bound); a write of 0 lands on
//      non-background pixels only (the stencil), checked against the depth, with Unity's stencil global and with 128;
//      also with only the sky in view;
//   2. the cameras that render inside a gameplay camera's bracket (the mod's OnBeforeRender to OnAfterRender): names,
//      rendering paths, targets, whether they carry the gameplay camera's command buffers, and the C#-set gate's value;
//   3. what's left in the light buffer once the assumed ambient is taken out, the background masked by the depth:
//      outdoors (village, sea, night) and indoors (the hospital), with the SH's L2 band in the G-buffer pass and with it
//      moved out of it.
// Needs the go-lighttest bundle embedded (run.sh: LIGHT_BUNDLE) with Hidden/GraphicsOverhaul/G0Probe. Mode light-g0-wb runs
// section 1 only.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private Material _g0Mat;
        private CommandBuffer _g0Wb, _g0Lb;
        private Camera _g0WbCam, _g0LbCam;
        private RenderTexture _g0Pre, _g0Post, _g0Depth, _g0Left;
        private ModCameraHook _g0Hook, _g0HookAfter;
        private bool _g0LeftOn, _g0NoL2;
        private SphericalHarmonicsL2 _g0ProbeWas;
        private bool _g0ProbeSaved;
        private static readonly int IdG0Src = Shader.PropertyToID("_GOG0Src"), IdG0Scale = Shader.PropertyToID("_GOG0Scale"),
            IdG0Depth = Shader.PropertyToID("_GOG0Depth"), IdG0Buf0 = Shader.PropertyToID("_GOG0Buf0"), IdG0Buf2 = Shader.PropertyToID("_GOG0Buf2");
        private static readonly int[] IdG0SH =
        {
            Shader.PropertyToID("_GOG0SHAr"), Shader.PropertyToID("_GOG0SHAg"), Shader.PropertyToID("_GOG0SHAb"),
            Shader.PropertyToID("_GOG0SHBr"), Shader.PropertyToID("_GOG0SHBg"), Shader.PropertyToID("_GOG0SHBb"), Shader.PropertyToID("_GOG0SHC"),
        };

        private IEnumerator LightG0(bool writeBackOnly = false)
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            ShadowsOff();
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            _ao1c = ModField("_ao");
            var cloudsOn = ModConfig("Clouds", "Enabled");
            var lightOn = ModConfig("Lighting", "Enabled");
            bool loaded = _skyMode != null && clouds != null && _light1d != null && _ao1c != null && cloudsOn != null && lightOn != null;
            Check("light-g0: the mod is loaded with its clouds, lighting and AO", loaded);
            if (!loaded) yield break;
            if (!LoadG0()) yield break;
            string modeWas = _skyMode.GetSerializedValue(), cloudsWas = cloudsOn.GetSerializedValue(), lightWas = lightOn.GetSerializedValue();
            _restore.Add(() =>
            {
                _skyMode.SetSerializedValue(modeWas); cloudsOn.SetSerializedValue(cloudsWas); lightOn.SetSerializedValue(lightWas);
                Force(clouds, null);
            });
            _restore.Insert(0, G0Teardown);
            cloudsOn.SetSerializedValue("true");
            yield return SetMode("Overhaul");
            lightOn.SetSerializedValue("true");
            yield return ClearWeather();
            var fair = CloudMoods.First(m => m.Name == "fair").Mood;
            Force(clouds, fair);
            var village = IslandSpots[0];
            var sea = SkySpots[1];
            var up = SkySpots[2];

            yield return Guard("light-g0 write-back", G0WriteBackTest(sea, up), 300f);
            if (!writeBackOnly)
            {
                yield return Guard("light-g0 bracket", G0Bracket(village, sea), 180f);
                yield return Guard("light-g0 leftovers", G0Leftovers(village, sea), 900f);
            }
            Unpin();
        }

        private bool LoadG0()
        {
            if (!LoadLightBundle()) return false;
            var sh = _lightShaders.FirstOrDefault(s => s && s.name == "Hidden/GraphicsOverhaul/G0Probe");
            Check("light-g0: the bundle's probe shader loads and is supported", sh && sh.isSupported, sh ? $"supported {sh.isSupported}" : "missing");
            if (!sh || !sh.isSupported) return false;
            _g0Mat = new Material(sh) { hideFlags = HideFlags.HideAndDontSave };
            return true;
        }

        private void G0Teardown()
        {
            if (_g0WbCam && _g0Wb != null) _g0WbCam.RemoveCommandBuffer(CameraEvent.AfterLighting, _g0Wb);
            if (_g0LbCam && _g0Lb != null) _g0LbCam.RemoveCommandBuffer(CameraEvent.BeforeReflections, _g0Lb);
            _g0Wb?.Release(); _g0Lb?.Release(); _g0Wb = _g0Lb = null; _g0WbCam = _g0LbCam = null;
            _g0Hook?.Dispose(); _g0HookAfter?.Dispose(); _g0Hook = _g0HookAfter = null;
            foreach (var rt in new[] { _g0Pre, _g0Post, _g0Depth, _g0Left }) if (rt) { rt.Release(); UnityEngine.Object.Destroy(rt); }
            _g0Pre = _g0Post = _g0Depth = _g0Left = null;
            if (_g0Mat) UnityEngine.Object.Destroy(_g0Mat);
            AoForce(-1f);
        }

        private static void G0Rt(ref RenderTexture rt, int w, int h, RenderTextureFormat f, string name)
        {
            if (rt && rt.width == w && rt.height == h) return;
            if (rt) { rt.Release(); UnityEngine.Object.Destroy(rt); }
            rt = new RenderTexture(w, h, 0, f) { name = name, hideFlags = HideFlags.HideAndDontSave };
            rt.Create();
        }

        private void G0Depth(CommandBuffer cb)
        {
            cb.SetGlobalTexture(IdG0Depth, BuiltinRenderTextureType.ResolvedDepth);
            cb.SetRenderTarget(_g0Depth);
            cb.DrawProcedural(Matrix4x4.identity, _g0Mat, 2, MeshTopology.Triangles, 3);
        }

        /// <summary>The write-back at AfterLighting on player 1's camera: copy, write back x scale through stencil pass
        /// 0 or 1, copy again, the depth. Off: the buffer is emptied.</summary>
        private void G0WriteBack(Camera cam, int pass, float scale, bool on)
        {
            if (_g0Wb == null) _g0Wb = new CommandBuffer { name = "GO light-g0 write-back" };
            if (_g0WbCam != cam)
            {
                if (_g0WbCam) _g0WbCam.RemoveCommandBuffer(CameraEvent.AfterLighting, _g0Wb);
                _g0WbCam = cam;
                if (cam) cam.AddCommandBuffer(CameraEvent.AfterLighting, _g0Wb);
            }
            var cb = _g0Wb;
            cb.Clear();
            if (!on || !cam) return;
            int w = cam.pixelWidth, h = cam.pixelHeight;
            G0Rt(ref _g0Pre, w, h, RenderTextureFormat.ARGBFloat, "GO g0 before");
            G0Rt(ref _g0Post, w, h, RenderTextureFormat.ARGBFloat, "GO g0 after");
            G0Rt(ref _g0Depth, w, h, RenderTextureFormat.RFloat, "GO g0 depth");
            cb.Blit(BuiltinRenderTextureType.CameraTarget, _g0Pre);
            cb.SetGlobalTexture(IdG0Src, _g0Pre);
            cb.SetGlobalFloat(IdG0Scale, scale);
            cb.SetGlobalTexture(IdG0Depth, BuiltinRenderTextureType.ResolvedDepth);
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);
            cb.DrawProcedural(Matrix4x4.identity, _g0Mat, pass, MeshTopology.Triangles, 3);
            cb.Blit(BuiltinRenderTextureType.CameraTarget, _g0Post);
            G0Depth(cb);
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);
        }

        /// <summary>Reads several targets back from the same frame (the buffers rewrite them every frame, and the background
        /// holds the last frame's stale pixels, so reads from different frames differ there).</summary>
        private static IEnumerator G0ReadAll((RenderTexture Rt, TextureFormat F)[] targets, Action<Color[][]> done)
        {
            // Callbacks copy each result in the frame it lands: a request's data is only valid in the frame it completes.
            var res = new Color[targets.Length][];
            int left = targets.Length; bool err = false;
            for (int i = 0; i < targets.Length; i++)
            {
                int k = i;
                var f = targets[i].F;
                AsyncGPUReadback.Request(targets[i].Rt, 0, f, r =>
                {
                    if (r.hasError) err = true;
                    else res[k] = f == TextureFormat.RFloat ? r.GetData<float>().Select(v => new Color(v, 0, 0, 1)).ToArray() : r.GetData<Color>().ToArray();
                    left--;
                });
            }
            float t0 = Time.realtimeSinceStartup;
            while (left > 0 && Time.realtimeSinceStartup - t0 < 10f) yield return null;
            done(err || left > 0 ? null : res);
        }

        // ---- 1. the write-back at AfterLighting ----

        private IEnumerator G0WriteBackTest(Spot sea, Spot up)
        {
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            yield return MoveTo(sea.Stand);
            foreach (var view in new[] { ("sea", sea), ("sky-only", up) })
            {
                yield return Pin(view.Item2.Eye, view.Item2.Look);
                yield return Frames(30);
                var cam = Cam1();
                if (!cam) { Check("light-g0 write-back: player 1 has a camera", false); yield break; }
                NeutralLuts();
                Texture2D b1 = null, on = null, b2 = null, zero = null;
                yield return Capture(t => b1 = t);
                G0WriteBack(cam, 0, 1f, true); yield return Frames(4);
                yield return Capture(t => on = t);
                G0WriteBack(cam, 0, 1f, false); yield return Frames(4);
                yield return Capture(t => b2 = t);
                if (!b1 || !on || !b2) { Check($"light-g0 write-back {view.Item1}: screen grabs", false); yield break; }
                double dOn = MeanDiff(b1, on), dOff = MeanDiff(b1, b2);
                Info($"light-g0 write-back {view.Item1}: mean pixel difference, identity write-back against none {dOn:0.0000}, none against none {dOff:0.0000}");
                Check($"light-g0 write-back {view.Item1}: an identity write at AfterLighting leaves the screen as it was (the sky, water, clouds, fog and forward objects still draw after it)",
                    dOn <= dOff + 0.002, $"identity {dOn:0.0000}, none to none {dOff:0.0000}");

                // A write of 0 through each stencil: zeroed geometry, the background kept (read back in the same frame).
                foreach (int pass in new[] { 0, 1, 4 })
                {
                    G0WriteBack(cam, pass, 0f, true); yield return Frames(4);
                    Color[] pre = null, post = null, depth = null;
                    yield return G0ReadAll(new[] { (_g0Pre, TextureFormat.RGBAFloat), (_g0Post, TextureFormat.RGBAFloat), (_g0Depth, TextureFormat.RFloat) },
                        r => { if (r != null) { pre = r[0]; post = r[1]; depth = r[2]; } });
                    if (pass == 0 && view.Item1 == "sea") { yield return Capture(t => zero = t); }
                    G0WriteBack(cam, pass, 0f, false); yield return Frames(2);
                    if (pre == null || post == null || depth == null || pre.Length != post.Length || pre.Length != depth.Length)
                    { Check($"light-g0 write-back {view.Item1} stencil {pass}: read-backs", false); continue; }
                    int geo = 0, bg = 0, zeroed = 0, kept = 0, bgTouched = 0, bgZeroed = 0, bgPreZero = 0, nan = 0;
                    for (int i = 0; i < pre.Length; i++)
                    {
                        Color a = pre[i], b = post[i];
                        if (float.IsNaN(b.r) || float.IsInfinity(b.r)) nan++;
                        bool isGeo = depth[i].r > 0f;   // reversed Z on D3D11: the far plane is 0
                        float d = Mathf.Abs(a.r - b.r) + Mathf.Abs(a.g - b.g) + Mathf.Abs(a.b - b.b);
                        if (isGeo) { geo++; if (Mathf.Abs(b.r) + Mathf.Abs(b.g) + Mathf.Abs(b.b) < 1e-5f) zeroed++; }
                        else
                        {
                            bg++;
                            if (d < 1e-5f) kept++; else bgTouched++;
                            if (Mathf.Abs(b.r) + Mathf.Abs(b.g) + Mathf.Abs(b.b) < 1e-5f) bgZeroed++;
                            if (Mathf.Abs(a.r) + Mathf.Abs(a.g) + Mathf.Abs(a.b) < 1e-5f) bgPreZero++;
                        }
                    }
                    string lbl = pass == 0 ? "Unity's _StencilNonBackground" : pass == 1 ? "stencil 128" : "the depth in the shader";
                    Info($"light-g0 write-back {view.Item1}, {lbl}: {geo} geometry pixels ({geo / (float)pre.Length:P1}), {zeroed / (float)Math.Max(1, geo):P2} zeroed; " +
                         $"{bg} background, {kept / (float)Math.Max(1, bg):P2} kept, {bgTouched} touched ({bgZeroed} zero after, {bgPreZero} zero before); NaN or Inf {nan}");
                    // The background check: none of it zeroed (it held something non-zero before), and with the reads from one
                    // frame, unchanged.
                    Check($"light-g0 write-back {view.Item1}, {lbl}: the write lands on geometry only",
                        (geo == 0 || zeroed >= 0.99f * geo) && bgZeroed <= bgPreZero && (bg == 0 || kept >= 0.99f * bg) && nan == 0,
                        $"zeroed {zeroed}/{geo}, background zeroed {bgZeroed} (zero before {bgPreZero}), kept {kept}/{bg}");
                }
                if (zero)
                {
                    System.IO.Directory.CreateDirectory(ShotDir);
                    System.IO.File.WriteAllBytes(System.IO.Path.Combine(ShotDir, "g0-writeback-zero-sea.png"), zero.EncodeToPNG());
                    System.IO.File.WriteAllBytes(System.IO.Path.Combine(ShotDir, "g0-writeback-none-sea.png"), b1.EncodeToPNG());
                }
                foreach (var t in new[] { b1, on, b2, zero }) if (t) UnityEngine.Object.Destroy(t);
            }
        }

        // ---- 2. the cameras inside a gameplay camera's bracket ----

        private IEnumerator G0Bracket(Spot village, Spot sea)
        {
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            var cam1 = Cam1();
            Camera open = null;
            var seen = new Dictionary<string, string>();
            var counts = new Dictionary<string, int>();
            var gate = Shader.PropertyToID("_GOLightGate");
            var hb = ModCameras.OnBeforeRender(this, "light-g0 bracket", c => open = c.Camera, 1000);
            var ha = ModCameras.OnAfterRender(this, "light-g0 bracket", c => open = null, 1000);
            Camera.CameraCallback pre = c =>
            {
                if (!open || c == open) return;
                string key = $"{c.name} (inside '{open.name}')";
                counts[key] = counts.TryGetValue(key, out int k) ? k + 1 : 1;
                if (seen.ContainsKey(key)) return;
                var ours = new List<string>();
                foreach (CameraEvent e in Enum.GetValues(typeof(CameraEvent)))
                    foreach (var b in c.GetCommandBuffers(e)) ours.Add($"{e}:{b.name}");
                var t = c.targetTexture;
                seen[key] = $"path {c.actualRenderingPath}, HDR {c.allowHDR}, target {(t ? $"'{t.name}' {t.width}x{t.height} {t.format}" : "screen")}, " +
                            $"depth texture {c.depthTextureMode}, {c.commandBufferCount} command buffers [{string.Join(", ", ours)}], gate global {Shader.GetGlobalFloat(gate):0.##}";
            };
            Camera.onPreRender += pre;
            try
            {
                foreach (var s in new[] { village, sea })
                {
                    yield return MoveTo(s.Stand);
                    yield return Pin(s.Eye, s.Look);
                    yield return Frames(60);
                }
            }
            finally { Camera.onPreRender -= pre; hb.Dispose(); ha.Dispose(); }
            Info($"light-g0 bracket: player 1's camera '{(cam1 ? cam1.name : "none")}' path {(cam1 ? cam1.actualRenderingPath.ToString() : "-")}, {(cam1 ? cam1.commandBufferCount : 0)} command buffers; " +
                 $"{seen.Count} other cameras rendered inside a bracket over 120 frames");
            foreach (var kv in seen) Info($"light-g0 bracket: {kv.Key} x{counts[kv.Key]}: {kv.Value}");
            bool anyOurs = seen.Values.Any(v => v.Contains("GraphicsOverhaul") || v.Contains("GO "));
            Check("light-g0 bracket: no camera rendered inside a gameplay camera's bracket carries the mod's command buffers (so a gate set in those buffers stays off for it)", !anyOurs,
                anyOurs ? string.Join("; ", seen.Where(kv => kv.Value.Contains("GraphicsOverhaul") || kv.Value.Contains("GO ")).Select(kv => kv.Key)) : $"{seen.Count} cameras inside");
        }

        // ---- 3. what's left once the assumed ambient is taken out ----

        private void G0LeftHook()
        {
            if (_g0Hook != null) return;
            _g0Hook = ModCameras.OnBeforeRender(this, "light-g0 leftovers", c =>
            {
                if (!_g0LeftOn || c.Camera != _g0LbCam || _g0Lb == null) return;
                var sh = RenderSettings.ambientProbe;
                if (_g0NoL2)
                {
                    _g0ProbeWas = sh; _g0ProbeSaved = true;
                    for (int ch = 0; ch < 3; ch++) for (int k = 4; k < 9; k++) sh[ch, k] = 0f;
                    RenderSettings.ambientProbe = sh;   // the G-buffer pass sees L0 and L1 only
                }
                var cam = c.Camera;
                int w = cam.pixelWidth, h = cam.pixelHeight;
                G0Rt(ref _g0Pre, w, h, RenderTextureFormat.ARGBFloat, "GO g0 light buffer");
                G0Rt(ref _g0Left, w, h, RenderTextureFormat.ARGBFloat, "GO g0 leftovers");
                G0Rt(ref _g0Depth, w, h, RenderTextureFormat.RFloat, "GO g0 depth");
                var cb = _g0Lb;
                cb.Clear();
                cb.Blit(BuiltinRenderTextureType.CameraTarget, _g0Pre);
                cb.SetGlobalTexture(IdG0Src, _g0Pre);
                cb.SetGlobalTexture(IdG0Buf0, BuiltinRenderTextureType.GBuffer0);
                cb.SetGlobalTexture(IdG0Buf2, BuiltinRenderTextureType.GBuffer2);
                for (int ch = 0; ch < 3; ch++)
                {
                    cb.SetGlobalVector(IdG0SH[ch], new Vector4(sh[ch, 3], sh[ch, 1], sh[ch, 2], sh[ch, 0] - sh[ch, 6]));
                    cb.SetGlobalVector(IdG0SH[3 + ch], new Vector4(sh[ch, 4], sh[ch, 5], sh[ch, 6] * 3f, sh[ch, 7]));
                }
                cb.SetGlobalVector(IdG0SH[6], new Vector4(sh[0, 8], sh[1, 8], sh[2, 8], 1f));
                cb.SetRenderTarget(_g0Left);
                cb.DrawProcedural(Matrix4x4.identity, _g0Mat, 3, MeshTopology.Triangles, 3);
                G0Depth(cb);
                cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);
            }, 100);
            _g0HookAfter = ModCameras.OnAfterRender(this, "light-g0 leftovers", c =>
            {
                if (!_g0ProbeSaved) return;
                _g0ProbeSaved = false;
                RenderSettings.ambientProbe = _g0ProbeWas;
            }, 100);
        }

        private void G0LeftOn(Camera cam, bool on, bool noL2)
        {
            if (_g0Lb == null) _g0Lb = new CommandBuffer { name = "GO light-g0 leftovers" };
            if (_g0LbCam != cam)
            {
                if (_g0LbCam) _g0LbCam.RemoveCommandBuffer(CameraEvent.BeforeReflections, _g0Lb);
                _g0LbCam = cam;
                if (cam) cam.AddCommandBuffer(CameraEvent.BeforeReflections, _g0Lb);   // added after the mod's: runs after its compose
            }
            _g0LeftOn = on; _g0NoL2 = noL2;
            if (!on) _g0Lb.Clear();
            G0LeftHook();
        }

        private IEnumerator G0Leftovers(Spot village, Spot sea)
        {
            var cases = new List<(string Name, Vector3 Stand, Vector3 Eye, Vector3 Look, float Time, bool Inside)>
            {
                ("village-noon", village.Stand, village.Eye, village.Look, 90f, false),
                ("sea-noon", sea.Stand, sea.Eye, sea.Look, 90f, false),
                ("village-night", village.Stand, village.Eye, village.Look, 270f, false),
                ("hospital", new Vector3(-179.8f, 50.7f, 21.1f), new Vector3(-154f, 43f, 23f), new Vector3(-154f, 43f, 33f), 90f, true),
            };
            AoForce(1f);   // the mod's compose takes nothing out: the buffer as the game's shaders wrote it
            foreach (var cs in cases)
            {
                if (ModTime.HasCycle) yield return SetTimeAndWait(cs.Time);
                yield return MoveTo(cs.Stand, ground: !cs.Inside);
                if (cs.Inside)
                {
                    float t0 = Time.realtimeSinceStartup;
                    while (!SceneLoaded("WobblyIsland_Special_City_Hospital") && Time.realtimeSinceStartup - t0 < 30f) yield return null;
                }
                yield return Pin(cs.Eye, cs.Look);
                var cam = Cam1();
                if (cs.Inside)
                {
                    float tw = Time.realtimeSinceStartup;
                    while (Time.realtimeSinceStartup - tw < 8f && Outdoor1d(cam) != 0f) yield return null;
                }
                yield return Frames(30);
                foreach (bool noL2 in new[] { false, true })
                {
                    G0LeftOn(cam, true, noL2);
                    yield return Frames(6);
                    Color[] left = null, depth = null;
                    yield return G0ReadAll(new[] { (_g0Left, TextureFormat.RGBAFloat), (_g0Depth, TextureFormat.RFloat) },
                        r => { if (r != null) { left = r[0]; depth = r[1]; } });
                    G0LeftOn(cam, false, false);
                    yield return Frames(2);
                    string name = $"{cs.Name}{(noL2 ? "-noL2" : "")}";
                    if (left == null || depth == null || left.Length != depth.Length) { Check($"light-g0 leftovers {name}: read-backs", false); continue; }
                    G0LeftStats(name, left, depth, _g0Left.width, _g0Left.height, Outdoor1d(cam));
                }
                yield return Shot($"g0-left-{cs.Name}");
            }
            AoForce(-1f);
        }

        private void G0LeftStats(string name, Color[] left, Color[] depth, int w, int h, float outdoor)
        {
            float L(Color c) => 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;
            var vals = new List<float>(left.Length);
            int geo = 0, pos1 = 0, pos4 = 0, neg1 = 0, neg4 = 0, pos4rel = 0;
            double amb = 0;
            var px = new Color32[left.Length];
            for (int i = 0; i < left.Length; i++)
            {
                if (depth[i].r <= 0f) { px[i] = new Color32(0, 0, 60, 255); continue; }
                geo++;
                float v = L(left[i]), a = left[i].a;
                amb += a; vals.Add(v);
                if (v > 1f / 255f) pos1++;
                if (v > 4f / 255f) { pos4++; if (v > 0.05f * Mathf.Max(a, 1e-4f) && v < 0.5f * a) pos4rel++; }
                if (v < -1f / 255f) neg1++;
                if (v < -4f / 255f) neg4++;
                byte g = (byte)Mathf.Clamp(a * 255f, 0, 255);
                px[i] = v > 4f / 255f ? new Color32(0, (byte)Mathf.Clamp(100 + v * 400f, 0, 255), 0, 255)
                      : v < -4f / 255f ? new Color32((byte)Mathf.Clamp(100 - v * 400f, 0, 255), 0, 0, 255)
                      : new Color32(g, g, g, 255);
            }
            SavePng($"g0-left-{name}", w, h, px);
            vals.Sort();
            float P(float q) => vals.Count == 0 ? float.NaN : vals[Mathf.Clamp((int)(q * vals.Count), 0, vals.Count - 1)];
            float F(int k) => geo > 0 ? k / (float)geo : 0f;
            Info($"light-g0 leftovers {name} (outdoor weight {outdoor:0.##}): {geo} geometry pixels ({geo / (float)left.Length:P1}); ambient mean {amb / Math.Max(1, geo):0.####}; " +
                 $"left percentiles 1% {P(0.01f):0.####}, 5% {P(0.05f):0.####}, 50% {P(0.5f):0.####}, 95% {P(0.95f):0.####}, 99% {P(0.99f):0.####}, 99.9% {P(0.999f):0.####}; " +
                 $"over 1/255 {F(pos1):P2}, over 4/255 {F(pos4):P2} (of which 5 to 50% of the pixel's ambient {F(pos4rel):P2}), under -1/255 {F(neg1):P2}, under -4/255 {F(neg4):P2}");
        }
    }
}
