// Unity built-in shader source. Copyright (c) 2016 Unity Technologies. MIT license (see license.txt)
// Graphics Overhaul: Internal-DeferredReflections from Unity 2022.3.62f2. Where _GOLinOn is 0 it renders as Unity's own.
// Where it's set (step 1g's option (B), between the compose and the encode on a camera the linear lighting runs on), the
// reflections are the same as Unity's, but in the linear path's units: RT3 there holds linear, pre-exposed light x, a white
// card under irradiance E showing (1 - exp(-x))^(1/2.2) with x = E/pi x exposure (Linear.shader), and a mirror reflecting
// radiance L shows what a white card under a whole sky of that radiance shows. Pass 0, per probe (a box) and for the default
// reflection (a full-screen quad, _LightAsQuad 1), into _CameraReflectionsTexture:
//   x = 1 / (r^2 + 1) x lerp(F0, F90, (1 - n.v)^5) x occlusion x env
// Unity's BRDF1 environment term in linear space (surface reduction, FresnelLerp with Unity's F90 = smoothness + max F0, so
// rough dielectrics get no grazing sheen), F0 from RT1 decoded from sRGB, the occlusion RT0.a (the material's x the AO's,
// AoCompose pass 1), the mip from the perceptual roughness as Unity's (r x (1.7 - 0.7 r) x 6), box projection and the
// probes' falloff as Unity's. env, in x:
//   - the default reflection: the sky capture's linear cube (SkyCapture.cs: the sky as drawn, its screen curve undone, in
//     the sky lookup's radiance units, nothing below the horizon) x _GOReflSky.x (radiance to x: the light model's sky up
//     card in x over the capture's own up card's irradiance, x pi; the reflection's strength and the indoor share in),
//     the ambient's saturation, and below the horizon the ground's radiance in x (the ambient's bounce): the cube's alpha
//     holds 2 + the share of the filtered footprint above the horizon, through the mips. Without a fresh capture, the
//     game's own default reflection, read as a game cube (below).
//   - a game probe (the temple's, the lab's): the game's frame as it showed it (gamma, its own lighting), so the linear light
//     whose encode shows that colour (the emission's rule in Linear.shader: the look kept; above white the chroma's inverse
//     x the multiplier), x _GOReflMode.y.
// The default reflection (the quad, the sky's) is then occluded per pixel by the linear compose's texture (_GOISpecTex, a
// plain read: the height field's read itself here breaks the 2022.3 compiler): env x its alpha (the share of the point open
// to the sky) + its rgb (the room's own light along R from the interior probes, where the roof hides the sky). The game's
// probes (boxes) are left as they are: they hold the room as the game lit it.
// Pass 1 adds the buffer to RT3 as Unity's HDR path does. _GOReflMode.x 0 (the self-test's old behaviour): nothing added.
// Debug (_GOReflMode.z): 1 env itself (the reflected source); 2 smoothness, n.v and 1 + occlusion; 3 _LightAsQuad, the sky
// cube's flag and 1 (which path ran); 2 and 3 write 0 on the background.

Shader "Hidden/GraphicsOverhaul/DeferredReflections" {
Properties {
    _SrcBlend ("", Float) = 1
    _DstBlend ("", Float) = 1
}
SubShader {

// Calculates reflection contribution from a single probe (rendered as cubes) or default reflection (rendered as full screen quad)
Pass {
    ZWrite Off
    ZTest LEqual
    Blend [_SrcBlend] [_DstBlend]
CGPROGRAM
#pragma target 3.0
#pragma vertex vert_deferred
#pragma fragment frag

#include "UnityCG.cginc"
#include "UnityDeferredLibrary.cginc"
#include "UnityStandardUtils.cginc"
#include "UnityGBuffer.cginc"
#include "UnityStandardBRDF.cginc"
#include "UnityPBSLighting.cginc"

sampler2D _CameraGBufferTexture0;
sampler2D _CameraGBufferTexture1;
sampler2D _CameraGBufferTexture2;
float _GOLinOn;
float4 _GOReflSky;      // x the sky cube's radiance to x, y the ambient's saturation, z 1: the sky cube is bound and fresh,
                         // w (1 or more) what undoes the game cube's indoor cut where the occlusion is per pixel
float4 _GOReflGround;   // rgb the ground's radiance in x (the ambient's bounce), seen below the horizon
float4 _GOReflMode;     // x 1: the linear reflections on, y a game cube's scale, z debug (the header)
samplerCUBE _GOReflCube; // the sky capture's linear cube: rgb the lookup's radiance above the horizon (0 below), a 2 + the share above
sampler2D _GOISpecTex;   // the compose's per pixel values: rgb the room's light along R (x), a the sky's share
float _GOISpecOn;        // 1 when it's written this frame

half3 distanceFromAABB(half3 p, half3 aabbMin, half3 aabbMax)
{
    return max(max(p - aabbMax, aabbMin - p), half3(0.0, 0.0, 0.0));
}

float3 GOFromSrgb(float3 c) { c = saturate(c); return c <= 0.04045 ? c / 12.92 : pow((c + 0.055) / 1.055, 2.4); }
float GOMax3(float3 c) { return max(c.r, max(c.g, c.b)); }

// A game cube in x: the colour it holds (decoded as Unity does, its intensity in) is read as what the screen showed.
float3 GOGameCube(half4 s, half4 hdr)
{
    float3 c = max(0, DecodeHDR(s, hdr));
    float m = GOMax3(c);
    float3 x = -log(1 - pow(min(c / max(1, m), 0.98), 2.2));
    return x * max(1, m) * _GOReflMode.y;
}

// The reflections in the linear path's units (the header).
float4 GOLinearFrag (unity_v2f_deferred i)
{
    if (_GOReflMode.x < 0.5) return 0;
    i.ray = i.ray * (_ProjectionParams.z / i.ray.z);
    float2 uv = i.uv.xy / i.uv.w;
    float depth = Linear01Depth(SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv));
    float3 worldPos = mul(unity_CameraToWorld, float4(i.ray * depth, 1)).xyz;
    float4 g0 = tex2D(_CameraGBufferTexture0, uv);
    float4 g1 = tex2D(_CameraGBufferTexture1, uv);
    float3 n = normalize(tex2D(_CameraGBufferTexture2, uv).xyz * 2 - 1);
    float3 eyeVec = normalize(worldPos - _WorldSpaceCameraPos);
    float nv = abs(dot(n, -eyeVec));
    float s = g1.a, pr = 1 - s;
    float mip = pr * (1.7 - 0.7 * pr) * UNITY_SPECCUBE_LOD_STEPS;
    float3 R = reflect(eyeVec, n);

    // Unity's probe set-up: the box widened by the blend distance (projection only where the probe has it: w > 0).
    float blendDistance = unity_SpecCube1_ProbePosition.w;
    float3 Rp = R;
    #ifdef UNITY_SPECCUBE_BOX_PROJECTION
    Rp = BoxProjectedCubemapDirection(R, worldPos, unity_SpecCube0_ProbePosition,
                                      unity_SpecCube0_BoxMin - float4(blendDistance, blendDistance, blendDistance, 0),
                                      unity_SpecCube0_BoxMax + float4(blendDistance, blendDistance, blendDistance, 0));
    #endif
    float3 env;
    [branch] if (_LightAsQuad > 0.5 && _GOReflSky.z > 0.5)
    {
        float4 c = texCUBElod(_GOReflCube, float4(Rp, mip));
        env = c.rgb * _GOReflSky.x;
        float l = dot(env, float3(0.2126, 0.7152, 0.0722));
        env = max(0, lerp(l.xxx, env, _GOReflSky.y)) + _GOReflGround.rgb * (1 - saturate(c.a - 2));
    }
    else env = GOGameCube(UNITY_SAMPLE_TEXCUBE_LOD(unity_SpecCube0, Rp, mip), unity_SpecCube0_HDR);
    if (_LightAsQuad > 0.5 && _GOISpecOn > 0.5)
    {
        float4 so = tex2D(_GOISpecTex, uv);
        if (_GOReflSky.z < 0.5) env *= max(_GOReflSky.w, 1);   // the game cube came cut for indoors: the open share replaces that
        env = env * saturate(so.a) + max(0, so.rgb);
    }

    float roughness = pr * pr;
    float3 f0 = GOFromSrgb(g1.rgb);
    float f90 = saturate(s + GOMax3(f0));
    float t = 1 - nv, t5 = t * t * t * t * t;
    float3 rgb = (1 / (roughness * roughness + 1)) * lerp(f0, f90.xxx, t5) * g0.a * env;
    if (_GOReflMode.z > 2.5) rgb = depth < 0.9999 ? float3(_LightAsQuad, _GOReflSky.z, 1) : 0;
    else if (_GOReflMode.z > 1.5) rgb = depth < 0.9999 ? float3(s, nv, 1 + g0.a) : 0;
    else if (_GOReflMode.z > 0.5) rgb = env;

    half3 distance = distanceFromAABB(worldPos, unity_SpecCube0_BoxMin.xyz, unity_SpecCube0_BoxMax.xyz);
    half falloff = saturate(1.0 - length(distance)/blendDistance);
    return float4(min(rgb, 60000), falloff);
}

half4 frag (unity_v2f_deferred i) : SV_Target
{
    if (_GOLinOn > 0.5) return GOLinearFrag(i);
    // Stripped from UnityDeferredCalculateLightParams, refactor into function ?
    i.ray = i.ray * (_ProjectionParams.z / i.ray.z);
    float2 uv = i.uv.xy / i.uv.w;

    // read depth and reconstruct world position
    float depth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv);
    depth = Linear01Depth (depth);
    float4 viewPos = float4(i.ray * depth,1);
    float3 worldPos = mul (unity_CameraToWorld, viewPos).xyz;

    half4 gbuffer0 = tex2D (_CameraGBufferTexture0, uv);
    half4 gbuffer1 = tex2D (_CameraGBufferTexture1, uv);
    half4 gbuffer2 = tex2D (_CameraGBufferTexture2, uv);
    UnityStandardData data = UnityStandardDataFromGbuffer(gbuffer0, gbuffer1, gbuffer2);

    float3 eyeVec = normalize(worldPos - _WorldSpaceCameraPos);
    half oneMinusReflectivity = 1 - SpecularStrength(data.specularColor);

    half3 worldNormalRefl = reflect(eyeVec, data.normalWorld);

    // Unused member don't need to be initialized
    UnityGIInput d;
    d.worldPos = worldPos;
    d.worldViewDir = -eyeVec;
    d.probeHDR[0] = unity_SpecCube0_HDR;
    d.boxMin[0].w = 1; // 1 in .w allow to disable blending in UnityGI_IndirectSpecular call since it doesn't work in Deferred

    float blendDistance = unity_SpecCube1_ProbePosition.w; // will be set to blend distance for this probe
    #ifdef UNITY_SPECCUBE_BOX_PROJECTION
    d.probePosition[0]  = unity_SpecCube0_ProbePosition;
    d.boxMin[0].xyz     = unity_SpecCube0_BoxMin - float4(blendDistance,blendDistance,blendDistance,0);
    d.boxMax[0].xyz     = unity_SpecCube0_BoxMax + float4(blendDistance,blendDistance,blendDistance,0);
    #endif

    Unity_GlossyEnvironmentData g = UnityGlossyEnvironmentSetup(data.smoothness, d.worldViewDir, data.normalWorld, data.specularColor);

    half3 env0 = UnityGI_IndirectSpecular(d, data.occlusion, g);

    UnityLight light;
    light.color = half3(0, 0, 0);
    light.dir = half3(0, 1, 0);

    UnityIndirect ind;
    ind.diffuse = 0;
    ind.specular = env0;

    half3 rgb = UNITY_BRDF_PBS (0, data.specularColor, oneMinusReflectivity, data.smoothness, data.normalWorld, -eyeVec, light, ind).rgb;

    // Calculate falloff value, so reflections on the edges of the probe would gradually blend to previous reflection.
    // Also this ensures that pixels not located in the reflection probe AABB won't
    // accidentally pick up reflections from this probe.
    half3 distance = distanceFromAABB(worldPos, unity_SpecCube0_BoxMin.xyz, unity_SpecCube0_BoxMax.xyz);
    half falloff = saturate(1.0 - length(distance)/blendDistance);

    return half4(rgb, falloff);
}

ENDCG
}

// Adds reflection buffer to the lighting buffer
Pass
{
    ZWrite Off
    ZTest Always
    Blend [_SrcBlend] [_DstBlend]

    CGPROGRAM
        #pragma target 3.0
        #pragma vertex vert
        #pragma fragment frag
        #pragma multi_compile ___ UNITY_HDR_ON

        #include "UnityCG.cginc"

        sampler2D _CameraReflectionsTexture;
        float _GOLinOn;
        float4 _GOReflMode;

        struct v2f {
            float2 uv : TEXCOORD0;
            float4 pos : SV_POSITION;
        };

        v2f vert (float4 vertex : POSITION)
        {
            v2f o;
            o.pos = UnityObjectToClipPos(vertex);
            o.uv = ComputeScreenPos (o.pos).xy;
            return o;
        }

        half4 frag (v2f i) : SV_Target
        {
            half4 c = tex2D (_CameraReflectionsTexture, i.uv);
            if (_GOLinOn > 0.5 && _GOReflMode.x < 0.5) c = 0;
            #ifdef UNITY_HDR_ON
            return float4(c.rgb, 0.0f);
            #else
            return float4(exp2(-c.rgb), 0.0f);
            #endif

        }
    ENDCG
}

}
Fallback Off
}
