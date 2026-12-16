// Graphics Overhaul self-test, mode inside: one lighting system indoors and out (the owner: "going inside shouldn't completely
// swap the lighting system, it should be the same system continuously. Only interior spaces which are completely sealed from
// the main world should have the light system change. Going inside, exposure should adjust smoothly to the brighter lights
// (outside would get darker). Going outside same"). Finds a house interior near the village by the game's own roof test (four
// rays 31 degrees up, all hitting Building or Road), then, at night and at noon with the physical model, holds the camera
// outside, inside, outside, logging every quarter second the lighting's outdoor share (1: its own light), how far inside it
// is, and the exposure meter's stops. Then the loaded ambient areas whose rule hides the sun (found, not named) against the
// museum (it keeps the sun): under D72 the lighting stays the mod's in each, sealed (no sky) where the area is a portal room
// and not where it's walked into (mode sealed goes through the bank's door).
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
        private IEnumerator Inside()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            var meter = ModField("_meter");
            var lightOn = ModConfig("Lighting", "Enabled");
            bool loaded = clouds != null && _light1d != null && meter != null && lightOn != null && _light1d.GetType().GetMethod("InsideOf") != null;
            Check("inside: the mod is loaded with its lighting, meter and the inside share", loaded);
            if (!loaded) yield break;
            string lightWas = lightOn.GetSerializedValue();
            _restore.Add(() => { LightSet("Physical", false); LightSet("Linear", false); lightOn.SetSerializedValue(lightWas); Force(clouds, null); });
            yield return ClearWeather();
            lightOn.SetSerializedValue("true");
            Force(clouds, G1Clear);
            LightSet("Linear", true); LightSet("Physical", true);
            Camera Cam() => ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            float Outdoor() => (float)_light1d.GetType().GetMethod("OutdoorOf").Invoke(_light1d, new object[] { Cam() });
            float InsideShare() => (float)_light1d.GetType().GetMethod("InsideOf").Invoke(_light1d, new object[] { Cam() });
            float Stops()
            {
                var t = meter.GetType().GetMethod("SayOf").Invoke(meter, new object[] { Cam() });
                return (float)t.GetType().GetField("Item1").GetValue(t);
            }

            // A house interior: the game's roof test passes and the point isn't inside a wall.
            var village = IslandSpots[0];
            yield return MoveTo(village.Stand);
            yield return Wait(2f);
            int mask = LayerMask.GetMask("Building", "Road");
            var rays = new[] { new Vector3(1f, 0.6f, 0f).normalized, new Vector3(-1f, 0.6f, 0f).normalized, new Vector3(0f, 0.6f, 1f).normalized, new Vector3(0f, 0.6f, -1f).normalized };
            Vector3 house = Vector3.zero; bool found = false;
            for (float r = 0; r <= 90f && !found; r += 4f)
                for (float a = 0; a < 360f && !found; a += r < 1f ? 360f : 4f * 57.3f / r)
                {
                    var p = village.Stand + Quaternion.Euler(0, a, 0) * Vector3.forward * r;
                    if (!Physics.Raycast(new Vector3(p.x, p.y + 60f, p.z), Vector3.down, out var hit, 120f, ~0, QueryTriggerInteraction.Ignore)) continue;
                    // the floor under a roof: cast down from just under the roof instead
                    if (!Physics.Raycast(new Vector3(p.x, hit.point.y - 0.5f, p.z), Vector3.down, out var floor, 12f, ~0, QueryTriggerInteraction.Ignore)) continue;
                    var eye = floor.point + Vector3.up * 1.6f;
                    if (eye.y > hit.point.y - 0.3f) continue;   // no room under the roof
                    if (Physics.CheckSphere(eye, 0.4f, ~0, QueryTriggerInteraction.Ignore)) continue;
                    if (rays.All(d => Physics.Raycast(eye, d, float.PositiveInfinity, mask, QueryTriggerInteraction.Ignore))) { house = eye; found = true; }
                }
            Check("inside: a house interior near the village passes the game's roof test", found, found ? $"{house}" : "none within 90 m");
            if (!found) yield break;
            Info($"inside: the house point {house}");
            yield return MoveTo(house + Vector3.up * 0.2f, ground: false);
            // Look along the room's longest open span (the first run stared at a wall a hand's width away, so the meter read
            // one lit wall, not a room).
            Vector3 bestDir = Vector3.forward; float bestLen = -1f;
            for (int k = 0; k < 16; k++)
            {
                var d = Quaternion.Euler(0, k * 22.5f, 0) * Vector3.forward;
                float len = Physics.Raycast(house, d, out var hd, 30f, ~0, QueryTriggerInteraction.Ignore) ? hd.distance : 30f;
                if (len > bestLen) { bestLen = len; bestDir = d; }
            }
            Vector3 lookIn = house + bestDir * Mathf.Max(2f, bestLen) + Vector3.down * 0.4f;
            Info($"inside: looking along the room's longest span, {bestLen:0.0} m");

            foreach (var (label, time) in new[] { ("night", 225f), ("noon", 90f) })
            {
                yield return SetTimeAndWait(time);
                var samples = new List<(string Where, float T, float Out, float In, float Stops)>();
                float t0 = Time.unscaledTime;
                IEnumerator Hold(string where, Vector3 eye, Vector3 look, float secs, string shotAt1, string shotEnd)
                {
                    yield return Pin(eye, look);
                    float start = Time.unscaledTime;
                    bool shot1 = false;
                    while (Time.unscaledTime - start < secs)
                    {
                        samples.Add((where, Time.unscaledTime - t0, Outdoor(), InsideShare(), Stops()));
                        if (!shot1 && Time.unscaledTime - start > 1f) { shot1 = true; yield return Shot(shotAt1); }
                        yield return Wait(0.25f);
                    }
                    yield return Shot(shotEnd);
                }
                yield return Hold("out", village.Eye, village.Look, 4f, $"in-{label}-out-1s", $"in-{label}-out");
                yield return Hold("in", house, lookIn, 7f, $"in-{label}-in-1s", $"in-{label}-in");
                yield return Hold("back", village.Eye, village.Look, 7f, $"in-{label}-back-1s", $"in-{label}-back");
                Info($"inside {label}: " + string.Join("; ", samples.Select(s => $"{s.Where} {s.T:0.0}s out {s.Out:0.00} in {s.In:0.00} stops {s.Stops:+0.00;-0.00}")));
                float minOut = samples.Where(s => s.Where == "in").Min(s => s.Out);
                float maxIn = samples.Where(s => s.Where == "in").Max(s => s.In);
                float stOut = samples.Where(s => s.Where == "out").Last().Stops, stIn = samples.Where(s => s.Where == "in").Last().Stops, stBack = samples.Last().Stops;
                float maxStep = 0f;
                // Per a quarter second of real time. Smooth means the change takes time, not that it's slow: no quarter second covers
                // more than 40 % of the whole change in or out (an ease with a time constant of 0.5 s or more; the meter's are 1.5 s
                // opening and 0.7 s closing). Run inside-2b: walking back out into the noon sun, 2.97 stops fell 1.24 in the first
                // 0.3 s, a 0.7 s ease, under 0.1 stop a frame; a pop would be the whole change in one sample.
                for (int i = 1; i < samples.Count; i++) maxStep = Mathf.Max(maxStep, Mathf.Abs(samples[i].Stops - samples[i - 1].Stops) * 0.25f / Mathf.Max(0.25f, samples[i].T - samples[i - 1].T));
                Check($"inside {label}: in the house the lighting stays its own (outdoor share 1)", minOut > 0.99f, $"{minOut:0.00}");
                Check($"inside {label}: the house counts as inside", maxIn > 0.99f, $"{maxIn:0.00}");
                Check($"inside {label}: the exposure adapts in the house (0.3 stops or more from outside)", Mathf.Abs(stIn - stOut) >= 0.3f, $"{stOut:+0.00;-0.00} outside, {stIn:+0.00;-0.00} inside");
                Check($"inside {label}: it eases back outside (within 0.3 stops of before)", Mathf.Abs(stBack - stOut) <= 0.3f, $"{stOut:+0.00;-0.00} then {stBack:+0.00;-0.00}");
                float whole = Mathf.Max(0.3f, Mathf.Max(Mathf.Abs(stIn - stOut), Mathf.Abs(stIn - stBack)));
                Check($"inside {label}: smoothly (no quarter second covers more than 40 % of the change: an ease of 0.5 s or slower)", maxStep <= 0.4f * whole,
                      $"largest quarter-second step {maxStep:0.00} of {whole:0.00} stops ({maxStep / whole:P0})");
            }

            // Sealed spaces hand over; the museum (the sun kept) doesn't. The sealed ones are found, not named: every loaded ambient
            // area whose rule hides the sun (the game's own flags, as GameplayCameraAmbient reads them), the eye put inside it
            // where the game's test finds that area first. The first run's "temple" was the entrance room, which keeps the sun.
            yield return SetTimeAndWait(90f);
            Unpin();
            var museum = InteriorSpots.FirstOrDefault(sp => sp.Name == "museum");
            if (museum != null)
            {
                (Vector3 Stand, Vector3 Eye, Vector3 Look) mv = default;
                yield return GoInside(museum, got: v => mv = v);   // on its real floor (the stand is under it)
                yield return Wait(5f);
                float o = Outdoor();
                Info($"inside museum: outdoor share {o:0.00}, inside {InsideShare():0.00}, stops {Stops():+0.00;-0.00}, area {AreaAt(mv.Eye)}");
                yield return Shot("in-museum");
                Check("inside: the museum (the game keeps the sun) keeps the lighting", o > 0.99f, $"{o:0.00}");
                Unpin();
            }
            var picks = SealedPoints(village.Stand);
            if (picks.Count == 0)
            {
                // Nothing sealed loaded near the village: the jungle temple's entrance, whose underground halls hide the sun.
                yield return MoveTo(new Vector3(1161, 29, 853), ground: false);
                yield return Wait(4f);
                picks = SealedPoints(new Vector3(1161, 29, 853));
            }
            Check("inside: a loaded ambient area that hides the sun is found", picks.Count > 0, picks.Count > 0 ? string.Join(", ", picks.Select(pk => pk.Name)) : "none");
            foreach (var (name, eye) in picks.Take(2))
            {
                yield return Pin(eye, eye + Vector3.forward * 5f);
                yield return Wait(5f);
                float o = Outdoor();
                float seal = (float)_light1d.GetType().GetMethod("SealedOf").Invoke(_light1d, new object[] { Cam() });
                var t = AreaFirstAt(eye);
                string cls = t ? (string)_light1d.GetType().GetMethod("ClassifyArea").Invoke(_light1d, new object[] { t }) : "none";
                bool portal = cls.Contains("portal room");
                Info($"inside sealed {name} at {eye}: outdoor share {o:0.00}, sealed {seal:0.00}, inside {InsideShare():0.00}, stops {Stops():+0.00;-0.00}; {cls}");
                yield return Shot($"in-sealed-{name}");
                if (cls.Contains("its own sun"))
                    Check($"inside: {name} (it hides the island's sun for one of its own) is handed to the game", o < 0.01f, $"{o:0.00}");
                else
                    Check($"inside: {name} (the game hides the sun) keeps the mod's lighting, {(portal ? "sealed (a portal room)" : "not sealed (walked into)")}",
                          o > 0.99f && (portal ? seal > 0.99f : seal < 0.01f), $"outdoor {o:0.00}, sealed {seal:0.00}");
                Unpin();
            }
        }

        private static bool HidesSun(AmbientTrigger t)
        {
            bool kept = t.IsUseDayNightCycleLight();
            if (QualitySettings.shadows == ShadowQuality.Disable) { if (t.IsForceDayNightCycleLightOffForDisabledShadows()) kept = false; }
            else if (t.IsOverrideDisableDayNightCycleLightForDisabledShadows()) kept = true;
            return !kept;
        }

        /// <summary>The ambient area the game's camera test would find at a point (the first under a 1 cm sphere).</summary>
        private static AmbientTrigger AreaFirstAt(Vector3 p)
        {
            var buf = new Collider[64];
            int n = Physics.OverlapSphereNonAlloc(p, 0.01f, buf, int.MaxValue, QueryTriggerInteraction.Collide);
            for (int i = 0; i < n; i++) if (buf[i]) { var t = buf[i].GetComponentInParent<AmbientTrigger>(); if (t) return t; }
            return null;
        }

        private static string AreaAt(Vector3 p)
        {
            var t = AreaFirstAt(p);
            return t ? $"{t.name} ({(HidesSun(t) ? "hides the sun" : "keeps the sun")})" : "none";
        }

        /// <summary>Loaded ambient areas that hide the sun, nearest first, each with a point inside where the game's test finds it.</summary>
        private static List<(string Name, Vector3 Eye)> SealedPoints(Vector3 near)
        {
            var list = new List<(string, Vector3, float)>();
            foreach (var t in UnityEngine.Object.FindObjectsOfType<AmbientTrigger>())
            {
                if (!t || !HidesSun(t)) continue;
                foreach (var c in t.GetComponentsInChildren<Collider>())
                {
                    if (!c || !c.isTrigger || !c.enabled) continue;
                    var b = c.bounds;
                    Vector3 found = Vector3.zero; bool ok = false;
                    foreach (var f in new[] { 0.5f, 0.3f, 0.7f })
                    {
                        var q = new Vector3(b.center.x, Mathf.Lerp(b.min.y, b.max.y, f), b.center.z);
                        if (AreaFirstAt(q) == t) { found = q; ok = true; break; }
                    }
                    if (ok) { list.Add((t.name, found, (found - near).sqrMagnitude)); break; }
                }
            }
            return list.OrderBy(e => e.Item3).Select(e => (e.Item1, e.Item2)).ToList();
        }
    }
}
