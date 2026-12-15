// Graphics Overhaul: the clouds' shadows (the lighting plan's step 1e, D70: mechanics first, physical defaults). A map of
// the clouds' transmittance along the active light (CloudShadow.compute), marched through the density field that places
// the cloud spheres, and Unity's deferred lighting shader with one term added (DeferredShading.shader) that multiplies the
// mod's sun or moon by the map at each deferred pixel. The light's own intensity carries the map's area average (avg', the
// lighting multiplies it in, in place of its packed-cloud cut), so forward objects such as the water dim as a whole; each
// deferred pixel gets T(x) / avg' on top, so the product is T(x).
// The map is rebuilt in bands of rows under a per-frame GPU budget, into a back map from one frozen snapshot (centre,
// light direction, the field's values), and swapped in whole.
using System;
using BepInEx.Configuration;
using BepInEx.Logging;
using ModdingToolkit;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaul
{
    /// <summary>The cloud shadows' setting: the map's texels over 8 km. Off: the lighting's packed-cloud cut, no pattern.</summary>
    public enum CloudShadowQuality { Off, Low, Medium, High, Ultra }

    internal sealed class CloudShadows : IDisposable
    {
        private static readonly int IdOut = Shader.PropertyToID("_GOShadowOut");
        private static readonly int IdArea = Shader.PropertyToID("_GOShadowArea");
        private static readonly int IdLight = Shader.PropertyToID("_GOShadowLight");
        private static readonly int IdSteps = Shader.PropertyToID("_GOShadowSteps");
        private static readonly int IdA = Shader.PropertyToID("_GOPuffA"), IdB = Shader.PropertyToID("_GOPuffB"),
            IdC = Shader.PropertyToID("_GOPuffC"), IdD = Shader.PropertyToID("_GOPuffD");
        private static readonly int IdGate = Shader.PropertyToID("_GOLightGate");
        private static readonly int IdLightFwd = Shader.PropertyToID("_GOShadowLightFwd");
        private static readonly int IdMapDir = Shader.PropertyToID("_GOShadowMapDir");
        private static readonly int IdMapArea = Shader.PropertyToID("_GOShadowMapArea");
        private static readonly int IdMapTerms = Shader.PropertyToID("_GOShadowMapTerms");
        private static readonly int IdMap = Shader.PropertyToID("_GOShadowMap");

        /// <summary>The map's half-extent, metres.</summary>
        public const float HalfExtent = 4000f;
        /// <summary>Extinction per metre at density 1. Physical default: cumulus run about 0.02 to 0.1 per metre (droplet size
        /// and water content), so a dense cloud takes nearly all of the direct beam.</summary>
        public float Sigma = 0.05f;
        /// <summary>Widens the field's support (the threshold lowered by this much), to match the drawn spheres' overhang (R4).
        /// 0 until measured.</summary>
        public float Spread = 0f;
        /// <summary>March steps through the layer with the light overhead, and the most at a low light.</summary>
        public int StepsMin = 24, StepsMax = 96;
        /// <summary>Texels x steps marched per frame, at most. R4: 512 squared at 24 steps took 0.46 ms on an RTX 3060 Ti, so
        /// this is about 0.1 ms a frame there.</summary>
        public long Budget = 1_500_000;
        /// <summary>The pattern fades to the area average between these light elevations (sines of 4 and 1 degrees).</summary>
        public float FadeHigh = 0.0698f, FadeLow = 0.0175f;
        /// <summary>For the self-test: a map to read in place of the built one (same area and light), and an average to use in
        /// place of the read one (below 0: the read one).</summary>
        public Texture DebugMap = null;   // set by reflection
        public float DebugAvg = -1f;      // set by reflection
        /// <summary>For the self-test: called around a frame's dispatches, for GPU timestamps.</summary>
        public Action<CommandBuffer, bool> TimingHook = null;   // set by reflection

        private struct Snap
        {
            public Vector2 Centre;
            public Vector3 ToLight;
            public Vector4 A, B, C, D;
            public int Size, Steps;
            public bool Sun;
        }

        private readonly ManualLogSource _log;
        private readonly SkyFeature _sky;
        private readonly CloudsFeature _clouds;
        private readonly ConfigEntry<CloudShadowQuality> _quality;
        private readonly CommandBuffer _cb = new CommandBuffer { name = "GraphicsOverhaul cloud shadows" };
        private RenderTexture _front, _back;
        private Snap _frontSnap, _build;
        private bool _building, _frontValid, _slotSet, _warned;
        private int _row;
        private Shader _slotWas;
        private BuiltinShaderMode _slotModeWas;
        private float _avgTarget = 1f, _avgShown = 1f;
        private bool _readPending, _haveAvg;
        private int _kernel = -1;
        private Vector3 _lastToLight;

        /// <summary>The feature runs and an average has come in: the lighting uses Avg in place of its packed-cloud cut. It
        /// holds through the day/night flip, while the next light's map builds.</summary>
        public bool Active { get; private set; }
        /// <summary>Active, and the map is the active light's: the gate opens.</summary>
        public bool Ready { get; private set; }
        /// <summary>The map's transmittance averaged over about 2 km round the camera, eased; 1 when not Active.</summary>
        public float Avg => Active ? (DebugAvg >= 0f ? DebugAvg : _avgShown) : 1f;
        /// <summary>The map's centre as last bound (the snapshot's, moved with the drift since).</summary>
        public Vector2 BoundCentre { get; private set; }
        /// <summary>The pattern's weight (0 at a low light: the area average only).</summary>
        public float Pattern { get; private set; }
        /// <summary>Maps completed so far.</summary>
        public int Version { get; private set; }
        public RenderTexture Map => _frontValid ? _front : null;
        public Vector2 MapCentre => _frontSnap.Centre;
        public Vector3 MapToLight => _frontSnap.ToLight;
        public int MapSize => _frontSnap.Size;
        /// <summary>Main-thread time of this frame's work, ms.</summary>
        public float CpuMs { get; private set; }

        public CloudShadows(ManualLogSource log, SkyFeature sky, CloudsFeature clouds, ConfigEntry<CloudShadowQuality> quality)
        {
            _log = log;
            _sky = sky;
            _clouds = clouds;
            _quality = quality;
        }

        /// <summary>From the plugin's Update, after the clouds and before the lighting. wanted: the lighting runs.</summary>
        public void Update(bool wanted)
        {
            CpuMs = 0f;
            var q = _quality.Value;
            var cs = _sky.ShadowCompute;
            var shader = _sky.DeferredShader;
            if (cs && _kernel < 0 && cs.HasKernel("CSShadow")) _kernel = cs.FindKernel("CSShadow");
            bool usable = cs && _kernel >= 0 && shader && shader.isSupported;
            bool on = wanted && q != CloudShadowQuality.Off && usable && _clouds != null && _clouds.CanCapture;
            if (!on)
            {
                if (wanted && q != CloudShadowQuality.Off && !usable && !_warned)
                {
                    _log.LogWarning("Cloud shadows: the shaders are missing or unsupported; the light keeps its packed-cloud cut.");
                    _warned = true;
                }
                Ready = Active = false;
                _building = false;
                _frontValid = false;
                _haveAvg = false;
                Unslot();
                return;
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Slot(shader);

            // The active light, as the lighting decides it: the sun while the sky's sun is up, the moon otherwise. The map is
            // marched along that light's own direction, the one the deferred pass gets.
            bool isSun = _sky.SunDir.y >= 0f;
            var light = isSun ? ModTime.Sun : ModTime.Moon;
            if (!light) { Ready = false; return; }
            Vector3 toLight = -light.transform.forward;
            Pattern = Mathf.InverseLerp(FadeLow, FadeHigh, toLight.y);
            Pattern = Pattern * Pattern * (3f - 2f * Pattern);

            // A new light (the day/night flip) or a jump (time set): the old map, or the one being built, is another light's.
            bool jumped = Vector3.Angle(_lastToLight, toLight) > 5f;
            if (_frontValid && (_frontSnap.Sun != isSun || jumped)) _frontValid = false;
            if (_building && (_build.Sun != isSun || Vector3.Angle(_build.ToLight, toLight) > 5f)) _building = false;
            _lastToLight = toLight;

            int size = q == CloudShadowQuality.Low ? 512 : q == CloudShadowQuality.Medium ? 1024 : 2048;
            Targets(size);
            if (!_building && toLight.y > FadeLow) Begin(size, toLight, isSun);
            if (_building) Step(cs);

            Active = _haveAvg;
            Ready = Active && _frontValid && _frontSnap.Sun == isSun;
            // avg' eases (the water mustn't step), and holds below the fade (no pop through the flip).
            if (toLight.y > FadeHigh) _avgShown = Mathf.Lerp(_avgShown, _avgTarget, 1f - Mathf.Exp(-Time.unscaledDeltaTime * 1.5f));
            CpuMs = (float)sw.Elapsed.TotalMilliseconds;
        }

        /// <summary>The map is the sun's (else the moon's).</summary>
        public bool MapIsSun => _frontSnap.Sun;

        /// <summary>Inside the lighting's bracket on a camera it lights: opens the gate with the map's values. through: the
        /// average the lighting put in the light's intensity this frame (undone per pixel); share: the mod's share of that
        /// light (below 1 through a door, where the game's light is blended in and only the mod's part gets the pattern).</summary>
        public void Bind(float through, float share)
        {
            if (!Ready) return;
            var sun = ModTime.Sun;
            var moon = ModTime.Moon;
            var light = _frontSnap.Sun ? sun : moon;
            if (!light) return;
            float b = _frontSnap.B.x, top = b + _frontSnap.A.x * 1.4f + _frontSnap.B.y;
            Shader.SetGlobalFloat(IdGate, 1f);
            var fwd = light.transform.forward;
            Shader.SetGlobalVector(IdLightFwd, new Vector4(fwd.x, fwd.y, fwd.z, share));
            Shader.SetGlobalVector(IdMapDir, _frontSnap.ToLight);
            // The clouds drift as one with the wind (their slow change aside), so the map follows the drift since its snapshot:
            // the pattern moves smoothly between maps, and only the slow change steps at a swap.
            var centre = _frontSnap.Centre + _clouds.Drift - new Vector2(_frontSnap.C.x, _frontSnap.C.y);
            BoundCentre = centre;
            Shader.SetGlobalVector(IdMapArea, new Vector4(centre.x, centre.y, HalfExtent, _frontSnap.Size));
            Shader.SetGlobalVector(IdMapTerms, new Vector4(1f / Mathf.Max(through, 0.002f), Pattern, b, top));
            Shader.SetGlobalTexture(IdMap, DebugMap ? DebugMap : _front);
        }

        /// <summary>After the camera: the gate shut for whatever renders next.</summary>
        public static void Unbind() => Shader.SetGlobalFloat(IdGate, 0f);

        private void Begin(int size, Vector3 toLight, bool isSun)
        {
            var viewer = CloudsFeature.Viewer();
            if (!viewer) return;
            var p = viewer.transform.position;
            // Between the camera's ground and its own projection along the light (a plane high up with a low sun reads far
            // off), snapped to whole texels so the map doesn't swim.
            var proj = new Vector2(p.x - toLight.x * p.y / toLight.y, p.z - toLight.z * p.y / toLight.y);
            var mid = (new Vector2(p.x, p.z) + proj) * 0.5f;
            float texel = 2f * HalfExtent / size;
            _clouds.FieldVectors(out var a, out var b, out var c, out var d);
            _build = new Snap
            {
                Centre = new Vector2(Mathf.Round(mid.x / texel) * texel, Mathf.Round(mid.y / texel) * texel),
                ToLight = toLight, A = a, B = b, C = c, D = d, Size = size, Sun = isSun,
                Steps = Mathf.Clamp(Mathf.RoundToInt(StepsMin / Mathf.Max(toLight.y, 0.05f)), StepsMin, StepsMax),
            };
            _row = 0;
            _building = true;
        }

        private void Step(ComputeShader cs)
        {
            int k = _kernel;
            int n = _build.Size;
            int rows = (int)Math.Max(8L, Math.Min(n, Budget / ((long)n * _build.Steps)));
            rows -= rows % 8;
            rows = Math.Min(rows, n - _row);
            _cb.Clear();
            TimingHook?.Invoke(_cb, true);
            _cb.SetComputeVectorParam(cs, IdA, _build.A);
            _cb.SetComputeVectorParam(cs, IdB, _build.B);
            _cb.SetComputeVectorParam(cs, IdC, _build.C);
            _cb.SetComputeVectorParam(cs, IdD, _build.D);
            _cb.SetComputeVectorParam(cs, IdArea, new Vector4(_build.Centre.x, _build.Centre.y, HalfExtent, n));
            _cb.SetComputeVectorParam(cs, IdLight, new Vector4(_build.ToLight.x, _build.ToLight.y, _build.ToLight.z, Sigma));
            _cb.SetComputeVectorParam(cs, IdSteps, new Vector4(_build.Steps, _build.Steps, _row, Spread));
            _cb.SetComputeTextureParam(cs, k, IdOut, _back);
            _cb.DispatchCompute(cs, k, (n + 7) / 8, (rows + 7) / 8, 1);
            _row += rows;
            bool done = _row >= n;
            if (done) _cb.GenerateMips(_back);
            TimingHook?.Invoke(_cb, false);
            Graphics.ExecuteCommandBuffer(_cb);
            if (!done) return;
            (_front, _back) = (_back, _front);
            _frontSnap = _build;
            _frontValid = true;
            _building = false;
            Version++;
            ReadAverage();
        }

        /// <summary>The map's 16-texel mip (500 m texels) read back; the middle 4 x 4 (2 km round the centre) is the target
        /// avg', clamped at 0.002.</summary>
        private void ReadAverage()
        {
            if (_readPending || !SystemInfo.supportsAsyncGPUReadback) return;
            int n = _frontSnap.Size;
            int mip = 0;
            while ((n >> mip) > 16) mip++;
            int m = n >> mip;
            _readPending = true;
            AsyncGPUReadback.Request(_front, mip, TextureFormat.RHalf, r =>
            {
                _readPending = false;
                if (r.hasError) return;
                var data = r.GetData<ushort>();
                if (data.Length < m * m) return;
                float sum = 0f;
                int count = 0, lo = m / 2 - 2, hi = m / 2 + 2;
                for (int y = lo; y < hi; y++)
                for (int x = lo; x < hi; x++) { sum += Mathf.HalfToFloat(data[y * m + x]); count++; }
                if (count == 0) return;
                _avgTarget = Mathf.Clamp(sum / count, 0.002f, 1f);
                if (!_haveAvg) _avgShown = _avgTarget;   // the first: no ease from 1 (no flash under a storm)
                _haveAvg = true;
            });
        }

        private void Targets(int size)
        {
            if (_front && _front.width == size) return;
            Release();
            RenderTexture Make(string name)
            {
                var rt = new RenderTexture(size, size, 0, RenderTextureFormat.RHalf, RenderTextureReadWrite.Linear)
                {
                    name = name, enableRandomWrite = true, useMipMap = true, autoGenerateMips = false,
                    filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave,
                };
                rt.Create();
                return rt;
            }
            _front = Make("GraphicsOverhaul cloud shadows A");
            _back = Make("GraphicsOverhaul cloud shadows B");
            _frontValid = false;
            _building = false;
        }

        /// <summary>Our shader in the DeferredShading slot while the feature runs; what was there before comes back after.</summary>
        private void Slot(Shader shader)
        {
            if (_slotSet) return;
            _slotWas = GraphicsSettings.GetCustomShader(BuiltinShaderType.DeferredShading);
            _slotModeWas = GraphicsSettings.GetShaderMode(BuiltinShaderType.DeferredShading);
            GraphicsSettings.SetCustomShader(BuiltinShaderType.DeferredShading, shader);
            GraphicsSettings.SetShaderMode(BuiltinShaderType.DeferredShading, BuiltinShaderMode.UseCustom);
            _slotSet = true;
            _log.LogInfo($"Cloud shadows: the deferred lighting shader is now '{GraphicsSettings.GetCustomShader(BuiltinShaderType.DeferredShading)?.name}' " +
                         $"({GraphicsSettings.GetShaderMode(BuiltinShaderType.DeferredShading)}).");
        }

        private void Unslot()
        {
            if (!_slotSet) return;
            GraphicsSettings.SetCustomShader(BuiltinShaderType.DeferredShading, _slotWas);
            GraphicsSettings.SetShaderMode(BuiltinShaderType.DeferredShading, _slotModeWas);
            _slotSet = false;
        }

        private void Release()
        {
            foreach (var rt in new[] { _front, _back })
                if (rt) { rt.Release(); UnityEngine.Object.Destroy(rt); }
            _front = _back = null;
        }

        public void Dispose()
        {
            Unbind();
            Unslot();
            Release();
            _cb.Release();
        }
    }
}
