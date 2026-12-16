// Graphics Overhaul self-test, mode lamp-leak: light from the lamps inside buildings showing where walls, ceilings and roofs
// should stop it (the owner: "the garage lights should be fixed to cast shadows, not to be dimmer"; "there are tiny gaps at
// the edges through which light escapes"; "that light bleed in buildings is so annoying"; and on 2026-12-16 the walls and the
// ceilings and roofs alike).
// The measure: each view as the mod renders it against a reference, the same frame where every indoor light in view has an
// exact shadow: a cube twice the mod's size for that light (at most 2048 a face), cast from both sides by every opaque or
// cutout mesh in its reach on every layer, glass and the lamp's own small fixture left out, read by the shader itself (no
// Unity scale or fade) with 1 cm of bias and one of its own texels along the surface's normal (rebuilt from depth), and
// filtered as the mod filters, over the mod's texel at least (the shader's _GOLampRef, mode 3). The reach and the guard are
// the mod's in both. Each frame is the indoor lights' share (the frame with them on,
// less the frame with them off), so what the reference changes for other lights (the moon's shadows of the meshes it makes
// cast) cancels, and so does the light through windows and doors, which is in both. A leak is a pixel the mod lights more
// than the reference by over LkThr (display luma), in a patch of LkMinArea pixels or more. The exposure is held per view.
//   0. Unity's terms for a shadowed point light, through the shader's probe: its cube's projection, bias, scale bias and size.
//   1. Views: the fixed ones (the village, the street, the village close, the city) and scouted ones round indoor lights near
//      the village and the city (the light-g11 garage first): outside each wall low and over the roof, the room over the lamp
//      and the room under it. Scouted at the shipping setting (Medium); the leakiest are kept.
//   2. In each fixed and kept view: the leak at Medium and at Ultra, with crops of the worst patches (the mod's frame, the
//      reference, the difference); the noise (the mod's frame against itself) and the reference's convergence (at 2048 and
//      half the bias); the cause: the reference with one thing put back as the mod has it, and each light's share.
//   3. For the leakiest lights (LampLeakCause.cs): their depth cubes (gaps, slivers) and the G-buffer normals at their leak.
//   4. The check: no view leaks at the shipping setting. Every view measured counts; none is skipped.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Rendering;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private object _lkLamp, _lkReach;
        private readonly HashSet<Light> _lkOff = new HashSet<Light>();
        private readonly List<Light> _lkOffDone = new List<Light>();
        private readonly Dictionary<Renderer, ShadowCastingMode> _lkModes = new Dictionary<Renderer, ShadowCastingMode>();
        private List<Renderer> _lkWatchR;             // renderers whose casting mode is recorded as rendered (the cube's)
        private const int LkMask = ~((1 << 2) | (1 << 5));   // not Ignore Raycast, not UI
        // A leak: 0.02 of display luma (5 of 255) more than the reference. On a night wall at about 20/255 that is a quarter
        // brighter, plainly visible as a lit patch; the frames' own noise is far under it (measured each run: the mod's frame
        // against itself). Lone pixels and slivers under 16 pixels are left out (edges, aliasing).
        private const float LkThr = 0.02f;
        private const int LkMinArea = 16;
        // ...and the reference lights no pixel within 2 of it that bright: a shadow edge the mod draws a pixel or two off (a
        // texel's normal offset at 512 a face is under 2 cm at 5 m) is the cube's resolution, not light through a wall. Light
        // that bleeds lights a surface the reference leaves dark across its width; the strict count (no allowance) is logged
        // beside it.
        private const int LkShift = 2;
        // A view fails at 200 leaked pixels (0.02% of 1280x720): a patch of 14 by 14, or a 1-pixel line 200 long along a roof.
        private const int LkFail = 200;
        private int _lkCap = 32;                      // the reference shadows at most this many lights (the ramp may lower it)
        private static readonly int IdLkRef = Shader.PropertyToID("_GOLampRef"), IdLkSoft = Shader.PropertyToID("_GOLampSoft");
        private BepInEx.Configuration.ConfigEntryBase LkQ;

        /// <summary>The reference's switches for a render (null: the mod's frame as it is).</summary>
        private sealed class LkRef
        {
            public List<Light> Lights = new List<Light>();   // the view's indoor lights
            public HashSet<Light> Only;                      // only these get the reference's shadow (null: all)
            public bool Exact = true;                        // the shader's exact cube read (else Unity's, even where the mod reads its own)
            public bool Soft = true;                         // exact, filtered as the mod filters (its emitter, taps, least width in metres)
            public float ResScale = 2f;                      // over 0: each light's cube this times the mod's footprint size (at most 2048)
            public float Bias = 0.01f, NormalTexels = 1f;    // the exact read's constant bias (m) and normal offset (texels)
            public float UBias = 0.01f, UNormal = 0f;        // Unity's shadowBias (its own read) and normal bias (the casters' inset)
            public LightShadowResolution Tier = LightShadowResolution.VeryHigh;
            public int Res = 1024;                           // shadowCustomResolution (0: the tier's)
            public float Near = 0.1f;
            public bool Casters = true;                      // two-sided, Off made to cast, glass and fixtures left out
            public bool FullMask = true;                     // the lights' culling masks: every layer
            public float ShadowDistance = 250f;              // QualitySettings.shadowDistance at least this (Unity's read fades)
            public float Probe;                              // the shader's probe mode (0 off)
            public LkRef With(Action<LkRef> set) { var r = (LkRef)MemberwiseClone(); set(r); return r; }
        }
        private LkRef _lkRef;
        private const float LkNight = 210f;
        private float _lkFov0 = -1f;
        private readonly List<(Renderer R, bool Fixture)> _lkRefCasters = new List<(Renderer, bool)>();
        private readonly List<Material> _lkRefGlass = new List<Material>();
        private struct LkSaved { public Light L; public LightShadows Sh; public float Str, Bias, NBias, Near; public LightShadowResolution Res; public int Custom, Mask; }
        private readonly List<LkSaved> _lkForced = new List<LkSaved>();
        private readonly List<(Renderer R, ShadowCastingMode Was)> _lkCastSaved = new List<(Renderer, ShadowCastingMode)>();
        private readonly List<Material> _lkPassOff = new List<Material>();
        private float _lkSdWas = -1f;

        private sealed class LkView
        {
            public string Name, Kind; public Vector3 Stand, Eye, Look; public Light Light;
            public float Time = -1f, Fov = -1f;   // the time of day and field of view the view needs (-1: the mode's)
            public readonly List<string> Why = new List<string>();
            public int Leak = -1, LeakU = -1, Lit = -1, LeakBefore = -1, Strict = -1, StrictU = -1, StrictBefore = -1;
            public int DarkPatch = -1, Px = 0;   // at the shipping quality: the biggest patch the reference lights over the mod, and the frame (px)
            public string Note = "";
        }
        private sealed class LkFrame { public float[] On, C; public Color32[] Px; public int W, H; }
        private sealed class LkComp { public int Area, X0, Y0, X1, Y1; public float Sum, Max; public long Sx, Sy; public int Cx => (int)(Sx / Math.Max(1, Area)); public int Cy => (int)(Sy / Math.Max(1, Area)); }
        private sealed class LkDiff
        {
            public int Leak, Strict, Over1, Over5, Missing, Rel;   // Strict: with no edge allowance; Rel: leak pixels the mod lights over 1.5 times what the reference does
            public readonly List<LkComp> Comps = new List<LkComp>();
            public readonly List<int> Idx = new List<int>();
            public override string ToString() => $"{Leak} px in {Comps.Count} patches ({Strict} with no {LkShift}-px edge allowance; {Rel} lit over 1.5 times the reference's light; pixels over 0.01: {Over1}, over 0.05: {Over5}; darker than the reference: {Missing})";
        }
        private sealed class LkLightRow { public Light L; public LkDiff D; public string State; }

        private object LkGet(string f)
        {
            var t = _lkLamp.GetType();
            var fi = t.GetField(f);
            if (fi != null) return fi.GetValue(_lkLamp);
            var pi = t.GetProperty(f);
            return pi != null ? pi.GetValue(_lkLamp) : null;
        }
        /// <summary>The ray through a pixel of the owner's frames (3440 x 1440 shown at 2576 x 1078, vertical fov 75), from
        /// the camera's forward.</summary>
        private static Vector3 LkOwnerRay(Vector3 fwd, float px, float py)
        {
            var rot = Quaternion.LookRotation(fwd, Vector3.up);
            float t = Mathf.Tan(37.5f * Mathf.Deg2Rad), aspect = 3440f / 1440f;
            var d = new Vector3((px / 2576f * 2f - 1f) * t * aspect, (1f - py / 1078f * 2f) * t, 1f);
            return (rot * d).normalized;
        }
        /// <summary>The mod's lamp shadows as they were before this design (Unity's hard read, a fixed cube size by quality: Low
        /// 256 at Medium and below, Medium 512 at High, High 1024 at Ultra; with Unity's read the casters keep the normal bias).</summary>
        private void LkModBefore(bool before, string quality)
        {
            var T = _lkLamp.GetType();
            T.GetField("OwnRead").SetValue(_lkLamp, !before);
            T.GetField("SoftOn").SetValue(_lkLamp, !before);
            T.GetField("FixedRes").SetValue(_lkLamp, before ? (quality == "Ultra" ? 1024 : quality == "High" ? 512 : 256) : 0);
            T.GetField("CubeOn").SetValue(_lkLamp, !before);
        }
        private static bool LkIsCube(Light l) => l && l.cookie && l.cookie.name == "GraphicsOverhaul lamp cube";

        /// <summary>Waits (40 s at most) until the lights within the cubes' radius of the camera carry their static cubes
        /// (LampCubes.cs: a slice a frame within its budget, the nearest light first), and logs it with their cost on the CPU.</summary>
        private IEnumerator LkCubesWait(Camera cam, List<Light> lights, string name, bool settle = true)
        {
            var T = _lkLamp.GetType();
            float radius = (float)T.GetField("CubeRadius").GetValue(_lkLamp);
            float t0 = Time.unscaledTime;
            int want, have;
            while (true)
            {
                want = have = 0;
                foreach (var l in lights)
                {
                    if (!l || !l.isActiveAndEnabled || !cam) continue;
                    if (l.cookie && !LkIsCube(l)) continue;   // the game's own cookie
                    var d = l.transform.position - cam.transform.position;
                    if (Mathf.Max(Mathf.Abs(d.x), Mathf.Abs(d.z)) > radius) continue;
                    want++;
                    if (LkIsCube(l)) have++;
                }
                if (have >= want || Time.unscaledTime - t0 > 40f) break;
                yield return null;
            }
            // settle: until no cube has been drawn for 10 frames (every light near has its cube), so a measure that follows
            // doesn't count the drawing; 60 s at most in all.
            for (int quiet = 0; settle && quiet < 10 && Time.unscaledTime - t0 < 60f; )
            {
                yield return null;
                quiet = !(bool)T.GetProperty("CubeBusy").GetValue(_lkLamp) ? quiet + 1 : 0;
            }
            Info($"lamp-leak {name}: static cubes on {have} of the {want} lights within {radius:0} m after {Time.unscaledTime - t0:0.0} s; " +
                 $"{T.GetProperty("CubesReady").GetValue(_lkLamp)} cubes in all; {LkCubeCost()}");
            // Every wait counts: a view measured with its lights' cubes missing measures the guard, not the cubes.
            if (have < want) _lkCubesShort.Add($"{name} ({have} of {want})");
        }
        private readonly List<string> _lkCubesShort = new List<string>();

        /// <summary>The cubes' drawing so far: cubes, draws, and the main thread's time over the frames that drew.</summary>
        private string LkCubeCost()
        {
            var T = _lkLamp.GetType();
            int cubes = (int)T.GetProperty("CubesDrawn").GetValue(_lkLamp), frames = (int)T.GetProperty("CubeFrames").GetValue(_lkLamp);
            long draws = (long)T.GetProperty("CubeDrawsTotal").GetValue(_lkLamp);
            double total = (double)T.GetProperty("CubeMsTotal").GetValue(_lkLamp), most = (double)T.GetProperty("CubeMsMax").GetValue(_lkLamp);
            // The drawing's state: the job's phase (0 bodies, 1 the index, 2 the faces; - none) and the run's learnt estimates.
            const System.Reflection.BindingFlags NP = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            object job = T.GetField("_job", NP)?.GetValue(_lkLamp);
            var jl = job?.GetType().GetField("L")?.GetValue(job) as Light;
            string phase = jl ? job.GetType().GetField("Phase").GetValue(job).ToString() : "-";
            return $"{cubes} cubes drawn so far in {draws} draws over {frames} frames, {(frames > 0 ? total / frames : 0):0.000} ms a frame on the main thread on average, " +
                   $"{most:0.000} at most (budget {T.GetField("CubeBudgetMs").GetValue(_lkLamp)}); the job's phase {phase}, a run's estimate " +
                   $"{T.GetField("_runFixedMs", NP)?.GetValue(_lkLamp):0.###} ms and {T.GetField("_runUs", NP)?.GetValue(_lkLamp):0.##} us a draw, trim {T.GetField("_trim", NP)?.GetValue(_lkLamp):0.###}";
        }
        private float LkPointReach() => Mathf.Max(1f, (float)_lkReach.GetType().GetField("PointReach").GetValue(_lkReach));

        // An iteration runs a part ([SelfTest] Only, SelfTest.cs Guard; the full mode is the gate before a merge): the views and
        // sections Only names, and of each view the rows [SelfTest] LeakRows names ('|'-separated: before, offsets, cheaper,
        // glass, own, size, orient, alone, rays, converge, cause, perlight, ultra; empty: all). The leak at the shipping
        // quality, its darker patch and the noise floor are always measured.
        private BepInEx.Configuration.ConfigEntry<string> _lkRows;
        private bool LkRow(string row)
        {
            string rows = _lkRows?.Value ?? "";
            return rows.Trim().Length == 0 || rows.Split('|').Any(x => x.Trim().Equals(row, StringComparison.OrdinalIgnoreCase));
        }
        private bool LkOnlySkips(string what)
        {
            string only = _only?.Value ?? "";
            return only.Length > 0 && !only.Split('|').Any(o => o.Trim().Length > 0 && what.IndexOf(o.Trim(), StringComparison.OrdinalIgnoreCase) >= 0);
        }
        // A section, timed (so its limit can sit near its real length).
        private IEnumerator LkGuard(string what, IEnumerator e, float limit)
        {
            bool skip = LkOnlySkips(what);
            float t0 = Time.realtimeSinceStartup;
            yield return Guard(what, e, limit);
            if (!skip) Info($"lamp-leak time: {what} took {Time.realtimeSinceStartup - t0:0} s (limit {limit:0} s)");
        }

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
            _lkRows = Config.Bind("SelfTest", "LeakRows", "", "lamp-leak: each view's rows to run ('|'-separated); empty runs them all");
            var lightOn = ModConfig("Lighting", "Enabled");
            var q = ModConfig("Lighting", "LampShadows");
            LkQ = q;
            _restore.Add(() => LkModBefore(false, "Medium"));
            bool loaded = clouds != null && _light1d != null && _lkLamp != null && _lkReach != null && lightOn != null && q != null && SvMeter() != null;
            Check("lamp-leak: the mod is loaded with its lighting, the lamp shadows, the reach and the exposure meter", loaded);
            if (!loaded) yield break;
            string lightWas = lightOn.GetSerializedValue(), qWas = q.GetSerializedValue();
            float ts0 = Time.timeScale;
            Camera held = null;
            _restore.Add(() =>
            {
                Time.timeScale = ts0;
                _lkRef = null; _lkOff.Clear();
                if (held) SvHold(held, null);
                LightSet("Physical", false); LightSet("Linear", false); LightSet("LinearDebug", 0);
                q.SetSerializedValue(qWas); lightOn.SetSerializedValue(lightWas);
                Force(clouds, null);
            });
            LwStart(false);
            _lwBeforeExtra = cam => LkBefore(cam);
            _lwAfterExtra = LkAfter;
            yield return ClearWeather();
            lightOn.SetSerializedValue("true");
            Force(clouds, G1Clear);
            LightSet("Linear", true); LightSet("Physical", true);
            const string Ship = "Medium";
            q.SetSerializedValue(Ship);
            yield return SetTimeAndWait(LkNight);
            var lightsAll = UnityEngine.Object.FindObjectsByType<Light>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            Info($"lamp-leak: lamp shadows at {Ship} (shipping; the copy has {qWas}): bias {LkGet("ShadowBias")}, normal bias {LkGet("NormalBias")}, " +
                 $"two-sided {LkGet("TwoSided")}, guard {LkGet("Guard")}, near {LkGet("NearPlane")}, max distance {LkGet("MaxDistance")}; reach point x{LkPointReach()}; " +
                 $"game quality {QualitySettings.GetQualityLevel()}, shadows {QualitySettings.shadows}, shadow distance {QualitySettings.shadowDistance}, " +
                 $"shadow resolution {QualitySettings.shadowResolution}; screen {Screen.width}x{Screen.height}; point lights {lightsAll.Count(l => l.type == LightType.Point)} " +
                 $"({lightsAll.Count(l => l.type == LightType.Point && l.cookie)} with a cookie, {lightsAll.Count(l => l.type == LightType.Point && l.shadows != LightShadows.None)} with shadows of their own)");

            // ---- 0. Unity's terms, on the garage's light (light-g11) from the village ----
            if (!LkOnlySkips("lamp-leak probe"))
            {
                Time.timeScale = ts0;
                yield return MoveTo(new Vector3(283.8f, 33f, -12.2f));
                yield return Pin(new Vector3(283.8f, 36f, -12.2f), new Vector3(273.2f, 39.1f, -22.8f));
                yield return Wait(3f);
                var cam0 = G1Cam();
                var garage = LkIndoorLights(new Vector3(273.2f, 39.1f, -22.8f), 3f).FirstOrDefault();
                if (!cam0 || !garage) Check("lamp-leak probe: the garage's light (light-g11) is there", false);
                else yield return LkGuard("lamp-leak probe", LkProbe(cam0, garage), 240f);
            }

            // ---- 1. the views ----
            var views = new List<LkView>();
            // The owner's own sightings (walk01-03, 1.2, game at Ultra, 186.8 = 6:27 pm): thin bright lines on the faces turned
            // toward the lights inside (a door's jambs, an eave's underside, a shop's reveals, a facade's recesses) while the walls
            // facing out stay dark. Each at the logged pose (3440 x 1440, fov 75), and zoomed on the lines, since this test's
            // 1280 x 720 draws them a third as wide.
            foreach (var (name, eye, fwd, zx, zy, zf) in new[]
            {
                ("walk01-house", new Vector3(272.0f, 33.3f, 12.3f), new Vector3(-0.641f, 0.392f, -0.660f), 1750f, 480f, 40f),
                ("walk02-toyshop", new Vector3(-152.8f, 38.9f, -96.6f), new Vector3(-0.975f, 0.220f, 0.007f), 1200f, 450f, 50f),
                ("walk03-facade", new Vector3(-195.6f, 39.7f, -172.9f), new Vector3(0.987f, 0.063f, 0.147f), 1400f, 400f, 45f),
            })
            {
                var f = fwd.normalized;
                var flat = new Vector3(f.x, 0f, f.z).normalized;
                var stand = eye - flat * 1.5f - Vector3.up * 1.5f;   // the player just behind the camera, out of the picture
                views.Add(new LkView { Name = name, Kind = "owner", Stand = stand, Eye = eye, Look = eye + 10f * f, Time = 186.8f, Fov = 75f });
                views.Add(new LkView { Name = name + "-zoom", Kind = "owner", Stand = stand, Eye = eye, Look = eye + 10f * LkOwnerRay(f, zx, zy), Time = 186.8f, Fov = zf });
            }
            views.AddRange(new[]
            {
                new LkView { Name = "village", Kind = "fixed", Stand = IslandSpots[0].Stand, Eye = IslandSpots[0].Eye, Look = IslandSpots[0].Look },
                new LkView { Name = "street", Kind = "fixed", Stand = IslandSpots[1].Stand, Eye = IslandSpots[1].Eye, Look = IslandSpots[1].Look },
                new LkView { Name = "village-close", Kind = "fixed", Stand = new Vector3(293, 31, 10), Eye = new Vector3(293, 40, 10), Look = new Vector3(240, 26, -40) },
                new LkView { Name = "city", Kind = "fixed", Stand = IslandSpots[2].Stand, Eye = IslandSpots[2].Eye, Look = IslandSpots[2].Look },
            });
            var scouted = new List<LkView>();
            var scoutStands = new[] { IslandSpots[0].Stand, IslandSpots[2].Stand };
            if (LkOnlySkips("lamp-leak scout"))
            {
                // Not measured: the scout's views by name, those Only names kept as they are (a jelly view on its own).
                yield return LkScoutNames(scoutStands, ts0, scouted);
                views.AddRange(scouted.Where(v => !LkOnlySkips($"lamp-leak view {v.Name}")));
                scouted.Clear();
            }
            else yield return LkGuard("lamp-leak scout", LkScout(scoutStands, ts0, scouted, c => held = c), 1000f);
            var kept = scouted.Where(v => v.Leak >= LkFail / 2).OrderByDescending(v => v.Leak).Take(5).ToList();
            foreach (var kind in new[] { "outside-low", "outside-high", "upstairs", "downstairs" })
            {
                var best = scouted.Where(v => v.Kind == kind && v.Leak >= LkMinArea && !kept.Contains(v)).OrderByDescending(v => v.Leak).FirstOrDefault();
                if (best != null && kept.Count(v => v.Kind == kind) == 0) kept.Add(best);
            }
            if (scouted.Count > 0) Info($"lamp-leak scout: {scouted.Count} views measured at {Ship}; leak by kind: " +
                 string.Join("; ", scouted.GroupBy(v => v.Kind).Select(g => $"{g.Key} {g.Count()} views, {g.Count(v => v.Leak >= LkFail)} at {LkFail}+ px, most {g.Max(v => v.Leak)}")) +
                 $"; kept {string.Join(", ", kept.Select(v => $"{v.Name} ({v.Leak})"))}");
            views.AddRange(kept);

            // ---- 2. every view in full ----
            var lightRows = new List<(LkView V, LkLightRow R)>();
            var causeRows = new Dictionary<string, List<int>>();
            bool first = true;
            var ran = new List<LkView>();
            for (int vi = 0; vi < views.Count; vi++)
            {
                var v = views[vi];
                if (LkOnlySkips($"lamp-leak view {v.Name}")) { Info($"--- lamp-leak view {v.Name}: skipped (Only) ---"); continue; }
                ran.Add(v);
                yield return LkGuard($"lamp-leak view {v.Name}", LkFull(v, vi + 1, ts0, first, Ship, q, lightRows, causeRows, c => held = c), 420f);
                first = false;
                q.SetSerializedValue(Ship);
            }
            Time.timeScale = ts0;
            Info("lamp-leak: the leak by view: " + string.Join("; ", ran.Select(v => $"{v.Name} ({v.Kind}) {v.LeakBefore} px at {Ship} as the mod was, {v.Leak} now, {v.LeakU} at Ultra (with no edge allowance {v.StrictBefore}, {v.Strict}, {v.StrictU}){v.Note}")));
            Info("lamp-leak cause, summed over the views (leaked pixels against the reference with that one thing as the mod has it): " +
                 string.Join("; ", causeRows.Select(kv => $"{kv.Key} {kv.Value.Sum()} ({string.Join("/", kv.Value)})")));
            LkShellLog();
            var byLight = lightRows.Where(x => x.R.L && x.R.D.Leak > 0).OrderByDescending(x => x.R.D.Leak).ToList();
            Info("lamp-leak cause, the leaking lights (most first): " + string.Join("; ", byLight.Take(16).Select(x => $"{x.V.Name}: '{WxPath(x.R.L.transform)}' {x.R.D.Leak} px ({x.R.State})")));

            // ---- the cost, at the city facade (the most indoor lights near): the GPU's work per setting ----
            var costV = views.FirstOrDefault(x => x.Name == "walk03-facade");
            if (costV != null) yield return LkGuard("lamp-leak cost", LkCost(costV, ts0, q, Ship), 300f);

            // ---- the static cubes' main-thread time, flying through the village and the city ----
            yield return LkGuard("lamp-leak flight", LkFlight(ts0), 300f);

            // ---- the lamps' shadow edges outside, at a grazing angle ----
            yield return LkGuard("lamp-leak stairs", LkStairs(ts0, q, Ship), 240f);

            // ---- 3. the leakiest lights' geometry and normals ----
            if (byLight.Count > 0)
                yield return LkGuard("lamp-leak cause", LampLeakCause(byLight.Select(x => (x.V, x.R.L, x.R.D)).ToList(), ts0, c => held = c), 600f);

            // ---- 4. the checks ----
            // The views that ran (all of them in the full mode, the gate; an iteration's Only picks some).
            var measured = ran.Where(v => v.Leak >= 0).ToList();
            // The metric sees what the owner saw: each of the owner's three sightings leaks as the mod was.
            var owners = ran.Where(v => v.Kind == "owner" && !v.Name.EndsWith("-zoom")).ToList();
            var ownersZ = ran.Where(v => v.Kind == "owner").ToList();
            if (ownersZ.Count == 6 && LkRow("before"))
                Check("lamp-leak: the owner's sightings (walk01-03) leak as the mod was, at the logged pose or zoomed on the lines (the metric flags them)",
                      owners.Count == 3 && owners.All(o => Math.Max(o.LeakBefore, ownersZ.Where(z => z.Name == o.Name + "-zoom").Select(z => z.LeakBefore).DefaultIfEmpty(-1).Max()) >= LkFail),
                      string.Join(", ", ownersZ.Select(v => $"{v.Name} {v.LeakBefore}")));
            else Info($"lamp-leak: the owner's sightings as the mod was: not run here ({ownersZ.Count} of their 6 views, the 'before' row {(LkRow("before") ? "on" : "off")})");
            Check("lamp-leak: every wait for the static cubes ended with every light near carrying its cube", _lkCubesShort.Count == 0,
                  string.Join(", ", _lkCubesShort));
            if (ran.Count == 0) Info("lamp-leak: no view ran here (Only)");
            else
            {
                Check($"lamp-leak: every view that ran was measured ({ran.Count} of {views.Count})", measured.Count == ran.Count,
                      string.Join(", ", ran.Where(v => v.Leak < 0).Select(v => v.Name)));
                // Light the mod takes away: a light shut in by its own fixture loses its whole pool of light (the jellies' window
                // light, run s: 25356 to 36064 px in one patch). A thin edge the two shadows put a little apart is far smaller.
                Check($"lamp-leak: at {Ship} (shipping) no view misses a patch of light the reference has of 1% of the frame or more (it lights {LkThr} over the mod within {LkShift} px)",
                      measured.Count > 0 && measured.All(v => v.DarkPatch >= 0 && v.DarkPatch * 100 < v.Px),
                      string.Join(", ", measured.Select(v => $"{v.Name} {v.DarkPatch} of {v.Px / 100}")));
                Check($"lamp-leak: at {Ship} (shipping) no view leaks {LkFail} pixels or more against the reference (lit {LkThr} over what it lights within {LkShift} px)",
                      measured.Count > 0 && measured.All(v => v.Leak < LkFail), string.Join(", ", measured.Select(v => $"{v.Name} {v.Leak} ({v.Strict} strict)")));
                if (LkRow("ultra"))
                    Check($"lamp-leak: at Ultra no view leaks {LkFail} pixels or more against the reference (lit {LkThr} over what it lights within {LkShift} px)",
                          measured.Count > 0 && measured.All(v => v.LeakU >= 0 && v.LeakU < LkFail), string.Join(", ", measured.Select(v => $"{v.Name} {v.LeakU} ({v.StrictU} strict)")));
            }
            Time.timeScale = ts0;
            q.SetSerializedValue(qWas);
            Unpin();
        }

        // ---- the switches, inside the camera hook (+100 before: after the game's and the mod's; +100 after: first) ----

        private void LkBefore(Camera cam)
        {
            foreach (var l in _lkOff) if (l && l.enabled) { l.enabled = false; _lkOffDone.Add(l); }
            var rf = _lkRef;
            Shader.SetGlobalVector(IdLkRef, rf == null ? Vector4.zero : new Vector4(rf.Exact ? (rf.Soft ? 3f : 1f) : 2f, rf.Bias, rf.NormalTexels, rf.Probe));
            if (rf != null && rf.Exact && rf.Soft)
            {
                // The mod's filter, its least width in the reference's finer texels (the same metres).
                var qv = (int)Enum.Parse(_lkLamp.GetType().Assembly.GetType("GraphicsOverhaul.LampShadowQuality"), LkQ.GetSerializedValue());
                int taps = (int)_lkLamp.GetType().GetMethod("Taps").Invoke(null, new object[] { Enum.ToObject(_lkLamp.GetType().Assembly.GetType("GraphicsOverhaul.LampShadowQuality"), qv) });
                float minT = (float)LkGet("MinTexels");
                Shader.SetGlobalVector(IdLkSoft, new Vector4((float)LkGet("EmitterRadius"), minT, taps, rf.Near));
            }
            if (rf != null)
            {
                foreach (var l in rf.Lights)
                {
                    if (!l || !l.isActiveAndEnabled || (rf.Only != null && !rf.Only.Contains(l))) continue;
                    _lkForced.Add(new LkSaved { L = l, Sh = l.shadows, Str = l.shadowStrength, Bias = l.shadowBias, NBias = l.shadowNormalBias, Near = l.shadowNearPlane,
                                                Res = l.shadowResolution, Custom = l.shadowCustomResolution, Mask = l.cullingMask });
                    l.shadows = LightShadows.Hard; l.shadowStrength = 1f; l.shadowBias = rf.UBias; l.shadowNormalBias = rf.UNormal; l.shadowNearPlane = rf.Near;
                    l.shadowResolution = rf.Tier;
                    int fixedRes = (int)LkGet("FixedRes");
                    int modRes = fixedRes > 0 ? fixedRes : cam ? (int)_lkLamp.GetType().GetMethod("ResFor").Invoke(_lkLamp, new object[] { cam, l }) : 512;
                    l.shadowCustomResolution = rf.ResScale > 0f ? Mathf.Min(2048, Mathf.RoundToInt(rf.ResScale * modRes)) : rf.Res;
                    // The soft read filters over the mod's texel (in metres), not its own finer one: the mod's cube size rides
                    // on the near plane (DeferredShading.shader decodes it).
                    if (rf.Exact && rf.Soft) l.shadowNearPlane = rf.Near + modRes * 1e-5f;
                    if (rf.FullMask) l.cullingMask = -1;
                }
                if (rf.Casters)
                {
                    foreach (var (r, fixture) in _lkRefCasters)
                    {
                        if (!r) continue;
                        var m = r.shadowCastingMode;
                        if (m == ShadowCastingMode.ShadowsOnly) continue;   // drawn only as a caster; TwoSided would show it
                        var want = fixture ? ShadowCastingMode.Off : ShadowCastingMode.TwoSided;
                        if (m == want) continue;
                        _lkCastSaved.Add((r, m));
                        r.shadowCastingMode = want;
                    }
                    foreach (var m in _lkRefGlass)
                        if (m && m.GetShaderPassEnabled("ShadowCaster")) { m.SetShaderPassEnabled("ShadowCaster", false); _lkPassOff.Add(m); }
                }
                if (rf.ShadowDistance > 0f && QualitySettings.shadowDistance < rf.ShadowDistance)
                {
                    _lkSdWas = QualitySettings.shadowDistance;
                    QualitySettings.shadowDistance = rf.ShadowDistance;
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
                s.L.shadows = s.Sh; s.L.shadowStrength = s.Str; s.L.shadowBias = s.Bias; s.L.shadowNormalBias = s.NBias; s.L.shadowNearPlane = s.Near;
                s.L.shadowResolution = s.Res; s.L.shadowCustomResolution = s.Custom; s.L.cullingMask = s.Mask;
            }
            _lkForced.Clear();
            foreach (var m in _lkPassOff) if (m) m.SetShaderPassEnabled("ShadowCaster", true);
            _lkPassOff.Clear();
            if (_lkSdWas >= 0f) { QualitySettings.shadowDistance = _lkSdWas; _lkSdWas = -1f; }
            Shader.SetGlobalVector(IdLkRef, Vector4.zero);
        }

        /// <summary>The reference's casters for a view's lights: every MeshRenderer in their reach with an opaque or cutout material
        /// (both sides), the small ones round a light (its fixture, under 2 m and within 0.3 m) out, and the glass's materials (queue
        /// 2500 and up) with their shadow pass off.</summary>
        private void LkRefPrep(List<Light> lights)
        {
            float k = LkPointReach();
            var spheres = lights.Where(l => l).Select(l => (P: l.transform.position, R: l.range * k)).ToList();
            // A lamp's shell (LampCubes.cs Shell): bounds holding the light with every side near it.
            var T = _lkLamp.GetType();
            var shell = (Func<Bounds, Vector3, float, bool>)Delegate.CreateDelegate(typeof(Func<Bounds, Vector3, float, bool>), T.GetMethod("Shell"));
            float shellReach = (float)T.GetField("ShellReach").GetValue(_lkLamp);
            _lkRefCasters.Clear();
            _lkRefGlass.Clear();
            var glass = new HashSet<Material>();
            foreach (var r in UnityEngine.Object.FindObjectsByType<MeshRenderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (!r || !r.enabled) continue;
                var b = r.bounds;
                float ext = Mathf.Max(b.size.x, Mathf.Max(b.size.y, b.size.z));
                bool inReach = false, fixture = false;
                foreach (var s in spheres)
                {
                    float d2 = b.SqrDistance(s.P);
                    if (d2 <= s.R * s.R) inReach = true;
                    if (d2 < 0.09f && ext < 2f || shell(b, s.P, shellReach)) fixture = true;
                }
                if (!inReach) continue;
                bool opaque = false;
                foreach (var m in r.sharedMaterials) { if (!m) continue; if (m.renderQueue < 2500) opaque = true; else glass.Add(m); }
                if (opaque || fixture) _lkRefCasters.Add((r, fixture));
            }
            _lkRefGlass.AddRange(glass);
        }

        private LkRef LkRefFor(List<Light> lights) => new LkRef { Lights = lights, UBias = (float)LkGet("ShadowBias") };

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
                .Where(l => l && l.type == LightType.Point && l.intensity > 0f && (l.transform.position - around).sqrMagnitude < radius * radius && LkIndoor(l))
                .OrderBy(l => (l.transform.position - around).sqrMagnitude).ToList();

        /// <summary>The view's indoor lights: within 120 m of the eye, their reach in the frustum, the nearest _lkCap.</summary>
        private List<Light> LkViewLights(Camera cam, Vector3 eye)
        {
            float k = LkPointReach();
            var planes = GeometryUtility.CalculateFrustumPlanes(cam);
            var list = LkIndoorLights(eye, 120f).Where(l => l.isActiveAndEnabled
                && GeometryUtility.TestPlanesAABB(planes, new Bounds(l.transform.position, Vector3.one * 2f * l.range * k))).Take(_lkCap).ToList();
            foreach (var l in list) LwAdd(l);
            return list;
        }

        // ---- the frames ----

        private IEnumerator LkGrab(Action<float[], Color32[], int, int> done)
        {
            yield return G13Grab();
            var t = _g13Grab;
            if (!t) { done(null, null, 0, 0); yield break; }
            var px = t.GetPixels32();
            var lum = new float[px.Length];
            for (int i = 0; i < px.Length; i++) lum[i] = (0.2126f * px[i].r + 0.7152f * px[i].g + 0.0722f * px[i].b) / 255f;
            done(lum, px, t.width, t.height);
        }

        /// <summary>The lights' share of a frame under a reference (null: the mod's frame): the frame with them on, less with them off.</summary>
        private IEnumerator LkContrib(LkRef rf, List<Light> lights, Action<LkFrame> done)
        {
            _lkOff.Clear();
            _lkRef = rf;
            yield return Frames(3);
            float[] on = null, off = null; Color32[] px = null; int w = 0, h = 0;
            yield return LkGrab((l, p, ww, hh) => { on = l; px = p; w = ww; h = hh; });
            foreach (var l in lights) if (l) _lkOff.Add(l);
            yield return Frames(3);
            yield return LkGrab((l, p, ww, hh) => off = l);
            _lkOff.Clear();
            _lkRef = null;
            if (on == null || off == null || on.Length != off.Length) { done(null); yield break; }
            var c = new float[on.Length];
            for (int i = 0; i < c.Length; i++) c[i] = on[i] - off[i];
            done(new LkFrame { On = on, C = c, Px = px, W = w, H = h });
        }

        /// <summary>A frame with one light off (under a reference or not), as luma.</summary>
        private IEnumerator LkWithout(LkRef rf, Light l, Action<float[]> done)
        {
            _lkOff.Clear();
            _lkOff.Add(l);
            _lkRef = rf;
            yield return Frames(3);
            float[] got = null;
            yield return LkGrab((lum, p, ww, hh) => got = lum);
            _lkOff.Clear();
            _lkRef = null;
            done(got);
        }

        /// <summary>Where a is brighter than b by over LkThr, in 8-connected patches of LkMinArea pixels or more.</summary>
        private static LkDiff LkCompare(float[] a, float[] b, int w, int h)
        {
            var res = new LkDiff();
            if (a == null || b == null || a.Length != b.Length || a.Length != w * h) { res.Leak = -1; return res; }
            int n = w * h;
            var near = LkMaxNear(b, w, h, LkShift);
            var on = new bool[n];
            var strict = new bool[n];
            for (int i = 0; i < n; i++)
            {
                float d = a[i] - b[i];
                if (d > LkThr) strict[i] = true;
                if (a[i] - near[i] > LkThr) on[i] = true;
                if (d > 0.01f) res.Over1++;
                if (d > 0.05f) res.Over5++;
                if (d < -LkThr) res.Missing++;
            }
            res.Strict = LkPatches(strict, a, b, w, h, null, null);
            res.Leak = LkPatches(on, a, b, w, h, res.Comps, res.Idx);
            foreach (int j in res.Idx) if (a[j] - b[j] > 0.5f * Mathf.Max(0f, b[j])) res.Rel++;
            res.Comps.Sort((p, q) => q.Sum.CompareTo(p.Sum));
            return res;
        }

        /// <summary>Each pixel's largest value within r pixels (a square), in two passes.</summary>
        private static float[] LkMaxNear(float[] b, int w, int h, int r)
        {
            var t = new float[b.Length];
            var o = new float[b.Length];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float m = float.MinValue;
                    for (int k = Math.Max(0, x - r); k <= Math.Min(w - 1, x + r); k++) m = Math.Max(m, b[y * w + k]);
                    t[y * w + x] = m;
                }
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float m = float.MinValue;
                    for (int k = Math.Max(0, y - r); k <= Math.Min(h - 1, y + r); k++) m = Math.Max(m, t[k * w + x]);
                    o[y * w + x] = m;
                }
            return o;
        }

        /// <summary>The pixels marked, in 8-connected patches of LkMinArea or more: their total area; the patches and their
        /// pixels go to comps and idx when given.</summary>
        private static int LkPatches(bool[] on, float[] a, float[] b, int w, int h, List<LkComp> comps, List<int> idx)
        {
            int n = w * h, total = 0;
            var seen = new bool[n];
            var stack = new Stack<int>();
            var members = new List<int>();
            for (int i = 0; i < n; i++)
            {
                if (!on[i] || seen[i]) continue;
                var comp = new LkComp { X0 = w, Y0 = h, X1 = -1, Y1 = -1 };
                members.Clear();
                stack.Push(i); seen[i] = true;
                while (stack.Count > 0)
                {
                    int j = stack.Pop();
                    members.Add(j);
                    int x = j % w, y = j / w;
                    float d = a[j] - b[j];
                    comp.Area++; comp.Sum += d; comp.Max = Mathf.Max(comp.Max, d); comp.Sx += x; comp.Sy += y;
                    if (x < comp.X0) comp.X0 = x; if (x > comp.X1) comp.X1 = x; if (y < comp.Y0) comp.Y0 = y; if (y > comp.Y1) comp.Y1 = y;
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int xx = x + dx, yy = y + dy;
                            if (xx < 0 || yy < 0 || xx >= w || yy >= h) continue;
                            int k = yy * w + xx;
                            if (on[k] && !seen[k]) { seen[k] = true; stack.Push(k); }
                        }
                }
                if (comp.Area < LkMinArea) continue;
                total += comp.Area;
                comps?.Add(comp);
                idx?.AddRange(members);
            }
            return total;
        }

        // ---- the pictures ----

        private static string LkShotDir()
        {
            var dir = System.IO.Path.Combine(BepInEx.Paths.GameRootPath, typeof(SelfTest).Assembly.GetName().Name + "-shots");
            System.IO.Directory.CreateDirectory(dir);
            return dir;
        }

        private static string LkFile(string s) => new string(s.Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.' ? c : '_').ToArray());

        private static Color32 LkHeat(float d, byte g)
        {
            if (d > LkThr) { float t = Mathf.Clamp01(d / 0.1f); return new Color32(255, (byte)(200 * (1f - t)), 0, 255); }
            if (d < -LkThr) { float t = Mathf.Clamp01(-d / 0.1f); return new Color32(0, (byte)(120 * (1f - t)), 255, 255); }
            return new Color32(g, g, g, 255);
        }

        /// <summary>The view at half size: the mod's frame, the reference, and the difference (leaks red to yellow, the reference
        /// brighter blue, the rest the mod's frame dimmed).</summary>
        private static void LkOverview(string name, LkFrame real, LkFrame rf)
        {
            int w = real.W, h = real.H, hw = w / 2, hh = h / 2, gap = 6;
            var t = new Texture2D(3 * hw + 2 * gap, hh, TextureFormat.RGBA32, false);
            var px = new Color32[t.width * t.height];
            for (int y = 0; y < hh; y++)
                for (int x = 0; x < hw; x++)
                {
                    int i = (2 * y) * w + 2 * x;
                    px[y * t.width + x] = real.Px[i];
                    px[y * t.width + hw + gap + x] = rf.Px[i];
                    float d = real.C[i] - rf.C[i];
                    byte g = (byte)Mathf.Clamp(real.On[i] * 120f, 0f, 255f);
                    px[y * t.width + 2 * (hw + gap) + x] = LkHeat(d, g);
                }
            LkSave(t, px, name);
        }

        /// <summary>The worst patches, each as the mod's frame, the reference and the difference side by side (small ones x2).</summary>
        private static void LkCrops(string name, LkFrame real, LkFrame rf, LkDiff diff, int max)
        {
            int w = real.W, h = real.H, k = 0;
            foreach (var c in diff.Comps.Take(max))
            {
                int cw = Mathf.Clamp(c.X1 - c.X0 + 1 + 64, 128, 480), ch = Mathf.Clamp(c.Y1 - c.Y0 + 1 + 64, 96, 360);
                int x0 = Mathf.Clamp((c.X0 + c.X1) / 2 - cw / 2, 0, w - cw), y0 = Mathf.Clamp((c.Y0 + c.Y1) / 2 - ch / 2, 0, h - ch);
                int s = cw <= 240 && ch <= 180 ? 2 : 1, gap = 6;
                var t = new Texture2D(3 * cw * s + 2 * gap, ch * s, TextureFormat.RGBA32, false);
                var px = new Color32[t.width * t.height];
                for (int y = 0; y < ch * s; y++)
                    for (int x = 0; x < cw * s; x++)
                    {
                        int i = (y0 + y / s) * w + x0 + x / s;
                        px[y * t.width + x] = real.Px[i];
                        px[y * t.width + cw * s + gap + x] = rf.Px[i];
                        byte g = (byte)Mathf.Clamp(real.On[i] * 120f, 0f, 255f);
                        px[y * t.width + 2 * (cw * s + gap) + x] = LkHeat(real.C[i] - rf.C[i], g);
                    }
                LkSave(t, px, $"{name}-p{++k}");
                Info($"lamp-leak crop {name}-p{k}: patch {c.Area} px, centre ({c.Cx}, {c.Cy}) (from the bottom left), box ({c.X0}-{c.X1}, {c.Y0}-{c.Y1}), " +
                     $"mean {c.Sum / Mathf.Max(1, c.Area):0.000}, max {c.Max:0.000}");
            }
        }

        private static void LkSave(Texture2D t, Color32[] px, string name)
        {
            t.SetPixels32(px);
            t.Apply();
            System.IO.File.WriteAllBytes(System.IO.Path.Combine(LkShotDir(), LkFile(name) + ".png"), t.EncodeToPNG());
            UnityEngine.Object.Destroy(t);
        }

        // ---- 0. the probe ----

        /// <summary>Unity's terms for a shadowed point light, read from the shader's probe (only that light on): the cube's near
        /// and far, the bias Unity subtracts (z), its scale bias (w), the cube's side and the fade, under several settings.</summary>
        private IEnumerator LkProbe(Camera cam, Light l)
        {
            var others = UnityEngine.Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)
                .Where(x => x != l && (x.type == LightType.Point || x.type == LightType.Spot)).ToList();
            float k = LkPointReach();
            float modBias = (float)LkGet("ShadowBias"), modNormal = (float)LkGet("NormalBias"), modNear = (float)LkGet("NearPlane");
            LightSet("LinearDebug", G3Raw | G3NoSpec);
            var lights = new List<Light> { l };
            Color[] basePx = null;
            _lkOff.Clear();
            foreach (var x in others) _lkOff.Add(x);
            _lkOff.Add(l);
            _lkRef = new LkRef { Lights = lights, Probe = 1f };
            yield return G3Grab(cam, CameraEvent.AfterLighting, r => basePx = r);
            _lkOff.Remove(l);
            var configs = new (string Name, Action<LkRef> Set, float Reach)[]
            {
                ("as the mod at Medium (Low)", r => { r.Tier = LightShadowResolution.Low; r.Res = 0; r.ResScale = 0f; r.UBias = modBias; r.UNormal = modNormal; r.Near = modNear; }, k),
                ("as the mod at Ultra (High)", r => { r.Tier = LightShadowResolution.High; r.Res = 0; r.ResScale = 0f; r.UBias = modBias; r.UNormal = modNormal; r.Near = modNear; }, k),
                ("VeryHigh", r => { r.Res = 0; r.ResScale = 0f; }, k),
                ("custom 1024", r => { r.Res = 1024; r.ResScale = 0f; }, k),
                ("custom 2048", r => { r.Res = 2048; r.ResScale = 0f; }, k),
                ("bias 0.05 (Unity's default)", r => r.UBias = 0.05f, k),
                ("bias 0.2", r => r.UBias = 0.2f, k),
                ("near 0.2", r => r.Near = 0.2f, k),
                ("the game's range (no reach)", r => { }, 1f),
            };
            var RT = _lkReach.GetType();
            float pointWas = (float)RT.GetField("PointReach").GetValue(_lkReach);
            var rows = new List<string>();
            try
            {
                foreach (var c in configs)
                {
                    RT.GetField("PointReach").SetValue(_lkReach, c.Reach);
                    var rf = new LkRef { Lights = lights };
                    c.Set(rf);
                    var vals = new Vector3[3];
                    int got = 0;
                    for (int m = 1; m <= 3; m++)
                    {
                        _lkRef = rf.With(r => r.Probe = m);
                        Color[] px = null;
                        yield return G3Grab(cam, CameraEvent.AfterLighting, r => px = r);
                        if (LkProbeRead(px, basePx, out vals[m - 1], out int count)) got = Math.Max(got, count);
                    }
                    float X = vals[0].x, Y = vals[0].y / 10f, n = X > 1e-4f ? Y / X : float.NaN, f = X > 1.0001f ? X * n / (X - 1f) : float.NaN;
                    rows.Add($"{c.Name}: {got} px; near {n:0.###} m, far {f:0.##} m (range {10f * vals[2].x:0.##} m), Unity's bias z {vals[0].z / 100f:0.####} m, " +
                             $"scale bias w {1f - vals[1].x / 100f:0.####} ({vals[1].x:0.##}% of the distance), strength {1f - vals[1].y:0.##}, cube {1000f * vals[1].z:0} a face, " +
                             $"fade scale {vals[2].y / 1000f:0.#####}, fade bias {vals[2].z - 10f:0.###}");
                }
            }
            finally
            {
                RT.GetField("PointReach").SetValue(_lkReach, pointWas);
                _lkRef = null; _lkOff.Clear();
                LightSet("LinearDebug", 0);
            }
            Info($"lamp-leak probe '{WxPath(l.transform)}' at {l.transform.position}, range {l.range}: " + string.Join("; ", rows));
            yield return Frames(4);
        }

        /// <summary>Each light's share of a view's leak (the light alone off, in the mod's frame and in the reference), and for the
        /// leakiest three why they light their leaked pixels. `label`: the mod's state the frames were taken in.</summary>
        private IEnumerator LkPerLight(LkView v, Camera cam, List<Light> lights, LkFrame real, LkFrame rf, LkDiff diff, HashSet<Light> modShadowed,
                                       LkRef rf0, int w, int h, List<(LkView V, LkLightRow R)> lightRows, string label)
        {
            // Each light's share: the light alone off, in the mod's frame and in the reference.
            if (diff.Leak > 0)
            {
                var cands = new Dictionary<Light, int>();
                var viewRows = new List<(Light L, LkDiff D)>();
                float k = LkPointReach();
                foreach (var c in diff.Comps.Take(8))
                {
                    var ray = cam.ScreenPointToRay(new Vector3(c.Cx + 0.5f, c.Cy + 0.5f, 0f) * (cam.pixelWidth / (float)w));
                    if (!Physics.Raycast(ray, out var hit, 400f, LkMask, QueryTriggerInteraction.Ignore)) continue;
                    foreach (var l in lights)
                        if (l && (l.transform.position - hit.point).sqrMagnitude < l.range * k * l.range * k)
                            cands[l] = (cands.TryGetValue(l, out var a) ? a : 0) + c.Area;
                }
                foreach (var l in cands.OrderByDescending(x => x.Value).Select(x => x.Key).Take(8).ToList())
                {
                    float[] realL = null, refL = null;
                    yield return LkWithout(null, l, r => realL = r);
                    yield return LkWithout(rf0, l, r => refL = r);
                    if (realL == null || refL == null) continue;
                    var cr = new float[realL.Length]; var cf = new float[refL.Length];
                    for (int i = 0; i < cr.Length; i++) { cr[i] = real.On[i] - realL[i]; cf[i] = rf.On[i] - refL[i]; }
                    var d = LkCompare(cr, cf, w, h);
                    _lw.TryGetValue(l.GetInstanceID(), out var rec);
                    var lp = l.transform.position;
                    string Hits(Vector3 dir) => string.Join(", ", Physics.RaycastAll(lp, dir, 10f, LkMask, QueryTriggerInteraction.Ignore)
                        .OrderBy(x => x.distance).Take(3).Select(x => $"{x.distance:0.00} m '{x.collider.name}'"));
                    string state = $"{(modShadowed.Contains(l) ? $"shadowed by the mod (strength {rec?.Str:0.##})" : LkIsCube(l) ? "not shadowed by the mod (its static cube)" : "not shadowed by the mod (the guard)")}, " +
                                   $"{(lp - v.Eye).magnitude:0} m from the eye, range {l.range:0.#} ({rec?.RR:0.#} as rendered), intensity {l.intensity:0.##}, " +
                                   $"over it: {Hits(Vector3.up)}; under it: {Hits(Vector3.down)}{(Physics.CheckSphere(lp, 0.02f, LkMask, QueryTriggerInteraction.Ignore) ? ", inside a collider" : "")}, " +
                                   $"culling mask {l.cullingMask}; its own light: {cr.Count(x => x > LkThr)} px in the mod's frame, {cf.Count(x => x > LkThr)} in the reference";
                    lightRows.Add((v, new LkLightRow { L = l, D = d, State = state }));
                    viewRows.Add((l, d));
                    Info($"lamp-leak light {v.Name} ({label}) '{WxPath(l.transform)}' at {lp}: leak {d}; {state}");
                }
                // Why the leakiest lights light their leaked pixels, pixel by pixel (shadowed: the cube's margin; not: the guard).
                foreach (var (l, d) in viewRows.Where(x => x.D.Leak > 0).OrderByDescending(x => x.D.Leak).Take(3).ToList())
                {
                    string why = null;
                    yield return LkPixelCause(cam, l, d.Idx, w, h, x => why = x);
                    Info($"lamp-leak why {v.Name} ({label}) '{WxPath(l.transform)}' ({d.Leak} px): {why}");
                    if (LkIsCube(l)) Info($"lamp-leak cube census {v.Name} ({label}) '{WxPath(l.transform)}': {_lkLamp.GetType().GetMethod("CubeCensus").Invoke(_lkLamp, new object[] { l })}");
                    v.Why.Add($"{label} '{l.name}' {why}");
                }
            }

        }

        /// <summary>Why one light lights its leaked pixels, from the mod's own frame with only that light on (the others are switched
        /// off after the mod picked its shadowed set, so its state is the frame's). Probe 4, if the mod shadows it: how far each
        /// pixel lies behind what the cube recorded along its direction, against Unity's margin (its read compares (d - bias) x
        /// 0.97 with the occluder, so a receiver up to 3% of its distance plus the bias behind the wall counts as lit) and the
        /// cube's texel there. Probes 5 and 6, shadowed or not: the guard's value, the height map's top over the pixel against
        /// the pixel's height, and the tops over the pixel and over the light (the guard's "same roof").</summary>
        private IEnumerator LkPixelCause(Camera cam, Light l, List<int> idx, int w, int h, Action<string> done)
        {
            var others = UnityEngine.Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)
                .Where(x => x != l && (x.type == LightType.Point || x.type == LightType.Spot)).ToList();
            var probe = new LkRef { Lights = new List<Light>(), Exact = false, Casters = false, FullMask = false, ShadowDistance = 0f };
            var px = new Dictionary<int, Color[]>();
            Color[] basePx = null;
            LightSet("LinearDebug", G3Raw | G3NoSpec);
            try
            {
                _lkOff.Clear();
                foreach (var x in others) _lkOff.Add(x);
                _lkOff.Add(l);
                _lkRef = probe.With(r => r.Probe = 4f);
                yield return G3Grab(cam, CameraEvent.AfterLighting, r => basePx = r);
                _lkOff.Remove(l);
                foreach (int m in new[] { 4, 5, 6 })
                {
                    _lkRef = probe.With(r => r.Probe = m);
                    Color[] got = null;
                    yield return G3Grab(cam, CameraEvent.AfterLighting, r => got = r);
                    px[m] = got;
                }
            }
            finally
            {
                _lkRef = null; _lkOff.Clear();
                LightSet("LinearDebug", 0);
            }
            if (basePx == null || px.Values.Any(a => a == null) || basePx.Length != w * h)
            { done($"the probes weren't read ({basePx?.Length} px against {w}x{h})"); yield break; }
            _lw.TryGetValue(l.GetInstanceID(), out var rec);
            bool sh = rec != null && rec.Sh != LightShadows.None && rec.Str > 0.01f;
            float bias = rec != null ? rec.Bias : 0f;
            var take = idx.Count <= 20000 ? idx : idx.Where((x, i) => i % (idx.Count / 20000 + 1) == 0).ToList();
            int inVol = 0, wrote4 = 0, sees = 0, margin = 0, beyond = 0, guardOn = 0, guardNone = 0, faces = 0;
            var behindL = new List<float>(); var axisL = new List<float>(); var gL = new List<float>(); var covL = new List<float>(); var sameL = new List<float>();
            float topOverLight = float.NaN;
            foreach (int i in take)
            {
                Color D(int m) => px[m][i] - basePx[i];
                var c6 = D(6);
                if (c6.b < 0.5f) continue;   // the light's volume doesn't reach the pixel
                inVol++;
                var c5 = D(5);
                float g = c5.r - 1f;
                if (g < -0.5f) guardNone++; else { gL.Add(g); if (g > 0.5f) guardOn++; }
                covL.Add((c5.g - c5.b) / 10f);
                sameL.Add(c6.r / 10f);
                if (float.IsNaN(topOverLight)) topOverLight = c6.g / 10f;
                var c4 = D(4);
                if (c4.r > 1e-3f || c4.g > 1e-3f || c4.b > 1e-3f) wrote4++;
                if (c4.b > 1e-3f)
                {
                    faces++;
                    float axis = c4.b * 10f, behind = (c4.r - c4.g) / 10f;
                    behindL.Add(behind); axisL.Add(axis);
                    float marginM = 0.03f * axis + 0.97f * bias;
                    if (behind <= 0.005f) sees++; else if (behind <= marginM) margin++; else beyond++;
                }
            }
            float Med(List<float> a) { if (a.Count == 0) return float.NaN; var o = a.OrderBy(x => x).ToList(); return o[o.Count / 2]; }
            float P90(List<float> a) { if (a.Count == 0) return float.NaN; var o = a.OrderBy(x => x).ToList(); return o[(int)(o.Count * 0.9f)]; }
            float axM = Med(axisL);
            done($"{take.Count} of its leaked px read, {inVol} in its volume; {(sh ? $"shadowed by the mod (strength {rec.Str:0.##}, bias {rec.Bias:0.###}, normal bias {rec.NBias:0.###})" : "not shadowed by the mod")}; " +
                 $"the cube (probe 4) wrote {wrote4} px, {faces} facing the light: {sees} where the cube sees the pixel itself (nothing in front: a gap or a caster missing), " +
                 $"{margin} behind what it recorded but inside Unity's margin (3% of the distance + the bias), {beyond} farther behind; " +
                 $"behind median {Med(behindL):0.###} m, 90% {P90(behindL):0.###} m, at a median {axM:0.##} m from the light (Unity's margin there {0.03f * axM + 0.97f * bias:0.###} m; a cube texel there {2f * axM / 256f:0.###} m at 256 a face, {2f * axM / 1024f:0.###} at 1024); " +
                 $"the guard (probes 5, 6): {guardNone} px with no map, value median {Med(gL):0.##} ({guardOn} over 0.5), the height map's top over the pixel above it median {Med(covL):0.##} m, " +
                 $"|top over the pixel - top over the light| median {Med(sameL):0.##} m, the top over the light {topOverLight:0.##} m above it");
        }

        /// <summary>The lamp shadows' cost at one view: the GPU's work (D3D timestamps) and the frame with the lamp shadows off, at
        /// the shipping setting and at Ultra. Unity renders a point light's cube just before its light, so the cubes are in the
        /// lighting's segment (BeforeLighting to AfterLighting).</summary>
        private IEnumerator LkCost(LkView v, float ts0, BepInEx.Configuration.ConfigEntryBase q, string ship, string[] labels = null, string mode = "lamp-leak")
        {
            Time.timeScale = ts0;
            float want = v.Time >= 0f ? v.Time : LkNight;
            if (Mathf.Abs(Mathf.DeltaAngle(ModTime.TimeOfDay, want)) > 1f) yield return SetTimeAndWait(want);
            yield return MoveTo(v.Stand);
            yield return Pin(v.Eye, v.Look);
            var cam = G1Cam();
            if (cam && v.Fov > 0f) cam.fieldOfView = v.Fov;
            yield return Wait(3f);
            Time.timeScale = 0f;
            var rows = new List<string>();
            GpuResult off = null, shipR = null;
            var T = _lkLamp.GetType();
            bool soft0 = (bool)T.GetField("SoftOn").GetValue(_lkLamp);
            labels ??= new[] { "Off", ship + " without the static cubes", ship + " hard (no soft read)", ship, "Ultra hard (no soft read)", "Ultra", "Off" };
            try
            {
                foreach (var label in labels)
                {
                    string setting = label.Split(' ')[0];
                    q.SetSerializedValue(setting);
                    T.GetField("CubeOn").SetValue(_lkLamp, !label.Contains("without"));
                    T.GetField("SoftOn").SetValue(_lkLamp, soft0 && !label.Contains("hard"));
                    // "N taps": the soft read with N taps (LampShadows.cs FixedTaps)
                    var tw = label.Split(' ');
                    int taps = 0, live = 0;
                    for (int i = 1; i < tw.Length; i++)
                    {
                        if (tw[i].StartsWith("tap") && int.TryParse(tw[i - 1], out int t)) taps = t;
                        if (tw[i] == "live" && int.TryParse(tw[i - 1], out int b)) live = b;   // "N live": N live shadows (FixedBudget)
                    }
                    T.GetField("FixedTaps").SetValue(_lkLamp, taps);
                    T.GetField("FixedBudget").SetValue(_lkLamp, live);
                    yield return Wait(1f);
                    if (setting != "Off" && cam) yield return LkCubesWait(cam, LkViewLights(cam, v.Eye), $"{v.Name} cost {setting}");
                    GpuResult r = null;
                    var RT = _lkReach.GetType();
                    double find0 = (double)RT.GetProperty("FindMsTotal").GetValue(_lkReach), hook0 = (double)RT.GetProperty("HookMsTotal").GetValue(_lkReach);
                    int findN0 = (int)RT.GetProperty("FindFrames").GetValue(_lkReach), hookN0 = (int)RT.GetProperty("HookRuns").GetValue(_lkReach);
                    yield return GpuProfile($"{mode} cost {v.Name} {label}", x => r = x, 120);
                    int findN = (int)RT.GetProperty("FindFrames").GetValue(_lkReach) - findN0;
                    double findMs = findN > 0 ? ((double)RT.GetProperty("FindMsTotal").GetValue(_lkReach) - find0) / findN : 0;
                    int hookN = (int)RT.GetProperty("HookRuns").GetValue(_lkReach) - hookN0;
                    double hookMs = hookN > 0 ? ((double)RT.GetProperty("HookMsTotal").GetValue(_lkReach) - hook0) / hookN : 0;
                    if (r == null || r.Frames == 0) { rows.Add($"{label}: not read"); continue; }
                    double lit = r.Pass.Where(kv => kv.Key.Contains("BeforeLighting>AfterLighting")).Sum(kv => kv.Value);
                    if (setting == "Off" && off == null) off = r;
                    if (label == ship) shipR = r;
                    double offLit = off == null ? 0 : off.Pass.Where(kv => kv.Key.Contains("BeforeLighting>AfterLighting")).Sum(kv => kv.Value);
                    rows.Add($"{label}: {LkGet("LastCount")} lights shadowed, {LkGet("CubesReady")} static cubes, GPU {r.GpuMs:0.00} ms ({(off != null ? r.GpuMs - off.GpuMs : 0):+0.00;-0.00}), " +
                             $"the lighting {lit:0.00} ms ({lit - offLit:+0.00;-0.00}), frame {r.FrameMs:0.00} ms, the GPU's headroom {r.HeadroomMs:0.00} ms, {r.Frames} frames; " +
                             $"the light reach's finding of lights {findMs:0.000} ms a frame ({RT.GetProperty("FindMsMax").GetValue(_lkReach):0.000} at most so far), its hooks in all " +
                             $"{hookMs:0.000} ms a render ({RT.GetProperty("Listed").GetValue(_lkReach)} lights listed), " +
                             $"the static cubes {(double)T.GetProperty("LastCubeMs").GetValue(_lkLamp):0.000} ms in the last frame");
                }
            }
            finally
            {
                T.GetField("FixedTaps").SetValue(_lkLamp, 0);
                T.GetField("FixedBudget").SetValue(_lkLamp, 0);
                T.GetField("CubeOn").SetValue(_lkLamp, true);
            }
            q.SetSerializedValue(ship);
            T.GetField("CubeOn").SetValue(_lkLamp, true);
            T.GetField("SoftOn").SetValue(_lkLamp, soft0);
            Time.timeScale = ts0;
            Info($"{mode} cost at {v.Name} ({Screen.width}x{Screen.height}): " + string.Join("; ", rows));
            if (mode == "lamp-cost" && off != null && shipR != null)
                Check($"lamp-cost {v.Name}: {ship}'s extra GPU time fits the GPU's headroom with the lamp shadows off (the frame stays CPU-bound)",
                      shipR.GpuMs - off.GpuMs < off.HeadroomMs,
                      $"{shipR.GpuMs - off.GpuMs:+0.00} ms against {off.HeadroomMs:0.00} ms ({Screen.width}x{Screen.height}; frames {off.FrameMs:0.00} and {shipR.FrameMs:0.00} ms)");
        }

        /// <summary>Mode lamp-cost: the lamp shadows' GPU cost at the copy's own resolution (the owner's 3440x1440 on realcopy-1;
        /// lamp-leak runs at 1280x720, and the lighting pass scales with the pixels), at night at the owner's city facade (walk03)
        /// and house (walk01, the village): off, Medium hard and soft (and with fewer taps), Medium without the static cubes,
        /// Ultra hard and soft. Each against the GPU's headroom (the game is CPU-bound: GPU work under the headroom costs no frame time).</summary>
        private IEnumerator LampCost()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            _lkLamp = ModField("_lampShadows");
            _lkReach = ModField("_reach");
            _lkRows = Config.Bind("SelfTest", "LeakRows", "", "lamp-leak: each view's rows to run ('|'-separated); empty runs them all");
            var lightOn = ModConfig("Lighting", "Enabled");
            var q = ModConfig("Lighting", "LampShadows");
            LkQ = q;
            bool loaded = clouds != null && _light1d != null && _lkLamp != null && _lkReach != null && lightOn != null && q != null;
            Check("lamp-cost: the mod is loaded with its lighting, the lamp shadows and the reach", loaded);
            if (!loaded) yield break;
            string lightWas = lightOn.GetSerializedValue(), qWas = q.GetSerializedValue();
            float ts0 = Time.timeScale;
            _restore.Add(() =>
            {
                Time.timeScale = ts0;
                LightSet("Physical", false); LightSet("Linear", false);
                q.SetSerializedValue(qWas); lightOn.SetSerializedValue(lightWas);
                Force(clouds, null);
            });
            LwStart(false);
            yield return ClearWeather();
            lightOn.SetSerializedValue("true");
            Force(clouds, G1Clear);
            LightSet("Linear", true); LightSet("Physical", true);
            q.SetSerializedValue("Medium");
            yield return SetTimeAndWait(LkNight);
            Info($"lamp-cost: screen {Screen.width}x{Screen.height}, game quality {QualitySettings.GetQualityLevel()}, the copy's lamp shadows {qWas}");
            Check("lamp-cost: the game runs at the owner's 3440x1440", Screen.width == 3440 && Screen.height == 1440, $"{Screen.width}x{Screen.height}, {Screen.fullScreenMode}");
            var labels = new[] { "Off", "Medium hard (no soft read)", "Medium 4 taps", "Medium 8 taps", "Medium", "Medium 4 live", "Medium 4 live 4 taps",
                                 "Medium without the static cubes", "Ultra hard (no soft read)", "Ultra", "Off" };
            foreach (var (name, eye, fwd) in new[]
            {
                ("walk03-facade", new Vector3(-195.6f, 39.7f, -172.9f), new Vector3(0.987f, 0.063f, 0.147f)),
                ("walk01-house", new Vector3(272.0f, 33.3f, 12.3f), new Vector3(-0.641f, 0.392f, -0.660f)),
            })
            {
                var f = fwd.normalized;
                var flat = new Vector3(f.x, 0f, f.z).normalized;
                var v = new LkView { Name = name, Kind = "owner", Stand = eye - flat * 1.5f - Vector3.up * 1.5f, Eye = eye, Look = eye + 10f * f, Time = LkNight, Fov = 75f };
                yield return Guard($"lamp-cost {name}", LkCost(v, ts0, q, "Medium", labels, "lamp-cost"), 600f);
            }
            Time.timeScale = ts0;
            q.SetSerializedValue(qWas);
            Unpin();
        }

        private const double LkFlightMean = 0.35, LkFlightP99 = 0.6, LkFindMean = 0.05, LkFindP99 = 0.6;

        /// <summary>The static cubes' main-thread time a frame (LampCubes.cs, CubeBudgetMs) in flight, every cube dropped at the
        /// start as on arriving: at a driving speed (15 m/s) along the village's and the city's streets, and at 60 m/s from the
        /// village to the city, the chunks along the way held loaded. Per leg: the frames, the mean and the 99th percentile
        /// over the frames that drew, the worst, the cubes drawn, and the lights within the cubes' radius that have one at the end.</summary>
        private IEnumerator LkFlight(float ts0)
        {
            Time.timeScale = ts0;
            var T = _lkLamp.GetType();
            float radius = (float)T.GetField("CubeRadius").GetValue(_lkLamp);
            var holders = new List<GameObject>();
            _restore.Add(() => { foreach (var g in holders) if (g) UnityEngine.Object.Destroy(g); holders.Clear(); });
            var village = IslandSpots[0];
            var city = IslandSpots.First(x => x.Name == "city");
            var legs = new[]
            {
                (Name: "the village's streets at 15 m/s", Stand: village.Stand, A: new Vector3(370f, 42f, 40f), B: new Vector3(220f, 42f, -30f), Speed: 15f),
                (Name: "the city's streets at 15 m/s", Stand: city.Stand, A: new Vector3(-160f, 45f, -150f), B: new Vector3(-320f, 45f, -200f), Speed: 15f),
                (Name: "the village to the city at 60 m/s", Stand: village.Stand, A: new Vector3(330f, 80f, 30f), B: new Vector3(-300f, 80f, -170f), Speed: 60f),
            };
            foreach (var leg in legs)
            {
                Unpin();
                yield return MoveTo(leg.Stand);
                var path = Enumerable.Range(0, 33).Select(i => Vector3.Lerp(leg.A, leg.B, i / 32f)).ToList();
                yield return FcHoldChunks(path, 50f, holders);
                var dir = (leg.B - leg.A).normalized;
                var rot = Quaternion.LookRotation(dir + Vector3.down * 0.15f, Vector3.up);
                yield return Pin(leg.A, leg.A + rot * Vector3.forward * 10f);
                yield return Wait(2f);
                T.GetMethod("FreeAllCubes").Invoke(_lkLamp, null);
                T.GetMethod("ResetCubeCosts").Invoke(_lkLamp, null);
                var RT = _lkReach.GetType();
                double find0 = (double)RT.GetProperty("FindMsTotal").GetValue(_lkReach), hook0 = (double)RT.GetProperty("HookMsTotal").GetValue(_lkReach);
                int findN0 = (int)RT.GetProperty("FindFrames").GetValue(_lkReach), hookN0 = (int)RT.GetProperty("HookRuns").GetValue(_lkReach);
                float secs = Vector3.Distance(leg.A, leg.B) / leg.Speed;
                var ms = new List<double>();
                var dts = new List<float>();
                var reachMs = new List<double>();
                var findF = new List<double>();
                int frames = 0, lists0 = (int)RT.GetProperty("Lists").GetValue(_lkReach), findF0 = findN0;
                double hookWas = (double)RT.GetProperty("HookMsTotal").GetValue(_lkReach);
                for (float t = 0f; t < secs; t += Time.unscaledDeltaTime)
                {
                    if (_focusGo) _focusGo.transform.SetPositionAndRotation(Vector3.Lerp(leg.A, leg.B, t / secs), rot);
                    yield return null;
                    frames++;
                    double hookNow = (double)RT.GetProperty("HookMsTotal").GetValue(_lkReach);
                    reachMs.Add(hookNow - hookWas);   // the light reach's hooks over the frame's renders
                    hookWas = hookNow;
                    int fN = (int)RT.GetProperty("FindFrames").GetValue(_lkReach);
                    if (fN != findF0) { findF.Add((double)RT.GetProperty("LastFindMs").GetValue(_lkReach)); findF0 = fN; }
                    dts.Add(Time.unscaledDeltaTime * 1000f);
                    double m = (double)T.GetProperty("LastCubeMs").GetValue(_lkLamp);
                    if (m > 0.0 && ((int)T.GetProperty("LastCubeDraws").GetValue(_lkLamp) > 0 || (bool)T.GetProperty("CubeBusy").GetValue(_lkLamp))) ms.Add(m);
                }
                var cam = G1Cam();
                int want = 0, have = 0;
                if (cam)
                    foreach (var l in UnityEngine.Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                    {
                        if (!l || l.type != LightType.Point || !l.isActiveAndEnabled || l.intensity <= 0f || l.cookie && !LkIsCube(l)) continue;
                        var d = l.transform.position - cam.transform.position;
                        if (Mathf.Max(Mathf.Abs(d.x), Mathf.Abs(d.z)) > radius) continue;
                        want++;
                        if (LkIsCube(l)) have++;
                    }
                ms.Sort();
                double mean = ms.Count > 0 ? ms.Average() : 0, p99 = ms.Count > 0 ? ms[Math.Min(ms.Count - 1, (int)(0.99 * ms.Count))] : 0, worst = ms.Count > 0 ? ms[ms.Count - 1] : 0;
                dts.Sort();
                string text = $"{frames} frames over {secs:0.0} s ({dts[dts.Count / 2]:0.0} ms a frame, median), {ms.Count} drew: {mean:0.000} ms on average, " +
                              $"99th percentile {p99:0.000}, worst {worst:0.000}, {ms.Count(x => x > 0.5)} over 0.5 ms, {ms.Count(x => x > 1.0)} over 1 ms; {LkCubeCost()}; " +
                              $"at the end, cubes on {have} of the {want} point lights within {radius:0} m";
                int findN = (int)RT.GetProperty("FindFrames").GetValue(_lkReach) - findN0;
                double findMs = (double)RT.GetProperty("FindMsTotal").GetValue(_lkReach) - find0;
                int hookN = (int)RT.GetProperty("HookRuns").GetValue(_lkReach) - hookN0;
                double hookMs = (double)RT.GetProperty("HookMsTotal").GetValue(_lkReach) - hook0;
                reachMs.Sort();
                string reachText = reachMs.Count > 0 ? $"{reachMs.Average():0.000} ms a frame on average, 99th percentile {reachMs[Math.Min(reachMs.Count - 1, (int)(0.99 * reachMs.Count))]:0.000}, " +
                                                       $"worst {reachMs[reachMs.Count - 1]:0.000}" : "no frames";
                Info($"lamp-leak flight, {leg.Name}: the light reach's main thread (its camera hooks, the finding of lights in them) {reachText}");
                findF.Sort();
                double fMean = findF.Count > 0 ? findF.Average() : -1, fP99 = findF.Count > 0 ? findF[Math.Min(findF.Count - 1, (int)(0.99 * findF.Count))] : -1;
                string findText = findF.Count > 0 ? $"{fMean:0.000} ms a frame on average, 99th percentile {fP99:0.000}, worst {findF[findF.Count - 1]:0.000} over {findF.Count} frames; " +
                                                    $"the lights listed {(int)RT.GetProperty("Lists").GetValue(_lkReach) - lists0} times in {secs:0.0} s" : "no frames";
                // The finder lists every light every 0.25 s (LightReach.cs): one FindObjectsByType a list, 0.15 to 0.27 ms a call on the
                // laptop (run t), on about one frame in ten, so the 99th percentile is a listing's frame. 0.3 ms was the bar for the
                // incremental finders tried before it (lamp-leak s: 0.24 to 0.39 ms a frame on average); this one's is its listing.
                Check($"lamp-leak flight, {leg.Name}: the light reach's finding of lights, mean under {LkFindMean} ms and 99th percentile (a listing's frame) under {LkFindP99} ms",
                      findF.Count > 0 && fMean < LkFindMean && fP99 < LkFindP99, findText);
                // The finder's listing alone, timed here (5, the median): every light in the loaded scenes at once.
                {
                    var sw = new System.Diagnostics.Stopwatch();
                    var tFind = new List<double>();
                    int nLights = 0;
                    for (int k = 0; k < 5; k++)
                    {
                        sw.Restart(); nLights = UnityEngine.Object.FindObjectsByType<Light>(FindObjectsInactive.Include, FindObjectsSortMode.None).Length; tFind.Add(sw.Elapsed.TotalMilliseconds);
                        yield return null;
                    }
                    tFind.Sort();
                    Info($"lamp-leak flight, {leg.Name}: FindObjectsByType<Light> (inactive too) {tFind[2]:0.000} ms ({nLights} lights; least {tFind[0]:0.000}, most {tFind[4]:0.000})");
                }
                Info($"lamp-leak flight, {leg.Name}: {text}; the light reach's finding of lights (LightReach.cs Find) {(findN > 0 ? findMs / findN : 0):0.000} ms a frame on average " +
                     $"over {findN} frames, {RT.GetProperty("FindMsMax").GetValue(_lkReach):0.000} at most since the start; its camera hooks in all {(hookN > 0 ? hookMs / hookN : 0):0.000} ms a render " +
                     $"on average, {RT.GetProperty("HookMsMax").GetValue(_lkReach):0.000} at most since the start, {RT.GetProperty("Listed").GetValue(_lkReach)} lights listed");
                Check($"lamp-leak flight, {leg.Name}: the static cubes' main-thread time a frame drawing, mean under {LkFlightMean} ms and 99th percentile under {LkFlightP99} ms",
                      ms.Count > 0 && mean < LkFlightMean && p99 < LkFlightP99, text);
            }
            foreach (var g in holders) if (g) UnityEngine.Object.Destroy(g);
            holders.Clear();
            Unpin();
        }

        private bool _lkRaysJelly;

        // The shell rule's evidence (LampCubes.cs Shell, ShellReach): every mesh whose bounds hold a light with a static cube, over
        // the views, with its bounds' farthest side from the light and whether the cube drew it.
        private readonly Dictionary<(int R, int L), (string Name, string Light, float Most, float Least, Vector3 Size, string Why, bool Own)> _lkShells =
            new Dictionary<(int, int), (string, string, float, float, Vector3, string, bool)>();

        private void LkShellSurvey(List<Light> lights)
        {
            var why = _lkLamp.GetType().GetMethod("CubeWhy");
            var cubeLights = lights.Where(x => x && LkIsCube(x)).ToList();
            if (cubeLights.Count == 0) return;
            foreach (var r in UnityEngine.Object.FindObjectsByType<MeshRenderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (!r || !r.enabled) continue;
                var b = r.bounds;
                foreach (var l in cubeLights)
                {
                    var p = l.transform.position;
                    Vector3 lo = p - b.min, hi = b.max - p;
                    float least = Mathf.Min(Mathf.Min(lo.x, lo.y), Mathf.Min(lo.z, Mathf.Min(hi.x, Mathf.Min(hi.y, hi.z))));
                    if (least < -0.05f) continue;
                    float most = Mathf.Max(Mathf.Max(lo.x, lo.y), Mathf.Max(lo.z, Mathf.Max(hi.x, Mathf.Max(hi.y, hi.z))));
                    _lkShells[(r.GetInstanceID(), l.GetInstanceID())] = (r.name, WxPath(l.transform), most, least, b.size, (string)why.Invoke(_lkLamp, new object[] { l, r }), l.transform.IsChildOf(r.transform));
                }
            }
        }

        private void LkShellLog()
        {
            var all = _lkShells.Values.OrderBy(x => x.Most).ToList();
            string Row((string Name, string Light, float Most, float Least, Vector3 Size, string Why, bool Own) x) =>
                $"'{x.Name}' round '{x.Light}'{(x.Own ? " (the light's own prop)" : "")}: {x.Size.x:0.0}x{x.Size.y:0.0}x{x.Size.z:0.0} m, sides {x.Least:0.00} to {x.Most:0.00} m, {x.Why}";
            var shells = all.Where(x => x.Why.Contains("shell")).ToList();
            var drawn = all.Where(x => !x.Why.Contains("shell")).ToList();
            Info($"lamp-leak shells: {all.Count} meshes hold a light with a static cube; left out as shells (every side within the reach) {shells.Count}: " +
                 string.Join("; ", shells.Take(30).Select(Row)));
            Info($"lamp-leak shells: the others, nearest sides first ({drawn.Count}): " + string.Join("; ", drawn.Take(40).Select(Row)));
            var buckets = new[] { 1f, 1.5f, 2f, 2.5f, 3f, 4f, 6f, 1e9f };
            Info("lamp-leak shells: the meshes holding a light by their farthest side: " + string.Join(", ", buckets.Select((b, i) =>
                $"{(i == 0 ? 0f : buckets[i - 1]):0.#} to {(b > 1e8f ? "more" : b.ToString("0.#"))} m: {all.Count(x => x.Most > (i == 0 ? -1f : buckets[i - 1]) && x.Most <= b)}")));
        }

        /// <summary>Each light with a static cube: its own light in the mod's frame against the reference's, the pixels it lights
        /// noticeably less (a wedge: something in its cube that the reference's casters don't have) and more (a leak). For a
        /// sample of each, the physics ray from the pixel to the light, and the cube's own distance that way (read back): the
        /// first collider between and the mesh there, and the mesh at the cube's nearest surface, each with whether the cube drew
        /// it (LampCubes.cs CubeWhy).</summary>
        private IEnumerator LkRays(LkView v, Camera cam, List<Light> lights, LkFrame real, LkFrame rf, LkRef rf0, int w, int h, string tag)
        {
            // The frames above came after the variants; a cube drawn again since (a body moved or came to rest) changes what its
            // light lights. Once every cube is current (none stale or being drawn for 10 frames), the frames again: what was
            // darker then and isn't now was a stale cube at capture, and the light-by-light split below uses these frames.
            var states = lights.Where(l => l && LkIsCube(l)).ToDictionary(l => l, LkCubeState);
            yield return LkCubesWait(cam, lights, $"{v.Name} rays");
            LkFrame real2 = null, rf2 = null;
            yield return LkContrib(null, lights, r => real2 = r);
            yield return LkContrib(rf0, lights, r => rf2 = r);
            if (real2 != null && rf2 != null && real2.W == w && real2.H == h)
            {
                var d1 = LkCompare(real.C, rf.C, w, h);
                var d2 = LkCompare(real2.C, rf2.C, w, h);
                var redrawn = lights.Where(l => l && states.ContainsKey(l) && LkCubeState(l) != states[l]).ToList();
                Info($"lamp-leak {v.Name}: once every cube is current: {d2.Missing} px darker than the reference (the first frames: {d1.Missing}), " +
                     $"leak {d2.Leak} px (the first frames: {d1.Leak}); cubes drawn again in between {redrawn.Count}: " +
                     string.Join("; ", redrawn.Select(l => $"'{WxPath(l.transform)}' was {states[l]}, now {LkCubeState(l)}")));
                LkOverview($"{tag}-current", real2, rf2);
                real = real2; rf = rf2;
            }
            var why = _lkLamp.GetType().GetMethod("CubeWhy");
            var rends = UnityEngine.Object.FindObjectsByType<MeshRenderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            float k = LkPointReach();
            foreach (var l in lights.Where(x => x && LkIsCube(x)).ToList())
            {
                float[] realL = null, refL = null;
                yield return LkWithout(null, l, r => realL = r);
                yield return LkWithout(rf0, l, r => refL = r);
                if (realL == null || refL == null || !l || !LkIsCube(l)) continue;
                var darker = new List<int>();
                var brighter = new List<int>();
                for (int i = 0; i < realL.Length; i++)
                {
                    float cr = real.On[i] - realL[i], cf = rf.On[i] - refL[i];
                    if (cf - cr > LkThr) darker.Add(i);
                    else if (cr - cf > LkThr) brighter.Add(i);
                }
                if (darker.Count < 200 && brighter.Count < 200) continue;
                var rt = (RenderTexture)l.cookie;
                int n = rt.width;
                var faces = new float[6][];
                for (int f = 0; f < 6; f++)
                {
                    var req = AsyncGPUReadback.Request(rt, 0, 0, n, 0, n, f, 1, TextureFormat.RFloat);
                    while (!req.done) yield return null;
                    faces[f] = req.hasError ? null : req.GetData<float>().ToArray();
                }
                if (!l) continue;
                var lp = l.transform.position;
                float reach = l.range * k * 1.05f;
                var near = rends.Where(r => r && r.bounds.SqrDistance(lp) < reach * reach).ToList();
                string MeshAt(Vector3 p)
                {
                    var r = near.Where(rr => { var b = rr.bounds; b.Expand(0.1f); return b.Contains(p); })
                                .OrderBy(rr => rr.bounds.size.x * rr.bounds.size.y * rr.bounds.size.z).FirstOrDefault();
                    return r ? $"'{r.name}' {r.bounds.size.magnitude:0.0} m ({why.Invoke(_lkLamp, new object[] { l, r })})" : "no mesh";
                }
                string Top(Dictionary<string, int> d) => string.Join(", ", d.OrderByDescending(x => x.Value).Take(4).Select(x => $"{x.Key} {x.Value}"));
                string Side(List<int> idx, string what)
                {
                    int step = Math.Max(1, idx.Count / 300), rays = 0, clear = 0, blocks = 0, sees = 0;
                    var physBy = new Dictionary<string, int>();
                    var cubeBy = new Dictionary<string, int>();
                    var at = new List<float>();
                    for (int s = 0; s < idx.Count; s += step)
                    {
                        int i = idx[s];
                        var ray = cam.ScreenPointToRay(new Vector3(i % w + 0.5f, i / w + 0.5f, 0f) * (cam.pixelWidth / (float)w));
                        if (!Physics.Raycast(ray, out var hit, 400f, LkMask, QueryTriggerInteraction.Ignore)) continue;
                        rays++;
                        var p0 = hit.point + hit.normal * 0.03f;
                        var to = lp - p0;
                        float dist = to.magnitude;
                        var hs = Physics.RaycastAll(p0, to / dist, Mathf.Max(0f, dist - 0.3f), LkMask, QueryTriggerInteraction.Ignore);
                        if (hs.Length == 0) clear++;
                        else
                        {
                            var first = hs.OrderBy(x => x.distance).First();
                            string nm = $"'{first.collider.name}' (mesh {MeshAt(first.point)})";
                            physBy[nm] = physBy.TryGetValue(nm, out int c0) ? c0 + 1 : 1;
                        }
                        var d = (p0 - lp) / dist;
                        float stored = LkCubeAt(faces, n, d);
                        if (stored < dist - 0.1f)
                        {
                            blocks++;
                            at.Add(stored);
                            string nm = MeshAt(lp + d * stored);
                            cubeBy[nm] = cubeBy.TryGetValue(nm, out int c1) ? c1 + 1 : 1;
                        }
                        else sees++;
                    }
                    at.Sort();
                    return $"{what}: {idx.Count} px, {rays} sampled; physics clear to the light on {clear}, blocked on {rays - clear} (the first collider from the pixel: {Top(physBy)}); " +
                           $"the cube blocks {blocks}{(at.Count > 0 ? $" at a median {at[at.Count / 2]:0.00} m from the light" : "")} (the mesh there: {Top(cubeBy)}), sees the pixel on {sees}";
                }
                Info($"lamp-leak rays {v.Name} '{WxPath(l.transform)}' at {lp}: {Side(darker, "darker than the reference")}; {Side(brighter, "brighter than the reference")}");
            }
        }

        /// <summary>A light's static cube (LampCubes.cs): when it was drawn, how often again and why last, whether it's stale.</summary>
        private string LkCubeState(Light l)
        {
            var cubes = _lkLamp.GetType().GetField("_cubes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(_lkLamp)
                        as System.Collections.IDictionary;
            if (cubes == null || !l || !cubes.Contains(l)) return "no cube";
            var c = cubes[l];
            var ct = c.GetType();
            return $"drawn at {(float)ct.GetField("DrawnAt").GetValue(c):0.0} s, {ct.GetField("Redraws").GetValue(c)} redraws (last: {ct.GetField("Why").GetValue(c) ?? "none"})" +
                   ((bool)ct.GetField("Stale").GetValue(c) ? ", stale" : "");
        }

        /// <summary>The distance a cube read back (6 faces, n a side, -1 / (1 + d)) holds along direction d from its light, as the
        /// D3D cube lays a face out; infinity where nothing is.</summary>
        private static float LkCubeAt(float[][] faces, int n, Vector3 d)
        {
            float ax = Mathf.Abs(d.x), ay = Mathf.Abs(d.y), az = Mathf.Abs(d.z), sc, tc, ma;
            int f;
            if (ax >= ay && ax >= az) { f = d.x > 0 ? 0 : 1; ma = ax; sc = d.x > 0 ? -d.z : d.z; tc = -d.y; }
            else if (ay >= az) { f = d.y > 0 ? 2 : 3; ma = ay; sc = d.x; tc = d.y > 0 ? d.z : -d.z; }
            else { f = d.z > 0 ? 4 : 5; ma = az; sc = d.z > 0 ? d.x : -d.x; tc = -d.y; }
            if (faces[f] == null) return float.PositiveInfinity;
            int i = Mathf.Clamp((int)((sc / ma + 1f) * 0.5f * n), 0, n - 1), j = Mathf.Clamp((int)((tc / ma + 1f) * 0.5f * n), 0, n - 1);
            float v = faces[f][j * n + i];
            return v < 0f ? -1f / v - 1f : float.PositiveInfinity;
        }

        /// <summary>A static cube against the physics scene: each face read back, and for every 4th texel the distance it holds
        /// against a ray from the light along that texel's direction, under each of the face's 8 orientations (rows and columns
        /// flipped, transposed), as the D3D cube lays a face out (+X: -z, -y; -X: z, -y; +Y: x, z; -Y: x, -z; +Z: x, -y;
        /// -Z: -x, -y). The orientation the cube was drawn in agrees with the rays (colliders stand for the meshes, so not all).</summary>
        private IEnumerator LkCubeOrient(Light l, Action<string> done)
        {
            var rt = l ? l.cookie as RenderTexture : null;
            if (!rt || !rt.IsCreated()) { done("no cube"); yield break; }
            int n = rt.width;
            var p = l.transform.position;
            float reach = l.range * LkPointReach() * 1.05f;
            var rows = new List<string>();
            for (int f = 0; f < 6; f++)
            {
                var req = AsyncGPUReadback.Request(rt, 0, 0, n, 0, n, f, 1, TextureFormat.RFloat);
                while (!req.done) yield return null;
                if (req.hasError) { rows.Add($"face {f}: not read"); continue; }
                var data = req.GetData<float>().ToArray();
                var agree = new int[8];
                int samples = 0;
                for (int j = 2; j < n; j += 4)
                    for (int i = 2; i < n; i += 4)
                    {
                        float v = data[j * n + i];
                        float stored = v < 0f ? -1f / v - 1f : float.PositiveInfinity;
                        samples++;
                        for (int k = 0; k < 8; k++)
                        {
                            float si = (i + 0.5f) / n, tj = (j + 0.5f) / n;
                            if ((k & 4) != 0) { float t = si; si = tj; tj = t; }
                            if ((k & 1) != 0) si = 1f - si;
                            if ((k & 2) != 0) tj = 1f - tj;
                            float sc = 2f * si - 1f, tc = 2f * tj - 1f;
                            Vector3 d = f == 0 ? new Vector3(1f, -tc, -sc) : f == 1 ? new Vector3(-1f, -tc, sc) : f == 2 ? new Vector3(sc, 1f, tc)
                                      : f == 3 ? new Vector3(sc, -1f, -tc) : f == 4 ? new Vector3(sc, -tc, 1f) : new Vector3(-sc, -tc, -1f);
                            float hit = Physics.Raycast(p, d.normalized, out var h, reach, LkMask, QueryTriggerInteraction.Ignore) ? h.distance : float.PositiveInfinity;
                            bool far = float.IsInfinity(stored) || stored > reach * 0.95f, farH = float.IsInfinity(hit);
                            if (far && farH || !far && !farH && Mathf.Abs(stored - hit) < Mathf.Max(0.15f, 0.05f * hit)) agree[k]++;
                        }
                    }
                int best = Enumerable.Range(0, 8).OrderByDescending(k => agree[k]).First();
                rows.Add($"face {f}: as drawn {agree[0] * 100 / Math.Max(1, samples)}%, best op {best} {agree[best] * 100 / Math.Max(1, samples)}% (ops: 1 columns, 2 rows, 4 transposed; {string.Join("/", agree.Select(a => a * 100 / Math.Max(1, samples)))})");
            }
            done($"{n} a face, reach {reach:0.#} m: " + string.Join("; ", rows));
        }

        /// <summary>The probe's median (rgb) over the pixels it wrote (they differ from the base frame).</summary>
        private static bool LkProbeRead(Color[] px, Color[] basePx, out Vector3 v, out int count)
        {
            v = Vector3.zero; count = 0;
            if (px == null || basePx == null || px.Length != basePx.Length) return false;
            var r = new List<float>(); var g = new List<float>(); var b = new List<float>();
            for (int i = 0; i < px.Length; i++)
            {
                float dr = px[i].r - basePx[i].r, dg = px[i].g - basePx[i].g, db = px[i].b - basePx[i].b;
                if (Mathf.Abs(dr) + Mathf.Abs(dg) + Mathf.Abs(db) < 1e-3f) continue;
                r.Add(dr); g.Add(dg); b.Add(db);
            }
            count = r.Count;
            if (count < 20) return false;
            r.Sort(); g.Sort(); b.Sort();
            v = new Vector3(r[count / 2], g[count / 2], b[count / 2]);
            return true;
        }

        // ---- 1. scouting ----

        // The scout's lights near a stand: the garage's first, then one a building or so, 6 at most.
        private List<Light> LkScoutPick(Vector3 stand)
        {
            var garage = new Vector3(273.2f, 39.1f, -22.8f);   // light-g11's garage ('Prop_Lights_05/Point Light', range 13.4)
            var lights = LkIndoorLights(stand, 140f);
            var pick = new List<Light>();
            foreach (var l in lights.Where(l => (l.transform.position - garage).sqrMagnitude < 9f).Concat(lights))
            {
                if (pick.Count >= 6) break;
                if (pick.Any(p => (p.transform.position - l.transform.position).sqrMagnitude < 36f)) continue;   // one light a building or so
                pick.Add(l);
            }
            return pick;
        }

        /// <summary>The scout's views by name, not measured (an iteration that runs some of them alone, [SelfTest] Only).</summary>
        private IEnumerator LkScoutNames(Vector3[] stands, float ts0, List<LkView> found)
        {
            foreach (var stand in stands)
            {
                Time.timeScale = ts0;
                Unpin();
                yield return MoveTo(stand);
                yield return Wait(3f);   // the chunks round the stand come on
                foreach (var l in LkScoutPick(stand)) found.AddRange(LkEyes(l));
            }
            Info($"lamp-leak scout (by name, not measured): {found.Count} views; run here: {string.Join(", ", found.Where(v => !LkOnlySkips($"lamp-leak view {v.Name}")).Select(v => v.Name))}");
        }

        private IEnumerator LkScout(Vector3[] stands, float ts0, List<LkView> found, Action<Camera> holding)
        {
            foreach (var stand in stands)
            {
                Time.timeScale = ts0;
                Unpin();
                yield return MoveTo(stand);
                yield return Wait(3f);
                var lights = LkIndoorLights(stand, 140f);
                var pick = LkScoutPick(stand);
                Info($"lamp-leak scout at ({stand.x:0},{stand.z:0}): {lights.Count} indoor point lights within 140 m; trying {string.Join(", ", pick.Select(l => $"'{WxPath(l.transform)}' {l.transform.position} range {l.range:0.#}"))}");
                foreach (var l in pick)
                {
                    var eyes = LkEyes(l);
                    if (eyes.Count == 0) continue;
                    Time.timeScale = ts0;
                    Unpin();
                    yield return MoveTo(eyes[0].Stand);
                    foreach (var v in eyes)
                    {
                        Time.timeScale = ts0;
                        yield return Pin(v.Eye, v.Look);
                        yield return Wait(1.5f);   // the camera moved within the stand's chunks: the eases (0.4 s), a chunk's fade (1 s)
                        Time.timeScale = 0f;
                        var cam = G1Cam();
                        if (!cam) continue;
                        SvHold(cam, SvStops(cam));
                        holding(cam);
                        var lightsV = LkViewLights(cam, v.Eye);
                        if (v.Light && v.Light.isActiveAndEnabled && !lightsV.Contains(v.Light)) { lightsV.Add(v.Light); LwAdd(v.Light); }
                        yield return LkCubesWait(cam, lightsV, $"scout {v.Name}", false);
                        LkFrame real = null, rf = null;
                        yield return LkContrib(null, lightsV, r => real = r);
                        v.Lit = real == null ? -1 : real.C.Count(c => c > LkThr);
                        if (real == null) v.Leak = -1;
                        else if (v.Lit < LkMinArea) v.Leak = 0;   // the leak can't be more than what the lights light at all
                        else
                        {
                            LkRefPrep(lightsV);
                            yield return LkContrib(LkRefFor(lightsV), lightsV, r => rf = r);
                            v.Leak = rf == null ? -1 : LkCompare(real.C, rf.C, real.W, real.H).Leak;
                        }
                        SvHold(cam, null);
                        Info($"lamp-leak scout {v.Name} ({v.Kind}): eye {v.Eye}, look {v.Look}: {lightsV.Count} indoor lights in view, {v.Lit} px lit by them, leak {v.Leak} px");
                        found.Add(v);
                    }
                }
            }
            Time.timeScale = ts0;
        }

        /// <summary>Eyes on a light: outside each wall it has within 15 m (N, E, S, W), low (2.5 m over the ground, 8 m out, looking
        /// at the light) and over the roof (5 m over it, 10 m out, looking at the roof's edge over the wall); in the room over
        /// it (its floor within 1.2 m over the ceiling, 2.2 m of air), looking across that room; and in the room under it,
        /// looking down at the floor under the lamp. Only eyes in open air (and, outside, under open sky).</summary>
        private static List<LkView> LkEyes(Light l)
        {
            var list = new List<LkView>();
            var lp = l.transform.position;
            string name = WxPath(l.transform).Replace('/', '.').Replace(' ', '_');
            if (name.Length > 36) name = name.Substring(name.Length - 36);
            bool Free(Vector3 e) => !Physics.CheckSphere(e, 0.4f, LkMask, QueryTriggerInteraction.Ignore);
            bool Sky(Vector3 e) => !Physics.Raycast(e, Vector3.up, 30f, LkMask, QueryTriggerInteraction.Ignore);
            float Ground(Vector3 e) => Physics.Raycast(new Vector3(e.x, e.y + 40f, e.z), Vector3.down, out var gh, 80f, LkMask, QueryTriggerInteraction.Ignore) ? gh.point.y : lp.y - 2f;
            float roof = Physics.Raycast(new Vector3(lp.x, lp.y + 30f, lp.z), Vector3.down, out var rh, 40f, LkMask, QueryTriggerInteraction.Ignore) ? rh.point.y : lp.y + 2f;
            string[] dirs = { "N", "NE", "E", "SE", "S", "SW", "W", "NW" };
            for (int k = 0; k < 8; k += 2)
            {
                float a = k * 45f * Mathf.Deg2Rad;
                var d = new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a));
                float wall = LkFirstHit(lp, d, 15f, 0.3f, out _);
                if (wall < 0f) continue;
                var e = lp + d * (wall + 8f);
                float g = Ground(e);
                var low = new Vector3(e.x, g + 2.5f, e.z);
                if (Free(low) && Sky(low))
                    list.Add(new LkView { Name = $"{name}-{dirs[k]}-low", Kind = "outside-low", Stand = new Vector3(e.x, g, e.z), Eye = low, Look = new Vector3(lp.x, Mathf.Max(g + 1f, lp.y - 1f), lp.z), Light = l });
                var e2 = lp + d * (wall + 10f);
                var high = new Vector3(e2.x, roof + 5f, e2.z);
                if (Free(high) && Sky(high))
                    list.Add(new LkView { Name = $"{name}-{dirs[k]}-high", Kind = "outside-high", Stand = new Vector3(e2.x, Ground(e2), e2.z), Eye = high, Look = lp + d * wall + Vector3.up * (roof - lp.y), Light = l });
            }
            // The room over the lamp.
            if (LkFirstHit(lp, Vector3.up, 6f, 0.3f, out var c1) >= 0f
                && Physics.Raycast(c1.point + Vector3.up * 1.2f, Vector3.down, out var fl, 1.25f, LkMask, QueryTriggerInteraction.Ignore))
            {
                float fy = fl.point.y;
                var room = new Vector3(lp.x, fy + 1.6f, lp.z);
                if (Free(room) && !Physics.Raycast(new Vector3(lp.x, fy + 0.1f, lp.z), Vector3.up, 2.2f, LkMask, QueryTriggerInteraction.Ignore))
                {
                    Vector3 best = Vector3.forward; float bestD = -1f;
                    for (int k = 0; k < 8; k++)
                    {
                        float a = k * 45f * Mathf.Deg2Rad;
                        var d = new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a));
                        float h = Physics.Raycast(room, d, out var hh, 20f, LkMask, QueryTriggerInteraction.Ignore) ? hh.distance : 20f;
                        if (h > bestD) { bestD = h; best = d; }
                    }
                    var eye = room - best * Mathf.Min(1f, 0.5f * bestD);
                    if (Free(eye))
                        list.Add(new LkView { Name = $"{name}-upstairs", Kind = "upstairs", Stand = new Vector3(eye.x, fy, eye.z), Eye = eye, Look = room + best * 4f + Vector3.up * 0.4f, Light = l });
                }
            }
            // The room under the lamp.
            if (LkFirstHit(lp, Vector3.down, 6f, 0.3f, out var f1) >= 0f
                && Physics.Raycast(f1.point + Vector3.down * 0.05f, Vector3.down, out var f2, 6f, LkMask, QueryTriggerInteraction.Ignore) && f2.distance > 2.2f)
            {
                float fy = f2.point.y;
                var under = new Vector3(lp.x, fy, lp.z);
                for (int k = 0; k < 8; k += 2)
                {
                    float a = k * 45f * Mathf.Deg2Rad;
                    var d = new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a));
                    var eye = under + d * 2.5f + Vector3.up * 1.6f;
                    if (!Free(eye) || Physics.Linecast(eye, under + Vector3.up * 0.1f, LkMask, QueryTriggerInteraction.Ignore)) continue;
                    list.Add(new LkView { Name = $"{name}-downstairs", Kind = "downstairs", Stand = new Vector3(eye.x, fy, eye.z), Eye = eye, Look = under, Light = l });
                    break;
                }
            }
            return list;
        }

        // ---- 2. a view in full ----

        private IEnumerator LkFull(LkView v, int index, float ts0, bool first, string ship, BepInEx.Configuration.ConfigEntryBase q,
                                   List<(LkView V, LkLightRow R)> lightRows, Dictionary<string, List<int>> causeRows, Action<Camera> holding)
        {
            Time.timeScale = ts0;
            Unpin();
            q.SetSerializedValue(ship);
            float want = v.Time >= 0f ? v.Time : LkNight;
            if (Mathf.Abs(Mathf.DeltaAngle(ModTime.TimeOfDay, want)) > 1f) yield return SetTimeAndWait(want);
            yield return MoveTo(v.Stand);
            yield return Pin(v.Eye, v.Look);
            yield return Wait(2f);   // a chunk's lights fade in over 1 s, the reach's and the live set's eases 0.4 s
            Time.timeScale = 0f;   // the cars stand still
            var cam = G1Cam();
            if (!cam) { v.Note = " (no camera)"; yield break; }
            if (_lkFov0 < 0f) { _lkFov0 = cam.fieldOfView; var c0 = cam; float f0 = _lkFov0; _restore.Add(() => { if (c0) c0.fieldOfView = f0; }); }
            float fovWas = cam.fieldOfView;
            cam.fieldOfView = v.Fov > 0f ? v.Fov : _lkFov0;
            yield return Frames(3);
            Info($"lamp-leak {v.Name}: time of day {ModTime.TimeOfDay:0.0}, field of view {cam.fieldOfView:0.#} (was {fovWas:0.#}), camera at {cam.transform.position}, forward {cam.transform.forward}");
            SvHold(cam, SvStops(cam));
            holding(cam);
            var lights = LkViewLights(cam, v.Eye);
            if (v.Light && v.Light.isActiveAndEnabled && !lights.Contains(v.Light)) { lights.Add(v.Light); LwAdd(v.Light); }
            yield return LkCubesWait(cam, lights, v.Name);
            LkShellSurvey(lights);
            string tag = $"lk{index:00}-{v.Name}";
            if (first)
            {
                // The ramp: the reference's frame time with 4, 12 and every light (up to 32) shadowed; past 1.5 s a frame the cap drops.
                LkRefPrep(lights);
                foreach (int n in new[] { 4, 12, lights.Count }.Where(n => n <= lights.Count).Distinct().OrderBy(n => n))
                {
                    var sub = lights.Take(n).ToList();
                    _lkRef = LkRefFor(sub);
                    yield return Frames(2);
                    float t0 = Time.realtimeSinceStartup;
                    yield return Frames(3);
                    float per = (Time.realtimeSinceStartup - t0) / 3f;
                    _lkRef = null;
                    Info($"lamp-leak ramp: the reference with {sub.Count} lights shadowed: {per * 1000f:0} ms a frame");
                    if (per > 1.5f) { _lkCap = Mathf.Max(4, sub.Count / 3); Info($"lamp-leak ramp: cap {_lkCap}"); break; }
                }
                lights = lights.Take(_lkCap).ToList();
            }
            LkRefPrep(lights);
            int glassR = _lkRefCasters.Count(x => x.R && x.R.sharedMaterials.Any(m => m && m.renderQueue >= 2500));
            Info($"lamp-leak {v.Name} ({v.Kind}): eye {v.Eye}, look {v.Look}; {lights.Count} indoor lights in view: " +
                 string.Join(", ", lights.Take(12).Select(l => $"'{WxPath(l.transform)}' {l.transform.position} range {l.range:0.#}")) +
                 $"; the reference's casters: {_lkRefCasters.Count} meshes ({_lkRefCasters.Count(x => x.Fixture)} fixtures left out, " +
                 $"{_lkRefCasters.Count(x => x.R && x.R.shadowCastingMode == ShadowCastingMode.Off)} that cast nothing, {glassR} with glass), {_lkRefGlass.Count} glass materials");
            var rf0 = LkRefFor(lights);
            // As the mod was (Unity's hard read at the old fixed sizes, the caster normal bias), against a hard reference: the
            // leak the owner saw, and why, light by light and pixel by pixel.
            if (LkRow("before"))
            {
                LkModBefore(true, ship);
                yield return Wait(0.5f);   // the live shadows' blend, 0.4 s
                var rfHard = rf0.With(r => r.Soft = false);
                LkFrame realB = null, rfB = null;
                yield return LkContrib(null, lights, r => realB = r);
                yield return LkContrib(rfHard, lights, r => rfB = r);
                if (realB != null && rfB != null)
                {
                    var diffB = LkCompare(realB.C, rfB.C, realB.W, realB.H);
                    v.LeakBefore = diffB.Leak; v.StrictBefore = diffB.Strict;
                    var shB = new HashSet<Light>(lights.Where(l => _lw.TryGetValue(l.GetInstanceID(), out var r) && r.Sh != LightShadows.None && r.Str > 0.5f));
                    Info($"lamp-leak {v.Name} at {ship} as the mod was: leak {diffB}; the mod shadows {shB.Count} of {lights.Count}");
                    LkOverview($"{tag}-before", realB, rfB);
                    LkCrops($"{tag}-before", realB, rfB, diffB, 4);
                    yield return LkPerLight(v, cam, lights, realB, rfB, diffB, shB, rfHard, realB.W, realB.H, lightRows, "before");
                }
                LkModBefore(false, ship);
                yield return Wait(0.5f);
            }
            LkFrame real = null, rf = null;
            yield return LkContrib(null, lights, r => real = r);
            yield return LkContrib(rf0, lights, r => rf = r);
            if (real == null || rf == null) { v.Note = " (the frames weren't read)"; SvHold(cam, null); yield break; }
            int w = real.W, h = real.H;
            var diff = LkCompare(real.C, rf.C, w, h);
            v.Leak = diff.Leak; v.Strict = diff.Strict;
            v.Lit = real.C.Count(c => c > LkThr);
            {
                var dk = LkCompare(rf.C, real.C, w, h);
                v.DarkPatch = dk.Comps.Count > 0 ? dk.Comps.Max(c => c.Area) : 0;
                v.Px = w * h;
                if (dk.Leak >= 50) LkCrops($"{tag}-{ship}-darker", real, rf, dk, 2);
            }
            // The mod's state in that frame (the light watch's records, taken after every mod hook).
            var modShadowed = new HashSet<Light>(lights.Where(l => _lw.TryGetValue(l.GetInstanceID(), out var r) && r.Sh != LightShadows.None && r.Str > 0.5f));
            Info($"lamp-leak {v.Name} at {ship}: leak {diff}; {v.Lit} px lit by the indoor lights; the mod shadows {modShadowed.Count} of them ({string.Join(", ", modShadowed.Select(l => l.name))}), " +
                 $"{LkGet("LastCount")} lights in all");
            // The live read's normal offset (ReadNormalTexels) at 1, a half and a quarter of a texel (the static read has none: it
            // reads the receiver's plane): the leak each leaves (window light on the ground at a grazing angle, moved by the
            // offset: the bands) and what each darkens; acne, the surface shadowing itself, shows in the darker patches (saved, to
            // look at).
            if (LkRow("offsets"))
            {
                var T = _lkLamp.GetType();
                float r0 = (float)T.GetField("ReadNormalTexels").GetValue(_lkLamp);
                var dk0 = LkCompare(rf.C, real.C, w, h);
                var rowsO = new List<string> { $"{r0:0.##} (shipping): leak {diff.Leak} ({diff.Strict} strict), darker {diff.Missing} ({dk0.Leak} in patches)" };
                if (dk0.Leak >= 50) LkCrops($"{tag}-offset{r0:0.##}-darker", real, rf, dk0, 2);
                try
                {
                    foreach (float nt in new[] { 1f, 0.5f, 0.25f }.Where(x => Mathf.Abs(x - r0) > 1e-3f))
                    {
                        T.GetField("ReadNormalTexels").SetValue(_lkLamp, nt);
                        yield return Frames(3);
                        LkFrame fo = null;
                        yield return LkContrib(null, lights, r => fo = r);
                        if (fo == null) continue;
                        var dn = LkCompare(fo.C, rf.C, w, h);
                        var dk = LkCompare(rf.C, fo.C, w, h);
                        rowsO.Add($"{nt}: leak {dn.Leak} ({dn.Strict} strict), darker {dn.Missing} ({dk.Leak} in patches)");
                        if (dk.Leak >= 50) LkCrops($"{tag}-offset{nt:0.##}-darker", fo, rf, dk, 2);
                    }
                }
                finally { T.GetField("ReadNormalTexels").SetValue(_lkLamp, r0); }
                yield return Frames(3);
                Info($"lamp-leak offsets {v.Name} at {ship}: the live read's normal offset (texels): {string.Join("; ", rowsO)}");
            }
            // The cheaper settings lamp-cost weighs: fewer live shadows (the rest on their static cubes), fewer taps in the soft
            // read, both; the leak each leaves here.
            if (LkRow("cheaper"))
            {
                var T = _lkLamp.GetType();
                var rowsC = new List<string>();
                try
                {
                    foreach (var (live, taps) in new[] { (4, 0), (0, 4), (4, 4) })
                    {
                        T.GetField("FixedBudget").SetValue(_lkLamp, live);
                        T.GetField("FixedTaps").SetValue(_lkLamp, taps);
                        yield return Wait(0.5f);   // the live shadows fade over 0.4 s
                        LkFrame fc = null;
                        yield return LkContrib(null, lights, r => fc = r);
                        if (fc == null) continue;
                        var dc = LkCompare(fc.C, rf.C, w, h);
                        rowsC.Add($"{(live > 0 ? $"{live} live" : "")}{(live > 0 && taps > 0 ? ", " : "")}{(taps > 0 ? $"{taps} taps" : "")}: leak {dc.Leak} ({dc.Strict} strict)");
                    }
                }
                finally
                {
                    T.GetField("FixedBudget").SetValue(_lkLamp, 0);
                    T.GetField("FixedTaps").SetValue(_lkLamp, 0);
                }
                yield return Wait(0.5f);
                Info($"lamp-leak cheaper {v.Name} at {ship} (leak {diff.Leak}): {string.Join("; ", rowsC)}");
            }
            // Glass casts nothing into the live shadows (LampShadows.GlassOff), as into the static cubes and the reference; the
            // same frame with Unity's casting (the glass in): what that darkens (a lamp's window light on the ground outside).
            if (LkRow("glass"))
            {
                var T = _lkLamp.GetType();
                int kept = (int)T.GetProperty("LastGlassOff").GetValue(_lkLamp);
                LkFrame fg = null;
                try
                {
                    T.GetField("GlassOff").SetValue(_lkLamp, false);
                    yield return Frames(3);
                    yield return LkContrib(null, lights, r => fg = r);
                }
                finally { T.GetField("GlassOff").SetValue(_lkLamp, true); }
                yield return Frames(3);
                if (fg != null)
                {
                    var dg = LkCompare(fg.C, rf.C, w, h);
                    var kg = LkCompare(rf.C, fg.C, w, h);
                    var k0 = LkCompare(rf.C, real.C, w, h);
                    Info($"lamp-leak glass {v.Name} at {ship}: {kept} glass materials kept from casting; with Unity's casting (the glass in): leak {dg.Leak} ({dg.Strict} strict), " +
                         $"darker {dg.Missing} ({kg.Leak} in patches); as shipped: leak {diff.Leak} ({diff.Strict} strict), darker {diff.Missing} ({k0.Leak} in patches)");
                    if (kg.Leak >= 50) LkCrops($"{tag}-glassin-darker", fg, rf, kg, 2);
                }
            }
            // The shadowed lights' own fixtures and shells cast nothing into the live shadows (LampShadows.OwnOff), as the cubes
            // and the reference leave them out; the same frame with them casting (as before): what that darkens.
            if (LkRow("own"))
            {
                var T = _lkLamp.GetType();
                int kept = (int)T.GetProperty("LastOwnOff").GetValue(_lkLamp);
                LkFrame fo = null;
                if (kept > 0)
                {
                    try
                    {
                        T.GetField("OwnOff").SetValue(_lkLamp, false);
                        yield return Frames(3);
                        yield return LkContrib(null, lights, r => fo = r);
                    }
                    finally { T.GetField("OwnOff").SetValue(_lkLamp, true); }
                    yield return Frames(3);
                }
                if (fo != null)
                {
                    var dz = LkCompare(fo.C, rf.C, w, h);
                    var kz = LkCompare(rf.C, fo.C, w, h);
                    int big = kz.Comps.Count > 0 ? kz.Comps.Max(c => c.Area) : 0;
                    Info($"lamp-leak own {v.Name} at {ship}: {kept} fixtures and shells of the shadowed lights kept from casting; with them casting: leak {dz.Leak} " +
                         $"({dz.Strict} strict), darker {dz.Missing} (the biggest patch {big} px); as shipped: leak {diff.Leak}, darker {diff.Missing} (the biggest patch {v.DarkPatch} px)");
                    if (kz.Leak >= 50) LkCrops($"{tag}-ownin-darker", fo, rf, kz, 2);
                }
                else Info($"lamp-leak own {v.Name} at {ship}: {kept} fixtures and shells of the shadowed lights kept from casting");
            }
            // A view that fails: its leak with the static cubes twice the size (3 MB a cube, not 0.75), so what's left of it at
            // the shipping size can be put down to the cubes' texels (or not).
            if (diff.Leak >= LkFail && LkRow("size"))
            {
                var T = _lkLamp.GetType();
                var rowsR = new List<string> { $"{T.GetProperty("CubeResNow", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(_lkLamp)} (shipping): leak {diff.Leak} ({diff.Strict} strict)" };
                try
                {
                    foreach (int res in new[] { 512 })
                    {
                        T.GetField("FixedCubeRes").SetValue(_lkLamp, res);
                        yield return Frames(3);   // the cubes of the old size dropped
                        yield return LkCubesWait(cam, lights, $"{v.Name} cubes at {res}");
                        // Both frames again: the snow has moved in the wait (the reference of before differed from it all over).
                        LkFrame fr = null, rfr = null;
                        yield return LkContrib(null, lights, r => fr = r);
                        yield return LkContrib(rf0, lights, r => rfr = r);
                        if (fr == null || rfr == null) { rowsR.Add($"{res}: not read"); continue; }
                        var dr = LkCompare(fr.C, rfr.C, w, h);
                        rowsR.Add($"{res}: leak {dr.Leak} ({dr.Strict} strict)");
                        LkOverview($"{tag}-cubes{res}", fr, rfr);
                    }
                }
                finally { T.GetField("FixedCubeRes").SetValue(_lkLamp, 0); }
                yield return Frames(3);
                yield return LkCubesWait(cam, lights, $"{v.Name} cubes back");
                Info($"lamp-leak cube size {v.Name} at {ship}: {string.Join("; ", rowsR)}");
            }
            // The nearest cubes read back against the physics rays, under each of a face's 8 orientations: the one the cube was
            // drawn in agrees most (LkCubeOrient).
            if ((v.Name == "village-close" || v.Name == "city") && LkRow("orient"))
                foreach (var l in lights.Where(x => x && LkIsCube(x)).OrderBy(x => (x.transform.position - v.Eye).sqrMagnitude).Take(3).ToList())
                {
                    string o = null;
                    yield return LkCubeOrient(l, x => o = x);
                    Info($"lamp-leak cube orientation {v.Name} '{WxPath(l.transform)}': {o}");
                }
            if ((v.Name == "village-close" || v.Name == "city" || v.Name == "street" || v.Name.StartsWith("Jelly")) && LkRow("alone"))
            {
                // The static cubes alone (no live shadows) against the same reference; acne (the surface shadowing itself) would
                // be in the darker crops.
                var T = _lkLamp.GetType();
                string row;
                try
                {
                    T.GetField("LiveOn").SetValue(_lkLamp, false);
                    yield return Wait(0.5f);   // the live shadows fade out over 0.4 s
                    LkFrame fm = null;
                    yield return LkContrib(null, lights, r => fm = r);
                    if (fm == null) row = "not read";
                    else
                    {
                        var dm = LkCompare(fm.C, rf.C, w, h);
                        row = $"{dm.Leak} px brighter ({dm.Strict} with no edge allowance, {dm.Rel} over 1.5 times), {dm.Missing} darker";
                        LkOverview($"{tag}-cubes-only", fm, rf);
                        LkCrops($"{tag}-cubes-only-darker", fm, rf, LkCompare(rf.C, fm.C, w, h), 3);
                    }
                }
                finally { T.GetField("LiveOn").SetValue(_lkLamp, true); }
                yield return Wait(0.5f);
                Info($"lamp-leak {v.Name}: the static cubes alone (no live shadows) against the reference: {row}");
            }
            if ((v.Name == "village-close" || v.Name == "city" || v.Name.StartsWith("Jelly") && !_lkRaysJelly) && LkRow("rays"))
            {
                if (v.Name.StartsWith("Jelly")) _lkRaysJelly = true;
                yield return LkRays(v, cam, lights, real, rf, rf0, w, h, tag);
            }
            LkOverview($"{tag}-{ship}", real, rf);
            LkCrops($"{tag}-{ship}", real, rf, diff, 4);

            // The noise (first view): the mod's frame against itself. The reference's convergence: at 2048, half the bias.
            if (first)
            {
                LkFrame again = null;
                yield return LkContrib(null, lights, r => again = r);
                var n1 = LkCompare(again?.C, real.C, w, h); var n2 = LkCompare(real.C, again?.C, w, h);
                Info($"lamp-leak noise ({v.Name}): the mod's frame against itself: {n1.Leak} and {n2.Leak} px (over 0.01: {n1.Over1}/{n2.Over1})");
                Check("lamp-leak: the noise floor: the mod's frame against itself differs in under 20 pixels both ways", n1.Leak >= 0 && n1.Leak < 20 && n2.Leak < 20, $"{n1.Leak}, {n2.Leak}");
            }
            if (LkRow("converge"))
            {
                LkFrame fine = null;
                yield return LkContrib(rf0.With(r => { r.Res = 2048; r.ResScale = 0f; r.Bias = 0.005f; r.NormalTexels = 0.5f; }), lights, r => fine = r);
                var c1 = LkCompare(rf.C, fine?.C, w, h); var c2 = LkCompare(fine?.C, rf.C, w, h);
                Info($"lamp-leak {v.Name}: the reference against itself at 2048 a face, half the bias and half the offset: {c1.Leak} px brighter, {c2.Leak} px darker");
                v.Note += $" (convergence {c1.Leak}/{c2.Leak})";
                if (c1.Leak + c2.Leak >= LkFail / 2) LkCrops($"{tag}-converge", rf, fine, c1.Leak >= c2.Leak ? c1 : c2, 2);
            }

            // The cause: the reference with one thing as the mod has it; the leak it brings back (against the full reference).
            if (LkRow("cause")) yield return LkAblate(v, lights, rf0, rf, w, h, modShadowed, ship, tag, causeRows, diff.Leak);

            // Each light's share, now (if it still leaks).
            if (diff.Leak >= LkFail && LkRow("perlight")) yield return LkPerLight(v, cam, lights, real, rf, diff, modShadowed, rf0, w, h, lightRows, "now");

            // Ultra.
            if (LkRow("ultra"))
            {
                q.SetSerializedValue("Ultra");
                yield return Wait(1f);   // the live set's blend (0.4 s) and the cube sizes' redraw
                LkFrame realU = null, rfU = null;
                yield return LkContrib(null, lights, r => realU = r);
                yield return LkContrib(rf0, lights, r => rfU = r);   // at Ultra's cube sizes and taps
                var diffU = LkCompare(realU?.C, rfU?.C, w, h);
                v.LeakU = diffU.Leak; v.StrictU = diffU.Strict;
                Info($"lamp-leak {v.Name} at Ultra: leak {diffU}; {LkGet("LastCount")} lights shadowed");
                if (realU != null && rfU != null && diffU.Leak > 0) LkCrops($"{tag}-Ultra", realU, rfU, diffU, 2);
                q.SetSerializedValue(ship);
            }
            SvHold(cam, null);
        }

        private IEnumerator LkAblate(LkView v, List<Light> lights, LkRef rf0, LkFrame rf, int w, int h, HashSet<Light> modShadowed, string ship, string tag,
                                     Dictionary<string, List<int>> causeRows, int leakNow)
        {
            float modBias = (float)LkGet("ShadowBias"), modNormal = (float)LkGet("NormalBias"), modNear = (float)LkGet("NearPlane");
            var abl = new (string Name, LkRef R)[]
            {
                ("only the lights the mod shadows", rf0.With(r => r.Only = modShadowed)),
                ("Unity's cube read (the mod's before: its 0.97 scale and bias 0.01)", rf0.With(r => { r.Exact = false; r.UBias = modBias; })),
                ("the caster normal bias the mod had (0.1)", rf0.With(r => r.UNormal = 0.1f)),
                ($"near {modNear} m", rf0.With(r => r.Near = modNear)),
                ("the mod's casters", rf0.With(r => r.Casters = false)),
                ("the culling masks", rf0.With(r => r.FullMask = false)),
                ($"the mod's cube sizes at {ship}", rf0.With(r => r.ResScale = 1f)),
                ($"the mod's cube sizes at {ship}, half the read's offset", rf0.With(r => { r.ResScale = 1f; r.NormalTexels = 0.5f; })),
                ($"the old fixed size at {ship} (Low, 256)", rf0.With(r => { r.Tier = LightShadowResolution.Low; r.Res = 0; r.ResScale = 0f; })),
                ("all the mod's shadow settings (its read, near, casters, masks and sizes)", rf0.With(r =>
                    { r.Bias = (float)LkGet("ReadBias"); r.NormalTexels = (float)LkGet("ReadNormalTexels"); r.UNormal = 0f; r.Near = modNear;
                      r.Casters = false; r.FullMask = false; r.ResScale = 1f; })),
            };
            var ablRows = new List<string>();
            foreach (var (name, ar) in abl)
            {
                LkFrame f = null;
                yield return LkContrib(ar, lights, r => f = r);
                var d = LkCompare(f?.C, rf.C, w, h);
                ablRows.Add($"{name} {d.Leak}");
                if (!causeRows.TryGetValue(name, out var list)) causeRows[name] = list = new List<int>();
                list.Add(d.Leak);
                if (d.Leak >= LkFail && f != null) LkCrops($"{tag}-cause-{name.Split(' ').Take(3).Aggregate((p, s) => p + "_" + s)}", f, rf, d, 2);
            }
            Info($"lamp-leak cause {v.Name}: leaked pixels with one thing as the mod has it: {string.Join("; ", ablRows)} (the mod's frame: {leakNow})");
        }
    }
}
