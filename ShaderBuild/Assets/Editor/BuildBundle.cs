using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

// Builds the mod's shader bundle the way the game needs it: gamma colour space, Windows 64-bit, Direct3D 11 only (the
// game's shaders are D3D11 only). Run by tools/build-shaders.sh, which copies the repo's Shaders/ folder into
// Assets/GraphicsOverhaul first. Unity 2022.3.62f2, the version game 1.1 and 1.2 run: a bundle loads only there.
public static class BuildBundle
{
    public static void Build()
    {
        PlayerSettings.colorSpace = ColorSpace.Gamma;
        PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows64, false);
        PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneWindows64, new[] { GraphicsDeviceType.Direct3D11 });

        // Every shader and compute shader in the folder (the .cginc files are included by them).
        var assets = Directory.GetFiles("Assets/GraphicsOverhaul")
            .Where(f => f.EndsWith(".shader") || f.EndsWith(".compute"))
            .Select(f => f.Replace('\\', '/')).OrderBy(f => f).ToArray();
        const string outDir = "Bundles";
        Directory.CreateDirectory(outDir);
        var builds = new[] { new AssetBundleBuild { assetBundleName = "graphicsoverhaul-shaders", assetNames = assets } };
        var manifest = BuildPipeline.BuildAssetBundles(outDir, builds,
            BuildAssetBundleOptions.ChunkBasedCompression | BuildAssetBundleOptions.ForceRebuildAssetBundle,
            BuildTarget.StandaloneWindows64);
        if (manifest == null) { Debug.LogError("GO: bundle build failed"); EditorApplication.Exit(1); return; }
        Debug.Log("GO: built " + string.Join(", ", manifest.GetAllAssetBundles()) + " from " + string.Join(", ", assets));
    }
}
