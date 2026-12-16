#!/usr/bin/env bash
# One unattended GraphicsOverhaulSelfTest run, through the toolkit's shared runner (tools/selftest/run.sh in the
# ModdingToolkit checkout), which holds the prefix lock, refuses while a game runs, snapshots and restores saves,
# plugins and config, and copies the log and screenshots out.
#
# Usage: [env...] GraphicsOverhaulSelfTest/run.sh <mode> [exe]
#   mode  probe | rig-island | rig-space | rig-arcade | sky | clouds | judge | split | console | light-a | light-a2 | light-c | light-d | light-t7 | light-t10 | light-1b | light-1c | light-1d | light-1e | light-1e-top | light-dusk | explore | walk | ao-t | lamp-leak | inside | light-g0 | light-g0-wb | light-g1 | light-g1-recheck | light-g1-cards | light-g3 | light-g4 | light-g5 | light-g5-sweep | light-g6 | wx-probe | wx-sound | gi-b | gi-ssgi | gpu-profile | pass-order | wx-occ | wx-state | refl-p0r | gi-2a | halo | sealed | wx-acc | light-reach | light-scenes | wx-splash | wx-gust | field-cost | wx-wet | wx-refl | interior-light | sky-edges | live | lamp-cost | sun-shadows | light-emit | snow-pop | snow-look | snow-fall
#         (written as [SelfTest] Mode; light-* and gi-* modes run the game at 1280x720 in a window, set by the test plugin)
#   exe   "Wobbly Life_EOS.exe" (default) or "Wobbly Life.exe"
# Env (local.env at the repo root, or the environment):
#   TOOLKIT_REPO   the ModdingToolkit checkout (its runner is used)
#   KIT            ModdingToolkit.Testing.dll built at the toolkit tag the mod needs (v0.4.1)
#   GAME_REF_COPY  the game copy the test compiles against
#   SHADER_BUNDLE  the shader test bundle to embed (sky mode; built by the Unity 2022.3.62f2 test project), optional
#   LIGHT_BUNDLE   the lighting test bundle to embed (light-c, light-d, light-t7; BuildBundle.BuildLight in the same project), optional
#   MOD_SHADERS    another shader bundle to embed instead of Shaders/Built/graphicsoverhaul-shaders (look-dev builds), optional
#   EXTRA_PLUGINS  more plugins beside the mod, ';'-separated <folder>=<dll> (explore: the Cheats Menu for time and weather)
#   SELFTEST_CFG   more [SelfTest] lines, '\n'-separated (judge: 'TraceScale = 0.5' runs the edge re-trace at 1280x720)
#   COPY, SLOT, TIMEOUT, OUT: passed through to the shared runner
# The toolkit deployed for the run is the released 0.4.3 from the NuGet cache (TK= another), not the checkout's working tree.
set -u
repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
[ -f "$repo/local.env" ] || { echo "Copy $repo/local.env.example to $repo/local.env and fill it in." >&2; exit 2; }
. "$repo/local.env"
mode="${1:?usage: run.sh <mode> [exe]}"
exe="${2:-Wobbly Life_EOS.exe}"
case "$mode" in probe|rig-island|rig-space|rig-arcade|sky|clouds|judge|split|console|light-a|light-a2|light-c|light-d|light-t7|light-t10|light-1b|light-1c|light-1d|light-1e|light-1e-top|light-g0|light-g0-wb|light-g1|light-g1-recheck|light-g1-cards|light-g3|light-g4|light-g5|light-g5-sweep|light-g5-late|light-g6|light-g7|light-g8|light-g9|light-g11|light-g12|light-g13|light-g14|wx-precip|wx-wet|wx-snow|pass-order|wx-probe|wx-sound|light-dusk|explore|walk|ao-t|lamp-leak|inside|gi-b|gi-ssgi|gi-cards|gpu-profile|wx-occ|wx-state|refl-p0r|gi-2a|halo|sealed|wx-acc|light-reach|light-scenes|wx-splash|wx-gust|field-cost|field-prof|wx-refl|interior-light|sky-edges|live|lamp-cost|sun-shadows|light-emit|snow-pop|snow-look|snow-fall) ;; *) echo "unknown mode '$mode'" >&2; exit 2 ;; esac
tk_repo="${TOOLKIT_REPO:?set TOOLKIT_REPO in local.env}"
kit="${KIT:?set KIT in local.env: ModdingToolkit.Testing.dll built at the toolkit v0.4.1 tag}"
ref="${GAME_REF_COPY:?set GAME_REF_COPY in local.env}"
tk_dll="${TK:-$HOME/.nuget/packages/wobblycwan.moddingtoolkit/0.4.3/lib/net472/ModdingToolkit.dll}"
[ -f "$tk_dll" ] || { echo "no toolkit DLL at $tk_dll (restore the mod once so NuGet fetches 0.4.3)" >&2; exit 2; }
[ -f "$kit" ] || { echo "no Testing kit at $kit" >&2; exit 2; }

dotnet build "$repo/GraphicsOverhaul/GraphicsOverhaul.csproj" -c Release -v q -nologo ${MOD_SHADERS:+-p:ModShaders="$MOD_SHADERS"} || exit 1
dotnet build "$repo/GraphicsOverhaulSelfTest/GraphicsOverhaulSelfTest.csproj" -c Release -v q -nologo \
  -p:WobblyLifeDir="$ref" -p:ToolkitDll="$tk_dll" -p:KitDll="$kit" -p:ShaderBundle="${SHADER_BUNDLE:-}" -p:LightBundle="${LIGHT_BUNDLE:-}" || exit 1
mod_dll="$repo/GraphicsOverhaul/bin/Release/net472/GraphicsOverhaul.dll"
st_dll="$repo/GraphicsOverhaulSelfTest/bin/Release/net472/GraphicsOverhaulSelfTest.dll"

TK="$tk_dll" KIT="$kit" PLUGINS="GraphicsOverhaul=$mod_dll${EXTRA_PLUGINS:+;$EXTRA_PLUGINS}" CFG="Mode = $mode${SELFTEST_CFG:+\n$SELFTEST_CFG}" \
  "$tk_repo/tools/selftest/run.sh" cwan.graphicsoverhaulselftest "$st_dll" "$exe"
