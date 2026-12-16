// Graphics Overhaul self-test, mode snow-look: the owner's four views of the fresh snow (2026-12-16, "i still don't like the
// snow buildup look"; weather-design.md "Fresh snow (W3)", "The look"), the same every run so a before and an after line up:
// the village street, a roof edge, a wall's foot and tracks up close. 1.2's snowy island at noon, clear, fresh snow on with
// the cover forced full; each view with fresh snow on, with its glints off, and off (the game's own). Pictures only: the look
// is the owner's call.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private IEnumerator SnowLook()
        {
            _withLook = false;
            float startTime = ModTime.TimeOfDay;
            _restore.Insert(0, () => SetTime(startTime));
            FreezeClock();
            var clouds = ModField("_clouds");
            _precip = ModField("_precip");
            var snow = ModField("_snow");
            var on = ModConfig("Weather", "FreshSnow");
            bool loaded = clouds != null && _precip != null && snow != null && on != null && UnitySingleton<WeatherSystem>.InstanceExists;
            Check("snow-look: the mod is loaded with its fresh snow, precipitation and a weather system", loaded);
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
            if (clear < 0) { Check("snow-look: a clear weather exists", false); yield break; }
            void SetOn(bool b) => on.SetSerializedValue(b ? "true" : "false");

            var street = IslandSpots.First(s => s.Name == "street");
            yield return MoveTo(street.Stand);
            yield return SetTimeAndWait(90f);
            ws.ServerSetWeatherByIndex(clear, true);
            Force(clouds, null);
            clouds.GetType().GetMethod("Snap")?.Invoke(clouds, null);
            SetOn(true);
            S.GetField("ForceCover").SetValue(snow, 1f);
            yield return Wait(4f);

            var glintF = S.GetField("GlintShare");
            float glintWas = (float)glintF.GetValue(snow);
            _restore.Add(() => glintF.SetValue(snow, glintWas));
            IEnumerator View(string name, Vector3 eye, Vector3 look)
            {
                yield return Pin(eye, look);
                SetOn(true);
                yield return Wait(1.5f);
                yield return Shot("snowlook-" + name);
                glintF.SetValue(snow, 0f);
                yield return Wait(0.3f);
                yield return Shot("snowlook-" + name + "-noglint");
                glintF.SetValue(snow, glintWas);
                SetOn(false);
                yield return Wait(0.5f);
                yield return Shot("snowlook-" + name + "-off");
                SetOn(true);
                Info($"snow-look {name}: the eye {eye}, looking at {look}");
            }

            // Each view and the GPU times are their own sections ([SelfTest] Only picks them by name).
            // (1) The village street, and its road without the slush (F16: the lanes cleared to slush, the pavements white).
            var roadsF = S.GetField("Roads");
            IEnumerator Street()
            {
                yield return View("street", street.Eye, street.Look);
                int known = (int)S.GetProperty("RoadSegments").GetValue(snow), drawn = (int)S.GetProperty("RoadSegmentsDrawn").GetValue(snow);
                Info($"snow-look roads: {known} lane segments known, {drawn} in the street's map");
                // The lanes by the street: each segment's middle, its way, its height over the ground under it, and its
                // sideways distance to the nearest other segment running the same way or against it (a lane's spacing).
                var near = new List<(Vector3 A, Vector3 B)>();
                S.GetMethod("RoadSegmentsNear").Invoke(snow, new object[] { street.Look, 30f, near });
                var parts = new List<string>();
                foreach (var (a, b) in near.Take(16))
                {
                    var mid = (a + b) * 0.5f;
                    var dir = Vector3.ProjectOnPlane(b - a, Vector3.up).normalized;
                    float over = Physics.Raycast(mid + Vector3.up * 3f, Vector3.down, out var gh, 10f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore) ? mid.y - gh.point.y : float.NaN;
                    float side = float.NaN;
                    foreach (var (a2, b2) in near)
                    {
                        if (a2 == a && b2 == b) continue;
                        var d2 = Vector3.ProjectOnPlane(b2 - a2, Vector3.up).normalized;
                        if (Mathf.Abs(Vector3.Dot(dir, d2)) < 0.95f) continue;
                        var off = Vector3.ProjectOnPlane((a2 + b2) * 0.5f - mid, Vector3.up);
                        float sd = Mathf.Abs(Vector3.Dot(off, Vector3.Cross(Vector3.up, dir)));
                        if (float.IsNaN(side) || sd < side) side = sd;
                    }
                    parts.Add($"({mid.x:0.0}, {mid.y:0.0}, {mid.z:0.0}) way ({dir.x:0.00}, {dir.z:0.00}) {(b - a).magnitude:0.0} m long, {over:0.00} m over the ground, next lane {side:0.0} m aside");
                }
                Info($"snow-look lanes within 30 m of the street's look ({near.Count}): {string.Join("; ", parts)}");
                Check("snow-look: the island's lanes are known and drawn round the street (F16)", known > 0 && drawn > 0, $"{known} known, {drawn} drawn");
                roadsF.SetValue(snow, false);
                yield return Wait(0.5f);
                yield return Shot("snowlook-street-noroads");
                roadsF.SetValue(snow, true);
            }
            _restore.Add(() => roadsF.SetValue(snow, true));
            yield return Guard("snow-look street", Street(), 60f);

            // The fresh snow's GPU time at the street (the D3D11 timer; per pass, summed over its command buffers): as it is,
            // with the fillet map redrawn every frame (its cost, not every 2 s), without fillets, without the fine track level.
            IEnumerator Gpu()
            {
                yield return Pin(street.Eye, street.Look);
                yield return Wait(1f);
                double SnowMs(GpuResult r) => r.Pass.Where(kv => kv.Key.Contains("GraphicsOverhaul fresh snow")).Sum(kv => kv.Value);
                string Passes(GpuResult r) => string.Join(", ", r.Pass.Where(kv => kv.Key.Contains("snow")).Select(kv => $"{kv.Key} {kv.Value:0.000}"));
                var every = S.GetField("FilletEvery"); var fh = S.GetField("FilletHeight"); var tf = S.GetField("TrackFineSize");
                float everyWas = (float)every.GetValue(snow), fhWas = (float)fh.GetValue(snow), tfWas = (float)tf.GetValue(snow);
                _restore.Add(() => { every.SetValue(snow, everyWas); fh.SetValue(snow, fhWas); tf.SetValue(snow, tfWas); });
                GpuResult g0 = null, g1 = null, g2 = null, g3 = null;
                yield return GpuProfile("snow-look street, fresh snow", r => g0 = r);
                every.SetValue(snow, 0f);
                yield return GpuProfile("snow-look street, the fillet map every frame", r => g1 = r);
                every.SetValue(snow, everyWas); fh.SetValue(snow, 0f);
                yield return GpuProfile("snow-look street, no fillets", r => g2 = r);
                fh.SetValue(snow, fhWas); tf.SetValue(snow, 0f);
                yield return GpuProfile("snow-look street, no fine tracks", r => g3 = r);
                tf.SetValue(snow, tfWas);
                if (_gpuReady && g0 != null)
                {
                    Info($"snow-look GPU at {Screen.width}x{Screen.height}, the fresh snow: {SnowMs(g0):0.000} ms; the fillet map every frame "
                         + $"{SnowMs(g1):0.000}; no fillets {SnowMs(g2):0.000}; no fine tracks {SnowMs(g3):0.000}");
                    Info($"snow-look GPU passes: {Passes(g0)}");
                }
                else Info("snow-look GPU: the D3D11 timer isn't running");
            }
            yield return Guard("snow-look GPU", Gpu(), 90f);

            // (2) A roof edge: the nearest flat roof round the street (2.5 m or more over the stand), seen from 3.5 m outside its
            // edge and a little above it.
            IEnumerator Roof()
            {
                if (SnowLookRoof(street.Stand, 45f, out var edge, out var outward))
                    yield return View("roof-edge", edge + outward * 3.5f + Vector3.up * 0.7f, edge - outward * 0.6f);
                else Skip("snow-look: a roof edge near the street", "no flat roof within 45 m");
            }
            yield return Guard("snow-look roof", Roof(), 60f);

            // (3) A wall's foot: the nearest wall from the street's stand, seen from 4 m in front at eye height.
            IEnumerator Wall()
            {
                if (SnowLookWall(street.Stand, 40f, out var foot, out var normal))
                    yield return View("wall-foot", foot + normal * 4f + Vector3.up * 1.6f, foot + normal * 0.3f + Vector3.up * 0.15f);
                else Skip("snow-look: a wall near the street", "none within 40 m");
                // Two bins by a wall up close (snowlook-a6-win's wall view): their lids' small sloped faces, where the slabs'
                // rounded sides stood out as teeth.
                yield return View("bins", new Vector3(302.08f, 32.11f, 22.35f), new Vector3(305.73f, 30.66f, 22.97f));
            }
            yield return Guard("snow-look wall", Wall(), 60f);

            // (4) Tracks up close on open flat ground: a wheel's pair and a line of footprints, looked down at from 1.6 m.
            var village = IslandSpots.First(s => s.Name == "village");
            IEnumerator Tracks()
            {
                if (AccFlatSpot(village.Stand, 30f, out var flat))
                {
                    var dir = Vector3.ProjectOnPlane(village.Look - village.Eye, Vector3.up).normalized;
                    var side = Vector3.Cross(Vector3.up, dir);
                    var eye = flat - dir * 1.8f + Vector3.up * 1.6f;
                    yield return Pin(eye, flat + dir * 1.2f);
                    yield return Wait(1f);
                    var add = S.GetMethod("AddStamp");
                    for (int w = -1; w <= 1; w += 2)
                        add.Invoke(snow, new object[] { flat + side * (0.8f * w) - dir * 3f, flat + side * (0.8f * w) + dir * 6f, 0.13f, 1f });
                    for (int k = 0; k < 8; k++)
                    {
                        var p = flat - side * 1.6f + dir * (0.7f * k - 1.5f) + side * (k % 2 == 0 ? 0.12f : -0.12f);
                        add.Invoke(snow, new object[] { p, p + dir * 0.12f, 0.06f, 0.7f });
                    }
                    yield return Frames(3);
                    yield return View("tracks", eye, flat + dir * 1.2f);
                }
                else Skip("snow-look: flat open ground near the village", "none within 30 m");
            }
            yield return Guard("snow-look tracks", Tracks(), 60f);
            Unpin();
        }

        // The nearest flat roof round c: a point on it near an edge, and the way out over that edge.
        private static bool SnowLookRoof(Vector3 c, float reach, out Vector3 edge, out Vector3 outward)
        {
            edge = default; outward = default;
            float best = float.MaxValue;
            bool Down(Vector3 p, out RaycastHit h) =>
                Physics.Raycast(new Vector3(p.x, c.y + 80f, p.z), Vector3.down, out h, 200f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
            for (float dz = -reach; dz <= reach; dz += 3f)
                for (float dx = -reach; dx <= reach; dx += 3f)
                {
                    var q = new Vector3(c.x + dx, c.y, c.z + dz);
                    if (!Down(q, out var h) || h.normal.y < 0.95f || h.point.y < c.y + 2.5f || h.point.y > c.y + 15f) continue;
                    if (h.rigidbody && !h.rigidbody.isKinematic) continue;
                    float d = dx * dx + dz * dz;
                    if (d >= best) continue;
                    // A roof, not a fence's rail or a post's top: flat 1.5 m round in four ways (snowlook-a12-win found a rail).
                    bool wide = true;
                    for (int k = 0; k < 4 && wide; k++)
                        wide = Down(h.point + Quaternion.Euler(0f, k * 90f, 0f) * Vector3.forward * 1.5f, out var hw) && Mathf.Abs(hw.point.y - h.point.y) < 0.3f;
                    if (!wide) continue;
                    // Its edge: the first of eight ways where the roof drops 1.5 m within 8 m.
                    for (int k = 0; k < 8; k++)
                    {
                        var way = Quaternion.Euler(0f, k * 45f, 0f) * Vector3.forward;
                        Vector3 last = h.point;
                        bool found = false;
                        for (float s = 0.25f; s <= 8f; s += 0.25f)
                        {
                            if (!Down(h.point + way * s, out var h2)) break;
                            if (h2.point.y < h.point.y - 1.5f) { found = true; break; }
                            if (Mathf.Abs(h2.point.y - h.point.y) > 0.3f) break;
                            last = h2.point;
                        }
                        if (!found) continue;
                        best = d; edge = last; outward = way;
                        break;
                    }
                }
            return best < float.MaxValue;
        }

        // The nearest wall round c (rays 0.4 m over the ground): the ground at its foot and its normal (level).
        private static bool SnowLookWall(Vector3 c, float reach, out Vector3 foot, out Vector3 normal)
        {
            foot = default; normal = default;
            var g = Physics.Raycast(c + Vector3.up * 3f, Vector3.down, out var gh, 20f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore) ? gh.point : c;
            float best = float.MaxValue;
            for (int k = 0; k < 48; k++)
            {
                var way = Quaternion.Euler(0f, k * 7.5f, 0f) * Vector3.forward;
                if (!Physics.Raycast(g + Vector3.up * 0.4f, way, out var h, reach, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)) continue;
                if (Mathf.Abs(h.normal.y) > 0.2f || h.rigidbody || h.distance < 4.5f || h.distance >= best) continue;
                var n = Vector3.ProjectOnPlane(h.normal, Vector3.up).normalized;
                // A wall at least 2 m high and the ground before it open to the sky (from 0.5 m out, or 1.2 m under an eave;
                // snowlook-a12-win found none within 20 m when the ground right at the foot had to be open).
                if (!Physics.Raycast(h.point + n * 0.05f + Vector3.up * 2f, -n, 0.3f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)) continue;
                var before = h.point + n * 0.5f;
                if (Physics.Raycast(before, Vector3.up, 30f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
                {
                    before = h.point + n * 1.2f;
                    if (Physics.Raycast(before, Vector3.up, 30f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)) continue;
                }
                if (!Physics.Raycast(before + Vector3.up * 0.5f, Vector3.down, out var fh, 3f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)) continue;
                best = h.distance;
                foot = new Vector3(h.point.x, fh.point.y, h.point.z);
                normal = n;
            }
            return best < float.MaxValue;
        }
    }
}
