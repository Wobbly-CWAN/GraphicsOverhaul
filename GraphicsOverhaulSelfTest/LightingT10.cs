// Graphics Overhaul self-test, mode light-t10: strategy.md T10, the interior gate (world-representation.md P6, P14). Both
// gates read the camera's position, so the camera alone is pinned; the player moves only to make an area load its scene.
//   - Readings at each eye: the game's InAmbientTrigger and the same overlap test, the game's indoor flag
//     (GameplayCameraIndoorOutdoor.IsIndoors: four slanted rays against Building and Road, every 0.2 s, read a tick late),
//     what covers the eye (a ray up), whether the eye sits inside geometry, the sun's intensity and the ambient.
//   - The indoor flag's controls: an open village spot and a village street, and a line of eyes from inside the hospital out
//     across the street, every 5 m.
//   - Interiors: the hospital, the city bank's lobby and its vault (WobblyIsland_Special_Bank, loaded here with
//     LoadSpecialScene, which holds the BankTrigger), the Mall, the museum (the camera at its trigger's centre: the control),
//     Dream and Wizard_Forest (LoadSpecialScene).
//   - Enclosure per loaded special scene: the share of its non-empty renderers whose centres lie inside an AmbientTrigger.
// One camera; noon, clear.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private const string SpecialRoot = "Game/Scenes/WobblyIsland/SpecialScenes/";

        private static string LoadedScenes() => string.Join(", ", Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt).Where(s => s.isLoaded).Select(s => s.name));
        private static Scene FindScene(string key) => Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt).FirstOrDefault(s => s.isLoaded && s.name == key);
        private static bool SceneLoaded(string key) => FindScene(key).IsValid();
        private static AmbientTrigger TriggerAt(Vector3 p) => Physics.OverlapSphere(p, 0.01f, int.MaxValue, QueryTriggerInteraction.Collide)
            .Select(c => c ? c.GetComponentInParent<AmbientTrigger>() : null).FirstOrDefault(t => t != null);

        private IEnumerator LightT10()
        {
            Info("light-t10: strategy.md T10, the interior gate (P6, P14), one camera, noon; the camera alone is pinned");
            var mode = typeof(SystemInfo).GetProperty("renderingThreadingMode")?.GetValue(null);
            Info($"light-t10: rendering threading mode {mode ?? "(no such property)"}, graphicsMultiThreaded {SystemInfo.graphicsMultiThreaded}");
            bool ready = false;
            yield return LightSetup(r => ready = r);
            if (!ready) yield break;

            // ---- the indoor flag's controls: open ground ----
            yield return MoveTo(IslandSpots[1].Stand);
            var village = IslandSpots[0];
            bool openIndoors = true;
            yield return Gates("village, open view", village.Eye, village.Look, r => openIndoors = r.indoors == true);
            Check("T10: the indoor flag is false at an open village view (its control)", !openIndoors, $"IsIndoors {openIndoors}");
            yield return Gates("village street", IslandSpots[1].Eye, IslandSpots[1].Look, null);

            // ---- the hospital, and a line of eyes from inside it out across the street ----
            yield return LoadByArea("hospital", "WobblyIsland_Special_City_Hospital", new Vector3(-179.8f, 50.7f, 21.1f));
            // A cross of eyes from inside the hospital outwards, 5 m apart, 40 m each way: the indoor flag against what's overhead.
            var tally = new Dictionary<string, int>();
            var centre = new Vector3(-154f, 43f, 18f);
            foreach (var dir in new[] { Vector3.forward, Vector3.back, Vector3.left, Vector3.right })
                for (int k = dir == Vector3.forward ? 0 : 1; k <= 8; k++)
                {
                    var eye = centre + dir * (5f * k);
                    GateReading g = default;
                    yield return Gates($"hospital cross ({eye.x:0},{eye.z:0})", eye, eye + dir * 10f, r => g = r);
                    string key = $"{(g.inGeometry ? "in geometry" : g.open ? "open sky above" : "a roof above")}, IsIndoors {(g.indoors.HasValue ? g.indoors.Value.ToString() : "unknown")}";
                    tally[key] = tally.TryGetValue(key, out var n) ? n + 1 : 1;
                }
            Info("T10 hospital cross, the indoor flag against what's overhead: " + string.Join("; ", tally.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}: {kv.Value}")));

            // ---- the bank: the lobby (by its area) and the vault (LoadSpecialScene) ----
            yield return LoadByArea("city bank", "WobblyIsland_Special_City_Bank", new Vector3(-288.5f, 42.4f, -167.8f));
            yield return LoadByCall("bank vault", "WobblyIsland_Special_Bank");
            yield return Gates("city bank lobby", new Vector3(-289f, 41.1f, -169f), new Vector3(-289f, 41.1f, -159f), null);
            var vault = FindScene("WobblyIsland_Special_Bank");
            var bankTrig = vault.IsValid() ? TriggersIn(vault).FirstOrDefault() : null;
            if (bankTrig) yield return Gates($"bank vault, at '{bankTrig.GetComponentInParent<AmbientTrigger>().name}' centre", bankTrig.bounds.center, bankTrig.bounds.center + Vector3.forward * 10f, null);
            else Info("T10 bank vault: no enabled trigger collider in its scene");

            // ---- the Mall ----
            yield return LoadByArea("Mall", "WobblyIsland_Special_Mall", new Vector3(275.5f, 46.7f, -208f));
            yield return Gates("Mall", new Vector3(281f, 42.5f, -236f), new Vector3(281f, 42.5f, -226f), null);

            // ---- the museum: the control, the camera at its nearest trigger's centre ----
            var museum = new Vector3(-627f, 56f, -286f);
            yield return MoveTo(new Vector3(-627f, 53f, -286f));
            yield return Wait(2f);
            var near = UnityEngine.Object.FindObjectsOfType<AmbientTrigger>()
                .SelectMany(t => t.GetComponentsInChildren<Collider>().Where(c => c.enabled && c.gameObject.activeInHierarchy))
                .OrderBy(c => (c.bounds.center - museum).sqrMagnitude).FirstOrDefault();
            if (near && (near.bounds.center - museum).magnitude < 200f)
            {
                var t = near.GetComponentInParent<AmbientTrigger>();
                bool inMuseum = false;
                yield return Gates($"museum, at '{t.name}' centre (scene '{t.gameObject.scene.name}', size {near.bounds.size})", near.bounds.center, near.bounds.center + Vector3.right * 10f, r => inMuseum = r.game);
                Check("T10 museum (control): with the camera at its trigger's centre, InAmbientTrigger is true", inMuseum, $"trigger '{t.name}'");
            }
            else Check("T10 museum (control): a trigger within 200 m of the museum", false, near ? $"nearest at {(near.bounds.center - museum).magnitude:0} m" : "none loaded");

            // ---- Dream and Wizard_Forest ----
            yield return LoadByCall("Dream", "WobblyIsland_Special_Dream", "WobblyIsland_Special_Dream_Map");
            yield return MoveTo(new Vector3(-1057.7f, -296.6f, 703.7f), ground: false);   // run b's floor, so the player is in the scene too
            yield return Gates("Dream", new Vector3(-1057.7f, -294.9f, 703.7f), new Vector3(-1047.7f, -294.9f, 703.7f), null);
            yield return LoadByCall("Wizard_Forest", "WobblyIsland_Special_Wizard_Forest");
            yield return MoveTo(new Vector3(-163.4f, -205.3f, 177.1f), ground: false);
            yield return Gates("Wizard_Forest", new Vector3(-163.4f, -203.6f, 177.1f), new Vector3(-153.4f, -203.6f, 177.1f), null);

            // ---- enclosure per loaded special scene ----
            foreach (var name in new[] { "WobblyIsland_Special_City_Hospital", "WobblyIsland_Special_City_Bank", "WobblyIsland_Special_Bank", "WobblyIsland_Special_Mall",
                                         "WobblyIsland_Special_Mall_Upstairs", "WobblyIsland_Special_Dream_Map", "WobblyIsland_Special_Wizard_Forest" })
            {
                var sc = FindScene(name);
                if (!sc.IsValid()) { Info($"T10 enclosure '{name}': not loaded now"); continue; }
                var rs = sc.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<Renderer>())
                    .Where(r => r.enabled && r.bounds.size.sqrMagnitude > 0.01f).ToList();
                int inside = rs.Count(r => TriggerAt(r.bounds.center) != null);
                var trig = TriggersIn(sc);
                Info($"T10 enclosure '{name}': {inside} of {rs.Count} non-empty renderers ({(rs.Count > 0 ? inside / (float)rs.Count : 0f):P0}) have their centre inside an AmbientTrigger; " +
                     $"{trig.Count} enabled trigger colliders in the scene");
            }

            // ---- back out ----
            yield return MoveTo(IslandSpots[1].Stand);
            Unpin();
            var wm = UnityEngine.Object.FindObjectOfType<WorldManager>();
            foreach (var p in new[] { "WobblyIsland_Special_Dream", "WobblyIsland_Special_Wizard_Forest", "WobblyIsland_Special_Bank" })
                if (wm) Info($"T10: UnloadSpecialScene({p}) -> {wm.UnloadSpecialScene(SpecialRoot + p)}");
            yield return Wait(5f);
            Info($"light-t10: scenes loaded at the end: {LoadedScenes()}");
            ResolutionOk("end");
        }

        private static List<Collider> TriggersIn(Scene s) => s.GetRootGameObjects()
            .SelectMany(g => g.GetComponentsInChildren<AmbientTrigger>())
            .SelectMany(t => t.GetComponentsInChildren<Collider>().Where(c => c.enabled && c.gameObject.activeInHierarchy)).ToList();

        private IEnumerator LoadByArea(string label, string scene, Vector3 area)
        {
            yield return MoveTo(area, ground: false);   // dropped in at the area trigger's centre, so the area sees the player
            float t0 = Time.realtimeSinceStartup;
            while (!SceneLoaded(scene) && Time.realtimeSinceStartup - t0 < 30f) yield return null;
            Info($"T10 {label}: '{scene}' {(SceneLoaded(scene) ? "loaded" : "NOT loaded")} {Time.realtimeSinceStartup - t0:0.0} s after the player stood in its area");
        }

        private IEnumerator LoadByCall(string label, string path, string waitFor = null)
        {
            var wm = UnityEngine.Object.FindObjectOfType<WorldManager>();
            if (!wm) { Check($"T10 {label}: the WorldManager exists", false); yield break; }
            waitFor ??= path;
            bool asked = wm.LoadSpecialScene(SpecialRoot + path);
            float t0 = Time.realtimeSinceStartup;
            while (!SceneLoaded(waitFor) && Time.realtimeSinceStartup - t0 < 40f) yield return null;
            Check($"T10 {label}: LoadSpecialScene loads it from a solo host", SceneLoaded(waitFor),
                $"returned {asked}; '{waitFor}' {(SceneLoaded(waitFor) ? "loaded" : "not loaded")} after {Time.realtimeSinceStartup - t0:0.0} s");
        }

        private struct GateReading { public bool game, ours, open, inGeometry; public bool? indoors; }

        /// <summary>Pins the camera at the eye, waits out the game's ticks, and logs both gates and what's around.</summary>
        private IEnumerator Gates(string label, Vector3 eye, Vector3 look, Action<GateReading> result)
        {
            yield return Pin(eye, look);
            yield return Wait(1.0f);   // the 0.5 s ambient tick; the 0.2 s indoor rays, read a tick late
            var mc = ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0);
            var cam = mc?.Camera;
            if (!cam) { Check($"T10 {label}: player 1's camera", false); yield break; }
            var p = cam.transform.position;
            var r = new GateReading { game = mc.InAmbientTrigger };
            var trig = TriggerAt(p);
            r.ours = trig != null;
            try { r.indoors = (mc.GameCamera as GameplayCamera)?.GetGameplayCameraIndoorOutdoor()?.IsIndoors(); } catch (Exception e) { Info($"T10 {label}: IsIndoors threw {e.GetType().Name}"); }
            r.open = !Physics.Raycast(p, Vector3.up, out var roof, 500f, ~0, QueryTriggerInteraction.Ignore);
            string up = r.open ? "open sky" : $"{roof.distance:0.0} m up '{roof.collider.name}' ({LayerMask.LayerToName(roof.collider.gameObject.layer)})";
            bool inGeometry = r.inGeometry = Physics.CheckSphere(p, 0.2f, ~0, QueryTriggerInteraction.Ignore);
            var sun = ModTime.Sun;
            Info($"T10 {label}: eye ({p.x:0.0},{p.y:0.0},{p.z:0.0}){(inGeometry ? " INSIDE GEOMETRY" : "")}: InAmbientTrigger {r.game} (overlap {r.ours}, '{trig?.name ?? "none"}'), " +
                 $"IsIndoors {(r.indoors.HasValue ? r.indoors.Value.ToString() : "unknown")}; above: {up}; sun {(sun ? sun.intensity : -1f):0.00}, ambient {C(RenderSettings.ambientSkyColor)}");
            Check($"T10 {label}: the game's InAmbientTrigger matches the overlap test at the camera", r.game == r.ours, $"game {r.game}, overlap {r.ours}");
            result?.Invoke(r);
        }
    }
}
