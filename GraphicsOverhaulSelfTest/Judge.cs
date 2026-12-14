// The judging views (the cloud review's step 1): six fixed views the owner judges cloud changes on, the same every run so two
// runs compare tile for tile. Each view is shot with the game's own sky, then with the overhaul (each cloud renderer the mod
// has, when it has a Renderer setting). The contact sheet (reference | vanilla | last accepted | candidate, with a crop at
// native pixels) is built offline from these shots.
//   sea-noon, village-noon, up-noon: the cloudy mood at noon.
//   sun-dusk, away-dusk: the cloudy mood at sunset, looking toward the sun and away from it (the sun's side of the clouds and
//   their shaded side).
//   storm: the game's thunderstorm weather, the mood the mod picks for it.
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
        private const float JudgeHold = 5f;   // seconds each view is held before its picture, so someone watching can see it

        // What's on screen, in big letters during each hold (hidden for the picture itself), so whoever watches knows.
        private string _judgeLabel;
        private GUIStyle _judgeStyle;

        private void OnGUI()
        {
            if (string.IsNullOrEmpty(_judgeLabel)) return;
            if (_judgeStyle == null)
                _judgeStyle = new GUIStyle(GUI.skin.label) { fontSize = 42, fontStyle = FontStyle.Bold, normal = { textColor = Color.white } };
            var r = new Rect(40, 30, Screen.width - 80, 70);
            GUI.color = new Color(0, 0, 0, 0.65f);
            GUI.DrawTexture(new Rect(30, 25, _judgeStyle.CalcSize(new GUIContent(_judgeLabel)).x + 24, 66), Texture2D.whiteTexture);
            GUI.color = Color.white;
            GUI.Label(r, _judgeLabel, _judgeStyle);
        }

        private IEnumerator Hold(string label)
        {
            _judgeLabel = label;
            yield return Wait(JudgeHold);
            _judgeLabel = null;
            yield return Frames(2);   // the label is gone before the picture
        }

        private IEnumerator JudgeTest()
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
            var renderer = ModConfig("Clouds", "Renderer");   // absent before the sphere renderer
            Check("judge: the mod is loaded with its clouds", _skyMode != null && clouds != null && enabled != null && res != null);
            if (_skyMode == null || clouds == null || enabled == null || res == null) yield break;
            if (_traceScale.Value > 0f)
            {
                var pf = clouds.GetType().GetField("_puffs", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(clouds);
                var ts = pf?.GetType().GetField("TraceScale");
                Check("judge: the trace scale can be forced", ts != null);
                if (ts != null)
                {
                    float was = (float)ts.GetValue(pf);
                    ts.SetValue(pf, _traceScale.Value);
                    _restore.Insert(0, () => ts.SetValue(pf, was));
                    Info($"judge: trace scale forced to {_traceScale.Value} (was {was})");
                }
            }
            string modeWas = _skyMode.GetSerializedValue(), enWas = enabled.GetSerializedValue(), resWas = res.GetSerializedValue();
            string rWas = renderer?.GetSerializedValue();
            _restore.Add(() =>
            {
                _skyMode.SetSerializedValue(modeWas); enabled.SetSerializedValue(enWas); res.SetSerializedValue(resWas);
                if (renderer != null) renderer.SetSerializedValue(rWas);
                Force(clouds, null);
            });
            enabled.SetSerializedValue("true");
            res.SetSerializedValue("Medium");
            var renderers = renderer != null ? new[] { "Spheres" } : new[] { "current" };   // the old ray-marched clouds: not shown any more (owner)
            var cloudy = CloudMoods.First(m => m.Name == "cloudy").Mood;
            yield return ClearWeather();

            var sea = SkySpots[1];
            var overcast = CloudMoods.First(m => m.Name == "overcast").Mood;
            // Name, where, time of day, the game's weather (null: clear, with the clouds held at the mood given).
            var views = new List<(string Name, Func<Spot> Where, float Time, string Weather, float[] Mood)>
            {
                ("sea-noon", () => sea, 90f, null, cloudy),
                ("village-noon", () => SkySpots[0], 90f, null, cloudy),
                ("up-noon", () => SkySpots[2], 90f, null, cloudy),
                ("sun-dawn", () => SunView(sea, true), 3f, null, cloudy),
                ("sun-dusk", () => SunView(sea, true), 178f, null, cloudy),
                ("away-dusk", () => SunView(sea, false), 178f, null, cloudy),
                ("overcast", () => sea, 90f, null, overcast),
                ("rain", () => sea, 90f, "Rain", null),
                ("fog", () => SkySpots[0], 90f, "LightFog", null),
                ("storm", () => sea, 90f, "Storm", null),
                ("night", () => sea, 270f, null, cloudy),
                ("night-up", () => SkySpots[2], 270f, null, cloudy),
                ("night-storm", () => sea, 270f, "Storm", null),
            };
            for (int v = 0; v < views.Count; v++)
            {
                var view = views[v];
                yield return Guard($"judge {view.Name}", JudgeView(clouds, renderer, res, renderers, $"judge{v + 1:00}-{view.Name}", view.Where, view.Time, view.Weather, view.Mood), 200f);
            }
            // A clear sky (density 0: no cloud at all), and one view at Low quality.
            yield return Guard("judge clear", JudgeView(clouds, renderer, res, renderers, $"judge{views.Count + 1:00}-clear", () => sea, 90f, null, new[] { 0f, 1f, 1f, 0f, 0f }), 200f);
            yield return Guard("judge low", JudgeView(clouds, renderer, res, renderers, $"judge{views.Count + 2:00}-sea-noon-low", () => sea, 90f, null, cloudy, "Low"), 200f);
            if (renderer != null) yield return Guard("judge: frame time", JudgeTiming(clouds, enabled, res, renderer, cloudy), 300f);
            Unpin();
        }

        // Frame time at the village at noon (vsync off): clouds off, each renderer on the cloudy sky, then the spheres on a
        // packed sky (overcast) and in a storm.
        private IEnumerator JudgeTiming(object clouds, ConfigEntryBase enabled, ConfigEntryBase res, ConfigEntryBase renderer, float[] cloudy)
        {
            var s = SkySpots[0];
            yield return MoveTo(s.Stand);
            yield return Pin(s.Eye, s.Look);
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            yield return SetMode("Overhaul");
            res.SetSerializedValue("Medium");
            Force(clouds, cloudy);
            int vs0 = QualitySettings.vSyncCount, fps0 = Application.targetFrameRate;
            QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1;
            try
            {
                Info($"judge timing: screen {Screen.width}x{Screen.height}");
                enabled.SetSerializedValue("false");
                yield return Timing("judge clouds off");
                enabled.SetSerializedValue("true");
                renderer.SetSerializedValue("Spheres");
                _judgeLabel = "FRAME TIME TEST (new clouds)";
                foreach (var qn in new[] { "Low", "High", "Medium" })
                {
                    res.SetSerializedValue(qn);
                    yield return Timing($"judge Spheres cloudy {qn}");
                }
                foreach (var m in new[] { "overcast", "storm" })
                {
                    Force(clouds, CloudMoods.First(x => x.Name == m).Mood);
                    yield return Timing($"judge Spheres {m}");
                }
                enabled.SetSerializedValue("false");
                yield return Timing("judge clouds off again");
            }
            finally
            {
                _judgeLabel = null;
                QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0;
                enabled.SetSerializedValue("true");
            }
        }

        // What look-dev needs to draw the same frame: the camera, the clouds' seed, drift and phases.
        private void LogCamera(object clouds, string name)
        {
            Camera cm = null;
            foreach (var c in ModCameras.All) if (c.Camera && c.Camera.isActiveAndEnabled) { cm = c.Camera; break; }
            if (!cm) return;
            var puffs = clouds.GetType().GetField("_puffs", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(clouds);
            object F(string f) => puffs?.GetType().GetField(f)?.GetValue(puffs);
            object seed = F("Seed");
            var drift = F("Drift") is Vector2 dv ? dv : Vector2.zero;
            var t = cm.transform;
            Info($"judge {name} camera: pos ({t.position.x:0.0}, {t.position.y:0.0}, {t.position.z:0.0}) fwd ({t.forward.x:0.000}, {t.forward.y:0.000}, {t.forward.z:0.000}) " +
                 $"fov {cm.fieldOfView:0.0} aspect {cm.aspect:0.000} sun {(ModTime.Sun ? (-ModTime.Sun.transform.forward).ToString("F3") : "-")} clock {Time.time:0.00} seed {seed} " +
                 $"drift ({drift.x:0.0}, {drift.y:0.0}) phases {F("PhaseBig"):0.0000} {F("PhasePuff"):0.0000}");
        }

        /// <summary>The sea spot turned toward the sun (or away from it), level with the horizon and tilted up a little.</summary>
        private static Spot SunView(Spot at, bool toward)
        {
            var sun = ModTime.Sun;
            var d = sun ? -sun.transform.forward : Vector3.forward;
            var flat = new Vector3(d.x, 0f, d.z);
            flat = flat.sqrMagnitude > 1e-6f ? flat.normalized : Vector3.forward;
            if (!toward) flat = -flat;
            return new Spot(toward ? "sun" : "away", at.Stand, at.Eye, at.Eye + flat * 300f + Vector3.up * 40f);
        }

        private IEnumerator JudgeView(object clouds, ConfigEntryBase renderer, ConfigEntryBase res, string[] renderers, string name, Func<Spot> where, float time, string weather, float[] mood, string quality = "Medium")
        {
            if (ModTime.HasCycle) yield return SetTimeAndWait(time);   // first: the sun views aim from the sun's position
            var s = where();
            yield return MoveTo(s.Stand);
            yield return Pin(s.Eye, s.Look);
            WeatherSystem ws = UnitySingleton<WeatherSystem>.InstanceExists ? UnitySingleton<WeatherSystem>.Instance : null;
            int was = -1;
            bool storm = weather != null;   // the game's weather: the mod picks its own mood
            if (storm && ws != null)
            {
                var all = ws.GetAllWeatherData() ?? new WeatherData[0];
                was = Array.IndexOf(all, ws.GetCurrentWeatherData());
                int pick = Array.FindIndex(all, w => Expected(WeatherName(w)) == weather);
                if (pick < 0) { Info($"judge: no '{weather}' weather in the list"); yield break; }
                ws.ServerSetWeatherByIndex(pick, true);
                yield return Wait(6f);   // the fog distance lerps in
            }
            else yield return Wait(2f);
            try
            {
                NeutralLuts();
                yield return SetMode("Game");
                yield return Hold($"{name}: GAME'S OWN CLOUDS");
                yield return Shot($"{name}-a-game");
                yield return SetMode("Overhaul");
                foreach (var r in renderers)
                {
                    if (renderer != null) renderer.SetSerializedValue(r);
                    res.SetSerializedValue(quality);
                    if (storm) { Force(clouds, null); clouds.GetType().GetMethod("Snap").Invoke(clouds, null); }
                    else Force(clouds, mood);
                    yield return Frames(20);
                    yield return Hold($"{name}: NEW CLOUDS ({(r == "Spheres" ? "spheres" : r.ToLowerInvariant())}, {quality} quality)");
                    LogCamera(clouds, name);
                    Info($"judge {name} {r}: {(int)Prop(clouds, "Count")} {(r == "Spheres" ? "sphere slots" : "clouds")}, mood {Prop(clouds, "Mood")}, main thread {(float)Prop(clouds, "CpuMs"):0.00} ms");
                    yield return Shot($"{name}-b-{r.ToLowerInvariant()}");
                }
            }
            finally
            {
                res.SetSerializedValue("Medium");
                if (storm && ws != null && was >= 0) ws.ServerSetWeatherByIndex(was, true);
            }
            if (storm) yield return Wait(4f);
        }
    }
}
