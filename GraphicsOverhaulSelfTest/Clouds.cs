// The clouds test (D64): the mod's 3D clouds in the game.
//   1. Pictures: the game's sky, then the overhaul's with each sky mood held (fair, cloudy, overcast, storm), at the village and out to sea at noon and at sunset, and looking up at noon.
//   2. Frame time with the clouds off, then at quarter, half and full size (vsync off), and their main-thread time.
//   3. Every weather out to sea at noon, the mood the mod picks for itself: the weather it reads from the game's fog must
//      be the weather that's set.
using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private string _lightSeen = "-";
        // Density, size, height, storminess, overcast (CloudSky.Mood's constructor).
        private static readonly (string Name, float[] Mood)[] CloudMoods =
        {
            // Height 1: it now scales the towers in fair weather too, and the owner approved the look at 1.
            ("fair", new[] { 0.18f, 1f, 1f, 0f, 0f }),
            ("cloudy", new[] { 0.6f, 1.15f, 1f, 0f, 0f }),
            ("overcast", new[] { 0.5f, 1f, 1f, 0f, 1f }),
            ("storm", new[] { 0.9f, 1.45f, 1.2f, 1f, 0.75f }),
        };

        private IEnumerator CloudsTest()
        {
            ForceHdr();
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            var enabled = ModConfig("Clouds", "Enabled");
            var res = ModConfig("Clouds", "Quality");
            Check("clouds: the mod is loaded with its clouds and their settings", _skyMode != null && clouds != null && enabled != null && res != null);
            if (_skyMode == null || clouds == null || enabled == null || res == null) yield break;
            bool ready = (bool)Prop(clouds, "Ready");
            Check("clouds: their shaders loaded and run here", ready);
            if (!ready) yield break;
            string modeWas = _skyMode.GetSerializedValue(), enWas = enabled.GetSerializedValue(), resWas = res.GetSerializedValue();
            _restore.Add(() => { _skyMode.SetSerializedValue(modeWas); enabled.SetSerializedValue(enWas); res.SetSerializedValue(resWas); Force(clouds, null); });
            _skyMode.SetSerializedValue("Overhaul");
            enabled.SetSerializedValue("true");
            res.SetSerializedValue("Medium");
            // Order 1 runs after the mod's hooks (order 0): the light player 1's camera renders with.
            _undo.Add(ModCameras.OnBeforeRender(this, "clouds light probe", c =>
            {
                if (c.LocalPlayerId != 0) return;
                var sun = ModTime.Sun;
                _lightSeen = $"sun {(sun ? sun.intensity : -1f):0.00} shadows {(sun ? sun.shadowStrength : -1f):0.00}, ambient {C(RenderSettings.ambientSkyColor)} ({RenderSettings.ambientMode})";
            }, 1));
            yield return ClearWeather();

            // 1. Moods.
            var spots = new[] { SkySpots[0], SkySpots[1], SkySpots[2] };
            for (int k = 0; k < spots.Length; k++)
            {
                var s = spots[k];
                var times = k == 2 ? new[] { 90f } : new[] { 90f, 178f };
                yield return Guard($"clouds {s.Name}", CloudMoodShots(clouds, s, times), 60f * times.Length + 30f);
            }

            // 1b. Options for the owner, when a look is being chosen: the cloudy sky at sizes and contrasts (CloudOptions).

            // 2. Cost, at the village at noon with the cloudy mood.
            yield return Guard("clouds: frame time", CloudTiming(clouds, enabled, res), 240f);
            res.SetSerializedValue("Medium");
            enabled.SetSerializedValue("true");

            // 3. Every weather, the mod's own mood.
            Force(clouds, null);
            yield return Guard("clouds: every weather", CloudWeathers(clouds, SkySpots[1]), 600f);
            Unpin();
        }

        // Contrast options, for when the look is being chosen (the owner picked the lowest of three, 2026-12-14: the shader's
        // defaults since): sunlight on the lit side, sky light on the shaded side, the cartoon step, light scattered round.
        private static readonly (string Name, float SunK, float SkyK, float Cel, float Multi)[] ContrastOptions =
        {
            ("C", 0.07f, 0.9f, 0.15f, 0.48f),
        };
        private static readonly (string Name, float Size)[] SizeOptions = { ("100", 1.15f), ("80", 0.92f), ("65", 0.75f) };

        private IEnumerator CloudOptions(object clouds, Spot[] spots)
        {
            var mats = new[] { "_direct", "_offscreen" }
                .Select(n => clouds.GetType().GetField(n, BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(clouds) as Material)
                .Where(m => m != null).ToArray();
            var was = mats.Select(m => (m.GetFloat("_GOSkyK"), m.GetFloat("_GOCel"), m.GetFloat("_GOMulti"), m.GetFloat("_GOSunK"))).ToArray();
            try
            {
                foreach (var s in spots)
                {
                    yield return MoveTo(s.Stand);
                    yield return Pin(s.Eye, s.Look);
                    if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
                    NeutralLuts();
                    yield return SetMode("Overhaul");
                    foreach (var (cn, sunK, skyK, cel, multi) in ContrastOptions)
                    {
                        foreach (var m in mats) { m.SetFloat("_GOSunK", sunK); m.SetFloat("_GOSkyK", skyK); m.SetFloat("_GOCel", cel); m.SetFloat("_GOMulti", multi); }
                        foreach (var (sn, size) in SizeOptions)
                        {
                            Force(clouds, new[] { 0.6f, size, 1.1f, 0f, 0f });
                            yield return Frames(12);
                            yield return Shot($"option-{s.Name}-size{sn}-contrast{cn}");
                        }
                    }
                }
            }
            finally
            {
                for (int k = 0; k < mats.Length; k++) { mats[k].SetFloat("_GOSkyK", was[k].Item1); mats[k].SetFloat("_GOCel", was[k].Item2); mats[k].SetFloat("_GOMulti", was[k].Item3); mats[k].SetFloat("_GOSunK", was[k].Item4); }
            }
        }

        private IEnumerator CloudMoodShots(object clouds, Spot s, float[] times)
        {
            yield return MoveTo(s.Stand);
            yield return Pin(s.Eye, s.Look);
            yield return Wait(2f);
            foreach (var t in times)
            {
                if (ModTime.HasCycle) yield return SetTimeAndWait(t);
                NeutralLuts();
                string n = $"{s.Name}-t{t:000}";
                yield return SetMode("Game");
                yield return Shot($"{n}-a-game");
                yield return SetMode("Overhaul");
                foreach (var (name, mood) in CloudMoods)
                {
                    Force(clouds, mood);
                    yield return Frames(12);   // shapes are rebuilt one frame in 8
                    int count = (int)Prop(clouds, "Count");
                    if (name == "cloudy") Check($"clouds: {n} cloudy has clouds", count > 0, $"{count}");
                    Info($"clouds: {n} {name}: {count} clouds, main thread {(float)Prop(clouds, "CpuMs"):0.00} ms; light {_lightSeen}");
                    yield return Shot($"{n}-b-{name}");
                }
            }
        }

        private IEnumerator CloudTiming(object clouds, ConfigEntryBase enabled, ConfigEntryBase res)
        {
            var s = SkySpots[0];
            yield return MoveTo(s.Stand);
            yield return Pin(s.Eye, s.Look);
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            Force(clouds, CloudMoods.First(m => m.Name == "cloudy").Mood);
            int vs0 = QualitySettings.vSyncCount, fps0 = Application.targetFrameRate;
            QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1;
            try
            {
                Info($"clouds timing: screen {Screen.width}x{Screen.height}");
                enabled.SetSerializedValue("false");
                yield return Timing("clouds off");
                enabled.SetSerializedValue("true");
                foreach (var r in new[] { "Low", "Medium", "High" })
                {
                    res.SetSerializedValue(r);
                    yield return Timing($"clouds {r}");
                    Info($"clouds timing {r}: {(int)Prop(clouds, "Count")} clouds, main thread {(float)Prop(clouds, "CpuMs"):0.00} ms");
                }
                res.SetSerializedValue("Medium");
                foreach (var m in new[] { "overcast", "storm" })
                {
                    Force(clouds, CloudMoods.First(x => x.Name == m).Mood);
                    yield return Timing($"clouds Medium, {m}");
                    Info($"clouds timing Medium {m}: {(int)Prop(clouds, "Count")} clouds, main thread {(float)Prop(clouds, "CpuMs"):0.00} ms");
                }
                enabled.SetSerializedValue("false");
                yield return Timing("clouds off again");
            }
            finally
            {
                QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0;
                enabled.SetSerializedValue("true");
            }
        }

        private IEnumerator CloudWeathers(object clouds, Spot s)
        {
            if (!UnitySingleton<WeatherSystem>.InstanceExists) { Info("clouds weathers: no weather here"); yield break; }
            var ws = UnitySingleton<WeatherSystem>.Instance;
            var all = ws.GetAllWeatherData() ?? new WeatherData[0];
            yield return MoveTo(s.Stand);
            yield return Pin(s.Eye, s.Look);
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            var sky = ModField("_sky");
            for (int w = 0; w < all.Length; w++)
            {
                ws.ServerSetWeatherByIndex(w, true);
                yield return Wait(6f);   // the fog distance lerps in
                clouds.GetType().GetMethod("Snap").Invoke(clouds, null);
                yield return Frames(12);
                string wname = WeatherName(all[w]);
                string read = Prop(clouds, "Weather").ToString();
                Info($"clouds weather {w} '{wname}': fog end {RenderSettings.fogEndDistance:0}, game fog {C((Color)Prop(sky, "GameFog"))}, " +
                     $"read as {read}, mood {Prop(clouds, "Mood")}, {(int)Prop(clouds, "Count")} clouds");
                string expect = Expected(wname);
                if (expect != null) Check($"clouds: '{wname}' reads as {expect}", read == expect, read);
                string file = new string(wname.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray());
                yield return Shot($"{s.Name}-t090-w{w}-{file}");
            }
            int clear = Array.FindIndex(all, x => x?.data != null && x.data.fogEndDistance > 500f);
            if (clear >= 0) { ws.ServerSetWeatherByIndex(clear, true); yield return Wait(4f); }
        }

        /// <summary>The weather the mod should read for a weather by its name, or null for one the rule doesn't cover.</summary>
        private static string Expected(string weather)
        {
            var w = weather.ToLowerInvariant();
            if (w.Contains("thunder") || w.Contains("storm")) return "Storm";
            if (w.Contains("rain")) return "Rain";
            if (w.Contains("heavy") && w.Contains("fog")) return "HeavyFog";
            if (w.Contains("fog")) return "LightFog";
            if (w.Contains("clear") || w.Contains("sun")) return "Clear";
            return null;
        }

        // ---- the mod, through reflection (the self-test doesn't reference it) ----

        private static object ModField(string name)
        {
            if (!Chainloader.PluginInfos.TryGetValue("cwan.graphicsoverhaul", out var pi) || pi.Instance == null) return null;
            return pi.Instance.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(pi.Instance);
        }

        private static ConfigEntryBase ModConfig(string section, string key)
        {
            if (!Chainloader.PluginInfos.TryGetValue("cwan.graphicsoverhaul", out var pi) || pi.Instance == null) return null;
            var def = new ConfigDefinition(section, key);
            return pi.Instance.Config.ContainsKey(def) ? pi.Instance.Config[def] : null;
        }

        private static object Prop(object o, string name) => o.GetType().GetProperty(name).GetValue(o);

        /// <summary>Holds a mood (density, size, height, storminess, overcast), or lets the weather decide (null).</summary>
        private static void Force(object clouds, float[] m)
        {
            var prop = clouds.GetType().GetProperty("Forced");
            if (m == null) { prop.SetValue(clouds, null); return; }
            var type = clouds.GetType().Assembly.GetType("GraphicsOverhaul.CloudSky+Mood");
            prop.SetValue(clouds, Activator.CreateInstance(type, m.Cast<object>().ToArray()));
        }
    }
}
