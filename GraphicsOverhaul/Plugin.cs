using BepInEx;
using BepInEx.Configuration;
using ModdingToolkit;

namespace GraphicsOverhaul
{
    /// <summary>
    /// Graphics Overhaul: the cartoon look with more fidelity, in every scene. The design and the order of work are in the
    /// workspace's docs (knowledge/mods/graphics-overhaul.md, D61). So far: the sky (Sky.cs) and its clouds (Clouds.cs).
    /// </summary>
    [BepInPlugin(MyPluginInfo.PLUGIN_GUID, MyPluginInfo.PLUGIN_NAME, MyPluginInfo.PLUGIN_VERSION)]
    [BepInDependency("cwan.moddingtoolkit", "0.4.3")]
    [ModNetwork(NetworkSide.Local)]
    [TestedGameVersions("1.1.0.0", "1.2.0.0")]
    public class Plugin : ToolkitMod
    {
        private ConfigEntry<SkyMode> _skyMode;
        private SkyFeature _sky;
        private ConfigEntry<bool> _cloudsOn;
        private ConfigEntry<CloudQuality> _cloudQuality;
        private ConfigEntry<CloudTechnique> _cloudRenderer;
        private CloudsFeature _clouds;

        private void Awake()
        {
            _skyMode = Config.Bind("Sky", "Mode", SkyMode.Overhaul,
                "Overhaul: the new sky. Game: the game's own sky. Port: the game's sky drawn by the mod's copy of its shader (for testing).");
            _cloudsOn = Config.Bind("Clouds", "Enabled", true,
                "3D clouds that follow the weather, over the Overhaul sky (instead of the game's flat ones).");
            _cloudQuality = Config.Bind("Clouds", "Quality", CloudQuality.Medium,
                "Low: softer cloud edges, about half the cost (older graphics cards, like a GTX 1050 Ti). Medium: sharp edges (cards like an RTX 3060 Ti). High: the clouds at full resolution everywhere (the fastest cards). To save more, turn Enabled off: the new sky stays, with the game's own clouds.");
            _cloudRenderer = Config.Bind("Clouds", "Renderer", CloudTechnique.Spheres,
                "Spheres: clouds built from thousands of opaque spheres, joined on screen (sharp at any size). Marched: the older ray-marched clouds (for comparison).");
            _sky = new SkyFeature(this, Log, _skyMode);
            _clouds = new CloudsFeature(this, Log, _sky, _cloudsOn, _cloudQuality, _cloudRenderer);
            Log.LogInfo($"Graphics Overhaul {MyPluginInfo.PLUGIN_VERSION} on game {GameInfo.Version} ({GameInfo.Flavour}): sky {(_sky.Ready ? _skyMode.Value.ToString() : "off (no shaders)")}, " +
                        $"clouds {(_clouds.Ready ? (_cloudsOn.Value ? _cloudRenderer.Value + ", " + _cloudQuality.Value + " quality" : "off") : "off (no shaders)")}");
        }

        private void Update()
        {
            _clouds?.Update();   // first: the clouds set the sky's storminess
            _sky?.Update();
        }

        private void OnDestroy()
        {
            _clouds?.Dispose();
            _sky?.Dispose();
        }
    }
}
