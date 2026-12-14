# Graphics Overhaul

A BepInEx mod for Wobbly Life that keeps the game's cartoon look and raises its fidelity: bloom on the lights, colour grading, a softer sky and ambient light, and later new clouds, textures and shaders. It's meant for every scene: the island and its interiors, Space, the arcade lobby and its games, and the main menu (which gets only the scene-wide changes until the toolkit reaches its camera).

**Status:** work in progress. The mod itself is a skeleton and changes nothing yet. The first version (v0.1, code-only quick wins) is being planned from the in-game probe and screenshots in `GraphicsOverhaulSelfTest`.

- Game 1.1 and 1.2 (both the Steam and the Crossplay exe).
- Needs [ModdingToolkit](https://github.com/Wobbly-CWAN/ModdingToolkit) 0.4.1 or later.
- Local only: it changes how this PC draws the game, so it's fine in any online session.

## Building

```
dotnet build GraphicsOverhaul/GraphicsOverhaul.csproj -c Release
```

The game's post-processing assembly comes from the `WobblyLife.GameLibs` package (compile-time only), or from a local install with `-p:WobblyLifeDir=<game folder>`.

## Self-test

`GraphicsOverhaulSelfTest` is an in-game test plugin, never released. It probes what the overhaul relies on and captures fixed-view screenshots of each scene. Copy `local.env.example` to `local.env`, fill it in, then run `GraphicsOverhaulSelfTest/run.sh <mode>`: `probe`, `rig-island`, `rig-space` or `rig-arcade`. It goes through the toolkit's shared runner (`ModdingToolkit/tools/selftest/run.sh`), which refuses to start while a game is running and puts the copy's saves and plugins back afterwards.

## Licence

LGPL-3.0.
