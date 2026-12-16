// Snow built up as geometry (Snow.cs, the shells; the owner: "a snow buildup shader that actually creates a snow geometry on
// top would look significantly better", "raised surfaces and more complex geometry like fences, houses make it obvious it's
// fake", "build it universally"). Nearby meshes are drawn again (CommandBuffer.DrawRenderer at AfterGBuffer) through a
// geometry shader that turns each up-facing triangle into a short prism of snow: its top raised by the snow's depth there,
// its three sides a rounded edge bulging out over it (a half round, the lip's share of the depth out). The depth is the cover times how up-facing the face is, times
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
            #include "Accumulation.cginc"   // and Occlusion.cginc

            float4 _GOShell;            // x depth at full (m), y the cover (0 to 1), z the reach (m), w the lip (share of the depth)
            float4 _GOShellLook;        // rgb albedo (gamma), a smoothness
            sampler2D _GOSnowGameTex;   // the game's own snow, as the fresh snow takes it (Snow.shader's GameSnow)
            float4 _GOSnowGameMap, _GOSnowGameRes;
            float4 _GOSHAr, _GOSHAg, _GOSHAb, _GOSHBr, _GOSHBg, _GOSHBb, _GOSHC;

            float4 _GOShellAcc;         // x 1: the cover per corner from the ground's memory (then _GOShell.y is 1), y a snowy place's base cover
            sampler2D _GOSnowRoads;     // the road map (Snow.shader pass 15, drawn earlier in this buffer): no shells on a lane (F16)
            float4 _GOSnowRoadBox;
            // A lane's share at a point at height y (Snow.shader's RoadAt).
            float Lane(float3 w)
            {
                float2 uv = (w.xz - _GOSnowRoadBox.xy) / _GOSnowRoadBox.z;
                if (_GOSnowRoadBox.z <= 0 || any(uv <= 0) || any(uv >= 1)) return 0;
                float4 m = tex2Dlod(_GOSnowRoads, float4(uv, 0, 0));
                if (m.r <= 0) return 0;
                return m.r * (1 - saturate((abs(w.y - (m.b / max(m.r, 1e-3) - 1000)) - 0.6) / 0.4));
            }
            // Where the sky reaches and snow lies; with the ground's memory, x what built up there (the snowy place's base at least).
            float Open(float3 w, float ny)
            {
                float k = GO_KindAt(w.xz).x;
                if (_GOShellAcc.x > 0.5 && GO_AccReady()) k = max(GO_AccLook(w).snow, _GOShellAcc.y * k);
                return GO_Open(w, ny) * k;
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
            struct g2f { float4 pos : SV_POSITION; float3 n : TEXCOORD0; float open : TEXCOORD1; float3 w : TEXCOORD2; };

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
                o.w = w;
                return o;
            }

            #define GO_SHELL_BANDS 4
            [maxvertexcount(3 + 3 * 2 * (GO_SHELL_BANDS + 1))]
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
                [unroll] for (int k = 0; k < 3; k++) { o[k] = Open(p[k], nf.y); t[k] = base * o[k] * (0.55 + 0.9 * Swell(p[k].xz)) * (1 - Lane(p[k])); }
                if (max(o[0], max(o[1], o[2])) < 0.5) return;
                // Small, faceted tops (a bin's lid: snowlook-a6-win) took a slab as deep as a roof's on triangles a few cm across,
                // and each sloped facet's rounded side bulged out over its lower neighbour: white teeth round the lid. A slab is
                // at most 0.3 of its triangle's shortest edge deep, and only near-flat faces get the rounded overhang.
                float emin = min(length(p1 - p0), min(length(p2 - p1), length(p0 - p2)));
                [unroll] for (int k2 = 0; k2 < 3; k2++) t[k2] = min(t[k2], 0.3 * emin);
                float lipK = _GOShell.w * smoothstep(0.88, 0.98, nf.y);
                float3 nTop = normalize(lerp(nf, float3(0, 1, 0), 0.6));
                float3 lift = float3(0, 1, 0);
                // The top.
                [unroll] for (int a = 0; a < 3; a++) s.Append(Out(p[a] + lift * t[a], nTop, o[a]));
                s.RestartStrip();
                // The sides: a rounded edge (the owner, 2026-12-16: thick, rounded slabs on roofs and tops, not a flat offset),
                // from the top edge out over the edge and back under to the surface, a half round in GO_SHELL_BANDS bands: at
                // angle f from the top, up t (1 + cos f) / 2 and out lip x t x sin f, its normal turning from the top's through
                // outward to down. Inside a mesh's top a side sits under its neighbour's top; it shows where the top ends.
                [unroll] for (int e = 0; e < 3; e++)
                {
                    int a = e, b = (e + 1) % 3;
                    float3 edge = p[b] - p[a];
                    float3 outw = normalize(cross(edge, nf));
                    if (dot(outw, (p[a] + p[b]) * 0.5 - ctr) < 0) outw = -outw;
                    [unroll] for (int j = 0; j <= GO_SHELL_BANDS; j++)
                    {
                        float f = 3.14159265 * j / GO_SHELL_BANDS, sf = sin(f), cf = cos(f);
                        float3 nb = j == 0 ? nTop : normalize(outw * (0.5 * sf) + float3(0, max(lipK, 0.05) * cf, 0));
                        s.Append(Out(p[a] + lift * (t[a] * 0.5 * (1 + cf)) + outw * (lipK * t[a] * sf), nb, o[a]));
                        s.Append(Out(p[b] + lift * (t[b] * 0.5 * (1 + cf)) + outw * (lipK * t[b] * sf), nb, o[b]));
                    }
                    s.RestartStrip();
                }
            }

            struct gbuf { float4 g0 : SV_Target0; float4 g1 : SV_Target1; float4 g2 : SV_Target2; float4 g3 : SV_Target3; };
            gbuf frag(g2f i)
            {
                clip(i.open - 0.5);
                float3 n = normalize(i.n);
                // The game's own snow (F11), its texture's mip from a pixel's size here.
                float3 alb = _GOShellLook.rgb;
                if (_GOSnowGameMap.x > 0)
                {
                    float foot = max(length(ddx(i.w)), length(ddy(i.w)));
                    float3 t = tex2Dlod(_GOSnowGameTex, float4(i.w.xz * _GOSnowGameMap.xy + _GOSnowGameMap.zw, 0, max(0, log2(max(foot, 1e-4)) + _GOSnowGameRes.x))).rgb;
                    alb = lerp(alb, t, smoothstep(0.3, 0.6, n.y));   // the sides the mean: mapped from above they'd streak
                }
                float3 diff = alb * 0.7791;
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
