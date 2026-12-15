// Graphics Overhaul: the sky capture (D61 step 2, piece 1d). The mod's sky and clouds as the screen shows them, without the
// sun's and moon's discs, drawn into six small cube faces: copied into a cube for the reflections, and, with the screen's
// curve undone (back to the sky lookup's linear units), projected to SH for the lighting's ambient (its colour and
// direction; the brightness stays the light model's), and into a second cube in those linear units for the linear path's
// reflections (DeferredReflections.shader; its mips average light, not screen colours). One world capture shared by every
// camera, drawn from Update before any camera renders.
using System;
using BepInEx.Logging;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaul
{
    /// <summary>The sky capture's setting. Off: the light model's sky and the game's reflections. Low: the sky without the
    /// clouds, a face every 2 frames. Medium: with the clouds, a face every 2 frames. High and Ultra: a face every frame.</summary>
    public enum SkyCaptureQuality { Off, Low, Medium, High, Ultra }

    internal sealed class SkyCapture : IDisposable
    {
        private static readonly int IdCapture = Shader.PropertyToID("_GOCapture");
        private static readonly int IdCapFwd = Shader.PropertyToID("_GOCapFwd");
        private static readonly int IdCapRight = Shader.PropertyToID("_GOCapRight");
        private static readonly int IdCapUp = Shader.PropertyToID("_GOCapUp");
        private static readonly int IdCapClouds = Shader.PropertyToID("_GOCapClouds");
        private static readonly int IdCapCloudsOn = Shader.PropertyToID("_GOCapCloudsOn");
        private static readonly int IdCapFace = Shader.PropertyToID("_GOCapFace");
        private static readonly int IdCapAtlas = Shader.PropertyToID("_GOCapAtlas");
        private static readonly int IdCloudsOn = Shader.PropertyToID("_GOCloudsOn");
        private static readonly int IdExposure = Shader.PropertyToID("_GOExposure");
        private static readonly int IdSaturation = Shader.PropertyToID("_GOSaturation");
        private static readonly int IdCapExposure = Shader.PropertyToID("_GOCapExposure");
        private static readonly int IdCapSat = Shader.PropertyToID("_GOCapSat");
        private const int PassCapture = 0, PassScreen = 1, PassLinear = 2;   // SkyCapture.shader
        private const int Down = 3;   // the -Y face: below the horizon, where no cloud is

        /// <summary>A face's size in pixels.</summary>
        public const int Size = 32;

        // The faces' axes as Unity's own cube capture draws them (Camera.RenderToCubemap, logged in the editor): +X, -X, +Y,
        // -Y, +Z, -Z. They're mirrored against a camera's (right isn't up x forward), which is what the cube's sampling wants.
        internal static readonly Vector3[] FaceRight = { new Vector3(0, 0, -1), new Vector3(0, 0, 1), new Vector3(1, 0, 0), new Vector3(1, 0, 0), new Vector3(1, 0, 0), new Vector3(-1, 0, 0) };
        internal static readonly Vector3[] FaceForward = { new Vector3(1, 0, 0), new Vector3(-1, 0, 0), new Vector3(0, 1, 0), new Vector3(0, -1, 0), new Vector3(0, 0, 1), new Vector3(0, 0, -1) };
        internal static readonly Vector3[] FaceUp = { new Vector3(0, -1, 0), new Vector3(0, -1, 0), new Vector3(0, 0, 1), new Vector3(0, 0, -1), new Vector3(0, -1, 0), new Vector3(0, -1, 0) };

        private readonly ManualLogSource _log;
        private readonly SkyFeature _sky;
        private readonly CloudsFeature _clouds;
        private readonly BepInEx.Configuration.ConfigEntry<SkyCaptureQuality> _quality;
        private readonly CommandBuffer _cb = new CommandBuffer { name = "GraphicsOverhaul sky capture" };
        private RenderTexture _atlas, _cloudTarget, _cube, _cubeLinear;
        private Material _mat;
        private int _face;
        private bool _readPending;
        private Vector3[] _dirs;
        private float[] _weights;
        private bool _warned;

        /// <summary>Faces drawn per frame: 1 renews the capture every six frames.</summary>
        public int FacesPerFrame = 1;
        /// <summary>For the self-test: a face every this many frames instead of the setting's (0: the setting's).</summary>
        public int IntervalOverride = 0;   // set by reflection
        /// <summary>For the self-test: no capture work at all (the cube and SH keep their last values).</summary>
        public bool Paused = false;   // set by reflection
        /// <summary>For the self-test: the sky alone, without the mod's clouds or the game's cloud cubemap.</summary>
        public bool SkyOnly = false;   // set by reflection
        /// <summary>For the self-test: called with a buffer run just before (true) and just after (false) a frame's capture
        /// work, for GPU timestamps.</summary>
        public Action<CommandBuffer, bool> TimingHook = null;   // set by reflection
        private readonly CommandBuffer _timing = new CommandBuffer { name = "GraphicsOverhaul sky capture timing" };

        /// <summary>The upper hemisphere's radiance as SH (AddDirectionalLight per texel, as the light model builds its own),
        /// in the sky lookup's units, with the night sky and the clouds in it.</summary>
        public SphericalHarmonicsL2 Sky { get; private set; }
        /// <summary>The upper hemisphere's irradiance on a card facing up, in the same units.</summary>
        public Color Up { get; private set; }
        /// <summary>Bumped with each new readback; 0 until the first.</summary>
        public int Version { get; private set; }
        /// <summary>When the last readback arrived (unscaled time).</summary>
        public float ResultTime { get; private set; } = -1f;
        /// <summary>Whether the clouds were in the last full capture.</summary>
        public bool HadClouds { get; private set; }
        /// <summary>The six faces side by side and the reflection cube, both in the screen's colours.</summary>
        public RenderTexture Atlas => _atlas;
        public RenderTexture Cube => _cube;
        /// <summary>The same sky in the lookup's linear units (the screen's curve undone, as Linear does it), nothing below the
        /// horizon; alpha 2 + 1 above it, so a mip's alpha is 2 + the share of its footprint above. Built with Cube; null
        /// without a shader for it (a bundle from before it).</summary>
        public RenderTexture CubeLinear => _linearOk ? _cubeLinear : null;
        private bool _linearOk;
        /// <summary>Main-thread time of the last frame's capture work, in ms.</summary>
        public float CpuMs { get; private set; }

        private bool _cloudsThisCycle;

        public SkyCapture(ManualLogSource log, SkyFeature sky, CloudsFeature clouds, BepInEx.Configuration.ConfigEntry<SkyCaptureQuality> quality)
        {
            _log = log;
            _sky = sky;
            _clouds = clouds;
            _quality = quality;
        }

        /// <summary>Called from the plugin's Update after the clouds' and the sky's, before the lighting's. wanted: the
        /// lighting runs and uses it.</summary>
        public void Update(bool wanted)
        {
            CpuMs = 0f;
            var sky = _sky.Swapped;
            var q = _quality.Value;
            if (!wanted || Paused || q == SkyCaptureQuality.Off || !sky || !_sky.Overhaul) return;
            int interval = IntervalOverride > 0 ? IntervalOverride : q >= SkyCaptureQuality.High ? 1 : 2;
            if (Time.frameCount % interval != 0) return;
            if (!_mat)
            {
                var shader = _sky.CaptureShader;
                if (!shader || !shader.isSupported)
                {
                    if (!_warned) _log.LogWarning("Sky capture: its shader is missing or unsupported; the light keeps the sky lookup's ambient.");
                    _warned = true;
                    return;
                }
                _mat = new Material(shader) { name = "GraphicsOverhaul sky capture", hideFlags = HideFlags.HideAndDontSave };
            }
            var mat = _mat;
            var viewer = CloudsFeature.Viewer();
            if (!viewer) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Targets();
            var eye = viewer.transform.position;
            mat.CopyPropertiesFromMaterial(sky);   // the day-night cycle's and the mod's values, this frame's
            bool modClouds = _clouds != null && _clouds.CanCapture;
            // The sky behind the mod's clouds, as the screen shows it (no game cloud cubemap under them).
            if (modClouds || SkyOnly) mat.SetFloat(IdCloudsOn, 1f);
            modClouds &= !SkyOnly && q >= SkyCaptureQuality.Medium;   // Low: the sky behind them only
            Timing(true);
            for (int n = 0; n < Mathf.Clamp(FacesPerFrame, 1, 6); n++)
            {
                int f = _face;
                _cb.Clear();
                _cb.SetGlobalFloat(IdCapture, 1f);
                var view = CloudView.Face(eye, FaceRight[f], FaceForward[f], FaceUp[f]);
                bool clouds = modClouds && f != Down && _clouds.RecordCapture(_cb, view, _cloudTarget);
                if (f == 0) _cloudsThisCycle = clouds;
                else if (f != Down) _cloudsThisCycle &= clouds;
                _cb.SetRenderTarget(_atlas);
                _cb.SetViewport(new Rect(f * Size, 0, Size, Size));
                _cb.SetGlobalVector(IdCapFwd, FaceForward[f]);
                _cb.SetGlobalVector(IdCapRight, FaceRight[f]);
                _cb.SetGlobalVector(IdCapUp, FaceUp[f]);
                _cb.SetGlobalTexture(IdCapClouds, _cloudTarget);
                _cb.SetGlobalFloat(IdCapCloudsOn, clouds ? 1f : 0f);
                _cb.DrawProcedural(Matrix4x4.identity, mat, PassCapture, MeshTopology.Triangles, 3);
                _cb.SetGlobalFloat(IdCapture, 0f);
                Graphics.ExecuteCommandBuffer(_cb);
                _face = (f + 1) % 6;
                if (_face == 0) Finish(mat);
            }
            Timing(false);
            CpuMs = (float)sw.Elapsed.TotalMilliseconds;
        }

        private void Timing(bool begin)
        {
            if (TimingHook == null) return;
            _timing.Clear();
            TimingHook(_timing, begin);
            Graphics.ExecuteCommandBuffer(_timing);
        }

        /// <summary>All six faces drawn: the reflection cube from them, and the SH once the GPU hands the atlas back.</summary>
        private void Finish(Material mat)
        {
            float exposure = Shader.GetGlobalFloat(IdExposure), saturation = Shader.GetGlobalFloat(IdSaturation);
            _cb.Clear();
            _cb.SetGlobalTexture(IdCapAtlas, _atlas);
            for (int f = 0; f < 6; f++)
            {
                _cb.SetRenderTarget(_cube, 0, (CubemapFace)f);
                _cb.SetGlobalFloat(IdCapFace, f);
                _cb.DrawProcedural(Matrix4x4.identity, mat, PassScreen, MeshTopology.Triangles, 3);
            }
            _cb.GenerateMips(_cube);
            // The linear cube: each texel's direction from its face's axes, as the faces were drawn.
            _linearOk = mat.passCount > PassLinear;
            if (_linearOk)
            {
                _cb.SetGlobalFloat(IdCapExposure, exposure);
                _cb.SetGlobalFloat(IdCapSat, saturation);
                for (int f = 0; f < 6; f++)
                {
                    _cb.SetRenderTarget(_cubeLinear, 0, (CubemapFace)f);
                    _cb.SetGlobalFloat(IdCapFace, f);
                    _cb.SetGlobalVector(IdCapFwd, FaceForward[f]);
                    _cb.SetGlobalVector(IdCapRight, FaceRight[f]);
                    _cb.SetGlobalVector(IdCapUp, FaceUp[f]);
                    _cb.DrawProcedural(Matrix4x4.identity, mat, PassLinear, MeshTopology.Triangles, 3);
                }
                _cb.GenerateMips(_cubeLinear);
            }
            Graphics.ExecuteCommandBuffer(_cb);
            if (_readPending || !SystemInfo.supportsAsyncGPUReadback) return;
            _readPending = true;
            bool clouds = _cloudsThisCycle;
            AsyncGPUReadback.Request(_atlas, 0, TextureFormat.RGBAFloat, r =>
            {
                _readPending = false;
                if (r.hasError) return;
                Project(r.GetData<Color>(), clouds, exposure, saturation);
            });
        }

        /// <summary>The atlas's upper hemisphere to SH and an up card's irradiance, in the lookup's linear units (the
        /// screen's curve undone). Rows come back in the order the GPU stores them, which is the capture pass's v (0 first).</summary>
        private void Project(NativeArray<Color> px, bool clouds, float exposure, float saturation)
        {
            if (!(exposure > 0f)) return;
            int w = 6 * Size;
            if (px.Length < w * Size) return;
            Directions();
            var sh = new SphericalHarmonicsL2();
            var up = Color.black;
            for (int y = 0; y < Size; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                var d = _dirs[i];
                if (d.y <= 0f) continue;
                var L = Linear(px[i], exposure, saturation);
                if (!(L.r >= 0f) || !(L.g >= 0f) || !(L.b >= 0f)) continue;   // NaN out
                float dw = _weights[i];
                sh.AddDirectionalLight(d, L, dw);
                up += L * (d.y * dw);
            }
            Sky = sh;
            Up = up;
            HadClouds = clouds;
            ResultTime = Time.unscaledTime;
            Version++;
        }

        /// <summary>The screen's curve (ToScreen in SkyBody.cginc) undone: gamma, then the saturation (it keeps the
        /// luminance), then 1 - exp(-L x exposure). Near white is clamped: 0.999 gives 6.9 / exposure.</summary>
        internal static Color Linear(Color c, float exposure, float saturation)
        {
            float r = Mathf.Pow(Mathf.Clamp01(c.r), 2.2f), g = Mathf.Pow(Mathf.Clamp01(c.g), 2.2f), b = Mathf.Pow(Mathf.Clamp01(c.b), 2.2f);
            if (saturation > 1e-3f)
            {
                float lum = 0.2126f * r + 0.7152f * g + 0.0722f * b;
                r = lum + (r - lum) / saturation; g = lum + (g - lum) / saturation; b = lum + (b - lum) / saturation;
            }
            float Inv(float m) => -Mathf.Log(1f - Mathf.Clamp(m, 0f, 0.999f)) / exposure;
            return new Color(Inv(r), Inv(g), Inv(b), 0f);
        }

        /// <summary>Each atlas texel's direction and solid angle (a cube texel at unit distance: (2/Size)^2 / r^3).</summary>
        private void Directions()
        {
            int w = 6 * Size;
            if (_dirs != null) return;
            _dirs = new Vector3[w * Size];
            _weights = new float[w * Size];
            float texel = 2f / Size;
            for (int y = 0; y < Size; y++)
            for (int x = 0; x < w; x++)
            {
                int f = x / Size;
                float a = ((x % Size) + 0.5f) * texel - 1f, b = (y + 0.5f) * texel - 1f;
                var d = FaceForward[f] + a * FaceRight[f] + b * FaceUp[f];
                float r = d.magnitude;
                _dirs[y * w + x] = d / r;
                _weights[y * w + x] = texel * texel / (r * r * r);
            }
        }

        private void Targets()
        {
            if (_atlas) return;
            _atlas = new RenderTexture(6 * Size, Size, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear)
            {
                name = "GraphicsOverhaul sky capture", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave,
            };
            _atlas.Create();
            _cloudTarget = new RenderTexture(Size, Size, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
            {
                name = "GraphicsOverhaul sky capture clouds", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave,
            };
            _cloudTarget.Create();
            _cube = new RenderTexture(Size, Size, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
            {
                name = "GraphicsOverhaul sky reflection", dimension = TextureDimension.Cube, useMipMap = true, autoGenerateMips = false,
                filterMode = FilterMode.Trilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave,
            };
            _cube.Create();
            _cubeLinear = new RenderTexture(Size, Size, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
            {
                name = "GraphicsOverhaul sky reflection, linear", dimension = TextureDimension.Cube, useMipMap = true, autoGenerateMips = false,
                filterMode = FilterMode.Trilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave,
            };
            _cubeLinear.Create();
        }

        public void Dispose()
        {
            _cb.Release();
            _timing.Release();
            foreach (var rt in new[] { _atlas, _cloudTarget, _cube, _cubeLinear })
                if (rt) { rt.Release(); UnityEngine.Object.Destroy(rt); }
            _atlas = _cloudTarget = _cube = _cubeLinear = null;
            _linearOk = false;
            if (_mat) UnityEngine.Object.Destroy(_mat);
            _mat = null;
        }
    }
}
