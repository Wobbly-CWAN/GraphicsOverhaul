// Graphics Overhaul: the ground remembers (weather-design.md 3.3, step W3a). Water and snow kept per 0.5 m texel of the
// occlusion field's top (Occlusion.cs), in an atlas on the field's own slots at half its resolution: 64 texels to a 32 m fine
// tile. The owner's F5 ("this rectangle section under the car, is that supposed to be not wet? it should only affect static
// cars that are not driving"): a parked body pauses what builds under it, so a car parked before the rain leaves a dry
// patch that fills once it drives off, and a moving one leaves nothing. F19's hard line between rain and snow: each texel
// builds by its kind's share across the sleet band, so the change spreads over the band.
//
// Once a frame for every camera (split-screen shares it: the state is the world's), after the field's update:
//   - the fine slots a camera wants this frame are listed; one new to its tile (or back after ReseedAfter without a step) is
//     seeded from the open sky's levels, which this class integrates on the CPU from the weather (the same sums as a texel);
//   - the porosity (SurfacePorosity.cs) is measured when a tile comes in, again now and then;
//   - one compute dispatch steps them all (8 x 8 threads a group, the slot in z), one more commits the result.
// Everything comes from the shared weather clock, its synced rates and the world, so every machine works out the same
// ground without messages. Integrated on WeatherState.ClockMs, so the self-test's clock steps it too.
//
// Readers (Accumulation.cginc) get a texel's water, snow and porosity where the state is current, and the open levels off
// the top; with the state off they keep their old global levels.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using BepInEx.Logging;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaul
{
    internal sealed class AccumulationFeature : IDisposable
    {
        public const int Texels = 64, Slots = OcclusionFeature.AtlasTiles * OcclusionFeature.AtlasTiles, MaxStep = 128, MaxBodies = 256;

        // ---- the water (mm of water; R is the weather's rate, mm/h) ----
        public float WetGain = 1f;          // the share of the rain a texel keeps
        public float DryRate = 3f;          // evaporation, mm/h, in still air under cloud
        public float DrySun = 1f, DryWind = 1f;   // its gain in full sun, and per 10 m/s of wind
        public float DryRaining = 0.05f;    // its share while it rains (the air is saturated)
        public float ShelterDry = 0.2f;     // its share under a parked body
        public float FilmStore = 0.4f;      // the free film a sealed surface holds before it drains (less the more porous)
        public float DrainSeconds = 90f;    // how fast the film over that drains away (the slopes and drains a texel can't show)
        public float PitDrainSeconds = 1200f;   // the same in a hollow (a texel under all its neighbours): puddles stay
        public float SoakMax = 1f;          // what a fully porous surface absorbs (mm)
        public float Infiltration = 15f;    // what it lets through to the ground below (mm/h)
        public float FlowSpeed = 0.1f;      // the film's flow at full slope (m/s)
        public float FlowSlope = 0.02f;     // the slope of full flow
        public float StepMax = 0.4f;        // the highest step water flows over (no roof water onto a porch: off an edge it's lost)
        public float FlowDtMax = 0.5f;      // the most flow time a step takes (the self-test's clock jumps seconds a frame)
        // ---- the snow (mm of depth) ----
        public float SnowGain = 1f, SnowRatio = 10f;   // depth per water
        public float SnowMelt = 40f;        // mm/h, where rain lies
        public float SnowMax = 60f;
        // ---- bodies ----
        public float BodyGap = 2.5f;        // a parked body covers the top only if its bottom is within this of it (not a deck over an underpass)
        public float MoverSpeed = 0.5f, MovingHold = 1f;   // moving: faster than this (m/s), and for this long after
        // ---- the look (Accumulation.cginc) ----
        public float FilmSoak = 0.1f;       // the water that makes a surface fully wet
        public float PuddleFrom = 0.3f, PuddleFull = 1.2f;   // the standing water over the absorbed, from first puddles to full
        public float SnowCover = 4f;        // the snow's depth that covers
        // ---- bookkeeping ----
        public float ReseedAfter = 30f;     // a slot back after this long without a step (s of the weather's clock) starts over
        public float JumpSeconds = 60f;     // a clock jump past this (or back) starts everything over
        public bool Enabled = true;         // the self-test's switch (off: the readers' old global levels)

        private readonly ManualLogSource _log;
        private readonly SkyFeature _sky;
        private readonly OcclusionFeature _occ;
        private readonly WeatherState _state;
        private readonly Func<bool> _wanted;
        private readonly Func<Camera, bool> _keep;
        private readonly SurfacePorosity _por;
        private RenderTexture _rt, _scratch, _view;
        private ComputeBuffer _slotBuf, _validBuf, _freshBuf, _bodyBuf;
        private readonly CommandBuffer _cb = new CommandBuffer { name = "GraphicsOverhaul accumulation" };
        private int _kStep = -1, _kCommit = -1, _kView = -1;
        private bool _failed, _set;
        private double _lastClock = double.NaN;

        private sealed class SlotState { public bool Has; public int X, Z; public double SteppedMs = double.NegativeInfinity; public float DrawnAt, MeasuredAt = -1e6f; }
        private readonly SlotState[] _slots = new SlotState[Slots];
        private readonly Vector4[] _slotData = new Vector4[MaxStep * 2];
        private readonly float[] _valid = new float[Slots], _fresh = new float[Slots];
        private readonly Vector4[] _ok = new Vector4[Slots / 4];
        private readonly Vector4[] _bodyData = new Vector4[MaxBodies * 4];
        private readonly List<(Rigidbody Rb, Matrix4x4 Box)> _boxes = new List<(Rigidbody, Matrix4x4)>();
        private readonly List<Vector3> _camPos = new List<Vector3>();
        private readonly Stopwatch _watch = new Stopwatch();

        private static readonly int IdOcc = Shader.PropertyToID("_AccOcc"), IdKinds = Shader.PropertyToID("_AccKinds"),
            IdIndex = Shader.PropertyToID("_AccIndex"), IdPrev = Shader.PropertyToID("_AccPrev"), IdState = Shader.PropertyToID("_AccState"),
            IdScratch = Shader.PropertyToID("_AccScratch"), IdView = Shader.PropertyToID("_AccView"), IdSlots = Shader.PropertyToID("_AccSlots"),
            IdValid = Shader.PropertyToID("_AccValid"), IdFresh = Shader.PropertyToID("_AccFresh"), IdBodies = Shader.PropertyToID("_AccBodies"),
            IdRates = Shader.PropertyToID("_AccRates"), IdWater = Shader.PropertyToID("_AccWater"), IdSoil = Shader.PropertyToID("_AccSoil"),
            IdSnow = Shader.PropertyToID("_AccSnow"), IdSeed = Shader.PropertyToID("_AccSeed"), IdGrid = Shader.PropertyToID("_AccGrid"),
            IdViewBox = Shader.PropertyToID("_AccViewBox"), IdPor = Shader.PropertyToID("_GOPorAtlas"),
            IdGAtlas = Shader.PropertyToID("_GOAccAtlas"), IdGOn = Shader.PropertyToID("_GOAccOn"), IdGLook = Shader.PropertyToID("_GOAccLook"),
            IdGSoil = Shader.PropertyToID("_GOAccSoil"), IdGGrid = Shader.PropertyToID("_GOAccGrid"), IdGOk = Shader.PropertyToID("_GOAccOk");

        /// <summary>Whether rain or snow lies anywhere in view of a point (the plugin sets them; the field's weather volumes).</summary>
        public Func<Vector3, bool> RainNear, SnowNear;

        /// <summary>True when the state was stepped this frame and the readers use it.</summary>
        public bool Ready { get; private set; }
        /// <summary>The open sky's levels now: an open flat sealed texel's water, a hollow's, an open texel's snow (mm).</summary>
        public float FilmOpen { get; private set; }
        public float PitOpen { get; private set; }
        public float SnowOpen { get; private set; }
        /// <summary>How wet an open flat surface is (0 to 1) and how far the snow covers one: the per-camera levels' stand-ins.</summary>
        public float WetLevel => Mathf.Clamp01(Mathf.Max(FilmOpen, PitOpen) / FilmSoak);
        public float SnowLevel => Mathf.Clamp01(SnowOpen / SnowCover);
        /// <summary>The self-test's: slots stepped and seeded on the last update, parked bodies sent, main-thread time (ms).</summary>
        public int Stepped { get; private set; }
        public int Seeded { get; private set; }
        public int Parked { get; private set; }
        public double LastUpdateMs { get; private set; }
        /// <summary>The self-test's: the share of the last update spent on the parked bodies (ms).</summary>
        public double LastBodyMs { get; private set; }
        public SurfacePorosity Porosity => _por;
        /// <summary>The self-test's GPU timing: called round the dispatches (true before, false after) in the same buffer.</summary>
        public Action<CommandBuffer, bool> GpuHook { get; set; }

        public AccumulationFeature(ManualLogSource log, SkyFeature sky, OcclusionFeature occ, WeatherState state, Func<bool> wanted)
        {
            _log = log; _sky = sky; _occ = occ; _state = state; _wanted = wanted;
            _por = new SurfacePorosity(log);
            for (int i = 0; i < Slots; i++) _slots[i] = new SlotState();
            // The field stays current while anything builds or lies where a camera is.
            _keep = c => Active(c);
            _occ?.KeepMaps.Add(_keep);
        }

        private bool Active(Camera c)
        {
            if (_failed || !_sky.AccumulationCompute || _state == null || !_wanted()) return false;
            var p = c.transform.position;
            bool rain = RainNear == null || RainNear(p), snow = SnowNear == null || SnowNear(p);
            return _state.Rate > 0.01f && (rain || snow) || PitOpen > 0.005f && rain || SnowOpen > 0.05f && snow;
        }

        private bool Setup()
        {
            if (_rt) return true;
            var cs = _sky.AccumulationCompute;
            if (!cs.HasKernel("Step") || !cs.HasKernel("Commit") || !cs.HasKernel("View")) throw new Exception("kernels missing");
            _kStep = cs.FindKernel("Step"); _kCommit = cs.FindKernel("Commit"); _kView = cs.FindKernel("View");
            int side = Texels * OcclusionFeature.AtlasTiles;
            _rt = Rt(side, side, "GO accumulation");
            _scratch = Rt(Texels * OcclusionFeature.AtlasTiles, Texels * (MaxStep / OcclusionFeature.AtlasTiles), "GO accumulation scratch");
            _slotBuf = new ComputeBuffer(MaxStep * 2, 16);
            _validBuf = new ComputeBuffer(Slots, 4);
            _freshBuf = new ComputeBuffer(Slots, 4);
            _bodyBuf = new ComputeBuffer(MaxBodies * 4, 16);
            return true;
        }

        private static RenderTexture Rt(int w, int h, string name)
        {
            var rt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear)
                { name = name, enableRandomWrite = true, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, useMipMap = false };
            rt.Create();
            return rt;
        }

        public void Update()
        {
            LastUpdateMs = 0;
            Stepped = Seeded = 0;
            if (_failed || _occ == null || _state == null || !_sky.AccumulationCompute || !SystemInfo.supportsComputeShaders || _occ.Failed || !Enabled || !_wanted())
            {
                Off();
                return;
            }
            _watch.Restart();
            try
            {
                Setup();
                double clock = _state.ClockMs;
                float dt = double.IsNaN(_lastClock) ? 0f : (float)((clock - _lastClock) / 1000.0);
                bool restart = double.IsNaN(_lastClock) || dt < 0f || dt > JumpSeconds;
                _lastClock = clock;
                if (restart) { InitOpen(); dt = 0f; }
                else Integrate(dt);
                Step(clock, dt, restart);
                // After the step: its slots in use this frame go first in the porosity's queue (the step reads the
                // porosity a frame late, which nothing can see).
                _por.Update(_fresh);
                LastUpdateMs = _watch.Elapsed.TotalMilliseconds;
            }
            catch (Exception e)
            {
                _log.LogWarning($"Accumulation: failed ({e.GetType().Name}: {e.Message}); wetness and snow keep their global levels");
                _failed = true;
                Off();
            }
        }

        private void Off()
        {
            Ready = false;
            if (_set) { Shader.SetGlobalVector(IdGOn, Vector4.zero); _set = false; }
        }

        // ---- the open sky's levels: the same sums as a texel's, for an open flat sealed one, a hollow and snow ----

        private float Rain => WetGain * Mathf.Max(0f, _state.Rate) / 3600f;   // mm/s
        private float SnowFall => SnowGain * SnowRatio * Mathf.Max(0f, _state.Rate) / 3600f;

        private float Evaporation()
        {
            var m = _state.Clouds;
            float sun = Mathf.Clamp01(1f - m.Overcast) * Mathf.Clamp01(1f - m.Density);
            float wind = _state.SurfaceWind(Precip.Rain) / 10f;
            float raining = _state.Rate > 0.05f ? DryRaining : 1f;
            return DryRate / 3600f * raining * (1f + DrySun * sun + DryWind * wind);
        }

        private const float GeneralPorosity = 0.15f;

        // One texel's water over dt with no neighbours (the compute's sums): rain, evaporation, absorbed, through, drained.
        private float WaterStep(float w, float por, bool hollow, float rain, float evap, float dt)
        {
            w = Mathf.Max(0f, w + rain * dt - evap * dt);
            float cap = por * SoakMax;
            float held = Mathf.Min(w, cap);
            float free = Mathf.Max(0f, w - held - por * Infiltration / 3600f * dt);
            float store = FilmStore * (1f - por);
            if (free > store) free = store + (free - store) / (1f + dt / (hollow ? PitDrainSeconds : DrainSeconds));
            return held + free;
        }

        private void Integrate(float dt)
        {
            float rain = Rain, evap = Evaporation();
            FilmOpen = WaterStep(FilmOpen, GeneralPorosity, false, rain, evap, dt);
            PitOpen = WaterStep(PitOpen, GeneralPorosity, true, rain, evap, dt);
            SnowOpen = Mathf.Clamp(SnowOpen + SnowFall * dt, 0f, SnowMax);
        }

        // From the weather's history: while it rains (or snows), as if at today's rate since the weather turned, up to ten
        // minutes; else dry. The game doesn't keep an older history, and a guess that's too wet shows more than one too dry.
        private void InitOpen()
        {
            FilmOpen = PitOpen = SnowOpen = 0f;
            bool raining = (_state.Weather == SkyWeather.Rain || _state.Weather == SkyWeather.Storm) && _state.Rate > 0.05f;
            float since = raining && _state.Sim != null ? Mathf.Clamp((float)((_state.ClockMs - _state.Sim.ChangeMs) / 1000.0), 0f, 600f) : 0f;
            for (float t = 0f; t < since; t += 1f) Integrate(1f);
            foreach (var s in _slots) s.SteppedMs = double.NegativeInfinity;   // everything starts over
        }

        // ---- the step ----

        private void Step(double clock, float dt, bool restart)
        {
            float now = Time.unscaledTime;
            int n = 0;
            Array.Clear(_valid, 0, _valid.Length);
            Array.Clear(_fresh, 0, _fresh.Length);
            for (int i = 0; i < Slots && n < MaxStep; i++)
            {
                var st = _slots[i];
                if (!_occ.SlotOf(i, out int layer, out int x, out int z, out float wantedAt, out float drawnAt) || layer != 0)
                {
                    if (st.Has) { st.Has = false; st.SteppedMs = double.NegativeInfinity; }
                    continue;
                }
                bool moved = !st.Has || st.X != x || st.Z != z;
                if (moved)
                {
                    st.Has = true; st.X = x; st.Z = z; st.SteppedMs = double.NegativeInfinity; st.DrawnAt = drawnAt;
                    _por.Clear(i);
                    _por.Request(i, x, z, true);
                    st.MeasuredAt = now;
                }
                else if (drawnAt != st.DrawnAt)
                {
                    st.DrawnAt = drawnAt;
                    if (now - st.MeasuredAt > _por.RemeasureSeconds) { _por.Request(i, x, z, false); st.MeasuredAt = now; }
                }
                if (wantedAt != now) continue;   // not wanted this frame: kept, not stepped
                bool seed = restart || clock - st.SteppedMs > ReseedAfter * 1000.0;
                // A slot back after a gap shorter than ReseedAfter steps over the whole gap (else it'd show as a square
                // drier or wetter than its neighbours); the flow's time stays capped.
                float sdt = seed ? 0f : (float)Math.Min((clock - st.SteppedMs) / 1000.0, ReseedAfter);
                st.SteppedMs = clock;
                _slotData[2 * n] = new Vector4(i % OcclusionFeature.AtlasTiles, i / OcclusionFeature.AtlasTiles, x, z);
                _slotData[2 * n + 1] = new Vector4(seed ? 1f : 0f, sdt, Mathf.Min(sdt, FlowDtMax), 0f);
                _valid[i] = seed ? 0f : 1f;
                _fresh[i] = 1f;
                n++;
                if (seed) Seeded++;
            }
            Stepped = n;
            for (int i = 0; i < _ok.Length; i++) _ok[i] = new Vector4(_fresh[4 * i], _fresh[4 * i + 1], _fresh[4 * i + 2], _fresh[4 * i + 3]);
            if (n == 0) { Off(); return; }
            double bodiesFrom = _watch.Elapsed.TotalMilliseconds;
            int nb = ParkedBodies(now);
            LastBodyMs = _watch.Elapsed.TotalMilliseconds - bodiesFrom;
            Parked = nb;

            var cs = _sky.AccumulationCompute;
            _slotBuf.SetData(_slotData, 0, 0, 2 * n);
            _validBuf.SetData(_valid);
            _freshBuf.SetData(_fresh);
            float evap = Evaporation();
            _cb.Clear();
            GpuHook?.Invoke(_cb, true);
            foreach (int k in new[] { _kStep, _kCommit })
            {
                _cb.SetComputeTextureParam(cs, k, IdScratch, _scratch);
                _cb.SetComputeBufferParam(cs, k, IdSlots, _slotBuf);
            }
            _cb.SetComputeTextureParam(cs, _kStep, IdOcc, _occ.Atlas);
            _cb.SetComputeTextureParam(cs, _kStep, IdKinds, _occ.KindAtlas);
            _cb.SetComputeTextureParam(cs, _kStep, IdIndex, _occ.Index);
            _cb.SetComputeTextureParam(cs, _kStep, IdPrev, _rt);
            _cb.SetComputeTextureParam(cs, _kStep, IdPor, _por.Atlas ? (Texture)_por.Atlas : Texture2D.blackTexture);
            _cb.SetComputeBufferParam(cs, _kStep, IdValid, _validBuf);
            _cb.SetComputeBufferParam(cs, _kStep, IdBodies, _bodyBuf);
            _cb.SetComputeTextureParam(cs, _kCommit, IdState, _rt);
            _cb.SetComputeVectorParam(cs, IdRates, new Vector4(Rain, SnowFall, evap, ShelterDry));
            _cb.SetComputeVectorParam(cs, IdWater, new Vector4(FilmStore, 1f / DrainSeconds, 1f / PitDrainSeconds, StepMax));
            _cb.SetComputeVectorParam(cs, IdSoil, new Vector4(SoakMax, Infiltration / 3600f, FlowSpeed / SurfacePorosityTexel, FlowSlope * SurfacePorosityTexel));
            _cb.SetComputeVectorParam(cs, IdSnow, new Vector4(SnowMelt / 3600f, SnowMax, BodyGap, nb));
            _cb.SetComputeVectorParam(cs, IdSeed, new Vector4(FilmOpen, PitOpen, SnowOpen, 0f));
            _cb.SetComputeVectorParam(cs, IdGrid, GridCs);
            _cb.DispatchCompute(cs, _kStep, Texels / 8, Texels / 8, n);
            _cb.DispatchCompute(cs, _kCommit, Texels / 8, Texels / 8, n);
            GpuHook?.Invoke(_cb, false);
            Graphics.ExecuteCommandBuffer(_cb);
            _cb.Clear();

            Ready = true;
            _set = true;
            Shader.SetGlobalTexture(IdGAtlas, _rt);
            Shader.SetGlobalTexture(IdPor, _por.Atlas);
            Shader.SetGlobalVector(IdGOn, new Vector4(1f, FilmOpen, SnowOpen, PitOpen));
            Shader.SetGlobalVector(IdGLook, new Vector4(FilmSoak, PuddleFrom, PuddleFull, SnowCover));
            Shader.SetGlobalVector(IdGSoil, new Vector4(SoakMax, 0f, 0f, 0f));
            Shader.SetGlobalVector(IdGGrid, Grid);
            Shader.SetGlobalVectorArray(IdGOk, _ok);
        }

        private const float SurfacePorosityTexel = 0.5f;
        // The readers' grid (w a tile's side in m) and the compute's (w the field's tile side in texels).
        private Vector4 Grid => new Vector4(Texels * OcclusionFeature.AtlasTiles, Texels, _occ.FineTile / Texels, _occ.FineTile);
        private Vector4 GridCs => new Vector4(Texels * OcclusionFeature.AtlasTiles, Texels, _occ.FineTile / Texels, OcclusionFeature.TileTexels);

        // The parked bodies near a camera, for the step: their boxes (world to box rows for x and z, top and bottom, xz bounds).
        // Kept cheap on the main thread (a street holds hundreds of bodies, mostly props): the list of bodies near a camera is
        // refreshed every BodyListEvery, their motion sampled every MotionEvery, a box worked out again only when its body moved,
        // and the buffer sent only when something changed. The nearest go first when there are more than MaxBodies.
        private sealed class BodyState
        {
            public Rigidbody Rb;
            public Matrix4x4 Local;          // the box in the body's own space
            public Vector3 Pos; public Quaternion Rot;
            public float MovingUntil, Dist;
            public bool WasParked, Data;
            public Vector4 R0, R2, Tb, Bb;
        }
        private readonly Dictionary<Rigidbody, BodyState> _bodyState = new Dictionary<Rigidbody, BodyState>();
        private readonly List<BodyState> _near = new List<BodyState>();
        private float _listAt = -1e6f, _motionAt = -1e6f;
        private bool _bodiesDirty = true;
        private int _parkedN;
        public float BodyListEvery = 2f, MotionEvery = 0.1f, BodyReach = 72f;

        private int ParkedBodies(float now)
        {
            if (now - _listAt >= BodyListEvery) { RefreshBodies(now); _listAt = now; }
            if (now - _motionAt >= MotionEvery)
            {
                float span = Mathf.Clamp(now - _motionAt, 1e-3f, 1f);
                _motionAt = now;
                foreach (var b in _near)
                {
                    if (!b.Rb) { if (b.WasParked) _bodiesDirty = true; b.WasParked = false; continue; }
                    var t = b.Rb.transform;
                    var pos = t.position; var rot = t.rotation;
                    float d = (pos - b.Pos).magnitude, a = Quaternion.Angle(rot, b.Rot);
                    if (d / span > MoverSpeed || a / span > 10f) b.MovingUntil = now + MovingHold;
                    if (d > 1e-3f || a > 0.05f) { b.Pos = pos; b.Rot = rot; b.Data = false; }
                    bool parked = now >= b.MovingUntil;
                    if (parked != b.WasParked || parked && !b.Data) _bodiesDirty = true;
                    b.WasParked = parked;
                }
            }
            if (!_bodiesDirty) return _parkedN;
            _bodiesDirty = false;
            int nb = 0;
            foreach (var b in _near)
            {
                if (nb >= MaxBodies) break;
                if (!b.Rb || !b.WasParked) continue;
                if (!b.Data)
                {
                    var box = b.Rb.transform.localToWorldMatrix * b.Local;
                    if (Mathf.Abs(box.determinant) < 1e-6f) continue;   // a flat box (a quad's) has no inverse: Unity's is all zeros, covering everything
                    var inv = box.inverse;
                    Vector3 lo = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), hi = -lo;
                    for (int c = 0; c < 8; c++)
                    {
                        var q = box.MultiplyPoint3x4(new Vector3((c & 1) - 0.5f, ((c >> 1) & 1) - 0.5f, ((c >> 2) & 1) - 0.5f));
                        lo = Vector3.Min(lo, q); hi = Vector3.Max(hi, q);
                    }
                    b.R0 = inv.GetRow(0); b.R2 = inv.GetRow(2);
                    b.Tb = new Vector4(hi.y, lo.y, 0f, 0f); b.Bb = new Vector4(lo.x, lo.z, hi.x, hi.z);
                    b.Data = true;
                }
                _bodyData[nb * 4] = b.R0; _bodyData[nb * 4 + 1] = b.R2; _bodyData[nb * 4 + 2] = b.Tb; _bodyData[nb * 4 + 3] = b.Bb;
                nb++;
            }
            if (nb > 0) _bodyBuf.SetData(_bodyData, 0, 0, nb * 4);
            _parkedN = nb;
            return nb;
        }

        // The bodies within BodyReach of a camera (the field's list), nearest first. A body seen for the first time is parked
        // unless its velocity says it moves: a load or a join mid-rain seeds that same frame, and a car parked before the rain
        // should keep its dry patch.
        private void RefreshBodies(float now)
        {
            _camPos.Clear();
            foreach (var mc in ModCameras.All) if (mc != null && mc.Camera) _camPos.Add(mc.Camera.transform.position);
            float reach = BodyReach;
            _occ.BodyBoxes(_boxes, p =>
            {
                foreach (var c in _camPos) if (Mathf.Abs(p.x - c.x) < reach && Mathf.Abs(p.z - c.z) < reach) return true;
                return false;
            });
            _near.Clear();
            foreach (var (rb, box) in _boxes)
            {
                if (!_bodyState.TryGetValue(rb, out var b))
                {
                    var t = rb.transform;
                    b = new BodyState { Rb = rb, Local = t.worldToLocalMatrix * box, Pos = t.position, Rot = t.rotation };
                    b.MovingUntil = !rb.isKinematic && rb.velocity.magnitude > MoverSpeed ? now + MovingHold : -1f;
                    b.WasParked = now >= b.MovingUntil;
                    _bodyState[rb] = b;
                }
                var p = b.Pos;
                b.Dist = float.MaxValue;
                foreach (var c in _camPos) b.Dist = Mathf.Min(b.Dist, (p.x - c.x) * (p.x - c.x) + (p.z - c.z) * (p.z - c.z));
                _near.Add(b);
            }
            _near.Sort((x, y) => x.Dist.CompareTo(y.Dist));
            if (_bodyState.Count > 2 * _near.Count + 500)
            {
                var dead = new List<Rigidbody>();
                foreach (var kv in _bodyState) if (!kv.Key || !_near.Contains(kv.Value)) dead.Add(kv.Key);
                foreach (var d in dead) _bodyState.Remove(d);
            }
            _bodiesDirty = true;
        }

        // ---- the self-test's ----

        /// <summary>Whether a body is in the parked list the step uses (near a camera, still for MovingHold).</summary>
        public bool IsParked(Rigidbody rb) => rb && _bodyState.TryGetValue(rb, out var b) && b.WasParked && _near.Contains(b);

        /// <summary>The state round a point (side m, texels a side) into an RGBAFloat texture: water, snow, top, porosity per
        /// texel, read through the field's index as the shaders read it; r -1 where the tile isn't in the index, -2 where its
        /// slot wasn't stepped this frame. Recreated when the size changes.</summary>
        public RenderTexture View(Vector2 center, float side, int texels)
        {
            if (!Ready || !_rt) return null;
            if (!_view || _view.width != texels)
            {
                if (_view) { _view.Release(); UnityEngine.Object.Destroy(_view); }
                _view = new RenderTexture(texels, texels, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear) { name = "GO accumulation view", enableRandomWrite = true };
                _view.Create();
            }
            var cs = _sky.AccumulationCompute;
            _cb.Clear();
            _cb.SetComputeTextureParam(cs, _kView, IdIndex, _occ.Index);
            _cb.SetComputeTextureParam(cs, _kView, IdState, _rt);
            _cb.SetComputeTextureParam(cs, _kView, IdView, _view);
            _cb.SetComputeBufferParam(cs, _kView, IdFresh, _freshBuf);
            _cb.SetComputeVectorParam(cs, IdGrid, GridCs);
            _cb.SetComputeVectorParam(cs, IdViewBox, new Vector4(center.x - side / 2, center.y - side / 2, side, texels));
            _cb.DispatchCompute(cs, _kView, (texels + 7) / 8, (texels + 7) / 8, 1);
            Graphics.ExecuteCommandBuffer(_cb);
            _cb.Clear();
            return _view;
        }

        /// <summary>The self-test's: every slot starts over now, from the open levels set to these (mm).</summary>
        public void Reset(float film, float pit, float snow)
        {
            FilmOpen = film; PitOpen = pit; SnowOpen = snow;
            foreach (var s in _slots) s.SteppedMs = double.NegativeInfinity;
        }

        /// <summary>The self-test's: every fine slot's porosity queued for a measure again, so its cost shows in a window.</summary>
        public int RemeasurePorosity()
        {
            int n = 0;
            for (int i = 0; i < Slots; i++)
                if (_slots[i].Has) { _por.Request(i, _slots[i].X, _slots[i].Z, false); n++; }
            return n;
        }

        public void Dispose()
        {
            _occ?.KeepMaps.Remove(_keep);
            Off();
            _por.Dispose();
            foreach (var rt in new[] { _rt, _scratch, _view }) if (rt) { rt.Release(); UnityEngine.Object.Destroy(rt); }
            _slotBuf?.Release(); _validBuf?.Release(); _freshBuf?.Release(); _bodyBuf?.Release();
            _cb.Release();
        }
    }
}
