// Graphics Overhaul: the sphere clouds' generator (D64), shared by PuffTrace.compute (which builds and traces the spheres)
// and Puffs.shader (which lights them). Everything about where the clouds are comes from a noise field, seed and the
// renderer's drift and phases, so every pixel and every player sees the same sky.
#ifndef GO_PUFFGEN_INCLUDED
#define GO_PUFFGEN_INCLUDED

float4 _GOEye, _GOSunDir;
float4 _GOPuffA;      // x site spacing (m), y noise scale (m), z threshold, w softness
float4 _GOPuffB;      // x base height (m), y tower height (m), z unused, w seed
float4 _GOPuffC;      // x, y drift (m, the field's offset from the wind so far), z the field's phase (rad), w the puffs' phase
float4 _GOPuffD;      // x size, y storm, z overcast, w darkness
float4 _GOPuffRing;   // x, y first site, z sites per side, w half-size (in sites) of the ring inside (-1: none)
float4 _GOPuffRing2;  // x levels of puffs (0 to 2), y, z the eye's site, w slots in this ring
float4 _GOPuffFade;   // x first puffs gone by this distance (m), y second puffs gone by this one, z the far ring's reach (m)
float4 _GOCamFwd, _GOCamRight, _GOCamUp;   // the camera's axes; w of the first two: tan of half the view across, up

// ---- noise ----
uint HashU(uint x) { x ^= x >> 16; x *= 0x7feb352du; x ^= x >> 15; x *= 0x846ca68bu; x ^= x >> 16; return x; }
uint Hash2(int2 p, uint s) { return HashU((uint)p.x * 0x8da6b343u ^ HashU((uint)p.y * 0xd8163841u ^ s)); }
float H01(uint h) { return (h & 0xffffffu) / 16777216.0; }

// Flow noise (Perlin and Neyret): gradient noise whose gradients turn with time, each lattice point its own way.
float Flow(float2 p, float rot, uint seed)
{
    float2 fl = floor(p);
    int2 i = (int2)fl;
    float2 f = p - fl;
    float2 u = f * f * f * (f * (f * 6 - 15) + 10);
    float v[4];
    [unroll] for (int k = 0; k < 4; k++)
    {
        int2 o = int2(k & 1, k >> 1);
        uint h = Hash2(i + o, seed);
        float a = 6.2831853 * H01(h) + rot * ((h & 0x1000000u) ? 1.0 : -1.0) * (0.7 + 0.6 * H01(HashU(h)));
        v[k] = dot(float2(cos(a), sin(a)), f - (float2)o);
    }
    return lerp(lerp(v[0], v[1], u.x), lerp(v[2], v[3], u.x), u.y);
}

// 0..1, centred on 0.5 (a quarter either side covers about 70%). Each octave turns the other way from the last, and the
// finer ones slower, so the field changes in big slow moves, never a quick flicker of fine detail (owner).
// Unclamped: the coverage test reads this, so a sky with almost no cloud gets it only at the noise's highest peaks. Against
// the clamped value the whole area clamped at 1 came in at once as the threshold dropped under 1.
float FbmRaw(float2 p, float t, uint seed, int octaves)
{
    float s = 0, a = 0.5, n = 0;
    [loop] for (int o = 0; o < octaves; o++)
    {
        s += a * Flow(p + float2(37.1, -19.7) * o, t * (1.0 - 0.25 * o) * ((o & 1) ? -1.0 : 1.0), seed + 101u * (uint)o);
        n += a;
        a *= 0.5;
        p = float2(p.x * 1.97 - p.y * 0.35, p.x * 0.35 + p.y * 1.97);
    }
    return 0.5 + 1.9 * s / n;
}

float Fbm(float2 p, float t, uint seed, int octaves) { return saturate(FbmRaw(p, t, seed, octaves)); }

// ---- the spheres ----
// A site's cloud: three body spheres stacked (bottom, middle, top: the shape) and detail puffs on them.
struct Site { float4 b0, b1, b2; float base; float top; float occ; uint h; float2 drift; float2 pd; };

// Whether a sphere is in view.
bool InView(float3 c, float r)
{
    float3 v = c - _GOEye.xyz;
    float z = dot(v, _GOCamFwd.xyz);
    if (z < -r) return false;
    float x = abs(dot(v, _GOCamRight.xyz)), y = abs(dot(v, _GOCamUp.xyz));
    float tx = _GOCamFwd.w, ty = _GOCamRight.w;
    return x <= z * tx + r * sqrt(1 + tx * tx) && y <= z * ty + r * sqrt(1 + ty * ty);
}

// The cloud at a site, in the world. The site sits still in the drifting frame; the field moves through it. The field is
// the cloud's density: the denser, the bigger the spheres and the higher they stack. Neighbouring sites' spheres overlap,
// so a dense patch reads as one mass. Every size goes smoothly to nothing as the field thins, so nothing pops. False when
// the site is empty or out of view.
bool MakeSite(int2 s, out Site o)
{
    o = (Site)0;
    float S = _GOPuffA.x;
    uint seed = (uint)_GOPuffB.w;
    o.h = Hash2(s, seed * 7919u + 13u);
    float2 pd = ((float2)s + (float2(H01(o.h), H01(HashU(o.h))) - 0.5) * 0.7) * S;   // in the drifting frame
    o.drift = _GOPuffC.xy;
    o.pd = pd;
    float2 xz = pd + o.drift;
    float reach = S * 2.0 + _GOPuffB.y;
    if (!InView(float3(xz.x, _GOPuffB.x + _GOPuffB.y * 0.5, xz.y), reach)) return false;
    float t = _GOPuffC.z;
    float Draw = FbmRaw(pd / _GOPuffA.y, t, seed, 3), D = saturate(Draw);
    // The same as against D while threshold + softness is at most 1 (every sky but the nearly clear ones).
    float m = smoothstep(_GOPuffA.z, _GOPuffA.z + _GOPuffA.w, Draw);
    if (m < 0.002) return false;
    // Each body also breathes on its own (a faster, finer noise), so the big masses change too, not just their puffs.
    float breathe = lerp(0.78, 1.18, Fbm(pd / (S * 2.2), _GOPuffC.w * 0.6, seed + 3u, 1));
    // Puffs10's recipe (owner-approved): a low wide body, a second lifted by how deep in the cloud mass the site is, then
    // lobes sunk deep into both and small puffs on the lobes.
    float r0 = S * (0.42 + 0.7 * m) * sqrt(m) * (0.85 + 0.3 * H01(HashU(o.h + 1u))) * lerp(1.0, _GOPuffD.x, 0.5) * breathe
             * smoothstep(0.0, 0.12, m);
    float core = smoothstep(_GOPuffA.z, _GOPuffA.z + 0.35, D);
    float lift = _GOPuffB.y * core * sqrt(core) * (0.7 + 0.6 * H01(HashU(o.h + 2u))) * lerp(0.85, 1.1, (breathe - 0.78) / 0.4);
    o.base = _GOPuffB.x;   // one base for every cloud: no dome of one site hangs below its neighbours
    float y0 = o.base + r0 * 0.3;
    o.b0 = float4(xz.x, y0, xz.y, r0);
    o.b1 = float4(xz.x, y0 + lift, xz.y, r0 * (0.72 + 0.22 * H01(HashU(o.h + 3u))) * smoothstep(0.1, 0.35, lift / max(r0, 1.0)));
    o.b2 = float4(xz.x, y0 + lift * 0.5, xz.y, r0 * 0.85 * smoothstep(0.9, 1.4, lift / max(r0, 1.0)));   // a storm tower stays in one piece
    o.top = y0 + r0 + lift;
    // Cloud between here and the sun, for the big light-top, dark-side shading.
    float2 sx = _GOSunDir.xz;
    sx = dot(sx, sx) > 1e-6 ? normalize(sx) : float2(1, 0);
    float o1 = smoothstep(_GOPuffA.z, _GOPuffA.z + _GOPuffA.w, FbmRaw((pd + sx * S * 1.5) / _GOPuffA.y, t, seed, 2));
    float o2 = smoothstep(_GOPuffA.z, _GOPuffA.z + _GOPuffA.w, FbmRaw((pd + sx * S * 3.5) / _GOPuffA.y, t, seed, 2));
    o.occ = saturate(0.6 * o1 + 0.4 * o2) * (1 - 0.6 * saturate(_GOSunDir.y));
    return true;
}

// A lobe on a parent sphere: on its upper and outer side, sunk deep into it (puffs10), sized by a slow noise so it swells
// and shrinks. The noise is read at a fixed point of its own (anchor: its parent's, in the drifting frame, moved a little
// its way), never at its position in the world: that moves whenever the parent grows, and read there the size flickered
// (owner: popping). cyMin: how far down the parent's side it can sit (-1 the bottom, 0 the equator).
float4 Puff(float4 parent, uint ph, uint k, float2 anchor, float scale, float fade, float cyMin, out float2 anchorOut)
{
    uint h = HashU(ph ^ (k * 0x9e3779b9u + 0x632be5abu));
    float cy = lerp(cyMin, 1.0, pow(H01(h), 0.75));   // round the sides as well as the top
    float az = 6.2831853 * H01(HashU(h + 1u));
    float sr = sqrt(saturate(1 - cy * cy));
    float3 dir = float3(sr * cos(az), cy, sr * sin(az));
    float3 c = parent.xyz + dir * parent.w * lerp(0.6, 0.88, H01(HashU(h + 2u)));
    anchorOut = anchor + dir.xz * scale * 0.5;
    float2 jit = float2(H01(HashU(h + 4u)), H01(HashU(h + 5u)));   // siblings on top share a spot: tell them apart
    float g = Fbm(anchorOut / scale + jit, _GOPuffC.w, (uint)_GOPuffB.w + 7u, 1);
    float r = parent.w * lerp(0.32, 0.56, H01(HashU(h + 3u))) * smoothstep(0.3, 0.62, g) * fade;
    return float4(c, r);
}

// One slot of the current ring: a body (local 0 to 2), a lobe (3 to 12) or a small puff on a lobe (13 to 72). False when
// there's nothing there. info: the cloud's base and top, the cloud toward the sun, the slot's body radius. key orders the
// spheres for the smooth union: bodies first, then lobes, then puffs, each by site, so every pixel blends them the same way.
bool SlotSphere(uint sph, out float4 b, out float4 info, out uint key)
{
    b = 0; info = 0; key = 0;
    uint levels = (uint)_GOPuffRing2.x;
    uint per = levels == 0u ? 3u : (levels == 1u ? 13u : 73u);
    uint site = sph / per, local = sph % per;
    int side = (int)_GOPuffRing.z;
    int2 s = int2((int)_GOPuffRing.x + (int)(site % (uint)side), (int)_GOPuffRing.y + (int)(site / (uint)side));
    int2 dc = abs(s - int2((int)_GOPuffRing2.y, (int)_GOPuffRing2.z));
    if (max(dc.x, dc.y) <= (int)_GOPuffRing.w) return false;   // the finer ring has it
    Site st;
    if (!MakeSite(s, st)) return false;
    float dist = length(st.b0.xz - _GOEye.xz);
    float fade1 = 1 - smoothstep(0.75 * _GOPuffFade.x, _GOPuffFade.x, dist);
    float fade2 = 1 - smoothstep(0.75 * _GOPuffFade.y, _GOPuffFade.y, dist);
    float gen = st.b0.w;
    if (local < 3u) b = local == 0u ? st.b0 : (local == 1u ? st.b1 : st.b2);
    else if (local < 13u)
    {
        uint j = local - 3u, parent = j / 5u;
        float4 pb = parent == 0u ? st.b0 : st.b1;
        if (pb.w < 1.0) return false;
        float2 a1;
        b = Puff(pb, st.h + parent * 31u, j % 5u, st.pd, _GOPuffA.x, fade1, -0.15, a1);
    }
    else
    {
        uint j = local - 13u, mid = j / 6u, parent = mid / 5u;
        float4 pb = parent == 0u ? st.b0 : st.b1;
        if (pb.w < 1.0) return false;
        uint ph = st.h + parent * 31u;
        float2 a1, a2;
        float4 mp = Puff(pb, ph, mid % 5u, st.pd, _GOPuffA.x, fade1, -0.15, a1);
        if (mp.w < 1.0) return false;
        b = Puff(mp, HashU(ph + mid * 977u), j % 6u, a1, _GOPuffA.x * 0.4, fade2, 0.1, a2);
    }
    if (b.w < 0.5) return false;
    info = float4(st.base, st.top, st.occ, gen);
    key = (local << 22) | (((uint)s.x & 2047u) << 11) | ((uint)s.y & 2047u);
    return true;
}

#endif
