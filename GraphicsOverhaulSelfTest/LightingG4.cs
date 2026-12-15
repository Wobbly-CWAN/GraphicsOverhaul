// Graphics Overhaul self-test, mode light-g4: step 1g's option (B), step 4 (strategy.md): the encode's tail above white and
// the mod's bloom volume, which runs on the linear path only. Mechanics: the numbers are starting values, tuned later.
//   0. the threshold maths: what PPv2 makes of the mod's threshold and clamp (it makes them linear) is the frame value wanted;
//   1. the tail in the frame: at night, emissive cards (an HDR colour x 1 to 64, a window) before a dark backdrop; x read raw
//      at AfterLighting; the frame before post-processing (AfterSkybox) with the bloom on is the encode with the tail (within
//      1/255 + 0.3%), with it off 1b's curve; above the knee over 1 and growing, under it unchanged;
//   2. the bloom shows where it runs and nowhere else: a ring round the brightest card brighter on screen with the bloom on;
//      with linear lighting off (the game's gamma lighting) the camera's post-processing has no bloom, and the ring round the
//      brightest card is the same with the bloom setting on and off (a whole-screen compare catches falling holiday snow);
//   3. a forward emissive (an unlit material: no encode, no tail) beside a deferred one of the same colour: their halos;
//   4. the share of the frame over the bloom's start: the village at noon, with the sun 6 degrees up and just set, and toward
//      the low sun; clear, scattered cumulus and a packed sky (the clouds' own tail, Puffs.shader); the snow mountain at noon;
//   5. shots, bloom off and on: the night village, the sun a few degrees up (the time searched).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using BepInEx.Configuration;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private object _g4Bloom;
        private ConfigEntryBase _g4BloomQ;

        private void G4Bloom(bool on) => _g4BloomQ.SetSerializedValue(on ? "High" : "Off");
        private float G4Encode(float x, bool tail) => (float)_g4Bloom.GetType().GetMethod("Encode").Invoke(_g4Bloom, new object[] { x, tail });
        private float G4Field(string f) => (float)_g4Bloom.GetType().GetField(f).GetValue(_g4Bloom);
        private float G4Prop(string p) => (float)_g4Bloom.GetType().GetProperty(p).GetValue(_g4Bloom);
        private static string G4Layer(Camera c, out bool bloomOn)
        {
            bloomOn = false;
            var layer = c ? c.GetComponent<PostProcessLayer>() : null;
            if (!layer) return "no PostProcessLayer";
            var b = layer.GetSettings<UnityEngine.Rendering.PostProcessing.Bloom>();
            if (b == null) return "no bloom in the blended settings";
            bloomOn = b.enabled.value && b.intensity.value > 0f;
            return $"blended bloom: enabled {b.enabled.value}, intensity {b.intensity.value:0.##}, threshold {b.threshold.value:0.###}, clamp {b.clamp.value:0.###}";
        }

        private bool G4On(Camera c) => (bool)_g4Bloom.GetType().GetMethod("Ran").Invoke(_g4Bloom, new object[] { c });

        private IEnumerator LightG4()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            _ao1c = ModField("_ao");
            _g4Bloom = ModField("_bloom");
            _g4BloomQ = ModConfig("Lighting", "Bloom");
            var cloudsOn = ModConfig("Clouds", "Enabled");
            var lightOn = ModConfig("Lighting", "Enabled");
            var aoQ = ModConfig("Lighting", "AmbientOcclusion");
            bool loaded = _skyMode != null && clouds != null && _light1d != null && _ao1c != null && _g4Bloom != null && _g4BloomQ != null
                          && cloudsOn != null && lightOn != null && aoQ != null;
            Check("light-g4: the mod is loaded with its lighting, the linear switch and the bloom", loaded);
            if (!loaded) yield break;
            string modeWas = _skyMode.GetSerializedValue(), cloudsWas = cloudsOn.GetSerializedValue(), lightWas = lightOn.GetSerializedValue(),
                   aoWas = aoQ.GetSerializedValue(), bloomWas = _g4BloomQ.GetSerializedValue();
            _restore.Add(() =>
            {
                LightSet("Linear", false); LightSet("LinearDebug", 0);
                AoForce(-1f);
                _skyMode.SetSerializedValue(modeWas); cloudsOn.SetSerializedValue(cloudsWas); lightOn.SetSerializedValue(lightWas);
                aoQ.SetSerializedValue(aoWas); _g4BloomQ.SetSerializedValue(bloomWas);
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
            G4Bloom(true);

            LightSet("Linear", true);
            yield return SetTimeAndWait(90f);
            yield return MoveTo(IslandSpots[0].Stand);
            yield return Pin(IslandSpots[0].Eye, IslandSpots[0].Look);
            yield return Frames(30);
            var cam = G1Cam();
            bool on = cam && G1On(cam), bloomOn = on && G4On(cam);
            string layerOn = G4Layer(cam, out bool layerBloomOn);
            Check("light-g4: the linear path and the bloom run on player 1's camera outdoors, and its post-processing has the bloom",
                  on && bloomOn && layerBloomOn, cam ? $"bloom {bloomOn}; {layerOn}; {G1Why(cam)}" : "no camera");
            LightSet("Linear", false);
            yield return Frames(10);
            string layerOff = G4Layer(cam, out bool layerBloomOff);
            Check("light-g4: under the game's gamma lighting the bloom doesn't run, and the camera's post-processing has none", cam && !G4On(cam) && !layerBloomOff, layerOff);
            Unpin();
            if (!on) yield break;

            G4Thresholds();
            yield return Guard("light-g4 cards", G4Cards(), 600f);
            yield return Guard("light-g4 forward", G4Forward(), 400f);
            yield return Guard("light-g4 sky", G4Noon(), 1500f);
            yield return Guard("light-g4 shots", G4Shots(), 400f);
        }

        // ---- 0. the threshold maths ----
        private void G4Thresholds()
        {
            float t = G4Prop("ThresholdParam"), knee = G4Field("Knee"), start = G4Field("Start"), cp = G4Prop("ClampParam"), clamp = G4Field("Clamp");
            float lt = Mathf.GammaToLinearSpace(t);
            float bottom = lt - (lt * knee + 1e-5f);   // BloomRenderer: knee = lthresh x softKnee + 1e-5, the curve from lthresh - knee
            float lc = Mathf.GammaToLinearSpace(cp);
            string text = $"threshold {t:0.####} made linear {lt:0.####}, soft knee {knee}: bloom from {bottom:0.####} (wanted {start}); clamp {cp:0.####} made linear {lc:0.###} (wanted {clamp})";
            Info($"light-g4 thresholds: {text}");
            Check("light-g4: PPv2 starts the bloom at the frame value wanted, and caps it where wanted (within 0.1%)",
                  Mathf.Abs(bottom - start) <= 1e-3f * start && Mathf.Abs(lc - clamp) <= 1e-3f * clamp, text);
        }

        private static float G4Ring(Texture2D shot, Vector2 c, float hw, float hh, float d)
        {
            // The mean luminance on a rectangle d pixels outside a card's edges.
            float sum = 0f; int n = 0;
            for (int i = 0; i < 32; i++)
            {
                float u = (i + 0.5f) / 32f;
                foreach (var p in new[]
                         {
                             new Vector2(c.x - hw - d + u * 2f * (hw + d), c.y + hh + d), new Vector2(c.x - hw - d + u * 2f * (hw + d), c.y - hh - d),
                             new Vector2(c.x - hw - d, c.y - hh - d + u * 2f * (hh + d)), new Vector2(c.x + hw + d, c.y - hh - d + u * 2f * (hh + d)),
                         })
                {
                    int x = Mathf.Clamp((int)p.x, 0, shot.width - 1), y = Mathf.Clamp((int)p.y, 0, shot.height - 1);
                    sum += Lum(shot.GetPixel(x, y)); n++;
                }
            }
            return sum / n;
        }

        private static Material G4Standard()
        {
            var mats = Resources.FindObjectsOfTypeAll<Material>();
            return mats.FirstOrDefault(m => m && m.shader && m.shader.name == "Standard" && m.IsKeywordEnabled("_EMISSION"));
        }

        // ---- 1 and 2. the tail in the frame, and where the bloom shows ----
        private IEnumerator G4Cards()
        {
            var std = G4Standard();
            Check("light-g4 cards: a Standard material with emission to clone", std, std ? std.name : "none loaded");
            if (!std) yield break;
            var shader = Shader.Find("WobblyLife/Default/WobblyDiffuseTexture");
            try
            {
                yield return SetTimeAndWait(270f);
                var c = G3RigCentre;
                yield return MoveTo(IslandSpots[0].Stand);
                yield return Pin(c + Vector3.up * 2f - Vector3.forward * 8f, c + Vector3.up * 2f);
                yield return Frames(20);
                var cam = G1Cam();
                var tr = cam.transform;
                G3Plane(shader, tr.position + tr.forward * 11f, -tr.forward, 16f, new Color(0.2f, 0.2f, 0.2f));
                var hdr = new Color(1f, 0.5f, 0.1f);
                var list = new List<G3Emitter>
                {
                    new G3Emitter { Name = "window", Colour = new Color(0.96f, 0.96f, 0.85f), Strength = 1f },
                    new G3Emitter { Name = "hdr x1", Colour = hdr, Strength = 1f },
                    new G3Emitter { Name = "hdr x4", Colour = hdr, Strength = 4f },
                    new G3Emitter { Name = "hdr x16", Colour = hdr, Strength = 16f },
                    new G3Emitter { Name = "hdr x64", Colour = hdr, Strength = 64f },
                };
                for (int i = 0; i < list.Count; i++)
                {
                    list[i].Pos = tr.position + tr.forward * 8f + tr.right * (i * 1.9f - 3.8f);
                    list[i].Card = G3EmissiveCard(std, false, list[i].Pos, -tr.forward, list[i].Colour, list[i].Strength);
                }
                yield return Frames(20);
                int w = cam.pixelWidth, h = cam.pixelHeight;
                Vector2 Px(Vector3 p) { var s = cam.WorldToScreenPoint(p); return new Vector2(s.x, s.y); }
                Color[] At(Color[] px) => px == null ? null : list.Select(e => G1At(px, w, h, Px(e.Pos), 2)).ToArray();

                Color[] x = null, fOn = null, fOff = null;
                LightSet("Linear", true); LightSet("LinearDebug", G3Raw | G3NoSpec);
                yield return Frames(10);
                if (!G3Runs(cam, "light-g4 cards")) yield break;
                yield return G3Grab(cam, CameraEvent.AfterLighting, r => x = At(r));
                LightSet("LinearDebug", G3NoSpec);
                G4Bloom(true);
                yield return Frames(10);
                yield return G3Grab(cam, CameraEvent.AfterSkybox, r => fOn = At(r));
                G4Bloom(false);
                yield return Frames(10);
                yield return G3Grab(cam, CameraEvent.AfterSkybox, r => fOff = At(r));
                if (x == null || fOn == null || fOff == null) { Check("light-g4 cards: the three frames are read", false); yield break; }

                var text = new StringBuilder();
                bool match = true, over = true;
                float kneeX = G4Field("TailKnee");
                for (int i = 0; i < list.Count; i++)
                {
                    bool ok = true;
                    for (int ch = 0; ch < 3; ch++)
                    {
                        float wantOn = G4Encode(x[i][ch], true), wantOff = G4Encode(x[i][ch], false);
                        ok &= Mathf.Abs(fOn[i][ch] - wantOn) <= 1f / 255f + 0.003f * wantOn && Mathf.Abs(fOff[i][ch] - wantOff) <= 1f / 255f + 0.003f * wantOff;
                    }
                    match &= ok;
                    if (x[i].maxColorComponent > kneeX * 1.5f) over &= fOn[i].maxColorComponent > 1f && fOff[i].maxColorComponent <= 1f + 1e-3f;
                    if (i > 1) over &= fOn[i].maxColorComponent > fOn[i - 1].maxColorComponent;
                    text.Append($"[{list[i].Name}: x {C(x[i])}, frame with the tail {C(fOn[i])} (want {G4Encode(x[i].r, true):0.###}, {G4Encode(x[i].g, true):0.###}, {G4Encode(x[i].b, true):0.###}), " +
                                $"without {C(fOff[i])}{(ok ? "" : " OFF")}] ");
                }
                Info($"light-g4 cards: knee x {kneeX}: {text}");
                Check("light-g4 cards: the frame is the encode with the tail with the bloom on, 1b's curve with it off (within 1/255 + 0.3%)", match, text.ToString());
                Check("light-g4 cards: above the knee the frame passes white with the tail and grows with the light; without it, it stays under", over, text.ToString());

                // 2. On screen: the halo round the brightest card, and nothing under the gamma lighting.
                LightSet("LinearDebug", 0);
                var big = list[list.Count - 1];
                var bp = Px(big.Pos);
                float hw = 0.6f / (8f * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad)) * h * 0.5f, hh = hw * 0.45f / 1.2f;
                var shots = new Dictionary<string, Texture2D>();
                foreach (var (linear, bloom, name) in new[] { (true, false, "linear"), (true, true, "linear-bloom"), (false, false, "gamma"), (false, true, "gamma-bloom-setting") })
                {
                    LightSet("Linear", linear); G4Bloom(bloom);
                    yield return Frames(15);
                    Texture2D t = null;
                    yield return Capture(tex => t = tex);
                    shots[name] = t;
                    yield return Shot($"g4-cards-{name}");
                }
                var ringText = new StringBuilder();
                bool halo = true;
                foreach (float d in new[] { 8f, 16f, 32f, 64f })
                {
                    float off = G4Ring(shots["linear"], bp, hw, hh, d), onv = G4Ring(shots["linear-bloom"], bp, hw, hh, d);
                    ringText.Append($"[{d} px: off {off:0.###}, on {onv:0.###}] ");
                    if (d <= 16f) halo &= onv - off > 3f / 255f;
                }
                Info($"light-g4 halo round the x64 card (half size {hw:0} x {hh:0} px): {ringText}");
                Check("light-g4: on the linear path the bloom shows round the brightest card (a ring 8 and 16 px out brighter by over 3/255)", halo, ringText.ToString());
                // The gamma path: the ring round the brightest card, bloom setting on against off.
                var gText = new StringBuilder();
                bool same = true;
                foreach (float d in new[] { 8f, 16f, 32f })
                {
                    float a = G4Ring(shots["gamma"], bp, hw, hh, d), b = G4Ring(shots["gamma-bloom-setting"], bp, hw, hh, d);
                    gText.Append($"[{d} px: setting off {a:0.###}, on {b:0.###}] ");
                    same &= Mathf.Abs(a - b) <= 1f / 255f;
                }
                Info($"light-g4 gamma path, the ring round the x64 card: {gText}");
                Check("light-g4: under the game's gamma lighting the bloom setting changes nothing round the brightest card (within 1/255)", same, gText.ToString());
                foreach (var t in shots.Values) if (t) UnityEngine.Object.Destroy(t);
            }
            finally { LightSet("Linear", false); LightSet("LinearDebug", 0); G4Bloom(true); G3Teardown(); }
        }

        // ---- 3. a forward emissive beside a deferred one ----
        private IEnumerator G4Forward()
        {
            var std = G4Standard();
            var mats = Resources.FindObjectsOfTypeAll<Material>();
            // An unlit shader that adds its colour (not a decal that multiplies): the particle ones first.
            Material Pick(string name) => mats.FirstOrDefault(m => m && m.shader && m.shader.name == name && m.HasProperty("_Color"));
            var unlit = Pick("Particles/Standard Unlit") ?? Pick("WobblyLife/Default/WobblyParticleUnlitEmmisive")
                        ?? mats.FirstOrDefault(m => m && m.shader && m.shader.name.Contains("Unlit") && !m.shader.name.Contains("Multiply") && m.HasProperty("_Color"));
            Info($"light-g4 forward: unlit materials loaded: {string.Join(", ", mats.Where(m => m && m.shader && m.shader.name.Contains("Unlit")).GroupBy(m => m.shader.name).Select(g => $"{g.Key} {g.Count()}"))}");
            if (!std || !unlit) { Info("light-g4 forward: no Standard emissive or no unlit material with a colour loaded; skipped"); yield break; }
            var shader = Shader.Find("WobblyLife/Default/WobblyDiffuseTexture");
            try
            {
                yield return SetTimeAndWait(270f);
                var c = G3RigCentre;
                yield return MoveTo(IslandSpots[0].Stand);
                yield return Pin(c + Vector3.up * 2f - Vector3.forward * 8f, c + Vector3.up * 2f);
                yield return Frames(20);
                var cam = G1Cam();
                var tr = cam.transform;
                G3Plane(shader, tr.position + tr.forward * 11f, -tr.forward, 16f, new Color(0.2f, 0.2f, 0.2f));
                var colour = new Color(1f, 0.5f, 0.1f) * 64f;
                var dPos = tr.position + tr.forward * 8f - tr.right * 2.2f;
                var fPos = tr.position + tr.forward * 8f + tr.right * 2.2f;
                G3EmissiveCard(std, false, dPos, -tr.forward, new Color(1f, 0.5f, 0.1f), 64f);
                var fwd = GameObject.CreatePrimitive(PrimitiveType.Quad);
                fwd.name = "GraphicsOverhaulSelfTest g4 forward emitter";
                UnityEngine.Object.Destroy(fwd.GetComponent<Collider>());
                fwd.transform.position = fPos;
                fwd.transform.rotation = Quaternion.LookRotation(tr.forward);
                fwd.transform.localScale = new Vector3(1.2f, 0.45f, 1f);
                var fm = new Material(unlit);
                foreach (var t in new[] { "_MainTex", "_MainTexture" }) if (fm.HasProperty(t)) fm.SetTexture(t, Texture2D.whiteTexture);
                fm.SetColor("_Color", new Color(colour.r, colour.g, colour.b, 1f));
                if (fm.HasProperty("_EmissionColor")) fm.SetColor("_EmissionColor", Color.black);
                var mr = fwd.GetComponent<MeshRenderer>();
                mr.sharedMaterial = fm;
                mr.shadowCastingMode = ShadowCastingMode.Off;
                _g3Objects.Add(fwd);
                LightSet("Linear", true); LightSet("LinearDebug", 0);
                yield return Frames(20);
                if (!G3Runs(cam, "light-g4 forward")) yield break;
                Color[] fr = null;
                yield return G3Grab(cam, CameraEvent.AfterForwardAlpha, r => fr = r);
                if (fr != null)
                {
                    Vector2 P(Vector3 q) { var sp = cam.WorldToScreenPoint(q); return new Vector2(sp.x, sp.y); }
                    Info($"light-g4 forward: the frame before post-processing, deferred card {C(G1At(fr, cam.pixelWidth, cam.pixelHeight, P(dPos), 2))}, " +
                         $"forward card {C(G1At(fr, cam.pixelWidth, cam.pixelHeight, P(fPos), 2))}");
                }
                Vector2 Px(Vector3 p) { var s = cam.WorldToScreenPoint(p); return new Vector2(s.x, s.y); }
                float hw = 0.6f / (8f * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad)) * cam.pixelHeight * 0.5f, hh = hw * 0.45f / 1.2f;
                Texture2D off = null, onT = null;
                G4Bloom(false); yield return Frames(15); yield return Capture(t => off = t); yield return Shot("g4-forward-linear");
                G4Bloom(true); yield return Frames(15); yield return Capture(t => onT = t); yield return Shot("g4-forward-linear-bloom");
                var text = new StringBuilder();
                float dSum = 0f, fSum = 0f;
                foreach (float d in new[] { 8f, 16f, 32f, 64f })
                {
                    float dh = G4Ring(onT, Px(dPos), hw, hh, d) - G4Ring(off, Px(dPos), hw, hh, d);
                    float fh = G4Ring(onT, Px(fPos), hw, hh, d) - G4Ring(off, Px(fPos), hw, hh, d);
                    dSum += dh; fSum += fh;
                    text.Append($"[{d} px: deferred +{dh:0.###}, forward +{fh:0.###}] ");
                }
                Info($"light-g4 forward ({unlit.name}, {unlit.shader.name}, queue {unlit.renderQueue}) against deferred (Standard), both x64: {text}ratio forward / deferred {fSum / Mathf.Max(1e-4f, dSum):0.##} (clamp {G4Field("Clamp")})");
                Check("light-g4 forward: both a forward and a deferred emissive bloom", dSum > 3f / 255f && fSum > 3f / 255f, text.ToString());
                if (off) UnityEngine.Object.Destroy(off);
                if (onT) UnityEngine.Object.Destroy(onT);
            }
            finally { LightSet("Linear", false); LightSet("LinearDebug", 0); G4Bloom(true); G3Teardown(); }
        }

        // ---- 4. what passes the bloom's start: noon, the sun 6 degrees up and just set; clear, scattered cumulus, packed ----
        private static readonly float[] G4Scattered = { 0.38f, 1.05f, 1.0f, 0f, 0f };
        private static readonly float[] G4Packed = { 0.6f, 1.05f, 0.8f, 0f, 0.9f };

        /// <summary>The first time from 150 on (toward evening, 2 at a time) with the sun under an elevation, and the way to it.</summary>
        private IEnumerator G4SunTime(float under, Action<float, float, Vector3> done)
        {
            for (float t = 150f; t <= 210f; t += 2f)
            {
                yield return SetTimeAndWait(t);
                var sun = ModTime.Sun;
                if (!sun) break;
                var toSun = -sun.transform.forward;
                float elev = Mathf.Asin(Mathf.Clamp(toSun.y, -1f, 1f)) * Mathf.Rad2Deg;
                if (elev < under) { done(t, elev, toSun); yield break; }
            }
            done(-1f, 90f, Vector3.zero);
        }

        private IEnumerator G4Noon()
        {
            var clouds = ModField("_clouds");
            try
            {
                var moods = new (string Name, float[] M)[] { ("clear", G1Clear), ("scattered", G4Scattered), ("packed", G4Packed) };
                float tLow = -1f, eLow = 0f, tSet = -1f, eSet = 0f;
                Vector3 dLow = Vector3.zero, dSet = Vector3.zero;
                yield return G4SunTime(8f, (t, e, d) => { tLow = t; eLow = e; dLow = d; });
                yield return G4SunTime(-1f, (t, e, d) => { tSet = t; eSet = e; dSet = d; });
                Info($"light-g4 sky: the sun {eLow:0.#} degrees up at {tLow}, {eSet:0.#} at {tSet}");
                var cases = new List<(string View, Vector3 Stand, Vector3 Eye, Vector3 Look, float Time, bool SunView)>
                {
                    ("village-noon", IslandSpots[0].Stand, IslandSpots[0].Eye, IslandSpots[0].Look, 90f, false),
                    ("snow-mountain-noon", IslandSpots[4].Stand, IslandSpots[4].Eye, IslandSpots[4].Look, 90f, false),
                };
                if (tLow > 0f)
                {
                    cases.Add(("village-low-sun", IslandSpots[0].Stand, IslandSpots[0].Eye, IslandSpots[0].Look, tLow, false));
                    var flat = new Vector3(dLow.x, Mathf.Max(dLow.y, 0.05f), dLow.z).normalized;
                    cases.Add(("toward-low-sun", IslandSpots[0].Stand, IslandSpots[0].Eye, IslandSpots[0].Eye + flat * 100f, tLow, true));
                }
                if (tSet > 0f)
                {
                    cases.Add(("village-sun-set", IslandSpots[0].Stand, IslandSpots[0].Eye, IslandSpots[0].Look, tSet, false));
                    var flat = new Vector3(dSet.x, 0.05f, dSet.z).normalized;
                    cases.Add(("toward-sun-set", IslandSpots[0].Stand, IslandSpots[0].Eye, IslandSpots[0].Eye + flat * 100f, tSet, true));
                }
                float start = G4Field("Start"), knee = G4Field("Knee"), clampAt = G4Field("Clamp");
                // PPv2's prefilter (Bloom.shader, QuadraticThreshold), in the units it compares in: the threshold Start / (1 - Knee),
                // its soft knee from Start; what one pixel of brightness br hands the bloom.
                float thr = start / (1f - knee), kn = thr * knee;
                float Pick(float br)
                {
                    br = Mathf.Min(br, clampAt);
                    float rq = Mathf.Clamp(br - (thr - kn), 0f, 2f * kn);
                    return Mathf.Max(0.25f / kn * rq * rq, br - thr);
                }
                foreach (var cs in cases)
                {
                    yield return SetTimeAndWait(cs.Time);
                    yield return MoveTo(cs.Stand);
                    yield return Pin(cs.Eye, cs.Look);
                    foreach (var md in moods)
                    {
                        if (cs.View == "snow-mountain-noon" && md.Name != "clear") continue;
                        Force(clouds, md.M);
                        LightSet("Linear", true); LightSet("LinearDebug", 0); G4Bloom(true);
                        yield return Frames(md.M == G1Clear ? 30 : 90);   // the clouds blend toward a forced mood
                        var cam = G1Cam();
                        if (!G3Runs(cam, $"light-g4 {cs.View} {md.Name}")) continue;
                        Color[] f = null;
                        yield return G3Grab(cam, CameraEvent.AfterSkybox, r => f = r);
                        if (f == null) { Check($"light-g4 {cs.View}, {md.Name}: the frame is read", false); continue; }
                        var m = f.Select(p => p.maxColorComponent).OrderBy(v => v).ToArray();
                        int over = m.Count(v => v > start);
                        // Where it passes: the top, middle and bottom thirds of the screen (sky, horizon, ground for a level view).
                        int w = cam.pixelWidth, h = cam.pixelHeight;
                        int[] third = new int[3];
                        for (int k = 0; k < f.Length; k++) if (f[k].maxColorComponent > start) third[Mathf.Clamp(k / w * 3 / h, 0, 2)]++;
                        float share = (float)over / m.Length;
                        double picked = 0; foreach (var v in m) picked += Pick(v);
                        float e = (float)(picked / m.Length), limit = cs.SunView ? 0.005f : 0.001f;
                        string text = $"the bloom picks up {e:0.######} of the frame's brightness (as {e:P3} of it at full strength); " +
                                      $"{over} of {m.Length} pixels over {start} ({share:P2}; by thirds from the bottom {third[0]}, {third[1]}, {third[2]}); " +
                                      $"the 99th percentile {m[(int)(m.Length * 0.99f)]:0.###}, 99.9th {m[(int)(m.Length * 0.999f)]:0.###}, max {m[m.Length - 1]:0.###}";
                        Info($"light-g4 {cs.View}, {md.Name}: {text}");
                        Check($"light-g4 {cs.View}, {md.Name}: the bloom picks up under {limit:P1} of the frame at full strength", e < limit, text);
                        yield return Shot($"g4-sky-{cs.View}-{md.Name}-linear-bloom");
                        if (cs.SunView || md.Name == "clear")
                        {
                            G4Bloom(false);
                            yield return Frames(10);
                            yield return Shot($"g4-sky-{cs.View}-{md.Name}-linear");
                            LightSet("Linear", false);
                            yield return Frames(10);
                            yield return Shot($"g4-sky-{cs.View}-{md.Name}-gamma");
                        }
                    }
                }
            }
            finally { LightSet("Linear", false); G4Bloom(true); Force(clouds, G1Clear); Unpin(); }
        }

        // ---- 5. shots: the night village, the sun low ----
        private IEnumerator G4Shots()
        {
            try
            {
                yield return SetTimeAndWait(270f);
                yield return MoveTo(IslandSpots[0].Stand);
                yield return Pin(IslandSpots[0].Eye, IslandSpots[0].Look);
                foreach (var (linear, bloom, name) in new[] { (false, false, "gamma"), (true, false, "linear"), (true, true, "linear-bloom") })
                {
                    LightSet("Linear", linear); G4Bloom(bloom);
                    yield return Frames(20);
                    yield return Shot($"g4-village-night-{name}");
                }
                // The sun a few degrees up: from noon (90) toward evening until it's under 8 degrees.
                var toSun = Vector3.zero;
                float when = -1f, elev = 90f;
                for (float t = 150f; t <= 200f; t += 3f)
                {
                    yield return SetTimeAndWait(t);
                    var sun = ModTime.Sun;
                    if (!sun) break;
                    toSun = -sun.transform.forward;
                    elev = Mathf.Asin(Mathf.Clamp(toSun.y, -1f, 1f)) * Mathf.Rad2Deg;
                    if (elev < 8f) { when = t; break; }
                }
                Info($"light-g4 shots: the sun {elev:0.#} degrees up at {when}");
                if (when < 0f || elev < 0f) { Info("light-g4 shots: no low sun found; skipped"); yield break; }
                var eye = IslandSpots[0].Eye;
                yield return Pin(eye, eye + toSun * 100f);
                foreach (var (linear, bloom, name) in new[] { (false, false, "gamma"), (true, false, "linear"), (true, true, "linear-bloom") })
                {
                    LightSet("Linear", linear); G4Bloom(bloom);
                    yield return Frames(20);
                    yield return Shot($"g4-sun-low-{name}");
                }
            }
            finally { LightSet("Linear", false); G4Bloom(true); Unpin(); }
        }
    }
}
