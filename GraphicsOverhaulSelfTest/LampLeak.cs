// Graphics Overhaul self-test, mode lamp-leak: light escaping buildings from their indoor lights at night (the owner: "the
// garage lights should be fixed to cast shadows", "there are tiny gaps at the edges through which light escapes", and on
// 2026-12-16 "that light bleed in buildings is so annoying, i wonder if normals aren't calculated properly on the meshes, or
// there are tiny like 1mm gaps between walls or something"). Physical model on, lamp shadows at Ultra.
//   1. Views: the three fixed ones by the village, and the leakiest ones scouted from the indoor point lights near the village
//      and the city (the garage whose roof edge leaked in light-g11 first): for each light, an eye outside its nearest wall,
//      low and high, measured with every point light physical and no guard or shadows (the leak at its worst) and with the
//      mod's settings.
//   2. In each view, each variant against the same frame with the view's indoor lights switched off for the render (in a
//      camera hook after the game's and the mod's, put back after it, so the game can't switch them back on): the pixels
//      the indoor lights brighten, and of those the leak, the pixels whose surface can't see any of those lights (every
//      line to them blocked by a wall or roof that isn't glass).
//   3. The cause (LampLeakCause.cs), in the leakiest view: which lights leak, their state as rendered (shadowed, range
//      stretched, bias), a depth cube from each (real gaps, slivers along seams, one-sided walls, what casts that frame),
//      the G-buffer normals at the leaking pixels against the depth's, and the leak with every light of the building
//      shadowed, the reach off, the bias halved.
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
        private object _lkLamp, _lkReach;
        private readonly HashSet<Light> _lkOff = new HashSet<Light>();
        private readonly List<Light> _lkOffDone = new List<Light>();
        private readonly List<Light> _lkForce = new List<Light>();
        private struct LkSaved { public Light L; public LightShadows Sh; public float Str, Bias, NBias, Near; public LightShadowResolution Res; }
        private readonly List<LkSaved> _lkForced = new List<LkSaved>();
        private readonly List<(Renderer R, ShadowCastingMode Was)> _lkCastSaved = new List<(Renderer, ShadowCastingMode)>();
        private List<MeshRenderer> _lkCasters;       // the opaque meshes near the view (for the forced lights' two-sided cast)
        private readonly Dictionary<Renderer, ShadowCastingMode> _lkModes = new Dictionary<Renderer, ShadowCastingMode>();
        private List<Renderer> _lkWatchR;             // renderers whose casting mode is recorded as rendered (the cause's building)
        private const int LkMask = ~((1 << 2) | (1 << 5));   // not Ignore Raycast, not UI

        private sealed class LkVariant
        {
            public string Name; public float Bias, Normal; public bool Two, Force, Guard; public string Q; public bool AllPhys;
        }

        private sealed class LkCount { public int Lit, Leak, Sky; public List<int> LeakIdx = new List<int>(); public float[] On; }

        private sealed class LkView { public string Name; public Vector3 Stand, Eye, Look; public int Unguarded = -1, Current = -1; public Light Light; }

        private IEnumerator LampLeak()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            _lkLamp = ModField("_lampShadows");
            _lkReach = ModField("_reach");
            var lightOn = ModConfig("Lighting", "Enabled");
            var q = ModConfig("Lighting", "LampShadows");
            bool loaded = clouds != null && _light1d != null && _lkLamp != null && _lkReach != null && lightOn != null && q != null && _lkLamp.GetType().GetField("TwoSided") != null;
            Check("lamp-leak: the mod is loaded with its lighting, the lamp shadows' leak fixes and the reach", loaded);
            if (!loaded) yield break;
            var L = _lkLamp.GetType();
            object Get(string f) => L.GetField(f).GetValue(_lkLamp);
            void Set(string f, object v) => L.GetField(f).SetValue(_lkLamp, v);
            var was = new[] { "ShadowBias", "NormalBias", "TwoSided", "ForceCasters", "Guard" }.ToDictionary(f => f, Get);
            var RT = _lkReach.GetType();
            float spotWas = (float)RT.GetField("SpotReach").GetValue(_lkReach), pointWas = (float)RT.GetField("PointReach").GetValue(_lkReach);
            string lightWas = lightOn.GetSerializedValue(), qWas = q.GetSerializedValue();
            float ts0 = Time.timeScale;
            _restore.Add(() =>
            {
                Time.timeScale = ts0;
                foreach (var kv in was) Set(kv.Key, kv.Value);
                RT.GetField("SpotReach").SetValue(_lkReach, spotWas); RT.GetField("PointReach").SetValue(_lkReach, pointWas);
                LightSet("Physical", false); LightSet("Linear", false); LightSet("PointLampsPhysical", false);
                q.SetSerializedValue(qWas); lightOn.SetSerializedValue(lightWas);
                Force(clouds, null);
            });
            // The switches for a render: the off set out, the forced lights shadowed, the casting modes recorded; put back after.
            LwStart(false);
            _lwBeforeExtra = cam => LkBefore();
            _lwAfterExtra = LkAfter;
            yield return ClearWeather();
            lightOn.SetSerializedValue("true");
            Force(clouds, G1Clear);
            LightSet("Linear", true); LightSet("Physical", true);
            q.SetSerializedValue("Ultra");
            // The mod's settings as they ship (the current state the owner sees): the defaults read at the start.
            var current = new LkVariant { Name = "current", Bias = (float)was["ShadowBias"], Normal = (float)was["NormalBias"], Two = (bool)was["TwoSided"],
                                          Force = (bool)was["ForceCasters"], Guard = (bool)was["Guard"], Q = "Ultra", AllPhys = false };
            Info($"lamp-leak: the mod's settings: bias {current.Bias}, normal bias {current.Normal}, two-sided {current.Two}, force casters {current.Force}, " +
                 $"guard {current.Guard}, reach spot x{spotWas} point x{pointWas}; LampShadows {qWas} (run at Ultra)");
            // The shadows' variants with the guard off (as before it), then the guard: with no shadows at all (every point light
            // physical, the height map keeping indoor light indoors), against every point light physical with no guard (the leak).
            var variants = new[]
            {
                current,
                new LkVariant { Name = "default", Bias = 0.05f, Normal = 0.4f, Two = false, Force = false, Guard = false, Q = "Ultra" },
                new LkVariant { Name = "bias", Bias = 0.01f, Normal = 0.1f, Two = false, Force = false, Guard = false, Q = "Ultra" },
                new LkVariant { Name = "two-sided", Bias = 0.05f, Normal = 0.4f, Two = true, Force = false, Guard = false, Q = "Ultra" },
                new LkVariant { Name = "both", Bias = 0.01f, Normal = 0.1f, Two = true, Force = false, Guard = false, Q = "Ultra" },
                new LkVariant { Name = "both+force", Bias = 0.01f, Normal = 0.1f, Two = true, Force = true, Guard = false, Q = "Ultra" },
                new LkVariant { Name = "both+guard", Bias = 0.01f, Normal = 0.1f, Two = true, Force = false, Guard = true, Q = "Ultra" },
                new LkVariant { Name = "guard-only", Bias = 0.01f, Normal = 0.1f, Two = true, Force = false, Guard = true, Q = "Off" },
                new LkVariant { Name = "all-physical-unguarded", Bias = 0.01f, Normal = 0.1f, Two = true, Force = false, Guard = false, Q = "Off", AllPhys = true },
            };
            void Apply(LkVariant va)
            {
                Set("ShadowBias", va.Bias); Set("NormalBias", va.Normal); Set("TwoSided", va.Two); Set("ForceCasters", va.Force); Set("Guard", va.Guard);
                q.SetSerializedValue(va.Q); LightSet("PointLampsPhysical", va.AllPhys);
            }
            var unguarded = variants.Last();
            yield return SetTimeAndWait(210f);

            // ---- 1. the views: the fixed three, and the scouted ones ----
            var views = new List<LkView>
            {
                new LkView { Name = IslandSpots[0].Name, Stand = IslandSpots[0].Stand, Eye = IslandSpots[0].Eye, Look = IslandSpots[0].Look },
                new LkView { Name = IslandSpots[1].Name, Stand = IslandSpots[1].Stand, Eye = IslandSpots[1].Eye, Look = IslandSpots[1].Look },
                new LkView { Name = "village-close", Stand = new Vector3(293, 31, 10), Eye = new Vector3(293, 40, 10), Look = new Vector3(240, 26, -40) },
            };
            var scouted = new List<LkView>();
            yield return Guard("lamp-leak scout", LkScout(new[] { IslandSpots[0].Stand, IslandSpots[2].Stand }, current, unguarded, Apply, ts0, scouted), 420f);
            var best = scouted.OrderByDescending(v => v.Current).ThenByDescending(v => v.Unguarded).Take(2).ToList();
            foreach (var v in scouted.OrderByDescending(v => v.Unguarded).Take(2)) if (!best.Contains(v)) best.Add(v);
            Info($"lamp-leak scout: {scouted.Count} views measured; kept {string.Join("; ", best.Select(v => $"{v.Name} (leak {v.Current} with the mod's settings, {v.Unguarded} unguarded)"))}");
            views.AddRange(best.Take(3));
            Check("lamp-leak: a view where the leak shows (500 pixels or more with every point light physical, no guard and no shadows)",
                  scouted.Any(v => v.Unguarded >= 500), scouted.Count == 0 ? "no view scouted" : $"most {scouted.Max(v => v.Unguarded)}");

            // ---- 2. every variant in every view ----
            int better = 0, judged = 0, guardBetter = 0, guardViews = 0;
            var leakBy = new Dictionary<string, Dictionary<string, int>>();
            LkView worst = null; int worstLeak = -1;
            for (int vi = 0; vi < views.Count; vi++)
            {
                var view = views[vi];
                Time.timeScale = ts0;
                Unpin();
                Apply(current);
                yield return MoveTo(view.Stand);
                yield return Pin(view.Eye, view.Look);
                yield return Wait(3f);
                Time.timeScale = 0f;   // the cars stand still
                var cam = G1Cam();
                var indoor = LkIndoorLights(view.Eye, 90f);
                Info($"lamp-leak {view.Name}: {indoor.Count} indoor point lights within 90 m: {string.Join(", ", indoor.Take(12).Select(l => $"'{WxPath(l.transform)}' at {l.transform.position}"))}");
                var lit = new Dictionary<string, int>();
                var leak = new Dictionary<string, int>();
                foreach (var va in variants)
                {
                    Apply(va);
                    yield return Wait(1.5f);   // the fade (0.4 s) and the lists
                    LkCount n = null;
                    yield return LkMeasure(cam, indoor, indoor, r => n = r);
                    lit[va.Name] = n?.Lit ?? -1; leak[va.Name] = n?.Leak ?? -1;
                    var modes = (int[])L.GetProperty("LastCasterModes").GetValue(_lkLamp);
                    Info($"lamp-leak {view.Name} {va.Name}: {n?.Lit} pixels lit by the indoor lights, {n?.Leak} of them leaked (no line to any of them), {n?.Sky} on the sky; " +
                         $"{L.GetProperty("LastCount").GetValue(_lkLamp)} lights shadowed; meshes in reach: {modes[0]} cast nothing, {modes[1]} front faces, {modes[2]} both sides, " +
                         $"{modes[3]} shadows only; {L.GetProperty("LastTwoSided").GetValue(_lkLamp)} switched to both sides");
                    yield return Shot($"leak{vi + 1}-{view.Name}-{va.Name}");
                }
                leakBy[view.Name] = leak;
                // Judge only views with a leak to measure (500 pixels of the 921,600 at 1280x720).
                const int Floor = 500;
                bool judge = leak["default"] >= Floor, judgeGuard = leak["all-physical-unguarded"] >= Floor;
                if (judge) { judged++; if (leak["both"] <= leak["default"] + Mathf.Max(30, leak["default"] / 20)) better++; }
                if (judgeGuard) { guardViews++; if (leak["guard-only"] < leak["all-physical-unguarded"]) guardBetter++; }
                if (!judge && !judgeGuard) Info($"lamp-leak {view.Name}: no leak to judge (under {Floor} pixels in every variant that could leak)");
                Info($"lamp-leak {view.Name}: leaked pixels by variant: {string.Join(", ", leak.Select(kv => $"{kv.Key} {kv.Value}"))}; lit: {string.Join(", ", lit.Select(kv => $"{kv.Key} {kv.Value}"))}");
                int score = leak["current"] >= Floor ? leak["current"] : leak["all-physical-unguarded"] / 1000;
                if (score > worstLeak && view.Light) { worstLeak = score; worst = view; }
            }
            Time.timeScale = ts0;
            if (judged == 0) Skip("lamp-leak: in every view with a leak, the fixes light no more pixels than Unity's defaults", "no view leaks 500 pixels or more with Unity's defaults");
            else Check("lamp-leak: in every view with a leak, the fixes leak no more pixels than Unity's defaults (5% or 30 pixels' slack)", better == judged, $"{better}/{judged} views judged");
            if (guardViews == 0) Skip("lamp-leak: in every view with a leak, the guard alone leaks fewer pixels than every point light physical with no guard", "no view leaks 500 pixels or more unguarded");
            else Check("lamp-leak: in every view with a leak, the guard alone leaks fewer pixels than every point light physical with no guard", guardBetter == guardViews, $"{guardBetter}/{guardViews} views judged");
            int curViews = leakBy.Count(kv => kv.Value["current"] >= 500);
            Check("lamp-leak: with the mod's settings no view leaks 500 pixels or more", curViews == 0,
                  string.Join(", ", leakBy.Select(kv => $"{kv.Key} {kv.Value["current"]}")));

            // ---- 3. the cause, in the leakiest scouted view ----
            if (worst == null) worst = best.FirstOrDefault();
            if (worst == null) Skip("lamp-leak cause", "no scouted view to diagnose");
            else
            {
                Apply(current);
                yield return Guard("lamp-leak cause", LampLeakCause(worst, current, Apply, ts0), 900f);
            }
            Time.timeScale = ts0;
            foreach (var kv in was) Set(kv.Key, kv.Value);
            Unpin();
        }

        // ---- the switches, inside the camera hook (+100: after the game's and the mod's) ----

        private void LkBefore()
        {
            foreach (var l in _lkOff) if (l && l.enabled) { l.enabled = false; _lkOffDone.Add(l); }
            if (_lkForce.Count > 0)
            {
                float bias = (float)_lkLamp.GetType().GetField("ShadowBias").GetValue(_lkLamp), nb = (float)_lkLamp.GetType().GetField("NormalBias").GetValue(_lkLamp);
                bool two = (bool)_lkLamp.GetType().GetField("TwoSided").GetValue(_lkLamp);
                foreach (var l in _lkForce)
                {
                    if (!l || !l.isActiveAndEnabled || l.shadows != LightShadows.None) continue;
                    _lkForced.Add(new LkSaved { L = l, Sh = l.shadows, Str = l.shadowStrength, Bias = l.shadowBias, NBias = l.shadowNormalBias, Near = l.shadowNearPlane, Res = l.shadowResolution });
                    l.shadows = LightShadows.Hard; l.shadowStrength = 1f; l.shadowBias = bias; l.shadowNormalBias = nb; l.shadowNearPlane = 0.2f;
                    l.shadowResolution = LightShadowResolution.High;
                    if (!two || _lkCasters == null) continue;
                    var lp = l.transform.position;
                    float r2 = l.range * l.range;
                    foreach (var r in _lkCasters)
                        if (r && r.shadowCastingMode == ShadowCastingMode.On && r.bounds.SqrDistance(lp) <= r2)
                        { _lkCastSaved.Add((r, ShadowCastingMode.On)); r.shadowCastingMode = ShadowCastingMode.TwoSided; }
                }
            }
            if (_lkWatchR != null) foreach (var r in _lkWatchR) if (r) _lkModes[r] = r.shadowCastingMode;
        }

        private void LkAfter()
        {
            foreach (var l in _lkOffDone) if (l) l.enabled = true;
            _lkOffDone.Clear();
            for (int i = _lkCastSaved.Count - 1; i >= 0; i--) if (_lkCastSaved[i].R) _lkCastSaved[i].R.shadowCastingMode = _lkCastSaved[i].Was;
            _lkCastSaved.Clear();
            for (int i = _lkForced.Count - 1; i >= 0; i--)
            {
                var s = _lkForced[i];
                if (!s.L) continue;
                s.L.shadows = s.Sh; s.L.shadowStrength = s.Str; s.L.shadowBias = s.Bias; s.L.shadowNormalBias = s.NBias; s.L.shadowNearPlane = s.Near; s.L.shadowResolution = s.Res;
            }
            _lkForced.Clear();
        }

        // ---- indoor lights ----

        /// <summary>The first hit along a ray past minDist (the light's own fixture is nearer), or -1.</summary>
        private static float LkFirstHit(Vector3 o, Vector3 d, float max, float minDist, out RaycastHit first)
        {
            first = default;
            var hits = Physics.RaycastAll(o, d, max, LkMask, QueryTriggerInteraction.Ignore);
            float best = -1f;
            foreach (var h in hits) if (h.distance > minDist && (best < 0f || h.distance < best)) { best = h.distance; first = h; }
            return best;
        }

        /// <summary>A point light under a roof (within 10 m above) with walls on at least 5 of 8 sides within 15 m.</summary>
        private static bool LkIndoor(Light l)
        {
            var lp = l.transform.position;
            if (LkFirstHit(lp, Vector3.up, 10f, 0.3f, out _) < 0f) return false;
            int walls = 0;
            for (int k = 0; k < 8; k++)
            {
                float a = k * 45f * Mathf.Deg2Rad;
                if (LkFirstHit(lp, new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a)), 15f, 0.3f, out _) >= 0f) walls++;
            }
            return walls >= 5;
        }

        private static List<Light> LkIndoorLights(Vector3 around, float radius) =>
            UnityEngine.Object.FindObjectsOfType<Light>()
                .Where(l => l && l.type == LightType.Point && (l.transform.position - around).sqrMagnitude < radius * radius && LkIndoor(l))
                .OrderBy(l => (l.transform.position - around).sqrMagnitude).ToList();

        // ---- the leak in a frame ----

        private static readonly RaycastHit[] LkHits = new RaycastHit[32];

        /// <summary>Whether a surface point sees a light: nothing on the line but glass (transparent renderers), the light's own
        /// fixture (colliders round it) or what's within 0.35 m of it.</summary>
        private static bool LkClear(Vector3 p, Vector3 lp)
        {
            var d = lp - p;
            float len = d.magnitude - 0.35f;
            if (len <= 0f) return true;
            int n = Physics.RaycastNonAlloc(p, d.normalized, LkHits, len, LkMask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < n; i++)
            {
                var c = LkHits[i].collider;
                if (!c) continue;
                var b = c.bounds;
                if (b.SqrDistance(lp) < 0.04f && b.size.magnitude < 3f) continue;   // the fixture
                var r = c.GetComponent<Renderer>();
                if (r && r.sharedMaterials.Length > 0 && r.sharedMaterials.All(m => m && m.renderQueue >= 2450)) continue;   // glass
                return false;
            }
            return true;
        }

        /// <summary>The indoor lights' share of a frame: a frame with the off set switched off for the render, then one with
        /// them on. Lit: brighter by over 0.05 (display luminance). Leaked: lit, on a surface (a ray through the pixel hits a
        /// collider) that sees none of the lights within their reach (sampled every other pixel each way, counted x4).</summary>
        private IEnumerator LkMeasure(Camera cam, List<Light> off, List<Light> judgeBy, Action<LkCount> done, float thr = 0.05f)
        {
            _lkOff.Clear();
            foreach (var l in off) _lkOff.Add(l);
            yield return Frames(3);
            yield return G13Grab();
            var a = G13Lum(_g13Grab);
            _lkOff.Clear();
            yield return Frames(3);
            yield return G13Grab();
            var b = G13Lum(_g13Grab);
            int w = _g13Grab ? _g13Grab.width : 0, h = _g13Grab ? _g13Grab.height : 0;
            var res = new LkCount { On = b };
            if (a == null || b == null || a.Length != b.Length || !cam) { done(res); yield break; }
            float k = Mathf.Max(1f, (float)_lkReach.GetType().GetField("PointReach").GetValue(_lkReach));
            var lights = judgeBy.Where(l => l).Select(l => (P: l.transform.position, R: l.range * k + 0.5f)).ToList();
            float sx = cam.pixelWidth / (float)w, sy = cam.pixelHeight / (float)h;
            for (int y = 0; y < h; y += 2)
                for (int x = 0; x < w; x += 2)
                {
                    int i = y * w + x;
                    if (b[i] - a[i] <= thr) continue;
                    res.Lit += 4;
                    var ray = cam.ScreenPointToRay(new Vector3((x + 0.5f) * sx, (y + 0.5f) * sy, 0f));
                    if (!Physics.Raycast(ray, out var hit, 400f, LkMask, QueryTriggerInteraction.Ignore)) { res.Sky += 4; continue; }
                    var p = hit.point + hit.normal * 0.05f;
                    bool inReach = false, seen = false;
                    foreach (var l in lights)
                    {
                        if ((l.P - p).sqrMagnitude > l.R * l.R) continue;
                        inReach = true;
                        if (LkClear(p, l.P)) { seen = true; break; }
                    }
                    if (inReach && !seen) { res.Leak += 4; res.LeakIdx.Add(i); }
                }
            done(res);
        }

        // ---- scouting ----

        private IEnumerator LkScout(Vector3[] stands, LkVariant current, LkVariant unguarded, Action<LkVariant> apply, float ts0, List<LkView> found)
        {
            // The garage whose roof edge leaked in light-g11 (village view, 'Prop_Lights_05/Point Light', range 13.4).
            var garage = new Vector3(273.2f, 39.1f, -22.8f);
            foreach (var stand in stands)
            {
                Time.timeScale = ts0;
                Unpin();
                yield return MoveTo(stand);
                yield return Wait(3f);
                var lights = LkIndoorLights(stand, 140f);
                var pick = lights.Where(l => (l.transform.position - garage).sqrMagnitude < 9f).Concat(lights).Distinct().Take(5).ToList();
                Info($"lamp-leak scout at ({stand.x:0},{stand.z:0}): {lights.Count} indoor point lights within 140 m; trying {string.Join(", ", pick.Select(l => $"'{WxPath(l.transform)}' {l.transform.position} range {l.range:0.#}"))}");
                foreach (var l in pick)
                {
                    foreach (var v in LkEyes(l))
                    {
                        Time.timeScale = ts0;
                        apply(current);
                        yield return MoveTo(v.Stand);
                        yield return Pin(v.Eye, v.Look);
                        yield return Wait(2.5f);
                        Time.timeScale = 0f;
                        var cam = G1Cam();
                        var indoor = LkIndoorLights(v.Eye, 60f);
                        if (!indoor.Contains(l)) indoor.Add(l);
                        LkCount n = null;
                        yield return LkMeasure(cam, indoor, indoor, r => n = r);
                        v.Current = n?.Leak ?? -1;
                        apply(unguarded);
                        yield return Wait(1.5f);
                        yield return LkMeasure(cam, indoor, indoor, r => n = r);
                        v.Unguarded = n?.Leak ?? -1;
                        Info($"lamp-leak scout {v.Name}: eye {v.Eye}, look {v.Look}: leak {v.Current} with the mod's settings, {v.Unguarded} unguarded ({indoor.Count} indoor lights)");
                        found.Add(v);
                    }
                }
            }
            Time.timeScale = ts0;
            apply(current);
        }

        /// <summary>Two eyes on a light from outside its nearest wall: low (3 m over the ground, 9 m out, looking at the light)
        /// and high (6 m over its roof, 11 m out, looking at the roof's edge over the wall). Only eyes in open air under open sky.</summary>
        private static List<LkView> LkEyes(Light l)
        {
            var list = new List<LkView>();
            var lp = l.transform.position;
            Vector3 dir = Vector3.forward; float wall = -1f;
            for (int k = 0; k < 8; k++)
            {
                float a = k * 45f * Mathf.Deg2Rad;
                var d = new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a));
                float h = LkFirstHit(lp, d, 15f, 0.3f, out _);
                if (h >= 0f && (wall < 0f || h < wall)) { wall = h; dir = d; }
            }
            if (wall < 0f) return list;
            float roof = Physics.Raycast(new Vector3(lp.x, lp.y + 30f, lp.z), Vector3.down, out var rh, 40f, LkMask, QueryTriggerInteraction.Ignore) ? rh.point.y : lp.y + 2f;
            string name = WxPath(l.transform).Replace('/', '.').Replace(' ', '_');
            if (name.Length > 40) name = name.Substring(name.Length - 40);
            foreach (var (tag, outM, up, look) in new[] { ("low", 9f, 0f, lp), ("high", 11f, 1f, lp + dir * wall + Vector3.up * (roof - lp.y)) })
            {
                var e = lp + dir * (wall + outM);
                float g = Physics.Raycast(new Vector3(e.x, e.y + 40f, e.z), Vector3.down, out var gh, 80f, LkMask, QueryTriggerInteraction.Ignore) ? gh.point.y : lp.y - 2f;
                e.y = up > 0f ? roof + 6f : g + 3f;
                if (Physics.CheckSphere(e, 0.5f, LkMask, QueryTriggerInteraction.Ignore)) continue;
                if (Physics.Raycast(e, Vector3.up, 30f, LkMask, QueryTriggerInteraction.Ignore)) continue;
                list.Add(new LkView { Name = $"{name}-{tag}", Stand = new Vector3(e.x, g, e.z), Eye = e, Look = look, Light = l });
            }
            return list;
        }
    }
}
