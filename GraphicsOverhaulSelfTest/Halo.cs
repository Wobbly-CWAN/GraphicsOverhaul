// Graphics Overhaul self-test, mode halo: the light fringe round the museum's desk (owner, 2026-12-16: "whats with the
// glowing around the desk here?", on run reflp0r-b-1.2's museum shot; there in the old and the new reflections alike). The same
// view shot with each suspect switched off in turn: the mod's bloom, its AO (back to the game's), all of its lighting. Shots
// only, for a side-by-side; the halo's cause is whichever switch removes it.
using System;
using System.Collections;
using BepInEx.Configuration;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private IEnumerator Halo()
        {
            var museum = InteriorSpots[0];
            yield return ClearWeather();
            yield return SetTimeAndWait(90f);
            yield return GoInside(museum);
            yield return Wait(6f);   // the exposure and the AO's history settle

            var bloom = ModConfig("Lighting", "Bloom");
            var ao = ModConfig("Lighting", "AmbientOcclusion");
            var light = ModConfig("Lighting", "Enabled");
            string bWas = bloom?.GetSerializedValue(), aWas = ao?.GetSerializedValue(), lWas = light?.GetSerializedValue();
            _restore.Add(() =>
            {
                if (bWas != null) bloom.SetSerializedValue(bWas);
                if (aWas != null) ao.SetSerializedValue(aWas);
                if (lWas != null) light.SetSerializedValue(lWas);
            });
            Info($"halo: bloom {bWas}, AO {aWas}, lighting {lWas}");

            yield return Shot("halo-1-all");
            IEnumerator Without(ConfigEntryBase e, string off, string was, string name)
            {
                if (e == null) { Info($"halo: no setting for {name}"); yield break; }
                e.SetSerializedValue(off);
                yield return Wait(4f);
                yield return Shot($"halo-{name}");
                e.SetSerializedValue(was);
                yield return Wait(4f);
            }
            yield return Without(bloom, "Off", bWas, "2-no-bloom");
            yield return Without(ao, "Game", aWas, "3-game-ao");
            yield return Without(light, "false", lWas, "4-no-lighting");
            Check("halo: the four shots were taken", bloom != null && ao != null && light != null, "settings found");
        }
    }
}
