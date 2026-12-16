// Lighting run A (mode light-a): the hooks the lighting foundation rests on, before any of it is built.
// Plan and test list: scratch/graphics-overhaul/lighting/strategy.md section 5 (T1 to T7). C# and built-in shaders only.
// At 1280x720 (ResolutionPostfix), with the mod's sky and clouds off so the baseline is the game's own, one camera first,
// then two; T3 swaps the global lighting shader, so it goes last. Every probe first checks its own instrument (a shader
// found, a control on a plain render texture), so a broken tool isn't reported as a broken hook. Each test ends with a
// check that the frame is back at its baseline, so a restore that failed is pinned on the test that made it.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private const int ResW = 1280, ResH = 720;

        /// <summary>Harmony postfix on SaveGraphicsData.PostLoad (the game's only Screen.SetResolution): light-* modes run
        /// at 1280x720 in a window whatever the copy's save says. The save itself isn't changed.</summary>
        private static void ResolutionPostfix() => Screen.SetResolution(ResW, ResH, FullScreenMode.Windowed);
        private const int OwnerW = 3440, OwnerH = 1440;
        private static void OwnerResolutionPostfix() => Screen.SetResolution(OwnerW, OwnerH, FullScreenMode.FullScreenWindow);

        private bool ResolutionOk(string where)
        {
            bool ok = Screen.width == ResW && Screen.height == ResH;
            Check($"light: the game runs at {ResW}x{ResH} ({where})", ok, $"{Screen.width}x{Screen.height}, {Screen.fullScreenMode}");
            return ok;
        }

        // ================================================================== state the hooks apply per camera

        private enum ComposeOp { None, Add, Sub, SubBig, Occlude, CopyOnly }
        private ComposeOp _op;
        private int _opTarget = -1;        // local player id, -1 = every camera
        private bool _opViewport;          // SetViewport(cam.pixelRect) before the draw (split-screen variant)
        private bool _opCopyG3;            // also copy GBuffer3, to see whether it is the camera target under HDR

        private int _probeMode;            // 0 off, 1 Flat + ambientProbe, 2 Custom + ambientProbe, 3 Custom + up/down probe (L0+L1)
        private int _probeTarget = -1;
        private bool _cubeOn;
        private int _cubeTarget = -1;
        private float _cubeIntensity = 1f;
        private float _sunScale = 1f;      // the sun's intensity times this (0: the "no sun" reference)
        private float _fogEnd = -1f, _farClip = -1f;
        private Light _waterSun;           // T4's fallback: an uncookied copy of the sun that lights only the water's layers
        private RenderTexture _uniformCookie;  // T4's control: an all-1 cookie

        private bool _lightHooked;
        private readonly Dictionary<Camera, CommandBuffer> _composeCbs = new Dictionary<Camera, CommandBuffer>();

        // what the before-hook changed, put back in the after-hook
        private bool _sAmb, _sRefl, _sSun, _sFog, _sClip;
        private AmbientMode _sAmbMode;
        private SphericalHarmonicsL2 _sProbe;
        private Color _sSky, _sEq, _sGround;
        private DefaultReflectionMode _sReflMode;
        private Texture _sReflTex;
        private float _sReflInt, _sSunInt, _sFogEnd, _sClipFar;
        private Camera _sClipCam;

        // instruments
        private Shader _reflShader, _blitShader, _shadingShader;
        private Material _addMat, _occMat;
        private Texture2D _plusTex, _minusTex, _bigMinusTex, _bigPlusTex, _whiteTex, _checkerTex;
        private Mesh _leftQuad, _leftStrip;
        private MaterialPropertyBlock _props;
        private RenderTexture _copyBefore, _copyAfter, _copyG3, _cube, _cookie;
        private Cubemap _cubeTex;          // T5's fallback when a cube render texture isn't accepted
        private bool _cubeIsRt;

        private const float AddC = 0.3f, SubC = 0.1f, BigSubC = 5f;
        private const float Sentinel = -7f;   // the copies are cleared to it before each op: still there means the buffer didn't run
        // The cube's colour: half float, so far above 1, for a reflection big enough to see on the game's matte ground.
        private static readonly Color Magenta = new Color(8f, 0f, 8f);

        private static string ShotDir => Path.Combine(Paths.GameRootPath, typeof(SelfTest).Assembly.GetName().Name + "-shots");

        // ================================================================== the run

        /// <summary>What every lighting mode starts from: 1280x720, its instruments, the mod's sky and clouds off, HDR on,
        /// clear weather at noon, the hooks in place.</summary>
        private IEnumerator LightSetup(Action<bool> ok)
        {
            if (!ResolutionOk("start")) { ok(false); yield break; }
            if (!LightInstruments()) { ok(false); yield break; }

            // The game's own look as the baseline: the mod's sky and clouds off (and with them every cloud dispatch).
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            var enabled = ModConfig("Clouds", "Enabled");
            Check("light: the mod is loaded (sky mode and clouds setting found)", _skyMode != null && enabled != null && clouds != null);
            if (_skyMode == null || enabled == null || clouds == null) { ok(false); yield break; }
            string modeWas = _skyMode.GetSerializedValue(), enWas = enabled.GetSerializedValue();
            _restore.Add(() => { _skyMode.SetSerializedValue(modeWas); enabled.SetSerializedValue(enWas); });
            enabled.SetSerializedValue("false");
            yield return SetMode("Game");
            yield return Frames(10);
            var active = clouds.GetType().GetField("_active", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Check("light: the mod's clouds are off (no cloud draws or dispatches)", active != null && !(bool)active.GetValue(clouds));

            ForceHdr();
            var gd = SaveGameManager.Instance ? SaveGameManager.Instance.GetGraphicsData() : null;
            Info($"light: the copy's save has Allow HDR {gd?.bAllowHDR}; cameras now {string.Join(", ", ModCameras.All.Select(c => $"{c.Camera.name} hdr {c.Camera.allowHDR} path {c.Camera.actualRenderingPath} {c.Camera.pixelWidth}x{c.Camera.pixelHeight}"))}");
            Info($"light: R11G11B10 render textures supported {SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RGB111110Float)}, " +
                 $"shadow distance {QualitySettings.shadowDistance}, cascades {QualitySettings.shadowCascades}, sun {LightInfo(ModTime.Sun)}, moon {LightInfo(ModTime.Moon)}");

            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            yield return ClearWeather();
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            EnsureLightHooks();

            ok(true);
        }

        private IEnumerator LightA()
        {
            Info("light-a: run A of the lighting plan (strategy.md T1 to T7), C# and built-in shaders only");
            bool ready = false;
            yield return LightSetup(r => ready = r);
            if (!ready) yield break;

            var village = IslandSpots[0];
            yield return MoveTo(village.Stand);
            yield return Pin(village.Eye, village.Look);
            yield return Frames(30);
            LogEnvironment("light-a village noon");
            yield return Shot("light-village-baseline");
            yield return Guard("T7 frame time, one camera, vanilla 1280x720", LightTiming("1 camera, vanilla"));

            // One camera.
            yield return Guard("T1 control: add, subtract and occlusion on a plain half-float texture", ComposeControl());
            yield return Guard("T1 add and subtract into RT3 at BeforeReflections", ComposeAddSub(village));
            yield return Guard("T5 a cube render texture as the custom reflection", ReflectionCube(village));
            yield return Guard("T1 occlusion written into RT0.a at BeforeReflections", ComposeOcclusion(village));
            yield return Guard("T2 ambientProbe written per camera", AmbientProbe(village));
            yield return Guard("T4 a render texture as the sun's and the moon's cookie", Cookies(village));
            yield return Guard("T6 weather overrides on the host", WeatherOverrides());

            // Two cameras.
            yield return MoveTo(village.Stand);
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            var joined = new Outcome();
            yield return JoinSecondPlayer(joined);
            Check("light: a second local player joins and the screen splits", joined.Ok, Rects());
            if (joined.Ok)
            {
                float settled = 0;
                yield return Settle(LocalControllers(), 30f, s => settled = s);
                ForceHdr();
                yield return Pin(village.Eye, village.Look);
                yield return Frames(30);
                ResolutionOk("two cameras");
                Info($"light: two cameras: {string.Join(", ", ModCameras.All.Select(c => $"id {c.LocalPlayerId} {c.Camera.pixelRect} hdr {c.Camera.allowHDR}"))}");
                yield return Shot("light-two-baseline");
                yield return Guard("T1 add into RT3 per camera in split-screen", ComposeSplit());
                yield return Guard("T2 ambientProbe on one camera of two", AmbientProbeSplit());
                yield return Guard("T5 the custom reflection on one camera of two", ReflectionSplit());
                yield return Guard("T7 frame time, two cameras, vanilla 1280x720", LightTiming("2 cameras, vanilla"));
                Unpin();
                var dropped = new Outcome();
                yield return DropSecondPlayer(dropped);
                Check("light: the second player drops out", dropped.Ok);
                yield return Frames(30);
            }

            // Last: the global lighting-shader swap.
            yield return MoveTo(village.Stand);
            yield return Pin(village.Eye, village.Look);
            yield return Frames(30);
            yield return Guard("T3 SetCustomShader and SetShaderMode at runtime", ShaderSlot(village));
            ResolutionOk("end");
        }

        /// <summary>Run A's second pass (mode light-a2): the checks the first run's "sea" view got wrong (in 1.2 it looks
        /// over a hotel roof), on open water, and the rain's thinning with time for the snow's long-lived particles.</summary>
        private IEnumerator LightA2()
        {
            Info("light-a2: run A's water checks on open sea, and the rain's thinning");
            bool ready = false;
            yield return LightSetup(r => ready = r);
            if (!ready) yield break;
            yield return Guard("T2 ambientProbe on forward water", ProbeWater());
            yield return Guard("T4 forward water under a cookied sun", CookieWater());
            yield return Guard("T6 the rain thinned by the mod", RainThinning());
            ResolutionOk("end");
        }

        /// <summary>Pins the camera looking down at open sea off the paradise beach: the biggest WobblyWater renderer on the
        /// Water layer, then 20 m steps south until nothing solid stands above the water there or around.</summary>
        private IEnumerator SeaView(Action<bool> ok)
        {
            yield return MoveTo(new Vector3(528, 17, -1075));
            var sea = UnityEngine.Object.FindObjectsOfType<Renderer>()
                .Where(r => r && r.enabled && r.sharedMaterial && r.sharedMaterial.shader && r.sharedMaterial.shader.name == "WobblyLife/Custom/WobblyWater" && LayerMask.LayerToName(r.gameObject.layer) == "Water")
                .OrderByDescending(r => r.bounds.size.x * r.bounds.size.z).FirstOrDefault();
            if (!sea) { Check("light: the sea's renderer is found", false); ok(false); yield break; }
            float y = sea.bounds.max.y;
            bool Solid(Vector3 q) => Physics.Raycast(new Vector3(q.x, y + 200f, q.z), Vector3.down, out var hit, 400f, ~0, QueryTriggerInteraction.Ignore) && hit.point.y > y + 0.5f;
            for (int i = 0; i < 60; i++)
            {
                var q = new Vector3(545f, y, -1150f - 20f * i);
                if (Solid(q) || Solid(q + new Vector3(30, 0, 0)) || Solid(q + new Vector3(-30, 0, 0)) || Solid(q + new Vector3(0, 0, 40)) || Solid(q + new Vector3(0, 0, -40))) continue;
                Info($"light: open sea at ({q.x:0},{q.y:0.0},{q.z:0}) on '{sea.name}' (bounds {sea.bounds.min} to {sea.bounds.max})");
                yield return Pin(q + new Vector3(0, 25, 30), q + new Vector3(0, 0, -20));
                yield return Frames(30);
                ok(true);
                yield break;
            }
            Check("light: open sea found south of the paradise beach", false, $"'{sea.name}' bounds {sea.bounds.min} to {sea.bounds.max}");
            ok(false);
        }

        private static readonly Rect Full = new Rect(0, 0, 1, 1);
        private const float SeaX0 = 0.15f, SeaX1 = 0.85f, SeaY0 = 0.05f, SeaY1 = 0.45f;

        private IEnumerator ProbeWater()
        {
            bool ok = false;
            yield return SeaView(r => ok = r);
            if (!ok) yield break;
            float Drop(Color a, Color b) => ((a.g - b.g) + (a.b - b.b)) / 2f;
            Color w0 = default, w1 = default, wc = default;
            yield return Shot("light-a2-sea");
            yield return FrameRegion(Full, SeaX0, SeaX1, SeaY0, SeaY1, c => w0 = c);
            // Control: a flat red ambient colour (the game's own kind of write). If it doesn't move the water either, the water's
            // shader doesn't read the ambient and the probe result says nothing.
            EnsureAmbientHooks(); _ambTarget = -1; _ambTrilight = false; _ambOn = true;
            yield return Frames(15);
            yield return FrameRegion(Full, SeaX0, SeaX1, SeaY0, SeaY1, c => wc = c);
            yield return Shot("light-a2-sea-flat-red-ambient");
            _ambOn = false; yield return Frames(15);
            _probeMode = 2; _probeTarget = -1; yield return Frames(15);
            yield return FrameRegion(Full, SeaX0, SeaX1, SeaY0, SeaY1, c => w1 = c);
            yield return Shot("light-a2-sea-red-probe");
            _probeMode = 0; yield return Frames(15);
            Info($"T2 water: the sea {C(w0)}; flat red ambient colour {C(wc)} (drop {Drop(w0, wc):0.000}); red probe, Custom mode {C(w1)} (drop {Drop(w0, w1):0.000})");
            if (Mathf.Abs(Drop(w0, wc)) > 0.01f) Check("T2: forward water takes the written ambientProbe", Drop(w0, w1) > 0.01f, $"drop {Drop(w0, w1):0.000}, the flat-colour control {Drop(w0, wc):0.000}");
            else Info("T2 water: inconclusive: the flat-colour control doesn't move the water either, so its shader may not read the ambient");
        }

        private void EnsureCookie()
        {
            if (_cookie) return;
            _checkerTex = new Texture2D(64, 64, TextureFormat.RGBA32, false, true) { hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Repeat };
            var px = new Color[64 * 64];
            for (int y = 0; y < 64; y++) for (int x = 0; x < 64; x++) px[y * 64 + x] = new Color(1, 1, 1, ((x / 8 + y / 8) % 2 == 0) ? 1f : 0.15f);
            _checkerTex.SetPixels(px); _checkerTex.Apply(false);
            _cookie = new RenderTexture(64, 64, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear) { name = "GO selftest cookie", hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Point };
            _cookie.Create();
            Graphics.Blit(_checkerTex, _cookie);
        }

        /// <summary>64x64 samples of the frame's green channel over a region (y from the bottom), the channel that carries most
        /// of the sea's sun.</summary>
        private static IEnumerator FrameGreens(float x0, float x1, float y0, float y1, Action<float[]> got)
        {
            Texture2D shot = null;
            yield return Capture(t => shot = t);
            var g = new float[64 * 64];
            for (int i = 0; i < 64; i++)
                for (int j = 0; j < 64; j++)
                    g[i * 64 + j] = shot.GetPixel((int)((x0 + (x1 - x0) * (i + 0.5f) / 64f) * shot.width), (int)((y0 + (y1 - y0) * (j + 0.5f) / 64f) * shot.height)).g;
            UnityEngine.Object.Destroy(shot);
            got(g);
        }

        /// <summary>Per sample, how much of the sun's share a state keeps: (state - no sun) / (as is - no sun), over the samples
        /// where the sun's share is above 0.1. Returns the median, the share above 0.7 and the share below 0.45.</summary>
        private static (float median, float high, float low, int n) Kept(float[] asIs, float[] noSun, float[] state)
        {
            var k = new List<float>();
            for (int i = 0; i < asIs.Length; i++)
            {
                float share = asIs[i] - noSun[i];
                if (share > 0.1f) k.Add((state[i] - noSun[i]) / share);
            }
            if (k.Count == 0) return (0, 0, 0, 0);
            k.Sort();
            return (k[k.Count / 2], k.Count(x => x > 0.7f) / (float)k.Count, k.Count(x => x < 0.45f) / (float)k.Count, k.Count);
        }

        private static string KeptText((float median, float high, float low, int n) k) => $"median {k.median:0.00}, above 0.7 {k.high:P0}, below 0.45 {k.low:P0} ({k.n} samples)";

        /// <summary>Forward water under a cookied sun, per pixel. States: as is, a uniform (all 1) cookie, the checker cookie, the
        /// checker with the sun masked off the Water layer, no sun, and the two-light fallback (checker sun masked off Water plus an
        /// uncookied copy that lights only Water). The near sea, bottom 40% of the frame.</summary>
        private IEnumerator CookieWater()
        {
            var sun = ModTime.Sun;
            if (!sun) { Check("T4: the sun light exists", false); yield break; }
            EnsureCookie();
            if (!_uniformCookie)
            {
                var white = new Texture2D(4, 4, TextureFormat.RGBA32, false, true) { hideFlags = HideFlags.HideAndDontSave };
                white.SetPixels(Enumerable.Repeat(Color.white, 16).ToArray()); white.Apply(false);
                _uniformCookie = new RenderTexture(4, 4, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear) { name = "GO selftest uniform cookie", hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Repeat };
                _uniformCookie.Create();
                Graphics.Blit(white, _uniformCookie);
                UnityEngine.Object.Destroy(white);
            }
            Texture sunCookie0 = sun.cookie; float sunSize0 = sun.cookieSize; int sunMask0 = sun.cullingMask;
            _restore.Add(() => { if (sun) { sun.cookie = sunCookie0; sun.cookieSize = sunSize0; sun.cullingMask = sunMask0; } });
            bool ok = false;
            yield return SeaView(r => ok = r);
            if (!ok) yield break;

            // What's under the view: the colliders straight down, and the water renderers whose bounds hold the point.
            var cam = ModCameras.All.FirstOrDefault()?.Camera;
            if (cam && Physics.Raycast(cam.transform.position, cam.transform.forward, out var look, 500f, ~0, QueryTriggerInteraction.Collide))
                Info($"T4 water: the view's centre hits '{look.collider.name}' (layer {LayerMask.LayerToName(look.collider.gameObject.layer)}) at y {look.point.y:0.0}");
            if (cam)
            {
                var p = cam.transform.position + cam.transform.forward * 40f;
                var hits = Physics.RaycastAll(new Vector3(p.x, 300f, p.z), Vector3.down, 600f, ~0, QueryTriggerInteraction.Collide);
                Info($"T4 water: colliders under ({p.x:0},{p.z:0}): {string.Join(", ", hits.OrderByDescending(h => h.point.y).Select(h => $"'{h.collider.name}' ({LayerMask.LayerToName(h.collider.gameObject.layer)}) y {h.point.y:0.0}"))}");
                var under = UnityEngine.Object.FindObjectsOfType<Renderer>().Where(r => r && r.enabled && r.bounds.min.x <= p.x && r.bounds.max.x >= p.x && r.bounds.min.z <= p.z && r.bounds.max.z >= p.z && r.bounds.max.y < 50f)
                    .Select(r => $"'{r.name}' ({LayerMask.LayerToName(r.gameObject.layer)}, {(r.sharedMaterial && r.sharedMaterial.shader ? r.sharedMaterial.shader.name : "?")}, top {r.bounds.max.y:0.0})").Take(12);
                Info($"T4 water: renderers over that point: {string.Join(", ", under)}");
            }

            const float X0 = 0.15f, X1 = 0.85f, Y0 = 0.05f, Y1 = 0.45f;
            int waterMask = LayerMask.GetMask("Water");
            float[] a = null, u = null, c = null, m = null, z = null, f = null;
            yield return FrameGreens(X0, X1, Y0, Y1, g => a = g);
            sun.cookie = _uniformCookie; sun.cookieSize = 24f;
            yield return Frames(20);
            yield return FrameGreens(X0, X1, Y0, Y1, g => u = g);
            yield return Shot("light-a2-sea-uniform-cookie");
            sun.cookie = _cookie;
            yield return Frames(20);
            yield return FrameGreens(X0, X1, Y0, Y1, g => c = g);
            yield return Shot("light-a2-sea-sun-cookie");
            sun.cullingMask = sunMask0 & ~waterMask;
            yield return Frames(20);
            yield return FrameGreens(X0, X1, Y0, Y1, g => m = g);
            yield return Shot("light-a2-sea-cookie-water-masked");
            sun.cookie = sunCookie0; sun.cullingMask = sunMask0;
            _sunScale = 0f;
            yield return Frames(20);
            yield return FrameGreens(X0, X1, Y0, Y1, g => z = g);
            yield return Shot("light-a2-sea-no-sun");
            _sunScale = 1f;
            yield return Frames(20);
            // The fallback: the checker sun leaves out the Water layer, an uncookied copy lights only it.
            var go = new GameObject("GraphicsOverhaul selftest water sun");
            _waterSun = go.AddComponent<Light>();
            _waterSun.type = LightType.Directional; _waterSun.shadows = LightShadows.None; _waterSun.cullingMask = waterMask;
            sun.cookie = _cookie; sun.cullingMask = sunMask0 & ~waterMask;
            yield return Frames(20);
            yield return FrameGreens(X0, X1, Y0, Y1, g => f = g);
            yield return Shot("light-a2-sea-cookie-plus-water-sun");
            sun.cookie = sunCookie0; sun.cullingMask = sunMask0;
            UnityEngine.Object.Destroy(go); _waterSun = null;
            yield return Frames(10);

            var ku = Kept(a, z, u); var kc = Kept(a, z, c); var km = Kept(a, z, m); var kf = Kept(a, z, f);
            Info($"T4 water, kept share of the sun per sample: uniform cookie {KeptText(ku)}; checker {KeptText(kc)}; checker with the sun off Water {KeptText(km)}; fallback {KeptText(kf)}");
            if (ku.n < 500) { Info("T4 water: inconclusive: the sun barely lights this view"); yield break; }
            Info($"T4 water: {(ku.median < 0.8f ? "a uniform cookie already costs the water its sun: the cookied sun leaves ForwardBase, as the desk reading said" : "a uniform cookie keeps the water's sun")}; " +
                 $"{(kc.high > 0.25f && kc.low > 0.25f ? "the checker shows on the water" : "no sunlit checker on the water")}; " +
                 $"{(Mathf.Abs(km.median - kc.median) < 0.05f ? "masking the sun off Water changes nothing, so what's left is from below the water" : "masking the sun off Water changes it")}");
            Check("T4 fallback: with the cookied sun off the Water layer and an uncookied copy on it, the water keeps its full sun", kf.median > 0.85f && kf.low < 0.1f, KeptText(kf));
        }

        private IEnumerator RainThinning()
        {
            if (!UnitySingleton<WeatherSystem>.InstanceExists) { Info("T6: no weather system"); yield break; }
            var ws = UnitySingleton<WeatherSystem>.Instance;
            var village = IslandSpots[0];
            yield return MoveTo(village.Stand);
            yield return Pin(village.Eye, village.Look);
            var all = ws.GetAllWeatherData() ?? new WeatherData[0];
            int rain = Array.FindIndex(all, w => w?.data != null && w.data.rainState != WeatherIntensity.None && !w.data.bIsStorm);
            if (rain < 0) { Info("T6: no rain weather in the list"); yield break; }
            int was = Array.IndexOf(all, ws.GetCurrentWeatherData());
            _restore.Add(() => { if (UnitySingleton<WeatherSystem>.InstanceExists && was >= 0) UnitySingleton<WeatherSystem>.Instance.ServerSetWeatherByIndex(was, true); });
            ws.ServerSetWeatherByIndex(rain, true);
            yield return Wait(20f);
            var fx = UnityEngine.Object.FindObjectsOfType<GameplayCameraFX>().FirstOrDefault(f => f && f.currentFX);
            var ps = fx ? fx.currentFX : null;
            if (!ps) { Check("T6: the camera's rain particles are found", false); yield break; }
            var systems = ps.GetComponentsInChildren<ParticleSystem>(true);
            var rates0 = systems.Select(x => x.emission.rateOverTimeMultiplier).ToArray();
            _restore.Add(() => { for (int i = 0; i < systems.Length; i++) if (systems[i]) { var e = systems[i].emission; e.rateOverTimeMultiplier = rates0[i]; } });
            int n0 = systems.Sum(x => x.particleCount);
            float life = systems.Max(x => x.main.startLifetime.constantMax);
            Info($"T6: '{ps.name}' ({systems.Length} systems, rates {string.Join("/", rates0.Select(x => x.ToString("0.#")))}, lifetime up to {life:0.#} s), {n0} particles");
            for (int i = 0; i < systems.Length; i++) { var e = systems[i].emission; e.rateOverTimeMultiplier = rates0[i] * 0.3f; }
            yield return Wait(Mathf.Clamp(life * 1.5f, 6f, 30f));
            int n1 = systems.Sum(x => x.particleCount);
            yield return Shot("light-a2-rain-eased-30pc");
            Check("T6: the rain thinned by the mod (emission at 30%) thins on screen", n1 < n0 * 0.6f, $"{n0} -> {n1} particles");
            for (int i = 0; i < systems.Length; i++) if (systems[i]) { var e = systems[i].emission; e.rateOverTimeMultiplier = rates0[i]; }
            ws.ServerSetWeatherByIndex(was >= 0 ? was : 0, true);
            yield return Wait(12f);
        }

        // ================================================================== instruments

        private bool LightInstruments()
        {
            _reflShader = Shader.Find("Hidden/Internal-DeferredReflections");
            _blitShader = Shader.Find("Hidden/BlitCopy");
            _shadingShader = Shader.Find("Hidden/Internal-DeferredShading");
            Check("light instrument: Hidden/Internal-DeferredReflections is in the player", _reflShader != null);
            Check("light instrument: Hidden/BlitCopy is in the player", _blitShader != null);
            Check("light instrument: Hidden/Internal-DeferredShading is in the player", _shadingShader != null);
            if (!_reflShader) return false;

            _addMat = new Material(_reflShader) { hideFlags = HideFlags.HideAndDontSave, name = "GO selftest add" };
            _addMat.SetFloat("_SrcBlend", (float)BlendMode.One);
            _addMat.SetFloat("_DstBlend", (float)BlendMode.One);
            _addMat.EnableKeyword("UNITY_HDR_ON");
            // RT0.a to 0 where drawn: colour x DstColor (white texture, so unchanged) + 0; the pass returns alpha 0.
            _occMat = new Material(_reflShader) { hideFlags = HideFlags.HideAndDontSave, name = "GO selftest occlusion" };
            _occMat.SetFloat("_SrcBlend", (float)BlendMode.DstColor);
            _occMat.SetFloat("_DstBlend", (float)BlendMode.Zero);
            _occMat.EnableKeyword("UNITY_HDR_ON");
            _props = new MaterialPropertyBlock();

            _plusTex = Solid(AddC); _minusTex = Solid(-SubC); _bigMinusTex = Solid(-BigSubC); _bigPlusTex = Solid(BigSubC); _whiteTex = Solid(1f);
            _restore.Add(() => { foreach (var o in new UnityEngine.Object[] { _addMat, _occMat, _plusTex, _minusTex, _bigMinusTex, _bigPlusTex, _whiteTex, _leftQuad, _leftStrip }) if (o) UnityEngine.Object.Destroy(o); });

            // The left half of the screen in clip space, both windings (a Y flip into a render texture reverses them).
            _leftQuad = new Mesh { name = "GO selftest left half" };
            _leftQuad.vertices = new[] { new Vector3(-1, -1, 0.5f), new Vector3(0, -1, 0.5f), new Vector3(0, 1, 0.5f), new Vector3(-1, 1, 0.5f) };
            _leftQuad.triangles = new[] { 0, 1, 2, 0, 2, 3, 0, 2, 1, 0, 3, 2 };
            _leftQuad.bounds = new Bounds(Vector3.zero, Vector3.one * 100f);
            // A thin full-height strip at the left edge, for the signedness check (-5 drawn, read, then +5 drawn back).
            _leftStrip = new Mesh { name = "GO selftest left strip" };
            _leftStrip.vertices = new[] { new Vector3(-1, -1, 0.5f), new Vector3(-0.9f, -1, 0.5f), new Vector3(-0.9f, 1, 0.5f), new Vector3(-1, 1, 0.5f) };
            _leftStrip.triangles = _leftQuad.triangles;
            _leftStrip.bounds = _leftQuad.bounds;
            return true;
        }

        private static Texture2D Solid(float v)
        {
            var t = new Texture2D(4, 4, TextureFormat.RGBAHalf, false, true) { hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Point };
            t.SetPixels(Enumerable.Repeat(new Color(v, v, v, 1f), 16).ToArray());
            t.Apply(false);
            return t;
        }

        private static RenderTexture FloatRt(int w, int h, string name) =>
            new RenderTexture(w, h, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear) { name = name, hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Point };

        private void EnsureCopies(int w, int h)
        {
            if (_copyBefore && _copyBefore.width == w && _copyBefore.height == h) return;
            foreach (var r in new[] { _copyBefore, _copyAfter, _copyG3 }) if (r) { r.Release(); UnityEngine.Object.Destroy(r); }
            _copyBefore = FloatRt(w, h, "GO selftest before"); _copyAfter = FloatRt(w, h, "GO selftest after"); _copyG3 = FloatRt(w, h, "GO selftest gbuffer3");
        }

        /// <summary>Reads a render texture into a float texture (call at the end of a frame).</summary>
        private static Texture2D ReadFloat(RenderTexture rt)
        {
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            var t = new Texture2D(rt.width, rt.height, TextureFormat.RGBAFloat, false, true);
            t.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0, false);
            t.Apply(false);
            RenderTexture.active = prev;
            return t;
        }

        /// <summary>Mean of a region (fractions of the texture; y from the bottom), alpha included, and the smallest red.</summary>
        private static Vector4 Region(Texture2D t, float x0, float x1, float y0, float y1, out float minR)
        {
            Vector4 s = Vector4.zero; int n = 0; minR = float.MaxValue;
            for (int i = 0; i < 32; i++)
                for (int j = 0; j < 32; j++)
                {
                    var c = t.GetPixel((int)((x0 + (x1 - x0) * (i + 0.5f) / 32f) * t.width), (int)((y0 + (y1 - y0) * (j + 0.5f) / 32f) * t.height));
                    s += new Vector4(c.r, c.g, c.b, c.a); n++;
                    minR = Mathf.Min(minR, c.r);
                }
            return s / n;
        }
        private static Vector4 Region(Texture2D t, float x0, float x1, float y0 = 0.1f, float y1 = 0.9f) => Region(t, x0, x1, y0, y1, out _);

        private static string V(Vector4 v) => $"({v.x:0.###}, {v.y:0.###}, {v.z:0.###}, a {v.w:0.###})";
        private static float Rgb(Vector4 v) => (v.x + v.y + v.z) / 3f;

        /// <summary>The RenderTexture-to-PNG dump: colour clamped to 0..1 (scaled), or the alpha as grey.</summary>
        private static void DumpPng(Texture2D floatTex, string name, bool alpha = false, float scale = 1f)
        {
            try
            {
                var px = floatTex.GetPixels();
                var o = new Texture2D(floatTex.width, floatTex.height, TextureFormat.RGBA32, false);
                for (int i = 0; i < px.Length; i++)
                {
                    var c = px[i];
                    px[i] = alpha ? new Color(c.a, c.a, c.a, 1f) : new Color(Mathf.Clamp01(c.r * scale), Mathf.Clamp01(c.g * scale), Mathf.Clamp01(c.b * scale), 1f);
                }
                o.SetPixels(px);
                o.Apply(false);
                Directory.CreateDirectory(ShotDir);
                var file = Path.Combine(ShotDir, $"rt-{name}.png");
                File.WriteAllBytes(file, o.EncodeToPNG());
                UnityEngine.Object.Destroy(o);
                Info($"render texture dump {file}");
            }
            catch (Exception e) { Info($"render texture dump {name} failed: {e.Message}"); }
        }

        /// <summary>Final frame, mean of a region of one camera's view (fractions of the view; y from the bottom).</summary>
        private static IEnumerator FrameRegion(Rect view, float x0, float x1, float y0, float y1, Action<Color> got)
        {
            Texture2D shot = null;
            yield return Capture(t => shot = t);
            got(MeanColor(shot, view, x0, x1, y0, y1));
            UnityEngine.Object.Destroy(shot);
        }

        private static float Magenta01(Color c) => (c.r + c.b) / 2f - c.g;
        private static float Dist(Color a, Color b) => Mathf.Sqrt((a.r - b.r) * (a.r - b.r) + (a.g - b.g) * (a.g - b.g) + (a.b - b.b) * (a.b - b.b));

        /// <summary>Luminance mean and spread of a region of the final frame (the cookie's checker shows as spread).</summary>
        private static IEnumerator FrameSpread(float x0, float x1, float y0, float y1, Action<float, float> got)
        {
            Texture2D shot = null;
            yield return Capture(t => shot = t);
            var l = new List<float>();
            for (int i = 0; i < 64; i++)
                for (int j = 0; j < 64; j++)
                {
                    var c = shot.GetPixel((int)((x0 + (x1 - x0) * (i + 0.5f) / 64f) * shot.width), (int)((y0 + (y1 - y0) * (j + 0.5f) / 64f) * shot.height));
                    l.Add(0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b);
                }
            UnityEngine.Object.Destroy(shot);
            float m = l.Average();
            got(m, Mathf.Sqrt(l.Select(x => (x - m) * (x - m)).Average()));
        }

        private Color _base;
        private IEnumerator TakeBaseline(string what)
        {
            yield return Frames(20);
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.05f, 0.95f, 0.05f, 0.95f, c => _base = c);
            Info($"light baseline {what}: {C(_base)}");
        }

        /// <summary>The frame is back at the baseline after a test (CTAA jitters, so a tolerance, not per pixel).</summary>
        private IEnumerator BackToBaseline(string after)
        {
            yield return Frames(30);
            Color now = default;
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.05f, 0.95f, 0.05f, 0.95f, c => now = c);
            Check($"light: the frame is back at its baseline after {after}", Dist(now, _base) < 0.02f, $"{C(now)} against {C(_base)} (off by {Dist(now, _base):0.000})");
        }

        // ================================================================== hooks

        private void EnsureLightHooks()
        {
            if (_lightHooked) return;
            _lightHooked = true;
            _undo.Add(ModCameras.OnBeforeRender(this, "light state", LightBefore));
            _undo.Add(ModCameras.OnAfterRender(this, "light state", LightAfter));
            _restore.Add(() =>
            {
                foreach (var kv in _composeCbs) if (kv.Key) kv.Key.RemoveCommandBuffer(CameraEvent.BeforeReflections, kv.Value);
                foreach (var kv in _composeCbs) kv.Value.Release();
                _composeCbs.Clear();
                foreach (var r in new[] { _copyBefore, _copyAfter, _copyG3, _cube, _cookie, _uniformCookie }) if (r) { r.Release(); UnityEngine.Object.Destroy(r); }
                if (_cubeTex) UnityEngine.Object.Destroy(_cubeTex);
                if (_checkerTex) UnityEngine.Object.Destroy(_checkerTex);
                if (_waterSun) UnityEngine.Object.Destroy(_waterSun.gameObject);
            });
        }

        private static bool Targets(int target, ModCamera c) => target < 0 || c.LocalPlayerId == target;

        private void LightBefore(ModCamera c)
        {
            var cam = c.Camera;
            if (!cam) return;
            RecordCompose(c, cam);

            if (_probeMode != 0 && Targets(_probeTarget, c))
            {
                _sAmb = true;
                _sAmbMode = RenderSettings.ambientMode; _sProbe = RenderSettings.ambientProbe;
                _sSky = RenderSettings.ambientSkyColor; _sEq = RenderSettings.ambientEquatorColor; _sGround = RenderSettings.ambientGroundColor;
                var sh = new SphericalHarmonicsL2();
                if (_probeMode == 3)
                {
                    // Up red, down blue: L0 and L1 only (L2 zeroed), the form the compose pass relies on.
                    sh.AddAmbientLight(new Color(0.15f, 0.05f, 0.15f));
                    sh.AddDirectionalLight(Vector3.up, Red, 1.2f);
                    sh.AddDirectionalLight(Vector3.down, new Color(0.05f, 0.05f, 1f), 1.2f);
                    for (int ch = 0; ch < 3; ch++) for (int k = 4; k < 9; k++) sh[ch, k] = 0f;
                }
                else sh.AddAmbientLight(Red);
                if (_probeMode >= 2) RenderSettings.ambientMode = AmbientMode.Custom;
                RenderSettings.ambientProbe = sh;
            }
            if (_cubeOn && Targets(_cubeTarget, c))
            {
                _sRefl = true;
                _sReflMode = RenderSettings.defaultReflectionMode; _sReflTex = RenderSettings.customReflectionTexture; _sReflInt = RenderSettings.reflectionIntensity;
                try
                {
                    RenderSettings.defaultReflectionMode = DefaultReflectionMode.Custom;
                    RenderSettings.customReflectionTexture = _cubeIsRt ? (Texture)_cube : _cubeTex;
                    RenderSettings.reflectionIntensity = _cubeIntensity;
                }
                catch (Exception e) { Info($"light: custom reflection refused in the hook: {e.Message}"); }
            }
            var sun = ModTime.Sun;
            if (!Mathf.Approximately(_sunScale, 1f) && sun)
            {
                _sSun = true; _sSunInt = sun.intensity;
                sun.intensity *= _sunScale;
            }
            if (_waterSun && sun)
            {
                // After the game's own per-camera sun writes, so the copy matches what this camera's sun is.
                _waterSun.transform.rotation = sun.transform.rotation;
                _waterSun.color = sun.color;
                _waterSun.intensity = sun.intensity;
                _waterSun.enabled = sun.isActiveAndEnabled;
            }
            if (_fogEnd > 0f && c.LocalPlayerId == 0)
            {
                _sFog = true; _sFogEnd = RenderSettings.fogEndDistance;
                RenderSettings.fogEndDistance = _fogEnd;
            }
            if (_farClip > 0f && c.LocalPlayerId == 0)
            {
                _sClip = true; _sClipCam = cam; _sClipFar = cam.farClipPlane;
                cam.farClipPlane = _farClip;
            }
        }

        private void LightAfter(ModCamera c)
        {
            if (_sAmb)
            {
                _sAmb = false;
                RenderSettings.ambientMode = _sAmbMode;
                RenderSettings.ambientSkyColor = _sSky; RenderSettings.ambientEquatorColor = _sEq; RenderSettings.ambientGroundColor = _sGround;
                RenderSettings.ambientProbe = _sProbe;
            }
            if (_sRefl)
            {
                _sRefl = false;
                try { RenderSettings.defaultReflectionMode = _sReflMode; RenderSettings.customReflectionTexture = _sReflTex; RenderSettings.reflectionIntensity = _sReflInt; }
                catch (Exception e) { Info($"light: custom reflection restore failed: {e.Message}"); }
            }
            if (_sSun) { _sSun = false; var sun = ModTime.Sun; if (sun) sun.intensity = _sSunInt; }
            if (_sFog) { _sFog = false; RenderSettings.fogEndDistance = _sFogEnd; }
            if (_sClip) { _sClip = false; if (_sClipCam) _sClipCam.farClipPlane = _sClipFar; }
        }

        private void RecordCompose(ModCamera c, Camera cam)
        {
            if (!_composeCbs.TryGetValue(cam, out var cb))
            {
                cb = new CommandBuffer { name = "GraphicsOverhaul selftest compose" };
                cam.AddCommandBuffer(CameraEvent.BeforeReflections, cb);
                _composeCbs[cam] = cb;
            }
            cb.Clear();
            if (_op == ComposeOp.None || !Targets(_opTarget, c)) return;
            bool g0 = _op == ComposeOp.Occlude;
            RenderTargetIdentifier target = g0 ? BuiltinRenderTextureType.GBuffer0 : BuiltinRenderTextureType.CameraTarget;
            EnsureCopies(cam.pixelWidth, cam.pixelHeight);
            cb.Blit(target, _copyBefore);
            if (_opCopyG3) cb.Blit(BuiltinRenderTextureType.GBuffer3, _copyG3);
            var mesh = _op == ComposeOp.SubBig ? _leftStrip : _leftQuad;
            if (_op != ComposeOp.CopyOnly)
            {
                cb.SetRenderTarget(target);
                if (_opViewport) cb.SetViewport(cam.pixelRect);
                cb.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.identity);
                _props.Clear();
                _props.SetTexture("_CameraReflectionsTexture", _op == ComposeOp.Add ? _plusTex : _op == ComposeOp.Sub ? _minusTex : _op == ComposeOp.SubBig ? _bigMinusTex : _whiteTex);
                cb.DrawMesh(mesh, Matrix4x4.identity, g0 ? _occMat : _addMat, 0, 1, _props);
            }
            cb.Blit(target, _copyAfter);
            if (_op == ComposeOp.SubBig)
            {
                // Put the -5 back at once, so no negative value reaches the lighting, bloom or CTAA's history (with an
                // unsigned target the strip ends up bright, never negative).
                cb.SetRenderTarget(target);
                if (_opViewport) cb.SetViewport(cam.pixelRect);
                cb.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.identity);
                var back = new MaterialPropertyBlock();
                back.SetTexture("_CameraReflectionsTexture", _bigPlusTex);
                cb.DrawMesh(mesh, Matrix4x4.identity, _addMat, 0, 1, back);
            }
            // Leave the state as Unity left it: the camera target bound and the camera's matrices, since the reflections
            // and the light volumes draw right after this event.
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            cb.SetViewProjectionMatrices(cam.worldToCameraMatrix, cam.projectionMatrix);
        }

        // ================================================================== T1

        private IEnumerator ComposeControl()
        {
            var rt = new RenderTexture(64, 32, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear) { filterMode = FilterMode.Point };
            rt.Create();
            try
            {
                var bg = new Color(0.5f, 0.5f, 0.5f, 0.8f);
                Vector4 Run(Material m, Texture src, out Vector4 right)
                {
                    var cb = new CommandBuffer { name = "GO selftest control" };
                    cb.SetRenderTarget(rt);
                    cb.ClearRenderTarget(false, true, bg);
                    cb.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.identity);
                    var p = new MaterialPropertyBlock();
                    p.SetTexture("_CameraReflectionsTexture", src);
                    cb.DrawMesh(_leftQuad, Matrix4x4.identity, m, 0, 1, p);
                    Graphics.ExecuteCommandBuffer(cb);
                    cb.Release();
                    var t = ReadFloat(rt);
                    var left = Region(t, 0.05f, 0.45f);
                    right = Region(t, 0.55f, 0.95f);
                    UnityEngine.Object.Destroy(t);
                    return left;
                }
                yield return new WaitForEndOfFrame();
                var aL = Run(_addMat, _plusTex, out var aR);
                var sL = Run(_addMat, _minusTex, out var sR);
                var oL = Run(_occMat, _whiteTex, out var oR);
                Info($"T1 control: add {V(aL)} | {V(aR)}; subtract {V(sL)} | {V(sR)}; occlusion {V(oL)} | {V(oR)}");
                Check("T1 control: the add material adds to the left half only", Mathf.Abs(Rgb(aL) - (0.5f + AddC)) < 0.01f && Mathf.Abs(Rgb(aR) - 0.5f) < 0.01f);
                Check("T1 control: a negative texture subtracts", Mathf.Abs(Rgb(sL) - (0.5f - SubC)) < 0.01f && Mathf.Abs(Rgb(sR) - 0.5f) < 0.01f);
                Check("T1 control: the occlusion material zeroes alpha on the left half and keeps the colour", oL.w < 0.01f && Mathf.Abs(Rgb(oL) - 0.5f) < 0.01f && Mathf.Abs(oR.w - 0.8f) < 0.01f);
            }
            finally { rt.Release(); UnityEngine.Object.Destroy(rt); }
        }

        /// <summary>Sets an op, waits for the copies of a later frame, reads them.</summary>
        private IEnumerator ComposeRead(ComposeOp op, int target, Action<Texture2D, Texture2D> got)
        {
            var cam = ModCameras.All.Where(c => c.Camera && (target < 0 || c.LocalPlayerId == target)).Select(c => c.Camera).FirstOrDefault();
            if (!cam) { Info($"T1: no camera {target}"); got(null, null); yield break; }
            _op = ComposeOp.None;
            yield return null;
            EnsureCopies(cam.pixelWidth, cam.pixelHeight);
            foreach (var r in new[] { _copyBefore, _copyAfter }) { Graphics.SetRenderTarget(r); GL.Clear(false, true, new Color(Sentinel, Sentinel, Sentinel, Sentinel)); }
            Graphics.SetRenderTarget(null);
            _op = op; _opTarget = target;
            yield return Frames(6);
            yield return new WaitForEndOfFrame();
            var b = ReadFloat(_copyBefore);
            var a = ReadFloat(_copyAfter);
            if (Mathf.Approximately(b.GetPixel(b.width / 2, b.height / 2).r, Sentinel) || Mathf.Approximately(a.GetPixel(a.width / 2, a.height / 2).r, Sentinel))
            {
                Info($"T1: no copy was made for {op} (the command buffer at BeforeReflections didn't run)");
                UnityEngine.Object.Destroy(b); UnityEngine.Object.Destroy(a);
                _op = ComposeOp.None; got(null, null); yield break;
            }
            got(b, a);
        }

        /// <summary>Before minus after over the samples of a region whose before value is above a floor (so the sky's
        /// near-zero pixels at BeforeReflections, which an unsigned target would clamp, are left out).</summary>
        private static float PairedDrop(Texture2D before, Texture2D after, float x0, float x1, float floor, out int used)
        {
            float sum = 0; used = 0;
            for (int i = 0; i < 32; i++)
                for (int j = 0; j < 32; j++)
                {
                    int x = (int)((x0 + (x1 - x0) * (i + 0.5f) / 32f) * before.width), y = (int)((0.1f + 0.8f * (j + 0.5f) / 32f) * before.height);
                    var b = before.GetPixel(x, y); var a = after.GetPixel(x, y);
                    float bv = (b.r + b.g + b.b) / 3f;
                    if (bv < floor) continue;
                    sum += bv - (a.r + a.g + a.b) / 3f; used++;
                }
            return used > 0 ? sum / used : 0f;
        }

        private IEnumerator ComposeAddSub(Spot s)
        {
            yield return TakeBaseline("village, for T1");
            Color baseL = default, baseR = default;
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.05f, 0.45f, 0.05f, 0.5f, c => baseL = c);
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.55f, 0.95f, 0.05f, 0.5f, c => baseR = c);

            Texture2D b = null, a = null;
            _opCopyG3 = true;
            yield return ComposeRead(ComposeOp.Add, -1, (x, y) => { b = x; a = y; });
            _opCopyG3 = false;
            if (b == null) { Check("T1: a mod command buffer at BeforeReflections runs and copies RT3", false); yield break; }
            var bL = Region(b, 0.05f, 0.45f); var bR = Region(b, 0.55f, 0.95f);
            var aL = Region(a, 0.05f, 0.45f); var aR = Region(a, 0.55f, 0.95f);
            Info($"T1 add {AddC}: RT3 before {V(bL)} | {V(bR)}, after {V(aL)} | {V(aR)} ({_copyAfter.width}x{_copyAfter.height})");
            DumpPng(b, "t1-rt3-before"); DumpPng(a, "t1-rt3-after-add");
            Check("T1: adding into RT3 at BeforeReflections lands on the left half, by the amount drawn",
                Mathf.Abs(Rgb(aL) - Rgb(bL) - AddC) < 0.02f && Mathf.Abs(Rgb(aR) - Rgb(bR)) < 0.02f,
                $"left +{Rgb(aL) - Rgb(bL):0.0000}, right +{Rgb(aR) - Rgb(bR):0.0000}");
            var g3 = ReadFloat(_copyG3);
            var gL = Region(g3, 0.05f, 0.45f);
            Info($"T1: GBuffer3 copied at the same point {V(gL)} against the camera target {V(bL)}: {(Dist(new Color(gL.x, gL.y, gL.z), new Color(bL.x, bL.y, bL.z)) < 0.01f ? "the same (RT3 is the camera target under HDR)" : "different")}");
            UnityEngine.Object.Destroy(g3);
            yield return Shot("light-t1-add");
            Color fL = default, fR = default;
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.05f, 0.45f, 0.05f, 0.5f, c => fL = c);
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.55f, 0.95f, 0.05f, 0.5f, c => fR = c);
            Check("T1: the add shows in the final frame on the left half only", Rgb(fL) - Rgb(baseL) > 0.05f && Mathf.Abs(Rgb(fR) - Rgb(baseR)) < 0.03f,
                $"left {C(baseL)} -> {C(fL)}, right {C(baseR)} -> {C(fR)}");
            UnityEngine.Object.Destroy(b); UnityEngine.Object.Destroy(a);

            yield return ComposeRead(ComposeOp.Sub, -1, (x, y) => { b = x; a = y; });
            if (b != null)
            {
                float dropL = PairedDrop(b, a, 0.05f, 0.45f, SubC + 0.05f, out int usedL);
                float dropR = PairedDrop(b, a, 0.55f, 0.95f, SubC + 0.05f, out int usedR);
                Info($"T1 subtract {SubC}: over the samples brighter than {SubC + 0.05f} ({usedL} left, {usedR} right): left -{dropL:0.0000}, right -{dropR:0.0000}");
                Check("T1: subtracting from RT3 at BeforeReflections works", usedL > 50 && Mathf.Abs(dropL - SubC) < 0.02f && Mathf.Abs(dropR) < 0.02f,
                    $"left -{dropL:0.0000} ({usedL} samples), right -{dropR:0.0000}");
                UnityEngine.Object.Destroy(b); UnityEngine.Object.Destroy(a);
            }
            // Can RT3 hold negative values (half float) or does it clamp at 0 (R11G11B10)? Decides the compose pass's precision.
            yield return ComposeRead(ComposeOp.SubBig, -1, (x, y) => { b = x; a = y; });
            if (b != null)
            {
                Region(a, 0.005f, 0.045f, 0.1f, 0.9f, out float minR);
                Info($"T1: after subtracting {BigSubC} in a strip at the left edge, its smallest red is {minR:0.###}: RT3 {(minR < -1f ? "is signed (half float)" : "clamps at 0 (an unsigned format such as R11G11B10)")}");
                UnityEngine.Object.Destroy(b); UnityEngine.Object.Destroy(a);
            }
            _op = ComposeOp.None;
            yield return Frames(60);
            yield return BackToBaseline("T1 add and subtract");
        }

        private IEnumerator ComposeOcclusion(Spot s)
        {
            // With the magenta cube (T5) at full strength, so the reflections the occlusion removes are large enough to see.
            _cubeOn = true; _cubeTarget = -1; _cubeIntensity = 1f;
            yield return Frames(20);
            Color withCube = default, withCubeR = default, copyL = default, copyR = default;
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.05f, 0.45f, 0.05f, 0.5f, c => withCube = c);
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.55f, 0.95f, 0.05f, 0.5f, c => withCubeR = c);
            // Control: the same buffer copying the targets but drawing nothing leaves the frame (reflections included) as it was.
            Texture2D b = null, a = null;
            yield return ComposeRead(ComposeOp.CopyOnly, -1, (x, y) => { b = x; a = y; });
            if (b != null) { UnityEngine.Object.Destroy(b); UnityEngine.Object.Destroy(a); }
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.05f, 0.45f, 0.05f, 0.5f, c => copyL = c);
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.55f, 0.95f, 0.05f, 0.5f, c => copyR = c);
            Check("T1 control: the buffer at BeforeReflections with its copies but no draw leaves the frame as it was", Dist(copyL, withCube) < 0.03f && Dist(copyR, withCubeR) < 0.03f,
                $"left {C(withCube)} -> {C(copyL)}, right {C(withCubeR)} -> {C(copyR)}");
            yield return ComposeRead(ComposeOp.Occlude, -1, (x, y) => { b = x; a = y; });
            if (b == null) { Check("T1: the occlusion write's command buffer runs", false); _cubeOn = false; yield break; }
            var bL = Region(b, 0.05f, 0.45f); var bR = Region(b, 0.55f, 0.95f);
            var aL = Region(a, 0.05f, 0.45f); var aR = Region(a, 0.55f, 0.95f);
            Info($"T1 occlusion: RT0 before {V(bL)} | {V(bR)}, after {V(aL)} | {V(aR)}");
            DumpPng(b, "t1-rt0-alpha-before", alpha: true); DumpPng(a, "t1-rt0-alpha-after", alpha: true);
            Check("T1: RT0.a is 0 on the left half, the rest of RT0 untouched", aL.w < 0.01f && Mathf.Abs(aR.w - bR.w) < 0.01f && Mathf.Abs(Rgb(aL) - Rgb(bL)) < 0.01f,
                $"alpha left {bL.w:0.###} -> {aL.w:0.###}, right {bR.w:0.###} -> {aR.w:0.###}");
            yield return Shot("light-t1-occlusion-magenta-cube");
            Color fL = default, fR = default;
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.05f, 0.45f, 0.05f, 0.5f, c => fL = c);
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.55f, 0.95f, 0.05f, 0.5f, c => fR = c);
            Check("T1: with RT0.a at 0 the reflections vanish there (the magenta cube's tint goes on the left half, stays on the right)",
                Magenta01(withCube) - Magenta01(fL) > 0.02f && Mathf.Abs(Magenta01(withCubeR) - Magenta01(fR)) < 0.02f,
                $"magenta left {Magenta01(withCube):0.000} -> {Magenta01(fL):0.000}, right {Magenta01(withCubeR):0.000} -> {Magenta01(fR):0.000}");
            UnityEngine.Object.Destroy(b); UnityEngine.Object.Destroy(a);
            _op = ComposeOp.None; _cubeOn = false;
            yield return BackToBaseline("T1 occlusion");
        }

        private IEnumerator ComposeSplit()
        {
            var cams = ModCameras.All.Where(c => c.Camera && c.Camera.isActiveAndEnabled).OrderBy(c => c.LocalPlayerId).ToList();
            if (cams.Count < 2) { Check("T1 split: two cameras", false); yield break; }
            Color[] Means(Texture2D shot, bool left) => cams.Select(c => MeanColor(shot, c.Camera.rect, left ? 0.05f : 0.55f, left ? 0.45f : 0.95f, 0.05f, 0.5f)).ToArray();
            Texture2D s0 = null;
            yield return Frames(20);
            yield return Capture(t => s0 = t);
            var baseL = Means(s0, true); var baseR = Means(s0, false);
            UnityEngine.Object.Destroy(s0);
            foreach (bool viewport in new[] { false, true })
                foreach (var target in cams)
                {
                    _opViewport = viewport;
                    Texture2D b = null, a = null;
                    yield return ComposeRead(ComposeOp.Add, target.LocalPlayerId, (x, y) => { b = x; a = y; });
                    string tag = $"camera {target.LocalPlayerId}, {(viewport ? "viewport set to its pixel rect" : "no viewport set")}";
                    if (b == null) { Check($"T1 split ({tag}): the command buffer runs", false); continue; }
                    Info($"T1 split ({tag}): copy {_copyAfter.width}x{_copyAfter.height}, RT3 left +{Rgb(Region(a, 0.05f, 0.45f)) - Rgb(Region(b, 0.05f, 0.45f)):0.000}, right +{Rgb(Region(a, 0.55f, 0.95f)) - Rgb(Region(b, 0.55f, 0.95f)):0.000}");
                    DumpPng(a, $"t1-split-p{target.LocalPlayerId + 1}-{(viewport ? "viewport" : "noviewport")}");
                    UnityEngine.Object.Destroy(b); UnityEngine.Object.Destroy(a);
                    yield return Shot($"light-t1-split-add-p{target.LocalPlayerId + 1}-{(viewport ? "viewport" : "noviewport")}");
                    Texture2D s = null;
                    yield return Capture(t => s = t);
                    var nowL = Means(s, true); var nowR = Means(s, false);
                    UnityEngine.Object.Destroy(s);
                    var where = new List<string>();
                    bool right = true;
                    for (int i = 0; i < cams.Count; i++)
                    {
                        float dl = Rgb(nowL[i]) - Rgb(baseL[i]), dr = Rgb(nowR[i]) - Rgb(baseR[i]);
                        where.Add($"camera {cams[i].LocalPlayerId}: left {dl:+0.000;-0.000}, right {dr:+0.000;-0.000}");
                        bool mine = cams[i] == target;
                        right &= mine ? dl > 0.05f && Mathf.Abs(dr) < 0.03f : Mathf.Abs(dl) < 0.03f && Mathf.Abs(dr) < 0.03f;
                    }
                    if (viewport) Info($"T1 split ({tag}): {(right ? "lands on that camera's left half" : "misses")}: {string.Join("; ", where)} (each camera's target is its own size from 0,0, so a viewport at its pixel rect is wrong for the second view)");
                    else Check($"T1 split ({tag}): the add lands on the left half of that camera's view only", right, string.Join("; ", where));
                }
            _op = ComposeOp.None; _opViewport = false;
            yield return Frames(30);
        }

        // ================================================================== T5

        private IEnumerator ReflectionCube(Spot s)
        {
            yield return TakeBaseline("village, for T5");
            Info($"T5: reflections now: mode {RenderSettings.defaultReflectionMode}, intensity {RenderSettings.reflectionIntensity}, custom {RenderSettings.customReflectionTexture}, bounces {RenderSettings.reflectionBounces}");
            _cube = new RenderTexture(64, 64, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear) { dimension = TextureDimension.Cube, name = "GO selftest cube", hideFlags = HideFlags.HideAndDontSave };
            _cube.Create();
            for (int f = 0; f < 6; f++) { Graphics.SetRenderTarget(_cube, 0, (CubemapFace)f); GL.Clear(false, true, Magenta); }
            Graphics.SetRenderTarget(null);
            string refused = null;
            var was = RenderSettings.customReflectionTexture;
            try { RenderSettings.customReflectionTexture = _cube; } catch (Exception e) { refused = e.GetType().Name + ": " + e.Message; }
            bool took = refused == null && RenderSettings.customReflectionTexture == _cube;
            try { RenderSettings.customReflectionTexture = was; } catch { }
            Check("T5: customReflectionTexture takes a cube render texture", took, refused ?? $"reads back {RenderSettings.customReflectionTexture}");
            _cubeIsRt = took;
            if (!took)
            {
                _cubeTex = new Cubemap(16, TextureFormat.RGBAHalf, false) { hideFlags = HideFlags.HideAndDontSave };
                for (int f = 0; f < 6; f++) _cubeTex.SetPixels(Enumerable.Repeat(Magenta, 256).ToArray(), (CubemapFace)f);
                _cubeTex.Apply(false);
                Info("T5: using a magenta Cubemap instead, for the occlusion check");
            }
            Color baseC = default, on = default, half = default;
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.05f, 0.95f, 0.05f, 0.5f, c => baseC = c);
            _cubeOn = true; _cubeTarget = -1; _cubeIntensity = 1f;
            yield return Frames(20);
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.05f, 0.95f, 0.05f, 0.5f, c => on = c);
            yield return Shot($"light-t5-cube-magenta-{(_cubeIsRt ? "rt" : "cubemap")}");
            _cubeIntensity = 0.3f;
            yield return Frames(20);
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.05f, 0.95f, 0.05f, 0.5f, c => half = c);
            Info($"T5: ground {C(baseC)}; magenta cube at intensity 1 {C(on)}, at 0.3 {C(half)}");
            Check($"T5: the deferred reflections use the custom {(_cubeIsRt ? "cube render texture" : "Cubemap")}, set per camera in the hook", Magenta01(on) - Magenta01(baseC) > 0.01f,
                $"magenta {Magenta01(baseC):0.000} -> {Magenta01(on):0.000}");
            Check("T5: reflectionIntensity set in the hook scales it", Magenta01(on) - Magenta01(half) > 0.005f, $"magenta at 1 {Magenta01(on):0.000}, at 0.3 {Magenta01(half):0.000}");
            _cubeOn = false; _cubeIntensity = 1f;
            yield return BackToBaseline("T5");
        }

        private IEnumerator ReflectionSplit()
        {
            var cams = ModCameras.All.Where(c => c.Camera && c.Camera.isActiveAndEnabled).OrderBy(c => c.LocalPlayerId).ToList();
            if (cams.Count < 2) yield break;
            Texture2D s = null;
            yield return Frames(20);
            yield return Capture(t => s = t);
            var b = cams.Select(c => MeanColor(s, c.Camera.rect, 0.05f, 0.95f, 0.05f, 0.5f)).ToArray();
            UnityEngine.Object.Destroy(s);
            _cubeOn = true; _cubeTarget = cams[0].LocalPlayerId; _cubeIntensity = 1f;
            yield return Frames(20);
            yield return Capture(t => s = t);
            var n = cams.Select(c => MeanColor(s, c.Camera.rect, 0.05f, 0.95f, 0.05f, 0.5f)).ToArray();
            UnityEngine.Object.Destroy(s);
            yield return Shot("light-t5-split-cube-p1");
            _cubeOn = false; _cubeTarget = -1;
            float m0 = Magenta01(n[0]) - Magenta01(b[0]), m1 = Magenta01(n[1]) - Magenta01(b[1]);
            Check("T5 split: the custom reflection set for one camera shows on that camera only", m0 > 0.01f && Mathf.Abs(m1) < 0.005f, $"magenta change: camera {cams[0].LocalPlayerId} {m0:+0.000;-0.000}, camera {cams[1].LocalPlayerId} {m1:+0.000;-0.000}");
            yield return Frames(20);
        }

        // ================================================================== T2

        private IEnumerator AmbientProbe(Spot s)
        {
            yield return TakeBaseline("village, for T2");
            Info($"T2: the game's ambient: mode {RenderSettings.ambientMode}, sky {C(RenderSettings.ambientSkyColor)}, probe L0 r {RenderSettings.ambientProbe[0, 0]:0.###}");
            float Drop(Color a, Color b) => ((a.g - b.g) + (a.b - b.b)) / 2f;   // a red ambient lowers green and blue
            Color baseC = default, flat = default, custom = default, up = default, upBase = default;
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.05f, 0.95f, 0.05f, 0.5f, c => baseC = c);
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.05f, 0.95f, 0.05f, 0.3f, c => upBase = c);
            _probeTarget = -1;
            _probeMode = 1; yield return Frames(15);
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.05f, 0.95f, 0.05f, 0.5f, c => flat = c);
            yield return Shot("light-t2-probe-red-flat-mode");
            _probeMode = 2; yield return Frames(15);
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.05f, 0.95f, 0.05f, 0.5f, c => custom = c);
            yield return Shot("light-t2-probe-red-custom-mode");
            _probeMode = 3; yield return Frames(15);
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.05f, 0.95f, 0.05f, 0.3f, c => up = c);
            yield return Shot("light-t2-probe-up-red-down-blue");
            _probeMode = 0; yield return Frames(15);
            Info($"T2: ground {C(baseC)}; red probe, Flat mode {C(flat)}; red probe, Custom mode {C(custom)}; up red / down blue (L0+L1), the ground {C(upBase)} -> {C(up)}");
            Info($"T2: a written ambientProbe with the ambient mode left at the game's Flat: drop {Drop(baseC, flat):0.000} ({(Drop(baseC, flat) > 0.03f ? "holds" : "doesn't hold: Unity rebuilds the probe from the flat colour, so the mode must be Custom")})");
            Check("T2: a written ambientProbe holds with the ambient mode set to Custom", Drop(baseC, custom) > 0.03f, $"drop {Drop(baseC, custom):0.000}");
            Check("T2: an L0+L1 probe lights by direction (the ground, facing up, goes red, not blue)", up.r - upBase.r > 0.02f && up.r - up.b > upBase.r - upBase.b + 0.02f,
                $"ground {C(upBase)} -> {C(up)}");
            yield return BackToBaseline("T2");

            // Forward objects: the sea's water (WobblyWater, ForwardBase) under the written probe.
            yield return ProbeWater();
            yield return MoveTo(s.Stand);
            yield return Pin(s.Eye, s.Look);
            yield return Frames(20);
        }

        private IEnumerator AmbientProbeSplit()
        {
            var cams = ModCameras.All.Where(c => c.Camera && c.Camera.isActiveAndEnabled).OrderBy(c => c.LocalPlayerId).ToList();
            if (cams.Count < 2) yield break;
            Texture2D s = null;
            yield return Frames(20);
            yield return Capture(t => s = t);
            var b = cams.Select(c => MeanColor(s, c.Camera.rect, 0.05f, 0.95f, 0.05f, 0.5f)).ToArray();
            UnityEngine.Object.Destroy(s);
            _probeMode = 2; _probeTarget = cams[0].LocalPlayerId;
            yield return Frames(15);
            yield return Capture(t => s = t);
            var n = cams.Select(c => MeanColor(s, c.Camera.rect, 0.05f, 0.95f, 0.05f, 0.5f)).ToArray();
            UnityEngine.Object.Destroy(s);
            yield return Shot("light-t2-split-probe-p1");
            _probeMode = 0; _probeTarget = -1;
            float Drop(Color a, Color c2) => ((a.g - c2.g) + (a.b - c2.b)) / 2f;
            Check("T2 split: the probe written for one camera shows on that camera only, the other keeps the game's ambient",
                Drop(b[0], n[0]) > 0.03f && Mathf.Abs(Drop(b[1], n[1])) < 0.01f, $"drop camera {cams[0].LocalPlayerId} {Drop(b[0], n[0]):0.000}, camera {cams[1].LocalPlayerId} {Drop(b[1], n[1]):0.000}");
            yield return Frames(20);
        }

        // ================================================================== T4

        private IEnumerator Cookies(Spot village)
        {
            var sun = ModTime.Sun;
            if (!sun) { Check("T4: the sun light exists", false); yield break; }
            EnsureCookie();
            var moon = ModTime.Moon;
            Texture sunCookie0 = sun.cookie; float sunSize0 = sun.cookieSize; var sunShadows0 = sun.shadows; int sunMask0 = sun.cullingMask;
            Texture moonCookie0 = moon ? moon.cookie : null; float moonSize0 = moon ? moon.cookieSize : 0f;
            _restore.Add(() =>
            {
                if (sun) { sun.cookie = sunCookie0; sun.cookieSize = sunSize0; sun.shadows = sunShadows0; sun.cullingMask = sunMask0; }
                if (moon) { moon.cookie = moonCookie0; moon.cookieSize = moonSize0; }
            });
            Info($"T4: the sun before: cookie {sunCookie0}, size {sunSize0}, shadows {sunShadows0}, culling mask {sunMask0}");

            // Deferred ground, inside the shadow distance.
            yield return TakeBaseline("village, for T4");
            float m0 = 0, sd0 = 0, m1 = 0, sd1 = 0, m2 = 0, sd2 = 0;
            yield return FrameSpread(0.05f, 0.95f, 0.05f, 0.45f, (m, sd) => { m0 = m; sd0 = sd; });
            sun.cookie = _cookie; sun.cookieSize = 24f;
            yield return Frames(20);
            yield return FrameSpread(0.05f, 0.95f, 0.05f, 0.45f, (m, sd) => { m1 = m; sd1 = sd; });
            yield return Shot("light-t4-sun-cookie");
            sun.shadows = LightShadows.None;
            yield return Frames(20);
            yield return FrameSpread(0.05f, 0.95f, 0.05f, 0.45f, (m, sd) => { m2 = m; sd2 = sd; });
            yield return Shot("light-t4-sun-cookie-no-shadows");
            sun.shadows = sunShadows0;
            Info($"T4: the ground, luminance mean/spread: no cookie {m0:0.000}/{sd0:0.000}, cookie {m1:0.000}/{sd1:0.000}, cookie with shadows off {m2:0.000}/{sd2:0.000}");
            Check("T4: a render texture as the sun's cookie darkens or patterns the deferred ground", m1 < m0 - 0.02f || sd1 > sd0 * 1.3f, $"mean {m0:0.000} -> {m1:0.000}, spread {sd0:0.000} -> {sd1:0.000}");
            Check("T4: the cookie applies with the sun's shadows off", m2 < m0 - 0.02f || sd2 > sd0 * 1.3f, $"mean {m0:0.000} -> {m2:0.000}, spread {sd0:0.000} -> {sd2:0.000}");
            yield return Guard("T4 cookie cost", CookieTiming(sun));

            // Past the shadow distance: the city's far hills.
            var city = IslandSpots[2];
            sun.cookie = sunCookie0;
            yield return MoveTo(city.Stand);
            yield return Pin(city.Eye, city.Look);
            yield return Frames(30);
            float fm0 = 0, fsd0 = 0, fm1 = 0, fsd1 = 0;
            yield return FrameSpread(0.3f, 0.7f, 0.5f, 0.6f, (m, sd) => { fm0 = m; fsd0 = sd; });
            sun.cookie = _cookie;
            yield return Frames(20);
            yield return FrameSpread(0.3f, 0.7f, 0.5f, 0.6f, (m, sd) => { fm1 = m; fsd1 = sd; });
            yield return Shot("light-t4-sun-cookie-far");
            sun.cookie = sunCookie0;
            Info($"T4: far ground (shadow distance {QualitySettings.shadowDistance}): mean/spread {fm0:0.000}/{fsd0:0.000} -> {fm1:0.000}/{fsd1:0.000}");
            Check("T4: the cookie applies past the shadow distance (far ground darker or patterned)", fm1 < fm0 - 0.01f || fsd1 > fsd0 * 1.3f, $"mean {fm0:0.000} -> {fm1:0.000}, spread {fsd0:0.000} -> {fsd1:0.000}");

            // Forward water: does it keep its sun under a cookied sun?
            yield return CookieWater();

            // The moon at night.
            if (moon && ModTime.HasCycle)
            {
                yield return MoveTo(village.Stand);
                yield return SetTimeAndWait(250f);
                yield return Pin(village.Eye, village.Look);
                yield return Frames(30);
                float nm0 = 0, nsd0 = 0, nm1 = 0, nsd1 = 0;
                yield return FrameSpread(0.05f, 0.95f, 0.05f, 0.45f, (m, sd) => { nm0 = m; nsd0 = sd; });
                moon.cookie = _cookie; moon.cookieSize = 24f;
                yield return Frames(20);
                yield return FrameSpread(0.05f, 0.95f, 0.05f, 0.45f, (m, sd) => { nm1 = m; nsd1 = sd; });
                yield return Shot("light-t4-moon-cookie");
                moon.cookie = moonCookie0; moon.cookieSize = moonSize0;
                Info($"T4: the moon {LightInfo(moon)}: ground mean/spread {nm0:0.000}/{nsd0:0.000} -> {nm1:0.000}/{nsd1:0.000}");
                Check("T4: a render texture as the moon's cookie patterns the ground", nsd1 > nsd0 * 1.2f || nm1 < nm0 - 0.005f, $"spread {nsd0:0.000} -> {nsd1:0.000}, mean {nm0:0.000} -> {nm1:0.000}");
                yield return SetTimeAndWait(90f);
            }
            yield return MoveTo(village.Stand);
            yield return Pin(village.Eye, village.Look);
            yield return BackToBaseline("T4");
        }

        private static float Rgb4(Color c) => (c.r + c.g + c.b) / 3f;

        private IEnumerator CookieTiming(Light sun)
        {
            var cookie = sun.cookie;
            sun.cookie = null;
            yield return LightTiming("1 camera, sun without a cookie");
            sun.cookie = _cookie;
            yield return LightTiming("1 camera, sun with a render-texture cookie");
            sun.cookie = null;
        }

        // ================================================================== T6

        private IEnumerator WeatherOverrides()
        {
            if (!UnitySingleton<WeatherSystem>.InstanceExists) { Info("T6: no weather system"); yield break; }
            var ws = UnitySingleton<WeatherSystem>.Instance;
            var city = IslandSpots[2];
            yield return ClearWeather();
            yield return MoveTo(city.Stand);
            yield return Pin(city.Eye, city.Look);
            yield return Frames(30);
            Info($"T6: fog mode {RenderSettings.fogMode}, start {RenderSettings.fogStartDistance}, end {RenderSettings.fogEndDistance}, colour {C(RenderSettings.fogColor)}, far clip {ModCameras.All.FirstOrDefault()?.Camera.farClipPlane}");

            // Fog end, per camera, after the game's writes.
            Color far0 = default, far1 = default, far2 = default;
            var fog = RenderSettings.fogColor;
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.3f, 0.7f, 0.45f, 0.6f, c => far0 = c);
            _fogEnd = 90f;
            yield return Frames(20);
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.3f, 0.7f, 0.45f, 0.6f, c => far1 = c);
            yield return Shot("light-t6-fog-end-90");
            _fogEnd = -1f;
            Info($"T6: far ground {C(far0)} -> {C(far1)} with the fog ending at 90 m (fog colour {C(fog)})");
            Check("T6: a fog end written per camera holds (the far ground goes to the fog colour)", Dist(far1, fog) < Dist(far0, fog) * 0.7f, $"distance to the fog colour {Dist(far0, fog):0.000} -> {Dist(far1, fog):0.000}");
            _farClip = 120f;
            yield return Frames(20);
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.3f, 0.7f, 0.45f, 0.6f, c => far2 = c);
            yield return Shot("light-t6-far-clip-120");
            _farClip = -1f;
            Check("T6: a far clip written per camera holds (the far ground is cut)", Dist(far2, far0) > 0.03f, $"far ground {C(far0)} -> {C(far2)}");
            yield return Frames(20);

            // The storm sound parameter, set by the mod and read back.
            try
            {
                var sys = FMODUnity.RuntimeManager.StudioSystem;
                string p = ws.isStormParameter;
                sys.getParameterByName(p, out float s0);
                var r = sys.setParameterByName(p, 0.5f);
                Info($"T6: FMOD '{p}' was {s0}, set to 0.5: {r}");
                _restore.Add(() => { try { FMODUnity.RuntimeManager.StudioSystem.setParameterByName(p, s0); } catch { } });
            }
            catch (Exception e) { Check("T6: the FMOD storm parameter can be set", false, e.Message); }
            yield return Wait(2f);
            try
            {
                var sys = FMODUnity.RuntimeManager.StudioSystem;
                sys.getParameterByName(ws.isStormParameter, out float s1, out float s1final);
                Check("T6: the FMOD storm parameter holds a value set by the mod", Mathf.Abs(s1 - 0.5f) < 0.01f, $"reads {s1} (final {s1final})");
                sys.setParameterByName(ws.isStormParameter, Convert.ToSingle(ws.bIsStorm));
            }
            catch (Exception e) { Check("T6: the FMOD storm parameter reads back", false, e.Message); }

            // Rain: ease the per-camera particles' emission while the game plays and stops them.
            var all = ws.GetAllWeatherData() ?? new WeatherData[0];
            int rain = Array.FindIndex(all, w => w?.data != null && w.data.rainState != WeatherIntensity.None && !w.data.bIsStorm);
            if (rain < 0) { Info("T6: no rain weather in the list"); yield break; }
            ws.ServerSetWeatherByIndex(rain, true);
            yield return Wait(14f);
            Info($"T6: weather now {WeatherInfo()}");
            var fx = UnityEngine.Object.FindObjectsOfType<GameplayCameraFX>().FirstOrDefault(f => f && f.gameplayCamera && ModCameras.All.Any(c => c.LocalPlayerId == 0 && c.Camera == f.gameplayCamera.GetCamera()))
                     ?? UnityEngine.Object.FindObjectOfType<GameplayCameraFX>();
            var ps = fx ? fx.currentFX : null;
            if (!ps) { Check("T6: the camera's rain particles are found", false, fx ? "no current effect" : "no GameplayCameraFX"); yield break; }
            var systems = ps.GetComponentsInChildren<ParticleSystem>(true);
            var rates0 = systems.Select(x => x.emission.rateOverTimeMultiplier).ToArray();
            _restore.Add(() => { for (int i = 0; i < systems.Length; i++) if (systems[i]) { var e = systems[i].emission; e.rateOverTimeMultiplier = rates0[i]; } });
            int n0 = systems.Sum(x => x.particleCount);
            Info($"T6: rain '{ps.name}' playing {ps.isPlaying}, emitting {ps.isEmitting}, {systems.Length} systems, rates {string.Join("/", rates0.Select(x => x.ToString("0.#")))}, {n0} particles");
            yield return Shot("light-t6-rain");
            for (int i = 0; i < systems.Length; i++) { var e = systems[i].emission; e.rateOverTimeMultiplier = rates0[i] * 0.3f; }
            yield return Wait(4f);
            int n1 = systems.Sum(x => x.particleCount);
            bool held = systems.Select((x, i) => Mathf.Abs(x.emission.rateOverTimeMultiplier - rates0[i] * 0.3f) < 0.01f).All(b => b);
            yield return Shot("light-t6-rain-eased-30pc");
            Check("T6: the rain's emission eased by the mod holds", held, $"rates now {string.Join("/", systems.Select(x => x.emission.rateOverTimeMultiplier.ToString("0.#")))}; {n0} -> {n1} particles after 4 s (thinning: light-a2)");
            int clear = Array.FindIndex(all, w => w?.data != null && w.data.fogEndDistance > 500f && w.data.rainState == WeatherIntensity.None);
            if (clear >= 0)
            {
                ws.ServerSetWeatherByIndex(clear, true);
                yield return Wait(14f);
                Check("T6: the game still stops the eased rain", !ps.isEmitting, $"playing {ps.isPlaying}, emitting {ps.isEmitting}");
                ws.ServerSetWeatherByIndex(rain, true);
                yield return Wait(14f);
                var ps2 = fx.currentFX;
                Check("T6: the game still starts the rain again", ps2 && ps2.isEmitting, $"{(ps2 ? ps2.name : "none")} emitting {(ps2 ? ps2.isEmitting : false)}, rate {(ps2 ? ps2.emission.rateOverTimeMultiplier : 0f):0.#}");
            }
            try
            {
                var ev = fx.rainEventInstance;
                if (ev.isValid())
                {
                    ev.getVolume(out float v0);
                    ev.setVolume(0.5f);
                    ev.getVolume(out float v1);
                    Info($"T6: the camera's rain sound volume {v0} -> {v1}");
                    Check("T6: the rain sound's volume can be eased by the mod", Mathf.Abs(v1 - 0.5f) < 0.01f);
                    ev.setVolume(v0);
                }
                else Info("T6: the camera has no rain sound instance");
            }
            catch (Exception e) { Info($"T6: the rain sound: {e.Message}"); }
            for (int i = 0; i < systems.Length; i++) if (systems[i]) { var e = systems[i].emission; e.rateOverTimeMultiplier = rates0[i]; }
            yield return ClearWeather();
            yield return Wait(12f);
        }

        // ================================================================== T3 (last)

        private IEnumerator ShaderSlot(Spot s)
        {
            var mode0 = GraphicsSettings.GetShaderMode(BuiltinShaderType.DeferredShading);
            var custom0 = GraphicsSettings.GetCustomShader(BuiltinShaderType.DeferredShading);
            var rmode0 = GraphicsSettings.GetShaderMode(BuiltinShaderType.DeferredReflections);
            var rcustom0 = GraphicsSettings.GetCustomShader(BuiltinShaderType.DeferredReflections);
            Info($"T3: deferred shading {mode0} (custom '{(custom0 ? custom0.name : "none")}'), deferred reflections {rmode0} (custom '{(rcustom0 ? rcustom0.name : "none")}')");
            _restore.Add(() =>
            {
                GraphicsSettings.SetCustomShader(BuiltinShaderType.DeferredShading, custom0); GraphicsSettings.SetShaderMode(BuiltinShaderType.DeferredShading, mode0);
                GraphicsSettings.SetCustomShader(BuiltinShaderType.DeferredReflections, rcustom0); GraphicsSettings.SetShaderMode(BuiltinShaderType.DeferredReflections, rmode0);
            });
            yield return TakeBaseline("village, for T3");
            Color g0 = default, sky0 = default;
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.05f, 0.95f, 0.05f, 0.45f, c => g0 = c);
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.05f, 0.95f, 0.88f, 0.98f, c => sky0 = c);

            // SetShaderMode alone: the deferred reflections off and on, seen through the magenta cube.
            _cubeOn = true; _cubeTarget = -1; _cubeIntensity = 1f;
            yield return Frames(20);
            Color r0 = default, r1 = default;
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.05f, 0.95f, 0.05f, 0.5f, c => r0 = c);
            GraphicsSettings.SetShaderMode(BuiltinShaderType.DeferredReflections, BuiltinShaderMode.Disabled);
            yield return Frames(15);
            yield return FrameRegion(new Rect(0, 0, 1, 1), 0.05f, 0.95f, 0.05f, 0.5f, c => r1 = c);
            yield return Shot("light-t3-deferred-reflections-disabled");
            GraphicsSettings.SetShaderMode(BuiltinShaderType.DeferredReflections, rmode0);
            _cubeOn = false;
            Info($"T3: with the magenta cube, deferred reflections {rmode0} {C(r0)} -> Disabled {C(r1)}");
            Check("T3: SetShaderMode(DeferredReflections, Disabled) takes effect at runtime (the cube's tint goes)", Magenta01(r0) - Magenta01(r1) > 0.01f, $"magenta {Magenta01(r0):0.000} -> {Magenta01(r1):0.000}");
            yield return BackToBaseline("T3 reflections, put back");

            foreach (var swap in new[] { _reflShader, _blitShader })
            {
                if (!swap) continue;
                GraphicsSettings.SetCustomShader(BuiltinShaderType.DeferredShading, swap);
                GraphicsSettings.SetShaderMode(BuiltinShaderType.DeferredShading, BuiltinShaderMode.UseCustom);
                yield return Frames(15);
                Color g1 = default, sky1 = default;
                yield return FrameRegion(new Rect(0, 0, 1, 1), 0.05f, 0.95f, 0.05f, 0.45f, c => g1 = c);
                yield return FrameRegion(new Rect(0, 0, 1, 1), 0.05f, 0.95f, 0.88f, 0.98f, c => sky1 = c);
                yield return Shot($"light-t3-deferred-shading-{swap.name.Replace('/', '-')}");
                GraphicsSettings.SetCustomShader(BuiltinShaderType.DeferredShading, custom0);
                GraphicsSettings.SetShaderMode(BuiltinShaderType.DeferredShading, mode0);
                Info($"T3: deferred shading as '{swap.name}': ground {C(g0)} -> {C(g1)}, sky {C(sky0)} -> {C(sky1)}");
                if (swap == _blitShader) Info($"T3: deferred shading as BlitCopy changes the ground by {Dist(g1, g0):0.000} (Unity may refuse a shader without the lighting pass layout; the reflections-shader swap is the witness)");
                else Check($"T3: SetCustomShader(DeferredShading, {swap.name}) takes effect at runtime (the lit ground changes)", Dist(g1, g0) > 0.05f, $"ground off by {Dist(g1, g0):0.000}, sky by {Dist(sky1, sky0):0.000}");
                yield return BackToBaseline($"T3 ({swap.name}), put back");
            }
        }

        // ================================================================== T7

        private IEnumerator LightTiming(string label)
        {
            ResolutionOk(label);
            int vs0 = QualitySettings.vSyncCount, fps0 = Application.targetFrameRate;
            QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1;
            try { yield return Timing($"light {label} {Screen.width}x{Screen.height}"); }
            finally { QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0; }
        }
    }
}
