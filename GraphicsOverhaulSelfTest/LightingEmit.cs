// Graphics Overhaul self-test, mode light-emit: the emission classes (Emission.cs) and the lens bloom (LensBloom.cs) on the
// physical model. Views: (1) the owner's walk04 pose in the city at dusk (time 186.8, 'Light Rain'), where the Christmas
// strings, the ferris wheel, the bus headlights and the tree stars should glow; (2) the village at night (lit windows, street
// lamps and their cones); (3) a fire at night (the game's own fire, cloned into the village street); (4) the village at noon
// (snow on 1.2, sunlit walls). Measured from the lens bloom's dumps (the frame undone to light x, and its halo):
//   - each class's on-screen light before the encode (its pixels found by muting it), against pi L / 6400 x Kx;
//   - the halo round each class against its surroundings' own light, and what it adds on screen there;
//   - at noon, how much of the frame the glow changes visibly (>= 4/255);
//   - a fire's Light against its flame's light (both at 1 m);
//   - frame time with the bloom off, Low and High;
//   - Physical off: the emission classes change nothing (frames identical, flames on the game's material, no lens bloom).
// Shots: each view before (the classes off, the PPv2 bloom: today's) and after.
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
        private object _emit;
        private void EmSet(string field, object v) => _emit.GetType().GetField(field).SetValue(_emit, v);
        private HashSet<string> EmMute() => (HashSet<string>)_emit.GetType().GetField("Mute").GetValue(_emit);
        private float EmCd(string cls)
        {
            var classes = (System.Collections.IDictionary)_emit.GetType().GetField("Classes").GetValue(_emit);
            var c = classes[cls];
            return c == null ? float.NaN : (float)c.GetType().GetField("Cd").GetValue(c);
        }
        private bool EmScatter(string cls)
        {
            var classes = (System.Collections.IDictionary)_emit.GetType().GetField("Classes").GetValue(_emit);
            var c = classes[cls];
            return c != null && (bool)c.GetType().GetField("Scatter").GetValue(c);
        }
        private float EmBeta() => (float)_emit.GetType().GetMethod("Beta").Invoke(_emit, null);
        private int EmFlames() => (int)_emit.GetType().GetProperty("Flames").GetValue(_emit);
        private void BloomSet(string field, object v) { var b = EmitBloom(); b.GetType().GetField(field).SetValue(b, v); }
        private float EmEnc(float x) { var b = EmitBloom(); return (float)b.GetType().GetMethod("Encode").Invoke(b, new object[] { x, true, true }); }

        /// <summary>The classes the tracked materials and flames in the scene now fall in, with their counts.</summary>
        private Dictionary<string, int> EmCensus()
        {
            var d = new Dictionary<string, int>();
            foreach (var o in (IEnumerable)_emit.GetType().GetMethod("TrackedList").Invoke(_emit, null))
            {
                var cls = (string)o.GetType().GetField("Item2").GetValue(o);
                d.TryGetValue(cls, out int n); d[cls] = n + 1;
            }
            return d;
        }

        private sealed class EmitClassResult { public string Class; public int Px; public float X, Want, Cd, Ring, Halo, Delta, Peak, Median; }

        /// <summary>Mutes each class in turn and measures its pixels' light, and the halo and light round them.</summary>
        private IEnumerator EmitClasses(string view, EmitFrame on, IEnumerable<string> classes, List<EmitClassResult> got)
        {
            // Each class alone against every class muted: the strings' edges, which the antialiasing's jitter moves between
            // frames, are dark in both (light-emit b: with only the class muted, its mask caught a few of them).
            var masks = new Dictionary<string, List<int>>();
            var allNames = ((System.Collections.IDictionary)_emit.GetType().GetField("Classes").GetValue(_emit)).Keys.Cast<string>().ToList();
            EmMute().Clear(); foreach (var n in allNames) EmMute().Add(n);
            EmitFrame none = null;
            yield return EmitGrab(f => none = f);
            foreach (var cls in classes)
            {
                EmMute().Clear(); foreach (var n in allNames) if (n != cls) EmMute().Add(n);
                EmitFrame solo = null;
                yield return EmitGrab(f => solo = f);
                var m = EmitMask(solo, solo, none);
                if (m.Count >= 8) masks[cls] = m;   // 5 or 6 pixels were the antialiasing's jitter (emit-g: lamp, sign, neon at x 0.01)
                else Info($"emit {view} {cls}: {m.Count} pixels light up alone (not in view)");
            }
            EmMute().Clear();
            yield return Frames(4);
            var all = new HashSet<int>(masks.Values.SelectMany(m => m));
            float beta = EmBeta();
            foreach (var kv in masks)
            {
                var m = kv.Value;
                var xs = m.Select(i => on.Lum(i)).ToList();
                float cd = EmCd(kv.Key) * (EmScatter(kv.Key) ? beta : 1f);
                var ring = EmitRing(on, m, 3, 12, all);
                var r = new EmitClassResult
                {
                    Class = kv.Key, Px = m.Count, X = Pct(xs, 0.98f), Peak = xs.Max(), Median = Pct(xs, 0.5f), Want = Mathf.PI * cd / 6400f * on.Kx,
                    Ring = ring.Count > 0 ? ring.Average(i => on.Lum(i)) : float.NaN,
                    Halo = ring.Count > 0 ? ring.Average(i => on.HaloLum(i)) : float.NaN,
                    Delta = ring.Count > 0 ? ring.Average(i => EmitDelta(on, i, EmEnc)) : float.NaN,
                };
                r.Cd = on.Cd(r.X);
                got.Add(r);
                Info($"emit {view} {r.Class}: {r.Px} px, x p98 {r.X:G4} (median {Pct(xs, 0.5f):G4}, max {xs.Max():G4}) = {r.Cd:G4} cd/m2; " +
                     $"class {cd:G4} cd/m2 -> x {r.Want:G4}; ring (3-12 px): own x {r.Ring:G4}, halo {r.Halo:G4} ({r.Halo / Mathf.Max(1e-6f, r.Ring):0.00}x its own), " +
                     $"on screen +{r.Delta * 255f:0.0}/255");
            }
        }

        /// <summary>The light (x) of the frame's lower part outside the classes' pixels: the street or ground.</summary>
        private static float EmitGround(EmitFrame f, HashSet<int> exclude)
        {
            var v = new List<float>();
            for (int y = 0; y < f.H / 4; y += 2)
                for (int x = 0; x < f.W; x += 2) { int i = y * f.W + x; if (!exclude.Contains(i)) v.Add(f.Lum(i)); }
            return Pct(v, 0.5f);
        }

        private IEnumerator EmitBeforeAfter(string name)
        {
            EmSet("Enabled", false); BloomSet("LensEnabled", false);
            yield return Frames(8);
            yield return Shot(name + "-before");
            EmSet("Enabled", true); BloomSet("LensEnabled", true);
            yield return Frames(8);
            yield return Shot(name + "-after");
        }

        private IEnumerator LightEmit()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            _emit = ModField("_emission");
            var lightOn = ModConfig("Lighting", "Enabled");
            var bloomQ = ModConfig("Lighting", "Bloom");
            bool loaded = clouds != null && _light1d != null && _emit != null && EmitLens() != null && lightOn != null && bloomQ != null;
            Check("light-emit: the mod is loaded with its lighting, emission classes and lens bloom", loaded);
            if (!loaded) yield break;
            string lightWas = lightOn.GetSerializedValue(), bloomWas = bloomQ.GetSerializedValue();
            float ts0 = Time.timeScale;
            int vs0 = QualitySettings.vSyncCount, fr0 = Application.targetFrameRate;
            GameObject fire = null;
            _restore.Add(() =>
            {
                Time.timeScale = ts0; QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fr0;
                if (fire) UnityEngine.Object.Destroy(fire);
                EmMute().Clear(); EmSet("Enabled", true); BloomSet("LensEnabled", true);
                LightSet("Physical", false); LightSet("Linear", false);
                lightOn.SetSerializedValue(lightWas); bloomQ.SetSerializedValue(bloomWas);
                Force(clouds, null);
            });
            lightOn.SetSerializedValue("true");
            bloomQ.SetSerializedValue("High");
            LightSet("Linear", true); LightSet("Physical", true);
            Camera Cam() => ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            var ws = UnitySingleton<WeatherSystem>.InstanceExists ? UnitySingleton<WeatherSystem>.Instance : null;
            var weathers = ws?.GetAllWeatherData() ?? new WeatherData[0];
            int wasWeather = ws != null ? Array.IndexOf(weathers, ws.GetCurrentWeatherData()) : -1;
            if (wasWeather >= 0) _restore.Add(() => { if (UnitySingleton<WeatherSystem>.InstanceExists) UnitySingleton<WeatherSystem>.Instance.ServerSetWeatherByIndex(wasWeather, true); });
            IEnumerator Weather(string want)
            {
                int i = Array.FindIndex(weathers, w => WeatherName(w).IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0);
                if (ws == null || i < 0) { Info($"emit: no weather '{want}' ({WeatherInfo()})"); yield break; }
                ws.ServerSetWeatherByIndex(i, true);
                yield return Wait(6f);
                Info($"emit: weather {WeatherInfo()}");
            }
            var results = new Dictionary<string, List<EmitClassResult>>();

            // (1) walk04: the owner's pose in the city at dusk, light rain (snow on 1.2's winter).
            var eye = new Vector3(-322.2f, 40.6f, -349.7f);
            var fwd = new Vector3(0.736f, -0.004f, -0.677f).normalized;
            yield return MoveTo(eye + fwd * 5f);
            yield return Pin(eye, eye + fwd * 50f);
            yield return SetTimeAndWait(186.8f);
            yield return Weather("Light Rain");
            yield return Wait(6f);   // the exposure meter settles
            Info($"emit walk04: camera fov {Cam()?.fieldOfView:0.#}, {Cam()?.pixelWidth}x{Cam()?.pixelHeight}; census {string.Join(", ", EmCensus().Select(kv => $"{kv.Key} {kv.Value}"))}; flames {EmFlames()}");
            Time.timeScale = 0f;     // the buses and the ferris wheel stand still
            yield return EmitBeforeAfter("walk04");
            EmitFrame f1 = null;
            yield return EmitGrab(f => f1 = f);
            Check("light-emit: the lens bloom's dump reads back (walk04)", f1 != null && f1.X != null && f1.Kx > 0f, f1 == null ? "none" : $"Kx {f1.Kx:G4}, cap x {f1.Cap:G4}, shares {f1.W0:0.###}");
            if (f1 == null) yield break;
            var r1 = results["walk04"] = new List<EmitClassResult>();
            yield return EmitClasses("walk04", f1, new[] { "string", "bulb", "fairground", "headlight", "tail", "brake", "lamphead", "window", "signal", "cone", "lamp", "indicator", "neon", "sign" }, r1);
            var ex1 = new HashSet<int>();
            float ground1 = EmitGround(f1, ex1);
            Info($"emit walk04: the street (lower quarter, median) x {ground1:G4} = {f1.Cd(ground1):G4} cd/m2; Kx {f1.Kx:G4}");
            foreach (var r in r1.Where(r => r.Class != "cone" && r.Class != "window"))
            {
                Check($"light-emit: walk04 {r.Class} shows its class's light (its brightest, p98, within a factor of 2.5 of pi L / 6400 Kx: a white texel is the class)",
                    r.X > r.Want / 2.5f && r.X < r.Want * 2.5f, $"x {r.X:G4}, want {r.Want:G4}");
                Check($"light-emit: walk04 {r.Class} far brighter than the street (x 50 or more)", r.X > 50f * ground1, $"{r.X / Mathf.Max(1e-6f, ground1):G3}x");
                Check($"light-emit: walk04 {r.Class} glows (its ring gains 2/255 or more on screen)", r.Delta >= 2f / 255f, $"+{r.Delta * 255f:0.0}/255");
            }
            var census1 = EmCensus();
            foreach (var want in new[] { "string", "fairground" })
                if (!r1.Any(r => r.Class == want))
                {
                    // A build with none of the class's materials loaded (1.1 has no Christmas strings) can't show it.
                    if (!census1.TryGetValue(want, out var cn) || cn == 0) Skip($"light-emit: walk04 shows the {want} class", "none of its materials loaded in this build");
                    else Check($"light-emit: walk04 shows the {want} class (the Christmas strings and the ferris wheel / stars)", false, "not found by muting");
                }

            // Frame time: the bloom Off, Low and High (vsync off).
            QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1;
            var ms = new Dictionary<string, float>();
            foreach (var q in new[] { "Off", "Low", "High" })
            {
                bloomQ.SetSerializedValue(q);
                yield return G13Frame("emit bloom " + q, t => ms[q] = t);
            }
            bloomQ.SetSerializedValue("High");
            QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fr0;
            Info($"emit frame time: Off {ms["Off"]:0.00} ms, Low {ms["Low"]:0.00} (+{ms["Low"] - ms["Off"]:0.00}), High {ms["High"]:0.00} (+{ms["High"] - ms["Off"]:0.00})");
            Check("light-emit: the lens bloom (High) costs under 2 ms a frame at 1280x720", ms["High"] - ms["Off"] < 2f, $"+{ms["High"] - ms["Off"]:0.00} ms");
            // The material scan (every RescanSeconds) is spread over frames. Its component passes (lamp posts, light bars, buttons)
            // run only on a scene load, a material it hadn't seen, or every FullEvery-th scan: the steady scan is the check, a full
            // scan's worst frame is logged.
            float scanMs = 0f, fullMs = 0f;
            var scanning = _emit.GetType().GetProperty("Scanning");
            var soon = _emit.GetType().GetField("_scanSoon", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var fullF = _emit.GetType().GetField("_full", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            for (int i = 0; i < 4; i++)
            {
                for (int k = 0; k < 600 && (bool)scanning.GetValue(_emit); k++) yield return null;
                bool forceFull = i == 3;
                if (forceFull) fullF.SetValue(_emit, true);
                int fulls = (int)_emit.GetType().GetProperty("FullScans").GetValue(_emit);
                soon.SetValue(_emit, true);
                yield return null;
                int frames = 0;
                for (; frames < 600 && (bool)scanning.GetValue(_emit); frames++) yield return null;
                bool wasFull = (int)_emit.GetType().GetProperty("FullScans").GetValue(_emit) > fulls;
                float sms = (float)_emit.GetType().GetProperty("LastScanMs").GetValue(_emit);
                if (wasFull) fullMs = Mathf.Max(fullMs, sms); else scanMs = Mathf.Max(scanMs, sms);
                Info($"emit: scan {i + 1} ({(wasFull ? "full" : "materials and flames")}) over {frames + 1} frames, worst {sms:0.00} ms ({_emit.GetType().GetProperty("ScanPhases").GetValue(_emit)})");
            }
            Info($"emit: the steady scan's worst frame {scanMs:0.00} ms; a full scan's {fullMs:0.00} ms");
            Check("light-emit: the steady material scan takes under 1 ms in any one frame", scanMs < 1f, $"{scanMs:0.00} ms");

            // Physical off: nothing the classes do shows (the flames back on the game's material, the lens bloom off).
            LightSet("Physical", false);
            yield return Frames(30);
            EmSet("Enabled", true);
            yield return Frames(6);
            yield return G13Grab();
            var offOn = G13Lum(_g13Grab);
            bool lensOff = !(bool)EmitBloom().GetType().GetMethod("LensRan").Invoke(EmitBloom(), new object[] { Cam() });
            int flamesOff = EmFlames();
            EmSet("Enabled", false);
            yield return Frames(6);
            yield return G13Grab();
            var offOff = G13Lum(_g13Grab);
            EmSet("Enabled", true);
            yield return Frames(6);
            yield return G13Grab();
            var offOn2 = G13Lum(_g13Grab);
            // The frame moves a little on its own (the precipitation runs on unscaled time): the classes' change against that.
            float change = G14MeanDiff(offOn, offOff), noise = G14MeanDiff(offOn, offOn2);
            Info($"emit physical off: mean |classes on - off| {change * 255f:0.000}/255, on - on again {noise * 255f:0.000}/255");
            Check("light-emit: Physical off, the classes change nothing on screen (no more than the frame's own noise)", change <= noise * 1.5f + 0.05f / 255f, $"{change * 255f:0.000} against {noise * 255f:0.000} /255");
            Check("light-emit: Physical off, no lens bloom and the flames on the game's material", lensOff && flamesOff == 0, $"lens ran {!lensOff}, flames swapped {flamesOff}");
            yield return Shot("walk04-physical-off");
            LightSet("Physical", true);
            Time.timeScale = ts0;

            // (2) The village at night, clear: lit windows, street lamps and their cones.
            yield return ClearWeather();
            Force(clouds, G1Clear);
            var village = IslandSpots[0];
            yield return MoveTo(village.Stand);
            yield return Pin(village.Eye, village.Look);
            yield return SetTimeAndWait(250f);
            yield return Wait(6f);
            Time.timeScale = 0f;
            yield return EmitBeforeAfter("village-night");
            EmitFrame f2 = null;
            yield return EmitGrab(f => f2 = f);
            if (f2 != null)
            {
                var r2 = results["village-night"] = new List<EmitClassResult>();
                yield return EmitClasses("village-night", f2, new[] { "window", "lamphead", "cone", "bulb", "fairground", "string", "headlight", "tail", "brake", "lamp", "lampdim", "strip", "panel", "sign", "neon", "signal", "indicator", "emergency", "screen", "marker" }, r2);
                float ground2 = EmitGround(f2, new HashSet<int>());
                Info($"emit village-night: the ground (lower quarter, median) x {ground2:G4} = {f2.Cd(ground2):G4} cd/m2; Kx {f2.Kx:G4}, beta {EmBeta():G3}/m");
                int onBars = (int)_emit.GetType().GetProperty("EmergencyOnBars").GetValue(_emit), asDecor = (int)_emit.GetType().GetProperty("EmergencyAsDecor").GetValue(_emit);
                Info($"emit village-night: emergency-named materials {onBars} on light bars, {asDecor} as decorations; the light bars' lit materials: {_emit.GetType().GetProperty("BarMaterials").GetValue(_emit)}");
                Check("light-emit: village-night the Christmas tree's red baubles aren't lit as a light bar (no emergency-class pixels in view)",
                    !r2.Any(r => r.Class == "emergency"), string.Join(", ", r2.Where(r => r.Class == "emergency").Select(r => $"{r.Px} px, ring +{r.Delta * 255f:0.0}/255")));
                var lamp = r2.FirstOrDefault(r => r.Class == "lamphead");
                if (lamp != null)
                {
                    Check("light-emit: village night, the street lamps' heads show their class's light", lamp.X > lamp.Want / 2.5f && lamp.X < lamp.Want * 2.5f, $"x {lamp.X:G4}, want {lamp.Want:G4}");
                    Check("light-emit: village night, the street lamps glow (ring +2/255 or more)", lamp.Delta >= 2f / 255f, $"+{lamp.Delta * 255f:0.0}/255");
                }
                else Check("light-emit: village night shows the street lamps' heads", false, "not found by muting");
                var win = r2.FirstOrDefault(r => r.Class == "window");
                if (win != null) Info($"emit village-night: a lit window's ring gains {win.Delta * 255f:0.0}/255 (a window is ~100x the snow round it at night)");
            }
            Time.timeScale = ts0;

            // (3) A fire at night: the game's own fire, cloned into the village street.
            var flames = ((System.Collections.IDictionary)_emit.GetType().GetField("_flames", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(_emit)).Keys.Cast<ParticleSystemRenderer>().Where(r => r).ToList();
            var src = flames.FirstOrDefault(r => r.gameObject.name == "Fire_0") ?? flames.FirstOrDefault(r => r.gameObject.name.StartsWith("Fire_0"))
                ?? flames.FirstOrDefault(r => r.gameObject.name == "Fire01") ?? flames.FirstOrDefault(r => r.gameObject.name == "Old Explosion");   // no fire loaded: an explosion
            Info($"emit: {flames.Count} flame renderers known ({string.Join(", ", flames.GroupBy(r => r.gameObject.name).Select(g => $"{g.Key} {g.Count()}").Take(12))}); cloning {(src ? src.gameObject.name + " under " + src.transform.parent?.name : "none")}");
            if (src && src.transform.parent)
            {
                var close = Over("village-close", new Vector3(293, 31, 10), 9f, new Vector3(240, 26, -40));
                var dir = close.Look - close.Stand; dir.y = 0f; dir.Normalize();
                var at = close.Stand + dir * 10f;
                if (Physics.Raycast(at + Vector3.up * 50f, Vector3.down, out var hit, 200f, ~((1 << 2) | (1 << 5)), QueryTriggerInteraction.Ignore)) at = hit.point;
                yield return MoveTo(close.Stand - dir * 2f);
                fire = UnityEngine.Object.Instantiate(src.transform.parent.gameObject, at, Quaternion.identity);
                fire.SetActive(true);
                foreach (var ps in fire.GetComponentsInChildren<ParticleSystem>(true)) { ps.gameObject.SetActive(true); ps.Play(true); }
                _emit.GetType().GetField("_scanSoon", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).SetValue(_emit, true);
                bool blast = src.gameObject.name == "Old Explosion";
                yield return Pin(at + Vector3.up * 2.5f - dir * (blast ? 12f : 7f), at + Vector3.up * (blast ? 1.5f : 0.8f));
                if (blast)
                {
                    // A burst: let the meter settle on the night first, then set it off and stop it at its fireball.
                    foreach (var ps in fire.GetComponentsInChildren<ParticleSystem>(true)) ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                    yield return Wait(4f);
                    foreach (var ps in fire.GetComponentsInChildren<ParticleSystem>(true)) ps.Play(true);
                    yield return Wait(0.3f);
                }
                else yield return Wait(4f);   // the flames build up, the meter settles
                Time.timeScale = 0f;
                yield return EmitBeforeAfter("fire-night");
                EmitFrame f3 = null;
                yield return EmitGrab(f => f3 = f);
                if (f3 != null)
                {
                    var r3 = results["fire-night"] = new List<EmitClassResult>();
                    string cls = src.gameObject.name == "Fire01" ? "torch" : blast ? "explosion" : "fire";
                    var peakM = _emit.GetType().GetMethod("PeakLight");
                    Info($"emit fire-night: the flames' brightest vertex colours, as light (a white particle's {_emit.GetType().GetField("WhiteLight").GetValue(null):G3}): " +
                         string.Join(", ", fire.GetComponentsInChildren<ParticleSystem>(true).Select(ps => $"'{ps.name}' {peakM.Invoke(null, new object[] { ps }):G3}")));
                    yield return EmitClasses("fire-night", f3, blast ? new[] { cls, "effect", "sparks" } : new[] { cls, "embers" }, r3);
                    var fl = r3.FirstOrDefault(r => r.Class == cls);
                    if (fl != null)
                    {
                        // The flame's colour runs from yellow-white (about 0.7 of a white particle's light) to a cooling red.
                        Check($"light-emit: the {(blast ? "explosion's fireball (no fire loaded)" : "fire's flame")} shows its class's light at its brightest colour (p98 within a factor of 3)", fl.X > fl.Want / 3f && fl.X < fl.Want * 3f, $"x {fl.X:G4}, want {fl.Want:G4}");
                        Check("light-emit: the fire glows (ring +2/255 or more)", fl.Delta >= 2f / 255f, $"+{fl.Delta * 255f:0.0}/255");
                    }
                    else Check("light-emit: the fire's flame is found by muting its class", false);
                    // Its Light against its flame, both at 1 m, on the physical lamp scale (LampLux at LampRef per shader unit).
                    float lampLux = (float)_light1d.GetType().GetField("LampLux").GetValue(_light1d), lampRef = (float)_light1d.GetType().GetField("LampRef").GetValue(_light1d);
                    bool pointPhys = (bool)_light1d.GetType().GetField("PointLampsPhysical").GetValue(_light1d);
                    float area = cls == "torch" ? 0.09f : cls == "explosion" ? 6.3f : 0.6f;   // both faces: the fireball ~2 m across
                    float flameLux = EmCd(cls) * area / 4f;   // I = L pi A / 4 pi over both faces' area A
                    foreach (var l in fire.GetComponentsInChildren<Light>(true))
                        Info($"emit fire light '{l.name}' {l.type} intensity {l.intensity:0.##} range {l.range:0.#} colour {l.color} active {l.gameObject.activeInHierarchy}: at 1 m " +
                             $"{EmitLightLux(l.color, l.intensity, l.range, lampLux, lampRef):G3} lux on the physical lamp scale; the flame's {flameLux:G3} lux");
                    foreach (var ps in fire.GetComponentsInChildren<ParticleSystem>(true))
                    {
                        var lm = ps.lights;
                        if (!lm.enabled || !lm.light) continue;
                        float one = EmitLightLux(lm.light.color, lm.light.intensity * lm.intensityMultiplier, lm.light.range * lm.rangeMultiplier, lampLux, lampRef);
                        Info($"emit fire particle lights on '{ps.name}': ratio {lm.ratio}, max {lm.maxLights}, template intensity {lm.light.intensity} range {lm.light.range}, " +
                             $"live {ps.particleCount * lm.ratio:0.#}: each {one:G3} lux at 1 m, all {one * Mathf.Min(lm.maxLights, ps.particleCount * lm.ratio):G3}; the flame's {flameLux:G3} lux; point lights physical {pointPhys}");
                    }
                }
                Time.timeScale = ts0;
                UnityEngine.Object.Destroy(fire); fire = null;
            }
            else Skip("light-emit: a fire at night", "no fire loaded to clone");

            // (3b) A pressable button at night (the owner: "literally buttons. Like the garage open/close buttons"): the nearest
            // lens to the village (the mesh "Button" with the material "Button": garages, vehicles, machines; lighting/buttons.md),
            // seen from up to 1.2 m in front of its face (the lens faces its object -z).
            {
                MeshRenderer br = null; float bd = float.MaxValue;
                foreach (var r in UnityEngine.Object.FindObjectsOfType<MeshRenderer>())
                {
                    if (!r || !r.enabled || !r.gameObject.activeInHierarchy || !r.sharedMaterial) continue;
                    string mn = r.sharedMaterial.name;
                    if (mn != "Button" && !mn.StartsWith("Button (Instance)", StringComparison.Ordinal)) continue;
                    float d = (r.bounds.center - village.Stand).sqrMagnitude;
                    if (d < bd) { bd = d; br = r; }
                }
                int btnMats = (int)_emit.GetType().GetProperty("ButtonMaterials").GetValue(_emit);
                if (br)
                {
                    var c = br.bounds.center;
                    Vector3 face = Vector3.forward; float open = -1f;
                    foreach (var dir in new[] { -br.transform.forward, br.transform.forward, br.transform.right, -br.transform.right, br.transform.up, -br.transform.up })
                    {
                        var h = new Vector3(dir.x, 0f, dir.z);
                        if (h.sqrMagnitude < 0.25f) continue;
                        h.Normalize();
                        float o = Physics.Raycast(c + h * 0.15f, h, out var bh, 3f, ~((1 << 2) | (1 << 5)), QueryTriggerInteraction.Ignore) ? bh.distance : 3f;
                        if (o > open + 0.3f || open < 0f) { open = o; face = h; }   // the face's own side unless another is far more open
                    }
                    var beye = c + face * Mathf.Clamp(open - 0.1f, 0.5f, 1.2f) + Vector3.up * 0.15f;
                    Info($"emit button-night: '{br.name}' under '{(br.transform.parent ? br.transform.parent.name : "-")}' at {c}, {bd:0} m2 from the village, material '{(br.sharedMaterial ? br.sharedMaterial.name : "-")}', open {open:0.0} m; button materials {btnMats}");
                    yield return MoveTo(beye + face * 1.5f);
                    yield return Pin(beye, c);
                    yield return SetTimeAndWait(250f);
                    yield return Wait(4f);
                    Time.timeScale = 0f;
                    yield return EmitBeforeAfter("button-night");
                    EmitFrame fb = null;
                    yield return EmitGrab(f => fb = f);
                    if (fb != null)
                    {
                        var rb = results["button-night"] = new List<EmitClassResult>();
                        yield return EmitClasses("button-night", fb, new[] { "buttonlens", "button", "indicator", "bulb", "panel", "lamphead", "lamp", "window" }, rb);
                        int lenses = (int)_emit.GetType().GetProperty("Lenses").GetValue(_emit);
                        Info($"emit button-night: {lenses} lens materials on EmitButton.shader");
                        var btn = rb.FirstOrDefault(r => r.Class == "buttonlens") ?? rb.FirstOrDefault(r => r.Class == "button");
                        Check("light-emit: button-night shows the button class (the garage and machine buttons)", btn != null, btn == null ? "not found by muting" : $"{btn.Px} px");
                        if (btn != null)
                        {
                            // The lens (owner, tuned live 2026-12-16): the core at the class's light, the rest of the lens a deep, dark
                            // colour; the core is a small part of it, so its brightest pixel is the class, not the p98.
                            float want = btn.Want;
                            Check($"light-emit: button-night, the lens's core ({btn.Class}) shows its class's light, a lit button and not a lamp (its brightest within a factor of 2.5)",
                                  btn.Peak > want / 2.5f && btn.Peak < want * 2.5f, $"x {btn.Peak:G4}, want {want:G4}");
                            if (btn.Class == "buttonlens")
                                Check("light-emit: button-night, the rest of the lens is deep and dark (its median under 1/200 of the core)", btn.Median < btn.Peak / 200f, $"median x {btn.Median:G4}, core {btn.Peak:G4}");
                        }
                    }
                    Time.timeScale = ts0;
                }
                else Skip("light-emit: a button at night", $"no button lens loaded (button materials {btnMats})");
            }

            // (4) The village at noon: lit diffuse surfaces (snow on 1.2, sunlit walls) gain no visible glow.
            yield return MoveTo(village.Stand);
            yield return Pin(village.Eye, village.Look);
            yield return SetTimeAndWait(90f);
            yield return Wait(6f);
            yield return EmitBeforeAfter("village-noon");
            EmitFrame f4 = null;
            yield return EmitGrab(f => f4 = f);
            if (f4 != null)
            {
                int visible = 0, n = 0; var ds = new List<float>();
                for (int i = 0; i < f4.X.Length; i += 3) { float d = EmitDelta(f4, i, EmEnc); ds.Add(Mathf.Abs(d)); n++; if (Mathf.Abs(d) >= 4f / 255f) visible++; }
                float share = visible / (float)Mathf.Max(1, n);
                Info($"emit village-noon: Kx {f4.Kx:G4}; the glow's change |d| p50 {Pct(ds, 0.5f) * 255f:0.00}/255, p99 {Pct(ds, 0.99f) * 255f:0.00}/255, max {ds.Max() * 255f:0.0}/255; share >= 4/255 {share:P2}");
                Check("light-emit: at noon the glow changes under 1% of the frame visibly (>= 4/255)", share < 0.01f, $"{share:P2}");
            }

            foreach (var kv in results)
                Info($"emit RESULT {kv.Key}: " + string.Join("; ", kv.Value.Select(r => $"{r.Class} x {r.X:G3} ({r.Cd:G3} cd/m2, class {r.Want:G3}) ring +{r.Delta * 255f:0.0}/255")));
        }

        /// <summary>A light's illuminance at 1 m (lux) on the physical lamp scale: pow(colour x intensity, 2.2) as luminance x
        /// Unity's falloff at 1 m (1 / (1 + 25 / range^2)) x LampLux / LampRef.</summary>
        private static float EmitLightLux(Color c, float intensity, float range, float lampLux, float lampRef)
        {
            float P(float v) => Mathf.Pow(Mathf.Max(0f, v * intensity), 2.2f);
            float y = 0.2126f * P(c.r) + 0.7152f * P(c.g) + 0.0722f * P(c.b);
            return y / (1f + 25f / Mathf.Max(1e-3f, range * range)) * lampLux / Mathf.Max(1e-6f, lampRef);
        }
    }
}
