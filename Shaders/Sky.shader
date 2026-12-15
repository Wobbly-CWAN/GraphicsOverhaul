// Graphics Overhaul sky: a drop-in for the game's WobblyLife/Custom/WobblySkybox. The mod swaps the shader of the game's
// own sky material, so the properties below keep the game's names and types: the material keeps its values and the
// day-night cycle keeps writing _Tint, _StarsVisibility, _FogFill and _LightTransformMatrix every frame.
//   _GOMode 0: the game's sky, ported from its compiled code (the swap must look identical; the self-test diffs it).
//   _GOMode 1: Graphics Overhaul: a scattered-light gradient from the lookup (SkyLut.shader), lit clouds, HDR sun.
Shader "GraphicsOverhaul/Sky"
{
    Properties
    {
        [NoScaleOffset] _CloudTexture ("CloudTexture", Cube) = "black" {}
        [IntRange] _Rotation ("Rotation", Range(0, 360)) = 0
        _RotationSpeed ("Rotation Speed", Float) = 1
        [HDR] _Tint ("Tint", Color) = (0.2313726, 0.6078432, 1, 0)
        _FogFill ("Fog Fill", Range(0, 1)) = 0
        _CloudBottomGradient ("CloudBottomGradient", Range(0, 1)) = 0.5
        _FogHeight ("Fog Height", Range(0, 1)) = 1
        _FogSmoothness ("Fog Smoothness", Range(0.01, 1)) = 0.01
        _StarsVisibility ("Stars Visibility", Range(0, 1)) = 1
        _FogOffset ("FogOffset", Float) = 0.02
        _SunTexture ("SunTexture", 2D) = "white" {}
        _MoonTexture ("MoonTexture", 2D) = "white" {}
        _SunSize ("SunSize", Float) = 0.5
        _MoonSize ("MoonSize", Float) = 0.5
        _MoonUVScale ("MoonUVScale", Float) = 0.2
        _MoonOffset ("MoonOffset", Vector) = (0.5, 0.5, 0, 0)
        _SunUVScale ("SunUVScale", Float) = 0.2
        _SunOffset ("SunOffset", Vector) = (0, 0, 0, 0)

        _GOMode ("Graphics Overhaul mode (0 the game's sky, 1 overhaul)", Float) = 0
        [NoScaleOffset] _GOSkyLut ("Sky lookup (SkyLut.shader)", 2D) = "black" {}
        _GOExposure ("Exposure", Float) = 1
        _GOSaturation ("Saturation", Float) = 1
        [HDR] _GONightSky ("Night sky base (linear)", Color) = (0.002, 0.0035, 0.009, 1)
        _GOCloudAmbient ("Cloud: sky light", Float) = 1
        _GOCloudDirect ("Cloud: sunlight", Float) = 0.08
        _GOCloudMoon ("Cloud: moonlight", Float) = 0.6
        _GOCloudShadeMin ("Cloud: underside light", Float) = 0.35
        _GOCloudSilver ("Cloud: silver lining", Float) = 0.15
        _GOSunBoost ("Sun disc brightness (HDR)", Float) = 1.2
        _GOMoonBoost ("Moon disc brightness", Float) = 0.7
        _GOStars ("Stars", Float) = 1
        _GOOvercastTop ("Thick weather: zenith brightness against the horizon", Float) = 1.25
        _GOHorizonBand ("Height of the fade into the haze (sine of the angle)", Float) = 0.087
        _GOGlowKeep ("How much of the sun's glow survives the fade", Float) = 0.8
        _GOGlowPower ("Tightness of the glow that survives", Float) = 16
        _GOSeaDeepen ("The sea below the horizon: how much darker straight down", Float) = 0.25
        _GOHaze ("Weather haze, 0 clear to 1 thick (the mod sets it from the game's fog distance)", Float) = 0
        _GOCloudsOn ("The mod draws the clouds (Cloud.shader): leave out the game's cloud cubemap", Float) = 0
        _GOStorm ("Storm, 0 none to 1 thunderstorm", Float) = 0
    }
    SubShader
    {
        Tags { "Queue"="Background" "RenderType"="Background" "PreviewType"="Skybox" "IgnoreProjector"="True" "ForceNoShadowCasting"="True" }
        Cull Off ZWrite Off

            CGINCLUDE
            #include "UnityCG.cginc"
            #include "SkyCommon.cginc"

            samplerCUBE _CloudTexture;
            sampler2D _SunTexture, _MoonTexture, _GOSkyLut;
            float _Rotation, _RotationSpeed, _FogFill, _CloudBottomGradient, _FogHeight, _FogSmoothness, _StarsVisibility, _FogOffset;
            float _SunSize, _MoonSize, _MoonUVScale, _SunUVScale;
            float4 _Tint, _MoonOffset, _SunOffset;
            float4x4 _LightTransformMatrix;   // the game's sun transform (localToWorld): columns right, up, forward
            float _GOOvercast;   // 0..1 (a global from the clouds): packed clouds fill the low sky
            float _GOOvercastTop, _GOCloudMoon, _GOHorizonBand, _GOGlowKeep, _GOGlowPower, _GOSeaDeepen, _GOHaze, _GOCloudsOn, _GOStorm;
            float _GOMode, _GOExposure, _GOSaturation, _GOCloudAmbient, _GOCloudDirect, _GOCloudShadeMin, _GOCloudSilver, _GOSunBoost, _GOMoonBoost, _GOStars;
            float4 _GONightSky;

            struct appdata { float4 vertex : POSITION; };
            struct v2f
            {
                float4 pos : SV_POSITION;
                float3 objPos : TEXCOORD0;
                float3 worldPos : TEXCOORD1;
                float3 cloudDir : TEXCOORD2;
            };

            v2f vert (appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.objPos = v.vertex.xyz;
                o.worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
                // The clouds turn about the vertical: _Rotation + _Time.y * _RotationSpeed degrees (the game's vertex code).
                float s, c;
                sincos(radians(_Time.y * _RotationSpeed + _Rotation), s, c);
                float3 n = normalize(v.vertex.xyz);
                o.cloudDir = float3(c * n.x - s * n.z, n.y, s * n.x + c * n.z);
                return o;
            }

            // ---- Ashima Arts 3D simplex noise (MIT), as the game's stars use it ----
            float3 mod289(float3 x) { return x - floor(x * (1.0 / 289.0)) * 289.0; }
            float4 mod289(float4 x) { return x - floor(x * (1.0 / 289.0)) * 289.0; }
            float4 permute(float4 x) { return mod289(((x * 34.0) + 1.0) * x); }
            float4 taylorInvSqrt(float4 r) { return 1.79284291400159 - 0.85373472095314 * r; }
            float snoise(float3 v)
            {
                const float2 C = float2(1.0 / 6.0, 1.0 / 3.0);
                float3 i = floor(v + dot(v, C.yyy));
                float3 x0 = v - i + dot(i, C.xxx);
                float3 g = step(x0.yzx, x0.xyz);
                float3 l = 1.0 - g;
                float3 i1 = min(g.xyz, l.zxy);
                float3 i2 = max(g.xyz, l.zxy);
                float3 x1 = x0 - i1 + C.xxx;
                float3 x2 = x0 - i2 + C.yyy;
                float3 x3 = x0 - 0.5;
                i = mod289(i);
                float4 p = permute(permute(permute(i.z + float4(0.0, i1.z, i2.z, 1.0)) + i.y + float4(0.0, i1.y, i2.y, 1.0)) + i.x + float4(0.0, i1.x, i2.x, 1.0));
                float4 j = p - 49.0 * floor(p * (1.0 / 7.0) * (1.0 / 7.0));
                float4 x_ = floor(j * (1.0 / 7.0));
                float4 y_ = floor(j - 7.0 * x_);
                float4 x = (x_ * 2.0 + 0.5) / 7.0 - 1.0;
                float4 y = (y_ * 2.0 + 0.5) / 7.0 - 1.0;
                float4 h = 1.0 - abs(x) - abs(y);
                float4 b0 = float4(x.xy, y.xy);
                float4 b1 = float4(x.zw, y.zw);
                float4 s0 = floor(b0) * 2.0 + 1.0;
                float4 s1 = floor(b1) * 2.0 + 1.0;
                float4 sh = -step(h, 0.0);
                float4 a0 = b0.xzyw + s0.xzyw * sh.xxyy;
                float4 a1 = b1.xzyw + s1.xzyw * sh.zzww;
                float3 g0 = float3(a0.xy, h.x);
                float3 g1 = float3(a0.zw, h.y);
                float3 g2 = float3(a1.xy, h.z);
                float3 g3 = float3(a1.zw, h.w);
                float4 norm = taylorInvSqrt(float4(dot(g0, g0), dot(g1, g1), dot(g2, g2), dot(g3, g3)));
                g0 *= norm.x; g1 *= norm.y; g2 *= norm.z; g3 *= norm.w;
                float4 m = max(0.6 - float4(dot(x0, x0), dot(x1, x1), dot(x2, x2), dot(x3, x3)), 0.0);
                m = m * m;
                return 42.0 * dot(m * m, float4(dot(g0, x0), dot(g1, x1), dot(g2, x2), dot(g3, x3)));
            }

            float Stars(float3 objPos)
            {
                return smoothstep(0.1, 0.0, snoise(objPos * 80.0) * 0.5 + 0.5);
            }

            // The sun's and moon's discs: the sun opposite the light's forward axis, the moon along it (the game's rule).
            // rgb: the disc texture times how much of the pixel the disc covers (a hard edge left the moon's lit rim
            // jagged); a: 1 on the sun, 2 on the moon, 0 elsewhere.
            float4 Discs(float3 toCam, out float cover)
            {
                float3 right = _LightTransformMatrix._m00_m10_m20;
                float3 up = _LightTransformMatrix._m01_m11_m21;
                float3 fwd = _LightTransformMatrix._m02_m12_m22;
                float aSun = acos(clamp(dot(fwd, toCam), -1, 1)), aMoon = acos(clamp(dot(-fwd, toCam), -1, 1));
                float px = max(fwidth(aSun), 1e-5);   // the angle a pixel covers
                float sun = 1 - smoothstep(_SunSize - 0.6 * px, _SunSize + 0.6 * px, aSun);
                float moon = 1 - smoothstep(_MoonSize - 0.6 * px, _MoonSize + 0.6 * px, aMoon);
                float2 uv = float2(dot(right, toCam), dot(up, toCam));
                float3 sunTex = tex2D(_SunTexture, uv * _SunUVScale + _SunOffset.xy).rgb;
                float3 moonTex = tex2D(_MoonTexture, uv * _MoonUVScale + _MoonOffset.xy).rgb;
                cover = sun > 0 ? sun : moon;
                return float4(sun > 0 ? sunTex * sun : moonTex * moon, sun > 0 ? 1 : (moon > 0 ? 2 : 0));
            }

            // The horizon band towards the fog colour, and the whole sky in thick weather (_FogFill).
            float3 HorizonFog(float3 col, float3 objPos, float3 fogCol)
            {
                float t = saturate(normalize(objPos).y + _FogOffset) * 5.0 / _FogHeight;
                t = min(pow(max(t, 0.001), max(1.0 - _FogSmoothness, 0.001)), 1.0);
                t *= 1.0 - _FogFill;
                return lerp(fogCol, col, t);
            }

            float3 GameSky(v2f i, float3 toCam)
            {
                float3 col = _Tint.rgb * (saturate(i.objPos.y) * 0.1132076 + 0.8867924) + Stars(i.objPos) * _StarsVisibility;
                float cover;
                float4 d = Discs(toCam, cover);
                col = col * (1 - cover) + d.rgb;
                float4 cloud = texCUBE(_CloudTexture, i.cloudDir);
                float shade = saturate((cloud.r - _CloudBottomGradient) / _CloudBottomGradient);
                col = lerp(col, lerp(unity_FogColor.rgb, 1.0, shade), cloud.a);
                return HorizonFog(col, i.objPos, unity_FogColor.rgb);
            }

            // Linear radiance to the screen (the game renders in gamma space): an exponential curve, saturation, gamma.
            // The sky capture (SkyCapture.cs) sets this global while it draws: linear radiance in the lookup's units, for the
            // ambient's SH, instead of the screen's colours; no stars and no discs (the sun and moon lights carry those).
            float _GOCapture;

            float3 ToScreen(float3 L)
            {
                if (_GOCapture > 0.5) return max(L, 0);
                float3 m = 1.0 - exp(-max(L, 0) * _GOExposure);
                float lum = dot(m, float3(0.2126, 0.7152, 0.0722));
                m = max(0, lerp(lum.xxx, m, _GOSaturation));
                return pow(m, 1.0 / 2.2);
            }

            float3 Misc(int index) { return tex2Dlod(_GOSkyLut, float4(GoMiscUv(index), 0, 0)).rgb; }

            float3 OverhaulSky(v2f i, float3 toCam)
            {
                float3 view = -toCam;
                float3 sunDir = -_LightTransformMatrix._m02_m12_m22;
                float3 L = tex2Dlod(_GOSkyLut, float4(GoLutUv(view, sunDir), 0, 0)).rgb + _GONightSky.rgb;
                float clearAir = 1.0 - saturate(_GOHaze);
                float3 col = ToScreen(L);
                if (_GOCapture < 0.5) col += Stars(i.objPos) * _StarsVisibility * _GOStars * clearAir;
                // The discs add to the sky (the game replaces it), so their textures' dark edges don't cut holes in a bright sky.
                float cover;
                float4 d = Discs(toCam, cover);
                if (d.a > 0 && _GOCapture < 0.5) col += d.rgb * (d.a < 1.5 ? _GOSunBoost : _GOMoonBoost) * clearAir * clearAir;
                [branch] if (_GOCloudsOn > 0.5)
                {
                    float3 hz = ToScreen(Misc(GO_MISC_HAZE) + _GONightSky);
                    // A storm's sky stays partly open between its towers: the overcast only greys it. Packed clouds (the
                    // mood's overcast) turn what shows between them to the same fog-like sky.
                    float thick = max(smoothstep(0.5, 1.0, _GOHaze) * (1.0 - 0.6 * saturate(_GOStorm)), saturate(_GOOvercast));
                    col = lerp(col, hz * lerp(1.0, _GOOvercastTop, saturate(view.y)), thick);
                }
                else
                {
                // Clouds: the cubemap's red channel is baked top-to-bottom shading; light them with the sky and the sun.
                float4 cloud = texCUBE(_CloudTexture, i.cloudDir);
                float shade = saturate((cloud.r - _CloudBottomGradient) / _CloudBottomGradient);
                float3 direct = Misc(GO_MISC_SUN) * _GOCloudDirect + Misc(GO_MISC_MOON) * _GOCloudMoon;
                float3 Lc = Misc(GO_MISC_AMBIENT) * _GOCloudAmbient + direct * lerp(_GOCloudShadeMin, 1.0, shade);
                Lc += Misc(GO_MISC_SUN) * _GOCloudSilver * pow(saturate(dot(view, sunDir)), 8.0) * (1.0 - cloud.a * 0.6);
                col = lerp(col, ToScreen(Lc), cloud.a * (1.0 - 0.5 * saturate(_GOHaze)));
                }
                // The sea line: the bottom of the sky fades into the haze (the mod gives each camera's fog the same colour,
                // so distant ground and sea fade into it too), except round the sun, whose glow stays. Below the horizon is
                // the sea in the haze's colour, a little deeper straight down.
                float3 haze = ToScreen(Misc(GO_MISC_HAZE) + _GONightSky.rgb);
                float glow = pow(saturate(dot(view, sunDir)), _GOGlowPower) * step(-0.05, sunDir.y);
                // Packed clouds stand thick near the horizon, further than the mod draws them: the low sky takes the haze,
                // except the sun's glow.
                col = lerp(col, haze, saturate(_GOOvercast) * (1.0 - smoothstep(0.0, 0.14, view.y)) * (1.0 - _GOGlowKeep * glow));
                float band = (1.0 - smoothstep(0.0, _GOHorizonBand, view.y)) * (1.0 - _GOGlowKeep * glow) * (1.0 - GoTwilightWindow(sunDir.y));
                col = view.y >= 0 ? lerp(col, haze, band) : haze * (1.0 - _GOSeaDeepen * saturate(-view.y * 6.0));
                // Thick weather: the haze in the lookup already whitens and flattens the sky; from light fog on it closes into
                // an overcast of the haze colour, brighter overhead. (With the mod's clouds that happens behind them, above.)
                if (_GOCloudsOn > 0.5) return col;
                float3 overcast = haze * lerp(1.0, _GOOvercastTop, saturate(view.y));
                return lerp(col, overcast, smoothstep(0.5, 1.0, saturate(_GOHaze)));
            }

            float4 frag (v2f i) : SV_Target
            {
                float3 toCam = normalize(_WorldSpaceCameraPos - i.worldPos);
                [branch] if (_GOMode < 0.5) return float4(GameSky(i, toCam), 1);
                return float4(OverhaulSky(i, toCam), 1);
            }

            // ---- the sky capture's passes (SkyCapture.cs): one cube face at a time into a viewport of its atlas ----
            float4 _GOCapFwd, _GOCapRight, _GOCapUp;   // the face's axes (a 90-degree view: tangents 1)
            float _GOCapCloudsOn, _GOCapFace;
            sampler2D _GOCapClouds;                    // the clouds drawn for this face (premultiplied, linear radiance)
            sampler2D _GOCapAtlas;                     // the six faces, side by side (the display pass reads it)

            struct v2c { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };

            // One triangle over the viewport. uv's v is 0 at the target's first row, as the cloud trace's is, on D3D and GL.
            v2c vertCap(uint id : SV_VertexID)
            {
                float2 c = float2((id << 1) & 2, id & 2);
                v2c o;
                o.pos = float4(c * 2 - 1, 0.5, 1);
                o.uv = c;
            #if UNITY_UV_STARTS_AT_TOP
                o.uv.y = 1 - o.uv.y;
            #endif
                return o;
            }

            float3 CapDir(float2 uv) { return normalize(_GOCapFwd.xyz + (uv.x * 2 - 1) * _GOCapRight.xyz + (uv.y * 2 - 1) * _GOCapUp.xyz); }

            // 1: the sky (and the clouds over it) in linear radiance, with _GOCapture set.
            float4 fragCap(v2c i) : SV_Target
            {
                float3 dir = CapDir(i.uv);
                v2f f;
                f.pos = 0;
                f.objPos = dir;
                f.worldPos = 0;
                float sn, cs;
                sincos(radians(_Time.y * _RotationSpeed + _Rotation), sn, cs);
                f.cloudDir = float3(cs * dir.x - sn * dir.z, dir.y, sn * dir.x + cs * dir.z);
                float3 col = OverhaulSky(f, -dir);
                if (_GOCapCloudsOn > 0.5)
                {
                    float4 cl = tex2D(_GOCapClouds, i.uv);   // as the composite blends it: One, OneMinusSrcAlpha
                    col = col * (1 - cl.a) + cl.rgb;
                }
                return float4(col, 1);
            }

            // 2: a face of the atlas in the screen's colours, into the reflection cube's face.
            float4 fragCapScreen(v2c i) : SV_Target
            {
                float3 L = tex2D(_GOCapAtlas, float2((_GOCapFace + i.uv.x) / 6.0, i.uv.y)).rgb;
                float3 m = 1.0 - exp(-max(L, 0) * _GOExposure);
                float lum = dot(m, float3(0.2126, 0.7152, 0.0722));
                m = max(0, lerp(lum.xxx, m, _GOSaturation));
                return float4(pow(m, 1.0 / 2.2), 1);
            }
            ENDCG

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            ENDCG
        }

        Pass
        {
            Name "Capture"
            ZTest Always
            CGPROGRAM
            #pragma vertex vertCap
            #pragma fragment fragCap
            #pragma target 3.5
            ENDCG
        }

        Pass
        {
            Name "CaptureScreen"
            ZTest Always
            CGPROGRAM
            #pragma vertex vertCap
            #pragma fragment fragCapScreen
            #pragma target 3.5
            ENDCG
        }
    }
}
