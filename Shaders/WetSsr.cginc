// The wet reflections (Wet.shader passes 10 to 17, recorded by Wetness.cs's RecordSsr at AfterLighting, before the linear
// encode, in the light the path works in). Included into those passes after Wet.shader's CGINCLUDE, whose helpers and
// uniforms it uses (LinearZ, WorldAt, ToPixel, SsrWeight, the _GOWet* vectors).
//
// Why it replaced passes 7 to 9 (kept as the old path, Wetness.SsrOld): the owner's wet road at night showed every lamp's
// streak made of rows of dots and chevrons with colour fringes. Three things made them. The trace marched a fixed 12 to 40
// steps along rays that cross the screen (100 px apart near the end at 1440 rows), each pixel's steps shifted by interleaved
// gradient noise and never resolved: a lamp head or a window a few dozen pixels tall was hit by the pixels whose steps
// happened to land on it, in IGN's diagonal pattern, so the mirror image itself was a stipple. The ripples and bumps the
// wet pass draws are resolved at a few pixels each, and every pixel's ray took its own normal: at a grazing view a normal
// turned by a degree moves the reflected ray by two, so the image scattered up and down the screen in dots and the rings'
// arcs. And the streak blurred that with a comb of 6 taps a side, then 6 more at six times the spacing, which repeated
// the dots in rows instead of smoothing them. An offline mirror of the old trace on a synthetic street (a lamp head 25 m
// off, windows 70 m off) found 6 of 58 lamp texels and 31 of 140 window texels, in that pattern.
//
// The new path, per camera:
//   10, 11  A hierarchical depth (Hi-Z): each cell the closest view depth over it, at the trace's size (the closest of each
//           2x2 at half size) padded to a multiple of 128, 8 levels. Each level is drawn into its own target and copied into
//           a mip of one texture (a texture can't be read and drawn at once).
//   12      The trace: the mirror ray of each smooth wet pixel through the Hi-Z (Uludag's and FidelityFX's traversal in
//           screen space, depth as 1/z, which runs linearly along the screen): a cell the ray passes in front of is skipped
//           whole and the level goes up; a cell it reaches goes down a level, to a single texel. Nothing is stepped over, so
//           there is no jitter and nothing to resolve: the image is exact to a texel and the same every frame. The hit is
//           accepted by how far the ray is behind what's drawn there (the thickness), faded at the screen's edges, at the
//           reach, for back faces and for rays toward the camera, and its colour read bilinear from the lit frame. The
//           normal the ray takes is the G-buffer's averaged over 5x5 pixels of the same surface, and the turn the average
//           loses goes into the lobe's roughness (Toksvig): resolved ripples and bumps widen the reflection's lobe instead of
//           scattering its rays. Out: rgb the colour x the confidence, a the confidence; and the hit's distance, the
//           lobe's roughness (0 where nothing was traced) and the surface's plane, which the later passes take from here.
//   13      Temporal: each traced texel blends into its history (this frame's share _GOSsrTemporal.x), reprojected by where
//           the reflected point was last frame (the point along the view ray as far as the surface plus the hit's
//           distance: a mirror's image moves with the reflected thing's depth, not the surface's; a miss by the surface's),
//           only from history texels on this texel's plane, and clipped to this frame's 3x3 mean +- _GOSsrTemporal.z sd. A
//           camera jump or a gap resets it (Wetness.cs). Out: the history, (rgb x conf, conf) and (v, v/z, v x, v y) with
//           v 1 (zero untraced): the sums the filter's levels average.
//   14      Pyramids of the history, one down the columns (each level halves the rows) and one along the rows (of pass 15's
//           sums, each level halving the columns), each level the [1 3 3 1] / 8 of the one below: smooth bumps 2^k wide.
//   15      The lobe along the screen's vertical: GGX's marginal in the plane of incidence, (1 + y^2/s^2)^-1.5 with s = 2a
//           radians (a reflected ray turns twice the half vector), built as a mix of the column pyramid's levels read
//           centred on the texel, B(k - log2 s) (a cone traced through the levels): every level is a box-like average of
//           every texel under it, so nothing is skipped or repeated, and the mix falls smoothly from the centre with no
//           rings or bands. Only reads on this texel's plane count (rebuilt from their mean 1/z at their centre of traced
//           texels, both exact for a plane), and it's normalised convolution: a read with no traced texels on this plane
//           adds no data, so a puddle's edge doesn't darken it and a car's reflection doesn't bleed onto the road's.
//   16      Across, along the rows over 15's sums, with s = 2a n.v (a tilt across the plane of incidence turns the reflected
//           ray by 2 n.v as much) and the lobe's own profile through its centre, (1 + x^2/s^2)^-2: at a grazing view the
//           lobe is 1/n.v times taller than wide, the streak of a lamp on a wet road. For a surface whose plane of incidence isn't vertical on screen (a wall, a car's side) the two axes take
//           the ellipse's extent on each. Out: (rgb x conf, conf) as means over traced texels, -1 untraced.
//   17      Onto RT3 through Unity's environment term, upsampled from the trace's size by the 2x2 texels on this pixel's
//           plane: + w x (spec x hit - conf x probe), as the old pass 9.
// The kernel is normalised, so the filter only moves light: a lamp's streak holds the lamp's reflected energy (HDR, up to
// 256 a channel as before).
// Coordinates: a full-size pixel p has its centre at p + 0.5 (WorldAt, ToPixel). The trace's texel q stands for the
// full-size pixel q x scale (its surface, depth and normal); as a position, continuous trace coordinates c (texel centres
// at q + 0.5) map to full-size (c - 0.5) x scale + 0.5. The Hi-Z covers full-size pixels exactly: its cell coordinate is
// the full-size position / scale.

float4 _GOSsrHiZInfo;    // x the Hi-Z's top level
float4 _GOSsrTemporal;   // x this frame's share, y 1: the history is valid, z the clip's half width (sd)
float4 _GOSsrPrevCam;    // last frame's camera position
float4 _GOSsrPrevRight, _GOSsrPrevUp, _GOSsrPrevFwd;   // last frame's axes; w of right tan(half fov x), of up tan(half fov y)
float4 _GOSsrLobe;       // x the top level down the columns, y along the rows
float4 _GOSsrPyr;        // a pyramid level's build: x 0 down the columns, 1 along the rows; y the source's extent that way

Texture2D<float> _GOSsrHiZ;      // the Hi-Z, mips
Texture2D<float> _GOSsrHiZSrc;   // the level a Hi-Z build pass reads
Texture2D<float4> _GOSsrColor;   // the lit frame, full size
// Pairs of float4s packed into one target as 8 halves (each pass binds at most 13 textures, and draws one target):
Texture2D<int4> _GOSsrT;         // the trace: (rgb colour x confidence, confidence), (the hit's distance in m, 0 none; the
                                 // lobe's roughness a, 0 not traced; the surface's plane normal, octahedral)
Texture2D<int4> _GOSsrHist;      // last frame's history: (rgb x conf, conf), (v, v/z, v x, v y) with v 1 traced, 0 not
Texture2D<int4> _GOSsrSrc;       // a pyramid level's build: the level below
// The filter's pyramids, down the columns (level 0 the history) and along the rows (level 0 the vertical pass's sums).
Texture2D<int4> _GOSsrY0, _GOSsrY1, _GOSsrY2, _GOSsrY3, _GOSsrY4, _GOSsrY5, _GOSsrY6, _GOSsrY7, _GOSsrY8, _GOSsrY9, _GOSsrY10;
Texture2D<int4> _GOSsrX0, _GOSsrX1, _GOSsrX2, _GOSsrX3, _GOSsrX4, _GOSsrX5, _GOSsrX6, _GOSsrX7, _GOSsrX8;
Texture2D<float4> _GOSsrH;       // the filtered reflection at the trace's size
Texture2D<float4> _CameraReflectionsTexture;   // what Unity's reflections pass added to this pixel (HDR: raw)
SamplerState go_linear_clamp_sampler;

int SsrScale() { return max(1, (int)_GOWetTrace.z); }
int2 SsrTraceSize() { return int2(_GOWetTrace.xy); }
int2 SsrLim() { return int2(_GOWetClip.zw) - 1; }

// WorldAt at a continuous full-size position (a pixel's centre at +0.5).
float3 SsrWorldAtC(float2 c, float z) { return WorldAt(c - 0.5, z); }
float2 SsrTrToFull(float2 c) { return (c - 0.5) * SsrScale() + 0.5; }
// Two float4s in an int4 (8 halves), and back.
int2 SsrPack(float4 v)
{
    return asint(uint2(f32tof16(v.x) | (f32tof16(v.y) << 16), f32tof16(v.z) | (f32tof16(v.w) << 16)));
}
float4 SsrUnpack(int2 p)
{
    uint2 u = asuint(p);
    return float4(f16tof32(u.x), f16tof32(u.x >> 16), f16tof32(u.y), f16tof32(u.y >> 16));
}
// Whether a trace texel was traced (its roughness, the second half of z, above 0).
bool SsrTraced(int4 t) { return f16tof32(asuint(t.z) >> 16) > 0; }
// A unit normal in two numbers (octahedral).
float2 SsrOctEnc(float3 n)
{
    n /= abs(n.x) + abs(n.y) + abs(n.z);
    return n.z >= 0 ? n.xy : (1 - abs(n.yx)) * (n.xy >= 0 ? 1 : -1);
}
float3 SsrOctDec(float2 e)
{
    float3 n = float3(e, 1 - abs(e.x) - abs(e.y));
    float t = saturate(-n.z);
    n.xy += n.xy >= 0 ? -t : t;
    return normalize(n);
}

// Last frame's camera: a world position's full-size pixel position and view depth, and back.
float2 SsrPrevToPixel(float3 x, out float zf)
{
    float3 d = x - _GOSsrPrevCam.xyz;
    zf = dot(d, _GOSsrPrevFwd.xyz);
    float vx = dot(d, _GOSsrPrevRight.xyz) / zf, vy = dot(d, _GOSsrPrevUp.xyz) / zf;
    return float2((vx / _GOSsrPrevRight.w + 1) * 0.5 * _GOWetClip.z, (1 - _GOWetRow0Up * vy / _GOSsrPrevUp.w) * 0.5 * _GOWetClip.w);
}
float3 SsrPrevWorldAtC(float2 c, float z)
{
    float vx = (2 * c.x / _GOWetClip.z - 1) * _GOSsrPrevRight.w;
    float vy = _GOWetRow0Up * (1 - 2 * c.y / _GOWetClip.w) * _GOSsrPrevUp.w;
    return _GOSsrPrevCam.xyz + z * (_GOSsrPrevFwd.xyz + vx * _GOSsrPrevRight.xyz + vy * _GOSsrPrevUp.xyz);
}

// The surface's own plane from the depth (the G-buffer's normal carries the ripples and bumps): each way the neighbour
// nearer in depth, so an edge doesn't bend it; facing the camera. Where neither neighbour on an axis is on this surface
// (a thin thing), the G-buffer's.
float3 SsrGeoNormal(int2 p, float z, float3 P, float3 nFallback)
{
    int2 lim = SsrLim();
    int2 pl = clamp(p - int2(1, 0), int2(0, 0), lim), pr = clamp(p + int2(1, 0), int2(0, 0), lim);
    int2 pd = clamp(p - int2(0, 1), int2(0, 0), lim), pu = clamp(p + int2(0, 1), int2(0, 0), lim);
    float zl = LinearZ(_GOWetDepth.Load(int3(pl, 0))), zr = LinearZ(_GOWetDepth.Load(int3(pr, 0)));
    float zd = LinearZ(_GOWetDepth.Load(int3(pd, 0))), zu = LinearZ(_GOWetDepth.Load(int3(pu, 0)));
    float tol = 0.1 * z + 0.05;
    bool xr = abs(zr - z) <= abs(zl - z), yu = abs(zu - z) <= abs(zd - z);
    if (min(abs(zr - z), abs(zl - z)) > tol || min(abs(zu - z), abs(zd - z)) > tol) return nFallback;
    float3 dx = xr ? WorldAt(pr, zr) - P : P - WorldAt(pl, zl);
    float3 dy = yu ? WorldAt(pu, zu) - P : P - WorldAt(pd, zd);
    float3 n = cross(dy, dx);
    float l = length(n);
    if (l < 1e-10) return nFallback;
    n /= l;
    return dot(n, _GOWetCam.xyz - P) < 0 ? -n : n;
}

// The lobe's scale on screen (trace texels): x across, y down the columns. GGX's half vectors spread by a (slope); the
// reflected ray turns twice as far in the plane of incidence and 2 n.v as far across it. Seen from the camera, a turn e at
// the surface moves the reflected point (the virtual image, d_s + d_h away along the unfolded ray) by e d_h / (d_s + d_h):
// what's near the surface reflects sharp (a pole's foot in a puddle), what's far as wide as the lobe; a miss counts as far.
// The plane of incidence holds the normal, so on screen the long axis is the normal's projection at P; a lobe whose long
// axis isn't vertical on screen takes the ellipse's extent on each axis. Texels per radian from the projection there.
float2 SsrLobeScale(float3 P, float3 Ng, float alpha, float hitDist)
{
    float3 V = normalize(P - _GOWetCam.xyz);
    float nv = max(abs(dot(Ng, V)), 0.03);
    float z0, z1;
    float2 a = ToPixel(P, z0), b = ToPixel(P + Ng * (0.05 * z0), z1);
    float2 m = b - a;
    float lm = length(m);
    m = lm > 1e-5 ? m / lm : float2(0, 1);
    float3 d = P - _GOWetCam.xyz;
    float vx = dot(d, _GOWetRight.xyz) / z0, vy = dot(d, _GOWetUp.xyz) / z0;
    float ppx = 0.5 * _GOWetTrace.x / _GOWetRight.w * (1 + vx * vx), ppy = 0.5 * _GOWetTrace.y / _GOWetUp.w * (1 + vy * vy);
    float k = hitDist > 0 ? clamp(hitDist / (length(P - _GOWetCam.xyz) + hitDist), 0.1, 1) : 1;
    float smaj = 2 * alpha * k, smin = smaj * nv;
    return float2(sqrt(smaj * smaj * m.x * m.x + smin * smin * m.y * m.y) * ppx, sqrt(smaj * smaj * m.y * m.y + smin * smin * m.x * m.x) * ppy);
}

// Whether a read at continuous full-size position c whose mean 1/z is w lies on the plane (P, n): 1 on it, fading to 0 a
// couple of percent of its distance off it.
float SsrOnPlane(float2 c, float w, float3 P, float3 n)
{
    float3 X = SsrWorldAtC(c, 1 / max(w, 1e-6));
    float tol = 0.02 * length(X - _GOWetCam.xyz) + 0.05;
    return saturate(2 - 2 * abs(dot(X - P, n)) / tol);
}

// ---- 10: the Hi-Z's first level (the trace's size, padded): the closest view depth over each texel's pixels; the sky and
// the padding far.
float FragSsrHiZ0(v2f i) : SV_Target
{
    int2 q = int2(i.pos.xy);
    if (any(q >= SsrTraceSize())) return 1e6;
    int scale = SsrScale();
    int2 lim = SsrLim();
    float zmin = 1e6;
    [unroll] for (int j = 0; j < 2; j++)
    [unroll] for (int m = 0; m < 2; m++)
    {
        if (j < scale && m < scale)
        {
            float raw = _GOWetDepth.Load(int3(min(q * scale + int2(m, j), lim), 0));
            zmin = min(zmin, Background(raw) ? 1e6 : LinearZ(raw));
        }
    }
    return zmin;
}

// ---- 11: a Hi-Z level from the one below (sizes halve exactly: padded).
float FragSsrHiZk(v2f i) : SV_Target
{
    int2 c = int2(i.pos.xy) * 2;
    float a = _GOSsrHiZSrc.Load(int3(c, 0)), b = _GOSsrHiZSrc.Load(int3(c + int2(1, 0), 0));
    float d = _GOSsrHiZSrc.Load(int3(c + int2(0, 1), 0)), e = _GOSsrHiZSrc.Load(int3(c + int2(1, 1), 0));
    return min(min(a, b), min(d, e));
}

// ---- 12: the trace
struct SsrTraceOut { float4 c, aux; };
SsrTraceOut SsrTrace(int2 q)
{
    SsrTraceOut o;
    o.c = 0; o.aux = 0;
    int scale = SsrScale();
    int2 lim = SsrLim();
    int2 p = min(q * scale, lim);
    if (SsrWeight(p) <= 0) return o;
    float raw = _GOWetDepth.Load(int3(p, 0));
    if (Background(raw)) return o;
    float z = LinearZ(raw);
    float3 P = WorldAt(p, z);
    float3 N0 = normalize(_GOGBuf2.Load(int3(p, 0)).xyz * 2 - 1);
    float3 Ng = SsrGeoNormal(p, z, P, N0);
    float s = _GOGBuf1.Load(int3(p, 0)).a, ag = (1 - s) * (1 - s);

    // The normal over 5x5 pixels of this surface (9 reads 2 pixels apart, on its plane, within about 45 degrees of it), and
    // what averaging loses: the mean of unit normals is shorter than 1 by about the slopes' variance per axis, which GGX's
    // a^2 takes twice (Toksvig).
    float3 nsum = N0;
    float cnt = 1;
    [unroll] for (int j = -1; j <= 1; j++)
    [unroll] for (int m = -1; m <= 1; m++)
    {
        if (j != 0 || m != 0)
        {
            int2 pp = clamp(p + int2(m, j) * 2, int2(0, 0), lim);
            float zz = LinearZ(_GOWetDepth.Load(int3(pp, 0)));
            float3 nn = normalize(_GOGBuf2.Load(int3(pp, 0)).xyz * 2 - 1);
            float off = abs(dot(WorldAt(pp, zz) - P, Ng));
            if (off < 0.02 * z + 0.02 && dot(nn, Ng) > 0.7) { nsum += nn; cnt += 1; }
        }
    }
    float ln = length(nsum);
    float len = ln / cnt;
    float3 N = ln > 1e-6 ? nsum / ln : N0;
    float alpha = max(1e-3, sqrt(min(1, ag * ag + 2 * saturate(1 - len) / max(len, 0.5))));
    o.aux = float4(0, alpha, SsrOctEnc(Ng));

    float3 V = normalize(P - _GOWetCam.xyz);
    float3 R = reflect(V, N);
    float rn = dot(R, Ng);
    if (rn < 0.02) R = normalize(R + Ng * (0.02 - rn));   // a facet turned so far its mirror ray dives: let it graze
    float rf = dot(R, _GOWetFwd.xyz);
    float L = _GOWetSsr.y;
    if (rf < 0) L = min(L, (z - 1.5 * _GOWetClip.x) / -rf);   // its end stays in front of the camera
    if (L < 0.2) return o;
    float3 P0 = P + Ng * (0.01 + 0.002 * z);
    float z0, z1;
    float2 f0 = ToPixel(P0, z0), f1 = ToPixel(P0 + R * L, z1);
    float2 s0 = f0 / scale, d = (f1 - f0) / scale;   // Hi-Z cells (trace texels), continuous
    float w0 = 1 / z0, dw = 1 / z1 - w0;
    float2 ts = float2(SsrTraceSize());
    float2 dsgn = float2(d.x >= 0 ? 1 : -1, d.y >= 0 ? 1 : -1);
    float2 offc = float2(d.x >= 0 ? 1 : 0, d.y >= 0 ? 1 : 0);
    float2 invd = 1 / float2(abs(d.x) > 1e-6 ? d.x : dsgn.x * 1e-6, abs(d.y) > 1e-6 ? d.y : dsgn.y * 1e-6);
    const float eps = 0.01;
    // Out of the start's own texel first.
    float2 tb0 = (floor(s0) + offc + dsgn * eps - s0) * invd;
    float t = min(tb0.x, tb0.y);
    int mip = 0, top = (int)_GOSsrHiZInfo.x, iters = (int)_GOWetSsr.x;
    bool hit = false;
    [loop] for (int k = 0; k < iters; k++)
    {
        if (t > 1) break;   // the reach
        float2 sp = s0 + d * t;
        if (any(sp < 0) || any(sp >= ts)) break;   // off the screen
        float cs = (float)(1 << mip);
        float2 cell = floor(sp / cs);
        float wc = 1 / _GOSsrHiZ.Load(int3(int2(cell), mip));
        float2 tb = ((cell + offc) * cs + dsgn * eps - s0) * invd;
        float txy = min(tb.x, tb.y);
        if (w0 + dw * t > wc)   // in front of everything in the cell
        {
            float tz = dw < 0 ? (wc - w0) / dw : 1e30;   // where it reaches the cell's closest depth, going away
            if (tz < txy)
            {
                t = tz;
                if (mip == 0) { hit = true; break; }
                mip--;
            }
            else
            {
                t = txy;
                mip = min(mip + 1, top);
            }
        }
        else
        {
            if (mip == 0) { hit = true; break; }
            mip--;
        }
    }
    if (!hit) return o;   // a miss: traced, confidence 0 (the probe's reflection stays)

    float2 fh = (s0 + d * t) * scale;   // full size, continuous
    int2 ph = clamp(int2(fh), int2(0, 0), lim);
    float rawh = _GOWetDepth.Load(int3(ph, 0));
    if (Background(rawh)) return o;
    float zh = LinearZ(rawh);
    float zr = 1 / (w0 + dw * t);
    float thick = _GOWetSsr.z * zh + 0.15;
    float conf = 1 - smoothstep(0.5 * thick, thick, zr - zh);   // passed behind something thin
    float tau = abs(z1 - z0) > 1e-4 ? saturate((zr - z0) / (z1 - z0)) : saturate(t);
    float dist = L * tau;
    float3 Nh = normalize(_GOGBuf2.Load(int3(ph, 0)).xyz * 2 - 1);
    conf *= 1 - smoothstep(0.05, 0.25, dot(Nh, R));   // the back of something
    if (dist < 0.3 && dot(Nh, Ng) > 0.9) conf = 0;      // the surface itself
    float2 e = min(fh, _GOWetClip.zw - fh) / (0.06 * _GOWetClip.w);
    conf *= saturate(min(e.x, e.y)) * (1 - smoothstep(0.7 * _GOWetSsr.y, _GOWetSsr.y, dist)) * saturate(1 + 3 * rf);
    float3 c = _GOSsrColor.SampleLevel(go_linear_clamp_sampler, fh / _GOWetClip.zw, 0).rgb;
    c = min(max(0, c), 256);   // NaN to 0; a bulb can't flood the lobe
    o.c = float4(c * conf, conf);
    o.aux.x = conf > 0 ? max(dist, 1e-3) : 0;
    return o;
}
int4 FragSsrTrace(v2f i) : SV_Target
{
    SsrTraceOut o = SsrTrace(int2(i.pos.xy));
    return int4(SsrPack(o.c), SsrPack(o.aux));
}

// ---- 13: temporal
int4 FragSsrTemporal(v2f i) : SV_Target
{
    int2 q = int2(i.pos.xy);
    int4 tq = _GOSsrT.Load(int3(q, 0));
    float4 aux = SsrUnpack(tq.zw);
    if (aux.y <= 0) return 0;
    int2 ts = SsrTraceSize();
    float4 cur = SsrUnpack(tq.xy);
    // This frame's neighbourhood, traced texels only: the history is held to its mean +- the clip's width in sd.
    float4 m1 = 0, m2 = 0;
    float n = 0;
    [unroll] for (int j = -1; j <= 1; j++)
    [unroll] for (int m = -1; m <= 1; m++)
    {
        int4 t = _GOSsrT.Load(int3(clamp(q + int2(m, j), int2(0, 0), ts - 1), 0));
        if (SsrTraced(t))
        {
            float4 x = SsrUnpack(t.xy);
            m1 += x; m2 += x * x; n += 1;
        }
    }
    float4 mu = m1 / n, sd = sqrt(max(0, m2 / n - mu * mu));
    int scale = SsrScale();
    int2 lim = SsrLim();
    int2 p = min(q * scale, lim);
    float z = LinearZ(_GOWetDepth.Load(int3(p, 0)));
    float3 P = WorldAt(p, z);
    float3 Ng = SsrOctDec(aux.zw);
    float4 res = cur;
    if (_GOSsrTemporal.y > 0.5)
    {
        // The reflected point: along the view ray, as far as the surface plus the hit's distance (a mirror's image).
        float3 X = P;
        if (aux.x > 0)
        {
            float3 dv = P - _GOWetCam.xyz;
            float dl = length(dv);
            X = _GOWetCam.xyz + dv * ((dl + aux.x) / dl);
        }
        float zp;
        float2 fp = SsrPrevToPixel(X, zp);
        if (zp > _GOWetClip.x)
        {
            float2 hq = (fp - 0.5) / scale;   // trace texel coordinates (texel q at q)
            int2 b0 = int2(floor(hq));
            float2 f = hq - b0;
            float4 acc = 0;
            float wsum = 0;
            float tol = 0.02 * z + 0.03;
            [unroll] for (int j2 = 0; j2 < 2; j2++)
            [unroll] for (int m2 = 0; m2 < 2; m2++)
            {
                int2 qq = b0 + int2(m2, j2);
                if (all(qq >= 0) && all(qq < ts))
                {
                    int4 h = _GOSsrHist.Load(int3(qq, 0));
                    float4 hb = SsrUnpack(h.zw);
                    if (hb.x > 0.5)
                    {
                        float3 Xh = SsrPrevWorldAtC(float2(qq * scale) + 0.5, hb.x / max(hb.y, 1e-6));
                        float wb = (m2 > 0 ? f.x : 1 - f.x) * (j2 > 0 ? f.y : 1 - f.y);
                        float wt = wb * saturate(1 - abs(dot(Xh - P, Ng)) / tol);
                        acc += wt * SsrUnpack(h.xy);
                        wsum += wt;
                    }
                }
            }
            if (wsum > 0.05)
            {
                float4 h = clamp(acc / wsum, mu - _GOSsrTemporal.z * sd, mu + _GOSsrTemporal.z * sd);
                // a history found only in part (a disocclusion's edge) counts for less
                res = lerp(h, cur, lerp(1, _GOSsrTemporal.x, saturate(wsum * 1.5)));
            }
        }
    }
    return int4(SsrPack(res), SsrPack(float4(1, 1 / z, q + 0.5)));
}

// ---- 14: a pyramid level, down the columns or along the rows: each texel the [1 3 3 1] / 8 of the four below it that way
// (outside the screen nothing, which is no data). Every channel is a sum over traced texels, so the means come out right
// at any level: the colour, the confidence, 1/z, and the centre of what was traced (in trace texels).
int4 FragSsrPyr(v2f i) : SV_Target
{
    int2 c = int2(i.pos.xy);
    int2 ax = _GOSsrPyr.x > 0.5 ? int2(1, 0) : int2(0, 1);
    int at = dot(c, ax) * 2, n = (int)_GOSsrPyr.y;
    float4 a = 0, b = 0;
    [unroll] for (int r = -1; r <= 2; r++)
    {
        int e = at + r;
        if (e >= 0 && e < n)
        {
            int4 t = _GOSsrSrc.Load(int3(c * (int2(1, 1) - ax) + e * ax, 0));
            float w = (r == 0 || r == 1) ? 0.375 : 0.125;
            a += w * SsrUnpack(t.xy);
            b += w * SsrUnpack(t.zw);
        }
    }
    return int4(SsrPack(a), SsrPack(b));
}

// The lobe's profile along an axis as a mix of the pyramid's levels, each read centred on the texel: a level k read is a
// smooth bump 2^k texels wide, and the mix B(k - log2 s) of them follows the target within about a tenth (L1) for any s,
// falling smoothly from the centre with no rings. Down the columns the target is GGX's marginal, (1 + y^2/s^2)^-1.5 (all
// the energy a row of the lobe holds); along the rows it's the 2D lobe's own profile through its centre, (1 + x^2/s^2)^-2:
// the product of two marginals would carry the lobe's sharp centre out along the row in a thin line through every lamp
// (a cross; the offline mirror showed it). B fitted offline (least squares, non-negative, smooth, joint over s from 1 to 64
// texels and the source's phase against the levels), tabulated for u = k - log2 s from -3 by 1/4.
static const float SsrMixDown[37] = {
    0.0022, 0.0034, 0.0055, 0.0090, 0.0145, 0.0231, 0.0374, 0.0575, 0.0823, 0.1177, 0.1755, 0.2594, 0.3775,
    0.5124, 0.5689, 0.5470, 0.4434, 0.2826, 0.1607, 0.0883, 0.0513, 0.0295, 0.0304, 0.0352, 0.0378, 0.0335,
    0.0283, 0.0189, 0.0096, 0.0022, 0, 0, 0, 0, 0, 0, 0 };
static const float SsrMixAcross[37] = {
    0.0027, 0.0054, 0.0088, 0.0145, 0.0239, 0.0388, 0.0597, 0.0913, 0.1420, 0.2176, 0.3135, 0.4182, 0.5065,
    0.5466, 0.5282, 0.4560, 0.3451, 0.2215, 0.1188, 0.0496, 0.0126, 0, 0, 0, 0, 0,
    0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
float SsrMixAt(int k, float ls, bool across)
{
    float u = (k - ls + 3) * 4;
    if (u <= 0 || u >= 36) return 0;
    int j = (int)u;
    float f = u - j;
    return across ? lerp(SsrMixAcross[j], SsrMixAcross[j + 1], f) : lerp(SsrMixDown[j], SsrMixDown[j + 1], f);
}

// A level's size along an axis: ceil(n / 2^k).
int SsrLevelN(int n, int k) { return (n + (1 << k) - 1) >> k; }

// One level's read at the texel's centre q + 0.5, linear along the axis (ax: 0 down the columns, 1 along the rows; exact
// across it, where the levels keep the full size), taken where it lies on this texel's plane: its mean 1/z at its centre
// of traced texels, rebuilt to a point.
void SsrMixRead(Texture2D<int4> t, int k, int ax, int2 q, float wk, float3 P, float3 Ng, inout float4 acc, inout float4 bacc)
{
    if (wk <= 0.003) return;   // the mix's faint ends (normalised convolution: skipping a read biases nothing)
    int qa = ax == 0 ? q.y : q.x;
    int n = SsrLevelN(ax == 0 ? (int)_GOWetTrace.y : (int)_GOWetTrace.x, k);
    float u = (qa + 0.5) / (float)(1 << k) - 0.5;
    int j0 = (int)floor(u);
    float f = u - j0;
    int ja = clamp(j0, 0, n - 1), jb = clamp(j0 + 1, 0, n - 1);
    int4 sa = t.Load(int3(ax == 0 ? int2(q.x, ja) : int2(ja, q.y), 0));
    int4 sb = t.Load(int3(ax == 0 ? int2(q.x, jb) : int2(jb, q.y), 0));
    float4 b = lerp(SsrUnpack(sa.zw), SsrUnpack(sb.zw), f);
    if (b.x < 1e-4) return;
    float pw = SsrOnPlane(SsrTrToFull(b.zw / b.x), b.y / b.x, P, Ng) * wk;
    acc += pw * lerp(SsrUnpack(sa.xy), SsrUnpack(sb.xy), f);
    bacc += pw * b;
}

#define SSR_MIXY(K) if (K <= ky) SsrMixRead(_GOSsrY##K, K, 0, q, SsrMixAt(K, ls, false) / wsum, P, Ng, acc, bacc);
#define SSR_MIXX(K) if (K <= kx) SsrMixRead(_GOSsrX##K, K, 1, q, SsrMixAt(K, ls, true) / wsum, P, Ng, acc, bacc);

// The texel's own surface for the filter passes: its point and plane, and its lobe's scale.
bool SsrFilterSetup(int2 q, out float3 P, out float3 Ng, out float2 sc)
{
    P = 0; Ng = float3(0, 1, 0); sc = 0;
    float4 aux = SsrUnpack(_GOSsrT.Load(int3(q, 0)).zw);
    if (aux.y <= 0) return false;
    int2 p = min(q * SsrScale(), SsrLim());
    P = WorldAt(p, LinearZ(_GOWetDepth.Load(int3(p, 0))));
    Ng = SsrOctDec(aux.zw);
    sc = SsrLobeScale(P, Ng, aux.y, aux.x);
    return true;
}

// ---- 15: the lobe down the columns, at traced texels: the sums (not yet divided) of the history's (rgb x conf, conf) and
// of (v, v/z, v x, v y) under the vertical profile, on this plane.
int4 FragSsrV(v2f i) : SV_Target
{
    int2 q = int2(i.pos.xy);
    float3 P, Ng;
    float2 sc;
    if (!SsrFilterSetup(q, P, Ng, sc)) return 0;
    int ky = (int)_GOSsrLobe.x;
    float ls = clamp(log2(max(sc.y, 0.5)), -1, ky + 2);   // below half a texel the lobe is the texel; past the top level, the top
    float wsum = 0;
    [unroll] for (int k = 0; k <= 10; k++) if (k <= ky) wsum += SsrMixAt(k, ls, false);
    float4 acc = 0, bacc = 0;
    SSR_MIXY(0) SSR_MIXY(1) SSR_MIXY(2) SSR_MIXY(3) SSR_MIXY(4) SSR_MIXY(5) SSR_MIXY(6) SSR_MIXY(7) SSR_MIXY(8) SSR_MIXY(9) SSR_MIXY(10)
    return int4(SsrPack(acc), SsrPack(bacc));
}

// ---- 16: along the rows over the vertical sums; out the reflection (rgb x conf, conf) as means over traced texels, -1
// where nothing was traced.
float4 FragSsrH(v2f i) : SV_Target
{
    int2 q = int2(i.pos.xy);
    float3 P, Ng;
    float2 sc;
    if (!SsrFilterSetup(q, P, Ng, sc)) return float4(0, 0, 0, -1);
    int kx = (int)_GOSsrLobe.y;
    float ls = clamp(log2(max(sc.x, 0.5)), -1, kx + 2);
    float wsum = 0;
    [unroll] for (int k = 0; k <= 8; k++) if (k <= kx) wsum += SsrMixAt(k, ls, true);
    float4 acc = 0, bacc = 0;
    SSR_MIXX(0) SSR_MIXX(1) SSR_MIXX(2) SSR_MIXX(3) SSR_MIXX(4) SSR_MIXX(5) SSR_MIXX(6) SSR_MIXX(7) SSR_MIXX(8)
    return bacc.x > 1e-6 ? acc / bacc.x : 0;
}

// ---- 17: onto RT3, in place of that share of the probes' reflection
float3 SsrFromSrgb(float3 c) { c = saturate(c); return c <= 0.04045 ? c / 12.92 : pow((c + 0.055) / 1.055, 2.4); }
float4 FragSsrComposite(v2f i) : SV_Target
{
    int2 p = int2(i.pos.xy);
    float w = SsrWeight(p);
    if (w <= 0) return 0;
    float raw = _GOWetDepth.Load(int3(p, 0));
    if (Background(raw)) return 0;
    float z = LinearZ(raw);
    float3 P = WorldAt(p, z);
    float3 n = normalize(_GOGBuf2.Load(int3(p, 0)).xyz * 2 - 1);
    int scale = SsrScale();
    float4 hit;   // rgb the colour met x confidence, a the confidence
    if (scale == 1)
    {
        hit = _GOSsrH.Load(int3(p, 0));
        if (hit.a < 0) return 0;
    }
    else
    {
        // The filtered reflection upsampled: the four nearest trace texels (texel q stands for pixel q x scale), bilinear,
        // each by whether it's on this pixel's plane.
        float3 Ng = SsrGeoNormal(p, z, P, n);
        int2 lim = SsrLim();
        int2 tl = SsrTraceSize() - 1;
        float2 tq = float2(p) / scale;
        int2 q0 = int2(floor(tq));
        float2 f = tq - q0;
        float4 acc = 0;
        float wsum = 0;
        float tol = 0.02 * z + 0.05;
        [unroll] for (int j = 0; j < 2; j++)
        [unroll] for (int m = 0; m < 2; m++)
        {
            int2 q = min(q0 + int2(m, j), tl);
            float4 c = _GOSsrH.Load(int3(q, 0));
            if (c.a >= 0)
            {
                int2 pq = min(q * scale, lim);
                float3 X = WorldAt(pq, LinearZ(_GOWetDepth.Load(int3(pq, 0))));
                float wb = (m > 0 ? f.x : 1 - f.x) * (j > 0 ? f.y : 1 - f.y) + 1e-3;
                float wt = wb * saturate(1 - abs(dot(X - P, Ng)) / tol);
                acc += c * wt;
                wsum += wt;
            }
        }
        if (wsum < 1e-4) return 0;
        hit = acc / wsum;
    }
    // Unity's environment term (BRDF1), in the frame's space: linear on the linear path, the game's gamma else.
    float4 g0 = _GOGBuf0.Load(int3(p, 0)), g1 = _GOGBuf1.Load(int3(p, 0));
    float nv = abs(dot(n, normalize(_GOWetCam.xyz - P)));
    float s = g1.a, pr = 1 - s, rough = pr * pr;
    bool lin = _GOWetSsr.w > 0.5;
    float3 f0 = lin ? SsrFromSrgb(g1.rgb) : g1.rgb;
    float sr = lin ? 1 / (rough * rough + 1) : 1 - 0.28 * rough * pr;
    float f90 = saturate(s + Max3(f0));
    float x = 1 - nv, x5 = x * x * x * x * x;
    float3 F = lerp(f0, f90.xxx, x5);
    float3 probe = 0;
    if (_GOWetTrace.w > 0.5) probe = max(0, _CameraReflectionsTexture.Load(int3(p, 0)).rgb);
    return float4(w * (sr * F * g0.a * hit.rgb - hit.a * probe), 0);
}
