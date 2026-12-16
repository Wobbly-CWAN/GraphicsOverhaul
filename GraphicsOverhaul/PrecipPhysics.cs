// Graphics Overhaul: what follows from the rain rate R (weather-design.md 3.2, "What follows from R"). Pure numbers, no game:
// the drops (Precip.cs) take their count, sizes, fall speeds, opacity and impacts from here, so nothing is tuned per scene.
//   Rain: Marshall-Palmer, N(D) = 8000 e^(-Lambda D) per m^3 per mm, Lambda = 4.1 R^-0.21 per mm; fall speed by size from Atlas,
//   v(D) = 9.65 - 10.3 e^(-0.6 D) m/s (valid from about 0.6 mm; clamped below).
//   Snow: Gunn-Marshall on the melted diameter, N0 = 3800 Rs^-0.87, Lambda = 2.55 Rs^-0.48 (Rs water equivalent, mm/h); a flake
//   is FlakeRatio times its melted diameter (aggregates of density about 0.06); its speed Locatelli-Hobbs, 0.8 D^0.16 m/s.
//   What a drawn drop stands for: each drawn drop is k real ones, so its opacity is k x the real one's (Garg and Nayar: a drop
//   crossing a pixel in a fraction of the exposure leaves that fraction of itself), capped, the rest left to the veil.
using UnityEngine;

namespace GraphicsOverhaul
{
    internal static class PrecipPhysics
    {
        /// <summary>Drops this size and up (mm) are drawn as streaks; smaller ones are only haze.</summary>
        public const float RainDmin = 1f;
        /// <summary>Flakes of this melted size and up (mm) are drawn (about 2.5 mm across).</summary>
        public const float SnowDmin = 1f;
        /// <summary>A flake's diameter over its melted diameter.</summary>
        public const float FlakeRatio = 2.5f;

        /// <summary>Marshall-Palmer's slope (per mm) at R mm/h.</summary>
        public static float RainLambda(float r) => 4.1f * Mathf.Pow(Mathf.Max(r, 0.01f), -0.21f);

        /// <summary>Gunn-Marshall's intercept (per m^3 per mm) and slope (per mm) at Rs mm/h water equivalent.</summary>
        public static float SnowN0(float rs) => 3800f * Mathf.Pow(Mathf.Max(rs, 0.01f), -0.87f);
        public static float SnowLambda(float rs) => 2.55f * Mathf.Pow(Mathf.Max(rs, 0.01f), -0.48f);

        /// <summary>Drops per m^3 of dmin mm and up: N0 / Lambda e^(-Lambda dmin).</summary>
        public static float Count(float n0, float lambda, float dmin) => n0 / lambda * Mathf.Exp(-lambda * dmin);

        public static float RainCount(float r) => r <= 0f ? 0f : Count(8000f, RainLambda(r), RainDmin);
        public static float SnowCount(float rs) => rs <= 0f ? 0f : Count(SnowN0(rs), SnowLambda(rs), SnowDmin);

        /// <summary>Atlas's terminal speed of a drop D mm across (m/s), clamped below its valid range.</summary>
        public static float Atlas(float d) => 9.65f - 10.3f * Mathf.Exp(-0.6f * Mathf.Max(d, 0.6f));

        /// <summary>A snowflake's speed (m/s) for its diameter (mm): Locatelli and Hobbs, aggregates.</summary>
        public static float FlakeSpeed(float df) => 0.8f * Mathf.Pow(Mathf.Max(df, 0.5f), 0.16f);

        /// <summary>The middle sizes (mm) of four equal-count groups of the drops dmin and up (the exponential's quartiles).</summary>
        public static void Groups(float lambda, float dmin, float[] d)
        {
            for (int g = 0; g < d.Length; g++)
            {
                float u = (g + 0.5f) / d.Length;
                d[g] = dmin - Mathf.Log(1f - u) / lambda;
            }
        }

        /// <summary>Impacts per m^2 per s of the drawn sizes: the count x the fall speed, over the four groups.</summary>
        public static float RainFlux(float r)
        {
            if (r <= 0f) return 0f;
            float lambda = RainLambda(r), n = RainCount(r), f = 0f;
            for (int g = 0; g < 4; g++)
            {
                float u = (g + 0.5f) / 4f;
                f += Atlas(RainDmin - Mathf.Log(1f - u) / lambda);
            }
            return n * f / 4f;
        }

        /// <summary>Rain's extinction (per m), every size: N0 pi/2 x 2 / Lambda^3 (geometric optics, efficiency 2); about 1.1 per
        /// km at 6 mm/h, 2.8 at 25.</summary>
        public static float RainExtinction(float r) => r <= 0f ? 0f : 8000f * Mathf.PI / 2f * 2f / Mathf.Pow(RainLambda(r), 3f) * 1e-6f;

        /// <summary>Falling snow's extinction (per m), every size, the flakes FlakeRatio times their melted size: about 5 per km
        /// at 1.2 mm/h, 11 at 5 (visibility 3/sigma: 600 m and 270 m).</summary>
        public static float SnowExtinction(float rs) =>
            rs <= 0f ? 0f : SnowN0(rs) * Mathf.PI / 2f * FlakeRatio * FlakeRatio * 2f / Mathf.Pow(SnowLambda(rs), 3f) * 1e-6f;

        /// <summary>A drop's cross-section (m^2) for its size (mm).</summary>
        public static float Area(float dmm) => Mathf.PI / 4f * dmm * dmm * 1e-6f;

        /// <summary>The 0-1 amount of the self-test's (today's scale: light rain 0.35 at 3 mm/h, 1 at 25) as R: the inverse of
        /// WeatherState.AmountFor.</summary>
        public static float RateForAmount(float a) => a <= 0f ? 0f : a <= 0.35f ? 3f * (a / 0.35f) * (a / 0.35f) : 3f + 22f * (a - 0.35f) / 0.65f;
    }
}
