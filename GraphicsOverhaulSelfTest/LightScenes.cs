// Graphics Overhaul self-test, mode light-scenes: the lighting everywhere (the owner: "this mod has to work everywhere in the
// game, in all the scenes - including space, arena etc"). From the main menu into the arcade lobby and one arcade game, back
// to the menu, onto the island (the control: the village at noon) and up to Space. In each scene, the mod's lighting off,
// then on with linear and physical lighting (as the owner plays): no NaN or infinity in the camera's HDR target, no black
// frame, the picture's mean luminance sane and near the lighting-off frame, the exposure settling within its ease after the
// view changes, and no error from the mod in the log while it's there. Shots off and on.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        /// <summary>The mod's errors while the mode runs: its own log source and the toolkit's ModSafe lines ("[Graphics
        /// Overhaul] ... failed"), and Unity exceptions whose stack passes through the mod. Stamped from a stopwatch: the
        /// threaded log callback can't read Unity's clocks off the main thread.</summary>
        private static readonly System.Diagnostics.Stopwatch LsClock = System.Diagnostics.Stopwatch.StartNew();
        private static float LsNow => (float)LsClock.Elapsed.TotalSeconds;

        private sealed class LsListener : ILogListener
        {
            public readonly List<(float T, string Text)> Hits = new List<(float, string)>();
            public void LogEvent(object sender, LogEventArgs e)
            {
                if ((e.Level & (LogLevel.Error | LogLevel.Fatal)) == 0) return;
                string src = e.Source?.SourceName ?? "", msg = e.Data?.ToString() ?? "";
                if (src.Contains("SelfTest")) return;
                if (src == "Graphics Overhaul" || msg.Contains("[Graphics Overhaul]") || msg.Contains("GraphicsOverhaul."))
                    lock (Hits) Hits.Add((LsNow, $"{src}: {(msg.Length > 400 ? msg.Substring(0, 400) : msg)}"));
            }
            public void Dispose() { }
        }

        private LsListener _lsListener;
        private readonly List<(float T, string Text)> _lsUnity = new List<(float, string)>();

        private void LsUnityLog(string condition, string stack, LogType type)
        {
            if (type != LogType.Exception && type != LogType.Error && type != LogType.Assert) return;
            string all = condition + "\n" + stack;
            if (!all.Contains("GraphicsOverhaul.") || condition.Contains("[selftest]")) return;
            lock (_lsUnity) _lsUnity.Add((LsNow, condition.Length > 400 ? condition.Substring(0, 400) : condition));
        }

        private void LsListen(bool on)
        {
            if (on && _lsListener == null)
            {
                _lsListener = new LsListener();
                BepInEx.Logging.Logger.Listeners.Add(_lsListener);
                Application.logMessageReceivedThreaded += LsUnityLog;
                _restore.Add(() => LsListen(false));
            }
            else if (!on && _lsListener != null)
            {
                BepInEx.Logging.Logger.Listeners.Remove(_lsListener);
                Application.logMessageReceivedThreaded -= LsUnityLog;
                _lsListener = null;
            }
        }

        private List<string> LsErrorsSince(float t0)
        {
            var list = new List<string>();
            if (_lsListener != null) lock (_lsListener.Hits) list.AddRange(_lsListener.Hits.Where(h => h.T >= t0).Select(h => h.Text));
            lock (_lsUnity) list.AddRange(_lsUnity.Where(h => h.T >= t0).Select(h => "Unity: " + h.Text));
            return list;
        }

        // ---- the run: the arcade from the main menu, then the island and Space ----

        private IEnumerator LightScenesRun()
        {
            yield return Wait(3f);
            yield return CloseEarlyAccessNotice();
            yield return Guard("main menu", MenuChecks());
            LsListen(true);
            float t0 = LsNow;
            var pe = ModConfig("Quality", "Preset");
            if (pe != null && !string.IsNullOrEmpty(_preset.Value)) pe.SetSerializedValue(_preset.Value);
            yield return Guard("light-scenes arcade", LsArcade(), 560f);
            // Back to the menu (the pause menu's exit: save, disconnect, load the menu), then the island as the base run does.
            try
            {
                if (WobblyNetworkManager.InstanceExists) WobblyNetworkManager.Instance.Disconnect();
                UnitySingleton<GameInstance>.Instance.Load(LoadScene.MainMenu);
            }
            catch (Exception e) { Check("light-scenes: leaving the arcade starts", false, e.ToString()); }
            var o = new Outcome();
            yield return Until(() => OnMainMenu, 120f, o);
            Check("light-scenes: back on the main menu from the arcade", o.Ok, $"{o.Seconds:0} s");
            if (o.Ok)
            {
                yield return Wait(3f);
                var world = new Outcome();
                yield return EnterWorld(SaveSlot.Value, world, BeforeWorld);
                if (world.Ok) yield return Guard("world", WorldChecks());
            }
            var errs = LsErrorsSince(t0);
            Check("light-scenes: no error from the mod in the log over the whole run", errs.Count == 0, $"{errs.Count}: {string.Join(" | ", errs.Take(5))}");
            Finish();
        }

        private IEnumerator LsArcade()
        {
            var o = new Outcome();
            yield return Until(() => SaveGameManager.Instance != null && SaveGameManager.Instance.GetSaveInfoData() != null, 60f, o);
            if (!o.Ok) { Check("light-scenes: the save list loads", false); yield break; }
            SaveGameManager.Instance.SetActiveSlot(s => UnitySingleton<GameInstance>.Instance.Play(false, LoadScene.Arcade_Lobby, WobblyNetworkFilter.Arcade), SaveSlot.Value);
            yield return Until(() => InWorld(WorldKind.ArcadeLobby), 180f, o);
            Check("light-scenes: the arcade lobby loads with a local character", o.Ok, $"kind {ModWorld.Kind} after {o.Seconds:0} s");
            if (!o.Ok) yield break;
            yield return Wait(10f);
            yield return SkipDialogs();
            yield return Guard("light-scenes lobby", LsScene("arcade-lobby"), 150f);
            var all = PersistentContentManager.Instance.GetAllArcadeOfficalModesData();
            var mode = all ? all.GetArcadeModeAtIndex(0) : null;
            var maps = mode?.GetSceneDatas();
            if (mode == null || maps == null || maps.Length == 0) { Check("light-scenes: an official arcade mode with a map is listed", false); yield break; }
            Info($"light-scenes: arcade mode 0 '{mode.GetTitle()}', map 0 '{maps[0].GetMapDisplayName()}'");
            var lobby = UnitySingleton<ArcadeInstance>.Instance.GetLobbyInstance();
            lobby.ServerSetArcadeMode(ArcadeMode.Lobby, null, 0, 0);
            yield return Wait(1f);
            int loads0 = _sceneLoads;
            lobby.ServerSetArcadeMode(ArcadeMode.Game, null, 0, 0);
            yield return Until(() => InWorld(WorldKind.Arcade) && _sceneLoads > loads0, 180f, o);
            string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name.Replace(' ', '-');
            Check("light-scenes: the arcade map loads with a local character", o.Ok, $"kind {ModWorld.Kind} after {o.Seconds:0} s, scene '{scene}'");
            if (!o.Ok) yield break;
            yield return Wait(10f);
            yield return Guard("light-scenes arcade game", LsScene($"arcade-{scene}"), 150f);
        }

        /// <summary>WorldChecks' part: the village at noon (the control: the lighting must run there), then Space.</summary>
        private IEnumerator LightScenesWorld()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            yield return SetTimeAndWait(90f);
            yield return MoveTo(IslandSpots[1].Stand);
            yield return Guard("light-scenes island", LsScene("island-village"), 150f);
            Unpin();
            var tr = UnityEngine.Object.FindObjectOfType<WobblySceneTransition>();
            if (!tr) { Check("light-scenes: the island has its trip to Space", false); yield break; }
            if (!tr.IsRequirementsMet()) { Skip("light-scenes space", $"slot {SaveSlot.Value} hasn't done the astronaut training"); yield break; }
            var gi = UnitySingleton<GameInstance>.Instance;
            tr.ClientRequestTransition(Player1());
            var o = new Outcome();
            yield return Until(() => PromptButtons().Count > 0, 10f, o);
            var buttons = PromptButtons();
            if (buttons.Count == 0) { Check("light-scenes: the travel prompt shows", false); yield break; }
            buttons[0].onClick.Invoke();
            yield return Until(() => gi.GetActiveLoadScene() == LoadScene.Space && Player1() && Player1().GetPlayerCharacter(), 180f, o);
            Check("light-scenes: arrives in Space", o.Ok, $"{gi.GetActiveLoadScene()} after {o.Seconds:0} s");
            if (!o.Ok) yield break;
            yield return Wait(20f);   // the arrival cutscene and chunks
            yield return SkipDialogs();
            yield return Guard("light-scenes space", LsScene("space"), 150f);
        }

        // ---- one scene ----

        private IEnumerator LsScene(string name)
        {
            Camera cam = null;
            yield return Until(() => (cam = G1Cam()) != null, 15f);
            _light1d = ModField("_lighting");
            var meter = ModField("_meter");
            var lightOn = ModConfig("Lighting", "Enabled");
            if (!cam || _light1d == null || meter == null || lightOn == null) { Check($"light-scenes {name}: a camera, and the mod's lighting and meter", false); yield break; }
            string lightWas = lightOn.GetSerializedValue();
            bool linWas = (bool)_light1d.GetType().GetField("Linear").GetValue(_light1d), phyWas = (bool)_light1d.GetType().GetField("Physical").GetValue(_light1d);
            float t0 = LsNow;
            ForceHdr();
            NeutralLuts();
            Info($"light-scenes {name}: scene '{UnityEngine.SceneManagement.SceneManager.GetActiveScene().name}', kind {ModWorld.Kind}, camera hdr {cam.allowHDR}, " +
                 $"sky '{(RenderSettings.skybox ? RenderSettings.skybox.shader.name : "none")}', time {ModTime.TimeOfDay:0} (cycle {ModTime.HasCycle})");
            // The view pinned where the camera is: the same picture off and on, and the HUD hidden (its pixels would lift a
            // black frame's mean and pull the on/off ratio toward 1).
            var pos = cam.transform.position; var fwd = cam.transform.forward;
            yield return Pin(pos, pos + fwd * 10f);
            try
            {
                // Off: the mod's lighting feature off.
                lightOn.SetSerializedValue("false"); LightSet("Linear", false); LightSet("Physical", false);
                yield return Wait(2f);
                var off = default((float Mean, float Black)); int nanOff = -1;
                yield return LsFrame(cam, $"ls-{name}-off", (m, b, n) => { off = (m, b); nanOff = n; });
                // On: linear and physical, as the owner plays.
                lightOn.SetSerializedValue("true"); LightSet("Linear", true); LightSet("Physical", true);
                var say = new List<(float T, float Stops, float Target, float Q)>();
                yield return LsSay(meter, cam, 4f, say);
                var on = default((float Mean, float Black)); int nanOn = -1;
                yield return LsFrame(cam, $"ls-{name}-on", (m, b, n) => { on = (m, b); nanOn = n; });
                bool ran = G1On(cam);
                string why = G1Why(cam);
                Info($"light-scenes {name}: lighting off: mean {off.Mean:0.000}, black share {off.Black:P1}, NaN/inf {nanOff}; on: mean {on.Mean:0.000}, black share {on.Black:P1}, NaN/inf {nanOn}; " +
                     $"linear path {(ran ? "runs" : "doesn't run")} ({why})");
                if (name.StartsWith("island")) Check($"light-scenes {name}: the control: the linear path runs here", ran, why);
                else if (!ran) Info($"light-scenes {name}: the mod's linear lighting stands down here ({why})");
                Check($"light-scenes {name}: no NaN or infinity in the HDR target with the lighting on", nanOn == 0, $"{nanOn} of the pixels (off: {nanOff}; -1: not read)");
                // Black: a mean under 0.01, or 95% of the pixels under 1/255.
                Check($"light-scenes {name}: the frame isn't black with the lighting on", on.Mean >= 0.01f && on.Black < 0.95f, $"mean {on.Mean:0.000}, {on.Black:P1} black");
                // Sane: the mean display luminance between 0.02 and 0.9, and within 1.5 stops' worth of the lighting-off frame
                // (the meter's say is held to 1.5 stops up outdoors, 3 indoors; after the display curve that's about a factor
                // of 3 on the mean); a dark scene (off under 0.03) within 0.1 instead.
                bool sane = on.Mean >= 0.02f && on.Mean <= 0.9f && (off.Mean >= 0.03f ? on.Mean / off.Mean >= 1f / 3f && on.Mean / off.Mean <= 3f : Mathf.Abs(on.Mean - off.Mean) <= 0.1f);
                Check($"light-scenes {name}: the picture's mean luminance is sane and near the lighting-off frame", sane, $"on {on.Mean:0.000}, off {off.Mean:0.000}");

                // The exposure: after the view turns (30 degrees up), the meter's say must reach its target within its ease.
                bool sayOn = say.Any(s => !float.IsNaN(s.Q));
                if (!ran || !sayOn) Skip($"light-scenes {name}: the exposure settles within its ease", ran ? "the meter has no say here (no physical card)" : "the linear path doesn't run here");
                else
                {
                    yield return Pin(pos, pos + fwd * 10f + Vector3.up * 6f);
                    var step = new List<(float T, float Stops, float Target, float Q)>();
                    yield return LsSay(meter, cam, 8f, step);
                    yield return LsSettle(meter, name, step);
                }
                var errs = LsErrorsSince(t0);
                Check($"light-scenes {name}: no error from the mod in the log", errs.Count == 0, $"{errs.Count}: {string.Join(" | ", errs.Take(3))}");
            }
            finally
            {
                lightOn.SetSerializedValue(lightWas); LightSet("Linear", linWas); LightSet("Physical", phyWas);
                Unpin();
            }
        }

        /// <summary>A shot, the screen's mean luminance and black share, and the NaN or infinite pixels in the camera's HDR
        /// target before the image effects (-1 if not read).</summary>
        private IEnumerator LsFrame(Camera cam, string shot, Action<float, float, int> done)
        {
            yield return Frames(5);
            yield return G13Grab();
            var lum = G13Lum(_g13Grab);
            float mean = lum == null || lum.Length == 0 ? -1f : lum.Average();
            float black = lum == null || lum.Length == 0 ? 1f : lum.Count(v => v < 1f / 255f) / (float)lum.Length;
            yield return Shot(shot);
            int nan = -1;
            Color[] px = null;
            yield return G3Grab(cam, CameraEvent.BeforeImageEffects, r => px = r);
            if (px != null && !px.All(c => c.r == -1f && c.a == -1f))
                nan = px.Count(c => float.IsNaN(c.r) || float.IsNaN(c.g) || float.IsNaN(c.b) || float.IsInfinity(c.r) || float.IsInfinity(c.g) || float.IsInfinity(c.b));
            G3Ungrab();   // not G3Teardown: that unpins
            if (_g3Rt) { _g3Rt.Release(); UnityEngine.Object.Destroy(_g3Rt); _g3Rt = null; }
            done(mean, black, nan);
        }

        private static IEnumerator LsSay(object meter, Camera cam, float seconds, List<(float T, float Stops, float Target, float Q)> into)
        {
            var m = meter.GetType().GetMethod("SayOf");
            float t0 = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - t0 < seconds)
            {
                yield return null;
                var s = m.Invoke(meter, new object[] { cam });
                var st = s.GetType();
                into.Add((Time.realtimeSinceStartup - t0, (float)st.GetField("Item1").GetValue(s), (float)st.GetField("Item2").GetValue(s), (float)st.GetField("Item3").GetValue(s)));
            }
        }

        /// <summary>Settling after a step: J, the final target (the median over the last 2 s) less the say at the step; the
        /// time until the say stays within 0.1 stop of it; allowed tau ln(|J| / 0.1) x 1.5 + 1 s (tau the meter's ease that
        /// way, the 1 s the readings' delay). And no hunting: the target moves less than 0.3 stop over the last 3 s.</summary>
        private IEnumerator LsSettle(object meter, string name, List<(float T, float Stops, float Target, float Q)> s)
        {
            if (s.Count < 30) { Check($"light-scenes {name}: the exposure is sampled after the view turns", false, $"{s.Count} frames"); yield break; }
            var tail = s.Where(x => x.T >= s[s.Count - 1].T - 2f).Select(x => x.Target).OrderBy(x => x).ToList();
            float final = tail[tail.Count / 2];
            float j = final - s[0].Stops;
            float up = (float)meter.GetType().GetField("BrightenSeconds").GetValue(meter), down = (float)meter.GetType().GetField("DarkenSeconds").GetValue(meter);
            float tau = j > 0f ? up : down;
            float limit = tau * Mathf.Log(Mathf.Max(Mathf.Abs(j), 0.1f) / 0.1f) * 1.5f + 1f;
            float settled = float.NaN;
            for (int i = s.Count - 1; i >= 0; i--) { if (Mathf.Abs(s[i].Stops - final) > 0.1f) break; settled = s[i].T; }
            var last3 = s.Where(x => x.T >= s[s.Count - 1].T - 3f).Select(x => x.Target).ToList();
            float hunt = last3.Max() - last3.Min();
            Info($"light-scenes {name} exposure: step {j:+0.00;-0.00} stops (say {s[0].Stops:+0.00;-0.00} to target {final:+0.00;-0.00}), settled at {settled:0.00} s (allowed {limit:0.00} s), " +
                 $"target range over the last 3 s {hunt:0.00} stops; say every 0.5 s: {string.Join(" ", s.Where((x, i) => i % 30 == 0).Select(x => $"[{x.T:0.0} {x.Stops:+0.00;-0.00}/{x.Target:+0.00;-0.00}]"))}");
            Check($"light-scenes {name}: the exposure settles within its ease after the view turns, and doesn't hunt",
                  !float.IsNaN(settled) && settled <= limit && hunt < 0.3f, $"step {j:+0.00;-0.00} stops, settled at {settled:0.00} s of {limit:0.00} s allowed, target range {hunt:0.00} stops");
            yield break;
        }
    }
}
