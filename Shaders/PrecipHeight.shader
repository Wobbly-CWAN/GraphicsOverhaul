// The top-down height map for the mod's rain and snow (Precip.cs): an orthographic camera looking down renders the opaque
// scene with this in place of its shaders, writing each surface's world height (the highest wins: the camera looks down
// and the depth test keeps the nearest). A drop below the map's height there is under a roof, a bridge or a tree; a
// splash lands at it. Opaque surfaces, tree trunks, and leaves cut out as drawn; grass and transparent things let it through. A second render takes everything on the Water layer whatever its tag (the sea is transparent), so
// rain stops at the sea and rings on it.
Shader "Hidden/GraphicsOverhaul/PrecipHeight"
{
    // A replacement shader takes the material's values only for the names it declares: the game's own shaders call their
    // colour texture _MainTex or _MainTexture, so both are here, white when a material has neither (else leaves read as cut
    // away or solid by chance).
    Properties
    {
        _MainTex ("", 2D) = "white" {}
        _MainTexture ("", 2D) = "white" {}
        _Cutoff ("", Float) = 0.5
    }
    CGINCLUDE
    #include "UnityCG.cginc"
    struct v2f { float4 pos : SV_POSITION; float y : TEXCOORD0; };
    v2f vert(float4 v : POSITION)
    {
        v2f o;
        o.pos = UnityObjectToClipPos(v);
        o.y = mul(unity_ObjectToWorld, v).y;
        return o;
    }
    float4 frag(v2f i) : SV_Target { return float4(i.y + 20000, i.y + 20000, 0, 1); }   // R the top, G the meshes' top (the same here)

    // Leaves: cut out by the material's own texture and threshold, as they're drawn.
    sampler2D _MainTex, _MainTexture;
    float4 _MainTex_ST, _MainTexture_ST;
    float _Cutoff;
    struct v2c { float4 pos : SV_POSITION; float y : TEXCOORD0; float4 uv : TEXCOORD1; };
    v2c vertCut(float4 v : POSITION, float2 uv : TEXCOORD0)
    {
        v2c o;
        o.pos = UnityObjectToClipPos(v);
        o.y = mul(unity_ObjectToWorld, v).y;
        o.uv = float4(TRANSFORM_TEX(uv, _MainTex), TRANSFORM_TEX(uv, _MainTexture));
        return o;
    }
    float4 fragCut(v2c i) : SV_Target
    {
        clip(min(tex2D(_MainTex, i.uv.xy).a, tex2D(_MainTexture, i.uv.zw).a) - _Cutoff);   // the lower alpha: whichever it draws with
        return float4(i.y + 20000, i.y + 20000, 0, 1);
    }
    ENDCG
    SubShader
    {
        Tags { "RenderType" = "Opaque" }
        Pass
        {
            ZWrite On ZTest LEqual Cull Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            ENDCG
        }
    }
    SubShader
    {
        Tags { "RenderType" = "TransparentCutout" }
        Pass
        {
            ZWrite On ZTest LEqual Cull Off
            CGPROGRAM
            #pragma vertex vertCut
            #pragma fragment fragCut
            ENDCG
        }
    }
    SubShader
    {
        Tags { "RenderType" = "TreeOpaque" }
        Pass
        {
            ZWrite On ZTest LEqual Cull Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            ENDCG
        }
    }
    SubShader
    {
        Tags { "RenderType" = "TreeBark" }
        Pass
        {
            ZWrite On ZTest LEqual Cull Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            ENDCG
        }
    }
    SubShader
    {
        Tags { "RenderType" = "TreeLeaf" }
        Pass
        {
            ZWrite On ZTest LEqual Cull Off
            CGPROGRAM
            #pragma vertex vertCut
            #pragma fragment fragCut
            ENDCG
        }
    }
    SubShader
    {
        Tags { "RenderType" = "TreeTransparentCutout" }
        Pass
        {
            ZWrite On ZTest LEqual Cull Off
            CGPROGRAM
            #pragma vertex vertCut
            #pragma fragment fragCut
            ENDCG
        }
    }
}
