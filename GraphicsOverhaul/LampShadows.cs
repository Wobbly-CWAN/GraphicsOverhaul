// Shadows for the game's point lights on the physical model (lighting step 5 (3) f, strategy.md). The game's indoor and decor
// lights are point lights with no shadows; it keeps them dim enough that their light through walls and roofs doesn't show. At
// their physical brightness it does (the owner, on light-g9's sheets: a garage's roof edge and the grass by a house lit from
// inside), and the owner's fix is shadows, not dimmer lights. So every point light is physical and stopped by walls: per
// camera, the point lights in view that give the most light where the camera stands (the setting's count) get live cube-map
// shadows, soft, with the characters and the bodies that move; every point light near the camera also carries a static
// occlusion cube, drawn a slice a frame and again when what's round it changes (LampCubes.cs), which stops its light at the
// walls, floors and roofs when it has no live shadow;
// a light with neither yet stands under the guard (the height map). A light joining or leaving the live set fades: its shadow
// strength ramps, and the linear shader blends from its static cube's light to its live shadow's by that strength
// (DeferredShading.shader). Put back after each camera.
using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaul
{
    /// <summary>How many of the nearest point lights in view get shadows (and their physical brightness).</summary>
    public enum LampShadowQuality { Off, Low, Medium, High, Ultra }

    internal sealed partial class LampShadows : IDisposable
    {
        private readonly ManualLogSource _log;
        private readonly LightingFeature _lighting;
        private readonly ConfigEntry<LampShadowQuality> _quality;
        private readonly ModCameraHook _before, _after;
        private readonly List<Light> _points = new List<Light>();
        private readonly Dictionary<Camera, Dictionary<Light, float>> _fades = new Dictionary<Camera, Dictionary<Light, float>>();
        private readonly Dictionary<Camera, int> _stepped = new Dictionary<Camera, int>();
        private struct Saved { public Light L; public LightShadows Shadows; public float Strength, Near, Bias, NormalBias; public LightShadowResolution Res; public int Custom; }
        private readonly List<Saved> _saved = new List<Saved>();
        private readonly Plane[] _planes = new Plane[6];

        public float MaxDistance = 60f;    // a light farther than this (to its range's edge) is never shadowed
        public float FadeSeconds = 0.4f;   // a light's shadow and brightness ramp over this when it joins or leaves the set
        public float NearPlane = 0.2f;     // the cube map's near plane (Unity's default): the fixture round the light casts nothing
        // The owner: "we're still having some issues with light bleed from interior lights ... tiny gaps at the edges through
        // which light escapes". Unity's defaults (bias 0.05, normal bias 0.4) push a point light's shadow off the surfaces by
        // up to 0.4 of a cube-map texel along the normal, opening bright seams where walls meet roofs and floors; and shadow
        // casters draw front faces only, so a wall one sheet thick seen from inside casts nothing. So the shadowed lights get a
        // tighter bias, and the meshes within their reach cast from both sides while they're shadowed (per camera, put back
        // after). ForceCasters also makes meshes that cast nothing (Off) cast, both sides, if they're big (any side over
        // CasterMinSize m): the self-test's switch, to learn whether the houses' walls are among them.
        public float ShadowBias = 0.01f, NormalBias = 0.1f;
        // The mod reads the shadowed lights' cubes itself (DeferredShading.shader GOCubeShadowExact): Unity's read compares the
        // receiver's distance x 0.97 (lamp-leak's probe: _LightProjectionParams.w), so anything up to 3% of its distance behind
        // a wall (15 cm at 5 m: a wall's thickness) counts as lit, and it fades the shadow out at the game's shadow distance
        // (20 m at its Low and Medium). The mod's read: a constant ReadBias and the receiver moved ReadNormalTexels cube texels
        // along its normal; the casters aren't inset (normal bias 0), which would move the wall's face deeper too. Half a texel:
        // the offset moves a window's light on the ground at a grazing angle by about three times itself (lamp-leak: a whole
        // texel left 615 to 1883 px of such bands per view against the reference, half 0 to 129), and the soft read compares
        // each tap against the receiver's own plane, so a half shows no acne where the static read's does (lampleak-q-win).
        public bool OwnRead = true;
        public float ReadBias = 0.01f, ReadNormalTexels = 0.5f;
        private static readonly int IdLampShadow = Shader.PropertyToID("_GOLampShadow"), IdLampSoft = Shader.PropertyToID("_GOLampSoft");
        // Soft edges (the owner: "at specific angles, shadows have a lot of stairstepping ... interior light shadows that go
        // outside"): a cube face's texels, projected metres out through a window onto the ground at a grazing angle, show as
        // steps. The mod's read filters each shadowed light's cube over the penumbra its emitter casts (EmitterRadius, a bulb;
        // the penumbra grows with the distance from the blocker, so a frame's shadow is crisp at the sill and soft metres out),
        // never under MinTexels texels, which hides the steps. Taps by quality: a fixed pattern, no noise (the game has no TAA).
        public float EmitterRadius = 0.03f, MinTexels = 1.5f;
        public bool SoftOn = true;   // the self-test's switch: off, hard edges (GOCubeShadowExact)
        public int FixedRes = 0;     // the self-test's: over 0, every cube this size (the footprint's choice ignored)
        public int FixedBudget = 0;  // the self-test's: over 0, this many live shadows at every setting (lamp-cost weighs fewer)
        public int FixedTaps = 0;    // the self-test's: over 0, the soft read's taps at every setting (lamp-cost weighs fewer)
        // Low and Medium 4: lamp-cost (lampcost-d, 1080p) put Medium's extra GPU time at 2.16 ms in walk01 with 12 taps and 1.62
        // with 4, and lamp-leak's stairs found the edge as smooth (its 50% line 0.262 px RMS from a smooth curve, 0.261 with 12).
        public static int Taps(LampShadowQuality q) => q <= LampShadowQuality.Medium ? 4 : 16;
        /// <summary>The light a point light gives at a place, in the shader's terms: intensity / (1 + 25 d^2 / r^2), r the game's
        /// range (the reach stretched it).</summary>
        public float AtCamera(Light l, Vector3 at)
        {
            float r = l.range / Mathf.Max(1f, GuardReach);
            return l.intensity / (1f + 25f * (l.transform.position - at).sqrMagnitude / Mathf.Max(1e-4f, r * r));
        }

        // The cube's size from the light's footprint on screen: about a texel to TexelPixels pixels on what it lights nearest the
        // camera (the worst case: a receiver at its game range from it, as near the camera as that allows), in powers of two
        // from 128 to the quality's most. Small cubes for lights far off, fine ones for lights near or lighting near (lamp-leak:
        // a city light 14 m inside lighting the facade by the camera leaked at 256 a face, where a texel there is 11 cm and a
        // wall the light grazes records depths that far apart).
        public float TexelPixels = 2f;
        public static int MaxRes(LampShadowQuality q) => q == LampShadowQuality.Low ? 256 : q == LampShadowQuality.Medium ? 512 : q == LampShadowQuality.High ? 1024 : 2048;
        /// <summary>The cube size for a light seen from a camera (also the self-test's).</summary>
        public int ResFor(Camera cam, Light l)
        {
            float range = l.range / Mathf.Max(1f, GuardReach);   // the game's range (the reach stretched it)
            float dist = (l.transform.position - cam.transform.position).magnitude;
            float d = Mathf.Clamp(Mathf.Min(range, dist), 1f, 16f), dc = Mathf.Max(1f, dist - range);
            float t = Mathf.Tan(0.5f * cam.fieldOfView * Mathf.Deg2Rad);
            float want = 2f * d / Mathf.Max(1e-4f, 2f * dc * t / Mathf.Max(1, cam.pixelHeight) * TexelPixels);
            int res = 128;
            while (res < want && res < MaxRes(_quality.Value)) res *= 2;
            return res;
        }
        public bool TwoSided = true, ForceCasters = false;
        // Glass (the transparent queue) casts nothing into the live shadows while the camera draws (its caster pass off, put back
        // after), as it casts nothing into the static cubes: Unity's casters take it, so a lamp's window light went dark on
        // the ground outside once its light was shadowed live, and the read skip carried that to the static cubes' lights too.
        // The glass is a material's, so for this camera the sun's shadows pass it as well, as they would.
        public bool GlassOff = true;
        private readonly List<Material> _passOff = new List<Material>();
        public int LastGlassOff { get; private set; }   // the self-test's: glass materials kept from casting on the last camera
        public bool OwnOff = true;   // the shadowed lights' own fixtures and shells cast nothing while the camera draws (CastBothSides)
        public int LastOwnOff { get; private set; }     // the self-test's: those kept from casting on the last camera
        public bool LiveOn = true;   // the self-test's switch: off, no live shadows (the static cubes and the guard only)
        public float CasterMinSize = 1.5f;
        /// <summary>The guard (DeferredShading.shader): every point light physical, the height map keeping an indoor light's
        /// light under its own roof. Set by the plugin after the precipitation is made.</summary>
        public PrecipFeature Precip;
        /// <summary>Set by the plugin: the light reach, which finds the lights.</summary>
        public LightReach Reach;
        public bool Guard = true;
        private bool _keepAdded;
        private static readonly int IdLampHeight = Shader.PropertyToID("_GOLampHeight"), IdLampMap = Shader.PropertyToID("_GOLampMap"),
            IdLampTexel = Shader.PropertyToID("_GOLampMapTexel");
        private readonly List<(Renderer R, ShadowCastingMode Was)> _castSaved = new List<(Renderer, ShadowCastingMode)>();
        private readonly Dictionary<Camera, (int Key, List<Renderer> Near, HashSet<Material> Glass, List<Renderer> Own)> _nearCasters =
            new Dictionary<Camera, (int, List<Renderer>, HashSet<Material>, List<Renderer>)>();
        private readonly List<Vector3> _lightsTmp = new List<Vector3>();
        private readonly HashSet<int> _nearSet = new HashSet<int>();
        /// <summary>The self-test's: meshes in the shadowed lights' reach on the last camera, by what they cast (On, Off, TwoSided,
        /// ShadowsOnly), and how many were switched to both sides.</summary>
        public int[] LastCasterModes { get; } = new int[4];
        public int LastTwoSided { get; private set; }
        /// <summary>The self-test's: the lights shadowed for the last camera, and their strengths.</summary>
        public int LastCount { get; private set; }

        // How many live shadows: each costs its casters drawn into a cube every frame on the CPU (lamp-leak's cost at walk03:
        // 8 lights about 2 ms of frame time), so a few; the rest are stopped by their static cubes (LampCubes.cs). Cube sizes by
        // footprint keep the far ones small (128 a face is 98k texels).
        public static int Budget(LampShadowQuality q) => q == LampShadowQuality.Low ? 4 : q == LampShadowQuality.Medium ? 8 : q == LampShadowQuality.High ? 12 : q == LampShadowQuality.Ultra ? 16 : 0;

        public LampShadows(BaseUnityPlugin mod, ManualLogSource log, LightingFeature lighting, ConfigEntry<LampShadowQuality> quality)
        {
            _log = log;
            _lighting = lighting;
            _quality = quality;
            _before = ModCameras.OnBeforeRender(mod, "lamp shadows", Before, -5);   // after the lighting (-10) decided the linear path
            _after = ModCameras.OnAfterRender(mod, "lamp shadows", After, -5);
        }

        private void Before(ModCamera c)
        {
            var cam = c.Camera;
            int budget = LiveOn ? (FixedBudget > 0 ? FixedBudget : Budget(_quality.Value)) : 0;
            Shader.SetGlobalVector(IdLampShadow, Vector4.zero);
            Shader.SetGlobalVector(IdLampCube, Vector4.zero);
            if (Precip != null && !_keepAdded)
            {
                _keepAdded = true;
                Precip.KeepNear.Add(GuardKeep);
            }
            // In a sealed room (a portal room, D72) every point light is physical (Lighting.PointScaleNow) and the guard stands
            // down: it keeps an indoor light's light under its own roof so none leaks outdoors, and a portal room has no outdoors.
            // Its height map would be the island's ground far over the room (or the sea), whose tops over a light and over the
            // floor it lights differ, so it would cut the lamps' light (DeferredShading.shader GOLampGuard: "the same roof").
            bool sealedRoom = cam && _lighting.SealedOf(cam) >= 0.5f;
            if (Guard && !sealedRoom && Precip != null && cam && Precip.MapOf(cam, out var map, out var mbox))
            {
                Shader.SetGlobalTexture(IdLampHeight, map);
                Shader.SetGlobalVector(IdLampMap, new Vector4(mbox.x, mbox.y, mbox.z, 1f));
                Shader.SetGlobalFloat(IdLampTexel, mbox.z / Mathf.Max(1, map.width));
            }
            else Shader.SetGlobalVector(IdLampMap, Vector4.zero);
            if (!cam || !_lighting.Physical || !_lighting.LinearOn(cam))
            {
                _fades.Remove(cam);
                LastCount = 0;
                return;
            }
            CubesBefore(cam);
            // The point lights on this frame, as the light reach found them (LightReach.cs ActivePoints; it runs first).
            _points.Clear();
            if (Reach != null) _points.AddRange(Reach.ActivePoints);
            if (!_fades.TryGetValue(cam, out var fades)) _fades[cam] = fades = new Dictionary<Light, float>();
            // The point lights whose reach is in view, the brightest where the camera stands first: the light each gives there,
            // intensity / (1 + 25 d^2 / r^2) with the game's range r (the shader's falloff, LightReach.cs), a light chosen last
            // frame counting a quarter more so two near-equal lights don't trade places back and forth. Not the distance to the
            // reach's edge: the reach (twice the range, LightReach ran first) holds the camera for most lights in a building, so
            // that left them tied in the game's own order, and the budget went to lights across the street while the one under
            // the floor lit the room above through it (lamp-leak: the bank's upstairs, 492736 pixels from one unshadowed lamp).
            GeometryUtility.CalculateFrustumPlanes(cam, _planes);
            var pos = cam.transform.position;
            var chosen = new HashSet<Light>();
            if (budget > 0)
            {
                foreach (var l in _points
                    .Where(l => l && l.isActiveAndEnabled && l.intensity > 0f && l.shadows == LightShadows.None
                                && (l.transform.position - pos).magnitude - l.range < MaxDistance
                                && GeometryUtility.TestPlanesAABB(_planes, new Bounds(l.transform.position, Vector3.one * (2f * l.range))))
                    .OrderByDescending(l => AtCamera(l, pos) * (fades.TryGetValue(l, out float was) && was > 0f ? 1.25f : 1f))
                    .Take(budget))
                    chosen.Add(l);
            }
            // Ease each light's strength toward 1 in the set and 0 out of it, once a frame per camera.
            int frame = Time.frameCount;
            if (!_stepped.TryGetValue(cam, out int last) || last != frame)
            {
                _stepped[cam] = frame;
                float step = Mathf.Clamp01(Time.unscaledDeltaTime / Mathf.Max(0.01f, FadeSeconds));
                foreach (var l in chosen) if (!fades.ContainsKey(l)) fades[l] = 0f;
                foreach (var l in fades.Keys.ToList())
                {
                    if (!l) { fades.Remove(l); continue; }
                    float f = Mathf.Clamp01(fades[l] + (chosen.Contains(l) ? step : -step));
                    if (f <= 0f && !chosen.Contains(l)) fades.Remove(l); else fades[l] = f;
                }
            }
            int n = 0;
            foreach (var kv in fades)
            {
                var l = kv.Key;
                if (!l || !l.isActiveAndEnabled || kv.Value <= 0f) continue;
                _saved.Add(new Saved { L = l, Shadows = l.shadows, Strength = l.shadowStrength, Near = l.shadowNearPlane, Res = l.shadowResolution, Custom = l.shadowCustomResolution, Bias = l.shadowBias, NormalBias = l.shadowNormalBias });
                l.shadows = LightShadows.Hard;
                l.shadowStrength = kv.Value;
                l.shadowNearPlane = NearPlane;
                l.shadowCustomResolution = FixedRes > 0 ? FixedRes : ResFor(cam, l);
                l.shadowBias = ShadowBias;
                l.shadowNormalBias = OwnRead ? 0f : NormalBias;
                n++;
            }
            LastCount = n;
            if (OwnRead && n > 0)
            {
                Shader.SetGlobalVector(IdLampShadow, new Vector4(1f, ReadBias, ReadNormalTexels, 0f));
                Shader.SetGlobalVector(IdLampSoft, new Vector4(EmitterRadius, MinTexels, SoftOn ? (FixedTaps > 0 ? FixedTaps : Taps(_quality.Value)) : 0, MinTexels));
            }
            CastBothSides(cam, fades);
        }

        // The guard's request to the height field (OcclusionFeature.KeepNear). The guard reads the field only at a point light and
        // at the pixels it lights (DeferredShading.shader GOLampGuard), so it asks for the fine tiles within each light's reach
        // (its range stretched as LightReach stretches it), not the whole field round the camera. LinearRan: this runs in
        // Update, before any render sets this frame's LinearFrame. Not in a sealed room: the guard stands down there (Before).
        public float GuardReach = 2f;    // LightReach.PointReach: a point light lights out to this times its range
        public float GuardNear = 120f;   // a cheap first cut: lights farther than this (to their reach's edge) aren't passed on (the
                                         // field keeps fine tiles only within its fine radius anyway; past it the guard reads coarse)
        private readonly List<Vector3> _guardDiscs = new List<Vector3>();
        private float _guardDiscsAt = -100f;

        private void GuardKeep(Camera k, List<Vector3> discs)
        {
            if (!Guard || !k || !_lighting.Physical || !_lighting.LinearRan(k) || _lighting.SealedOf(k) >= 0.5f) return;
            // The lights' discs (x, z, reach), from the list Before keeps, again every quarter second.
            if (Time.unscaledTime - _guardDiscsAt > 0.25f)
            {
                _guardDiscsAt = Time.unscaledTime;
                _guardDiscs.Clear();
                foreach (var l in _points)
                {
                    if (!l || !l.isActiveAndEnabled || l.intensity <= 0f) continue;
                    var lp = l.transform.position;
                    _guardDiscs.Add(new Vector3(lp.x, lp.z, l.range * GuardReach + 1f));
                }
            }
            var p = k.transform.position;
            foreach (var d in _guardDiscs)
                if (Mathf.Abs(d.x - p.x) < GuardNear + d.z && Mathf.Abs(d.y - p.z) < GuardNear + d.z) discs.Add(d);
        }

        /// <summary>The meshes within the shadowed lights' reach cast from both sides for this camera (put back in After): those
        /// each light's static cube drew (LampCubes.cs: its reach, no fixture or shell of its own, no glass, no bodies in motion),
        /// less any that is a fixture or shell of another shadowed light (a jelly lamp's body cast both sides darkened its own
        /// light: lamp-leak run m, JellyLight_1's light 38 px in the frame against the reference's 2380). And each shadowed
        /// light's own fixture and shell (its cube left them out) cast nothing for this camera (OwnOff): Unity draws every caster
        /// into every live cube, and the near plane (0.2 m) cuts only the part of a fixture that close, so a jelly lamp's body
        /// still shut in its own light (lamp-leak run s: the jellies' window light gone, JellyLight_1's view 36064 px darker in
        /// one patch, none with the static cubes alone). As the reference's casters, so the fixture is no caster for the other
        /// lights either. A light with no cube yet keeps Unity's casting. Kept per camera until its lights or their cubes change.</summary>
        private void CastBothSides(Camera cam, Dictionary<Light, float> fades)
        {
            for (int i = 0; i < 4; i++) LastCasterModes[i] = 0;
            LastTwoSided = 0;
            if (!TwoSided && !ForceCasters && !GlassOff && !OwnOff) return;
            int key = 17;
            foreach (var kv in fades)
                if (kv.Key && kv.Value > 0f)
                {
                    key = key * 31 + kv.Key.GetInstanceID();
                    if (_cubes.TryGetValue(kv.Key, out var cb) && cb.Ready) key = key * 31 + cb.Version;   // its lists as swapped in
                }
            if (!_nearCasters.TryGetValue(cam, out var nc) || nc.Key != key)
            {
                _lightsTmp.Clear();
                foreach (var kv in fades) if (kv.Key && kv.Value > 0f) _lightsTmp.Add(kv.Key.transform.position);
                var near = nc.Near ?? new List<Renderer>();
                var glass = nc.Glass ?? new HashSet<Material>();
                var own = nc.Own ?? new List<Renderer>();
                near.Clear();
                glass.Clear();
                own.Clear();
                _nearSet.Clear();
                foreach (var kv in fades)
                {
                    if (!kv.Key || kv.Value <= 0f || !_cubes.TryGetValue(kv.Key, out var cb) || !cb.Ready) continue;
                    glass.UnionWith(cb.Glass);
                    var p = kv.Key.transform.position;
                    foreach (var r in cb.Hide)
                        if (r && (Fixture(r.bounds, p) || Shell(r.bounds, p, ShellReach))) own.Add(r);
                    foreach (var r in cb.Drawn)
                    {
                        if (!r || !_nearSet.Add(r.GetInstanceID())) continue;
                        var b = r.bounds;
                        bool mine = false;
                        foreach (var lp in _lightsTmp) if (Fixture(b, lp) || Shell(b, lp, ShellReach)) { mine = true; break; }
                        if (!mine) near.Add(r);
                    }
                }
                _nearCasters[cam] = nc = (key, near, glass, own);
            }
            LastOwnOff = 0;
            if (OwnOff)
                foreach (var r in nc.Own)
                {
                    if (!r || r.shadowCastingMode == ShadowCastingMode.Off) continue;
                    _castSaved.Add((r, r.shadowCastingMode));
                    r.shadowCastingMode = ShadowCastingMode.Off;
                    LastOwnOff++;
                }
            if (GlassOff)
                foreach (var m in nc.Glass)
                    if (m && m.GetShaderPassEnabled("ShadowCaster")) { m.SetShaderPassEnabled("ShadowCaster", false); _passOff.Add(m); }
            LastGlassOff = _passOff.Count;
            if (!TwoSided && !ForceCasters) return;
            foreach (var r in nc.Near)
            {
                if (!r) continue;
                var mode = r.shadowCastingMode;
                if (mode >= ShadowCastingMode.Off && mode <= ShadowCastingMode.ShadowsOnly) LastCasterModes[(int)mode]++;
                bool flip = TwoSided && mode == ShadowCastingMode.On;
                if (ForceCasters && mode == ShadowCastingMode.Off)
                {
                    var e = r.bounds.size;
                    flip = Mathf.Max(e.x, Mathf.Max(e.y, e.z)) >= CasterMinSize;
                }
                if (!flip) continue;
                _castSaved.Add((r, mode));
                r.shadowCastingMode = ShadowCastingMode.TwoSided;
                LastTwoSided++;
            }
        }

        private void After(ModCamera c)
        {
            for (int i = _saved.Count - 1; i >= 0; i--)
            {
                var s = _saved[i];
                if (!s.L) continue;
                s.L.shadows = s.Shadows;
                s.L.shadowStrength = s.Strength;
                s.L.shadowNearPlane = s.Near;
                s.L.shadowResolution = s.Res;
                s.L.shadowCustomResolution = s.Custom;
                s.L.shadowBias = s.Bias;
                s.L.shadowNormalBias = s.NormalBias;
            }
            _saved.Clear();
            for (int i = _castSaved.Count - 1; i >= 0; i--) if (_castSaved[i].R) _castSaved[i].R.shadowCastingMode = _castSaved[i].Was;
            _castSaved.Clear();
            foreach (var m in _passOff) if (m) m.SetShaderPassEnabled("ShadowCaster", true);
            _passOff.Clear();
            Shader.SetGlobalVector(IdLampShadow, Vector4.zero);
            Shader.SetGlobalVector(IdLampCube, Vector4.zero);
        }

        public void Update()
        {
            if (_fades.Count > 0) foreach (var c in _fades.Keys.ToList()) if (!c) { _fades.Remove(c); _stepped.Remove(c); _nearCasters.Remove(c); }
            UpdateCubes();
        }

        public void Dispose()
        {
            After(null);
            DisposeCubes();
            _before?.Dispose();
            _after?.Dispose();
        }
    }
}
