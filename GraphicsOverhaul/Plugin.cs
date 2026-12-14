using BepInEx;
using ModdingToolkit;

namespace GraphicsOverhaul
{
    /// <summary>
    /// Graphics Overhaul: the cartoon look with more fidelity, in every scene. Skeleton only: nothing is applied yet.
    /// The design and the order of work are in the workspace's docs (knowledge/mods/graphics-overhaul.md); v0.1 is
    /// planned from the step 0 probe results.
    /// </summary>
    [BepInPlugin(MyPluginInfo.PLUGIN_GUID, MyPluginInfo.PLUGIN_NAME, MyPluginInfo.PLUGIN_VERSION)]
    [BepInDependency("cwan.moddingtoolkit", "0.4.1")]
    [ModNetwork(NetworkSide.Local)]
    [TestedGameVersions("1.1.0.0", "1.2.0.0")]
    public class Plugin : ToolkitMod
    {
        private void Awake()
        {
            Log.LogInfo($"Graphics Overhaul {MyPluginInfo.PLUGIN_VERSION} on game {GameInfo.Version} ({GameInfo.Flavour}): skeleton, nothing applied yet");
        }
    }
}
