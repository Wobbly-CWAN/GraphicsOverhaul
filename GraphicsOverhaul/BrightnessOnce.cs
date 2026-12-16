// The game's Brightness and Contrast once (D73; owner: "apply it once"). The game applies them twice: the gameplay camera's
// SimpleLUT image effect, and a copy of that component the game puts on the UI camera (GameplayCameraSimpleLUT.cs:43-55 and
// ApplySimpleLUTToUI, called again by the options page's sliders), which clears depth only and so reprocesses the whole frame:
// a slider at 0.227 made every picture 1.227 squared = 1.5x brighter (sky v2 run, 2026-12-14). This keeps the UI camera's copy
// switched off, so the slider means what it says, and saves that copy's full-screen pass. The gameplay camera's own SimpleLUT
// is left alone. Put back (switched on) on Dispose.
using System;
using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;

namespace GraphicsOverhaul
{
    internal sealed class BrightnessOnce : IDisposable
    {
        private readonly ManualLogSource _log;
        private readonly List<GameplayCameraSimpleLUT> _luts = new List<GameplayCameraSimpleLUT>();
        private readonly HashSet<Behaviour> _off = new HashSet<Behaviour>();
        private float _listed = -100f;
        private bool _broken, _logged;

        /// <summary>The self-test's: how many UI-camera copies are held off.</summary>
        public int HeldOff => _off.Count;

        public BrightnessOnce(ManualLogSource log) { _log = log; }

        public void Update()
        {
            if (_broken) return;
            try
            {
                // The gameplay cameras (the menu's too, which the toolkit's cameras don't reach), listed again each second.
                if (Time.unscaledTime - _listed > 1f)
                {
                    _listed = Time.unscaledTime;
                    _luts.Clear();
                    _luts.AddRange(UnityEngine.Object.FindObjectsOfType<GameplayCameraSimpleLUT>());
                }
                // Every frame: the game switches the copy back on whenever it re-applies its settings or a slider moves.
                foreach (var l in _luts)
                {
                    if (!l) continue;
                    var gc = l.GetComponent<GameplayCamera>();
                    var ui = gc ? gc.GetUICamera() : null;
                    var copy = ui ? ui.GetComponent("SimpleLUT") as Behaviour : null;
                    if (!copy || !copy.enabled) continue;
                    copy.enabled = false;
                    if (_off.Add(copy) && !_logged) { _logged = true; _log.LogInfo("Brightness once: the UI camera's copy of the game's brightness and contrast is off (D73)"); }
                }
            }
            catch (Exception e)
            {
                _broken = true;
                _log.LogWarning($"Brightness once: turned off after an error ({e.Message}); the game applies brightness twice again");
                Dispose();
            }
        }

        public void Dispose()
        {
            foreach (var c in _off) if (c) c.enabled = true;
            _off.Clear();
        }
    }
}
