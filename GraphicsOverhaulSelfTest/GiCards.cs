// Graphics Overhaul self-test, mode gi-cards: the screen-space GI's bounce measured against the physical value. A white wall
// (3 x 2 m) stands with its front turned 8 degrees away from the sun (no direct light on it) beside a sunlit red floor (3 x 3 m)
// in front of it, both floating 25 m over the village in the morning (time 60, the sun 60 degrees up) so nothing else lights or shades them. The light buffer is read
// in linear (after the GI, before the wet reflections and the encode) with the GI Off and adding only its bounce (Debug 1) at
// each level. At points up the wall's front the bounce's red is compared with the physical one: the wall's albedo x the view
// factor to the floor's lit part (integrated) x the floor's measured radiance. Checks: the wall turns red (the bounce's red
// over three times its green), and at Medium the bounce is within a factor 2.5 of the physical value. Pictures Off, Medium
// net and Ultra net, for the owner.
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
        private IEnumerator GiCards()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            _ao1c = ModField("_ao");
            var gi = ModField("_ssgi");
            var lightOn = ModConfig("Lighting", "Enabled");
            var aoQ = ModConfig("Lighting", "AmbientOcclusion");
            var giQ = ModConfig("Lighting", "ScreenSpaceGI");
            var fDebug = gi?.GetType().GetField("Debug");
            var meter = ModField("_meter");
            var fSay = meter?.GetType().GetField("Say");
            var snowOn = ModConfig("Weather", "FreshSnow"); var wetOn = ModConfig("Weather", "Wetness");
            var place = Type.GetType("GraphicsOverhaul.PassOrder, GraphicsOverhaul")?.GetMethod("Place");
            var remove = Type.GetType("GraphicsOverhaul.PassOrder, GraphicsOverhaul")?.GetMethod("Remove");
            var shader = Shader.Find("WobblyLife/Default/WobblyDiffuseTexture");
            bool loaded = _skyMode != null && clouds != null && _light1d != null && _ao1c != null && gi != null && lightOn != null && aoQ != null
                          && giQ != null && fDebug != null && fSay != null && snowOn != null && wetOn != null && place != null && remove != null && shader;
            Check("gi-cards: the mod is loaded with its lighting, AO, screen-space GI and pass order; the game's diffuse shader is found", loaded);
            if (!loaded) yield break;

            bool sayWas = (bool)fSay.GetValue(meter);
            string snowWas = snowOn.GetSerializedValue(), wetWas = wetOn.GetSerializedValue();
            string modeWas = _skyMode.GetSerializedValue(), lightWas = lightOn.GetSerializedValue(), aoWas = aoQ.GetSerializedValue(), giWas = giQ.GetSerializedValue();
            float ts0 = Time.timeScale;
            var made = new List<UnityEngine.Object>();
            Camera cam = null;
            CommandBuffer grabCb = null;
            RenderTexture grabRt = null;
            _restore.Add(() =>
            {
                Time.timeScale = ts0;
                if (cam && grabCb != null) remove.Invoke(null, new object[] { cam, CameraEvent.AfterLighting, grabCb });
                grabCb?.Release();
                if (grabRt) { grabRt.Release(); UnityEngine.Object.Destroy(grabRt); }
                foreach (var o in made) if (o) UnityEngine.Object.Destroy(o);
                fDebug.SetValue(gi, 0);
                fSay.SetValue(meter, sayWas);
                snowOn.SetSerializedValue(snowWas); wetOn.SetSerializedValue(wetWas);
                giQ.SetSerializedValue(giWas);
                LightSet("Physical", false); LightSet("Linear", false);
                aoQ.SetSerializedValue(aoWas); lightOn.SetSerializedValue(lightWas); _skyMode.SetSerializedValue(modeWas);
                Force(clouds, null);
            });
            yield return SetMode("Overhaul");
            lightOn.SetSerializedValue("true");
            aoQ.SetSerializedValue("Medium");
            giQ.SetSerializedValue("Off");
            snowOn.SetSerializedValue("false"); wetOn.SetSerializedValue("false");
            fSay.SetValue(meter, false);
            yield return ClearWeather();
            Force(clouds, G1Clear);
            LightSet("Linear", true); LightSet("Physical", true);

            var stand = new Vector3(293, 31, 10);
            yield return MoveTo(stand);
            yield return SetTimeAndWait(60f);   // at 90 (noon) the game's sun stands straight overhead: no side to turn from (gicards-a)
            yield return Wait(2f);

            // The sun: the direction light comes from.
            var sun = ModTime.Sun ? ModTime.Sun : RenderSettings.sun;
            if (!sun) { Check("gi-cards: a sun", false); yield break; }
            Vector3 toSun = -sun.transform.forward;
            float elev = Mathf.Asin(Mathf.Clamp(toSun.y, -1f, 1f)) * Mathf.Rad2Deg;
            var hFlat = new Vector3(toSun.x, 0f, toSun.z);
            if (hFlat.magnitude < 0.05f) { Check("gi-cards: the sun stands to one side (not overhead)", false, $"{elev:0.0} degrees up"); yield break; }
            var hSun = hFlat.normalized;
            // The wall's front: across the sun, turned 8 degrees further away from it, so the sun never reaches it.
            var across = Vector3.Cross(Vector3.up, hSun).normalized;
            var nWall = (Quaternion.AngleAxis(8f, Vector3.up) * across);
            if (Vector3.Dot(nWall, toSun) > 0f) nWall = Quaternion.AngleAxis(-8f, Vector3.up) * across;
            Info($"gi-cards: the sun {elev:0.0} degrees up; the wall's front against the sun: N.L {Vector3.Dot(nWall, toSun):0.000}");
            if (elev < 20f) { Check("gi-cards: the sun is 20 degrees up or more at noon", false, $"{elev:0.0}"); yield break; }

            var basePt = stand + Vector3.up * 25f;             // the wall's foot, floating over the village
            var side = Vector3.Cross(nWall, Vector3.up).normalized;   // along the wall
            const float wallW = 3f, wallH = 2f, floorD = 3f, floorFrom = 0.4f;
            float linWhite = Mathf.Pow(0.8f, 2.2f);
            var red = new Color(0.8f, 0.08f, 0.08f);
            GameObject Box(string name, Vector3 centre, Vector3 size, Quaternion rot, Color c)
            {
                var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
                go.name = "GraphicsOverhaulSelfTest gi-cards " + name;
                UnityEngine.Object.Destroy(go.GetComponent<Collider>());
                go.transform.position = centre; go.transform.rotation = rot; go.transform.localScale = size;
                var tex = new Texture2D(4, 4, TextureFormat.RGBA32, false);
                tex.SetPixels(Enumerable.Repeat(c, 16).ToArray()); tex.Apply();
                var mat = new Material(shader); mat.SetTexture("_MainTexture", tex);
                var mr = go.GetComponent<MeshRenderer>();
                mr.sharedMaterial = mat; mr.shadowCastingMode = ShadowCastingMode.On; mr.receiveShadows = true;
                made.Add(go); made.Add(tex); made.Add(mat);
                return go;
            }
            var rot = Quaternion.LookRotation(nWall, Vector3.up);   // z along the wall's front normal
            Box("wall", basePt + Vector3.up * (wallH / 2f) - nWall * 0.05f, new Vector3(wallW, wallH, 0.1f), rot, new Color(0.8f, 0.8f, 0.8f));
            Box("floor", basePt + nWall * (floorFrom + floorD / 2f) - Vector3.up * 0.025f, new Vector3(wallW, 0.05f, floorD), rot, red);

            // The camera 7 m out in front, 1.6 m up, a little to one side, on the wall's middle.
            var eye = basePt + nWall * 7f + Vector3.up * 1.6f + side * 0.8f;
            var look = basePt + Vector3.up * 0.9f + nWall * 0.8f;
            yield return Pin(eye, look);
            yield return Wait(2f);
            Time.timeScale = 0f;
            cam = ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            if (!cam) { Check("gi-cards: the player's camera", false); yield break; }

            // The linear light buffer after the GI (rank 0), before the wet reflections (10) and the encode (20).
            grabRt = new RenderTexture(cam.pixelWidth, cam.pixelHeight, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear) { name = "gi-cards grab" };
            grabRt.Create();
            grabCb = new CommandBuffer { name = "GraphicsOverhaulSelfTest gi-cards grab" };
            grabCb.Blit(BuiltinRenderTextureType.CameraTarget, grabRt);
            place.Invoke(null, new object[] { cam, CameraEvent.AfterLighting, grabCb, 5 });

            // The points: up the wall's front on its middle, and the floor's middle.
            float[] heights = { 0.25f, 0.5f, 1f, 1.5f };
            var wallPts = heights.Select(y => basePt + Vector3.up * y + nWall * 0.01f).ToArray();
            var floorPt = basePt + nWall * (floorFrom + floorD / 2f) + Vector3.up * 0.01f;

            int flip = -1;   // whether the copy came out upside down: chosen once, by where the floor reads red
            Color[] Read()
            {
                var prev = RenderTexture.active;
                RenderTexture.active = grabRt;
                var t = new Texture2D(grabRt.width, grabRt.height, TextureFormat.RGBAHalf, false, true);
                t.ReadPixels(new Rect(0, 0, grabRt.width, grabRt.height), 0, 0);
                t.Apply();
                RenderTexture.active = prev;
                var pts = wallPts.Concat(new[] { floorPt }).ToArray();
                Color At(Vector3 w, bool flipped)
                {
                    var sp = cam.WorldToScreenPoint(w);
                    float y = flipped ? cam.pixelHeight - 1 - sp.y : sp.y;
                    return sp.z > 0 ? BoxMean(t, new Vector2(sp.x * grabRt.width / cam.pixelWidth, y * grabRt.height / cam.pixelHeight), 3) : new Color(float.NaN, 0, 0);
                }
                if (flip < 0)
                {
                    Color a = At(floorPt, false), b = At(floorPt, true);
                    float ra = a.r / Mathf.Max(a.g, 1e-4f), rb = b.r / Mathf.Max(b.g, 1e-4f);
                    flip = rb > ra ? 1 : 0;
                    Info($"gi-cards: the floor read {a.r:0.000} {a.g:0.000} {a.b:0.000} as it is, {b.r:0.000} {b.g:0.000} {b.b:0.000} flipped: {(flip == 1 ? "flipped" : "as it is")}");
                }
                var res = new Color[pts.Length];
                for (int i = 0; i < pts.Length; i++) res[i] = At(pts[i], flip == 1);
                UnityEngine.Object.Destroy(t);
                return res;
            }
            IEnumerator Settle(string q, int debug)
            {
                fDebug.SetValue(gi, debug);
                giQ.SetSerializedValue(q);
                yield return Frames(48);
                yield return new WaitForEndOfFrame();
            }

            yield return Settle("Off", 0);
            var off = Read();
            yield return Shot("gi-cards-off");
            var adds = new Dictionary<string, Color[]>();
            foreach (var q in new[] { "Low", "Medium", "High", "Ultra" })
            {
                yield return Settle(q, 1);
                adds[q] = Read();
            }
            yield return Settle("Medium", 0);
            yield return Shot("gi-cards-medium");
            yield return Settle("Ultra", 0);
            yield return Shot("gi-cards-ultra");
            yield return Settle("Off", 0);
            var off2 = Read();
            fDebug.SetValue(gi, 0);

            // The physical bounce: the wall's albedo x the view factor to the floor's lit part x the floor's radiance (Lambertian:
            // the radiance it sends is the same every way). The floor's lit part: outside the wall's shadow, from the sun's height.
            var floorL = off[heights.Length];
            Info($"gi-cards: the floor's light (linear) {floorL.r:0.000} {floorL.g:0.000} {floorL.b:0.000}; Off again {off2[heights.Length].r:0.000}");
            float View(Vector3 p)
            {
                double sum = 0;
                const int n = 40;
                float dA = (wallW / n) * (floorD / n);
                for (int i = 0; i < n; i++)
                    for (int j = 0; j < n; j++)
                    {
                        var q = basePt + side * ((i + 0.5f) / n * wallW - wallW / 2f) + nWall * (floorFrom + (j + 0.5f) / n * floorD);
                        // Lit: the ray from it to the sun misses the wall.
                        float den = Vector3.Dot(toSun, nWall);
                        if (den < 0f)
                        {
                            var x = q + toSun * (-Vector3.Dot(q - basePt, nWall) / den);
                            if (x.y - basePt.y >= 0f && x.y - basePt.y <= wallH && Mathf.Abs(Vector3.Dot(x - basePt, side)) <= wallW / 2f) continue;
                        }
                        var d = q - p;
                        float r2 = d.sqrMagnitude;
                        float cw = Vector3.Dot(nWall, d) / Mathf.Sqrt(r2), cf = Vector3.Dot(Vector3.up, -d) / Mathf.Sqrt(r2);
                        if (cw <= 0f || cf <= 0f) continue;
                        sum += cw * cf / (Mathf.PI * r2) * dA;
                    }
                return (float)sum;
            }
            bool redOk = true;
            var ratios = new Dictionary<string, List<float>>();
            var lines = new List<string>();
            for (int k = 0; k < heights.Length; k++)
            {
                float F = View(wallPts[k]);
                float want = linWhite * F * floorL.r;
                var parts = new List<string> { $"at {heights[k]:0.00} m: view factor {F:0.000}, physical +{want:0.0000}" };
                foreach (var kv in adds)
                {
                    var d = kv.Value[k] - off[k];
                    float ratio = want > 1e-5f ? d.r / want : float.NaN;
                    if (!ratios.TryGetValue(kv.Key, out var lst)) ratios[kv.Key] = lst = new List<float>();
                    lst.Add(ratio);
                    parts.Add($"{kv.Key} +{d.r:0.0000} {d.g:+0.0000;-0.0000} {d.b:+0.0000;-0.0000} (x{ratio:0.00})");
                    if (kv.Key == "Medium" && !(d.r > 3f * Mathf.Max(d.g, 1e-5f))) redOk = false;
                }
                lines.Add(string.Join("; ", parts));
            }
            foreach (var l in lines) Info($"gi-cards wall {l}");
            Info($"gi-cards wall, Off against Off again: {string.Join(", ", heights.Select((h, k) => $"{h:0.00} m {off2[k].r - off[k].r:+0.0000;-0.0000}"))}");
            Check("gi-cards: the floor reads red (its red over three times its green)", floorL.r > 3f * floorL.g, $"{floorL.r:0.000} {floorL.g:0.000}");
            Check("gi-cards: the wall turns red at Medium (the bounce's red over three times its green at every point)", redOk);
            var med = ratios.TryGetValue("Medium", out var ml) ? ml : new List<float>();
            float medMean = med.Count > 0 ? med.Average() : float.NaN;
            Check("gi-cards: at Medium the bounce is within a factor 2.5 of the physical value (the mean over the wall's points)",
                medMean >= 0.4f && medMean <= 2.5f, $"x{medMean:0.00} ({string.Join(", ", ratios.Select(kv => $"{kv.Key} x{kv.Value.Average():0.00}"))})");
            Time.timeScale = ts0;
        }
    }
}
