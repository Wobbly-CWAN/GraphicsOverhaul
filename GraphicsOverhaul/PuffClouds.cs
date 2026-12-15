// The sphere clouds (D64): records, for one camera, the passes that build the spheres from the noise field, trace their
// smooth union per pixel (PuffTrace.compute) and light it (Puffs.shader). Everything about where the clouds are comes
// from the field, the seed and the drift and phases this class advances, so there's no per-frame work on the CPU beyond a
// handful of numbers. Three rings of sites around the eye: the near and middle ones with detail puffs, the far one with
// the body spheres only. Puffs shrink to nothing before the edge of their ring, so moving never pops.
using System;
using UnityEngine;
using UnityEngine.Rendering;
namespace GraphicsOverhaul
{
    /// <summary>What the clouds are drawn for: an eye, its basis, the half-angle tangents of its view and the view-projection
    /// the buffer uses (with a depth range that reaches the clouds). From a camera, or a face of the sky capture.</summary>
    public struct CloudView
    {
        public Vector3 Eye, Forward, Right, Up;
        public float TanX, TanY;
        public Matrix4x4 ViewProj;

        public static CloudView Of(Camera cam, Vector3 eye)
        {
            var tr = cam.transform;
            float ty = Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
            return new CloudView
            {
                Eye = eye, Forward = tr.forward, Right = tr.right, Up = tr.up, TanX = ty * cam.aspect, TanY = ty,
                ViewProj = PuffRenderer.BufferViewProj(cam.projectionMatrix, cam.worldToCameraMatrix),
            };
        }

        /// <summary>A square 90-degree view from eye with the axes given (the sky capture's cube faces, which are mirrored
        /// against a camera's: their right isn't up x forward).</summary>
        public static CloudView Face(Vector3 eye, Vector3 right, Vector3 forward, Vector3 up)
        {
            var worldToCamera = Matrix4x4.identity;
            worldToCamera.SetRow(0, new Vector4(right.x, right.y, right.z, -Vector3.Dot(right, eye)));
            worldToCamera.SetRow(1, new Vector4(up.x, up.y, up.z, -Vector3.Dot(up, eye)));
            worldToCamera.SetRow(2, new Vector4(-forward.x, -forward.y, -forward.z, Vector3.Dot(forward, eye)));
            return new CloudView
            {
                Eye = eye, Forward = forward, Right = right, Up = up, TanX = 1f, TanY = 1f,
                ViewProj = PuffRenderer.BufferViewProj(Matrix4x4.Perspective(90f, 1f, 1f, 1000f), worldToCamera),
            };
        }
    }

    public sealed class PuffRenderer : IDisposable
    {
        // The field. Spacing: metres between sites. NoiseScale: metres per unit of the big noise (a cloud mass is about
        // half of it across). Threshold and Softness: where the field turns to cloud (lower: more sky covered).
        public float Spacing = 280f;   // puffs10
        public float NoiseScale = 4200f;
        public float Threshold = 0.56f;
        public float Softness = 0.12f;
        public float BaseHeight = 2000f;
        public float TowerHeight = 700f;
        // Slow (owner: evolution way too fast): a cloud changes over minutes; a change of weather speeds it up (Advance).
        public float Evolve = 0.004f;        // radians a second the big field turns: a full turn in about 26 minutes
        public float PuffEvolve = 0.01f;     // the puffs' noise: a full turn in about ten minutes
        public uint Seed = 1;
        /// <summary>The prevailing wind's direction (normalised) and a fair-weather speed, m/s. Look-dev's SetClock drifts by it.</summary>
        public Vector2 Wind = new Vector2(16f, 5f);
        public float NearRange = 5000f, MidRange = 12000f, FarRange = 30000f;
        /// <summary>The smooth union: how far a ball blends into the others, as a share of its radius; the base's softness, m.</summary>
        public float Blend = 0.4f, BaseSoftness = 30f;
        /// <summary>Look-dev: how many of the three stages to run (build and bin, trace, light).</summary>
        public int Stages = 3;
        /// <summary>The trace's resolution against the cloud buffer's (1 full, 0.5 half each way); the light pass upsamples.
        /// 0: from <see cref="TracePixels"/>, full size up to that many pixels, smaller above (half at 3440x1440).</summary>
        public float TraceScale = 0f;
        /// <summary>The trace's pixel budget when <see cref="TraceScale"/> is 0: 1720x720, about 3-4 ms on a 3060 Ti.</summary>
        public int TracePixels = 1720 * 720;
        /// <summary>When the trace is smaller than the screen, re-trace its edges at full size (about 5% of the screen).</summary>
        public bool Refine = true;
        /// <summary>The re-trace's edge test: a distance step between trace pixels (share of the distance), normals closer
        /// than this (cosine) are smooth, and past this share of the haze's fade distance edges keep the upsample.</summary>
        /// <summary>The march's shortest step, in pixels.</summary>
        public float MinStep = 0.2f;
        public float EdgeDepth = 0.015f, EdgeNormal = 0.9f, EdgeFar = 0.8f;   // 0.8: about 1 ms at 3440x1440 (1.4: about 2)
        /// <summary>The light pass's haze distance (its _GOAerial): set by the owner of the material.</summary>
        public float Aerial = 16000f;
        /// <summary>Look-dev timing: stop the trace after the tile's list (1), its sort (2) or the walk (3); 0 the whole trace.</summary>
        public int TraceStop;
        /// <summary>Look-dev switches for the trace: 2 no
        /// inner-edge blend.</summary>
        public uint DebugFlags;
        // The weather's mood (CloudSky.Mood): set with SetMood.
        public float Size = 1f, Height = 1f, Storm, Overcast, Density = 0.5f;
        /// <summary>How grey and heavy the clouds look (the shader's albedo low down), and the wind's speed in m/s.</summary>
        public float Dark, WindSpeed = 8f;

        // Where the field is: the drift (metres it has moved with the wind) and its two phases (radians its noises have
        // turned). Advanced each frame, so a change of wind or evolution speed never jumps the clouds.
        public Vector2 Drift;
        public float PhaseBig, PhasePuff;
        /// <summary>The wind now, m/s (eased toward the weather's), and how much faster than usual the clouds evolve.</summary>
        public Vector2 WindNow { get; private set; }
        public float EvolveBoost { get; private set; } = 1f;
        private bool _advanced;

        /// <summary>Takes a mood: how much of the sky is cloud, how big and tall, how stormy, how packed into an overcast. Every
        /// weather term is zero in fair weather, so the fair look doesn't change with them.</summary>
        /// <summary>
        /// The coverage threshold for a density, without overcast or storm. No cloud at all at density 0 (the coverage
        /// noise stays under about 1.3: look-dev `runs/thr-sweep.png`), then down to the old curve by 0.08, so a clear sky
        /// clouds over from a few small clouds at the noise's peaks. Moods blend along the threshold, not the density
        /// (<see cref="CloudSky.Mood.Lerp"/>): this first part is ten times steeper.
        /// </summary>
        public static float FairThreshold(float density)
        {
            float d = Mathf.Clamp01(density);
            return d < ClearKnee ? Mathf.Lerp(1.4f, Mathf.Lerp(0.95f, 0.3f, ClearKnee), d / ClearKnee) : Mathf.Lerp(0.95f, 0.3f, d);
        }

        /// <summary>The density for a threshold (the inverse of <see cref="FairThreshold"/>).</summary>
        public static float DensityFor(float threshold)
        {
            float knee = Mathf.Lerp(0.95f, 0.3f, ClearKnee);
            return threshold > knee ? Mathf.Clamp01((1.4f - threshold) / (1.4f - knee)) * ClearKnee : Mathf.Clamp01((0.95f - threshold) / 0.65f);
        }

        const float ClearKnee = 0.08f;

        /// <summary>Darkness and wind follow from the rest (look-dev cases).</summary>
        public void SetMood(float density, float size, float height, float storm, float overcast)
        {
            var m = new CloudSky.Mood(density, size, height, storm, overcast);
            SetMood(density, size, height, storm, overcast, m.Dark, m.Wind);
        }

        public void SetMood(float density, float size, float height, float storm, float overcast, float dark, float wind)
        {
            Dark = Mathf.Clamp01(dark); WindSpeed = Mathf.Max(wind, 0f);
            storm = Mathf.Clamp01(storm); overcast = Mathf.Clamp01(overcast);
            float fair = FairThreshold(density);
            // An overcast fills the sky.
            float packed = overcast * (1f - storm);
            Threshold = Mathf.Lerp(Mathf.Lerp(fair, -0.3f, packed), 0.22f, storm);   // a storm: packed big clouds with gaps
            Size = size; Height = height; Storm = storm; Overcast = overcast; Density = density;
        }

        /// <summary>
        /// Moves the field on by dt seconds. The wind follows the weather (calm under a clear sky, stronger with cloud,
        /// much stronger in a storm), with slow random changes of speed and direction and gusts on top; it eases, so the
        /// clouds speed up and slow down rather than jump. change: how far the sky still is from where the weather is taking
        /// it (0 settled; about 1 a whole change of weather), which makes the clouds evolve faster while it happens.
        /// clock: any steadily running time (seconds), for the random wind.
        /// </summary>
        public void Advance(float dt, double clock, float change)
        {
            dt = Mathf.Clamp(dt, 0f, 0.25f);   // a hitch or a load doesn't fling the clouds
            float speed = WindSpeed;   // the mood's
            float wander = Value1(clock / 420.0, Seed + 11u);   // -1..1 over minutes
            speed *= 1f + 0.3f * wander;
            float gust = 1f + (0.12f + 0.2f * Storm) * (float)(Math.Sin(clock * 0.21 + Seed) * Math.Sin(clock * 0.057 + 2.0 * Seed));
            float baseAngle = Mathf.Atan2(Wind.y, Wind.x);
            float angle = baseAngle + 0.5f * Value1(clock / 900.0, Seed + 23u) + 0.25f * Storm * Value1(clock / 120.0, Seed + 31u);
            var target = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * (speed * gust);
            if (!_advanced) { WindNow = target; _advanced = true; }
            WindNow = Vector2.Lerp(WindNow, target, 1f - Mathf.Exp(-dt / 12f));
            // At most the old fair-weather rate (2.5 times today's), which the owner found too fast as a steady pace.
            float boost = 1f + 1.5f * Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((change - 0.05f) / 0.35f));
            EvolveBoost = Mathf.Lerp(EvolveBoost, boost, 1f - Mathf.Exp(-dt / 8f));
            Drift += WindNow * dt;
            PhaseBig += Evolve * EvolveBoost * dt;
            PhasePuff += PuffEvolve * EvolveBoost * (1f + 0.5f * Storm) * dt;
        }

        /// <summary>
        /// Moves the field on by dt seconds with a wind given from outside (the game's weather state, which has its own inertia
        /// and its gusts on the shared clock, so it's used as it is: no wander or easing here). change as in the other overload.
        /// </summary>
        public void Advance(float dt, Vector2 wind, float change)
        {
            dt = Mathf.Clamp(dt, 0f, 0.25f);   // a hitch or a load doesn't fling the clouds
            WindNow = wind;
            _advanced = true;
            float boost = 1f + 1.5f * Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((change - 0.05f) / 0.35f));
            EvolveBoost = Mathf.Lerp(EvolveBoost, boost, 1f - Mathf.Exp(-dt / 8f));
            Drift += WindNow * dt;
            PhaseBig += Evolve * EvolveBoost * dt;
            PhasePuff += PuffEvolve * EvolveBoost * (1f + 0.5f * Storm) * dt;
        }

        /// <summary>Look-dev and reproductions: the field as it stands after clock seconds of a steady Wind and evolution.</summary>
        public void SetClock(float clock)
        {
            Drift = Wind * clock;
            PhaseBig = Evolve * clock;
            PhasePuff = PuffEvolve * clock;
            WindNow = Wind;
        }

        // Smooth 1D value noise, -1..1.
        private static float Value1(double x, uint seed)
        {
            double f = Math.Floor(x);
            float u = (float)(x - f);
            u = u * u * (3f - 2f * u);
            return Mathf.Lerp(Hash((long)f, seed), Hash((long)f + 1, seed), u) * 2f - 1f;
        }
        private static float Hash(long i, uint seed)
        {
            uint h = (uint)(i * 0x9E3779B1L) ^ seed * 0x85EBCA6Bu;
            h ^= h >> 15; h *= 0x2C1B3C6Du; h ^= h >> 12; h *= 0x297A2D39u; h ^= h >> 15;
            return (h & 0xFFFFFF) / 16777216f;
        }

        /// <summary>Sphere slots built last time (most are empty sky and cost only a thread each).</summary>
        public int Slots { get; internal set; }
        /// <summary>The counters of the last frame that was read back (look-dev): spheres, overflow flags, longest lists.</summary>
        public ComputeBuffer Counters => _count;
        public const int MaxSpheres = 131072;
        const int Tile = 16, CoarseTiles = 8, CoarseCap = 8192;   // PuffTrace.compute's TILE, COARSE, COARSE_CAP

        private readonly Material _material;
        private readonly ComputeShader _trace;
        private readonly int _kClear, _kGen, _kCoarse, _kTrace, _kRefine;
        private ComputeBuffer _count, _sph, _info, _rect, _coarseList, _coarseCount;
        private int _coarseSize;

        private static readonly int IdD = Shader.PropertyToID("_GOPuffD");
        private static readonly int IdA = Shader.PropertyToID("_GOPuffA"), IdB = Shader.PropertyToID("_GOPuffB"),
            IdC = Shader.PropertyToID("_GOPuffC"), IdRing = Shader.PropertyToID("_GOPuffRing"),
            IdRing2 = Shader.PropertyToID("_GOPuffRing2"), IdFade = Shader.PropertyToID("_GOPuffFade"),
            IdViewProj = Shader.PropertyToID("_GOViewProj"), IdInvViewProj = Shader.PropertyToID("_GOInvViewProj"),
            IdEye = Shader.PropertyToID("_GOEye"), IdBufSize = Shader.PropertyToID("_GOBufSize"),
            IdCamFwd = Shader.PropertyToID("_GOCamFwd"), IdCamRight = Shader.PropertyToID("_GOCamRight"),
            IdCamUp = Shader.PropertyToID("_GOCamUp"), IdSunDir = Shader.PropertyToID("_GOSunDir"),
            IdN = Shader.PropertyToID("_GOPuffN"), IdT = Shader.PropertyToID("_GOPuffT"),
            IdTiles = Shader.PropertyToID("_GOTiles"), IdBlend = Shader.PropertyToID("_GOBlend"),
            IdMax = Shader.PropertyToID("_GOMaxSpheres"), IdStop = Shader.PropertyToID("_GOTraceStop"),
            IdDbg = Shader.PropertyToID("_GODbgFlags"),
            IdCount = Shader.PropertyToID("_Count"), IdSph = Shader.PropertyToID("_Sph"), IdInfo = Shader.PropertyToID("_SphInfo"),
            IdRect = Shader.PropertyToID("_SphRect"), IdTraceSize = Shader.PropertyToID("_GOTraceSize"),
            IdSphR = Shader.PropertyToID("_SphR"), IdInfoR = Shader.PropertyToID("_SphInfoR"),
            IdRectR = Shader.PropertyToID("_SphRectR"), IdCoarseListR = Shader.PropertyToID("_CoarseListR"),
            IdCoarseCountR = Shader.PropertyToID("_CoarseCountR"), IdCoarseList = Shader.PropertyToID("_CoarseList"),
            IdCoarseCount = Shader.PropertyToID("_CoarseCount"), IdOutN = Shader.PropertyToID("_OutN"),
            IdOutT = Shader.PropertyToID("_OutT"),
            IdN2 = Shader.PropertyToID("_GOPuffN2"), IdT2 = Shader.PropertyToID("_GOPuffT2"),
            IdOutN2 = Shader.PropertyToID("_OutN2"), IdOutT2 = Shader.PropertyToID("_OutT2"),
            IdScreenSize = Shader.PropertyToID("_GOScreenSize"), IdRefine = Shader.PropertyToID("_GORefine"),
            IdEdge = Shader.PropertyToID("_GOEdge"), IdMinStep = Shader.PropertyToID("_GOMinStep"), IdHazeG = Shader.PropertyToID("_GOHaze");

        public PuffRenderer(Material material, ComputeShader trace)
        {
            _material = material;
            if (material.HasProperty("_GOAerial")) Aerial = material.GetFloat("_GOAerial");
            _trace = trace;
            _kClear = trace.FindKernel("Clear");
            _kGen = trace.FindKernel("Gen");
            _kCoarse = trace.FindKernel("Coarse");
            _kTrace = trace.FindKernel("Trace");
            _kRefine = trace.FindKernel("Refine");
            _count = new ComputeBuffer(8, 4);
            _sph = new ComputeBuffer(MaxSpheres, 16);
            _info = new ComputeBuffer(MaxSpheres, 16);
            _rect = new ComputeBuffer(MaxSpheres, 8);
        }

        /// <summary>The camera's view-projection with a depth range that reaches the clouds (the game clips each camera at
        /// about fog distance + 300 m).</summary>
        internal static Matrix4x4 BufferViewProj(Matrix4x4 projection, Matrix4x4 worldToCamera)
        {
            var p = projection;
            const float n = 1f, f = 200000f;
            p.m22 = -(f + n) / (f - n);
            p.m23 = -2f * f * n / (f - n);
            return GL.GetGPUProjectionMatrix(p, true) * worldToCamera;
        }

        public void Dispose()
        {
            _count?.Release(); _sph?.Release(); _info?.Release(); _rect?.Release();
            _coarseList?.Release(); _coarseCount?.Release();
            _count = _sph = _info = _rect = _coarseList = _coarseCount = null;
        }

        private void CoarseBuffers(int coarse)
        {
            if (_coarseList != null && _coarseSize >= coarse) return;
            _coarseList?.Release(); _coarseCount?.Release();
            _coarseSize = coarse;
            _coarseList = new ComputeBuffer(coarse * CoarseCap, 4);
            _coarseCount = new ComputeBuffer(coarse, 4);
        }

        public void Record(CommandBuffer cb, Camera cam, Vector3 eye, RenderTargetIdentifier output, int w, int h) =>
            Record(cb, CloudView.Of(cam, eye), output, w, h);

        /// <summary>The density field's parameters as the shaders take them (_GOPuffA to D, PuffGen.cginc), shared with the
        /// cloud shadows' map so the two read the same field.</summary>
        public void FieldVectors(out Vector4 a, out Vector4 b, out Vector4 c, out Vector4 d)
        {
            // Storms sit lower and tower higher (cumulonimbus); an overcast is flat.
            float baseH = BaseHeight * Mathf.Lerp(1f, 0.75f, Mathf.Clamp01(Storm * 2f));
            float tower = TowerHeight * Height * Mathf.Lerp(1f, 0.35f, Overcast * (1f - Storm)) * Mathf.Lerp(1f, 2.8f, Storm);   // tallest: storms
            a = new Vector4(Spacing, NoiseScale, Threshold, Softness);
            b = new Vector4(baseH, tower, 0f, Seed);
            c = new Vector4(Drift.x, Drift.y, PhaseBig, PhasePuff);
            d = new Vector4(Size, Storm, Overcast, Dark);
        }

        /// <summary>maxLevel: the finest detail generated (2 the screen's; the sky capture's small faces use 0, the big
        /// spheres only).</summary>
        public void Record(CommandBuffer cb, CloudView view, RenderTargetIdentifier output, int w, int h, int maxLevel = 2)
        {
            var eye = view.Eye;
            // Half size on a small screen steps the edges where clouds cross (they get no anti-aliasing); a budget keeps
            // small screens at full size.
            float scale = TraceScale > 0f ? TraceScale : Mathf.Clamp(Mathf.Sqrt((float)TracePixels / ((float)w * h)), 0.5f, 1f);
            int tw = Mathf.Max(1, Mathf.RoundToInt(w * scale)), th = Mathf.Max(1, Mathf.RoundToInt(h * scale));
            int fx = (tw + Tile - 1) / Tile, fy = (th + Tile - 1) / Tile;
            int cx = (fx + CoarseTiles - 1) / CoarseTiles, cy = (fy + CoarseTiles - 1) / CoarseTiles;
            CoarseBuffers(cx * cy);
            var cs = _trace;

            var vp = view.ViewProj;
            float ty = view.TanY, tx = view.TanX;
            float focal = h / (2f * ty), focalT = focal * th / h;
            var drift = new Vector2(eye.x - Drift.x, eye.z - Drift.y);
            int ci = Mathf.RoundToInt(drift.x / Spacing), cj = Mathf.RoundToInt(drift.y / Spacing);
            int nN = Mathf.CeilToInt(NearRange / Spacing), nM = Mathf.CeilToInt(MidRange / Spacing), nF = Mathf.CeilToInt(FarRange / Spacing);
            Vector4 sun = Shader.GetGlobalVector(IdSunDir);

            // The same values for the compute passes (which don't see globals) and the light pass (which does).
            void Set(int id, Vector4 v) { cb.SetGlobalVector(id, v); cb.SetComputeVectorParam(cs, id, v); }
            cb.SetGlobalMatrix(IdViewProj, vp);
            cb.SetGlobalMatrix(IdInvViewProj, vp.inverse);
            cb.SetComputeMatrixParam(cs, IdViewProj, vp);
            cb.SetComputeMatrixParam(cs, IdInvViewProj, vp.inverse);
            Set(IdEye, eye);
            Set(IdSunDir, sun);
            FieldVectors(out var fa, out var fb, out var fc, out var fd);
            Set(IdA, fa);
            Set(IdB, fb);
            Set(IdC, fc);
            Set(IdD, fd);
            Set(IdFade, new Vector4(nM * Spacing * 0.95f, nN * Spacing * 0.95f, nF * Spacing, 0f));
            cb.SetGlobalVector(IdBufSize, new Vector4(w, h, focal, 0f));          // the light pass: the buffer
            cb.SetComputeVectorParam(cs, IdBufSize, new Vector4(tw, th, focalT, 0f));   // the compute passes: the trace
            cb.SetGlobalVector(IdTraceSize, new Vector4(tw, th, 1f / tw, 1f / th));
            Set(IdCamFwd, new Vector4(view.Forward.x, view.Forward.y, view.Forward.z, tx));
            Set(IdCamRight, new Vector4(view.Right.x, view.Right.y, view.Right.z, ty));
            Set(IdCamUp, view.Up);
            cb.SetComputeVectorParam(cs, IdTiles, new Vector4(fx, fy, cx, cy));
            cb.SetComputeVectorParam(cs, IdBlend, new Vector4(Blend, BaseSoftness, 0f, 0f));
            cb.SetComputeIntParam(cs, IdMax, MaxSpheres);
            cb.SetComputeIntParam(cs, IdStop, TraceStop);
            cb.SetComputeIntParam(cs, IdDbg, (int)DebugFlags);
            cb.SetComputeFloatParam(cs, IdMinStep, MinStep);

            // 1. The spheres in view, and which tiles they can touch.
            cb.SetComputeBufferParam(cs, _kClear, IdCount, _count);
            cb.DispatchCompute(cs, _kClear, 1, 1, 1);
            cb.SetComputeBufferParam(cs, _kGen, IdCount, _count);
            cb.SetComputeBufferParam(cs, _kGen, IdSph, _sph);
            cb.SetComputeBufferParam(cs, _kGen, IdInfo, _info);
            cb.SetComputeBufferParam(cs, _kGen, IdRect, _rect);
            Slots = 0;
            Ring(cb, ci, cj, nN, -1, Mathf.Min(2, maxLevel));
            Ring(cb, ci, cj, nM, nN, Mathf.Min(1, maxLevel));
            Ring(cb, ci, cj, nF, nM, 0);
            cb.SetComputeBufferParam(cs, _kCoarse, IdCount, _count);
            cb.SetComputeBufferParam(cs, _kCoarse, IdRect, _rect);
            cb.SetComputeBufferParam(cs, _kCoarse, IdCoarseList, _coarseList);
            cb.SetComputeBufferParam(cs, _kCoarse, IdCoarseCount, _coarseCount);
            cb.DispatchCompute(cs, _kCoarse, cx, cy, 1);

            // 2. The trace: the union's surface per pixel.
            var desc = new RenderTextureDescriptor(tw, th, RenderTextureFormat.ARGBHalf, 0) { enableRandomWrite = true, sRGB = false };
            cb.GetTemporaryRT(IdN, desc, FilterMode.Point);
            desc.colorFormat = RenderTextureFormat.ARGBFloat;   // distances reach 30 km
            cb.GetTemporaryRT(IdT, desc, FilterMode.Point);
            if (Stages >= 2)
            {
                cb.SetComputeBufferParam(cs, _kTrace, IdCount, _count);
                cb.SetComputeBufferParam(cs, _kTrace, IdSphR, _sph);
                cb.SetComputeBufferParam(cs, _kTrace, IdInfoR, _info);
                cb.SetComputeBufferParam(cs, _kTrace, IdRectR, _rect);
                cb.SetComputeBufferParam(cs, _kTrace, IdCoarseListR, _coarseList);
                cb.SetComputeBufferParam(cs, _kTrace, IdCoarseCountR, _coarseCount);
                cb.SetComputeTextureParam(cs, _kTrace, IdOutN, IdN);
                cb.SetComputeTextureParam(cs, _kTrace, IdOutT, IdT);
                cb.DispatchCompute(cs, _kTrace, fx, fy, 1);
            }
            // 2b. Smaller than the screen: the edges again at full size (owner: "not perfectly crisp"). Pixels it leaves
            // keep coverage -1, and the light pass upsamples those.
            bool refine = Stages >= 2 && Refine && (tw < w || th < h);
            // Far as the light pass fades: its haze distance, shorter in haze (not in a storm's own darkness).
            float aer = Aerial * Mathf.Lerp(1f, 0.35f, Mathf.Clamp01(Shader.GetGlobalFloat(IdHazeG)) * (1f - 0.6f * Storm));
            Set(IdEdge, new Vector4(EdgeDepth, EdgeNormal, EdgeFar * aer, 0f));
            if (refine)
            {
                var full = new RenderTextureDescriptor(w, h, RenderTextureFormat.ARGBHalf, 0) { enableRandomWrite = true, sRGB = false };
                cb.GetTemporaryRT(IdN2, full, FilterMode.Point);
                full.colorFormat = RenderTextureFormat.ARGBFloat;
                cb.GetTemporaryRT(IdT2, full, FilterMode.Point);
                cb.SetRenderTarget(IdN2);
                cb.ClearRenderTarget(false, true, new Color(0f, 0f, 0f, -1f));
                cb.SetComputeVectorParam(cs, IdScreenSize, new Vector4(w, h, focal, 0f));
                cb.SetComputeBufferParam(cs, _kRefine, IdCount, _count);
                cb.SetComputeBufferParam(cs, _kRefine, IdSphR, _sph);
                cb.SetComputeBufferParam(cs, _kRefine, IdInfoR, _info);
                cb.SetComputeBufferParam(cs, _kRefine, IdRectR, _rect);
                cb.SetComputeBufferParam(cs, _kRefine, IdCoarseListR, _coarseList);
                cb.SetComputeBufferParam(cs, _kRefine, IdCoarseCountR, _coarseCount);
                cb.SetComputeTextureParam(cs, _kRefine, IdN, IdN);
                cb.SetComputeTextureParam(cs, _kRefine, IdT, IdT);
                cb.SetComputeTextureParam(cs, _kRefine, IdOutN2, IdN2);
                cb.SetComputeTextureParam(cs, _kRefine, IdOutT2, IdT2);
                cb.DispatchCompute(cs, _kRefine, fx, fy, 1);
            }

            // 3. The light, into the cloud buffer.
            cb.SetRenderTarget(output);
            cb.ClearRenderTarget(false, true, Color.clear);
            if (Stages >= 3)
            {
                cb.SetGlobalTexture(IdN, IdN);
                cb.SetGlobalTexture(IdT, IdT);
                cb.SetGlobalFloat(IdRefine, refine ? 1f : 0f);
                if (refine)
                {
                    cb.SetGlobalTexture(IdN2, IdN2);
                    cb.SetGlobalTexture(IdT2, IdT2);
                }
                cb.DrawProcedural(Matrix4x4.identity, _material, 0, MeshTopology.Triangles, 3);
            }
            cb.ReleaseTemporaryRT(IdN);
            cb.ReleaseTemporaryRT(IdT);
            if (refine)
            {
                cb.ReleaseTemporaryRT(IdN2);
                cb.ReleaseTemporaryRT(IdT2);
            }
        }

        private void Ring(CommandBuffer cb, int ci, int cj, int half, int inner, int levels)
        {
            int side = 2 * half + 1;
            int per = levels == 0 ? 3 : levels == 1 ? 13 : 73;
            int slots = side * side * per;
            var v1 = new Vector4(ci - half, cj - half, side, inner);
            var v2 = new Vector4(levels, ci, cj, slots);
            cb.SetComputeVectorParam(_trace, IdRing, v1);
            cb.SetComputeVectorParam(_trace, IdRing2, v2);
            Slots += slots;
            cb.DispatchCompute(_trace, _kGen, (slots + 63) / 64, 1, 1);
        }
    }
}
