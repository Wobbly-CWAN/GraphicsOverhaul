// Graphics Overhaul sky: a drop-in for the game's WobblyLife/Custom/WobblySkybox. The mod swaps the shader of the game's
// own sky material, so the properties below keep the game's names and types: the material keeps its values and the
// day-night cycle keeps writing _Tint, _StarsVisibility, _FogFill and _LightTransformMatrix every frame.
//   _GOMode 0: the game's sky, ported from its compiled code (the swap must look identical; the self-test diffs it).
//   _GOMode 1: Graphics Overhaul: a scattered-light gradient from the lookup (SkyLut.shader), lit clouds, HDR sun.
Shader "GraphicsOverhaul/Sky"
{
    Properties
    {
        [NoScaleOffset] _CloudTexture ("CloudTexture", Cube) = "black" {}
        [IntRange] _Rotation ("Rotation", Range(0, 360)) = 0
        _RotationSpeed ("Rotation Speed", Float) = 1
        [HDR] _Tint ("Tint", Color) = (0.2313726, 0.6078432, 1, 0)
        _FogFill ("Fog Fill", Range(0, 1)) = 0
        _CloudBottomGradient ("CloudBottomGradient", Range(0, 1)) = 0.5
        _FogHeight ("Fog Height", Range(0, 1)) = 1
        _FogSmoothness ("Fog Smoothness", Range(0.01, 1)) = 0.01
        _StarsVisibility ("Stars Visibility", Range(0, 1)) = 1
        _FogOffset ("FogOffset", Float) = 0.02
        _SunTexture ("SunTexture", 2D) = "white" {}
        _MoonTexture ("MoonTexture", 2D) = "white" {}
        _SunSize ("SunSize", Float) = 0.5
        _MoonSize ("MoonSize", Float) = 0.5
        _MoonUVScale ("MoonUVScale", Float) = 0.2
        _MoonOffset ("MoonOffset", Vector) = (0.5, 0.5, 0, 0)
        _SunUVScale ("SunUVScale", Float) = 0.2
        _SunOffset ("SunOffset", Vector) = (0, 0, 0, 0)

        _GOMode ("Graphics Overhaul mode (0 the game's sky, 1 overhaul)", Float) = 0
        [NoScaleOffset] _GOSkyLut ("Sky lookup (SkyLut.shader)", 2D) = "black" {}
        _GOExposure ("Exposure", Float) = 1
        _GOSaturation ("Saturation", Float) = 1
        [HDR] _GONightSky ("Night sky base (linear)", Color) = (0.002, 0.0035, 0.009, 1)
        _GOCloudAmbient ("Cloud: sky light", Float) = 1
        _GOCloudDirect ("Cloud: sunlight", Float) = 0.08
        _GOCloudMoon ("Cloud: moonlight", Float) = 0.6
        _GOCloudShadeMin ("Cloud: underside light", Float) = 0.35
        _GOCloudSilver ("Cloud: silver lining", Float) = 0.15
        _GOSunBoost ("Sun disc brightness (HDR)", Float) = 1.2
        _GOMoonBoost ("Moon disc brightness", Float) = 0.7
        _GOStars ("Stars", Float) = 1
        _GOOvercastTop ("Thick weather: zenith brightness against the horizon", Float) = 1.25
        _GOHorizonBand ("Height of the fade into the haze (sine of the angle)", Float) = 0.087
        _GOGlowKeep ("How much of the sun's glow survives the fade", Float) = 0.8
        _GOGlowPower ("Tightness of the glow that survives", Float) = 16
        _GOSeaDeepen ("The sea below the horizon: how much darker straight down", Float) = 0.25
        _GOHaze ("Weather haze, 0 clear to 1 thick (the mod sets it from the game's fog distance)", Float) = 0
        _GOCloudsOn ("The mod draws the clouds (Cloud.shader): leave out the game's cloud cubemap", Float) = 0
        _GOStorm ("Storm, 0 none to 1 thunderstorm", Float) = 0
    }
    SubShader
    {
        Tags { "Queue"="Background" "RenderType"="Background" "PreviewType"="Skybox" "IgnoreProjector"="True" "ForceNoShadowCasting"="True" }
        Cull Off ZWrite Off

        CGINCLUDE
        #include "SkyBody.cginc"
        ENDCG

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            ENDCG
        }
    }
}
