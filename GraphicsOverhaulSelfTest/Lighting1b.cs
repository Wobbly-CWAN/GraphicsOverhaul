// Graphics Overhaul self-test, mode light-1b: the lighting plan's step 1b (the sun, the moon and the sky's light from the sky
// lookup, Lighting.cs). Every view is shot twice with the overhaul sky and its clouds: with the lighting off (the game's own
// light, "a") and on ("b"), with what a white card would show under each light logged, so the contact sheet compares them
// tile for tile. A probe hook after the mod's (order 100) reads what the camera really renders with, and the state after the
// camera is checked to be the game's again. Then the interior stand-down: the hospital (the indoor flag, no trigger) and the
// museum (its ambient area). Presets first (no pictures).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        // What player 1's camera rendered with, read by a hook after the mod's.
        private struct Rendered
        {
            public int Frame;
            public AmbientMode Mode;
            public bool Hdr;
            public Color SunCI, MoonCI;
            public bool SunOn, MoonOn;
            public float SunStrength;
        }

        private Rendered _rendered;
        private ModCameraHook _probeHook;
        private bool _hdrGame;                       // the camera's HDR with the lighting off (the game's option)
        private float _noonTotal = -1f, _noonSun = -1f;   // clear noon's sunlit white card and sun, for the weather checks

        private static Camera Cam1() => ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
        private static float Lum1b(Color c) => 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;
        private static float Sat(Color c) { float mx = Mathf.Max(c.r, Mathf.Max(c.g, c.b)), mn = Mathf.Min(c.r, Mathf.Min(c.g, c.b)); return mx > 1e-4f ? (mx - mn) / mx : 0f; }

        private IEnumerator Light1b()
        {
            PresetChecks();
            _withLook = false;   // no ForceHdr: the mod's own HDR forcing is under test (D68)
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            ShadowsOff();   // step 1e came later: this test's baselines are without it
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            var lighting = ModField("_lighting");
            var cloudsOn = ModConfig("Clouds", "Enabled");
            var lightOn = ModConfig("Lighting", "Enabled");
            Check("light-1b: the mod is loaded with its clouds and lighting", _skyMode != null && clouds != null && lighting != null && cloudsOn != null && lightOn != null);
            if (_skyMode == null || clouds == null || lighting == null || cloudsOn == null || lightOn == null) yield break;
            string modeWas = _skyMode.GetSerializedValue(), cloudsWas = cloudsOn.GetSerializedValue(), lightWas = lightOn.GetSerializedValue();
            _restore.Add(() =>
            {
                _skyMode.SetSerializedValue(modeWas); cloudsOn.SetSerializedValue(cloudsWas); lightOn.SetSerializedValue(lightWas);
                Force(clouds, null);
            });
            _probeHook = ModCameras.OnBeforeRender(this, "light-1b probe", c =>
            {
                if (c.LocalPlayerId != 0 || !c.Camera) return;
                var sun = ModTime.Sun; var moon = ModTime.Moon;
                _rendered = new Rendered
                {
                    Frame = Time.frameCount, Mode = RenderSettings.ambientMode, Hdr = c.Camera.allowHDR,
                    SunOn = sun && sun.enabled, MoonOn = moon && moon.enabled,
                    SunCI = sun ? sun.color * sun.intensity : Color.black, MoonCI = moon ? moon.color * moon.intensity : Color.black,
                    SunStrength = sun ? sun.shadowStrength : 0f,
                };
            }, 100);
            _restore.Insert(0, () => { _probeHook?.Dispose(); _probeHook = null; });

            // The game's own AO, as in the sheets the owner approved (GTAO is light-1c's).
            var aoQ = ModConfig("Lighting", "AmbientOcclusion");
            if (aoQ != null) { string aoWas = aoQ.GetSerializedValue(); _restore.Add(() => aoQ.SetSerializedValue(aoWas)); aoQ.SetSerializedValue("Game"); }
            cloudsOn.SetSerializedValue("true");
            yield return SetMode("Overhaul");
            lightOn.SetSerializedValue("false");
            yield return Frames(3);
            _hdrGame = Cam1() && Cam1().allowHDR;
            lightOn.SetSerializedValue("true");
            yield return Frames(3);
            Info($"light-1b: the camera's HDR with the lighting off (the game's option) {_hdrGame}, on {(Cam1() ? Cam1().allowHDR.ToString() : "?")}");
            yield return ClearWeather();
            var sea = SkySpots[1];
            var village = SkySpots[0];
            var cloudy = CloudMoods.First(m => m.Name == "cloudy").Mood;
            var overcast = CloudMoods.First(m => m.Name == "overcast").Mood;
            var views = new List<(string Name, Func<Spot> Where, float Time, string Weather, float[] Mood)>
            {
                ("village-noon", () => village, 90f, null, cloudy),
                ("sea-noon", () => sea, 90f, null, cloudy),
                ("village-morning", () => village, 30f, null, cloudy),
                ("sun-dawn", () => SunView(sea, true), 3f, null, cloudy),
                ("village-dusk", () => village, 178f, null, cloudy),
                ("sun-dusk", () => SunView(sea, true), 178f, null, cloudy),
                ("away-dusk", () => SunView(sea, false), 178f, null, cloudy),
                ("village-blue-hour", () => village, 186f, null, cloudy),
                ("village-night", () => village, 270f, null, cloudy),
                ("sea-night", () => sea, 270f, null, cloudy),
                ("village-overcast", () => village, 90f, null, overcast),
                ("sea-rain", () => sea, 90f, "Rain", null),
                ("village-fog", () => village, 90f, "LightFog", null),
                ("sea-storm", () => sea, 90f, "Storm", null),
                ("village-storm", () => village, 90f, "Storm", null),
            };
            for (int v = 0; v < views.Count; v++)
            {
                var view = views[v];
                yield return Guard($"light-1b {view.Name}", LightView(clouds, lighting, lightOn, $"l1b{v + 1:00}-{view.Name}", view.Where, view.Time, view.Weather, view.Mood), 200f);
            }
            yield return Guard("light-1b interiors", LightInteriors(lighting, lightOn), 300f);
            Unpin();
        }

        private IEnumerator LightView(object clouds, object lighting, ConfigEntryBase lightOn, string name, Func<Spot> where, float time, string weather, float[] mood)
        {
            if (ModTime.HasCycle) yield return SetTimeAndWait(time);
            var s = where();
            yield return MoveTo(s.Stand);
            yield return Pin(s.Eye, s.Look);
            WeatherSystem ws = UnitySingleton<WeatherSystem>.InstanceExists ? UnitySingleton<WeatherSystem>.Instance : null;
            int was = -1;
            bool gameWeather = weather != null;
            if (gameWeather && ws != null)
            {
                var all = ws.GetAllWeatherData() ?? new WeatherData[0];
                was = Array.IndexOf(all, ws.GetCurrentWeatherData());
                int pick = Array.FindIndex(all, w => Expected(WeatherName(w)) == weather);
                if (pick < 0) { Info($"light-1b: no '{weather}' weather in the list"); yield break; }
                ws.ServerSetWeatherByIndex(pick, true);
                yield return Wait(6f);
            }
            else yield return Wait(2f);
            try
            {
                NeutralLuts();
                if (gameWeather) { Force(clouds, null); clouds.GetType().GetMethod("Snap").Invoke(clouds, null); }
                else Force(clouds, mood);

                lightOn.SetSerializedValue("false");
                yield return Frames(20);
                yield return Hold($"{name}: GAME'S LIGHT");
                var off = _rendered;
                bool hdrOff = Cam1() && Cam1().allowHDR;
                yield return Shot($"{name}-a-game-light");

                lightOn.SetSerializedValue("true");
                yield return Wait(1f);   // the model recomputes from the lookup (4 times a second)
                yield return Hold($"{name}: LIT BY THE SKY");
                var on = _rendered;
                bool hdrOn = Cam1() && Cam1().allowHDR;
                Color P(string prop) => (Color)Prop(lighting, prop);
                Info($"light-1b {name} raw: {Prop(lighting, "Raw")}");
                Check($"light-1b {name}: HDR is on between renders with the lighting, and the game's own with it off", hdrOn && hdrOff == _hdrGame,
                    $"on {hdrOn}, off {hdrOff}, the game's {_hdrGame}");
                Color sunC = P("SunCard"), moonC = P("MoonCard"), upC = P("AmbientUpCard"), downC = P("AmbientDownCard");
                Color sunlitC = sunC + upC, moonlitC = moonC + upC;
                bool inRange = true;
                foreach (var col in new[] { sunC, moonC, upC, downC, sunlitC, moonlitC })
                    for (int ch = 0; ch < 3; ch++) inRange &= col[ch] >= 0f && col[ch] <= 1.305f;
                Check($"light-1b {name}: every white card (sun, moon, sky, ground, sun + sky, moon + sky) is between black and 1.3 (the sun goes past white, into HDR)",
                    inRange, $"sun + sky {C(sunlitC)}, moon + sky {C(moonlitC)}, ground {C(downC)}");
                Check($"light-1b {name}: the ground's bounce is no brighter, and not much more coloured, than the sky above",
                    Lum1b(downC) <= Lum1b(upC) * 1.05f + 0.005f && Sat(downC) <= Sat(upC) + 0.1f,
                    $"ground {C(downC)} lum {Lum1b(downC):0.###} sat {Sat(downC):0.##}, sky {C(upC)} lum {Lum1b(upC):0.###} sat {Sat(upC):0.##}");
                float total = Lum1b(sunlitC), sunL = Lum1b(sunC);
                if (name.EndsWith("village-noon")) { _noonTotal = total; _noonSun = sunL; }
                else if (_noonTotal > 0f && (name.Contains("overcast") || name.Contains("rain") || name.Contains("fog") || name.Contains("storm")))
                    Check($"light-1b {name}: darker than clear noon (sun + sky){(name.Contains("storm") ? ", with the sun under half of noon's" : "")}",
                        total < _noonTotal && (!name.Contains("storm") || sunL < 0.5f * _noonSun),
                        $"sun + sky {total:0.###} against noon's {_noonTotal:0.###}; sun {sunL:0.###} against {_noonSun:0.###}");
                Info($"light-1b {name}: white card under the sun {C(P("SunCard"))}, the moon {C(P("MoonCard"))}, the sky above {C(P("AmbientUpCard"))}, the ground below {C(P("AmbientDownCard"))}; " +
                     $"rendered with lighting off: ambient {off.Mode}, sun {(off.SunOn ? C(off.SunCI) : "off")} shadows {off.SunStrength:0.##}, moon {(off.MoonOn ? C(off.MoonCI) : "off")}; " +
                     $"on: ambient {on.Mode}, HDR {on.Hdr}, sun {(on.SunOn ? C(on.SunCI) : "off")} shadows {on.SunStrength:0.##}, moon {(on.MoonOn ? C(on.MoonCI) : "off")}");
                var sunCard = P("SunCard");
                bool sunAgrees = !on.SunOn ? Mathf.Max(sunCard.r, Mathf.Max(sunCard.g, sunCard.b)) < 0.011f
                    : Mathf.Abs(on.SunCI.r - sunCard.r) < 0.01f && Mathf.Abs(on.SunCI.g - sunCard.g) < 0.01f && Mathf.Abs(on.SunCI.b - sunCard.b) < 0.01f;
                Check($"light-1b {name}: the camera renders with the lighting's ambient (Custom), HDR and sun", on.Mode == AmbientMode.Custom && on.Hdr && sunAgrees && on.Frame > off.Frame,
                    $"ambient {on.Mode}, HDR {on.Hdr}, sun {C(on.SunCI)} against the model's {C(sunCard)}, probed frame {on.Frame}");
                Check($"light-1b {name}: outside the camera's render the game's ambient mode is back", RenderSettings.ambientMode != AmbientMode.Custom, $"ambient {RenderSettings.ambientMode}");
                yield return Shot($"{name}-b-sky-light");
                // Call 7 (how dark nights get): the same night at two other surface exposures (the b shot is the default, 2).
                if (name.EndsWith("-night"))
                {
                    var ne = lighting.GetType().GetField("NightExposure");
                    float neWas = (float)ne.GetValue(lighting);
                    try
                    {
                        foreach (var v in new[] { 1f, 4f })
                        {
                            ne.SetValue(lighting, v);
                            yield return Wait(1f);
                            yield return Hold($"{name}: NIGHT EXPOSURE {v}");
                            Info($"light-1b {name} night exposure {v}: moon card {C(P("MoonCard"))}, sky above {C(P("AmbientUpCard"))}");
                            yield return Shot($"{name}-c-night{v:0}");
                        }
                    }
                    finally { ne.SetValue(lighting, neWas); }
                }
            }
            finally
            {
                lightOn.SetSerializedValue("true");
                if (gameWeather && ws != null && was >= 0) ws.ServerSetWeatherByIndex(was, true);
            }
            if (gameWeather) yield return Wait(4f);
        }

        /// <summary>The stand-down: inside the hospital (no ambient area: the indoor flag) and the museum (its ambient area), the
        /// lighting fades out and the camera renders with the game's own ambient.</summary>
        private IEnumerator LightInteriors(object lighting, ConfigEntryBase lightOn)
        {
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            lightOn.SetSerializedValue("true");
            var spots = new List<(string Name, Vector3 Stand, Vector3 Eye, Vector3 Look, string Scene)>
            {
                ("hospital (indoor flag)", new Vector3(-179.8f, 50.7f, 21.1f), new Vector3(-154f, 43f, 23f), new Vector3(-154f, 43f, 33f), "WobblyIsland_Special_City_Hospital"),
                ("museum (ambient area)", new Vector3(-627f, 53f, -286f), new Vector3(-630.2f, 71.9f, -286.2f), new Vector3(-620f, 71.9f, -286.2f), null),
                ("village street (outdoors)", IslandSpots[1].Stand, IslandSpots[1].Eye, IslandSpots[1].Look, null),
            };
            foreach (var sp in spots)
            {
                yield return MoveTo(sp.Stand, ground: sp.Scene == null);
                if (sp.Scene != null)
                {
                    float t0 = Time.realtimeSinceStartup;
                    while (!SceneLoaded(sp.Scene) && Time.realtimeSinceStartup - t0 < 30f) yield return null;
                }
                yield return Pin(sp.Eye, sp.Look);
                yield return Wait(4f);   // the game's flag ticks, then the fade (rate 2/s: under 1% left after 2.5 s)
                NeutralLuts();
                var mc = ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0);
                float w = mc?.Camera ? (float)lighting.GetType().GetMethod("OutdoorOf").Invoke(lighting, new object[] { mc.Camera }) : -2f;
                bool outdoors = sp.Name.Contains("outdoors");
                var r = _rendered;
                Info($"light-1b interiors {sp.Name}: in the game's ambient area {mc?.InAmbientTrigger}, the lighting's share {w:0.###}, rendered ambient {r.Mode}, sun {(r.SunOn ? C(r.SunCI) : "off")}");
                Check($"light-1b interiors {sp.Name}: the lighting is {(outdoors ? "on" : "off")}", outdoors ? (w > 0.99f && r.Mode == AmbientMode.Custom) : (w < 0.01f && r.Mode != AmbientMode.Custom),
                    $"share {w:0.###}, ambient {r.Mode}");
                yield return Hold($"light-1b {sp.Name}");
                yield return Shot($"l1b-interior-{sp.Name.Split(' ')[0]}");
            }
        }
    }
}
