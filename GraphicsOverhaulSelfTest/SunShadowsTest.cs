// Graphics Overhaul self-test, mode sun-shadows: the soft sun and moon shadows with contact shadows (SunShadows.cs,
// SunShadows.shader; the lighting plan's step 2b). A stage of plain boxes floats 40 m over the village, where only the sun
// reaches it, with the clouds cleared and the clock frozen. The instrument is the screen-space shadow mask itself, copied
// for player 1's camera at the light's AfterScreenspaceMask (the sun's or the moon's shadow term alone, no texture or
// lighting in it), with Unity's shadow constants copied at BeforeScreenspaceMask (SunShadowProbe.compute). Each section
// compares the setting Off (the game's own read) with the levels:
//   identity  Off gives the game's frame back exactly: the slot and the lights as they were.
//   stairs    a grazing sun (10 degrees); walls turned so their shadow edges cross the cascade texels at 6 to 45 degrees;
//             the edge's 50% line against a smooth curve (lamp-leak's measure), RMS in pixels, near and at mid range.
//   penumbra  an 8 m pole: the shadow edge's 10-90% width along the shadow against the sun's disc x the blocker distance,
//             and the blocker distance the search found.
//   acne      a sphere, ramps and a cube: pixels a ray toward the sun shows lit (and lit 15 cm round) must read lit,
//             pixels it shows shadowed (all round) shadowed; the floor just behind the cube's foot shadowed (no gap).
//   seam      a 260 m wall's shadow running away from the camera through every cascade: the edge's position and width
//             either side of each cascade's boundary, and how the shadow ends past the last.
//   contact   a plank, a pebble and a rod lying on the floor: the floor just behind them with contact shadows on and off.
//   moon      the same path at night on the moon's light.
//   views     the village and the stage, Off, Medium and Ultra, for the owner's contact sheet.
//   cost      the GPU time of the mask (its light events stamped) and of the frame, per level.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private object _ss;
        private ConfigEntryBase _ssQ, _ssC;
        private Camera _ssCam;
        private Light _ssLight;
        private RenderTexture _ssMaskRt;
        private CommandBuffer _ssGrab, _ssProbeCb;
        private ComputeBuffer _ssProbeBuf;
        private bool _ssArmed, _ssFlip;
        private readonly List<(LightEvent E, CommandBuffer Cb)> _ssCbs = new List<(LightEvent, CommandBuffer)>();
        private Vector3 _ssO, _ssHS, _ssAX;   // the stage: its floor's top centre, toward the sun (flat), across
        private Material _ssMat;
        private GameObject _ssFloor;
        private readonly List<UnityEngine.Object> _ssMade = new List<UnityEngine.Object>();
        private Vector4[] _ssK = new Vector4[26];   // the probe's constants, as last read
        private static readonly string[] SsLevels = { "Off", "Low", "Medium", "High", "Ultra" };
        private const int SsRayMask = ~((1 << 2) | (1 << 5));
        private Camera.CameraCallback _ssPre;
        private Dictionary<string, int> _ssCount;

        private IEnumerator SunShadowsTest()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            _ss = ModField("_sunShadows");
            var sky = ModField("_sky");
            _ssQ = ModConfig("Lighting", "SunShadows");
            _ssC = ModConfig("Lighting", "ContactShadows");
            var lightOn = ModConfig("Lighting", "Enabled");
            var probe = sky?.GetType().GetProperty("SunShadowProbe")?.GetValue(sky) as ComputeShader;
            var shader = Shader.Find("WobblyLife/Default/WobblyDiffuseTexture");
            bool loaded = _skyMode != null && clouds != null && _light1d != null && _ss != null && _ssQ != null && _ssC != null && lightOn != null && probe && shader;
            Check("sun-shadows: the mod is loaded with its sun shadows, their settings and probe; the game's diffuse shader is found", loaded,
                  $"sun shadows {_ss != null}, settings {_ssQ != null} {_ssC != null}, probe {(bool)probe}, shader {(bool)shader}");
            if (!loaded) yield break;
            string qWas = _ssQ.GetSerializedValue(), cWas = _ssC.GetSerializedValue(), modeWas = _skyMode.GetSerializedValue(), lightWas = lightOn.GetSerializedValue();
            float ts0 = Time.timeScale;
            _restore.Add(() =>
            {
                Time.timeScale = ts0;
                SsDisarm();
                if (_ssPre != null) Camera.onPreCull -= _ssPre;
                foreach (var (_, cb) in _ssCbs) cb.Release();
                _ssCbs.Clear();
                _ssProbeBuf?.Release();
                if (_ssMaskRt) { _ssMaskRt.Release(); UnityEngine.Object.Destroy(_ssMaskRt); }
                SsHold(false);
                SsSet("TapsMost", 2.5f);
                foreach (var o in _ssMade) if (o) UnityEngine.Object.Destroy(o);
                SsSet("Debug", 0); SsSet("UnityRead", false);
                _ssQ.SetSerializedValue(qWas); _ssC.SetSerializedValue(cWas);
                LightSet("Physical", false); LightSet("Linear", false);
                lightOn.SetSerializedValue(lightWas); _skyMode.SetSerializedValue(modeWas);
                Force(clouds, null);
            });
            LogEnvironment("sun-shadows");
            yield return SetMode("Overhaul");
            lightOn.SetSerializedValue("true");
            LightSet("Linear", true); LightSet("Physical", true);   // the owner's current look (gi-cards, gi-ssgi); the mask doesn't depend on it
            yield return ClearWeather();
            Force(clouds, G1Clear);
            _ssQ.SetSerializedValue("Medium"); _ssC.SetSerializedValue("Medium");

            var stand = new Vector3(293, 31, 10);
            yield return MoveTo(stand);
            yield return SetTimeAndWait(25f);
            _ssCam = G1Cam();
            if (!_ssCam || !ModTime.Sun) { Check("sun-shadows: player 1's camera and the sun", false); yield break; }
            _ssLight = ModTime.Sun;
            Info($"sun-shadows: the sun '{_ssLight.name}' shadows {_ssLight.shadows} resolution {_ssLight.shadowResolution} (custom {_ssLight.shadowCustomResolution}), " +
                 $"bias {_ssLight.shadowBias} normal bias {_ssLight.shadowNormalBias} near {_ssLight.shadowNearPlane}; quality shadows {QualitySettings.shadows} " +
                 $"resolution {QualitySettings.shadowResolution} distance {QualitySettings.shadowDistance} cascades {QualitySettings.shadowCascades} projection {QualitySettings.shadowProjection}");

            // The instruments, armed for player 1's camera only.
            _ssMaskRt = new RenderTexture(_ssCam.pixelWidth, _ssCam.pixelHeight, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear) { name = "sun-shadows mask" };
            _ssMaskRt.Create();
            _ssGrab = new CommandBuffer { name = "GraphicsOverhaulSelfTest sun mask grab" };
            _ssGrab.Blit(BuiltinRenderTextureType.CurrentActive, _ssMaskRt);
            _ssProbeBuf = new ComputeBuffer(26, 16);
            int pk = probe.FindKernel("CSProbe");
            _ssProbeCb = new CommandBuffer { name = "GraphicsOverhaulSelfTest sun probe" };
            _ssProbeCb.SetComputeBufferParam(probe, pk, "_GOSunProbe", _ssProbeBuf);
            _ssProbeCb.DispatchCompute(probe, pk, 1, 1, 1);
            _ssCbs.Add((LightEvent.AfterScreenspaceMask, _ssGrab));
            _ssCbs.Add((LightEvent.BeforeScreenspaceMask, _ssProbeCb));
            // Held on the light for the whole run (added and removed round player 1's render they never ran: the light's
            // buffers are taken before the cameras' callbacks). So the copy is whichever camera drew the light's mask last:
            // the cameras that cull this frame are logged.
            _ssPre = c => { if (_ssCount != null) _ssCount[c ? c.name : "?"] = _ssCount.TryGetValue(c ? c.name : "?", out var k) ? k + 1 : 1; };
            Camera.onPreCull += _ssPre;
            SsArm();
            _ssCount = new Dictionary<string, int>();
            yield return SetTimeAndWait(25f);
            Info($"sun-shadows: cameras culling while the time was set: {string.Join(", ", _ssCount.Select(kv => $"'{kv.Key}' {kv.Value}"))}");
            _ssCount = null;

            // The stage: a floor 40 m up (higher if anything stands between it and a low sun).
            var tex = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            tex.SetPixels(Enumerable.Repeat(new Color(0.72f, 0.72f, 0.7f), 16).ToArray()); tex.Apply();
            _ssMat = new Material(shader) { name = "GraphicsOverhaulSelfTest sun stage" };
            _ssMat.SetTexture("_MainTexture", tex);
            _ssMade.Add(tex); _ssMade.Add(_ssMat);
            SsAxes();
            float ground = Physics.Raycast(stand + Vector3.up * 200f, Vector3.down, out var gh, 400f, SsRayMask, QueryTriggerInteraction.Ignore) ? gh.point.y : stand.y;
            for (float h = 40f; ; h += 40f)
            {
                _ssO = new Vector3(stand.x, ground + h, stand.z);
                int blocked = 0;
                foreach (var cx in new[] { -40f, 0f, 40f }) foreach (var cz in new[] { -40f, 0f, 40f })
                    if (Physics.Raycast(_ssO + _ssAX * cx + _ssHS * cz + Vector3.up * 0.5f, (_ssHS * Mathf.Cos(8f * Mathf.Deg2Rad) + Vector3.up * Mathf.Sin(8f * Mathf.Deg2Rad)).normalized, 3000f, SsRayMask, QueryTriggerInteraction.Ignore)) blocked++;
                Info($"sun-shadows: the stage {h} m up at {_ssO}: {blocked} of 9 rays toward an 8-degree sun blocked");
                if (blocked == 0 || h >= 160f) break;
            }
            _ssFloor = SsBox("floor", _ssO - Vector3.up * 0.15f, new Vector3(80f, 0.3f, 80f), Quaternion.LookRotation(_ssHS, Vector3.up));
            // A caster in view: with no shadow falling into the view Unity skips the light's shadows, and the mask, altogether.
            var marker = SsBox("setup caster", _ssO + _ssHS * 3f + Vector3.up * 1f, new Vector3(1f, 2f, 1f), Quaternion.LookRotation(_ssHS, Vector3.up));
            Physics.SyncTransforms();
            Time.timeScale = 0f;

            // Orientation: the copy's rows, the projection the contact march uses, the atlas's size.
            yield return SsPose(_ssO - _ssHS * 10f + Vector3.up * 6f, _ssO);
            // The light's buffers haven't run by this point in any run yet, though they do from the first section on (and at
            // once when moved to the moon). Kicks in turn until the probe answers, and which one did, for the record.
            var kicks = new (string Name, Func<IEnumerator> Do)[]
            {
                ("a few frames", () => Frames(5)),
                ("the buffers taken off the light and put back", () => { SsDisarm(); SsArm(); return Frames(5); }),
                ("4 real seconds", () => Wait(4f)),
                ("the slot given back and taken again", () => SsKickSlot()),
                ("the clock moved and back", () => SsKickTime()),
                ("a look at the village and back", () => SsKickView()),
            };
            string kicked = null;
            foreach (var (name, k) in kicks)
            {
                yield return k();
                var pa = new Vector4[26];
                yield return Frames(3);
                _ssProbeBuf.GetData(pa);
                Info($"sun-shadows: the probe after {name}: marker {(pa[25] == new Vector4(1, 2, 3, 4) ? "there" : "missing")}");
                if (pa[25] == new Vector4(1, 2, 3, 4)) { kicked = name; break; }
            }
            Info($"sun-shadows: the light's buffers ran after {kicked ?? "none of the kicks"}");
            SsSet("Debug", 9);
            var v = new float[0];
            yield return SsMask(m => v = m);
            int W = _ssMaskRt.width, H = _ssMaskRt.height;
            float bottom = v.Length > 0 ? v[(2) * W + W / 2] : float.NaN, top = v.Length > 0 ? v[(H - 3) * W + W / 2] : float.NaN;
            _ssFlip = bottom > top;
            Info($"sun-shadows: the mask copy's v at row 2 {bottom:0.000}, at row {H - 3} {top:0.000}: rows {(_ssFlip ? "flipped" : "as read")}");
            Check("sun-shadows: the mod's shader draws the mask (its debug v output reads back as a ramp)", v.Length > 0 && Mathf.Abs(Mathf.Abs(top - bottom) - 1f) < 0.05f, $"{bottom:0.000} to {top:0.000}");
            SsSet("Debug", 7);
            yield return SsMask(m => v = m);
            var proj = SsStats(v, x => x > 0.001f && x < 0.999f);   // the sky reads 1
            Check("sun-shadows: the contact march's projection lands on the pixel's own place (debug 7 reads 0.5 on geometry)", proj.n > 1000 && Mathf.Abs(proj.median - 0.5f) < 0.03f && proj.p90 < 0.56f && proj.p10 > 0.44f,
                  $"median {proj.median:0.000}, p10 {proj.p10:0.000}, p90 {proj.p90:0.000} over {proj.n}");
            foreach (var q in new[] { "Low", "Medium", "Ultra" })
            {
                _ssQ.SetSerializedValue(q);
                SsSet("Debug", 8);
                yield return SsMask(m => v = m);
                float a = v.Length > 0 ? v[H / 2 * W + W / 2] * 8192f : 0f;
                int atlas = a > 0f ? 1 << Mathf.RoundToInt(Mathf.Log(a, 2f)) : 0;
                Info($"sun-shadows: at {q} the sun's cascade atlas is {atlas} (read {a:0}); light resolution {_ssLight.shadowResolution}");
                if (q != "Low") Check($"sun-shadows: at {q} the sun's map is 4096 or finer", atlas >= 4096, $"{atlas}");
            }
            SsSet("Debug", 0);
            _ssQ.SetSerializedValue("Medium");
            yield return SsReadProbe("Medium, the stage");
            SsDrop(new[] { marker });
            Time.timeScale = ts0;

            yield return Guard("sun identity", SsIdentity());
            yield return Guard("sun stairs", SsStairs());
            yield return Guard("sun penumbra", SsPenumbra());
            yield return Guard("sun acne", SsAcne());
            yield return Guard("sun seam", SsSeam());
            yield return Guard("sun contact", SsContact());
            yield return Guard("sun views", SsViews());
            yield return Guard("sun moon", SsMoon());
            yield return Guard("sun cost", SsCost());
            Time.timeScale = ts0;
        }

        // ---------------------------------------------------------------- instruments

        private void SsSet(string field, object value) => _ss.GetType().GetField(field).SetValue(_ss, value);

        private IEnumerator SsKickSlot() { yield return SsLevel("Off"); yield return Frames(5); yield return SsLevel("Medium"); yield return Frames(5); }
        private IEnumerator SsKickTime() { Time.timeScale = 1f; yield return SetTimeAndWait(27f); yield return SetTimeAndWait(25f); Time.timeScale = 0f; }
        private IEnumerator SsKickView()
        {
            var close = Over("village-close", new Vector3(293, 31, 10), 9f, new Vector3(240, 26, -40));
            yield return SsPose(close.Eye, close.Look);
            yield return Wait(2f);
            yield return SsPose(_ssO - _ssHS * 10f + Vector3.up * 6f, _ssO);
        }

        /// <summary>Holds player 1's exposure where it is (true) or lets it adapt again (false): the meter's deadband would
        /// otherwise leave it elsewhere after a level's shadows changed the frame and went back.</summary>
        private void SsHold(bool on)
        {
            var m = ModField("_meter");
            if (m == null || !_ssCam) return;
            float? stops = null;
            if (on)
            {
                var t = m.GetType().GetMethod("SayOf").Invoke(m, new object[] { _ssCam });
                stops = (float)t.GetType().GetField("Item1").GetValue(t);
            }
            m.GetType().GetMethod("Force").Invoke(m, new object[] { _ssCam, stops });
        }

        /// <summary>A mask (or a debug view of it) as a grey PNG beside the shots.</summary>
        private void SsSaveMask(float[] m, string name)
        {
            int w = _ssMaskRt.width, h = _ssMaskRt.height;
            var t = new Texture2D(w, h, TextureFormat.RGBA32, false);
            var px = new Color32[w * h];
            for (int i = 0; i < px.Length; i++) { byte g = (byte)Mathf.Clamp(Mathf.RoundToInt(m[i] * 255f), 0, 255); px[i] = new Color32(g, g, g, 255); }
            LkSave(t, px, name);
            UnityEngine.Object.Destroy(t);
        }

        private void SsArm()
        {
            if (_ssArmed || !_ssLight) return;
            foreach (var (e, cb) in _ssCbs) _ssLight.AddCommandBuffer(e, cb);
            _ssLight.shadowStrength = _ssLight.shadowStrength;   // a light change: the setup's first reads found no buffers run
            _ssArmed = true;
        }

        private void SsDisarm()
        {
            if (!_ssArmed) return;
            if (_ssLight) foreach (var (e, cb) in _ssCbs) _ssLight.RemoveCommandBuffer(e, cb);
            _ssArmed = false;
        }

        /// <summary>The light the instruments hang on.</summary>
        private void SsUse(Light l) { SsDisarm(); _ssLight = l; SsArm(); }

        private void SsAxes()
        {
            var toL = -_ssLight.transform.forward;
            var h = new Vector3(toL.x, 0f, toL.z);
            _ssHS = h.sqrMagnitude > 1e-4f ? h.normalized : Vector3.forward;
            _ssAX = Vector3.Cross(Vector3.up, _ssHS).normalized;
        }

        private Vector3 SsToLight => -_ssLight.transform.forward;
        private float SsElev => Mathf.Asin(Mathf.Clamp(SsToLight.y, -1f, 1f)) * Mathf.Rad2Deg;

        private GameObject SsBox(string name, Vector3 centre, Vector3 size, Quaternion rot, PrimitiveType type = PrimitiveType.Cube)
        {
            var go = GameObject.CreatePrimitive(type);
            go.name = "GraphicsOverhaulSelfTest sun " + name;
            go.transform.SetPositionAndRotation(centre, rot);
            go.transform.localScale = size;
            var mr = go.GetComponent<MeshRenderer>();
            mr.sharedMaterial = _ssMat; mr.shadowCastingMode = ShadowCastingMode.On; mr.receiveShadows = true;
            _ssMade.Add(go);
            return go;
        }

        private void SsDrop(IEnumerable<GameObject> gos)
        {
            foreach (var g in gos) if (g) { _ssMade.Remove(g); UnityEngine.Object.Destroy(g); }
        }

        private IEnumerator SsPose(Vector3 eye, Vector3 look)
        {
            float ts = Time.timeScale;
            Time.timeScale = 1f;
            yield return Pin(eye, look);
            yield return Frames(4);
            Time.timeScale = ts;
        }

        /// <summary>The mask as drawn for player 1's camera this frame, rows from the screen's bottom.</summary>
        private IEnumerator SsMask(Action<float[]> got)
        {
            yield return Frames(3);
            yield return new WaitForEndOfFrame();
            int w = _ssMaskRt.width, h = _ssMaskRt.height;
            var prev = RenderTexture.active;
            RenderTexture.active = _ssMaskRt;
            var t = new Texture2D(w, h, TextureFormat.RGBAHalf, false, true);
            t.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            t.Apply();
            RenderTexture.active = prev;
            var px = t.GetPixels();
            UnityEngine.Object.Destroy(t);
            var m = new float[w * h];
            for (int y = 0; y < h; y++)
            {
                int sy = _ssFlip ? h - 1 - y : y;
                for (int x = 0; x < w; x++) m[y * w + x] = px[sy * w + x].r;
            }
            got(m);
        }

        private IEnumerator SsReadProbe(string what, bool log = true)
        {
            yield return Frames(3);
            var a = new Vector4[26];
            _ssProbeBuf.GetData(a);
            if (a[25] != new Vector4(1, 2, 3, 4)) { Info($"sun-shadows probe ({what}): no marker ({a[25]})"); yield break; }
            _ssK = a;
            if (!log) yield break;
            var lines = new List<string>();
            var toL = SsToLight;
            for (int c = 0; c < 4; c++)
            {
                Vector3 r0 = a[c * 4], r1 = a[c * 4 + 1], r2 = a[c * 4 + 2];
                if (r0.sqrMagnitude <= 0f) continue;
                float uvPerM = r0.magnitude, rad = Mathf.Sqrt(Mathf.Max(0f, a[22][c]));
                var ctr = new Vector3(a[18 + c].x, a[18 + c].y, a[18 + c].z);
                var w = new Vector4(ctr.x, ctr.y, ctr.z, 1f);
                var uv = new Vector2(Vector4.Dot(a[c * 4], w), Vector4.Dot(a[c * 4 + 1], w));
                lines.Add($"cascade {c}: sphere {ctr} r {rad:0.0} m, its square in the atlas {uv.x:0.000},{uv.y:0.000} half {rad * uvPerM:0.000}; " +
                          $"uv per m {r0.magnitude:0.0000}/{r1.magnitude:0.0000}, depth per m {r2.magnitude:0.00000}; light from z {Vector3.Dot(r2.normalized, toL):0.0000}");
            }
            Info($"sun-shadows probe ({what}): " + string.Join("; ", lines) + $"; _LightShadowData {a[23]}, fade {a[24]}");
        }

        /// <summary>Which cascade (0 to 3; 4 none) holds a point, by the split spheres last read.</summary>
        private int SsCascade(Vector3 p)
        {
            for (int c = 0; c < 4; c++)
            {
                var s = _ssK[18 + c];
                if (_ssK[22][c] > 0f && (p - new Vector3(s.x, s.y, s.z)).sqrMagnitude < _ssK[22][c]) return c;
            }
            return 4;
        }

        /// <summary>A cascade's texel on the ground across the light, m (at the atlas size given).</summary>
        private float SsTexel(int c, int atlas) => c < 4 && ((Vector3)_ssK[c * 4]).magnitude > 0f ? 1f / (atlas * ((Vector3)_ssK[c * 4]).magnitude) : float.NaN;

        /// <summary>The mask at a world point (bilinear; NaN off screen or behind).</summary>
        private float SsAt(float[] m, Vector3 p)
        {
            var sp = _ssCam.WorldToScreenPoint(p);
            int w = _ssMaskRt.width, h = _ssMaskRt.height;
            float x = sp.x * w / _ssCam.pixelWidth - 0.5f, y = sp.y * h / _ssCam.pixelHeight - 0.5f;
            if (sp.z <= 0f || x < 0f || y < 0f || x >= w - 1 || y >= h - 1) return float.NaN;
            int x0 = (int)x, y0 = (int)y;
            float fx = x - x0, fy = y - y0;
            float a = m[y0 * w + x0], b = m[y0 * w + x0 + 1], c = m[(y0 + 1) * w + x0], d = m[(y0 + 1) * w + x0 + 1];
            return Mathf.Lerp(Mathf.Lerp(a, b, fx), Mathf.Lerp(c, d, fx), fy);
        }

        private static (int n, float median, float p10, float p90) SsStats(float[] m, Func<float, bool> keep)
        {
            var l = m.Where(keep).ToList();
            if (l.Count == 0) return (0, float.NaN, float.NaN, float.NaN);
            l.Sort();
            return (l.Count, l[l.Count / 2], l[l.Count / 10], l[l.Count * 9 / 10]);
        }

        /// <summary>A profile across an edge: the mask from `from` toward `dir` (lit side), every `step` m over `len`.
        /// Returns the 10%, 50% and 90% crossings (m from `from`) between the profile's dark and lit ends, NaN if none.</summary>
        private (float u10, float u50, float u90, float dark, float lit) SsProfile(float[] m, Vector3 from, Vector3 dir, float len, float step)
        {
            var vals = new List<float>();
            for (float u = 0f; u <= len + 1e-4f; u += step) vals.Add(SsAt(m, from + dir * u));
            if (vals.Count < 10 || vals.Any(float.IsNaN)) return (float.NaN, float.NaN, float.NaN, float.NaN, float.NaN);
            int k = Math.Max(3, vals.Count / 12);
            float dark = vals.Take(k).Average(), lit = vals.Skip(vals.Count - k).Average();
            if (lit - dark < 0.3f) return (float.NaN, float.NaN, float.NaN, dark, lit);
            float Cross(float f)
            {
                float level = dark + f * (lit - dark);
                for (int i = 0; i + 1 < vals.Count; i++)
                    if ((vals[i] - level) * (vals[i + 1] - level) <= 0f && vals[i] != vals[i + 1])
                        return (i + (level - vals[i]) / (vals[i + 1] - vals[i])) * step;
                return float.NaN;
            }
            return (Cross(0.1f), Cross(0.5f), Cross(0.9f), dark, lit);
        }

        /// <summary>How much an edge steps: in a box round (cx, cy) (as LkEdgeSteps: 240 x 160 at most), the mask scaled
        /// from the box's dark to its lit level, the edge's 50% crossings along it fitted with a quadratic, then each pixel's
        /// value against the mean of the 20 pixels along the edge either side of it at the same distance from that curve (so
        /// the penumbra widening along the edge isn't counted, steps up to 20 px apart are). The RMS of what's left where
        /// that mean is 10% to 90%, and the band's width in pixels (from the mean profile across the edge).</summary>
        private static (float Ripple, float Width, int N) SsRipple(float[] c, int w, int h, int cx, int cy)
        {
            int bw = Math.Min(240, w / 3), bh = Math.Min(160, h / 3);
            int x0 = Mathf.Clamp(cx - bw / 2, 1, w - bw - 1), y0 = Mathf.Clamp(cy - bh / 2, 1, h - bh - 1);
            var vals = new List<float>();
            double gx = 0, gy = 0;
            for (int y = y0; y < y0 + bh; y++)
                for (int x = x0; x < x0 + bw; x++)
                {
                    vals.Add(c[y * w + x]);
                    gx += Math.Abs(c[y * w + x + 1] - c[y * w + x - 1]);
                    gy += Math.Abs(c[(y + 1) * w + x] - c[(y - 1) * w + x]);
                }
            vals.Sort();
            float dark = vals[(int)(vals.Count * 0.05f)], lit = vals[(int)(vals.Count * 0.95f)];
            if (lit - dark < 0.2f) return (float.NaN, float.NaN, 0);
            bool lev = gy > gx;
            int along = lev ? bw : bh, across = lev ? bh : bw;
            float At(int a, int b) => ((lev ? c[(y0 + b) * w + x0 + a] : c[(y0 + a) * w + x0 + b]) - dark) / (lit - dark);
            var pts = new List<Vector2>();
            float last = across / 2f;
            for (int a = 0; a < along; a++)
            {
                float bestB = float.NaN, bestDist = float.MaxValue;
                for (int b = 0; b + 1 < across; b++)
                {
                    float v0 = At(a, b), v1 = At(a, b + 1);
                    if ((v0 - 0.5f) * (v1 - 0.5f) > 0f || v0 == v1) continue;
                    float pos = b + (0.5f - v0) / (v1 - v0);
                    if (Mathf.Abs(pos - last) < bestDist) { bestDist = Mathf.Abs(pos - last); bestB = pos; }
                }
                if (float.IsNaN(bestB) || (pts.Count > 0 && bestDist > 4f)) continue;
                pts.Add(new Vector2(a, bestB)); last = bestB;
            }
            if (pts.Count < 20) return (float.NaN, float.NaN, pts.Count);
            double s0 = pts.Count, s1 = 0, s2 = 0, s3 = 0, s4 = 0, t0 = 0, t1 = 0, t2 = 0;
            foreach (var p in pts) { double a = p.x, a2 = a * a; s1 += a; s2 += a2; s3 += a2 * a; s4 += a2 * a2; t0 += p.y; t1 += a * p.y; t2 += a2 * p.y; }
            var m = new double[3, 4] { { s0, s1, s2, t0 }, { s1, s2, s3, t1 }, { s2, s3, s4, t2 } };
            for (int i = 0; i < 3; i++)
            {
                int piv = i; for (int k = i + 1; k < 3; k++) if (Math.Abs(m[k, i]) > Math.Abs(m[piv, i])) piv = k;
                for (int j = 0; j < 4; j++) { var tmp = m[i, j]; m[i, j] = m[piv, j]; m[piv, j] = tmp; }
                if (Math.Abs(m[i, i]) < 1e-12) return (float.NaN, float.NaN, pts.Count);
                for (int k = 0; k < 3; k++)
                {
                    if (k == i) continue;
                    double f = m[k, i] / m[i, i];
                    for (int j = 0; j < 4; j++) m[k, j] -= f * m[i, j];
                }
            }
            double p0 = m[0, 3] / m[0, 0], p1 = m[1, 3] / m[1, 1], p2 = m[2, 3] / m[2, 2];
            const int bins = 4 * 80;   // -40 to 40 px in quarters
            var sum = new double[bins]; var sq = new double[bins]; var cnt = new int[bins];
            int aFirst = (int)pts[0].x, aLast = (int)pts[pts.Count - 1].x;
            for (int a = aFirst; a <= aLast; a++)
            {
                double mid = p0 + p1 * a + p2 * a * a;
                for (int b = 0; b < across; b++)
                {
                    int bin = (int)Math.Floor((b - mid + 40.0) * 4.0);
                    if (bin < 0 || bin >= bins) continue;
                    double v = At(a, b);
                    sum[bin] += v; sq[bin] += v * v; cnt[bin]++;
                }
            }
            int lo = int.MaxValue, hi = int.MinValue;
            for (int i = 0; i < bins; i++)
            {
                if (cnt[i] < 8) continue;
                double mean = sum[i] / cnt[i];
                if (mean < 0.1 || mean > 0.9) continue;
                lo = Math.Min(lo, i); hi = Math.Max(hi, i);
            }
            double Curve(int a) => p0 + p1 * a + p2 * a * a;
            float Across(int a, double b)   // the value at a fractional place across, clamped to the box
            {
                b = Math.Max(0.0, Math.Min(across - 1.001, b));
                int b0 = (int)b; float t = (float)(b - b0);
                return Mathf.Lerp(At(a, b0), At(a, b0 + 1), t);
            }
            const int K = 10;
            double ss = 0; int n = 0;
            for (int a = aFirst + K; a <= aLast - K; a++)
            {
                double mid = Curve(a);
                for (int b = 0; b < across; b++)
                {
                    double d = b - mid;
                    if (Math.Abs(d) > 40.0) continue;
                    double local = 0;
                    for (int k = -K; k <= K; k++) if (k != 0) local += Across(a + k, Curve(a + k) + d);
                    local /= 2 * K;
                    if (local < 0.1 || local > 0.9) continue;
                    double r = At(a, b) - local;
                    ss += r * r; n++;
                }
            }
            if (n < 50 || lo > hi) return (float.NaN, float.NaN, n);
            return ((float)Math.Sqrt(ss / n), (hi - lo + 1) / 4f, n);
        }

        private IEnumerator SsLevel(string q, string contact = null)
        {
            _ssQ.SetSerializedValue(q);
            if (contact != null) _ssC.SetSerializedValue(contact);
            yield return Frames(3);
        }

        // ---------------------------------------------------------------- identity

        private IEnumerator SsIdentity()
        {
            yield return SetTimeAndWait(25f);
            _ssFloor.SetActive(false);
            var close = Over("village-close", new Vector3(293, 31, 10), 9f, new Vector3(240, 26, -40));
            yield return SsPose(close.Eye, close.Look);
            Time.timeScale = 0f;
            var mode0 = GraphicsSettings.GetShaderMode(BuiltinShaderType.ScreenSpaceShadows);
            var shader0 = GraphicsSettings.GetCustomShader(BuiltinShaderType.ScreenSpaceShadows);
            // Each state held 4 real seconds first: the auto exposure adapts to the frame on the real clock.
            Texture2D a = null, m = null, b = null, c = null;
            float[] ma = null, mm = null, mb = null, mc = null;
            yield return SsLevel("Off"); yield return Wait(4f);
            SsHold(true);   // from Off's own exposure, for every state below
            yield return Frames(3); yield return SsMask(x => ma = x); yield return Capture(t => a = t);
            // The frame's own drift over about as long as the round trip to Medium and back takes.
            yield return Wait(9f); yield return SsMask(x => mc = x); yield return Capture(t => c = t);
            var modeOff = GraphicsSettings.GetShaderMode(BuiltinShaderType.ScreenSpaceShadows);
            var resOff = _ssLight.shadowResolution;
            yield return SsLevel("Medium"); yield return Wait(4f); yield return SsMask(x => mm = x); yield return Capture(t => m = t);
            var modeOn = GraphicsSettings.GetShaderMode(BuiltinShaderType.ScreenSpaceShadows);
            var shaderOn = GraphicsSettings.GetCustomShader(BuiltinShaderType.ScreenSpaceShadows);
            var resOn = _ssLight.shadowResolution;
            yield return SsLevel("Off"); yield return Wait(4f); yield return SsMask(x => mb = x); yield return Capture(t => b = t);
            var modeOff2 = GraphicsSettings.GetShaderMode(BuiltinShaderType.ScreenSpaceShadows);
            var resOff2 = _ssLight.shadowResolution;
            float Diff(Texture2D x, Texture2D y)
            {
                var px = x.GetPixels(); var py = y.GetPixels();
                double s = 0; for (int i = 0; i < px.Length; i++) s += Mathf.Abs(px[i].r - py[i].r) + Mathf.Abs(px[i].g - py[i].g) + Mathf.Abs(px[i].b - py[i].b);
                return (float)(s / (3.0 * px.Length));
            }
            // The share of the mask's pixels that differ by over 0.02.
            float MaskDiff(float[] x, float[] y) { int k = 0; for (int i = 0; i < x.Length; i++) if (Mathf.Abs(x[i] - y[i]) > 0.02f) k++; return (float)k / x.Length; }
            // After: Off after Medium against Off 9 s after the first (c); noise: the first against c.
            float ab = Diff(c, b), bc = Diff(a, c), am = Diff(c, m), mab = MaskDiff(mc, mb), mbc = MaskDiff(ma, mc), mam = mc.Zip(mm, (x, y) => Mathf.Abs(x - y)).Average();
            Info($"sun identity: slot Off {modeOff}, on {modeOn} '{shaderOn?.name}', Off again {modeOff2} (at the run's start {mode0} '{shader0?.name}'); " +
                 $"the sun's resolution Off {resOff}, on {resOn}, Off again {resOff2}; the mask's pixels differing by over 0.02, Off against Off after Medium {mab:P3}, Off against itself 9 s on {mbc:P3}; the mask Off against Medium: mean {mam:0.0000}; " +
                 $"the frame's mean difference Off against Off after Medium {ab:0.00000}, Off against itself 9 s on {bc:0.00000}, Off against Medium {am:0.00000}");
            Check("sun identity: Off gives the slot back to the game's own shader", modeOff != BuiltinShaderMode.UseCustom && modeOff2 != BuiltinShaderMode.UseCustom && modeOn == BuiltinShaderMode.UseCustom
                  && shaderOn && shaderOn.name == "Hidden/GraphicsOverhaul/SunShadows", $"{modeOff}, {modeOn} '{shaderOn?.name}', {modeOff2}");
            Check("sun identity: Off puts the sun's map resolution back", resOff == resOff2, $"{resOff}, on {resOn}, {resOff2}");
            Check("sun identity: with the setting Off the shadow mask is the game's again after a level ran (pixels differing by over 0.02 within the mask's own noise)", mab <= Mathf.Max(2f * mbc, 0.0005f), $"{mab:P3} against noise {mbc:P3}");
            Check("sun identity: with the setting Off the frame is unchanged after a level ran (within the frame's own noise)", ab <= Mathf.Max(2f * bc, 0.0005f), $"{ab:0.00000} against noise {bc:0.00000}");
            Check("sun identity: Medium changes the mask (the shadows are the mod's)", mam > 0.002f, $"{mam:0.0000}");
            foreach (var t in new[] { a, m, b, c }) if (t) UnityEngine.Object.Destroy(t);
            SsHold(false);
            _ssFloor.SetActive(true);
            Time.timeScale = 1f;
        }

        // ---------------------------------------------------------------- stairs

        private IEnumerator SsStairs()
        {
            yield return SetTimeAndWait(10f);
            SsAxes();
            float e = SsElev;
            Info($"sun stairs: the sun {e:0.0} degrees up");
            yield return SsPose(_ssO - _ssHS * 12f + Vector3.up * 8f, _ssO);
            yield return SsReadProbe("stairs");
            // Walls turned so their top edge's shadow crosses cascade 0's texel grid at these angles (light space).
            Vector3 u0 = ((Vector3)_ssK[0]).normalized, v0 = ((Vector3)_ssK[1]).normalized;
            float GridAngle(Vector3 dir)
            {
                float a = Mathf.Abs(Mathf.Atan2(Vector3.Dot(dir, v0), Vector3.Dot(dir, u0)) * Mathf.Rad2Deg) % 90f;
                return a > 45f ? 90f - a : a;
            }
            var walls = new List<(GameObject G, Vector3 E, Vector3 N, float Grid)>();
            float[] want = { 6f, 15f, 30f, 45f };
            for (int k = 0; k < want.Length; k++)
            {
                float best = 0f, bestErr = 999f;
                for (float th = 0f; th <= 85f; th += 0.25f)
                {
                    var d = Quaternion.AngleAxis(th, Vector3.up) * _ssAX;
                    float err = Mathf.Abs(GridAngle(d) - want[k]);
                    if (err < bestErr) { bestErr = err; best = th; }
                }
                var dir = Quaternion.AngleAxis(best, Vector3.up) * _ssAX;
                var nrm = Vector3.Cross(dir, Vector3.up).normalized;     // the wall's face normal
                if (Vector3.Dot(nrm, _ssHS) > 0f) nrm = -nrm;            // pointing away from the sun
                var centre = _ssO + _ssHS * 20f + _ssAX * (-27f + 18f * k) + Vector3.up * 1f;
                var g = SsBox($"stairs wall {k}", centre, new Vector3(0.3f, 2f, 14f), Quaternion.LookRotation(dir, Vector3.up));
                var top = centre + Vector3.up * 1f + nrm * 0.15f;
                var E = top - SsToLight * ((top.y - _ssO.y) / SsToLight.y);
                walls.Add((g, E, nrm, GridAngle(dir)));
                Info($"sun stairs: wall {k} turned {best:0.0} degrees from across the sun: its edge {GridAngle(dir):0.0} degrees to the grid, at {E}");
            }
            Physics.SyncTransforms();
            var rms = new Dictionary<string, float>();
            var lines = new List<string>();
            foreach (var (pose, back, up) in new[] { ("near", 5f, 3.5f), ("mid", 20f, 9f) })
                for (int k = 0; k < walls.Count; k++)
                {
                    var w = walls[k];
                    yield return SsPose(w.E + w.N * back + Vector3.up * up, w.E);
                    Time.timeScale = 0f;
                    yield return SsReadProbe("stairs view", false);
                    var sp = _ssCam.WorldToScreenPoint(w.E);
                    var parts = new List<string> { $"{pose} wall {k} ({w.Grid:0} degrees, cascade {SsCascade(w.E)})" };
                    foreach (var q in SsLevels)
                    {
                        yield return SsLevel(q);
                        float[] mk = null;
                        yield return SsMask(x => mk = x);
                        var (r, mx, n, orient) = LkEdgeSteps(mk, _ssMaskRt.width, _ssMaskRt.height, (int)sp.x, (int)sp.y);
                        var (rip, wid, nr) = SsRipple(mk, _ssMaskRt.width, _ssMaskRt.height, (int)sp.x, (int)sp.y);
                        rms[$"{pose} {k} {q}"] = rip;
                        parts.Add($"{q} ripple {rip:0.0000} (10-90 {wid:0.0} px; the 50% line {r:0.000} px RMS, most {mx:0.00}, {n} crossings)");
                        if (k == 0 && (q == "Off" || q == "Medium" || q == "Ultra")) yield return Shot($"sun-stairs-{pose}-{q}");
                    }
                    if (k == 0 && pose == "near")
                    {
                        // The most grazing edge at Medium with the level's taps only (no more for a wide penumbra).
                        yield return SsLevel("Medium");
                        SsSet("TapsMost", 1f);
                        float[] mk = null;
                        yield return SsMask(x => mk = x);
                        var (rip, wid, nr) = SsRipple(mk, _ssMaskRt.width, _ssMaskRt.height, (int)sp.x, (int)sp.y);
                        parts.Add($"Medium with the level's taps only: ripple {rip:0.0000} (10-90 {wid:0.0} px)");
                        SsSet("TapsMost", 2.5f);
                    }
                    lines.Add(string.Join(", ", parts));
                    Time.timeScale = 1f;
                }
            foreach (var l in lines) Info("sun stairs: " + l);
            // Steps show as a ripple along the edge: at a fixed distance from the edge's smooth curve the mask changes from
            // pixel to pixel. Its RMS over the edge's band, as a share of the edge's contrast; under 2% doesn't show. Judged
            // on the near views, where a cascade texel's step is several pixels long; at mid range an edge a pixel or two
            // wide steps from pixel to pixel whatever the map (logged).
            var offs = rms.Where(kv => kv.Key.StartsWith("near") && kv.Key.EndsWith(" Off")).Select(kv => kv.Value).Where(x => !float.IsNaN(x)).ToList();
            foreach (var q in new[] { "Low", "Medium", "High", "Ultra" })
            {
                var mine = rms.Where(kv => kv.Key.StartsWith("near") && kv.Key.EndsWith(" " + q)).Select(kv => kv.Value).ToList();
                float worst = mine.Count > 0 && mine.All(x => !float.IsNaN(x)) ? mine.Max() : float.NaN;
                Check($"sun stairs: at {q} no steps along any wall's shadow edge at a 10-degree sun, near (the ripple along the edge under 2% of its contrast)",
                      !float.IsNaN(worst) && worst < 0.02f, $"worst {worst:P2}; the game's own worst {(offs.Count > 0 ? offs.Max() : float.NaN):P2}");
            }
            SsDrop(walls.Select(w => w.G));
            yield return SsLevel("Medium");
        }

        // ---------------------------------------------------------------- penumbra

        private IEnumerator SsPenumbra()
        {
            yield return SetTimeAndWait(25f);
            SsAxes();
            float e = SsElev, tanH = Mathf.Tan(0.5f * 0.53f * Mathf.Deg2Rad);
            const float poleH = 8f, half = 0.3f;
            var foot = _ssO + _ssHS * 18f;
            var pole = SsBox("pole", foot + Vector3.up * (poleH / 2f), new Vector3(2f * half, poleH, 2f * half), Quaternion.LookRotation(_ssHS, Vector3.up));
            Physics.SyncTransforms();
            float tipX = poleH / Mathf.Tan(e * Mathf.Deg2Rad);
            Info($"sun penumbra: the sun {e:0.0} degrees up; the pole's shadow {tipX:0.0} m long");
            var xs = new[] { 0.3f, 1f, 2f, 4f, 8f, 12f, 15f }.Where(x => x < tipX - 1f).ToArray();
            var widths = new Dictionary<string, float[]>();
            var blk = new float[xs.Length];
            foreach (var (pose, eye, look) in new[]
            {
                ("foot", foot - _ssHS * 4f + _ssAX * 2.5f + Vector3.up * 2f, foot - _ssHS * 1.3f + _ssAX * 0.3f),
                ("whole", foot - _ssHS * (tipX * 0.5f) + _ssAX * 9f + Vector3.up * 7f, foot - _ssHS * (tipX * 0.5f)),
            })
            {
                yield return SsPose(eye, look);
                Time.timeScale = 0f;
                foreach (var q in new[] { "Off", "Medium", "Ultra" })
                {
                    yield return SsLevel(q);
                    float[] mk = null;
                    yield return SsMask(x => mk = x);
                    if (!widths.TryGetValue(q, out var ws)) widths[q] = ws = Enumerable.Repeat(float.NaN, xs.Length).ToArray();
                    for (int i = 0; i < xs.Length; i++)
                    {
                        // The near view measures up to 2 m out, the whole view from 2 m on.
                        if (pose == "foot" ? xs[i] > 2f : xs[i] < 2f) continue;
                        var p = foot - _ssHS * (half + xs[i]) + _ssAX * (half - 0.35f) + Vector3.up * 0.002f;
                        var pr = SsProfile(mk, p, _ssAX, 0.8f, 0.004f);
                        ws[i] = pr.u90 - pr.u10;
                    }
                    if (q == "Medium")
                    {
                        SsSet("Debug", 4);
                        float[] bk = null;
                        yield return SsMask(x => bk = x);
                        SsSet("Debug", 0);
                        for (int i = 0; i < xs.Length; i++)
                            if (pose == "foot" ? xs[i] <= 2f : xs[i] >= 2f) blk[i] = SsAt(bk, foot - _ssHS * (half + xs[i]) + Vector3.up * 0.002f) * 50f;
                    }
                    if (pose == "whole") yield return Shot($"sun-penumbra-{q}");
                }
                Time.timeScale = 1f;
            }
            var rows = new List<string>();
            for (int i = 0; i < xs.Length; i++)
            {
                float d = (xs[i] + half) / Mathf.Cos(e * Mathf.Deg2Rad), phys = 0.72f * d * 2f * tanH;
                rows.Add($"{xs[i]:0.0} m out (blocker {d:0.0} m; the search found {blk[i]:0.0}): physical 10-90 {phys * 100f:0.0} cm, " +
                         string.Join(", ", widths.Select(kv => $"{kv.Key} {kv.Value[i] * 100f:0.0} cm")));
            }
            foreach (var r in rows) Info("sun penumbra: " + r);
            foreach (var q in new[] { "Medium", "Ultra" })
            {
                var ws = widths[q];
                int iN = 0, iF = xs.Length - 1;
                float grow = ws[iF] / ws[iN];
                Check($"sun penumbra: at {q} the pole's shadow is sharp at its foot and soft at its tip (the 10-90% width {xs[iF]:0} m out over 3 times that {xs[iN]:0.0} m out)",
                      !float.IsNaN(grow) && grow > 3f, $"{ws[iN] * 100f:0.0} cm to {ws[iF] * 100f:0.0} cm (x{grow:0.0})");
                bool phys = true; var det = new List<string>();
                for (int i = 0; i < xs.Length; i++)
                {
                    if (xs[i] < 8f) continue;
                    float d = (xs[i] + half) / Mathf.Cos(e * Mathf.Deg2Rad), want = 0.72f * d * 2f * tanH, r = ws[i] / want;
                    det.Add($"{xs[i]:0} m x{r:0.00}");
                    if (float.IsNaN(r) || r < 0.4f || r > 2.5f) phys = false;
                }
                Check($"sun penumbra: at {q} the width 8 m out and beyond is the sun's disc's (0.53 degrees) x the blocker distance, within x0.4 to x2.5", phys && det.Count > 0, string.Join(", ", det));
            }
            bool found = true; var bd = new List<string>();
            for (int i = 0; i < xs.Length; i++)
            {
                if (xs[i] < 2f) continue;
                float d = (xs[i] + half) / Mathf.Cos(e * Mathf.Deg2Rad);
                bd.Add($"{d:0.0} m: {blk[i]:0.0}");
                if (float.IsNaN(blk[i]) || Mathf.Abs(blk[i] - d) > 0.3f * d + 0.3f) found = false;
            }
            Check("sun penumbra: the blocker search finds the pole at its distance (within 30%) along the shadow", found, string.Join(", ", bd));
            SsDrop(new[] { pole });
            yield return SsLevel("Medium");
        }

        // ---------------------------------------------------------------- acne and peter-panning

        private IEnumerator SsAcne()
        {
            foreach (var t in new[] { 10f, 35f })
            {
                yield return SetTimeAndWait(t);
                SsAxes();
                float e = SsElev;
                var made = new List<GameObject>
                {
                    SsBox("sphere", _ssO + _ssHS * 6f + _ssAX * 9f + Vector3.up * 1.5f, Vector3.one * 3f, Quaternion.identity, PrimitiveType.Sphere),
                    SsBox("ramp toward", _ssO + _ssHS * 7f - _ssAX * 9f + Vector3.up * 1.2f, new Vector3(5f, 0.3f, 5f), Quaternion.LookRotation(_ssHS, Vector3.up) * Quaternion.Euler(-25f, 0f, 0f)),
                    SsBox("ramp steep", _ssO + _ssHS * 7f - _ssAX * 2f + Vector3.up * 2f, new Vector3(3f, 0.3f, 4f), Quaternion.LookRotation(_ssHS, Vector3.up) * Quaternion.Euler(-80f, 0f, 0f)),
                };
                var cube = SsBox("cube", _ssO + _ssHS * 2f + _ssAX * 3f + Vector3.up * 0.5f, Vector3.one, Quaternion.LookRotation(_ssHS, Vector3.up));
                made.Add(cube);
                Physics.SyncTransforms();
                var toL = SsToLight;
                var side1 = Vector3.Cross(toL, Vector3.up).normalized; var side2 = Vector3.Cross(toL, side1).normalized;
                bool Blocked(Vector3 p) => Physics.Raycast(p, toL, 2000f, SsRayMask, QueryTriggerInteraction.Ignore);
                yield return SsPose(_ssO - _ssHS * 9f + Vector3.up * 7f, _ssO + _ssHS * 5f);
                Time.timeScale = 0f;
                // The truth per pixel: a ray from the camera, then from the hit toward the light (and 15 cm round it, across the light).
                var lit = new List<(int x, int y)>(); var dark = new List<(int x, int y)>();
                for (int y = 4; y < _ssCam.pixelHeight; y += 8)
                    for (int x = 4; x < _ssCam.pixelWidth; x += 8)
                    {
                        if (!Physics.Raycast(_ssCam.ScreenPointToRay(new Vector3(x + 0.5f, y + 0.5f, 0f)), out var hit, 300f, SsRayMask, QueryTriggerInteraction.Ignore)) continue;
                        if (!hit.collider.name.StartsWith("GraphicsOverhaulSelfTest sun")) continue;
                        float nl = Vector3.Dot(hit.normal, toL);
                        var p = hit.point + hit.normal * 0.005f;
                        bool c0 = Blocked(p), all = true, none = !c0;
                        foreach (var o in new[] { side1, -side1, side2, -side2 })
                        {
                            bool b = Blocked(p + o * 0.15f + hit.normal * 0.005f);
                            all &= b; none &= !b;
                        }
                        if (nl > 0.1f && none) lit.Add((x, y));
                        else if (c0 && all && nl > 0.1f) dark.Add((x, y));
                    }
                var fs = new List<string>();
                var acne = new Dictionary<string, float>(); var leak = new Dictionary<string, float>();
                foreach (var q in new[] { "Off", "Medium", "Ultra" })
                {
                    yield return SsLevel(q);
                    float[] mk = null;
                    yield return SsMask(x => mk = x);
                    int W = _ssMaskRt.width;
                    float A(int x, int y) => mk[(y * _ssMaskRt.height / _ssCam.pixelHeight) * W + x * W / _ssCam.pixelWidth];
                    acne[q] = lit.Count > 0 ? (float)lit.Count(pt => A(pt.x, pt.y) < 0.85f) / lit.Count : float.NaN;
                    leak[q] = dark.Count > 0 ? (float)dark.Count(pt => A(pt.x, pt.y) > 0.3f) / dark.Count : float.NaN;
                    fs.Add($"{q}: acne {acne[q] * 100f:0.00}% of {lit.Count} clearly lit, leaks {leak[q] * 100f:0.00}% of {dark.Count} clearly shadowed");
                    if (t < 20f) yield return Shot($"sun-acne-t{t:0}-{q}");
                }
                Info($"sun acne, the sun {e:0.0} degrees up: " + string.Join("; ", fs));
                foreach (var q in new[] { "Medium", "Ultra" })
                    Check($"sun acne: at {q} with the sun {e:0} degrees up, no acne on lit faces (under 0.5% of clearly lit pixels read under 0.85) and no light through (under 1% of clearly shadowed read over 0.3)",
                          acne[q] < 0.005f && leak[q] < 0.01f && lit.Count > 500 && dark.Count > 100, $"acne {acne[q] * 100f:0.00}%, leaks {leak[q] * 100f:0.00}%; the game's own {acne["Off"] * 100f:0.00}% and {leak["Off"] * 100f:0.00}%");
                Time.timeScale = 1f;

                // Peter-panning: the floor just behind the cube's shadow side.
                var c = cube.transform.position;
                var baseLine = c - _ssHS * 0.5f - Vector3.up * 0.5f;
                yield return SsPose(c - _ssHS * 2.2f + _ssAX * 1.4f + Vector3.up * 1.1f, baseLine - _ssHS * 0.1f);
                Time.timeScale = 0f;
                var gaps = new List<string>(); float worst = 0f;
                foreach (var q in new[] { "Off", "Medium", "Ultra" })
                {
                    yield return SsLevel(q);
                    float[] mk = null;
                    yield return SsMask(x => mk = x);
                    var vals = new[] { 0.01f, 0.02f, 0.05f, 0.1f, 0.2f }.Select(dd => SsAt(mk, baseLine - _ssHS * dd + Vector3.up * 0.001f)).ToArray();
                    gaps.Add($"{q} " + string.Join(" ", vals.Select(x => x.ToString("0.00"))));
                    if (q != "Off") worst = Mathf.Max(worst, vals.Max());
                }
                Info($"sun acne, the floor 1, 2, 5, 10 and 20 cm behind the cube's foot (the sun {e:0.0} degrees up): " + string.Join("; ", gaps));
                Check($"sun acne: no gap under the cube's shadow at its foot (the sun {e:0} degrees up: the floor 1 to 20 cm behind reads under 0.35 at Medium and Ultra)", worst < 0.35f, $"{worst:0.00}");
                Time.timeScale = 1f;
                SsDrop(made);
            }
            yield return SsLevel("Medium");
        }

        // ---------------------------------------------------------------- seam

        private IEnumerator SsSeam()
        {
            yield return SetTimeAndWait(30f);
            SsAxes();
            float e = SsElev;
            _ssFloor.SetActive(false);
            var rot = Quaternion.LookRotation(_ssHS, Vector3.up);
            var strip = SsBox("seam strip", _ssO + _ssAX * 100f - _ssHS * 12f - Vector3.up * 0.15f, new Vector3(260f, 0.3f, 16f), rot);
            var wall = SsBox("seam wall", _ssO + _ssAX * 100f - _ssHS * 5f + Vector3.up * 1.5f, new Vector3(260f, 3f, 0.4f), rot);
            Physics.SyncTransforms();
            float edgeOff = 5.2f + 3f / Mathf.Tan(e * Mathf.Deg2Rad);
            var eye = _ssO + _ssAX * (-25f) - _ssHS * edgeOff + Vector3.up * 10f;
            yield return SsPose(eye, _ssO + _ssAX * 40f - _ssHS * edgeOff);
            Time.timeScale = 0f;
            yield return SsReadProbe("seam");
            Info($"sun seam: the sun {e:0.0} degrees up; the edge {edgeOff:0.0} m from the stage's middle line");
            var res = new Dictionary<string, List<(float s, int c, float off, float wid, float core)>>();
            foreach (var q in SsLevels)
            {
                yield return SsLevel(q);
                float[] mk = null;
                yield return SsMask(x => mk = x);
                var l = new List<(float, int, float, float, float)>();
                for (float s = 3f; s <= 230f; s += 0.5f)
                {
                    var E = _ssO + _ssAX * (-25f + s) - _ssHS * edgeOff + Vector3.up * 0.002f;
                    var pr = SsProfile(mk, E + _ssHS * 1.2f, -_ssHS, 2.4f, 0.01f);
                    float core = SsAt(mk, E + _ssHS * 2.6f);
                    l.Add((s, SsCascade(E), pr.u50 - 1.2f, pr.u90 - pr.u10, core));
                }
                res[q] = l;
                if (q == "Off" || q == "Medium" || q == "Ultra") yield return Shot($"sun-seam-{q}");
            }
            // Each boundary: where the cascade changes along the line.
            var bounds = new List<(float s, int from)>();
            var l0 = res["Medium"];
            for (int i = 1; i < l0.Count; i++) if (l0[i].c != l0[i - 1].c) bounds.Add((l0[i].s, l0[i - 1].c));
            Info($"sun seam: cascade boundaries along the line at {string.Join(", ", bounds.Select(b => $"{b.s:0.0} m ({b.from} to {b.from + 1})"))}");
            var verdict = new Dictionary<string, (float jump, float ratio, float endStep)>();
            foreach (var q in SsLevels)
            {
                var l = res[q];
                float worstJump = 0f, worstRatio = 1f;
                var parts = new List<string>();
                foreach (var (bs, from) in bounds)
                {
                    if (from >= 3 || bs > 200f) continue;   // the last one is the shadows' end, judged below
                    float Med(Func<(float s, int c, float off, float wid, float core), float> f, float a, float b)
                    {
                        var v = l.Where(x => x.s >= a && x.s < b).Select(f).Where(x => !float.IsNaN(x)).OrderBy(x => x).ToList();
                        return v.Count > 0 ? v[v.Count / 2] : float.NaN;
                    }
                    // Across the boundary, 1.5 m each side.
                    float before = Med(x => x.off, bs - 1.5f, bs), after = Med(x => x.off, bs, bs + 1.5f);
                    float jump = Mathf.Abs(after - before);
                    float wb = Med(x => x.wid, bs - 1.5f, bs), wa = Med(x => x.wid, bs, bs + 1.5f);
                    float ratio = Mathf.Max(wa / wb, wb / wa);
                    parts.Add($"{from} to {from + 1} at {bs:0.0} m: the edge moves {jump * 100f:0.0} cm, width {wb * 100f:0.0} to {wa * 100f:0.0} cm");
                    if (!float.IsNaN(jump)) worstJump = Mathf.Max(worstJump, jump);
                    if (!float.IsNaN(ratio)) worstRatio = Mathf.Max(worstRatio, ratio);
                }
                // The end: the shadow's core over the last 100 m, its biggest change from one sample to the next (0.5 m).
                float endStep = 0f;
                for (int i = 1; i < l.Count; i++)
                    if (l[i].s > 100f && !float.IsNaN(l[i].core) && !float.IsNaN(l[i - 1].core)) endStep = Mathf.Max(endStep, Mathf.Abs(l[i].core - l[i - 1].core));
                var lastDark = l.Where(x => x.core < 0.5f).Select(x => x.s).DefaultIfEmpty(float.NaN).Max();
                var firstLit = l.Where(x => x.s > 60f && x.core > 0.9f).Select(x => x.s).DefaultIfEmpty(float.NaN).Min();
                Info($"sun seam {q}: {string.Join("; ", parts)}; the end: the core dark (under 0.5) to {lastDark:0.0} m, lit (over 0.9) from {firstLit:0.0} m, its biggest step {endStep:0.00}");
                verdict[q] = (worstJump, worstRatio, endStep);
            }
            foreach (var q in new[] { "Medium", "Ultra" })
            {
                var v = verdict[q];
                Check($"sun seam: at {q} no seam where the cascades meet (the edge moves under 3 cm and its width changes under x1.5 across each boundary)",
                      v.jump < 0.03f && v.ratio < 1.5f, $"worst {v.jump * 100f:0.0} cm, x{v.ratio:0.00}; the game's own {verdict["Off"].jump * 100f:0.0} cm, x{verdict["Off"].ratio:0.00}");
                Check($"sun seam: at {q} the shadows end softly past the last cascade (the core's biggest step per 0.5 m under 0.15)", v.endStep < 0.15f,
                      $"{v.endStep:0.00}; the game's own {verdict["Off"].endStep:0.00}");
            }
            Time.timeScale = 1f;
            SsDrop(new[] { strip, wall });
            _ssFloor.SetActive(true);
            yield return SsLevel("Medium");
        }

        // ---------------------------------------------------------------- contact

        private IEnumerator SsContact()
        {
            foreach (var t in new[] { 10f, 35f })
            {
                yield return SetTimeAndWait(t);
                SsAxes();
                float e = SsElev;
                var rot = Quaternion.LookRotation(_ssHS, Vector3.up);
                var at = _ssO + _ssHS * 3f - _ssAX * 6f;
                var plank = SsBox("plank", at + Vector3.up * 0.0125f, new Vector3(1.2f, 0.025f, 0.4f), rot);
                var pebble = SsBox("pebble", at + _ssAX * 0.9f + Vector3.up * 0.03f, Vector3.one * 0.06f, rot);
                var rod = SsBox("rod", at - _ssAX * 0.9f + Vector3.up * 0.01f, new Vector3(0.6f, 0.02f, 0.02f), rot);   // lying across the light
                Physics.SyncTransforms();
                var pts = new (string name, Vector3 p)[]
                {
                    ("plank 2 cm behind", at - _ssHS * 0.22f),
                    ("plank 5 cm behind", at - _ssHS * 0.25f),
                    ("pebble 3 cm behind", at + _ssAX * 0.9f - _ssHS * 0.06f),
                    ("pebble 10 cm behind", at + _ssAX * 0.9f - _ssHS * 0.13f),
                    ("rod 2 cm behind", at - _ssAX * 0.9f - _ssHS * 0.03f),
                    ("plank 30 cm behind", at - _ssHS * 0.5f),
                    ("pebble 15 cm aside", at + _ssAX * 1.05f - _ssHS * 0.06f),
                };
                var toL = SsToLight;
                var truth = pts.Select(x => Physics.Raycast(x.p + Vector3.up * 0.001f, toL, 50f, SsRayMask, QueryTriggerInteraction.Ignore)).ToArray();
                yield return SsPose(at - _ssHS * 2.4f + _ssAX * 0.3f + Vector3.up * 1.3f, at - _ssHS * 0.1f);
                Time.timeScale = 0f;
                var rows = new Dictionary<string, float[]>();
                foreach (var (q, c) in new[] { ("Off", "Off"), ("Medium", "Off"), ("Medium", "Medium"), ("Ultra", "Ultra") })
                {
                    yield return SsLevel(q, c);
                    float[] mk = null;
                    yield return SsMask(x => mk = x);
                    rows[$"{q}/{c}"] = pts.Select(x => SsAt(mk, x.p + Vector3.up * 0.001f)).ToArray();
                    if (t < 20f && q != "Ultra") yield return Shot($"sun-contact-{q}-contact{c}");
                }
                for (int i = 0; i < pts.Length; i++)
                    Info($"sun contact, the sun {e:0.0} up: {pts[i].name} (in shadow by a ray: {truth[i]}): " + string.Join(", ", rows.Select(kv => $"{kv.Key} {kv.Value[i]:0.00}")));
                var on = rows["Medium/Medium"]; var off = rows["Medium/Off"];
                int darker = 0, n = 0, falseDark = 0, nLit = 0;
                for (int i = 0; i < pts.Length; i++)
                    if (truth[i]) { n++; if (on[i] < 0.5f) darker++; }
                    else { nLit++; if (on[i] < 0.7f) falseDark++; }
                Check($"sun contact: with the sun {e:0} degrees up, contact shadows at Medium shadow the floor right behind small things (under 0.5 at all but one of the points a ray shows shadowed)",
                      n >= 2 && darker >= n - 1, $"{darker} of {n}; without contact: {string.Join(" ", off.Select(x => x.ToString("0.00")))}");
                Check($"sun contact: with the sun {e:0} degrees up, no contact shadow where a ray shows the floor lit (over 0.7 at every such point)",
                      nLit >= 1 && falseDark == 0, $"{falseDark} of {nLit} dark");
                Time.timeScale = 1f;
                SsDrop(new[] { plank, pebble, rod });
            }
            _ssC.SetSerializedValue("Medium");
            yield return SsLevel("Medium");
        }

        // ---------------------------------------------------------------- moon

        private IEnumerator SsMoon()
        {
            float bestT = 250f, bestE = -90f;
            foreach (var tm in new[] { 215f, 250f, 285f, 320f })
            {
                yield return SetTimeAndWait(tm);
                var mn = ModTime.Moon;
                float em = mn ? Mathf.Asin(-mn.transform.forward.y) * Mathf.Rad2Deg : -90f;
                Info($"sun moon: at {tm} the moon is {em:0.0} degrees up ({LightInfo(mn)})");
                if (em > bestE) { bestE = em; bestT = tm; }
            }
            yield return SetTimeAndWait(bestT);
            var moon = ModTime.Moon;
            if (!moon || !moon.isActiveAndEnabled || moon.shadows == LightShadows.None) { Check("sun moon: the moon shines and casts shadows at night", false, LightInfo(moon)); yield break; }
            SsUse(moon);
            var toL = -moon.transform.forward;
            float e = Mathf.Asin(toL.y) * Mathf.Rad2Deg;
            var hM = new Vector3(toL.x, 0f, toL.z).normalized; var aM = Vector3.Cross(Vector3.up, hM).normalized;
            const float poleH = 8f, half = 0.3f;
            var foot = _ssO - hM * 6f;
            var pole = SsBox("moon pole", foot + Vector3.up * (poleH / 2f), new Vector3(2f * half, poleH, 2f * half), Quaternion.LookRotation(hM, Vector3.up));
            Physics.SyncTransforms();
            float tipX = poleH / Mathf.Tan(e * Mathf.Deg2Rad);
            yield return SsPose(foot - hM * (tipX * 0.5f) + aM * 5f + Vector3.up * 4f, foot - hM * (tipX * 0.5f));
            Time.timeScale = 0f;
            SsSet("Debug", 9);
            float[] mk = null;
            yield return SsMask(x => mk = x);
            float vb = mk[2 * _ssMaskRt.width + _ssMaskRt.width / 2], vt = mk[(_ssMaskRt.height - 3) * _ssMaskRt.width + _ssMaskRt.width / 2];
            SsSet("Debug", 0);
            Check("sun moon: the moon's mask is drawn by the mod's shader (its debug v output reads back as a ramp)", Mathf.Abs(Mathf.Abs(vt - vb) - 1f) < 0.05f, $"{vb:0.000} to {vt:0.000}");
            var xs = new[] { 0.3f, 1f, 2f, tipX - 0.6f };
            var ws = new Dictionary<string, float[]>();
            foreach (var q in new[] { "Off", "Medium" })
            {
                yield return SsLevel(q);
                yield return SsMask(x => mk = x);
                ws[q] = xs.Select(x => { var pr = SsProfile(mk, foot - hM * (half + x) + aM * (half - 0.35f) + Vector3.up * 0.002f, aM, 0.8f, 0.004f); return pr.u90 - pr.u10; }).ToArray();
                yield return Shot($"sun-moon-{q}");
            }
            Info($"sun moon: the moon {e:0.0} degrees up, the pole's shadow {tipX:0.0} m long; 10-90 widths at {string.Join(", ", xs.Select(x => x.ToString("0.0")))} m: " +
                 string.Join("; ", ws.Select(kv => $"{kv.Key} {string.Join(" ", kv.Value.Select(w => (w * 100f).ToString("0.0")))} cm")));
            var m = ws["Medium"];
            Check("sun moon: at Medium the moon's shadow is soft by the same rule (wider at the tip than at the foot)", !float.IsNaN(m[0]) && !float.IsNaN(m[m.Length - 1]) && m[m.Length - 1] > 1.5f * m[0],
                  $"{m[0] * 100f:0.0} to {m[m.Length - 1] * 100f:0.0} cm");
            Time.timeScale = 1f;
            SsDrop(new[] { pole });
            SsUse(ModTime.Sun);
            yield return SsLevel("Medium");
        }

        // ---------------------------------------------------------------- views

        private IEnumerator SsViews()
        {
            _ssFloor.SetActive(false);
            var views = new (string name, Spot spot, float time)[]
            {
                ("street-morning", IslandSpots[1], 15f),
                ("street-low-sun", IslandSpots[1], 7f),
                ("village-close", Over("village-close", new Vector3(293, 31, 10), 9f, new Vector3(240, 26, -40)), 25f),
                ("village-low-sun", IslandSpots[0], 12f),
            };
            foreach (var (name, spot, time) in views)
            {
                yield return SetTimeAndWait(time);
                yield return SsPose(spot.Eye, spot.Look);
                yield return Wait(1f);
                Time.timeScale = 0f;
                NeutralLuts();
                foreach (var (q, c) in new[] { ("Off", "Off"), ("Medium", "Medium"), ("Ultra", "Ultra") })
                {
                    yield return SsLevel(q, c);
                    if (q == "Off") { yield return Wait(4f); SsHold(true); }   // Off's exposure for all three: like for like
                    yield return Frames(4);
                    NeutralLuts();
                    yield return Shot($"sun-view-{name}-{q}");
                }
                SsHold(false);
                Time.timeScale = 1f;
            }
            _ssFloor.SetActive(true);
            _ssC.SetSerializedValue("Medium");
            yield return SsLevel("Medium");
        }

        // ---------------------------------------------------------------- cost

        private IEnumerator SsCost()
        {
            yield return GpuTimerInit();
            if (!_gpuReady) { Skip("sun cost: the mask's GPU time", $"the D3D11 timer: {D3DTimer.Error ?? "doesn't start"}"); yield break; }
            _ssFloor.SetActive(false);
            yield return SetTimeAndWait(25f);
            var close = Over("village-close", new Vector3(293, 31, 10), 9f, new Vector3(240, 26, -40));
            yield return SsPose(close.Eye, close.Look);
            yield return Wait(1f);
            // Stamps round the sun's map and its mask, read from the timer's rows (the last camera to draw the sun's shadows
            // in a frame: player 1's, by the cameras logged in the setup).
            int mMap0 = GpuMarker(), mMap1 = GpuMarker(), mMask0 = GpuMarker(), mMask1 = GpuMarker();
            CommandBuffer Stamp(int m) { var cb = new CommandBuffer { name = "GO gpu stamp" }; cb.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpStampAuto, 0, m), IntPtr.Zero); return cb; }
            var stamps = new[] { (LightEvent.BeforeShadowMap, Stamp(mMap0)), (LightEvent.AfterShadowMap, Stamp(mMap1)), (LightEvent.BeforeScreenspaceMask, Stamp(mMask0)), (LightEvent.AfterScreenspaceMask, Stamp(mMask1)) };
            SsDisarm();
            _ssCbs.RemoveAll(x => x.Cb == _ssGrab);   // the grab would count in the mask's time
            _ssCbs.AddRange(stamps);
            SsArm();
            var rows = new List<string>();
            try
            {
                foreach (var (q, c) in new[] { ("Off", "Off"), ("Low", "Off"), ("Medium", "Off"), ("Medium", "Medium"), ("High", "High"), ("Ultra", "Ultra") })
                {
                    yield return SsLevel(q, c);
                    yield return Frames(10);
                    int w0; lock (D3DTimer.Lock) w0 = D3DTimer.Written;
                    GpuResult gr = null;
                    yield return GpuProfile($"sun cost {q}, contact {c}", r => gr = r);
                    _gpuNext = Math.Max(_gpuNext, mMask1 + 1);   // GpuProfile hands its markers back; ours stay
                    var map = new List<double>(); var mask = new List<double>();
                    lock (D3DTimer.Lock)
                    {
                        int w1 = D3DTimer.Written;
                        for (int r = Math.Max(w0, w1 - D3DTimer.Rows + 1); r < w1; r++)
                        {
                            int row = r % D3DTimer.Rows;
                            double f = D3DTimer.Results[row, 0];
                            if (f <= 0) continue;
                            ulong a0 = D3DTimer.Results[row, mMap0 + 1], a1 = D3DTimer.Results[row, mMap1 + 1], b0 = D3DTimer.Results[row, mMask0 + 1], b1 = D3DTimer.Results[row, mMask1 + 1];
                            if (a0 != 0 && a1 > a0) map.Add((a1 - a0) / f * 1000.0);
                            if (b0 != 0 && b1 > b0) mask.Add((b1 - b0) / f * 1000.0);
                        }
                    }
                    double Med(List<double> l) { l.Sort(); return l.Count > 0 ? l[l.Count / 2] : double.NaN; }
                    // The collector runs between the two mask stamps; the map's casters between the map's.
                    rows.Add($"{q}/contact {c}: the sun's map {Med(map):0.000} ms, the mask {Med(mask):0.000} ms ({mask.Count} frames); frame GPU {(gr != null ? gr.GpuMs : double.NaN):0.00} ms, frame {(gr != null ? gr.FrameMs : float.NaN):0.00} ms");
                }
            }
            finally
            {
                SsDisarm();
                foreach (var s in stamps) { _ssCbs.Remove(s); s.Item2.Release(); }
                _ssCbs.Add((LightEvent.AfterScreenspaceMask, _ssGrab));
                SsArm();
            }
            foreach (var r in rows) Info($"sun cost ({SystemInfo.graphicsDeviceName}, {_ssCam.pixelWidth}x{_ssCam.pixelHeight}): {r}");
            _ssFloor.SetActive(true);
            yield return SsLevel("Medium", "Medium");
        }
    }
}
