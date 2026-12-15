// Graphics Overhaul self-test, mode walk: the owner plays at their own pace and picks scenarios from a menu ("making like a
// menu (cheapest renderer you can get, like imgui) where i press F9 to open menu, then 1-9 to select scenarios would be great
// so i can test other scenarios we tested earlier too, like lighting scenarios etc."). No checks, no camera pins.
// Keys: F9 opens and closes the menu; in it 1 to 9 pick, 0 or Backspace go back; F8 saves a marked picture (the view,
// weather, mood and time go to the log, so a frame can be rebuilt). Picks that change the view (a time, a weather, a sky, a
// place, a scenario) close the menu; settings stay open so they can be flipped back and forth. The run ends when the game
// is closed.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private sealed class WalkItem
        {
            public string Label; public Action Do; public Func<string> State; public Func<List<WalkItem>> Sub; public bool Close;
        }

        private bool _walkOpen;
        private string _walkTitle;
        private List<WalkItem> _walkPage;
        private readonly Stack<(string, List<WalkItem>)> _walkBack = new Stack<(string, List<WalkItem>)>();
        private GUIStyle _walkStyle, _walkHead;
        private string _walkScene = "none";

        /// <summary>Drawn from OnGUI (Judge.cs): the menu, when open.</summary>
        private void WalkGui()
        {
            if (!_walkOpen || _walkPage == null) return;
            if (_walkStyle == null)
            {
                _walkStyle = new GUIStyle(GUI.skin.label) { fontSize = 22, normal = { textColor = Color.white } };
                _walkHead = new GUIStyle(_walkStyle) { fontSize = 26, fontStyle = FontStyle.Bold };
            }
            var lines = new List<string>();
            for (int i = 0; i < _walkPage.Count && i < 9; i++)
            {
                var it = _walkPage[i];
                string st = it.State?.Invoke();
                lines.Add($"{i + 1}  {it.Label}{(it.Sub != null ? "  >" : "")}{(string.IsNullOrEmpty(st) ? "" : $"   [{st}]")}");
            }
            lines.Add(_walkBack.Count > 0 ? "0  back" : "0  close        (F9 closes, F8 picture)");
            float w = Mathf.Max(_walkHead.CalcSize(new GUIContent(_walkTitle)).x, lines.Max(l => _walkStyle.CalcSize(new GUIContent(l)).x)) + 40;
            float h = 50 + lines.Count * 30 + 16;
            GUI.color = new Color(0, 0, 0, 0.72f);
            GUI.DrawTexture(new Rect(20, 110, w, h), Texture2D.whiteTexture);
            GUI.color = Color.white;
            GUI.Label(new Rect(36, 118, w, 36), _walkTitle, _walkHead);
            for (int i = 0; i < lines.Count; i++) GUI.Label(new Rect(36, 160 + i * 30, w, 30), lines[i], _walkStyle);
        }

        private IEnumerator Walk()
        {
            _withLook = false;
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            var meter = ModField("_meter");
            var wet = ModField("_wet");
            var snow = ModField("_snow");
            var ws = UnitySingleton<WeatherSystem>.InstanceExists ? UnitySingleton<WeatherSystem>.Instance : null;
            var all = ws?.GetAllWeatherData() ?? new WeatherData[0];
            for (int i = 0; i < all.Length; i++)
                if (all[i]?.data != null)
                    Info($"walk: weather {i}: fog end {all[i].data.fogEndDistance:0}, rain {all[i].data.rainState}, storm {all[i].data.bIsStorm}");
            bool winter = ws != null && ws.GetDefaultRainingType() == WeatherRainingType.Snow;
            int FindWeather(string kind)
            {
                switch (kind)
                {
                    case "clear": return Array.FindIndex(all, w => w?.data != null && w.data.fogEndDistance > 1000f && w.data.rainState == WeatherIntensity.None && !w.data.bIsStorm);
                    case "light fog": return Array.FindIndex(all, w => w?.data != null && w.data.fogEndDistance > 600f && w.data.fogEndDistance <= 1000f && w.data.rainState == WeatherIntensity.None && !w.data.bIsStorm);
                    case "heavy fog": return Array.FindIndex(all, w => w?.data != null && w.data.fogEndDistance <= 600f && w.data.rainState == WeatherIntensity.None && !w.data.bIsStorm);
                    case "light": return Array.FindIndex(all, w => w?.data != null && w.data.rainState == WeatherIntensity.Light && !w.data.bIsStorm);
                    default: return Array.FindIndex(all, w => w?.data != null && w.data.bIsStorm);
                }
            }

            // The lighting starts on the physical model (the owner's pick, D70), which the menu can flip.
            bool physical = _light1d != null;
            void ApplyLighting() { if (_light1d != null) { LightSet("Linear", physical); LightSet("Physical", physical); } }
            ApplyLighting();
            var configs = new List<(ConfigEntryBase E, string Was)>();
            ConfigEntryBase Cfg(string sec, string key)
            {
                var e = ModConfig(sec, key);
                if (e != null && !configs.Any(c => c.E == e)) configs.Add((e, e.GetSerializedValue()));
                return e;
            }
            float? wetForced = null, coverForced = null;
            _restore.Add(() =>
            {
                if (_light1d != null) { LightSet("Physical", false); LightSet("Linear", false); }
                if (clouds != null) { Force(clouds, null); HoldKind(clouds, "auto"); }
                if (wet != null) wet.GetType().GetField("ForceLevel")?.SetValue(wet, 0f);
                if (snow != null) snow.GetType().GetField("ForceCover")?.SetValue(snow, -1f);
                foreach (var c in configs) c.E.SetSerializedValue(c.Was);
            });
            FreezeClock();
            bool frozen = true;
            float labelUntil = 0f;
            void Say(string text, float secs = 5f) { _judgeLabel = text; labelUntil = Time.unscaledTime + secs; Info($"walk: {text}"); }

            // Scenarios jump straight to their weather (instant); the weather page changes it the way the game does, over its
            // own transition, unless "instant" is on (the owner saw a blizzard end at once: the menu was snapping it).
            bool instantWeather = false;
            void SetWeather(string kind, bool instant = true)
            {
                int wi = FindWeather(kind);
                if (ws == null || wi < 0) { Say($"no {kind} weather here"); return; }
                ws.ServerSetWeatherByIndex(wi, instant);
                if (clouds != null) { Force(clouds, null); if (instant) clouds.GetType().GetMethod("Snap")?.Invoke(clouds, null); }
                Say(instant ? $"weather: {kind} (at once)" : $"weather: {kind} (changing gradually)");
            }
            void At(float t) { if (!frozen) { FreezeClock(); frozen = true; } var c = DayNightCycle.InstanceExists ? DayNightCycle.Instance : null; if (c) c.SetSpeed(0f); SetTime(t); }
            void Go(Spot s) => StartCoroutine(MoveTo(s.Interior ? Floor(s) : s.Stand, ground: !s.Interior));
            // An interior's stand is where its ambient area is, which may be under the floor (the museum's put the player
            // under the map). So look for a floor near it: rays down from heights above the stand, keeping the lowest hit
            // with 2 m of headroom (a ray from above the roof lands on the roof, which has open sky above it, so also no roof
            // within 30 m over it: that's inside).
            Vector3 Floor(Spot s)
            {
                const int mask = ~((1 << 2) | (1 << 5));   // not Ignore Raycast, not UI
                Vector3? best = null;
                for (float h = 0.5f; h <= 30f; h += 1f)
                {
                    var from = new Vector3(s.Stand.x, s.Stand.y + h, s.Stand.z);
                    if (!Physics.Raycast(from, Vector3.down, out var hit, h + 6f, mask, QueryTriggerInteraction.Ignore)) continue;
                    if (hit.rigidbody && !hit.rigidbody.isKinematic) continue;
                    var p = hit.point + Vector3.up * 0.1f;
                    if (Physics.Raycast(p, Vector3.up, 2f, mask, QueryTriggerInteraction.Ignore)) continue;           // no headroom
                    if (!Physics.Raycast(p + Vector3.up * 2f, Vector3.up, 30f, mask, QueryTriggerInteraction.Ignore)) continue;   // open sky: a roof
                    if (best == null || p.y < best.Value.y) best = p;
                }
                if (best == null) { Say($"{s.Name}: no floor found near its stand"); return s.Stand; }
                return best.Value + Vector3.up * 0.4f;
            }
            string Cycle(string sec, string key)
            {
                var e = Cfg(sec, key);
                if (e == null) return "missing";
                var names = e.SettingType.IsEnum ? Enum.GetNames(e.SettingType) : new[] { "true", "false" };
                string now = e.GetSerializedValue();
                int i = Array.FindIndex(names, n => n.Equals(now, StringComparison.OrdinalIgnoreCase));
                e.SetSerializedValue(names[(i + 1) % names.Length]);
                return e.GetSerializedValue();
            }
            string Show(string sec, string key) => ModConfig(sec, key)?.GetSerializedValue() ?? "missing";
            WalkItem Setting(string label, string sec, string key) =>
                new WalkItem { Label = label, State = () => Show(sec, key), Do = () => Say($"{label}: {Cycle(sec, key)}") };
            WalkItem Pick(string label, Action a) => new WalkItem { Label = label, Do = () => { a(); _walkScene = label; Say(label); }, Close = true };

            List<WalkItem> Times() => new List<WalkItem>
            {
                Pick("sunrise (sun 3 degrees up)", () => At(3f)),
                Pick("morning (sun 20 degrees up)", () => At(20f)),
                Pick("noon", () => At(90f)),
                Pick("afternoon", () => At(130f)),
                Pick("golden hour (sun 6 degrees up)", () => At(174f)),
                Pick("sunset (sun 2 degrees up)", () => At(178f)),
                Pick("dusk (sun 4 degrees down)", () => At(184f)),
                Pick("night, moon low (20 degrees up)", () => At(200f)),
                Pick("night, moon high", () => At(270f)),
            };
            List<WalkItem> Weathers() => new List<WalkItem>
            {
                Pick("clear", () => SetWeather("clear", instantWeather)),
                Pick("light fog", () => SetWeather("light fog", instantWeather)),
                Pick("heavy fog", () => SetWeather("heavy fog", instantWeather)),
                Pick(winter ? "light snow" : "light rain", () => SetWeather("light", instantWeather)),
                Pick(winter ? "snow storm" : "storm", () => SetWeather("storm", instantWeather)),
                new WalkItem { Label = "change at once", State = () => instantWeather ? "on" : "off (gradual)", Do = () => instantWeather = !instantWeather },
            };
            List<WalkItem> Skies() => new[] { "clear", "fair-weather cumulus", "scattered cumulus", "towering cumulus", "mostly cloudy", "high overcast", "hazy overcast", "fog overcast" }
                .Select(k => Pick($"sky: {k}", () => { if (clouds != null) { HoldKind(clouds, k); clouds.GetType().GetMethod("Snap")?.Invoke(clouds, null); } }))
                .Append(Pick("sky: the weather's own", () => { if (clouds != null) HoldKind(clouds, "auto"); })).ToList();
            // Nine places: the island spots without "street" (the village's stand) and "paradise" (the sea's), the sea, the interiors.
            List<WalkItem> Places() => IslandSpots.Where(p => p.Name != "street" && p.Name != "paradise").Append(SkySpots[1]).Concat(InteriorSpots).Take(9)
                .Select(p => Pick($"go to {p.Name}", () => Go(p))).ToList();
            List<WalkItem> Lightings() => new List<WalkItem>
            {
                new WalkItem { Label = "lighting model", State = () => physical ? "physical" : "today's", Do = () => { physical = !physical; ApplyLighting(); Say(physical ? "lighting: physical" : "lighting: today's"); } },
                new WalkItem { Label = "night darkness S (stops under noon)", State = () => _light1d == null ? "" : $"{(float)_light1d.GetType().GetField("NightStops").GetValue(_light1d):0.0}",
                    Do = () => { if (_light1d == null) return; float s = (float)_light1d.GetType().GetField("NightStops").GetValue(_light1d); s = s >= 6.6f ? 4.7f : s + 1f; LightSet("NightStops", s); Say($"night S {s:0.0}"); } },
                new WalkItem { Label = "auto exposure", State = () => meter == null ? "missing" : (bool)meter.GetType().GetField("Say").GetValue(meter) ? "on" : "off",
                    Do = () => { if (meter == null) return; var f = meter.GetType().GetField("Say"); f.SetValue(meter, !(bool)f.GetValue(meter)); Say($"auto exposure {((bool)f.GetValue(meter) ? "on" : "off")}"); } },
                Setting("ambient occlusion", "Lighting", "AmbientOcclusion"),
                Setting("lamp shadows", "Lighting", "LampShadows"),
                Setting("bloom", "Lighting", "Bloom"),
                Setting("cloud shadows", "Lighting", "CloudShadows"),
                Setting("sky capture", "Lighting", "SkyCapture"),
                Setting("the mod's lighting", "Lighting", "Enabled"),
            };
            List<WalkItem> WeatherFx() => new List<WalkItem>
            {
                Setting("rain and snow", "Weather", "Precipitation"),
                Setting("wet ground", "Weather", "Wetness"),
                Setting("fresh snow", "Weather", "FreshSnow"),
                new WalkItem { Label = "force wet ground", State = () => wetForced == null ? "auto" : $"{wetForced:0.0}",
                    Do = () => { wetForced = wetForced == null ? 0.5f : wetForced < 0.9f ? 1f : (float?)null; wet?.GetType().GetField("ForceLevel")?.SetValue(wet, wetForced ?? 0f); Say($"wet ground {(wetForced == null ? "auto" : $"{wetForced:0.0}")}"); } },
                new WalkItem { Label = "force fresh snow cover", State = () => coverForced == null ? "auto" : $"{coverForced:0.0}",
                    Do = () => { coverForced = coverForced == null ? 1f : (float?)null; snow?.GetType().GetField("ForceCover")?.SetValue(snow, coverForced ?? -1f); Say($"snow cover {(coverForced == null ? "auto" : "full")}"); } },
                Setting("weather sounds follow the sky", "Weather", "SoundsFollowSky"),
                Setting("clouds", "Clouds", "Enabled"),
                Setting("cloud quality", "Clouds", "Quality"),
            };
            // Combinations from earlier test runs.
            List<WalkItem> Scenarios() => new List<WalkItem>
            {
                Pick("night village, moon 30 up (call 7)", () => { SetWeather("clear"); At(210f); Go(IslandSpots[0]); }),
                Pick("dusk village (call 7's dusk row)", () => { SetWeather("clear"); At(184f); Go(IslandSpots[0]); }),
                Pick("lamp shadows: the night street", () => { SetWeather("clear"); At(210f); Go(IslandSpots[1]); }),
                Pick("storm in the city", () => { SetWeather("storm"); At(120f); Go(IslandSpots[2]); }),
                Pick("rain at night in the village", () => { SetWeather("light"); At(225f); Go(IslandSpots[0]); }),
                Pick("blizzard on the snow mountain", () => { SetWeather("storm"); At(100f); Go(IslandSpots[4]); }),
                Pick("sea at sunset", () => { SetWeather("clear"); At(178f); Go(SkySpots[1]); }),
                Pick("jungle at golden hour", () => { SetWeather("clear"); At(174f); Go(IslandSpots[3]); }),
                Pick("fog at dawn on the farm", () => { SetWeather("heavy fog"); At(8f); Go(IslandSpots[5]); }),
            };
            List<WalkItem> Clock() => new List<WalkItem>
            {
                new WalkItem { Label = "clock", State = () => frozen ? "frozen" : "running", Do = () =>
                {
                    var c = DayNightCycle.InstanceExists ? DayNightCycle.Instance : null;
                    if (!c || _speed0 == null) return;
                    frozen = !frozen; c.SetSpeed(frozen ? 0f : _speed0.Value); Say(frozen ? "clock frozen" : "clock running");
                } },
                new WalkItem { Label = "fast clock (20x, to watch a day go by)", Do = () => { var c = DayNightCycle.InstanceExists ? DayNightCycle.Instance : null; if (!c || _speed0 == null) return; frozen = false; c.SetSpeed(_speed0.Value * 20f); Say("clock 20x"); } },
                new WalkItem { Label = "an hour later", Do = () => { At(ModTime.TimeOfDay + 15f); Say($"time {ModTime.TimeOfDay:0}"); } },
                new WalkItem { Label = "an hour earlier", Do = () => { At(ModTime.TimeOfDay - 15f + 360f); Say($"time {ModTime.TimeOfDay:0}"); } },
            };
            var main = new List<WalkItem>
            {
                new WalkItem { Label = "scenarios from earlier tests", Sub = Scenarios },
                new WalkItem { Label = "time of day", Sub = Times },
                new WalkItem { Label = "weather", Sub = Weathers },
                new WalkItem { Label = "kind of sky (clouds)", Sub = Skies },
                new WalkItem { Label = "places", Sub = Places },
                new WalkItem { Label = "lighting", Sub = Lightings },
                new WalkItem { Label = "rain, snow, wet ground, clouds", Sub = WeatherFx },
                new WalkItem { Label = "clock", Sub = Clock },
            };
            void Open(string title, List<WalkItem> page) { _walkTitle = title; _walkPage = page; _walkOpen = true; }

            int mark = 1;
            Say("WALK: F9 opens the menu (1 to 9 pick, 0 back), F8 saves a picture", 12f);
            for (; ; )
            {
                yield return null;
                if (_judgeLabel != null && Time.unscaledTime > labelUntil) _judgeLabel = null;
                if (Input.GetKeyDown(KeyCode.F9))
                {
                    if (_walkOpen) { _walkOpen = false; _walkBack.Clear(); }
                    else Open("Graphics Overhaul test menu", main);
                    continue;
                }
                if (_walkOpen)
                {
                    int pick = -1;
                    for (int k = 0; k <= 9; k++)
                        if (Input.GetKeyDown(KeyCode.Alpha0 + k) || Input.GetKeyDown(KeyCode.Keypad0 + k)) pick = k;
                    if (Input.GetKeyDown(KeyCode.Backspace)) pick = 0;
                    if (pick == 0)
                    {
                        if (_walkBack.Count > 0) { var (t, p) = _walkBack.Pop(); _walkTitle = t; _walkPage = p; }
                        else _walkOpen = false;
                    }
                    else if (pick > 0 && pick <= _walkPage.Count)
                    {
                        var it = _walkPage[pick - 1];
                        if (it.Sub != null) { _walkBack.Push((_walkTitle, _walkPage)); _walkTitle = it.Label; _walkPage = it.Sub(); }
                        else
                        {
                            try { it.Do?.Invoke(); } catch (Exception e) { Say($"{it.Label}: failed ({e.GetBaseException().Message})"); }
                            if (it.Close) { _walkOpen = false; _walkBack.Clear(); }
                        }
                    }
                }
                if (Input.GetKeyDown(KeyCode.F8))
                {
                    bool was = _walkOpen;
                    _walkOpen = false;
                    if (_judgeLabel != null) _judgeLabel = null;
                    yield return Frames(2);
                    string name = $"walk{mark++:00}";
                    if (clouds != null)
                    {
                        LogCamera(clouds, name);
                        var t = clouds.GetType();
                        Info($"walk {name}: scenario {_walkScene}, {(physical ? "physical" : "today's")} lighting, weather {t.GetProperty("Weather")?.GetValue(clouds)} mood {t.GetProperty("MoodKind")?.GetValue(clouds)}: {t.GetProperty("Mood")?.GetValue(clouds)} time of day {ModTime.TimeOfDay:0.00}");
                    }
                    yield return Shot(name);
                    _walkOpen = was;
                    Say($"picture {name} saved");
                }
            }
        }

        /// <summary>Holds a kind of sky by name (the console's "clouds mood"), or "auto" to let the weather pick.</summary>
        private static void HoldKind(object clouds, string kind)
        {
            var moods = clouds.GetType().GetField("_moods", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(clouds);
            var hold = moods?.GetType().GetMethod("Hold");
            if (hold == null) return;
            hold.Invoke(moods, new object[] { kind == "auto" ? null : kind, null });
        }
    }
}
