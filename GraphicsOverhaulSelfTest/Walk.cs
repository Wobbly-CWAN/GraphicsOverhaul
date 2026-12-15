// Graphics Overhaul self-test, mode walk: the owner plays at their own pace and steps through scenarios ("i want a test in
// which i can walk through different scenarios by pressing a key (e.g. F9), but i play at my own pace to see how it feels
// when i play it"). No checks, no camera pins; the player moves freely. Keys:
//   F9 the next scenario, F10 the one before (each sets the time and the weather, and jumps the sky to that weather);
//   F7 the lighting: the physical model (with the linear path) or today's;
//   F11 the clock: frozen at the scenario's time, or running at the game's speed;
//   F8 a marked picture, with the view, weather, mood and time in the log (so a frame can be rebuilt).
// The label at the top says where you are and fades after a few seconds. The run ends when the game is closed.
using System;
using System.Collections;
using System.Linq;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private enum WalkSky { Clear, Fog, Light, Storm }

        private sealed class WalkScene
        {
            public readonly string Name; public readonly float Time; public readonly WalkSky Sky;
            public WalkScene(string name, float time, WalkSky sky) { Name = name; Time = time; Sky = sky; }
        }

        // Times: the sun's elevation is the time for 0 to 90, 180 minus it for 90 to 180; at night the moon is opposite.
        private static readonly WalkScene[] WalkScenes =
        {
            new WalkScene("clear morning (sun 20 degrees up)", 20f, WalkSky.Clear),
            new WalkScene("clear noon", 90f, WalkSky.Clear),
            new WalkScene("clear golden hour (sun 6 degrees up)", 174f, WalkSky.Clear),
            new WalkScene("clear dusk (sun 4 degrees down)", 184f, WalkSky.Clear),
            new WalkScene("clear night (moon 45 degrees up)", 225f, WalkSky.Clear),
            new WalkScene("fog, morning", 30f, WalkSky.Fog),
            new WalkScene("light rain or snow, noon", 90f, WalkSky.Light),
            new WalkScene("light rain or snow, night", 225f, WalkSky.Light),
            new WalkScene("storm, afternoon", 130f, WalkSky.Storm),
            new WalkScene("storm, dusk", 184f, WalkSky.Storm),
            new WalkScene("storm, night", 225f, WalkSky.Storm),
        };

        private IEnumerator Walk()
        {
            _withLook = false;
            if (!UnitySingleton<WeatherSystem>.InstanceExists) { Info("walk: no weather system here; scenarios set the time only"); }
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            var ws = UnitySingleton<WeatherSystem>.InstanceExists ? UnitySingleton<WeatherSystem>.Instance : null;
            var all = ws?.GetAllWeatherData() ?? new WeatherData[0];
            int Find(WalkSky s)
            {
                switch (s)
                {
                    case WalkSky.Clear: return Array.FindIndex(all, w => w?.data != null && w.data.fogEndDistance > 1000f && w.data.rainState == WeatherIntensity.None && !w.data.bIsStorm);
                    case WalkSky.Fog: return Array.FindIndex(all, w => w?.data != null && w.data.fogEndDistance <= 600f && w.data.rainState == WeatherIntensity.None && !w.data.bIsStorm);
                    case WalkSky.Light: return Array.FindIndex(all, w => w?.data != null && w.data.rainState == WeatherIntensity.Light && !w.data.bIsStorm);
                    default: return Array.FindIndex(all, w => w?.data != null && w.data.bIsStorm);
                }
            }
            for (int i = 0; i < all.Length; i++)
                if (all[i]?.data != null)
                    Info($"walk: weather {i}: fog end {all[i].data.fogEndDistance:0}, rain {all[i].data.rainState}, storm {all[i].data.bIsStorm}");

            bool physical = _light1d != null;
            void ApplyLighting()
            {
                if (_light1d == null) return;
                LightSet("Linear", physical);
                LightSet("Physical", physical);
            }
            ApplyLighting();
            _restore.Add(() => { if (_light1d != null) { LightSet("Physical", false); LightSet("Linear", false); } if (clouds != null) Force(clouds, null); });
            FreezeClock();
            bool frozen = true;

            string Lighting() => _light1d == null ? "" : physical ? "lighting: physical" : "lighting: today's";
            float labelUntil = 0f;
            void Say(string text, float secs = 6f) { _judgeLabel = text; labelUntil = UnityEngine.Time.unscaledTime + secs; Info($"walk: {text}"); }

            int at = -1, mark = 1;
            Say("WALK: F9 next scenario, F10 back, F7 lighting, F11 clock, F8 picture", 12f);
            for (; ; )
            {
                yield return null;
                if (_judgeLabel != null && UnityEngine.Time.unscaledTime > labelUntil) _judgeLabel = null;
                int step = Input.GetKeyDown(KeyCode.F9) ? 1 : Input.GetKeyDown(KeyCode.F10) ? -1 : 0;
                if (step != 0)
                {
                    at = ((at < 0 && step < 0 ? 0 : at + step) % WalkScenes.Length + WalkScenes.Length) % WalkScenes.Length;
                    var sc = WalkScenes[at];
                    int wi = Find(sc.Sky);
                    if (ws != null && wi >= 0) ws.ServerSetWeatherByIndex(wi, true);
                    if (!frozen) { FreezeClock(); frozen = true; }
                    SetTime(sc.Time);
                    if (clouds != null) { Force(clouds, null); clouds.GetType().GetMethod("Snap")?.Invoke(clouds, null); }
                    Say($"{at + 1}/{WalkScenes.Length}: {sc.Name}{(wi < 0 && ws != null ? " (no such weather here)" : "")}   {Lighting()}");
                    continue;
                }
                if (Input.GetKeyDown(KeyCode.F7) && _light1d != null)
                {
                    physical = !physical;
                    ApplyLighting();
                    Say(Lighting());
                    continue;
                }
                if (Input.GetKeyDown(KeyCode.F11))
                {
                    var cycle = DayNightCycle.InstanceExists ? DayNightCycle.Instance : null;
                    if (cycle && _speed0 != null)
                    {
                        frozen = !frozen;
                        cycle.SetSpeed(frozen ? 0f : _speed0.Value);
                        Say(frozen ? "clock frozen" : "clock running");
                    }
                    continue;
                }
                if (Input.GetKeyDown(KeyCode.F8))
                {
                    if (_judgeLabel != null) { _judgeLabel = null; yield return Frames(2); }
                    string name = $"walk{mark++:00}";
                    if (clouds != null)
                    {
                        LogCamera(clouds, name);
                        var t = clouds.GetType();
                        Info($"walk {name}: scenario {(at >= 0 ? WalkScenes[at].Name : "none")}, {Lighting()}, weather {t.GetProperty("Weather")?.GetValue(clouds)} mood {t.GetProperty("MoodKind")?.GetValue(clouds)}: {t.GetProperty("Mood")?.GetValue(clouds)} time of day {ModTime.TimeOfDay:0.00}");
                    }
                    yield return Shot(name);
                    Say($"picture {name} saved");
                }
            }
        }
    }
}
