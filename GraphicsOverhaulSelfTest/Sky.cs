// The sky test (D61 step 1): the mod's sky in the game.
//   1. A neutral screen: the game applies its Brightness setting twice (the gameplay camera's SimpleLUT and its copy on the
//      UI camera), so every picture was brighter than the colours drawn. The test sets brightness and contrast to 0 on every
//      camera, and the shader test's solid quad must then come out in its own colour. The as-is and UI-copy-only colours
//      are logged to confirm where the second application comes from.
//   2. The mod's copy of the game's sky shader (Sky Mode = Port) must match the game's sky, pixel for pixel, in the slot's
//      own weather, at noon and at night.
//   3. Pictures: the game's sky, then the overhaul's (Sky Mode = Overhaul), per view and time of day (dawn and dusk closely),
//      in the slot's own weather, and in every weather at noon and at sunset looking out to sea.
// The shader test bundle is embedded at build time (run.sh passes SHADER_BUNDLE); the mod carries its own (MOD_SHADERS).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;
using Lut = DigitalRuby.SimpleLUT.SimpleLUT;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private static readonly Color SolidColour = new Color(0.2f, 0.9f, 0.4f);
        private const string ModSkyShader = "GraphicsOverhaul/Sky";

        private Shader _solidShader;
        private Material _gameSky;
        private ConfigEntryBase _skyMode;
        private readonly Dictionary<Lut, Vector2> _lutWas = new Dictionary<Lut, Vector2>();
        private Color? _fogSeen;   // player 1's fog colour while its camera renders, after the mod's hook
        private bool _fogProbe;

        // Views with a lot of sky: the village, the sea off Paradise (the sea line), one looking up over the village, then the
        // jungle and the snow mountain.
        private static Spot[] SkySpots => new[]   // a property: IslandSpots lives in another file, and static initialisers across partial files have no set order
        {
            IslandSpots[0],
            new Spot("sea", new Vector3(528, 17, -1075), new Vector3(528, 32, -1075), new Vector3(545, 30, -1300)),
            new Spot("sky-up", new Vector3(293, 31, 10), new Vector3(293, 61, 10), new Vector3(193, 121, -70)),
            IslandSpots[3],
            IslandSpots[4],
        };
        private const int CloseTimesViews = 3;   // the first three get SkyTimes, the rest the rig's four DayTimes

        // On the island the time of day is the sun's height: 2 is 2 degrees up, 90 overhead, 178 is 2 up in the evening,
        // 182 is 2 down. Dawn and dusk closely (the arch peaks with the sun 2 degrees down), noon, afternoon, night.
        private static readonly float[] SkyTimes = { 2f, 6f, 15f, 90f, 165f, 174f, 178f, 182f, 186f, 250f };

        private IEnumerator SkyTest()
        {
            ForceHdr();
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _gameSky = RenderSettings.skybox;
            Info($"sky: the game's sky material '{(_gameSky ? _gameSky.name : "none")}' shader '{(_gameSky ? _gameSky.shader.name : "-")}', " +
                 $"fog {C(RenderSettings.fogColor)} end {RenderSettings.fogEndDistance:0}, sun {LightInfo(ModTime.Sun)}, moon {LightInfo(ModTime.Moon)}");

            _skyMode = SkyModeEntry();
            Check("sky: the mod is loaded and has its Sky Mode setting", _skyMode != null);
            if (_skyMode == null) yield break;
            string modeWas = _skyMode.GetSerializedValue();
            _restore.Add(() => _skyMode.SetSerializedValue(modeWas));
            Info($"sky: Sky Mode was {modeWas}; the sky shader now '{(RenderSettings.skybox ? RenderSettings.skybox.shader.name : "-")}'");
            LoadTestShaders();
            if (!_fogProbe)
            {
                _fogProbe = true;
                // Order 1 runs after the mod's own hook (order 0), so this sees the fog colour the camera renders with.
                _undo.Add(ModCameras.OnBeforeRender(this, "sky fog probe", c => { if (c.LocalPlayerId == 0) _fogSeen = RenderSettings.fogColor; }, 1));
            }

            var up = SkySpots[3];
            yield return MoveTo(up.Stand);
            yield return Pin(up.Eye, up.Look);
            yield return Wait(2f);
            if (_solidShader) yield return Guard("screen: neutral brightness", NeutralScreen(), 90f);
            else NeutralLuts();

            // The slot's own weather (1.2's is often rain or fog): the port check and both skies, before the weather is cleared.
            yield return Guard("sky: port, own weather", PortMatches("own weather", 0.03f), 60f);
            yield return Guard("sky: own weather", SkyPairs(SkySpots[0], new[] { ModTime.HasCycle ? ModTime.TimeOfDay : 90f }, "-own-weather"), 120f);
            yield return ClearWeather();
            yield return MoveTo(up.Stand);
            yield return Pin(up.Eye, up.Look);
            if (ModTime.HasCycle) yield return SetTimeAndWait(90f);
            yield return Guard("sky: port, noon", PortMatches("noon", 0.01f), 60f);
            if (ModTime.HasCycle) yield return SetTimeAndWait(250f);
            yield return Guard("sky: port, night", PortMatches("night", 0.01f), 60f);

            for (int k = 0; k < SkySpots.Length; k++)
            {
                var s = SkySpots[k];
                var times = k < CloseTimesViews ? SkyTimes : DayTimes;
                yield return Guard($"sky {s.Name}", SkyPairs(s, times, ""), 30f * times.Length + 30f);
            }
            yield return Guard("sky: every weather", WeatherSweep(SkySpots[1], new[] { 90f, 178f }), 600f);
            Unpin();
            yield return SetMode("Game");
            Check("sky: Sky Mode Game gives the game its own shader back", RenderSettings.skybox == _gameSky && _gameSky && _gameSky.shader.name != ModSkyShader,
                  RenderSettings.skybox ? $"{RenderSettings.skybox.name} / {RenderSettings.skybox.shader.name}" : "none");
        }

        /// <summary>The mod's haze colour (SkyFeature.Haze), through reflection: the self-test doesn't reference the mod.</summary>
        private static Color? ModHaze()
        {
            if (!Chainloader.PluginInfos.TryGetValue("cwan.graphicsoverhaul", out var pi) || pi.Instance == null) return null;
            var sky = pi.Instance.GetType().GetField("_sky", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(pi.Instance);
            return sky?.GetType().GetProperty("Haze")?.GetValue(sky) as Color?;
        }

        private static ConfigEntryBase SkyModeEntry()
        {
            if (!Chainloader.PluginInfos.TryGetValue("cwan.graphicsoverhaul", out var pi) || pi.Instance == null) return null;
            var def = new ConfigDefinition("Sky", "Mode");
            return pi.Instance.Config.ContainsKey(def) ? pi.Instance.Config[def] : null;
        }

        private IEnumerator SetMode(string mode)
        {
            _skyMode.SetSerializedValue(mode);
            yield return Frames(4);
        }

        /// <summary>Brightness and contrast 0 on every SimpleLUT (the gameplay cameras and the UI cameras' copies). Called
        /// again before pictures: the game re-applies its settings when they change, and adds a copy to a new UI camera.</summary>
        private void NeutralLuts(bool uiOnly = false)
        {
            foreach (var l in UnityEngine.Object.FindObjectsOfType<Lut>(true))
            {
                if (uiOnly && l.GetComponent<GameplayCameraSimpleLUT>()) continue;
                if (!_lutWas.ContainsKey(l))
                {
                    if (_lutWas.Count == 0) _restore.Add(RestoreLuts);
                    _lutWas[l] = new Vector2(l.Brightness, l.Contrast);
                }
                l.Brightness = 0f;
                l.Contrast = 0f;
            }
        }

        private void RestoreLuts()
        {
            foreach (var kv in _lutWas)
                if (kv.Key) { kv.Key.Brightness = kv.Value.x; kv.Key.Contrast = kv.Value.y; }
            _lutWas.Clear();
        }

        private void LoadTestShaders()
        {
            using (var stream = typeof(SelfTest).Assembly.GetManifestResourceStream("go-shadertest"))
            {
                if (stream == null) { Skip("screen: neutral brightness", "no shader test bundle embedded (run.sh: SHADER_BUNDLE)"); return; }
                var bytes = new byte[stream.Length];
                int read = 0;
                while (read < bytes.Length) { int n = stream.Read(bytes, read, bytes.Length - read); if (n <= 0) break; read += n; }
                var bundle = AssetBundle.LoadFromMemory(bytes);
                if (!bundle) { Check("screen: the shader test bundle loads", false); return; }
                _restore.Insert(0, () => bundle.Unload(true));
                _solidShader = bundle.LoadAllAssets<Shader>().FirstOrDefault(s => s.name == "GraphicsOverhaul/Test/Solid");
            }
        }

        /// <summary>A quad in front of player 1's camera in the solid test colour: its colour on screen, as-is, with the UI
        /// camera's copy neutral, and with every copy neutral.</summary>
        private IEnumerator NeutralScreen()
        {
            var cam = ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            if (!cam) { Check("screen: player 1 has a camera", false); yield break; }
            var go = GameObject.CreatePrimitive(PrimitiveType.Quad);
            go.name = "GraphicsOverhaulSelfTest solid quad";
            UnityEngine.Object.Destroy(go.GetComponent<Collider>());
            var mat = new Material(_solidShader);
            mat.SetColor("_Color", SolidColour);
            var mr = go.GetComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
            go.transform.SetParent(cam.transform, false);
            go.transform.localPosition = new Vector3(0f, 0f, 1f);
            go.transform.localScale = Vector3.one * 1.2f;
            try
            {
                var luts = UnityEngine.Object.FindObjectsOfType<Lut>(true);
                Info("screen: SimpleLUTs " + string.Join(", ", luts.Select(l => $"'{l.name}'{(l.GetComponent<GameplayCameraSimpleLUT>() ? " (gameplay)" : "")} " +
                                                                         $"brightness {l.Brightness:0.###} contrast {l.Contrast:0.###} enabled {l.enabled}")));
                var got = new Color[3];
                for (int step = 0; step < 3; step++)
                {
                    if (step == 1) NeutralLuts(uiOnly: true);
                    if (step == 2) NeutralLuts();
                    yield return Frames(5);
                    Texture2D shot = null;
                    yield return Capture(t => shot = t);
                    got[step] = MeanColor(shot, cam.rect, 0.45f, 0.55f, 0.45f, 0.55f);
                    UnityEngine.Object.Destroy(shot);
                }
                yield return Shot("screen-solid-quad");
                string F(Color c) => $"{C(c)} = x{c.r / SolidColour.r:0.000} (red), x{c.b / SolidColour.b:0.000} (blue)";
                Info($"screen: the quad as-is {F(got[0])}; UI camera copy neutral {F(got[1])}; all neutral {F(got[2])}");
                float off = Mathf.Max(Mathf.Abs(got[2].r - SolidColour.r), Mathf.Abs(got[2].g - SolidColour.g), Mathf.Abs(got[2].b - SolidColour.b));
                Check("screen: with brightness and contrast at 0 on every camera, the quad shows its own colour", off < 0.02f,
                      $"{C(got[2])}, expected {C(SolidColour)}, off by {off:0.000}");
                float asIs = got[0].r / SolidColour.r, uiOff = got[1].r / SolidColour.r;
                if (asIs > 1.02f)
                    Info($"screen: brightness as saved gives x{asIs:0.000}; with only the UI camera's copy neutral x{uiOff:0.000} " +
                         $"(the square root of x{asIs:0.000} is x{Mathf.Sqrt(asIs):0.000}: {(Mathf.Abs(uiOff - Mathf.Sqrt(asIs)) < 0.03f ? "the UI camera's copy applies it a second time" : "not a clean second application")})");
            }
            finally { UnityEngine.Object.Destroy(go); UnityEngine.Object.Destroy(mat); }
        }

        /// <summary>The game's sky against the mod's port of it, on player 1's view. Cloud drift is stopped for the pair.</summary>
        private IEnumerator PortMatches(string label, float maxMean)
        {
            var cam = ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            var sky = RenderSettings.skybox;
            if (!cam || !sky || !sky.HasProperty("_RotationSpeed")) { Check($"sky: port check ({label}) has a camera and the game's sky", false); yield break; }
            float speed = sky.GetFloat("_RotationSpeed");
            sky.SetFloat("_RotationSpeed", 0f);
            Texture2D game = null, port = null;
            try
            {
                NeutralLuts();
                yield return SetMode("Game");
                yield return Capture(t => game = t);
                yield return Shot($"port-{label.Replace(' ', '-')}-a-game");
                yield return SetMode("Port");
                string shader = RenderSettings.skybox ? RenderSettings.skybox.shader.name : "none";
                yield return Capture(t => port = t);
                yield return Shot($"port-{label.Replace(' ', '-')}-b-port");
                var d = GridDiff(game, port, cam.rect, 0.4f, 1f);
                Check($"sky: the mod's copy of the game's sky shader draws the same sky ({label})", shader == ModSkyShader && d.mean < maxMean,
                      $"shader '{shader}'; difference over the upper 60% of the view: mean {d.mean:0.0000}, 95th percentile {d.p95:0.000}, max {d.max:0.000} (limit: mean {maxMean})");
            }
            finally
            {
                if (sky) sky.SetFloat("_RotationSpeed", speed);
                if (game) UnityEngine.Object.Destroy(game);
                if (port) UnityEngine.Object.Destroy(port);
            }
        }

        /// <summary>Per-pixel difference (largest channel) on a 48 by 48 grid over part of the viewport.</summary>
        private static (float mean, float p95, float max) GridDiff(Texture2D a, Texture2D b, Rect viewport, float y0, float y1)
        {
            if (!a || !b || a.width != b.width || a.height != b.height) return (1f, 1f, 1f);
            var diffs = new List<float>(48 * 48);
            for (int j = 0; j < 48; j++)
                for (int i = 0; i < 48; i++)
                {
                    float u = viewport.x + viewport.width * (i + 0.5f) / 48f;
                    float v = viewport.y + viewport.height * (y0 + (y1 - y0) * (j + 0.5f) / 48f);
                    int x = Mathf.Clamp((int)(u * a.width), 0, a.width - 1), y = Mathf.Clamp((int)(v * a.height), 0, a.height - 1);
                    Color p = a.GetPixel(x, y), q = b.GetPixel(x, y);
                    diffs.Add(Mathf.Max(Mathf.Abs(p.r - q.r), Mathf.Abs(p.g - q.g), Mathf.Abs(p.b - q.b)));
                }
            diffs.Sort();
            return (diffs.Average(), diffs[(int)(diffs.Count * 0.95f)], diffs[diffs.Count - 1]);
        }

        /// <summary>Each of the game's weathers in turn, fully faded in, at the given times: the game's sky, then the
        /// overhaul's. Ends on the first clear weather (the slot's own comes back in Restore).</summary>
        private IEnumerator WeatherSweep(Spot s, float[] times)
        {
            if (!UnitySingleton<WeatherSystem>.InstanceExists) { Info("weather sweep: no weather here"); yield break; }
            var ws = UnitySingleton<WeatherSystem>.Instance;
            var all = ws.GetAllWeatherData() ?? new WeatherData[0];
            for (int w = 0; w < all.Length; w++)
            {
                ws.ServerSetWeatherByIndex(w, true);
                yield return Wait(4f);   // the fog distance and the sun's shadow strength lerp in
                string name = new string(WeatherName(all[w]).ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray());
                Info($"weather sweep: {w} '{WeatherName(all[w])}': {WeatherInfo()}");
                yield return SkyPairs(s, times, $"-w{w}-{name}");
            }
            int clear = Array.FindIndex(all, x => x?.data != null && x.data.fogEndDistance > 500f);
            if (clear >= 0) { ws.ServerSetWeatherByIndex(clear, true); yield return Wait(4f); }
        }

        /// <summary>One view at the given times: the game's sky, then the overhaul's.</summary>
        private IEnumerator SkyPairs(Spot s, float[] times, string suffix)
        {
            yield return MoveTo(s.Stand);
            yield return Pin(s.Eye, s.Look);
            yield return Wait(2f);
            var cam = ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            foreach (var t in times)
            {
                if (ModTime.HasCycle) yield return SetTimeAndWait(t);
                NeutralLuts();
                string n = $"{s.Name}-t{t:000}{suffix}";
                yield return SetMode("Game");
                Texture2D game = null, over = null;
                yield return Capture(x => game = x);
                Color? fogGame = _fogSeen;
                yield return Shot($"{n}-a-game");
                yield return SetMode("Overhaul");
                yield return Frames(6);   // the lookup is redrawn and its haze read back
                yield return Capture(x => over = x);
                Color? fogOver = _fogSeen, haze = ModHaze();
                yield return Shot($"{n}-b-overhaul");
                var sky = RenderSettings.skybox;
                Vector3 fwd = sky && sky.HasProperty("_Tint") ? (Vector3)sky.GetMatrix("_LightTransformMatrix").GetColumn(2) : Vector3.zero;
                float sunElev = Mathf.Asin(Mathf.Clamp(-fwd.normalized.y, -1f, 1f)) * Mathf.Rad2Deg;
                if (cam && game && over)
                {
                    Color top0 = MeanColor(game, cam.rect, 0.3f, 0.7f, 0.9f, 0.97f), top1 = MeanColor(over, cam.rect, 0.3f, 0.7f, 0.9f, 0.97f);
                    string F(Color? c) => c.HasValue ? C(c.Value) : "none";
                    Info($"sky {n}: sun {sunElev:0.0} degrees up, fill {(sky ? sky.GetFloat("_FogFill") : -1f):0.00}, " +
                         $"exposure {(sky && sky.HasProperty("_GOExposure") ? sky.GetFloat("_GOExposure") : -1f):0.00}, saturation {(sky && sky.HasProperty("_GOSaturation") ? sky.GetFloat("_GOSaturation") : -1f):0.00}; " +
                         $"fog: game {F(fogGame)}, overhaul {F(fogOver)}, the mod's haze {F(haze)}; top of frame: game {C(top0)}, overhaul {C(top1)}");
                    if (s.Name == "sky-up" && Mathf.Approximately(t, 90f))
                    {
                        Check("sky: the mod reads its haze colour back from the lookup", haze.HasValue);
                        float d = haze.HasValue && fogOver.HasValue ? Mathf.Max(Mathf.Abs(haze.Value.r - fogOver.Value.r), Mathf.Abs(haze.Value.g - fogOver.Value.g), Mathf.Abs(haze.Value.b - fogOver.Value.b)) : 1f;
                        float g = fogGame.HasValue && fogOver.HasValue ? Mathf.Max(Mathf.Abs(fogGame.Value.r - fogOver.Value.r), Mathf.Abs(fogGame.Value.g - fogOver.Value.g), Mathf.Abs(fogGame.Value.b - fogOver.Value.b)) : 0f;
                        Check("sky: the camera's fog takes the sky's haze (noon, clear)", d < 0.01f && g > 0.02f,
                              $"fog {F(fogOver)}, haze {F(haze)} (off by {d:0.000}); the game's fog {F(fogGame)} (differs by {g:0.000})");
                    }
                    if (s.Name == "sky-up" && Mathf.Approximately(t, 90f))
                    {
                        Check("sky: the overhaul sky is drawn (noon, looking up: blue, and not the game's colour)",
                              sky && sky.shader.name == ModSkyShader && sky.GetTexture("_GOSkyLut") && top1.b > top1.r + 0.1f &&
                              Mathf.Max(Mathf.Abs(top0.r - top1.r), Mathf.Abs(top0.g - top1.g), Mathf.Abs(top0.b - top1.b)) > 0.05f,
                              $"shader '{(sky ? sky.shader.name : "-")}', lookup {(sky && sky.GetTexture("_GOSkyLut") ? "set" : "missing")}, game {C(top0)}, overhaul {C(top1)}");
                    }
                }
                if (game) UnityEngine.Object.Destroy(game);
                if (over) UnityEngine.Object.Destroy(over);
            }
        }
    }
}
