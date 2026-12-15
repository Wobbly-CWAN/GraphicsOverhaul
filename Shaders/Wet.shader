// Ground wetness in rain (Wetness.cs; lighting plan step 4, brought forward by the owner: "what really sells it is the ground
// wetness and ground hitting effect"). At BeforeReflections, before the AO compose, so the reflections pass and every light
// see the wet surface, and the compose's ambient maths stays exact. Per camera, full-screen triangles, no viewport (T1).
//   Pass 0, the mask (into a per-camera RGBA8): r the albedo's factor (gamma-encoded), g the smoothness raised to (blended:
//   s' = g + s (1 - g)), b the puddle's share (its normal goes up), a 1 on geometry. Where rain reaches: the precipitation's
//   height map (a surface at its top is open to the sky; a wall is wet if the point a little out from it is); past the map,
//   every outdoor surface. Wet: porous (rough) surfaces darken, all get glossier; puddles on flat open ground once the level
//   passes a threshold, in a slow noise, darker and nearly mirror-smooth.
//   Pass 1, into RT3: the ambient the G-buffer pass wrote follows the darker albedo: RT3 += (f - 1) x diffuse x matOcc x
//   G(SH(n)), the same term the compose takes out (AoCompose pass 0, Linear pass 0), so both stay exact.
//   Pass 2, into RT0: x f (multiply). Pass 3, into RT1's alpha: the smoothness. Pass 4, into RT2: the puddles' normals up.
//   Debug (the self-test's): the mask's b and a hold frac(world x) and frac(world y) of the reconstructed position.
Shader "Hidden/GraphicsOverhaul/Wet"
{
    SubShader
    {
        ZTest Always ZWrite Off Cull Off

        CGINCLUDE
        #include "UnityCG.cginc"
        Texture2D<float4> _GOWetMask;
        struct v2f { float4 pos : SV_POSITION; };
        v2f vert(uint id : SV_VertexID)
        {
            v2f o;
            float2 uv = float2((id << 1) & 2, id & 2);
            o.pos = float4(uv * 2 - 1, 0.5, 1);
            return o;
        }
        ENDCG

        // 0: the mask
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            Texture2D<float> _GOWetDepth;     // ResolvedDepth
            Texture2D<float4> _GOGBuf1;       // RT1: specular, smoothness
            Texture2D<float4> _GOGBuf2;       // RT2: world normal x 0.5 + 0.5
            sampler2D _GOWetHeight;           // the precipitation's height map (height + 20000; 0 nothing)
            float4 _GOWetMap;                 // xy the map's low corner (world x, z), z its size, w 1 when there is one
            float _GOWetMapTexel;             // its texel (m)
            float4 _GOWetCam;                 // xyz the camera's position, w 1 reversed Z
            float4 _GOWetRight, _GOWetUp, _GOWetFwd;   // the camera's axes; w of right tan(half fov x), of up tan(half fov y)
            float4 _GOWetClip;                // x near, y far, z width, w height (pixels)
            float _GOWetRow0Up;               // 1: row 0 is the top of the view, -1 the bottom (the self-test finds which)
            float4 _GOWetLevel;               // x the camera's wetness (0 to 1), y the porous albedo's factor at full (linear), z the wet smoothness, w the puddles' smoothness
            float4 _GOWetPuddle;              // x the level puddles start at, y their noise scale (1/m), z the share of flat open ground they cover at full, w debug (1)

            float Hash(float2 p) { return frac(sin(dot(p, float2(127.1, 311.7))) * 43758.5453); }
            float Noise(float2 p)
            {
                float2 i = floor(p), f = frac(p);
                f = f * f * (3 - 2 * f);
                return lerp(lerp(Hash(i), Hash(i + float2(1, 0)), f.x), lerp(Hash(i + float2(0, 1)), Hash(i + float2(1, 1)), f.x), f.y);
            }
            // The map's top, bilinear between texel centres (a point read stair-stepped on slopes). Nothing drawn reads -1000.
            float Top(float2 xz)
            {
                if (_GOWetMap.w < 0.5) return -1e4;
                float2 uv = (xz - _GOWetMap.xy) / _GOWetMap.z;
                if (any(uv <= 0) || any(uv >= 1)) return -1e4;
                float res = _GOWetMap.z / max(1e-3, _GOWetMapTexel);
                float2 t = uv * res - 0.5, i0 = floor(t), f = t - i0;
                float2 c = (i0 + 0.5) / res; float d = 1 / res;
                float h00 = max(tex2Dlod(_GOWetHeight, float4(c, 0, 0)).r - 20000, -1000);
                float h10 = max(tex2Dlod(_GOWetHeight, float4(c + float2(d, 0), 0, 0)).r - 20000, -1000);
                float h01 = max(tex2Dlod(_GOWetHeight, float4(c + float2(0, d), 0, 0)).r - 20000, -1000);
                float h11 = max(tex2Dlod(_GOWetHeight, float4(c + float2(d, d), 0, 0)).r - 20000, -1000);
                return lerp(lerp(h00, h10, f.x), lerp(h01, h11, f.x), f.y);
            }
            float Slack(float ny) { return 0.15 + 0.5 * _GOWetMapTexel * min(4, sqrt(saturate(1 - ny * ny)) / max(0.2, ny)); }
            bool InMap(float2 xz)
            {
                float2 uv = (xz - _GOWetMap.xy) / _GOWetMap.z;
                return _GOWetMap.w > 0.5 && all(uv > 0) && all(uv < 1);
            }

            float4 frag(v2f i) : SV_Target
            {
                int2 p = int2(i.pos.xy);
                float raw = _GOWetDepth.Load(int3(p, 0));
                bool rev = _GOWetCam.w > 0.5;
                if (rev ? raw <= 0 : raw >= 1) return float4(1, 0, 0, 0);   // the background
                float n = _GOWetClip.x, f = _GOWetClip.y;
                float z = rev ? n * f / (raw * (f - n) + n) : n * f / (f - raw * (f - n));
                float vx = (2 * (p.x + 0.5) / _GOWetClip.z - 1) * _GOWetRight.w;
                float vy = _GOWetRow0Up * (1 - 2 * (p.y + 0.5) / _GOWetClip.w) * _GOWetUp.w;
                float3 w = _GOWetCam.xyz + z * (_GOWetFwd.xyz + vx * _GOWetRight.xyz + vy * _GOWetUp.xyz);
                float3 nrm = normalize(_GOGBuf2.Load(int3(p, 0)).xyz * 2 - 1);
                float smooth = _GOGBuf1.Load(int3(p, 0)).a;

                // Where rain reaches: up-facing at the map's top; a wall if the point 0.6 m out from it is open above.
                float up = saturate(nrm.y * 2.5);
                float open;
                if (InMap(w.xz))
                {
                    float topHere = Top(w.xz);
                    float topOut = Top(w.xz + nrm.xz * 0.6);
                    float openUp = saturate((w.y - topHere + Slack(nrm.y)) / 0.25);
                    float openOut = saturate((w.y - topOut + 0.35) / 0.25);
                    open = lerp(openOut * 0.6, openUp, up);
                }
                else open = _GOWetMap.w > 0.5 ? lerp(0.6, 1, up) : 0;   // past the map: outdoors; no map at all: nothing (safe)
                float wet = _GOWetLevel.x * open * saturate(nrm.y + 1.2);   // undersides stay dry
                // Puddles: flat open ground, a slow noise above a threshold that falls as the level rises.
                float flat = saturate((nrm.y - 0.95) / 0.03);
                float t = lerp(1.05, 1 - _GOWetPuddle.z, saturate((_GOWetLevel.x - _GOWetPuddle.x) / max(1e-3, 1 - _GOWetPuddle.x)));
                float nz = 0.65 * Noise(w.xz * _GOWetPuddle.y) + 0.35 * Noise(w.xz * _GOWetPuddle.y * 2.7 + 17.3);
                float pud = flat * open * smoothstep(t, t + 0.06, nz);
                float porous = saturate(1 - 1.5 * smooth);
                float fl = lerp(1, _GOWetLevel.y, wet * porous) * lerp(1, 0.75, pud);
                float g = max(wet * _GOWetLevel.z, pud * _GOWetLevel.w);
                float4 o = float4(pow(fl, 1.0 / 2.2), g, pud, 1);
                if (_GOWetPuddle.w > 0.5) o.ba = frac(float2(w.x, w.y));
                return o;
            }
            ENDCG
        }

        // 1: the ambient in RT3 follows the darker albedo
        Pass
        {
            Blend One One
            ColorMask RGB
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            Texture2D<float4> _GOGBuf0;
            Texture2D<float4> _GOGBuf2;
            float4 _GOSHAr, _GOSHAg, _GOSHAb, _GOSHBr, _GOSHBg, _GOSHBb, _GOSHC;
            float3 SH(float3 n)
            {
                float4 n4 = float4(n, 1);
                float3 r;
                r.r = dot(_GOSHAr, n4);
                r.g = dot(_GOSHAg, n4);
                r.b = dot(_GOSHAb, n4);
                float4 vB = n.xyzz * n.yzzx;
                r.r += dot(_GOSHBr, vB);
                r.g += dot(_GOSHBg, vB);
                r.b += dot(_GOSHBb, vB);
                r += _GOSHC.rgb * (n.x * n.x - n.y * n.y);
                return r;
            }
            float3 G(float3 x) { return max(1.055 * pow(max(x, 0), 0.416666667) - 0.055, 0); }
            float4 frag(v2f i) : SV_Target
            {
                int2 p = int2(i.pos.xy);
                float4 m = _GOWetMask.Load(int3(p, 0));
                if (m.a < 0.5) return 0;
                float4 g0 = _GOGBuf0.Load(int3(p, 0));
                float3 n = _GOGBuf2.Load(int3(p, 0)).xyz * 2 - 1;   // un-normalised, as the compose evaluates it
                return float4(g0.rgb * g0.a * (m.r - 1) * G(max(0, SH(n))), 0);
            }
            ENDCG
        }

        // 2: RT0 x the albedo's factor
        Pass
        {
            Blend DstColor Zero
            ColorMask RGB
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            float4 frag(v2f i) : SV_Target
            {
                float4 m = _GOWetMask.Load(int3(int2(i.pos.xy), 0));
                return float4(m.a > 0.5 ? m.rrr : 1, 1);
            }
            ENDCG
        }

        // 3: RT1's smoothness raised: s' = g + s (1 - g)
        Pass
        {
            Blend One OneMinusSrcAlpha
            ColorMask A
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            float4 frag(v2f i) : SV_Target
            {
                float4 m = _GOWetMask.Load(int3(int2(i.pos.xy), 0));
                float g = m.a > 0.5 ? m.g : 0;
                return float4(0, 0, 0, g);
            }
            ENDCG
        }

        // 4: RT2's normal toward up in puddles
        Pass
        {
            Blend SrcAlpha OneMinusSrcAlpha
            ColorMask RGB
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            float4 frag(v2f i) : SV_Target
            {
                float4 m = _GOWetMask.Load(int3(int2(i.pos.xy), 0));
                return float4(0.5, 1, 0.5, m.a > 0.5 ? m.b : 0);
            }
            ENDCG
        }
    }
}
