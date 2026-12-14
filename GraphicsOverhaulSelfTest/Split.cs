// The split-screen test: a second local player joins, and both views must draw the mod's clouds, each into its own buffer at
// its own size; then the frame time with two views, per quality.
using System.Collections;
using System.Linq;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private IEnumerator SplitTest()
        {
            ForceHdr();
            float startTime = ModdingToolkit.ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            var enabled = ModConfig("Clouds", "Enabled");
            var res = ModConfig("Clouds", "Quality");
            Check("split: the mod is loaded with its clouds", _skyMode != null && clouds != null && enabled != null && res != null);
            if (_skyMode == null || clouds == null || enabled == null || res == null) yield break;
            string modeWas = _skyMode.GetSerializedValue(), enWas = enabled.GetSerializedValue(), resWas = res.GetSerializedValue();
            _restore.Add(() => { _skyMode.SetSerializedValue(modeWas); enabled.SetSerializedValue(enWas); res.SetSerializedValue(resWas); Force(clouds, null); });
            enabled.SetSerializedValue("true");
            res.SetSerializedValue("Medium");
            yield return SetMode("Overhaul");
            yield return ClearWeather();
            if (ModdingToolkit.ModTime.HasCycle) yield return SetTimeAndWait(90f);
            var sea = SkySpots[1];
            yield return MoveTo(sea.Stand);

            var joined = new Outcome();
            yield return JoinSecondPlayer(joined);
            Check("split: a second local player joins and the screen splits", joined.Ok, Rects());
            if (!joined.Ok) yield break;
            try
            {
                yield return Pin(sea.Eye, sea.Look);
                Force(clouds, CloudMoods.First(m => m.Name == "cloudy").Mood);
                yield return Frames(30);

                // Each view has its own cloud buffer, sized to that view (the spheres path draws at the camera's own size).
                var views = clouds.GetType().GetField("_views", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(clouds) as IDictionary;
                var cams = GameplayCameras().Select(c => c.GetCamera()).Where(c => c && c.isActiveAndEnabled).ToList();
                int sized = 0;
                var found = new System.Text.StringBuilder();
                foreach (var cam in cams)
                {
                    var v = views != null && views.Contains(cam) ? views[cam] : null;
                    var target = v?.GetType().GetField("Target")?.GetValue(v) as RenderTexture;
                    found.Append($"[{cam.name} {cam.pixelWidth}x{cam.pixelHeight}: {(target ? $"{target.width}x{target.height}" : "no buffer")}] ");
                    if (target && target.width == cam.pixelWidth && target.height == cam.pixelHeight) sized++;
                }
                Check("split: both views draw the clouds, each into a buffer of its own size", cams.Count >= 2 && sized == cams.Count, found.ToString());
                yield return Hold("SPLIT-SCREEN: NEW CLOUDS IN BOTH VIEWS");
                yield return Shot("split-sea-noon-b-spheres");

                int vs0 = QualitySettings.vSyncCount, fps0 = Application.targetFrameRate;
                QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1;
                try
                {
                    Info($"split timing: screen {Screen.width}x{Screen.height}, {cams.Count} views");
                    enabled.SetSerializedValue("false");
                    yield return Timing("split clouds off");
                    enabled.SetSerializedValue("true");
                    foreach (var qn in new[] { "Low", "High", "Medium" })
                    {
                        res.SetSerializedValue(qn);
                        yield return Timing($"split Spheres cloudy {qn}");
                    }
                    enabled.SetSerializedValue("false");
                    yield return Timing("split clouds off again");
                }
                finally
                {
                    QualitySettings.vSyncCount = vs0; Application.targetFrameRate = fps0;
                    enabled.SetSerializedValue("true");
                    res.SetSerializedValue("Medium");
                }
            }
            finally { Unpin(); }
            var dropped = new Outcome();
            yield return DropSecondPlayer(dropped);
            Check("split: the second player drops out", dropped.Ok);
        }
    }
}
