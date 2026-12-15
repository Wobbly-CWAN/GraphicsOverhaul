// Rain and snow drawn by the mod (lighting 1f, piece 3, widened by the owner: "introduce wind, make it wider (right now it only
// rains/snows for a few meters in front of the camera), and make the particles look a lot better"). The game draws one
// particle box 20 m over the player (rain 300 or 700 drops a second, snow 400 flakes, GameplayCameraFX.cs); the mod turns its
// rate to 0 (through the weather feature, which already owns it) and draws its own per camera: layers of drops in boxes that
// wrap round the camera (Precip.shader), near and dense to far and sparse, so the view fills to the fog.
// Per camera, the game's own rule decides rain or snow (the weather areas, Weather.At), and nothing falls indoors. The amount
// follows the weather's intensity as the weather feature lets it through (held to the drawn sky); the storm's share follows its
// storm gate. Wind: the clouds' direction, its surface speed by the weather (calm to a storm's), with gusts. In snow the storm
// is a blizzard (D71): the strongest wind, and the fog closing in (a whiteout) on that camera.
// Mechanics with physical defaults (D70); the look is tuned later.
using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using ModdingToolkit;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaul
{
    /// <summary>How many drops the mod draws (Game: the game's own particles).</summary>
    public enum PrecipQuality { Game, Low, Medium, High, Ultra }

    internal sealed class PrecipFeature : IDisposable
    {
        private readonly ManualLogSource _log;
        private readonly SkyFeature _sky;
        private readonly CloudsFeature _clouds;
        private readonly WeatherFeature _weather;
        private readonly ConfigEntry<PrecipQuality> _quality;
        private readonly ModCameraHook _before, _after;
        private Material _mat;
        private bool _failed;

        // ---- the physical defaults (D70) ----
        public float RainFallLight = 6f, RainFallHeavy = 9f;   // m/s: small drops about 4 to 6, big ones 9 (terminal speeds)
        public float SnowFall = 1.2f;                          // m/s: a snowflake's terminal speed, about 1
        public float RainWidth = 0.003f, SnowWidth = 0.012f;   // m: a raindrop 1 to 4 mm, a snowflake aggregate 0.5 to 2 cm
        public float MinPixels = 1f;                           // the least width drawn (thinner: less alpha, so no flicker)
        public float StreakTime = 1f / 60f;                    // s: a drop's path over one frame at 60 fps (motion blur)
        public float RainAlpha = 0.35f, SnowAlpha = 0.9f;
        public float SnowFlutter = 0.12f;                      // m: the circle a flake flutters round its path
        public float WindCalm = 1.5f, WindLight = 3f, WindHeavy = 6f, WindStorm = 12f, WindBlizzard = 18f;   // m/s at the surface
        public float Gust = 0.25f;                             // the gusts' share (more in a storm)
        public float BlizzardFogEnd = 100f;                    // m: a blizzard's visibility (blizzard: 400 m or less; heavy 100 to 200)
        public float EaseSeconds = 2f;
        // The lamps on the drops: the nearest spot lights (street lamps, car lights) whose reach comes within LampReach of the
        // camera, at most the level's count. Point lights are the game's indoor and decor lights (light-g11), whose light would
        // reach the rain outside through their walls: off unless PointLamps.
        public float LampGain = 1f;
        public float LampReach = 60f;
        public bool PointLamps = false;
        public static int LampCount(PrecipQuality q) => q == PrecipQuality.Low ? 4 : q == PrecipQuality.Medium ? 8 : q == PrecipQuality.High ? 12 : q == PrecipQuality.Ultra ? 16 : 0;
        // Layers: the box's size (m) and its drops at Medium in heavy rain; the amount and the quality scale the count.
        public float[] LayerBox = { 14f, 40f, 110f };
        public int[] LayerDrops = { 6000, 9000, 9000 };
        /// <summary>The self-test's: the amount forced (0 to 1) and the kind ("rain", "snow"), or -1 / null for the weather's.</summary>
        public float ForceAmount = -1f, ForceStorm = -1f;
        public string ForceKind = null;

        private static readonly float[] GroupSpeed = { 0.82f, 0.94f, 1.06f, 1.18f };

        private sealed class View
        {
            public CommandBuffer Cb;
            public MaterialPropertyBlock[] Props;
            public Vector3[,] Disp = new Vector3[3, 4];
            public Precip Kind = Precip.None;
            public float Amount, Storm, Heavy, Wind = -1f, LastTime = -1f;
            public int Drops;
            public float FogEnd = -1f;
            public bool FogSaved;
            public float FogStartWas, FogEndWas;
        }
        private readonly Dictionary<Camera, View> _views = new Dictionary<Camera, View>();
        private readonly Vector3[] _dirs = { Vector3.up, new Vector3(1, 0, 0), new Vector3(-1, 0, 0), new Vector3(0, 0, 1), new Vector3(0, 0, -1) };
        private readonly Color[] _shOut = new Color[5];
        private readonly List<Light> _lamps = new List<Light>();
        private float _lampsListed = -100f;
        private readonly Vector4[] _lPos = new Vector4[16], _lCol = new Vector4[16], _lDir = new Vector4[16], _lCone = new Vector4[16];
        private readonly List<(float Key, Light L)> _near = new List<(float, Light)>();
        /// <summary>The lamps on the drops for the last camera drawn (the self-test's).</summary>
        public int LampsNow { get; private set; }

        public bool Active => !_failed && !_weather.Broken && _quality.Value != PrecipQuality.Game && _sky.PrecipShader;

        public PrecipFeature(BaseUnityPlugin mod, ManualLogSource log, SkyFeature sky, CloudsFeature clouds, WeatherFeature weather, ConfigEntry<PrecipQuality> quality)
        {
            _log = log;
            _sky = sky;
            _clouds = clouds;
            _weather = weather;
            _quality = quality;
            _before = ModCameras.OnBeforeRender(mod, "precipitation", Before, 5);   // after the lighting (-10) set the ambient and lights
            _after = ModCameras.OnAfterRender(mod, "precipitation", After, 5);
        }

        public static float QualityScale(PrecipQuality q) => q == PrecipQuality.Low ? 0.35f : q == PrecipQuality.Medium ? 1f : q == PrecipQuality.High ? 1.6f : q == PrecipQuality.Ultra ? 2.5f : 0f;

        /// <summary>A camera's state now (the self-test's).</summary>
        public (string Kind, float Amount, float Storm, float Wind, int Drops, float FogEnd) StateOf(Camera c) =>
            c && _views.TryGetValue(c, out var v) ? (v.Kind.ToString(), v.Amount, v.Storm, v.Wind, v.Drops, v.FogEnd) : ("none", 0f, 0f, 0f, 0, -1f);

        /// <summary>Every frame: the game's particles off while the mod draws, and cameras gone dropped.</summary>
        public void Update()
        {
            _weather.GameShare = Active ? 0f : 1f;
            List<Camera> gone = null;
            foreach (var kv in _views) if (!kv.Key) (gone ??= new List<Camera>()).Add(kv.Key);
            if (gone != null) foreach (var c in gone) { _views[c].Cb?.Release(); _views.Remove(c); }
        }

        private void Before(ModCamera c)
        {
            var cam = c.Camera;
            if (!cam) return;
            if (!Active)
            {
                if (_views.TryGetValue(cam, out var old)) { old.Cb?.Clear(); old.Drops = 0; }
                return;
            }
            try { Draw(c, cam); }
            catch (Exception e)
            {
                _failed = true;
                _weather.GameShare = 1f;
                _log.LogWarning($"Precipitation: {e.Message}; the game's rain and snow are back");
                foreach (var v in _views.Values) v.Cb?.Clear();
            }
        }

        private void Draw(ModCamera c, Camera cam)
        {
            if (!_mat) _mat = new Material(_sky.PrecipShader) { hideFlags = HideFlags.HideAndDontSave };
            if (!_views.TryGetValue(cam, out var v))
            {
                _views[cam] = v = new View { Cb = new CommandBuffer { name = "GraphicsOverhaul precipitation" }, Props = new MaterialPropertyBlock[3] };
                for (int i = 0; i < 3; i++) v.Props[i] = new MaterialPropertyBlock();
                cam.AddCommandBuffer(CameraEvent.AfterForwardAlpha, v.Cb);
            }
            float now = Time.time;
            float dt = v.LastTime < 0f ? 0f : Mathf.Clamp(now - v.LastTime, 0f, 0.25f);
            v.LastTime = now;

            // What falls here and how much: the game's rule per place, the weather's intensity as let through.
            var pos = cam.transform.position;
            Precip kind = ForceKind == "rain" ? Precip.Rain : ForceKind == "snow" ? Precip.Snow : _weather.At(pos);
            float intensity = _weather.Intensity;   // 0 none, 1 light, 2 heavy
            float target = ForceAmount >= 0f ? ForceAmount : intensity <= 1f ? 0.35f * intensity : Mathf.Lerp(0.35f, 1f, intensity - 1f);
            float heavy = Mathf.Clamp01(intensity - 1f);
            float storm = ForceStorm >= 0f ? ForceStorm : _weather.GameStorm ? _weather.StormGate : 0f;
            if (c.InAmbientTrigger || kind == Precip.None) target = 0f;
            // A change of kind (into a snow area) fades out, then in.
            if (kind != v.Kind && kind != Precip.None)
            {
                if (v.Amount > 0.01f) target = 0f;
                else v.Kind = kind;
            }
            float k = EaseSeconds > 0f ? dt / EaseSeconds : 1f;
            v.Amount = Mathf.MoveTowards(v.Amount, target, k);
            v.Storm = Mathf.MoveTowards(v.Storm, storm, k * 0.5f);
            v.Heavy = Mathf.MoveTowards(v.Heavy, ForceAmount >= 0f ? Mathf.Clamp01((ForceAmount - 0.35f) / 0.65f) : heavy, k);
            bool snow = v.Kind == Precip.Snow;

            // The wind: the clouds' direction, the surface speed by the weather, gusts.
            var wd = _clouds != null ? _clouds.WindNow : Vector2.zero;
            wd = wd.sqrMagnitude > 1e-6f ? wd.normalized : new Vector2(1f, 0f);
            float speed = v.Amount <= 0.01f ? WindCalm : Mathf.Lerp(WindLight, WindHeavy, v.Heavy);
            speed = Mathf.Lerp(speed, snow ? WindBlizzard : WindStorm, v.Storm);
            double t = Time.timeAsDouble;
            float gust = 1f + (Gust + 0.15f * v.Storm) * (float)(0.6 * Math.Sin(t * 0.37) * Math.Sin(t * 0.11 + 1.3) + 0.4 * Math.Sin(t * 1.7 + 0.4));
            float windNow = speed * gust;
            v.Wind = v.Wind < 0f ? windNow : Mathf.Lerp(v.Wind, windNow, 1f - Mathf.Exp(-dt / 0.8f));
            float fall = snow ? SnowFall : Mathf.Lerp(RainFallLight, RainFallHeavy, v.Heavy);
            var vel = new Vector3(wd.x * v.Wind, -fall, wd.y * v.Wind);

            // The camera's light, as the forward objects get it (the lighting set it before this hook).
            var sh = RenderSettings.ambientProbe;
            sh.Evaluate(_dirs, _shOut);
            var ambUp = _shOut[0];
            var ambSide = (_shOut[1] + _shOut[2] + _shOut[3] + _shOut[4]) * 0.25f;
            var (sunCol, sunDir) = KeyLight();
            int lamps = PickLamps(pos, LampCount(_quality.Value));
            LampsNow = lamps;

            // The whiteout: in a blizzard the fog closes in on this camera.
            v.FogSaved = true;
            v.FogStartWas = RenderSettings.fogStartDistance;
            v.FogEndWas = RenderSettings.fogEndDistance;
            float blizzard = snow ? v.Storm * Mathf.Clamp01(v.Amount / 0.35f) : 0f;
            if (blizzard > 0f && RenderSettings.fog && RenderSettings.fogMode == FogMode.Linear && v.FogEndWas > BlizzardFogEnd)
            {
                RenderSettings.fogEndDistance = Mathf.Lerp(v.FogEndWas, BlizzardFogEnd, blizzard);
                RenderSettings.fogStartDistance = Mathf.Lerp(v.FogStartWas, 0f, blizzard);
            }
            v.FogEnd = RenderSettings.fogEndDistance;
            var fog = new Vector4(RenderSettings.fog ? 1f : 0f, RenderSettings.fogStartDistance, RenderSettings.fogEndDistance,
                                  RenderSettings.fogMode == FogMode.Linear ? 0f : RenderSettings.fogDensity);

            v.Cb.Clear();
            v.Drops = 0;
            float scale = QualityScale(_quality.Value);
            float pixAt1 = 2f * Mathf.Tan(0.5f * cam.fieldOfView * Mathf.Deg2Rad) / Mathf.Max(1, cam.pixelHeight);
            var screen = new Vector4(cam.pixelWidth, cam.pixelHeight, pixAt1, 0f);
            for (int l = 0; l < LayerBox.Length && l < 3; l++)
            {
                float S = LayerBox[l];
                for (int g = 0; g < 4; g++)
                {
                    var d = v.Disp[l, g] + vel * (GroupSpeed[g] * dt);
                    d.x = Mathf.Repeat(d.x, S); d.y = Mathf.Repeat(d.y, S); d.z = Mathf.Repeat(d.z, S);
                    v.Disp[l, g] = d;
                }
                if (_quality.Value == PrecipQuality.Low && l == 2) continue;   // Low: no far layer
                int n = Mathf.RoundToInt(LayerDrops[l] * scale * v.Amount);
                if (n <= 0 || v.Kind == Precip.None) continue;
                var p = v.Props[l];
                p.SetVector("_GOPrecipBox", new Vector4(pos.x - S / 2f, pos.y - S / 2f, pos.z - S / 2f, S));
                var disp = new Vector4[4];
                for (int g = 0; g < 4; g++) { var d = v.Disp[l, g]; disp[g] = new Vector4(d.x, d.y, d.z, GroupSpeed[g]); }
                p.SetVectorArray("_GOPrecipDisp", disp);
                p.SetVector("_GOPrecipVel", new Vector4(vel.x, vel.y, vel.z, StreakTime));
                p.SetVector("_GOPrecipSize", new Vector4(snow ? SnowWidth : RainWidth, MinPixels, l == 0 ? 0.3f : 2f, 17 + l * 101));
                p.SetVector("_GOPrecipLook", new Vector4(snow ? 1f : 0f, snow ? SnowAlpha : RainAlpha, 0.5f, snow ? SnowFlutter : 0f));
                p.SetVector("_GOPrecipAmbUp", ambUp);
                p.SetVector("_GOPrecipAmbSide", ambSide);
                p.SetVector("_GOPrecipSun", sunCol);
                p.SetVector("_GOPrecipSunDir", sunDir);
                p.SetVector("_GOPrecipFog", fog);
                p.SetVector("_GOPrecipFogColor", RenderSettings.fogColor);
                p.SetVector("_GOPrecipScreen", screen);
                p.SetVectorArray("_GOPrecipLightPos", _lPos);
                p.SetVectorArray("_GOPrecipLightCol", _lCol);
                p.SetVectorArray("_GOPrecipLightDir", _lDir);
                p.SetVectorArray("_GOPrecipLightCone", _lCone);
                p.SetVector("_GOPrecipLights", new Vector4(lamps, 0f, 0f, 0f));
                v.Cb.DrawProcedural(Matrix4x4.identity, _mat, 0, MeshTopology.Triangles, n * 6, 1, p);
                v.Drops += n;
            }
        }

        /// <summary>Fills the lamp arrays with the nearest lamps whose reach comes within LampReach of the camera.</summary>
        private int PickLamps(Vector3 cam, int max)
        {
            if (Time.unscaledTime - _lampsListed > 1f)   // the game turns its lights on and off by distance: list them now and then
            {
                _lampsListed = Time.unscaledTime;
                _lamps.Clear();
                foreach (var l in UnityEngine.Object.FindObjectsOfType<Light>())
                    if (l.type == LightType.Spot || (PointLamps && l.type == LightType.Point)) _lamps.Add(l);
            }
            _near.Clear();
            foreach (var l in _lamps)
            {
                if (!l || !l.isActiveAndEnabled || l.intensity <= 0f || l.range <= 0f) continue;
                if (l.type == LightType.Point && !PointLamps) continue;
                float gap = (l.transform.position - cam).magnitude - l.range;
                if (gap < LampReach) _near.Add((Mathf.Max(0f, gap), l));
            }
            _near.Sort((a, b) => a.Key.CompareTo(b.Key));
            int n = Mathf.Min(max, Mathf.Min(_near.Count, _lPos.Length));
            for (int i = 0; i < _lPos.Length; i++)
            {
                if (i >= n) { _lCol[i] = Vector4.zero; continue; }
                var l = _near[i].L;
                var lp = l.transform.position;
                var c = l.color * (l.intensity * LampGain);
                bool spot = l.type == LightType.Spot;
                var fwd = l.transform.forward;
                _lPos[i] = new Vector4(lp.x, lp.y, lp.z, 1f / (l.range * l.range));
                _lCol[i] = new Vector4(c.r, c.g, c.b, spot ? 1f : 0f);
                _lDir[i] = new Vector4(fwd.x, fwd.y, fwd.z, spot ? Mathf.Cos(0.5f * l.spotAngle * Mathf.Deg2Rad) : -1f);
                _lCone[i] = new Vector4(1f, 0f, 0f, 0f);   // soft to the edge, like the built-in pipeline's spot cookie (it has no inner angle)
            }
            return n;
        }

        /// <summary>The sun or the moon, whichever lights the forward objects more now: its colour x intensity and the way to it.</summary>
        private static (Color, Vector4) KeyLight()
        {
            Light best = null;
            float bestI = 0f;
            foreach (var l in new[] { ModTime.Sun, ModTime.Moon })
            {
                if (!l || !l.isActiveAndEnabled) continue;
                float i = l.intensity * l.color.maxColorComponent;
                if (i > bestI) { bestI = i; best = l; }
            }
            if (!best) return (Color.black, new Vector4(0f, 1f, 0f, 0f));
            var dir = -best.transform.forward;
            return (best.color * best.intensity, new Vector4(dir.x, dir.y, dir.z, 0f));
        }

        private void After(ModCamera c)
        {
            var cam = c.Camera;
            if (!cam || !_views.TryGetValue(cam, out var v) || !v.FogSaved) return;
            v.FogSaved = false;
            RenderSettings.fogStartDistance = v.FogStartWas;
            RenderSettings.fogEndDistance = v.FogEndWas;
        }

        public void Dispose()
        {
            _before?.Dispose();
            _after?.Dispose();
            _weather.GameShare = 1f;
            foreach (var kv in _views)
            {
                if (kv.Key) kv.Key.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, kv.Value.Cb);
                kv.Value.Cb?.Release();
            }
            _views.Clear();
            if (_mat) UnityEngine.Object.Destroy(_mat);
        }
    }
}
