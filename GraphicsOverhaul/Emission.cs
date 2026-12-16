// Graphics Overhaul: the game's glowing things in physical units on the physical model (D70: "evaluate and remodel each light
// source so it ... has proper emission, brightness to get that awesome HDR look"). Each emissive material of the game gets a
// class (a home window, a sign, a neon tube, a string light, a street lamp's head, a headlight, a flame...) with a luminance
// in cd/m2 (physical-values.md section 11: estimates from each thing's wattage and size), and the frame is made to hold that
// luminance at the camera's exposure: a Lambertian surface of luminance L shows x = pi L / 6400 x Kx, as a white card under
// pi L lux does, so a bulb stands as far above a wet street at dusk as it does in life, and the lens bloom (LensBloom.cs)
// spreads its light. Unclassed materials keep the window anchor (Lighting.EmissionScaleNow: the home window at WindowCd, the
// rest at the game's ratio to it).
// How each kind of shader reaches the frame, and so how it's set:
//   - deferred, emission in the G-buffer (Standard's _EmissionColor, the Wobbly emissive shaders' colour or strength, the
//     fairground's animated lights, the Standard Surface particles' embers and sparks): the compose (Linear.shader) maps the
//     emission it finds to light at the window anchor, in proportion above white. The material's value is scaled by the
//     class's ratio to its own anchored luminance, solved once per value: the exposure rides the compose's scale.
//   - forward with an HDR property (the glowing particles' _Emission, the job markers, the legacy _TintColor): drawn after
//     the encode, straight into the frame. Per camera, the property is set to the frame's value for the class's light at
//     this exposure (the encode with its tail, BloomFeature.EncodeFor), which the lens bloom undoes to that light.
//   - forward flames with only a vertex colour (WobblyParticleUnlitCutout and WobblyParticleUnlit: fires, torches, candles,
//     the explosions' fireballs): their materials are shared with water spray, foam and steam, so the flames' renderers get
//     EmitParticle.shader (the same draw, with the class's light on the physical model's cameras) while the physical model
//     is on, and their own material back when it goes off.
//   - the fake light cones (WobblyVolumetricSpotLight): not emitters but light scattered by the air out of a lamp's beam. Their
//     luminance is the in-scatter, beta x p x E x l (the air's scattering from its haze, a forward phase, the beam's light and
//     its depth), so they all but vanish in clear air and show in fog (D70: "makes those light cones significantly more
//     visible"), until the froxel fog draws real beams and they go.
// Per gameplay camera, only where the linear path and the physical model run: set in the camera's hook (after the lighting's,
// so Kx is this camera's) and put back after it, so the gamma path, Physical off, the water's reflection cameras and every
// other camera see the game's own values. A value the game changed during the camera (a light switched) is left as it set it.
using System;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GraphicsOverhaul
{
    internal sealed class EmissionClasses : IDisposable
    {
        /// <summary>How a material's glow reaches the frame (and so how it's set).</summary>
        public enum Kind
        {
            /// <summary>A deferred colour property (HDR): scaled so the compose's light is the class's.</summary>
            Colour,
            /// <summary>A deferred scalar that multiplies a texture's colour (a white texel is the reference).</summary>
            Strength,
            /// <summary>A forward colour: per camera, the frame's value for the class's light.</summary>
            Forward,
            /// <summary>A forward scalar on the vertex colour (a white particle is the reference).</summary>
            ForwardStrength,
            /// <summary>A flame particle renderer on EmitParticle.shader.</summary>
            Flame,
        }

        /// <summary>A class: its luminance (cd/m2) and the estimate behind it.</summary>
        public sealed class Class
        {
            public readonly string Name;
            public float Cd;
            public readonly string Why;
            public readonly bool Scatter;   // the light cones: Cd is per (1 / m of the air's scattering), times the haze's beta
            public float Kelvin;            // > 0: the class's colour is this colour temperature, not the material's own hue
            public bool Deep;               // the material's hue deepened (each gamma channel squared): a coloured lens, not a pastel
            public Class(string name, float cd, string why, bool scatter = false, float kelvin = 0f, bool deep = false) { Name = name; Cd = cd; Why = why; Scatter = scatter; Kelvin = kelvin; Deep = deep; }
        }

        private readonly struct Rule
        {
            public readonly string Material, Class, Prop;
            public readonly Kind Kind;
            public readonly float Gain;       // forward: the shader's own factor on the colour (2 for the legacy particles' _TintColor)
            public readonly bool Coverage;    // forward: the colour's alpha is the coverage (the cones): light / alpha
            public readonly float Kelvin;     // > 0: this material's colour temperature, over its class's
            public Rule(string material, string cls, Kind kind, string prop, float gain = 1f, bool coverage = false, float kelvin = 0f)
            { Material = material; Class = cls; Kind = kind; Prop = prop; Gain = gain; Coverage = coverage; Kelvin = kelvin; }
        }

        public readonly Dictionary<string, Class> Classes = new Dictionary<string, Class>();

        private void DefineClasses()
        {
            // One line each (physical-values.md 11): the thing's light (wattage x efficacy: LED ~90 lm/W, incandescent ~12,
            // halogen ~25, coloured LEDs less) over its visible area as the game draws it, L = lm / (pi x area); a reflector
            // aiming it at the viewer, x3. The game's area, not the real thing's: the glow's energy is the light's flux, and the
            // game draws its decorative bulbs some 30 times the size of real ones (a Christmas bulb about 0.3 m across). At a real
            // mini bulb's luminance they carried a hundred times a real string's light and washed the city out (light-emit a).
            Add(new Class("window", 6f, "measured district average (physical-values.md 7)"));
            Add(new Class("sign", 100f, "measured lit signs, 25 to 400 (physical-values.md 7)"));
            Add(new Class("neon", 1000f, "15 mm tube, 10 W/m x 15 lm/W = 150 lm/m over 0.047 m2/m"));
            // Tuned with the owner (2026-12-16, emit-d's sheet: "Christmas lights are too bright, carousel lights not enough",
            // "street lights are not bright enough"): the strings as LED sets, the fairground's bulbs as real incandescents.
            Add(new Class("string", 50f, "a 0.5 W LED C9 x 80 = 40 lm, drawn ~0.3 m across: both faces 0.12 m2, coloured glass x0.7"));
            Add(new Class("bulb", 80f, "a 3 W LED festoon bulb x 80 = 240 lm... drawn ~0.3 m across, frosted: about 80"));
            Add(new Class("fairground", 1500f, "a 25 W fairground bulb x 12 = 300 lm out of a clear 6 cm globe, drawn larger: about 1,500"));
            Add(new Class("button", 250f, "an illuminated push button's lens, a deep colour (owner: buttons too bright, \"a filament that produces the color and the rest is deeper darker\")", deep: true));
            Add(new Class("buttonlens", 2000f, "the game's push-button lens on EmitButton.shader: its core, an LED die seen through the lens, a little white-hot; the rest of the lens 0.03% of it, a deep dark red (tuned live with the owner's filament reference, 2026-12-16)"));
            Add(new Class("lamphead", 10000f, "street lamp head, a frosted diffuser (28,000 was a bit too bright, 18,000 still too bright and too yellow, owner); warm white 3500 K (2700 K too orange, owner)", kelvin: Street));
            Add(new Class("lamp", 3500f, "15 W LED x 90 = 1,350 lm from a 20 cm frosted globe, 0.126 m2"));
            Add(new Class("lampdim", 1000f, "5 W LED x 90 = 450 lm from a 20 cm globe"));
            Add(new Class("strip", 3000f, "36 W fluorescent x 80 = 2,900 lm behind a 6 cm x 1.2 m opal cover, 0.3 m2"));
            Add(new Class("panel", 250f, "backlit glow panel, as a lit sign's 100 to 300 (1,000 put the city's two roof globes above the near street lamps, emit-e)"));
            Add(new Class("headlight", 6000f, "55 W halogen, ~1,000 lm out of a 0.02 m2 lens, seen off its beam: about an eighth of the 50,000 on axis (a moped's at 50,000 was \"too much\", 10,000 still glared, owner); white at the street lamps' 3500 K, not the game's green-yellow tint (owner: \"headlights can be same temp\")", kelvin: Street));
            Add(new Class("tail", 1000f, "5 W x 12 = 60 lm, a red lens passing a fifth, over 0.01 m2, x3 reflector"));
            Add(new Class("brake", 5000f, "21 W x 12 = 250 lm, a red lens passing a fifth, over 0.01 m2, x3 reflector"));
            Add(new Class("reverse", 20000f, "21 W x 12 = 250 lm through a clear lens (0.8) over 0.01 m2, x3 reflector"));
            Add(new Class("emergency", 8000f, "a light bar's red LED module, seen off its beam: about a fifth of the 40,000 on axis (40,000 made a parked one a red blob across a street, emit-e)"));
            Add(new Class("emergencyblue", 3000f, "the blue module, off its beam: a fifth of 15,000 (blue LEDs give fewer lumens per watt)"));
            Add(new Class("signal", 15000f, "10 W coloured LED x 50 = 500 lm out of a 200 mm lens (0.031 m2), x3 reflector"));
            Add(new Class("indicator", 2000f, "lit button or warning lamp: 0.1 W LED x 50 = 5 lm behind a 3 cm cap, 7e-4 m2"));
            Add(new Class("screen", 250f, "a TV or monitor's white, 250 (panel specs)"));
            Add(new Class("marker", 100f, "game markers and pickups: no real counterpart, set as a lit sign"));
            Add(new Class("fire", 1000f, "campfire ~2,000 lm from a 0.5 x 0.6 m flame, both faces 0.6 m2"));
            Add(new Class("torch", 2000f, "torch ~500 lm from a 0.15 x 0.3 m flame, both faces 0.09 m2"));
            Add(new Class("candle", 10000f, "candle 12 lm from a 1 x 2 cm flame, both faces 4e-4 m2"));
            Add(new Class("embers", 1000f, "embers off a fire: about its flame"));
            Add(new Class("sparks", 30000f, "hot steel at ~1,600 C, a blackbody's ~5e4 at half emissivity"));
            Add(new Class("explosion", 5000f, "a fuel fireball: a fire's flame, thicker and hotter, about x5"));
            Add(new Class("effect", 5000f, "glowing effects (thrusters, blasts, energy): set as the fireball"));
            Add(new Class("firework", 20000f, "a firework star is a small flare: about twice a candle"));
            Add(new Class("cone", 30f, "beam in-scatter beta x p x E x l: p 0.05/sr, E 300 lux, l 2 m (x beta per m)", scatter: true));
        }

        private void Add(Class c) => Classes[c.Name] = c;

        // ---- which material is which (evidence-game-lights.md sections 2 to 4, scratch/.../scripts-emit's scans) ----
        private static readonly Rule[] Rules =
        {
            // Standard, _EMISSION into the G-buffer
            new Rule("Room_Night_Light", "window", Kind.Colour, "_EmissionColor"),
            new Rule("Head_Lights", "headlight", Kind.Colour, "_EmissionColor"),   // also the Space Centre billboards' night mesh
            new Rule("Brake_Lights", "brake", Kind.Colour, "_EmissionColor"),
            new Rule("Brake_Dim_Lights", "tail", Kind.Colour, "_EmissionColor"),
            new Rule("Reverse_Lights", "reverse", Kind.Colour, "_EmissionColor"),
            new Rule("Emergency_Red_Lights", "emergency", Kind.Colour, "_EmissionColor"),
            new Rule("Emergency_Blue_Lights", "emergencyblue", Kind.Colour, "_EmissionColor"),
            new Rule("Taxi Light", "sign", Kind.Colour, "_EmissionColor"),
            new Rule("TrafficLight_Red", "signal", Kind.Colour, "_EmissionColor"),
            new Rule("TrafficLight_Yellow", "signal", Kind.Colour, "_EmissionColor"),
            new Rule("TrafficLight_Green", "signal", Kind.Colour, "_EmissionColor"),
            new Rule("YellowLight", "bulb", Kind.Colour, "_EmissionColor"),        // market lights, Christmas tree stars
            new Rule("Yellow Glow Light", "bulb", Kind.Colour, "_EmissionColor"),  // Prop_Lights, IdeaBulb
            new Rule("White Light", "lamp", Kind.Colour, "_EmissionColor"),        // sewer and Space Centre lamps, tunnels
            new Rule("Dim White Light", "lampdim", Kind.Colour, "_EmissionColor"), // sewer lanterns
            new Rule("SpaceStationLight", "lamp", Kind.Colour, "_EmissionColor"),
            new Rule("Red Glow Light", "indicator", Kind.Colour, "_EmissionColor"),   // alarms, levers, dock warning lights
            new Rule("Green Glow Light", "indicator", Kind.Colour, "_EmissionColor"),
            new Rule("Blue Glow Light", "indicator", Kind.Colour, "_EmissionColor"),
            new Rule("Disco_BlueLight", "neon", Kind.Colour, "_EmissionColor"),    // NeonLight, NeonStar (arcade, disco)
            new Rule("Disco_RedLight", "neon", Kind.Colour, "_EmissionColor"),
            new Rule("Disco_GreenLight", "neon", Kind.Colour, "_EmissionColor"),
            new Rule("Button", "button", Kind.Colour, "_EmissionColor"),
            new Rule("ModButton_On", "button", Kind.Colour, "_EmissionColor"),
            // Particles/Standard Surface (deferred cutout; the emission is _EmissionColor only, not the particle's colour)
            new Rule("Ember", "embers", Kind.Colour, "_EmissionColor"),
            new Rule("Spark", "sparks", Kind.Colour, "_EmissionColor"),
            new Rule("Lightning spark", "sparks", Kind.Colour, "_EmissionColor"),
            new Rule("Radiation Spark", "sparks", Kind.Colour, "_EmissionColor"),
            // Wobbly cutout double-sided emissive: a flat _EmissiveColour into the G-buffer
            new Rule("RedLights", "string", Kind.Colour, "_EmissiveColour"),       // Straight_Christmas_Lights, trains
            new Rule("GreenLights", "string", Kind.Colour, "_EmissiveColour"),
            new Rule("PurpleLights", "string", Kind.Colour, "_EmissiveColour"),
            new Rule("Wobble Run Decals Emissive", "marker", Kind.Colour, "_EmissiveColour"),
            // Wobbly emissive: texture x strength into the G-buffer
            new Rule("Props Emissive 3", "lamp", Kind.Strength, "_EmmisiveStrength"),     // outdoor bulbs, sewer lanterns
            new Rule("Props Emissive 0.8", "strip", Kind.Strength, "_EmmisiveStrength"),  // StripLight, MailBox
            new Rule("Props Emissive 1.5", "panel", Kind.Strength, "_EmmisiveStrength"),  // Door, Rocket Interior
            new Rule("Space_Props Emissive", "panel", Kind.Strength, "_EmmisiveStrength"),
            new Rule("Space Station Decals Cutout Emmissive", "string", Kind.Strength, "_EmmissionStrength"),   // MallTreeLights
            new Rule("FairGround Animated Lights", "fairground", Kind.Strength, "_Emission"),   // the ferris wheel's bulbs
            // forward, HDR on the vertex colour
            new Rule("Particle Billboard Replace Emissive", "firework", Kind.ForwardStrength, "_Emission"),   // fireworks, ship trails
            new Rule("Particle Billboard Replace Emissive light", "effect", Kind.ForwardStrength, "_Emission"), // blasts, thrusters
            new Rule("Spark Emissive", "sparks", Kind.ForwardStrength, "_Emission"),
            new Rule("Explosion", "explosion", Kind.Forward, "_TintColor", gain: 2f),   // legacy Alpha Blended (the cannon)
            new Rule("JobAccept", "marker", Kind.Forward, "_EmissionColour"),
            // the fake light cones
            new Rule("Lamp Post Spotlight", "cone", Kind.Forward, "_Emission", coverage: true, kelvin: Street),
            new Rule("QuizSpotLight", "cone", Kind.Forward, "_Emission", coverage: true),
            new Rule("WindowLightBeam", "cone", Kind.Forward, "_Emission", coverage: true),
            new Rule("Dream Castle Light Cone Night", "cone", Kind.Forward, "_Emission", coverage: true),
            new Rule("Cinema Projector Light", "cone", Kind.Forward, "_Emission", coverage: true),
        };

        // The flames' renderers: their GameObject's name (or its parent's), on the two shared vertex-colour materials.
        private static readonly (string Prefix, string Class)[] FlameNames =
        {
            ("Fire_0", "fire"), ("BurningFlame", "fire"), ("Flame", "fire"), ("FlameWide", "fire"), ("Furnace Fire", "fire"),
            ("Sewer Furnace Fire", "fire"), ("Fire01", "torch"), ("Small Candle Fire", "candle"), ("Smaller Flame", "candle"),
            ("Old Explosion", "explosion"), ("Subexplosion", "explosion"),
        };
        private static readonly string[] FlameMaterials = { "Particle Billboard Replace Cutout", "Particle Billboard Replace" };

        private sealed class Tracked
        {
            public Material M;
            public Rule R;
            public Class C;
            public int Id;
            public bool IsFloat;
            public Color Base, Set;           // the game's value read at this camera, and what was set
            public float BaseF, SetF;
            public bool Applied;
            public Color SolvedFor = new Color(-1, -1, -1, -1);
            public float SolvedForF = -1f;
            public float Scale = 1f;          // deferred: the solved scale (or strength) for SolvedFor
        }

        private sealed class FlameMat { public Material Ours; public Class C; }

        private readonly ManualLogSource _log;
        private readonly LightingFeature _lighting;
        private readonly BloomFeature _bloom;
        private readonly SkyFeature _sky;
        private readonly ModCameraHook _before, _after;
        private readonly Dictionary<string, List<Rule>> _byName = new Dictionary<string, List<Rule>>(StringComparer.Ordinal);
        private readonly List<Tracked> _tracked = new List<Tracked>();
        private readonly HashSet<Material> _known = new HashSet<Material>();
        private readonly Dictionary<(Material, string), FlameMat> _flameMats = new Dictionary<(Material, string), FlameMat>();
        private readonly Dictionary<ParticleSystemRenderer, Material> _flames = new Dictionary<ParticleSystemRenderer, Material>();
        private readonly UnityEngine.Events.UnityAction<Scene, LoadSceneMode> _onLoaded;
        private static readonly int IdEmitK = Shader.PropertyToID("_GOEmitK"), IdCd = Shader.PropertyToID("_GOCd");
        private float _scanAt = -100f;
        private bool _scanSoon = true, _swapped;
        // The component passes (lamp posts, light bars, buttons) walk every object in memory, 7 to 9 ms each on the laptop (emit-l-win):
        // they run on the first scan, after a scene loads, when the material pass met a material it hadn't seen, and every
        // FullEvery-th scan as a backstop. Otherwise a scan is the material pass and the flames only.
        private bool _full = true;
        private int _sinceFull;
        public int FullEvery = 8;
        private readonly HashSet<Material> _seen = new HashSet<Material>();
        public int FullScans { get; private set; }
        public int LightScans { get; private set; }
        public float RescanSeconds = 15f;

        /// <summary>The switch (the console's and the self-test's): off, every material keeps the window anchor.</summary>
        public bool Enabled = true;
        /// <summary>The self-test's: classes that emit nothing on the physical model (to find their pixels).</summary>
        public readonly HashSet<string> Mute = new HashSet<string>();
        /// <summary>The self-test's: what the last camera got (materials set), the air's beta for the cones, the last scan's ms.</summary>
        public int LastApplied { get; private set; }
        public float LastBeta { get; private set; }
        public float LastScanMs { get; private set; }
        public int Flames => _flames.Count;
        /// <summary>A white vertex colour's light as EmitParticle.shader reads it (the encode's inverse at 0.98).</summary>
        public static readonly float WhiteLight = -Mathf.Log(1f - Mathf.Pow(0.98f, 2.2f));

        public EmissionClasses(BaseUnityPlugin mod, ManualLogSource log, LightingFeature lighting, BloomFeature bloom, SkyFeature sky)
        {
            _log = log;
            _lighting = lighting;
            _bloom = bloom;
            _sky = sky;
            DefineClasses();
            foreach (var r in Rules)
            {
                if (!_byName.TryGetValue(r.Material, out var l)) _byName[r.Material] = l = new List<Rule>();
                l.Add(r);
            }
            // After the lighting (-10: Kx), the light reach (-6) and the lamp shadows (-5); before the bloom (0) sets the tail.
            _before = ModCameras.OnBeforeRender(mod, "emission classes", Before, -4);
            _after = ModCameras.OnAfterRender(mod, "emission classes", After, -4);
            _onLoaded = (s, m) => { _scanSoon = true; _full = true; };
            SceneManager.sceneLoaded += _onLoaded;
            ModConsole.Add(mod, "emission", Usage, Command);
        }

        /// <summary>A class's luminance now (cd/m2): its own, or for the cones the in-scatter at this haze.</summary>
        public float CdOf(Class c, float beta) => c.Scatter ? c.Cd * beta : c.Cd;

        /// <summary>The air's scattering coefficient (1/m): the bloom's (clear air's, plus the game's fog over its clear weather).</summary>
        public float Beta() => _bloom.AirBeta();

        /// <summary>Every tracked material, its class and kind (the self-test's census and the console's).</summary>
        public IEnumerable<(Material M, string Class, Kind Kind, string Prop)> TrackedList()
        {
            foreach (var t in _tracked) if (t.M) yield return (t.M, t.C.Name, t.R.Kind, t.R.Prop);
            foreach (var kv in _flames)
                if (kv.Key)
                    foreach (var f in _flameMats.Values)
                        if (f.Ours == kv.Key.sharedMaterial) { yield return (f.Ours, f.C.Name, Kind.Flame, "vertex colour"); break; }
        }

        public void Update()
        {
            bool want = Enabled && _lighting.PhysicalNow && _sky.EmitParticleShader;
            if (_phase < 0 && (_scanSoon || Time.unscaledTime - _scanAt > RescanSeconds || want && !_swapped))
            {
                _phase = 0;
                _scanSoon = false;
                _scanAt = Time.unscaledTime;
                _scanWorst = 0f;
            }
            if (_phase >= 0) ScanStep(want);
            if (!want && _swapped) RestoreFlames();
        }

        // The scan, a step a frame (emit-i-win: the whole of it in one frame was 17 ms, every RescanSeconds): the materials'
        // list, then the names a budget a frame, then the lamp posts, the light bars, the buttons and the flames, a frame each.
        private int _phase = -1, _matAt;
        private Material[] _mats;
        private float _scanWorst;
        private readonly float[] _phaseMs = new float[6];
        public float ScanBudgetMs = 1f;
        /// <summary>The last scan's worst frame per step (ms): the list, the names, the lamp posts, the light bars, the buttons,
        /// the flames.</summary>
        public string ScanPhases => $"list {_phaseMs[0]:0.00}, names {_phaseMs[1]:0.00}, lamps {_phaseMs[2]:0.00}, bars {_phaseMs[3]:0.00}, buttons {_phaseMs[4]:0.00}, flames {_phaseMs[5]:0.00}";
        /// <summary>True while a scan is under way (the self-test's: it waits for the next to finish).</summary>
        public bool Scanning => _phase >= 0;

        /// <summary>Finds the loaded materials the rules name (copies a script made, "X (Instance)", included), the lamp posts'
        /// lit material, and the flames' renderers (prefabs too, so a fire spawned later is already on the flame shader).</summary>
        private void ScanStep(bool swapFlames)
        {
            float t0 = Time.realtimeSinceStartup;
            int ph = Mathf.Clamp(_phase, 0, 5);
            if (_phase == 0) Array.Clear(_phaseMs, 0, _phaseMs.Length);
            switch (_phase)
            {
                case 0:
                    _tracked.RemoveAll(t => !t.M);
                    _known.RemoveWhere(m => !m);
                    _mats = Resources.FindObjectsOfTypeAll<Material>();
                    _matAt = 0;
                    _seen.RemoveWhere(m => !m);
                    if (++_sinceFull >= FullEvery) _full = true;
                    _phase = 1;
                    break;
                case 1:
                    while (_matAt < _mats.Length)
                    {
                        var m = _mats[_matAt++];
                        if (m && _seen.Add(m)) _full = true;
                        if (m && !_known.Contains(m))
                        {
                            string n = m.name;
                            int inst = n.IndexOf(" (Instance)", StringComparison.Ordinal);
                            if (inst >= 0) n = n.Substring(0, inst);
                            if (_byName.TryGetValue(n, out var rules)) Track(m, rules);
                        }
                        if ((_matAt & 63) == 0 && (Time.realtimeSinceStartup - t0) * 1000f > ScanBudgetMs) break;
                    }
                    if (_matAt >= _mats.Length)
                    {
                        _mats = null;
                        if (_full) { _phase = 2; _full = false; _sinceFull = 0; FullScans++; }
                        else { _phase = 5; LightScans++; }
                    }
                    break;
                case 2: TrackLampPosts(); _phase = 3; break;
                case 3: TrackEmergency(); _phase = 4; break;
                case 4: TrackButtons(); _phase = 5; break;
                default:
                    if (swapFlames) SwapFlames();
                    _phase = -1;
                    break;
            }
            float dt = (Time.realtimeSinceStartup - t0) * 1000f;
            _phaseMs[ph] = Mathf.Max(_phaseMs[ph], dt);
            _scanWorst = Mathf.Max(_scanWorst, dt);
            if (_phase < 0) LastScanMs = _scanWorst;
        }

        private void Track(Material m, List<Rule> rules)
        {
            foreach (var r in rules)
            {
                if (!Classes.TryGetValue(r.Class, out var c)) continue;
                int id = Shader.PropertyToID(r.Prop);
                if (!m.HasProperty(id)) continue;
                bool isFloat = r.Kind == Kind.Strength || r.Kind == Kind.ForwardStrength;
                _tracked.Add(new Tracked { M = m, R = r, C = c, Id = id, IsFloat = isFloat });
                _known.Add(m);
                return;
            }
        }

        // LampPost.lightMaterial: the street lamps' lit head (the material they swap in at night, G/LampPost.cs:100).
        private static readonly FieldInfo LampPostLit = typeof(LampPost).GetField("lightMaterial", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo LampPostLight = typeof(LampPost).GetField("light", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        /// <summary>The street lamps' colour temperature: their heads, cones and lights (the owner: "shift more towards 2700k", then
        /// "2700k is too orange, like a 3500k").</summary>
        // Street: a class's or rule's kelvin that follows StreetKelvin (the lamps, their cones, the headlights), so it can be tuned live.
        private const float Street = -1f;
        public float StreetKelvin = 3500f;
        public bool StreetLightsKelvin = true;

        /// <summary>A colour temperature as a gamma-space colour, the brightest channel 1 (Tanner Helland's fit to the
        /// blackbody's sRGB, 1000 to 40,000 K).</summary>
        public static Color KelvinGamma(float k)
        {
            float t = Mathf.Clamp(k, 1000f, 40000f) / 100f, r, g, b;
            if (t <= 66f) { r = 255f; g = 99.4708025861f * Mathf.Log(t) - 161.1195681661f; }
            else { r = 329.698727446f * Mathf.Pow(t - 60f, -0.1332047592f); g = 288.1221695283f * Mathf.Pow(t - 60f, -0.0755148492f); }
            b = t >= 66f ? 255f : t <= 19f ? 0f : 138.5177312231f * Mathf.Log(t - 10f) - 305.0447927307f;
            var c = new Color(Mathf.Clamp01(r / 255f), Mathf.Clamp01(g / 255f), Mathf.Clamp01(b / 255f), 1f);
            float m = Mathf.Max(c.r, Mathf.Max(c.g, c.b));
            return new Color(c.r / m, c.g / m, c.b / m, 1f);
        }

        private static float LinLum(Color c) => 0.2126f * Mathf.Pow(c.r, 2.2f) + 0.7152f * Mathf.Pow(c.g, 2.2f) + 0.0722f * Mathf.Pow(c.b, 2.2f);

        // The street lamps' lights, recoloured to StreetKelvin at the same luminance for the physical model's cameras.
        private sealed class LampLight { public Light L; public Color Base, Set; public bool Applied; }
        private readonly List<LampLight> _lampLights = new List<LampLight>();
        private readonly HashSet<Light> _lampLightSet = new HashSet<Light>();
        private void TrackLampPosts()
        {
            if (LampPostLit == null) return;
            _lampLights.RemoveAll(l => !l.L);
            _lampLightSet.RemoveWhere(l => !l);
            foreach (var o in Resources.FindObjectsOfTypeAll<LampPost>())
            {
                if (LampPostLight != null && LampPostLight.GetValue(o) is Light pl && pl && _lampLightSet.Add(pl)) _lampLights.Add(new LampLight { L = pl });
                var m = LampPostLit.GetValue(o) as Material;
                if (!m) continue;
                if (_known.Contains(m))
                {
                    // Named by a rule too (a shared "White Light"?): the lamp post's own class wins.
                    foreach (var t in _tracked) if (t.M == m && !t.Applied) t.C = Classes["lamphead"];
                    continue;
                }
                string prop = m.HasProperty("_EmissionColor") ? "_EmissionColor" : m.HasProperty("_EmissiveColour") ? "_EmissiveColour" : null;
                if (prop != null) Track(m, new List<Rule> { new Rule(m.name, "lamphead", Kind.Colour, prop) });
            }
        }

        // PlayerVehicleEmergencyLight.redLightMaterial / blueLightMaterial: the light bars' lit materials (G/PlayerVehicleEmergencyLight.cs:150).
        // The island reuses the same material names for decorations (the Christmas tree's red baubles, emit-f): a material an
        // emergency rule names that no light bar swaps in is a decoration, at the Christmas strings' light.
        private static readonly FieldInfo EmRed = typeof(PlayerVehicleEmergencyLight).GetField("redLightMaterial", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public),
            EmBlue = typeof(PlayerVehicleEmergencyLight).GetField("blueLightMaterial", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        public string DecorClass = "string";
        public int EmergencyOnBars { get; private set; }
        public int EmergencyAsDecor { get; private set; }
        public string BarMaterials => string.Join(", ", _barMats.Where(m => m).Select(m => m.name).Distinct());
        private readonly HashSet<Material> _barMats = new HashSet<Material>();
        private void TrackEmergency()
        {
            if (EmRed == null || EmBlue == null || !Classes.TryGetValue(DecorClass, out var decor)) return;
            _barMats.Clear();
            foreach (var o in Resources.FindObjectsOfTypeAll<PlayerVehicleEmergencyLight>())
            {
                if (EmRed.GetValue(o) is Material r && r) _barMats.Add(r);
                if (EmBlue.GetValue(o) is Material b && b) _barMats.Add(b);
            }
            EmergencyOnBars = EmergencyAsDecor = 0;
            foreach (var t in _tracked)
            {
                if (!t.M || t.Applied || (t.R.Class != "emergency" && t.R.Class != "emergencyblue")) continue;
                bool bar = _barMats.Contains(t.M);
                t.C = bar ? Classes[t.R.Class] : decor;
                if (bar) EmergencyOnBars++; else EmergencyAsDecor++;
            }
        }

        // TouchButtonSet.onMaterial / offMaterial: the game's pressable buttons (garage doors, machines; G/TouchButtonSet.cs:139).
        // Whatever their material is named (a "Green Glow Light" is an indicator elsewhere), a button's lit lens is the button class.
        private static readonly FieldInfo BtnOn = typeof(TouchButtonSet).GetField("onMaterial", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public),
            BtnOff = typeof(TouchButtonSet).GetField("offMaterial", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        public int ButtonMaterials { get; private set; }
        private readonly HashSet<Material> _btnMats = new HashSet<Material>();
        private void TrackButtons()
        {
            if (BtnOn == null || BtnOff == null || !Classes.TryGetValue("button", out var button)) return;
            _btnMats.Clear();
            foreach (var o in Resources.FindObjectsOfTypeAll<TouchButtonSet>())
            {
                if (BtnOn.GetValue(o) is Material a && a) _btnMats.Add(a);
                if (BtnOff.GetValue(o) is Material b && b) _btnMats.Add(b);
            }
            foreach (var m in _btnMats)
            {
                if (_known.Contains(m)) continue;
                if (m.IsKeywordEnabled("_EMISSION") && m.HasProperty("_EmissionColor"))
                    Track(m, new List<Rule> { new Rule(m.name, "button", Kind.Colour, "_EmissionColor") });
            }
            ButtonMaterials = 0;
            foreach (var t in _tracked)
            {
                if (!t.M || t.Applied || !_btnMats.Contains(t.M)) continue;
                t.C = button;
                ButtonMaterials++;
            }
            SwapLenses();
        }

        // The lens material "Button" (Standard, on the lens mesh "Button": lighting/buttons.md) onto EmitButton.shader: a core
        // and a deeper lens on the physical model, the game's look elsewhere. The material is shared by every button.
        private readonly Dictionary<Material, Shader> _lensShader = new Dictionary<Material, Shader>();
        public bool ButtonLenses = true;
        public int Lenses => _lensShader.Count;
        private void SwapLenses()
        {
            var shader = _sky.EmitButtonShader;
            if (!ButtonLenses || !shader || !Classes.TryGetValue("buttonlens", out var lens)) return;
            foreach (var t in _tracked)
            {
                if (!t.M || t.Applied || t.IsFloat || t.R.Kind != Kind.Colour) continue;
                var m = t.M;
                string n = m.name;
                int inst = n.IndexOf(" (Instance)", StringComparison.Ordinal);
                if (inst >= 0) n = n.Substring(0, inst);
                if (n != "Button") continue;
                if (!_lensShader.ContainsKey(m))
                {
                    if (!m.shader || m.shader.name != "Standard") continue;
                    _lensShader[m] = m.shader;
                    int q = m.renderQueue;
                    m.shader = shader;
                    m.renderQueue = q;
                }
                t.C = lens;
            }
        }

        private void RestoreLenses()
        {
            foreach (var kv in _lensShader) if (kv.Key && kv.Value) { int q = kv.Key.renderQueue; kv.Key.shader = kv.Value; kv.Key.renderQueue = q; }
            _lensShader.Clear();
        }

        private void SwapFlames()
        {
            var shader = _sky.EmitParticleShader;
            if (!shader) return;
            var ours = Ours();
            if (_notFlame.Count > 4096) _notFlame.Clear();
            foreach (var r in Resources.FindObjectsOfTypeAll<ParticleSystemRenderer>())
            {
                if (!r || _flames.ContainsKey(r)) continue;
                var m = r.sharedMaterial;
                if (!m) continue;
                // Judged before on this material: not a flame (its name and its parents' looked at once, not every scan).
                if (_notFlame.TryGetValue(r, out var was) && ReferenceEquals(was, m)) continue;
                if (ours.TryGetValue(m, out var game))   // a copy of a prefab already swapped
                {
                    _flames[r] = game;
                    r.GetPropertyBlock(_mpb);
                    _mpb.SetFloat(IdRef, 1f / PeakLight(r.GetComponent<ParticleSystem>()));
                    r.SetPropertyBlock(_mpb);
                    continue;
                }
                if (Array.IndexOf(FlameMaterials, m.name) < 0) { _notFlame[r] = m; continue; }
                string cls = FlameClass(r.gameObject.name) ?? FlameClass(r.transform.parent ? r.transform.parent.name : null);
                if (cls == null || !Classes.TryGetValue(cls, out var c)) { _notFlame[r] = m; continue; }
                if (!_flameMats.TryGetValue((m, cls), out var fm)) _flameMats[(m, cls)] = fm = new FlameMat { Ours = FlameMaterial(shader, m), C = c };
                _flames[r] = m;
                r.sharedMaterial = fm.Ours;
                // The class is the flame's brightest part, whatever its hue (a torch's near white, a fireball's orange): this
                // system's brightest vertex colour reads as the class's luminance.
                r.GetPropertyBlock(_mpb);
                _mpb.SetFloat(IdRef, 1f / PeakLight(r.GetComponent<ParticleSystem>()));
                r.SetPropertyBlock(_mpb);
            }
            _swapped = true;
        }

        private readonly MaterialPropertyBlock _mpb = new MaterialPropertyBlock();
        private readonly Dictionary<ParticleSystemRenderer, Material> _notFlame = new Dictionary<ParticleSystemRenderer, Material>();
        private static readonly int IdRef = Shader.PropertyToID("_GORef");

        /// <summary>The light of a particle system's brightest vertex colour (its start colours times its colours over
        /// lifetime), as EmitParticle.shader reads a colour (the encode's inverse, luminance); a white particle's without one.</summary>
        public static float PeakLight(ParticleSystem ps)
        {
            if (!ps) return WhiteLight;
            float Dec(float v) => -Mathf.Log(1f - Mathf.Pow(Mathf.Clamp(v, 0f, 0.98f), 2.2f));
            var starts = Colours(ps.main.startColor);
            var col = ps.colorOverLifetime;
            var lifes = col.enabled ? Colours(col.color) : new List<Color> { Color.white };
            float best = 0f;
            foreach (var a in starts)
                foreach (var b in lifes)
                    best = Mathf.Max(best, 0.2126f * Dec(a.r * b.r) + 0.7152f * Dec(a.g * b.g) + 0.0722f * Dec(a.b * b.b));
            return best > 1e-3f ? best : WhiteLight;
        }

        private static List<Color> Colours(ParticleSystem.MinMaxGradient g)
        {
            var o = new List<Color>();
            void Keys(Gradient gr) { if (gr != null) foreach (var k in gr.colorKeys) o.Add(k.color); }
            switch (g.mode)
            {
                case ParticleSystemGradientMode.Color: o.Add(g.color); break;
                case ParticleSystemGradientMode.TwoColors: o.Add(g.colorMin); o.Add(g.colorMax); break;
                case ParticleSystemGradientMode.Gradient: case ParticleSystemGradientMode.RandomColor: Keys(g.gradient); break;
                case ParticleSystemGradientMode.TwoGradients: Keys(g.gradientMin); Keys(g.gradientMax); break;
            }
            if (o.Count == 0) o.Add(Color.white);
            return o;
        }

        /// <summary>Our flame materials, each to the game's it stands for.</summary>
        private Dictionary<Material, Material> Ours()
        {
            var d = new Dictionary<Material, Material>();
            foreach (var kv in _flameMats) if (kv.Value.Ours) d[kv.Value.Ours] = kv.Key.Item1;
            return d;
        }

        private static string FlameClass(string n)
        {
            if (string.IsNullOrEmpty(n)) return null;
            foreach (var (p, c) in FlameNames) if (n.StartsWith(p, StringComparison.Ordinal)) return c;
            return null;
        }

        private static Material FlameMaterial(Shader shader, Material game)
        {
            bool cutout = game.shader && game.shader.name.EndsWith("Cutout", StringComparison.Ordinal);
            var m = new Material(shader) { name = game.name + " (GO flame)", renderQueue = game.renderQueue, hideFlags = HideFlags.DontSave };
            if (game.HasProperty("_ParticleBillboardReplacement"))
            {
                m.SetTexture("_ParticleBillboardReplacement", game.GetTexture("_ParticleBillboardReplacement"));
                m.SetTextureScale("_ParticleBillboardReplacement", game.GetTextureScale("_ParticleBillboardReplacement"));
                m.SetTextureOffset("_ParticleBillboardReplacement", game.GetTextureOffset("_ParticleBillboardReplacement"));
            }
            if (game.HasProperty("_Cutoff")) m.SetFloat("_Cutoff", game.GetFloat("_Cutoff"));
            m.SetFloat("_GOCutout", cutout ? 1f : 0f);
            m.SetFloat("_GOSrc", cutout ? (float)UnityEngine.Rendering.BlendMode.One : (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
            m.SetFloat("_GODst", cutout ? (float)UnityEngine.Rendering.BlendMode.Zero : (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            m.SetFloat("_GOZWrite", cutout ? 1f : 0f);
            m.SetFloat("_GORef", 1f / WhiteLight);
            return m;
        }

        private void RestoreFlames()
        {
            // Every renderer on one of ours, tracked or not (copies the game made of a swapped prefab since the last scan).
            var ours = Ours();
            if (ours.Count > 0)
                foreach (var r in Resources.FindObjectsOfTypeAll<ParticleSystemRenderer>())
                    if (r && r.sharedMaterial && ours.TryGetValue(r.sharedMaterial, out var game))
                        r.sharedMaterial = game;   // its block's _GORef stays: the game's shader has none
            _flames.Clear();
            _swapped = false;
        }

        private void Before(ModCamera c)
        {
            LastApplied = 0;
            var cam = c.Camera;
            if (!Enabled || !cam || !_lighting.LinearOn(cam) || !_lighting.PhysicalNow) { Shader.SetGlobalFloat(IdEmitK, 0f); return; }
            float kx = _lighting.Kx, beta = Beta(), k = Mathf.PI / 6400f * kx;
            LastBeta = beta;
            Shader.SetGlobalFloat(IdEmitK, k);
            // The compose's light per unit of EmissionLum is EmissionScaleNow; the class's light is pi L / 6400 x Kx. So the
            // material's EmissionLum must be L / WindowCd x EmissionLum(window) (the window anchor's own construction).
            float pow = _lighting.EmissionPower;
            float perCd = LightingFeature.EmissionLum(LightingFeature.WindowEmission, pow) / Mathf.Max(1e-3f, _lighting.WindowCd);
            foreach (var t in _tracked)
            {
                if (!t.M) continue;
                bool mute = Mute.Count > 0 && Mute.Contains(t.C.Name);
                float cd = CdOf(t.C, beta);
                if (t.IsFloat)
                {
                    t.BaseF = t.M.GetFloat(t.Id);
                    if (t.BaseF <= 0f) continue;   // a material the game turned off stays off
                    if (t.R.Kind == Kind.Strength)
                    {
                        if (t.BaseF != t.SolvedForF) { t.Scale = SolveGrey(cd * perCd, pow); t.SolvedForF = t.BaseF; }
                        t.SetF = mute ? 0f : t.Scale;
                    }
                    else t.SetF = mute ? 0f : _bloom.EncodeFor(cam, k * cd);   // a white particle at the class's light
                    t.M.SetFloat(t.Id, t.SetF);
                }
                else
                {
                    t.Base = t.M.GetColor(t.Id);
                    float kel = !StreetLightsKelvin ? 0f : t.R.Kelvin != 0f ? t.R.Kelvin : t.C.Kelvin;
                    if (kel < 0f) kel = StreetKelvin;
                    var hue = t.Base;
                    if (kel > 0f && Mathf.Max(t.Base.r, Mathf.Max(t.Base.g, t.Base.b)) > 1e-6f) { hue = KelvinGamma(kel); hue.a = t.Base.a; }
                    else if (t.C.Deep)
                    {
                        hue = new Color(t.Base.r * t.Base.r, t.Base.g * t.Base.g, t.Base.b * t.Base.b, t.Base.a);
                        // The class is a fully lit lens (brightest channel 1); a dimmer one (a button's off state) keeps its share.
                        cd *= Mathf.Clamp01(Mathf.Max(t.Base.r, Mathf.Max(t.Base.g, t.Base.b)));
                    }
                    if (t.R.Kind == Kind.Colour)
                    {
                        if (t.Base != t.SolvedFor) { t.Scale = Solve(hue, cd * perCd, pow); t.SolvedFor = t.Base; }
                        t.Set = mute ? new Color(0f, 0f, 0f, t.Base.a) : Scaled(hue, t.Scale);
                    }
                    else t.Set = mute ? new Color(0f, 0f, 0f, t.Base.a) : ForwardColour(cam, hue, k * cd, t.R.Gain, t.R.Coverage);
                    t.M.SetColor(t.Id, t.Set);
                }
                t.Applied = true;
                LastApplied++;
            }
            foreach (var f in _flameMats.Values)
                if (f.Ours) f.Ours.SetFloat(IdCd, Mute.Count > 0 && Mute.Contains(f.C.Name) ? 0f : f.C.Cd);
            if (StreetLightsKelvin)
            {
                var warm = KelvinGamma(StreetKelvin);
                float warmLum = LinLum(warm);
                foreach (var l in _lampLights)
                {
                    if (!l.L) continue;
                    l.Base = l.L.color;
                    float lum = LinLum(l.Base);
                    if (lum <= 1e-8f) continue;
                    float s = Mathf.Pow(lum / warmLum, 1f / 2.2f);   // the same light: the linear shader takes pow(colour, 2.2)
                    l.Set = new Color(warm.r * s, warm.g * s, warm.b * s, l.Base.a);
                    l.L.color = l.Set;
                    l.Applied = true;
                }
            }
        }

        private void After(ModCamera c)
        {
            Shader.SetGlobalFloat(IdEmitK, 0f);
            foreach (var t in _tracked)
            {
                if (!t.Applied) continue;
                t.Applied = false;
                if (!t.M) continue;
                // Put back what the game had, unless the game set a value of its own meanwhile.
                if (t.IsFloat) { if (t.M.GetFloat(t.Id) == t.SetF) t.M.SetFloat(t.Id, t.BaseF); }
                else if (t.M.GetColor(t.Id) == t.Set) t.M.SetColor(t.Id, t.Base);
            }
            foreach (var l in _lampLights)
            {
                if (!l.Applied) continue;
                l.Applied = false;
                if (l.L && l.L.color == l.Set) l.L.color = l.Base;
            }
        }

        private static Color Scaled(Color c, float s) => new Color(c.r * s, c.g * s, c.b * s, c.a);

        /// <summary>The scale s for which the compose's luminance of e x s (at scale 1) is target: in proportion above white
        /// (the multiplier ^ power), the encode's inverse of the chroma below it (bisection).</summary>
        public static float Solve(Color e, float target, float pow = 1f)
        {
            float m = Mathf.Max(e.r, Mathf.Max(e.g, e.b));
            if (m <= 1e-6f || target <= 0f) return 0f;
            float atWhite = LightingFeature.EmissionLum(Scaled(e, 1f / m), pow);   // max channel exactly 1
            if (target >= atWhite)   // EmissionLum(e s) = atWhite x (m s)^pow above white; a half float holds the result
                return Mathf.Min(Mathf.Pow(target / atWhite, 1f / Mathf.Max(0.05f, pow)), 30000f) / m;
            float lo = 0f, hi = 1f / m;
            for (int i = 0; i < 40; i++)
            {
                float mid = 0.5f * (lo + hi);
                if (LightingFeature.EmissionLum(Scaled(e, mid), pow) < target) lo = mid; else hi = mid;
            }
            return 0.5f * (lo + hi);
        }

        /// <summary>The strength k for which a white texel's luminance is target (Solve on grey 1).</summary>
        public static float SolveGrey(float target, float pow = 1f) => Solve(Color.white, target, pow);

        /// <summary>A forward colour: the base's chroma (the encode's inverse, as the compose reads a colour), at luminance x,
        /// each channel the frame's value for its light, divided by the shader's own factor (and the coverage for the cones).</summary>
        private Color ForwardColour(Camera cam, Color b, float x, float gain, bool coverage)
        {
            float m = Mathf.Max(b.r, Mathf.Max(b.g, b.b));
            if (m <= 1e-6f) return b;
            float Inv(float v) => -Mathf.Log(1f - Mathf.Pow(Mathf.Clamp(v / m, 0f, 0.98f), 2.2f));
            float r = Inv(b.r), g = Inv(b.g), bl = Inv(b.b);
            float l = 0.2126f * r + 0.7152f * g + 0.0722f * bl;
            if (l <= 1e-6f) return b;
            float k = x / l, inv = 1f / Mathf.Max(1e-3f, gain * (coverage ? Mathf.Max(0.02f, b.a) : 1f));
            return new Color(_bloom.EncodeFor(cam, r * k) * inv, _bloom.EncodeFor(cam, g * k) * inv, _bloom.EncodeFor(cam, bl * k) * inv, b.a);
        }

        // The console (F6), live only.
        private const string Usage = "emission: the classes and what's tracked. emission <on|off>: the classes on the physical model. " +
                                     "emission <class> <cd/m2>: a class's luminance.";

        private void Command(ConsoleCall call)
        {
            var a = call.Args;
            if (a.Count == 0)
            {
                var counts = new Dictionary<string, int>();
                foreach (var t in TrackedList()) { counts.TryGetValue(t.Class, out int n); counts[t.Class] = n + 1; }
                var parts = new List<string>();
                foreach (var kv in Classes) parts.Add($"{kv.Key} {(kv.Value.Scatter ? $"{kv.Value.Cd:G3} x beta" : kv.Value.Cd.ToString("G3"))} ({(counts.TryGetValue(kv.Key, out int k) ? k : 0)})");
                call.Reply($"Emission classes {(Enabled ? "on" : "off")} (physical model only; last camera {LastApplied} materials, {Flames} flames, " +
                           $"beta {LastBeta:G3}/m, scan {LastScanMs:0.#} ms; emergency materials {EmergencyOnBars} on light bars, {EmergencyAsDecor} as decorations), " +
                           $"cd/m2 (materials): {string.Join(", ", parts)}.");
                return;
            }
            if (a[0] == "on" || a[0] == "off") { Enabled = a[0] == "on"; call.Reply($"Emission classes {a[0]}."); return; }
            if (a.Count >= 2 && Classes.TryGetValue(a[0], out var cl) && call.TryFloat(1, out float v) && v >= 0f) { cl.Cd = v; call.Reply($"{a[0]} {v:G4}."); return; }
            call.Error(Usage);
        }

        public void Dispose()
        {
            After(null);
            RestoreFlames();
            RestoreLenses();
            foreach (var f in _flameMats.Values) if (f.Ours) UnityEngine.Object.Destroy(f.Ours);
            _flameMats.Clear();
            SceneManager.sceneLoaded -= _onLoaded;
            _before?.Dispose();
            _after?.Dispose();
        }
    }
}
