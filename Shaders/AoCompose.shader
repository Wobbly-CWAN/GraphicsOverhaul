// The compose pass of the lighting (research.md, "the compose pass"), first form (step 1c): the GTAO term on the ambient
// only, at BeforeReflections, per camera.
//   Pass 0, into RT3 (the camera target; signed half float, HDR is forced while the lighting is on):
//     RT3 += diffuse x matOcc x (G(ao x SH(n)) - G(SH(n)))
//   The G-buffer pass wrote diffuse x matOcc x G(SH(n)) into RT3 (the Standard deferred path, in gamma), so this takes out
//   exactly the occluded share of the ambient: emission and the sun stay as they were (the game's MSVO darkened them too).
//   G is the compiled gamma encode, clamp included. The SH is the one the G-buffer pass saw (the lighting's, per camera);
//   the normal is RT2's vector un-normalised, as the game's shaders evaluate it.
//   Pass 1, into RT0's alpha: occlusion x ao, which the built-in reflections pass multiplies every reflection by.
// Both draw a full-screen triangle with no viewport: in split-screen each camera's targets are its own size from 0,0 (T1).
Shader "Hidden/GraphicsOverhaul/AoCompose"
{
    SubShader
    {
        ZTest Always ZWrite Off Cull Off
        // Geometry only, as the built-in deferred passes do (Internal-DeferredShading's decode pass): the sky's pixels hold
        // a stale G-buffer at this point, which the skybox overwrites later.
        Stencil { Ref [_StencilNonBackground] ReadMask [_StencilNonBackground] CompBack Equal CompFront Equal }

        CGINCLUDE
        #include "UnityCG.cginc"

        Texture2D<uint> _GOAo;          // XeGTAO's final term: visibility x 255 (decode min(1, v / 255))
        float _GOAoStrength;            // 0 off, 1 as computed (the lighting's outdoor share, so it fades with the game's AO)
        float _GOAoForce;               // the self-test's override: at 0 or more, the AO is this everywhere

        struct v2f { float4 pos : SV_POSITION; };

        v2f vert(uint id : SV_VertexID)
        {
            v2f o;
            float2 uv = float2((id << 1) & 2, id & 2);
            o.pos = float4(uv * 2 - 1, 0.5, 1);
            return o;
        }

        float Ao(int2 p)
        {
            if (_GOAoForce >= 0) return _GOAoForce;
            float v = min(1.0, _GOAo.Load(int3(p, 0)) / 255.0);
            return lerp(1.0, v, _GOAoStrength);
        }
        ENDCG

        // 0: the ambient's occluded share out of RT3
        Pass
        {
            Blend One One
            ColorMask RGB
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0

            Texture2D<float4> _GOGBuf0;     // RT0: diffuse colour, material occlusion
            Texture2D<float4> _GOGBuf2;     // RT2: world normal x 0.5 + 0.5
            float4 _GOSHAr, _GOSHAg, _GOSHAb, _GOSHBr, _GOSHBg, _GOSHBb, _GOSHC;

            float3 SH(float3 n)
            {
                float4 n4 = float4(n, 1);
                float3 r;
                r.r = dot(_GOSHAr, n4);
                r.g = dot(_GOSHAg, n4);
                r.b = dot(_GOSHAb, n4);
                float4 vB = n.xyzz * n.yzzx;
                r.r += dot(_GOSHBr, vB);
                r.g += dot(_GOSHBg, vB);
                r.b += dot(_GOSHBb, vB);
                r += _GOSHC.rgb * (n.x * n.x - n.y * n.y);
                return r;
            }

            float3 G(float3 x) { return max(1.055 * pow(max(x, 0), 0.416666667) - 0.055, 0); }

            float4 frag(v2f i) : SV_Target
            {
                int2 p = int2(i.pos.xy);
                float ao = Ao(p);
                float4 g0 = _GOGBuf0.Load(int3(p, 0));
                float3 n = _GOGBuf2.Load(int3(p, 0)).xyz * 2 - 1;
                float3 b = max(0, SH(n));
                return float4(g0.rgb * g0.a * (G(ao * b) - G(b)), 0);
            }
            ENDCG
        }

        // 1: RT0.a x ao (the reflections' occlusion)
        Pass
        {
            Blend Zero SrcAlpha
            ColorMask A
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0

            float4 frag(v2f i) : SV_Target
            {
                return float4(0, 0, 0, Ao(int2(i.pos.xy)));
            }
            ENDCG
        }

        // 2 (the self-test's): the raw AO term into a float target, which can be read back (R8_UINT can't)
        Pass
        {
            ColorMask R
            Stencil { Comp Always }   // the whole term, sky included, into the test's own target
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0

            float4 frag(v2f i) : SV_Target
            {
                return float4(min(1.0, _GOAo.Load(int3(int2(i.pos.xy), 0)) / 255.0), 0, 0, 1);
            }
            ENDCG
        }
    }
}
