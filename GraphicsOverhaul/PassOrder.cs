using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using BepInEx;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaul
{
    /// <summary>Owns the order of the mod's own per-camera command buffers at each camera event. A feature calls <see cref="Place"/>
    /// with a rank and <see cref="Remove"/> when it lets the buffer go; nothing else adds or removes these buffers. Once a frame,
    /// after every feature has recorded, <see cref="Enforce"/> puts them right if they've drifted: the mod's buffers sit after any
    /// that aren't the mod's (the game's post-processing adds its ambient-only AO at BeforeReflections, Unity adds its own), in
    /// rank order. It moves buffers only when that order is broken, so a self-test that threads its own buffers between ours
    /// (GpuProfile's "GO gpu stamp" ones) and a coordinator that only reorders on a broken order both settle.
    /// Cameras are weak keys: a camera that goes away takes its entries with it.</summary>
    public static class PassOrder
    {
        /// <summary>Where each pass goes at its event: lower runs first. Ranks only compare within one event.</summary>
        public static class Rank
        {
            // AfterGBuffer
            /// <summary>The snow buildup shells draw into the G-buffer: the only mod buffer here.</summary>
            public const int SnowShells = 0;

            // BeforeReflections
            /// <summary>Fresh snow rewrites the G-buffer's surface and writes the snow mask: first, so the wetness can read the mask.</summary>
            public const int FreshSnow = 0;
            /// <summary>The wetness reads the snow's mask (it leaves snowy pixels alone) and wets the G-buffer: after the snow.</summary>
            public const int Wetness = 10;
            /// <summary>GTAO and its linear compose read the finished G-buffer (the snow and the wet surface): last at this event.</summary>
            public const int Gtao = 20;

            // AfterLighting
            /// <summary>The screen-space GI adds linear light into the light buffer: before the encode turns it to gamma, and before the
            /// wet reflections so its history never holds view-dependent specular.</summary>
            public const int Ssgi = 0;
            /// <summary>The wet reflections add specular to the linear light: after the GI, before the encode.</summary>
            public const int WetReflections = 10;
            /// <summary>The linear encode turns the linear light to the game's gamma frame: last.</summary>
            public const int Encode = 20;

            // Events where only one mod buffer sits: placed through the coordinator all the same.
            /// <summary>AfterSkybox: the clouds' draw, first at the event.</summary>
            public const int Clouds = 0;
            /// <summary>The exposure meter copies the frame at its own event (ExposureMeter.At, AfterSkybox today, where the clouds
            /// draw), attached for one render: after the clouds, so it meters the sky with them.</summary>
            public const int ExposureMeter = 10;
            /// <summary>AfterForwardAlpha: the precipitation streaks, over the transparents.</summary>
            public const int Precip = 0;
            /// <summary>AfterForwardAlpha: the lens bloom on the physical model reads the finished frame: after the streaks.</summary>
            public const int Bloom = 10;
        }

        private sealed class Entry
        {
            public CommandBuffer Cb;
            public int Rank, Seq;
        }

        private sealed class State
        {
            public readonly Dictionary<CameraEvent, List<Entry>> Events = new Dictionary<CameraEvent, List<Entry>>();
        }

        private static readonly ConditionalWeakTable<Camera, State> Cams = new ConditionalWeakTable<Camera, State>();
        private static int _seq;
        // Camera.GetCommandBuffers hands back new managed wrappers each call, so a buffer is known by its native pointer.
        private static readonly Func<CommandBuffer, IntPtr> PtrOf = MakePtrOf();
        private static Func<CommandBuffer, IntPtr> MakePtrOf()
        {
            var f = typeof(CommandBuffer).GetField("m_Ptr", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (f == null || f.FieldType != typeof(IntPtr)) return null;
            var p = System.Linq.Expressions.Expression.Parameter(typeof(CommandBuffer), "cb");
            return System.Linq.Expressions.Expression.Lambda<Func<CommandBuffer, IntPtr>>(System.Linq.Expressions.Expression.Field(p, f), p).Compile();
        }
        private static bool Same(CommandBuffer a, CommandBuffer b) =>
            ReferenceEquals(a, b) || (a != null && b != null && (PtrOf != null ? PtrOf(a) == PtrOf(b) : a.name == b.name));
        /// <summary>How many times an event's buffers were put back in order (the self-test's: it stays still once settled, unless
        /// the camera hands back new wrappers for the same buffers, which would make every frame a reorder).</summary>
        public static int Fixes { get; private set; }
        private static ModCameraHook _hook;

        /// <summary>Starts the per-frame check (a late BeforeRender hook) and the clean-up when a camera is removed.</summary>
        public static void Start(BaseUnityPlugin mod)
        {
            _hook?.Dispose();
            _hook = ModCameras.OnBeforeRender(mod, "pass order", c => Enforce(c.Camera), 50);
            ModCameras.Removed += Gone;
            BepInEx.Logging.Logger.CreateLogSource("GraphicsOverhaul.PassOrder").LogInfo(PtrOf != null ? "Pass order: buffers matched by native pointer" : "Pass order: no m_Ptr on CommandBuffer, buffers matched by name");
        }

        public static void Stop()
        {
            _hook?.Dispose();
            _hook = null;
            ModCameras.Removed -= Gone;
        }

        private static void Gone(ModCamera c)
        {
            if (!ReferenceEquals(c?.Camera, null)) Cams.Remove(c.Camera);
        }

        /// <summary>Adds <paramref name="cb"/> at <paramref name="e"/> on the camera, in its rank's place. Placing a buffer that's
        /// already placed only changes its rank (and puts it right if it has drifted).</summary>
        public static void Place(Camera cam, CameraEvent e, CommandBuffer cb, int rank)
        {
            if (!cam || cb == null) return;
            var st = Cams.GetOrCreateValue(cam);
            if (!st.Events.TryGetValue(e, out var list)) st.Events[e] = list = new List<Entry>();
            var en = list.Find(x => x.Cb == cb);
            if (en == null) list.Add(en = new Entry { Cb = cb, Seq = ++_seq });
            en.Rank = rank;
            Fix(cam, e, list);
        }

        /// <summary>Takes <paramref name="cb"/> off the camera and forgets it. Safe on a camera that's gone.</summary>
        public static void Remove(Camera cam, CameraEvent e, CommandBuffer cb)
        {
            if (ReferenceEquals(cam, null) || cb == null) return;
            if (Cams.TryGetValue(cam, out var st) && st.Events.TryGetValue(e, out var list)) list.RemoveAll(x => x.Cb == cb);
            if (cam) cam.RemoveCommandBuffer(e, cb);
        }

        /// <summary>The mod's buffers at the event on this camera, as the camera runs them (the self-test's).</summary>
        public static string[] Names(Camera cam, CameraEvent e)
        {
            var names = new List<string>();
            if (cam) foreach (var cb in cam.GetCommandBuffers(e)) names.Add(cb.name);
            return names.ToArray();
        }

        /// <summary>Once per camera per frame, after every feature has recorded: puts back any event whose buffers have drifted.</summary>
        public static void Enforce(Camera cam)
        {
            if (!cam || !Cams.TryGetValue(cam, out var st)) return;
            foreach (var kv in st.Events) if (kv.Value.Count > 0) Fix(cam, kv.Key, kv.Value);
        }

        // A buffer a test put there on purpose, or its timing stamp: left where it is, wherever it sits among ours.
        private static bool Exempt(CommandBuffer cb) => cb.name != null && (cb.name.StartsWith("GO ", StringComparison.Ordinal) || cb.name.Contains("selftest"));

        private static void Fix(Camera cam, CameraEvent e, List<Entry> list)
        {
            list.Sort((a, b) => a.Rank != b.Rank ? a.Rank.CompareTo(b.Rank) : a.Seq.CompareTo(b.Seq));
            var cur = cam.GetCommandBuffers(e);
            int next = 0, first = -1;
            bool ok = true;
            for (int i = 0; i < cur.Length && ok; i++)
            {
                if (next < list.Count && Same(cur[i], list[next].Cb)) { if (first < 0) first = i; next++; }
                else if (first >= 0 && !Exempt(cur[i])) ok = false;   // after ours: one of ours out of rank order, or a foreign buffer
            }
            if (ok && next == list.Count) return;
            Fixes++;
            foreach (var en in list) cam.RemoveCommandBuffer(e, en.Cb);
            foreach (var en in list) cam.AddCommandBuffer(e, en.Cb);
        }
    }
}
