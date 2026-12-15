using System;
using System.Collections.Generic;
using System.Text;

namespace GraphicsOverhaul.Bake
{
    /// <summary>
    /// One renderer passing the bake's filter, active or not (GetComponentsInChildren(true)), as the hash sees it: geometry
    /// only. There's deliberately no field for materials (LampPost swaps its sharedMaterial at night; Mesh Combine Studio
    /// names its cell objects after their materials, so a cell's material enters through its path), active state
    /// (DayNightSwitch, EnableAtNight, HolidayObject, doors and progressive activation toggle it) or InstanceIDs.
    /// Terrain enters as its baked LOD meshes, one record each.
    /// </summary>
    internal struct RendererRecord
    {
        /// <summary>From the scene root down to and including the GameObject's own name, '/'-joined. Not unique: siblings
        /// can share names, and the hash counts records as a multiset.</summary>
        public string Path;
        public string Mesh;
        /// <summary>vertexCount and subMeshCount, both readable on non-readable meshes.</summary>
        public int VertexCount, SubMeshCount, Layer;
        /// <summary>World bounds, rounded to <see cref="ChunkHash.PositionStep"/> when hashed.</summary>
        public Vec3 Min, Max;

        public RendererRecord(string path, string mesh, int vertexCount, int subMeshCount, int layer, Vec3 min, Vec3 max)
        {
            Path = path;
            Mesh = mesh;
            VertexCount = vertexCount;
            SubMeshCount = subMeshCount;
            Layer = layer;
            Min = min;
            Max = max;
        }
    }

    /// <summary>One light, with its serialized values read before DynamicLight touches them.</summary>
    internal struct LightRecord
    {
        public string Path;
        /// <summary>UnityEngine.LightType as an int.</summary>
        public int Type;
        public float Range, SpotAngle, Intensity;
        public Vec3 Color, Position;

        public LightRecord(string path, int type, float range, float spotAngle, Vec3 color, float intensity, Vec3 position)
        {
            Path = path;
            Type = type;
            Range = range;
            SpotAngle = spotAngle;
            Color = color;
            Intensity = intensity;
            Position = position;
        }
    }

    /// <summary>
    /// A chunk's geometry signature (r7-bake.md section 3.3, r6-meshcombine.md section 7): each record hashed to 64 bits with
    /// FNV-1a over a fixed byte layout (UTF-8 strings with their length, ints little-endian, floats rounded to a grid), the
    /// record hashes sorted, then hashed together with the count and the holiday. Sorting makes sibling order and Mesh
    /// Combine Studio's thread timing irrelevant. FNV-1a and not string.GetHashCode, which differs between runtimes.
    /// Rounding absorbs noise only away from a grid boundary: a value within the noise of a boundary can round either way
    /// (bake-format.md has the measured rates). A move of a full step or more always changes the hash.
    /// </summary>
    internal static class ChunkHash
    {
        /// <summary>Bumped when the rules change, so old signatures stop matching (the safe direction).</summary>
        public const int Version = 1;
        public const double PositionStep = 0.05, RangeStep = 0.05, AngleStep = 0.1, ColorStep = 1.0 / 255.0, IntensityStep = 0.01;

        public static ulong Of(RendererRecord r)
        {
            var h = Fnv64.Start;
            h.Byte((byte)'R');
            h.Str(r.Path);
            h.Str(r.Mesh);
            h.Int(r.VertexCount);
            h.Int(r.SubMeshCount);
            h.Int(r.Layer);
            h.Vec(r.Min, PositionStep);
            h.Vec(r.Max, PositionStep);
            return h.Value;
        }

        public static ulong Of(LightRecord l)
        {
            var h = Fnv64.Start;
            h.Byte((byte)'L');
            h.Str(l.Path);
            h.Int(l.Type);
            h.Long(Round(l.Range, RangeStep));
            h.Long(Round(l.SpotAngle, AngleStep));
            h.Long(Round(l.Intensity, IntensityStep));
            h.Vec(l.Color, ColorStep);
            h.Vec(l.Position, PositionStep);
            return h.Value;
        }

        /// <summary>The chunk's signature. Record order doesn't matter; repeated identical records count.</summary>
        public static ulong Compute(IList<RendererRecord> renderers, IList<LightRecord> lights, string holiday)
        {
            int nr = renderers?.Count ?? 0, nl = lights?.Count ?? 0;
            var all = new ulong[nr + nl];
            for (int i = 0; i < nr; i++) all[i] = Of(renderers[i]);
            for (int i = 0; i < nl; i++) all[nr + i] = Of(lights[i]);
            Array.Sort(all);
            var h = Fnv64.Start;
            h.Str("GOCH");
            h.Int(Version);
            h.Int(all.Length);
            foreach (ulong v in all) h.Long((long)v);
            h.Str(holiday);
            return h.Value;
        }

        /// <summary>v on a grid of step, in doubles so every runtime rounds alike.</summary>
        public static long Round(float v, double step) => (long)Math.Floor(v / step + 0.5);
    }

    /// <summary>64-bit FNV-1a. Each step is a bijection of the state, so two inputs of the same length that differ anywhere
    /// always hash apart.</summary>
    internal struct Fnv64
    {
        public ulong Value;

        public static Fnv64 Start => new Fnv64 { Value = 14695981039346656037UL };

        public void Byte(byte b)
        {
            Value ^= b;
            Value *= 1099511628211UL;
        }

        public void Int(int v)
        {
            for (int i = 0; i < 4; i++) Byte((byte)(v >> (8 * i)));
        }

        public void Long(long v)
        {
            for (int i = 0; i < 8; i++) Byte((byte)(v >> (8 * i)));
        }

        public void Str(string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s ?? "");
            Int(b.Length);
            foreach (byte x in b) Byte(x);
        }

        public void Vec(Vec3 v, double step)
        {
            Long(ChunkHash.Round(v.X, step));
            Long(ChunkHash.Round(v.Y, step));
            Long(ChunkHash.Round(v.Z, step));
        }
    }
}
