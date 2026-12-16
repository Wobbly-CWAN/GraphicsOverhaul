// Graphics Overhaul self-test, mode gi-ssgi: the screen-space GI (Ssgi.cs, Shaders/Ssgi.compute and Ssgi.shader), under the
// physical linear lighting it needs. Three views: the village from 9 m up at noon (sunlit walls over shaded streets and
// yards), the street at noon, and the street at night by its lamps. In each, the setting Off (twice, for the frame's own
// noise) against Low, Medium, High and Ultra, the world held still: whether it runs, how much of the picture changes, the
// mean change on the shaded pixels next to lit ones (the off picture's darkest 40% within 10 pixels of its brightest 15%),
// that the picture doesn't darken on the whole, and the GI term read back (no NaN or infinity, its mean and peak). Pictures of
// every level, and the frame time Off against each level on the first view (vsync off). Runs at 1280x720 like the light-*
// modes. Medium also runs with the AO's reach (MediumShort, the old behaviour): the GI's own longer reach must light the
// shaded pixels next to lit ones more. Past the AO's reach the bounce replaces the ambient's sky (Ssgi.compute), so a dark
// wall in front of a bright sky can darken a pixel; the picture's mean mustn't drop by more than 0.01.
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
        private static readonly string[] SsgiLevels = { "Off", "Low", "Medium", "High", "Ultra" };

        private IEnumerator GiSsgi()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            _ao1c = ModField("_ao");
            var gi = ModField("_ssgi");
            var lightOn = ModConfig("Lighting", "Enabled");
            var aoQ = ModConfig("Lighting", "AmbientOcclusion");
            var giQ = ModConfig("Lighting", "ScreenSpaceGI");
            var fLinear = _light1d?.GetType().GetField("Linear");
            var fRadius = gi?.GetType().GetField("Radius");
            var fPhys = _light1d?.GetType().GetField("Physical");
            bool loaded = _skyMode != null && clouds != null && _light1d != null && _ao1c != null && gi != null && lightOn != null && aoQ != null
                          && giQ != null && fLinear != null && fPhys != null && fRadius != null && gi.GetType().GetMethod("RunningOn") != null;
            Check("gi-ssgi: the mod is loaded with its lighting, AO and screen-space GI", loaded);
            if (!loaded) yield break;

            bool linWas = (bool)fLinear.GetValue(_light1d), physWas = (bool)fPhys.GetValue(_light1d);
            float radiusWas = (float)fRadius.GetValue(gi);
            string modeWas = _skyMode.GetSerializedValue(), lightWas = lightOn.GetSerializedValue(), aoWas = aoQ.GetSerializedValue(), giWas = giQ.GetSerializedValue();
            int vs0 = QualitySettings.vSyncCount, fps0 = Application.targetFrameRate;
            float ts0 = Time.timeScale;
            _restore.Add(() =>
            {
                Time.timeScale = ts0;
                QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0;
                fRadius.SetValue(gi, radiusWas);
                giQ.SetSerializedValue(giWas);
                LightSet("Physical", physWas); LightSet("Linear", linWas);
                aoQ.SetSerializedValue(aoWas); lightOn.SetSerializedValue(lightWas); _skyMode.SetSerializedValue(modeWas);
                Force(clouds, null);
            });
            yield return SetMode("Overhaul");
            lightOn.SetSerializedValue("true");
            aoQ.SetSerializedValue("Medium");
            giQ.SetSerializedValue("Off");
            yield return ClearWeather();
            Force(clouds, G1Clear);   // no clouds: the sun steady, no cloud shadows crossing between pictures
            LightSet("Linear", true); LightSet("Physical", true);

            Camera Cam() => ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            bool Running(Camera c) => c && (bool)gi.GetType().GetMethod("RunningOn").Invoke(gi, new object[] { c });
            // LinearRan: a coroutine runs the frame after the render, where LinearOn (this frame) is never true.
            bool LinearOn(Camera c) => c && (bool)_light1d.GetType().GetMethod("LinearRan").Invoke(_light1d, new object[] { c });

            var views = new[]
            {
                (Name: "village-noon", Spot: Over("village-close", new Vector3(293, 31, 10), 9f, new Vector3(240, 26, -40)), Time: 90f, Night: false),
                (Name: "street-noon", Spot: IslandSpots[1], Time: 90f, Night: false),
                (Name: "street-night", Spot: IslandSpots[1], Time: 250f, Night: true),
            };
            var times = new Dictionary<string, float>();
            int ranOk = 0, ranWant = 0, badTotal = 0, reads = 0;
            foreach (var v in views)
            {
                Time.timeScale = ts0;   // moving needs physics
                giQ.SetSerializedValue("Off");
                yield return MoveTo(v.Spot.Stand);
                yield return Pin(v.Spot.Eye, v.Spot.Look);
                yield return SetTimeAndWait(v.Time);
                yield return Wait(4f);
                Time.timeScale = 0f;    // cars and people stand still: the pictures differ only by the bounce
                var cam = Cam();
                if (!LinearOn(cam))
                    Info($"gi-ssgi {v.Name}: the linear lighting isn't on this camera: {_light1d.GetType().GetMethod("LinearWhy")?.Invoke(_light1d, new object[] { cam })}");
                var lums = new Dictionary<string, float[]>();
                int texW = 0, texH = 0;
                foreach (var level in SsgiLevels.Concat(new[] { "MediumShort", "Off2" }))
                {
                    fRadius.SetValue(gi, level == "MediumShort" ? -1f : radiusWas);   // below 0: the AO's reach
                    giQ.SetSerializedValue(level == "Off2" ? "Off" : level == "MediumShort" ? "Medium" : level);
                    yield return Frames(48);   // the history's 16 frames three times over
                    if (level != "Off" && level != "Off2")
                    {
                        ranWant++;
                        bool run = Running(cam);
                        if (run) ranOk++;
                        else Info($"gi-ssgi {v.Name} {level}: not running");
                        (int Bad, float Mean, float Max, int N) st = (-1, 0f, 0f, 0);
                        yield return ReadSsgi(gi, cam, r => st = r);
                        if (st.Bad >= 0) { reads++; badTotal += st.Bad; }
                        Info($"gi-ssgi {v.Name} {level}: the term over {st.N} texels: {st.Bad} not finite, mean luminance {st.Mean:0.0000}, peak {st.Max:0.000}");
                    }
                    yield return G13Grab();
                    fRadius.SetValue(gi, radiusWas);
                    lums[level] = G13Lum(_g13Grab);
                    if (_g13Grab) { texW = _g13Grab.width; texH = _g13Grab.height; }
                    if (level != "Off2") yield return Shot($"ssgi-{v.Name}-{level.ToLowerInvariant()}");
                }

                // The shaded pixels next to lit ones, from the off picture.
                var off = lums["Off"];
                if (off == null || texW == 0) { Check($"gi-ssgi {v.Name}: the pictures read back", false); continue; }
                var mask = ShadedNearLit(off, texW, texH, 0.40f, 0.85f, 10);
                (float Share, float Shaded, float Mean, float Darker) Diff(float[] on)
                {
                    if (on == null || on.Length != off.Length) return (float.NaN, float.NaN, float.NaN, float.NaN);
                    int changed = 0, darker = 0; double all = 0, shaded = 0; int ns = 0;
                    for (int i = 0; i < off.Length; i++)
                    {
                        float d = on[i] - off[i];
                        if (Mathf.Abs(d) > 2f / 255f) changed++;
                        if (d < -2f / 255f) darker++;
                        all += d;
                        if (mask[i]) { shaded += d; ns++; }
                    }
                    return (changed / (float)off.Length, ns > 0 ? (float)(shaded / ns) : float.NaN, (float)(all / off.Length), darker / (float)off.Length);
                }
                var base0 = Diff(lums["Off2"]);
                var res = SsgiLevels.Skip(1).Concat(new[] { "MediumShort" }).ToDictionary(l => l, l => Diff(lums[l]));
                Info($"gi-ssgi {v.Name}: {mask.Count(m => m)} shaded pixels next to lit ones; Off again: {base0.Share:P1} changed, shaded {base0.Shaded:+0.0000;-0.0000}; " +
                     string.Join("; ", res.Select(kv => $"{kv.Key}: {kv.Value.Share:P1} changed ({kv.Value.Darker:P1} darker), shaded {kv.Value.Shaded:+0.0000;-0.0000}, all {kv.Value.Mean:+0.0000;-0.0000}")));
                var med = res["Medium"];
                Check($"gi-ssgi {v.Name}: Medium changes the picture (over 3% of pixels more than Off against itself)", med.Share > base0.Share + 0.03f,
                    $"{base0.Share:P1} to {med.Share:P1}");
                // The mechanism, not the strength: more light past the noise (twice Off against itself, and +0.001). How strong the
                // bounce looks is the tuning pass's (the owner: mechanics first); ssgi-a's street at noon gave +0.0029, the
                // village +0.0106, both against +0.0000 noise.
                float want = Mathf.Max(0.001f, 2f * Mathf.Abs(base0.Shaded));
                Check($"gi-ssgi {v.Name}: Medium brightens the shaded pixels next to lit ones (past twice the noise, +0.001 at least)", med.Shaded > want,
                    $"{med.Shaded:+0.0000;-0.0000} against {want:0.0000}");
                Check($"gi-ssgi {v.Name}: no level darkens the picture on the whole (mean change over -0.01)", res.Values.All(r => r.Mean > -0.01f),
                    string.Join(", ", res.Select(kv => $"{kv.Key} {kv.Value.Mean:+0.0000;-0.0000} ({kv.Value.Darker:P1} of pixels darker)")));
                if (!v.Night)
                {
                    var shortR = res["MediumShort"];
                    Check($"gi-ssgi {v.Name}: the GI's own reach lights the shaded pixels next to lit ones more than the AO's reach (by twice the noise)",
                        med.Shaded - shortR.Shaded > want, $"{shortR.Shaded:+0.0000;-0.0000} to {med.Shaded:+0.0000;-0.0000}");
                }

                if (v.Name == "village-noon")
                {
                    QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1;
                    foreach (var level in SsgiLevels)
                    {
                        giQ.SetSerializedValue(level);
                        yield return G13Frame($"ssgi {level}", ms => times[level] = ms);
                    }
                    QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0;
                    giQ.SetSerializedValue("Off");
                    Info($"gi-ssgi frame time ({v.Name}): {string.Join(", ", times.Select(kv => $"{kv.Key} {kv.Value:0.00} ms ({kv.Value - times["Off"]:+0.00;-0.00})"))}");
                }
            }
            Time.timeScale = ts0;
            giQ.SetSerializedValue("Off");
            Check("gi-ssgi: it runs at every level in every view", ranOk == ranWant, $"{ranOk} of {ranWant}");
            Check("gi-ssgi: the term reads back with no NaN or infinity", reads > 0 && badTotal == 0, $"{reads} reads, {badTotal} not finite");
            if (times.TryGetValue("Off", out var tOff) && times.TryGetValue("Medium", out var tMed))
                Check("gi-ssgi: Medium adds under 3 ms to the frame at 1280x720", tMed - tOff < 3f, $"{tMed - tOff:+0.00;-0.00} ms");
            if (_g13Grab) UnityEngine.Object.Destroy(_g13Grab);
            Unpin();
        }

        /// <summary>The camera's GI term read back (RGBA half at the working size): values not finite, mean luminance, peak.</summary>
        private IEnumerator ReadSsgi(object gi, Camera cam, Action<(int Bad, float Mean, float Max, int N)> done)
        {
            var rt = cam ? gi.GetType().GetMethod("ResultOf").Invoke(gi, new object[] { cam }) as RenderTexture : null;
            if (!rt || !rt.IsCreated()) { done((-1, 0f, 0f, 0)); yield break; }
            var req = AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBAFloat);
            while (!req.done) yield return null;
            if (req.hasError) { done((-1, 0f, 0f, 0)); yield break; }
            var data = req.GetData<Color>();
            int bad = 0;
            double sum = 0;
            float max = 0f;
            for (int i = 0; i < data.Length; i++)
            {
                var c = data[i];
                if (!Finite(c.r) || !Finite(c.g) || !Finite(c.b)) { bad++; continue; }
                float l = 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;
                sum += l;
                if (l > max) max = l;
            }
            done((bad, data.Length > 0 ? (float)(sum / data.Length) : 0f, max, data.Length));
        }

        private static bool Finite(float x) => !float.IsNaN(x) && !float.IsInfinity(x);

        /// <summary>Pixels below the picture's dark quantile with one above its bright quantile within r pixels (a square).</summary>
        private static bool[] ShadedNearLit(float[] lum, int w, int h, float darkQ, float brightQ, int r)
        {
            var sorted = (float[])lum.Clone();
            Array.Sort(sorted);
            float dark = sorted[(int)(darkQ * (sorted.Length - 1))], bright = sorted[(int)(brightQ * (sorted.Length - 1))];
            // A separable max filter over the bright mask: rows, then columns.
            var rowMax = new bool[lum.Length];
            for (int y = 0; y < h; y++)
            {
                int last = -100000;
                for (int x = 0; x < w; x++) { if (lum[y * w + x] >= bright) last = x; rowMax[y * w + x] = x - last <= r; }
                last = 100000;
                for (int x = w - 1; x >= 0; x--) { if (lum[y * w + x] >= bright) last = x; if (last - x <= r) rowMax[y * w + x] = true; }
            }
            var near = new bool[lum.Length];
            for (int x = 0; x < w; x++)
            {
                int last = -100000;
                for (int y = 0; y < h; y++) { if (rowMax[y * w + x]) last = y; near[y * w + x] = y - last <= r; }
                last = 100000;
                for (int y = h - 1; y >= 0; y--) { if (rowMax[y * w + x]) last = y; if (last - y <= r) near[y * w + x] = true; }
            }
            var mask = new bool[lum.Length];
            for (int i = 0; i < lum.Length; i++) mask[i] = near[i] && lum[i] < dark;
            return mask;
        }
    }
}
