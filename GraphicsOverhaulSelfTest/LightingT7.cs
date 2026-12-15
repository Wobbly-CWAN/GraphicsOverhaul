// Graphics Overhaul self-test, mode light-t7: strategy.md T7, a per-pass GPU timer without a native plugin. D3D11 timestamp
// queries, called through the COM vtables from C#, only inside CommandBuffer.IssuePluginEventAndData callbacks (the render
// thread owns the immediate context; the main thread never touches it). Staged, each stage gated on the one before:
//   1. the callback alone: it counts, keeps its thread id and survives garbage collection;
//   2. the device and the immediate context from a texture's native pointer, checked with read-only calls whose answers are
//      known (QueryInterface, the feature level, the context type);
//   3. timestamp queries inside a disjoint query (their data sizes 8 and 16), read back a few frames later without flushing;
// then the timer's own checks (an empty bracket reads about 0; a load repeated 1, 2, 4, 8 times scales linearly; with the
// GPU the limit, the frame time's rise matches the timer's) and first numbers: the camera, the G-buffer, the deferred lighting
// and R4's transmittance map at 512, 1024 and 2048. Also a Recorder probe (Info only).
// Vtable slots and values from Wine's include/d3d11.idl: IUnknown QueryInterface 0, Release 2; DeviceChild GetDevice 3;
// Device CreateQuery 24, GetFeatureLevel 37, GetImmediateContext 40; DeviceContext Begin 27, End 28, GetData 29, GetType 112;
// Asynchronous GetDataSize 7; D3D11_QUERY_TIMESTAMP 2, D3D11_QUERY_TIMESTAMP_DISJOINT 3; D3D11_ASYNC_GETDATA_DONOTFLUSH 1;
// D3D11_DEVICE_CONTEXT_IMMEDIATE 0; IID_ID3D11Device db6f6ddb-ac77-4e88-8253-819df9bbf140.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;

namespace GraphicsOverhaulSelfTest
{
    /// <summary>The render-thread side of the timer. All D3D11 calls happen in <see cref="OnEvent"/>.</summary>
    internal static class D3DTimer
    {
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void RenderEvent(int id, IntPtr data);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueryInterfaceFn(IntPtr self, ref Guid iid, out IntPtr obj);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint ReleaseFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GetDeviceFn(IntPtr self, out IntPtr device);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetFeatureLevelFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GetImmediateContextFn(IntPtr self, out IntPtr context);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetTypeFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateQueryFn(IntPtr self, ref QueryDesc desc, out IntPtr query);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint GetDataSizeFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void BeginEndFn(IntPtr self, IntPtr async);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetDataFn(IntPtr self, IntPtr async, IntPtr data, uint size, uint flags);
        [StructLayout(LayoutKind.Sequential)] private struct QueryDesc { public int Query; public uint MiscFlags; }

        public const int OpCount = 1, OpInit = 2, OpQueries = 3, OpFrameBegin = 4, OpFrameEnd = 5, OpStamp = 6, OpRelease = 7;
        // The same with the slot kept on the render thread (it moves on at each frame's begin), so a command buffer recorded
        // once can stamp every frame (GpuProfile).
        public const int OpFrameBeginAuto = 8, OpStampAuto = 9, OpFrameEndAuto = 10;
        public const int Slots = 6, Markers = 160, Rows = 256;
        public static int Id(int op, int slot, int marker) => op * 1000000 + slot * 1000 + marker;
        private static int _cur;

        // Rooted for the process's life: native code holds the pointer.
        private static readonly RenderEvent Callback = OnEvent;
        public static readonly IntPtr CallbackPtr = Marshal.GetFunctionPointerForDelegate(Callback);

        // Stage 1
        public static int Count;
        public static readonly int[] ThreadIds = new int[8];
        public static int ThreadCount;
        public static string Error;
        // Stage 2
        public static IntPtr Resource, Device, Context;
        public static int QiHr = int.MinValue, QiSame = -1, FeatureLevel = -1, ContextType = -1;
        // Stage 3
        public static int CreateHr = int.MinValue;
        public static uint TsSize, DjSize;
        public static int NotReady, DisjointCount, Polled;
        private static readonly IntPtr[,] Ts = new IntPtr[Slots, Markers];
        private static readonly IntPtr[] Dj = new IntPtr[Slots];
        private static readonly bool[] Open = new bool[Slots], Issued = new bool[Slots];
        private static readonly bool[,] Stamped = new bool[Slots, Markers];
        private static IntPtr _buf;
        private static BeginEndFn _begin, _end;
        private static GetDataFn _getData;
        // Results: one row per finished frame: frequency, then each marker's tick (0 where not stamped).
        public static readonly object Lock = new object();
        public static readonly ulong[,] Results = new ulong[Rows, Markers + 1];
        public static int Written;

        private static T Fn<T>(IntPtr obj, int slot) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * IntPtr.Size));

        private static void OnEvent(int id, IntPtr data)
        {
            try
            {
                int op = id / 1000000, slot = id / 1000 % 1000, marker = id % 1000;
                if (op >= OpFrameBeginAuto)
                {
                    if (op == OpFrameBeginAuto) _cur = (_cur + 1) % Slots;
                    slot = _cur;
                    op = op == OpFrameBeginAuto ? OpFrameBegin : op == OpStampAuto ? OpStamp : OpFrameEnd;
                }
                switch (op)
                {
                    case OpCount:
                    {
                        Count++;
                        int tid = Environment.CurrentManagedThreadId;
                        bool seen = false;
                        for (int i = 0; i < ThreadCount; i++) if (ThreadIds[i] == tid) seen = true;
                        if (!seen && ThreadCount < ThreadIds.Length) ThreadIds[ThreadCount++] = tid;
                        break;
                    }
                    case OpInit:
                    {
                        Fn<GetDeviceFn>(Resource, 3)(Resource, out var dev);
                        Device = dev;
                        if (dev == IntPtr.Zero) break;
                        var iid = new Guid("db6f6ddb-ac77-4e88-8253-819df9bbf140");
                        QiHr = Fn<QueryInterfaceFn>(dev, 0)(dev, ref iid, out var dev2);
                        if (QiHr == 0) { QiSame = dev2 == dev ? 1 : 0; Fn<ReleaseFn>(dev2, 2)(dev2); }
                        FeatureLevel = Fn<GetFeatureLevelFn>(dev, 37)(dev);
                        Fn<GetImmediateContextFn>(dev, 40)(dev, out var ctx);
                        Context = ctx;
                        if (ctx != IntPtr.Zero) ContextType = Fn<GetTypeFn>(ctx, 112)(ctx);
                        break;
                    }
                    case OpQueries:
                    {
                        var create = Fn<CreateQueryFn>(Device, 24);
                        CreateHr = 0;
                        for (int s = 0; s < Slots; s++)
                        {
                            var dj = new QueryDesc { Query = 3 };
                            int hr = create(Device, ref dj, out Dj[s]);
                            if (hr != 0 && CreateHr == 0) CreateHr = hr;
                            for (int m = 0; m < Markers; m++)
                            {
                                var ts = new QueryDesc { Query = 2 };
                                hr = create(Device, ref ts, out Ts[s, m]);
                                if (hr != 0 && CreateHr == 0) CreateHr = hr;
                            }
                        }
                        if (CreateHr != 0) break;
                        TsSize = Fn<GetDataSizeFn>(Ts[0, 0], 7)(Ts[0, 0]);
                        DjSize = Fn<GetDataSizeFn>(Dj[0], 7)(Dj[0]);
                        _buf = Marshal.AllocHGlobal(16);
                        _begin = Fn<BeginEndFn>(Context, 27);
                        _end = Fn<BeginEndFn>(Context, 28);
                        _getData = Fn<GetDataFn>(Context, 29);
                        break;
                    }
                    case OpFrameBegin:
                    {
                        if (_begin == null) break;
                        if (Issued[slot]) Poll(slot);
                        for (int m = 0; m < Markers; m++) Stamped[slot, m] = false;
                        _begin(Context, Dj[slot]);
                        Open[slot] = true;
                        break;
                    }
                    case OpStamp:
                        if (_end == null || !Open[slot]) break;
                        _end(Context, Ts[slot, marker]);
                        Stamped[slot, marker] = true;
                        break;
                    case OpFrameEnd:
                        if (_end == null || !Open[slot]) break;
                        _end(Context, Dj[slot]);
                        Open[slot] = false; Issued[slot] = true;
                        break;
                    case OpRelease:
                    {
                        void Rel(ref IntPtr p) { if (p != IntPtr.Zero) { Fn<ReleaseFn>(p, 2)(p); p = IntPtr.Zero; } }
                        for (int s = 0; s < Slots; s++) { Rel(ref Dj[s]); for (int m = 0; m < Markers; m++) Rel(ref Ts[s, m]); Open[s] = Issued[s] = false; }
                        Rel(ref Context); Rel(ref Device);
                        if (_buf != IntPtr.Zero) { Marshal.FreeHGlobal(_buf); _buf = IntPtr.Zero; }
                        _begin = _end = null; _getData = null;
                        break;
                    }
                }
            }
            catch (Exception e)
            {
                if (Error == null) Error = $"{e.GetType().Name}: {e.Message}";
            }
        }

        // The slot's queries from Slots frames ago. Not ready: dropped and counted, never waited on.
        private static void Poll(int slot)
        {
            Issued[slot] = false;
            Polled++;
            if (_getData(Context, Dj[slot], _buf, 16, 1) != 0) { NotReady++; return; }
            ulong freq = (ulong)Marshal.ReadInt64(_buf, 0);
            if (Marshal.ReadInt32(_buf, 8) != 0) { DisjointCount++; return; }
            lock (Lock)
            {
                int row = Written % Rows;
                Results[row, 0] = freq;
                for (int m = 0; m < Markers; m++)
                {
                    ulong t = 0;
                    if (Stamped[slot, m])
                    {
                        if (_getData(Context, Ts[slot, m], _buf, 8, 1) != 0) { NotReady++; return; }
                        t = (ulong)Marshal.ReadInt64(_buf, 0);
                    }
                    Results[row, m + 1] = t;
                }
                Written++;
            }
        }
    }

    public partial class SelfTest
    {
        private ComputeShader _cloudShadowCs;

        // The brackets the stamps make: (name, from marker, to marker).
        private static readonly (string name, int a, int b)[] T7Brackets =
        {
            ("camera (BeforeGBuffer to AfterEverything)", 0, 8),
            ("G-buffer (BeforeGBuffer to AfterGBuffer)", 0, 1),
            ("empty bracket", 2, 3),
            ("load", 4, 5),
            ("deferred lighting (BeforeLighting to AfterLighting)", 6, 7),
        };
        private const int BCamera = 0, BGbuffer = 1, BEmpty = 2, BLoad = 3, BLighting = 4;

        private IEnumerator LightT7()
        {
            Info("light-t7: strategy.md T7, a per-pass GPU timer through D3D11 timestamp queries from C# (no native plugin)");
            Info($"light-t7: {SystemInfo.graphicsDeviceVersion}, {SystemInfo.graphicsDeviceName}; game {Application.version}; " +
                 $"graphics jobs {SystemInfo.graphicsMultiThreaded} (multithreaded rendering), render thread mode via boot.config");
            if (!LoadLightBundle()) yield break;
            _cloudShadowCs = _lightComputes.FirstOrDefault(c => c && c.name == "GOCloudShadow");
            bool ready = false;
            yield return LightSetup(r => ready = r);
            if (!ready) yield break;
            var village = IslandSpots[0];
            yield return MoveTo(village.Stand);
            yield return Pin(village.Eye, village.Look);
            yield return Frames(30);
            var cam = P1Cam?.Camera;
            if (!cam) { Check("light-t7: player 1's camera", false); yield break; }

            // ---- stage 1: the callback alone ----
            int main = Environment.CurrentManagedThreadId;
            var cb1 = new CommandBuffer { name = "GO t7 stage 1" };
            cb1.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpCount, 0, 0), IntPtr.Zero);
            cam.AddCommandBuffer(CameraEvent.BeforeGBuffer, cb1);
            bool cb1On = true;
            void Drop1() { if (cb1On && cam) cam.RemoveCommandBuffer(CameraEvent.BeforeGBuffer, cb1); cb1On = false; }
            _restore.Add(() => { Drop1(); cb1.Release(); });
            int f0 = Time.frameCount, c0 = D3DTimer.Count;
            yield return Frames(30);
            int f1 = Time.frameCount, c1 = D3DTimer.Count;
            for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); yield return Frames(5); }
            int f2 = Time.frameCount, c2 = D3DTimer.Count;
            yield return Frames(30);
            int f3 = Time.frameCount, c3 = D3DTimer.Count;
            Drop1();
            var tids = string.Join(", ", D3DTimer.ThreadIds.Take(D3DTimer.ThreadCount));
            Info($"T7 stage 1: callbacks {c1 - c0} over {f1 - f0} frames, then {c3 - c2} over {f3 - f2} frames after three collections; " +
                 $"thread ids {tids} (main thread {main}); error {D3DTimer.Error ?? "none"}");
            bool s1 = D3DTimer.Error == null && c1 - c0 >= (f1 - f0) * 8 / 10 && c3 - c2 >= (f3 - f2) * 8 / 10;
            Check("T7 stage 1: a managed callback runs from a camera command buffer every frame and survives garbage collection", s1,
                $"{c1 - c0} of {f1 - f0} frames, {c3 - c2} of {f3 - f2} after GC, threads {tids}, main {main}{(D3DTimer.ThreadIds.Take(D3DTimer.ThreadCount).Contains(main) ? " (runs on the main thread)" : "")}");
            if (!s1) yield break;

            // ---- stage 2: the device and the context, read-only calls ----
            var rt = new RenderTexture(4, 4, 0, RenderTextureFormat.ARGB32) { name = "GO t7 native pointer", hideFlags = HideFlags.HideAndDontSave };
            rt.Create();
            D3DTimer.Resource = rt.GetNativeTexturePtr();
            var cbOnce = new CommandBuffer { name = "GO t7 once" };
            bool released = false;
            void ReleaseAll()
            {
                if (released) return; released = true;
                cbOnce.Clear();
                cbOnce.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpRelease, 0, 0), IntPtr.Zero);
                Graphics.ExecuteCommandBuffer(cbOnce);   // queued after every frame already sent, so nothing uses the queries after it
            }
            _restore.Add(() => { ReleaseAll(); cbOnce.Release(); if (rt) { rt.Release(); UnityEngine.Object.Destroy(rt); } });
            cbOnce.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpInit, 0, 0), IntPtr.Zero);
            Graphics.ExecuteCommandBuffer(cbOnce);
            yield return Frames(5);
            Info($"T7 stage 2: native texture {D3DTimer.Resource.ToInt64():X}, device {D3DTimer.Device.ToInt64():X}, QueryInterface(ID3D11Device) hr {D3DTimer.QiHr:X} " +
                 $"same pointer {D3DTimer.QiSame}, feature level {D3DTimer.FeatureLevel:X} (the log's '{SystemInfo.graphicsDeviceVersion}'), " +
                 $"context {D3DTimer.Context.ToInt64():X} type {D3DTimer.ContextType} (0 immediate); error {D3DTimer.Error ?? "none"}");
            bool s2 = D3DTimer.Error == null && D3DTimer.Device != IntPtr.Zero && D3DTimer.QiHr == 0 && D3DTimer.Context != IntPtr.Zero &&
                      D3DTimer.ContextType == 0 && (D3DTimer.FeatureLevel == 0xb100 || D3DTimer.FeatureLevel == 0xb000);
            Check("T7 stage 2: the device and immediate context answer read-only calls as expected (QueryInterface ok, feature level 11, immediate context)", s2,
                $"qi {D3DTimer.QiHr:X}, level {D3DTimer.FeatureLevel:X}, context type {D3DTimer.ContextType}");
            if (!s2) yield break;

            // ---- stage 3: the queries ----
            cbOnce.Clear();
            cbOnce.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpQueries, 0, 0), IntPtr.Zero);
            Graphics.ExecuteCommandBuffer(cbOnce);
            yield return Frames(5);
            bool s3 = D3DTimer.Error == null && D3DTimer.CreateHr == 0 && D3DTimer.TsSize == 8 && D3DTimer.DjSize == 16;
            Check("T7 stage 3: timestamp and disjoint queries are created with data sizes 8 and 16", s3,
                $"create hr {D3DTimer.CreateHr:X}, sizes {D3DTimer.TsSize} and {D3DTimer.DjSize}; error {D3DTimer.Error ?? "none"}");
            if (!s3) yield break;

            // ---- the per-frame brackets, re-recorded every frame with that frame's slot ----
            var events = new[] { CameraEvent.BeforeGBuffer, CameraEvent.AfterGBuffer, CameraEvent.BeforeReflections, CameraEvent.BeforeLighting, CameraEvent.AfterLighting, CameraEvent.AfterEverything };
            var cbs = events.Select(e => new CommandBuffer { name = $"GO t7 {e}" }).ToArray();
            for (int i = 0; i < events.Length; i++) cam.AddCommandBuffer(events[i], cbs[i]);
            bool attached = true;
            void Detach() { if (attached && cam) for (int i = 0; i < events.Length; i++) cam.RemoveCommandBuffer(events[i], cbs[i]); attached = false; }
            _restore.Add(() => { Detach(); foreach (var c in cbs) c.Release(); });

            var tauBuf = new ComputeBuffer(2048 * 2048, 4);
            _restore.Add(() => tauBuf.Release());
            int kernel = _cloudShadowCs ? _cloudShadowCs.FindKernel("CSTau") : -1;
            Vector4 pa = Shader.GetGlobalVector("_GOPuffA"), pb = Shader.GetGlobalVector("_GOPuffB"), pc = Shader.GetGlobalVector("_GOPuffC"), pd = Shader.GetGlobalVector("_GOPuffD");
            if (pa.x <= 0f) { pa = new Vector4(280f, 4200f, 0.56f, 0.12f); pb = new Vector4(2000f, 700f, 0f, 1f); pc = Vector4.zero; pd = new Vector4(1f, 0f, 0f, 0f); Info("light-t7: the clouds' globals are unset; R4's load uses look-dev's defaults"); }
            else Info($"light-t7: the clouds' globals A {pa} B {pb} C {pc} D {pd}");
            var sun = ModTime.Sun;
            Vector3 toLight = sun ? -sun.transform.forward : Vector3.up;
            int loadN = 0, loadSize = 512;
            bool recorderSample = false;
            void Record(int frame)
            {
                int s = frame % D3DTimer.Slots;
                foreach (var c in cbs) c.Clear();
                void Stamp(CommandBuffer c, int m) => c.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpStamp, s, m), IntPtr.Zero);
                cbs[0].IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpFrameBegin, s, 0), IntPtr.Zero);
                Stamp(cbs[0], 0);
                Stamp(cbs[1], 1);
                Stamp(cbs[2], 2); Stamp(cbs[2], 3);
                Stamp(cbs[2], 4);
                if (loadN > 0 && kernel >= 0)
                {
                    var c = cbs[2];
                    if (recorderSample) c.BeginSample("GOT7Rec");
                    foreach (var (id, v) in new[] { ("_GOPuffA", pa), ("_GOPuffB", pb), ("_GOPuffC", pc), ("_GOPuffD", pd) }) c.SetComputeVectorParam(_cloudShadowCs, id, v);
                    var eye = cam.transform.position;
                    c.SetComputeVectorParam(_cloudShadowCs, "_GOShadowArea", new Vector4(eye.x, eye.z, 2200f, loadSize));
                    c.SetComputeVectorParam(_cloudShadowCs, "_GOShadowLight", new Vector4(toLight.x, toLight.y, toLight.z, 0.01f));
                    c.SetComputeVectorParam(_cloudShadowCs, "_GOShadowSteps", new Vector4(24f, 160f, 0f, 0f));
                    c.SetComputeBufferParam(_cloudShadowCs, kernel, "_GOTau", tauBuf);
                    for (int k = 0; k < loadN; k++) c.DispatchCompute(_cloudShadowCs, kernel, (loadSize + 7) / 8, (loadSize + 7) / 8, 1);
                    if (recorderSample) c.EndSample("GOT7Rec");
                }
                Stamp(cbs[2], 5);
                Stamp(cbs[3], 6);
                Stamp(cbs[4], 7);
                Stamp(cbs[5], 8);
                cbs[5].IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpFrameEnd, s, 0), IntPtr.Zero);
            }
            bool recording = true;
            IEnumerator Recorder_()
            {
                while (recording) { Record(Time.frameCount); yield return null; }
            }
            StartCoroutine(Recorder_());
            _restore.Add(() => recording = false);

            int vs0 = QualitySettings.vSyncCount, fps0 = Application.targetFrameRate;
            QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1;
            _restore.Add(() => { QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0; });

            // One measurement: the medians per bracket over n finished frames, and the frame time over the same stretch.
            double[] med = null; float frameMed = 0f; int rows = 0;
            IEnumerator Measure(string label, int frames = 150)
            {
                yield return Frames(30);
                int w0; lock (D3DTimer.Lock) w0 = D3DTimer.Written;
                int nr0 = D3DTimer.NotReady, dj0 = D3DTimer.DisjointCount;
                var dts = new List<float>(frames);
                for (int i = 0; i < frames; i++) { yield return null; dts.Add(Time.unscaledDeltaTime * 1000f); }
                yield return Frames(D3DTimer.Slots + 2);
                var per = T7Brackets.Select(_ => new List<double>()).ToArray();
                lock (D3DTimer.Lock)
                {
                    int w1 = D3DTimer.Written;
                    for (int r = Math.Max(w0, w1 - D3DTimer.Rows + 1); r < w1; r++)
                    {
                        int row = r % D3DTimer.Rows;
                        double freq = D3DTimer.Results[row, 0];
                        if (freq <= 0) continue;
                        for (int b = 0; b < T7Brackets.Length; b++)
                        {
                            ulong ta = D3DTimer.Results[row, T7Brackets[b].a + 1], tb = D3DTimer.Results[row, T7Brackets[b].b + 1];
                            if (ta == 0 || tb == 0 || tb < ta) continue;
                            per[b].Add((tb - ta) / freq * 1000.0);
                        }
                    }
                    rows = w1 - w0;
                }
                med = per.Select(l => { if (l.Count == 0) return double.NaN; l.Sort(); return l[l.Count / 2]; }).ToArray();
                dts.Sort(); frameMed = dts[dts.Count / 2];
                Info($"T7 {label}: {rows} timed frames (not ready {D3DTimer.NotReady - nr0}, disjoint {D3DTimer.DisjointCount - dj0}); frame median {frameMed:0.00} ms; " +
                     string.Join("; ", T7Brackets.Select((b, i) => $"{b.name} {med[i]:0.000} ms (n {per[i].Count})")));
            }

            // ---- the timer's own checks ----
            loadN = 0;
            yield return Measure("baseline, no load");
            var baseline = (double[])med.Clone(); float baseFrame = frameMed;
            Check("T7: the timer returns results (frames timed, none disjoint)", rows > 50 && !double.IsNaN(baseline[BCamera]), $"{rows} frames, camera {baseline[BCamera]:0.000} ms");
            Check("T7: an empty bracket reads about 0 (below 0.05 ms)", baseline[BEmpty] < 0.05, $"{baseline[BEmpty]:0.0000} ms");
            Check("T7: the camera's GPU time is positive and below the frame time", baseline[BCamera] > 0.05 && baseline[BCamera] < baseFrame, $"camera {baseline[BCamera]:0.000} ms, frame {baseFrame:0.00} ms");

            if (kernel < 0) { Check("T7: R4's compute (GOCloudShadow) is in the bundle", false); }
            else
            {
                loadSize = 1024;
                var lin = new Dictionary<int, double>();
                foreach (var n in new[] { 1, 2, 4, 8 })
                {
                    loadN = n;
                    yield return Measure($"load: transmittance map 1024 squared x{n}");
                    lin[n] = med[BLoad];
                }
                double one = lin[1];
                var ratios = string.Join(", ", new[] { 2, 4, 8 }.Select(n => $"x{n} {lin[n] / one:0.00}"));
                bool linear = one > 0.005 && new[] { 2, 4, 8 }.All(n => Math.Abs(lin[n] / one / n - 1.0) < 0.25);
                Check("T7: a load repeated 1, 2, 4 and 8 times scales linearly (within 25%)", linear, $"x1 {one:0.000} ms; ratios {ratios}");

                // With the GPU the limit, the frame time's rise matches the timer's. Only with a timer that passed the linearity
                // check, so the repeat count it picks (aiming at 8 and 16 ms) can be trusted.
                if (linear) {
                loadSize = 2048; loadN = 1;
                yield return Measure("load: transmittance map 2048 squared x1");
                double per2048 = med[BLoad];
                int nA = Math.Max(1, Math.Min(32, (int)Math.Ceiling(8.0 / Math.Max(Math.Max(per2048, lin[1] * 2.0), 0.05))));
                int nB = Math.Min(64, nA * 2);
                loadN = nA; yield return Measure($"GPU-bound A: 2048 squared x{nA}");
                double tA = med[BLoad], cA = med[BCamera]; float fA = frameMed;
                loadN = nB; yield return Measure($"GPU-bound B: 2048 squared x{nB}");
                double tB = med[BLoad], cB = med[BCamera]; float fB = frameMed;
                double dt = tB - tA, df = fB - fA;
                Info($"T7 frame agreement: timer load {tA:0.00} -> {tB:0.00} ms (+{dt:0.00}), camera {cA:0.00} -> {cB:0.00}, frame {fA:0.00} -> {fB:0.00} ms (+{df:0.00})");
                Check("T7: with the GPU the limit, the frame time rises as much as the timer says (within 20% or 0.5 ms)",
                    fA > baseFrame + 1f && Math.Abs(df - dt) < Math.Max(0.5, 0.2 * dt), $"timer +{dt:0.00} ms, frame +{df:0.00} ms (baseline frame {baseFrame:0.00})");
                } else Info("T7: the GPU-bound check skipped: the timer failed the linearity check");

                // First numbers: R4's map at three sizes, one dispatch each.
                foreach (var size in new[] { 512, 1024, 2048 })
                {
                    loadSize = size; loadN = 1;
                    yield return Measure($"R4 transmittance map {size} squared, one dispatch, sun elevation {Mathf.Asin(Mathf.Clamp(toLight.y, -1f, 1f)) * Mathf.Rad2Deg:0} degrees");
                    Info($"T7 R4: {size} squared over 4400 m costs {med[BLoad]:0.000} ms of GPU");
                }

                // Recorder: GPU samples in this player? (Info only.)
                loadSize = 1024; loadN = 1; recorderSample = true;
                var rec = Recorder.Get("GOT7Rec");
                rec.enabled = true;
                yield return Frames(60);
                Info($"T7 Recorder: SystemInfo.supportsGpuRecorder {SystemInfo.supportsGpuRecorder}; Recorder 'GOT7Rec' valid {rec.isValid}, cpu {rec.elapsedNanoseconds} ns, " +
                     $"gpu {rec.gpuElapsedNanoseconds} ns over {rec.gpuSampleBlockCount} blocks; the timer says {lin[1]:0.000} ms");
                rec.enabled = false; recorderSample = false;
            }
            loadN = 0;
            yield return Measure("baseline again");
            Info($"T7 first numbers at 1280x720, one camera, the village at noon: camera {baseline[BCamera]:0.00} ms, G-buffer {baseline[BGbuffer]:0.00} ms, deferred lighting {baseline[BLighting]:0.00} ms of GPU; frame {baseFrame:0.00} ms");

            recording = false;
            Detach();
            yield return Frames(D3DTimer.Slots + 2);
            ReleaseAll();
            yield return Frames(5);
            Check("T7: no callback error over the run, and the release ran", D3DTimer.Error == null && D3DTimer.Device == IntPtr.Zero, $"error {D3DTimer.Error ?? "none"}");
            QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0;
            ResolutionOk("end");
        }
    }
}
