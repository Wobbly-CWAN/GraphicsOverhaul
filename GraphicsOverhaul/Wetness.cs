using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaul
{
    /// <summary>The wet reflections' setting: the lit world (lamps, headlights, lit windows) reflected in standing water and
    /// smooth wet surfaces, traced on screen. Off: the sky's reflection only (the wet look stays). Low and Medium trace at half
    /// size, High and Ultra at full size; each further and finer.</summary>
    public enum WetReflectionQuality { Off, Low, Medium, High, Ultra }

    /// <summary>
    /// Ground wetness in rain (Shaders/Wet.shader; the owner: "what really sells it is the ground wetness and ground hitting
    /// effect", then "try to make the wetness look like actual pbr wet with displacement and everything"). Per camera, a level
    /// that rises while it rains where the camera is (WetSeconds to soak at full rain, slower in light rain) and dries after
    /// (DrySeconds). At BeforeReflections, before the AO compose, the G-buffer's surfaces get wet after Lagarde's model: porous
    /// ones darken and gain only a little smoothness, standing water (flat open ground, filling a micro-height field from its
    /// low parts) is a near mirror with water's F0 and rain rings, walls get drips; the ambient already in RT3 follows. At
    /// AfterLighting, before the linear encode, the lit frame is traced for reflections in the smooth wet parts (the setting
    /// WetReflectionQuality), replacing that share of the probes' reflection. Where rain reaches comes from the
    /// precipitation's height map round the camera. Needs the lighting to own the ambient and HDR (as the AO does); snow
    /// doesn't wet.
    /// The shading takes its inputs as plain values per camera (the level, the standing water's fill, the rain now), so a
    /// weather model of rain rates and a persistent water map can drive it later; today the fill follows the level.
    /// </summary>
    internal sealed class WetnessFeature : IDisposable
    {
        private readonly ManualLogSource _log;
        private readonly SkyFeature _sky;
        private readonly LightingFeature _lighting;
        private readonly WeatherFeature _weather;
        private readonly PrecipFeature _precip;
        private readonly AmbientOcclusionFeature _ao;
        private readonly ConfigEntry<bool> _on;
        private readonly ConfigEntry<WetReflectionQuality> _reflQuality;
        private readonly IDisposable _before;
        private Material _mat;
        private bool _failed;
        private readonly Func<Camera, bool> _keep;

        // Seconds to soak at full rain (light rain, 0.35 of it, takes about three times as long) and to dry from soaked.
        public float WetSeconds = 45f, DrySeconds = 240f;
        // Damp (Lagarde's porous model; the owner, on a soaked untextured hill: "this shiny hill looks unrealistic"): a porous
        // surface's albedo factor soaked (linear) and its wet smoothness, which stays low (rock, ground and grass darken with
        // a faint sheen); a sealed surface (smooth to begin with) goes to WetSmoothSealed. Every game material reads porous
        // (smoothness about 0), so the shine comes from standing water.
        public float PorousFactor = 0.4f, WetSmoothPorous = 0.3f, WetSmoothSealed = 0.8f;
        // Standing water, on flat open ground only: its smoothness, the albedo's factor under it, the level its fill starts at
        // (the fill reaches 1 when soaked), the depressions' noise scale (1/m), the share of flat ground it covers at full fill
        // and the share heavy rain adds (a running film, gone when the rain stops).
        public float WaterSmooth = 0.97f, WaterFactor = 0.8f, PuddleStart = 0.5f, PuddleScale = 0.35f, PuddleCover = 0.45f, FilmCover = 0.4f;
        // The micro-height field's slope per octave (RMS; six octaves from 1 m to 4 mm make about 3.5 degrees in all:
        // millimetre paving bumps, enough to break a sheen up, never swells), the depressions standing water gathers in (m
        // deep), the rain rings' strength (their steepest slope), the drips' strength (0 to 1).
        public float BumpSlope = 0.025f, DepressionDepth = 0.02f, RippleStrength = 0.12f, DripStrength = 0.6f;
        // Specular anti-aliasing (Kaplanyan's) on the G-buffer's own normal: the screen variance and the cap on the
        // roughness squared it adds (HDRP's defaults are 0.1 and 0.2).
        public float SaaVariance = 0.15f, SaaCap = 0.18f;
        // The reflections by WetReflectionQuality (Off, Low, Medium, High, Ultra): the Hi-Z trace's most iterations (about 12
        // on average, 40 at most on a street at 1440 rows), its scale (2: half size) and the longest ray (m). They start at
        // smoothness SsrFrom and are full at SsrFull (standing water, wet asphalt and paint; damp porous ones, 0.4 at most,
        // keep the probes'); a hit counts when the ray is behind the depth by less than SsrThickness of it plus 0.15 m.
        // The temporal resolve: this frame's share, the history's clip (sd of this frame's 3x3), and the camera's move in a
        // frame (m, degrees) past which the history starts afresh.
        public int[] SsrIter = { 0, 48, 64, 64, 96 };
        public int[] SsrScale = { 2, 2, 2, 1, 1 };
        public float[] SsrReach = { 0f, 40f, 60f, 80f, 120f };
        public float SsrFrom = 0.45f, SsrFull = 0.75f, SsrThickness = 0.03f;
        public float SsrShare = 0.15f, SsrClip = 1.25f, SsrJump = 2f, SsrTurn = 20f;
        /// <summary>The self-test's: the old path (passes 7 to 9: a jittered march and a streak of sparse taps), for the comparison;
        /// its steps, streak taps a side per pass (two passes) and longest streak (trace pixels) by quality.</summary>
        public bool SsrOld = false;
        public int[] SsrSteps = { 0, 12, 20, 24, 40 };
        public int[] SsrTaps = { 0, 3, 4, 5, 6 };
        public float[] SsrBlur = { 0f, 24f, 48f, 96f, 128f };
        /// <summary>The self-test's: take the probes' reflection out where a ray hits (else the hit adds on top).</summary>
        public bool SsrReplace = true;
        /// <summary>1: row 0 of the camera's targets is the top of the view; -1 the bottom (the self-test's wx-wet checks it).</summary>
        public float Row0Up = -1f;
        /// <summary>The self-test's: the level, the standing water's fill, the rain now and the cover forced (or -1); the debug
        /// mask (frac of the world x and y, no writes).</summary>
        public float ForceLevel = -1f, ForceFill = -1f, ForceRain = -1f, ForceCover = -1f;
        public bool Debug = false;

        /// <summary>The fresh snow, which owns the pixels it covers (set by the plugin; null without it).</summary>
        public SnowFeature Snow;
        /// <summary>The ground's memory (Accumulation.cs; the plugin sets it): when it's ready and nothing is forced, the shader
        /// takes the wetness, the standing water and the porosity per texel from it instead of the camera's level.</summary>
        public AccumulationFeature Acc;
        private bool _accOn;

        private sealed class View
        {
            public CommandBuffer Cb, Ssr;
            public RenderTexture Mask, MaskB, Trace, Blur;
            public WetSsr Refl;
            public float Level, LastTime = -1f;
            public bool Running, SsrRunning, UsedOld;
        }
        private readonly Dictionary<Camera, View> _views = new Dictionary<Camera, View>();

        private static readonly int IdMask = Shader.PropertyToID("_GOWetMask"), IdMaskB = Shader.PropertyToID("_GOWetMaskB"), IdDepth = Shader.PropertyToID("_GOWetDepth"),
            IdHeight = Shader.PropertyToID("_GOWetHeight"), IdMap = Shader.PropertyToID("_GOWetMap"), IdMapTexel = Shader.PropertyToID("_GOWetMapTexel"), IdCam = Shader.PropertyToID("_GOWetCam"),
            IdRight = Shader.PropertyToID("_GOWetRight"), IdUp = Shader.PropertyToID("_GOWetUp"), IdFwd = Shader.PropertyToID("_GOWetFwd"),
            IdClip = Shader.PropertyToID("_GOWetClip"), IdLevel = Shader.PropertyToID("_GOWetLevel"), IdPuddle = Shader.PropertyToID("_GOWetPuddle"), IdAcc = Shader.PropertyToID("_GOWetAcc"),
            IdLook = Shader.PropertyToID("_GOWetLook"), IdRain = Shader.PropertyToID("_GOWetRain"), IdDebug = Shader.PropertyToID("_GOWetDebug"),
            IdShape = Shader.PropertyToID("_GOWetShape"), IdSnowMask = Shader.PropertyToID("_GOWetSnowMask"), IdStreakStep = Shader.PropertyToID("_GOWetStreakStep"),
            IdRow0 = Shader.PropertyToID("_GOWetRow0Up"),
            IdSsr = Shader.PropertyToID("_GOWetSsr"), IdSsr2 = Shader.PropertyToID("_GOWetSsr2"), IdTrace = Shader.PropertyToID("_GOWetTrace"),
            IdColor = Shader.PropertyToID("_GOWetColor"), IdTraceTex = Shader.PropertyToID("_GOWetTraceTex"), IdBlurTex = Shader.PropertyToID("_GOWetBlurTex"),
            IdG0 = Shader.PropertyToID("_GOGBuf0"), IdG1 = Shader.PropertyToID("_GOGBuf1"), IdG2 = Shader.PropertyToID("_GOGBuf2");
        private static readonly int[] IdSH =
        {
            Shader.PropertyToID("_GOSHAr"), Shader.PropertyToID("_GOSHAg"), Shader.PropertyToID("_GOSHAb"),
            Shader.PropertyToID("_GOSHBr"), Shader.PropertyToID("_GOSHBg"), Shader.PropertyToID("_GOSHBb"), Shader.PropertyToID("_GOSHC"),
        };

        public WetnessFeature(BaseUnityPlugin mod, ManualLogSource log, SkyFeature sky, LightingFeature lighting, WeatherFeature weather,
                              PrecipFeature precip, AmbientOcclusionFeature ao, ConfigEntry<bool> on, ConfigEntry<WetReflectionQuality> reflQuality)
        {
            _log = log;
            _sky = sky;
            _lighting = lighting;
            _weather = weather;
            _precip = precip;
            _ao = ao;
            _on = on;
            _reflQuality = reflQuality;
            // After the lighting's hook (-10, which sets the SH the G-buffer pass sees and whether the camera is linear), before
            // the AO's (-5), and after the snow's (-7, added later but run in order): it binds the snow's mask, which the snow
            // may recreate on a resize while it records, so the snow has to have recorded this frame first.
            _before = ModCameras.OnBeforeRender(mod, "wetness", Before, -6);
            _keep = c => _on.Value && (LevelOf(c) > 0.001f || ForceLevel > 0f);   // the map stays current while it dries (the ground's memory keeps its own); turned off, it draws nothing (Before)
            _precip?.KeepMaps.Add(_keep);
        }

        /// <summary>The camera's wetness now (0 to 1), or 0.</summary>
        public float LevelOf(Camera c) => c && _views.TryGetValue(c, out var v) ? v.Level : 0f;

        /// <summary>Whether the pass ran on this camera's last frame (the self-test's).</summary>
        public bool RunningOn(Camera c) => c && _views.TryGetValue(c, out var v) && v.Running;

        /// <summary>Whether the reflections ran on this camera's last frame (the self-test's).</summary>
        public bool ReflectingOn(Camera c) => c && _views.TryGetValue(c, out var v) && v.Running && v.SsrRunning;

        /// <summary>The camera's reflection at the trace's size: rgb the colour met x the confidence, a the confidence (-1 or 0 where
        /// nothing was traced), from the path that ran (the self-test's).</summary>
        public RenderTexture ReflectionOf(Camera c) => c && _views.TryGetValue(c, out var v) ? (v.UsedOld ? v.Trace : v.Refl?.Reflection) : null;

        /// <summary>Whether the reflections' history was used on the camera's last frame (the self-test's).</summary>
        public bool ReflectionHistoryOn(Camera c) => c && _views.TryGetValue(c, out var v) && !v.UsedOld && v.Refl != null && v.Refl.HistoryUsed;

        /// <summary>The camera's mask A (the self-test's).</summary>
        public RenderTexture MaskOf(Camera c) => c && _views.TryGetValue(c, out var v) ? v.Mask : null;

        /// <summary>How hard it rains where the camera is, 0 to 1 (light rain 0.35); indoors too (it rains outside).</summary>
        // How hard it rains in view (the shader keeps the wet to where rain lies): on the snow by the jungle it still rains there.
        private float RainAt(Vector3 p) => State == null || !State.Live ? 0f : RainNear != null ? (RainNear(p) ? State.Amount : 0f) : State.RainAt(p);

        /// <summary>Whether rain lies anywhere in view of a point (the occlusion field's weather volumes; the plugin sets it). The
        /// shader keeps the wet to where rain lies, per texel.</summary>
        public Func<Vector3, bool> RainNear;

        /// <summary>The weather here (WeatherState.cs); the plugin sets it.</summary>
        public WeatherState State { get; set; }

        private void Before(ModCamera c)
        {
            var cam = c.Camera;
            if (!cam) return;
            if (!_views.TryGetValue(cam, out var v)) _views[cam] = v = new View();
            float now = Time.time;
            float dt = v.LastTime < 0f ? 0f : Mathf.Clamp(now - v.LastTime, 0f, 0.5f);
            v.LastTime = now;
            float rain = RainAt(cam.transform.position);
            v.Level = rain > 0.02f ? Mathf.MoveTowards(v.Level, 1f, dt * rain / WetSeconds) : Mathf.MoveTowards(v.Level, 0f, dt / DrySeconds);
            float level = ForceLevel >= 0f ? ForceLevel : v.Level;
            float rainNow = ForceRain >= 0f ? Mathf.Clamp01(ForceRain) : rain;
            // Today's stand-in for a water map: the standing water fills as the level passes PuddleStart.
            float fill = ForceFill >= 0f ? Mathf.Clamp01(ForceFill) : Mathf.Clamp01((level - PuddleStart) / Mathf.Max(1e-3f, 1f - PuddleStart));
            // The ground's memory, unless the self-test forces a level: wet where it says, for as long as it says.
            bool acc = _accOn = Acc != null && Acc.Ready && ForceLevel < 0f && ForceFill < 0f && (RainNear == null || RainNear(cam.transform.position));
            if (acc) level = Mathf.Max(level, Acc.WetLevel);

            bool want = !_failed && _on.Value && _sky.WetShader && _sky.LightOwned && RenderSettings.ambientMode == AmbientMode.Custom && cam.allowHDR && (level > 0.001f || Debug);
            if (!want)
            {
                if (v.Running) { v.Cb?.Clear(); v.Ssr?.Clear(); v.Running = false; v.SsrRunning = false; }
                return;
            }
            try
            {
                Record(cam, v, level, fill, rainNow);
                RecordSsr(cam, v);
                v.Running = true;
            }
            catch (Exception e)
            {
                _failed = true;
                _log.LogWarning($"Wetness: {e.Message}; off");
                foreach (var x in _views.Values) { x.Cb?.Clear(); x.Ssr?.Clear(); }
            }
        }

        private static RenderTexture Rt(int w, int h, RenderTextureFormat f, string name)
        {
            var rt = new RenderTexture(w, h, 0, f, RenderTextureReadWrite.Linear)
            {
                name = name, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave,
            };
            rt.Create();
            return rt;
        }

        private static void Drop(ref RenderTexture rt)
        {
            if (rt) { rt.Release(); UnityEngine.Object.Destroy(rt); }
            rt = null;
        }

        /// <summary>The camera's place and axes, for rebuilding world positions from the depth (both buffers set them: another
        /// camera may render between).</summary>
        private void SetView(CommandBuffer cb, Camera cam, int w, int h)
        {
            var tr = cam.transform;
            var P = cam.projectionMatrix;
            var pos = tr.position;
            cb.SetGlobalTexture(IdDepth, BuiltinRenderTextureType.ResolvedDepth);
            cb.SetGlobalTexture(IdG0, BuiltinRenderTextureType.GBuffer0);
            cb.SetGlobalTexture(IdG1, BuiltinRenderTextureType.GBuffer1);
            cb.SetGlobalTexture(IdG2, BuiltinRenderTextureType.GBuffer2);
            cb.SetGlobalVector(IdCam, new Vector4(pos.x, pos.y, pos.z, SystemInfo.usesReversedZBuffer ? 1f : 0f));
            var r = tr.right; var u = tr.up; var f = tr.forward;
            cb.SetGlobalVector(IdRight, new Vector4(r.x, r.y, r.z, 1f / P.m00));
            cb.SetGlobalVector(IdUp, new Vector4(u.x, u.y, u.z, 1f / P.m11));
            // w: a forced level (the self-test's) wets wherever the sky reaches, rain or snow, so 1.2's snowy village can test
            // the surface; unforced, only where rain lies.
            cb.SetGlobalVector(IdFwd, new Vector4(f.x, f.y, f.z, ForceLevel > 0f ? 1f : 0f));
            cb.SetGlobalVector(IdClip, new Vector4(cam.nearClipPlane, cam.farClipPlane, w, h));
            cb.SetGlobalFloat(IdRow0, Row0Up);
        }

        private void Record(Camera cam, View v, float level, float fill, float rain)
        {
            if (!_mat) _mat = new Material(_sky.WetShader) { hideFlags = HideFlags.HideAndDontSave, name = "GraphicsOverhaul wetness" };
            int w = cam.pixelWidth, h = cam.pixelHeight;
            if (!v.Mask || v.Mask.width != w || v.Mask.height != h)
            {
                Drop(ref v.Mask);
                Drop(ref v.MaskB);
                v.Mask = Rt(w, h, RenderTextureFormat.ARGB32, "GraphicsOverhaul wetness mask");
                v.MaskB = Rt(w, h, RenderTextureFormat.ARGBHalf, "GraphicsOverhaul wetness mask B");
            }
            if (v.Cb == null)
            {
                v.Cb = new CommandBuffer { name = "GraphicsOverhaul wetness" };
                PassOrder.Place(cam, CameraEvent.BeforeReflections, v.Cb, PassOrder.Rank.Wetness);
            }
            // The snow owns the pixels it covers: once it runs on this camera, this buffer goes after its, to read its mask
            // and leave those pixels alone (one pass owns a pixel's normal).
            bool snow = Snow != null && Snow.RunningOn(cam) && Snow.MaskOf(cam);
            var cb = v.Cb;
            cb.Clear();

            SetView(cb, cam, w, h);
            cb.SetGlobalTexture(IdSnowMask, snow ? (Texture)Snow.MaskOf(cam) : Texture2D.blackTexture);
            // where the sky reaches: the occlusion feature binds this camera's map for Occlusion.cginc
            float cover = ForceCover >= 0f ? ForceCover : PuddleCover;
            float film = ForceCover >= 0f ? 0f : FilmCover;
            cb.SetGlobalVector(IdLevel, new Vector4(level, PorousFactor, WetSmoothSealed, WaterSmooth));
            cb.SetGlobalVector(IdPuddle, new Vector4(fill, PuddleScale, cover, film));
            cb.SetGlobalVector(IdAcc, new Vector4(_accOn ? 1f : 0f, 0f, 0f, 0f));
            cb.SetGlobalVector(IdLook, new Vector4(WetSmoothPorous, BumpSlope, WaterFactor, Mathf.LinearToGammaSpace(0.02f)));
            cb.SetGlobalVector(IdShape, new Vector4(DepressionDepth, SaaVariance, SaaCap, snow ? 1f : 0f));
            cb.SetGlobalVector(IdRain, new Vector4(rain, Time.time % 960f, RippleStrength, DripStrength));   // 960 s: the rings' 0.8 s period divides it
            cb.SetGlobalFloat(IdDebug, Debug ? 1f : 0f);
            // The SH the G-buffer pass saw (the lighting's, set by its hook before this one), packed as the AO packs it.
            var sh = RenderSettings.ambientProbe;
            for (int c = 0; c < 3; c++)
            {
                cb.SetGlobalVector(IdSH[c], new Vector4(sh[c, 3], sh[c, 1], sh[c, 2], sh[c, 0] - sh[c, 6]));
                cb.SetGlobalVector(IdSH[3 + c], new Vector4(sh[c, 4], sh[c, 5], sh[c, 6] * 3f, sh[c, 7]));
            }
            cb.SetGlobalVector(IdSH[6], new Vector4(sh[0, 8], sh[1, 8], sh[2, 8], 1f));

            cb.SetRenderTarget(v.Mask);
            cb.DrawProcedural(Matrix4x4.identity, _mat, 0, MeshTopology.Triangles, 3);
            if (!Debug)
            {
                cb.SetRenderTarget(v.MaskB);
                cb.DrawProcedural(Matrix4x4.identity, _mat, 1, MeshTopology.Triangles, 3);
                cb.SetGlobalTexture(IdMask, v.Mask);
                cb.SetGlobalTexture(IdMaskB, v.MaskB);
                cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
                cb.DrawProcedural(Matrix4x4.identity, _mat, 2, MeshTopology.Triangles, 3);
                cb.SetRenderTarget(BuiltinRenderTextureType.GBuffer0);
                cb.DrawProcedural(Matrix4x4.identity, _mat, 3, MeshTopology.Triangles, 3);
                cb.SetRenderTarget(BuiltinRenderTextureType.GBuffer1);
                cb.DrawProcedural(Matrix4x4.identity, _mat, 4, MeshTopology.Triangles, 3);
                cb.DrawProcedural(Matrix4x4.identity, _mat, 5, MeshTopology.Triangles, 3);
                cb.SetRenderTarget(BuiltinRenderTextureType.GBuffer2);
                cb.DrawProcedural(Matrix4x4.identity, _mat, 6, MeshTopology.Triangles, 3);
            }
            // Leave the camera target bound, as Unity left it.
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
        }

        /// <summary>The reflections, at AfterLighting (the frame lit, in the light the path works in), before the linear encode.
        /// Why our own pass and not the game's PPv2 ScreenSpaceReflections (shipped, and a volume could switch it on): PPv2 runs
        /// it in its opaque-only stack at BeforeImageEffectsOpaque, after the linear encode, so on the linear path it would add
        /// display values and take the probes' reflection out of an encoded frame (the wrong space); it traces every pixel into
        /// a square power-of-two target (1024 at 1440 rows: squeezed on a wide screen), blurs rough reflections into round
        /// blobs (no streaks), and needs motion vectors. This one runs only on the smooth wet pixels, in the frame's own light
        /// on both paths, with the streak along the screen's vertical.</summary>
        private void RecordSsr(Camera cam, View v)
        {
            int q = Mathf.Clamp((int)_reflQuality.Value, 0, SsrIter.Length - 1);
            if (Debug || q <= 0 || SsrIter[q] <= 0)
            {
                v.Ssr?.Clear();
                v.SsrRunning = false;
                v.Refl?.Free();   // its targets are about 200 MB at full size on a 3440x1440 screen
                return;
            }
            if (v.Ssr == null)
            {
                v.Ssr = new CommandBuffer { name = "GraphicsOverhaul wet reflections" };
                PassOrder.Place(cam, CameraEvent.AfterLighting, v.Ssr, PassOrder.Rank.WetReflections);
            }
            int w = cam.pixelWidth, h = cam.pixelHeight, s = Mathf.Max(1, SsrScale[q]);
            int tw = (w + s - 1) / s, th = (h + s - 1) / s;
            var cb = v.Ssr;
            cb.Clear();
            SetView(cb, cam, w, h);
            bool linear = _lighting != null && _lighting.LinearOn(cam);
            // Unity's reflections pass leaves what it added in _CameraReflectionsTexture, unless the pass is switched off.
            bool probes = SsrReplace && GraphicsSettings.GetShaderMode(BuiltinShaderType.DeferredReflections) != BuiltinShaderMode.Disabled;
            cb.SetGlobalVector(IdTrace, new Vector4(tw, th, s, probes ? 1f : 0f));
            cb.SetGlobalTexture(IdMask, v.Mask);
            v.UsedOld = SsrOld || !WetSsr.Supported;
            if (v.UsedOld)
            {
                cb.SetGlobalVector(IdSsr, new Vector4(SsrSteps[q], SsrReach[q], SsrThickness, linear ? 1f : 0f));
                cb.SetGlobalVector(IdSsr2, new Vector4(SsrFrom, SsrFull, SsrTaps[q], SsrBlur[q]));
                RecordSsrOld(cb, v, q, tw, th);
            }
            else
            {
                cb.SetGlobalVector(IdSsr, new Vector4(SsrIter[q], SsrReach[q], SsrThickness, linear ? 1f : 0f));
                cb.SetGlobalVector(IdSsr2, new Vector4(SsrFrom, SsrFull, 0f, 0f));
                (v.Refl ??= new WetSsr()).Record(cb, _mat, cam, w, h, s, SsrShare, SsrClip, SsrJump, SsrTurn);
            }
            // Leave the camera target bound with its depth, as the encode does.
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);
            v.SsrRunning = true;
        }

        /// <summary>The old path (passes 7 to 9), kept for the self-test's comparison (SsrOld).</summary>
        private void RecordSsrOld(CommandBuffer cb, View v, int q, int tw, int th)
        {
            if (!v.Trace || v.Trace.width != tw || v.Trace.height != th)
            {
                Drop(ref v.Trace);
                Drop(ref v.Blur);
                v.Trace = Rt(tw, th, RenderTextureFormat.ARGBHalf, "GraphicsOverhaul wet reflections trace");
                v.Blur = Rt(tw, th, RenderTextureFormat.ARGBHalf, "GraphicsOverhaul wet reflections streak");
            }
            // The lit frame at the trace's size (a plain copy of the camera target: its own view in split-screen too).
            cb.GetTemporaryRT(IdColor, tw, th, 0, FilterMode.Point, RenderTextureFormat.ARGBHalf);
            cb.Blit(BuiltinRenderTextureType.CameraTarget, IdColor);
            cb.SetRenderTarget(v.Trace);
            cb.DrawProcedural(Matrix4x4.identity, _mat, 7, MeshTopology.Triangles, 3);
            // The streak in two passes, fine steps then coarse, so taps a side make taps squared samples along it; the trace
            // texture holds the result.
            int taps = Mathf.Max(1, SsrTaps[q]);
            cb.SetGlobalTexture(IdTraceTex, v.Trace);
            cb.SetGlobalFloat(IdStreakStep, 1f / (taps * taps));
            cb.SetRenderTarget(v.Blur);
            cb.DrawProcedural(Matrix4x4.identity, _mat, 8, MeshTopology.Triangles, 3);
            cb.SetGlobalTexture(IdTraceTex, v.Blur);
            cb.SetGlobalFloat(IdStreakStep, 1f / taps);
            cb.SetRenderTarget(v.Trace);
            cb.DrawProcedural(Matrix4x4.identity, _mat, 8, MeshTopology.Triangles, 3);
            cb.SetGlobalTexture(IdBlurTex, v.Trace);
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            cb.DrawProcedural(Matrix4x4.identity, _mat, 9, MeshTopology.Triangles, 3);
            cb.ReleaseTemporaryRT(IdColor);
        }

        public void Update()
        {
            List<Camera> gone = null;
            foreach (var kv in _views) if (!kv.Key) (gone ??= new List<Camera>()).Add(kv.Key);
            if (gone != null) foreach (var c in gone) { Free(_views[c]); _views.Remove(c); }
        }

        private static void Free(View v)
        {
            v.Cb?.Release();
            v.Ssr?.Release();
            Drop(ref v.Mask);
            Drop(ref v.MaskB);
            Drop(ref v.Trace);
            Drop(ref v.Blur);
            v.Refl?.Free();
        }

        public void Dispose()
        {
            _before?.Dispose();
            _precip?.KeepMaps.Remove(_keep);
            foreach (var kv in _views)
            {
                PassOrder.Remove(kv.Key, CameraEvent.BeforeReflections, kv.Value.Cb);
                PassOrder.Remove(kv.Key, CameraEvent.AfterLighting, kv.Value.Ssr);
                Free(kv.Value);
            }
            _views.Clear();
            if (_mat) UnityEngine.Object.Destroy(_mat);
        }
    }
}
