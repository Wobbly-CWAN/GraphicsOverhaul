// Graphics Overhaul self-test, mode gpu-profile: the GPU time of every pass (GpuProfile.cs) in two scenes, on one camera and
// then two: a clear noon over the village, and a storm at night on a street (rain, wet ground, lamps). Checks the profiler
// itself (it runs, it finds the mod's passes, its stamps cost little, the GPU's total stays within the frame) and logs the
// headroom: the owner, "shaders run in parallel. Costs don't accumulate", so a budget is the GPU's total against the frame.

using System;
using System.Collections;
using System.Linq;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private IEnumerator SetWeatherWhere(string label, Func<WeatherData, bool> pick)
        {
            if (!UnitySingleton<WeatherSystem>.InstanceExists) { Info("weather: none here"); yield break; }
            var ws = UnitySingleton<WeatherSystem>.Instance;
            var all = ws.GetAllWeatherData() ?? new WeatherData[0];
            int was = Array.IndexOf(all, ws.GetCurrentWeatherData());
            int i = Array.FindIndex(all, w => w?.data != null && pick(w));
            if (i < 0) { Info($"weather: no {label} weather in the list"); yield break; }
            ws.ServerSetWeatherByIndex(i, true);
            if (was >= 0) _restore.Add(() => { if (UnitySingleton<WeatherSystem>.InstanceExists) UnitySingleton<WeatherSystem>.Instance.ServerSetWeatherByIndex(was, true); });
            yield return Wait(4f);
            Info($"weather: set {i} '{WeatherName(all[i])}' for {label}; now {WeatherInfo()}");
        }

        private IEnumerator GpuProfileTest()
        {
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _skyMode = SkyModeEntry();
            Check("gpu-profile: the mod is loaded", _skyMode != null);
            if (_skyMode == null) yield break;
            string modeWas = _skyMode.GetSerializedValue();
            _restore.Add(() => _skyMode.SetSerializedValue(modeWas));
            yield return SetMode("Overhaul");

            yield return GpuTimerInit();
            Check("gpu-profile: the D3D11 timer runs", _gpuReady, $"error {D3DTimer.Error ?? "none"}, create {D3DTimer.CreateHr:X}");
            if (!_gpuReady) yield break;

            var village = Over("village", new Vector3(293, 31, 10), 30f, new Vector3(100, 30, -150));
            var street = new Spot("street", new Vector3(293, 31, 10), new Vector3(301, 34, 18), new Vector3(293, 31.5f, 10));

            // Noon, clear, the village.
            yield return ClearWeather();
            yield return MoveTo(village.Stand);
            yield return Pin(village.Eye, village.Look);
            yield return SetTimeAndWait(90f);
            yield return Wait(3f);
            GpuResult noon = null;
            yield return GpuProfile("village noon, 1 camera", r => noon = r);
            int modPasses = noon.Pass.Keys.Count(k => k.Contains("GraphicsOverhaul"));
            Check("gpu-profile: the mod's passes are each timed (5 or more named)", modPasses >= 5,
                  string.Join(", ", noon.Pass.Keys.Where(k => k.Contains("GraphicsOverhaul")).Distinct()));
            Check("gpu-profile: most frames are read (over 60 of 120)", noon.Frames > 60, $"{noon.Frames}");
            Check("gpu-profile: the GPU's total is within the frame (under frame time + 1 ms)", noon.GpuMs > 0 && noon.GpuMs < noon.FrameMs + 1.0,
                  $"GPU {noon.GpuMs:0.00} ms, frame {noon.FrameMs:0.00} ms");

            // The stamps' own cost: the frame with and without them, interleaved.
            int vs0 = QualitySettings.vSyncCount, fps0 = Application.targetFrameRate;
            QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1;
            var bare = new System.Collections.Generic.List<float>();
            for (int i = 0; i < 150; i++) { yield return null; bare.Add(Time.unscaledDeltaTime * 1000f); }
            QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0;
            bare.Sort();
            float bareMs = bare[bare.Count / 2];
            Check("gpu-profile: the stamps cost little (the frame within 0.5 ms or 5% of the frame without them)",
                  Math.Abs(noon.FrameMs - bareMs) <= Math.Max(0.5f, 0.05f * bareMs), $"with {noon.FrameMs:0.00} ms, without {bareMs:0.00} ms");

            // Night, storm, the street: rain, wet ground, reflections, lamps.
            yield return SetWeatherWhere("storm", w => w.data.bIsStorm);
            yield return MoveTo(street.Stand);
            yield return Pin(street.Eye, street.Look);
            yield return SetTimeAndWait(250f);
            yield return Wait(20f);   // the ground soaks
            var precip = ModField("_precip");
            var cam1 = ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
            // The fall waits for the clouds to build (the weather's gate, a minute or more): wait for it, up to 180 s.
            float amount = 0f;
            for (float t = 0f; t < 180f && precip != null && cam1; t += 2f)
            {
                var st = precip.GetType().GetMethod("StateOf")?.Invoke(precip, new object[] { cam1 });
                amount = st == null ? 0f : (float)st.GetType().GetField("Item2").GetValue(st);
                if (amount > 0.5f) break;
                yield return Wait(2f);
            }
            Info($"gpu-profile: the fall's amount before profiling {amount:0.00}");
            if (precip != null && cam1) Info($"gpu-profile: the drops before profiling: {precip.GetType().GetMethod("StateOf")?.Invoke(precip, new object[] { cam1 })}");
            GpuResult storm = null;
            yield return GpuProfile("street storm night, 1 camera", r => storm = r);
            if (precip != null && cam1) Info($"gpu-profile: the drops after: {precip.GetType().GetMethod("StateOf")?.Invoke(precip, new object[] { cam1 })}");
            Check("gpu-profile: the storm's rain is timed", storm.Of("GraphicsOverhaul precipitation") > 0, $"{storm.Of("GraphicsOverhaul precipitation"):0.000} ms");

            // Two players.
            var joined = new Outcome();
            yield return JoinSecondPlayer(joined);
            Check("gpu-profile: a second local player joins", joined.Ok, Rects());
            if (joined.Ok)
            {
                yield return Pin(street.Eye, street.Look);
                yield return Wait(3f);
                GpuResult two = null;
                yield return GpuProfile("street storm night, 2 cameras", r => two = r);
                Check("gpu-profile: both cameras are timed", two.Pass.Keys.Any(k => k.StartsWith("cam2 ")), string.Join(", ", two.Pass.Keys.Select(k => k.Split(' ')[0]).Distinct()));
                Info($"gpu-profile: storm night, 1 camera GPU {storm.GpuMs:0.00} ms of a {storm.FrameMs:0.00} ms frame; 2 cameras GPU {two.GpuMs:0.00} ms of {two.FrameMs:0.00} ms");
            }
        }
    }
}
