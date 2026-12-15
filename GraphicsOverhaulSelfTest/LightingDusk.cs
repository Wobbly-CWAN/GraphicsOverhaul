// Graphics Overhaul self-test, mode light-dusk: the village view the owner's dusk concept was made from, through the evening
// (times 150 to 178), with the lighting on, the sun's height and the light model's values logged per time. Settles whether
// our dusk comparison was just later than the concept's, before a golden-hour floor on the sun light's height
// (OPEN-QUESTIONS Q24).
using System.Collections;
using System.Linq;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private IEnumerator LightDusk()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            _skyMode = SkyModeEntry();
            var clouds = ModField("_clouds");
            var lighting = ModField("_lighting");
            var cloudsOn = ModConfig("Clouds", "Enabled");
            var lightOn = ModConfig("Lighting", "Enabled");
            bool loaded = _skyMode != null && clouds != null && lighting != null && cloudsOn != null && lightOn != null;
            Check("light-dusk: the mod is loaded with its clouds and lighting", loaded);
            if (!loaded || !ModTime.HasCycle) yield break;
            string modeWas = _skyMode.GetSerializedValue(), cloudsWas = cloudsOn.GetSerializedValue(), lightWas = lightOn.GetSerializedValue();
            _restore.Add(() => { _skyMode.SetSerializedValue(modeWas); cloudsOn.SetSerializedValue(cloudsWas); lightOn.SetSerializedValue(lightWas); Force(clouds, null); });
            cloudsOn.SetSerializedValue("true");
            yield return SetMode("Overhaul");
            lightOn.SetSerializedValue("true");
            yield return ClearWeather();
            var village = IslandSpots[0];
            yield return MoveTo(village.Stand);
            yield return Pin(village.Eye, village.Look);
            Force(clouds, CloudMoods.First(m => m.Name == "cloudy").Mood);
            int shots = 0;
            foreach (var t in new[] { 150f, 160f, 165f, 170f, 175f, 178f })
            {
                yield return SetTimeAndWait(t);
                yield return Wait(2f);
                NeutralLuts();
                var sun = ModTime.Sun;
                float elev = sun ? Mathf.Asin(Mathf.Clamp(-sun.transform.forward.y, -1f, 1f)) * Mathf.Rad2Deg : float.NaN;
                Info($"light-dusk {t:0}: the sun {elev:0.0} degrees up; {Prop(lighting, "Raw")}; sun card {C((Color)Prop(lighting, "SunCard"))}, sky above {C((Color)Prop(lighting, "AmbientUpCard"))}");
                yield return Hold($"DUSK {t:0}: SUN {elev:0.0} DEGREES UP");
                yield return Shot($"dusk-{t:0}");
                shots++;
            }
            Unpin();
            Check("light-dusk: the evening was shot at every time", shots == 6, $"{shots} of 6");
        }
    }
}
