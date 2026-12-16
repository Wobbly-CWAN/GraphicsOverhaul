// GraphicsOverhaulSelfTest: the overhaul's in-game probe, screenshot rig and look checks (modes: see the README).
// Never released. One mode per run ([SelfTest] Mode, written by run.sh):
//   probe       facts the v0.1 plan needs: rendering path and tier, ambient and sky state, light probes, Trilight per camera,
//               same-frame volume blending, bloom with HDR on and off, the sky band, GPU time at 1 and 2 cameras.
//   rig-*       fixed-view screenshots per scene kind (filled in from scene-access.md).
//   sky         the mod's sky: a neutral-brightness check, its copy of the game's sky against the game's, and the game's
//               sky beside the overhaul's per view and time (Sky.cs).
//   light-a     the lighting plan's run A: the hooks the lighting foundation rests on, at 1280x720 (Lighting.cs).
//   light-a2    run A's water checks on open sea and the rain's thinning (Lighting.cs).
//   light-c     the lighting plan's run C: bundle shaders in the deferred slot, XeGTAO, 3D textures (LightingC.cs).
//   light-d     run C's second part: the shadow and reflection slots, the cascade copy, the mask, G-buffer copies (LightingD.cs).
//   light-t7    T7: a per-pass GPU timer through D3D11 timestamp queries from C#, staged and self-checked (LightingT7.cs).
//   light-t10   T10: the interior gate in seven interiors, special scenes loaded as a solo host (LightingT10.cs).
//   gi-b        run B for the baked GI: motion vectors, the top-down capture, settle times, a probe's G-buffer cube, the
//               emission-only RT3, the content hash's inputs (GiB.cs). At 1280x720, as the light-* modes.
//   gi-2a       step 2a's sky visibility from the height field: the house, open ground, a city street, a deck, the costs
//               (GiSkyVis.cs). At 1280x720.
//   sealed      D72's sealed rooms: through the bank's door, the room lit by its own lights with no sky, the exposure adapted;
//               the old rule, night, the gamma path, back out; the road tunnel and the museum not sealed (Sealed.cs).
//   lamp-leak   light escaping buildings at night: fixed and scouted views against a reference with exact shadows for every
//               indoor light, the leak's cause by view and by light, gaps and normals (LampLeak.cs, LampLeakCause.cs).
//   lamp-cost   the lamp shadows' GPU time at the copy's own resolution, by setting and tap count, at night in walk03's and
//               walk01's views, against the GPU's headroom (LampLeak.cs LampCost).
//   sun-shadows the soft sun and moon shadows and contact shadows: stair-stepping, the penumbra, acne, cascade seams,
//               Off as the game, the moon, views and GPU time per level, at 1280x720 (SunShadowsTest.cs).
//   light-reach the lamps' falloff past the game's range, and lights popping in on a flight through town (LightReachTest.cs).
//   light-scenes the lighting in the arcade lobby, an arcade game, the village and Space (LightScenes.cs; its own Run).
//   wx-splash   the rain's impacts rising off the ground and their secondary droplets (WeatherSplash.cs).
//   wx-gust     the rain or snow loop's volume following the drops' gusting wind (WeatherGust.cs).
//   sky-edges   how the sky visibility's read rebuilds a building's edge: each read's open share against physics truth, the
//               probes' judgement and the coarse read's plain opens, in the house, through its window and on a street beside a
//               building at an angle to the map; the camera-side shift's shimmer; each read's GPU time (SkyEdges.cs).
//   interior-light the interior and tunnel probes (step 6): the museum's floor light by source, before and after in the museum,
//               a house and the city tunnel, the window light over the day, leaks through walls, costs (InteriorLight.cs).
// Every change it makes is undone in Restore (and the runner puts the copy's saves back).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using ModdingToolkit;
using ModdingToolkit.Testing;
using UnityEngine;
using UnityEngine.Rendering.PostProcessing;
using UnityEngine.SceneManagement;
using Lut = DigitalRuby.SimpleLUT.SimpleLUT;

namespace GraphicsOverhaulSelfTest
{
    [BepInPlugin(Guid, "Graphics Overhaul SelfTest", "0.0.1")]
    [BepInDependency("cwan.moddingtoolkit", "0.4.1")]
    [BepInDependency("cwan.graphicsoverhaul")]
    public partial class SelfTest : SelfTestPlugin
    {
        public const string Guid = "cwan.graphicsoverhaulselftest";

        private ConfigEntry<string> _mode;
        private ConfigEntry<string> _preset;
        private ConfigEntry<float> _traceScale;
        private ConfigEntry<string> _only;
        private int _guardDepth;

        /// <summary>The kit's Guard, with [SelfTest] Only: a section inside the mode's own (depth 1 and down) whose name holds
        /// none of Only's '|'-separated parts is skipped, so an iteration runs just the part it changed (the full mode before a
        /// merge). The mode's outer section always runs.</summary>
        private new IEnumerator Guard(string what, IEnumerator e, float limit = -1f)
        {
            string only = _only?.Value ?? "";
            if (only.Length > 0 && _guardDepth > 0 && !only.Split('|').Any(o => o.Length > 0 && what.IndexOf(o.Trim(), StringComparison.OrdinalIgnoreCase) >= 0))
            {
                Info($"--- {what}: skipped (Only = {only}) ---");
                yield break;
            }
            _guardDepth++;
            try { yield return base.Guard(what, e, limit); }
            finally { _guardDepth--; }
        }
        private readonly List<IDisposable> _undo = new List<IDisposable>();
        private readonly List<Action> _restore = new List<Action>();

        private void Awake()
        {
            _mode = Config.Bind("SelfTest", "Mode", "probe", "probe, rig-island, rig-space, rig-arcade or sky");
            _preset = Config.Bind("SelfTest", "Preset", "Ultra", "the mod's quality preset for the run (the owner plays on Ultra); empty keeps the copy's");
            _only = Config.Bind("SelfTest", "Only", "", "run only the sections whose names hold one of these ('|'-separated); empty runs the whole mode");
            _traceScale = Config.Bind("SelfTest", "TraceScale", 0f, "judge: force the sphere trace's scale (0.5 runs the edge re-trace on a small window); 0 keeps the mod's");
            if (_mode.Value.StartsWith("light", StringComparison.Ordinal) || _mode.Value.StartsWith("gi-", StringComparison.Ordinal) || _mode.Value == "lamp-leak" || _mode.Value == "interior-light" || _mode.Value == "sky-edges" || _mode.Value == "live" || _mode.Value == "sun-shadows"
                || _mode.Value == "snow-fall")
            {
                // Lighting runs (light-*, gi-*, interior-light, lamp-leak: its pixel counts are at this size) and snow-fall stay at 1280x720 (the GPU is the owner's desktop's): after the game applies its saved resolution,
                // and once now in case it already has. The copy's Graphics.sav isn't touched.
                new HarmonyLib.Harmony(Guid).Patch(HarmonyLib.AccessTools.Method(typeof(SaveGraphicsData), nameof(SaveGraphicsData.PostLoad)),
                    postfix: new HarmonyLib.HarmonyMethod(typeof(SelfTest), nameof(ResolutionPostfix)));
                ResolutionPostfix();
            }
            else if (_mode.Value == "lamp-cost")
            {
                // lamp-cost measures at the owner's screen, 3440x1440, borderless, whatever the copy's save says (realcopy-1's
                // gave 3440x1440 until 11:29 on 2026-12-16 and 1920x1080 since). The save isn't touched.
                new HarmonyLib.Harmony(Guid).Patch(HarmonyLib.AccessTools.Method(typeof(SaveGraphicsData), nameof(SaveGraphicsData.PostLoad)),
                    postfix: new HarmonyLib.HarmonyMethod(typeof(SelfTest), nameof(OwnerResolutionPostfix)));
                OwnerResolutionPostfix();
            }
            ModCameras.Added += c => Info($"camera added: id {c.LocalPlayerId}, layer {LayerMask.LayerToName(c.PlayerLayer)}, ModWorld.Kind {ModWorld.Kind}, active scene '{SceneManager.GetActiveScene().name}', in ambient trigger {c.InAmbientTrigger}");
            ModCameras.Removed += c => Info($"camera removed: id {c.LocalPlayerId}, ModWorld.Kind {ModWorld.Kind}");
            ModWorld.Loaded += k => _giWorldAt = Time.realtimeSinceStartup;   // gi-b's settle time (P5)
            ModWorld.Loaded += k => Info($"world loaded: {k}, active scene '{SceneManager.GetActiveScene().name}', cameras All {ModCameras.All.Count} Count {ModCameras.Count}");
        }

        protected override IEnumerator MenuChecks()
        {
            Check("the toolkit's graphics facades are available", ModCameras.Available && ModGraphics.Available && ModPostFx.Available && ModTime.Available,
                $"cameras {ModCameras.Available}, graphics {ModGraphics.Available}, postfx {ModPostFx.Available}, time {ModTime.Available}");
            yield return Wait(2f);
            LogEnvironment("main menu");
            // The menu camera is a GameplayCamera without a player: 0.4.1 doesn't add it (docs: Toolkit needs).
            Info($"main menu: ModCameras.All {ModCameras.All.Count}, ModCameras.Count {ModCameras.Count}");
            yield return Shot("menu-vanilla");
        }

        // The kit runs all of WorldChecks inside one section with this limit, so it must cover the longest mode; each mode has
        // its own limit inside.
        protected override float SectionLimit => _mode != null && (_mode.Value == "explore" || _mode.Value == "walk") ? 6 * 3600f : 1800f;

        protected override IEnumerator WorldChecks()
        {
            Info($"mode {_mode.Value}");
            // Every picture is judged against the game's neutral screen. The copies once carried brightness 0.227 from the
            // owner's save, and the game applies it twice (the gameplay camera's SimpleLUT and the UI camera's copy), so
            // every shot was brighter than the colours drawn. A copy whose settings aren't neutral fails the run here.
            var luts = UnityEngine.Object.FindObjectsOfType<Lut>(true);
            var off = luts.Where(l => Mathf.Abs(l.Brightness) > 1e-4f || Mathf.Abs(l.Contrast) > 1e-4f).ToList();
            Check("screen: the game's brightness and contrast are neutral (0) on every SimpleLUT", luts.Length > 0 && off.Count == 0,
                luts.Length == 0 ? "no SimpleLUT found" :
                string.Join(", ", luts.Select(l => $"'{l.name}' brightness {l.Brightness:0.###} contrast {l.Contrast:0.###}")) +
                (off.Count > 0 ? "; set both to 0 in the copy's Settings/Graphics.sav" : ""));
            // D73: the mod keeps the UI camera's copy of the game's brightness off, so the slider applies once.
            {
                var held = ModField("_brightness");
                int n = held != null ? (int)held.GetType().GetProperty("HeldOff").GetValue(held) : -1;
                var copies = luts.Where(l => !l.GetComponent<GameplayCameraSimpleLUT>()).ToList();
                Check("screen: the UI cameras' copies of the brightness effect are off (D73: the slider applies once)", copies.Count > 0 && copies.All(l => !l.enabled),
                    $"{copies.Count} copies, {copies.Count(l => l.enabled)} on; the mod holds {n} off");
            }
            // The owner plays on Ultra ("let's default every setting to ultra in the tests"): every run starts from that preset,
            // and a test that varies a setting puts it back to this. The runner restores the copy's config afterwards.
            if (!string.IsNullOrEmpty(_preset.Value))
            {
                var pe = ModConfig("Quality", "Preset");
                if (pe == null) Info("preset: the mod's Quality.Preset wasn't found; the copy's settings stay");
                else { pe.SetSerializedValue(_preset.Value); Info($"preset: {pe.GetSerializedValue()}"); }
            }
            switch (_mode.Value)
            {
                case "probe": yield return Guard("probe", Probe(), 1100f); break;
                case "rig-island": yield return Guard("rig island", RigIsland(), 1500f); break;
                case "rig-space": yield return Guard("rig space", RigSpace(), 900f); break;
                case "sky": yield return Guard("sky", SkyTest(), 1400f); break;
                case "clouds": yield return Guard("clouds", CloudsTest(), 1750f); break;
                case "judge": yield return Guard("judge", JudgeTest(), 2600f); break;
                case "split": yield return Guard("split", SplitTest(), 600f); break;
                case "console": yield return Guard("console", ConsoleTest(), 400f); break;
                case "light-a": yield return Guard("light-a", LightA(), 1700f); break;
                case "light-a2": yield return Guard("light-a2", LightA2(), 900f); break;
                case "light-c": yield return Guard("light-c", LightC(), 1500f); break;
                case "light-d": yield return Guard("light-d", LightD(), 1500f); break;
                case "light-t7": yield return Guard("light-t7", LightT7(), 1200f); break;
                case "light-1b": yield return Guard("light-1b", Light1b(), 1500f); break;
                case "light-1c": yield return Guard("light-1c", Light1c(), 2400f); break;
                case "ao-t": yield return Guard("ao-t", AoT(), 600f); break;
                case "gpu-profile": yield return Guard("gpu-profile", GpuProfileTest(), 900f); break;
                case "wx-occ": yield return Guard("wx-occ", OcclusionTest(), 900f); break;
                case "lamp-leak": yield return Guard("lamp-leak", LampLeak(), 2700f); break;
                case "lamp-cost": yield return Guard("lamp-cost", LampCost(), 1500f); break;
                case "light-reach": yield return Guard("light-reach", LightReachTest(), 1080f); break;
                case "light-scenes": yield return Guard("light-scenes world", LightScenesWorld(), 500f); break;
                case "wx-splash": yield return Guard("wx-splash", WxSplash(), 600f); break;
                case "wx-gust": yield return Guard("wx-gust", WxGust(), 400f); break;
                case "inside": yield return Guard("inside", Inside(), 600f); break;
                case "sealed": yield return Guard("sealed", SealedTest(), 900f); break;
                case "gi-ssgi": yield return Guard("gi-ssgi", GiSsgi(), 900f); break;
                case "gi-cards": yield return Guard("gi-cards", GiCards(), 600f); break;
                case "sun-shadows": yield return Guard("sun-shadows", SunShadowsTest(), 2400f); break;
                case "gi-2a": yield return Guard("gi-2a", GiSkyVis(), 900f); break;
                case "interior-light": yield return Guard("interior-light", InteriorLightTest(), 2000f); break;
                case "sky-edges": yield return Guard("sky-edges", SkyEdgesTest(), 1200f); break;
                case "field-cost": yield return Guard("field-cost", FieldCost(), 600f); break;
                case "field-prof": yield return Guard("field-prof", FieldProf(), 600f); break;
                case "light-dusk": yield return Guard("light-dusk", LightDusk(), 600f); break;
                case "light-1d": yield return Guard("light-1d", Light1d(), 2400f); break;
                case "light-1e": yield return Guard("light-1e", Light1e(), 2400f); break;
                case "light-1e-top": yield return Guard("light-1e-top", Light1eTop(), 900f); break;
                case "light-g0": yield return Guard("light-g0", LightG0(), 1500f); break;
                case "light-g0-wb": yield return Guard("light-g0-wb", LightG0(true), 600f); break;
                case "light-g1": yield return Guard("light-g1", LightG1(), 2700f); break;
                case "light-g1-recheck": yield return Guard("light-g1-recheck", LightG1("recheck"), 1800f); break;
                case "light-g1-cards": yield return Guard("light-g1-cards", LightG1("cards"), 1200f); break;
                case "light-g3": yield return Guard("light-g3", LightG3(), 2700f); break;
                case "light-g4": yield return Guard("light-g4", LightG4(), 3300f); break;
                case "light-g5": yield return Guard("light-g5", LightG5(), 1800f); break;
                case "light-g5-sweep": yield return Guard("light-g5-sweep", LightG5Sweep(), 3000f); break;
                case "light-g5-late": yield return Guard("light-g5-late", LightG5Sweep(true), 1200f); break;
                case "light-g7": yield return Guard("light-g7", LightG7(), 900f); break;
                case "light-g8": yield return Guard("light-g8", LightG8(), 300f); break;
                case "light-g9": yield return Guard("light-g9", LightG9(), 900f); break;
                case "light-g11": yield return Guard("light-g11", LightG11(), 300f); break;
                case "light-g12": yield return Guard("light-g12", LightG12(), 1000f); break;
                case "light-g13": yield return Guard("light-g13", LightG13(), 400f); break;
                case "light-g14": yield return Guard("light-g14", LightG14(), 400f); break;
                case "light-emit": yield return Guard("light-emit", LightEmit(), 900f); break;
                case "wx-precip": yield return Guard("wx-precip", WxPrecip(), 900f); break;
                case "wx-wet": yield return Guard("wx-wet", WxWet(), 1500f); break;
                case "wx-refl": yield return Guard("wx-refl", WxRefl(), 1200f); break;
                case "pass-order": yield return Guard("pass-order", PassOrderTest(), 600f); break;
                case "refl-p0r": yield return Guard("refl-p0r", ReflP0r(), 1200f); break;
                case "halo": yield return Guard("halo", Halo(), 600f); break;
                case "wx-snow": yield return Guard("wx-snow", WxSnow(), 1100f); break;
                case "snow-pop": yield return Guard("snow-pop", SnowPop(), 900f); break;
                case "snow-look": yield return Guard("snow-look", SnowLook(), 300f); break;
                case "snow-fall": yield return Guard("snow-fall", SnowFall(), 600f); break;
                case "wx-acc": yield return Guard("wx-acc", WxAcc(), 1200f); break;
                case "wx-state": yield return Guard("wx-state", WxStateMode(), 300f); break;
                case "light-g6": yield return Guard("light-g6", LightG6(), 2400f); break;
                case "light-t10": yield return Guard("light-t10", LightT10(), 1500f); break;
                case "gi-b": yield return Guard("gi-b", GiB(), 1500f); break;
                case "wx-probe": yield return Guard("wx-probe", WxProbe(), 600f); break;
                case "wx-sound": yield return Guard("wx-sound", WxSound(), 900f); break;
                case "walk": yield return Walk(); break;   // the owner plays, stepping through scenarios (Walk.cs)
                case "live": yield return Guard("live", Live(), 6 * 3600f); break;   // look tuning in a game left open (Live.cs)
                case "explore":   // the owner plays: no checks, nothing touched; the run ends when the game is closed
                    Info("explore: free play with the mod on; close the game when done; F9 logs the view and saves a shot, F10 moves the sky on to its next mood");
                    float labelUntil = 0f;
                    for (int mark = 1; ; )
                    {
                        yield return null;
                        if (_judgeLabel != null && Time.unscaledTime > labelUntil) _judgeLabel = null;
                        if (Input.GetKeyDown(KeyCode.F10))
                        {
                            var c10 = ModField("_clouds");
                            var kind = c10?.GetType().GetMethod("NextMood")?.Invoke(c10, null);
                            Info($"explore: blending into the next mood: {kind}");
                            _judgeLabel = $"NEXT SKY: {kind} (about 3 minutes)";
                            labelUntil = Time.unscaledTime + 6f;
                            continue;
                        }
                        if (!Input.GetKeyDown(KeyCode.F9)) continue;
                        if (_judgeLabel != null) { _judgeLabel = null; yield return Frames(2); }
                        // Everything look-dev needs to draw the same frame, so a frame the owner reports can be rebuilt.
                        var clouds = ModField("_clouds");
                        string name = $"mark{mark++:00}";
                        if (clouds != null)
                        {
                            LogCamera(clouds, name);
                            var t = clouds.GetType();
                            Info($"judge {name} sky: weather {t.GetProperty("Weather")?.GetValue(clouds)} mood {t.GetProperty("MoodKind")?.GetValue(clouds)}: {t.GetProperty("Mood")?.GetValue(clouds)} time of day {ModTime.TimeOfDay:0.00}");
                        }
                        yield return Shot(name);
                    }
                default: Skip($"mode {_mode.Value}", "not written yet"); break;
            }
        }

        protected override void Restore()
        {
            foreach (var d in _undo.AsEnumerable().Reverse()) { try { d.Dispose(); } catch (Exception e) { L.LogWarning(e); } }
            _undo.Clear();
            foreach (var r in _restore.AsEnumerable().Reverse()) { try { r(); } catch (Exception e) { L.LogWarning(e); } }
            _restore.Clear();
        }

        // ================================================================== facts

        private static string C(Color c) => $"({c.r:0.###}, {c.g:0.###}, {c.b:0.###}{(Mathf.Approximately(c.a, 1f) ? "" : $", a {c.a:0.###}")})";

        private void LogEnvironment(string where)
        {
            Info($"{where}: device '{SystemInfo.graphicsDeviceName}', {SystemInfo.graphicsDeviceType}, '{SystemInfo.graphicsDeviceVersion}', " +
                 $"shader level {SystemInfo.graphicsShaderLevel}, graphics tier {Graphics.activeTier}, screen {Screen.width}x{Screen.height}, vsync {QualitySettings.vSyncCount}, target fps {Application.targetFrameRate}");
            Info($"{where}: quality '{QualitySettings.names[QualitySettings.GetQualityLevel()]}' ({QualitySettings.GetQualityLevel()}), shadows {QualitySettings.shadows}, " +
                 $"distance {QualitySettings.shadowDistance}, cascades {QualitySettings.shadowCascades}, resolution {QualitySettings.shadowResolution}, lodBias {QualitySettings.lodBias}, " +
                 $"pixel lights {QualitySettings.pixelLightCount}, msaa {QualitySettings.antiAliasing}; options {ModGraphics.Options}");
            Info($"{where}: weather {WeatherInfo()}");
            Info($"{where}: dynamic resolution scale {ScalableBufferManager.widthScaleFactor:0.###} x {ScalableBufferManager.heightScaleFactor:0.###}");
            Info($"{where}: ambient {RenderSettings.ambientMode}, sky {C(RenderSettings.ambientSkyColor)}, equator {C(RenderSettings.ambientEquatorColor)}, ground {C(RenderSettings.ambientGroundColor)}, " +
                 $"intensity {RenderSettings.ambientIntensity}; fog {RenderSettings.fog} {RenderSettings.fogMode} {C(RenderSettings.fogColor)} {RenderSettings.fogStartDistance}-{RenderSettings.fogEndDistance}; " +
                 $"reflections {RenderSettings.defaultReflectionMode} intensity {RenderSettings.reflectionIntensity}");
            var sky = RenderSettings.skybox;
            if (sky == null) Info($"{where}: no skybox material");
            else
            {
                string P(string n) => !sky.HasProperty(n) ? "-" : sky.shader.FindPropertyIndex(n) is int i && i >= 0 && sky.shader.GetPropertyType(i) == UnityEngine.Rendering.ShaderPropertyType.Color ? C(sky.GetColor(n))
                    : sky.shader.FindPropertyIndex(n) is int j && j >= 0 && sky.shader.GetPropertyType(j) == UnityEngine.Rendering.ShaderPropertyType.Texture ? (sky.GetTexture(n) ? sky.GetTexture(n).name : "null") : sky.GetFloat(n).ToString("0.###");
                Info($"{where}: skybox '{sky.name}' shader '{sky.shader.name}' (id {sky.GetInstanceID()}): _Tint {P("_Tint")}, _FogHeight {P("_FogHeight")}, _FogSmoothness {P("_FogSmoothness")}, " +
                     $"_FogOffset {P("_FogOffset")}, _FogFill {P("_FogFill")}, _CloudBottomGradient {P("_CloudBottomGradient")}, _CloudTexture {P("_CloudTexture")}, _StarsVisibility {P("_StarsVisibility")}");
            }
            var probes = LightmapSettings.lightProbes;
            Info($"{where}: light probes {(probes == null ? "none" : probes.count.ToString())}" + (probes != null && probes.count > 0
                ? $", bounds {new Bounds(probes.positions[0], Vector3.zero).Let(b => { foreach (var p in probes.positions) b.Encapsulate(p); return b; })}" : ""));
            Info($"{where}: time {ModTime.TimeOfDay:0.0} (cycle {ModTime.HasCycle}, day {ModTime.IsDay}); sun {LightInfo(ModTime.Sun)}; moon {LightInfo(ModTime.Moon)}; RenderSettings.sun {LightInfo(RenderSettings.sun)}");
            var lights = UnityEngine.Object.FindObjectsOfType<Light>();
            Info($"{where}: active lights {lights.Length}: " + string.Join(", ", lights.GroupBy(l => $"{l.type}/{(l.shadows == LightShadows.None ? "no shadows" : l.shadows.ToString())}").Select(g => $"{g.Key} {g.Count()}")));
            foreach (var cam in Camera.allCameras.OrderBy(c => c.depth))
            {
                var ppl = cam.GetComponent<PostProcessLayer>();
                Info($"{where}: camera '{cam.name}' depth {cam.depth} rect {cam.rect} path {cam.renderingPath} actual {cam.actualRenderingPath} hdr {cam.allowHDR} msaa {cam.allowMSAA} " +
                     $"depthTex {cam.depthTextureMode} PPLayer {(ppl ? $"yes (AA {ppl.antialiasingMode}, fog {ppl.fog.enabled})" : "no")} gameplay {cam.GetComponent<GameplayCamera>() != null}");
            }
            foreach (var c in ModCameras.All)
                Info($"{where}: ModCamera {c.LocalPlayerId}: in ambient trigger {c.InAmbientTrigger}, valid {c.IsValid}, enabled {(c.Camera ? c.Camera.enabled : false)}");
            var vols = UnityEngine.Object.FindObjectsOfType<PostProcessVolume>();
            foreach (var v in vols)
            {
                var prof = v.sharedProfile;
                Info($"{where}: PP volume '{v.name}' layer {LayerMask.LayerToName(v.gameObject.layer)} global {v.isGlobal} priority {v.priority} weight {v.weight} profile '{(prof ? prof.name : "none")}': " +
                     (prof ? string.Join(", ", prof.settings.Select(s => $"{s.GetType().Name}{(s.active ? "" : " (inactive)")}{(s.enabled.value ? "" : " (off)")}{EffectDetail(s)}")) : ""));
            }
        }

        /// <summary>Named places the rig's poses can be picked from: map icons with their titles, ambient areas, scene transitions.</summary>
        private void LogPlaces(string where)
        {
            var icons = new List<string>();
            foreach (var icon in UnityEngine.Object.FindObjectsOfType<MinimapIcon>())
            {
                string title = null;
                try { title = icon.GetInfoData()?.GetTitle(); } catch { }
                var p = icon.transform.position;
                icons.Add($"'{(string.IsNullOrEmpty(title) ? icon.gameObject.name : title)}' ({p.x:0},{p.y:0},{p.z:0})");
            }
            Info($"{where}: places, {icons.Count} map icons: " + string.Join("; ", icons.Distinct().Take(300)));
            var areas = UnityEngine.Object.FindObjectsOfType<AmbientTrigger>().Select(t =>
            {
                var col = t.GetComponent<Collider>();
                var b = col ? col.bounds : new Bounds(t.transform.position, Vector3.zero);
                return $"'{t.gameObject.name}' centre ({b.center.x:0},{b.center.y:0},{b.center.z:0}) size ({b.size.x:0},{b.size.y:0},{b.size.z:0})";
            }).ToList();
            Info($"{where}: places, {areas.Count} ambient areas: " + string.Join("; ", areas.Take(200)));
            var gates = UnityEngine.Object.FindObjectsOfType<WobblySceneTransition>().Select(t => { var p = t.transform.position; return $"'{t.gameObject.name}' ({p.x:0},{p.y:0},{p.z:0})"; });
            Info($"{where}: places, scene transitions: " + string.Join("; ", gates));
            var me = UnitySingleton<GameInstance>.Instance.GetPlayerControllers().FirstOrDefault(p => p && p.IsLocal());
            if (me && me.GetPlayerTransform()) { var p = me.GetPlayerTransform().position; Info($"{where}: player 1 at ({p.x:0.0},{p.y:0.0},{p.z:0.0})"); }
        }

        private static string EffectDetail(PostProcessEffectSettings s)
        {
            switch (s)
            {
                case AmbientOcclusion ao: return $" [{ao.mode.value} intensity {ao.intensity.value} thickness {ao.thicknessModifier.value} colour {C(ao.color.value)}]";
                case Bloom b: return $" [intensity {b.intensity.value} threshold {b.threshold.value} knee {b.softKnee.value}]";
                case ColorGrading g: return $" [{g.gradingMode.value} filter {C(g.colorFilter.value)} temp {g.temperature.value} sat {g.saturation.value} postExposure {g.postExposure.value}]";
                default: return "";
            }
        }

        private static string LightInfo(Light l) => l == null ? "none" : $"'{l.name}' {l.type} {C(l.color)} x{l.intensity:0.###} shadows {l.shadows} strength {l.shadowStrength:0.##} enabled {l.isActiveAndEnabled} mode {l.renderMode}";

        // ================================================================== helpers

        private static Color MeanColor(Texture2D shot, Rect viewport, float x0 = 0.2f, float x1 = 0.8f, float y0 = 0.2f, float y1 = 0.8f)
        {
            float r = 0, g = 0, b = 0; int n = 0;
            for (int i = 0; i < 24; i++)
                for (int j = 0; j < 24; j++)
                {
                    float x = viewport.x + viewport.width * (x0 + (x1 - x0) * i / 23f);
                    float y = viewport.y + viewport.height * (y0 + (y1 - y0) * j / 23f);
                    var c = shot.GetPixel((int)(x * (shot.width - 1)), (int)(y * (shot.height - 1)));
                    r += c.r; g += c.g; b += c.b; n++;
                }
            return new Color(r / n, g / n, b / n);
        }

        private static float BrightShare(Texture2D shot, Rect viewport, float above)
        {
            int hit = 0, n = 0;
            for (int i = 0; i < 48; i++)
                for (int j = 0; j < 48; j++)
                {
                    var c = shot.GetPixel((int)((viewport.x + viewport.width * (i + 0.5f) / 48f) * (shot.width - 1)), (int)((viewport.y + viewport.height * (j + 0.5f) / 48f) * (shot.height - 1)));
                    if (c.maxColorComponent >= above) hit++;
                    n++;
                }
            return (float)hit / n;
        }

        private static IEnumerator Capture(Action<Texture2D> got)
        {
            yield return new WaitForEndOfFrame();
            got(ScreenCapture.CaptureScreenshotAsTexture());
        }

        private static IEnumerator MeanOf(Rect[] viewports, Action<Color[]> got, float y0 = 0.2f, float y1 = 0.8f)
        {
            Texture2D shot = null;
            yield return Capture(t => shot = t);
            got(viewports.Select(v => MeanColor(shot, v, 0.2f, 0.8f, y0, y1)).ToArray());
            UnityEngine.Object.Destroy(shot);
        }

        // The time, set the way the Cheats self-test does: startTimeOfDay plus ApplyStartTimeOfDay, which (unlike SetTimeOfDay)
        // never moves the day counter on. The clock is frozen while the test runs, so views compare like with like.
        private static readonly System.Reflection.FieldInfo StartTimeField = HarmonyLib.AccessTools.Field(typeof(DayNightCycle), "startTimeOfDay");
        private float? _speed0;

        // ---- weather: outdoors, the sun's shadows fade out while the weather is foggy (fog end at most 500 m; DayNightCycle.cs:517-519,
        //      WeatherSystem.IsFoggy), so the rig measures in a clear weather and says which one ----

        private static string WeatherName(WeatherData w)
        {
            var so = w?.data;
            string n = so == null ? null : !string.IsNullOrEmpty(so.title) && so.title != "Unknown" ? so.title : so.name;
            return string.IsNullOrEmpty(n) ? "?" : n;
        }

        private static string WeatherInfo()
        {
            if (!UnitySingleton<WeatherSystem>.InstanceExists) return "no weather system";
            var ws = UnitySingleton<WeatherSystem>.Instance;
            var cur = ws.GetCurrentWeatherData();
            var all = ws.GetAllWeatherData() ?? new WeatherData[0];
            return $"'{WeatherName(cur)}' (fog end {cur?.data?.fogEndDistance}), foggy {ws.IsFoggy()}, raining {ws.IsRaining()}, fog now {RenderSettings.fogEndDistance:0}; " +
                   "all: " + string.Join(", ", all.Select((w, i) => $"{i} '{WeatherName(w)}' fog {w?.data?.fogEndDistance}"));
        }

        /// <summary>Sets the first weather that isn't foggy, fully transitioned; puts the old one back in Restore.</summary>
        private IEnumerator ClearWeather()
        {
            if (!UnitySingleton<WeatherSystem>.InstanceExists) { Info("weather: none here"); yield break; }
            var ws = UnitySingleton<WeatherSystem>.Instance;
            var all = ws.GetAllWeatherData() ?? new WeatherData[0];
            int was = Array.IndexOf(all, ws.GetCurrentWeatherData());
            int clear = Array.FindIndex(all, w => w?.data != null && w.data.fogEndDistance > 500f);
            if (clear < 0) { Info("weather: no clear weather in the list"); yield break; }
            if (clear == was && !ws.IsFoggy()) { Info($"weather: already clear ('{WeatherName(all[clear])}')"); yield break; }
            ws.ServerSetWeatherByIndex(clear, true);
            if (was >= 0) _restore.Add(() => { if (UnitySingleton<WeatherSystem>.InstanceExists) UnitySingleton<WeatherSystem>.Instance.ServerSetWeatherByIndex(was, true); });
            yield return Wait(4f);   // the fog distance and the sun's shadow strength lerp in
            Info($"weather: set {clear} '{WeatherName(all[clear])}' (was {was}); now {WeatherInfo()}");
        }

        private void FreezeClock()
        {
            var cycle = DayNightCycle.InstanceExists ? DayNightCycle.Instance : null;
            if (!cycle || _speed0 != null) return;
            _speed0 = cycle.GetSpeed();
            cycle.SetSpeed(0f);
            _restore.Add(() => { if (DayNightCycle.InstanceExists && _speed0 != null) DayNightCycle.Instance.SetSpeed(_speed0.Value); _speed0 = null; });
        }

        private static void SetTime(float t)
        {
            var cycle = DayNightCycle.InstanceExists ? DayNightCycle.Instance : null;
            if (!cycle) return;
            if (StartTimeField != null) { StartTimeField.SetValue(cycle, t); cycle.ApplyStartTimeOfDay(); }
            else cycle.SetTimeOfDay(t);
        }

        private IEnumerator SetTimeAndWait(float t)
        {
            FreezeClock();
            SetTime(t);
            yield return WaitFor(() => Mathf.Abs(Mathf.DeltaAngle(ModTime.TimeOfDay, t)) < 2f, 10f);
            Info($"time set to {t}: reads {ModTime.TimeOfDay:0.0}, day {ModTime.IsDay}");
            yield return Wait(1.2f);   // the game's ambient and light follow on a 0.5 s tick
        }
    }

    internal static class Ext
    {
        public static TOut Let<TIn, TOut>(this TIn x, Func<TIn, TOut> f) => f(x);
    }
}
