// The rig's runs, one scene kind each: rig-island (island and interiors at four times of day), rig-space, rig-arcade (the
// lobby and one map of each official mode). Positions come from the probe's LogPlaces output on 1.2.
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
        // 15 morning, 90 noon, 160 late afternoon, 250 night (day runs 0 to 180).
        private static readonly float[] DayTimes = { 15f, 90f, 160f, 250f };

        private static Spot Over(string name, Vector3 stand, float height, Vector3 look) => new Spot(name, stand, stand + Vector3.up * height, look);

        private static readonly Spot[] IslandSpots =
        {
            Over("village", new Vector3(293, 31, 10), 30f, new Vector3(100, 30, -150)),
            new Spot("street", new Vector3(293, 31, 10), new Vector3(301, 34, 18), new Vector3(293, 31.5f, 10)),
            new Spot("city", new Vector3(-294, 39, -169), new Vector3(-250, 80, -110), new Vector3(-330, 40, -230)),
            Over("jungle", new Vector3(744, 71, 691), 30f, new Vector3(1000, 40, 800)),
            Over("snow-mountain", new Vector3(-66, 248, 809), 20f, new Vector3(0, 150, 400)),
            Over("farm", new Vector3(-1043, 56, 14), 25f, new Vector3(-850, 55, -150)),
            Over("paradise", new Vector3(528, 17, -1075), 25f, new Vector3(600, 10, -1250)),
        };

        // Inside an AmbientTrigger: the game's indoor ambient follows the gameplay camera's position.
        private static readonly Spot[] InteriorSpots =
        {
            new Spot("museum", new Vector3(-627, 53, -286), new Vector3(-627, 56, -286), new Vector3(-610, 55, -286), interior: true),
            new Spot("cave", new Vector3(1214, 3, 921), new Vector3(1214, 6, 921), new Vector3(1230, 4, 921), interior: true),
            // The jungle temple, the owner's main reference: its door icon ("Ancient Wobbly Trials", "Mysterious Door").
            new Spot("temple", new Vector3(1161, 29, 853), new Vector3(1161, 32, 853), new Vector3(1175, 31, 853), interior: true),
        };

        private IEnumerator RigIsland()
        {
            ForceHdr();
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            // One view in the slot's own weather first (1.2's Christmas snow is often foggy: no sun shadows), then clear weather.
            yield return Guard("rig village, own weather", ShootSpot(IslandSpots[0], new[] { 90f }, "-own-weather"), 120f);
            yield return ClearWeather();
            foreach (var s in IslandSpots) yield return Guard($"rig {s.Name}", ShootSpot(s, DayTimes), 180f);
            foreach (var s in InteriorSpots) yield return Guard($"rig {s.Name}", ShootSpot(s, new[] { 90f, 250f }), 120f);
            Unpin();
        }

        /// <summary>Views from where the player stands: the game's own camera with the HUD hidden, then a high view behind.</summary>
        private IEnumerator AroundPlayer(string name, float[] times)
        {
            ForceHdr();   // each scene adds its camera again
            var pc = Player1();
            var ch = pc ? pc.GetPlayerCharacter() : null;
            var cam = ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            if (!ch || !cam) { Check($"rig {name}: player 1 has a character and a camera", false); yield break; }
            var at = ch.GetPlayerTransform().position;
            var fwd = Vector3.ProjectOnPlane(cam.transform.forward, Vector3.up).normalized;
            if (fwd.sqrMagnitude < 0.5f) fwd = Vector3.forward;
            Info($"rig {name}: player at ({at.x:0.0},{at.y:0.0},{at.z:0.0}), camera {cam.transform.position}, time {ModTime.TimeOfDay:0}, cycle {ModTime.HasCycle}");
            foreach (var t in times)
            {
                if (ModTime.HasCycle && times.Length > 1) yield return SetTimeAndWait(t);
                NeutralLuts();
                string tag = times.Length > 1 ? $"-t{t:000}" : "";
                pc.SetAllUIVisible(false);
                yield return Frames(5);
                yield return Shot($"{name}-player{tag}");
                if (_withLook) { yield return LookOn(); yield return Shot($"{name}-player{tag}-look"); LookOff(); yield return Frames(5); }
                yield return Pin(at + Vector3.up * 18f - fwd * 25f, at + fwd * 40f);
                yield return Wait(1f);
                yield return Shot($"{name}-high{tag}");
                if (_withLook) { yield return LookOn(); yield return Shot($"{name}-high{tag}-look"); LookOff(); yield return Frames(5); }
                Unpin();
                yield return Frames(10);
            }
            pc.SetAllUIVisible(true);
        }

        /// <summary>"Allow HDR" on for the rig's cameras (the game's default; the test copy has it off), put back in Restore.</summary>
        private bool _hdrForced;

        private void ForceHdr()
        {
            _hdrForced = true;
            foreach (var c in ModCameras.All)
            {
                var cam = c.Camera;
                if (!cam || cam.allowHDR) continue;
                cam.allowHDR = true;
                _restore.Add(() => { if (cam) cam.allowHDR = false; });
            }
            Info($"rig: HDR {string.Join(", ", ModCameras.All.Select(c => c.Camera ? c.Camera.allowHDR.ToString() : "?"))}");
        }

        // ---- Space: the game's own trip (needs the astronaut training on the slot) ----

        private IEnumerator RigSpace()
        {
            var gi = UnitySingleton<GameInstance>.Instance;
            var tr = UnityEngine.Object.FindObjectOfType<WobblySceneTransition>();
            if (!tr) { Check("rig space: the island has its trip to Space", false); yield break; }
            if (!tr.IsRequirementsMet()) { Skip("rig space", $"slot {SaveSlot.Value} hasn't done the astronaut training"); yield break; }
            tr.ClientRequestTransition(Player1());
            var o = new Outcome();
            yield return Until(() => PromptButtons().Count > 0, 10f, o);
            var buttons = PromptButtons();
            if (buttons.Count == 0) { Check("rig space: the travel prompt shows", false); yield break; }
            buttons[0].onClick.Invoke();   // Yes comes first
            yield return Until(() => gi.GetActiveLoadScene() == LoadScene.Space && Player1() && Player1().GetPlayerCharacter(), 180f, o);
            Check("rig space: arrives in Space", o.Ok, $"{gi.GetActiveLoadScene()} after {o.Seconds:0} s");
            if (!o.Ok) yield break;
            yield return Wait(20f);   // the arrival cutscene and chunks
            yield return SkipDialogs();
            LogEnvironment("space");
            LogPlaces("space");
            yield return AroundPlayer("space", new[] { ModTime.TimeOfDay });
        }

        private static List<UnityEngine.UI.Button> PromptButtons()
        {
            var list = new List<UnityEngine.UI.Button>();
            foreach (var p in UnityEngine.Object.FindObjectsOfType<UIPlayerBasedPromptBasicPrompt>())
                foreach (var b in p.GetComponentsInChildren<UnityEngine.UI.Button>())
                    if (b && b.isActiveAndEnabled && b.interactable) list.Add(b);
            return list;
        }

        // ---- the arcade: straight from the main menu into the lobby, then one map of each official mode ----

        protected override IEnumerator Run()
        {
            if (_mode.Value == "light-scenes") { yield return LightScenesRun(); yield break; }
            if (_mode.Value != "rig-arcade") { yield return base.Run(); yield break; }
            yield return Wait(3f);
            yield return Guard("main menu", MenuChecks());
            yield return Guard("rig arcade", RigArcade(), 1500f);
            Finish();
        }

        private int _sceneLoads;
        private readonly List<string> _sceneNames = new List<string>();

        protected override void SceneLoaded(UnityEngine.SceneManagement.Scene scene, UnityEngine.SceneManagement.LoadSceneMode mode)
        {
            if (scene.name.Contains("_") && scene.name.Contains(",")) return;   // map chunks
            _sceneLoads++; _sceneNames.Add($"{scene.name} ({mode})");
        }

        private static bool InWorld(WorldKind k) => ModWorld.Kind == k && Player1() && Player1().GetPlayerCharacter();

        private IEnumerator RigArcade()
        {
            var o = new Outcome();
            yield return Until(() => SaveGameManager.Instance != null && SaveGameManager.Instance.GetSaveInfoData() != null, 60f, o);
            if (!o.Ok) { Check("rig arcade: the save list loads", false); yield break; }
            Info($"loading save slot {SaveSlot.Value} into the arcade lobby");
            SaveGameManager.Instance.SetActiveSlot(s => UnitySingleton<GameInstance>.Instance.Play(false, LoadScene.Arcade_Lobby, WobblyNetworkFilter.Arcade), SaveSlot.Value);
            yield return Until(() => InWorld(WorldKind.ArcadeLobby), 180f, o);
            Check("rig arcade: the lobby loads with a local character", o.Ok, $"kind {ModWorld.Kind} after {o.Seconds:0} s");
            if (!o.Ok) yield break;
            yield return Wait(10f);
            yield return SkipDialogs();
            LogEnvironment("arcade lobby");
            LogPlaces("arcade lobby");
            yield return AroundPlayer("lobby", new[] { ModTime.TimeOfDay });

            var all = PersistentContentManager.Instance.GetAllArcadeOfficalModesData();
            var picks = new List<KeyValuePair<int, int>>();
            for (int m = 0; m < 10; m++)
            {
                var mode = all ? all.GetArcadeModeAtIndex(m) : null;
                if (mode == null) break;
                var maps = mode.GetSceneDatas() ?? new ArcadeOfficalModeSceneData[0];
                Info($"arcade mode {m} '{mode.GetTitle()}': " + string.Join(", ", maps.Select((d, i) => $"{i} '{d.GetMapDisplayName()}'")));
                if (maps.Length > 0) picks.Add(new KeyValuePair<int, int>(m, 0));
                int snow = Array.FindIndex(maps, d => (d.GetMapDisplayName() ?? "").IndexOf("snow", StringComparison.OrdinalIgnoreCase) >= 0);
                if (snow > 0) picks.Add(new KeyValuePair<int, int>(m, snow));
            }
            Check("rig arcade: the official modes are listed", picks.Count > 0);

            foreach (var pick in picks)
                yield return Guard($"rig arcade {pick.Key}/{pick.Value}", ArcadeMap(pick.Key, pick.Value), 300f);
        }

        private IEnumerator ArcadeMap(int mode, int map)
        {
            var o = new Outcome();
            if (ModWorld.Kind != WorldKind.ArcadeLobby)
            {
                UnitySingleton<GameInstance>.Instance.Load(LoadScene.Arcade_Lobby);
                yield return Until(() => InWorld(WorldKind.ArcadeLobby), 180f, o);
                if (!o.Ok) { Check($"rig arcade: back in the lobby before {mode}/{map}", false, $"kind {ModWorld.Kind}"); yield break; }
                yield return Wait(5f);
            }
            var lobby = UnitySingleton<ArcadeInstance>.Instance.GetLobbyInstance();
            lobby.ServerSetArcadeMode(ArcadeMode.Lobby, null, mode, map);
            yield return Wait(1f);
            int loads0 = _sceneLoads;
            lobby.ServerSetArcadeMode(ArcadeMode.Game, null, mode, map);
            // Kind may flip with the mode before the map loads, so also wait for a scene to load (single or additive).
            yield return Until(() => InWorld(WorldKind.Arcade) && _sceneLoads > loads0, 180f, o);
            Info($"rig arcade: scenes loaded for {mode}/{map}: {string.Join(", ", _sceneNames.Skip(loads0))}");
            Check($"rig arcade: map {mode}/{map} loads with a local character", o.Ok, $"kind {ModWorld.Kind} after {o.Seconds:0} s, scene '{UnityEngine.SceneManagement.SceneManager.GetActiveScene().name}'");
            if (!o.Ok) yield break;
            yield return Wait(10f);
            string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name.Replace(' ', '-');
            LogEnvironment($"arcade {scene}");
            yield return AroundPlayer($"arcade-{scene}", new[] { ModTime.TimeOfDay });
        }
    }
}
