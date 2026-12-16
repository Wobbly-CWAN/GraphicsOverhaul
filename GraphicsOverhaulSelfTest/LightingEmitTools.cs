// Graphics Overhaul self-test, light-emit's tools: the lens bloom's dumps read back (the frame undone to light x, and the halo),
// an emitter class's pixels found by muting it, and the halo against the light round them.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private sealed class EmitFrame
        {
            public int W, H;
            public Color[] X, Halo;   // x as the bloom read it (capped), and the halo it added, per pixel (row 0 at the bottom)
            public float Kx, Cap, W0; // the camera's x per (lux / 6400), the cap, the shares' total
            public float Lum(int i) => 0.2126f * X[i].r + 0.7152f * X[i].g + 0.0722f * X[i].b;
            public float HaloLum(int i) => 0.2126f * Halo[i].r + 0.7152f * Halo[i].g + 0.0722f * Halo[i].b;
            public float Max(int i) => Mathf.Max(X[i].r, Mathf.Max(X[i].g, X[i].b));
            /// <summary>x to cd/m2 on this camera: a Lambertian surface of luminance L shows x = pi L / 6400 x Kx.</summary>
            public float Cd(float x) => Kx > 0f ? x * 6400f / (Mathf.PI * Kx) : float.NaN;
        }

        private object EmitBloom() => ModField("_bloom");
        private object EmitLens() { var b = EmitBloom(); return b?.GetType().GetField("Lens").GetValue(b); }

        private static Color[] EmitRead(RenderTexture rt)
        {
            if (!rt) return null;
            var was = RenderTexture.active;
            RenderTexture.active = rt;
            var t = new Texture2D(rt.width, rt.height, TextureFormat.RGBAFloat, false, true);
            t.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            RenderTexture.active = was;
            var px = t.GetPixels();
            UnityEngine.Object.Destroy(t);
            return px;
        }

        /// <summary>One dump of player 1's view: the frame as the lens bloom undid it, and the halo.</summary>
        private IEnumerator EmitGrab(Action<EmitFrame> got)
        {
            var lens = EmitLens();
            var cam = ModCameras1();
            if (lens == null || !cam) { got(null); yield break; }
            var lt = lens.GetType();
            lt.GetField("Dumping").SetValue(lens, true);
            yield return Frames(4);
            lt.GetField("Dumping").SetValue(lens, false);
            var d = ((RenderTexture X, RenderTexture Halo))lt.GetMethod("DumpOf").Invoke(lens, new object[] { cam });
            var last = ((int Levels, float[] Weights, float Cap))lt.GetMethod("LastOf").Invoke(lens, new object[] { cam });
            if (!d.X || !d.Halo) { got(null); yield break; }
            var f = new EmitFrame { W = d.X.width, H = d.X.height, X = EmitRead(d.X), Halo = EmitRead(d.Halo), Cap = last.Cap };
            f.W0 = last.Weights == null ? 0f : last.Weights.Skip(1).Take(last.Levels).Sum();
            f.Kx = (float)_light1d.GetType().GetProperty("Kx").GetValue(_light1d);
            got(f);
        }

        private static Camera ModCameras1() => ModdingToolkit.ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;

        /// <summary>The pixels a muted class held: x fell by over half and by over 0.05 when it was muted, in both frames with
        /// it on, which agree there within a fifth (the antialiasing's jitter moves small bright things between frames: light-emit
        /// a's small classes were the Christmas strings' edges).</summary>
        private static List<int> EmitMask(EmitFrame on, EmitFrame on2, EmitFrame muted)
        {
            var m = new List<int>();
            if (on == null || on2 == null || muted == null || on.X.Length != muted.X.Length || on2.X.Length != on.X.Length) return m;
            for (int i = 0; i < on.X.Length; i++)
            {
                float a = on.Lum(i), a2 = on2.Lum(i), b = muted.Lum(i);
                if (a - b > 0.05f && a - b > 0.5f * a && a2 - b > 0.5f * a2 && Mathf.Abs(a - a2) < 0.2f * Mathf.Max(a, a2)) m.Add(i);
            }
            return m;
        }

        private static float Pct(List<float> v, float p) { if (v.Count == 0) return float.NaN; v.Sort(); return v[Mathf.Clamp((int)(p * (v.Count - 1)), 0, v.Count - 1)]; }

        /// <summary>The ring round a mask (within r1..r2 pixels, a square ring, outside every pixel of the mask and of `exclude`):
        /// its pixels' own light and the halo there.</summary>
        private static List<int> EmitRing(EmitFrame f, List<int> mask, int r1, int r2, HashSet<int> exclude = null)
        {
            var inMask = new HashSet<int>(mask);
            var ring = new HashSet<int>();
            foreach (int i in mask)
            {
                int x0 = i % f.W, y0 = i / f.W;
                for (int dy = -r2; dy <= r2; dy += 2)
                    for (int dx = -r2; dx <= r2; dx += 2)
                    {
                        if (Mathf.Max(Mathf.Abs(dx), Mathf.Abs(dy)) < r1) continue;
                        int x = x0 + dx, y = y0 + dy;
                        if (x < 0 || y < 0 || x >= f.W || y >= f.H) continue;
                        int k = y * f.W + x;
                        if (!inMask.Contains(k) && (exclude == null || !exclude.Contains(k))) ring.Add(k);
                    }
                if (ring.Count > 200000) break;
            }
            return ring.ToList();
        }

        /// <summary>How the bloom changes what the screen shows over some pixels: enc(x (1 - w) + halo) - enc(x), with the
        /// bloom's own encode (the curve, and its tail above the knee, as the camera ran it).</summary>
        private float EmitDelta(EmitFrame f, int i, Func<float, float> enc)
        {
            float x = f.Lum(i), h = f.HaloLum(i);
            return enc(x * (1f - f.W0) + h) - enc(x);
        }
    }
}
