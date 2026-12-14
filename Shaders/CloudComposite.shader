// Graphics Overhaul: lays the mod's cloud buffer (drawn smaller, Cloud.shader with _GOOffscreen) over the camera's sky.
// A full-screen triangle pinned to the far plane and depth-tested: only sky pixels take clouds, at full resolution, so the
// world's edges stay sharp however small the buffer. The buffer holds premultiplied colour and coverage.
Shader "Hidden/GraphicsOverhaul/CloudComposite"
{
    SubShader
    {
        Tags { "Queue" = "Transparent" "RenderType" = "Transparent" "IgnoreProjector" = "True" }
        Pass
        {
            Cull Off ZWrite Off ZTest LEqual
            Blend One OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _GOCloudBuf;

            struct v2f { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };

            // The mesh is one triangle, (-1,-1) (3,-1) (-1,3): the whole view, with +y the top of the view.
            v2f vert(float4 v : POSITION)
            {
                v2f o;
                o.uv = v.xy * 0.5 + 0.5;   // the buffer was drawn the way Unity draws into textures: v 0 is the bottom
                o.pos = float4(v.x, v.y * _ProjectionParams.x, 0, 1);   // x is -1 when this camera's drawing is flipped
            #if defined(UNITY_REVERSED_Z)
                o.pos.z = 1e-7;
            #else
                o.pos.z = 1 - 1e-7;
            #endif
                return o;
            }

            float4 frag(v2f i) : SV_Target { return tex2D(_GOCloudBuf, i.uv); }
            ENDCG
        }
    }
}
