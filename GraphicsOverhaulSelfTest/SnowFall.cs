// Graphics Overhaul self-test, mode snow-fall: the falling snow by distance (the owner, 2026-12-16: "snow feels like it blows
// a lot in your face, but like 3m in front it's not snowing anymore, and feels very disconnected from the environment...
// having snow be maybe a bit less dense but going further forward and more connected to the environment"). At 1280x720, on
// 1.2's snowy island (1.1: the village, the kind forced), in light snow, heavy snow and a blizzard, walking (5 m/s, the eye
// 1.7 m up) and driving (20 m/s, 2.5 m up), per depth band (0.3-2, 2-5, 5-15, 15-40, 40+ m):
//   - the flakes on screen: their solid cores drawn alone through the light measure, counted as blobs;
//   - their coverage: the light measure (PrecipStreaks.cs LightGrab: linear, free of what's behind them);
//   - standing, time stopped: the share of the final frame's pixels they visibly change (0.01 of luminance) and by how much
//     (the background decides that: white flakes over white snow don't show);
//   - both again through open air: over the pixels whose scene lies past the band (a house 20 m off hides the 15-40 m band
//     behind it), per metre of the band, so the bands compare as the same snow at every distance would.
// Then per band what explains it (a flake's drawn width and blur in pixels, which box draws it, each box's flakes per m^3),
// pictures (the street in each weather, the street and a street lamp at night in light snow) and the precipitation's GPU
// time in each weather. Measures only: the look is the owner's call.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private static readonly (float A, float B)[] FallBands = { (0.3f, 2f), (2f, 5f), (5f, 15f), (15f, 40f), (40f, 400f) };
        private static string FallBandName(int i) => FallBands[i].B >= 400f ? $"{FallBands[i].A:0}+ m" : $"{FallBands[i].A:0.#}-{FallBands[i].B:0} m";

        private IEnumerator SnowFall()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var clouds = ModField("_clouds");
            _precip = ModField("_precip");
            var state = ModField("_state");
            var q = ModConfig("Weather", "Precipitation");
            bool loaded = clouds != null && _precip != null && state != null && q != null && UnitySingleton<WeatherSystem>.InstanceExists;
            Check("snow-fall: the mod is loaded with its precipitation, the weather state and a weather system", loaded);
            if (!loaded) yield break;
            var ws = UnitySingleton<WeatherSystem>.Instance;
            var all = ws.GetAllWeatherData() ?? new WeatherData[0];
            int was = Array.IndexOf(all, ws.GetCurrentWeatherData());
            var testClock = state.GetType().GetMethod("TestClock");
            var testStep = state.GetType().GetMethod("TestStep");
            _restore.Add(() =>
            {
                PSet("ForceAmount", -1f); PSet("ForceKind", null);
                PSet("TestBand", Vector2.zero); PSet("TestSolid", false); PSet("HideDrops", false); PSet("HideSplashes", false);
                testClock.Invoke(state, new object[] { null });
                Force(clouds, null);
                if (was >= 0 && UnitySingleton<WeatherSystem>.InstanceExists) UnitySingleton<WeatherSystem>.Instance.ServerSetWeatherByIndex(was, true);
            });
            int light = Array.FindIndex(all, w => w?.data != null && w.data.rainState == WeatherIntensity.Light && !w.data.bIsStorm);
            int storm = Array.FindIndex(all, w => w?.data != null && w.data.bIsStorm);
            if (light < 0 || storm < 0) { Check("snow-fall: light and storm weathers exist", false); yield break; }
            bool winter = ws.GetDefaultRainingType() == WeatherRainingType.Snow;
            Camera Cam() => Player0();
            Info($"snow-fall at {Screen.width}x{Screen.height}, precipitation {q.GetSerializedValue()}, {(winter ? "1.2's snowy island" : "1.1's village, the kind forced")}");

            var street = IslandSpots.First(s => s.Name == "street");
            var village = IslandSpots.First(s => s.Name == "village");
            var dir = Vector3.ProjectOnPlane(village.Look - village.Eye, Vector3.up).normalized;
            yield return MoveTo(street.Stand);
            yield return SetTimeAndWait(90f);
            PSet("ForceKind", "snow");
            testClock.Invoke(state, new object[] { (double?)1.0 });

            // Each weather, the night street and the lamp are their own sections ([SelfTest] Only picks them by name).
            var cases = new[] { ("light snow", -1f, light), ("heavy snow", 1f, light), ("blizzard", -1f, storm) };
            var seen = new List<string>();
            int ran = 0;
            IEnumerator Case(string name, float amount, int wi)
            {
                ran++;
                ws.ServerSetWeatherByIndex(wi, true);
                Force(clouds, null);
                yield return Frames(2);
                testStep.Invoke(state, new object[] { 600.0 });   // the state settles on the weather now
                clouds.GetType().GetMethod("Snap")?.Invoke(clouds, null);
                PSet("ForceAmount", amount);
                yield return Pin(street.Eye, street.Look);
                yield return Wait(2.5f);   // the whiteout's ease (2 s) and the pose history
                string slug = name.Replace(' ', '-');
                Info($"snow-fall {name}: {PrecipText(Cam())}; {StatsText(Cam())}");
                FallExplain(name, Cam());
                yield return Shot($"snowfall-{slug}");

                // Standing, time stopped: what the final frame shows of each band.
                yield return FallVisible(name);

                // Walking and driving: the flakes and their coverage by band, the camera moving along the village's way.
                foreach (var (mname, speed, above) in new[] { ("walking 5 m/s", 5f, 1.7f), ("driving 20 m/s", 20f, 2.5f) })
                {
                    float[] count = null, cover = null, open = null, share = null;
                    int frames = 0;
                    yield return FallMoving(street.Stand - dir * (speed * 2f), dir, speed, above, (c, v, o, sh, f) => { count = c; cover = v; open = o; share = sh; frames = f; });
                    if (count == null) { Info($"snow-fall {name}, {mname}: nothing read"); continue; }
                    float nAll = count.Sum(), cAll = cover.Sum();
                    seen.Add($"{name}, {mname}: {nAll:0} flakes");
                    Info($"snow-fall {name}, {mname} ({frames} grabs a band): flakes on screen per frame {nAll:0} (" +
                         string.Join(", ", Enumerable.Range(0, FallBands.Length).Select(i => $"{FallBandName(i)} {count[i]:0} = {(nAll > 0 ? count[i] / nAll : 0):P0}")) + "); coverage " +
                         $"{cAll:P2} of the screen (" + string.Join(", ", Enumerable.Range(0, FallBands.Length).Select(i => $"{FallBandName(i)} {(cAll > 0 ? cover[i] / cAll : 0):P0}, {cover[i] * 1000f / (Mathf.Min(FallBands[i].B, 200f) - FallBands[i].A):0.00}/1000 per m")) + "); " +
                         "through open air, per m (the view open past the band): " + string.Join(", ", Enumerable.Range(0, FallBands.Length).Select(i =>
                             share[i] > 0f ? $"{FallBandName(i)} {open[i] * 1000f / (Mathf.Min(FallBands[i].B, 200f) - FallBands[i].A):0.00}/1000 ({share[i]:P0})" : $"{FallBandName(i)} none open")));
                }
                yield return Pin(street.Eye, street.Look);
                yield return Wait(1f);
                GpuResult g = null;
                yield return GpuProfile($"snow-fall {name}", r => g = r);
                if (_gpuReady && g != null) Info($"snow-fall GPU {name} at {Screen.width}x{Screen.height}: precipitation {g.Of("GraphicsOverhaul precipitation"):0.000} ms");
            }
            foreach (var (name, amount, wi) in cases) yield return Guard($"snow-fall {name}", Case(name, amount, wi), 120f);
            if (ran > 0) Check($"snow-fall: flakes counted in every weather and motion run ({2 * ran} cases)", seen.Count == 2 * ran, string.Join("; ", seen));

            // A street lamp at night in light snow: the nearest spot light to the street that points down from 3 to 10 m over the
            // ground under it with the sky open above it (snowfall-before took a house's eave light), seen from 7 m.
            IEnumerator Night()
            {
                ws.ServerSetWeatherByIndex(light, true);
                yield return Frames(2);
                testStep.Invoke(state, new object[] { 600.0 });
                PSet("ForceAmount", -1f);
                yield return SetTimeAndWait(210f);
            }
            IEnumerator NightStreet()
            {
                yield return Night();
                yield return Pin(street.Eye, street.Look);
                yield return Wait(2.5f);
                Info($"snow-fall night street: {PrecipText(Cam())}");
                yield return Shot("snowfall-night-street");
                yield return FallVisible("light snow at night on the street");
            }
            yield return Guard("snow-fall night street", NightStreet(), 90f);
            bool StreetLamp(Light l)
            {
                if (l.type != LightType.Spot || !l.isActiveAndEnabled || l.intensity <= 0f || l.transform.forward.y > -0.7f) return false;
                var lp = l.transform.position;
                if (Physics.Raycast(lp + Vector3.up * 0.5f, Vector3.up, 30f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)) return false;
                if (!Physics.Raycast(lp - Vector3.up * 0.3f, Vector3.down, out var gh, 15f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)) return false;
                return gh.distance > 2.7f && gh.distance < 10f;
            }
            IEnumerator Lamp()
            {
                yield return Night();
                var lamp = UnityEngine.Object.FindObjectsOfType<Light>().Where(StreetLamp)
                    .OrderBy(l => (l.transform.position - street.Stand).sqrMagnitude).FirstOrDefault();
                if (lamp && (lamp.transform.position - street.Stand).magnitude < 120f)
                {
                    var lp = lamp.transform.position;
                    var ground = PopEye(lp, 0f);
                    var away = Vector3.ProjectOnPlane(street.Eye - lp, Vector3.up).normalized;
                    if (away.sqrMagnitude < 0.5f) away = -dir;
                    var eye = PopEye(lp + away * 7f, 1.7f);
                    yield return Pin(eye, ground + Vector3.up * 2f);
                    yield return Wait(2.5f);
                    Info($"snow-fall lamp: {lamp.name} at {lp}, seen from {eye}; {PrecipText(Cam())}");
                    yield return Shot("snowfall-lamp-night");
                    yield return FallVisible("light snow at night under a lamp");
                }
                else Skip("snow-fall: a street lamp near the street at night", "no spot light pointing down from 3 to 10 m within 120 m");
            }
            yield return Guard("snow-fall lamp", Lamp(), 90f);
            Unpin();
        }

        /// <summary>Standing with time stopped: each band's share of the final frame's pixels changing 0.01 of luminance or more
        /// with its flakes drawn, and their mean change over the frame.</summary>
        private IEnumerator FallVisible(string name)
        {
            float ts = Time.timeScale;
            Time.timeScale = 0f;
            PSet("HideSplashes", true);
            var parts = new List<string>();
            var openParts = new List<string>();
            // The scene's depth (the light measure's, the screenshot's way up), for the open-air figures.
            var cam = Player0();
            float[] z = null; int zw = 0, zh = 0;
            yield return LightGrab(cam, (x, ww, hh) => { zw = ww; zh = hh; }, d => z = d);
            bool zFlip = z != null && z.Length == zw * zh && DepthFlipped(z, zw, zh, cam);
            for (int i = -1; i < FallBands.Length; i++)
            {
                PSet("TestBand", i < 0 ? Vector2.zero : new Vector2(FallBands[i].A, FallBands[i].B));
                PSet("HideDrops", true);
                yield return null; yield return null;
                yield return G13Grab();
                var a = G13Lum(_g13Grab);
                PSet("HideDrops", false);
                yield return null; yield return null;
                yield return G13Grab();
                var b = G13Lum(_g13Grab);
                if (a == null || b == null || a.Length != b.Length) continue;
                int n = 0; double sum = 0;
                for (int k = 0; k < a.Length; k++) { float d = Mathf.Abs(a[k] - b[k]); sum += d; if (d > 0.01f) n++; }
                parts.Add($"{(i < 0 ? "all" : FallBandName(i))} {(float)n / a.Length:P1} of the pixels, mean {sum / a.Length * 1000.0:0.0}/1000");
                if (i >= 0 && z != null && z.Length == a.Length && zw * zh == a.Length)
                {
                    float zOpen = Mathf.Min(FallBands[i].B, 200f), metres = zOpen - FallBands[i].A;
                    int no = 0, nc = 0; double so = 0;
                    for (int y = 0; y < zh; y++)
                    {
                        int row = y * zw, zrow = (zFlip ? zh - 1 - y : y) * zw;
                        for (int x = 0; x < zw; x++)
                        {
                            if (z[zrow + x] < zOpen) continue;
                            float d = Mathf.Abs(a[row + x] - b[row + x]);
                            no++; so += d; if (d > 0.01f) nc++;
                        }
                    }
                    openParts.Add(no >= a.Length / 50 ? $"{FallBandName(i)} {nc * 100f / no / metres:0.00} % a m, mean {so / no * 1000.0 / metres:0.00}/1000 a m ({(float)no / a.Length:P0} open)" : $"{FallBandName(i)} none open");
                }
            }
            PSet("TestBand", Vector2.zero);
            PSet("HideDrops", false);
            PSet("HideSplashes", false);
            Time.timeScale = ts;
            Info($"snow-fall {name}, standing, what the frame shows (luminance changing 0.01 or more): {string.Join("; ", parts)}");
            if (openParts.Count > 0) Info($"snow-fall {name}, standing, through open air per metre of each band (pixels whose scene lies past it): {string.Join("; ", openParts)}");
        }

        /// <summary>The camera moving at speed along dir from start (the eye above the ground under it), time running: per band,
        /// three times, the flakes' solid cores counted as blobs and their coverage through the light measure. done gets the
        /// mean count and mean coverage (share of the screen) per band and the grabs per band.</summary>
        private IEnumerator FallMoving(Vector3 start, Vector3 dir, float speed, float above, Action<float[], float[], float[], float[], int> done)
        {
            var eye0 = PopEye(start, above);
            var down = Quaternion.AngleAxis(8f, Vector3.Cross(dir, Vector3.up)) * dir;
            yield return Pin(eye0, eye0 + down * 10f);
            yield return Wait(1f);
            var cam = Player0();
            if (!cam || _focusGo == null) { done(null, null, null, null, 0); yield break; }
            bool moving = true;
            float t0 = Time.time;
            IEnumerator Mover()
            {
                while (moving && _focusGo != null)
                {
                    var eye = PopEye(start + dir * (speed * (Time.time - t0)), above);
                    _focusGo.transform.SetPositionAndRotation(eye, Quaternion.LookRotation(down, Vector3.up));
                    yield return null;
                }
            }
            StartCoroutine(Mover());
            yield return Wait(0.5f);   // the pose history and the boxes follow
            PSet("HideSplashes", true);
            int nb = FallBands.Length, reps = 3;
            var count = new float[nb];
            var cover = new float[nb];
            var open = new float[nb];    // the coverage over the pixels whose scene lies past the band
            var share = new float[nb];   // those pixels' share of the view
            var openN = new int[nb];
            int got = 0;
            for (int r = 0; r < reps; r++)
            {
                bool ok = true;
                for (int i = 0; i < nb && ok; i++)
                {
                    PSet("TestBand", new Vector2(FallBands[i].A, FallBands[i].B));
                    PSet("TestSolid", true);
                    float[] v = null; int w = 0, h = 0;
                    yield return LightGrab(cam, (x, ww, hh) => { v = x; w = ww; h = hh; });
                    if (v == null) { ok = false; break; }
                    count[i] += Blobs(v, w, h);
                    PSet("TestSolid", false);
                    v = null;
                    float[] z = null;
                    yield return LightGrab(cam, (x, ww, hh) => { v = x; }, d => z = d);
                    if (v == null) { ok = false; break; }
                    double s = 0, so = 0;
                    int no = 0;
                    float zOpen = Mathf.Min(FallBands[i].B, 200f);
                    for (int k = 0; k < v.Length; k++)
                    {
                        float c = Mathf.Clamp01(v[k]);
                        s += c;
                        if (z != null && z.Length == v.Length && z[k] >= zOpen) { so += c; no++; }
                    }
                    cover[i] += (float)(s / v.Length);
                    if (no >= v.Length / 50) { open[i] += (float)(so / no); share[i] += (float)no / v.Length; openN[i]++; }
                }
                if (ok) got++;
            }
            moving = false;
            PSet("TestBand", Vector2.zero);
            PSet("TestSolid", false);
            PSet("HideSplashes", false);
            if (got == 0) { done(null, null, null, null, 0); yield break; }
            for (int i = 0; i < nb; i++)
            {
                count[i] /= got; cover[i] /= got;
                if (openN[i] > 0) { open[i] /= openN[i]; share[i] /= openN[i]; }
            }
            done(count, cover, open, share, got);
        }

        /// <summary>Connected blobs of pixels over a half (4-neighbours).</summary>
        private static int Blobs(float[] v, int w, int h)
        {
            var seen = new bool[v.Length];
            var stack = new int[v.Length];
            int blobs = 0;
            for (int s = 0; s < v.Length; s++)
            {
                if (seen[s] || v[s] < 0.5f) continue;
                blobs++;
                int top = 0;
                stack[top++] = s;
                seen[s] = true;
                while (top > 0)
                {
                    int p = stack[--top];
                    int x = p % w, y = p / w;
                    if (x > 0 && !seen[p - 1] && v[p - 1] >= 0.5f) { seen[p - 1] = true; stack[top++] = p - 1; }
                    if (x + 1 < w && !seen[p + 1] && v[p + 1] >= 0.5f) { seen[p + 1] = true; stack[top++] = p + 1; }
                    if (y > 0 && !seen[p - w] && v[p - w] >= 0.5f) { seen[p - w] = true; stack[top++] = p - w; }
                    if (y + 1 < h && !seen[p + w] && v[p + w] >= 0.5f) { seen[p + w] = true; stack[top++] = p + w; }
                }
            }
            return blobs;
        }

        private float PGetOr(string field, float fallback)
        {
            try { var o = PGet(field); return o is float f ? f : fallback; } catch { return fallback; }
        }

        /// <summary>Per band (at its geometric middle): a flake's drawn width and its depth-of-field blur (pixels at this size),
        /// how much of the near box and of the middle box is there along the view's middle, and each box's flakes per m^3.</summary>
        private void FallExplain(string name, Camera cam)
        {
            if (!cam) return;
            float pixAt1 = 2f * Mathf.Tan(0.5f * cam.fieldOfView * Mathf.Deg2Rad) / Mathf.Max(1, cam.pixelHeight);
            float rows = cam.pixelHeight / 1080f;
            float width = (float)PGet("SnowWidth"), minPx = (float)PGet("MinPixels");
            float focus = (float)PGet("DofFocus"), aperture = (float)PGet("DofAperture") * rows, dofMax = (float)PGet("DofMax") * rows;
            var boxes = (float[])PGet("LayerBox");
            float ahead = (float)PGet("BoxAhead"), edgeSoft = (float)PGet("EdgeSoft");
            float grow = PGetOr("SnowFarGrow", 1f), growFrom = PGetOr("SnowGrowFrom", 3f), growTo = PGetOr("SnowGrowTo", 15f);
            float farBox = PGetOr("SnowFarBox", 0f), farAhead = PGetOr("SnowFarAhead", 0f);
            var st = PrecipStats(cam);
            float rho = SF<float>(st, "SnowCount"), k0 = SF<float>(st, "SnowK0"), k1 = SF<float>(st, "SnowK1");
            float k2 = st?.GetType().GetField("SnowK2") != null ? SF<float>(st, "SnowK2") : 0f;
            // Along the view flattened: a box of side S, centred S x ahead in front, is full to (ahead + 0.5 (1 - edge)) S and
            // gone by (ahead + 0.5) S; the inner box's share is taken off the outer's.
            float Box(float S, float z, float a)
            {
                if (S <= 0f) return 0f;
                float side = Mathf.Abs(z - a * S) / (0.5f * S);
                return side >= 1f ? 0f : 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(1f - edgeSoft, 1f, side));
            }
            var parts = new List<string>();
            for (int i = 0; i < FallBands.Length; i++)
            {
                float z = Mathf.Sqrt(FallBands[i].A * Mathf.Min(FallBands[i].B, 200f));
                float wpx = width * Mathf.Lerp(1f, Mathf.Max(1f, grow), Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(growFrom, growTo, z))) / (z * pixAt1);
                float coc = Mathf.Min(dofMax, aperture * Mathf.Max(0f, 1f / z - 1f / focus));
                float near = Box(boxes[0], z, ahead), mid = Box(boxes[1], z, ahead) * (1f - near), far = k2 > 0f ? Box(farBox, z, farAhead) * (1f - Box(boxes[1], z, ahead)) : 0f;
                parts.Add($"{FallBandName(i)} (at {z:0.#} m): a near flake {wpx:0.0} px wide{(wpx < minPx ? $" (drawn {minPx:0.#}, fainter)" : "")}, blur {coc:0.0} px, near box {near:0.00}, middle box {mid:0.00}, far box {far:0.00}");
            }
            Info($"snow-fall {name}, why (the view's middle; boxes {boxes[0]:0} and {boxes[1]:0} m, {ahead:0.0} of each ahead{(k2 > 0 ? $", far {farBox:0} m, {farAhead:0.0} ahead" : "")}; " +
                 $"flakes per m^3 drawn: near {(k0 > 0 ? rho / k0 : 0):0.00}, middle {(k1 > 0 ? rho / k1 : 0):0.000}{(k2 > 0 ? $", far {rho / k2:0.0000}" : "")} of a real {rho:0}; near flakes {grow:0.#}x as wide from {growFrom:0} to {growTo:0} m): " + string.Join("; ", parts));
        }
    }
}
