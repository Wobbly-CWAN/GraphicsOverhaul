// Graphics Overhaul: the exposure meter (lighting step 1g, option B step 4; ExposureMeter.cs), measure-only for now.
// Pass 0, a Blit from the camera target at AfterSkybox into a small float target (its mips then average it): four taps
// per texel, each undoing the screen's mapping (1b's curve, or the tail above its knee, GoTail.cginc) back to light, then
// dividing by the exposure that frame was drawn with, so the reading is the scene's own (in the sky lookup's radiance):
// surfaces by the lights' exposure, the background (sky and clouds) by the sky's.
//   out: x log luminance, y 1 on geometry, z x * y (so the mip's z / y is the geometry's log-average), w 1.
// The sky's saturation, its haze and sea blends after the curve and the discs added after it don't invert exactly, so its
// share is close, not exact; forward objects and the water draw after AfterSkybox and aren't in it.
Shader "Hidden/GraphicsOverhaul/Meter"
{
    SubShader
    {
        ZTest Always ZWrite Off Cull Off

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma target 5.0
            #include "UnityCG.cginc"
            #include "GoTail.cginc"

            sampler2D _MainTex;
            Texture2D<float> _GOMeterDepth;   // ResolvedDepth (0 on the background, reversed Z)
            float4 _GOMeterK;                 // x the surfaces' exposure, y the sky's, zw the camera's size in pixels
            float4 _GOMeterOut;               // xy one texel of the meter's target, in uv

            float InvEncode(float y)
            {
                if (_GOTail.w > 0 && y > _GOTail.y) return _GOTail.x + _GOTail.w / _GOTail.z * (exp((y - _GOTail.y) / _GOTail.w) - 1);
                y = clamp(y, 0, 0.9995);
                return -log(1 - pow(y, 2.2));
            }

            float4 frag(v2f_img i) : SV_Target
            {
                float4 o = 0;
                [unroll] for (int k = 0; k < 4; k++)
                {
                    float2 uv = i.uv + (float2(k & 1, k >> 1) - 0.5) * 0.5 * _GOMeterOut.xy;   // the texel's four quarters
                    float3 y = max(0, tex2Dlod(_MainTex, float4(uv, 0, 0)).rgb);
                    float3 x = float3(InvEncode(y.r), InvEncode(y.g), InvEncode(y.b));
                    int2 p = clamp(int2(uv * _GOMeterK.zw), 0, int2(_GOMeterK.zw) - 1);
                    float geo = _GOMeterDepth.Load(int3(p, 0)) > 0 ? 1 : 0;
                    float L = dot(x, float3(0.2126, 0.7152, 0.0722)) / max(1e-6, geo > 0.5 ? _GOMeterK.x : _GOMeterK.y);
                    float lg = log(max(L, 1e-5));
                    o += float4(lg, geo, lg * geo, 1);
                }
                return o * 0.25;
            }
            ENDCG
        }
    }
}
