// Graphics Overhaul: the weather that's actually here, one set of numbers every effect reads (weather-design.md 3.2b).
// Step P0's form: today's values, read straight from the game's weather (WeatherFeature) with no inertia, so nothing looks
// different yet; the rain and snow amount formula that the drops, the wet ground and the fresh snow each kept a copy of lives
// here once. W2a replaces the inside: parameters with settle times on fixed ticks of the shared network clock, sweet spots
// and pulls per weather and mood, the gust layer, the rain rate R in mm/h. The readers stay.

using UnityEngine;

namespace GraphicsOverhaul
{
    internal sealed class WeatherState
    {
        private readonly WeatherFeature _weather;

        public WeatherState(WeatherFeature weather) { _weather = weather; }

        public bool Broken => _weather == null || _weather.Broken;

        /// <summary>How hard it rains or snows, 0 to 1 (light 0.35, heavy 1), from the game's intensity (0 none, 1 light,
        /// 2 heavy), wherever something falls.</summary>
        public float Amount
        {
            get
            {
                if (_weather == null) return 0f;
                float i = _weather.Intensity;
                return i <= 1f ? 0.35f * i : Mathf.Lerp(0.35f, 1f, i - 1f);
            }
        }

        /// <summary>How far into heavy it is, 0 (light or less) to 1.</summary>
        public float Heavy => _weather == null ? 0f : Mathf.Clamp01(_weather.Intensity - 1f);

        /// <summary>The storm, 0 to 1: the game's storm flag, let through by the clouds' storminess.</summary>
        public float Storm => _weather != null && _weather.GameStorm ? _weather.StormGate : 0f;

        /// <summary>What falls at a point (the game's rule per place: its weather volumes and the build's default).</summary>
        public Precip KindAt(Vector3 p) => _weather == null ? Precip.None : _weather.At(p);

        /// <summary>How hard it rains at a point, 0 to 1; indoors too (it rains outside).</summary>
        public float RainAt(Vector3 p) => KindAt(p) == Precip.Rain ? Amount : 0f;

        /// <summary>How hard it snows at a point, 0 to 1.</summary>
        public float SnowAt(Vector3 p) => KindAt(p) == Precip.Snow ? Amount : 0f;
    }
}
