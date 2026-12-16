// Graphics Overhaul: the lighting plan's step 1g, option (B), first form (strategy.md): the deferred surfaces lit in linear
// light on the cameras the mod's lighting runs on outdoors, and encoded back to the game's gamma frame before anything else
// draws. Behind a switch (LightingFeature.Linear) while it's being built and checked; step 1b's gamma lighting otherwise.
// The pieces, per camera and frame:
//   - the lighting's hook (order -10) decides: on outdoors (share 1), with the AO's compose able to run and every shader
//     loaded; it computes the linear values and gives the game's probe without its L2 band;
//   - the AO's buffer at BeforeReflections records the compose (Linear.shader pass 0) in place of its gamma pass, and sets
//     _GOLinOn: from there our DeferredReflections reflects the sky capture's linear cube and the game's probes in the same
//     linear units (with the reflections' values, _GOReflSky, _GOReflGround, _GOReflMode) and our DeferredShading lights
//     in linear;
//   - a buffer at AfterLighting copies the camera target, encodes it (pass 1) and clears _GOLinOn.
// Proven before building (run light-g0, both builds): the write-back at AfterLighting leaves everything drawn after it as it
// was; only the water's forward reflection cameras render inside a gameplay camera's bracket; the ambient taken out leaves the
// emission within 0.001 once L2 is out of the game's probe.
using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Logging;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaul
{
    internal sealed class LinearLighting : IDisposable
    {
        private static readonly int IdOn = Shader.PropertyToID("_GOLinOn"), IdSrc = Shader.PropertyToID("_GOLinSrc"),
            IdDepth = Shader.PropertyToID("_GOLinDepth"), IdParams = Shader.PropertyToID("_GOLinParams"), IdTmp = Shader.PropertyToID("_GOLinTmp"),
            IdLights = Shader.PropertyToID("_GOLinLights"), IdEmit = Shader.PropertyToID("_GOLinEmit"),
            IdG0 = Shader.PropertyToID("_GOGBuf0"), IdG1 = Shader.PropertyToID("_GOGBuf1"), IdG2 = Shader.PropertyToID("_GOGBuf2"),
            IdSunLin = Shader.PropertyToID("_GOSunLin"), IdMoonLin = Shader.PropertyToID("_GOMoonLin"),
            IdSunFwd = Shader.PropertyToID("_GOSunFwd"), IdMoonFwd = Shader.PropertyToID("_GOMoonFwd"),
            IdReflSky = Shader.PropertyToID("_GOReflSky"), IdReflGround = Shader.PropertyToID("_GOReflGround"),
            IdReflMode = Shader.PropertyToID("_GOReflMode"), IdReflCube = Shader.PropertyToID("_GOReflCube");
        private static readonly int[] IdSH =
        {
            Shader.PropertyToID("_GOLinSHAr"), Shader.PropertyToID("_GOLinSHAg"), Shader.PropertyToID("_GOLinSHAb"),
            Shader.PropertyToID("_GOLinSHBr"), Shader.PropertyToID("_GOLinSHBg"), Shader.PropertyToID("_GOLinSHBb"), Shader.PropertyToID("_GOLinSHC"),
        };

        private readonly ManualLogSource _log;
        private readonly SkyFeature _sky;
        private readonly LightingFeature _lighting;
        private Material _mat;
        private bool _slotted;
        /// <summary>The interior and tunnel probes (step 6): their globals bound into the compose, and the reflections' texture.</summary>
        public InteriorLight Interior;

        public LinearLighting(BaseUnityPlugin mod, ManualLogSource log, SkyFeature sky, LightingFeature lighting)
        {
            _log = log;
            _sky = sky;
            _lighting = lighting;
            ModConsole.Add(mod, "lighting", Usage, Command);
        }

        // The console (F6), live only like the clouds command: nothing is saved.
        private const string Usage =
            "lighting: show the lighting. lighting linear <on|off>: the surfaces lit in linear light (step 1g, being built). " +
            "lighting <lamps|forward> <value>: every other light's scale, the forward objects' boost under linear light. " +
            "lighting falloff <unity|game|smooth>: how lamps fade with distance under linear light. lighting emission <value>: glowing surfaces' scale. " +
            "lighting reflections <on|off>: the sky's and probes' reflections under linear light. " +
            "lighting sealed <own|game>: portal rooms lit by their own lights only (D72), or handed to the game as before (to compare).";

        private static readonly string[] Falloffs = { "unity", "game", "smooth" };

        private void Command(ConsoleCall call)
        {
            var a = call.Args;
            if (a.Count == 0)
            {
                var cam = ModCameras.All.Count > 0 ? ModCameras.All[0].Camera : null;
                call.Reply($"Lighting {(_lighting.Active ? "on" : "off")}; linear {(_lighting.Linear ? "on" : "off")}" +
                           $"{(_lighting.Linear && !Ready ? " (shaders missing)" : "")}{(cam && _lighting.LinearOn(cam) ? ", running on player 1's view" : "")}; " +
                           $"lamps x{_lighting.LampScale:0.##} ({Falloffs[Mathf.Clamp(_lighting.LampFalloff, 0, 2)]} falloff), emission x{_lighting.EmissionScale:0.##}, " +
                           $"forward x{_lighting.ForwardBoost:0.##}, reflections {(_lighting.LinearReflections ? "on" : "off")}; " +
                           $"sealed rooms {(_lighting.SealedOwnLight ? "their own light" : "the game's")}{(cam ? $", player 1 in {_lighting.AreaOf(cam)} (sealed {_lighting.SealedOf(cam):0.##})" : "")}. {_lighting.Raw}");
                return;
            }
            switch (a[0].ToLowerInvariant())
            {
                case "linear":
                    if (a.Count < 2 || !(a[1] == "on" || a[1] == "off")) { call.Error("lighting linear <on|off>"); return; }
                    _lighting.Linear = a[1] == "on";
                    call.Reply($"Linear lighting {a[1]}" + (_lighting.Linear && !Ready ? ", but its shaders aren't in the bundle." : "."));
                    break;
                case "sealed":
                    if (a.Count < 2 || !(a[1] == "own" || a[1] == "game")) { call.Error("lighting sealed <own|game>"); return; }
                    _lighting.SealedOwnLight = a[1] == "own";
                    call.Reply(_lighting.SealedOwnLight ? "Sealed rooms lit by their own lights (with linear lighting on)." : "Sealed rooms handed to the game's light, as before.");
                    break;
                case "reflections":
                    if (a.Count < 2 || !(a[1] == "on" || a[1] == "off")) { call.Error("lighting reflections <on|off>"); return; }
                    _lighting.LinearReflections = a[1] == "on";
                    call.Reply($"Reflections under linear light {a[1]}.");
                    break;
                case "lamps":
                case "forward":
                case "emission":
                    if (a.Count < 2 || !call.TryFloat(1, out float v) || v < 0f || v > 20f) { call.Error($"lighting {a[0]} <0 to 20>"); return; }
                    if (a[0] == "lamps") _lighting.LampScale = v; else if (a[0] == "forward") _lighting.ForwardBoost = v; else _lighting.EmissionScale = v;
                    call.Reply($"{a[0]} x{v:0.##}.");
                    break;
                case "falloff":
                    int f = a.Count < 2 ? -1 : Array.IndexOf(Falloffs, a[1].ToLowerInvariant());
                    if (f < 0) { call.Error("lighting falloff <unity|game|smooth>"); return; }
                    _lighting.LampFalloff = f;
                    call.Reply($"Lamps fade with {Falloffs[f]} falloff.");
                    break;
                default:
                    call.Error(Usage);
                    break;
            }
        }

        /// <summary>Every shader it needs is loaded and supported.</summary>
        public bool Ready => _sky.LinearShader && _sky.LinearShader.isSupported && _sky.DeferredShader && _sky.DeferredShader.isSupported
                             && _sky.DeferredReflShader && _sky.DeferredReflShader.isSupported;

        /// <summary>Holds both deferred slots while the switch is on (our shaders behave as Unity's wherever _GOLinOn is 0).</summary>
        public void Update()
        {
            bool want = _lighting.Linear && _lighting.Active && Ready;
            if (want == _slotted) return;
            if (want)
            {
                DeferredSlots.Take(this, BuiltinShaderType.DeferredShading, _sky.DeferredShader, _log);
                DeferredSlots.Take(this, BuiltinShaderType.DeferredReflections, _sky.DeferredReflShader, _log);
            }
            else
            {
                DeferredSlots.Give(this, BuiltinShaderType.DeferredShading);
                DeferredSlots.Give(this, BuiltinShaderType.DeferredReflections);
            }
            _slotted = want;
        }

        /// <summary>Both slots are ours, so the lighting can turn the linear path on for a camera.</summary>
        public bool Slotted => _slotted;

        private Material Mat()
        {
            if (!_mat) _mat = new Material(_sky.LinearShader) { hideFlags = HideFlags.HideAndDontSave, name = "GraphicsOverhaul linear lighting" };
            return _mat;
        }

        /// <summary>The compose, into the AO's BeforeReflections buffer in place of its gamma pass (the AO term, the game's SH
        /// and RT0/RT2 are already bound by it).</summary>
        public void RecordCompose(CommandBuffer cb, Camera cam)
        {
            var mat = Mat();
            var sh = _lighting.ShLin;
            for (int c = 0; c < 3; c++)
            {
                cb.SetGlobalVector(IdSH[c], new Vector4(sh[c, 3], sh[c, 1], sh[c, 2], sh[c, 0] - sh[c, 6]));
                cb.SetGlobalVector(IdSH[3 + c], new Vector4(sh[c, 4], sh[c, 5], sh[c, 6] * 3f, sh[c, 7]));
            }
            cb.SetGlobalVector(IdSH[6], new Vector4(sh[0, 8], sh[1, 8], sh[2, 8], 1f));
            cb.SetGlobalVector(IdSunLin, _lighting.SunLin);
            cb.SetGlobalVector(IdMoonLin, _lighting.MoonLin);
            var sun = ModTime.Sun;
            var moon = ModTime.Moon;
            cb.SetGlobalVector(IdSunFwd, sun ? (Vector4)sun.transform.forward : Vector4.zero);
            cb.SetGlobalVector(IdMoonFwd, moon ? (Vector4)moon.transform.forward : Vector4.zero);
            cb.SetGlobalVector(IdParams, Params());
            cb.SetGlobalVector(IdLights, LightsParams());
            cb.SetGlobalVector(IdEmit, new Vector4(_lighting.EmissionScaleNow, _lighting.EmissionPower, 0.98f, 0f));
            // The reflections pass that follows (DeferredReflections.shader), this camera's values (the lighting's hook).
            var refl = _lighting.ReflSkyNow;
            var cube = refl.z > 0.5f && _lighting.Capture != null ? _lighting.Capture.CubeLinear : null;
            if (!cube) refl.z = 0f;
            cb.SetGlobalVector(IdReflSky, refl);
            cb.SetGlobalVector(IdReflGround, _lighting.ReflGroundNow);
            cb.SetGlobalVector(IdReflMode, new Vector4(_lighting.LinearReflections ? 1f : 0f, _lighting.ProbeReflection, _lighting.ReflDebug, 0f));
            if (cube) cb.SetGlobalTexture(IdReflCube, cube);
            cb.SetGlobalTexture(IdG0, BuiltinRenderTextureType.GBuffer0);
            cb.SetGlobalTexture(IdG1, BuiltinRenderTextureType.GBuffer1);
            cb.SetGlobalTexture(IdG2, BuiltinRenderTextureType.GBuffer2);
            cb.SetGlobalTexture(IdDepth, BuiltinRenderTextureType.ResolvedDepth);
            // The probes (InteriorLight.cs), and the texture the compose writes for the reflections (UAV 1: one target bound).
            var spec = Interior != null ? Interior.RecordBind(cb, cam) : null;
            cb.GetTemporaryRT(IdTmp, -1, -1, 0, FilterMode.Point, RenderTextureFormat.ARGBHalf);
            cb.Blit(BuiltinRenderTextureType.CameraTarget, IdTmp);
            cb.SetGlobalTexture(IdSrc, IdTmp);
            if (spec) cb.SetRandomWriteTarget(1, spec);
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            cb.DrawProcedural(Matrix4x4.identity, mat, 0, MeshTopology.Triangles, 3);
            if (spec) cb.ClearRandomWriteTargets();
            cb.ReleaseTemporaryRT(IdTmp);
            // Debug bit 2, and the identity: the lights and reflections as Unity's.
            if ((_lighting.LinearDebug & 2) == 0 && !_lighting.LinearIdentity) cb.SetGlobalFloat(IdOn, 1f);
        }

        /// <summary>The encode, at AfterLighting: the camera target back to the game's gamma frame, and the gate shut.</summary>
        public void RecordEncode(CommandBuffer cb)
        {
            cb.Clear();
            var mat = Mat();
            cb.SetGlobalVector(IdParams, Params());
            cb.SetGlobalVector(IdLights, LightsParams());
            cb.SetGlobalVector(IdEmit, new Vector4(_lighting.EmissionScaleNow, _lighting.EmissionPower, 0.98f, 0f));
            cb.SetGlobalTexture(IdDepth, BuiltinRenderTextureType.ResolvedDepth);
            cb.GetTemporaryRT(IdTmp, -1, -1, 0, FilterMode.Point, RenderTextureFormat.ARGBHalf);
            cb.Blit(BuiltinRenderTextureType.CameraTarget, IdTmp);
            cb.SetGlobalTexture(IdSrc, IdTmp);
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);
            cb.DrawProcedural(Matrix4x4.identity, mat, 1, MeshTopology.Triangles, 3);
            cb.ReleaseTemporaryRT(IdTmp);
            cb.SetGlobalFloat(IdOn, 0f);
            InteriorLight.Shut(cb);
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);
        }

        private Vector4 LightsParams() => new Vector4(Mathf.Clamp(_lighting.LampFalloff, 0, 2), (_lighting.LinearDebug & 8) != 0 ? 1f : 0f,
                                                      (_lighting.LinearDebug & 4) != 0 ? 1f : 0f, _lighting.PointScaleNow);

        private Vector4 Params() => new Vector4(_lighting.LampScaleNow, _lighting.LinearDebug & 1, _lighting.WhiteLimit, _lighting.LinearIdentity ? 1f : 0f);

        /// <summary>After a camera, for whatever renders next (the camera's own encode already shut it).</summary>
        public static void Shut() => Shader.SetGlobalFloat(IdOn, 0f);

        public void Dispose()
        {
            if (_slotted)
            {
                DeferredSlots.Give(this, BuiltinShaderType.DeferredShading);
                DeferredSlots.Give(this, BuiltinShaderType.DeferredReflections);
                _slotted = false;
            }
            Shut();
            if (_mat) UnityEngine.Object.Destroy(_mat);
        }
    }
}
