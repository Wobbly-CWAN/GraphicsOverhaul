// Graphics Overhaul: bloom (lighting step 1g, option B step 4; D61: bloom and the HDR look stay on).
// The game has no bloom (its gameplay profile has Bloom off and no code turns it on). Two forms, per camera, only where the
// linear path runs (there the encode keeps values over 1 above a knee, GoTail.cginc, so the frame carries light past white):
//   - on the physical model, the lens bloom (LensBloom.cs): no threshold, a share of all the light spread by a wide kernel,
//     read from the frame undone to light, so each emitter blooms by its real magnitude (bulbs, headlights, flames) and a lit
//     wall's halo sits far under the wall;
//   - otherwise (today's linear model) the game's own PPv2 Bloom through a mod volume, with a threshold at white: only
//     emission, the sun and highlights above the tail's knee bloom, lit diffuse surfaces (snow included) stay under it.
// Under the game's gamma lighting (1b) sunlit surfaces already pass white (up to 1.3) and would all bloom, so neither runs there.
// Mechanics first (D70): the numbers below are starting values, tuned once the meter and physical light values are in.
using System;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering.PostProcessing;

namespace GraphicsOverhaul
{
    public enum BloomQuality { Off, Low, High }

    internal sealed class BloomFeature : IDisposable
    {
        private static readonly int IdTail = Shader.PropertyToID("_GOTail");

        // ---- the bloom, in the frame's own values (the game's gamma colours, HDR) ----
        public float Intensity = 3f;      // PPv2's intensity: the bloom added is (2^(intensity / 10) - 1) x the blurred light
        public float Start = 1.0f;        // the frame value where bloom starts (the bottom of the soft knee): white
        public float Knee = 0.5f;         // PPv2's soft knee, 0 to 1
        public float Clamp = 4f;          // the frame value each pixel's contribution is capped at (forward emissives skip the tail)
        public float Diffusion = 7f;      // PPv2's spread, 1 to 10

        // ---- the air's glow (D70: haze and fog widen the glow around lights), on top of the lens's (Intensity, Diffusion) ----
        public float GlowDistance = 20f;  // a light this far away (m): the air between scatters 1 - exp(-3 x d / the fog end).
                                          // 50 m veiled a whole fairground purple in light rain (air share 0.26, emit-d); the lights
                                          // that glow are mostly the near ones. Per pixel by its own depth is the right model (later).
        public float HazeGlow = 0.5f;     // the share of that scattered light in the glow (fog droplets scatter forward, g ~0.85)
        public float HazeSpread = 2f;     // the air's glow is this many diffusion steps wider than the lens's (each step doubles)
        /// <summary>The bloom's intensity and diffusion now: the lens's plus the air's, from the sky's haze.</summary>
        public (float Intensity, float Diffusion, float Air, float FogEnd) Effective()
        {
            float end = 2000f - 1800f * _lighting.Haze;   // the game's fog fill inverted (DayNightCycle.cs:684)
            float f = 1f - Mathf.Exp(-3f * Mathf.Max(0f, GlowDistance) / end);
            float lens = Mathf.Pow(2f, Intensity / 10f) - 1f, air = Mathf.Max(0f, HazeGlow) * f;
            float intensity = 10f * Mathf.Log(1f + lens + air, 2f);
            float diffusion = Mathf.Clamp(Diffusion + HazeSpread * (lens + air > 0f ? air / (lens + air) : 0f), 1f, 10f);
            return (intensity, diffusion, air, end);
        }

        /// <summary>The air's scattering coefficient (1/m) on the physical model: clear air's (a 20 km visibility) plus what
        /// the game's fog adds over its clear weather. The game's clear weather has a 2 km fog end for its distance fade, which
        /// isn't the air's scattering: taken as is, every clear night would glow and show the lamps' cones like a hazy one.
        /// Its fogs (800 m, 200 m) come out near their own visibility (3 / end).</summary>
        public float AirBeta()
        {
            float end = 2000f - 1800f * _lighting.Haze;
            return ClearAirBeta + Mathf.Max(0f, 3f / Mathf.Max(50f, end) - 3f / 2000f);
        }
        public float ClearAirBeta = 3f / 20000f;

        /// <summary>The lens bloom's air share: the light the air scatters forward between a light GlowDistance away and the
        /// eye, at AirBeta (the PPv2 path keeps Effective's).</summary>
        public float LensAir() => Mathf.Max(0f, HazeGlow) * (1f - Mathf.Exp(-AirBeta() * Mathf.Max(0f, GlowDistance)));

        // ---- the tail above white (GoTail.cginc), in x (the light the encode maps) ----
        public float TailKnee = 3f;       // above the noon white card (x 2.75), so lit diffuse surfaces stay on 1b's curve
        public float TailStrength = 1f;   // a: the log tail's scale (0: no tail)
        public float LensTailStrength = 1000f;   // on the physical model: a log tail this wide is a straight line (within 11% to x
                                                 // 10,000), so the frame holds light in proportion and forward emitters that add or
                                                 // blend over it, and their vertex colours, keep their ratios when undone

        private readonly ManualLogSource _log;
        private readonly LightingFeature _lighting;
        private readonly ConfigEntry<BloomQuality> _quality;
        private readonly PostProcessProfile _profile;
        private readonly UnityEngine.Rendering.PostProcessing.Bloom _bloom;
        private readonly ModVolume _volume;
        private readonly ModCameraHook _before, _after;
        private string _applied;
        private readonly System.Collections.Generic.Dictionary<Camera, int> _ranAt = new System.Collections.Generic.Dictionary<Camera, int>();
        /// <summary>The lens bloom (the physical model's); null without its shader.</summary>
        public readonly LensBloom Lens;
        /// <summary>Whether the lens bloom ran on this camera in the last two frames (for checks outside the hooks).</summary>
        public bool LensRan(Camera cam) => cam && _lensAt.TryGetValue(cam, out int f) && Time.frameCount - f <= 2;
        private readonly System.Collections.Generic.Dictionary<Camera, int> _lensAt = new System.Collections.Generic.Dictionary<Camera, int>();

        public BloomFeature(BaseUnityPlugin mod, ManualLogSource log, SkyFeature sky, LightingFeature lighting, ConfigEntry<BloomQuality> quality)
        {
            _log = log;
            _lighting = lighting;
            _quality = quality;
            Lens = new LensBloom(log, sky);
            _profile = ScriptableObject.CreateInstance<PostProcessProfile>();
            _profile.hideFlags = HideFlags.HideAndDontSave;
            _bloom = _profile.AddSettings<UnityEngine.Rendering.PostProcessing.Bloom>();
            Apply();
            // One profile for every camera, always returned (a null isn't retried); its values are rewritten when they change.
            _volume = ModPostFx.AddVolume(mod, "bloom", 500f, c => _profile);
            _before = ModCameras.OnBeforeRender(mod, "bloom", Before);   // after the lighting (-10): it reads the linear decision
            _after = ModCameras.OnAfterRender(mod, "bloom", After);
            ModConsole.Add(mod, "bloom", Usage, Command);
        }

        /// <summary>Whether the bloom runs on this camera this frame (the linear path runs and the setting isn't Off). Inside the
        /// camera's hooks only: the lighting decides per frame.</summary>
        public bool On(Camera cam) => cam && _quality.Value != BloomQuality.Off && _lighting.LinearOn(cam);

        /// <summary>Whether the bloom ran on this camera in the last two frames (for checks outside the hooks).</summary>
        public bool Ran(Camera cam) => cam && _ranAt.TryGetValue(cam, out int f) && Time.frameCount - f <= 2;

        /// <summary>The threshold PPv2 is given: it makes it linear (GammaToLinearSpace) and compares that with the frame's values,
        /// which are gamma colours, and its soft knee starts at threshold x (1 - knee). So for bloom to start at Start:</summary>
        public float ThresholdParam => Mathf.LinearToGammaSpace(Start / Mathf.Max(1e-3f, 1f - Knee));

        /// <summary>The clamp PPv2 is given (it makes it linear too, then caps the frame's values at it).</summary>
        public float ClampParam => Mathf.LinearToGammaSpace(Clamp);

        /// <summary>_GOTail: the knee, the curve and its slope there, the strength.</summary>
        public Vector4 Tail(bool lens = false)
        {
            float k = Mathf.Max(0.01f, TailKnee), e = Mathf.Exp(-k), m = 1f - e;
            float y = Mathf.Pow(m, 1f / 2.2f), slope = 1f / 2.2f * Mathf.Pow(m, 1f / 2.2f - 1f) * e;
            return new Vector4(k, y, slope, Mathf.Max(0f, lens ? LensTailStrength : TailStrength));
        }

        /// <summary>The encode with the tail (the shader's, for checks): x to the frame's value.</summary>
        public float Encode(float x, bool tail, bool lens = false)
        {
            x = Mathf.Max(0f, x);
            var t = Tail(lens);
            float curve = Mathf.Pow(1f - Mathf.Exp(-x), 1f / 2.2f);
            if (!tail || t.w <= 0f || x <= t.x) return curve;
            return t.y + t.w * Mathf.Log(1f + t.z * (x - t.x) / t.w);
        }

        /// <summary>The frame's value for light x on this camera now, with the tail it runs (Emission.cs's forward emitters: the
        /// value their colour must reach so the frame, undone, holds x). Inside the camera's hooks only.</summary>
        public float EncodeFor(Camera cam, float x)
        {
            bool on = On(cam), lens = on && LensEnabled && _lighting.PhysicalNow && Lens.Ready;
            return Encode(x, on, lens);
        }

        /// <summary>The self-test's: off, the physical model keeps today's PPv2 bloom (the look before the lens bloom).</summary>
        public bool LensEnabled = true;

        private void Apply()
        {
            var eff = Effective();
            string key = $"{eff.Intensity:0.00}|{Start}|{Knee}|{Clamp}|{eff.Diffusion:0.00}|{_quality.Value}";
            if (key == _applied) return;
            _applied = key;
            _bloom.enabled.Override(true);
            _bloom.intensity.Override(eff.Intensity);
            _bloom.threshold.Override(ThresholdParam);
            _bloom.softKnee.Override(Mathf.Clamp01(Knee));
            _bloom.clamp.Override(ClampParam);
            _bloom.diffusion.Override(eff.Diffusion);
            _bloom.fastMode.Override(_quality.Value == BloomQuality.Low);
        }

        private void Before(ModCamera c)
        {
            var cam = c.Camera;
            if (!cam) return;
            bool on = On(cam);
            // The physical model's own: the lens bloom, in place of PPv2's threshold (the tail stays: it carries the light).
            bool lens = on && LensEnabled && _lighting.PhysicalNow && Lens.Ready;
            if (on)
            {
                if (!lens) Apply();
                if (_ranAt.Count > 16)   // cameras that went away
                {
                    foreach (var k in new System.Collections.Generic.List<Camera>(_ranAt.Keys)) if (!k) _ranAt.Remove(k);
                    foreach (var k in new System.Collections.Generic.List<Camera>(_lensAt.Keys)) if (!k) _lensAt.Remove(k);
                }
                _ranAt[cam] = Time.frameCount;
            }
            if (lens)
            {
                Lens.Want(cam, _lighting.Kx, LensAir(), _quality.Value == BloomQuality.Low);
                _lensAt[cam] = Time.frameCount;
            }
            _volume?.SetWeight(c, on && !lens ? 1f : 0f);
            Shader.SetGlobalVector(IdTail, on ? Tail(lens) : Vector4.zero);
        }

        private void After(ModCamera c) => Shader.SetGlobalVector(IdTail, Vector4.zero);   // the capture and other cameras: no tail

        // The console (F6), live only: nothing is saved.
        private const string Usage =
            "bloom: show the bloom. bloom <intensity|start|knee|clamp|diffusion> <value>: today's model's PPv2 bloom (start and clamp in the frame's " +
            "values, white 1). bloom tail <knee> <strength>: where the encode's tail above white starts (in light, x) and its scale (0: none). " +
            "bloom lens <scatter|lensmin|lensmax|airmin|airmax|cap> <value>: the physical model's lens bloom (the lens's share, its angles in degrees, the air's, the per-pixel ceiling in cd/m2).";

        private void Command(ConsoleCall call)
        {
            var a = call.Args;
            if (a.Count == 0)
            {
                var cam = ModCameras.All.Count > 0 ? ModCameras.All[0].Camera : null;
                var last = Lens.LastOf(cam);
                string levels = last.Weights == null ? "" : string.Join(" ", System.Linq.Enumerable.Range(1, last.Levels).Select(i => last.Weights[i].ToString("0.####")));
                call.Reply($"Lens bloom (physical model){(cam && LensRan(cam) ? ", running on player 1's view" : "")}: scatter {Lens.LensScatter:0.###} over {Lens.LensMinDeg:0.##} to {Lens.LensMaxDeg:0.#} deg, " +
                           $"air {LensAir():0.###} (beta {AirBeta():G3}/m) over {Lens.AirMinDeg:0.##} to {Lens.AirMaxDeg:0.#} deg, cap {Lens.CapCd:G3} cd/m2 (x {last.Cap:G4}); levels {levels}. " +
                           $"Bloom {_quality.Value}{(cam && Ran(cam) ? ", running on player 1's view" : _lighting.Linear ? "" : " (it runs with linear lighting only)")}: " +
                           $"intensity {Intensity:0.##}, start {Start:0.##}, knee {Knee:0.##}, clamp {Clamp:0.##}, diffusion {Diffusion:0.#}; " +
                           $"with the air's glow (fog end {Effective().FogEnd:0} m, glow {HazeGlow:0.##} at {GlowDistance:0} m, spread {HazeSpread:0.#}): " +
                           $"intensity {Effective().Intensity:0.##}, diffusion {Effective().Diffusion:0.##}; " +
                           $"tail from x {TailKnee:0.##} (frame {Encode(TailKnee, false):0.###}), strength {TailStrength:0.##}.");
                return;
            }
            string what = a[0].ToLowerInvariant();
            if (what == "lens")
            {
                if (a.Count < 3 || !call.TryFloat(2, out float lv) || lv < 0f) { call.Error("bloom lens <scatter|lensmin|lensmax|airmin|airmax|cap> <value>"); return; }
                switch (a[1].ToLowerInvariant())
                {
                    case "scatter": if (lv > 0.5f) { call.Error("bloom lens scatter <0 to 0.5>"); return; } Lens.LensScatter = lv; break;
                    case "lensmin": Lens.LensMinDeg = Mathf.Max(0.01f, lv); break;
                    case "lensmax": Lens.LensMaxDeg = Mathf.Max(0.02f, lv); break;
                    case "airmin": Lens.AirMinDeg = Mathf.Max(0.01f, lv); break;
                    case "airmax": Lens.AirMaxDeg = Mathf.Max(0.02f, lv); break;
                    case "cap": Lens.CapCd = Mathf.Max(1f, lv); break;
                    default: call.Error("bloom lens <scatter|lensmin|lensmax|airmin|airmax|cap> <value>"); return;
                }
                call.Reply($"Lens bloom {a[1]} {lv:G4}.");
                return;
            }
            if (what == "tail")
            {
                if (a.Count < 3 || !call.TryFloat(1, out float k) || !call.TryFloat(2, out float s) || k < 0.5f || k > 20f || s < 0f || s > 10f)
                { call.Error("bloom tail <knee 0.5 to 20> <strength 0 to 10>"); return; }
                TailKnee = k; TailStrength = s;
                call.Reply($"Tail from x {k:0.##} (frame {Encode(k, false):0.###}), strength {s:0.##}.");
                return;
            }
            if (a.Count < 2 || !call.TryFloat(1, out float v)) { call.Error(Usage); return; }
            switch (what)
            {
                case "intensity": if (v < 0f || v > 50f) { call.Error("bloom intensity <0 to 50>"); return; } Intensity = v; break;
                case "start": if (v < 0.5f || v > 8f) { call.Error("bloom start <0.5 to 8>"); return; } Start = v; break;
                case "knee": if (v < 0f || v > 0.95f) { call.Error("bloom knee <0 to 0.95>"); return; } Knee = v; break;
                case "clamp": if (v < 1f || v > 1000f) { call.Error("bloom clamp <1 to 1000>"); return; } Clamp = v; break;
                case "diffusion": if (v < 1f || v > 10f) { call.Error("bloom diffusion <1 to 10>"); return; } Diffusion = v; break;
                default: call.Error(Usage); return;
            }
            call.Reply($"Bloom {what} {v:0.##}.");
        }

        public void Update() => Lens.Update();

        public void Dispose()
        {
            Lens.Dispose();
            _before?.Dispose();
            _after?.Dispose();
            _volume?.Dispose();
            Shader.SetGlobalVector(IdTail, Vector4.zero);
            if (_profile) UnityEngine.Object.Destroy(_profile);
        }
    }
}
