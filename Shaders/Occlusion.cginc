// Graphics Overhaul: where the sky reaches, one reader for every effect (weather-design.md 3.1). The rain and snow streaks, the
// splashes, the fresh snow, its shells, the wet ground and the lamp guard all ask here, so they agree on what's under a roof.
//
// Behind it (Occlusion.cs): square tiles of the highest surface, anchored to the world and shared by every camera, in one atlas.
// Fine tiles: 32 m at 0.25 m round each camera. Coarse tiles: 256 m at 2 m out to about 512 m. A small index, wrapped on the
// world's tile grid, says which atlas slot holds a tile; a slot whose tile doesn't match isn't drawn yet. R: the top with the
// terrain (stamped from its heightmap). G: the meshes alone (the lamp guard: a tunnel's terrain isn't a lamp's roof).
// Plus, per camera, a dynamic layer: every body's box from above, redrawn each frame (R top, G minus bottom; B and A the same
// for bodies moving now). The static top leaves all bodies out, so a car driving through changes nothing under it.
// What falls where, per texel, in a second atlas on the same slots (filled when a tile is drawn, from the game's weather
// volumes near the tile): R the snow lying there (0 to 1), G the rain lying there, B whether anything falls in the air there.
// R and G cross over a sleet band at a volume's edge; a no-weather volume (an interior) clears B with a hard edge, not R or G.
// Still to come here: the accumulation map (W3a) pauses under the dynamic layer.

#ifndef GO_OCCLUSION_INCLUDED
#define GO_OCCLUSION_INCLUDED

sampler2D _GOOccAtlas;    // the tiles: R top + 20000 (terrain included), G the meshes' top + 20000; 0 nothing drawn
sampler2D _GOOccKindAtlas; // the kinds per texel: R snow lying, G rain lying, B anything falling (the same slots)
sampler2D _GOOccIndex;    // 128 x 64: x < 64 the fine tiles, x >= 64 the coarse; rgba (slot x, slot y, tile x, tile z), x < 0 empty
float4 _GOOccAtlasSize;   // x the atlas's side (texels), y a tile's side (texels)
float4 _GOOccLayer;       // x a fine tile's side (m), y a coarse tile's, z a fine texel (m), w a coarse texel
float4 _GOOccOn;          // x 1 when the field is kept for this camera
sampler2D _GOOccDyn;      // the camera's dynamic layer: r top, g minus bottom (every body); b, a the same for bodies moving now
float4 _GOOccDynBox;      // xy its low corner (x, z), z its side (m), w 1 when there is one
float4 _GOOccKind;        // x what falls where the camera is: 0 nothing, 1 rain, 2 snow
// The game's weather volumes near the camera (WeatherTrigger, the Weather layer), as boxes: per box 4 entries, (centre, kind
// 0 nothing 1 rain 2 snow), then each axis (unit) with its half size (m). A collider that isn't a box comes as its bounds.
#define GO_WX_BOXES 64
float4 _GOWxBox[GO_WX_BOXES * 4];
float4 _GOWxInfo;         // x how many boxes, y the scene's default kind, z the sleet band's width (m)

bool GO_HasMap() { return _GOOccOn.x > 0.5; }

// Where one texel of a layer (0 fine, 1 coarse), by its index on the world's texel grid, sits in the atlases; ok when its
// tile is drawn.
float2 GO_AtlasUV(int layer, int2 t, out bool ok)
{
    int n = (int)_GOOccAtlasSize.y;
    int2 tile = (int2)floor((float2)t / n);
    int2 loc = t - tile * n;
    int2 idx = tile - 64 * (int2)floor((float2)tile / 64.0);   // the wrapped place (no signed modulus)
    float4 e = tex2Dlod(_GOOccIndex, float4((idx.x + layer * 64 + 0.5) / 128.0, (idx.y + 0.5) / 64.0, 0, 0));
    ok = e.x >= 0 && all(abs(e.zw - (float2)tile) < 0.5);
    return (e.xy * n + loc + 0.5) / _GOOccAtlasSize.x;
}

// One texel's tops (R with the terrain, G meshes alone); ok when its tile is drawn.
float2 GO_Fetch(int layer, int2 t, out bool ok)
{
    float2 uv = GO_AtlasUV(layer, t, ok);
    return tex2Dlod(_GOOccAtlas, float4(uv, 0, 0)).rg - 20000;   // nothing drawn: -20000
}

float GO_Texel(int layer) { return layer == 0 ? _GOOccLayer.z : _GOOccLayer.w; }

// The point read of a channel (0 with the terrain, 1 meshes alone): the fine tile, else the coarse; -1e4 past both.
float GO_PointCh(float2 xz, int ch)
{
    if (!GO_HasMap()) return -1e4;
    [unroll] for (int layer = 0; layer < 2; layer++)
    {
        bool ok;
        float2 h = GO_Fetch(layer, (int2)floor(xz / GO_Texel(layer)), ok);
        if (ok) return ch == 0 ? h.x : h.y;
    }
    return -1e4;
}

// The 4 texels round a point in the first layer that has all four drawn: their heights, the blend weights and the texel's
// size. False past both layers.
bool GO_Taps(float2 xz, int ch, out float4 h, out float2 f, out float texel)
{
    h = -1e4; f = 0; texel = _GOOccLayer.z;
    [unroll] for (int layer = 0; layer < 2; layer++)
    {
        texel = GO_Texel(layer);
        float2 t = xz / texel - 0.5;
        int2 i0 = (int2)floor(t);
        f = t - i0;
        bool a, b, c, d;
        float2 h00 = GO_Fetch(layer, i0, a), h10 = GO_Fetch(layer, i0 + int2(1, 0), b);
        float2 h01 = GO_Fetch(layer, i0 + int2(0, 1), c), h11 = GO_Fetch(layer, i0 + int2(1, 1), d);
        if (a && b && c && d)
        {
            h = ch == 0 ? float4(h00.x, h10.x, h01.x, h11.x) : float4(h00.y, h10.y, h01.y, h11.y);
            return true;
        }
    }
    return false;
}

/// Whether a drawn tile (fine or coarse) holds the point.
bool GO_InMap(float2 xz)
{
    if (!GO_HasMap()) return false;
    [unroll] for (int layer = 0; layer < 2; layer++)
    {
        bool ok;
        GO_Fetch(layer, (int2)floor(xz / GO_Texel(layer)), ok);
        if (ok) return true;
    }
    return false;
}

/// The top at a point, from its own texel (the drops' and splashes' read): -20000 where nothing is drawn, -1e4 past the field.
float GO_TopPoint(float2 xz) { return GO_PointCh(xz, 0); }

/// The meshes' top alone at a point (no terrain).
float GO_MeshTopPoint(float2 xz) { return GO_PointCh(xz, 1); }

/// A top, bilinear between texel centres (a point read stair-steps on slopes); a texel with nothing drawn reads -1000; -1e4
/// past the field.
float GO_TopCh(float2 xz, int ch)
{
    if (!GO_HasMap()) return -1e4;
    float4 h; float2 f; float texel;
    if (!GO_Taps(xz, ch, h, f, texel)) return -1e4;
    h = max(h, -1000);
    return lerp(lerp(h.x, h.y, f.x), lerp(h.z, h.w, f.x), f.y);
}
float GO_Top(float2 xz) { return GO_TopCh(xz, 0); }
float GO_MeshTop(float2 xz) { return GO_TopCh(xz, 1); }

/// How far below the top a surface with this normal's y still counts as the top (m), at a fine texel: steeper surfaces get
/// more, since a texel spans more height on them.
float GO_SlackAt(float ny, float texel) { return 0.15 + 0.5 * texel * min(4, sqrt(saturate(1 - ny * ny)) / max(0.2, ny)); }
float GO_Slack(float ny) { return GO_SlackAt(ny, _GOOccLayer.z); }

/// How open to the sky a surface point is, 0 covered to 1 open, over 0.25 m: each of the 4 nearest texels answers, then the
/// answers blend (comparing a blend of heights leaks wet and snow in under roof edges). Past the field: open. No field: 0.
float GO_Open(float3 w, float ny)
{
    if (!GO_HasMap()) return 0;
    float4 h; float2 f; float texel;
    if (!GO_Taps(w.xz, 0, h, f, texel)) return 1;
    float4 o = saturate((w.y - max(h, -1000) + GO_SlackAt(ny, texel)) / 0.25);
    return lerp(lerp(o.x, o.y, f.x), lerp(o.z, o.w, f.x), f.y);
}

/// The camera's dynamic layer at a point: r top, g minus bottom (all bodies), b, a (moving ones); -1e4 where none.
float4 GO_Dyn(float2 xz)
{
    if (_GOOccDynBox.w < 0.5) return -1e4;
    float2 uv = (xz - _GOOccDynBox.xy) / _GOOccDynBox.z;
    if (any(uv <= 0) || any(uv >= 1)) return -1e4;
    return tex2Dlod(_GOOccDyn, float4(uv, 0, 0));
}

/// Where a drop stops: the static top or a body's roof, whichever is higher.
float GO_SurfacePoint(float2 xz) { return max(GO_TopPoint(xz), GO_Dyn(xz).r); }

/// 1 on a body moving now (between its box's bottom and top), else 0: the world-anchored surface passes leave it alone.
float GO_OnMover(float3 w)
{
    float4 d = GO_Dyn(w.xz);
    return d.b > -9000 && w.y <= d.b + 0.1 && w.y >= -d.a - 0.1 ? 1 : 0;
}

/// The scene's default as kinds (snow lying, rain lying, falling), for points past the field.
float3 GO_KindDefault()
{
    float d = _GOWxInfo.y;
    return float3(d > 1.5 ? 1 : 0, d > 0.5 && d < 1.5 ? 1 : 0, d > 0.5 ? 1 : 0);
}

/// What falls at a point, from its texel: x the snow lying there, y the rain lying there, z whether anything falls in the air
/// (0 to 1). Past the field: the scene's default.
float3 GO_KindAt(float2 xz)
{
    if (!GO_HasMap()) return GO_KindDefault();
    [unroll] for (int layer = 0; layer < 2; layer++)
    {
        bool ok;
        float2 uv = GO_AtlasUV(layer, (int2)floor(xz / GO_Texel(layer)), ok);
        if (ok) return tex2Dlod(_GOOccKindAtlas, float4(uv, 0, 0)).rgb;
    }
    return GO_KindDefault();
}

/// The snow's share of what lies at a point (0 rain, 1 snow; 0 where nothing does).
float GO_SnowShare(float3 k) { return k.x + k.y > 1e-3 ? k.x / (k.x + k.y) : 0; }

/// How far outside a weather volume a point is (m; negative inside). A box: centre, three axes with their half sizes. A capsule
/// or sphere (the third half size negative): centre, its axis in the second slot with the segment's half length, its radius in
/// the first slot's w (a sphere's half length 0). Exact shapes, as the game's own overlap test sees them: the jungle's capsule
/// as its bounding box reached a stand the game puts outside it.
float GO_BoxDist(int i, float3 w)
{
    float3 d = w - _GOWxBox[i * 4].xyz;
    if (_GOWxBox[i * 4 + 3].w < 0)
    {
        float3 ax = _GOWxBox[i * 4 + 2].xyz;
        float t = clamp(dot(d, ax), -_GOWxBox[i * 4 + 2].w, _GOWxBox[i * 4 + 2].w);
        return length(d - ax * t) - _GOWxBox[i * 4 + 1].w;
    }
    float3 a = abs(float3(dot(d, _GOWxBox[i * 4 + 1].xyz), dot(d, _GOWxBox[i * 4 + 2].xyz), dot(d, _GOWxBox[i * 4 + 3].xyz)))
             - float3(_GOWxBox[i * 4 + 1].w, _GOWxBox[i * 4 + 2].w, _GOWxBox[i * 4 + 3].w);
    return max(a.x, max(a.y, a.z));
}

/// What falls at a point from the boxes themselves (the kind atlas's fill; the readers use GO_KindAt): as the game decides it
/// for its own rain (the scene's default, then a weather volume within 0.5 m;
/// one that says nothing falls wins): x the snow's share (0 rain, 1 snow), y whether anything falls (0 to 1). Real rain and snow
/// don't meet at a line: across a volume's edge the share changes over the sleet band (centred on the edge). With ground set,
/// what lies on the ground: a no-weather volume (an interior, the temple, the mountain base) keeps the default there, since the
/// game marks them so no rain falls in them, not for what's outside.
float2 GO_FallAt(float3 w, bool ground)
{
    float def = _GOWxInfo.y;
    float snow = def > 1.5 ? 1 : 0, falls = def > 0.5 ? 1 : 0;
    float band = max(1, _GOWxInfo.z);
    int n = (int)_GOWxInfo.x;
    for (int i = 0; i < n; i++)
    {
        float k = _GOWxBox[i * 4].w;
        float d = GO_BoxDist(i, w);
        if (k < 0.5)
        {
            if (!ground && d <= 0.5) falls = 0;   // nothing falls in it: a hard edge (walls)
            continue;
        }
        float wgt = saturate(0.5 - d / band);
        snow = lerp(snow, k > 1.5 ? 1 : 0, wgt);
        falls = max(falls, wgt);
    }
    return float2(snow, falls);
}

/// What falls at a point: 0 nothing, 1 rain, 2 snow (the larger share).
float GO_Kind(float3 w)
{
    float3 k = GO_KindAt(w.xz);
    return k.z < 0.5 ? 0 : k.x > k.y ? 2 : 1;
}

/// How much of a point is in the sleet band between rain and snow, 0 to 1 (1 halfway across).
float GO_Sleet(float3 w)
{
    float3 k = GO_KindAt(w.xz);
    return k.z * (1 - abs(2 * GO_SnowShare(k) - 1));
}

#endif
