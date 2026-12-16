using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaul
{
    /// <summary>One camera's wet reflections: a Hi-Z trace, a temporal resolve and a filter shaped like the GGX lobe (Wet.shader
    /// passes 10 to 17; WetSsr.cginc says how and why). Wetness.cs owns one per view and records it into the view's
    /// reflections buffer, after binding the view (SetView), the mask and the _GOWetSsr, _GOWetSsr2 and _GOWetTrace vectors.</summary>
    internal sealed class WetSsr
    {
        private const int PassHiZ0 = 10, PassHiZk = 11, PassTrace = 12, PassTemporal = 13, PassPyr = 14, PassV = 15, PassH = 16, PassComposite = 17;
        // The Hi-Z's levels (padded to a multiple of 2^HiZTop), and the filter's pyramids' (the shader binds this many).
        private const int HiZTop = 7, MaxY = 10, MaxX = 8;

        private RenderTexture _hiz, _h;
        private readonly RenderTexture[] _hist = new RenderTexture[2];
        private int _idx, _lastFrame = -1, _tw, _th;
        private bool _valid;
        private Vector3 _pos, _right, _up, _fwd;
        private float _tanX, _tanY;

        /// <summary>The filtered reflection at the trace's size: rgb the colour met x the confidence, a the confidence, -1 where
        /// nothing was traced (the self-test's).</summary>
        public RenderTexture Reflection => _h;

        /// <summary>Whether the history was used on the last frame recorded (the self-test's).</summary>
        public bool HistoryUsed { get; private set; }

        /// <summary>Whether this GPU can run it: copies between render textures and 32-bit integer targets (pairs of float4s
        /// packed as 8 halves; else the old path).</summary>
        public static bool Supported => SystemInfo.copyTextureSupport != CopyTextureSupport.None && SystemInfo.SupportsRenderTextureFormat(Packed);
        private const RenderTextureFormat Packed = RenderTextureFormat.ARGBInt;

        private static readonly int IdHiZ = Shader.PropertyToID("_GOSsrHiZ"), IdHiZSrc = Shader.PropertyToID("_GOSsrHiZSrc"),
            IdHiZInfo = Shader.PropertyToID("_GOSsrHiZInfo"), IdColor = Shader.PropertyToID("_GOSsrColor"), IdT = Shader.PropertyToID("_GOSsrT"),
            IdHist = Shader.PropertyToID("_GOSsrHist"), IdSrc = Shader.PropertyToID("_GOSsrSrc"), IdPyr = Shader.PropertyToID("_GOSsrPyr"),
            IdLobe = Shader.PropertyToID("_GOSsrLobe"), IdH = Shader.PropertyToID("_GOSsrH"), IdTemporal = Shader.PropertyToID("_GOSsrTemporal"),
            IdPrevCam = Shader.PropertyToID("_GOSsrPrevCam"), IdPrevRight = Shader.PropertyToID("_GOSsrPrevRight"),
            IdPrevUp = Shader.PropertyToID("_GOSsrPrevUp"), IdPrevFwd = Shader.PropertyToID("_GOSsrPrevFwd");
        private static readonly int[] IdHiZTmp = Ids("_GOSsrHiZTmp", HiZTop + 1), IdY = Ids("_GOSsrY", MaxY + 1), IdX = Ids("_GOSsrX", MaxX + 1);

        private static int[] Ids(string name, int n)
        {
            var ids = new int[n];
            for (int i = 0; i < n; i++) ids[i] = Shader.PropertyToID(name + i);
            return ids;
        }

        private static RenderTexture Rt(int w, int h, RenderTextureFormat f, string name, bool mips = false)
        {
            var rt = new RenderTexture(w, h, 0, f, RenderTextureReadWrite.Linear)
            {
                name = name, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave,
                useMipMap = mips, autoGenerateMips = false,
            };
            rt.Create();
            return rt;
        }

        private static void Drop(ref RenderTexture rt)
        {
            if (rt) { rt.Release(); Object.Destroy(rt); }
            rt = null;
        }

        public void Free()
        {
            Drop(ref _hiz);
            Drop(ref _h);
            for (int i = 0; i < 2; i++) Drop(ref _hist[i]);
            _valid = false;
        }

        private void Draw(CommandBuffer cb, Material mat, int pass) => cb.DrawProcedural(Matrix4x4.identity, mat, pass, MeshTopology.Triangles, 3);

        /// <summary>Records the passes. share: this frame's share of the history's blend; clip: the history's clip (sd); jump,
        /// turn: a camera move in a frame past these (m, degrees) starts the history afresh, as does a skipped frame.</summary>
        public void Record(CommandBuffer cb, Material mat, Camera cam, int w, int h, int scale, float share, float clip, float jump, float turn)
        {
            int tw = (w + scale - 1) / scale, th = (h + scale - 1) / scale;
            int pad = 1 << HiZTop, pw = (tw + pad - 1) / pad * pad, ph = (th + pad - 1) / pad * pad;
            if (!_h || _tw != tw || _th != th)
            {
                Free();
                _tw = tw;
                _th = th;
                _hiz = Rt(pw, ph, RenderTextureFormat.RFloat, "GraphicsOverhaul wet reflections Hi-Z", true);
                _h = Rt(tw, th, RenderTextureFormat.ARGBHalf, "GraphicsOverhaul wet reflections");
                for (int i = 0; i < 2; i++) _hist[i] = Rt(tw, th, Packed, "GraphicsOverhaul wet reflections history");
            }

            // 10, 11: the Hi-Z, each level drawn from the one below and copied into its mip.
            cb.GetTemporaryRT(IdHiZTmp[0], pw, ph, 0, FilterMode.Point, RenderTextureFormat.RFloat);
            cb.SetRenderTarget(IdHiZTmp[0]);
            Draw(cb, mat, PassHiZ0);
            cb.CopyTexture(IdHiZTmp[0], 0, 0, _hiz, 0, 0);
            for (int k = 1; k <= HiZTop; k++)
            {
                cb.GetTemporaryRT(IdHiZTmp[k], pw >> k, ph >> k, 0, FilterMode.Point, RenderTextureFormat.RFloat);
                cb.SetGlobalTexture(IdHiZSrc, IdHiZTmp[k - 1]);
                cb.SetRenderTarget(IdHiZTmp[k]);
                Draw(cb, mat, PassHiZk);
                cb.CopyTexture(IdHiZTmp[k], 0, 0, _hiz, 0, k);
                cb.ReleaseTemporaryRT(IdHiZTmp[k - 1]);
            }
            cb.ReleaseTemporaryRT(IdHiZTmp[HiZTop]);
            cb.SetGlobalTexture(IdHiZ, _hiz);
            cb.SetGlobalVector(IdHiZInfo, new Vector4(HiZTop, 0f, 0f, 0f));

            // 12: the trace, reading the lit frame (a copy: the camera's target can't be read where it's drawn); full size at
            // full-size traces, the trace's size at half.
            int cw = scale == 1 ? w : tw, ch = scale == 1 ? h : th;
            cb.GetTemporaryRT(IdColor, cw, ch, 0, FilterMode.Bilinear, RenderTextureFormat.ARGBHalf);
            cb.Blit(BuiltinRenderTextureType.CameraTarget, IdColor);
            cb.GetTemporaryRT(IdT, tw, th, 0, FilterMode.Point, Packed);
            cb.SetRenderTarget(IdT);
            Draw(cb, mat, PassTrace);
            cb.ReleaseTemporaryRT(IdColor);

            // 13: temporal. The history holds when this frame follows the last one recorded without a jump.
            var tr = cam.transform;
            var P = cam.projectionMatrix;
            Vector3 pos = tr.position, right = tr.right, up = tr.up, fwd = tr.forward;
            float tanX = 1f / P.m00, tanY = 1f / P.m11;
            bool valid = _valid && _lastFrame == Time.frameCount - 1 && (pos - _pos).sqrMagnitude < jump * jump
                         && Vector3.Angle(fwd, _fwd) < turn && Vector3.Angle(up, _up) < turn && Mathf.Abs(tanY - _tanY) < 0.02f * tanY
                         && Mathf.Abs(tanX - _tanX) < 0.02f * tanX;
            int cur = _idx, nxt = 1 - _idx;
            cb.SetGlobalVector(IdTemporal, new Vector4(share, valid ? 1f : 0f, clip, 0f));
            cb.SetGlobalVector(IdPrevCam, _pos);
            cb.SetGlobalVector(IdPrevRight, new Vector4(_right.x, _right.y, _right.z, _tanX));
            cb.SetGlobalVector(IdPrevUp, new Vector4(_up.x, _up.y, _up.z, _tanY));
            cb.SetGlobalVector(IdPrevFwd, new Vector4(_fwd.x, _fwd.y, _fwd.z, 0f));
            cb.SetGlobalTexture(IdHist, _hist[cur]);
            cb.SetRenderTarget(_hist[nxt]);
            Draw(cb, mat, PassTemporal);

            // 14, 15: the pyramid down the columns from the history, then the lobe down the columns. The levels past the top
            // the shader skips are bound to the top one, so nothing stale is.
            int ky = 0;
            while (ky < MaxY && (1 << ky) < th) ky++;
            cb.SetGlobalTexture(IdY[0], _hist[nxt]);
            int n = th;
            for (int k = 1; k <= ky; k++)
            {
                int nk = (n + 1) / 2;
                cb.GetTemporaryRT(IdY[k], tw, nk, 0, FilterMode.Point, Packed);
                cb.SetGlobalTexture(IdSrc, k == 1 ? (RenderTargetIdentifier)_hist[nxt] : IdY[k - 1]);
                cb.SetGlobalVector(IdPyr, new Vector4(0f, n, 0f, 0f));
                cb.SetRenderTarget(IdY[k]);
                Draw(cb, mat, PassPyr);
                n = nk;
            }
            for (int k = ky + 1; k <= MaxY; k++) cb.SetGlobalTexture(IdY[k], ky == 0 ? (RenderTargetIdentifier)_hist[nxt] : IdY[ky]);
            int kx = 0;
            while (kx < MaxX && (1 << kx) < tw) kx++;
            cb.SetGlobalVector(IdLobe, new Vector4(ky, kx, 0f, 0f));
            // Into last frame's history: read by the temporal pass above and written whole by the next frame's, it's free.
            cb.SetRenderTarget(_hist[cur]);
            Draw(cb, mat, PassV);
            cb.SetGlobalTexture(IdX[0], _hist[cur]);
            for (int k = 1; k <= ky; k++) cb.ReleaseTemporaryRT(IdY[k]);

            // 14, 16: the pyramid along the rows from the vertical sums, then the lobe along the rows into the reflection.
            n = tw;
            for (int k = 1; k <= kx; k++)
            {
                int nk = (n + 1) / 2;
                cb.GetTemporaryRT(IdX[k], nk, th, 0, FilterMode.Point, Packed);
                cb.SetGlobalTexture(IdSrc, k == 1 ? (RenderTargetIdentifier)_hist[cur] : IdX[k - 1]);
                cb.SetGlobalVector(IdPyr, new Vector4(1f, n, 0f, 0f));
                cb.SetRenderTarget(IdX[k]);
                Draw(cb, mat, PassPyr);
                n = nk;
            }
            for (int k = kx + 1; k <= MaxX; k++) cb.SetGlobalTexture(IdX[k], kx == 0 ? (RenderTargetIdentifier)_hist[cur] : IdX[kx]);
            cb.SetRenderTarget(_h);
            Draw(cb, mat, PassH);
            for (int k = 1; k <= kx; k++) cb.ReleaseTemporaryRT(IdX[k]);
            cb.ReleaseTemporaryRT(IdT);

            // 17: onto the camera's target.
            cb.SetGlobalTexture(IdH, _h);
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            Draw(cb, mat, PassComposite);

            HistoryUsed = valid;
            _idx = nxt;
            _valid = true;
            _lastFrame = Time.frameCount;
            _pos = pos; _right = right; _up = up; _fwd = fwd;
            _tanX = tanX; _tanY = tanY;
        }
    }
}
