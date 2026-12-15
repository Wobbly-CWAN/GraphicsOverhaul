// Graphics Overhaul: the passes that build where the sky reaches (Occlusion.cs, weather-design.md 3.1), apart from the
// replacement render of the meshes (PrecipHeight.shader).
// 0 terrain stamp: a loaded terrain's height from its own heightmap into a tile of the atlas (the game draws its terrains
//   instanced, which a replacement shader can't follow), the highest kept; the mesh-only channel (G) is left alone.
// 1 bodies, parked: every body's oriented box from above into the camera's dynamic layer: R its top, G minus its bottom.
// 2 bodies, moving: the same, and into B and A as well, so the surface passes can leave a moving body's own pixels alone.
// 3 compose: the field round a camera as one plain map (the self-test's: the old map's form, height + 20000, 0 nothing; G the
//   meshes' top the same way; B the snow's share of what lies on the ground there, A whether anything does).
Shader "Hidden/GraphicsOverhaul/OcclusionTools"
{
    CGINCLUDE
    #include "UnityCG.cginc"
    #include "Occlusion.cginc"

    struct v2s { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
    // A triangle that covers the viewport; uv in texture terms (v = 0 at the bottom row as the readers sample it).
    v2s vertFull(uint id : SV_VertexID)
    {
        v2s o;
        float2 p = float2((id << 1) & 2, id & 2);
        o.pos = float4(p * 2 - 1, 0, 1);
        o.uv = p;
        #if UNITY_UV_STARTS_AT_TOP
        o.uv.y = 1 - o.uv.y;
        #endif
        return o;
    }

    // ---- terrain stamp
    sampler2D _GOTerrainHeight;   // the terrain's heightmapTexture
    float4 _GOTerrainPos;         // xyz the terrain's corner, w the heightmap's resolution
    float4 _GOTerrainSize;        // xyz its size (m), w the height scale (size.y / the heightmap's 0.5 full scale)
    float4 _GOTileBox;            // xy the tile's low corner (x, z), z its side (m)
    float4 fragStamp(v2s i) : SV_Target
    {
        float2 xz = _GOTileBox.xy + i.uv * _GOTileBox.z;
        float2 uv = (xz - _GOTerrainPos.xz) / _GOTerrainSize.xz;
        if (any(uv < 0) || any(uv > 1)) discard;
        float res = _GOTerrainPos.w;
        float2 st = (uv * (res - 1) + 0.5) / res;   // the heightmap's samples sit on the terrain's corners
        float h = UnpackHeightmap(tex2Dlod(_GOTerrainHeight, float4(st, 0, 0)));
        return float4(_GOTerrainPos.y + h * _GOTerrainSize.w + 20000, 0, 0, 0);
    }

    // ---- bodies
    struct appBox { float4 vertex : POSITION; UNITY_VERTEX_INPUT_INSTANCE_ID };
    struct v2b { float4 pos : SV_POSITION; nointerpolation float2 tb : TEXCOORD0; };
    v2b vertBox(appBox v)
    {
        UNITY_SETUP_INSTANCE_ID(v);
        v2b o;
        float4x4 m = unity_ObjectToWorld;
        o.pos = mul(UNITY_MATRIX_VP, mul(m, float4(v.vertex.xyz, 1)));
        float half_ = 0.5 * (abs(m._m10) + abs(m._m11) + abs(m._m12));   // the unit box's half height in the world
        o.tb = float2(m._m13 + half_, -(m._m13 - half_));
        return o;
    }
    float4 fragParked(v2b i) : SV_Target { return float4(i.tb, -1e4, -1e4); }
    float4 fragMoving(v2b i) : SV_Target { return float4(i.tb, i.tb); }

    // ---- compose
    float4 _GOComposeBox;         // xy the view's low corner (x, z), z its side (m)
    float4 fragCompose(v2s i) : SV_Target
    {
        float2 xz = _GOComposeBox.xy + i.uv * _GOComposeBox.z;
        float t = GO_TopPoint(xz);
        float2 f = GO_FallAt(float3(xz.x, t < -9000 ? 0 : t + 0.3, xz.y), true);   // what lies on the ground there
        return float4(t < -9000 ? 0 : t + 20000, GO_MeshTopPoint(xz) < -9000 ? 0 : GO_MeshTopPoint(xz) + 20000, f.x, f.y);
    }
    ENDCG

    SubShader
    {
        Tags { "RenderType" = "Opaque" }
        Pass
        {
            Name "TerrainStamp"
            ZTest Always ZWrite Off Cull Off
            BlendOp Max
            Blend One One
            ColorMask R
            CGPROGRAM
            #pragma vertex vertFull
            #pragma fragment fragStamp
            #pragma target 4.5
            ENDCG
        }
        Pass
        {
            Name "BodiesParked"
            ZTest Always ZWrite Off Cull Off
            BlendOp Max
            Blend One One
            ColorMask RG
            CGPROGRAM
            #pragma vertex vertBox
            #pragma fragment fragParked
            #pragma multi_compile_instancing
            #pragma target 4.5
            ENDCG
        }
        Pass
        {
            Name "BodiesMoving"
            ZTest Always ZWrite Off Cull Off
            BlendOp Max
            Blend One One
            CGPROGRAM
            #pragma vertex vertBox
            #pragma fragment fragMoving
            #pragma multi_compile_instancing
            #pragma target 4.5
            ENDCG
        }
        Pass
        {
            Name "Compose"
            ZTest Always ZWrite Off Cull Off
            CGPROGRAM
            #pragma vertex vertFull
            #pragma fragment fragCompose
            #pragma target 4.5
            ENDCG
        }
    }
}
