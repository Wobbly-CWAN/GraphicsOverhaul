// Graphics Overhaul self-test, mode lamp-leak: light escaping houses from the shadowed indoor lights (the owner: "we're still
// having some issues with light bleed from interior lights ... tiny gaps at the edges through which light escapes"). At night
// with the physical model and lamp shadows at Ultra, in three views by the houses, each variant against every point light
// off (the no-leak picture): Unity's default bias (0.05, normal 0.4) and front faces only; the tight bias alone; both sides
// alone; both; both with big non-casting meshes forced to cast. Counts the pixels each lights up (over 0.05 brighter than
// with the lights off): the leak is what the default lights and the fixes don't. Also counts the meshes in the lights' reach
// by what they cast.
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private IEnumerator LampLeak()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var clouds = ModField("_clouds");
            _light1d = ModField("_lighting");
            var lamp = ModField("_lampShadows");
            var lightOn = ModConfig("Lighting", "Enabled");
            var q = ModConfig("Lighting", "LampShadows");
            bool loaded = clouds != null && _light1d != null && lamp != null && lightOn != null && q != null && lamp.GetType().GetField("TwoSided") != null;
            Check("lamp-leak: the mod is loaded with its lighting and the lamp shadows' leak fixes", loaded);
            if (!loaded) yield break;
            var L = lamp.GetType();
            object Get(string f) => L.GetField(f).GetValue(lamp);
            void Set(string f, object v) => L.GetField(f).SetValue(lamp, v);
            var was = new[] { "ShadowBias", "NormalBias", "TwoSided", "ForceCasters", "Guard" }.ToDictionary(f => f, Get);
            string lightWas = lightOn.GetSerializedValue(), qWas = q.GetSerializedValue();
            var lightsOff = new List<Light>();
            float ts0 = Time.timeScale;
            _restore.Add(() =>
            {
                foreach (var l in lightsOff) if (l) l.enabled = true;
                Time.timeScale = ts0;
                foreach (var kv in was) Set(kv.Key, kv.Value);
                LightSet("Physical", false); LightSet("Linear", false); LightSet("PointLampsPhysical", false);
                q.SetSerializedValue(qWas); lightOn.SetSerializedValue(lightWas);
                Force(clouds, null);
            });
            yield return ClearWeather();
            lightOn.SetSerializedValue("true");
            Force(clouds, G1Clear);
            LightSet("Linear", true); LightSet("Physical", true);
            q.SetSerializedValue("Ultra");
            var views = new[]
            {
                IslandSpots[0], IslandSpots[1],
                Over("village-close", new Vector3(293, 31, 10), 9f, new Vector3(240, 26, -40)),
            };
            // The shadows' variants with the guard off (as before it), then the guard: with no shadows at all (every point light
            // physical, the height map keeping indoor light indoors), against every point light physical with no guard (the leak).
            var variants = new (string Name, float Bias, float Normal, bool Two, bool Force, bool Guard, string Q, bool AllPhys)[]
            {
                ("default", 0.05f, 0.4f, false, false, false, "Ultra", false),
                ("bias", 0.01f, 0.1f, false, false, false, "Ultra", false),
                ("two-sided", 0.05f, 0.4f, true, false, false, "Ultra", false),
                ("both", 0.01f, 0.1f, true, false, false, "Ultra", false),
                ("both+force", 0.01f, 0.1f, true, true, false, "Ultra", false),
                ("both+guard", 0.01f, 0.1f, true, false, true, "Ultra", false),
                ("guard-only", 0.01f, 0.1f, true, false, true, "Off", false),
                ("all-physical-unguarded", 0.01f, 0.1f, true, false, false, "Off", true),
            };
            int better = 0, views2 = 0, guardBetter = 0, guardViews = 0;
            for (int v = 0; v < views.Length; v++)
            {
                var view = views[v];
                Time.timeScale = ts0;
                Unpin();
                yield return MoveTo(view.Stand);
                yield return Pin(view.Eye, view.Look);
                yield return SetTimeAndWait(210f);
                yield return Wait(3f);
                Time.timeScale = 0f;   // the cars stand still
                // The no-leak picture: every point light off.
                lightsOff.Clear();
                foreach (var l in Object.FindObjectsOfType<Light>()) if (l.type == LightType.Point && l.enabled) { l.enabled = false; lightsOff.Add(l); }
                yield return Wait(0.6f);
                yield return G13Grab();
                var none = G13Lum(_g13Grab);
                yield return Shot($"leak{v + 1}-{view.Name}-no-point-lights");
                foreach (var l in lightsOff) if (l) l.enabled = true;
                lightsOff.Clear();
                var lit = new Dictionary<string, int>();
                foreach (var va in variants)
                {
                    Set("ShadowBias", va.Bias); Set("NormalBias", va.Normal); Set("TwoSided", va.Two); Set("ForceCasters", va.Force); Set("Guard", va.Guard);
                    q.SetSerializedValue(va.Q); LightSet("PointLampsPhysical", va.AllPhys);
                    yield return Wait(1.5f);   // the fade (0.4 s) and the lists
                    yield return G13Grab();
                    var lum = G13Lum(_g13Grab);
                    int n = 0;
                    if (lum != null && none != null && lum.Length == none.Length)
                        for (int i = 0; i < lum.Length; i++) if (lum[i] - none[i] > 0.05f) n++;
                    lit[va.Name] = n;
                    var modes = (int[])L.GetProperty("LastCasterModes").GetValue(lamp);
                    Info($"lamp-leak {view.Name} {va.Name}: {n} pixels lit by the point lights; {L.GetProperty("LastCount").GetValue(lamp)} lights shadowed; meshes in reach: {modes[0]} cast nothing, {modes[1]} front faces, {modes[2]} both sides, {modes[3]} shadows only; {L.GetProperty("LastTwoSided").GetValue(lamp)} switched to both sides");
                    yield return Shot($"leak{v + 1}-{view.Name}-{va.Name}");
                }
                // Judge only views with a leak to measure (500 pixels of the 921,600): the street and the close village light
                // 8 to 160, which is cars and lamps fading, not a leak.
                const int Floor = 500;
                bool judge = lit["default"] >= Floor, judgeGuard = lit["all-physical-unguarded"] >= Floor;
                if (judge) { views2++; if (lit["both"] <= lit["default"] + Mathf.Max(30, lit["default"] / 20)) better++; }
                if (judgeGuard) { guardViews++; if (lit["guard-only"] < lit["all-physical-unguarded"]) guardBetter++; }
                if (!judge && !judgeGuard) Info($"lamp-leak {view.Name}: no leak to judge (under {Floor} pixels in every variant that could leak)");
                Info($"lamp-leak {view.Name}: the fixes light {lit["default"] - lit["both"]} fewer pixels than the defaults ({lit["default"]} to {lit["both"]}); forcing the non-casters: {lit["both+force"]}; with the guard {lit["both+guard"]}; the guard alone {lit["guard-only"]} against {lit["all-physical-unguarded"]} unguarded");
            }
            // No view with a leak can't judge the fixes either way: a skip, not a pass or a fail (it needs a view of a leaking
            // building, such as the one in the owner's shot).
            if (views2 == 0) Skip("lamp-leak: in every view with a leak, the fixes light no more pixels than Unity's defaults", $"no view leaks {Floor} pixels or more");
            else Check("lamp-leak: in every view with a leak, the fixes light no more pixels than Unity's defaults (5% or 30 pixels' slack)", better == views2, $"{better}/{views2} views judged");
            Check("lamp-leak: in every view with a leak, the guard alone lights fewer pixels than every point light physical with no guard", guardViews > 0 && guardBetter == guardViews, $"{guardBetter}/{guardViews} views judged");
            Time.timeScale = ts0;
            foreach (var kv in was) Set(kv.Key, kv.Value);
            Unpin();
        }
    }
}
