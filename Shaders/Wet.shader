// Ground wetness in rain (Wetness.cs; the owner: "what really sells it is the ground wetness and ground hitting effect", then
// "try to make the wetness look like actual pbr wet with displacement and everything"). After Lagarde's "Water drop" 2a, 2b
// and 3a: two states of wet.
//   Damp: porous surfaces soak the water up, so they darken and gain only a little smoothness (the owner on a soaked hill:
//   "this shiny hill looks unrealistic"); sealed ones get a film and a sheen, thinner on slopes. Porosity() says which.
//   Standing water, on flat open ground only: a water layer (F0 0.02, nearly mirror-smooth, its normal level, the albedo
//   under it darker), filling a micro-height field from its low parts, so its edges follow the bumps; rain rings ripple it.
//   Walls in the rain get faint running drips.
// The "displacement" is the normal and the smoothness only (a G-buffer pass can't move geometry): a micro-height field of
// millimetre bumps in world space, built not to shimmer (the owner, on the first try at a grazing angle: "this bump mapping
// at shallow angle looks terrible and doesn't have enough resolution"): simplex noise with exact derivatives (no lattice),
// a physical slope (a few degrees), octaves down to 4 mm near the camera, and every octave, ripple and drip faded out as a
// pixel's footprint (stretched along the view at grazing angles) nears its size, its slopes going into the roughness
// instead (LEAN/Toksvig), so far wet ground turns into a soft sheen. The game's own normals get the same (Kaplanyan's
// specular anti-aliasing from their change between pixels), so raised smoothness doesn't make creases sparkle.
// At BeforeReflections, before the AO compose and after the fresh snow (the snow owns the pixels it covers: they're left
// alone here), so the reflections pass and every light see the wet surface, and the compose's ambient maths stays exact.
// Per camera, full-screen triangles, no viewport (T1).
//   Pass 0, mask A (ARGB32): r RT0's factor / 1.25 (the darkening, and the diffuse's share for the new F0), g the standing
//   water's share (RT1 goes to water's F0 by it), a 1 where the pixel changes. Pass 1, mask B (ARGBHalf: a mirror-smooth
//   puddle needs its normal finer than 8 bits): the new normal x 0.5 + 0.5, a the new smoothness.
//   Pass 2, RT3: += matOcc x (new RT0 x G(SH(new n)) - old RT0 x G(SH(old n))): the ambient the G-buffer pass wrote follows
//   the new surface, so the AO and linear composes (which read the new RT0 and RT2) stay exact (as the snow's).
//   Passes 3 to 6: RT0 x the factor, RT1's colour toward water's F0, RT1's smoothness, RT2's normal (unchanged pixels kept).
// Wet reflections (Wetness.cs's second buffer, at AfterLighting, before the linear encode): the lit frame is there, in the
// light the path works in (linear on the linear path, the game's gamma otherwise), so the reflections are added in the same
// light and get encoded, tone-mapped and bloomed with everything else.
//   Passes 10 to 17 are the reflections (a Hi-Z trace, a temporal resolve and a filter shaped like the GGX lobe; described
//   in WetSsr.cginc, which holds them). Passes 7 to 9 are the old path, kept for the self-test's comparison (Wetness.SsrOld):
//   Pass 7, the trace (half or full size): from each smooth wet pixel the mirror ray marched on the depth in screen space,
//   jittered per pixel (interleaved gradient noise, fixed: nothing crawls), refined by bisection; rgb the colour it meets x
//   a confidence, a the confidence (edges, distance, rays toward the camera fade), -1 where nothing was traced.
//   Pass 8, the streak, twice (fine steps, then coarse: taps squared samples): a blur along the screen's vertical as long
//   as the GGX lobe's spread in elevation (about 2a radians at roughness a: the long streaks of lamps on a wet road), only
//   over the same surface (alike normal and depth).
//   Pass 9, onto RT3: the trace upsampled by depth, through Unity's own environment term (BRDF1: surface reduction x
//   FresnelLerp(F0, F90, n.v) x occlusion) in the path's space, replacing that share of the reflection Unity's reflections
//   pass added (_CameraReflectionsTexture): + w x (spec x hit - confidence x probe). Where the ray missed, the probe stays.
//   Debug (the self-test's): mask A's b and a hold frac(world x) and frac(world y) of the reconstructed position.
Shader "Hidden/GraphicsOverhaul/Wet"
{
    SubShader
    {
        ZTest Always ZWrite Off Cull Off

        CGINCLUDE
        #include "UnityCG.cginc"
        #include "Accumulation.cginc"   // and Occlusion.cginc
        Texture2D<float4> _GOWetMask;     // mask A
        Texture2D<float4> _GOWetMaskB;    // mask B
        Texture2D<float4> _GOWetSnowMask; // the fresh snow's mask A (a: the snow changed the pixel)
        Texture2D<float> _GOWetDepth;     // ResolvedDepth
        Texture2D<float4> _GOGBuf0;       // RT0: diffuse colour, occlusion
        Texture2D<float4> _GOGBuf1;       // RT1: specular colour, smoothness
        Texture2D<float4> _GOGBuf2;       // RT2: world normal x 0.5 + 0.5
        float4 _GOWetCam;                 // xyz the camera's position, w 1 reversed Z
        float4 _GOWetRight, _GOWetUp, _GOWetFwd;   // the camera's axes; w of right tan(half fov x), of up tan(half fov y),
                                                   // of forward 1 when a test forces the level (then wet wherever it's open)
        float4 _GOWetClip;                // x near, y far, z width, w height (pixels)
        float _GOWetRow0Up;               // 1: row 0 is the top of the view, -1 the bottom (the self-test finds which)
        float4 _GOWetLevel;               // x the wetness (0 to 1), y a porous surface's albedo factor soaked (linear), z a sealed surface's wet smoothness, w standing water's smoothness
        float4 _GOWetPuddle;              // x the standing water's fill (0 to 1), y the depressions' noise scale (1/m), z the share of flat open ground covered at full fill, w the share heavy rain adds (a running film)
        float4 _GOWetLook;                // x a porous surface's wet smoothness, y the bumps' slope (RMS per octave), z the albedo's factor under standing water, w water's F0 as RT1 holds it (sRGB-encoded 0.02)
        float4 _GOWetRain;                // x the rain now (0 to 1: the ripples' and drips' rate), y time (s), z the ripples' strength, w the drips' strength
        float4 _GOWetAcc;                 // x 1: the wetness, standing water and porosity per texel from the ground's memory (Accumulation.cginc)
        float4 _GOWetShape;               // x the depressions' depth (m), y the specular anti-aliasing's screen variance, z its cap (added roughness squared), w 1: the snow's mask is current
        float _GOWetDebug;                // 1: the debug mask (no writes)

        struct v2f { float4 pos : SV_POSITION; };
        v2f vert(uint id : SV_VertexID)
        {
            v2f o;
            float2 uv = float2((id << 1) & 2, id & 2);
            o.pos = float4(uv * 2 - 1, 0.5, 1);
            return o;
        }

        // Integer hashes: world coordinates reach thousands of metres and the finest detail is millimetres, where a sine
        // hash loses its precision and repeats.
        uint HashU(uint2 q)
        {
            uint h = q.x * 0x8da6b343u ^ q.y * 0xd8163841u;
            h ^= h >> 16; h *= 0x7feb352du;
            h ^= h >> 15; h *= 0x846ca68bu;
            h ^= h >> 16;
            return h;
        }
        float Hash(float2 p) { return (HashU((uint2)(int2)p) >> 8) * (1.0 / 16777216.0); }
        float4 Hash4(float2 p)
        {
            uint h = HashU((uint2)(int2)p);
            uint h2 = HashU(uint2(h, 0x9e3779b9u));
            return float4(h >> 8, (h2 >> 8), (h & 0xffffu) << 8, (h2 & 0xffffu) << 8) * (1.0 / 16777216.0);
        }
        // 2D simplex noise with its exact gradient (Gustavson's, a hashed direction per corner): a triangle lattice and
        // smooth radial falloffs, so the slopes show no square grid (value noise's slopes do, as diamonds). About -0.7 to
        // 0.7 (sd 0.38); d its gradient per unit of x (RMS 2.58). Checked offline against finite differences.
        void SimplexCorner(float2 c, float2 xc, inout float v, inout float2 d)
        {
            float t = max(0, 0.5 - dot(xc, xc));
            float a = Hash(c) * 6.2831853;
            float2 g = float2(cos(a), sin(a));
            float t2 = t * t, gd = dot(g, xc);
            v += t2 * t2 * gd;
            d += t2 * t2 * g - 8 * t2 * t * gd * xc;
        }
        float Simplex(float2 x, out float2 d)
        {
            const float F2 = 0.366025404, G2 = 0.211324865;
            float2 i = floor(x + (x.x + x.y) * F2);
            float2 x0 = x - i + (i.x + i.y) * G2;
            float2 o = x0.x > x0.y ? float2(1, 0) : float2(0, 1);
            float v = 0; d = 0;
            SimplexCorner(i, x0, v, d);
            SimplexCorner(i + o, x0 - o + G2, v, d);
            SimplexCorner(i + 1, x0 - 1 + 2 * G2, v, d);
            d *= 70;
            return 70 * v;
        }
        // The depressions standing water gathers in (metres, mean 0): a slow noise, two octaves; g its gradient (m/m).
        float Depressions(float2 xz, out float2 g)
        {
            float k = _GOWetPuddle.y, depth = _GOWetShape.x;
            float2 d1, d2;
            float v = 0.65 * Simplex(xz * k, d1) + 0.35 * Simplex(xz * k * 2.7 + 17.3, d2);
            g = depth * k * (0.65 * d1 + 0.35 * 2.7 * d2);
            return depth * v;
        }
        // The micro-height field, paving and asphalt unevenness: six octaves of simplex noise from 1 m to 4 mm, each turned
        // and shifted (no shared lattice), each the same slope (_GOWetLook.y RMS, about 1.4 degrees; all together about 3.5:
        // millimetres high). Each octave fades as a pixel's footprint grows from a sixth to two fifths of its wavelength (it
        // would shimmer), and the slope it would have drawn goes to var (mean-square slope, for the roughness) and its height
        // to hvar (for the water's edge). h in metres (mean 0), g its gradient (m/m).
        float Micro(float2 x, float foot, out float2 g, out float var, out float hvar)
        {
            float slope = _GOWetLook.y;
            float h = 0; g = 0; var = 0; hvar = 0;
            float lambda = 1.0;
            [unroll] for (int k = 0; k < 6; k++)
            {
                float amp = slope * lambda / 2.58;   // the height that gives that slope
                float f = 1 - smoothstep(lambda / 6, lambda * 0.4, foot);
                var += (1 - f * f) * slope * slope;
                hvar += (1 - f * f) * (0.38 * amp) * (0.38 * amp);
                [branch] if (f > 0)
                {
                    float a = 0.6 * k + 0.3, c = cos(a), s = sin(a);
                    float2 r = float2(c * x.x - s * x.y, s * x.x + c * x.y) / lambda + 17.17 * k;
                    float2 d;
                    float v = Simplex(r, d);
                    h += amp * f * v;
                    g += amp * f / lambda * float2(c * d.x + s * d.y, c * d.y - s * d.x);
                }
                lambda /= 3;
            }
            return h;
        }
        // The field's whole height sd (m): the depressions' (their sum's sd is 0.28 of the depth) and the bumps'.
        float FieldSd() { float a = 0.28 * _GOWetShape.x, b = 0.1562 * _GOWetLook.y; return sqrt(a * a + b * b); }
        // Rain on standing water: rings from drops in two layers of 0.3 m cells, each cell one drop a period (0.8 s) at a
        // random place and time, a share of the cells by the rain; a damped wave packet of 4 cm wavelength runs out at
        // 0.22 m/s and fades as it grows. Returns the water's slope (gradient), about 1 at a fresh ring's steepest; its
        // mean square is about 0.0143 x the rate (measured offline), which the roughness takes where the rings fade.
        float2 Ripples(float2 xz, float time, float rate)
        {
            const float cell = 0.3, period = 0.8, speed = 0.22, k = 6.2832 / 0.04, width = 0.025;
            float2 g = 0;
            [unroll] for (int layer = 0; layer < 2; layer++)
            {
                float2 x = xz / cell + layer * float2(0.43, 0.71);
                float2 i0 = floor(x);
                [unroll] for (int j = -1; j <= 1; j++)
                [unroll] for (int m = -1; m <= 1; m++)
                {
                    float2 c = i0 + float2(m, j);
                    float4 h = Hash4(c + layer * 7919.0);
                    if (h.w <= rate)
                    {
                        float t = frac(time / period + h.z);           // the drop's age, 0 to 1
                        float2 d = (x - c - 0.2 - 0.6 * h.xy) * cell;   // metres from where it fell
                        float r = length(d);
                        float y = r - t * period * speed;               // from the ring's crest
                        float env = exp(-y * y / (width * width)) * (1 - t) * (1 - t);
                        float slope = (cos(k * y) - 2 * y / (k * width * width) * sin(k * y)) * env;
                        g += slope * d / max(r, 1e-4);
                    }
                }
            }
            return g;
        }
        // A wall's drips: thin runs (6 cm columns, a share of them by the rain) whose heads slide down at 0.25 to 0.7 m/s,
        // wettest just behind the head. u along the wall (m), v the height (m). Returns the run's strength; x the place
        // across it (-1 to 1, for the rounded profile).
        float Drip(float u, float v, float time, float rate, out float x)
        {
            const float col = 0.06, len = 1.8;
            float ci = floor(u / col);
            float4 h = Hash4(float2(ci, 7.0));
            float speed = lerp(0.25, 0.7, h.y);
            float a = frac((v + speed * time) / len + h.z) * len;   // metres above the head
            x = (frac(u / col) - (0.3 + 0.4 * h.x)) / 0.16;
            float across = 1 - smoothstep(0.4, 1.0, abs(x));
            return step(h.w, 0.45 * rate) * across * exp(-a / 0.35);
        }

        // Where the sky reaches: Occlusion.cginc (one reader for every effect).
        float Top(float2 xz) { return GO_Top(xz); }
        float Slack(float ny) { return GO_Slack(ny); }
        bool InMap(float2 xz) { return GO_InMap(xz); }

        bool Background(float raw) { return _GOWetCam.w > 0.5 ? raw <= 0 : raw >= 1; }
        float LinearZ(float raw)
        {
            float n = _GOWetClip.x, f = _GOWetClip.y;
            return _GOWetCam.w > 0.5 ? n * f / (raw * (f - n) + n) : n * f / (f - raw * (f - n));
        }
        // A pixel's world position at view depth z (the camera's axes; Row0Up says which way the rows run).
        float3 WorldAt(float2 p, float z)
        {
            float vx = (2 * (p.x + 0.5) / _GOWetClip.z - 1) * _GOWetRight.w;
            float vy = _GOWetRow0Up * (1 - 2 * (p.y + 0.5) / _GOWetClip.w) * _GOWetUp.w;
            return _GOWetCam.xyz + z * (_GOWetFwd.xyz + vx * _GOWetRight.xyz + vy * _GOWetUp.xyz);
        }
        // WorldAt's inverse: the pixel coordinate (continuous, a pixel's centre at +0.5) and the view depth.
        float2 ToPixel(float3 x, out float zf)
        {
            float3 d = x - _GOWetCam.xyz;
            zf = dot(d, _GOWetFwd.xyz);
            float vx = dot(d, _GOWetRight.xyz) / zf, vy = dot(d, _GOWetUp.xyz) / zf;
            return float2((vx / _GOWetRight.w + 1) * 0.5 * _GOWetClip.z, (1 - _GOWetRow0Up * vy / _GOWetUp.w) * 0.5 * _GOWetClip.w);
        }
        float Max3(float3 c) { return max(c.r, max(c.g, c.b)); }

        // How porous a surface is, 0 sealed to 1 soaking (Lagarde: porous ones darken and barely shine, sealed ones get a
        // film). The game's materials can't say: the terrain layers' smoothness is 0 and the main diffuse shader has none,
        // so asphalt and grass look alike there. For now from the albedo (RT0 / (1 - F0), sRGB): greens (vegetation) and
        // earthy colours soak; greys by brightness, dark asphalt nearly sealed, pale stone and concrete mostly porous;
        // strong vivid colours (paint, plastic) sealed; anything smooth in the G-buffer sealed. One function, so the
        // surface's own porosity (Porosity.cginc: the ground's labels, later its PBR material) can take over where it says.
        float Porosity(float3 alb, float smooth)
        {
            float mx = Max3(alb), mn = min(alb.r, min(alb.g, alb.b));
            float sat = (mx - mn) / max(mx, 1e-3);
            float colour = smoothstep(0.1, 0.22, sat);
            float veg = saturate(6 * (alb.g - max(alb.r, alb.b)) / max(mx, 1e-3));
            float earth = saturate(4 * (min(alb.r, alb.g) - alb.b) / max(mx, 1e-3));
            float vivid = smoothstep(0.65, 0.85, sat) * smoothstep(0.3, 0.55, mx) * (1 - veg);
            float p = lerp(0.3, 0.8, smoothstep(0.2, 0.5, mx));   // greys
            p = lerp(p, 0.9, earth * colour);
            p = lerp(p, 1.0, veg * colour);
            p = lerp(p, 0.15, vivid);
            return p * (1 - smoothstep(0.3, 0.6, smooth));
        }

        // Specular anti-aliasing (Kaplanyan's): where the G-buffer's normal turns fast between neighbouring pixels (the
        // flat-shaded creases, small far geometry), a raised smoothness would sparkle; the turn, as a slope variance, goes
        // into the roughness (added to roughness squared, capped). Neighbours at another depth (another object) don't count.
        float NormalVariance(int2 p, float3 n, float z)
        {
            int2 lim = int2(_GOWetClip.zw) - 1;
            float sum = 0;
            [unroll] for (int axis = 0; axis < 2; axis++)
            {
                float acc = 0, cnt = 0;
                [unroll] for (int sgn = -1; sgn <= 1; sgn += 2)
                {
                    int2 q = clamp(p + (axis == 0 ? int2(sgn, 0) : int2(0, sgn)), int2(0, 0), lim);
                    float zq = LinearZ(_GOWetDepth.Load(int3(q, 0)));
                    if (abs(zq - z) < 0.1 * z + 0.05)
                    {
                        float3 d = normalize(_GOGBuf2.Load(int3(q, 0)).xyz * 2 - 1) - n;
                        acc += dot(d, d); cnt += 1;
                    }
                }
                sum += cnt > 0 ? acc / cnt : 0;
            }
            return min(2 * _GOWetShape.y * sum, _GOWetShape.z);
        }
        // Smoothness to and from roughness squared (Unity's: roughness = (1 - smoothness)^2).
        float Rough2(float s) { float r = (1 - s) * (1 - s); return r * r; }
        float FromRough2(float r2) { return 1 - sqrt(sqrt(max(r2, 0))); }

        struct WetOut
        {
            bool on;         // the pixel changes
            float factor;    // RT0's factor
            float water;     // the standing water's share
            float3 n;        // the new normal
            float s;         // the new smoothness
        };

        // The wet surface at pixel p (the normal and smoothness only when asked: they cost the ripples and the specular
        // anti-aliasing).
        WetOut Surface(int2 p, bool wantNormal)
        {
            WetOut o;
            o.on = false; o.factor = 1; o.water = 0; o.n = float3(0, 1, 0); o.s = 0;
            if (_GOWetShape.w > 0.5 && _GOWetSnowMask.Load(int3(p, 0)).a > 0.5) return o;   // the snow's pixel
            float raw = _GOWetDepth.Load(int3(p, 0));
            if (Background(raw)) return o;
            float z = LinearZ(raw);
            float3 w = WorldAt(p, z);
            float4 g0 = _GOGBuf0.Load(int3(p, 0));
            float4 g1 = _GOGBuf1.Load(int3(p, 0));
            float3 n = normalize(_GOGBuf2.Load(int3(p, 0)).xyz * 2 - 1);
            o.n = n; o.s = g1.a;

            // Where rain reaches: up-facing at the map's top; a wall if the point 0.6 m out from it is open above.
            float up = saturate(n.y * 2.5);
            float open, atTop = 1;
            float level = _GOWetLevel.x, fillHere = _GOWetPuddle.x;
            float2 por = 0;
            if (InMap(w.xz))
            {
                float topHere = Top(w.xz);
                float topOut = Top(w.xz + n.xz * 0.6);
                float openUp = GO_Open(w, n.y);   // each texel answers, then they blend (no leak under roof edges)
                if (_GOWetAcc.x > 0.5 && GO_AccReady())
                {
                    // What this texel holds (its kind's share already in it), off the top the open sky's.
                    GOAccLook acc = GO_AccLook(w);
                    level = acc.level; fillHere = acc.fill; por = acc.por;
                }
                else openUp *= max(GO_KindAt(w.xz).y, _GOWetFwd.w);   // only where rain lies (not on the snow beside the jungle)
                float openOut = saturate((w.y - topOut + 0.35) / 0.25);
                open = lerp(openOut * 0.6, openUp, up);
                // Standing water only on the surface the map sees from above (it leaves out cars and people, so their
                // roofs, a metre or more over it, get none; where nothing was drawn, as open).
                atTop = topHere < -900 ? 1 : 1 - saturate((abs(w.y - topHere) - 0.3) / 0.3);
            }
            else open = GO_HasMap() ? lerp(0.6, 1, up) : 0;   // past the map: outdoors; no map at all: nothing (safe)
            float wet = level * open * saturate(n.y + 1.2);   // undersides stay dry
            if (wet < 0.002) return o;
            o.on = true;

            float3 V = normalize(w - _GOWetCam.xyz);
            float nv = max(abs(dot(n, V)), 0.05);
            // A pixel's footprint on this surface (m), the long way: stretched along the view at grazing angles.
            float foot = z * 2 * _GOWetUp.w / _GOWetClip.w / nv;
            float smooth = g1.a;
            float m0 = Max3(g1.rgb);
            float porous = Porosity(m0 < 0.98 ? g0.rgb / (1 - m0) : g0.rgb, smooth);
            porous = lerp(porous, por.x, por.y);   // the surface's own where it says (Porosity.cginc), the albedo's hint where it doesn't
            float rain = _GOWetRain.x;

            // The micro-height field on the surface's plane (the plane nearest its normal).
            float3 a3 = abs(n), T, B; float2 uv;
            if (a3.y >= a3.x && a3.y >= a3.z) { T = float3(1, 0, 0); B = float3(0, 0, 1); uv = w.xz; }
            else if (a3.x >= a3.z) { T = float3(0, 0, 1); B = float3(0, 1, 0); uv = w.zy; }
            else { T = float3(1, 0, 0); B = float3(0, 1, 0); uv = w.xy; }
            float2 gh; float bumpVar, hVar;
            float h = Micro(uv, foot, gh, bumpVar, hVar);
            float sd = FieldSd();

            // Standing water on flat open ground: a level rising through the depressions and the bumps until the share of
            // ground under it (a normal quantile of the field) is the fill x the cover, more in hard rain (a running film);
            // the edge as wide as the height a pixel spans, so far puddles blend instead of flickering.
            float flat = smoothstep(0.93, 0.97, n.y);
            float zg = h, water = 0;
            float2 gz = gh;
            if (flat > 0 && fillHere > 0)
            {
                float2 gd;
                zg += Depressions(w.xz, gd);
                gz += gd;
                float q = clamp(fillHere * saturate(_GOWetPuddle.z + _GOWetPuddle.w * rain), 0, 0.97);
                if (q > 0.002)
                {
                    float wl = sd * log(q / (1 - q)) / 1.702;   // the logistic stand-in for the normal quantile
                    float gf = length(gz) * foot;
                    float e = sqrt(gf * gf + 4 * hVar) + 1e-4;
                    water = flat * open * atTop * saturate((wl - zg) / e + 0.5);
                }
            }
            float low = saturate(0.5 - zg / (3 * sd));   // the bumps' low parts, where water collects first
            float gain = wet * lerp(0.5, 1, low);
            // Fine detail fades where a pixel spans too much of it: the rings (4 cm), the drips' columns (6 cm).
            float rippleVis = 1 - smoothstep(0.04 / 6, 0.04 * 0.4, foot);
            float dripVis = 1 - smoothstep(0.01, 0.024, foot);
            float wall = 1 - smoothstep(0.25, 0.45, abs(n.y));
            float drip = 0, across = 0;
            float3 Tw = normalize(float3(-n.z, 0, n.x) + float3(1e-5, 0, 0));
            if (wall > 0 && dripVis > 0 && rain > 0 && _GOWetRain.w > 0)
                drip = Drip(dot(w, Tw), w.y, _GOWetRain.y, rain, across) * wall * dripVis * _GOWetRain.w * saturate(wet * 4);

            // Albedo: porous surfaces darken (their low parts most), more under standing water and a drip.
            float fl = lerp(1, _GOWetLevel.y, wet * porous * (0.8 + 0.2 * low)) * lerp(1, _GOWetLook.z, water) * lerp(1, 0.85, drip * porous);
            o.water = water;
            // RT0 keeps albedo x (1 - max RT1) (the linear compose divides it back out): with RT1 toward water's F0, the
            // diffuse's share follows.
            float m1 = Max3(lerp(g1.rgb, _GOWetLook.www, water));
            o.factor = fl * (1 - m1) / max(0.02, 1 - m0);

            if (wantNormal)
            {
                // Smoothness, damp: toward a wet value that stays low on porous surfaces (they soak the water up), higher in
                // the low parts, a thinner film on slopes and walls (it runs off); a drip's run shines. Then the roughness
                // the faded bumps and the game's own creases add.
                float sTarget = lerp(_GOWetLevel.z, _GOWetLook.x, porous);
                float film = lerp(0.55, 1, smoothstep(0.6, 0.95, n.y));
                float sDamp = lerp(smooth, max(smooth, sTarget), gain * film);
                sDamp = lerp(sDamp, max(sDamp, 0.75), drip);
                float saa = NormalVariance(p, n, z);
                sDamp = FromRough2(Rough2(sDamp) + wet * wet * bumpVar + saa);
                // Standing water: nearly a mirror, a little rougher where its rings are too fine to draw.
                float ripVar = (1 - rippleVis * rippleVis) * 0.0143 * rain * _GOWetRain.z * _GOWetRain.z;
                float sWater = FromRough2(Rough2(_GOWetLevel.w) + ripVar);
                o.s = lerp(sDamp, max(sDamp, sWater), water);

                // The normal: the bumps where it's wet (dry, the look stays the game's), a rounded run under a drip, then the
                // water's level surface with its rings.
                float3 nb = normalize(n - wet * (gh.x * T + gh.y * B));
                if (drip > 0) nb = normalize(nb + Tw * clamp(across, -1, 1) * 0.15 * drip);
                float3 nw = float3(0, 1, 0);
                if (water > 0 && rain > 0 && rippleVis > 0)
                {
                    float2 rg = Ripples(w.xz, _GOWetRain.y, rain) * _GOWetRain.z * rippleVis;
                    nw = normalize(float3(-rg.x, 1, -rg.y));
                }
                o.n = normalize(lerp(nb, nw, water));
            }
            return o;
        }

        // The reflections' weight at a pixel: wet (mask A) and smooth (standing water, sealed wet surfaces; the rough damp
        // ones keep the probes' reflection).
        float4 _GOWetSsr;     // x the trace's steps, y the longest ray (m), z the depth's thickness (share of the depth), w 1 linear light
        float4 _GOWetSsr2;    // x the smoothness reflections start at, y where they're full, z the streak's taps a side, w its longest reach (trace pixels)
        float4 _GOWetTrace;   // xy the trace's size (pixels), z its scale (1 full size, 2 half), w 1: take the probes' reflection out
        float _GOWetStreakStep;   // the streak pass's step, as a share of its reach (1/taps the coarse pass, 1/taps^2 the fine)
        float SsrWeight(int2 p)
        {
            if (_GOWetMask.Load(int3(p, 0)).a < 0.5) return 0;
            float s = _GOGBuf1.Load(int3(p, 0)).a;
            return saturate((s - _GOWetSsr2.x) / max(1e-3, _GOWetSsr2.y - _GOWetSsr2.x));
        }
        ENDCG
        // 0: mask A
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            float4 frag(v2f i) : SV_Target
            {
                int2 p = int2(i.pos.xy);
                if (_GOWetDebug > 0.5)
                {
                    float raw = _GOWetDepth.Load(int3(p, 0));
                    if (Background(raw)) return float4(1, 0, 0, 0);
                    float3 w = WorldAt(p, LinearZ(raw));
                    return float4(1, 0, frac(w.x), frac(w.y));
                }
                WetOut o = Surface(p, false);
                if (!o.on) return float4(0.8, 0, 0, 0);
                return float4(o.factor / 1.25, o.water, 0, 1);
            }
            ENDCG
        }

        // 1: mask B
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            float4 frag(v2f i) : SV_Target
            {
                WetOut o = Surface(int2(i.pos.xy), true);
                return float4(o.n * 0.5 + 0.5, o.s);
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
            float3 SH(float3 n)
            {
                float4 n4 = float4(n, 1);
                float3 r = float3(dot(_GOSHAr, n4), dot(_GOSHAg, n4), dot(_GOSHAb, n4));
                float4 vB = n.xyzz * n.yzzx;
                r += float3(dot(_GOSHBr, vB), dot(_GOSHBg, vB), dot(_GOSHBb, vB));
                r += _GOSHC.rgb * (n.x * n.x - n.y * n.y);
                return r;
            }
            float3 G(float3 x) { return max(1.055 * pow(max(x, 0), 0.416666667) - 0.055, 0); }
            float4 frag(v2f i) : SV_Target
            {
                int2 p = int2(i.pos.xy);
                float4 a = _GOWetMask.Load(int3(p, 0));
                if (a.a < 0.5) return 0;
                float3 nNew = _GOWetMaskB.Load(int3(p, 0)).rgb * 2 - 1;
                float4 g0 = _GOGBuf0.Load(int3(p, 0));
                float3 nOld = _GOGBuf2.Load(int3(p, 0)).xyz * 2 - 1;   // un-normalised, as the composes evaluate it
                return float4(g0.a * g0.rgb * (a.r * 1.25 * G(max(0, SH(nNew))) - G(max(0, SH(nOld)))), 0);
            }
            ENDCG
        }

        // 3: RT0 x the factor
        Pass
        {
            Blend DstColor Zero
            ColorMask RGB
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            float4 frag(v2f i) : SV_Target
            {
                float4 a = _GOWetMask.Load(int3(int2(i.pos.xy), 0));
                float f = a.a > 0.5 ? a.r * 1.25 : 1;
                return float4(f, f, f, 1);
            }
            ENDCG
        }

        // 4: RT1's colour toward water's F0 by the standing water's share
        Pass
        {
            Blend SrcAlpha OneMinusSrcAlpha
            ColorMask RGB
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            float4 frag(v2f i) : SV_Target
            {
                float4 a = _GOWetMask.Load(int3(int2(i.pos.xy), 0));
                return float4(_GOWetLook.www, a.a > 0.5 ? a.g : 0);
            }
            ENDCG
        }

        // 5: RT1's smoothness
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
                clip(_GOWetMask.Load(int3(p, 0)).a - 0.5);
                return float4(0, 0, 0, _GOWetMaskB.Load(int3(p, 0)).a);
            }
            ENDCG
        }

        // 6: RT2's normal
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
                clip(_GOWetMask.Load(int3(p, 0)).a - 0.5);
                return float4(_GOWetMaskB.Load(int3(p, 0)).rgb, 1);
            }
            ENDCG
        }

        // 7: the reflections' trace
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            Texture2D<float4> _GOWetColor;   // the lit frame at the trace's size
            float SceneZ(float2 s)
            {
                int2 c = clamp(int2(s), int2(0, 0), int2(_GOWetClip.zw) - 1);
                return LinearZ(_GOWetDepth.Load(int3(c, 0)));
            }
            float4 frag(v2f i) : SV_Target
            {
                int2 q = int2(i.pos.xy);
                int scale = max(1, (int)_GOWetTrace.z);
                int2 lim = int2(_GOWetClip.zw);
                int2 p = min(q * scale, lim - 1);
                if (SsrWeight(p) <= 0) return float4(0, 0, 0, -1);
                float raw = _GOWetDepth.Load(int3(p, 0));
                if (Background(raw)) return float4(0, 0, 0, -1);
                float z = LinearZ(raw);
                float3 P = WorldAt(p, z);
                float3 N = normalize(_GOGBuf2.Load(int3(p, 0)).xyz * 2 - 1);
                float3 V = normalize(P - _GOWetCam.xyz);
                float3 R = reflect(V, N);
                if (dot(R, N) < 0.03) return 0;
                // The march: as long as the longest ray, shortened so its end stays in front of the camera, then cut where it
                // leaves the screen; 1/z runs linearly along the screen.
                float rf = dot(R, _GOWetFwd.xyz);
                float L = _GOWetSsr.y;
                if (rf < 0) L = min(L, (z - 1.5 * _GOWetClip.x) / -rf);
                if (L < 0.2) return 0;
                float3 P0 = P + N * (0.01 + 0.002 * z);
                float z0, z1;
                float2 s0 = ToPixel(P0, z0), s1 = ToPixel(P0 + R * L, z1);
                float2 d = s1 - s0;
                float2 wh = _GOWetClip.zw;
                float tmax = 1;
                if (d.x > 1e-4) tmax = min(tmax, (wh.x - 1 - s0.x) / d.x); else if (d.x < -1e-4) tmax = min(tmax, (1 - s0.x) / d.x);
                if (d.y > 1e-4) tmax = min(tmax, (wh.y - 1 - s0.y) / d.y); else if (d.y < -1e-4) tmax = min(tmax, (1 - s0.y) / d.y);
                tmax = saturate(tmax);
                if (length(d) * tmax < 2) return 0;
                float iz0 = 1 / z0, iz1 = 1 / z1;
                float jit = frac(52.9829189 * frac(dot(float2(q), float2(0.06711056, 0.00583715))));
                int steps = max(1, (int)_GOWetSsr.x);
                float tPrev = 0, tHit = -1;
                [loop] for (int k = 0; k < steps; k++)
                {
                    float u = (k + jit) / steps;
                    float t = tmax * (0.3 * u + 0.7 * u * u);   // denser near the start: contacts and close things
                    float zr = 1 / lerp(iz0, iz1, t);
                    float zs = SceneZ(s0 + d * t);
                    float dz = zr - zs;
                    if (dz > 0 && dz < _GOWetSsr.z * zs + 0.15) { tHit = t; break; }
                    tPrev = t;
                }
                if (tHit < 0) return 0;
                float lo = tPrev, hi = tHit;
                [unroll] for (int r = 0; r < 4; r++)
                {
                    float t = 0.5 * (lo + hi);
                    if (1 / lerp(iz0, iz1, t) > SceneZ(s0 + d * t)) hi = t; else lo = t;
                }
                float2 sh = s0 + d * hi;
                int2 ph = clamp(int2(sh), int2(0, 0), lim - 1);
                float zh = LinearZ(_GOWetDepth.Load(int3(ph, 0)));
                float3 Xh = WorldAt(ph, zh);
                float3 Nh = normalize(_GOGBuf2.Load(int3(ph, 0)).xyz * 2 - 1);
                if (dot(Nh, R) > 0.2) return 0;                          // the back of something
                float dist = length(Xh - P);
                if (dist < 0.3 && dot(Nh, N) > 0.9) return 0;            // the surface itself
                float2 e = min(sh, wh - sh) / (0.08 * wh.y);
                float conf = saturate(min(e.x, e.y)) * (1 - smoothstep(0.7 * _GOWetSsr.y, _GOWetSsr.y, dist)) * saturate(1 + 3 * rf);
                int2 pc = min(int2(sh / scale), int2(_GOWetTrace.xy) - 1);
                float3 c = min(max(0, _GOWetColor.Load(int3(pc, 0)).rgb), 256);   // NaN to 0; a bright bulb can't flood the blur
                return float4(c * conf, conf);
            }
            ENDCG
        }

        // 8: the streak (run twice: fine steps, then coarse)
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            Texture2D<float4> _GOWetTraceTex;
            float4 frag(v2f i) : SV_Target
            {
                int2 q = int2(i.pos.xy);
                float4 c0 = _GOWetTraceTex.Load(int3(q, 0));
                if (c0.a < 0) return c0;
                int scale = max(1, (int)_GOWetTrace.z);
                int2 lim = int2(_GOWetClip.zw) - 1;
                int ty = (int)_GOWetTrace.y - 1;
                int2 p = min(q * scale, lim);
                float pr = 1 - _GOGBuf1.Load(int3(p, 0)).a;
                float z = LinearZ(_GOWetDepth.Load(int3(p, 0)));
                float3 n = normalize(_GOGBuf2.Load(int3(p, 0)).xyz * 2 - 1);
                // GGX at roughness a spreads a reflection by about 2a radians in elevation, a radians each way: so many
                // trace pixels.
                float r = min(_GOWetSsr2.w, pr * pr * _GOWetTrace.y / _GOWetUp.w);
                int taps = (int)_GOWetSsr2.z;
                float stepPx = r * _GOWetStreakStep;
                if (stepPx < 0.5 || taps < 1) return c0;
                float4 acc = c0; float wsum = 1;
                [loop] for (int k = 1; k <= taps; k++)
                {
                    float wk = 1 - k / (taps + 1.0);
                    int off = max(1, (int)round(stepPx * k));
                    [unroll] for (int sgn = -1; sgn <= 1; sgn += 2)
                    {
                        int2 qq = int2(q.x, clamp(q.y + sgn * off, 0, ty));
                        float4 c = _GOWetTraceTex.Load(int3(qq, 0));
                        if (c.a >= 0)
                        {
                            // Only over the same surface: the depth along a road changes fast at a grazing view, so a
                            // loose depth test, and the normal alike.
                            int2 pp = min(qq * scale, lim);
                            float zz = LinearZ(_GOWetDepth.Load(int3(pp, 0)));
                            float3 nn = normalize(_GOGBuf2.Load(int3(pp, 0)).xyz * 2 - 1);
                            float wt = wk * saturate(1 - abs(zz - z) / (0.3 * z + 0.3)) * smoothstep(0.85, 0.95, dot(nn, n));
                            acc += c * wt; wsum += wt;
                        }
                    }
                }
                return acc / wsum;
            }
            ENDCG
        }
        // 9: onto RT3, in place of that share of the probes' reflection
        Pass
        {
            Blend One One
            ColorMask RGB
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            Texture2D<float4> _GOWetBlurTex;
            Texture2D<float4> _CameraReflectionsTexture;   // what Unity's reflections pass added to this pixel (HDR: raw)
            float3 FromSrgb(float3 c) { c = saturate(c); return c <= 0.04045 ? c / 12.92 : pow((c + 0.055) / 1.055, 2.4); }
            float4 frag(v2f i) : SV_Target
            {
                int2 p = int2(i.pos.xy);
                float w = SsrWeight(p);
                if (w <= 0) return 0;
                float raw = _GOWetDepth.Load(int3(p, 0));
                if (Background(raw)) return 0;
                float z = LinearZ(raw);
                // The trace upsampled: the four nearest traced pixels, bilinear, each by how alike its depth is.
                int scale = max(1, (int)_GOWetTrace.z);
                int2 lim = int2(_GOWetClip.zw) - 1;
                int2 tl = int2(_GOWetTrace.xy) - 1;
                float2 tq = float2(p) / scale;
                int2 q0 = int2(floor(tq));
                float2 f = tq - q0;
                float4 acc = 0; float wsum = 0;
                [unroll] for (int j = 0; j < 2; j++)
                [unroll] for (int m = 0; m < 2; m++)
                {
                    int2 q = min(q0 + int2(m, j), tl);
                    float4 c = _GOWetBlurTex.Load(int3(q, 0));
                    if (c.a >= 0)
                    {
                        float zq = LinearZ(_GOWetDepth.Load(int3(min(q * scale, lim), 0)));
                        float wb = (m > 0 ? f.x : 1 - f.x) * (j > 0 ? f.y : 1 - f.y) + 1e-3;
                        float wt = wb * saturate(1 - abs(zq - z) / (0.03 * z + 0.05));
                        acc += c * wt; wsum += wt;
                    }
                }
                if (wsum < 1e-4) return 0;
                float4 hit = acc / wsum;   // rgb the colour met x confidence, a the confidence
                // Unity's environment term (BRDF1), in the frame's space: linear on the linear path, the game's gamma else.
                float4 g0 = _GOGBuf0.Load(int3(p, 0)), g1 = _GOGBuf1.Load(int3(p, 0));
                float3 n = normalize(_GOGBuf2.Load(int3(p, 0)).xyz * 2 - 1);
                float nv = abs(dot(n, normalize(_GOWetCam.xyz - WorldAt(p, z))));
                float s = g1.a, pr = 1 - s, rough = pr * pr;
                bool lin = _GOWetSsr.w > 0.5;
                float3 f0 = lin ? FromSrgb(g1.rgb) : g1.rgb;
                float sr = lin ? 1 / (rough * rough + 1) : 1 - 0.28 * rough * pr;
                float f90 = saturate(s + Max3(f0));
                float x = 1 - nv, x5 = x * x * x * x * x;
                float3 F = lerp(f0, f90.xxx, x5);
                float3 probe = 0;
                if (_GOWetTrace.w > 0.5) probe = max(0, _CameraReflectionsTexture.Load(int3(p, 0)).rgb);
                return float4(w * (sr * F * g0.a * hit.rgb - hit.a * probe), 0);
            }
            ENDCG
        }
        // 10 to 17: the reflections' Hi-Z path, with the temporal resolve and the lobe filter (WetSsr.cginc)
        // 10: the Hi-Z's first level
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment FragSsrHiZ0
            #pragma target 5.0
            #include "WetSsr.cginc"
            ENDCG
        }
        // 11: a Hi-Z level from the one below
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment FragSsrHiZk
            #pragma target 5.0
            #include "WetSsr.cginc"
            ENDCG
        }
        // 12: the trace
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment FragSsrTrace
            #pragma target 5.0
            #include "WetSsr.cginc"
            ENDCG
        }
        // 13: temporal
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment FragSsrTemporal
            #pragma target 5.0
            #include "WetSsr.cginc"
            ENDCG
        }
        // 14: a level of the filter's pyramids
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment FragSsrPyr
            #pragma target 5.0
            #include "WetSsr.cginc"
            ENDCG
        }
        // 15: the lobe down the columns
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment FragSsrV
            #pragma target 5.0
            #include "WetSsr.cginc"
            ENDCG
        }
        // 16: the lobe along the rows
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment FragSsrH
            #pragma target 5.0
            #include "WetSsr.cginc"
            ENDCG
        }
        // 17: onto RT3, in place of that share of the probes' reflection
        Pass
        {
            Blend One One
            ColorMask RGB
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment FragSsrComposite
            #pragma target 5.0
            #include "WetSsr.cginc"
            ENDCG
        }
    }
}
