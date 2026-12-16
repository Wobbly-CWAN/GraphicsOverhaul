// Graphics Overhaul self-test, mode snow-pop: why fresh snow pops (the owner, 2026-12-16: "the snow effect on the ground is in a
// rough state. It pops in and out all the time"; weather-design.md "Paused: fresh snow"). A measurement first, then checks.
// Fresh snow on, at noon, on 1.2's snowy island (1.1: its default kind set to snow and the field's tiles drawn again), a camera
// standing, turning, walking and driving, in clear weather (snow lying) and in the storm (falling). Every frame the snow pass
// writes, per block of 8 x 8 pixels, the cover's terms (the snow, the level, the openness, the textured snow) and the world
// point there (Snow.shader passes 9 to 12); each block is matched to last frame's block at the same world point (within 2 cm:
// the same block for a still camera, else one in the same 0.1 m cell), and a jump of 0.3 or more in the snow is a pop, put
// down to the term that jumped with it. Only where the game's surface there stayed the same (its albedo within 0.04, its
// normal's y within 0.05) is a pop the snow's own: elsewhere the picture under it changed (a body moved, a shell came or
// went). Beside it, per frame: the ground's memory (ready, slots stepped, whether the snow took it), the field (the camera's
// mode, fine tiles drawn and missing), the shells (drawn, listed, the cap). Then the same drive with a term left out
// (Snow.Switch). Round 2 matched by the 0.1 m cell alone: at 9 m two neighbouring blocks share a cell, and the 58 pops a
// frame standing still were blocks matched to their neighbour.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using BepInEx.Configuration;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private object _popSnow, _popAcc, _popOcc;
        private Texture2D _popTexA, _popTexB;
        private float[] _popCur, _popPrev;           // per block (PopStride): snow, level, open, textured, y, normal's y, fresh, textured as before W3, smoothness, the game's snow texture's luminance
        private const int PopStride = 10;
        private Dictionary<long, int> _popCellsCur = new Dictionary<long, int>(), _popCellsPrev = new Dictionary<long, int>();

        private sealed class PopRun
        {
            public string Name;
            public int Frames, Matched, PopFrames, Pops, ByLevel, ByOpen, ByTextured, ByNone, LumPops;
            public int Moved, MovedPops, OldPops, OldWorstFrame, CapFrames, MovedAtShell;
            public float OldWorstShare, CapNearest = float.MaxValue;
            public int ReadyOff, AccOff, NoStep, ModeChanges, AccFlips, ReadyFlips, PopsAtFlip, TileFrames, PopsAtTile, ShellLists, PopsAtShell;
            public int Alternating, InJobTile, Detailed;
            public float WorstShare;
            public string WorstAt = "";
            public readonly StringBuilder Lines = new StringBuilder();
        }

        private IEnumerator SnowPop()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var clouds = ModField("_clouds");
            _precip = ModField("_precip");
            _popSnow = ModField("_snow"); _popAcc = ModField("_acc"); _popOcc = ModField("_occ");
            var on = ModConfig("Weather", "FreshSnow");
            bool loaded = clouds != null && _precip != null && _popSnow != null && _popOcc != null && on != null && UnitySingleton<WeatherSystem>.InstanceExists;
            Check("snow-pop: the mod is loaded with its fresh snow, field, precipitation and a weather system", loaded);
            if (!loaded) yield break;
            var S = _popSnow.GetType();
            var ws = UnitySingleton<WeatherSystem>.Instance;
            var all = ws.GetAllWeatherData() ?? new WeatherData[0];
            int was = Array.IndexOf(all, ws.GetCurrentWeatherData());
            string onWas = on.GetSerializedValue();
            var defaultWas = ws.defaultRainingType;
            _restore.Add(() =>
            {
                S.GetField("DebugCam").SetValue(_popSnow, null);
                S.GetField("Switch").SetValue(_popSnow, Vector4.zero);
                on.SetSerializedValue(onWas);
                Force(clouds, null);
                if (UnitySingleton<WeatherSystem>.InstanceExists)
                {
                    UnitySingleton<WeatherSystem>.Instance.defaultRainingType = defaultWas;
                    if (was >= 0) UnitySingleton<WeatherSystem>.Instance.ServerSetWeatherByIndex(was, true);
                }
                if (_popTexA) UnityEngine.Object.Destroy(_popTexA);
                if (_popTexB) UnityEngine.Object.Destroy(_popTexB);
                if (_popTexC) UnityEngine.Object.Destroy(_popTexC);
                if (_popTexD) UnityEngine.Object.Destroy(_popTexD);
            });
            int clear = Array.FindIndex(all, w => w?.data != null && w.data.fogEndDistance > 1000f && w.data.rainState == WeatherIntensity.None);
            int storm = Array.FindIndex(all, w => w?.data != null && w.data.bIsStorm);
            if (clear < 0 || storm < 0) { Check("snow-pop: clear and storm weathers exist", false); yield break; }
            Camera Cam() => ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            on.SetSerializedValue("true");

            var spot = IslandSpots.First(s => s.Name == "village");
            yield return MoveTo(spot.Stand);
            yield return Pin(spot.Eye, spot.Look);
            yield return SetTimeAndWait(90f);
            if (defaultWas != WeatherRainingType.Snow)
            {
                // 1.1: snow lies wherever the default rules; the field's tiles drawn before keep their kinds until drawn again.
                ws.defaultRainingType = WeatherRainingType.Snow;
                var dirty = _popOcc.GetType().GetMethod("Dirty", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance, null, new[] { typeof(Rect) }, null);
                dirty?.Invoke(_popOcc, new object[] { new Rect(-1e5f, -1e5f, 2e5f, 2e5f) });
                Info($"snow-pop: the scene's default kind set to Snow (was {defaultWas}); {(dirty != null ? "every drawn tile marked to be drawn again" : "no Dirty(Rect)")}");
            }
            ws.ServerSetWeatherByIndex(clear, true);
            Force(clouds, null);
            clouds.GetType().GetMethod("Snap")?.Invoke(clouds, null);
            yield return Wait(8f);
            S.GetField("DebugCam").SetValue(_popSnow, Cam());

            // The path: from the stand along the spot's look, level; the camera 1.7 m (walking) or 4 m (a car's chase camera) over
            // the ground, looking 12 degrees down along it.
            var dir = Vector3.ProjectOnPlane(spot.Look - spot.Eye, Vector3.up).normalized;
            var runs = new List<PopRun>();
            IEnumerator Case(string name, float seconds, float speed, float turn, float above, Vector4 sw)
            {
                S.GetField("Switch").SetValue(_popSnow, sw);
                var start = spot.Stand - dir * (0.5f * speed * seconds);
                yield return Pin(PopEye(start, above), PopEye(start, above) + Quaternion.AngleAxis(12f, Vector3.Cross(dir, Vector3.up)) * dir * 10f);
                yield return Wait(4f);   // the field's tiles round the start
                var r = new PopRun { Name = name };
                yield return PopRecord(r, Cam, seconds, t =>
                {
                    var eye = PopEye(start + dir * (speed * t), above);
                    var d = Quaternion.AngleAxis(turn * t, Vector3.up) * dir;
                    var look = Quaternion.AngleAxis(12f, Vector3.Cross(d, Vector3.up)) * d;
                    return (eye, Quaternion.LookRotation(look, Vector3.up));
                });
                runs.Add(r);
                Info(PopSummary(r));
                if (r.Lines.Length > 0) Info($"snow-pop {name} frames with a pop or a change (frame: matched blocks, pops by level/open/textured/none, lum pops; " +
                                             $"memory ready/stepped/taken, field mode/fine drawn/missing, shells drawn/listed):\n{r.Lines}");
                S.GetField("Switch").SetValue(_popSnow, Vector4.zero);
            }

            yield return Case("clear, standing", 4f, 0f, 0f, 1.7f, Vector4.zero);
            yield return PopLook("the village");
            PopMaterials();
            yield return Case("clear, standing, kinds 1", 2f, 0f, 0f, 1.7f, new Vector4(0f, 0f, 1f, 0f));
            yield return Case("clear, standing, openness 1", 2f, 0f, 0f, 1.7f, new Vector4(0f, 1f, 0f, 0f));
            yield return Case("clear, standing, kinds and openness 1", 2f, 0f, 0f, 1.7f, new Vector4(0f, 1f, 1f, 0f));
            yield return Case("clear, turning 30 deg/s", 6f, 0f, 30f, 1.7f, Vector4.zero);
            yield return Case("clear, walking 5 m/s", 6f, 5f, 0f, 1.7f, Vector4.zero);
            // Probes (not checked): the textured term's luminance ramp for the palette's near-white elsewhere, and off.
            {
                var lumF = S.GetField("SnowishLum");
                if (lumF != null)
                {
                    var lumWas = (Vector2)lumF.GetValue(_popSnow);
                    _restore.Add(() => lumF.SetValue(_popSnow, lumWas));
                    foreach (var ramp in new[] { new Vector2(0.93f, 0.95f), new Vector2(0.78f, 0.84f), new Vector2(2f, 3f) })
                    {
                        lumF.SetValue(_popSnow, ramp);
                        yield return Case(ramp.x > 1f ? "clear, walking, probe: the palette's near-white not snow"
                                                      : $"clear, walking, probe: the palette's near-white from {ramp.x:0.00} to {ramp.y:0.00}", 6f, 5f, 0f, 1.7f, Vector4.zero);
                    }
                    lumF.SetValue(_popSnow, lumWas);
                }
            }
            // Creeping: under 2 cm a frame every block's world point moves by the camera's step (on level ground), so the whole
            // screen matches, the far field's edges too (moving faster, only blocks that land on last frame's points match).
            yield return Case("clear, creeping 0.6 m/s", 8f, 0.6f, 0f, 1.7f, Vector4.zero);
            yield return Case("clear, driving 20 m/s", 6f, 20f, 0f, 4f, Vector4.zero);
            yield return Case("clear, driving, without the memory", 6f, 20f, 0f, 4f, new Vector4(0f, 0f, 0f, 1f));
            yield return Case("clear, driving, openness 1", 6f, 20f, 0f, 4f, new Vector4(0f, 1f, 0f, 0f));
            yield return Case("clear, driving, without the textured snow", 6f, 20f, 0f, 4f, new Vector4(1f, 0f, 0f, 0f));
            // Half cover forced (the most edges the fresh cover has), walking and driving: in clear weather the level is near 0,
            // so the cases above test the textured snow alone.
            S.GetField("ForceCover").SetValue(_popSnow, 0.5f);
            _restore.Add(() => S.GetField("ForceCover").SetValue(_popSnow, -1f));
            yield return Case("half cover, walking 5 m/s", 6f, 5f, 0f, 1.7f, Vector4.zero);
            yield return Case("half cover, driving 20 m/s", 6f, 20f, 0f, 4f, Vector4.zero);
            S.GetField("ForceCover").SetValue(_popSnow, -1f);
            ws.ServerSetWeatherByIndex(storm, true);
            Force(clouds, null);
            clouds.GetType().GetMethod("Snap")?.Invoke(clouds, null);
            yield return Wait(10f);
            yield return Case("storm, standing", 4f, 0f, 0f, 1.7f, Vector4.zero);
            yield return Case("storm, driving 20 m/s", 6f, 20f, 0f, 4f, Vector4.zero);
            yield return Case("storm, creeping 0.6 m/s", 8f, 0.6f, 0f, 1.7f, Vector4.zero);
            ws.ServerSetWeatherByIndex(clear, true);
            yield return PopLookChecks(Cam);
            // The snow mountain (snow in its textures on both builds): its look, and a standing camera there.
            ws.ServerSetWeatherByIndex(clear, true);
            var mountain = IslandSpots.First(s => s.Name == "snow-mountain");
            yield return MoveTo(mountain.Stand);
            yield return Pin(mountain.Eye, mountain.Look);
            yield return Wait(8f);
            {
                var r = new PopRun { Name = "mountain, clear, standing" };
                yield return PopRecord(r, Cam, 4f, t => (mountain.Eye, Quaternion.LookRotation(mountain.Look - mountain.Eye, Vector3.up)));
                runs.Add(r);
                Info(PopSummary(r));
                if (r.Lines.Length > 0) Info($"snow-pop {r.Name} frames with a pop or a change:\n{r.Lines}");
            }
            yield return PopLook("the snow mountain");
            yield return Shot("snowpop-mountain");
            S.GetField("DebugCam").SetValue(_popSnow, null);

            // The checks, on surfaces that stayed the same: a standing camera shows no pop at all; moving, no frame pops more
            // than 0.5% of what it sees. And the shells aren't cut by their cap where they're still deep.
            foreach (var r in runs.Where(r => r.Name.EndsWith("standing")))
                Check($"snow-pop: {r.Name}: nothing pops (under 0.05% of the matched blocks a frame, at worst)", r.Matched > 0 && r.WorstShare < 0.0005f,
                      $"worst {r.WorstShare:P3}{r.WorstAt}; {r.PopFrames} of {r.Frames} frames pop; {r.Matched / Mathf.Max(1, r.Frames)} blocks a frame");
            foreach (var r in runs.Where(r => !r.Name.EndsWith("standing") && !r.Name.Contains("without") && !r.Name.Contains("openness") && !r.Name.Contains("probe")))
                Check($"snow-pop: {r.Name}: no frame pops 0.5% of what it sees", r.Matched > 0 && r.WorstShare < 0.005f,
                      $"worst {r.WorstShare:P3}{r.WorstAt}; {r.PopFrames} of {r.Frames} frames pop; {r.Matched / Mathf.Max(1, r.Frames)} blocks a frame");
            float capNearest = runs.Min(r => r.CapNearest), reach = PopShellSetting("ShellReach");
            Check("snow-pop: the shells' cap cuts none nearer than 0.7 of their reach (where they're still deep)",
                  capNearest >= 0.7f * reach, runs.Sum(r => r.CapFrames) == 0 ? "never capped" : $"the nearest cut {capNearest:0.0} m, the reach {reach:0} m");
        }

        /// <summary>The game's own snow as the G-buffer has it before the snow pass (the shells off for it: they'd be ours;
        /// where the pass finds snow in the textures, the textured term 0.9 or more), against the fresh snow's albedo: the
        /// quartiles of each channel and of the luminance (gamma).</summary>
        private IEnumerator PopLook(string where)
        {
            var S = _popSnow.GetType();
            var reachF = S.GetField("ShellReach");
            var reachWas = (float[])((float[])reachF.GetValue(_popSnow)).Clone();
            reachF.SetValue(_popSnow, new float[reachWas.Length]);
            yield return Frames(3);
            reachF.SetValue(_popSnow, reachWas);
            var da = S.GetField("DebugA").GetValue(_popSnow) as RenderTexture;
            var dc = S.GetField("DebugC").GetValue(_popSnow) as RenderTexture;
            var dd = S.GetField("DebugD").GetValue(_popSnow) as RenderTexture;
            if (!da || !dc || !dd) { Info($"snow-pop look at {where}: no debug targets"); yield break; }
            int w = da.width, h = da.height, n = w * h;
            var ta = new Texture2D(w, h, TextureFormat.RGBAHalf, false, true);
            var tc = new Texture2D(w, h, TextureFormat.RGBAHalf, false, true);
            var td = new Texture2D(w, h, TextureFormat.RGBAHalf, false, true);
            var was = RenderTexture.active;
            RenderTexture.active = da; ta.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
            RenderTexture.active = dc; tc.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
            RenderTexture.active = dd; td.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
            RenderTexture.active = was;
            var a = ta.GetPixels(); var c = tc.GetPixels(); var d = td.GetPixels();
            UnityEngine.Object.Destroy(ta); UnityEngine.Object.Destroy(tc); UnityEngine.Object.Destroy(td);
            var R = new List<float>(); var G = new List<float>(); var B = new List<float>(); var L = new List<float>(); var Sm = new List<float>();
            int fresh = 0, oldPart = 0;
            // The texture as the snow maps it against the G-buffer's albedo on the game's snow: their correlation (1 where the
            // mapping is the terrain's) and how many blocks agree within 0.03.
            double sx = 0, sy = 0, sxx = 0, syy = 0, sxy = 0; int agree = 0;
            for (int i = 0; i < n; i++)
            {
                if (a[i].g >= 0.05f && a[i].r > 0.5f) fresh++;
                if (a[i].a < 0.9f) continue;
                float lum = 0.2126f * c[i].r + 0.7152f * c[i].g + 0.0722f * c[i].b;
                R.Add(c[i].r); G.Add(c[i].g); B.Add(c[i].b); Sm.Add(d[i].g); L.Add(lum);
                if (d[i].a > 0.1f && d[i].a < 0.9f) oldPart++;
                double x = lum, y = d[i].b;
                sx += x; sy += y; sxx += x * x; syy += y * y; sxy += x * y;
                if (Mathf.Abs(lum - d[i].b) < 0.03f) agree++;
            }
            // Open, bright, neutral surfaces (b - r within 0.02, chroma under 0.05) by luminance: how many blocks, how much the
            // textured term takes them, their smoothness; the textured term's luminance ramp should sit where none are.
            {
                var cnt = new int[20]; var tex = new float[20]; var smo = new float[20];
                int blue = 0;
                for (int i = 0; i < n; i++)
                {
                    if (a[i].b < 0.9f) continue;
                    float l = 0.2126f * c[i].r + 0.7152f * c[i].g + 0.0722f * c[i].b;
                    float ch = Mathf.Max(c[i].r, Mathf.Max(c[i].g, c[i].b)) - Mathf.Min(c[i].r, Mathf.Min(c[i].g, c[i].b));
                    if (c[i].b - c[i].r >= 0.02f) { if (l >= 0.6f) blue++; continue; }
                    if (Mathf.Abs(c[i].b - c[i].r) >= 0.02f || ch >= 0.05f || l < 0.6f) continue;
                    int k = Mathf.Min(19, (int)((l - 0.6f) / 0.02f));
                    cnt[k]++; tex[k] += a[i].a; smo[k] += d[i].g;
                }
                var bins = Enumerable.Range(0, 20).Where(k => cnt[k] > 0)
                    .Select(k => $"{0.6f + 0.02f * k:0.00} {cnt[k]} (textured {tex[k] / cnt[k]:0.00}, smooth {smo[k] / cnt[k]:0.00})");
                Info($"snow-pop look at {where}: open bright neutral blocks by luminance: {string.Join("; ", bins)}; bluish (b - r 0.02 or more) {blue}");
            }
            int m = R.Count;
            double corr = m > 2 ? (m * sxy - sx * sy) / Math.Sqrt(Math.Max(1e-12, (m * sxx - sx * sx) * (m * syy - sy * sy))) : 0;
            string Q(List<float> v) { if (v.Count == 0) return "-"; v.Sort(); return $"{v[v.Count / 20]:0.000}/{v[v.Count / 4]:0.000}/{v[v.Count / 2]:0.000}/{v[3 * v.Count / 4]:0.000}/{v[19 * v.Count / 20]:0.000}"; }
            var alb = S.GetField("SnowAlbedo").GetValue(_popSnow) is Color sa ? sa : Color.clear;
            bool measured = (bool)S.GetProperty("GameSnowMeasured").GetValue(_popSnow);
            var game = (Color)S.GetProperty("GameSnow").GetValue(_popSnow);
            Info($"snow-pop look at {where}: the game's snow (the textured term 0.9 or more, the shells off) in {m} of {n} blocks ({fresh} with fresh cover); " +
                 $"its albedo (gamma; 5th, 25th, 50th, 75th, 95th percentiles) r {Q(R)}, g {Q(G)}, b {Q(B)}, luminance {Q(L)}; its smoothness {Q(Sm)}; " +
                 $"part-way (0.1 to 0.9) by the textured term as before W3 in {oldPart}. The game's snow texture as the snow maps it against the G-buffer there: " +
                 $"correlation {corr:0.00}, within 0.03 in {agree} of {m}. The game's snow measured: {(measured ? $"{game.r:0.000}, {game.g:0.000}, {game.b:0.000}" : "no")} " +
                 $"(smoothness {S.GetProperty("GameSnowSmooth").GetValue(_popSnow)}) from {S.GetProperty("GameSnowFrom").GetValue(_popSnow)}; SnowAlbedo {alb.r:0.00}, {alb.g:0.00}, {alb.b:0.00}");
        }

        /// <summary>The game's snow materials and terrain layers by name: their colour and their texture's mean (gamma), read
        /// through the GPU (the textures aren't readable).</summary>
        private void PopMaterials()
        {
            var rt = RenderTexture.GetTemporary(64, 64, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            var tex = new Texture2D(64, 64, TextureFormat.RGBA32, false, true);
            Color Mean(Texture t)
            {
                if (!t) return Color.clear;
                Graphics.Blit(t, rt);
                var was = RenderTexture.active;
                RenderTexture.active = rt; tex.ReadPixels(new Rect(0, 0, 64, 64), 0, 0, false); tex.Apply(false);
                RenderTexture.active = was;
                var px = tex.GetPixels();
                Color m = Color.clear;
                foreach (var p in px) m += p;
                return m / px.Length;
            }
            var lines = new List<string>();
            var seen = new HashSet<string>();
            foreach (var m in Resources.FindObjectsOfTypeAll<Material>())
            {
                if (!m || !m.shader || m.name.IndexOf("snow", StringComparison.OrdinalIgnoreCase) < 0 || m.shader.name.StartsWith("Hidden/GraphicsOverhaul") || lines.Count >= 24) continue;
                if (!seen.Add(m.name + "|" + m.shader.name)) continue;
                var props = new List<string>();
                var sh = m.shader;
                for (int i = 0; i < sh.GetPropertyCount(); i++)
                {
                    string pn = sh.GetPropertyName(i);
                    switch (sh.GetPropertyType(i))
                    {
                        case UnityEngine.Rendering.ShaderPropertyType.Color:
                            var c = m.GetColor(pn); props.Add($"{pn} {c.r:0.000},{c.g:0.000},{c.b:0.000}"); break;
                        case UnityEngine.Rendering.ShaderPropertyType.Texture:
                            var t = m.GetTexture(pn);
                            if (t) { var mean = Mean(t); props.Add($"{pn} '{t.name}' mean {mean.r:0.000},{mean.g:0.000},{mean.b:0.000}"); }
                            break;
                        case UnityEngine.Rendering.ShaderPropertyType.Float:
                        case UnityEngine.Rendering.ShaderPropertyType.Range:
                            if (pn.IndexOf("smooth", StringComparison.OrdinalIgnoreCase) >= 0 || pn.IndexOf("gloss", StringComparison.OrdinalIgnoreCase) >= 0 || pn.IndexOf("metal", StringComparison.OrdinalIgnoreCase) >= 0)
                                props.Add($"{pn} {m.GetFloat(pn):0.000}");
                            break;
                    }
                }
                lines.Add($"material '{m.name}' ({sh.name}): {string.Join("; ", props)}");
            }
            foreach (var l in Resources.FindObjectsOfTypeAll<TerrainLayer>())
            {
                if (!l || (l.name.IndexOf("snow", StringComparison.OrdinalIgnoreCase) < 0 && (l.diffuseTexture == null || l.diffuseTexture.name.IndexOf("snow", StringComparison.OrdinalIgnoreCase) < 0))) continue;
                var mean = Mean(l.diffuseTexture);
                lines.Add($"terrain layer '{l.name}': texture '{l.diffuseTexture?.name}' mean {mean.r:0.000},{mean.g:0.000},{mean.b:0.000}; remap max {l.diffuseRemapMax}; smoothness {l.smoothness:0.00}");
            }
            RenderTexture.ReleaseTemporary(rt);
            UnityEngine.Object.Destroy(tex);
            Info($"snow-pop the game's snow materials and layers ({lines.Count}):\n  " + string.Join("\n  ", lines));
        }

        /// <summary>The fresh snow's look on flat open ground at the village, the cover forced: (1) at a grazing angle the bumps
        /// don't shimmer (the camera creeping 1.5 cm a frame, time stopped, the glints off as they twinkle by design: the mean
        /// |second difference| of the lower half's brightness, the bumps on against off); (2) close up at half cover the edge
        /// is sharp, not a blur of the 0.25 to 0.5 m texels under it (the snow term per block: few blocks part-way).</summary>
        private IEnumerator PopLookChecks(Func<Camera> Cam)
        {
            var S = _popSnow.GetType();
            var village = IslandSpots.First(s => s.Name == "village");
            if (!AccFlatSpot(village.Stand, 30f, out var flat)) { Skip("snow-pop look: flat open ground near the village's stand", "none within 30 m"); yield break; }
            var dir = Vector3.ProjectOnPlane(village.Look - village.Eye, Vector3.up).normalized;
            float bumpWas = (float)S.GetField("BumpStrength").GetValue(_popSnow), detailWas = (float)S.GetField("DetailStrength").GetValue(_popSnow);
            float glintWas = (float)S.GetField("GlintShare").GetValue(_popSnow);
            void Look(bool bumps)
            {
                S.GetField("BumpStrength").SetValue(_popSnow, bumps ? bumpWas : 0f);
                S.GetField("DetailStrength").SetValue(_popSnow, bumps ? detailWas : 0f);
            }
            Action back = () =>
            {
                Look(true);
                S.GetField("GlintShare").SetValue(_popSnow, glintWas);
                S.GetField("ForceCover").SetValue(_popSnow, -1f);
            };
            _restore.Add(back);
            S.GetField("GlintShare").SetValue(_popSnow, 0f);
            S.GetField("ForceCover").SetValue(_popSnow, 1f);

            // (1) Grazing: 0.6 m over the ground looking 25 m ahead along it.
            var low = flat - dir * 12f + Vector3.up * 0.6f;
            var far = flat + dir * 13f + Vector3.up * 0.2f;
            var shimmer = new float[2];
            for (int k = 0; k < 2; k++)
            {
                Look(k == 1);
                yield return Pin(low, far);
                yield return Wait(1f);
                float ts = Time.timeScale;
                Time.timeScale = 0f;
                float[] p1 = null, p2 = null;
                double sum = 0; long n = 0;
                for (int i = 0; i < 16; i++)
                {
                    var off = dir * (0.015f * i);
                    yield return Pin(low + off, far + off);
                    yield return G13Grab();
                    var L = G13Lum(_g13Grab);
                    int w = _g13Grab ? _g13Grab.width : 0, h = _g13Grab ? _g13Grab.height : 0;
                    if (L != null && p1 != null && p2 != null && L.Length == p1.Length && L.Length == p2.Length)
                        for (int j = 0; j < w * (h / 2); j++) { sum += Mathf.Abs(L[j] - 2f * p1[j] + p2[j]); n++; }   // row 0 the bottom
                    p2 = p1; p1 = L;
                }
                Time.timeScale = ts;
                shimmer[k] = n > 0 ? (float)(sum / n) : -1f;
                yield return Shot(k == 0 ? "snowpop-grazing-flat" : "snowpop-grazing-bumps");
            }
            Info($"snow-pop look, grazing (the lower half's mean |second difference| creeping 1.5 cm a frame, glints off): bumps off {shimmer[0]:0.0000}, on {shimmer[1]:0.0000}");
            Check("snow-pop: at a grazing angle the snow's bumps don't shimmer (the second difference under 1.5x the flat snow's plus 0.002)",
                  shimmer[0] >= 0f && shimmer[1] >= 0f && shimmer[1] <= 1.5f * shimmer[0] + 0.002f, $"flat {shimmer[0]:0.0000}, bumps {shimmer[1]:0.0000}");

            // (2) Close up at half cover: 1.5 m over the ground looking down at it.
            Look(true);
            S.GetField("ForceCover").SetValue(_popSnow, 0.5f);
            yield return Pin(flat + Vector3.up * 1.5f - dir * 1.2f, flat + dir * 0.5f);
            yield return Wait(1f);
            // The fresh cover itself (DebugD's r; on 1.2's island the snow term is the game's snow everywhere).
            var da = S.GetField("DebugA").GetValue(_popSnow) as RenderTexture;
            var dd = S.GetField("DebugD").GetValue(_popSnow) as RenderTexture;
            int part = 0, full = 0, none = 0, all = 0;
            double levelSum = 0, openSum = 0;
            if (da && dd)
            {
                var t = new Texture2D(da.width, da.height, TextureFormat.RGBAHalf, false, true);
                var t2 = new Texture2D(dd.width, dd.height, TextureFormat.RGBAHalf, false, true);
                var was = RenderTexture.active;
                RenderTexture.active = da; t.ReadPixels(new Rect(0, 0, da.width, da.height), 0, 0, false);
                RenderTexture.active = dd; t2.ReadPixels(new Rect(0, 0, dd.width, dd.height), 0, 0, false);
                RenderTexture.active = was;
                var pa = t.GetPixels(); var pd = t2.GetPixels();
                for (int i = 0; i < pa.Length && i < pd.Length; i++)
                {
                    if (pa[i].g < 0.01f) continue;   // no level: not open ground facing up
                    all++;
                    levelSum += pa[i].g; openSum += pa[i].b;
                    float fr = pd[i].r;
                    if (fr >= 0.9f) full++; else if (fr <= 0.1f) none++; else part++;
                }
                UnityEngine.Object.Destroy(t); UnityEngine.Object.Destroy(t2);
            }
            yield return Shot("snowpop-half-cover-close");
            Info($"snow-pop look, close up at half cover: {all} blocks with a level; fresh cover 0.9 or more {full}, 0.1 or less {none}, between {part}; " +
                 $"the level {levelSum / Mathf.Max(1, all):0.00} and the openness (where snow lies) {openSum / Mathf.Max(1, all):0.00} on average");
            Check("snow-pop: close up at half cover the snow's edge is sharp (under a third of the blocks part-way, and patches of both, 5% or more each)",
                  all >= 100 && part < all / 3 && full > all / 20 && none > all / 20, $"{part} part-way, {full} snow, {none} bare of {all}");
            back();
            _restore.Remove(back);
        }

        private static Vector3 PopEye(Vector3 p, float above)
        {
            var from = new Vector3(p.x, p.y + 60f, p.z);
            float g = Physics.Raycast(from, Vector3.down, out var hit, 200f, ~0, QueryTriggerInteraction.Ignore) ? hit.point.y : p.y;
            return new Vector3(p.x, g + above, p.z);
        }

        private string PopSummary(PopRun r) =>
            $"snow-pop {r.Name}: {r.Frames} frames, {r.Matched / Mathf.Max(1, r.Frames)} blocks a frame matched on a surface that stayed the same " +
            $"(and {r.Moved / Mathf.Max(1, r.Frames)} where it changed, {r.MovedPops} pops there, {r.MovedAtShell} of them in a frame the shells were listed); the textured snow found as before W3: {r.OldPops} pops " +
            $"(worst {r.OldWorstShare:P3} at frame {r.OldWorstFrame}); shells capped in {r.CapFrames} frames" +
            $"{(r.CapFrames > 0 ? $" (the nearest cut {r.CapNearest:0.0} m)" : "")}. Now: {r.PopFrames} frames pop " +
            $"(worst {r.WorstShare:P3}{r.WorstAt}), {r.Pops} pops: level {r.ByLevel}, openness {r.ByOpen}, textured {r.ByTextured}, none of them {r.ByNone}; " +
            $"{r.LumPops} blocks whose light after the snow jumps 0.15 or more. Memory: off {r.ReadyOff} frames (flips {r.ReadyFlips}), not taken {r.AccOff} " +
            $"(flips {r.AccFlips}), no slot stepped {r.NoStep}; pops in a frame where either flipped {r.PopsAtFlip}. Field: mode changes {r.ModeChanges}, " +
            $"frames drawing fine tiles {r.TileFrames} (pops there {r.PopsAtTile}). Shells: listings done {r.ShellLists} (pops there {r.PopsAtShell}). " +
            $"Pops back to two frames before (alternating, same block): {r.Alternating}; in a tile the field is drawing: {r.InJobTile}";

        /// <summary>Drives the pinned camera along pose(t) for the seconds, reading the snow's debug blocks every frame and
        /// matching them to the last frame's by world point.</summary>
        private IEnumerator PopRecord(PopRun r, Func<Camera> Cam, float seconds, Func<float, (Vector3 Eye, Quaternion Rot)> pose)
        {
            var S = _popSnow.GetType();
            var A = _popAcc?.GetType();
            var O = _popOcc.GetType();
            var modeOf = O.GetMethod("ModeOf");
            float t0 = Time.time;
            _popCellsPrev.Clear();
            bool havePrev = false;
            bool? readyWas = null, accWas = null;
            string modeWas = null;
            int candsWas = (int)S.GetProperty("ShellCandidates").GetValue(_popSnow);
            _shellNearF = S.GetField("_shellNear", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            int shellMax = Mathf.RoundToInt(PopShellSetting("ShellMax"));
            if (_popPrevW != null) Array.Clear(_popPrevW, 0, _popPrevW.Length);
            int f = 0;
            while (Time.time - t0 < seconds)
            {
                var p = pose(Time.time - t0);
                if (_focusGo != null) _focusGo.transform.SetPositionAndRotation(p.Eye, p.Rot);
                yield return new WaitForEndOfFrame();
                var cam = Cam();
                var da = S.GetField("DebugA").GetValue(_popSnow) as RenderTexture;
                var db = S.GetField("DebugB").GetValue(_popSnow) as RenderTexture;
                if (!cam || !da || !db) { havePrev = false; continue; }
                int n = PopRead(da, db);
                if (n <= 0) { havePrev = false; continue; }
                f++;
                r.Frames++;
                bool ready = A != null && (bool)A.GetProperty("Ready").GetValue(_popAcc);
                int stepped = A != null ? (int)A.GetProperty("Stepped").GetValue(_popAcc) : -1;
                bool taken = (bool)S.GetProperty("AccOnLast").GetValue(_popSnow);
                string mode = modeOf?.Invoke(_popOcc, new object[] { cam }) as string ?? "?";
                int fineDrawn = (int)O.GetProperty("FineDrawn").GetValue(_popOcc), missing = (int)O.GetProperty("MissingFine").GetValue(_popOcc);
                int shells = (int)S.GetProperty("ShellsDrawn").GetValue(_popSnow), cands = (int)S.GetProperty("ShellCandidates").GetValue(_popSnow);
                if (!ready) r.ReadyOff++;
                if (!taken) r.AccOff++;
                if (stepped == 0) r.NoStep++;
                bool flip = (readyWas.HasValue && readyWas != ready) || (accWas.HasValue && accWas != taken);
                if (readyWas.HasValue && readyWas != ready) r.ReadyFlips++;
                if (accWas.HasValue && accWas != taken) r.AccFlips++;
                bool modeChange = modeWas != null && modeWas != mode;
                if (modeChange) r.ModeChanges++;
                if (fineDrawn > 0) r.TileFrames++;
                bool listed = cands != candsWas;
                if (listed) r.ShellLists++;
                readyWas = ready; accWas = taken; modeWas = mode; candsWas = cands;

                string jobs = PopJobs(out var jobTiles);
                // The shells' cap: renderers past ShellMax cut from the nearest-first list; the nearest cut (m) matters where
                // the shells are still deep (under 0.7 of the reach).
                if (_shellNearF.GetValue(_popSnow) is System.Collections.IList near && near.Count > shellMax && shellMax > 0)
                {
                    r.CapFrames++;
                    var cut = (ValueTuple<float, Renderer>)near[shellMax];
                    r.CapNearest = Mathf.Min(r.CapNearest, Mathf.Sqrt(cut.Item1));
                }
                int matched = 0, pops = 0, byL = 0, byO = 0, byT = 0, byN = 0, lumPops = 0, moved = 0, movedPops = 0, oldPops = 0;
                if (havePrev)
                    for (int i = 0; i < n; i++)
                    {
                        int k = PopStride * i;
                        if (_popCur[k + 4] < -1e4f) continue;   // no surface
                        int j = -1;
                        if (PopNear(i, i)) j = i;
                        else if (_popCellsPrev.TryGetValue(PopKeyAt(i), out int jj) && PopNear(i, jj)) j = jj;
                        if (j < 0) continue;
                        int q = PopStride * j;
                        float ds = Mathf.Abs(_popCur[k] - _popPrev[q]);
                        // The game's surface there changed: not the snow's doing.
                        if (Mathf.Abs(_popCurAlb[i] - _popPrevAlb[j]) >= 0.04f || Mathf.Abs(_popCur[k + 5] - _popPrev[q + 5]) >= 0.05f)
                        {
                            moved++;
                            if (ds >= 0.3f) movedPops++;
                            continue;
                        }
                        matched++;
                        float oldNow = Mathf.Max(_popCur[k + 6], _popCur[k + 7]), oldWas = Mathf.Max(_popPrev[q + 6], _popPrev[q + 7]);
                        if (Mathf.Abs(oldNow - oldWas) >= 0.3f) oldPops++;
                        if (Mathf.Abs(_popCurLum[i] - _popPrevLum[j]) >= 0.15f) lumPops++;
                        if (ds < 0.3f) continue;
                        pops++;
                        bool l = Mathf.Abs(_popCur[k + 1] - _popPrev[q + 1]) >= 0.3f, o = Mathf.Abs(_popCur[k + 2] - _popPrev[q + 2]) >= 0.3f,
                             t = Mathf.Abs(_popCur[k + 3] - _popPrev[q + 3]) >= 0.3f;
                        if (_popOldOk && i == j && Mathf.Abs(_popCur[k] - _popOld[k]) < 0.05f) r.Alternating++;
                        var wp = new Vector3(_popW[3 * i], _popW[3 * i + 1], _popW[3 * i + 2]);
                        long tile = ((long)Mathf.FloorToInt(wp.x / 32f) << 32) ^ (uint)Mathf.FloorToInt(wp.z / 32f);
                        if (jobTiles.Contains(tile)) r.InJobTile++;
                        if (r.Detailed < 24 && r.Lines.Length < 12000)
                        {
                            r.Detailed++;
                            r.Lines.Append($"    block {i % _popW0}, {i / _popW0} at ({wp.x:0.00}, {wp.y:0.00}, {wp.z:0.00}), {(wp - cam.transform.position).magnitude:0.0} m, fine tile " +
                                           $"({Mathf.FloorToInt(wp.x / 32f)}, {Mathf.FloorToInt(wp.z / 32f)}): snow {_popPrev[q]:0.00}>{_popCur[k]:0.00}, level {_popPrev[q + 1]:0.00}>{_popCur[k + 1]:0.00}, " +
                                           $"open {_popPrev[q + 2]:0.00}>{_popCur[k + 2]:0.00}, textured {_popPrev[q + 3]:0.00}>{_popCur[k + 3]:0.00}, fresh {_popPrev[q + 6]:0.00}>{_popCur[k + 6]:0.00}, " +
                                           $"albedo {_popPrevAlb[j]:0.000}>{_popCurAlb[i]:0.000}, normal y {_popPrev[q + 5]:0.00}>{_popCur[k + 5]:0.00}" +
                                           $"{(_popOldOk && i == j ? $", two frames before snow {_popOld[k]:0.00}" : "")}\n");
                        }
                        if (l) byL++;
                        if (o) byO++;
                        if (t) byT++;
                        if (!l && !o && !t) byN++;
                    }
                r.Moved += moved; r.MovedPops += movedPops; r.OldPops += oldPops;
                if (listed) r.MovedAtShell += movedPops;
                if (matched >= PopMinMatched)
                {
                    float oldShare = (float)oldPops / matched;
                    if (oldShare > r.OldWorstShare) { r.OldWorstShare = oldShare; r.OldWorstFrame = f; }
                }
                r.Matched += matched; r.Pops += pops; r.ByLevel += byL; r.ByOpen += byO; r.ByTextured += byT; r.ByNone += byN; r.LumPops += lumPops;
                float share = matched >= PopMinMatched ? (float)pops / matched : 0f;
                if (share >= 0.0005f) r.PopFrames++;
                if (pops > 0 && flip) r.PopsAtFlip += pops;
                if (pops > 0 && fineDrawn > 0) r.PopsAtTile += pops;
                if (pops > 0 && listed) r.PopsAtShell += pops;
                if (share > r.WorstShare) { r.WorstShare = share; r.WorstAt = $" at frame {f}"; }
                if ((share >= 0.0005f || flip || modeChange || listed || stepped == 0) && r.Lines.Length < 12000)
                    r.Lines.Append($"  {f}: {matched}, {pops} ({byL}/{byO}/{byT}/{byN}), lum {lumPops}, as before W3 {oldPops}; surface changed {moved} ({movedPops} pops); {(ready ? "ready" : "OFF")}/{stepped}/{(taken ? "taken" : "LEVEL")}, " +
                                   $"{mode}/{fineDrawn}/{missing}, {shells}/{(listed ? "LISTED" : "-")}; jobs {jobs}\n");
                // This frame becomes the last, the last the one before.
                if (_popOld == null || _popOld.Length != _popPrev.Length) _popOld = new float[_popPrev.Length];
                Array.Copy(_popPrev, _popOld, _popPrev.Length);
                _popOldOk = havePrev;
                (_popCur, _popPrev) = (_popPrev, _popCur);
                (_popCurAlb, _popPrevAlb) = (_popPrevAlb, _popCurAlb);
                (_popW, _popPrevW) = (_popPrevW, _popW);
                (_popCurLum, _popPrevLum) = (_popPrevLum, _popCurLum);
                (_popCellsCur, _popCellsPrev) = (_popCellsPrev, _popCellsCur);
                havePrev = true;
            }
        }

        // The shells' reach (m) or cap at the precipitation quality now (Snow.ShellReach, ShellMax).
        private float PopShellSetting(string name)
        {
            var S = _popSnow.GetType();
            if (!(S.GetField("_quality", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(_popSnow) is ConfigEntryBase qe)) return 0f;
            int q = Convert.ToInt32(qe.BoxedValue);
            switch (S.GetField(name).GetValue(_popSnow))
            {
                case float[] f: return f[Mathf.Clamp(q, 0, f.Length - 1)];
                case int[] i: return i[Mathf.Clamp(q, 0, i.Length - 1)];
                default: return 0f;
            }
        }

        private float[] _popCurLum, _popPrevLum, _popCurAlb, _popPrevAlb, _popOld, _popW, _popPrevW;
        private const int PopMinMatched = 300;   // a frame's share counts from this many matched blocks
        private System.Reflection.FieldInfo _shellNearF;

        // Whether block i now and block j last frame are the same world point (within 2 cm).
        private bool PopNear(int i, int j)
        {
            if (_popPrevW == null || j < 0 || 3 * j + 2 >= _popPrevW.Length || _popPrevW[3 * j + 1] < -1e4f) return false;
            float dx = _popW[3 * i] - _popPrevW[3 * j], dy = _popW[3 * i + 1] - _popPrevW[3 * j + 1], dz = _popW[3 * i + 2] - _popPrevW[3 * j + 2];
            return dx * dx + dy * dy + dz * dz < 0.02f * 0.02f;
        }
        private bool _popOldOk;
        private int _popW0;
        private readonly HashSet<long> _popJobTiles = new HashSet<long>();

        /// <summary>The field's jobs now (its private _job pair, by reflection): layer, tile, class, new or in place, progress.
        /// jobTiles: the fine tiles they cover (a coarse job's 256 m as its 8 x 8 fine tiles).</summary>
        private string PopJobs(out HashSet<long> jobTiles)
        {
            jobTiles = _popJobTiles;
            jobTiles.Clear();
            var jf = _popOcc.GetType().GetField("_job", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            if (!(jf?.GetValue(_popOcc) is Array jobs)) return "?";
            var sb = new StringBuilder();
            foreach (var j in jobs)
            {
                if (j == null) { sb.Append("- "); continue; }
                var J = j.GetType();
                var key = J.GetField("Key").GetValue(j);
                var K = key.GetType();
                int layer = (int)K.GetField("Layer").GetValue(key), x = (int)K.GetField("X").GetValue(key), z = (int)K.GetField("Z").GetValue(key);
                int cls = (int)J.GetField("Class").GetValue(j);
                bool isNew = (bool)J.GetField("New").GetValue(j);
                int draws = (int)J.GetField("Draws").GetValue(j), slices = (int)J.GetField("Slices").GetValue(j);
                sb.Append($"{(layer == 0 ? "fine" : "coarse")}({x},{z}) c{cls}{(isNew ? " new" : " in place")} {draws}d/{slices}s ");
                if (layer == 0) jobTiles.Add(((long)x << 32) ^ (uint)z);
                else for (int a = 0; a < 8; a++) for (int b = 0; b < 8; b++) jobTiles.Add(((long)(x * 8 + a) << 32) ^ (uint)(z * 8 + b));
            }
            return sb.ToString().TrimEnd();
        }
        private long[] _popKeys;
        private long PopKeyAt(int i) => _popKeys[i];

        /// <summary>Reads the two debug targets: per block its terms (and the world y, marking where there's no surface) into
        /// _popCur, its light into _popCurLum, its 0.1 m world cell into _popKeys and _popCellsCur. Returns the blocks.</summary>
        private Texture2D _popTexC, _popTexD;
        private int PopRead(RenderTexture da, RenderTexture db)
        {
            var dc = _popSnow.GetType().GetField("DebugC").GetValue(_popSnow) as RenderTexture;
            var dd = _popSnow.GetType().GetField("DebugD").GetValue(_popSnow) as RenderTexture;
            int w = da.width, h = da.height, n = w * h;
            if (!_popTexA || _popTexA.width != w || _popTexA.height != h)
            {
                if (_popTexA) UnityEngine.Object.Destroy(_popTexA);
                if (_popTexB) UnityEngine.Object.Destroy(_popTexB);
                if (_popTexC) UnityEngine.Object.Destroy(_popTexC);
                if (_popTexD) UnityEngine.Object.Destroy(_popTexD);
                _popTexA = new Texture2D(w, h, TextureFormat.RGBAHalf, false, true);
                _popTexB = new Texture2D(w, h, TextureFormat.RGBAFloat, false, true);
                _popTexC = new Texture2D(w, h, TextureFormat.RGBAHalf, false, true);
                _popTexD = new Texture2D(w, h, TextureFormat.RGBAHalf, false, true);
                _popCur = new float[PopStride * n]; _popPrev = new float[PopStride * n];
                _popPrevW = new float[3 * n];
                _popCurLum = new float[n]; _popPrevLum = new float[n];
                _popCurAlb = new float[n]; _popPrevAlb = new float[n];
                _popW = new float[3 * n];
                _popKeys = new long[n];
                _popCellsPrev.Clear();
                _popOldOk = false;
            }
            _popW0 = w;
            var was = RenderTexture.active;
            RenderTexture.active = da;
            _popTexA.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
            RenderTexture.active = db;
            _popTexB.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
            if (dc) { RenderTexture.active = dc; _popTexC.ReadPixels(new Rect(0, 0, w, h), 0, 0, false); }
            if (dd) { RenderTexture.active = dd; _popTexD.ReadPixels(new Rect(0, 0, w, h), 0, 0, false); }
            RenderTexture.active = was;
            var a = _popTexA.GetRawTextureData<ushort>();
            var b = _popTexB.GetRawTextureData<float>();
            var cc = _popTexC.GetRawTextureData<ushort>();
            var de = _popTexD.GetRawTextureData<ushort>();
            for (int i = 0; i < n; i++)
                _popCurAlb[i] = 0.2126f * Mathf.HalfToFloat(cc[4 * i]) + 0.7152f * Mathf.HalfToFloat(cc[4 * i + 1]) + 0.0722f * Mathf.HalfToFloat(cc[4 * i + 2]);
            _popCellsCur.Clear();
            for (int i = 0; i < n; i++)
            {
                float x = b[4 * i], y = b[4 * i + 1], z = b[4 * i + 2];
                _popW[3 * i] = x; _popW[3 * i + 1] = y; _popW[3 * i + 2] = z;
                int k = PopStride * i;
                for (int c = 0; c < 4; c++) _popCur[k + c] = Mathf.HalfToFloat(a[4 * i + c]);
                _popCur[k + 4] = y;
                _popCur[k + 5] = Mathf.HalfToFloat(cc[4 * i + 3]);
                for (int c = 0; c < 4; c++) _popCur[k + 6 + c] = Mathf.HalfToFloat(de[4 * i + c]);
                _popCurLum[i] = b[4 * i + 3];
                if (y < -1e4f) { _popKeys[i] = long.MinValue; continue; }
                long key = ((long)(Mathf.FloorToInt(x * 10f) & 0x1FFFFF) << 42) | ((long)(Mathf.FloorToInt(y * 10f) & 0x1FFFFF) << 21) | (long)(Mathf.FloorToInt(z * 10f) & 0x1FFFFF);
                _popKeys[i] = key;
                _popCellsCur[key] = i;
            }
            return n;
        }
    }
}
