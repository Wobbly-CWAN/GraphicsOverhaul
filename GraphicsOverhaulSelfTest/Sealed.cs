// Graphics Overhaul self-test, mode sealed: D72's sealed rooms. The owner: "i'd like the interior lights to be accurate as if
// they are coming from the windows, no fake ambient light"; sealed rooms, the ones reached through "a marker which portals
// you to another place", are lit only by their own lights ("or if they have light bulbs and other sources of light inside").
// With the linear, physical lighting, clear weather:
//  1. outdoors by the bank at noon: the exposure settles (the reference), the sealed share 0;
//  2. into the bank the game's way: its lobby's teleport (the TeleportEnter a TransitionDoor calls) into
//     WobblyIsland_Special_Bank, whose BankTrigger hides the sun. There: classified a portal room; the mod's lighting stays on
//     (outdoor share 1) with the linear path; the probe the mod sets and the compose's sky SH are zero, with none of the
//     game's flat ambient in them (the game's own colour, which the old rule showed, is read beside them); the sun and moon
//     hidden as the game hides them; the exposure darker-adapted against outdoors by a sensible amount, eased in (no pop);
//  3. the old rule (the hand-back to the game's flat ambient) in the same view, for comparison shots;
//  4. the same room at night: lit only by its own lights, its exposure shouldn't follow the hour;
//  5. the gamma path (Linear off): handed back to the game as before (no sky visibility or auto exposure there);
//  6. back outside: the sky returns at once (a teleport cuts), the exposure eases back;
//  7. walk-in places, not sealed: the city's road tunnel (it hides the sun, but you drive in: the height field's sky, the sun
//     hidden as the game does), the museum (it keeps the sun); and every loaded area that hides the sun, classified.
// Shots: sealed-out, sealed-in-1s, sealed-in, sealed-in-old, sealed-in-night, sealed-in-gamma, sealed-back-1s, sealed-back,
// sealed-tunnel, sealed-museum.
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
        private struct SealedSample { public string Where; public float T, Seal, Out, Sun, Stops; public bool Linear; }

        private T LightCall<T>(string method, params object[] args) => (T)_light1d.GetType().GetMethod(method).Invoke(_light1d, args);

        private static float SealLum(SphericalHarmonicsL2 sh, Vector3 d)
        {
            var c = new Color[1];
            sh.Evaluate(new[] { d }, c);
            return Mathf.Abs(0.2126f * c[0].r + 0.7152f * c[0].g + 0.0722f * c[0].b);
        }

        private IEnumerator SealedTest()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            var meter = ModField("_meter");
            var lightOn = ModConfig("Lighting", "Enabled");
            bool loaded = clouds != null && _light1d != null && meter != null && lightOn != null
                          && _light1d.GetType().GetMethod("SealedOf") != null && _light1d.GetType().GetMethod("ClassifyArea") != null
                          && _light1d.GetType().GetField("SealedOwnLight") != null && _light1d.GetType().GetMethod("GivenShLinOf") != null;
            Check("sealed: the mod is loaded with its lighting, meter and the sealed rule", loaded);
            if (!loaded) yield break;
            string lightWas = lightOn.GetSerializedValue();
            _restore.Add(() => { LightSet("SealedOwnLight", true); LightSet("Physical", false); LightSet("Linear", false); lightOn.SetSerializedValue(lightWas); Force(clouds, null); });
            yield return ClearWeather();
            lightOn.SetSerializedValue("true");
            Force(clouds, G1Clear);
            LightSet("Linear", true); LightSet("Physical", true); LightSet("SealedOwnLight", true);
            yield return SetTimeAndWait(90f);

            Camera Cam() => ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            float F(string m) => LightCall<float>(m, Cam());
            float Stops()
            {
                var t = meter.GetType().GetMethod("SayOf").Invoke(meter, new object[] { Cam() });
                return (float)t.GetType().GetField("Item1").GetValue(t);
            }
            float KxHour() => (float)_light1d.GetType().GetProperty("Kx").GetValue(_light1d);   // between renders: the hour's, the camera's ratio out
            string Area() => LightCall<string>("AreaOf", Cam());
            Vector3 PlayerPos() { var ch = Player1() ? Player1().GetPlayerCharacter() : null; return ch ? ch.GetPlayerTransform().position : Vector3.zero; }
            var samples = new List<SealedSample>();
            void Sample(string where, float start) =>
                samples.Add(new SealedSample { Where = where, T = Time.unscaledTime - start, Seal = F("SealedOf"), Out = F("OutdoorOf"), Sun = F("SunShownOf"),
                                               Stops = Stops(), Linear = LightCall<bool>("LinearRan", Cam()) });
            IEnumerator Hold(string where, float secs, string shot1, string shotEnd)
            {
                float start = Time.unscaledTime;
                bool shot = shot1 == null;
                while (Time.unscaledTime - start < secs)
                {
                    Sample(where, start);
                    if (!shot && Time.unscaledTime - start > 1f) { shot = true; yield return Shot(shot1); }
                    yield return Wait(0.25f);
                }
                if (shotEnd != null) yield return Shot(shotEnd);
                Info($"sealed {where}: area {Area()}; " + string.Join("; ", samples.Where(s => s.Where == where)
                    .Select(s => $"{s.T:0.0}s seal {s.Seal:0.00} out {s.Out:0.00} sun {s.Sun:0.00} stops {s.Stops:+0.00;-0.00}{(s.Linear ? "" : " (no linear)")}")));
            }
            SealedSample Last(string where) => samples.Last(s => s.Where == where);

            // ---- 1. outdoors by the bank, noon ----
            var city = IslandSpots.First(s => s.Name == "city");
            yield return MoveTo(city.Stand);
            yield return Pin(city.Eye, city.Look);
            yield return Hold("out", 8f, null, "sealed-out");
            float stOut = Last("out").Stops, kxNoon = KxHour();
            Check("sealed out: outdoors the sky's light is whole (sealed share 0, the mod's lighting, linear)", Last("out").Seal < 0.01f && Last("out").Out > 0.99f && Last("out").Linear,
                  $"seal {Last("out").Seal:0.00}, outdoor {Last("out").Out:0.00}, linear {Last("out").Linear}");
            Unpin();

            // ---- 2. into the bank, the game's way: the lobby's teleport (a TransitionDoor calls this TeleportEnter) ----
            yield return LoadByArea("city bank", "WobblyIsland_Special_City_Bank", new Vector3(-288.5f, 42.4f, -167.8f));
            yield return Wait(2f);
            var sceneField = HarmonyLib.AccessTools.Field(typeof(TeleportEnter), "sceneName");
            var door = UnityEngine.Object.FindObjectsOfType<TeleportEnter>()
                .Where(te => te && ((sceneField?.GetValue(te) as string) ?? "").EndsWith("WobblyIsland_Special_Bank", StringComparison.Ordinal))
                .OrderBy(te => (te.transform.position - new Vector3(-294.8f, 39.4f, -156.5f)).sqrMagnitude).FirstOrDefault();
            Info($"sealed: the bank's door teleport {(door ? $"'{door.name}' at {door.transform.position} in '{door.gameObject.scene.name}'" : "not found")}");
            bool InBank(Vector3 p) { var t = TriggerAt(p); return t && t.gameObject.scene.name == "WobblyIsland_Special_Bank"; }
            float stBefore = Stops(), doorAt = Time.unscaledTime;
            if (door && Player1())
            {
                // As the game does it (TeleportEnter.OnPlayerEntered on the server): the bank's scene loads, the player respawns
                // at its TeleportExit. Sampled every quarter second meanwhile, for the ease check.
                door.Enter(Player1());
                float w0 = Time.realtimeSinceStartup, next = 0f;
                while (!InBank(PlayerPos() + Vector3.up) && Time.realtimeSinceStartup - w0 < 40f)
                {
                    if (Time.unscaledTime >= next) { Sample("door", doorAt); next = Time.unscaledTime + 0.25f; }
                    yield return null;
                }
                Sample("door", doorAt);
                Info($"sealed: after the door's teleport the player is at {PlayerPos()}, {(InBank(PlayerPos() + Vector3.up) ? "in the bank" : "NOT in the bank")} after {Time.realtimeSinceStartup - w0:0.0} s");
            }
            if (!InBank(PlayerPos() + Vector3.up))
            {
                // The fallback: the bank's scene loaded by call (as light-t10), the player stood on the floor under its area's centre.
                yield return LoadByCall("bank", "WobblyIsland_Special_Bank");
                var bank = FindScene("WobblyIsland_Special_Bank");
                var col = bank.IsValid() ? TriggersIn(bank).OrderByDescending(c => c.bounds.size.sqrMagnitude).FirstOrDefault() : null;
                if (col && Physics.Raycast(col.bounds.center, Vector3.down, out var fl, 30f, ~((1 << 2) | (1 << 5)), QueryTriggerInteraction.Ignore))
                    yield return MoveTo(fl.point + Vector3.up * 0.2f, ground: false);
                Info($"sealed: the fallback put the player at {PlayerPos()}, {(InBank(PlayerPos() + Vector3.up) ? "in the bank" : "NOT in the bank")}");
            }
            bool inBank = InBank(PlayerPos() + Vector3.up);
            Check("sealed: the player is in the bank (WobblyIsland_Special_Bank's area)", inBank, $"{PlayerPos()}");
            if (!inBank) yield break;
            // The view: from head height along the room's longest open span.
            var head = PlayerPos() + Vector3.up * 1.6f;
            if (!InBank(head)) head = PlayerPos() + Vector3.up * 0.8f;
            Vector3 dir = Vector3.forward; float span = -1f;
            for (int k = 0; k < 16; k++)
            {
                var dk = Quaternion.Euler(0, k * 22.5f, 0) * Vector3.forward;
                float len = Physics.Raycast(head, dk, out var hd, 40f, ~0, QueryTriggerInteraction.Ignore) ? hd.distance : 40f;
                if (len > span) { span = len; dir = dk; }
            }
            yield return Pin(head, head + dir * Mathf.Max(2f, span) + Vector3.down * 0.4f);
            float inAt = Time.unscaledTime - doorAt;
            yield return Hold("in", 10f, "sealed-in-1s", "sealed-in");
            var cam = Cam();
            string area = Area();
            var probe = LightCall<SphericalHarmonicsL2>("GivenProbeOf", cam);
            var shLin = LightCall<SphericalHarmonicsL2>("GivenShLinOf", cam);
            float gameShare = F("GivenGameShareOf"), skyShare = F("GivenSkyShareOf"), sunShare = F("GivenSunShareOf");
            int given = LightCall<int>("GivenFrameOf", cam);
            var gameAmb = RenderSettings.ambientSkyColor;   // between renders: the game's own (its area's colour), as the old rule showed it
            float pMax = Mathf.Max(SealLum(probe, Vector3.up), SealLum(probe, Vector3.down), SealLum(probe, Vector3.forward));
            float lMax = Mathf.Max(SealLum(shLin, Vector3.up), SealLum(shLin, Vector3.down), SealLum(shLin, Vector3.forward));
            var ins = samples.Where(s => s.Where == "in").ToList();
            Info($"sealed in: area {area}; probe {pMax:G3}, the compose's SH {lMax:G3}, game share {gameShare:0.##}, sky {skyShare:0.##}, sun {sunShare:0.##} " +
                 $"(frame {given}, now {Time.frameCount}); the game's flat ambient here {C(gameAmb)}, mode {RenderSettings.ambientMode}; the game's sun {LightInfo(ModTime.Sun)}");
            Check("sealed in: the bank is classified a portal room, lit by the mod", area.Contains("portal room") && !area.Contains("handed"), area);
            Check("sealed in: the mod's lighting stays on (outdoor share 1 throughout)", ins.Min(s => s.Out) > 0.99f, $"{ins.Min(s => s.Out):0.00}");
            Check("sealed in: the sealed share is 1", ins.Last().Seal > 0.99f, $"{ins.Last().Seal:0.00}");
            Check("sealed in: the linear path runs in the room", ins.Where(s => s.T > 0.5f).All(s => s.Linear), $"{ins.Count(s => s.Linear)} of {ins.Count} samples");
            Check("sealed in: the sky's share is 0 and none of the game's light is blended in", skyShare == 0f && gameShare == 0f && Time.frameCount - given < 10,
                  $"sky {skyShare}, game {gameShare}, frame {given}");
            Check("sealed in: the ambient probe and the compose's sky SH are zero (no sky term)", pMax < 1e-6f && lMax < 1e-6f, $"probe {pMax:G3}, SH {lMax:G3}");
            Check("sealed in: the game's flat ambient colour isn't in the probe", pMax < 1e-6f && gameAmb.maxColorComponent > 0.01f, $"the game's {C(gameAmb)}, the probe's {pMax:G3}");
            Check("sealed in: the sun and moon stay hidden, as the game hides them", sunShare == 0f && ins.Last().Sun == 0f, $"sun share {sunShare}, shown {ins.Last().Sun}");
            float stIn = ins.Last().Stops, d = stIn - stOut;
            Check("sealed in: the exposure darker-adapted against outdoors by a sensible amount (2 to 12 stops brighter at noon)", d >= 2f && d <= 12f,
                  $"{stOut:+0.00;-0.00} outside, {stIn:+0.00;-0.00} in the room ({d:+0.00;-0.00})");
            // No pop: from the door to the room's end, no quarter second moves the exposure by half the change or more (the
            // meter's ease, a 1.5 s time constant opening up, moves some 15% of what's left in a quarter second). Pairs over
            // 0.4 s apart (a shot between them) are left out.
            var seq = samples.Where(s => s.Where == "door").Select(s => (T: s.T, s.Stops)).ToList();
            seq.AddRange(ins.Select(s => (T: inAt + s.T, s.Stops)));
            seq.Insert(0, (T: 0f, Stops: stBefore));
            float total = Mathf.Abs(stIn - stBefore), step = 0f;
            for (int k = 1; k < seq.Count; k++)
                if (seq[k].T - seq[k - 1].T <= 0.4f) step = Mathf.Max(step, Mathf.Abs(seq[k].Stops - seq[k - 1].Stops));
            Check("sealed in: the exposure eases in through the door, no pop (no quarter second moves half the change)", total < 0.5f || step < 0.5f * total,
                  $"largest quarter-second step {step:0.00} of {stIn - stBefore:+0.00;-0.00} (from {stBefore:+0.00;-0.00} before the door), {seq.Count} samples");

            // ---- 3. the old rule, for comparison ----
            LightSet("SealedOwnLight", false);
            yield return Hold("old", 6f, null, "sealed-in-old");
            Check("sealed old: the old rule hands the room to the game (outdoor share under 0.01; for comparison only)", Last("old").Out < 0.01f, $"{Last("old").Out:0.00}");
            LightSet("SealedOwnLight", true);
            yield return Hold("own-again", 8f, null, null);

            // ---- 4. night: lit only by its own lights, the room's exposure shouldn't follow the hour ----
            yield return SetTimeAndWait(225f);
            yield return Hold("night", 10f, null, "sealed-in-night");
            float stNight = Last("night").Stops, kxNight = KxHour();
            float roomNoon = Mathf.Log(Mathf.Max(1e-12f, kxNoon), 2f) + stIn, roomNight = Mathf.Log(Mathf.Max(1e-12f, kxNight), 2f) + stNight;
            Info($"sealed night: the hour's Kx {kxNight:G4} (noon {kxNoon:G4}), the say {stNight:+0.00;-0.00} (noon {stIn:+0.00;-0.00}); the room's exposure log2 {roomNight:0.00} (noon {roomNoon:0.00})");
            Check("sealed night: the room's exposure is the same at noon and at night (within 2 stops)", Mathf.Abs(roomNight - roomNoon) <= 2f, $"{roomNight - roomNoon:+0.00;-0.00} stops");
            Check("sealed night: still sealed, the mod's lighting", Last("night").Seal > 0.99f && Last("night").Out > 0.99f, $"seal {Last("night").Seal:0.00}, outdoor {Last("night").Out:0.00}");

            // ---- 5. the gamma path: handed back as before ----
            yield return SetTimeAndWait(90f);
            LightSet("Linear", false);
            yield return Hold("gamma", 6f, null, "sealed-in-gamma");
            Check("sealed gamma: on the gamma path the room is handed to the game as before (outdoor share under 0.01)", Last("gamma").Out < 0.01f, $"{Last("gamma").Out:0.00}");
            LightSet("Linear", true);
            yield return Hold("linear-again", 8f, null, null);

            // ---- 6. back outside: the sky returns at once, the exposure eases back ----
            Unpin();
            yield return MoveTo(city.Stand);
            yield return Pin(city.Eye, city.Look);
            yield return Hold("back", 10f, "sealed-back-1s", "sealed-back");
            var back = samples.Where(s => s.Where == "back").ToList();
            Check("sealed back: outside the sky's light is whole again (sealed share 0, the mod's lighting, linear)", back[0].Seal < 0.01f && back.Last().Out > 0.99f && back.Last().Linear,
                  $"seal {back[0].Seal:0.00} at the first sample, outdoor {back.Last().Out:0.00}, linear {back.Last().Linear}");
            Check("sealed back: the exposure is back where it was outside (within 0.5 stops)", Mathf.Abs(back.Last().Stops - stOut) <= 0.5f, $"{stOut:+0.00;-0.00} then {back.Last().Stops:+0.00;-0.00}");
            Unpin();

            // ---- 7. walk-in places: not sealed ----
            var tunnel = UnityEngine.Object.FindObjectsOfType<AmbientTrigger>().FirstOrDefault(t => t && t.name == "City Tunnel Ambience");
            if (tunnel)
            {
                string cls = LightCall<string>("ClassifyArea", tunnel);
                Info($"sealed tunnel: {cls}");
                Check("sealed tunnel: the city's road tunnel (it hides the sun) is walk-in, not a portal room", cls.Contains("walk-in"), cls);
                // A point inside it where the game's test finds it, on its road.
                // Stand over the tunnel first, so the city's colliders round it are loaded (run sealed-c: from the bank, 55 points
                // inside its trigger and no road under any of them within 40 m).
                var tbs = tunnel.GetComponentsInChildren<Collider>().Where(c => c && c.isTrigger && c.enabled).Select(c => c.bounds).ToList();
                if (tbs.Count > 0)
                {
                    var tb = tbs[0];
                    yield return MoveTo(new Vector3(tb.center.x, tb.max.y + 30f, tb.center.z), ground: true);
                    yield return Wait(3f);
                }
                Vector3? eye = null;
                // A grid over each trigger's bounds (a long, turned box's centre line can miss it; run sealed-a): points inside the
                // trigger itself, a ray down to the road, the eye 1.6 m over it inside the area.
                int tried = 0, inside = 0, roads = 0;
                string boundsSaid = "";
                foreach (var c in tunnel.GetComponentsInChildren<Collider>().Where(c => c && c.isTrigger && c.enabled))
                {
                    var b = c.bounds;
                    boundsSaid += $"{c.GetType().Name} {b.min:F0}..{b.max:F0}; ";
                    for (int ix = 1; ix < 8 && eye == null; ix++)
                    for (int iz = 1; iz < 8 && eye == null; iz++)
                    foreach (var f in new[] { 0.5f, 0.3f, 0.7f, 0.15f, 0.85f })
                    {
                        var q = new Vector3(Mathf.Lerp(b.min.x, b.max.x, ix / 8f), Mathf.Lerp(b.min.y, b.max.y, f), Mathf.Lerp(b.min.z, b.max.z, iz / 8f));
                        tried++;
                        if ((c.ClosestPoint(q) - q).sqrMagnitude > 1e-4f) continue;   // outside the trigger itself
                        inside++;
                        if (!Physics.Raycast(q, Vector3.down, out var road, 40f, ~((1 << 2) | (1 << 5)), QueryTriggerInteraction.Ignore)) continue;
                        // No roof test: the city tunnel runs under the island (its trigger y -20 to -3) and nothing over its road
                        // collides from below (run sealed-b: 55 points inside, none under a collider); the area test below decides.
                        roads++;
                        var e = road.point + Vector3.up * 1.6f;
                        if (AreaFirstAt(e) == tunnel) { eye = e; break; }
                    }
                    if (eye != null) break;
                }
                Info($"sealed tunnel: the search: {tried} grid points, {inside} inside the trigger, {roads} over a road; bounds {boundsSaid}");
                if (eye == null) Check("sealed tunnel: a point on its road inside the area", false, $"{inside} points inside, {roads} roads");
                else
                {
                    yield return MoveTo(eye.Value - Vector3.up * 1.4f, ground: false);
                    var along = tunnel.GetComponentsInChildren<Collider>().Select(c => c.bounds.size).OrderByDescending(s => s.sqrMagnitude).First();
                    var look = eye.Value + (along.z >= along.x ? Vector3.forward : Vector3.right) * 15f;
                    yield return Pin(eye.Value, look);
                    yield return Hold("tunnel", 6f, null, "sealed-tunnel");
                    var tl = Last("tunnel");
                    Check("sealed tunnel: not sealed (sealed share 0), the mod's lighting with the height field's sky", tl.Seal < 0.01f && tl.Out > 0.99f && F("GivenSkyShareOf") == 1f,
                          $"seal {tl.Seal:0.00}, outdoor {tl.Out:0.00}, sky share {F("GivenSkyShareOf"):0.##}, area {Area()}");
                    Check("sealed tunnel: the sun hidden there, as the game hides it", tl.Sun < 0.01f, $"{tl.Sun:0.00}");
                    Unpin();
                }
            }
            else Info("sealed tunnel: the city's road tunnel area isn't loaded");
            var museum = InteriorSpots.FirstOrDefault(sp => sp.Name == "museum");
            if (museum != null)
            {
                yield return GoInside(museum);
                yield return Hold("museum", 5f, null, "sealed-museum");
                var m = Last("museum");
                Check("sealed museum: the museum (walked into; it keeps the sun) isn't sealed", m.Seal < 0.01f && m.Out > 0.99f, $"seal {m.Seal:0.00}, outdoor {m.Out:0.00}, area {Area()}");
                Unpin();
            }
            // Every loaded area that hides the sun, as the rule classes it; the names that say what they are checked.
            var listed = UnityEngine.Object.FindObjectsOfType<AmbientTrigger>().Where(t => t && HidesSun(t))
                .Select(t => LightCall<string>("ClassifyArea", t)).Distinct().OrderBy(s => s).ToList();
            Info("sealed: loaded areas that hide the sun: " + string.Join(" | ", listed));
            var wrong = listed.Where(s => (s.Contains("Cave") || s.Contains("Tunnel Ambience") || s.Contains("Monkey")) && s.Contains("portal room")
                                        || (s.Contains("Special_Bank/") || s.Contains("Special_Sewer") || s.Contains("MuseumBasement")) && s.Contains("walk-in")).ToList();
            Check("sealed: no loaded cave, road tunnel or monkey room is a portal room, and no loaded bank, sewer or museum basement is walk-in", wrong.Count == 0, string.Join(" | ", wrong));
        }
    }
}
