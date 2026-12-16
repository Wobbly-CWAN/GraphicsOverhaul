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
#include "Occlusion.cginc"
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
// point light at its physical scale, shadowed or not, so joining the shadowed set adds only the shadow. An unshadowed light is
// stopped by its static cube (GOCubeStatic); one without a cube yet (just come into range, moving, or with a cookie of its
// own) has the guard: from the precipitation's top-down height map, a light under a roof lights only pixels under the same
// roof (its top within a metre or so). w 0: no map here; then the game's scale as before.
float4 _GOLampMap;            // w 1 when the guard runs for this camera (the field is Occlusion.cginc's)
float GOLampTop(float2 xz) { return GO_MeshTop(xz); }   // the meshes' top alone: a tunnel's terrain isn't a lamp's roof
// -1: no answer (no map, or the light past it); else 0 to 1, how much of the light's physical scale reaches this pixel.
float GOLampGuard(float3 wpos)
{
    if (_GOLampMap.w < 0.5 || !GO_HasMap()) return -1;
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
                              // under a smooth window at the stretched edge, so the light fades out instead of stopping);
                              // z the render distance's square round the camera (half-width, m; 0: no edge fade), w where its
                              // fade starts
// The edge fade (LightReach.cs; the owner: "i don't like lights popping in as i drive around the town"): the game switches its
// lights on by 50 m chunks inside that square, and at the lamps' physical brightness its edge pops. Every point and spot light
// fades by its own distance across the square's outer share, to nothing at the edge: here, so a light the game has just
// switched on is faded from its first frame.
float GOLightEdge()
{
    if (_GOLightReach.z <= 0) return 1;
    float2 dc = abs(_LightPos.xz - _WorldSpaceCameraPos.xz);
    return smoothstep(_GOLightReach.z, _GOLightReach.w, max(dc.x, dc.y));
}
float4 _GOLampShadow;         // LampShadows.cs: x 1 the mod reads its shadowed point lights' cubes itself (GOCubeShadowExact), y the
                              // constant bias (m), z the receiver's offset along its normal (cube texels)
float4 _GOLampSoft;           // LampShadows.cs: x the emitter's radius (m), y the filter's least width (cube texels), z taps (0: hard
                              // edges, GOCubeShadowExact); w the self-test reference's base near plane: it adds the mod's cube size
                              // x 1e-5 m to each light's, so its finer cube filters over the mod's texel
float4 _GOLampRef;            // the self-test's (lamp-leak): x 1 the exact cube test for shadowed point lights, 3 the soft read with
                              // the mod's emitter and taps at _GOLampSoft.w's least width, 2 Unity's own read, 0 the mod's choice;
                              // y its constant bias (m), z its normal offset (texels); w the probe for shadowed point lights (others
                              // write 0): 1 Unity's projection terms, 2 its bias terms, 3 the cube's size and the fade (LampLeak.cs)

#if (defined (POINT) || defined (POINT_COOKIE)) && defined (SHADOWS_CUBE) && defined (SHADOWS_CUBE_IN_DEPTH_TEX)
// A shadowed point light's cube read exactly (lamp-leak's reference): the receiver moved off its surface by a share of a
// texel along its normal, then a constant bias, and nothing else. Unity's own read (UnitySampleShadowmap) also scales the
// distance by _LightProjectionParams.w and fades the shadow out at the shadow distance.
float GOCubeShadowExact(float3 vec, float3 n, float bias, float texels)
{
    float cw, ch;
    _ShadowMapTexture.GetDimensions(cw, ch);
    float3 a = abs(vec);
    float texel = 2.0 * max(a.x, max(a.y, a.z)) / max(1.0, cw);
    float3 v = vec + n * (texels * texel);
    a = abs(v);
    float axis = max(1e-5, max(a.x, max(a.y, a.z)) - bias);
    float d = -_LightProjectionParams.x + _LightProjectionParams.y / axis;
    #if defined (UNITY_REVERSED_Z)
    d = 1.0 - d;
    #endif
    return UNITY_SAMPLE_TEXCUBE_SHADOW(_ShadowMapTexture, float4(v, d));
}

SamplerState go_point_clamp_sampler;
// A fixed Poisson disc (no per-pixel rotation: the game has no TAA, so a rotated pattern would crawl and shimmer).
static const float2 GOPoisson[16] = {
    float2(-0.613, 0.617), float2(0.170, -0.040), float2(-0.299, 0.791), float2(0.645, 0.493),
    float2(-0.651, 0.717), float2(0.421, 0.027), float2(-0.817, -0.271), float2(-0.705, -0.668),
    float2(0.977, -0.108), float2(0.063, -0.729), float2(0.343, -0.900), float2(-0.420, -0.240),
    float2(-0.188, 0.278), float2(0.526, -0.560), float2(0.170, 0.860), float2(0.920, 0.380) };
// The cube's comparison depth for a direction, as Unity's caster wrote it: (axis - bias) through the light's projection.
float GOCubeDepth(float3 v, float bias)
{
    float3 a = abs(v);
    float axis = max(1e-5, max(a.x, max(a.y, a.z)) - bias);
    float d = -_LightProjectionParams.x + _LightProjectionParams.y / axis;
    #if defined (UNITY_REVERSED_Z)
    d = 1.0 - d;
    #endif
    return d;
}
// The distance along its cube axis of what the cube recorded in a direction.
float GOCubeOccluder(float3 v)
{
    float stored = _ShadowMapTexture.SampleLevel(go_point_clamp_sampler, v, 0).r;
    #if defined (UNITY_REVERSED_Z)
    stored = 1.0 - stored;
    #endif
    return _LightProjectionParams.y / min(-1e-6, stored + _LightProjectionParams.x);
}
// A shadowed point light's cube read with soft edges sized by its emitter (the owner: "at specific angles, shadows have a lot of
// stairstepping ... interior light shadows that go outside"): the receiver off its surface as in GOCubeShadowExact; a search
// of what the cube recorded round the receiver's direction for blockers between it and the light; the penumbra those blockers
// cast from an emitter of radius `emitter` (m), (d - blocker) / blocker x emitter, so a window frame's shadow is crisp at the
// sill and soft metres out; and a filter over that width, never under `minTexels` cube texels, where a texel's steps would
// show at grazing angles. `taps` (up to 16) of the fixed disc for the search and as many for the filter; no blocker found in
// the search: lit, without the filter.
// The receiver's plane met along a direction from the light: a tap of the filter compares what the cube recorded there with
// the receiver's own surface in that direction, not its centre's depth, so a wide filter on a surface the light grazes doesn't
// shadow the surface itself.
float3 GOOnPlane(float3 u, float3 v, float3 n)
{
    float dn = dot(n, u);
    float t = abs(dn) > 1e-4 ? dot(n, v) / dn : 0;
    float lv = length(v), lu = length(u);
    return t > 0 ? u * clamp(t, 0.5 * lv / lu, 2.0 * lv / lu) : u * (lv / lu);
}
// floorRes over 0: the filter's least width in texels of a cube that size (the self-test's reference, whose own cube is finer),
// else of the cube read.
float GOCubeShadowSoft(float3 vec, float3 n, float bias, float texels, float emitter, float minTexels, float taps, float floorRes)
{
    float cw, ch;
    _ShadowMapTexture.GetDimensions(cw, ch);
    float3 a = abs(vec);
    float axis0 = max(a.x, max(a.y, a.z));
    float texel = 2.0 * axis0 / max(1.0, cw);
    float floorTexel = floorRes > 63.5 && floorRes < 4096.5 ? 2.0 * axis0 / max(64.0, floorRes) : texel;
    float3 v = vec + n * (texels * texel);
    float len = length(v);
    float3 dir = v / max(1e-5, len);
    float3 up = abs(dir.y) < 0.99 ? float3(0, 1, 0) : float3(1, 0, 0);
    float3 t1 = normalize(cross(up, dir)), t2 = cross(dir, t1);
    // The search: within the emitter's reach of the receiver (blockers nearer the light than half a metre are the fixture's).
    float searchR = max(2.0 * floorTexel, emitter * (len / 0.5 - 1.0));
    float sumB = 0, nB = 0;
    int nt = (int)clamp(taps, 1, 16);
    {
        a = abs(v);
        float axisS = max(a.x, max(a.y, a.z));
        float occ = GOCubeOccluder(v);
        if (occ < axisS - bias) { sumB += occ / axisS; nB += 1; }
    }
    [loop] for (int k = 0; k < nt; k++)
    {
        float3 sv = GOOnPlane(v + (t1 * GOPoisson[k].x + t2 * GOPoisson[k].y) * searchR, v, n);
        float3 sa = abs(sv);
        float axisS = max(sa.x, max(sa.y, sa.z));
        float occ = GOCubeOccluder(sv);
        if (occ < axisS - bias) { sumB += occ / axisS; nB += 1; }
    }
    if (nB < 0.5) return 1;
    float dB = max(0.05, len * (sumB / nB));
    // Every search tap blocked by something half a metre or more from the light: the filter's disc, no wider than the search's
    // there, is in the umbra (the filter's taps would all read shadow); half the reads saved on the walls a light stands behind.
    if (nB > nt + 0.5 && dB >= 0.5) return 0;
    float r = max(minTexels * floorTexel, emitter * (len - dB) / dB);
    float lit = 0;
    [loop] for (int j = 0; j < nt; j++)
    {
        float3 pv = GOOnPlane(v + (t1 * GOPoisson[j].x + t2 * GOPoisson[j].y) * r, v, n);
        lit += UNITY_SAMPLE_TEXCUBE_SHADOW(_ShadowMapTexture, float4(pv, GOCubeDepth(pv, bias)));
    }
    return lit / nt;
}
#endif

#if defined (POINT_COOKIE) || ((defined (POINT) || defined (POINT_COOKIE)) && defined (SHADOWS_CUBE) && defined (SHADOWS_CUBE_IN_DEPTH_TEX))
#define GO_SHADOW_NORMAL 1
// The receiver's normal for the cube reads: the surface's own, rebuilt from the depth buffer, not the G-buffer's, which carries
// the fresh snow's and the wetness's bumps. A bump tilts the read's offset and its plane into the ground and the read shadows
// the surface itself (lamp-leak: stipple on lit snow, in the reference most). Of each pair of neighbours, the one nearer in
// depth; where both lie off this surface (an edge one pixel wide, a thin frame) the rebuilt normal strays far from the
// G-buffer's and the G-buffer's is kept. rayF: the view ray scaled to the far plane (GOLightParams), lin01 the pixel's depth.
float3 GOShadowNormal(float3 rayF, float2 uv, float lin01, float3 wpos)
{
    float3 nG = normalize(tex2D(_CameraGBufferTexture2, uv).xyz * 2 - 1);
    float3 rx = ddx(rayF), ry = ddy(rayF);
    float2 ux = ddx(uv), uy = ddy(uv);
    float zR = Linear01Depth(tex2Dlod(_CameraDepthTexture, float4(uv + ux, 0, 0)).r);
    float zL = Linear01Depth(tex2Dlod(_CameraDepthTexture, float4(uv - ux, 0, 0)).r);
    float zU = Linear01Depth(tex2Dlod(_CameraDepthTexture, float4(uv + uy, 0, 0)).r);
    float zD = Linear01Depth(tex2Dlod(_CameraDepthTexture, float4(uv - uy, 0, 0)).r);
    float3 q = rayF * lin01;
    float3 dx = abs(zR - lin01) < abs(lin01 - zL) ? (rayF + rx) * zR - q : q - (rayF - rx) * zL;
    float3 dy = abs(zU - lin01) < abs(lin01 - zD) ? (rayF + ry) * zU - q : q - (rayF - ry) * zD;
    float3 nw = mul((float3x3)unity_CameraToWorld, cross(dx, dy));
    float ln = length(nw);
    nw = ln > 1e-12 ? nw / ln : nG;
    nw = dot(nw, _WorldSpaceCameraPos - wpos) < 0 ? -nw : nw;
    return dot(nw, nG) > 0.5 ? nw : nG;
}
#endif

// The static occlusion cubes (LampCubes.cs, LampCube.shader): a light the live shadows leave out carries, as its cookie, a
// cube of the distances from it to the opaque scene and the terrain, stored as -1 / (1 + d) (below zero: no game cookie is; 0:
// nothing there). x 1 they're read, y the bias (m), w the cubes' size.
float4 _GOLampCube;
#if defined (POINT_COOKIE)
static const float2 GOCorner[4] = { float2(0, 0), float2(1, 0), float2(0, 1), float2(1, 1) };
// How much of the light reaches the pixel past what its static cube recorded, read on the receiver's plane: the four texel
// centres round its direction, each lit where the receiver's plane meets that texel's own direction no farther than the
// nearest surface recorded there, weighted bilinearly. A flat receiver meets, at every texel, the depth the cube recorded of
// that same surface, so it doesn't shadow itself (acne) without moving the receiver off its surface (which moved a window's
// light on the ground by some three texels at a grazing angle: the bands), and a shadow's edge stays at its occluder's texels.
float GOCubeStatic(float3 vec, float3 n)
{
    float3 a = abs(vec);
    float res = max(16.0, _GOLampCube.w);
    // The face (D3D's layout): its axis, and the directions its s and t run along.
    float3 ax, su, tu;
    if (a.x >= a.y && a.x >= a.z) { float sg = vec.x >= 0 ? 1 : -1; ax = float3(sg, 0, 0); su = float3(0, 0, -sg); tu = float3(0, -1, 0); }
    else if (a.y >= a.z) { float sg = vec.y >= 0 ? 1 : -1; ax = float3(0, sg, 0); su = float3(1, 0, 0); tu = float3(0, 0, sg); }
    else { float sg = vec.z >= 0 ? 1 : -1; ax = float3(0, 0, sg); su = float3(sg, 0, 0); tu = float3(0, -1, 0); }
    float2 st = (float2(dot(su, vec), dot(tu, vec)) / max(1e-6, dot(ax, vec)) * 0.5 + 0.5) * res - 0.5;
    float2 base = floor(st), f = st - base;
    float len = length(vec), dv = dot(n, vec);
    float lit = 0;
    [unroll] for (int k = 0; k < 4; k++)
    {
        // A texel centre (kept on the face) and its direction; where the receiver's plane meets that (as GOOnPlane does).
        float2 c = (clamp(base + GOCorner[k], 0, res - 1) + 0.5) / res * 2 - 1;
        float3 u = normalize(ax + su * c.x + tu * c.y);
        float du = dot(n, u);
        float t = abs(du) > 1e-4 ? dv / du : 0;
        t = t > 0 ? clamp(t, 0.5 * len, 2.0 * len) : len;
        float r = texCUBElod(_LightTexture0, float4(u, 0)).r;
        float occ = r < 0 ? -1.0 / min(-1e-6, r) - 1.0 : 1e6;
        float2 w = lerp(1 - f, f, GOCorner[k]);
        lit += t - _GOLampCube.y <= occ ? w.x * w.y : 0;
    }
    return lit;
}
#endif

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
                    out float outFalloff, out float outCookie, out float outShadow, out float outD2R2, out float outStatic)
{
    i.ray = i.ray * (_ProjectionParams.z / i.ray.z);
    float2 uv = i.uv.xy / i.uv.w;
    float depth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv);
    depth = Linear01Depth (depth);
    float4 vpos = float4(i.ray * depth,1);
    float3 wpos = mul (unity_CameraToWorld, vpos).xyz;
    float fadeDist = UnityComputeShadowFadeDistance(wpos, vpos.z);
    float falloff = 1, cookie = 1, shadow = 1, d2r2 = 0, stat = -1;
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
        #if defined (GO_SHADOW_NORMAL)
        float3 sn = GOShadowNormal(i.ray, uv, depth, wpos);   // here, before any branch: it takes screen derivatives
        #endif
        #if defined (POINT_COOKIE)
        // The mod's static cube (below zero), or the game's own cookie.
        float ck = texCUBElod(_LightTexture0, float4(tolight, 0)).r;
        float gameCookie = texCUBEbias(_LightTexture0, float4(mul(unity_WorldToLight, half4(wpos,1)).xyz, -8)).w;
        [branch] if (ck < 0 && _GOLampCube.x > 0.5) stat = GOCubeStatic(tolight, sn);
        cookie = ck < 0 ? 1 : gameCookie;
        #endif
        #if defined (SHADOWS_CUBE) && defined (SHADOWS_CUBE_IN_DEPTH_TEX)
        [branch] if (_GOLampRef.x > 0.5 && _GOLampRef.x < 1.5) shadow = lerp(_LightShadowData.r, 1.0, GOCubeShadowExact(tolight, sn, _GOLampRef.y, _GOLampRef.z));
        else if (_GOLampRef.x > 2.5)
            shadow = lerp(_LightShadowData.r, 1.0, GOCubeShadowSoft(tolight, sn, _GOLampRef.y, _GOLampRef.z, _GOLampSoft.x, _GOLampSoft.y, _GOLampSoft.z,
                round((_LightProjectionParams.y / _LightProjectionParams.x - _GOLampSoft.w) * 1e5)));
        else if (_GOLampRef.x < 0.5 && _GOLampShadow.x > 0.5)
        {
            // Where the light's static cube blocks every tap (the far side of a wall, the next room), its live shadow, whose
            // casters are the cube's and the bodies that move, is dark too: the read is skipped (most of a stretched light's
            // pixels; lamp-cost at 1080p: the soft read 1.6 of the 3.3 ms Medium cost in walk01's view).
            [branch] if (stat >= 0 && stat < 1e-3) shadow = _LightShadowData.r;
            else
            {
                [branch] if (_GOLampSoft.z > 0.5)
                    shadow = lerp(_LightShadowData.r, 1.0, GOCubeShadowSoft(tolight, sn, _GOLampShadow.y, _GOLampShadow.z, _GOLampSoft.x, _GOLampSoft.y, _GOLampSoft.z, 0));
                else
                    shadow = lerp(_LightShadowData.r, 1.0, GOCubeShadowExact(tolight, sn, _GOLampShadow.y, _GOLampShadow.z));
            }
        }
        else shadow = UnityDeferredComputeShadow (tolight, fadeDist, uv);   // Unity's own read only where the mod's isn't
        #else
        shadow = UnityDeferredComputeShadow (tolight, fadeDist, uv);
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
    outStatic = stat;
}

// lamp-leak's probe (_GOLampRef.w): Unity's terms for a shadowed point light, positive and scaled so an R11G11B10 target keeps
// them: 1 (-x, -10 y, 100 z) of _LightProjectionParams; 2 (100 (1 - w), 1 - strength, the cube's side / 1000); 3 (range / 10,
// 1000 x the shadow fade's scale, its bias + 10); 4 per pixel, how far the receiver lies behind what the cube recorded along
// its direction, in metres along the cube's axis: (10 x behind, 10 x in front, the receiver's axis distance / 10 where it faces
// the light, else 0); for any point light, shadowed or not, the guard's terms per pixel: 5 (its value + 1 (0: no map), 10 x the
// height map's top over the pixel above it, 10 x below it), 6 (10 x |the top over the pixel - the top over the light|, 10 x the
// top over the light above the light, 1). Every other light writes 0.
float4 GOLampProbe(unity_v2f_deferred i)
{
    float4 res = 0;
#if defined (POINT) || defined (POINT_COOKIE)
    i.ray = i.ray * (_ProjectionParams.z / i.ray.z);
    float2 uv = i.uv.xy / i.uv.w;
    float depth = Linear01Depth(SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv));
    float3 wpos = mul(unity_CameraToWorld, float4(i.ray * depth, 1)).xyz;
    float3 vec = wpos - _LightPos.xyz;
    [branch] if (_GOLampRef.w > 4.5)
    {
        float guard = GOLampGuard(wpos);
        bool map = _GOLampMap.w > 0.5 && GO_HasMap();
        float tp = map ? GOLampTop(wpos.xz) : -1000, tl = map ? GOLampTop(_LightPos.xz) : -1000;
        if (_GOLampRef.w < 5.5)
            res = float4(guard + 1, tp < -900 ? 0 : 10 * max(0, tp - wpos.y), tp < -900 ? 0 : 10 * max(0, wpos.y - tp), 0);
        else
            res = float4(tp < -900 || tl < -900 ? 0 : 10 * abs(tp - tl), tl < -900 ? 0 : 10 * max(0, tl - _LightPos.y), 1, 0);
    }
    #if defined (SHADOWS_CUBE)
    else
    {
        float cw = 0, ch = 0;
        #if defined (SHADOWS_CUBE_IN_DEPTH_TEX)
        _ShadowMapTexture.GetDimensions(cw, ch);
        if (_GOLampRef.w > 3.5)
        {
            float3 a = abs(vec);
            float axis = max(a.x, max(a.y, a.z));
            float stored = _ShadowMapTexture.SampleLevel(go_point_clamp_sampler, vec, 0).r;
            #if defined (UNITY_REVERSED_Z)
            stored = 1.0 - stored;
            #endif
            float occ = _LightProjectionParams.y / min(-1e-6, stored + _LightProjectionParams.x);
            float3 n = normalize(tex2D(_CameraGBufferTexture2, uv).xyz * 2 - 1);
            float behind = axis - occ;
            res = float4(10 * max(0, behind), 10 * max(0, -behind), dot(n, vec) < 0 ? 0.1 * axis : 0, 0);
        }
        else
        #endif
        if (_GOLampRef.w < 1.5) res = float4(-_LightProjectionParams.x, -10 * _LightProjectionParams.y, 100 * _LightProjectionParams.z, 0);
        else if (_GOLampRef.w < 2.5) res = float4(100 * (1 - _LightProjectionParams.w), _LightShadowData.x, cw / 1000, 0);
        else res = float4(0.1 / max(1e-6, _LightPositionRange.w), 1000 * _LightShadowData.z, _LightShadowData.w + 10, 0);
    }
    #endif
#endif
    return res;
}

float4 CalculateLinear (unity_v2f_deferred i)
{
    float3 wpos;
    float2 uv;
    float falloff, cookie, shadow, d2r2, stat;
    half3 l;
    GOLightParams (i, wpos, uv, l, falloff, cookie, shadow, d2r2, stat);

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
    // A point light the mod shadows (LampShadows.cs): as it joins or leaves the set (its shadow's strength s ramps; Unity
    // hands the shader 1 - s + s x the cube's answer), the picture cross-fades from the unshadowed light (the guard's, or the
    // game's scale) to the physical light under its shadow, so no pixel is ever brighter than one of the two.
    float guard = stat >= 0 ? stat : GOLampGuard(wpos);   // the light's static cube where it has one, else the guard
    float unshadowed = guard < 0 ? _GOLinLights.w : _GOLinParams.x * guard;
    float s = saturate(1 - _LightShadowData.x);
    float vis = s > 1e-3 ? saturate((shadow - (1 - s)) / s) : 1;
    lc *= lerp(unshadowed, _GOLinParams.x * vis, s);
    #elif defined (POINT) || defined (POINT_COOKIE)
    float guard = stat >= 0 ? stat : GOLampGuard(wpos);
    lc *= (guard < 0 ? _GOLinLights.w : _GOLinParams.x * guard) * shadow;
    #else
    lc *= _GOLinParams.x * shadow;
    #endif
    lc *= GOLightEdge();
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
    if (_GOLinOn > 0.5)
    {
        [branch] if (_GOLampRef.w > 0.5) return GOLampProbe(i);
        return CalculateLinear(i);
    }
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
