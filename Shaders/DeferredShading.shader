// Unity built-in shader source. Copyright (c) 2016 Unity Technologies. MIT license (see license.txt)
// Graphics Overhaul: Internal-DeferredShading from Unity 2022.3.62f2, plus the clouds' shadows on the mod's sun or moon
// (the lighting plan's step 1e; CloudShadows.cs puts it in the DeferredShading slot). Only on a directional light whose
// direction is the active light's, and only where the mod's lighting has opened a camera (_GOLightGate); everything else
// renders as Unity's own. The light's intensity carries the map's area average (avg'), for forward objects such as the
// water; here each deferred pixel gets T(x) / avg' on top, so the product is the map's own transmittance T(x).

Shader "Hidden/GraphicsOverhaul/DeferredShading" {
Properties {
    _LightTexture0 ("", any) = "" {}
    _LightTextureB0 ("", 2D) = "" {}
    _ShadowMapTexture ("", any) = "" {}
    _SrcBlend ("", Float) = 1
    _DstBlend ("", Float) = 1
}
SubShader {

// Pass 1: Lighting pass
//  LDR case - Lighting encoded into a subtractive ARGB8 buffer
//  HDR case - Lighting additively blended into floating point buffer
Pass {
    ZWrite Off
    Blend [_SrcBlend] [_DstBlend]

CGPROGRAM
#pragma target 3.0
#pragma vertex vert_deferred
#pragma fragment frag
#pragma multi_compile_lightpass
#pragma multi_compile ___ UNITY_HDR_ON

#pragma exclude_renderers nomrt

#include "UnityCG.cginc"
#include "UnityDeferredLibrary.cginc"
#include "UnityPBSLighting.cginc"
#include "UnityStandardUtils.cginc"
#include "UnityGBuffer.cginc"
#include "UnityStandardBRDF.cginc"

sampler2D _CameraGBufferTexture0;
sampler2D _CameraGBufferTexture1;
sampler2D _CameraGBufferTexture2;

float _GOLightGate;           // 1 inside the lighting's bracket on a camera it lights, 0 (unset) everywhere else
float4 _GOShadowLightFwd;     // the active light's forward direction now (the gate); w the mod's share of that light
float4 _GOShadowMapDir;       // the map's light direction, toward the light (frozen with the map)
float4 _GOShadowMapArea;      // x, z of the map's centre (m), its half-extent (m), texels per side
float4 _GOShadowMapTerms;     // x 1 / avg', y the pattern's weight (0 at a low sun: the average only), z the cloud base (m), w the top (m)
sampler2D _GOShadowMap;       // transmittance exp(-tau) on the y = 0 grid

// The ratio for a point: its ray toward the light meets y = 0 where the map was marched from, so the same clouds.
float CloudShadowRatio(float3 wpos)
{
    float3 L = _GOShadowMapDir.xyz;
    if (L.y < 1e-3) return 1;
    float3 p0 = wpos - L * (wpos.y / L.y);
    float2 uv = (p0.xz - _GOShadowMapArea.xy) / (2.0 * _GOShadowMapArea.z) + 0.5;
    float T = tex2Dlod(_GOShadowMap, float4(uv, 0, 0)).r;
    float2 e = min(uv, 1.0 - uv) * _GOShadowMapArea.w;
    float inside = saturate(min(e.x, e.y) / 4.0);   // past the edge: back to the average over the last 4 texels
    float ratio = lerp(1.0, T * _GOShadowMapTerms.x, _GOShadowMapTerms.y * inside);
    // Above the cloud base, the clouds below don't shadow it: full light by the top (1 / avg' undoes the light's average).
    float above = saturate((wpos.y - _GOShadowMapTerms.z) / max(1.0, _GOShadowMapTerms.w - _GOShadowMapTerms.z));
    return lerp(ratio, _GOShadowMapTerms.x, above);
}

half4 CalculateLight (unity_v2f_deferred i)
{
    float3 wpos;
    float2 uv;
    float atten, fadeDist;
    UnityLight light;
    UNITY_INITIALIZE_OUTPUT(UnityLight, light);
    UnityDeferredCalculateLightParams (i, wpos, uv, light.dir, atten, fadeDist);

    light.color = _LightColor.rgb * atten;
#if defined (DIRECTIONAL) || defined (DIRECTIONAL_COOKIE)
    if (_GOLightGate > 0.5 && dot(_LightDir.xyz, _GOShadowLightFwd.xyz) > 0.999)
        light.color *= 1.0 + _GOShadowLightFwd.w * (CloudShadowRatio(wpos) - 1.0);
#endif

    // unpack Gbuffer
    half4 gbuffer0 = tex2D (_CameraGBufferTexture0, uv);
    half4 gbuffer1 = tex2D (_CameraGBufferTexture1, uv);
    half4 gbuffer2 = tex2D (_CameraGBufferTexture2, uv);
    UnityStandardData data = UnityStandardDataFromGbuffer(gbuffer0, gbuffer1, gbuffer2);

    float3 eyeVec = normalize(wpos-_WorldSpaceCameraPos);
    half oneMinusReflectivity = 1 - SpecularStrength(data.specularColor.rgb);

    UnityIndirect ind;
    UNITY_INITIALIZE_OUTPUT(UnityIndirect, ind);
    ind.diffuse = 0;
    ind.specular = 0;

    half4 res = UNITY_BRDF_PBS (data.diffuseColor, data.specularColor, oneMinusReflectivity, data.smoothness, data.normalWorld, -eyeVec, light, ind);

    return res;
}

#ifdef UNITY_HDR_ON
half4
#else
fixed4
#endif
frag (unity_v2f_deferred i) : SV_Target
{
    half4 c = CalculateLight(i);
    #ifdef UNITY_HDR_ON
    return c;
    #else
    return exp2(-c);
    #endif
}

ENDCG
}


// Pass 2: Final decode pass.
// Used only with HDR off, to decode the logarithmic buffer into the main RT
Pass {
    ZTest Always Cull Off ZWrite Off
    Stencil {
        ref [_StencilNonBackground]
        readmask [_StencilNonBackground]
        // Normally just comp would be sufficient, but there's a bug and only front face stencil state is set (case 583207)
        compback equal
        compfront equal
    }

CGPROGRAM
#pragma target 3.0
#pragma vertex vert
#pragma fragment frag
#pragma exclude_renderers nomrt

#include "UnityCG.cginc"

sampler2D _LightBuffer;
struct v2f {
    float4 vertex : SV_POSITION;
    float2 texcoord : TEXCOORD0;
};

v2f vert (float4 vertex : POSITION, float2 texcoord : TEXCOORD0)
{
    v2f o;
    o.vertex = UnityObjectToClipPos(vertex);
    o.texcoord = texcoord.xy;
#ifdef UNITY_SINGLE_PASS_STEREO
    o.texcoord = TransformStereoScreenSpaceTex(o.texcoord, 1.0f);
#endif
    return o;
}

fixed4 frag (v2f i) : SV_Target
{
    return -log2(tex2D(_LightBuffer, i.texcoord));
}
ENDCG
}

}
Fallback Off
}
