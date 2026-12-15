// Graphics Overhaul self-test, mode pass-order: the order of the mod's own command buffers at AfterGBuffer, BeforeReflections and
// AfterLighting on each camera (PassOrder.cs). With the wet ground, fresh snow, the screen-space GI and the wet reflections all
// on, then with the wet reflections off and on, the GI off and on, then with a second player joined, each camera's buffers
// at those events are listed and checked:
//   AfterGBuffer:      snow buildup
//   BeforeReflections: fresh snow, wetness, GTAO
//   AfterLighting:     SSGI, wet reflections, linear encode
// Buffers that aren't the mod's ("GO ..." test buffers, Unity's, the game's) are left out of the order check, but the mod's
// buffers must come after the game's. A buffer a pass hasn't created yet (it doesn't run here) is skipped, not failed.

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
        private static readonly (CameraEvent E, string[] Order)[] PassOrderWanted =
        {
            (CameraEvent.AfterGBuffer, new[] { "GraphicsOverhaul snow buildup" }),
            (CameraEvent.BeforeReflections, new[] { "GraphicsOverhaul fresh snow", "GraphicsOverhaul wetness", "GraphicsOverhaul GTAO" }),
            (CameraEvent.AfterLighting, new[] { "GraphicsOverhaul SSGI", "GraphicsOverhaul wet reflections", "GraphicsOverhaul linear encode" }),
        };

        private void PassOrderCheck(string stage)
        {
            var cams = ModCameras.All.ToList();
            Check($"pass-order {stage}: there are cameras", cams.Count > 0);
            foreach (var mc in cams)
            {
                var cam = mc.Camera;
                if (!cam) continue;
                foreach (var (e, order) in PassOrderWanted)
                {
                    var names = cam.GetCommandBuffers(e).Select(cb => cb.name).ToArray();
                    Info($"pass-order {stage}: camera {mc.LocalPlayerId} {e}: {string.Join(" | ", names)}");
                    var mine = names.Where(n => n.StartsWith("GraphicsOverhaul ", StringComparison.Ordinal) && !n.Contains("selftest")).ToArray();
                    var expect = order.Where(n => mine.Contains(n)).ToArray();
                    foreach (var n in order.Where(n => !mine.Contains(n))) Info($"pass-order {stage}: camera {mc.LocalPlayerId} {e}: '{n}' isn't there (its pass hasn't run here)");
                    Check($"pass-order {stage}: camera {mc.LocalPlayerId} {e}: the mod's buffers are in rank order",
                          mine.SequenceEqual(expect), string.Join(" | ", names));
                    int firstMine = Array.FindIndex(names, n => mine.Contains(n));
                    var foreign = names.Select((n, i) => (n, i)).Where(x => !mine.Contains(x.n) && !x.n.StartsWith("GO ", StringComparison.Ordinal) && !x.n.Contains("selftest")).ToList();
                    Check($"pass-order {stage}: camera {mc.LocalPlayerId} {e}: no foreign buffer after the mod's",
                          firstMine < 0 || foreign.All(x => x.i < firstMine), string.Join(" | ", names));
                }
            }
        }

        private IEnumerator PassOrderTest()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var wet = ModField("_wet");
            var snow = ModField("_snow");
            var preset = ModConfig("Quality", "Preset");
            var wetOn = ModConfig("Weather", "Wetness");
            var snowOn = ModConfig("Weather", "FreshSnow");
            var refl = ModConfig("Weather", "WetReflections");
            var ssgi = ModConfig("Lighting", "ScreenSpaceGI");
            var ao = ModConfig("Lighting", "AmbientOcclusion");
            bool loaded = wet != null && snow != null && preset != null && wetOn != null && snowOn != null && refl != null && ssgi != null && ao != null;
            Check("pass-order: the mod is loaded with its wetness, snow and settings", loaded);
            if (!loaded) yield break;
            var cfgs = new[] { preset, wetOn, snowOn, refl, ssgi, ao };
            var was = cfgs.Select(c => c.GetSerializedValue()).ToArray();
            _restore.Add(() => { for (int i = cfgs.Length - 1; i >= 0; i--) cfgs[i].SetSerializedValue(was[i]); });
            var W = wet.GetType();
            var S = snow.GetType();
            _restore.Add(() => { W.GetField("ForceLevel").SetValue(wet, -1f); S.GetField("ForceCover").SetValue(snow, -1f); });

            preset.SetSerializedValue("Custom");
            wetOn.SetSerializedValue("true");
            snowOn.SetSerializedValue("true");
            refl.SetSerializedValue("Medium");
            ssgi.SetSerializedValue("Medium");
            ao.SetSerializedValue("Medium");
            W.GetField("ForceLevel").SetValue(wet, 1f);
            S.GetField("ForceCover").SetValue(snow, 1f);

            yield return ClearWeather();
            var view = IslandSpots[0];
            yield return MoveTo(view.Stand);
            yield return Pin(view.Eye, view.Look);
            yield return SetTimeAndWait(90f);
            yield return Wait(3f);
            PassOrderCheck("all on");
            {
                var fixes = Type.GetType("GraphicsOverhaul.PassOrder, GraphicsOverhaul")?.GetProperty("Fixes");
                int f0 = (int)(fixes?.GetValue(null) ?? -1);
                yield return Frames(120);
                int f1 = (int)(fixes?.GetValue(null) ?? -1);
                Check("pass-order: once settled, nothing is reordered (no fixes in 120 frames)", fixes != null && f1 == f0, $"{f1 - f0} fixes");
            }

            refl.SetSerializedValue("Off");
            yield return Wait(1f);
            PassOrderCheck("wet reflections off");
            refl.SetSerializedValue("Medium");
            yield return Wait(1f);
            PassOrderCheck("wet reflections on again");

            ssgi.SetSerializedValue("Off");
            yield return Wait(1f);
            PassOrderCheck("GI off");
            ssgi.SetSerializedValue("Medium");
            yield return Wait(1f);
            PassOrderCheck("GI on again");

            var joined = new Outcome();
            yield return JoinSecondPlayer(joined);
            Check("pass-order: a second local player joins", joined.Ok, Rects());
            if (joined.Ok)
            {
                yield return Pin(view.Eye, view.Look);
                yield return Wait(3f);
                Check("pass-order: both cameras are the mod's", ModCameras.All.Count == 2, $"{ModCameras.All.Count}");
                PassOrderCheck("two players");
            }
        }
    }
}
