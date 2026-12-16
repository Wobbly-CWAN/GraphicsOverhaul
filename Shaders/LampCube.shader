// A point light's static occlusion cube (LampShadows.cs, the lights its live shadows leave out): a camera at the light renders
// the opaque scene into a cube with this in place of its shaders, writing each surface's distance from the light as
// -1 / (1 + d), from both sides. Below zero, unlike any cookie, so the deferred shader (DeferredShading.shader) knows the cube
// for its own; the clear, 0, is nothing there. The nearest wins by the depth test. Opaque surfaces and trees as drawn, cutouts
// cut by their own texture; glass and other transparent things are left out (their RenderType has no subshader here).
Shader "Hidden/GraphicsOverhaul/LampCube"
{
    // A replacement shader takes the material's values only for the names it declares: the game's colour textures are
    // _MainTex or _MainTexture (as PrecipHeight.shader).
    Properties
    {
        _MainTex ("", 2D) = "white" {}
        _MainTexture ("", 2D) = "white" {}
        _Cutoff ("", Float) = 0.5
    }
    CGINCLUDE
    #include "UnityCG.cginc"
    float4 _GOCubeCenter;   // the light's position
    struct v2f { float4 pos : SV_POSITION; float3 w : TEXCOORD0; };
    v2f vert(float4 v : POSITION)
    {
        v2f o;
        o.pos = UnityObjectToClipPos(v);
        o.w = mul(unity_ObjectToWorld, v).xyz;
        return o;
    }
    float4 frag(v2f i) : SV_Target { return float4(-1.0 / (1.0 + distance(i.w, _GOCubeCenter.xyz)), 0, 0, 1); }

    sampler2D _MainTex, _MainTexture;
    float4 _MainTex_ST, _MainTexture_ST;
    float _Cutoff;
    struct v2c { float4 pos : SV_POSITION; float3 w : TEXCOORD0; float4 uv : TEXCOORD1; };
    v2c vertCut(float4 v : POSITION, float2 uv : TEXCOORD0)
    {
        v2c o;
        o.pos = UnityObjectToClipPos(v);
        o.w = mul(unity_ObjectToWorld, v).xyz;
        o.uv = float4(TRANSFORM_TEX(uv, _MainTex), TRANSFORM_TEX(uv, _MainTexture));
        return o;
    }
    float4 fragCut(v2c i) : SV_Target
    {
        clip(min(tex2D(_MainTex, i.uv.xy).a, tex2D(_MainTexture, i.uv.zw).a) - _Cutoff);
        return float4(-1.0 / (1.0 + distance(i.w, _GOCubeCenter.xyz)), 0, 0, 1);
    }
    ENDCG
    SubShader
    {
        Tags { "RenderType" = "Opaque" }
        Pass { ZWrite On ZTest LEqual Cull Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            ENDCG }
    }
    SubShader
    {
        Tags { "RenderType" = "TransparentCutout" }
        Pass { ZWrite On ZTest LEqual Cull Off
            CGPROGRAM
            #pragma vertex vertCut
            #pragma fragment fragCut
            ENDCG }
    }
    SubShader
    {
        Tags { "RenderType" = "TreeOpaque" }
        Pass { ZWrite On ZTest LEqual Cull Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            ENDCG }
    }
    SubShader
    {
        Tags { "RenderType" = "TreeBark" }
        Pass { ZWrite On ZTest LEqual Cull Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            ENDCG }
    }
    SubShader
    {
        Tags { "RenderType" = "TreeLeaf" }
        Pass { ZWrite On ZTest LEqual Cull Off
            CGPROGRAM
            #pragma vertex vertCut
            #pragma fragment fragCut
            ENDCG }
    }
    SubShader
    {
        Tags { "RenderType" = "TreeTransparentCutout" }
        Pass { ZWrite On ZTest LEqual Cull Off
            CGPROGRAM
            #pragma vertex vertCut
            #pragma fragment fragCut
            ENDCG }
    }
}
