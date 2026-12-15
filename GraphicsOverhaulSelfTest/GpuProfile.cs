// Graphics Overhaul self-test helper: the GPU time of every pass, per camera, and the frame's headroom.
// The game is CPU-bound (about 7 ms a frame on the 3060 Ti), so a GPU pass costs nothing visible until the GPU's work outgrows
// the CPU's frame (the owner, 2026-12-16: "shaders run in parallel. Costs don't accumulate"). On the GPU itself the passes run
// one after another, so their times do add up, and that sum against the frame is what a budget is judged on.
// How: T7's D3D11 timestamp queries (D3DTimer, in LightingT7.cs), stamped from command buffers the test slots in between the
// command buffers already at each camera event: [stamp, cb, stamp, cb, stamp]. Each bracket between two stamps is one command
// buffer (named after it: "GraphicsOverhaul wetness"), and the gap from one event's last stamp to the next event's first is
// Unity's own work between them (the G-buffer, the lighting, the forward pass). Stamps are recorded once (the slot moves on
// on the render thread), and the order is checked every frame, since the mod re-adds some of its buffers to reorder them.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        // The built-in deferred path's camera events, in the order they run.
        private static readonly CameraEvent[] GpuEvents =
        {
            CameraEvent.BeforeGBuffer, CameraEvent.AfterGBuffer, CameraEvent.BeforeReflections, CameraEvent.AfterReflections,
            CameraEvent.BeforeLighting, CameraEvent.AfterLighting, CameraEvent.BeforeFinalPass, CameraEvent.AfterFinalPass,
            CameraEvent.BeforeForwardOpaque, CameraEvent.AfterForwardOpaque, CameraEvent.BeforeImageEffectsOpaque,
            CameraEvent.AfterImageEffectsOpaque, CameraEvent.BeforeSkybox, CameraEvent.AfterSkybox, CameraEvent.BeforeForwardAlpha,
            CameraEvent.AfterForwardAlpha, CameraEvent.BeforeHaloAndLensFlares, CameraEvent.AfterHaloAndLensFlares,
            CameraEvent.BeforeImageEffects, CameraEvent.AfterImageEffects, CameraEvent.AfterEverything,
        };

        private sealed class GpuStamp { public CommandBuffer Cb; public int Marker; public string After; }
        private sealed class GpuCam
        {
            public Camera Cam; public int Index;
            // Per event: the stamps in order, and the command buffers between them (null where the event has none yet).
            public readonly Dictionary<CameraEvent, List<GpuStamp>> Stamps = new Dictionary<CameraEvent, List<GpuStamp>>();
        }

        /// <summary>What one profile measured: medians over the frames read, in ms.</summary>
        public sealed class GpuResult
        {
            public float FrameMs;                                   // frame time (vsync off, no cap): the slower of CPU and GPU
            public double GpuMs;                                    // the GPU's work: every camera's first stamp to its last, summed
            public int Frames;                                      // frames with a full set of stamps
            public readonly Dictionary<string, double> Pass = new Dictionary<string, double>();   // "cam1 GraphicsOverhaul wetness", "cam1 AfterGBuffer>BeforeReflections"
            public double HeadroomMs => FrameMs - GpuMs;            // the GPU's idle time while the CPU finishes the frame
            public double Of(string pass) => Pass.Where(kv => kv.Key.EndsWith(" " + pass)).Sum(kv => kv.Value);   // summed over cameras
        }

        private readonly List<GpuCam> _gpuCams = new List<GpuCam>();
        private CommandBuffer _gpuBegin, _gpuEnd;
        private int _gpuNext;
        private bool _gpuOn, _gpuReady, _gpuTried;
        private RenderTexture _gpuRt;

        /// <summary>Starts the D3D11 timer once per process. Sets _gpuReady.</summary>
        private IEnumerator GpuTimerInit()
        {
            if (_gpuTried) yield break;
            _gpuTried = true;
            _gpuRt = new RenderTexture(4, 4, 0, RenderTextureFormat.ARGB32) { name = "GO gpu profile timer", hideFlags = HideFlags.HideAndDontSave };
            _gpuRt.Create();
            D3DTimer.Resource = _gpuRt.GetNativeTexturePtr();
            var once = new CommandBuffer { name = "GO gpu profile init" };
            once.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpInit, 0, 0), IntPtr.Zero);
            Graphics.ExecuteCommandBuffer(once);
            yield return Frames(5);
            once.Clear();
            once.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpQueries, 0, 0), IntPtr.Zero);
            Graphics.ExecuteCommandBuffer(once);
            yield return Frames(5);
            once.Release();
            _gpuReady = D3DTimer.Error == null && D3DTimer.Device != IntPtr.Zero && D3DTimer.ContextType == 0 && D3DTimer.CreateHr == 0
                        && D3DTimer.TsSize == 8 && D3DTimer.DjSize == 16;
            Info($"gpu profile: the D3D11 timer {(_gpuReady ? "runs" : "doesn't start")} (create {D3DTimer.CreateHr:X}, error {D3DTimer.Error ?? "none"})");
        }

        private int GpuMarker()
        {
            if (_gpuNext >= D3DTimer.Markers) throw new InvalidOperationException("gpu profile: out of markers");
            return _gpuNext++;
        }

        private GpuStamp GpuNewStamp(string after)
        {
            int m = GpuMarker();
            var cb = new CommandBuffer { name = "GO gpu stamp" };
            cb.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpStampAuto, 0, m), IntPtr.Zero);
            return new GpuStamp { Cb = cb, Marker = m, After = after };
        }

        private static bool IsStamp(CommandBuffer cb) => cb != null && cb.name == "GO gpu stamp";

        // Puts the stamps back between the camera's command buffers wherever they've moved or a buffer has come or gone.
        private void GpuArrange(GpuCam g)
        {
            if (!g.Cam) return;
            foreach (var e in GpuEvents)
            {
                var all = g.Cam.GetCommandBuffers(e);
                var others = all.Where(cb => !IsStamp(cb)).ToList();
                if (!g.Stamps.TryGetValue(e, out var st)) g.Stamps[e] = st = new List<GpuStamp> { GpuNewStamp(null) };
                // Wanted: st[0], others[0], st[1], others[1], ... st[n]
                bool ok = all.Length == 2 * others.Count + 1 && st.Count >= others.Count + 1;
                for (int i = 0; ok && i < all.Length; i++)
                    ok = i % 2 == 0 ? all[i] == st[i / 2].Cb : all[i] == others[i / 2] && st[i / 2 + 1].After == others[i / 2].name;
                if (ok) continue;
                foreach (var cb in all) g.Cam.RemoveCommandBuffer(e, cb);
                while (st.Count < others.Count + 1) st.Add(GpuNewStamp(null));
                g.Cam.AddCommandBuffer(e, st[0].Cb);
                for (int i = 0; i < others.Count; i++)
                {
                    st[i + 1].After = others[i].name;
                    g.Cam.AddCommandBuffer(e, others[i]);
                    g.Cam.AddCommandBuffer(e, st[i + 1].Cb);
                }
                for (int i = others.Count + 1; i < st.Count; i++) st[i].After = null;
            }
        }

        private void GpuDetach()
        {
            _gpuOn = false;
            foreach (var g in _gpuCams)
                foreach (var kv in g.Stamps)
                    foreach (var s in kv.Value)
                    {
                        if (g.Cam) g.Cam.RemoveCommandBuffer(kv.Key, s.Cb);
                        s.Cb.Release();
                    }
            _gpuCams.Clear();
            _gpuNext = 0;
        }

        private IEnumerator GpuStamping()
        {
            var eof = new WaitForEndOfFrame();
            while (_gpuOn)
            {
                foreach (var g in _gpuCams) GpuArrange(g);
                Graphics.ExecuteCommandBuffer(_gpuBegin);   // before this frame's cameras render
                yield return eof;
                if (!_gpuOn) yield break;
                Graphics.ExecuteCommandBuffer(_gpuEnd);     // after every camera and the UI
                yield return null;
            }
        }

        /// <summary>Times every pass on every player camera for the given frames (vsync off, no frame cap), then puts
        /// everything back. Logs the frame, the GPU's total, the headroom and the costliest passes under the label.</summary>
        private IEnumerator GpuProfile(string label, Action<GpuResult> done, int frames = 120)
        {
            yield return GpuTimerInit();
            var res = new GpuResult();
            if (!_gpuReady) { done?.Invoke(res); yield break; }
            if (_gpuBegin == null)
            {
                _gpuBegin = new CommandBuffer { name = "GO gpu frame begin" };
                _gpuBegin.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpFrameBeginAuto, 0, 0), IntPtr.Zero);
                _gpuEnd = new CommandBuffer { name = "GO gpu frame end" };
                _gpuEnd.IssuePluginEventAndData(D3DTimer.CallbackPtr, D3DTimer.Id(D3DTimer.OpFrameEndAuto, 0, 0), IntPtr.Zero);
            }
            int idx = 0;
            foreach (var c in ModCameras.All.OrderBy(c => c.LocalPlayerId))
                if (c.Camera) _gpuCams.Add(new GpuCam { Cam = c.Camera, Index = ++idx });
            int vs0 = QualitySettings.vSyncCount, fps0 = Application.targetFrameRate;
            QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1;
            _gpuOn = true;
            StartCoroutine(GpuStamping());
            var dts = new List<float>();
            var per = new Dictionary<string, List<double>>();
            var gpu = new List<double>();
            try
            {
                yield return Frames(D3DTimer.Slots + 10);   // the arrangement settles, the slots fill
                int w0; lock (D3DTimer.Lock) w0 = D3DTimer.Written;
                for (int i = 0; i < frames; i++) { yield return null; dts.Add(Time.unscaledDeltaTime * 1000f); }
                yield return Frames(D3DTimer.Slots + 2);
                lock (D3DTimer.Lock)
                {
                    int w1 = D3DTimer.Written;
                    for (int r = Math.Max(w0, w1 - D3DTimer.Rows + 1); r < w1; r++)
                    {
                        int row = r % D3DTimer.Rows;
                        double freq = D3DTimer.Results[row, 0];
                        if (freq <= 0) continue;
                        double total = 0;
                        foreach (var g in _gpuCams)
                        {
                            ulong first = 0, last = 0, prev = 0;
                            string prevName = null;
                            foreach (var e in GpuEvents)
                            {
                                if (!g.Stamps.TryGetValue(e, out var st)) continue;
                                for (int i = 0; i < st.Count; i++)
                                {
                                    ulong t = D3DTimer.Results[row, st[i].Marker + 1];
                                    if (t == 0) continue;   // this event didn't run on this camera
                                    string name = i == 0 ? $"{prevName ?? "?"}>{e}" : st[i].After;
                                    if (prev != 0 && t >= prev && name != null)
                                    {
                                        string key = $"cam{g.Index} {name}";
                                        if (!per.TryGetValue(key, out var l)) per[key] = l = new List<double>();
                                        l.Add((t - prev) / freq * 1000.0);
                                    }
                                    if (first == 0) first = t;
                                    last = t; prev = t;
                                    prevName = e.ToString();
                                }
                            }
                            if (first != 0 && last > first) total += (last - first) / freq * 1000.0;
                        }
                        if (total > 0) gpu.Add(total);
                    }
                }
            }
            finally
            {
                GpuDetach();
                QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0;
            }
            double Med(List<double> l) { l.Sort(); return l.Count > 0 ? l[l.Count / 2] : double.NaN; }
            dts.Sort();
            res.FrameMs = dts.Count > 0 ? dts[dts.Count / 2] : float.NaN;
            res.GpuMs = Med(gpu);
            res.Frames = gpu.Count;
            foreach (var kv in per) res.Pass[kv.Key] = Med(kv.Value);
            var top = res.Pass.Where(kv => kv.Value >= 0.02).OrderByDescending(kv => kv.Value).Take(14)
                              .Select(kv => $"{kv.Key} {kv.Value:0.00}");
            Info($"gpu {label}: frame {res.FrameMs:0.00} ms, GPU {res.GpuMs:0.00} ms over {idx} camera(s), headroom {res.HeadroomMs:0.00} ms " +
                 $"({(res.HeadroomMs > 1.0 ? "CPU-bound" : "GPU-bound or close")}), {res.Frames} frames; passes: {string.Join(", ", top)}");
            done?.Invoke(res);
        }
    }
}
