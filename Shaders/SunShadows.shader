// Unity built-in shader source. Copyright (c) 2016 Unity Technologies. MIT license (see license.txt)
// Graphics Overhaul: the sun's and moon's screen-space shadow mask (the lighting plan's step 2b; SunShadows.cs puts it in the
// ScreenSpaceShadows slot). Unity's Internal-ScreenSpaceShadows from 2022.3.62f2 (its vertex stage and depth reads kept)
// with the cascades read the mod's way, the same for every ShadowmapFilter the light asks for:
//   - Soft shadows sized by the light's disc (the sun and the moon are both about 0.53 degrees): a blocker search round the
//     receiver in the cascade's map, then a filter as wide as the penumbra those blockers cast, (blocker distance) x tan of
//     the half angle, never under _GOSun.z texels. So a pole's shadow is crisp at its foot and soft at its tip, and a
//     texel's steps never show, even with the light grazing the ground (percentage-closer soft shadows; the method is
//     NVIDIA's, written fresh here).
//   - Each tap compares against the receiver's own plane (from its G-buffer normal through the cascade's matrix), and the
//     receiver sits a share of a texel off its surface along its normal, so a wide filter doesn't shadow the surface itself.
//   - A fixed spiral of taps, no per-pixel rotation: the game has no TAA, so a rotated pattern would crawl.
//   - The cascades blended over the outer share of each split sphere, and the last one faded to lit over its own: no seam.
//   - Contact shadows: a short march from the receiver toward the light through the depth buffer, for what the cascades are
//     too coarse to catch (small things, where a thing meets the ground). Ours, written fresh.
// _GOSun.x 0: Unity's own read (the PCF 7x7 at the cascade Unity picks), for the self-test's comparisons.

Shader "Hidden/GraphicsOverhaul/SunShadows" {
Properties {
    _ShadowMapTexture ("", any) = "" {}
    _ODSWorldTexture("", 2D) = "" {}
}

CGINCLUDE

UNITY_DECLARE_SHADOWMAP(_ShadowMapTexture);
float4 _ShadowMapTexture_TexelSize;
#define SHADOWMAPSAMPLER_AND_TEXELSIZE_DEFINED
sampler2D _ODSWorldTexture;

#include "UnityCG.cginc"
#include "UnityShadowLibrary.cginc"

struct appdata {
    float4 vertex : POSITION;
    float2 texcoord : TEXCOORD0;
    float3 ray : TEXCOORD1;
    UNITY_VERTEX_INPUT_INSTANCE_ID
};

struct v2f {
    float4 pos : SV_POSITION;
    // xy uv / zw screenpos
    float4 uv : TEXCOORD0;
    // View space ray, for perspective case
    float3 ray : TEXCOORD1;
    // Orthographic view space positions (need xy as well for oblique matrices)
    float3 orthoPosNear : TEXCOORD2;
    float3 orthoPosFar  : TEXCOORD3;
    UNITY_VERTEX_INPUT_INSTANCE_ID
    UNITY_VERTEX_OUTPUT_STEREO
};

v2f vert (appdata v)
{
    v2f o;
    UNITY_SETUP_INSTANCE_ID(v);
    UNITY_TRANSFER_INSTANCE_ID(v, o);
    UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
    float4 clipPos = UnityObjectToClipPos(v.vertex);
    o.pos = clipPos;
    o.uv.xy = v.texcoord;
    o.uv.zw = ComputeNonStereoScreenPos(clipPos);
    o.ray = v.ray;
    clipPos.y *= _ProjectionParams.x;
    float3 orthoPosNear = mul(unity_CameraInvProjection, float4(clipPos.x,clipPos.y,-1,1)).xyz;
    float3 orthoPosFar  = mul(unity_CameraInvProjection, float4(clipPos.x,clipPos.y, 1,1)).xyz;
    orthoPosNear.z *= -1;
    orthoPosFar.z *= -1;
    o.orthoPosNear = orthoPosNear;
    o.orthoPosFar = orthoPosFar;
    return o;
}

UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
float4 unity_ShadowCascadeScales;
sampler2D _CameraGBufferTexture2;
SamplerState go_point_clamp_sampler;

float4 _GOSun;       // x 1 the mod's read (0 Unity's PCF 7x7); y tan of the light's half angle; z the least filter radius,
                     // texels; w the farthest blocker the search reaches (m)
float4 _GOSunTaps;   // x search taps (each a gather of 4), y filter taps; z the blend band (share of a split sphere's
                     // radius); w the cascades in use
float4 _GOSunBias;   // x the receiver's offset along its normal (texels, at a grazing light); y a constant bias (m);
                     // z the receiver plane's steepest slope; w debug: 1 no contact, 2 contact only, 3 the cascade / 4,
                     // 4 the blocker's distance / 50 m, 5 the filter's radius / 32 texels, 6 Unity's read, 7 the
                     // projection's v against the pixel's (0.5: the same), 8 the atlas's size / 8192, 9 v, 10 u,
                     // 11 the share of a wide penumbra read from the next cascade / 2 + 0.5 where it holds the point
float4 _GOContact;   // x the march's length (m), y its steps (0: off), z the thickness assumed behind a surface (m),
                     // w where it fades out (m from the camera)
float4 _GOSunFilter; // x 1: a wide penumbra read from the next cascade; y the filter's most taps as a multiple of the
                     // level's (more as the penumbra widens, so they stay about 2 texels apart; 1: fixed)

#if defined(UNITY_REVERSED_Z)
#define GO_TOWARD 1.0     // depth grows toward the light
#else
#define GO_TOWARD -1.0
#endif

inline float3 computeCameraSpacePosFromDepthAndInvProjMat(v2f i)
{
    float zdepth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uv.xy);
    #if defined(UNITY_REVERSED_Z)
        zdepth = 1 - zdepth;
    #endif
    float4 clipPos = float4(i.uv.zw, zdepth, 1.0);
    clipPos.xyz = 2.0f * clipPos.xyz - 1.0f;
    float4 camPos = mul(unity_CameraInvProjection, clipPos);
    camPos.xyz /= camPos.w;
    camPos.z *= -1;
    return camPos.xyz;
}

inline float3 computeCameraSpacePosFromDepthAndVSInfo(v2f i)
{
    float zdepth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uv.xy);
    float depth = lerp(Linear01Depth(zdepth), zdepth, unity_OrthoParams.w);
#if defined(UNITY_REVERSED_Z)
    zdepth = 1 - zdepth;
#endif
    float3 vposPersp = i.ray * depth;
    float3 vposOrtho = lerp(i.orthoPosNear, i.orthoPosFar, zdepth);
    return lerp(vposPersp, vposOrtho, unity_OrthoParams.w);
}

inline float3 computeCameraSpacePosFromDepth(v2f i);

// ---- Unity's own read, verbatim (the self-test's reference) ----

inline fixed4 getCascadeWeights(float3 wpos, float z)
{
    fixed4 zNear = float4( z >= _LightSplitsNear );
    fixed4 zFar = float4( z < _LightSplitsFar );
    return zNear * zFar;
}

inline fixed4 getCascadeWeights_splitSpheres(float3 wpos)
{
    float3 fromCenter0 = wpos.xyz - unity_ShadowSplitSpheres[0].xyz;
    float3 fromCenter1 = wpos.xyz - unity_ShadowSplitSpheres[1].xyz;
    float3 fromCenter2 = wpos.xyz - unity_ShadowSplitSpheres[2].xyz;
    float3 fromCenter3 = wpos.xyz - unity_ShadowSplitSpheres[3].xyz;
    float4 distances2 = float4(dot(fromCenter0,fromCenter0), dot(fromCenter1,fromCenter1), dot(fromCenter2,fromCenter2), dot(fromCenter3,fromCenter3));
    fixed4 weights = float4(distances2 < unity_ShadowSplitSqRadii);
    weights.yzw = saturate(weights.yzw - weights.xyz);
    return weights;
}

#if defined (SHADOWS_SPLIT_SPHERES)
    #define GET_CASCADE_WEIGHTS(wpos, z)    getCascadeWeights_splitSpheres(wpos)
#else
    #define GET_CASCADE_WEIGHTS(wpos, z)    getCascadeWeights( wpos, z )
#endif

inline float4 getShadowCoord( float4 wpos, fixed4 cascadeWeights )
{
    float3 sc0 = mul (unity_WorldToShadow[0], wpos).xyz;
    float3 sc1 = mul (unity_WorldToShadow[1], wpos).xyz;
    float3 sc2 = mul (unity_WorldToShadow[2], wpos).xyz;
    float3 sc3 = mul (unity_WorldToShadow[3], wpos).xyz;
    float4 shadowMapCoordinate = float4(sc0 * cascadeWeights[0] + sc1 * cascadeWeights[1] + sc2 * cascadeWeights[2] + sc3 * cascadeWeights[3], 1);
#if defined(UNITY_REVERSED_Z)
    float  noCascadeWeights = 1 - dot(cascadeWeights, float4(1, 1, 1, 1));
    shadowMapCoordinate.z += noCascadeWeights;
#endif
    return shadowMapCoordinate;
}

inline float4 getShadowCoord_SingleCascade( float4 wpos )
{
    return float4( mul (unity_WorldToShadow[0], wpos).xyz, 0);
}

#if defined (SHADOWS_SINGLE_CASCADE)
    #define GET_SHADOW_COORDINATES(wpos,cascadeWeights) getShadowCoord_SingleCascade(wpos)
#else
    #define GET_SHADOW_COORDINATES(wpos,cascadeWeights) getShadowCoord(wpos,cascadeWeights)
#endif

float GOUnityRead(float4 wpos, float vz)
{
    fixed4 cascadeWeights = GET_CASCADE_WEIGHTS(wpos, vz);
    float4 coord = GET_SHADOW_COORDINATES(wpos, cascadeWeights);
    return UnitySampleShadowmap_PCF7x7(coord, 0);
}

// ---- the mod's read ----

// Which cascade holds a point, as Unity picks it (0 to 3; 4: none).
int GOCascadeOf(float3 wpos, float vz)
{
#if defined(SHADOWS_SINGLE_CASCADE)
    return 0;
#else
    fixed4 w = GET_CASCADE_WEIGHTS(wpos, vz);
    return w.x > 0.5 ? 0 : w.y > 0.5 ? 1 : w.z > 0.5 ? 2 : w.w > 0.5 ? 3 : 4;
#endif
}

// A point on a spiral filling the unit disc (the golden angle), the k-th of n, and its radius.
float2 GOSpiral(float k, float n)
{
    float r = sqrt((k + 0.5) / n);
    float s, c;
    sincos(k * 2.39996323, s, c);
    return float2(c, s) * r;
}

// The cascade's square in the atlas: its split sphere's centre through its matrix, the sphere's radius across (Unity's
// stable fit), less a texel and a half, so no tap reads the next cascade's texels. Without split spheres, the atlas.
float4 GOCascadeRect(int c, float4x4 M, float uvPerM, float texel)
{
#if defined(SHADOWS_SPLIT_SPHERES) && !defined(SHADOWS_SINGLE_CASCADE)
    float2 ctr = mul(M, float4(unity_ShadowSplitSpheres[c].xyz, 1)).xy;
    float h = sqrt(unity_ShadowSplitSqRadii[c]) * uvPerM - 1.5 * texel;
    return float4(ctr - h, ctr + h);
#else
    return float4(texel.xx, 1 - texel.xx);
#endif
}

struct GOShadowOut { float s; float blocker; float radius; };

// A receiver in one cascade: its shadow coordinate (a share of a texel off its surface along its normal, more as the light
// grazes it), the receiver's plane in the map (depth across it, dz = -(m0 du + m1 dv) / m2, m the normal through the
// matrix's inverse transpose, its slope held under _GOSunBias.z: world depth over world distance), the bias, the
// cascade's square in the atlas.
struct GOReceiver { float3 sc; float2 g; float biasZ; float4 rect; float uvPerM; float zPerM; };

GOReceiver GOReceiverIn(int c, float3 wpos, float3 n, float nl)
{
    GOReceiver o;
    float4x4 M = unity_WorldToShadow[c];
    float3 r0 = M[0].xyz, r1 = M[1].xyz, r2 = M[2].xyz;
    o.uvPerM = length(r0); o.zPerM = length(r2);
    float texel = _ShadowMapTexture_TexelSize.x;
    float sinL = sqrt(saturate(1 - nl * nl));
    float3 p = wpos + n * (texel / o.uvPerM * _GOSunBias.x * sinL);
    o.sc = mul(M, float4(p, 1)).xyz;
    float m0 = dot(r0, n) / dot(r0, r0), m1 = dot(r1, n) / dot(r1, r1), m2 = dot(r2, n) / dot(r2, r2);
    m2 = m2 >= 0 ? max(m2, 1e-9) : min(m2, -1e-9);
    o.g = -float2(m0, m1) / m2;
    float slope = length(o.g) * o.uvPerM / o.zPerM;
    if (slope > _GOSunBias.z) o.g *= _GOSunBias.z / slope;
    o.biasZ = _GOSunBias.y * o.zPerM;
    o.rect = GOCascadeRect(c, M, o.uvPerM, texel);
    return o;
}

// The filter: taps over a disc of radUV, weighted a little toward the middle. The level's count, or more as the disc
// widens past what they cover about 2 texels apart, up to _GOSunFilter.y times as many.
float GOFilter(GOReceiver R, float radUV)
{
    float acc = 0, wsum = 0;
    float rt = radUV * _ShadowMapTexture_TexelSize.z;
    float nf = clamp(ceil(rt * rt / 1.21), _GOSunTaps.y, _GOSunTaps.y * max(1, _GOSunFilter.y));
    [loop] for (float j = 0; j < nf; j++)
    {
        float2 sp = GOSpiral(j, nf);
        float2 uv = clamp(R.sc.xy + sp * radUV, R.rect.xy, R.rect.zw);
        float zr = R.sc.z + dot(R.g, uv - R.sc.xy) + GO_TOWARD * R.biasZ;
        float w = 1.0 - 0.6 * dot(sp, sp);
        acc += w * UNITY_SAMPLE_SHADOW(_ShadowMapTexture, float3(uv, zr));
        wsum += w;
    }
    return acc / wsum;
}

// One cascade's soft read. n: the receiver's normal; nl: n . (toward the light).
struct GOShadowOut2 { float up; float inNext; };
static GOShadowOut2 goLast;   // the debug view's: the share read from the next cascade, and whether it holds the point

GOShadowOut GOCascadeShadow(int c, float3 wpos, float3 n, float nl)
{
    GOShadowOut o;
    o.blocker = 0; o.radius = 0;
    goLast.up = 0; goLast.inNext = 0;
    GOReceiver R = GOReceiverIn(c, wpos, n, nl);
    float3 sc = R.sc;
    float2 g = R.g;
    float biasZ = R.biasZ;
    float4 rect = R.rect;
    float uvPerM = R.uvPerM, zPerM = R.zPerM;
    float texel = _ShadowMapTexture_TexelSize.x;
    float tanH = _GOSun.y;
    float minUV = _GOSun.z * texel;
    float searchUV = max(minUV, _GOSun.w * tanH * uvPerM);

    // The search: what lies between the receiver and the light round it. The middle (a gather on the receiver and four at
    // the least filter radius) is read densely, so a thin blocker near it is never missed; the rest on the spiral.
    float blkSum = 0, blkN = 0, total = 0;
    int ns = (int)_GOSunTaps.x;
    [loop] for (int k = -5; k < ns; k++)
    {
        float2 off = k == -5 ? 0 : k < 0 ? float2((k & 1) ? 0.7 : -0.7, (k & 2) ? 0.7 : -0.7) * minUV : GOSpiral(k, ns) * searchUV;
        float2 uv = clamp(sc.xy + off, rect.xy, rect.zw);
        float4 d = _ShadowMapTexture.GatherRed(go_point_clamp_sampler, uv);
        float4 dd = GO_TOWARD * (d - (sc.z + dot(g, uv - sc.xy))) - biasZ;   // > 0: this much nearer the light
        float4 b = dd > 0;
        blkSum += dot(b, dd);
        blkN += dot(b, 1);
        total += 4;
    }
    if (blkN < 0.5) { o.s = 1; return o; }
    o.blocker = blkSum / blkN / zPerM;
    if (blkN > total - 0.5) { o.s = 0; return o; }

    // The filter, as wide as the penumbra. Its taps lie about 2 texels apart at most: farther apart, a texel's steps show
    // through as a ripple along the edge (no TAA here to smooth a rotated pattern). So a penumbra too wide for the taps
    // is read from the next cascade, whose texels are coarser, where it holds that point (blended over half as wide again).
    float radM = clamp(o.blocker * tanH, minUV / uvPerM, searchUV / uvPerM);
    float radUV = radM * uvPerM;
    o.radius = radUV / texel;
    float most = 1.1 * sqrt(_GOSunTaps.y);   // texels: 2 sqrt(taps / pi)
    float up = saturate((o.radius - most) / (0.5 * most));
    goLast.up = up;
    o.s = up < 1 ? GOFilter(R, radUV) : 1;
#if defined(SHADOWS_SPLIT_SPHERES) && !defined(SHADOWS_SINGLE_CASCADE)
    int cn = c + 1;
    float3 dn = wpos - unity_ShadowSplitSpheres[min(cn, 3)].xyz;
    goLast.inNext = cn < (int)_GOSunTaps.w && dot(dn, dn) < unity_ShadowSplitSqRadii[min(cn, 3)] ? 1 : 0;
    if (_GOSunFilter.x > 0.5 && up > 0 && cn < (int)_GOSunTaps.w && dot(dn, dn) < unity_ShadowSplitSqRadii[min(cn, 3)])
    {
        GOReceiver Rn = GOReceiverIn(cn, wpos, n, nl);
        float sn = GOFilter(Rn, max(radM * Rn.uvPerM, minUV));
        o.s = up < 1 ? lerp(o.s, sn, up) : sn;
    }
    else if (up >= 1) o.s = GOFilter(R, radUV);
#else
    if (up >= 1) o.s = GOFilter(R, radUV);
#endif
    return o;
}

// Contact shadows: from the receiver toward the light, through the depth buffer. A step behind what the depth buffer shows
// there, by less than the assumed thickness, is a hit; a hit's weight falls over the march's last third, so the contact
// shadow ends softly where the cascades' own take over. Returns 0 (lit) to 1 (shadowed).
float GOContactShadow(float2 uv0, float3 vpos, float3 wpos, float3 n, float3 L)
{
    float steps = _GOContact.y;
    float fade = 1 - saturate((vpos.z - _GOContact.w * 0.75) / (_GOContact.w * 0.25));
    if (steps < 0.5 || fade <= 0) return 0;
    float3 s = wpos + n * (0.01 + 0.002 * vpos.z);
    float3 e = s + L * _GOContact.x;
    // Camera space (z forward, as vpos), then the camera's projection (view space looks down -z).
    float3 sC = mul(unity_WorldToCamera, float4(s, 1)).xyz, eC = mul(unity_WorldToCamera, float4(e, 1)).xyz;
    float4 hs = mul(unity_CameraProjection, float4(sC.xy, -sC.z, 1)), he = mul(unity_CameraProjection, float4(eC.xy, -eC.z, 1));
    float4 h0 = mul(unity_CameraProjection, float4(vpos.xy, -vpos.z, 1));
    float2 base = h0.xy / h0.w * 0.5 + 0.5;
    float2 span = (he.xy / max(he.w, 1e-4) - hs.xy / max(hs.w, 1e-4)) * 0.5 * _ScreenParams.xy;
    if (hs.w <= 1e-4 || dot(span, span) < 1) return 0;
    steps = min(steps, ceil(length(span)));
    float occ = 0;
    [loop] for (float k = 1; k <= steps; k++)
    {
        float t = k / steps;
        float4 h = lerp(hs, he, t);
        if (h.w <= 1e-4) break;
        float2 uv = uv0 + (h.xy / h.w * 0.5 + 0.5 - base);
        if (any(uv < 0) || any(uv > 1)) break;
        float scene = LinearEyeDepth(SAMPLE_DEPTH_TEXTURE_LOD(_CameraDepthTexture, float4(uv, 0, 0)));
        float dz = h.w - scene;   // the ray's eye depth (w) behind the surface seen there
        float bias = 0.004 + 0.002 * h.w;
        float hit = saturate((dz - bias) / bias) * (1 - saturate((dz - _GOContact.z) / (0.5 * _GOContact.z)));
        occ = max(occ, hit * saturate((1 - t) * 3));
    }
    return occ * fade;
}

// The mask: the cascades blended, contact shadows, the light's strength.
fixed4 frag_go(v2f i) : SV_Target
{
    UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
    float zraw = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uv.xy);
    float3 vpos = computeCameraSpacePosFromDepth(i);
    float4 wpos = mul(unity_CameraToWorld, float4(vpos, 1));
    int dbg = (int)_GOSunBias.w;
    if (_GOSun.x < 0.5 || dbg == 6)
    {
        float u = GOUnityRead(wpos, vpos.z);
        return lerp(_LightShadowData.r, 1.0, u);
    }
    if (dbg == 8) return _ShadowMapTexture_TexelSize.z / 8192.0;
    if (dbg == 9) return i.uv.y;
    if (dbg == 10) return i.uv.x;
#if defined(UNITY_REVERSED_Z)
    if (zraw <= 0) return 1;
#else
    if (zraw >= 1) return 1;
#endif
    float3 n = normalize(tex2D(_CameraGBufferTexture2, i.uv.xy).xyz * 2 - 1);
    float3 L = normalize(unity_WorldToShadow[0][2].xyz) * GO_TOWARD;
    float nl = dot(n, L);
    int c = GOCascadeOf(wpos.xyz, vpos.z);
    int count = (int)_GOSunTaps.w;
    if (dbg == 3) return c * 0.25;
    float s = 1;
    GOShadowOut r;
    r.blocker = 0; r.radius = 0;
    if (c < count)
    {
        r = GOCascadeShadow(c, wpos.xyz, n, nl);
        s = r.s;
#if defined(SHADOWS_SPLIT_SPHERES) && !defined(SHADOWS_SINGLE_CASCADE)
        // Over the outer share of the sphere, toward the next cascade's read (past the last one, toward lit).
        float3 dc = wpos.xyz - unity_ShadowSplitSpheres[c].xyz;
        float band = _GOSunTaps.z;
        float t = saturate((sqrt(dot(dc, dc) / unity_ShadowSplitSqRadii[c]) - (1 - band)) / band);
        if (t > 0)
        {
            int cn = c + 1;
            if (cn >= count) s = lerp(s, 1, t);
            else
            {
                float3 dn = wpos.xyz - unity_ShadowSplitSpheres[cn].xyz;
                if (dot(dn, dn) < unity_ShadowSplitSqRadii[cn]) s = lerp(s, GOCascadeShadow(cn, wpos.xyz, n, nl).s, t);
            }
        }
#endif
    }
    if (dbg == 4) return r.blocker / 50.0;
    if (dbg == 5) return r.radius / 32.0;
    if (dbg == 11) return goLast.up * 0.5 + goLast.inNext * 0.5;
    float contact = nl > 0.02 ? GOContactShadow(i.uv.xy, vpos, wpos.xyz, n, L) : 0;
    if (dbg == 2) return 1 - contact;
    if (dbg == 7)
    {
        float4 h0 = mul(unity_CameraProjection, float4(vpos.xy, -vpos.z, 1));
        float2 d = h0.xy / h0.w * 0.5 + 0.5 - i.uv.xy;
        return saturate(0.5 + 50 * d.y);   // 0.5: the projection lands on the pixel's own uv
    }
    if (dbg != 1) s *= 1 - contact;
    return lerp(_LightShadowData.r, 1.0, s);
}
ENDCG

// The four filters Unity may ask for (by its ShadowmapFilter tag): all read the mod's way.
SubShader {
    Tags{ "ShadowmapFilter" = "HardShadow" }
    Pass {
        ZWrite Off ZTest Always Cull Off
        CGPROGRAM
        #pragma vertex vert
        #pragma fragment frag_go
        #pragma multi_compile_shadowcollector
        #pragma target 5.0
        inline float3 computeCameraSpacePosFromDepth(v2f i) { return computeCameraSpacePosFromDepthAndVSInfo(i); }
        ENDCG
    }
}
SubShader {
    Tags{ "ShadowmapFilter" = "HardShadow_FORCE_INV_PROJECTION_IN_PS" }
    Pass {
        ZWrite Off ZTest Always Cull Off
        CGPROGRAM
        #pragma vertex vert
        #pragma fragment frag_go
        #pragma multi_compile_shadowcollector
        #pragma target 5.0
        inline float3 computeCameraSpacePosFromDepth(v2f i) { return computeCameraSpacePosFromDepthAndInvProjMat(i); }
        ENDCG
    }
}
SubShader {
    Tags {"ShadowmapFilter" = "PCF_SOFT"}
    Pass {
        ZWrite Off ZTest Always Cull Off
        CGPROGRAM
        #pragma vertex vert
        #pragma fragment frag_go
        #pragma multi_compile_shadowcollector
        #pragma target 5.0
        inline float3 computeCameraSpacePosFromDepth(v2f i) { return computeCameraSpacePosFromDepthAndVSInfo(i); }
        ENDCG
    }
}
SubShader {
    Tags{ "ShadowmapFilter" = "PCF_SOFT_FORCE_INV_PROJECTION_IN_PS" }
    Pass {
        ZWrite Off ZTest Always Cull Off
        CGPROGRAM
        #pragma vertex vert
        #pragma fragment frag_go
        #pragma multi_compile_shadowcollector
        #pragma target 5.0
        inline float3 computeCameraSpacePosFromDepth(v2f i) { return computeCameraSpacePosFromDepthAndInvProjMat(i); }
        ENDCG
    }
}

Fallback Off
}
