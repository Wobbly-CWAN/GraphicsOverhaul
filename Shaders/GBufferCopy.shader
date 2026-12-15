// Graphics Overhaul: texel-for-texel copies out of a camera's G-buffer, for captures that read it back (the self-test's gi-b,
// and the bake's G-buffer cube, r7-bake.md 2.3). Why not a Blit: a camera buffer's Blit binds its source as _MainTex, and a
// built-in identifier that doesn't resolve at that point leaves the previous Blit's source bound, so the copy silently
// holds another buffer. In run gib-a, ResolvedDepth at AfterGBuffer copied RT2's red channel and GBuffer3 (HDR: RT3 is the
// camera target) copied RT2. Here the source is a named global the caller first sets to a sentinel texture and then to the
// identifier; one that doesn't bind reads the sentinel (or 0), never another buffer.
//   Pass 0: _GOCopyDepth, a depth texture (Texture2D<float>, raw: reversed Z on D3D), to a float target's red.
//   Pass 1: _GOCopySrc (Texture2D<float4>), to a float target.
// A full-screen triangle; the target must be the source's size (texel p reads texel p, in memory order).
Shader "Hidden/GraphicsOverhaul/GBufferCopy"
{
    SubShader
    {
        ZTest Always ZWrite Off Cull Off

        CGINCLUDE
        #pragma target 5.0

        Texture2D<float> _GOCopyDepth;
        Texture2D<float4> _GOCopySrc;

        struct v2f { float4 pos : SV_POSITION; };

        v2f vert(uint id : SV_VertexID)
        {
            v2f o;
            float2 uv = float2((id << 1) & 2, id & 2);
            o.pos = float4(uv * 2 - 1, 0.5, 1);
            return o;
        }
        ENDCG

        // 0: depth
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i) : SV_Target { return _GOCopyDepth.Load(int3(i.pos.xy, 0)).xxxx; }
            ENDCG
        }

        // 1: colour
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i) : SV_Target { return _GOCopySrc.Load(int3(i.pos.xy, 0)); }
            ENDCG
        }
    }
}
