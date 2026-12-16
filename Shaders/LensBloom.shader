// Graphics Overhaul: the lens bloom on the physical model (Bloom.cs, LensBloom.cs). No threshold: a fixed share of all the
// light on screen is spread by a wide kernel, as a lens and an eye scatter it (and the air, by its haze), so a dim wall's glow
// sits far under the wall itself and a bulb thousands of times brighter than the street shows a halo. Per camera, at
// AfterForwardAlpha (after the transparents, the fog and the rain; before the game's post-processing), on the frame as it
// stands: everything in it was encoded by 1b's curve with the tail above its knee (GoTail.cginc: the linear encode, the sky
// and the clouds), which the passes undo per channel to the light x the camera exposed, so the bloom sees each emitter's
// real magnitude, not a frame clipped at white.
//   0  prefilter: the frame, undone to x and capped (a ceiling in cd/m2, not a look), to half size (a 4x4 tent, exact per texel)
//   1  down: one level to the next (Call of Duty: Advanced Warfare's 13 taps; 4 bilinear taps on Low)
//   2  up: this level's share (c_i x its own) plus the next level's sum, through a 3x3 tent
//   3  composite: x (1 - w) + the sum, w the shares' total (energy kept: what the halo gets, the pixel gives), encoded back as
//      the frame's change only (frame + enc(new) - enc(x)), so values outside the encode's range (raw forward emissives) keep
//      their own
//   4  the self-test's: x as decoded and capped;  5  the self-test's: the halo alone (the sum, full size)
// Full-screen triangles, no viewport: in split-screen each camera's targets are its own size from 0,0 (T1).
Shader "Hidden/GraphicsOverhaul/LensBloom"
{
    SubShader
    {
        ZTest Always ZWrite Off Cull Off

        CGINCLUDE
        #pragma target 5.0
        #include "UnityCG.cginc"
        #include "GoTail.cginc"

        Texture2D<float4> _GOLBFrame;   // the camera target's copy (full size)
        Texture2D<float4> _GOLBSrc;     // pass 1: the level above; passes 2, 3, 5: the sum from the level below
        Texture2D<float4> _GOLBMip;     // pass 2: this level's own (from the down chain)
        SamplerState linear_clamp_sampler;
        float4 _GOLBParams;             // x the cap (x, per pixel's largest channel), y w (the shares' total), z c_i (pass 2), w 1: a level below to add (pass 2)
        float4 _GOLBSize;               // xy the source's size, zw the target's (pixels)

        struct v2f { float4 pos : SV_POSITION; };

        v2f vert(uint id : SV_VertexID)
        {
            v2f o;
            float2 uv = float2((id << 1) & 2, id & 2);
            o.pos = float4(uv * 2 - 1, 0.5, 1);
            return o;
        }

        // The screen's value back to x: the tail's inverse above its start, the curve's below.
        float Dec1(float y)
        {
            if (_GOTail.w > 0 && y > _GOTail.y) return _GOTail.x + _GOTail.w / _GOTail.z * (exp(min((y - _GOTail.y) / _GOTail.w, 30)) - 1);
            y = clamp(y, 0, 0.99999);
            return -log(1 - pow(y, 2.2));
        }

        float3 Dec(float3 v)
        {
            v = max(0, v);   // NaN to 0 as well
            float3 x = float3(Dec1(v.r), Dec1(v.g), Dec1(v.b));
            float m = max(x.r, max(x.g, x.b));
            return m > _GOLBParams.x ? x * (_GOLBParams.x / m) : x;   // the cap keeps the hue
        }

        float3 Enc(float3 x) { x = max(0, x); return pow(1 - exp(-x), 1.0 / 2.2) + GoTailAdd(x); }

        float3 Tent9(float2 uv, float2 texel)
        {
            float4 d = texel.xyxy * float4(1, 1, -1, 0);
            float3 s = _GOLBSrc.SampleLevel(linear_clamp_sampler, uv - d.xy, 0).rgb;
            s += _GOLBSrc.SampleLevel(linear_clamp_sampler, uv - d.wy, 0).rgb * 2;
            s += _GOLBSrc.SampleLevel(linear_clamp_sampler, uv - d.zy, 0).rgb;
            s += _GOLBSrc.SampleLevel(linear_clamp_sampler, uv + d.zw, 0).rgb * 2;
            s += _GOLBSrc.SampleLevel(linear_clamp_sampler, uv, 0).rgb * 4;
            s += _GOLBSrc.SampleLevel(linear_clamp_sampler, uv + d.xw, 0).rgb * 2;
            s += _GOLBSrc.SampleLevel(linear_clamp_sampler, uv + d.zy, 0).rgb;
            s += _GOLBSrc.SampleLevel(linear_clamp_sampler, uv + d.wy, 0).rgb * 2;
            s += _GOLBSrc.SampleLevel(linear_clamp_sampler, uv + d.xy, 0).rgb;
            return s * (1.0 / 16);
        }
        ENDCG

        // 0: prefilter, the frame to half size
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i) : SV_Target
            {
                int2 q = int2(i.pos.xy);
                int2 hi = int2(_GOLBSize.xy) - 1;
                static const float w4[4] = { 1, 3, 3, 1 };
                float3 s = 0;
                [unroll] for (int y = 0; y < 4; y++)
                    [unroll] for (int x = 0; x < 4; x++)
                    {
                        int2 p = clamp(q * 2 + int2(x - 1, y - 1), 0, hi);
                        s += Dec(_GOLBFrame.Load(int3(p, 0)).rgb) * (w4[x] * w4[y]);
                    }
                return float4(s * (1.0 / 64), 1);
            }
            ENDCG
        }

        // 1: down, one level (13 taps; the Low quality's 4 when _GOLBParams.z < 0)
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float3 S(float2 uv) { return _GOLBSrc.SampleLevel(linear_clamp_sampler, uv, 0).rgb; }
            float4 frag(v2f i) : SV_Target
            {
                float2 uv = i.pos.xy / _GOLBSize.zw;
                float2 t = 1.0 / _GOLBSize.xy;
                if (_GOLBParams.z < 0)
                    return float4((S(uv + t * float2(-1, -1)) + S(uv + t * float2(1, -1)) + S(uv + t * float2(-1, 1)) + S(uv + t * float2(1, 1))) * 0.25, 1);
                float3 a = S(uv + t * float2(-2, -2)), b = S(uv + t * float2(0, -2)), c = S(uv + t * float2(2, -2));
                float3 d = S(uv + t * float2(-1, -1)), e = S(uv + t * float2(1, -1));
                float3 f = S(uv + t * float2(-2, 0)), g = S(uv), h = S(uv + t * float2(2, 0));
                float3 j = S(uv + t * float2(-1, 1)), k = S(uv + t * float2(1, 1));
                float3 l = S(uv + t * float2(-2, 2)), m = S(uv + t * float2(0, 2)), n = S(uv + t * float2(2, 2));
                float3 o = (d + e + j + k) * 0.125 + (a + c + l + n) * 0.03125 + (b + f + h + m) * 0.0625 + g * 0.125;
                return float4(o, 1);
            }
            ENDCG
        }

        // 2: up, this level's share plus the sum from the level below
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i) : SV_Target
            {
                float2 uv = i.pos.xy / _GOLBSize.zw;
                float3 s = _GOLBMip.Load(int3(int2(i.pos.xy), 0)).rgb * _GOLBParams.z;
                if (_GOLBParams.w > 0.5) s += Tent9(uv, 1.0 / _GOLBSize.xy);
                return float4(s, 1);
            }
            ENDCG
        }

        // 3: composite into the frame
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i) : SV_Target
            {
                int2 p = int2(i.pos.xy);
                float4 v = _GOLBFrame.Load(int3(p, 0));
                float3 x = Dec(v.rgb);
                float3 halo = Tent9(i.pos.xy / _GOLBSize.zw, 1.0 / _GOLBSize.xy);
                float3 o = max(0, v.rgb) + Enc(x * (1 - _GOLBParams.y) + halo) - Enc(x);
                return float4(o, v.a);
            }
            ENDCG
        }

        // 4: the self-test's, x as decoded and capped
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i) : SV_Target { return float4(Dec(_GOLBFrame.Load(int3(int2(i.pos.xy), 0)).rgb), 1); }
            ENDCG
        }

        // 5: the self-test's, the halo alone at full size
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i) : SV_Target { return float4(Tent9(i.pos.xy / _GOLBSize.zw, 1.0 / _GOLBSize.xy), 1); }
            ENDCG
        }
    }
}
