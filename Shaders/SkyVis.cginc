// Graphics Overhaul: how much of the sky a point sees, from the top-down height field (the lighting plan's step 2a, first
// slice; world-representation.md 3.1). The linear compose (Linear.shader) multiplies the sky's share of the ambient by it, so
// covered and enclosed places get darker in one continuous system, with no switch at a door.
//
// Behind it (SkyVisibility.cs): for each coarse tile of the occlusion field (256 m at 2 m a texel, Occlusion.cs), once when
// the tile is drawn, SkyVis.compute marches the top's horizon in 16 directions out to 256 m and stores per texel, in a slot
// of 130 x 130 (the tile and a texel of its neighbours all round, so a 2 x 2 read never leaves the slot), two words:
//   x: the top (m, half float) | the occluders' mean height above it / 2 m (8 bits) | the share seen by a wall (8 bits)
//   y: the cover's reach (m, 8 bits) | the share seen facing up (8 bits) | a wall's lean toward the open side, x and z (8 bits each)
// A small index, wrapped on the coarse tile grid, says which slot holds a tile; a tile not computed reads open.
//
// The read at a point and normal, from the 4 nearest texels, each answering for itself and then blended (blending the tops
// first would leak the sky in under every roof edge):
//   - a point under the texel's top is covered, and the height field gives it no sky (D72, the owner: interiors lit through
//     their windows, tunnels from their ends, "no fake ambient light"). The sky through a room's openings comes from the
//     interior and tunnel probes (strategy.md step 6), which replace GO_SkyLight per pixel; nothing falls back to a flat
//     ambient meanwhile. A flat cover with no edge in reach (the sea, a pond) isn't a cover: water lets the sky through.
//     (EdgeSky, 0 by default, can put back the sky seen under the cover's edge, c^2 / (c^2 + reach^2) at c metres under it,
//     for comparing looks; the edge's reach is in the product for that.)
//   - a point at or above it sees the horizon the march found, a wall's from the directions in front of it, lifted toward the
//     open sky as the point rises toward the occluders' height.
// Walls read the column a few metres out along their normal, so their own roof doesn't cover them; ground-like faces carry
// their own plane to each texel, so slopes don't read as covered by the hill above. How far under the top still counts as on
// it grows with the distance from the camera, where the drawn terrain's LOD strays from its heightmap.
// The compose reads visibility x the sky's ambient through GO_SkyLight, with the share that counts as open; under cover the
// interior and tunnel probes' light comes in by the covered share (Linear.shader, Interior.cginc).

#ifndef GO_SKYVIS_INCLUDED
#define GO_SKYVIS_INCLUDED

Texture2D<float4> _GOSkyVisIndex;   // 64 x 64, wrapped on the coarse tile grid: (slot x, slot y, tile x, tile z), x < 0 none
Texture2D<uint2> _GOSkyVisData;     // the slots, as above
float4 _GOSkyVisOn;      // x 1 when bound, y the strength (0 to 1), z debug (1: the compose writes the visibility), w unused
float4 _GOSkyVisGrid;    // x a tile's side (m), y a texel (m), z a slot's side (texels, with the apron), w the walls' offset (m)
float4 _GOSkyVisCover;   // x the slack (m), y a cover reach at or past which there is no cover (m), z EdgeSky, w the slack's growth per m from the camera
float4 _GOSkyVisFade;    // xy the camera's x, z; z where the fade to open starts, w where it ends (m from the camera)
// The camera, to rebuild a pixel's world position from the depth (the wetness's form, Wet.shader WorldAt).
float4 _GOSkyVisCam;     // xyz its position, w 1 with reversed Z
float4 _GOSkyVisRight;   // xyz its right, w tan of half the horizontal field of view
float4 _GOSkyVisUp;      // xyz its up, w tan of half the vertical
float4 _GOSkyVisFwd;     // xyz its forward, w 1 when row 0 of its targets is the top of the view, -1 the bottom
float4 _GOSkyVisClip;    // near, far, the target's width and height

struct GOSkyTexel { float T, H, W, D, A; float2 B; };

GOSkyTexel GO_SkyUnpack(uint2 v)
{
    GOSkyTexel s;
    s.T = f16tof32(v.x & 0xffff);
    s.H = ((v.x >> 16) & 0xff) * 2.0;
    s.W = ((v.x >> 24) & 0xff) / 255.0;
    s.D = v.y & 0xff;
    s.A = ((v.y >> 8) & 0xff) / 255.0;
    s.B = float2((v.y >> 16) & 0xff, (v.y >> 24) & 0xff) / 255.0 * 2.0 - 1.0;
    return s;
}

// One texel's answer for a point at height y (already carried along its own plane) with horizontal normal m; open is set to
// how far the point counts as open (1) rather than covered (0).
float GO_SkyTapVis(GOSkyTexel s, float y, float2 m, float slack, out float open)
{
    open = 1;
    if (s.T < -9000) return 1;   // nothing drawn here
    float c = s.T - y;           // metres under this texel's top (negative above it)
    open = s.D >= _GOSkyVisCover.y ? 1 : saturate((slack - c) / 0.5 + 0.5);
    // Open: up-facing sees A; a wall sees W plus its lean toward m; between, by how far the face leans.
    float lean = length(m);
    float2 mh = lean > 1e-3 ? m / lean : 0;
    float vWall = saturate(s.W + 0.7853982 * dot(s.B, mh));
    float v0 = lerp(s.A, vWall, saturate(lean));
    // Rising toward the occluders' height, the horizon's slope falls toward 0 (the slope v0 stands for, scaled down).
    float s0 = sqrt((1 - v0) / max(v0, 0.0025));
    float sl = s0 * saturate(1 - max(0, -c) / max(s.H, 1));
    float vo = 1 / (1 + sl * sl);
    // Covered: none (D72), unless EdgeSky puts back the sky under the cover's edge.
    float cc = max(c, 0.05);
    float vc = _GOSkyVisCover.z * cc * cc / (cc * cc + s.D * s.D);
    return lerp(vc, vo, open);
}

// The visibility at a world point with a unit normal: 1 open to 0 none, 1 past the product. slackAdd widens what counts as on
// the top (m). open: the share of the 2 x 2 read that counts as open; found: 1 when the point's tile is computed.
float GO_SkyVisCore(float3 w, float3 n, float slackAdd, out float open, out float found)
{
    open = 1; found = 0;
    if (_GOSkyVisOn.x < 0.5) return 1;
    float2 m = n.xz;
    float2 xz = w.xz + m * _GOSkyVisGrid.w;   // walls read the column in front of them
    float side = _GOSkyVisGrid.x, texel = _GOSkyVisGrid.y;
    int2 tile = (int2)floor(xz / side);
    int2 wrap = tile - 64 * (int2)floor((float2)tile / 64.0);
    float4 e = _GOSkyVisIndex.Load(int3(wrap, 0));
    if (e.x < 0 || any(abs(e.zw - (float2)tile) > 0.5)) return 1;
    found = 1;
    float2 corner = (float2)tile * side;
    float2 loc = (xz - corner) / texel + 0.5;   // slot texels: +1 for the apron, -0.5 to the texels' centres
    int2 i0 = (int2)floor(loc);
    float2 f = loc - (float2)i0;
    int2 base = (int2)e.xy * (int)_GOSkyVisGrid.z;
    // A ground-like face carries its own plane to each texel's centre; anything steeper compares its own height.
    float2 grad = n.y > 0.35 ? clamp(-m / n.y, -2.5, 2.5) : 0;
    float slack = n.y < -0.3 ? 0.05 : _GOSkyVisCover.x + slackAdd;   // a face turned down is under whatever is above it
    float4 v, o;
    [unroll] for (int k = 0; k < 4; k++)
    {
        int2 off = int2(k & 1, k >> 1);
        GOSkyTexel s = GO_SkyUnpack(_GOSkyVisData.Load(int3(base + i0 + off, 0)));
        float2 at = corner + ((float2)(i0 + off) - 0.5) * texel;   // the texel's centre in the world
        float y = w.y + dot(grad, at - w.xz);
        float ok;
        v[k] = GO_SkyTapVis(s, y, m, slack, ok);
        o[k] = ok;
    }
    float4 wgt = float4((1 - f.x) * (1 - f.y), f.x * (1 - f.y), (1 - f.x) * f.y, f.x * f.y);
    open = dot(wgt, o);
    return dot(wgt, v);
}

/// The visibility the compose uses: the strength applied, and faded to open toward the edge of what's drawn round the camera.
/// openOut: the share of the point that counts as open (1) rather than covered (0), faded and weakened the same way.
float GO_SkyVisAt(float3 w, float3 n, bool fade, out float openOut)
{
    float open, found;
    float dist = fade ? length(w.xz - _GOSkyVisFade.xy) : 0;
    float vis = GO_SkyVisCore(w, n, _GOSkyVisCover.w * dist, open, found);
    if (fade && _GOSkyVisFade.w > _GOSkyVisFade.z)
    {
        float t = saturate((dist - _GOSkyVisFade.z) / (_GOSkyVisFade.w - _GOSkyVisFade.z));
        vis = lerp(vis, 1, t);
        open = lerp(open, 1, t);
    }
    float s = saturate(_GOSkyVisOn.y);
    openOut = lerp(1, open, s);
    return lerp(1, vis, s);
}

float GO_SkyVisAt(float3 w, float3 n, bool fade) { float o; return GO_SkyVisAt(w, n, fade, o); }

/// A pixel's world position from the raw depth (p the pixel, as SV_Position gives it).
float3 GO_SkyVisWorld(int2 p, float raw)
{
    float nr = _GOSkyVisClip.x, fr = _GOSkyVisClip.y;
    float z = _GOSkyVisCam.w > 0.5 ? nr * fr / (raw * (fr - nr) + nr) : nr * fr / (fr - raw * (fr - nr));
    float vx = (2 * (p.x + 0.5) / _GOSkyVisClip.z - 1) * _GOSkyVisRight.w;
    float vy = _GOSkyVisFwd.w * (1 - 2 * (p.y + 0.5) / _GOSkyVisClip.w) * _GOSkyVisUp.w;
    return _GOSkyVisCam.xyz + z * (_GOSkyVisFwd.xyz + vx * _GOSkyVisRight.xyz + vy * _GOSkyVisUp.xyz);
}

/// The compose's read for a pixel: its raw depth and unit world normal; open as GO_SkyVisAt's (1 when nothing is bound).
float GO_SkyVisPixel(int2 p, float raw, float3 n, out float open)
{
    open = 1;
    if (_GOSkyVisOn.x < 0.5) return 1;
    return GO_SkyVisAt(GO_SkyVisWorld(p, raw), n, true, open);
}

float GO_SkyVisPixel(int2 p, float raw, float3 n) { float o; return GO_SkyVisPixel(p, raw, n, o); }

/// The sky's light at a pixel from the height field: its visibility x the sky's ambient (sh, already evaluated at n). Under
/// cover it's none; the compose adds the interior and tunnel probes' light there (Interior.cginc, strategy.md step 6), by
/// the covered share 1 - open. vis: the visibility used (the debug view shows it).
float3 GO_SkyLight(int2 p, float raw, float3 n, float3 sh, out float vis, out float open)
{
    vis = GO_SkyVisPixel(p, raw, n, open);
    return sh * vis;
}

float3 GO_SkyLight(int2 p, float raw, float3 n, float3 sh, out float vis) { float o; return GO_SkyLight(p, raw, n, sh, vis, o); }

#endif
