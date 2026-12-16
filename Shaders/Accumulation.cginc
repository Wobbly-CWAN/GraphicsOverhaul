// Graphics Overhaul: what the ground holds at a point (Accumulation.cs and .compute; weather-design.md 3.3). The water and
// snow per 0.5 m texel of the field's top, kept over time; elsewhere (a balcony under a roof, a road under a bridge: a point
// away from the top) the open sky's levels, where the field says the sky reaches. Readers fall back to their old global
// levels where GO_AccReady() is false.
#ifndef GO_ACCUMULATION_INCLUDED
#define GO_ACCUMULATION_INCLUDED
#include "Occlusion.cginc"
#include "Porosity.cginc"

Texture2D<float4> _GOAccAtlas;   // r the water held (mm), g the snow (mm), b the static top (m), a the porosity
SamplerState go_acc_linear_clamp_sampler;
float4 _GOAccOn;     // x 1 when the state is current, y the open sky's water (mm), z its snow (mm), w the water in a hollow (mm)
float4 _GOAccLook;   // x the water that makes a surface fully wet (mm), y where standing water starts (mm), z where it's full, w the snow that covers (mm)
float4 _GOAccSoil;   // x the water a fully porous surface absorbs (mm): what's over it stands
float4 _GOAccGrid;   // x the atlas's side (texels), y a tile's side (texels), z a texel (m), w a tile's side (m)
float4 _GOAccOk[64]; // per atlas slot, four a vector: 1 when its state is current

bool GO_AccReady() { return _GOAccOn.x > 0.5 && GO_HasMap(); }

// The state and the porosity at a point, filtered, from its fine tile's slot; false where that tile isn't kept current.
bool GO_AccFetch(float2 xz, out float4 s, out float2 por)
{
    s = 0; por = 0;
    if (!GO_AccReady()) return false;
    float n = _GOAccGrid.y;
    int2 tile = (int2)floor(xz / _GOAccGrid.w);
    int2 idx = tile - 64 * (int2)floor((float2)tile / 64.0);
    float4 e = tex2Dlod(_GOOccIndex, float4((idx.x + 0.5) / 128.0, (idx.y + 0.5) / 64.0, 0, 0));
    if (e.x < 0 || any(abs(e.zw - (float2)tile) > 0.5)) return false;
    int id = (int)(e.y * (_GOAccGrid.x / n) + e.x + 0.5);
    if (_GOAccOk[id >> 2][id & 3] < 0.5) return false;
    float2 g = clamp(xz / _GOAccGrid.z - (float2)tile * n - 0.5, 0, n - 1);   // kept inside the slot
    float2 uv = (e.xy * n + g + 0.5) / _GOAccGrid.x;
    s = _GOAccAtlas.SampleLevel(go_acc_linear_clamp_sampler, uv, 0);
    por = _GOPorAtlas.SampleLevel(go_acc_linear_clamp_sampler, uv, 0);
    return true;
}

/// The surface's porosity at a point (Porosity.cginc says what x and y mean and where they come from); (0, 0) unknown.
float2 GO_PorosityAt(float2 xz) { float4 s; float2 p; return GO_AccFetch(xz, s, p) ? p : float2(0, 0); }

struct GOAccLook
{
    float level;   // how wet (0 to 1)
    float fill;    // the standing water's fill (0 to 1)
    float snow;    // the snow's cover (0 to 1)
    float onTop;   // 1 on the field's top (the kept state), 0 off it (the open levels)
    float2 por;    // the porosity there (GO_PorosityAt)
};

/// The water and snow at a world point, by what lies there (the field's kinds): on the top surface from the kept state; off it
/// (more than half a metre from the top) the open sky's levels. The caller multiplies by its own openness.
GOAccLook GO_AccLook(float3 w)
{
    GOAccLook o;
    float3 kind = GO_KindAt(w.xz);
    float4 s; float2 por;
    bool kept = GO_AccFetch(w.xz, s, por);
    float top = GO_Top(w.xz);
    o.onTop = kept && top > -900 ? 1 - saturate((abs(w.y - top) - 0.5) / 0.3) : 0;
    float W = lerp(_GOAccOn.y * kind.y, s.r, o.onTop);
    float S = lerp(_GOAccOn.z * kind.x, s.g, o.onTop);
    o.level = saturate(W / _GOAccLook.x);
    float standing = max(0, s.r - s.a * _GOAccSoil.x);   // what the surface hasn't absorbed
    o.fill = saturate((standing - _GOAccLook.y) / max(1e-3, _GOAccLook.z - _GOAccLook.y)) * o.onTop;
    o.snow = saturate(S / _GOAccLook.w);
    o.por = float2(por.x, por.y * o.onTop);   // off the top only less sure, the value itself kept
    return o;
}

#endif
