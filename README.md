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

More of the clouds (how much cloud, which kind of sky, the wind) can be changed live from the console; see [Console](#console).

In game: main menu (or pause) > Mods > All worlds > Graphics Overhaul. Or in `BepInEx/config/cwan.graphicsoverhaul.cfg`:

| Setting | Default | What it does |
|---|---|---|
| `Quality.Preset` | `Medium` | Sets every quality setting at once: `Low` for older graphics cards (a GTX 1050 Ti), `Medium` for cards like an RTX 3060 Ti, `High` for the fastest cards, `Ultra` for everything at its maximum. Changing a quality setting yourself makes it `Custom`. |
| `Clouds.Quality` (heavy) | `Medium` | `Low` for older graphics cards (a GTX 1050 Ti): softer cloud edges, about half the cost. `Medium` for cards like an RTX 3060 Ti. `High` draws the clouds at full resolution everywhere, for the fastest cards. |
| `Clouds.Enabled` | `true` | Off: the new sky with the game's own flat clouds. |
| `Sky.Mode` | `Overhaul` | `Game` turns the mod off. |
| `Weather.SoundsFollowSky` | `true` | The rain, snow and storm sounds (and the falling rain) wait for the clouds to look like the new weather, and thunder plays only with lightning in view. Off: the game's own timing, which switches them at once. |

What it costs, on an RTX 3060 Ti at 3440x1440: the clouds add about 0.5 ms a frame at `Low`, 1 ms at `Medium` and 3-4 ms at `High` on a cloudy sky, a little more under an overcast or a storm.

## Console

For trying out skies, the `clouds` command in ModdingToolkit's console (F6) changes the clouds on the spot. Nothing is saved: a restart brings the weather's own sky back. Changes blend in over about a minute, like a change of weather; add `now` at the end of any command to see them at once.

| Command | What it does |
|---|---|
| `clouds` | Shows the weather, the kind of sky, every value, and what the console has changed. |
| `clouds mood` | Lists the kinds of sky (below). |
| `clouds mood <kind>` | Holds a kind of sky whatever the weather. The start of a name is enough: `clouds mood towering`. |
| `clouds mood auto` | Lets the weather pick the kind again (pinned values stay). |
| `clouds next` | Blends into the current weather's next kind of sky (about 3 minutes); lets go of a held kind first. |
| `clouds <value> <number>` | Pins one value (below), for example `clouds cover 0.8 now`. |
| `clouds <value>` | Shows that value and its range. |
| `clouds <value> auto` | Lets that value go back to the sky's own. |
| `clouds auto` | Lets go of everything: the weather picks again. |

| Value | Range | What it changes |
|---|---|---|
| `cover` | 0 to 1 | How much of the sky is cloud: 0 is a clear sky, 1 is packed. |
| `size` | 0.3 to 2 | How big the clouds are. |
| `height` | 0 to 3 | How tall they grow: low, flat cumulus up to towers. |
| `storm` | 0 to 1 | How stormy they look: bigger, darker and bluer. |
| `overcast` | 0 to 1 | How tightly the clouds pack together to fill the sky, with a paler, foggier sky between them. |
| `dark` | 0 to 1 | How grey and heavy they look. |
| `wind` | 0 to 60 | Wind speed, in m/s. |

Out-of-range numbers are clamped to the range.

The kinds of sky, by the weather that brings them:

- Clear weather: clear, fair-weather cumulus, scattered cumulus, towering cumulus, mostly cloudy, high overcast.
- Light fog: hazy, partly cloudy; hazy overcast.
- Heavy fog: fog overcast.
- Rain: rain, showers.
- Storm: storm.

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
