// Graphics Overhaul: which screen pixels get their own full-size ray. Shared by PuffTrace.compute's Refine (which traces
// them) and Puffs.shader's light pass (debug view 6), so both pick the same pixels.
// Needs _GOPuffN (normal, coverage) and _GOPuffT (distance, ...) declared: the half-size trace's output.
#ifndef GO_PUFF_EDGE
#define GO_PUFF_EDGE

// Set by PuffRenderer (EdgeDepth, EdgeNormal, EdgeFar): x a distance step between neighbouring trace pixels, as a share
// of the distance; y normals closer than this (cosine) count as one smooth surface; z beyond this distance (m) the haze
// has mostly faded a cloud into the sky, so its edges keep the upsample.
float4 _GOEdge;

// pos: the screen pixel's centre, in screen pixels. The trace pixels its upsample blends disagree: an outline (coverage
// between none and full), a near cloud over a far one, a crease between lobes, or a surface seen edge-on. Elsewhere the
// half-size trace is smooth and the upsample is as good as a ray of its own.
bool PuffIsEdge(float2 pos, float2 traceSize, float2 screenSize)
{
    float2 tp = pos * traceSize / screenSize - 0.5;
    int2 b0 = int2(floor(tp));
    int2 hi = int2(traceSize) - 1;
    float cmin = 1, cmax = 0, tmin = 1e30, tmax = 0, nmin = 1, tAny = 1e30;
    float3 n0 = 0;
    [unroll] for (int k = 0; k < 4; k++)
    {
        int2 q = clamp(b0 + int2(k & 1, k >> 1), 0, hi);
        float4 N = _GOPuffN.Load(int3(q, 0));
        float tq = _GOPuffT.Load(int3(q, 0)).x;
        cmin = min(cmin, N.w);
        cmax = max(cmax, N.w);
        if (N.w > 0.002) tAny = min(tAny, tq);
        if (N.w > 0.5)
        {
            tmin = min(tmin, tq);
            tmax = max(tmax, tq);
            if (dot(n0, n0) == 0) n0 = N.xyz; else nmin = min(nmin, dot(n0, N.xyz));
        }
    }
    if (cmax <= 0.002) return false;
    // All four solid: look one trace pixel further out each way, coverage only. The trace calls a pixel solid up to half a
    // screen pixel outside the surface (its hit test scales with its pixel), so a pixel just inside the mask's edge could be
    // solid in the trace but not on screen, a step that jumped when the mask's border crossed it.
    [branch] if (cmin >= 0.98)
    {
        [unroll] for (int r = 0; r < 16; r++)
        {
            int2 o = int2(r & 3, r >> 2) - 1;
            if (o.x == 0 || o.x == 1) if (o.y == 0 || o.y == 1) continue;
            cmin = min(cmin, _GOPuffN.Load(int3(clamp(b0 + o, 0, hi), 0)).w);
        }
    }
    if (tAny > _GOEdge.z) return false;
    return cmin < 0.98 || tmax > tmin * (1 + _GOEdge.x) + 2 || nmin < _GOEdge.y;
}

#endif
