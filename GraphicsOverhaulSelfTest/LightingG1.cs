// Graphics Overhaul self-test, mode light-g1: step 1g's option (B), first form (strategy.md, "1g", the build order's step 1
// and its gate). The deferred surfaces lit in linear light (LinearLighting.cs, Linear.shader, our DeferredShading and
// DeferredReflections) against step 1b's gamma lighting, outdoors, sun and sky only:
//   1. identity: the production compose and encode with their write-back only (no relighting) leave the screen as the gamma
//      path draws it, on the village and the sea (the copies at BeforeReflections and AfterLighting, the slots);
//   2. cards: white and grey cards in the air (the game's own WobblyDiffuseTexture), facing up, the light, and the camera,
//      lit and in a shadow, at noon, a low sun and at night: each on screen against the curve's prediction from the mod's
//      own values, (1 - exp(-x))^(1/2.2) with x = albedo^2.2 x (1 - F0) x (ShLin(n) + light x n.l) (the gate: within 2%);
//      the specular's share; the same cards under the gamma path for the ratio;
//   3. views: the village and the sea at noon and a low sun, gamma against linear, and the sea with the forward objects
//      boosted x 1.28 (the gamma dielectric's 1 / 0.7791), for the shore against the water;
//   4. split-screen: the identity on both views, then linear on both;
//   5. the whole frame's time, gamma and linear in turn.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private readonly List<GameObject> _g1Objects = new List<GameObject>();
        private static readonly float[] G1Clear = { 0f, 1f, 1f, 0f, 0f };   // no clouds: no cloud shadows on the cards

        /// <summary>parts: null for every section; "recheck" for the cards, the shore and split-screen; "cards" for the cards.</summary>
        private IEnumerator LightG1(string parts = null)
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            _ao1c = ModField("_ao");
            var cloudsOn = ModConfig("Clouds", "Enabled");
            var lightOn = ModConfig("Lighting", "Enabled");
            var aoQ = ModConfig("Lighting", "AmbientOcclusion");
            bool loaded = _skyMode != null && clouds != null && _light1d != null && _ao1c != null && cloudsOn != null && lightOn != null && aoQ != null
                          && _light1d.GetType().GetField("Linear") != null;
            Check("light-g1: the mod is loaded with its clouds, lighting, AO and the linear switch", loaded);
            if (!loaded) yield break;
            string modeWas = _skyMode.GetSerializedValue(), cloudsWas = cloudsOn.GetSerializedValue(), lightWas = lightOn.GetSerializedValue(), aoWas = aoQ.GetSerializedValue();
            _restore.Add(() =>
            {
                LightSet("Linear", false); LightSet("LinearDebug", 0); LightSet("LinearIdentity", false); LightSet("ForwardBoost", 1f);
                AoForce(-1f);
                _skyMode.SetSerializedValue(modeWas); cloudsOn.SetSerializedValue(cloudsWas); lightOn.SetSerializedValue(lightWas); aoQ.SetSerializedValue(aoWas);
                Force(clouds, null);
            });
            _restore.Insert(0, G1Teardown);
            cloudsOn.SetSerializedValue("true");
            yield return SetMode("Overhaul");
            lightOn.SetSerializedValue("true");
            if (aoQ.GetSerializedValue() == "Game") aoQ.SetSerializedValue("Medium");
            ShadowsOff();
            yield return ClearWeather();
            Force(clouds, G1Clear);

            // The switch, and that a gameplay camera takes the path.
            LightSet("Linear", true);
            yield return SetTimeAndWait(90f);
            yield return MoveTo(IslandSpots[0].Stand);
            yield return Pin(IslandSpots[0].Eye, IslandSpots[0].Look);
            yield return Frames(30);
            var cam = G1Cam();
            bool on = cam && G1On(cam);
            Check("light-g1: the linear path runs on player 1's camera outdoors", on,
                  $"camera {(cam ? cam.name : "none")}, {(cam ? G1Why(cam) : "")}, slots: shading '{GraphicsSettings.GetCustomShader(BuiltinShaderType.DeferredShading)?.name}', reflections '{GraphicsSettings.GetCustomShader(BuiltinShaderType.DeferredReflections)?.name}'");
            Unpin();
            LightSet("Linear", false);
            if (!on) yield break;

            bool all = parts == null;
            if (all) yield return Guard("light-g1 identity", G1Identity(), 240f);
            yield return Guard("light-g1 cards", G1Cards(), 900f);
            yield return Guard("light-g1 cloud cards", G1CloudCards(), 600f);
            yield return Guard("light-g1 surfaces", G1Surfaces(), 400f);
            if (parts == "cards") yield break;
            if (all) yield return Guard("light-g1 views", G1Views(), 600f);
            yield return Guard("light-g1 shore", G1Shore(), 300f);
            if (!all) { yield return Guard("light-g1 split", G1Split(), 300f); yield break; }
            yield return Guard("light-g1 split", G1Split(), 300f);
            yield return Guard("light-g1 cost", G1Cost(), 240f);
        }

        private static Camera G1Cam() => ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;

        private bool G1On(Camera cam) => (bool)_light1d.GetType().GetMethod("LinearRan").Invoke(_light1d, new object[] { cam });
        private string G1Why(Camera cam) => (string)_light1d.GetType().GetMethod("LinearWhy").Invoke(_light1d, new object[] { cam });

        private void G1Teardown()
        {
            foreach (var go in _g1Objects) if (go) UnityEngine.Object.Destroy(go);
            _g1Objects.Clear();
        }

        // ---- 1. identity ----

        private IEnumerator G1Identity()
        {
            AoForce(1f);   // the gamma compose adds nothing at AO 1, and the linear compose's identity skips it
            try
            {
                foreach (var s in new[] { IslandSpots[0], SkySpots[1] })
                {
                    yield return MoveTo(s.Stand);
                    yield return Pin(s.Eye, s.Look);
                    yield return Frames(40);
                    Texture2D a = null, b = null, c = null;
                    yield return Capture(t => a = t);
                    yield return Frames(3);
                    yield return Capture(t => b = t);
                    LightSet("LinearIdentity", true); LightSet("Linear", true);
                    yield return Frames(10);
                    bool ran = G1On(G1Cam());
                    yield return Capture(t => c = t);
                    LightSet("Linear", false); LightSet("LinearIdentity", false);
                    double noise = MeanDiff(a, b), id = MeanDiff(a, c);
                    Check($"light-g1 identity {s.Name}: the compose and encode writing back untouched leave the screen as the gamma path draws it",
                          ran && id <= noise + 0.001, $"ran {ran}, identity against gamma {id:0.0000}, gamma against gamma {noise:0.0000}");
                    foreach (var t in new[] { a, b, c }) UnityEngine.Object.Destroy(t);
                    Unpin();
                }
            }
            finally { AoForce(-1f); LightSet("Linear", false); LightSet("LinearIdentity", false); Unpin(); }
        }

        // ---- 2. cards ----

        private sealed class G1Card
        {
            public string Name;
            public Vector3 Pos, N;
            public float Albedo;
            public bool Shadowed;
            public GameObject Go;
        }

        private IEnumerator G1Cards()
        {
            var shader = Shader.Find("WobblyLife/Default/WobblyDiffuseTexture");
            Check("light-g1 cards: the game's WobblyDiffuseTexture shader is loaded", shader, shader ? "" : "Shader.Find found nothing");
            if (!shader) yield break;
            AoForce(1f);
            try
            {
                foreach (var (label, time) in new[] { ("noon", 90f), ("low-sun", 22f), ("night", 270f) })
                    yield return G1CardsAt(shader, label, time);
            }
            finally { AoForce(-1f); LightSet("Linear", false); LightSet("LinearDebug", 0); G1Teardown(); Unpin(); }
        }

        private IEnumerator G1CardsAt(Shader shader, string label, float time)
        {
            yield return SetTimeAndWait(time);
            bool night = label == "night";
            var light = night ? ModTime.Moon : ModTime.Sun;
            if (!light) { Check($"light-g1 cards {label}: the {(night ? "moon" : "sun")} light exists", false); yield break; }
            var l = -light.transform.forward;
            // The camera 30 m over the village, looking away from the light and 20 degrees down, so every card faces it.
            var stand = IslandSpots[0].Stand;
            var eye = stand + Vector3.up * 30f;
            var away = new Vector3(-l.x, 0f, -l.z);
            if (away.sqrMagnitude < 1e-4f) away = Vector3.forward;
            away.Normalize();
            var look = eye + (away * Mathf.Cos(20f * Mathf.Deg2Rad) + Vector3.down * Mathf.Sin(20f * Mathf.Deg2Rad)) * 10f;
            yield return MoveTo(stand);
            yield return Pin(eye, look);
            yield return Frames(20);
            var cam = G1Cam();
            var tr = cam.transform;
            Vector3 At(float x, float y) => tr.position + tr.forward * 5f + tr.right * x + tr.up * y;
            // One row along the camera's right, which is square to the light (the camera looks away from it): a blocker's
            // shadow runs along the light's direction, so it can't reach a card beside it. (Deferred ignores receiveShadows.)
            var cards = new List<G1Card>
            {
                new G1Card { Name = "white up, shadowed", Pos = At(-4f, -0.5f), N = Vector3.up, Albedo = 1f, Shadowed = true },
                new G1Card { Name = "white to the camera, shadowed", Pos = At(-2.4f, -0.5f), N = -tr.forward, Albedo = 1f, Shadowed = true },
                new G1Card { Name = "white up", Pos = At(-0.8f, -0.5f), N = Vector3.up, Albedo = 1f },
                new G1Card { Name = "white to the light", Pos = At(0.8f, -0.5f), N = l, Albedo = 1f },
                new G1Card { Name = "grey to the camera", Pos = At(2.4f, -0.5f), N = -tr.forward, Albedo = 0.5f },
                new G1Card { Name = "grey to the camera, shadowed", Pos = At(4f, -0.5f), N = -tr.forward, Albedo = 0.5f, Shadowed = true },
            };
            foreach (var c in cards) c.Go = G1MakeCard(shader, c, l);
            yield return Frames(30);

            var measured = new Dictionary<string, Color[]>();   // gamma, linear without specular, linear with it
            for (int pass = 0; pass < 3; pass++)
            {
                LightSet("Linear", pass > 0);
                LightSet("LinearDebug", pass == 1 ? 1 : 0);
                yield return Frames(20);
                bool ran = G1On(cam);
                if (pass > 0 && !ran) { Check($"light-g1 cards {label}: the linear path runs", false); yield break; }
                Texture2D shot = null;
                yield return Capture(t => shot = t);
                foreach (var c in cards)
                {
                    if (!measured.TryGetValue(c.Name, out var m)) measured[c.Name] = m = new Color[3];
                    var sp = cam.WorldToScreenPoint(c.Pos);
                    m[pass] = BoxMean(shot, new Vector2(sp.x, sp.y), 8);
                }
                if (pass == 2) yield return Shot($"g1-cards-{label}");
                UnityEngine.Object.Destroy(shot);
            }
            LightSet("Linear", false); LightSet("LinearDebug", 0);

            var sh = LightGet<SphericalHarmonicsL2>("ShLin");
            var lit = LightGet<Color>(night ? "MoonLin" : "SunLin");
            string mapNote = "";
            if (_g1MapT >= 0f)
            {
                // A flat debug map T with the average put in the light: per pixel the shader takes lerp(1, T / avg, pattern).
                float pattern = ShGet<float>("Pattern");
                float f = Mathf.Lerp(1f, _g1MapT / _g1MapAvg, pattern);
                lit = new Color(lit.r * f, lit.g * f, lit.b * f, lit.a);
                mapNote = $"cloud shadows: flat map {_g1MapT} against the average {_g1MapAvg}, pattern {pattern:0.###}, sun x {f:0.###}; ";
            }
            Info($"light-g1 cards {label}: {mapNote} {LightGet<string>("Raw")}; Kx {LightGet<float>("Kx"):0.#####}, {(night ? "moon" : "sun")} x {C(lit)}, sky up x {C(G1Eval(sh, Vector3.up))}, light elevation {Mathf.Asin(Mathf.Clamp(l.y, -1f, 1f)) * Mathf.Rad2Deg:0.#} deg");
            bool allOk = true;
            var text = new System.Text.StringBuilder();
            string text1b;
            // Against 1b's own number: a white card facing up in shade is 1b's shade card, Curve(sky up). In linear light
            // its x is Kx x sky up x (1 - F0) (plus the ground's ringing at up), so compare the luminance of the decoded x.
            {
                var m = measured["white up, shadowed"];
                float kx = LightGet<float>("Kx"), up = LightGet<float>("SkyUpLum");
                float f0 = Mathf.Pow((56f / 255f + 0.055f) / 1.055f, 2.4f);
                float Xof(float v) => -Mathf.Log(Mathf.Max(1e-6f, 1f - Mathf.Pow(Mathf.Clamp(v, 0f, 0.999f), 2.2f)));
                float xLin = Lum(new Color(Xof(m[1].r), Xof(m[1].g), Xof(m[1].b)));
                float xWant = kx * up * (1f - f0);
                float shade1b = Mathf.Pow(1f - Mathf.Exp(-kx * up), 1f / 2.2f);
                bool ok1b = xWant > 1e-6f && Mathf.Abs(xLin / xWant - 1f) <= 0.02f;
                allOk &= ok1b;
                text1b = $"white up in shade: linear x {xLin:0.####} against 1b's Kx x sky up x (1 - F0) {xWant:0.####} (ratio {(xWant > 1e-6f ? xLin / xWant : 0f):0.###}); " +
                         $"1b's shade card {shade1b:0.###}, gamma path's card measured {Lum(m[0]):0.###} (luminance)";
            }
            foreach (var c in cards)
            {
                var want = G1Expect(sh, lit, l, c);
                var m = measured[c.Name];
                bool ok = true;
                for (int k = 0; k < 3; k++) ok &= Mathf.Abs(m[1][k] - want[k]) <= 0.02f * want[k] + 2f / 255f;
                allOk &= ok;
                float g = Lum(m[0]), d = Lum(m[1]), s = Lum(m[2]);
                text.Append($"[{c.Name}: expected {C(want)}, linear {C(m[1])}{(ok ? "" : " OFF")}, with specular {C(m[2])} (+{(d > 1e-4f ? (s - d) / d : 0f):P1}), gamma {C(m[0])} (linear / gamma {(g > 1e-4f ? d / g : 0f):0.###})] ");
            }
            Info($"light-g1 cards {label}: {text1b}; {text}");
            Check($"light-g1 cards {label}: every card under linear light is within 2% of the curve's prediction from the mod's values, and the shaded white card facing up of 1b's", allOk, $"{text1b}; {text}");
            G1Teardown();
            Unpin();
        }

        private GameObject G1MakeCard(Shader shader, G1Card c, Vector3 l)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Quad);
            go.name = "GraphicsOverhaulSelfTest card " + c.Name;
            UnityEngine.Object.Destroy(go.GetComponent<Collider>());
            go.transform.position = c.Pos;
            go.transform.rotation = Quaternion.LookRotation(-c.N);   // a quad faces -z
            go.transform.localScale = Vector3.one * 1.2f;
            var tex = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            var px = Enumerable.Repeat(new Color(c.Albedo, c.Albedo, c.Albedo, 1f), 16).ToArray();
            tex.SetPixels(px);
            tex.Apply();
            var mat = new Material(shader);
            mat.SetTexture("_MainTexture", tex);
            var mr = go.GetComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = true;
            _g1Objects.Add(go);
            if (c.Shadowed)
            {
                var block = GameObject.CreatePrimitive(PrimitiveType.Cube);
                block.name = "GraphicsOverhaulSelfTest card blocker";
                UnityEngine.Object.Destroy(block.GetComponent<Collider>());
                block.transform.position = c.Pos + l * 0.8f;
                block.transform.rotation = Quaternion.LookRotation(l);
                block.transform.localScale = new Vector3(1.6f, 1.6f, 0.05f);
                var br = block.GetComponent<MeshRenderer>();
                br.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
                _g1Objects.Add(block);
            }
            return go;
        }

        /// <summary>The curve's prediction for a card: (1 - exp(-x))^(1/2.2), x = albedo^2.2 x (1 - F0) x (sky(n) + light x n.l),
        /// F0 the gamma dielectric 0.2196 (8-bit) decoded from sRGB.</summary>
        private static Color G1Expect(SphericalHarmonicsL2 sh, Color lit, Vector3 l, G1Card c)
        {
            var sky = G1Eval(sh, c.N);
            float nl = c.Shadowed ? 0f : Mathf.Max(0f, Vector3.Dot(c.N, l));
            float f0 = Mathf.Pow((56f / 255f + 0.055f) / 1.055f, 2.4f);
            float a = Mathf.Pow(c.Albedo, 2.2f) * (1f - f0);
            var r = new Color(0, 0, 0, 1);
            for (int k = 0; k < 3; k++)
            {
                float x = a * (Mathf.Max(0f, sky[k]) + lit[k] * nl);
                r[k] = Mathf.Pow(1f - Mathf.Exp(-x), 1f / 2.2f);
            }
            return r;
        }

        private static Color G1Eval(SphericalHarmonicsL2 sh, Vector3 n)
        {
            var dirs = new[] { n };
            var res = new Color[1];
            sh.Evaluate(dirs, res);
            return res[0];
        }

        private static Color BoxMean(Texture2D shot, Vector2 centre, int half)
        {
            int cx = Mathf.RoundToInt(centre.x), cy = Mathf.RoundToInt(centre.y);
            Color sum = Color.clear;
            int n = 0;
            for (int y = cy - half; y <= cy + half; y++)
                for (int x = cx - half; x <= cx + half; x++)
                {
                    if (x < 0 || y < 0 || x >= shot.width || y >= shot.height) continue;
                    sum += shot.GetPixel(x, y);
                    n++;
                }
            var m = n > 0 ? sum / n : Color.clear;
            m.a = 1f;
            return m;
        }

        // ---- 3. views ----

        private IEnumerator G1Views()
        {
            try
            {
                foreach (var (label, time) in new[] { ("noon", 90f), ("low-sun", 22f) })
                {
                    yield return SetTimeAndWait(time);
                    foreach (var s in new[] { IslandSpots[0], SkySpots[1] })
                    {
                        yield return MoveTo(s.Stand);
                        yield return Pin(s.Eye, s.Look);
                        var means = new List<string>();
                        foreach (var (tag, linear, fb) in new[] { ("a-gamma", false, 1f), ("b-linear", true, 1f), ("c-linear-forward128", true, 1.2835f) })
                        {
                            if (tag.StartsWith("c") && s.Name != "sea") continue;
                            LightSet("Linear", linear); LightSet("ForwardBoost", fb);
                            yield return Frames(30);
                            Texture2D shot = null;
                            yield return Capture(t => shot = t);
                            var full = new Rect(0, 0, 1, 1);
                            means.Add($"{tag}: whole {C(MeanColor(shot, full, 0f, 1f, 0f, 1f))}, lower half {C(MeanColor(shot, full, 0f, 1f, 0f, 0.5f))}");
                            UnityEngine.Object.Destroy(shot);
                            yield return Shot($"g1-{s.Name}-{label}-{tag}");
                        }
                        Info($"light-g1 views {s.Name} {label}: {string.Join("; ", means)}");
                        Unpin();
                    }
                }
            }
            finally { LightSet("Linear", false); LightSet("ForwardBoost", 1f); Unpin(); }
        }

        // ---- 2b. the cards under a known cloud shadow ----

        private float _g1MapT = -1f, _g1MapAvg = 1f;

        private IEnumerator G1CloudCards()
        {
            var shader = Shader.Find("WobblyLife/Default/WobblyDiffuseTexture");
            var shQ = ModConfig("Lighting", "CloudShadows");
            var clouds = ModField("_clouds");
            _sh1e = ModField("_shadows");
            if (!shader || shQ == null || clouds == null || _sh1e == null) { Check("light-g1 cloud cards: the shader, the cloud shadows and the clouds are there", false); yield break; }
            string was = shQ.GetSerializedValue();
            var map = new Texture2D(4, 4, TextureFormat.RFloat, false, true) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            map.SetPixelData(Enumerable.Repeat(0.3f, 16).ToArray(), 0);
            map.Apply();
            AoForce(1f);
            try
            {
                shQ.SetSerializedValue("Medium");
                Force(clouds, CloudMoods.First(m => m.Name == "cloudy").Mood);
                foreach (var (label, time) in new[] { ("noon", 90f), ("low-sun", 22f) })
                {
                    yield return SetTimeAndWait(time);
                    yield return WaitMap(ShGet<int>("Version"), 30f);
                    yield return WaitMap(ShGet<int>("Version"), 30f);
                    bool ready = ShGet<bool>("Ready") && ShGet<bool>("Active");
                    Check($"light-g1 cloud cards {label}: the cloud shadows run, with a map", ready);
                    if (!ready) continue;
                    ShSet("DebugMap", map); ShSet("DebugAvg", 0.6f);
                    _g1MapT = 0.3f; _g1MapAvg = 0.6f;
                    yield return G1CardsAt(shader, label + "-cloud-shadow", time);
                    _g1MapT = -1f;
                    ShSet("DebugMap", null); ShSet("DebugAvg", -1f);
                }
            }
            finally
            {
                _g1MapT = -1f;
                ShSet("DebugMap", null); ShSet("DebugAvg", -1f);
                shQ.SetSerializedValue(was);
                Force(clouds, G1Clear);
                AoForce(-1f); LightSet("Linear", false); LightSet("LinearDebug", 0); G1Teardown(); Unpin();
                UnityEngine.Object.Destroy(map);
            }
        }

        // ---- 2c. the game's other surface shaders, and what the world writes to the G-buffer ----

        private static readonly string[] G1Shaders =
        {
            "WobblyLife/Default/WobblyDiffuseTexture", "WobblyLife/Default/WobblyDiffuseCutout", "WobblyLife/Default/WobblyDiffuseCutoutEmissive",
            "WobblyLife/Custom/WobblyWindDoubleSidedDiffuseCutoutTexture", "WobblyLife/Custom/WobblyMeshDisplacement", "WobblyLife/Player/WobblyClothes", "Standard",
        };

        /// <summary>A material of the shader with every colour white (emission black), every texture white (normal and
        /// emission maps none), cut-offs at 0; the rest at the shader's defaults.</summary>
        private static Material G1WhiteMaterial(Shader shader, Texture2D white)
        {
            var mat = new Material(shader);
            for (int i = 0; i < shader.GetPropertyCount(); i++)
            {
                string n = shader.GetPropertyName(i);
                string ln = n.ToLowerInvariant();
                bool emissive = ln.Contains("emiss");
                switch (shader.GetPropertyType(i))
                {
                    case UnityEngine.Rendering.ShaderPropertyType.Color:
                        mat.SetColor(n, emissive ? Color.black : Color.white); break;
                    case UnityEngine.Rendering.ShaderPropertyType.Texture:
                        if (shader.GetPropertyTextureDimension(i) == TextureDimension.Tex2D)
                            mat.SetTexture(n, emissive || ln.Contains("normal") || ln.Contains("bump") || ln.Contains("detail") ? null : white);
                        break;
                    case UnityEngine.Rendering.ShaderPropertyType.Float:
                    case UnityEngine.Rendering.ShaderPropertyType.Range:
                        if (ln.Contains("cutoff")) mat.SetFloat(n, 0f);
                        if (emissive) mat.SetFloat(n, 0f);
                        break;
                }
            }
            mat.DisableKeyword("_EMISSION");
            return mat;
        }

        private RenderTexture _g1Rt0, _g1Rt1, _g1Rt2;
        private CommandBuffer _g1Grab;
        private Camera _g1GrabCam;

        /// <summary>GBuffer0, 1 and 2 of player 1's camera, copied at BeforeReflections and read back from one frame.</summary>
        private IEnumerator G1ReadGBuffer(Camera cam, Action<Color[][]> done)
        {
            int w = cam.pixelWidth, h = cam.pixelHeight;
            G0Rt(ref _g1Rt0, w, h, RenderTextureFormat.ARGBFloat, "GO g1 rt0");
            G0Rt(ref _g1Rt1, w, h, RenderTextureFormat.ARGBFloat, "GO g1 rt1");
            G0Rt(ref _g1Rt2, w, h, RenderTextureFormat.ARGBFloat, "GO g1 rt2");
            if (_g1Grab == null) _g1Grab = new CommandBuffer { name = "GO light-g1 G-buffer grab" };
            _g1Grab.Clear();
            _g1Grab.Blit(BuiltinRenderTextureType.GBuffer0, _g1Rt0);
            _g1Grab.Blit(BuiltinRenderTextureType.GBuffer1, _g1Rt1);
            _g1Grab.Blit(BuiltinRenderTextureType.GBuffer2, _g1Rt2);
            if (_g1GrabCam != cam)
            {
                if (_g1GrabCam) _g1GrabCam.RemoveCommandBuffer(CameraEvent.BeforeReflections, _g1Grab);
                _g1GrabCam = cam;
                cam.AddCommandBuffer(CameraEvent.BeforeReflections, _g1Grab);
            }
            yield return Frames(3);
            Color[][] got = null;
            yield return G0ReadAll(new[] { (_g1Rt0, TextureFormat.RGBAFloat), (_g1Rt1, TextureFormat.RGBAFloat), (_g1Rt2, TextureFormat.RGBAFloat) }, r => got = r);
            _g1GrabCam.RemoveCommandBuffer(CameraEvent.BeforeReflections, _g1Grab);
            _g1GrabCam = null;
            done(got);
        }

        private void G1GrabTeardown()
        {
            if (_g1GrabCam && _g1Grab != null) _g1GrabCam.RemoveCommandBuffer(CameraEvent.BeforeReflections, _g1Grab);
            _g1GrabCam = null;
            _g1Grab?.Release(); _g1Grab = null;
            foreach (var rt in new[] { _g1Rt0, _g1Rt1, _g1Rt2 }) if (rt) { rt.Release(); UnityEngine.Object.Destroy(rt); }
            _g1Rt0 = _g1Rt1 = _g1Rt2 = null;
        }

        private static Color G1At(Color[] px, int w, int h, Vector2 p, int half)
        {
            Color sum = new Color(0, 0, 0, 0); int n = 0;
            for (int y = (int)p.y - half; y <= (int)p.y + half; y++)
                for (int x = (int)p.x - half; x <= (int)p.x + half; x++)
                {
                    if (x < 0 || y < 0 || x >= w || y >= h) continue;
                    sum += px[y * w + x]; n++;
                }
            return n > 0 ? sum / n : sum;
        }

        private static float G1FromSrgb(float c) { c = Mathf.Clamp01(c); return c <= 0.04045f ? c / 12.92f : Mathf.Pow((c + 0.055f) / 1.055f, 2.4f); }

        private IEnumerator G1Surfaces()
        {
            yield return SetTimeAndWait(90f);
            var sun = ModTime.Sun;
            if (!sun) { Check("light-g1 surfaces: the sun light exists", false); yield break; }
            var l = -sun.transform.forward;
            var white = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            white.SetPixels(Enumerable.Repeat(Color.white, 16).ToArray());
            white.Apply();
            AoForce(1f);
            try
            {
                // (a) A white card per shader, facing up in the sun at noon; the G-buffer read at each and the linear frame
                // checked against the prediction from what the shader wrote (F0 from RT1) and a true albedo of 1.
                var stand = IslandSpots[0].Stand;
                var eye = stand + Vector3.up * 30f;
                var away = new Vector3(-l.x, 0f, -l.z);
                if (away.sqrMagnitude < 1e-4f) away = Vector3.forward;
                away.Normalize();
                yield return MoveTo(stand);
                yield return Pin(eye, eye + (away * Mathf.Cos(20f * Mathf.Deg2Rad) + Vector3.down * Mathf.Sin(20f * Mathf.Deg2Rad)) * 10f);
                yield return Frames(20);
                var cam = G1Cam();
                var tr = cam.transform;
                var cards = new List<(string Name, GameObject Go, Vector3 Pos)>();
                for (int i = 0; i < G1Shaders.Length; i++)
                {
                    var sh = Shader.Find(G1Shaders[i]);
                    if (!sh) { Info($"light-g1 surfaces: '{G1Shaders[i]}' isn't loaded"); continue; }
                    var pos = tr.position + tr.forward * 6f + tr.right * (-4.2f + 1.4f * i) + tr.up * -0.5f;
                    var go = GameObject.CreatePrimitive(PrimitiveType.Quad);
                    go.name = "GraphicsOverhaulSelfTest surface " + G1Shaders[i];
                    UnityEngine.Object.Destroy(go.GetComponent<Collider>());
                    go.transform.position = pos;
                    go.transform.rotation = Quaternion.LookRotation(Vector3.down);
                    go.transform.localScale = Vector3.one * 1.1f;
                    var mr = go.GetComponent<MeshRenderer>();
                    mr.sharedMaterial = G1WhiteMaterial(sh, white);
                    mr.shadowCastingMode = ShadowCastingMode.Off;
                    _g1Objects.Add(go);
                    cards.Add((G1Shaders[i], go, pos));
                }
                LightSet("Linear", true); LightSet("LinearDebug", 1);
                yield return Frames(30);
                Color[][] gb = null;
                yield return G1ReadGBuffer(cam, r => gb = r);
                Texture2D shot = null;
                yield return Capture(t => shot = t);
                yield return Shot("g1-surfaces-noon");
                var shLin = LightGet<SphericalHarmonicsL2>("ShLin");
                var sunLin = LightGet<Color>("SunLin");
                if (gb == null || !shot) { Check("light-g1 surfaces: the G-buffer and the frame are read", false); yield break; }
                int w = cam.pixelWidth, h = cam.pixelHeight;
                var sky = G1Eval(shLin, Vector3.up);
                float nl = Mathf.Max(0f, l.y);
                var text = new System.Text.StringBuilder();
                bool allOk = true;
                foreach (var c in cards)
                {
                    var sp = cam.WorldToScreenPoint(c.Pos);
                    var p = new Vector2(sp.x, sp.y);
                    Color r0 = G1At(gb[0], w, h, p, 2), r1 = G1At(gb[1], w, h, p, 2);
                    float spec = Mathf.Max(r1.r, Mathf.Max(r1.g, r1.b));
                    var rec = new Color(r0.r / Mathf.Max(1e-4f, 1f - spec), r0.g / Mathf.Max(1e-4f, 1f - spec), r0.b / Mathf.Max(1e-4f, 1f - spec), 1f);
                    float f0 = G1FromSrgb(spec);
                    var want = new Color(0, 0, 0, 1);
                    for (int k = 0; k < 3; k++)
                    {
                        float x = (1f - f0) * r0.a * (Mathf.Max(0f, sky[k]) + sunLin[k] * nl);
                        want[k] = Mathf.Pow(1f - Mathf.Exp(-x), 1f / 2.2f);
                    }
                    var got = BoxMean(shot, p, 6);
                    bool recOk = Mathf.Abs(Mathf.Max(rec.r, Mathf.Max(rec.g, rec.b)) - 1f) <= 0.03f;
                    bool litOk = true;
                    for (int k = 0; k < 3; k++) litOk &= Mathf.Abs(got[k] - want[k]) <= 0.02f * want[k] + 2f / 255f;
                    allOk &= recOk && litOk;
                    text.Append($"[{c.Name}: RT0 {C(r0)}, RT1 {C(r1)}, albedo back {C(rec)}{(recOk ? "" : " OFF")}, F0 {f0:0.###}; expected {C(want)}, linear {C(got)}{(litOk ? "" : " OFF")}] ");
                }
                UnityEngine.Object.Destroy(shot);
                Info($"light-g1 surfaces cards: {text}");
                Check("light-g1 surfaces: each of the game's surface shaders gives back a white albedo (RT0 / (1 - max RT1) within 3%) and lights as predicted (within 2%)", allOk, text.ToString());
                LightSet("Linear", false); LightSet("LinearDebug", 0);
                G1Teardown();

                // (b) What the world writes: the village and the sea, every geometry pixel's RT1 and recovered albedo.
                foreach (var spot in new[] { IslandSpots[0], SkySpots[1] })
                {
                    yield return MoveTo(spot.Stand);
                    yield return Pin(spot.Eye, spot.Look);
                    yield return Frames(30);
                    cam = G1Cam();
                    Color[][] g = null;
                    yield return G1ReadGBuffer(cam, r => g = r);
                    if (g == null) { Check($"light-g1 surfaces {spot.Name}: the G-buffer is read", false); continue; }
                    int n = 0, none = 0, diel = 0, other = 0, over = 0, occLow = 0;
                    var others = new Dictionary<int, int>();
                    for (int i = 0; i < g[0].Length; i++)
                    {
                        var n2 = g[2][i];
                        if (n2.r == 0f && n2.g == 0f && n2.b == 0f) continue;   // background
                        n++;
                        var a = g[0][i]; var b = g[1][i];
                        float sp = Mathf.Max(b.r, Mathf.Max(b.g, b.b));
                        if (sp < 2f / 255f) none++;
                        else if (Mathf.Abs(sp - 56f / 255f) <= 3f / 255f) diel++;
                        else { other++; int key = Mathf.RoundToInt(sp * 255f); others[key] = others.TryGetValue(key, out var v) ? v + 1 : 1; }
                        float rec = Mathf.Max(a.r, Mathf.Max(a.g, a.b)) / Mathf.Max(1e-4f, 1f - sp);
                        if (rec > 1.02f) over++;
                        if (a.a < 0.98f) occLow++;
                    }
                    string top = string.Join(", ", others.OrderByDescending(kv => kv.Value).Take(6).Select(kv => $"{kv.Key}/255 x {kv.Value}"));
                    string line = $"{n} geometry pixels: RT1 none {none * 100f / Mathf.Max(1, n):0.#}%, 56/255 (a dielectric) {diel * 100f / Mathf.Max(1, n):0.#}%, other {other * 100f / Mathf.Max(1, n):0.#}% ({top}); " +
                                  $"albedo back over 1.02 {over * 100f / Mathf.Max(1, n):0.##}%; occlusion (RT0.a) under 0.98 {occLow * 100f / Mathf.Max(1, n):0.#}%";
                    Info($"light-g1 surfaces {spot.Name}: {line}");
                    Check($"light-g1 surfaces {spot.Name}: under 1% of the world's pixels give back an albedo over 1 (a shader without the energy split)", over <= 0.01f * n, line);
                }
            }
            finally
            {
                AoForce(-1f); LightSet("Linear", false); LightSet("LinearDebug", 0); G1Teardown(); G1GrabTeardown(); Unpin();
                UnityEngine.Object.Destroy(white);
            }
        }

        // ---- 3b. the shore: sand and water in one view ----

        private IEnumerator G1Shore()
        {
            yield return MoveTo(new Vector3(528, 17, -1075));
            var sea = UnityEngine.Object.FindObjectsOfType<Renderer>()
                .Where(r => r && r.enabled && r.sharedMaterial && r.sharedMaterial.shader && r.sharedMaterial.shader.name == "WobblyLife/Custom/WobblyWater" && LayerMask.LayerToName(r.gameObject.layer) == "Water")
                .OrderByDescending(r => r.bounds.size.x * r.bounds.size.z).FirstOrDefault();
            if (!sea) { Check("light-g1 shore: the sea's renderer is found", false); yield break; }
            float y = sea.bounds.max.y;
            bool Solid(Vector3 q) => Physics.Raycast(new Vector3(q.x, y + 200f, q.z), Vector3.down, out var hit, 400f, ~0, QueryTriggerInteraction.Ignore) && hit.point.y > y + 0.2f;
            Vector3? edge = null;
            for (int i = 0; i < 60 && edge == null; i++)
            {
                var q = new Vector3(545f, y, -1080f - 10f * i);
                if (!Solid(q)) edge = q;
            }
            Check("light-g1 shore: the beach's edge is found south of the paradise beach", edge != null);
            if (edge == null) yield break;
            var e = edge.Value;
            Info($"light-g1 shore: the water starts at ({e.x:0},{e.y:0.0},{e.z:0})");
            try
            {
                foreach (var (label, time) in new[] { ("noon", 90f), ("low-sun", 22f) })
                {
                    yield return SetTimeAndWait(time);
                    yield return Pin(e + new Vector3(0, 10, 28), e + new Vector3(0, 0, -12));
                    var means = new List<string>();
                    foreach (var (tag, linear) in new[] { ("a-gamma", false), ("b-linear", true) })
                    {
                        LightSet("Linear", linear);
                        yield return Frames(30);
                        Texture2D shot = null;
                        yield return Capture(t => shot = t);
                        var full = new Rect(0, 0, 1, 1);
                        Color sand = MeanColor(shot, full, 0.2f, 0.8f, 0.02f, 0.2f), water = MeanColor(shot, full, 0.2f, 0.8f, 0.6f, 0.8f);
                        means.Add($"{tag}: sand (bottom) {C(sand)}, water (top) {C(water)}, water / sand {(Lum(sand) > 1e-4f ? Lum(water) / Lum(sand) : 0f):0.###}");
                        UnityEngine.Object.Destroy(shot);
                        yield return Shot($"g1-shore-{label}-{tag}");
                    }
                    Info($"light-g1 shore {label}: {string.Join("; ", means)}");
                    Unpin();
                }
            }
            finally { LightSet("Linear", false); Unpin(); }
        }

        // ---- 4. split-screen ----

        private IEnumerator G1Split()
        {
            yield return SetTimeAndWait(90f);
            var s = SkySpots[1];
            yield return MoveTo(s.Stand);
            var joined = new Outcome();
            yield return JoinSecondPlayer(joined);
            Check("light-g1 split: a second local player joins", joined.Ok);
            if (!joined.Ok) yield break;
            AoForce(1f);
            GameObject focus2 = null;
            PlayerController p2 = null;
            try
            {
                yield return Pin(s.Eye, s.Look);
                // Player 2's camera held too, a little to the side, so its view doesn't move between the shots.
                p2 = UnitySingleton<GameInstance>.Instance.GetPlayerControllers().FirstOrDefault(p => p && p.IsLocal() && p.GetLocalPlayerid() == 1);
                if (p2)
                {
                    focus2 = new GameObject("GraphicsOverhaulSelfTest camera focus 2");
                    var f2 = focus2.AddComponent<CameraFocusLookAt>();
                    var eye2 = s.Eye + new Vector3(15f, 0f, 0f);
                    focus2.transform.SetPositionAndRotation(eye2, Quaternion.LookRotation(s.Look - eye2, Vector3.up));
                    p2.SetOwnerCameraFocus(f2);
                    p2.SetAllUIVisible(false);
                }
                yield return Frames(40);
                var cams = ModCameras.All.Where(c => c.Camera && c.Camera.isActiveAndEnabled).Select(c => c.Camera).ToList();
                // The same gap between each pair (snow falls in 1.2).
                Texture2D a = null, b = null, c2 = null;
                yield return Capture(t => a = t);
                yield return Frames(12);
                yield return Capture(t => b = t);
                LightSet("LinearIdentity", true); LightSet("Linear", true);
                yield return Frames(12);
                int ran = cams.Count(G1On);
                yield return Capture(t => c2 = t);
                LightSet("LinearIdentity", false);
                G1SaveDiff(b, c2, "g1-split-identity-diff-x8");
                G1SaveDiff(a, b, "g1-split-gamma-diff-x8");
                var per = new System.Text.StringBuilder();
                bool ok = ran == cams.Count && cams.Count >= 2;
                foreach (var cam in cams)
                {
                    double noise = RectDiff(a, b, cam.rect), id = RectDiff(b, c2, cam.rect);
                    ok &= id <= noise + 0.001;
                    per.Append($"[{cam.name} {cam.pixelWidth}x{cam.pixelHeight}: identity {id:0.0000}, gamma to gamma {noise:0.0000}] ");
                }
                Check("light-g1 split: the identity write-back leaves both views as the gamma path draws them", ok, $"linear on {ran} of {cams.Count}; {per}");
                foreach (var t in new[] { a, b, c2 }) UnityEngine.Object.Destroy(t);
                AoForce(-1f);
                yield return Frames(20);
                yield return Shot("g1-split-sea-noon-b-linear");
                LightSet("Linear", false);
                yield return Frames(20);
                yield return Shot("g1-split-sea-noon-a-gamma");
            }
            finally
            {
                AoForce(-1f); LightSet("Linear", false); LightSet("LinearIdentity", false); Unpin();
                if (p2) { p2.SetOwnerCameraFocusPlayer(); p2.SetAllUIVisible(true); }
                if (focus2) UnityEngine.Object.Destroy(focus2);
            }
            var dropped = new Outcome();
            yield return DropSecondPlayer(dropped);
            Check("light-g1 split: the second player drops out", dropped.Ok);
        }

        /// <summary>|a - b| x 8 as a PNG beside the shots, to see where two frames differ.</summary>
        private static void G1SaveDiff(Texture2D a, Texture2D b, string name)
        {
            var x = a.GetPixels32(); var y = b.GetPixels32();
            var o = new Color32[x.Length];
            for (int i = 0; i < x.Length; i++)
                o[i] = new Color32((byte)Mathf.Min(255, Mathf.Abs(x[i].r - y[i].r) * 8), (byte)Mathf.Min(255, Mathf.Abs(x[i].g - y[i].g) * 8), (byte)Mathf.Min(255, Mathf.Abs(x[i].b - y[i].b) * 8), 255);
            var t = new Texture2D(a.width, a.height, TextureFormat.RGBA32, false);
            t.SetPixels32(o);
            t.Apply();
            // Beside the kit's shots (its folder: the game root, the test assembly's name, "-shots").
            var dir = System.IO.Path.Combine(BepInEx.Paths.GameRootPath, typeof(SelfTest).Assembly.GetName().Name + "-shots");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, name + ".png"), t.EncodeToPNG());
            UnityEngine.Object.Destroy(t);
        }

        private static double RectDiff(Texture2D a, Texture2D b, Rect r)
        {
            int x0 = Mathf.RoundToInt(r.x * a.width), y0 = Mathf.RoundToInt(r.y * a.height);
            int x1 = Mathf.RoundToInt((r.x + r.width) * a.width), y1 = Mathf.RoundToInt((r.y + r.height) * a.height);
            var x = a.GetPixels32(); var y = b.GetPixels32();
            double d = 0; long n = 0;
            for (int py = y0; py < y1; py++)
                for (int px = x0; px < x1; px++)
                {
                    int i = py * a.width + px;
                    d += (Mathf.Abs(x[i].r - y[i].r) + Mathf.Abs(x[i].g - y[i].g) + Mathf.Abs(x[i].b - y[i].b)) / 765f;
                    n++;
                }
            return n > 0 ? d / n : 0;
        }

        // ---- 5. the whole frame's time ----

        private IEnumerator G1Cost()
        {
            yield return SetTimeAndWait(90f);
            var s = IslandSpots[0];
            yield return MoveTo(s.Stand);
            yield return Pin(s.Eye, s.Look);
            int vs0 = QualitySettings.vSyncCount, fps0 = Application.targetFrameRate;
            try
            {
                QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1;
                var gamma = new List<float>(); var linear = new List<float>();
                for (int block = 0; block < 6; block++)
                {
                    bool lin = block % 2 == 1;
                    LightSet("Linear", lin);
                    yield return Frames(20);
                    var dts = new List<float>();
                    for (int i = 0; i < 120; i++) { yield return null; dts.Add(Time.unscaledDeltaTime * 1000f); }
                    dts.Sort();
                    (lin ? linear : gamma).Add(dts[dts.Count / 2]);
                }
                float mg = gamma.Average(), ml = linear.Average();
                var cam = G1Cam();
                Info($"light-g1 cost: whole frame, median per block at {(cam ? $"{cam.pixelWidth}x{cam.pixelHeight}" : "?")}: gamma {string.Join(" ", gamma.Select(v => v.ToString("0.00")))} ms, linear {string.Join(" ", linear.Select(v => v.ToString("0.00")))} ms; linear adds {ml - mg:0.00} ms");
                Check("light-g1 cost: the linear lighting adds under 1 ms to the whole frame", ml - mg < 1f, $"gamma {mg:0.00} ms, linear {ml:0.00} ms");
            }
            finally { QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0; LightSet("Linear", false); Unpin(); }
        }
    }
}
