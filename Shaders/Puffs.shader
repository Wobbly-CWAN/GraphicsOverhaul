// Graphics Overhaul: the sphere clouds' light (D64). PuffTrace.compute traces the smooth union of the spheres and leaves,
// per pixel, the surface's normal and coverage, its distance, its height in the cloud, the cloud toward the sun and how
// deep it sits in a crease. This pass lights that with the sun or moon, the sky and the haze from the sky lookup
// (Sky.shader's), fades distant clouds into the sky behind them as the horizon fades into the haze, and writes
// premultiplied colour and coverage into the cloud buffer, which CloudComposite lays over the sky.
Shader "Hidden/GraphicsOverhaul/Puffs"
{
    Properties
    {
        _GOSunK ("Sunlight on clouds", Float) = 0.07
        _GOSkyK ("Sky light on clouds", Float) = 0.9
        _GOMulti ("Sunlight scattered round inside", Float) = 0.48
        _GOMacro ("Lighting: share of the cloud's own shape (0 the surface, 1 the cloud)", Float) = 0.55
        _GOMacroSide ("Lighting: how much the cloud's sides lean out", Float) = 1.0
        _GOCrease ("Crease shading", Float) = 0.35
        _GOSelfShadow ("Shade from cloud between a puff and the sun", Float) = 0.55
        _GOSilver ("Silver lining: edge glow with the sun or moon behind", Float) = 1.4
        _GOSilverG ("Silver lining: how tight round the light (0 to 1)", Float) = 0.75
        _GOGlow ("Overcast glow: light the packed layer gives off, against the haze", Float) = 0.35
        _GOWetTint ("Rain and storm clouds: a cool, wet blue (multiplier at full storm)", Vector) = (0.5, 0.72, 1.2, 0)
        _GOMoonK ("Moonlight on the clouds, against the sun's", Float) = 10
        _GOMoonRim ("Night: moonlit edges", Float) = 5
        _GODebug ("Look-dev: 1 normal, 2 distance bands, 3 height in cloud, 4 coverage, 5 crease, 6 pixels the full-size re-trace would take", Float) = 0
        _GOUpDepth ("Upsample: keep near and far clouds apart (0 plain bilinear)", Float) = 1
        _GOMoonInner ("Night: moonlit edges inside the outline, share", Float) = 0.15
        _GOMoonFace ("Night: moonlit faces", Float) = 0.6
        _GONightMatch ("Night: shadowed cloud against the sky behind it (1 the same)", Float) = 0.9
        _GOAerial ("Haze: distance at which a cloud is 63% faded into the sky, metres", Float) = 16000
        _GOHorizonBand ("Sky.shader's: height of the fade into the haze (sine of the angle)", Float) = 0.087
        _GOGlowKeep ("Sky.shader's: how much of the sun's glow survives the fade", Float) = 0.8
        _GOGlowPower ("Sky.shader's: tightness of the glow that survives", Float) = 16
        _GOOvercastTop ("Sky.shader's: thick weather's zenith against the horizon", Float) = 1.25
    }
    SubShader
    {
        CGINCLUDE
        #pragma target 4.5
        #include "UnityCG.cginc"
        #include "SkyCommon.cginc"
        #include "GoTail.cginc"
        #include "PuffGen.cginc"

        float4x4 _GOInvViewProj;
        float4 _GOBufSize;    // x, y the buffer's size in pixels, z its focal length in pixels
        Texture2D _GOPuffN, _GOPuffT;
        // The full-size re-trace of the edges (PuffTrace.compute's Refine), when the trace is smaller than the screen:
        // coverage -1 where a pixel wasn't re-traced.
        Texture2D _GOPuffN2, _GOPuffT2;
        float _GORefine;
        SamplerState sampler_linear_clamp;

        float _GOUpDepth, _GODebug;
        float4 _GOTraceSize;  // the trace's size in pixels (it can be smaller than the buffer), and its inverse
        #include "PuffEdge.cginc"

        // Coverage at a screen position: the re-traced pixel's own where there is one, else the trace's, blended.
        float CovAt(float2 pos)
        {
            [branch] if (_GORefine > 0.5)
            {
                float w = _GOPuffN2.Load(int3(int2(pos), 0)).w;
                if (w >= 0) return w;
            }
            return _GOPuffN.SampleLevel(sampler_linear_clamp, pos / _GOBufSize.xy, 0).w;
        }

        // The trace's results at this pixel, from the four nearest trace pixels: coverage blended smoothly (soft, never
        // blocky, edges), the rest weighted by coverage, and a little by depth near the nearest surface.
        bool Upsample(float2 pos, out float4 nc, out float4 tt)
        {
            float2 tp = pos * _GOTraceSize.xy / _GOBufSize.xy - 0.5;
            int2 b0 = int2(floor(tp));
            float2 f = tp - b0;
            int2 hi = int2(_GOTraceSize.xy) - 1;
            float4 N[4], T[4];
            float W[4];
            float alpha = 0, tRef = 1e30;
            [unroll] for (int k = 0; k < 4; k++)
            {
                int2 o = int2(k & 1, k >> 1);
                int2 q = clamp(b0 + o, 0, hi);
                N[k] = _GOPuffN.Load(int3(q, 0));
                T[k] = _GOPuffT.Load(int3(q, 0));
                W[k] = (o.x ? f.x : 1 - f.x) * (o.y ? f.y : 1 - f.y);
                alpha += W[k] * N[k].w;
                if (N[k].w > 0.002) tRef = min(tRef, T[k].x);
            }
            nc = 0; tt = 0;
            if (alpha <= 0.002) return false;
            float3 n = 0;
            float4 t = 0;
            float sw = 0;
            [unroll] for (int j = 0; j < 4; j++)
            {
                // A gentle depth term: a hard one would make the line where a near cloud crosses a far one follow the trace's
                // pixel grid (steps).
                float dz = abs(T[j].x - tRef) / (0.25 * tRef + 1);
                float w = W[j] * N[j].w / (1 + _GOUpDepth * dz * dz) + 1e-6 * (N[j].w > 0.002);
                n += N[j].xyz * w;
                t += T[j] * w;
                sw += w;
            }
            nc = float4(normalize(n + 1e-7), alpha);
            tt = t / max(sw, 1e-9);
            return true;
        }

        // How much the pixel sits on the cloud's outer outline, on something big enough to glow: 1 on it, 0 a few trace
        // pixels in. From the trace's coverage around it, so an outline inside the cloud (a lobe over the cloud behind it)
        // counts as inside: only the outer outline glows, the way a real silver lining does. Very low coverage around means
        // a sliver or a wisp a pixel or two across, which hits and misses along its length, so a glow on it shows as bright
        // dashes (owner: by a low moon); those keep a little glow only.
        float OuterEdge(float2 pos)
        {
            // In screen pixels: a few wide at any trace size (measured in trace pixels it doubled at half size, a thick band).
            float sum = 0;
            [unroll] for (int k = 0; k < 6; k++)
            {
                float a = k * 1.0471976;
                float2 o = float2(cos(a), sin(a));
                sum += CovAt(pos + o * 1.5);
                sum += CovAt(pos + float2(o.x * 0.866 - o.y * 0.5, o.x * 0.5 + o.y * 0.866) * 3.5);
            }
            float around = sum / 12;
            return smoothstep(0.03, 0.4, 1 - around) * lerp(0.12, 1.0, smoothstep(0.08, 0.3, around));
        }
        // The same thinness test for the day's glow: 1 on a cloud's body and its outline, low on slivers and wisps.
        float Body(float2 pos)
        {
            float sum = 0;
            [unroll] for (int k = 0; k < 6; k++)
            {
                float a = k * 1.0471976;
                sum += CovAt(pos + float2(cos(a), sin(a)) * 2.5);
            }
            return lerp(0.12, 1.0, smoothstep(0.08, 0.3, sum / 6));
        }
        float _GOMacro, _GOMacroSide, _GOCrease, _GOSelfShadow, _GOSilver, _GOSilverG, _GOAerial, _GONightMatch;
        float _GOHorizonBand, _GOGlowKeep, _GOGlowPower, _GOOvercastTop;
        float _GOSunK, _GOSkyK, _GOMulti;
        sampler2D _GOSkyLut;
        float4 _GONightSky, _GOWetTint;
        float _GOGlow, _GOHaze, _GOMoonK, _GOMoonRim, _GOMoonInner, _GOMoonFace;
        float _GOExposure, _GOSaturation;
        float _GOCapture;   // the sky capture draws (SkyCapture.cs): no tail, it inverts the curve

        struct v2fFull { float4 pos : SV_POSITION; };
        v2fFull vertFull(uint vid : SV_VertexID)
        {
            v2fFull o;
            float2 uv = float2((vid << 1) & 2u, vid & 2u);
            o.pos = float4(uv * 2 - 1, 0.5, 1);
            return o;
        }

        float3 Misc(int index) { return tex2Dlod(_GOSkyLut, float4(GoMiscUv(index), 0, 0)).rgb; }


        float3 ToScreen(float3 L)
        {
            float3 m = 1.0 - exp(-max(L, 0) * _GOExposure);
            float lum = dot(m, float3(0.2126, 0.7152, 0.0722));
            m = max(0, lerp(lum.xxx, m, _GOSaturation));
            return pow(m, 1.0 / 2.2) + (_GOCapture < 0.5 ? GoTailAdd(max(L, 0) * _GOExposure) : 0);   // the tail (GoTail.cginc)
        }

        // The sky behind a cloud, on screen, as Sky.shader draws it (without stars and discs): the lookup, thick weather
        // and the fade into the haze at the horizon.
        float3 SkyBehind(float3 view, float storm, float over)
        {
            float3 sunDir = normalize(_GOSunDir.xyz);
            float3 col = ToScreen(tex2Dlod(_GOSkyLut, float4(GoLutUv(view, sunDir), 0, 0)).rgb + _GONightSky.rgb);
            float3 hz = ToScreen(Misc(GO_MISC_HAZE) + _GONightSky.rgb);
            float thick = max(smoothstep(0.5, 1.0, _GOHaze) * (1.0 - 0.6 * storm), over);
            col = lerp(col, hz * lerp(1.0, _GOOvercastTop, saturate(view.y)), thick);
            float glow = pow(saturate(dot(view, sunDir)), _GOGlowPower) * step(-0.05, sunDir.y);
            col = lerp(col, hz, over * (1.0 - smoothstep(0.0, 0.14, view.y)) * (1.0 - _GOGlowKeep * glow));
            float band = (1.0 - smoothstep(0.0, _GOHorizonBand, view.y)) * (1.0 - _GOGlowKeep * glow) * (1.0 - GoTwilightWindow(sunDir.y));
            return view.y >= 0 ? lerp(col, hz, band) : hz;
        }

        float4 fragLight(v2fFull i) : SV_Target
        {
            int2 px = int2(i.pos.xy);
            if (_GODebug > 5.5 && _GODebug < 6.5) return PuffIsEdge(i.pos.xy, _GOTraceSize.xy, _GOBufSize.xy) ? float4(1, 0, 0, 1) : float4(0, 0, 0, 1);
            // A re-traced pixel takes its own ray; the rest the trace's, upsampled.
            float4 nc = 0, tt = 0;
            bool own = false;
            [branch] if (_GORefine > 0.5)
            {
                nc = _GOPuffN2.Load(int3(px, 0));
                if (nc.w >= 0)
                {
                    if (nc.w <= 0.002) return 0;
                    tt = _GOPuffT2.Load(int3(px, 0));
                    own = true;
                }
            }
            // Not "!own && !Upsample(...)": HLSL's && evaluates both sides, so Upsample's outputs replaced every re-traced
            // pixel's own values, and the re-trace only ever cut pixels to empty (a hard step against the upsampled ramp:
            // owner: jagged edges, popping).
            if (!own)
            {
                if (!Upsample(i.pos.xy, nc, tt)) return 0;
            }
            float alpha = nc.w;
            float t = tt.x, hf = tt.y, occ = tt.z, crease = tt.w;
            float3 n = normalize(nc.xyz + 1e-6);
            [branch] if (_GODebug > 0.5)
            {
                float3 dc = _GODebug < 1.5 ? n * 0.5 + 0.5 : _GODebug < 2.5 ? frac(t / 250.0).xxx : _GODebug < 3.5 ? hf.xxx
                          : _GODebug < 4.5 ? alpha.xxx : crease.xxx;
                return float4(dc, 1);
            }

            // The view ray through this pixel.
            float2 uv = (px + 0.5) / _GOBufSize.xy;
        #if UNITY_UV_STARTS_AT_TOP
            float2 ndc = float2(uv.x * 2 - 1, 1 - uv.y * 2);
        #else
            float2 ndc = uv * 2 - 1;
        #endif
            float4 wp = mul(_GOInvViewProj, float4(ndc, 0.5, 1));
            float3 rd = normalize(wp.xyz / wp.w - _GOEye.xyz);
            float3 p = _GOEye.xyz + rd * t;

            bool sunUp = _GOSunDir.y > -0.12;
            float3 lW = sunUp ? normalize(_GOSunDir.xyz) : -normalize(_GOSunDir.xyz);
            float3 light = sunUp ? Misc(GO_MISC_SUN) : Misc(GO_MISC_MOON) * _GOMoonK;   // at night the moon lights them
            float dip = sqrt(2.0 * max(p.y, 1.0) / 6.371e6);   // the earth's shadow reaches the bases first
            light *= sunUp ? smoothstep(-dip - 0.006, -dip + 0.012, _GOSunDir.y) : smoothstep(-0.12, -0.22, _GOSunDir.y);   // the moon takes over gradually
            float3 haze = Misc(GO_MISC_HAZE) + _GONightSky.rgb;
            float3 skyTop = Misc(GO_MISC_AMBIENT);
            skyTop = lerp(dot(skyTop, float3(0.3, 0.5, 0.2)), skyTop, 1.15);   // shadows take the sky's colour, a little richer
            float storm = _GOPuffD.y, over = _GOPuffD.z;

            // The cloud's own shape, from the density field its spheres are sized by: its sides point down the density's
            // slope, its top up, its base down. The light follows this, so a bump doesn't get a dark side of its own.
            float2 qm = (p.xz - _GOPuffC.xy) / _GOPuffA.y;
            float tm = _GOPuffC.z;
            uint sm = (uint)_GOPuffB.w;
            const float em = 0.08;   // noise units: about 340 m
            float d0 = Fbm(qm, tm, sm, 2);
            float2 grad = float2(Fbm(qm + float2(em, 0), tm, sm, 2) - d0, Fbm(qm + float2(0, em), tm, sm, 2) - d0) / em;
            float3 nM = normalize(float3(-grad.x * _GOMacroSide, lerp(-0.7, 1.0, hf), -grad.y * _GOMacroSide));
            float3 nL = normalize(lerp(n, nM, _GOMacro));
            float macroNdl = saturate(dot(nM, lW) * 0.65 + 0.35);
            float puffNdl = saturate(dot(n, lW) * 0.5 + 0.5);
            float ndl = lerp(lerp(macroNdl * puffNdl, macroNdl, 0.65 * macroNdl), saturate((dot(n, lW) + 0.4) / 1.4), 1 - _GOMacro);
            float shade = 1 - _GOSelfShadow * occ;
            // The bottom faces away from a low sun: light reaches it only through the cloud.
            float direct = ndl * shade * lerp(1.0, 0.15, saturate(-nL.y));
            float multi = _GOMulti * lerp(0.3, 1.0, saturate(dot(nL, lW) * 0.6 + 0.5)) * lerp(1.0, 0.6, occ);
            float ao = 1 - _GOCrease * crease * saturate(n.y + 0.7);   // undersides: no crease lines
            float duskBelow = sunUp ? 1 - smoothstep(0.0, 0.25, _GOSunDir.y) : 0;
            float3 below = haze * lerp(0.95, 0.45, duskBelow);   // the underside takes the atmosphere's colour, as the horizon does (owner)
            float3 ambient = lerp(below, skyTop, smoothstep(-0.3, 0.7, nL.y)) * lerp(0.85, 1.0, hf);   // whatever faces down is lit evenly from below
            // Night: the clouds take the sky's colour, lit only by the moon. It starts once the sun's light has left the clouds
            // (about 2 degrees down), before the moon takes over, so the twilight haze never lights them from below.
            float night = saturate((-0.04 - _GOSunDir.y) / 0.1);
            float scatterFloor = lerp(0.28, 0.62, smoothstep(0.0, 0.75, hf)) * (1 - 0.65 * storm) * _GOMacro;
            direct = max(direct, scatterFloor - multi);
            // The silver lining: with the sun (or moon) behind, the cloud's outline glows where it's thin: the edges on the
            // light's side, high on the cloud. Not a base seen edge-on: the light would have to cross the whole cloud to
            // reach it (owner: night clouds lit from below).
            float mu = dot(rd, lW);
            float g = _GOSilverG;
            float hg = (1 - g * g) / pow(max(1e-3, 1 + g * g - 2 * g * mu), 1.5);
            // By day every thin edge toward the sun glows (the owner-approved dusk). By moonlight only the outer outline, a
            // few pixels wide (a thin line on every lobe broke into dots: owner, jagged edges), and never a base: seen
            // edge-on under a low moon, the light would cross the whole cloud to reach it (owner: lit from below).
            // The glow goes where the light is behind (hg is up to 28 times its side value), so thin far clouds near the sun
            // or moon would flash; only clouds a few pixels across get it in full.
            float body = 1;
            [branch] if (mu > 0.3) body = Body(i.pos.xy);
            float edge = pow(1 - saturate(dot(n, -rd)), 3) * body;
            float baseGate = 1;
            [branch] if (night > 0)
            {
                float edgeN = OuterEdge(i.pos.xy) * lerp(0.35, 1.0, pow(1 - saturate(dot(n, -rd)), 2));
                edge = lerp(edge, edgeN, night);
                baseGate = lerp(1, smoothstep(-0.55, -0.05, n.y), night);
            }
            // Not on edges turned away from the light.
            float facing = saturate(1 + 2.5 * dot(n, lW)) * baseGate;
            float silver = hg * edge * facing * (1 - occ) * (1 - 0.8 * storm);   // storm rims are too thick to glow
            // Weather (all zero in fair weather). Rain-heavy cloud is darker the lower you look; sunlit tops stay white.
            float low = 1 - smoothstep(0.0, 0.7, hf);
            float albedo = lerp(1.0, lerp(0.7, 0.28, low), _GOPuffD.w);
            light *= lerp(1.0, lerp(0.55, 0.25, low), storm);
            ambient *= lerp(1.0, 0.6, storm);
            // Packed into an overcast, each cloud is shaded by the others: less direct sun, and the light all around is the
            // overcast's own bright grey (the haze, which the lookup greys under an overcast).
            light *= lerp(1.0, 0.5, over);
            ambient = lerp(ambient, haze * 1.25, 0.45 * over * (1 - 0.6 * storm));
            float3 L = albedo * (light * _GOSunK * (direct + multi) + ambient * lerp(_GOSkyK, 0.6, storm) * ao)
                     + light * _GOSilver * _GOSunK * 0.25 * silver;
            L += haze * _GOGlow * over * lerp(1.0, 0.75, low) * (1.0 - 0.75 * storm);   // an overcast glows; storm clouds stay dark
            L *= lerp(float3(1, 1, 1), _GOWetTint.rgb, saturate(storm * 1.4));          // rain and storm clouds read wet
            float3 sky = SkyBehind(rd, storm, over);
            float3 col = ToScreen(L);
            // Night (owner): the clouds stand in shadow, the sky's own colour, and only what the moon lights shows: their
            // edges toward it, a little of their tops, and the silver lining when it's behind them.
            // The outline toward the moon brightest; the lobes' own edges toward it softly (a wide falloff, not a line); and
            // the faces it shines on, a little.
            float ndlM = saturate(dot(n, lW));
            float rim = edge * ndlM + _GOMoonInner * pow(1 - saturate(dot(n, -rd)), 2) * ndlM;
            float3 Lmoon = light * _GOSunK * (_GOMoonRim * rim + _GOMoonFace * ndlM * ndlM * shade + _GOSilver * 0.25 * silver) * (1 - 0.8 * storm);
            float3 colNight = sky * _GONightMatch + ToScreen(Lmoon);
            col = lerp(col, colNight, night);
            // Distance: far clouds fade into the sky behind them (the haze at the horizon), as the land does; thick weather
            // brings the haze nearer. By the edge of the drawn field they're gone, so nothing cuts off there.
            float aer = _GOAerial * lerp(1.0, 0.35, saturate(_GOHaze) * (1 - 0.6 * storm));
            float far = 1 - exp(-pow(t / aer, 1.5));
            float reach = length(p.xz - _GOEye.xz);
            far = max(far, smoothstep(0.7 * _GOPuffFade.z, 0.95 * _GOPuffFade.z, reach));
            col = lerp(col, sky, far);
            return float4(col * alpha, alpha);
        }
        ENDCG

        Pass
        {
            Name "Light"
            Cull Off ZWrite Off ZTest Always
            CGPROGRAM
            #pragma vertex vertFull
            #pragma fragment fragLight
            ENDCG
        }
    }
}
