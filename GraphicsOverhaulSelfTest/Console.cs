// The console test: drives the mod's clouds command through the game's console parser (as the toolkit's F6 window does) and
// checks what each line does to the sky: hold a kind, pin values, refuse what it can't parse, and let go.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using IngameDebugConsole;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private IEnumerator ConsoleTest()
        {
            PresetChecks();
            ForceHdr();
            float startTime = ModdingToolkit.ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            Check("console: the mod is loaded with its clouds", _skyMode != null && clouds != null);
            if (_skyMode == null || clouds == null) yield break;
            _restore.Add(() => Run("clouds auto now"));
            yield return SetMode("Overhaul");
            yield return ClearWeather();
            if (ModdingToolkit.ModTime.HasCycle) yield return SetTimeAndWait(90f);
            var sea = SkySpots[1];
            yield return MoveTo(sea.Stand);
            yield return Pin(sea.Eye, sea.Look);
            Force(clouds, null);   // the weather's own moods, as a player has them
            yield return Frames(10);

            float F(string field) { var m = Prop(clouds, "Mood"); return (float)m.GetType().GetField(field).GetValue(m); }
            string Kind() => (string)Prop(clouds, "MoodKind");

            var lines = Run("clouds");
            Check("console: 'clouds' shows the weather, the sky and every value", lines.Any(l => l.Contains("Weather")) && lines.Any(l => l.StartsWith("Now: cover")), string.Join(" | ", lines));

            lines = Run("clouds mood towering now");
            yield return Frames(5);
            float h = F("Height");
            Check("console: 'clouds mood towering now' holds towering cumulus at once", Kind().StartsWith("towering cumulus (held)") && h >= 1.29f && h <= 1.61f, $"{Kind()}, height {h:0.00}; {string.Join(" | ", lines)}");
            yield return Hold("CONSOLE: clouds mood towering now");
            yield return Shot("console-towering");

            lines = Run("clouds cover 0.9 now");
            yield return Frames(5);
            Check("console: 'clouds cover 0.9 now' pins the cover", Mathf.Abs(F("Density") - 0.9f) < 0.01f && Kind().Contains("values pinned"), $"density {F("Density"):0.000}, {Kind()}");

            lines = Run("clouds cover 0.2");   // no 'now': the sky eases toward it
            yield return Frames(10);
            float d = F("Density");
            Check("console: without 'now' the sky eases toward a pinned value", d < 0.9f && d > 0.2f, $"density {d:0.000} a few frames after pinning 0.2");

            lines = Run("clouds mood hazy");
            Check("console: an ambiguous kind is refused with the candidates", Kind().StartsWith("towering cumulus") && lines.Any(l => l.Contains("hazy, partly cloudy") && l.Contains("hazy overcast")), string.Join(" | ", lines));
            lines = Run("clouds wind fast");
            Check("console: a value that isn't a number is refused", lines.Any(l => l.Contains("clouds wind <")), string.Join(" | ", lines));
            lines = Run("clouds wind 500 now");
            yield return Frames(5);
            Check("console: a value out of range is clamped", Mathf.Abs(F("Wind") - 60f) < 0.01f && lines.Any(l => l.Contains("the range is")), $"wind {F("Wind"):0.0}; {string.Join(" | ", lines)}");

            lines = Run("clouds mood clear now");
            Run("clouds cover auto now");
            yield return Frames(30);
            Check("console: 'clouds mood clear now' clears the sky", F("Density") < 0.001f && Kind().StartsWith("clear (held)"), $"density {F("Density"):0.000}, {Kind()}");
            yield return Hold("CONSOLE: clouds mood clear now");
            yield return Shot("console-clear");

            var moods = clouds.GetType().GetField("_moods", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(clouds);
            string Held() => (string)moods.GetType().GetProperty("Held").GetValue(moods);
            string Stepped() => (string)moods.GetType().GetProperty("Stepped").GetValue(moods);
            lines = Run("clouds next");
            Check("console: 'clouds next' while a kind is held lets go of it and steps", Held() == null && Stepped() != null && lines.Any(l => l.Contains("Let go of 'clear'")), $"held {Held() ?? "none"}, stepped {Stepped() ?? "none"}; {string.Join(" | ", lines)}");
            lines = Run("clouds");
            Check("console: the status shows the stepped kind and the pins", lines.Any(l => l.StartsWith("From the console") && l.Contains("stepped to") && l.Contains("wind 60")), string.Join(" | ", lines));

            Run("clouds auto now");
            yield return Frames(5);
            Check("console: 'clouds auto now' gives the sky back to the weather", !Kind().Contains("(held)") && !Kind().Contains("pinned") && F("Wind") < 59f, $"{Kind()}, wind {F("Wind"):0.0}");
            lines = Run("clouds");
            Check("console: after 'clouds auto' nothing from the console is left", Held() == null && Stepped() == null && !lines.Any(l => l.StartsWith("From the console")), $"held {Held() ?? "none"}, stepped {Stepped() ?? "none"}; {string.Join(" | ", lines)}");
            Unpin();
        }

        /// <summary>Runs a console line as the toolkit's window does and returns what it printed.</summary>
        private static List<string> Run(string line)
        {
            var got = new List<string>();
            Application.LogCallback grab = (text, trace, type) => got.Add(text);
            Info("> " + line);
            Application.logMessageReceived += grab;
            try { DebugLogConsole.ExecuteCommand(line); }
            catch (Exception e) { got.Add("threw " + e.GetType().Name + ": " + e.Message); }
            finally { Application.logMessageReceived -= grab; }
            foreach (var g in got) Info("  " + g);
            return got;
        }
    
        /// <summary>D66's presets: a preset sets each quality setting, a setting changed by hand makes it Custom, and the
        /// settings as found are put back.</summary>
        private void PresetChecks()
        {
            var preset = ModConfig("Quality", "Preset");
            var cq = ModConfig("Clouds", "Quality");
            Check("presets: the Quality.Preset and Clouds.Quality settings exist", preset != null && cq != null);
            if (preset == null || cq == null) return;
            string pWas = preset.GetSerializedValue(), qWas = cq.GetSerializedValue();
            Info($"presets: found preset {pWas}, cloud quality {qWas}");
            try
            {
                foreach (var (p, q) in new[] { ("Low", "Low"), ("Ultra", "High"), ("High", "High"), ("Medium", "Medium") })
                {
                    preset.SetSerializedValue(p);
                    Check($"presets: {p} sets the cloud quality to {q}", cq.GetSerializedValue() == q && preset.GetSerializedValue() == p,
                        $"preset {preset.GetSerializedValue()}, cloud quality {cq.GetSerializedValue()}");
                }
                cq.SetSerializedValue("High");
                Check("presets: changing the cloud quality by hand makes the preset Custom", preset.GetSerializedValue() == "Custom",
                    $"preset {preset.GetSerializedValue()}, cloud quality {cq.GetSerializedValue()}");
                preset.SetSerializedValue("Custom");
                Check("presets: choosing Custom leaves the settings alone", cq.GetSerializedValue() == "High", $"cloud quality {cq.GetSerializedValue()}");
                preset.SetSerializedValue("Low");
                Check("presets: a preset after Custom sets the settings again", cq.GetSerializedValue() == "Low", $"cloud quality {cq.GetSerializedValue()}");
            }
            finally
            {
                // The order matters: the quality first (it may turn the preset Custom), then the preset as found.
                cq.SetSerializedValue(qWas);
                preset.SetSerializedValue(pWas);
                Info($"presets: put back preset {preset.GetSerializedValue()}, cloud quality {cq.GetSerializedValue()}");
            }
        }
    }
}
