// Graphics Overhaul sky: single scattering in an Earth-like atmosphere (Rayleigh, Mie, ozone), after Nishita and Hillaire.
// Shared by the lookup shader (SkyLut.shader) and the sky (Sky.shader). Units: metres; radiance in arbitrary linear units
// (the light colour passed in sets the scale; the sky shader maps it to the screen with an exposure).
#ifndef GO_SKY_COMMON
#define GO_SKY_COMMON

#define GO_PI 3.14159265

static const float GoEarthR = 6360e3;
static const float GoAtmoR = 6460e3;
static const float3 GoBetaR = float3(5.802e-6, 13.558e-6, 33.1e-6);   // Rayleigh scattering (= extinction)
static const float GoBetaM = 2.0e-6;                                    // Mie scattering (half the usual haze: a clear sky and a tighter glow round the sun)
static const float GoBetaMExt = 2.22e-6;                                // Mie extinction
float _GOMieScale;   // the weather's haze: 1 in clear air, up to 20 in thick fog (set by the mod from the game's fog distance)
static const float3 GoBetaO = float3(0.650e-6, 1.881e-6, 0.085e-6) * 2; // ozone absorption, doubled: bluer, more violet twilights (the cartoon look)
static const float GoHR = 8000;
static const float GoHM = 1200;
static const float GoViewHeight = 300;

// Sky-view lookup layout: 128 x 66. Rows 0-63: radiance by (azimuth from the sun, elevation). Row 64: single values
// (see GO_MISC_*), sampled at texel centres. Row 65: padding.
#define GO_LUT_W 128.0
#define GO_LUT_H 66.0
#define GO_LUT_ROWS 64.0
#define GO_MISC_SUN 0      // sunlight reaching cloud height (colour x intensity)
#define GO_MISC_MOON 1     // moonlight reaching cloud height
#define GO_MISC_HORIZON 2  // sky radiance just above the horizon, averaged over every azimuth
#define GO_MISC_AMBIENT 3  // sky radiance averaged over the upper hemisphere
#define GO_MISC_ZENITH 4   // sky radiance straight up
#define GO_MISC_HAZE 5     // the haze: sky radiance 14 degrees up, averaged over the half away from the sun (the sea line and the fog)

float2 GoRaySphere(float3 ro, float3 rd, float r)
{
    float b = dot(ro, rd);
    float c = dot(ro, ro) - r * r;
    float d = b * b - c;
    if (d < 0) return float2(1, -1);
    d = sqrt(d);
    return float2(-b - d, -b + d);
}

// Rayleigh, Mie and ozone densities at height h.
float3 GoDensities(float h)
{
    return float3(exp(-h / GoHR), exp(-h / GoHM), max(0, 1 - abs(h - 25000) / 15000));
}

float3 GoExtinction(float3 depth)
{
    return GoBetaR * depth.x + GoBetaMExt * _GOMieScale * depth.y + GoBetaO * depth.z;
}

// Integrated densities from p along dir to the top of the atmosphere. Steps grow quadratically: the air thins
// exponentially with height, and even steps band at low sun.
float3 GoDepthToTop(float3 p, float3 dir)
{
    float len = GoRaySphere(p, dir, GoAtmoR).y;
    const int N = 12;
    float3 sum = 0;
    [loop] for (int i = 0; i < N; i++)
    {
        float a = (float)i / N, b = (float)(i + 1) / N;
        a *= a; b *= b;
        sum += GoDensities(max(0, length(p + dir * (len * (a + b) * 0.5)) - GoEarthR)) * (len * (b - a));
    }
    return sum;
}

// A soft planet shadow: the lowest height a ray from p towards the light reaches, faded over +-1.5 km
// (a hard is-the-sun-below-the-horizon test bands at sunset).
float GoLightVisible(float3 p, float3 l)
{
    float b = dot(p, l);
    float r2 = dot(p, p);
    float minR = b < 0 ? sqrt(max(r2 - b * b, 0)) : sqrt(r2);
    return smoothstep(0, 1, saturate((minR - (GoEarthR - 1500)) / 3000));
}

// Light of the given colour reaching point p from direction dir.
float3 GoTransmitted(float3 p, float3 dir, float3 light)
{
    return light * exp(-GoExtinction(GoDepthToTop(p, dir))) * GoLightVisible(p, dir);
}

// Single-scattered radiance seen along rd from the viewer, lit from lightDir.
// Below the horizon the view is clamped to just above it: the game's ground or sea covers it, and a ray into the
// ground would come out black.
float3 GoScatter(float3 rd, float3 lightDir, float3 light, float g)
{
    rd = normalize(float3(rd.x, max(rd.y, 0.01), rd.z));
    float3 ro = float3(0, GoEarthR + GoViewHeight, 0);
    float tEnd = GoRaySphere(ro, rd, GoAtmoR).y;
    const int N = 32;
    float3 depthView = 0;
    float3 sumR = 0, sumM = 0;
    [loop] for (int i = 0; i < N; i++)
    {
        float a = (float)i / N, b = (float)(i + 1) / N;
        a *= a; b *= b;
        float3 p = ro + rd * (tEnd * (a + b) * 0.5);
        float3 d = GoDensities(max(0, length(p) - GoEarthR)) * (tEnd * (b - a));
        depthView += d * 0.5;
        float3 att = exp(-GoExtinction(depthView + GoDepthToTop(p, lightDir))) * GoLightVisible(p, lightDir);
        sumR += att * d.x;
        sumM += att * d.y;
        depthView += d * 0.5;
    }
    float mu = dot(rd, lightDir);
    float phaseR = 3.0 / (16.0 * GO_PI) * (1 + mu * mu);
    float g2 = g * g;
    float phaseM = 3.0 / (8.0 * GO_PI) * ((1 - g2) * (1 + mu * mu)) / ((2 + g2) * pow(max(1e-4, 1 + g2 - 2 * g * mu), 1.5));
    return light * (sumR * GoBetaR * phaseR + sumM * GoBetaM * _GOMieScale * phaseM);
}

// Lookup coordinates: u = azimuth from the sun / pi, v = 0.5 + 0.5 sign(e) sqrt(|e| / (pi/2)) (more rows near the horizon).
float2 GoLutUv(float3 view, float3 sunDir)
{
    float2 vh = view.xz;
    float2 sh = sunDir.xz;
    float lv = length(vh), ls = length(sh);
    float cosPhi = (lv > 1e-4 && ls > 1e-4) ? dot(vh / lv, sh / ls) : 1;
    float u = acos(clamp(cosPhi, -1, 1)) / GO_PI;
    float e = asin(clamp(view.y, -1, 1));
    float v = 0.5 + 0.5 * sign(e) * sqrt(abs(e) / (GO_PI * 0.5));
    return float2((u * (GO_LUT_W - 1) + 0.5) / GO_LUT_W, (v * (GO_LUT_ROWS - 1) + 0.5) / GO_LUT_H);
}

// How far into twilight the sun is: 1 with the sun 2 degrees down, 0 at 6 up and 10 down. The arch glows then, and the
// horizon stops fading into the haze so the arch reaches the sea line.
float GoTwilightWindow(float sunY)
{
    float w = saturate(1 - abs(degrees(asin(clamp(sunY, -1, 1))) + 2) / 8);
    return w * w * (3 - 2 * w);
}

float2 GoMiscUv(int index)
{
    return float2((index + 0.5) / GO_LUT_W, (GO_LUT_ROWS + 0.5) / GO_LUT_H);
}

#endif
