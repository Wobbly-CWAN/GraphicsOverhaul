// Graphics Overhaul self-test, mode wx-snow: fresh snow and tracks (Snow.cs, Snow.shader; the owner: "a 'fresh snow' shader
// ... affected by vehicles to leave streaks and by steps. Fresh snow should affect bump map too, not only the color"). At the
// village, clear weather at noon:
//   - the row orientation from the wetness's debug mask (the same reconstruction), given to the snow;
//   - where it runs: 1.2's snowy island without snowfall, not 1.1's grass;
//   - forced cover against the setting off: 1.1's grass whitens; 1.2 changes; 1.2 without cover: the textured snow's bumps;
//   - a track drawn by the test (a line in front of the camera, looking down): the track map has it, the frame changes;
//   - the players' feet stamp by themselves; the wheels it watches (logged);
//   - 1.2: in the storm the snowfall fills the track back in;
//   - the museum: forced cover changes nothing indoors.
// Sheets: cover on and off, the track, after the refill, the museum.
using System;
using System.Collections;
using System.Linq;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private IEnumerator WxSnow()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var clouds = ModField("_clouds");
            _precip = ModField("_precip");
            var snow = ModField("_snow");
            var wet = ModField("_wet");
            var on = ModConfig("Weather", "FreshSnow");
            bool loaded = clouds != null && _precip != null && snow != null && wet != null && on != null && UnitySingleton<WeatherSystem>.InstanceExists;
            Check("wx-snow: the mod is loaded with its fresh snow, wetness, precipitation and a weather system", loaded);
            if (!loaded) yield break;
            var S = snow.GetType();
            var ws = UnitySingleton<WeatherSystem>.Instance;
            var all = ws.GetAllWeatherData() ?? new WeatherData[0];
            int was = Array.IndexOf(all, ws.GetCurrentWeatherData());
            string onWas = on.GetSerializedValue();
            _restore.Add(() =>
            {
                S.GetField("ForceCover").SetValue(snow, -1f);
                on.SetSerializedValue(onWas);
                Force(clouds, null);
                if (was >= 0 && UnitySingleton<WeatherSystem>.InstanceExists) UnitySingleton<WeatherSystem>.Instance.ServerSetWeatherByIndex(was, true);
            });
            int clear = Array.FindIndex(all, w => w?.data != null && w.data.fogEndDistance > 1000f && w.data.rainState == WeatherIntensity.None);
            int storm = Array.FindIndex(all, w => w?.data != null && w.data.bIsStorm);
            if (clear < 0 || storm < 0) { Check("wx-snow: clear and storm weathers exist", false); yield break; }
            bool winter = ws.GetDefaultRainingType() == WeatherRainingType.Snow;
            Camera Cam() => ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            void Snap() => clouds.GetType().GetMethod("Snap")?.Invoke(clouds, null);
            bool Running() => (bool)S.GetMethod("RunningOn").Invoke(snow, new object[] { Cam() });
            void Cover(float f) => S.GetField("ForceCover").SetValue(snow, f);
            void SetOn(bool b) => on.SetSerializedValue(b ? "true" : "false");
            SetOn(true);   // off by default since 03a88ce (restored after)

            var view = IslandSpots[0];
            yield return MoveTo(view.Stand);
            yield return Pin(view.Eye, view.Look);
            yield return SetTimeAndWait(90f);
            ws.ServerSetWeatherByIndex(clear, true);
            Force(clouds, null); Snap();
            yield return Wait(4f);

            // (0) Rows: the wetness's debug mask, the same reconstruction.
            float row = -1f;
            yield return FindRow0(wet, Cam, r => row = r);
            S.GetField("Row0Up").SetValue(snow, row);

            // (1) Where it runs.
            yield return Wait(1f);
            bool runs = Running();
            Info($"wx-snow village, clear: running {runs}, cover {(float)S.GetMethod("CoverOf").Invoke(snow, new object[] { Cam() }):0.###}");
            if (winter) Check("wx-snow: 1.2's snowy island: the pass runs without snowfall", runs);
            else Check("wx-snow: 1.1's village (grass): the pass is off", !runs);

            // (2) Forced cover against the setting off.
            Cover(1f);
            yield return Wait(1.5f);   // the height map, kept for the cover
            (float A, float B, float Changed) pc = default;
            yield return FramePair(() => SetOn(false), () => SetOn(true), r => pc = r);
            Info($"wx-snow cover: lower third {pc.A:0.###} off, {pc.B:0.###} on; {pc.Changed:P1} of the pixels change");
            if (winter) Check("wx-snow: 1.2, forced cover changes the frame (over 1% of the pixels)", pc.Changed > 0.01f, $"{pc.Changed:P1}");
            else Check("wx-snow: 1.1, forced cover whitens the open ground (the lower third's mean up 10% or more)", pc.B > 1.1f * pc.A, $"{pc.A:0.###} to {pc.B:0.###}");
            SetOn(false); yield return Wait(0.3f); yield return Shot("wxs-cover-off");
            SetOn(true); yield return Wait(0.3f); yield return Shot("wxs-cover-on");

            // (2b) The buildup: snow as geometry on nearby meshes (roofs, fences, sidewalks), against no buildup, in the
            // village and on the street; and its frame time per rain-and-snow level (Low draws none).
            var quality = ModConfig("Weather", "Precipitation");
            string qWas = quality?.GetSerializedValue();
            float depthWas = (float)S.GetField("ShellDepth").GetValue(snow);
            _restore.Add(() => { S.GetField("ShellDepth").SetValue(snow, depthWas); if (quality != null) quality.SetSerializedValue(qWas); });
            void Depth(float d) => S.GetField("ShellDepth").SetValue(snow, d);
            if (quality != null) quality.SetSerializedValue("Medium");
            yield return Wait(4f);   // the renderer list (every 3 s)
            Info($"wx-snow buildup: {S.GetProperty("ShellCandidates").GetValue(snow)} renderers listed in {(float)S.GetProperty("ShellListMs").GetValue(snow):0.0} ms, {S.GetProperty("ShellsDrawn").GetValue(snow)} drawn");
            Check("wx-snow: the buildup draws nearby renderers", (int)S.GetProperty("ShellsDrawn").GetValue(snow) > 0, $"{S.GetProperty("ShellsDrawn").GetValue(snow)}");
            yield return Wait(3.5f);   // a later listing: only new renderers are judged
            float listMs = (float)S.GetProperty("ShellListMs").GetValue(snow);
            Info($"wx-snow buildup: a later listing took {listMs:0.00} ms");
            Check("wx-snow: a later renderer listing takes under 2 ms (no hitch every 3 s)", listMs < 2f, $"{listMs:0.00} ms");
            yield return FramePair(() => Depth(0f), () => Depth(depthWas), r => pc = r);
            Info($"wx-snow buildup, village: {pc.Changed:P2} of the pixels change");
            Check("wx-snow: the buildup changes the village (over 0.3% of the pixels)", pc.Changed > 0.003f, $"{pc.Changed:P2}");
            Depth(0f); yield return Wait(0.3f); yield return Shot("wxs-buildup-off");
            Depth(depthWas); yield return Wait(0.3f); yield return Shot("wxs-buildup-on");
            Depth(depthWas * 2f); yield return Wait(0.3f); yield return Shot("wxs-buildup-deep");
            Depth(depthWas);
            if (quality != null)
                foreach (var q in new[] { "Low", "Medium", "High", "Ultra" })
                {
                    quality.SetSerializedValue(q);
                    yield return Wait(1f);
                    float tOff = 0f, tOn = 0f;
                    Depth(0f); yield return G13Frame($"wx-snow buildup {q} off", t => tOff = t);
                    Depth(depthWas); yield return G13Frame($"wx-snow buildup {q} on", t => tOn = t);
                    Info($"wx-snow buildup frame time, {q}: {tOff:0.00} ms without, {tOn:0.00} ms with, {S.GetProperty("ShellsDrawn").GetValue(snow)} drawn");
                }
            if (quality != null) quality.SetSerializedValue("Medium");
            var street = IslandSpots[1];
            Unpin();
            yield return MoveTo(street.Stand);
            yield return Pin(street.Eye, street.Look);
            yield return Wait(4f);
            yield return FramePair(() => Depth(0f), () => Depth(depthWas), r => pc = r);
            Info($"wx-snow buildup, street: {pc.Changed:P2} of the pixels change, {S.GetProperty("ShellsDrawn").GetValue(snow)} drawn");
            Depth(0f); yield return Wait(0.3f); yield return Shot("wxs-buildup-street-off");
            Depth(depthWas); yield return Wait(0.3f); yield return Shot("wxs-buildup-street-on");
            yield return SetTimeAndWait(210f);
            yield return Wait(1f);
            yield return Shot("wxs-buildup-street-night");
            // (2c) The snow's look: its undulation, blue hollows and glints, against none of them; on the street at a low morning
            // sun (glints show best with the light low), looking down at the snow. Since W3 (the owner, 2026-12-16: smooth, not
            // bumpy and noisy; sparkles only at certain angles and used sparingly) it changes little: some glints, few pixels.
            yield return SetTimeAndWait(20f);
            var fxNames = new[] { "DetailStrength", "GlintShare", "HollowBlue" };
            var fxWas = fxNames.Select(f => (float)S.GetField(f).GetValue(snow)).ToArray();
            _restore.Add(() => { for (int i = 0; i < fxNames.Length; i++) S.GetField(fxNames[i]).SetValue(snow, fxWas[i]); });
            void Fx(bool b) { for (int i = 0; i < fxNames.Length; i++) S.GetField(fxNames[i]).SetValue(snow, b ? fxWas[i] : 0f); }
            var down = street.Eye + (street.Look - street.Eye).normalized * 3f + Vector3.down * 4f;
            yield return Pin(street.Eye, down);
            yield return Wait(1f);
            yield return FramePair(() => Fx(false), () => Fx(true), r => pc = r);
            Info($"wx-snow look (undulation, hollows, glints): {pc.Changed:P2} of the pixels change");
            Check("wx-snow: the snow's look is smooth and its glints sparse (some of the close view changes, under 1%)", pc.Changed > 0.0001f && pc.Changed < 0.01f, $"{pc.Changed:P2}");
            Fx(false); yield return Wait(0.3f); yield return Shot("wxs-look-plain");
            Fx(true); yield return Wait(0.3f); yield return Shot("wxs-look-detail");
            yield return Pin(street.Eye, street.Look);
            yield return Wait(0.5f);
            yield return Shot("wxs-look-street-morning");
            yield return SetTimeAndWait(90f);
            Unpin();
            yield return MoveTo(view.Stand);
            yield return Pin(view.Eye, view.Look);
            yield return Wait(2f);

            // (3) 1.2 without fresh cover: the snow in the textures gets its bumps.
            if (winter)
            {
                Cover(0f);
                yield return Wait(0.5f);
                yield return FramePair(() => SetOn(false), () => SetOn(true), r => pc = r);
                Info($"wx-snow textured snow only: {pc.Changed:P2} of the pixels change");
                Check("wx-snow: 1.2, the snow already there gets its bumps (over 0.3% of the pixels change)", pc.Changed > 0.003f, $"{pc.Changed:P2}");
                yield return Shot("wxs-textured-bumps");
            }

            // (4) A track drawn by the test, looking down in front of the camera; fresh cover on.
            Cover(1f);
            Unpin();
            var g0 = Ground(view.Stand + new Vector3(0f, 2f, 0f)) ?? view.Stand;
            var eye = g0 + new Vector3(0f, 4.5f, -4.5f);
            var mid = Ground(g0 + new Vector3(0f, 2f, 2.5f)) ?? (g0 + new Vector3(0f, 0f, 2.5f));
            yield return Pin(eye, mid);
            yield return Wait(1.5f);
            var a = Ground(mid + new Vector3(-3f, 2f, 0f)) ?? (mid + new Vector3(-3f, 0f, 0f));
            var b = Ground(mid + new Vector3(3f, 2f, 0f)) ?? (mid + new Vector3(3f, 0f, 0f));
            yield return Shot("wxs-track-before");
            float ts = Time.timeScale;
            Time.timeScale = 0f;
            yield return null; yield return null;
            yield return G13Grab();
            var before = G13Lum(_g13Grab);
            S.GetMethod("AddStamp").Invoke(snow, new object[] { a, b, 0.3f, 1f });
            yield return null; yield return null; yield return null;
            yield return G13Grab();
            var after = G13Lum(_g13Grab);
            Time.timeScale = ts;
            float changed = Changed(before, after);
            float depth = TrackAt(S, snow, Cam(), mid);
            Info($"wx-snow track: depth at its middle {depth:0.###}; {changed:P2} of the pixels change");
            Check("wx-snow: the track map has the drawn track (depth over 0.7 at its middle)", depth > 0.7f, $"{depth:0.###}");
            Check("wx-snow: the track shows (over 0.2% of the pixels change)", changed > 0.002f, $"{changed:P2}");
            yield return Shot("wxs-track");

            // (5) The players' feet stamp by themselves.
            int feet = (int)S.GetProperty("FeetKnown").GetValue(snow), wheels = (int)S.GetProperty("WheelsKnown").GetValue(snow), most = 0;
            for (int i = 0; i < 90; i++) { yield return null; most = Mathf.Max(most, (int)S.GetProperty("StampsNow").GetValue(snow)); }
            Info($"wx-snow sources: {feet} feet, {wheels} wheels; at most {most} stamps a frame");
            Check("wx-snow: the players' feet stamp (some frame has a stamp)", feet > 0 && most > 0, $"{feet} feet, {most} stamps");

            // (6) 1.2: the snowfall fills it back in.
            if (winter)
            {
                ws.ServerSetWeatherByIndex(storm, true);
                Force(clouds, null); Snap();
                yield return Until(() => PrecipState(Cam()).Amount > 0.5f, 60f);
                float d0 = TrackAt(S, snow, Cam(), mid);
                yield return Wait(15f);
                float d1 = TrackAt(S, snow, Cam(), mid);
                Info($"wx-snow refill: depth {d0:0.###} then {d1:0.###} 15 s later");
                Check("wx-snow: falling snow fills the track (its depth falls)", d1 < d0 - 0.02f, $"{d0:0.###} to {d1:0.###}");
                yield return Shot("wxs-track-refilling");
                ws.ServerSetWeatherByIndex(clear, true);
                Force(clouds, null); Snap();
                yield return Wait(3f);
            }

            // (7) The museum: nothing indoors.
            var inside = InteriorSpots.FirstOrDefault();
            if (inside != null)
            {
                Unpin();
                yield return GoInside(inside);   // on its real floor (the stand is under it)
                Cover(1f);
                yield return Wait(3f);
                yield return FramePair(() => SetOn(false), () => SetOn(true), r => pc = r);
                Info($"wx-snow indoors ({inside.Name}): running {Running()}, {pc.Changed:P3} of the pixels change");
                Check($"wx-snow: indoors ({inside.Name}) no snow (under 0.2% of the pixels change)", pc.Changed < 0.002f, $"{pc.Changed:P3}");
                yield return Shot("wxs-indoors");
            }
            Unpin();
        }

        private static Vector3? Ground(Vector3 above) =>
            Physics.Raycast(above + Vector3.up * 3f, Vector3.down, out var h, 40f, ~0, QueryTriggerInteraction.Ignore) ? h.point : (Vector3?)null;

        private static float Changed(float[] a, float[] b)
        {
            if (a == null || b == null || a.Length != b.Length || a.Length == 0) return -1f;
            int n = 0;
            for (int i = 0; i < a.Length; i++) if (Mathf.Abs(a[i] - b[i]) > 0.01f) n++;
            return (float)n / a.Length;
        }

        /// <summary>Frames after each of two actions (time stopped): the lower third's mean each, and the share changing by 0.01.</summary>
        private IEnumerator FramePair(Action first, Action second, Action<(float A, float B, float Changed)> done)
        {
            float ts = Time.timeScale;
            Time.timeScale = 0f;
            first();
            yield return null; yield return null;
            yield return G13Grab();
            var a = G13Lum(_g13Grab);
            int w = _g13Grab ? _g13Grab.width : 0, h = _g13Grab ? _g13Grab.height : 0;
            second();
            yield return null; yield return null;
            yield return G13Grab();
            var b = G13Lum(_g13Grab);
            Time.timeScale = ts;
            if (a == null || b == null || a.Length != b.Length || w == 0) { done((0f, 0f, -1f)); yield break; }
            double sa = 0, sb = 0; int n = 0;
            for (int i = 0; i < a.Length; i++) if (i / w < h / 3) { sa += a[i]; sb += b[i]; n++; }
            done(((float)(sa / Math.Max(1, n)), (float)(sb / Math.Max(1, n)), Changed(a, b)));
        }

        /// <summary>The track map's depth at a world point (both row orientations of the readback; the larger).</summary>
        private static float TrackAt(Type S, object snow, Camera cam, Vector3 p)
        {
            var rt = (RenderTexture)S.GetMethod("TracksOf").Invoke(snow, new object[] { cam });
            if (!rt) return -1f;
            float snapM = (float)S.GetField("TrackSnap").GetValue(snow), texel = (float)S.GetField("TrackTexel").GetValue(snow);
            int res = rt.width;
            float size = res * texel;
            var c = cam.transform.position;
            float cx = Mathf.Round(c.x / snapM) * snapM, cz = Mathf.Round(c.z / snapM) * snapM;
            int ix = Mathf.FloorToInt((p.x - (cx - size / 2)) / texel), iz = Mathf.FloorToInt((p.z - (cz - size / 2)) / texel);
            if (ix < 0 || iz < 0 || ix >= res || iz >= res) return -1f;
            var was = RenderTexture.active;
            RenderTexture.active = rt;
            var tex = new Texture2D(res, res, TextureFormat.RGBAFloat, false, true);
            tex.ReadPixels(new Rect(0, 0, res, res), 0, 0);
            tex.Apply();
            RenderTexture.active = was;
            float d = Mathf.Max(tex.GetPixel(ix, iz).r, tex.GetPixel(ix, res - 1 - iz).r);
            UnityEngine.Object.Destroy(tex);
            return d;
        }
    }
}
