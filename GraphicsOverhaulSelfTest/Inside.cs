// Graphics Overhaul self-test, mode inside: one lighting system indoors and out (the owner: "going inside shouldn't completely
// swap the lighting system, it should be the same system continuously. Only interior spaces which are completely sealed from
// the main world should have the light system change. Going inside, exposure should adjust smoothly to the brighter lights
// (outside would get darker). Going outside same"). Finds a house interior near the village by the game's own roof test (four
// rays 31 degrees up, all hitting Building or Road), then, at night and at noon with the physical model, holds the camera
// outside, inside, outside, logging every quarter second the lighting's outdoor share (1: its own light), how far inside it
// is, and the exposure meter's stops. Then the sealed temple and cave (the game hides the sun there) against the museum (it
// keeps the sun).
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
            Vector3 lookIn = house + Vector3.ProjectOnPlane(village.Look - village.Eye, Vector3.up).normalized * 5f + Vector3.down * 0.5f;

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
                for (int i = 1; i < samples.Count; i++) maxStep = Mathf.Max(maxStep, Mathf.Abs(samples[i].Stops - samples[i - 1].Stops));
                Check($"inside {label}: in the house the lighting stays its own (outdoor share 1)", minOut > 0.99f, $"{minOut:0.00}");
                Check($"inside {label}: the house counts as inside", maxIn > 0.99f, $"{maxIn:0.00}");
                Check($"inside {label}: the exposure adapts in the house (0.3 stops or more from outside)", Mathf.Abs(stIn - stOut) >= 0.3f, $"{stOut:+0.00;-0.00} outside, {stIn:+0.00;-0.00} inside");
                Check($"inside {label}: it eases back outside (within 0.3 stops of before)", Mathf.Abs(stBack - stOut) <= 0.3f, $"{stOut:+0.00;-0.00} then {stBack:+0.00;-0.00}");
                Check($"inside {label}: smoothly (under 0.6 stops per quarter second)", maxStep < 0.6f, $"{maxStep:0.00}");
            }

            // Sealed spaces hand over; the museum (the sun kept) doesn't.
            yield return SetTimeAndWait(90f);
            Unpin();
            foreach (var s in InteriorSpots)
            {
                yield return MoveTo(s.Stand, ground: false);
                yield return Pin(s.Eye, s.Look);
                yield return Wait(5f);
                float o = Outdoor();
                Info($"inside {s.Name}: outdoor share {o:0.00}, inside {InsideShare():0.00}, stops {Stops():+0.00;-0.00}");
                yield return Shot($"in-{s.Name}");
                if (s.Name == "museum") Check("inside: the museum (the game keeps the sun) keeps the lighting", o > 0.99f, $"{o:0.00}");
                else Check($"inside: the {s.Name} (sealed: the game hides the sun) hands the light to the game", o < 0.01f, $"{o:0.00}");
                Unpin();
            }
        }
    }
}
