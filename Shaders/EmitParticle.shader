// Graphics Overhaul: the game's flame particles (fires, torches, candles, the explosions' fireballs) at their class's
// luminance on the physical model (Emission.cs). The game draws them with WobblyParticleUnlitCutout and WobblyParticleUnlit,
// whose colour is the particle's vertex colour (LDR, after the encode), so a flame can never stand above white and the
// lens bloom can't see it. Those materials are shared with water spray, foam and steam, so the flames' renderers get this
// shader instead, with the game's look kept exactly where it's off:
//   - the game's own: the texture's alpha cuts out (cutout) or blends (alpha), colour = the vertex colour, Unity's fog
//     (the two shaders' forward programs, disassembled: o0.rgb = v.color, cutout on tex.a - _Cutoff, or alpha tex.a x v.a);
//   - on the physical model's linear cameras (_GOEmitK > 0): the vertex colour is read as the compose reads a colour (the
//     encode's inverse), scaled so a white particle is the class's luminance _GOCd, and encoded as the frame is (the
//     curve and its tail), so the lens bloom undoes it to the class's light.
Shader "Hidden/GraphicsOverhaul/EmitParticle"
{
    Properties
    {
        _ParticleBillboardReplacement ("Texture", 2D) = "white" {}
        _Cutoff ("Cutoff", Float) = 0.5
        _GOCutout ("Cutout (1) or alpha (0)", Float) = 1
        _GOCd ("Class luminance (cd/m2)", Float) = 1000
        _GORef ("1 / a white vertex colour's light", Float) = 0.319
        _GOSrc ("Blend src", Float) = 1
        _GODst ("Blend dst", Float) = 0
        _GOZWrite ("ZWrite", Float) = 1
    }
    SubShader
    {
        Tags { "IgnoreProjector" = "True" "IsEmissive" = "true" }
        Pass
        {
            Blend [_GOSrc] [_GODst]
            ZWrite [_GOZWrite]
            Cull Back
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_fog
            #include "UnityCG.cginc"
            #include "GoTail.cginc"

            sampler2D _ParticleBillboardReplacement;
            float4 _ParticleBillboardReplacement_ST;
            float _Cutoff, _GOCutout, _GOCd, _GORef;
            float _GOEmitK;   // per camera (global): pi / 6400 x Kx on the physical model's linear cameras, 0 elsewhere

            struct a2v { float4 vertex : POSITION; float4 color : COLOR; float2 uv : TEXCOORD0; };
            struct v2f { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; float4 color : COLOR; UNITY_FOG_COORDS(1) };

            v2f vert(a2v v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _ParticleBillboardReplacement);
                o.color = v.color;
                UNITY_TRANSFER_FOG(o, o.pos);
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {
                float a = tex2D(_ParticleBillboardReplacement, i.uv).a;
                if (_GOCutout > 0.5) clip(a - _Cutoff);
                float4 c = float4(i.color.rgb, _GOCutout > 0.5 ? 1 : a * i.color.a);
                if (_GOEmitK > 0)
                {
                    float3 x = -log(1 - pow(min(saturate(c.rgb), 0.98), 2.2)) * (_GORef * _GOCd * _GOEmitK);
                    c.rgb = pow(1 - exp(-x), 1.0 / 2.2) + GoTailAdd(x);
                }
                UNITY_APPLY_FOG(i.fogCoord, c);
                return c;
            }
            ENDCG
        }
    }
}
