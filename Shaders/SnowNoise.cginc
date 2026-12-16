// Graphics Overhaul: the snow's surface noise (Snow.shader, SnowShell.shader). Gradient noise with analytic derivatives on
// an integer hash: no lattice in the bumps (value noise's derivative shows its grid) and no precision loss far from the
// origin (a sin() hash of world metres x 33 runs into the tens of thousands, where the GPU's sin breaks into stripes). Each
// octave fades as its wavelength shrinks under about 4 pixels of the surface's footprint (the long axis at grazing angles,
// through the geometric mean with the short one, so it doesn't blur sideways as much), and the slope it would have had goes
// into a variance the caller folds into roughness: far, grazing snow becomes a soft sheen, not noise.
#ifndef GO_SNOW_NOISE_INCLUDED
#define GO_SNOW_NOISE_INCLUDED

uint2 GO_Pcg2(uint2 v)
{
    v = v * 1664525u + 1013904223u;
    v.x += v.y * 1664525u; v.y += v.x * 1664525u;
    v ^= v >> 16u;
    v.x += v.y * 1664525u; v.y += v.x * 1664525u;
    v ^= v >> 16u;
    return v;
}

// 0 to 1 per integer cell.
float GO_Hash21(int2 c) { return (GO_Pcg2(asuint(c)).x & 0xFFFFFF) / 16777216.0; }
float3 GO_Hash23(int2 c, int salt)
{
    uint2 h = GO_Pcg2(asuint(c + int2(salt * 7919, salt * 104729)));
    uint h3 = GO_Pcg2(h).x;
    return float3(h.x & 0xFFFFFF, h.y & 0xFFFFFF, h3 & 0xFFFFFF) / 16777216.0;
}

float2 GO_Grad(int2 c)
{
    float a = (GO_Pcg2(asuint(c)).x & 0xFFFF) * (6.2831853 / 65536.0);
    return float2(cos(a), sin(a));
}

// Gradient noise: x the value (about -0.7 to 0.7), yz its derivative along x and y.
float3 GO_GNoise(float2 p)
{
    float2 i = floor(p), f = p - i;
    float2 u = f * f * f * (f * (f * 6 - 15) + 10);
    float2 du = 30 * f * f * (f * (f - 2) + 1);
    int2 c = (int2)i;
    float2 ga = GO_Grad(c), gb = GO_Grad(c + int2(1, 0)), gc = GO_Grad(c + int2(0, 1)), gd = GO_Grad(c + int2(1, 1));
    float va = dot(ga, f), vb = dot(gb, f - float2(1, 0)), vc = dot(gc, f - float2(0, 1)), vd = dot(gd, f - float2(1, 1));
    float k = va - vb - vc + vd;
    float v = va + u.x * (vb - va) + u.y * (vc - va) + u.x * u.y * k;
    float2 d = ga + u.x * (gb - ga) + u.y * (gc - ga) + u.x * u.y * (ga - gb - gc + gd) + du * (u.yx * k + float2(vb, vc) - va);
    return float3(v, d);
}

// A height field's sum so far: its height (m), its gradient (per m) and the slope variance faded out.
struct GOBumps { float h; float2 g; float var; };
GOBumps GO_BumpsZero() { GOBumps b; b.h = 0; b.g = 0; b.var = 0; return b; }

// One octave: amp metres high, freq (cycles per metre, per axis: an elongated octave stretches one), at xz. foot is the
// surface's footprint per pixel (m).
void GO_Octave(inout GOBumps b, float2 xz, float2 freq, float amp, float foot, float2 off)
{
    float fade = 1 - smoothstep(0.25, 0.5, foot * max(freq.x, freq.y));
    float3 n = GO_GNoise(xz * freq + off);
    b.h += amp * n.x * fade;
    b.g += amp * freq * n.yz * fade;
    float s = amp * max(freq.x, freq.y);
    b.var += (1 - fade * fade) * s * s * 0.5;
}

// The footprint to fade with: a pixel's size at the point (m) stretched by the grazing angle (cosine of the view against the
// surface's normal), through the geometric mean of the two axes.
float GO_Footprint(float pixel, float cosView) { return pixel * rsqrt(max(abs(cosView), 0.05)); }

#endif
