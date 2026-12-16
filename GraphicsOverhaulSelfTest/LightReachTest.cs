// Graphics Overhaul self-test, mode light-reach: the lamps' reach and their pop-in (LightReach.cs). The owner: "can you make
// so lights reach further? e.g. headlights seem to have a distance cutoff beyond which the light is cut off. It should respect
// the inverse square law, not cut off suddenly", and "i don't like lights popping in as i drive around the town".
//   1. falloff: at night over a white card in the air, a test point light and a test spot light (the game's range 10 m; a
//      headlight is a spot of range 60, and the law is the same in units of the range). The card's linear light along a line
//      away from each, times d^2 over n.l and the cone, is flat under the inverse square law. Out past the game's range it
//      stays within the smooth window's allowance and never steps more than the window's steepest slope allows; the same
//      line with the reach off shows the game's cut at its range (so the test can see a cut).
//   2. pop-in: the camera flown through the city and the village at night at 15 m/s (the player carried along, so the world
//      streams as when driving), linear and physical lighting on, lamp shadows at Ultra. Every frame, every point and spot
//      light's contribution as rendered (its intensity and range after the game and the mod, through the shader's falloff)
//      against the same light fully in. No light may rise faster than the designed eases allow.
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
        // ---- per-frame light records on player 1's camera (light-reach's pop-in; lamp-leak's render state and switches) ----

        private sealed class LwRec
        {
            public Light L; public bool Spot; public DynamicLight Dl; public string Path;
            public float R0, I0; public bool En0;     // at -7: after the game's per-camera writers, before LightReach (-6)
            public float IR, RR; public bool EnR;     // at +100: after every mod hook, what renders
            public LightShadows Sh; public float Str, Bias, NBias;
            public int Frame = -1;
            public float Authored = -1f;              // a LampPost's own intensity (before its night fade), if it has one
            public float DlMax, I0Max;                // the most seen of DynamicLight's actual intensity and of the game's
        }

        private readonly Dictionary<int, LwRec> _lw = new Dictionary<int, LwRec>();
        private ModCameraHook _lwPre, _lwPost, _lwAfter;
        private bool _lwAll;                      // list every light each frame (else only the records already in _lw)
        private Action<Camera> _lwOnPost;         // after the +100 record (light-reach's analysis)
        private Action<Camera> _lwBeforeExtra;    // lamp-leak's switches for this render
        private Action _lwAfterExtra;             // and putting them back
        private Vector4 _lwReach = Vector4.one;
        private static readonly int IdLwReach = Shader.PropertyToID("_GOLightReach"), IdLwLights = Shader.PropertyToID("_GOLinLights"),
                                    IdLwParams = Shader.PropertyToID("_GOLinParams");
        private float _lwU = 1f, _lwP = 1f;

        private LwRec LwAdd(Light l)
        {
            int id = l.GetInstanceID();
            if (_lw.TryGetValue(id, out var r)) return r;
            r = new LwRec { L = l, Spot = l.type == LightType.Spot, Dl = l.GetComponent<DynamicLight>(), Path = WxPath(l.transform) };
            var a = GiAuthoredIntensity(l);
            if (a.From == "LampPost") r.Authored = a.Value;
            _lw[id] = r;
            return r;
        }

        private void LwStart(bool all)
        {
            _lwAll = all;
            if (_lwPre != null) return;
            _lwPre = ModCameras.OnBeforeRender(this, "light watch pre", c =>
            {
                if (c.LocalPlayerId != 0 || !c.Camera) return;
                int f = Time.frameCount;
                if (_lwAll)
                    foreach (var l in UnityEngine.Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                        if (l.type == LightType.Point || l.type == LightType.Spot) LwAdd(l);
                foreach (var r in _lw.Values)
                {
                    if (!r.L) continue;
                    r.R0 = r.L.range; r.I0 = r.L.intensity; r.En0 = r.L.isActiveAndEnabled; r.Frame = f;
                    if (r.En0) r.I0Max = Mathf.Max(r.I0Max, r.I0);
                    if (r.Dl && GiDynAwake?.GetValue(r.Dl) is bool awake && awake && GiDynActual?.GetValue(r.Dl) is float da) r.DlMax = Mathf.Max(r.DlMax, da);
                }
            }, -7);
            _lwPost = ModCameras.OnBeforeRender(this, "light watch", c =>
            {
                if (c.LocalPlayerId != 0 || !c.Camera) return;
                int f = Time.frameCount;
                _lwReach = Shader.GetGlobalVector(IdLwReach);
                _lwU = Shader.GetGlobalVector(IdLwLights).w;    // the unshadowed point lights' scale (PointScaleNow), as last set
                _lwP = Shader.GetGlobalVector(IdLwParams).x;    // the lamps' scale (LampScaleNow): spots, and shadowed points'

                foreach (var r in _lw.Values)
                {
                    if (!r.L || r.Frame != f) continue;
                    r.IR = r.L.intensity; r.RR = r.L.range; r.EnR = r.L.isActiveAndEnabled;
                    r.Sh = r.L.shadows; r.Str = r.L.shadowStrength; r.Bias = r.L.shadowBias; r.NBias = r.L.shadowNormalBias;
                }
                _lwOnPost?.Invoke(c.Camera);
                _lwBeforeExtra?.Invoke(c.Camera);
            }, 100);
            _lwAfter = ModCameras.OnAfterRender(this, "light watch", c =>
            {
                if (c.LocalPlayerId != 0) return;
                _lwAfterExtra?.Invoke();
            }, 100);
            _undo.Add(new ModScopeless(LwStop));
        }

        private void LwStop()
        {
            _lwAfterExtra?.Invoke();
            _lwPre?.Dispose(); _lwPost?.Dispose(); _lwAfter?.Dispose();
            _lwPre = _lwPost = _lwAfter = null;
            _lwOnPost = null; _lwBeforeExtra = null; _lwAfterExtra = null;
            _lw.Clear();
        }

        /// <summary>An IDisposable from an action (for _undo).</summary>
        private sealed class ModScopeless : IDisposable
        {
            private Action _a;
            public ModScopeless(Action a) { _a = a; }
            public void Dispose() { var a = _a; _a = null; a?.Invoke(); }
        }

        // The shader's falloff for a point or spot at d from it (DeferredShading.shader, mode 0): with the reach k > 1, the
        // inverse square of the game's range under a smooth window at the rendered range R; else Unity's curve, nothing past R.
        private static float LwFalloff(float d, float R, float k)
        {
            if (R <= 1e-4f) return 0f;
            float s = d * d / (R * R);
            if (s >= 1f) return 0f;
            if (k > 1.001f) { float win = 1f - s * s; return win * win / (1f + 25f * s * k * k); }
            return 1f / (1f + 25f * s);
        }

        /// <summary>A light's contribution in one frame, about 0 to 1: as it renders, at half its game range, against the
        /// same light fully in. The intensity against its reference counts to the 2.2 (the linear shader takes pow(colour x
        /// intensity, 2.2)); the falloff is the shader's at the rendered range against the range the reach stretches it to (a
        /// light the reach hasn't listed yet renders at its game range under the stretched falloff, about 1/k^2 of itself); a
        /// shadowed point light's scale moves from the unshadowed one to the lamps' with its shadow's strength (the shader's
        /// lerp on _LightShadowData), against the scale of its state (shadowed or not).</summary>
        private static float LrContribution(in LrSample s, LwRec r, float iref, LrFrame fr, out float sfull)
        {
            sfull = 1f;
            if (!s.En || s.IR <= 0f || iref <= 1e-4f || s.R0 <= 1e-3f) return 0f;
            float k = r.Spot ? fr.KSpot : fr.KPoint;
            float kk = k > 1.001f ? k : 1f;
            float dref = 0.5f * s.R0;
            float full = LwFalloff(dref, kk * s.R0, kk);
            if (full <= 0f) return 0f;
            float scale = 1f;
            if (!r.Spot)
            {
                sfull = s.Sh ? fr.P : fr.U;
                float sc = s.Sh ? Mathf.Lerp(fr.U, fr.P, s.Str) : fr.U;
                scale = sfull > 1e-6f ? sc / sfull : 1f;
            }
            return Mathf.Pow(s.IR / iref, 2.2f) * LwFalloff(dref, s.RR, kk) / full * scale * LwEdge(fr, s.Pos);
        }

        // The shader's edge fade (DeferredShading.shader, _GOLightReach.zw): by the light's distance from the camera across
        // the render distance's square, from 1 at Inner to nothing at Edge, smoothstepped, on the light (not its intensity).
        private static float LwEdge(LrFrame fr, Vector3 lp)
        {
            if (fr.Edge <= 0f) return 1f;
            float cheb = Mathf.Max(Mathf.Abs(lp.x - fr.Cam.x), Mathf.Abs(lp.z - fr.Cam.z));
            float t = Mathf.Clamp01((cheb - fr.Edge) / Mathf.Min(-1e-3f, fr.Inner - fr.Edge));
            return t * t * (3f - 2f * t);
        }

        // ================================================================== the mode

        private IEnumerator LightReachTest()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            var reach = ModField("_reach");
            var lamp = ModField("_lampShadows");
            var lightOn = ModConfig("Lighting", "Enabled");
            var lampQ = ModConfig("Lighting", "LampShadows");
            bool loaded = _skyMode != null && clouds != null && _light1d != null && reach != null && lamp != null && lightOn != null && lampQ != null
                          && reach.GetType().GetField("PointReach") != null && reach.GetType().GetField("EdgeFade") != null;
            Check("light-reach: the mod is loaded with its lighting, LightReach and the lamp shadows", loaded);
            if (!loaded) yield break;
            var RT = reach.GetType();
            float spotWas = (float)RT.GetField("SpotReach").GetValue(reach), pointWas = (float)RT.GetField("PointReach").GetValue(reach);
            bool guardWas = (bool)lamp.GetType().GetField("Guard").GetValue(lamp);
            string modeWas = _skyMode.GetSerializedValue(), lightWas = lightOn.GetSerializedValue(), qWas = lampQ.GetSerializedValue();
            _restore.Add(() =>
            {
                RT.GetField("SpotReach").SetValue(reach, spotWas); RT.GetField("PointReach").SetValue(reach, pointWas);
                lamp.GetType().GetField("Guard").SetValue(lamp, guardWas);
                LightSet("Linear", false); LightSet("Physical", false); LightSet("LinearDebug", 0);
                _skyMode.SetSerializedValue(modeWas); lightOn.SetSerializedValue(lightWas); lampQ.SetSerializedValue(qWas);
                Force(clouds, null);
            });
            _restore.Insert(0, G3Teardown);
            Info($"light-reach: LightReach spot x{spotWas}, point x{pointWas}, edge fade {RT.GetField("EdgeFade").GetValue(reach)}; " +
                 $"render distance {(SaveGameManager.InstanceRaw?.GetGraphicsData()?.renderDistance ?? -1f):0.##}");
            yield return SetMode("Overhaul");
            lightOn.SetSerializedValue("true");
            yield return ClearWeather();
            Force(clouds, G1Clear);
            ShadowsOff();
            yield return Guard("light-reach falloff", LrFalloff(reach, lamp), 420f);
            LightSet("LinearDebug", 0);
            RT.GetField("SpotReach").SetValue(reach, spotWas); RT.GetField("PointReach").SetValue(reach, pointWas);
            lamp.GetType().GetField("Guard").SetValue(lamp, guardWas);
            G3Teardown();
            yield return Guard("light-reach pop-in", LrPopIn(reach, lampQ), 600f);
            LwStop();
            Unpin();
        }

        // ---- 1. the falloff ----

        private IEnumerator LrFalloff(object reach, object lamp)
        {
            var shader = Shader.Find("WobblyLife/Default/WobblyDiffuseTexture");
            if (!shader) { Check("light-reach falloff: the game's WobblyDiffuseTexture shader is loaded", false); yield break; }
            // Linear on, physical off: the lamps' scales are the game's look, fixed, and the reach runs wherever linear does.
            // The guard off: an unshadowed point light then takes one scale everywhere (the guard would vary it by pixel).
            LightSet("Linear", true); LightSet("Physical", false);
            lamp.GetType().GetField("Guard").SetValue(lamp, false);
            // A clean card: fresh snow's bumped normals and wet ground's sheen made single pixels at this grazing light read
            // anything from 0 to twice the law, the same with the reach on and off (run lightreach-a-1.2: q/A 0.30 and 0.24 at
            // 0.70 r, 0 and 0 at 0.93 r), so they measured the card, not the light.
            var snowOn = ModConfig("Weather", "FreshSnow"); var wetOn = ModConfig("Weather", "Wetness");
            string snowWas = snowOn?.GetSerializedValue(), wetWas = wetOn?.GetSerializedValue();
            _restore.Add(() => { if (snowOn != null) snowOn.SetSerializedValue(snowWas); if (wetOn != null) wetOn.SetSerializedValue(wetWas); });
            snowOn?.SetSerializedValue("false"); wetOn?.SetSerializedValue("false");
            yield return SetTimeAndWait(270f);
            yield return MoveTo(IslandSpots[0].Stand);
            var c = G3RigCentre;
            G3Plane(shader, c, Vector3.up, 64f, Color.white);
            // Nearly straight down (a little tilt keeps LookRotation's up defined), the line along the screen's x.
            yield return Pin(c + new Vector3(-1f, 34f, -4f), c + new Vector3(-1f, 0f, 0f));
            yield return Frames(20);
            var cam = G1Cam();
            if (!G3Runs(cam, "reach falloff")) yield break;
            const float r0 = 10f, h = 2.5f;
            var lp = c + new Vector3(-14f, h, 0f);
            var aim = new Vector3(Mathf.Cos(25f * Mathf.Deg2Rad), -Mathf.Sin(25f * Mathf.Deg2Rad), 0f);
            var point = G3Light("reach point", LightType.Point, lp, Quaternion.identity, Color.white, 1.4f, r0);
            var spot = G3Light("reach spot", LightType.Spot, lp, Quaternion.LookRotation(aim, Vector3.up), Color.white, 1.4f, r0, 100f);
            var rhos = new List<float>();
            for (float x = 0.5f; x <= 26.01f; x += 0.25f) rhos.Add(x);
            var RT = reach.GetType();
            float k0 = (float)RT.GetField("SpotReach").GetValue(reach), k1 = (float)RT.GetField("PointReach").GetValue(reach);
            foreach (var lampL in new[] { point, spot })
            {
                string name = lampL.type == LightType.Spot ? "spot" : "point";
                float k = lampL.type == LightType.Spot ? k0 : k1;
                float[] e = null, ec = null, cone = null;
                yield return LrLine(cam, lampL, c.y, rhos, $"{name}-reach", (a, b) => { e = a; cone = b; });
                RT.GetField("SpotReach").SetValue(reach, 1f); RT.GetField("PointReach").SetValue(reach, 1f);
                yield return LrLine(cam, lampL, c.y, rhos, $"{name}-game", (a, b) => ec = a);
                RT.GetField("SpotReach").SetValue(reach, k0); RT.GetField("PointReach").SetValue(reach, k1);
                if (e == null || ec == null) { Check($"light-reach falloff {name}: the card is read with the reach on and off", false); continue; }
                // q = E d^2 / (n.l x cone): flat under the inverse square law. A point light has no cone (1); a spot's cone is
                // its direction's alone, read where the stretched light covers the card and used for both lines. Where the
                // cone is unknown (past the stretched light) or under 0.3 (its edge), q is 0 if nothing lights the card, else NaN.
                float[] Q(float[] ev)
                {
                    var q = new float[ev.Length];
                    for (int i = 0; i < ev.Length; i++)
                    {
                        float d = Mathf.Sqrt(rhos[i] * rhos[i] + h * h), nl = h / d;
                        float cn = lampL.type == LightType.Spot ? cone[i] : 1f;
                        q[i] = cn >= 0.3f ? ev[i] * d * d / (nl * cn) : ev[i] <= 1e-6f ? 0f : float.NaN;
                    }
                    return q;
                }
                LrJudge(name, k, r0, h, rhos, Q(e), Q(ec), cone);
            }
            LightSet("Linear", false);
        }

        /// <summary>One lamp's line: the lamp's linear light per point (raw, no specular, on less off) and the probe's cone.</summary>
        private IEnumerator LrLine(Camera cam, Light lampL, float cardY, List<float> rhos, string label, Action<float[], float[]> done)
        {
            var lp = lampL.transform.position;
            var pts = rhos.Select(r => new Vector3(lp.x + r, cardY, lp.z)).ToArray();
            int w = cam.pixelWidth, hh = cam.pixelHeight;
            Vector2 Px(Vector3 p) { var s = cam.WorldToScreenPoint(p); return new Vector2(s.x, s.y); }
            Color[] Read(Color[] px) => px == null ? null : pts.Select(p => G1At(px, w, hh, Px(p), 2)).ToArray();   // a 5 x 5 patch
            foreach (var l in _g3Objects.Select(o => o ? o.GetComponent<Light>() : null)) if (l) l.enabled = false;
            Color[] pOff = null, pOn = null, xOff = null, xOn = null;
            LightSet("LinearDebug", G3Raw | G3NoSpec | G3Probe); yield return Frames(4);
            yield return G3Grab(cam, CameraEvent.AfterLighting, r => pOff = Read(r));
            LightSet("LinearDebug", G3Raw | G3NoSpec); yield return Frames(4);
            yield return G3Grab(cam, CameraEvent.AfterLighting, r => xOff = Read(r));
            lampL.enabled = true;
            yield return G3Wait(1.3f);   // LightReach finds a new root's lights the frame it appears and eases a light switched on after a second off in over 0.4 s
            yield return G3Grab(cam, CameraEvent.AfterLighting, r => xOn = Read(r));
            yield return Shot($"reach-{label}");
            LightSet("LinearDebug", G3Raw | G3NoSpec | G3Probe); yield return Frames(4);
            yield return G3Grab(cam, CameraEvent.AfterLighting, r => pOn = Read(r));
            LightSet("LinearDebug", 0);
            yield return Frames(4);
            yield return Shot($"reach-{label}-screen");
            lampL.enabled = false;
            var rv = Shader.GetGlobalVector(IdLwReach);
            Info($"light-reach line {label}: listed by LightReach {Prop(ModField("_reach"), "LastCount")}, _GOLightReach now {rv}");
            if (pOff == null || pOn == null || xOff == null || xOn == null) { done(null, null); yield break; }
            var e = new float[pts.Length];
            var cone = new float[pts.Length];
            for (int i = 0; i < pts.Length; i++)
            {
                e[i] = Mathf.Max(0f, Lum(xOn[i] - xOff[i]));
                cone[i] = (pOn[i] - pOff[i]).b;
            }
            done(e, cone);
        }

        private void LrJudge(string name, float k, float r0, float h, List<float> rhos, float[] q, float[] qc, float[] cone)
        {
            var u = rhos.Select(r => Mathf.Sqrt(r * r + h * h) / r0).ToArray();   // distance in units of the game's range
            float Median(float[] v, float a, float b)
            {
                var s = v.Where((x, i) => u[i] >= a && u[i] <= b && !float.IsNaN(x)).OrderBy(x => x).ToList();
                return s.Count == 0 ? float.NaN : s[s.Count / 2];
            }
            // The reference: the flat stretch before the game's own curve starts its fade (0.8 of the range, from light-g3's
            // probe: 0.81 of the formula at 0.84, 0.35 at 0.93, 0.1 at 0.98).
            float A = Median(q, 0.5f, 0.75f), Ac = Median(qc, 0.5f, 0.75f);
            var sb = new StringBuilder();
            for (int i = 0; i < u.Length; i++)
                sb.Append($"[d/r {u[i]:0.000}: q/A {q[i] / A:0.###}, game {qc[i] / Ac:0.###}, cone {cone[i]:0.##}] ");
            Info($"light-reach falloff {name} (reach x{k}): A {A:0.####} (game {Ac:0.####}); {sb}");
            if (float.IsNaN(A) || A <= 0f || float.IsNaN(Ac) || Ac <= 0f)
            {
                Check($"light-reach falloff {name}: the lamp lights the card at half its range", false, $"A {A}, game {Ac}");
                return;
            }
            // Inverse square past the game's range: q/A in [0.7, 1.2] from 0.5 to 1.25 of the range. The shader's softened
            // law 1/(1 + 25 d^2/r^2) puts q at 0.86 of its far value at 0.5 r and 0.98 at 1.25 r (so up to 1.16 x A); its smooth
            // window at k r takes 28% off at 1.25 r for a point (k 2) and 12% for a spot (k 2.5): 0.7 is that with a small
            // margin. The game's curve is 0 past r.
            var law = Enumerable.Range(0, u.Length).Where(i => u[i] >= 0.5f && u[i] <= 1.25f && !float.IsNaN(q[i])).ToList();
            var bad = law.Where(i => q[i] / A < 0.7f || q[i] / A > 1.2f).Select(i => $"{u[i]:0.00}: {q[i] / A:0.00}").ToList();
            Check($"light-reach falloff {name}: the light follows the inverse square law out to 1.25 x the game's range (q/A 0.7 to 1.2 from 0.5 to 1.25 r)",
                  law.Count >= 10 && bad.Count == 0, $"{law.Count} points, off: {(bad.Count == 0 ? "none" : string.Join(", ", bad.Take(12)))}");
            // Where q falls to half: the light's reach in units of the game's range. The window halves q near 0.75 k r (1.5 for
            // a point, 1.9 for a spot); 1.3 is well past the game's 1.0.
            float half = float.NaN;
            for (int i = 1; i < u.Length; i++)
                if (u[i] > 0.9f && !float.IsNaN(q[i]) && !float.IsNaN(q[i - 1]) && q[i - 1] / A >= 0.5f && q[i] / A < 0.5f)
                { float t = (q[i - 1] / A - 0.5f) / Mathf.Max(1e-6f, (q[i - 1] - q[i]) / A); half = Mathf.Lerp(u[i - 1], u[i], t); break; }
            float halfGame = float.NaN;
            for (int i = 1; i < u.Length; i++)
                if (u[i] > 0.5f && !float.IsNaN(qc[i]) && !float.IsNaN(qc[i - 1]) && qc[i - 1] / Ac >= 0.5f && qc[i] / Ac < 0.5f)
                { float t = (qc[i - 1] / Ac - 0.5f) / Mathf.Max(1e-6f, (qc[i - 1] - qc[i]) / Ac); halfGame = Mathf.Lerp(u[i - 1], u[i], t); break; }
            Check($"light-reach falloff {name}: the light reaches past the game's range (q at half its flat value beyond 1.3 r)",
                  !float.IsNaN(half) && half >= 1.3f, $"half at {half:0.00} r (the window's design about {0.75f * k:0.00} r); the game's at {halfGame:0.00} r");
            // No sudden cut: the steepest drop of q/A between neighbours (0.25 m, about 0.025 r apart) from 0.5 r out. The
            // window's steepest is 2.42/k per r, 0.03 (point) and 0.024 (spot) a step; the game's fade (light-g3's probe) is
            // about 0.13 a step, and a hard cut 0.9 or more. 0.08 sits between.
            float worst = 0f; string at = ""; int cliffs = 0;
            float worstC = 0f;
            for (int i = 0; i + 1 < u.Length; i++)
            {
                if (u[i] < 0.5f) continue;
                float a = float.IsNaN(q[i]) ? 0f : q[i] / A, b = float.IsNaN(q[i + 1]) ? 0f : q[i + 1] / A;
                if (float.IsNaN(q[i]) && float.IsNaN(q[i + 1])) continue;
                if (a - b > worst) { worst = a - b; at = $"{u[i]:0.00} to {u[i + 1]:0.00} r ({a:0.00} to {b:0.00})"; }
                if (a > 0.3f && b < 0.05f) cliffs++;
                float ac = float.IsNaN(qc[i]) ? 0f : qc[i] / Ac, bc = float.IsNaN(qc[i + 1]) ? 0f : qc[i + 1] / Ac;
                worstC = Mathf.Max(worstC, ac - bc);
            }
            Check($"light-reach falloff {name}: no sudden cut (no step of q/A over 0.08 between points 0.25 m apart, none from over 0.3 to under 0.05)",
                  worst <= 0.08f && cliffs == 0, $"steepest {worst:0.000} at {at}; {cliffs} cliffs; the game's falloff here steps {worstC:0.000}");
            // The control: the same line with the reach off ends at the game's range, so this test can see a cut.
            float pastGame = Enumerable.Range(0, u.Length).Where(i => u[i] >= 1.02f && u[i] <= 1.25f && !float.IsNaN(qc[i])).Select(i => qc[i] / Ac).DefaultIfEmpty(float.NaN).Max();
            Check($"light-reach falloff {name}: the control (reach off) shows the game's cut (q/A under 0.1 from 1.02 to 1.25 r)",
                  !float.IsNaN(pastGame) && pastGame < 0.1f, $"most {pastGame:0.000}");
        }

        // ---- 2. pop-in ----

        private sealed class LrPop { public string Path; public bool Spot; public float From, To, Dt, Dist, Cheb, IR, IRef, R0, RR; public bool Listed, Game, Chunk; }
        private struct LrSample { public int Ord; public float IR, I0, RR, R0, Str; public bool Sh, En; public Vector3 Pos; }
        private sealed class LrFrame { public float Dt, KSpot, KPoint, Edge, Inner, U, P; public Vector3 Cam; public bool First; }

        private bool _lrRecording, _lrFirst;

        private IEnumerator LrPopIn(object reach, BepInEx.Configuration.ConfigEntryBase lampQ)
        {
            LightSet("Linear", true); LightSet("Physical", true);
            lampQ.SetSerializedValue("Ultra");
            yield return SetTimeAndWait(210f);
            var lastCount = reach.GetType().GetProperty("LastCount");
            var linearOn = _light1d.GetType().GetMethod("LinearOn");
            // Recorded every frame (the hook after every mod's): the frame's globals, and each light on in it. Judged after the
            // drives, against each light's reference over the whole drive.
            var framesL = new List<LrFrame>();
            var listedL = new List<int>();
            var samples = new Dictionary<int, List<LrSample>>();
            int linearFrames = 0;
            _lwOnPost = cam =>
            {
                if (!_lrRecording) return;
                int f = Time.frameCount, ord = framesL.Count;
                framesL.Add(new LrFrame { Dt = Mathf.Max(Time.deltaTime, Time.unscaledDeltaTime), KSpot = _lwReach.x, KPoint = _lwReach.y, Edge = _lwReach.z, Inner = _lwReach.w, U = _lwU, P = _lwP,
                                          Cam = cam.transform.position, First = _lrFirst });
                _lrFirst = false;
                listedL.Add((int)lastCount.GetValue(reach));
                if ((bool)linearOn.Invoke(_light1d, new object[] { cam })) linearFrames++;
                foreach (var kv in _lw)
                {
                    var r = kv.Value;
                    if (!r.L || r.Frame != f || !r.EnR || r.IR <= 0f) continue;
                    if (!samples.TryGetValue(kv.Key, out var list)) samples[kv.Key] = list = new List<LrSample>();
                    list.Add(new LrSample { Ord = ord, IR = r.IR, I0 = r.I0, RR = r.RR, R0 = r.R0, Str = r.Str, Sh = r.Sh != LightShadows.None, En = r.EnR,
                                            Pos = r.L.transform.position });
                }
            };
            LwStart(true);
            float flown = 0f;
            foreach (var (name, stand) in new[] { ("city", IslandSpots[2].Stand), ("village", IslandSpots[1].Stand) })
                yield return Guard($"light-reach drive {name}", LrDrive(name, stand, 15f, m => flown += m), 240f);
            _lrRecording = false;
            _lwOnPost = null;

            // The judgement. The allowance: the fastest designed eases are the game's chunk fade (intensity 1/s, 2.2/s at
            // most raised to the 2.2) with the shader's edge fade (a smoothstep over 30 m at 15 m/s, 0.75/s on the light) at
            // the edge of the lit square, 3/s together; nearer in, LightReach's ease of a newly found light (from nothing to
            // full over 0.4 s, 2.5/s) and the lamp shadows' blend as a shadow fades in over 0.4 s (2.5/s at most). 3.5/s, plus
            // 0.05 a frame for the model's rounding. A light from nothing to full in a frame is a step of 1.
            var pops = new List<LrPop>(); var hard = new List<LrPop>(); var outs = new List<LrPop>();
            var on = new int[framesL.Count]; var lit = new int[framesL.Count]; var unlisted = new int[framesL.Count];
            int entered = 0;
            foreach (var kv in samples)
            {
                if (!_lw.TryGetValue(kv.Key, out var r)) continue;
                var list = kv.Value;
                // The light fully in: a LampPost's own intensity, else DynamicLight's actual intensity (stable for a light
                // without a LampPost: the game puts it back before switching the light off), else the most the game gave it.
                float iref = r.Authored > 0f ? r.Authored : r.DlMax > 0f ? r.DlMax : list.Max(x => x.I0);
                float cPrev = 0f, sPrev = 1f, i0Prev = 0f; int oPrev = -10;
                LrPop Pop(in LrSample s, float from, float to)
                {
                    var fr = framesL[s.Ord];
                    var lp = s.Pos;
                    float k = r.Spot ? fr.KSpot : fr.KPoint;
                    return new LrPop { Path = r.Path, Spot = r.Spot, From = from, To = to, Dt = fr.Dt, Dist = (lp - fr.Cam).magnitude,
                                       Cheb = Mathf.Max(Mathf.Abs(lp.x - fr.Cam.x), Mathf.Abs(lp.z - fr.Cam.z)), IR = s.IR, IRef = iref, R0 = s.R0, RR = s.RR,
                                       Listed = !(k > 1.001f) || s.RR > s.R0 * 1.01f, Game = s.I0 / iref - i0Prev > 0.5f, Chunk = r.Dl != null };
                }
                for (int j = 0; j < list.Count; j++)
                {
                    var s = list[j];
                    var fr = framesL[s.Ord];
                    float c = LrContribution(s, r, iref, fr, out float sfull);
                    float k = r.Spot ? fr.KSpot : fr.KPoint;
                    on[s.Ord]++;
                    if (c > 0.01f) lit[s.Ord]++;
                    if (k > 1.001f && s.RR <= s.R0 * 1.01f) unlisted[s.Ord]++;
                    // Rendered last frame: its value then, in this frame's terms (a shadowed point light's state can change
                    // between frames; the screen doesn't). Not rendered last frame: from nothing. A drive's first frame isn't judged.
                    bool cont = oPrev == s.Ord - 1;
                    float prev = cont ? cPrev * (sfull > 1e-6f ? sPrev / sfull : 1f) : 0f;
                    float i0p = cont ? i0Prev : 0f;
                    i0Prev = i0p;
                    if (!fr.First)
                    {
                        float allowed = 0.05f + 3.5f * fr.Dt;
                        if (c - prev > allowed) pops.Add(Pop(s, prev, c));
                        if (prev < 0.05f && c > 0.9f) hard.Add(Pop(s, prev, c));
                        if (prev - c > allowed) outs.Add(Pop(s, prev, c));
                        if (prev < 0.5f && c >= 0.5f) entered++;
                    }
                    // Gone next frame (and not at a drive's end): a drop to nothing.
                    bool last = j + 1 >= list.Count || list[j + 1].Ord != s.Ord + 1;
                    if (last && s.Ord + 1 < framesL.Count && !framesL[s.Ord + 1].First && c > 0.05f + 3.5f * framesL[s.Ord + 1].Dt)
                        outs.Add(new LrPop { Path = r.Path, Spot = r.Spot, From = c, To = 0f, Dt = framesL[s.Ord + 1].Dt, IR = 0f, IRef = iref, R0 = s.R0, RR = s.RR, Listed = true });
                    cPrev = c; sPrev = sfull; i0Prev = s.I0 / iref; oPrev = s.Ord;
                }
            }
            int frames = framesL.Count;
            string P(LrPop p) => $"'{p.Path}' {(p.Spot ? "spot" : "point")} {p.From:0.00} to {p.To:0.00} in {p.Dt * 1000f:0} ms at {p.Dist:0} m " +
                                 $"(square {p.Cheb:0} m), intensity {p.IR:0.##} of {p.IRef:0.##}, range {p.R0:0.#} to {p.RR:0.#}{(p.Listed ? "" : ", not stretched")}" +
                                 $"{(p.Game ? ", the game's own switch" : "")}{(p.Chunk ? ", a chunk's light" : "")}";
            string Q3(IEnumerable<int> v) { var o = v.OrderBy(x => x).ToList(); return o.Count == 0 ? "-" : $"{o[0]} / {o[o.Count / 2]} / {o[o.Count - 1]}"; }
            long onSum = on.Sum(x => (long)x), unSum = unlisted.Sum(x => (long)x);
            Info($"light-reach pop-in: {frames} frames ({linearFrames} on the linear path), {flown:0} m flown, {samples.Count} lights seen on; lights on per frame " +
                 $"{Q3(on)} (min / median / max), contributing {Q3(lit)}; listed by LightReach {Q3(listedL)}; " +
                 $"light-frames on but not stretched (not listed yet: about 1/k^2 of themselves) {unSum} of {onSum} ({(onSum > 0 ? (double)unSum / onSum : 0):P2}); " +
                 $"{entered} times a light rose through half; scales: unshadowed points {framesL.Select(x => x.U).DefaultIfEmpty(0f).Average():0.###}, lamps {framesL.Select(x => x.P).DefaultIfEmpty(0f).Average():0.###}");
            Info($"light-reach pop-in: {pops.Count} rises over the ease ({pops.Count(p => p.Game)} the game's own switch, {pops.Count(p => !p.Listed)} not stretched yet), " +
                 $"{hard.Count} from off to full in one frame, {outs.Count} drops over it; worst rises: " +
                 string.Join("; ", pops.OrderByDescending(p => p.To - p.From).Take(10).Select(P)));
            if (outs.Count > 0) Info("light-reach pop-in: worst drops: " + string.Join("; ", outs.OrderByDescending(p => p.From - p.To).Take(5).Select(P)));
            if (frames == 0) { Skip("light-reach pop-in", "no drive ran (no open line from either stand)"); yield break; }
            // 120 m: one drive's least (60 m out and back); a run needs enough frames to see lights come in.
            bool ran = frames >= 600 && linearFrames >= 0.9f * frames && flown >= 120f;
            Check("light-reach pop-in: the drive ran (600 frames or more, 90% on the linear path, 120 m or more flown)", ran,
                  $"{frames} frames, {linearFrames} linear, {flown:0} m");
            if (!ran) yield break;
            // A drive with no light coming in judges nothing: the town's lamps must rise through half at least 5 times.
            if (entered < 5) { Skip("light-reach pop-in: no light rises faster than its ease", $"only {entered} lights came in during the drive"); yield break; }
            // Events aren't pop-in: the game switching one of its own lights on that isn't a chunk's (a car's headlights, an
            // emergency light's flash) is its design, crisp in the game too. Pop-in is lights coming in by distance: the
            // chunks' lights (DynamicLight), which the game switches by the camera's square, and any light's rise while it
            // stays on (listing, stretching, the shadows' blend). Those fail.
            bool Event(LrPop p) => p.Game && !p.Chunk;
            var popsD = pops.Where(p => !Event(p)).ToList(); var hardD = hard.Where(p => !Event(p)).ToList();
            var ev = pops.Where(Event).ToList();
            Info($"light-reach pop-in: {ev.Count} rises are the game switching its own lights on (not chunks'); worst: " +
                 string.Join("; ", ev.OrderByDescending(p => p.To - p.From).Take(5).Select(P)));
            Check("light-reach pop-in: no light's contribution rises faster than the designed eases (0.05 + 3.5/s x the frame time)", popsD.Count == 0,
                  $"{popsD.Count} rises in {frames} frames (and {ev.Count} the game's switches of its own lights); worst: {string.Join("; ", popsD.OrderByDescending(p => p.To - p.From).Take(5).Select(P))}");
            Check("light-reach pop-in: no light goes from off (under 0.05) to full (over 0.9) in one frame", hardD.Count == 0,
                  $"{hardD.Count}; {string.Join("; ", hardD.Take(5).Select(P))}");
        }

        /// <summary>One drive: from the stand along its most open line at 3 m over the ground, out and back at the speed, the
        /// player carried along under the camera once a second.</summary>
        private IEnumerator LrDrive(string name, Vector3 stand, float speed, Action<float> flownOut)
        {
            yield return MoveTo(stand);
            var ch = Player1() ? Player1().GetPlayerCharacter() : null;
            if (!ch) { Check($"light-reach drive {name}: player 1 has a character", false); yield break; }
            var p0 = ch.GetPlayerTransform().position;
            var eye0 = p0 + Vector3.up * 3f;
            var open = OpenHeading(eye0, 0f, 320f);
            var dir = new Vector3(open.Dir.x, 0f, open.Dir.z).normalized;
            float len = Mathf.Min(open.Run - 15f, 240f);
            Info($"light-reach drive {name}: from ({p0.x:0},{p0.y:0},{p0.z:0}) toward ({dir.x:0.00},{dir.z:0.00}), open {open.Run:0} m, flying {len:0} m out and back at {speed} m/s");
            if (len < 60f) { Skip($"light-reach drive {name}", $"no open line of 75 m from the stand (best {open.Run:0} m)"); yield break; }
            int n = Mathf.CeilToInt(len) + 2;
            var gy = new float[n];
            for (int i = 0; i < n; i++)
            {
                var q = eye0 + dir * i;
                gy[i] = Physics.Raycast(new Vector3(q.x, q.y + 40f, q.z), Vector3.down, out var hit, 120f, ~0, QueryTriggerInteraction.Ignore) ? hit.point.y : (i > 0 ? gy[i - 1] : p0.y);
            }
            // 3 m over the highest ground within 6 m, then smoothed: the camera clears cars and kerbs without bobbing.
            var top = new float[n];
            for (int i = 0; i < n; i++) { float m = float.MinValue; for (int j = Mathf.Max(0, i - 6); j <= Mathf.Min(n - 1, i + 6); j++) m = Mathf.Max(m, gy[j]); top[i] = m + 3f; }
            var ey = new float[n];
            for (int i = 0; i < n; i++) { float s = 0f; int c = 0; for (int j = Mathf.Max(0, i - 4); j <= Mathf.Min(n - 1, i + 4); j++) { s += top[j]; c++; } ey[i] = s / c; }
            Vector3 EyeAt(float s)
            {
                s = Mathf.Clamp(s, 0f, len);
                int i = Mathf.Min((int)s, n - 2);
                var e = eye0 + dir * s;
                e.y = Mathf.Lerp(ey[i], ey[i + 1], s - i);
                return e;
            }
            yield return Pin(EyeAt(0f), EyeAt(0f) + dir * 20f + Vector3.down * 2f);
            yield return Wait(3f);   // the reach's and the lamp shadows' lists, the chunks' fades
            yield return Shot($"reach-drive-{name}-start");
            _lrFirst = true; _lrRecording = true;
            float t0 = Time.unscaledTime, lastCarry = -10f, total = 2f * len / speed, last = 0f;
            try
            {
                while (true)
                {
                    float t = Time.unscaledTime - t0;
                    if (t > total) break;
                    float s = t * speed;
                    bool back = s > len;
                    float at = back ? 2f * len - s : s;
                    var heading = back ? -dir : dir;
                    var e = EyeAt(at);
                    if (_focusGo) _focusGo.transform.SetPositionAndRotation(e, Quaternion.LookRotation(heading * 20f + Vector3.down * 2f, Vector3.up));
                    if (t - lastCarry >= 1f)
                    {
                        lastCarry = t;
                        var c2 = Player1() ? Player1().GetPlayerCharacter() : null;
                        if (c2)
                        {
                            float g = Physics.Raycast(e, Vector3.down, out var gh, 20f, ~0, QueryTriggerInteraction.Ignore) ? gh.point.y : e.y - 3f;
                            UnitySingleton<GameInstance>.Instance.ForceNoLoadingDelay();
                            c2.SetPlayerPositionAndRotation(new Vector3(e.x, g + 0.3f, e.z), Quaternion.LookRotation(heading), true);
                        }
                    }
                    last = s;
                    yield return null;
                }
            }
            finally { _lrRecording = false; flownOut(Mathf.Min(last, 2f * len)); }
            Info($"light-reach drive {name}: done, {Mathf.Min(last, 2f * len):0} m in {Time.unscaledTime - t0:0.0} s");
        }
    }
}
