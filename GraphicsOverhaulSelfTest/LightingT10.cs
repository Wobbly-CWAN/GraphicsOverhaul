// Graphics Overhaul self-test, mode light-t10: strategy.md T10, the interior gate (world-representation.md P6, P14). In each
// interior: the game's InAmbientTrigger against the same overlap test at the camera, the game's own indoor flag
// (GameplayCameraIndoorOutdoor.IsIndoors: four rays against Building and Road), what covers the camera (a ray up), the sun's
// intensity there, and how much of what the camera sees lies inside an AmbientTrigger (rays out from the eye; a point just in
// front of each hit is tested), which says whether the trigger colliders enclose the room. Interiors: the museum (a control,
// known good), the temple (in the main scene), the hospital, the bank and the Mall (special scenes their SpecialSceneArea loads
// when a player enters), Dream and Wizard_Forest (special scenes loaded here with WorldManager.LoadSpecialScene, as a solo host).
// One camera; noon, clear. The player moves only onto a floor a ray has found, so it never falls into an unloaded scene.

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
        private sealed class Interior
        {
            public string Name, LoadPath, SceneKey; public Vector3 Area, Probe; public Vector3 LookDir; public bool ExpectTrigger;
        }

        private const string SpecialRoot = "Game/Scenes/WobblyIsland/SpecialScenes/";

        // Probe: a point inside the room, below its ceiling; a ray down from it finds the floor. Area: where the player stands
        // first so the SpecialSceneArea loads the scene (null for scenes this test loads itself, or that are always there).
        private static readonly Interior[] T10Interiors =
        {
            new Interior { Name = "museum (control)", Probe = new Vector3(-627, 56, -286), LookDir = Vector3.right, ExpectTrigger = true },
            new Interior { Name = "temple", Probe = new Vector3(1161, 32, 853), LookDir = Vector3.right, ExpectTrigger = true },
            new Interior { Name = "hospital", SceneKey = "Hospital", Area = new Vector3(-179.8f, 50.7f, 21.1f), Probe = new Vector3(-154, 44, 18), LookDir = Vector3.right },
            new Interior { Name = "bank", SceneKey = "Bank", Area = new Vector3(-288.5f, 42.4f, -167.8f), Probe = new Vector3(-289, 43, -169), LookDir = Vector3.forward, ExpectTrigger = true },
            new Interior { Name = "Mall (no trigger in the data)", SceneKey = "Mall", Area = new Vector3(275.5f, 46.7f, -208f), Probe = new Vector3(281, 42.5f, -236), LookDir = Vector3.forward },
            new Interior { Name = "Dream", SceneKey = "Dream_Map", LoadPath = SpecialRoot + "WobblyIsland_Special_Dream", Probe = new Vector3(-915, -262, 683), LookDir = Vector3.left, ExpectTrigger = true },
            new Interior { Name = "Wizard_Forest", SceneKey = "Wizard_Forest", LoadPath = SpecialRoot + "WobblyIsland_Special_Wizard_Forest", Probe = new Vector3(-209, -229, 242), LookDir = Vector3.right, ExpectTrigger = true },
        };

        private static string LoadedScenes() => string.Join(", ", Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt).Where(s => s.isLoaded).Select(s => s.name));
        private static bool SceneLoaded(string key) => Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt).Any(s => s.isLoaded && (s.name.Contains(key) || s.path.Contains(key)));
        private static bool InsideAmbientArea(Vector3 p) => Physics.OverlapSphere(p, 0.01f, int.MaxValue, QueryTriggerInteraction.Collide).Any(c => c && c.GetComponentInParent<AmbientTrigger>() != null);

        private IEnumerator LightT10()
        {
            Info("light-t10: strategy.md T10, the interior gate (P6, P14), one camera, noon");
            bool ready = false;
            yield return LightSetup(r => ready = r);
            if (!ready) yield break;
            Info($"light-t10: scenes loaded at the start: {LoadedScenes()}");
            foreach (var it in T10Interiors)
                yield return Guard($"T10 {it.Name}", InteriorGate(it), 150f);
            // Back outside, and the scenes this test loaded let go.
            var village = IslandSpots[0];
            yield return MoveTo(village.Stand);
            var wm = UnityEngine.Object.FindObjectOfType<WorldManager>();
            foreach (var it in T10Interiors.Where(i => i.LoadPath != null))
                if (wm) Info($"T10 {it.Name}: UnloadSpecialScene -> {wm.UnloadSpecialScene(it.LoadPath)}");
            yield return Wait(5f);
            Info($"light-t10: scenes loaded at the end: {LoadedScenes()}");
            ResolutionOk("end");
        }

        private IEnumerator InteriorGate(Interior it)
        {
            Info($"--- T10 {it.Name} ---");
            // 1. The scene: loaded by this test, by the area when the player enters, or always there.
            if (it.LoadPath != null)
            {
                var wm = UnityEngine.Object.FindObjectOfType<WorldManager>();
                if (!wm) { Check($"T10 {it.Name}: the WorldManager exists", false); yield break; }
                bool asked = wm.LoadSpecialScene(it.LoadPath);
                float t0 = Time.realtimeSinceStartup;
                while (!SceneLoaded(it.SceneKey) && Time.realtimeSinceStartup - t0 < 40f) yield return null;
                Check($"T10 {it.Name}: LoadSpecialScene loads it from a solo host", SceneLoaded(it.SceneKey),
                    $"LoadSpecialScene returned {asked}; '{it.SceneKey}' loaded after {Time.realtimeSinceStartup - t0:0.0} s; scenes: {LoadedScenes()}");
                if (!SceneLoaded(it.SceneKey)) yield break;
            }
            else if (it.SceneKey != null)
            {
                yield return MoveTo(it.Area, ground: false);   // dropped in at the area trigger's centre, so the area surely sees the player
                float t0 = Time.realtimeSinceStartup;
                while (!SceneLoaded(it.SceneKey) && Time.realtimeSinceStartup - t0 < 30f) yield return null;
                Info($"T10 {it.Name}: '{it.SceneKey}' {(SceneLoaded(it.SceneKey) ? "loaded" : "not loaded")} {Time.realtimeSinceStartup - t0:0.0} s after standing in its area; scenes: {LoadedScenes()}");
            }
            yield return Frames(30);

            // 2. The floor under the probe point, and the ceiling over it.
            if (!Physics.Raycast(it.Probe, Vector3.down, out var floor, 40f, ~0, QueryTriggerInteraction.Ignore))
            {
                Check($"T10 {it.Name}: a floor under the probe point", false, $"nothing within 40 m under ({it.Probe.x:0},{it.Probe.y:0},{it.Probe.z:0}); scenes: {LoadedScenes()}");
                yield break;
            }
            yield return MoveTo(floor.point, ground: false);
            var eye = floor.point + Vector3.up * 1.7f;
            yield return Pin(eye, eye + it.LookDir * 10f);
            yield return Wait(2.5f);   // the 0.5 s ambient tick, the 0.2 s indoor rays (read a tick late), the fog blend
            var mc = ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0);
            var cam = mc?.Camera;
            if (!cam) { Check($"T10 {it.Name}: player 1's camera", false); yield break; }
            var camPos = cam.transform.position;
            yield return Shot($"light-t10-{it.Name.Split(' ')[0]}");

            bool game = mc.InAmbientTrigger, ours = InsideAmbientArea(camPos);
            string trigger = Physics.OverlapSphere(camPos, 0.01f, int.MaxValue, QueryTriggerInteraction.Collide)
                .Select(c => c ? c.GetComponentInParent<AmbientTrigger>() : null).FirstOrDefault(t => t != null)?.name ?? "none";
            bool? indoors = null;
            try { indoors = (mc.GameCamera as GameplayCamera)?.GetGameplayCameraIndoorOutdoor()?.IsIndoors(); } catch (Exception e) { Info($"T10 {it.Name}: IsIndoors threw {e.GetType().Name}"); }
            string up = Physics.Raycast(camPos, Vector3.up, out var roof, 500f, ~0, QueryTriggerInteraction.Ignore)
                ? $"{roof.distance:0.0} m up '{roof.collider.name}' (layer {LayerMask.LayerToName(roof.collider.gameObject.layer)})" : "open sky (nothing within 500 m)";
            var sun = ModTime.Sun;
            Info($"T10 {it.Name}: camera ({camPos.x:0.0},{camPos.y:0.0},{camPos.z:0.0}), floor '{floor.collider.name}'; InAmbientTrigger {game} (overlap test {ours}, trigger '{trigger}'); " +
                 $"IsIndoors {(indoors.HasValue ? indoors.Value.ToString() : "unknown")}; covered by: {up}; sun intensity {(sun ? sun.intensity : -1f):0.00}, ambient {RenderSettings.ambientMode} {C(RenderSettings.ambientSkyColor)}");
            Check($"T10 {it.Name}: the game's InAmbientTrigger matches the overlap test at the camera", game == ours, $"game {game}, overlap {ours}");
            if (it.ExpectTrigger) Info($"T10 {it.Name}: the data says a trigger covers it; at the camera: {(ours ? "yes" : "NO")}");

            // 3. Enclosure: what the camera can see from here, and how much of it lies inside an AmbientTrigger.
            int rays = 0, hits = 0, inside = 0, escaped = 0;
            var byPitch = new Dictionary<int, (int hit, int inside)>();
            foreach (var pitch in new[] { -25, 0, 25, 60 })
                for (int k = 0; k < 48; k++)
                {
                    float yaw = k * 7.5f * Mathf.Deg2Rad, p = pitch * Mathf.Deg2Rad;
                    var dir = new Vector3(Mathf.Cos(p) * Mathf.Cos(yaw), Mathf.Sin(p), Mathf.Cos(p) * Mathf.Sin(yaw));
                    rays++;
                    if (!Physics.Raycast(camPos, dir, out var h, 150f, ~0, QueryTriggerInteraction.Ignore)) { escaped++; continue; }
                    if (h.distance < 0.6f) continue;
                    hits++;
                    bool inArea = InsideAmbientArea(h.point - dir * 0.5f);
                    if (inArea) inside++;
                    byPitch.TryGetValue(pitch, out var bp);
                    byPitch[pitch] = (bp.hit + 1, bp.inside + (inArea ? 1 : 0));
                }
            Info($"T10 {it.Name}: enclosure: of {rays} rays, {escaped} reach 150 m without a hit; of {hits} surfaces seen, {inside} ({(hits > 0 ? inside / (float)hits : 0f):P0}) lie inside an AmbientTrigger; " +
                 "by pitch: " + string.Join(", ", byPitch.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key} deg {kv.Value.inside}/{kv.Value.hit}")));
        }
    }
}
