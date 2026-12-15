// Graphics Overhaul self-test, mode light-1e: the clouds' shadows (the lighting plan's step 1e). Checks that the mod's
// deferred lighting shader takes the slot and gives it back; that with no cloud density it renders as Unity's own; that
// the map has the clouds' shape; that the map lands where it should (a known pattern projected along the sun, read back
// through the screen at points found by raycasts, against its mirrors), at two sun azimuths; that indoors is untouched;
// the moods before and after for the owner; and the GPU time of the map's dispatches per level.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx.Configuration;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private object _sh1e;
        private T ShGet<T>(string name) => (T)_sh1e.GetType().GetProperty(name).GetValue(_sh1e);
        private void ShSet(string field, object v) => _sh1e.GetType().GetField(field).SetValue(_sh1e, v);
        private const string DsName = "Hidden/GraphicsOverhaul/DeferredShading";

        private IEnumerator Light1e()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            _sh1e = ModField("_shadows");
            var cloudsOn = ModConfig("Clouds", "Enabled");
            var lightOn = ModConfig("Lighting", "Enabled");
            var shQ = ModConfig("Lighting", "CloudShadows");
            bool loaded = _skyMode != null && clouds != null && _light1d != null && _sh1e != null && cloudsOn != null && lightOn != null && shQ != null;
            Check("light-1e: the mod is loaded with its clouds, lighting and cloud shadows", loaded);
            if (!loaded) yield break;
            string modeWas = _skyMode.GetSerializedValue(), cloudsWas = cloudsOn.GetSerializedValue(), lightWas = lightOn.GetSerializedValue(), shWas = shQ.GetSerializedValue();
            float sigmaWas = (float)_sh1e.GetType().GetField("Sigma").GetValue(_sh1e);
            _restore.Add(() =>
            {
                ShSet("DebugMap", null); ShSet("DebugAvg", -1f); ShSet("TimingHook", null); ShSet("Sigma", sigmaWas);
                shQ.SetSerializedValue(shWas);
                _skyMode.SetSerializedValue(modeWas); cloudsOn.SetSerializedValue(cloudsWas); lightOn.SetSerializedValue(lightWas);
                Force(clouds, null);
            });
            var slotMode0 = GraphicsSettings.GetShaderMode(BuiltinShaderType.DeferredShading);
            var slot0 = GraphicsSettings.GetCustomShader(BuiltinShaderType.DeferredShading);
            Info($"light-1e: the DeferredShading slot at the start: {slotMode0}, '{(slot0 ? slot0.name : "none")}'");
            cloudsOn.SetSerializedValue("true");
            yield return SetMode("Overhaul");
            lightOn.SetSerializedValue("true");
            shQ.SetSerializedValue("Medium");
            yield return ClearWeather();
            var village = IslandSpots[0];
            var city = IslandSpots.First(s => s.Name == "city");
            var sea = SkySpots[1];
            var cloudy = CloudMoods.First(m => m.Name == "cloudy").Mood;
            var fair = CloudMoods.First(m => m.Name == "fair").Mood;

            yield return Guard("light-1e runs", ShRuns(clouds, shQ, village, cloudy), 150f);
            yield return Guard("light-1e map", ShMap(clouds, village), 240f);
            yield return Guard("light-1e identity", ShIdentity(clouds, shQ, village, fair), 180f);
            yield return Guard("light-1e projection", ShProjection(clouds, city, cloudy), 300f);
            yield return Guard("light-1e indoors", ShIndoors(clouds, shQ, cloudy), 180f);
            yield return Guard("light-1e moods", ShMoods(clouds, shQ, village, sea), 600f);
            yield return Guard("light-1e cost", ShCost(clouds, shQ, village, cloudy), 300f);
            Unpin();
        }

        /// <summary>The cloud shadows Off for this run (put back after), for the tests written before them.</summary>
        private void ShadowsOff()
        {
            var q = ModConfig("Lighting", "CloudShadows");
            if (q == null) return;
            string was = q.GetSerializedValue();
            q.SetSerializedValue("Off");
            _restore.Add(() => q.SetSerializedValue(was));
        }

        private IEnumerator WaitMap(int after, float limit = 20f)
        {
            float t0 = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - t0 < limit && (ShGet<int>("Version") <= after || !ShGet<bool>("Ready"))) yield return null;
        }

        // ---- 1. it runs, and has the slot ----

        private IEnumerator ShRuns(object clouds, ConfigEntryBase shQ, Spot s, float[] mood)
        {
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            yield return MoveTo(s.Stand);
            yield return Pin(s.Eye, s.Look);
            Force(clouds, mood);
            int v0 = ShGet<int>("Version"), f0 = Time.frameCount;
            float t0 = Time.realtimeSinceStartup;
            yield return WaitMap(v0, 30f);
            int v1 = ShGet<int>("Version");
            var cur = GraphicsSettings.GetCustomShader(BuiltinShaderType.DeferredShading);
            var mode = GraphicsSettings.GetShaderMode(BuiltinShaderType.DeferredShading);
            Info($"light-1e runs: map version {v0} to {v1} in {Time.frameCount - f0} frames ({Time.realtimeSinceStartup - t0:0.0} s), ready {ShGet<bool>("Ready")}, " +
                 $"average {ShGet<float>("Avg"):0.###}, pattern {ShGet<float>("Pattern"):0.##}, size {ShGet<int>("MapSize")}; slot {mode} '{(cur ? cur.name : "none")}'; {Prop(_light1d, "Raw")}");
            Check("light-1e runs: the mod's deferred shader has the slot", mode == BuiltinShaderMode.UseCustom && cur && cur.name == DsName, $"{mode} '{(cur ? cur.name : "none")}'");
            Check("light-1e runs: a map is built and in use", v1 > v0 && ShGet<bool>("Ready") && ShGet<bool>("Active"), $"version {v0} to {v1}, ready {ShGet<bool>("Ready")}");
            int v2 = ShGet<int>("Version");
            yield return Wait(10f);
            Info($"light-1e runs: {ShGet<int>("Version") - v2} maps in 10 s at Medium");

            // Off gives the slot back as it was before the feature took it.
            shQ.SetSerializedValue("Off");
            yield return Frames(5);
            var offShader = GraphicsSettings.GetCustomShader(BuiltinShaderType.DeferredShading);
            var offMode = GraphicsSettings.GetShaderMode(BuiltinShaderType.DeferredShading);
            Check("light-1e runs: Off gives the slot back (not the mod's shader) and the light its packed-cloud cut", (!offShader || offShader.name != DsName) && !ShGet<bool>("Active"),
                $"{offMode} '{(offShader ? offShader.name : "none")}', active {ShGet<bool>("Active")}");
            shQ.SetSerializedValue("Medium");
            yield return WaitMap(ShGet<int>("Version"), 30f);
        }

        // ---- 2. the map has the clouds' shape ----

        private static IEnumerator ReadR(RenderTexture rt, Action<float[]> done)
        {
            var req = AsyncGPUReadback.Request(rt, 0, TextureFormat.RFloat);
            while (!req.done) yield return null;
            done(req.hasError ? null : req.GetData<float>().ToArray());
        }

        private IEnumerator ShMap(object clouds, Spot s)
        {
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            yield return MoveTo(s.Stand);
            yield return Pin(s.Eye, s.Look);
            var stats = new Dictionary<string, (float min, float max, float mean, float under)>();
            foreach (var name in new[] { "fair", "cloudy", "overcast", "storm" })
            {
                Force(clouds, CloudMoods.First(m => m.Name == name).Mood);
                yield return Wait(4f);   // the mood eases in
                yield return WaitMap(ShGet<int>("Version"), 30f);
                var map = ShGet<RenderTexture>("Map");
                float[] px = null;
                if (map) yield return ReadR(map, d => px = d);
                if (px == null || px.Length == 0) { Check($"light-1e map {name}: read back", false, "no map"); continue; }
                float mn = px.Min(), mx = px.Max(), mean = px.Average(), under = px.Count(v => v < 0.5f) / (float)px.Length;
                bool finite = px.All(v => !float.IsNaN(v) && !float.IsInfinity(v));
                stats[name] = (mn, mx, mean, under);
                Info($"light-1e map {name}: transmittance min {mn:0.###}, max {mx:0.###}, mean {mean:0.###}, share under 0.5 {under:0.###}; average used {ShGet<float>("Avg"):0.###}; {Prop(_light1d, "Raw")}");
                Check($"light-1e map {name}: finite, between 0 and 1", finite && mn >= 0f && mx <= 1.0001f, $"min {mn}, max {mx}");
                var buf = new Texture2D(map.width, map.height, TextureFormat.RFloat, false, true);
                buf.SetPixelData(px, 0);
                buf.Apply();
                var png = new Texture2D(map.width / 4, map.height / 4, TextureFormat.RGB24, false);
                for (int y = 0; y < png.height; y++)
                for (int x = 0; x < png.width; x++) { float v = buf.GetPixel(x * 4, y * 4).r; png.SetPixel(x, y, new Color(v, v, v)); }
                png.Apply();
                Directory.CreateDirectory(ShotDir);
                File.WriteAllBytes(Path.Combine(ShotDir, $"l1e-map-{name}.png"), png.EncodeToPNG());
                UnityEngine.Object.Destroy(buf);
                UnityEngine.Object.Destroy(png);
            }
            if (stats.TryGetValue("cloudy", out var c))
                Check("light-1e map cloudy: patches of shade and of sun (some texels under 0.2, some over 0.9)", c.min < 0.2f && c.max > 0.9f && c.under > 0.03f && c.under < 0.97f,
                    $"min {c.min:0.###}, max {c.max:0.###}, share under 0.5 {c.under:0.###}");
            if (stats.TryGetValue("fair", out var f) && stats.TryGetValue("storm", out var st))
                Check("light-1e map: more of the ground in shade the more packed the sky (fair less than storm)", f.under < st.under, $"fair {f.under:0.###}, storm {st.under:0.###}");
        }

        // ---- 3. no density: Unity's own lighting ----

        private IEnumerator ShIdentity(object clouds, ConfigEntryBase shQ, Spot s, float[] mood)
        {
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            yield return MoveTo(s.Stand);
            yield return Pin(s.Eye, s.Look);
            Force(clouds, mood);
            ShSet("Sigma", 0f);
            yield return WaitMap(ShGet<int>("Version"), 30f);
            float tw = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - tw < 8f && Mathf.Abs(ShGet<float>("Avg") - 1f) > 0.002f) yield return null;
            float dim = Lighting1eDim();
            Info($"light-1e identity: average {ShGet<float>("Avg"):0.####}, the mood's packing {dim:0.###}");
            NeutralLuts();
            Texture2D off1 = null, on = null, off2 = null;
            shQ.SetSerializedValue("Off");
            yield return Frames(4);
            yield return Capture(t => off1 = t);
            shQ.SetSerializedValue("Medium");
            yield return WaitMap(ShGet<int>("Version"), 30f);
            tw = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - tw < 8f && Mathf.Abs(ShGet<float>("Avg") - 1f) > 0.002f) yield return null;
            yield return Capture(t => on = t);
            shQ.SetSerializedValue("Off");
            yield return Frames(4);
            yield return Capture(t => off2 = t);
            ShSet("Sigma", 0.05f);
            shQ.SetSerializedValue("Medium");
            if (!off1 || !on || !off2) { Check("light-1e identity: screen grabs", false); yield break; }
            double dOn = MeanDiff(off1, on), dOff = MeanDiff(off1, off2);
            Info($"light-1e identity: mean pixel difference, on (no density) against off {dOn:0.0000}, off against off {dOff:0.0000}");
            Check("light-1e identity: with no cloud density the screen is as with the feature off (the mod's shader renders as Unity's)", dOn <= dOff + 0.003 || dim > 0.05f,
                $"on {dOn:0.0000}, off-to-off {dOff:0.0000}{(dim > 0.05f ? $" (the mood's packing {dim:0.##}: Off cuts the sun, so not comparable)" : "")}");
            foreach (var t in new[] { off1, on, off2 }) UnityEngine.Object.Destroy(t);
        }

        private float Lighting1eDim()
        {
            var sky = ModField("_sky");
            float o = sky != null ? (float)sky.GetType().GetField("Overcast").GetValue(sky) : 0f, st = sky != null ? (float)sky.GetType().GetField("Storm").GetValue(sky) : 0f;
            return Mathf.Max(o, st);
        }

        private static double MeanDiff(Texture2D a, Texture2D b)
        {
            var x = a.GetPixels32(); var y = b.GetPixels32();
            double d = 0;
            for (int i = 0; i < x.Length; i++) d += (Mathf.Abs(x[i].r - y[i].r) + Mathf.Abs(x[i].g - y[i].g) + Mathf.Abs(x[i].b - y[i].b)) / 765f;
            return d / x.Length;
        }

        // ---- 4. the projection: a known pattern lands where it should ----

        private IEnumerator ShProjection(object clouds, Spot s, float[] mood)
        {
            const int N = 256, Block = 2;   // 62.5 m blocks: smaller than the shift a building's height gives at these suns
            var rng = new System.Random(1234);
            var blocks = new Texture2D(N, N, TextureFormat.RFloat, false, true) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            var cpu = new float[N * N];
            for (int by = 0; by < N / Block; by++)
            for (int bx = 0; bx < N / Block; bx++)
            {
                float v = rng.NextDouble() < 0.5 ? 0.15f : 1f;
                for (int y = 0; y < Block; y++) for (int x = 0; x < Block; x++) cpu[(by * Block + y) * N + bx * Block + x] = v;
            }
            blocks.SetPixelData(cpu, 0); blocks.Apply();
            Texture2D Flat(float v)
            {
                var t = new Texture2D(4, 4, TextureFormat.RFloat, false, true) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
                t.SetPixelData(Enumerable.Repeat(v, 16).ToArray(), 0); t.Apply();
                return t;
            }
            var ones = Flat(1f); var zeros = Flat(0f);
            float Sample(float u, float v)
            {
                if (u < 0 || u > 1 || v < 0 || v > 1) return 1f;
                float fx = u * N - 0.5f, fy = v * N - 0.5f;
                int x0 = Mathf.Clamp(Mathf.FloorToInt(fx), 0, N - 1), y0 = Mathf.Clamp(Mathf.FloorToInt(fy), 0, N - 1);
                int x1 = Mathf.Min(x0 + 1, N - 1), y1 = Mathf.Min(y0 + 1, N - 1);
                float tx = Mathf.Clamp01(fx - x0), ty = Mathf.Clamp01(fy - y0);
                return Mathf.Lerp(Mathf.Lerp(cpu[y0 * N + x0], cpu[y0 * N + x1], tx), Mathf.Lerp(cpu[y1 * N + x0], cpu[y1 * N + x1], tx), ty);
            }
            try
            {
                yield return MoveTo(s.Stand);
                yield return Pin(s.Eye, s.Look);
                Force(clouds, mood);
                bool first = true;
                foreach (float time in new[] { 35f, 135f })
                {
                    if (ModTime.HasCycle) yield return SetTimeAndWait(time);
                    yield return WaitMap(ShGet<int>("Version"), 30f);
                    yield return WaitMap(ShGet<int>("Version"), 30f);   // a map from this sun, after the time change
                    ShSet("DebugAvg", 1f);
                    NeutralLuts();
                    Texture2D a = null, b = null, c = null;
                    ShSet("DebugMap", ones); yield return Frames(4); yield return Capture(t => a = t);
                    Texture2D a2 = null;
                    if (first)
                    {
                        // The average put in the light and taken out per pixel: at 0.2 the deferred pixels match the frame at 1
                        // (the ground's bounce shifts a little with it); the ones that don't are lit forward (water, glass).
                        ShSet("DebugAvg", 0.2f); yield return Frames(4); yield return Capture(t => a2 = t);
                        ShSet("DebugAvg", 1f); yield return Frames(4);
                    }
                    ShSet("DebugMap", blocks); yield return Frames(4); yield return Capture(t => b = t);
                    Vector2 centre = ShGet<Vector2>("BoundCentre");
                    Vector3 L = ShGet<Vector3>("MapToLight");
                    ShSet("DebugMap", zeros); yield return Frames(4); yield return Capture(t => c = t);
                    yield return Hold($"1E PROJECTION AT {time:0}");
                    ShSet("DebugMap", blocks); yield return Frames(4);
                    yield return Shot($"l1e-proj-{time:0}");
                    ShSet("DebugMap", null); ShSet("DebugAvg", -1f);
                    var cam = Cam1();
                    if (!a || !b || !c || !cam) { Check($"light-1e projection at {time:0}: screen grabs", false); continue; }
                    var pa = a.GetPixels(); var pb = b.GetPixels(); var pc = c.GetPixels();
                    int w = a.width, h = a.height;
                    if (first && a2)
                    {
                        var p2 = a2.GetPixels();
                        var rel = new List<float>();
                        var mask = new Texture2D(w, h, TextureFormat.RGB24, false);
                        for (int i = 0; i < pa.Length; i++)
                        {
                            float la = Lum(pa[i]), lc = Lum(pc[i]), l2 = Lum(p2[i]);
                            bool sunlit = la - lc > 0.08f;
                            float d = la > 1e-3f ? Mathf.Abs(l2 - la) / la : 0f;
                            if (sunlit) rel.Add(d);
                            float g = Lum(pa[i]) * 0.5f;
                            mask.SetPixel(i % w, i / w, sunlit && d > 0.05f ? new Color(1f, 0.1f, 0.1f) : new Color(g, g, g));
                        }
                        mask.Apply();
                        Directory.CreateDirectory(ShotDir);
                        File.WriteAllBytes(Path.Combine(ShotDir, "l1e-forward-mask.png"), mask.EncodeToPNG());
                        UnityEngine.Object.Destroy(mask);
                        rel.Sort();
                        float medRel = rel.Count > 0 ? rel[rel.Count / 2] : float.NaN, off = rel.Count > 0 ? rel.Count(v => v > 0.05f) / (float)rel.Count : float.NaN;
                        Info($"light-1e average undone: {rel.Count} sunlit pixels; relative change with the average at 0.2 instead of 1: median {medRel:0.###}, 90th percentile {(rel.Count > 0 ? rel[(int)(rel.Count * 0.9f)] : float.NaN):0.###}; " +
                             $"share changed over 5% (lit forward, or the bounce) {off:0.###} (red in l1e-forward-mask)");
                        Check("light-1e average undone: the average put in the light comes back out per deferred pixel", rel.Count >= 300 && medRel < 0.03f,
                            $"{rel.Count} pixels, median change {medRel:0.###}");
                        UnityEngine.Object.Destroy(a2);
                    }
                    first = false;
                    var obs = new List<float>();
                    var exp = new List<float>[7];
                    for (int k = 0; k < 7; k++) exp[k] = new List<float>();
                    float half = 4000f;
                    for (int y = 4; y < h; y += 8)
                    for (int x = 4; x < w; x += 8)
                    {
                        int i = y * w + x;
                        float la = Lum(pa[i]), lb = Lum(pb[i]), lc = Lum(pc[i]);
                        if (la - lc < 0.08f) continue;   // not lit by the sun here (in its shadow, or not deferred)
                        if (!Physics.Raycast(cam.ScreenPointToRay(new Vector3(x + 0.5f, y + 0.5f, 0f)), out var hit, 3000f, ~0, QueryTriggerInteraction.Ignore)) continue;
                        var p = hit.point;
                        var p0 = new Vector2(p.x - L.x * p.y / L.y, p.z - L.z * p.y / L.y);
                        float u = (p0.x - centre.x) / (2f * half) + 0.5f, v = (p0.y - centre.y) / (2f * half) + 0.5f;
                        obs.Add(Mathf.Clamp((lb - lc) / (la - lc), -0.5f, 1.5f));
                        exp[0].Add(Sample(u, v));
                        exp[1].Add(Sample(1f - u, v));
                        exp[2].Add(Sample(u, 1f - v));
                        exp[3].Add(Sample(v, u));
                        exp[4].Add(Sample(1f - u, 1f - v));
                        // The height ignored (the point's own x, z), and projected the wrong way.
                        exp[5].Add(Sample((p.x - centre.x) / (2f * half) + 0.5f, (p.z - centre.y) / (2f * half) + 0.5f));
                        exp[6].Add(Sample((p.x + L.x * p.y / L.y - centre.x) / (2f * half) + 0.5f, (p.z + L.z * p.y / L.y - centre.y) / (2f * half) + 0.5f));
                    }
                    var r = exp.Select(e => Pearson(obs, e)).ToArray();
                    float best = r.Skip(1).Max();
                    Info($"light-1e projection at {time:0} (toward the light {L.x:0.##} {L.y:0.##} {L.z:0.##}): {obs.Count} sunlit points; correlation with the pattern {r[0]:0.###}, " +
                         $"mirrored across {r[1]:0.###}, mirrored along {r[2]:0.###}, transposed {r[3]:0.###}, half-turned {r[4]:0.###}, height ignored {r[5]:0.###}, height the wrong way {r[6]:0.###}");
                    Check($"light-1e projection at {time:0}: the pattern lands where projected along the sun (not its mirrors, nor with the height ignored or reversed)", obs.Count >= 300 && r[0] > 0.6f && r[0] - best > 0.3f,
                        $"{obs.Count} points, correlation {r[0]:0.###}, best mirror {best:0.###}");
                    foreach (var t in new[] { a, b, c }) UnityEngine.Object.Destroy(t);
                }
            }
            finally
            {
                ShSet("DebugMap", null); ShSet("DebugAvg", -1f);
                UnityEngine.Object.Destroy(blocks); UnityEngine.Object.Destroy(ones); UnityEngine.Object.Destroy(zeros);
            }
        }

        private static float Pearson(List<float> a, List<float> b)
        {
            int n = a.Count;
            if (n < 3) return float.NaN;
            double ma = a.Average(), mb = b.Average(), sab = 0, saa = 0, sbb = 0;
            for (int i = 0; i < n; i++) { double da = a[i] - ma, db = b[i] - mb; sab += da * db; saa += da * da; sbb += db * db; }
            return saa > 0 && sbb > 0 ? (float)(sab / Math.Sqrt(saa * sbb)) : 0f;
        }

        // ---- 5. indoors: untouched ----

        private IEnumerator ShIndoors(object clouds, ConfigEntryBase shQ, float[] mood)
        {
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            Force(clouds, mood);
            yield return MoveTo(new Vector3(-179.8f, 50.7f, 21.1f), ground: false);
            float t0 = Time.realtimeSinceStartup;
            while (!SceneLoaded("WobblyIsland_Special_City_Hospital") && Time.realtimeSinceStartup - t0 < 30f) yield return null;
            yield return Pin(new Vector3(-154f, 43f, 23f), new Vector3(-154f, 43f, 33f));
            var cam = Cam1();
            float tw = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - tw < 8f && Outdoor1d(cam) != 0f) yield return null;
            NeutralLuts();
            Texture2D on1 = null, off = null, on2 = null;
            yield return Capture(t => on1 = t);
            shQ.SetSerializedValue("Off"); yield return Frames(4);
            yield return Capture(t => off = t);
            shQ.SetSerializedValue("Medium"); yield return Frames(4);
            yield return Capture(t => on2 = t);
            if (!on1 || !off || !on2) { Check("light-1e indoors: screen grabs", false); yield break; }
            double d = MeanDiff(on1, off), dn = MeanDiff(on1, on2);
            Info($"light-1e indoors (hospital): outdoor weight {Outdoor1d(cam):0.###}; mean pixel difference on against off {d:0.0000}, on against on {dn:0.0000}");
            Check("light-1e indoors: the hospital looks the same with the cloud shadows on and off", d <= dn + 0.002, $"on-off {d:0.0000}, on-on {dn:0.0000}");
            yield return Hold("1E INDOORS: HOSPITAL");
            yield return Shot("l1e-indoors-hospital");
            foreach (var t in new[] { on1, off, on2 }) UnityEngine.Object.Destroy(t);
        }

        // ---- 6. the moods, off against on, for the owner ----

        private IEnumerator ShMoods(object clouds, ConfigEntryBase shQ, Spot village, Spot sea)
        {
            var cases = new List<(string Name, Spot Where, float Time, string Mood)>
            {
                ("village-fair-noon", village, 90f, "fair"),
                ("village-cloudy-noon", village, 90f, "cloudy"),
                ("village-cloudy-morning", village, 40f, "cloudy"),
                ("village-overcast-noon", village, 90f, "overcast"),
                ("village-storm-noon", village, 90f, "storm"),
                ("sea-cloudy-dusk", sea, 170f, "cloudy"),
                ("village-cloudy-night", village, 270f, "cloudy"),
            };
            int k = 0;
            foreach (var cs in cases)
            {
                k++;
                if (ModTime.HasCycle) yield return SetTimeAndWait(cs.Time);
                yield return MoveTo(cs.Where.Stand);
                yield return Pin(cs.Where.Eye, cs.Where.Look);
                Force(clouds, CloudMoods.First(m => m.Name == cs.Mood).Mood);
                for (int ab = 0; ab < 2; ab++)
                {
                    shQ.SetSerializedValue(ab == 0 ? "Off" : "Medium");
                    yield return Wait(3f);
                    if (ab == 1) yield return WaitMap(ShGet<int>("Version"), 30f);
                    NeutralLuts();
                    Info($"light-1e {cs.Name} {(ab == 0 ? "a off" : "b on")}: average {ShGet<float>("Avg"):0.###}, pattern {ShGet<float>("Pattern"):0.##}, ready {ShGet<bool>("Ready")}; {Prop(_light1d, "Raw")}");
                    if (ab == 1 && cs.Time > 200f)
                        Check("light-1e night: the map is the moon's, and in use", ShGet<bool>("Ready") && !ShGet<bool>("MapIsSun"), $"ready {ShGet<bool>("Ready")}, the sun's {ShGet<bool>("MapIsSun")}");
                    yield return Hold($"1E {cs.Name.ToUpper()}: {(ab == 0 ? "NO CLOUD SHADOWS" : "CLOUD SHADOWS")}");
                    yield return Shot($"l1e{k:00}-{cs.Name}-{(ab == 0 ? "a-off" : "b-shadows")}");
                }
            }
            shQ.SetSerializedValue("Medium");
        }

        // ---- light-1e-top: the shadows from high up (owner: the patches read best from above) ----

        private IEnumerator Light1eTop()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            _sh1e = ModField("_shadows");
            var cloudsOn = ModConfig("Clouds", "Enabled");
            var lightOn = ModConfig("Lighting", "Enabled");
            var shQ = ModConfig("Lighting", "CloudShadows");
            bool loaded = _skyMode != null && clouds != null && _light1d != null && _sh1e != null && cloudsOn != null && lightOn != null && shQ != null;
            Check("light-1e-top: the mod is loaded with its clouds, lighting and cloud shadows", loaded);
            if (!loaded) yield break;
            string modeWas = _skyMode.GetSerializedValue(), cloudsWas = cloudsOn.GetSerializedValue(), lightWas = lightOn.GetSerializedValue(), shWas = shQ.GetSerializedValue();
            _restore.Add(() =>
            {
                shQ.SetSerializedValue(shWas);
                _skyMode.SetSerializedValue(modeWas); cloudsOn.SetSerializedValue(cloudsWas); lightOn.SetSerializedValue(lightWas);
                Force(clouds, null);
            });
            cloudsOn.SetSerializedValue("true");
            yield return SetMode("Overhaul");
            lightOn.SetSerializedValue("true");
            yield return ClearWeather();
            // About 1 km up (the cloud base is at 2 km), looking down at 57 degrees over the middle of the island.
            var stand = IslandSpots[0].Stand;
            var eye = new Vector3(100f, 1000f, -300f);
            var look = new Vector3(0f, 40f, 300f);
            yield return MoveTo(stand);
            var cases = new List<(string Name, float Time, string Mood)>
            {
                ("cloudy-noon", 90f, "cloudy"), ("cloudy-morning", 40f, "cloudy"), ("fair-noon", 90f, "fair"),
                ("storm-noon", 90f, "storm"), ("cloudy-dusk", 165f, "cloudy"),
            };
            int k = 0;
            foreach (var cs in cases)
            {
                k++;
                if (ModTime.HasCycle) yield return SetTimeAndWait(cs.Time);
                yield return Pin(eye, look);
                Force(clouds, CloudMoods.First(m => m.Name == cs.Mood).Mood);
                for (int ab = 0; ab < 2; ab++)
                {
                    shQ.SetSerializedValue(ab == 0 ? "Off" : "Medium");
                    yield return Wait(3f);
                    if (ab == 1) yield return WaitMap(ShGet<int>("Version"), 30f);
                    NeutralLuts();
                    Info($"light-1e-top {cs.Name} {(ab == 0 ? "a off" : "b on")}: average {ShGet<float>("Avg"):0.###}, ready {ShGet<bool>("Ready")}; {Prop(_light1d, "Raw")}");
                    yield return Hold($"1E FROM ABOVE {cs.Name.ToUpper()}: {(ab == 0 ? "NO CLOUD SHADOWS" : "CLOUD SHADOWS")}");
                    yield return Shot($"l1et{k:00}-{cs.Name}-{(ab == 0 ? "a-off" : "b-shadows")}");
                }
                if (cs.Name == "cloudy-noon")
                {
                    // The shadows moving with the clouds: three more shots 8 s apart (the clock frozen, the wind not).
                    for (int m = 1; m <= 3; m++)
                    {
                        yield return Wait(8f);
                        NeutralLuts();
                        yield return Shot($"l1et{k:00}-{cs.Name}-c-later-{m * 8}s");
                    }
                }
            }
            shQ.SetSerializedValue(shWas);
            Unpin();
        }

        // ---- 7. the GPU time of the map's dispatches, per level ----

        private IEnumerator ShCost(object clouds, ConfigEntryBase shQ, Spot s, float[] mood)
        {
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            yield return MoveTo(s.Stand);
            yield return Pin(s.Eye, s.Look);
            Force(clouds, mood);
            yield return Frames(20);
            var rt = new RenderTexture(4, 4, 0, RenderTextureFormat.ARGB32) { name = "GO 1e timer", hideFlags = HideFlags.HideAndDontSave };
            rt.Create();
            D3DTimer.Resource = rt.GetNativeTexturePtr();
            var once = new CommandBuffer { name = "GO 1e timer once" };
            bool released = false;
            void Release()
            {
                if (released) return;
                released = true;
                ShSet("TimingHook", null);
                once.Clear();
                once.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpRelease, 0, 0), IntPtr.Zero);
                Graphics.ExecuteCommandBuffer(once);
                once.Release();
                if (rt) { rt.Release(); UnityEngine.Object.Destroy(rt); }
            }
            _restore.Add(Release);
            once.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpInit, 0, 0), IntPtr.Zero);
            Graphics.ExecuteCommandBuffer(once);
            yield return Frames(5);
            once.Clear();
            once.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpQueries, 0, 0), IntPtr.Zero);
            Graphics.ExecuteCommandBuffer(once);
            yield return Frames(5);
            bool ready = D3DTimer.Error == null && D3DTimer.Device != IntPtr.Zero && D3DTimer.ContextType == 0 && D3DTimer.CreateHr == 0;
            Check("light-1e cost: the D3D11 timer starts", ready, $"error {D3DTimer.Error ?? "none"}, create {D3DTimer.CreateHr:X}");
            if (!ready) yield break;
            Action<CommandBuffer, bool> hook = (cb, begin) =>
            {
                int sl = Time.frameCount % D3DTimer.Slots;
                if (begin)
                {
                    cb.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpFrameBegin, sl, 0), IntPtr.Zero);
                    cb.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpStamp, sl, 0), IntPtr.Zero);
                }
                else
                {
                    cb.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpStamp, sl, 1), IntPtr.Zero);
                    cb.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpFrameEnd, sl, 0), IntPtr.Zero);
                }
            };
            ShSet("TimingHook", hook);
            int vs0 = QualitySettings.vSyncCount, fps0 = Application.targetFrameRate;
            QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1;
            var med = new Dictionary<string, double>();
            try
            {
                // High (2048) at noon only: no 2048 at a low sun in the first game run (the freeze rule).
                foreach (var level in new[] { "Low", "Medium", "High" })
                {
                    shQ.SetSerializedValue(level);
                    yield return Frames(30);
                    int v0 = ShGet<int>("Version");
                    int w0; lock (D3DTimer.Lock) w0 = D3DTimer.Written;
                    var cpu = new List<float>();
                    float t0 = Time.realtimeSinceStartup;
                    for (int i = 0; i < 300; i++) { yield return null; cpu.Add(ShGet<float>("CpuMs")); }
                    float secs = Time.realtimeSinceStartup - t0;
                    int maps = ShGet<int>("Version") - v0;
                    yield return Frames(D3DTimer.Slots + 2);
                    var gpu = new List<double>();
                    lock (D3DTimer.Lock)
                    {
                        int w1 = D3DTimer.Written;
                        for (int r = Math.Max(w0, w1 - D3DTimer.Rows + 1); r < w1; r++)
                        {
                            int row = r % D3DTimer.Rows;
                            double freq = D3DTimer.Results[row, 0];
                            ulong t0g = D3DTimer.Results[row, 1], t1g = D3DTimer.Results[row, 2];
                            if (freq <= 0 || t0g == 0 || t1g < t0g) continue;
                            gpu.Add((t1g - t0g) / freq * 1000.0);
                        }
                    }
                    gpu.Sort(); cpu.Sort();
                    double mg = gpu.Count > 0 ? gpu[gpu.Count / 2] : double.NaN;
                    double p90 = gpu.Count > 0 ? gpu[(int)(gpu.Count * 0.9)] : double.NaN;
                    Info($"light-1e cost {level}: GPU median {mg:0.000} ms, 90th percentile {p90:0.000} ms over {gpu.Count} frames; main thread median {cpu[cpu.Count / 2]:0.000} ms; " +
                         $"{maps} maps in {secs:0.0} s ({(maps > 0 ? secs / maps : float.NaN):0.0} s each)");
                    med[level] = mg;
                }
            }
            finally
            {
                QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0;
                shQ.SetSerializedValue("Medium");
                Release();
            }
            Check("light-1e cost: every level timed, each under 0.3 ms of GPU a frame", med.Count == 3 && med.Values.All(m => !double.IsNaN(m) && m < 0.3),
                string.Join("; ", med.Select(kv => $"{kv.Key} {kv.Value:0.000} ms")));
        }
    }
}
