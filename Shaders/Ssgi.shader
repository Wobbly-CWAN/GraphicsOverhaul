// The screen-space GI's full-resolution passes (Ssgi.compute does the rest), at AfterLighting before the linear encode, on
// cameras under the linear lighting only: the light buffer (RT3) is linear, pre-exposed light there.
//   Pass 0, the add, into RT3 (Blend One One): the history's term upsampled edge-aware (the working texels round the pixel,
//   weighted by distance, depth and normal), x the surface's diffuse reflectance decoded as Linear.shader's compose does
//   (albedo from RT0 / (1 - max RT1), to linear, under the white limit, x (1 - F0)), x the material's occlusion. RT0.a holds
//   occlusion x the AO term by now (AoCompose pass 1), so the AO is divided back out: the bitmask already found what's
//   occluded, and the bounce comes from exactly those directions. Past the AO's reach the ambient still lit the surface from
//   the covered sectors, so their sky is taken out (Ssgi.compute's covered share, an L1 projection): the linear sky SH
//   deconvolved to radiance (L1: x 1.5 on the linear band) over that set, x the height field's visibility x the material's
//   occlusion x the AO, as the compose lit it, and never more than the compose's whole sky term here. The pass can subtract.
//   Pass 1, the capture, into the working-size radiance buffer: the camera target's copy averaged over each working texel's
//   block, background pixels left out (they hold last frame's finished picture), luminance clamped (the bounce feeds back
//   into this buffer, so a lamp's hot pixels mustn't run away). Premultiplied: alpha is the block's share of geometry, so
//   the compute divides it back out after filtering and silhouettes against the sky keep their light.
// Both draw a full-screen triangle with no viewport, like the compose: in split-screen each camera's targets are its own
// size from 0,0 (T1). Sources are bound as named globals, never through a Blit's _MainTex (run light-g6).
Shader "Hidden/GraphicsOverhaul/Ssgi"
{
    SubShader
    {
        ZTest Always ZWrite Off Cull Off

        CGINCLUDE
        #include "UnityCG.cginc"

        Texture2D<float> _GOSsgiDepth;      // ResolvedDepth (reversed Z: 0 on the background)
        float4 _GOSsgiSizes;                // camera width, height; working width, height
        float _GOSsgiDebug;                 // the self-test's: 0 the bounce, 1 the added light only, 2 the sky taken out only
        float4 _GOSsgiParams;               // x the bounce's strength (x the outdoor share), y the albedo's white limit (linear),
                                            // z camera pixels per working texel (2 or 1), w the captured light's luminance limit
        float4 _GOSsgiUnpack;               // xy XeGTAO's depth unpack

        struct v2f { float4 pos : SV_POSITION; };

        v2f vert(uint id : SV_VertexID)
        {
            v2f o;
            float2 uv = float2((id << 1) & 2, id & 2);
            o.pos = float4(uv * 2 - 1, 0.5, 1);
            return o;
        }
        ENDCG

        // 0: the bounce into RT3
        Pass
        {
            Blend One One
            ColorMask RGB
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0

            Texture2D<float4> _GOSsgiGI;        // working size: the term (rgb), frames accumulated
            Texture2D<float4> _GOSsgiGIB;       // working size: past the AO's reach, the covered share (x), x world direction (yzw)
            float4 _GOLinSHAr, _GOLinSHAg, _GOLinSHAb, _GOLinSHBr, _GOLinSHBg, _GOLinSHBb, _GOLinSHC;  // the compose's sky, linear
            #include "SkyVis.cginc"             // the height field's visibility, as the compose reads it
            #include "Interior.cginc"           // the interior and tunnel probes: the rest of the compose's ambient (G6)
            Texture2D<float4> _GOSsgiPrep;      // working size: view normal, view depth
            Texture2D<float4> _GOSsgiG0;        // RT0: diffuse colour, occlusion (x the AO term by now)
            Texture2D<float4> _GOSsgiG1;        // RT1: specular colour
            Texture2D<float4> _GOSsgiG2;        // RT2: world normal x 0.5 + 0.5
            float4x4 _GOSsgiWorldToView;        // as the compute's
            Texture2D<uint> _GOAo;              // the AO's term and knobs, as its compose read them this frame
            float _GOAoStrength, _GOAoForce;

            float3 FromSrgb(float3 c) { c = saturate(c); return c <= 0.04045 ? c / 12.92 : pow((c + 0.055) / 1.055, 2.4); }
            float Max3(float3 c) { return max(c.r, max(c.g, c.b)); }
            float3 SkySH(float3 n)   // the compose's SH (Linear.shader), L2
            {
                float4 n4 = float4(n, 1);
                float3 r = float3(dot(_GOLinSHAr, n4), dot(_GOLinSHAg, n4), dot(_GOLinSHAb, n4));
                float4 vB = n.xyzz * n.yzzx;
                r += float3(dot(_GOLinSHBr, vB), dot(_GOLinSHBg, vB), dot(_GOLinSHBb, vB));
                r += _GOLinSHC.rgb * (n.x * n.x - n.y * n.y);
                return r;
            }
            // The sky's radiance over the covered set b (share, share x direction), from the SH's L0 and L1: a card's light
            // a0 + a1.n comes from radiance a0 + 1.5 a1.d. a0 is the band-0 term (the packing moved a third of the zz band).
            float3 SkyOver(float4 b)
            {
                float3 a0 = float3(_GOLinSHAr.w, _GOLinSHAg.w, _GOLinSHAb.w) + float3(_GOLinSHBr.z, _GOLinSHBg.z, _GOLinSHBb.z) / 3;
                float3 l1 = float3(dot(_GOLinSHAr.xyz, b.yzw), dot(_GOLinSHAg.xyz, b.yzw), dot(_GOLinSHAb.xyz, b.yzw));
                return max(0, a0 * b.x + 1.5 * l1);
            }
            // The same over the probes' packed SH (GO_AmbientPixel's: Unity's packing, as the sky's).
            float3 ProbesOver(GO_AmbientSH s, float4 b)
            {
                float3 a0 = float3(s.Ar.w, s.Ag.w, s.Ab.w) + float3(s.Br.z, s.Bg.z, s.Bb.z) / 3;
                float3 l1 = float3(dot(s.Ar.xyz, b.yzw), dot(s.Ag.xyz, b.yzw), dot(s.Ab.xyz, b.yzw));
                return max(0, a0 * b.x + 1.5 * l1);
            }

            float Ao(int2 p)
            {
                if (_GOAoForce >= 0) return _GOAoForce;
                return lerp(1.0, min(1.0, _GOAo.Load(int3(p, 0)) / 255.0), _GOAoStrength);
            }

            float4 frag(v2f i) : SV_Target
            {
                int2 p = int2(i.pos.xy);
                float raw = _GOSsgiDepth.Load(int3(p, 0));
                if (!(raw > 0)) return 0;   // the background: left as it is
                float z = _GOSsgiUnpack.x / (_GOSsgiUnpack.y - raw);
                float3 nWS = _GOSsgiG2.Load(int3(p, 0)).xyz * 2 - 1;
                float l = dot(nWS, nWS);
                nWS = l > 1e-6 ? nWS * rsqrt(l) : float3(0, 1, 0);
                float3 n = normalize(mul((float3x3)_GOSsgiWorldToView, nWS));

                // The working texels round this pixel (texel q sits on pixel q x scale), weighted by distance, then by how
                // close their surface is to this one; where none is, the closest in depth.
                float scale = _GOSsgiParams.z;
                int2 size = int2(_GOSsgiSizes.zw);
                float2 t = p / scale;
                int2 t0 = int2(floor(t));
                float2 f = t - t0;
                float3 gi = 0;
                float4 gib = 0, bestGib = 0;
                float wsum = 0, best = 1e30;
                float3 bestGi = 0;
                [unroll] for (int j = 0; j < 4; j++)
                {
                    int2 o = int2(j & 1, j >> 1);
                    int2 k = clamp(t0 + o, 0, size - 1);
                    float bw = (o.x ? f.x : 1 - f.x) * (o.y ? f.y : 1 - f.y);
                    float4 pk = _GOSsgiPrep.Load(int3(k, 0));
                    float3 g = _GOSsgiGI.Load(int3(k, 0)).rgb;
                    float4 gb = _GOSsgiGIB.Load(int3(k, 0));
                    float dz = abs(pk.w - z);
                    if (dz < best) { best = dz; bestGi = g; bestGib = gb; }
                    float w = bw * exp(-dz / (0.03 * z + 0.05)) * pow(saturate(dot(pk.xyz, n)), 4);
                    gi += g * w;
                    gib += gb * w;
                    wsum += w;
                }
                bool near = best < 0.1 * z + 0.5;
                gi = wsum > 1e-4 ? gi / wsum : (near ? bestGi : 0);
                gib = wsum > 1e-4 ? gib / wsum : (near ? bestGib : 0);

                // The surface's diffuse reflectance, as the linear compose decodes it.
                float4 g0 = _GOSsgiG0.Load(int3(p, 0));
                float3 g1 = _GOSsgiG1.Load(int3(p, 0)).rgb;
                float omrG = 1 - Max3(g1);
                float3 albedo = omrG > 0.02 ? g0.rgb / omrG : 0;
                albedo = min(pow(saturate(albedo), 2.2), _GOSsgiParams.y);
                float3 diffuse = albedo * (1 - Max3(FromSrgb(g1)));
                float occ = saturate(g0.a / max(Ao(p), 0.05));   // the material's own occlusion (the AO divided back out)
                float3 add = gi * diffuse * occ;
                // The ambient the compose lit through the covered sectors past the AO's reach (g0.a is occlusion x AO by now):
                // the sky x the height field's visibility, and under cover the probes' light (the room's walls, the openings)
                // by their weight, so indoors the bounce replaces the probes' light from where it finds a surface (G6).
                float vis;
                GO_AmbientSH psh;
                float kP = GO_AmbientPixel(p, raw, nWS, vis, psh);
                float3 ambN = vis * max(0, SkySH(nWS));
                float3 over = vis * SkyOver(gib);
                if (kP > 0)
                {
                    ambN += kP * max(0, GO_AmbientEval(psh, nWS));
                    over += kP * ProbesOver(psh, gib);
                }
                float3 sub = diffuse * g0.a * min(over, ambN);
                float3 o = (_GOSsgiDebug < 0.5 ? add - sub : _GOSsgiDebug < 1.5 ? add : -sub) * _GOSsgiParams.x;
                o = abs(o) <= 60000 ? o : 0;   // NaN and infinity to 0 (comparisons with NaN are false)
                return float4(o, 0);
            }
            ENDCG
        }

        // 1: the capture, RT3's copy into the working-size radiance buffer
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0

            Texture2D<float4> _GOSsgiSrc;       // the camera target's copy, after the bounce went in

            float4 frag(v2f i) : SV_Target
            {
                int2 q = int2(i.pos.xy);
                int scale = (int)_GOSsgiParams.z;
                int2 last = int2(_GOSsgiSizes.xy) - 1;
                float3 sum = 0;
                float cnt = 0;
                int taps = scale >= 2 ? 4 : 1;
                [loop] for (int j = 0; j < taps; j++)
                {
                    int2 o = int2(j & 1, j >> 1);
                    int2 p = min(q * scale + o, last);
                    if (!(_GOSsgiDepth.Load(int3(p, 0)) > 0)) continue;   // the background holds last frame's picture
                    float3 c = max(_GOSsgiSrc.Load(int3(p, 0)).rgb, 0);   // NaN to 0
                    float lum = dot(c, float3(0.2126, 0.7152, 0.0722));
                    c *= min(1, _GOSsgiParams.w / max(lum, 1e-6));
                    sum += min(c, 60000);
                    cnt += 1;
                }
                return float4(sum, cnt) / taps;   // premultiplied by the geometry's share
            }
            ENDCG
        }
    }
}
