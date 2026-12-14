// The probe mode: the runtime facts needed before v0.1 is planned. Item numbers ("13", "14") match the project's probe list.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private static readonly Color Red = new Color(1f, 0.05f, 0.05f);

        private IEnumerator Probe()
        {
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));   // undone last, after the clock runs again
            LogEnvironment("island at load");                                        // 1, 10
            LogPlaces("island at load");
            yield return SetTimeAndWait(90f);
            yield return Shot("noon-vanilla-own-weather");
            yield return ClearWeather();
            LogEnvironment("island noon");
            yield return Shot("noon-vanilla");

            yield return Guard("3 ambient per camera, one camera", AmbientPerCamera(-1));
            yield return Guard("14 volume values written in the hook, same frame", SameFrame());
            yield return Guard("13 sky band, noon", SkyBand("noon"));
            yield return Guard("2 bloom, noon, HDR on", BloomShots("noon-hdr", true));
            yield return Guard("2 bloom, noon, HDR off", BloomShots("noon-ldr", false));
            yield return Guard("4 frame time, one camera, noon", TimingSet("1 camera"));

            yield return SetTimeAndWait(170f);
            yield return Shot("evening-vanilla");
            yield return Guard("13 sky band, evening", SkyBand("evening"));
            yield return SetTimeAndWait(250f);
            LogEnvironment("island night");
            yield return Shot("night-vanilla");
            yield return Guard("2 bloom, night, HDR on", BloomShots("night-hdr", true));
            yield return Guard("2 bloom, night, HDR off", BloomShots("night-ldr", false));

            // Two cameras, back at noon so the views are lit.
            yield return SetTimeAndWait(90f);
            var joined = new Outcome();
            yield return JoinSecondPlayer(joined);
            Check("split-screen: a second local player joins without a pad", joined.Ok, Rects());
            if (joined.Ok)
            {
                float settled = 0;
                yield return Settle(LocalControllers(), 30f, s => settled = s);
                Info($"split-screen: players still after {settled:0.0} s");
                LogEnvironment("two cameras");
                yield return Shot("two-cameras-vanilla");
                yield return Guard("3 ambient per camera, two cameras, player 1 only", AmbientPerCamera(0));
                yield return Guard("4 frame time, two cameras", TimingSet("2 cameras"));
                var dropped = new Outcome();
                yield return DropSecondPlayer(dropped);
                Check("split-screen: the second player drops out", dropped.Ok);
            }
        }

        // ---- 3. ambient written per camera: does Unity rebuild the ambient for each camera inside one frame? ----

        private bool _ambOn, _ambSaved, _ambTrilight;
        private int _ambTarget = -1;
        private AmbientMode _ambMode;
        private Color _ambSky, _ambEq, _ambGround;

        private void EnsureAmbientHooks()
        {
            if (_ambHooked) return;
            _ambHooked = true;
            _undo.Add(ModCameras.OnBeforeRender(this, "probe ambient", c =>
            {
                if (!_ambOn || (_ambTarget >= 0 && c.LocalPlayerId != _ambTarget)) return;
                _ambSaved = true;
                _ambMode = RenderSettings.ambientMode; _ambSky = RenderSettings.ambientSkyColor; _ambEq = RenderSettings.ambientEquatorColor; _ambGround = RenderSettings.ambientGroundColor;
                if (_ambTrilight)
                {
                    RenderSettings.ambientMode = AmbientMode.Trilight;
                    // Three different colours, so Trilight can't pass as flat: up-facing surfaces go red, sideways green, down blue.
                    RenderSettings.ambientSkyColor = Red; RenderSettings.ambientEquatorColor = new Color(0.05f, 1f, 0.05f); RenderSettings.ambientGroundColor = new Color(0.05f, 0.05f, 1f);
                }
                else RenderSettings.ambientSkyColor = Red;
            }));
            _undo.Add(ModCameras.OnAfterRender(this, "probe ambient", c =>
            {
                if (!_ambSaved) return;
                _ambSaved = false;
                RenderSettings.ambientMode = _ambMode; RenderSettings.ambientSkyColor = _ambSky; RenderSettings.ambientEquatorColor = _ambEq; RenderSettings.ambientGroundColor = _ambGround;
            }));
        }
        private bool _ambHooked;

        private IEnumerator AmbientPerCamera(int target)
        {
            EnsureAmbientHooks();
            var views = ModCameras.All.Select(c => c.Camera.rect).ToArray();
            string V(Color[] m) => string.Join(" | ", m.Select(C));
            Color[] baseM = null, flatM = null, triM = null;
            _ambOn = false; yield return Frames(10);
            yield return MeanOf(views, m => baseM = m);
            _ambTarget = target; _ambTrilight = false; _ambOn = true; yield return Frames(10);
            yield return MeanOf(views, m => flatM = m);
            yield return Shot($"ambient-flat-red-{(target < 0 ? "all" : "p" + (target + 1))}");
            _ambTrilight = true; yield return Frames(10);
            yield return MeanOf(views, m => triM = m);
            yield return Shot($"ambient-trilight-rgb-{(target < 0 ? "all" : "p" + (target + 1))}");
            _ambOn = false; yield return Frames(5);
            Info($"ambient: baseline {V(baseM)}; flat red {V(flatM)}; trilight red/green/blue {V(triM)}");
            float Drop(Color a, Color b) => ((a.g - b.g) + (a.b - b.b)) / 2f;   // red ambient lowers green and blue
            float Diff(Color a, Color b) => Mathf.Max(Mathf.Abs(a.r - b.r), Mathf.Max(Mathf.Abs(a.g - b.g), Mathf.Abs(a.b - b.b)));
            for (int i = 0; i < views.Length; i++)
            {
                bool targeted = target < 0 || ModCameras.All[i].LocalPlayerId == target;
                string who = $"camera {ModCameras.All[i].LocalPlayerId}";
                if (targeted)
                {
                    Check($"ambient: a flat ambient colour set in the hook shows on {who}", Drop(baseM[i], flatM[i]) > 0.02f, $"drop {Drop(baseM[i], flatM[i]):0.000}");
                    Check($"ambient: Trilight set in the hook shows on {who}, unlike flat", Diff(baseM[i], triM[i]) > 0.02f && Diff(flatM[i], triM[i]) > 0.02f,
                        $"vs baseline {Diff(baseM[i], triM[i]):0.000}, vs flat red {Diff(flatM[i], triM[i]):0.000}");
                }
                else
                {
                    Check($"ambient: {who}, not targeted, keeps its own ambient (flat)", Mathf.Abs(Drop(baseM[i], flatM[i])) < 0.015f, $"drop {Drop(baseM[i], flatM[i]):0.000}");
                    Check($"ambient: {who}, not targeted, keeps its own ambient (Trilight)", Diff(baseM[i], triM[i]) < 0.015f, $"diff {Diff(baseM[i], triM[i]):0.000}");
                }
            }
            Check("ambient: the game's ambient mode is back after the hooks", RenderSettings.ambientMode == AmbientMode.Flat, RenderSettings.ambientMode.ToString());
        }

        // ---- 14. a value changed in OnBeforeRender: same frame or one late? ----

        private IEnumerator SameFrame()
        {
            var profiles = new Dictionary<int, PostProcessProfile>();
            var grades = new Dictionary<int, ColorGrading>();
            PostProcessProfile ProfileFor(ModCamera c)
            {
                var p = ScriptableObject.CreateInstance<PostProcessProfile>();
                var g = p.AddSettings<ColorGrading>();
                g.enabled.Override(true); g.gradingMode.Override(GradingMode.LowDefinitionRange); g.colorFilter.Override(Color.white);
                profiles[c.LocalPlayerId] = p; grades[c.LocalPlayerId] = g;
                return p;
            }
            var vol = ModPostFx.AddVolume(this, "probe same frame", 5000f, ProfileFor);
            // Armed by a flag, not a frame number: the hook notes the frame it first ran in, and each capture notes its own frame.
            bool armed = false; int hookFrame = -1;
            var hook = ModCameras.OnBeforeRender(this, "probe same frame", c =>
            {
                if (armed && hookFrame < 0 && c.LocalPlayerId == 0 && grades.TryGetValue(0, out var g)) { g.colorFilter.Override(Red); hookFrame = Time.frameCount; }
            });
            try
            {
                var view = ModCameras.All[0].Camera.rect;
                yield return Frames(15);
                Color[] before = null;
                yield return MeanOf(new[] { view }, m => before = m);
                armed = true;
                var seen = new List<KeyValuePair<int, Color>>();
                for (int i = 0; i < 5; i++)
                {
                    yield return new WaitForEndOfFrame();
                    var t = ScreenCapture.CaptureScreenshotAsTexture();
                    seen.Add(new KeyValuePair<int, Color>(Time.frameCount, MeanColor(t, view, 0.2f, 0.8f, 0.2f, 0.8f)));
                    UnityEngine.Object.Destroy(t);
                }
                bool Redish(Color c) => c.g < 0.6f * before[0].g && c.b < 0.6f * before[0].b;
                Info($"same frame: before {C(before[0])}; hook ran in frame {hookFrame}; then " + string.Join(", ", seen.Select(kv => $"frame {kv.Key} {C(kv.Value)}")));
                var first = seen.FirstOrDefault(kv => Redish(kv.Value));
                int lag = first.Key == 0 ? -1 : first.Key - hookFrame;
                Check("14: a colour filter changed in OnBeforeRender shows within a frame", hookFrame > 0 && lag >= 0 && lag <= 1,
                    hookFrame < 0 ? "the hook never ran" : lag < 0 ? "never showed in 5 frames" : $"{lag} frame(s) late");
                Info($"14: result: {(hookFrame < 0 ? "hook never ran" : lag < 0 ? "never" : lag == 0 ? "same frame" : lag + " frame(s) late")}");
            }
            finally
            {
                hook.Dispose(); vol.Dispose();
                foreach (var p in profiles.Values) UnityEngine.Object.Destroy(p);
            }
        }

        // ---- 13. the sky's horizon band ----

        private IEnumerator SkyBand(string when)
        {
            var sky = RenderSettings.skybox;
            if (sky == null || !sky.HasProperty("_FogHeight") || !sky.HasProperty("_FogSmoothness")) { Skip("sky band", "no WobblySkybox here"); yield break; }
            float h0 = sky.GetFloat("_FogHeight"), s0 = sky.GetFloat("_FogSmoothness");
            _restore.Add(() => { if (sky) { sky.SetFloat("_FogHeight", h0); sky.SetFloat("_FogSmoothness", s0); } });
            var views = new[] { ModCameras.All[0].Camera.rect };
            // Look at the horizon from above the rooftops: the band sits just above it.
            var ch = Player1() ? Player1().GetPlayerCharacter() : null;
            var at = ch ? ch.GetPlayerTransform().position : Vector3.zero;
            var eye = at + Vector3.up * 45f;
            var fwd = Vector3.ProjectOnPlane(ModCameras.All[0].Camera.transform.forward, Vector3.up).normalized;
            if (fwd.sqrMagnitude < 0.5f) fwd = Vector3.forward;
            yield return Pin(eye, eye + fwd * 100f + Vector3.up * 8f);
            yield return Wait(1.5f);
            Color[] a = null, b = null;
            yield return MeanOf(views, m => a = m, 0.45f, 0.95f);
            yield return Shot($"sky-{when}-vanilla");
            sky.SetFloat("_FogHeight", 0.3f); sky.SetFloat("_FogSmoothness", 0.3f);
            yield return Frames(5);
            float hb = sky.GetFloat("_FogHeight"), sb = sky.GetFloat("_FogSmoothness");
            bool same = RenderSettings.skybox == sky;
            yield return MeanOf(views, m => b = m, 0.45f, 0.95f);
            yield return Shot($"sky-{when}-band-0.3");
            // Positive control: a red-tinted copy of the sky (the cycle writes _Tint into its own material every frame, not into a
            // copy). If this doesn't move the picture either, the view has no sky in it.
            Color[] c = null;
            if (sky.HasProperty("_Tint"))
            {
                var ctrl = new Material(sky);
                ctrl.SetColor("_Tint", new Color(2f, 0.1f, 0.1f));
                RenderSettings.skybox = ctrl;
                try
                {
                    yield return Frames(3);
                    yield return MeanOf(views, m => c = m, 0.45f, 0.95f);
                    yield return Shot($"sky-{when}-control-red");
                }
                finally { if (RenderSettings.skybox == ctrl) RenderSettings.skybox = sky; UnityEngine.Object.Destroy(ctrl); }
            }
            Info($"sky band {when}: after 5 frames the material reads _FogHeight {hb}, _FogSmoothness {sb}, still RenderSettings.skybox {same}; red _Tint control {(c != null ? C(c[0]) : "n/a")}");
            sky.SetFloat("_FogHeight", h0); sky.SetFloat("_FogSmoothness", s0);
            Unpin();
            yield return Frames(10);
            Info($"sky band {when}: upper view vanilla {C(a[0])}, _FogHeight/_FogSmoothness 0.3 {C(b[0])} (was {h0}/{s0})");
            Check($"13: the sky band properties change the picture ({when})", (a[0] - b[0]).maxColorComponent > 0.01f || (b[0] - a[0]).maxColorComponent > 0.01f, $"{C(a[0])} vs {C(b[0])}");
            if (c != null) Check($"13: the pinned view has sky in it (red sky control, {when})", c[0].r - a[0].r > 0.05f || a[0].g - c[0].g > 0.05f, $"{C(a[0])} vs {C(c[0])}");
        }

        // ---- 2. bloom on the game's HDR emission ----

        private IEnumerator BloomShots(string when, bool hdr)
        {
            var cam = ModCameras.All[0].Camera;
            bool hdr0 = cam.allowHDR;
            cam.allowHDR = hdr; _restore.Add(() => { if (cam) cam.allowHDR = hdr0; });
            var views = new[] { cam.rect };
            float Share(Texture2D t) => BrightShare(t, views[0], 0.98f);
            Texture2D shot = null;
            yield return Frames(10);
            yield return Capture(t => shot = t);
            float s0 = Share(shot); Color m0 = MeanColor(shot, views[0], 0f, 1f, 0f, 1f); UnityEngine.Object.Destroy(shot);
            yield return Shot($"bloom-{when}-off");
            foreach (var (threshold, knee) in hdr ? new[] { (1f, 0.1f), (1.5f, 0.1f), (1f, 0.5f) } : new[] { (1f, 0.5f), (0.9f, 0.3f), (0.8f, 0.5f) })
            {
                var p = ScriptableObject.CreateInstance<PostProcessProfile>();
                var bl = p.AddSettings<Bloom>();
                bl.enabled.Override(true); bl.intensity.Override(3f); bl.threshold.Override(threshold); bl.softKnee.Override(knee);
                var vol = ModPostFx.AddVolume(this, "probe bloom", 5000f, c => p);
                try
                {
                    yield return Frames(10);
                    yield return Capture(t => shot = t);
                    float s1 = Share(shot); Color m1 = MeanColor(shot, views[0], 0f, 1f, 0f, 1f); UnityEngine.Object.Destroy(shot);
                    yield return Shot($"bloom-{when}-t{threshold}-k{knee}");
                    Info($"bloom {when} threshold {threshold} knee {knee}: mean {C(m0)} -> {C(m1)}, share above 0.98 {s0:0.0000} -> {s1:0.0000}, camera HDR {cam.allowHDR}");
                }
                finally { vol.Dispose(); UnityEngine.Object.Destroy(p); }
            }
            cam.allowHDR = hdr0;
        }

        // ---- 4. GPU frame time per effect group ----

        // Vsync off and no frame cap while measuring, so the frame time is the slower of CPU and GPU (FrameTimingManager is off in
        // this build: the player setting isn't enabled).
        private IEnumerator TimingSet(string label)
        {
            int vs0 = QualitySettings.vSyncCount, fps0 = Application.targetFrameRate;
            QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1;
            _restore.Add(() => { QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0; });
            var p = ScriptableObject.CreateInstance<PostProcessProfile>();
            ModVolume vol = null;
            try
            {
                yield return Timing($"{label}, vanilla");
                var bl = p.AddSettings<Bloom>(); bl.enabled.Override(true); bl.intensity.Override(2f); bl.threshold.Override(1f); bl.softKnee.Override(0.1f);
                vol = ModPostFx.AddVolume(this, "probe timing", 5000f, c => p);
                yield return Timing($"{label}, bloom");
                var ao = p.AddSettings<AmbientOcclusion>(); ao.enabled.Override(true); ao.intensity.Override(1f);
                var cg = p.AddSettings<ColorGrading>(); cg.enabled.Override(true); cg.gradingMode.Override(GradingMode.LowDefinitionRange); cg.saturation.Override(10f); cg.temperature.Override(5f);
                yield return Timing($"{label}, bloom + AO 1.0 + LDR grading");
                EnsureAmbientHooks(); _ambTarget = -1; _ambTrilight = true; _ambOn = true;
                yield return Timing($"{label}, bloom + AO + grading + Trilight hook");
                _ambOn = false;
                vol.Dispose(); vol = null;
                yield return Timing($"{label}, vanilla again");
            }
            finally
            {
                vol?.Dispose(); UnityEngine.Object.Destroy(p); _ambOn = false;
                QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0;
            }
        }

        private IEnumerator Timing(string label, int frames = 300)
        {
            yield return Frames(30);
            var dts = new List<float>(frames);
            float smin = 9f, smax = 0f;
            for (int i = 0; i < frames; i++)
            {
                yield return null;
                dts.Add(Time.unscaledDeltaTime * 1000f);
                smin = Mathf.Min(smin, ScalableBufferManager.widthScaleFactor); smax = Mathf.Max(smax, ScalableBufferManager.widthScaleFactor);
            }
            dts.Sort();
            Info($"4 timing {label}: median {dts[frames / 2]:0.00} ms, p90 {dts[frames * 9 / 10]:0.00} ms, mean {dts.Average():0.00} ms, " +
                 $"vsync {QualitySettings.vSyncCount}, dynamic resolution {smin:0.##}-{smax:0.##}");
        }

        // ---- split-screen helpers. TOOLKIT-GAP: copied from ModdingToolkit's tests/ToolkitSelfTest (SelfTest042.cs, the join and
        //      drop helpers; SelfTest042i.cs, Settle) until ModdingToolkit.Testing has them. ----

        private static List<PlayerController> LocalControllers() =>
            UnitySingleton<GameInstance>.Instance.GetPlayerControllers().Where(p => p && p.IsLocal()).ToList();

        private static List<GameplayCamera> GameplayCameras()
        {
            var m = UnitySingleton<GameplayCameraManager>.Instance;
            return m ? m.GetCameras().Where(c => c).ToList() : new List<GameplayCamera>();
        }

        private static string Rects() => string.Join(" ", GameplayCameras().Select(c => { var r = c.GetCamera().rect; return $"[{r.x:0.##},{r.y:0.##} {r.width:0.##}x{r.height:0.##}]"; }));

        private static PlayerController _joined;

        private IEnumerator JoinSecondPlayer(Outcome result)
        {
            result.Ok = false;
            var lpmType = typeof(LocalPlayerManager);
            var lpm = UnitySingleton<LocalPlayerManager>.Instance;
            var getId = AccessTools.Method(lpmType, "GetAvaliableLocalId");
            var join = AccessTools.Method(lpmType, "ClientRequestLocalPlayerJoin");
            var select = AccessTools.Field(lpmType, "LocalPlayerPlayerSelect");
            if (!lpm || getId == null || join == null || select == null)
            {
                Check("split-screen: the game's join members exist", false, $"lpm {(bool)lpm}, id {getId != null}, join {join != null}, select {select != null}");
                yield break;
            }
            var pcs0 = LocalControllers();
            int cams0 = GameplayCameras().Count;
            int id = (int)getId.Invoke(lpm, null);
            var rp = Rewired.ReInput.players.GetPlayer(id);
            if (id <= 0 || rp == null) { Check("split-screen: a free local id and its Rewired player", false, $"id {id}"); yield break; }
            PlatformInstance.Instance.SetRewiredPlayerByLocalID(id, rp);
            int last = SaveGameManager.Instance.GetLastSelectedPlayerSlot();
            ((Dictionary<int, int>)select.GetValue(null))[id] = last == 0 ? 1 : 0;
            join.Invoke(lpm, new object[] { rp });
            yield return WaitFor(() => LocalControllers().Count > pcs0.Count && GameplayCameras().Count > cams0, 60f);
            _joined = LocalControllers().FirstOrDefault(p => !pcs0.Contains(p));
            if (_joined == null) yield break;
            yield return WaitFor(() => GameplayCameras().Select(c => c.GetCamera().rect).Distinct().Count() == GameplayCameras().Count, 30f);
            result.Ok = GameplayCameras().Select(c => c.GetCamera().rect).Distinct().Count() == GameplayCameras().Count;
            yield return WaitFor(() => !UnitySingleton<UILoadingCanvas>.Instance.IsShowingLoading() && GameplayCameras().All(c => c.GetCamera().enabled), 60f);
            yield return WaitFor(() => ModCameras.All.Count == GameplayCameras().Count, 10f);
        }

        private IEnumerator DropSecondPlayer(Outcome result)
        {
            result.Ok = false;
            var lpm = UnitySingleton<LocalPlayerManager>.Instance;
            var dropout = AccessTools.Method(typeof(LocalPlayerManager), "ClientRequestLocalPlayerDropout");
            if (_joined == null || dropout == null) yield break;
            int pcs = LocalControllers().Count, cams = GameplayCameras().Count;
            dropout.Invoke(lpm, new object[] { _joined });
            yield return WaitFor(() => LocalControllers().Count == pcs - 1 && GameplayCameras().Count == cams - 1, 60f);
            result.Ok = LocalControllers().Count == pcs - 1 && GameplayCameras().Count == cams - 1;
            _joined = null;
        }

        private static IEnumerator Settle(List<PlayerController> pcs, float timeout, Action<float> took)
        {
            float t0 = Time.realtimeSinceStartup, stillSince = t0;
            Vector3[] last = null;
            while (Time.realtimeSinceStartup - t0 < timeout)
            {
                yield return new WaitForSecondsRealtime(0.25f);
                if (pcs.Any(p => !p || !p.GetPlayerCharacter() || !p.GetPlayerTransform())) { last = null; stillSince = Time.realtimeSinceStartup; continue; }
                var now = pcs.Select(p => p.GetPlayerTransform().position).ToArray();
                bool still = last != null && now.Zip(last, (a, b) => (a - b).magnitude).All(d => d < 0.05f);
                if (!still) stillSince = Time.realtimeSinceStartup;
                else if (Time.realtimeSinceStartup - stillSince >= 1.5f) { took(Time.realtimeSinceStartup - t0); yield break; }
                last = now;
            }
            took(-1f);
        }
    }
}
