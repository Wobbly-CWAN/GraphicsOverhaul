// Graphics Overhaul self-test, mode snow-pop: why fresh snow pops (the owner, 2026-12-16: "the snow effect on the ground is in a
// rough state. It pops in and out all the time"; weather-design.md "Paused: fresh snow"). A measurement first, then checks.
// Fresh snow on, at noon, on 1.2's snowy island (1.1: its default kind set to snow and the field's tiles drawn again), a camera
// standing, turning, walking and driving, in clear weather (snow lying) and in the storm (falling). Every frame the snow pass
// writes, per block of 8 x 8 pixels, the cover's terms (the snow, the level, the openness, the textured snow) and the world
// point there (Snow.shader passes 9 and 10); each block is matched to last frame's block at the same world point (0.1 m cells,
// so a moving camera is matched too), and a jump of 0.3 or more in the snow is a pop, put down to the term that jumped with
// it. Beside it, per frame: the ground's memory (ready, slots stepped, whether the snow took it), the field (the camera's
// mode, fine tiles drawn and missing), the shells (drawn, listed). Then the same drive with a term left out (Snow.Switch).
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
        private float[] _popCur, _popPrev;           // per block: snow, level, open, textured, lum
        private Dictionary<long, int> _popCellsCur = new Dictionary<long, int>(), _popCellsPrev = new Dictionary<long, int>();

        private sealed class PopRun
        {
            public string Name;
            public int Frames, Matched, PopFrames, Pops, ByLevel, ByOpen, ByTextured, ByNone, LumPops;
            public int ReadyOff, AccOff, NoStep, ModeChanges, AccFlips, ReadyFlips, PopsAtFlip, TileFrames, PopsAtTile, ShellLists, PopsAtShell;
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
            PopLook("the village");
            PopMaterials();
            yield return Case("clear, turning 30 deg/s", 6f, 0f, 30f, 1.7f, Vector4.zero);
            yield return Case("clear, walking 5 m/s", 6f, 5f, 0f, 1.7f, Vector4.zero);
            yield return Case("clear, driving 20 m/s", 6f, 20f, 0f, 4f, Vector4.zero);
            yield return Case("clear, driving, without the memory", 6f, 20f, 0f, 4f, new Vector4(0f, 0f, 0f, 1f));
            yield return Case("clear, driving, openness 1", 6f, 20f, 0f, 4f, new Vector4(0f, 1f, 0f, 0f));
            yield return Case("clear, driving, without the textured snow", 6f, 20f, 0f, 4f, new Vector4(1f, 0f, 0f, 0f));
            ws.ServerSetWeatherByIndex(storm, true);
            Force(clouds, null);
            clouds.GetType().GetMethod("Snap")?.Invoke(clouds, null);
            yield return Wait(10f);
            yield return Case("storm, standing", 4f, 0f, 0f, 1.7f, Vector4.zero);
            yield return Case("storm, driving 20 m/s", 6f, 20f, 0f, 4f, Vector4.zero);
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
            PopLook("the snow mountain");
            yield return Shot("snowpop-mountain");
            S.GetField("DebugCam").SetValue(_popSnow, null);

            // The checks: a standing camera shows no pop at all; moving, no frame pops more than 0.5% of what it sees.
            foreach (var r in runs.Where(r => r.Name.EndsWith("standing")))
                Check($"snow-pop: {r.Name}: nothing pops (under 0.05% of the matched blocks a frame, at worst)", r.Matched > 0 && r.WorstShare < 0.0005f,
                      $"worst {r.WorstShare:P3}{r.WorstAt}; {r.PopFrames} of {r.Frames} frames pop");
            foreach (var r in runs.Where(r => !r.Name.EndsWith("standing") && !r.Name.Contains("without") && !r.Name.Contains("openness")))
                Check($"snow-pop: {r.Name}: no frame pops 0.5% of what it sees", r.Matched > 0 && r.WorstShare < 0.005f,
                      $"worst {r.WorstShare:P3}{r.WorstAt}; {r.PopFrames} of {r.Frames} frames pop");
        }

        /// <summary>The game's own snow as the G-buffer has it (where the pass finds snow in the textures and adds none: the
        /// textured term 0.9 or more, the level under 0.05), against the fresh snow's albedo: the quartiles of each channel
        /// and of the luminance (gamma).</summary>
        private void PopLook(string where)
        {
            var S = _popSnow.GetType();
            var da = S.GetField("DebugA").GetValue(_popSnow) as RenderTexture;
            var dc = S.GetField("DebugC").GetValue(_popSnow) as RenderTexture;
            if (!da || !dc) { Info($"snow-pop look at {where}: no debug targets"); return; }
            int w = da.width, h = da.height, n = w * h;
            var ta = new Texture2D(w, h, TextureFormat.RGBAHalf, false, true);
            var tc = new Texture2D(w, h, TextureFormat.RGBAHalf, false, true);
            var was = RenderTexture.active;
            RenderTexture.active = da; ta.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
            RenderTexture.active = dc; tc.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
            RenderTexture.active = was;
            var a = ta.GetPixels(); var c = tc.GetPixels();
            UnityEngine.Object.Destroy(ta); UnityEngine.Object.Destroy(tc);
            var R = new List<float>(); var G = new List<float>(); var B = new List<float>(); var L = new List<float>(); var O = new List<float>();
            int fresh = 0;
            for (int i = 0; i < n; i++)
            {
                if (a[i].g >= 0.05f && a[i].r > 0.5f) fresh++;
                if (a[i].a < 0.9f || a[i].g >= 0.05f) continue;
                R.Add(c[i].r); G.Add(c[i].g); B.Add(c[i].b); O.Add(c[i].a);
                L.Add(0.2126f * c[i].r + 0.7152f * c[i].g + 0.0722f * c[i].b);
            }
            string Q(List<float> v) { if (v.Count == 0) return "-"; v.Sort(); return $"{v[v.Count / 4]:0.000}/{v[v.Count / 2]:0.000}/{v[3 * v.Count / 4]:0.000}"; }
            var alb = S.GetField("SnowAlbedo").GetValue(_popSnow) is Color sa ? sa : Color.clear;
            Info($"snow-pop look at {where}: the game's snow in {R.Count} of {n} blocks ({fresh} with fresh cover); its albedo (gamma, quartiles) " +
                 $"r {Q(R)}, g {Q(G)}, b {Q(B)}, luminance {Q(L)}; 1 - specular {Q(O)}; the fresh snow's {alb.r:0.00}, {alb.g:0.00}, {alb.b:0.00} " +
                 $"(luminance {0.2126f * alb.r + 0.7152f * alb.g + 0.0722f * alb.b:0.000})");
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
            foreach (var m in Resources.FindObjectsOfTypeAll<Material>())
            {
                if (!m || m.name.IndexOf("snow", StringComparison.OrdinalIgnoreCase) < 0 || lines.Count >= 24) continue;
                var col = m.HasProperty("_Color") ? m.GetColor("_Color") : Color.white;
                var main = m.HasProperty("_MainTex") ? m.GetTexture("_MainTex") : null;
                var mean = Mean(main);
                lines.Add($"material '{m.name}' ({m.shader?.name}): colour {col.r:0.00},{col.g:0.00},{col.b:0.00}; texture '{main?.name}' mean {mean.r:0.000},{mean.g:0.000},{mean.b:0.000}; " +
                          $"x colour {mean.r * col.r:0.000},{mean.g * col.g:0.000},{mean.b * col.b:0.000}");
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

        private static Vector3 PopEye(Vector3 p, float above)
        {
            var from = new Vector3(p.x, p.y + 60f, p.z);
            float g = Physics.Raycast(from, Vector3.down, out var hit, 200f, ~0, QueryTriggerInteraction.Ignore) ? hit.point.y : p.y;
            return new Vector3(p.x, g + above, p.z);
        }

        private string PopSummary(PopRun r) =>
            $"snow-pop {r.Name}: {r.Frames} frames, {r.Matched / Mathf.Max(1, r.Frames)} blocks matched a frame; {r.PopFrames} frames pop " +
            $"(worst {r.WorstShare:P3}{r.WorstAt}), {r.Pops} pops: level {r.ByLevel}, openness {r.ByOpen}, textured {r.ByTextured}, none of them {r.ByNone}; " +
            $"{r.LumPops} blocks whose light after the snow jumps 0.15 or more. Memory: off {r.ReadyOff} frames (flips {r.ReadyFlips}), not taken {r.AccOff} " +
            $"(flips {r.AccFlips}), no slot stepped {r.NoStep}; pops in a frame where either flipped {r.PopsAtFlip}. Field: mode changes {r.ModeChanges}, " +
            $"frames drawing fine tiles {r.TileFrames} (pops there {r.PopsAtTile}). Shells: listings done {r.ShellLists} (pops there {r.PopsAtShell})";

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

                int matched = 0, pops = 0, byL = 0, byO = 0, byT = 0, byN = 0, lumPops = 0;
                if (havePrev)
                    for (int i = 0; i < n; i++)
                    {
                        int k = 5 * i;
                        if (_popCur[k + 4] < -1e4f) continue;   // no surface (the y, kept in the lum slot below)
                        if (!_popCellsPrev.TryGetValue(PopKeyAt(i), out int j)) continue;
                        int q = 5 * j;
                        matched++;
                        float ds = Mathf.Abs(_popCur[k] - _popPrev[q]);
                        if (Mathf.Abs(_popCurLum[i] - _popPrevLum[j]) >= 0.15f) lumPops++;
                        if (ds < 0.3f) continue;
                        pops++;
                        bool l = Mathf.Abs(_popCur[k + 1] - _popPrev[q + 1]) >= 0.3f, o = Mathf.Abs(_popCur[k + 2] - _popPrev[q + 2]) >= 0.3f,
                             t = Mathf.Abs(_popCur[k + 3] - _popPrev[q + 3]) >= 0.3f;
                        if (l) byL++;
                        if (o) byO++;
                        if (t) byT++;
                        if (!l && !o && !t) byN++;
                    }
                r.Matched += matched; r.Pops += pops; r.ByLevel += byL; r.ByOpen += byO; r.ByTextured += byT; r.ByNone += byN; r.LumPops += lumPops;
                float share = matched > 0 ? (float)pops / matched : 0f;
                if (share >= 0.0005f) r.PopFrames++;
                if (pops > 0 && flip) r.PopsAtFlip += pops;
                if (pops > 0 && fineDrawn > 0) r.PopsAtTile += pops;
                if (pops > 0 && listed) r.PopsAtShell += pops;
                if (share > r.WorstShare) { r.WorstShare = share; r.WorstAt = $" at frame {f}"; }
                if ((share >= 0.0005f || flip || modeChange || listed || stepped == 0) && r.Lines.Length < 12000)
                    r.Lines.Append($"  {f}: {matched}, {pops} ({byL}/{byO}/{byT}/{byN}), lum {lumPops}; {(ready ? "ready" : "OFF")}/{stepped}/{(taken ? "taken" : "LEVEL")}, " +
                                   $"{mode}/{fineDrawn}/{missing}, {shells}/{(listed ? "LISTED" : "-")}\n");
                // This frame becomes the last.
                (_popCur, _popPrev) = (_popPrev, _popCur);
                (_popCurLum, _popPrevLum) = (_popPrevLum, _popCurLum);
                (_popCellsCur, _popCellsPrev) = (_popCellsPrev, _popCellsCur);
                havePrev = true;
            }
        }

        private float[] _popCurLum, _popPrevLum;
        private long[] _popKeys;
        private long PopKeyAt(int i) => _popKeys[i];

        /// <summary>Reads the two debug targets: per block its terms (and the world y, marking where there's no surface) into
        /// _popCur, its light into _popCurLum, its 0.1 m world cell into _popKeys and _popCellsCur. Returns the blocks.</summary>
        private int PopRead(RenderTexture da, RenderTexture db)
        {
            int w = da.width, h = da.height, n = w * h;
            if (!_popTexA || _popTexA.width != w || _popTexA.height != h)
            {
                if (_popTexA) UnityEngine.Object.Destroy(_popTexA);
                if (_popTexB) UnityEngine.Object.Destroy(_popTexB);
                _popTexA = new Texture2D(w, h, TextureFormat.RGBAHalf, false, true);
                _popTexB = new Texture2D(w, h, TextureFormat.RGBAFloat, false, true);
                _popCur = new float[5 * n]; _popPrev = new float[5 * n];
                _popCurLum = new float[n]; _popPrevLum = new float[n];
                _popKeys = new long[n];
                _popCellsPrev.Clear();
            }
            var was = RenderTexture.active;
            RenderTexture.active = da;
            _popTexA.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
            RenderTexture.active = db;
            _popTexB.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
            RenderTexture.active = was;
            var a = _popTexA.GetRawTextureData<ushort>();
            var b = _popTexB.GetRawTextureData<float>();
            _popCellsCur.Clear();
            for (int i = 0; i < n; i++)
            {
                float x = b[4 * i], y = b[4 * i + 1], z = b[4 * i + 2];
                int k = 5 * i;
                for (int c = 0; c < 4; c++) _popCur[k + c] = Mathf.HalfToFloat(a[4 * i + c]);
                _popCur[k + 4] = y;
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
