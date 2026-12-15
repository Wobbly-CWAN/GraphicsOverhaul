// Unity built-in shader source. Copyright (c) 2016 Unity Technologies. MIT license (see license.txt)
// Graphics Overhaul: Internal-DeferredShading from Unity 2022.3.62f2, plus the clouds' shadows on the mod's sun or moon
// (the lighting plan's step 1e; CloudShadows.cs puts it in the DeferredShading slot). Only on a directional light whose
// direction is the active light's, and only where the mod's lighting has opened a camera (_GOLightGate); everything else
// renders as Unity's own. The light's intensity carries the map's area average (avg'), for forward objects such as the
// water; here each deferred pixel gets T(x) / avg' on top, so the product is the map's own transmittance T(x).
// Step 1g's option (B) (Linear.shader has the frame): where _GOLinOn is set (the camera's own command buffers set it at
// BeforeReflections and clear it at AfterLighting), every light runs a linear BRDF on the linear albedo and F0, adding
// linear, pre-exposed light: the sun and moon take the mod's colours (_GOSunLin, _GOMoonLin, picked by direction), every
// other light pow(its gamma colour x intensity, 2.2) x a lamp scale (what it meant on screen, as linear light). Lambert
// diffuse with the energy split (1 - F0), GGX specular as Unity's BRDF1 in linear space (no gamma shortcuts).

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

float _GOLinOn;               // 1 between the compose and the encode on a camera the linear lighting runs on
float4 _GOSunLin, _GOMoonLin; // rgb: the sun's and moon's linear, pre-exposed colour (a white card at normal incidence), the clouds' average in
float4 _GOSunFwd, _GOMoonFwd; // xyz: their lights' forward directions
float4 _GOLinParams;          // x lamp scale, y debug flags (1: no specular), z the albedo's white limit (linear)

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

float3 FromSrgb(float3 c) { c = saturate(c); return c <= 0.04045 ? c / 12.92 : pow((c + 0.055) / 1.055, 2.4); }
float Max3(float3 c) { return max(c.r, max(c.g, c.b)); }

float4 CalculateLinear (unity_v2f_deferred i)
{
    float3 wpos;
    float2 uv;
    float atten, fadeDist;
    half3 l;
    UnityDeferredCalculateLightParams (i, wpos, uv, l, atten, fadeDist);

    float3 lc;
#if defined (DIRECTIONAL) || defined (DIRECTIONAL_COOKIE)
    if (dot(_LightDir.xyz, _GOSunFwd.xyz) > 0.999) lc = _GOSunLin.rgb;
    else if (dot(_LightDir.xyz, _GOMoonFwd.xyz) > 0.999) lc = _GOMoonLin.rgb;
    else lc = pow(max(_LightColor.rgb, 0), 2.2) * _GOLinParams.x;
    if (_GOLightGate > 0.5 && dot(_LightDir.xyz, _GOShadowLightFwd.xyz) > 0.999)
        lc *= 1.0 + _GOShadowLightFwd.w * (CloudShadowRatio(wpos) - 1.0);
#else
    lc = pow(max(_LightColor.rgb, 0), 2.2) * _GOLinParams.x;
#endif
    lc *= atten;

    float4 g0 = tex2D (_CameraGBufferTexture0, uv);
    float4 g1 = tex2D (_CameraGBufferTexture1, uv);
    float4 g2 = tex2D (_CameraGBufferTexture2, uv);
    float omrG = 1 - Max3(g1.rgb);
    float3 albedo = omrG > 0.02 ? g0.rgb / omrG : 0;
    albedo = min(pow(saturate(albedo), 2.2), _GOLinParams.z);
    float3 f0 = FromSrgb(g1.rgb);
    float3 n = normalize(g2.xyz * 2 - 1);
    float3 v = -normalize(wpos - _WorldSpaceCameraPos);

    float nl = saturate(dot(n, l));
    float3 c = albedo * (1 - Max3(f0)) * lc * nl;
    if (_GOLinParams.y < 0.5 && Max3(f0) > 0)
    {
        float3 h = Unity_SafeNormalize(l + v);
        float nv = abs(dot(n, v));
        float nh = saturate(dot(n, h));
        float lh = saturate(dot(l, h));
        float perceptual = 1 - g1.a;
        float roughness = max(perceptual * perceptual, 0.002);
        float spec = SmithJointGGXVisibilityTerm(nl, nv, roughness) * GGXTerm(nh, roughness) * UNITY_PI * nl;
        spec = min(max(0, spec), 2000);   // the half range: at the roughness floor GGX reaches about 8e4
        c += spec * lc * FresnelTerm(f0, lh);
    }
    return float4(min(c, 60000), 0);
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
    #ifdef UNITY_HDR_ON
    if (_GOLinOn > 0.5) return CalculateLinear(i);
    #endif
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
