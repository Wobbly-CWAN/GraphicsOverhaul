// The screen-space GI's full-resolution passes (Ssgi.compute does the rest), at AfterLighting before the linear encode, on
// cameras under the linear lighting only: the light buffer (RT3) is linear, pre-exposed light there.
//   Pass 0, the add, into RT3 (Blend One One): the history's term upsampled edge-aware (the working texels round the pixel,
//   weighted by distance, depth and normal), x the surface's diffuse reflectance decoded as Linear.shader's compose does
//   (albedo from RT0 / (1 - max RT1), to linear, under the white limit, x (1 - F0)), x the material's occlusion. RT0.a holds
//   occlusion x the AO term by now (AoCompose pass 1), so the AO is divided back out: the bitmask already found what's
//   occluded, and the bounce comes from exactly those directions.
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
            Texture2D<float4> _GOSsgiPrep;      // working size: view normal, view depth
            Texture2D<float4> _GOSsgiG0;        // RT0: diffuse colour, occlusion (x the AO term by now)
            Texture2D<float4> _GOSsgiG1;        // RT1: specular colour
            Texture2D<float4> _GOSsgiG2;        // RT2: world normal x 0.5 + 0.5
            float4x4 _GOSsgiWorldToView;        // as the compute's
            Texture2D<uint> _GOAo;              // the AO's term and knobs, as its compose read them this frame
            float _GOAoStrength, _GOAoForce;

            float3 FromSrgb(float3 c) { c = saturate(c); return c <= 0.04045 ? c / 12.92 : pow((c + 0.055) / 1.055, 2.4); }
            float Max3(float3 c) { return max(c.r, max(c.g, c.b)); }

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
                float wsum = 0, best = 1e30;
                float3 bestGi = 0;
                [unroll] for (int j = 0; j < 4; j++)
                {
                    int2 o = int2(j & 1, j >> 1);
                    int2 k = clamp(t0 + o, 0, size - 1);
                    float bw = (o.x ? f.x : 1 - f.x) * (o.y ? f.y : 1 - f.y);
                    float4 pk = _GOSsgiPrep.Load(int3(k, 0));
                    float3 g = _GOSsgiGI.Load(int3(k, 0)).rgb;
                    float dz = abs(pk.w - z);
                    if (dz < best) { best = dz; bestGi = g; }
                    float w = bw * exp(-dz / (0.03 * z + 0.05)) * pow(saturate(dot(pk.xyz, n)), 4);
                    gi += g * w;
                    wsum += w;
                }
                gi = wsum > 1e-4 ? gi / wsum : (best < 0.1 * z + 0.5 ? bestGi : 0);

                // The surface's diffuse reflectance, as the linear compose decodes it.
                float4 g0 = _GOSsgiG0.Load(int3(p, 0));
                float3 g1 = _GOSsgiG1.Load(int3(p, 0)).rgb;
                float omrG = 1 - Max3(g1);
                float3 albedo = omrG > 0.02 ? g0.rgb / omrG : 0;
                albedo = min(pow(saturate(albedo), 2.2), _GOSsgiParams.y);
                float3 diffuse = albedo * (1 - Max3(FromSrgb(g1)));
                float occ = saturate(g0.a / max(Ao(p), 0.05));   // the material's own occlusion (the AO divided back out)
                float3 add = gi * diffuse * occ * _GOSsgiParams.x;
                return float4(min(max(add, 0), 60000), 0);   // max() takes NaN to 0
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
