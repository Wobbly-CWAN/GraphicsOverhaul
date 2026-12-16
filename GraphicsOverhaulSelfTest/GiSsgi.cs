// Graphics Overhaul self-test, mode gi-ssgi: the screen-space GI (Ssgi.cs, Shaders/Ssgi.compute and Ssgi.shader), under the
// physical linear lighting it needs. Three views: the village from 9 m up at noon (sunlit walls over shaded streets and
// yards), the street at noon, and the street at night by its lamps. In each, the setting Off (twice, for the frame's own
// noise) against Low, Medium, High and Ultra, the world held still: whether it runs, how much of the picture changes, the
// mean change on the shaded pixels next to lit ones (the off picture's darkest 40% within 10 pixels of its brightest 15%),
// that the picture doesn't darken on the whole, and the GI term read back (no NaN or infinity, its mean and peak). Pictures of
// every level, and the frame time Off against each level on the first view (vsync off). Runs at 1280x720 like the light-*
// modes. Each level is compared with an Off picture taken just before it, with snow, wet ground and the meter's say off, so
// the scene can't drift between them. Medium also runs at the AO's reach (the old behaviour), and split into what it adds and
// what sky it takes out (Ssgi.cs Debug). Past the AO's reach the bounce replaces the ambient's sky, so the net can darken: the
// checks are on the mechanism (more reach adds more; at the AO's reach nothing is taken out; at its own reach the far walls'
// sky is), and the net only mustn't darken the picture's mean by more than 0.01. The strength is the tuning pass's. The pass's
// GPU time per level is logged at the camera's real size.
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
        private static float DarkerShare(float[] on, float[] off)
        {
            if (on == null || off == null || on.Length != off.Length || off.Length == 0) return 0f;
            int n = 0;
            for (int i = 0; i < off.Length; i++) if (on[i] - off[i] < -2f / 255f) n++;
            return n / (float)off.Length;
        }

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
            var fDebug = gi?.GetType().GetField("Debug");
            var meter = ModField("_meter");
            var fSay = meter?.GetType().GetField("Say");
            var snowOn = ModConfig("Weather", "FreshSnow"); var wetOn = ModConfig("Weather", "Wetness");
            var fPhys = _light1d?.GetType().GetField("Physical");
            bool loaded = _skyMode != null && clouds != null && _light1d != null && _ao1c != null && gi != null && lightOn != null && aoQ != null
                          && giQ != null && fLinear != null && fPhys != null && fRadius != null && fDebug != null && fSay != null && snowOn != null && wetOn != null && gi.GetType().GetMethod("RunningOn") != null;
            Check("gi-ssgi: the mod is loaded with its lighting, AO and screen-space GI", loaded);
            if (!loaded) yield break;

            bool linWas = (bool)fLinear.GetValue(_light1d), physWas = (bool)fPhys.GetValue(_light1d);
            float radiusWas = (float)fRadius.GetValue(gi);
            bool sayWas = (bool)fSay.GetValue(meter);
            string snowWas = snowOn.GetSerializedValue(), wetWas = wetOn.GetSerializedValue();
            string modeWas = _skyMode.GetSerializedValue(), lightWas = lightOn.GetSerializedValue(), aoWas = aoQ.GetSerializedValue(), giWas = giQ.GetSerializedValue();
            int vs0 = QualitySettings.vSyncCount, fps0 = Application.targetFrameRate;
            float ts0 = Time.timeScale;
            _restore.Add(() =>
            {
                Time.timeScale = ts0;
                QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0;
                fRadius.SetValue(gi, radiusWas); fDebug.SetValue(gi, 0);
                fSay.SetValue(meter, sayWas);
                snowOn.SetSerializedValue(snowWas); wetOn.SetSerializedValue(wetWas);
                giQ.SetSerializedValue(giWas);
                LightSet("Physical", physWas); LightSet("Linear", linWas);
                aoQ.SetSerializedValue(aoWas); lightOn.SetSerializedValue(lightWas); _skyMode.SetSerializedValue(modeWas);
                Force(clouds, null);
            });
            yield return SetMode("Overhaul");
            lightOn.SetSerializedValue("true");
            aoQ.SetSerializedValue("Medium");
            giQ.SetSerializedValue("Off");
            // Held still between pictures: no snow or wet ground building up, and the exposure on the time of day's curve
            // alone (ssgi-c: snow settling on a pavement moved the exposure, and the picture, between the levels).
            snowOn.SetSerializedValue("false"); wetOn.SetSerializedValue("false");
            fSay.SetValue(meter, false);
            yield return ClearWeather();
            Force(clouds, G1Clear);   // no clouds: the sun steady, no cloud shadows crossing between pictures
            LightSet("Linear", true); LightSet("Physical", true);

            Camera Cam() => ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            bool Running(Camera c) => c && (bool)gi.GetType().GetMethod("RunningOn").Invoke(gi, new object[] { c });
            // LinearRan: a coroutine runs the frame after the render, where LinearOn (this frame) is never true.
            bool LinearOn(Camera c) => c && (bool)_light1d.GetType().GetMethod("LinearRan").Invoke(_light1d, new object[] { c });

            var views = new List<(string Name, Spot Spot, float Time, bool Night)>
            {
                (Name: "village-noon", Spot: Over("village-close", new Vector3(293, 31, 10), 9f, new Vector3(240, 26, -40)), Time: 90f, Night: false),
                (Name: "street-noon", Spot: IslandSpots[1], Time: 90f, Night: false),
                (Name: "street-night", Spot: IslandSpots[1], Time: 250f, Night: true),
            };
            // A room in the morning (G6: the owner, "maybe an interior scene would work better to demonstrate it"): the house the
            // interior test finds, looking across it, lit through its windows by the probes and the low sun.
            {
                bool hFound = false; Vector3 hAt = Vector3.zero, hLook = Vector3.zero;
                yield return IlFindHouse(IslandSpots[0], "gi-ssgi", (f, h, l, d, n) => { hFound = f; hAt = h; hLook = l; });
                if (hFound) views.Add((Name: "house-morning", Spot: new Spot("house", hAt, hAt, hLook, true), Time: 65f, Night: false));
                else Info("gi-ssgi: no house found for the interior view");
            }
            // Each level against its own Off: the net bounce at each quality; Medium at the AO's reach (the old behaviour); and
            // Medium split into what it adds and what sky it takes out (Debug 1 and 2), at both reaches.
            var specs = new[]
            {
                (Name: "Low", Quality: "Low", Short: false, Debug: 0), (Name: "Medium", Quality: "Medium", Short: false, Debug: 0),
                (Name: "High", Quality: "High", Short: false, Debug: 0), (Name: "Ultra", Quality: "Ultra", Short: false, Debug: 0),
                (Name: "MediumShort", Quality: "Medium", Short: true, Debug: 0),
                (Name: "MediumAdd", Quality: "Medium", Short: false, Debug: 1), (Name: "MediumShortAdd", Quality: "Medium", Short: true, Debug: 1),
                (Name: "MediumSub", Quality: "Medium", Short: false, Debug: 2), (Name: "MediumShortSub", Quality: "Medium", Short: true, Debug: 2),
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
                var offs = new Dictionary<string, float[]>();   // each level's own Off, grabbed just before it (the scene can drift)
                int texW = 0, texH = 0;
                IEnumerator GrabOff(string key)
                {
                    giQ.SetSerializedValue("Off"); fRadius.SetValue(gi, radiusWas); fDebug.SetValue(gi, 0);
                    yield return Frames(8);
                    yield return G13Grab();
                    offs[key] = G13Lum(_g13Grab);
                    if (_g13Grab) { texW = _g13Grab.width; texH = _g13Grab.height; }
                }
                yield return GrabOff("Off");
                yield return Shot($"ssgi-{v.Name}-off");
                yield return GrabOff("Off2");
                foreach (var lv in specs)
                {
                    yield return GrabOff(lv.Name);
                    fRadius.SetValue(gi, lv.Short ? -1f : radiusWas);   // below 0: the AO's reach
                    fDebug.SetValue(gi, lv.Debug);
                    giQ.SetSerializedValue(lv.Quality);
                    yield return Frames(48);   // the history's 16 frames three times over
                    if (lv.Debug == 0)
                    {
                        ranWant++;
                        bool run = Running(cam);
                        if (run) ranOk++;
                        else Info($"gi-ssgi {v.Name} {lv.Name}: not running");
                        (int Bad, float Mean, float Max, int N) st = (-1, 0f, 0f, 0);
                        yield return ReadSsgi(gi, cam, r => st = r);
                        if (st.Bad >= 0) { reads++; badTotal += st.Bad; }
                        Info($"gi-ssgi {v.Name} {lv.Name}: the term over {st.N} texels: {st.Bad} not finite, mean luminance {st.Mean:0.0000}, peak {st.Max:0.000}");
                    }
                    yield return G13Grab();
                    lums[lv.Name] = G13Lum(_g13Grab);
                    // The added light alone can't darken anything: if it did, the scene changed between its Off and it (ssgi-g: a
                    // garage's lamp went out, 16.7% of the picture darker). Its Off and it taken again, twice at most.
                    for (int again = 0; lv.Debug == 1 && again < 2 && DarkerShare(lums[lv.Name], offs[lv.Name]) > 0.01f; again++)
                    {
                        Info($"gi-ssgi {v.Name} {lv.Name}: {DarkerShare(lums[lv.Name], offs[lv.Name]):P1} of the picture darker than its Off; both taken again");
                        yield return GrabOff(lv.Name);
                        fRadius.SetValue(gi, lv.Short ? -1f : radiusWas);
                        fDebug.SetValue(gi, lv.Debug);
                        giQ.SetSerializedValue(lv.Quality);
                        yield return Frames(48);
                        yield return G13Grab();
                        lums[lv.Name] = G13Lum(_g13Grab);
                    }
                    yield return Shot($"ssgi-{v.Name}-{lv.Name.ToLowerInvariant()}");
                    fRadius.SetValue(gi, radiusWas); fDebug.SetValue(gi, 0);
                }

                // The shaded pixels next to lit ones, from the first off picture.
                var off0 = offs["Off"];
                if (off0 == null || texW == 0) { Check($"gi-ssgi {v.Name}: the pictures read back", false); continue; }
                var mask = ShadedNearLit(off0, texW, texH, 0.40f, 0.85f, 10);
                (float Share, float Shaded, float Mean, float Darker) Diff(float[] on, float[] off)
                {
                    if (on == null || off == null || on.Length != off.Length || off.Length != mask.Length) return (float.NaN, float.NaN, float.NaN, float.NaN);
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
                var base0 = Diff(offs["Off2"], off0);
                var res = specs.ToDictionary(l => l.Name, l => Diff(lums[l.Name], offs[l.Name]));
                Info($"gi-ssgi {v.Name}: {mask.Count(m => m)} shaded pixels next to lit ones; Off again: {base0.Share:P1} changed, shaded {base0.Shaded:+0.0000;-0.0000}, all {base0.Mean:+0.0000;-0.0000}; " +
                     string.Join("; ", res.Select(kv => $"{kv.Key}: {kv.Value.Share:P1} changed ({kv.Value.Darker:P1} darker), shaded {kv.Value.Shaded:+0.0000;-0.0000}, all {kv.Value.Mean:+0.0000;-0.0000}")));
                Check($"gi-ssgi {v.Name}: the scene holds still (Off against Off: under 1% of pixels changed)", base0.Share < 0.01f, $"{base0.Share:P1}");
                var med = res["Medium"];
                // Past the noise, not a set size: how much of a view the bounce reaches depends on the view (ssgi-e 1.1's street, 2.5%).
                Check($"gi-ssgi {v.Name}: Medium changes the picture (over 5 times the pixels Off changes against itself, and 1% more at least)",
                    med.Share > Mathf.Max(5f * base0.Share, base0.Share + 0.01f), $"{base0.Share:P1} to {med.Share:P1}");
                // The mechanism, not the strength (the owner: mechanics first; how strong the bounce looks is the tuning pass's).
                // Past the noise: twice Off against itself, and 0.001.
                float want = Mathf.Max(0.001f, 2f * Mathf.Abs(base0.Shaded));
                var add = res["MediumAdd"]; var addShort = res["MediumShortAdd"];
                Check($"gi-ssgi {v.Name}: the added light brightens the shaded pixels next to lit ones (past twice the noise, +0.001 at least)", add.Shaded > want,
                    $"{add.Shaded:+0.0000;-0.0000} against {want:0.0000}");
                Check($"gi-ssgi {v.Name}: no net level darkens the picture on the whole (mean change over -0.01)",
                    new[] { "Low", "Medium", "High", "Ultra", "MediumShort" }.All(l => res[l].Mean > -0.01f),
                    string.Join(", ", new[] { "Low", "Medium", "High", "Ultra", "MediumShort" }.Select(l => $"{l} {res[l].Mean:+0.0000;-0.0000} ({res[l].Darker:P1} of pixels darker)")));
                var sub = res["MediumSub"]; var subShort = res["MediumShortSub"];
                // At the AO's reach nothing lies past it, so nothing is taken out; at the GI's own reach the far walls' sky is.
                Check($"gi-ssgi {v.Name}: at the AO's reach the GI takes out no sky (mean change within 0.001, under 1% of pixels changed)",
                    Mathf.Abs(subShort.Mean) < 0.001f && subShort.Share < base0.Share + 0.01f, $"{subShort.Mean:+0.0000;-0.0000}, {subShort.Share:P1} changed");
                if (!v.Night)
                {
                    // Over the whole picture: next to a lit edge most of the bounce comes from within the AO's reach anyway, and the
                    // same steps spread over the longer reach sample the near field a little more coarsely (ssgi-d: +0.0077 against
                    // +0.0076 there, while the whole village gained a quarter). The steps per reach are the tuning pass's.
                    // Where sunlit walls stand 3 to 8 m from shaded ground (the village from above) the longer reach must find more;
                    // in an open street there's little past 3 m to find (ssgi-f: +0.00122 against +0.00128), so it mustn't lose
                    // more than a tenth.
                    float wantAll = Mathf.Max(0.0001f, 2f * Mathf.Abs(base0.Mean));
                    bool walls = v.Name == "village-noon" || v.Name == "house-morning";   // a room's walls stand 3 to 8 m off too
                    Check(walls ? $"gi-ssgi {v.Name}: the GI's own reach adds more light than the AO's reach over the picture (by twice the noise, 0.0001 at least)"
                                : $"gi-ssgi {v.Name}: the GI's own reach adds at least 90% of the AO's reach's light over the picture (little lies past 3 m here)",
                        walls ? add.Mean - addShort.Mean >= wantAll : add.Mean >= 0.9f * addShort.Mean,
                        $"{addShort.Mean:+0.00000;-0.00000} to {add.Mean:+0.00000;-0.00000} (next to lit edges {addShort.Shaded:+0.0000;-0.0000} to {add.Shaded:+0.0000;-0.0000})");
                    Check($"gi-ssgi {v.Name}: at the GI's own reach it takes out the far walls' sky (the picture darkens past 5 times the noise, 0.0002 at least)",
                        sub.Mean < -Mathf.Max(0.0002f, 5f * Mathf.Abs(base0.Mean)), $"{sub.Mean:+0.0000;-0.0000}, {sub.Share:P1} changed");
                }

                if (v.Name == "village-noon")
                {
                    QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1;
                    foreach (var level in SsgiLevels)
                    {
                        giQ.SetSerializedValue(level);
                        yield return G13Frame($"ssgi {level}", ms => times[level] = ms);
                    }
                    // The pass's own GPU time at the camera's real size (the frame is CPU-bound, so frame time hides it).
                    var gpu = new Dictionary<string, double>();
                    foreach (var level in SsgiLevels.Skip(1))
                    {
                        giQ.SetSerializedValue(level);
                        yield return Frames(20);
                        GpuResult gr = null;
                        yield return GpuProfile($"gi-ssgi {level}", r => gr = r);
                        if (gr != null && gr.Frames > 0) gpu[level] = gr.Of("GraphicsOverhaul SSGI");
                    }
                    if (gpu.Count > 0)
                        Info($"gi-ssgi GPU time of the pass ({v.Name}, camera {cam.pixelWidth}x{cam.pixelHeight}): {string.Join(", ", gpu.Select(kv => $"{kv.Key} {kv.Value:0.000} ms"))}");
                    else Skip("gi-ssgi: the pass's GPU time", $"the D3D11 timer: {D3DTimer.Error ?? "no frames"}");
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
