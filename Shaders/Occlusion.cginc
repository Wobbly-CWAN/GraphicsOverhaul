// Graphics Overhaul: where the sky reaches, one reader for every effect (weather-design.md 3.1). The rain and snow streaks, the
// splashes, the fresh snow, its shells and the wet ground all ask here, so they agree on what's under a roof.
// Step P0's form: today's per-camera height map behind it (OcclusionFeature sets these globals before each camera renders), read
// the ways each effect read it before, so nothing looks different. W1 replaces the inside: world-anchored tiles with a terrain
// stamp, a dynamic cover layer, a per-texel compare then blend (no leaks under roof edges), the kind per texel and the sleet band.
// The functions stay.

#ifndef GO_OCCLUSION_INCLUDED
#define GO_OCCLUSION_INCLUDED

sampler2D _GOOccHeight;   // the highest surface + 20000 per texel (a cleared texel reads -20000, nothing drawn)
float4 _GOOccBox;         // xy the map's low corner (world x, z), z its size (m), w 1 when this camera has a map
float _GOOccTexel;        // a texel (m)
float4 _GOOccKind;        // x what falls where the camera is: 0 nothing, 1 rain, 2 snow (W1: per texel)

bool GO_HasMap() { return _GOOccBox.w > 0.5; }

bool GO_InMap(float2 xz)
{
    float2 uv = (xz - _GOOccBox.xy) / _GOOccBox.z;
    return GO_HasMap() && all(uv > 0) && all(uv < 1);
}

/// The top at a point, from its own texel (the drops' and splashes' read). Outside the map or with none: -1e4.
float GO_TopPoint(float2 xz)
{
    if (!GO_HasMap()) return -1e4;
    float2 uv = (xz - _GOOccBox.xy) / _GOOccBox.z;
    if (any(uv <= 0) || any(uv >= 1)) return -1e4;
    return tex2Dlod(_GOOccHeight, float4(uv, 0, 0)).r - 20000;
}

/// The top at a point, bilinear between texel centres (a point read stair-steps on slopes). A texel with nothing drawn reads
/// -1000. Outside the map or with none: -1e4.
float GO_Top(float2 xz)
{
    if (!GO_HasMap()) return -1e4;
    float2 uv = (xz - _GOOccBox.xy) / _GOOccBox.z;
    if (any(uv <= 0) || any(uv >= 1)) return -1e4;
    float res = _GOOccBox.z / max(1e-3, _GOOccTexel);
    float2 t = uv * res - 0.5, i0 = floor(t), f = t - i0;
    float2 c = (i0 + 0.5) / res; float d = 1 / res;
    float h00 = max(tex2Dlod(_GOOccHeight, float4(c, 0, 0)).r - 20000, -1000);
    float h10 = max(tex2Dlod(_GOOccHeight, float4(c + float2(d, 0), 0, 0)).r - 20000, -1000);
    float h01 = max(tex2Dlod(_GOOccHeight, float4(c + float2(0, d), 0, 0)).r - 20000, -1000);
    float h11 = max(tex2Dlod(_GOOccHeight, float4(c + float2(d, d), 0, 0)).r - 20000, -1000);
    return lerp(lerp(h00, h10, f.x), lerp(h01, h11, f.x), f.y);
}

/// How far below the top a surface with this normal's y still counts as the top (m): steeper surfaces get more, since a texel
/// spans more height on them.
float GO_Slack(float ny) { return 0.15 + 0.5 * _GOOccTexel * min(4, sqrt(saturate(1 - ny * ny)) / max(0.2, ny)); }

/// How open to the sky a surface point is, 0 covered to 1 open, over 0.25 m. Past the map: open. No map at all: 0 (the safe side).
float GO_Open(float3 w, float ny)
{
    if (!GO_HasMap()) return 0;
    if (!GO_InMap(w.xz)) return 1;
    return saturate((w.y - GO_Top(w.xz) + GO_Slack(ny)) / 0.25);
}

/// What falls at a point: 0 nothing, 1 rain, 2 snow.
float GO_Kind(float3 w) { return _GOOccKind.x; }

/// How much of a point is in the sleet band between rain and snow, 0 to 1 (none until W1).
float GO_Sleet(float3 w) { return 0; }

#endif
