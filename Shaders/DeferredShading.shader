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
// The other lights' falloff (_GOLinLights.x, step 3a): 0 Unity's own curve taken as linear light (1 / (1 + 25 d^2 / r^2),
// an inverse square with a core, and Unity's fade at the range); 1 the game's pool, pow(colour x falloff x cookie, 2.2),
// what the gamma frame shows; 2 the inverse square with a smooth window, (1 - (d/r)^4)^2 / (1 + 25 d^2 / r^2). The shadow
// and n.l stay outside the pow in every form (a gamma shadow or n.l raised to 2.2 would be the gamma look, not light).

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
float4 _GOLinLights;          // x the other lights' falloff (0, 1, 2 above), y 1: the self-test's probe (every other light
                              // writes its terms, r falloff x cookie x shadow, g falloff, b cookie x shadow; the sun and moon 0),
                              // w the unshadowed point lights' scale (the game's indoor and decor lights: Lighting.PointScaleNow;
                              // the ones LampShadows shadows blend to x's physical scale by their shadow's strength)
// The point lights' guard (LampShadows.cs; the owner: "i don't like lights popping in as i drive around the town"): every
// point light at its physical scale, shadowed or not, so joining the shadowed set adds only the shadow. An unshadowed light
// can't be stopped by walls, so the guard stands in: from the precipitation's top-down height map, a light under a roof lights
// only pixels under the same roof (its top within a metre or so). w 0: no map here; then the game's scale as before.
sampler2D _GOLampHeight;
float4 _GOLampMap;            // xy the map's low corner (x, z), z its size, w 1 when there is one
float _GOLampMapTexel;
float GOLampTop(float2 xz)
{
    float2 uv = (xz - _GOLampMap.xy) / _GOLampMap.z;
    if (any(uv <= 0) || any(uv >= 1)) return -1e4;
    float res = _GOLampMap.z / max(1e-3, _GOLampMapTexel);
    float2 t = uv * res - 0.5, i0 = floor(t), f = t - i0;
    float2 c = (i0 + 0.5) / res; float d = 1 / res;
    float h00 = max(tex2Dlod(_GOLampHeight, float4(c, 0, 0)).r - 20000, -1000);
    float h10 = max(tex2Dlod(_GOLampHeight, float4(c + float2(d, 0), 0, 0)).r - 20000, -1000);
    float h01 = max(tex2Dlod(_GOLampHeight, float4(c + float2(0, d), 0, 0)).r - 20000, -1000);
    float h11 = max(tex2Dlod(_GOLampHeight, float4(c + float2(d, d), 0, 0)).r - 20000, -1000);
    return lerp(lerp(h00, h10, f.x), lerp(h01, h11, f.x), f.y);
}
// -1: no answer (no map, or the light past it); else 0 to 1, how much of the light's physical scale reaches this pixel.
float GOLampGuard(float3 wpos)
{
    if (_GOLampMap.w < 0.5) return -1;
    float tl = GOLampTop(_LightPos.xz);
    if (tl < -900) return -1;
    float under = saturate((tl - _LightPos.y - 0.2) / 0.3);          // the light is under a roof
    if (under <= 0) return 1;
    float tp = GOLampTop(wpos.xz);
    float covered = tp < -900 ? 0 : saturate((tp - wpos.y - 0.05) / 0.25);   // the pixel too
    float same = tp < -900 ? 0 : 1 - saturate((abs(tp - tl) - 1.0) / 1.0);  // under the same roof
    return lerp(1, covered * same, under);
}
float4 _GOLightReach;         // x a spot's range stretch, y a point's (LightReach.cs: the range is k times the game's while the
                              // camera renders; the falloff stays the inverse square of the game's range, 1 / (1 + 25 d^2 / r^2),
                              // under a smooth window at the stretched edge, so the light fades out instead of stopping)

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

// UnityDeferredCalculateLightParams (UnityDeferredLibrary.cginc, 2022.3.62f2) with its attenuation kept in parts: the
// falloff (Unity's _LightTextureB0 curve), the cookie (a spot's cone, a point's cube) and the shadow; d2r2 is d^2 / range^2.
void GOLightParams (unity_v2f_deferred i, out float3 outWorldPos, out float2 outUV, out half3 outLightDir,
                    out float outFalloff, out float outCookie, out float outShadow, out float outD2R2)
{
    i.ray = i.ray * (_ProjectionParams.z / i.ray.z);
    float2 uv = i.uv.xy / i.uv.w;
    float depth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv);
    depth = Linear01Depth (depth);
    float4 vpos = float4(i.ray * depth,1);
    float3 wpos = mul (unity_CameraToWorld, vpos).xyz;
    float fadeDist = UnityComputeShadowFadeDistance(wpos, vpos.z);
    float falloff = 1, cookie = 1, shadow = 1, d2r2 = 0;
    #if defined (SPOT)
        float3 tolight = _LightPos.xyz - wpos;
        half3 lightDir = normalize (tolight);
        float4 uvCookie = mul (unity_WorldToLight, float4(wpos,1));
        cookie = tex2Dbias (_LightTexture0, float4(uvCookie.xy / uvCookie.w, 0, -8)).w;
        cookie *= uvCookie.w < 0;
        d2r2 = dot(tolight, tolight) * _LightPos.w;
        falloff = tex2D (_LightTextureB0, d2r2.rr).r;
        shadow = UnityDeferredComputeShadow (wpos, fadeDist, uv);
    #elif defined (DIRECTIONAL) || defined (DIRECTIONAL_COOKIE)
        half3 lightDir = -_LightDir.xyz;
        shadow = UnityDeferredComputeShadow (wpos, fadeDist, uv);
        #if defined (DIRECTIONAL_COOKIE)
        cookie = tex2Dbias (_LightTexture0, float4(mul(unity_WorldToLight, half4(wpos,1)).xy, 0, -8)).w;
        #endif
    #elif defined (POINT) || defined (POINT_COOKIE)
        float3 tolight = wpos - _LightPos.xyz;
        half3 lightDir = -normalize (tolight);
        d2r2 = dot(tolight, tolight) * _LightPos.w;
        falloff = tex2D (_LightTextureB0, d2r2.rr).r;
        shadow = UnityDeferredComputeShadow (tolight, fadeDist, uv);
        #if defined (POINT_COOKIE)
        cookie = texCUBEbias(_LightTexture0, float4(mul(unity_WorldToLight, half4(wpos,1)).xyz, -8)).w;
        #endif
    #else
        half3 lightDir = 0;
        falloff = 0;
    #endif
    outWorldPos = wpos;
    outUV = uv;
    outLightDir = lightDir;
    outFalloff = falloff;
    outCookie = cookie;
    outShadow = shadow;
    outD2R2 = d2r2;
}

float4 CalculateLinear (unity_v2f_deferred i)
{
    float3 wpos;
    float2 uv;
    float falloff, cookie, shadow, d2r2;
    half3 l;
    GOLightParams (i, wpos, uv, l, falloff, cookie, shadow, d2r2);

    float3 lc;
    bool probe = _GOLinLights.y > 0.5;
#if defined (DIRECTIONAL) || defined (DIRECTIONAL_COOKIE)
    bool sun = dot(_LightDir.xyz, _GOSunFwd.xyz) > 0.999, moon = !sun && dot(_LightDir.xyz, _GOMoonFwd.xyz) > 0.999;
    if (probe) return float4(sun || moon ? 0 : float3(cookie * shadow, 1, cookie * shadow), 0);
    if (sun) lc = _GOSunLin.rgb;
    else if (moon) lc = _GOMoonLin.rgb;
    else lc = pow(max(_LightColor.rgb, 0), 2.2) * _GOLinParams.x;
    if (_GOLightGate > 0.5 && dot(_LightDir.xyz, _GOShadowLightFwd.xyz) > 0.999)
        lc *= 1.0 + _GOShadowLightFwd.w * (CloudShadowRatio(wpos) - 1.0);
    lc *= cookie * shadow;
#else
    float mode = _GOLinLights.x;
    #if defined (SPOT)
    float reach = max(1, _GOLightReach.x);
    #else
    float reach = max(1, _GOLightReach.y);
    #endif
    if (reach > 1.001 && mode < 0.5)
    {
        // the owner: "headlights seem to have a distance cutoff beyond which the light is cut off. It should respect the
        // inverse square law, not cut off suddenly"
        float win = saturate(1 - d2r2 * d2r2);
        falloff = win * win / (1 + 25 * d2r2 * reach * reach);
    }
    if (probe) return float4(falloff * cookie * shadow, falloff, cookie * shadow, 0);
    if (mode > 1.5)
    {
        float win = saturate(1 - d2r2 * d2r2);
        lc = pow(max(_LightColor.rgb, 0), 2.2) * (win * win / (1 + 25 * d2r2)) * cookie;
    }
    else if (mode > 0.5) lc = pow(max(_LightColor.rgb * falloff * cookie, 0), 2.2);
    else lc = pow(max(_LightColor.rgb, 0), 2.2) * falloff * cookie;
    #if (defined (POINT) || defined (POINT_COOKIE)) && defined (SHADOWS_CUBE)
    // A point light the mod shadows (LampShadows.cs): its physical scale, blended in with its shadow's strength as it joins
    // the set (_LightShadowData.x is 1 - the strength), so it's never bright without its shadow.
    float guard = GOLampGuard(wpos);
    float unshadowed = guard < 0 ? _GOLinLights.w : _GOLinParams.x * guard;
    lc *= lerp(unshadowed, _GOLinParams.x, saturate(1 - _LightShadowData.x)) * shadow;
    #elif defined (POINT) || defined (POINT_COOKIE)
    float guard = GOLampGuard(wpos);
    lc *= (guard < 0 ? _GOLinLights.w : _GOLinParams.x * guard) * shadow;
    #else
    lc *= _GOLinParams.x * shadow;
    #endif
#endif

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
