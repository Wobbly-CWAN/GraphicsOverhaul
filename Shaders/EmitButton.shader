// Graphics Overhaul: the game's push-button lens (the "Button" material: Standard, no textures, emission red x 4, on the
// lens mesh "Button", lighting/buttons.md) as a small LED on the physical model (Emission.cs, class buttonlens). The owner,
// 2026-12-16: buttons "too bright ... a filament that produces the color and the rest is deeper darker".
//   - everywhere: Standard's lighting of _Color, _Metallic and _Glossiness, as the game draws it;
//   - off the physical model's linear cameras (_GOEmitK = 0): the game's own even emission;
//   - on them: a bright core on the lens's front face (it faces object -z, a flat 16-gon of radius 0.104 at z -0.174), a
//     gaussian of radius _GOCoreRadius round the button's axis, running hot toward white, and the rest of the lens
//     _GOBody of the core's light in the lens's own colour. _EmissionColor (the class's solve) is the core's light.
Shader "Hidden/GraphicsOverhaul/EmitButton"
{
    Properties
    {
        _Color ("Color", Color) = (1, 1, 1, 1)
        _Glossiness ("Smoothness", Range(0, 1)) = 0
        _Metallic ("Metallic", Range(0, 1)) = 0
        [HDR] _EmissionColor ("Emission", Color) = (0, 0, 0, 1)
        _GOCoreRadius ("Core radius (object space)", Float) = 0.016
        _GOFaceZ ("The front face starts below this z (object space)", Float) = -0.16
        _GOBody ("The lens's share of the core's light", Float) = 0.0003
        _GOHot ("The core's white share", Float) = 0.1
    }
    SubShader
    {
        Tags { "RenderType" = "Opaque" }
        CGPROGRAM
        #pragma surface surf Standard fullforwardshadows vertex:vert
        #pragma target 3.0

        fixed4 _Color;
        half _Glossiness, _Metallic;
        half4 _EmissionColor;
        float _GOCoreRadius, _GOFaceZ, _GOBody, _GOHot;
        float _GOEmitK;   // per camera (global): > 0 on the physical model's linear cameras (Emission.cs)

        struct Input { float3 osPos; };

        void vert(inout appdata_full v, out Input o)
        {
            UNITY_INITIALIZE_OUTPUT(Input, o);
            o.osPos = v.vertex.xyz;
        }

        void surf(Input IN, inout SurfaceOutputStandard o)
        {
            o.Albedo = _Color.rgb;
            o.Metallic = _Metallic;
            o.Smoothness = _Glossiness;
            o.Alpha = 1;
            half3 e = _EmissionColor.rgb;
            if (_GOEmitK > 0)
            {
                float front = saturate((_GOFaceZ - IN.osPos.z) / 0.01);
                float r = length(IN.osPos.xy) / max(1e-4, _GOCoreRadius);
                float core = front * exp(-r * r);
                half m = max(e.r, max(e.g, e.b));
                half3 hot = e + _GOHot * m;
                e = e * _GOBody * (1 - core) + hot * core;
            }
            o.Emission = e;
        }
        ENDCG
    }
    FallBack "Diffuse"
}
