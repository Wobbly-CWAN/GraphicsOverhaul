// Rain and snow drawn by the mod (Precip.cs), in place of the game's one particle box over the player. Each layer is a fixed
// set of drops in a box that wraps round the camera: a drop's place is its hash in the box plus a displacement the CPU
// integrates from the wind and the fall (one per speed group, kept within the box), taken modulo the box, so the drops stay
// put in the world as the camera moves and the view fills to the fog. No simulation and no CPU per drop.
// A drop is a streak from where it was a shutter time ago to where it is, drawn as a screen-space capsule at least MinPixels
// wide; when the drop is thinner than that, its alpha takes the difference (coverage), so far drops don't alias or flicker.
// Lit like the forward objects: the camera's ambient probe (from above and from the side) and the sun or moon, set per camera
// by Precip.cs after the lighting has set them; the camera's fog; soft against the scene's depth.
Shader "Hidden/GraphicsOverhaul/Precip"
{
    SubShader
    {
        Tags { "Queue" = "Transparent" "RenderType" = "Transparent" "IgnoreProjector" = "True" }
        Pass
        {
            ZWrite Off ZTest LEqual Cull Off
            Blend SrcAlpha OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 4.5
            #include "UnityCG.cginc"

            float4 _GOPrecipBox;       // xyz the box's low corner (world: the camera - size / 2), w its size (m)
            float4 _GOPrecipDisp[4];   // xyz each speed group's displacement (m, kept within the box), w the group's speed factor
            float4 _GOPrecipVel;       // xyz the drops' velocity (m/s), w the streak's time (s: the drop's path over it is drawn)
            float4 _GOPrecipSize;      // x width (m), y the least width (pixels), z near fade (m), w the layer's seed
            float4 _GOPrecipLook;      // x kind (0 rain, 1 snow), y alpha, z the soft fade depth (m), w snow's flutter (m)
            float4 _GOPrecipAmbUp;     // rgb the ambient from above
            float4 _GOPrecipAmbSide;   // rgb the ambient from the side
            float4 _GOPrecipSun;       // rgb the sun's or moon's colour x intensity (what the forward objects get)
            float4 _GOPrecipSunDir;    // xyz toward it
            float4 _GOPrecipFog;       // x on (1) or off (0), y start (linear), z end (linear), w density (exponential modes; 0 linear)
            float4 _GOPrecipFogColor;
            float4 _GOPrecipScreen;    // xy the target's size (pixels), z the size of a pixel at 1 m (2 tan(fov / 2) / height)
            // The nearest lamps (Precip.cs picks them per camera): position and 1 / range^2; colour x intensity x the gain, and
            // 1 for a spot; a spot's direction and the cosines of its outer and inner half-angles (packed: w outer, the
            // count's y inner per light is in _GOPrecipLightCone).
            #define GO_PRECIP_LIGHTS 16
            float4 _GOPrecipLightPos[GO_PRECIP_LIGHTS];
            float4 _GOPrecipLightCol[GO_PRECIP_LIGHTS];
            float4 _GOPrecipLightDir[GO_PRECIP_LIGHTS];   // xyz the spot's direction, w cos(outer half-angle)
            float4 _GOPrecipLightCone[GO_PRECIP_LIGHTS];  // x cos(inner half-angle)
            float4 _GOPrecipLights;                       // x how many
            UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);

            struct v2f
            {
                float4 pos : SV_POSITION;
                float4 shade : COLOR0;      // rgb lit colour, a the drop's alpha (coverage, near fade, fog's share in rgb)
                float3 across : TEXCOORD0;  // x across the streak (-1 to 1), y along it (0 tail, 1 head), z half-width (pixels)
                float4 screen : TEXCOORD1;
                float depth : TEXCOORD2;    // view depth (m)
                float2 cap : TEXCOORD3;     // x along the streak (pixels from the tail), y the streak's length (pixels)
            };

            float3 Hash3(uint n)
            {
                n = (n << 13U) ^ n;
                n = n * (n * n * 15731U + 789221U) + 1376312589U;
                uint3 k = n * uint3(n, n * 16807U, n * 48271U);
                return float3((k >> 1U) & uint3(0x7fffffffU, 0x7fffffffU, 0x7fffffffU)) / float(0x7fffffff);
            }

            v2f Nothing()
            {
                v2f o = (v2f)0;
                o.pos = float4(0, 0, -2, 1);   // outside the clip volume
                return o;
            }

            v2f vert(uint vid : SV_VertexID)
            {
                uint drop = vid / 6u, corner = vid % 6u;
                uint seed = (uint)_GOPrecipSize.w;
                float3 h = Hash3(drop * 3u + seed * 7919u + 1u);
                float3 h2 = Hash3(drop * 3u + seed * 7919u + 2u);
                uint g = drop & 3u;
                float S = _GOPrecipBox.w;
                // Its place: the hash in the box, moved by its group's displacement, wrapped round the camera's box.
                float3 p = _GOPrecipBox.xyz + frac((h * S + _GOPrecipDisp[g].xyz - _GOPrecipBox.xyz) / S) * S;
                float3 vel = _GOPrecipVel.xyz * _GOPrecipDisp[g].w;
                if (_GOPrecipLook.x > 0.5)
                {
                    // Snow flutters: a small circle round its path, its own phase and rate.
                    float ph = h2.x * 6.2832, w = 1.2 + 1.6 * h2.y;
                    float2 f = float2(sin(_Time.y * w + ph), cos(_Time.y * w * 0.83 + ph)) * _GOPrecipLook.w;
                    p.xz += f;
                    vel.xz += float2(cos(_Time.y * w + ph), -0.83 * sin(_Time.y * w * 0.83 + ph)) * _GOPrecipLook.w * w;
                }
                float3 tail = p - vel * _GOPrecipVel.w;

                float4 cHead = UnityWorldToClipPos(p), cTail = UnityWorldToClipPos(tail);
                if (cHead.w < 0.05 || cTail.w < 0.05) return Nothing();
                float zMid = 0.5 * (cHead.w + cTail.w);
                // Width: the drop's own at its depth, at least the least width; its alpha takes the difference.
                float pix = zMid * _GOPrecipScreen.z;
                float wPix = _GOPrecipSize.x / pix;
                float wDraw = max(wPix, _GOPrecipSize.y);
                float coverage = saturate(wPix / wDraw);
                float hw = 0.5 * wDraw;
                float2 halfPx = 0.5 * _GOPrecipScreen.xy;
                float2 sHead = cHead.xy / cHead.w * halfPx, sTail = cTail.xy / cTail.w * halfPx;
                float2 d = sHead - sTail;
                float len = length(d);
                float2 dir = len > 1e-3 ? d / len : float2(0, 1);
                float2 perp = float2(-dir.y, dir.x);
                // Two triangles over the quad's corners 0 tail-left, 1 head-left, 2 head-right, 3 tail-right: (0 1 2), (0 2 3).
                // Round ends: the quad reaches half a width past each end.
                uint cid = corner < 3u ? corner : corner == 3u ? 0u : corner == 4u ? 2u : 3u;
                bool head = cid == 1u || cid == 2u;
                bool left = cid == 0u || cid == 1u;
                float4 c = head ? cHead : cTail;
                float2 s = (head ? sHead : sTail) + dir * (head ? hw : -hw) + perp * (left ? -hw : hw);
                v2f o;
                o.pos = float4(s / halfPx * c.w, c.z, c.w);
                o.across = float3(left ? -1 : 1, head ? 1 : 0, hw);
                o.cap = float2(head ? len + hw : -hw, len);
                o.screen = ComputeScreenPos(o.pos);
                o.depth = c.w;

                // The light: snow is a white scatterer (randomly turned flakes, about half the sun's light), rain a small lens
                // showing the bright sky round it, with a glint toward the sun.
                float3 amb = 0.5 * (_GOPrecipAmbUp.rgb + _GOPrecipAmbSide.rgb);
                float3 col;
                if (_GOPrecipLook.x > 0.5) col = 0.9 * (amb + 0.5 * _GOPrecipSun.rgb);
                else
                {
                    float3 toEye = normalize(_WorldSpaceCameraPos - p);
                    float glint = pow(saturate(dot(-toEye, _GOPrecipSunDir.xyz)), 12.0);
                    col = 1.1 * lerp(_GOPrecipAmbSide.rgb, _GOPrecipAmbUp.rgb, 0.5) + 0.6 * glint * _GOPrecipSun.rgb;
                }
                // The lamps: Unity's falloff (an inverse square with a core, fading out at the range), a spot's cone, and the
                // drop's scattering: rain sends the light on forward (it glitters between you and a lamp), snow all round.
                float3 v = normalize(p - _WorldSpaceCameraPos);
                int nl = (int)_GOPrecipLights.x;
                for (int li = 0; li < nl; li++)
                {
                    float3 L = _GOPrecipLightPos[li].xyz - p;
                    float x2 = dot(L, L) * _GOPrecipLightPos[li].w;
                    if (x2 >= 1) continue;
                    float3 l = L * rsqrt(max(1e-6, dot(L, L)));
                    float att = saturate(4 * (1 - x2)) / (1 + 25 * x2);
                    if (_GOPrecipLightCol[li].w > 0.5)
                        att *= smoothstep(_GOPrecipLightDir[li].w, _GOPrecipLightCone[li].x, dot(-l, _GOPrecipLightDir[li].xyz));
                    float fwd = saturate(dot(v, l));
                    float phase = _GOPrecipLook.x > 0.5 ? 0.8 * (0.8 + 0.4 * fwd) : 0.3 + 2.5 * pow(fwd, 8);
                    col += _GOPrecipLightCol[li].rgb * (att * phase);
                }
                float fog = 1;
                if (_GOPrecipFog.x > 0.5)
                    fog = _GOPrecipFog.w > 0 ? exp(-_GOPrecipFog.w * c.w) : saturate((_GOPrecipFog.z - c.w) / max(1e-3, _GOPrecipFog.z - _GOPrecipFog.y));
                col = lerp(_GOPrecipFogColor.rgb, col, fog);
                float nearFade = saturate((c.w - _GOPrecipSize.z) / max(1e-3, _GOPrecipSize.z));
                o.shade = float4(col, _GOPrecipLook.y * coverage * nearFade);
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {
                // A capsule round the streak with a one-pixel soft edge (snow's flakes come out round), a fading tail for rain,
                // soft against what's behind.
                float dx = max(0, max(-i.cap.x, i.cap.x - i.cap.y));
                float dy = abs(i.across.x) * i.across.z;
                float edge = saturate(i.across.z - sqrt(dx * dx + dy * dy) + 0.5);
                float along = _GOPrecipLook.x > 0.5 ? 1 : lerp(0.25, 1, i.across.y);
                float scene = LinearEyeDepth(SAMPLE_DEPTH_TEXTURE_PROJ(_CameraDepthTexture, UNITY_PROJ_COORD(i.screen)));
                float soft = saturate((scene - i.depth) / max(1e-3, _GOPrecipLook.z));
                float a = i.shade.a * edge * along * soft;
                if (a < 1.0 / 512) discard;
                return float4(i.shade.rgb, a);
            }
            ENDCG
        }
    }
}
