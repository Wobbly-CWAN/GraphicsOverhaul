// The lighting plan's step 1g, option (B), first form (strategy.md): the deferred surfaces lit in linear light, encoded
// back for the rest of the frame. The frame stays the game's gamma frame everywhere else (the sky, water, clouds, fog and
// forward objects draw after the encode, as today). Per camera, only where the mod's lighting runs outdoors.
//   Pass 0, the compose, at BeforeReflections (in the AO feature's buffer, in place of its gamma pass 0), from a copy of the
//   camera target (RT3). It takes out the ambient the G-buffer pass wrote (diffuse x matOcc x G(SH(n)), with the SH's L2 band
//   out of the game's probe so per-vertex and per-pixel agree: run light-g0), which leaves the emission, then writes RT3 as
//   linear, pre-exposed light:
//     albedo x (1 - F0) x matOcc x AO x the sky's light (SHlin(n) x the height field's visibility, SkyVis.cginc) + emission
//   The albedo comes back from RT0 / (1 - max RT1) (RT0 holds albedo x the gamma dielectric's 0.7791), then pow 2.2; F0 is
//   RT1 decoded from sRGB (the gamma dielectric 0.2209 is 0.04). SHlin is the sky's light in the curve's units (a white card
//   under irradiance E shows (1 - exp(-x))^(1/2.2) with x = E/pi x exposure, 1b's construction). The emission, first form:
//   the linear light whose encode is the game's emission colour (its look kept when alone; physical units come later).
//   Step 3a: above white (an HDR emitter, the game's colour x a multiplier), the colour's chroma e / max(e) takes the
//   inverse and the multiplier max(e) scales it, linear (x its power, 1), so the hue in the buffer stays as the multiplier
//   grows and it's continuous at white; then x the emission's scale (1, the game's look).
//   Under cover (the height field's open share below 1) the sky's light is the interior and tunnel probes' (Interior.cginc,
//   step 6: the sky seen through the openings and its bounce, relit each frame) where they cover the point; and the same
//   read writes, per pixel, what the reflections pass needs (DeferredReflections.shader): the open share (the sky cube's
//   share) and the room's own light along the reflected ray where the roof hides the sky, into a texture bound as UAV 1.
//   Pass 1, the encode, at AfterLighting: x to (1 - exp(-x))^(1/2.2), 1b's white-card curve, per pixel (no tail above
//   white yet: bloom comes with it).
// Both mask by the depth (the background, drawn after AfterLighting, holds the last frame there: written back untouched;
// stencil 128 works too, Unity's _StencilNonBackground isn't set on 1.1: run light-g0-wb). Full-screen triangle, no
// viewport: in split-screen each camera's targets are its own size from 0,0 (T1).
Shader "Hidden/GraphicsOverhaul/Linear"
{
    SubShader
    {
        ZTest Always ZWrite Off Cull Off

        CGINCLUDE
        #include "UnityCG.cginc"
        #include "GoTail.cginc"

        Texture2D<float4> _GOLinSrc;    // the camera target's copy
        Texture2D<float> _GOLinDepth;   // ResolvedDepth (0 on the background, reversed Z)
        float4 _GOLinParams;            // x lamp scale, y debug flags (1: no specular), z the albedo's white limit (linear), w 1: write back untouched (the self-test's identity)
        float4 _GOLinLights;            // x the other lights' falloff, y the probe (DeferredShading), z 1: raw, the encode leaves the linear light (the self-test reads it)
        float4 _GOLinEmit;              // x the emission's scale, y the HDR multiplier's power, z the chroma's white clamp (0.98)

        struct v2f { float4 pos : SV_POSITION; };

        v2f vert(uint id : SV_VertexID)
        {
            v2f o;
            float2 uv = float2((id << 1) & 2, id & 2);
            o.pos = float4(uv * 2 - 1, 0.5, 1);
            return o;
        }

        bool Geometry(int2 p) { return _GOLinDepth.Load(int3(p, 0)) > 0; }
        ENDCG

        // 0: the compose
        Pass
        {
            ColorMask RGBA
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0

            Texture2D<float4> _GOGBuf0;     // RT0: diffuse colour, material occlusion
            Texture2D<float4> _GOGBuf1;     // RT1: specular colour, smoothness
            Texture2D<float4> _GOGBuf2;     // RT2: world normal x 0.5 + 0.5
            Texture2D<uint> _GOAo;          // XeGTAO's final term: visibility x 255
            float _GOAoStrength, _GOAoForce;
            #include "SkyVis.cginc"         // the sky's visibility from the height field (step 2a)
            #include "Interior.cginc"       // the interior and tunnel probes (step 6)
            RWTexture2D<float4> _GOISpec : register(u1);   // the reflections' per pixel values (rgb the room's light along R, a the sky's share)
            float4 _GOSHAr, _GOSHAg, _GOSHAb, _GOSHBr, _GOSHBg, _GOSHBb, _GOSHC;                       // the game's probe (what the G-buffer pass saw)
            float4 _GOLinSHAr, _GOLinSHAg, _GOLinSHAb, _GOLinSHBr, _GOLinSHBg, _GOLinSHBb, _GOLinSHC;  // the sky's light, linear, pre-exposed

            float3 SH(float3 n, float4 ar, float4 ag, float4 ab, float4 br, float4 bg, float4 bb, float4 c)
            {
                float4 n4 = float4(n, 1);
                float3 r = float3(dot(ar, n4), dot(ag, n4), dot(ab, n4));
                float4 vB = n.xyzz * n.yzzx;
                r += float3(dot(br, vB), dot(bg, vB), dot(bb, vB));
                r += c.rgb * (n.x * n.x - n.y * n.y);
                return r;
            }

            float3 G(float3 x) { return max(1.055 * pow(max(x, 0), 0.416666667) - 0.055, 0); }
            float3 FromSrgb(float3 c) { c = saturate(c); return c <= 0.04045 ? c / 12.92 : pow((c + 0.055) / 1.055, 2.4); }
            float Max3(float3 c) { return max(c.r, max(c.g, c.b)); }

            float Ao(int2 p)
            {
                if (_GOAoForce >= 0) return _GOAoForce;
                float v = min(1.0, _GOAo.Load(int3(p, 0)) / 255.0);
                return lerp(1.0, v, _GOAoStrength);
            }

            float4 frag(v2f i) : SV_Target
            {
                int2 p = int2(i.pos.xy);
                float4 src = _GOLinSrc.Load(int3(p, 0));
                if (!Geometry(p) || _GOLinParams.w > 0.5)
                {
                    if (_GOIOn.w > 0.5) _GOISpec[p] = float4(0, 0, 0, 1);   // the reflections as they were
                    return src;
                }
                float4 g0 = _GOGBuf0.Load(int3(p, 0));
                float4 g1 = _GOGBuf1.Load(int3(p, 0));
                float3 nRaw = _GOGBuf2.Load(int3(p, 0)).xyz * 2 - 1;   // as the game's shaders evaluate it (un-normalised)

                // What the G-buffer pass wrote for the ambient, out: the emission is left (within 0.001, run light-g0).
                float3 amb = g0.rgb * g0.a * G(max(0, SH(nRaw, _GOSHAr, _GOSHAg, _GOSHAb, _GOSHBr, _GOSHBg, _GOSHBb, _GOSHC)));
                float3 e = src.rgb - amb;
                e = e > 1.5 / 255.0 ? e : 0;   // the rounding of 8-bit RT0 and the half-float RT3

                // The surface, linear.
                float omrG = 1 - Max3(g1.rgb);
                float3 albedo = omrG > 0.02 ? g0.rgb / omrG : 0;
                albedo = min(pow(saturate(albedo), 2.2), _GOLinParams.z);
                float3 f0 = FromSrgb(g1.rgb);
                float3 n = normalize(nRaw);
                float3 sky = max(0, SH(n, _GOLinSHAr, _GOLinSHAg, _GOLinSHAb, _GOLinSHBr, _GOLinSHBg, _GOLinSHBb, _GOLinSHC));
                // The sky's light at this point (SkyVis.cginc): the height field's visibility x the sky; under cover, the interior
                // and tunnel probes' (below). The sky's share only, not the sun, the lamps or the emission.
                float vis, open;
                float raw = _GOLinDepth.Load(int3(p, 0));
                vis = GO_SkyVisPixel(p, raw, n, open);
                float openField = open;
                // Under cover, the probes' light where they reach (none far past their grid or where every probe is behind a
                // wall); where they cover the point they also judge how open it is (vis and open come back adjusted). The
                // reflections keep the sky cube's open share, and get the room's light where the probes reach.
                // GO_InteriorPixel is the whole read (gates and weight), shared with GO_AmbientPixel so a later pass (the SSGI)
                // takes out exactly this light.
                float3 E = 0;
                float3 rad[9], wI, toEye;
                float cov = GO_InteriorPixel(p, raw, n, vis, open, rad, wI, toEye);
                sky *= vis;
                float4 spec = float4(0, 0, 0, open);
                if (cov > 0)
                {
                    E = GO_IIrradiance(rad, n);
                    sky += cov * E;
                    spec.rgb = cov * GO_IMirror(rad, reflect(-toEye, n)) * _GOIRefl.x;
                }
                if (_GOIOn.w > 0.5) _GOISpec[p] = spec;
                if (_GOSkyVisOn.z > 2.5) return float4(open.xxx, src.a);      // the self-test's views: the open share
                if (_GOSkyVisOn.z > 1.5) return float4(openField.xxx, src.a); // as used, the field's own,
                if (_GOSkyVisOn.z > 0.5) return float4(vis.xxx, src.a);       // the visibility,
                if (_GOIOn.z > 4.5)                                           // GO_AmbientPixel's probe weight, red (0 at
                {                                                             // every pixel outdoors: the SSGI relies on it)
                    float visK;
                    GO_AmbientSH shK;
                    return float4(4 * GO_AmbientPixel(p, raw, n, visK, shK), 0, 0, src.a);
                }
                if (_GOIOn.z > 3.5)                                           // the same ambient as a later pass reads it
                {                                                             // (GO_AmbientPixel, the SSGI's): must match 3's
                    float visA;
                    GO_AmbientSH shA;
                    float kA = GO_AmbientPixel(p, raw, n, visA, shA);
                    float3 skyA = visA * max(0, SH(n, _GOLinSHAr, _GOLinSHAg, _GOLinSHAb, _GOLinSHBr, _GOLinSHBg, _GOLinSHBb, _GOLinSHC));
                    return float4(skyA + kA * max(0, GO_AmbientEval(shA, n)), src.a);
                }
                if (_GOIOn.z > 2.5) return float4(sky, src.a);                // the whole ambient on a white card,
                if (_GOIOn.z > 1.5) return float4(cov.xxx, src.a);            // the probes' coverage,
                if (_GOIOn.z > 0.5) return float4(cov * E, src.a);            // and their light alone (a white card's)
                float3 diffuse = albedo * (1 - Max3(f0)) * g0.a * Ao(p) * sky;

                // The emission: its look when alone kept (the encode's inverse) up to white; above, the chroma's inverse x the
                // multiplier (the clamp on the chroma only, so the inverse stays finite).
                float m = Max3(e);
                float3 em = -log(1 - pow(min(e / max(1, m), _GOLinEmit.z), 2.2));
                em *= pow(max(1, m), _GOLinEmit.y) * _GOLinEmit.x;
                return float4(min(diffuse + em, 60000), src.a);
            }
            ENDCG
        }

        // 1: the encode
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0

            float4 frag(v2f i) : SV_Target
            {
                int2 p = int2(i.pos.xy);
                float4 src = _GOLinSrc.Load(int3(p, 0));
                if (!Geometry(p) || _GOLinParams.w > 0.5 || _GOLinLights.z > 0.5) return src;
                float3 x = max(0, src.rgb);   // NaN to 0 as well
                return float4(pow(1 - exp(-x), 1.0 / 2.2) + GoTailAdd(x), src.a);   // the tail above the knee (GoTail.cginc)
            }
            ENDCG
        }
    }
}
