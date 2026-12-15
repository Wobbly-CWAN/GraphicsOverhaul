// Graphics Overhaul self-test, mode light-g6: step 5's order (2), each camera's own exposure (Lighting.Expose, the sky's
// SetCameraScale, ExposureMeter.Force), on today's values; the meter has no say yet, so unforced is today's frame:
//   1. a white card at noon, forced +1 stop: its raw x doubles (1%), the meter's reading holds (2%) and records both exposures
//      doubled; the same as doubling SurfaceExposure by hand (raw x 0.5%, the frame on the card 1/255, the game's sun light and
//      ambient as set for the camera, 0.5%); outside the camera's render the global exposure is the time of day's;
//   2. the reading holds forced +1 (3%) on the sky overhead, under packed clouds, toward the sun 2 degrees under (the twilight
//      band, the tail's inverse); the night village logged (lamps and emission don't ride the exposure yet);
//   3. split screen: the first view forced +1, the second untouched: on screen the first half brightens and the other doesn't;
//      the first's readings hold with its exposures doubled, the second's exposures are unchanged (the skybox's exposure is put
//      back between cameras); each view's meter copy saved (it read the other view's through a material Blit, runs g and h);
//      the encode writes each view's own image (raw moves each half's pixels).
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
        private readonly Dictionary<Camera, (Color Sun, Color Up, int Frame)> _g6Seen = new Dictionary<Camera, (Color, Color, int)>();
        private ModCameraHook _g6Hook;

        private void G6Force(Camera cam, float? stops) =>
            _g5Meter.GetType().GetMethod("Force").Invoke(_g5Meter, new object[] { cam, stops });

        private static bool Near(float a, float b, float rel) => Mathf.Abs(a - b) <= rel * Mathf.Max(Mathf.Abs(a), Mathf.Abs(b), 1e-6f);

        private IEnumerator LightG6()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            _ao1c = ModField("_ao");
            _g5Meter = ModField("_meter");
            var sky = ModField("_sky");
            var cloudsOn = ModConfig("Clouds", "Enabled");
            var lightOn = ModConfig("Lighting", "Enabled");
            var aoQ = ModConfig("Lighting", "AmbientOcclusion");
            bool loaded = _skyMode != null && clouds != null && _light1d != null && _ao1c != null && _g5Meter != null && sky != null && cloudsOn != null && lightOn != null && aoQ != null
                          && _g5Meter.GetType().GetMethod("Force") != null && _light1d.GetType().GetProperty("ScaleNow") != null;
            Check("light-g6: the mod is loaded with its lighting, the meter and per-camera exposure", loaded);
            if (!loaded) yield break;
            string modeWas = _skyMode.GetSerializedValue(), cloudsWas = cloudsOn.GetSerializedValue(), lightWas = lightOn.GetSerializedValue(), aoWas = aoQ.GetSerializedValue();
            float surfWas = (float)_light1d.GetType().GetField("SurfaceExposure").GetValue(_light1d);
            _restore.Add(() =>
            {
                foreach (var c in ModCameras.All) if (c.Camera) G6Force(c.Camera, null);
                LightSet("Linear", false); LightSet("LinearDebug", 0); LightSet("SurfaceExposure", surfWas);
                AoForce(-1f);
                _skyMode.SetSerializedValue(modeWas); cloudsOn.SetSerializedValue(cloudsWas); lightOn.SetSerializedValue(lightWas); aoQ.SetSerializedValue(aoWas);
                Force(clouds, null);
            });
            _restore.Insert(0, G3Teardown);
            // What the lighting set for each camera, read during its render (after the lighting's hook at -10).
            _g6Hook = ModCameras.OnBeforeRender(this, "light-g6 lights seen", c =>
            {
                if (!c.Camera) return;
                var sun = ModTime.Sun;
                var up = new Color[1];
                RenderSettings.ambientProbe.Evaluate(new[] { Vector3.up }, up);
                _g6Seen[c.Camera] = (sun ? sun.color * sun.intensity : Color.clear, up[0], Time.frameCount);
            }, 100);
            _restore.Insert(0, () => { _g6Hook?.Dispose(); _g6Hook = null; });
            cloudsOn.SetSerializedValue("true");
            yield return SetMode("Overhaul");
            lightOn.SetSerializedValue("true");
            if (aoQ.GetSerializedValue() == "Game") aoQ.SetSerializedValue("Medium");
            ShadowsOff();
            yield return ClearWeather();
            Force(clouds, G1Clear);
            AoForce(1f);
            LightSet("Linear", true);

            yield return Guard("light-g6 card", G6Card(surfWas, sky), 600f);
            yield return Guard("light-g6 classes", G6Classes(clouds), 900f);
            yield return Guard("light-g6 split", G6Split(), 600f);
            Unpin();
        }

        private IEnumerator G6Card(float surfWas, object sky)
        {
            var shader = Shader.Find("WobblyLife/Default/WobblyDiffuseTexture");
            try
            {
                yield return SetTimeAndWait(90f);
                yield return MoveTo(IslandSpots[0].Stand);
                var sun = ModTime.Sun;
                var toSun = sun ? -sun.transform.forward : Vector3.up;
                var c = G3RigCentre;
                yield return Pin(c + toSun * 3f, c);
                G3Plane(shader, c, toSun, 40f, Color.white);
                LightSet("LinearDebug", G3NoSpec);
                yield return Frames(30);
                var cam = G1Cam();
                if (!G3Runs(cam, "light-g6 card")) yield break;
                var mid = new Vector2(cam.pixelWidth / 2f, cam.pixelHeight / 2f);

                // One state: raw x at the centre, the meter's reading, the frame at AfterSkybox at the centre, the lights seen.
                IEnumerator State(string name, Action<(float X, G5Read R, Color F, Color Sun, Color Up)> done)
                {
                    yield return Frames(15);
                    G5Read r = null;
                    yield return G5Fresh(cam, rr => r = rr);
                    Color[] f = null, xr = null;
                    yield return G3Grab(cam, CameraEvent.AfterSkybox, px => f = px);
                    LightSet("LinearDebug", G3Raw | G3NoSpec);
                    yield return Frames(5);
                    yield return G3Grab(cam, CameraEvent.AfterLighting, px => xr = px);
                    LightSet("LinearDebug", G3NoSpec);
                    yield return Frames(5);
                    float x = xr != null ? Lum(G1At(xr, cam.pixelWidth, cam.pixelHeight, mid, 4)) : float.NaN;
                    var fc = f != null ? G1At(f, cam.pixelWidth, cam.pixelHeight, mid, 4) : Color.clear;
                    var seen = _g6Seen.TryGetValue(cam, out var sv) ? sv : (Color.clear, Color.clear, 0);
                    Info($"light-g6 card {name}: x {x:0.#####}, frame {C(fc)}, reading {r}, the game's sun {C(seen.Item1)}, ambient up {C(seen.Item2)}");
                    done((x, r, fc, seen.Item1, seen.Item2));
                }

                (float X, G5Read R, Color F, Color Sun, Color Up) a = default, b = default, h = default;
                yield return State("as today", s => a = s);
                G6Force(cam, 1f);
                yield return State("forced +1 stop", s => b = s);
                // Outside the camera's render the global exposure is the time of day's (the sky capture runs there).
                float global = Shader.GetGlobalFloat("_GOExposure"), now = (float)sky.GetType().GetProperty("ExposureNow", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(sky);
                float scaleNow = (float)_light1d.GetType().GetProperty("ScaleNow").GetValue(_light1d);
                G6Force(cam, null);
                LightSet("SurfaceExposure", surfWas * 2f);
                yield return new WaitForSecondsRealtime(0.6f);   // the model recomputes on a 0.25 s clock
                yield return State("SurfaceExposure x 2", s => h = s);
                LightSet("SurfaceExposure", surfWas);

                string t1 = $"x {a.X:0.#####} -> {b.X:0.#####} ({b.X / a.X:0.####}x); reading {a.R} -> {b.R}";
                Check("light-g6 card: forced +1 stop, its raw x doubles (1%)", Near(b.X, 2f * a.X, 0.01f), t1);
                Check("light-g6 card: forced +1 stop, the meter's reading holds (2%) and records both exposures doubled (0.5%)",
                      a.R != null && b.R != null && a.R.Valid && b.R.Valid && Near(a.R.Geo, b.R.Geo, 0.02f) && Near(b.R.KSurf, 2f * a.R.KSurf, 0.005f) && Near(b.R.KSky, 2f * a.R.KSky, 0.005f), t1);
                string t2 = $"forced: x {b.X:0.#####}, frame {C(b.F)}, sun {C(b.Sun)}, up {C(b.Up)}; SurfaceExposure x 2: x {h.X:0.#####}, frame {C(h.F)}, sun {C(h.Sun)}, up {C(h.Up)}";
                Check("light-g6 card: forced +1 stop is SurfaceExposure x 2 on surfaces (raw x 0.5%, the frame 1/255, the game's sun and ambient 0.5%)",
                      Near(b.X, h.X, 0.005f) && MaxDiff(b.F, h.F) <= 1.01f / 255f && Near(Lum(b.Sun), Lum(h.Sun), 0.005f) && Near(Lum(b.Up), Lum(h.Up), 0.005f) && Lum(b.Sun) > 0f, t2);
                // Under 1b's curve a brighter exposure lifts the shade and so shrinks the sun's share (the same with SurfaceExposure x 2).
                Check("light-g6 card: forced, the forward lights follow (the game's ambient brighter than today's)", Lum(b.Up) > Lum(a.Up) * 1.01f,
                      $"ambient up today {C(a.Up)}, forced {C(b.Up)}; the sun's share today {C(a.Sun)}, forced {C(b.Sun)}"); 
                Check("light-g6: outside the camera's render the exposure is the time of day's (the sky capture's)",
                      Near(global, now, 1e-4f) && Near(scaleNow, 1f, 1e-5f), $"global {global:0.####}, the time of day's {now:0.####}, the lights' ratio {scaleNow:0.####}");

                // The first meter's way (a material Blit, pass 1, _MainTex declared now) against today's on the same card.
                yield return Frames(15);
                G5Read p0 = null, p1 = null;
                yield return G5Fresh(cam, r => p0 = r);
                G6SetBlit(true);
                yield return Frames(15);
                yield return G5Fresh(cam, r => p1 = r);
                G6SetBlit(false);
                Info($"light-g6 card, the meter's two ways: procedural {p0}; material Blit {p1}; the card's x / k {a.X / (a.R != null ? a.R.KSurf : float.NaN):0.####}");
            }
            finally { G6SetBlit(false); G6Force(G1Cam(), null); LightSet("LinearDebug", 0); LightSet("SurfaceExposure", surfWas); G3Teardown(); }
        }

        private void G6SetBlit(bool on) => _g5Meter?.GetType().GetField("UseBlit").SetValue(_g5Meter, on);

        private static float MaxDiff(Color p, Color q) => Mathf.Max(Mathf.Abs(p.r - q.r), Mathf.Abs(p.g - q.g), Mathf.Abs(p.b - q.b));

        private IEnumerator G6Classes(object clouds)
        {
            var cases = new (string Name, Spot S, bool Up, float Time, float[] Mood, bool Holds)[]
            {
                ("the sky overhead", IslandSpots[0], true, 90f, G1Clear, true),
                ("packed clouds overhead", IslandSpots[0], true, 90f, G4Packed, true),
                ("the village under packed clouds", IslandSpots[0], false, 90f, G4Packed, true),
                ("the village at night", IslandSpots[0], false, 270f, G1Clear, false),
            };
            var list = cases.ToList();
            // Toward the sun 2 degrees under: the twilight band over 1 (the tail's inverse).
            float tSet = -1f; Vector3 dSet = Vector3.zero;
            yield return G4SunTime(-1f, (t, e, d) => { tSet = t; dSet = d; });
            var cam0 = G1Cam();
            foreach (var cs in list.Concat(tSet > 0f ? new[] { ("toward the set sun", IslandSpots[0], false, tSet, G1Clear, true) } : new (string, Spot, bool, float, float[], bool)[0]))
            {
                yield return SetTimeAndWait(cs.Item4);
                yield return MoveTo(cs.Item2.Stand);
                var eye = cs.Item2.Eye;
                var look = cs.Item1 == "toward the set sun" ? eye + new Vector3(dSet.x, 0.05f, dSet.z).normalized * 100f
                         : cs.Item3 ? eye + Vector3.up * 100f + Vector3.forward * 5f : cs.Item2.Look;
                yield return Pin(eye, look);
                Force(clouds, cs.Item5);
                yield return Frames(90);
                var cam = G1Cam();
                if (!G3Runs(cam, $"light-g6 {cs.Item1}")) continue;
                G5Read a = null, b = null;
                yield return G5Fresh(cam, r => a = r);
                G6Force(cam, 1f);
                yield return Frames(15);
                yield return G5Fresh(cam, r => b = r);
                G6Force(cam, null);
                yield return Shot($"g6-{cs.Item1.Replace(' ', '-')}");
                string text = $"today {a}; forced +1 {b}";
                Info($"light-g6 {cs.Item1}: {text}");
                if (cs.Item6)
                    Check($"light-g6 {cs.Item1}: forced +1 stop, the reading holds (all 3%) with both exposures doubled",
                          a != null && b != null && a.Valid && b.Valid && Near(a.All, b.All, 0.03f) && Near(b.KSky, 2f * a.KSky, 0.005f), text);
                else Info($"light-g6 {cs.Item1}: logged only (lamps and emission don't ride the exposure yet): all {a?.All:0.#####} -> {b?.All:0.#####}");
            }
        }

        private IEnumerator G6Split()
        {
            yield return SetTimeAndWait(90f);
            var sea = SkySpots[1];
            yield return MoveTo(sea.Stand);
            var joined = new Outcome();
            yield return JoinSecondPlayer(joined);
            Check("light-g6 split: a second local player joins and the screen splits", joined.Ok, Rects());
            if (!joined.Ok) yield break;
            yield return Pin(sea.Eye, sea.Look);
            yield return Frames(60);
            var mods = ModCameras.All.Where(c => c.Camera && c.Camera.isActiveAndEnabled).OrderBy(c => c.LocalPlayerId).ToList();
            var cams = mods.Select(c => c.Camera).ToList();
            if (cams.Count < 2) { Check("light-g6 split: two cameras", false, $"{cams.Count}"); yield break; }
            foreach (var c in cams) if (!G3Runs(c, $"light-g6 split {c.name}")) yield break;
            foreach (var m in mods)
                Info($"light-g6 split camera: player {m.LocalPlayerId} '{m.Camera.name}' #{m.Camera.GetInstanceID()} rect {m.Camera.rect} pixels {m.Camera.pixelRect} depth {m.Camera.depth} hdr {m.Camera.allowHDR} target {(m.Camera.targetTexture ? m.Camera.targetTexture.name : "screen")}");

            // The game's water probes CopyFrom a gameplay camera: what they carry of the camera's command buffers.
            foreach (var rc in Resources.FindObjectsOfTypeAll<Camera>().Where(c => c && c.cameraType == CameraType.Reflection))
            {
                string Bufs(CameraEvent e) => string.Join(", ", rc.GetCommandBuffers(e).Select(b => b.name));
                Info($"light-g6 split reflection camera #{rc.GetInstanceID()} '{rc.name}' path {rc.actualRenderingPath} target {(rc.targetTexture ? $"{rc.targetTexture.width}x{rc.targetTexture.height}" : "screen")}: " +
                     $"AfterSkybox [{Bufs(CameraEvent.AfterSkybox)}], BeforeReflections [{Bufs(CameraEvent.BeforeReflections)}], AfterLighting [{Bufs(CameraEvent.AfterLighting)}]");
            }
            var meterTrace = _g5Meter.GetType().GetField("Trace");

            try
            {
                var a = new G5Read[2];
                var b = new G5Read[2];
                // The baseline once both views have settled after the join: two readings in a row within 1% (up to 6 s).
                float t0 = Time.realtimeSinceStartup;
                var prev = new G5Read[2];
                while (true)
                {
                    for (int i = 0; i < 2; i++) { int k = i; yield return G5Fresh(cams[k], r => a[k] = r); }
                    bool settled = Enumerable.Range(0, 2).All(i => prev[i] != null && a[i] != null && prev[i].Valid && a[i].Valid && Near(prev[i].All, a[i].All, 0.01f));
                    if (settled || Time.realtimeSinceStartup - t0 > 6f) { Info($"light-g6 split baseline: {(settled ? "settled" : "not settled in 6 s")} after {Time.realtimeSinceStartup - t0:0.#} s: {a[0]}; {a[1]}"); break; }
                    prev[0] = a[0]; prev[1] = a[1];
                    yield return Frames(10);
                }
                Texture2D s0 = null, s1 = null;
                yield return Capture(t => s0 = t);
                G6Force(cams[0], 1f);
                var readbacks = new List<string>();
                meterTrace?.SetValue(_g5Meter, readbacks);
                yield return Frames(8);
                meterTrace?.SetValue(_g5Meter, null);
                foreach (var line in readbacks.Take(24)) Info($"light-g6 split readback: {line}");
                yield return Frames(7);
                for (int i = 0; i < 2; i++) { int k = i; yield return G5Fresh(cams[k], r => b[k] = r); }
                yield return Capture(t => s1 = t);
                yield return Shot("g6-split-first-forced");
                G6Force(cams[0], null);

                // The screen, per view (the HUD's corners left out): the forced view brighter, the other the same.
                float L(Texture2D t, Camera c) => Lum(MeanColor(t, c.rect, 0.1f, 0.9f, 0.25f, 0.88f));
                float f0 = L(s0, cams[0]), f1 = L(s1, cams[0]), o0 = L(s0, cams[1]), o1 = L(s1, cams[1]);
                string screen = $"forced view (rect {cams[0].rect}): {f0:0.####} -> {f1:0.####}; other view (rect {cams[1].rect}): {o0:0.####} -> {o1:0.####}";
                Info($"light-g6 split screen: {screen}");
                Check("light-g6 split: on screen the forced view gets brighter (5%) and the other doesn't move (2%)", f1 > f0 * 1.05f && Near(o0, o1, 0.02f), screen);
                if (s0) Destroy(s0);
                if (s1) Destroy(s1);

                var mt = _g5Meter.GetType();

                // What each view's meter copies, saved beside the screen, with the first view forced (+1 stop).
                G6Force(cams[0], 1f);
                mt.GetField("Dumping").SetValue(_g5Meter, true);
                yield return Frames(10);
                mt.GetField("Dumping").SetValue(_g5Meter, false);
                yield return Shot("g6-split-dump-screen");
                for (int i = 0; i < 2; i++)
                {
                    var rt = mt.GetMethod("DumpOf").Invoke(_g5Meter, new object[] { cams[i] }) as RenderTexture;
                    if (!rt) { Info($"light-g6 split dump: view {i} has none"); continue; }
                    var was = RenderTexture.active;
                    RenderTexture.active = rt;
                    var t = new Texture2D(rt.width, rt.height, TextureFormat.RGBAFloat, false, true);
                    t.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
                    RenderTexture.active = was;
                    var px = t.GetPixels();
                    float l = 0f; foreach (var c in px) l += Lum(c);
                    for (int k = 0; k < px.Length; k++) px[k] = new Color(Mathf.Clamp01(px[k].r), Mathf.Clamp01(px[k].g), Mathf.Clamp01(px[k].b), 1f);
                    var o = new Texture2D(rt.width, rt.height, TextureFormat.RGBA32, false);
                    o.SetPixels(px); o.Apply();
                    System.IO.Directory.CreateDirectory(ShotDir);
                    System.IO.File.WriteAllBytes(System.IO.Path.Combine(ShotDir, $"g6-split-dump-view{i}.png"), o.EncodeToPNG());
                    Info($"light-g6 split dump: view {i} (player {mods[i].LocalPlayerId}, rect {cams[i].rect}) copy {rt.width}x{rt.height}, mean {l / px.Length:0.####}, saved g6-split-dump-view{i}.png");
                    Destroy(t); Destroy(o);
                }
                G6Force(cams[0], null);

                // Does the encode write each view's own image? Bit 4 (raw) makes it pass the linear light through: each half on
                // screen must change (a mid-grey reads darker raw), and the change must follow that view's own pixels.
                Texture2D e0 = null, e1 = null;
                yield return Capture(t => e0 = t);
                LightSet("LinearDebug", 4);
                yield return Frames(10);
                yield return Capture(t => e1 = t);
                LightSet("LinearDebug", 0);
                yield return Frames(10);
                float a0 = L(e0, cams[0]), a1 = L(e1, cams[0]), b0 = L(e0, cams[1]), b1 = L(e1, cams[1]);
                // Per pixel: the share of each view's pixels that move by over 4/255 (a mean can cancel: raw is darker in the
                // mid-tones and brighter above white; the sky isn't encoded).
                float Moved(Camera c)
                {
                    int n = 0, hit = 0;
                    for (int ix = 0; ix < 64; ix++)
                        for (int iy = 0; iy < 64; iy++)
                        {
                            int x = (int)((c.rect.x + c.rect.width * (0.1f + 0.8f * ix / 63f)) * (e0.width - 1));
                            int y = (int)((c.rect.y + c.rect.height * (0.25f + 0.63f * iy / 63f)) * (e0.height - 1));
                            n++;
                            if (MaxDiff(e0.GetPixel(x, y), e1.GetPixel(x, y)) > 4f / 255f) hit++;
                        }
                    return hit / (float)n;
                }
                float m0 = Moved(cams[0]), m1 = Moved(cams[1]);
                string enc = $"first view mean {a0:0.####} -> raw {a1:0.####}, {m0:P1} of its pixels move; second view {b0:0.####} -> raw {b1:0.####}, {m1:P1} move";
                Info($"light-g6 split encode: {enc}");
                Check("light-g6 split: the encode writes each view's own image (raw moves over 20% of each view's pixels)", m0 > 0.2f && m1 > 0.2f, enc);
                if (e0) Destroy(e0);
                if (e1) Destroy(e1);

                string text = $"first: {a[0]} -> {b[0]}; second: {a[1]} -> {b[1]}";
                Info($"light-g6 split: {text}");
                bool ok = a.All(r => r != null && r.Valid) && b.All(r => r != null && r.Valid);
                Check("light-g6 split: the forced view's reading holds (3%) with its exposures doubled",
                      ok && Near(a[0].All, b[0].All, 0.03f) && Near(b[0].KSky, 2f * a[0].KSky, 0.005f) && Near(b[0].KSurf, 2f * a[0].KSurf, 0.005f), text);
                Check("light-g6 split: the other view's exposures are unchanged (0.5%) and its reading too (3%)",
                      ok && Near(a[1].All, b[1].All, 0.03f) && Near(b[1].KSky, a[1].KSky, 0.005f) && Near(b[1].KSurf, a[1].KSurf, 0.005f), text);

                // The first meter's way in split screen: does a material Blit with _MainTex declared still read the other view?
                {
                    var c = new G5Read[2];
                    var d = new G5Read[2];
                    G6SetBlit(true);
                    yield return Frames(15);
                    for (int i = 0; i < 2; i++) { int k = i; yield return G5Fresh(cams[k], r => c[k] = r); }
                    G6Force(cams[0], 1f);
                    yield return Frames(15);
                    for (int i = 0; i < 2; i++) { int k = i; yield return G5Fresh(cams[k], r => d[k] = r); }
                    G6Force(cams[0], null);
                    G6SetBlit(false);
                    string R(int i) => c[i] != null && d[i] != null ? $"{c[i].Geo:0.####} -> {d[i].Geo:0.####} (x{d[i].Geo / c[i].Geo:0.###})" : "none";
                    Info($"light-g6 split, material Blit (_MainTex declared): surfaces, first {R(0)} (its k x2), second {R(1)}");
                }
            }
            finally
            {
                G6SetBlit(false);
                meterTrace?.SetValue(_g5Meter, null);
                G6Force(cams[0], null);
                _g5Meter.GetType().GetField("Dumping").SetValue(_g5Meter, false);
                LightSet("LinearDebug", 0);
            }
        }
    }
}
