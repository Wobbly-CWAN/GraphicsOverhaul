// Graphics Overhaul: the clouds console command (the toolkit's console, F6). Live only: nothing is saved, and a restart
// brings the weather's own sky back (owner, 2026-12-15: these values in the console only, not the settings menu).
using System;
using System.Linq;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaul
{
    internal sealed partial class CloudsFeature
    {
        private const string Usage =
            "clouds: show the sky. clouds mood <kind>: hold a kind of sky (no kind: list them). clouds next: the weather's next kind. " +
            "clouds <cover|size|height|storm|overcast|dark|wind> <value or auto>: pin one value. clouds auto: back to the weather. " +
            "Add 'now' to skip the blend (about a minute).";

        // Each pinnable value's range: cover, storm, overcast and dark are 0-1; size and height scale the clouds; wind in m/s.
        private static readonly Vector2[] PinRange =
        {
            new Vector2(0f, 1f), new Vector2(0.3f, 2f), new Vector2(0f, 3f), new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(0f, 60f),
        };

        private void Command(ConsoleCall call)
        {
            if (!Ready) { call.Error("The mod's clouds are off on this PC (shaders or compute shaders missing; see the log)."); return; }
            var a = call.Args;
            bool now = a.Count > 0 && a[a.Count - 1].Equals("now", StringComparison.OrdinalIgnoreCase);
            int n = now ? a.Count - 1 : a.Count;
            if (n == 0)
            {
                if (now) { _moods.Snap(); call.Reply("Jumped to the sky's target."); }
                Status(call);
                return;
            }
            string verb = a[0].ToLowerInvariant();
            switch (verb)
            {
                case "auto":
                    _moods.Release();
                    call.Reply("Back to the weather's own sky" + (now ? "." : ", blending in over about a minute."));
                    break;
                case "mood":
                case "kind":
                {
                    if (n == 1) { call.Reply("Kinds of sky. " + CloudSky.KindList()); call.Reply($"Now: {MoodKind}."); return; }
                    string q = string.Join(" ", a.Skip(1).Take(n - 1));
                    if (q.Equals("auto", StringComparison.OrdinalIgnoreCase))
                    {
                        _moods.Hold(null, out _);
                        call.Reply("The weather picks the kind of sky again.");
                        break;
                    }
                    var name = _moods.Hold(q, out var matches);
                    if (name == null)
                    {
                        call.Error(matches.Length == 0 ? $"No kind of sky called '{q}'. " + CloudSky.KindList() : $"'{q}' could be: {matches}.");
                        return;
                    }
                    call.Reply($"Holding '{name}' whatever the weather" + (now ? "." : ", blending in over about a minute.") + " clouds mood auto lets go.");
                    break;
                }
                case "next":
                    if (_moods.Held != null) { call.Reply($"Let go of '{_moods.Held}'."); _moods.Hold(null, out _); }
                    call.Reply($"Blending into the next kind of sky for this weather (about 3 minutes): {NextMood()}. clouds auto lets go.");
                    break;
                default:
                {
                    int i = Array.IndexOf(CloudSky.PinNames, verb);
                    if (i < 0) { call.Error(Usage); return; }
                    var r = PinRange[i];
                    if (n == 1)
                    {
                        call.Reply($"{verb}: {Value(Mood, i):0.##}" + (_moods.Pinned[i] is float p ? $" (pinned at {p:0.##})" : " (the mood's own)") + $"; {r.x:0.##} to {r.y:0.##}.");
                        return;
                    }
                    if (a[1].Equals("auto", StringComparison.OrdinalIgnoreCase)) { _moods.Pinned[i] = null; call.Reply($"{verb}: back to the mood's own."); break; }
                    if (!call.TryFloat(1, out float v)) { call.Error($"clouds {verb} <{r.x:0.##} to {r.y:0.##}, or auto>"); return; }
                    float c = Mathf.Clamp(v, r.x, r.y);
                    _moods.Pinned[i] = c;
                    call.Reply($"{verb} pinned at {c:0.##}" + (c != v ? $" (the range is {r.x:0.##} to {r.y:0.##})" : "") + (now ? "." : ", blending in over about a minute."));
                    break;
                }
            }
            if (now) _moods.Snap();
        }

        private void Status(ConsoleCall call)
        {
            var m = Mood;
            call.Reply($"Clouds {(_enabled.Value ? "on" : "off (Clouds.Enabled)")}, {_quality.Value} quality{(_active ? "" : ", not drawn here (no overhaul sky in this scene)")}. " +
                       $"Weather {Weather}, sky: {MoodKind}.");
            call.Reply("Now: " + string.Join(", ", CloudSky.PinNames.Select((p, i) => $"{p} {Value(m, i):0.##}")) + ".");
            var pins = CloudSky.PinNames.Select((p, i) => _moods.Pinned[i] is float v ? $"{p} {v:0.##}" : null).Where(x => x != null).ToList();
            var kinds = new[] { _moods.Held != null ? $"kind '{_moods.Held}'" : null, _moods.Stepped != null ? $"stepped to '{_moods.Stepped}'" : null }.Where(x => x != null);
            if (kinds.Any() || pins.Count > 0)
                call.Reply("From the console: " + string.Join(", ", kinds.Concat(pins)) + " (clouds auto lets go).");
            call.Reply(Usage);
        }

        private static float Value(CloudSky.Mood m, int i) =>
            i == 0 ? m.Density : i == 1 ? m.Size : i == 2 ? m.Height : i == 3 ? m.Storm : i == 4 ? m.Overcast : i == 5 ? m.Dark : m.Wind;
    }
}
