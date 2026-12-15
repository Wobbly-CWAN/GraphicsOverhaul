// Graphics Overhaul: Unity's deferred shader slots (GraphicsSettings' custom DeferredShading and DeferredReflections), shared
// by the features that need our shaders in them: the cloud shadows (DeferredShading) and the linear lighting (both). The
// first holder puts our shader in; what was there comes back when the last lets go.
using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaul
{
    internal static class DeferredSlots
    {
        private sealed class Slot
        {
            public readonly HashSet<object> Holders = new HashSet<object>();
            public Shader Was;
            public BuiltinShaderMode ModeWas;
        }

        private static readonly Dictionary<BuiltinShaderType, Slot> Slots = new Dictionary<BuiltinShaderType, Slot>();

        /// <summary>Holds the slot with our shader (once per holder; a no-op if it already holds it).</summary>
        public static void Take(object holder, BuiltinShaderType type, Shader shader, ManualLogSource log)
        {
            if (!shader) return;
            if (!Slots.TryGetValue(type, out var s)) Slots[type] = s = new Slot();
            if (!s.Holders.Add(holder) || s.Holders.Count > 1) return;
            s.Was = GraphicsSettings.GetCustomShader(type);
            s.ModeWas = GraphicsSettings.GetShaderMode(type);
            GraphicsSettings.SetCustomShader(type, shader);
            GraphicsSettings.SetShaderMode(type, BuiltinShaderMode.UseCustom);
            log?.LogInfo($"The {type} slot is now '{GraphicsSettings.GetCustomShader(type)?.name}' ({GraphicsSettings.GetShaderMode(type)}).");
        }

        /// <summary>Lets go of the slot; the last holder puts back what was there.</summary>
        public static void Give(object holder, BuiltinShaderType type)
        {
            if (!Slots.TryGetValue(type, out var s) || !s.Holders.Remove(holder) || s.Holders.Count > 0) return;
            GraphicsSettings.SetCustomShader(type, s.Was);
            GraphicsSettings.SetShaderMode(type, s.ModeWas);
        }

        public static bool Holds(object holder, BuiltinShaderType type) => Slots.TryGetValue(type, out var s) && s.Holders.Contains(holder);
    }
}
