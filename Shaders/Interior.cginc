// Graphics Overhaul: the interior and tunnel probes (the lighting plan's step 6, first slice; D72: interiors lit through their
// windows, tunnels from their ends, with no flat ambient). InteriorLight.cs places a small grid of probes round a camera
// that's indoors or under cover; each probe draws, once, a cube of what's round it (InteriorCapture.shader: the opaque
// meshes within reach, glass and other see-through things left out), and InteriorProbes.compute reduces that cube to 384
// bins (6 faces x 8 x 8): the share of each bin where nothing opaque is hit (the sky through the windows, doors or the
// tunnel's ends), and what's hit there (its albedo, normal and distance). Every frame the same compute relights each probe
// from the sky as it is now: the incoming light as spherical harmonics (L2, in the compose's units: a white card facing n
// under radiance r has x = the integral of r cos), the sky's set (the sky through the openings, and its light off what the
// probe sees) and the sun's (the sun's light off it, with its own shadow map of the same meshes), kept apart so a camera
// whose sun the game hides (a road tunnel) drops it. A hit out in the open (the height field at the hit says so: a street
// through a window) is lit as outdoors; one under cover takes the room's own light, the probe's from its last frame.
//
// The probes sit on the bake's interior lattice (r7-bake.md 1.2, Bake/BakeFormat.cs: 2 m from the world origin, so lattice
// index = position / 2 and the brick is index / 4), and the reduce also writes the bake's sky-visibility layer V (the
// orthonormal SH of the directions above the horizon that escape), so baked bricks can later fill the same probes.
//
// This file: the faces' layout (the capture, the reduce and the read agree on it), the SH basis, and the compose's read: the
// 8 probes round a point, trilinear, each weighted as DDGI does (toward the normal; Chebyshev on the probe's distance
// moments toward the point, bilinear between bins, so a probe on the far side of a wall adds nothing), giving the radiance arriving at
// the point as L2 SH (GO_InteriorRad): from it the irradiance on a card facing n and what a mirror along the reflected ray
// shows (the reflections' room light where the roof hides the sky). GO_InteriorPixel is the compose's whole read at a pixel,
// with its gates and weight; GO_AmbientPixel gives a later pass (the SSGI) the same ambient, the probes' part as a packed SH
// in Unity's form. A compute that includes this defines GO_I_NO_PIXEL (no SkyVis.cginc), or GO_I_NO_READ (the layout only).

#ifndef GO_INTERIOR_INCLUDED
#define GO_INTERIOR_INCLUDED

#define GO_I_BINS 384
#define GO_I_SH 27

// The faces: forward, right, up. A face's texel row 0 is its up edge (NDC y +1, D3D's top row).
static const float3 GO_IF[6] = { float3(1, 0, 0), float3(-1, 0, 0), float3(0, 1, 0), float3(0, -1, 0), float3(0, 0, 1), float3(0, 0, -1) };
static const float3 GO_IR[6] = { float3(0, 0, -1), float3(0, 0, 1), float3(1, 0, 0), float3(1, 0, 0), float3(1, 0, 0), float3(-1, 0, 0) };
static const float3 GO_IU[6] = { float3(0, 1, 0), float3(0, 1, 0), float3(0, 0, -1), float3(0, 0, 1), float3(0, 1, 0), float3(0, 1, 0) };

/// The bin (0 to 383) a direction falls in.
int GO_IBin(float3 d)
{
    float3 a = abs(d);
    int f = a.x >= a.y && a.x >= a.z ? (d.x > 0 ? 0 : 1) : a.y >= a.z ? (d.y > 0 ? 2 : 3) : (d.z > 0 ? 4 : 5);
    float fz = max(dot(d, GO_IF[f]), 1e-6);
    float x = dot(d, GO_IR[f]) / fz, y = dot(d, GO_IU[f]) / fz;
    int i = clamp((int)floor((x + 1) * 4), 0, 7), j = clamp((int)floor((1 - y) * 4), 0, 7);
    return f * 64 + j * 8 + i;
}

/// The direction through a point of a face, x and y in -1 to 1 (y +1 at the face's top row).
float3 GO_IFaceDir(int f, float x, float y) { return normalize(GO_IF[f] + x * GO_IR[f] + y * GO_IU[f]); }

// The real SH basis, L2, in Unity's order (1, y, z, x, xy, yz, 3z^2 - 1, xz, x^2 - y^2), with its constants.
void GO_ISHBasis(float3 d, out float b[9])
{
    b[0] = 0.282095;
    b[1] = 0.488603 * d.y; b[2] = 0.488603 * d.z; b[3] = 0.488603 * d.x;
    b[4] = 1.092548 * d.x * d.y; b[5] = 1.092548 * d.y * d.z; b[6] = 0.315392 * (3 * d.z * d.z - 1);
    b[7] = 1.092548 * d.x * d.z; b[8] = 0.546274 * (d.x * d.x - d.y * d.y);
}

// The clamped cosine's bands (Ramamoorthi and Hanrahan): pi, 2 pi / 3, pi / 4.
static const float GO_IA[9] = { 3.14159265, 2.0943951, 2.0943951, 2.0943951, 0.78539816, 0.78539816, 0.78539816, 0.78539816, 0.78539816 };

#ifndef GO_I_NO_READ

StructuredBuffer<float4> _GOISH;        // per slot 27: the sky set's 9 coefficients (rgb), the sun set's, then the camera's mix (the
                                        // sky set x its sky share + the sun set x its sun share, as of its last frame): radiance
StructuredBuffer<float2> _GOIMoments;   // per slot 384: the bin's mean distance and mean square (a miss counts as the reach)
StructuredBuffer<float4> _GOISlot;      // per slot: its lattice point (x, y, z) and its fade-in (0 not ready, 1 ready)
StructuredBuffer<float4> _GOIInfo;      // per slot: valid (1: not inside a wall), the open share, the open share overhead, the backface share
float4 _GOIOn;       // x 1 when bound, y the strength, z debug, w 1: the reflections' texture is bound
float4 _GOIGrid;     // xyz lattice point 0 in the world, w the spacing across (m)
float4 _GOIDims;     // xyz the grid's size in probes (slots wrap on it), w the spacing up (m)
float4 _GOIScale;    // x the mix's scale (the camera's exposure ratio), y 1: the probes judge what's open where they cover a point, z the normal bias, w the view bias (m)
float4 _GOIBoxMin;   // xyz the outermost probes' low corner, w how far past them the read reaches, fading out (m)
float4 _GOIBoxMax;   // xyz their high corner
float4 _GOIRefl;     // x the reflections' strength, y 1: the leak test on, z the coverage that counts as whole, w the leak test's power

/// A probe's distance moments toward a direction (mean, mean square): bilinear between the centres of the bins of the face the
/// direction falls on (clamped at the face's edges), so the mean grows smoothly along a floor or wall seen at a grazing angle
/// as DDGI's filtered maps do; a bin's flat value fails the far part of every grazing bin.
float2 GO_IMoments(int slot, float3 d)
{
    float3 a = abs(d);
    int f = a.x >= a.y && a.x >= a.z ? (d.x > 0 ? 0 : 1) : a.y >= a.z ? (d.y > 0 ? 2 : 3) : (d.z > 0 ? 4 : 5);
    float fz = max(dot(d, GO_IF[f]), 1e-6);
    float x = dot(d, GO_IR[f]) / fz, y = dot(d, GO_IU[f]) / fz;
    float u = clamp((x + 1) * 4 - 0.5, 0, 7), v = clamp((1 - y) * 4 - 0.5, 0, 7);
    int i0 = (int)u, j0 = (int)v;
    int i1 = min(i0 + 1, 7), j1 = min(j0 + 1, 7);
    float fu = u - i0, fv = v - j0;
    int b = slot * GO_I_BINS + f * 64;
    float2 m00 = _GOIMoments[b + j0 * 8 + i0], m10 = _GOIMoments[b + j0 * 8 + i1];
    float2 m01 = _GOIMoments[b + j1 * 8 + i0], m11 = _GOIMoments[b + j1 * 8 + i1];
    return lerp(lerp(m00, m10, fu), lerp(m01, m11, fu), fv);
}

/// The probes' light at a world point w with unit normal n (toEye: the unit vector to the camera), blended from the 8 round
/// it: rad, the radiance arriving there as L2 SH (rgb, the orthonormal basis in Unity's order as GO_ISHBasis; the sky set and
/// the sun set at the camera's scales). Returns how much the probes cover the point (0 to 1): 0 where no probe is ready,
/// where every probe round it is behind a wall, or far past the grid. Past the outermost probes the nearest ones are used
/// (the lookup clamped to the grid, the distance test from the point itself), so a hall longer than the grid keeps the light
/// of its end that the probes see. openP: how open the probes round the point are overhead, blended as their light is (1 where
/// none counts).
float GO_InteriorRad(float3 w, float3 n, float3 toEye, out float3 rad[9], out float openP)
{
    [unroll] for (int i0 = 0; i0 < 9; i0++) rad[i0] = 0;
    openP = 1;
    if (_GOIOn.x < 0.5) return 0;
    float3 o = max(_GOIBoxMin.xyz - w, w - _GOIBoxMax.xyz);
    float past = max(0, max(o.x, max(o.y, o.z)));   // how far past the outermost probes
    float boxW = saturate(1 - past / max(_GOIBoxMin.w, 1e-3));
    if (boxW <= 0) return 0;
    float3 S = float3(_GOIGrid.w, _GOIDims.w, _GOIGrid.w);
    float3 p = w + n * _GOIScale.z + toEye * _GOIScale.w;
    float3 g = (clamp(p, _GOIBoxMin.xyz, _GOIBoxMax.xyz) - _GOIGrid.xyz) / S;
    int3 c0 = (int3)floor(g);
    float3 f = g - (float3)c0;
    int3 dims = (int3)_GOIDims.xyz;
    float wsum = 0, cover = 0, op = 0;
    [loop] for (int k = 0; k < 8; k++)
    {
        int3 off = int3(k & 1, (k >> 1) & 1, k >> 2);
        int3 c = c0 + off;
        // The slot: the lattice point wrapped on the grid, in exact integers (made positive first: lattice points within
        // 65536 grid sizes of the origin, far past any world).
        uint3 m = (uint3)(c + dims * 65536) % (uint3)dims;
        int slot = (int)(m.x + (uint)dims.x * (m.y + (uint)dims.y * m.z));
        float4 sl = _GOISlot[slot];
        if (any(abs(sl.xyz - (float3)c) > 0.5) || sl.w <= 0) continue;
        float4 info = _GOIInfo[slot];
        if (info.x < 0.5) continue;
        float3 pp = _GOIGrid.xyz + (float3)c * S;
        float3 tri = lerp(1 - f, f, (float3)off);
        float trilinear = tri.x * tri.y * tri.z;
        // Toward the normal: a probe behind the surface counts less (DDGI's wrap).
        float3 toP = pp - w;
        float dl = length(toP);
        float wd = dl > 1e-4 ? (dot(toP / dl, n) + 1) * 0.5 : 1;
        float wt = wd * wd + 0.2;
        // Chebyshev: how likely the probe sees the point, from its distance moments toward it (to a power: DDGI's 3 is too
        // sharp for 384 bins; 1 still drops a wall's far side, whose variance is tiny).
        float3 fromP = p - pp;
        float r = length(fromP);
        if (_GOIRefl.y > 0.5 && r > 1e-3)
        {
            float2 mo = GO_IMoments(slot, fromP / r);
            if (r > mo.x)
            {
                float var = max(abs(mo.y - mo.x * mo.x), 0.01);
                float dd = r - mo.x;
                float ch = var / (var + dd * dd);
                wt *= pow(ch, max(_GOIRefl.w, 0.5));
            }
        }
        cover += trilinear * min(wt, 1) * sl.w;   // before the crush: what the point's coverage is judged by
        wt = max(wt, 1e-6);
        if (wt < 0.2) wt *= wt * wt / 0.04;   // DDGI: tiny weights crushed, so the blend leans on the probes that see it
        wt *= trilinear * sl.w;
        if (wt < 1e-7) continue;   // crushed away: its coefficients aren't worth the reads
        // The camera's mix of the sky set and the sun set (9 reads, not 18: the read's main cost).
        int so = slot * GO_I_SH + 18;
        [unroll] for (int j = 0; j < 9; j++) rad[j] += wt * _GOISH[so + j].rgb;
        op += wt * info.z;
        wsum += wt;
    }
    if (wsum <= 1e-10)
    {
        [unroll] for (int i1 = 0; i1 < 9; i1++) rad[i1] = 0;
        return 0;
    }
    float inv = _GOIScale.x / wsum;
    [unroll] for (int i2 = 0; i2 < 9; i2++) rad[i2] *= inv;
    openP = saturate(op / wsum);
    return boxW * saturate(cover / max(_GOIRefl.z, 1e-3));
}

float GO_InteriorRad(float3 w, float3 n, float3 toEye, out float3 rad[9]) { float o; return GO_InteriorRad(w, n, toEye, rad, o); }

/// A white card facing n under the radiance rad: its irradiance, in x (the compose's sky term).
float3 GO_IIrradiance(float3 rad[9], float3 n)
{
    float b[9];
    GO_ISHBasis(n, b);
    float3 e = 0;
    [unroll] for (int i = 0; i < 9; i++) e += rad[i] * (b[i] * GO_IA[i]);
    return max(0, e);
}

/// What a mirror shows along R under the radiance rad, in x: pi x the radiance along R (the reflections' room light).
float3 GO_IMirror(float3 rad[9], float3 R)
{
    float b[9];
    GO_ISHBasis(R, b);
    float3 e = 0;
    [unroll] for (int i = 0; i < 9; i++) e += rad[i] * b[i];
    return max(0, e) * 3.14159265;
}

/// The compose's read at a world point: E the irradiance on a card facing n, env what a mirror along R shows (both in x).
/// Returns the coverage, as GO_InteriorRad.
float GO_InteriorAt(float3 w, float3 n, float3 toEye, float3 R, out float3 E, out float3 env)
{
    float3 rad[9];
    float c = GO_InteriorRad(w, n, toEye, rad);
    E = GO_IIrradiance(rad, n);
    env = GO_IMirror(rad, R);
    return c;
}

/// An irradiance SH in Unity's packing, as unity_SHAr to unity_SHC and the compose's _GOLinSH* are: a card facing n gets, per
/// channel, dot(Ar, float4(n, 1)) + dot(Br, n.xyzz * n.yzzx) + C * (n.x^2 - n.y^2) (GO_AmbientEval). Ar.w + Br.z / 3 is the
/// true band 0 and Ar.xyz band 1, as for the sky's.
struct GO_AmbientSH { float4 Ar, Ag, Ab, Br, Bg, Bb, C; };

/// The radiance rad as the card's irradiance polynomial in Unity's packing: coefficient i is the clamped cosine's band x the
/// basis constant x rad[i] (Y6 = 0.315392 (3z^2 - 1) puts -u6 in the constant and 3 u6 on z^2).
GO_AmbientSH GO_IPack(float3 rad[9])
{
    float3 u0 = rad[0] * (3.14159265 * 0.282095);
    float3 u1 = rad[1] * (2.0943951 * 0.488603), u2 = rad[2] * (2.0943951 * 0.488603), u3 = rad[3] * (2.0943951 * 0.488603);
    float3 u4 = rad[4] * (0.78539816 * 1.092548), u5 = rad[5] * (0.78539816 * 1.092548), u6 = rad[6] * (0.78539816 * 0.315392);
    float3 u7 = rad[7] * (0.78539816 * 1.092548), u8 = rad[8] * (0.78539816 * 0.546274);
    GO_AmbientSH s;
    s.Ar = float4(u3.r, u1.r, u2.r, u0.r - u6.r);
    s.Ag = float4(u3.g, u1.g, u2.g, u0.g - u6.g);
    s.Ab = float4(u3.b, u1.b, u2.b, u0.b - u6.b);
    s.Br = float4(u4.r, u5.r, 3 * u6.r, u7.r);
    s.Bg = float4(u4.g, u5.g, 3 * u6.g, u7.g);
    s.Bb = float4(u4.b, u5.b, 3 * u6.b, u7.b);
    s.C = float4(u8, 0);
    return s;
}

/// A card facing n (unit) under a packed SH: as the compose's SH() and the game's ShadeSH9, without the clamp.
float3 GO_AmbientEval(GO_AmbientSH s, float3 n)
{
    float4 n4 = float4(n, 1);
    float3 r = float3(dot(s.Ar, n4), dot(s.Ag, n4), dot(s.Ab, n4));
    float4 vB = n.xyzz * n.yzzx;
    r += float3(dot(s.Br, vB), dot(s.Bg, vB), dot(s.Bb, vB));
    r += s.C.rgb * (n.x * n.x - n.y * n.y);
    return r;
}

#ifndef GO_I_NO_PIXEL
#include "SkyVis.cginc"   // a pixel's world position and the sky's open share there (guarded: a pass that has it is fine)

/// The probes' part of the compose's ambient at a pixel (p as SV_Position gives it, raw its depth, n its unit world normal;
/// vis and open the height field's visibility and open share there as GO_SkyVisPixel gives them): returns the weight the
/// compose adds their light with, on top of vis x the sky's SH: their coverage x the covered share (1 - open) x the strength;
/// 0 where they aren't bound or the point is open. rad: their radiance there (GO_InteriorRad); w the pixel's world position
/// and toEye the unit vector from it to the camera (set only when the probes are bound).
/// Where the probes cover the point (_GOIScale.y on), they judge what's open, not the field: open becomes the probes' own
/// overhead open share, blended in by their coverage, and vis is scaled down with it (the field's sky goes where the probes
/// say the point is under cover). The field's 2 m texels straddle a room's walls: a ceiling or wall next to a window wall
/// read part of the open ground outside (the house's white ceiling corner and sky-coloured wall strip, owner 2026-12-16), and
/// a road tunnel under a river read the water as open sky. A point the probes can't see (outside, past a wall) keeps the
/// field's answer.
float GO_InteriorPixel(int2 p, float raw, float3 n, inout float vis, inout float open, out float3 rad[9], out float3 w, out float3 toEye)
{
    [unroll] for (int i = 0; i < 9; i++) rad[i] = 0;
    w = 0;
    toEye = float3(0, 1, 0);
    if (_GOIOn.x < 0.5 || _GOSkyVisOn.x < 0.5) return 0;
    bool judge = _GOIScale.y > 0.5;
    if (!judge && open >= 0.999) return 0;
    w = GO_SkyVisWorld(p, raw);
    toEye = normalize(_GOSkyVisCam.xyz - w);
    float openP;
    float c = GO_InteriorRad(w, n, toEye, rad, openP);
    if (judge && c > 0)
    {
        float k = c * saturate(_GOIOn.y);
        float open2 = lerp(open, min(open, openP), k);
        vis *= open > 1e-4 ? open2 / open : 1;
        open = open2;
    }
    return c * (1 - open) * saturate(_GOIOn.y);
}

/// For a pass after the compose that needs the ambient the compose gave a pixel (the SSGI, to take it out where it puts its
/// own): that ambient, before albedo, material occlusion and AO, is
///     vis x max(0, the sky's SH at n (the camera's _GOLinSH*))  +  the returned weight x max(0, GO_AmbientEval(sh, n))
/// in the compose's units (both clamped at 0 as the compose clamps them, where L2 rings below 0). Same inputs and the same gates as the compose's read; valid from the compose (BeforeReflections)
/// until the linear encode (AfterLighting, rank 20) unbinds the probes. Returns 0 (and vis as the height field's alone)
/// where the probes aren't bound.
float GO_AmbientPixel(int2 p, float raw, float3 n, out float vis, out GO_AmbientSH sh)
{
    float open;
    vis = GO_SkyVisPixel(p, raw, n, open);
    float3 rad[9], w, toEye;
    float k = GO_InteriorPixel(p, raw, n, vis, open, rad, w, toEye);
    sh = GO_IPack(rad);
    return k;
}
#endif

#endif
#endif
