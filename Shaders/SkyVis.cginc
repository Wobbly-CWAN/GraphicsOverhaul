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
// More samples at the edges (the owner, 2026-12-16: "I would take more samples along the edges of buildings and houses"): a
// 2 x 2 read whose tops step by more than FineStep straddles a building's edge, and a 2 m texel can't say which side of the
// wall a point is on (a house's ceiling and walls by its window wall read the street outside as open: a white ceiling corner
// and a sky-coloured strip in the window light's house). There, near the camera, the cover test is made again on the
// occlusion field's fine tiles (0.25 m, kept round the camera for it), and the coarse taps give only the answers for open
// and for covered. A face turned down is covered by anything above it (a ceiling a few centimetres under a thin roof read
// partly open with the ramp the other faces use).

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
// The occlusion field's fine tiles (Occlusion.cs, kept round the camera by SkyVisibility's near ask), for the cover test where
// a coarse read straddles a height step.
Texture2D<float2> _GOSkyFineAtlas;  // the field's atlas: R the top + 20000 (0 nothing drawn)
Texture2D<float4> _GOSkyFineIndex;  // its index, 128 x 64 wrapped on the tile grid: x < 64 the fine tiles, (slot x, slot y, tile x, tile z), x < 0 none
float4 _GOSkyFine;       // x 1 when bound, y a fine texel (m), z a tile's side (texels), w the step between a read's tops that sends it to the fine tops (m)
float4 _GOSkyFineFade;   // xy the camera's x, z; z where the fine read starts fading out, w where it's gone (m from the camera)
// How a read rebuilds a building's edge from the texels round it (the tops are sampled at texel centres, so a wall at an angle to
// the map is a staircase, and a blend of the 2 x 2 answers leaks open a band inside it). x the fine read's filter: 0 the 2 x 2
// blend, 1 the 2 x 2 edge, 2 the 4 x 4 edge (a cubic B-spline over the answers, then sharpened across the edge to its middle);
// y the camera-side shift of the fine read (texels: the staircase moved to the wall's far side, hidden by the wall; the cheap
// path); z the same for the coarse read (its texels); w the edge's sharpness.
float4 _GOSkyEdge;
// The self-test's: the read's fine top over the point (m above it; -1e4 none) and whether the fine read ran.
static float GO_SkyDbgFineAbove = -1e4;
static float GO_SkyDbgFineRan = 0;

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

// How far a point c metres under a top (negative above it) counts as open, over a ramp of the given width round the slack.
float GO_SkyOpenAt(float c, float slack, float ramp) { return saturate((slack - c) / ramp + 0.5); }

// One texel's answer for a point at height y (already carried along its own plane) with horizontal normal m; open is set to
// how far the point counts as open (1) rather than covered (0); vOpen and vCov the answers for open and for covered.
float GO_SkyTapParts(GOSkyTexel s, float y, float2 m, float slack, float ramp, out float open, out float vOpen, out float vCov)
{
    open = 1; vOpen = 1; vCov = 1;
    if (s.T < -9000) return 1;   // nothing drawn here
    float c = s.T - y;           // metres under this texel's top (negative above it)
    open = s.D >= _GOSkyVisCover.y ? 1 : GO_SkyOpenAt(c, slack, ramp);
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
    vOpen = vo; vCov = vc;
    return lerp(vc, vo, open);
}

float GO_SkyTapVis(GOSkyTexel s, float y, float2 m, float slack, out float open)
{
    float vo, vc;
    return GO_SkyTapParts(s, y, m, slack, 0.5, open, vo, vc);
}

// One fine texel's top (m; -1e4 where nothing is drawn); false when its tile isn't in the atlas.
bool GO_SkyFineTop(int2 t, out float top)
{
    int n = (int)_GOSkyFine.z;
    int2 tile = (int2)floor((float2)t / n);
    int2 loc = t - tile * n;
    int2 idx = tile - 64 * (int2)floor((float2)tile / 64.0);   // the wrapped place (no signed modulus)
    float4 e = _GOSkyFineIndex.Load(int3(idx, 0));
    top = -1e4;
    if (e.x < 0 || any(abs(e.zw - (float2)tile) > 0.5)) return false;
    float h = _GOSkyFineAtlas.Load(int3((int2)e.xy * n + loc, 0)).r - 20000;
    top = h < -9000 ? -1e4 : h;
    return true;
}

// The open share of a point (world w, its plane's gradient grad) read at the column xz from the 4 nearest fine texels, each
// answering for itself as a coarse tap does; ok false when one of their tiles isn't drawn.
float GO_SkyFineOpen(float2 xz, float3 w, float2 grad, float slack, float ramp, out bool ok)
{
    float texel = _GOSkyFine.y;
    float2 loc = xz / texel - 0.5;
    int2 i0 = (int2)floor(loc);
    float2 f = loc - (float2)i0;
    float4 o;
    bool every = true;
    [unroll] for (int k = 0; k < 4; k++)
    {
        int2 t = i0 + int2(k & 1, k >> 1);
        float top;
        bool got = GO_SkyFineTop(t, top);
        every = every && got;
        float2 at = ((float2)t + 0.5) * texel;
        float y = w.y + dot(grad, at - w.xz);
        o[k] = top < -9000 ? 1 : GO_SkyOpenAt(top - y, slack, ramp);
    }
    ok = every;
    float4 wgt = float4((1 - f.x) * (1 - f.y), f.x * (1 - f.y), (1 - f.x) * f.y, f.x * f.y);
    return dot(wgt, o);
}

// The open share from the fine texels round the column xz, the edge rebuilt: each texel answers for itself as a coarse tap does
// (at the point's height carried along its plane), the answers are interpolated (2 x 2 bilinear, or a 4 x 4 cubic B-spline,
// which turns a diagonal wall's staircase into a straight line), and where they disagree the result is sharpened toward
// whichever side of the line through their middle the point is on, so a band inside a wall no longer reads half open. Where
// the answers agree (an open street, a covered room, a point at the slack's own ramp) it is their common value.
float GO_SkyFineEdge(float2 xz, float3 w, float2 grad, float slack, float ramp, bool wide, out bool ok)
{
    ok = false;
    float texel = _GOSkyFine.y;
    float2 loc = xz / texel - 0.5;
    int2 i0 = (int2)floor(loc);
    float2 f = loc - (float2)i0;
    float4 wx, wz;
    if (wide)
    {
        float2 f2 = f * f, f3 = f2 * f;
        float2 a = (1 - f) * (1 - f) * (1 - f) / 6, b = (3 * f3 - 6 * f2 + 4) / 6, c = (-3 * f3 + 3 * f2 + 3 * f + 1) / 6, d = f3 / 6;
        wx = float4(a.x, b.x, c.x, d.x); wz = float4(a.y, b.y, c.y, d.y);
    }
    else { wx = float4(0, 1 - f.x, f.x, 0); wz = float4(0, 1 - f.y, f.y, 0); }
    float sum = 0, lo = 1, hi = 0;
    bool every = true;
    int from = wide ? -1 : 0, to = wide ? 2 : 1;
    [loop] for (int j = from; j <= to; j++)
    {
        [loop] for (int i = from; i <= to; i++)
        {
            int2 t = i0 + int2(i, j);
            float top;
            bool got = GO_SkyFineTop(t, top);
            every = every && got;
            float2 at = ((float2)t + 0.5) * texel;
            float y = w.y + dot(grad, at - w.xz);
            float a = top < -9000 ? 1 : GO_SkyOpenAt(top - y, slack, ramp);
            float k = wx[i + 1] * wz[j + 1];
            sum += k * a;
            if (k > 1e-4) { lo = min(lo, a); hi = max(hi, a); }
        }
    }
    ok = every;
    float range = hi - lo;
    float t = saturate((sum - lo) / max(range, 1e-4));
    return range < 0.2 ? sum : lo + range * saturate((t - 0.5) * _GOSkyEdge.w + 0.5);
}

float GO_SkyFineRead(float2 xz, float3 w, float2 grad, float slack, float ramp, out bool ok)
{
    ok = false;
    float r;
    if (_GOSkyEdge.x > 0.5) r = GO_SkyFineEdge(xz, w, grad, slack, ramp, _GOSkyEdge.x > 1.5, ok);
    else r = GO_SkyFineOpen(xz, w, grad, slack, ramp, ok);
    return r;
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
    // The camera-side shift (the cheap path): the read moved toward the camera by a texel or so, never past it, so the
    // staircase of a wall near the point falls on the wall's far side.
    float2 toCam = _GOSkyFineFade.xy - w.xz;
    float camDist = length(toCam);
    float2 camDir = camDist > 0.05 ? toCam / camDist : 0;
    float2 fineShift = camDir * min(_GOSkyEdge.y * _GOSkyFine.y, camDist);
    xz += camDir * min(_GOSkyEdge.z * texel, camDist);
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
    // A face turned down is under whatever is above it: no slack, and a ramp of centimetres, not half a metre.
    bool down = n.y < -0.3;
    float slack = down ? 0.02 : _GOSkyVisCover.x + slackAdd;
    float ramp = down ? 0.04 : 0.5;
    float4 v, o, vO, vC, top, water;
    [unroll] for (int k = 0; k < 4; k++)
    {
        int2 off = int2(k & 1, k >> 1);
        GOSkyTexel s = GO_SkyUnpack(_GOSkyVisData.Load(int3(base + i0 + off, 0)));
        float2 at = corner + ((float2)(i0 + off) - 0.5) * texel;   // the texel's centre in the world
        float y = w.y + dot(grad, at - w.xz);
        float ok, vo, vc;
        v[k] = GO_SkyTapParts(s, y, m, slack, ramp, ok, vo, vc);
        o[k] = ok; vO[k] = vo; vC[k] = vc;
        top[k] = s.T;
        water[k] = s.T > -9000 && s.D >= _GOSkyVisCover.y ? 1 : 0;   // a flat cover (the sea, a river): open whatever the height
    }
    float4 wgt = float4((1 - f.x) * (1 - f.y), f.x * (1 - f.y), (1 - f.x) * f.y, f.x * f.y);
    open = dot(wgt, o);
    float vis = dot(wgt, v);
    // A step between the read's tops (a building's edge): near the camera, the cover test again on the fine tops. The coarse
    // taps give the answer for open (from those that read open, the street's horizon rather than the roof's) and for covered.
    // Walls read the fine column both at the coarse offset and half a metre out, and count as open if either is (a wall under
    // its own eave, or across a narrow alley from another roof, still faces the sky).
    if (_GOSkyFine.x > 0.5)
    {
        float4 drawn = top > -9000 ? top : 1e4;
        float4 drawnHi = top > -9000 ? top : -1e4;
        float rise = max(max(drawnHi.x, drawnHi.y), max(drawnHi.z, drawnHi.w)) - min(min(drawn.x, drawn.y), min(drawn.z, drawn.w));
        float fw = 1 - saturate((length(w.xz - _GOSkyFineFade.xy) - _GOSkyFineFade.z) / max(_GOSkyFineFade.w - _GOSkyFineFade.z, 1e-3));
        if (rise > _GOSkyFine.w && fw > 0)
        {
            bool ok;
            float2 xzF = w.xz + m * _GOSkyVisGrid.w + fineShift;
            float of = GO_SkyFineRead(xzF, w, grad, slack, ramp, ok);
            float lean = length(m);
            if (ok && lean > 0.7)
            {
                bool ok2;
                float of2 = GO_SkyFineRead(w.xz + m / lean * 0.5 + fineShift, w, grad, slack, ramp, ok2);
                if (ok2) of = max(of, of2);
            }
            GO_SkyDbgFineRan = ok ? 1 : 0;
            {
                float topD;
                int2 tD = (int2)floor(xzF / _GOSkyFine.y);
                if (GO_SkyFineTop(tD, topD) && topD > -9000) GO_SkyDbgFineAbove = topD - w.y;
            }
            if (ok)
            {
                of = max(of, dot(wgt, water));
                float wo = dot(wgt, o), wc = 1 - wo;
                float vOpen = wo > 1e-3 ? dot(wgt * o, vO) / wo : dot(wgt, vO);
                float vCov = wc > 1e-3 ? dot(wgt * (1 - o), vC) / wc : dot(wgt, vC);
                vis = lerp(vis, lerp(vCov, vOpen, of), fw);
                open = lerp(open, of, fw);
            }
        }
    }
    return vis;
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
