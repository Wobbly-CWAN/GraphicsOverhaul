// Graphics Overhaul self-test, mode ao-t: the AO's temporal accumulation (the owner: "the AO we have looks a bit dirty, it's
// not a smooth texture but it has splotches"). In the close village view at noon, the AO term without the accumulation (the
// noise still, two or three spatial passes) against with it (the noise turning every frame, 10% of each frame): the grain
// (each pixel against its 5x5 mean), the splotches (the 5x5 mean against the 21x21 mean), the frame-to-frame change, the mean
// (no bias); the frame time; pictures of both and of a slow pan (ghost trails).
using System;
using System.Collections;
using System.Linq;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private IEnumerator AoT()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            _ao1c = ModField("_ao");
            var lightOn = ModConfig("Lighting", "Enabled");
            _aoQ1c = ModConfig("Lighting", "AmbientOcclusion");
            bool loaded = _skyMode != null && clouds != null && _ao1c != null && lightOn != null && _aoQ1c != null && _ao1c.GetType().GetField("Temporal") != null;
            Check("ao-t: the mod is loaded with its ambient occlusion and the temporal knob", loaded);
            if (!loaded) yield break;
            var T = _ao1c.GetType().GetField("Temporal");
            float tWas = (float)T.GetValue(_ao1c);
            string modeWas = _skyMode.GetSerializedValue(), lightWas = lightOn.GetSerializedValue(), aoWas = _aoQ1c.GetSerializedValue();
            // The fresh snow's bumps, cover and buildup and the wet ground change the G-buffer the AO reads (owner: "ao test
            // may be picking the snow cover thing, disable that during tests"), so both are off here.
            var snowOn = ModConfig("Weather", "FreshSnow"); var wetOn = ModConfig("Weather", "Wetness");
            string snowWas = snowOn?.GetSerializedValue(), wetWas = wetOn?.GetSerializedValue();
            snowOn?.SetSerializedValue("false"); wetOn?.SetSerializedValue("false");
            Check("ao-t: the fresh snow and wet ground are off for the test", snowOn != null && wetOn != null);
            _restore.Add(() =>
            {
                T.SetValue(_ao1c, tWas);
                if (snowWas != null) snowOn.SetSerializedValue(snowWas);
                if (wetWas != null) wetOn.SetSerializedValue(wetWas);
                _skyMode.SetSerializedValue(modeWas); lightOn.SetSerializedValue(lightWas); _aoQ1c.SetSerializedValue(aoWas);
                Force(clouds, null);
            });
            yield return SetMode("Overhaul");
            lightOn.SetSerializedValue("true");
            _aoQ1c.SetSerializedValue("Medium");
            yield return ClearWeather();
            var close = Over("village-close", new Vector3(293, 31, 10), 9f, new Vector3(240, 26, -40));
            Force(clouds, CloudMoods.First(m => m.Name == "cloudy").Mood);
            yield return MoveTo(close.Stand);
            yield return Pin(close.Eye, close.Look);
            yield return SetTimeAndWait(90f);
            yield return Wait(3f);
            Camera Cam() => ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            Check("ao-t: GTAO runs in the village", AoRunning(Cam()));

            // The reference: the accumulation at its slowest (2% a frame) for 8 s, so the turning noise has averaged out. The
            // error of each setting against it is the noise; real AO (grass tufts, contact shadows) is in both and cancels.
            T.SetValue(_ao1c, 0.02f);
            yield return Wait(8f);
            AoStats refAo = null;
            yield return ReadAoTerm(Cam(), "aot-ref", r => refAo = r);
            if (refAo == null || refAo.V == null) { Check("ao-t: the settled reference reads back", false); yield break; }
            var res = new (float Grain, float Splotch, float Flicker, float Mean)[2];
            for (int k = 0; k < 2; k++)
            {
                bool on = k == 1;
                T.SetValue(_ao1c, on ? tWas < 0.999f ? tWas : 0.1f : 1f);
                yield return Wait(2f);
                AoStats a = null, b = null;
                yield return ReadAoTerm(Cam(), $"aot-{(on ? "on" : "off")}-a", r => a = r);
                yield return Frames(5);
                yield return ReadAoTerm(Cam(), $"aot-{(on ? "on" : "off")}-b", r => b = r);
                if (a == null || b == null || a.V == null || b.V == null || a.V.Length != refAo.V.Length) { Check($"ao-t: the AO term reads back ({(on ? "on" : "off")})", false); yield break; }
                var err = new float[a.V.Length];
                for (int i = 0; i < err.Length; i++) err[i] = Mathf.Clamp01(a.V[i]) - Mathf.Clamp01(refAo.V[i]);
                var (grain, splotch) = ErrNoise(err, a.W, a.H);
                float flick = 0f;
                for (int i = 0; i < a.V.Length; i++) flick += Mathf.Abs(Mathf.Clamp01(a.V[i]) - Mathf.Clamp01(b.V[i]));
                flick /= a.V.Length;
                res[k] = (grain, splotch, flick, a.Mean);
                Info($"ao-t {(on ? "with" : "without")} the accumulation, against the settled reference: grain {grain:0.0000}, splotches {splotch:0.0000}, frame-to-frame {flick:0.0000}, mean {a.Mean:0.000} (reference {refAo.Mean:0.000})");
                yield return Shot($"aot-village-{(on ? "on" : "off")}");
            }
            Check("ao-t: the accumulation cuts the grain by a third or more", res[1].Grain < 0.67f * res[0].Grain, $"{res[0].Grain:0.0000} to {res[1].Grain:0.0000}");
            Check("ao-t: the accumulation cuts the splotches by a quarter or more", res[1].Splotch < 0.75f * res[0].Splotch, $"{res[0].Splotch:0.0000} to {res[1].Splotch:0.0000}");
            Check("ao-t: with it, frames barely change while the camera stands still (mean change under 0.01)", res[1].Flicker < 0.01f, $"{res[1].Flicker:0.0000}");
            Check("ao-t: the mean AO stays (within 0.03)", Mathf.Abs(res[1].Mean - res[0].Mean) < 0.03f, $"{res[0].Mean:0.000} to {res[1].Mean:0.000}");

            float tOff = 0f, tOn = 0f;
            T.SetValue(_ao1c, 1f); yield return G13Frame("ao-t off", t => tOff = t);
            T.SetValue(_ao1c, tWas < 0.999f ? tWas : 0.1f); yield return G13Frame("ao-t on", t => tOn = t);
            Info($"ao-t frame time: {tOff:0.00} ms without, {tOn:0.00} ms with");

            // A slow pan, for ghost trails: 20 degrees over 3 s, a picture halfway.
            var eye = close.Eye; var dir = (close.Look - eye);
            for (int f = 0; f <= 90; f++)
            {
                var d = Quaternion.Euler(0, -10f + 20f * f / 90f, 0) * dir;
                _focusGo.transform.SetPositionAndRotation(eye, Quaternion.LookRotation(d, Vector3.up));
                if (f == 45) yield return Shot("aot-pan-on");
                else yield return null;
            }
            T.SetValue(_ao1c, 1f);
            for (int f = 0; f <= 90; f++)
            {
                var d = Quaternion.Euler(0, -10f + 20f * f / 90f, 0) * dir;
                _focusGo.transform.SetPositionAndRotation(eye, Quaternion.LookRotation(d, Vector3.up));
                if (f == 45) yield return Shot("aot-pan-off");
                else yield return null;
            }
            T.SetValue(_ao1c, tWas);
            Unpin();
        }

        /// <summary>An error image's grain (mean |e - its 5x5 mean|) and splotches (mean |its 5x5 mean|, the blotches a blur leaves).</summary>
        private static (float Grain, float Splotch) ErrNoise(float[] v, int w, int h)
        {
            var I = new double[(w + 1) * (h + 1)];
            for (int y = 0; y < h; y++)
            {
                double row = 0;
                for (int x = 0; x < w; x++) { row += v[y * w + x]; I[(y + 1) * (w + 1) + x + 1] = I[y * (w + 1) + x + 1] + row; }
            }
            double Box(int x, int y, int r)
            {
                int x0 = Math.Max(0, x - r), y0 = Math.Max(0, y - r), x1 = Math.Min(w, x + r + 1), y1 = Math.Min(h, y + r + 1);
                return (I[y1 * (w + 1) + x1] - I[y0 * (w + 1) + x1] - I[y1 * (w + 1) + x0] + I[y0 * (w + 1) + x0]) / ((x1 - x0) * (y1 - y0));
            }
            double g = 0, s = 0; int n = 0;
            for (int y = 10; y < h - 10; y += 2)
                for (int x = 10; x < w - 10; x += 2)
                {
                    double b5 = Box(x, y, 2);
                    g += Math.Abs(v[y * w + x] - b5);
                    s += Math.Abs(b5);
                    n++;
                }
            return ((float)(g / n), (float)(s / n));
        }
    }
}
