// A first quick look for the contact sheets, shot right after each vanilla view: bloom, LDR grading, a little more AO, Trilight
// derived from the game's own ambient, and a sun tint by time of day. Code only, all of it within v0.1's scope. A first guess for
// the owner to react to, not the tuned look.
using System;
using System.Collections;
using System.Collections.Generic;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private ModVolume _lookVol;
        private readonly List<PostProcessProfile> _lookProfiles = new List<PostProcessProfile>();
        private bool _lookHooked, _lookOn, _lookSaved;
        private AmbientMode _lkMode;
        private Color _lkSky, _lkEq, _lkGround, _lkSun;

        private PostProcessProfile LookProfile(ModCamera c)
        {
            var p = ScriptableObject.CreateInstance<PostProcessProfile>();
            bool hdr = _hdrForced || (c.Camera && c.Camera.allowHDR);   // the rig forces HDR after the camera is added
            var bl = p.AddSettings<Bloom>();
            bl.enabled.Override(true);
            // LDR clips at 1, so its threshold has to sit below 1; HDR can keep sunlit white out of it.
            bl.intensity.Override(hdr ? 1.2f : 0.8f); bl.threshold.Override(hdr ? 1.1f : 0.85f); bl.softKnee.Override(0.5f);
            var cg = p.AddSettings<ColorGrading>();
            cg.enabled.Override(true);
            cg.gradingMode.Override(GradingMode.LowDefinitionRange);
            cg.saturation.Override(10f); cg.contrast.Override(8f); cg.temperature.Override(3f);
            cg.lift.Override(new Vector4(0.98f, 0.99f, 1.04f, 0f));   // cool shadows
            cg.gain.Override(new Vector4(1.02f, 1f, 0.98f, 0f));      // warm highlights
            var ao = p.AddSettings<AmbientOcclusion>();
            ao.enabled.Override(true); ao.intensity.Override(0.8f);
            _lookProfiles.Add(p);
            return p;
        }

        private void EnsureLookHooks()
        {
            if (_lookHooked) return;
            _lookHooked = true;
            _undo.Add(ModCameras.OnBeforeRender(this, "rig look", c =>
            {
                if (!_lookOn || c.InAmbientTrigger) return;   // inside, the game's own per-area ambient stays (Rules: derive, don't replace)
                _lookSaved = true;
                _lkMode = RenderSettings.ambientMode; _lkSky = RenderSettings.ambientSkyColor; _lkEq = RenderSettings.ambientEquatorColor; _lkGround = RenderSettings.ambientGroundColor;
                var a = RenderSettings.ambientSkyColor;   // the game's flat ambient for this camera, just written
                RenderSettings.ambientMode = AmbientMode.Trilight;
                RenderSettings.ambientSkyColor = Mul(a, new Color(1.08f, 1.1f, 1.18f));
                RenderSettings.ambientEquatorColor = Mul(a, new Color(0.9f, 0.88f, 0.86f));
                RenderSettings.ambientGroundColor = Mul(a, new Color(0.55f, 0.48f, 0.4f));   // warm bounce from below, darker
                var sun = ModTime.Sun;
                if (sun) { _lkSun = sun.color; sun.color = Mul(sun.color, SunTint(ModTime.TimeOfDay)); }
            }));
            _undo.Add(ModCameras.OnAfterRender(this, "rig look", c =>
            {
                if (!_lookSaved) return;
                _lookSaved = false;
                RenderSettings.ambientMode = _lkMode; RenderSettings.ambientSkyColor = _lkSky; RenderSettings.ambientEquatorColor = _lkEq; RenderSettings.ambientGroundColor = _lkGround;
                var sun = ModTime.Sun;
                if (sun) sun.color = _lkSun;
            }));
        }

        private static Color Mul(Color a, Color b) => new Color(a.r * b.r, a.g * b.g, a.b * b.b, a.a);

        /// <summary>Warm and orange near sunrise and sunset, near white at noon (day runs 0 to 180).</summary>
        private static Color SunTint(float t)
        {
            if (t < 0f || t > 180f) return Color.white;
            float low = 1f - Mathf.Sin(t * Mathf.Deg2Rad);   // 1 at the horizon, 0 at noon
            return Color.Lerp(new Color(1.08f, 1.03f, 0.95f), new Color(1.15f, 0.78f, 0.52f), low * low);
        }

        private IEnumerator LookOn()
        {
            EnsureLookHooks();
            if (_lookVol == null)
            {
                _lookVol = ModPostFx.AddVolume(this, "rig look", 500f, LookProfile);
                _undo.Add(_lookVol);
                _restore.Add(() => { foreach (var p in _lookProfiles) if (p) UnityEngine.Object.Destroy(p); _lookProfiles.Clear(); });
            }
            _lookVol.Weight = 1f;
            _lookOn = true;
            yield return Frames(5);
            yield return Wait(0.3f);
        }

        private void LookOff()
        {
            _lookOn = false;
            if (_lookVol != null) _lookVol.Weight = 0f;
        }
    }
}
