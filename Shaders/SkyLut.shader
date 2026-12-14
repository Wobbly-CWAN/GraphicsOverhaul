// Graphics Overhaul sky lookup: blitted into a 128 x 66 half-float target whenever the sun moves. Rows 0-63 hold sky
// radiance by (azimuth from the sun, elevation); row 64 holds single values for the clouds and the fog (SkyCommon.cginc).
// Kept out of Sky.shader because Unity draws every pass of a skybox material.
Shader "Hidden/GraphicsOverhaul/SkyLut"
{
    Properties
    {
        _GOSunDir ("Towards the sun (world)", Vector) = (0, 1, 0, 0)
        _GOSunLight ("Sun colour x intensity", Vector) = (20, 20, 20, 0)
        _GOMoonLight ("Moon colour x intensity (brighter than real: the game's nights are lit for play)", Vector) = (0.4, 0.5, 0.76, 0)
        _GOMieG ("Mie anisotropy", Float) = 0.8
        _GOMieScale ("Haze (Mie scale; the mod sets it from the weather)", Float) = 1
        _GOTwilight ("Blue-hour light (multiple scattering and ozone, which single scattering misses)", Vector) = (0.012, 0.028, 0.08, 0)
        _GOArch ("Twilight arch: strength", Float) = 0.6
        _GOArchLow ("Twilight arch: colour on the horizon", Vector) = (1, 0.25, 0, 0)
        _GOArchHigh ("Twilight arch: colour higher up", Vector) = (1, 0.75, 0.2, 0)
        _GOArchShape ("Twilight arch: colour change height, fade height (degrees), azimuth tightness", Vector) = (9, 8, 2, 0)
    }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"
            #include "SkyCommon.cginc"

            float4 _GOSunDir, _GOSunLight, _GOMoonLight, _GOTwilight, _GOArchLow, _GOArchHigh, _GOArchShape;
            float _GOOvercast;   // 0..1 (a global from the clouds): packed clouds turn the distance a bright grey
            float _GOStorm;      // 0..1 (a global): rain and storm make that grey a cool, wet blue-grey
            float _GOArch;
            float _GOMieG;

            // The moon sits opposite the sun, as the game draws it.
            // The twilight arch: the gold band that hugs the horizon at dawn and dusk across a wide stretch of sky, strongest
            // towards the sun, orange on the horizon and yellow higher up. Single scattering only makes it in a narrow spot.
            float3 Arch(float3 view, float3 sunDir)
            {
                float2 hv = view.xz, hs = sunDir.xz;
                float lv = length(hv), ls = length(hs);
                float cosPhi = (lv > 1e-4 && ls > 1e-4) ? dot(hv / lv, hs / ls) : 1;
                float az = pow(saturate(0.5 + 0.5 * cosPhi), _GOArchShape.z);
                float e = degrees(asin(saturate(view.y)));
                float t = smoothstep(0, _GOArchShape.x, e);
                return _GOArch * GoTwilightWindow(sunDir.y) * az * lerp(_GOArchLow.rgb, _GOArchHigh.rgb, t) * exp(-e / _GOArchShape.y);
            }

            float3 SkyAt(float3 view, float3 sunDir)
            {
                float tw = saturate(1 - abs(degrees(asin(sunDir.y)) + 3) / 9);   // peaks with the sun 3 degrees down
                return GoScatter(view, sunDir, _GOSunLight.rgb, _GOMieG) + GoScatter(view, -sunDir, _GOMoonLight.rgb, _GOMieG)
                     + _GOTwilight.rgb * tw * (0.6 + 0.4 * saturate(view.y)) + Arch(view, sunDir);
            }

            float3 Ring(float elevation, float3 sunDir)
            {
                float3 sum = 0;
                [loop] for (int k = 0; k < 8; k++)
                {
                    float a = (k + 0.5) * GO_PI / 8;   // half the circle is enough: the sky is symmetric about the sun's azimuth
                    sum += SkyAt(float3(cos(elevation) * cos(a), sin(elevation), cos(elevation) * sin(a)), sunDir);
                }
                return sum / 8;
            }

            float4 frag (v2f_img i) : SV_Target
            {
                float2 px = floor(i.uv * float2(GO_LUT_W, GO_LUT_H));
                float se = asin(clamp(normalize(_GOSunDir.xyz).y, -1, 1));
                float3 sun = float3(cos(se), sin(se), 0);   // a frame with the sun at azimuth 0
                if (px.y < GO_LUT_ROWS)
                {
                    float phi = px.x / (GO_LUT_W - 1) * GO_PI;
                    float s = (px.y / (GO_LUT_ROWS - 1) - 0.5) * 2;
                    float e = sign(s) * s * s * GO_PI * 0.5;
                    return float4(SkyAt(float3(cos(e) * cos(phi), sin(e), cos(e) * sin(phi)), sun), 1);
                }
                if (px.y > GO_LUT_ROWS) return 0;
                int idx = (int)px.x;
                float3 cloud = float3(0, GoEarthR + 2000, 0);
                if (idx == GO_MISC_SUN) return float4(GoTransmitted(cloud, sun, _GOSunLight.rgb), 1);
                if (idx == GO_MISC_MOON) return float4(GoTransmitted(cloud, -sun, _GOMoonLight.rgb), 1);
                if (idx == GO_MISC_HORIZON) return float4(Ring(radians(2), sun), 1);
                if (idx == GO_MISC_ZENITH) return float4(SkyAt(float3(0, 1, 0), sun), 1);
                if (idx == GO_MISC_HAZE)
                {
                    // Away from the sun and above its glow, so the sea line takes the sky's own hue (blue by day, violet at
                    // dusk, navy at night) instead of the sunset's orange band.
                    float e = radians(14);
                    float3 sum = 0;
                    [loop] for (int k = 0; k < 9; k++)
                    {
                        float a = radians(95 + 10 * k);
                        sum += SkyAt(float3(cos(e) * cos(a), sin(e), cos(e) * sin(a)), sun);
                    }
                    // Under an overcast of packed clouds the distance turns a bright grey, the clouds' own light: you still
                    // see far, but into white-grey rather than blue.
                    float3 haze = sum / 9;
                    float lum = dot(haze, float3(0.2126, 0.7152, 0.0722));
                    // Rain and storm: a wet steel blue (the owner's storm-at-sea reference has 2.5x more blue than red in its
                    // distance; this is about 1.4x, kept lighter than the clouds over it: the owner asked for a slight blue).
                    float3 grey = lum.xxx * 1.15 * lerp(float3(1, 1, 1), float3(0.62, 0.84, 1.22), saturate(_GOStorm * 1.4));   // storms: a deep, wet blue
                    return float4(lerp(haze, grey, saturate(_GOOvercast) * 0.75), 1);
                }
                if (idx == GO_MISC_AMBIENT)
                {
                    // Cosine-weighted average over the upper hemisphere: the zenith, a ring at 45 degrees and one at 15.
                    float w45 = 8 * 0.7071, w15 = 8 * 0.2588;
                    float3 sum = SkyAt(float3(0, 1, 0), sun) + Ring(radians(45), sun) * w45 + Ring(radians(15), sun) * w15;
                    return float4(sum / (1 + w45 + w15), 1);
                }
                return 0;
            }
            ENDCG
        }
    }
}
