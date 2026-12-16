// Graphics Overhaul: the interior probes' capture (InteriorLight.cs; Interior.cginc has the design). The probes' faces sit in
// one atlas, 32 x 32 each; the feature draws each face's opaque meshes into its place with CommandBuffer.DrawRenderer and this
// material (no camera render: the cull is the feature's own, so the main thread pays only for the draws it records).
// The projection is this shader's own, not Unity's (no y flip to guess, no viewport): a face's clip space is mapped into its
// place in the atlas and clipped to it with clip distances, and the depth is written the way the platform's depth test reads
// it (reversed Z on D3D11). The material's albedo comes in as globals the feature sets before each draw (the game's shaders
// call their colour texture _MainTexture or _MainTex), so one material serves every mesh.
//   Pass 0, a face: target 0 albedo (linear) and the distance from the probe (negative where the face seen is a back face:
//     the probe is inside something); target 1 the normal, turned to face the probe.
//   Pass 1, a face's clear: a quad over its place at the far depth, nothing hit.
//   Pass 2, the sun's map: an orthographic view along the sun (or the moon), the distance along it.
Shader "Hidden/GraphicsOverhaul/InteriorCapture"
{
    SubShader
    {
        CGINCLUDE
        #include "UnityCG.cginc"

        float4 _GOICapOrigin;    // xyz the probe (or the sun map's centre), w the near plane
        float4 _GOICapF;         // the face's forward (xyz), w 1 with reversed Z
        float4 _GOICapR;         // its right; w the sun map's half side (m)
        float4 _GOICapU;         // its up; w the sun map's half depth (m)
        float4 _GOICapTile;      // the face's place in the atlas, in NDC: xy scale, zw offset
        sampler2D _GOIAlbedoTex; // the material's colour texture (white when it has none)
        float4 _GOIAlbedoST;     // its tiling and offset
        float4 _GOIAlbedoColor;  // its colour (white when it has none)
        float _GOICutoff;        // the alpha cut-off, < 0 for none

        struct v2f
        {
            float4 pos : SV_POSITION;
            float4 clip : SV_ClipDistance0;
            float3 world : TEXCOORD0;
            float3 normal : TEXCOORD1;
            float2 uv : TEXCOORD2;
        };

        v2f vertFace(float4 v : POSITION, float3 nrm : NORMAL, float2 uv : TEXCOORD0)
        {
            v2f o;
            float3 w = mul(unity_ObjectToWorld, v).xyz;
            float3 d = w - _GOICapOrigin.xyz;
            float vz = dot(d, _GOICapF.xyz), vx = dot(d, _GOICapR.xyz), vy = dot(d, _GOICapU.xyz);
            float near = _GOICapOrigin.w;
            // 90 degrees: x / z and y / z in -1 to 1. Reversed Z: near / z (1 at the near plane, toward 0 far away).
            float4 c = float4(vx, vy, _GOICapF.w > 0.5 ? near : vz - near, vz);
            o.clip = float4(c.w - c.x, c.w + c.x, c.w - c.y, c.w + c.y);
            c.xy = c.xy * _GOICapTile.xy + _GOICapTile.zw * c.w;
            o.pos = c;
            o.world = w;
            o.normal = UnityObjectToWorldNormal(nrm);
            o.uv = uv * _GOIAlbedoST.xy + _GOIAlbedoST.zw;
            return o;
        }

        struct fout { float4 a : SV_Target0; float4 n : SV_Target1; };

        fout fragFace(v2f i)
        {
            float4 t = tex2D(_GOIAlbedoTex, i.uv) * _GOIAlbedoColor;
            if (_GOICutoff >= 0) clip(t.a - _GOICutoff);
            float3 toP = _GOICapOrigin.xyz - i.world;
            float dist = length(toP);
            float3 n = normalize(i.normal);
            bool front = dot(n, toP) >= 0;
            n = front ? n : -n;
            fout o;
            o.a = float4(pow(saturate(t.rgb), 2.2), front ? max(dist, 1e-3) : -max(dist, 1e-3));
            o.n = float4(n * 0.5 + 0.5, 1);
            return o;
        }
        ENDCG

        // 0: a face
        Pass
        {
            ZWrite On ZTest LEqual Cull Off
            CGPROGRAM
            #pragma vertex vertFace
            #pragma fragment fragFace
            #pragma target 5.0
            ENDCG
        }

        // 1: a face's clear (a quad over its place at the far depth)
        Pass
        {
            ZWrite On ZTest Always Cull Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0

            struct v2q { float4 pos : SV_POSITION; };
            static const float2 Quad[6] = { float2(-1, -1), float2(1, -1), float2(-1, 1), float2(-1, 1), float2(1, -1), float2(1, 1) };

            v2q vert(uint id : SV_VertexID)   // 6 vertices: the face's square, two triangles
            {
                v2q o;
                float2 ndc = Quad[min(id, 5u)];
                o.pos = float4(ndc * _GOICapTile.xy + _GOICapTile.zw, _GOICapF.w > 0.5 ? 0 : 1, 1);
                return o;
            }

            fout frag(v2q i)
            {
                fout o;
                o.a = 0;
                o.n = float4(0.5, 0.5, 0.5, 0);
                return o;
            }
            ENDCG
        }

        // 2: the sun's map (orthographic along _GOICapF, the light's direction of travel)
        Pass
        {
            ZWrite On ZTest LEqual Cull Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0

            struct v2s { float4 pos : SV_POSITION; float depth : TEXCOORD0; float2 uv : TEXCOORD1; };

            v2s vert(float4 v : POSITION, float2 uv : TEXCOORD0)
            {
                v2s o;
                float3 w = mul(unity_ObjectToWorld, v).xyz;
                float3 d = w - _GOICapOrigin.xyz;
                float half_ = max(_GOICapR.w, 1e-3), dh = max(_GOICapU.w, 1e-3);
                float z = dot(d, _GOICapF.xyz);
                float t = saturate((z + dh) / (2 * dh));
                o.pos = float4(dot(d, _GOICapR.xyz) / half_, dot(d, _GOICapU.xyz) / half_, _GOICapF.w > 0.5 ? 1 - t : t, 1);
                o.depth = z;
                o.uv = uv * _GOIAlbedoST.xy + _GOIAlbedoST.zw;
                return o;
            }

            float4 frag(v2s i) : SV_Target
            {
                if (_GOICutoff >= 0) clip((tex2D(_GOIAlbedoTex, i.uv) * _GOIAlbedoColor).a - _GOICutoff);
                return float4(i.depth, 0, 0, 1);
            }
            ENDCG
        }
    }
}
