// Graphics Overhaul: the lens bloom on the physical model (LensBloom.shader; BloomFeature decides where it runs).
// No threshold. A lens and an eye scatter a small share of all the light that reaches them into a wide halo (the point spread
// function's skirt), and what makes a bulb glow and a wall not is contrast: the halo is a fixed share of each pixel's light,
// so round a wall it sits under the wall's own light and round a bulb thousands of times brighter than the street it shows.
// That's how Unreal (threshold -1, "physically correct"), HDRP (threshold 0) and Call of Duty: Advanced Warfare (a lerp toward
// the blurred frame) do it; physical-values.md section 12 has the sources. The halo:
//   - the lens's share LensScatter, spread between LensMinDeg and LensMaxDeg in the shape of the CIE disability glare function
//     (10 / angle^3 + 5 / angle^2, angle in degrees: a steep core, so half the halo lies within a quarter degree of the
//     light, and a faint skirt). A share spread evenly per octave instead veiled every shadow next to sunlit snow at noon
//     (light-emit a: 7.6% of the frame changed by 4/255 or more);
//   - the air's share in haze and fog (D70: "humidity in the air (haze, fog) makes the aura or bloom around lights much bigger
//     than usual"): the forward-scattered share of the light between the eye and a light GlowDistance away, from the sky's
//     air's scattering (BloomFeature.LensAir), spread with equal energy per octave, wider, between AirMinDeg and AirMaxDeg.
// Each level of a mip pyramid holds one octave (level i's texel is 2^i pixels, so 2^i / pixels-per-degree degrees); a level
// takes the octaves' shares it covers. The pixel gives what its halo gets: x (1 - w) + the halo, w the shares' total.
// It reads the frame at AfterForwardAlpha, so the sky, the transparents, the rain and the fog are in it, undone to light x
// per channel (the tail above white carries each emitter's magnitude), with a per-pixel cap that is a ceiling in cd/m2 well
// above every emitter class (Emission.cs), not a look: against NaNs and the raw forward values no encode made.
using System;
using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaul
{
    internal sealed class LensBloom : IDisposable
    {
        // ---- physical defaults (physical-values.md section 12) ----
        public float LensScatter = 0.015f;    // the lens's share of all light in the halo: a good lens's veiling glare, 1.5 to 3%
                                              // (physical-values.md 12; 4% veiled the shadows by sunlit snow, light-emit b; 2% washed
                                              // the fairground's strings purple and changed 1.1% of a noon frame, emit-f)
        public float LensMinDeg = 0.1f, LensMaxDeg = 10f;
        public float AirMinDeg = 0.5f, AirMaxDeg = 25f;
        public float CapCd = 1e6f;            // the per-pixel ceiling (cd/m2) the frame is read at: above every emitter class
        public const int MaxLevels = 10;

        private static readonly int IdFrame = Shader.PropertyToID("_GOLBFrame"), IdSrc = Shader.PropertyToID("_GOLBSrc"),
            IdMip = Shader.PropertyToID("_GOLBMip"), IdParams = Shader.PropertyToID("_GOLBParams"), IdSize = Shader.PropertyToID("_GOLBSize"),
            IdCopy = Shader.PropertyToID("_GOLBCopy");
        private static readonly int[] IdDown = new int[MaxLevels + 1], IdUp = new int[MaxLevels + 1];
        static LensBloom()
        {
            for (int i = 1; i <= MaxLevels; i++) { IdDown[i] = Shader.PropertyToID("_GOLBDown" + i); IdUp[i] = Shader.PropertyToID("_GOLBUp" + i); }
        }

        private sealed class View
        {
            public Camera Cam;
            public CommandBuffer Cb;
            public bool Attached;
            public int Want = -1;
            public float Cap, Air;
            public bool Low;
            public RenderTexture DumpX, DumpHalo;   // the self-test's
            public float[] Weights = new float[MaxLevels + 1];
            public int Levels;
        }

        private readonly ManualLogSource _log;
        private readonly SkyFeature _sky;
        private readonly Dictionary<Camera, View> _views = new Dictionary<Camera, View>();
        private Material _mat;
        private bool _warned;
        /// <summary>The self-test's: while on, each camera's decoded frame and halo also go into its view's dumps (DumpOf).</summary>
        public bool Dumping = false;
        public (RenderTexture X, RenderTexture Halo) DumpOf(Camera cam) => cam && _views.TryGetValue(cam, out var v) ? (v.DumpX, v.DumpHalo) : (null, null);
        /// <summary>The self-test's and the console's: a camera's last levels and their shares (index 1 to Levels).</summary>
        public (int Levels, float[] Weights, float Cap) LastOf(Camera cam) => cam && _views.TryGetValue(cam, out var v) ? (v.Levels, v.Weights, v.Cap) : (0, null, 0f);

        public LensBloom(ManualLogSource log, SkyFeature sky)
        {
            _log = log;
            _sky = sky;
            Camera.onPreRender += PreRender;
            Camera.onPostRender += PostRender;
        }

        public bool Ready => _sky.LensBloomShader && _sky.LensBloomShader.isSupported;

        /// <summary>The levels' shares for a camera of this height and vertical field of view: the lens's and the air's, each
        /// the lens's in the glare function's shape, the air's with equal energy per octave, each over its range of angles,
        /// clamped to the levels there are.</summary>
        public int Weights(float heightPx, float fovDeg, float air, float[] w)
        {
            int levels = Mathf.Clamp(Mathf.FloorToInt(Mathf.Log(Mathf.Max(8f, heightPx) / 3f, 2f)), 1, MaxLevels);
            for (int i = 0; i <= MaxLevels; i++) w[i] = 0f;
            float ppd = heightPx / Mathf.Max(1f, fovDeg);
            // The energy between angles t0 and t1 (degrees): the glare function's, 2 pi (10 (1/t0 - 1/t1) + 5 ln(t1/t0)), or
            // equal per octave, log2(t1/t0).
            float Glare(float t0, float t1) => 10f * (1f / t0 - 1f / t1) + 5f * Mathf.Log(t1 / t0);
            float Octaves(float t0, float t1) => Mathf.Log(t1 / t0, 2f);
            void Spread(float share, float lo, float hi, Func<float, float, float> energy)
            {
                if (share <= 0f) return;
                // Level i covers the octave of angles round its texel, log2 from i - 0.5 to i + 0.5 in pixels; the first takes
                // everything finer, the last everything wider.
                lo = Mathf.Max(1e-3f, lo); hi = Mathf.Max(lo * 1.001f, hi);
                float total = energy(lo, hi);
                for (int i = 1; i <= levels; i++)
                {
                    float t0 = i == 1 ? lo : Mathf.Max(lo, Mathf.Pow(2f, i - 0.5f) / ppd);
                    float t1 = i == levels ? hi : Mathf.Min(hi, Mathf.Pow(2f, i + 0.5f) / ppd);
                    if (t1 > t0) w[i] += share * energy(t0, t1) / total;
                }
            }
            Spread(LensScatter, LensMinDeg, LensMaxDeg, Glare);
            Spread(air, AirMinDeg, AirMaxDeg, Octaves);
            return levels;
        }

        /// <summary>From the camera's hook (after the lighting's, so Kx is this camera's): run this frame, with the cap at
        /// CapCd in this camera's x, the air's share and the quality.</summary>
        public void Want(Camera cam, float kx, float air, bool low)
        {
            if (!cam) return;
            if (!_views.TryGetValue(cam, out var v)) _views[cam] = v = new View { Cam = cam };
            if (!Ready)
            {
                if (!_warned) { _warned = true; _log.LogWarning("Lens bloom: its shader is missing from the bundle; no bloom on the physical model."); }
                return;
            }
            v.Want = Time.frameCount;
            v.Cap = Mathf.Min(60000f, Mathf.Max(1f, CapCd * Mathf.PI / 6400f * kx));
            v.Air = Mathf.Max(0f, air);
            v.Low = low;
        }

        private void PreRender(Camera cam)
        {
            if (!cam || !_views.TryGetValue(cam, out var v) || v.Attached || v.Want != Time.frameCount) return;
            if (v.Cb == null) v.Cb = new CommandBuffer { name = "GraphicsOverhaul lens bloom" };
            Record(v, cam);
            PassOrder.Place(cam, CameraEvent.AfterForwardAlpha, v.Cb, PassOrder.Rank.Bloom);
            v.Attached = true;
        }

        private void PostRender(Camera cam)
        {
            if (cam && _views.TryGetValue(cam, out var v)) Detach(v);
        }

        private static void Detach(View v)
        {
            if (!v.Attached) return;
            PassOrder.Remove(v.Cam, CameraEvent.AfterForwardAlpha, v.Cb);
            v.Attached = false;
        }

        private Material Mat()
        {
            if (!_mat) _mat = new Material(_sky.LensBloomShader) { hideFlags = HideFlags.HideAndDontSave, name = "GraphicsOverhaul lens bloom" };
            return _mat;
        }

        private void Record(View v, Camera cam)
        {
            var cb = v.Cb;
            var mat = Mat();
            cb.Clear();
            int w0 = cam.pixelWidth, h0 = cam.pixelHeight;
            v.Levels = Weights(h0, cam.fieldOfView, v.Air, v.Weights);
            float total = 0f;
            for (int i = 1; i <= v.Levels; i++) total += v.Weights[i];
            int n = v.Levels;
            var sizes = new Vector2Int[n + 1];
            sizes[0] = new Vector2Int(w0, h0);
            for (int i = 1; i <= n; i++) sizes[i] = new Vector2Int(Mathf.Max(1, (sizes[i - 1].x + 1) / 2), Mathf.Max(1, (sizes[i - 1].y + 1) / 2));

            cb.GetTemporaryRT(IdCopy, -1, -1, 0, FilterMode.Point, RenderTextureFormat.ARGBHalf);
            cb.Blit(BuiltinRenderTextureType.CameraTarget, IdCopy);
            cb.SetGlobalTexture(IdFrame, IdCopy);
            for (int i = 1; i <= n; i++)
            {
                cb.GetTemporaryRT(IdDown[i], sizes[i].x, sizes[i].y, 0, FilterMode.Bilinear, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
                cb.GetTemporaryRT(IdUp[i], sizes[i].x, sizes[i].y, 0, FilterMode.Bilinear, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
            }
            // Down: the frame to level 1, then level to level.
            cb.SetGlobalVector(IdParams, new Vector4(v.Cap, total, v.Low ? -1f : 0f, 0f));
            cb.SetGlobalVector(IdSize, new Vector4(sizes[0].x, sizes[0].y, sizes[1].x, sizes[1].y));
            cb.SetRenderTarget(IdDown[1]);
            cb.DrawProcedural(Matrix4x4.identity, mat, 0, MeshTopology.Triangles, 3);
            for (int i = 2; i <= n; i++)
            {
                cb.SetGlobalTexture(IdSrc, IdDown[i - 1]);
                cb.SetGlobalVector(IdSize, new Vector4(sizes[i - 1].x, sizes[i - 1].y, sizes[i].x, sizes[i].y));
                cb.SetRenderTarget(IdDown[i]);
                cb.DrawProcedural(Matrix4x4.identity, mat, 1, MeshTopology.Triangles, 3);
            }
            // Up: the widest level's share alone, then each level's share plus the sum below.
            for (int i = n; i >= 1; i--)
            {
                cb.SetGlobalTexture(IdMip, IdDown[i]);
                if (i < n) cb.SetGlobalTexture(IdSrc, IdUp[i + 1]);
                var src = i < n ? sizes[i + 1] : sizes[i];
                cb.SetGlobalVector(IdSize, new Vector4(src.x, src.y, sizes[i].x, sizes[i].y));
                cb.SetGlobalVector(IdParams, new Vector4(v.Cap, total, v.Weights[i], i < n ? 1f : 0f));
                cb.SetRenderTarget(IdUp[i]);
                cb.DrawProcedural(Matrix4x4.identity, mat, 2, MeshTopology.Triangles, 3);
            }
            // The composite: the frame's change only.
            cb.SetGlobalTexture(IdSrc, IdUp[1]);
            cb.SetGlobalVector(IdSize, new Vector4(sizes[1].x, sizes[1].y, sizes[0].x, sizes[0].y));
            cb.SetGlobalVector(IdParams, new Vector4(v.Cap, total, 0f, 0f));
            if (Dumping)
            {
                if (!v.DumpX || v.DumpX.width != w0 || v.DumpX.height != h0) { Release(ref v.DumpX); v.DumpX = Dump(w0, h0, "x"); }
                if (!v.DumpHalo || v.DumpHalo.width != w0 || v.DumpHalo.height != h0) { Release(ref v.DumpHalo); v.DumpHalo = Dump(w0, h0, "halo"); }
                cb.SetRenderTarget(v.DumpX);
                cb.DrawProcedural(Matrix4x4.identity, mat, 4, MeshTopology.Triangles, 3);
                cb.SetRenderTarget(v.DumpHalo);
                cb.DrawProcedural(Matrix4x4.identity, mat, 5, MeshTopology.Triangles, 3);
            }
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);
            cb.DrawProcedural(Matrix4x4.identity, mat, 3, MeshTopology.Triangles, 3);
            for (int i = 1; i <= n; i++) { cb.ReleaseTemporaryRT(IdDown[i]); cb.ReleaseTemporaryRT(IdUp[i]); }
            cb.ReleaseTemporaryRT(IdCopy);
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);
        }

        private static RenderTexture Dump(int w, int h, string what)
        {
            var rt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear) { name = "GraphicsOverhaul lens bloom dump " + what };
            rt.Create();
            return rt;
        }

        private static void Release(ref RenderTexture rt)
        {
            if (rt) { rt.Release(); UnityEngine.Object.Destroy(rt); }
            rt = null;
        }

        public void Update()
        {
            List<Camera> gone = null;
            foreach (var kv in _views) if (!kv.Key) (gone ??= new List<Camera>()).Add(kv.Key);
            if (gone != null) foreach (var c in gone) { Free(_views[c]); _views.Remove(c); }
        }

        private static void Free(View v)
        {
            Detach(v);
            v.Cb?.Release();
            Release(ref v.DumpX);
            Release(ref v.DumpHalo);
        }

        public void Dispose()
        {
            Camera.onPreRender -= PreRender;
            Camera.onPostRender -= PostRender;
            foreach (var v in _views.Values) Free(v);
            _views.Clear();
            if (_mat) UnityEngine.Object.Destroy(_mat);
        }
    }
}
