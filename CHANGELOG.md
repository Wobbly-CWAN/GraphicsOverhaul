# Changelog

## Unreleased

- A settings page in game: main menu (or pause) > Mods > All worlds > Graphics Overhaul.
- `Quality.Preset`: `Low`, `Medium` (default), `High` or `Ultra` sets every quality setting at once; changing one yourself makes it `Custom`. Settings marked "(heavy)" cost the most frame time. So far the clouds' quality is the only one; each new feature adds its own. A 0.1 player's cloud quality picks the matching preset.
- The weather's sounds follow the sky: the rain, the snow and the storm come in as the clouds build (about a minute) instead of at once, and the falling rain with them. Thunder plays only with lightning you can see: a strike out of view, and the storm's rumbles with no flash, are silent. `Weather.SoundsFollowSky` turns this off.

## 0.1.1

- The older ray-marched clouds are gone, with their `Clouds.Renderer` setting: the sphere clouds are the only ones.
- A `clouds` console command (F6) to try out skies: hold a kind of sky, pin the cover, size, darkness or wind, then let go. Nothing is saved.

## 0.1.0

- A new sky: lit by the sun and the moon, blue overhead and paler at the horizon, with warm dawns and dusks, a glow around the sun and a dark night. Fog and rain grey it over, and distant land and sea fade into the same haze as the horizon.
- 3D clouds instead of the game's flat ones: puffy cumulus that drift with the wind and slowly grow, split and fade, lit by the sun and the moon from any side.
- The clouds follow the weather. Clear weather picks a new sky about every 12 minutes, from completely clear to towering cumulus or a high overcast; fog, rain and storms each have their own. The clouds change faster while the weather turns.
- `Clouds.Quality`: `Low` for older graphics cards, `Medium` (default), `High` for the fastest.
- Game 1.1 and 1.2. Space keeps its own sky; the main menu gets the new sky with the game's clouds. Needs ModdingToolkit 0.4.3 or later.
