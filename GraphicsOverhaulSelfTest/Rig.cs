// The rig: fixed-view screenshots for the owner's contact sheets. The camera is pinned with a bare CameraFocusLookAt (the way the
// game's TrailerMaker does it), the HUD is hidden, the clock is frozen, and the player stands near the view so its chunks load.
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
        /// <summary>One view: where the player stands (so chunks load), where the camera is and what it looks at.</summary>
        private sealed class Spot
        {
            public string Name;
            public Vector3 Stand, Eye, Look;
            public bool Interior;   // stand as given (a ray from above would hit the roof) and check the camera is in an ambient area
            public Spot(string name, Vector3 stand, Vector3 eye, Vector3 look, bool interior = false) { Name = name; Stand = stand; Eye = eye; Look = look; Interior = interior; }
        }

        /// <summary>An interior's floor near its stand: the stand marks where its ambient area is, which may be under the floor
        /// (the museum's put the player under the map). Rays down from heights above the stand, keeping the highest hit with 2 m
        /// of headroom and a roof within 30 m over it (a ray from above the roof lands on the roof, open to the sky). Not the
        /// lowest: the ground under a building raised on posts has its floor for a roof (every museum shot was taken from there).
        /// Null: none.</summary>
        private static Vector3? InteriorFloor(Spot s)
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
                if (best == null || p.y > best.Value.y) best = p;
            }
            return best;
        }

        /// <summary>Into an interior spot: to its stand first, then onto its real floor once one is found (up to 8 s), pinned to
        /// its view, the eye and look raised as the stand is, when pin is set. The world streams in 100 m chunks, so from afar the
        /// rooms aren't loaded and no floor can be found (wxsnow-w2: "no floor found", the shot from under the museum again).
        /// got gets the view (stand, eye, look); with no floor, the spot's own.</summary>
        private IEnumerator GoInside(Spot s, bool pin = true, Action<(Vector3 Stand, Vector3 Eye, Vector3 Look)> got = null)
        {
            yield return MoveTo(s.Stand, ground: false);
            Vector3? f = InteriorFloor(s);
            for (float t = 0f; t < 8f && f == null; t += 0.5f)
            {
                yield return Wait(0.5f);
                f = InteriorFloor(s);
            }
            Info(f == null ? $"rig: {s.Name}: no floor found near its stand; its own view kept" : $"rig: {s.Name}: floor at {f.Value} (the stand {s.Stand})");
            var view = (Stand: s.Stand, Eye: s.Eye, Look: s.Look);
            if (f != null)
            {
                var stand = f.Value + Vector3.up * 0.4f;
                var dy = Vector3.up * (stand.y - s.Stand.y);
                view = (stand, s.Eye + dy, s.Look + dy);
                yield return MoveTo(view.Stand, ground: false);
            }
            if (pin) yield return Pin(view.Eye, view.Look);
            got?.Invoke(view);
        }

        /// <summary>A rig ability (weather-design.md P0, for F18's prints): a walk's foot plants, made up. Two feet (the game's
        /// RagdollFoot, on objects of their own) set down a stride apart along dir from start, left and right alternating
        /// gauge apart, each on the ground under it and turned to the walk, then raised as the game raises a step
        /// (RagdollFoot.FootStep, its onFootStep event). The feet exist from the start, a little over a second before the first
        /// step, so a mod that lists feet once a second has them. onPlant gets each step's index and point. Removed after.</summary>
        private IEnumerator PlantFeet(Vector3 start, Vector3 dir, int steps, float stride = 0.7f, float gauge = 0.25f, float interval = 0.4f,
            Action<int, Vector3> onPlant = null)
        {
            dir.y = 0f;
            dir = dir.sqrMagnitude > 1e-6f ? dir.normalized : Vector3.forward;
            var right = Vector3.Cross(Vector3.up, dir);
            var feet = new RagdollFoot[2];
            for (int k = 0; k < 2; k++)
            {
                var go = new GameObject(k == 0 ? "GraphicsOverhaul self-test foot L" : "GraphicsOverhaul self-test foot R");
                go.transform.position = start + Vector3.up * 0.5f;
                feet[k] = go.AddComponent<RagdollFoot>();
            }
            try
            {
                yield return Wait(1.2f);
                const int mask = ~((1 << 2) | (1 << 5));
                for (int i = 0; i < steps; i++)
                {
                    int k = i & 1;
                    var p = start + dir * (stride * i) + right * (k == 0 ? -0.5f : 0.5f) * gauge;
                    if (Physics.Raycast(p + Vector3.up * 2f, Vector3.down, out var hit, 6f, mask, QueryTriggerInteraction.Ignore)) p = hit.point;
                    var t = feet[k].transform;
                    t.SetPositionAndRotation(p + Vector3.up * 0.05f, Quaternion.LookRotation(dir, Vector3.up));
                    feet[k].FootStep();
                    onPlant?.Invoke(i, p);
                    yield return Wait(interval);
                }
            }
            finally
            {
                foreach (var f in feet) if (f) UnityEngine.Object.Destroy(f.gameObject);
            }
        }

        /// <summary>A rig ability (weather-design.md P0): drive a body along a straight line at a set speed, kinematically (no
        /// driver, no physics in the way), then leave it where it ended, kinematic as before. For the moving-body tests (the
        /// dynamic layer, snow and water on cars, tracks). onStep gets the fraction done after each physics step.</summary>
        private IEnumerator DriveBody(Rigidbody rb, Vector3 to, float speed, Action<float> onStep = null)
        {
            if (!rb) yield break;
            bool wasKinematic = rb.isKinematic;
            var from = rb.position;
            float len = Vector3.Distance(from, to);
            rb.isKinematic = true;
            _restore.Add(() => { if (rb) rb.isKinematic = wasKinematic; });
            var turn = (to - from).sqrMagnitude > 1e-4f ? Quaternion.LookRotation(new Vector3(to.x - from.x, 0f, to.z - from.z).normalized + new Vector3(0f, 1e-4f, 0f)) : rb.rotation;
            float t0 = Time.fixedTime;
            while (rb)
            {
                yield return new WaitForFixedUpdate();
                float f = len < 1e-3f ? 1f : Mathf.Clamp01((Time.fixedTime - t0) * speed / len);
                rb.MovePosition(Vector3.Lerp(from, to, f));
                rb.MoveRotation(turn);
                onStep?.Invoke(f);
                if (f >= 1f) break;
            }
            if (rb) rb.isKinematic = wasKinematic;
        }

        private GameObject _focusGo;
        private bool _withLook = true;   // after each vanilla shot, the same view with the quick look (Look.cs)

        private static PlayerController Player1() =>
            UnitySingleton<GameInstance>.Instance.GetPlayerControllers().FirstOrDefault(p => p && p.IsLocal() && p.GetLocalPlayerid() == 0);

        /// <summary>Pins player 1's camera at eye, looking at look, with the HUD hidden. Undone by Unpin (and Restore).</summary>
        private IEnumerator Pin(Vector3 eye, Vector3 look)
        {
            var pc = Player1();
            if (!pc) { Check("rig: player 1 exists", false); yield break; }
            if (_focusGo == null)
            {
                _focusGo = new GameObject("GraphicsOverhaulSelfTest camera focus");
                _focusGo.AddComponent<CameraFocusLookAt>();   // bSmooth is off by default: the pose is set exactly every LateUpdate
                _restore.Add(Unpin);
            }
            _focusGo.transform.SetPositionAndRotation(eye, Quaternion.LookRotation(look - eye, Vector3.up));
            pc.SetOwnerCameraFocus(_focusGo.GetComponent<CameraFocusLookAt>());
            pc.SetAllUIVisible(false);
            yield return Frames(3);
            var cam = ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            float off = cam ? (cam.transform.position - eye).magnitude : -1f;
            if (off < 0f || off > 0.05f) Info($"rig: camera is {off:0.00} m from the pinned eye");
        }

        private void Unpin()
        {
            var pc = Player1();
            if (pc) { pc.SetOwnerCameraFocusPlayer(); pc.SetAllUIVisible(true); }
            if (_focusGo != null) { UnityEngine.Object.Destroy(_focusGo); _focusGo = null; }
        }

        // TOOLKIT-GAP: teleport with a chunk and terrain wait, after CheatsMenu's Teleport.LoadAt and Go (no ModPlayer.Teleport in 0.4.1;
        // a 0.5.0 candidate). The test stands the player on a spot it knows is ground, so the column search isn't needed.
        private IEnumerator MoveTo(Vector3 stand, bool ground = true, float timeout = 30f)
        {
            var pc = Player1();
            var ch = pc ? pc.GetPlayerCharacter() : null;
            if (!ch) { Check("rig: player 1 has a character", false); yield break; }
            var holder = new GameObject("GraphicsOverhaulSelfTest chunk loader");
            holder.transform.position = new Vector3(stand.x, 0f, stand.z);
            holder.AddComponent<WorldKeepChunkLoadedLock>();
            try
            {
                var wm = UnityEngine.Object.FindObjectOfType<WorldManager>();
                if (wm != null)
                {
                    var chunk = WorldManager.WorldToChunkSpace(new Vector3(stand.x, 0f, stand.z));
                    if (wm.IsChunkValid(chunk))
                    {
                        float t0 = Time.realtimeSinceStartup;
                        while (!wm.IsSceneChunkLoaded(chunk) && Time.realtimeSinceStartup - t0 <= timeout) yield return null;
                    }
                }
                var tm = UnityEngine.Object.FindObjectOfType<WobblyTerrainManager>();
                if (tm != null)
                {
                    yield return null;
                    tm.UpdateTerrains();
                    yield return null;
                    float t1 = Time.realtimeSinceStartup;
                    while (!tm.HasFinishedLoadingTerrain() && Time.realtimeSinceStartup - t1 <= timeout) yield return null;
                }
                if (ground)
                {
                    // Map icon heights aren't the ground: drop onto whatever is below.
                    if (Physics.Raycast(new Vector3(stand.x, stand.y + 100f, stand.z), Vector3.down, out var hit, 400f, ~0, QueryTriggerInteraction.Ignore))
                    { Info($"rig: ground under ({stand.x:0},{stand.z:0}) at y {hit.point.y:0.0} ('{hit.collider.name}'), icon said {stand.y:0}"); stand = hit.point; }
                    else Info($"rig: no ground found under ({stand.x:0},{stand.z:0}); standing at the given height");
                }
                UnitySingleton<GameInstance>.Instance.ForceNoLoadingDelay();
                ch.SetPlayerPositionAndRotation(stand + Vector3.up * 0.15f, ch.GetPlayerTransform().rotation, true);
                float settled = 0;
                yield return Settle(new List<PlayerController> { pc }, 20f, s => settled = s);
                ch = Player1() ? Player1().GetPlayerCharacter() : null;   // a fall can respawn the character
                if (!ch) { Check("rig: player 1 still has a character after the move", false); yield break; }
                var p = ch.GetPlayerTransform().position;
                Info($"rig: moved to ({stand.x:0},{stand.y:0},{stand.z:0}), now at ({p.x:0.0},{p.y:0.0},{p.z:0.0}), still after {settled:0.0} s");
            }
            finally { UnityEngine.Object.Destroy(holder, 2f); }
        }

        /// <summary>
        /// The eye if it's already inside an AmbientTrigger (tested the way GameplayCameraAmbient does, a 0.01 sphere), else the
        /// centre of the nearest loaded trigger collider. Logs what it found either way.
        /// </summary>
        private Vector3 InsideAmbient(string name, Vector3 eye)
        {
            bool Inside(Vector3 p) => Physics.OverlapSphere(p, 0.01f, int.MaxValue, QueryTriggerInteraction.Collide)
                .Any(c => c && c.GetComponentInParent<AmbientTrigger>() != null);
            if (Inside(eye)) { Info($"rig {name}: the planned eye is inside an ambient area"); return eye; }
            var cols = UnityEngine.Object.FindObjectsOfType<AmbientTrigger>()
                .SelectMany(t => t.GetComponentsInChildren<Collider>(true).Select(c => new { t, c }))
                .OrderBy(x => (x.c.transform.position - eye).sqrMagnitude).Take(3).ToList();
            Info($"rig {name}: the planned eye isn't inside an ambient area; nearest trigger colliders: " +
                 string.Join("; ", cols.Select(x => $"'{x.t.name}' {x.c.GetType().Name} enabled {x.c.enabled && x.c.gameObject.activeInHierarchy} centre {x.c.bounds.center} size {x.c.bounds.size}")));
            foreach (var x in cols)
                if (x.c.enabled && Inside(x.c.bounds.center)) { Info($"rig {name}: using the centre of '{x.t.name}'"); return x.c.bounds.center; }
            return eye;
        }

        /// <summary>The views of one spot at the given times, each saved as spot-time.png.</summary>
        private IEnumerator ShootSpot(Spot s, float[] times, string suffix = "")
        {
            var stand = s.Stand;
            // Inside, stand on the floor under the eye (a ray from far above would land on the roof).
            if (s.Interior && Physics.Raycast(s.Eye, Vector3.down, out var floor, 30f, ~0, QueryTriggerInteraction.Ignore)) stand = floor.point;
            yield return MoveTo(stand, ground: !s.Interior);
            var eye = s.Eye;
            if (s.Interior) eye = InsideAmbient(s.Name, eye);
            yield return Pin(eye, s.Look);
            yield return Wait(2f);   // streaming, LOD, the 0.5 s ambient tick and its fog blend
            if (s.Interior)
                Check($"rig {s.Name}: the pinned camera is inside an ambient area", ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.InAmbientTrigger == true,
                      $"eye ({eye.x:0.0},{eye.y:0.0},{eye.z:0.0})");
            foreach (var t in times)
            {
                if (ModTime.HasCycle) yield return SetTimeAndWait(t);
                NeutralLuts();   // pictures at the colours drawn, whatever the copy's Brightness and Contrast
                Info($"rig {s.Name} t{t:0}: in ambient trigger {ModCameras.All.FirstOrDefault()?.InAmbientTrigger}, ambient {RenderSettings.ambientMode} {C(RenderSettings.ambientSkyColor)}");
                yield return Shot($"{s.Name}-t{t:000}{suffix}");
                if (_withLook) { yield return LookOn(); yield return Shot($"{s.Name}-t{t:000}{suffix}-look"); LookOff(); yield return Frames(5); }
            }
        }
    }
}
