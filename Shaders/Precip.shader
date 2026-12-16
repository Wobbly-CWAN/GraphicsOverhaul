// Rain and snow drawn by the mod (Precip.cs), in place of the game's one particle box over the player. Each layer is a fixed
// set of drops in a box that wraps round the camera: a drop's place is its hash in the box plus a displacement the CPU
// integrates from the wind and the fall (one per size group, kept within the box), taken modulo the box, so the drops stay
// put in the world as the camera moves. No simulation and no CPU per drop. Past the boxes, rain is a few sheets of falling
// streaks round the camera (the veil, pass 2) carrying what the drawn drops leave over (weather-design.md 3.2).
// A drop is a streak from where it was a shutter time ago to where it is, each point seen by the camera as it was at that
// time (its pose history, Precip.cs): a near drop sweeps across the screen faster than a far one, rain slants toward a moving
// car, and a turning camera streaks and curves every drop (the owner: "streaks should curve based on path of the particle").
// Its opacity is what it stands for (Precip.cs: k real drops x the exaggeration x a drop's cross-section) over the area its
// path covers, capped (the rest is the veil's); that light is spread over the screen-space capsule drawn, at least
// MinPixels wide (so far drops don't alias or flicker), blurred by the lens, round-ended, rain's tail fading: a drop carries
// the same light at any depth, so the layers and the veil add up to one density across their joins (F2).
// Near drops are ribbons along their path through the shutter: its place now, half a shutter ago and a shutter ago, each
// as the camera saw it (rain two segments through the three points, a snowflake three along the curve through them: the
// owner's "circular motion blur should be a thing").
// Under a roof, a bridge or a tree there is nothing: the top-down height map round the camera (PrecipHeight.shader) gives
// the highest surface, and a drop below it isn't drawn; snow fades as it lands on it. Rain splashes where it lands (pass 1):
// a crown that rises and falls, droplets on arcs and a soft ripple, each slot at a new place every cycle.
// Lit like the forward objects: the camera's ambient probe (from above and from the side), the sun or moon, and the nearest
// lamps, set per camera by Precip.cs after the lighting has set them; the camera's fog; soft against the scene's depth.
Shader "Hidden/GraphicsOverhaul/Precip"
{
    CGINCLUDE
    #include "UnityCG.cginc"
    #include "Occlusion.cginc"

    float4 _GOPrecipBox;       // xyz the box's low corner (world: the camera - size / 2), w its size (m)
    float4 _GOPrecipInner;     // the next box in (nearer the camera; its drops come first where both are): corner, size (0 none)
    float4 _GOPrecipDisp[4];   // xyz each size group's displacement (m, kept within the box)
    float4 _GOPrecipGroup[4];  // xyz each size group's velocity (m/s), w its opacity numerator: k x the exaggeration x one real
                               // drop's cross-section (m^2); a drawn drop's opacity is that over the area it's drawn on
    float4 _GOPrecipVel;       // w the shutter (s: the drop's path over it is drawn); x the middle box's flakes' light against
                               // a near flake's (k_mid / k_near; 0 no match), y the most they widen to match it; z unused
    // The camera's view (world to camera) half a shutter and a whole shutter ago, from its pose history (Precip.cs): each point
    // of a streak is where the drop was then, seen by the camera as it was then. The scene itself has no motion blur, so a
    // turning camera streaks the drops while the scene stays sharp: that is what a shutter does to the drops alone.
    float4x4 _GOPrecipViewHalf, _GOPrecipViewFull;
    float4 _GOPrecipTest;      // the self-test's: x the share of drops drawn (0 all), y 1 solid magenta capsules (geometry
                               // only), 2 magenta at the capsule's profile alone (its blur's shape, without its opacity),
                               // z 1 white instead (onto black: the light measure, each pixel the coverage), w 1 drawn under
                               // cover too (the layers alone, F2), 2 under the static top only (no bodies' roofs)
    float4 _GOPrecipSize;      // x width (m), y the least width (pixels), z near fade (m), w the layer's seed
    float4 _GOPrecipEdge;      // x the share of the box's half-width over which drops fade out at its sides, y the same at its
                               // top, z at its bottom (the owner saw the near box's side as "a visible seam that travels with
                               // the player"; a box's bottom face showed as a line from up high)
    float4 _GOPrecipLook;      // x kind (0 rain, 1 snow), y the opacity cap, z the soft fade depth (m), w snow's flutter (m)
    float4 _GOPrecipMode;      // x the segments per drop (1 a straight streak, 2 or 3 a ribbon along the curved path),
                               // y 1: the kind forced (the field's kinds not read),
                               // zw the self-test's depth band (m; only drops and sheets in it drawn), w 0 off
    float4 _GOPrecipAmbUp;     // rgb the ambient from above
    float4 _GOPrecipAmbSide;   // rgb the ambient from the side
    float4 _GOPrecipSun;       // rgb the sun's or moon's colour x intensity (what the forward objects get)
    float4 _GOPrecipSunDir;    // xyz toward it
    float4 _GOPrecipFog;       // x on (1) or off (0), y start (linear), z end (linear), w density (exponential modes; 0 linear)
    float4 _GOPrecipFogColor;
    float4 _GOPrecipScreen;    // xy the target's size (pixels), z the size of a pixel at 1 m (2 tan(fov / 2) / height), w the floor over the haze
    float4 _GOPrecipRain;      // rain's light: x the gain on the light round it (the ambient), y the share of that from above
                               // (the rest from the side), z the sun's glint
    // The nearest lamps (Precip.cs picks them per camera).
    #define GO_PRECIP_LIGHTS 16
    float4 _GOPrecipLightPos[GO_PRECIP_LIGHTS];   // xyz position, w 1 / range^2
    float4 _GOPrecipLightCol[GO_PRECIP_LIGHTS];   // rgb colour x intensity x the gain, w 1 for a spot
    float4 _GOPrecipLightDir[GO_PRECIP_LIGHTS];   // xyz the spot's direction, w cos(outer half-angle)
    float4 _GOPrecipLightCone[GO_PRECIP_LIGHTS];  // x cos(inner half-angle)
    float4 _GOPrecipLights;                       // x how many
    // Splashes: xyz the box's low corner (y unused), w its size; x how long an impact shows (s), y the ripple's largest radius
    // (m), z the distance they fade out by (m), w how long the ripple shows (s).
    float4 _GOPrecipSplashBox;
    float4 _GOPrecipSplash;
    // x the crown's sheets, y the most droplets per impact, z the crown's radius (m), w how long it shows (s).
    float4 _GOPrecipSplashCrown;
    // x and y the droplets' least and greatest launch speed (m/s), z a droplet's width (m), w the crown's height (m).
    float4 _GOPrecipSplashDrop;
    float4 _GOPrecipSplashLook;   // x the splashes' alpha
    // The veil (pass 2): per sheet x the inner radius of the shell it stands for (m: it is drawn there), y the outer, z a seed,
    // w 1 when drawn (2: the boxes reach into it, so the fragment weighs their share; 3: the near shell, from where the near
    // drops fade in to the first sheet, a plain haze carrying what the near box's capped drops leave there). The shells meet,
    // so the rain past the boxes has no gap and no overlap.
    #define GO_VEIL_SHEETS 7
    float4 _GOVeilSheet[GO_VEIL_SHEETS];
    float4 _GOVeil;           // x sheets, y segments round, z rows, w the streaks' contrast (0 a plain haze)
    float4 _GOVeilFall;       // x rain's extinction (per m, the drawn sizes x the exaggeration), y where the near drops fade
                              // in (view depth, m: they show from y, fully from 2y), w the fall speed (m/s)
    float4 _GOVeilLook;       // x a drawn drop's width (m); y its width in pixels at which the streaks show fully, z at which
                              // they are gone (a uniform haze: far rain is a curtain, not a screen door)
    // What the boxes' capped drops leave over, per ray (VeilLeft): x the near box's k, y the middle box's, z the drops' opacity
    // cap, w the shutter (s); per size group xyz its velocity against the camera (m/s), w the exaggeration x one drop's
    // cross-section over the drawn width (m).
    float4 _GOVeilLeft;
    float4 _GOVeilRel[4];
    float4 _GOVeilWind;       // xz the wind (m/s), y the highest elevation, w the lowest (radians)
    float4 _GOVeilNear, _GOVeilMid;   // the two boxes (corner, size): the veil fills what they leave
    // The wind's eddies: x their reach (m), y their rate (rad/s), z the share that's up and down, w a seed.
    float4 _GOPrecipTurb;
    // Depth of field, as a lens focused on the player: x the focus (m), y the blur circle's diameter in pixels at 1 m in front
    // (diameter = y (1/z - 1/x), drops nearer than the focus only), z the least share of a blurred drop's alpha kept (bright flakes stay visible as soft discs),
    // w the largest blur (pixels).
    float4 _GOPrecipDof;
    // Snow's flakes: x the size spread (0 all alike), y the share that are clumps, z how much bigger a clump is, w the outline's
    // irregularity (0 round).
    float4 _GOPrecipFlake;
    // Snow near the camera and on the ground (the owner, 2026-12-16: "snow feels like it blows a lot in your face... more
    // connected to the environment"): x the share of flakes kept at the camera, y the view depth by which all are (m), z how
    // long a flake that has landed rests where it landed (s, fading), w 1: the sun's light on a flake through the field (shade).
    float4 _GOPrecipNear;
    // Snow further out (the owner: "like 3m in front it's not snowing anymore... going further forward"): a flake is drawn x
    // times its width from y m out to z (beyond the depth of field): a near-box flake's light is held back by the cap (each
    // stands for tens of real ones), so a wider flake carries more of it and reads as a flake, not a faint pixel. w: the far
    // box's widest flake (pixels; 0 the other boxes).
    float4 _GOPrecipFar;
    UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);

    float3 Hash3(uint n)
    {
        n = (n << 13U) ^ n;
        n = n * (n * n * 15731U + 789221U) + 1376312589U;
        uint3 k = n * uint3(n, n * 16807U, n * 48271U);
        return float3((k >> 1U) & uint3(0x7fffffffU, 0x7fffffffU, 0x7fffffffU)) / float(0x7fffffff);
    }

    /// The wind's eddies at a drop's lattice point q (its place before the box wraps it) and time t: the curl of a few
    /// waves that repeat exactly over the box (S), so the field is seamless where the box wraps and no gap opens at its faces.
    /// Divergence-free in x and z (swirls, no bunching), with a smaller up and down part.
    float3 Eddies(float3 q, float t, float S)
    {
        if (_GOPrecipTurb.x <= 0) return 0;
        float k = 6.2832 / S;
        float3 d = 0;
        // Three waves (whole numbers of waves over the box); each adds curl(a sin(phase)) = a cos(phase) (dphase/dz, -dphase/dx).
        const float3 N[3] = { float3(1, 0, 2), float3(2, 1, -1), float3(-3, 0, 1) };
        const float W[3] = { 0.9, 1.3, 1.9 };
        [unroll] for (int i = 0; i < 3; i++)
        {
            float2 kv = k * N[i].xz;
            float ph = dot(kv, q.xz) + _GOPrecipTurb.y * W[i] * t + _GOPrecipTurb.w * (i + 1) + 0.37 * k * N[i].y * q.y;
            // Each wave's swirl about the reach, whatever its size; at most an eighth of the box, so neighbours never cross
            // (the near box is small: its drops swirl less, which up close reads the same).
            float a = min(_GOPrecipTurb.x, 0.12 * S) / length(N[i].xz);
            float c = cos(ph);
            d.x += a * c * N[i].z;
            d.z -= a * c * N[i].x;
            d.y += _GOPrecipTurb.z * a * sin(ph * 1.3 + 0.7);
        }
        return d / 3;
    }

    /// The height map's surface at a point, or far below (-1e4 or less) outside the map (open sky) or where nothing was drawn.
    float SurfaceAt(float2 xz)
    {
        return GO_SurfacePoint(xz);   // where the sky reaches, a body's roof included (Occlusion.cginc)
    }

    /// How much of a box's drops are at p: 1 inside, thinning out over its soft sides, top and bottom; 0 outside or no box.
    float BoxFade(float3 p, float4 box)
    {
        if (box.w <= 0) return 0;
        float2 mid = box.xz + 0.5 * box.w;
        float side = max(abs(p.x - mid.x), abs(p.z - mid.y)) / (0.5 * box.w);
        float y01 = (p.y - box.y) / box.w;
        if (side >= 1 || y01 <= 0 || y01 >= 1) return 0;
        return (1 - smoothstep(1 - _GOPrecipEdge.x, 1, side)) * (1 - smoothstep(1 - _GOPrecipEdge.y, 1, y01))
             * smoothstep(0, max(1e-3, _GOPrecipEdge.z), y01);
    }

    /// How much of the sun reaches a flake at p: the field's top along the way to the sun, 1, 3 and 8 m out (a building's
    /// shadow side, under the trees), soft over half a metre; 1 with the shade off or the sun down.
    float SunShade(float3 p)
    {
        if (_GOPrecipNear.w < 0.5 || _GOPrecipSunDir.y < 0.03) return 1;
        float lit = 1;
        const float T[3] = { 1.0, 3.0, 8.0 };
        [unroll] for (int i = 0; i < 3; i++)
        {
            float3 q = p + _GOPrecipSunDir.xyz * T[i];
            lit *= saturate((q.y - GO_TopPoint(q.xz)) / 0.5 + 0.5);
        }
        return lit;
    }

    /// The light on a drop or splash at p: the ambient, the sun or moon (on snow, its shade), the nearest lamps; snow scatters
    /// all round, rain forward (it glitters between the eye and a lamp, and toward the sun).
    float3 Lit(float3 p, bool snow)
    {
        float3 v = normalize(p - _WorldSpaceCameraPos);
        float3 col;
        if (snow) col = 0.9 * (0.5 * (_GOPrecipAmbUp.rgb + _GOPrecipAmbSide.rgb) + 0.5 * _GOPrecipSun.rgb * SunShade(p));
        else
        {
            float glint = pow(saturate(dot(v, _GOPrecipSunDir.xyz)), 12.0);
            // A drop is a small lens: it shows the light round the way it's seen (refracted, upside down: the sky and the
            // ground about the horizon) and a little of the sky above (reflected). Against the sky it is about the sky's own
            // brightness, a little brighter against a dark storm sky; against dark ground it shows (the owner, of a frame of
            // bright streaks over the sky: "what are these streaks?").
            col = _GOPrecipRain.x * lerp(_GOPrecipAmbSide.rgb, _GOPrecipAmbUp.rgb, _GOPrecipRain.y) + _GOPrecipRain.z * glint * _GOPrecipSun.rgb;
        }
        // Never darker than the haze behind it (run c: rain at dusk drew dark scratches; blizzard flakes dark dashes on snow).
        col = max(col, _GOPrecipScreen.w * _GOPrecipFogColor.rgb);
        int nl = (int)_GOPrecipLights.x;
        for (int li = 0; li < nl; li++)
        {
            float3 L = _GOPrecipLightPos[li].xyz - p;
            float x2 = dot(L, L) * _GOPrecipLightPos[li].w;
            if (x2 >= 1) continue;
            // A roof between them (the field's top over their midpoint, above the line there): a lamp in a building doesn't
            // light the rain outside. Not within 2 m sideways, where the lamp's own head is overhead.
            float3 m = p + 0.5 * L;
            if (dot(L.xz, L.xz) > 4 && SurfaceAt(m.xz) > m.y + 0.3) continue;
            float3 l = L * rsqrt(max(1e-6, dot(L, L)));
            float att = saturate(4 * (1 - x2)) / (1 + 25 * x2);   // Unity's falloff: an inverse square with a core, out at the range
            if (_GOPrecipLightCol[li].w > 0.5)
                att *= smoothstep(_GOPrecipLightDir[li].w, _GOPrecipLightCone[li].x, dot(-l, _GOPrecipLightDir[li].xyz));
            float fwd = saturate(dot(v, l));
            float phase = snow ? 0.8 * (0.8 + 0.4 * fwd) : 0.3 + 2.5 * pow(fwd, 8);
            col += _GOPrecipLightCol[li].rgb * (att * phase);
        }
        return col;
    }

    /// How much a drop at p sits behind a spot lamp's beam, 0 to 1. The game draws a street lamp's beam as a glowing cone that
    /// writes no depth, and the drops are drawn after it, so an unlit flake behind the beam was a dark speck on the glow
    /// (snowfall-a2, the lamp at night: black dust in the light). The view ray's point nearest the beam's axis, up to 1 m
    /// short of the drop, inside the cone and its range: hidden, unless the drop is in the beam itself (lit, brighter than
    /// the glow). snowfall-a3-win: the dark specks in the light went from 3816 to 1310 pixels of the cone's crop, the lit
    /// flakes in it kept (1095 and 1032).
    float BehindBeam(float3 p)
    {
        float3 c = _WorldSpaceCameraPos;
        float3 d = p - c;
        float len = length(d);
        if (len < 2) return 0;
        d /= len;
        float smax = len - 1, hidden = 0;
        int nl = (int)_GOPrecipLights.x;
        for (int li = 0; li < nl; li++)
        {
            if (_GOPrecipLightCol[li].w < 0.5) continue;
            float3 lp = _GOPrecipLightPos[li].xyz, ax = _GOPrecipLightDir[li].xyz;
            float inv = _GOPrecipLightPos[li].w, cosO = _GOPrecipLightDir[li].w;
            float3 Lp = p - lp;
            float lp2 = dot(Lp, Lp);
            if (lp2 * inv < 1 && dot(Lp, ax) > cosO * sqrt(lp2)) continue;   // in the beam: lit
            float R = rsqrt(max(1e-6, inv));
            float3 w0 = c - lp;
            float b = dot(d, ax), dd = dot(d, w0), e = dot(ax, w0), den = 1 - b * b;
            float s = den > 1e-4 ? clamp((b * e - dd) / den, 0, smax) : 0.5 * smax;
            float u = clamp(dot(c + d * s - lp, ax), 0, R);
            s = clamp(dot(lp + ax * u - c, d), 0, smax);
            float3 L = c + d * s - lp;
            float x2 = dot(L, L) * inv;
            if (x2 >= 1) continue;
            // The cone's mesh reaches a little past the light's own angle (snowfall-a3-win: specks left along its edge): full
            // inside the angle, fading out to 1.2 times it.
            float cq = dot(L, ax) * rsqrt(max(1e-6, dot(L, L)));
            float cosW = cos(min(1.2 * acos(cosO), 1.5));
            hidden = max(hidden, smoothstep(cosW, cosO, cq) * saturate(4 * (1 - x2)));
        }
        return hidden;
    }

    float3 Fogged(float3 col, float depth)
    {
        float fog = 1;
        if (_GOPrecipFog.x > 0.5)
            fog = _GOPrecipFog.w > 0 ? exp(-_GOPrecipFog.w * depth) : saturate((_GOPrecipFog.z - depth) / max(1e-3, _GOPrecipFog.z - _GOPrecipFog.y));
        return lerp(_GOPrecipFogColor.rgb, col, fog);
    }
    ENDCG

    SubShader
    {
        Tags { "Queue" = "Transparent" "RenderType" = "Transparent" "IgnoreProjector" = "True" }

        // Pass 0: the drops.
        Pass
        {
            ZWrite Off ZTest LEqual Cull Off
            Blend SrcAlpha OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 4.5

            struct v2f
            {
                float4 pos : SV_POSITION;
                float4 shade : COLOR0;      // rgb lit and fogged colour, a the drop's alpha (its light over the capsule, near fade, edges)
                float3 across : TEXCOORD0;  // x across the streak (-1 to 1), y along it (0 tail, 1 head), z half-width (pixels)
                float4 screen : TEXCOORD1;
                float depth : TEXCOORD2;    // view depth (m)
                float2 cap : TEXCOORD3;     // x along the streak (pixels from the tail), y the streak's length (pixels)
                float4 flake : TEXCOORD4;   // x the core's radius (pixels), y the edge's softness (pixels), z the outline's phase,
                                            // w its irregularity
            };

            v2f Nothing()
            {
                v2f o = (v2f)0;
                o.pos = float4(0, 0, -2, 1);   // outside the clip volume
                return o;
            }

            /// The drop's place (before the box wraps it) back seconds ago: its lattice point moved back along its velocity, the
            /// wind's eddies then, and a snowflake's flutter (a small circle round its path, its own phase and rate).
            float3 Place(float3 q, float3 vel, float back, float S, float2 fl, bool snow)
            {
                float3 qb = q - vel * back;
                float t = _Time.y - back;
                float3 x = qb + Eddies(qb, t, S);
                if (snow) x.xz += float2(sin(t * fl.y + fl.x), cos(t * fl.y * 0.83 + fl.x)) * _GOPrecipLook.w;
                return x;
            }

            /// The quadratic through a (s = 0), m (s = 1/2) and b (s = 1), at s.
            float4 Curve(float4 a, float4 m, float4 b, float s)
            {
                return a * ((1 - s) * (1 - 2 * s)) + m * (4 * s * (1 - s)) + b * (s * (2 * s - 1));
            }

            /// A point where the drop was `back` seconds ago, seen by the camera as it was then: now the frame's own view, a half
            /// and a whole shutter ago the history's.
            float4 ClipThen(float3 x, uint when)
            {
                if (when == 0u) return UnityWorldToClipPos(x);
                return mul(UNITY_MATRIX_P, mul(when == 1u ? _GOPrecipViewHalf : _GOPrecipViewFull, float4(x, 1)));
            }

            /// The light a capsule carries at alpha 1 (the frag's profile: 1 out to r - s, falling to 0 at r + s): its length
            /// (pixels) times the profile across, plus its round ends' disc.
            float CapsuleLight(float r, float s, float len)
            {
                float across = r >= s ? 2 * r : (r + s) * (r + s) / (2 * s);
                float disc = r >= s ? 3.14159 * (r * r + s * s / 3) : 3.14159 * (r + s) * (r + s) * (r + s) / (6 * s);
                return len * across + disc;
            }

            v2f vert(uint vid : SV_VertexID)
            {
                uint segs = (uint)clamp(_GOPrecipMode.x, 1, 3);
                bool ribbon = segs > 1u;
                uint per = 6u * segs;
                uint drop = vid / per, seg = (vid / 6u) % segs, corner = vid % 6u;
                uint seed = (uint)_GOPrecipSize.w;
                float3 h = Hash3(drop * 3u + seed * 7919u + 1u);
                float3 h2 = Hash3(drop * 3u + seed * 7919u + 2u);
                if (_GOPrecipTest.x > 0 && frac(h.z * 91.7 + h2.x * 13.1) >= _GOPrecipTest.x) return Nothing();
                uint g = drop & 3u;
                float S = _GOPrecipBox.w;
                bool snow = _GOPrecipLook.x > 0.5;
                // Its place: the hash in the box, moved by its group's displacement and the wind's eddies, wrapped round the
                // camera's box. Its streak runs back along its path over the shutter.
                float3 vel = _GOPrecipGroup[g].xyz;
                float3 q = h * S + _GOPrecipDisp[g].xyz;
                float T = _GOPrecipVel.w;
                float2 fl = float2(h2.x * 6.2832, 1.2 + 1.6 * h2.y);
                float3 x0 = Place(q, vel, 0, S, fl, snow);
                float3 wrap = _GOPrecipBox.xyz + frac((x0 - _GOPrecipBox.xyz) / S) * S - x0;   // the same for the whole streak
                float3 p = x0 + wrap;
                // Soft faces: each box thins out toward its faces and gives way to the box inside it, so the boxes add up to
                // one density with no step (F2).
                float edge = BoxFade(p, _GOPrecipBox) * (1 - BoxFade(p, _GOPrecipInner));
                if (edge <= 0.001) return Nothing();
                // Behind the camera or well off the screen (past its edges by 0.6 of the view plus 0.6 of a clip unit, room for
                // a near flake's blur, its rest spot and its streak over the shutter): nothing, before the costly part (the
                // field, the kinds, the path, the light). About three quarters of each box is out of the view.
                float4 cv = UnityWorldToClipPos(p);
                if (cv.w < 0 || abs(cv.x) > 1.6 * cv.w + 0.6 || abs(cv.y) > 1.6 * cv.w + 0.6) return Nothing();
                // Under a roof, a bridge or a tree: nothing. A snowflake lands and stops: past the surface it rests where it
                // crossed it (the field's top there: the ground, a roof, a tree) for _GOPrecipNear.z seconds, fading, so flakes
                // end on what they fall on rather than in the air.
                float surface = _GOPrecipTest.w > 1.5 ? GO_TopPoint(p.xz) : _GOPrecipTest.w > 0.5 ? -1e4 : SurfaceAt(p.xz);
                float rest = 1;
                bool landed = false;
                if (p.y < surface)
                {
                    if (!snow || _GOPrecipNear.z <= 0) return Nothing();
                    float since = (surface - p.y) / max(0.2, -vel.y);
                    if (since >= _GOPrecipNear.z) return Nothing();
                    float3 xl = Place(q, vel, since, S, fl, snow) + wrap;
                    float sl = SurfaceAt(xl.xz);
                    if (abs(sl - surface) > 0.5) return Nothing();   // it crossed an edge on the way: nowhere to rest
                    p = float3(xl.x, sl + 0.03, xl.z);
                    surface = sl;
                    rest = 1 - since / _GOPrecipNear.z;
                    landed = true;
                }
                // Only where this kind falls: across a rain zone's edge the drops and flakes cross over the sleet band, each
                // by its own place (and nothing falls in a no-weather volume, an interior's or the mountain base's).
                if (_GOPrecipMode.y < 0.5)
                {
                    float3 kd = GO_KindAt(p.xz);
                    float share = GO_SnowShare(kd);
                    edge *= kd.z * (snow ? share : 1 - share);
                }
                if (edge <= 0.01) return Nothing();
                // The path over the shutter as the camera saw it: the drop now, half a shutter ago and a shutter ago, each seen
                // by the camera as it was then (its motion and its turning: a near drop sweeps across the screen faster than a
                // far one, and a turning camera streaks and curves them all). A ribbon runs through the three on the screen
                // (two segments: the points themselves; three: the curve through them), a plain streak from now to a shutter ago.
                float3 xT = landed ? p : Place(q, vel, T, S, fl, snow) + wrap;
                xT.y = max(xT.y, surface);
                float4 c0 = ClipThen(float3(p.x, max(p.y, surface), p.z), 0u), cT = ClipThen(xT, 2u), cM = c0;
                if (ribbon)
                {
                    float3 xM = landed ? p : Place(q, vel, 0.5 * T, S, fl, snow) + wrap;
                    xM.y = max(xM.y, surface);
                    cM = ClipThen(xM, 1u);
                }
                if (c0.w < 0.05 || cM.w < 0.05 || cT.w < 0.05) return Nothing();
                float2 halfPx = 0.5 * _GOPrecipScreen.xy;
                float2 q0 = c0.xy / c0.w * halfPx, qM = cM.xy / cM.w * halfPx, qT = cT.xy / cT.w * halfPx;
                float pathPx = ribbon ? length(q0 - qM) + length(qM - qT) : length(q0 - qT);
                // A path under a pixel is a dot: one segment, both round ends its own. Split into a ribbon's segments, each
                // segment took its direction from the views' rounding (the history's view, rebuilt at world coordinates in the
                // hundreds of metres, sits a hundredth of a pixel off the frame's) and the two ends' half discs could fall on
                // the same side: a still drop drew half a disc (the depth of field check: blurred flakes 0.65 of the lens's
                // width, sharp ones 0.75).
                bool still = pathPx < 1;
                if (still && seg > 0u) return Nothing();
                uint segsHere = still ? 1u : segs;
                bool curved = ribbon && !still;
                float s0 = (float)seg / segsHere, s1 = (float)(seg + 1u) / segsHere;
                float4 cHead = curved ? Curve(c0, cM, cT, s0) : c0, cTail = curved ? Curve(c0, cM, cT, s1) : cT;
                if (cHead.w < 0.05 || cTail.w < 0.05) return Nothing();
                float zMid = 0.5 * (cHead.w + cTail.w);
                // The path's length in metres at the drop's depth: its light spreads over what the screen shows of it.
                float L = pathPx * 0.5 * (c0.w + cT.w) * _GOPrecipScreen.z;
                if (_GOPrecipMode.w > 0 && (zMid < _GOPrecipMode.z || zMid >= _GOPrecipMode.w)) return Nothing();
                // Width: the drop's own at its depth (a snowflake's own size: most near the mean, some clumps), at least the
                // least width; its alpha takes the difference. Out of focus it spreads into a soft disc, its light spread with it.
                float size = 1;
                if (snow)
                {
                    size = exp2(_GOPrecipFlake.x * (2 * h2.z - 1));
                    if (frac(h2.z * 37.1) < _GOPrecipFlake.y) size *= _GOPrecipFlake.z;
                }
                // Its opacity: what it stands for over the area it's drawn on (its width x its path, or a dot when the path is
                // shorter than it is wide), at most the cap (the rest is the veil's).
                float wW = _GOPrecipSize.x * size;
                if (snow && _GOPrecipFar.x > 1) wW *= lerp(1, _GOPrecipFar.x, smoothstep(_GOPrecipFar.y, _GOPrecipFar.z, zMid));
                float want = _GOPrecipGroup[g].w * size * size;
                // Snow's middle box (no veil for what the cap holds back): its flake is k_mid / k_near near flakes. Where the
                // cap would show less of it than the near box shows of a flake this size on this path, it's drawn wider (its
                // path kept) until it shows as much, at most _GOPrecipVel.y times: the boxes hand over at one light (F2).
                if (_GOPrecipVel.x > 0)
                {
                    float A = wW * max(L, wW);
                    float At = min(want / _GOPrecipLook.y, _GOPrecipVel.x * A);
                    if (At > A) wW = min(At <= L * L ? At / max(L, 1e-6) : sqrt(At), wW * _GOPrecipVel.y);
                }
                // The far box: at most _GOPrecipFar.w pixels wide (it stands for hundreds of flakes; wider they'd read as
                // blobs): fainter towards its near side, where the middle box still draws.
                if (_GOPrecipFar.w > 0) wW = min(wW, max(_GOPrecipSize.x * size, _GOPrecipFar.w * zMid * _GOPrecipScreen.z));
                float opacity = min(_GOPrecipLook.y, want / (wW * max(L, wW)));
                float pix = zMid * _GOPrecipScreen.z;
                float wPix = wW / pix;
                float wDraw = max(wPix, _GOPrecipSize.y);
                // Near drops only (owner 2026-12-16: "only simulate depth of field for near flakes, not far flakes because it looks ugly"):
                // beyond the focus a drop stays sharp, so far flakes don't swell into faint discs.
                float coc = _GOPrecipDof.y > 0 ? min(_GOPrecipDof.w, _GOPrecipDof.y * max(0, 1 / zMid - 1 / _GOPrecipDof.x)) : 0;
                float core = 0.5 * wDraw;
                float softPx = 0.5 + 0.5 * coc;
                // Its light (its opacity over its own footprint, in pixels) spread over the capsule drawn: at least the least
                // width, blurred by the lens, round-ended, rain's tail fading (frag: its mean 0.625). So every drop carries the
                // light it stands for at any depth, sharp or blurred, and the layers and the veil add up across their joins (F2:
                // a disc of radius core + soft overstated the blurred area and lost up to four fifths of the light away from
                // the focus; the tail's fade lost three eighths). Blurred, at least DofKeep of its sharp alpha.
                float lightPx = opacity * wPix * max(pathPx, wPix);
                float alongMean = snow ? 1 : 0.625;
                float aSharp = lightPx / (CapsuleLight(core, 0.5, pathPx) * alongMean);
                float alpha = min(1, max(lightPx / (CapsuleLight(core, softPx, pathPx) * alongMean), _GOPrecipDof.z * aSharp));
                float irr = snow ? _GOPrecipFlake.w * saturate(1 - coc / max(1, 2 * core)) : 0;   // blurred flakes come out round
                float hw = core * (1 + 0.45 * irr) + softPx + 0.5;   // the quad's half-width: room for the outline and the blur
                float2 sHead = cHead.xy / cHead.w * halfPx, sTail = cTail.xy / cTail.w * halfPx;
                float2 d = sHead - sTail;
                float len = length(d);
                float2 dir = len > 1e-3 ? d / len : float2(0, 1);
                float2 perp = float2(-dir.y, dir.x);
                // Two triangles over the quad's corners 0 tail-left, 1 head-left, 2 head-right, 3 tail-right: (0 1 2), (0 2 3).
                // Round ends: the quad reaches half a width past the streak's ends (a ribbon's inner joints meet flat).
                uint cid = corner < 3u ? corner : corner == 3u ? 0u : corner == 4u ? 2u : 3u;
                bool head = cid == 1u || cid == 2u;
                bool left = cid == 0u || cid == 1u;
                float capHead = seg == 0u ? hw : 0, capTail = seg + 1u == segsHere ? hw : 0;
                float4 c = head ? cHead : cTail;
                float2 sp = (head ? sHead : sTail) + dir * (head ? capHead : -capTail) + perp * (left ? -hw : hw);
                v2f o;
                o.pos = float4(sp / halfPx * c.w, c.z, c.w);
                o.across = float3(left ? -1 : 1, 1 - (head ? s0 : s1), hw);
                o.cap = float2(head ? len + capHead : -capTail, len);
                o.flake = float4(core, softPx, h.x * 6.2832 + (snow ? _Time.y * (h2.y - 0.5) * 3 : 0), irr);
                o.screen = ComputeScreenPos(o.pos);
                o.depth = c.w;
                float nearFade = saturate((c.w - _GOPrecipSize.z) / max(1e-3, _GOPrecipSize.z));
                // Fewer flakes near the camera (the owner: "blows a lot in your face"): of those nearer than _GOPrecipNear.y
                // only a share stays, from _GOPrecipNear.x at the camera to all there; each fades in over a short span of
                // its own threshold (no pop), its blur kept.
                if (snow && _GOPrecipNear.y > 0)
                {
                    float keep = lerp(_GOPrecipNear.x, 1, smoothstep(0, _GOPrecipNear.y, c0.w));
                    nearFade *= saturate((keep - frac(h.z * 53.7 + h2.y * 7.31)) / 0.08);
                }
                o.shade = float4(Fogged(Lit(p, snow), c.w), alpha * nearFade * edge * rest * (1 - 0.85 * BehindBeam(p)));
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {
                // A capsule round the streak, its edge as soft as the blur; a snowflake's outline wobbles (its own phase, turning
                // as it falls); a fading tail for rain; soft against what's behind.
                float u = i.cap.x < 0 ? i.cap.x : max(0, i.cap.x - i.cap.y);
                float w = i.across.x * i.across.z;
                float dist = sqrt(u * u + w * w);
                float r = i.flake.x;
                if (i.flake.w > 0.01)
                {
                    float th = atan2(w, u), ph = i.flake.z;
                    r *= 1 + i.flake.w * (0.22 * sin(3 * th + ph) + 0.12 * sin(5 * th + 2.1 * ph) + 0.07 * sin(7 * th + 3.7 * ph));
                }
                float edge = saturate((r - dist) / (2 * i.flake.y) + 0.5);
                float along = _GOPrecipLook.x > 0.5 ? 1 : lerp(0.25, 1, i.across.y);
                float scene = LinearEyeDepth(SAMPLE_DEPTH_TEXTURE_PROJ(_CameraDepthTexture, UNITY_PROJ_COORD(i.screen)));
                float soft = saturate((scene - i.depth) / max(1e-3, _GOPrecipLook.z));
                float a = i.shade.a * edge * along * soft;
                float3 tc = _GOPrecipTest.z > 0.5 ? float3(1, 1, 1) : float3(1, 0, 1);   // the light measure's white
                if (_GOPrecipTest.y > 1.5)   // the self-test's shape: the capsule's profile alone (its blur), magenta
                {
                    float sa = i.shade.a > 0 ? edge * soft : 0;
                    if (sa < 1.0 / 512) discard;
                    return float4(tc, sa);
                }
                if (_GOPrecipTest.y > 0.5)   // the self-test's geometry: the capsule's core, solid magenta
                {
                    if (i.shade.a <= 0 || edge < 0.5 || soft < 0.5) discard;
                    return float4(tc, 1);
                }
                if (a < 1.0 / 512) discard;
                return float4(_GOPrecipTest.z > 0.5 ? float3(1, 1, 1) : i.shade.rgb, a);
            }
            ENDCG
        }

        // Pass 1: rain's splashes. A slot is one impact, at a new place in the box each cycle (every 0.6 to 1.4 s), on the
        // height map's surface where it is flat. It is a fixed number of quads, all from hashes of the slot and the cycle
        // (nothing is kept): quad 0 a small soft ripple on the ground, quads 1 to N a crown of sheets that rises a few cm and
        // falls back, the rest secondary droplets (3 to the level's most per impact) on ballistic arcs p0 + v t + g t^2 / 2 that
        // die when they are back at the surface. Crown sheets and droplets are screen-space capsules like the drops' streaks,
        // at least 1.5 px wide (thinner: less alpha), so a far splash doesn't shimmer.
        Pass
        {
            ZWrite Off ZTest LEqual Cull Off
            Offset -1, -1
            Blend SrcAlpha OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vertSplash
            #pragma fragment fragSplash
            #pragma target 4.5

            struct v2s
            {
                float4 pos : SV_POSITION;
                float4 shade : COLOR0;   // rgb lit and fogged, a alpha
                // A capsule: x across it (pixels, signed), y along it from the tail (pixels), z its length, w its half-width.
                // The ripple: xy across its quad (-1 to 1), z age (0 to 1), w the ring's half-width (quad units).
                float4 uv : TEXCOORD0;
                float ripple : TEXCOORD1;   // 1 for the ripple, 0 for a capsule
            };

            v2s NothingS()
            {
                v2s o = (v2s)0;
                o.pos = float4(0, 0, -2, 1);
                return o;
            }

            /// One corner of a capsule from pa (tail) to pb (head), wM wide, 0 to 5 over its corners as in the drops' pass.
            v2s Capsule(uint cid, float3 pa, float3 pb, float wM, float alpha, float3 col)
            {
                float4 cH = UnityWorldToClipPos(pb), cT = UnityWorldToClipPos(pa);
                if (cH.w < 0.1 || cT.w < 0.1) return NothingS();
                float zMid = 0.5 * (cH.w + cT.w);
                float wPix = wM / (zMid * _GOPrecipScreen.z);
                float wDraw = max(wPix, 1.5);
                float core = 0.5 * wDraw;
                float hw = core + 1.0;   // room for the soft edge
                float2 halfPx = 0.5 * _GOPrecipScreen.xy;
                float2 sH = cH.xy / cH.w * halfPx, sT = cT.xy / cT.w * halfPx;
                float2 d = sH - sT;
                float len = length(d);
                float2 dir = len > 1e-3 ? d / len : float2(0, 1);
                float2 perp = float2(-dir.y, dir.x);
                bool head = cid == 1u || cid == 2u;
                bool left = cid == 0u || cid == 1u;
                float4 c = head ? cH : cT;
                float2 s = (head ? sH : sT) + dir * (head ? hw : -hw) + perp * (left ? -hw : hw);
                v2s o;
                o.pos = float4(s / halfPx * c.w, c.z, c.w);
                o.uv = float4(left ? -hw : hw, head ? len + hw : -hw, len, core);
                o.ripple = 0;
                o.shade = float4(Fogged(col, c.w), alpha * saturate(wPix / wDraw));
                return o;
            }

            v2s vertSplash(uint vid : SV_VertexID)
            {
                uint nCrown = (uint)_GOPrecipSplashCrown.x, nDrop = (uint)_GOPrecipSplashCrown.y;
                uint perSlot = 1u + nCrown + nDrop;
                uint slot = vid / (6u * perSlot), qi = (vid / 6u) % perSlot, corner = vid % 6u;
                float3 hs = Hash3(slot * 5u + 77u);
                float period = lerp(0.6, 1.4, hs.z);
                float tt = _Time.y / period + hs.x * 7.0;
                float cyc = floor(tt);
                float age = frac(tt) * period;
                if (age > _GOPrecipSplash.x) return NothingS();
                uint cy = (uint)cyc;
                float3 hc = Hash3(slot * 7919u + cy * 104729u + 3u);   // this cycle's place
                float S = _GOPrecipSplashBox.w;
                float2 xz = _GOPrecipSplashBox.xz + frac((hc.xy * S - _GOPrecipSplashBox.xz) / S) * S;
                // The surface from its texel and the two either side in x and z (one fine texel apart): on a plane, slope or
                // not, the second differences are 0, so a slope keeps its splashes (comparing neighbours' heights cut them
                // over 13.5 degrees); an edge, a wall's foot or a car's roof edge (they'd send droplets into the air or
                // through the surface) shows as a kink.
                float tx = _GOOccLayer.z;
                float y0 = SurfaceAt(xz);
                if (y0 < -1000) return NothingS();
                float hx0 = SurfaceAt(xz - float2(tx, 0)), hx1 = SurfaceAt(xz + float2(tx, 0));
                float hz0 = SurfaceAt(xz - float2(0, tx)), hz1 = SurfaceAt(xz + float2(0, tx));
                if (abs(hx0 + hx1 - 2 * y0) > 0.08 || abs(hz0 + hz1 - 2 * y0) > 0.08) return NothingS();
                float3 kd = GO_KindAt(xz);
                if (kd.z * (1 - GO_SnowShare(kd)) < 0.5) return NothingS();   // splashes only where rain falls
                // On the plane through the texels, not the texel's step (a point read stair-steps on a slope).
                float2 off = xz - (floor(xz / tx) + 0.5) * tx;
                float y = y0 + (hx1 - hx0) / (2 * tx) * off.x + (hz1 - hz0) / (2 * tx) * off.y;
                float3 base = float3(xz.x, y, xz.y);
                float4 cc = UnityWorldToClipPos(base + float3(0, 0.05, 0));
                if (cc.w < 0.1) return NothingS();
                // Only on something. A body's box top in the dynamic layer reaches past its round shape, a ledge or a fence
                // with a hedge behind it reads level a texel past its edge: rings and crowns hung in the air there, seen from
                // the street (wx-splash on 1.2: the ripple alone, 2 cm up, changed 2385 pixels above the eye's plane 3.5 cm
                // up, up to the frame's top). So on a raised thing (the surface 3 texels off lower by over 10 cm on some side)
                // the ray to a point 3 cm under the impact must meet the scene by then; seen from below that point is inside
                // what holds it, the ray meets its side first, and the depth test hides the splash as before. Broad level
                // surfaces aren't asked: the forward water isn't in the depth texture, and its rings must stay.
                float t3 = 3 * tx;
                float low = min(min(SurfaceAt(xz - float2(t3, 0)), SurfaceAt(xz + float2(t3, 0))), min(SurfaceAt(xz - float2(0, t3)), SurfaceAt(xz + float2(0, t3))));
                if (low < y - 0.1)
                {
                    float4 cq = UnityWorldToClipPos(base - float3(0, 0.03, 0));
                    float4 sq = ComputeScreenPos(cq);
                    float2 uq = sq.xy / max(1e-6, sq.w);
                    if (cq.w > 0.1 && all(uq > 0) && all(uq < 1))
                    {
                        float sceneQ = LinearEyeDepth(SAMPLE_DEPTH_TEXTURE_LOD(_CameraDepthTexture, float4(uq, 0, 0)));
                        if (sceneQ > cq.w * 1.03 + 0.1) return NothingS();
                    }
                }
                float fade = saturate((_GOPrecipSplash.z - cc.w) / (0.3 * _GOPrecipSplash.z));
                if (fade <= 0) return NothingS();
                uint cid = corner < 3u ? corner : corner == 3u ? 0u : corner == 4u ? 2u : 3u;
                float alpha = _GOPrecipSplashLook.x * fade;
                // One light per impact (its centre a little up), whichever quad.
                float3 lit = Lit(base + float3(0, 0.08, 0), false);

                if (qi == 0u)
                {
                    // The ripple: a soft ring, wide for its radius (a third of it at least), gone fast.
                    float a01 = age / _GOPrecipSplash.w;
                    if (a01 >= 1) return NothingS();
                    float r = lerp(0.02, _GOPrecipSplash.y, sqrt(a01));
                    float2 q = float2(cid == 0u || cid == 1u ? -1 : 1, cid == 1u || cid == 2u ? 1 : -1);
                    float4 c = UnityWorldToClipPos(float3(xz.x + q.x * r, y + 0.02, xz.y + q.y * r));
                    if (c.w < 0.1) return NothingS();
                    float rPix = r / (c.w * _GOPrecipScreen.z);
                    v2s o;
                    o.pos = c;
                    o.uv = float4(q, a01, clamp(2.0 / max(1e-3, rPix), 0.4, 1.0));
                    o.ripple = 1;
                    o.shade = float4(Fogged(lit, c.w), _GOPrecipSplashLook.x * fade);
                    return o;
                }
                if (qi <= nCrown)
                {
                    // The crown: sheets round the impact, rising and leaning out, then falling back.
                    float a = age / _GOPrecipSplashCrown.w;
                    if (a >= 1) return NothingS();
                    float3 hd = Hash3(slot * 131u + cy * 7919u + qi * 17u + 9u);
                    float phi = ((qi - 1u) + 0.8 * (hd.x - 0.5)) * 6.2832 / nCrown;
                    float2 out2 = float2(cos(phi), sin(phi));
                    float R = _GOPrecipSplashCrown.z * (0.4 + 0.6 * sqrt(a));
                    float h = _GOPrecipSplashDrop.w * (0.7 + 0.6 * hd.y) * sin(3.1416 * pow(a, 0.6));
                    float3 pa = base + float3(out2.x, 0, out2.y) * R * 0.8 + float3(0, 0.005, 0);
                    float3 pb = base + float3(out2.x, 0, out2.y) * R + float3(0, 0.005 + h, 0);
                    return Capsule(cid, pa, pb, 2.0 * _GOPrecipSplashDrop.z, alpha * (1 - a * a), lit);
                }
                // A secondary droplet: how many this impact throws is 3 to the level's most.
                uint j = qi - 1u - nCrown;
                float hk = Hash3(slot * 131u + cy * 7919u + 5u).x;
                uint nk = min(nDrop, 3u + (uint)(hk * ((float)nDrop - 2.0 + 0.999)));
                if (j >= nk) return NothingS();
                float3 h1 = Hash3(slot * 131u + cy * 7919u + qi * 17u + 9u);
                float3 h2 = Hash3(slot * 131u + cy * 7919u + qi * 17u + 10u);
                float speed = lerp(_GOPrecipSplashDrop.x, _GOPrecipSplashDrop.y, h1.x);
                float el = radians(lerp(30.0, 70.0, h1.y)), az = h1.z * 6.2832;
                float3 v0 = speed * float3(cos(el) * cos(az), sin(el), cos(el) * sin(az));
                float tl = 2.0 * v0.y / 9.81;   // back at the surface
                float t = age - 0.02 * h2.x;
                if (t < 0 || t >= tl) return NothingS();
                float tp = max(0.0, t - 0.022);   // a shutter's time ago: the streak
                float3 p0 = base + float3(0, 0.005, 0);
                float3 pb = p0 + v0 * t + float3(0, -0.5 * 9.81 * t * t, 0);
                float3 pa = p0 + v0 * tp + float3(0, -0.5 * 9.81 * tp * tp, 0);
                pa.y = max(pa.y, y);
                return Capsule(cid, pa, pb, _GOPrecipSplashDrop.z, alpha, lit);
            }

            float4 fragSplash(v2s i) : SV_Target
            {
                float a;
                if (i.ripple > 0.5)
                {
                    float d = length(i.uv.xy);
                    float ring = saturate(1 - abs(d - 0.6) / i.uv.w);
                    ring = ring * ring * (3 - 2 * ring);
                    float rim = saturate((1 - d) / 0.2);   // no cut at the quad's edge
                    float f = 1 - i.uv.z;
                    a = i.shade.a * f * f * ring * rim * 0.6;
                }
                else
                {
                    float u = i.uv.y < 0 ? i.uv.y : max(0, i.uv.y - i.uv.z);
                    float dist = sqrt(u * u + i.uv.x * i.uv.x);
                    a = i.shade.a * saturate(i.uv.w - dist + 0.5);
                }
                if (a < 1.0 / 512) discard;
                return float4(i.shade.rgb, a);
            }
            ENDCG
        }
        // Pass 2: the veil. Rain past the drawn drops: a few sheets on spheres round the camera, each standing for a shell
        // (from its inner radius, where it is drawn, to the next sheet's), the shells meeting. A pixel's sheet integrates the
        // rain's extinction along its ray from the shell's inner radius to the scene or the shell's outer radius, whichever is
        // nearer, weighted where neither box draws its drops (plus what the boxes' capped drops leave over along that ray), so
        // the haze grows smoothly with the scene's distance (a sheet with its whole shell at one radius drew a seam on the
        // ground that travelled with the camera, F2's 1.1 spikes). Where rain falls and the sky reaches. Near, a sheet is soft
        // falling streaks: columns a few pixels wide, a streak in each sliding down at the fall speed, slanted by the wind, the
        // pattern band-limited to the pixels (a line at least a pixel wide, a soft head) and keeping the band's mean opacity.
        // Where a drop gets well under a pixel wide it fades to that mean: far rain is a grey curtain, not a screen door (the
        // owner's "what are these streaks?" and "very ugly": crisp lines over the whole sky, dotted and in moire up high).
        // Nearest, a plain shell from where the near drops fade in to the first sheet carries what the near box's capped drops
        // leave inside it (F2: from 10 m up, looking down the fall, the 2-5 m band kept 0.72 of its light without it).
        Pass
        {
            ZWrite Off ZTest LEqual Cull Off
            Blend SrcAlpha OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vertVeil
            #pragma fragment fragVeil
            #pragma target 4.5

            struct v2v
            {
                float4 pos : SV_POSITION;
                float4 shade : COLOR0;      // rgb lit and fogged, a the band's opacity here
                float4 sheet : TEXCOORD0;   // x the column (along the sheet), y the streaks' coordinate (m, scrolled), z the seed
                float4 screen : TEXCOORD1;
                float3 ray : TEXCOORD2;     // the world direction from the camera
                float3 span : TEXCOORD3;    // the shell's inner and outer radius (m), z 1 when the boxes reach into it
                float2 left : TEXCOORD4;    // what the near and the middle box leave over along this ray
            };

            /// What each box's capped drops leave over along a ray (its direction d): a size group's streak on the screen is its
            /// velocity against the camera across the ray, over the shutter; its opacity is what it stands for over that, capped,
            /// and the veil carries the rest. Rain falling along a steep ray, or the street rushing at a moving camera, draws
            /// short streaks that cap: with the path's whole length (as the CPU took it) the veil carried too little there (F2
            /// from 10 m up: the light rose with distance; F1: a camera moving at 25 m/s kept 0.74 of the light).
            float2 VeilLeft(float3 d)
            {
                float2 want = 0, shown = 0;
                [unroll] for (int g = 0; g < 4; g++)
                {
                    float3 v = _GOVeilRel[g].xyz;
                    float L = max(length(v - dot(v, d) * d) * _GOVeilLeft.w, _GOVeilLook.x);
                    float2 wg = _GOVeilLeft.xy * (_GOVeilRel[g].w / L);
                    want += wg;
                    shown += min(_GOVeilLeft.z, wg);
                }
                return 1 - shown / max(want, 1e-9);
            }

            /// The share of the rain at p (z its view depth) that is the veil's: what neither box draws, plus the leftover of
            /// what they do (the near box's fading in near the camera as its drops do).
            float VeilShare(float3 p, float z, float2 left)
            {
                float en = BoxFade(p, _GOVeilNear), em = BoxFade(p, _GOVeilMid);
                float nearIn = saturate((z - _GOVeilFall.y) / max(1e-3, _GOVeilFall.y));
                return (1 - en) * (1 - em) + en * left.x * nearIn + em * (1 - en) * left.y;
            }

            static const float VeilColumns = 1571;   // round a sheet: a column is r x 0.004 m wide (about 4 pixels at 1080 rows)

            v2v vertVeil(uint vid : SV_VertexID)
            {
                v2v o = (v2v)0;
                o.pos = float4(0, 0, -2, 1);
                uint nS = (uint)_GOVeil.y, nR = (uint)_GOVeil.z;
                uint perSheet = nS * nR * 6u;
                uint sheet = vid / perSheet, rem = vid % perSheet, cell = rem / 6u, corner = rem % 6u;
                if (sheet >= (uint)_GOVeil.x) return o;
                float4 sh = _GOVeilSheet[sheet];
                if (sh.w < 0.5) return o;
                uint cid = corner < 3u ? corner : corner == 3u ? 0u : corner == 4u ? 2u : 3u;
                bool up = cid == 1u || cid == 2u, right = cid == 2u || cid == 3u;
                float a01 = ((cell % nS) + (right ? 1 : 0)) / (float)nS;
                float phi = a01 * 6.2832;
                float el = lerp(_GOVeilWind.w, _GOVeilWind.y, ((cell / nS) + (up ? 1 : 0)) / (float)nR);
                float3 dir = float3(cos(phi) * cos(el), sin(el), sin(phi) * cos(el));
                float3 p = _WorldSpaceCameraPos + dir * sh.x;
                // Where rain falls here and the sky reaches (the boxes' share is the fragment's, along its stretch of ray).
                float w = 1;
                if (_GOPrecipMode.y < 0.5)
                {
                    float3 kd = GO_KindAt(p.xz);
                    w *= kd.z * (1 - GO_SnowShare(kd));
                }
                if (_GOPrecipTest.w < 0.5 ? p.y < SurfaceAt(p.xz) : _GOPrecipTest.w > 1.5 && p.y < GO_TopPoint(p.xz)) w = 0;
                float4 c = UnityWorldToClipPos(p);
                o.pos = c;
                // The sheet's own coordinates: columns round it (a whole number, so they meet where it closes), slanted by the
                // wind across it; the streaks scroll down at the fall speed.
                float2 across = float2(-sin(phi), cos(phi));
                float slant = dot(_GOVeilWind.xz, across) / max(1, _GOVeilFall.w);
                float cellW = sh.x * 6.2832 / VeilColumns;
                o.sheet = float4(a01 * VeilColumns - p.y * slant / cellW, (p.y + _GOVeilFall.w * _Time.y) / (10 * cellW), sh.z, 0);
                o.screen = ComputeScreenPos(c);
                o.ray = dir;
                o.span = float3(sh.xy, sh.w > 2.5 ? 2 : sh.w > 1.5 ? 1 : 0);
                o.left = sh.w > 1.5 ? VeilLeft(dir) : 0;   // smooth over the directions: the grid's corners carry it
                o.shade = float4(Lit(p, false), w);
                return o;
            }

            float4 fragVeil(v2v i) : SV_Target
            {
                // The stretch of this ray in the shell, in front of the scene (and in the self-test's depth band).
                float3 dir = normalize(i.ray);
                float cosv = max(0.05, dot(dir, -UNITY_MATRIX_V[2].xyz));   // view depth per metre along the ray
                float scene = LinearEyeDepth(SAMPLE_DEPTH_TEXTURE_PROJ(_CameraDepthTexture, UNITY_PROJ_COORD(i.screen)));
                float t0 = i.span.x, t1 = min(scene / cosv, i.span.y);
                if (_GOPrecipMode.w > 0) { t0 = max(t0, _GOPrecipMode.z / cosv); t1 = min(t1, _GOPrecipMode.w / cosv); }
                float thick = t1 - t0;
                if (thick <= 0) discard;
                float w = i.shade.a;
                if (i.span.z > 0.5)
                {
                    float ta = t0 + 0.25 * thick, tb = t0 + 0.75 * thick;
                    w *= 0.5 * (VeilShare(_WorldSpaceCameraPos + dir * ta, ta * cosv, i.left) + VeilShare(_WorldSpaceCameraPos + dir * tb, tb * cosv, i.left));
                }
                float opacity = 1 - exp(-_GOVeilFall.x * thick * w);
                float depth = (t0 + 0.5 * thick) * cosv;
                // The near shell is a plain haze: it carries only what the near box's capped drops leave (a few thousandths).
                if (i.span.z > 1.5)
                {
                    if (opacity < 1.0 / 512) discard;
                    if (_GOPrecipTest.z > 0.5) return float4(1, 1, 1, opacity);
                    return float4(Fogged(i.shade.rgb, depth), opacity);
                }
                // The streaks, band-limited: a line a quarter of a column wide, at least a pixel (its mean kept); a head below
                // fading up, its edge at least a pixel and a half soft. Where the columns or the streaks' period get down to
                // a couple of pixels, or a drop well under a pixel wide, the pattern gives way to its mean.
                float colc = i.sheet.x;
                float fc = max(fwidth(colc), 1e-4);                           // columns per pixel
                float hwc = clamp(fc, 0.25, 0.5);
                float col = floor(colc);
                float hc = Hash3((uint)(col - VeilColumns * floor(col / VeilColumns)) + (uint)i.sheet.z * 7919u).x;
                float across = saturate(1 - abs(frac(colc) - 0.5) / hwc) / hwc;   // mean 1
                float t01 = frac(i.sheet.y + hc * 7.3);
                float hy = clamp(1.5 * fwidth(i.sheet.y), 0.02, 0.4);
                float along = max(saturate(1 - t01 * 2.5), saturate((t01 - 1) / hy + 1)) / (0.2 + 0.5 * hy);   // mean 1
                float wPix = _GOVeilLook.x / max(1e-3, depth * _GOPrecipScreen.z);
                float show = smoothstep(_GOVeilLook.z, _GOVeilLook.y, wPix)
                           * (1 - saturate((fc - 0.35) / 0.15)) * (1 - saturate((hy - 0.15) / 0.2));
                float pat = lerp(1, across * along, _GOVeil.w * show);
                float a = saturate(opacity * pat);
                if (a < 1.0 / 512) discard;
                if (_GOPrecipTest.z > 0.5) return float4(1, 1, 1, a);   // the self-test's light measure
                return float4(Fogged(i.shade.rgb, depth), a);
            }
            ENDCG
        }
        // Pass 3: the self-test's light measure also takes the scene's view depth per pixel (Precip.TestDepth), drawn as the
        // drops are (through the camera's projection, so the same way up), so its open pixels are exact.
        Pass
        {
            ZWrite Off ZTest Always Cull Off
            CGPROGRAM
            #pragma vertex vertDepth
            #pragma fragment fragDepth
            #pragma target 4.5

            struct v2d
            {
                float4 pos : SV_POSITION;
                float4 screen : TEXCOORD0;
            };

            v2d vertDepth(uint vid : SV_VertexID)
            {
                // One triangle over the view: its corners at view depth 1 through the projection.
                float2 ndc = float2((vid << 1) & 2, vid & 2) * 2 - 1;
                float3 vp = float3(ndc.x / UNITY_MATRIX_P[0][0], ndc.y / UNITY_MATRIX_P[1][1], -1);
                v2d o;
                o.pos = mul(UNITY_MATRIX_P, float4(vp, 1));
                o.screen = ComputeScreenPos(o.pos);
                return o;
            }

            float4 fragDepth(v2d i) : SV_Target
            {
                float z = LinearEyeDepth(SAMPLE_DEPTH_TEXTURE_PROJ(_CameraDepthTexture, UNITY_PROJ_COORD(i.screen)));
                return float4(z, z, z, 1);
            }
            ENDCG
        }
    }
}
