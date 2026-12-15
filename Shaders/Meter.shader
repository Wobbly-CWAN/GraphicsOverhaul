// Graphics Overhaul: the exposure meter (lighting step 1g, option B step 4; ExposureMeter.cs), measure-only for now.
// Pass 0, drawn over a small float target from a camera-sized copy of the camera target at AfterSkybox (its mips then
// average it): a full-screen triangle reading _GOMeterSrc, as the linear compose does. The first meter sampled the copy
// through a material Blit's _MainTex, with no Properties block; it read the other view's image in split screen (run
// light-g6 g) and read slightly off in one view too (the card 5.553 against 5.618 now); the cause isn't settled, pass 1
// is that Blit with _MainTex declared, kept for the self-test to settle it. Four taps per texel, each undoing the screen's
// mapping (1b's curve, or the tail above its knee, GoTail.cginc) back to light, then dividing by the exposure that frame
// was drawn with, so the reading is the scene's own (in the sky lookup's radiance): surfaces by the lights' exposure, the
// background (sky and clouds) by the sky's.
//   out: x log luminance, y 1 on geometry, z x * y (so the mip's z / y is the geometry's log-average), w 1.
// The sky's haze and sea blends after the curve and the discs added after it don't invert exactly, so its share is close,
// not exact; forward objects and the water draw after AfterSkybox and aren't in it.
Shader "Hidden/GraphicsOverhaul/Meter"
{
    Properties
    {
        _MainTex ("Source (pass 1, the self-test's)", 2D) = "black" {}
    }
    SubShader
    {
        ZTest Always ZWrite Off Cull Off

        CGINCLUDE
        #pragma target 5.0
        #include "UnityCG.cginc"
        #include "GoTail.cginc"

        Texture2D<float> _GOMeterDepth;   // ResolvedDepth (0 on the background, reversed Z)
        float4 _GOMeterK;                 // x the surfaces' exposure, y the sky's, zw the camera's size in pixels
        float4 _GOMeterOut;               // xy one texel of the meter's target, in uv
        float _GOSaturation;              // the sky's (Sky.ToScreen: the saturation goes on after the exposure curve)

        float InvEncode(float y)
        {
            if (_GOTail.w > 0 && y > _GOTail.y) return _GOTail.x + _GOTail.w / _GOTail.z * (exp((y - _GOTail.y) / _GOTail.w) - 1);
            y = clamp(y, 0, 0.9995);
            return -log(1 - pow(y, 2.2));
        }

        // One tap: the screen value y at uv (the copy and the depth share it) as (log luminance, geometry).
        float2 Tap(float3 y, float2 uv)
        {
            y = max(0, y);
            int2 p = clamp(int2(uv * _GOMeterK.zw), 0, int2(_GOMeterK.zw) - 1);
            float geo = _GOMeterDepth.Load(int3(p, 0)) > 0 ? 1 : 0;
            float3 x;
            if (geo > 0.5) x = min(float3(InvEncode(y.r), InvEncode(y.g), InvEncode(y.b)), 64);   // forward emissives arrive raw (up to 85.6); the tail's inverse is an exponential
            else
            {
                // The sky and clouds: Sky.ToScreen backwards (the gamma, the saturation about the luminance, the curve).
                float3 c = pow(saturate(y), 2.2);
                float l = dot(c, float3(0.2126, 0.7152, 0.0722));
                c = clamp(l + (c - l) / max(_GOSaturation, 0.05), 0, 0.9995);
                x = -log(1 - c);
            }
            float L = dot(x, float3(0.2126, 0.7152, 0.0722)) / max(1e-6, geo > 0.5 ? _GOMeterK.x : _GOMeterK.y);
            return float2(log(max(L, 1e-5)), geo);
        }

        float2 Quarter(int k) { return (float2(k & 1, k >> 1) - 0.5) * 0.5 * _GOMeterOut.xy; }   // the texel's four quarters
        float4 Out(float2 t) { return float4(t.x, t.y, t.x * t.y, 1); }
        ENDCG

        // 0: the meter
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag

            Texture2D<float4> _GOMeterSrc;    // the camera target's camera-sized copy
            SamplerState linear_clamp_sampler;

            struct v2f { float4 pos : SV_POSITION; };

            v2f vert(uint id : SV_VertexID)
            {
                v2f o;
                float2 uv = float2((id << 1) & 2, id & 2);
                o.pos = float4(uv * 2 - 1, 0.5, 1);
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {
                float2 uv0 = i.pos.xy * _GOMeterOut.xy;   // this texel's centre over the copy (colour and depth alike)
                float4 o = 0;
                [unroll] for (int k = 0; k < 4; k++)
                {
                    float2 uv = uv0 + Quarter(k);
                    o += Out(Tap(_GOMeterSrc.SampleLevel(linear_clamp_sampler, uv, 0).rgb, uv));
                }
                return o * 0.25;
            }
            ENDCG
        }

        // 1: the first meter's way, a material Blit sampling _MainTex (declared above this time): the self-test's
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag

            sampler2D _MainTex;

            float4 frag(v2f_img i) : SV_Target
            {
                float4 o = 0;
                [unroll] for (int k = 0; k < 4; k++)
                {
                    float2 uv = i.uv + Quarter(k);
                    o += Out(Tap(tex2Dlod(_MainTex, float4(uv, 0, 0)).rgb, uv));
                }
                return o * 0.25;
            }
            ENDCG
        }
    }
}
