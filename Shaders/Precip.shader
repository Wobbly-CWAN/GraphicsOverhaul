// Rain and snow drawn by the mod (Precip.cs), in place of the game's one particle box over the player. Each layer is a fixed
// set of drops in a box that wraps round the camera: a drop's place is its hash in the box plus a displacement the CPU
// integrates from the wind and the fall (one per speed group, kept within the box), taken modulo the box, so the drops stay
// put in the world as the camera moves and the view fills to the fog. No simulation and no CPU per drop.
// A drop is a streak from where it was a shutter time ago to where it is, drawn as a screen-space capsule at least MinPixels
// wide; when the drop is thinner than that, its alpha takes the difference (coverage), so far drops don't alias or flicker.
// Under a roof, a bridge or a tree there is nothing: the top-down height map round the camera (PrecipHeight.shader) gives
// the highest surface, and a drop below it isn't drawn; snow fades as it lands on it. Rain splashes where it lands (pass 1):
// rings spreading on the map's surface, each slot at a new place every cycle.
// Lit like the forward objects: the camera's ambient probe (from above and from the side), the sun or moon, and the nearest
// lamps, set per camera by Precip.cs after the lighting has set them; the camera's fog; soft against the scene's depth.
Shader "Hidden/GraphicsOverhaul/Precip"
{
    CGINCLUDE
    #include "UnityCG.cginc"

    float4 _GOPrecipBox;       // xyz the box's low corner (world: the camera - size / 2), w its size (m)
    float4 _GOPrecipDisp[4];   // xyz each speed group's displacement (m, kept within the box), w the group's speed factor
    float4 _GOPrecipVel;       // xyz the drops' velocity (m/s), w the streak's time (s: the drop's path over it is drawn)
    float4 _GOPrecipSize;      // x width (m), y the least width (pixels), z near fade (m), w the layer's seed
    float4 _GOPrecipEdge;      // x the share of the box's half-width over which drops fade out at its sides, y the same at its
                               // top (the owner saw the near box's side as "a visible seam that travels with the player")
    float4 _GOPrecipLook;      // x kind (0 rain, 1 snow), y alpha, z the soft fade depth (m), w snow's flutter (m) or rain's floor over the haze
    float4 _GOPrecipAmbUp;     // rgb the ambient from above
    float4 _GOPrecipAmbSide;   // rgb the ambient from the side
    float4 _GOPrecipSun;       // rgb the sun's or moon's colour x intensity (what the forward objects get)
    float4 _GOPrecipSunDir;    // xyz toward it
    float4 _GOPrecipFog;       // x on (1) or off (0), y start (linear), z end (linear), w density (exponential modes; 0 linear)
    float4 _GOPrecipFogColor;
    float4 _GOPrecipScreen;    // xy the target's size (pixels), z the size of a pixel at 1 m (2 tan(fov / 2) / height), w the floor over the haze
    // The nearest lamps (Precip.cs picks them per camera).
    #define GO_PRECIP_LIGHTS 16
    float4 _GOPrecipLightPos[GO_PRECIP_LIGHTS];   // xyz position, w 1 / range^2
    float4 _GOPrecipLightCol[GO_PRECIP_LIGHTS];   // rgb colour x intensity x the gain, w 1 for a spot
    float4 _GOPrecipLightDir[GO_PRECIP_LIGHTS];   // xyz the spot's direction, w cos(outer half-angle)
    float4 _GOPrecipLightCone[GO_PRECIP_LIGHTS];  // x cos(inner half-angle)
    float4 _GOPrecipLights;                       // x how many
    // The height map: xy its low corner (world x, z), z its size (m), w 1 when there is one.
    sampler2D _GOPrecipHeight;
    float4 _GOPrecipHeightBox;
    // Splashes: xyz the box's low corner (y unused), w its size; x how long one shows (s), y its largest radius (m), z the
    // distance they fade out by (m).
    float4 _GOPrecipSplashBox;
    float4 _GOPrecipSplash;
    // The wind's eddies: x their reach (m), y their rate (rad/s), z the share that's up and down, w a seed.
    float4 _GOPrecipTurb;
    // Depth of field, as a lens focused on the player: x the focus (m), y the blur circle's diameter in pixels at 1 m in front
    // (diameter = y |1/z - 1/x|), z the least share of a blurred drop's alpha kept (bright flakes stay visible as soft discs),
    // w the largest blur (pixels).
    float4 _GOPrecipDof;
    // Snow's flakes: x the size spread (0 all alike), y the share that are clumps, z how much bigger a clump is, w the outline's
    // irregularity (0 round).
    float4 _GOPrecipFlake;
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
        if (_GOPrecipHeightBox.w < 0.5) return -1e4;
        float2 uv = (xz - _GOPrecipHeightBox.xy) / _GOPrecipHeightBox.z;
        if (any(uv <= 0) || any(uv >= 1)) return -1e4;
        return tex2Dlod(_GOPrecipHeight, float4(uv, 0, 0)).r - 20000;   // stored + 20000: a cleared texel reads -20000
    }

    /// The light on a drop or splash at p: the ambient, the sun or moon, the nearest lamps; snow scatters all round, rain
    /// forward (it glitters between the eye and a lamp, and toward the sun).
    float3 Lit(float3 p, bool snow)
    {
        float3 v = normalize(p - _WorldSpaceCameraPos);
        float3 col;
        if (snow) col = 0.9 * (0.5 * (_GOPrecipAmbUp.rgb + _GOPrecipAmbSide.rgb) + 0.5 * _GOPrecipSun.rgb);
        else
        {
            float glint = pow(saturate(dot(v, _GOPrecipSunDir.xyz)), 12.0);
            // A drop is a small lens: it shows the bright sky above it (the owner's reference: streaks brighter than what's behind).
            col = 1.4 * lerp(_GOPrecipAmbSide.rgb, _GOPrecipAmbUp.rgb, 0.75) + 0.6 * glint * _GOPrecipSun.rgb;

        }
        // Never darker than the haze behind it (run c: rain at dusk drew dark scratches; blizzard flakes dark dashes on snow).
        col = max(col, _GOPrecipScreen.w * _GOPrecipFogColor.rgb);
        int nl = (int)_GOPrecipLights.x;
        for (int li = 0; li < nl; li++)
        {
            float3 L = _GOPrecipLightPos[li].xyz - p;
            float x2 = dot(L, L) * _GOPrecipLightPos[li].w;
            if (x2 >= 1) continue;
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
                float4 shade : COLOR0;      // rgb lit and fogged colour, a the drop's alpha (coverage, near fade, landing)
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

            v2f vert(uint vid : SV_VertexID)
            {
                uint drop = vid / 6u, corner = vid % 6u;
                uint seed = (uint)_GOPrecipSize.w;
                float3 h = Hash3(drop * 3u + seed * 7919u + 1u);
                float3 h2 = Hash3(drop * 3u + seed * 7919u + 2u);
                uint g = drop & 3u;
                float S = _GOPrecipBox.w;
                bool snow = _GOPrecipLook.x > 0.5;
                // Its place: the hash in the box, moved by its group's displacement and the wind's eddies, wrapped round the
                // camera's box. Its streak runs back to where the same reckoning put it a streak's time ago.
                float3 vel = _GOPrecipVel.xyz * _GOPrecipDisp[g].w;
                float3 q = h * S + _GOPrecipDisp[g].xyz;
                float T = _GOPrecipVel.w;
                float3 moved = q + Eddies(q, _Time.y, S);
                float3 back = vel * T + moved - (q - vel * T + Eddies(q - vel * T, _Time.y - T, S));
                float3 p = _GOPrecipBox.xyz + frac((moved - _GOPrecipBox.xyz) / S) * S;
                if (snow)
                {
                    // Snow flutters: a small circle round its path, its own phase and rate (the streak follows it back).
                    float ph = h2.x * 6.2832, w = 1.2 + 1.6 * h2.y, t0 = _Time.y, t1 = _Time.y - T;
                    float2 f0 = float2(sin(t0 * w + ph), cos(t0 * w * 0.83 + ph)) * _GOPrecipLook.w;
                    float2 f1 = float2(sin(t1 * w + ph), cos(t1 * w * 0.83 + ph)) * _GOPrecipLook.w;
                    p.xz += f0;
                    back.xz += f0 - f1;
                }
                // Soft sides and top: each layer thins out toward its box's faces, so the nested boxes add up without a step.
                float2 boxMid = _GOPrecipBox.xz + 0.5 * S;
                float side = max(abs(p.x - boxMid.x), abs(p.z - boxMid.y)) / (0.5 * S);
                float edge = (1 - smoothstep(1 - _GOPrecipEdge.x, 1, side))
                           * (1 - smoothstep(1 - _GOPrecipEdge.y, 1, (p.y - _GOPrecipBox.y) / S));
                if (edge <= 0) return Nothing();
                // Under a roof, a bridge or a tree: nothing. Snow fades as it lands (the last 0.15 m).
                float surface = SurfaceAt(p.xz);
                if (p.y < surface) return Nothing();
                float landing = 1;   // flakes stay whole until they touch (the owner: they should hit the ground, not fade out)
                float3 tail = p - back;
                tail.y = max(tail.y, surface);

                float4 cHead = UnityWorldToClipPos(p), cTail = UnityWorldToClipPos(tail);
                if (cHead.w < 0.05 || cTail.w < 0.05) return Nothing();
                float zMid = 0.5 * (cHead.w + cTail.w);
                // Width: the drop's own at its depth (a snowflake's own size: most near the mean, some clumps), at least the
                // least width; its alpha takes the difference. Out of focus it spreads into a soft disc, its light spread with it.
                float size = 1;
                if (snow)
                {
                    size = exp2(_GOPrecipFlake.x * (2 * h2.z - 1));
                    if (frac(h2.z * 37.1) < _GOPrecipFlake.y) size *= _GOPrecipFlake.z;
                }
                float pix = zMid * _GOPrecipScreen.z;
                float wPix = _GOPrecipSize.x * size / pix;
                float wDraw = max(wPix, _GOPrecipSize.y);
                float coverage = saturate(wPix / wDraw);
                float coc = _GOPrecipDof.y > 0 ? min(_GOPrecipDof.w, _GOPrecipDof.y * abs(1 / zMid - 1 / _GOPrecipDof.x)) : 0;
                float core = 0.5 * wDraw;
                float softPx = 0.5 + 0.5 * coc;
                float spread = (core + 0.5) * (core + 0.5) / ((core + softPx) * (core + softPx));   // the same light over the disc
                coverage *= max(_GOPrecipDof.z, spread);
                float irr = snow ? _GOPrecipFlake.w * saturate(1 - coc / max(1, 2 * core)) : 0;   // blurred flakes come out round
                float hw = core * (1 + 0.45 * irr) + softPx + 0.5;   // the quad's half-width: room for the outline and the blur
                float2 halfPx = 0.5 * _GOPrecipScreen.xy;
                float2 sHead = cHead.xy / cHead.w * halfPx, sTail = cTail.xy / cTail.w * halfPx;
                float2 d = sHead - sTail;
                float len = length(d);
                float2 dir = len > 1e-3 ? d / len : float2(0, 1);
                float2 perp = float2(-dir.y, dir.x);
                // Two triangles over the quad's corners 0 tail-left, 1 head-left, 2 head-right, 3 tail-right: (0 1 2), (0 2 3).
                // Round ends: the quad reaches half a width past each end.
                uint cid = corner < 3u ? corner : corner == 3u ? 0u : corner == 4u ? 2u : 3u;
                bool head = cid == 1u || cid == 2u;
                bool left = cid == 0u || cid == 1u;
                float4 c = head ? cHead : cTail;
                float2 s = (head ? sHead : sTail) + dir * (head ? hw : -hw) + perp * (left ? -hw : hw);
                v2f o;
                o.pos = float4(s / halfPx * c.w, c.z, c.w);
                o.across = float3(left ? -1 : 1, head ? 1 : 0, hw);
                o.cap = float2(head ? len + hw : -hw, len);
                o.flake = float4(core, softPx, h.x * 6.2832 + (snow ? _Time.y * (h2.y - 0.5) * 3 : 0), irr);
                o.screen = ComputeScreenPos(o.pos);
                o.depth = c.w;
                float nearFade = saturate((c.w - _GOPrecipSize.z) / max(1e-3, _GOPrecipSize.z));
                o.shade = float4(Fogged(Lit(p, snow), c.w), _GOPrecipLook.y * coverage * nearFade * landing * edge);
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
                if (a < 1.0 / 512) discard;
                return float4(i.shade.rgb, a);
            }
            ENDCG
        }

        // Pass 1: rain's splashes. Each slot shows a ring for _GOPrecipSplash.x seconds every 0.6 to 1.4 s, at a new place in
        // the box each cycle, on the height map's surface; it spreads to _GOPrecipSplash.y and fades.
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
                float4 uv : TEXCOORD0;   // xy across the ring's quad (-1 to 1), z age (0 to 1), w the ring's width (quad units)
            };

            v2s NothingS()
            {
                v2s o = (v2s)0;
                o.pos = float4(0, 0, -2, 1);
                return o;
            }

            v2s vertSplash(uint vid : SV_VertexID)
            {
                uint slot = vid / 6u, corner = vid % 6u;
                float3 hs = Hash3(slot * 5u + 77u);
                float period = lerp(0.6, 1.4, hs.z);
                float tt = _Time.y / period + hs.x * 7.0;
                float cyc = floor(tt);
                float life = _GOPrecipSplash.x;
                float age = frac(tt) * period;
                if (age > life) return NothingS();
                float3 hc = Hash3(slot * 7919u + ((uint)cyc) * 104729u + 3u);   // this cycle's place
                float S = _GOPrecipSplashBox.w;
                float2 xz = _GOPrecipSplashBox.xz + frac((hc.xy * S - _GOPrecipSplashBox.xz) / S) * S;
                float y = SurfaceAt(xz);
                if (y < -1000) return NothingS();
                float a01 = age / life;
                float r = lerp(0.03, _GOPrecipSplash.y, sqrt(a01));
                uint cid = corner < 3u ? corner : corner == 3u ? 0u : corner == 4u ? 2u : 3u;
                float2 q = float2(cid == 0u || cid == 1u ? -1 : 1, cid == 1u || cid == 2u ? 1 : -1);
                float3 p = float3(xz.x + q.x * r, y + 0.02, xz.y + q.y * r);
                float4 c = UnityWorldToClipPos(p);
                if (c.w < 0.1) return NothingS();
                float depth = c.w;
                float fade = saturate((_GOPrecipSplash.z - depth) / (0.3 * _GOPrecipSplash.z));
                if (fade <= 0) return NothingS();
                // The ring at least a pixel and a half wide.
                float rPix = r / (depth * _GOPrecipScreen.z);
                float width = max(0.12, 1.5 / max(1e-3, rPix));
                v2s o;
                o.pos = c;
                o.uv = float4(q, a01, width);
                o.shade = float4(Fogged(Lit(float3(xz.x, y + 0.05, xz.y), false), depth), _GOPrecipLook.y * 1.6 * fade);
                return o;
            }

            float4 fragSplash(v2s i) : SV_Target
            {
                float d = length(i.uv.xy);
                float ring = saturate(1 - abs(d - 0.85) / i.uv.w);
                float core = saturate(1 - d / 0.35) * saturate(1 - i.uv.z / 0.3);   // the drop's first spray
                float a = i.shade.a * (1 - i.uv.z) * max(ring, 0.7 * core);
                if (a < 1.0 / 512) discard;
                return float4(i.shade.rgb, a);
            }
            ENDCG
        }
    }
}
