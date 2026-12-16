// Graphics Overhaul self-test, mode field-cost: the height field's main-thread time (Occlusion.cs) under its budgets. The game is
// CPU-bound (about 19.7 ms of CPU a frame against 9 ms of GPU), so the field's milliseconds on the main thread and its single
// frames are what it costs (run gi2a-a: single frames of 5 to 10 ms when a tile was drawn in one go). With the linear, physical
// lighting at a clear noon:
//  - who asks for the field, every request by the type that asked (on 1.2 snow lies everywhere, so the fresh snow keeps it);
//  - every Water-layer renderer has a Water-layer collider over it (a tile with none skips its Water-layer render);
//  (a) the coarse tiles alone, still at the village: the fresh snow, the wet ground and the lamp guard off, so the GI alone asks;
//  (b) the whole field (ForceKeep), still at the village, after it has filled;
//  (b2) the lamp guard's own request at night (the fine tiles round its lights), the snow and wet ground off again;
//  (d) the whole field, the camera jumped from the village to the city (about 550 m, the city's chunks held loaded, its fine
//      tiles never drawn yet): the frames until its own tile, all its fine tiles and all its coarse tiles are in, and the
//      readers coming on with its own tile;
//  (c) the whole field, flying at 60 m/s for 20 s from east of the village through the city (the chunks along the way held
//      loaded, so the tiles hold what the game would show).
// Each: the update's mean and worst, the frames over 1 ms, pieces and tiles drawn a frame (most, mean) and the field's own
// cost report. The checks are the goals: no frame over about 1 ms (1.2 ms allowed for the timer's noise), the mean under 0.3 ms
// standing and 0.6 ms flying.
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
        private const double FcWorst = 1.2, FcStill = 0.3, FcFlying = 0.6;

        private string FcCall(string method, params object[] args) => (string)_occF.GetType().GetMethod(method).Invoke(_occF, args);
        private string FcKeepers(Camera cam) => FcCall("KeepersOf", cam);

        /// <summary>One sample of the update a frame: its time, the pieces and tiles drawn, and the keepers whenever they change.</summary>
        private sealed class FcRun
        {
            public readonly List<double> Ms = new List<double>();
            public readonly List<int> Pieces = new List<int>(), Tiles = new List<int>();
            public readonly List<string> Keepers = new List<string>();
            public string Report = "";
            public double Mean => Ms.Count > 0 ? Ms.Average() : double.NaN;
            public double Worst => Ms.Count > 0 ? Ms.Max() : double.NaN;
            public int Over1 => Ms.Count(m => m > 1.0);
            public string Text =>
                $"mean {Mean:0.000} ms, worst {Worst:0.00} ms, {Over1} frames over 1 ms, of {Ms.Count}; pieces a frame most {(Pieces.Count > 0 ? Pieces.Max() : 0)} " +
                $"mean {(Pieces.Count > 0 ? Pieces.Average() : 0):0.00}, tiles a frame most {(Tiles.Count > 0 ? Tiles.Max() : 0)} mean {(Tiles.Count > 0 ? Tiles.Average() : 0):0.000}";
        }

        private IEnumerator FcSample(FcRun run, Camera cam, float secs, Action<float> step = null, Func<bool> until = null)
        {
            _occF.GetType().GetMethod("ResetCosts").Invoke(_occF, null);
            string last = null;
            for (float t = 0f; t < secs; t += Time.unscaledDeltaTime)
            {
                step?.Invoke(t / secs);
                yield return null;
                run.Ms.Add(OccGet<double>("LastUpdateMs"));
                run.Pieces.Add(OccGet<int>("LastPieces"));
                run.Tiles.Add(OccGet<int>("LastTiles"));
                var k = FcKeepers(cam);
                if (k != last) { run.Keepers.Add($"frame {run.Ms.Count}: {k}"); last = k; }
                if (until != null && until()) break;
            }
            run.Report = FcCall("CostReport");
        }

        private void FcLog(string name, FcRun run, Camera cam)
        {
            Info($"field-cost {name}: {run.Text}; mode {FcCall("ModeOf", cam)}; keepers: {string.Join("; ", run.Keepers)}");
            Info($"field-cost {name}: where it went: {run.Report}");
        }

        private IEnumerator FcSettle(Camera cam, float timeout = 25f)
        {
            float t0 = Time.unscaledTime;
            while (Time.unscaledTime - t0 < timeout && (OccGet<int>("MissingFine") > 0 || OccGet<int>("MissingCoarse") > 0)) yield return null;
            Info($"field-cost: filled in {Time.unscaledTime - t0:0.0} s (missing fine {OccGet<int>("MissingFine")}, coarse {OccGet<int>("MissingCoarse")}; " +
                 $"wanted fine {OccGet<int>("WantedFine")}, coarse {OccGet<int>("WantedCoarse")}); mode {FcCall("ModeOf", cam)}");
            yield return Wait(1f);
        }

        // The chunks within reach of a path held loaded (the game loads only round the players): one keep-lock per chunk.
        private IEnumerator FcHoldChunks(IEnumerable<Vector3> path, float reach, List<GameObject> holders)
        {
            var wm = UnityEngine.Object.FindObjectOfType<WorldManager>();
            if (wm == null) { Info("field-cost: no world manager; the chunks along the path aren't held"); yield break; }
            // One lock per chunk, placed at a point of the path inside it (the lock keeps the chunk it stands in).
            var chunks = new Dictionary<Vector2Int, Vector3>();
            foreach (var p in path)
                for (float dx = -reach; dx <= reach; dx += reach)
                    for (float dz = -reach; dz <= reach; dz += reach)
                    {
                        var q = new Vector3(p.x + dx, 0f, p.z + dz);
                        var c = WorldManager.WorldToChunkSpace(q);
                        if (!chunks.ContainsKey(c)) chunks[c] = q;
                    }
            foreach (var kv in chunks)
            {
                if (!wm.IsChunkValid(kv.Key)) continue;
                var go = new GameObject("GraphicsOverhaulSelfTest field-cost chunk hold");
                go.transform.position = kv.Value;
                go.AddComponent<WorldKeepChunkLoadedLock>();
                holders.Add(go);
            }
            float t0 = Time.realtimeSinceStartup;
            int Loaded() => chunks.Keys.Count(c => !wm.IsChunkValid(c) || wm.IsSceneChunkLoaded(c));
            while (Loaded() < chunks.Count && Time.realtimeSinceStartup - t0 < 60f) yield return null;
            Info($"field-cost: {holders.Count} chunks held along the path, {Loaded()}/{chunks.Count} loaded after {Time.realtimeSinceStartup - t0:0.0} s");
            yield return Wait(3f);   // their objects switch on and combine
        }

        private IEnumerator FieldCost()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            _occF = ModField("_occ");
            var lampSh = ModField("_lampShadows");
            var lightOn = ModConfig("Lighting", "Enabled");
            var snowOn = ModConfig("Weather", "FreshSnow");
            var wetOn = ModConfig("Weather", "Wetness");
            bool loaded = clouds != null && _light1d != null && _occF != null && lampSh != null && lightOn != null && snowOn != null && wetOn != null;
            Check("field-cost: the mod is loaded with its lighting, height field, lamp shadows and weather settings", loaded);
            if (!loaded) yield break;
            var guardF = lampSh.GetType().GetField("Guard");
            object guardWas = guardF.GetValue(lampSh);
            string lightWas = lightOn.GetSerializedValue(), snowWas = snowOn.GetSerializedValue(), wetWas = wetOn.GetSerializedValue();
            var holders = new List<GameObject>();
            _restore.Add(() =>
            {
                OccSet("ForceKeep", false);
                guardF.SetValue(lampSh, guardWas);
                snowOn.SetSerializedValue(snowWas); wetOn.SetSerializedValue(wetWas);
                LightSet("Physical", false); LightSet("Linear", false); lightOn.SetSerializedValue(lightWas); Force(clouds, null);
                foreach (var h in holders) if (h) UnityEngine.Object.Destroy(h);
            });
            yield return ClearWeather();
            lightOn.SetSerializedValue("true");
            Force(clouds, G1Clear);
            LightSet("Linear", true); LightSet("Physical", true);
            guardF.SetValue(lampSh, true);
            Camera Cam() => ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            Info($"field-cost: game {Application.version}, {Screen.width}x{Screen.height}, {QualitySettings.names[QualitySettings.GetQualityLevel()]}");
            yield return SetTimeAndWait(90f);   // noon

            var village = IslandSpots[0];
            var city = IslandSpots.First(s => s.Name == "city");
            yield return MoveTo(village.Stand);
            yield return Pin(village.Eye, village.Look);
            yield return Wait(2f);
            var cam = Cam();
            Check("field-cost: the linear path runs at the village", cam && G1On(cam), cam ? G1Why(cam) : "no camera");
            if (!cam) yield break;
            Info($"field-cost: who asks for the field at the village, everything as set: {FcKeepers(cam)}; mode {FcCall("ModeOf", cam)}");

            // The Water layer's renderers against its colliders (the field skips a tile's Water-layer render where none is over it).
            {
                int water = LayerMask.NameToLayer("Water");
                var rs = UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)
                    .Where(r => r && r.enabled && r.gameObject.layer == water).ToList();
                int bare = 0, cells = 0, cellsBare = 0;
                var bareNames = new List<string>();
                foreach (var r in rs)
                {
                    var b = r.bounds;
                    var tall = new Vector3(b.extents.x + 2f, 6000f, b.extents.z + 2f);
                    if (!Physics.CheckBox(new Vector3(b.center.x, 0f, b.center.z), tall, Quaternion.identity, 1 << water, QueryTriggerInteraction.Collide))
                    { bare++; if (bareNames.Count < 8) bareNames.Add($"{r.name} at {b.center}"); continue; }
                    // Per fine tile (32 m) its bounds cross: a tile there with no collider over it would skip the water.
                    for (float x = Mathf.Floor(b.min.x / 32f) * 32f; x < b.max.x && cells < 20000; x += 32f)
                        for (float z = Mathf.Floor(b.min.z / 32f) * 32f; z < b.max.z && cells < 20000; z += 32f)
                        {
                            cells++;
                            if (!Physics.CheckBox(new Vector3(x + 16f, 0f, z + 16f), new Vector3(18f, 6000f, 18f), Quaternion.identity, 1 << water, QueryTriggerInteraction.Collide)) cellsBare++;
                        }
                }
                Check("field-cost: every Water-layer renderer loaded has a Water-layer collider over it (else set WaterByTrigger off)", bare == 0,
                      $"{rs.Count} renderers, {bare} with none{(bareNames.Count > 0 ? ": " + string.Join(", ", bareNames) : "")}; " +
                      $"of the 32 m cells their bounds cross, {cellsBare} of {cells} have no collider (bounds are wider than the water)");
            }

            // (a) The coarse tiles alone: the weather's readers and the lamp guard off, so only the GI asks (a drying ground
            // stops asking once the wetness is off).
            snowOn.SetSerializedValue("false"); wetOn.SetSerializedValue("false");
            guardF.SetValue(lampSh, false);
            yield return WaitFor(() => FcCall("ModeOf", cam) == "coarse", 30f);
            yield return FcSettle(cam);
            var keepA = FcKeepers(cam);
            Check("field-cost (a): only the GI's sky visibility asks, for the coarse tiles (the snow, wet ground and lamp guard off)",
                  keepA == "SkyVisibility coarse" && FcCall("ModeOf", cam) == "coarse" && !OccOn(cam),
                  $"{keepA}; mode {FcCall("ModeOf", cam)}; readers {(OccOn(cam) ? "on" : "off")}");
            var a = new FcRun();
            yield return FcSample(a, cam, 10f);
            FcLog("(a) coarse only, still", a, cam);

            // (b) The whole field, still, once it has filled: some fine tiles are redrawn for their age (8 s, as the refresh
            // bucket lets them).
            OccSet("ForceKeep", true);
            yield return FcSettle(cam);
            yield return Wait(1f);
            var bb = new FcRun();
            yield return FcSample(bb, cam, 12f);
            FcLog("(b) the whole field, still", bb, cam);
            OccSet("ForceKeep", false);

            // (b2) The lamp guard's own request, at night (the lamps lit): fine tiles round its lights only.
            guardF.SetValue(lampSh, true);
            yield return SetTimeAndWait(210f);
            yield return WaitFor(() => FcCall("ModeOf", cam).StartsWith("near"), 10f);
            yield return FcSettle(cam);
            string modeB2 = FcCall("ModeOf", cam);
            Check("field-cost (b2): at night the lamp guard asks for the fine tiles round its lights, not the whole field",
                  modeB2.StartsWith("near"), $"mode {modeB2}; {FcKeepers(cam)}; {OccGet<int>("WantedFine")} fine tiles wanted (the whole field: about 25)");
            var b2 = new FcRun();
            yield return FcSample(b2, cam, 10f);
            FcLog("(b2) the lamp guard alone, still at night", b2, cam);
            yield return SetTimeAndWait(90f);
            snowOn.SetSerializedValue(snowWas); wetOn.SetSerializedValue(wetWas);
            yield return Wait(2f);
            Info($"field-cost: everything as set again: {FcKeepers(cam)}; mode {FcCall("ModeOf", cam)}");

            // (d) The camera jumped from the village to the city with the whole field, the city's chunks held loaded first. The
            // city hasn't been near a camera yet, so its fine tiles are drawn from nothing.
            yield return FcHoldChunks(new[] { city.Eye }, 150f, holders);
            OccSet("ForceKeep", true);
            yield return Pin(village.Eye, village.Look);
            yield return FcSettle(cam);
            yield return Wait(2f);
            var d = new FcRun();
            int own = -1, fine = -1, coarse = -1, frame = 0;
            float fineAt = -1f;
            bool staleOn = false;
            _occF.GetType().GetMethod("ResetCosts").Invoke(_occF, null);
            _focusGo.transform.SetPositionAndRotation(city.Eye, Quaternion.LookRotation(city.Look - city.Eye, Vector3.up));
            float jump = Vector3.Distance(village.Eye, city.Eye), jumpedAt = Time.unscaledTime;
            for (float t = 0f; t < 25f; t += Time.unscaledDeltaTime)
            {
                yield return null;
                frame++;
                d.Ms.Add(OccGet<double>("LastUpdateMs"));
                d.Pieces.Add(OccGet<int>("LastPieces"));
                d.Tiles.Add(OccGet<int>("LastTiles"));
                bool on = OccOn(cam);
                if (own < 0) { if (on) own = frame; }
                else if (!on) staleOn = true;   // it went off again
                if (fine < 0 && OccGet<int>("MissingFine") == 0 && own > 0) { fine = frame; fineAt = Time.unscaledTime - jumpedAt; }
                if (coarse < 0 && OccGet<int>("MissingCoarse") == 0) coarse = frame;
                if (own > 0 && fine > 0 && coarse > 0 && frame > Math.Max(fine, coarse) + 60) break;
            }
            d.Report = FcCall("CostReport");
            FcLog($"(d) the whole field, jumped {jump:0} m", d, cam);
            Info($"field-cost (d): its own tile in at frame {own} (1: it was drawn before), every fine tile at {fine} ({fineAt:0.0} s), " +
                 $"every coarse tile at {coarse} ({frame} frames sampled)");
            Check("field-cost (d): after the jump the readers come on with the camera's own tile and stay on", own > 0 && !staleOn,
                  $"own tile at frame {own}{(staleOn ? ", then off again" : "")}");
            Check("field-cost (d): the camera's own tile is in within 30 frames of the jump", own > 0 && own <= 30, $"frame {own}");
            Check("field-cost (d): every fine tile round it within 10 s of the jump", fine > 0 && fineAt <= 10f, fine > 0 ? $"frame {fine}, {fineAt:0.0} s" : "not filled in 25 s");

            // (c) Flying at 60 m/s for 20 s with the whole field, the chunks along the way held loaded.
            var dir = new Vector3(city.Eye.x - village.Eye.x, 0f, city.Eye.z - village.Eye.z).normalized;
            var f0 = new Vector3(village.Eye.x, 110f, village.Eye.z) - dir * 300f;
            var f1 = f0 + dir * 1200f;
            var path = Enumerable.Range(0, 49).Select(i => Vector3.Lerp(f0, f1, i / 48f)).ToList();
            yield return FcHoldChunks(path, 50f, holders);
            yield return Pin(f0, f0 + dir * 100f + Vector3.down * 40f);
            yield return FcSettle(cam);
            var c = new FcRun();
            int drawn0 = OccGet<int>("NewDrawn");
            yield return FcSample(c, cam, 20f, f =>
            {
                if (!_focusGo) return;
                _focusGo.transform.SetPositionAndRotation(Vector3.Lerp(f0, f1, f), Quaternion.LookRotation(dir + Vector3.down * 0.4f, Vector3.up));
            });
            FcLog($"(c) the whole field, flying {Vector3.Distance(f0, f1):0} m in 20 s", c, cam);
            Info($"field-cost (c): {OccGet<int>("NewDrawn") - drawn0} new tiles drawn on the way; at the end missing fine {OccGet<int>("MissingFine")}, coarse {OccGet<int>("MissingCoarse")}");
            OccSet("ForceKeep", false);
            Unpin();

            // The goals.
            Check($"field-cost (a) coarse only, still: no frame over {FcWorst} ms, mean under {FcStill} ms", a.Worst <= FcWorst && a.Mean < FcStill, a.Text);
            Check($"field-cost (b) the whole field, still: no frame over {FcWorst} ms, mean under {FcStill} ms", bb.Worst <= FcWorst && bb.Mean < FcStill, bb.Text);
            Check($"field-cost (b2) the lamp guard alone, still: no frame over {FcWorst} ms, mean under {FcStill} ms", b2.Worst <= FcWorst && b2.Mean < FcStill, b2.Text);
            Check($"field-cost (c) the whole field, flying at 60 m/s: no frame over {FcWorst} ms, mean under {FcFlying} ms", c.Worst <= FcWorst && c.Mean < FcFlying, c.Text);
            Check($"field-cost (d) the whole field, after a jump: no frame over {FcWorst} ms", d.Worst <= FcWorst, d.Text);
        }
    }
}
