// Graphics Overhaul: the clouds console command (the toolkit's console, F6), mapped onto the weather state (weather-design.md
// 3.2b): a pin sets a value's goal, 'now' puts every value at its goal, 'mood' holds a mood row, 'next' holds the weather's
// next mood (moving the shared clock would break it). Live and local only: nothing is saved or shared, and a restart brings
// the weather's own back (owner, 2026-12-15: these values in the console only, not the settings menu).
using System;
using System.Linq;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaul
{
    internal sealed partial class CloudsFeature
    {
        private const string Usage =
            "clouds: show the weather's values. clouds mood <mood>: hold a mood whatever the weather (no mood: list them). clouds next: hold the weather's next mood. " +
            "clouds <cover|size|height|overcast|dark|storm|wind|direction|gust|swirl|rain|fog|haze|lightning> <value or auto>: pin a value's goal. clouds auto: back to the weather. " +
            "Add 'now' to put every value at its goal at once (else each moves there with its own inertia). Pins and holds are this PC's only.";

        private void Command(ConsoleCall call)
        {
            var a = call.Args;
            bool now = a.Count > 0 && a[a.Count - 1].Equals("now", StringComparison.OrdinalIgnoreCase);
            int n = now ? a.Count - 1 : a.Count;
            if (n == 0)
            {
                if (now) { _moods.Snap(); call.Reply("Every value is at its goal."); }
                Status(call);
                return;
            }
            string verb = a[0].ToLowerInvariant();
            switch (verb)
            {
                case "auto":
                    _moods.Release();
                    call.Reply("Back to the weather's own" + (now ? "." : ", each value moving there with its own inertia (a minute or two)."));
                    break;
                case "mood":
                case "kind":
                {
                    if (n == 1) { call.Reply("Moods. " + WeatherTable.List()); call.Reply($"Now: {MoodKind}."); return; }
                    string q = string.Join(" ", a.Skip(1).Take(n - 1));
                    if (q.Equals("auto", StringComparison.OrdinalIgnoreCase))
                    {
                        _moods.Hold(null, out _);
                        call.Reply("The weather picks the mood again.");
                        break;
                    }
                    var name = _moods.Hold(q, out var matches);
                    if (name == null)
                    {
                        call.Error(matches.Length == 0 ? $"No mood called '{q}'. " + WeatherTable.List() : $"'{q}' could be: {matches}.");
                        return;
                    }
                    call.Reply($"Holding '{name}' whatever the weather" + (now ? "." : ", each value moving there with its own inertia.") + " clouds mood auto lets go.");
                    break;
                }
                case "next":
                    if (_moods.Held != null) { call.Reply($"Let go of '{_moods.Held}'."); _moods.Hold(null, out _); }
                    call.Reply($"Holding the weather's next mood from now on: {NextMood()}. clouds auto lets go.");
                    break;
                default:
                {
                    int i = Array.IndexOf(WeatherSim.Names, verb);
                    if (i < 0) { call.Error(Usage); return; }
                    float lo = WeatherState.BarMin[i], hi = WeatherState.BarMax[i];
                    if (n == 1)
                    {
                        call.Reply($"{verb}: {_moods.ShownValue(i):0.##}" + (_moods.PinOf(i) is float p ? $" (pinned at {p:0.##})" : " (the weather's own)") + $"; {lo:0.##} to {hi:0.##}.");
                        return;
                    }
                    if (a[1].Equals("auto", StringComparison.OrdinalIgnoreCase)) { _moods.PinShown(i, null); call.Reply($"{verb}: back to the weather's own."); break; }
                    if (!call.TryFloat(1, out float v)) { call.Error($"clouds {verb} <{lo:0.##} to {hi:0.##}, or auto>"); return; }
                    float c = Mathf.Clamp(v, lo, hi);
                    _moods.PinShown(i, c);
                    call.Reply($"{verb} pinned at {c:0.##}" + (c != v ? $" (the range is {lo:0.##} to {hi:0.##})" : "") + (now ? "." : ", moving there with its own inertia."));
                    break;
                }
            }
            if (now) _moods.Snap();
        }

        private void Status(ConsoleCall call)
        {
            call.Reply($"Clouds {(!Ready ? "off on this PC (shaders or compute shaders missing; see the log)" : _enabled.Value ? "on" : "off (Clouds.Enabled)")}, {_quality.Value} quality{(_active ? "" : ", not drawn here (no overhaul sky in this scene)")}. " +
                       $"Weather {Weather}, mood: {MoodKind}.");
            call.Reply("Now: " + string.Join(", ", WeatherSim.Names.Select((p, i) => $"{p} {_moods.ShownValue(i):0.##}")) + ".");
            var pins = WeatherSim.Names.Select((p, i) => _moods.PinOf(i) is float v ? $"{p} {v:0.##}" : null).Where(x => x != null).ToList();
            var kinds = new[] { _moods.Held != null ? $"mood '{_moods.Held}'" : null, _moods.Stepped != null ? $"stepped to '{_moods.Stepped}'" : null }.Where(x => x != null);
            if (kinds.Any() || pins.Count > 0)
                call.Reply("From the console: " + string.Join(", ", kinds.Concat(pins)) + " (clouds auto lets go).");
            call.Reply(Usage);
        }
    }
}
