// Graphics Overhaul: the passes that build where the sky reaches (Occlusion.cs, weather-design.md 3.1), apart from the
// replacement render of the meshes (PrecipHeight.shader).
// 0 terrain stamp: a loaded terrain's height from its own heightmap into a tile of the atlas (the game draws its terrains
//   instanced, which a replacement shader can't follow), the highest kept; the mesh-only channel (G) is left alone.
// 1 bodies, parked: every body's oriented box from above into the camera's dynamic layer: R its top, G minus its bottom.
// 2 bodies, moving: the same, and into B and A as well, so the surface passes can leave a moving body's own pixels alone.
// 3 compose: the field round a camera as one plain map (the self-test's: the old map's form, height + 20000, 0 nothing; G the
//   meshes' top the same way; B the snow's share of what lies on the ground there, A whether anything falls there).
// 4 kinds: a tile's kinds into the kind atlas, from the weather boxes near it, at the tile's top (Occlusion.cginc GO_KindAt).
// 5 mesh: one renderer's sub-mesh from above into a tile being drawn (Occlusion.cs draws a tile renderer by renderer from a
//   command buffer, a few a frame: no camera, no cull): its world height + 20000 into R and G, the highest kept.
// 6 mesh, cut out: the same, cut by the material's own texture and threshold (leaves), as the game draws it.
// 7 clear: a tile being drawn, emptied (0 nothing drawn).
// 8 copy: a finished tile from where it was drawn into its slot of the atlas.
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
    // A body's box: a unit cube (36 vertices made here) placed by its matrix from the buffer, one instance per body. Drawn
    // procedurally: an instanced draw would need the instancing variant, which the bundle build strips. The box goes to the
    // layer's texels the way vertFull's uv does (no view or projection matrix: passing one already made for the GPU to
    // SetViewProjectionMatrices flipped the layer a second time, and wx-occ read every body's texel empty).
    StructuredBuffer<float4x4> _GOOccBodies;
    float4 _GOOccDynDraw;         // xy the layer's low corner (x, z), z its side (m)
    struct v2b { float4 pos : SV_POSITION; nointerpolation float2 tb : TEXCOORD0; };
    v2b vertBox(uint vid : SV_VertexID, uint iid : SV_InstanceID)
    {
        static const uint corner[36] = { 0,1,3, 0,3,2, 4,6,7, 4,7,5, 0,4,5, 0,5,1, 2,3,7, 2,7,6, 0,2,6, 0,6,4, 1,5,7, 1,7,3 };
        uint c = corner[vid];
        float3 vtx = float3(c & 1, (c >> 1) & 1, (c >> 2) & 1) - 0.5;
        v2b o;
        float4x4 m = _GOOccBodies[iid];
        float3 wp = mul(m, float4(vtx, 1)).xyz;
        float2 uv = (wp.xz - _GOOccDynDraw.xy) / _GOOccDynDraw.z;
        #if UNITY_UV_STARTS_AT_TOP
        uv.y = 1 - uv.y;
        #endif
        o.pos = float4(uv * 2 - 1, 0.5, 1);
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
        float3 k = GO_KindAt(xz);   // what the readers read
        return float4(t < -9000 ? 0 : t + 20000, GO_MeshTopPoint(xz) < -9000 ? 0 : GO_MeshTopPoint(xz) + 20000, GO_SnowShare(k), k.z);
    }

    // ---- kinds
    float4 _GOKindSlot;           // xy the slot's low corner in the atlas (uv), z a tile's side in the atlas (uv)
    float4 fragKind(v2s i) : SV_Target
    {
        float2 xz = _GOTileBox.xy + i.uv * _GOTileBox.z;
        float t = tex2Dlod(_GOOccAtlas, float4(_GOKindSlot.xy + i.uv * _GOKindSlot.z, 0, 0)).r - 20000;
        float3 w = float3(xz.x, t < -9000 ? 0 : t + 0.3, xz.y);
        float2 lies = GO_FallAt(w, true), air = GO_FallAt(w, false);
        return float4(lies.x * lies.y, (1 - lies.x) * lies.y, air.y, 1);
    }

    // ---- meshes, one renderer at a time (no view or projection matrix, as the boxes: world x, z straight to the tile's texels)
    sampler2D _MainTex, _MainTexture;
    float4 _MainTex_ST, _MainTexture_ST;
    float _Cutoff;
    struct v2m { float4 pos : SV_POSITION; float y : TEXCOORD0; float4 uv : TEXCOORD1; };
    v2m vertMesh(float4 v : POSITION, float2 uv : TEXCOORD0)
    {
        v2m o;
        float3 wp = mul(unity_ObjectToWorld, float4(v.xyz, 1)).xyz;
        float2 t = (wp.xz - _GOTileBox.xy) / _GOTileBox.z;
        #if UNITY_UV_STARTS_AT_TOP
        t.y = 1 - t.y;
        #endif
        o.pos = float4(t * 2 - 1, 0.5, 1);
        o.y = wp.y;
        o.uv = float4(TRANSFORM_TEX(uv, _MainTex), TRANSFORM_TEX(uv, _MainTexture));
        return o;
    }
    // What the tile camera saw (it stood at 3000 m, near 0.5, far 8000): nothing above 2999.5 m or below -5000 m, so a dome or a
    // backdrop over the world isn't its top.
    void HeightWindow(float y) { clip(2999.5 - y); clip(y + 5000); }
    float4 fragMesh(v2m i) : SV_Target { HeightWindow(i.y); return float4(i.y + 20000, i.y + 20000, 0, 0); }
    float4 fragMeshCut(v2m i) : SV_Target
    {
        HeightWindow(i.y);
        clip(min(tex2D(_MainTex, i.uv.xy).a, tex2D(_MainTexture, i.uv.zw).a) - _Cutoff);   // the lower alpha: whichever it draws with
        return float4(i.y + 20000, i.y + 20000, 0, 0);
    }

    // ---- clear and copy
    sampler2D _GOFieldStage;
    float4 fragClear(v2s i) : SV_Target { return 0; }
    float4 fragCopy(v2s i) : SV_Target { return tex2Dlod(_GOFieldStage, float4(i.uv, 0, 0)); }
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
        Pass
        {
            Name "Kinds"
            ZTest Always ZWrite Off Cull Off
            CGPROGRAM
            #pragma vertex vertFull
            #pragma fragment fragKind
            #pragma target 4.5
            ENDCG
        }
        Pass
        {
            Name "Mesh"
            ZTest Always ZWrite Off Cull Off
            BlendOp Max
            Blend One One
            ColorMask RG
            CGPROGRAM
            #pragma vertex vertMesh
            #pragma fragment fragMesh
            #pragma target 4.5
            ENDCG
        }
        Pass
        {
            Name "MeshCut"
            ZTest Always ZWrite Off Cull Off
            BlendOp Max
            Blend One One
            ColorMask RG
            CGPROGRAM
            #pragma vertex vertMesh
            #pragma fragment fragMeshCut
            #pragma target 4.5
            ENDCG
        }
        Pass
        {
            Name "Clear"
            ZTest Always ZWrite Off Cull Off
            CGPROGRAM
            #pragma vertex vertFull
            #pragma fragment fragClear
            #pragma target 4.5
            ENDCG
        }
        Pass
        {
            Name "Copy"
            ZTest Always ZWrite Off Cull Off
            CGPROGRAM
            #pragma vertex vertFull
            #pragma fragment fragCopy
            #pragma target 4.5
            ENDCG
        }
    }
}
