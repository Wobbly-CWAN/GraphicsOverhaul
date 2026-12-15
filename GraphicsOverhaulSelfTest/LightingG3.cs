// Graphics Overhaul self-test, mode light-g3: step 1g's option (B), step 3a (strategy.md): the lamps and the emission in
// linear light, mechanics only (their scales at the game's look; physical values come with the meter, step 5). Outdoors:
//   0. the census: every live light at night (type, intensity, range, shadows, cookie, render mode, owner);
//   1. the raw read: with the encode off (LinearDebug 4) a sunlit white card at noon holds x above 1 in the camera target at
//      BeforeForwardOpaque, as the curve's prediction (what every later reading here relies on);
//   2. the falloff: a test point light and a test spot light (a non-grey colour x 1.4, so one channel above 1) over a white
//      card in the air at night; the probe (LinearDebug 8) gives Unity's falloff, cookie and shadow per point; each form
//      (0 Unity's curve as linear light, 1 the game's pool, 2 the smooth window) within 2% of its formula from those terms;
//      Unity's curve against 1 / (1 + 25 d^2 / r^2); the screen against the gamma frame;
//   3. additivity, four frames each: (both - none) = (a - none) + (b - none) within 2%, for a lamp and the moon, and for two lamps;
//   4. the emission: cards of the game's emissive shader (a clone of a material in the scene) with a twin at emission 0, LDR
//      colours and an HDR colour x 1, 2, 4, 8: below white the buffer encodes back to the game's colour (within 1/255); above,
//      the hue in the buffer stays as the multiplier grows and the light grows as the multiplier;
//   5. a real LampPost: its pool on the ground, the gamma frame against each form, screen and raw; the village at night.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private readonly List<GameObject> _g3Objects = new List<GameObject>();
        private CommandBuffer _g3Grab;
        private Camera _g3GrabCam;
        private CameraEvent _g3GrabAt;
        private RenderTexture _g3Rt;
        private static readonly string[] G3Forms = { "unity", "game", "smooth" };
        private const int G3NoSpec = 1, G3Raw = 4, G3Probe = 8;
        private static float G3F0 => Mathf.Pow((56f / 255f + 0.055f) / 1.055f, 2.4f);   // the gamma dielectric, 8-bit, from sRGB

        private IEnumerator LightG3()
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
                          && _light1d.GetType().GetField("LampFalloff") != null && _light1d.GetType().GetField("EmissionScale") != null;
            Check("light-g3: the mod is loaded with its lighting, the linear switch and step 3a's knobs", loaded);
            if (!loaded) yield break;
            string modeWas = _skyMode.GetSerializedValue(), cloudsWas = cloudsOn.GetSerializedValue(), lightWas = lightOn.GetSerializedValue(), aoWas = aoQ.GetSerializedValue();
            _restore.Add(() =>
            {
                LightSet("Linear", false); LightSet("LinearDebug", 0); LightSet("LampFalloff", 0); LightSet("EmissionScale", 1f); LightSet("EmissionPower", 1f);
                AoForce(-1f);
                _skyMode.SetSerializedValue(modeWas); cloudsOn.SetSerializedValue(cloudsWas); lightOn.SetSerializedValue(lightWas); aoQ.SetSerializedValue(aoWas);
                Force(clouds, null);
            });
            _restore.Insert(0, G3Teardown);
            cloudsOn.SetSerializedValue("true");
            yield return SetMode("Overhaul");
            lightOn.SetSerializedValue("true");
            if (aoQ.GetSerializedValue() == "Game") aoQ.SetSerializedValue("Medium");
            ShadowsOff();
            yield return ClearWeather();
            Force(clouds, G1Clear);
            AoForce(1f);

            LightSet("Linear", true);
            yield return SetTimeAndWait(90f);
            yield return MoveTo(IslandSpots[0].Stand);
            yield return Pin(IslandSpots[0].Eye, IslandSpots[0].Look);
            yield return Frames(30);
            var cam = G1Cam();
            bool on = cam && G1On(cam);
            Check("light-g3: the linear path runs on player 1's camera outdoors", on, cam ? G1Why(cam) : "no camera");
            Unpin();
            LightSet("Linear", false);
            if (!on) yield break;

            yield return Guard("light-g3 census", G3Census(), 180f);
            yield return Guard("light-g3 raw", G3RawRead(), 240f);
            yield return Guard("light-g3 falloff", G3Falloff(), 600f);
            yield return Guard("light-g3 additivity", G3Additivity(), 400f);
            yield return Guard("light-g3 emission", G3Emission(), 400f);
            yield return Guard("light-g3 lamp post", G3LampPost(), 500f);
        }

        private void G3Teardown()
        {
            G3Ungrab();
            _g3Grab?.Release(); _g3Grab = null;
            if (_g3Rt) { _g3Rt.Release(); UnityEngine.Object.Destroy(_g3Rt); _g3Rt = null; }
            foreach (var go in _g3Objects) if (go) UnityEngine.Object.Destroy(go);
            _g3Objects.Clear();
            G1Teardown();
            Unpin();
        }

        private void G3Ungrab()
        {
            if (_g3GrabCam && _g3Grab != null) _g3GrabCam.RemoveCommandBuffer(_g3GrabAt, _g3Grab);
            _g3GrabCam = null;
        }

        /// <summary>The camera target as floats at an event (AfterLighting with the raw bit: the deferred surfaces' linear light,
        /// the encode passing it through, so the order against the mod's encode doesn't matter; BeforeReflections: what the
        /// G-buffer pass wrote, ambient and emission). BeforeForwardOpaque only fires with a forward opaque object in view (runs
        /// light-g3 a to d: views without one read nothing). The target is cleared to -1 first, so a read that didn't run shows.</summary>
        private IEnumerator G3Grab(Camera cam, CameraEvent at, Action<Color[]> done)
        {
            G0Rt(ref _g3Rt, cam.pixelWidth, cam.pixelHeight, RenderTextureFormat.ARGBFloat, "GO g3 grab");
            if (_g3Grab == null) _g3Grab = new CommandBuffer { name = "GO light-g3 grab" };
            var was = RenderTexture.active;
            RenderTexture.active = _g3Rt;
            GL.Clear(false, true, new Color(-1f, -1f, -1f, -1f));
            RenderTexture.active = was;
            _g3Grab.Clear();
            _g3Grab.Blit(BuiltinRenderTextureType.CameraTarget, _g3Rt);
            _g3Grab.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);
            G3Ungrab();
            _g3GrabCam = cam; _g3GrabAt = at;
            cam.AddCommandBuffer(at, _g3Grab);
            Color[][] got = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                yield return Frames(attempt == 0 ? 4 : 15);
                got = null;
                yield return G0ReadAll(new[] { (_g3Rt, TextureFormat.RGBAFloat) }, r => got = r);
                if (got != null && !got[0].All(c => c.a == -1f && c.r == -1f)) break;
                Info($"light-g3 grab at {at} on {cam.name} ({cam.pixelWidth}x{cam.pixelHeight}): {(got == null ? "the read failed" : "the buffer didn't run")}, attempt {attempt + 1}");
                if (got != null) got = null;
            }
            G3Ungrab();
            done(got?[0]);
        }

        private bool G3Runs(Camera cam, string what)
        {
            bool on = cam && G1On(cam);
            if (!on) Check($"light-g3 {what}: the linear path runs at this view", false, cam ? G1Why(cam) : "no camera");
            return on;
        }

        private static IEnumerator G3Wait(float seconds)
        {
            float t0 = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - t0 < seconds) yield return null;
        }

        private GameObject G3Plane(Shader shader, Vector3 pos, Vector3 n, float size, Color albedo)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Quad);
            go.name = "GraphicsOverhaulSelfTest g3 plane";
            UnityEngine.Object.Destroy(go.GetComponent<Collider>());
            go.transform.position = pos;
            go.transform.rotation = Quaternion.LookRotation(-n);   // a quad faces -z
            go.transform.localScale = Vector3.one * size;
            var tex = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            tex.SetPixels(Enumerable.Repeat(albedo, 16).ToArray());
            tex.Apply();
            var mat = new Material(shader);
            mat.SetTexture("_MainTexture", tex);
            var mr = go.GetComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            _g3Objects.Add(go);
            return go;
        }

        private Light G3Light(string name, LightType type, Vector3 pos, Quaternion rot, Color colour, float intensity, float range, float spotAngle = 80f)
        {
            var go = new GameObject("GraphicsOverhaulSelfTest g3 " + name);
            go.transform.SetPositionAndRotation(pos, rot);
            var l = go.AddComponent<Light>();
            l.type = type; l.color = colour; l.intensity = intensity; l.range = range; l.spotAngle = spotAngle;
            l.shadows = LightShadows.None; l.renderMode = LightRenderMode.ForcePixel;
            l.enabled = false;
            _g3Objects.Add(go);
            return l;
        }

        // ---- 0. the census ----

        private IEnumerator G3Census()
        {
            yield return SetTimeAndWait(270f);
            yield return MoveTo(IslandSpots[0].Stand);
            yield return G3Wait(3f);   // a LampPost fades its light in over 1 s
            var cam = G1Cam();
            var all = UnityEngine.Object.FindObjectsOfType<Light>().Where(l => l && l.isActiveAndEnabled).ToList();
            var sb = new StringBuilder();
            foreach (var g in all.GroupBy(l => l.type))
            {
                var ls = g.ToList();
                int near = cam ? ls.Count(l => (l.transform.position - cam.transform.position).sqrMagnitude < 3600f) : 0;
                sb.Append($"[{g.Key}: {ls.Count} live ({near} within 60 m of player 1), intensity {ls.Min(l => l.intensity):0.##} to {ls.Max(l => l.intensity):0.##}, " +
                          $"range {ls.Min(l => l.range):0.#} to {ls.Max(l => l.range):0.#} m, colour x intensity up to {ls.Max(l => l.color.maxColorComponent * l.intensity):0.##}, " +
                          $"shadows {ls.Count(l => l.shadows != LightShadows.None)}, cookie {ls.Count(l => l.cookie)}, " +
                          $"render mode {string.Join("/", ls.GroupBy(l => l.renderMode).Select(m => $"{m.Key} {m.Count()}"))}] ");
            }
            foreach (var o in new[] { "LampPost", "DynamicLight", "PlayerVehicleRoadLight", "PlayerUFOLight" })
            {
                var t = HarmonyLib.AccessTools.TypeByName(o);
                sb.Append($"{o}: {(t == null ? "no type" : all.Count(l => l.GetComponentInParent(t) != null).ToString())}; ");
            }
            var others = all.Where(l => l.type != LightType.Directional).ToList();
            Info($"light-g3 census at night: {sb}");
            Check("light-g3 census: lamps are live at night around the village", others.Count > 0, sb.ToString());
        }

        // ---- 1. the raw read ----

        private IEnumerator G3RawRead()
        {
            var shader = Shader.Find("WobblyLife/Default/WobblyDiffuseTexture");
            if (!shader) { Check("light-g3 raw: the game's WobblyDiffuseTexture shader is loaded", false); yield break; }
            yield return SetTimeAndWait(90f);
            var sun = ModTime.Sun;
            if (!sun) { Check("light-g3 raw: the sun light exists", false); yield break; }
            var l = -sun.transform.forward;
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
            var card = new G1Card { Name = "white to the sun", Pos = tr.position + tr.forward * 5f - tr.up * 0.5f, N = l, Albedo = 1f };
            card.Go = G1MakeCard(shader, card, l);
            try
            {
                LightSet("Linear", true); LightSet("LinearDebug", G3Raw | G3NoSpec);
                yield return Frames(20);
                if (!G3Runs(cam, "raw")) yield break;
                Color[] px = null;
                yield return G3Grab(cam, CameraEvent.AfterLighting, r => px = r);
                if (px == null) { Check("light-g3 raw: the camera target is read", false); yield break; }
                var sp = cam.WorldToScreenPoint(card.Pos);
                var x = G1At(px, cam.pixelWidth, cam.pixelHeight, new Vector2(sp.x, sp.y), 3);
                var sky = G1Eval(LightGet<SphericalHarmonicsL2>("ShLin"), l);
                var lit = LightGet<Color>("SunLin");
                var want = new Color(0, 0, 0, 1);
                bool ok = true;
                for (int k = 0; k < 3; k++)
                {
                    want[k] = (1f - G3F0) * (Mathf.Max(0f, sky[k]) + lit[k]);
                    ok &= Mathf.Abs(x[k] - want[k]) <= 0.02f * want[k] + 1e-3f;
                }
                ok &= x.maxColorComponent > 1f;
                Check("light-g3 raw: with the encode off, a sunlit white card holds its linear light (above 1) at BeforeForwardOpaque, within 2% of the prediction",
                      ok, $"read {C(x)}, expected {C(want)}");
            }
            finally { LightSet("Linear", false); LightSet("LinearDebug", 0); G1Teardown(); Unpin(); }
        }

        // ---- 2. the falloff ----

        private Vector3 G3RigCentre => IslandSpots[0].Stand + Vector3.up * 25f;

        private IEnumerator G3NightRig(Shader shader)
        {
            yield return SetTimeAndWait(270f);
            var c = G3RigCentre;
            yield return MoveTo(IslandSpots[0].Stand);
            yield return Pin(c + Vector3.up * 16f - Vector3.right * 8f, c + Vector3.right * 4f);
            G3Plane(shader, c, Vector3.up, 24f, Color.white);
            yield return Frames(20);
        }

        private IEnumerator G3Falloff()
        {
            var shader = Shader.Find("WobblyLife/Default/WobblyDiffuseTexture");
            if (!shader) { Check("light-g3 falloff: the game's WobblyDiffuseTexture shader is loaded", false); yield break; }
            try
            {
                yield return G3NightRig(shader);
                var c = G3RigCentre;
                var colour = new Color(1f, 0.75f, 0.45f);
                var point = G3Light("point", LightType.Point, c + Vector3.up * 2.5f, Quaternion.identity, colour, 1.4f, 10f);
                var spot = G3Light("spot", LightType.Spot, c + Vector3.up * 4f, Quaternion.LookRotation(Vector3.down, Vector3.right), colour, 1.4f, 10f, 80f);
                var rhos = new[] { 0f, 0.5f, 1f, 1.5f, 2f, 2.5f, 3f, 3.25f, 3.5f, 4f, 5f, 6f, 7f, 8f, 9f, 9.5f };
                foreach (var lamp in new[] { point, spot }) yield return G3FalloffOf(lamp, c, Vector3.right, rhos);
            }
            finally { LightSet("Linear", false); LightSet("LinearDebug", 0); LightSet("LampFalloff", 0); G3Teardown(); }
        }

        private IEnumerator G3FalloffOf(Light lamp, Vector3 centre, Vector3 dir, float[] rhos)
        {
            var cam = G1Cam();
            string name = lamp.type == LightType.Spot ? "spot" : "point";
            int w = cam.pixelWidth, h = cam.pixelHeight;
            var pts = rhos.Select(r => centre + dir * r).ToArray();
            Vector2 Px(Vector3 p) { var s = cam.WorldToScreenPoint(p); return new Vector2(s.x, s.y); }
            Color[] Read(Color[] px) => px == null ? null : pts.Select(p => G1At(px, w, h, Px(p), 0)).ToArray();

            LightSet("Linear", true);
            Color[] pOff = null, pOn = null, xOff = null;
            var forms = new Color[3][];
            LightSet("LinearDebug", G3Raw | G3NoSpec | G3Probe);
            lamp.enabled = false; yield return Frames(5);
            yield return G3Grab(cam, CameraEvent.AfterLighting, r => pOff = Read(r));
            lamp.enabled = true; yield return Frames(5);
            yield return G3Grab(cam, CameraEvent.AfterLighting, r => pOn = Read(r));
            LightSet("LinearDebug", G3Raw | G3NoSpec);
            lamp.enabled = false; yield return Frames(5);
            yield return G3Grab(cam, CameraEvent.AfterLighting, r => xOff = Read(r));
            lamp.enabled = true;
            for (int m = 0; m < 3; m++)
            {
                LightSet("LampFalloff", m); yield return Frames(5);
                int mm = m;
                yield return G3Grab(cam, CameraEvent.AfterLighting, r => forms[mm] = Read(r));
            }
            // The screen with the lamp on: the gamma frame, then each form (no debug).
            LightSet("LinearDebug", 0);
            var screen = new float[4][];
            for (int m = -1; m < 3; m++)
            {
                LightSet("Linear", m >= 0);
                LightSet("LampFalloff", Mathf.Max(0, m));
                yield return Frames(10);
                Texture2D shot = null;
                yield return Capture(t => shot = t);
                screen[m + 1] = pts.Select(p => Lum(BoxMean(shot, Px(p), 1))).ToArray();
                UnityEngine.Object.Destroy(shot);
                yield return Shot($"g3-falloff-{name}-{(m < 0 ? "gamma" : G3Forms[m])}");
            }
            LightSet("Linear", false); LightSet("LampFalloff", 0);
            lamp.enabled = false;
            if (pOff == null || pOn == null || xOff == null || forms.Any(f => f == null)) { Check($"light-g3 falloff {name}: every frame is read", false); yield break; }

            var col = lamp.color * lamp.intensity;   // _LightColor in gamma space: the colour x the intensity, as set
            float r2 = lamp.range * lamp.range;
            var lp = lamp.transform.position;
            var okForm = new bool[3] { true, true, true };
            var text = new StringBuilder();
            float worstCurve = 0f; string curveNote = "";
            for (int i = 0; i < pts.Length; i++)
            {
                var pr = pOn[i] - pOff[i];
                float fk = pr.r, f = pr.g, k = pr.b;   // falloff x cookie x shadow, falloff, cookie x shadow (no shadows on test lights)
                float s = (pts[i] - lp).sqrMagnitude / r2;
                float nl = Mathf.Max(0f, Vector3.Dot(Vector3.up, (lp - pts[i]).normalized));
                float win = Mathf.Clamp01(1f - s * s), smooth = win * win / (1f + 25f * s);
                float curve = s < 1f ? 1f / (1f + 25f * s) : 0f;
                if (f > 0.01f && curve > 0f)
                {
                    float dev = f / curve - 1f;
                    if (Mathf.Abs(dev) > Mathf.Abs(worstCurve)) { worstCurve = dev; curveNote = $"at d/r {Mathf.Sqrt(s):0.##}"; }
                }
                text.Append($"[rho {rhos[i]:0.##} m, d/r {Mathf.Sqrt(s):0.##}, n.l {nl:0.##}, probe falloff {f:0.####} (1/(1+25s) {curve:0.####}), cookie {k:0.###};");
                for (int m = 0; m < 3; m++)
                {
                    var want = new Color(0, 0, 0, 1);
                    var got = forms[m][i] - xOff[i];
                    bool ok = true;
                    for (int ch = 0; ch < 3; ch++)
                    {
                        float lc = m == 0 ? Mathf.Pow(col[ch], 2.2f) * fk
                                 : m == 1 ? Mathf.Pow(col[ch] * f * k, 2.2f)
                                 : Mathf.Pow(col[ch], 2.2f) * smooth * k;
                        want[ch] = (1f - G3F0) * lc * nl;
                        ok &= Mathf.Abs(got[ch] - want[ch]) <= 0.02f * want[ch] + 3e-4f;
                    }
                    okForm[m] &= ok;
                    text.Append($" {G3Forms[m]} x {C(got)} (want {C(want)}){(ok ? "" : " OFF")};");
                }
                text.Append($" screen gamma {screen[0][i]:0.###}, unity {screen[1][i]:0.###}, game {screen[2][i]:0.###}, smooth {screen[3][i]:0.###}] ");
            }
            Info($"light-g3 falloff {name} (colour {C(lamp.color)} x {lamp.intensity}, range {lamp.range} m): Unity's curve against 1/(1+25 d^2/r^2): worst {worstCurve:P1} {curveNote}; {text}");
            for (int m = 0; m < 3; m++)
                Check($"light-g3 falloff {name}: the {G3Forms[m]} form is within 2% of its formula from Unity's own falloff and cookie", okForm[m], text.ToString());
        }

        // ---- 3. additivity ----

        private IEnumerator G3Additivity()
        {
            var shader = Shader.Find("WobblyLife/Default/WobblyDiffuseTexture");
            var moon = ModTime.Moon;
            if (!shader || !moon) { Check("light-g3 additivity: the white card's shader and the moon exist", false); yield break; }
            int maskWas = moon.cullingMask;
            try
            {
                yield return G3NightRig(shader);
                var c = G3RigCentre;
                var a = G3Light("lamp a", LightType.Point, c + Vector3.up * 2.5f, Quaternion.identity, new Color(1f, 0.75f, 0.45f), 1.4f, 10f);
                var b = G3Light("lamp b", LightType.Point, c + Vector3.right * 3f + Vector3.up * 2.5f, Quaternion.identity, new Color(0.45f, 0.7f, 1f), 1f, 10f);
                var cam = G1Cam();
                int w = cam.pixelWidth, h = cam.pixelHeight;
                var pts = new[] { 0f, 1f, 2f, 3f, 4f, 5f, 6f, 8f }.Select(r => c + Vector3.right * r).ToArray();
                Vector2 Px(Vector3 p) { var s = cam.WorldToScreenPoint(p); return new Vector2(s.x, s.y); }
                Color[] Read(Color[] px) => px == null ? null : pts.Select(p => G1At(px, w, h, Px(p), 0)).ToArray();
                LightSet("Linear", true); LightSet("LinearDebug", G3Raw); LightSet("LampFalloff", 0);   // with the specular

                foreach (var pair in new[] { "a lamp and the moon", "two lamps" })
                {
                    bool withMoon = pair == "a lamp and the moon";
                    var f = new Color[4][];   // none, a, b (the moon or lamp b), both
                    for (int j = 0; j < 4; j++)
                    {
                        bool first = (j & 1) != 0, second = (j & 2) != 0;
                        a.enabled = first;
                        if (withMoon) { moon.cullingMask = second ? maskWas : 0; b.enabled = false; }
                        else { moon.cullingMask = maskWas; b.enabled = second; }
                        yield return Frames(5);
                        int jj = j;
                        yield return G3Grab(cam, CameraEvent.AfterLighting, r => f[jj] = Read(r));
                    }
                    moon.cullingMask = maskWas; a.enabled = b.enabled = false;
                    if (f.Any(x => x == null)) { Check($"light-g3 additivity, {pair}: every frame is read", false); continue; }
                    bool ok = true, secondShows = false;
                    var text = new StringBuilder();
                    for (int i = 0; i < pts.Length; i++)
                    {
                        Color da = f[1][i] - f[0][i], db = f[2][i] - f[0][i], both = f[3][i] - f[0][i], sum = da + db;
                        secondShows |= Lum(db) > 1e-3f;
                        for (int ch = 0; ch < 3; ch++)
                            if (sum[ch] > 1e-3f) ok &= Mathf.Abs(both[ch] - sum[ch]) <= 0.02f * sum[ch] + 1e-4f;
                        text.Append($"[{i}: a {C(da)}, b {C(db)}, both {C(both)}, a + b {C(sum)}] ");
                    }
                    Info($"light-g3 additivity, {pair}: {text}");
                    Check($"light-g3 additivity, {pair}: the second light shows (it could be switched off)", secondShows, text.ToString());
                    Check($"light-g3 additivity, {pair}: both together give the sum of each alone, within 2%", ok && secondShows, text.ToString());
                }
            }
            finally { moon.cullingMask = maskWas; LightSet("Linear", false); LightSet("LinearDebug", 0); G3Teardown(); }
        }

        // ---- 4. the emission ----

        private sealed class G3Emitter { public string Name; public Color Colour; public float Strength; public Vector3 Pos; public GameObject Card, Twin; }

        private IEnumerator G3Emission()
        {
            // A material the game really draws glowing (a Standard variant without _EMISSION is stripped from the build): the
            // LampPosts' night material first, then any with an emissive shader. Its textures stay; each card's twin (the same
            // material at emission 0) takes the ambient out.
            var mats = Resources.FindObjectsOfTypeAll<Material>();
            var emissive = mats.Where(m => m && m.shader && (m.HasProperty("_EmissiveColour") || m.IsKeywordEnabled("_EMISSION")))
                               .GroupBy(m => m.shader.name).Select(g => $"{g.Key} {g.Count()}");
            Info($"light-g3 emission: emissive materials loaded by shader: {string.Join(", ", emissive)}");
            var std = mats.FirstOrDefault(m => m && m.shader && m.shader.name == "Standard" && m.IsKeywordEnabled("_EMISSION"));
            var wob = mats.FirstOrDefault(m => m && m.shader && m.shader.name.StartsWith("WobblyLife/") && m.HasProperty("_EmissiveColour"));
            foreach (var (src, label) in new[] { (std, "Standard"), (wob, "the game's emissive shader") })
            {
                Check($"light-g3 emission, {label}: a material to clone", src,
                      src ? $"{src.name} ({src.shader.name}), keywords {string.Join(" ", src.shaderKeywords)}" : "none loaded");
                if (src) yield return G3EmissionWith(src, label);
            }
        }

        private IEnumerator G3EmissionWith(Material src, string label)
        {
            bool wobbly = src.HasProperty("_EmissiveColour");
            string tag = wobbly ? "wobbly" : "standard";
            try
            {
                yield return SetTimeAndWait(270f);
                var c = G3RigCentre;
                yield return MoveTo(IslandSpots[0].Stand);
                yield return Pin(c + Vector3.up * 2f - Vector3.forward * 8f, c + Vector3.up * 2f);
                yield return Frames(20);
                var cam = G1Cam();
                var tr = cam.transform;
                var hdr = new Color(1f, 0.5f, 0.1f);
                var list = new List<G3Emitter>
                {
                    new G3Emitter { Name = "warm", Colour = new Color(0.9f, 0.6f, 0.2f), Strength = 1f },
                    new G3Emitter { Name = "blue", Colour = new Color(0.3f, 0.5f, 0.9f), Strength = 1f },
                    new G3Emitter { Name = "window", Colour = new Color(0.96f, 0.96f, 0.85f), Strength = 1f },
                    new G3Emitter { Name = "grey", Colour = new Color(0.5f, 0.5f, 0.5f), Strength = 1f },
                    new G3Emitter { Name = "green", Colour = new Color(0.1f, 0.8f, 0.3f), Strength = 1f },
                    new G3Emitter { Name = "hdr x1", Colour = hdr, Strength = 1f },
                    new G3Emitter { Name = "hdr x2", Colour = hdr, Strength = 2f },
                    new G3Emitter { Name = "hdr x4", Colour = hdr, Strength = 4f },
                    new G3Emitter { Name = "hdr x8", Colour = hdr, Strength = 8f },
                };
                for (int i = 0; i < list.Count; i++)
                    list[i].Pos = tr.position + tr.forward * 8f + tr.right * ((i % 5) * 1.6f - 3.2f) + tr.up * (i < 5 ? 0.9f : -0.9f);
                foreach (var e in list)
                {
                    e.Card = G3EmissiveCard(src, wobbly, e.Pos, -tr.forward, e.Colour, e.Strength);
                    e.Twin = G3EmissiveCard(src, wobbly, e.Pos - tr.up * 0.55f, -tr.forward, Color.black, 0f);
                }
                yield return Frames(20);
                int w = cam.pixelWidth, h = cam.pixelHeight;
                Vector2 Px(Vector3 p) { var s = cam.WorldToScreenPoint(p); return new Vector2(s.x, s.y); }
                Color[] Diff(Color[] px) => px == null ? null : list.Select(e => G1At(px, w, h, Px(e.Pos), 2) - G1At(px, w, h, Px(e.Pos - tr.up * 0.55f), 2)).ToArray();

                Color[] eRef = null, x = null;
                LightSet("Linear", false); LightSet("LinearDebug", 0);
                yield return Frames(10);
                yield return G3Grab(cam, CameraEvent.BeforeReflections, r => eRef = Diff(r));
                LightSet("Linear", true); LightSet("LinearDebug", G3Raw | G3NoSpec);
                yield return Frames(10);
                if (!G3Runs(cam, $"emission, {label}")) yield break;
                yield return G3Grab(cam, CameraEvent.AfterLighting, r => x = Diff(r));
                LightSet("LinearDebug", 0);
                yield return Frames(10);
                yield return Shot($"g3-emission-{tag}-linear");
                LightSet("Linear", false);
                yield return Frames(10);
                yield return Shot($"g3-emission-{tag}-gamma");
                if (eRef == null || x == null) { Check($"light-g3 emission, {label}: both frames are read", false); yield break; }

                float Inv(float v) => -Mathf.Log(1f - Mathf.Pow(Mathf.Min(v, 0.98f), 2.2f));
                float Enc(float v) => Mathf.Pow(1f - Mathf.Exp(-Mathf.Max(0f, v)), 1f / 2.2f);
                var text = new StringBuilder();
                bool ldrOk = true, shows = true;
                for (int i = 0; i < 5; i++)
                {
                    var e = eRef[i];
                    shows &= e.maxColorComponent > 0.05f;
                    bool ok = e.maxColorComponent <= 1f;
                    for (int ch = 0; ch < 3; ch++) ok &= Mathf.Abs(Enc(x[i][ch]) - e[ch]) <= 1f / 255f + 0.002f && Mathf.Abs(x[i][ch] - Inv(e[ch])) <= 0.01f * Inv(e[ch]) + 1e-3f;
                    ldrOk &= ok;
                    text.Append($"[{list[i].Name}: game {C(e)}, linear x {C(x[i])}, encoded back {C(new Color(Enc(x[i].r), Enc(x[i].g), Enc(x[i].b)))}{(ok ? "" : " OFF")}] ");
                }
                // Above white: the buffer's hue (x / its largest channel) as the multiplier grows, and the largest channel against x1's.
                bool hdrOk = true;
                var x1 = x[5];
                float m1 = eRef[5].maxColorComponent;
                for (int i = 5; i < list.Count; i++)
                {
                    var hue = x[i] / Mathf.Max(1e-6f, x[i].maxColorComponent);
                    var hue1 = x1 / Mathf.Max(1e-6f, x1.maxColorComponent);
                    float mi = eRef[i].maxColorComponent;
                    float grow = x[i].maxColorComponent / Mathf.Max(1e-6f, x1.maxColorComponent), want = Mathf.Max(1f, mi) / Mathf.Max(1f, m1);
                    bool ok = Mathf.Abs(hue.r - hue1.r) <= 0.01f && Mathf.Abs(hue.g - hue1.g) <= 0.01f && Mathf.Abs(hue.b - hue1.b) <= 0.01f
                              && Mathf.Abs(grow - want) <= 0.01f * want && x[i].maxColorComponent < 60000f && !float.IsNaN(x[i].r);
                    if (i > 5) ok &= x[i].maxColorComponent > x[i - 1].maxColorComponent;
                    hdrOk &= ok;
                    text.Append($"[{list[i].Name}: game {C(eRef[i])}, linear x {C(x[i])}, hue {C(hue)}, x / x1 {grow:0.###} against {want:0.###}{(ok ? "" : " OFF")}] ");
                }
                Info($"light-g3 emission, {label} ({src.shader.name}): {text}");
                Check($"light-g3 emission, {label}: the test cards glow in the game's frame", shows, text.ToString());
                Check($"light-g3 emission, {label}: below white, the linear buffer encodes back to the game's colour (within 1/255)", ldrOk && shows, text.ToString());
                Check($"light-g3 emission, {label}: above white, the hue in the buffer stays as the multiplier grows, and the light grows as the multiplier", hdrOk && shows, text.ToString());
            }
            finally { LightSet("Linear", false); LightSet("LinearDebug", 0); G3Teardown(); }
        }

        private GameObject G3EmissiveCard(Material src, bool wobbly, Vector3 pos, Vector3 n, Color colour, float strength)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Quad);
            go.name = "GraphicsOverhaulSelfTest g3 emitter";
            UnityEngine.Object.Destroy(go.GetComponent<Collider>());
            go.transform.position = pos;
            go.transform.rotation = Quaternion.LookRotation(-n);
            go.transform.localScale = new Vector3(1.2f, 0.45f, 1f);
            var mat = new Material(src);
            var white = Texture2D.whiteTexture;
            foreach (var t in new[] { "_MainTexture", "_MainTex", "_EmissionMap" }) if (mat.HasProperty(t)) mat.SetTexture(t, white);
            if (wobbly)
            {
                if (mat.HasProperty("_EmmissionStrength")) { mat.SetColor("_EmissiveColour", colour); mat.SetFloat("_EmmissionStrength", strength); }
                else mat.SetColor("_EmissiveColour", colour * strength);
            }
            else
            {
                mat.SetColor("_EmissionColor", colour * strength);
            }
            var mr = go.GetComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            _g3Objects.Add(go);
            return go;
        }

        // ---- 5. a real LampPost, and the village ----

        private IEnumerator G3LampPost()
        {
            var t = HarmonyLib.AccessTools.TypeByName("LampPost");
            var field = t == null ? null : HarmonyLib.AccessTools.Field(t, "light");
            if (field == null) { Check("light-g3 lamp post: the LampPost type and its light field", false); yield break; }
            yield return SetTimeAndWait(270f);
            var stand = IslandSpots[0].Stand;
            yield return MoveTo(stand);
            yield return G3Wait(3f);
            var lamp = UnityEngine.Object.FindObjectsOfType(t).Cast<Component>()
                .Select(p => field.GetValue(p) as Light)
                .Where(l => l && l.isActiveAndEnabled && l.type != LightType.Directional)
                .OrderBy(l => (l.transform.position - stand).sqrMagnitude).FirstOrDefault();
            Check("light-g3 lamp post: a LampPost's light is on at night near the village", lamp, lamp ? "" : "none found");
            if (!lamp) yield break;
            var lp = lamp.transform.position;
            var dir = new Vector3(stand.x - lp.x, 0f, stand.z - lp.z);
            dir = dir.sqrMagnitude < 1f ? Vector3.forward : dir.normalized;
            var side = Vector3.Cross(Vector3.up, dir).normalized;
            var ground = new List<(float Rho, Vector3 P)>();
            foreach (var rho in new[] { 1f, 1.5f, 2f, 3f, 4f, 5f, 6f, 7f, 8f, 10f, 12f })
                if (Physics.Raycast(lp + dir * rho + Vector3.up, Vector3.down, out var hit, 40f, ~0, QueryTriggerInteraction.Ignore))
                    ground.Add((rho, hit.point));
            if (ground.Count < 3) { Check("light-g3 lamp post: the ground under it is found", false, $"{ground.Count} points"); yield break; }
            float height = lp.y - ground[0].P.y;
            var mid = ground[ground.Count / 2].P;
            float lampI = lamp.intensity;
            try
            {
                yield return Pin(mid + side * 9f + Vector3.up * 8f - dir * 2f, mid - dir * 1.5f);
                yield return Frames(20);
                var cam = G1Cam();
                int w = cam.pixelWidth, h = cam.pixelHeight;
                Vector2 Px(Vector3 p) { var s = cam.WorldToScreenPoint(p); return new Vector2(s.x, s.y); }
                // Raw: the lamp's own light per form (on minus off), no specular.
                LightSet("Linear", true); LightSet("LinearDebug", G3Raw | G3NoSpec);
                yield return Frames(10);
                if (!G3Runs(cam, "lamp post")) yield break;
                Color[] off = null;
                var forms = new Color[3][];
                lamp.intensity = 0f; yield return Frames(5);
                Info($"light-g3 lamp post: intensity now {lamp.intensity} (0 set), enabled {lamp.enabled}, active {lamp.isActiveAndEnabled}");   // the game's DynamicLight manager sets enabled itself, and a culling mask doesn't take a spot out
                yield return G3Grab(cam, CameraEvent.AfterLighting, r => off = r == null ? null : ground.Select(g => G1At(r, w, h, Px(g.P), 1)).ToArray());
                lamp.intensity = lampI;
                for (int m = 0; m < 3; m++)
                {
                    LightSet("LampFalloff", m); yield return Frames(5);
                    int mm = m;
                    yield return G3Grab(cam, CameraEvent.AfterLighting, r => forms[mm] = r == null ? null : ground.Select(g => G1At(r, w, h, Px(g.P), 1)).ToArray());
                }
                LightSet("LinearDebug", 0);
                var screen = new float[4][];
                for (int m = -1; m < 3; m++)
                {
                    LightSet("Linear", m >= 0); LightSet("LampFalloff", Mathf.Max(0, m));
                    yield return Frames(10);
                    Texture2D shot = null;
                    yield return Capture(tx => shot = tx);
                    screen[m + 1] = ground.Select(g => Lum(BoxMean(shot, Px(g.P), 2))).ToArray();
                    UnityEngine.Object.Destroy(shot);
                    yield return Shot($"g3-lamppost-{(m < 0 ? "gamma" : G3Forms[m])}");
                }
                LightSet("Linear", false); LightSet("LampFalloff", 0);
                bool read = off != null && forms.All(f => f != null);
                var text = new StringBuilder();
                bool finite = read;
                for (int i = 0; read && i < ground.Count; i++)
                {
                    var g = ground[i];
                    var toL = lp - g.P;
                    float nl = Mathf.Max(0f, toL.normalized.y);   // against straight up: the ground's own normal isn't known here
                    text.Append($"[rho {g.Rho} m, raw off {C(off[i])}, on {C(forms[0][i])}, d {toL.magnitude:0.#} m, n.l(up) {nl:0.##}: lamp x unity {Lum(forms[0][i] - off[i]):0.####}, game {Lum(forms[1][i] - off[i]):0.####}, " +
                                $"smooth {Lum(forms[2][i] - off[i]):0.####}; screen gamma {screen[0][i]:0.###}, unity {screen[1][i]:0.###}, game {screen[2][i]:0.###}, smooth {screen[3][i]:0.###}] ");
                    for (int m = 0; m < 3; m++) finite &= !float.IsNaN(forms[m][i].r) && forms[m][i].maxColorComponent < 60000f;
                }
                Info($"light-g3 lamp post: {lamp.type} light '{lamp.name}' at {lp}, {height:0.##} m over the ground, colour {C(lamp.color)} x {lamp.intensity:0.##}, range {lamp.range:0.#} m, " +
                     $"shadows {lamp.shadows}, cookie {(lamp.cookie ? lamp.cookie.name : "none")}; {text}");
                bool lit = read && Enumerable.Range(0, ground.Count).Any(i => Lum(forms[0][i] - off[i]) > 1e-3f);
                Check("light-g3 lamp post: its light shows on the ground (it could be switched off)", lit, text.ToString());
                Check("light-g3 lamp post: its pool is read in every form, finite", finite, text.ToString());

                // The village at night, each way.
                yield return Pin(IslandSpots[0].Eye, IslandSpots[0].Look);
                for (int m = -1; m < 3; m++)
                {
                    LightSet("Linear", m >= 0); LightSet("LampFalloff", Mathf.Max(0, m));
                    yield return Frames(15);
                    yield return Shot($"g3-village-night-{(m < 0 ? "gamma" : G3Forms[m])}");
                }
            }
            finally { if (lamp) lamp.intensity = lampI; LightSet("Linear", false); LightSet("LinearDebug", 0); LightSet("LampFalloff", 0); G3Teardown(); }
        }
    }
}
