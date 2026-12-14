# Graphics Overhaul

A BepInEx mod for Wobbly Life that keeps the game's cartoon look and makes it prettier. Version 0.1 brings a new sky and 3D clouds:

- **A sky lit by the sun and the moon.** Blue overhead, paler at the horizon, warm dawns and dusks with a glow around the sun, a dark night. Fog and rain grey it over. Distant land and sea fade into the same haze as the horizon.
- **Puffy 3D clouds** that drift with the wind and slowly grow, split and fade. They're lit by the sun from any side, glow at the edges when the sun is behind them, take the sunset's colours, and only their edges catch the moonlight at night.
- **Clouds follow the weather.** Clear weather can be anything from a completely clear sky to towering cumulus or a high overcast. Fog brings a hazy sky, rain a grey packed one, and a storm big dark blue-grey clouds. A new sky comes about every 12 minutes and blends in over three; the clouds change faster while the weather turns.

Still to come, in this order: softer lighting and shadows, colours that work with bloom, and colour grading. This is an early version: expect the look to keep changing.

![Clouds at dusk over the island](screenshots/01-dusk.jpg)

<p>
<img src="screenshots/02-village-noon.jpg" width="49%" alt="The village at noon, with cumulus clouds">
<img src="screenshots/03-sea-noon.jpg" width="49%" alt="The harbour and the sea at noon">
<img src="screenshots/04-dawn.jpg" width="49%" alt="Dawn: the glow on the horizon and lit cloud undersides">
<img src="screenshots/05-night.jpg" width="49%" alt="Night: dark clouds with moonlit edges">
</p>

Screenshots from game 1.1, Medium quality.

## Where it works

- Game 1.1 and 1.2 (both the Steam and the Crossplay exe). Not 0.9 or 1.0: the shaders only load on the Unity version 1.1 and 1.2 use.
- The island and its interiors, the arcade lobby and its games. Space keeps its own sky. The main menu gets the new sky with the game's own clouds.
- Split-screen: each player's view draws its own clouds (tested with two players: under 1 ms more a frame on an RTX 3060 Ti).
- Needs [ModdingToolkit](https://github.com/Wobbly-CWAN/ModdingToolkit) 0.4.3 or later.
- Local only: it changes how this PC draws the game, so it's fine in any online session. Other players see their own sky.

## Known issues

- Where the edges of two cloud lobes cross, small steps can show, most visibly along the flat bases of an overcast.
- `Low` quality keeps a few hard notches along cloud edges at high resolutions.

## Settings

In `BepInEx/config/cwan.graphicsoverhaul.cfg`, or in game with a configuration manager:

| Setting | Default | What it does |
|---|---|---|
| `Clouds.Quality` | `Medium` | `Low` for older graphics cards (a GTX 1050 Ti): softer cloud edges, about half the cost. `Medium` for cards like an RTX 3060 Ti. `High` draws the clouds at full resolution everywhere, for the fastest cards. |
| `Clouds.Enabled` | `true` | Off: the new sky with the game's own flat clouds. |
| `Sky.Mode` | `Overhaul` | `Game` turns the mod off. |

What it costs, on an RTX 3060 Ti at 3440x1440: the clouds add about 0.5 ms a frame at `Low`, 1 ms at `Medium` and 3-4 ms at `High` on a cloudy sky, a little more under an overcast or a storm.

## Console

For trying out skies, the `clouds` command in ModdingToolkit's console (F6) changes them on the spot. Nothing is saved: a restart brings the weather's own sky back.

| Command | What it does |
|---|---|
| `clouds` | Shows the weather, the kind of sky and every value. |
| `clouds mood <kind>` | Holds a kind of sky whatever the weather, for example `clouds mood towering`. With no kind, lists them all. |
| `clouds next` | Blends into the current weather's next kind of sky. |
| `clouds <value> <number>` | Pins one value: `cover` (0-1), `size`, `height`, `storm`, `overcast`, `dark` (0-1) or `wind` (m/s). `auto` instead of a number lets it go. |
| `clouds auto` | Lets go of everything: the weather picks again. |

Changes blend in over about a minute; add `now` at the end to see them at once (`clouds cover 0.8 now`).

## Building

```
dotnet build GraphicsOverhaul/GraphicsOverhaul.csproj -c Release
```

The shaders are built separately, because only the Unity editor can compile them: `tools/build-shaders.sh` (Unity 2022.3.62f2, the free Personal licence is enough) builds `Shaders/` with the small project in `ShaderBuild/` and writes `Shaders/Built/`, which is committed and embedded into the DLL. After changing a shader, run it and commit the result; `tools/build-shaders.sh --check` says whether the built bundle matches `Shaders/`.

The game's post-processing assembly comes from the `WobblyLife.GameLibs` package (compile-time only), or from a local install with `-p:WobblyLifeDir=<game folder>`.

## Self-test

`GraphicsOverhaulSelfTest` is an in-game test plugin, never released. Copy `local.env.example` to `local.env`, fill it in, then run `GraphicsOverhaulSelfTest/run.sh <mode>`:

- `judge`: every view (noon, dawn, dusk, each weather, night, a clear sky, `Low` quality) with the game's clouds and then the mod's, each held 5 s under a caption, then frame times per quality;
- `explore`: free play with the mod on. F9 saves a screenshot and logs the view; F10 moves the sky on to its next kind for the current weather;
- `split`: a second local player joins; both views must draw the clouds at their own size, then frame times per quality;
- `console`: types `clouds` commands into the console and checks what each does to the sky;
- `rig-island`, `rig-space`, `rig-arcade`: fixed views of each scene; `probe`, `sky`, `clouds`: the checks the mod was built on.

It goes through the toolkit's shared runner (`ModdingToolkit/tools/selftest/run.sh`), which refuses to start while a game is running and puts the copy's saves and plugins back afterwards.

## Licence

LGPL-3.0.
