// Graphics Overhaul: one cloud (D64). CloudRenderer draws a box round each cloud; this traces the cloud's own spheres inside
// it, joined with a smooth union, and lights them from the sky lookup (SkyLut.shader). The box is pinned to the far plane,
// so the cloud shows only where the sky does (the game clips its cameras at about fog distance + 300 m; clouds are 2 to
// 35 km away). Output is the same display mapping as Sky.shader, alpha-blended over it, far clouds first.
//
// Light: sunlight at cloud height (gold at dawn and dusk) through the cloud's own spheres (exact chords, so a turret
// shades the lobes under it), light scattered through the cloud (keeps shaded sides grey, never sky blue), sky light from
// above and the haze from below, darkened in the creases between spheres, a silver lining against the sun, and distance
// fading into the haze.
Shader "GraphicsOverhaul/Cloud"
{
    Properties
    {
        _GOBlend ("Smooth union, share of the cloud's width (at most)", Float) = 0.06
        _GOBlendR ("Smooth union, share of the smaller sphere's radius: low keeps every ball distinct", Float) = 0.12
        _GOSoftNormal ("Lighting follows the big shape this much, not each small sphere", Float) = 0.1
        _GOEdge ("Silhouette softness (radians)", Float) = 0.0015
        _GOSunK ("Sunlight on clouds", Float) = 0.07
        _GOSkyK ("Sky light on clouds", Float) = 0.9
        _GOWrap ("Wrap of the sun's light round each lobe", Float) = 0.2
        _GOShellStep ("March step through the soft shell, share of its thickness", Float) = 0.55
        _GOAlphaStop ("Coverage where the march stops", Float) = 0.96
        _GOTraceK ("Sphere-trace step, share of the distance to the shell", Float) = 0.95
        _GOCel ("Cartoon step between lit and shaded (0 smooth, 1 a narrow step)", Float) = 0.15
        _GODuskBounce ("Sunset light under the clouds", Float) = 0.12
        _GOWetTint ("Rain and storm clouds: a cool, wet blue-grey (multiplier at full storm)", Vector) = (0.87, 0.95, 1.07, 0)
        _GOMulti ("Sunlight scattered through the cloud", Float) = 0.48
        _GOOpacity ("Metres of cloud that dim direct light to 1/e", Float) = 260
        _GOAo ("Crease darkening", Float) = 1.4
        _GOSilver ("Silver lining", Float) = 1.1
        _GOAerial ("Distance at which clouds are half haze (metres)", Float) = 26000
        _GOSoft ("Soft outer shell, share of the cloud's width", Float) = 0.04
        _GODensity ("Opacity of one shell width", Float) = 5
        _GOBaseCut ("Height of the soft flat base, share of the width", Float) = 0.17
        _GOBaseSoft ("How round the base's edge is", Float) = 0.12
        _GOFluff ("Fluff on the outer shell (share of the width)", Float) = 0.012
        _GOFluffFreq ("Fluff size: bumps across the cloud's width", Float) = 7
        _GOGlow ("Overcast glow: light the packed layer gives off, against the haze", Float) = 0.35
        // Set by the mod: drawn straight into the camera (depth-tested against the far plane), or into a smaller buffer of
        // its own first (no depth; the composite does the depth test).
        [Enum(UnityEngine.Rendering.CompareFunction)] _GOZTest ("Depth test", Float) = 4
        _GOOffscreen ("Drawn into the mod's cloud buffer (uses _GOViewProj)", Float) = 0
        [HideInInspector] _GOSrcBlend ("Buffer pass blend (look-dev's cost map adds)", Float) = 5
        [HideInInspector] _GODstBlend ("", Float) = 10
        [HideInInspector] _GOSrcBlendA ("", Float) = 1
        [HideInInspector] _GODstBlendA ("", Float) = 10
    }
    SubShader
    {
        Tags { "Queue" = "Transparent" "RenderType" = "Transparent" "IgnoreProjector" = "True" }
            CGINCLUDE
            #include "UnityCG.cginc"
            #include "SkyCommon.cginc"

            // The sky's state (globals the mod sets once a frame).
            sampler2D _GOSkyLut;
            float4 _GOSunDir, _GONightSky, _GOEye;   // _GOEye: the camera, set with the draws
            float4x4 _GOViewProj;                    // the camera's view-projection for its cloud buffer
            float _GOOffscreen;
            float _GOHaze, _GOStorm, _GOExposure, _GOSaturation;
            float _GOCel, _GODuskBounce;
            float _GOShellStep, _GOAlphaStop, _GOTraceK;
            float4 _GOWetTint;
            float _GOOvercast;   // 0..1: the clouds are packed into a ceiling, which keeps most of the sun off them
            float _GOGlow;
            float _GODebugCost;   // look-dev only: 1 the cost map (steps, fragments), 2 no lighting (timing)
            // This cloud (a MaterialPropertyBlock per cloud).
            float4 _Spheres[64];
            float _SphereCount, _CloudFade, _CloudDark;
            float4 _CloudPos, _CloudRot, _BoundsMin, _BoundsMax;
            // Look.
            float _GOSoft, _GODensity, _GOBaseCut, _GOBaseSoft, _GOFluff, _GOFluffFreq;
            float _GOBlend, _GOBlendR, _GOSoftNormal, _GOEdge, _GOSunK, _GOSkyK, _GOWrap, _GOMulti, _GOOpacity, _GOAo, _GOSilver, _GOAerial;

            struct v2f { float4 pos : SV_POSITION; float3 world : TEXCOORD0; };

            v2f vert(float4 v : POSITION)
            {
                v2f o;
                float4 w = mul(unity_ObjectToWorld, v);
                o.world = w.xyz;
                o.pos = _GOOffscreen > 0.5 ? mul(_GOViewProj, w) : mul(UNITY_MATRIX_VP, w);
                // Pinned to the far plane: drawn only over the sky, never clipped by the camera's far distance.
            #if defined(UNITY_REVERSED_Z)
                o.pos.z = 1e-7 * o.pos.w;
            #else
                o.pos.z = (1 - 1e-7) * o.pos.w;
            #endif
                return o;
            }

            float3 Misc(int index) { return tex2Dlod(_GOSkyLut, float4(GoMiscUv(index), 0, 0)).rgb; }

            float3 ToScreen(float3 L)
            {
                float3 m = 1.0 - exp(-max(L, 0) * _GOExposure);
                float lum = dot(m, float3(0.2126, 0.7152, 0.0722));
                m = max(0, lerp(lum.xxx, m, _GOSaturation));
                return pow(m, 1.0 / 2.2);
            }

            // World <-> the cloud's local units (local +x points along (cos, 0, sin) in the world).
            float3 ToLocalDir(float3 d) { return float3(_CloudRot.x * d.x + _CloudRot.y * d.z, d.y, -_CloudRot.y * d.x + _CloudRot.x * d.z); }

            float SMin(float a, float b, float k)
            {
                float h = saturate(0.5 + 0.5 * (b - a) / k);
                return lerp(b, a, h) - k * h * (1 - h);
            }

            // Only the spheres the ray passes near are worth evaluating: a bit mask, worked out once a pixel.
            uint2 Near(float3 o, float3 d, float margin)
            {
                uint2 mask = 0;
                int n = (int)_SphereCount;
                [loop] for (int i = 0; i < n; i++)
                {
                    float3 oc = _Spheres[i].xyz - o;
                    float b = dot(oc, d);
                    float r = _Spheres[i].w + margin;
                    if (dot(oc, oc) - b * b < r * r && b > -r)
                    {
                        if (i < 32) mask.x |= 1u << i; else mask.y |= 1u << (i - 32);
                    }
                }
                return mask;
            }

            float Hash13(float3 p3)
            {
                p3 = frac(p3 * 0.1031);
                p3 += dot(p3, p3.zyx + 31.32);
                return frac((p3.x + p3.y) * p3.z);
            }
            float Noise3(float3 p)
            {
                float3 i = floor(p), f = frac(p);
                f = f * f * (3 - 2 * f);
                return lerp(lerp(lerp(Hash13(i), Hash13(i + float3(1, 0, 0)), f.x), lerp(Hash13(i + float3(0, 1, 0)), Hash13(i + float3(1, 1, 0)), f.x), f.y),
                            lerp(lerp(Hash13(i + float3(0, 0, 1)), Hash13(i + float3(1, 0, 1)), f.x), lerp(Hash13(i + float3(0, 1, 1)), Hash13(i + float3(1, 1, 1)), f.x), f.y), f.z);
            }

            float SMax(float a, float b, float k) { return -SMin(-a, -b, k); }

            float Sdf(float3 q, uint2 mask)
            {
                float d = 1e5;
                int n = (int)_SphereCount;
                [loop] for (int i = 0; i < n; i++)
                {
                    uint m = i < 32 ? mask.x : mask.y;
                    if (m & (1u << (i & 31)))
                        d = SMin(d, length(q - _Spheres[i].xyz) - _Spheres[i].w, min(_GOBlend, _GOBlendR * _Spheres[i].w));   // every ball keeps its crease
                }
                // A soft flat base, gently uneven, rounding into the sides.
                float base = _GOBaseCut + (Noise3(q * 2.1 + 5.3) - 0.5) * 0.06;
                d = SMax(d, base - q.y, _GOBaseSoft);
                // Fluff: a faint roughness that only shows in the soft outer shell.
                d += (Noise3(q * _GOFluffFreq) - 0.5) * _GOFluff * (1.0 - 0.6 * saturate(_GOOvercast + _GOStorm));   // big shapes stay clean
                return d;
            }

            float3 Normal(float3 q, float e, uint2 mask)
            {
                const float2 k = float2(1, -1);
                return normalize(k.xyy * Sdf(q + k.xyy * e, mask) + k.yyx * Sdf(q + k.yyx * e, mask) + k.yxy * Sdf(q + k.yxy * e, mask) + k.xxx * Sdf(q + k.xxx * e, mask));
            }

            // Local units of cloud along the ray towards the light: the sum of the chords through each sphere ahead.
            float Chords(float3 q, float3 l)
            {
                float od = 0;
                int n = (int)_SphereCount;
                [loop] for (int i = 0; i < n; i++)
                {
                    float3 oc = _Spheres[i].xyz - q;
                    float b = dot(oc, l), h = b * b - dot(oc, oc) + _Spheres[i].w * _Spheres[i].w;
                    if (h > 0) { h = sqrt(h); od += max(0, b + h - max(b - h, 0)); }
                }
                return od;
            }

            // The creases: how much of the sky over the surface the neighbouring spheres hide.
            float Occlusion(float3 q, float3 n)
            {
                float occ = 0;
                int count = (int)_SphereCount;
                [loop] for (int i = 0; i < count; i++)
                {
                    float3 di = _Spheres[i].xyz - q;
                    float l2 = dot(di, di);
                    // A point inside a sphere is on a face that cut it away (the flat base): that sphere blocks nothing there.
                    // Without this, balls hanging below the base left dark stains on it (owner, 2026-12-14).
                    float r = _Spheres[i].w, l = sqrt(l2);
                    occ += saturate(dot(n, di) / l) * r * r / l2 * saturate((l - 0.8 * r) / (0.2 * r));
                }
                return saturate(1 - occ * _GOAo);
            }

            float2 Box(float3 o, float3 d)
            {
                float3 inv = 1.0 / d;
                float3 t0 = (_BoundsMin.xyz - o) * inv, t1 = (_BoundsMax.xyz - o) * inv;
                float3 lo = min(t0, t1), hi = max(t0, t1);
                return float2(max(max(lo.x, lo.y), lo.z), min(min(hi.x, hi.y), hi.z));
            }

            // The cloud's colour and coverage through this pixel. nearFace: draw the box's near face (the far one when the eye is
            // inside); otherwise the far face. tOpaque: how far along the ray (local units) the cloud turned opaque, or -1.
            float4 CloudColour(v2f i, bool nearFace, out float tOpaque)
            {
                tOpaque = -1;
                float scale = _CloudPos.w;
                float3 rdW = normalize(i.world - _GOEye.xyz);
                float3 o = ToLocalDir(_GOEye.xyz - _CloudPos.xyz) / scale;
                float3 d = ToLocalDir(rdW);
                float2 span = Box(o, d);
                // One face per pixel: the far one, where the ray leaves the box, or the near one (the far one when the eye is
                // inside: the near face is behind it).
                float tFace = length(ToLocalDir(i.world - _CloudPos.xyz) / scale - o);
                bool isNear = tFace < 0.5 * (span.x + span.y);
                if (nearFace ? (span.x > 0 && !isNear) : isNear) discard;
                span.x = max(span.x, 0);
                if (span.y <= span.x) discard;

                uint2 mask = Near(o, d, _GOBlend + 0.2);
                if (!any(mask)) discard;

                // Through the cloud as a soft volume: solid inside, fading over an outer shell (never thinner than a pixel).
                // Sphere-trace to the shell, then step through it adding opacity; light where it turns mostly opaque.
                float soft = max(_GOSoft, 0.0015 * span.x);
                float t = span.x, alpha = 0, tSurf = -1, densMax = 0, tMax = t;
                int steps = 0;
                [loop] for (int s = 0; s < 96; s++)
                {
                    steps++;
                    float h = Sdf(o + d * t, mask);
                    if (h > soft * 0.5)
                        t += max((h - soft * 0.45) * _GOTraceK, 0.0004 * t);
                    else
                    {
                        float dens = saturate(0.5 - h / soft);
                        alpha += (1 - alpha) * (1 - exp(-dens * _GODensity * _GOShellStep));
                        if (dens > densMax) { densMax = dens; tMax = t; }
                        if (tSurf < 0 && alpha > 0.35) tSurf = t;
                        t += soft * _GOShellStep;
                        if (alpha > _GOAlphaStop) { tOpaque = t; break; }
                    }
                    if (t > span.y) break;
                }
                if (_GODebugCost > 0.5 && _GODebugCost < 1.5) return float4(steps / 256.0, alpha > 0.003 ? 1.0 / 64 : 0, 1.0 / 64, 0);
                if (alpha < 0.003) discard;
                if (_GODebugCost > 1.5) return float4(0.8, 0.8, 0.8, alpha);
                t = tSurf >= 0 ? tSurf : tMax;

                float3 q = o + d * t;
                float3 n = Normal(q, 0.004, mask);
                // Light the big shape more than each small sphere (a wide-footprint normal), or every lobe reads as a bubble.
                float3 nl = normalize(lerp(n, Normal(q, 0.15, mask), _GOSoftNormal));
                bool sunUp = _GOSunDir.y > -0.12;
                float3 lW = sunUp ? normalize(_GOSunDir.xyz) : -normalize(_GOSunDir.xyz);
                float3 l = ToLocalDir(lW);
                float3 light = sunUp ? Misc(GO_MISC_SUN) : Misc(GO_MISC_MOON);
                // The earth's shadow: a point h metres up loses the sun when it's sqrt(2h/R) below the horizon (1.2 degrees at
                // 1.4 km, 2 at 4 km). Bases turn sky-coloured first, tops stay pink a little longer.
                float alt = max(_CloudPos.y + q.y * scale, 1.0);
                float dip = sqrt(2.0 * alt / 6.371e6);
                float earthLit = sunUp ? smoothstep(-dip - 0.006, -dip + 0.012, _GOSunDir.y) : 1.0;
                light *= earthLit;
                float3 haze = Misc(GO_MISC_HAZE) + _GONightSky.rgb;

                float od = Chords(q + n * 0.01, l) * scale * 0.6;   // 0.6: overlapping spheres count twice
                float sigma = 1.0 / _GOOpacity;
                float ndl = saturate((dot(nl, l) + _GOWrap) / (1 + _GOWrap));
                float cel = lerp(_GOCel, 0.55, _GOStorm);
                ndl = lerp(ndl, smoothstep(0.12, 0.5, ndl), cel * (1.0 - 0.5 * _GOOvercast));   // soft skies stay soft
                float direct = ndl * exp(-od * sigma);
                float multi = _GOMulti * (0.55 * exp(-od * sigma * 0.22) + 0.45 * exp(-od * sigma * 0.05));
                // Light scattered inside still comes mostly out of the sunward side: the side away from the sun is in shade
                // (sky-coloured), most visibly with a low sun.
                multi *= lerp(0.2, 1.0, saturate(dot(nl, l) * 0.6 + 0.5));
                // Light scattered inside the cloud reaches its creases: they darken, never to black.
                float ao = lerp(lerp(0.45, 0.3, _GOStorm), 1.0, Occlusion(q + n * 0.01, n));   // storms: deeper creases
                float3 skyTop = Misc(GO_MISC_AMBIENT);
                skyTop = lerp(dot(skyTop, float3(0.3, 0.5, 0.2)), skyTop, 1.15);   // shadows take the sky's colour, a little richer
                // From below: the sea and haze, greyed (the light under a cloud is mostly light that came through it).
                // At sunset the haze is the bright band round the sun; what's below a cloud is dark sea and land: greyer, dimmer.
                float duskBelow = sunUp ? 1 - smoothstep(0.0, 0.25, _GOSunDir.y) : 0;
                float3 below = lerp(dot(haze, float3(0.3, 0.5, 0.2)), haze, lerp(0.8, 0.25, duskBelow)) * lerp(lerp(0.8, 0.6, _GOStorm), 0.4, duskBelow)   /* daytime bottoms a light blue-grey (owner's reference); storms dark */;
                // A low sun lights the undersides from the side and off the sea: warm bounce at sunrise and sunset.
                float dusk = sunUp ? 1 - smoothstep(0.02, 0.3, _GOSunDir.y) : 0;
                below += light * (_GOSunK / _GOSkyK) * _GODuskBounce * dusk * (1 - 0.7 * _GOStorm);   // light: already in the earth's shadow
                float3 ambient = lerp(below, skyTop, saturate(nl.y * 0.5 + 0.5));
                float mu = dot(rdW, lW);
                const float g = 0.6;
                float hg = (1 - g * g) / pow(max(1e-3, 1 + g * g - 2 * g * mu), 1.5);
                // Thin parts (edges the ray only grazed) let the sun through: they glow when the sun is behind them.
                float thin = max(pow(1 - saturate(dot(n, -d)), 3), 1 - densMax);
                // Rain-heavy cloud is darker the lower you look; sunlit tops stay white.
                float low = 1 - smoothstep(0, 2.0, q.y);
                float albedo = lerp(1.0, lerp(0.7, 0.28, low), _CloudDark);
                light *= lerp(1.0, lerp(0.55, 0.25, low), _GOStorm);
                ambient *= lerp(1.0, 0.6, _GOStorm);
                // Packed into an overcast, each cloud is shaded by the others: less direct sun, and the light all around is
                // the overcast's own bright grey (the haze, which the lookup greys under an overcast).
                light *= lerp(1.0, 0.5, _GOOvercast);
                ambient = lerp(ambient, haze * 1.25, 0.7 * _GOOvercast * (1 - 0.6 * _GOStorm));   // a storm keeps its light-above, dark-below

                float3 L = albedo * (light * _GOSunK * (direct + multi) + ambient * lerp(_GOSkyK, 0.6, _GOStorm) * ao)
                         + light * _GOSilver * _GOSunK * 0.25 * hg * thin * exp(-od * sigma * 0.3) * (1 - 0.8 * _GOStorm);   // storm rims are too thick to glow
                // An overcast glows: light scattered through the whole layer comes out of every cloud, so it reads bright,
                // not as grey lumps (and it's what lights the ground under it, Clouds.cs).
                L += haze * _GOGlow * _GOOvercast * lerp(1.0, 0.75, low) * (1.0 - 0.75 * _GOStorm);   // storm clouds stay dark
                // Rain and storm clouds read wet: a cool blue-grey, a little in rain, fully in a thunderstorm.
                L *= lerp(float3(1, 1, 1), _GOWetTint.rgb, saturate(_GOStorm * 1.4));
                float far = 1 - exp(-t * scale / (_GOAerial * lerp(1.0, 0.3, _GOHaze * (1 - 0.6 * _GOStorm))) * 0.693);
                L = lerp(L, haze, far);
                return float4(ToScreen(L), alpha * _CloudFade);
            }

            float4 frag(v2f i) : SV_Target { float tOpaque; return CloudColour(i, false, tOpaque); }

            // The cloud buffer, nearest cloud first: real depths (a far range that reaches the clouds), not pinned.
            v2f vertBuffer(float4 v : POSITION)
            {
                v2f o;
                float4 w = mul(unity_ObjectToWorld, v);
                o.world = w.xyz;
                o.pos = mul(_GOViewProj, w);
                return o;
            }

            float4 fragNear(v2f i) : SV_Target { float tOpaque; return CloudColour(i, true, tOpaque); }

            // Occluders: the clouds' solid cores as low-poly spheres (all corners on the sphere, so inside it), depth only.
            // Drawn first into the cloud buffer; a cloud whose box starts behind one at a pixel is then skipped by the early
            // depth test, before its march. _GOOccluders: world centre and radius, one per instance.
            float4 _GOOccluders[1023];
            #define GO_STACKS 6
            #define GO_SLICES 10
            float4 vertOccluder(uint vid : SV_VertexID, uint iid : SV_InstanceID) : SV_POSITION
            {
                uint quad = vid / 6, corner = vid % 6;
                uint2 c = corner == 0 ? uint2(0, 0) : corner == 1 ? uint2(1, 0) : corner == 2 ? uint2(1, 1)
                        : corner == 3 ? uint2(0, 0) : corner == 4 ? uint2(1, 1) : uint2(0, 1);
                float th = UNITY_PI * (quad / GO_SLICES + c.y) / GO_STACKS;
                float ph = 2 * UNITY_PI * (quad % GO_SLICES + c.x) / GO_SLICES;
                float4 sph = _GOOccluders[iid];
                float3 w = sph.xyz + sph.w * float3(sin(th) * cos(ph), cos(th), sin(th) * sin(ph));
                return mul(_GOViewProj, float4(w, 1));
            }
            float4 fragOccluder() : SV_Target { return 0; }
            ENDCG

        // 0: straight onto the screen (full size), farthest cloud first. Both faces, the near one discarded in the fragment:
        // drawn into a texture the picture is flipped on D3D, which swaps what counts as a front face.
        Pass
        {
            Cull Off ZWrite Off ZTest [_GOZTest]
            // Colour over what's there; coverage adds up in alpha.
            Blend SrcAlpha OneMinusSrcAlpha, One OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 4.0
            ENDCG
        }

        // 1: into the mod's cloud buffer (Half, Quarter), farthest first, real depths, the near face drawn and depth-tested
        // against the occluders (2): clouds hidden behind another's core are skipped.
        Pass
        {
            Cull Off ZWrite Off ZTest LEqual
            Blend [_GOSrcBlend] [_GODstBlend], [_GOSrcBlendA] [_GODstBlendA]
            CGPROGRAM
            #pragma vertex vertBuffer
            #pragma fragment fragNear
            #pragma target 4.0
            ENDCG
        }

        // 2: the occluders, depth only.
        Pass
        {
            Cull Off ZWrite On ZTest LEqual ColorMask 0
            CGPROGRAM
            #pragma vertex vertOccluder
            #pragma fragment fragOccluder
            #pragma target 4.0
            ENDCG
        }
    }
}
