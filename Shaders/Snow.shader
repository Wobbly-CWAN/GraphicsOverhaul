// Fresh snow (Snow.cs; the owner: "for snow, i would put a 'fresh snow' shader instead of wetness which is affected by vehicles
// to leave streaks and by steps. Fresh snow should affect bump map too, not only the color"). At BeforeReflections, ahead of
// the AO compose (as the wetness), so the reflections pass and every light see it; per camera, full-screen triangles.
//   Snow here is either fresh cover (a level that builds while it snows, on open up-facing ground: the precipitation's height
//   map) or the snow already in the textures (1.2's island, the snow mountain: bright, grey-white, facing up). On both: a
//   drifted noise in the normals (lit bumps) and the track map's grooves (wheels and feet, Snow.cs), packed snow a little
//   darker. Fresh cover also turns the albedo to the game's own snow (its texture, F11).
//   Pass 0: mask A, the new RT0 (rgb) and a flag (a). Pass 1: mask B, the new normal (rgb, x 0.5 + 0.5) and smoothness (a).
//   Pass 2, RT3: += new diffuse x matOcc x G(SH(new n)) - old x matOcc x G(SH(old n)): the ambient the G-buffer pass wrote
//   becomes the one for the new surface, so the AO and linear composes (which read the new RT0 and RT2) stay exact.
//   Passes 3 to 5: RT0, RT1's smoothness, RT2 replaced where flagged (others discarded).
//   The track map (ARGBFloat, top-down round the camera: r the groove's depth 0 to 1, g the ground's height + 1000, b the rim
//   of pushed snow beside it, 0 to 1):
//   pass 6 stamps (capsules, max blend), pass 7 refills (r x a factor) while it snows, pass 8 copies the old map re-centred;
//   a finer level round the camera the same way, pass 13 re-centring it from its old map, else from the coarse one.
//   Pass 14 draws the fillet map round the camera from the field's tops: the snow piled against steps, and the top's slope.
//   Passes 9 to 12, the self-test's (snow-pop): per block the cover's terms, the world point, the albedo before the snow, the
//   fresh cover and the game's snow texture there.
Shader "Hidden/GraphicsOverhaul/Snow"
{
    SubShader
    {
        ZTest Always ZWrite Off Cull Off

        CGINCLUDE
        #include "UnityCG.cginc"
        #include "Accumulation.cginc"   // and Occlusion.cginc
        #include "SnowNoise.cginc"
        Texture2D<float4> _GOSnowMaskA, _GOSnowMaskB;
        Texture2D<float> _GOSnowDepth;
        Texture2D<float4> _GOGBuf0, _GOGBuf1, _GOGBuf2;
        sampler2D _GOSnowTracks;          // the track map
        float4 _GOSnowTrackBox;           // the track map's box: xy low corner, z size, w its texel (m)
        sampler2D _GOSnowTracksF;         // its fine level round the camera
        float4 _GOSnowTrackLook;          // x a track's floor's smoothness (compacted), y the rim's height (a share of the groove's
                                          // depth), z a fillet's height at full cover (m), w its share on the windward side
        sampler2D _GOSnowFillet;          // the fillet map (pass 14)
        float4 _GOSnowFilletBox;          // its box: xy low corner, z side (0: none), w texel (m)
        float4 _GOSnowFilletPar;          // x the step a fillet forms against (m), y its reach (m), zw the wind's way (unit, 0 calm)
        float4 _GOSnowFilletFade;         // the fillet map's reads fade from x to y m off the camera (inside its box wherever it is)
        float4 _GOSnowSnowish;            // the game's snow in the G-buffer: xy its luminance ramp (the palette's near-white), zw b - r's
        float4 _GOSnowTrackBoxF;          // the fine level's box (z 0: none)
        sampler2D _GOSnowRoads;           // the road map (pass 15): r a lane's share, g its wheel paths', b the lane's height + 1000
        float4 _GOSnowRoadBox;            // its box: xy low corner, z side (0: none), w texel (m)
        float4 _GOSnowRoadLane;           // x a lane's half width, y the wheel paths' offset from its middle, z their half width (m)
        float4 _GOSnowRoadPar;            // x the cover on a lane (a share of the open ground's), y in its wheel paths, z slush's smoothness
        float4 _GOSnowSlush;              // rgb slush's tint (times the snow)
        float4 _GOSnowCam;                // xyz the camera, w 1 reversed Z
        float4 _GOSnowRight, _GOSnowUp, _GOSnowFwd;   // the camera's axes; w of right tan(half fov x), of up tan(half fov y)
        float4 _GOSnowClip;               // x near, y far, z width, w height (pixels)
        float _GOSnowRow0Up;              // as the wetness's Row0Up
        float4 _GOSnowAcc;                // x 1: the fresh cover per texel from the ground's memory (Accumulation.cginc)
        float4 _GOSnowLevel;              // x the fresh cover (0 to 1), y the bumps' strength, z the grooves' strength, w packed snow's albedo factor
        float4 _GOSnowLook;               // rgb fresh snow's albedo (gamma; the game's snow's mean once measured), a its smoothness
        sampler2D _GOSnowGameTex;         // the game's own snow (F11): the texture of the terrain layer it labels Snow
        float4 _GOSnowGameMap;            // xy 1 / that layer's tile (m), zw its offset: uv = xz * xy + zw, as the terrain maps it; x 0: none
        float4 _GOSnowGameRes;            // x log2 of the texture's texels per metre (its mip from the footprint)
        float4 _GOSnowFx;                 // x the undulation's strength, y the share of cells that hold a crystal, z a glint's smoothness, w the dips' blue
        float4 _GOSnowSun;                // xyz toward the sun (the game's light), w 1 while it's up
        float4 _GOSnowSwitch;             // the self-test's (snow-pop), 1 leaves a term out: x the textured snow, y the field's openness (1), z its kinds (snow lies), w the ground's memory (the camera's level); x 2 finds the textured snow as before W3
        float4 _GOSnowDebug;              // the self-test's: x the debug passes' block (pixels)
        // After the owner's snow shader workflow (a broad displacement, a fine one, subsurface scattering, glints on the peaks):
        // in a deferred G-buffer that is metre-wide swells and 3 cm grain in the normal, a little blue in the hollows (the
        // light snow scatters from below, which the G-buffer can't carry), and sparse, very smooth, randomly tilted cells
        // that catch the sun.
        float3 Hash33(float3 p)
        {
            p = frac(p * float3(0.1031, 0.1030, 0.0973));
            p += dot(p, p.yxz + 33.33);
            return frac((p.xxy + p.yxx) * p.zyx);
        }

        struct v2f { float4 pos : SV_POSITION; };
        v2f vert(uint id : SV_VertexID)
        {
            v2f o;
            float2 uv = float2((id << 1) & 2, id & 2);
            o.pos = float4(uv * 2 - 1, 0.5, 1);
            return o;
        }

        // Where the sky reaches: Occlusion.cginc (one reader for every effect).
        float Top(float2 xz) { return GO_Top(xz); }
        float Slack(float ny) { return GO_Slack(ny); }
        bool InMap(float2 xz) { return GO_InMap(xz); }
        // A level at a point as a cubic B-spline, with its slopes: v (depth, ground height, rim), dD and dR the depth's and the
        // rim's slopes (per m). The bilinear map's slope kinked at every texel, and the steep groove walls and rims lit those
        // kinks as a staircase along a track running across the grid ("not pixelated like ours", snowlook-a7-win); the cubic's
        // slope is smooth. 12 bilinear taps (Sigg and Hadwiger's fast cubic filtering: each pair of the 4 weights per axis is
        // one tap between the two texels; the slope's weights pair the same way, both of a pair one sign).
        float4 TrackTap(sampler2D map, float res, float2 t) { return tex2Dlod(map, float4((t + 0.5) / res, 0, 0)); }
        void TrackCubic(sampler2D map, float4 box, float2 xz, out float3 v, out float2 dD, out float2 dR)
        {
            float res = box.z / box.w;
            float2 c = (xz - box.xy) / box.w - 0.5, i = floor(c), f = c - i;
            float2 f2 = f * f, f3 = f2 * f, m = 1 - f;
            float2 w0 = m * m * m / 6, w1 = (4 - 6 * f2 + 3 * f3) / 6, w2 = (1 + 3 * f + 3 * f2 - 3 * f3) / 6, w3 = f3 / 6;
            float2 s0 = -0.5 * m * m, s1 = 0.5 * (3 * f2 - 4 * f), s2 = 0.5 * (1 + 2 * f - 3 * f2), s3 = 0.5 * f2;
            float2 g0 = w0 + w1, g1 = w2 + w3, e0 = s0 + s1, e1 = s2 + s3;   // g > 0; e0 = -e1, never 0
            float2 h0 = i - 1 + w1 / g0, h1 = i + 1 + w3 / g1, k0 = i - 1 + s1 / e0, k1 = i + 1 + s3 / e1;
            float4 a = TrackTap(map, res, h0), b = TrackTap(map, res, float2(h1.x, h0.y));
            float4 cc = TrackTap(map, res, float2(h0.x, h1.y)), d = TrackTap(map, res, h1);
            float4 val = g0.y * (g0.x * a + g1.x * b) + g1.y * (g0.x * cc + g1.x * d);
            v = float3(val.r, val.g - 1000, val.b);
            dD = 0; dR = 0;
            // The value's taps weigh every texel the slopes read (a texel whose value weight is 0 has a slope weight of 0), and
            // depth and rim are never negative: none in the value, none in the slopes. Most of the snow has no track: 4 taps.
            [branch] if (val.r + val.b <= 0) return;
            float4 sx = g0.y * (e0.x * TrackTap(map, res, float2(k0.x, h0.y)) + e1.x * TrackTap(map, res, float2(k1.x, h0.y)))
                      + g1.y * (e0.x * TrackTap(map, res, float2(k0.x, h1.y)) + e1.x * TrackTap(map, res, float2(k1.x, h1.y)));
            float4 sz = g0.x * (e0.y * TrackTap(map, res, float2(h0.x, k0.y)) + e1.y * TrackTap(map, res, float2(h0.x, k1.y)))
                      + g1.x * (e0.y * TrackTap(map, res, float2(h1.x, k0.y)) + e1.y * TrackTap(map, res, float2(h1.x, k1.y)));
            dD = float2(sx.r, sz.r) / box.w;
            dR = float2(sx.b, sz.b) / box.w;
        }
        // A level's groove at a point: its depth there (where its ground is this surface: not an overpass above a track) and
        // the slope of the pressed surface (the groove's depth, less the rim of pushed snow raised outside it:
        // P = D - rimShare x rim x (1 - D)), rims and all. The stamps write the ground's height 3 texels past the rim, so the
        // cubic's height is whole wherever a groove or rim reaches.
        float3 GrooveIn(sampler2D map, float4 box, float3 w, out float depth)
        {
            float2 uv = (w.xz - box.xy) / box.z;
            depth = 0;
            if (any(uv <= 0) || any(uv >= 1)) return 0;
            float3 v; float2 dD, dR;
            TrackCubic(map, box, w.xz, v, dD, dR);
            float match = 1 - saturate((abs(w.y - v.y) - 0.4) / 0.3);
            float R = _GOSnowTrackLook.y;
            float2 g = dD - R * (dR * (1 - v.x) - v.z * dD);
            depth = v.x * match;
            return float3(g.x, 0, g.y) * match;
        }
        // How much of the fillet map a point takes: all near the camera, none from where the box (moving in snaps, drawn again
        // from the field's tiles) could end, smoothly between, so nothing it gives appears in one frame.
        float FilletNear(float2 xz) { return 1 - smoothstep(_GOSnowFilletFade.x, _GOSnowFilletFade.y, length(xz - _GOSnowCam.xz)); }
        // The fillet map at a point: (the fillet's share 0 to 1, the ground beside the step, the top's normal y or -1, the top);
        // the share fades over the box's last 4 m and with the distance from the camera.
        float4 FilletMap(float2 xz)
        {
            float2 uv = (xz - _GOSnowFilletBox.xy) / _GOSnowFilletBox.z;
            if (_GOSnowFilletBox.z <= 0 || any(uv <= 0) || any(uv >= 1)) return float4(0, -1e4, -1, -1e4);
            float4 m = tex2Dlod(_GOSnowFillet, float4(uv, 0, 0));
            float2 e2 = min(xz - _GOSnowFilletBox.xy, _GOSnowFilletBox.xy + _GOSnowFilletBox.z - xz);
            return float4(m.r * saturate((min(e2.x, e2.y) - 0.5) / 4) * FilletNear(xz), m.g - 1000, m.b, m.a - 1000);
        }
        // The fillet map's four texels round a point, each as FilletMap gives it, and their bilinear weights: what depends on a
        // texel's own ground or top is worked out per texel and then blended. A bilinear ground between a step's and the
        // street's is a ground that isn't there, and wall points at its height went in and out of a fillet as their sample
        // moved a centimetre (snowpop-w3g3-win: walls 7 to 19 m off, 1% of the view in a frame driving).
        void FilletTexels(float2 xz, out float4 t[4], out float wt[4])
        {
            float res = _GOSnowFilletBox.z / max(_GOSnowFilletBox.w, 1e-4);
            float2 c = (xz - _GOSnowFilletBox.xy) / max(_GOSnowFilletBox.w, 1e-4) - 0.5, i = floor(c), f = c - i;
            float k = FilletNear(xz);
            [unroll] for (int j = 0; j < 4; j++)
            {
                float2 o = float2(j % 2, j / 2);
                float2 tc = i + o;
                float2 wp = _GOSnowFilletBox.xy + (tc + 0.5) * _GOSnowFilletBox.w;
                float2 e2 = min(wp - _GOSnowFilletBox.xy, _GOSnowFilletBox.xy + _GOSnowFilletBox.z - wp);
                bool inside = _GOSnowFilletBox.z > 0 && all(tc >= 0) && all(tc < res);
                float4 m = inside ? tex2Dlod(_GOSnowFillet, float4((tc + 0.5) / res, 0, 0)) : float4(0, 0, -1, 0);
                t[j] = float4(m.r * saturate((min(e2.x, e2.y) - 0.5) / 4) * k, m.g - 1000, m.b, m.a - 1000);
                wt[j] = lerp(1 - f.x, f.x, o.x) * lerp(1 - f.y, f.y, o.y);
            }
        }

        // The road map at a point on a surface at height y: (a lane's share, its wheel paths' share), 0 off the lanes, at
        // another height (a roof over the road, a road under a bridge), or over the box's last 2 m.
        float2 RoadAt(float3 w)
        {
            float2 uv = (w.xz - _GOSnowRoadBox.xy) / _GOSnowRoadBox.z;
            if (_GOSnowRoadBox.z <= 0 || any(uv <= 0) || any(uv >= 1)) return 0;
            float4 m = tex2Dlod(_GOSnowRoads, float4(uv, 0, 0));
            if (m.r <= 0) return 0;
            float2 e2 = min(w.xz - _GOSnowRoadBox.xy, _GOSnowRoadBox.xy + _GOSnowRoadBox.z - w.xz);
            float k = saturate((min(e2.x, e2.y) - 0.5) / 2) * (1 - saturate((abs(w.y - (m.b / max(m.r, 1e-3) - 1000)) - 0.6) / 0.4));
            return float2(m.r, m.g) * k;
        }

        // Both levels: the fine one round the camera, blended to the coarse over its last 1.5 m.
        // The coarse level only where the fine one doesn't hold the point whole.
        float3 Groove(float3 w, out float depth)
        {
            float k = 0;
            if (_GOSnowTrackBoxF.z > 0)
            {
                float2 e2 = min(w.xz - _GOSnowTrackBoxF.xy, _GOSnowTrackBoxF.xy + _GOSnowTrackBoxF.z - w.xz);
                k = saturate((min(e2.x, e2.y) - 0.25) / 1.5);
            }
            float3 g = 0;
            depth = 0;
            [branch] if (k < 1) g = GrooveIn(_GOSnowTracks, _GOSnowTrackBox, w, depth);
            [branch] if (k > 0)
            {
                float dF;
                float3 gF = GrooveIn(_GOSnowTracksF, _GOSnowTrackBoxF, w, dF);
                g = lerp(g, gF, k);
                depth = lerp(depth, dF, k);
            }
            return g;
        }
        float3 SH(float3 n, float4 ar, float4 ag, float4 ab, float4 br, float4 bg, float4 bb, float4 c)
        {
            float4 n4 = float4(n, 1);
            float3 r = float3(dot(ar, n4), dot(ag, n4), dot(ab, n4));
            float4 vB = n.xyzz * n.yzzx;
            r += float3(dot(br, vB), dot(bg, vB), dot(bb, vB));
            r += c.rgb * (n.x * n.x - n.y * n.y);
            return r;
        }
        float3 G(float3 x) { return max(1.055 * pow(max(x, 0), 0.416666667) - 0.055, 0); }

        // The game's own snow here: its terrain layer's texture as the terrain maps it, the mip from the footprint (m); else
        // the mean.
        float3 GameSnow(float2 xz, float fp)
        {
            if (_GOSnowGameMap.x <= 0) return _GOSnowLook.rgb;
            return tex2Dlod(_GOSnowGameTex, float4(xz * _GOSnowGameMap.xy + _GOSnowGameMap.zw, 0, max(0, log2(max(fp, 1e-4)) + _GOSnowGameRes.x))).rgb;
        }

        // A wall's foot in a fillet (n faces sideways): the snow piled against it up to the fillet's height there, its surface's
        // normal leaning out from the wall by the profile's slope at that height (h = H (1 - d/reach)^2).
        float4 WallFillet(float3 n, float3 w, float z, float4 g0, float4 g1, inout float3 nNew, inout float sNew, inout float4 dbg,
                          inout float4 dbg2)
        {
            float2 nh = n.xz;
            float nl = length(nh);
            if (n.y < -0.3 || nl < 0.5 || _GOSnowFilletBox.z <= 0 || _GOSnowTrackLook.z <= 0) return float4(g0.rgb, 0);
            nh /= nl;
            float2 front = w.xz + nh * 0.2;
            // The four texels in front: the ground there and the fillet's share, per texel (FilletTexels).
            float4 ft[4]; float fwt[4];
            FilletTexels(front, ft, fwt);
            // The ground the memory and the sky are read at: the texels' grounds weighed by their fillet's share, so it moves
            // smoothly as a texel's share comes and goes (an on/off set of texels made it jump a storey: snowpop-w3g4-win).
            float rW = 0, gW = 0;
            [unroll] for (int j = 0; j < 4; j++) { rW += fwt[j] * ft[j].r; gW += fwt[j] * ft[j].r * ft[j].g; }
            if (rW <= 1e-4) return float4(g0.rgb, 0);
            float gMean = gW / rW;
            float3 gp = float3(front.x, gMean, front.y);
            float lies = _GOSnowSwitch.z > 0.5 ? 1 : GO_KindAt(front).x;
            float level = _GOSnowAcc.x > 0.5 && GO_AccReady() && _GOSnowSwitch.w < 0.5 ? GO_AccLook(gp).snow : _GOSnowLevel.x * lies;
            float open = _GOSnowSwitch.y > 0.5 ? 1 : max(GO_Open(gp, 1), saturate(rW * 3));
            float hk = _GOSnowTrackLook.z * level * open * lies;   // a fillet's height per unit of share
            float foot = z * 2 * _GOSnowUp.w / _GOSnowClip.w;
            // Each texel's own: buried below its fillet's top, taken by how much snow it holds (H over 2 cm), so a wall's foot
            // below the ground in front doesn't flip on or off as a share crosses a line (snowpop-w3g2-win).
            float buried = 0, H = 0;
            [unroll] for (int j2 = 0; j2 < 4; j2++)
            {
                float tHj = w.y - ft[j2].g, Hj = hk * ft[j2].r;
                if (ft[j2].r <= 1e-3 || tHj < -0.15 || tHj > _GOSnowTrackLook.z) continue;
                buried += fwt[j2] * saturate((Hj - tHj) / max(0.03, 2 * foot) + 0.5) * saturate((tHj + 0.15) / 0.05) * saturate(Hj / 0.02);
                H += fwt[j2] * Hj;
            }
            float tH = w.y - gMean;   // the height over the ground in front
            if (buried < 0.01) return float4(g0.rgb, 0);
            float sl = 2 * H * sqrt(saturate(tH / max(H, 1e-3))) / max(0.1, _GOSnowFilletPar.y);
            nNew = normalize(lerp(n, normalize(float3(nh.x * sl, 1, nh.y * sl)), buried));
            sNew = lerp(g1.a, _GOSnowLook.a, buried);
            float omr = 1 - max(g1.r, max(g1.g, g1.b));
            dbg = float4(buried, level, open, 0);
            dbg2 = float4(buried, g1.a, 0, 0);
            return float4(lerp(g0.rgb, _GOSnowLook.rgb * omr, buried), 1);
        }

        // The surface after the snow: rgb the new RT0, a flag; n the new normal, s the new smoothness; for the self-test, the
        // cover's terms (dbg: the snow, the level, the openness, the textured snow; dbg2: the fresh cover, the smoothness
        // before, the game's snow texture's luminance here, the textured snow found as before W3) and the world point (y -1e5
        // where none).
        float4 Surface(int2 p, out float3 nNew, out float sNew, out float4 dbg, out float4 dbg2, out float3 wpos)
        {
            dbg = 0; dbg2 = 0; wpos = float3(0, -1e5, 0);
            float4 g0 = _GOGBuf0.Load(int3(p, 0));
            float4 g1 = _GOGBuf1.Load(int3(p, 0));
            float3 n = normalize(_GOGBuf2.Load(int3(p, 0)).xyz * 2 - 1);
            nNew = n; sNew = g1.a;
            float raw = _GOSnowDepth.Load(int3(p, 0));
            bool rev = _GOSnowCam.w > 0.5;
            if (rev ? raw <= 0 : raw >= 1) return float4(g0.rgb, 0);
            float zn = _GOSnowClip.x, zf = _GOSnowClip.y;
            float z = rev ? zn * zf / (raw * (zf - zn) + zn) : zn * zf / (zf - raw * (zf - zn));
            float vx = (2 * (p.x + 0.5) / _GOSnowClip.z - 1) * _GOSnowRight.w;
            float vy = _GOSnowRow0Up * (1 - 2 * (p.y + 0.5) / _GOSnowClip.w) * _GOSnowUp.w;
            float3 w = _GOSnowCam.xyz + z * (_GOSnowFwd.xyz + vx * _GOSnowRight.xyz + vy * _GOSnowUp.xyz);
            wpos = w;

            // Where the surface faces up: on the field's top, by the top's own slope (the fillet map's), so the cover doesn't
            // follow the pixel's normal, which shifts frame to frame as the terrain's LOD and the normal maps' mips change
            // (snow-pop on 1.1: every pop left at half cover walking had the normal's y move 0.015 or more on a slope halfway
            // up the ramp); elsewhere by the pixel's normal.
            // Per texel (FilletTexels): on this texel's top, its slope; on the ground beside its step, its fillet.
            float4 ft[4]; float fwt[4];
            FilletTexels(w.xz, ft, fwt);
            float onTop = 0, nyTop = 0, hF = 0, onGround = 0;
            [unroll] for (int j = 0; j < 4; j++)
            {
                float ot = ft[j].b >= 0 ? 1 - saturate((abs(w.y - ft[j].a) - 0.2) / 0.2) : 0;
                float og = 1 - saturate((abs(w.y - ft[j].g) - 0.3) / 0.3);
                onTop += fwt[j] * ot; nyTop += fwt[j] * ot * ft[j].b;
                hF += fwt[j] * ft[j].r * og; onGround += fwt[j] * og;
            }
            nyTop = onTop > 1e-4 ? nyTop / onTop : n.y;
            onTop *= saturate((n.y - 0.2) / 0.15) * FilletNear(w.xz);
            float up = smoothstep(0.35, 0.75, lerp(n.y, nyTop, onTop));
            if (up <= 0) return WallFillet(n, w, z, g0, g1, nNew, sNew, dbg, dbg2);
            float open = _GOSnowSwitch.y > 0.5 ? 1 : GO_Open(w, n.y) * (1 - GO_OnMover(w));   // where the sky reaches; a moving body keeps its own (W3b)
            // Buildup in corners (the owner, 2026-12-16): a fillet against a step of the field's top (a wall, an object's foot),
            // on the ground beside it. Snow reaches the step's foot there (where the field's texel reads covered) and fills
            // before the open ground; its slope rounds the normal (below).
            float2 gF = 0;
            if (hF > 1e-4)
            {
                float te = _GOSnowFilletBox.w;
                gF = float2(FilletMap(w.xz + float2(te, 0)).r - FilletMap(w.xz - float2(te, 0)).r,
                            FilletMap(w.xz + float2(0, te)).r - FilletMap(w.xz - float2(0, te)).r) / (2 * te) * onGround;
                if (_GOSnowSwitch.y < 0.5) open = max(open, saturate(hF * 3));
            }
            float snowLies = _GOSnowSwitch.z > 0.5 ? 1 : GO_KindAt(w.xz).x;
            // The cover: the ground's memory's (snow's share across the sleet band already in it), else the camera's level.
            float level = _GOSnowAcc.x > 0.5 && GO_AccReady() && _GOSnowSwitch.w < 0.5 ? GO_AccLook(w).snow : _GOSnowLevel.x * snowLies;
            // A pixel's size here (m), and the footprint the noise fades by (stretched at grazing angles: SnowNoise.cginc).
            float foot = z * 2 * _GOSnowUp.w / _GOSnowClip.w;
            float fp = GO_Footprint(foot, dot(n, normalize(_GOSnowCam.xyz - w)));
            // The drifts (soft, elongated a little, two octaves): the bumps' main slope, and the hollows the cover fills first.
            GOBumps dr = GO_BumpsZero();
            GO_Octave(dr, w.xz, float2(1.3, 2.1), 0.45, fp, float2(0, 0));
            GO_Octave(dr, w.xz, float2(4.1, 5.3), 0.25, fp, float2(7.7, 7.7));
            // The fresh cover: the cover (the level where the sky reaches, on ground facing up) against the snow's own height.
            // It fills the hollows first, and its edge (under an eave, round a parked car) is sharp and as fine as the pixels
            // up close, where the cover itself is 0.25 to 0.5 m texels (the owner: "pixelated" close to the camera); as the
            // octaves fade with distance the edge softens back to the cover itself, so nothing aliases.
            // On a lane (F16): slush, thinner, and the wheel paths nearly clear; the fillet against a kerb stays (the gutter).
            float2 rd = RoadAt(w);
            float c = level * open * up * lerp(1, lerp(_GOSnowRoadPar.x, _GOSnowRoadPar.y, rd.y), rd.x) + hF * level;
            GOBumps fe = dr;
            GO_Octave(fe, w.xz, float2(12, 12), 0.12, fp, float2(3.3, 1.9));
            float soft = lerp(0.08, 1, smoothstep(0.004, 0.03, fp));
            float hgt = lerp(0.5 * soft + 0.01, 1 - 0.5 * soft - 0.01, saturate(0.5 + fe.h));
            float fresh = c <= 0 ? 0 : saturate((c - hgt) / soft + 0.5);
            open *= snowLies;   // only where snow lies (the jungle's rain zone keeps none; a sleet band at its edge)
            // Snow already in the textures (RT0 is albedo x 0.78 for the gamma dielectric): as bright as the game's snow or
            // brighter, its blue tint or grey, not warm. The ramps sit below the spread of the game's snow texture's texels (its
            // mean 0.71, 0.78, 0.83, luminance 0.76 on 1.2, quartiles 0.74 to 0.81 in the G-buffer), so on the game's snow the
            // term is 1 on every texel. Before W3 it ramped over 0.6 to 0.75 and the snow's own chroma (0.08 to 0.16): right
            // across that spread, so each texel was its own threshold and the bumps and glints on the game's snow flickered as
            // the texels under a pixel changed (snow-pop, W3).
            float omr = 1 - max(g1.r, max(g1.g, g1.b));
            float3 alb = omr > 0.02 ? g0.rgb / omr : 0;
            float lum = dot(alb, float3(0.2126, 0.7152, 0.0722));
            float chroma = max(alb.r, max(alb.g, alb.b)) - min(alb.r, min(alb.g, alb.b));
            float refLum = dot(_GOSnowLook.rgb, float3(0.2126, 0.7152, 0.0722));
            // The game's snow is its texture's blue-white (b over r by about 0.12) or the palette's near-white (0.955): a
            // neutral grey as pale (a kerb, a pavement, concrete at 0.6 to 0.8) isn't snow, and takes the fresh cover (the
            // owner's street before W3's smooth look: the pavement only looked snowy through the old grain's sparkle).
            float snowish = max(smoothstep(_GOSnowSnowish.z, _GOSnowSnowish.w, alb.b - alb.r), smoothstep(_GOSnowSnowish.x, _GOSnowSnowish.y, lum));
            float textured = up * open * smoothstep(refLum - 0.28, refLum - 0.14, lum) * (1 - smoothstep(0.18, 0.26, chroma))
                           * (1 - smoothstep(0.03, 0.10, alb.r - alb.b)) * snowish * (1 - rd.x);   // open: not a pale floor indoors
            float texturedOld = up * open * smoothstep(0.6, 0.75, lum) * (1 - smoothstep(0.08, 0.16, chroma));
            if (_GOSnowSwitch.x > 1.5) textured = texturedOld;
            else if (_GOSnowSwitch.x > 0.5) textured = 0;
            float snow = max(fresh, textured);
            dbg = float4(snow, level, open, textured);
            dbg2 = float4(fresh, g1.a, 0, texturedOld);
            if (snow < 0.01) return float4(g0.rgb, 0);
            float3 game = GameSnow(w.xz, fp);
            dbg2.z = dot(game, float3(0.2126, 0.7152, 0.0722));

            // The shape (the owner, 2026-12-16: "It doesn't look as bumpy and noisy as ours"): snow reads as soft planes shaded
            // by the light and the AO, so the normal keeps only a faint, wind-shaped undulation metres across (two elongated
            // octaves, 5 to 12 m, about 4 degrees at most); the drifts' own slope is off by default (BumpStrength 0) and there's
            // no grain. The drifts still decide where the cover fills first.
            GOBumps bu = GO_BumpsZero();
            GO_Octave(bu, w.xz, float2(0.08, 0.13), 0.3 * _GOSnowFx.x, fp, float2(3.1, 3.1));
            GO_Octave(bu, w.xz, float2(0.2, 0.32), 0.08 * _GOSnowFx.x, fp, float2(5.1, 2.3));
            float2 slope = dr.g * _GOSnowLevel.y + bu.g;
            float slopeVar = dr.var * _GOSnowLevel.y * _GOSnowLevel.y + bu.var;
            float3 bump = float3(-slope.x, 0, -slope.y);
            // Grooves: the track map's slope (a groove's walls face inward).
            float depth;
            float3 groove = Groove(w, depth) * _GOSnowLevel.z;
            float3 fillet = -_GOSnowTrackLook.z * level * float3(gF.x, 0, gF.y);   // the fillet's surface rises toward the step
            nNew = normalize(n + snow * (bump + groove + fillet));
            // Glints (the owner, 2026-12-16: "The little sparkles only show up at certain camera angles when they hit certain
            // snow particles and are used more sparingly, not everywhere"): ice crystals in world-anchored 2 cm cells, a share
            // of the cells holding one, its facet tilted at random up to 30 degrees off the surface. A crystal lights only while
            // its facet is within about 2 degrees of the half vector between the sun and the eye, so at any view a small
            // fraction sparkle, and they move on as the camera or the sun moves. Its pixel then faces the half vector and is
            // very smooth, so the sun's own light (with its shadow) draws the sparkle: none in shade, none at night. Cells under
            // about 2.5 pixels fade out instead of growing (no shimmer far away). On 1.2's textured snow too.
            float glint = 0;
            float3 hv = 0;
            if (_GOSnowSun.w > 0.5 && dot(n, _GOSnowSun.xyz) > 0.05)
            {
                const float cs = 0.02;
                float3 gh = Hash33(floor(w / cs) + 17.0);
                hv = normalize(_GOSnowSun.xyz + normalize(_GOSnowCam.xyz - w));
                float3 t1 = normalize(cross(n, abs(n.y) < 0.99 ? float3(0, 1, 0) : float3(1, 0, 0)));
                float3 t2 = cross(n, t1);
                float cosT = 1 - gh.z * (1 - 0.8660254), sinT = sqrt(1 - cosT * cosT), phi = 6.2831853 * gh.y;
                float3 facet = cosT * n + sinT * (cos(phi) * t1 + sin(phi) * t2);
                float aligned = smoothstep(0.99905, 0.99966, dot(facet, hv));   // 2.5 to 1.5 degrees
                float sized = 1 - smoothstep(0.32, 0.42, fp / cs);
                glint = step(Hash33(floor(w / cs) + 41.0).x, _GOSnowFx.y) * aligned * sized * snow * (1 - smoothstep(30, 60, z));
            }
            // Fresh cover: toward the game's own snow (F11: one snow material; its texture as the terrain maps it, so where the
            // cover meets the game's snow there's no seam), not over the game's snow itself; packed snow a little darker.
            float3 target = game * omr * lerp(float3(1, 1, 1), _GOSnowSlush.rgb, rd.x);   // slush on a lane
            float3 rgb = lerp(g0.rgb, target, fresh * (1 - textured)) * lerp(1, _GOSnowLevel.w, depth * snow);
            float hollow = 0.5 * saturate(-bu.h / 0.2) * snow * _GOSnowFx.w;   // a faint blue in the undulation's dips
            rgb *= lerp(float3(1, 1, 1), float3(0.86, 0.92, 1.0), hollow);
            sNew = lerp(g1.a, lerp(_GOSnowLook.a, _GOSnowRoadPar.z, rd.x), fresh * (1 - textured));   // the game's snow's own (F11: its layer's, 0); slush wet
            sNew = lerp(sNew, _GOSnowTrackLook.x, saturate(depth) * snow);   // a track's floor, compacted: a little shinier
            // The faded bumps' slope as roughness (Toksvig: the lobe widens by their variance), on the snow's share.
            float a2 = pow(1 - sNew, 4) + slopeVar * snow;
            sNew = 1 - sqrt(sqrt(a2));
            if (glint > 0.5)
            {
                nNew = hv;
                sNew = _GOSnowFx.z;
            }
            return float4(rgb, 1);
        }
        ENDCG

        // 0: mask A (the new RT0, the flag)
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            float4 frag(v2f i) : SV_Target
            {
                float3 n; float s; float4 d, d2; float3 w;
                return Surface(int2(i.pos.xy), n, s, d, d2, w);
            }
            ENDCG
        }

        // 1: mask B (the new normal and smoothness)
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            float4 frag(v2f i) : SV_Target
            {
                float3 n; float s; float4 d, d2; float3 w;
                Surface(int2(i.pos.xy), n, s, d, d2, w);
                return float4(n * 0.5 + 0.5, s);
            }
            ENDCG
        }

        // 2: RT3's ambient for the new surface
        Pass
        {
            Blend One One
            ColorMask RGB
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            float4 _GOSHAr, _GOSHAg, _GOSHAb, _GOSHBr, _GOSHBg, _GOSHBb, _GOSHC;
            float4 frag(v2f i) : SV_Target
            {
                int2 p = int2(i.pos.xy);
                float4 a = _GOSnowMaskA.Load(int3(p, 0));
                if (a.a < 0.5) return 0;
                float4 b = _GOSnowMaskB.Load(int3(p, 0));
                float4 g0 = _GOGBuf0.Load(int3(p, 0));
                float3 nOld = _GOGBuf2.Load(int3(p, 0)).xyz * 2 - 1;   // un-normalised, as the composes evaluate it
                float3 nNew = b.rgb * 2 - 1;
                float3 shOld = G(max(0, SH(nOld, _GOSHAr, _GOSHAg, _GOSHAb, _GOSHBr, _GOSHBg, _GOSHBb, _GOSHC)));
                float3 shNew = G(max(0, SH(nNew, _GOSHAr, _GOSHAg, _GOSHAb, _GOSHBr, _GOSHBg, _GOSHBb, _GOSHC)));
                return float4(g0.a * (a.rgb * shNew - g0.rgb * shOld), 0);
            }
            ENDCG
        }

        // 3: RT0
        Pass
        {
            ColorMask RGB
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            float4 frag(v2f i) : SV_Target
            {
                float4 a = _GOSnowMaskA.Load(int3(int2(i.pos.xy), 0));
                clip(a.a - 0.5);
                return float4(a.rgb, 1);
            }
            ENDCG
        }

        // 4: RT1's smoothness
        Pass
        {
            ColorMask A
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            float4 frag(v2f i) : SV_Target
            {
                int2 p = int2(i.pos.xy);
                clip(_GOSnowMaskA.Load(int3(p, 0)).a - 0.5);
                return float4(0, 0, 0, _GOSnowMaskB.Load(int3(p, 0)).a);
            }
            ENDCG
        }

        // 5: RT2's normal
        Pass
        {
            ColorMask RGB
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            float4 frag(v2f i) : SV_Target
            {
                int2 p = int2(i.pos.xy);
                clip(_GOSnowMaskA.Load(int3(p, 0)).a - 0.5);
                return float4(_GOSnowMaskB.Load(int3(p, 0)).rgb, 1);
            }
            ENDCG
        }

        // 6: stamps into the track map: capsules from a to b, radius r, depth d (max blend).
        Pass
        {
            BlendOp Max
            Blend One One
            CGPROGRAM
            #pragma vertex vertStamp
            #pragma fragment fragStamp
            #pragma target 4.5
            #define GO_SNOW_STAMPS 64
            float4 _GOStampA[GO_SNOW_STAMPS];   // xyz from, w radius (m)
            float4 _GOStampB[GO_SNOW_STAMPS];   // xyz to, w depth (0 to 1)
            struct v2t { float4 pos : SV_POSITION; float2 w : TEXCOORD0; nointerpolation float4 a : TEXCOORD1; nointerpolation float4 b : TEXCOORD2; };
            v2t vertStamp(uint vid : SV_VertexID)
            {
                uint s = vid / 6u, corner = vid % 6u;
                float4 A = _GOStampA[s], B = _GOStampB[s];
                float reach = 1.9 * A.w + 3 * _GOSnowTrackBox.w;   // the rim's end, and the ground's height 3 texels past it
                float2 lo = min(A.xz, B.xz) - reach, hi = max(A.xz, B.xz) + reach;
                uint cid = corner < 3u ? corner : corner == 3u ? 0u : corner == 4u ? 2u : 3u;
                float2 q = float2(cid == 2u || cid == 3u ? hi.x : lo.x, cid == 1u || cid == 2u ? hi.y : lo.y);
                v2t o;
                float2 uv = (q - _GOSnowTrackBox.xy) / _GOSnowTrackBox.z;
                o.pos = float4(uv * 2 - 1, 0.5, 1);
                #if UNITY_UV_STARTS_AT_TOP
                o.pos.y = -o.pos.y;
                #endif
                o.w = q; o.a = A; o.b = B;
                return o;
            }
            float4 fragStamp(v2t i) : SV_Target
            {
                float2 ab = i.b.xz - i.a.xz;
                float h = saturate(dot(i.w - i.a.xz, ab) / max(1e-6, dot(ab, ab)));
                float d = length(i.w - (i.a.xz + h * ab));
                float x = d / i.a.w;
                float k = 1 - smoothstep(0.55, 1.0, x);   // a flat floor, soft walls
                // Pushed snow just outside, its outer slope over 0.75 radii: over 0.3 (4 cm for a tyre) it was about a fine
                // texel wide, and the bilinear map's slope steps at each texel, so a track running across the grid showed a
                // serrated outer edge (snowlook-a34-win, a6-win). The ground's height written out 3 texels past it, so the
                // surface's cubic read (4 texels a side) of a groove or rim never takes an unwritten texel's height.
                float rim = smoothstep(0.8, 1.1, x) * (1 - smoothstep(1.15, 1.9, x));
                clip(1.9 * i.a.w + 3 * _GOSnowTrackBox.w - d);
                float y = lerp(i.a.y, i.b.y, h);
                return float4(i.b.w * k, y + 1000, i.b.w * rim, 0);
            }
            ENDCG
        }

        // 7: refill while it snows: the depth and the rim x the factor
        Pass
        {
            Blend DstColor Zero
            ColorMask RB
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float _GOSnowRefill;
            float4 frag(v2f i) : SV_Target { return float4(_GOSnowRefill, 1, _GOSnowRefill, 1); }
            ENDCG
        }

        // 8: the old map, re-centred: _GOSnowOld at the new texel's world place, nothing outside it
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            sampler2D _GOSnowOld;
            float4 _GOSnowOldBox;   // the old map's box (xy low corner, z size)
            float4 frag(v2f i) : SV_Target
            {
                // A pixel's row and the texture's row agree on both APIs (row 0 is the first in memory and v = 0).
                float2 uvNew = i.pos.xy / (_GOSnowTrackBox.z / _GOSnowTrackBox.w);
                float2 w = _GOSnowTrackBox.xy + uvNew * _GOSnowTrackBox.z;
                float2 uv = (w - _GOSnowOldBox.xy) / _GOSnowOldBox.z;
                if (any(uv <= 0) || any(uv >= 1)) return float4(0, 0, 0, 0);
                return tex2Dlod(_GOSnowOld, float4(uv, 0, 0));
            }
            ENDCG
        }

        // 9: the self-test's: the cover's terms at the centre of each block of pixels (the snow, the level, the openness, the
        // textured snow), from the G-buffer as the masks saw it
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            float4 frag(v2f i) : SV_Target
            {
                int b = (int)_GOSnowDebug.x;
                float3 n; float s; float4 d, d2; float3 w;
                Surface(int2(i.pos.xy) * b + b / 2, n, s, d, d2, w);
                return d;
            }
            ENDCG
        }

        // 10: the self-test's: the world point there (y -1e5 where there's none) and the luminance of the RT0 after the snow
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            float4 frag(v2f i) : SV_Target
            {
                int b = (int)_GOSnowDebug.x;
                float3 n; float s; float4 d, d2; float3 w;
                float4 c = Surface(int2(i.pos.xy) * b + b / 2, n, s, d, d2, w);
                return float4(w, dot(c.rgb, float3(0.2126, 0.7152, 0.0722)));
            }
            ENDCG
        }

        // 11: the self-test's: the albedo there before the snow (gamma, RT0 over 1 - the specular), and the normal's y
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            float4 frag(v2f i) : SV_Target
            {
                int2 p = int2(i.pos.xy) * (int)_GOSnowDebug.x + (int)_GOSnowDebug.x / 2;
                float4 g0 = _GOGBuf0.Load(int3(p, 0));
                float4 g1 = _GOGBuf1.Load(int3(p, 0));
                float ny = _GOGBuf2.Load(int3(p, 0)).y * 2 - 1;
                float omr = 1 - max(g1.r, max(g1.g, g1.b));
                return float4(omr > 0.02 ? g0.rgb / omr : 0, ny);
            }
            ENDCG
        }

        // 12: the self-test's: the fresh cover, the smoothness before, the game's snow texture's luminance there, the textured
        // snow found as before W3
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            float4 frag(v2f i) : SV_Target
            {
                int b = (int)_GOSnowDebug.x;
                float3 n; float s; float4 d, d2; float3 w;
                Surface(int2(i.pos.xy) * b + b / 2, n, s, d, d2, w);
                return d2;
            }
            ENDCG
        }

        // 13: the fine level, re-centred: _GOSnowOld at the new texel's world place, the coarse level where the old one didn't
        // reach (or there was none: its box's size negative)
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            sampler2D _GOSnowOld, _GOSnowCoarse;
            float4 _GOSnowOldBox, _GOSnowCoarseBox;
            float4 frag(v2f i) : SV_Target
            {
                float2 uvNew = i.pos.xy / (_GOSnowTrackBox.z / _GOSnowTrackBox.w);
                float2 w = _GOSnowTrackBox.xy + uvNew * _GOSnowTrackBox.z;
                float2 uv = (w - _GOSnowOldBox.xy) / _GOSnowOldBox.z;
                if (_GOSnowOldBox.z > 0 && all(uv > 0) && all(uv < 1)) return tex2Dlod(_GOSnowOld, float4(uv, 0, 0));
                float2 uc = (w - _GOSnowCoarseBox.xy) / _GOSnowCoarseBox.z;
                if (any(uc <= 0) || any(uc >= 1)) return float4(0, 0, 0, 0);
                return tex2Dlod(_GOSnowCoarse, float4(uc, 0, 0));
            }
            ENDCG
        }

        // 14: the fillet map round the camera, from the field's fine tops (25 texels round each): r the fillet's share, (1 -
        // d/reach)^2 at d from the nearest step (a texel higher than the ground beside it by the step, more the further off for
        // slopes; a soft minimum over the steps' squares, so the contour is round), less on the windward side, fading 0.3 m in
        // under the step; g the ground beside it + 1000; b the top's normal y from its neighbours that aren't steps (-1 when
        // an axis has none); a the top + 1000. Nothing drawn: (0, 0, -1, 0).
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 4.5
            float4 frag(v2f i) : SV_Target
            {
                float2 p = _GOSnowFilletBox.xy + i.pos.xy * _GOSnowFilletBox.w;
                if (!GO_HasMap()) return float4(0, 0, -1, 0);
                float te = _GOOccLayer.z;
                int2 c0 = (int2)floor(p / te);
                float tops[25];
                float gr = 1e9;
                [unroll] for (int k = 0; k < 25; k++)
                {
                    int2 d = int2((uint)k % 5u, (uint)k / 5u) - 2;
                    bool ok;
                    float t = GO_Fetch(0, c0 + d, ok).x;
                    tops[k] = ok && t > -1000 ? t : -1e9;
                    if (tops[k] > -1e8 && abs(d.x) <= 1 && abs(d.y) <= 1) gr = min(gr, tops[k]);
                }
                float t0 = tops[12];
                if (t0 < -1e8 || gr > 1e8) return float4(0, 0, -1, 0);
                float step = _GOSnowFilletPar.x, reach = _GOSnowFilletPar.y;
                float wsum = 0, dOpen = 1e9;
                float2 toStep = 0;
                [unroll] for (int k2 = 0; k2 < 25; k2++)
                {
                    if (tops[k2] < -1e8) continue;
                    int2 d = int2((uint)k2 % 5u, (uint)k2 / 5u) - 2;
                    float2 lo = (float2)(c0 + d) * te;
                    float2 q = clamp(p, lo, lo + te);
                    float bd = length(p - q);
                    if (tops[k2] > gr + step + 0.6 * bd)
                    {
                        float e = exp(-bd / 0.06);
                        wsum += e;
                        if (bd > 1e-4) toStep += e * (q - p) / bd;
                    }
                    else dOpen = min(dOpen, bd);
                }
                float h = 0;
                if (wsum > 0)
                {
                    float dist = max(0, -0.06 * log(wsum));
                    h = 1 - saturate(dist / reach);
                    h *= h * (1 - saturate(dOpen / 0.3));
                    float tl = length(toStep);
                    if (tl > 0.2 * wsum) h *= lerp(1, _GOSnowTrackLook.w, saturate(dot(toStep / tl, _GOSnowFilletPar.zw)));
                }
                // The top's slope from the neighbours that aren't steps (one-sided beside a wall).
                float sx = 0, nx = 0, sz = 0, nz = 0;
                if (tops[13] > -1e8 && abs(tops[13] - t0) < step) { sx += tops[13] - t0; nx += 1; }
                if (tops[11] > -1e8 && abs(t0 - tops[11]) < step) { sx += t0 - tops[11]; nx += 1; }
                if (tops[17] > -1e8 && abs(tops[17] - t0) < step) { sz += tops[17] - t0; nz += 1; }
                if (tops[7] > -1e8 && abs(t0 - tops[7]) < step) { sz += t0 - tops[7]; nz += 1; }
                float ny = -1;
                if (nx > 0 && nz > 0)
                {
                    float gx = sx / (nx * te), gz = sz / (nz * te);
                    ny = rsqrt(1 + gx * gx + gz * gz);
                }
                return float4(h, gr + 1000, ny, t0 + 1000);
            }
            ENDCG
        }

        // 15: the road map: each lane segment from a to b (its path), a capsule LaneHalf wide: r its share (soft at the edge), g
        // its two wheel paths', b the lane's height x r + 1000 x r (so the blend keeps the height of what it keeps), a 1. Max blend.
        Pass
        {
            BlendOp Max
            Blend One One
            CGPROGRAM
            #pragma vertex vertRoad
            #pragma fragment fragRoad
            #pragma target 4.5
            float4 _GORoadA[64];   // xyz from
            float4 _GORoadB[64];   // xyz to
            struct v2r { float4 pos : SV_POSITION; float2 w : TEXCOORD0; nointerpolation float3 a : TEXCOORD1; nointerpolation float3 b : TEXCOORD2; };
            v2r vertRoad(uint vid : SV_VertexID)
            {
                uint s = vid / 6u, corner = vid % 6u;
                float3 A = _GORoadA[s].xyz, B = _GORoadB[s].xyz;
                float r = _GOSnowRoadLane.x + 0.3;
                float2 lo = min(A.xz, B.xz) - r, hi = max(A.xz, B.xz) + r;
                uint cid = corner < 3u ? corner : corner == 3u ? 0u : corner == 4u ? 2u : 3u;
                float2 q = float2(cid == 2u || cid == 3u ? hi.x : lo.x, cid == 1u || cid == 2u ? hi.y : lo.y);
                v2r o;
                float2 uv = (q - _GOSnowRoadBox.xy) / _GOSnowRoadBox.z;
                o.pos = A.y < -9000 ? float4(0, 0, -2, 1) : float4(uv * 2 - 1, 0.5, 1);
                #if UNITY_UV_STARTS_AT_TOP
                o.pos.y = -o.pos.y;
                #endif
                o.w = q; o.a = A; o.b = B;
                return o;
            }
            float4 fragRoad(v2r i) : SV_Target
            {
                float2 ab = i.b.xz - i.a.xz;
                float h = saturate(dot(i.w - i.a.xz, ab) / max(1e-6, dot(ab, ab)));
                float2 off = i.w - (i.a.xz + h * ab);
                float d = length(off);
                float lh = _GOSnowRoadLane.x;
                float lane = 1 - smoothstep(lh - 0.4, lh + 0.2, d);
                clip(lane - 1e-3);
                float2 dir = ab * rsqrt(max(1e-6, dot(ab, ab)));
                float across = abs(dir.x * off.y - dir.y * off.x);   // from the path, sideways
                float wh = _GOSnowRoadLane.z;
                float wheel = 1 - smoothstep(0.5 * wh, wh, abs(across - _GOSnowRoadLane.y));
                float y = lerp(i.a.y, i.b.y, h);
                return float4(lane, wheel * lane, (y + 1000) * lane, 1);
            }
            ENDCG
        }
    }
}
