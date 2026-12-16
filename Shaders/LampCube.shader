// A point light's static occlusion cube (LampCubes.cs, the lights its live shadows leave out): the opaque scene's renderers
// drawn one face at a time from a command buffer, each surface's distance from the light written as -1 / (1 + d), from both
// sides. Below zero, unlike any cookie, so the deferred shader (DeferredShading.shader) knows the cube for its own; the clear,
// 0, is nothing there, and the nearest wins by a min blend (no depth buffer). Pass 0 draws a surface whole, pass 1 cuts it by
// its own texture (the game's cutouts: _MainTex or _MainTexture, and _Cutoff, copied from its material). Pass 2 draws a
// terrain (not a renderer) round the light from its heightmap: a grid on the heightmap's own samples, lowered a little so the
// ground lit by the light stays in front of it, its holes cut.
// No camera draws these, so the face's projection is made here, as the cube map lays a face out (the same on D3D and OpenGL:
// +X: s from -z, t from -y; -X: z, -y; +Y: x, z; -Y: x, -z; +Z: x, -y; -Z: -x, -y; t = 0 is the face's first row), with
// the near plane at 5 cm and the far at the light's reach.
Shader "Hidden/GraphicsOverhaul/LampCube"
{
    Properties
    {
        _MainTex ("", 2D) = "white" {}
        _MainTexture ("", 2D) = "white" {}
        _Cutoff ("", Float) = 0.5
    }
    CGINCLUDE
    #include "UnityCG.cginc"
    float4 _GOCubeCenter;   // the light's position, and its reach (the far plane)
    float _GOCubeFace;      // 0 to 5: +X, -X, +Y, -Y, +Z, -Z

    float4 GOCubeClip(float3 w)
    {
        float3 d = w - _GOCubeCenter.xyz;
        int f = (int)(_GOCubeFace + 0.5);
        float sc, tc, ma;
        if (f == 0)      { sc = -d.z; tc = -d.y; ma =  d.x; }
        else if (f == 1) { sc =  d.z; tc = -d.y; ma = -d.x; }
        else if (f == 2) { sc =  d.x; tc =  d.z; ma =  d.y; }
        else if (f == 3) { sc =  d.x; tc = -d.z; ma = -d.y; }
        else if (f == 4) { sc =  d.x; tc = -d.y; ma =  d.z; }
        else             { sc = -d.x; tc = -d.y; ma = -d.z; }
        const float n = 0.05;
        float far = max(_GOCubeCenter.w, 1.0);
        float z = (ma - n) * far / (far - n);   // 0 at the near plane, ma (w) at the far
        // s across from the left; t down from the first row, which D3D's clip space puts at y = +1 and OpenGL's at -1.
    #if UNITY_UV_STARTS_AT_TOP
        return float4(sc, -tc, z, ma);
    #else
        return float4(sc, tc, 2.0 * z - ma, ma);
    #endif
    }

    struct v2f { float4 pos : SV_POSITION; float3 w : TEXCOORD0; };
    v2f vert(float4 v : POSITION)
    {
        v2f o;
        o.w = mul(unity_ObjectToWorld, v).xyz;
        o.pos = GOCubeClip(o.w);
        return o;
    }
    float4 frag(v2f i) : SV_Target { return float4(-1.0 / (1.0 + distance(i.w, _GOCubeCenter.xyz)), 0, 0, 1); }

    sampler2D _MainTex, _MainTexture;
    float4 _MainTex_ST, _MainTexture_ST;
    float _Cutoff;
    struct v2c { float4 pos : SV_POSITION; float3 w : TEXCOORD0; float4 uv : TEXCOORD1; };
    v2c vertCut(float4 v : POSITION, float2 uv : TEXCOORD0)
    {
        v2c o;
        o.w = mul(unity_ObjectToWorld, v).xyz;
        o.pos = GOCubeClip(o.w);
        o.uv = float4(TRANSFORM_TEX(uv, _MainTex), TRANSFORM_TEX(uv, _MainTexture));
        return o;
    }
    float4 fragCut(v2c i) : SV_Target
    {
        clip(min(tex2D(_MainTex, i.uv.xy).a, tex2D(_MainTexture, i.uv.zw).a) - _Cutoff);
        return float4(-1.0 / (1.0 + distance(i.w, _GOCubeCenter.xyz)), 0, 0, 1);
    }

    sampler2D _GOTerrainHeight, _GOTerrainHoles;
    float4 _GOTerrainPos;    // xyz the terrain's corner, w the heightmap's resolution
    float4 _GOTerrainSize;   // xyz its size (m), w the height scale (size.y / the heightmap's 0.5 full scale)
    float4 _GOTerrainGrid;   // xy the grid's low corner (x, z), z its cell (m), w its cells a side
    float _GOTerrainDrop;    // how far the grid is lowered (m)
    v2f vertTerrain(uint id : SV_VertexID)
    {
        static const uint2 corner[6] = { uint2(0, 0), uint2(1, 0), uint2(1, 1), uint2(0, 0), uint2(1, 1), uint2(0, 1) };
        uint n = (uint)(_GOTerrainGrid.w + 0.5), q = id / 6;
        float2 xz = _GOTerrainGrid.xy + (float2(q % n, q / n) + corner[id % 6]) * _GOTerrainGrid.z;
        float2 uv = saturate((xz - _GOTerrainPos.xz) / _GOTerrainSize.xz);   // off the terrain: onto its edge, no area
        float res = _GOTerrainPos.w;
        float h = UnpackHeightmap(tex2Dlod(_GOTerrainHeight, float4((uv * (res - 1) + 0.5) / res, 0, 0)));
        v2f o;
        o.w = float3(_GOTerrainPos.x + uv.x * _GOTerrainSize.x, _GOTerrainPos.y + h * _GOTerrainSize.w - _GOTerrainDrop,
                     _GOTerrainPos.z + uv.y * _GOTerrainSize.z);
        o.pos = GOCubeClip(o.w);
        return o;
    }
    float4 fragTerrain(v2f i) : SV_Target
    {
        float2 uv = (i.w.xz - _GOTerrainPos.xz) / _GOTerrainSize.xz;
        clip(tex2Dlod(_GOTerrainHoles, float4(uv, 0, 0)).r - 0.5);
        return float4(-1.0 / (1.0 + distance(i.w, _GOCubeCenter.xyz)), 0, 0, 1);
    }
    ENDCG
    SubShader
    {
        Pass { ZWrite Off ZTest Always Cull Off BlendOp Min Blend One One
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            ENDCG }
        Pass { ZWrite Off ZTest Always Cull Off BlendOp Min Blend One One
            CGPROGRAM
            #pragma vertex vertCut
            #pragma fragment fragCut
            ENDCG }
        Pass { ZWrite Off ZTest Always Cull Off BlendOp Min Blend One One
            CGPROGRAM
            #pragma vertex vertTerrain
            #pragma fragment fragTerrain
            #pragma target 4.5
            ENDCG }
    }
}
