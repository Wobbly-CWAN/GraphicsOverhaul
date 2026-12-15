// Snow built up as geometry (Snow.cs, the shells; the owner: "a snow buildup shader that actually creates a snow geometry on
// top would look significantly better", "raised surfaces and more complex geometry like fences, houses make it obvious it's
// fake", "build it universally"). Nearby meshes are drawn again (CommandBuffer.DrawRenderer at AfterGBuffer) through a
// geometry shader that turns each up-facing triangle into a short prism of snow: its top raised by the snow's depth there,
// three sides leaning out a little at the bottom (a soft lip). The depth is the cover times how up-facing the face is, times
// how open to the sky each corner is (the precipitation's height map, bilinear, with the slope slack the screen-space snow
// uses), fading out toward the reach. Written into the G-buffer as the game's own surfaces are: RT0 diffuse (albedo x 0.7791,
// the gamma dielectric) with occlusion 1, RT1 the constant specular 0.2209 and the snow's smoothness, RT2 the normal, RT3 the
// ambient as the G-buffer pass writes it (diffuse x G(SH(n))), so the lights, the compose passes and the screen-space snow's
// bumps treat it as any surface. The stencil's non-background bit is set so the lights reach shells drawn over the sky.
Shader "Hidden/GraphicsOverhaul/SnowShell"
{
    SubShader
    {
        Pass
        {
            Cull Off
            ZWrite On
            ZTest LEqual
            Offset -1, -1
            Stencil { Ref 128 WriteMask 128 Comp Always Pass Replace }
            CGPROGRAM
            #pragma vertex vert
            #pragma geometry geom
            #pragma fragment frag
            #pragma target 5.0
            #include "UnityCG.cginc"

            sampler2D _GOSnowHeight;
            float4 _GOSnowMap;          // the height map's box: xy low corner (x, z), z size, w 1 when there is one
            float _GOSnowMapTexel;
            float4 _GOShell;            // x depth at full (m), y the cover (0 to 1), z the reach (m), w the lip (share of the depth)
            float4 _GOShellLook;        // rgb albedo (gamma), a smoothness
            float4 _GOSHAr, _GOSHAg, _GOSHAb, _GOSHBr, _GOSHBg, _GOSHBb, _GOSHC;

            float Top(float2 xz)
            {
                float2 uv = (xz - _GOSnowMap.xy) / _GOSnowMap.z;
                if (_GOSnowMap.w < 0.5 || any(uv <= 0) || any(uv >= 1)) return -1e4;
                float res = _GOSnowMap.z / max(1e-3, _GOSnowMapTexel);
                float2 t = uv * res - 0.5, i0 = floor(t), f = t - i0;
                float2 c = (i0 + 0.5) / res; float d = 1 / res;
                float h00 = max(tex2Dlod(_GOSnowHeight, float4(c, 0, 0)).r - 20000, -1000);
                float h10 = max(tex2Dlod(_GOSnowHeight, float4(c + float2(d, 0), 0, 0)).r - 20000, -1000);
                float h01 = max(tex2Dlod(_GOSnowHeight, float4(c + float2(0, d), 0, 0)).r - 20000, -1000);
                float h11 = max(tex2Dlod(_GOSnowHeight, float4(c + float2(d, d), 0, 0)).r - 20000, -1000);
                return lerp(lerp(h00, h10, f.x), lerp(h01, h11, f.x), f.y);
            }
            float Open(float3 w, float ny)
            {
                float2 uv = (w.xz - _GOSnowMap.xy) / _GOSnowMap.z;
                if (_GOSnowMap.w < 0.5) return 0;                       // no map: nothing (the safe side)
                if (any(uv <= 0) || any(uv >= 1)) return 1;             // past the map: outdoors
                float slack = 0.15 + 0.5 * _GOSnowMapTexel * min(4, sqrt(saturate(1 - ny * ny)) / max(0.2, ny));
                return saturate((w.y - Top(w.xz) + slack) / 0.25);
            }
            float3 SH(float3 n)
            {
                float4 n4 = float4(n, 1);
                float3 r = float3(dot(_GOSHAr, n4), dot(_GOSHAg, n4), dot(_GOSHAb, n4));
                float4 vB = n.xyzz * n.yzzx;
                r += float3(dot(_GOSHBr, vB), dot(_GOSHBg, vB), dot(_GOSHBb, vB));
                r += _GOSHC.rgb * (n.x * n.x - n.y * n.y);
                return r;
            }
            float3 G(float3 x) { return max(1.055 * pow(max(x, 0), 0.416666667) - 0.055, 0); }
            float Hash(float2 p) { p = frac(p * float2(123.34, 456.21)); p += dot(p, p + 45.32); return frac(p.x * p.y); }
            float Swell(float2 xz)   // the cap's thickness varies: value noise, about 2 m across
            {
                float2 q = xz * 0.5, i = floor(q), f = q - i;
                f = f * f * (3 - 2 * f);
                return lerp(lerp(Hash(i), Hash(i + float2(1, 0)), f.x), lerp(Hash(i + float2(0, 1)), Hash(i + float2(1, 1)), f.x), f.y);
            }

            struct appdata { float4 vertex : POSITION; float3 normal : NORMAL; };
            struct v2g { float3 w : TEXCOORD0; float3 n : TEXCOORD1; };
            struct g2f { float4 pos : SV_POSITION; float3 n : TEXCOORD0; float open : TEXCOORD1; };

            v2g vert(appdata v)
            {
                v2g o;
                o.w = mul(unity_ObjectToWorld, v.vertex).xyz;
                o.n = UnityObjectToWorldNormal(v.normal);
                return o;
            }

            g2f Out(float3 w, float3 n, float open)
            {
                g2f o;
                o.pos = mul(UNITY_MATRIX_VP, float4(w, 1));
                o.n = n;
                o.open = open;
                return o;
            }

            [maxvertexcount(15)]
            void geom(triangle v2g i[3], inout TriangleStream<g2f> s)
            {
                float3 p0 = i[0].w, p1 = i[1].w, p2 = i[2].w;
                float3 nf = cross(p1 - p0, p2 - p0);
                float len = length(nf);
                if (len < 1e-8) return;
                nf /= len;
                if (dot(nf, i[0].n + i[1].n + i[2].n) < 0) nf = -nf;   // outward by the mesh's own normals
                float up = smoothstep(0.35, 0.75, nf.y);
                if (up <= 0) return;
                float3 ctr = (p0 + p1 + p2) / 3;
                float dist = distance(ctr, _WorldSpaceCameraPos);
                float fade = 1 - smoothstep(0.7 * _GOShell.z, _GOShell.z, dist);
                float base = _GOShell.x * _GOShell.y * up * fade;
                if (base < 0.004) return;
                float3 p[3] = { p0, p1, p2 };
                float o[3], t[3];
                [unroll] for (int k = 0; k < 3; k++) { o[k] = Open(p[k], nf.y); t[k] = base * o[k] * (0.55 + 0.9 * Swell(p[k].xz)); }
                if (max(o[0], max(o[1], o[2])) < 0.5) return;
                float3 nTop = normalize(lerp(nf, float3(0, 1, 0), 0.6));
                float3 lift = float3(0, 1, 0);
                // The top.
                [unroll] for (int a = 0; a < 3; a++) s.Append(Out(p[a] + lift * t[a], nTop, o[a]));
                s.RestartStrip();
                // The sides: from the top edge down to the surface, the bottom pushed out a little (a soft lip).
                [unroll] for (int e = 0; e < 3; e++)
                {
                    int a = e, b = (e + 1) % 3;
                    float3 edge = p[b] - p[a];
                    float3 outw = normalize(cross(edge, nf));
                    if (dot(outw, (p[a] + p[b]) * 0.5 - ctr) < 0) outw = -outw;
                    float3 nSide = normalize(outw * 0.8 + float3(0, 0.6, 0));
                    float3 la = outw * (_GOShell.w * t[a]), lb = outw * (_GOShell.w * t[b]);
                    s.Append(Out(p[a] + lift * t[a], nSide, o[a]));
                    s.Append(Out(p[b] + lift * t[b], nSide, o[b]));
                    s.Append(Out(p[a] + la, nSide, o[a]));
                    s.Append(Out(p[b] + lb, nSide, o[b]));
                    s.RestartStrip();
                }
            }

            struct gbuf { float4 g0 : SV_Target0; float4 g1 : SV_Target1; float4 g2 : SV_Target2; float4 g3 : SV_Target3; };
            gbuf frag(g2f i)
            {
                clip(i.open - 0.5);
                float3 n = normalize(i.n);
                float3 diff = _GOShellLook.rgb * 0.7791;
                gbuf o;
                o.g0 = float4(diff, 1);
                o.g1 = float4(0.2209, 0.2209, 0.2209, _GOShellLook.a);
                o.g2 = float4(n * 0.5 + 0.5, 1);
                o.g3 = float4(diff * G(max(0, SH(n))), 1);
                return o;
            }
            ENDCG
        }
    }
}
